using System;
using System.Collections.Generic;
using System.Net;

namespace Timelapse.Security
{
	/// <summary>
	/// Determines the true client IP address of a request, honoring proxy headers only when the
	/// direct peer is a configured trusted proxy.
	/// </summary>
	public static class ClientAddress
	{
		/// <summary>
		/// <para>Returns the client's IP address.</para>
		/// <para>If the TCP peer is not a trusted proxy, the peer's address is returned and all headers are ignored.</para>
		/// <para>Otherwise, if <paramref name="useCfConnectingIp"/> is true and a valid <c>CF-Connecting-IP</c> header is present, that is returned.</para>
		/// <para>Otherwise the <c>X-Forwarded-For</c> chain is walked from right to left (the rightmost entries were added by the
		/// proxies closest to us) skipping trusted proxies, and the first untrusted address is returned.  The leftmost entries are
		/// supplied by the client and are never believed unless every entry to their right is a trusted proxy.</para>
		/// </summary>
		/// <param name="peer">The address of the TCP peer.</param>
		/// <param name="xForwardedFor">All values of the X-Forwarded-For header, in the order received (may be null).</param>
		/// <param name="cfConnectingIp">Value of the CF-Connecting-IP header (may be null).</param>
		/// <param name="trustedProxies">Addresses allowed to supply forwarding headers.</param>
		/// <param name="useCfConnectingIp">True to honor CF-Connecting-IP from trusted proxies.</param>
		public static IPAddress Resolve(IPAddress peer, IEnumerable<string> xForwardedFor, string cfConnectingIp, IpAllowList trustedProxies, bool useCfConnectingIp)
		{
			IPAddress current = IpRange.Normalize(peer);
			if (trustedProxies == null || trustedProxies.IsEmpty || !trustedProxies.Contains(current))
				return current;

			if (useCfConnectingIp && !string.IsNullOrWhiteSpace(cfConnectingIp) && TryParseForwardedAddress(cfConnectingIp, out IPAddress cf))
				return cf;

			if (xForwardedFor == null)
				return current;
			List<string> entries = new List<string>();
			foreach (string headerValue in xForwardedFor)
			{
				if (headerValue == null)
					continue;
				foreach (string part in headerValue.Split(','))
					entries.Add(part);
			}
			for (int i = entries.Count - 1; i >= 0; i--)
			{
				if (!TryParseForwardedAddress(entries[i], out IPAddress hop))
					return current; // Malformed chain: nothing further left can be trusted.
				current = hop;
				if (!trustedProxies.Contains(hop))
					return hop;
			}
			return current;
		}

		/// <summary>
		/// Parses an address as it may appear in a forwarding header: <c>1.2.3.4</c>, <c>1.2.3.4:5678</c>, <c>::1</c>, <c>[::1]</c>, <c>[::1]:443</c>.
		/// </summary>
		public static bool TryParseForwardedAddress(string s, out IPAddress address)
		{
			address = null;
			if (s == null)
				return false;
			s = s.Trim().Trim('"');
			if (s.Length == 0 || s.Length > 64)
				return false;
			if (s.StartsWith('['))
			{
				int close = s.IndexOf(']');
				if (close < 0)
					return false;
				s = s.Substring(1, close - 1);
			}
			else
			{
				int colon = s.IndexOf(':');
				if (colon >= 0 && colon == s.LastIndexOf(':'))
					s = s.Substring(0, colon); // IPv4 with port
			}
			if (s.Contains('%'))
				return false;
			if (!s.Contains(':') && s.Split('.').Length != 4)
				return false;
			if (!IPAddress.TryParse(s, out address))
				return false;
			address = IpRange.Normalize(address);
			return true;
		}
	}
}
