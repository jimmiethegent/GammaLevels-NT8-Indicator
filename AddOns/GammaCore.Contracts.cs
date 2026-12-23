using System;
using System.Collections.Generic;

namespace GammaLevels.Core
{
	/// <summary>Where a contract's canonical gamma came from.</summary>
	public enum GammaSource
	{
		/// <summary>No usable gamma could be established.</summary>
		None = 0,

		/// <summary>Black-Scholes, computed here from the resolved implied volatility.</summary>
		Calculated = 1,

		/// <summary>The value published by the feed, used only when Black-Scholes was impossible.</summary>
		Published = 2
	}

	/// <summary>How the implied volatility used for repricing was obtained.</summary>
	/// <remarks>
	/// Kept per contract rather than aggregated, because the difference between a chain that
	/// is 95% Direct and one that is 40% Interpolated is the difference between a level worth
	/// acting on and a level worth ignoring, and that judgement belongs to the reader.
	/// </remarks>
	public enum IvResolutionMethod
	{
		/// <summary>No implied volatility is available and none could be reconstructed.</summary>
		Unavailable = 0,

		/// <summary>The feed published a usable implied volatility.</summary>
		Direct = 1,

		/// <summary>Interpolated across log-moneyness from neighbours in the same expiry and right.</summary>
		Interpolated = 2,

		/// <summary>Recovered by numerically inverting Black-Scholes gamma against the published gamma.</summary>
		InvertedFromPublishedGamma = 3
	}

	/// <summary>Option right. Explicit rather than a bool, so call sites read as finance.</summary>
	public enum OptionRight
	{
		Call = 0,
		Put = 1
	}

	/// <summary>Facts about one contract that a reader might need to discount it.</summary>
	[Flags]
	public enum ContractFlags
	{
		None = 0,

		/// <summary>The feed published no implied volatility, or published zero.</summary>
		MissingIv = 1 << 0,

		/// <summary>The feed published no open interest, or published zero.</summary>
		MissingOpenInterest = 1 << 1,

		/// <summary>The feed published no gamma, or published zero.</summary>
		MissingPublishedGamma = 1 << 2,

		/// <summary>Time to expiry was at or below zero before flooring.</summary>
		Expired = 1 << 3,

		/// <summary>Time to expiry was floored to <see cref="GammaEngineOptions.MinYearsToExpiry"/>.</summary>
		TimeFloored = 1 << 4,

		/// <summary>Open interest exceeded the sanity ceiling and was clamped.</summary>
		OpenInterestClamped = 1 << 5,

		/// <summary>Implied volatility fell outside the plausible band and was rejected.</summary>
		ImpliedVolOutOfRange = 1 << 6,

		/// <summary>Excluded from every calculation: no gamma could be established at all.</summary>
		Excluded = 1 << 7
	}

	/// <summary>
	/// One option contract, normalized into exactly the fields the gamma model needs, plus the
	/// provenance needed to explain the number afterwards.
	/// </summary>
	/// <remarks>
	/// Mutable and class-typed on purpose. A chain is thousands of these, they are built once by
	/// <see cref="ChainNormalizer"/> and then read many times by the curve builder; making them
	/// immutable structs would mean copying them through every hot loop.
	/// </remarks>
	public sealed class OptionContract
	{
		// ---- Identity ----------------------------------------------------------
		public string Symbol;
		public string Root;
		public double Strike;
		public OptionRight Right;
		public DateTime ExpiryEt;

		/// <summary>Whole calendar days to expiry. 0 means "expires today".</summary>
		public int DaysToExpiry;

		/// <summary>Annualized time to expiry, already floored. Never zero or negative.</summary>
		public double YearsToExpiry;

		// ---- Feed values, exactly as published ---------------------------------
		public double OpenInterest;
		public double Volume;
		public double Bid;
		public double Ask;
		public double PublishedDelta;

		/// <summary>Gamma as published by the feed. Retained always, never overwritten.</summary>
		public double PublishedGamma;

		/// <summary>Implied volatility as published, before any recovery. May be zero.</summary>
		public double OriginalIv;

		// ---- Resolved values ---------------------------------------------------
		/// <summary>The implied volatility actually used for repricing. Zero when unresolvable.</summary>
		public double ResolvedIv;

		public IvResolutionMethod IvResolution;

		/// <summary>Black-Scholes gamma at the reference underlying price, from <see cref="ResolvedIv"/>.</summary>
		public double CalculatedGamma;

		/// <summary>The gamma the model actually uses at the reference price.</summary>
		public double CanonicalGamma;

		public GammaSource GammaSource;
		public ContractFlags Flags;

		/// <summary>
		/// Index of the primitive expiration bucket this contract belongs to, or -1.
		/// </summary>
		/// <remarks>
		/// Assigned by <see cref="BucketSet.Assign"/>. Primitive buckets are disjoint by
		/// construction, so a contract is in exactly one of them or in none.
		/// </remarks>
		public int PrimitiveBucketIndex = -1;

		public bool IsCall { get { return Right == OptionRight.Call; } }

		public double Mid { get { return Ask > 0 && Bid >= 0 ? (Bid + Ask) / 2.0 : 0.0; } }

		/// <summary>True when this contract can be repriced at a hypothetical underlying price.</summary>
		/// <remarks>
		/// Repricing needs a volatility, which is why this is <see cref="ResolvedIv"/> and not
		/// <see cref="CanonicalGamma"/>. A contract with a published gamma but no recoverable IV
		/// is a fixed number, not a function of spot, and cannot honestly appear on a curve of
		/// hypothetical prices.
		/// </remarks>
		public bool IsRepriceable
		{
			get { return ResolvedIv > 0 && YearsToExpiry > 0 && (Flags & ContractFlags.Excluded) == 0; }
		}

		/// <summary>Signed difference between what we calculated and what the feed published.</summary>
		public double GammaDifference { get { return CalculatedGamma - PublishedGamma; } }

		/// <summary>
		/// <see cref="GammaDifference"/> as a fraction of the published value, or NaN when the
		/// feed published nothing to compare against.
		/// </summary>
		public double GammaDifferencePct
		{
			get { return PublishedGamma > 0 ? (CalculatedGamma - PublishedGamma) / PublishedGamma : double.NaN; }
		}

		public override string ToString()
		{
			return string.Format(System.Globalization.CultureInfo.InvariantCulture,
				"{0} K={1:F0} {2} dte={3} oi={4:F0} iv={5:F4}({6}) g={7:F6}[{8}]",
				Symbol, Strike, Right, DaysToExpiry, OpenInterest, ResolvedIv, IvResolution,
				CanonicalGamma, GammaSource);
		}
	}

	/// <summary>An option chain reduced to normalized contracts plus the state of the world it was read in.</summary>
	public sealed class ChainSnapshot
	{
		/// <summary>Feed symbol, e.g. "_SPX".</summary>
		public string Symbol;

		/// <summary>Underlying price the feed reported. For _SPX this is the cash index.</summary>
		public double UnderlyingPrice;

		/// <summary>Timestamp the feed stamped on the payload.</summary>
		public DateTime FeedTimeUtc;

		/// <summary>
		/// When the underlying price in the payload was actually struck (Cboe 'last_trade_time',
		/// Eastern), or MinValue when the feed omits it.
		/// </summary>
		/// <remarks>
		/// Added 2026-10-05. <see cref="FeedTimeUtc"/> is when Cboe generated the file - wall clock -
		/// while the delayed feed's prices are about 15 minutes older. Pairing a futures price at
		/// FeedTimeUtc with this SPX price therefore measured basis PLUS the futures move over the
		/// delay. The basis measurement must use this stamp.
		/// </remarks>
		public DateTime UnderlyingQuoteTimeUtc;

		/// <summary>
		/// True once <see cref="Recenter"/> moved <see cref="UnderlyingPrice"/> away from the feed's quote.
		/// </summary>
		/// <remarks>
		/// Added 2026-12-15 for overnight levels. Outside the cash session the index does not trade, so the
		/// feed's price is the close; the analysis is then run at the futures price minus the basis instead.
		/// </remarks>
		public bool IsRecentered;

		/// <summary>The feed's own underlying price, kept when <see cref="Recenter"/> replaced it; else 0.</summary>
		public double QuotedUnderlyingPrice;

		/// <summary>
		/// The price the feed actually quoted, recentred or not. The basis is measured against this, never
		/// against the recentred price: that one was derived from the basis.
		/// </summary>
		public double QuotedPrice
		{
			get { return IsRecentered ? QuotedUnderlyingPrice : UnderlyingPrice; }
		}

		/// <summary>
		/// Runs the analysis at <paramref name="price"/> instead of the feed's quote, keeping the quote in
		/// <see cref="QuotedUnderlyingPrice"/>. Must precede normalization: every contract's gamma is
		/// computed at <see cref="UnderlyingPrice"/>, with its own implied volatility (sticky strike).
		/// </summary>
		public void Recenter(double price)
		{
			if (IsNormalized)
				throw new InvalidOperationException("Recenter must run before the chain is normalized.");

			if (!(price > 0) || double.IsInfinity(price))
				throw new ArgumentOutOfRangeException("price", "A recentred price must be positive.");

			if (!IsRecentered)
			{
				QuotedUnderlyingPrice = UnderlyingPrice;
				IsRecentered = true;
			}

			UnderlyingPrice = price;
		}

		/// <summary>
		/// When the open interest was seen, if the feed sent none and <see cref="OpenInterestStore"/> filled in the
		/// last figures; MinValue when it is the feed's own. Added 2026-12-21.
		/// </summary>
		public DateTime OpenInterestFromUtc;

		/// <summary>When this snapshot was parsed.</summary>
		public DateTime ParsedUtc;

		/// <summary>Eastern wall-clock time used to compute days and years to expiry.</summary>
		public DateTime AsOfEt;

		public List<OptionContract> Contracts = new List<OptionContract>();

		/// <summary>Contracts present in the payload before any strike or expiry filtering.</summary>
		public int TotalContractsInPayload;

		/// <summary>Lowest and highest strike that survived the load filter. Bounds coverage checks.</summary>
		public double MinStrikeLoaded;
		public double MaxStrikeLoaded;

		/// <summary>
		/// Open-interest weighted mean implied volatility of the loaded contracts.
		/// </summary>
		/// <remarks>
		/// Set by <see cref="ChainNormalizer"/>. Used to size the strike coverage a curve needs,
		/// which depends on how far gamma actually reaches at this chain's volatility rather than
		/// on a fixed percentage of spot.
		/// </remarks>
		public double RepresentativeIv;

		/// <summary>Longest time to expiry loaded, in years. Sizes the coverage requirement.</summary>
		public double MaxYearsToExpiry;

		/// <summary>
		/// Coverage statistics for this chain. Populated by <see cref="ChainNormalizer.Normalize"/>.
		/// </summary>
		/// <remarks>
		/// Lives on the snapshot rather than only being returned, so a normalized chain is
		/// internally complete. Previously a caller had to remember a second call to compute
		/// the statistics that confidence depends on, and forgetting it produced a silently
		/// wrong score rather than an error.
		/// </remarks>
		public ChainCoverage Coverage;

		/// <summary>True once <see cref="ChainNormalizer.Normalize"/> has run over this chain.</summary>
		public bool IsNormalized;

		/// <summary>
		/// Gap between the timestamp the feed stamped on the payload and the moment we parsed it.
		/// </summary>
		/// <remarks>
		/// This is a <b>known</b> quantity. It is not the age of the market data — see
		/// <see cref="SourceLatency"/>.
		/// </remarks>
		public TimeSpan FeedStampToParseGap { get { return ParsedUtc - FeedTimeUtc; } }

		/// <summary>How long ago this snapshot object was obtained, as of <paramref name="utcNow"/>.</summary>
		public TimeSpan SnapshotAge(DateTime utcNow)
		{
			return utcNow - ParsedUtc;
		}

		/// <summary>
		/// Total age we can actually demonstrate: from the feed's own timestamp to now.
		/// </summary>
		/// <remarks>
		/// A <b>lower bound</b> on how stale the market data is, never the true figure, because
		/// it excludes <see cref="SourceLatency"/>.
		/// </remarks>
		public TimeSpan KnownDataAge(DateTime utcNow)
		{
			return utcNow - FeedTimeUtc;
		}

		/// <summary>
		/// How delayed the upstream market data was before the feed stamped it.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Null means <b>unknown</b>, which is the honest answer for the Cboe delayed-quote
		/// endpoint: it is documented as delayed, but the payload does not state by how much and
		/// nothing in it allows the delay to be measured. An invented figure here would be
		/// indistinguishable from a measured one everywhere downstream.
		/// </para>
		/// <para>
		/// A snapshot received two seconds ago is not two-second-old market data. Keeping the
		/// two apart is the whole reason this field exists rather than a single "age".
		/// </para>
		/// </remarks>
		public TimeSpan? SourceLatency;

		/// <summary>Where <see cref="SourceLatency"/> came from, if anywhere.</summary>
		public SourceLatencyStatus SourceLatencyStatus = SourceLatencyStatus.Unknown;

		/// <summary>Plain-language statement of what is and is not known about staleness.</summary>
		public string DescribeFreshness(DateTime utcNow)
		{
			string latency;

			switch (SourceLatencyStatus)
			{
				case SourceLatencyStatus.Measured:
					latency = string.Format(System.Globalization.CultureInfo.InvariantCulture,
						"{0:F1} min (measured)", SourceLatency.Value.TotalMinutes);
					break;

				case SourceLatencyStatus.Declared:
					latency = string.Format(System.Globalization.CultureInfo.InvariantCulture,
						"{0:F1} min (declared by the source, not measured)", SourceLatency.Value.TotalMinutes);
					break;

				default:
					latency = "UNKNOWN";
					break;
			}

			return string.Format(System.Globalization.CultureInfo.InvariantCulture,
				"snapshot age {0:F1} min | feed stamp to parse {1:F1} min | known data age {2:F1} min "
				+ "| upstream source latency {3} => true staleness is at least the known age",
				SnapshotAge(utcNow).TotalMinutes, FeedStampToParseGap.TotalMinutes,
				KnownDataAge(utcNow).TotalMinutes, latency);
		}
	}

	/// <summary>Provenance of <see cref="ChainSnapshot.SourceLatency"/>.</summary>
	public enum SourceLatencyStatus
	{
		/// <summary>Not determinable from the data. The only honest default.</summary>
		Unknown = 0,

		/// <summary>Stated by the source or by configuration, but not independently verified.</summary>
		Declared = 1,

		/// <summary>Measured against an independent clock or reference price.</summary>
		Measured = 2
	}

	/// <summary>Parses OCC-style option symbols such as <c>SPXW260918C07600000</c>.</summary>
	public static class OccSymbol
	{
		/// <summary>
		/// Splits root, expiry date, right and strike out of an OCC symbol.
		/// </summary>
		/// <remarks>
		/// The root is everything before the first digit, so this handles roots of any length
		/// (SPX, SPXW, NDX, NDXP) without a table. The tail is fixed width: yymmdd, C or P, then
		/// an eight-digit strike in thousandths.
		/// </remarks>
		public static bool TryParse(string symbol, out string root, out DateTime expiryDate,
			out OptionRight right, out double strike)
		{
			root = null;
			expiryDate = DateTime.MinValue;
			right = OptionRight.Call;
			strike = 0;

			if (string.IsNullOrEmpty(symbol))
				return false;

			int i = 0;
			while (i < symbol.Length && !char.IsDigit(symbol[i]))
				i++;

			// Root must be non-empty and the fixed-width tail must be complete: 6 date + 1 right
			// + 8 strike = 15 characters.
			if (i == 0 || symbol.Length - i < 15)
				return false;

			root = symbol.Substring(0, i);

			int year, month, day;
			if (!int.TryParse(symbol.Substring(i, 2), out year)
				|| !int.TryParse(symbol.Substring(i + 2, 2), out month)
				|| !int.TryParse(symbol.Substring(i + 4, 2), out day))
				return false;

			if (month < 1 || month > 12 || day < 1 || day > 31)
				return false;

			try { expiryDate = new DateTime(2000 + year, month, day); }
			catch (ArgumentOutOfRangeException) { return false; }

			char cp = symbol[i + 6];
			if (cp != 'C' && cp != 'P')
				return false;

			right = cp == 'C' ? OptionRight.Call : OptionRight.Put;

			long strikeRaw;
			if (!long.TryParse(symbol.Substring(i + 7, 8), out strikeRaw))
				return false;

			strike = strikeRaw / 1000.0;
			return strike > 0;
		}
	}
}
