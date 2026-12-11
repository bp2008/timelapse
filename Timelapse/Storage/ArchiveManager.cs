using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
				CameraArchive a = new CameraArchive(id, cam.ArchiveDir, Store);
				_ = ScanSafeAsync(a);
				return a;
			});
		}

		/// <summary>Creates archives for new cameras and forgets removed ones.</summary>
		public void Sync(RuntimeConfig rc)
		{
			HashSet<string> ids = new HashSet<string>(rc.Cameras.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
			foreach (string id in archives.Keys.ToList())
				if (!ids.Contains(id))
					archives.TryRemove(id, out _);
			foreach (CameraRuntime c in rc.Cameras)
				Get(c);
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
						await ScanSafeAsync(a).ConfigureAwait(false);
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

		private async Task ScanSafeAsync(CameraArchive a)
		{
			try
			{
				await a.ScanAsync(cts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) { }
			catch (Exception ex)
			{
				Logger.Debug(ex, "Scanning archive folder of camera " + a.CameraId);
			}
		}
	}
}
