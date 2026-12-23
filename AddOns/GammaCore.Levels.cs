using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>What kind of structure a candidate level was derived from.</summary>
	public enum StructuralLevelType
	{
		GammaFlip = 0,
		CallWall = 1,
		PutWall = 2,
		GammaCluster = 3
	}

	/// <summary>
	/// A candidate structural level, in the underlying's own price space.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The common representation that Phase 5 will feed into persistence matching, cross-bucket
	/// confluence and the final 0-100 LevelStrengthScore. Every producer in Phase 4 — the flip
	/// finder, both wall detectors, the cluster builder — emits these, so later phases can work
	/// against one type rather than four.
	/// </para>
	/// <para>
	/// <b>The SPX price is authoritative.</b> There is no ES field here and no basis. The
	/// translation onto a futures chart needs live market data from NinjaTrader, and putting it
	/// in Core would either couple Core to NinjaTrader or invite a fabricated basis. Phase 6
	/// adds the translation alongside the error bar it deserves; until then a level is an SPX
	/// price and says so.
	/// </para>
	/// <para>
	/// <see cref="CalculationConfidence"/> travels with the level but is deliberately not folded
	/// into any ranking. Whether a structure matters and whether today's calculation of it can be
	/// trusted are different questions with different answers.
	/// </para>
	/// </remarks>
	public sealed class StructuralLevel
	{
		/// <summary>
		/// Identity of this level <b>within one snapshot</b>: bucket, type and ordinal.
		/// </summary>
		/// <remarks>
		/// Deliberately NOT the persistent identity. An ordinal is a rank, and ranks change
		/// between snapshots as gamma shifts — the second-largest put cluster becoming the largest
		/// would silently rename it, and any history keyed on that name would be lost. This
		/// identifies a row in one snapshot; <see cref="PersistentRegionId"/> identifies the
		/// structure across time and is assigned by the persistence matcher, not here.
		/// </remarks>
		public string SnapshotLevelId;

		/// <summary>Rank within its bucket and type. Part of the snapshot id, never of the persistent one.</summary>
		public int Ordinal;

		/// <summary>
		/// Identity of the structural region this level was matched to across snapshots.
		/// </summary>
		/// <remarks>Null until the persistence matcher assigns one.</remarks>
		public string PersistentRegionId;

		/// <summary>The price the maths produced, in SPX index points. Authoritative.</summary>
		public double SourcePriceSpx;

		/// <summary>Density peak, for a cluster with a meaningful interior. Null otherwise.</summary>
		public double? DensityPeakSpx;

		/// <summary>Core span lower edge, for a cluster with a meaningful interior.</summary>
		public double? CoreLowerSpx;

		/// <summary>Core span upper edge, for a cluster with a meaningful interior.</summary>
		public double? CoreUpperSpx;

		/// <summary>
		/// The price at which this level participates in confluence and persistence matching.
		/// </summary>
		/// <remarks>
		/// The density peak when the level is a cluster with an interior worth locating, the
		/// source price otherwise. Merging broad clusters on their bounds would join almost
		/// everything near spot into one region; the anchor is a single price, so proximity means
		/// what it says.
		/// </remarks>
		public double AnchorPriceSpx
		{
			get { return DensityPeakSpx.HasValue ? DensityPeakSpx.Value : SourcePriceSpx; }
		}

		/// <summary>Lower edge of the region this level represents. Equals the source price for a point level.</summary>
		public double LowerBoundSpx;

		/// <summary>Upper edge of the region this level represents.</summary>
		public double UpperBoundSpx;

		public StructuralLevelType LevelType;

		/// <summary>Key of the expiration bucket this level was derived from.</summary>
		public string ExpirationBucket;

		/// <summary>Signed net estimated dealer gamma exposure associated with this level.</summary>
		public double RawGamma;

		/// <summary>Unsigned gamma exposure associated with this level.</summary>
		public double AbsoluteGamma;

		/// <summary>Share of the bucket's absolute gamma. Zero for a gamma flip, which is a curve property.</summary>
		public double GammaShare;

		public double OpenInterest;
		public double OiShare;

		/// <summary>Signed distance from the reference price. Negative is below.</summary>
		public double DistanceFromSpot;

		/// <summary>0-100. How much to trust the calculation, NOT how important the level is.</summary>
		public double CalculationConfidence;

		/// <summary>
		/// Provisional within-bucket ordering, 0-1.
		/// </summary>
		/// <remarks>
		/// <b>Not</b> the LevelStrengthScore. That is a normalised 0-100 figure across buckets
		/// which needs persistence and confluence as inputs, and neither exists until Phase 5.
		/// Naming it separately is what stops it being mistaken for the finished article.
		/// </remarks>
		public double ProvisionalRank;

		/// <summary>Named score components, kept so a ranking can be interrogated.</summary>
		public Dictionary<string, double> DiagnosticComponents = new Dictionary<string, double>();

		/// <summary>Plain-language account of why this level exists and where it ranked.</summary>
		public string Explanation;

		/// <summary>Structural character, for a cluster-derived level.</summary>
		public ClusterCharacter? Character;

		/// <summary>Width of the region, zero for a point level.</summary>
		public double Width { get { return UpperBoundSpx - LowerBoundSpx; } }

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"{0,-12} SPX {1,9:F2} [{2:F0}-{3:F0}] {4,-8} | gamma {5:E2} ({6:P1}) | OI {7,9:F0} ({8:P1}) "
				+ "| dist {9,8:F1} | rank {10:F4} | confidence {11:F0}",
				LevelType, SourcePriceSpx, LowerBoundSpx, UpperBoundSpx, ExpirationBucket,
				RawGamma, GammaShare, OpenInterest, OiShare, DistanceFromSpot,
				ProvisionalRank, CalculationConfidence);
		}

		// ---- Factories -------------------------------------------------------

		public static StructuralLevel FromWall(WallCandidate c, StrikeGammaProfile profile, double confidence)
		{
			StructuralLevel level = new StructuralLevel
			{
				SourcePriceSpx = c.Strike,
				LowerBoundSpx = c.Strike,
				UpperBoundSpx = c.Strike,
				LevelType = c.Side == WallSide.Call ? StructuralLevelType.CallWall : StructuralLevelType.PutWall,
				ExpirationBucket = c.BucketKey,
				RawGamma = c.GammaExposure,
				AbsoluteGamma = c.AbsoluteGammaExposure,
				GammaShare = profile != null && profile.TotalAbsoluteGamma > 0
					? c.AbsoluteGammaExposure / profile.TotalAbsoluteGamma : 0,
				OpenInterest = c.OpenInterest,
				OiShare = c.ShareOfSideOi,
				DistanceFromSpot = c.DistanceFromSpot,
				CalculationConfidence = confidence,
				ProvisionalRank = c.ProvisionalRank,
				Explanation = c.Explanation
			};

			// If the wall sits inside a cluster, the cluster's extent is the region it represents.
			if (c.ClusterCenter.HasValue)
			{
				level.DiagnosticComponents["clusterCenter"] = c.ClusterCenter.Value;
				level.DiagnosticComponents["clusterGammaShare"] = c.ClusterGammaShare;
			}

			level.DiagnosticComponents["gammaShare"] = c.Components.GammaShare;
			level.DiagnosticComponents["concentration"] = c.Components.Concentration;
			level.DiagnosticComponents["rawConcentration"] = c.Components.RawConcentration;
			level.DiagnosticComponents["oiShare"] = c.Components.OpenInterestShare;
			level.DiagnosticComponents["neighbourhood"] = c.Components.NeighbourhoodSupport;
			level.DiagnosticComponents["rawNeighbourhoodConcentration"] = c.Components.RawNeighbourhoodConcentration;
			level.DiagnosticComponents["distance"] = c.Components.DistanceRelevance;
			level.DiagnosticComponents["shareOfSideGamma"] = c.ShareOfSideGamma;
			level.DiagnosticComponents["absGammaPercentile"] = c.AbsGammaPercentile;

			return level;
		}

		public static StructuralLevel FromCluster(GammaCluster cluster, double confidence)
		{
			StructuralLevel level = new StructuralLevel
			{
				SourcePriceSpx = cluster.WeightedCenter,
				LowerBoundSpx = cluster.LowerBound,
				UpperBoundSpx = cluster.UpperBound,
				LevelType = StructuralLevelType.GammaCluster,
				ExpirationBucket = cluster.BucketKey,
				RawGamma = cluster.NetGammaExposure,
				AbsoluteGamma = cluster.AbsoluteGammaExposure,
				GammaShare = cluster.GammaShareOfBucket,
				OpenInterest = cluster.TotalOpenInterest,
				OiShare = cluster.OiShareOfBucket,
				DistanceFromSpot = cluster.DistanceFromSpot,
				CalculationConfidence = confidence,
				Character = cluster.Character,
				Explanation = cluster.Describe()
			};

			if (cluster.DensityPeakIsMeaningful)
			{
				level.DensityPeakSpx = cluster.GammaDensityPeak;
				level.CoreLowerSpx = cluster.CoreLowerBound;
				level.CoreUpperSpx = cluster.CoreUpperBound;
			}

			level.DiagnosticComponents["densityPeak"] = cluster.GammaDensityPeak;
			level.DiagnosticComponents["coreWidth"] = cluster.CoreWidth;
			level.DiagnosticComponents["coreGammaShare"] = cluster.CoreGammaShare;
			level.DiagnosticComponents["densityBandwidth"] = cluster.DensityBandwidth;

			level.DiagnosticComponents["strikeCount"] = cluster.StrikeCount;
			level.DiagnosticComponents["width"] = cluster.Width;
			level.DiagnosticComponents["callGamma"] = cluster.CallGammaExposure;
			level.DiagnosticComponents["putGamma"] = cluster.PutGammaExposure;
			level.DiagnosticComponents["callOi"] = cluster.CallOpenInterest;
			level.DiagnosticComponents["putOi"] = cluster.PutOpenInterest;
			level.DiagnosticComponents["spansSpot"] = cluster.SpansSpot ? 1 : 0;

			return level;
		}

		public static StructuralLevel FromZeroCrossing(ZeroCrossing crossing, string bucketKey)
		{
			StructuralLevel level = new StructuralLevel
			{
				SourcePriceSpx = crossing.Price,
				LowerBoundSpx = crossing.Price,
				UpperBoundSpx = crossing.Price,
				LevelType = StructuralLevelType.GammaFlip,
				ExpirationBucket = bucketKey,
				// A flip is a property of the aggregate curve, not of gamma anchored at a strike,
				// so there is no share of bucket gamma to report and reporting zero is correct.
				RawGamma = 0,
				AbsoluteGamma = 0,
				GammaShare = 0,
				OpenInterest = 0,
				OiShare = 0,
				DistanceFromSpot = crossing.DistanceFromReference,
				CalculationConfidence = crossing.ConfidenceScore,
				ProvisionalRank = crossing.RelevanceScore,
				Explanation = crossing.Describe()
			};

			level.DiagnosticComponents["slope"] = crossing.Slope;
			level.DiagnosticComponents["normalizedSlope"] = crossing.NormalizedSlope;
			level.DiagnosticComponents["relevanceFromSlope"] = crossing.RelevanceFromSlope;
			level.DiagnosticComponents["relevanceFromMagnitude"] = crossing.RelevanceFromMagnitude;
			level.DiagnosticComponents["relevanceFromCoverage"] = crossing.RelevanceFromCoverage;
			level.DiagnosticComponents["relevanceFromProximity"] = crossing.RelevanceFromProximity;

			return level;
		}
	}
}
