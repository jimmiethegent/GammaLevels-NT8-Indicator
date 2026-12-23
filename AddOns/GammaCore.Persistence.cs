using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>Lifecycle state of a tracked structural region.</summary>
	public enum RegionState
	{
		/// <summary>Seen in the most recent snapshot.</summary>
		Active = 0,

		/// <summary>Not seen recently, but within the grace period and still tracked.</summary>
		Dormant = 1,

		/// <summary>Absent beyond the grace period. Dropped on the next load.</summary>
		Expired = 2
	}

	/// <summary>One observation of a region in one snapshot.</summary>
	public sealed class RegionObservation
	{
		/// <summary>Trading date, in Eastern terms. The unit of session counting.</summary>
		public DateTime SessionDate;

		public DateTime ObservedUtc;
		public double Center;
		public double Gamma;
		public double Confidence;
		public double Strength;

		public override string ToString()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"{0:yyyy-MM-dd} {1:HH:mm} centre {2:F2} gamma {3:E2} conf {4:F0} strength {5:F1}",
				SessionDate, ObservedUtc, Center, Gamma, Confidence, Strength);
		}
	}

	/// <summary>
	/// A structural price region tracked across snapshots and sessions.
	/// </summary>
	/// <remarks>
	/// The unit of persistence is a region, never a strike. A structure that drifts 7630 to
	/// 7628.5 to 7626 is one thing moving, not three things appearing; matching on exact strike
	/// equality — the Phase 1 defect — would report it as four unrelated levels.
	/// </remarks>
	public sealed class LevelRegion
	{
		/// <summary>Stable identity, assigned once and never recomputed from a rank.</summary>
		public string Id;

		public StructuralLevelType DominantType;
		public ClusterDominantSide DominantSide;

		/// <summary>Exponentially weighted centre. The region's current best price estimate.</summary>
		public double CenterEma;

		/// <summary>Centre from the most recent observation.</summary>
		public double CurrentCenter;

		/// <summary>Mean of every retained observation's centre.</summary>
		public double AverageCenter;

		public double FirstCenter;

		public DateTime FirstSeenUtc;
		public DateTime LastSeenUtc;
		public DateTime FirstSessionDate;
		public DateTime LastSessionDate;

		/// <summary>Distinct Eastern trading dates on which this region was observed.</summary>
		public int SessionsSeen;

		/// <summary>Consecutive distinct sessions up to the most recent one.</summary>
		public int ConsecutiveSessions;

		/// <summary>Total snapshots. Does NOT feed the persistence score.</summary>
		public int SnapshotsSeen;

		/// <summary>Snapshots observed within the current session.</summary>
		public int SnapshotsThisSession;

		/// <summary>Sessions elapsed since this region was last observed.</summary>
		public int MissedSessions;

		public RegionState State = RegionState.Active;

		public double CurrentGammaStrength;
		public double HistoricalGammaStrength;   // mean across observations
		public double PeakGammaStrength;

		public double CurrentConfidence;
		public double HistoricalConfidence;

		public double CurrentStrengthScore;
		public double PeakStrengthScore;

		/// <summary>Bounded ring of recent observations, oldest first.</summary>
		public List<RegionObservation> Observations = new List<RegionObservation>();

		/// <summary>Primitive expiration buckets that have ever supported this region.</summary>
		public List<string> PrimitiveBucketsSeen = new List<string>();

		public double PriceDrift { get { return CurrentCenter - FirstCenter; } }

		/// <summary>Largest excursion of the centre from where it started.</summary>
		public double MaximumDrift;

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"{0} {1,-13} centre {2:F2} (ema {3:F2}, avg {4:F2}) | sessions {5} (consec {6}, missed {7}) "
				+ "| snapshots {8} | drift {9:+0.00;-0.00;0.00} (max {10:F2}) | {11} | buckets {12}",
				Id, DominantType, CurrentCenter, CenterEma, AverageCenter,
				SessionsSeen, ConsecutiveSessions, MissedSessions, SnapshotsSeen,
				PriceDrift, MaximumDrift, State,
				string.Join("+", PrimitiveBucketsSeen.ToArray()));
		}
	}

	/// <summary>The outcome of matching one snapshot's regions against stored history.</summary>
	public sealed class PersistenceResult
	{
		public List<LevelRegion> Active = new List<LevelRegion>();
		public List<LevelRegion> Dormant = new List<LevelRegion>();
		public List<LevelRegion> Expired = new List<LevelRegion>();

		/// <summary>Regions created by this snapshot.</summary>
		public List<LevelRegion> NewlyCreated = new List<LevelRegion>();

		/// <summary>Human-readable account of each assignment, for diagnostics.</summary>
		public List<string> MatchLog = new List<string>();

		public int TotalTracked { get { return Active.Count + Dormant.Count; } }
	}

	/// <summary>
	/// Matches structural regions across snapshots and maintains their history.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Assignment is global, not greedy.</b> With several stored regions near several new
	/// levels, a first-match walk gives a different answer depending on iteration order, and can
	/// pair a level with a region while leaving a much better pairing impossible. This instead
	/// enumerates every admissible (region, level) pair, sorts by cost, and takes them in order,
	/// skipping any whose region or level is already taken. For the handful of levels involved
	/// that is exact, deterministic, and trivial to reason about — the qualities that matter here
	/// far more than asymptotic efficiency.
	/// </para>
	/// <para>
	/// <b>Sessions, not refreshes.</b> A region seen fifty times in one session has one session of
	/// persistence. Counting refreshes would mean a shorter refresh interval manufactured
	/// stronger levels, which is obviously wrong and easy to do by accident.
	/// </para>
	/// </remarks>
	public sealed class PersistenceTracker
	{
		private readonly GammaEngineOptions options;

		public PersistenceTracker(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>
		/// Cost of pairing a stored region with a candidate level. Lower is better.
		/// </summary>
		/// <remarks>
		/// Distance dominates, because a structural region is fundamentally a place. Type and side
		/// compatibility are penalties rather than hard filters: a region can legitimately change
		/// character as expiries roll, and refusing the match outright would fragment its history
		/// exactly when it is most interesting. Returns NaN when the pair is inadmissible.
		/// </remarks>
		public double MatchCost(LevelRegion region, StructuralLevel level, double strikeSpacing)
		{
			double tolerance = ToleranceFor(strikeSpacing);

			// Distance to whichever of the region's two position estimates is nearer.
			//
			// Both are legitimate answers to "where is this region now". CenterEma is the
			// smoothed estimate and is the right comparison when observations are noisy;
			// CurrentCenter is where it was actually last seen and is the right comparison when
			// the structure is drifting steadily. Using the EMA alone loses a drifting region:
			// the sequence 7630.0, 7628.5, 7626.0 walks away from a lagging average faster than
			// the tolerance allows, and the region fragments in two on the third session — which
			// is precisely the case persistence exists to handle.
			double distance = Math.Min(
				Math.Abs(level.AnchorPriceSpx - region.CenterEma),
				Math.Abs(level.AnchorPriceSpx - region.CurrentCenter));

			if (distance > tolerance)
				return double.NaN;

			double cost = distance / tolerance;

			if (region.DominantType != level.LevelType)
				cost += options.PersistenceTypeMismatchPenalty;

			// Overlapping primitive expiration evidence: a region supported by the same buckets is
			// more likely to be the same structure.
			if (level.ExpirationBucket != null && !region.PrimitiveBucketsSeen.Contains(level.ExpirationBucket))
				cost += options.PersistenceBucketMismatchPenalty;

			ClusterDominantSide side = SideOf(level);

			if (region.DominantSide != ClusterDominantSide.Balanced
				&& side != ClusterDominantSide.Balanced
				&& region.DominantSide != side)
				cost += options.PersistenceSideMismatchPenalty;

			// Zone overlap is corroboration, so its absence is a small penalty rather than a bar.
			if (level.CoreLowerSpx.HasValue
				&& (region.CenterEma < level.CoreLowerSpx.Value || region.CenterEma > level.CoreUpperSpx.Value))
				cost += options.PersistenceNoCoreOverlapPenalty;

			return cost;
		}

		private double ToleranceFor(double strikeSpacing)
		{
			double spacingTerm = strikeSpacing > 0 ? strikeSpacing * options.PersistenceSpacingMultiple : 0;
			return Math.Max(options.PersistenceMatchPoints, spacingTerm);
		}

		private static ClusterDominantSide SideOf(StructuralLevel level)
		{
			if (level.LevelType == StructuralLevelType.CallWall) return ClusterDominantSide.Call;
			if (level.LevelType == StructuralLevelType.PutWall) return ClusterDominantSide.Put;

			if (level.Character.HasValue)
			{
				if (level.Character.Value == ClusterCharacter.CallDominant) return ClusterDominantSide.Call;
				if (level.Character.Value == ClusterCharacter.PutDominant) return ClusterDominantSide.Put;
			}

			return ClusterDominantSide.Balanced;
		}

		/// <summary>Folds one snapshot's levels into the stored region set.</summary>
		public PersistenceResult Update(List<LevelRegion> stored, IList<StructuralLevel> levels,
			DateTime sessionDate, DateTime observedUtc, double strikeSpacing)
		{
			if (stored == null) stored = new List<LevelRegion>();

			PersistenceResult result = new PersistenceResult();

			// ---- Enumerate every admissible pairing ------------------------------
			List<Pairing> pairings = new List<Pairing>();

			for (int r = 0; r < stored.Count; r++)
			{
				for (int l = 0; levels != null && l < levels.Count; l++)
				{
					double cost = MatchCost(stored[r], levels[l], strikeSpacing);

					if (double.IsNaN(cost))
						continue;

					pairings.Add(new Pairing { RegionIndex = r, LevelIndex = l, Cost = cost });
				}
			}

			// Deterministic order: by cost, then by region id, then by level id. Two pairings of
			// identical cost must resolve the same way on every run.
			pairings.Sort(delegate (Pairing a, Pairing b)
			{
				int byCost = a.Cost.CompareTo(b.Cost);
				if (byCost != 0) return byCost;

				int byRegion = string.CompareOrdinal(stored[a.RegionIndex].Id, stored[b.RegionIndex].Id);
				if (byRegion != 0) return byRegion;

				return string.CompareOrdinal(
					levels[a.LevelIndex].SnapshotLevelId, levels[b.LevelIndex].SnapshotLevelId);
			});

			bool[] regionTaken = new bool[stored.Count];
			bool[] levelTaken = new bool[levels != null ? levels.Count : 0];

			foreach (Pairing p in pairings)
			{
				if (regionTaken[p.RegionIndex] || levelTaken[p.LevelIndex])
					continue;

				regionTaken[p.RegionIndex] = true;
				levelTaken[p.LevelIndex] = true;

				LevelRegion region = stored[p.RegionIndex];
				StructuralLevel level = levels[p.LevelIndex];

				Observe(region, level, sessionDate, observedUtc);
				level.PersistentRegionId = region.Id;

				result.MatchLog.Add(string.Format(CultureInfo.InvariantCulture,
					"matched {0} <- {1} at {2:F2} (cost {3:F3})",
					region.Id, level.SnapshotLevelId, level.AnchorPriceSpx, p.Cost));
			}

			// ---- Unmatched levels open new regions -------------------------------
			for (int l = 0; levels != null && l < levels.Count; l++)
			{
				if (levelTaken[l])
					continue;

				LevelRegion region = Create(levels[l], sessionDate, observedUtc, stored);
				stored.Add(region);
				result.NewlyCreated.Add(region);
				levels[l].PersistentRegionId = region.Id;

				result.MatchLog.Add(string.Format(CultureInfo.InvariantCulture,
					"created {0} from {1} at {2:F2}",
					region.Id, levels[l].SnapshotLevelId, levels[l].AnchorPriceSpx));
			}

			// ---- Age the unmatched regions ---------------------------------------
			for (int r = 0; r < stored.Count; r++)
			{
				LevelRegion region = stored[r];

				if (r < regionTaken.Length && regionTaken[r])
					continue;

				if (region.LastSessionDate == sessionDate)
					continue;   // seen earlier in this same session; not a miss

				// A region already created in this call is not missing.
				if (result.NewlyCreated.Contains(region))
					continue;

				region.MissedSessions = SessionsBetween(region.LastSessionDate, sessionDate);

				region.State = region.MissedSessions <= 0 ? RegionState.Active
					: region.MissedSessions <= options.PersistenceGraceSessions ? RegionState.Dormant
					: RegionState.Expired;

				if (region.State != RegionState.Active)
					region.ConsecutiveSessions = 0;
			}

			foreach (LevelRegion region in stored)
			{
				switch (region.State)
				{
					case RegionState.Active: result.Active.Add(region); break;
					case RegionState.Dormant: result.Dormant.Add(region); break;
					default: result.Expired.Add(region); break;
				}
			}

			return result;
		}

		/// <summary>Whole days between two trading dates. Calendar days, matching DTE semantics.</summary>
		private static int SessionsBetween(DateTime from, DateTime to)
		{
			return (int)(to.Date - from.Date).TotalDays;
		}

		private void Observe(LevelRegion region, StructuralLevel level, DateTime sessionDate, DateTime observedUtc)
		{
			bool newSession = region.LastSessionDate.Date != sessionDate.Date;

			if (newSession)
			{
				// Sessions, not refreshes. Fifty observations in one session is one session.
				region.SessionsSeen++;
				region.SnapshotsThisSession = 0;

				region.ConsecutiveSessions = SessionsBetween(region.LastSessionDate, sessionDate) <= 1
					? region.ConsecutiveSessions + 1
					: 1;

				region.LastSessionDate = sessionDate.Date;
			}

			region.SnapshotsSeen++;
			region.SnapshotsThisSession++;
			region.LastSeenUtc = observedUtc;
			region.MissedSessions = 0;
			region.State = RegionState.Active;

			double anchor = level.AnchorPriceSpx;

			region.CurrentCenter = anchor;
			region.CenterEma = region.SnapshotsSeen <= 1
				? anchor
				: region.CenterEma + options.PersistenceCenterEmaAlpha * (anchor - region.CenterEma);

			double drift = Math.Abs(anchor - region.FirstCenter);

			if (drift > region.MaximumDrift)
				region.MaximumDrift = drift;

			region.CurrentGammaStrength = level.AbsoluteGamma;

			if (level.AbsoluteGamma > region.PeakGammaStrength)
				region.PeakGammaStrength = level.AbsoluteGamma;

			region.CurrentConfidence = level.CalculationConfidence;
			region.DominantType = level.LevelType;

			ClusterDominantSide side = SideOf(level);

			if (side != ClusterDominantSide.Balanced)
				region.DominantSide = side;

			if (level.ExpirationBucket != null && !region.PrimitiveBucketsSeen.Contains(level.ExpirationBucket))
				region.PrimitiveBucketsSeen.Add(level.ExpirationBucket);

			region.Observations.Add(new RegionObservation
			{
				SessionDate = sessionDate.Date,
				ObservedUtc = observedUtc,
				Center = anchor,
				Gamma = level.AbsoluteGamma,
				Confidence = level.CalculationConfidence,
				Strength = level.ProvisionalRank
			});

			// Bounded ring: oldest observations fall off the front.
			while (region.Observations.Count > options.PersistenceMaxObservationsPerRegion)
				region.Observations.RemoveAt(0);

            Recompute(region);
		}

		private static void Recompute(LevelRegion region)
		{
			double sumCenter = 0, sumGamma = 0, sumConfidence = 0;

			foreach (RegionObservation o in region.Observations)
			{
				sumCenter += o.Center;
				sumGamma += o.Gamma;
				sumConfidence += o.Confidence;
			}

			int n = region.Observations.Count;

			region.AverageCenter = n > 0 ? sumCenter / n : region.CurrentCenter;
			region.HistoricalGammaStrength = n > 0 ? sumGamma / n : region.CurrentGammaStrength;
			region.HistoricalConfidence = n > 0 ? sumConfidence / n : region.CurrentConfidence;
		}

		private LevelRegion Create(StructuralLevel level, DateTime sessionDate, DateTime observedUtc,
			List<LevelRegion> existing)
		{
			LevelRegion region = new LevelRegion
			{
				Id = NextId(existing, level, sessionDate),
				DominantType = level.LevelType,
				DominantSide = SideOf(level),
				FirstCenter = level.AnchorPriceSpx,
				CurrentCenter = level.AnchorPriceSpx,
				CenterEma = level.AnchorPriceSpx,
				AverageCenter = level.AnchorPriceSpx,
				FirstSeenUtc = observedUtc,
				LastSeenUtc = observedUtc,
				FirstSessionDate = sessionDate.Date,
				// Deliberately MinValue so the first Observe call registers a new session and the
				// count starts at one rather than zero.
				LastSessionDate = DateTime.MinValue,
				State = RegionState.Active
			};

			Observe(region, level, sessionDate, observedUtc);

			return region;
		}

		/// <summary>
		/// A stable id that does not encode a rank.
		/// </summary>
		/// <remarks>
		/// Built from the creation session and the rounded creation price, plus a disambiguating
		/// counter. It survives the region moving, changing rank, changing bucket, or its type
		/// shifting — none of which change what it is.
		/// </remarks>
		private static string NextId(List<LevelRegion> existing, StructuralLevel level, DateTime sessionDate)
		{
			string baseId = string.Format(CultureInfo.InvariantCulture, "R{0:yyyyMMdd}-{1:F0}",
				sessionDate, level.AnchorPriceSpx);

			bool clash = false;

			foreach (LevelRegion r in existing)
				if (r.Id != null && r.Id.StartsWith(baseId, StringComparison.Ordinal))
					clash = true;

			if (!clash)
				return baseId;

			int suffix = 2;

			while (true)
			{
				string candidate = baseId + "." + suffix.ToString(CultureInfo.InvariantCulture);
				bool taken = false;

				foreach (LevelRegion r in existing)
					if (string.Equals(r.Id, candidate, StringComparison.Ordinal))
						taken = true;

				if (!taken)
					return candidate;

				suffix++;
			}
		}

		/// <summary>
		/// Drops expired regions and enforces the storage cap.
		/// </summary>
		/// <remarks>
		/// Eviction is by state, then by how long ago the region was last seen, then by peak
		/// strength — so a briefly-seen weak region goes before a long-lived strong one. Bounded
		/// hard: this is a rolling window, not a history database.
		/// </remarks>
		public List<LevelRegion> Prune(List<LevelRegion> regions, DateTime sessionDate)
		{
			List<LevelRegion> kept = new List<LevelRegion>();

			foreach (LevelRegion r in regions)
			{
				int missed = SessionsBetween(r.LastSessionDate, sessionDate);

				if (missed > options.PersistenceLookbackSessions)
					continue;

				if (r.State == RegionState.Expired)
					continue;

				kept.Add(r);
			}

			if (kept.Count <= options.PersistenceMaxRegions)
				return kept;

			kept.Sort(delegate (LevelRegion a, LevelRegion b)
			{
				int byState = ((int)a.State).CompareTo((int)b.State);
				if (byState != 0) return byState;

				int byRecency = b.LastSessionDate.CompareTo(a.LastSessionDate);
				if (byRecency != 0) return byRecency;

				int byStrength = b.PeakGammaStrength.CompareTo(a.PeakGammaStrength);
				if (byStrength != 0) return byStrength;

				return string.CompareOrdinal(a.Id, b.Id);
			});

			return kept.GetRange(0, options.PersistenceMaxRegions);
		}

		private struct Pairing
		{
			public int RegionIndex;
			public int LevelIndex;
			public double Cost;
		}
	}
}
