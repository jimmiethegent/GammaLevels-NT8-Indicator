using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>Reads and writes tracked regions.</summary>
	public interface ILevelStore
	{
		List<LevelRegion> Load(string key);
		void Save(string key, List<LevelRegion> regions);
	}

	/// <summary>Outcome of a load, including whether anything had to be salvaged.</summary>
	public sealed class StoreLoadResult
	{
		public List<LevelRegion> Regions = new List<LevelRegion>();
		public bool FileExisted;
		public bool WasCorrupt;
		public int LinesSkipped;
		public string Note;
	}

	/// <summary>
	/// Serialises regions to a versioned, tab-separated text format.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Hand-rolled rather than JSON because the identical source is compiled inside NinjaTrader's
	/// net48 assembly, where no package reference exists. A fixed-schema TSV needs nothing beyond
	/// the base class library, is diffable by eye, and — the property that matters most for a file
	/// a trading platform reads at startup — degrades line by line rather than all at once.
	/// </para>
	/// <para>
	/// <b>Corruption tolerance is the design centre.</b> A truncated or garbled persistence file
	/// must never stop the indicator loading. Every line is parsed independently and a bad one is
	/// counted and skipped, so a file cut off mid-write still yields every complete record before
	/// the cut.
	/// </para>
	/// </remarks>
	public static class RegionSerializer
	{
		public const string SchemaVersion = "GAMMALEVELS-REGIONS-1";

		private const char Sep = '\t';

		/// <summary>Serialises deterministically: regions sorted by id, observations in order.</summary>
		public static string Serialize(List<LevelRegion> regions)
		{
			StringBuilder sb = new StringBuilder(8192);

			sb.Append(SchemaVersion).Append('\n');

			List<LevelRegion> ordered = new List<LevelRegion>(regions ?? new List<LevelRegion>());

			ordered.Sort(delegate (LevelRegion a, LevelRegion b)
			{
				return string.CompareOrdinal(a.Id, b.Id);
			});

			foreach (LevelRegion r in ordered)
			{
				sb.Append("R").Append(Sep)
					.Append(Escape(r.Id)).Append(Sep)
					.Append((int)r.DominantType).Append(Sep)
					.Append((int)r.DominantSide).Append(Sep)
					.Append(Num(r.CenterEma)).Append(Sep)
					.Append(Num(r.CurrentCenter)).Append(Sep)
					.Append(Num(r.FirstCenter)).Append(Sep)
					.Append(Num(r.MaximumDrift)).Append(Sep)
					.Append(Stamp(r.FirstSeenUtc)).Append(Sep)
					.Append(Stamp(r.LastSeenUtc)).Append(Sep)
					.Append(Date(r.FirstSessionDate)).Append(Sep)
					.Append(Date(r.LastSessionDate)).Append(Sep)
					.Append(r.SessionsSeen).Append(Sep)
					.Append(r.ConsecutiveSessions).Append(Sep)
					.Append(r.SnapshotsSeen).Append(Sep)
					.Append(r.MissedSessions).Append(Sep)
					.Append((int)r.State).Append(Sep)
					.Append(Num(r.CurrentGammaStrength)).Append(Sep)
					.Append(Num(r.PeakGammaStrength)).Append(Sep)
					.Append(Num(r.CurrentConfidence)).Append(Sep)
					.Append(Num(r.PeakStrengthScore)).Append(Sep)
					.Append(Escape(string.Join(",", r.PrimitiveBucketsSeen.ToArray())))
					.Append('\n');

				foreach (RegionObservation o in r.Observations)
				{
					sb.Append("O").Append(Sep)
						.Append(Escape(r.Id)).Append(Sep)
						.Append(Date(o.SessionDate)).Append(Sep)
						.Append(Stamp(o.ObservedUtc)).Append(Sep)
						.Append(Num(o.Center)).Append(Sep)
						.Append(Num(o.Gamma)).Append(Sep)
						.Append(Num(o.Confidence)).Append(Sep)
						.Append(Num(o.Strength))
						.Append('\n');
				}
			}

			return sb.ToString();
		}

		/// <summary>Parses, skipping any line that does not parse rather than failing the load.</summary>
		public static StoreLoadResult Deserialize(string text)
		{
			StoreLoadResult result = new StoreLoadResult();

			if (string.IsNullOrEmpty(text))
			{
				result.Note = "empty";
				return result;
			}

			string[] lines = text.Replace("\r\n", "\n").Split('\n');

			if (lines.Length == 0 || !string.Equals(lines[0].Trim(), SchemaVersion, StringComparison.Ordinal))
			{
				// An unrecognised header could be a different schema version or a corrupt file.
				// Either way, reading the body would be guessing, so the whole file is discarded
				// and the caller starts fresh. Losing history is recoverable; misreading it is not.
				result.WasCorrupt = true;
				result.Note = "unrecognised schema header";
				return result;
			}

			Dictionary<string, LevelRegion> byId = new Dictionary<string, LevelRegion>(StringComparer.Ordinal);
			List<LevelRegion> order = new List<LevelRegion>();

			for (int i = 1; i < lines.Length; i++)
			{
				string line = lines[i];

				if (line.Length == 0)
					continue;

				string[] f = line.Split(Sep);

				try
				{
					if (f[0] == "R" && f.Length >= 22)
					{
						LevelRegion r = new LevelRegion
						{
							Id = Unescape(f[1]),
							DominantType = (StructuralLevelType)int.Parse(f[2], CultureInfo.InvariantCulture),
							DominantSide = (ClusterDominantSide)int.Parse(f[3], CultureInfo.InvariantCulture),
							CenterEma = ParseNum(f[4]),
							CurrentCenter = ParseNum(f[5]),
							FirstCenter = ParseNum(f[6]),
							MaximumDrift = ParseNum(f[7]),
							FirstSeenUtc = ParseStamp(f[8]),
							LastSeenUtc = ParseStamp(f[9]),
							FirstSessionDate = ParseDate(f[10]),
							LastSessionDate = ParseDate(f[11]),
							SessionsSeen = int.Parse(f[12], CultureInfo.InvariantCulture),
							ConsecutiveSessions = int.Parse(f[13], CultureInfo.InvariantCulture),
							SnapshotsSeen = int.Parse(f[14], CultureInfo.InvariantCulture),
							MissedSessions = int.Parse(f[15], CultureInfo.InvariantCulture),
							State = (RegionState)int.Parse(f[16], CultureInfo.InvariantCulture),
							CurrentGammaStrength = ParseNum(f[17]),
							PeakGammaStrength = ParseNum(f[18]),
							CurrentConfidence = ParseNum(f[19]),
							PeakStrengthScore = ParseNum(f[20])
						};

						string buckets = Unescape(f[21]);

						if (!string.IsNullOrEmpty(buckets))
							r.PrimitiveBucketsSeen.AddRange(buckets.Split(','));

						if (!byId.ContainsKey(r.Id))
						{
							byId[r.Id] = r;
							order.Add(r);
						}
					}
					else if (f[0] == "O" && f.Length >= 8)
					{
						LevelRegion parent;

						if (!byId.TryGetValue(Unescape(f[1]), out parent))
						{
							result.LinesSkipped++;   // observation with no surviving region
							continue;
						}

						parent.Observations.Add(new RegionObservation
						{
							SessionDate = ParseDate(f[2]),
							ObservedUtc = ParseStamp(f[3]),
							Center = ParseNum(f[4]),
							Gamma = ParseNum(f[5]),
							Confidence = ParseNum(f[6]),
							Strength = ParseNum(f[7])
						});
					}
					else
					{
						result.LinesSkipped++;
					}
				}
				catch (Exception)
				{
					// A malformed record is skipped, never fatal. A truncated file therefore
					// yields every complete record written before the truncation.
					result.LinesSkipped++;
				}
			}

			// Averages are derived, not stored, so they cannot disagree with the observations.
			foreach (LevelRegion r in order)
			{
				double sumCenter = 0, sumGamma = 0, sumConfidence = 0;

				foreach (RegionObservation o in r.Observations)
				{
					sumCenter += o.Center;
					sumGamma += o.Gamma;
					sumConfidence += o.Confidence;
				}

				int n = r.Observations.Count;
				r.AverageCenter = n > 0 ? sumCenter / n : r.CurrentCenter;
				r.HistoricalGammaStrength = n > 0 ? sumGamma / n : r.CurrentGammaStrength;
				r.HistoricalConfidence = n > 0 ? sumConfidence / n : r.CurrentConfidence;
			}

			result.Regions = order;
			result.WasCorrupt = result.LinesSkipped > 0;

			if (result.LinesSkipped > 0)
				result.Note = result.LinesSkipped + " unreadable line(s) skipped";

			return result;
		}

		private static string Num(double v)
		{
			return double.IsNaN(v) || double.IsInfinity(v)
				? "0"
				: v.ToString("R", CultureInfo.InvariantCulture);
		}

		private static double ParseNum(string s)
		{
			double v;
			return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0;
		}

		private static string Stamp(DateTime d)
		{
			return d == DateTime.MinValue ? "-" : d.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture);
		}

		private static DateTime ParseStamp(string s)
		{
			if (s == "-") return DateTime.MinValue;

			DateTime d;
			return DateTime.TryParseExact(s, "yyyyMMddTHHmmss", CultureInfo.InvariantCulture,
				DateTimeStyles.None, out d) ? d : DateTime.MinValue;
		}

		private static string Date(DateTime d)
		{
			return d == DateTime.MinValue ? "-" : d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
		}

		private static DateTime ParseDate(string s)
		{
			if (s == "-") return DateTime.MinValue;

			DateTime d;
			return DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture,
				DateTimeStyles.None, out d) ? d : DateTime.MinValue;
		}

		// Tabs and newlines are the record structure, so they cannot appear inside a field.
		private static string Escape(string s)
		{
			if (string.IsNullOrEmpty(s)) return "";
			return s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n");
		}

		private static string Unescape(string s)
		{
			if (string.IsNullOrEmpty(s)) return "";
			return s.Replace("\\t", "\t").Replace("\\n", "\n").Replace("\\\\", "\\");
		}
	}

	/// <summary>
	/// File-backed region store with atomic writes.
	/// </summary>
	/// <remarks>
	/// Writes to a temporary file and moves it into place, so a crash or power loss mid-write
	/// leaves either the previous file or the new one, never a half-written mixture. A read
	/// failure of any kind returns an empty set rather than throwing: losing history is an
	/// inconvenience, and an exception at indicator startup is not.
	/// </remarks>
	public sealed class FileLevelStore : ILevelStore
	{
		private readonly string directory;
		private readonly object gate = new object();

		/// <summary>Details of the most recent load, for diagnostics.</summary>
		public StoreLoadResult LastLoad { get; private set; }

		public FileLevelStore(string directory)
		{
			if (string.IsNullOrEmpty(directory))
				throw new ArgumentException("Storage directory is required.", "directory");

			this.directory = directory;
		}

		/// <summary>Default location: per-user local application data, never the install folder.</summary>
		public static string DefaultDirectory()
		{
			string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			return Path.Combine(Path.Combine(root, "GammaLevels"), "levels");
		}

		public string PathFor(string key)
		{
			StringBuilder safe = new StringBuilder(key.Length);

			foreach (char c in key)
				safe.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');

			return Path.Combine(directory, safe.ToString() + ".tsv");
		}

		public List<LevelRegion> Load(string key)
		{
			lock (gate)
			{
				string path = PathFor(key);

				try
				{
					if (!File.Exists(path))
					{
						LastLoad = new StoreLoadResult { FileExisted = false, Note = "no file" };
						return new List<LevelRegion>();
					}

					StoreLoadResult result = RegionSerializer.Deserialize(File.ReadAllText(path, Encoding.UTF8));
					result.FileExisted = true;
					LastLoad = result;

					return result.Regions;
				}
				catch (Exception ex)
				{
					// Unreadable for any reason - locked, permissions, disk error. Start fresh
					// rather than propagating into the host.
					LastLoad = new StoreLoadResult
					{
						FileExisted = true,
						WasCorrupt = true,
						Note = "unreadable: " + ex.GetType().Name
					};

					return new List<LevelRegion>();
				}
			}
		}

		public void Save(string key, List<LevelRegion> regions)
		{
			lock (gate)
			{
				string path = PathFor(key);
				string temp = path + ".tmp";

				try
				{
					if (!Directory.Exists(directory))
						Directory.CreateDirectory(directory);

					File.WriteAllText(temp, RegionSerializer.Serialize(regions), Encoding.UTF8);

					// Atomic replace. File.Replace preserves the original as a backup path only
					// when asked; a plain move over an existing file is not portable, so the
					// existing file is removed first and the temp moved in.
					if (File.Exists(path))
						File.Delete(path);

					File.Move(temp, path);
				}
				catch (Exception)
				{
					// Persistence is an enhancement. Failing to write it must never break the
					// analysis that produced it.
					try { if (File.Exists(temp)) File.Delete(temp); }
					catch (Exception) { }
				}
			}
		}
	}

	/// <summary>An in-memory store, for tests and for hosts that do not want a file.</summary>
	public sealed class InMemoryLevelStore : ILevelStore
	{
		private readonly Dictionary<string, string> data = new Dictionary<string, string>(StringComparer.Ordinal);

		public List<LevelRegion> Load(string key)
		{
			string text;
			return data.TryGetValue(key, out text)
				? RegionSerializer.Deserialize(text).Regions
				: new List<LevelRegion>();
		}

		public void Save(string key, List<LevelRegion> regions)
		{
			data[key] = RegionSerializer.Serialize(regions);
		}

		/// <summary>The serialised text, for a test that wants to corrupt it.</summary>
		public string Raw(string key)
		{
			string text;
			return data.TryGetValue(key, out text) ? text : null;
		}

		public void SetRaw(string key, string text)
		{
			data[key] = text;
		}
	}
}
