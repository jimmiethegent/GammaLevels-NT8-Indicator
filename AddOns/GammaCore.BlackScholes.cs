using System;

namespace GammaLevels.Core
{
	/// <summary>
	/// Generalised Black-Scholes-Merton for a European option on an index paying a continuous
	/// dividend yield.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Every rate here is an explicit parameter. There is no ambient risk-free rate and no
	/// assumed dividend yield; a caller that wants q = 0 has to say q = 0. That is deliberate:
	/// the previous implementation omitted q entirely, which is not the same as choosing zero
	/// and left no place to record the choice.
	/// </para>
	/// <para>
	/// Units, stated once so nothing downstream has to guess:
	/// <list type="bullet">
	/// <item><description><c>s</c>, <c>k</c> — index points (SPX), same scale.</description></item>
	/// <item><description><c>t</c> — years, annualized. 30 days is 30/365.</description></item>
	/// <item><description><c>vol</c> — decimal fraction. 20% vol is 0.20, not 20.</description></item>
	/// <item><description><c>r</c>, <c>q</c> — continuously compounded decimal fractions per year.</description></item>
	/// </list>
	/// Gamma is returned per one index point of underlying move, per one unit of the option
	/// (i.e. before any contract multiplier or open-interest scaling).
	/// </para>
	/// </remarks>
	public static class BlackScholes
	{
		/// <summary>sqrt(2*pi), the normalising constant of the standard normal density.</summary>
		public const double Sqrt2Pi = 2.5066282746310002;

		/// <summary>An at-the-money straddle prices at sqrt(2/pi) of one standard deviation.</summary>
		public const double SqrtTwoOverPi = 0.7978845608028654;

		/// <summary>Standard normal probability density.</summary>
		public static double NormPdf(double x)
		{
			return Math.Exp(-0.5 * x * x) / Sqrt2Pi;
		}

		/// <summary>
		/// The d1 term of Black-Scholes-Merton, with a continuous dividend yield.
		/// </summary>
		public static double D1(double s, double k, double t, double vol, double r, double q)
		{
			double sqrtT = Math.Sqrt(t);
			return (Math.Log(s / k) + (r - q + 0.5 * vol * vol) * t) / (vol * sqrtT);
		}

		/// <summary>
		/// Gamma: the second derivative of option value with respect to the underlying.
		/// </summary>
		/// <remarks>
		/// Identical for calls and puts, which is why the right is not a parameter. Put-call
		/// parity differentiates to zero in the second derivative, so a call and a put on the
		/// same strike and expiry have the same gamma by construction — not by convention, and
		/// not something a data feed is free to disagree about.
		///
		/// Returns 0 rather than NaN for degenerate inputs so that a single bad contract cannot
		/// poison an aggregate sum. Callers that need to know the difference should test their
		/// inputs first; <see cref="ChainNormalizer"/> does exactly that and flags them.
		/// </remarks>
		public static double Gamma(double s, double k, double t, double vol, double r, double q)
		{
			if (s <= 0 || k <= 0 || t <= 0 || vol <= 0)
				return 0.0;

			if (double.IsNaN(s) || double.IsNaN(k) || double.IsNaN(t) || double.IsNaN(vol))
				return 0.0;

			double sqrtT = Math.Sqrt(t);
			double d1 = (Math.Log(s / k) + (r - q + 0.5 * vol * vol) * t) / (vol * sqrtT);
			double pdf = Math.Exp(-0.5 * d1 * d1) / Sqrt2Pi;

			// The exp(-qT) factor is the dividend discount on the underlying's forward. With
			// q = 0 this reduces exactly to the textbook non-dividend form.
			double gamma = Math.Exp(-q * t) * pdf / (s * vol * sqrtT);

			return double.IsNaN(gamma) || double.IsInfinity(gamma) ? 0.0 : gamma;
		}

		/// <summary>Delta, for diagnostics and for cross-checking the feed's own published value.</summary>
		public static double Delta(double s, double k, double t, double vol, double r, double q, OptionRight right)
		{
			if (s <= 0 || k <= 0 || t <= 0 || vol <= 0)
				return 0.0;

			double d1 = D1(s, k, t, vol, r, q);
			double discount = Math.Exp(-q * t);
			double nd1 = NormCdf(d1);

			return right == OptionRight.Call ? discount * nd1 : discount * (nd1 - 1.0);
		}

		/// <summary>
		/// Standard normal cumulative distribution, via Abramowitz and Stegun 7.1.26 on erf.
		/// </summary>
		/// <remarks>Absolute error below 1.5e-7, which is far finer than anything downstream needs.</remarks>
		public static double NormCdf(double x)
		{
			return 0.5 * (1.0 + Erf(x / Math.Sqrt(2.0)));
		}

		private static double Erf(double x)
		{
			int sign = x < 0 ? -1 : 1;
			x = Math.Abs(x);

			const double a1 = 0.254829592;
			const double a2 = -0.284496736;
			const double a3 = 1.421413741;
			const double a4 = -1.453152027;
			const double a5 = 1.061405429;
			const double p = 0.3275911;

			double t = 1.0 / (1.0 + p * x);
			double y = 1.0 - (((((a5 * t + a4) * t) + a3) * t + a2) * t + a1) * t * Math.Exp(-x * x);

			return sign * y;
		}

		/// <summary>
		/// Vega. Not used by the gamma model, but it is the derivative that makes gamma
		/// inversion well behaved and it is cheap to expose for diagnostics.
		/// </summary>
		public static double Vega(double s, double k, double t, double vol, double r, double q)
		{
			if (s <= 0 || k <= 0 || t <= 0 || vol <= 0)
				return 0.0;

			double d1 = D1(s, k, t, vol, r, q);
			return s * Math.Exp(-q * t) * NormPdf(d1) * Math.Sqrt(t);
		}
	}

	/// <summary>
	/// Recovers an implied volatility from a published gamma by inverting Black-Scholes.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is a last resort, used only when a contract has no implied volatility of its own and
	/// no usable neighbours to interpolate from. It exists so that such contracts can still be
	/// repriced across hypothetical underlying prices instead of being silently dropped from the
	/// curve while remaining in the strike profile — the population mismatch identified in the
	/// Phase 1 audit.
	/// </para>
	/// <para>
	/// Gamma is <b>not monotonic</b> in volatility, which is what makes this delicate. Writing
	/// u = sigma*sqrt(T) and m = ln(S/K) + (r-q)T, gamma is proportional to exp(-d1^2/2)/u with
	/// d1 = m/u + u/2. Setting d(ln gamma)/du = 0 gives u^4/4 + u^2 - m^2 = 0, so the turning
	/// point is at
	/// <code>u* = sqrt(2*(sqrt(1 + m^2) - 1)),   sigma* = u* / sqrt(T)</code>
	/// Gamma rises below sigma* and falls above it, so a given gamma generally has <b>two</b>
	/// roots and inversion is genuinely ambiguous. At the money (m = 0) the turning point is at
	/// zero and gamma decreases throughout, leaving a single root.
	/// </para>
	/// <para>
	/// Because the ambiguity is real rather than a numerical artefact, it is not resolved by
	/// guessing. The caller supplies <c>preferredVol</c> — in practice the chain's own
	/// open-interest weighted volatility — and the root nearest it is returned. Without a hint,
	/// a contract with two valid roots is <b>rejected</b>, because reporting either one would be
	/// asserting something the data does not determine.
	/// </para>
	/// <para>
	/// Bisection rather than Newton: the derivative changes sign across the turning point, and a
	/// Newton step that jumps it diverges. Bisection on a verified bracket cannot.
	/// </para>
	/// </remarks>
	public static class ImpliedVolFromGamma
	{
		/// <summary>
		/// The volatility at which gamma is maximised for a given strike and maturity.
		/// </summary>
		/// <remarks>Returns 0 at the money, where gamma decreases monotonically in volatility.</remarks>
		public static double TurningPointVol(double s, double k, double t, double r, double q)
		{
			if (s <= 0 || k <= 0 || t <= 0)
				return 0.0;

			double m = Math.Log(s / k) + (r - q) * t;

			if (Math.Abs(m) < 1e-15)
				return 0.0;

			double uStar = Math.Sqrt(2.0 * (Math.Sqrt(1.0 + m * m) - 1.0));

			return uStar / Math.Sqrt(t);
		}

		/// <summary>
		/// Attempts to find a volatility reproducing <paramref name="targetGamma"/>.
		/// </summary>
		/// <param name="preferredVol">
		/// Disambiguates when gamma admits two roots. Pass the chain's representative volatility.
		/// Pass 0 to reject ambiguous cases instead of choosing.
		/// </param>
		/// <returns>True when a solution inside [minVol, maxVol] reproduces the target within tolerance.</returns>
		public static bool TryInvert(double s, double k, double t, double targetGamma,
			double r, double q, double minVol, double maxVol, double preferredVol, out double vol)
		{
			vol = 0.0;

			if (s <= 0 || k <= 0 || t <= 0 || targetGamma <= 0)
				return false;

			if (minVol <= 0 || maxVol <= minVol)
				return false;

			double peak = TurningPointVol(s, k, t, r, q);

			// Rising branch [minVol, peak] and falling branch [peak, maxVol]. Either may be
			// empty, and either may fail to bracket the target.
			double rising = 0.0;
			double falling = 0.0;

			bool haveRising = peak > minVol
				&& TryBisect(s, k, t, targetGamma, r, q, minVol, Math.Min(peak, maxVol), out rising)
				&& Validate(s, k, t, targetGamma, r, q, minVol, maxVol, rising);

			bool haveFalling = maxVol > Math.Max(peak, minVol)
				&& TryBisect(s, k, t, targetGamma, r, q, Math.Max(peak, minVol), maxVol, out falling)
				&& Validate(s, k, t, targetGamma, r, q, minVol, maxVol, falling);

			if (!haveRising && !haveFalling)
				return false;

			if (haveRising && !haveFalling) { vol = rising; return true; }
			if (haveFalling && !haveRising) { vol = falling; return true; }

			// Both branches produced a valid root. The data does not say which is right.
			if (preferredVol <= 0)
				return false;

			vol = Math.Abs(rising - preferredVol) <= Math.Abs(falling - preferredVol) ? rising : falling;
			return true;
		}

		/// <summary>Bisects a monotonic branch for the target gamma.</summary>
		private static bool TryBisect(double s, double k, double t, double targetGamma,
			double r, double q, double lo, double hi, out double vol)
		{
			vol = 0.0;

			if (hi <= lo)
				return false;

			double gLo = BlackScholes.Gamma(s, k, t, lo, r, q);
			double gHi = BlackScholes.Gamma(s, k, t, hi, r, q);

			if ((gLo - targetGamma) * (gHi - targetGamma) > 0)
				return false;   // target is not bracketed on this branch

			// 80 bisections drives a bracket of width <= 5 below 1e-22; the loop normally exits
			// far earlier on the tolerance test.
			for (int i = 0; i < 80; i++)
			{
				double mid = 0.5 * (lo + hi);
				double gMid = BlackScholes.Gamma(s, k, t, mid, r, q);

				if (Math.Abs(gMid - targetGamma) <= 1e-14 || hi - lo < 1e-12)
				{
					vol = mid;
					return true;
				}

				if ((gLo - targetGamma) * (gMid - targetGamma) <= 0)
				{
					hi = mid;
				}
				else
				{
					lo = mid;
					gLo = gMid;
				}
			}

			vol = 0.5 * (lo + hi);
			return true;
		}

		/// <summary>
		/// Confirms a candidate actually reproduces the target and sits inside the plausible band.
		/// </summary>
		/// <remarks>
		/// The relative tolerance is 2% because the published gamma being inverted is itself
		/// quantised to four decimal places. Demanding a tighter match than the input carries
		/// would reject correct answers.
		/// </remarks>
		private static bool Validate(double s, double k, double t, double targetGamma,
			double r, double q, double minVol, double maxVol, double vol)
		{
			if (vol <= minVol * 1.0000001 || vol >= maxVol * 0.9999999)
				return false;   // pinned to a bracket end is not a solution

			double check = BlackScholes.Gamma(s, k, t, vol, r, q);

			if (check <= 0)
				return false;

			double relative = Math.Abs(check - targetGamma) / targetGamma;
			return relative <= 0.02;
		}
	}
}
