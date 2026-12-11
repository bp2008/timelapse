using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BPUtil;
using Timelapse.Config;
using Timelapse.Security;

namespace Timelapse
{
	/// <summary>
	/// Command-line commands specific to Timelapse.
	/// </summary>
	public static class Cli
	{
#if LINUX
		public const string ServiceName = "timelapse";
#else
		public const string ServiceName = "Timelapse";
#endif

		private static readonly HashSet<string> commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"help", "--help", "-h", "/?", "run", "admin", "resetpassword", "importlegacy",
#if LINUX
			"install", "uninstall",
#endif
		};

		public static bool IsCommand(string arg) => commands.Contains(arg);

		/// <summary>True for the help commands, which must work without (and must not create) the data directory.</summary>
		public static bool IsHelp(string arg) => arg is "help" or "--help" or "-h" or "/?" || string.Equals(arg, "HELP", StringComparison.OrdinalIgnoreCase);

		public static int Run(string[] args)
		{
			try
			{
				switch (args[0].ToLowerInvariant())
				{
					case "run":
						return RunInForeground();
					case "admin":
						foreach (string line in GetAdminInfoLines())
							Console.WriteLine(line);
						return 0;
					case "resetpassword":
						return ResetPassword(args.Length > 1 ? args[1] : null);
					case "importlegacy":
						return ImportLegacy(args.Skip(1).ToArray());
#if LINUX
					case "install":
						return LinuxInstaller.Install();
					case "uninstall":
						return LinuxInstaller.Uninstall();
#endif
					default:
						PrintUsage();
						return 0;
				}
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine("Error: " + ex.Message);
				Logger.Debug(ex);
				return 1;
			}
		}

		public static void PrintUsage()
		{
			Console.WriteLine("Timelapse " + Globals.AssemblyVersion);
			Console.WriteLine();
			Console.WriteLine("Usage: Timelapse <command>");
			Console.WriteLine();
			Console.WriteLine("  run                         Run the service in the foreground (Ctrl+C to stop).");
			Console.WriteLine("  admin                       Show the admin console URL and initial credentials.");
			Console.WriteLine("  resetpassword [username]    Set a new random admin password (takes effect immediately).");
			Console.WriteLine("  importlegacy <Config.cfg> [--replace]");
			Console.WriteLine("                              Import cameras and site settings from the old TimelapseService.");
			Console.WriteLine("                              Existing cameras are kept unless --replace is given.");
#if LINUX
			Console.WriteLine("  install                     Install (or update) the hardened systemd service.  Requires root.");
			Console.WriteLine("  uninstall                   Remove the systemd service (data is kept).  Requires root.");
			Console.WriteLine("  svc | cmd | status | start | stop | restart");
			Console.WriteLine("                              Standard service commands.");
#endif
			Console.WriteLine();
			Console.WriteLine("Data directory: " + AppPaths.ResolveDataDir() + "  (override with " + AppPaths.DataDirEnvironmentVariable + ")");
		}

		/// <summary>Interactive command line (Linux "cmd" argument).</summary>
		public static void Interactive()
		{
			Console.WriteLine("Timelapse " + Globals.AssemblyVersion + " command line.  Data directory: " + AppPaths.DataDir);
			while (true)
			{
				Console.WriteLine();
				Console.WriteLine("Commands: admin, resetpassword, install, uninstall, status, start, stop, restart, exit");
				Console.Write("> ");
				string input = Console.ReadLine();
				if (input == null || input == "exit")
					return;
				input = input.Trim();
				switch (input)
				{
					case "admin":
					case "resetpassword":
					case "install":
					case "uninstall":
						Run(new string[] { input });
						break;
					case "status": AppInit.StatusLinuxSystemdService(ServiceName); break;
					case "start": AppInit.StartLinuxSystemdService(ServiceName); break;
					case "stop": AppInit.StopLinuxSystemdService(ServiceName); break;
					case "restart": AppInit.RestartLinuxSystemdService(ServiceName); break;
					default: Console.WriteLine("Unrecognized command."); break;
				}
			}
		}

		private static int RunInForeground()
		{
			Directory.CreateDirectory(AppPaths.DataDir + "Logs/");
			Globals.SetLoggerMonthly(AppPaths.DataDir + "Logs/");
			Logger.CatchAll();
			TimelapseService svc = new TimelapseService();
			svc.StartServices();
			Console.WriteLine("Timelapse is running.  Data directory: " + AppPaths.DataDir);
			foreach (string line in TimelapseService.DescribeEndpoints(SettingsStore.Current))
				Console.WriteLine(line);
			if (File.Exists(AppPaths.InitialAdminPasswordFile))
				Console.WriteLine("Initial admin credentials are in " + AppPaths.InitialAdminPasswordFile);
			Console.WriteLine("Press Ctrl+C to stop.");
			ManualResetEventSlim exit = new ManualResetEventSlim(false);
			Console.CancelKeyPress += (sender, e) =>
			{
				e.Cancel = true;
				exit.Set();
			};
			AppDomain.CurrentDomain.ProcessExit += (sender, e) => exit.Set();
			exit.Wait();
			svc.StopServices();
			return 0;
		}

		/// <summary>Lines describing how to reach the admin console.</summary>
		public static List<string> GetAdminInfoLines()
		{
			List<string> lines = new List<string>();
			try
			{
				RuntimeConfig rc = SettingsStore.Load();
				lines.AddRange(TimelapseService.DescribeEndpoints(rc));
				lines.Add("Admin username: " + rc.Settings.Admin.Username);
			}
			catch (Exception ex)
			{
				lines.Add("The settings file could not be loaded: " + ex.Message);
			}
			if (File.Exists(AppPaths.InitialAdminPasswordFile))
			{
				lines.Add("");
				lines.Add("The initial admin password is in " + AppPaths.InitialAdminPasswordFile + ":");
				try
				{
					lines.AddRange(File.ReadAllLines(AppPaths.InitialAdminPasswordFile).Where(l => l.StartsWith("Pass: ", StringComparison.Ordinal)));
				}
				catch (Exception ex)
				{
					lines.Add("(could not read it: " + ex.Message + ")");
				}
			}
			else
				lines.Add("The initial password has been changed.  Use \"resetpassword\" if it is lost.");
			lines.Add("");
			lines.Add("The admin console uses the same TLS certificate as the public HTTPS port (self-signed unless one is configured in settings.json), so expect a certificate warning in the browser.");
			return lines;
		}

		private static int ResetPassword(string username)
		{
			if (username != null && (username.Length == 0 || username.Length > 64))
			{
				Console.Error.WriteLine("Invalid username.");
				return 1;
			}
			string pass = PasswordHasher.GenerateRandomPassword();
			SettingsStore.SetAdminPasswordInFile(username, pass);
			SettingsStore.DeleteInitialPasswordFile();
			AfterRootWrite();
			Console.WriteLine("The admin password was reset.  A running service picks up the change at the next login attempt.");
			Console.WriteLine("Pass: " + pass);
			return 0;
		}

		private static int ImportLegacy(string[] args)
		{
			string path = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
			bool replace = args.Any(a => a.Equals("--replace", StringComparison.OrdinalIgnoreCase));
			if (path == null)
			{
				Console.Error.WriteLine("Usage: Timelapse importlegacy <path to old Config.cfg> [--replace]");
				return 1;
			}
			FileInfo fi = new FileInfo(path);
			if (!fi.Exists)
			{
				Console.Error.WriteLine("File not found: " + path);
				return 1;
			}
			if (fi.Length > LegacyImporter.MaxBytes)
			{
				Console.Error.WriteLine("File is too large.");
				return 1;
			}
			LegacyImporter.Result r = LegacyImporter.Convert(File.ReadAllText(fi.FullName, Encoding.UTF8));
			SettingsStore.Load();
			List<string> added = new List<string>();
			List<string> errors = SettingsStore.UpdateFileOffline(s =>
			{
				if (!string.IsNullOrWhiteSpace(r.Title) && (replace || s.Site.Title == new SiteSettings().Title))
					s.Site.Title = r.Title.Trim();
				if (!string.IsNullOrWhiteSpace(r.Heading) && (replace || string.IsNullOrWhiteSpace(s.Site.Heading)))
					s.Site.Heading = r.Heading.Trim();
				foreach (string tp in r.TrustedProxies)
					if (!s.Site.TrustedProxies.Contains(tp))
						s.Site.TrustedProxies.Add(tp);
				if (replace)
					s.Cameras.Clear();
				foreach (CameraSettings c in r.Cameras)
				{
					if (s.Cameras.Any(x => x.Id == c.Id))
						continue;
					s.Cameras.Add(c);
					added.Add(c.Id);
				}
				if (string.IsNullOrWhiteSpace(s.Storage.ImageArchivePath) && !string.IsNullOrWhiteSpace(r.ImageArchivePath) && Path.IsPathRooted(r.ImageArchivePath))
					s.Storage.ImageArchivePath = r.ImageArchivePath.Trim();
			});
			foreach (string w in r.Warnings)
				Console.WriteLine("Note: " + w);
			if (errors != null)
			{
				Console.Error.WriteLine("The imported settings are not valid, so nothing was saved:");
				foreach (string e in errors)
					Console.Error.WriteLine("  * " + e);
				return 1;
			}
			AfterRootWrite();
			Console.WriteLine("Imported " + added.Count + " camera(s): " + string.Join(", ", added));
			Console.WriteLine("Image archive: " + SettingsStore.Current.ArchiveRoot);
			Console.WriteLine("Image dump root (camera upload folders are relative to this): " + SettingsStore.Current.DumpRoot);
			Console.WriteLine("Restart the service to apply the imported settings.");
			return 0;
		}

		/// <summary>When a command is run as root on Linux, hands the data directory back to the service account.</summary>
		private static void AfterRootWrite()
		{
#if LINUX
			LinuxInstaller.FixDataDirOwnership();
#endif
		}
	}
}
