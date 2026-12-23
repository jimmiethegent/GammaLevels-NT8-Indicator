#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Xml.Serialization;
using GammaLevels.Core;
// Aliased because inside namespace NinjaTrader.NinjaScript.Indicators the identifier "Core"
// binds to NinjaTrader.Core, so "GammaCore.BasisMode" would not resolve. Caught by verify-nt8.ps1.
using GammaCore = GammaLevels.Core;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;
#endregion

// NOTE ON ENUM PLACEMENT
// ----------------------
// Every enum used as a [NinjaScriptProperty] must be declared OUTSIDE
// namespace NinjaTrader.NinjaScript.Indicators. NT8 appends a generated region that emits
// overloads into sibling namespaces and references these types unqualified, which fails CS0246
// if they live inside the Indicators namespace. See the folder AGENTS.md, trap 1.
//
// The Core enums (BasisMode, DealerSignConvention, ...) live in namespace GammaLevels.Core and
// are therefore already safe; the ones below are this file's own.

/// <summary>Which expiration preset the indicator analyses.</summary>
public enum GammaExpiryPreset
{
	/// <summary>0 DTE only.</summary>
	ZeroDteOnly,

	/// <summary>0 and 1-5 DTE.</summary>
	ShortDated,

	/// <summary>The full 0-21 DTE set with all four primitive buckets. The default.</summary>
	Standard0To21,

	/// <summary>Adds a 22-45 DTE bucket for longer structural work.</summary>
	Extended0To45
}

/// <summary>How the SPX-to-futures basis is established.</summary>
public enum GammaBasisPreference
{
	/// <summary>Measure when possible, else anchor to the last measurement, else cost of carry.</summary>
	Automatic,

	/// <summary>Measure or anchor only. Never substitute a theoretical figure.</summary>
	MeasuredOrAnchoredOnly,

	/// <summary>Use the fixed basis from the Manual basis setting.</summary>
	Manual,

	/// <summary>No translation. Draw raw SPX prices, for an SPX or SPY chart.</summary>
	None
}

/// <summary>Where the option chain comes from (added 2026-12-09).</summary>
public enum GammaDataSource
{
	/// <summary>Schwab when logged in; Cboe's public file whenever Schwab cannot be used. The default.</summary>
	SchwabThenCboe,

	/// <summary>Schwab only. No login means no levels, and the status line says so.</summary>
	Schwab,

	/// <summary>Cboe's public delayed file only, as before 2026-12-09.</summary>
	Cboe
}

/// <summary>Which oscillator the setup engine compares against price.</summary>
public enum GammaSetupOscillator
{
	Rsi,
	Cci,
	MacdHistogram
}

/// <summary>
/// Which side of the flip price is on. Neutral is not a weak reading of one of the other two:
/// inside the buffer the flip is close enough that a tick either way changes the answer, so
/// there is no regime to trade.
/// </summary>
public enum GammaRegime
{
	Unknown,
	Negative,
	Neutral,
	Positive
}

namespace NinjaTrader.NinjaScript.Indicators
{
	/// <summary>
	/// Structural gamma levels for ES/MES, derived from the live SPX option chain and translated
	/// onto the futures chart with an explicit, measured basis.
	/// </summary>
	/// <remarks>
	/// <para>
	/// All mathematics lives in <c>GammaLevels.Core</c>, which is a plain library with no
	/// NinjaTrader dependency and its own test suite. This file is responsible for lifecycle,
	/// data retrieval, market-data capture, basis measurement inputs, rendering and settings —
	/// and for nothing else. If a calculation is happening here, it is in the wrong place.
	/// </para>
	/// <para>
	/// <b>SPX traceability is preserved end to end.</b> Every drawn level carries the SPX price
	/// the mathematics produced, the basis added to it, and the mode and error bar of that basis.
	/// <c>DisplayedPriceEs - BasisUsed == SourcePriceSpx</c> holds exactly, for every level.
	/// </para>
	/// </remarks>
	public class GammaLevels : Indicator
	{
		#region Nested types

		/// <summary>A downloaded chain shared between every chart running this indicator.</summary>
		private class CachedChain
		{
			public string Payload;
			public DateTime FetchedUtc;
		}

		/// <summary>
		/// A completed analysis shared between charts whose settings are compatible.
		/// </summary>
		/// <remarks>
		/// Three charts on 1, 5 and 15 minute ES ask identical questions of the option chain. They
		/// must not each pull a 12 MB payload, and they must not each rebuild the same curves.
		/// The key includes every setting that changes the answer, so a chart with a different
		/// expiry preset gets its own analysis rather than silently reusing an incompatible one.
		/// </remarks>
		private class CachedAnalysis
		{
			public GammaAnalysis Analysis;
			public DateTime BuiltUtc;
			public string Signature;
			public DateTime FeedTimeUtc;

			/// <summary>The price the analysis was recentred on overnight (2026-12-15), NaN when not.</summary>
			public double CenteredSpx = double.NaN;
		}

		/// <summary>A level the setup engine can treat as support or resistance, in chart space.</summary>
		private struct SetupLevel
		{
			public readonly double Price;
			public readonly string Name;

			public SetupLevel(double price, string name)
			{
				Price = price;
				Name = name;
			}
		}

		#endregion

		#region Fields

		// Cboe moved the file to cdn-api.cboe.com (307 from cdn.cboe.com, seen 2026-11-16) and on 2026-11-20 put it
		// behind Cloudflare's bot filter: plain program requests get 403, so requests carry the
		// headers a Chrome page on www.cboe.com would send. Stopgap only: it can break whenever Cboe tightens the filter.
		private const string CboeUrlFormat = "https://cdn-api.cboe.com/api/global/delayed_quotes/options/{0}.json";
		private const string BrowserUserAgent =
			"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

		// ---- Shared across chart instances ---------------------------------
		private static readonly object cacheLock = new object();
		private static readonly Dictionary<string, CachedChain> chainCache = new Dictionary<string, CachedChain>();
		private static readonly Dictionary<string, CachedAnalysis> analysisCache = new Dictionary<string, CachedAnalysis>();

		/// <summary>
		/// Overnight (2026-12-15): a cached analysis centred within this many SPX points of where this chart
		/// would centre now is reused. Two ES charts (or ES and MES) share; a real move rebuilds.
		/// </summary>
		private const double OvernightCacheTolerancePoints = 1.0;
		private static readonly Dictionary<string, FileLevelStore> storeCache = new Dictionary<string, FileLevelStore>(StringComparer.Ordinal);
		private static readonly Dictionary<string, HistoryLogger> historyCache = new Dictionary<string, HistoryLogger>(StringComparer.Ordinal);
		private static readonly object storeLock = new object();
		private static HttpClient httpClient;
		private static HttpClient schwabHttpClient;   // no browser headers: Schwab is an official API
		private static readonly object httpLock = new object();

		// ---- Analysis pipeline ---------------------------------------------
		private Timer refreshTimer;
		private int fetchInFlight;
		private volatile DisplaySnapshot pendingDisplay;
		private DisplaySnapshot display;              // UI thread only
		private volatile GammaAnalysis pendingAnalysis;
		private GammaAnalysis analysis;               // UI thread only
		private volatile string lastError;
		private volatile bool isFetching;

		// Which feed the drawn levels came from, for the status line (2026-12-09): "Schwab",
		// "Cboe", or "Cboe (Schwab: <why not>)" when the fallback was taken.
		private volatile string lastFeedText;

		// When the feed sent no open interest and the last published figures were used: their time (UTC ticks), else 0.
		private long lastOpenInterestFromTicks;

		// ---- Update-now button (added 2026-11-19) -----------------------------
		// A chart-toolbar button that fetches the chain now instead of waiting for the timer,
		// bypassing the shared download and analysis caches. Same pattern as SetupOddsButton.
		private static readonly object ManualRefreshToken = new object();
		private NinjaTrader.Gui.Chart.Chart refreshChartWindow;
		private System.Windows.Controls.Button refreshButton;    // UI thread only
		private volatile bool manualRefreshPending;

		private BasisContext lastMeasuredBasis;       // carried forward as the anchor

		// ---- Basis persistence + rate calibration (added 2026-10-05) ----------
		// The anchor above lived only in memory, so every recompile or restart dropped the
		// levels back to the theoretical basis (about 8 pts low on 2026-10-05 at a 4.0% rate).
		// It is now saved per contract, and each live measurement also backs out the financing
		// rate the market is implying, so the theoretical fallback tracks the market.
		private bool basisStateLoaded;
		private string basisStateKey;
		private readonly List<KeyValuePair<DateTime, double>> rateSamples = new List<KeyValuePair<DateTime, double>>();
		private double calibratedRate = double.NaN;   // decimal (0.045 = 4.5%)
		private double lastRateUsed = double.NaN;
		private bool lastRateCalibrated;
		private const int RateSampleLimit = 40;
		private const int RateSampleMinimum = 3;
		private double esCloseAt1600 = double.NaN;    // ES at the 16:00 ET bar close, most recent day
		private DateTime esCloseDateEt = DateTime.MinValue;
		private readonly object basisLock = new object();

		// ---- Basis smoothing (added 2026-11-16) --------------------------------
		// This session's raw live measurements. The levels are placed with their median (Core's
		// BasisEngine does the arithmetic), because one pairing is several points noisier than
		// the basis itself and moved every level on every refresh. Guarded by basisLock.
		private readonly List<BasisSample> basisSamples = new List<BasisSample>();
		private const int BasisSampleLimit = 200;

		private GammaEngineOptions engineOptions;

		// ---- Setup engine (bar thread) --------------------------------------
		private const int AtrPeriod = 14;

		private ATR atrIndicator;
		private RSI rsiIndicator;
		private CCI cciIndicator;
		private MACD macdIndicator;

		private readonly List<SetupLevel> setupLevels = new List<SetupLevel>();

		private double lastLowPrice;
		private double lastLowOsc;
		private int lastLowBar = -1;
		private double lastHighPrice;
		private double lastHighOsc;
		private int lastHighBar = -1;

		private double memSupportPrice;
		private string memSupportName;
		private int memSupportBar = -1;
		private double memResistPrice;
		private string memResistName;
		private int memResistBar = -1;

		private int lastSetupBar = int.MinValue / 2;
		private bool setupBackfillDone;

		private GammaRegime lastAlertedRegime = GammaRegime.Unknown;
		private GammaRegime pendingRegime = GammaRegime.Unknown;
		private int pendingRegimeBars;
		private bool regimeSeeded;
		private string lastAlertedChange;
		private bool changeSeeded;

		// ---- Rendering ------------------------------------------------------
		private readonly Dictionary<Brush, SharpDX.Direct2D1.Brush> dxBrushes = new Dictionary<Brush, SharpDX.Direct2D1.Brush>();
		private SharpDX.DirectWrite.TextFormat labelFormat;
		private SharpDX.DirectWrite.TextFormat statusFormat;
		private SharpDX.Direct2D1.StrokeStyle dashStyle;

		// ---- Earlier levels (added 2026-11-01) --------------------------------
		// Built from the level history log on a worker thread; the UI thread only swaps the reference.
		private volatile EarlierLevels earlier;
		private volatile int earlierLoading;
		private DateTime earlierCheckedUtc = DateTime.MinValue;

		// ---- Level changes (added 2026-11-17) ----------------------------------
		// When each current level appeared or last moved, from the history log (worker thread),
		// plus the levels this chart has seen leave (UI thread only).
		private volatile LevelTracks levelTracks;
		private volatile int levelTracksLoading;
		private DateTime levelTracksCheckedUtc = DateTime.MinValue;
		private readonly List<RemovedLevel> goneCandidates = new List<RemovedLevel>();
		private readonly List<RemovedLevel> removedLevels = new List<RemovedLevel>();
		private LevelChange[] levelChanges;          // for display.Levels, cached per minute
		private DisplaySnapshot levelChangesDisplay;
		private LevelTracks levelChangesTracks;
		private long levelChangesMinute;

		// ---- Market Replay (added 2026-12-04) ----------------------------------
		// Connected to Playback, the levels come from this indicator's own logs at the replay time:
		// Cboe's free file has no history, so a download would put today's levels on old bars.
		private volatile bool replayMode;
		private volatile ReplayFrame replayFrame;
		private const int ReplayTickMs = 1000;
		private static readonly Dictionary<string, ReplayLog> replayLogs = new Dictionary<string, ReplayLog>(StringComparer.Ordinal);

		#endregion

		#region Lifecycle

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description = "Structural gamma levels for ES/MES from the live SPX option chain, "
					+ "translated onto the futures chart with a measured basis and an explicit error bar. "
					+ "Gamma exposure is an ESTIMATED model: the feed publishes open interest, not dealer positioning.";
				Name = "GammaLevels";
				Calculate = Calculate.OnPriceChange;
				IsOverlay = true;
				IsChartOnly = true;
				DrawOnPricePanel = true;
				DisplayInDataBox = false;
				PaintPriceMarkers = false;
				IsSuspendedWhileInactive = false;

				// ---- Normal user settings ----
				EnableGammaLevels = true;
				DataSymbol = "_SPX";
				DataSource = GammaDataSource.SchwabThenCboe;   // 2026-12-09
				RefreshMinutes = 5;
				ExpiryPreset = GammaExpiryPreset.Standard0To21;
				MinimumStrength = 60;
				MaxLevelsAbove = 3;
				MaxLevelsBelow = 3;
				KeepShownMargin = 5;                           // 2026-12-10
				SideSwitchPoints = 3;                          // 2026-12-10
				MarkTestsMinutes = 120;                        // 2026-12-10
				TestThroughPoints = 1;                         // 2026-12-10
				ShowCoreZones = true;
				ShowGammaFlip = true;
				ShowWalls = true;
				ShowLabels = true;
				ShowConfidenceInLabel = false;
				ShowStatus = true;
				ShowDiagnostics = false;
				EnablePersistence = true;
				EnableHistoryLog = true;       // needed for back-testing the levels (2026-10-05)
				ShowEarlierLevels = true;      // earlier levels from the history log (2026-11-01)
				EarlierLevelsDays = 3;
				EarlierLevelsOpacity = 45;
				EarlierLevelLabels = true;
				CurrentLevelsFromStart = true;
				SameLevelWithinSpx = 3.0;
				EarlierMovePoints = 2.0;
				JoinEarlierSteps = true;
				EarlierMinMinutes = 15;
				EarlierAtAveragePrice = false;
				EarlierGapMinutes = 30;
				EarlierAsZones = true;         // zones instead of steps (2026-11-02)
				EarlierZoneMaxPoints = 8.0;
				CurrentLevelsFromRthOpen = true;   // current levels from 09:30 ET (2026-11-02)
				ShowLevelSince = true;             // when each level appeared or moved (2026-11-17)
				MarkChangesMinutes = 30;
				ShowRefreshButton = true;          // update-now button on the chart toolbar (2026-11-19)
				ReplayFromLog = true;              // Market Replay draws the logged levels (2026-12-04)
				ArchiveChainMinutes = 30;          // keep Cboe's file for later replays (2026-12-08)
				BasisPreference = GammaBasisPreference.Automatic;
				ManualBasis = 0;
				MaximumBasisAgeMinutes = 1080;
				BasisSmoothingMinutes = 45;        // median of the session's live measurements (2026-11-16)
				CenterOvernightOnFutures = true;   // overnight levels follow ES (2026-12-15)
				ShowUpdateTime = true;            // when the levels were last updated (2026-11-16)
				LabelRightMargin = 125;            // left of Session Levels' labels at the edge (2026-11-16)
				ScaleByStrength = true;            // stronger levels thicker and more solid (2026-11-17)
				StrongestLineWidth = 3.5;
				EarlierMinPixels = 40;             // earlier zones narrower than this are specks (2026-11-16)
				ZoneOpacity = 14;
				LabelFontSize = 11;

				// ---- Advanced ----
				MinOpenInterest = 100;
				GridHalfRangePoints = 150;
				RiskFreeRatePercent = 4.8;     // fallback only; market-implied ~4.83% on Sep 8 - Oct 5 closes. Calibration overrides it.
				UseCalibratedRate = true;
				DividendYieldPercent = 1.2;
				LegacyCompatibilityMode = false;
				Verbose = false;

				// ---- Setups ----
				EnableSetups = true;
				TouchAtrMultiple = 0.25;
				TouchWindowBars = 6;
				SetupOscillator = GammaSetupOscillator.Rsi;
				OscillatorPeriod = 14;
				PivotLeftBars = 5;
				PivotRightBars = 3;
				MaxBarsBetweenPivots = 60;
				RespectGammaRegime = true;
				SetupCooldownBars = 10;
				SetupBackfillBars = 300;
				ShowSetupMarkers = true;
				SetupAlertSound = "Alert2.wav";
				RegimeAlerts = true;
				RegimeConfirmBars = 1;
				RegimeAlertSound = "Alert4.wav";
				LevelChangeAlerts = true;          // alert when a level moves, appears or goes (2026-12-08)
				LevelChangeAlertSound = "Alert3.wav";

				// ---- Colours ----
				SupportBrush = Brushes.LimeGreen;
				ResistanceBrush = Brushes.Crimson;
				FlipBrush = Brushes.Gold;
				NeutralBrush = Brushes.SlateGray;
				StatusBrush = Brushes.Gainsboro;
				WarningBrush = Brushes.Orange;
			}
			else if (State == State.Configure)
			{
				MigrateOldDefaults();
				try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
				catch (Exception) { /* platform already pinned to a modern protocol */ }

				// Basis measurement series (BarsInProgress 1). The basis engine needs a futures
				// observation within 90 s of the Cboe SPX quote stamp. On a 5/15-minute chart the
				// nearest primary bar close is routinely minutes away, so the measurement always
				// failed and fell back to the cost-of-carry estimate (~20 pts off on 2026-10-05).
				// One-minute closes are never more than ~30 s from any stamp. Added
				// unconditionally (not behind a setting) so the series index is always stable.
				AddDataSeries(BarsPeriodType.Minute, 1);
			}
			else if (State == State.DataLoaded)
			{
				engineOptions = BuildOptions();

				atrIndicator = ATR(AtrPeriod);

				switch (SetupOscillator)
				{
					case GammaSetupOscillator.Cci: cciIndicator = CCI(OscillatorPeriod); break;
					case GammaSetupOscillator.MacdHistogram: macdIndicator = MACD(12, 26, 9); break;
					default: rsiIndicator = RSI(OscillatorPeriod, 1); break;
				}

				ResetSetupState();

				if (EnableGammaLevels)
				{
					replayMode = ReplayFromLog && PlaybackConnected();
					int period = TimerPeriodMs();
					refreshTimer = new Timer(OnRefreshTick, null, 250, period);
				}
			}
			else if (State == State.Historical)
			{
				if (EnableGammaLevels && ShowRefreshButton && ChartControl != null)
					ChartControl.Dispatcher.InvokeAsync((Action)AddRefreshButton);
			}
			else if (State == State.Terminated)
			{
				if (refreshTimer != null)
				{
					refreshTimer.Dispose();
					refreshTimer = null;
				}

				if (ChartControl != null)
					ChartControl.Dispatcher.InvokeAsync((Action)RemoveRefreshButton);

				DisposeRenderResources();
			}
		}

		/// <summary>Maps the NinjaScript properties onto the Core options object.</summary>
		/// <remarks>
		/// One place, so a setting cannot mean one thing here and another there. Anything not
		/// exposed keeps the Core default, which is documented on the field itself.
		/// </remarks>
		private GammaEngineOptions BuildOptions()
		{
			GammaEngineOptions o = new GammaEngineOptions
			{
				RiskFreeRate = RiskFreeRatePercent / 100.0,
				RiskFreeRateSource = "indicator setting",
				DividendYield = DividendYieldPercent / 100.0,
				DividendYieldSource = "indicator setting (no feed source exists for this)",
				MinOpenInterest = MinOpenInterest,
				GridHalfRangePoints = Math.Max(25, GridHalfRangePoints),
				DisplayMinimumStrength = MinimumStrength,
				DisplayMaxLevelsAbove = Math.Max(0, MaxLevelsAbove),
				DisplayMaxLevelsBelow = Math.Max(0, MaxLevelsBelow),
				DisplayKeepShownMargin = Math.Max(0, KeepShownMargin),
				DisplayKeepShownWithinSpx = Math.Max(0.01, SameLevelWithinSpx),
				DisplaySideSwitchPoints = Math.Max(0, SideSwitchPoints),
				DisplayShowGammaFlip = ShowGammaFlip,
				DisplayShowWalls = ShowWalls,
				DiagnosticMode = ShowDiagnostics,
				BasisMaxAnchorAgeMinutes = Math.Max(1, MaximumBasisAgeMinutes),
				ManualBasisPoints = ManualBasis,
				BasisSmoothingWindowMinutes = Math.Max(0, BasisSmoothingMinutes)
			};

			switch (ExpiryPreset)
			{
				case GammaExpiryPreset.ZeroDteOnly:
					o.BucketSpec = "0";
					o.MaxDaysToExpiry = 0;
					break;

				case GammaExpiryPreset.ShortDated:
					o.BucketSpec = "0;1-5;0-5*";
					o.MaxDaysToExpiry = 5;
					break;

				case GammaExpiryPreset.Extended0To45:
					o.BucketSpec = "0;1-5;6-10;11-21;22-45;0-21*;0-45*";
					o.MaxDaysToExpiry = 45;
					break;

				default:
					o.BucketSpec = "0;1-5;6-10;11-21;0-21*";
					o.MaxDaysToExpiry = 21;
					break;
			}

			switch (BasisPreference)
			{
				case GammaBasisPreference.Manual:
					o.BasisModePreference = GammaCore.BasisMode.Manual;
					break;

				case GammaBasisPreference.None:
					o.BasisModePreference = GammaCore.BasisMode.None;
					break;

				case GammaBasisPreference.MeasuredOrAnchoredOnly:
					o.BasisModePreference = GammaCore.BasisMode.Unavailable;
					o.BasisAllowTheoreticalFallback = false;
					break;

				default:
					o.BasisModePreference = GammaCore.BasisMode.Unavailable;
					o.BasisAllowTheoreticalFallback = true;
					break;
			}

			if (LegacyCompatibilityMode)
			{
				// Reproduces the pre-Core behaviour for side-by-side comparison. Not a production
				// mode: it prefers the feed's 4-decimal published gamma and omits the dividend
				// yield, both of which are known to be wrong.
				o.PreferPublishedGamma = true;
				o.EnableIvInterpolation = false;
				o.EnableIvInversion = false;
				o.DividendYield = 0.0;
				o.DividendYieldSource = "legacy compatibility: q omitted";
				o.LegacyCompatibility = true;
			}

			return o;
		}

		public override void OnRenderTargetChanged()
		{
			DisposeRenderResources();

			if (RenderTarget == null)
				return;

			labelFormat = new SharpDX.DirectWrite.TextFormat(Core.Globals.DirectWriteFactory, "Arial", LabelFontSize);
			statusFormat = new SharpDX.DirectWrite.TextFormat(Core.Globals.DirectWriteFactory, "Consolas", LabelFontSize);

			// One line each. A status or diagnostic line wider than the panel used to wrap onto the
			// row below it and print over that row's text; now it runs off the edge instead.
			labelFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
			statusFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;

			dashStyle = new SharpDX.Direct2D1.StrokeStyle(Core.Globals.D2DFactory,
				new SharpDX.Direct2D1.StrokeStyleProperties { DashStyle = SharpDX.Direct2D1.DashStyle.Dash });
		}

		private void DisposeRenderResources()
		{
			foreach (SharpDX.Direct2D1.Brush b in dxBrushes.Values)
				if (b != null && !b.IsDisposed)
					b.Dispose();

			dxBrushes.Clear();

			if (labelFormat != null) { labelFormat.Dispose(); labelFormat = null; }
			if (statusFormat != null) { statusFormat.Dispose(); statusFormat = null; }
			if (dashStyle != null) { dashStyle.Dispose(); dashStyle = null; }
		}

		protected override void OnBarUpdate()
		{
			// Only the chart's own series drives alerts and setups. BarsInProgress 1 is the
			// 1-minute basis series, read directly in CaptureMarketObservations().
			if (BarsInProgress != 0)
				return;

			// Levels are drawn entirely in OnRender. Two things here need bar data and both run
			// once per closed bar: the regime alert and the setup engine.
			if (State != State.Realtime || !IsFirstTickOfBar)
				return;

			SyncSnapshot();

			if (display == null)
				return;

			if (RegimeAlerts)
				EvaluateRegimeBar();

			if (LevelChangeAlerts)
			{
				try { EvaluateLevelChangeAlert(); } catch (Exception) { }
			}

			if (!EnableSetups || CurrentBar < SetupWarmupBars() + 2)
				return;

			if (!setupBackfillDone && SetupBackfillBars > 0)
				BackfillSetups();

			EvaluateSetupBar(1, true);
		}

		#endregion

		#region Fetch and analysis

		/// <summary>
		/// Runs one refresh cycle off the UI thread.
		/// </summary>
		/// <remarks>
		/// The whole pipeline — download, parse, analyse, measure basis, translate — happens here,
		/// producing one immutable <see cref="DisplaySnapshot"/> that is published with a single
		/// reference assignment. The render thread only ever reads a completed snapshot, so there
		/// is no window in which it can observe a half-built one.
		/// </remarks>
		private void OnRefreshTick(object state)
		{
			// The update-now button passes ManualRefreshToken: fetch the chain again even when
			// another chart downloaded it a moment ago. The timer passes null.
			bool forced = ReferenceEquals(state, ManualRefreshToken);

			if (Interlocked.CompareExchange(ref fetchInFlight, 1, 0) != 0)
				return;

			// Market Replay: the levels come from the log at the replay time, never from a download.
			bool replay = ReplayFromLog && PlaybackConnected();

			if (replay != replayMode)
				SwitchReplayMode(replay);

			if (replay)
			{
				ReplayTick(forced);
				return;
			}

			isFetching = true;

			// The basis needs market data, which may only be read on the UI thread. Capture it
			// there first, then hand the immutable observations to the background work.
			BasisInputs basisInputs = null;
			double referenceEs = 0;
			double tickSize = 0.25;

			try
			{
				ChartControl cc = ChartControl;

				if (cc != null)
					cc.Dispatcher.Invoke((Action)delegate
					{
						UpdateRefreshButton();
						basisInputs = CaptureMarketObservations(out referenceEs, out tickSize);
					});
			}
			catch (Exception)
			{
				// Chart closing mid-flight. The cycle below will fall back to no basis.
			}

			BasisInputs captured = basisInputs;
			double capturedEs = referenceEs;
			double capturedTick = tickSize;

			Task.Run(delegate
			{
				try
				{
					RunCycle(captured, capturedEs, capturedTick, forced);
					lastError = null;
				}
				catch (Exception ex)
				{
					lastError = ex.Message;

					if (Verbose)
						Print(Name + " refresh failed: " + ex);
				}
				finally
				{
					isFetching = false;
					manualRefreshPending = false;
					Interlocked.Exchange(ref fetchInFlight, 0);
					RequestRepaint();
				}
			});
		}

		private void RunCycle(BasisInputs basisInputs, double referenceEs, double tickSize, bool forced)
		{
			GammaEngineOptions options = engineOptions ?? BuildOptions();

			string feedText;
			string payload = GetSourcedPayload(DataSource, DataSymbol, Math.Max(1, RefreshMinutes), forced, options, out feedText);
			bool fromSchwab = SchwabChainParser.IsSchwabPayload(payload);

			// Neither feed keeps history: a saved copy is the only way to re-test these levels later.
			// Schwab's copies are saved too since 2026-12-09, under their own name (.schwab.json.gz).
			if (ArchiveChainMinutes > 0)
			{
				try { ArchiveChain(DataSymbol, payload, ArchiveChainMinutes, fromSchwab); } catch (Exception) { }
			}

			// ---- Analysis, shared between compatible charts ---------------------
			// Overnight (2026-12-15) the chain is analysed at futures minus basis, not at the SPX close.
			Func<ChainSnapshot, double> centerFor = null;

			if (CenterOvernightOnFutures && !LegacyCompatibilityMode && !options.PreferPublishedGamma && basisInputs != null)
			{
				BasisInputs observed = basisInputs;
				centerFor = delegate(ChainSnapshot chain) { return OvernightCenter(chain, observed, options); };
			}

			GammaAnalysis result = GetOrBuildAnalysis(payload, options, forced, centerFor);

			lastFeedText = feedText;
			Interlocked.Exchange(ref lastOpenInterestFromTicks, result.Snapshot != null ? result.Snapshot.OpenInterestFromUtc.Ticks : 0);

			pendingAnalysis = result;

			// ---- Basis ----------------------------------------------------------
			BasisContext basis = ResolveBasis(result, basisInputs, options);

			// ---- Translate and select -------------------------------------------
			// The last snapshot this chart built, so a level already drawn keeps its place unless
			// it clearly loses it (Keep shown levels, 2026-12-10).
			DisplaySnapshot snapshot = new DisplayBuilder(options)
				.Build(result, basis, referenceEs > 0 ? referenceEs : result.UnderlyingPrice + basis.BasisPoints,
					tickSize, pendingDisplay);

			pendingDisplay = snapshot;

			// Share the drawn levels with other indicators (GammaFlowSignals) via GammaLevelBoard.cs.
			try { PublishToBoard(result, basis, snapshot); } catch (Exception) { }

			if (EnableHistoryLog)
				LogHistory(snapshot);

			if (Verbose)
				Print(string.Format(CultureInfo.InvariantCulture,
					"{0}: {1} contracts, SPX {2:F2}, {3} zones, {4} drawn | {5}",
					Name, result.AggregatedContracts, result.UnderlyingPrice,
					result.ConfluenceZones.Count, snapshot.Levels.Count, basis.Describe()));
		}

		/// <summary>
		/// Reuses a completed analysis when another chart has already produced a compatible one.
		/// </summary>
		/// <remarks>
		/// Keyed on the feed timestamp plus every setting that changes the answer. A chart with a
		/// different expiry preset, open-interest floor or gamma-source policy gets its own
		/// analysis; a chart differing only in bar interval or colours shares.
		/// </remarks>
		private GammaAnalysis GetOrBuildAnalysis(string payload, GammaEngineOptions options, bool forced,
			Func<ChainSnapshot, double> centerFor)
		{
			bool fromSchwab = SchwabChainParser.IsSchwabPayload(payload);
			string signature = AnalysisSignature(options);

			// Only Schwab extends the key, so Cboe analyses keep the settings hash the
			// candidates log and the studies have used since 2026-11-18. The overnight centre is
			// deliberately not in the signature: same settings, same hash, only a different price.
			if (fromSchwab)
				signature += "|schwab";

			CachedAnalysis hit = null;

			lock (cacheLock)
			{
				CachedAnalysis cached;

				if (!forced
					&& analysisCache.TryGetValue(signature, out cached)
					&& cached.Analysis != null
					&& DateTime.UtcNow - cached.BuiltUtc < TimeSpan.FromSeconds(Math.Max(30, RefreshMinutes * 30)))
					hit = cached;
			}

			// A cached analysis is reused only if it sits at (about) the price this chart would centre
			// on now: another chart, or a chart with the setting off, may have built it elsewhere.
			if (hit != null)
			{
				double want = centerFor != null && hit.Analysis.Snapshot != null ? centerFor(hit.Analysis.Snapshot) : double.NaN;

				if (double.IsNaN(want) ? double.IsNaN(hit.CenteredSpx)
					: !double.IsNaN(hit.CenteredSpx) && Math.Abs(want - hit.CenteredSpx) <= OvernightCacheTolerancePoints)
					return hit.Analysis;
			}

			DateTime nowEt = EasternNow();

			double strikeHalfRange = options.StrikeHalfRangePoints(
				// A first pass needs a price to size the strike window; the parser refines it.
				4000.0, 0.15, options.MaxDaysToExpiry / 365.0);

			// Size from the underlying itself rather than a guess, by parsing with a generous
			// window and letting the coverage assessment report what was actually available.
			ChainSnapshot chain = fromSchwab
				? new SchwabChainParser(options).Parse(payload, nowEt, ParseStrikeHalfRange(options))
				: new CboeChainParser(options).Parse(payload, nowEt, ParseStrikeHalfRange(options));

			// Schwab can send every open interest as zero (2026-12-21 evening): the last published figures
			// stand in, and the status line says so. A chain with any open interest of its own is not touched.
			if (fromSchwab)
				new OpenInterestStore(OpenInterestStore.DefaultDirectory()).Apply(chain, DataSymbol, DateTime.UtcNow);

			double centered = centerFor != null ? centerFor(chain) : double.NaN;

			if (!double.IsNaN(centered))
				chain.Recenter(centered);

			GammaEngine engine = new GammaEngine(options);
			GammaAnalysis result = engine.Analyze(chain);

			// A chain with nothing in it is bad data, not a market where every level vanished
			// (2026-12-07). Fail the refresh before it is scored, cached, logged or drawn, so the
			// chart keeps the last good levels and the status line says why.
			string emptyReason = EmptyAnalysisReason(result, fromSchwab ? "Schwab chain" : "Cboe file");

			if (emptyReason != null)
				throw new InvalidOperationException(emptyReason);

			if (EnablePersistence)
			{
				FileLevelStore store = GetStore();

				lock (storeLock)
					engine.ApplyPersistenceAndScore(result, store, DataSymbol,
						nowEt.Date, ExpectedMovePoints(result));
			}
			else
			{
				engine.ApplyPersistenceAndScore(result, null, DataSymbol,
					nowEt.Date, ExpectedMovePoints(result));
			}

			lock (cacheLock)
			{
				analysisCache[signature] = new CachedAnalysis
				{
					Analysis = result,
					BuiltUtc = DateTime.UtcNow,
					Signature = signature,
					FeedTimeUtc = chain.FeedTimeUtc,
					CenteredSpx = centered
				};
			}

			if (EnableHistoryLog)
				LogCandidates(result, signature);

			return result;
		}

		/// <summary>
		/// Null when the analysis found anything at all; otherwise the status-line reason.
		/// </summary>
		/// <remarks>
		/// Every trading day since logging began (18 Nov 2026) one or two refreshes between 09:41
		/// and 09:46 ET came back with no confluence zone, no gamma flip and no cumulative wall,
		/// as Cboe's delayed file moved from the previous close to the new session; the next
		/// refresh was always normal. A real SPX chain never has none of the three.
		/// </remarks>
		private static string EmptyAnalysisReason(GammaAnalysis result, string feedName)
		{
			if (result == null)
				return "no analysis - kept the previous levels";

			if (result.ConfluenceZones.Count > 0)
				return null;

			if (result.ZeroGamma != null && result.ZeroGamma.HasCrossing)
				return null;

			foreach (BucketAnalysis b in result.BucketResults)
			{
				if (!b.Bucket.IsCumulative || b.IsEmpty)
					continue;

				if ((b.CallWalls != null && b.CallWalls.HasWall) || (b.PutWalls != null && b.PutWalls.HasWall))
					return null;
			}

			ChainCoverage cov = result.Coverage;

			return string.Format(CultureInfo.InvariantCulture,
				"{3} empty ({0} usable of {1}, OI {2:F0}) - kept previous levels",
				cov != null ? cov.UsableContracts : 0, cov != null ? cov.TotalContracts : 0,
				cov != null ? cov.TotalOpenInterest : 0, feedName);
		}

		/// <summary>The strike half-range both parsers load, and the Schwab request asks for.</summary>
		private static double ParseStrikeHalfRange(GammaEngineOptions options)
		{
			return Math.Max(400.0, options.GridHalfRangePoints * 3.0);
		}

		/// <summary>Everything that changes the analysis. Anything absent must not change it.</summary>
		private string AnalysisSignature(GammaEngineOptions o)
		{
			return string.Format(CultureInfo.InvariantCulture,
				"{0}|{1}|{2}|{3:F0}|{4:F0}|{5:F4}|{6:F4}|{7}|{8}|{9}",
				DataSymbol, o.BucketSpec, o.MaxDaysToExpiry, o.MinOpenInterest,
				o.GridHalfRangePoints, o.RiskFreeRate, o.DividendYield,
				o.PreferPublishedGamma, o.DealerSign, EnablePersistence);
		}

		/// <summary>
		/// Publishes the levels just built to GammaFlowShared.GammaLevelBoard so indicators on
		/// other charts can use them without fetching the chain again. Added 2026-10-05.
		/// </summary>
		private void PublishToBoard(GammaAnalysis result, BasisContext basis, DisplaySnapshot snapshot)
		{
			if (snapshot == null || basis == null)
				return;

			List<GammaFlowShared.GammaBoardLevel> board = new List<GammaFlowShared.GammaBoardLevel>();
			foreach (DisplayLevel l in snapshot.Levels)
				board.Add(new GammaFlowShared.GammaBoardLevel(l.DisplayedPriceEs, l.DisplayedHalfWidth,
					l.Kind.ToString(), l.Label, l.LevelStrengthScore));

			double flip = double.NaN;
			double net = 0;
			if (result != null && result.ZeroGamma != null)
			{
				net = result.ZeroGamma.NetGammaAtReference;
				if (result.ZeroGamma.HasCrossing)
					flip = basis.ToFutures(result.ZeroGamma.Primary.Price);
			}

			GammaFlowShared.GammaLevelBoard.Publish(new GammaFlowShared.GammaBoardSnapshot(
				DateTime.UtcNow, DataSymbol, board, flip, net, basis.UncertaintyPoints,
				basis.Mode.ToString(), basis.BasisPoints, basis.BasisTimestampUtc, basis.ConfidenceScore,
				double.IsNaN(lastRateUsed) ? double.NaN : lastRateUsed * 100.0, lastRateCalibrated));
		}

		/// <summary>A rough expected move, for the proximity kernel. Zero falls back to a fraction of spot.</summary>
		private static double ExpectedMovePoints(GammaAnalysis result)
		{
			if (result.Snapshot == null || result.Snapshot.RepresentativeIv <= 0)
				return 0;

			// One session of the chain's own volatility.
			return result.UnderlyingPrice * result.Snapshot.RepresentativeIv * Math.Sqrt(1.0 / 252.0);
		}

		private void LogHistory(DisplaySnapshot snapshot)
		{
			try
			{
				HistoryLogger logger = GetHistoryLogger();

				lock (storeLock)
					logger.Append(DataSymbol, HistoryLogger.RecordsFrom(snapshot, DataSymbol));
			}
			catch (Exception)
			{
				// History is an enhancement; never let it break a refresh.
			}
		}

		private FileLevelStore GetStore()
		{
			lock (storeLock)
			{
				FileLevelStore store;

				if (!storeCache.TryGetValue(DataSymbol ?? "_SPX", out store))
				{
					store = new FileLevelStore(FileLevelStore.DefaultDirectory());
					storeCache[DataSymbol ?? "_SPX"] = store;
				}

				return store;
			}
		}

		private HistoryLogger GetHistoryLogger()
		{
			lock (storeLock)
			{
				HistoryLogger logger;

				if (!historyCache.TryGetValue(DataSymbol ?? "_SPX", out logger))
				{
					logger = new HistoryLogger(HistoryLogger.DefaultDirectory(), 20000);
					historyCache[DataSymbol ?? "_SPX"] = logger;
				}

				return logger;
			}
		}

		private void RequestRepaint()
		{
			ChartControl cc = ChartControl;

			if (cc == null)
				return;

			cc.Dispatcher.InvokeAsync(delegate
			{
				try
				{
					UpdateRefreshButton();
					cc.InvalidateVisual();
				}
				catch (Exception) { /* chart closed mid-flight */ }
			});
		}

		// ---- Update-now button (added 2026-11-19) ------------------------------

		private const string RefreshButtonIdleText = "↻ Gamma";
		private const string RefreshButtonBusyText = "↻ Updating...";

		/// <summary>Adds the update-now button to the chart toolbar. UI thread.</summary>
		private void AddRefreshButton()
		{
			if (refreshButton != null || ChartControl == null)
				return;

			refreshChartWindow = System.Windows.Window.GetWindow(ChartControl.Parent) as NinjaTrader.Gui.Chart.Chart;

			if (refreshChartWindow == null)
				return;

			refreshButton = new System.Windows.Controls.Button
			{
				Content = RefreshButtonIdleText,
				Margin = new System.Windows.Thickness(4, 0, 4, 0),
				Padding = new System.Windows.Thickness(6, 0, 6, 0),
				ToolTip = "Update the gamma levels now: download Cboe's option chain again and rebuild the levels, "
					+ "instead of waiting for the next automatic refresh (every " + Math.Max(1, RefreshMinutes)
					+ " min). Cboe's data is itself about 15 minutes delayed, so this cannot be more recent than that."
			};

			refreshButton.Click += OnRefreshButtonClick;
			refreshChartWindow.MainMenu.Add(refreshButton);

			// The toolbar belongs to the window, not the tab: every tab with this indicator adds a
			// button to it. Show ours only while our tab is the selected one (2026-11-20).
			if (refreshChartWindow.MainTabControl != null)
				refreshChartWindow.MainTabControl.SelectionChanged += OnChartTabChanged;

			UpdateRefreshButtonVisibility();
			UpdateRefreshButton();
		}

		/// <summary>True when the tab holding this chart is the selected tab of its window. UI thread.</summary>
		private bool IsOwnTabSelected()
		{
			NinjaTrader.Gui.Chart.Chart window = refreshChartWindow;

			if (window == null || window.MainTabControl == null)
				return true;

			System.Windows.Controls.TabItem selected = window.MainTabControl.SelectedItem as System.Windows.Controls.TabItem;

			if (selected == null)
				return true;

			ChartTab tab = selected.Content as ChartTab;
			return tab == null || tab.ChartControl == ChartControl;
		}

		private void UpdateRefreshButtonVisibility()
		{
			if (refreshButton != null)
				refreshButton.Visibility = IsOwnTabSelected()
					? System.Windows.Visibility.Visible
					: System.Windows.Visibility.Collapsed;
		}

		private void OnChartTabChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
		{
			// SelectionChanged bubbles up from controls inside the tabs; only the tab control's own counts.
			if (!ReferenceEquals(e.OriginalSource, sender))
				return;

			UpdateRefreshButtonVisibility();
		}

		/// <summary>Removes the button when the indicator is removed or the chart closes. UI thread.</summary>
		private void RemoveRefreshButton()
		{
			if (refreshButton == null)
				return;

			refreshButton.Click -= OnRefreshButtonClick;

			if (refreshChartWindow != null)
			{
				if (refreshChartWindow.MainTabControl != null)
					refreshChartWindow.MainTabControl.SelectionChanged -= OnChartTabChanged;

				refreshChartWindow.MainMenu.Remove(refreshButton);
			}

			refreshButton = null;
			refreshChartWindow = null;
		}

		/// <summary>Shows whether a refresh (automatic or manual) is running. UI thread.</summary>
		private void UpdateRefreshButton()
		{
			System.Windows.Controls.Button b = refreshButton;

			if (b == null)
				return;

			bool busy = isFetching || manualRefreshPending;
			b.Content = busy ? RefreshButtonBusyText : RefreshButtonIdleText;
			b.IsEnabled = !busy;
		}

		private void OnRefreshButtonClick(object sender, System.Windows.RoutedEventArgs e)
		{
			if (!EnableGammaLevels || State == State.Terminated)
				return;

			// A refresh already running finishes on its own; the button is disabled meanwhile.
			if (Volatile.Read(ref fetchInFlight) != 0)
				return;

			manualRefreshPending = true;
			UpdateRefreshButton();
			RequestRepaint();

			// Restart the automatic cycle so the next timed refresh is a full period after this one.
			Timer timer = refreshTimer;

			if (timer != null)
			{
				int period = TimerPeriodMs();

				try { timer.Change(period, period); }
				catch (ObjectDisposedException) { return; }
			}

			// Off the UI thread: OnRefreshTick marshals its market-data capture back to it.
			ThreadPool.QueueUserWorkItem(OnRefreshTick, ManualRefreshToken);
		}

		private static HttpClient Http
		{
			get
			{
				lock (httpLock)
				{
					if (httpClient == null)
					{
						HttpClientHandler handler = new HttpClientHandler();

						if (handler.SupportsAutomaticDecompression)
							handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

						httpClient = new HttpClient(handler);
						httpClient.Timeout = TimeSpan.FromSeconds(90);
						httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
						httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
						httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.cboe.com/");
						httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.cboe.com");
					}

					return httpClient;
				}
			}
		}

		/// <summary>
		/// The chain from the chosen source, falling back to Cboe when allowed (2026-12-09).
		/// <paramref name="feedText"/> says what was used, for the status line.
		/// </summary>
		/// <remarks>
		/// Schwab is tried on every refresh, so the chart returns to Schwab by itself after the
		/// weekly login is redone. Without a login the attempt fails at the credentials file,
		/// before any network call, so the fallback costs nothing.
		/// </remarks>
		private static string GetSourcedPayload(GammaDataSource source, string symbol, int refreshMinutes, bool forced,
			GammaEngineOptions options, out string feedText)
		{
			if (source == GammaDataSource.Cboe)
			{
				feedText = "Cboe";
				return GetChainPayload(symbol, refreshMinutes, forced);
			}

			try
			{
				string body = GetSchwabPayload(symbol, refreshMinutes, forced, options);
				feedText = "Schwab";
				return body;
			}
			catch (Exception ex)
			{
				if (source == GammaDataSource.Schwab)
					throw;

				string payload = GetChainPayload(symbol, refreshMinutes, forced);
				feedText = "Cboe (Schwab: " + Shorten(ex.Message, 60) + ")";
				return payload;
			}
		}

		private static HttpClient SchwabHttp
		{
			get
			{
				lock (httpLock)
				{
					if (schwabHttpClient == null)
					{
						HttpClientHandler handler = new HttpClientHandler();

						if (handler.SupportsAutomaticDecompression)
							handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

						// Shorter than Cboe's 90 s: a slow Schwab must leave time for the Cboe fallback.
						schwabHttpClient = new HttpClient(handler);
						schwabHttpClient.Timeout = TimeSpan.FromSeconds(30);
					}

					return schwabHttpClient;
				}
			}
		}

		/// <summary>Schwab's chain for the window this chart analyses, shared across charts like Cboe's.</summary>
		private static string GetSchwabPayload(string symbol, int refreshMinutes, bool forced, GammaEngineOptions options)
		{
			TimeSpan maxAge = TimeSpan.FromSeconds(Math.Max(30, refreshMinutes * 30));
			string url = SchwabChainRequest.BuildUrl(symbol, EasternNow(), options.MaxDaysToExpiry, ParseStrikeHalfRange(options));
			string cacheKey = "schwab|" + url;

			lock (cacheLock)
			{
				CachedChain cached;

				if (!forced && chainCache.TryGetValue(cacheKey, out cached) && DateTime.UtcNow - cached.FetchedUtc < maxAge)
					return cached.Payload;
			}

			string token = SchwabAuth.GetAccessToken(SchwabHttp, SchwabCredentials.DefaultPath);
			string body;

			using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url))
			{
				req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
				req.Headers.TryAddWithoutValidation("Accept", "application/json");

				using (HttpResponseMessage response = SchwabHttp.SendAsync(req).GetAwaiter().GetResult())
				{
					body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

					if (!response.IsSuccessStatusCode)
						throw new HttpRequestException("Schwab chain " + (int)response.StatusCode + " " + Shorten(body, 80));
				}
			}

			if (!SchwabChainParser.IsSchwabPayload(body))
				throw new FormatException("Schwab chain response was not a chain");

			lock (cacheLock)
				chainCache[cacheKey] = new CachedChain { Payload = body, FetchedUtc = DateTime.UtcNow };

			return body;
		}

		/// <summary>Returns the raw chain JSON, reusing a recent download across charts.</summary>
		private static string GetChainPayload(string symbol, int refreshMinutes, bool forced)
		{
			TimeSpan maxAge = TimeSpan.FromSeconds(Math.Max(30, refreshMinutes * 30));

			lock (cacheLock)
			{
				CachedChain cached;

				if (!forced && chainCache.TryGetValue(symbol, out cached) && DateTime.UtcNow - cached.FetchedUtc < maxAge)
					return cached.Payload;
			}

			string url = string.Format(CboeUrlFormat, symbol);
			string body;

			using (HttpResponseMessage response = Http.GetAsync(url).GetAwaiter().GetResult())
			{
				response.EnsureSuccessStatusCode();
				body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
			}

			lock (cacheLock)
				chainCache[symbol] = new CachedChain { Payload = body, FetchedUtc = DateTime.UtcNow };

			return body;
		}

		private static readonly object archiveLock = new object();

		/// <summary>
		/// Saves a gzipped copy of the chain, at most one per <paramref name="everyMinutes"/>,
		/// during regular hours (Cboe 2026-12-08, Schwab 2026-12-09).
		/// </summary>
		/// <remarks>
		/// Neither feed keeps history, and nothing else on this machine does, so a level that was
		/// never saved can never be rebuilt or re-tested. Cboe's copies are keyed by the file's own
		/// timestamp (UTC), not the clock: every chart sees the same download, and only the first
		/// writes it. Schwab's response carries no generation time and is real time, so its copies
		/// are keyed by the clock and named <c>_SPX_HHmm.schwab.json.gz</c>, a different layout
		/// that a Cboe reader must not pick up. Weekdays 09:25-16:20 ET (the overnight chain is the
		/// last close, unchanged). About 1.8 MB a Cboe copy. Never throws into the refresh: the
		/// caller swallows failures.
		/// </remarks>
		private static void ArchiveChain(string symbol, string payload, int everyMinutes, bool fromSchwab)
		{
			if (string.IsNullOrEmpty(payload) || everyMinutes <= 0)
				return;

			DateTime feedUtc;

			if (fromSchwab)
			{
				feedUtc = DateTime.UtcNow;
			}
			else
			{
				int head = Math.Min(payload.Length, 200);
				System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
					payload.Substring(0, head), "\"timestamp\"\\s*:\\s*\"([^\"]+)\"");

				if (!m.Success || !DateTime.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture,
						DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out feedUtc))
					return;
			}

			DateTime et = CashSessionCalendar.ToEastern(DateTime.SpecifyKind(feedUtc, DateTimeKind.Utc));
			int minute = et.Hour * 60 + et.Minute;

			if (et.DayOfWeek == DayOfWeek.Saturday || et.DayOfWeek == DayOfWeek.Sunday
				|| minute < 9 * 60 + 25 || minute > 16 * 60 + 20)
				return;

			int slot = minute / everyMinutes * everyMinutes;
			string safe = (symbol ?? "_SPX").Replace('/', '_').Replace('\\', '_');
			string dir = System.IO.Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
				"GammaLevels", "chains", safe, et.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
			string path = System.IO.Path.Combine(dir, string.Format(CultureInfo.InvariantCulture,
				fromSchwab ? "{0}_{1:00}{2:00}.schwab.json.gz" : "{0}_{1:00}{2:00}.json.gz",
				safe, slot / 60, slot % 60));

			lock (archiveLock)
			{
				if (System.IO.File.Exists(path))
					return;

				System.IO.Directory.CreateDirectory(dir);
				string tmp = path + ".tmp";

				using (System.IO.FileStream fs = System.IO.File.Create(tmp))
				using (System.IO.Compression.GZipStream gz = new System.IO.Compression.GZipStream(
					fs, System.IO.Compression.CompressionLevel.Optimal))
				{
					byte[] bytes = Encoding.UTF8.GetBytes(payload);
					gz.Write(bytes, 0, bytes.Length);
				}

				System.IO.File.Move(tmp, path);
			}
		}

		private static DateTime EasternNow()
		{
			return CashSessionCalendar.ToEastern(DateTime.UtcNow);
		}

		#endregion

		#region Basis

		/// <summary>
		/// Captures futures observations from the chart, on the UI thread.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Uses only documented NinjaScript APIs against the chart's own <c>Bars</c> series.
		/// Nothing here reads NinjaTrader's storage format.
		/// </para>
		/// <para>
		/// Bar times in NinjaTrader stamp the <b>close</b> of the bar, in the trading hours'
		/// timezone. Both are converted to UTC here so the basis engine compares like with like;
		/// getting that conversion wrong would silently offset every pairing by the timezone
		/// difference and turn a good measurement into a bad one.
		/// </para>
		/// <para>
		/// Absolute indexing into <c>Bars</c>, not <c>Close[0]</c>. That indexer is relative to
		/// how far <c>OnBarUpdate</c> has walked, and during a historical load it returns a
		/// mid-history bar — which in the previous implementation produced a basis 126 points
		/// wrong and moved every level with it.
		/// </para>
		/// </remarks>
		private BasisInputs CaptureMarketObservations(out double referenceEs, out double tickSize)
		{
			referenceEs = 0;
			tickSize = 0.25;

			BasisInputs inputs = new BasisInputs
			{
				NowUtc = DateTime.UtcNow,
				SourceLatency = SourceLatencyStatus.Unknown
			};

			try
			{
				if (Instrument != null && Instrument.MasterInstrument != null)
					tickSize = Instrument.MasterInstrument.TickSize;

				if (Instrument != null && Instrument.Expiry != DateTime.MinValue)
					inputs.FuturesExpiryDate = ActualEquityIndexExpiry(Instrument.Expiry);

				// Prefer the 1-minute basis series; fall back to the chart's own bars.
				NinjaTrader.Data.Bars src = (BarsArray != null && BarsArray.Length > 1 && BarsArray[1] != null && BarsArray[1].Count >= 2)
					? BarsArray[1]
					: Bars;

				if (src == null || src.Count < 2)
					return inputs;

				int lastBar = src.Count - 1;
				double lastClose = src.GetClose(lastBar);

				if (lastClose <= 0 || double.IsNaN(lastClose))
				{
					lastBar = src.Count - 2;
					lastClose = src.GetClose(lastBar);
				}

				if (lastClose <= 0 || double.IsNaN(lastClose))
					return inputs;

				referenceEs = lastClose;

				// Bar timestamps are in the time zone set under Tools > Options > General, NOT the
				// trading-hours template's zone (CME index templates are Central; the platform may
				// display another zone). Converting with the template zone shifted every observation by
				// an hour -- harmless while the 15-minute closes failed the 90 s pairing anyway, but
				// with the 1-minute series it would pair live SPX with hour-old ES and "measure" a
				// wrong basis. Use the platform display zone; fall back to the template zone.
				TimeZoneInfo barZone = null;
				try { barZone = NinjaTrader.Core.Globals.GeneralOptions.TimeZoneInfo; }
				catch (Exception) { barZone = null; }

				if (barZone == null)
					barZone = src.TradingHours != null && src.TradingHours.TimeZoneInfo != null
						? src.TradingHours.TimeZoneInfo
						: TimeZoneInfo.Local;

				// A bounded window of recent bars is enough: the engine only needs an observation
				// near the SPX stamp, and the Cboe quote is at most tens of minutes old.
				int wanted = Math.Min(lastBar + 1, 600);

				for (int i = lastBar - wanted + 1; i <= lastBar; i++)
				{
					if (i < 0)
						continue;

					double close = src.GetClose(i);

					if (close <= 0 || double.IsNaN(close))
						continue;

					DateTime barUtc;

					try { barUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(src.GetTime(i), DateTimeKind.Unspecified), barZone); }
					catch (Exception) { continue; }

					inputs.FuturesHistory.Add(new MarketObservation(close, barUtc));

					// The bar ending exactly 16:00 ET is the futures price at the cash close,
					// paired once a day with the official SPX close for rate calibration.
					DateTime barEt = CashSessionCalendar.ToEastern(barUtc);
					if (barEt.TimeOfDay == CashSessionCalendar.CloseEt)
					{
						lock (basisLock)
						{
							esCloseAt1600 = close;
							esCloseDateEt = barEt.Date;
						}
					}
				}

				if (inputs.FuturesHistory.Count > 0)
					inputs.LatestFutures = inputs.FuturesHistory[inputs.FuturesHistory.Count - 1];

				// Recent realised movement, so the timestamp-mismatch term reflects today rather
				// than a constant.
				inputs.FuturesPointsPerMinute = EstimatePointsPerMinute(inputs.FuturesHistory);
			}
			catch (Exception)
			{
				// A partially loaded chart is not an error; the basis will simply be unavailable.
			}

			return inputs;
		}

		/// <summary>
		/// NT8's <c>Instrument.Expiry</c> is the contract MONTH (e.g. 2026-12-01 for DEC26), not the
		/// expiration day. CME equity index futures (ES, MES, NQ, MNQ, ...) expire on the third
		/// Friday of that month. Feeding the 1st of the month into the cost-of-carry model shaved
		/// ~17 days off time-to-expiry and understated the theoretical basis by ~11 pts on
		/// 2026-10-05 (33.7 vs ~44.6), which then made the 10-pt disagreement guard in
		/// GammaCore.Basis reject a correct measured basis of 49.3.
		/// </summary>
		private static DateTime ActualEquityIndexExpiry(DateTime contractMonth)
		{
			// Already a plausible third-Friday date: keep it.
			if (contractMonth.Day >= 15 && contractMonth.Day <= 21 && contractMonth.DayOfWeek == DayOfWeek.Friday)
				return contractMonth;

			DateTime first = new DateTime(contractMonth.Year, contractMonth.Month, 1);
			int offset = ((int)DayOfWeek.Friday - (int)first.DayOfWeek + 7) % 7;
			// 09:30 ET settlement; the carry model only needs day precision.
			return first.AddDays(offset + 14).AddHours(9.5);
		}

		/// <summary>Mean absolute movement per minute across the recent observations.</summary>
		private static double EstimatePointsPerMinute(List<MarketObservation> history)
		{
			if (history == null || history.Count < 3)
				return 0;

			double totalMove = 0;
			double totalMinutes = 0;

			for (int i = 1; i < history.Count; i++)
			{
				double minutes = (history[i].TimestampUtc - history[i - 1].TimestampUtc).TotalMinutes;

				if (minutes <= 0 || minutes > 60)
					continue;

				totalMove += Math.Abs(history[i].Price - history[i - 1].Price);
				totalMinutes += minutes;
			}

			return totalMinutes > 0 ? totalMove / totalMinutes : 0;
		}

		private BasisContext ResolveBasis(GammaAnalysis result, BasisInputs inputs, GammaEngineOptions options)
		{
			if (inputs == null)
				inputs = new BasisInputs { NowUtc = DateTime.UtcNow };

			GammaEngineOptions basisOptions;
			bool useCal;
			BasisContext basis = ComputeBasis(result.Snapshot, inputs, options, out basisOptions, out useCal);

			if (basis.IsMeasured)
			{
				lock (basisLock)
				{
					lastMeasuredBasis = basis;
					RememberBasisSample(basis, inputs.NowUtc);
				}

				// The anchor carried overnight is the smoothed figure, not the last raw pairing.
				SaveAnchor(basis);
			}

			// Calibrate from the official close only (ES 16:00 vs SPX close, once per day). Intraday
			// pairings carry feed-delay noise; the close pairing does not.
			TryAddCloseSample(result, inputs, basisOptions);

			lastRateUsed = basisOptions.RiskFreeRate;
			lastRateCalibrated = useCal;

			if (Verbose)
				Print(string.Format(CultureInfo.InvariantCulture, "{0}: basis {1} | rate {2:F3}% ({3})",
					Name, basis.Describe(), lastRateUsed * 100.0, useCal ? "calibrated" : "setting"));

			return basis;
		}

		/// <summary>
		/// Overnight (2026-12-15): the price to analyse this chain at, or NaN to keep the feed's quote.
		/// </summary>
		/// <remarks>
		/// Runs before the analysis, so it resolves the basis on a copy of the observations; nothing is
		/// remembered or saved here. <see cref="ResolveBasis"/> then resolves the same basis from the same
		/// inputs after the analysis, and commits it. Never throws: a failure keeps the quote.
		/// </remarks>
		private double OvernightCenter(ChainSnapshot chain, BasisInputs observed, GammaEngineOptions options)
		{
			try
			{
				if (chain == null || observed == null)
					return double.NaN;

				BasisInputs copy = CopyBasisInputs(observed);
				GammaEngineOptions basisOptions;
				bool useCal;
				BasisContext basis = ComputeBasis(chain, copy, options, out basisOptions, out useCal);

				string why;
				double centered = GammaCore.OvernightCentering.CenteredSpot(chain.QuotedPrice, chain.UnderlyingQuoteTimeUtc,
					copy.LatestFutures, basis, copy.NowUtc, GammaCore.OvernightCentering.DefaultStaleAfter, out why);

				if (Verbose)
					Print(Name + ": overnight centre - " + why);

				return centered;
			}
			catch (Exception)
			{
				return double.NaN;
			}
		}

		/// <summary>A copy whose lists can be added to without touching the original.</summary>
		private static BasisInputs CopyBasisInputs(BasisInputs src)
		{
			BasisInputs copy = new BasisInputs
			{
				Spx = src.Spx,
				LatestFutures = src.LatestFutures,
				NowUtc = src.NowUtc,
				PreviousMeasured = src.PreviousMeasured,
				SourceLatency = src.SourceLatency,
				FuturesExpiryDate = src.FuturesExpiryDate,
				UnderlyingSpotHint = src.UnderlyingSpotHint,
				FuturesPointsPerMinute = src.FuturesPointsPerMinute,
				ObservedBasisVolatilityPoints = src.ObservedBasisVolatilityPoints
			};

			copy.FuturesHistory.AddRange(src.FuturesHistory);
			copy.RecentMeasuredBasis.AddRange(src.RecentMeasuredBasis);
			return copy;
		}

		/// <summary>
		/// The basis for this chain's quote, with no side effects beyond loading saved state. Fills
		/// <paramref name="inputs"/> in place, so give each call its own.
		/// </summary>
		private BasisContext ComputeBasis(ChainSnapshot snap, BasisInputs inputs, GammaEngineOptions options,
			out GammaEngineOptions basisOptions, out bool useCal)
		{
			// The quote the feed gave, never an overnight recentred price: that one comes from the basis.
			double quoted = snap != null ? snap.QuotedPrice : 0;

			// The SPX observation is the Cboe quote, stamped with the feed's own timestamp — not
			// with "now". Pairing a delayed cash print against a live futures price measures the
			// delay, not the basis.
			// 2026-10-05: prefer the underlying's own quote time (Cboe last_trade_time). FeedTimeUtc
			// is when the delayed file was generated, ~15 min after its prices; pairing ES there
			// measured basis + the ES move over the delay, and the 10-pt gate then let only the
			// low readings through (measured +51.5 vs ~57 from the official close on 2026-10-05).
			if (snap != null && snap.UnderlyingQuoteTimeUtc != DateTime.MinValue)
				inputs.Spx = new MarketObservation(quoted, snap.UnderlyingQuoteTimeUtc);
			else if (snap != null && snap.FeedTimeUtc != DateTime.MinValue)
				inputs.Spx = new MarketObservation(quoted, snap.FeedTimeUtc);

			// Always supplied, even when the quote above could not be built. Cost of carry needs a
			// price to scale, not a synchronized observation, so withholding this is what left the
			// basis Unavailable -- and levels drawn in SPX space -- whenever the feed omitted its
			// timestamp.
			inputs.UnderlyingSpotHint = quoted;

			// Saved anchor and calibrated rate for this contract, once per contract.
			EnsureBasisStateLoaded(inputs.FuturesExpiryDate);

			// Theoretical figure from the market-implied rate when enough live measurements exist.
			// Used for the fallback AND for the measurement sanity gate, so the gate is centred on
			// what the market has actually been doing rather than on a typed-in guess.
			basisOptions = options;
			double cal;
			lock (basisLock)
				cal = calibratedRate;
			useCal = UseCalibratedRate && !double.IsNaN(cal) && !LegacyCompatibilityMode
				&& BasisPreference != GammaBasisPreference.Manual && BasisPreference != GammaBasisPreference.None;
			if (useCal)
			{
				basisOptions = BuildOptions();
				basisOptions.RiskFreeRate = cal;
				basisOptions.RiskFreeRateSource = "calibrated from measured basis (median of recent live measurements)";
			}

			lock (basisLock)
			{
				inputs.PreviousMeasured = lastMeasuredBasis;
				inputs.RecentMeasuredBasis.AddRange(basisSamples);
			}

			return new BasisEngine(basisOptions).Resolve(inputs);
		}

		/// <summary>
		/// Keeps this refresh's raw measurement for the next refreshes to take a median with.
		/// Call with basisLock held.
		/// </summary>
		/// <remarks>
		/// The RAW pairing, never the smoothed figure: a median of medians would lag. One entry per
		/// SPX quote, so two charts or a re-run on the same Cboe file do not count twice.
		/// </remarks>
		private void RememberBasisSample(BasisContext basis, DateTime nowUtc)
		{
			DateTime stamp = basis.SpxObservationTimestamp;

			if (stamp == DateTime.MinValue)
				return;

			for (int i = 0; i < basisSamples.Count; i++)
				if (basisSamples[i].TimestampUtc == stamp)
					return;

			basisSamples.Add(new BasisSample(basis.RawMeasuredBasisPoints, stamp));

			// Core only pools the same session inside its window; this just bounds the list.
			basisSamples.RemoveAll(x => (nowUtc - x.TimestampUtc).TotalHours > 8);

			while (basisSamples.Count > BasisSampleLimit)
				basisSamples.RemoveAt(0);
		}

		/// <summary>
		/// Charts saved before 2026-10-05 carry the old defaults in the workspace, which override
		/// SetDefaults. Move a setting only if it still holds an old default value, so anything
		/// the user chose deliberately is left alone.
		/// </summary>
		private void MigrateOldDefaults()
		{
			bool oldInstance = RiskFreeRatePercent == 4.0 || RiskFreeRatePercent == 4.5;
			if (!oldInstance)
				return;

			RiskFreeRatePercent = 4.8;
			if (!EnableHistoryLog)
				EnableHistoryLog = true;
			UseCalibratedRate = true;
			Print(Name + ": updated saved settings to the 2026-10-05 calibration (risk-free rate 4.8%, history log on, rate calibration on).");
		}

		#region Basis persistence and rate calibration

		private static string BasisStateDirectory()
		{
			return System.IO.Path.Combine(System.IO.Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GammaLevels"), "basis");
		}

		private static string SafeKey(string key)
		{
			StringBuilder sb = new StringBuilder(key.Length);
			foreach (char c in key)
				sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
			return sb.ToString();
		}

		private static string R(double v)
		{
			return v.ToString("R", CultureInfo.InvariantCulture);
		}

		private static double ParseD(string s)
		{
			double v;
			return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
		}

		private static DateTime ParseTicksUtc(string s)
		{
			long t;
			return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out t) && t > 0
				? new DateTime(t, DateTimeKind.Utc) : DateTime.MinValue;
		}

		private static void WriteAtomic(string path, string content)
		{
			System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
			string tmp = path + ".tmp";
			System.IO.File.WriteAllText(tmp, content, Encoding.UTF8);
			if (System.IO.File.Exists(path))
				System.IO.File.Delete(path);
			System.IO.File.Move(tmp, path);
		}

		/// <summary>Loads the saved anchor and rate samples for this contract (once per contract).</summary>
		private void EnsureBasisStateLoaded(DateTime futuresExpiry)
		{
			if (futuresExpiry == DateTime.MinValue)
				return;

			string key = SafeKey((DataSymbol ?? "_SPX") + "_" + futuresExpiry.ToString("yyyyMMdd", CultureInfo.InvariantCulture));

			lock (basisLock)
			{
				if (basisStateLoaded && key == basisStateKey)
					return;

				// A different contract (roll) has a different basis: drop the old anchor and the
				// measurements the median is taken over.
				if (basisStateKey != null && key != basisStateKey)
				{
					lastMeasuredBasis = null;
					basisSamples.Clear();
				}

				basisStateLoaded = true;
				basisStateKey = key;
				rateSamples.Clear();
				calibratedRate = double.NaN;
			}

			BasisContext anchor = LoadAnchor(key);
			List<KeyValuePair<DateTime, double>> samples = LoadRateSamples(key);

			lock (basisLock)
			{
				if (anchor != null && (lastMeasuredBasis == null || lastMeasuredBasis.BasisTimestampUtc < anchor.BasisTimestampUtc))
					lastMeasuredBasis = anchor;
				rateSamples.AddRange(samples);
				calibratedRate = MedianRate(rateSamples);
			}

			if (Verbose)
				Print(string.Format(CultureInfo.InvariantCulture, "{0}: basis state {1}: anchor {2}, {3} rate samples, calibrated rate {4}",
					Name, key, anchor != null ? anchor.BasisPoints.ToString("+0.00", CultureInfo.InvariantCulture) + " @ " + anchor.BasisTimestampUtc.ToString("u", CultureInfo.InvariantCulture) : "none",
					samples.Count, double.IsNaN(calibratedRate) ? "n/a" : (calibratedRate * 100).ToString("F3", CultureInfo.InvariantCulture) + "%"));
		}

		private void SaveAnchor(BasisContext b)
		{
			string key;
			lock (basisLock)
				key = basisStateKey;
			if (key == null || b == null)
				return;

			try
			{
				string line = string.Join("|", new[]
				{
					"v1", R(b.BasisPoints),
					b.BasisTimestampUtc.Ticks.ToString(CultureInfo.InvariantCulture),
					R(b.SpxObservationPrice), b.SpxObservationTimestamp.Ticks.ToString(CultureInfo.InvariantCulture),
					R(b.EsObservationPrice), b.EsObservationTimestamp.Ticks.ToString(CultureInfo.InvariantCulture),
					b.TimestampDifference.Ticks.ToString(CultureInfo.InvariantCulture),
					R(b.ConfidenceScore)
				});
				WriteAtomic(System.IO.Path.Combine(BasisStateDirectory(), key + ".anchor.txt"), line);
			}
			catch (Exception ex)
			{
				if (Verbose)
					Print(Name + ": could not save basis anchor: " + ex.Message);
			}
		}

		private static BasisContext LoadAnchor(string key)
		{
			try
			{
				string path = System.IO.Path.Combine(BasisStateDirectory(), key + ".anchor.txt");
				if (!System.IO.File.Exists(path))
					return null;

				string[] p = System.IO.File.ReadAllText(path, Encoding.UTF8).Trim().Split('|');
				if (p.Length < 9 || p[0] != "v1")
					return null;

				BasisContext b = new BasisContext
				{
					// Stored as the measurement it was, so the engine's anchor path accepts it and
					// applies its own age limit and widening error bar.
					Mode = GammaCore.BasisMode.MeasuredLive,
					BasisPoints = ParseD(p[1]),
					BasisTimestampUtc = ParseTicksUtc(p[2]),
					SpxObservationPrice = ParseD(p[3]),
					SpxObservationTimestamp = ParseTicksUtc(p[4]),
					EsObservationPrice = ParseD(p[5]),
					EsObservationTimestamp = ParseTicksUtc(p[6]),
					ConfidenceScore = ParseD(p[8])
				};
				long gap;
				if (long.TryParse(p[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out gap))
					b.TimestampDifference = new TimeSpan(gap);

				if (double.IsNaN(b.BasisPoints) || b.BasisTimestampUtc == DateTime.MinValue)
					return null;
				return b;
			}
			catch (Exception)
			{
				return null;
			}
		}

		private static List<KeyValuePair<DateTime, double>> LoadRateSamples(string key)
		{
			List<KeyValuePair<DateTime, double>> list = new List<KeyValuePair<DateTime, double>>();
			try
			{
				string path = System.IO.Path.Combine(BasisStateDirectory(), key + ".rates.txt");
				if (!System.IO.File.Exists(path))
					return list;

				foreach (string line in System.IO.File.ReadAllLines(path, Encoding.UTF8))
				{
					string[] p = line.Split('|');
					if (p.Length < 2)
						continue;
					DateTime t = ParseTicksUtc(p[0]);
					double r = ParseD(p[1]);
					if (t != DateTime.MinValue && !double.IsNaN(r) && (DateTime.UtcNow - t).TotalDays <= 10)
						list.Add(new KeyValuePair<DateTime, double>(t, r));
				}
			}
			catch (Exception)
			{
				// start fresh
			}
			while (list.Count > RateSampleLimit)
				list.RemoveAt(0);
			return list;
		}

		/// <summary>
		/// After the cash close: pairs the official SPX close (the feed's price once its quote time
		/// is at/after 16:00 ET) with ES at the 16:00 ET bar close and records the implied rate.
		/// One sample per day. Same arithmetic as <see cref="AddRateSample"/>.
		/// </summary>
		private void TryAddCloseSample(GammaAnalysis result, BasisInputs inputs, GammaEngineOptions opts)
		{
			// The official close is the feed's quote, never an overnight recentred price.
			if (!UseCalibratedRate || result == null || result.Snapshot == null || inputs == null
				|| inputs.FuturesExpiryDate == DateTime.MinValue || result.Snapshot.QuotedPrice <= 0)
				return;

			DateTime quoteUtc = result.Snapshot.UnderlyingQuoteTimeUtc;
			if (quoteUtc == DateTime.MinValue)
				return;     // without the quote time we cannot tell a close from an intraday print

			DateTime quoteEt = CashSessionCalendar.ToEastern(quoteUtc);
			if (quoteEt.TimeOfDay < CashSessionCalendar.CloseEt)
				return;     // not the closing print yet

			double es;
			DateTime esDate;
			lock (basisLock)
			{
				es = esCloseAt1600;
				esDate = esCloseDateEt;
			}
			if (double.IsNaN(es) || esDate != quoteEt.Date)
				return;

			DateTime closeEt = esDate.Add(CashSessionCalendar.CloseEt);
			DateTime keyUtc;
			try
			{
				keyUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(closeEt, DateTimeKind.Unspecified),
					TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
			}
			catch (Exception)
			{
				return;
			}

			double spot = result.Snapshot.QuotedPrice;
			double basisPts = es - spot;
			double years = (inputs.FuturesExpiryDate - closeEt).TotalDays / 365.0;
			if (years < 0.02 || Math.Abs(basisPts) > spot * 0.02)
				return;

			double implied = opts.DividendYield + Math.Log(1.0 + basisPts / spot) / years;
			if (double.IsNaN(implied) || double.IsInfinity(implied) || implied < 0.0 || implied > 0.12)
				return;

			if (StoreRateSample(keyUtc, implied, inputs.NowUtc) && Verbose)
				Print(string.Format(CultureInfo.InvariantCulture, "{0}: close sample {1:yyyy-MM-dd}: ES {2:F2} - SPX {3:F2} = {4:F2} -> rate {5:F3}%",
					Name, esDate, es, spot, basisPts, implied * 100.0));
		}

		/// <summary>
		/// Backs out the financing rate implied by a live measurement:
		/// basis = spot * (exp((r - q) * t) - 1)  =>  r = q + ln(1 + basis / spot) / t,
		/// the exact inverse of the theoretical formula, so with this rate the theoretical figure
		/// reproduces the measured basis.
		/// </summary>
		private void AddRateSample(BasisContext b, BasisInputs inputs, GammaEngineOptions opts)
		{
			if (b == null || inputs == null || inputs.FuturesExpiryDate == DateTime.MinValue || b.SpxObservationPrice <= 0)
				return;

			// Only tightly paired measurements. A loose pairing is mostly price noise.
			if (Math.Abs(b.TimestampDifference.TotalSeconds) > 60)
				return;

			double years = (inputs.FuturesExpiryDate - CashSessionCalendar.ToEastern(inputs.NowUtc)).TotalDays / 365.0;

			// Inside about a week of expiry the carry is a few points and a 1-point pairing error
			// swings the implied rate wildly.
			if (years < 0.02)
				return;

			double implied = opts.DividendYield + Math.Log(1.0 + b.BasisPoints / b.SpxObservationPrice) / years;

			if (double.IsNaN(implied) || double.IsInfinity(implied) || implied < 0.0 || implied > 0.12)
				return;

			StoreRateSample(b.BasisTimestampUtc, implied, inputs.NowUtc);
		}

		/// <summary>Adds one sample (ignored if that timestamp is already stored), recomputes the median, saves.</summary>
		private bool StoreRateSample(DateTime keyUtc, double implied, DateTime nowUtc)
		{
			List<KeyValuePair<DateTime, double>> copy;
			string key;
			lock (basisLock)
			{
				foreach (KeyValuePair<DateTime, double> existing in rateSamples)
					if (existing.Key == keyUtc)
						return false;   // already have this one

				rateSamples.Add(new KeyValuePair<DateTime, double>(keyUtc, implied));
				rateSamples.Sort((a, c) => a.Key.CompareTo(c.Key));
				rateSamples.RemoveAll(x => (nowUtc - x.Key).TotalDays > 10);
				while (rateSamples.Count > RateSampleLimit)
					rateSamples.RemoveAt(0);

				calibratedRate = MedianRate(rateSamples);
				copy = new List<KeyValuePair<DateTime, double>>(rateSamples);
				key = basisStateKey;
			}

			if (key == null)
				return true;

			try
			{
				StringBuilder sb = new StringBuilder();
				foreach (KeyValuePair<DateTime, double> s in copy)
					sb.Append(s.Key.Ticks.ToString(CultureInfo.InvariantCulture)).Append('|').Append(R(s.Value)).Append('\n');
				WriteAtomic(System.IO.Path.Combine(BasisStateDirectory(), key + ".rates.txt"), sb.ToString());
			}
			catch (Exception ex)
			{
				if (Verbose)
					Print(Name + ": could not save rate samples: " + ex.Message);
			}
			return true;
		}

		/// <summary>Median, robust to the odd bad pairing. NaN until there are enough samples.</summary>
		private static double MedianRate(List<KeyValuePair<DateTime, double>> samples)
		{
			if (samples == null || samples.Count < RateSampleMinimum)
				return double.NaN;
			List<double> v = new List<double>(samples.Count);
			foreach (KeyValuePair<DateTime, double> s in samples)
				v.Add(s.Value);
			v.Sort();
			int n = v.Count;
			return n % 2 == 1 ? v[n / 2] : 0.5 * (v[n / 2 - 1] + v[n / 2]);
		}

		#endregion

		#endregion

		#region Rendering

		protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
		{
			base.OnRender(chartControl, chartScale);

			if (RenderTarget == null || chartControl == null || chartScale == null || ChartPanel == null)
				return;

			SyncSnapshot();

			if (ShowStatus || ShowUpdateTime)
				RenderStatus();

			if (!EnableGammaLevels || display == null)
				return;

			SharpDX.Direct2D1.AntialiasMode prior = RenderTarget.AntialiasMode;
			RenderTarget.AntialiasMode = SharpDX.Direct2D1.AntialiasMode.PerPrimitive;

			try
			{
				renderZone = BarZone();
				EarlierLevels past = ShowEarlierLevels ? CurrentEarlier() : null;
				List<EarlierStep> covered = new List<EarlierStep>();
				float[] starts = new float[display.Levels.Count];

				// The log is current when its newest refresh is this one (give or take a refresh);
				// otherwise (logging off) the current levels run across the whole chart as before.
				bool logCurrent = past != null
					&& Math.Abs((display.BuiltUtc - past.NewestUtc).TotalMinutes) <= 2 * Math.Max(1, RefreshMinutes);

				// Each current level starts where its latest step began (the time it reached this
				// price), or with Average price where the level appeared; that part is then drawn by
				// RenderLevel, not twice. A level the log hasn't caught up with yet starts at this refresh.
				// With Start at the RTH open, every current level starts at the latest 09:30 ET instead.
				float openX = float.NaN;

				if (CurrentLevelsFromRthOpen)
				{
					openX = XOfUtc(chartControl, LatestRthOpenUtc(ClockUtc()));
					openX = float.IsNaN(openX) ? ChartPanel.X : Math.Max(ChartPanel.X, Math.Min(ChartPanel.X + ChartPanel.W, openX));
				}

				for (int i = 0; i < display.Levels.Count; i++)
				{
					starts[i] = float.IsNaN(openX) ? ChartPanel.X : openX;

					if (!logCurrent)
						continue;

					EarlierStep step = MatchOpenStep(past, display.Levels[i], covered);

					if (step != null)
						covered.Add(step);

					if (!CurrentLevelsFromStart || CurrentLevelsFromRthOpen)
						continue;

					DateTime from = step == null ? display.BuiltUtc
						: EarlierAsZones && step.Zone != null ? step.Zone.StartUtc
						: EarlierAtAveragePrice ? step.Run.StartUtc : step.StartUtc;
					float x = XOfUtc(chartControl, from);
					starts[i] = float.IsNaN(x) ? ChartPanel.X : Math.Max(ChartPanel.X, Math.Min(ChartPanel.X + ChartPanel.W, x));
				}

				if (past != null)
					RenderEarlier(chartControl, chartScale, past, covered);

				for (int i = 0; i < display.Levels.Count; i++)
					RenderLevel(chartScale, display.Levels[i], starts[i]);

				// After every band and line, so no label ends up underneath a neighbour's band.
				RenderLevelLabels(chartScale);

				if (ShowDiagnostics)
					RenderDiagnostics();
			}
			finally
			{
				RenderTarget.AntialiasMode = prior;
			}
		}

		/// <summary>Promotes whatever the background produced. Never blocks, never computes.</summary>
		private void SyncSnapshot()
		{
			if (replayMode)
			{
				SyncReplaySnapshot();
				return;
			}

			DisplaySnapshot incoming = pendingDisplay;

			if (incoming != null && !ReferenceEquals(incoming, display))
			{
				try { NoteRemovedLevels(display, incoming); }
				catch (Exception) { /* change tracking is an enhancement */ }

				display = incoming;
				FillSetupLevels();
			}

			GammaAnalysis incomingAnalysis = pendingAnalysis;

			if (incomingAnalysis != null && !ReferenceEquals(incomingAnalysis, analysis))
				analysis = incomingAnalysis;
		}

		/// <summary>
		/// Draws one level: a shaded core band and a line at the anchor price.
		/// </summary>
		/// <remarks>
		/// The band is the honest part. Its half-width is the larger of the mathematical core and
		/// the basis error bar, so a level placed by a stale overnight anchor is visibly a band
		/// rather than a hairline. Drawing a thin line at a price the basis cannot support would
		/// be claiming precision that is not there.
		/// </remarks>
		private void RenderLevel(ChartScale chartScale, DisplayLevel level, float left)
		{
			Brush wpf = BrushFor(level);
			SharpDX.Direct2D1.Brush brush = GetDxBrush(wpf);

			if (brush == null)
				return;

			float y = chartScale.GetYByValue(level.DisplayedPriceEs);
			float right = ChartPanel.X + ChartPanel.W;

			// 0 = the weakest level drawn, 1 = strength 100. Off: every level as before.
			float strength = ScaleByStrength ? StrengthFraction(level) : 1f;

			// ---- Core band ------------------------------------------------------
			if (ShowCoreZones && level.DisplayedHalfWidth > 0)
			{
				float top = chartScale.GetYByValue(level.BandUpperEs);
				float bottom = chartScale.GetYByValue(level.BandLowerEs);

				if (bottom < top)
				{
					float swap = top;
					top = bottom;
					bottom = swap;
				}

				SharpDX.Direct2D1.Brush fill = GetDxBrush(wpf);

				if (fill != null)
				{
					float previousOpacity = fill.Opacity;
					fill.Opacity = Math.Max(0, Math.Min(100, ZoneOpacity)) / 100f
						* (ScaleByStrength ? 0.5f + 0.5f * strength : 1f);

					RenderTarget.FillRectangle(
						new SharpDX.RectangleF(left, top, right - left, Math.Max(1f, bottom - top)), fill);

					fill.Opacity = previousOpacity;
				}
			}

			// ---- Anchor line ----------------------------------------------------
			// Dashed when the basis is not a live measurement, so a carried-forward or
			// theoretical placement is visually distinct without reading the label.
			bool solid = level.BasisMode == GammaCore.BasisMode.MeasuredLive
				|| level.BasisMode == GammaCore.BasisMode.Manual
				|| level.BasisMode == GammaCore.BasisMode.None;

			float width = solid ? 1.6f : 1.2f;
			float lineOpacity = 1f;

			if (ScaleByStrength)
			{
				// Weakest: a little thinner than before and half-transparent. Strongest: the
				// chosen width, solid. A dashed line stays a quarter thinner than a solid one.
				float weak = width * 0.75f;
				float strong = (float)Math.Max(weak, Math.Min(8.0, StrongestLineWidth)) * (solid ? 1f : 0.75f);
				width = weak + strength * (strong - weak);
				lineOpacity = 0.5f + 0.5f * strength;
			}

			float previousLineOpacity = brush.Opacity;
			brush.Opacity = previousLineOpacity * lineOpacity;

			RenderTarget.DrawLine(
				new SharpDX.Vector2(left, y), new SharpDX.Vector2(right, y),
				brush, width, solid ? null : dashStyle);

			brush.Opacity = previousLineOpacity;

			// The label is drawn by RenderLevelLabels, once every level's band and line are down.
		}

		/// <summary>
		/// Where a level's strength sits between the weakest level drawn (0) and 100 (1).
		/// </summary>
		/// <remarks>
		/// Scaled from <see cref="MinimumStrength"/> rather than from 0, because nothing below it
		/// is drawn: with the default 60, a 0-100 scale would put every line in the top 40% and
		/// they would all look alike. The flip and the cumulative walls are not scored (their
		/// strength is 0 by construction) and are the chain's main named levels, so they are
		/// drawn at full weight.
		/// </remarks>
		private float StrengthFraction(DisplayLevel level)
		{
			double score = level.LevelStrengthScore;

			if (score < 0.5)
				return 1f;

			double floor = Math.Max(0, Math.Min(95, MinimumStrength));
			double t = (score - floor) / (100.0 - floor);

			return (float)Math.Max(0, Math.Min(1, t));
		}

		/// <summary>
		/// The current levels' labels at the right edge, placed so that no two overlap.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Each label used to be drawn above its own line at the right edge, whatever was already
		/// there. Two levels a few points apart (a call wall and the flip 5 points above it, on
		/// 2026-11-16) printed one label on top of the other and neither could be read.
		/// </para>
		/// <para>
		/// The stronger level keeps the natural place, above its line at the edge. A weaker
		/// neighbour goes below its own line when that side is free, and otherwise steps left
		/// along its own line until it clears. A label never leaves its line, so there is never a
		/// question of which level it names.
		/// </para>
		/// <para>
		/// Each label sits on a patch of the chart's background colour so it stays readable over
		/// bars and over the bands.
		/// </para>
		/// </remarks>
		private void RenderLevelLabels(ChartScale chartScale)
		{
			if (!ShowLabels || labelFormat == null || display == null || display.Levels.Count == 0)
				return;

			float panelLeft = ChartPanel.X;
			// Clear of whatever other indicators write at the very edge (Session Levels' PDH, CWH,
			// NY AM L ...): the two sets of labels were printed over each other there.
			float edge = ChartPanel.X + ChartPanel.W - Math.Max(0, LabelRightMargin);
			float top = ChartPanel.Y;
			float bottom = ChartPanel.Y + ChartPanel.H;
			double tickSize = TickSizeOrDefault();
			int count = display.Levels.Count;

			float[] ys = new float[count];
			List<int> order = new List<int>(count);

			for (int i = 0; i < count; i++)
			{
				ys[i] = chartScale.GetYByValue(display.Levels[i].DisplayedPriceEs);
				order.Add(i);
			}

			// Strongest first: it gets the natural place and the weaker neighbour moves.
			List<DisplayLevel> levels = display.Levels;

			order.Sort(delegate(int a, int b)
			{
				int byStrength = levels[b].LevelStrengthScore.CompareTo(levels[a].LevelStrengthScore);
				return byStrength != 0 ? byStrength : a.CompareTo(b);
			});

			SharpDX.Direct2D1.Brush back = null;

			try
			{
				if (ChartControl != null)
					back = GetDxBrush(ChartControl.Properties.ChartBackground);
			}
			catch (Exception)
			{
				back = null;   // no patch; the text is still drawn
			}

			List<SharpDX.RectangleF> placed = new List<SharpDX.RectangleF>();
			DateTime nowUtc = ClockUtc();
			TimeZoneInfo zone = renderZone ?? BarZone();
			LevelChange[] changes = CurrentLevelChanges(nowUtc);
			List<LevelTestBar> testBars = RecentTestBars(nowUtc);

			if (changes != null && changes.Length != count)
				changes = null;

			foreach (int i in order)
			{
				DisplayLevel level = levels[i];
				LevelChange change = changes != null ? changes[i] : null;
				float y = ys[i];

				if (y < top || y > bottom)
					continue;

				SharpDX.Direct2D1.Brush brush = GetDxBrush(BrushFor(level));

				if (brush == null)
					continue;

				using (SharpDX.DirectWrite.TextLayout layout = new SharpDX.DirectWrite.TextLayout(
					Core.Globals.DirectWriteFactory, LevelLabel(level, tickSize, change, nowUtc, zone, testBars), labelFormat,
					ChartPanel.W, labelFormat.FontSize * 1.6f))
				{
					float w = layout.Metrics.Width;
					float h = layout.Metrics.Height;
					float yAbove = y - h - 2;
					float yBelow = y + 3;

					// Above the line unless another level's line runs through that space and the
					// space below is clear, or the label would leave the panel.
					bool lineAbove = false;
					bool lineBelow = false;

					for (int k = 0; k < count; k++)
					{
						if (k == i)
							continue;

						if (ys[k] > yAbove - 1 && ys[k] < y)
							lineAbove = true;

						if (ys[k] > y && ys[k] < yBelow + h + 1)
							lineBelow = true;
					}

					bool belowFirst = lineAbove && !lineBelow;

					if (yAbove < top)
						belowFirst = true;

					if (yBelow + h > bottom)
						belowFirst = false;

					float x = edge - w;

					// Where it goes if nothing is free: an overlapped label beats a missing one.
					SharpDX.RectangleF rect = new SharpDX.RectangleF(x - 3, belowFirst ? yBelow : yAbove, w + 6, h);
					bool found = false;

					for (int attempt = 0; attempt < 8 && !found; attempt++)
					{
						float next = x;

						for (int side = 0; side < 2 && !found; side++)
						{
							bool below = (side == 0) == belowFirst;
							SharpDX.RectangleF candidate = new SharpDX.RectangleF(x - 3, below ? yBelow : yAbove, w + 6, h);
							SharpDX.RectangleF hit;

							if (!Overlaps(candidate, placed, out hit))
							{
								rect = candidate;
								found = true;
							}
							else
							{
								next = Math.Min(next, hit.Left - 10 - w);
							}
						}

						// Both sides taken here: step left of whatever is in the way, on this line.
						if (next >= x || next - 3 < panelLeft)
							break;

						x = next;
					}

					bool recent = change != null && change.Recent;

					if (back != null)
					{
						float was = back.Opacity;
						back.Opacity = recent ? 0.9f : 0.72f;
						RenderTarget.FillRectangle(rect, back);
						back.Opacity = was;
					}

					// A level that appeared or moved within Mark new and moved levels is boxed.
					if (recent)
						RenderTarget.DrawRectangle(rect, brush, 1.2f);

					RenderTarget.DrawTextLayout(new SharpDX.Vector2(rect.Left + 3, rect.Top), layout, brush);
					placed.Add(rect);
				}
			}
		}

		private static bool Overlaps(SharpDX.RectangleF r, List<SharpDX.RectangleF> placed, out SharpDX.RectangleF hit)
		{
			foreach (SharpDX.RectangleF q in placed)
			{
				if (r.Left < q.Right && q.Left < r.Right && r.Top < q.Bottom && q.Top < r.Bottom)
				{
					hit = q;
					return true;
				}
			}

			hit = new SharpDX.RectangleF();
			return false;
		}

		/// <summary>A level's chart label, e.g. <c>Put Wall 7524 [77]</c> or <c>Call Wall 7624</c>.</summary>
		/// <remarks>
		/// The whole-chain flip and the cumulative walls are named, not scored against the
		/// structural regions: their strength is 0 by construction. Printed as "[0]" next to a
		/// wall it read as "this level is worthless", which is not what it means.
		/// </remarks>
		/// <remarks>
		/// With change tracking (2026-11-17): <c>NEW Call Wall 7568 [64] · 18:07</c> while the level is
		/// recent, <c>MOVED Put Wall 7318 [83] · 13:05 (was 7310)</c> after a move to another strike,
		/// and <c>Put Wall 7318 [83] · 13:05</c> afterwards. <c>before</c> = already there when the log begins.
		/// </remarks>
		/// <remarks>
		/// With test marking (2026-12-10): <c>Put Wall 7208 [64] · back above 10:42</c> after price went
		/// through the level and a 1-minute bar closed back on its side, <c>· through 10:40</c> while it is
		/// through (shallower than Switch side after, or the side switches at the next refresh).
		/// </remarks>
		private string LevelLabel(DisplayLevel level, double tickSize, LevelChange change, DateTime nowUtc, TimeZoneInfo zone,
			List<LevelTestBar> testBars)
		{
			string text = level.ChartLabel(ShowConfidenceInLabel, tickSize);

			if (level.LevelStrengthScore < 0.5)
				text = text.Replace(" [0]", "");

			if (change != null)
			{
				if (change.Recent)
					text = (change.Moved ? "MOVED " : "NEW ") + text;

				// A level already there when tracking began gets no time: when it appeared is unknown,
				// and the status line says once when tracking began.
				if (ShowLevelSince && !change.Before)
					text += " · " + ClockText(change.SinceUtc, nowUtc, zone, false);

				if (change.Recent && change.Moved && !double.IsNaN(change.FromEs))
					text += " (was " + PriceText(change.FromEs, level.BasisUncertaintyPoints, tickSize) + ")";
			}

			if (testBars != null && testBars.Count > 0)
			{
				int side = level.Side != 0 ? level.Side : level.DistanceFromSpotEs < 0 ? -1 : 1;
				LevelTestResult test = LevelTest.Find(testBars, level.DisplayedPriceEs, side, TestThroughPoints);

				if (test.State == LevelTestState.Through)
					text += " · through " + ClockText(test.AtUtc, nowUtc, zone, false);
				else if (test.State == LevelTestState.Back)
					text += " · back " + (side < 0 ? "above " : "below ") + ClockText(test.AtUtc, nowUtc, zone, false);
			}

			return text;
		}

		/// <summary>
		/// The closed 1-minute bars of the last <see cref="MarkTestsMinutes"/> up to now (the replay time in
		/// replay), oldest first, for <see cref="LevelTest"/>. Null when marking is off or there are none.
		/// </summary>
		/// <remarks>The 1-minute series the basis already reads, so the marks do not depend on the chart's bar type.</remarks>
		private List<LevelTestBar> RecentTestBars(DateTime nowUtc)
		{
			if (MarkTestsMinutes <= 0)
				return null;

			try
			{
				NinjaTrader.Data.Bars src = (BarsArray != null && BarsArray.Length > 1 && BarsArray[1] != null)
					? BarsArray[1] : null;

				if (src == null || src.Count < 2)
					return null;

				TimeZoneInfo zone = BarZone();
				DateTime fromUtc = nowUtc.AddMinutes(-MarkTestsMinutes);
				List<LevelTestBar> bars = new List<LevelTestBar>();

				// Count - 1 is the bar still forming.
				for (int i = src.Count - 2; i >= 0; i--)
				{
					DateTime closeUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(src.GetTime(i), DateTimeKind.Unspecified), zone);

					if (closeUtc <= fromUtc)
						break;

					if (closeUtc > nowUtc)
						continue;

					bars.Add(new LevelTestBar(closeUtc, src.GetHigh(i), src.GetLow(i), src.GetClose(i)));
				}

				bars.Reverse();
				return bars.Count > 0 ? bars : null;
			}
			catch (Exception)
			{
				return null;   // an enhancement: the labels are drawn without it
			}
		}

		/// <summary>An ES price as the labels print it: whole points unless the basis supports ticks.</summary>
		private static string PriceText(double es, double uncertainty, double tickSize)
		{
			double rounded = DisplayLevel.RoundToTick(es, tickSize);

			return rounded.ToString(uncertainty > tickSize ? "F0" : "F2", CultureInfo.InvariantCulture);
		}

		/// <summary>A current level's colour: by its side of price at this refresh (the side its label
		/// was given by). Since 2026-12-10 that is Core's <see cref="DisplayLevel.Side"/>, which a poke
		/// shallower than Switch side after does not change; levels rebuilt from the log have none.</summary>
		private Brush BrushFor(DisplayLevel level)
		{
			return BrushFor(level.Kind, level.Side != 0 ? level.Side : level.DistanceFromSpotEs < 0 ? -1 : 1);
		}

		/// <summary>
		/// A level's colour by the side of price it is on: below = support (look for longs), above =
		/// resistance (look for shorts). The flip and a region holding it are neither and keep their own.
		/// </summary>
		/// <remarks>
		/// Until 2026-12-08 the colour followed the options at the level (put-heavy green, call-heavy red),
		/// so a put-heavy level above price (Put Cluster) was drawn green above the market and a call-heavy
		/// one below it (Call Cluster) red. Now green = support and red = resistance, by
		/// side of price for every level, Put Cluster, Call Cluster and Mixed Gamma included: a put-heavy
		/// level above price is coloured resistance as a chart reading (old support, now overhead), not
		/// because the gamma model predicts one there. side: -1 below, +1 above, 0 unknown.
		/// </remarks>
		private Brush BrushFor(DisplayLevelKind kind, int side)
		{
			if (kind == DisplayLevelKind.GammaFlip || kind == DisplayLevelKind.GammaTransition)
				return FlipBrush;

			if (side < 0)
				return SupportBrush;

			if (side > 0)
				return ResistanceBrush;

			return NeutralBrush;
		}

		/// <summary>The side of price a label implies, for a logged row with no usable price: a scored level's
		/// name says which side it was on; a named wall's and Mixed Gamma's do not (0).</summary>
		private static int SideFromKind(DisplayLevelKind kind)
		{
			switch (kind)
			{
				case DisplayLevelKind.StructuralGammaSupport:
				case DisplayLevelKind.CallDominantCluster:
					return -1;

				case DisplayLevelKind.StructuralGammaResistance:
				case DisplayLevelKind.PutDominantCluster:
					return 1;

				default:
					return 0;
			}
		}

		/// <summary>
		/// One line, bottom left: when the levels were last updated and what they rest on.
		/// </summary>
		/// <remarks>
		/// Turns the warning colour when the levels on the chart are no longer being updated (two
		/// refreshes missed, or the last refresh failed) or when refreshes succeed but the Cboe
		/// quote inside them has stopped advancing. Until 2026-11-16 a failed refresh replaced
		/// this line with the error and said nothing about how old the levels still drawn were.
		/// </remarks>
		private void RenderStatus()
		{
			if (statusFormat == null)
				return;

			bool warning;
			string line = replayMode
				? ReplayStatusText(ShowStatus, out warning)
				: StatusText(DateTime.UtcNow, ShowStatus, out warning);

			if (string.IsNullOrEmpty(line))
				return;

			SharpDX.Direct2D1.Brush brush = GetDxBrush(warning ? WarningBrush : StatusBrush);

			if (brush == null)
				return;

			// Bottom left of the price panel. The top left belongs to NinjaTrader's own row of
			// indicator names, which is as tall as the chart has indicators: drawn there, this line
			// was printed straight through that row and neither could be read (2026-11-16).
			float rowHeight = LabelFontSize + 4;
			float y = ChartPanel.Y + ChartPanel.H - rowHeight - 6;

			DrawLabel(line, ChartPanel.X + 8, y, brush, false);

			// A weak basis is a real caveat and belongs on the chart, not only in diagnostics.
			if (ShowStatus && EnableGammaLevels && display != null && display.Basis != null
				&& display.Basis.ConfidenceScore < 50 && display.Basis.Mode != GammaCore.BasisMode.None)
			{
				SharpDX.Direct2D1.Brush warn = GetDxBrush(WarningBrush);

				if (warn != null)
					DrawLabel("Basis confidence low - level placement is approximate",
						ChartPanel.X + 8, y - rowHeight, warn, false);
			}
		}

		/// <summary>
		/// The status line. <paramref name="full"/> adds the SPX quote and the basis; without it
		/// only the update time is given (Show last update time with the status line off).
		/// </summary>
		/// <remarks>
		/// Three different times are involved and the line keeps them apart:
		/// <b>updated</b> is when this chart last rebuilt its levels; the time after <b>SPX</b>
		/// is when the index quote inside Cboe's file was struck, which on the delayed feed is
		/// about 15 minutes earlier; and a carried basis shows when it was last measured.
		/// Times are in the chart's time zone (Tools > Options > General), like the time axis.
		/// </remarks>
		private string StatusText(DateTime nowUtc, bool full, out bool warning)
		{
			warning = false;

			if (!EnableGammaLevels)
				return full ? "Gamma levels: off" : null;

			string error = lastError;

			if (display == null)
			{
				if (error != null)
				{
					warning = true;
					return "Gamma levels: no data yet - " + Shorten(error, 90);
				}

				return isFetching ? "Gamma levels: loading the option chain..." : "Gamma levels: waiting for data";
			}

			TimeZoneInfo zone = BarZone();
			int refresh = Math.Max(1, RefreshMinutes);
			double age = Math.Max(0, (nowUtc - display.BuiltUtc).TotalMinutes);

			// Two refreshes missed: what is drawn is no longer being kept up to date.
			bool stale = age > 2 * refresh + 1;

			StringBuilder sb = new StringBuilder(192);

			sb.Append(stale ? "Gamma levels NOT UPDATING - last update " : "Gamma levels updated ");
			sb.Append(ClockText(display.BuiltUtc, nowUtc, zone, true));

			if (age >= 1)
				sb.Append(" (").Append(AgeText(age)).Append(" ago)");

			if (manualRefreshPending)
				sb.Append(" - updating now...");

			// When the levels themselves last changed, which a refresh need not do (2026-11-17).
			string changed = null;

			try { changed = LastChangeText(nowUtc, zone); }
			catch (Exception) { changed = null; }

			if (!string.IsNullOrEmpty(changed))
				sb.Append("  |  ").Append(changed);

			DateTime dataUtc = DateTime.MinValue;

			if (analysis != null && analysis.Snapshot != null)
				dataUtc = analysis.Snapshot.UnderlyingQuoteTimeUtc != DateTime.MinValue
					? analysis.Snapshot.UnderlyingQuoteTimeUtc
					: analysis.Snapshot.FeedTimeUtc;

			if (full)
			{
				sb.Append("  |  SPX ").Append(display.UnderlyingSpx.ToString("F2", CultureInfo.InvariantCulture));

				if (dataUtc != DateTime.MinValue)
					sb.Append(" at ").Append(ClockText(dataUtc, nowUtc, zone, false));

				// Overnight (2026-12-15): the chain was analysed at futures minus basis, not at that quote.
				if (display.IsRecentered)
					sb.Append(", levels centred on ")
						.Append(display.CenteredSpx.ToString("F2", CultureInfo.InvariantCulture))
						.Append(" (futures - basis)");
			}
			else if (dataUtc != DateTime.MinValue)
			{
				sb.Append("  |  data ").Append(ClockText(dataUtc, nowUtc, zone, false));

				if (display.IsRecentered)
					sb.Append(", centred on futures");
			}

			// The feed runs about 15 minutes behind. Well into the cash session, a quote much older
			// than that means Cboe's file has stopped moving although the refreshes still succeed.
			// Not before 10:00 ET: until the delayed feed reaches the open it still carries
			// yesterday's close, which the day name in the time already says.
			DateTime nowEt = CashSessionCalendar.ToEastern(nowUtc);
			bool dataOld = dataUtc != DateTime.MinValue
				&& CashSessionCalendar.IsOpen(nowEt)
				&& nowEt.TimeOfDay >= new TimeSpan(10, 0, 0)
				&& (nowUtc - dataUtc).TotalMinutes > 20 + 2 * refresh;

			if (dataOld)
				sb.Append(" (feed not advancing)");

			// Which feed (2026-12-09). A fallback to Cboe is a warning: usually the weekly
			// Schwab login has lapsed, and only the user can redo it.
			string feed = lastFeedText;
			bool fellBack = feed != null && feed.IndexOf("Schwab:", StringComparison.Ordinal) >= 0;

			if (full && feed != null)
				sb.Append(" from ").Append(feed);
			else if (fellBack)
				sb.Append("  |  ").Append(feed);

			// The feed sent no open interest (2026-12-21): say how old the figures behind these levels are.
			long oiTicks = Interlocked.Read(ref lastOpenInterestFromTicks);

			if (oiTicks > 0)
				sb.Append("  |  open interest from ")
					.Append(ClockText(new DateTime(oiTicks, DateTimeKind.Utc), nowUtc, zone, false));

			if (full && display.Basis != null)
				sb.Append("  |  ").Append(BasisText(display.Basis, nowUtc, zone));

			if (error != null)
				sb.Append("  |  last refresh failed: ").Append(Shorten(error, 70));

			warning = stale || dataOld || error != null || fellBack || oiTicks > 0;

			return sb.ToString();
		}

		/// <summary>The basis in a few plain words: how many points, and where the figure came from.</summary>
		private static string BasisText(BasisContext basis, DateTime nowUtc, TimeZoneInfo zone)
		{
			string points = basis.BasisPoints.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
			string text;

			switch (basis.Mode)
			{
				case GammaCore.BasisMode.None:
					return "SPX prices, no basis";

				case GammaCore.BasisMode.Unavailable:
					return "no basis available - SPX prices";

				case GammaCore.BasisMode.MeasuredLive:
					text = "basis " + points + " measured";
					break;

				case GammaCore.BasisMode.Anchored:
					text = "basis " + points + " carried from " + ClockText(basis.BasisTimestampUtc, nowUtc, zone, false);
					break;

				case GammaCore.BasisMode.TheoreticalFallback:
					text = "basis " + points + " estimated, not measured";
					break;

				case GammaCore.BasisMode.Manual:
					text = "basis " + points + " manual";
					break;

				default:
					text = "basis " + points;
					break;
			}

			if (basis.UncertaintyPoints > 0)
				text += " +/-" + basis.UncertaintyPoints.ToString("F1", CultureInfo.InvariantCulture);

			return text;
		}

		/// <summary>
		/// A UTC instant as a clock time in the chart's zone: <c>10:05</c> today, <c>Fri 16:15</c>
		/// on another day, with the zone's short name when asked for and known.
		/// </summary>
		private static string ClockText(DateTime utc, DateTime nowUtc, TimeZoneInfo zone, bool withZone)
		{
			if (utc == DateTime.MinValue)
				return "?";

			DateTime local;
			DateTime today;

			try
			{
				local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
				today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone);
			}
			catch (Exception)
			{
				return utc.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";
			}

			string text = local.ToString(local.Date == today.Date ? "HH:mm" : "ddd HH:mm", CultureInfo.InvariantCulture);

			if (withZone)
			{
				string tag = ZoneTag(zone);

				if (tag.Length > 0)
					text += " " + tag;
			}

			return text;
		}

		private static string ZoneTag(TimeZoneInfo zone)
		{
			if (zone == null)
				return "";

			switch (zone.Id)
			{
				case "Eastern Standard Time": return "ET";
				case "Central Standard Time": return "CT";
				case "Mountain Standard Time": return "MT";
				case "Pacific Standard Time": return "PT";
				case "UTC": return "UTC";
				default: return "";
			}
		}

		private static string AgeText(double minutes)
		{
			int whole = (int)Math.Floor(minutes);

			if (whole < 60)
				return whole.ToString(CultureInfo.InvariantCulture) + " min";

			return (whole / 60).ToString(CultureInfo.InvariantCulture) + " h "
				+ (whole % 60).ToString("00", CultureInfo.InvariantCulture) + " min";
		}

		private static string Shorten(string text, int max)
		{
			if (string.IsNullOrEmpty(text))
				return "";

			text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();

			return text.Length <= max ? text : text.Substring(0, max - 3) + "...";
		}

		/// <summary>The full audit panel. Everything needed to validate a level's placement.</summary>
		private void RenderDiagnostics()
		{
			SharpDX.Direct2D1.Brush brush = GetDxBrush(StatusBrush);

			if (brush == null || display == null)
				return;

			StringBuilder sb = new StringBuilder(2048);

			sb.AppendLine("=== GAMMA LEVELS DIAGNOSTICS ===");
			sb.AppendLine(display.DealerAssumption);
			sb.AppendLine();
			sb.AppendLine("BASIS: " + display.Basis.Describe());
			sb.AppendLine("  uncertainty " + display.Basis.Uncertainty);

			foreach (string w in display.Basis.Warnings)
				sb.AppendLine("  ! " + w);

			sb.AppendLine();
			sb.AppendLine("SOURCE: " + (display.FreshnessNote ?? "n/a"));
			sb.AppendLine("  upstream latency: " + display.SourceLatency
				+ (display.SourceLatency == SourceLatencyStatus.Unknown
					? " (true staleness is at least the age shown)" : ""));
			sb.AppendLine();
			sb.AppendLine("LEVELS DRAWN (" + display.Levels.Count + "):");

			foreach (DisplayLevel level in display.Levels)
				sb.Append(level.DescribeDiagnostic());

			if (display.Rejections.Count > 0)
			{
				sb.AppendLine();
				sb.AppendLine("NOT DRAWN:");

				int shown = 0;

				foreach (string r in display.Rejections)
				{
					sb.AppendLine("  " + r);

					if (++shown >= 12)
					{
						sb.AppendLine("  ... and " + (display.Rejections.Count - shown) + " more");
						break;
					}
				}
			}

			float y = ChartPanel.Y + 6 + (LabelFontSize + 4) * 3;

			foreach (string line in sb.ToString().Split('\n'))
			{
				DrawLabel(line.TrimEnd('\r'), ChartPanel.X + 8, y, brush, false);
				y += LabelFontSize + 2;

				// Stops above the status line and its warning row at the bottom left.
				if (y > ChartPanel.Y + ChartPanel.H - 12 - 3 * (LabelFontSize + 4))
					break;
			}
		}

		private void DrawLabel(string text, float x, float y, SharpDX.Direct2D1.Brush brush, bool rightAligned)
		{
			if (string.IsNullOrEmpty(text) || statusFormat == null || labelFormat == null)
				return;

			SharpDX.DirectWrite.TextFormat format = rightAligned ? labelFormat : statusFormat;

			using (SharpDX.DirectWrite.TextLayout layout = new SharpDX.DirectWrite.TextLayout(
				Core.Globals.DirectWriteFactory, text, format, ChartPanel.W, format.FontSize * 1.6f))
			{
				float drawX = rightAligned ? x - layout.Metrics.Width : x;
				RenderTarget.DrawTextLayout(new SharpDX.Vector2(drawX, y), layout, brush);
			}
		}

		private SharpDX.Direct2D1.Brush GetDxBrush(Brush wpfBrush)
		{
			if (wpfBrush == null || RenderTarget == null)
				return null;

			SharpDX.Direct2D1.Brush existing;

			if (dxBrushes.TryGetValue(wpfBrush, out existing) && existing != null && !existing.IsDisposed)
				return existing;

			try
			{
				SharpDX.Direct2D1.Brush created = wpfBrush.ToDxBrush(RenderTarget);
				dxBrushes[wpfBrush] = created;
				return created;
			}
			catch (Exception)
			{
				return null;
			}
		}

		#endregion

		#region Earlier levels (added 2026-11-01)

		// Shows where each level was earlier, like LiquidityLensLive's gamma indicator: every level
		// is a step from the refresh it reached a price until it moved, vanished or the log stopped.
		// The source is this indicator's own level history log (Log level history), so the steps
		// are exactly what was drawn at the time. Nothing here computes gamma.

		/// <summary>One level at one price from StartUtc to EndUtc.</summary>
		private sealed class EarlierStep
		{
			public DateTime StartUtc;
			public DateTime EndUtc;
			public double PriceEs;
			public double PrevPriceEs = double.NaN;   // the price of the step before it (a move), else NaN
			public double SourceSpx;
			public double Strength;
			public string Label;
			public DisplayLevelKind Kind;
			public bool Measured;      // basis measured live (solid), else dashed like the current levels
			public int Side;           // side of price at its latest refresh: -1 below, +1 above, 0 unknown
			public bool First;         // the level's first step (it appeared here, rather than moved)
			public bool Open;          // still on the newest snapshot of the log
			public EarlierRun Run;     // the whole level this step belongs to
			public EarlierZone Zone;   // the zone this step was folded into
		}

		/// <summary>Consecutive steps of one level folded into a box: the price range the level
		/// wandered through, from its first step's start to its last step's end.</summary>
		private sealed class EarlierZone
		{
			public DateTime StartUtc;
			public DateTime EndUtc;
			public double LowEs;
			public double HighEs;
			public double AveragePriceEs;   // time-weighted over its steps
			public DisplayLevelKind Kind;
			public int Side;                // side of price of its latest step (colour)
			public bool Measured;           // measured live for most of its time
			public bool Open;               // holds the level's open step (a current level)
			public EarlierRun Run;
		}

		/// <summary>One level from the refresh it appeared until it vanished: its steps joined.</summary>
		private sealed class EarlierRun
		{
			public DateTime StartUtc;
			public DateTime EndUtc;
			public double FirstPriceEs;
			public double AveragePriceEs;   // time-weighted over its steps
			public double Strength;         // when it appeared
			public string Label;
			public DisplayLevelKind Kind;
			public int FirstSide;           // side of price of its first step (its label's colour: the label sits there)
			public int Side;                // side of price of its latest step (its average line's colour)
			public bool Measured;           // measured live for most of its time
			public bool Open;               // still on the newest snapshot (a current level)
			public EarlierZone FirstZone;
		}

		private sealed class EarlierLevels
		{
			public readonly List<EarlierStep> Steps = new List<EarlierStep>();
			public readonly List<EarlierRun> Runs = new List<EarlierRun>();
			public readonly List<EarlierZone> Zones = new List<EarlierZone>();
			public DateTime NewestUtc = DateTime.MinValue;   // the newest refresh in the log
			public string Key;         // the log file stamp and settings it was built from
		}

		private sealed class HistoryRow
		{
			public DateTime Utc;
			public double SourceSpx;
			public double PriceEs;
			public double Strength;
			public string Label;
			public bool Measured;
			public int Side;           // the level's side of the chart price logged with it: -1 below, +1 above
		}

		private TimeZoneInfo renderZone;   // the bar time zone, set each frame

		/// <summary>The built steps. Starts a rebuild (checked every 5 s) when the log or a setting changed.</summary>
		private EarlierLevels CurrentEarlier()
		{
			DateTime wall = DateTime.UtcNow;

			if (wall - earlierCheckedUtc < TimeSpan.FromSeconds(5) || earlierLoading != 0)
				return earlier;

			earlierCheckedUtc = wall;

			// Market Replay: the log as it stood at the replay time, from memory (2026-12-04).
			ReplayFrame frame = replayMode ? replayFrame : null;

			if (replayMode && (frame == null || frame.Log == null))
			{
				earlier = null;
				return null;
			}

			DateTime now = frame != null ? frame.AsOfUtc : wall;
			string path;
			string key;

			try
			{
				path = GetHistoryLogger().PathFor(DataSymbol);

				string settings = string.Join("|", new string[]
				{
					EarlierLevelsDays.ToString(CultureInfo.InvariantCulture), SameLevelWithinSpx.ToString("R", CultureInfo.InvariantCulture),
					EarlierGapMinutes.ToString(CultureInfo.InvariantCulture), EarlierMovePoints.ToString("R", CultureInfo.InvariantCulture), RefreshMinutes.ToString(CultureInfo.InvariantCulture),
					EarlierZoneMaxPoints.ToString("R", CultureInfo.InvariantCulture)
				});

				if (frame != null)
				{
					key = "replay|" + frame.Log.Key + "|" + frame.RefreshUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + settings;
				}
				else
				{
					System.IO.FileInfo info = new System.IO.FileInfo(path);

					if (!info.Exists)
					{
						earlier = null;
						return null;
					}

					key = string.Join("|", new string[]
					{
						path, info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), info.Length.ToString(CultureInfo.InvariantCulture),
						settings, now.ToString("yyyyMMddHH", CultureInfo.InvariantCulture)
					});
				}
			}
			catch (Exception)
			{
				return earlier;
			}

			EarlierLevels have = earlier;

			if (have != null && have.Key == key)
				return have;

			earlierLoading = 1;
			DateTime fromUtc = now.AddDays(-Math.Max(1, EarlierLevelsDays));
			double within = Math.Max(0.01, SameLevelWithinSpx);
			double moveAtLeast = Math.Max(TickSizeOrDefault() / 2, EarlierMovePoints);
			TimeSpan gap = TimeSpan.FromMinutes(Math.Max(1, EarlierGapMinutes));
			TimeSpan refresh = TimeSpan.FromMinutes(Math.Max(1, RefreshMinutes));
			double zoneMaxHeight = Math.Max(moveAtLeast, EarlierZoneMaxPoints);

			Task.Run(delegate
			{
				try
				{
					string text = frame != null ? frame.Log.HistoryText(fromUtc, now) : ReadShared(path);
					EarlierLevels built = BuildEarlier(text, fromUtc, within, moveAtLeast, gap, refresh, zoneMaxHeight);
					built.Key = key;
					earlier = built;
				}
				catch (Exception)
				{
					// History is an enhancement; a bad read keeps what was there.
				}
				finally
				{
					earlierLoading = 0;
				}

				RequestRepaint();
			});

			return have;
		}

		/// <summary>The whole log, read quickly while the logger may still append.</summary>
		/// <remarks>No FileShare.Delete: the logger's rotation then waits for its next append instead of
		/// deleting the file under an open reader (it would fail to move the trimmed copy back in).</remarks>
		private static string ReadShared(string path)
		{
			using (System.IO.FileStream fs = new System.IO.FileStream(path, System.IO.FileMode.Open,
				System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
			using (System.IO.StreamReader reader = new System.IO.StreamReader(fs, Encoding.UTF8))
				return reader.ReadToEnd();
		}

		/// <summary>Turns the log into steps. Static and UI-free so it can run on any thread.</summary>
		private static EarlierLevels BuildEarlier(string text, DateTime fromUtc, double within, double moveAtLeast, TimeSpan maxGap, TimeSpan refresh, double zoneMaxHeight)
		{
			SortedDictionary<DateTime, List<HistoryRow>> snapshots = new SortedDictionary<DateTime, List<HistoryRow>>();

			foreach (string raw in text.Split('\n'))
			{
				HistoryRow row = ParseHistoryRow(raw.TrimEnd('\r'));

				if (row == null || row.Utc < fromUtc)
					continue;

				List<HistoryRow> rows;

				if (!snapshots.TryGetValue(row.Utc, out rows))
				{
					rows = new List<HistoryRow>();
					snapshots.Add(row.Utc, rows);
				}

				// Two charts logging the same refresh in the same second write the same rows twice.
				bool copy = false;

				foreach (HistoryRow r in rows)
				{
					if (r.Label == row.Label && Math.Abs(r.SourceSpx - row.SourceSpx) < 0.01)
					{
						copy = true;
						break;
					}
				}

				if (!copy)
					rows.Add(row);
			}

			EarlierLevels result = new EarlierLevels();
			List<EarlierStep> open = new List<EarlierStep>();
			DateTime prev = DateTime.MinValue;

			// Each GammaLevels chart logs the same refresh; a snapshot within half a refresh of the
			// one kept before it is another chart's copy.
			TimeSpan sameRefresh = TimeSpan.FromTicks(refresh.Ticks / 2);

			foreach (KeyValuePair<DateTime, List<HistoryRow>> snapshot in snapshots)
			{
				DateTime t = snapshot.Key;

				if (prev != DateTime.MinValue && t - prev < sameRefresh)
					continue;

				if (prev != DateTime.MinValue && t - prev > maxGap)
				{
					// The log stopped (NinjaTrader closed): the levels end one refresh after the last record.
					foreach (EarlierStep s in open)
					{
						s.EndUtc = prev + refresh;
						result.Steps.Add(s);
					}

					open.Clear();
				}

				List<EarlierStep> next = new List<EarlierStep>();
				bool[] used = new bool[open.Count];

				foreach (HistoryRow row in snapshot.Value)
				{
					int best = -1;
					double bestDistance = within;

					for (int i = 0; i < open.Count; i++)
					{
						// By family, not label: a label follows the side of price (Put Wall 7400 becomes
						// Put Cluster when price drops through it), which split one zone in two (2026-12-08).
						if (used[i] || LabelFamily(open[i].Label) != LabelFamily(row.Label))
							continue;

						double d = Math.Abs(open[i].SourceSpx - row.SourceSpx);

						if (d <= bestDistance)
						{
							best = i;
							bestDistance = d;
						}
					}

					bool first = true;
					double prevPrice = double.NaN;
					EarlierRun run = null;

					if (best >= 0)
					{
						used[best] = true;
						EarlierStep o = open[best];

						if (Math.Abs(o.PriceEs - row.PriceEs) < moveAtLeast && o.Label == row.Label)
						{
							o.SourceSpx = row.SourceSpx;   // follows a level whose SPX price drifts slowly
							o.Side = row.Side;             // price may have crossed it (a named wall keeps its name)
							next.Add(o);
							continue;
						}

						o.EndUtc = t;                      // moved or renamed: a new step of the same level
						result.Steps.Add(o);
						first = false;
						prevPrice = o.PriceEs;
						run = o.Run;
					}

					next.Add(new EarlierStep
					{
						StartUtc = t,
						EndUtc = t,
						PriceEs = row.PriceEs,
						PrevPriceEs = prevPrice,
						SourceSpx = row.SourceSpx,
						Strength = row.Strength,
						Label = row.Label,
						Kind = KindFromLabel(row.Label),
						Measured = row.Measured,
						Side = row.Side,
						First = first,
						Run = run ?? new EarlierRun()
					});
				}

				for (int i = 0; i < open.Count; i++)
				{
					if (!used[i])
					{
						open[i].EndUtc = t;                // gone from this refresh
						result.Steps.Add(open[i]);
					}
				}

				open = next;
				prev = t;
			}

			foreach (EarlierStep s in open)
			{
				s.EndUtc = prev;
				s.Open = true;
				result.Steps.Add(s);
			}

			result.NewestUtc = prev;

			// Each run's span, price and strength from its steps (time-weighted; a step of no length
			// counts as one minute so a level seen once still has a price).
			Dictionary<EarlierRun, double[]> sums = new Dictionary<EarlierRun, double[]>();

			foreach (EarlierStep s in result.Steps)
			{
				EarlierRun r = s.Run;
				double w = Math.Max(1.0, (s.EndUtc - s.StartUtc).TotalMinutes);
				double[] sum;

				if (!sums.TryGetValue(r, out sum))
				{
					sum = new double[3];   // weight, weight x price, measured weight
					sums.Add(r, sum);
					r.StartUtc = s.StartUtc;
					r.EndUtc = s.EndUtc;
					r.Label = s.Label;
					r.Kind = s.Kind;
					result.Runs.Add(r);
				}

				if (s.First)
				{
					r.FirstPriceEs = s.PriceEs;
					r.Strength = s.Strength;
				}

				if (s.StartUtc < r.StartUtc) r.StartUtc = s.StartUtc;
				if (s.EndUtc > r.EndUtc) r.EndUtc = s.EndUtc;
				if (s.Open) r.Open = true;

				sum[0] += w;
				sum[1] += w * s.PriceEs;
				if (s.Measured) sum[2] += w;
			}

			foreach (KeyValuePair<EarlierRun, double[]> kv in sums)
			{
				kv.Key.AveragePriceEs = kv.Value[1] / kv.Value[0];
				kv.Key.Measured = kv.Value[2] * 2 >= kv.Value[0];
			}

			BuildZones(result, zoneMaxHeight);
			return result;
		}

		/// <summary>Folds each level's steps, in time order, into zones. A zone grows while the level's
		/// price range stays within maxHeight; a bigger move starts the next zone.</summary>
		private static void BuildZones(EarlierLevels result, double maxHeight)
		{
			Dictionary<EarlierRun, List<EarlierStep>> byRun = new Dictionary<EarlierRun, List<EarlierStep>>();

			foreach (EarlierStep s in result.Steps)
			{
				List<EarlierStep> list;

				if (!byRun.TryGetValue(s.Run, out list))
				{
					list = new List<EarlierStep>();
					byRun.Add(s.Run, list);
				}

				list.Add(s);
			}

			foreach (EarlierRun run in result.Runs)
			{
				List<EarlierStep> steps;

				if (!byRun.TryGetValue(run, out steps))
					continue;

				steps.Sort(delegate(EarlierStep a, EarlierStep b) { return a.StartUtc.CompareTo(b.StartUtc); });

				EarlierZone zone = null;
				double weight = 0, weighted = 0, measured = 0;

				foreach (EarlierStep s in steps)
				{
					if (zone != null && Math.Max(zone.HighEs, s.PriceEs) - Math.Min(zone.LowEs, s.PriceEs) > maxHeight)
					{
						CloseZone(zone, weight, weighted, measured);
						zone = null;
					}

					if (zone == null)
					{
						zone = new EarlierZone
						{
							StartUtc = s.StartUtc,
							EndUtc = s.EndUtc,
							LowEs = s.PriceEs,
							HighEs = s.PriceEs,
							Kind = s.Kind,
							Run = run
						};
						weight = weighted = measured = 0;
						result.Zones.Add(zone);

						if (run.FirstZone == null)
							run.FirstZone = zone;
					}

					double w = Math.Max(1.0, (s.EndUtc - s.StartUtc).TotalMinutes);
					zone.LowEs = Math.Min(zone.LowEs, s.PriceEs);
					zone.HighEs = Math.Max(zone.HighEs, s.PriceEs);
					zone.Side = s.Side;                // steps in time order: ends as the latest step's side
					if (s.EndUtc > zone.EndUtc) zone.EndUtc = s.EndUtc;
					if (s.Open) zone.Open = true;
					weight += w;
					weighted += w * s.PriceEs;
					if (s.Measured) measured += w;
					s.Zone = zone;
				}

				if (zone != null)
					CloseZone(zone, weight, weighted, measured);

				if (steps.Count > 0)
				{
					run.FirstSide = steps[0].Side;
					run.Side = steps[steps.Count - 1].Side;
				}
			}
		}

		private static void CloseZone(EarlierZone zone, double weight, double weighted, double measured)
		{
			zone.AveragePriceEs = weight > 0 ? weighted / weight : 0.5 * (zone.LowEs + zone.HighEs);
			zone.Measured = measured * 2 >= weight;
		}

		/// <summary>One line of the history log (HistoryRecord.ToLine), or null for a header or a bad line.</summary>
		private static HistoryRow ParseHistoryRow(string line)
		{
			if (string.IsNullOrEmpty(line) || line.Length < 16 || !char.IsDigit(line[0]))
				return null;

			string[] f = line.Split('\t');

			if (f.Length < 11)
				return null;

			DateTime utc;
			double spx, es, strength;
			int mode;

			if (!DateTime.TryParseExact(f[0], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
					DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc)
				|| !double.TryParse(f[7], NumberStyles.Float, CultureInfo.InvariantCulture, out spx)
				|| !double.TryParse(f[8], NumberStyles.Float, CultureInfo.InvariantCulture, out es)
				|| es <= 0 || double.IsNaN(es))
				return null;

			if (!double.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out strength))
				strength = 0;

			if (!int.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out mode))
				mode = -1;

			GammaCore.BasisMode basis = (GammaCore.BasisMode)mode;

			// esPrice is the chart price the refresh classified its levels against (DisplaySnapshot.ReferenceEs),
			// so this is the side the label was given by; it also places a named wall, whose name has no side.
			double reference;
			int side = double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out reference) && reference > 0
				? (es < reference ? -1 : 1)
				: SideFromKind(KindFromLabel(f[9]));

			return new HistoryRow
			{
				Utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc),
				SourceSpx = spx,
				PriceEs = es,
				Strength = strength,
				Label = f[9],
				Measured = basis == GammaCore.BasisMode.MeasuredLive || basis == GammaCore.BasisMode.Manual || basis == GammaCore.BasisMode.None,
				Side = side
			};
		}

		/// <summary>The kind behind a logged label (the labels GammaCore.Display gives each kind).</summary>
		/// <summary>Labels one level can carry as price moves around it (Core's Classify): 1 put side,
		/// 2 call side, 3 flip, 0 mixed.</summary>
		private static int LabelFamily(string label)
		{
			switch (label)
			{
				case "Put Wall":
				case "Gamma Support":
				case "Put Cluster":
					return 1;
				case "Call Wall":
				case "Gamma Resistance":
				case "Call Cluster":
					return 2;
				case "Gamma Flip":
				case "Gamma Transition":
					return 3;
				default:
					return 0;
			}
		}

		private static DisplayLevelKind KindFromLabel(string label)
		{
			switch (label)
			{
				case "Gamma Support": return DisplayLevelKind.StructuralGammaSupport;
				case "Gamma Resistance": return DisplayLevelKind.StructuralGammaResistance;
				case "Gamma Flip": return DisplayLevelKind.GammaFlip;
				case "Put Wall": return DisplayLevelKind.PutWall;
				case "Call Wall": return DisplayLevelKind.CallWall;
				case "Gamma Transition": return DisplayLevelKind.GammaTransition;
				case "Put Cluster": return DisplayLevelKind.PutDominantCluster;
				case "Call Cluster": return DisplayLevelKind.CallDominantCluster;
				default: return DisplayLevelKind.MixedGammaRegion;
			}
		}

		/// <summary>The still-open step a current level continues, or null.</summary>
		private EarlierStep MatchOpenStep(EarlierLevels past, DisplayLevel level, List<EarlierStep> taken)
		{
			EarlierStep best = null;
			double bestDistance = Math.Max(0.01, SameLevelWithinSpx);
			double tick = Math.Max(TickSizeOrDefault(), EarlierMovePoints);

			foreach (EarlierStep s in past.Steps)
			{
				if (!s.Open || s.Label != level.Label || taken.Contains(s)
					|| Math.Abs(s.PriceEs - level.DisplayedPriceEs) > tick)
					continue;

				double d = Math.Abs(s.SourceSpx - level.SourcePriceSpx);

				if (d <= bestDistance)
				{
					best = s;
					bestDistance = d;
				}
			}

			return best;
		}

		#region Level changes (added 2026-11-17)

		// "I need to know when they are updated." The status line said when the indicator last
		// refreshed, but a refresh usually redraws the same levels: overnight every refresh does.
		// This says when each current level appeared or moved to another strike, and when the
		// levels last changed at all.
		//
		// Source: the level history log, read across every chart that writes it. A level is one
		// SPX price (within Same level if within, following slow drift), whatever it is called:
		// its name depends on which side of price it is on (Put Cluster 7400 becomes Gamma Support
		// 7400 when price climbs through it), and charts at different prices show different
		// selections, so neither the name nor one chart's rows can identify it. A level is gone
		// only after a grace of two refreshes in which the log kept running without it, so a
		// level one chart does not show, a strength flickering at the floor, or NinjaTrader being
		// closed overnight is not a change. A shift of the basis, which moves every level together,
		// is not a change either: only the SPX price counts.

		/// <summary>One level in the log, from the refresh it appeared at a price until it vanished.</summary>
		private sealed class LevelTrack
		{
			public double Spx;                     // the latest price (follows slow drift)
			public DateTime FirstUtc;
			public DateTime LastUtc;
			public DateTime MissingSinceUtc = DateTime.MaxValue;   // first refresh after LastUtc without it
			public string Label;
			public DisplayLevelKind Kind;
			public bool Ended;
		}

		private sealed class LevelTracks
		{
			public readonly List<LevelTrack> Tracks = new List<LevelTrack>();
			public DateTime OldestUtc = DateTime.MinValue;
			public DateTime NewestUtc = DateTime.MinValue;
			public string Key;
		}

		/// <summary>What the chart says about one current level.</summary>
		private sealed class LevelChange
		{
			public DateTime SinceUtc;              // appeared, or moved to this strike
			public bool Before;                    // already there when the log begins
			public bool Moved;
			public double FromEs = double.NaN;     // the strike it moved from, at today's basis
			public bool Recent;                    // within Mark new and moved levels
		}

		/// <summary>A level that left this chart, seen on this chart's own refreshes.</summary>
		private sealed class RemovedLevel
		{
			public string Label;
			public double Spx;
			public double Es;
			public double Uncertainty;
			public DisplayLevelKind Kind;
			public DateTime GoneUtc;               // the first refresh without it
			public int Misses;
			public bool Replaced;                  // a level of its kind appeared nearby at that refresh: a move
		}

		/// <summary>A level that vanishes as another of its kind appears within this distance moved.</summary>
		private const double MoveRadiusSpx = 50.0;

		private const int LevelTrackDays = 7;

		// ---- Candidate log ------------------------------------------------------
		// The level history log holds what each chart drew, and a chart draws the strongest few
		// above and below its own price. As ES moves, a level enters or leaves that selection with
		// nothing changed in the chain: replayed over the evening of 2026-11-17 (index frozen since
		// 16:14), the drawn rows alone reported six "new" levels. So every analysis also writes, to
		// its own file, every level it found, wherever price is. The history log is unchanged (other
		// tools read it). One line per analysis build: time, settings hash, then
		// spx:family:strength:named;... Kept to the newest half past 6,000 lines (about ten days).

		private const string CandidateSchema = "GAMMALEVELS-CANDIDATES-1";
		private const double CandidateFloor = 30.0;     // weaker regions are never drawn at any sane setting
		private const int CandidateMaxLines = 6000;

		private string CandidatePath()
		{
			string path = GetHistoryLogger().PathFor(DataSymbol);
			return path.EndsWith(".history.tsv", StringComparison.Ordinal)
				? path.Substring(0, path.Length - ".history.tsv".Length) + ".candidates.tsv"
				: path + ".candidates.tsv";
		}

		/// <summary>FNV-1a: stable across processes, unlike string.GetHashCode.</summary>
		private static string ShortHash(string s)
		{
			uint h = 2166136261;

			foreach (char c in s ?? "")
			{
				h ^= c;
				h *= 16777619;
			}

			return h.ToString("x8", CultureInfo.InvariantCulture);
		}

		/// <summary>
		/// This chart's settings hashes in the candidate log, best feed first: Schwab (real time), then Cboe
		/// (~15 min delayed). The same settings hash differently per feed (GetOrBuildAnalysis adds "|schwab"),
		/// so before 2026-12-12 the readers looked only for the Cboe hash and missed every Schwab refresh.
		/// </summary>
		private string[] OwnCandidateHashes()
		{
			string signature = AnalysisSignature(engineOptions ?? BuildOptions());
			return new string[] { ShortHash(signature + "|schwab"), ShortHash(signature) };
		}

		/// <summary>A lesser feed's refresh this close to a better feed's is dropped (as tools\level_study.py SAME_TIME).</summary>
		private static readonly TimeSpan SameRefreshAcrossFeeds = TimeSpan.FromMinutes(10);

		/// <summary>Rank of a candidate-log hash among <paramref name="hashes"/> (0 = best), or -1 if not ours.</summary>
		private static int HashRank(string hash, string[] hashes)
		{
			for (int i = 0; i < hashes.Length; i++)
				if (string.Equals(hash, hashes[i], StringComparison.Ordinal))
					return i;

			return -1;
		}

		/// <summary>True when a refresh of a better feed than <paramref name="rank"/> is within <see cref="SameRefreshAcrossFeeds"/> of <paramref name="utc"/>.</summary>
		private static bool BetterFeedNearby(List<DateTime>[] byRank, int rank, DateTime utc)
		{
			for (int r = 0; r < rank; r++)
			{
				List<DateTime> times = byRank[r];
				int i = times.BinarySearch(utc);

				if (i >= 0)
					return true;

				i = ~i;

				if ((i < times.Count && times[i] - utc <= SameRefreshAcrossFeeds)
					|| (i > 0 && utc - times[i - 1] <= SameRefreshAcrossFeeds))
					return true;
			}

			return false;
		}

		private void LogCandidates(GammaAnalysis result, string signature)
		{
			try
			{
				StringBuilder sb = new StringBuilder(1024);
				sb.Append(DateTime.UtcNow.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture))
					.Append('\t').Append(ShortHash(signature)).Append('\t');

				int n = 0;

				foreach (ScoredLevel s in result.ScoredLevels)
				{
					if (s.Zone == null || s.LevelStrengthScore < CandidateFloor)
						continue;

					int family = s.Zone.LevelTypes.Contains(StructuralLevelType.GammaFlip) ? 3
						: s.Zone.DominantSide == ClusterDominantSide.Put ? 1
						: s.Zone.DominantSide == ClusterDominantSide.Call ? 2 : 0;

					AppendCandidate(sb, ref n, s.Zone.ConfluenceCenterSpx, family, s.LevelStrengthScore, false);
				}

				// The flip and the cumulative walls, which the chart draws unscored.
				if (result.ZeroGamma != null && result.ZeroGamma.HasCrossing)
					AppendCandidate(sb, ref n, result.ZeroGamma.Primary.Price, 3, 0, true);

				foreach (BucketAnalysis b in result.BucketResults)
				{
					if (!b.Bucket.IsCumulative || b.IsEmpty)
						continue;

					if (b.CallWalls != null && b.CallWalls.HasWall)
						AppendCandidate(sb, ref n, b.CallWalls.Primary.Strike, 2, 0, true);

					if (b.PutWalls != null && b.PutWalls.HasWall)
						AppendCandidate(sb, ref n, b.PutWalls.Primary.Strike, 1, 0, true);
				}

				sb.Append('\n');
				string path = CandidatePath();

				lock (storeLock)
				{
					string dir = System.IO.Path.GetDirectoryName(path);

					if (!System.IO.Directory.Exists(dir))
						System.IO.Directory.CreateDirectory(dir);

					if (!System.IO.File.Exists(path))
						System.IO.File.AppendAllText(path, CandidateSchema + "\n", Encoding.UTF8);

					System.IO.File.AppendAllText(path, sb.ToString(), Encoding.UTF8);

					// About 500 bytes a line: check the length before counting lines.
					if (new System.IO.FileInfo(path).Length > CandidateMaxLines * 300L)
					{
						string[] lines = System.IO.File.ReadAllLines(path, Encoding.UTF8);

						if (lines.Length > CandidateMaxLines)
						{
							// The older half goes to monthly archives first, for Market Replay (2026-12-04);
							// if that fails nothing is trimmed and the next build tries again.
							ArchiveCandidateLines(path, lines, lines.Length - CandidateMaxLines / 2);

							List<string> kept = new List<string> { CandidateSchema };

							for (int i = lines.Length - CandidateMaxLines / 2; i < lines.Length; i++)
								kept.Add(lines[i]);

							WriteAtomic(path, string.Join("\n", kept.ToArray()) + "\n");
						}
					}
				}
			}
			catch (Exception ex)
			{
				// History is an enhancement; never let it break a refresh.
				if (Verbose)
					Print(Name + ": could not write the candidate log: " + ex.Message);
			}
		}

		/// <summary>The monthly archive of the candidate log, e.g. <c>_SPX.candidates-2026-11.tsv</c>.</summary>
		private static string CandidateArchivePath(string candidatePath, string yyyyMM)
		{
			string stem = candidatePath.EndsWith(".candidates.tsv", StringComparison.Ordinal)
				? candidatePath.Substring(0, candidatePath.Length - ".candidates.tsv".Length)
				: candidatePath;

			return stem + ".candidates-" + yyyyMM.Substring(0, 4) + "-" + yyyyMM.Substring(4, 2) + ".tsv";
		}

		/// <summary>Every monthly archive of the candidate log, oldest first.</summary>
		private static List<string> CandidateArchivePaths(string candidatePath)
		{
			List<string> paths = new List<string>();

			try
			{
				string dir = System.IO.Path.GetDirectoryName(candidatePath);
				string name = System.IO.Path.GetFileName(candidatePath);
				string stem = name.EndsWith(".candidates.tsv", StringComparison.Ordinal)
					? name.Substring(0, name.Length - ".candidates.tsv".Length) : name;

				if (System.IO.Directory.Exists(dir))
					paths.AddRange(System.IO.Directory.GetFiles(dir, stem + ".candidates-*.tsv"));

				paths.Sort(StringComparer.Ordinal);
			}
			catch (Exception)
			{
				// An unreadable folder has no archives.
			}

			return paths;
		}

		/// <summary>Appends lines [0, count) that are rows to their month's archive. Throws on failure.</summary>
		private static void ArchiveCandidateLines(string candidatePath, string[] lines, int count)
		{
			SortedDictionary<string, StringBuilder> byMonth = new SortedDictionary<string, StringBuilder>(StringComparer.Ordinal);

			for (int i = 0; i < count && i < lines.Length; i++)
			{
				string line = lines[i];

				if (line.Length < 16 || !char.IsDigit(line[0]))
					continue;

				string month = line.Substring(0, 6);
				StringBuilder sb;

				if (!byMonth.TryGetValue(month, out sb))
				{
					sb = new StringBuilder();
					byMonth.Add(month, sb);
				}

				sb.Append(line).Append('\n');
			}

			foreach (KeyValuePair<string, StringBuilder> m in byMonth)
			{
				string archive = CandidateArchivePath(candidatePath, m.Key);

				if (!System.IO.File.Exists(archive))
					System.IO.File.AppendAllText(archive, CandidateSchema + "\n", Encoding.UTF8);

				System.IO.File.AppendAllText(archive, m.Value.ToString(), Encoding.UTF8);
			}
		}

		private static void AppendCandidate(StringBuilder sb, ref int n, double spx, int family, double strength, bool named)
		{
			if (double.IsNaN(spx) || spx <= 0)
				return;

			if (n++ > 0)
				sb.Append(';');

			sb.Append(spx.ToString("F2", CultureInfo.InvariantCulture)).Append(':')
				.Append(family.ToString(CultureInfo.InvariantCulture)).Append(':')
				.Append(strength.ToString("F1", CultureInfo.InvariantCulture)).Append(':')
				.Append(named ? '1' : '0');
		}

		/// <summary>
		/// The candidate log as history rows: this chart's settings only, and only the levels this
		/// chart would draw on strength (named levels always). Every line is a refresh, with or
		/// without rows, so a level missing from it counts towards its end.
		/// </summary>
		/// <remarks>
		/// Both feeds' lines count (<paramref name="signatureHashes"/>, best first, 2026-12-12); a lesser
		/// feed's line within <see cref="SameRefreshAcrossFeeds"/> of a better one's is dropped, so a
		/// level doesn't flicker between Schwab's real-time and Cboe's delayed answer.
		/// </remarks>
		private static void ParseCandidates(string text, string[] signatureHashes, double minStrength, DateTime fromUtc,
			SortedDictionary<DateTime, List<HistoryRow>> into)
		{
			List<KeyValuePair<DateTime, string[]>>[] lines = new List<KeyValuePair<DateTime, string[]>>[signatureHashes.Length];
			List<DateTime>[] times = new List<DateTime>[signatureHashes.Length];

			for (int r = 0; r < signatureHashes.Length; r++)
			{
				lines[r] = new List<KeyValuePair<DateTime, string[]>>();
				times[r] = new List<DateTime>();
			}

			foreach (string raw in text.Split('\n'))
			{
				string line = raw.TrimEnd('\r');

				if (line.Length < 16 || !char.IsDigit(line[0]))
					continue;

				string[] f = line.Split('\t');
				DateTime utc;
				int rank = f.Length >= 3 ? HashRank(f[1], signatureHashes) : -1;

				// An empty line is a bad Cboe file, not a refresh where every level vanished: skip it.
				// Written before 2026-12-07, when an empty analysis was still logged.
				if (rank < 0 || f[2].Trim().Length == 0
					|| !DateTime.TryParseExact(f[0], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
						DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc))
					continue;

				utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);

				if (utc < fromUtc)
					continue;

				lines[rank].Add(new KeyValuePair<DateTime, string[]>(utc, f));
				times[rank].Add(utc);
			}

			for (int r = 0; r < times.Length; r++)
				times[r].Sort();

			for (int rank = 0; rank < lines.Length; rank++)
			foreach (KeyValuePair<DateTime, string[]> entry in lines[rank])
			{
				DateTime utc = entry.Key;
				string[] f = entry.Value;

				if (BetterFeedNearby(times, rank, utc))
					continue;

				List<HistoryRow> rows;

				if (!into.TryGetValue(utc, out rows))
				{
					rows = new List<HistoryRow>();
					into.Add(utc, rows);
				}

				foreach (string item in f[2].Split(';'))
				{
					string[] p = item.Split(':');
					double spx, strength;
					int family;

					if (p.Length < 4
						|| !double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out spx)
						|| !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out family)
						|| !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out strength))
						continue;

					if (p[3] != "1" && strength < minStrength)
						continue;

					rows.Add(new HistoryRow
					{
						Utc = utc,
						SourceSpx = spx,
						Strength = strength,
						Label = family == 1 ? "Put Cluster" : family == 2 ? "Call Cluster" : family == 3 ? "Gamma Flip" : "Mixed Gamma"
					});
				}
			}
		}

		private TimeSpan LevelGrace()
		{
			return TimeSpan.FromMinutes(2 * Math.Max(1, RefreshMinutes) + 1);
		}

		/// <summary>The tracks. Starts a rebuild (checked every 5 s) when the log or a setting changed.</summary>
		private LevelTracks CurrentLevelTracks()
		{
			DateTime wall = DateTime.UtcNow;

			if (wall - levelTracksCheckedUtc < TimeSpan.FromSeconds(5) || levelTracksLoading != 0)
				return levelTracks;

			levelTracksCheckedUtc = wall;

			// Market Replay: both logs as they stood at the replay time, from memory (2026-12-04).
			ReplayFrame frame = replayMode ? replayFrame : null;

			if (replayMode && (frame == null || frame.Log == null))
			{
				levelTracks = null;
				return null;
			}

			DateTime now = frame != null ? frame.AsOfUtc : wall;
			string path;
			string candidatePath;
			string[] signatureHashes;
			string key;

			try
			{
				path = GetHistoryLogger().PathFor(DataSymbol);
				candidatePath = CandidatePath();
				signatureHashes = OwnCandidateHashes();

				string settings = string.Join("|", new string[]
				{
					string.Join(",", signatureHashes), MinimumStrength.ToString("R", CultureInfo.InvariantCulture),
					SameLevelWithinSpx.ToString("R", CultureInfo.InvariantCulture), RefreshMinutes.ToString(CultureInfo.InvariantCulture)
				});

				if (frame != null)
				{
					key = "replay|" + frame.Log.Key + "|" + frame.RefreshUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + settings;
				}
				else
				{
					System.IO.FileInfo info = new System.IO.FileInfo(path);
					System.IO.FileInfo candidates = new System.IO.FileInfo(candidatePath);

					if (!info.Exists && !candidates.Exists)
					{
						levelTracks = null;
						return null;
					}

					key = string.Join("|", new string[]
					{
						path,
						info.Exists ? info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "/" + info.Length.ToString(CultureInfo.InvariantCulture) : "-",
						candidates.Exists ? candidates.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "/" + candidates.Length.ToString(CultureInfo.InvariantCulture) : "-",
						settings, now.ToString("yyyyMMddHH", CultureInfo.InvariantCulture)
					});
				}
			}
			catch (Exception)
			{
				return levelTracks;
			}

			LevelTracks have = levelTracks;

			if (have != null && have.Key == key)
				return have;

			levelTracksLoading = 1;
			DateTime fromUtc = now.AddDays(-LevelTrackDays);
			double within = Math.Max(0.01, SameLevelWithinSpx);
			TimeSpan grace = LevelGrace();
			double minStrength = MinimumStrength;

			Task.Run(delegate
			{
				try
				{
					string drawn = frame != null ? frame.Log.HistoryText(fromUtc, now)
						: System.IO.File.Exists(path) ? ReadShared(path) : "";
					string found = frame != null ? frame.Log.CandidateText(fromUtc, now)
						: System.IO.File.Exists(candidatePath) ? ReadShared(candidatePath) : "";
					LevelTracks built = BuildLevelTracks(drawn, found, signatureHashes, minStrength, fromUtc, within, grace);
					built.Key = key;
					levelTracks = built;
				}
				catch (Exception)
				{
					// History is an enhancement; a bad read keeps what was there.
				}
				finally
				{
					levelTracksLoading = 0;
				}

				RequestRepaint();
			});

			return have;
		}

		/// <summary>
		/// Turns the logs into tracks. Static and UI-free so it can run on any thread.
		/// </summary>
		/// <remarks>
		/// The candidate log is the source once it has any line for these settings. Only without
		/// one does the history log of drawn levels stand in, selection effects and all. It is not
		/// used to reach back before the candidate log begins: its times include levels that only
		/// entered a chart's selection (Call Wall 7550 "since 18:07" on 2026-11-17, with the index
		/// frozen since 16:14), so the levels present when the candidate log began say "before"
		/// instead of a time that may be wrong.
		/// </remarks>
		private static LevelTracks BuildLevelTracks(string drawnText, string candidateText, string[] signatureHashes,
			double minStrength, DateTime fromUtc, double within, TimeSpan grace)
		{
			SortedDictionary<DateTime, List<HistoryRow>> refreshes = new SortedDictionary<DateTime, List<HistoryRow>>();

			ParseCandidates(candidateText, signatureHashes, minStrength, fromUtc, refreshes);

			foreach (string raw in refreshes.Count > 0 ? new string[0] : drawnText.Split('\n'))
			{
				HistoryRow row = ParseHistoryRow(raw.TrimEnd('\r'));

				if (row == null || row.Utc < fromUtc)
					continue;

				List<HistoryRow> rows;

				if (!refreshes.TryGetValue(row.Utc, out rows))
				{
					rows = new List<HistoryRow>();
					refreshes.Add(row.Utc, rows);
				}

				rows.Add(row);
			}

			LevelTracks result = new LevelTracks();
			List<LevelTrack> active = new List<LevelTrack>();

			// Every refresh of every chart, in time order. Rows from two charts in the same second
			// match the same track, so duplicates are harmless.
			foreach (KeyValuePair<DateTime, List<HistoryRow>> refresh in refreshes)
			{
				DateTime t = refresh.Key;

				if (result.OldestUtc == DateTime.MinValue)
					result.OldestUtc = t;

				result.NewestUtc = t;

				foreach (HistoryRow row in refresh.Value)
				{
					LevelTrack best = null;
					double bestDistance = within;

					foreach (LevelTrack a in active)
					{
						double d = Math.Abs(a.Spx - row.SourceSpx);

						if (d <= bestDistance)
						{
							best = a;
							bestDistance = d;
						}
					}

					if (best == null)
					{
						best = new LevelTrack { FirstUtc = t };
						active.Add(best);
						result.Tracks.Add(best);
					}

					best.Spx = row.SourceSpx;
					best.LastUtc = t;
					best.MissingSinceUtc = DateTime.MaxValue;
					best.Label = row.Label;
					best.Kind = KindFromLabel(row.Label);
				}

				// Gone once the log has run a grace period without it. A silent log (NinjaTrader
				// closed) has no refreshes, so it ends nothing.
				for (int i = active.Count - 1; i >= 0; i--)
				{
					LevelTrack a = active[i];

					if (a.LastUtc == t)
						continue;

					if (a.MissingSinceUtc == DateTime.MaxValue)
					{
						a.MissingSinceUtc = t;
					}
					else if (t - a.MissingSinceUtc >= grace)
					{
						a.Ended = true;
						active.RemoveAt(i);
					}
				}
			}

			return result;
		}

		/// <summary>The live track at this SPX price, or null.</summary>
		private static LevelTrack TrackAt(LevelTracks tracks, double spx, double within)
		{
			LevelTrack best = null;
			double bestDistance = within;

			foreach (LevelTrack t in tracks.Tracks)
			{
				if (t.Ended)
					continue;

				double d = Math.Abs(t.Spx - spx);

				if (d <= bestDistance)
				{
					best = t;
					bestDistance = d;
				}
			}

			return best;
		}

		/// <summary>
		/// The level this one replaced: same kind of structure, within <see cref="MoveRadiusSpx"/>,
		/// last seen before it appeared and missing from about the refresh it appeared. Null = new.
		/// </summary>
		private static LevelTrack MovedFrom(LevelTracks tracks, LevelTrack to, TimeSpan grace)
		{
			int family = Family(to.Kind);
			LevelTrack best = null;
			double bestDistance = MoveRadiusSpx;

			foreach (LevelTrack t in tracks.Tracks)
			{
				if (t == to || Family(t.Kind) != family || t.LastUtc >= to.FirstUtc
					|| t.MissingSinceUtc == DateTime.MaxValue
					|| (t.MissingSinceUtc - to.FirstUtc).Duration() > grace)
					continue;

				double d = Math.Abs(t.Spx - to.Spx);

				if (d < bestDistance)
				{
					best = t;
					bestDistance = d;
				}
			}

			return best;
		}

		/// <summary>Put structure, call structure, the flip, or mixed: what a level can move as.</summary>
		private static int Family(DisplayLevelKind kind)
		{
			switch (kind)
			{
				case DisplayLevelKind.StructuralGammaSupport:
				case DisplayLevelKind.PutWall:
				case DisplayLevelKind.PutDominantCluster:
					return 1;

				case DisplayLevelKind.StructuralGammaResistance:
				case DisplayLevelKind.CallWall:
				case DisplayLevelKind.CallDominantCluster:
					return 2;

				case DisplayLevelKind.GammaFlip:
				case DisplayLevelKind.GammaTransition:
					return 3;

				default:
					return 0;
			}
		}

		/// <summary>Per current level, when it appeared or moved. Null when the log cannot say.</summary>
		private LevelChange[] CurrentLevelChanges(DateTime nowUtc)
		{
			DisplaySnapshot snap = display;

			if (snap == null)
				return null;

			LevelTracks tracks = CurrentLevelTracks();
			long minute = nowUtc.Ticks / TimeSpan.TicksPerMinute;

			if (ReferenceEquals(levelChangesDisplay, snap) && ReferenceEquals(levelChangesTracks, tracks)
				&& levelChangesMinute == minute)
				return levelChanges;

			levelChangesDisplay = snap;
			levelChangesTracks = tracks;
			levelChangesMinute = minute;
			levelChanges = BuildLevelChanges(snap, tracks, nowUtc);

			return levelChanges;
		}

		private LevelChange[] BuildLevelChanges(DisplaySnapshot snap, LevelTracks tracks, DateTime nowUtc)
		{
			int refresh = Math.Max(1, RefreshMinutes);

			// The log must have reached this refresh, give or take two; with logging off on every
			// chart it has stopped and says nothing about the levels drawn now.
			if (tracks == null || tracks.NewestUtc == DateTime.MinValue
				|| (snap.BuiltUtc - tracks.NewestUtc).TotalMinutes > 2 * refresh)
				return null;

			double within = Math.Max(0.01, SameLevelWithinSpx);
			TimeSpan grace = LevelGrace();
			TimeSpan recent = TimeSpan.FromMinutes(Math.Max(0, MarkChangesMinutes));
			LevelChange[] result = new LevelChange[snap.Levels.Count];

			for (int i = 0; i < snap.Levels.Count; i++)
			{
				DisplayLevel level = snap.Levels[i];
				LevelTrack track = TrackAt(tracks, level.SourcePriceSpx, within);
				LevelChange change = new LevelChange();

				if (track == null)
				{
					// Newer than the log (it is written just after this snapshot is published).
					change.SinceUtc = snap.BuiltUtc;
				}
				else
				{
					change.SinceUtc = track.FirstUtc;
					change.Before = track.FirstUtc - tracks.OldestUtc < grace;

					if (!change.Before)
					{
						LevelTrack from = MovedFrom(tracks, track, grace);

						if (from != null)
						{
							change.Moved = true;
							change.FromEs = from.Spx + level.BasisUsed;
						}
					}
				}

				change.Recent = recent > TimeSpan.Zero && !change.Before && nowUtc - change.SinceUtc < recent;
				result[i] = change;
			}

			return result;
		}

		/// <summary>
		/// Notes the levels that left this chart between two of its snapshots. Confirmed after two
		/// refreshes without it, so a strength flickering at the floor is not reported; a level
		/// replaced by one of its kind nearby is a move and is reported on the new level instead.
		/// </summary>
		private void NoteRemovedLevels(DisplaySnapshot before, DisplaySnapshot after)
		{
			if (before == null || after == null)
				return;

			double within = Math.Max(0.01, SameLevelWithinSpx);

			for (int i = goneCandidates.Count - 1; i >= 0; i--)
			{
				RemovedLevel g = goneCandidates[i];

				if (HasLevelAt(after, g.Spx, within))
				{
					goneCandidates.RemoveAt(i);   // back: it flickered
					continue;
				}

				if (++g.Misses < 2)
					continue;

				goneCandidates.RemoveAt(i);

				if (!g.Replaced)
				{
					removedLevels.Add(g);

					if (removedLevels.Count > 20)
						removedLevels.RemoveAt(0);
				}
			}

			foreach (DisplayLevel l in before.Levels)
			{
				if (HasLevelAt(after, l.SourcePriceSpx, within))
					continue;

				bool known = false;

				foreach (RemovedLevel g in goneCandidates)
					if (Math.Abs(g.Spx - l.SourcePriceSpx) <= within)
						known = true;

				if (known)
					continue;

				bool replaced = false;

				foreach (DisplayLevel n in after.Levels)
					if (Family(n.Kind) == Family(l.Kind)
						&& Math.Abs(n.SourcePriceSpx - l.SourcePriceSpx) <= MoveRadiusSpx
						&& !HasLevelAt(before, n.SourcePriceSpx, within))
						replaced = true;

				goneCandidates.Add(new RemovedLevel
				{
					Label = l.Label,
					Spx = l.SourcePriceSpx,
					Es = l.DisplayedPriceEs,
					Uncertainty = l.BasisUncertaintyPoints,
					Kind = l.Kind,
					GoneUtc = after.BuiltUtc,
					Misses = 1,
					Replaced = replaced
				});
			}
		}

		private static bool HasLevelAt(DisplaySnapshot snap, double spx, double within)
		{
			foreach (DisplayLevel l in snap.Levels)
				if (Math.Abs(l.SourcePriceSpx - spx) <= within)
					return true;

			return false;
		}

		/// <summary>
		/// For the status line: <c>levels changed 13:05 ET: Put Wall 7318 moved from 7310</c>, or
		/// <c>no level changes, tracking since Mon 08:12</c>. Null when the log cannot say.
		/// </summary>
		private string LastChangeText(DateTime nowUtc, TimeZoneInfo zone)
		{
			DisplaySnapshot snap = display;
			LevelChange[] changes = CurrentLevelChanges(nowUtc);
			LevelTracks tracks = levelChangesTracks;

			if (snap == null || changes == null || tracks == null || changes.Length != snap.Levels.Count)
				return null;

			double tickSize = TickSizeOrDefault();
			DateTime latest = DateTime.MinValue;

			for (int i = 0; i < changes.Length; i++)
				if (!changes[i].Before && changes[i].SinceUtc > latest)
					latest = changes[i].SinceUtc;

			// A level that left this chart but is still in the analysis only left the selection
			// (price moved past it, or a stronger one took its place): not a change of the levels.
			double within = Math.Max(0.01, SameLevelWithinSpx);
			List<RemovedLevel> gone = new List<RemovedLevel>();

			foreach (RemovedLevel r in removedLevels)
			{
				LevelTrack still = TrackAt(tracks, r.Spx, within);

				if (still == null || still.MissingSinceUtc != DateTime.MaxValue)
					gone.Add(r);
			}

			foreach (RemovedLevel r in gone)
				if (r.GoneUtc > latest)
					latest = r.GoneUtc;

			string tracking = "tracking since " + ClockText(tracks.OldestUtc, nowUtc, zone, false);

			if (latest == DateTime.MinValue)
				return "no level changes, " + tracking;

			// Everything that changed at that refresh (one minute either side: charts log apart).
			List<string> what = new List<string>();

			for (int i = 0; i < changes.Length; i++)
			{
				LevelChange c = changes[i];

				if (c.Before || (c.SinceUtc - latest).Duration() > TimeSpan.FromMinutes(1))
					continue;

				DisplayLevel l = snap.Levels[i];
				string text = l.Label + " " + PriceText(l.DisplayedPriceEs, l.BasisUncertaintyPoints, tickSize);

				what.Add(c.Moved && !double.IsNaN(c.FromEs)
					? text + " moved from " + PriceText(c.FromEs, l.BasisUncertaintyPoints, tickSize)
					: text + " new");
			}

			foreach (RemovedLevel r in gone)
				if ((r.GoneUtc - latest).Duration() <= TimeSpan.FromMinutes(1))
					what.Add(r.Label + " " + PriceText(r.Es, r.Uncertainty, tickSize) + " gone");

			string head = "levels changed " + ClockText(latest, nowUtc, zone, false);

			if (what.Count > 0)
				head += ": " + what[0] + (what.Count > 1 ? " +" + (what.Count - 1).ToString(CultureInfo.InvariantCulture) + " more" : "");

			return head + " (" + tracking + ")";
		}

		#endregion

		private void RenderEarlier(ChartControl cc, ChartScale cs, EarlierLevels past, List<EarlierStep> covered)
		{
			ChartBars cb = ChartBars;

			if (cb == null || cb.Bars == null || cb.Bars.Count == 0)
				return;

			float left = ChartPanel.X;
			float right = ChartPanel.X + ChartPanel.W;
			float top = ChartPanel.Y;
			float bottom = ChartPanel.Y + ChartPanel.H;
			float opacity = Math.Max(5, Math.Min(100, EarlierLevelsOpacity)) / 100f;

			// Steps that ended before the first visible bar are skipped without a lookup.
			DateTime visibleFromUtc = DateTime.MinValue;

			try
			{
				int from = Math.Max(0, Math.Min(cb.Bars.Count - 1, cb.FromIndex - 1));
				visibleFromUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(cb.Bars.GetTime(from), DateTimeKind.Unspecified), renderZone);
			}
			catch (Exception)
			{
				visibleFromUtc = DateTime.MinValue;
			}

			TimeSpan minLife = TimeSpan.FromMinutes(Math.Max(0, EarlierMinMinutes));
			List<EarlierRun> coveredRuns = new List<EarlierRun>();

			foreach (EarlierStep s in covered)
				coveredRuns.Add(s.Run);

			// Half the smallest move counted as a move: a level that never moved is still a thin zone.
			float pad = (float)(Math.Max(TickSizeOrDefault() / 2, EarlierMovePoints) / 2);

			if (EarlierAsZones)
			{
				// One box per stretch of a level: the price range it wandered through, with a faint
				// line at its average price. A current level's own line and band are drawn by
				// RenderLevel, so its zone gets the box only.
				foreach (EarlierZone z in past.Zones)
				{
					if (z.EndUtc < visibleFromUtc || Hidden(z.Run, minLife))
						continue;

					float x1, x2;

					if (!Span(cc, z.StartUtc, z.EndUtc, left, right, out x1, out x2))
						continue;

					// Zoomed out, a zone that lasted an hour is a few pixels wide: a speck, not a zone,
					// and a chart of several days is sprinkled with them. Left out; it comes back as
					// soon as the chart is zoomed in far enough to read it.
					if (!z.Open && x2 - x1 < Math.Max(0, EarlierMinPixels))
						continue;

					float yTop = cs.GetYByValue(z.HighEs + pad);
					float yBottom = cs.GetYByValue(z.LowEs - pad);

					if (yBottom < top || yTop > bottom)
						continue;

					yTop = Math.Max(top, yTop);
					yBottom = Math.Min(bottom, yBottom);

					SharpDX.Direct2D1.Brush brush = GetDxBrush(BrushFor(z.Kind, z.Side));

					if (brush == null)
						continue;

					float was = brush.Opacity;
					brush.Opacity = opacity * 0.4f;
					RenderTarget.FillRectangle(new SharpDX.RectangleF(x1, yTop, x2 - x1, Math.Max(1f, yBottom - yTop)), brush);
					brush.Opacity = was;

					bool isCurrent = false;

					foreach (EarlierStep s in covered)
					{
						if (s.Zone == z)
						{
							isCurrent = true;
							break;
						}
					}

					float y = cs.GetYByValue(z.AveragePriceEs);

					if (!isCurrent && y >= top && y <= bottom)
						DrawEarlierLine(x1, x2, y, z.Kind, z.Side, z.Measured, opacity);
				}
			}
			else if (EarlierAtAveragePrice)
			{
				// One line per level at its time-weighted average price.
				foreach (EarlierRun r in past.Runs)
				{
					if (r.EndUtc < visibleFromUtc || coveredRuns.Contains(r) || Hidden(r, minLife))
						continue;

					float x1, x2;

					if (!Span(cc, r.StartUtc, r.EndUtc, left, right, out x1, out x2))
						continue;

					float y = cs.GetYByValue(r.AveragePriceEs);

					if (y >= top - 2 && y <= bottom + 2)
						DrawEarlierLine(x1, x2, y, r.Kind, r.Side, r.Measured, opacity);
				}
			}
			else
			{
				foreach (EarlierStep s in past.Steps)
				{
					if (s.EndUtc < visibleFromUtc || Hidden(s.Run, minLife))
						continue;

					bool isCurrent = covered.Contains(s);   // drawn by RenderLevel; only its join is drawn here
					float x2 = XOfUtc(cc, s.EndUtc);

					if (!isCurrent && (float.IsNaN(x2) || x2 < left))
						continue;

					float x1 = XOfUtc(cc, s.StartUtc);
					bool startsOnChart = !float.IsNaN(x1) && x1 >= left;

					if (float.IsNaN(x1))
						x1 = left;                     // began before the first loaded bar

					if (x1 > right)
						continue;

					x1 = Math.Max(left, x1);
					x2 = Math.Min(right, Math.Max(x1 + 1, x2));
					float y = cs.GetYByValue(s.PriceEs);

					// The join: a short upright line from the step before (the level moved here).
					if (JoinEarlierSteps && startsOnChart && !double.IsNaN(s.PrevPriceEs))
					{
						float yPrev = cs.GetYByValue(s.PrevPriceEs);
						SharpDX.Direct2D1.Brush brush = GetDxBrush(BrushFor(s.Kind, s.Side));

						if (brush != null && Math.Max(y, yPrev) >= top && Math.Min(y, yPrev) <= bottom)
						{
							float was = brush.Opacity;
							brush.Opacity = opacity;
							RenderTarget.DrawLine(new SharpDX.Vector2(x1, yPrev), new SharpDX.Vector2(x1, y), brush, 1f);
							brush.Opacity = was;
						}
					}

					if (!isCurrent && y >= top - 2 && y <= bottom + 2)
						DrawEarlierLine(x1, x2, y, s.Kind, s.Side, s.Measured, opacity);
				}
			}

			if (!EarlierLevelLabels || !ShowLabels || labelFormat == null)
				return;

			// One label per level, at the start of its whole line, stronger levels first. A label that
			// doesn't fit the line or would overlap one already placed is left out. Current levels
			// keep their own label at the right edge.
			List<EarlierRun> runs = new List<EarlierRun>();

			foreach (EarlierRun r in past.Runs)
				if (!r.Open && r.EndUtc >= visibleFromUtc && !Hidden(r, minLife))
					runs.Add(r);

			runs.Sort(delegate(EarlierRun a, EarlierRun b) { return b.Strength.CompareTo(a.Strength); });

			List<SharpDX.RectangleF> placed = new List<SharpDX.RectangleF>();
			float tagOpacity = Math.Min(1f, opacity + 0.3f);

			foreach (EarlierRun r in runs)
			{
				if (placed.Count >= 80)
					break;

				float x1, x2;

				if (!Span(cc, r.StartUtc, r.EndUtc, left, right, out x1, out x2) || x2 - x1 < 30)
					continue;

				// Zones: just above the level's first zone. Lines: on the line where it starts.
				float y = EarlierAsZones && r.FirstZone != null
					? cs.GetYByValue(r.FirstZone.HighEs + pad)
					: cs.GetYByValue(EarlierAtAveragePrice ? r.AveragePriceEs : r.FirstPriceEs);

				if (y < top + 2 || y > bottom - 2)
					continue;

				string text = r.Strength >= 0.5
					? r.Label + " " + r.Strength.ToString("F0", CultureInfo.InvariantCulture)
					: r.Label;

				using (SharpDX.DirectWrite.TextLayout layout = new SharpDX.DirectWrite.TextLayout(
					Core.Globals.DirectWriteFactory, text, labelFormat, ChartPanel.W, labelFormat.FontSize * 1.6f))
				{
					float w = layout.Metrics.Width;
					float h = layout.Metrics.Height;

					if (x2 - x1 < w + 8)
						continue;

					SharpDX.RectangleF rect = new SharpDX.RectangleF(x1 + 4, y - h - 1, w, h);
					bool clash = false;

					foreach (SharpDX.RectangleF q in placed)
					{
						if (rect.Left < q.Right && q.Left < rect.Right && rect.Top < q.Bottom && q.Top < rect.Bottom)
						{
							clash = true;
							break;
						}
					}

					if (clash)
						continue;

					SharpDX.Direct2D1.Brush brush = GetDxBrush(BrushFor(r.Kind, r.FirstSide));

					if (brush == null)
						continue;

					float was = brush.Opacity;
					brush.Opacity = tagOpacity;
					RenderTarget.DrawTextLayout(new SharpDX.Vector2(rect.Left, rect.Top), layout, brush);
					brush.Opacity = was;
					placed.Add(rect);
				}
			}
		}

		/// <summary>A level that ended before it lasted the minimum time (current levels never are).</summary>
		private static bool Hidden(EarlierRun r, TimeSpan minLife)
		{
			return !r.Open && r.EndUtc - r.StartUtc < minLife;
		}

		/// <summary>The on-screen x span of a time span, clipped to the panel; false when it is off screen.</summary>
		private bool Span(ChartControl cc, DateTime fromUtc, DateTime toUtc, float left, float right, out float x1, out float x2)
		{
			x1 = XOfUtc(cc, fromUtc);
			x2 = XOfUtc(cc, toUtc);

			if (float.IsNaN(x2) || x2 < left)
				return false;

			if (float.IsNaN(x1))
				x1 = left;                         // began before the first loaded bar

			if (x1 > right)
				return false;

			x1 = Math.Max(left, x1);
			x2 = Math.Min(right, Math.Max(x1 + 1, x2));
			return true;
		}

		private void DrawEarlierLine(float x1, float x2, float y, DisplayLevelKind kind, int side, bool measured, float opacity)
		{
			SharpDX.Direct2D1.Brush brush = GetDxBrush(BrushFor(kind, side));

			if (brush == null)
				return;

			float was = brush.Opacity;
			brush.Opacity = opacity;
			RenderTarget.DrawLine(new SharpDX.Vector2(x1, y), new SharpDX.Vector2(x2, y),
				brush, measured ? 1.4f : 1.1f, measured ? null : dashStyle);
			brush.Opacity = was;
		}
		/// <summary>The x of a UTC time on this chart: inside its bar's slot, NaN before the first bar,
		/// extrapolated past the newest bar into the right margin.</summary>
		private float XOfUtc(ChartControl cc, DateTime utc)
		{
			ChartBars cb = ChartBars;

			if (cb == null || cb.Bars == null || cb.Bars.Count == 0 || renderZone == null)
				return float.NaN;

			long t;

			try { t = TimeZoneInfo.ConvertTimeFromUtc(utc, renderZone).Ticks; }
			catch (Exception) { return float.NaN; }

			Bars b = cb.Bars;
			int n = b.Count;
			long firstStart = b.GetTime(0).Ticks - (n > 1 ? b.GetTime(1).Ticks - b.GetTime(0).Ticks : 0);

			if (t <= firstStart)
				return float.NaN;

			int lo = 0, hi = n - 1;            // the first bar whose (close) time is >= t, else the newest

			while (lo < hi)
			{
				int mid = (lo + hi) / 2;

				if (b.GetTime(mid).Ticks >= t)
					hi = mid;
				else
					lo = mid + 1;
			}

			long end = b.GetTime(lo).Ticks;
			long start = lo > 0 ? b.GetTime(lo - 1).Ticks : firstStart;
			double frac = end > start ? (t - start) / (double)(end - start) : 1;
			double width = cc.Properties.BarDistance;

			return (float)(cc.GetXByBarIndex(cb, lo) - width / 2 + frac * width);
		}

		private static TimeZoneInfo easternZone;

		/// <summary>The latest 09:30 New York (the cash open) at or before utcNow, on a weekday.
		/// Before 09:30, or at a weekend, that is the previous weekday's open.</summary>
		private static DateTime LatestRthOpenUtc(DateTime utcNow)
		{
			if (easternZone == null)
			{
				try { easternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
				catch (Exception) { return utcNow.Date.AddHours(14.5); }   // 09:30 EST, if the zone is missing
			}

			DateTime et = TimeZoneInfo.ConvertTimeFromUtc(utcNow, easternZone);
			DateTime open = et.Date.AddHours(9.5);

			if (et < open)
				open = open.AddDays(-1);

			while (open.DayOfWeek == DayOfWeek.Saturday || open.DayOfWeek == DayOfWeek.Sunday)
				open = open.AddDays(-1);

			return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(open, DateTimeKind.Unspecified), easternZone);
		}

		private TimeZoneInfo BarZone()
		{
			// Bar times are in the zone under Tools > Options > General (see CaptureMarketObservations).
			TimeZoneInfo zone = null;

			try { zone = NinjaTrader.Core.Globals.GeneralOptions.TimeZoneInfo; }
			catch (Exception) { zone = null; }

			if (zone == null && Bars != null && Bars.TradingHours != null)
				zone = Bars.TradingHours.TimeZoneInfo;

			return zone ?? TimeZoneInfo.Local;
		}

		private double TickSizeOrDefault()
		{
			return Instrument != null && Instrument.MasterInstrument != null && Instrument.MasterInstrument.TickSize > 0
				? Instrument.MasterInstrument.TickSize : 0.25;
		}

		#endregion

		#region Market Replay (added 2026-12-04)

		// Lets the levels be watched against price in Market Replay.
		// Cboe's free file is the chain as it is now and has no history, so a download
		// during a replay of last Tuesday would draw today's levels on Tuesday's bars. Connected to
		// Playback, the indicator reads its own logs instead: at each replay time it draws the levels the
		// history log says were drawn then (the newest logged refresh at or before it), the earlier zones
		// and level changes from the logs up to then, and the flip from the candidate log. Nothing is
		// downloaded, computed, logged or published to the board. The replay time is the open of the
		// newest 1-minute bar, so a refresh is never shown before the replay reaches it (up to a
		// minute late instead).

		/// <summary>Both logs for a stretch of days, every row in time order. Shared by every chart.</summary>
		private sealed class ReplayLog
		{
			public string Key;
			public DateTime FromUtc;                          // rows before this were not loaded
			public DateTime ToUtc;                            // nor after this
			public string[] History = new string[0];
			public string[] Candidates = new string[0];
			public DateTime LogStartsUtc = DateTime.MinValue; // the oldest row in any history file

			public string HistoryText(DateTime fromUtc, DateTime toUtc) { return Slice(History, fromUtc, toUtc); }
			public string CandidateText(DateTime fromUtc, DateTime toUtc) { return Slice(Candidates, fromUtc, toUtc); }
		}

		/// <summary>What a chart shows at one replay time. Not changed once published.</summary>
		private sealed class ReplayFrame
		{
			public DateTime AsOfUtc;                            // the replay time
			public DateTime RefreshUtc = DateTime.MinValue;     // the logged refresh drawn, MinValue = none
			public DateTime LastLoggedUtc = DateTime.MinValue;  // the newest row at or before AsOfUtc
			public DisplaySnapshot Snapshot;                    // null = nothing to draw at this time
			public double FlipEs = double.NaN;                  // from the candidate log; NaN = unknown
			public ReplayLog Log;
		}

		private static bool PlaybackConnected()
		{
			try
			{
				NinjaTrader.Cbi.Connection c = NinjaTrader.Cbi.Connection.PlaybackConnection;
				return c != null && c.Status == NinjaTrader.Cbi.ConnectionStatus.Connected;
			}
			catch (Exception)
			{
				return false;
			}
		}

		private int TimerPeriodMs()
		{
			return replayMode ? ReplayTickMs : Math.Max(1, RefreshMinutes) * 60 * 1000;
		}

		/// <summary>The replay time in replay, else the clock.</summary>
		private DateTime ClockUtc()
		{
			ReplayFrame frame = replayFrame;
			return replayMode && frame != null ? frame.AsOfUtc : DateTime.UtcNow;
		}

		/// <summary>Live to replay or back. Timer thread.</summary>
		private void SwitchReplayMode(bool replay)
		{
			replayMode = replay;
			replayFrame = null;
			pendingDisplay = null;
			pendingAnalysis = null;
			earlier = null;
			levelTracks = null;
			earlierCheckedUtc = DateTime.MinValue;
			levelTracksCheckedUtc = DateTime.MinValue;

			Timer timer = refreshTimer;

			if (timer != null)
			{
				int period = TimerPeriodMs();

				try { timer.Change(period, period); }
				catch (ObjectDisposedException) { }
			}
		}

		/// <summary>
		/// The replay time: the open of the newest 1-minute bar (its close is still ahead), in UTC.
		/// UI thread. MinValue before the replay has any bars.
		/// </summary>
		private DateTime ReplayNowUtc()
		{
			try
			{
				NinjaTrader.Data.Bars src = (BarsArray != null && BarsArray.Length > 1 && BarsArray[1] != null && BarsArray[1].Count >= 2)
					? BarsArray[1]
					: Bars;

				if (src == null || src.Count < 2)
					return DateTime.MinValue;

				DateTime local = src.GetTime(src.Count - 2);
				return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), BarZone());
			}
			catch (Exception)
			{
				return DateTime.MinValue;
			}
		}

		/// <summary>One replay step, every second on the timer: read the replay time, then build off the UI thread.</summary>
		private void ReplayTick(bool forced)
		{
			DateTime asOf = DateTime.MinValue;

			try
			{
				ChartControl cc = ChartControl;

				if (cc != null)
					cc.Dispatcher.Invoke((Action)delegate
					{
						if (forced)
							UpdateRefreshButton();

						asOf = ReplayNowUtc();
					});
			}
			catch (Exception)
			{
				// Chart closing mid-flight.
			}

			if (asOf == DateTime.MinValue)
			{
				manualRefreshPending = false;
				Interlocked.Exchange(ref fetchInFlight, 0);
				return;
			}

			DateTime capturedAsOf = asOf;
			string[] ownHashes = OwnCandidateHashes();

			Task.Run(delegate
			{
				try
				{
					ReplayLog log = GetReplayLog(capturedAsOf, forced);
					ReplayFrame previous = replayFrame;
					ReplayFrame frame = BuildReplayFrame(log, capturedAsOf, previous, ownHashes);
					replayFrame = frame;
					lastError = null;

					if (forced || previous == null || !ReferenceEquals(previous.Snapshot, frame.Snapshot)
						|| previous.LastLoggedUtc != frame.LastLoggedUtc || !ReferenceEquals(previous.Log, frame.Log))
						RequestRepaint();
				}
				catch (Exception ex)
				{
					lastError = ex.Message;

					if (Verbose)
						Print(Name + " replay read failed: " + ex);

					RequestRepaint();
				}
				finally
				{
					manualRefreshPending = false;
					Interlocked.Exchange(ref fetchInFlight, 0);

					if (forced)
						RequestRepaint();
				}
			});
		}

		/// <summary>Promotes the replay frame's levels. UI thread (and the bar thread, like SyncSnapshot).</summary>
		private void SyncReplaySnapshot()
		{
			ReplayFrame frame = replayFrame;
			DisplaySnapshot incoming = frame != null ? frame.Snapshot : null;

			analysis = null;

			if (ReferenceEquals(incoming, display))
				return;

			// Rewound: the levels this chart saw leave belong to a later time.
			if (display != null && incoming != null && incoming.BuiltUtc < display.BuiltUtc)
			{
				goneCandidates.Clear();
				removedLevels.Clear();
			}
			else
			{
				try { NoteRemovedLevels(display, incoming); }
				catch (Exception) { /* change tracking is an enhancement */ }
			}

			display = incoming;
			FillSetupLevels();
		}

		/// <summary>
		/// The logs around the replay time: the days the earlier zones and level changes look back over,
		/// up to two days ahead. Read again only when the replay leaves those two days (or on a click).
		/// </summary>
		private ReplayLog GetReplayLog(DateTime asOfUtc, bool forced)
		{
			int daysBack = Math.Max(Math.Max(1, EarlierLevelsDays), LevelTrackDays) + 1;
			string cacheKey = (DataSymbol ?? "_SPX") + "|" + daysBack.ToString(CultureInfo.InvariantCulture);

			lock (cacheLock)
			{
				ReplayLog have;

				if (!forced && replayLogs.TryGetValue(cacheKey, out have)
					&& asOfUtc >= have.FromUtc.AddDays(daysBack) && asOfUtc < have.ToUtc)
					return have;
			}

			DateTime fromUtc = asOfUtc.Date.AddDays(-daysBack);
			DateTime toUtc = asOfUtc.Date.AddDays(2);

			HistoryLogger logger = GetHistoryLogger();
			string candidatePath = CandidatePath();

			List<string> historyAll = logger.ArchivePathsFor(DataSymbol);
			historyAll.Add(logger.PathFor(DataSymbol));

			List<string> historyFiles = new List<string>();
			foreach (string p in historyAll)
				if (MonthOverlaps(p, fromUtc, toUtc))
					historyFiles.Add(p);

			List<string> candidateFiles = new List<string>();
			foreach (string p in CandidateArchivePaths(candidatePath))
				if (MonthOverlaps(p, fromUtc, toUtc))
					candidateFiles.Add(p);
			candidateFiles.Add(candidatePath);

			ReplayLog log = new ReplayLog
			{
				FromUtc = fromUtc,
				ToUtc = toUtc,
				History = ReadRows(historyFiles, fromUtc, toUtc),
				Candidates = ReadRows(candidateFiles, fromUtc, toUtc),
				LogStartsUtc = FirstRowUtc(historyAll)
			};

			log.Key = Stamp(fromUtc) + "/" + log.History.Length.ToString(CultureInfo.InvariantCulture)
				+ "/" + log.Candidates.Length.ToString(CultureInfo.InvariantCulture)
				+ "/" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);

			lock (cacheLock)
				replayLogs[cacheKey] = log;

			return log;
		}

		/// <summary>
		/// The levels drawn at the newest logged refresh at or before the replay time, with the flip.
		/// Static apart from settings; runs on a worker thread.
		/// </summary>
		private ReplayFrame BuildReplayFrame(ReplayLog log, DateTime asOfUtc, ReplayFrame previous, string[] ownHashes)
		{
			ReplayFrame frame = new ReplayFrame { AsOfUtc = asOfUtc, Log = log };
			string[] rows = log.History;
			int end = Bound(rows, asOfUtc, true);    // rows [0, end) are at or before the replay time

			if (end == 0)
				return frame;

			DateTime newest;

			if (!TryStamp(rows[end - 1], out newest))
				return frame;

			frame.LastLoggedUtc = newest;

			// NinjaTrader was not running (or nothing logged) for longer than the gap: nothing to draw.
			double gapMinutes = Math.Max(Math.Max(1, EarlierGapMinutes), 2 * Math.Max(1, RefreshMinutes) + 1);

			if ((asOfUtc - newest).TotalMinutes > gapMinutes)
				return frame;

			// Every chart logs the same refresh, seconds apart. Draw the first copy, so the levels do
			// not flicker between the charts' selections while the replay runs through them.
			TimeSpan sameRefresh = TimeSpan.FromSeconds(Math.Max(1, RefreshMinutes) * 30);
			DateTime refreshUtc = newest;

			for (int i = end - 2; i >= 0; i--)
			{
				DateTime t;

				if (!TryStamp(rows[i], out t))
					continue;

				if (newest - t >= sameRefresh)
					break;

				refreshUtc = t;
			}

			frame.RefreshUtc = refreshUtc;

			if (previous != null && previous.Snapshot != null && previous.RefreshUtc == refreshUtc)
			{
				frame.Snapshot = previous.Snapshot;
				frame.FlipEs = previous.FlipEs;
				return frame;
			}

			DisplaySnapshot snap = null;
			int a = Bound(rows, refreshUtc, false);
			int b = Bound(rows, refreshUtc, true);

			for (int i = a; i < b; i++)
			{
				DisplayLevel level = ReplayLevel(rows[i], refreshUtc, ref snap);

				if (level == null)
					continue;

				// Two charts logging the refresh in the same second wrote the same rows twice.
				bool copy = false;

				foreach (DisplayLevel l in snap.Levels)
					if (l.Label == level.Label && Math.Abs(l.SourcePriceSpx - level.SourcePriceSpx) < 0.01)
						copy = true;

				if (!copy)
					snap.Levels.Add(level);
			}

			if (snap == null)
				return frame;

			snap.Levels.Sort(delegate (DisplayLevel x, DisplayLevel y) { return x.DisplayedPriceEs.CompareTo(y.DisplayedPriceEs); });
			frame.Snapshot = snap;
			frame.FlipEs = ReplayFlip(log.Candidates, asOfUtc, refreshUtc, sameRefresh, gapMinutes, ownHashes, snap);

			return frame;
		}

		/// <summary>One history row as a drawn level; the first row of a refresh also makes the snapshot.</summary>
		private static DisplayLevel ReplayLevel(string line, DateTime refreshUtc, ref DisplaySnapshot snap)
		{
			string[] f = line.Split('\t');

			if (f.Length < 11)
				return null;

			double spx = ParseD(f[7]);
			double es = ParseD(f[8]);

			if (double.IsNaN(spx) || double.IsNaN(es) || es <= 0)
				return null;

			int mode;

			if (!int.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out mode))
				mode = (int)GammaCore.BasisMode.Unavailable;

			double basisPoints = ParseD(f[3]);
			double basisConfidence = ParseD(f[5]);
			double uncertainty = ParseD(f[6]);

			if (double.IsNaN(basisPoints)) basisPoints = es - spx;
			if (double.IsNaN(basisConfidence)) basisConfidence = 0;
			if (double.IsNaN(uncertainty)) uncertainty = 0;

			if (snap == null)
			{
				double spot = ParseD(f[1]);
				double reference = ParseD(f[2]);

				snap = new DisplaySnapshot
				{
					BuiltUtc = refreshUtc,
					UnderlyingSpx = double.IsNaN(spot) ? 0 : spot,
					ReferenceEs = double.IsNaN(reference) ? 0 : reference,
					DealerAssumption = "MARKET REPLAY: the levels as the history log recorded them; no option chain is read.",
					FreshnessNote = "history log refresh " + Stamp(refreshUtc) + " UTC",
					Basis = new BasisContext
					{
						Mode = (GammaCore.BasisMode)mode,
						BasisPoints = basisPoints,
						ConfidenceScore = basisConfidence,
						UncertaintyPoints = uncertainty
					}
				};
			}

			double strength = ParseD(f[10]);
			double displayConfidence = f.Length > 11 ? ParseD(f[11]) : double.NaN;
			int independent = 0, sessions = 0;

			if (f.Length > 12)
				int.TryParse(f[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out independent);

			if (f.Length > 14)
				int.TryParse(f[14], NumberStyles.Integer, CultureInfo.InvariantCulture, out sessions);

			// The band width is logged since 2026-12-04; before that the basis error bar stands in.
			double band = f.Length > 15 ? ParseD(f[15]) : double.NaN;

			if (double.IsNaN(band) || band < 0)
				band = uncertainty;

			DisplayLevel level = new DisplayLevel
			{
				SourcePriceSpx = spx,
				SourceCoreLowerSpx = spx,
				SourceCoreUpperSpx = spx,
				SourceZoneLowerSpx = spx,
				SourceZoneUpperSpx = spx,
				DisplayedPriceEs = es,
				BasisUsed = es - spx,
				BasisMode = (GammaCore.BasisMode)mode,
				BasisUncertaintyPoints = uncertainty,
				BasisConfidenceScore = basisConfidence,
				Basis = snap.Basis,
				Kind = KindFromLabel(f[9]),
				Label = f[9],
				LevelStrengthScore = double.IsNaN(strength) ? 0 : strength,
				DisplayConfidenceScore = double.IsNaN(displayConfidence) ? 0 : displayConfidence,
				CalculationConfidenceScore = double.IsNaN(displayConfidence) ? 0 : displayConfidence,
				IndependentEvidenceCount = independent,
				SessionsSeen = sessions,
				DistanceFromSpotEs = es - snap.ReferenceEs,
				MathematicalHalfWidth = band,
				DisplayedHalfWidth = band,
				WidenedByBasisUncertainty = band <= uncertainty
			};

			if (f.Length > 13 && f[13] != "-")
				level.IndependentPrimitiveBuckets.AddRange(f[13].Split('+'));

			return level;
		}

		/// <summary>
		/// The whole-chain flip at the replay time, in ES: the candidate log's named flip (these
		/// settings' line if there is one, else any), placed with the drawn refresh's basis. A drawn
		/// Gamma Flip row stands in before the candidate log began (18 Nov 2026). NaN = unknown.
		/// </summary>
		/// <remarks>
		/// "These settings" is either feed (<paramref name="ownHashes"/>, best first, 2026-12-12): the newest
		/// such line, unless a better feed logged within <see cref="SameRefreshAcrossFeeds"/> before it.
		/// </remarks>
		private static double ReplayFlip(string[] candidates, DateTime asOfUtc, DateTime refreshUtc, TimeSpan sameRefresh,
			double gapMinutes, string[] ownHashes, DisplaySnapshot snap)
		{
			string own = null, any = null;
			int ownRank = int.MaxValue;
			DateTime ownUtc = DateTime.MinValue;
			DateTime oldest = refreshUtc.AddMinutes(-gapMinutes);

			for (int i = Bound(candidates, asOfUtc, true) - 1; i >= 0 && ownRank > 0; i--)
			{
				DateTime t;

				if (!TryStamp(candidates[i], out t))
					continue;

				if (t < oldest || (own != null && ownUtc - t > SameRefreshAcrossFeeds))
					break;

				string[] f = candidates[i].Split('\t');

				if (f.Length < 3 || f[2].Trim().Length == 0)
					continue;   // an empty line is a bad Cboe file (logged before 2026-12-07)

				int rank = HashRank(f[1], ownHashes);

				if (rank >= 0 && rank < ownRank)
				{
					if (own == null)
						ownUtc = t;     // the newest of ours; a better feed may still replace it within the window
					own = f[2];
					ownRank = rank;
				}
				else if (rank < 0 && any == null)
					any = f[2];
			}

			string line = own ?? any;

			if (line != null)
			{
				foreach (string item in line.Split(';'))
				{
					string[] p = item.Split(':');

					if (p.Length >= 4 && p[1] == "3" && p[3] == "1")
					{
						double spx = ParseD(p[0]);

						if (!double.IsNaN(spx))
							return snap.Basis.ToFutures(spx);
					}
				}

				return double.NaN;    // that analysis found no crossing
			}

			foreach (DisplayLevel l in snap.Levels)
				if (l.Kind == DisplayLevelKind.GammaFlip)
					return l.DisplayedPriceEs;

			return double.NaN;
		}

		/// <summary>The status line in replay: which logged refresh is drawn, and when nothing is, why.</summary>
		private string ReplayStatusText(bool full, out bool warning)
		{
			warning = false;

			if (!EnableGammaLevels)
				return full ? "Gamma levels: off" : null;

			ReplayFrame frame = replayFrame;
			string error = lastError;

			if (frame == null)
			{
				if (error != null)
				{
					warning = true;
					return "Gamma levels REPLAY: cannot read the level log - " + Shorten(error, 90);
				}

				return "Gamma levels REPLAY: reading the level log...";
			}

			TimeZoneInfo zone = BarZone();
			DateTime now = frame.AsOfUtc;
			DisplaySnapshot snap = frame.Snapshot;

			if (snap == null)
			{
				warning = true;

				if (frame.LastLoggedUtc != DateTime.MinValue)
					return "Gamma levels REPLAY: no levels logged since " + ClockText(frame.LastLoggedUtc, now, zone, true)
						+ " (NinjaTrader not running, or Log level history off)";

				string starts = frame.Log == null || frame.Log.LogStartsUtc == DateTime.MinValue ? "nothing logged yet"
					: "the log starts " + DateText(frame.Log.LogStartsUtc, zone);

				return "Gamma levels REPLAY: no levels logged before this time - " + starts;
			}

			StringBuilder sb = new StringBuilder(192);
			double age = Math.Max(0, (now - frame.RefreshUtc).TotalMinutes);

			sb.Append("Gamma levels REPLAY - as logged ").Append(ClockText(frame.RefreshUtc, now, zone, true));

			if (age >= 1)
				sb.Append(" (").Append(AgeText(age)).Append(" ago)");

			string changed = null;

			try { changed = LastChangeText(now, zone); }
			catch (Exception) { changed = null; }

			if (!string.IsNullOrEmpty(changed))
				sb.Append("  |  ").Append(changed);

			if (full)
			{
				double tick = TickSizeOrDefault();

				if (snap.UnderlyingSpx > 0)
					sb.Append("  |  SPX ").Append(snap.UnderlyingSpx.ToString("F2", CultureInfo.InvariantCulture));

				if (!double.IsNaN(frame.FlipEs))
					sb.Append("  |  flip ").Append(PriceText(frame.FlipEs, snap.Basis != null ? snap.Basis.UncertaintyPoints : 0, tick));

				if (snap.Basis != null)
				{
					// The log keeps the basis mode but not when a carried basis was measured.
					if (snap.Basis.Mode == GammaCore.BasisMode.Anchored)
						sb.Append("  |  basis ").Append(snap.Basis.BasisPoints.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture))
							.Append(" carried +/-").Append(snap.Basis.UncertaintyPoints.ToString("F1", CultureInfo.InvariantCulture));
					else
						sb.Append("  |  ").Append(BasisText(snap.Basis, now, zone));
				}
			}

			if (error != null)
			{
				warning = true;
				sb.Append("  |  last read failed: ").Append(Shorten(error, 70));
			}

			return sb.ToString();
		}

		private static string DateText(DateTime utc, TimeZoneInfo zone)
		{
			try { return TimeZoneInfo.ConvertTimeFromUtc(utc, zone).ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture); }
			catch (Exception) { return utc.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture); }
		}

		// ---- Log rows: every row starts with its UTC stamp, yyyyMMddTHHmmss ----

		private static string Stamp(DateTime utc)
		{
			return utc.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
		}

		private static bool TryStamp(string line, out DateTime utc)
		{
			utc = DateTime.MinValue;

			if (line == null || line.Length < 15 || !char.IsDigit(line[0])
				|| !DateTime.TryParseExact(line.Substring(0, 15), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
					DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc))
				return false;

			utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
			return true;
		}

		/// <summary>In rows sorted by stamp: the first stamped after t (after), else the first at or after t.</summary>
		private static int Bound(string[] rows, DateTime t, bool after)
		{
			string key = Stamp(t);
			int lo = 0, hi = rows.Length;

			while (lo < hi)
			{
				int mid = (lo + hi) / 2;
				int c = string.CompareOrdinal(rows[mid], 0, key, 0, 15);

				if (after ? c > 0 : c >= 0)
					hi = mid;
				else
					lo = mid + 1;
			}

			return lo;
		}

		/// <summary>The rows stamped within [fromUtc, toUtc] as one text, the way the log builders read a file.</summary>
		private static string Slice(string[] rows, DateTime fromUtc, DateTime toUtc)
		{
			int a = Bound(rows, fromUtc, false);
			int b = Bound(rows, toUtc, true);

			if (b <= a)
				return "";

			StringBuilder sb = new StringBuilder((b - a) * 160);

			for (int i = a; i < b; i++)
				sb.Append(rows[i]).Append('\n');

			return sb.ToString();
		}

		/// <summary>The rows of these files stamped within [fromUtc, toUtc], in time order.</summary>
		private static string[] ReadRows(List<string> files, DateTime fromUtc, DateTime toUtc)
		{
			string from = Stamp(fromUtc);
			string to = Stamp(toUtc);
			List<string> rows = new List<string>();
			bool sorted = true;

			foreach (string file in files)
			{
				if (!System.IO.File.Exists(file))
					continue;

				foreach (string raw in ReadShared(file).Split('\n'))
				{
					string line = raw.TrimEnd('\r');

					if (line.Length < 16 || !char.IsDigit(line[0])
						|| string.CompareOrdinal(line, 0, from, 0, 15) < 0
						|| string.CompareOrdinal(line, 0, to, 0, 15) > 0)
						continue;

					if (rows.Count > 0 && string.CompareOrdinal(rows[rows.Count - 1], 0, line, 0, 15) > 0)
						sorted = false;

					rows.Add(line);
				}
			}

			if (!sorted)
				rows.Sort(delegate (string x, string y) { return string.CompareOrdinal(x, 0, y, 0, 15); });

			return rows.ToArray();
		}

		/// <summary>The stamp of the first row in the first of these files that has one.</summary>
		private static DateTime FirstRowUtc(List<string> files)
		{
			foreach (string file in files)
			{
				try
				{
					if (!System.IO.File.Exists(file))
						continue;

					using (System.IO.FileStream fs = new System.IO.FileStream(file, System.IO.FileMode.Open,
						System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
					using (System.IO.StreamReader reader = new System.IO.StreamReader(fs, Encoding.UTF8))
					{
						string line;
						DateTime t;

						while ((line = reader.ReadLine()) != null)
							if (TryStamp(line, out t))
								return t;
					}
				}
				catch (Exception)
				{
					// Unreadable: try the next.
				}
			}

			return DateTime.MinValue;
		}

		/// <summary>False only for a monthly archive (name ending -yyyy-MM.tsv) wholly outside [fromUtc, toUtc].</summary>
		private static bool MonthOverlaps(string path, DateTime fromUtc, DateTime toUtc)
		{
			string name = System.IO.Path.GetFileNameWithoutExtension(path);
			DateTime month;

			if (name.Length < 8 || name[name.Length - 8] != '-'
				|| !DateTime.TryParseExact(name.Substring(name.Length - 7), "yyyy-MM", CultureInfo.InvariantCulture,
					DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out month))
				return true;

			DateTime start = new DateTime(month.Year, month.Month, 1, 0, 0, 0, DateTimeKind.Utc);
			return start.AddMonths(1) > fromUtc && start <= toUtc;
		}

		#endregion

		#region Regime and setups

		/// <summary>Which side of the primary flip price is on, in ES space.</summary>
		private GammaRegime ClassifyRegime(double price, out double distance)
		{
			distance = double.NaN;

			DisplaySnapshot snap = display;

			// Market Replay: the flip logged at the replay time (the candidate log), no analysis.
			if (replayMode)
			{
				ReplayFrame frame = replayFrame;

				if (frame == null || frame.Snapshot == null || double.IsNaN(frame.FlipEs))
					return GammaRegime.Unknown;

				distance = price - frame.FlipEs;
				double replayBuffer = Math.Max(6.0, frame.Snapshot.Basis != null ? frame.Snapshot.Basis.UncertaintyPoints * 2.0 : 0);

				return Math.Abs(distance) <= replayBuffer ? GammaRegime.Neutral
					: distance > 0 ? GammaRegime.Positive
					: GammaRegime.Negative;
			}

			if (snap == null || analysis == null || analysis.ZeroGamma == null)
				return GammaRegime.Unknown;

			if (!analysis.ZeroGamma.HasCrossing)
				return analysis.ZeroGamma.NetGammaAtReference > 0 ? GammaRegime.Positive
					: analysis.ZeroGamma.NetGammaAtReference < 0 ? GammaRegime.Negative
					: GammaRegime.Unknown;

			double flipEs = snap.Basis.ToFutures(analysis.ZeroGamma.Primary.Price);
			distance = price - flipEs;

			// The neutral band is the basis error bar plus a floor: inside it a tick either way
			// changes the answer, so there is no regime to trade.
			double buffer = Math.Max(6.0, snap.Basis.UncertaintyPoints * 2.0);

			return Math.Abs(distance) <= buffer ? GammaRegime.Neutral
				: distance > 0 ? GammaRegime.Positive
				: GammaRegime.Negative;
		}

		private void EvaluateRegimeBar()
		{
			double distance;
			GammaRegime regime = ClassifyRegime(Close[0], out distance);

			if (regime == GammaRegime.Unknown)
				return;

			if (!regimeSeeded)
			{
				// Seeded silently, so loading the indicator mid-session is not itself an alert.
				lastAlertedRegime = regime;
				regimeSeeded = true;
				return;
			}

			if (regime == lastAlertedRegime)
			{
				pendingRegime = GammaRegime.Unknown;
				pendingRegimeBars = 0;
				return;
			}

			if (regime != pendingRegime)
			{
				pendingRegime = regime;
				pendingRegimeBars = 1;
			}
			else
			{
				pendingRegimeBars++;
			}

			if (pendingRegimeBars < Math.Max(1, RegimeConfirmBars))
				return;

			string message = string.Format(CultureInfo.InvariantCulture,
				"{0}: gamma regime now {1} (was {2}) at {3:F2}",
				Instrument != null ? Instrument.FullName : "ES", regime, lastAlertedRegime, Close[0]);

			Alert("GammaRegime", Priority.Medium, message,
				NinjaTrader.Core.Globals.InstallDir + @"\sounds\" + RegimeAlertSound,
				60, Brushes.Black, Brushes.Gold);

			lastAlertedRegime = regime;
			pendingRegime = GammaRegime.Unknown;
			pendingRegimeBars = 0;
		}

		/// <summary>
		/// Alerts once when the levels themselves change: the status line's <c>levels changed</c>
		/// text, so the alert and the chart always say the same thing (2026-12-08).
		/// </summary>
		/// <remarks>
		/// Seeded silently, like the regime alert, so loading the chart is not itself an alert. Only
		/// changes from the last 15 minutes alert: an older one surfacing after a reload is not news.
		/// </remarks>
		private void EvaluateLevelChangeAlert()
		{
			DateTime nowUtc = DateTime.UtcNow;
			string text = LastChangeText(nowUtc, BarZone());

			if (string.IsNullOrEmpty(text) || !text.StartsWith("levels changed", StringComparison.Ordinal))
			{
				changeSeeded = changeSeeded || text != null;
				return;
			}

			// Without the "(tracking since ...)" tail, which moves on its own.
			int cut = text.IndexOf(" (tracking", StringComparison.Ordinal);
			string what = cut > 0 ? text.Substring(0, cut) : text;

			if (!changeSeeded)
			{
				lastAlertedChange = what;
				changeSeeded = true;
				return;
			}

			if (what == lastAlertedChange)
				return;

			lastAlertedChange = what;

			LevelChange[] changes = levelChanges;
			bool recent = removedLevels.Exists(r => nowUtc - r.GoneUtc <= TimeSpan.FromMinutes(15));

			if (changes != null)
				foreach (LevelChange c in changes)
					if (!c.Before && nowUtc - c.SinceUtc <= TimeSpan.FromMinutes(15))
						recent = true;

			if (!recent)
				return;

			Alert("GammaLevelChange", Priority.Medium,
				(Instrument != null ? Instrument.FullName : "ES") + ": " + what,
				NinjaTrader.Core.Globals.InstallDir + @"\sounds\" + LevelChangeAlertSound,
				60, Brushes.Black, Brushes.LightSkyBlue);
		}

		/// <summary>Rebuilds the levels the setup engine watches, already in ES space.</summary>
		private void FillSetupLevels()
		{
			setupLevels.Clear();

			if (display == null)
				return;

			foreach (DisplayLevel level in display.Levels)
				setupLevels.Add(new SetupLevel(level.DisplayedPriceEs, level.Label));
		}

		private int SetupWarmupBars()
		{
			return Math.Max(AtrPeriod, Math.Max(OscillatorPeriod, PivotLeftBars + PivotRightBars)) + 5;
		}

		private void ResetSetupState()
		{
			setupLevels.Clear();
			lastLowBar = -1;
			lastHighBar = -1;
			memSupportBar = -1;
			memResistBar = -1;
			lastSetupBar = int.MinValue / 2;
			setupBackfillDone = false;
			regimeSeeded = false;
			lastAlertedRegime = GammaRegime.Unknown;
			pendingRegime = GammaRegime.Unknown;
			pendingRegimeBars = 0;
		}

		private void BackfillSetups()
		{
			setupBackfillDone = true;

			int start = Math.Min(SetupBackfillBars, CurrentBar - SetupWarmupBars() - 2);

			for (int shift = start; shift >= 1; shift--)
				EvaluateSetupBar(shift, false);
		}

		/// <summary>
		/// A level touch, an oscillator divergence and the gamma regime all agreeing.
		/// </summary>
		/// <remarks>
		/// A level crossing is a poor trigger on its own: by the time price closes through a wall
		/// the rejection worth trading has already failed. The three-way agreement is what makes
		/// this fire a handful of times a week rather than several times a day.
		/// </remarks>
		private void EvaluateSetupBar(int shift, bool live)
		{
			if (CurrentBar < SetupWarmupBars() + shift + 2 || setupLevels.Count == 0)
				return;

			int pivotShift = shift + PivotRightBars;

			if (CurrentBar < pivotShift + PivotLeftBars + 1)
				return;

			UpdateTouchMemory(shift, CurrentBar - shift);

			if (CurrentBar - shift - lastSetupBar < Math.Max(1, SetupCooldownBars))
				return;

			double atr = atrIndicator[shift];

			if (atr <= 0)
				return;

			double band = atr * TouchAtrMultiple;

			// Bullish: a pivot low, a higher oscillator low against a lower price low, near support.
			if (IsPivotLow(pivotShift))
			{
				double price = Low[pivotShift];
				double osc = OscValue(pivotShift);

				if (lastLowBar >= 0
					&& CurrentBar - pivotShift - lastLowBar <= MaxBarsBetweenPivots
					&& price < lastLowPrice && osc > lastLowOsc
					&& memSupportBar >= 0
					&& CurrentBar - shift - memSupportBar <= TouchWindowBars
					&& Math.Abs(price - memSupportPrice) <= band)
				{
					double distance;
					GammaRegime regime = ClassifyRegime(Close[shift], out distance);

					bool allowed = !RespectGammaRegime || regime == GammaRegime.Positive;

					if (allowed)
						FireSetup(shift, true, memSupportName, live);
				}

				lastLowPrice = price;
				lastLowOsc = osc;
				lastLowBar = CurrentBar - pivotShift;
			}

			if (IsPivotHigh(pivotShift))
			{
				double price = High[pivotShift];
				double osc = OscValue(pivotShift);

				if (lastHighBar >= 0
					&& CurrentBar - pivotShift - lastHighBar <= MaxBarsBetweenPivots
					&& price > lastHighPrice && osc < lastHighOsc
					&& memResistBar >= 0
					&& CurrentBar - shift - memResistBar <= TouchWindowBars
					&& Math.Abs(price - memResistPrice) <= band)
				{
					double distance;
					GammaRegime regime = ClassifyRegime(Close[shift], out distance);

					bool allowed = !RespectGammaRegime || regime == GammaRegime.Positive;

					if (allowed)
						FireSetup(shift, false, memResistName, live);
				}

				lastHighPrice = price;
				lastHighOsc = osc;
				lastHighBar = CurrentBar - pivotShift;
			}
		}

		private void FireSetup(int shift, bool isLong, string levelName, bool live)
		{
			lastSetupBar = CurrentBar - shift;

			if (ShowSetupMarkers)
				Draw.ArrowUp(this, "GammaSetup" + lastSetupBar, true, shift,
					isLong ? Low[shift] - TickSize * 8 : High[shift] + TickSize * 8,
					isLong ? SupportBrush : ResistanceBrush);

			if (!live)
				return;

			string message = string.Format(CultureInfo.InvariantCulture,
				"Gamma Levels {0} at {1} ({2:F2})", isLong ? "LONG" : "SHORT", levelName, Close[shift]);

			Alert("GammaSetup", Priority.High, message,
				NinjaTrader.Core.Globals.InstallDir + @"\sounds\" + SetupAlertSound,
				30, Brushes.Black, isLong ? Brushes.LimeGreen : Brushes.Crimson);
		}

		private void UpdateTouchMemory(int shift, int absBar)
		{
			double atr = atrIndicator[shift];

			if (atr <= 0)
				return;

			double band = atr * TouchAtrMultiple;

			foreach (SetupLevel level in setupLevels)
			{
				if (Low[shift] <= level.Price + band && level.Price < Close[shift])
				{
					memSupportPrice = level.Price;
					memSupportName = level.Name;
					memSupportBar = absBar;
				}

				if (High[shift] >= level.Price - band && level.Price > Close[shift])
				{
					memResistPrice = level.Price;
					memResistName = level.Name;
					memResistBar = absBar;
				}
			}
		}

		private bool IsPivotLow(int index)
		{
			double value = Low[index];

			for (int i = 1; i <= PivotLeftBars; i++)
				if (index + i > CurrentBar || Low[index + i] <= value)
					return false;

			for (int i = 1; i <= PivotRightBars; i++)
				if (index - i < 0 || Low[index - i] <= value)
					return false;

			return true;
		}

		private bool IsPivotHigh(int index)
		{
			double value = High[index];

			for (int i = 1; i <= PivotLeftBars; i++)
				if (index + i > CurrentBar || High[index + i] >= value)
					return false;

			for (int i = 1; i <= PivotRightBars; i++)
				if (index - i < 0 || High[index - i] >= value)
					return false;

			return true;
		}

		private double OscValue(int barsAgo)
		{
			switch (SetupOscillator)
			{
				case GammaSetupOscillator.Cci: return cciIndicator[barsAgo];
				case GammaSetupOscillator.MacdHistogram: return macdIndicator.Diff[barsAgo];
				default: return rsiIndicator[barsAgo];
			}
		}

		#endregion

		#region Properties

		// ================= 1. General =========================================

		[NinjaScriptProperty]
		[Display(Name = "Enable gamma levels", Order = 1, GroupName = "1. General",
			Description = "Master switch. Off leaves the setup engine and alerts running without drawing levels.")]
		public bool EnableGammaLevels { get; set; }

		[Display(Name = "Cboe symbol", Order = 2, GroupName = "1. General",
			Description = "_SPX for S&P 500 (use with ES/MES), _NDX for Nasdaq 100 (NQ/MNQ). Schwab is asked for the same index ($SPX, $NDX).")]
		public string DataSymbol { get; set; }

		[Range(1, 60)]
		[Display(Name = "Refresh (minutes)", Order = 3, GroupName = "1. General",
			Description = "How often the chain is re-downloaded. Cboe's file is 15 minutes delayed, so under 5 adds little there; Schwab's is real time.")]
		public int RefreshMinutes { get; set; }

		[Display(Name = "Data source", Order = 5, GroupName = "1. General",
			Description = "Where the option chain comes from. SchwabThenCboe: your Schwab account when logged in (real time), Cboe's public delayed file otherwise. "
				+ "Log in to Schwab with tools\\SchwabLogin.bat in the Gamma Levels Indicator folder; it lasts 7 days.")]
		public GammaDataSource DataSource { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Expirations", Order = 4, GroupName = "1. General",
			Description = "Which expiration buckets to analyse. Standard covers 0-21 DTE with four independent buckets.")]
		public GammaExpiryPreset ExpiryPreset { get; set; }

		// ================= 2. Display =========================================

		[Range(0, 100)]
		[Display(Name = "Minimum strength", Order = 1, GroupName = "2. Display",
			Description = "Levels below this structural strength are not drawn. 60 leaves roughly eight on a typical chain. Not an empirically validated threshold.")]
		public double MinimumStrength { get; set; }

		[Range(0, 10)]
		[Display(Name = "Max levels above", Order = 2, GroupName = "2. Display")]
		public int MaxLevelsAbove { get; set; }

		[Range(0, 10)]
		[Display(Name = "Max levels below", Order = 3, GroupName = "2. Display")]
		public int MaxLevelsBelow { get; set; }

		[Range(0, 30)]
		[Display(Name = "Keep shown levels (points)", Order = 4, GroupName = "2. Display",
			Description = "Stops levels blinking on and off. A level already on the chart stays until its strength falls this many points under Minimum strength, and a new level must beat it by more than this to take its place. 0 = off.")]
		public double KeepShownMargin { get; set; }

		[Display(Name = "Show core zones", Order = 5, GroupName = "2. Display",
			Description = "Shade the region a level actually occupies. The band widens when basis uncertainty exceeds the mathematical core.")]
		public bool ShowCoreZones { get; set; }

		[Display(Name = "Show gamma flip", Order = 6, GroupName = "2. Display")]
		public bool ShowGammaFlip { get; set; }

		[Display(Name = "Show call/put walls", Order = 7, GroupName = "2. Display")]
		public bool ShowWalls { get; set; }

		[Display(Name = "Show labels", Order = 8, GroupName = "2. Display")]
		public bool ShowLabels { get; set; }

		[Display(Name = "Show confidence in label", Order = 9, GroupName = "2. Display",
			Description = "Append C## to each label: how much to trust the placement, as opposed to the structure.")]
		public bool ShowConfidenceInLabel { get; set; }

		[Display(Name = "Show status line", Order = 10, GroupName = "2. Display",
			Description = "Bottom left: when the levels were last updated, the SPX quote they were built from, and the basis used to place them.")]
		public bool ShowStatus { get; set; }

		[Display(Name = "Show last update time", Order = 14, GroupName = "2. Display",
			Description = "Show when the levels were last updated even with the status line off. Turns the warning colour when updates stop arriving.")]
		public bool ShowUpdateTime { get; set; }

		[Range(0, 1000)]
		[Display(Name = "Labels: distance from right edge (pixels)", Order = 15, GroupName = "2. Display",
			Description = "How far left of the chart's right edge the level labels end. 125 keeps them clear of labels other indicators draw at the edge (session highs and lows). 8 puts them at the edge.")]
		public int LabelRightMargin { get; set; }

		[Display(Name = "Stronger levels drawn thicker", Order = 16, GroupName = "2. Display",
			Description = "Line width, line opacity and band shading follow each level's strength: the weakest level drawn is thin and faint, strength 100 is the full width. The flip and the walls are not scored and are drawn at full weight. Off = every line the same.")]
		public bool ScaleByStrength { get; set; }

		[Range(1.0, 8.0)]
		[Display(Name = "Strongest line width (pixels)", Order = 17, GroupName = "2. Display",
			Description = "Line width of a strength-100 level when Stronger levels drawn thicker is on. Dashed lines (basis not measured live) are a quarter thinner.")]
		public double StrongestLineWidth { get; set; }

		[Display(Name = "Labels: show when each level appeared", Order = 18, GroupName = "2. Display",
			Description = "Adds to each label the time the level appeared or last moved to another strike (Put Wall 7318 [83] · 13:05), from the level history log of every chart. A level already there when tracking began has no time; the status line says when tracking began. A level stays the same level while its SPX price stays within Same level if within, even when its name changes as price crosses it; a change of the basis is not a change. Needs Log level history on, on at least one chart.")]
		public bool ShowLevelSince { get; set; }

		[Range(0, 1440)]
		[Display(Name = "Mark new and moved levels for (minutes)", Order = 19, GroupName = "2. Display",
			Description = "A level that appeared, or moved to another strike, within this many minutes is labelled NEW or MOVED (with the price it moved from) and boxed. The status line says when the levels last changed and what changed. 0 = no marking.")]
		public int MarkChangesMinutes { get; set; }

		[Display(Name = "Show update-now button", Order = 20, GroupName = "2. Display",
			Description = "Adds a button to the chart toolbar that downloads Cboe's option chain again and rebuilds the levels now, instead of waiting for the next automatic refresh. The automatic cycle restarts from the click.")]
		public bool ShowRefreshButton { get; set; }

		[Range(0, 20)]
		[Display(Name = "Switch side after (points)", Order = 21, GroupName = "2. Display",
			Description = "A level keeps its name, colour and place among the levels above or below price until price is at least this many points through it at a refresh. A quick poke through a Put Wall no longer turns it into a red Put Cluster, or pushes it off the chart, until the next refresh. 0 = the side follows price exactly.")]
		public double SideSwitchPoints { get; set; }

		[Range(0, 1440)]
		[Display(Name = "Labels: mark tests for (minutes)", Order = 22, GroupName = "2. Display",
			Description = "Adds to a level's label when price went through it and came back (Put Wall 7208 [64] · back above 10:42), or is through it now (· through 10:40), from this chart's 1-minute bars over the last this-many minutes. Information only: a reclaim by itself has not shown an edge in the studies. 0 = off.")]
		public int MarkTestsMinutes { get; set; }

		[Range(0.25, 20)]
		[Display(Name = "Labels: a test goes through by (points)", Order = 23, GroupName = "2. Display",
			Description = "How far past a level price must trade for it to count as a test. Smaller pokes are ignored.")]
		public double TestThroughPoints { get; set; }

		[Display(Name = "Show diagnostics", Order = 11, GroupName = "2. Display",
			Description = "Full audit panel: basis provenance, evidence, score components, and what was not drawn and why.")]
		public bool ShowDiagnostics { get; set; }

		[Range(0, 100)]
		[Display(Name = "Zone opacity", Order = 12, GroupName = "2. Display")]
		public int ZoneOpacity { get; set; }

		[Range(6, 24)]
		[Display(Name = "Font size", Order = 13, GroupName = "2. Display")]
		public int LabelFontSize { get; set; }

		// ================= 3. Basis ===========================================

		[NinjaScriptProperty]
		[Display(Name = "Basis mode", Order = 1, GroupName = "3. Basis",
			Description = "How SPX levels are translated onto the futures chart. Automatic measures when possible, anchors when the cash session is closed, and falls back to cost of carry.")]
		public GammaBasisPreference BasisPreference { get; set; }

		[Display(Name = "Manual basis (points)", Order = 2, GroupName = "3. Basis",
			Description = "Used only when basis mode is Manual.")]
		public double ManualBasis { get; set; }

		[Range(1, 10080)]
		[Display(Name = "Max basis age (minutes)", Order = 3, GroupName = "3. Basis",
			Description = "How long a measured basis may be carried forward. Its error bar widens the whole time.")]
		public int MaximumBasisAgeMinutes { get; set; }

		[Range(0, 240)]
		[Display(Name = "Smooth measured basis over (minutes)", Order = 4, GroupName = "3. Basis",
			Description = "Place the levels with the median of this session's live basis measurements over this many minutes, instead of the latest single measurement. One measurement is several points noisier than the basis itself, which moved every level on every refresh. 0 = use each raw measurement.")]
		public int BasisSmoothingMinutes { get; set; }

		[Display(Name = "Overnight: centre the levels on the futures", Order = 5, GroupName = "3. Basis",
			Description = "Outside the cash session SPX does not trade, so the option chain's price is the close. On: the levels are worked out at the futures price minus the basis instead, so the strike gammas, the regime and the strengths follow the market overnight (open interest itself only updates once a day). Off: overnight levels describe the close, as before 2026-12-15.")]
		public bool CenterOvernightOnFutures { get; set; }

		// ================= 4. History =========================================

		[Display(Name = "Enable persistence", Order = 1, GroupName = "4. History",
			Description = "Track structural regions across sessions in bounded local storage.")]
		public bool EnablePersistence { get; set; }

		[Display(Name = "Log level history", Order = 2, GroupName = "4. History",
			Description = "Append a lightweight record of each drawn level, so it can later be shown a level existed before price reached it. Never writes option chains.")]
		public bool EnableHistoryLog { get; set; }

		[Display(Name = "Show earlier levels", Order = 3, GroupName = "4. History",
			Description = "Draw where each level was earlier, as zones over time, from the level history log. Needs Log level history on this or another GammaLevels chart.")]
		public bool ShowEarlierLevels { get; set; }

		[Range(1, 14)]
		[Display(Name = "Earlier levels: days back", Order = 4, GroupName = "4. History",
			Description = "How far back to draw earlier levels. The current log keeps roughly the last week; older rows are archived by month for Market Replay.")]
		public int EarlierLevelsDays { get; set; }

		[Range(5, 100)]
		[Display(Name = "Earlier levels: opacity (%)", Order = 5, GroupName = "4. History",
			Description = "How strongly earlier levels are drawn; the current levels are always full strength.")]
		public int EarlierLevelsOpacity { get; set; }

		[Range(0, 240)]
		[Display(Name = "Hide earlier levels shorter than (minutes)", Order = 6, GroupName = "4. History",
			Description = "An earlier level that lasted less than this (e.g. shown for a single refresh) is not drawn. 0 = draw them all.")]
		public int EarlierMinMinutes { get; set; }

		[Display(Name = "Earlier levels at their average price", Order = 7, GroupName = "4. History",
			Description = "One flat line per earlier level at its time-weighted average price, instead of steps that follow every move. Calmer; hides the basis drift.")]
		public bool EarlierAtAveragePrice { get; set; }

		[Display(Name = "Labels on earlier levels", Order = 8, GroupName = "4. History",
			Description = "One label per earlier level (name and strength when it appeared) at the start of its line, where it fits without overlapping a stronger one. Uses Show labels.")]
		public bool EarlierLevelLabels { get; set; }

		[Display(Name = "Current levels start where they appeared", Order = 9, GroupName = "4. History",
			Description = "Each current level starts at the refresh it reached its price. Off = across the whole chart, as before. Needs Show earlier levels.")]
		public bool CurrentLevelsFromStart { get; set; }

		[Range(0.25, 10.0)]
		[Display(Name = "Earlier levels: new step when moved (points)", Order = 10, GroupName = "4. History",
			Description = "A level starts a new step only when its futures price moved at least this far; smaller moves (the basis is re-measured every refresh) keep the step where it was.")]
		public double EarlierMovePoints { get; set; }

		[Display(Name = "Join earlier steps", Order = 11, GroupName = "4. History",
			Description = "A short upright line where a level moved from one step to the next, so each level reads as one line.")]
		public bool JoinEarlierSteps { get; set; }

		[Range(0.25, 25.0)]
		[Display(Name = "Same level if within (SPX points)", Order = 12, GroupName = "4. History",
			Description = "How far a level's SPX price may move between refreshes and still count as the same level.")]
		public double SameLevelWithinSpx { get; set; }

		[Range(10, 720)]
		[Display(Name = "End levels after a log gap of (minutes)", Order = 13, GroupName = "4. History",
			Description = "A gap in the log longer than this (NinjaTrader closed) ends every level one refresh after its last record.")]
		public int EarlierGapMinutes { get; set; }

		[Display(Name = "Earlier levels as zones", Order = 14, GroupName = "4. History",
			Description = "Each earlier level is a shaded box over the price range it moved through, with a faint line at its average price. Off = steps (or one line at the average price).")]
		public bool EarlierAsZones { get; set; }

		[Range(1.0, 50.0)]
		[Display(Name = "Earlier zones: max height (points)", Order = 15, GroupName = "4. History",
			Description = "A zone grows while the level stays within this range; a bigger move starts a new zone. The basis swings levels about +-4 points during RTH.")]
		public double EarlierZoneMaxPoints { get; set; }

		[Display(Name = "Current levels start at the 09:30 ET open", Order = 16, GroupName = "4. History",
			Description = "Every current level starts at today's cash open (before 09:30, the previous weekday's), whenever it appeared. Overrides Current levels start where they appeared.")]
		public bool CurrentLevelsFromRthOpen { get; set; }

		[Range(0, 500)]
		[Display(Name = "Hide earlier zones narrower than (pixels)", Order = 17, GroupName = "4. History",
			Description = "An earlier zone narrower than this on screen is not drawn; it appears when the chart is zoomed in. Stops a chart of several days being sprinkled with specks. 0 = draw them all. Zones of current levels are always drawn.")]
		public int EarlierMinPixels { get; set; }

		[Display(Name = "Market Replay: levels from the log", Order = 18, GroupName = "4. History",
			Description = "Connected to Market Replay (Playback), draw the levels this indicator logged at the replay time instead of downloading today's chain, which has no history. Needs Log level history to have been on at that time; rows older than about a week were deleted before 2026-12-04, so replay reaches back to 25 Nov 2026.")]
		public bool ReplayFromLog { get; set; }

		[Display(Name = "Save the option chain every (minutes, 0 = off)", Order = 19, GroupName = "4. History",
			Description = "Keeps a gzipped copy of the option chain the levels came from (Cboe's file, or Schwab's as _SPX_HHmm.schwab.json.gz) during regular hours, one per this many minutes, in %LOCALAPPDATA%\\GammaLevels\\chains\\. Neither keeps history, so these copies are the only way to rebuild or re-test past levels (tools\\HistoricalReplay). About 1-2 MB each: 30 minutes is about 15-25 MB a day.")]
		public int ArchiveChainMinutes { get; set; }

		// ================= 5. Colours =========================================

		[XmlIgnore]
		[Display(Name = "Support (levels below price)", Order = 1, GroupName = "5. Colours",
			Description = "Every level below price at its refresh: where to look for longs. By side of price, not by put or call: a Call Cluster below price is drawn in this colour too.")]
		public Brush SupportBrush { get; set; }

		[Browsable(false)]
		public string SupportBrushSerialize
		{
			get { return Serialize.BrushToString(SupportBrush); }
			set { SupportBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Resistance (levels above price)", Order = 2, GroupName = "5. Colours",
			Description = "Every level above price at its refresh: where to look for shorts. By side of price, not by put or call: a Put Cluster above price (old support, now overhead) is drawn in this colour too.")]
		public Brush ResistanceBrush { get; set; }

		[Browsable(false)]
		public string ResistanceBrushSerialize
		{
			get { return Serialize.BrushToString(ResistanceBrush); }
			set { ResistanceBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Gamma flip / transition", Order = 3, GroupName = "5. Colours",
			Description = "The Gamma Flip and a Gamma Transition region (one holding the flip), on either side of price: a regime boundary, not a long or short level.")]
		public Brush FlipBrush { get; set; }

		[Browsable(false)]
		public string FlipBrushSerialize
		{
			get { return Serialize.BrushToString(FlipBrush); }
			set { FlipBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Side unknown", Order = 4, GroupName = "5. Colours",
			Description = "An earlier level whose log row has no chart price to tell its side (not expected). Mixed Gamma levels now take the support or resistance colour like the rest.")]
		public Brush NeutralBrush { get; set; }

		[Browsable(false)]
		public string NeutralBrushSerialize
		{
			get { return Serialize.BrushToString(NeutralBrush); }
			set { NeutralBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Status text", Order = 5, GroupName = "5. Colours")]
		public Brush StatusBrush { get; set; }

		[Browsable(false)]
		public string StatusBrushSerialize
		{
			get { return Serialize.BrushToString(StatusBrush); }
			set { StatusBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Warning text", Order = 6, GroupName = "5. Colours")]
		public Brush WarningBrush { get; set; }

		[Browsable(false)]
		public string WarningBrushSerialize
		{
			get { return Serialize.BrushToString(WarningBrush); }
			set { WarningBrush = Serialize.StringToBrush(value); }
		}

		// ================= 6. Setups ==========================================

		[Display(Name = "Enable trade setups", Order = 1, GroupName = "6. Setups",
			Description = "Alert when a level touch, an oscillator divergence and the gamma regime all agree.")]
		public bool EnableSetups { get; set; }

		[Display(Name = "Touch band (x ATR)", Order = 2, GroupName = "6. Setups")]
		public double TouchAtrMultiple { get; set; }

		[Display(Name = "Touch within (bars)", Order = 3, GroupName = "6. Setups")]
		public int TouchWindowBars { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Divergence oscillator", Order = 4, GroupName = "6. Setups")]
		public GammaSetupOscillator SetupOscillator { get; set; }

		[Range(2, 200)]
		[Display(Name = "Oscillator period", Order = 5, GroupName = "6. Setups")]
		public int OscillatorPeriod { get; set; }

		[Range(1, 50)]
		[Display(Name = "Pivot left bars", Order = 6, GroupName = "6. Setups")]
		public int PivotLeftBars { get; set; }

		[Range(1, 50)]
		[Display(Name = "Pivot right bars", Order = 7, GroupName = "6. Setups")]
		public int PivotRightBars { get; set; }

		[Range(2, 500)]
		[Display(Name = "Max bars between pivots", Order = 8, GroupName = "6. Setups")]
		public int MaxBarsBetweenPivots { get; set; }

		[Display(Name = "Respect gamma regime", Order = 9, GroupName = "6. Setups",
			Description = "Only offer fade setups above the flip, where dealer hedging dampens moves.")]
		public bool RespectGammaRegime { get; set; }

		[Range(1, 500)]
		[Display(Name = "Min bars between setups", Order = 10, GroupName = "6. Setups")]
		public int SetupCooldownBars { get; set; }

		[Range(0, 5000)]
		[Display(Name = "Backfill bars", Order = 11, GroupName = "6. Setups")]
		public int SetupBackfillBars { get; set; }

		[Display(Name = "Show setup markers", Order = 12, GroupName = "6. Setups")]
		public bool ShowSetupMarkers { get; set; }

		[Display(Name = "Setup alert sound", Order = 13, GroupName = "6. Setups")]
		public string SetupAlertSound { get; set; }

		[Display(Name = "Regime change alerts", Order = 14, GroupName = "6. Setups")]
		public bool RegimeAlerts { get; set; }

		[Range(1, 20)]
		[Display(Name = "Regime confirm bars", Order = 15, GroupName = "6. Setups")]
		public int RegimeConfirmBars { get; set; }

		[Display(Name = "Regime alert sound", Order = 16, GroupName = "6. Setups")]
		public string RegimeAlertSound { get; set; }

		[Display(Name = "Level change alerts", Order = 17, GroupName = "6. Setups",
			Description = "Alert when a level moves, appears or goes - the same news as the status line's 'levels changed'. Only changes from the last 15 minutes; loading the chart does not alert.")]
		public bool LevelChangeAlerts { get; set; }

		[Display(Name = "Level change alert sound", Order = 18, GroupName = "6. Setups")]
		public string LevelChangeAlertSound { get; set; }

		// ================= 7. Advanced ========================================

		[Range(0, 100000)]
		[Display(Name = "Min open interest", Order = 1, GroupName = "7. Advanced",
			Description = "Contracts thinner than this are excluded from aggregation.")]
		public double MinOpenInterest { get; set; }

		[Range(25, 500)]
		[Display(Name = "Price grid half-range", Order = 2, GroupName = "7. Advanced",
			Description = "How far either side of spot the hypothetical price grid runs, in index points.")]
		public double GridHalfRangePoints { get; set; }

		[Range(-5, 30)]
		[Display(Name = "Risk-free rate (%)", Order = 3, GroupName = "7. Advanced",
			Description = "An assumption. The feed does not publish the rate it used.")]
		public double RiskFreeRatePercent { get; set; }

		[Range(0, 25)]
		[Display(Name = "Dividend yield (%)", Order = 4, GroupName = "7. Advanced",
			Description = "An assumption with no feed source. Affects gamma slightly and is reported in diagnostics.")]
		public double DividendYieldPercent { get; set; }

		[Display(Name = "Legacy compatibility mode", Order = 5, GroupName = "7. Advanced",
			Description = "Reproduces the pre-Core behaviour for comparison: the feed's 4-decimal published gamma, no dividend yield, no missing-IV recovery. Not a production mode.")]
		public bool LegacyCompatibilityMode { get; set; }

		[Display(Name = "Verbose logging", Order = 6, GroupName = "7. Advanced")]
		public bool Verbose { get; set; }

		[Display(Name = "Calibrate rate from measured basis", Order = 7, GroupName = "7. Advanced",
			Description = "Back out the financing rate the market implies from each live ES-SPX measurement (median of recent ones) and use it for the theoretical basis instead of the typed-in rate. The typed-in rate is still used until 3 measurements exist.")]
		public bool UseCalibratedRate { get; set; }

		#endregion
	}
}
