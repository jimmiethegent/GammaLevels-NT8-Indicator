using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GammaLevels.Core
{
	/// <summary>The weekly Schwab login has lapsed or never happened. Only the user can fix it.</summary>
	public sealed class SchwabLoginRequiredException : Exception
	{
		public SchwabLoginRequiredException(string message) : base(message) { }
	}

	/// <summary>
	/// The user's Schwab app credentials and tokens, kept on this machine only, encrypted for the
	/// current Windows user (added 2026-12-09).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Schwab's OAuth: an access token lasts 30 minutes and is renewed with the refresh token; the
	/// refresh token lasts 7 days from the browser login that issued it and cannot be renewed
	/// without logging in again. <c>tools\SchwabLogin.bat</c> does that login.
	/// </para>
	/// <para>
	/// Encrypted with Windows DPAPI (CurrentUser) through crypt32 directly, because Core can take
	/// no package reference and <c>ProtectedData</c> is a package on netstandard2.0. Only this
	/// Windows account on this machine can read the file. Never in the repo.
	/// </para>
	/// </remarks>
	public sealed class SchwabCredentials
	{
		public string AppKey;
		public string AppSecret;
		public string RefreshToken;
		public DateTime RefreshIssuedUtc;
		public string AccessToken;
		public DateTime AccessExpiresUtc;

		/// <summary>Schwab's fixed refresh-token life.</summary>
		public static readonly TimeSpan RefreshTokenLife = TimeSpan.FromDays(7);

		public DateTime RefreshExpiresUtc { get { return RefreshIssuedUtc + RefreshTokenLife; } }

		public bool HasAppKeys { get { return !string.IsNullOrEmpty(AppKey) && !string.IsNullOrEmpty(AppSecret); } }

		/// <summary>%LOCALAPPDATA%\GammaLevels\schwab\credentials.bin</summary>
		public static string DefaultPath
		{
			get
			{
				return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
					"GammaLevels", "schwab", "credentials.bin");
			}
		}

		/// <summary>Null when the file does not exist.</summary>
		public static SchwabCredentials Load(string path)
		{
			if (!File.Exists(path))
				return null;

			string text = Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(path)));
			SchwabCredentials c = new SchwabCredentials();

			foreach (string line in text.Split('\n'))
			{
				int eq = line.IndexOf('=');

				if (eq <= 0)
					continue;

				string key = line.Substring(0, eq).Trim();
				string value = line.Substring(eq + 1).Trim();

				switch (key)
				{
					case "appKey": c.AppKey = value; break;
					case "appSecret": c.AppSecret = value; break;
					case "refreshToken": c.RefreshToken = value; break;
					case "refreshIssuedUtc": c.RefreshIssuedUtc = ParseUtc(value); break;
					case "accessToken": c.AccessToken = value; break;
					case "accessExpiresUtc": c.AccessExpiresUtc = ParseUtc(value); break;
				}
			}

			return c;
		}

		/// <summary>Writes atomically: a reader never sees half a file.</summary>
		public void Save(string path)
		{
			StringBuilder sb = new StringBuilder();
			sb.Append("appKey=").Append(AppKey ?? "").Append('\n');
			sb.Append("appSecret=").Append(AppSecret ?? "").Append('\n');
			sb.Append("refreshToken=").Append(RefreshToken ?? "").Append('\n');
			sb.Append("refreshIssuedUtc=").Append(FormatUtc(RefreshIssuedUtc)).Append('\n');
			sb.Append("accessToken=").Append(AccessToken ?? "").Append('\n');
			sb.Append("accessExpiresUtc=").Append(FormatUtc(AccessExpiresUtc)).Append('\n');

			Directory.CreateDirectory(Path.GetDirectoryName(path));

			string temp = path + ".tmp";
			File.WriteAllBytes(temp, Dpapi.Protect(Encoding.UTF8.GetBytes(sb.ToString())));

			if (File.Exists(path))
				File.Replace(temp, path, null);
			else
				File.Move(temp, path);
		}

		private static string FormatUtc(DateTime utc)
		{
			return utc == DateTime.MinValue ? "" : utc.ToString("o", CultureInfo.InvariantCulture);
		}

		private static DateTime ParseUtc(string s)
		{
			DateTime d;
			return DateTime.TryParse(s, CultureInfo.InvariantCulture,
				DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d)
				? DateTime.SpecifyKind(d, DateTimeKind.Utc) : DateTime.MinValue;
		}
	}

	/// <summary>Schwab OAuth: the one-off browser login and the 30-minute renewals.</summary>
	/// <remarks>
	/// Market data only. The app is also registered for Accounts and Trading, but nothing in this
	/// project calls a trading or account endpoint, and nothing should.
	/// </remarks>
	public static class SchwabAuth
	{
		public const string AuthorizeEndpoint = "https://api.schwabapi.com/v1/oauth/authorize";
		public const string TokenEndpoint = "https://api.schwabapi.com/v1/oauth/token";

		/// <summary>The callback registered on the user's Schwab app (developer.schwab.com).</summary>
		public const string DefaultCallbackUrl = "https://127.0.0.1:8182";

		/// <summary>Serialises renewals across charts and across processes (NinjaTrader, the login tool).</summary>
		private const string MutexName = "Local\\GammaLevels.SchwabCredentials";

		private static readonly object processLock = new object();

		public static string AuthorizeUrl(string appKey, string callbackUrl)
		{
			return AuthorizeEndpoint + "?client_id=" + Uri.EscapeDataString(appKey)
				+ "&redirect_uri=" + Uri.EscapeDataString(callbackUrl);
		}

		/// <summary>
		/// The authorization code from the address the browser was sent to after login, or null.
		/// </summary>
		/// <remarks>
		/// Schwab's codes end in "@" and arrive percent-encoded ("%40"); the token endpoint wants
		/// the decoded form.
		/// </remarks>
		public static string ExtractCode(string redirectedUrl)
		{
			if (string.IsNullOrEmpty(redirectedUrl))
				return null;

			string s = redirectedUrl.Trim();
			int q = s.IndexOf('?');

			if (q < 0)
				return null;

			foreach (string pair in s.Substring(q + 1).Split('&'))
			{
				int eq = pair.IndexOf('=');

				if (eq > 0 && pair.Substring(0, eq) == "code")
				{
					string code = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
					return code.Length > 0 ? code : null;
				}
			}

			return null;
		}

		/// <summary>Exchanges a login's authorization code for tokens and saves them.</summary>
		public static SchwabCredentials CompleteLogin(HttpClient http, string appKey, string appSecret,
			string redirectedUrl, string callbackUrl, string path)
		{
			string code = ExtractCode(redirectedUrl);

			if (code == null)
				throw new ArgumentException("That address has no ?code= in it. Copy the whole address from the browser after logging in.");

			DateTime nowUtc = DateTime.UtcNow;

			Dictionary<string, string> form = new Dictionary<string, string>
			{
				{ "grant_type", "authorization_code" },
				{ "code", code },
				{ "redirect_uri", callbackUrl }
			};

			string body = PostToken(http, appKey, appSecret, form);

			SchwabCredentials c = new SchwabCredentials
			{
				AppKey = appKey,
				AppSecret = appSecret,
				RefreshIssuedUtc = nowUtc
			};

			ApplyTokenResponse(c, body, nowUtc);

			if (string.IsNullOrEmpty(c.RefreshToken))
				throw new InvalidOperationException("Schwab returned no refresh token.");

			WithLock(delegate { c.Save(path); });
			return c;
		}

		/// <summary>
		/// A valid access token, renewing it first when it has under two minutes left.
		/// </summary>
		/// <exception cref="SchwabLoginRequiredException">No login yet, or the weekly login has lapsed.</exception>
		public static string GetAccessToken(HttpClient http, string path)
		{
			string token = null;

			WithLock(delegate
			{
				SchwabCredentials c = SchwabCredentials.Load(path);
				DateTime nowUtc = DateTime.UtcNow;

				if (c == null || !c.HasAppKeys || string.IsNullOrEmpty(c.RefreshToken))
					throw new SchwabLoginRequiredException("Schwab not logged in - run tools\\SchwabLogin.bat");

				if (!string.IsNullOrEmpty(c.AccessToken) && c.AccessExpiresUtc > nowUtc.AddMinutes(2))
				{
					token = c.AccessToken;
					return;
				}

				if (nowUtc >= c.RefreshExpiresUtc)
					throw new SchwabLoginRequiredException("Schwab weekly login expired - run tools\\SchwabLogin.bat");

				Dictionary<string, string> form = new Dictionary<string, string>
				{
					{ "grant_type", "refresh_token" },
					{ "refresh_token", c.RefreshToken }
				};

				string body;

				try
				{
					body = PostToken(http, c.AppKey, c.AppSecret, form);
				}
				catch (HttpRequestException ex)
				{
					// 400/401 on renewal means Schwab no longer honours the refresh token.
					if (ex.Message.IndexOf("400", StringComparison.Ordinal) >= 0
						|| ex.Message.IndexOf("401", StringComparison.Ordinal) >= 0)
						throw new SchwabLoginRequiredException("Schwab refused the saved login - run tools\\SchwabLogin.bat");
					throw;
				}

				// A renewal does not extend the refresh token's 7 days, whatever it returns.
				string keepRefresh = c.RefreshToken;
				ApplyTokenResponse(c, body, nowUtc);

				if (string.IsNullOrEmpty(c.RefreshToken))
					c.RefreshToken = keepRefresh;

				c.Save(path);
				token = c.AccessToken;
			});

			return token;
		}

		private static string PostToken(HttpClient http, string appKey, string appSecret, Dictionary<string, string> form)
		{
			using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint))
			{
				req.Headers.TryAddWithoutValidation("Authorization",
					"Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(appKey + ":" + appSecret)));
				req.Content = new FormUrlEncodedContent(form);

				using (HttpResponseMessage resp = http.SendAsync(req).GetAwaiter().GetResult())
				{
					string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

					if (!resp.IsSuccessStatusCode)
						throw new HttpRequestException(string.Format(CultureInfo.InvariantCulture,
							"Schwab token request failed: {0} {1}", (int)resp.StatusCode, Shorten(body, 200)));

					return body;
				}
			}
		}

		/// <summary>Takes the tokens out of a token-endpoint response. Public for the tests.</summary>
		public static void ApplyTokenResponse(SchwabCredentials c, string body, DateTime nowUtc)
		{
			string access = CboeChainParser.ReadStringValue(body, "\"access_token\"", 0);

			if (string.IsNullOrEmpty(access))
				throw new InvalidOperationException("Schwab returned no access token.");

			double expiresIn = CboeChainParser.ReadDoubleValue(body, "\"expires_in\"", 0);

			c.AccessToken = access;
			c.AccessExpiresUtc = nowUtc.AddSeconds(expiresIn > 0 ? expiresIn : 1800);

			string refresh = CboeChainParser.ReadStringValue(body, "\"refresh_token\"", 0);

			if (!string.IsNullOrEmpty(refresh))
				c.RefreshToken = refresh;
		}

		private static void WithLock(Action action)
		{
			lock (processLock)
			{
				using (Mutex m = new Mutex(false, MutexName))
				{
					bool owned = false;

					try
					{
						try { owned = m.WaitOne(TimeSpan.FromSeconds(30)); }
						catch (AbandonedMutexException) { owned = true; }

						action();
					}
					finally
					{
						if (owned)
							m.ReleaseMutex();
					}
				}
			}
		}

		private static string Shorten(string s, int max)
		{
			if (string.IsNullOrEmpty(s))
				return "";

			s = s.Replace('\r', ' ').Replace('\n', ' ');
			return s.Length <= max ? s : s.Substring(0, max) + "...";
		}
	}

	/// <summary>Windows DPAPI, current user, without a package reference.</summary>
	internal static class Dpapi
	{
		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
		private struct DataBlob
		{
			public int cbData;
			public IntPtr pbData;
		}

		[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		private static extern bool CryptProtectData(ref DataBlob pDataIn, string szDataDescr, IntPtr pOptionalEntropy,
			IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

		[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
			IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

		[DllImport("kernel32.dll")]
		private static extern IntPtr LocalFree(IntPtr hMem);

		private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

		public static byte[] Protect(byte[] data)
		{
			return Run(data, true);
		}

		public static byte[] Unprotect(byte[] data)
		{
			return Run(data, false);
		}

		private static byte[] Run(byte[] data, bool protect)
		{
			GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
			DataBlob input = new DataBlob { cbData = data.Length, pbData = pin.AddrOfPinnedObject() };
			DataBlob output = new DataBlob();

			try
			{
				bool ok = protect
					? CryptProtectData(ref input, "GammaLevels Schwab", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output)
					: CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output);

				if (!ok)
					throw new InvalidOperationException("Windows could not " + (protect ? "encrypt" : "decrypt")
						+ " the Schwab credentials (error " + Marshal.GetLastWin32Error() + ").");

				byte[] result = new byte[output.cbData];
				Marshal.Copy(output.pbData, result, 0, output.cbData);
				return result;
			}
			finally
			{
				pin.Free();

				if (output.pbData != IntPtr.Zero)
					LocalFree(output.pbData);
			}
		}
	}
}
