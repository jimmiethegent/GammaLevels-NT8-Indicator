using System;
using System.Collections.Generic;

namespace GammaLevels.Core
{
	/// <summary>
	/// Which central-tendency measure is used as the "average positioning" reference.
	/// </summary>
	/// <remarks>
	/// The reference divides out of the concentration metric, so it decides what "1.0x average
	/// positioning" means. A reference that one enormous strike can drag upward makes every other
	/// strike look under-positioned, which is the opposite of what the metric is for.
	/// </remarks>
	public enum CentralTendency
	{
		/// <summary>Arithmetic mean. Sensitive to a single outlier.</summary>
		Mean = 0,

		/// <summary>Median. Maximally robust, but insensitive to genuinely broad shifts.</summary>
		Median = 1,

		/// <summary>Mean of the values remaining after trimming a fraction from each tail.</summary>
		TrimmedMean = 2
	}

	/// <summary>Small deterministic statistics helpers.</summary>
	/// <remarks>
	/// Deterministic by construction: sorting is total on doubles here (no NaN reaches these),
	/// and trimming counts are computed from the length rather than from a floating threshold, so
	/// the same input always produces the same output bit-for-bit.
	/// </remarks>
	public static class Stats
	{
		public static double Mean(IList<double> values)
		{
			if (values == null || values.Count == 0)
				return 0.0;

			double sum = 0;

			for (int i = 0; i < values.Count; i++)
				sum += values[i];

			return sum / values.Count;
		}

		/// <summary>Median. For an even count, the mean of the two central values.</summary>
		public static double Median(IList<double> values)
		{
			if (values == null || values.Count == 0)
				return 0.0;

			double[] sorted = new double[values.Count];
			values.CopyTo(sorted, 0);
			Array.Sort(sorted);

			int n = sorted.Length;

			return n % 2 == 1
				? sorted[n / 2]
				: 0.5 * (sorted[n / 2 - 1] + sorted[n / 2]);
		}

		/// <summary>
		/// Mean of the values left after discarding <paramref name="trimFraction"/> from each tail.
		/// </summary>
		/// <remarks>
		/// Trims from BOTH tails, symmetrically, which is what makes it an unbiased estimator of
		/// the centre rather than a one-sided filter. With fewer than three values there is
		/// nothing to trim and it falls back to the plain mean.
		/// </remarks>
		public static double TrimmedMean(IList<double> values, double trimFraction)
		{
			if (values == null || values.Count == 0)
				return 0.0;

			if (trimFraction <= 0 || values.Count < 3)
				return Mean(values);

			if (trimFraction >= 0.5)
				return Median(values);

			double[] sorted = new double[values.Count];
			values.CopyTo(sorted, 0);
			Array.Sort(sorted);

			int cut = (int)Math.Floor(sorted.Length * trimFraction);

			if (cut * 2 >= sorted.Length)
				cut = (sorted.Length - 1) / 2;

			double sum = 0;
			int count = 0;

			for (int i = cut; i < sorted.Length - cut; i++)
			{
				sum += sorted[i];
				count++;
			}

			return count > 0 ? sum / count : Mean(values);
		}

		/// <summary>Applies the selected measure.</summary>
		public static double Central(IList<double> values, CentralTendency measure, double trimFraction)
		{
			switch (measure)
			{
				case CentralTendency.Median: return Median(values);
				case CentralTendency.TrimmedMean: return TrimmedMean(values, trimFraction);
				default: return Mean(values);
			}
		}

		/// <summary>Value at a fractional rank, 0 lowest to 1 highest, by linear interpolation.</summary>
		public static double Quantile(IList<double> values, double q)
		{
			if (values == null || values.Count == 0)
				return 0.0;

			double[] sorted = new double[values.Count];
			values.CopyTo(sorted, 0);
			Array.Sort(sorted);

			if (q <= 0) return sorted[0];
			if (q >= 1) return sorted[sorted.Length - 1];

			double pos = q * (sorted.Length - 1);
			int lo = (int)Math.Floor(pos);
			int hi = (int)Math.Ceiling(pos);

			if (lo == hi)
				return sorted[lo];

			return sorted[lo] + (pos - lo) * (sorted[hi] - sorted[lo]);
		}
	}
}
