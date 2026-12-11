using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BPUtil;
using Timelapse.Config;
using Timelapse.Security;

namespace Timelapse.Ftp
{
	/// <summary>
	/// <para>Blocks client addresses that fail to log in too often (similar to fail2ban).</para>
	/// <para>IPv4 addresses are tracked individually.  IPv6 addresses are tracked per /64 network, because one client
	/// normally controls a whole /64 and could otherwise rotate addresses freely.</para>
	/// <para>Only addresses are blocked, never accounts: blocking an account would let anyone lock a camera out.</para>
	/// <para>Blocks survive restarts (<c>ftp-bans.json</c> in the data directory).</para>
	/// </summary>
	public sealed class FtpLockout
	{
		/// <summary>An active block.</summary>
		public sealed class Ban
		{
			public string Key { get; set; }
			public DateTime StartUtc { get; set; }
			public DateTime UntilUtc { get; set; }
			public int Failures { get; set; }
			public string LastUser { get; set; }
			public string Reason { get; set; }
			public bool Manual { get; set; }
			/// <summary>Connection attempts refused while blocked.</summary>
			public long Refused { get; set; }
		}

		/// <summary>Recent failures from one address.</summary>
		public sealed class Tracker
		{
			public string Key;
			public readonly Queue<DateTime> Failures = new Queue<DateTime>();
			public string LastUser;
			public DateTime LastFailureUtc;
			/// <summary>Number of blocks in the current escalation period.</summary>
			public int BanCount;
			public DateTime LastBanUtc;
		}

		private const int MaxTrackers = 100_000;
		private readonly object sync = new object();
		private readonly Dictionary<string, Ban> bans = new Dictionary<string, Ban>(StringComparer.Ordinal);
		private readonly Dictionary<string, Tracker> trackers = new Dictionary<string, Tracker>(StringComparer.Ordinal);
		private readonly string stateFile;
		private readonly Func<FtpLockoutSettings> settings;
		private long exemptRevision = -1;
		private IpAllowList exempt = IpAllowList.Parse(Array.Empty<string>());

		/// <summary>Raised when an address is blocked (key, ban).</summary>
		public event Action<Ban> Banned;

		/// <param name="stateFile">Where blocks are persisted, or null to keep them in memory only.</param>
		/// <param name="settings">Returns the current lockout settings.</param>
		public FtpLockout(string stateFile, Func<FtpLockoutSettings> settings)
		{
			this.stateFile = stateFile;
			this.settings = settings;
			Load();
		}

		/// <summary>The key an address is tracked under: the address itself for IPv4, its /64 network for IPv6.</summary>
		public static string KeyFor(IPAddress ip)
		{
			ip = IpRange.Normalize(ip);
			if (ip.AddressFamily != AddressFamily.InterNetworkV6)
				return ip.ToString();
			byte[] b = ip.GetAddressBytes();
			for (int i = 8; i < 16; i++)
				b[i] = 0;
			return new IPAddress(b).ToString() + "/64";
		}

		private bool IsExempt(IPAddress ip)
		{
			RuntimeConfig rc = SettingsStore.CurrentOrNull;
			if (rc != null && rc.Revision != exemptRevision)
			{
				exempt = IpAllowList.Parse(settings().ExemptIpRanges);
				exemptRevision = rc.Revision;
			}
			else if (rc == null)
				exempt = IpAllowList.Parse(settings().ExemptIpRanges);
			return exempt.Contains(IpRange.Normalize(ip));
		}

		/// <summary>True if the address is blocked right now.  Counts the refusal.</summary>
		public bool IsBanned(IPAddress ip, out Ban ban)
		{
			string key = KeyFor(ip);
			lock (sync)
			{
				if (bans.TryGetValue(key, out ban))
				{
					if (ban.UntilUtc > DateTime.UtcNow)
					{
						ban.Refused++;
						return true;
					}
					bans.Remove(key);
					SaveLocked();
				}
			}
			ban = null;
			return false;
		}

		/// <summary>Records a failed login.  Returns the new block if this failure caused one.</summary>
		public Ban RecordFailure(IPAddress ip, string user, string reason)
		{
			FtpLockoutSettings s = settings();
			if (!s.Enabled || IsExempt(ip))
				return null;
			string key = KeyFor(ip);
			DateTime now = DateTime.UtcNow;
			Ban created = null;
			lock (sync)
			{
				if (bans.TryGetValue(key, out Ban existing))
				{
					if (existing.UntilUtc > now)
						return null; // Already banned (e.g. a session opened before the ban); don't pile up failures.
					bans.Remove(key);
				}
				if (!trackers.TryGetValue(key, out Tracker t))
				{
					if (trackers.Count >= MaxTrackers)
						PruneLocked(now, force: true);
					trackers[key] = t = new Tracker() { Key = key };
				}
				t.Failures.Enqueue(now);
				t.LastUser = user;
				t.LastFailureUtc = now;
				DateTime windowStart = now - TimeSpan.FromMinutes(s.WindowMinutes);
				while (t.Failures.Count > 0 && t.Failures.Peek() < windowStart)
					t.Failures.Dequeue();
				while (t.Failures.Count > 1000)
					t.Failures.Dequeue();
				if (t.Failures.Count >= s.MaxFailures)
				{
					if (now - t.LastBanUtc > TimeSpan.FromHours(24))
						t.BanCount = 0;
					double minutes = Math.Min((double)s.MaxBanMinutes, s.BanMinutes * Math.Pow(2, Math.Min(t.BanCount, 30)));
					created = new Ban()
					{
						Key = key,
						StartUtc = now,
						UntilUtc = now.AddMinutes(minutes),
						Failures = t.Failures.Count,
						LastUser = user,
						Reason = t.Failures.Count + " failed logins within " + s.WindowMinutes + " minutes" + (t.BanCount > 0 ? " (repeat offense #" + (t.BanCount + 1) + ")" : "") + "; last: " + reason,
					};
					bans[key] = created;
					t.BanCount++;
					t.LastBanUtc = now;
					t.Failures.Clear();
					SaveLocked();
				}
			}
			if (created != null)
			{
				try { Banned?.Invoke(created); } catch (Exception ex) { Logger.Debug(ex); }
			}
			return created;
		}

		/// <summary>Clears the failure count after a successful login (repeat-offense history is kept).</summary>
		public void RecordSuccess(IPAddress ip)
		{
			string key = KeyFor(ip);
			lock (sync)
			{
				if (trackers.TryGetValue(key, out Tracker t))
				{
					t.Failures.Clear();
					if (t.BanCount == 0)
						trackers.Remove(key);
				}
			}
		}

		/// <summary>Blocks an address (or IPv6 /64) by hand.</summary>
		public Ban BanManually(IPAddress ip, int minutes, string reason)
		{
			string key = KeyFor(ip);
			DateTime now = DateTime.UtcNow;
			Ban b = new Ban()
			{
				Key = key,
				StartUtc = now,
				UntilUtc = now.AddMinutes(Math.Clamp(minutes, 1, 525600 * 10)),
				Reason = string.IsNullOrWhiteSpace(reason) ? "Blocked by the administrator" : "Blocked by the administrator: " + FtpLog.Clean(reason.Trim(), 200),
				Manual = true,
			};
			lock (sync)
			{
				bans[key] = b;
				SaveLocked();
			}
			return b;
		}

		/// <summary>Removes a block and its failure history.  Returns false if there was none.</summary>
		public bool Unban(string key)
		{
			lock (sync)
			{
				trackers.Remove(key ?? "");
				if (key == null || !bans.Remove(key))
					return false;
				SaveLocked();
				return true;
			}
		}

		/// <summary>Active blocks, newest first.</summary>
		public List<Ban> GetBans()
		{
			DateTime now = DateTime.UtcNow;
			lock (sync)
			{
				return bans.Values.Where(b => b.UntilUtc > now).OrderByDescending(b => b.StartUtc).Select(b => new Ban()
				{
					Key = b.Key, StartUtc = b.StartUtc, UntilUtc = b.UntilUtc, Failures = b.Failures, LastUser = b.LastUser, Reason = b.Reason, Manual = b.Manual, Refused = b.Refused
				}).ToList();
			}
		}

		/// <summary>Addresses with recent failures that are not blocked, most recent first.</summary>
		public List<(string key, int failures, string lastUser, DateTime lastFailureUtc, int banCount)> GetRecentFailures(int max)
		{
			DateTime now = DateTime.UtcNow;
			FtpLockoutSettings s = settings();
			DateTime windowStart = now - TimeSpan.FromMinutes(s.WindowMinutes);
			lock (sync)
			{
				return trackers.Values
					.Where(t => !bans.ContainsKey(t.Key) && t.LastFailureUtc >= windowStart)
					.OrderByDescending(t => t.LastFailureUtc)
					.Take(max)
					.Select(t => (t.Key, t.Failures.Count(f => f >= windowStart), t.LastUser, t.LastFailureUtc, t.BanCount))
					.ToList();
			}
		}

		/// <summary>Forgets expired blocks and stale failure records.</summary>
		public void Prune()
		{
			lock (sync)
				PruneLocked(DateTime.UtcNow, force: false);
		}

		private void PruneLocked(DateTime now, bool force)
		{
			bool changed = false;
			foreach (string k in bans.Where(kv => kv.Value.UntilUtc <= now).Select(kv => kv.Key).ToList())
			{
				bans.Remove(k);
				changed = true;
			}
			TimeSpan keep = force ? TimeSpan.FromMinutes(Math.Max(1, settings().WindowMinutes)) : TimeSpan.FromHours(24);
			foreach (string k in trackers.Where(kv => now - kv.Value.LastFailureUtc > keep && now - kv.Value.LastBanUtc > keep).Select(kv => kv.Key).ToList())
				trackers.Remove(k);
			if (force && trackers.Count >= MaxTrackers)
			{
				// Under a flood of distinct addresses, keep the most recent half.
				foreach (string k in trackers.Values.OrderBy(t => t.LastFailureUtc).Take(trackers.Count / 2).Select(t => t.Key).ToList())
					trackers.Remove(k);
			}
			if (changed)
				SaveLocked();
		}

		private void Load()
		{
			if (stateFile == null || !File.Exists(stateFile))
				return;
			try
			{
				List<Ban> list = JsonSerializer.Deserialize<List<Ban>>(File.ReadAllBytes(stateFile));
				DateTime now = DateTime.UtcNow;
				foreach (Ban b in list ?? new List<Ban>())
					if (b != null && !string.IsNullOrEmpty(b.Key) && b.UntilUtc > now)
						bans[b.Key] = b;
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Reading " + stateFile);
			}
		}

		private void SaveLocked()
		{
			if (stateFile == null)
				return;
			try
			{
				AppPaths.WriteFileAtomic(stateFile, JsonSerializer.SerializeToUtf8Bytes(bans.Values.ToList()));
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Saving " + stateFile);
			}
		}
	}
}
