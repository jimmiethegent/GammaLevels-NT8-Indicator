using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>
	/// Aggregate net gamma exposure sampled across a grid of hypothetical underlying prices.
	/// </summary>
	/// <remarks>
	/// The essential property, and the reason this type exists rather than a single number: the
	/// curve is a function of hypothetical price, so it does <b>not</b> depend on where spot is
	/// now. It only has to be rebuilt when the option chain changes. Spot moving re-ranks what
	/// is interesting; it does not invalidate the maths.
	/// </remarks>
	public sealed class GammaCurve
	{
		/// <summary>Hypothetical underlying prices, ascending, evenly spaced.</summary>
		public double[] Prices;

		/// <summary>Signed net gamma exposure in dollars per 1% move, at each price.</summary>
		public double[] NetGamma;

		/// <summary>Unsigned call-side exposure at each price.</summary>
		public double[] CallGamma;

		/// <summary>Unsigned put-side exposure at each price.</summary>
		public double[] PutGamma;

		public double StepPoints;
		public double MinPrice;
		public double MaxPrice;

		/// <summary>Contracts that contributed. Repriceable ones only.</summary>
		public int ContributingContracts;

		/// <summary>Underlying price at the time the chain was captured. Context, not an input.</summary>
		public double ReferencePrice;

		public CurveQuality Quality;

		/// <summary>Net gamma at an arbitrary price, linearly interpolated between grid nodes.</summary>
		public double NetGammaAt(double price)
		{
			if (Prices == null || Prices.Length == 0)
				return 0.0;

			if (price <= Prices[0])
				return NetGamma[0];

			if (price >= Prices[Prices.Length - 1])
				return NetGamma[NetGamma.Length - 1];

			int i = (int)((price - MinPrice) / StepPoints);

			if (i < 0) i = 0;
			if (i >= Prices.Length - 1) i = Prices.Length - 2;

			double w = (price - Prices[i]) / (Prices[i + 1] - Prices[i]);
			return NetGamma[i] + w * (NetGamma[i + 1] - NetGamma[i]);
		}

		/// <summary>Largest absolute net gamma anywhere on the grid. Normalisation reference.</summary>
		public double MaxAbsNetGamma()
		{
			double m = 0;

			for (int i = 0; i < NetGamma.Length; i++)
			{
				double a = Math.Abs(NetGamma[i]);
				if (a > m) m = a;
			}

			return m;
		}
	}

	/// <summary>
	/// How much to trust a curve, broken into its causes.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Deliberately kept apart from anything describing how <i>important</i> a level is. A level
	/// can be structurally enormous and computed from a badly degraded chain; those are two
	/// separate facts and collapsing them into one number destroys both. Strength answers "how
	/// much does the model think this matters"; confidence answers "how much should I trust the
	/// model's answer today".
	/// </para>
	/// <para>
	/// Components are exposed individually and the aggregate is deliberately simple, because the
	/// weighting is a hypothesis. Phase 3 establishes the data model; tuning comes later, and it
	/// will not require redesigning anything as long as the components are all still here.
	/// </para>
	/// </remarks>
	public sealed class CurveQuality
	{
		// ---- Components, each 0..1 ------------------------------------------

		/// <summary>Share of contributing open interest whose IV came straight from the feed.</summary>
		public double IvCoverageScore;

		/// <summary>Share of total open interest represented by usable contracts.</summary>
		public double OiCoverageScore;

		/// <summary>How far the strike population extends beyond the grid, relative to what was asked for.</summary>
		public double StrikeCoverageScore;

		/// <summary>How recent the chain data is.</summary>
		public double DataFreshnessScore;

		/// <summary>How well conditioned the detected crossings are. 1 when there is nothing to condition.</summary>
		public double NumericalStabilityScore;

		// ---- Supporting raw numbers -----------------------------------------

		public double UsableIvFraction;
		public double InterpolatedIvFraction;
		public double InvertedIvFraction;
		public double ExcludedFraction;
		public double UsableOpenInterestFraction;

		/// <summary>Lowest strike loaded, relative to the bottom of the grid, in points. Positive is good.</summary>
		public double StrikeMarginBelowPoints;

		/// <summary>Highest strike loaded, relative to the top of the grid, in points. Positive is good.</summary>
		public double StrikeMarginAbovePoints;

		/// <summary>Margin the options asked for, in points.</summary>
		public double RequiredStrikeMarginPoints;

		public TimeSpan DataAge;

		public bool StrikeCoverageTruncatedBelow;
		public bool StrikeCoverageTruncatedAbove;

		/// <summary>
		/// False when upstream source latency is unknown, which makes the freshness score an
		/// upper bound rather than a measurement.
		/// </summary>
		public bool SourceLatencyKnown;

		public List<string> Warnings = new List<string>();

		/// <summary>
		/// Aggregate 0-100 calculation confidence.
		/// </summary>
		/// <remarks>
		/// <para>
		/// A deliberately plain weighted mean of the components, weighted by how badly each one
		/// can mislead:
		/// </para>
		/// <list type="bullet">
		/// <item><description><b>Strike coverage 30</b> — truncation does not add noise, it bends
		/// the curve in a consistent direction, so a confident wrong answer is possible.</description></item>
		/// <item><description><b>IV coverage 25</b> — interpolated and inverted volatilities are
		/// estimates of estimates.</description></item>
		/// <item><description><b>OI coverage 20</b> — missing open interest silently removes
		/// structure rather than distorting what is there.</description></item>
		/// <item><description><b>Numerical stability 15</b> — a shallow crossing may move tens of
		/// points on a small data change.</description></item>
		/// <item><description><b>Freshness 10</b> — the smallest weight because a 15 minute delayed
		/// chain still describes real positioning; staleness ages the basis far faster than it
		/// ages the gamma structure.</description></item>
		/// </list>
		/// <b>These weights are a starting hypothesis, not an empirical result.</b>
		/// </remarks>
		public double CalculationConfidenceScore
		{
			get
			{
				double s = StrikeCoverageScore * 30.0
					+ IvCoverageScore * 25.0
					+ OiCoverageScore * 20.0
					+ NumericalStabilityScore * 15.0
					+ DataFreshnessScore * 10.0;

				return Clamp01(s / 100.0) * 100.0;
			}
		}

		internal static double Clamp01(double v)
		{
			if (double.IsNaN(v)) return 0.0;
			return v < 0 ? 0 : (v > 1 ? 1 : v);
		}

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"confidence {0:F0}/100 [iv {1:F0} oi {2:F0} strike {3:F0} fresh {4:F0} stable {5:F0}] "
				+ "| iv direct {6:P0} interp {7:P0} inverted {8:P0} | OI represented {9:P0} "
				+ "| strike margin {10:F0}/{11:F0} pts (need {12:F0}) | age {13:F1} min",
				CalculationConfidenceScore,
				IvCoverageScore * 100, OiCoverageScore * 100, StrikeCoverageScore * 100,
				DataFreshnessScore * 100, NumericalStabilityScore * 100,
				UsableIvFraction, InterpolatedIvFraction, InvertedIvFraction,
				UsableOpenInterestFraction,
				StrikeMarginBelowPoints, StrikeMarginAbovePoints, RequiredStrikeMarginPoints,
				DataAge.TotalMinutes);
		}
	}

	/// <summary>Builds a <see cref="GammaCurve"/> by repricing every contract at every grid node.</summary>
	public sealed class GammaCurveBuilder
	{
		private readonly GammaEngineOptions options;

		public GammaCurveBuilder(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>
		/// Reprices <paramref name="contracts"/> across a grid centred on <paramref name="centrePrice"/>.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Only repriceable contracts participate — those with a resolved implied volatility.
		/// A contract whose gamma is known only as a published constant cannot be moved to a
		/// hypothetical price, and including it as a fixed value at every node would be worse
		/// than excluding it: it would add a flat pedestal that shifts every crossing.
		/// </para>
		/// <para>
		/// Per-contract invariants are hoisted out of the inner loop. The inner loop runs
		/// nodes * contracts times — around 1.3 million evaluations for a 0-21 DTE chain at a
		/// 1-point step — so recomputing sqrt(t) and 1/(vol*sqrt(t)) inside it is the difference
		/// between tens and hundreds of milliseconds.
		/// </para>
		/// </remarks>
		public GammaCurve Build(IList<OptionContract> contracts, double centrePrice,
			double referencePrice, ChainCoverage coverage, ChainSnapshot snapshot, Repricer repricer)
		{
			if (contracts == null)
				throw new ArgumentNullException("contracts");

			options.Validate();

			if (repricer == null)
				repricer = new Repricer(contracts, options);

			double half = options.GridHalfRangePoints;
			double step = options.GridStepCoarse;

			int nodes = (int)Math.Floor(2.0 * half / step) + 1;

			if (nodes < 3)
				nodes = 3;

			GammaCurve curve = new GammaCurve
			{
				Prices = new double[nodes],
				NetGamma = new double[nodes],
				CallGamma = new double[nodes],
				PutGamma = new double[nodes],
				StepPoints = step,
				MinPrice = centrePrice - half,
				ReferencePrice = referencePrice,
				ContributingContracts = repricer.ContractCount
			};

			curve.MaxPrice = curve.MinPrice + step * (nodes - 1);

			for (int i = 0; i < nodes; i++)
				curve.Prices[i] = curve.MinPrice + i * step;

			repricer.Sweep(curve.Prices, curve.NetGamma, curve.CallGamma, curve.PutGamma);

			curve.Quality = AssessQualityFor(curve, coverage, snapshot, options);

			return curve;
		}

		/// <summary>Fills in every confidence component the curve alone can determine.</summary>
		public static CurveQuality AssessQualityFor(GammaCurve curve, ChainCoverage coverage,
			ChainSnapshot snapshot, GammaEngineOptions options)
		{
			CurveQuality q = new CurveQuality();

			if (coverage != null)
			{
				q.UsableIvFraction = coverage.DirectIvFraction;
				q.InterpolatedIvFraction = coverage.InterpolatedIvFraction;
				q.InvertedIvFraction = coverage.InvertedIvFraction;
				q.ExcludedFraction = coverage.ExcludedFraction;
				q.UsableOpenInterestFraction = coverage.UsableOpenInterestFraction;

				// Direct IV counts fully; recovered volatilities count partially, because they
				// are estimates rather than quotes. Interpolation across a 5-point strike gap in
				// a liquid smile is quite reliable; inverting a 4-decimal-place gamma is not.
				q.IvCoverageScore = CurveQuality.Clamp01(
					coverage.DirectIvFraction
					+ 0.75 * coverage.InterpolatedIvFraction
					+ 0.40 * coverage.InvertedIvFraction);

				q.OiCoverageScore = CurveQuality.Clamp01(coverage.UsableOpenInterestFraction);

				if (coverage.ExcludedFraction > 0.25)
					q.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
						"{0:P0} of contracts were excluded (no usable gamma).", coverage.ExcludedFraction));

				if (coverage.InvertedIvFraction > 0.10)
					q.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
						"{0:P0} of contracts needed IV inverted from a 4-decimal published gamma.",
						coverage.InvertedIvFraction));
			}
			else
			{
				q.IvCoverageScore = 1.0;
				q.OiCoverageScore = 1.0;
			}

			// ---- Strike coverage beyond the grid --------------------------------
			if (snapshot != null && snapshot.MaxStrikeLoaded > snapshot.MinStrikeLoaded)
			{
				q.StrikeMarginBelowPoints = curve.MinPrice - snapshot.MinStrikeLoaded;
				q.StrikeMarginAbovePoints = snapshot.MaxStrikeLoaded - curve.MaxPrice;

				// Sized from this chain's own volatility and longest maturity, not a constant.
				// What "enough strike coverage" means depends entirely on how far gamma reaches,
				// and that is a property of the chain in front of us.
				double required = Math.Max(1.0,
					options.StrikeHalfRangePoints(curve.ReferencePrice,
						snapshot.RepresentativeIv, snapshot.MaxYearsToExpiry)
					- options.GridHalfRangePoints);

				q.RequiredStrikeMarginPoints = required;

				double below = CurveQuality.Clamp01(q.StrikeMarginBelowPoints / required);
				double above = CurveQuality.Clamp01(q.StrikeMarginAbovePoints / required);

				q.StrikeCoverageTruncatedBelow = q.StrikeMarginBelowPoints < required * 0.5;
				q.StrikeCoverageTruncatedAbove = q.StrikeMarginAbovePoints < required * 0.5;

				// The worse side governs. A curve truncated at one end is not half-trustworthy.
				q.StrikeCoverageScore = Math.Min(below, above);

				if (q.StrikeCoverageTruncatedBelow)
					q.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
						"Strike coverage below the grid is {0:F0} pts; {1:F0} needed. Net gamma near the low edge is biased.",
						q.StrikeMarginBelowPoints, required));

				if (q.StrikeCoverageTruncatedAbove)
					q.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
						"Strike coverage above the grid is {0:F0} pts; {1:F0} needed. Net gamma near the high edge is biased.",
						q.StrikeMarginAbovePoints, required));
			}
			else
			{
				q.StrikeCoverageScore = 0.5;
				q.Warnings.Add("Strike coverage could not be assessed; no strike bounds were recorded.");
			}

			// ---- Freshness -------------------------------------------------------
			// Scored ONLY from what is actually known: the gap between the feed's own timestamp
			// and the moment we parsed the payload. It deliberately does not fold in any
			// assumption about how delayed the upstream source was before it stamped the data.
			// That figure is not published by the endpoint and cannot be measured from it, so it
			// is carried as ChainSnapshot.SourceLatency = null / Unknown and reported as such.
			//
			// The consequence, stated plainly because it matters: this score is an UPPER BOUND on
			// freshness. True staleness is the known age plus an unknown source latency.
			if (snapshot != null && snapshot.FeedTimeUtc != DateTime.MinValue)
			{
				q.DataAge = snapshot.FeedStampToParseGap;
				double minutes = q.DataAge.TotalMinutes;

				q.SourceLatencyKnown = snapshot.SourceLatencyStatus != SourceLatencyStatus.Unknown;

				// Full marks out to five minutes, decaying to zero by an hour, past which the
				// chain is describing a different session mood.
				q.DataFreshnessScore = minutes <= 5.0
					? 1.0
					: CurveQuality.Clamp01(1.0 - (minutes - 5.0) / 55.0);

				if (minutes > 45)
					q.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
						"Chain data was already {0:F0} minutes old when parsed.", minutes));

				if (!q.SourceLatencyKnown)
					q.Warnings.Add("Upstream source latency is UNKNOWN, so freshness is an upper bound: "
						+ "true market-data staleness is at least the age shown, and may be materially more.");
			}
			else
			{
				q.DataFreshnessScore = 0.5;
				q.Warnings.Add("No feed timestamp; freshness could not be assessed.");
			}

			// Filled in by ZeroGammaFinder once crossings are known; 1.0 means "nothing yet
			// suggests instability", which is the right prior for a curve with no crossings.
			q.NumericalStabilityScore = 1.0;

			return q;
		}
	}
}
