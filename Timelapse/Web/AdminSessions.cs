using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BPUtil.SimpleHttp;

namespace Timelapse.Web
{
	/// <summary>
	/// <para>In-memory admin sessions and login throttling.</para>
	/// <list type="bullet">
	/// <item>Session tokens are 256-bit random values; only their SHA-256 hashes are kept, so a memory dump does not yield usable tokens.</item>
	/// <item>The cookie is <c>__Host-</c> prefixed, HttpOnly, Secure and SameSite=Strict, and has no expiry (it ends with the browser session).</item>
	/// <item>Every state-changing request must also carry the session's CSRF token in a header.</item>
	/// <item>Sessions expire after <see cref="IdleTimeout"/> of inactivity or <see cref="AbsoluteTimeout"/> in total, and are all revoked when the password or username changes.</item>
	/// <item>Failed logins are throttled per client address and globally.</item>
	/// </list>
	/// </summary>
	public sealed class AdminSessions
	{
		public const string CookieName = "__Host-timelapse-admin";
		public static readonly TimeSpan IdleTimeout = TimeSpan.FromHours(8);
		public static readonly TimeSpan AbsoluteTimeout = TimeSpan.FromDays(7);
		private const int MaxSessions = 100;

		public sealed class Session
		{
			public string Username;
			public string CsrfToken;
			public DateTime CreatedUtc;
			public DateTime LastSeenUtc;
		}

		private readonly ConcurrentDictionary<string, Session> sessions = new ConcurrentDictionary<string, Session>(StringComparer.Ordinal);

		#region Sessions
		/// <summary>Creates a session and returns the raw token (to be sent only in the cookie).</summary>
		public string Create(string username, out Session session)
		{
			Prune();
			if (sessions.Count >= MaxSessions)
			{
				// Evict the least recently used session.
				KeyValuePair<string, Session> oldest = sessions.OrderBy(kv => kv.Value.LastSeenUtc).FirstOrDefault();
				if (oldest.Key != null)
					sessions.TryRemove(oldest.Key, out _);
			}
			string token = WebCommon.RandomToken(32);
			session = new Session()
			{
				Username = username,
				CsrfToken = WebCommon.RandomToken(32),
				CreatedUtc = DateTime.UtcNow,
				LastSeenUtc = DateTime.UtcNow,
			};
			sessions[Hash(token)] = session;
			return token;
		}

		/// <summary>Gets the session identified by the request's cookie, or null.  Refreshes its idle timer.</summary>
		public Session Get(HttpProcessor p)
		{
			string token = GetCookieToken(p);
			if (token == null)
				return null;
			string key = Hash(token);
			if (!sessions.TryGetValue(key, out Session s))
				return null;
			DateTime now = DateTime.UtcNow;
			if (now - s.LastSeenUtc > IdleTimeout || now - s.CreatedUtc > AbsoluteTimeout)
			{
				sessions.TryRemove(key, out _);
				return null;
			}
			s.LastSeenUtc = now;
			return s;
		}

		/// <summary>Ends the session identified by the request's cookie.</summary>
		public void Remove(HttpProcessor p)
		{
			string token = GetCookieToken(p);
			if (token != null)
				sessions.TryRemove(Hash(token), out _);
		}

		/// <summary>Ends every session except (optionally) one.</summary>
		public void RemoveAll(Session except = null)
		{
			foreach (KeyValuePair<string, Session> kv in sessions.ToArray())
				if (kv.Value != except)
					sessions.TryRemove(kv.Key, out _);
		}

		private void Prune()
		{
			DateTime now = DateTime.UtcNow;
			foreach (KeyValuePair<string, Session> kv in sessions.ToArray())
				if (now - kv.Value.LastSeenUtc > IdleTimeout || now - kv.Value.CreatedUtc > AbsoluteTimeout)
					sessions.TryRemove(kv.Key, out _);
		}

		private static string Hash(string token)
		{
			return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
		}

		/// <summary>Reads the session cookie from the request (manually, so malformed cookies cannot cause surprises).</summary>
		private static string GetCookieToken(HttpProcessor p)
		{
			string[] headers = p.Request.Headers.GetValues("Cookie");
			foreach (string header in headers)
			{
				foreach (string part in header.Split(';'))
				{
					int eq = part.IndexOf('=');
					if (eq <= 0)
						continue;
					if (part.Substring(0, eq).Trim() != CookieName)
						continue;
					string v = part.Substring(eq + 1).Trim();
					if (v.Length >= 32 && v.Length <= 64 && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
						return v;
				}
			}
			return null;
		}

		/// <summary>Adds the Set-Cookie header establishing a session.  Call after the response body is configured.</summary>
		public static void SetCookie(HttpProcessor p, string token)
		{
			p.Response.Headers.Add("Set-Cookie", CookieName + "=" + token + "; Path=/; Secure; HttpOnly; SameSite=Strict");
		}

		/// <summary>Adds the Set-Cookie header which deletes the session cookie.</summary>
		public static void ClearCookie(HttpProcessor p)
		{
			p.Response.Headers.Add("Set-Cookie", CookieName + "=; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=0");
		}
		#endregion

		#region Login throttling
		private sealed class Failures
		{
			public int Count;
			public DateTime LastUtc;
		}
		private readonly ConcurrentDictionary<string, Failures> failures = new ConcurrentDictionary<string, Failures>(StringComparer.Ordinal);
		/// <summary>Limits concurrent password verifications (each is deliberately expensive).</summary>
		private readonly SemaphoreSlim verifySlots = new SemaphoreSlim(2, 2);
		private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
		private const int FreeAttempts = 5;
		private const int MaxAttempts = 20;

		/// <summary>
		/// Returns how long the client must wait before another login attempt is evaluated, or <see cref="TimeSpan.Zero"/>.
		/// After <see cref="FreeAttempts"/> failures the delay grows exponentially; after <see cref="MaxAttempts"/> the client is
		/// locked out until <see cref="FailureWindow"/> passes without a failure.
		/// </summary>
		public TimeSpan GetLoginDelay(IPAddress client)
		{
			string key = client.ToString();
			if (!failures.TryGetValue(key, out Failures f))
				return TimeSpan.Zero;
			lock (f)
			{
				DateTime now = DateTime.UtcNow;
				if (now - f.LastUtc > FailureWindow)
				{
					failures.TryRemove(key, out _);
					return TimeSpan.Zero;
				}
				if (f.Count >= MaxAttempts)
					return f.LastUtc + FailureWindow - now;
				if (f.Count < FreeAttempts)
					return TimeSpan.Zero;
				TimeSpan required = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, f.Count - FreeAttempts)));
				TimeSpan remaining = f.LastUtc + required - now;
				return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
			}
		}

		public void RecordFailure(IPAddress client)
		{
			if (failures.Count > 10000)
				failures.Clear();
			Failures f = failures.GetOrAdd(client.ToString(), _ => new Failures());
			lock (f)
			{
				f.Count++;
				f.LastUtc = DateTime.UtcNow;
			}
		}

		public void RecordSuccess(IPAddress client)
		{
			failures.TryRemove(client.ToString(), out _);
		}

		/// <summary>Runs a password verification with bounded concurrency.</summary>
		public async Task<bool> VerifyAsync(Func<bool> verify, CancellationToken ct)
		{
			await verifySlots.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				return await Task.Run(verify, ct).ConfigureAwait(false);
			}
			finally
			{
				verifySlots.Release();
			}
		}
		#endregion
	}
}
