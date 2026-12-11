using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Timelapse.Security
{
	/// <summary>
	/// An inclusive range of IP addresses of one address family.  Parsed from a single address
	/// (<c>1.2.3.4</c>), a CIDR subnet (<c>10.0.0.0/8</c>, <c>fd00::/8</c>) or an explicit range
	/// (<c>10.0.0.250-10.0.1.5</c>).  Comparisons are done on the full address as an unsigned
	/// integer, so ranges that cross octet boundaries work correctly.
	/// </summary>
	public sealed class IpRange
	{
		/// <summary>True for IPv6 ranges, false for IPv4.</summary>
		public readonly bool IsV6;
		private readonly UInt128 start;
		private readonly UInt128 end;
		/// <summary>The text this range was parsed from (trimmed).</summary>
		public readonly string Text;

		private IpRange(bool isV6, UInt128 start, UInt128 end, string text)
		{
			IsV6 = isV6;
			this.start = start;
			this.end = end;
			Text = text;
		}

		/// <summary>
		/// Parses a range.  Returns false (and null) if the text is not a valid address, subnet or range.
		/// </summary>
		public static bool TryParse(string text, out IpRange range)
		{
			range = null;
			if (string.IsNullOrWhiteSpace(text))
				return false;
			text = text.Trim();
			if (text.Length > 100)
				return false;
			try
			{
				int slash = text.IndexOf('/');
				int dash = text.IndexOf('-');
				if (slash >= 0)
				{
					if (dash >= 0 || slash != text.LastIndexOf('/'))
						return false;
					if (!TryParseAddress(text.Substring(0, slash), out IPAddress addr))
						return false;
					if (!int.TryParse(text.Substring(slash + 1).Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int prefix))
						return false;
					bool v6 = addr.AddressFamily == AddressFamily.InterNetworkV6;
					int bits = v6 ? 128 : 32;
					if (prefix < 0 || prefix > bits)
						return false;
					UInt128 value = ToInteger(addr);
					UInt128 hostMask = prefix == bits ? UInt128.Zero : (UInt128.One << (bits - prefix)) - 1;
					UInt128 netStart = value & ~hostMask;
					if (!v6)
						netStart &= uint.MaxValue;
					range = new IpRange(v6, netStart, netStart | hostMask, text);
					return true;
				}
				else if (dash >= 0)
				{
					if (dash != text.LastIndexOf('-'))
						return false;
					if (!TryParseAddress(text.Substring(0, dash), out IPAddress a) || !TryParseAddress(text.Substring(dash + 1), out IPAddress b))
						return false;
					if (a.AddressFamily != b.AddressFamily)
						return false;
					UInt128 ia = ToInteger(a);
					UInt128 ib = ToInteger(b);
					if (ib < ia)
						(ia, ib) = (ib, ia);
					range = new IpRange(a.AddressFamily == AddressFamily.InterNetworkV6, ia, ib, text);
					return true;
				}
				else
				{
					if (!TryParseAddress(text, out IPAddress addr))
						return false;
					UInt128 v = ToInteger(addr);
					range = new IpRange(addr.AddressFamily == AddressFamily.InterNetworkV6, v, v, text);
					return true;
				}
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// Returns true if the address is inside this range.  IPv4-mapped IPv6 addresses are treated as IPv4.
		/// </summary>
		public bool Contains(IPAddress address)
		{
			if (address == null)
				return false;
			address = Normalize(address);
			bool v6 = address.AddressFamily == AddressFamily.InterNetworkV6;
			if (v6 != IsV6)
				return false;
			UInt128 v = ToInteger(address);
			return v >= start && v <= end;
		}

		/// <summary>
		/// Converts IPv4-mapped IPv6 addresses (<c>::ffff:1.2.3.4</c>) to IPv4 and strips IPv6 scope IDs.
		/// </summary>
		public static IPAddress Normalize(IPAddress address)
		{
			if (address.IsIPv4MappedToIPv6)
				return address.MapToIPv4();
			if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
				return new IPAddress(address.GetAddressBytes());
			return address;
		}

		private static bool TryParseAddress(string s, out IPAddress addr)
		{
			addr = null;
			s = s.Trim();
			if (s.StartsWith('[') && s.EndsWith(']'))
				s = s.Substring(1, s.Length - 2);
			if (s.Length == 0 || s.Contains('%'))
				return false;
			// IPAddress.TryParse accepts odd legacy forms like "1" or "1.2"; require a canonical-looking dotted quad for IPv4.
			if (!s.Contains(':') && s.Split('.').Length != 4)
				return false;
			if (!IPAddress.TryParse(s, out addr))
				return false;
			addr = Normalize(addr);
			return true;
		}

		private static UInt128 ToInteger(IPAddress address)
		{
			byte[] b = address.GetAddressBytes();
			UInt128 v = UInt128.Zero;
			for (int i = 0; i < b.Length; i++)
				v = (v << 8) | b[i];
			return v;
		}

		/// <inheritdoc/>
		public override string ToString() => Text;
	}

	/// <summary>
	/// An immutable list of <see cref="IpRange"/>.  Build it once when settings load, then test addresses cheaply.
	/// </summary>
	public sealed class IpAllowList
	{
		private readonly IpRange[] ranges;
		/// <summary>An empty list (matches nothing).</summary>
		public static readonly IpAllowList Empty = new IpAllowList(Array.Empty<IpRange>());

		private IpAllowList(IpRange[] ranges)
		{
			this.ranges = ranges;
		}

		/// <summary>True if the list contains no ranges.</summary>
		public bool IsEmpty => ranges.Length == 0;

		/// <summary>
		/// Parses a list of ranges.  Each entry may also contain several ranges separated by commas.
		/// Entries that cannot be parsed are reported in <paramref name="invalid"/> and ignored.
		/// </summary>
		public static IpAllowList Parse(IEnumerable<string> entries, out List<string> invalid)
		{
			invalid = new List<string>();
			List<IpRange> list = new List<IpRange>();
			if (entries != null)
			{
				foreach (string entry in entries)
				{
					if (entry == null)
						continue;
					foreach (string part in entry.Split(new char[] { ',', '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
					{
						if (IpRange.TryParse(part, out IpRange r))
							list.Add(r);
						else
							invalid.Add(part);
					}
				}
			}
			return new IpAllowList(list.ToArray());
		}

		/// <summary>Parses a list of ranges, ignoring invalid entries.</summary>
		public static IpAllowList Parse(IEnumerable<string> entries) => Parse(entries, out _);

		/// <summary>Returns true if any range contains the address.</summary>
		public bool Contains(IPAddress address)
		{
			if (address == null)
				return false;
			foreach (IpRange r in ranges)
				if (r.Contains(address))
					return true;
			return false;
		}
	}
}
