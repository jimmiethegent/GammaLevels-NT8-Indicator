using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>
	/// Locates where gamma is most densely concentrated inside a structural region.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Phase 4 produced clusters up to 40 points wide. That width is real — it is where the
	/// options structure genuinely sits — but it is too broad to act on, and the weighted centre
	/// alone does not say whether the mass is evenly spread or piled at one end.
	/// </para>
	/// <para>
	/// <b>The region is never shrunk.</b> The cluster keeps its full bounds and its weighted
	/// centre unchanged. This adds an internal locator: a kernel density estimate over the
	/// strike domain, weighted by absolute gamma, evaluated on a fine grid. Its peak answers
	/// "where inside this region is concentration greatest", and the core is the contiguous span
	/// around that peak holding a configurable share of the region's gamma.
	/// </para>
	/// <para>
	/// <b>Bandwidth is chosen from the chain, not from a desired answer.</b> It defaults to a
	/// multiple of the measured median strike spacing, because the spacing is what determines how
	/// finely the market can express a preference: on a 5-point grid a bandwidth much below 5
	/// would resolve individual listed strikes rather than the structure they sample, and one
	/// much above it would smear neighbouring structures together. The multiple, the evaluation
	/// step and the core share are all configurable and were fixed before any comparison with an
	/// externally observed price.
	/// </para>
	/// <para>
	/// A Gaussian kernel is used rather than a boxcar because a boxcar's peak location is a step
	/// function of the strikes included, so it jumps discontinuously as the window slides; the
	/// Gaussian gives a smooth surface with a well-defined interior maximum.
	/// </para>
	/// </remarks>
	public sealed class GammaDensityEstimator
	{
		private readonly GammaEngineOptions options;

		public GammaDensityEstimator(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>The bandwidth that would be used for a given profile.</summary>
		public double ResolveBandwidth(StrikeGammaProfile profile)
		{
			if (options.DensityBandwidthPoints > 0)
				return options.DensityBandwidthPoints;

			double spacing = profile != null ? profile.MedianStrikeSpacing : 0;

			if (spacing <= 0)
				spacing = Math.Max(1.0, (profile != null ? profile.ReferencePrice : 1000.0) * 0.001);

			return spacing * options.DensityBandwidthSpacingMultiple;
		}

		/// <summary>
		/// Computes the density peak and core for a cluster, in place.
		/// </summary>
		/// <remarks>
		/// A single-strike cluster has no interior to locate: the peak is the strike and the core
		/// is a point. Reporting anything else there would be inventing precision.
		/// </remarks>
		public void Locate(GammaCluster cluster, StrikeGammaProfile profile)
		{
			if (cluster == null || cluster.Members == null || cluster.Members.Count == 0)
				return;

			double bandwidth = ResolveBandwidth(profile);

			cluster.DensityBandwidth = bandwidth;

			if (cluster.Members.Count == 1 || cluster.Width <= 0)
			{
				cluster.GammaDensityPeak = cluster.Members[0].Strike;
				cluster.CoreLowerBound = cluster.Members[0].Strike;
				cluster.CoreUpperBound = cluster.Members[0].Strike;
				cluster.DensityPeakIsMeaningful = false;
				return;
			}

			// Evaluate over the cluster's own span, padded by one bandwidth so a peak sitting at
			// an edge is not clipped by the evaluation window itself.
			double pad = bandwidth;
			double lo = cluster.LowerBound - pad;
			double hi = cluster.UpperBound + pad;
			double step = options.DensityEvaluationStepPoints > 0
				? options.DensityEvaluationStepPoints
				: Math.Max(0.05, bandwidth / 20.0);

			int nodes = (int)Math.Floor((hi - lo) / step) + 1;

			if (nodes < 3)
			{
				cluster.GammaDensityPeak = cluster.WeightedCenter;
				cluster.CoreLowerBound = cluster.LowerBound;
				cluster.CoreUpperBound = cluster.UpperBound;
				cluster.DensityPeakIsMeaningful = false;
				return;
			}

			double[] grid = new double[nodes];
			double[] density = new double[nodes];

			double invTwoH2 = 1.0 / (2.0 * bandwidth * bandwidth);

			for (int i = 0; i < nodes; i++)
			{
				double x = lo + i * step;
				double sum = 0;

				for (int m = 0; m < cluster.Members.Count; m++)
				{
					StrikeGammaBucket s = cluster.Members[m];
					double d = x - s.Strike;
					sum += s.AbsoluteGammaExposure * Math.Exp(-d * d * invTwoH2);
				}

				grid[i] = x;
				density[i] = sum;
			}

			// Peak. Ties resolve to the lowest index, then the result is refined by fitting a
			// parabola through the peak and its neighbours - the sub-grid maximum of three
			// samples - so the answer is not quantised to the evaluation step.
			int best = 0;

			for (int i = 1; i < nodes; i++)
				if (density[i] > density[best])
					best = i;

			double peak = grid[best];

			if (best > 0 && best < nodes - 1)
			{
				double y0 = density[best - 1], y1 = density[best], y2 = density[best + 1];
				double denom = y0 - 2 * y1 + y2;

				if (Math.Abs(denom) > 1e-12)
				{
					double offset = 0.5 * (y0 - y2) / denom;

					// A parabolic vertex more than half a step away means the three samples are
					// not bracketing a maximum; keep the grid node rather than extrapolating.
					if (offset > -0.5 && offset < 0.5)
						peak = grid[best] + offset * step;
				}
			}

			// Clamp into the cluster: the padding exists to avoid edge clipping, not to let the
			// peak escape the region it describes.
			if (peak < cluster.LowerBound) peak = cluster.LowerBound;
			if (peak > cluster.UpperBound) peak = cluster.UpperBound;

			cluster.GammaDensityPeak = peak;
			cluster.DensityPeakIsMeaningful = true;

			LocateCore(cluster, grid, density, best, step);
		}

		/// <summary>
		/// Grows a contiguous window outward from the peak until it holds the target share of the
		/// region's gamma.
		/// </summary>
		/// <remarks>
		/// Growth is greedy toward whichever side currently carries more density, so the core
		/// follows the shape of the structure rather than being forced symmetric. An asymmetric
		/// cluster gets an asymmetric core, which is the point.
		/// </remarks>
		private void LocateCore(GammaCluster cluster, double[] grid, double[] density, int peakIndex, double step)
		{
			double total = 0;

			for (int m = 0; m < cluster.Members.Count; m++)
				total += cluster.Members[m].AbsoluteGammaExposure;

			if (total <= 0)
			{
				cluster.CoreLowerBound = cluster.LowerBound;
				cluster.CoreUpperBound = cluster.UpperBound;
				return;
			}

			double target = total * options.ClusterCoreGammaShare;

			int lo = peakIndex;
			int hi = peakIndex;

			while (true)
			{
				double captured = GammaWithin(cluster, grid[lo], grid[hi]);

				if (captured >= target)
					break;

				bool canGoLow = lo > 0;
				bool canGoHigh = hi < grid.Length - 1;

				if (!canGoLow && !canGoHigh)
					break;

				if (!canGoLow) { hi++; continue; }
				if (!canGoHigh) { lo--; continue; }

				// Expand toward the denser side.
				if (density[lo - 1] >= density[hi + 1]) lo--;
				else hi++;
			}

			double coreLo = grid[lo];
			double coreHi = grid[hi];

			// The core describes the inside of the region, so it cannot extend past it.
			if (coreLo < cluster.LowerBound) coreLo = cluster.LowerBound;
			if (coreHi > cluster.UpperBound) coreHi = cluster.UpperBound;

			cluster.CoreLowerBound = coreLo;
			cluster.CoreUpperBound = coreHi;
			cluster.CoreGammaShare = GammaWithin(cluster, coreLo, coreHi) / total;
		}

		private static double GammaWithin(GammaCluster cluster, double lo, double hi)
		{
			double sum = 0;

			for (int m = 0; m < cluster.Members.Count; m++)
			{
				StrikeGammaBucket s = cluster.Members[m];

				if (s.Strike >= lo - 1e-9 && s.Strike <= hi + 1e-9)
					sum += s.AbsoluteGammaExposure;
			}

			return sum;
		}
	}
}
