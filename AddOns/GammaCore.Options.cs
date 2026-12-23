using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>
	/// Every tunable and every financial-model assumption the engine uses, in one place.
	/// </summary>
	/// <remarks>
	/// Nothing in Core reads a constant that is not either a mathematical identity
	/// (sqrt(2*pi)) or a field on this object. That is the point of the type: the Phase 1
	/// audit found model assumptions scattered across parsing, aggregation and the flip
	/// search, disagreeing with each other. Assumptions that live in one object can be
	/// printed, diffed, and argued about.
	/// </remarks>
	public sealed class GammaEngineOptions
	{
		// ====================================================================
		// Financial model assumptions
		// ====================================================================

		/// <summary>
		/// Continuously compounded risk-free rate, as a decimal fraction per year (0.04 = 4%).
		/// </summary>
		/// <remarks>
		/// An assumption, not an observation. The feed does not publish the rate it used, so a
		/// mismatch here shows up as a systematic bias in
		/// <see cref="OptionContract.GammaDifferencePct"/> — which is precisely why that field
		/// is retained. Gamma is only weakly sensitive to r, so a percentage point of error
		/// moves levels by a fraction of a point, but the assumption should still be visible.
		/// </remarks>
		public double RiskFreeRate = 0.04;

		/// <summary>
		/// Continuous dividend yield of the underlying index, as a decimal fraction per year.
		/// </summary>
		/// <remarks>
		/// <b>An explicit assumption with no trustworthy source in this project yet.</b> The
		/// Cboe delayed-quote feed does not publish a dividend yield, and nothing else here
		/// derives one. The default of 0.012 is the rough long-run S&amp;P 500 yield; it is a
		/// placeholder, it is reported in diagnostics, and it is configurable.
		///
		/// Setting it to 0 is a legitimate choice and reproduces the previous implementation's
		/// behaviour — but it should be a choice, which is why there is no silent default of
		/// zero. See <see cref="DividendYieldSource"/> for how the choice is labelled.
		/// </remarks>
		public double DividendYield = 0.012;

		/// <summary>Free-text provenance for <see cref="DividendYield"/>, surfaced in diagnostics.</summary>
		public string DividendYieldSource = "assumed constant (no feed source available)";

		/// <summary>Free-text provenance for <see cref="RiskFreeRate"/>, surfaced in diagnostics.</summary>
		public string RiskFreeRateSource = "assumed constant (no feed source available)";

		/// <summary>The dealer positioning convention used to sign gamma exposure.</summary>
		public DealerSignConvention DealerSign = DealerSignConvention.CallsPositivePutsNegative;

		/// <summary>
		/// Contract multiplier of the options being aggregated. SPX index options are $100 per
		/// index point.
		/// </summary>
		/// <remarks>
		/// This is the <i>option</i> multiplier, not ES's $50 futures multiplier. The chain is
		/// SPX index options; ES only enters when a level is translated onto the chart, and that
		/// translation is additive (basis), not multiplicative. Mixing the two was a specific
		/// risk flagged in the Phase 1 audit.
		/// </remarks>
		public double ContractMultiplier = 100.0;

		// ====================================================================
		// Chain loading
		// ====================================================================

		/// <summary>Maximum days to expiry loaded from the chain.</summary>
		public int MaxDaysToExpiry = 21;

		/// <summary>Contracts with less open interest than this are dropped before aggregation.</summary>
		public double MinOpenInterest = 100;

		/// <summary>
		/// Open interest above this is treated as a data error and clamped, with a flag.
		/// </summary>
		/// <remarks>
		/// Observed maximum on a live SPX chain is around 280,000. Two million is far outside
		/// anything real and cheap insurance against a feed glitch dominating every aggregate.
		/// </remarks>
		public double MaxPlausibleOpenInterest = 2000000;

		/// <summary>Lower bound of the plausible implied-volatility band, as a decimal fraction.</summary>
		public double MinPlausibleIv = 0.01;

		/// <summary>Upper bound of the plausible implied-volatility band, as a decimal fraction.</summary>
		public double MaxPlausibleIv = 5.0;

		/// <summary>
		/// Floor on annualized time to expiry, in years. Default is ten minutes.
		/// </summary>
		/// <remarks>
		/// Gamma diverges as t goes to zero, so a 0DTE contract minutes from settlement would
		/// otherwise produce an unbounded spike that swamps the entire chain. Ten minutes is
		/// short enough to keep genuine 0DTE structure and long enough to stay numerically sane.
		/// Contracts hitting the floor are flagged <see cref="ContractFlags.TimeFloored"/>.
		/// </remarks>
		public double MinYearsToExpiry = 0.007 / 365.0;

		// ====================================================================
		// Hypothetical price grid, and the strike population it needs
		// ====================================================================

		/// <summary>Half-width of the hypothetical underlying price grid, in index points.</summary>
		public double GridHalfRangePoints = 150.0;

		/// <summary>Coarse scan step, in index points. Used to bracket sign changes.</summary>
		public double GridStepCoarse = 1.0;

		/// <summary>
		/// Target precision of a refined crossing, in index points.
		/// </summary>
		/// <remarks>
		/// Reached by bisection inside a bracket, not by evaluating a grid this fine. A 0.05
		/// point uniform grid over +/-150 would be 6001 nodes; bracketing at 1.0 and bisecting
		/// reaches the same precision in roughly 301 + 5*k evaluations for k crossings. The
		/// difference is about twenty-fold and the refined answer is strictly more accurate.
		/// </remarks>
		public double CrossingPrecisionPoints = 0.05;

		/// <summary>Maximum bisection iterations per crossing.</summary>
		public int MaxRefineIterations = 60;

		/// <summary>
		/// Extra strike coverage loaded beyond the grid, as a fraction of the underlying price.
		/// </summary>
		/// <remarks>
		/// The grid and the strike population are deliberately different ranges. Evaluating net
		/// gamma at a hypothetical price near the grid edge needs strikes on <i>both</i> sides of
		/// that price; if the strike set stops at the grid edge, half the contributing strikes
		/// are missing and the curve bends toward an artefact. Measured on a live chain, running
		/// the strike filter at +/-4% instead of +/-6% moved the crossing by about 2 points.
		/// </remarks>
		public double StrikeCoverageMarginPct = 0.02;

		/// <summary>
		/// Additional coverage expressed in standard deviations of the longest-dated expiry.
		/// </summary>
		/// <remarks>
		/// <para>
		/// A fixed percentage is wrong at both ends of the maturity range: 2% is generous for a
		/// 0DTE chain and thin for a 45-day one. The larger of the two margins is used.
		/// </para>
		/// <para>
		/// 1.5 sigma, not 3 or 4. The question this margin answers is "how far away can a strike
		/// still contribute meaningfully to gamma at the grid edge", and gamma's contribution
		/// falls off as the normal density: at 1.5 sigma it is already 32% of peak, at 2 sigma
		/// 14%, at 3 sigma 1%. Demanding 4 sigma of a 21-day expiry would require roughly 1,100
		/// points of strike coverage on a 7,600 index — more than the exchange lists with any
		/// open interest — so every chain would be scored as truncated and the signal would be
		/// worthless. 1.5 sigma is the point where the omitted tail stops mattering.
		/// </para>
		/// </remarks>
		public double StrikeCoverageMarginSigmas = 1.5;

		/// <summary>
		/// Fraction of the grid at each end treated as edge-affected for reporting purposes.
		/// </summary>
		/// <remarks>
		/// Crossings landing inside this margin are flagged <c>NearGridEdge</c>. They are still
		/// returned — suppressing them would hide real structure — but they carry the warning.
		/// </remarks>
		public double GridEdgeWarningFraction = 0.10;

		// ====================================================================
		// Implied volatility recovery
		// ====================================================================

		/// <summary>Whether to interpolate a missing IV from neighbours in the same expiry and right.</summary>
		public bool EnableIvInterpolation = true;

		/// <summary>Whether to invert Black-Scholes gamma to recover an IV when interpolation fails.</summary>
		public bool EnableIvInversion = true;

		/// <summary>
		/// Widest log-moneyness gap across which interpolation is allowed.
		/// </summary>
		/// <remarks>
		/// Interpolating across a wide gap in the smile invents curvature that is not in the
		/// data. 0.15 in log-moneyness is roughly 15% of spot, which comfortably spans the
		/// 5-point strike grid near the money while refusing to bridge a hole in the wings.
		/// </remarks>
		public double MaxInterpolationLogMoneynessGap = 0.15;

		// ====================================================================
		// Expiration buckets
		// ====================================================================

		/// <summary>
		/// Bucket specification. Semicolon separated; a trailing <c>*</c> marks a cumulative
		/// bucket derived by summing the primitives it covers.
		/// </summary>
		/// <remarks>
		/// Adding 22-45 DTE later is a change to this string, not to the engine:
		/// <c>"0;1-5;6-10;11-21;22-45;0-21*;0-45*"</c>.
		/// </remarks>
		public string BucketSpec = "0;1-5;6-10;11-21;0-21*";

		// ====================================================================
		// Per-strike profile and clustering
		// ====================================================================

		/// <summary>
		/// Radius, in index points, over which a strike's gamma neighbourhood is summed.
		/// Zero derives it from twice the measured median strike spacing.
		/// </summary>
		public double NeighbourhoodRadiusPoints = 0;

		/// <summary>
		/// Which measure of open interest defines "average positioning" for the concentration metric.
		/// </summary>
		/// <remarks>
		/// See <c>OiReferenceInvestigationTests</c>. The mean is the most outlier-sensitive: adding
		/// one 500,000-contract strike to an otherwise unchanged 20-strike ladder moves it far more
		/// than it moves a trimmed mean, and every unchanged strike's concentration moves with it.
		/// The median resists outliers best but also ignores genuinely broad positioning shifts,
		/// which is real information about the chain. The trimmed mean sits between the two.
		/// </remarks>
		public CentralTendency ConcentrationReference = CentralTendency.TrimmedMean;

		/// <summary>Fraction trimmed from each tail when <see cref="ConcentrationReference"/> is TrimmedMean.</summary>
		public double ConcentrationTrimFraction = 0.10;

		/// <summary>
		/// Minimum share of a bucket's absolute gamma for a strike to qualify as a cluster member.
		/// </summary>
		/// <remarks>
		/// A share rather than a dollar figure, so one setting works for a thin 0DTE bucket and a
		/// heavy 11-21 DTE one. At 1%, a bucket spread perfectly evenly over 100 strikes would
		/// qualify all of them; real chains are far more concentrated than that.
		/// </remarks>
		public double MinClusterMemberGammaShare = 0.01;

		/// <summary>
		/// Clustering distance in index points. Zero derives it from the measured strike spacing.
		/// </summary>
		public double ClusterMaxGapPoints = 0;

		/// <summary>Multiple of the measured median strike spacing used when the gap is derived.</summary>
		/// <remarks>
		/// 1.5 lets adjacent listed strikes merge while refusing to bridge a missing one. On a
		/// 5-point SPX grid that is a 7.5-point reach: 7635 and 7640 join, 7635 and 7645 do not.
		/// </remarks>
		public double ClusterGapSpacingMultiple = 1.5;

		/// <summary>
		/// Maximum width of a single cluster, in index points. Zero removes the limit.
		/// </summary>
		/// <remarks>
		/// Stops chain-linking. Without it, a long run of qualifying strikes each within the
		/// clustering distance of the next merges into one implausibly wide region that describes
		/// nothing. 40 points is eight listed SPX strikes.
		/// </remarks>
		public double MaxClusterWidthPoints = 40;

		/// <summary>
		/// Splits a cluster where its gamma density dips to this fraction of the smaller of the
		/// two humps either side, or lower. Zero keeps every run whole (the behaviour before
		/// 2026-12-10).
		/// </summary>
		/// <remarks>
		/// A run with two separate humps is two structures. Kept whole, its single density peak is
		/// whichever hump is a fraction taller, and with near-equal humps the whole cluster's
		/// credit jumped between two levels from one refresh to the next. On the 9 Dec 2026 0DTE
		/// run 7140-7180 the dip was 0.77 of the smaller hump. 0.85 cuts a dip that deep while
		/// leaving the ripple of unevenly weighted neighbouring strikes alone. Chosen to stop that
		/// flicker, not fitted to price outcomes.
		/// <para>Above zero it also moves <see cref="MaxClusterWidthPoints"/> to the run's deepest
		/// valley instead of 40 points from its lowest qualifying strike. On the two saved 9 Dec
		/// chains, swept 1 point at a time over SPX 7160-7220, 1-point moves that shifted a level's
		/// strength by 8+ went from 11 to 1 and from 13 to 5.</para>
		/// </remarks>
		public double ClusterSplitValleyRatio = 0.85;

		// ---- Cluster internal localisation ---------------------------------

		/// <summary>
		/// Kernel bandwidth for the density estimate, in index points. Zero derives it from the
		/// measured median strike spacing.
		/// </summary>
		public double DensityBandwidthPoints = 0;

		/// <summary>Multiple of the measured median strike spacing used when the bandwidth is derived.</summary>
		/// <remarks>
		/// 1.0, i.e. one strike interval. The listed strike grid is the finest resolution at which
		/// the market can express a preference, so a narrower bandwidth would resolve individual
		/// listed strikes rather than the structure they sample, and a much wider one would smear
		/// neighbouring structures together. Fixed before any comparison with an observed price.
		/// </remarks>
		public double DensityBandwidthSpacingMultiple = 1.0;

		/// <summary>Evaluation step for the density grid, in index points. Zero derives it from the bandwidth.</summary>
		public double DensityEvaluationStepPoints = 0.25;

		/// <summary>
		/// Share of a region's absolute gamma the core span must capture.
		/// </summary>
		/// <remarks>
		/// 0.60 is a deliberate compromise: high enough that the core describes where most of the
		/// structure actually is, low enough that it stays materially narrower than the full
		/// region. At 0.9 the core would be nearly the whole cluster and would add nothing.
		/// </remarks>
		public double ClusterCoreGammaShare = 0.60;

		/// <summary>
		/// How much one side must exceed the other to be called dominant.
		/// </summary>
		/// <remarks>A ratio, so it does not depend on bucket size. 1.5 means half as much again.</remarks>
		public double ClusterDominanceRatio = 1.5;

		/// <summary>
		/// Net gamma below this fraction of gross is treated as neutral rather than signed.
		/// </summary>
		public double ClusterNeutralNetFraction = 0.10;

		// ====================================================================
		// Wall detection (provisional ranking - NOT the Phase 5 strength score)
		// ====================================================================

		/// <summary>
		/// How far past spot a strike may sit and still be eligible for the opposite wall,
		/// as a fraction of the underlying price.
		/// </summary>
		/// <remarks>
		/// A call wall is sought at or above spot and a put wall at or below, but a strike
		/// straddling spot is genuinely ambiguous, so a small tolerance makes it eligible for
		/// both rather than arbitrarily excluding it from one.
		/// </remarks>
		public double WallNearSpotToleranceFraction = 0.002;

		/// <summary>Minimum share of a bucket's same-side gamma for a strike to be a wall candidate.</summary>
		public double MinWallCandidateGammaShare = 0.01;

		/// <summary>
		/// Minimum same-side gamma share relative to the strongest candidate in the bucket.
		/// </summary>
		/// <remarks>
		/// <para>
		/// An eligibility gate, not a score term, and it exists to stop positioning substituting
		/// for impact. The rank is a weighted sum, and a weighted sum lets a candidate that is
		/// extraordinary on one component win despite being negligible on another. That is
		/// exactly wrong here: a strike holding 2% of the bucket's gamma cannot be the wall no
		/// matter how concentrated its open interest is, because a wall is a place where hedging
		/// flow is large enough to matter, and 2% is not.
		/// </para>
		/// <para>
		/// This was found by test rather than by inspection. A synthetic chain with 500,000
		/// contracts 3.6 standard deviations out of the money produced a candidate with 2.1% of
		/// the bucket's gamma and an open-interest share of 0.90, and the additive rank preferred
		/// it to the strike carrying 71% of the gamma.
		/// </para>
		/// <para>
		/// Relative rather than absolute, so it adapts to a bucket with one dominant strike and to
		/// one with gamma spread evenly. 0.15 means a candidate must carry at least a seventh of
		/// what the leading strike carries.
		/// </para>
		/// </remarks>
		public double MinWallCandidateRelativeGammaShare = 0.15;

		/// <summary>How many runners-up to retain beside the primary wall.</summary>
		public int MaxSecondaryWallCandidates = 3;

		/// <summary>
		/// Width of the flat region of the wall distance kernel, as a fraction of spot.
		/// </summary>
		/// <remarks>
		/// Inside this distance every candidate scores full marks for relevance, so proximity
		/// cannot separate them at all. 1% of a 7,600 index is 76 points, comfortably wider than
		/// a typical daily range, which is the point: the system exists to find levels before
		/// price reaches them.
		/// </remarks>
		public double WallDistancePlateauFraction = 0.01;

		/// <summary>Weight on the share of the bucket's same-side gamma held at the strike.</summary>
		public double WallGammaShareWeight = 0.30;

		/// <summary>Weight on kernel-normalised open-interest concentration. The anti-ATM-bias term.</summary>
		public double WallConcentrationWeight = 0.25;

		/// <summary>Weight on the share of the bucket's same-side open interest.</summary>
		public double WallOpenInterestWeight = 0.15;

		/// <summary>Weight on surrounding gamma supporting the strike.</summary>
		public double WallNeighbourhoodWeight = 0.20;

		/// <summary>Weight on distance relevance. Deliberately smallest; 0 removes it entirely.</summary>
		public double WallDistanceWeight = 0.10;

		// ====================================================================
		// Confluence
		// ====================================================================

		/// <summary>Absolute floor on the merge tolerance between two anchors, in index points.</summary>
		public double ConfluenceDistancePoints = 6.0;

		/// <summary>Multiple of the measured strike spacing added to the merge tolerance.</summary>
		/// <remarks>
		/// A single constant cannot serve a 5-point SPX grid and a wider-spaced underlying at
		/// once. The tolerance is the larger of the absolute floor and this multiple of the
		/// chain's own spacing.
		/// </remarks>
		public double ConfluenceSpacingMultiple = 1.0;

		/// <summary>Whether two levels' core widths may widen the merge tolerance between them.</summary>
		public bool ConfluenceUsesCoreWidth = true;

		/// <summary>Fraction of the two levels' mean core width that may widen the tolerance.</summary>
		public double ConfluenceCoreWidthFactor = 0.5;

		/// <summary>
		/// Independent primitive buckets at which the evidence component reaches full marks.
		/// </summary>
		/// <remarks>
		/// Three. With four primitives defined, requiring all four would make full marks nearly
		/// unreachable, and three genuinely distinct expiration populations agreeing on a price is
		/// already strong evidence.
		/// </remarks>
		public double ConfluenceEvidenceSaturation = 3.0;

		/// <summary>Mean per-level gamma share at which the magnitude component reaches full marks.</summary>
		public double ConfluenceMagnitudeReferenceShare = 0.15;

		public double ConfluenceIndependentWeight = 0.45;
		public double ConfluenceTypeWeight = 0.20;
		public double ConfluenceTightnessWeight = 0.15;
		public double ConfluenceMagnitudeWeight = 0.15;

		/// <summary>
		/// Weight on a derived bucket restating what the primitives already showed.
		/// </summary>
		/// <remarks>
		/// Deliberately the smallest, and it saturates at one derived bucket. A cumulative bucket
		/// is built by summing the primitives, so its agreement is not new information; it is only
		/// worth a little because it confirms the aggregation did not cancel the structure out.
		/// </remarks>
		public double ConfluenceAggregateWeight = 0.05;

		// ====================================================================
		// Persistence
		// ====================================================================

		/// <summary>Absolute floor on the match tolerance between a stored region and a new level.</summary>
		/// <remarks>
		/// 3.0 SPX points. Chosen against the 5-point strike grid: loose enough to follow a
		/// structure drifting a couple of points between sessions, tight enough that two adjacent
		/// listed strikes cannot collapse into one region.
		/// </remarks>
		public double PersistenceMatchPoints = 3.0;

		/// <summary>Multiple of measured strike spacing that may widen the match tolerance.</summary>
		public double PersistenceSpacingMultiple = 0.6;

		/// <summary>Smoothing factor for a region's centre. Lower follows drift more slowly.</summary>
		public double PersistenceCenterEmaAlpha = 0.35;

		// Match-cost penalties. All are penalties rather than hard filters, because a region can
		// legitimately change character as expiries roll and refusing the match would fragment
		// its history exactly when it becomes interesting.
		public double PersistenceTypeMismatchPenalty = 0.35;
		public double PersistenceBucketMismatchPenalty = 0.20;
		public double PersistenceSideMismatchPenalty = 0.50;
		public double PersistenceNoCoreOverlapPenalty = 0.15;

		/// <summary>Missed sessions a region may survive before expiring.</summary>
		/// <remarks>
		/// A structure should not die because one snapshot missed it. It becomes Dormant on the
		/// first missed session and Expired past this many.
		/// </remarks>
		public int PersistenceGraceSessions = 2;

		/// <summary>Sessions of history retained. Regions older than this are dropped on load.</summary>
		public int PersistenceLookbackSessions = 10;

		/// <summary>Hard cap on stored regions. This is a rolling window, not a database.</summary>
		public int PersistenceMaxRegions = 250;

		/// <summary>Hard cap on observations retained per region.</summary>
		public int PersistenceMaxObservationsPerRegion = 20;

		// ====================================================================
		// Final level strength score
		// ====================================================================

		// The Phase 2 starting hypothesis. All configurable; none empirically validated.
		public double StrengthGammaWeight = 30.0;
		public double StrengthConfluenceWeight = 20.0;
		public double StrengthClusterWeight = 15.0;
		public double StrengthPersistenceWeight = 15.0;
		public double StrengthOiWeight = 10.0;

		/// <summary>
		/// Weight on nearness to spot. Deliberately smallest; 0 removes it.
		/// </summary>
		/// <remarks>
		/// The purpose of this system is to find levels BEFORE price reaches them, so proximity
		/// informs the ranking without driving it.
		/// </remarks>
		public double StrengthProximityWeight = 10.0;

		/// <summary>Open interest at which the OI component reaches full marks.</summary>
		public double StrengthOiReference = 300000;

		/// <summary>Member strikes at which the cluster-structure breadth term saturates.</summary>
		public double StrengthClusterStrikeReference = 5.0;

		/// <summary>Sessions at which the persistence component reaches full marks.</summary>
		public double StrengthPersistenceSaturationSessions = 5.0;

		/// <summary>Fraction of its persistence a dormant region retains.</summary>
		public double StrengthDormantRetention = 0.75;

		/// <summary>Flat region of the proximity kernel as a fraction of spot, when no expected move is known.</summary>
		public double StrengthProximityPlateauFraction = 0.01;

		/// <summary>Absolute floor on the proximity plateau, in points.</summary>
		public double StrengthProximityMinPlateauPoints = 40.0;

		/// <summary>Value the proximity kernel decays to and never falls below.</summary>
		/// <remarks>
		/// 0.45, not 0. A structurally huge level far from spot must remain findable; that is the
		/// entire premise. Proximity can shade a ranking, never erase a level.
		/// </remarks>
		public double StrengthProximityFloor = 0.45;

		// ====================================================================
		// Basis (SPX cash to futures translation)
		// ====================================================================

		/// <summary>Which basis mode the host wants. Auto modes fall back in order.</summary>
		/// <remarks>
		/// <see cref="BasisMode.Unavailable"/> means "resolve automatically": measure if possible,
		/// else anchor, else theoretical. The explicit members pin the choice.
		/// </remarks>
		public BasisMode BasisModePreference = BasisMode.Unavailable;

		/// <summary>Basis used when <see cref="BasisModePreference"/> is Manual.</summary>
		public double ManualBasisPoints = 0;

		/// <summary>
		/// Largest SPX-to-futures timestamp gap that still counts as a synchronized measurement.
		/// </summary>
		/// <remarks>
		/// 90 seconds. Wide enough to pair a delayed cash quote with a one-minute futures bar,
		/// tight enough that the futures cannot have moved far. Beyond it the difference measures
		/// the gap, not the basis.
		/// </remarks>
		public double BasisMaxTimestampGapSeconds = 90;

		/// <summary>How old the SPX quote may be and still support a live measurement.</summary>
		public double BasisMaxSpxQuoteAgeMinutes = 30;

		/// <summary>How long a measured basis may be carried forward as an anchor.</summary>
		/// <remarks>
		/// 18 hours, so an anchor measured in one cash session survives the overnight into the
		/// next. Its uncertainty grows the whole time, so a stale anchor widens the drawn bands
		/// rather than quietly pretending to be fresh.
		/// </remarks>
		public double BasisMaxAnchorAgeMinutes = 1080;

		/// <summary>Whether a cost-of-carry figure may be used when nothing can be measured.</summary>
		public bool BasisAllowTheoreticalFallback = true;

		/// <summary>Largest plausible basis, as a fraction of the index. Beyond it, a mispairing.</summary>
		/// <remarks>
		/// A coarse outer guard only. At SPX 7600 one percent is +-76 points, which admits values
		/// no carry model could produce, so it is not on its own a plausibility test -- see
		/// <see cref="BasisMaxTheoreticalDisagreementPoints"/> for the tight one.
		/// </remarks>
		public double BasisMaxPlausibleFraction = 0.01;

		/// <summary>
		/// How far a measurement may sit from the cost-of-carry figure before it is rejected, in
		/// points. Applied only when a theoretical figure is available.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The fraction guard above is far too loose to catch a mispairing. Differencing a delayed
		/// cash print against a live futures price produces whatever the index moved during the
		/// delay, which in a normal session is tens of points and comfortably inside the band. The
		/// observed symptom was accepted "measurements" ranging -16 to +27 points on an instrument
		/// whose true basis sat near +9, including negative values that carry cannot produce while
		/// the risk-free rate exceeds the dividend yield.
		/// </para>
		/// <para>
		/// Carry is the one thing known independently of the quotes, so it is the right reference.
		/// A measurement that disagrees with it by more than this is reporting the feed delay, not
		/// the basis, and is rejected -- the resolver then falls to the anchor and finally to the
		/// theoretical figure itself.
		/// </para>
		/// <para>
		/// <b>The default is a hypothesis, not an empirical result.</b> Ten points separates the
		/// plausible from the implausible in the sessions observed so far, and it is deliberately
		/// wider than any real basis drift. Set it very large to disable the guard.
		/// </para>
		/// </remarks>
		public double BasisMaxTheoreticalDisagreementPoints = 10.0;

		/// <summary>
		/// How far back live measurements are pooled into the median that places the levels, in
		/// minutes. 0 uses each raw measurement as it is.
		/// </summary>
		/// <remarks>
		/// 45 minutes is nine refreshes at the default five-minute interval: enough that one
		/// loose pairing cannot move the levels, short enough that the figure is this session's.
		/// The basis itself does not move meaningfully over that span. Only has an effect when
		/// the host supplies <see cref="BasisInputs.RecentMeasuredBasis"/>.
		/// </remarks>
		public double BasisSmoothingWindowMinutes = 45;

		/// <summary>Fewest measurements (including the current one) worth taking a median of.</summary>
		public int BasisSmoothingMinimumSamples = 3;

		// ---- Uncertainty model ----------------------------------------------

		/// <summary>Irreducible uncertainty floor, in points.</summary>
		public double BasisFloorUncertaintyPoints = 0.25;

		/// <summary>Assumed futures movement per minute, for the timestamp-mismatch term.</summary>
		/// <remarks>
		/// 2 points per minute is a conservative reading of ES during an ordinary session. The
		/// host may supply a measured figure instead.
		/// </remarks>
		public double BasisDefaultFuturesPointsPerMinute = 2.0;

		/// <summary>Assumed basis drift per hour, for the age term.</summary>
		/// <remarks>
		/// The basis is carry minus dividends and moves far more slowly than price, so this is
		/// deliberately small — but not zero, because dividend expectations and funding do move.
		/// </remarks>
		public double BasisDefaultDriftPointsPerHour = 0.35;

		/// <summary>Fraction of a measured-versus-theoretical disagreement added to uncertainty.</summary>
		public double BasisDisagreementFactor = 0.25;

		/// <summary>Points added when upstream source latency is unknown.</summary>
		/// <remarks>
		/// The Cboe endpoint is documented as delayed but does not say by how much, and it cannot
		/// be measured from the payload. This is the price of that ignorance.
		/// </remarks>
		public double BasisUnknownLatencyPoints = 0.75;

		/// <summary>Points added when the cash session is closed.</summary>
		public double BasisClosedSessionPoints = 1.5;

		/// <summary>Confidence multiplier applied when the cash session is closed.</summary>
		public double BasisClosedSessionConfidenceFactor = 0.7;

		/// <summary>Uncertainty at which the confidence penalty is fully applied, in points.</summary>
		/// <remarks>
		/// Referenced to the strike grid: an error bar as wide as the strike spacing means the
		/// translation cannot separate adjacent structures.
		/// </remarks>
		public double BasisUncertaintyReferencePoints = 5.0;

		/// <summary>Basis confidence below which a warning is raised.</summary>
		public double BasisLowConfidenceWarningScore = 50;

		// ====================================================================
		// Chart display
		// ====================================================================

		/// <summary>Minimum strength for a region to be drawn.</summary>
		/// <remarks>
		/// 60 leaves roughly eight regions on the September 1 snapshot. <b>Not validated</b> —
		/// it is one snapshot's convenient number and should be revisited against outcomes.
		/// </remarks>
		public double DisplayMinimumStrength = 60;

		/// <summary>Minimum display confidence for a region to be drawn. 0 disables the gate.</summary>
		public double DisplayMinimumConfidence = 0;

		public int DisplayMaxLevelsAbove = 3;
		public int DisplayMaxLevelsBelow = 3;

		/// <summary>
		/// Strength points of benefit for a region that was drawn on the previous refresh. 0 turns
		/// it off.
		/// </summary>
		/// <remarks>
		/// Added 2026-12-10, when levels kept appearing and disappearing. Without it the draw
		/// decision is made from scratch every refresh, so a region scoring 59-61 or ranked 3rd-4th
		/// on its side blinks. A region already drawn stays drawn down to
		/// <see cref="DisplayMinimumStrength"/> minus this margin, and a newcomer must beat it by
		/// more than the margin to take its place on the same side. Only applies when the caller
		/// passes the previous snapshot to <see cref="DisplayBuilder.Build(GammaAnalysis, BasisContext, double, double, DisplaySnapshot)"/>.
		/// Strength itself is never changed.
		/// </remarks>
		public double DisplayKeepShownMargin = 5;

		/// <summary>SPX distance within which a region counts as the one drawn last refresh.</summary>
		public double DisplayKeepShownWithinSpx = 3.0;

		/// <summary>
		/// ES points price must be through a drawn level, at a refresh, before the level changes
		/// side (2026-12-10). 0 = the side follows price exactly, as before.
		/// </summary>
		/// <remarks>
		/// A level's name, colour and above/below slot follow the side of price it is on. Without
		/// this, a refresh that landed during a one-point poke through a Put Wall renamed it Put
		/// Cluster, coloured it resistance and moved it into the "above" group (where it could lose
		/// its slot), and the next refresh after the pop back undid it all. With it, a level the
		/// previous refresh drew (matched within <see cref="DisplayKeepShownWithinSpx"/>) keeps the
		/// side it had until price is at least this far through it. Needs the previous snapshot
		/// (the five-argument <c>DisplayBuilder.Build</c>).
		/// </remarks>
		public double DisplaySideSwitchPoints = 3;

		public bool DisplayShowGammaFlip = true;
		public bool DisplayShowWalls = true;

		// ====================================================================
		// Diagnostics
		// ====================================================================

		/// <summary>Records per-contract and per-candidate diagnostics. Costs memory; off by default.</summary>
		public bool DiagnosticMode = false;

		/// <summary>
		/// Reproduces the pre-refactor engine's behaviour, for parity testing.
		/// </summary>
		/// <remarks>
		/// Not a supported production mode. It exists so <c>LegacyParityTests</c> can show that
		/// the new engine reproduces the old numbers when told to make the old choices, which is
		/// what makes the differences in canonical mode attributable rather than mysterious.
		/// </remarks>
		public bool LegacyCompatibility = false;

		/// <summary>
		/// Options matching the pre-refactor implementation: published gamma preferred, no
		/// dividend yield, no IV recovery, 161-node grid over +/-4%, first crossing wins,
		/// 0-1 DTE.
		/// </summary>
		public static GammaEngineOptions Legacy(double underlyingPrice)
		{
			double span = underlyingPrice * 0.04;

			return new GammaEngineOptions
			{
				LegacyCompatibility = true,
				RiskFreeRate = 0.04,
				RiskFreeRateSource = "legacy fixed 4%",
				DividendYield = 0.0,
				DividendYieldSource = "legacy: omitted entirely (q was not in the old formula)",
				MaxDaysToExpiry = 1,
				MinOpenInterest = 100,
				GridHalfRangePoints = span,
				// The old grid was 161 nodes across the full span, giving a ~3.8 point step.
				GridStepCoarse = (2.0 * span) / 160.0,
				StrikeCoverageMarginPct = 0.0,
				StrikeCoverageMarginSigmas = 0.0,
				EnableIvInterpolation = false,
				EnableIvInversion = false,
				PreferPublishedGamma = true,
				MinYearsToExpiry = 0.007 / 365.0
			};
		}

		/// <summary>
		/// Uses the feed's published gamma in preference to the calculated value.
		/// </summary>
		/// <remarks>
		/// False in canonical mode. The published SPX gamma is quantised to four decimal places
		/// — only 79 distinct values across an entire 0-21 DTE chain, with a median implied
		/// rounding error of 3.8% at 11-21 DTE rising to 12.5% at 0DTE and a p90 of 50% at the
		/// short end. It is retained for comparison, not used for computation.
		/// </remarks>
		public bool PreferPublishedGamma = false;

		/// <summary>Clock, injectable so tests are not time-dependent.</summary>
		public Func<DateTime> UtcNow = () => DateTime.UtcNow;

		/// <summary>Half-width of the strike population, in index points, given an underlying price.</summary>
		public double StrikeHalfRangePoints(double underlyingPrice, double representativeIv, double maxYears)
		{
			double pctMargin = underlyingPrice * StrikeCoverageMarginPct;

			double sigmaMargin = representativeIv > 0 && maxYears > 0
				? StrikeCoverageMarginSigmas * representativeIv * Math.Sqrt(maxYears) * underlyingPrice
				: 0.0;

			return GridHalfRangePoints + Math.Max(pctMargin, sigmaMargin);
		}

		/// <summary>Throws when a setting would make the engine produce nonsense rather than a number.</summary>
		public void Validate()
		{
			List<string> problems = new List<string>();

			if (GridHalfRangePoints <= 0)
				problems.Add("GridHalfRangePoints must be positive.");

			if (GridStepCoarse <= 0)
				problems.Add("GridStepCoarse must be positive.");

			if (GridStepCoarse > GridHalfRangePoints)
				problems.Add("GridStepCoarse exceeds the grid half-range; the grid would have fewer than three nodes.");

			if (CrossingPrecisionPoints <= 0)
				problems.Add("CrossingPrecisionPoints must be positive.");

			if (CrossingPrecisionPoints > GridStepCoarse)
				problems.Add("CrossingPrecisionPoints is coarser than GridStepCoarse; refinement would be a no-op.");

			if (MinYearsToExpiry <= 0)
				problems.Add("MinYearsToExpiry must be positive; gamma diverges at t = 0.");

			if (MinPlausibleIv <= 0 || MaxPlausibleIv <= MinPlausibleIv)
				problems.Add("Implied volatility band is empty or non-positive.");

			if (ContractMultiplier <= 0)
				problems.Add("ContractMultiplier must be positive.");

			if (MaxDaysToExpiry < 0)
				problems.Add("MaxDaysToExpiry cannot be negative.");

			if (MaxPlausibleOpenInterest <= 0)
				problems.Add("MaxPlausibleOpenInterest must be positive.");

			if (DividendYield < 0 || DividendYield > 0.25)
				problems.Add("DividendYield of " + DividendYield.ToString("F4", CultureInfo.InvariantCulture)
					+ " is outside any plausible range for an equity index.");

			if (RiskFreeRate < -0.05 || RiskFreeRate > 0.30)
				problems.Add("RiskFreeRate of " + RiskFreeRate.ToString("F4", CultureInfo.InvariantCulture)
					+ " is outside any plausible range.");

			if (MaxRefineIterations < 1)
				problems.Add("MaxRefineIterations must be at least 1.");

			if (problems.Count > 0)
				throw new ArgumentException("Invalid GammaEngineOptions: " + string.Join(" ", problems.ToArray()));
		}

		/// <summary>A one-block statement of every model assumption, for the diagnostic panel.</summary>
		public string DescribeAssumptions()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"r = {0:P2} ({1})\n" +
				"q = {2:P2} ({3})\n" +
				"multiplier = {4:F0} per index point (SPX option multiplier, not ES)\n" +
				"dealer sign = {5} [ESTIMATED MODEL - actual dealer positioning is not knowable from this feed]\n" +
				"canonical gamma = {6}\n" +
				"time floor = {7:F6} years ({8:F1} minutes)\n" +
				"grid = +/-{9:F0} pts, coarse step {10:F2}, refined to {11:F3}\n" +
				"strike margin beyond grid = max({12:P2} of spot, {13:F1} sigma)",
				RiskFreeRate, RiskFreeRateSource,
				DividendYield, DividendYieldSource,
				ContractMultiplier,
				DealerSign,
				PreferPublishedGamma ? "feed-published (LEGACY)" : "calculated Black-Scholes from IV",
				MinYearsToExpiry, MinYearsToExpiry * 365.0 * 24.0 * 60.0,
				GridHalfRangePoints, GridStepCoarse, CrossingPrecisionPoints,
				StrikeCoverageMarginPct, StrikeCoverageMarginSigmas);
		}
	}
}
