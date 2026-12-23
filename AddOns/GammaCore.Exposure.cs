using System;

namespace GammaLevels.Core
{
	/// <summary>
	/// How option open interest is signed to produce an estimate of dealer gamma exposure.
	/// </summary>
	/// <remarks>
	/// Every member of this enum is a <b>modelling assumption</b>. None of them is an
	/// observation. See <see cref="DealerGammaModel"/>.
	/// </remarks>
	public enum DealerSignConvention
	{
		/// <summary>
		/// The common street convention: dealers are assumed long calls and short puts, so call
		/// gamma is positive and put gamma is negative.
		/// </summary>
		/// <remarks>
		/// Rests on the assumption that customers systematically buy puts for protection and
		/// sell or overwrite calls, leaving dealers on the other side. It is a reasonable
		/// average-case story about index options and it is wrong on any particular day.
		/// </remarks>
		CallsPositivePutsNegative = 0,

		/// <summary>
		/// All open interest signed positive. Measures the magnitude of gamma anchored at each
		/// strike without asserting anything about who holds it.
		/// </summary>
		/// <remarks>
		/// Produces no zero-gamma crossing at all, by construction — the sum is positive
		/// everywhere. Useful for wall and cluster work, where the question is "where is gamma
		/// concentrated", not "who is short it".
		/// </remarks>
		AllPositive = 1,

		/// <summary>
		/// The inverse convention: dealers short calls, long puts.
		/// </summary>
		/// <remarks>
		/// Included so the default can be tested rather than assumed. If a level only exists
		/// under one sign convention, that is worth knowing before trading it.
		/// </remarks>
		CallsNegativePutsPositive = 2
	}

	/// <summary>
	/// Converts a contract's gamma into a signed dollar gamma exposure.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This is an estimated model, and the estimate is in the sign, not the arithmetic.</b>
	/// </para>
	/// <para>
	/// The arithmetic is exact: given a gamma, an open interest and a multiplier, dollar gamma
	/// per 1% move is a definition, not a guess. What is guessed is who is on which side. The
	/// feed publishes open interest — how many contracts exist — and says nothing whatsoever
	/// about whether a dealer is long or short them. No amount of processing recovers that from
	/// this data.
	/// </para>
	/// <para>
	/// So every number this class produces is conditional on <see cref="Convention"/> being
	/// true, and <see cref="Convention"/> is an assumption about aggregate customer behaviour.
	/// The output should be described as an estimated gamma exposure model, never as dealer
	/// positioning. <see cref="AssumptionText"/> exists to be rendered somewhere the reader
	/// will see it.
	/// </para>
	/// </remarks>
	public sealed class DealerGammaModel
	{
		public readonly DealerSignConvention Convention;
		public readonly double ContractMultiplier;

		public DealerGammaModel(DealerSignConvention convention, double contractMultiplier)
		{
			if (contractMultiplier <= 0)
				throw new ArgumentOutOfRangeException("contractMultiplier");

			Convention = convention;
			ContractMultiplier = contractMultiplier;
		}

		/// <summary>Always true. There is no configuration in which this model is measured rather than assumed.</summary>
		public bool IsEstimated { get { return true; } }

		/// <summary>Plain-language statement of what is being assumed, for display.</summary>
		public string AssumptionText
		{
			get
			{
				switch (Convention)
				{
					case DealerSignConvention.CallsPositivePutsNegative:
						return "ESTIMATED gamma exposure. Assumes dealers are long calls and short puts. "
							+ "Actual dealer positioning is not published by this feed and cannot be derived from open interest.";

					case DealerSignConvention.CallsNegativePutsPositive:
						return "ESTIMATED gamma exposure. Assumes dealers are short calls and long puts (inverse convention). "
							+ "Actual dealer positioning is not published by this feed and cannot be derived from open interest.";

					case DealerSignConvention.AllPositive:
						return "Unsigned gamma concentration. Makes no assumption about who holds the open interest, "
							+ "and therefore produces no zero-gamma crossing.";

					default:
						return "ESTIMATED gamma exposure model.";
				}
			}
		}

		/// <summary>The sign applied to a contract's gamma under this convention.</summary>
		public double SignFor(OptionRight right)
		{
			switch (Convention)
			{
				case DealerSignConvention.CallsPositivePutsNegative:
					return right == OptionRight.Call ? 1.0 : -1.0;

				case DealerSignConvention.CallsNegativePutsPositive:
					return right == OptionRight.Call ? -1.0 : 1.0;

				case DealerSignConvention.AllPositive:
					return 1.0;

				default:
					return right == OptionRight.Call ? 1.0 : -1.0;
			}
		}

		/// <summary>
		/// Unsigned dollar gamma per 1% move of the underlying, for one contract line.
		/// </summary>
		/// <remarks>
		/// gamma * OI * multiplier * S^2 * 0.01.
		///
		/// The S^2 is not a fudge. Gamma is d(delta)/dS, so gamma * S is the delta change per
		/// 1% move, and multiplying by S again converts that delta into notional dollars. The
		/// 0.01 makes it "per 1%" rather than "per 100%".
		///
		/// <paramref name="underlyingPrice"/> is the price at which the exposure is being
		/// measured, which for a hypothetical-price curve is the grid node, not today's spot.
		/// Using today's spot there was one of the inconsistencies found in the Phase 1 audit.
		/// </remarks>
		public double DollarGammaPerPercent(double gamma, double openInterest, double underlyingPrice)
		{
			if (gamma <= 0 || openInterest <= 0 || underlyingPrice <= 0)
				return 0.0;

			return gamma * openInterest * ContractMultiplier * underlyingPrice * underlyingPrice * 0.01;
		}

		/// <summary>Signed dollar gamma exposure for one contract line at a given underlying price.</summary>
		public double SignedDollarGamma(OptionContract contract, double gamma, double underlyingPrice)
		{
			return SignFor(contract.Right)
				* DollarGammaPerPercent(gamma, contract.OpenInterest, underlyingPrice);
		}
	}
}
