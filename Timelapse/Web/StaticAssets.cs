using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Timelapse.Web
{
	/// <summary>
	/// <para>Web client files embedded in the executable (see the EmbeddedResource items in Timelapse.csproj).</para>
	/// <para>Assets are served at <c>/assets/{Version}/{file}</c> with an immutable cache policy.  <see cref="Version"/> is a hash of
	/// every embedded file, so each release gets fresh URLs, and relative module imports (<c>import './x.js'</c>) resolve within
	/// the same version folder without any build step.</para>
	/// </summary>
	public sealed class StaticAssets
	{
		/// <summary>An embedded file.</summary>
		public sealed class Asset
		{
			public string Path;
			public byte[] Data;
			public string ContentType;
		}

		private readonly Dictionary<string, Asset> assets = new Dictionary<string, Asset>(StringComparer.Ordinal);
		/// <summary>Short hash identifying this set of assets.</summary>
		public readonly string Version;

		/// <summary>Loads every embedded resource whose logical name starts with <paramref name="prefix"/> (e.g. "www/").</summary>
		public StaticAssets(string prefix)
		{
			Assembly asm = typeof(StaticAssets).Assembly;
			List<string> names = new List<string>();
			foreach (string n in asm.GetManifestResourceNames())
			{
				string norm = n.Replace('\\', '/');
				if (norm.StartsWith(prefix, StringComparison.Ordinal))
					names.Add(n);
			}
			names.Sort(StringComparer.Ordinal);
			using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
			{
				foreach (string n in names)
				{
					string rel = n.Replace('\\', '/').Substring(prefix.Length);
					byte[] data;
					using (Stream s = asm.GetManifestResourceStream(n))
					using (MemoryStream ms = new MemoryStream())
					{
						s.CopyTo(ms);
						data = ms.ToArray();
					}
					assets[rel] = new Asset() { Path = rel, Data = data, ContentType = GetContentType(rel) };
					hash.AppendData(Encoding.UTF8.GetBytes(rel + "\n"));
					hash.AppendData(data);
				}
				Version = Convert.ToHexString(hash.GetHashAndReset(), 0, 6).ToLowerInvariant();
			}
		}

		/// <summary>Gets an asset by relative path (e.g. "app.js"), or null.</summary>
		public Asset Get(string relativePath)
		{
			if (relativePath == null)
				return null;
			assets.TryGetValue(relativePath, out Asset a);
			return a;
		}

		/// <summary>Gets an asset as UTF-8 text, or null.</summary>
		public string GetText(string relativePath)
		{
			Asset a = Get(relativePath);
			return a == null ? null : Encoding.UTF8.GetString(a.Data);
		}

		/// <summary>Maps a file extension to a Content-Type.  Unknown types are served as application/octet-stream.</summary>
		public static string GetContentType(string path)
		{
			string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
			switch (ext)
			{
				case ".html": return "text/html; charset=utf-8";
				case ".js": return "text/javascript; charset=utf-8";
				case ".mjs": return "text/javascript; charset=utf-8";
				case ".css": return "text/css; charset=utf-8";
				case ".svg": return "image/svg+xml";
				case ".png": return "image/png";
				case ".ico": return "image/x-icon";
				case ".json": return "application/json; charset=utf-8";
				case ".webmanifest": return "application/manifest+json; charset=utf-8";
				case ".woff2": return "font/woff2";
				case ".txt": return "text/plain; charset=utf-8";
				default: return "application/octet-stream";
			}
		}
	}
}
