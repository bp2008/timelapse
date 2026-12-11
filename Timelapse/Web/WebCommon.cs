using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BPUtil.SimpleHttp;

namespace Timelapse.Web
{
	/// <summary>
	/// Response helpers shared by the public and admin servers.
	/// </summary>
	public static class WebCommon
	{
		/// <summary>JSON options for API responses and requests.</summary>
		public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions()
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			DictionaryKeyPolicy = null,
			DefaultIgnoreCondition = JsonIgnoreCondition.Never,
			PropertyNameCaseInsensitive = true,
			IncludeFields = true,
			Converters = { new JsonStringEnumConverter() },
			// Default encoder escapes HTML-sensitive characters, which keeps JSON inert even if mistakenly rendered as HTML.
			Encoder = JavaScriptEncoder.Default,
			MaxDepth = 32,
		};

		/// <summary>Content-Security-Policy for the public site.  No inline script or style is permitted anywhere.</summary>
		public const string PublicCsp = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' blob: data:; connect-src 'self'; manifest-src 'self'; font-src 'self'; media-src 'self' blob:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
		/// <summary>Content-Security-Policy for the admin console.</summary>
		public const string AdminCsp = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' blob: data:; connect-src 'self'; font-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

		/// <summary>
		/// Adds security headers to the pending response.  Must be called after the response body is configured (body helpers
		/// reset the header collection) and before the response is written.
		/// </summary>
		public static void ApplySecurityHeaders(HttpProcessor p, bool admin)
		{
			if (p.Response.ResponseHeaderWritten)
				return;
			HttpHeaderCollection h = p.Response.Headers;
			h["X-Content-Type-Options"] = "nosniff";
			h["Content-Security-Policy"] = admin ? AdminCsp : PublicCsp;
			h["X-Frame-Options"] = "DENY";
			h["Referrer-Policy"] = admin ? "no-referrer" : "same-origin";
			h["Cross-Origin-Opener-Policy"] = "same-origin";
			if (h.Get("Cross-Origin-Resource-Policy") == null)
				h["Cross-Origin-Resource-Policy"] = "same-origin";
			h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), interest-cohort=()";
			if (admin)
				h["Cache-Control"] = h.Get("Cache-Control") ?? "no-store";
			// HSTS is deliberately never sent: it applies to every port of the host, so it would break the plain-HTTP port and
			// make self-signed certificate warnings impossible to bypass.  Set it on the reverse proxy if desired.
		}

		/// <summary>Configures a JSON response.</summary>
		public static void Json(HttpProcessor p, object value, string status = "200 OK")
		{
			p.Response.FullResponseBytes(JsonSerializer.SerializeToUtf8Bytes(value, value?.GetType() ?? typeof(object), JsonOptions), "application/json; charset=utf-8", status);
		}

		/// <summary>Configures a JSON error response: <c>{"error": message}</c>.</summary>
		public static void JsonError(HttpProcessor p, string status, string message)
		{
			Json(p, new { error = message }, status);
			p.Response.Headers["Cache-Control"] = "no-store";
		}

		/// <summary>Configures a redirect to a same-site path (must start with a single '/').</summary>
		public static void Redirect(HttpProcessor p, string path, bool permanent)
		{
			if (path == null || !path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\'))
				path = "/";
			p.Response.FullResponseBytes(Array.Empty<byte>(), null, permanent ? "301 Moved Permanently" : "302 Found");
			p.Response.Headers["Location"] = path;
			if (!permanent)
				p.Response.Headers["Cache-Control"] = "no-store";
		}

		/// <summary>Configures a plain-text response.</summary>
		public static void Text(HttpProcessor p, string status, string text)
		{
			p.Response.FullResponseUTF8(text, "text/plain; charset=utf-8", status);
		}

		/// <summary>Configures a minimal HTML error page.</summary>
		public static void HtmlError(HttpProcessor p, string status, string message)
		{
			string html = "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>"
				+ Html(status) + "</title></head><body><h1>" + Html(status) + "</h1><p>" + Html(message) + "</p><p><a href=\"/\">Home</a></p></body></html>";
			p.Response.FullResponseUTF8(html, "text/html; charset=utf-8", status);
			p.Response.Headers["Cache-Control"] = "no-store";
		}

		/// <summary>HTML-encodes text for element content and quoted attribute values.</summary>
		public static string Html(string s)
		{
			return WebUtility.HtmlEncode(s ?? "");
		}

		/// <summary>
		/// Splits the request path into segments.  Returns null if the path contains anything other than unreserved URL
		/// characters (letters, digits, '-', '.', '_', '~') and separators, which rejects percent-encoding, traversal tricks
		/// and control characters before any routing happens.  Empty segments are preserved so "a//b" is not treated as "a/b".
		/// </summary>
		public static string[] GetPathSegments(HttpProcessor p)
		{
			string path = p.Request.Url.AbsolutePath;
			if (path.Length == 0 || path[0] != '/' || path.Length > 512)
				return null;
			for (int i = 1; i < path.Length; i++)
			{
				char c = path[i];
				bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '.' || c == '_' || c == '~' || c == '/';
				if (!ok)
					return null;
			}
			if (path.Contains("..", StringComparison.Ordinal))
				return null;
			if (path == "/")
				return Array.Empty<string>();
			return path.Substring(1).Split('/');
		}

		/// <summary>True if any If-None-Match value equals the given ETag (strong comparison, or "*").</summary>
		public static bool IfNoneMatch(HttpProcessor p, string etag)
		{
			string inm = p.Request.Headers.Get("If-None-Match");
			if (string.IsNullOrEmpty(inm))
				return false;
			foreach (string part in inm.Split(','))
			{
				string v = part.Trim();
				if (v.StartsWith("W/", StringComparison.Ordinal))
					v = v.Substring(2);
				if (v == "*" || v == etag)
					return true;
			}
			return false;
		}

		/// <summary>Configures a "304 Not Modified" response with the given ETag and Cache-Control.</summary>
		public static void NotModified(HttpProcessor p, string etag, string cacheControl)
		{
			p.Response.Set(null, null, "304 Not Modified");
			p.Response.Headers["ETag"] = etag;
			if (cacheControl != null)
				p.Response.Headers["Cache-Control"] = cacheControl;
		}

		/// <summary>Constant-time string comparison.</summary>
		public static bool FixedTimeEquals(string a, string b)
		{
			if (a == null || b == null)
				return false;
			byte[] ab = Encoding.UTF8.GetBytes(a);
			byte[] bb = Encoding.UTF8.GetBytes(b);
			return CryptographicOperations.FixedTimeEquals(ab, bb);
		}

		/// <summary>Creates a random URL-safe token with the given number of bytes of entropy.</summary>
		public static string RandomToken(int bytes = 32)
		{
			return Base64Url(RandomNumberGenerator.GetBytes(bytes));
		}

		/// <summary>Base64url without padding.</summary>
		public static string Base64Url(byte[] data)
		{
			return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		}

		/// <summary>Converts milliseconds since the Unix epoch.</summary>
		public static long ToUnixMs(DateTime utc)
		{
			return (long)(DateTime.SpecifyKind(utc, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalMilliseconds;
		}
	}
}
