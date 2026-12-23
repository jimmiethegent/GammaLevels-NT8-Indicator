using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>Why a crossing might be less trustworthy than its price suggests.</summary>
	[Flags]
	public enum CrossingFlags
	{
		None = 0,

		/// <summary>Net gamma was exactly zero on a grid node rather than between two.</summary>
		ExactNode = 1 << 0,

		/// <summary>The curve is nearly flat here, so the root's price is poorly determined.</summary>
		ShallowSlope = 1 << 1,

		/// <summary>Inside the outer margin of the grid, where strike truncation bites hardest.</summary>
		NearGridEdge = 1 << 2,

		/// <summary>Strike coverage on the relevant side was short of what the options asked for.</summary>
		LowStrikeCoverage = 1 << 3,

		/// <summary>Refinement did not converge to the requested precision.</summary>
		RefinementIncomplete = 1 << 4,

		/// <summary>Net gamma touched zero and returned the same way; not a true sign change.</summary>
		Tangential = 1 << 5
	}

	/// <summary>One place where aggregate net gamma changes sign.</summary>
	public sealed class ZeroCrossing
	{
		/// <summary>Refined crossing price, in the underlying's own space (SPX index points).</summary>
		public double Price;

		/// <summary>Price from linear interpolation between the bracketing nodes, before refinement.</summary>
		public double InterpolatedPrice;

		/// <summary>Grid node immediately below the crossing.</summary>
		public double LowerGridPrice;

		/// <summary>Grid node immediately above the crossing.</summary>
		public double UpperGridPrice;

		/// <summary>Net gamma at <see cref="LowerGridPrice"/>.</summary>
		public double NetGammaBelow;

		/// <summary>Net gamma at <see cref="UpperGridPrice"/>.</summary>
		public double NetGammaAbove;

		/// <summary>Local slope of net gamma, in dollars per index point.</summary>
		public double Slope;

		/// <summary>
		/// <see cref="Slope"/> normalised against the curve's largest absolute value, per point.
		/// </summary>
		/// <remarks>
		/// The scale-free measure of how well determined the root is. A steep crossing moves
		/// little when the data wobbles; a shallow one can move tens of points.
		/// </remarks>
		public double NormalizedSlope;

		/// <summary>True when net gamma goes from negative to positive with increasing price.</summary>
		public bool IsUpward;

		/// <summary>Signed distance from the reference price, in points. Negative is below.</summary>
		public double DistanceFromReference;

		/// <summary>Bisection steps used to refine the root.</summary>
		public int RefinementIterations;

		/// <summary>Final bracket width after refinement, in points.</summary>
		public double FinalBracketWidth;

		public CrossingFlags Flags;

		/// <summary>0-100 confidence in this specific crossing.</summary>
		public double ConfidenceScore;

		/// <summary>0-1 relevance, used to pick the primary. See <see cref="ZeroGammaFinder"/>.</summary>
		public double RelevanceScore;

		/// <summary>Components of <see cref="RelevanceScore"/>, retained for debugging.</summary>
		public double RelevanceFromSlope;
		public double RelevanceFromMagnitude;
		public double RelevanceFromCoverage;
		public double RelevanceFromProximity;

		/// <summary>Total gamma mobilised in the neighbourhood of this crossing.</summary>
		public double LocalGammaMagnitude;

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"{0:F2} ({1}) slope {2:E2}/pt (norm {3:F4}) | bracket [{4:F1}, {5:F1}] net {6:E2} -> {7:E2} | "
				+ "dist {8:+0.0;-0.0;0.0} | relevance {9:F3} [slope {10:F2} mag {11:F2} cov {12:F2} prox {13:F2}] | "
				+ "confidence {14:F0} | {15}",
				Price, IsUpward ? "up" : "down", Slope, NormalizedSlope,
				LowerGridPrice, UpperGridPrice, NetGammaBelow, NetGammaAbove,
				DistanceFromReference, RelevanceScore,
				RelevanceFromSlope, RelevanceFromMagnitude, RelevanceFromCoverage, RelevanceFromProximity,
				ConfidenceScore, Flags == CrossingFlags.None ? "clean" : Flags.ToString());
		}
	}

	/// <summary>Every crossing on a curve, plus the one selected as primary and why.</summary>
	public sealed class ZeroGammaResult
	{
		/// <summary>All crossings, ordered by price ascending.</summary>
		public List<ZeroCrossing> All = new List<ZeroCrossing>();

		/// <summary>The crossing selected as the gamma flip, or null when there is none.</summary>
		public ZeroCrossing Primary;

		/// <summary>Everything except <see cref="Primary"/>, ordered by descending relevance.</summary>
		public List<ZeroCrossing> Secondary = new List<ZeroCrossing>();

		/// <summary>Why <see cref="Primary"/> was chosen, in plain language.</summary>
		public string PrimarySelectionReason;

		/// <summary>Curve-level quality, with numerical stability filled in from the crossings.</summary>
		public CurveQuality Quality;

		/// <summary>Net gamma at the reference price. The regime indicator when there is no crossing.</summary>
		public double NetGammaAtReference;

		public bool HasCrossing { get { return Primary != null; } }

		public int CrossingCount { get { return All.Count; } }
	}

	/// <summary>
	/// Finds every zero crossing on a net-gamma curve, refines each, and selects a primary.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Replaces the previous "scan upward, return the first sign change" rule, which returned
	/// the lowest crossing regardless of merit — and the lowest crossing sits nearest the bottom
	/// of the grid, which is exactly where strike truncation makes the curve least trustworthy.
	/// </para>
	/// <para><b>Primary selection.</b> Neither "lowest" nor "closest to spot" is used as the
	/// rule. Both are single features and both are wrong in identifiable cases: lowest is an
	/// artefact of scan order, and closest rewards a shallow crossing that happens to sit under
	/// price over a steep, structurally meaningful one fifty points away.</para>
	/// <para>
	/// Instead each crossing gets a relevance score from four components, and the highest wins.
	/// The components and their weights are stated in <see cref="ScoreRelevance"/> and every
	/// component is retained on the crossing so a selection can be argued with. This is the
	/// Phase 3 rule, and it is deliberately structured so that structural context — cluster
	/// support, persistence across sessions, agreement between expiry buckets — can be added as
	/// further components in later phases without changing the shape of anything.
	/// </para>
	/// </remarks>
	public sealed class ZeroGammaFinder
	{
		private readonly GammaEngineOptions options;

		public ZeroGammaFinder(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>
		/// Locates and scores every crossing on <paramref name="curve"/>.
		/// </summary>
		/// <param name="repriceFn">
		/// Evaluates net gamma at an arbitrary price. Supplied by the engine so refinement uses
		/// the true function rather than interpolating the coarse grid. When null, refinement
		/// falls back to linear interpolation between nodes.
		/// </param>
		public ZeroGammaResult Find(GammaCurve curve, double referencePrice, Func<double, double> repriceFn)
		{
			if (curve == null)
				throw new ArgumentNullException("curve");

			ZeroGammaResult result = new ZeroGammaResult();
			result.Quality = curve.Quality;
			result.NetGammaAtReference = curve.NetGammaAt(referencePrice);

			double maxAbs = curve.MaxAbsNetGamma();

			if (maxAbs <= 0)
			{
				result.PrimarySelectionReason = "Curve is identically zero; no crossing exists.";
				return result;
			}

			double edgeMargin = options.GridHalfRangePoints * 2.0 * options.GridEdgeWarningFraction;
			double lowEdge = curve.MinPrice + edgeMargin;
			double highEdge = curve.MaxPrice - edgeMargin;

			double[] p = curve.Prices;
			double[] g = curve.NetGamma;

			// ---- Detect brackets ------------------------------------------------
			// A node sitting exactly on zero is claimed by exactly one crossing. Without that
			// rule the pair (i-1, i) and the pair (i, i+1) both look like sign changes and the
			// same root is reported twice.
			int i = 0;

			while (i < p.Length - 1)
			{
				double a = g[i];
				double b = g[i + 1];

				if (a == 0.0)
				{
					// Find where the curve leaves zero, so a flat run counts once.
					int j = i;
					while (j < p.Length - 1 && g[j + 1] == 0.0)
						j++;

					double before = i > 0 ? g[i - 1] : 0.0;
					double after = j < p.Length - 1 ? g[j + 1] : 0.0;

					if (i > 0 && j < p.Length - 1 && before * after < 0)
					{
						// A genuine sign change that happens to land on a node.
						ZeroCrossing zc = BuildExactNodeCrossing(curve, i, j, before, after, referencePrice, maxAbs);
						result.All.Add(zc);
					}
					else if (i > 0 && j < p.Length - 1)
					{
						// Touched zero and returned. Real, but not a regime change.
						ZeroCrossing zc = BuildExactNodeCrossing(curve, i, j, before, after, referencePrice, maxAbs);
						zc.Flags |= CrossingFlags.Tangential;
						result.All.Add(zc);
					}

					i = j + 1;
					continue;
				}

				if (b == 0.0)
				{
					// Handled on the next iteration, when b becomes a.
					i++;
					continue;
				}

				if ((a < 0 && b > 0) || (a > 0 && b < 0))
				{
					ZeroCrossing zc = BuildBracketedCrossing(curve, i, referencePrice, maxAbs, repriceFn);
					result.All.Add(zc);
				}

				i++;
			}

			// ---- Flag and score --------------------------------------------------
			for (int c = 0; c < result.All.Count; c++)
			{
				ZeroCrossing zc = result.All[c];

				if (zc.Price < lowEdge || zc.Price > highEdge)
					zc.Flags |= CrossingFlags.NearGridEdge;

				if (curve.Quality != null)
				{
					bool below = zc.Price < referencePrice;

					if ((below && curve.Quality.StrikeCoverageTruncatedBelow)
						|| (!below && curve.Quality.StrikeCoverageTruncatedAbove))
						zc.Flags |= CrossingFlags.LowStrikeCoverage;
				}

				// "Shallow" means the root moves more than one coarse grid step for a 1% change
				// in the curve's overall scale. That is the point at which the price stops being
				// meaningfully determined by the data.
				double moveFor1Pct = zc.Slope != 0 ? Math.Abs(0.01 * maxAbs / zc.Slope) : double.PositiveInfinity;

				if (moveFor1Pct > options.GridStepCoarse)
					zc.Flags |= CrossingFlags.ShallowSlope;

				zc.LocalGammaMagnitude = LocalMagnitude(curve, zc.Price);

				ScoreRelevance(zc, curve, referencePrice, maxAbs);
				ScoreConfidence(zc, curve);
			}

			result.All.Sort(delegate (ZeroCrossing a, ZeroCrossing b) { return a.Price.CompareTo(b.Price); });

			// ---- Numerical stability feeds back into curve quality ---------------
			if (result.Quality != null)
				result.Quality.NumericalStabilityScore = StabilityFromCrossings(result.All);

			// ---- Primary selection ------------------------------------------------
			SelectPrimary(result);

			return result;
		}

		private ZeroCrossing BuildBracketedCrossing(GammaCurve curve, int i, double referencePrice,
			double maxAbs, Func<double, double> repriceFn)
		{
			double pLo = curve.Prices[i];
			double pHi = curve.Prices[i + 1];
			double gLo = curve.NetGamma[i];
			double gHi = curve.NetGamma[i + 1];

			ZeroCrossing zc = new ZeroCrossing
			{
				LowerGridPrice = pLo,
				UpperGridPrice = pHi,
				NetGammaBelow = gLo,
				NetGammaAbove = gHi,
				IsUpward = gLo < 0 && gHi > 0
			};

			zc.Slope = (gHi - gLo) / (pHi - pLo);
			zc.NormalizedSlope = maxAbs > 0 ? zc.Slope / maxAbs : 0.0;

			// Linear interpolation across the bracket: the estimate before refinement.
			double denom = gHi - gLo;
			zc.InterpolatedPrice = Math.Abs(denom) < double.Epsilon
				? 0.5 * (pLo + pHi)
				: pLo + (0.0 - gLo) / denom * (pHi - pLo);

			// Refinement. Bisecting the true repricing function is strictly better than
			// interpolating the coarse grid, because net gamma is curved between nodes; that
			// curvature is exactly what a coarse grid throws away.
			if (repriceFn != null)
			{
				double lo = pLo, hi = pHi;
				double flo = gLo;
				int iter = 0;

				while (hi - lo > options.CrossingPrecisionPoints && iter < options.MaxRefineIterations)
				{
					double mid = 0.5 * (lo + hi);
					double fmid = repriceFn(mid);

					if (fmid == 0.0)
					{
						lo = hi = mid;
						break;
					}

					if ((flo < 0) != (fmid < 0))
					{
						hi = mid;
					}
					else
					{
						lo = mid;
						flo = fmid;
					}

					iter++;
				}

				zc.RefinementIterations = iter;
				zc.FinalBracketWidth = hi - lo;
				zc.Price = 0.5 * (lo + hi);

				if (zc.FinalBracketWidth > options.CrossingPrecisionPoints)
					zc.Flags |= CrossingFlags.RefinementIncomplete;
			}
			else
			{
				zc.Price = zc.InterpolatedPrice;
				zc.FinalBracketWidth = pHi - pLo;
			}

			zc.DistanceFromReference = zc.Price - referencePrice;

			return zc;
		}

		private ZeroCrossing BuildExactNodeCrossing(GammaCurve curve, int iStart, int iEnd,
			double before, double after, double referencePrice, double maxAbs)
		{
			double pLo = curve.Prices[Math.Max(0, iStart - 1)];
			double pHi = curve.Prices[Math.Min(curve.Prices.Length - 1, iEnd + 1)];

			ZeroCrossing zc = new ZeroCrossing
			{
				// The root is the zero node itself (or the midpoint of a flat run). No
				// interpolation is needed or wanted: the function is exactly zero here.
				Price = 0.5 * (curve.Prices[iStart] + curve.Prices[iEnd]),
				LowerGridPrice = pLo,
				UpperGridPrice = pHi,
				NetGammaBelow = before,
				NetGammaAbove = after,
				IsUpward = before < 0 && after > 0,
				Flags = CrossingFlags.ExactNode,
				FinalBracketWidth = 0.0
			};

			zc.InterpolatedPrice = zc.Price;
			zc.Slope = pHi > pLo ? (after - before) / (pHi - pLo) : 0.0;
			zc.NormalizedSlope = maxAbs > 0 ? zc.Slope / maxAbs : 0.0;
			zc.DistanceFromReference = zc.Price - referencePrice;

			return zc;
		}

		/// <summary>Total absolute net gamma within one coarse step either side, as a magnitude proxy.</summary>
		private double LocalMagnitude(GammaCurve curve, double price)
		{
			double window = Math.Max(options.GridStepCoarse * 5.0, 10.0);
			double sum = 0;
			int count = 0;

			for (int i = 0; i < curve.Prices.Length; i++)
			{
				if (Math.Abs(curve.Prices[i] - price) > window)
					continue;

				sum += Math.Abs(curve.NetGamma[i]);
				count++;
			}

			return count > 0 ? sum / count : 0.0;
		}

		/// <summary>
		/// Scores how likely a crossing is to be the structurally meaningful one.
		/// </summary>
		/// <remarks>
		/// <para>Four components, each 0-1, combined with these weights:</para>
		/// <list type="bullet">
		/// <item><description><b>Slope 0.40.</b> The dominant term. A steep crossing is a real
		/// regime boundary: the sign of aggregate gamma genuinely differs either side of it and
		/// small data changes cannot move it far. A shallow crossing is a curve grazing zero,
		/// and its price is barely determined.</description></item>
		/// <item><description><b>Local magnitude 0.25.</b> A crossing between two large opposing
		/// masses of gamma means more than one in a quiet stretch of the curve where nothing much
		/// is anchored.</description></item>
		/// <item><description><b>Coverage 0.25.</b> Penalises crossings sitting in the grid's
		/// outer margin or on a truncated side. Not a tiebreak but a real correction: the old
		/// engine's "first crossing" rule scored highest on precisely the least reliable
		/// region, which is the failure this replaces.</description></item>
		/// <item><description><b>Proximity 0.10.</b> Deliberately the smallest. The entire point
		/// of this system is to find levels before price reaches them, so a distance term that
		/// dominated would defeat it. The kernel is flat within one grid half-range and decays
		/// gently past that; it breaks ties between otherwise equal crossings rather than
		/// driving the choice.</description></item>
		/// </list>
		/// <b>These weights are a starting hypothesis, not an empirical result.</b>
		/// </remarks>
		private void ScoreRelevance(ZeroCrossing zc, GammaCurve curve, double referencePrice, double maxAbs)
		{
			// Slope: normalised so that a crossing moving the full curve scale over one grid
			// half-range scores 1. Saturating rather than linear, so a very steep crossing does
			// not swamp every other consideration.
			double slopePerHalfRange = Math.Abs(zc.NormalizedSlope) * options.GridHalfRangePoints;
			zc.RelevanceFromSlope = CurveQuality.Clamp01(slopePerHalfRange / (slopePerHalfRange + 1.0) * 2.0);

			// Magnitude: relative to the curve's own peak.
			zc.RelevanceFromMagnitude = maxAbs > 0
				? CurveQuality.Clamp01(zc.LocalGammaMagnitude / maxAbs)
				: 0.0;

			// Coverage.
			double coverage = 1.0;

			if ((zc.Flags & CrossingFlags.NearGridEdge) != 0)
				coverage *= 0.35;

			if ((zc.Flags & CrossingFlags.LowStrikeCoverage) != 0)
				coverage *= 0.50;

			if ((zc.Flags & CrossingFlags.Tangential) != 0)
				coverage *= 0.25;

			if ((zc.Flags & CrossingFlags.RefinementIncomplete) != 0)
				coverage *= 0.80;

			zc.RelevanceFromCoverage = coverage;

			// Proximity: flat then decaying. 1.0 out to a half-range, 0.35 at three half-ranges.
			double d = Math.Abs(zc.DistanceFromReference);
			double flat = options.GridHalfRangePoints;

			zc.RelevanceFromProximity = d <= flat
				? 1.0
				: CurveQuality.Clamp01(1.0 - 0.65 * (d - flat) / (2.0 * flat));

			zc.RelevanceScore =
				0.40 * zc.RelevanceFromSlope
				+ 0.25 * zc.RelevanceFromMagnitude
				+ 0.25 * zc.RelevanceFromCoverage
				+ 0.10 * zc.RelevanceFromProximity;
		}

		/// <summary>Per-crossing confidence: how much to trust this particular root's price.</summary>
		private void ScoreConfidence(ZeroCrossing zc, GammaCurve curve)
		{
			double curveConfidence = curve.Quality != null
				? curve.Quality.CalculationConfidenceScore / 100.0
				: 0.5;

			double local = 1.0;

			if ((zc.Flags & CrossingFlags.ShallowSlope) != 0) local *= 0.55;
			if ((zc.Flags & CrossingFlags.NearGridEdge) != 0) local *= 0.50;
			if ((zc.Flags & CrossingFlags.LowStrikeCoverage) != 0) local *= 0.60;
			if ((zc.Flags & CrossingFlags.RefinementIncomplete) != 0) local *= 0.85;
			if ((zc.Flags & CrossingFlags.Tangential) != 0) local *= 0.40;

			zc.ConfidenceScore = CurveQuality.Clamp01(curveConfidence * local) * 100.0;
		}

		/// <summary>Turns the crossing set into a 0-1 numerical-stability score for the curve.</summary>
		private double StabilityFromCrossings(List<ZeroCrossing> crossings)
		{
			if (crossings.Count == 0)
				return 1.0;   // nothing to be unstable about

			// Governed by the best-conditioned crossing, since that is the one that will be
			// reported, but with a penalty for a crowded curve: many crossings means net gamma
			// is hovering around zero and the whole notion of "the" flip is weak.
			double best = 0;

			for (int i = 0; i < crossings.Count; i++)
			{
				double s = (crossings[i].Flags & CrossingFlags.ShallowSlope) != 0 ? 0.4 : 1.0;

				if ((crossings[i].Flags & CrossingFlags.Tangential) != 0)
					s *= 0.5;

				if (s > best) best = s;
			}

			double crowding = crossings.Count <= 2 ? 1.0 : Math.Max(0.5, 1.0 - 0.15 * (crossings.Count - 2));

			return CurveQuality.Clamp01(best * crowding);
		}

		private void SelectPrimary(ZeroGammaResult result)
		{
			if (result.All.Count == 0)
			{
				result.PrimarySelectionReason = result.NetGammaAtReference > 0
					? "No crossing inside the grid. Net gamma is positive throughout the searched range."
					: "No crossing inside the grid. Net gamma is negative throughout the searched range.";
				return;
			}

			ZeroCrossing best = null;

			for (int i = 0; i < result.All.Count; i++)
			{
				ZeroCrossing zc = result.All[i];

				if (best == null || zc.RelevanceScore > best.RelevanceScore)
					best = zc;
				else if (zc.RelevanceScore == best.RelevanceScore
					&& Math.Abs(zc.DistanceFromReference) < Math.Abs(best.DistanceFromReference))
					best = zc;   // deterministic tiebreak
			}

			result.Primary = best;

			for (int i = 0; i < result.All.Count; i++)
				if (!ReferenceEquals(result.All[i], best))
					result.Secondary.Add(result.All[i]);

			result.Secondary.Sort(delegate (ZeroCrossing a, ZeroCrossing b)
			{
				return b.RelevanceScore.CompareTo(a.RelevanceScore);
			});

			result.PrimarySelectionReason = result.All.Count == 1
				? string.Format(CultureInfo.InvariantCulture,
					"Single crossing at {0:F2}. Relevance {1:F3}.", best.Price, best.RelevanceScore)
				: string.Format(CultureInfo.InvariantCulture,
					"Highest relevance of {0} crossings: {1:F2} scored {2:F3} "
					+ "(slope {3:F2}, magnitude {4:F2}, coverage {5:F2}, proximity {6:F2}).",
					result.All.Count, best.Price, best.RelevanceScore,
					best.RelevanceFromSlope, best.RelevanceFromMagnitude,
					best.RelevanceFromCoverage, best.RelevanceFromProximity);
		}
	}
}
