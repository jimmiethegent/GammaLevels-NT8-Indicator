using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>Which side of the book a wall candidate is built from.</summary>
	public enum WallSide
	{
		Call = 0,
		Put = 1
	}

	/// <summary>
	/// The named components of a wall candidate's provisional rank.
	/// </summary>
	/// <remarks>
	/// Every component is retained so a ranking can be argued with rather than accepted. If a
	/// candidate wins, this says which of the five reasons carried it.
	/// </remarks>
	public sealed class WallRankComponents
	{
		/// <summary>Share of the bucket's same-side gamma sitting at this strike. 0-1.</summary>
		public double GammaShare;

		/// <summary>Gamma-weighted open-interest concentration, kernel-normalised. 0-1 after squashing.</summary>
		public double Concentration;

		/// <summary>Share of the bucket's same-side open interest. 0-1.</summary>
		public double OpenInterestShare;

		/// <summary>Kernel-normalised concentration of the surrounding strikes. 0-1 after squashing.</summary>
		public double NeighbourhoodSupport;

		/// <summary>Raw neighbourhood concentration before squashing. 1.0 is average positioning.</summary>
		public double RawNeighbourhoodConcentration;

		/// <summary>Distance relevance under a deliberately wide, flat kernel. 0-1.</summary>
		public double DistanceRelevance;

		/// <summary>Raw concentration before squashing, for reading. 1.0 is average positioning.</summary>
		public double RawConcentration;

		public override string ToString()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"gammaShare {0:F3} conc {1:F3} (raw {2:F2}x) oiShare {3:F3} neigh {4:F3} (raw {5:F2}x) dist {6:F3}",
				GammaShare, Concentration, RawConcentration, OpenInterestShare,
				NeighbourhoodSupport, RawNeighbourhoodConcentration, DistanceRelevance);
		}
	}

	/// <summary>One strike evaluated as a possible wall, with the evidence behind it.</summary>
	public sealed class WallCandidate
	{
		public double Strike;
		public WallSide Side;
		public string BucketKey;

		/// <summary>Same-side exposure at this strike, in dollars per 1% move. Signed.</summary>
		public double GammaExposure;

		/// <summary>Same-side exposure as a positive magnitude.</summary>
		public double AbsoluteGammaExposure;

		/// <summary>Share of the bucket's positive (call) or negative (put) gamma.</summary>
		public double ShareOfSideGamma;

		public double OpenInterest;
		public double ShareOfSideOi;

		/// <summary>Absolute gamma within the neighbourhood radius, this strike included.</summary>
		public double NeighbourhoodAbsGamma;

		/// <summary>Neighbourhood gamma as a share of the whole bucket's absolute gamma.</summary>
		public double NeighbourhoodShareOfBucket;

		/// <summary>Rank of this strike's absolute gamma within its bucket, 0-1.</summary>
		public double AbsGammaPercentile;

		/// <summary>Signed distance from the reference price. Negative is below.</summary>
		public double DistanceFromSpot;

		/// <summary>Weighted centre of the cluster this strike belongs to, when it belongs to one.</summary>
		public double? ClusterCenter;

		/// <summary>Share of bucket absolute gamma held by that cluster.</summary>
		public double ClusterGammaShare;

		/// <summary>
		/// Provisional 0-1 rank. <b>Not</b> the LevelStrengthScore, which is a Phase 5 concept.
		/// </summary>
		public double ProvisionalRank;

		public WallRankComponents Components = new WallRankComponents();

		/// <summary>Why this candidate ranked where it did.</summary>
		public string Explanation;

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"K={0,7:F0} {1,-4} rank {2:F4} | gex {3:E2} ({4:P1} of side) | oi {5,8:F0} ({6:P1}) | "
				+ "neigh {7:P1} of bucket | pct {8:F2} | dist {9,7:F1} | {10}",
				Strike, Side, ProvisionalRank, GammaExposure, ShareOfSideGamma,
				OpenInterest, ShareOfSideOi, NeighbourhoodShareOfBucket, AbsGammaPercentile,
				DistanceFromSpot, Components);
		}
	}

	/// <summary>The chosen wall for one side of one bucket, plus the runners-up and the rejects.</summary>
	public sealed class WallResult
	{
		public WallSide Side;
		public string BucketKey;

		/// <summary>Highest-ranked candidate, or null when nothing qualified.</summary>
		public WallCandidate Primary;

		/// <summary>Remaining qualifying candidates, ordered by descending provisional rank.</summary>
		public List<WallCandidate> Secondary = new List<WallCandidate>();

		/// <summary>Strikes considered and dropped, with the reason. Diagnostics only.</summary>
		public List<string> Rejected = new List<string>();

		public string SelectionReason;

		public bool HasWall { get { return Primary != null; } }
	}

	/// <summary>
	/// Finds call-side and put-side gamma concentrations that could act as structural levels.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Deliberately <b>not</b> "the strike with the most gamma above spot", and deliberately not
	/// "the strike with the most open interest" either. Both were rejected in the Phase 1 audit
	/// for the same underlying reason: each is a single feature that is wrong in an identifiable
	/// way.
	/// </para>
	/// <para><b>Why maximum gamma is wrong.</b> Per-contract Black-Scholes gamma peaks sharply at
	/// the money and decays quickly either side. That peak is a property of the pricing kernel,
	/// not of positioning — it would be there if open interest were spread perfectly evenly. So
	/// ranking strikes by gamma exposure is substantially ranking them by nearness to spot, and
	/// it returns whatever strike price happens to be sitting on. The old engine's wall selection
	/// did exactly this, and the same file already documented the identical problem for its top-
	/// strike selection while never applying the fix to the walls.</para>
	/// <para><b>Why maximum open interest is wrong.</b> Open interest ignores how much market
	/// impact the position actually carries. A hundred thousand contracts at a far strike with
	/// negligible gamma moves nothing.</para>
	/// <para><b>What is used instead.</b> Five components, in
	/// <see cref="WallRankComponents"/>. The one that does the real work against ATM bias is
	/// <see cref="WallRankComponents.Concentration"/>: the strike's actual exposure divided by
	/// what it would carry if every contract on it held the bucket's mean open interest. That
	/// ratio has the pricing kernel divided out of it, so it measures unusual positioning rather
	/// than proximity, and it is scale-free across buckets.</para>
	/// <para>
	/// <b>The rank produced here is explicitly provisional.</b> It is a within-bucket ordering of
	/// wall candidates for Phase 4, not the normalised 0-100 LevelStrengthScore, which arrives in
	/// Phase 5 once persistence and cross-bucket confluence exist to feed it.
	/// </para>
	/// </remarks>
	public sealed class WallDetector
	{
		private readonly GammaEngineOptions options;

		public WallDetector(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>Evaluates every eligible strike on one side and ranks them.</summary>
		/// <param name="clusters">Optional; lets a candidate report the cluster supporting it.</param>
		public WallResult Detect(StrikeGammaProfile profile, WallSide side, IList<GammaCluster> clusters)
		{
			if (profile == null)
				throw new ArgumentNullException("profile");

			WallResult result = new WallResult { Side = side, BucketKey = profile.BucketKey };

			if (profile.Strikes.Count == 0)
			{
				result.SelectionReason = "Bucket contains no strikes.";
				return result;
			}

			double spot = profile.ReferencePrice;
			double tolerance = spot * options.WallNearSpotToleranceFraction;

			double sideTotalGamma = side == WallSide.Call ? profile.TotalPositiveGamma : profile.TotalNegativeGamma;
			double sideTotalOi = side == WallSide.Call ? profile.TotalCallOpenInterest : profile.TotalPutOpenInterest;

			if (sideTotalGamma <= 0)
			{
				result.SelectionReason = "Bucket has no " + side.ToString().ToLowerInvariant() + "-side gamma.";
				return result;
			}

			List<WallCandidate> candidates = new List<WallCandidate>();

			foreach (StrikeGammaBucket s in profile.Strikes)
			{
				// A call wall is sought at or above spot, a put wall at or below, each with a
				// small tolerance so a strike straddling spot is eligible on both sides.
				bool eligible = side == WallSide.Call
					? s.Strike >= spot - tolerance
					: s.Strike <= spot + tolerance;

				if (!eligible)
					continue;

				double sideGamma = side == WallSide.Call ? s.CallGammaExposure : s.PutGammaExposure;
				double sideOi = side == WallSide.Call ? s.CallOpenInterest : s.PutOpenInterest;
				double absSideGamma = Math.Abs(sideGamma);

				if (absSideGamma <= 0)
				{
					if (options.DiagnosticMode)
						result.Rejected.Add(string.Format(CultureInfo.InvariantCulture,
							"K={0:F0}: no {1}-side gamma", s.Strike, side));
					continue;
				}

				double share = sideTotalGamma > 0 ? absSideGamma / sideTotalGamma : 0;

				if (share < options.MinWallCandidateGammaShare)
				{
					if (options.DiagnosticMode)
						result.Rejected.Add(string.Format(CultureInfo.InvariantCulture,
							"K={0:F0}: {1}-side gamma share {2:P2} below the {3:P2} floor",
							s.Strike, side, share, options.MinWallCandidateGammaShare));
					continue;
				}

				WallCandidate c = new WallCandidate
				{
					Strike = s.Strike,
					Side = side,
					BucketKey = profile.BucketKey,
					GammaExposure = sideGamma,
					AbsoluteGammaExposure = absSideGamma,
					ShareOfSideGamma = share,
					OpenInterest = sideOi,
					ShareOfSideOi = sideTotalOi > 0 ? sideOi / sideTotalOi : 0,
					NeighbourhoodAbsGamma = s.NeighbourhoodAbsGamma,
					NeighbourhoodShareOfBucket = profile.TotalAbsoluteGamma > 0
						? s.NeighbourhoodAbsGamma / profile.TotalAbsoluteGamma : 0,
					AbsGammaPercentile = s.AbsGammaPercentile,
					DistanceFromSpot = s.Strike - spot
				};

				AttachCluster(c, clusters, profile);
				Score(c, s, spot);

				candidates.Add(c);
			}

			if (candidates.Count == 0)
			{
				result.SelectionReason = string.Format(CultureInfo.InvariantCulture,
					"No strike cleared the {0:P2} {1}-side gamma-share floor within the search region.",
					options.MinWallCandidateGammaShare, side);
				return result;
			}

			// Relative impact gate. Applied after scoring, because it is measured against the
			// strongest candidate in this bucket rather than against a constant. A strike may be
			// extraordinarily concentrated and still carry too little of the side's gamma to be
			// a wall; the weighted rank alone would let concentration substitute for impact.
			double bestShare = 0;

			for (int i = 0; i < candidates.Count; i++)
				if (candidates[i].ShareOfSideGamma > bestShare)
					bestShare = candidates[i].ShareOfSideGamma;

			double floor = bestShare * options.MinWallCandidateRelativeGammaShare;
			List<WallCandidate> passedGate = new List<WallCandidate>();

			for (int i = 0; i < candidates.Count; i++)
			{
				if (candidates[i].ShareOfSideGamma >= floor)
				{
					passedGate.Add(candidates[i]);
					continue;
				}

				result.Rejected.Add(string.Format(CultureInfo.InvariantCulture,
					"K={0:F0}: {1}-side gamma share {2:P2} is under {3:P0} of the leading candidate's {4:P2}; "
					+ "too little market impact to be a wall whatever its open-interest concentration",
					candidates[i].Strike, side, candidates[i].ShareOfSideGamma,
					options.MinWallCandidateRelativeGammaShare, bestShare));
			}

			candidates = passedGate;

			if (candidates.Count == 0)
			{
				result.SelectionReason = "No candidate carried enough of the side's gamma to be a wall.";
				return result;
			}

			// Deterministic ordering: rank first, then the strike nearer spot, then the lower
			// strike. Two candidates that tie on every measured quantity must still come back in
			// the same order on every run.
			candidates.Sort(delegate (WallCandidate a, WallCandidate b)
			{
				int byRank = b.ProvisionalRank.CompareTo(a.ProvisionalRank);
				if (byRank != 0) return byRank;

				int byDistance = Math.Abs(a.DistanceFromSpot).CompareTo(Math.Abs(b.DistanceFromSpot));
				if (byDistance != 0) return byDistance;

				return a.Strike.CompareTo(b.Strike);
			});

			result.Primary = candidates[0];

			for (int i = 1; i < candidates.Count && i <= options.MaxSecondaryWallCandidates; i++)
				result.Secondary.Add(candidates[i]);

			result.SelectionReason = string.Format(CultureInfo.InvariantCulture,
				"{0} of {1} candidates: K={2:F0} ranked {3:F4} ({4}).",
				side, candidates.Count, result.Primary.Strike, result.Primary.ProvisionalRank,
				result.Primary.Components);

			result.Primary.Explanation = result.SelectionReason;

			return result;
		}

		private static void AttachCluster(WallCandidate c, IList<GammaCluster> clusters, StrikeGammaProfile profile)
		{
			if (clusters == null)
				return;

			for (int i = 0; i < clusters.Count; i++)
			{
				GammaCluster cl = clusters[i];

				if (c.Strike < cl.LowerBound - 1e-9 || c.Strike > cl.UpperBound + 1e-9)
					continue;

				c.ClusterCenter = cl.WeightedCenter;
				c.ClusterGammaShare = cl.GammaShareOfBucket;
				return;
			}
		}

		/// <summary>
		/// Combines the five components into a provisional 0-1 rank.
		/// </summary>
		/// <remarks>
		/// <para>Weights, and why each has the value it does:</para>
		/// <list type="bullet">
		/// <item><description><b>Gamma share 0.30.</b> How much of the bucket's same-side exposure
		/// is anchored here. The direct statement of market impact, and the largest single weight
		/// because impact is what a wall is for.</description></item>
		/// <item><description><b>Concentration 0.25.</b> The anti-ATM-bias term. Kernel-normalised,
		/// so it says "unusual positioning" rather than "close to spot". Weighted almost as
		/// heavily as gamma share precisely so that proximity cannot carry a candidate on its
		/// own.</description></item>
		/// <item><description><b>Open-interest share 0.15.</b> Corroboration from a quantity that
		/// does not contain the pricing kernel at all. Lower weight than gamma share because
		/// gamma exposure already includes open interest, and double-counting it would
		/// re-introduce the very bias the concentration term removes.</description></item>
		/// <item><description><b>Neighbourhood support 0.20.</b> A wall with gamma stacked either
		/// side of it survives a few points of drift; a lone spike does not. This is what makes
		/// the detector prefer a structural region over an isolated strike.</description></item>
		/// <item><description><b>Distance relevance 0.10.</b> Deliberately the smallest weight,
		/// under a flat-then-decaying kernel. The purpose of the whole system is to see levels
		/// before price arrives, so distance must inform the ranking without driving it.
		/// Setting <see cref="GammaEngineOptions.WallDistanceWeight"/> to 0 removes it entirely.
		/// </description></item>
		/// </list>
		/// <b>These weights are a starting hypothesis, not an empirical result.</b>
		/// </remarks>
		private void Score(WallCandidate c, StrikeGammaBucket s, double spot)
		{
			WallRankComponents k = c.Components;

			k.GammaShare = CurveQuality.Clamp01(c.ShareOfSideGamma);

			// Raw concentration is a ratio around 1.0, unbounded above. Squashed by x/(x+1) so a
			// single extraordinary strike cannot saturate the whole rank: 1x maps to 0.33, 2x to
			// 0.5, 4x to 0.67, 10x to 0.83.
			k.RawConcentration = s.GammaConcentration;
			k.Concentration = k.RawConcentration > 0
				? CurveQuality.Clamp01(k.RawConcentration / (k.RawConcentration + 1.0))
				: 0.0;

			k.OpenInterestShare = CurveQuality.Clamp01(c.ShareOfSideOi);

			// Kernel-normalised, exactly like Concentration. Measuring this as a share of bucket
			// gamma instead would re-introduce the at-the-money bias the concentration term
			// removes, because the pricing kernel makes every near-the-money neighbourhood large
			// whatever the positioning.
			k.RawNeighbourhoodConcentration = s.NeighbourhoodConcentration;
			k.NeighbourhoodSupport = k.RawNeighbourhoodConcentration > 0
				? CurveQuality.Clamp01(k.RawNeighbourhoodConcentration / (k.RawNeighbourhoodConcentration + 1.0))
				: 0.0;

			// Flat inside the plateau, then decaying. At three plateau widths it has fallen to
			// 0.35 and stops there; it never reaches zero, so a genuinely large distant structure
			// is still rankable.
			double d = Math.Abs(c.DistanceFromSpot);
			double plateau = Math.Max(1.0, spot * options.WallDistancePlateauFraction);

			k.DistanceRelevance = d <= plateau
				? 1.0
				: CurveQuality.Clamp01(1.0 - 0.65 * (d - plateau) / (2.0 * plateau));

			c.ProvisionalRank =
				options.WallGammaShareWeight * k.GammaShare
				+ options.WallConcentrationWeight * k.Concentration
				+ options.WallOpenInterestWeight * k.OpenInterestShare
				+ options.WallNeighbourhoodWeight * k.NeighbourhoodSupport
				+ options.WallDistanceWeight * k.DistanceRelevance;
		}
	}
}
