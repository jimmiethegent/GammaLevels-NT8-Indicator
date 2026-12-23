using System;
using System.Collections.Generic;
using System.Globalization;

namespace GammaLevels.Core
{
	/// <summary>Counts describing how well a chain could be resolved into usable contracts.</summary>
	/// <remarks>
	/// Reported rather than summarised into a single number, because "80% usable" means
	/// something very different when the missing 20% is the wings than when it is the money.
	/// The open-interest share is the one to read first: a chain can be 60% usable by contract
	/// count and 99% usable by open interest, and that chain is fine.
	/// </remarks>
	public sealed class ChainCoverage
	{
		public int TotalContracts;
		public int UsableContracts;
		public int DirectIvContracts;
		public int InterpolatedIvContracts;
		public int InvertedIvContracts;
		public int ExcludedContracts;

		/// <summary>Contracts kept for aggregation but not repriceable (no resolvable IV).</summary>
		public int NonRepriceableContracts;

		public double TotalOpenInterest;
		public double UsableOpenInterest;

		public int ContractsBelowMinOpenInterest;
		public int ContractsClampedOpenInterest;
		public int ContractsWithOutOfRangeIv;
		public int ContractsExpired;
		public int ContractsTimeFloored;

		/// <summary>Fraction of contracts with a feed-published implied volatility.</summary>
		public double DirectIvFraction
		{
			get { return TotalContracts > 0 ? (double)DirectIvContracts / TotalContracts : 0.0; }
		}

		/// <summary>Fraction of contracts whose IV had to be interpolated.</summary>
		public double InterpolatedIvFraction
		{
			get { return TotalContracts > 0 ? (double)InterpolatedIvContracts / TotalContracts : 0.0; }
		}

		/// <summary>Fraction of contracts whose IV had to be inverted from published gamma.</summary>
		public double InvertedIvFraction
		{
			get { return TotalContracts > 0 ? (double)InvertedIvContracts / TotalContracts : 0.0; }
		}

		/// <summary>Fraction of contracts that could not be used at all.</summary>
		public double ExcludedFraction
		{
			get { return TotalContracts > 0 ? (double)ExcludedContracts / TotalContracts : 0.0; }
		}

		/// <summary>
		/// Share of total open interest carried by usable contracts. The headline number.
		/// </summary>
		public double UsableOpenInterestFraction
		{
			get { return TotalOpenInterest > 0 ? UsableOpenInterest / TotalOpenInterest : 0.0; }
		}

		public string Describe()
		{
			return string.Format(CultureInfo.InvariantCulture,
				"contracts {0} total / {1} usable / {2} excluded | IV: {3} direct, {4} interpolated, {5} inverted | "
				+ "OI represented {6:P1} ({7:F0} of {8:F0})",
				TotalContracts, UsableContracts, ExcludedContracts,
				DirectIvContracts, InterpolatedIvContracts, InvertedIvContracts,
				UsableOpenInterestFraction, UsableOpenInterest, TotalOpenInterest);
		}
	}

	/// <summary>
	/// Turns raw feed rows into <see cref="OptionContract"/>s with a resolved volatility, a
	/// canonical gamma, and an audit trail explaining both.
	/// </summary>
	public sealed class ChainNormalizer
	{
		private readonly GammaEngineOptions options;

		public ChainNormalizer(GammaEngineOptions options)
		{
			if (options == null)
				throw new ArgumentNullException("options");

			this.options = options;
		}

		/// <summary>
		/// Resolves volatilities and gammas across a whole chain, in place, and leaves the
		/// snapshot internally complete.
		/// </summary>
		/// <remarks>
		/// Takes the snapshot rather than a bare contract list so that coverage statistics,
		/// representative volatility and longest maturity are computed here and stored on it.
		/// They are inputs to calculation confidence, and a caller who had to remember a second
		/// call could silently produce a wrong confidence score instead of an error.
		/// </remarks>
		public ChainCoverage Normalize(ChainSnapshot snapshot)
		{
			if (snapshot == null)
				throw new ArgumentNullException("snapshot");

			// A recentred chain (overnight) computes gamma at the recentred price, but the feed published
			// its gamma at its own quote, so inverting that gamma back to a volatility uses the quote.
			ChainCoverage coverage = NormalizeContracts(snapshot.Contracts, snapshot.UnderlyingPrice, snapshot.QuotedPrice);

			Summarise(snapshot);
			snapshot.Coverage = coverage;
			snapshot.IsNormalized = true;

			return coverage;
		}

		/// <summary>Resolution passes over a bare contract list. Prefer <see cref="Normalize(ChainSnapshot)"/>.</summary>
		private ChainCoverage NormalizeContracts(List<OptionContract> contracts, double referencePrice, double quotedPrice)
		{
			if (contracts == null)
				throw new ArgumentNullException("contracts");

			ChainCoverage coverage = new ChainCoverage();

			// --- Pass 1: sanitise feed values and take whatever IV was published ------
			for (int i = 0; i < contracts.Count; i++)
				SanitiseAndTakeDirectIv(contracts[i]);

			// --- Pass 2: interpolate missing IVs from same-expiry, same-right neighbours ---
			if (options.EnableIvInterpolation)
				InterpolateMissingIv(contracts);

			// --- Pass 3: invert published gamma for whatever is still missing --------
			if (options.EnableIvInversion)
				InvertMissingIv(contracts, quotedPrice > 0 ? quotedPrice : referencePrice);

			// --- Pass 4: canonical gamma and final classification --------------------
			for (int i = 0; i < contracts.Count; i++)
				ResolveCanonicalGamma(contracts[i], referencePrice, coverage);

			return coverage;
		}

		/// <summary>
		/// Open-interest weighted mean implied volatility, and the longest maturity present.
		/// </summary>
		/// <remarks>
		/// Weighted by open interest rather than a plain mean because the wings carry both the
		/// highest volatilities and almost none of the positioning. An unweighted mean of an SPX
		/// chain reads several points above anything the market is actually trading, which would
		/// inflate every coverage requirement derived from it.
		/// </remarks>
		internal static void Summarise(ChainSnapshot snapshot)
		{
			if (snapshot == null || snapshot.Contracts == null)
				return;

			double weighted = 0;
			double weight = 0;
			double maxYears = 0;

			for (int i = 0; i < snapshot.Contracts.Count; i++)
			{
				OptionContract c = snapshot.Contracts[i];

				if (c.YearsToExpiry > maxYears)
					maxYears = c.YearsToExpiry;

				if (c.ResolvedIv <= 0 || c.OpenInterest <= 0)
					continue;

				weighted += c.ResolvedIv * c.OpenInterest;
				weight += c.OpenInterest;
			}

			snapshot.RepresentativeIv = weight > 0 ? weighted / weight : 0.0;
			snapshot.MaxYearsToExpiry = maxYears;
		}

		private void SanitiseAndTakeDirectIv(OptionContract c)
		{
			if (c.OpenInterest <= 0)
			{
				c.OpenInterest = 0;
				c.Flags |= ContractFlags.MissingOpenInterest;
			}
			else if (c.OpenInterest > options.MaxPlausibleOpenInterest)
			{
				c.OpenInterest = options.MaxPlausibleOpenInterest;
				c.Flags |= ContractFlags.OpenInterestClamped;
			}

			if (c.PublishedGamma <= 0 || double.IsNaN(c.PublishedGamma))
			{
				c.PublishedGamma = 0;
				c.Flags |= ContractFlags.MissingPublishedGamma;
			}

			double iv = c.OriginalIv;

			if (iv <= 0 || double.IsNaN(iv))
			{
				c.Flags |= ContractFlags.MissingIv;
				c.ResolvedIv = 0;
				c.IvResolution = IvResolutionMethod.Unavailable;
				return;
			}

			if (iv < options.MinPlausibleIv || iv > options.MaxPlausibleIv)
			{
				// An IV outside the band is treated as missing rather than trusted. It will be
				// offered to interpolation and inversion like any other hole.
				c.Flags |= ContractFlags.ImpliedVolOutOfRange;
				c.ResolvedIv = 0;
				c.IvResolution = IvResolutionMethod.Unavailable;
				return;
			}

			c.ResolvedIv = iv;
			c.IvResolution = IvResolutionMethod.Direct;
		}

		/// <summary>
		/// Fills IV holes by linear interpolation in log-moneyness within one expiry and right.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Log-moneyness ln(K/S) rather than strike, because the volatility smile is
		/// approximately linear in log-moneyness near the money and distinctly non-linear in
		/// strike. Interpolating in the wrong coordinate bends the smile.
		/// </para>
		/// <para>
		/// Calls and puts are interpolated separately. In principle put-call parity forces one
		/// implied volatility per strike, so they should agree — but the feed's published values
		/// differ slightly (observed: 0.1340 vs 0.1337 at the same strike), and mixing two
		/// slightly different surfaces to fill a hole in one of them adds error for no benefit.
		/// </para>
		/// <para>
		/// A hole wider than <see cref="GammaEngineOptions.MaxInterpolationLogMoneynessGap"/> is
		/// left unfilled. Bridging a wide gap invents smile curvature the data does not contain,
		/// and a wrong IV is worse than a missing one because it looks usable.
		/// </para>
		/// </remarks>
		private void InterpolateMissingIv(List<OptionContract> contracts)
		{
			// Group by (expiry, right). A chain is a few dozen groups of a few hundred rows.
			Dictionary<string, List<OptionContract>> groups = new Dictionary<string, List<OptionContract>>();

			for (int i = 0; i < contracts.Count; i++)
			{
				OptionContract c = contracts[i];
				string key = c.ExpiryEt.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + (int)c.Right;

				List<OptionContract> group;
				if (!groups.TryGetValue(key, out group))
				{
					group = new List<OptionContract>();
					groups[key] = group;
				}

				group.Add(c);
			}

			foreach (KeyValuePair<string, List<OptionContract>> pair in groups)
			{
				List<OptionContract> group = pair.Value;
				group.Sort(delegate (OptionContract a, OptionContract b) { return a.Strike.CompareTo(b.Strike); });

				for (int i = 0; i < group.Count; i++)
				{
					OptionContract c = group[i];

					if (c.ResolvedIv > 0)
						continue;

					// Nearest resolved neighbour below and above, by strike.
					OptionContract lo = null;
					OptionContract hi = null;

					for (int j = i - 1; j >= 0; j--)
					{
						if (group[j].ResolvedIv > 0 && group[j].IvResolution == IvResolutionMethod.Direct)
						{
							lo = group[j];
							break;
						}
					}

					for (int j = i + 1; j < group.Count; j++)
					{
						if (group[j].ResolvedIv > 0 && group[j].IvResolution == IvResolutionMethod.Direct)
						{
							hi = group[j];
							break;
						}
					}

					if (lo == null || hi == null)
						continue;   // no bracket: extrapolation is not interpolation, so decline

					double xLo = Math.Log(lo.Strike);
					double xHi = Math.Log(hi.Strike);
					double x = Math.Log(c.Strike);

					if (xHi - xLo > options.MaxInterpolationLogMoneynessGap)
						continue;   // hole too wide to bridge honestly

					double w = (x - xLo) / (xHi - xLo);
					double iv = lo.ResolvedIv + w * (hi.ResolvedIv - lo.ResolvedIv);

					if (iv < options.MinPlausibleIv || iv > options.MaxPlausibleIv)
						continue;

					c.ResolvedIv = iv;
					c.IvResolution = IvResolutionMethod.Interpolated;
				}
			}
		}

		/// <summary>Recovers an IV by inverting Black-Scholes gamma against the published gamma.</summary>
		/// <remarks>
		/// Gamma admits two volatilities for most strikes, so the inversion needs a prior. The
		/// prior used is the open-interest weighted volatility of everything already resolved,
		/// which is the best available statement of "what volatility does this chain trade at".
		/// Contracts whose two roots cannot be separated by that prior are left unresolved
		/// rather than guessed.
		/// </remarks>
		private void InvertMissingIv(List<OptionContract> contracts, double referencePrice)
		{
			double preferred = WeightedMeanResolvedIv(contracts);

			for (int i = 0; i < contracts.Count; i++)
			{
				OptionContract c = contracts[i];

				if (c.ResolvedIv > 0 || c.PublishedGamma <= 0)
					continue;

				double vol;
				bool ok = ImpliedVolFromGamma.TryInvert(
					referencePrice, c.Strike, c.YearsToExpiry, c.PublishedGamma,
					options.RiskFreeRate, options.DividendYield,
					options.MinPlausibleIv, options.MaxPlausibleIv, preferred, out vol);

				if (!ok)
					continue;

				c.ResolvedIv = vol;
				c.IvResolution = IvResolutionMethod.InvertedFromPublishedGamma;
			}
		}

		/// <summary>Open-interest weighted mean of whatever volatilities have already resolved.</summary>
		private static double WeightedMeanResolvedIv(List<OptionContract> contracts)
		{
			double weighted = 0;
			double weight = 0;

			for (int i = 0; i < contracts.Count; i++)
			{
				OptionContract c = contracts[i];

				if (c.ResolvedIv <= 0)
					continue;

				double w = c.OpenInterest > 0 ? c.OpenInterest : 1.0;
				weighted += c.ResolvedIv * w;
				weight += w;
			}

			return weight > 0 ? weighted / weight : 0.0;
		}

		/// <summary>Decides the gamma the model will actually use, and records why.</summary>
		private void ResolveCanonicalGamma(OptionContract c, double referencePrice, ChainCoverage coverage)
		{
			coverage.TotalContracts++;
			coverage.TotalOpenInterest += c.OpenInterest;

			if ((c.Flags & ContractFlags.OpenInterestClamped) != 0)
				coverage.ContractsClampedOpenInterest++;

			if ((c.Flags & ContractFlags.ImpliedVolOutOfRange) != 0)
				coverage.ContractsWithOutOfRangeIv++;

			if ((c.Flags & ContractFlags.Expired) != 0)
				coverage.ContractsExpired++;

			if ((c.Flags & ContractFlags.TimeFloored) != 0)
				coverage.ContractsTimeFloored++;

			// Calculated gamma at the reference price, whenever a volatility exists.
			c.CalculatedGamma = c.ResolvedIv > 0
				? BlackScholes.Gamma(referencePrice, c.Strike, c.YearsToExpiry, c.ResolvedIv,
					options.RiskFreeRate, options.DividendYield)
				: 0.0;

			// Canonical selection. Calculated is preferred because the published value is
			// quantised to four decimal places; the published value is retained regardless.
			if (options.PreferPublishedGamma && c.PublishedGamma > 0)
			{
				c.CanonicalGamma = c.PublishedGamma;
				c.GammaSource = GammaSource.Published;
			}
			else if (c.CalculatedGamma > 0)
			{
				c.CanonicalGamma = c.CalculatedGamma;
				c.GammaSource = GammaSource.Calculated;
			}
			else if (c.PublishedGamma > 0)
			{
				c.CanonicalGamma = c.PublishedGamma;
				c.GammaSource = GammaSource.Published;
			}
			else
			{
				c.CanonicalGamma = 0;
				c.GammaSource = GammaSource.None;
				c.Flags |= ContractFlags.Excluded;
			}

			switch (c.IvResolution)
			{
				case IvResolutionMethod.Direct: coverage.DirectIvContracts++; break;
				case IvResolutionMethod.Interpolated: coverage.InterpolatedIvContracts++; break;
				case IvResolutionMethod.InvertedFromPublishedGamma: coverage.InvertedIvContracts++; break;
			}

			if ((c.Flags & ContractFlags.Excluded) != 0)
			{
				coverage.ExcludedContracts++;
			}
			else
			{
				coverage.UsableContracts++;
				coverage.UsableOpenInterest += c.OpenInterest;

				if (!c.IsRepriceable)
					coverage.NonRepriceableContracts++;
			}
		}

		/// <summary>
		/// Computes annualized time to expiry and the whole-calendar-day count.
		/// </summary>
		/// <remarks>
		/// Days are whole calendar days so that "0 DTE" means "expires today" rather than
		/// "expires within 24 hours" — an elapsed-time comparison makes a 0-day bucket match
		/// nothing at all, because an option expiring at today's close is still a fraction of a
		/// day away. Years are real elapsed time, floored, because that is what the maths needs.
		/// </remarks>
		public void ApplyExpiry(OptionContract c, DateTime expiryEt, DateTime nowEt)
		{
			c.ExpiryEt = expiryEt;
			c.DaysToExpiry = (int)(expiryEt.Date - nowEt.Date).TotalDays;

			double daysLeft = (expiryEt - nowEt).TotalDays;

			if (daysLeft < 0)
				c.Flags |= ContractFlags.Expired;

			double years = daysLeft / 365.0;

			if (years < options.MinYearsToExpiry)
			{
				years = options.MinYearsToExpiry;
				c.Flags |= ContractFlags.TimeFloored;
			}

			c.YearsToExpiry = years;
		}
	}
}
