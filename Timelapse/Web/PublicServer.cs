using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using BPUtil.SimpleHttp;
using Timelapse.Config;
using Timelapse.Security;
using Timelapse.Storage;

namespace Timelapse.Web
{
	/// <summary>
	/// <para>The public web site: camera overview, camera viewer, a small read-only JSON API and the images themselves.</para>
	/// <para>Security notes:</para>
	/// <list type="bullet">
	/// <item>Only GET and HEAD are accepted; no request body is ever read.</item>
	/// <item>Paths are restricted to unreserved URL characters before routing, and filesystem paths are only ever built from
	/// validated camera IDs (from the settings) and parsed dates, never from request strings.</item>
	/// <item>Cameras that are hidden, unknown, or not allowed for the client's IP address all produce the same 404.</item>
	/// <item>Responses whose content depends on the client's IP address are marked <c>private</c> so shared caches (e.g. Cloudflare) never store them.</item>
	/// </list>
	/// </summary>
	public sealed class PublicServer : HttpServerAsync
	{
		private readonly CameraQueries queries;
		private readonly StaticAssets assets;
		private readonly string shellTemplate;

		private const string ImmutablePublic = "public, max-age=31536000, immutable";
		private const string ImmutablePrivate = "private, max-age=31536000, immutable";

		public PublicServer(ICertificateSelector certificateSelector, CameraQueries queries, StaticAssets assets) : base(certificateSelector)
		{
			this.queries = queries;
			this.assets = assets;
			ReadFormBodies = false;
			shellTemplate = assets.GetText("index.html") ?? "<!DOCTYPE html><title>%TITLE%</title><p>The web client is missing from this build.</p>";
		}

		/// <summary>Applies port/address settings.</summary>
		public void ApplyBindings(ServerSettings s)
		{
			List<Binding> bindings = new List<Binding>();
			AddBindings(bindings, s.PublicBindAddresses, s.HttpPort, AllowedConnectionTypes.http);
			AddBindings(bindings, s.PublicBindAddresses, s.HttpsPort, AllowedConnectionTypes.https);
			SetBindings(bindings.ToArray());
		}

		internal static void AddBindings(List<Binding> bindings, List<string> addresses, int port, AllowedConnectionTypes type)
		{
			if (port <= 0 || port > 65535)
				return;
			if (addresses == null || addresses.Count == 0)
				bindings.AddRange(Binding.AllInterfaces(type, (ushort)port));
			else
				foreach (string a in addresses)
					if (IPAddress.TryParse(a, out IPAddress ip))
						bindings.Add(new Binding(type, (ushort)port, ip));
		}

		public override bool shouldLogRequestsToFile()
		{
			return SettingsStore.Current.Settings.Server.LogRequests;
		}

		protected override void stopServer()
		{
		}

		/// <summary>Determines the client's IP address, honoring forwarding headers only from configured trusted proxies.</summary>
		public static IPAddress GetClientIp(HttpProcessor p, RuntimeConfig rc)
		{
			p.Request.Headers.TryGetValues("X-Forwarded-For", out string[] xff);
			return ClientAddress.Resolve(p.TrueRemoteIPAddress, xff, p.Request.Headers.Get("CF-Connecting-IP"), rc.TrustedProxies, rc.Settings.Site.UseCfConnectingIp);
		}

		public override async Task handleRequest(HttpProcessor p, string method, CancellationToken cancellationToken = default)
		{
			try
			{
				await RouteAsync(p, method, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Public request " + p.Request.Url?.AbsolutePath);
				if (!p.Response.ResponseHeaderWritten)
					WebCommon.Text(p, "500 Internal Server Error", "An error occurred.");
			}
			finally
			{
				WebCommon.ApplySecurityHeaders(p, false);
			}
		}

		private async Task RouteAsync(HttpProcessor p, string method, CancellationToken ct)
		{
			if (method != "GET" && method != "HEAD")
			{
				WebCommon.Text(p, "405 Method Not Allowed", "Method not allowed.");
				p.Response.Headers["Allow"] = "GET, HEAD";
				return;
			}
			RuntimeConfig rc = SettingsStore.Current;
			if (!rc.Settings.Site.PublicServiceEnabled)
			{
				WebCommon.Text(p, "503 Service Unavailable", "This service is currently unavailable.");
				p.Response.Headers["Cache-Control"] = "no-store";
				return;
			}
			string[] seg = WebCommon.GetPathSegments(p);
			if (seg == null)
			{
				NotFound(p);
				return;
			}
			IPAddress client = GetClientIp(p, rc);

			if (seg.Length == 0)
			{
				Shell(p, rc, false);
				return;
			}
			string first = seg[0];
			switch (first)
			{
				case "assets":
					ServeAsset(p, seg);
					return;
				case "api":
					await ApiAsync(p, seg, rc, client, ct).ConfigureAwait(false);
					return;
				case "img":
					if (seg.Length == 3)
					{
						await ServeImageAsync(p, rc, client, seg[1], seg[2], ct).ConfigureAwait(false);
						return;
					}
					break;
				case "testip":
					if (seg.Length == 1)
					{
						TestIp(p, client);
						return;
					}
					break;
				case "robots.txt":
					WebCommon.Text(p, "200 OK", "User-agent: *\nDisallow: /api/\nDisallow: /img/\nDisallow: /testip\n");
					p.Response.Headers["Cache-Control"] = "public, max-age=86400";
					return;
				case "manifest.webmanifest":
					Manifest(p, rc);
					return;
				case "favicon.ico":
					WebCommon.Redirect(p, AssetUrl("favicon-32.png"), false);
					p.Response.Headers["Cache-Control"] = "public, max-age=86400";
					return;
				case "apple-touch-icon.png":
				case "apple-touch-icon-precomposed.png":
					// iOS looks for these at the root when a page (or a shared link) has no apple-touch-icon link.
					WebCommon.Redirect(p, AssetUrl("apple-touch-icon.png"), false);
					p.Response.Headers["Cache-Control"] = "public, max-age=86400";
					return;
			}

			// Legacy URLs from the previous version of Timelapse.
			if (seg.Length == 1 && (first.Equals("All.html", StringComparison.OrdinalIgnoreCase) || first.Equals("all", StringComparison.OrdinalIgnoreCase)))
			{
				WebCommon.Redirect(p, "/", true);
				return;
			}
			if (seg.Length == 1 && first.Equals("Camera.html", StringComparison.OrdinalIgnoreCase))
			{
				string cam = p.Request.GetParam("cam")?.ToLowerInvariant();
				WebCommon.Redirect(p, SettingsStore.IsValidCameraId(cam) ? "/" + cam : "/", true);
				return;
			}
			if (seg.Length == 2 && seg[1].Equals("latest.jpg", StringComparison.OrdinalIgnoreCase))
			{
				await ServeImageAsync(p, rc, client, first, "latest.jpg", ct).ConfigureAwait(false);
				return;
			}
			if (seg.Length == 5 && SettingsStore.IsValidCameraId(first.ToLowerInvariant()) && seg[4].EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
			{
				// Old image URLs: /{cam}/{yyyy}/{MM}/{dd}/{key}.jpg (the key may have had a temperature suffix, which is dropped).
				string ts = seg[4].Length >= 14 ? seg[4].Substring(0, 14) : "";
				if (BundleKey.TryParseTimestamp(ts, out _))
				{
					WebCommon.Redirect(p, "/img/" + first.ToLowerInvariant() + "/" + ts + ".jpg", true);
					return;
				}
			}

			// Camera viewer: /{cameraId}
			if (seg.Length == 1 && rc.GetPublicCamera(first, client) != null)
			{
				if (first != first.ToLowerInvariant())
				{
					WebCommon.Redirect(p, "/" + first.ToLowerInvariant(), true);
					return;
				}
				Shell(p, rc, true);
				return;
			}
			NotFound(p);
		}

		/// <summary>
		/// Shows the client's address as Timelapse sees it: after X-Forwarded-For / CF-Connecting-IP from trusted proxies, the
		/// address that IP-restricted cameras are checked against.  Useful for checking a reverse proxy setup.
		/// </summary>
		private static void TestIp(HttpProcessor p, IPAddress client)
		{
			string ip = WebCommon.Html(IpRange.Normalize(client).ToString());
			string html = "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
				+ "<meta name=\"robots\" content=\"noindex\"><title>Your IP address</title></head><body>"
				+ "<h1>Your IP address</h1><p><code>" + ip + "</code></p>"
				+ "<p>This is the address Timelapse sees for you, after forwarding headers from trusted proxies. Cameras restricted to certain addresses are checked against it.</p>"
				+ "<p><a href=\"/\">Home</a></p></body></html>";
			p.Response.FullResponseUTF8(html, "text/html; charset=utf-8");
			// Different for every visitor: never cache it anywhere.
			p.Response.Headers["Cache-Control"] = "no-store";
		}

		private static void NotFound(HttpProcessor p)
		{
			WebCommon.HtmlError(p, "404 Not Found", "The page you requested does not exist.");
		}

		private string AssetUrl(string file)
		{
			return "/assets/" + assets.Version + "/" + file;
		}

		/// <summary>Serves the single-page app shell.  The page's title is the only server-side substitution (HTML-encoded).</summary>
		private void Shell(HttpProcessor p, RuntimeConfig rc, bool cameraPage)
		{
			string html = shellTemplate
				.Replace("%TITLE%", WebCommon.Html(rc.Settings.Site.Title))
				.Replace("%ASSETS%", "/assets/" + assets.Version);
			p.Response.FullResponseUTF8(html, "text/html; charset=utf-8");
			// Camera pages exist only for clients allowed to see the camera, so they must not be shared-cached.
			p.Response.Headers["Cache-Control"] = cameraPage ? "private, no-cache" : "no-cache";
		}

		private void Manifest(HttpProcessor p, RuntimeConfig rc)
		{
			var manifest = new
			{
				name = rc.Settings.Site.Title,
				short_name = rc.Settings.Site.Title.Length > 12 ? rc.Settings.Site.Title.Substring(0, 12) : rc.Settings.Site.Title,
				id = "/",
				start_url = "/",
				scope = "/",
				display = "standalone",
				background_color = "#0b0d10",
				theme_color = "#0b0d10",
				// "any" icons have rounded corners; "maskable" ones fill the square for Android to crop to its own shape.  The
				// 1024 px versions keep the splash screen sharp on high-density phones.
				icons = new[]
				{
					new { src = AssetUrl("icon.svg"), sizes = "any", type = "image/svg+xml", purpose = "any" },
					new { src = AssetUrl("icon-192.png"), sizes = "192x192", type = "image/png", purpose = "any" },
					new { src = AssetUrl("icon-512.png"), sizes = "512x512", type = "image/png", purpose = "any" },
					new { src = AssetUrl("icon-1024.png"), sizes = "1024x1024", type = "image/png", purpose = "any" },
					new { src = AssetUrl("icon-maskable-192.png"), sizes = "192x192", type = "image/png", purpose = "maskable" },
					new { src = AssetUrl("icon-maskable-512.png"), sizes = "512x512", type = "image/png", purpose = "maskable" },
					new { src = AssetUrl("icon-maskable-1024.png"), sizes = "1024x1024", type = "image/png", purpose = "maskable" },
				},
			};
			byte[] body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest);
			p.Response.FullResponseBytes(body, "application/manifest+json; charset=utf-8");
			p.Response.Headers["Cache-Control"] = "no-cache";
		}

		private void ServeAsset(HttpProcessor p, string[] seg)
		{
			if (seg.Length != 3 || seg[2] == "index.html")
			{
				NotFound(p);
				return;
			}
			StaticAssets.Asset a = assets.Get(seg[2]);
			if (a == null)
			{
				NotFound(p);
				return;
			}
			// Assets requested with an old version folder are still served (so a page loaded before an upgrade keeps working),
			// but must not be cached under that URL.
			string cc = seg[1] == assets.Version ? ImmutablePublic : "no-cache";
			string etag = "\"" + assets.Version + "\"";
			if (WebCommon.IfNoneMatch(p, etag) && seg[1] == assets.Version)
			{
				WebCommon.NotModified(p, etag, cc);
				return;
			}
			p.Response.FullResponseBytes(a.Data, a.ContentType);
			p.Response.Headers["Cache-Control"] = cc;
			p.Response.Headers["ETag"] = etag;
		}

		#region API
		private async Task ApiAsync(HttpProcessor p, string[] seg, RuntimeConfig rc, IPAddress client, CancellationToken ct)
		{
			// /api/cameras
			if (seg.Length == 2 && seg[1] == "cameras")
			{
				await ListCamerasAsync(p, rc, client, ct).ConfigureAwait(false);
				return;
			}
			if (seg.Length >= 3 && seg[1] == "cameras")
			{
				CameraRuntime cam = rc.GetPublicCamera(seg[2], client);
				if (cam == null)
				{
					WebCommon.JsonError(p, "404 Not Found", "Not found");
					return;
				}
				string cc = cam.IsRestricted ? "private, no-cache" : "no-cache";
				if (seg.Length == 3)
				{
					await CameraInfoAsync(p, cam, rc.ExportAllowed.Contains(client), ct).ConfigureAwait(false);
					p.Response.Headers["Cache-Control"] = "private, no-cache";
					return;
				}
				CameraArchive a = await queries.GetArchiveAsync(cam, ct).ConfigureAwait(false);
				if (a == null)
				{
					WebCommon.JsonError(p, "503 Service Unavailable", "The archive is still being scanned.  Try again shortly.");
					p.Response.Headers["Retry-After"] = "5";
					return;
				}
				if (seg.Length == 4 && seg[3] == "frames")
				{
					// Only for video export, which is limited to the clients the admin chose: it lists whole ranges at once, and
					// each export then downloads every listed image.
					if (!rc.ExportAllowed.Contains(client))
					{
						WebCommon.JsonError(p, "404 Not Found", "Not found");
						return;
					}
					await ExportFramesAsync(p, a, ct).ConfigureAwait(false);
					p.Response.Headers["Cache-Control"] = "private, no-cache";
					return;
				}
				if (seg.Length == 4 && seg[3] == "days")
				{
					WebCommon.Json(p, new { months = CameraQueries.GetMonthMasks(a) });
					p.Response.Headers["Cache-Control"] = cc;
					return;
				}
				if (seg.Length == 5 && seg[3] == "day" && BundleKey.TryParseDay(seg[4], out DateOnly day))
				{
					CameraQueries.DayFrames f = await CameraQueries.GetDayFramesAsync(a, day, ct).ConfigureAwait(false);
					// warm=1 (from the start of the day) or warm=HHmmss (from that frame): the viewer is about to play this day.
					string warm = p.Request.GetParam("warm");
					if (f.Frames.Count > 0 && warm != null)
					{
						if (warm == "1")
							a.WarmDay(day);
						else if (warm.Length == 6 && warm.All(char.IsAsciiDigit))
							a.WarmDay(day, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + warm);
					}
					WebCommon.Json(p, new
					{
						day = BundleKey.FormatDay(day),
						frames = f.Frames,
						temps = f.Temps,
						prev = FormatDay(a.PreviousDay(day)),
						next = FormatDay(a.NextDay(day)),
					});
					p.Response.Headers["Cache-Control"] = cc;
					return;
				}
			}
			WebCommon.JsonError(p, "404 Not Found", "Not found");
		}

		/// <summary>
		/// /api/cameras/{id}/frames?from=yyyyMMddHHmmss&amp;to=yyyyMMddHHmmss&amp;step=all|hour|day&amp;at=HHmmss: the frames a video
		/// export shows, in pages (pass the response's "next" as the next request's "from").  "at" is the target time for hourly
		/// and daily steps (default: the time of "from").
		/// </summary>
		private static async Task ExportFramesAsync(HttpProcessor p, CameraArchive a, CancellationToken ct)
		{
			string step = p.Request.GetParam("step");
			string at = p.Request.GetParam("at");
			if (string.IsNullOrEmpty(step))
				step = FrameSelection.All;
			if (string.IsNullOrEmpty(at))
				at = null;
			if (!BundleKey.TryParseTimestamp(p.Request.GetParam("from"), out DateTime from) || !BundleKey.TryParseTimestamp(p.Request.GetParam("to"), out DateTime to)
				|| to < from || !FrameSelection.IsValidStep(step)
				|| (at != null && !(at.Length == 6 && at.All(char.IsAsciiDigit) && BundleKey.TryParseTimestamp("20000101" + at, out _))))
			{
				WebCommon.JsonError(p, "400 Bad Request", "Invalid range.");
				return;
			}
			int atSeconds = at != null ? FrameSelection.SecondsOf(at) : (int)from.TimeOfDay.TotalSeconds;
			CameraQueries.ExportFrames f = await CameraQueries.GetExportFramesAsync(a, from, to, step, atSeconds, ct).ConfigureAwait(false);
			WebCommon.Json(p, new { frames = f.Frames, bytes = f.Bytes, next = f.Next });
		}

		private static string FormatDay(DateOnly? d)
		{
			return d == null ? null : BundleKey.FormatDay(d.Value);
		}

		private async Task ListCamerasAsync(HttpProcessor p, RuntimeConfig rc, IPAddress client, CancellationToken ct)
		{
			List<CameraRuntime> cams = rc.Cameras.Where(c => c.Settings.Visible && c.Settings.Listed && c.IsAllowed(client)).ToList();
			CameraQueries.LatestInfo[] latest = await Task.WhenAll(cams.Select(c => queries.GetLatestAsync(c, ct))).ConfigureAwait(false);
			List<object> list = new List<object>();
			for (int i = 0; i < cams.Count; i++)
			{
				CameraRuntime c = cams[i];
				CameraQueries.LatestInfo l = latest[i];
				list.Add(new
				{
					id = c.Id,
					name = c.Settings.Name,
					restricted = c.IsRestricted,
					latest = l.Timestamp,
					latestTime = l.Utc == null ? (long?)null : WebCommon.ToUnixMs(l.Utc.Value),
					temp = l.Temperature,
					stale = l.Stale,
					staleMessage = c.Settings.StaleMessage,
				});
			}
			WebCommon.Json(p, new
			{
				title = rc.Settings.Site.Title,
				heading = rc.Settings.Site.Heading,
				serverTime = WebCommon.ToUnixMs(DateTime.UtcNow),
				cameras = list,
			});
			// The list depends on the client's IP address.
			p.Response.Headers["Cache-Control"] = "private, no-cache";
		}

		private async Task CameraInfoAsync(HttpProcessor p, CameraRuntime cam, bool canExport, CancellationToken ct)
		{
			CameraArchive a = await queries.GetArchiveAsync(cam, ct).ConfigureAwait(false);
			CameraQueries.LatestInfo l = await queries.GetLatestAsync(cam, ct).ConfigureAwait(false);
			DateOnly[] days = a?.Days ?? Array.Empty<DateOnly>();
			RuntimeConfig rc = SettingsStore.Current;
			WebCommon.Json(p, new
			{
				title = rc.Settings.Site.Title,
				id = cam.Id,
				name = cam.Settings.Name,
				restricted = cam.IsRestricted,
				timeZone = TimeZones.ToIana(cam.TimeZone.Id),
				latest = l.Timestamp,
				latestTime = l.Utc == null ? (long?)null : WebCommon.ToUnixMs(l.Utc.Value),
				temp = l.Temperature,
				stale = l.Stale,
				staleMessage = cam.Settings.StaleMessage,
				firstDay = days.Length > 0 ? BundleKey.FormatDay(days[0]) : null,
				lastDay = days.Length > 0 ? BundleKey.FormatDay(days[^1]) : null,
				scanning = a == null,
				export = canExport,
				serverTime = WebCommon.ToUnixMs(DateTime.UtcNow),
			});
		}
		#endregion

		#region Images
		private async Task ServeImageAsync(HttpProcessor p, RuntimeConfig rc, IPAddress client, string camId, string file, CancellationToken ct)
		{
			CameraRuntime cam = rc.GetPublicCamera(camId, client);
			if (cam == null || !file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
			{
				NotFound(p);
				return;
			}
			await ServeCameraImageAsync(p, queries, cam, file.Substring(0, file.Length - 4), ct, false).ConfigureAwait(false);
		}

		/// <summary>
		/// Serves "latest" or a 14-digit timestamp image of a camera the caller has already authorized.  Shared with the admin console.
		/// </summary>
		internal static async Task ServeCameraImageAsync(HttpProcessor p, CameraQueries queries, CameraRuntime cam, string name, CancellationToken ct, bool admin)
		{
			CameraArchive a = await queries.GetArchiveAsync(cam, ct).ConfigureAwait(false);
			if (a == null)
			{
				WebCommon.Text(p, "503 Service Unavailable", "The archive is still being scanned.  Try again shortly.");
				p.Response.Headers["Retry-After"] = "5";
				return;
			}
			bool restricted = cam.IsRestricted || admin;
			string path;
			BundleIndex.Entry entry;
			string cacheControl;
			if (name.Equals("latest", StringComparison.OrdinalIgnoreCase))
			{
				(DateOnly? day, BundleIndex.Entry e) = await a.GetLatestAsync(10, ct).ConfigureAwait(false);
				if (e == null)
				{
					WebCommon.Text(p, "404 Not Found", "This camera has no images.");
					p.Response.Headers["Cache-Control"] = "no-cache";
					return;
				}
				path = a.BundlePath(day.Value);
				entry = e;
				cacheControl = restricted ? "private, no-cache" : "no-cache";
			}
			else
			{
				if (name.Length != 14 || !BundleKey.TryParseTimestamp(name, out _))
				{
					WebCommon.HtmlError(p, "404 Not Found", "The page you requested does not exist.");
					return;
				}
				(path, entry) = await a.FindImageAsync(name, ct).ConfigureAwait(false);
				if (entry == null)
				{
					WebCommon.Text(p, "404 Not Found", "Image not found.");
					p.Response.Headers["Cache-Control"] = "no-cache";
					return;
				}
				cacheControl = restricted ? ImmutablePrivate : ImmutablePublic;
			}
			string etag = "\"" + entry.Timestamp + "\"";
			if (WebCommon.IfNoneMatch(p, etag))
			{
				WebCommon.NotModified(p, etag, cacheControl);
				return;
			}
			byte[] data = await a.ReadImageAsync(path, entry, ct).ConfigureAwait(false);
			if (data == null)
			{
				if (!a.Availability.IsAvailable(true))
				{
					WebCommon.Text(p, "503 Service Unavailable", "The image archive is temporarily unavailable.  Try again later.");
					p.Response.Headers["Retry-After"] = "60";
				}
				else
					WebCommon.Text(p, "404 Not Found", "Image not found.");
				p.Response.Headers["Cache-Control"] = "no-store";
				return;
			}
			p.Response.FullResponseBytes(data, "image/jpeg");
			p.Response.Headers["Cache-Control"] = cacheControl;
			p.Response.Headers["ETag"] = etag;
			p.Response.Headers["X-Image-Time"] = entry.Timestamp;
			p.Response.Headers["Content-Disposition"] = "inline; filename=\"" + cam.Id + "-" + entry.Timestamp + ".jpg\"";
			// Public camera images may be embedded by other sites (as with the previous version's latest.jpg links).
			if (!restricted)
				p.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
		}
		#endregion
	}
}
