using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GammaLevels.Core
{
	/// <summary>
	/// One expiration grouping, either a primitive range of days or a cumulative union of them.
	/// </summary>
	/// <remarks>
	/// <para><b>How days to expiry is defined, exactly.</b></para>
	/// <list type="number">
	/// <item><description>
	/// Each contract has a settlement <i>instant</i> in US Eastern time, from
	/// <see cref="ExpiryCalendar.SettlementTimeEt"/>: 16:00 ET for PM-settled roots (SPXW and
	/// other weeklies/dailies), 09:30 ET for AM-settled standard monthlies (SPX). The two are
	/// not interchangeable — an AM-settled contract on its expiry date has essentially no life
	/// left, and gamma is acutely sensitive to time near expiry.
	/// </description></item>
	/// <item><description>
	/// <b>Bucket classification uses whole calendar days:</b>
	/// <c>DTE = (settlementDateEt - nowDateEt).TotalDays</c>, both truncated to midnight ET.
	/// So DTE 0 means "settles today", DTE 1 means "settles tomorrow", and so on.
	/// </description></item>
	/// <item><description>
	/// <b>Time-to-expiry for Black-Scholes is unaffected by this.</b> It is
	/// <c>(settlementInstantEt - nowEt) / 365</c>, real elapsed time, floored at
	/// <see cref="GammaEngineOptions.MinYearsToExpiry"/>. A contract can be DTE 0 and carry six
	/// hours of time value; the label and the maths are deliberately different quantities.
	/// </description></item>
	/// <item><description>
	/// <b>Weekends and holidays are counted.</b> These are calendar days, not trading days, so a
	/// Friday contract settling on Monday is DTE 3, and its Black-Scholes time reflects three
	/// real days of calendar decay. Calendar time is what the pricing model uses, so counting
	/// trading days here would make the label disagree with the maths.
	/// </description></item>
	/// <item><description>
	/// <b>Already-settled contracts never reach a bucket.</b> They are dropped during parsing,
	/// when <c>settlementInstant &lt; now</c>. An AM-settled contract at 11:00 ET on its expiry
	/// date is gone; a PM-settled one at the same moment is DTE 0 and still live.
	/// </description></item>
	/// <item><description>
	/// <b>Timezone is US Eastern throughout</b>, for both sides of every comparison. The feed
	/// stamps its payload in UTC; the caller converts once and passes an Eastern wall clock in.
	/// </description></item>
	/// </list>
	/// <para>
	/// Primitive buckets are disjoint and a contract belongs to exactly one, or to none when its
	/// DTE falls outside every primitive range. Cumulative buckets are unions of named
	/// primitives and are <b>derived by summation</b>, never by repricing the same options a
	/// second time.
	/// </para>
	/// </remarks>
	public sealed class ExpirationBucket
	{
		/// <summary>Stable identifier, e.g. "0", "1-5", "0-21".</summary>
		public string Key;

		/// <summary>Human-readable label, e.g. "0 DTE", "11-21 DTE".</summary>
		public string Label;

		/// <summary>Inclusive lower bound in whole calendar days.</summary>
		public int MinDte;

		/// <summary>Inclusive upper bound in whole calendar days.</summary>
		public int MaxDte;

		/// <summary>True when this bucket is the union of other buckets rather than a range of its own.</summary>
		public bool IsCumulative;

		/// <summary>Keys of the primitive buckets this cumulative bucket sums. Empty for primitives.</summary>
		public string[] ComponentKeys = new string[0];

		/// <summary>Position in <see cref="BucketSet.Primitives"/>, or -1 for cumulative buckets.</summary>
		public int PrimitiveIndex = -1;

		/// <summary>True when a contract with this many whole calendar days to expiry belongs here.</summary>
		public bool Contains(int dte)
		{
			return dte >= MinDte && dte <= MaxDte;
		}

		public override string ToString()
		{
			return Label;
		}
	}

	/// <summary>
	/// The set of expiration buckets an analysis runs over.
	/// </summary>
	/// <remarks>
	/// Parsed from one configurable string so the whole scheme is a single setting rather than
	/// code. Adding 22-45 DTE later means extending the spec, not editing the engine:
	/// <c>"0;1-5;6-10;11-21;22-45;0-21*;0-45*"</c> works with no change to anything here.
	/// </remarks>
	public sealed class BucketSet
	{
		/// <summary>Disjoint day ranges. These are the only buckets that get repriced.</summary>
		public List<ExpirationBucket> Primitives = new List<ExpirationBucket>();

		/// <summary>Unions of primitives, derived by summation.</summary>
		public List<ExpirationBucket> Cumulatives = new List<ExpirationBucket>();

		/// <summary>Primitives followed by cumulatives, in declaration order.</summary>
		public List<ExpirationBucket> All
		{
			get
			{
				List<ExpirationBucket> all = new List<ExpirationBucket>(Primitives.Count + Cumulatives.Count);
				all.AddRange(Primitives);
				all.AddRange(Cumulatives);
				return all;
			}
		}

		/// <summary>Largest DTE covered by any primitive.</summary>
		public int MaxDte
		{
			get
			{
				int max = -1;

				for (int i = 0; i < Primitives.Count; i++)
					if (Primitives[i].MaxDte > max) max = Primitives[i].MaxDte;

				return max;
			}
		}

		/// <summary>Finds a bucket by key, or null.</summary>
		public ExpirationBucket Find(string key)
		{
			foreach (ExpirationBucket b in All)
				if (string.Equals(b.Key, key, StringComparison.OrdinalIgnoreCase))
					return b;

			return null;
		}

		/// <summary>
		/// Stamps each contract with the index of its primitive bucket, or -1.
		/// </summary>
		/// <returns>Number of contracts that landed in some primitive bucket.</returns>
		public int Assign(IList<OptionContract> contracts)
		{
			if (contracts == null)
				throw new ArgumentNullException("contracts");

			int assigned = 0;

			for (int i = 0; i < contracts.Count; i++)
			{
				OptionContract c = contracts[i];
				c.PrimitiveBucketIndex = -1;

				for (int b = 0; b < Primitives.Count; b++)
				{
					if (!Primitives[b].Contains(c.DaysToExpiry))
						continue;

					c.PrimitiveBucketIndex = b;
					assigned++;
					break;   // primitives are disjoint, so the first match is the only match
				}
			}

			return assigned;
		}

		/// <summary>
		/// Parses a bucket specification.
		/// </summary>
		/// <remarks>
		/// Format: semicolon-separated entries, each either a single day (<c>0</c>) or an
		/// inclusive range (<c>11-21</c>). A trailing <c>*</c> marks a cumulative bucket, whose
		/// range must be exactly covered by the primitives declared before it.
		/// Example: <c>0;1-5;6-10;11-21;0-21*</c>
		/// </remarks>
		public static BucketSet Parse(string spec)
		{
			if (string.IsNullOrEmpty(spec))
				throw new ArgumentException("Bucket specification is empty.", "spec");

			BucketSet set = new BucketSet();
			string[] parts = spec.Split(';');

			foreach (string rawPart in parts)
			{
				string part = rawPart.Trim();

				if (part.Length == 0)
					continue;

				bool cumulative = part.EndsWith("*", StringComparison.Ordinal);

				if (cumulative)
					part = part.Substring(0, part.Length - 1).Trim();

				int min, max;
				int dash = part.IndexOf('-');

				if (dash < 0)
				{
					if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out min))
						throw new ArgumentException("Unparseable bucket entry: '" + rawPart + "'.", "spec");

					max = min;
				}
				else
				{
					if (!int.TryParse(part.Substring(0, dash).Trim(), NumberStyles.Integer,
							CultureInfo.InvariantCulture, out min)
						|| !int.TryParse(part.Substring(dash + 1).Trim(), NumberStyles.Integer,
							CultureInfo.InvariantCulture, out max))
						throw new ArgumentException("Unparseable bucket range: '" + rawPart + "'.", "spec");
				}

				if (min < 0)
					throw new ArgumentException("Bucket '" + rawPart + "' has a negative lower bound; "
						+ "expired contracts never reach a bucket.", "spec");

				if (max < min)
					throw new ArgumentException("Bucket '" + rawPart + "' has an inverted range.", "spec");

				ExpirationBucket bucket = new ExpirationBucket
				{
					Key = part,
					Label = min == max
						? min.ToString(CultureInfo.InvariantCulture) + " DTE"
						: min.ToString(CultureInfo.InvariantCulture) + "-"
							+ max.ToString(CultureInfo.InvariantCulture) + " DTE",
					MinDte = min,
					MaxDte = max,
					IsCumulative = cumulative
				};

				if (cumulative)
				{
					List<string> components = new List<string>();

					foreach (ExpirationBucket p in set.Primitives)
						if (p.MinDte >= min && p.MaxDte <= max)
							components.Add(p.Key);

					if (components.Count == 0)
						throw new ArgumentException("Cumulative bucket '" + rawPart
							+ "' covers no primitive bucket. Declare its primitives first.", "spec");

					// A cumulative bucket is a sum of primitives, so it must be exactly tiled by
					// them. Allowing a partial cover would silently under-report its gamma.
					int covered = 0;

					foreach (string key in components)
					{
						ExpirationBucket p = set.Find(key);
						covered += p.MaxDte - p.MinDte + 1;
					}

					if (covered != max - min + 1)
						throw new ArgumentException("Cumulative bucket '" + rawPart
							+ "' is not exactly tiled by the primitives declared before it; it would "
							+ "under-report gamma for the days no primitive covers.", "spec");

					bucket.ComponentKeys = components.ToArray();
					bucket.Label += " (cumulative)";
					set.Cumulatives.Add(bucket);
				}
				else
				{
					foreach (ExpirationBucket p in set.Primitives)
						if (bucket.MinDte <= p.MaxDte && p.MinDte <= bucket.MaxDte)
							throw new ArgumentException("Primitive buckets must be disjoint, but '"
								+ bucket.Key + "' overlaps '" + p.Key + "'.", "spec");

					bucket.PrimitiveIndex = set.Primitives.Count;
					set.Primitives.Add(bucket);
				}
			}

			if (set.Primitives.Count == 0)
				throw new ArgumentException("Bucket specification declares no primitive buckets.", "spec");

			return set;
		}

		public string Describe()
		{
			StringBuilder sb = new StringBuilder();

			sb.Append("primitives: ");

			for (int i = 0; i < Primitives.Count; i++)
			{
				if (i > 0) sb.Append(", ");
				sb.Append(Primitives[i].Label);
			}

			if (Cumulatives.Count > 0)
			{
				sb.Append(" | cumulative: ");

				for (int i = 0; i < Cumulatives.Count; i++)
				{
					if (i > 0) sb.Append(", ");
					sb.Append(Cumulatives[i].Key).Append(" = ")
						.Append(string.Join(" + ", Cumulatives[i].ComponentKeys));
				}
			}

			return sb.ToString();
		}
	}
}
