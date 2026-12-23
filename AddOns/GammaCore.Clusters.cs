using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>Which side of the book dominates a cluster's gamma.</summary>
	public enum ClusterDominantSide
	{
		Balanced = 0,
		Call = 1,
		Put = 2
	}

	/// <summary>
	/// Structural character of a cluster.
	/// </summary>
	/// <remarks>
	/// Describes what the options structure <b>is</b>, not what price will do at it. A
	/// put-dominant cluster below spot is a candidate for structural support; it is not a
	/// prediction of a reversal, and nothing in this type asserts one.
	/// </remarks>
	public enum ClusterCharacter
	{
		/// <summary>Neither side dominates and net gamma is near zero.</summary>
		Mixed = 0,

		/// <summary>Call gamma clearly dominates.</summary>
		CallDominant = 1,

		/// <summary>Put gamma clearly dominates.</summary>
		PutDominant = 2,

		/// <summary>Sides comparable, net estimated dealer gamma positive.</summary>
		PositiveGamma = 3,

		/// <summary>Sides comparable, net estimated dealer gamma negative.</summary>
		NegativeGamma = 4
	}

	/// <summary>A group of neighbouring strikes treated as one structural region.</summary>
	/// <remarks>
	/// Exists because price reacts to areas rather than to exact strikes, and because SPX lists
	/// strikes 5 points apart near the money. Three adjacent strikes carrying similar gamma are
	/// one structure that happens to be listed in three places, not three independent levels.
	/// </remarks>
	public sealed class GammaCluster
	{
		public string BucketKey;

		/// <summary>Lowest member strike.</summary>
		public double LowerBound;

		/// <summary>Highest member strike.</summary>
		public double UpperBound;

		/// <summary>
		/// Absolute-gamma weighted mean of the member strikes.
		/// </summary>
		/// <remarks>
		/// <c>sum(strike * |gamma|) / sum(|gamma|)</c>. Absolute gamma is the weight because the
		/// question is where the structure's mass sits, and a call and a put at the same strike
		/// both anchor hedging there regardless of the sign the dealer convention assigns them.
		/// <b>Deliberately not rounded to a listed strike</b> — the centre of three 5-point
		/// strikes usually is not one of them, and rounding would discard the only information
		/// clustering adds.
		/// </remarks>
		public double WeightedCenter;

		public double Width { get { return UpperBound - LowerBound; } }

		// ---- Internal localisation (Phase 5) --------------------------------

		/// <summary>
		/// Where inside the region gamma concentration is locally greatest.
		/// </summary>
		/// <remarks>
		/// From a gamma-weighted Gaussian kernel density over the strike domain. Distinct from
		/// <see cref="WeightedCenter"/>: the centre is the mean of the mass, the peak is its mode.
		/// They coincide for a symmetric region and separate for a skewed one, and that separation
		/// is the useful signal. Not meaningful for a single-strike cluster; see
		/// <see cref="DensityPeakIsMeaningful"/>.
		/// </remarks>
		public double GammaDensityPeak;

		/// <summary>Lower edge of the contiguous span around the peak holding the core gamma share.</summary>
		public double CoreLowerBound;

		/// <summary>Upper edge of that span.</summary>
		public double CoreUpperBound;

		/// <summary>Width of the core. Zero for a single-strike region.</summary>
		public double CoreWidth { get { return CoreUpperBound - CoreLowerBound; } }

		/// <summary>Share of the region's absolute gamma actually captured by the core.</summary>
		public double CoreGammaShare;

		/// <summary>Bandwidth used for the density estimate, in index points.</summary>
		public double DensityBandwidth;

		/// <summary>
		/// False when the region has no interior to locate (a single strike), so the peak is just
		/// the strike itself and carries no extra information.
		/// </summary>
		public bool DensityPeakIsMeaningful;

		public int StrikeCount { get { return MemberStrikes.Count; } }

		/// <summary>Member strikes in ascending order.</summary>
		public List<double> MemberStrikes = new List<double>();

		/// <summary>The full per-strike records of the members, for diagnostics.</summary>
		public List<StrikeGammaBucket> Members = new List<StrikeGammaBucket>();

		public double CallGammaExposure;
		public double PutGammaExposure;
		public double NetGammaExposure { get { return CallGammaExposure + PutGammaExposure; } }
		public double AbsoluteGammaExposure
		{
			get { return Math.Abs(CallGammaExposure) + Math.Abs(PutGammaExposure); }
		}

		public double CallOpenInterest;
		public double PutOpenInterest;
		public double TotalOpenInterest { get { return CallOpenInterest + PutOpenInterest; } }

		public ClusterDominantSide DominantSide;
		public ClusterCharacter Character;

		/// <summary>Share of the bucket's absolute gamma held by this cluster.</summary>
		public double GammaShareOfBucket;

		/// <summary>Share of the bucket's open interest held by this cluster.</summary>
		public double OiShareOfBucket;

		/// <summary>Signed distance from the reference price to the weighted centre.</summary>
		public double DistanceFromSpot;

		/// <summary>True when the cluster's bounds straddle the reference price.</summary>
		public bool SpansSpot;

		/// <summary>Absolute gamma contributed by each expiry represented in this cluster.</summary>
		public Dictionary<DateTime, double> ExpirationComposition = new Dictionary<DateTime, double>();

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"[{0:F0}-{1:F0}] centre {2:F2} peak {3:F2} core [{4:F1}-{5:F1}] | {6} strikes, width {7:F0} | {8} | "
				+ "net {9:E2} abs {10:E2} ({11:P1} of bucket) | OI {12:F0} ({13:P1}) | dist {14:+0.0;-0.0;0.0}{15}",
				LowerBound, UpperBound, WeightedCenter, GammaDensityPeak, CoreLowerBound, CoreUpperBound,
				StrikeCount, Width, Character,
				NetGammaExposure, AbsoluteGammaExposure, GammaShareOfBucket,
				TotalOpenInterest, OiShareOfBucket, DistanceFromSpot,
				SpansSpot ? " SPANS SPOT" : "");
		}

		/// <summary>Member-by-member breakdown, for the diagnostic panel.</summary>
		public string DescribeMembers()
		{
			StringBuilder sb = new StringBuilder();

			for (int i = 0; i < Members.Count; i++)
				sb.AppendLine("      " + Members[i].ToString());

			return sb.ToString();
		}
	}

	/// <summary>
	/// Groups significant neighbouring strikes into structural regions.
	/// </summary>
	/// <remarks>
	/// <para>Three steps, all configurable:</para>
	/// <list type="number">
	/// <item><description><b>Qualify.</b> A strike joins the candidate pool when its absolute
	/// gamma is at least <see cref="GammaEngineOptions.MinClusterMemberGammaShare"/> of the
	/// bucket's total. A share threshold rather than an absolute dollar figure, so the same
	/// setting works for a thin 0DTE bucket and a heavy 11-21 DTE one.</description></item>
	/// <item><description><b>Group.</b> Consecutive qualifying strikes join the same cluster while
	/// the gap between them is within the clustering distance. That distance defaults to a
	/// multiple of the bucket's own <b>measured</b> median strike spacing rather than a constant,
	/// because SPX lists 5-point strikes near the money and 25-point strikes in the wings, and
	/// other underlyings differ again.</description></item>
	/// <item><description><b>Centre.</b> Absolute-gamma weighted mean of the members, left
	/// unrounded.</description></item>
	/// </list>
	/// <para>
	/// A maximum width stops chain-linking: a long run of qualifying strikes 5 points apart would
	/// otherwise merge into one implausibly wide "cluster" spanning the chain. Since 2026-12-10 a
	/// run is first cut at every deep valley in its gamma density (two humps are two structures),
	/// and a piece still wider than the maximum is cut at its deepest valley. With
	/// <see cref="GammaEngineOptions.ClusterSplitValleyRatio"/> at 0 the old rule applies: a new
	/// cluster starts when adding a strike would exceed the maximum.
	/// </para>
	/// <para>
	/// Clustering is kept entirely separate from wall selection. A cluster is a description of
	/// the option structure; which strike is "the wall" is a different question, and conflating
	/// them would make each harder to test.
	/// </para>
	/// </remarks>
	public sealed class ClusterBuilder
	{
		private readonly GammaEngineOptions options;

		public ClusterBuilder(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>The clustering distance actually used for a profile.</summary>
		/// <remarks>
		/// <see cref="GammaEngineOptions.ClusterMaxGapPoints"/> when positive, otherwise derived
		/// from the measured median strike spacing. A single lone strike has no measurable
		/// spacing, so a floor keeps the derived value usable.
		/// </remarks>
		public double ResolveGapPoints(StrikeGammaProfile profile)
		{
			if (options.ClusterMaxGapPoints > 0)
				return options.ClusterMaxGapPoints;

			double spacing = profile.MedianStrikeSpacing;

			if (spacing <= 0)
				return Math.Max(1.0, profile.ReferencePrice * 0.001);

			return spacing * options.ClusterGapSpacingMultiple;
		}

		public List<GammaCluster> Build(StrikeGammaProfile profile)
		{
			if (profile == null)
				throw new ArgumentNullException("profile");

			List<GammaCluster> clusters = new List<GammaCluster>();

			if (profile.Strikes.Count == 0 || profile.TotalAbsoluteGamma <= 0)
				return clusters;

			double gap = ResolveGapPoints(profile);
			double maxWidth = options.MaxClusterWidthPoints > 0
				? options.MaxClusterWidthPoints
				: double.MaxValue;

			// --- Step 1: qualify -------------------------------------------------
			List<StrikeGammaBucket> qualifying = new List<StrikeGammaBucket>();

			for (int i = 0; i < profile.Strikes.Count; i++)
			{
				StrikeGammaBucket s = profile.Strikes[i];

				if (s.ShareOfBucketAbsGamma >= options.MinClusterMemberGammaShare)
					qualifying.Add(s);
			}

			if (qualifying.Count == 0)
				return clusters;

			GammaDensityEstimator density = new GammaDensityEstimator(options);
			bool byValleys = options.ClusterSplitValleyRatio > 0;

			// --- Step 2: group ---------------------------------------------------
			// With valley splitting on (the default since 2026-12-10) runs are grouped by the gap
			// alone, and the width limit is applied in step 3 at a density valley. Applied here it
			// cut a long run 40 points from its lowest qualifying strike, so one far strike
			// slipping above or below the qualifying share moved every boundary in the run.
			List<List<StrikeGammaBucket>> runs = new List<List<StrikeGammaBucket>>();
			List<StrikeGammaBucket> current = new List<StrikeGammaBucket> { qualifying[0] };

			for (int i = 1; i < qualifying.Count; i++)
			{
				StrikeGammaBucket s = qualifying[i];
				double distance = s.Strike - current[current.Count - 1].Strike;
				double widthIfAdded = s.Strike - current[0].Strike;

				if (distance <= gap + 1e-9 && (byValleys || widthIfAdded <= maxWidth + 1e-9))
				{
					current.Add(s);
				}
				else
				{
					runs.Add(current);
					current = new List<StrikeGammaBucket> { s };
				}
			}

			runs.Add(current);

			// --- Step 3: split at density valleys (2026-12-10) ---------------------
			// A run with two separate humps of gamma is two structures, not one. Kept whole, its
			// density peak is whichever hump is a fraction taller, and with two near-equal humps
			// that choice flipped between refreshes: the whole cluster's gamma and structure
			// credit jumped 28 points (0DTE 7140-7180, humps 7150 and 7177, 9 Dec 2026), moving
			// about 20 points of strength from one level to the other and back every 5 minutes.
			double bandwidth = density.ResolveBandwidth(profile);

			foreach (List<StrikeGammaBucket> run in runs)
			{
				if (!byValleys)
				{
					clusters.Add(Finalise(run, profile));
					continue;
				}

				foreach (List<StrikeGammaBucket> part in SplitAtValleys(run, bandwidth))
					foreach (List<StrikeGammaBucket> piece in CapWidth(part, maxWidth, bandwidth))
						clusters.Add(Finalise(piece, profile));
			}

			// Internal localisation. Deliberately a separate pass over finished clusters: it
			// describes the inside of a region and never changes the region's bounds.

			for (int i = 0; i < clusters.Count; i++)
				density.Locate(clusters[i], profile);

			// Largest structure first: that is the order a reader wants.
			clusters.Sort(delegate (GammaCluster a, GammaCluster b)
			{
				int byGamma = b.AbsoluteGammaExposure.CompareTo(a.AbsoluteGammaExposure);
				if (byGamma != 0) return byGamma;

				return a.WeightedCenter.CompareTo(b.WeightedCenter);   // deterministic tiebreak
			});

			return clusters;
		}

		/// <summary>
		/// Cuts a run of strikes at every deep valley in its gamma density.
		/// </summary>
		/// <remarks>
		/// Same Gaussian kernel and bandwidth as <see cref="GammaDensityEstimator"/>, evaluated
		/// between the outer strikes. Between each pair of neighbouring local maxima the lowest
		/// point is a valley; the run is cut there when that point is at most
		/// <see cref="GammaEngineOptions.ClusterSplitValleyRatio"/> of the smaller of the two maxima.
		/// A shallow dip is ripple from discrete strikes and leaves the run whole. Every part keeps
		/// at least one strike.
		/// </remarks>
		private List<List<StrikeGammaBucket>> SplitAtValleys(List<StrikeGammaBucket> members, double bandwidth)
		{
			double lo, step;
			double[] density = DensityOver(members, bandwidth, out lo, out step);

			if (density == null)
				return new List<List<StrikeGammaBucket>> { members };

			int nodes = density.Length;

			// Local maxima, the ends included when they fall away inward. A plateau counts once.
			List<int> maxima = new List<int>();

			for (int i = 0; i < nodes; i++)
			{
				bool upFromLeft = i == 0 || density[i] > density[i - 1];
				bool notBelowRight = i == nodes - 1 || density[i] >= density[i + 1];

				if (upFromLeft && notBelowRight)
					maxima.Add(i);
			}

			List<double> cuts = new List<double>();

			for (int k = 1; k < maxima.Count; k++)
			{
				int valley = maxima[k - 1];

				for (int i = maxima[k - 1]; i <= maxima[k]; i++)
					if (density[i] < density[valley])
						valley = i;

				double smaller = Math.Min(density[maxima[k - 1]], density[maxima[k]]);

				if (smaller > 0 && density[valley] <= options.ClusterSplitValleyRatio * smaller)
					cuts.Add(lo + valley * step);
			}

			return CutAt(members, cuts);
		}

		/// <summary>
		/// Splits a run wider than <paramref name="maxWidth"/> at its deepest interior density
		/// valley, repeatedly, until every piece fits.
		/// </summary>
		/// <remarks>
		/// Where the structure is thinnest is the least arbitrary place to cut. A run with no
		/// interior valley at all (gamma rising or falling throughout) falls back to the greedy
		/// cut from its lowest strike, as before 2026-12-10.
		/// </remarks>
		private List<List<StrikeGammaBucket>> CapWidth(List<StrikeGammaBucket> members, double maxWidth, double bandwidth)
		{
			List<List<StrikeGammaBucket>> result = new List<List<StrikeGammaBucket>>();

			if (members[members.Count - 1].Strike - members[0].Strike <= maxWidth + 1e-9)
			{
				result.Add(members);
				return result;
			}

			double lo, step;
			double[] density = DensityOver(members, bandwidth, out lo, out step);
			int valley = -1;

			if (density != null)
			{
				for (int i = 1; i < density.Length - 1; i++)
				{
					double x = lo + i * step;

					// Interior minimum that leaves at least one strike on each side.
					if (density[i] < density[i - 1] && density[i] <= density[i + 1]
						&& x >= members[0].Strike && x < members[members.Count - 1].Strike
						&& (valley < 0 || density[i] < density[valley]))
						valley = i;
				}
			}

			if (valley < 0)
				return GreedyByWidth(members, maxWidth);

			foreach (List<StrikeGammaBucket> side in CutAt(members, new List<double> { lo + valley * step }))
			{
				// A cut that left everything on one side cannot shrink anything: stop recursing.
				if (side.Count == members.Count)
					return GreedyByWidth(members, maxWidth);

				result.AddRange(CapWidth(side, maxWidth, bandwidth));
			}

			return result;
		}

		private static List<List<StrikeGammaBucket>> GreedyByWidth(List<StrikeGammaBucket> members, double maxWidth)
		{
			List<List<StrikeGammaBucket>> result = new List<List<StrikeGammaBucket>>();
			List<StrikeGammaBucket> current = new List<StrikeGammaBucket> { members[0] };

			for (int i = 1; i < members.Count; i++)
			{
				if (members[i].Strike - current[0].Strike <= maxWidth + 1e-9)
				{
					current.Add(members[i]);
					continue;
				}

				result.Add(current);
				current = new List<StrikeGammaBucket> { members[i] };
			}

			result.Add(current);
			return result;
		}

		/// <summary>Members split at each cut price; a strike exactly on a cut stays below it.</summary>
		private static List<List<StrikeGammaBucket>> CutAt(List<StrikeGammaBucket> members, List<double> cuts)
		{
			List<List<StrikeGammaBucket>> parts = new List<List<StrikeGammaBucket>>();
			List<StrikeGammaBucket> current = new List<StrikeGammaBucket>();
			int cut = 0;

			for (int m = 0; m < members.Count; m++)
			{
				while (cut < cuts.Count && members[m].Strike > cuts[cut])
				{
					if (current.Count > 0)
					{
						parts.Add(current);
						current = new List<StrikeGammaBucket>();
					}

					cut++;
				}

				current.Add(members[m]);
			}

			if (current.Count > 0)
				parts.Add(current);

			return parts;
		}

		/// <summary>
		/// Gamma density between the outer strikes, with the kernel and bandwidth of
		/// <see cref="GammaDensityEstimator"/>. Null when there is nothing to evaluate.
		/// </summary>
		private double[] DensityOver(List<StrikeGammaBucket> members, double bandwidth, out double lo, out double step)
		{
			lo = members.Count > 0 ? members[0].Strike : 0;
			step = options.DensityEvaluationStepPoints > 0
				? options.DensityEvaluationStepPoints
				: Math.Max(0.05, bandwidth / 20.0);

			if (members.Count < 2 || bandwidth <= 0)
				return null;

			double hi = members[members.Count - 1].Strike;
			int nodes = (int)Math.Floor((hi - lo) / step) + 1;

			if (nodes < 3)
				return null;

			double[] density = new double[nodes];
			double invTwoH2 = 1.0 / (2.0 * bandwidth * bandwidth);

			for (int i = 0; i < nodes; i++)
			{
				double x = lo + i * step;
				double sum = 0;

				for (int m = 0; m < members.Count; m++)
				{
					double d = x - members[m].Strike;
					sum += members[m].AbsoluteGammaExposure * Math.Exp(-d * d * invTwoH2);
				}

				density[i] = sum;
			}

			return density;
		}

		private GammaCluster Finalise(List<StrikeGammaBucket> members, StrikeGammaProfile profile)
		{
			GammaCluster c = new GammaCluster
			{
				BucketKey = profile.BucketKey,
				LowerBound = members[0].Strike,
				UpperBound = members[members.Count - 1].Strike
			};

			double weightedSum = 0;
			double weight = 0;

			for (int i = 0; i < members.Count; i++)
			{
				StrikeGammaBucket s = members[i];

				c.MemberStrikes.Add(s.Strike);
				c.Members.Add(s);

				c.CallGammaExposure += s.CallGammaExposure;
				c.PutGammaExposure += s.PutGammaExposure;
				c.CallOpenInterest += s.CallOpenInterest;
				c.PutOpenInterest += s.PutOpenInterest;

				double w = s.AbsoluteGammaExposure;
				weightedSum += s.Strike * w;
				weight += w;

				foreach (KeyValuePair<DateTime, double> kv in s.ExpirationComposition)
				{
					double existing;
					c.ExpirationComposition.TryGetValue(kv.Key, out existing);
					c.ExpirationComposition[kv.Key] = existing + kv.Value;
				}
			}

			// Weight can only be zero if every member had zero gamma, which the qualifying step
			// already precludes; the fallback keeps the centre defined rather than NaN.
			c.WeightedCenter = weight > 0 ? weightedSum / weight : 0.5 * (c.LowerBound + c.UpperBound);

			// A weighted mean of the members cannot mathematically fall outside their range, but
			// in floating point it can miss by a fraction of a bit: a single-member cluster at
			// 7500 came back as 7500.0000000000009. Harmless as a number, wrong as an invariant,
			// since downstream code is entitled to assume the centre lies within the bounds.
			if (c.WeightedCenter < c.LowerBound) c.WeightedCenter = c.LowerBound;
			if (c.WeightedCenter > c.UpperBound) c.WeightedCenter = c.UpperBound;

			c.GammaShareOfBucket = profile.TotalAbsoluteGamma > 0
				? c.AbsoluteGammaExposure / profile.TotalAbsoluteGamma : 0;

			c.OiShareOfBucket = profile.TotalOpenInterest > 0
				? c.TotalOpenInterest / profile.TotalOpenInterest : 0;

			c.DistanceFromSpot = c.WeightedCenter - profile.ReferencePrice;
			c.SpansSpot = profile.ReferencePrice >= c.LowerBound && profile.ReferencePrice <= c.UpperBound;

			Classify(c);

			return c;
		}

		/// <summary>
		/// Assigns dominant side and structural character.
		/// </summary>
		/// <remarks>
		/// Side dominance takes precedence over net sign, because "this region is put structure"
		/// is a more specific and more useful statement than "net estimated dealer gamma here is
		/// negative" — the latter follows from the former under the default sign convention, so
		/// reporting the sign when the cause is obvious would be the less informative choice.
		/// The dominance threshold is a ratio, so it does not depend on bucket size.
		/// </remarks>
		private void Classify(GammaCluster c)
		{
			double call = Math.Abs(c.CallGammaExposure);
			double put = Math.Abs(c.PutGammaExposure);
			double ratio = options.ClusterDominanceRatio;

			if (call > put * ratio)
				c.DominantSide = ClusterDominantSide.Call;
			else if (put > call * ratio)
				c.DominantSide = ClusterDominantSide.Put;
			else
				c.DominantSide = ClusterDominantSide.Balanced;

			if (c.DominantSide == ClusterDominantSide.Call)
			{
				c.Character = ClusterCharacter.CallDominant;
				return;
			}

			if (c.DominantSide == ClusterDominantSide.Put)
			{
				c.Character = ClusterCharacter.PutDominant;
				return;
			}

			// Sides comparable: fall back to the net sign, and call it Mixed when even that is
			// negligible relative to the gross exposure present.
			double net = c.NetGammaExposure;
			double gross = c.AbsoluteGammaExposure;

			if (gross <= 0 || Math.Abs(net) / gross < options.ClusterNeutralNetFraction)
				c.Character = ClusterCharacter.Mixed;
			else
				c.Character = net > 0 ? ClusterCharacter.PositiveGamma : ClusterCharacter.NegativeGamma;
		}
	}
}
