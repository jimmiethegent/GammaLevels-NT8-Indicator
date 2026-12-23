using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>
	/// Everything aggregated at one strike, within one expiration bucket, at the reference price.
	/// </summary>
	/// <remarks>
	/// Both raw dollar figures and bucket-relative shares are kept. Raw numbers are what the
	/// market actually faces; shares are what makes a 0DTE bucket comparable with an 11-21 DTE
	/// one whose total open interest is an order of magnitude different. Neither substitutes for
	/// the other, so neither is discarded.
	/// </remarks>
	public sealed class StrikeGammaBucket
	{
		public double Strike;

		// ---- Raw exposure, signed by the estimated dealer convention -----------

		/// <summary>Call-side exposure in dollars per 1% move. Positive under the default convention.</summary>
		public double CallGammaExposure;

		/// <summary>Put-side exposure in dollars per 1% move. Negative under the default convention.</summary>
		public double PutGammaExposure;

		public double NetGammaExposure { get { return CallGammaExposure + PutGammaExposure; } }

		/// <summary>Total gamma anchored here regardless of side. The "how much is here" measure.</summary>
		public double AbsoluteGammaExposure
		{
			get { return Math.Abs(CallGammaExposure) + Math.Abs(PutGammaExposure); }
		}

		// ---- Open interest and contract counts ---------------------------------

		public double CallOpenInterest;
		public double PutOpenInterest;
		public double TotalOpenInterest { get { return CallOpenInterest + PutOpenInterest; } }

		public int CallContractCount;
		public int PutContractCount;
		public int TotalContractCount { get { return CallContractCount + PutContractCount; } }

		/// <summary>Absolute gamma exposure contributed by each expiry settling at this strike.</summary>
		public Dictionary<DateTime, double> ExpirationComposition = new Dictionary<DateTime, double>();

		// ---- Published-gamma comparison, diagnostics only ----------------------

		/// <summary>What the exposure would have been using the feed's published gamma.</summary>
		/// <remarks>
		/// Never used in production selection. It exists so the effect of the canonical-gamma
		/// decision is measurable at every strike rather than argued about in the abstract.
		/// </remarks>
		public double PublishedAbsoluteGammaExposure;

		/// <summary>Calculated minus published absolute exposure, as a fraction of published.</summary>
		public double PublishedGammaDifferencePct
		{
			get
			{
				return PublishedAbsoluteGammaExposure > 0
					? (AbsoluteGammaExposure - PublishedAbsoluteGammaExposure) / PublishedAbsoluteGammaExposure
					: double.NaN;
			}
		}

		// ---- Bucket-relative measures (filled by StrikeGammaProfile) ------------

		/// <summary>This strike's share of all absolute gamma in its bucket.</summary>
		public double ShareOfBucketAbsGamma;

		/// <summary>Share of the bucket's total positive (call-side) exposure.</summary>
		public double ShareOfBucketPositiveGamma;

		/// <summary>Share of the bucket's total negative (put-side) exposure, as a positive fraction.</summary>
		public double ShareOfBucketNegativeGamma;

		/// <summary>Share of the bucket's total open interest.</summary>
		public double ShareOfBucketOi;

		/// <summary>Share of the bucket's call open interest.</summary>
		public double ShareOfBucketCallOi;

		/// <summary>Share of the bucket's put open interest.</summary>
		public double ShareOfBucketPutOi;

		/// <summary>Rank of this strike's absolute gamma within the bucket, 0 lowest to 1 highest.</summary>
		public double AbsGammaPercentile;

		/// <summary>
		/// Absolute gamma summed over this strike and its neighbours within the neighbourhood radius.
		/// </summary>
		public double NeighbourhoodAbsGamma;

		/// <summary>This strike's absolute gamma divided by its neighbourhood's. 1 means it stands alone.</summary>
		public double NeighbourhoodPeakRatio
		{
			get { return NeighbourhoodAbsGamma > 0 ? AbsoluteGammaExposure / NeighbourhoodAbsGamma : 0.0; }
		}

		/// <summary>Kernel-expected exposure summed over the same neighbourhood.</summary>
		public double NeighbourhoodKernelExpectedAbsGamma;

		/// <summary>
		/// Actual neighbourhood exposure divided by kernel-expected. The regional analogue of
		/// <see cref="GammaConcentration"/>.
		/// </summary>
		/// <remarks>
		/// <b>Kernel-normalised on purpose.</b> An earlier version measured neighbourhood support
		/// as the neighbourhood's share of total bucket gamma, and that quietly re-introduced the
		/// very at-the-money bias the concentration term exists to remove: near the money the
		/// pricing kernel is fattest, so every neighbourhood there is large regardless of how the
		/// open interest is distributed. Measured on a flat ladder it ranked a mid-ladder strike
		/// above a strike carrying four times the open interest. Dividing by the kernel makes this
		/// say "the strikes around here also carry unusual positioning", which is what
		/// neighbourhood support was supposed to mean.
		/// </remarks>
		public double NeighbourhoodConcentration
		{
			get
			{
				return NeighbourhoodKernelExpectedAbsGamma > 0
					? NeighbourhoodAbsGamma / NeighbourhoodKernelExpectedAbsGamma : 0.0;
			}
		}

		/// <summary>
		/// Exposure this strike would carry if every contract on it held the bucket's mean open
		/// interest. The Black-Scholes kernel alone, with positioning removed.
		/// </summary>
		/// <remarks>
		/// This is the anti-ATM-bias reference. Per-contract gamma peaks sharply at the money for
		/// purely mathematical reasons, so ranking strikes by raw gamma exposure is substantially
		/// a ranking by nearness to spot — the exact defect the Phase 1 audit found in the old
		/// wall selection. Dividing actual exposure by this figure removes the kernel and leaves
		/// the part attributable to where open interest actually sits.
		/// </remarks>
		public double KernelExpectedAbsGamma;

		/// <summary>
		/// Actual absolute exposure divided by <see cref="KernelExpectedAbsGamma"/>.
		/// </summary>
		/// <remarks>
		/// A gamma-weighted measure of how unusual this strike's open interest is. 1.0 means
		/// "exactly average positioning for a strike in this position"; 4.0 means four times the
		/// open interest the average strike carries, and that is a wall whether or not it happens
		/// to sit near spot.
		/// </remarks>
		public double GammaConcentration
		{
			get { return KernelExpectedAbsGamma > 0 ? AbsoluteGammaExposure / KernelExpectedAbsGamma : 0.0; }
		}

		public override string ToString()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"K={0:F0} net={1:E2} abs={2:E2} ({3:P1} of bucket) oi={4:F0} conc={5:F2} pct={6:F2}",
				Strike, NetGammaExposure, AbsoluteGammaExposure, ShareOfBucketAbsGamma,
				TotalOpenInterest, GammaConcentration, AbsGammaPercentile);
		}
	}

	/// <summary>Per-strike aggregation for one expiration bucket, plus its totals.</summary>
	public sealed class StrikeGammaProfile
	{
		/// <summary>Strikes in ascending order.</summary>
		public List<StrikeGammaBucket> Strikes = new List<StrikeGammaBucket>();

		public double ReferencePrice;
		public string BucketKey;

		public double TotalPositiveGamma;
		public double TotalNegativeGamma;      // stored as a positive magnitude
		public double TotalAbsoluteGamma;
		public double NetGamma { get { return TotalPositiveGamma - TotalNegativeGamma; } }

		public double TotalOpenInterest;
		public double TotalCallOpenInterest;
		public double TotalPutOpenInterest;
		public int ContractCount;

		/// <summary>The "average positioning" open interest the concentration metric divides by.</summary>
		public double ReferenceOpenInterest;

		/// <summary>Which measure produced <see cref="ReferenceOpenInterest"/>.</summary>
		public CentralTendency ReferenceMeasure;

		/// <summary>Median gap between adjacent occupied strikes. Zero when fewer than two strikes.</summary>
		/// <remarks>
		/// Measured, not assumed. SPX lists 5-point strikes near the money and 25-point strikes in
		/// the wings, and other underlyings differ again, so any clustering distance expressed as
		/// a constant would be wrong somewhere.
		/// </remarks>
		public double MedianStrikeSpacing;

		public StrikeGammaBucket At(double strike)
		{
			for (int i = 0; i < Strikes.Count; i++)
				if (Math.Abs(Strikes[i].Strike - strike) < 1e-9)
					return Strikes[i];

			return null;
		}

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"{0}: {1} strikes, {2} contracts, +gamma {3:E2}, -gamma {4:E2}, net {5:E2}, OI {6:F0}, spacing {7:F1}",
				BucketKey, Strikes.Count, ContractCount, TotalPositiveGamma, TotalNegativeGamma,
				NetGamma, TotalOpenInterest, MedianStrikeSpacing);
		}
	}

	/// <summary>Builds per-strike profiles from normalized contracts.</summary>
	public sealed class StrikeProfileBuilder
	{
		private readonly GammaEngineOptions options;
		private readonly DealerGammaModel model;

		public StrikeProfileBuilder(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
			this.model = new DealerGammaModel(options.DealerSign, options.ContractMultiplier);
		}

		/// <summary>
		/// Aggregates contracts by strike at the reference price.
		/// </summary>
		/// <remarks>
		/// Uses <see cref="OptionContract.CanonicalGamma"/>, which is calculated Black-Scholes
		/// from the resolved implied volatility unless legacy compatibility was explicitly
		/// requested. The feed's published gamma is aggregated in parallel into
		/// <see cref="StrikeGammaBucket.PublishedAbsoluteGammaExposure"/> for comparison only.
		/// </remarks>
		public StrikeGammaProfile Build(IList<OptionContract> contracts, double referencePrice, string bucketKey)
		{
			if (contracts == null)
				throw new ArgumentNullException("contracts");

			StrikeGammaProfile profile = new StrikeGammaProfile
			{
				ReferencePrice = referencePrice,
				BucketKey = bucketKey
			};

			Dictionary<double, StrikeGammaBucket> byStrike = new Dictionary<double, StrikeGammaBucket>();

			// Reference open interest across contributing contracts, for the kernel reference.
			// See GammaEngineOptions.ConcentrationReference: the plain mean is dragged upward by a
			// single enormous strike, which depresses the concentration of every strike whose own
			// positioning did not change.
			List<double> openInterests = new List<double>(contracts.Count);

			for (int i = 0; i < contracts.Count; i++)
			{
				OptionContract c = contracts[i];

				if ((c.Flags & ContractFlags.Excluded) != 0 || c.CanonicalGamma <= 0 || c.OpenInterest <= 0)
					continue;

				openInterests.Add(c.OpenInterest);
			}

			double meanOi = Stats.Central(openInterests, options.ConcentrationReference,
				options.ConcentrationTrimFraction);

			profile.ReferenceOpenInterest = meanOi;
			profile.ReferenceMeasure = options.ConcentrationReference;

			for (int i = 0; i < contracts.Count; i++)
			{
				OptionContract c = contracts[i];

				if ((c.Flags & ContractFlags.Excluded) != 0 || c.CanonicalGamma <= 0 || c.OpenInterest <= 0)
					continue;

				StrikeGammaBucket bucket;

				if (!byStrike.TryGetValue(c.Strike, out bucket))
				{
					bucket = new StrikeGammaBucket { Strike = c.Strike };
					byStrike[c.Strike] = bucket;
				}

				double dollar = model.DollarGammaPerPercent(c.CanonicalGamma, c.OpenInterest, referencePrice);
				double signed = model.SignFor(c.Right) * dollar;

				if (c.Right == OptionRight.Call)
				{
					bucket.CallGammaExposure += signed;
					bucket.CallOpenInterest += c.OpenInterest;
					bucket.CallContractCount++;
				}
				else
				{
					bucket.PutGammaExposure += signed;
					bucket.PutOpenInterest += c.OpenInterest;
					bucket.PutContractCount++;
				}

				double existing;
				bucket.ExpirationComposition.TryGetValue(c.ExpiryEt, out existing);
				bucket.ExpirationComposition[c.ExpiryEt] = existing + dollar;

				bucket.PublishedAbsoluteGammaExposure +=
					model.DollarGammaPerPercent(c.PublishedGamma, c.OpenInterest, referencePrice);

				// The kernel reference: same gamma, same maturity, but average positioning.
				bucket.KernelExpectedAbsGamma +=
					model.DollarGammaPerPercent(c.CanonicalGamma, meanOi, referencePrice);

				profile.ContractCount++;
			}

			foreach (StrikeGammaBucket b in byStrike.Values)
				profile.Strikes.Add(b);

			profile.Strikes.Sort(delegate (StrikeGammaBucket a, StrikeGammaBucket b)
			{
				return a.Strike.CompareTo(b.Strike);
			});

			ComputeTotals(profile);
			ComputeSpacing(profile);
			ComputeShares(profile);
			ComputeNeighbourhoods(profile);

			return profile;
		}

		private static void ComputeTotals(StrikeGammaProfile p)
		{
			for (int i = 0; i < p.Strikes.Count; i++)
			{
				StrikeGammaBucket s = p.Strikes[i];

				p.TotalPositiveGamma += Math.Abs(s.CallGammaExposure);
				p.TotalNegativeGamma += Math.Abs(s.PutGammaExposure);
				p.TotalOpenInterest += s.TotalOpenInterest;
				p.TotalCallOpenInterest += s.CallOpenInterest;
				p.TotalPutOpenInterest += s.PutOpenInterest;
			}

			p.TotalAbsoluteGamma = p.TotalPositiveGamma + p.TotalNegativeGamma;
		}

		/// <summary>Median gap between adjacent occupied strikes.</summary>
		private static void ComputeSpacing(StrikeGammaProfile p)
		{
			if (p.Strikes.Count < 2)
			{
				p.MedianStrikeSpacing = 0;
				return;
			}

			List<double> gaps = new List<double>(p.Strikes.Count - 1);

			for (int i = 1; i < p.Strikes.Count; i++)
				gaps.Add(p.Strikes[i].Strike - p.Strikes[i - 1].Strike);

			gaps.Sort();

			// Median, not mean: a chain with 5-point strikes near the money and 25-point strikes
			// in the wings has a mean gap that describes neither region.
			p.MedianStrikeSpacing = gaps.Count % 2 == 1
				? gaps[gaps.Count / 2]
				: 0.5 * (gaps[gaps.Count / 2 - 1] + gaps[gaps.Count / 2]);
		}

		private static void ComputeShares(StrikeGammaProfile p)
		{
			// Percentile rank by absolute gamma.
			List<double> sorted = new List<double>(p.Strikes.Count);

			for (int i = 0; i < p.Strikes.Count; i++)
				sorted.Add(p.Strikes[i].AbsoluteGammaExposure);

			sorted.Sort();

			for (int i = 0; i < p.Strikes.Count; i++)
			{
				StrikeGammaBucket s = p.Strikes[i];

				s.ShareOfBucketAbsGamma = p.TotalAbsoluteGamma > 0
					? s.AbsoluteGammaExposure / p.TotalAbsoluteGamma : 0;

				s.ShareOfBucketPositiveGamma = p.TotalPositiveGamma > 0
					? Math.Abs(s.CallGammaExposure) / p.TotalPositiveGamma : 0;

				s.ShareOfBucketNegativeGamma = p.TotalNegativeGamma > 0
					? Math.Abs(s.PutGammaExposure) / p.TotalNegativeGamma : 0;

				s.ShareOfBucketOi = p.TotalOpenInterest > 0
					? s.TotalOpenInterest / p.TotalOpenInterest : 0;

				s.ShareOfBucketCallOi = p.TotalCallOpenInterest > 0
					? s.CallOpenInterest / p.TotalCallOpenInterest : 0;

				s.ShareOfBucketPutOi = p.TotalPutOpenInterest > 0
					? s.PutOpenInterest / p.TotalPutOpenInterest : 0;

				s.AbsGammaPercentile = p.Strikes.Count > 1
					? (double)LowerCount(sorted, s.AbsoluteGammaExposure) / (p.Strikes.Count - 1)
					: 1.0;
			}
		}

		private static int LowerCount(List<double> sorted, double value)
		{
			int n = 0;

			for (int i = 0; i < sorted.Count; i++)
				if (sorted[i] < value) n++;

			return n;
		}

		private void ComputeNeighbourhoods(StrikeGammaProfile p)
		{
			double radius = options.NeighbourhoodRadiusPoints > 0
				? options.NeighbourhoodRadiusPoints
				: Math.Max(p.MedianStrikeSpacing * 2.0, 1.0);

			for (int i = 0; i < p.Strikes.Count; i++)
			{
				StrikeGammaBucket s = p.Strikes[i];
				double sum = 0;
				double kernel = 0;

				for (int j = 0; j < p.Strikes.Count; j++)
				{
					if (Math.Abs(p.Strikes[j].Strike - s.Strike) > radius)
						continue;

					sum += p.Strikes[j].AbsoluteGammaExposure;
					kernel += p.Strikes[j].KernelExpectedAbsGamma;
				}

				s.NeighbourhoodAbsGamma = sum;
				s.NeighbourhoodKernelExpectedAbsGamma = kernel;
			}
		}

		/// <summary>
		/// Sums per-strike profiles into one, for deriving a cumulative bucket.
		/// </summary>
		/// <remarks>
		/// Summation is exact here, not an approximation. Dollar gamma exposure at a strike is a
		/// plain sum over contracts, and the primitive buckets partition the contracts, so adding
		/// their profiles gives precisely the profile of the union. That is why cumulative
		/// buckets never reprice anything.
		/// </remarks>
		public StrikeGammaProfile Combine(IList<StrikeGammaProfile> parts, double referencePrice, string bucketKey)
		{
			if (parts == null)
				throw new ArgumentNullException("parts");

			StrikeGammaProfile combined = new StrikeGammaProfile
			{
				ReferencePrice = referencePrice,
				BucketKey = bucketKey
			};

			Dictionary<double, StrikeGammaBucket> byStrike = new Dictionary<double, StrikeGammaBucket>();

			foreach (StrikeGammaProfile part in parts)
			{
				if (part == null)
					continue;

				combined.ContractCount += part.ContractCount;

				foreach (StrikeGammaBucket s in part.Strikes)
				{
					StrikeGammaBucket target;

					if (!byStrike.TryGetValue(s.Strike, out target))
					{
						target = new StrikeGammaBucket { Strike = s.Strike };
						byStrike[s.Strike] = target;
					}

					target.CallGammaExposure += s.CallGammaExposure;
					target.PutGammaExposure += s.PutGammaExposure;
					target.CallOpenInterest += s.CallOpenInterest;
					target.PutOpenInterest += s.PutOpenInterest;
					target.CallContractCount += s.CallContractCount;
					target.PutContractCount += s.PutContractCount;
					target.PublishedAbsoluteGammaExposure += s.PublishedAbsoluteGammaExposure;
					target.KernelExpectedAbsGamma += s.KernelExpectedAbsGamma;

					foreach (KeyValuePair<DateTime, double> kv in s.ExpirationComposition)
					{
						double existing;
						target.ExpirationComposition.TryGetValue(kv.Key, out existing);
						target.ExpirationComposition[kv.Key] = existing + kv.Value;
					}
				}
			}

			foreach (StrikeGammaBucket b in byStrike.Values)
				combined.Strikes.Add(b);

			combined.Strikes.Sort(delegate (StrikeGammaBucket a, StrikeGammaBucket b)
			{
				return a.Strike.CompareTo(b.Strike);
			});

			ComputeTotals(combined);
			ComputeSpacing(combined);
			ComputeShares(combined);
			ComputeNeighbourhoods(combined);

			return combined;
		}
	}
}
