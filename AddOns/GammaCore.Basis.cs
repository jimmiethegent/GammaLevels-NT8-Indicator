using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>How a basis figure was arrived at.</summary>
	/// <remarks>
	/// Every displayed level carries one of these. A theoretical figure must never be presented
	/// as a measurement, which is why the two are separate members rather than a flag.
	/// </remarks>
	public enum BasisMode
	{
		/// <summary>No basis. Levels are shown in the underlying's own space.</summary>
		None = 0,

		/// <summary>Measured from an SPX quote and a futures observation close together in market time.</summary>
		MeasuredLive = 1,

		/// <summary>The last trustworthy measurement, carried forward. Ages, and widens as it ages.</summary>
		Anchored = 2,

		/// <summary>Cost of carry from stated rate and dividend assumptions. Never a measurement.</summary>
		TheoreticalFallback = 3,

		/// <summary>Supplied by the user.</summary>
		Manual = 4,

		/// <summary>No usable basis could be established at all.</summary>
		Unavailable = 5
	}

	/// <summary>One accepted live basis measurement: the raw paired difference and its SPX quote time.</summary>
	/// <remarks>
	/// Separate from <see cref="MarketObservation"/> because a basis is a difference and may
	/// legitimately be zero or negative, which that type treats as invalid.
	/// </remarks>
	public struct BasisSample
	{
		public double BasisPoints;
		public DateTime TimestampUtc;

		public BasisSample(double basisPoints, DateTime timestampUtc)
		{
			BasisPoints = basisPoints;
			TimestampUtc = timestampUtc;
		}
	}

	/// <summary>One price observation with the instant it belongs to.</summary>
	public struct MarketObservation
	{
		public double Price;
		public DateTime TimestampUtc;

		public MarketObservation(double price, DateTime timestampUtc)
		{
			Price = price;
			TimestampUtc = timestampUtc;
		}

		public bool IsValid { get { return Price > 0 && TimestampUtc != DateTime.MinValue; } }

		public override string ToString()
		{
			return string.Format(CultureInfo.InvariantCulture, "{0:F2} @ {1:yyyy-MM-dd HH:mm:ss}Z",
				Price, TimestampUtc);
		}
	}

	/// <summary>Named contributions to the basis uncertainty, in index points.</summary>
	/// <remarks>
	/// Retained individually because they say very different things. A large timestamp-mismatch
	/// term means "wait for better data"; a large age term means "this basis is stale"; a large
	/// disagreement term means "the measurement and the theory do not agree and one of them is
	/// wrong". Collapsing them into one number would hide which.
	/// </remarks>
	public sealed class BasisUncertaintyComponents
	{
		/// <summary>Irreducible floor. No basis is known to better than this.</summary>
		public double Floor;

		/// <summary>How far the futures could have moved during the SPX/ES timestamp gap.</summary>
		public double TimestampMismatch;

		/// <summary>How far the basis itself could have drifted since it was measured.</summary>
		public double Age;

		/// <summary>Disagreement between the measured figure and the theoretical one.</summary>
		public double Disagreement;

		/// <summary>Allowance for an upstream source delay that cannot be measured.</summary>
		public double UnknownSourceLatency;

		/// <summary>Allowance for the cash index being closed while the futures trade.</summary>
		public double SessionMismatch;

		public double Total
		{
			get
			{
				return Floor + TimestampMismatch + Age + Disagreement
					+ UnknownSourceLatency + SessionMismatch;
			}
		}

		public override string ToString()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"floor {0:F2} + mismatch {1:F2} + age {2:F2} + disagreement {3:F2} "
				+ "+ unknownLatency {4:F2} + session {5:F2} = {6:F2}",
				Floor, TimestampMismatch, Age, Disagreement,
				UnknownSourceLatency, SessionMismatch, Total);
		}
	}

	/// <summary>
	/// A basis figure with everything needed to audit it.
	/// </summary>
	/// <remarks>
	/// Immutable once produced. Every translated level carries a reference to one of these, so
	/// the SPX source price and the arithmetic that produced its futures price are both always
	/// recoverable: <c>DisplayedPriceEs - BasisUsed == SourcePriceSpx</c>, exactly.
	/// </remarks>
	public sealed class BasisContext
	{
		public BasisMode Mode = BasisMode.Unavailable;

		/// <summary>Points added to an SPX price to obtain the futures price.</summary>
		public double BasisPoints;

		/// <summary>When the basis was established. For Anchored, when it was last MEASURED.</summary>
		public DateTime BasisTimestampUtc;

		/// <summary>How old the basis is, as of the moment it was requested.</summary>
		public TimeSpan Age;

		/// <summary>Half-width of the honest error bar, in index points.</summary>
		public double UncertaintyPoints;

		/// <summary>0-100. How much to trust the translation. Never affects structural strength.</summary>
		public double ConfidenceScore;

		public BasisUncertaintyComponents Uncertainty = new BasisUncertaintyComponents();

		// ---- Provenance of the pairing --------------------------------------

		public DateTime SpxObservationTimestamp;
		public DateTime EsObservationTimestamp;
		public double SpxObservationPrice;
		public double EsObservationPrice;

		/// <summary>Gap between the two observations. The core of whether this is a real measurement.</summary>
		public TimeSpan TimestampDifference;

		/// <summary>
		/// The single paired difference this refresh measured, before smoothing. Equal to
		/// <see cref="BasisPoints"/> when no smoothing was applied. Zero unless measured live.
		/// </summary>
		public double RawMeasuredBasisPoints;

		/// <summary>
		/// How many live measurements <see cref="BasisPoints"/> is the median of. 1 means the
		/// raw measurement was used as it was; 0 means nothing was measured this refresh.
		/// </summary>
		public int SmoothedSampleCount;

		/// <summary>True when <see cref="BasisPoints"/> is a median of several live measurements.</summary>
		public bool IsSmoothed { get { return SmoothedSampleCount > 1; } }

		/// <summary>Whether the cash index is trading now, so a fresh measurement is possible.</summary>
		public bool SpxCashSessionOpen;
		public SourceLatencyStatus SourceLatency = SourceLatencyStatus.Unknown;

		/// <summary>The theoretical cost-of-carry figure, computed whenever possible for comparison.</summary>
		public double TheoreticalBasisPoints;
		public bool TheoreticalAvailable;

		public List<string> Warnings = new List<string>();

		public bool IsUsable { get { return Mode != BasisMode.Unavailable; } }

		/// <summary>True only for a genuine synchronized measurement.</summary>
		public bool IsMeasured { get { return Mode == BasisMode.MeasuredLive; } }

		/// <summary>Translates an SPX price into futures space.</summary>
		public double ToFutures(double spxPrice)
		{
			return spxPrice + BasisPoints;
		}

		/// <summary>Recovers the SPX price from a futures price. Exactly reverses <see cref="ToFutures"/>.</summary>
		public double ToSpx(double futuresPrice)
		{
			return futuresPrice - BasisPoints;
		}

		public string Describe()
		{
			string text = string.Format(CultureInfo.InvariantCulture,
				"{0} {1:+0.00;-0.00;0.00} +/- {2:F2} pts | confidence {3:F0}/100 | age {4:F1} min | "
				+ "SPX {5:F2} @ {6:HH:mm:ss} vs ES {7:F2} @ {8:HH:mm:ss} (gap {9:F1}s) | "
				+ "cash {10} | theoretical {11} | latency {12}",
				Mode, BasisPoints, UncertaintyPoints, ConfidenceScore, Age.TotalMinutes,
				SpxObservationPrice, SpxObservationTimestamp,
				EsObservationPrice, EsObservationTimestamp, TimestampDifference.TotalSeconds,
				SpxCashSessionOpen ? "OPEN" : "CLOSED",
				TheoreticalAvailable ? TheoreticalBasisPoints.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) : "n/a",
				SourceLatency);

			if (IsSmoothed)
				text += string.Format(CultureInfo.InvariantCulture,
					" | median of {0} measurements (this one {1:+0.00;-0.00;0.00})",
					SmoothedSampleCount, RawMeasuredBasisPoints);

			return text;
		}
	}

	/// <summary>
	/// Cash-index trading hours.
	/// </summary>
	/// <remarks>
	/// SPX cash trades 09:30 to 16:00 Eastern on weekdays. <b>Exchange holidays are not
	/// modelled</b>, so a holiday looks like an open session with a frozen index — which the
	/// staleness checks catch anyway, because the SPX quote stops advancing. Modelling the
	/// holiday calendar properly would mean shipping and maintaining one; the staleness path
	/// already handles the consequence.
	/// </remarks>
	public static class CashSessionCalendar
	{
		public static readonly TimeSpan OpenEt = new TimeSpan(9, 30, 0);
		public static readonly TimeSpan CloseEt = new TimeSpan(16, 0, 0);

		public static bool IsOpen(DateTime easternTime)
		{
			if (easternTime.DayOfWeek == DayOfWeek.Saturday || easternTime.DayOfWeek == DayOfWeek.Sunday)
				return false;

			TimeSpan t = easternTime.TimeOfDay;
			return t >= OpenEt && t <= CloseEt;
		}

		/// <summary>Converts UTC to US Eastern, falling back to the raw value if the zone is missing.</summary>
		public static DateTime ToEastern(DateTime utc)
		{
			try
			{
				return TimeZoneInfo.ConvertTimeFromUtc(
					DateTime.SpecifyKind(utc, DateTimeKind.Utc),
					TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
			}
			catch (Exception)
			{
				return utc;
			}
		}
	}

	/// <summary>
	/// Overnight levels (2026-12-15): when the index quote is stale, where the analysis should be centred.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The cash index stops at 16:00 ET while the futures trade almost round the clock. Before this, every
	/// overnight refresh analysed the chain at the closing SPX price, so the strike gammas, the regime
	/// (net gamma at price) and the distance terms of the strength score all described the close, however
	/// far ES had moved since. Open interest itself cannot be refreshed overnight - it is published once a
	/// day - but those price-dependent parts can: centre the analysis on the futures price minus the basis.
	/// </para>
	/// <para>
	/// Each contract keeps the implied volatility the chain gave it (sticky strike) and only its gamma is
	/// recomputed at the new price, with time to expiry advancing on the clock. The gamma flip is found by
	/// repricing across a grid in any case, so it moves little; walls, clusters, the regime and the scores
	/// are what follow the market.
	/// </para>
	/// <para>
	/// Never during a live cash session: there the measured basis and the quote are both current, and the
	/// basis would otherwise be derived from a price that was itself derived from the basis.
	/// </para>
	/// </remarks>
	public static class OvernightCentering
	{
		/// <summary>
		/// A quote this old is stale even inside cash hours: a holiday, a half day after 13:00, or a feed
		/// that stopped advancing. Cboe's delayed file is normally 15-16 minutes behind.
		/// </summary>
		public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromMinutes(45);

		/// <summary>A recentred price further than this fraction from the quote is bad data, not a market move.</summary>
		public const double MaxShiftFraction = 0.05;

		/// <summary>
		/// True when the index quote cannot describe the market now: outside cash hours, or older than
		/// <paramref name="staleAfter"/>. A quote with no timestamp is judged by the clock alone.
		/// </summary>
		public static bool IsUnderlyingStale(DateTime nowUtc, DateTime quoteUtc, TimeSpan staleAfter)
		{
			if (!CashSessionCalendar.IsOpen(CashSessionCalendar.ToEastern(nowUtc)))
				return true;

			return quoteUtc != DateTime.MinValue && nowUtc - quoteUtc > staleAfter;
		}

		/// <summary>
		/// The price to centre the analysis on, or NaN to keep the feed's quote; <paramref name="reason"/>
		/// says which and why, for the status line and diagnostics.
		/// </summary>
		/// <param name="quotedSpx">The index price the feed quoted (<see cref="ChainSnapshot.QuotedPrice"/>).</param>
		/// <param name="quoteUtc">When it was struck; MinValue when unknown.</param>
		/// <param name="futures">The latest futures price and its time.</param>
		/// <param name="basis">The basis that will translate the levels, resolved against the quote.</param>
		public static double CenteredSpot(double quotedSpx, DateTime quoteUtc, MarketObservation futures,
			BasisContext basis, DateTime nowUtc, TimeSpan staleAfter, out string reason)
		{
			if (!(quotedSpx > 0))
			{
				reason = "no index quote";
				return double.NaN;
			}

			if (!IsUnderlyingStale(nowUtc, quoteUtc, staleAfter))
			{
				reason = "index quote is live";
				return double.NaN;
			}

			if (basis == null || !basis.IsUsable || basis.Mode == BasisMode.None)
			{
				reason = "no basis to translate the futures price";
				return double.NaN;
			}

			if (!futures.IsValid)
			{
				reason = "no futures price";
				return double.NaN;
			}

			// Weekends and the daily futures break: the last futures print is still the market's latest
			// price, but only if it is newer than the index quote; otherwise there is nothing to add.
			if (quoteUtc != DateTime.MinValue && futures.TimestampUtc <= quoteUtc)
			{
				reason = "futures price is no newer than the index quote";
				return double.NaN;
			}

			double centered = futures.Price - basis.BasisPoints;

			if (!(centered > 0) || Math.Abs(centered - quotedSpx) > quotedSpx * MaxShiftFraction)
			{
				reason = string.Format(CultureInfo.InvariantCulture,
					"futures minus basis ({0:F2}) is implausibly far from the quote ({1:F2})", centered, quotedSpx);
				return double.NaN;
			}

			reason = string.Format(CultureInfo.InvariantCulture,
				"centred on {0:F2} = futures {1:F2} - basis {2:F2} ({3}); quote {4:F2}",
				centered, futures.Price, basis.BasisPoints, basis.Mode, quotedSpx);
			return centered;
		}
	}

	/// <summary>Everything the basis engine needs. Supplied by the host; the engine reads nothing itself.</summary>
	public sealed class BasisInputs
	{
		/// <summary>The cash index quote, stamped with the instant the feed says it belongs to.</summary>
		public MarketObservation Spx;

		/// <summary>
		/// Futures observations, ascending by time. The engine picks the one nearest the SPX stamp.
		/// </summary>
		/// <remarks>
		/// Supplied rather than fetched because only the host has market data. In NinjaTrader these
		/// come from the chart's own Bars series through documented APIs; nothing here parses a
		/// proprietary file.
		/// </remarks>
		public List<MarketObservation> FuturesHistory = new List<MarketObservation>();

		/// <summary>The most recent futures price, whatever its age.</summary>
		public MarketObservation LatestFutures;

		public DateTime NowUtc;

		/// <summary>The last trustworthy measurement, carried across refreshes by the host.</summary>
		public BasisContext PreviousMeasured;

		/// <summary>How stale the upstream SPX source may be before it was stamped. Usually unknown.</summary>
		public SourceLatencyStatus SourceLatency = SourceLatencyStatus.Unknown;

		/// <summary>Futures contract expiry, for the theoretical cost-of-carry figure.</summary>
		public DateTime FuturesExpiryDate;

		/// <summary>
		/// A spot level for the cash index that does not depend on a usable timestamped quote.
		/// </summary>
		/// <remarks>
		/// The theoretical fallback exists for the case where <see cref="Spx"/> is unusable, so it
		/// cannot itself be gated on <see cref="Spx"/> being usable -- that was the defect: carry
		/// needs a price to scale, not a synchronized observation, and requiring the latter meant
		/// the fallback could never fire in the one situation it was written for. The host sets
		/// this from the analysis underlying price, which is present whenever a chain parsed at
		/// all, even when the feed omitted its timestamp.
		/// </remarks>
		public double UnderlyingSpotHint;

		/// <summary>Recent futures volatility in points per minute, for the mismatch term. 0 uses the default.</summary>
		public double FuturesPointsPerMinute;

		/// <summary>Recent observed variation of the measured basis itself, in points. Feeds the age term.</summary>
		public double ObservedBasisVolatilityPoints;

		/// <summary>
		/// Raw live measurements the host accepted on earlier refreshes of this session, for
		/// smoothing. Order does not matter. Empty means the raw measurement is used as it is.
		/// </summary>
		/// <remarks>
		/// The host keeps these; the engine stays stateless. Each must be the
		/// <see cref="BasisContext.RawMeasuredBasisPoints"/> of an earlier measurement, stamped
		/// with that measurement's SPX quote time -- never an already-smoothed figure, or the
		/// median would be taken over medians.
		/// </remarks>
		public List<BasisSample> RecentMeasuredBasis = new List<BasisSample>();
	}

	/// <summary>
	/// Establishes the futures-minus-cash basis, with an honest error bar.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Pure and host-free so it can be tested exhaustively: no chart, no clock, no network. The
	/// host hands in observations and reads back a <see cref="BasisContext"/>.
	/// </para>
	/// <para><b>What the previous implementation did, and what changed.</b> The old
	/// <c>UpdateBasis</c> had a good instinct — it walked back to the chart bar current when Cboe
	/// stamped the payload, rather than differencing a live futures price against a delayed cash
	/// print — and that instinct is preserved as the pairing step. Three things are new:
	/// </para>
	/// <list type="number">
	/// <item><description>It had <b>no session awareness</b>. Overnight the Cboe cash quote freezes
	/// at the 16:00 print while the futures keep trading, so the difference absorbs the entire
	/// overnight move and is not a basis at all. It would grow until it breached a 1% sanity cap
	/// and then <b>silently snap to zero</b>, drawing SPX prices on an ES chart with no
	/// indication. Cash-session state is now a first-class input.</description></item>
	/// <item><description>It produced <b>no uncertainty of any kind</b>, so a level translated
	/// from a perfectly synchronized pair and one translated from a twelve-hour-old anchor looked
	/// identical.</description></item>
	/// <item><description>A measured figure and a fallback were <b>indistinguishable</b>
	/// downstream.</description></item>
	/// </list>
	/// </remarks>
	public sealed class BasisEngine
	{
		private readonly GammaEngineOptions options;

		public BasisEngine(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>Produces a basis from whatever observations are available.</summary>
		public BasisContext Resolve(BasisInputs inputs)
		{
			if (inputs == null)
				throw new ArgumentNullException("inputs");

			BasisContext ctx = new BasisContext
			{
				SourceLatency = inputs.SourceLatency,
				SpxObservationPrice = inputs.Spx.Price,
				SpxObservationTimestamp = inputs.Spx.TimestampUtc
			};

			// Evaluated at NOW, not at the quote's own stamp, because the question this gates is
			// "can a fresh synchronized measurement be taken at this moment". Whether the quote
			// itself was taken in session is covered by the quote-age check in TryMeasure.
			ctx.SpxCashSessionOpen = CashSessionCalendar.IsOpen(
				CashSessionCalendar.ToEastern(inputs.NowUtc));

			ComputeTheoretical(ctx, inputs);

			// ---- Manual and disabled --------------------------------------------
			if (options.BasisModePreference == BasisMode.None)
			{
				ctx.Mode = BasisMode.None;
				ctx.BasisPoints = 0;
				ctx.ConfidenceScore = 100;
				ctx.BasisTimestampUtc = inputs.NowUtc;
				return ctx;
			}

			if (options.BasisModePreference == BasisMode.Manual)
			{
				ctx.Mode = BasisMode.Manual;
				ctx.BasisPoints = options.ManualBasisPoints;
				ctx.BasisTimestampUtc = inputs.NowUtc;
				ctx.Uncertainty.Floor = options.BasisFloorUncertaintyPoints;
				ctx.UncertaintyPoints = ctx.Uncertainty.Total;
				ctx.ConfidenceScore = 100;   // the user asserted it
				return ctx;
			}

			// ---- Try a genuine synchronized measurement --------------------------
			bool measured = TryMeasure(ctx, inputs);

			if (!measured)
			{
				if (!TryAnchor(ctx, inputs) && !TryTheoretical(ctx, inputs))
				{
					ctx.Mode = BasisMode.Unavailable;
					ctx.BasisPoints = 0;
					ctx.UncertaintyPoints = 0;
					ctx.ConfidenceScore = 0;
					ctx.Warnings.Add("No basis could be established. Levels remain in SPX space.");
					return ctx;
				}
			}

			ctx.Age = inputs.NowUtc - ctx.BasisTimestampUtc;

			if (ctx.Age < TimeSpan.Zero)
				ctx.Age = TimeSpan.Zero;

			ComputeUncertainty(ctx, inputs);
			ComputeConfidence(ctx, inputs);

			return ctx;
		}

		/// <summary>
		/// Attempts a measurement by pairing the SPX quote with the futures observation nearest it
		/// in market time.
		/// </summary>
		/// <remarks>
		/// The pairing is the whole point. Differencing a live futures price against a delayed
		/// cash print does not measure a basis; it measures the delay. A measurement is only
		/// accepted when the cash session is open, the SPX quote is not stale, and a futures
		/// observation exists within <see cref="GammaEngineOptions.BasisMaxTimestampGapSeconds"/>
		/// of the SPX stamp.
		/// </remarks>
		private bool TryMeasure(BasisContext ctx, BasisInputs inputs)
		{
			if (!inputs.Spx.IsValid)
			{
				ctx.Warnings.Add("No usable SPX quote.");
				return false;
			}

			if (!ctx.SpxCashSessionOpen)
			{
				ctx.Warnings.Add("SPX cash session is closed; a live measurement would be the "
					+ "overnight futures move, not a basis.");
				return false;
			}

			TimeSpan spxAge = inputs.NowUtc - inputs.Spx.TimestampUtc;

			if (spxAge.TotalMinutes > options.BasisMaxSpxQuoteAgeMinutes)
			{
				ctx.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
					"SPX quote is {0:F0} minutes old, beyond the {1:F0} minute limit for a measurement.",
					spxAge.TotalMinutes, options.BasisMaxSpxQuoteAgeMinutes));
				return false;
			}

			MarketObservation best = default(MarketObservation);
			double bestGap = double.MaxValue;

			for (int i = 0; i < inputs.FuturesHistory.Count; i++)
			{
				MarketObservation o = inputs.FuturesHistory[i];

				if (!o.IsValid)
					continue;

				double gap = Math.Abs((o.TimestampUtc - inputs.Spx.TimestampUtc).TotalSeconds);

				if (gap < bestGap)
				{
					bestGap = gap;
					best = o;
				}
			}

			if (!best.IsValid)
			{
				ctx.Warnings.Add("No futures observation available to pair with the SPX quote.");
				return false;
			}

			if (bestGap > options.BasisMaxTimestampGapSeconds)
			{
				ctx.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
					"Nearest futures observation is {0:F0}s from the SPX quote, beyond the {1:F0}s "
					+ "limit for a measurement.", bestGap, options.BasisMaxTimestampGapSeconds));
				return false;
			}

			double raw = best.Price - inputs.Spx.Price;

			// A basis is carry minus dividends over at most a quarter. Anything far outside that
			// is not a basis, it is a mispairing or a bad quote, and accepting it would move every
			// level by that amount.
			if (Math.Abs(raw) > inputs.Spx.Price * options.BasisMaxPlausibleFraction)
			{
				ctx.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
					"Measured difference of {0:F1} points exceeds the plausible band; rejected.", raw));
				return false;
			}

			// The band above is too coarse to catch a mispairing: at SPX 7600 it admits +-76
			// points, and a delayed cash print differenced against a live futures price lands well
			// inside that. Carry is known independently of both quotes, so it is the reference that
			// can actually tell a basis from a delay.
			if (ctx.TheoreticalAvailable && options.BasisMaxTheoreticalDisagreementPoints > 0)
			{
				double disagreement = Math.Abs(raw - ctx.TheoreticalBasisPoints);

				if (disagreement > options.BasisMaxTheoreticalDisagreementPoints)
				{
					ctx.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
						"Measured basis of {0:F1} points disagrees with cost of carry ({1:F1}) by "
						+ "{2:F1} points, beyond the {3:F1} point limit; this is the source delay, "
						+ "not a basis. Rejected.",
						raw, ctx.TheoreticalBasisPoints, disagreement,
						options.BasisMaxTheoreticalDisagreementPoints));
					return false;
				}
			}

			ctx.Mode = BasisMode.MeasuredLive;
			ctx.RawMeasuredBasisPoints = raw;

			int samples;
			ctx.BasisPoints = Smooth(raw, inputs, out samples);
			ctx.SmoothedSampleCount = samples;
			ctx.BasisTimestampUtc = inputs.Spx.TimestampUtc;
			ctx.EsObservationPrice = best.Price;
			ctx.EsObservationTimestamp = best.TimestampUtc;
			ctx.TimestampDifference = best.TimestampUtc - inputs.Spx.TimestampUtc;

			return true;
		}

		/// <summary>Carries the last trustworthy measurement forward, clearly labelled.</summary>
		/// <summary>
		/// The median of this measurement and the session's recent ones, or the raw figure when
		/// there are too few to smooth.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The true basis is carry minus dividends and barely moves inside a session: a 50 point
		/// index move changes it by about 0.15 points, and a day of decay by under a point. A
		/// single paired difference is far noisier than that -- the futures bar closes up to half
		/// a minute from the cash quote, and the cash index itself lags its components -- so a
		/// raw measurement moved every level by several points from one refresh to the next
		/// (27-30 October 2026: 19 moves of 2 points or more per hour) while the structure
		/// underneath had not moved at all.
		/// </para>
		/// <para>
		/// A median rather than a mean, so one bad pairing -- the first print after the open,
		/// when half the index has not traded yet -- cannot drag the figure.
		/// </para>
		/// </remarks>
		private double Smooth(double raw, BasisInputs inputs, out int samples)
		{
			samples = 1;

			if (options.BasisSmoothingWindowMinutes <= 0 || inputs.RecentMeasuredBasis == null
				|| inputs.RecentMeasuredBasis.Count == 0)
				return raw;

			DateTime stamp = inputs.Spx.TimestampUtc;
			DateTime oldest = stamp.AddMinutes(-options.BasisSmoothingWindowMinutes);
			DateTime sessionDay = CashSessionCalendar.ToEastern(stamp).Date;

			List<double> values = new List<double>(inputs.RecentMeasuredBasis.Count + 1);
			values.Add(raw);

			for (int i = 0; i < inputs.RecentMeasuredBasis.Count; i++)
			{
				BasisSample s = inputs.RecentMeasuredBasis[i];

				// Strictly earlier: the same quote measured twice is one measurement.
				if (s.TimestampUtc >= stamp || s.TimestampUtc < oldest)
					continue;

				if (double.IsNaN(s.BasisPoints) || double.IsInfinity(s.BasisPoints))
					continue;

				// Never across sessions. Overnight the basis steps (dividends go ex at the open).
				if (CashSessionCalendar.ToEastern(s.TimestampUtc).Date != sessionDay)
					continue;

				values.Add(s.BasisPoints);
			}

			if (values.Count < Math.Max(2, options.BasisSmoothingMinimumSamples))
				return raw;

			values.Sort();
			samples = values.Count;

			int mid = values.Count / 2;

			return values.Count % 2 == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]);
		}

		private bool TryAnchor(BasisContext ctx, BasisInputs inputs)
		{
			BasisContext previous = inputs.PreviousMeasured;

			if (previous == null || !previous.IsMeasured || previous.BasisTimestampUtc == DateTime.MinValue)
				return false;

			TimeSpan age = inputs.NowUtc - previous.BasisTimestampUtc;

			if (age.TotalMinutes > options.BasisMaxAnchorAgeMinutes)
			{
				ctx.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
					"Last measured basis is {0:F0} minutes old, beyond the {1:F0} minute anchor limit.",
					age.TotalMinutes, options.BasisMaxAnchorAgeMinutes));
				return false;
			}

			ctx.Mode = BasisMode.Anchored;
			ctx.BasisPoints = previous.BasisPoints;
			ctx.BasisTimestampUtc = previous.BasisTimestampUtc;
			ctx.EsObservationPrice = previous.EsObservationPrice;
			ctx.EsObservationTimestamp = previous.EsObservationTimestamp;
			ctx.TimestampDifference = previous.TimestampDifference;

			ctx.Warnings.Add("Using the last measured basis, carried forward. Not a fresh measurement.");

			return true;
		}

		/// <summary>Cost of carry from stated assumptions. Explicitly not a measurement.</summary>
		private bool TryTheoretical(BasisContext ctx, BasisInputs inputs)
		{
			if (!ctx.TheoreticalAvailable || !options.BasisAllowTheoreticalFallback)
				return false;

			ctx.Mode = BasisMode.TheoreticalFallback;
			ctx.BasisPoints = ctx.TheoreticalBasisPoints;
			ctx.BasisTimestampUtc = inputs.NowUtc;

			ctx.Warnings.Add("THEORETICAL basis from cost-of-carry assumptions. Nothing was measured.");

			return true;
		}

		private void ComputeTheoretical(BasisContext ctx, BasisInputs inputs)
		{
			if (inputs.FuturesExpiryDate == DateTime.MinValue)
				return;

			// Deliberately NOT gated on inputs.Spx.IsValid. Carry scales a price level; it does
			// not need a synchronized observation. Gating it on the quote meant the fallback was
			// unavailable in exactly the case it exists for -- a feed that returned a chain but no
			// usable timestamp -- so the basis silently resolved to Unavailable and every level
			// was drawn in SPX space on a futures chart.
			double spot = inputs.Spx.IsValid && inputs.Spx.Price > 0
				? inputs.Spx.Price
				: inputs.UnderlyingSpotHint;

			if (spot <= 0)
				return;

			double years = (inputs.FuturesExpiryDate - CashSessionCalendar.ToEastern(inputs.NowUtc)).TotalDays / 365.0;

			if (years <= 0)
				return;

			ctx.TheoreticalBasisPoints = spot
				* (Math.Exp((options.RiskFreeRate - options.DividendYield) * years) - 1.0);

			ctx.TheoreticalAvailable = true;
		}

		/// <summary>
		/// Builds the error bar from named, conservative components.
		/// </summary>
		/// <remarks>
		/// Deliberately additive rather than a root-sum-of-squares. The components are not
		/// independent errors around a known value; several of them are one-sided ignorance about
		/// how much could have changed, and adding them is the conservative reading. Claiming a
		/// statistical combination would be claiming a precision the inputs do not support.
		/// </remarks>
		private void ComputeUncertainty(BasisContext ctx, BasisInputs inputs)
		{
			BasisUncertaintyComponents u = ctx.Uncertainty;

			u.Floor = options.BasisFloorUncertaintyPoints;

			double pointsPerMinute = inputs.FuturesPointsPerMinute > 0
				? inputs.FuturesPointsPerMinute
				: options.BasisDefaultFuturesPointsPerMinute;

			// How far the futures could have moved across the pairing gap.
			u.TimestampMismatch = Math.Abs(ctx.TimestampDifference.TotalMinutes) * pointsPerMinute;

			// A median of n independent pairings carries about 1/sqrt(n) of one pairing's error.
			if (ctx.Mode == BasisMode.MeasuredLive && ctx.SmoothedSampleCount > 1)
				u.TimestampMismatch /= Math.Sqrt(ctx.SmoothedSampleCount);

			// How far the basis itself could have drifted since it was measured. The basis moves
			// far more slowly than price - it is carry minus dividends - so this uses an observed
			// basis-drift rate, not the futures' own volatility.
			double driftPerHour = inputs.ObservedBasisVolatilityPoints > 0
				? inputs.ObservedBasisVolatilityPoints
				: options.BasisDefaultDriftPointsPerHour;

			u.Age = ctx.Mode == BasisMode.MeasuredLive
				? 0.0
				: Math.Max(0.0, ctx.Age.TotalHours) * driftPerHour;

			// Where a measurement and the theory disagree, at least one is wrong by that much.
			if (ctx.TheoreticalAvailable && ctx.Mode != BasisMode.TheoreticalFallback)
				u.Disagreement = Math.Abs(ctx.BasisPoints - ctx.TheoreticalBasisPoints)
					* options.BasisDisagreementFactor;

			// The SPX quote may be older than its own stamp claims, and by an unknown amount.
			if (ctx.SourceLatency == SourceLatencyStatus.Unknown)
				u.UnknownSourceLatency = options.BasisUnknownLatencyPoints;

			// Cash closed means the pairing cannot be refreshed at all.
			if (!ctx.SpxCashSessionOpen && ctx.Mode != BasisMode.Manual && ctx.Mode != BasisMode.None)
				u.SessionMismatch = options.BasisClosedSessionPoints;

			ctx.UncertaintyPoints = u.Total;
		}

		/// <summary>
		/// 0-100 trust in the translation.
		/// </summary>
		/// <remarks>
		/// Starts from a ceiling set by the mode — a theoretical figure can never be as trustworthy
		/// as a synchronized measurement, however small its error bar happens to look — then
		/// multiplies down for age, pairing gap and uncertainty relative to the strike grid.
		/// <b>This never touches LevelStrengthScore.</b> A weak basis makes a level harder to place,
		/// not less structurally important.
		/// </remarks>
		private void ComputeConfidence(BasisContext ctx, BasisInputs inputs)
		{
			double ceiling;

			switch (ctx.Mode)
			{
				case BasisMode.MeasuredLive: ceiling = 100; break;
				case BasisMode.Anchored: ceiling = 75; break;
				case BasisMode.TheoreticalFallback: ceiling = 40; break;
				case BasisMode.Manual: ceiling = 100; break;
				case BasisMode.None: ceiling = 100; break;
				default: ceiling = 0; break;
			}

			double score = ceiling;

			// Pairing gap, relative to what still counts as a measurement.
			double gapSeconds = Math.Abs(ctx.TimestampDifference.TotalSeconds);

			if (options.BasisMaxTimestampGapSeconds > 0)
				score *= CurveQuality.Clamp01(1.0 - 0.5 * gapSeconds / options.BasisMaxTimestampGapSeconds);

			// Age, relative to the anchor limit.
			if (options.BasisMaxAnchorAgeMinutes > 0 && ctx.Mode != BasisMode.Manual && ctx.Mode != BasisMode.None)
				score *= CurveQuality.Clamp01(1.0 - 0.7 * ctx.Age.TotalMinutes / options.BasisMaxAnchorAgeMinutes);

			// Uncertainty measured against the strike grid: an error bar wider than the strike
			// spacing means the translation cannot distinguish adjacent structures.
			double reference = Math.Max(1.0, options.BasisUncertaintyReferencePoints);
			score *= CurveQuality.Clamp01(1.0 - 0.6 * ctx.UncertaintyPoints / reference);

			if (!ctx.SpxCashSessionOpen && ctx.Mode != BasisMode.Manual && ctx.Mode != BasisMode.None)
				score *= options.BasisClosedSessionConfidenceFactor;

			ctx.ConfidenceScore = CurveQuality.Clamp01(score / 100.0) * 100.0;

			if (ctx.ConfidenceScore < options.BasisLowConfidenceWarningScore)
				ctx.Warnings.Add(string.Format(CultureInfo.InvariantCulture,
					"Basis confidence is {0:F0}/100. Translated prices carry at least +/-{1:F2} points "
					+ "of placement error.", ctx.ConfidenceScore, ctx.UncertaintyPoints));
		}
	}
}
