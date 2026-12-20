using System;
using System.Net;
using System.Net.Sockets;

namespace NrftwLocal
{
    /// <summary>
    /// T-039 (D-009, phase 1): address filter of the local co-op, with no dependency on the game (testable alone:
    /// tools\tests\test-coopnet.ps1 compiles this file with a small test program).
    ///   - loopback (127.0.0.0/8, ::1): always accepted;
    ///   - RFC 1918 (10/8, 172.16/12, 192.168/16): accepted only if allowLan;
    ///   - any other address (public, link-local 169.254, multicast, non-loopback IPv6...): refused.
    /// Listening: 127.0.0.1 by default; a private address or 0.0.0.0 only if allowLan (the peer filter then
    /// applies to every connection); never a public address.
    /// </summary>
    internal static class CoopNet
    {
        internal enum Kind { Loopback, Private, Other }

        internal static Kind Classify(IPAddress a)
        {
            if (a == null) return Kind.Other;
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (IPAddress.IsLoopback(a)) return Kind.Loopback;
            if (a.AddressFamily != AddressFamily.InterNetwork) return Kind.Other;
            byte[] b = a.GetAddressBytes();
            if (b[0] == 10) return Kind.Private;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return Kind.Private;
            if (b[0] == 192 && b[1] == 168) return Kind.Private;
            return Kind.Other;
        }

        /// <summary>Is this peer (client seen by the relay, or relay seen by the client) acceptable?</summary>
        internal static bool PeerAllowed(IPAddress a, bool allowLan)
        {
            var k = Classify(a);
            return k == Kind.Loopback || (allowLan && k == Kind.Private);
        }

        internal static bool PeerAllowed(EndPoint ep, bool allowLan) => ep is IPEndPoint ip && PeerAllowed(ip.Address, allowLan);

        /// <summary>Listening address of the relay. Returns null (and the reason) if refused.</summary>
        internal static IPAddress ParseBind(string text, bool allowLan, out string why)
        {
            why = null;
            string s = (text ?? "").Trim();
            if (s.Length == 0) s = "127.0.0.1";
            if (!IPAddress.TryParse(s, out IPAddress a)) { why = $"unreadable listening address '{s}' (an IPv4 address is expected)"; return null; }
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (a.AddressFamily != AddressFamily.InterNetwork) { why = $"listening address {a} refused (IPv4 only)"; return null; }
            if (IPAddress.IsLoopback(a)) return a;
            if (!allowLan) { why = $"listening address {a} refused: LocalCoopAllowLan=false (loopback only)"; return null; }
            if (a.Equals(IPAddress.Any)) return a; // 0.0.0.0: only together with the peer filter (allowLan)
            if (Classify(a) == Kind.Private) return a;
            why = $"listening address {a} refused: neither loopback nor RFC 1918 (10/8, 172.16/12, 192.168/16)";
            return null;
        }

        /// <summary>Relay address for a client. Returns null (and the reason) if refused.</summary>
        internal static IPAddress ParseHost(string text, bool allowLan, out string why)
        {
            why = null;
            string s = (text ?? "").Trim();
            if (s.Length == 0) s = "127.0.0.1";
            if (!IPAddress.TryParse(s, out IPAddress a)) { why = $"unreadable host address '{s}' (a literal IPv4 address is expected, not a DNS name)"; return null; }
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (a.AddressFamily != AddressFamily.InterNetwork) { why = $"host address {a} refused (IPv4 only)"; return null; }
            if (PeerAllowed(a, allowLan)) return a;
            why = allowLan
                ? $"host address {a} refused: neither loopback nor RFC 1918"
                : $"host address {a} refused: LocalCoopAllowLan=false (127.0.0.1 only)";
            return null;
        }
    }
}
