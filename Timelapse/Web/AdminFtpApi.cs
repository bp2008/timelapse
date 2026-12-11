using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using BPUtil.SimpleHttp;
using Timelapse.Config;
using Timelapse.Ftp;
using Timelapse.Security;

namespace Timelapse.Web
{
	/// <summary>Admin console endpoints for the built-in FTP server (/api/ftp/...).</summary>
	public sealed partial class AdminServer
	{
		/// <summary>FTP options for the settings editor (accounts are listed separately, without password hashes).</summary>
		private static object FtpOptionsForClient(FtpSettings f)
		{
			return new
			{
				f.Enabled,
				f.Port,
				f.BindAddresses,
				f.PassivePortFirst,
				f.PassivePortLast,
				f.PassiveAddress,
				f.LocalPassiveAddressForPrivateClients,
				f.TlsMode,
				f.MaxConnections,
				f.MaxConnectionsPerIp,
				f.IdleTimeoutSeconds,
				f.MaxFileMegabytes,
				f.StagingQuotaMegabytes,
				f.LogCommands,
				f.LogMaxMegabytes,
				f.Lockout,
			};
		}

		private static List<object> FtpUsersForClient(FtpSettings f)
		{
			return f.Users.Select(u => (object)new
			{
				u.Username,
				u.Enabled,
				u.CameraId,
				u.RequireTls,
				u.AllowedIpRanges,
				u.Notes,
				importedHash = FtpAuth.IsLegacy(u.PasswordHash),
			}).ToList();
		}

		private async Task RouteFtpAsync(HttpProcessor p, string api, bool post, CancellationToken ct)
		{
			if (Ftp == null)
			{
				WebCommon.JsonError(p, "503 Service Unavailable", "The FTP server is not running.");
				return;
			}
			if (!post)
			{
				switch (api)
				{
					case "status":
						WebCommon.Json(p, Ftp.GetStatus());
						return;
					case "logs":
						WebCommon.Json(p, new
						{
							folder = Ftp.Log.Folder,
							files = Ftp.Log.ListFiles().Select(f => new { f.name, f.size, modifiedTime = WebCommon.ToUnixMs(f.modifiedUtc) }),
						});
						return;
					case "log":
						GetLog(p);
						return;
					case "log-download":
						DownloadLog(p);
						return;
				}
			}
			else
			{
				switch (api)
				{
					case "user-save":
						await SaveFtpUserAsync(p, ct).ConfigureAwait(false);
						return;
					case "user-delete":
						await DeleteFtpUserAsync(p, ct).ConfigureAwait(false);
						return;
					case "unban":
						await UnbanAsync(p, ct).ConfigureAwait(false);
						return;
					case "ban":
						await BanAsync(p, ct).ConfigureAwait(false);
						return;
					case "disconnect":
						await DisconnectAsync(p, ct).ConfigureAwait(false);
						return;
				}
			}
			WebCommon.JsonError(p, "404 Not Found", "Not found.");
		}

		#region Accounts
		private sealed class FtpUserSaveRequest
		{
			/// <summary>The account being edited, or null/empty to create one.</summary>
			public string OriginalUsername { get; set; }
			public FtpUserSettings User { get; set; }
			/// <summary>A new password, or null to keep the current one.</summary>
			public string NewPassword { get; set; }
			/// <summary>Generate a random password (returned once in the response).</summary>
			public bool GeneratePassword { get; set; }
		}

		private async Task SaveFtpUserAsync(HttpProcessor p, CancellationToken ct)
		{
			FtpUserSaveRequest req = await TryReadJsonAsync<FtpUserSaveRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			if (req.User == null)
			{
				WebCommon.JsonError(p, "400 Bad Request", "Missing user.");
				return;
			}
			string generated = null;
			string newHash = null;
			if (req.GeneratePassword)
			{
				generated = PasswordHasher.GenerateRandomPassword();
				newHash = PasswordHasher.Hash(generated);
			}
			else if (!string.IsNullOrEmpty(req.NewPassword))
			{
				if (req.NewPassword.Length < 8 || req.NewPassword.Length > 256)
				{
					WebCommon.Json(p, new { error = "The account was not saved.", errors = new[] { "FTP passwords must be 8 to 256 characters long." } }, "400 Bad Request");
					return;
				}
				newHash = PasswordHasher.Hash(req.NewPassword);
			}
			bool creating = string.IsNullOrEmpty(req.OriginalUsername);
			if (creating && newHash == null)
			{
				WebCommon.Json(p, new { error = "The account was not saved.", errors = new[] { "A new account needs a password." } }, "400 Bad Request");
				return;
			}
			SettingsStore.SyncAdminFromDisk();
			long previous = SettingsStore.Current.Revision;
			List<string> errors = SettingsStore.Update(s =>
			{
				FtpUserSettings u = req.User;
				if (creating)
				{
					if (s.Ftp.Users.Any(x => x.Username.Equals((u.Username ?? "").Trim(), StringComparison.OrdinalIgnoreCase)))
						return "An FTP account named \"" + u.Username + "\" already exists.";
					u.PasswordHash = newHash;
					s.Ftp.Users.Add(u);
				}
				else
				{
					int i = s.Ftp.Users.FindIndex(x => x.Username.Equals(req.OriginalUsername, StringComparison.OrdinalIgnoreCase));
					if (i < 0)
						return "The FTP account \"" + req.OriginalUsername + "\" no longer exists.  Reload the page.";
					u.PasswordHash = newHash ?? s.Ftp.Users[i].PasswordHash;
					s.Ftp.Users[i] = u;
				}
				s.Ftp.Users = s.Ftp.Users.OrderBy(x => x.Username, StringComparer.OrdinalIgnoreCase).ToList();
				return null;
			});
			if (errors != null)
			{
				WebCommon.Json(p, new { error = "The account was not saved.", errors }, "400 Bad Request");
				return;
			}
			if (!creating)
				FtpAuth.Forget(req.OriginalUsername);
			string action = creating ? "created" : "updated" + (newHash != null ? " (new password)" : "");
			Logger.Info("Admin console: FTP account " + req.User.Username + " " + action + " from " + p.TrueRemoteIPAddress);
			Ftp.Log.Write(0, p.TrueRemoteIPAddress, req.User.Username, "Account " + action + " in the admin console.");
			RuntimeConfig rc = SettingsStore.Current;
			WebCommon.Json(p, new { ok = true, previousRevision = previous, revision = rc.Revision, generatedPassword = generated, ftpUsers = FtpUsersForClient(rc.Settings.Ftp) });
		}

		private sealed class UsernameRequest
		{
			public string Username { get; set; }
		}

		private async Task DeleteFtpUserAsync(HttpProcessor p, CancellationToken ct)
		{
			UsernameRequest req = await TryReadJsonAsync<UsernameRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			SettingsStore.SyncAdminFromDisk();
			long previous = SettingsStore.Current.Revision;
			List<string> errors = SettingsStore.Update(s =>
			{
				int removed = s.Ftp.Users.RemoveAll(x => x.Username.Equals(req.Username ?? "", StringComparison.OrdinalIgnoreCase));
				return removed == 0 ? "The FTP account \"" + req.Username + "\" does not exist." : null;
			});
			if (errors != null)
			{
				WebCommon.Json(p, new { error = errors[0], errors }, "400 Bad Request");
				return;
			}
			FtpAuth.Forget(req.Username);
			Logger.Info("Admin console: FTP account " + req.Username + " deleted from " + p.TrueRemoteIPAddress);
			Ftp.Log.Write(0, p.TrueRemoteIPAddress, req.Username, "Account deleted in the admin console.");
			RuntimeConfig rc = SettingsStore.Current;
			WebCommon.Json(p, new { ok = true, previousRevision = previous, revision = rc.Revision, ftpUsers = FtpUsersForClient(rc.Settings.Ftp) });
		}
		#endregion

		#region Lockout and sessions
		private sealed class BanRequest
		{
			public string Address { get; set; }
			public int Minutes { get; set; }
			public string Reason { get; set; }
		}

		private async Task BanAsync(HttpProcessor p, CancellationToken ct)
		{
			BanRequest req = await TryReadJsonAsync<BanRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			if (!IPAddress.TryParse((req.Address ?? "").Trim(), out IPAddress ip))
			{
				WebCommon.JsonError(p, "400 Bad Request", "Enter a single IPv4 or IPv6 address.  (IPv6 addresses are blocked by /64.)");
				return;
			}
			if (req.Minutes < 1 || req.Minutes > 5_256_000)
			{
				WebCommon.JsonError(p, "400 Bad Request", "The duration must be between 1 minute and 10 years.");
				return;
			}
			string reason = "Blocked in the admin console" + (string.IsNullOrWhiteSpace(req.Reason) ? "" : ": " + FtpLog.Clean(req.Reason.Trim(), 200));
			FtpLockout.Ban b = Ftp.Lockout.BanManually(ip, req.Minutes, reason);
			Logger.Info("Admin console: FTP address " + b.Key + " blocked for " + req.Minutes + " minutes from " + p.TrueRemoteIPAddress);
			WebCommon.Json(p, new { ok = true, key = b.Key });
		}

		private sealed class UnbanRequest
		{
			public string Key { get; set; }
		}

		private async Task UnbanAsync(HttpProcessor p, CancellationToken ct)
		{
			UnbanRequest req = await TryReadJsonAsync<UnbanRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			if (!Ftp.Lockout.Unban(req.Key ?? ""))
			{
				WebCommon.JsonError(p, "404 Not Found", "That address is not blocked.");
				return;
			}
			Ftp.Log.Write(0, null, null, "Unblocked " + FtpLog.Clean(req.Key, 64) + " in the admin console.");
			Logger.Info("Admin console: FTP address " + req.Key + " unblocked from " + p.TrueRemoteIPAddress);
			WebCommon.Json(p, new { ok = true });
		}

		private sealed class DisconnectRequest
		{
			public long Id { get; set; }
		}

		private async Task DisconnectAsync(HttpProcessor p, CancellationToken ct)
		{
			DisconnectRequest req = await TryReadJsonAsync<DisconnectRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			if (!Ftp.Disconnect(req.Id))
			{
				WebCommon.JsonError(p, "404 Not Found", "That session has already ended.");
				return;
			}
			WebCommon.Json(p, new { ok = true });
		}
		#endregion

		#region Logs
		private void GetLog(HttpProcessor p)
		{
			string name = p.Request.GetParam("file");
			string filter = p.Request.GetParam("filter") ?? "";
			int max = Math.Clamp(p.Request.GetIntParam("lines", 500), 1, 5000);
			if (filter.Length > 200)
				filter = filter.Substring(0, 200);
			if (Ftp.Log.GetPath(name) == null)
			{
				WebCommon.JsonError(p, "404 Not Found", "No such log file.");
				return;
			}
			(List<string> lines, long matched) = Ftp.Log.Read(name, filter, max);
			WebCommon.Json(p, new { file = name, lines, matched, truncated = matched > lines.Count });
		}

		private void DownloadLog(HttpProcessor p)
		{
			string name = p.Request.GetParam("file");
			string path = Ftp.Log.GetPath(name);
			if (path == null || !File.Exists(path))
			{
				WebCommon.Text(p, "404 Not Found", "No such log file.");
				return;
			}
			byte[] data;
			using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				// Log files are capped by the retention limit; read what is there now.
				MemoryStream ms = new MemoryStream();
				fs.CopyTo(ms);
				data = ms.ToArray();
			}
			p.Response.FullResponseBytes(data, "text/plain; charset=utf-8");
			p.Response.Headers["Content-Disposition"] = "attachment; filename=\"" + name + "\"";
			p.Response.Headers["X-Content-Type-Options"] = "nosniff";
		}
		#endregion
	}
}
