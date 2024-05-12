using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.IO;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Web;
using System.Net.Sockets;
using Timelapse.Configuration;
using System.Net;
using System.Security.AccessControl;
using BPUtil.SimpleHttp;
using BPUtil;
using BPUtil.MVC;
using Newtonsoft.Json;

namespace Timelapse
{
	public class TimelapseServer : HttpServer
	{
		public static SessionManager sm = new SessionManager();
		private static MVCMain mvcApi = new MVCMain(System.Reflection.Assembly.GetExecutingAssembly(), typeof(API.Handlers.AllCameras).Namespace);
		private WebpackProxy webpackProxy = null;
		public static bool VueDebug = true;
		public TimelapseServer()
			: base()
		{
			//Thread thr = new Thread(() =>
			//{
			//	try
			//	{
			//		x264net.X264Options options = new x264net.X264Options(2048, 1536);
			//		options.Quality = 25;
			//		options.QualityMinimum = 40;
			//		options.Preset = x264net.X264Preset.superfast;
			//		options.Profile = x264net.X264Profile.high;
			//		options.Tune = x264net.X264Tune.zerolatency;
			//		options.Threads = 1;
			//		options.MaxBitRate = 1536;
			//		using (FileStream fsOut = new FileStream("out-" + TimeUtil.GetTimeInMsSinceEpoch() + ".h264", FileMode.Create, FileAccess.Write, FileShare.Read))
			//		{
			//			// Create an X264Net instance. Be sure to dispose it when finished, either by calling Dispose() on it, or by creating it in a using block.
			//			using (x264net.X264Net encoder = new x264net.X264Net(options))
			//			{
			//				using (TJDecompressor decomp = new TJDecompressor())
			//				{
			//					CameraSpec cs = TimelapseWrapper.cfg.GetCameraSpec("alpine2");
			//					string[] fileListURLs = Navigation.GetFileListUrls(cs, "2018/01/23").Split('\n');
			//					foreach (string url in fileListURLs)
			//					{
			//						byte[] jpeg_data = WebServerUtil.GetImageData(url);
			//						decomp.setSourceImage(jpeg_data, jpeg_data.Length);
			//						byte[] rgb_data = decomp.decompress();

			//						byte[] buf = encoder.EncodeFrameAsWholeArray(rgb_data);

			//						// Write frame to file
			//						fsOut.Write(buf, 0, buf.Length);
			//					}
			//				}
			//			}
			//		}
			//	}
			//	catch (Exception ex)
			//	{
			//		Logger.Debug(ex);
			//	}
			//	finally
			//	{
			//		Console.WriteLine("Finished writing h264 file");
			//	}
			//});
			//thr.IsBackground = true;
			//thr.Name = "VideoEncoder";
			//thr.Start();
			MvcJson.SerializeObject = JsonConvert.SerializeObject;
			MvcJson.DeserializeObject = JsonConvert.DeserializeObject;
			if (VueDebug && TimelapseWrapper.cfg.devMode)
			{
				DirectoryInfo debugWWW = GetDebugWWW();
				if (debugWWW != null)
				{
					Console.ForegroundColor = ConsoleColor.Cyan;
					Console.WriteLine("Starting web server in dev mode. Webpack Proxy is enabled.");
					Console.ResetColor();
					webpackProxy = new WebpackProxy(9000, debugWWW.Parent.FullName);
				}
				else
				{
					Console.ForegroundColor = ConsoleColor.Red;
					Console.WriteLine("Unable to start web server in dev mode because debug www folder is invalid: \"" + TimelapseWrapper.cfg.debugWWWDir + "\"");
					Console.ResetColor();
				}
			}
		}

		public override void handleGETRequest(HttpProcessor p)
		{
			try
			{
				string requestedPageLower = p.Request.Page.ToLower();

				if (requestedPageLower == "errors")
				{
					string errors = File.ReadAllText(Globals.ErrorFilePath);
					p.Response.FullResponseUTF8(HttpUtility.HtmlEncode(errors).Replace("\r\n", "<br/>").Replace("\r", "<br/>").Replace("\n", "<br/>"), "text/html");
					return;
				}
				if (requestedPageLower == "error")
				{
					Logger.Debug("/error page loaded");
					p.Response.FullResponseUTF8("Error written to log", "text/html");
					return;
				}
				if (requestedPageLower == "admin")
				{
					p.Response.Redirect("admin/main");
					return;
				}

				if (requestedPageLower == "login")
				{
					LogOutUser(p, null);
					return;
				}

				if (requestedPageLower == "testip")
				{
					p.Response.FullResponseUTF8(p.RemoteIPAddressStr, "text/plain; charset=utf-8");
					return;
				}

				Session s = sm.GetSession(p.Request.Cookies.GetValue("tlsess"), p.Request.Cookies.GetValue("tlauth"), p.Request.GetParam("rawauth"));
				if (s != null && s.sid != null && s.sid.Length == 16)
					p.Response.Cookies.Add("tlsess", s.sid, TimeSpan.FromMinutes(s.sessionLengthMinutes));

				if (requestedPageLower == "logout")
				{
					LogOutUser(p, s);
					return;
				}


				if (p.Request.Page.StartsWith("admin/"))
				{
					string adminPage = p.Request.Page == "admin" ? "" : p.Request.Page.Substring("admin/".Length);
					if (string.IsNullOrWhiteSpace(adminPage))
						adminPage = "main";
					int idxQueryStringStart = adminPage.IndexOf('?');
					if (idxQueryStringStart == -1)
						idxQueryStringStart = adminPage.Length;
					adminPage = adminPage.Substring(0, idxQueryStringStart);
					Pages.Admin.AdminPage.HandleRequest(adminPage, p, s);
					return;
				}
				else if (p.Request.Page == "Navigation" || p.Request.Page == "NavigationNextDay")
				{
					if (HandlePublicServiceDisabled(p))
						return;
					CameraSpec cs = TimelapseWrapper.cfg.GetCameraSpec(p.Request.GetParam("cam"));
					if (cs == null || cs.type != CameraType.FTP)
						p.Response.Simple("400 Bad Request");
					else if (cs != null && !IpWhitelist.IsWhitelisted(p.RemoteIPAddressStr, cs.ipWhitelist))
						p.Response.Simple("403 Forbidden");
					else
					{
						string path = p.Request.GetParam("path");
						try
						{
							if (p.Request.Page == "Navigation")
								p.Response.FullResponseUTF8(Navigation.GetNavHtml(cs, path), "text/html; charset=utf-8");
							else
								p.Response.FullResponseUTF8(Navigation.GetNavHtmlForNextDay(cs, path), "text/html; charset=utf-8");
						}
						catch (NavigationException)
						{
							p.Response.FullResponseUTF8("Server busy. Please reload this page later.", "text/html; charset=utf-8");
						}
					}
				}
				else if (p.Request.Page == "TimeZoneList")
				{
					if (HandlePublicServiceDisabled(p))
						return;
					p.Response.FullResponseUTF8(Pages.TimeZoneList.GetHtml(), "text/html; charset=utf-8");
				}
				else if (requestedPageLower.StartsWith(TimelapseGlobals.ImageArchiveFolderNameLower + "/"))
				{
					p.Response.Simple("404 Not Found");
				}
				else if (p.Request.Page == "GetFileListUrls")
				{
					if (HandlePublicServiceDisabled(p))
						return;
					CameraSpec cs = TimelapseWrapper.cfg.GetCameraSpec(p.Request.GetParam("cam"));
					if (cs == null || cs.type != CameraType.FTP)
						p.Response.Simple("400 Bad Request");
					else if (cs != null && !IpWhitelist.IsWhitelisted(p.RemoteIPAddressStr, cs.ipWhitelist))
						p.Response.Simple("403 Forbidden");
					else
					{
						string path = p.Request.GetParam("path");
						try
						{
							string response = Navigation.GetFileListUrls(cs, path);
							p.Response.FullResponseUTF8(response, "text/plain; charset=utf-8");
						}
						catch (NavigationException)
						{
							p.Response.Simple("503 Service Unavailable");
						}
						catch (Exception ex)
						{
							Logger.Debug(ex);
							p.Response.Simple("500 Internal Server Error");
						}
					}
				}
				//else if (p.Request.Page == "Export2")
				//{
				//	int exportedFiles = ExportTest.Export2();
				//	p.writeSuccess("text/plain");
				//	p.outputStream.Write("Exported files: " + exportedFiles);
				//}
				else
				{
					if (p.Request.Page.StartsWith("TimelapseAPI/", StringComparison.OrdinalIgnoreCase))
					{
						mvcApi.ProcessRequest(p, p.Request.Page.Substring("TimelapseAPI/".Length));
						return;
					}

					CameraSpec cs = null;
					if (p.Request.Url.Segments.Length > 1)
						cs = TimelapseWrapper.cfg.GetCameraSpec(p.Request.Url.Segments[1].Trim('/'));
					if (cs != null)
					{
						if (HandlePublicServiceDisabled(p))
							return;

						if (cs != null && !IpWhitelist.IsWhitelisted(p.RemoteIPAddressStr, cs.ipWhitelist))
							p.Response.Simple("403 Forbidden");
						else
						{

							// This page is something involving a camera we have configured
							if (p.Request.Url.Segments.Length == 2)
							{
								if (cs.type == CameraType.ThirdPartyHosted)
									p.Response.Simple("400 Bad Request");
								else
									p.Response.Redirect("Camera.html?cam=" + cs.id); // Redirect to the camera page for this camera
							}
							else if (p.Request.Url.Segments.Length >= 3)
							{
								if (p.Request.Url.Segments.Length == 3 && p.Request.Url.Segments[2] == "latest.jpg")
								{
									if (cs.type == CameraType.ThirdPartyHosted)
									{
										if (!string.IsNullOrWhiteSpace(cs.path_3rdpartyimgzippedURL))
										{
											WebServerUtil.Handle3rdPartyZippedImage(p, cs);
											return;
										}
										else
										{
											p.Response.Simple("400 Bad Request");
											return;
										}
									}
									if (!CameraMaintenance.MaintainCamera(cs))
									{
										p.Response.Simple("500 Internal Server Error");
										return;
									}
									string latestImgTime;
									DateTime dateTime;
									string latestImagePathPart;
									try
									{
										latestImagePathPart = Navigation.GetLatestImagePath(cs, out latestImgTime, out dateTime);
									}
									catch (NavigationException)
									{
										p.Response.Simple("503 Service Unavailable");
										return;
									}
									string path = cs.id + "/" + latestImagePathPart;

									List<KeyValuePair<string, string>> headers = WebServerUtil.GetCacheEtagHeaders(TimeSpan.Zero, path);
									FileInfo imgFile = new FileInfo(TimelapseGlobals.ImageArchiveDirectoryBase + path);
									headers.Add(new KeyValuePair<string, string>("Content-Disposition", "inline; filename=\"" + cs.name + " " + imgFile.Name.Substring(0, imgFile.Name.Length - imgFile.Extension.Length) + ".jpg\""));

									if (path == p.Request.Headers.Get("if-none-match"))
									{
										p.Response.Set("image/jpeg", null, "304 Not Modified");
										return;
									}
									byte[] data = WebServerUtil.GetImageData(path);
									p.Response.FullResponseBytes(data, "image/jpeg");
									headers.ForEach(h => p.Response.Headers[h.Key] = h.Value);
								}
								else
								{
									if (cs.type != CameraType.FTP)
									{
										p.Response.Simple("400 Bad Request");
										return;
									}

									List<KeyValuePair<string, string>> headers = WebServerUtil.GetCacheEtagHeaders(TimeSpan.FromDays(365), p.Request.Page);
									FileInfo imgFile = new FileInfo(TimelapseGlobals.ImageArchiveDirectoryBase + p.Request.Page);
									headers.Add(new KeyValuePair<string, string>("Content-Disposition", "inline; filename=\"" + cs.name + " " + imgFile.Name.Substring(0, imgFile.Name.Length - imgFile.Extension.Length) + ".jpg\""));

									if (p.Request.Page == p.Request.Headers.Get("if-none-match"))
									{
										p.Response.Set("image/jpeg", null, "304 Not Modified");
										return;
									}
									byte[] data = WebServerUtil.GetImageData(p.Request.Page);
									p.Response.FullResponseBytes(data, "image/jpeg");
									headers.ForEach(h => p.Response.Headers[h.Key] = h.Value);
								}
							}
							else
								p.Response.Simple("404 Not Found");
						}
					}
					else
					{
						#region www
						DirectoryInfo WWWDirectory = new DirectoryInfo(TimelapseGlobals.WWWDirectoryBase);
						DirectoryInfo debugWWW = GetDebugWWW();
						if (debugWWW != null)
							WWWDirectory = debugWWW;
						string wwwDirectoryBase = WWWDirectory.FullName.Replace('\\', '/').TrimEnd('/') + '/';
						string reqPage = p.Request.Page;
						if (VueDebug && reqPage == "")
							reqPage = "Default.html";
						FileInfo fi = new FileInfo(wwwDirectoryBase + reqPage);
						string targetFilePath = fi.FullName.Replace('\\', '/');
						if (!targetFilePath.StartsWith(wwwDirectoryBase) || targetFilePath.Contains("../"))
						{
							if (WebServerUtil.HandleAdminConfiguredRedirect(p))
								return;
							p.Response.Simple("400 Bad Request");
							return;
						}
						if (webpackProxy != null)
						{
							// Handle hot module reload provided by webpack dev server.
							switch (fi.Extension.ToLower())
							{
								case ".js":
								case ".map":
								case ".css":
								case ".json":
									webpackProxy.Proxy(p);
									return;
							}
						}
						if (!fi.Exists)
						{
							if (WebServerUtil.HandleAdminConfiguredRedirect(p))
								return;
							if (VueDebug)
							{
								fi = new FileInfo(wwwDirectoryBase + "Default.html");
								if (!fi.Exists)
								{
									p.Response.Simple("404 Not Found");
									return;
								}
							}
							else
							{
								p.Response.Simple("404 Not Found");
								return;
							}
						}

						if ((fi.Extension == ".html" || fi.Extension == ".htm") && fi.Length < 256000)
						{
							string html = File.ReadAllText(fi.FullName);
							if (fi.Name.ToLower() == "camera.html")
							{
								// camera.html triggers special behavior

								if (HandlePublicServiceDisabled(p))
									return;

								string camId = p.Request.GetParam("cam");
								cs = TimelapseWrapper.cfg.GetCameraSpec(camId);

								if (cs == null || cs.type == CameraType.ThirdPartyHosted || !CameraMaintenance.MaintainCamera(cs))
								{
									p.Response.Simple("400 Bad Request");
									return;
								}

								if (cs != null && !IpWhitelist.IsWhitelisted(p.RemoteIPAddressStr, cs.ipWhitelist))
								{
									p.Response.Simple("403 Forbidden");
									return;
								}

								string latestImgTime = "";
								DateTime dateTime = DateTime.MinValue;
								string navMenu;
								string latestImagePathPart;
								try
								{
									navMenu = Navigation.GetNavHtml(cs, Navigation.GetLatestPath(cs, out latestImgTime, out dateTime));
									latestImagePathPart = Navigation.GetLatestImagePath(cs, out latestImgTime, out dateTime);
								}
								catch (NavigationException)
								{
									navMenu = "Server busy. Please reload this page later.";
									latestImagePathPart = "latest";
								}
								html = html.Replace("%NAVMENU%", navMenu);
								html = html.Replace("%TOPMENU%", cs.topMenuHtml);
								html = html.Replace("%CAMID%", cs.id);
								html = html.Replace("%CAMNAME%", cs.name);
								html = html.Replace("%CSS%", WebServerUtil.GetCameraPageStyleCSS(cs));
								html = html.Replace("%CAMFRAME_GRADIENT%", cs.imgBackgroundGradient ? "true" : "false");
								html = html.Replace("%CAMNAME_HTML%", WebServerUtil.GetCameraNameHtml(cs));
								string latestImagePath = cs.id + "/" + latestImagePathPart + ".jpg";
								html = html.Replace("%LATEST_IMAGE%", latestImagePath);
								html = html.Replace("%LATEST_IMAGE_TIME%", HttpUtility.JavaScriptStringEncode(latestImgTime));
							}
							else if (fi.Name.ToLower() == "all.html")
							{
								// all.html triggers special macro strings
								html = html.Replace("%ALL_CAMERAS_JS_ARRAY%", WebServerUtil.GetAllCamerasJavascriptArray(p.RemoteIPAddressStr));
								html = html.Replace("%ALL_PAGE_HEADER%", TimelapseWrapper.cfg.options.allPageHeading);
							}
							try
							{
								html = html.Replace("%REMOTEIP%", p.RemoteIPAddressStr);
								html = html.Replace("%SYSTEM_NAME%", TimelapseWrapper.cfg.options.systemName);
								html = html.Replace("%APP_VERSION%", TimelapseGlobals.Version);
							}
							catch (Exception ex)
							{
								Logger.Debug(ex);
							}
							p.Response.FullResponseUTF8(html, Mime.GetMimeType(fi.Extension));
						}
						else
						{
							string mime = Mime.GetMimeType(fi.Extension);
							if (p.Request.Page.StartsWith(".well-known/acme-challenge/"))
								mime = "text/plain";
							if (fi.LastWriteTimeUtc.ToString("R") == p.Request.Headers.Get("if-modified-since"))
							{
								p.Response.Set(mime, null, "304 Not Modified");
								return;
							}
							p.Response.StaticFile(fi.FullName, new StaticFileOptions()
							{
								ContentTypeOverride = mime
							});
							//p.writeSuccess(mime, fi.Length, additionalHeaders: WebServerUtil.GetCacheLastModifiedHeaders(TimeSpan.FromHours(1), fi.LastWriteTimeUtc));
							//p.outputStream.Flush();
							//using (FileStream fs = fi.OpenRead())
							//{
							//	fs.CopyTo(p.tcpStream);
							//}
							//p.tcpStream.Flush();
						}
						#endregion
					}
				}
			}
			catch (Exception ex)
			{
				if (!HttpProcessor.IsOrdinaryDisconnectException(ex))
					Logger.Debug(ex);
			}
		}

		private DirectoryInfo GetDebugWWW()
		{
			if (TimelapseWrapper.cfg.devMode && !string.IsNullOrWhiteSpace(TimelapseWrapper.cfg.debugWWWDir))
			{
				DirectoryInfo di = new DirectoryInfo(TimelapseWrapper.cfg.debugWWWDir);
				if (di.Exists)
					return di;
			}
			return null;
		}

		private bool HandlePublicServiceDisabled(HttpProcessor p)
		{
			if (!TimelapseWrapper.cfg.options.enabled)
			{
				p.Response.Simple("503 Service Unavailable");
				return true;
			}
			return false;
		}

		private void LogOutUser(HttpProcessor p, Session s)
		{
			if (s != null)
				sm.RemoveSession(s.sid);
			p.Response.Cookies.Add("tlsess", "", TimeSpan.Zero);
			p.Response.Cookies.Add("tlauth", "", TimeSpan.Zero);
			p.Response.FullResponseUTF8(Login.GetString(), "text/html");
		}

		public override void handlePOSTRequest(HttpProcessor p)
		{
			try
			{
				Session s = sm.GetSession(p.Request.Cookies.GetValue("tlsess"), p.Request.Cookies.GetValue("tlauth"));
				if (s != null && s.permission == 100)
					p.Response.Cookies.Add("tlsess", s.sid, TimeSpan.FromMinutes(s.sessionLengthMinutes));
				else
				{
					p.Response.Simple("403 Forbidden");
					return;
				}

				string requestedPage = p.Request.Url.AbsolutePath.TrimStart('/');
				if (requestedPage == "admin/saveitem")
				{
					string result = TimelapseWrapper.cfg.SaveItem(p);
					p.Response.FullResponseUTF8(HttpUtility.HtmlEncode(result), "text/plain");
				}
				else if (requestedPage == "admin/deleteitems")
				{
					string result = TimelapseWrapper.cfg.DeleteItems(p);
					p.Response.FullResponseUTF8(HttpUtility.HtmlEncode(result), "text/plain");
				}
				else if (requestedPage == "admin/reordercam")
				{
					string result = TimelapseWrapper.cfg.ReorderCam(p);
					p.Response.FullResponseUTF8(HttpUtility.HtmlEncode(result), "text/plain");
				}
				else if (requestedPage == "admin/savelist")
				{
					string result = Pages.Admin.AdminPage.HandleSaveList(p, s);
					p.Response.FullResponseUTF8(HttpUtility.HtmlEncode(result), "text/plain");
				}
				else
				{
					if (mvcApi.ProcessRequest(p, p.Request.Page) || p.Response.ResponseHeaderWritten)
						return;
				}
			}
			catch (Exception ex)
			{
				Logger.Debug(ex);
			}
		}

		protected override void stopServer()
		{
		}
		public override bool shouldLogRequestsToFile()
		{
			return true;
		}
		/// <summary>
		/// This method must return true for the <see cref="XForwardedForHeader"/> and <see cref="XRealIPHeader"/> flags to be honored.  This method should only return true if the provided remote IP address is trusted to provide the related headers.
		/// </summary>
		/// <param name="p"></param>
		/// <param name="remoteIpAddress"></param>
		/// <returns></returns>
		public override bool IsTrustedProxyServer(HttpProcessor p, IPAddress remoteIpAddress)
		{
			if (string.IsNullOrWhiteSpace(TimelapseWrapper.cfg.options.TrustedProxyServers))
				return false;
			return IpWhitelist.IsWhitelisted(remoteIpAddress.ToString(), TimelapseWrapper.cfg.options.TrustedProxyServers);
		}
	}
}