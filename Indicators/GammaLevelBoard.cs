// GammaLevelBoard - process-wide hand-off of the gamma levels GammaLevels has just drawn.
//
// GammaLevels publishes here at the end of every refresh cycle (one line in RunCycle).
// GammaFlowSignals (or anything else) reads GammaLevelBoard.Latest on any chart, so the
// option chain is fetched and analysed once, not once per consumer.
//
// Plain types only, no NinjaTrader dependency. The snapshot is immutable and swapped by
// reference, so readers on other threads never see a half-built list.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace GammaFlowShared
{
	public sealed class GammaBoardLevel
	{
		public readonly double Price;       // futures (ES) price as drawn by GammaLevels
		public readonly double HalfWidth;   // drawn band half-width, points
		public readonly string Kind;        // DisplayLevelKind name, e.g. StructuralGammaResistance
		public readonly string Label;       // GammaLevels' own label text
		public readonly double Score;       // LevelStrengthScore (the [nn] on the chart)

		public GammaBoardLevel(double price, double halfWidth, string kind, string label, double score)
		{
			Price = price;
			HalfWidth = halfWidth;
			Kind = kind ?? "";
			Label = label ?? "";
			Score = score;
		}
	}

	public sealed class GammaBoardSnapshot
	{
		public readonly DateTime PublishedUtc;
		public readonly string Source;
		public readonly IList<GammaBoardLevel> Levels;
		public readonly double FlipEs;                  // NaN when the curve has no zero crossing
		public readonly double NetGammaAtReference;     // sign gives the regime when there is no flip
		public readonly double BasisUncertaintyPoints;

		// How the SPX levels were translated to ES. Lets consumers show whether placement is trustworthy.
		public readonly string BasisMode;               // MeasuredLive, Anchored, TheoreticalFallback, Manual, None, Unavailable, or "" if unknown
		public readonly double BasisPoints;             // NaN if unknown
		public readonly DateTime BasisTimestampUtc;     // when it was measured (Anchored: when last measured)
		public readonly double BasisConfidence;         // 0-100, NaN if unknown
		public readonly double RatePercentUsed;         // financing rate behind the theoretical figure
		public readonly bool RateIsCalibrated;          // true when backed out of live measurements

		public GammaBoardSnapshot(DateTime publishedUtc, string source, IEnumerable<GammaBoardLevel> levels,
			double flipEs, double netGammaAtReference, double basisUncertaintyPoints)
			: this(publishedUtc, source, levels, flipEs, netGammaAtReference, basisUncertaintyPoints,
				"", double.NaN, DateTime.MinValue, double.NaN, double.NaN, false)
		{
		}

		public GammaBoardSnapshot(DateTime publishedUtc, string source, IEnumerable<GammaBoardLevel> levels,
			double flipEs, double netGammaAtReference, double basisUncertaintyPoints,
			string basisMode, double basisPoints, DateTime basisTimestampUtc, double basisConfidence,
			double ratePercentUsed, bool rateIsCalibrated)
		{
			PublishedUtc = publishedUtc;
			Source = source ?? "";
			Levels = new List<GammaBoardLevel>(levels ?? new GammaBoardLevel[0]).AsReadOnly();
			FlipEs = flipEs;
			NetGammaAtReference = netGammaAtReference;
			BasisUncertaintyPoints = basisUncertaintyPoints;
			BasisMode = basisMode ?? "";
			BasisPoints = basisPoints;
			BasisTimestampUtc = basisTimestampUtc;
			BasisConfidence = basisConfidence;
			RatePercentUsed = ratePercentUsed;
			RateIsCalibrated = rateIsCalibrated;
		}
	}

	public static class GammaLevelBoard
	{
		private static volatile GammaBoardSnapshot latest;
		private static DateTime lastFileCheckUtc = DateTime.MinValue;
		private static DateTime lastFileWriteSeenUtc = DateTime.MinValue;
		private static readonly object fileLock = new object();

		/// <summary>
		/// Every publish is also saved here, so a NinjaScript recompile (which wipes statics) or
		/// a GammaLevels chart sitting in an unopened tab does not leave consumers with nothing.
		/// Consumers still apply their own max-age check to PublishedUtc.
		/// </summary>
		public static string FilePath
		{
			get
			{
				return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GammaLevels"), "board_latest.txt");
			}
		}

		/// <summary>Most recent levels published by any GammaLevels instance (or the saved copy), or null.</summary>
		/// <remarks>
		/// After a NinjaScript compile, a GammaLevels chart that has not been reloaded keeps running on
		/// the old assembly and publishes into the old copy of this class, which consumers on the new
		/// assembly cannot see. It still writes board_latest.txt, so every 5 seconds we check the file
		/// and take it whenever it holds a newer snapshot than the one in memory.
		/// </remarks>
		public static GammaBoardSnapshot Latest
		{
			get
			{
				GammaBoardSnapshot l = latest;
				if ((DateTime.UtcNow - lastFileCheckUtc).TotalSeconds < 5)
					return l;
				lastFileCheckUtc = DateTime.UtcNow;

				DateTime writeUtc;
				try
				{
					string path = FilePath;
					if (!File.Exists(path))
						return l;
					writeUtc = File.GetLastWriteTimeUtc(path);
				}
				catch (Exception)
				{
					return l;
				}

				// File unchanged since we last read it: nothing new.
				if (l != null && writeUtc <= lastFileWriteSeenUtc)
					return l;

				GammaBoardSnapshot loaded = Load();
				if (loaded == null)
					return l;   // file mid-write or unreadable; try again on the next check
				lastFileWriteSeenUtc = writeUtc;

				l = latest;
				if (l == null || loaded.PublishedUtc > l.PublishedUtc)
				{
					latest = loaded;
					return loaded;
				}
				return l;
			}
		}

		public static void Publish(GammaBoardSnapshot snapshot)
		{
			if (snapshot == null)
				return;
			latest = snapshot;
			Save(snapshot);
		}

		private static void Save(GammaBoardSnapshot s)
		{
			try
			{
				StringBuilder sb = new StringBuilder();
				sb.Append("v1|").Append(s.PublishedUtc.Ticks.ToString(CultureInfo.InvariantCulture))
					.Append('|').Append(Clean(s.Source))
					.Append('|').Append(s.FlipEs.ToString("R", CultureInfo.InvariantCulture))
					.Append('|').Append(s.NetGammaAtReference.ToString("R", CultureInfo.InvariantCulture))
					.Append('|').Append(s.BasisUncertaintyPoints.ToString("R", CultureInfo.InvariantCulture))
					.Append('|').Append(Clean(s.BasisMode))
					.Append('|').Append(s.BasisPoints.ToString("R", CultureInfo.InvariantCulture))
					.Append('|').Append(s.BasisTimestampUtc.Ticks.ToString(CultureInfo.InvariantCulture))
					.Append('|').Append(s.BasisConfidence.ToString("R", CultureInfo.InvariantCulture))
					.Append('|').Append(s.RatePercentUsed.ToString("R", CultureInfo.InvariantCulture))
					.Append('|').Append(s.RateIsCalibrated ? "1" : "0")
					.Append('\n');
				foreach (GammaBoardLevel l in s.Levels)
				{
					sb.Append("L|").Append(l.Price.ToString("R", CultureInfo.InvariantCulture))
						.Append('|').Append(l.HalfWidth.ToString("R", CultureInfo.InvariantCulture))
						.Append('|').Append(Clean(l.Kind))
						.Append('|').Append(Clean(l.Label))
						.Append('|').Append(l.Score.ToString("R", CultureInfo.InvariantCulture))
						.Append('\n');
				}
				lock (fileLock)
				{
					string path = FilePath;
					Directory.CreateDirectory(Path.GetDirectoryName(path));
					string tmp = path + ".tmp";
					File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
					if (File.Exists(path))
						File.Delete(path);
					File.Move(tmp, path);
				}
			}
			catch (Exception)
			{
				// best effort; the in-memory copy still serves this session
			}
		}

		private static GammaBoardSnapshot Load()
		{
			try
			{
				string[] lines;
				lock (fileLock)
				{
					string path = FilePath;
					if (!File.Exists(path))
						return null;
					lines = File.ReadAllLines(path, Encoding.UTF8);
				}
				if (lines.Length == 0)
					return null;
				string[] h = lines[0].Split('|');
				if (h.Length < 6 || h[0] != "v1")
					return null;
				DateTime published = new DateTime(long.Parse(h[1], CultureInfo.InvariantCulture), DateTimeKind.Utc);
				List<GammaBoardLevel> levels = new List<GammaBoardLevel>();
				for (int i = 1; i < lines.Length; i++)
				{
					string[] p = lines[i].Split('|');
					if (p.Length < 6 || p[0] != "L")
						continue;
					levels.Add(new GammaBoardLevel(D(p[1]), D(p[2]), p[3], p[4], D(p[5])));
				}
				if (h.Length >= 12)
				{
					long bt;
					DateTime basisTs = long.TryParse(h[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out bt) && bt > 0
						? new DateTime(bt, DateTimeKind.Utc) : DateTime.MinValue;
					return new GammaBoardSnapshot(published, h[2] + " (saved copy)", levels, D(h[3]), D(h[4]), D(h[5]),
						h[6], D(h[7]), basisTs, D(h[9]), D(h[10]), h[11] == "1");
				}
				return new GammaBoardSnapshot(published, h[2] + " (saved copy)", levels, D(h[3]), D(h[4]), D(h[5]));
			}
			catch (Exception)
			{
				return null;
			}
		}

		private static double D(string s)
		{
			double v;
			return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
		}

		private static string Clean(string s)
		{
			return (s ?? "").Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ');
		}
	}
}
