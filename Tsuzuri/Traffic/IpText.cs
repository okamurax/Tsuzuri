using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace Tsuzuri.Traffic
{
    /// <summary>
    /// 通信の解析（2026-12-12。net.ps1）で使う、アドレスの扱い。IPv4 の範囲（CIDR）・プライベートか・MAC の書き方と見分け。
    /// 画面にも Windows にも頼らない（tools/traffic-check で確かめる）。
    /// </summary>
    public static class IpText
    {
        /// <summary>一度に洗い出してよいアドレスの数（/22 まで。利用者と決めた歯止め。送る量を抑える）。</summary>
        public const int ScanMax = 1024;

        /// <summary>IPv4 を 32 ビットの数に（IPv4 でなければ false）。</summary>
        public static bool ToNumber(IPAddress address, out uint number)
        {
            number = 0;
            if (address == null) return false;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            var bytes = address.GetAddressBytes();
            number = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            return true;
        }

        public static IPAddress FromNumber(uint number)
        {
            return new IPAddress(new[] { (byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number });
        }

        /// <summary>
        /// 点で 4 つに分けた 10 進の数（0〜255）だけを IPv4 として読む。0 を前に付けた欄も 10 進で読む
        /// （IPAddress.TryParse は「192.168.001.010」を 8 進として 192.168.1.8 と読む。機器の表には 0 で埋めて出すものがある。2026-12-12 の見直し）。
        /// </summary>
        public static bool Strict(string text, out uint number)
        {
            number = 0;
            var parts = (text ?? string.Empty).Trim().Split('.');
            if (parts.Length != 4) return false;
            foreach (var part in parts)
            {
                int value;
                if (part.Length == 0 || part.Length > 3 || !part.All(c => c >= '0' && c <= '9')
                    || !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value) || value > 255) return false;
                number = (number << 8) | (uint)value;
            }
            return true;
        }

        /// <summary>「192.168.1.0/24」（か 1 つのアドレス）を読む。読めなければ false。</summary>
        public static bool ParseRange(string text, out uint first, out int prefix)
        {
            first = 0;
            prefix = 32;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Trim().Split('/');
            if (parts.Length > 2) return false;
            // 「10」「10.1」のような短い書き方と、8 進の読み方は受けない（取り違えやすい）
            if (!Strict(parts[0], out first)) return false;
            if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix < 0 || prefix > 32)) return false;
            first &= Mask(prefix);
            return true;
        }

        public static uint Mask(int prefix)
        {
            return prefix <= 0 ? 0u : prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);
        }

        /// <summary>サブネットマスクから長さ（255.255.255.0 → 24）。続いていないマスクは -1。</summary>
        public static int PrefixOf(IPAddress mask)
        {
            uint number;
            if (!ToNumber(mask, out number)) return -1;
            var prefix = 0;
            while (prefix < 32 && (number & (0x80000000u >> prefix)) != 0) prefix++;
            return Mask(prefix) == number ? prefix : -1;
        }

        /// <summary>範囲の中の、機器に使えるアドレス（/31・/32 以外は、網の番号と全部あての番号を除く）。</summary>
        public static List<uint> Hosts(uint first, int prefix)
        {
            var count = prefix >= 32 ? 1L : 1L << (32 - prefix);
            var list = new List<uint>();
            for (long i = 0; i < count; i++)
            {
                if (prefix < 31 && (i == 0 || i == count - 1)) continue;
                list.Add((uint)(first + i));
            }
            return list;
        }

        public static long Size(int prefix)
        {
            return prefix >= 32 ? 1L : 1L << (32 - prefix);
        }

        public static bool Contains(uint first, int prefix, uint address)
        {
            return (address & Mask(prefix)) == first;
        }

        /// <summary>プライベート（10/8・172.16/12・192.168/16）か、リンクローカル（169.254/16）の IPv4 か。洗い出しはこの中だけ。</summary>
        public static bool IsPrivate(uint number)
        {
            return (number & 0xFF000000u) == 0x0A000000u
                   || (number & 0xFFF00000u) == 0xAC100000u
                   || (number & 0xFFFF0000u) == 0xC0A80000u
                   || (number & 0xFFFF0000u) == 0xA9FE0000u;
        }

        /// <summary>範囲がまるごとプライベート・リンクローカルの中か。</summary>
        public static bool RangeIsPrivate(uint first, int prefix)
        {
            var last = (uint)(first + Size(prefix) - 1);
            foreach (var block in new[] { new { F = 0x0A000000u, P = 8 }, new { F = 0xAC100000u, P = 12 }, new { F = 0xC0A80000u, P = 16 }, new { F = 0xA9FE0000u, P = 16 } })
                if (Contains(block.F, block.P, first) && Contains(block.F, block.P, last)) return true;
            return false;
        }

        /// <summary>アドレスの性質（宛先の見分けで使う。当てはまらなければ空）。</summary>
        public static string Kind(IPAddress address)
        {
            if (address == null) return string.Empty;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return "このパソコンの中（ループバック）";
            uint number;
            if (ToNumber(address, out number))
            {
                if ((number & 0xFFFF0000u) == 0xA9FE0000u) return "リンクローカル（DHCP から取れなかった機器のことが多い）";
                if (IsPrivate(number)) return "プライベートアドレス（社内・家の中）";
                if ((number & 0xFFC00000u) == 0x64400000u) return "CGNAT の共有アドレス（プロバイダの中）";
                if ((number & 0xF0000000u) == 0xE0000000u) return "マルチキャスト";
                return string.Empty;
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal) return "IPv6 のリンクローカル";
                var b = address.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC) return "IPv6 のユニークローカル（社内・家の中）";
                if (address.IsIPv6Multicast) return "マルチキャスト";
            }
            return string.Empty;
        }

        /// <summary>MAC を「aa:bb:cc:dd:ee:ff」に。6 バイトでなければ空。</summary>
        public static string Mac(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 6) return string.Empty;
            if (bytes.Take(6).All(b => b == 0)) return string.Empty;
            return string.Join(":", bytes.Take(6).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        /// <summary>「aa-bb-cc-dd-ee-ff」「AABB.CCDD.EEFF」なども「aa:bb:cc:dd:ee:ff」に。読めなければ空。</summary>
        public static string NormalizeMac(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var hex = new string(text.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
            if (hex.Length != 12) return string.Empty;
            var bytes = new byte[6];
            for (var i = 0; i < 6; i++) bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return Mac(bytes);
        }

        /// <summary>
        /// 自分で決めた MAC（先頭のバイトの下から 2 ビット目が 1）か。スマホ・パソコンの「プライベートアドレス」（Wi-Fi ごとにでたらめに作る）や
        /// 仮想マシンのことが多く、メーカーは引けない。
        /// </summary>
        public static bool IsLocalMac(string mac)
        {
            var normal = NormalizeMac(mac);
            if (normal.Length == 0) return false;
            var first = byte.Parse(normal.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return (first & 0x02) != 0;
        }

        /// <summary>MAC の先頭 3 バイト（メーカー表を引く鍵。「AABBCC」）。</summary>
        public static string Prefix(string mac)
        {
            var normal = NormalizeMac(mac);
            return normal.Length == 0 ? string.Empty : normal.Replace(":", string.Empty).Substring(0, 6).ToUpperInvariant();
        }

        /// <summary>並べるための鍵（IPv4 は数の順、ほかはあと）。</summary>
        public static long SortKey(string address)
        {
            IPAddress parsed;
            uint number;
            if (IPAddress.TryParse(address ?? string.Empty, out parsed) && ToNumber(parsed, out number)) return number;
            return long.MaxValue;
        }

        public static string Text(uint number)
        {
            return FromNumber(number).ToString();
        }
    }
}
