using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>One lightweight record of what the engine believed at a moment in time.</summary>
	/// <remarks>
	/// Deliberately small. The point is to answer, weeks later, "was this level present hours or
	/// days before price reached it?" — which needs the level and its provenance, not the twelve
	/// megabytes of option chain it came from.
	/// </remarks>
	public sealed class HistoryRecord
	{
		public DateTime TimestampUtc;
		public double SpxSpot;
		public double EsPrice;
		public double Basis;
		public BasisMode BasisMode;
		public double BasisConfidence;
		public double BasisUncertainty;

		public double SourcePriceSpx;
		public double DisplayedPriceEs;
		public string Label;
		public double Strength;
		public double DisplayConfidence;
		public int IndependentEvidenceCount;
		public string IndependentBuckets;
		public int SessionsSeen;

		/// <summary>Half-width of the band drawn around the level (ES points). Added 2026-12-04 as the
		/// last column, so Market Replay can redraw the band; readers by column name are unaffected.</summary>
		public double BandHalfWidth;

		public string ToLine()
		{
			return string.Join("\t", new string[]
			{
				TimestampUtc.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture),
				SpxSpot.ToString("F2", CultureInfo.InvariantCulture),
				EsPrice.ToString("F2", CultureInfo.InvariantCulture),
				Basis.ToString("F3", CultureInfo.InvariantCulture),
				((int)BasisMode).ToString(CultureInfo.InvariantCulture),
				BasisConfidence.ToString("F1", CultureInfo.InvariantCulture),
				BasisUncertainty.ToString("F3", CultureInfo.InvariantCulture),
				SourcePriceSpx.ToString("F3", CultureInfo.InvariantCulture),
				DisplayedPriceEs.ToString("F3", CultureInfo.InvariantCulture),
				Sanitize(Label),
				Strength.ToString("F1", CultureInfo.InvariantCulture),
				DisplayConfidence.ToString("F1", CultureInfo.InvariantCulture),
				IndependentEvidenceCount.ToString(CultureInfo.InvariantCulture),
				Sanitize(IndependentBuckets),
				SessionsSeen.ToString(CultureInfo.InvariantCulture),
				BandHalfWidth.ToString("F3", CultureInfo.InvariantCulture)
			});
		}

		private static string Sanitize(string s)
		{
			if (string.IsNullOrEmpty(s)) return "-";
			return s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
		}
	}

	/// <summary>
	/// Appends lightweight level observations to a bounded local file.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This exists because Phase 5 could only demonstrate one session of persistence. Without a
	/// record of what the engine said <i>before</i> price moved, every future claim about a level
	/// having been visible in advance would be unverifiable.
	/// </para>
	/// <para>
	/// <b>Bounded and off by default.</b> It never writes an option chain — full-chain research
	/// captures go through <c>tools/capture-chain.ps1</c> instead. The file is rotated once it
	/// exceeds a line cap, keeping the newest half. Since 2026-12-04 the older half is moved to
	/// monthly archives (<see cref="ArchivePathFor"/>) instead of deleted, for Market Replay: about
	/// 1-2 MB a week.
	/// </para>
	/// </remarks>
	public sealed class HistoryLogger
	{
		public const string SchemaVersion = "GAMMALEVELS-HISTORY-1";

		public const string Header = "timestampUtc\tspxSpot\tesPrice\tbasis\tbasisMode\tbasisConfidence\t"
			+ "basisUncertainty\tsourceSpx\tdisplayedEs\tlabel\tstrength\tdisplayConfidence\t"
			+ "independentCount\tindependentBuckets\tsessionsSeen\tbandHalfWidth";

		private readonly string directory;
		private readonly int maxLines;
		private readonly object gate = new object();

		public HistoryLogger(string directory, int maxLines)
		{
			if (string.IsNullOrEmpty(directory))
				throw new ArgumentException("History directory is required.", "directory");

			this.directory = directory;
			this.maxLines = Math.Max(100, maxLines);
		}

		public static string DefaultDirectory()
		{
			string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			return Path.Combine(Path.Combine(root, "GammaLevels"), "history");
		}

		public string PathFor(string symbol)
		{
			return Path.Combine(directory, SafeStem(symbol) + ".history.tsv");
		}

		/// <summary>Builds the records a display snapshot would contribute.</summary>
		public static List<HistoryRecord> RecordsFrom(DisplaySnapshot snapshot, string dummy)
		{
			List<HistoryRecord> records = new List<HistoryRecord>();

			if (snapshot == null)
				return records;

			foreach (DisplayLevel level in snapshot.Levels)
			{
				records.Add(new HistoryRecord
				{
					TimestampUtc = snapshot.BuiltUtc,
					SpxSpot = snapshot.UnderlyingSpx,
					EsPrice = snapshot.ReferenceEs,
					Basis = snapshot.Basis != null ? snapshot.Basis.BasisPoints : 0,
					BasisMode = snapshot.Basis != null ? snapshot.Basis.Mode : BasisMode.Unavailable,
					BasisConfidence = snapshot.Basis != null ? snapshot.Basis.ConfidenceScore : 0,
					BasisUncertainty = snapshot.Basis != null ? snapshot.Basis.UncertaintyPoints : 0,
					SourcePriceSpx = level.SourcePriceSpx,
					DisplayedPriceEs = level.DisplayedPriceEs,
					Label = level.Label,
					Strength = level.LevelStrengthScore,
					DisplayConfidence = level.DisplayConfidenceScore,
					IndependentEvidenceCount = level.IndependentEvidenceCount,
					IndependentBuckets = string.Join("+", level.IndependentPrimitiveBuckets.ToArray()),
					SessionsSeen = level.SessionsSeen,
					BandHalfWidth = level.DisplayedHalfWidth
				});
			}

			return records;
		}

		/// <summary>Appends records, rotating the file when it grows past the cap.</summary>
		/// <remarks>Never throws: history is an enhancement, and failing to write it must not break the chart.</remarks>
		public void Append(string symbol, List<HistoryRecord> records)
		{
			if (records == null || records.Count == 0)
				return;

			lock (gate)
			{
				try
				{
					if (!Directory.Exists(directory))
						Directory.CreateDirectory(directory);

					string path = PathFor(symbol);
					bool fresh = !File.Exists(path);

					StringBuilder sb = new StringBuilder(records.Count * 160);

					if (fresh)
					{
						sb.Append(SchemaVersion).Append('\n');
						sb.Append(Header).Append('\n');
					}

					foreach (HistoryRecord r in records)
						sb.Append(r.ToLine()).Append('\n');

					File.AppendAllText(path, sb.ToString(), Encoding.UTF8);

					Rotate(symbol, path);
				}
				catch (Exception)
				{
					// Intentionally swallowed. See the remarks on this class.
				}
			}
		}

		/// <summary>
		/// The monthly archive that rotation moves older rows into, e.g. <c>_SPX.history-2026-11.tsv</c>.
		/// </summary>
		/// <remarks>Added 2026-12-04 for Market Replay. Until then rotation deleted the oldest half, so
		/// the log reached back about a week.</remarks>
		public string ArchivePathFor(string symbol, int year, int month)
		{
			return Path.Combine(directory, SafeStem(symbol) + ".history-"
				+ year.ToString("0000", CultureInfo.InvariantCulture) + "-"
				+ month.ToString("00", CultureInfo.InvariantCulture) + ".tsv");
		}

		/// <summary>Every monthly archive of this symbol, oldest first.</summary>
		public List<string> ArchivePathsFor(string symbol)
		{
			List<string> paths = new List<string>();

			try
			{
				if (!Directory.Exists(directory))
					return paths;

				foreach (string p in Directory.GetFiles(directory, SafeStem(symbol) + ".history-*.tsv"))
					paths.Add(p);

				paths.Sort(StringComparer.Ordinal);
			}
			catch (Exception)
			{
				// An unreadable folder has no archives.
			}

			return paths;
		}

		private static string SafeStem(string symbol)
		{
			StringBuilder safe = new StringBuilder();

			foreach (char c in symbol ?? "unknown")
				safe.Append(char.IsLetterOrDigit(c) ? c : '_');

			return safe.ToString();
		}

		/// <summary>Keeps the newest half once the cap is exceeded; the older rows go to the monthly archives.</summary>
		/// <remarks>The archives are written first. If that fails nothing is trimmed and the next append
		/// tries again, so no row is lost between the two files.</remarks>
		private void Rotate(string symbol, string path)
		{
			string[] lines = File.ReadAllLines(path, Encoding.UTF8);

			if (lines.Length <= maxLines)
				return;

			int keep = maxLines / 2;

			// Rows only (they start with the yyyyMMdd timestamp), grouped by month, in file order.
			SortedDictionary<string, StringBuilder> byMonth = new SortedDictionary<string, StringBuilder>(StringComparer.Ordinal);

			for (int i = 0; i < lines.Length - keep; i++)
			{
				string line = lines[i];

				if (line.Length < 8 || !char.IsDigit(line[0]))
					continue;

				string key = line.Substring(0, 6);
				StringBuilder sb;

				if (!byMonth.TryGetValue(key, out sb))
				{
					sb = new StringBuilder();
					byMonth.Add(key, sb);
				}

				sb.Append(line).Append('\n');
			}

			foreach (KeyValuePair<string, StringBuilder> m in byMonth)
			{
				int year, month;

				if (!int.TryParse(m.Key.Substring(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out year)
					|| !int.TryParse(m.Key.Substring(4, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out month)
					|| month < 1 || month > 12)
					continue;

				string archive = ArchivePathFor(symbol, year, month);

				if (!File.Exists(archive))
					File.AppendAllText(archive, SchemaVersion + "\n" + Header + "\n", Encoding.UTF8);

				File.AppendAllText(archive, m.Value.ToString(), Encoding.UTF8);
			}

			List<string> retained = new List<string> { SchemaVersion, Header };

			for (int i = lines.Length - keep; i < lines.Length; i++)
				retained.Add(lines[i]);

			string temp = path + ".tmp";
			File.WriteAllLines(temp, retained.ToArray(), Encoding.UTF8);

			if (File.Exists(path))
				File.Delete(path);

			File.Move(temp, path);
		}

		/// <summary>Line count excluding the two header lines. For tests and diagnostics.</summary>
		public int CountRecords(string symbol)
		{
			try
			{
				string path = PathFor(symbol);

				if (!File.Exists(path))
					return 0;

				return Math.Max(0, File.ReadAllLines(path, Encoding.UTF8).Length - 2);
			}
			catch (Exception)
			{
				return 0;
			}
		}
	}
}
