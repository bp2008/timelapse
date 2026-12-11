using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Timelapse.Security;

namespace Timelapse.Ftp
{
	/// <summary>
	/// <para>Password checks for FTP accounts.</para>
	/// <para>New passwords are stored as PBKDF2 (<see cref="PasswordHasher"/>).  Hashes imported from FileZilla Server 0.9.x
	/// (<c>fz-sha512$salt$hex</c>: SHA-512 of password + salt; <c>fz-md5$hex</c>: unsalted MD5 from older versions) are accepted
	/// and should be replaced with PBKDF2 after the first successful login (<see cref="Result.NeedsUpgrade"/>).</para>
	/// <para>PBKDF2 is deliberately slow, and cameras may log in for every upload.  After a successful check, a keyed MAC of
	/// (user, stored hash, password) is remembered in memory for an hour so repeat logins are cheap.  The MAC key is random per
	/// process and never leaves memory.  At most two slow checks run at once, which bounds the CPU an attacker can consume.</para>
	/// </summary>
	public static class FtpAuth
	{
		/// <summary>Outcome of a password check.</summary>
		public readonly struct Result
		{
			public readonly bool Ok;
			public readonly bool NeedsUpgrade;
			public Result(bool ok, bool needsUpgrade) { Ok = ok; NeedsUpgrade = needsUpgrade; }
		}

		private static readonly byte[] cacheKey = RandomNumberGenerator.GetBytes(32);
		private static readonly ConcurrentDictionary<string, (byte[] mac, DateTime expiresUtc)> cache = new ConcurrentDictionary<string, (byte[], DateTime)>(StringComparer.Ordinal);
		private static readonly SemaphoreSlim slowGate = new SemaphoreSlim(2, 2);
		private static readonly Lazy<string> dummyHash = new Lazy<string>(() => PasswordHasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))));
		private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(1);

		/// <summary>
		/// Checks a password.  Pass a null <paramref name="storedHash"/> for an unknown user: the same work is done so the
		/// response time does not reveal which user names exist.
		/// </summary>
		public static async Task<Result> VerifyAsync(string username, string password, string storedHash, CancellationToken ct)
		{
			if (password == null || password.Length > PasswordHasher.MaxPasswordLength)
				return new Result(false, false);
			string cacheId = (username ?? "").ToLowerInvariant();
			byte[] mac = Mac(cacheId, storedHash ?? "", password);
			if (storedHash != null && cache.TryGetValue(cacheId, out var entry) && entry.expiresUtc > DateTime.UtcNow && CryptographicOperations.FixedTimeEquals(entry.mac, mac))
				return new Result(true, IsLegacy(storedHash));

			await slowGate.WaitAsync(ct).ConfigureAwait(false);
			bool ok;
			try
			{
				ok = await Task.Run(() => VerifySlow(password, storedHash ?? dummyHash.Value) && storedHash != null, ct).ConfigureAwait(false);
			}
			finally
			{
				slowGate.Release();
			}
			if (ok)
			{
				if (cache.Count > 10_000)
					cache.Clear();
				cache[cacheId] = (mac, DateTime.UtcNow + CacheLifetime);
			}
			return new Result(ok, ok && IsLegacy(storedHash));
		}

		/// <summary>Forgets a remembered successful login (call when a password or account changes).</summary>
		public static void Forget(string username) => cache.TryRemove((username ?? "").ToLowerInvariant(), out _);

		/// <summary>True for hash formats that should be replaced after a successful login.</summary>
		public static bool IsLegacy(string storedHash) => storedHash != null && (storedHash.StartsWith("fz-sha512$", StringComparison.Ordinal) || storedHash.StartsWith("fz-md5$", StringComparison.Ordinal));

		private static byte[] Mac(string user, string storedHash, string password)
		{
			byte[] data = Encoding.UTF8.GetBytes(user + "\0" + storedHash + "\0" + password);
			return HMACSHA256.HashData(cacheKey, data);
		}

		/// <summary>Verifies against any supported stored format.</summary>
		internal static bool VerifySlow(string password, string stored)
		{
			if (stored.StartsWith("fz-sha512$", StringComparison.Ordinal))
			{
				// The salt may itself contain '$'; the hex digest after the last '$' cannot.
				int last = stored.LastIndexOf('$');
				string salt = stored.Substring(10, Math.Max(0, last - 10));
				if (last < 10 || !TryHex(stored.Substring(last + 1), 64, out byte[] expected))
					return false;
				byte[] actual = SHA512.HashData(Encoding.UTF8.GetBytes(password + salt));
				return CryptographicOperations.FixedTimeEquals(actual, expected);
			}
			if (stored.StartsWith("fz-md5$", StringComparison.Ordinal))
			{
				string[] parts = stored.Split('$');
				if (parts.Length != 2 || !TryHex(parts[1], 16, out byte[] expected))
					return false;
				byte[] actual = MD5.HashData(Encoding.UTF8.GetBytes(password));
				return CryptographicOperations.FixedTimeEquals(actual, expected);
			}
			return PasswordHasher.Verify(password, stored);
		}

		private static bool TryHex(string hex, int bytes, out byte[] result)
		{
			result = null;
			if (hex == null || hex.Length != bytes * 2)
				return false;
			try
			{
				result = Convert.FromHexString(hex);
				return true;
			}
			catch (FormatException)
			{
				return false;
			}
		}
	}
}
