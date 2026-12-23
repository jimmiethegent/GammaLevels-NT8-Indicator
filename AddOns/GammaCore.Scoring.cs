using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>A confluence region with its final scores and the history behind them.</summary>
	/// <remarks>
	/// The two scores sit side by side and are never combined. Strength is a claim about the
	/// options structure; confidence is a claim about today's calculation of it.
	/// </remarks>
	public sealed class ScoredLevel
	{
		public ConfluenceZone Zone;

		/// <summary>Persistent history, or null when this region is new.</summary>
		public LevelRegion Region;

		/// <summary>0-100. How structurally important the options model thinks this level is.</summary>
		public double LevelStrengthScore;

		/// <summary>0-100. How much to trust the calculation that produced it.</summary>
		public double CalculationConfidenceScore;

		public StrengthComponents Components;

		public double SourcePriceSpx { get { return Zone != null ? Zone.ConfluenceCenterSpx : 0; } }

		public int SessionsSeen { get { return Region != null ? Region.SessionsSeen : 0; } }

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"SPX {0,9:F2} [{1:F1}-{2:F1}] | STRENGTH {3,5:F1} | confidence {4,5:F1} | "
				+ "independent {5} ({6}) | sessions {7} | {8}",
				SourcePriceSpx,
				Zone != null ? Zone.LowerBoundSpx : 0,
				Zone != null ? Zone.UpperBoundSpx : 0,
				LevelStrengthScore, CalculationConfidenceScore,
				Zone != null ? Zone.IndependentEvidenceCount : 0,
				Zone != null ? string.Join("+", Zone.IndependentPrimitiveBuckets.ToArray()) : "",
				SessionsSeen, Components);
		}
	}

	/// <summary>Named, retained components of a level's structural strength.</summary>
	/// <remarks>
	/// Each is 0-1 before weighting. Retained so a score can be interrogated rather than
	/// accepted: if a level scores 91, this says which of the six reasons produced the 91.
	/// </remarks>
	public sealed class StrengthComponents
	{
		public double GammaMagnitude;
		public double Confluence;
		public double ClusterStructure;
		public double Persistence;
		public double OpenInterest;
		public double Proximity;

		/// <summary>Weighted contributions, for reading directly off a diagnostic panel.</summary>
		public double GammaContribution;
		public double ConfluenceContribution;
		public double ClusterContribution;
		public double PersistenceContribution;
		public double OpenInterestContribution;
		public double ProximityContribution;

		public override string ToString()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"gamma {0:F2}({1:F1}) confluence {2:F2}({3:F1}) cluster {4:F2}({5:F1}) "
				+ "persistence {6:F2}({7:F1}) oi {8:F2}({9:F1}) proximity {10:F2}({11:F1})",
				GammaMagnitude, GammaContribution,
				Confluence, ConfluenceContribution,
				ClusterStructure, ClusterContribution,
				Persistence, PersistenceContribution,
				OpenInterest, OpenInterestContribution,
				Proximity, ProximityContribution);
		}
	}

	/// <summary>
	/// Computes the final 0-100 LevelStrengthScore.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Strength answers "how structurally important is this level".</b> It does not answer
	/// "how much should I trust today's calculation of it" — that is
	/// <see cref="ConfluenceZone.CalculationConfidence"/>, deliberately kept out of this
	/// computation entirely. A structurally enormous level computed from a degraded chain keeps
	/// its strength and carries a low confidence beside it, because those are two different facts
	/// and averaging them destroys both. High confidence can never raise a strength score.
	/// </para>
	/// <para>
	/// <b>The weights are a starting hypothesis, not an empirical result.</b> They came from the
	/// Phase 2 proposal, all six are configurable, and every component is retained so the weights
	/// can be revisited against evidence rather than argued about.
	/// </para>
	/// </remarks>
	public sealed class StrengthScorer
	{
		private readonly GammaEngineOptions options;

		public StrengthScorer(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>
		/// Scores a confluence region, given the region history it was matched to.
		/// </summary>
		/// <param name="referenceGamma">
		/// Largest absolute gamma among the regions being scored together. Normalises magnitude
		/// so the scale is relative to today's chain rather than to an absolute dollar figure that
		/// would mean different things in different volatility regimes.
		/// </param>
		public double Score(ConfluenceZone zone, LevelRegion history, double referencePrice,
			double referenceGamma, double expectedMovePoints, out StrengthComponents components)
		{
			components = new StrengthComponents();

			// ---- Gamma magnitude -------------------------------------------------
			// Log-compressed against the largest structure present, so one giant level cannot
			// saturate the scale and flatten everything below it.
			if (referenceGamma > 0 && zone.TotalGammaContribution > 0)
			{
				double ratio = zone.TotalGammaContribution / referenceGamma;
				components.GammaMagnitude = CurveQuality.Clamp01(
					Math.Log(1.0 + 9.0 * ratio) / Math.Log(10.0));
			}

			// ---- Confluence ------------------------------------------------------
			// Already 0-1 and already built on INDEPENDENT primitive evidence, so a derived
			// bucket restating a primitive cannot inflate this.
			components.Confluence = CurveQuality.Clamp01(zone.ConfluenceScore);

			// ---- Cluster structure -----------------------------------------------
			components.ClusterStructure = ClusterStructureOf(zone);

			// ---- Persistence -----------------------------------------------------
			components.Persistence = PersistenceOf(history);

			// ---- Open interest ---------------------------------------------------
			components.OpenInterest = zone.TotalOiContribution > 0
				? CurveQuality.Clamp01(Math.Log(1.0 + zone.TotalOiContribution)
					/ Math.Log(1.0 + options.StrengthOiReference))
				: 0.0;

			// ---- Proximity -------------------------------------------------------
			components.Proximity = ProximityOf(zone, referencePrice, expectedMovePoints);

			components.GammaContribution = options.StrengthGammaWeight * components.GammaMagnitude;
			components.ConfluenceContribution = options.StrengthConfluenceWeight * components.Confluence;
			components.ClusterContribution = options.StrengthClusterWeight * components.ClusterStructure;
			components.PersistenceContribution = options.StrengthPersistenceWeight * components.Persistence;
			components.OpenInterestContribution = options.StrengthOiWeight * components.OpenInterest;
			components.ProximityContribution = options.StrengthProximityWeight * components.Proximity;

			double total = components.GammaContribution
				+ components.ConfluenceContribution
				+ components.ClusterContribution
				+ components.PersistenceContribution
				+ components.OpenInterestContribution
				+ components.ProximityContribution;

			double weightSum = options.StrengthGammaWeight + options.StrengthConfluenceWeight
				+ options.StrengthClusterWeight + options.StrengthPersistenceWeight
				+ options.StrengthOiWeight + options.StrengthProximityWeight;

			// Normalised by the weight sum so the score stays 0-100 whatever weights are set.
			return weightSum > 0 ? CurveQuality.Clamp01(total / weightSum) * 100.0 : 0.0;
		}

		/// <summary>
		/// How much the region looks like a coherent structure rather than an isolated strike.
		/// </summary>
		/// <remarks>
		/// A wide region built from several strikes with a well-defined core survives a few points
		/// of drift; a lone strike does not. Measured from the contributing clusters' core share
		/// and strike counts, so it is about shape rather than size.
		/// </remarks>
		private double ClusterStructureOf(ConfluenceZone zone)
		{
			double best = 0;

			foreach (StructuralLevel level in zone.ContributingLevels)
			{
				if (level.LevelType != StructuralLevelType.GammaCluster)
					continue;

				double strikes;
				level.DiagnosticComponents.TryGetValue("strikeCount", out strikes);

				double coreShare;
				level.DiagnosticComponents.TryGetValue("coreGammaShare", out coreShare);

				// Multi-strike structure, saturating at the configured count, combined with how
				// concentrated the core is. A single-strike "cluster" scores near zero here,
				// which is correct: it has no structure to speak of.
				double breadth = CurveQuality.Clamp01((strikes - 1.0) / Math.Max(1.0, options.StrengthClusterStrikeReference - 1.0));
				double concentration = CurveQuality.Clamp01(coreShare);

				double score = 0.6 * breadth + 0.4 * concentration;

				if (score > best)
					best = score;
			}

			return best;
		}

		/// <summary>
		/// Persistence, counted in SESSIONS.
		/// </summary>
		/// <remarks>
		/// Refresh count is deliberately absent. A level seen fifty times in one session has one
		/// session of persistence, and letting refresh frequency raise a score would mean a
		/// shorter refresh interval manufactured stronger levels. Consecutive sessions are
		/// weighted above total sessions: a level present four days running is a firmer structure
		/// than one that appeared on four scattered days.
		/// </remarks>
		private double PersistenceOf(LevelRegion history)
		{
			if (history == null)
				return 0.0;

			double saturation = Math.Max(1.0, options.StrengthPersistenceSaturationSessions);

			double sessions = CurveQuality.Clamp01(history.SessionsSeen / saturation);
			double consecutive = CurveQuality.Clamp01(history.ConsecutiveSessions / saturation);

			double score = 0.4 * sessions + 0.6 * consecutive;

			// A dormant region keeps most of its accumulated persistence: disappearing for one
			// session is weak evidence that the structure is gone, and zeroing it would make the
			// score flicker.
			if (history.State == RegionState.Dormant)
				score *= options.StrengthDormantRetention;

			return CurveQuality.Clamp01(score);
		}

		/// <summary>
		/// Distance relevance under a deliberately broad, flat kernel.
		/// </summary>
		/// <remarks>
		/// <b>Kept weak on purpose.</b> The entire point of this indicator is to identify levels
		/// before price reaches them, so a level 40 points away must not be penalised into
		/// irrelevance merely for not being underfoot yet. The kernel is flat out to the expected
		/// move (or a configured floor), then decays gently, and never reaches zero. Setting
		/// <see cref="GammaEngineOptions.StrengthProximityWeight"/> to 0 removes it entirely.
		/// </remarks>
		private double ProximityOf(ConfluenceZone zone, double referencePrice, double expectedMovePoints)
		{
			double plateau = expectedMovePoints > 0
				? Math.Max(expectedMovePoints, options.StrengthProximityMinPlateauPoints)
				: Math.Max(referencePrice * options.StrengthProximityPlateauFraction,
					options.StrengthProximityMinPlateauPoints);

			double d = Math.Abs(zone.DistanceFromSpot);

			if (d <= plateau)
				return 1.0;

			// Decays to the configured floor at three plateau widths, and no further.
			double decayed = 1.0 - (1.0 - options.StrengthProximityFloor) * (d - plateau) / (2.0 * plateau);

			return CurveQuality.Clamp01(Math.Max(options.StrengthProximityFloor, decayed));
		}
	}
}
