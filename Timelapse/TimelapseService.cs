using System;
using System.Collections.Generic;
using System.Linq;
using BPUtil;
using Timelapse.Config;
using Timelapse.Ingest;
using Timelapse.Storage;
using Timelapse.Web;

namespace Timelapse
{
	/// <summary>
	/// The Timelapse service: loads settings, then runs the archive, the ingestor, the public web server and the admin console.
	/// On Windows this is a Windows Service; on Linux, BPUtil's <see cref="AppInit"/> calls OnStart/OnStop (under systemd or interactively).
	/// </summary>
	public partial class TimelapseService
#if !LINUX
		: System.ServiceProcess.ServiceBase
#endif
	{
		public const string Name = "Timelapse";
		private ArchiveManager archives;
		private Ingestor ingestor;
		private PublicServer publicServer;
		private AdminServer adminServer;
		private Ftp.FtpServer ftpServer;

		public TimelapseService()
		{
#if !LINUX
			ServiceName = Name;
			CanStop = true;
			CanShutdown = true;
#endif
		}

#if LINUX
		protected void OnStart(string[] args)
#else
		protected override void OnStart(string[] args)
#endif
		{
			StartServices();
		}

#if LINUX
		protected void OnStop()
#else
		protected override void OnStop()
#endif
		{
			StopServices();
		}

#if !LINUX
		protected override void OnShutdown()
		{
			StopServices();
		}
#endif

		/// <summary>Starts everything.  Throws if the settings file is invalid.</summary>
		public void StartServices()
		{
			Logger.Info("Timelapse " + Globals.AssemblyVersion + " starting.  Data directory: " + AppPaths.DataDir);
			RuntimeConfig rc = SettingsStore.Load();
			if (!Certificates.IsConfigured)
				Certificates.EnsureSelfSigned();

			archives = new ArchiveManager(rc);
			archives.Start();
			ingestor = new Ingestor(archives);
			ingestor.Start();

			CameraQueries queries = new CameraQueries(archives);
			BPUtil.SimpleHttp.ICertificateSelector certs = Certificates.CreateSelector();

			publicServer = new PublicServer(certs, queries, new StaticAssets("www/"));
			publicServer.SocketBound += (sender, msg) => Logger.Info("Public site: " + msg);
			publicServer.ApplyBindings(rc.Settings.Server);

			adminServer = new AdminServer(certs, queries, archives, ingestor, new StaticAssets("admin/"));
			adminServer.SocketBound += (sender, msg) => Logger.Info("Admin console: " + msg);
			adminServer.ApplyBindings(rc.Settings.Server);

			ftpServer = new Ftp.FtpServer(ingestor, certs);
			ftpServer.Start();
			adminServer.Ftp = ftpServer;

			SettingsStore.Changed += OnSettingsChanged;

			foreach (string line in DescribeEndpoints(rc))
				Logger.Info(line);
			WarnIfLowPortsUnavailable(rc);
		}

		private string lastLowPortWarning;

		/// <summary>Explains the fix when a port below 1024 is configured but this process may not listen on it (Linux).</summary>
		private void WarnIfLowPortsUnavailable(RuntimeConfig rc)
		{
			List<string> low = PrivilegedPorts.Find(rc.Settings);
			string warning = low.Count == 0 || PrivilegedPorts.CanBind(rc.Settings) ? null
				: "Timelapse is not allowed to listen on ports below 1024, so " + string.Join(", ", low) + " will not work.  "
				+ "Run \"sudo /opt/timelapse/Timelapse install\" (or the install script) again: it gives the service permission when the settings use such ports.";
			if (warning != null && warning != lastLowPortWarning)
				Logger.Info(warning);
			lastLowPortWarning = warning;
		}

		private void OnSettingsChanged(RuntimeConfig rc)
		{
			WarnIfLowPortsUnavailable(rc);
			archives?.Sync(rc);
			ingestor?.Wake();
			ftpServer?.ApplySettings(rc);
		}

		/// <summary>Stops everything.</summary>
		public void StopServices()
		{
			SettingsStore.Changed -= OnSettingsChanged;
			try { publicServer?.Stop(); } catch (Exception ex) { Logger.Debug(ex); }
			try { adminServer?.Stop(); } catch (Exception ex) { Logger.Debug(ex); }
			try { ftpServer?.Stop(); } catch (Exception ex) { Logger.Debug(ex); }
			try { ingestor?.Stop(); } catch (Exception ex) { Logger.Debug(ex); }
			try { archives?.Stop(); } catch (Exception ex) { Logger.Debug(ex); }
			Logger.Info("Timelapse stopped.");
		}

		/// <summary>Human-readable lines describing where the service listens.</summary>
		public static List<string> DescribeEndpoints(RuntimeConfig rc)
		{
			ServerSettings s = rc.Settings.Server;
			List<string> lines = new List<string>();
			string publicHost = GuessHost(s.PublicBindAddresses);
			string adminHost = GuessHost(s.AdminBindAddresses);
			if (s.HttpPort > 0)
				lines.Add("Public site (HTTP):  http://" + publicHost + ":" + s.HttpPort + "/");
			if (s.HttpsPort > 0)
				lines.Add("Public site (HTTPS): https://" + publicHost + ":" + s.HttpsPort + "/");
			if (s.AdminHttpsPort > 0)
				lines.Add("Admin console:       https://" + adminHost + ":" + s.AdminHttpsPort + "/  (TLS only, plain HTTP is redirected; allowed from " + string.Join(", ", s.AdminAllowedIpRanges) + ")");
			Config.FtpSettings f = rc.Settings.Ftp;
			lines.Add(f.Enabled
				? "FTP uploads:         port " + f.Port + ", passive ports " + f.PassivePortFirst + "-" + f.PassivePortLast + ", TLS " + f.TlsMode
				: "FTP uploads:         built-in FTP server disabled (enable it in the admin console)");
			return lines;
		}

		/// <summary>
		/// An address other machines can probably use to reach this server: the first specific bind address, else the first
		/// IPv4 address of an active network interface with a gateway, else "localhost".  For display only.
		/// </summary>
		private static string GuessHost(List<string> bindAddresses)
		{
			try
			{
				foreach (string b in bindAddresses)
				{
					if (System.Net.IPAddress.TryParse(b, out System.Net.IPAddress a) && !a.Equals(System.Net.IPAddress.Any) && !a.Equals(System.Net.IPAddress.IPv6Any))
						return a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + a + "]" : a.ToString();
				}
				string fallback = null;
				foreach (System.Net.NetworkInformation.NetworkInterface ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
				{
					if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up || ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
						continue;
					System.Net.NetworkInformation.IPInterfaceProperties props = ni.GetIPProperties();
					bool hasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(System.Net.IPAddress.Any));
					foreach (System.Net.NetworkInformation.UnicastIPAddressInformation u in props.UnicastAddresses)
					{
						if (u.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || System.Net.IPAddress.IsLoopback(u.Address))
							continue;
						if (hasGateway)
							return u.Address.ToString();
						fallback ??= u.Address.ToString();
					}
				}
				return fallback ?? "localhost";
			}
			catch
			{
				return "localhost";
			}
		}
	}
}
