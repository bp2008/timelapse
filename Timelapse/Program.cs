using System;
using System.IO;
using System.Runtime.InteropServices;
using BPUtil;
using BPUtil.Forms;

namespace Timelapse
{
	public static class Program
	{
		/// <summary>
		/// <para>Entry point.</para>
		/// <para>Timelapse-specific commands (see <see cref="Cli"/>) are handled first.  Everything else is BPUtil's standard service
		/// handling: on Windows, the Service Manager GUI (or the Windows Service itself); on Linux, the svc/cmd/status/start/stop/restart
		/// arguments, and service mode when started by systemd.</para>
		/// </summary>
		public static int Main(string[] args)
		{
			bool isCliCommand = args.Length > 0 && Cli.IsCommand(args[0]);
#if !LINUX
			if (isCliCommand)
				AttachToParentConsole();
#endif
			if (isCliCommand && Cli.IsHelp(args[0]))
			{
				Cli.PrintUsage(); // Touches nothing on disk.
				return 0;
			}

			try
			{
				AppPaths.Initialize();
			}
			catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
			{
				Console.Error.WriteLine("Unable to use the data directory " + AppPaths.ResolveDataDir() + ": " + ex.Message);
				Console.Error.WriteLine(OperatingSystem.IsWindows()
					? "Run as Administrator, or set " + AppPaths.DataDirEnvironmentVariable + " to a writable folder."
					: "Run with sudo (the service runs as user 'timelapse'), or set " + AppPaths.DataDirEnvironmentVariable + " to a writable folder.");
				return 1;
			}

			if (isCliCommand)
				return Cli.Run(args);

			WindowsServiceInitOptions options = new WindowsServiceInitOptions();
			options.ServiceName = Cli.ServiceName;
#if LINUX
			options.LinuxCommandLineInterface = Cli.Interactive;
#else
			options.ServiceManagerButtons = new ButtonDefinition[]
			{
				new ButtonDefinition("Admin Console", (sender, e) => WindowsAdminInfo()),
			};
#endif
			AppInit.WindowsService<TimelapseService>(options);
			return 0;
		}

#if !LINUX
		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool AttachConsole(int dwProcessId);

		/// <summary>The Windows build is a GUI executable; attach to the launching console so command output is visible.</summary>
		private static void AttachToParentConsole()
		{
			try
			{
				if (AttachConsole(-1))
				{
					Console.SetOut(new System.IO.StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
					Console.SetError(new System.IO.StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
					Console.WriteLine();
				}
			}
			catch { }
		}

		private static void WindowsAdminInfo()
		{
			string text = string.Join(Environment.NewLine, Cli.GetAdminInfoLines());
			System.Windows.Forms.MessageBox.Show(text, "Timelapse Admin Console");
		}
#endif
	}
}
