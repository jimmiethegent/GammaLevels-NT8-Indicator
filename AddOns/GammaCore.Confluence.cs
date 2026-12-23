using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>
	/// How a confluence region's aggregate magnitude was arrived at.
	/// </summary>
	/// <remarks>
	/// Reported alongside the number because the two are not comparable. A primitive sum counts
	/// each contract once; a cumulative aggregate is a restatement of the same contracts. Printing
	/// a magnitude without saying which it is would invite exactly the double-count this design
	/// exists to prevent.
	/// </remarks>
	public enum MagnitudeBasis
	{
		/// <summary>Summed over disjoint primitive buckets only. Every contract counted exactly once.</summary>
		PrimitiveDisjointSum = 0,

		/// <summary>Taken from a derived bucket that already aggregates the primitives.</summary>
		CumulativeAggregate = 1,

		/// <summary>No usable magnitude could be established.</summary>
		None = 2
	}

	/// <summary>Named components of a confluence region's score, all retained.</summary>
	public sealed class ConfluenceComponents
	{
		/// <summary>Independent primitive expiration sources, normalised. 0-1.</summary>
		public double IndependentEvidence;

		/// <summary>Distinct structural level types agreeing. 0-1.</summary>
		public double TypeDiversity;

		/// <summary>How tightly the contributing prices agree. 0-1.</summary>
		public double GeometricTightness;

		/// <summary>Share of contributing buckets' gamma involved. 0-1.</summary>
		public double MagnitudeWeight;

		/// <summary>Small credit for a derived bucket restating what the primitives already said.</summary>
		public double AggregateCorroboration;

		public override string ToString()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"independent {0:F3} types {1:F3} tightness {2:F3} magnitude {3:F3} aggregate {4:F3}",
				IndependentEvidence, TypeDiversity, GeometricTightness, MagnitudeWeight,
				AggregateCorroboration);
		}
	}

	/// <summary>
	/// A price region where structural candidates from distinct evidence sources agree.
	/// </summary>
	public sealed class ConfluenceZone
	{
		public double ConfluenceCenterSpx;
		public double LowerBoundSpx;
		public double UpperBoundSpx;

		public double Width { get { return UpperBoundSpx - LowerBoundSpx; } }

		/// <summary>Every level that contributed, in the order they were merged.</summary>
		public List<StructuralLevel> ContributingLevels = new List<StructuralLevel>();

		/// <summary>Every bucket key that contributed, primitive and derived alike.</summary>
		public List<string> ContributingBuckets = new List<string>();

		/// <summary>
		/// Only the <b>primitive</b> buckets whose own option population supports this region.
		/// </summary>
		/// <remarks>
		/// This is the honest count. A derived bucket such as 0-21 DTE is built by summing the
		/// primitives, so a level appearing in both 0DTE and 0-21 DTE is one observation reported
		/// twice, not two independent confirmations. Only entries here count as evidence.
		/// </remarks>
		public List<string> IndependentPrimitiveBuckets = new List<string>();

		/// <summary>Derived buckets that also showed this region. Corroboration, never evidence.</summary>
		public List<string> DerivedBuckets = new List<string>();

		public int IndependentEvidenceCount { get { return IndependentPrimitiveBuckets.Count; } }

		public List<StructuralLevelType> LevelTypes = new List<StructuralLevelType>();

		/// <summary>Aggregate gamma. Read <see cref="MagnitudeBasis"/> before comparing it to anything.</summary>
		public double TotalGammaContribution;

		public double TotalOiContribution;

		public MagnitudeBasis MagnitudeBasis;

		public ClusterDominantSide DominantSide;

		/// <summary>0-100. Trust in the calculation, never a measure of importance.</summary>
		public double CalculationConfidence;

		/// <summary>0-1 confluence score.</summary>
		public double ConfluenceScore;

		public ConfluenceComponents Components = new ConfluenceComponents();

		public double DistanceFromSpot;

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"centre {0:F2} [{1:F1}-{2:F1}] | independent {3} ({4}) | derived ({5}) | types {6} | "
				+ "gamma {7:E2} ({8}) | OI {9:F0} | {10} | score {11:F3} | confidence {12:F0} | dist {13:+0.0;-0.0;0.0}",
				ConfluenceCenterSpx, LowerBoundSpx, UpperBoundSpx,
				IndependentEvidenceCount, string.Join("+", IndependentPrimitiveBuckets.ToArray()),
				DerivedBuckets.Count == 0 ? "-" : string.Join("+", DerivedBuckets.ToArray()),
				LevelTypes.Count, TotalGammaContribution, MagnitudeBasis, TotalOiContribution,
				DominantSide, ConfluenceScore, CalculationConfidence, DistanceFromSpot);
		}

		public string DescribeContributors()
		{
			StringBuilder sb = new StringBuilder();

			foreach (StructuralLevel l in ContributingLevels)
				sb.AppendLine("      " + l.Describe());

			return sb.ToString();
		}
	}

	/// <summary>
	/// Groups structural candidates from genuinely distinct evidence sources into regions.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Merging is by price, not by bounds.</b> Phase 4 produced clusters up to 40 points wide
	/// near spot; overlapping bounds would merge almost everything into one region and the answer
	/// would be meaningless. Each level therefore contributes a single <i>anchor</i> price — the
	/// density peak for a cluster that has a meaningful interior, the weighted centre otherwise,
	/// and the strike or crossing price for a wall or flip — and two levels merge only when their
	/// anchors are close. Bounds are carried through as supporting information.
	/// </para>
	/// <para>
	/// <b>Derived buckets never inflate the evidence count.</b> See
	/// <see cref="ConfluenceZone.IndependentPrimitiveBuckets"/>.
	/// </para>
	/// </remarks>
	public sealed class ConfluenceDetector
	{
		private readonly GammaEngineOptions options;

		public ConfluenceDetector(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>
		/// The price at which a level participates in confluence.
		/// </summary>
		/// <remarks>
		/// A cluster's density peak is preferred over its weighted centre when the cluster has an
		/// interior worth locating, because the peak is where the structure actually concentrates.
		/// For a single-strike cluster the two are the same point anyway.
		/// </remarks>
		public static double AnchorOf(StructuralLevel level)
		{
			if (level.LevelType == StructuralLevelType.GammaCluster
				&& level.DensityPeakSpx.HasValue)
				return level.DensityPeakSpx.Value;

			return level.SourcePriceSpx;
		}

		/// <summary>
		/// Proximity tolerance for merging two anchors.
		/// </summary>
		/// <remarks>
		/// A single constant cannot serve every case, so the tolerance is the larger of an
		/// absolute floor and a multiple of the chain's measured strike spacing. On a 5-point SPX
		/// grid the spacing term is 5 points at the default multiple of 1.0; on a wider-spaced
		/// underlying it scales up automatically. Core width is added in only when both levels
		/// carry a core, since two broad structures whose cores overlap genuinely are the same
		/// region even if their peaks are a few points apart.
		/// </remarks>
		public double ToleranceFor(StructuralLevel a, StructuralLevel b, double strikeSpacing)
		{
			double spacingTerm = strikeSpacing > 0
				? strikeSpacing * options.ConfluenceSpacingMultiple
				: 0.0;

			double tolerance = Math.Max(options.ConfluenceDistancePoints, spacingTerm);

			// Two levels that each describe a core span may legitimately sit further apart.
			if (options.ConfluenceUsesCoreWidth
				&& a.CoreLowerSpx.HasValue && b.CoreLowerSpx.HasValue)
			{
				double halfCores = 0.5 * ((a.CoreUpperSpx.Value - a.CoreLowerSpx.Value)
					+ (b.CoreUpperSpx.Value - b.CoreLowerSpx.Value));

				tolerance = Math.Max(tolerance, halfCores * options.ConfluenceCoreWidthFactor);
			}

			return tolerance;
		}

		/// <summary>Builds confluence regions from every structural candidate in an analysis.</summary>
		public List<ConfluenceZone> Detect(IList<StructuralLevel> levels, BucketSet buckets,
			double referencePrice, double strikeSpacing)
		{
			List<ConfluenceZone> zones = new List<ConfluenceZone>();

			if (levels == null || levels.Count == 0)
				return zones;

			// Deterministic seed order: strongest evidence first, then by price. Agglomerating
			// from an arbitrary order would make the result depend on enumeration order.
			List<StructuralLevel> ordered = new List<StructuralLevel>(levels);

			ordered.Sort(delegate (StructuralLevel x, StructuralLevel y)
			{
				int byGamma = y.AbsoluteGamma.CompareTo(x.AbsoluteGamma);
				if (byGamma != 0) return byGamma;

				int byPrice = AnchorOf(x).CompareTo(AnchorOf(y));
				if (byPrice != 0) return byPrice;

				return string.CompareOrdinal(x.SnapshotLevelId, y.SnapshotLevelId);
			});

			List<List<StructuralLevel>> groups = new List<List<StructuralLevel>>();

			foreach (StructuralLevel level in ordered)
			{
				List<StructuralLevel> best = null;
				double bestDistance = double.MaxValue;

				foreach (List<StructuralLevel> group in groups)
				{
					// Compare against the group's seed, which is its strongest member. Chaining
					// off whichever member happens to be nearest would let a region creep across
					// the chain one small step at a time.
					StructuralLevel seed = group[0];
					double distance = Math.Abs(AnchorOf(level) - AnchorOf(seed));

					if (distance > ToleranceFor(level, seed, strikeSpacing))
						continue;

					if (distance < bestDistance)
					{
						bestDistance = distance;
						best = group;
					}
				}

				if (best != null)
					best.Add(level);
				else
					groups.Add(new List<StructuralLevel> { level });
			}

			foreach (List<StructuralLevel> group in groups)
				zones.Add(Finalise(group, buckets, referencePrice));

			zones.Sort(delegate (ConfluenceZone x, ConfluenceZone y)
			{
				int byScore = y.ConfluenceScore.CompareTo(x.ConfluenceScore);
				if (byScore != 0) return byScore;

				return x.ConfluenceCenterSpx.CompareTo(y.ConfluenceCenterSpx);
			});

			return zones;
		}

		private ConfluenceZone Finalise(List<StructuralLevel> group, BucketSet buckets, double referencePrice)
		{
			ConfluenceZone zone = new ConfluenceZone();

			double weightedSum = 0;
			double weight = 0;
			double lo = double.MaxValue;
			double hi = double.MinValue;

			double callGamma = 0;
			double putGamma = 0;

			foreach (StructuralLevel level in group)
			{
				zone.ContributingLevels.Add(level);

				if (!zone.ContributingBuckets.Contains(level.ExpirationBucket))
					zone.ContributingBuckets.Add(level.ExpirationBucket);

				if (!zone.LevelTypes.Contains(level.LevelType))
					zone.LevelTypes.Add(level.LevelType);

				double anchor = AnchorOf(level);

				// Weighted by gamma so a large structure locates the region and a small one only
				// nudges it. A flip carries no gamma, so it is given a small nominal weight
				// rather than none: it should participate without dominating.
				double w = level.AbsoluteGamma > 0 ? level.AbsoluteGamma : 1.0;

				weightedSum += anchor * w;
				weight += w;

				double levelLo = level.CoreLowerSpx.HasValue ? level.CoreLowerSpx.Value : level.LowerBoundSpx;
				double levelHi = level.CoreUpperSpx.HasValue ? level.CoreUpperSpx.Value : level.UpperBoundSpx;

				if (levelLo < lo) lo = levelLo;
				if (levelHi > hi) hi = levelHi;
			}

			zone.ConfluenceCenterSpx = weight > 0 ? weightedSum / weight : group[0].SourcePriceSpx;
			zone.LowerBoundSpx = lo;
			zone.UpperBoundSpx = hi;
			zone.DistanceFromSpot = zone.ConfluenceCenterSpx - referencePrice;

			// ---- Bucket lineage: the double-count guard --------------------------
			foreach (string key in zone.ContributingBuckets)
			{
				ExpirationBucket bucket = buckets != null ? buckets.Find(key) : null;

				if (bucket != null && bucket.IsCumulative)
					zone.DerivedBuckets.Add(key);
				else
					zone.IndependentPrimitiveBuckets.Add(key);
			}

			zone.IndependentPrimitiveBuckets.Sort(StringComparer.Ordinal);
			zone.DerivedBuckets.Sort(StringComparer.Ordinal);

			// ---- Magnitude, counting every contract exactly once -----------------
			// Summed over PRIMITIVE buckets only. Adding a derived bucket's gamma on top would
			// count the same contracts a second time, since the derived bucket IS the sum of
			// those primitives.
			foreach (StructuralLevel level in group)
			{
				ExpirationBucket bucket = buckets != null ? buckets.Find(level.ExpirationBucket) : null;

				if (bucket != null && bucket.IsCumulative)
					continue;

				zone.TotalGammaContribution += level.AbsoluteGamma;
				zone.TotalOiContribution += level.OpenInterest;

				if (level.RawGamma > 0) callGamma += level.RawGamma;
				else putGamma += Math.Abs(level.RawGamma);
			}

			if (zone.IndependentPrimitiveBuckets.Count > 0)
			{
				zone.MagnitudeBasis = MagnitudeBasis.PrimitiveDisjointSum;
			}
			else if (zone.DerivedBuckets.Count > 0)
			{
				// Only derived evidence present, so the aggregate is the only magnitude there is.
				foreach (StructuralLevel level in group)
				{
					zone.TotalGammaContribution += level.AbsoluteGamma;
					zone.TotalOiContribution += level.OpenInterest;

					if (level.RawGamma > 0) callGamma += level.RawGamma;
					else putGamma += Math.Abs(level.RawGamma);
				}

				zone.MagnitudeBasis = MagnitudeBasis.CumulativeAggregate;
			}
			else
			{
				zone.MagnitudeBasis = MagnitudeBasis.None;
			}

			double ratio = options.ClusterDominanceRatio;

			zone.DominantSide = callGamma > putGamma * ratio ? ClusterDominantSide.Call
				: putGamma > callGamma * ratio ? ClusterDominantSide.Put
				: ClusterDominantSide.Balanced;

			// Confidence is the WORST contributor's, not the average: a region is only as
			// trustworthy as the least trustworthy calculation supporting it.
			double confidence = 100.0;

			foreach (StructuralLevel level in group)
				if (level.CalculationConfidence < confidence)
					confidence = level.CalculationConfidence;

			zone.CalculationConfidence = confidence;

			Score(zone, buckets);

			return zone;
		}

		/// <summary>
		/// Scores a region on how much genuinely independent evidence supports it.
		/// </summary>
		/// <remarks>
		/// <para>Five components, weighted:</para>
		/// <list type="bullet">
		/// <item><description><b>Independent evidence 0.45.</b> The dominant term, and the whole
		/// point. Counts distinct <i>primitive</i> expiration buckets only, saturating against
		/// <see cref="GammaEngineOptions.ConfluenceEvidenceSaturation"/>. 0DTE + 1-5 + 11-21 is
		/// three genuinely different option populations agreeing on a price; 0DTE + 0-21 is one
		/// population reported twice and scores as one.</description></item>
		/// <item><description><b>Type diversity 0.20.</b> A put wall, a cluster peak and a gamma
		/// flip landing together is stronger than three clusters landing together, because the
		/// three types are derived by different calculations from different aspects of the
		/// chain.</description></item>
		/// <item><description><b>Geometric tightness 0.15.</b> Anchors within a point of each
		/// other agree more precisely than anchors spread across the tolerance.</description></item>
		/// <item><description><b>Magnitude 0.15.</b> Confluence of large structures matters more
		/// than confluence of small ones.</description></item>
		/// <item><description><b>Aggregate corroboration 0.05.</b> A derived bucket showing the
		/// same region is mildly reassuring — it confirms the aggregation did not cancel the
		/// structure out — but it is deliberately the smallest weight and it saturates at one
		/// derived bucket, because it is not new information.</description></item>
		/// </list>
		/// <b>These weights are a starting hypothesis, not an empirical result.</b>
		/// </remarks>
		private void Score(ConfluenceZone zone, BucketSet buckets)
		{
			ConfluenceComponents k = zone.Components;

			// Saturation is capped by the primitives the configuration actually has, not just by
			// the configured constant. A bucket spec of "0" alone exposes one primitive, so
			// IndependentEvidenceCount can never exceed 1; dividing by a fixed 3 pinned the
			// dominant 0.45-weight term at a third of its range and cost every zone roughly 30
			// points of score, which pushed most of them under DisplayMinimumStrength and emptied
			// the chart. The term asks how much of the available independent evidence agrees, and
			// "all of it" has to be able to score full marks even when the user narrowed what is
			// available. Narrowing still costs -- fewer buckets means fewer chances to disagree --
			// but it is no longer an unreachable ceiling.
			double saturation = Math.Max(1.0, options.ConfluenceEvidenceSaturation);

			int availablePrimitives = buckets != null ? buckets.Primitives.Count : 0;

			if (availablePrimitives > 0)
				saturation = Math.Min(saturation, availablePrimitives);

			k.IndependentEvidence = CurveQuality.Clamp01(zone.IndependentEvidenceCount / saturation);

			k.TypeDiversity = CurveQuality.Clamp01((zone.LevelTypes.Count - 1) / 2.0);

			// Tightness: 1 when every anchor coincides, falling to 0 at the widest spread the
			// tolerance would have allowed.
			double spread = 0;
			double centre = zone.ConfluenceCenterSpx;

			foreach (StructuralLevel level in zone.ContributingLevels)
			{
				double d = Math.Abs(AnchorOf(level) - centre);
				if (d > spread) spread = d;
			}

			double reference = Math.Max(options.ConfluenceDistancePoints, 1.0);
			k.GeometricTightness = zone.ContributingLevels.Count > 1
				? CurveQuality.Clamp01(1.0 - spread / reference)
				: 0.0;

			// Magnitude: mean gamma share across contributing levels, which is already
			// bucket-normalised so buckets of very different size stay comparable.
			double shareSum = 0;
			int shareCount = 0;

			foreach (StructuralLevel level in zone.ContributingLevels)
			{
				if (level.GammaShare <= 0)
					continue;

				shareSum += level.GammaShare;
				shareCount++;
			}

			k.MagnitudeWeight = shareCount > 0
				? CurveQuality.Clamp01(shareSum / shareCount / options.ConfluenceMagnitudeReferenceShare)
				: 0.0;

			k.AggregateCorroboration = zone.DerivedBuckets.Count > 0 ? 1.0 : 0.0;

			zone.ConfluenceScore =
				options.ConfluenceIndependentWeight * k.IndependentEvidence
				+ options.ConfluenceTypeWeight * k.TypeDiversity
				+ options.ConfluenceTightnessWeight * k.GeometricTightness
				+ options.ConfluenceMagnitudeWeight * k.MagnitudeWeight
				+ options.ConfluenceAggregateWeight * k.AggregateCorroboration;
		}
	}
}
