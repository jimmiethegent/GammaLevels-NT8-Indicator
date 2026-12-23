using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>Everything computed for one expiration bucket.</summary>
	public sealed class BucketAnalysis
	{
		public ExpirationBucket Bucket;

		/// <summary>Contracts assigned to this bucket that survived the open-interest floor.</summary>
		public List<OptionContract> Contracts = new List<OptionContract>();

		public int RepriceableContracts;

		public StrikeGammaProfile Profile;
		public GammaCurve Curve;
		public ZeroGammaResult ZeroGamma;

		public WallResult CallWalls;
		public WallResult PutWalls;

		public List<GammaCluster> Clusters = new List<GammaCluster>();

		/// <summary>Every structural candidate this bucket produced, in one common form.</summary>
		public List<StructuralLevel> Levels = new List<StructuralLevel>();

		/// <summary>0-100 calculation confidence for this bucket. Never an importance measure.</summary>
		public double CalculationConfidence
		{
			get { return Curve != null && Curve.Quality != null ? Curve.Quality.CalculationConfidenceScore : 0.0; }
		}

		public bool IsEmpty { get { return Profile == null || Profile.Strikes.Count == 0; } }

		/// <summary>Clusters whose character is call-dominant or net positive, largest first.</summary>
		public List<GammaCluster> PositiveClusters
		{
			get { return FilterClusters(true); }
		}

		/// <summary>Clusters whose character is put-dominant or net negative, largest first.</summary>
		public List<GammaCluster> NegativeClusters
		{
			get { return FilterClusters(false); }
		}

		private List<GammaCluster> FilterClusters(bool positive)
		{
			List<GammaCluster> list = new List<GammaCluster>();

			for (int i = 0; i < Clusters.Count; i++)
			{
				GammaCluster c = Clusters[i];

				bool isPositive = c.Character == ClusterCharacter.CallDominant
					|| c.Character == ClusterCharacter.PositiveGamma;

				bool isNegative = c.Character == ClusterCharacter.PutDominant
					|| c.Character == ClusterCharacter.NegativeGamma;

				if (positive && isPositive) list.Add(c);
				if (!positive && isNegative) list.Add(c);
			}

			return list;
		}
	}

	/// <summary>Everything the engine produces from one chain snapshot.</summary>
	public sealed class GammaAnalysis
	{
		public ChainSnapshot Snapshot;
		public ChainCoverage Coverage;
		public GammaEngineOptions Options;
		public BucketSet Buckets;

		/// <summary>Per-bucket results, primitives first then cumulatives, in declaration order.</summary>
		public List<BucketAnalysis> BucketResults = new List<BucketAnalysis>();

		/// <summary>Whole-chain curve and crossings, ignoring bucket boundaries.</summary>
		public GammaCurve Curve;
		public ZeroGammaResult ZeroGamma;

		public int AggregatedContracts;
		public int RepriceableContracts;
		public double UnderlyingPrice;
		public DateTime BuiltUtc;
		public TimeSpan BuildDuration;

		/// <summary>Named stage timings, in milliseconds.</summary>
		public Dictionary<string, double> StageTimingsMs = new Dictionary<string, double>();

		/// <summary>Every structural candidate from every bucket, in one list.</summary>
		public List<StructuralLevel> AllLevels = new List<StructuralLevel>();

		/// <summary>Confluence regions, strongest first.</summary>
		public List<ConfluenceZone> ConfluenceZones = new List<ConfluenceZone>();

		/// <summary>Final scored levels, strongest first.</summary>
		public List<ScoredLevel> ScoredLevels = new List<ScoredLevel>();

		/// <summary>Persistence outcome for this snapshot, when a store was supplied.</summary>
		public PersistenceResult Persistence;

		/// <summary>Measured median strike spacing of the whole chain. Drives every tolerance.</summary>
		public double StrikeSpacing;

		/// <summary>
		/// Calculation confidence for the whole-chain curve, 0-100.
		/// </summary>
		/// <remarks>
		/// Entirely separate from any level's structural importance. It answers "can I trust this
		/// calculation", never "is this a powerful level".
		/// </remarks>
		public double CalculationConfidenceScore
		{
			get { return Curve != null && Curve.Quality != null ? Curve.Quality.CalculationConfidenceScore : 0.0; }
		}

		public BucketAnalysis Bucket(string key)
		{
			for (int i = 0; i < BucketResults.Count; i++)
				if (string.Equals(BucketResults[i].Bucket.Key, key, StringComparison.OrdinalIgnoreCase))
					return BucketResults[i];

			return null;
		}

		/// <summary>Full diagnostic dump: assumptions, chain, curve, crossings, and every bucket.</summary>
		public string DescribeDiagnostics()
		{
			StringBuilder sb = new StringBuilder(8192);

			sb.AppendLine("=== Model assumptions ===");
			sb.AppendLine(Options.DescribeAssumptions());
			sb.AppendLine();

			sb.AppendLine("=== Chain ===");
			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"symbol {0}  underlying {1:F2}  payload rows {2}",
				Snapshot.Symbol, Snapshot.UnderlyingPrice, Snapshot.TotalContractsInPayload));
			sb.AppendLine(Snapshot.DescribeFreshness(BuiltUtc));
			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"strikes loaded {0:F0} .. {1:F0}   grid {2:F0} .. {3:F0}   representative IV {4:P2}",
				Snapshot.MinStrikeLoaded, Snapshot.MaxStrikeLoaded,
				Curve.MinPrice, Curve.MaxPrice, Snapshot.RepresentativeIv));
			sb.AppendLine(Coverage.Describe());
			sb.AppendLine();

			sb.AppendLine("=== Buckets ===");
			sb.AppendLine(Buckets.Describe());
			sb.AppendLine();

			sb.AppendLine("=== Whole-chain curve ===");
			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"{0} nodes at {1:F2} pt  |  {2} repriceable contracts  |  net gamma at spot {3:E3}",
				Curve.Prices.Length, Curve.StepPoints, Curve.ContributingContracts,
				ZeroGamma.NetGammaAtReference));
			sb.AppendLine(Curve.Quality.Describe());

			for (int i = 0; i < Curve.Quality.Warnings.Count; i++)
				sb.AppendLine("  ! " + Curve.Quality.Warnings[i]);

			sb.AppendLine("crossings: " + ZeroGamma.CrossingCount + " -- " + ZeroGamma.PrimarySelectionReason);

			foreach (ZeroCrossing zc in ZeroGamma.All)
				sb.AppendLine("  " + (ReferenceEquals(zc, ZeroGamma.Primary) ? "* " : "  ") + zc.Describe());

			sb.AppendLine();

			if (StageTimingsMs.Count > 0)
			{
				sb.AppendLine("=== Timings ===");
				foreach (KeyValuePair<string, double> kv in StageTimingsMs)
					sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  {0,-28} {1,7:F1} ms", kv.Key, kv.Value));
				sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
					"  {0,-28} {1,7:F1} ms", "TOTAL", BuildDuration.TotalMilliseconds));
				sb.AppendLine();
			}

			return sb.ToString();
		}
	}

	/// <summary>
	/// Chain in; curve, crossings, per-strike profiles, walls and clusters out, per expiration
	/// bucket.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Deterministic and free of ambient state. The clock arrives through
	/// <see cref="GammaEngineOptions.UtcNow"/>; nothing here reads a chart, a file or a network.
	/// </para>
	/// <para>
	/// <b>Cumulative buckets are derived, not repriced.</b> Only primitive buckets get a curve
	/// sweep and a profile build. A cumulative bucket's curve is the element-wise sum of its
	/// components' curves, and its profile is the per-strike sum of theirs. Both are exact, not
	/// approximations: dollar gamma at a price and at a strike are plain sums over contracts, and
	/// the primitives partition the contracts. This is what keeps 0-21 DTE free.
	/// </para>
	/// </remarks>
	public sealed class GammaEngine
	{
		private readonly GammaEngineOptions options;

		public GammaEngine(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			options.Validate();
			this.options = options;
		}

		public GammaAnalysis Analyze(ChainSnapshot snapshot)
		{
			if (snapshot == null)
				throw new ArgumentNullException("snapshot");

			DateTime started = options.UtcNow();
			System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();

			GammaAnalysis analysis = new GammaAnalysis
			{
				Snapshot = snapshot,
				Options = options,
				UnderlyingPrice = snapshot.UnderlyingPrice
			};

			double spot = snapshot.UnderlyingPrice;

			// ---- Normalize -------------------------------------------------------
			ChainNormalizer normalizer = new ChainNormalizer(options);
			ChainCoverage coverage = normalizer.Normalize(snapshot);
			analysis.Coverage = coverage;
			Record(analysis, "normalize", sw);

			// ---- Open-interest floor --------------------------------------------
			// Applied here rather than during parsing so coverage statistics describe the whole
			// chain. A chain whose open interest mostly sits below the floor is worth reporting,
			// not silently discarding.
			List<OptionContract> aggregated = new List<OptionContract>(snapshot.Contracts.Count);

			for (int i = 0; i < snapshot.Contracts.Count; i++)
			{
				OptionContract c = snapshot.Contracts[i];

				if ((c.Flags & ContractFlags.Excluded) != 0)
					continue;

				if (c.OpenInterest < options.MinOpenInterest)
				{
					coverage.ContractsBelowMinOpenInterest++;
					continue;
				}

				aggregated.Add(c);
			}

			analysis.AggregatedContracts = aggregated.Count;

			for (int i = 0; i < aggregated.Count; i++)
				if (aggregated[i].IsRepriceable && aggregated[i].OpenInterest > 0)
					analysis.RepriceableContracts++;

			// ---- Whole-chain curve and crossings --------------------------------
			GammaCurveBuilder builder = new GammaCurveBuilder(options);
			Repricer wholeChain = new Repricer(aggregated, options);

			analysis.Curve = builder.Build(aggregated, spot, spot, coverage, snapshot, wholeChain);
			Record(analysis, "whole-chain curve", sw);

			analysis.ZeroGamma = new ZeroGammaFinder(options)
				.Find(analysis.Curve, spot, wholeChain.NetGammaAt);
			Record(analysis, "whole-chain crossings", sw);

			// ---- Buckets ---------------------------------------------------------
			BucketSet buckets = BucketSet.Parse(options.BucketSpec);
			analysis.Buckets = buckets;
			buckets.Assign(aggregated);
			Record(analysis, "bucket assignment", sw);

			List<List<OptionContract>> byBucket = new List<List<OptionContract>>();

			for (int i = 0; i < buckets.Primitives.Count; i++)
				byBucket.Add(new List<OptionContract>());

			for (int i = 0; i < aggregated.Count; i++)
			{
				int idx = aggregated[i].PrimitiveBucketIndex;

				if (idx >= 0)
					byBucket[idx].Add(aggregated[i]);
			}

			StrikeProfileBuilder profileBuilder = new StrikeProfileBuilder(options);
			Dictionary<string, BucketAnalysis> primitiveResults = new Dictionary<string, BucketAnalysis>();

			for (int i = 0; i < buckets.Primitives.Count; i++)
			{
				ExpirationBucket bucket = buckets.Primitives[i];
				BucketAnalysis result = AnalyzePrimitive(bucket, byBucket[i], spot, coverage, snapshot,
					builder, profileBuilder);

				primitiveResults[bucket.Key] = result;
				analysis.BucketResults.Add(result);
			}

			Record(analysis, "primitive buckets", sw);

			foreach (ExpirationBucket cumulative in buckets.Cumulatives)
			{
				BucketAnalysis result = DeriveCumulative(cumulative, primitiveResults, spot, coverage,
					snapshot, profileBuilder);

				analysis.BucketResults.Add(result);
			}

			Record(analysis, "cumulative buckets", sw);

			// ---- Collect every candidate and give it a snapshot identity ---------
			AssignSnapshotIds(analysis);
			analysis.StrikeSpacing = MedianSpacing(analysis);

			// ---- Confluence, before persistence ----------------------------------
			// Built first because a confluence region is the thing persistence tracks: matching
			// individual bucket levels across sessions would fragment one structure into four.
			analysis.ConfluenceZones = new ConfluenceDetector(options)
				.Detect(analysis.AllLevels, buckets, spot, analysis.StrikeSpacing);

			Record(analysis, "confluence", sw);

			DateTime finished = options.UtcNow();
			analysis.BuiltUtc = finished;
			analysis.BuildDuration = TimeSpan.FromMilliseconds(sw.Elapsed.TotalMilliseconds);

			return analysis;
		}

		/// <summary>
		/// Gives every candidate a within-snapshot identity and gathers them into one list.
		/// </summary>
		/// <remarks>
		/// The ordinal is a rank and belongs only to this snapshot. The persistent identity is
		/// assigned by the persistence matcher and is deliberately not derived from it, because a
		/// rank changing between snapshots would silently rename the structure and orphan its
		/// history.
		/// </remarks>
		private static void AssignSnapshotIds(GammaAnalysis analysis)
		{
			foreach (BucketAnalysis b in analysis.BucketResults)
			{
				Dictionary<StructuralLevelType, int> ordinals = new Dictionary<StructuralLevelType, int>();

				foreach (StructuralLevel level in b.Levels)
				{
					int next;
					ordinals.TryGetValue(level.LevelType, out next);
					ordinals[level.LevelType] = next + 1;

					level.Ordinal = next;
					level.SnapshotLevelId = string.Format(CultureInfo.InvariantCulture,
						"{0}:{1}:{2}", b.Bucket.Key, level.LevelType, next);

					analysis.AllLevels.Add(level);
				}
			}
		}

		/// <summary>Widest measured median strike spacing across the buckets.</summary>
		private static double MedianSpacing(GammaAnalysis analysis)
		{
			double spacing = 0;

			foreach (BucketAnalysis b in analysis.BucketResults)
				if (b.Profile != null && b.Profile.MedianStrikeSpacing > spacing)
					spacing = b.Profile.MedianStrikeSpacing;

			return spacing;
		}

		/// <summary>
		/// Folds this analysis into persistent history and produces the final scored levels.
		/// </summary>
		/// <remarks>
		/// Separate from <see cref="Analyze"/> because it mutates stored state. A caller running a
		/// what-if analysis must be able to do so without writing history.
		/// </remarks>
		public void ApplyPersistenceAndScore(GammaAnalysis analysis, ILevelStore store, string storeKey,
			DateTime sessionDate, double expectedMovePoints)
		{
			if (analysis == null)
				throw new ArgumentNullException("analysis");

			List<LevelRegion> stored = store != null
				? store.Load(storeKey)
				: new List<LevelRegion>();

			PersistenceTracker tracker = new PersistenceTracker(options);

			// Persistence tracks CONFLUENCE REGIONS, not individual bucket levels. One structure
			// seen in three buckets is one region supported by three pieces of evidence; matching
			// the bucket levels individually would fragment its history three ways and then count
			// the fragments as if they were independent.
			List<StructuralLevel> zoneLevels = new List<StructuralLevel>();

			foreach (ConfluenceZone zone in analysis.ConfluenceZones)
				zoneLevels.Add(RepresentativeOf(zone));

			analysis.Persistence = tracker.Update(stored, zoneLevels, sessionDate,
				options.UtcNow(), analysis.StrikeSpacing);

			double referenceGamma = 0;

			foreach (ConfluenceZone zone in analysis.ConfluenceZones)
				if (zone.TotalGammaContribution > referenceGamma)
					referenceGamma = zone.TotalGammaContribution;

			StrengthScorer scorer = new StrengthScorer(options);

			for (int i = 0; i < analysis.ConfluenceZones.Count; i++)
			{
				ConfluenceZone zone = analysis.ConfluenceZones[i];
				LevelRegion history = FindRegion(stored, zoneLevels[i].PersistentRegionId);

				StrengthComponents components;
				double strength = scorer.Score(zone, history, analysis.UnderlyingPrice,
					referenceGamma, expectedMovePoints, out components);

				if (history != null)
				{
					history.CurrentStrengthScore = strength;

					if (strength > history.PeakStrengthScore)
						history.PeakStrengthScore = strength;
				}

				analysis.ScoredLevels.Add(new ScoredLevel
				{
					Zone = zone,
					Region = history,
					LevelStrengthScore = strength,
					CalculationConfidenceScore = zone.CalculationConfidence,
					Components = components
				});
			}

			analysis.ScoredLevels.Sort(delegate (ScoredLevel a, ScoredLevel b)
			{
				int byStrength = b.LevelStrengthScore.CompareTo(a.LevelStrengthScore);
				if (byStrength != 0) return byStrength;

				return a.Zone.ConfluenceCenterSpx.CompareTo(b.Zone.ConfluenceCenterSpx);
			});

			if (store != null)
				store.Save(storeKey, tracker.Prune(stored, sessionDate));
		}

		private static LevelRegion FindRegion(List<LevelRegion> regions, string id)
		{
			if (id == null)
				return null;

			foreach (LevelRegion r in regions)
				if (string.Equals(r.Id, id, StringComparison.Ordinal))
					return r;

			return null;
		}

		/// <summary>Collapses a confluence region into one level, for matching and history.</summary>
		private static StructuralLevel RepresentativeOf(ConfluenceZone zone)
		{
			StructuralLevel strongest = null;

			foreach (StructuralLevel l in zone.ContributingLevels)
				if (strongest == null || l.AbsoluteGamma > strongest.AbsoluteGamma)
					strongest = l;

			StructuralLevel rep = new StructuralLevel
			{
				SnapshotLevelId = "zone:" + zone.ConfluenceCenterSpx.ToString("F2", CultureInfo.InvariantCulture),
				SourcePriceSpx = zone.ConfluenceCenterSpx,
				LowerBoundSpx = zone.LowerBoundSpx,
				UpperBoundSpx = zone.UpperBoundSpx,
				LevelType = strongest != null ? strongest.LevelType : StructuralLevelType.GammaCluster,
				ExpirationBucket = zone.IndependentPrimitiveBuckets.Count > 0
					? zone.IndependentPrimitiveBuckets[0] : null,
				RawGamma = zone.DominantSide == ClusterDominantSide.Put
					? -zone.TotalGammaContribution : zone.TotalGammaContribution,
				AbsoluteGamma = zone.TotalGammaContribution,
				GammaShare = strongest != null ? strongest.GammaShare : 0,
				OpenInterest = zone.TotalOiContribution,
				DistanceFromSpot = zone.DistanceFromSpot,
				CalculationConfidence = zone.CalculationConfidence,
				ProvisionalRank = zone.ConfluenceScore
			};

			if (strongest != null)
			{
				rep.Character = strongest.Character;

				if (strongest.CoreLowerSpx.HasValue)
				{
					rep.CoreLowerSpx = strongest.CoreLowerSpx;
					rep.CoreUpperSpx = strongest.CoreUpperSpx;
				}
			}

			return rep;
		}

		private BucketAnalysis AnalyzePrimitive(ExpirationBucket bucket, List<OptionContract> contracts,
			double spot, ChainCoverage coverage, ChainSnapshot snapshot,
			GammaCurveBuilder builder, StrikeProfileBuilder profileBuilder)
		{
			BucketAnalysis result = new BucketAnalysis { Bucket = bucket, Contracts = contracts };

			for (int i = 0; i < contracts.Count; i++)
				if (contracts[i].IsRepriceable && contracts[i].OpenInterest > 0)
					result.RepriceableContracts++;

			result.Profile = profileBuilder.Build(contracts, spot, bucket.Key);

			Repricer repricer = new Repricer(contracts, options);
			result.Curve = builder.Build(contracts, spot, spot, coverage, snapshot, repricer);

			result.ZeroGamma = new ZeroGammaFinder(options)
				.Find(result.Curve, spot, repricer.ContractCount > 0 ? (Func<double, double>)repricer.NetGammaAt : null);

			FinishBucket(result, spot);

			return result;
		}

		/// <summary>
		/// Builds a cumulative bucket by summing its components rather than repricing anything.
		/// </summary>
		private BucketAnalysis DeriveCumulative(ExpirationBucket bucket,
			Dictionary<string, BucketAnalysis> primitives, double spot, ChainCoverage coverage,
			ChainSnapshot snapshot, StrikeProfileBuilder profileBuilder)
		{
			BucketAnalysis result = new BucketAnalysis { Bucket = bucket };

			List<StrikeGammaProfile> profiles = new List<StrikeGammaProfile>();
			List<GammaCurve> curves = new List<GammaCurve>();
			List<OptionContract> contracts = new List<OptionContract>();

			foreach (string key in bucket.ComponentKeys)
			{
				BucketAnalysis part;

				if (!primitives.TryGetValue(key, out part))
					continue;

				profiles.Add(part.Profile);
				curves.Add(part.Curve);
				contracts.AddRange(part.Contracts);
				result.RepriceableContracts += part.RepriceableContracts;
			}

			result.Contracts = contracts;
			result.Profile = profileBuilder.Combine(profiles, spot, bucket.Key);
			result.Curve = SumCurves(curves, coverage, snapshot);

			// Refinement still needs a real function to bisect. Building a repricer over the
			// union costs one pass of hoisting and is used for a few dozen evaluations per
			// crossing, not for a grid sweep, so the cumulative bucket remains effectively free.
			Repricer repricer = new Repricer(contracts, options);

			result.ZeroGamma = result.Curve == null
				? new ZeroGammaResult { PrimarySelectionReason = "No component curves to sum." }
				: new ZeroGammaFinder(options).Find(result.Curve, spot,
					repricer.ContractCount > 0 ? (Func<double, double>)repricer.NetGammaAt : null);

			FinishBucket(result, spot);

			return result;
		}

		/// <summary>Element-wise sum of curves sharing a grid.</summary>
		private GammaCurve SumCurves(List<GammaCurve> parts, ChainCoverage coverage, ChainSnapshot snapshot)
		{
			GammaCurve first = null;

			for (int i = 0; i < parts.Count; i++)
			{
				if (parts[i] == null || parts[i].Prices == null || parts[i].Prices.Length == 0)
					continue;

				first = parts[i];
				break;
			}

			if (first == null)
				return null;

			int n = first.Prices.Length;

			GammaCurve sum = new GammaCurve
			{
				Prices = (double[])first.Prices.Clone(),
				NetGamma = new double[n],
				CallGamma = new double[n],
				PutGamma = new double[n],
				StepPoints = first.StepPoints,
				MinPrice = first.MinPrice,
				MaxPrice = first.MaxPrice,
				ReferencePrice = first.ReferencePrice
			};

			foreach (GammaCurve part in parts)
			{
				if (part == null || part.Prices == null || part.Prices.Length != n)
					continue;

				sum.ContributingContracts += part.ContributingContracts;

				for (int i = 0; i < n; i++)
				{
					sum.NetGamma[i] += part.NetGamma[i];
					sum.CallGamma[i] += part.CallGamma[i];
					sum.PutGamma[i] += part.PutGamma[i];
				}
			}

			// Quality is a property of the chain and the grid, both shared, so it is assessed
			// once for the summed curve rather than averaged across components.
			sum.Quality = GammaCurveBuilder.AssessQualityFor(sum, coverage, snapshot, options);

			return sum;
		}

		/// <summary>Clusters, walls and the common structural-level list. Shared by both paths.</summary>
		private void FinishBucket(BucketAnalysis result, double spot)
		{
			if (result.Profile == null)
				return;

			ClusterBuilder clusterBuilder = new ClusterBuilder(options);
			result.Clusters = clusterBuilder.Build(result.Profile);

			WallDetector walls = new WallDetector(options);
			result.CallWalls = walls.Detect(result.Profile, WallSide.Call, result.Clusters);
			result.PutWalls = walls.Detect(result.Profile, WallSide.Put, result.Clusters);

			double confidence = result.CalculationConfidence;

			if (result.ZeroGamma != null && result.ZeroGamma.HasCrossing)
				result.Levels.Add(StructuralLevel.FromZeroCrossing(result.ZeroGamma.Primary, result.Bucket.Key));

			if (result.CallWalls != null && result.CallWalls.HasWall)
				result.Levels.Add(StructuralLevel.FromWall(result.CallWalls.Primary, result.Profile, confidence));

			if (result.PutWalls != null && result.PutWalls.HasWall)
				result.Levels.Add(StructuralLevel.FromWall(result.PutWalls.Primary, result.Profile, confidence));

			for (int i = 0; i < result.Clusters.Count; i++)
				result.Levels.Add(StructuralLevel.FromCluster(result.Clusters[i], confidence));
		}

		private static void Record(GammaAnalysis a, string stage, System.Diagnostics.Stopwatch sw)
		{
			double already = 0;

			foreach (KeyValuePair<string, double> kv in a.StageTimingsMs)
				already += kv.Value;

			a.StageTimingsMs[stage] = sw.Elapsed.TotalMilliseconds - already;
		}
	}
}
