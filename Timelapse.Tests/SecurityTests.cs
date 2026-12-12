using System.Net;
using Timelapse.Security;
using Xunit;

namespace Timelapse.Tests
{
	public class IpRangeTests
	{
		private static bool In(string range, string ip)
		{
			Assert.True(IpRange.TryParse(range, out IpRange r), "parse " + range);
			return r.Contains(IPAddress.Parse(ip));
		}

		[Theory]
		[InlineData("192.168.1.0/24", "192.168.1.77", true)]
		[InlineData("192.168.1.0/24", "192.168.2.1", false)]
		[InlineData("10.0.0.5", "10.0.0.5", true)]
		[InlineData("10.0.0.5", "10.0.0.6", false)]
		// A range whose ends differ in more than the last byte (BPUtil's IPAddressRange gets this wrong).
		[InlineData("10.0.0.5-10.0.1.3", "10.0.0.200", true)]
		[InlineData("10.0.0.5-10.0.1.3", "10.0.1.4", false)]
		[InlineData("10.0.0.5-10.0.1.3", "10.0.0.4", false)]
		[InlineData("2001:db8::/32", "2001:db8:ffff::1", true)]
		[InlineData("2001:db8::/32", "2001:db9::1", false)]
		[InlineData("0.0.0.0/0", "8.8.8.8", true)]
		[InlineData("10.0.0.9-10.0.0.1", "10.0.0.5", true)] // reversed ends are accepted
		// IPv4-mapped IPv6 peers (dual-stack sockets) must match IPv4 rules.
		[InlineData("127.0.0.0/8", "::ffff:127.0.0.1", true)]
		[InlineData("192.168.1.0/24", "::ffff:192.168.1.9", true)]
		public void Contains(string range, string ip, bool expected) => Assert.Equal(expected, In(range, ip));

		[Theory]
		[InlineData("")]
		[InlineData("not an ip")]
		[InlineData("10.0.0.0/33")]
		[InlineData("10.0.0.0/-1")]
		[InlineData("10.0.0.1-::1")]
		[InlineData("1.2.3.4 5.6.7.8")]
		public void RejectsInvalid(string text) => Assert.False(IpRange.TryParse(text, out _));

		[Fact]
		public void AllowListReportsInvalidEntries()
		{
			IpAllowList list = IpAllowList.Parse(new[] { "10.0.0.0/8", "bogus", "::1" }, out List<string> invalid);
			Assert.Equal(new[] { "bogus" }, invalid);
			Assert.True(list.Contains(IPAddress.Parse("10.9.9.9")));
			Assert.True(list.Contains(IPAddress.IPv6Loopback));
			Assert.False(list.Contains(IPAddress.Parse("11.0.0.1")));
		}
	}

	public class ClientAddressTests
	{
		private static readonly IpAllowList Proxies = IpAllowList.Parse(new[] { "127.0.0.1", "10.0.0.0/8" });
		private static IPAddress Resolve(string peer, string xff, string cf = null, bool useCf = false)
			=> ClientAddress.Resolve(IPAddress.Parse(peer), xff == null ? null : new[] { xff }, cf, Proxies, useCf);

		[Fact]
		public void UntrustedPeerIgnoresHeaders()
			=> Assert.Equal(IPAddress.Parse("203.0.113.9"), Resolve("203.0.113.9", "1.1.1.1", "2.2.2.2", true));

		[Fact]
		public void TrustedPeerUsesRightmostUntrustedHop()
			// The client prepended a fake "6.6.6.6"; only the hop appended by our proxy counts.
			=> Assert.Equal(IPAddress.Parse("198.51.100.7"), Resolve("127.0.0.1", "6.6.6.6, 198.51.100.7"));

		[Fact]
		public void SkipsChainedTrustedProxies()
			=> Assert.Equal(IPAddress.Parse("198.51.100.7"), Resolve("127.0.0.1", "6.6.6.6, 198.51.100.7, 10.1.2.3"));

		[Fact]
		public void MalformedHopStopsAtLastGoodAddress()
			=> Assert.Equal(IPAddress.Parse("10.1.2.3"), Resolve("127.0.0.1", "198.51.100.7, garbage, 10.1.2.3"));

		[Fact]
		public void MultipleHeaderLinesAreConcatenated()
			=> Assert.Equal(IPAddress.Parse("198.51.100.8"),
				ClientAddress.Resolve(IPAddress.Loopback, new[] { "6.6.6.6", "198.51.100.8" }, null, Proxies, false));

		[Fact]
		public void CfConnectingIpOnlyWhenEnabled()
		{
			Assert.Equal(IPAddress.Parse("192.0.2.4"), Resolve("127.0.0.1", "198.51.100.7", "192.0.2.4", true));
			Assert.Equal(IPAddress.Parse("198.51.100.7"), Resolve("127.0.0.1", "198.51.100.7", "192.0.2.4", false));
		}

		[Theory]
		[InlineData("1.2.3.4:5678", "1.2.3.4")]
		[InlineData("[2001:db8::1]:443", "2001:db8::1")]
		[InlineData(" 2001:db8::2 ", "2001:db8::2")]
		public void ParsesForwardedForms(string text, string expected)
		{
			Assert.True(ClientAddress.TryParseForwardedAddress(text, out IPAddress a));
			Assert.Equal(IPAddress.Parse(expected), a);
		}
	}

	public class PasswordHasherTests
	{
		[Fact]
		public void HashAndVerify()
		{
			string h = PasswordHasher.Hash("correct horse battery staple");
			Assert.True(PasswordHasher.Verify("correct horse battery staple", h));
			Assert.False(PasswordHasher.Verify("correct horse battery stapler", h));
			Assert.NotEqual(h, PasswordHasher.Hash("correct horse battery staple")); // salted
		}

		[Theory]
		[InlineData(null)]
		[InlineData("")]
		[InlineData("plaintext-password")]
		[InlineData("pbkdf2-sha256$1$AAAA$AAAA")]
		public void MalformedStoredHashNeverVerifies(string stored) => Assert.False(PasswordHasher.Verify("plaintext-password", stored));

		[Fact]
		public void RandomPasswordsAreLongAndDistinct()
		{
			string a = PasswordHasher.GenerateRandomPassword(), b = PasswordHasher.GenerateRandomPassword();
			Assert.True(a.Length >= 16);
			Assert.NotEqual(a, b);
		}
	}

	public class AdminHttpsRedirectTests
	{
		private static readonly System.Net.IPEndPoint Local = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("192.168.1.20"), 44458);

		[Theory]
		[InlineData("timelapse.example.com:44458", "https://timelapse.example.com:44458/")]
		[InlineData("Timelapse.Example.com", "https://timelapse.example.com:44458/")]
		[InlineData("10.0.0.5:44458", "https://10.0.0.5:44458/")]
		[InlineData("[2001:db8::1]:44458", "https://[2001:db8::1]:44458/")]
		[InlineData("[fe80::1%25eth0]:44458", "https://[fe80::1]:44458/")]   // zone ID dropped
		[InlineData(null, "https://192.168.1.20:44458/")]
		[InlineData("", "https://192.168.1.20:44458/")]
		[InlineData("evil.com/x", "https://192.168.1.20:44458/")]
		[InlineData("evil.com@good.com", "https://192.168.1.20:44458/")]
		[InlineData("evil.com\\@good.com", "https://192.168.1.20:44458/")]
		[InlineData("good.com:44458/@evil.com", "https://192.168.1.20:44458/")]
		[InlineData("good.com:abc", "https://192.168.1.20:44458/")]
		[InlineData("-bad.com", "https://192.168.1.20:44458/")]
		[InlineData("[::1]junk", "https://192.168.1.20:44458/")]
		public void RedirectTarget(string host, string expected) => Assert.Equal(expected, Timelapse.Web.AdminServer.HttpsRedirectUrl(host, Local));

		[Fact]
		public void FallbackUsesTheConnectedAddressAndPort()
		{
			Assert.Equal("https://[2001:db8::2]/", Timelapse.Web.AdminServer.HttpsRedirectUrl(null, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("2001:db8::2"), 443)));
			Assert.Equal("https://10.1.2.3:8443/", Timelapse.Web.AdminServer.HttpsRedirectUrl(null, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("::ffff:10.1.2.3"), 8443)));
		}
	}
}
