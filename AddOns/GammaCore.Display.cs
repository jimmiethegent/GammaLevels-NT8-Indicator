using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>
	/// What a level is, structurally.
	/// </summary>
	/// <remarks>
	/// Describes the options structure, never a prediction. Nothing here says price will reverse;
	/// where the engine cannot justify a directional reading it says so with
	/// <see cref="MixedGammaRegion"/> rather than guessing.
	/// </remarks>
	public enum DisplayLevelKind
	{
		StructuralGammaSupport = 0,
		StructuralGammaResistance = 1,
		GammaFlip = 2,
		PutWall = 3,
		CallWall = 4,
		GammaTransition = 5,
		PutDominantCluster = 6,
		CallDominantCluster = 7,
		MixedGammaRegion = 8
	}

	/// <summary>
	/// One level ready to draw, in futures space, with its SPX origin intact.
	/// </summary>
	/// <remarks>
	/// <b>The SPX price is never overwritten.</b> The futures price is derived, and
	/// <c>DisplayedPriceEs - BasisUsed == SourcePriceSpx</c> holds exactly, so any level on the
	/// chart can be traced back to the maths that produced it.
	/// </remarks>
	public sealed class DisplayLevel
	{
		// ---- Source, authoritative ------------------------------------------
		public double SourcePriceSpx;
		public double SourceCoreLowerSpx;
		public double SourceCoreUpperSpx;
		public double SourceZoneLowerSpx;
		public double SourceZoneUpperSpx;

		// ---- Translation -----------------------------------------------------
		public double DisplayedPriceEs;
		public double BasisUsed;
		public DateTime BasisTimestampUtc;
		public BasisMode BasisMode;
		public TimeSpan BasisAge;
		public double BasisUncertaintyPoints;
		public double BasisConfidenceScore;

		/// <summary>The basis that produced this level, for full audit.</summary>
		public BasisContext Basis;

		// ---- Structure -------------------------------------------------------
		public DisplayLevelKind Kind;
		public string Label;

		public double LevelStrengthScore;

		/// <summary>Mathematical confidence, before translation quality is folded in.</summary>
		public double CalculationConfidenceScore;

		/// <summary>
		/// Confidence in the level as displayed: the mathematics and the translation together.
		/// </summary>
		/// <remarks>
		/// The lower of the two, not their average. A level computed perfectly and placed badly is
		/// as untrustworthy on the chart as one computed badly, because a trader reads the price.
		/// </remarks>
		public double DisplayConfidenceScore;

		public int IndependentEvidenceCount;
		public List<string> IndependentPrimitiveBuckets = new List<string>();
		public List<string> DerivedBuckets = new List<string>();

		public double GammaContribution;
		public double OpenInterestContribution;
		public MagnitudeBasis MagnitudeBasis;
		public double ConfluenceScore;
		public int SessionsSeen;
		public string PersistentRegionId;
		public StrengthComponents StrengthComponents;

		public double DistanceFromSpotEs;

		/// <summary>
		/// The side of price the level is treated as on: -1 below (support side), +1 above
		/// (resistance side), 0 unknown (levels rebuilt from the history log). It names, colours
		/// and slots the level. Usually the sign of <see cref="DistanceFromSpotEs"/>, but a drawn
		/// level keeps its previous side through a shallow poke
		/// (<see cref="GammaEngineOptions.DisplaySideSwitchPoints"/>).
		/// </summary>
		public int Side;

		/// <summary>True when <see cref="Side"/> was kept from the previous refresh although price is (shallowly) through the level.</summary>
		public bool SideHeld;

		// ---- Band geometry ---------------------------------------------------

		/// <summary>Half-width of the core, translated. The mathematics alone.</summary>
		public double MathematicalHalfWidth;

		/// <summary>
		/// Half-width actually drawn: the larger of the mathematical core and the basis error bar.
		/// </summary>
		/// <remarks>
		/// A band narrower than the basis uncertainty would claim a placement precision the
		/// translation does not support. The two inputs are kept separately so the widening is
		/// visible in diagnostics rather than silently baked into the core.
		/// </remarks>
		public double DisplayedHalfWidth;

		/// <summary>True when the basis error bar, not the structure, set the band width.</summary>
		public bool WidenedByBasisUncertainty;

		public double BandLowerEs { get { return DisplayedPriceEs - DisplayedHalfWidth; } }
		public double BandUpperEs { get { return DisplayedPriceEs + DisplayedHalfWidth; } }

		/// <summary>Compact chart label, e.g. <c>Put Cluster 7609.50 [78]</c>.</summary>
		public string ChartLabel(bool includeConfidence, double tickSize)
		{
			double rounded = RoundToTick(DisplayedPriceEs, tickSize);

			// Never print more precision than the basis supports. When the error bar is wider
			// than a tick, the decimals would be decoration.
			string price = BasisUncertaintyPoints > tickSize
				? rounded.ToString("F0", CultureInfo.InvariantCulture)
				: rounded.ToString("F2", CultureInfo.InvariantCulture);

			string text = Label + " " + price + " [" + LevelStrengthScore.ToString("F0", CultureInfo.InvariantCulture) + "]";

			if (includeConfidence)
				text += " C" + DisplayConfidenceScore.ToString("F0", CultureInfo.InvariantCulture);

			return text;
		}

		public static double RoundToTick(double price, double tickSize)
		{
			if (tickSize <= 0)
				return price;

			return Math.Round(price / tickSize, MidpointRounding.AwayFromZero) * tickSize;
		}

		/// <summary>Full audit trail, for the diagnostic panel.</summary>
		public string DescribeDiagnostic()
		{
			StringBuilder sb = new StringBuilder(512);

			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"{0}  ES {1:F2}  strength {2:F1}  displayConfidence {3:F0}",
				Label, DisplayedPriceEs, LevelStrengthScore, DisplayConfidenceScore));

			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"   source SPX {0:F2}   core SPX [{1:F2}-{2:F2}]   zone SPX [{3:F2}-{4:F2}]",
				SourcePriceSpx, SourceCoreLowerSpx, SourceCoreUpperSpx,
				SourceZoneLowerSpx, SourceZoneUpperSpx));

			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"   basis {0:+0.00;-0.00;0.00} ({1})  age {2:F1} min  +/-{3:F2}  basisConfidence {4:F0}",
				BasisUsed, BasisMode, BasisAge.TotalMinutes, BasisUncertaintyPoints, BasisConfidenceScore));

			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"   band +/-{0:F2} (maths {1:F2}{2})   calcConfidence {3:F0}",
				DisplayedHalfWidth, MathematicalHalfWidth,
				WidenedByBasisUncertainty ? ", WIDENED by basis" : "", CalculationConfidenceScore));

			if (SideHeld)
				sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
					"   side kept {0} price: only {1:F2} pts through", Side < 0 ? "below" : "above",
					Math.Abs(DistanceFromSpotEs)));

			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"   evidence: {0} independent ({1})   derived ({2})   confluence {3:F3}   sessions {4}",
				IndependentEvidenceCount,
				IndependentPrimitiveBuckets.Count == 0 ? "-" : string.Join("+", IndependentPrimitiveBuckets.ToArray()),
				DerivedBuckets.Count == 0 ? "-" : string.Join("+", DerivedBuckets.ToArray()),
				ConfluenceScore, SessionsSeen));

			sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
				"   gamma {0:E3} ({1})   OI {2:F0}   region {3}",
				GammaContribution, MagnitudeBasis, OpenInterestContribution, PersistentRegionId ?? "-"));

			if (StrengthComponents != null)
				sb.AppendLine("   strength: " + StrengthComponents);

			return sb.ToString();
		}
	}

	/// <summary>
	/// An immutable, ready-to-draw result. Published atomically; the render thread only ever reads.
	/// </summary>
	public sealed class DisplaySnapshot
	{
		public DateTime BuiltUtc;

		/// <summary>The index price the feed quoted (the close, overnight). The history log's spxSpot.</summary>
		public double UnderlyingSpx;

		/// <summary>
		/// The price the analysis was centred on: <see cref="UnderlyingSpx"/>, or overnight (2026-12-15) the
		/// futures price minus the basis when the chain was recentred.
		/// </summary>
		public double CenteredSpx;

		/// <summary>True when the analysis ran at <see cref="CenteredSpx"/> instead of the feed's quote.</summary>
		public bool IsRecentered;

		public double ReferenceEs;

		public BasisContext Basis;

		/// <summary>Levels chosen for the chart, already de-duplicated and capped.</summary>
		public List<DisplayLevel> Levels = new List<DisplayLevel>();

		/// <summary>Everything considered, including what was dropped. Diagnostics only.</summary>
		public List<DisplayLevel> AllCandidates = new List<DisplayLevel>();

		/// <summary>Why each dropped candidate was dropped.</summary>
		public List<string> Rejections = new List<string>();

		public string DealerAssumption;
		public SourceLatencyStatus SourceLatency;
		public string FreshnessNote;

		public int IndependentBucketsAvailable;
	}

	/// <summary>One closed futures bar, for <see cref="LevelTest"/>.</summary>
	public struct LevelTestBar
	{
		public DateTime CloseUtc;
		public double High;
		public double Low;
		public double Close;

		public LevelTestBar(DateTime closeUtc, double high, double low, double close)
		{
			CloseUtc = closeUtc;
			High = high;
			Low = low;
			Close = close;
		}
	}

	public enum LevelTestState
	{
		None = 0,

		/// <summary>Price went through the level and has not closed back on its side yet.</summary>
		Through = 1,

		/// <summary>Price went through the level and a bar has since closed back on its side.</summary>
		Back = 2
	}

	/// <summary>What <see cref="LevelTest.Find"/> saw.</summary>
	public struct LevelTestResult
	{
		public LevelTestState State;

		/// <summary>Through: the close time of the bar that first went through. Back: the close time of the bar that closed back.</summary>
		public DateTime AtUtc;
	}

	/// <summary>
	/// Whether price has tested a level from its side and come back (2026-12-10). Information for
	/// the label only: the 2026-10 reclaim studies found no edge in a reclaim by itself.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The level's side is its home: below price (support, side -1) price lives above it, above
	/// price (resistance, side +1) price lives below it. A test starts when price trades at least
	/// <c>throughPoints</c> past the level <i>from</i> home, and ends Back when a bar closes on the
	/// home side again (in the same bar, for a wick). A level whose side switched is judged from
	/// its new home: the move that broke it is not a "back", because price was not at home yet
	/// when it happened (nothing counts until a bar has closed at home).
	/// </para>
	/// <para>The newest event wins: a later test replaces an earlier Back.</para>
	/// </remarks>
	public static class LevelTest
	{
		/// <param name="bars">Closed bars, oldest first, already limited to the window to look at.</param>
		/// <param name="level">The level's price, in the bars' units.</param>
		/// <param name="side">-1 support (below price), +1 resistance (above price).</param>
		/// <param name="throughPoints">How far past the level counts as through it.</param>
		public static LevelTestResult Find(IList<LevelTestBar> bars, double level, int side, double throughPoints)
		{
			LevelTestResult result = new LevelTestResult();

			if (bars == null || side == 0)
				return result;

			double through = Math.Max(0, throughPoints);
			bool armed = false;      // a bar has closed at home since the window began
			bool inTest = false;
			DateTime testStart = DateTime.MinValue;

			for (int i = 0; i < bars.Count; i++)
			{
				LevelTestBar b = bars[i];
				bool beyond = side < 0 ? b.Low <= level - through : b.High >= level + through;
				bool home = side < 0 ? b.Close > level : b.Close < level;

				if (armed && !inTest && beyond)
				{
					inTest = true;
					testStart = b.CloseUtc;
				}

				if (inTest && home)
				{
					inTest = false;
					result.State = LevelTestState.Back;
					result.AtUtc = b.CloseUtc;
				}

				if (home)
					armed = true;
			}

			if (inTest)
			{
				result.State = LevelTestState.Through;
				result.AtUtc = testStart;
			}

			return result;
		}
	}

	/// <summary>
	/// Translates scored SPX levels into futures space and chooses the few worth drawing.
	/// </summary>
	/// <remarks>
	/// Phase 5 produced 29 confluence regions on one real snapshot. Drawing all of them would be
	/// useless, so this applies a strength floor, splits above and below the market, caps each
	/// side, and collapses a flip or wall that is already inside a selected structural region into
	/// that region rather than drawing a second line through it.
	/// </remarks>
	public sealed class DisplayBuilder
	{
		private readonly GammaEngineOptions options;

		public DisplayBuilder(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>Builds the publishable snapshot.</summary>
		/// <remarks>Not thread-safe: one builder per refresh, as the indicator already does.</remarks>
		public DisplaySnapshot Build(GammaAnalysis analysis, BasisContext basis, double referenceEs,
			double tickSize)
		{
			return Build(analysis, basis, referenceEs, tickSize, null);
		}

		/// <summary>
		/// Builds the publishable snapshot, favouring the regions <paramref name="previous"/> drew.
		/// </summary>
		/// <remarks>
		/// See <see cref="GammaEngineOptions.DisplayKeepShownMargin"/>. Null, or a margin of 0,
		/// selects exactly as the four-argument overload does.
		/// </remarks>
		public DisplaySnapshot Build(GammaAnalysis analysis, BasisContext basis, double referenceEs,
			double tickSize, DisplaySnapshot previous)
		{
			this.previous = previous;

			try
			{
				return BuildCore(analysis, basis, referenceEs, tickSize);
			}
			finally
			{
				this.previous = null;
			}
		}

		private DisplaySnapshot previous;

		/// <summary>True when the previous snapshot drew a scored region at this SPX price.</summary>
		private bool WasShown(DisplayLevel level)
		{
			if (previous == null || options.DisplayKeepShownMargin <= 0)
				return false;

			double within = Math.Max(0.01, options.DisplayKeepShownWithinSpx);

			foreach (DisplayLevel p in previous.Levels)
			{
				// Named flip and walls carry no strength and are placed by their own rule.
				if (p.LevelStrengthScore <= 0)
					continue;

				if (Math.Abs(p.SourcePriceSpx - level.SourcePriceSpx) <= within)
					return true;
			}

			return false;
		}

		/// <summary>
		/// Sets <see cref="DisplayLevel.Side"/>: the side of price, except that a level the previous
		/// refresh drew keeps its old side until price is <see cref="GammaEngineOptions.DisplaySideSwitchPoints"/>
		/// through it.
		/// </summary>
		/// <remarks>
		/// Scored regions are matched to scored regions and named levels (strength 0) to named levels
		/// of the same kind, within <see cref="GammaEngineOptions.DisplayKeepShownWithinSpx"/> SPX:
		/// the same rule the keep margin uses, so a level that moved a strike or two is still itself.
		/// </remarks>
		private void AssignSide(DisplayLevel level)
		{
			int raw = level.DistanceFromSpotEs >= 0 ? 1 : -1;
			level.Side = raw;
			level.SideHeld = false;

			if (previous == null || options.DisplaySideSwitchPoints <= 0)
				return;

			if (Math.Abs(level.DistanceFromSpotEs) >= options.DisplaySideSwitchPoints)
				return;

			double within = Math.Max(0.01, options.DisplayKeepShownWithinSpx);
			bool scored = level.LevelStrengthScore > 0;
			DisplayLevel match = null;

			foreach (DisplayLevel p in previous.Levels)
			{
				if (p.Side == 0 || (p.LevelStrengthScore > 0) != scored || (!scored && p.Kind != level.Kind))
					continue;

				double d = Math.Abs(p.SourcePriceSpx - level.SourcePriceSpx);

				if (d <= within && (match == null || d < Math.Abs(match.SourcePriceSpx - level.SourcePriceSpx)))
					match = p;
			}

			if (match == null || match.Side == raw)
				return;

			level.Side = match.Side;
			level.SideHeld = true;
		}

		private DisplaySnapshot BuildCore(GammaAnalysis analysis, BasisContext basis, double referenceEs,
			double tickSize)
		{
			if (analysis == null)
				throw new ArgumentNullException("analysis");

			if (basis == null)
				throw new ArgumentNullException("basis");

			DisplaySnapshot snap = new DisplaySnapshot
			{
				BuiltUtc = options.UtcNow(),
				// The quote, not the recentred price: the history log's spxSpot keeps one meaning, which
				// the frozen-feed filter in level_study.py relies on.
				UnderlyingSpx = analysis.Snapshot != null ? analysis.Snapshot.QuotedPrice : analysis.UnderlyingPrice,
				CenteredSpx = analysis.UnderlyingPrice,
				IsRecentered = analysis.Snapshot != null && analysis.Snapshot.IsRecentered,
				ReferenceEs = referenceEs,
				Basis = basis,
				SourceLatency = analysis.Snapshot != null
					? analysis.Snapshot.SourceLatencyStatus : SourceLatencyStatus.Unknown,
				DealerAssumption = new DealerGammaModel(options.DealerSign, options.ContractMultiplier).AssumptionText
			};

			if (analysis.Snapshot != null)
				snap.FreshnessNote = analysis.Snapshot.DescribeFreshness(snap.BuiltUtc);

			if (analysis.Buckets != null)
				snap.IndependentBucketsAvailable = analysis.Buckets.Primitives.Count;

			// ---- Translate every scored region -----------------------------------
			foreach (ScoredLevel scored in analysis.ScoredLevels)
				snap.AllCandidates.Add(Translate(scored, basis, referenceEs));

			// ---- Select what to draw ---------------------------------------------
			Select(snap, analysis, basis, referenceEs, tickSize);

			return snap;
		}

		private DisplayLevel Translate(ScoredLevel scored, BasisContext basis, double referenceEs)
		{
			ConfluenceZone z = scored.Zone;

			// The widest contributing cluster carries the interior detail.
			StructuralLevel widest = null;

			foreach (StructuralLevel c in z.ContributingLevels)
				if (c.CoreLowerSpx.HasValue
					&& (widest == null
						|| c.UpperBoundSpx - c.LowerBoundSpx > widest.UpperBoundSpx - widest.LowerBoundSpx))
					widest = c;

			double coreLower = widest != null ? widest.CoreLowerSpx.Value : z.LowerBoundSpx;
			double coreUpper = widest != null ? widest.CoreUpperSpx.Value : z.UpperBoundSpx;

			DisplayLevel level = new DisplayLevel
			{
				SourcePriceSpx = z.ConfluenceCenterSpx,
				SourceCoreLowerSpx = coreLower,
				SourceCoreUpperSpx = coreUpper,
				SourceZoneLowerSpx = z.LowerBoundSpx,
				SourceZoneUpperSpx = z.UpperBoundSpx,

				BasisUsed = basis.BasisPoints,
				BasisTimestampUtc = basis.BasisTimestampUtc,
				BasisMode = basis.Mode,
				BasisAge = basis.Age,
				BasisUncertaintyPoints = basis.UncertaintyPoints,
				BasisConfidenceScore = basis.ConfidenceScore,
				Basis = basis,

				LevelStrengthScore = scored.LevelStrengthScore,
				CalculationConfidenceScore = scored.CalculationConfidenceScore,

				IndependentEvidenceCount = z.IndependentEvidenceCount,
				GammaContribution = z.TotalGammaContribution,
				OpenInterestContribution = z.TotalOiContribution,
				MagnitudeBasis = z.MagnitudeBasis,
				ConfluenceScore = z.ConfluenceScore,
				SessionsSeen = scored.SessionsSeen,
				PersistentRegionId = scored.Region != null ? scored.Region.Id : null,
				StrengthComponents = scored.Components
			};

			level.IndependentPrimitiveBuckets.AddRange(z.IndependentPrimitiveBuckets);
			level.DerivedBuckets.AddRange(z.DerivedBuckets);

			// Translation is a pure shift, so the SPX value stays exactly recoverable.
			level.DisplayedPriceEs = basis.ToFutures(level.SourcePriceSpx);
			level.DistanceFromSpotEs = level.DisplayedPriceEs - referenceEs;

			level.MathematicalHalfWidth = 0.5 * (coreUpper - coreLower);

			// The drawn band never claims more precision than the basis supports.
			level.DisplayedHalfWidth = Math.Max(level.MathematicalHalfWidth, basis.UncertaintyPoints);
			level.WidenedByBasisUncertainty = basis.UncertaintyPoints > level.MathematicalHalfWidth;

			// Displayed confidence is the worse of the maths and the placement.
			level.DisplayConfidenceScore = Math.Min(
				scored.CalculationConfidenceScore,
				basis.Mode == BasisMode.None ? 100.0 : basis.ConfidenceScore);

			AssignSide(level);
			Classify(level, z, level.Side < 0);

			return level;
		}

		/// <summary>
		/// Assigns a structural category and a chart label.
		/// </summary>
		/// <remarks>
		/// Support and resistance are used only where the structure justifies them: a put-dominant
		/// region below the market, or a call-dominant region above it. A put-dominant region
		/// <i>above</i> the market is not resistance in any meaningful sense, so it is labelled by
		/// what it is. Where neither side dominates, the language stays neutral.
		/// </remarks>
		/// <param name="below">The level's side (<see cref="DisplayLevel.Side"/>), which a shallow poke does not change.</param>
		private static void Classify(DisplayLevel level, ConfluenceZone z, bool below)
		{
			bool hasFlip = z.LevelTypes.Contains(StructuralLevelType.GammaFlip);
			bool hasPutWall = z.LevelTypes.Contains(StructuralLevelType.PutWall);
			bool hasCallWall = z.LevelTypes.Contains(StructuralLevelType.CallWall);

			// A flip is a regime boundary and outranks the side story.
			if (hasFlip && z.LevelTypes.Count == 1)
			{
				level.Kind = DisplayLevelKind.GammaFlip;
				level.Label = "Gamma Flip";
				return;
			}

			if (hasFlip)
			{
				level.Kind = DisplayLevelKind.GammaTransition;
				level.Label = "Gamma Transition";
				return;
			}

			if (z.DominantSide == ClusterDominantSide.Put)
			{
				if (hasPutWall && below)
				{
					level.Kind = DisplayLevelKind.PutWall;
					level.Label = "Put Wall";
					return;
				}

				level.Kind = below ? DisplayLevelKind.StructuralGammaSupport : DisplayLevelKind.PutDominantCluster;
				level.Label = below ? "Gamma Support" : "Put Cluster";
				return;
			}

			if (z.DominantSide == ClusterDominantSide.Call)
			{
				if (hasCallWall && !below)
				{
					level.Kind = DisplayLevelKind.CallWall;
					level.Label = "Call Wall";
					return;
				}

				level.Kind = !below ? DisplayLevelKind.StructuralGammaResistance : DisplayLevelKind.CallDominantCluster;
				level.Label = !below ? "Gamma Resistance" : "Call Cluster";
				return;
			}

			level.Kind = DisplayLevelKind.MixedGammaRegion;
			level.Label = "Mixed Gamma";
		}

		/// <summary>
		/// Chooses the few levels worth drawing, and records why the rest were not.
		/// </summary>
		private void Select(DisplaySnapshot snap, GammaAnalysis analysis, BasisContext basis,
			double referenceEs, double tickSize)
		{
			List<DisplayLevel> above = new List<DisplayLevel>();
			List<DisplayLevel> below = new List<DisplayLevel>();

			// Regions drawn last refresh get the keep margin, for the floor and for ranking only.
			Dictionary<DisplayLevel, double> margin = new Dictionary<DisplayLevel, double>();

			foreach (DisplayLevel level in snap.AllCandidates)
				margin[level] = WasShown(level) ? options.DisplayKeepShownMargin : 0.0;

			foreach (DisplayLevel level in snap.AllCandidates)
			{
				if (level.LevelStrengthScore < options.DisplayMinimumStrength - margin[level])
				{
					snap.Rejections.Add(string.Format(CultureInfo.InvariantCulture,
						"ES {0:F2} {1}: strength {2:F1} below the {3:F0} floor{4}",
						level.DisplayedPriceEs, level.Label, level.LevelStrengthScore,
						options.DisplayMinimumStrength - margin[level],
						margin[level] > 0 ? " (kept-level floor)" : ""));
					continue;
				}

				if (options.DisplayMinimumConfidence > 0
					&& level.DisplayConfidenceScore < options.DisplayMinimumConfidence)
				{
					snap.Rejections.Add(string.Format(CultureInfo.InvariantCulture,
						"ES {0:F2} {1}: display confidence {2:F0} below the {3:F0} floor",
						level.DisplayedPriceEs, level.Label, level.DisplayConfidenceScore,
						options.DisplayMinimumConfidence));
					continue;
				}

				// By the level's side, so a support level poked by a point keeps its slot below.
				if (level.Side > 0) above.Add(level);
				else below.Add(level);
			}

			// Strongest first within each side; a region drawn last refresh ranks as if it scored
			// the margin higher, so a newcomer has to beat it clearly to take its place.
			Comparison<DisplayLevel> byStrength = delegate (DisplayLevel a, DisplayLevel b)
			{
				int byScore = (b.LevelStrengthScore + margin[b]).CompareTo(a.LevelStrengthScore + margin[a]);
				if (byScore != 0) return byScore;

				return Math.Abs(a.DistanceFromSpotEs).CompareTo(Math.Abs(b.DistanceFromSpotEs));
			};

			above.Sort(byStrength);
			below.Sort(byStrength);

			Take(snap, above, options.DisplayMaxLevelsAbove, "above");
			Take(snap, below, options.DisplayMaxLevelsBelow, "below");

			// ---- Named levels, only where they add something ---------------------
			AddNamedIfDistinct(snap, analysis, basis, referenceEs, tickSize);

			snap.Levels.Sort(delegate (DisplayLevel a, DisplayLevel b)
			{
				return a.DisplayedPriceEs.CompareTo(b.DisplayedPriceEs);
			});
		}

		private void Take(DisplaySnapshot snap, List<DisplayLevel> side, int max, string label)
		{
			for (int i = 0; i < side.Count; i++)
			{
				if (i < max)
				{
					snap.Levels.Add(side[i]);
					continue;
				}

				snap.Rejections.Add(string.Format(CultureInfo.InvariantCulture,
					"ES {0:F2} {1}: rank {2} {3} the market, beyond the {4} shown",
					side[i].DisplayedPriceEs, side[i].Label, i + 1, label, max));
			}
		}

		/// <summary>
		/// Adds the whole-chain flip and the cumulative walls, unless a selected region already
		/// represents them.
		/// </summary>
		/// <remarks>
		/// Drawing a second line through a region already on the chart adds a line and no
		/// information. "Already represented" means within the region's drawn band, which is the
		/// same tolerance the eye applies.
		/// </remarks>
		private void AddNamedIfDistinct(DisplaySnapshot snap, GammaAnalysis analysis, BasisContext basis,
			double referenceEs, double tickSize)
		{
			if (options.DisplayShowGammaFlip && analysis.ZeroGamma != null && analysis.ZeroGamma.HasCrossing)
				TryAddNamed(snap, basis, referenceEs, analysis.ZeroGamma.Primary.Price,
					DisplayLevelKind.GammaFlip, "Gamma Flip",
					analysis.ZeroGamma.Primary.ConfidenceScore, analysis.CalculationConfidenceScore);

			if (!options.DisplayShowWalls)
				return;

			BucketAnalysis cumulative = null;

			foreach (BucketAnalysis b in analysis.BucketResults)
				if (b.Bucket.IsCumulative)
					cumulative = b;

			if (cumulative == null || cumulative.IsEmpty)
				return;

			if (cumulative.CallWalls != null && cumulative.CallWalls.HasWall)
				TryAddNamed(snap, basis, referenceEs, cumulative.CallWalls.Primary.Strike,
					DisplayLevelKind.CallWall, "Call Wall",
					cumulative.CalculationConfidence, cumulative.CalculationConfidence);

			if (cumulative.PutWalls != null && cumulative.PutWalls.HasWall)
				TryAddNamed(snap, basis, referenceEs, cumulative.PutWalls.Primary.Strike,
					DisplayLevelKind.PutWall, "Put Wall",
					cumulative.CalculationConfidence, cumulative.CalculationConfidence);
		}

		private void TryAddNamed(DisplaySnapshot snap, BasisContext basis, double referenceEs,
			double spxPrice, DisplayLevelKind kind, string label, double crossingConfidence,
			double calcConfidence)
		{
			double es = basis.ToFutures(spxPrice);

			foreach (DisplayLevel existing in snap.Levels)
			{
				if (es < existing.BandLowerEs || es > existing.BandUpperEs)
					continue;

				snap.Rejections.Add(string.Format(CultureInfo.InvariantCulture,
					"{0} at ES {1:F2} is already inside the {2} region at ES {3:F2}; not drawn twice",
					label, es, existing.Label, existing.DisplayedPriceEs));
				return;
			}

			DisplayLevel level = new DisplayLevel
			{
				SourcePriceSpx = spxPrice,
				SourceCoreLowerSpx = spxPrice,
				SourceCoreUpperSpx = spxPrice,
				SourceZoneLowerSpx = spxPrice,
				SourceZoneUpperSpx = spxPrice,
				DisplayedPriceEs = es,
				BasisUsed = basis.BasisPoints,
				BasisTimestampUtc = basis.BasisTimestampUtc,
				BasisMode = basis.Mode,
				BasisAge = basis.Age,
				BasisUncertaintyPoints = basis.UncertaintyPoints,
				BasisConfidenceScore = basis.ConfidenceScore,
				Basis = basis,
				Kind = kind,
				Label = label,
				LevelStrengthScore = 0,   // a named level is not scored against structural regions
				CalculationConfidenceScore = calcConfidence,
				DistanceFromSpotEs = es - referenceEs,
				MathematicalHalfWidth = 0,
				DisplayedHalfWidth = basis.UncertaintyPoints,
				WidenedByBasisUncertainty = basis.UncertaintyPoints > 0
			};

			level.DisplayConfidenceScore = Math.Min(crossingConfidence,
				basis.Mode == BasisMode.None ? 100.0 : basis.ConfidenceScore);

			AssignSide(level);   // a whole-chain wall keeps its name, but its colour follows the side
			snap.Levels.Add(level);
		}
	}
}
