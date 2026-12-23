using System;
using System.Collections.Generic;

namespace GammaLevels.Core
{
	/// <summary>
	/// Reprices a fixed set of contracts at arbitrary underlying prices.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Hoisted out of <c>GammaEngine</c> in Phase 4. Bucketed analysis needs one of these per
	/// expiration bucket, and both the grid sweep and the crossing refinement need the same
	/// hoisted arrays — previously the sweep and the refiner each built their own copy of the
	/// same per-contract invariants.
	/// </para>
	/// <para>
	/// The whole point is the hoisting. The sweep runs nodes x contracts times, so recomputing
	/// <c>sqrt(t)</c>, <c>log(K)</c> and <c>1/(vol*sqrt(t))</c> inside that loop is the
	/// difference between tens and hundreds of milliseconds on a full chain.
	/// </para>
	/// <para>
	/// Only repriceable contracts participate. A contract whose gamma is known solely as a
	/// published constant cannot be moved to a hypothetical price; including it as a flat
	/// pedestal at every node would shift every crossing.
	/// </para>
	/// </remarks>
	public sealed class Repricer
	{
		private const double InvSqrt2Pi = 1.0 / BlackScholes.Sqrt2Pi;

		private readonly int n;
		private readonly double[] logK;
		private readonly double[] invVolSqrtT;
		private readonly double[] drift;        // (r - q + vol^2/2) * t
		private readonly double[] discount;     // exp(-q*t)
		private readonly double[] weight;       // OI * multiplier * 0.01, unsigned
		private readonly double[] sign;

		/// <summary>Contracts actually contributing.</summary>
		public int ContractCount { get { return n; } }

		public Repricer(IList<OptionContract> contracts, GammaEngineOptions options)
		{
			if (contracts == null)
				throw new ArgumentNullException("contracts");

			if (options == null)
				throw new ArgumentNullException("options");

			DealerGammaModel model = new DealerGammaModel(options.DealerSign, options.ContractMultiplier);

			for (int i = 0; i < contracts.Count; i++)
				if (contracts[i].IsRepriceable && contracts[i].OpenInterest > 0)
					n++;

			logK = new double[n];
			invVolSqrtT = new double[n];
			drift = new double[n];
			discount = new double[n];
			weight = new double[n];
			sign = new double[n];

			int k = 0;

			for (int i = 0; i < contracts.Count; i++)
			{
				OptionContract c = contracts[i];

				if (!c.IsRepriceable || c.OpenInterest <= 0)
					continue;

				double vol = c.ResolvedIv;
				double t = c.YearsToExpiry;
				double sqrtT = Math.Sqrt(t);

				logK[k] = Math.Log(c.Strike);
				invVolSqrtT[k] = 1.0 / (vol * sqrtT);
				drift[k] = (options.RiskFreeRate - options.DividendYield + 0.5 * vol * vol) * t;
				discount[k] = Math.Exp(-options.DividendYield * t);
				weight[k] = c.OpenInterest * options.ContractMultiplier * 0.01;
				sign[k] = model.SignFor(c.Right);
				k++;
			}
		}

		/// <summary>Signed net gamma exposure at one hypothetical underlying price.</summary>
		public double NetGammaAt(double s)
		{
			if (s <= 0)
				return 0.0;

			double logS = Math.Log(s);
			double net = 0.0;

			for (int c = 0; c < n; c++)
			{
				double d1 = (logS - logK[c] + drift[c]) * invVolSqrtT[c];
				double pdf = Math.Exp(-0.5 * d1 * d1) * InvSqrt2Pi;
				net += sign[c] * discount[c] * pdf * invVolSqrtT[c] * weight[c] * s;
			}

			return net;
		}

		/// <summary>
		/// Fills call, put and net exposure arrays across a price grid in one pass.
		/// </summary>
		/// <remarks>
		/// The inner expression is an algebraically rearranged
		/// <c>BlackScholes.Gamma * DealerGammaModel.DollarGammaPerPercent</c>: the <c>S</c> in
		/// gamma's denominator cancels one <c>S</c> from the <c>S^2</c> of dollar gamma, leaving
		/// a single multiplication. <c>CurveTests.CurveMatchesTheStandaloneExposureModel</c>
		/// pins the two forms together so the optimisation cannot silently change the answer.
		/// </remarks>
		public void Sweep(double[] prices, double[] net, double[] call, double[] put)
		{
			if (prices == null) throw new ArgumentNullException("prices");
			if (net == null) throw new ArgumentNullException("net");

			for (int gi = 0; gi < prices.Length; gi++)
			{
				double s = prices[gi];

				if (s <= 0)
					continue;

				double logS = Math.Log(s);
				double callSum = 0.0;
				double putSum = 0.0;

				for (int c = 0; c < n; c++)
				{
					double d1 = (logS - logK[c] + drift[c]) * invVolSqrtT[c];
					double pdf = Math.Exp(-0.5 * d1 * d1) * InvSqrt2Pi;
					double dollar = discount[c] * pdf * invVolSqrtT[c] * weight[c] * s;

					if (sign[c] >= 0)
						callSum += dollar;
					else
						putSum += dollar;
				}

				if (call != null) call[gi] = callSum;
				if (put != null) put[gi] = putSum;
				net[gi] = callSum - putSum;
			}
		}
	}
}
