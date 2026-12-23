using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GammaLevels.Core
{
	/// <summary>
	/// The last open interest a feed published, per contract, for when the feed sends none (2026-12-21).
	/// </summary>
	/// <remarks>
	/// <para>
	/// On the evening of 2026-12-21 Schwab answered with prices and volatilities but an open interest of zero on
	/// every contract. Open interest is published once a day, so the figures seen earlier are the best available
	/// ones; everything else still comes from the live chain.
	/// </para>
	/// <para>
	/// All or nothing: a chain with any open interest of its own is never touched. Saved figures older than
	/// <see cref="MaxAge"/>, or covering less than <see cref="MinCoverage"/> of the chain, are not used, and the
	/// analysis is then refused as empty, as before.
	/// </para>
	/// </remarks>
	public sealed class OpenInterestStore
	{
		private const string Header = "GAMMALEVELS-OI-1";

		/// <summary>Long enough for a holiday weekend.</summary>
		public static readonly TimeSpan MaxAge = TimeSpan.FromDays(4.5);

		/// <summary>Share of the chain's contracts that must have a saved figure.</summary>
		public const double MinCoverage = 0.8;

		/// <summary>Saved figures must come from the same day or so: older ones are contracts that left the window.</summary>
		private static readonly TimeSpan SameBatch = TimeSpan.FromHours(12);

		private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(30);

		private struct Entry
		{
			public double OpenInterest;
			public DateTime SeenUtc;
		}

		private readonly string directory;

		public OpenInterestStore(string directory)
		{
			if (string.IsNullOrEmpty(directory))
				throw new ArgumentNullException("directory");

			this.directory = directory;
		}

		public static string DefaultDirectory()
		{
			return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
				"GammaLevels", "openinterest");
		}

		public string PathFor(string symbol)
		{
			return Path.Combine(directory, symbol + ".oi.tsv");
		}

		/// <summary>
		/// Remembers a good chain's open interest, or fills in a chain that has none. Call after parsing and before
		/// the analysis. Never throws for a file problem. True when saved figures were filled in;
		/// <see cref="ChainSnapshot.OpenInterestFromUtc"/> then says when they were published to us.
		/// </summary>
		public bool Apply(ChainSnapshot chain, string symbol, DateTime nowUtc)
		{
			if (chain == null || chain.Contracts.Count == 0)
				return false;

			if (chain.IsNormalized)
				throw new InvalidOperationException("Open interest must be filled in before the chain is normalized.");

			int withOi = 0;

			foreach (OptionContract c in chain.Contracts)
				if (c.OpenInterest > 0)
					withOi++;

			try
			{
				if (withOi == 0)
					return Fill(chain, symbol, nowUtc);

				// A chain that is mostly zeros may be a feed half way through its change of day: not worth remembering.
				if (withOi >= chain.Contracts.Count * 0.4)
					Save(chain, symbol, nowUtc);
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }

			return false;
		}

		private bool Fill(ChainSnapshot chain, string symbol, DateTime nowUtc)
		{
			Dictionary<string, Entry> saved = Load(symbol);
			DateTime newest = DateTime.MinValue;

			foreach (OptionContract c in chain.Contracts)
			{
				Entry e;

				if (saved.TryGetValue(c.Symbol, out e) && e.SeenUtc > newest && e.SeenUtc <= nowUtc.AddMinutes(5))
					newest = e.SeenUtc;
			}

			if (newest == DateTime.MinValue || nowUtc - newest > MaxAge)
				return false;

			List<KeyValuePair<OptionContract, double>> found = new List<KeyValuePair<OptionContract, double>>();

			foreach (OptionContract c in chain.Contracts)
			{
				Entry e;

				if (saved.TryGetValue(c.Symbol, out e) && e.SeenUtc <= newest && newest - e.SeenUtc <= SameBatch)
					found.Add(new KeyValuePair<OptionContract, double>(c, e.OpenInterest));
			}

			if (found.Count < chain.Contracts.Count * MinCoverage)
				return false;

			foreach (KeyValuePair<OptionContract, double> f in found)
				f.Key.OpenInterest = f.Value;

			chain.OpenInterestFromUtc = newest;
			return true;
		}

		private void Save(ChainSnapshot chain, string symbol, DateTime nowUtc)
		{
			// NinjaTrader's charts and the viewer share the file. If another is writing, it is saving the same figures.
			using (Mutex mutex = new Mutex(false, "Local\\GammaLevelsOpenInterest" + symbol))
			{
				bool held = false;

				try
				{
					try { held = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
					catch (AbandonedMutexException) { held = true; }

					if (!held)
						return;

					Dictionary<string, Entry> all = Load(symbol);
					bool due = false;

					foreach (OptionContract c in chain.Contracts)
					{
						Entry e;

						if (!all.TryGetValue(c.Symbol, out e) || e.OpenInterest != c.OpenInterest || nowUtc - e.SeenUtc >= SaveEvery)
						{
							due = true;
							break;
						}
					}

					if (!due)
						return;

					foreach (OptionContract c in chain.Contracts)
						all[c.Symbol] = new Entry { OpenInterest = c.OpenInterest, SeenUtc = nowUtc };

					StringBuilder sb = new StringBuilder(Header).Append('\n');

					foreach (KeyValuePair<string, Entry> p in all)
						if (nowUtc - p.Value.SeenUtc <= MaxAge)
							sb.Append(p.Key).Append('\t')
								.Append(p.Value.OpenInterest.ToString("R", CultureInfo.InvariantCulture)).Append('\t')
								.Append(p.Value.SeenUtc.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)).Append('\n');

					Directory.CreateDirectory(directory);
					string path = PathFor(symbol);
					string temp = path + ".tmp";
					File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));

					if (File.Exists(path))
						File.Replace(temp, path, null);
					else
						File.Move(temp, path);
				}
				finally
				{
					if (held)
						mutex.ReleaseMutex();
				}
			}
		}

		private Dictionary<string, Entry> Load(string symbol)
		{
			Dictionary<string, Entry> all = new Dictionary<string, Entry>(StringComparer.Ordinal);
			string path = PathFor(symbol);

			if (!File.Exists(path))
				return all;

			string text;

			using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
				text = sr.ReadToEnd();

			string[] lines = text.Split('\n');

			if (lines[0].Trim() != Header)
				return all;

			for (int i = 1; i < lines.Length; i++)
			{
				string[] p = lines[i].Split('\t');
				double oi;
				DateTime seen;

				if (p.Length == 3
					&& double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out oi) && oi >= 0
					&& DateTime.TryParseExact(p[2].Trim(), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
						DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out seen))
					all[p[0]] = new Entry { OpenInterest = oi, SeenUtc = seen };
			}

			return all;
		}
	}
}
