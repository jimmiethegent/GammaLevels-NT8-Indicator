using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>
	/// Reads a Cboe delayed-quotes payload into a <see cref="ChainSnapshot"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A hand-written brace-matching scan rather than a JSON library, carried over from the
	/// original implementation because the reasoning still holds: the payload is ~12.6 MB with
	/// ~28,400 flat objects of scalars, and Core cannot take a package dependency, since these
	/// same sources are compiled inside NinjaTrader where no NuGet reference exists.
	/// </para>
	/// <para>
	/// Filtering happens during the scan, not after. Most of a 28,400-contract payload is
	/// outside any strike or expiry window worth loading, and allocating objects for rows that
	/// are about to be discarded is the single largest avoidable cost in the pipeline.
	/// </para>
	/// </remarks>
	public sealed class CboeChainParser
	{
		private readonly GammaEngineOptions options;

		public CboeChainParser(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>
		/// Parses a payload, keeping contracts inside a strike half-range and expiry window.
		/// </summary>
		/// <param name="json">Raw payload.</param>
		/// <param name="nowEt">Eastern wall clock to measure expiry against. Injected for testability.</param>
		/// <param name="strikeHalfRangePoints">
		/// Half-width of the strike population in index points. This is the <i>strike</i> range,
		/// which is deliberately wider than the hypothetical price grid.
		/// </param>
		public ChainSnapshot Parse(string json, DateTime nowEt, double strikeHalfRangePoints)
		{
			if (string.IsNullOrEmpty(json))
				throw new ArgumentException("Empty payload.", "json");

			ChainSnapshot snap = new ChainSnapshot
			{
				ParsedUtc = options.UtcNow(),
				AsOfEt = nowEt,
				MinStrikeLoaded = double.MaxValue,
				MaxStrikeLoaded = double.MinValue
			};

			string ts = ReadStringValue(json, "\"timestamp\"", 0);

			if (!string.IsNullOrEmpty(ts))
			{
				// Cboe stamps this in UTC despite the value carrying no zone marker. Verified
				// against the wall clock in the original implementation and unchanged since.
				DateTime parsed;
				if (DateTime.TryParse(ts, CultureInfo.InvariantCulture,
						DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
					snap.FeedTimeUtc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
			}

			snap.Symbol = ReadStringValue(json, "\"symbol\"", 0);

			int optionsKey = json.IndexOf("\"options\"", StringComparison.Ordinal);

			if (optionsKey < 0)
				throw new FormatException("Payload did not contain an options array.");

			int arrayStart = json.IndexOf('[', optionsKey);

			if (arrayStart < 0)
				throw new FormatException("Malformed options array.");

			int arrayEnd = FindMatching(json, arrayStart, '[', ']');

			if (arrayEnd < 0)
				throw new FormatException("Unterminated options array.");

			// The underlying's own quote block sits after the options array in this feed.
			double spot = ReadDoubleValue(json, "\"current_price\"", arrayEnd);

			if (spot <= 0)
				spot = ReadDoubleValue(json, "\"close\"", arrayEnd);

			if (spot <= 0)
				throw new FormatException("Payload did not contain a usable underlying price.");

			snap.UnderlyingPrice = spot;

			// When that price was struck. 'timestamp' above is the file's generation time; on the
			// delayed feed the quotes inside are ~15 minutes older (added 2026-10-05).
			string lastTrade = ReadStringValue(json, "\"last_trade_time\"", arrayEnd);
			DateTime lastTradeEt;
			if (!string.IsNullOrEmpty(lastTrade)
				&& DateTime.TryParse(lastTrade, CultureInfo.InvariantCulture, DateTimeStyles.None, out lastTradeEt))
			{
				DateTime quoteUtc = EasternToUtc(lastTradeEt);
				bool plausible = quoteUtc != DateTime.MinValue
					&& (snap.FeedTimeUtc == DateTime.MinValue
						|| (quoteUtc <= snap.FeedTimeUtc.AddMinutes(2) && quoteUtc >= snap.FeedTimeUtc.AddDays(-4)));
				if (plausible)
					snap.UnderlyingQuoteTimeUtc = quoteUtc;
			}

			double minStrike = spot - strikeHalfRangePoints;
			double maxStrike = spot + strikeHalfRangePoints;

			ChainNormalizer normalizer = new ChainNormalizer(options);

			int cursor = arrayStart + 1;

			while (cursor < arrayEnd)
			{
				int objStart = json.IndexOf('{', cursor);

				if (objStart < 0 || objStart >= arrayEnd)
					break;

				int objEnd = FindMatching(json, objStart, '{', '}');

				if (objEnd < 0)
					break;

				cursor = objEnd + 1;
				snap.TotalContractsInPayload++;

				OptionContract c = ParseOne(json, objStart, objEnd, nowEt, minStrike, maxStrike, normalizer);

				if (c == null)
					continue;

				snap.Contracts.Add(c);

				if (c.Strike < snap.MinStrikeLoaded) snap.MinStrikeLoaded = c.Strike;
				if (c.Strike > snap.MaxStrikeLoaded) snap.MaxStrikeLoaded = c.Strike;
			}

			if (snap.Contracts.Count == 0)
				throw new InvalidOperationException("No contracts survived the strike and expiry filters.");

			return snap;
		}

		private OptionContract ParseOne(string json, int start, int end, DateTime nowEt,
			double minStrike, double maxStrike, ChainNormalizer normalizer)
		{
			string symbol = ReadStringValue(json, "\"option\"", start, end);

			if (string.IsNullOrEmpty(symbol))
				return null;

			string root;
			DateTime expiryDate;
			OptionRight right;
			double strike;

			if (!OccSymbol.TryParse(symbol, out root, out expiryDate, out right, out strike))
				return null;

			if (strike < minStrike || strike > maxStrike)
				return null;

			DateTime expiryEt = ExpiryCalendar.SettlementTimeEt(root, expiryDate);

			// Whole calendar days, so a 0-day filter means "expires today".
			int calendarDays = (int)(expiryEt.Date - nowEt.Date).TotalDays;

			if (calendarDays > options.MaxDaysToExpiry)
				return null;

			if ((expiryEt - nowEt).TotalDays < 0)
				return null;   // already settled

			OptionContract c = new OptionContract
			{
				Symbol = symbol,
				Root = root,
				Strike = strike,
				Right = right,
				OpenInterest = ReadDoubleValue(json, "\"open_interest\"", start, end),
				Volume = ReadDoubleValue(json, "\"volume\"", start, end),
				PublishedGamma = ReadDoubleValue(json, "\"gamma\"", start, end),
				PublishedDelta = ReadDoubleValue(json, "\"delta\"", start, end),
				OriginalIv = ReadDoubleValue(json, "\"iv\"", start, end),
				Bid = ReadDoubleValue(json, "\"bid\"", start, end),
				Ask = ReadDoubleValue(json, "\"ask\"", start, end)
			};

			normalizer.ApplyExpiry(c, expiryEt, nowEt);

			return c;
		}

		// ---- Minimal JSON scanning ------------------------------------------

		internal static int FindMatching(string s, int start, char open, char close)
		{
			int depth = 0;
			bool inString = false;
			bool escape = false;

			for (int i = start; i < s.Length; i++)
			{
				char ch = s[i];

				if (escape) { escape = false; continue; }
				if (ch == '\\' && inString) { escape = true; continue; }
				if (ch == '"') { inString = !inString; continue; }
				if (inString) continue;

				if (ch == open) depth++;
				else if (ch == close)
				{
					depth--;
					if (depth == 0) return i;
				}
			}

			return -1;
		}

		/// <summary>Eastern wall-clock time to UTC; MinValue if the zone is unavailable.</summary>
		internal static DateTime EasternToUtc(DateTime eastern)
		{
			try
			{
				return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(eastern, DateTimeKind.Unspecified),
					TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
			}
			catch (Exception)
			{
				return DateTime.MinValue;
			}
		}

		internal static string ReadStringValue(string s, string quotedKey, int from, int to = int.MaxValue)
		{
			int v = ValueStart(s, quotedKey, from, to);

			if (v < 0 || v >= s.Length || s[v] != '"')
				return null;

			int endQuote = s.IndexOf('"', v + 1);

			return endQuote < 0 ? null : s.Substring(v + 1, endQuote - v - 1);
		}

		internal static double ReadDoubleValue(string s, string quotedKey, int from, int to = int.MaxValue)
		{
			int v = ValueStart(s, quotedKey, from, to);

			if (v < 0)
				return 0;

			int i = v;

			if (i < s.Length && (s[i] == '-' || s[i] == '+'))
				i++;

			while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.' || s[i] == 'e' || s[i] == 'E'
				|| ((s[i] == '-' || s[i] == '+') && i > v && (s[i - 1] == 'e' || s[i - 1] == 'E'))))
				i++;

			if (i == v)
				return 0;

			double result;
			return double.TryParse(s.Substring(v, i - v), NumberStyles.Float,
				CultureInfo.InvariantCulture, out result) ? result : 0;
		}

		private static int ValueStart(string s, string quotedKey, int from, int to)
		{
			if (from < 0) from = 0;
			if (to > s.Length) to = s.Length;
			if (from >= to) return -1;

			int k = s.IndexOf(quotedKey, from, to - from, StringComparison.Ordinal);

			if (k < 0)
				return -1;

			int c = s.IndexOf(':', k + quotedKey.Length);

			if (c < 0 || c >= to)
				return -1;

			c++;

			while (c < to && (s[c] == ' ' || s[c] == '\t' || s[c] == '\r' || s[c] == '\n'))
				c++;

			return c < to ? c : -1;
		}
	}

	/// <summary>Settlement conventions for index option roots.</summary>
	/// <remarks>
	/// The distinction is not cosmetic. AM-settled standard SPX options stop trading at the
	/// previous close and settle against the opening print, so on their expiry date they have
	/// essentially no life left; PM-settled weeklies (SPXW) trade until 16:00. Treating both as
	/// expiring at the close overstates the time value of every AM-settled contract on its last
	/// day, and gamma is acutely sensitive to time near expiry.
	/// </remarks>
	public static class ExpiryCalendar
	{
		/// <summary>Eastern settlement instant for a root and expiry date.</summary>
		public static DateTime SettlementTimeEt(string root, DateTime expiryDate)
		{
			bool isPmSettled = IsPmSettled(root);

			return expiryDate.Date.Add(isPmSettled
				? new TimeSpan(16, 0, 0)
				: new TimeSpan(9, 30, 0));
		}

		/// <summary>
		/// True for PM-settled roots (weeklies and dailies), false for AM-settled standards.
		/// </summary>
		/// <remarks>
		/// The trailing "W" convention: SPXW, XSPW and friends are PM-settled; the bare root
		/// (SPX, NDX) is the AM-settled monthly.
		/// </remarks>
		public static bool IsPmSettled(string root)
		{
			return !string.IsNullOrEmpty(root) && root.EndsWith("W", StringComparison.Ordinal);
		}
	}
}
