using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Timelapse.Config
{
	/// <summary>
	/// Ports below 1024 need special permission on Linux: the service runs as an unprivileged user, so the installer grants it
	/// CAP_NET_BIND_SERVICE (and nothing else) when the settings ask for such a port.
	/// </summary>
	public static class PrivilegedPorts
	{
		public const int FirstUnprivilegedPort = 1024;
		private const int CapNetBindService = 10;

		/// <summary>Describes each configured listening port below 1024, e.g. "the public HTTPS port (443)".  Disabled listeners are ignored.</summary>
		public static List<string> Find(Settings s)
		{
			List<string> found = new List<string>();
			void Check(string name, int port)
			{
				if (port >= 1 && port < FirstUnprivilegedPort)
					found.Add(name + " (" + port.ToString(CultureInfo.InvariantCulture) + ")");
			}
			Check("the public HTTP port", s.Server.HttpPort);
			Check("the public HTTPS port", s.Server.HttpsPort);
			Check("the admin console port", s.Server.AdminHttpsPort);
			if (s.Ftp.Enabled)
			{
				Check("the FTP port", s.Ftp.Port);
				if (s.Ftp.PassivePortFirst >= 1 && s.Ftp.PassivePortFirst < FirstUnprivilegedPort)
					found.Add("the FTP passive ports (" + s.Ftp.PassivePortFirst.ToString(CultureInfo.InvariantCulture) + "-" + s.Ftp.PassivePortLast.ToString(CultureInfo.InvariantCulture) + ")");
			}
			return found;
		}

		/// <summary>The lowest configured listening port, if it is below 1024; otherwise null.</summary>
		private static int? Lowest(Settings s)
		{
			int[] ports = new int[] { s.Server.HttpPort, s.Server.HttpsPort, s.Server.AdminHttpsPort, s.Ftp.Enabled ? s.Ftp.Port : -1, s.Ftp.Enabled ? s.Ftp.PassivePortFirst : -1 }
				.Where(p => p >= 1 && p < FirstUnprivilegedPort).ToArray();
			return ports.Length == 0 ? null : ports.Min();
		}

		/// <summary>
		/// True if this process can listen on every configured port below 1024.  Only Linux restricts this here: the process needs
		/// CAP_NET_BIND_SERVICE in its effective set, or the system's net.ipv4.ip_unprivileged_port_start must be low enough.
		/// </summary>
		public static bool CanBind(Settings s)
		{
			int? lowest = Lowest(s);
			if (lowest == null || !OperatingSystem.IsLinux())
				return true;
			try
			{
				foreach (string line in File.ReadLines("/proc/self/status"))
					if (line.StartsWith("CapEff:", StringComparison.Ordinal)
						&& ulong.TryParse(line.Substring(7).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong caps)
						&& (caps & (1UL << CapNetBindService)) != 0)
						return true;
				string start = File.ReadAllText("/proc/sys/net/ipv4/ip_unprivileged_port_start").Trim();
				if (int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out int first) && first <= lowest.Value)
					return true;
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				return true; // can't tell; the bind error itself will be logged
			}
			return false;
		}
	}
}
