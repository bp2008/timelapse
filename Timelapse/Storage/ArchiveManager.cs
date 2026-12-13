using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using Timelapse.Config;

namespace Timelapse.Storage
{
	/// <summary>
	/// Owns the <see cref="BundleStore"/> and one <see cref="CameraArchive"/> per configured camera.
	/// </summary>
	public sealed class ArchiveManager
	{
		/// <summary>The shared bundle store.</summary>
		public readonly BundleStore Store;
		private readonly ConcurrentDictionary<string, CameraArchive> archives = new ConcurrentDictionary<string, CameraArchive>(StringComparer.OrdinalIgnoreCase);
		/// <summary>Availability of each archive folder, shared by its cameras (so an outage is logged once).</summary>
		private readonly ConcurrentDictionary<string, ArchiveAvailability> availability = new ConcurrentDictionary<string, ArchiveAvailability>(BundleStore.PathComparer);
		private readonly CancellationTokenSource cts = new CancellationTokenSource();
		private static readonly TimeSpan RescanInterval = TimeSpan.FromMinutes(10);

		public ArchiveManager(RuntimeConfig rc)
		{
			Store = new BundleStore((long)rc.Settings.Storage.ImageCacheMegabytes * 1024 * 1024);
			Sync(rc);
		}

		/// <summary>Gets the archive for a camera (creating it if the camera was added since the last sync).</summary>
		public CameraArchive Get(CameraRuntime cam)
		{
			return archives.GetOrAdd(cam.Id, id =>
			{
				CameraArchive a = new CameraArchive(id, cam.ArchiveDir, Store, DayCacheFile(id), AvailabilityOf(Path.GetDirectoryName(cam.ArchiveDir.TrimEnd(Path.DirectorySeparatorChar))));
				_ = RunSafeAsync(a, a.InitializeAsync);
				return a;
			});
		}

		/// <summary>The availability of an archive folder.</summary>
		public ArchiveAvailability AvailabilityOf(string archiveRoot)
		{
			string root = archiveRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			return availability.GetOrAdd(root, r => new ArchiveAvailability(r) { MayCreateRoot = IsInsideDataDir(r) });
		}

		/// <summary>True if a folder is the data folder or inside it (or no data folder is set, as in unit tests).</summary>
		private static bool IsInsideDataDir(string dir)
		{
			if (AppPaths.DataDir == null)
				return true;
			string data = Path.GetFullPath(AppPaths.DataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
			string d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
			return d.StartsWith(data, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
		}

		/// <summary>Path of a camera's day-list cache file, or null when no data folder is set (unit tests).</summary>
		private static string DayCacheFile(string cameraId)
		{
			return AppPaths.DataDir == null ? null : AppPaths.DayCacheDir + cameraId + ".txt";
		}

		/// <summary>Creates archives for new cameras, forgets removed ones, and replaces any whose folder changed.</summary>
		public void Sync(RuntimeConfig rc)
		{
			Dictionary<string, CameraRuntime> cams = rc.Cameras.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
			foreach (KeyValuePair<string, CameraArchive> kv in archives.ToList())
				if (!cams.TryGetValue(kv.Key, out CameraRuntime c) || c.ArchiveDir != kv.Value.Dir)
					archives.TryRemove(kv);
			foreach (CameraRuntime c in rc.Cameras)
				Get(c);
		}

		/// <summary>
		/// Clears all caches: image data and bundle indexes in memory, and the saved day lists.  Each camera's folder is then
		/// walked again in the background (the current day lists stay in use until each rescan finishes).  Use after files in
		/// the image archive were changed outside Timelapse.
		/// </summary>
		public void ClearCaches()
		{
			Store.ClearCaches();
			foreach (CameraArchive a in archives.Values.ToList())
				_ = RunSafeAsync(a, a.RebuildAsync);
			// Cache files of cameras that no longer exist.
			try
			{
				if (AppPaths.DataDir != null && Directory.Exists(AppPaths.DayCacheDir))
					foreach (string f in Directory.GetFiles(AppPaths.DayCacheDir, "*.txt"))
						if (!archives.ContainsKey(Path.GetFileNameWithoutExtension(f)))
							File.Delete(f);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Deleting day caches of removed cameras");
			}
		}

		/// <summary>Starts the periodic rescan loop.</summary>
		public void Start()
		{
			_ = Task.Run(async () =>
			{
				while (!cts.IsCancellationRequested)
				{
					try
					{
						await Task.Delay(RescanInterval, cts.Token).ConfigureAwait(false);
					}
					catch (OperationCanceledException)
					{
						return;
					}
					foreach (CameraArchive a in archives.Values.ToList())
					{
						if (cts.IsCancellationRequested)
							return;
						await RunSafeAsync(a, ct => a.ScanAsync(false, ct)).ConfigureAwait(false);
					}
				}
			});
		}

		/// <summary>Stops background work.</summary>
		public void Stop()
		{
			cts.Cancel();
			Store.Stop();
		}

		private async Task RunSafeAsync(CameraArchive a, Func<CancellationToken, Task> scan)
		{
			try
			{
				await scan(cts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) { }
			catch (Exception ex)
			{
				Logger.Debug(ex, "Scanning archive folder of camera " + a.CameraId);
			}
		}
	}
}
