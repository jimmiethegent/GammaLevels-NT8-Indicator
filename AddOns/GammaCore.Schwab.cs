using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>
	/// Reads a Schwab Trader API <c>/marketdata/v1/chains</c> response into a <see cref="ChainSnapshot"/>
	/// (added 2026-12-09).
	/// </summary>
	/// <remarks>
	/// <para>
	/// The user's own Schwab account, as a second source beside Cboe's public delayed file. On
	/// 2026-12-09 Cboe served the previous session's quotes all morning under a fresh timestamp;
	/// Schwab's chain is real time for an account holder and needs no browser-header workaround.
	/// </para>
	/// <para>
	/// The layout differs from Cboe's flat array: <c>callExpDateMap</c> and <c>putExpDateMap</c>
	/// map "yyyy-MM-dd:dte" to strike to a one-element array of contract objects. Every contract
	/// still carries an OCC symbol (with the root padded by spaces, e.g. <c>SPXW  261218C07200000</c>),
	/// so identity, expiry and settlement go through exactly the same code as Cboe's rows.
	/// </para>
	/// <para>
	/// Unit differences handled here, so nothing downstream knows which feed it was:
	/// <c>volatility</c> is in percent (Cboe: a fraction); missing values are published as
	/// <c>-999.0</c> or <c>"NaN"</c>, both of which read as zero/negative and are treated as missing
	/// by <see cref="ChainNormalizer"/>.
	/// </para>
	/// </remarks>
	public sealed class SchwabChainParser
	{
		private readonly GammaEngineOptions options;

		public SchwabChainParser(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>True when <paramref name="json"/> is a Schwab chain response rather than Cboe's file.</summary>
		public static bool IsSchwabPayload(string json)
		{
			return !string.IsNullOrEmpty(json)
				&& json.IndexOf("\"callExpDateMap\"", StringComparison.Ordinal) >= 0;
		}

		/// <summary>Parses a response, keeping contracts inside a strike half-range and expiry window.</summary>
		/// <param name="json">Raw response body.</param>
		/// <param name="nowEt">Eastern wall clock to measure expiry against.</param>
		/// <param name="strikeHalfRangePoints">Half-width of the strike population in index points.</param>
		public ChainSnapshot Parse(string json, DateTime nowEt, double strikeHalfRangePoints)
		{
			if (string.IsNullOrEmpty(json))
				throw new ArgumentException("Empty payload.", "json");

			string status = CboeChainParser.ReadStringValue(json, "\"status\"", 0);

			if (status != null && !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
				throw new FormatException("Schwab returned status " + status + ".");

			ChainSnapshot snap = new ChainSnapshot
			{
				ParsedUtc = options.UtcNow(),
				AsOfEt = nowEt,
				MinStrikeLoaded = double.MaxValue,
				MaxStrikeLoaded = double.MinValue,
				Symbol = CboeChainParser.ReadStringValue(json, "\"symbol\"", 0)
			};

			int callMap = json.IndexOf("\"callExpDateMap\"", StringComparison.Ordinal);
			int putMap = json.IndexOf("\"putExpDateMap\"", StringComparison.Ordinal);

			if (callMap < 0 || putMap < 0)
				throw new FormatException("Payload did not contain callExpDateMap and putExpDateMap.");

			// ---- Underlying ---------------------------------------------------------
			// The 'underlying' block (present with includeUnderlyingQuote=true) carries the quote
			// and when it was struck. Read only inside it: 'last' and 'quoteTime' are also contract
			// field names. The top-level 'underlyingPrice' is the fallback.
			double spot = 0;
			DateTime quoteUtc = DateTime.MinValue;

			int underlyingKey = json.IndexOf("\"underlying\"", StringComparison.Ordinal);

			if (underlyingKey >= 0 && underlyingKey < Math.Min(callMap, putMap))
			{
				int objStart = json.IndexOf('{', underlyingKey);
				int nextComma = json.IndexOf(',', underlyingKey);

				// "underlying": null is legal; only read an object that actually opens here.
				if (objStart > 0 && (nextComma < 0 || objStart < nextComma))
				{
					int objEnd = CboeChainParser.FindMatching(json, objStart, '{', '}');

					if (objEnd > objStart)
					{
						spot = CboeChainParser.ReadDoubleValue(json, "\"last\"", objStart, objEnd);

						if (spot <= 0)
							spot = CboeChainParser.ReadDoubleValue(json, "\"mark\"", objStart, objEnd);

						double quoteMs = CboeChainParser.ReadDoubleValue(json, "\"quoteTime\"", objStart, objEnd);

						if (quoteMs <= 0)
							quoteMs = CboeChainParser.ReadDoubleValue(json, "\"tradeTime\"", objStart, objEnd);

						if (quoteMs > 0)
							quoteUtc = FromUnixMs(quoteMs);
					}
				}
			}

			if (spot <= 0)
				spot = ReadTopLevelDouble(json, "\"underlyingPrice\"", Math.Min(callMap, putMap));

			if (spot <= 0)
				throw new FormatException("Payload did not contain a usable underlying price.");

			snap.UnderlyingPrice = spot;

			// Schwab stamps no generation time on the response. It is produced on request, so the
			// moment it was parsed stands in; the quote time above is the one that measures age.
			snap.FeedTimeUtc = snap.ParsedUtc;

			if (quoteUtc != DateTime.MinValue
				&& quoteUtc <= snap.ParsedUtc.AddMinutes(2) && quoteUtc >= snap.ParsedUtc.AddDays(-4))
				snap.UnderlyingQuoteTimeUtc = quoteUtc;

			// The response says whether its quotes are delayed. Declared, not measured.
			if (ReadTopLevelBool(json, "\"isDelayed\"", Math.Min(callMap, putMap)) == false)
			{
				snap.SourceLatency = TimeSpan.Zero;
				snap.SourceLatencyStatus = SourceLatencyStatus.Declared;
			}

			// ---- Contracts ------------------------------------------------------------
			double minStrike = spot - strikeHalfRangePoints;
			double maxStrike = spot + strikeHalfRangePoints;

			ChainNormalizer normalizer = new ChainNormalizer(options);

			ReadMap(json, callMap, snap, nowEt, minStrike, maxStrike, normalizer);
			ReadMap(json, putMap, snap, nowEt, minStrike, maxStrike, normalizer);

			if (snap.Contracts.Count == 0)
				throw new InvalidOperationException("No contracts survived the strike and expiry filters.");

			return snap;
		}

		/// <summary>Walks one exp-date map: expiry object -> strike array -> contract object.</summary>
		private void ReadMap(string json, int mapKey, ChainSnapshot snap, DateTime nowEt,
			double minStrike, double maxStrike, ChainNormalizer normalizer)
		{
			int mapStart = json.IndexOf('{', mapKey);

			if (mapStart < 0)
				return;

			int mapEnd = CboeChainParser.FindMatching(json, mapStart, '{', '}');

			if (mapEnd < 0)
				throw new FormatException("Unterminated expiration map.");

			foreach (int[] expiry in Children(json, mapStart, mapEnd))
			{
				foreach (int[] strike in Children(json, expiry[0], expiry[1]))
				{
					foreach (int[] contract in Children(json, strike[0], strike[1]))
					{
						if (json[contract[0]] != '{')
							continue;

						snap.TotalContractsInPayload++;

						OptionContract c = ParseOne(json, contract[0], contract[1], nowEt, minStrike, maxStrike, normalizer);

						if (c == null)
							continue;

						snap.Contracts.Add(c);

						if (c.Strike < snap.MinStrikeLoaded) snap.MinStrikeLoaded = c.Strike;
						if (c.Strike > snap.MaxStrikeLoaded) snap.MaxStrikeLoaded = c.Strike;
					}
				}
			}
		}

		private OptionContract ParseOne(string json, int start, int end, DateTime nowEt,
			double minStrike, double maxStrike, ChainNormalizer normalizer)
		{
			string symbol = CboeChainParser.ReadStringValue(json, "\"symbol\"", start, end);

			if (string.IsNullOrEmpty(symbol))
				return null;

			// OCC's 21-character form pads the root with spaces; the parser wants them gone.
			symbol = symbol.Replace(" ", "");

			string root;
			DateTime expiryDate;
			OptionRight right;
			double strike;

			if (!OccSymbol.TryParse(symbol, out root, out expiryDate, out right, out strike))
				return null;

			if (strike < minStrike || strike > maxStrike)
				return null;

			DateTime expiryEt = ExpiryCalendar.SettlementTimeEt(root, expiryDate);

			int calendarDays = (int)(expiryEt.Date - nowEt.Date).TotalDays;

			if (calendarDays > options.MaxDaysToExpiry)
				return null;

			if ((expiryEt - nowEt).TotalDays < 0)
				return null;   // already settled

			double ivPercent = CboeChainParser.ReadDoubleValue(json, "\"volatility\"", start, end);

			OptionContract c = new OptionContract
			{
				Symbol = symbol,
				Root = root,
				Strike = strike,
				Right = right,
				OpenInterest = CboeChainParser.ReadDoubleValue(json, "\"openInterest\"", start, end),
				Volume = CboeChainParser.ReadDoubleValue(json, "\"totalVolume\"", start, end),
				PublishedGamma = CboeChainParser.ReadDoubleValue(json, "\"gamma\"", start, end),
				PublishedDelta = CboeChainParser.ReadDoubleValue(json, "\"delta\"", start, end),
				OriginalIv = ivPercent > 0 ? ivPercent / 100.0 : 0.0,
				Bid = CboeChainParser.ReadDoubleValue(json, "\"bid\"", start, end),
				Ask = CboeChainParser.ReadDoubleValue(json, "\"ask\"", start, end)
			};

			normalizer.ApplyExpiry(c, expiryEt, nowEt);

			return c;
		}

		/// <summary>
		/// Start and end of every object or array value directly inside the container at
		/// <paramref name="open"/>..<paramref name="close"/>. Keys and scalar values are skipped.
		/// </summary>
		internal static IEnumerable<int[]> Children(string s, int open, int close)
		{
			bool inString = false;
			bool escape = false;

			for (int i = open + 1; i < close; i++)
			{
				char ch = s[i];

				if (escape) { escape = false; continue; }
				if (ch == '\\' && inString) { escape = true; continue; }
				if (ch == '"') { inString = !inString; continue; }
				if (inString) continue;

				if (ch == '{' || ch == '[')
				{
					int end = CboeChainParser.FindMatching(s, i, ch, ch == '{' ? '}' : ']');

					if (end < 0 || end > close)
						yield break;

					yield return new[] { i, end };
					i = end;
				}
			}
		}

		/// <summary>A numeric field that appears before the maps, outside any nested object.</summary>
		private static double ReadTopLevelDouble(string json, string quotedKey, int before)
		{
			return CboeChainParser.ReadDoubleValue(json, quotedKey, 0, before);
		}

		private static bool? ReadTopLevelBool(string json, string quotedKey, int before)
		{
			int k = json.IndexOf(quotedKey, 0, Math.Max(0, before), StringComparison.Ordinal);

			if (k < 0)
				return null;

			int c = json.IndexOf(':', k + quotedKey.Length);

			if (c < 0)
				return null;

			string rest = json.Substring(c + 1, Math.Min(8, json.Length - c - 1)).TrimStart();

			if (rest.StartsWith("true", StringComparison.Ordinal)) return true;
			if (rest.StartsWith("false", StringComparison.Ordinal)) return false;
			return null;
		}

		internal static DateTime FromUnixMs(double ms)
		{
			return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms);
		}
	}

	/// <summary>Builds Schwab market-data requests. No network here; callers own the HTTP.</summary>
	public static class SchwabChainRequest
	{
		public const string ChainsEndpoint = "https://api.schwabapi.com/marketdata/v1/chains";

		/// <summary>Cboe's "_SPX" is Schwab's "$SPX"; anything else is passed through.</summary>
		public static string SchwabSymbol(string cboeSymbol)
		{
			if (string.IsNullOrEmpty(cboeSymbol))
				return "$SPX";

			return cboeSymbol.StartsWith("_", StringComparison.Ordinal) ? "$" + cboeSymbol.Substring(1) : cboeSymbol;
		}

		/// <summary>
		/// The chain request for one refresh: both rights, today to <paramref name="maxDaysToExpiry"/>
		/// calendar days out, and enough strikes either side of the money to cover
		/// <paramref name="strikeHalfRangePoints"/>.
		/// </summary>
		/// <remarks>
		/// Bounded on purpose. A full SPX chain across every expiry is tens of megabytes of
		/// Schwab's verbose JSON, and large requests are refused. SPX strikes near the money are
		/// 5 points apart, so half-range / 5 strikes each side covers the window; the count is
		/// doubled in case Schwab counts both sides together, and wider wing spacing only
		/// widens the coverage further. The parser trims to the exact window afterwards.
		/// </remarks>
		public static string BuildUrl(string cboeSymbol, DateTime nowEt, int maxDaysToExpiry, double strikeHalfRangePoints)
		{
			int days = Math.Max(0, maxDaysToExpiry);
			int strikes = (int)Math.Ceiling(Math.Max(50.0, strikeHalfRangePoints) / 5.0) * 2;

			return string.Format(CultureInfo.InvariantCulture,
				"{0}?symbol={1}&contractType=ALL&strikeCount={2}&includeUnderlyingQuote=true&strategy=SINGLE"
				+ "&range=ALL&fromDate={3:yyyy-MM-dd}&toDate={4:yyyy-MM-dd}",
				ChainsEndpoint, Uri.EscapeDataString(SchwabSymbol(cboeSymbol)), strikes,
				nowEt.Date, nowEt.Date.AddDays(days));
		}
	}
}
