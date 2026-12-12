using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using TsuzuriMcp;

namespace Tsuzuri.Traffic
{
    /// <summary>
    /// 宛先の見分けの表（2026-12-12。通信の解析）。MAC の先頭からメーカー（IEEE の公開している表）、IP からクラウド・CDN（AWS・Google・Cloudflare が公開しているアドレスの表）、
    /// 名前の終わりから CDN の見当、ホストの名前からサイトのまとまり（ファーストパーティかの見当）。
    /// 表のファイルは Tsuzuri が使うときに取りに行って手元に置く（TrafficData.cs）。ここは読んで引くだけ（画面にも Windows にも頼らない。tools/traffic-check で確かめる）。
    /// </summary>
    public sealed class Lookup
    {
        private readonly Dictionary<string, string> _vendors = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<Block> _blocks = new List<Block>();

        private sealed class Block
        {
            public byte[] Network;
            public int Prefix;
            public string Label;
            /// <summary>同じ長さで重なったときに、細かい名前（AWS の「AMAZON」より CLOUDFRONT など）を先にするための順。</summary>
            public int Rank;
        }

        public int VendorCount
        {
            get { return _vendors.Count; }
        }

        public int RangeCount
        {
            get { return _blocks.Count; }
        }

        /// <summary>IEEE の MA-L の表（oui.csv。「Registry,Assignment,Organization Name,Organization Address」）を読む。</summary>
        public void LoadVendors(string csv)
        {
            if (string.IsNullOrEmpty(csv)) return;
            foreach (var line in csv.Split('\n'))
            {
                var cells = CsvCells(line.TrimEnd('\r'));
                if (cells.Count < 3 || cells[1].Length != 6) continue;
                var key = cells[1].ToUpperInvariant();
                if (!key.All(Uri.IsHexDigit)) continue;
                if (!_vendors.ContainsKey(key)) _vendors[key] = Wire.Outside(Wire.Clean(cells[2], 80));
            }
        }

        private static List<string> CsvCells(string line)
        {
            var cells = new List<string>();
            var builder = new StringBuilder();
            var quoted = false;
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { builder.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else builder.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { cells.Add(builder.ToString().Trim()); builder.Clear(); }
                else builder.Append(c);
            }
            cells.Add(builder.ToString().Trim());
            return cells;
        }

        /// <summary>MAC のメーカー（表に無い・自分で決めた MAC なら空）。</summary>
        public string Vendor(string mac)
        {
            var prefix = IpText.Prefix(mac);
            string vendor;
            return prefix.Length > 0 && _vendors.TryGetValue(prefix, out vendor) ? vendor : string.Empty;
        }

        /// <summary>AWS の ip-ranges.json を読む（ip_prefix・ipv6_prefix と region・service）。</summary>
        public void LoadAws(string json)
        {
            var root = Parse(json);
            if (root == null) return;
            foreach (var key in new[] { "prefixes", "ipv6_prefixes" })
            {
                var list = root.ContainsKey(key) ? root[key] as List<object> : null;
                if (list == null) continue;
                foreach (var item in list.OfType<Dictionary<string, object>>())
                {
                    var range = Str(item, key == "prefixes" ? "ip_prefix" : "ipv6_prefix");
                    var service = Str(item, "service");
                    var region = Str(item, "region");
                    var label = "AWS" + (service.Length > 0 && service != "AMAZON" ? " " + service : string.Empty) + (region.Length > 0 && region != "GLOBAL" ? "（" + region + "）" : string.Empty);
                    Add(range, label, service == "AMAZON" ? 0 : 1);
                }
            }
        }

        /// <summary>Google の表を読む（cloud.json は Google Cloud、goog.json は Google のサービス全体。cloud を先に読むと、細かいほうが勝つ）。</summary>
        public void LoadGoogle(string json, bool cloud)
        {
            var root = Parse(json);
            var list = root != null && root.ContainsKey("prefixes") ? root["prefixes"] as List<object> : null;
            if (list == null) return;
            foreach (var item in list.OfType<Dictionary<string, object>>())
            {
                var range = Str(item, "ipv4Prefix");
                if (range.Length == 0) range = Str(item, "ipv6Prefix");
                var scope = Str(item, "scope");
                Add(range, cloud ? "Google Cloud" + (scope.Length > 0 ? "（" + scope + "）" : string.Empty) : "Google（Google のサービスか Google Cloud）", cloud ? 1 : 0);
            }
        }

        /// <summary>1 行に 1 つの範囲が並んだ表（Cloudflare の ips-v4・ips-v6）。</summary>
        public void LoadLines(string text, string label)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (var line in text.Split('\n')) Add(line.Trim(), label, 1);
        }

        private void Add(string range, string label, int rank)
        {
            if (string.IsNullOrEmpty(range)) return;
            var parts = range.Split('/');
            IPAddress address;
            int prefix;
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out address) || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix)) return;
            var bytes = address.GetAddressBytes();
            if (prefix < 0 || prefix > bytes.Length * 8) return;
            _blocks.Add(new Block { Network = bytes, Prefix = prefix, Label = label, Rank = rank });
        }

        /// <summary>IP のクラウド・CDN（表で一番細かく当たったもの。当たらなければ空）。</summary>
        public string Cloud(IPAddress address)
        {
            if (address == null) return string.Empty;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            var bytes = address.GetAddressBytes();
            Block best = null;
            foreach (var block in _blocks)
            {
                if (block.Network.Length != bytes.Length || !Inside(block, bytes)) continue;
                if (best == null || block.Prefix > best.Prefix || (block.Prefix == best.Prefix && block.Rank > best.Rank)) best = block;
            }
            return best == null ? string.Empty : best.Label;
        }

        private static bool Inside(Block block, byte[] bytes)
        {
            var whole = block.Prefix / 8;
            for (var i = 0; i < whole; i++) if (block.Network[i] != bytes[i]) return false;
            var rest = block.Prefix % 8;
            if (rest == 0) return true;
            var mask = (byte)(0xFF << (8 - rest));
            return (block.Network[whole] & mask) == (bytes[whole] & mask);
        }

        private static readonly string[][] NameHints =
        {
            new[] { "akamaitechnologies.com", "Akamai（CDN）" }, new[] { "akamaiedge.net", "Akamai（CDN）" }, new[] { "akamai.net", "Akamai（CDN）" },
            new[] { "edgekey.net", "Akamai（CDN）" }, new[] { "edgesuite.net", "Akamai（CDN）" }, new[] { "akamaized.net", "Akamai（CDN）" },
            new[] { "cloudfront.net", "Amazon CloudFront（CDN）" }, new[] { "amazonaws.com", "AWS" },
            new[] { "1e100.net", "Google" }, new[] { "googlevideo.com", "Google（YouTube などの動画の配信）" }, new[] { "googleusercontent.com", "Google" },
            new[] { "fastly.net", "Fastly（CDN）" }, new[] { "fastlylb.net", "Fastly（CDN）" },
            new[] { "cloudflare.com", "Cloudflare" }, new[] { "cloudflare.net", "Cloudflare" },
            new[] { "azureedge.net", "Microsoft Azure（CDN）" }, new[] { "azurefd.net", "Microsoft Azure Front Door" }, new[] { "msedge.net", "Microsoft（CDN）" },
            new[] { "trafficmanager.net", "Microsoft Azure" }, new[] { "cloudapp.azure.com", "Microsoft Azure" }, new[] { "windows.net", "Microsoft Azure" },
            new[] { "llnwd.net", "Edgio（CDN）" }, new[] { "llnw.net", "Edgio（CDN）" }, new[] { "cdn77.org", "CDN77（CDN）" },
            new[] { "b-cdn.net", "Bunny（CDN）" }, new[] { "nflxvideo.net", "Netflix の配信" }, new[] { "footprint.net", "Lumen（CDN）" },
        };

        /// <summary>名前（逆引きか、ホストの名前・CNAME）の終わりから CDN・クラウドの見当（当たらなければ空）。</summary>
        public static string NameHint(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            var lower = name.TrimEnd('.').ToLowerInvariant();
            foreach (var hint in NameHints)
                if (lower == hint[0] || lower.EndsWith("." + hint[0], StringComparison.Ordinal)) return hint[1];
            return string.Empty;
        }

        private static readonly HashSet<string> SecondLevels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "co", "ne", "or", "ac", "go", "ed", "gr", "lg", "ad", "com", "net", "org", "gov", "edu", "ltd", "plc", "gob", "nic",
        };

        /// <summary>
        /// ホストの名前のまとまり（www.example.co.jp → example.co.jp）。公開されている接尾辞の表は持たず、
        /// 2 字の国の名前の前が co・ne・or などなら 3 つ、ほかは 2 つで切る見当。IP なら IP のまま。
        /// </summary>
        public static string Site(string host)
        {
            if (string.IsNullOrEmpty(host)) return string.Empty;
            IPAddress parsed;
            if (IPAddress.TryParse(host.Trim('[', ']'), out parsed)) return host;
            var labels = host.TrimEnd('.').ToLowerInvariant().Split('.');
            if (labels.Length <= 2) return string.Join(".", labels);
            var take = labels[labels.Length - 1].Length == 2 && SecondLevels.Contains(labels[labels.Length - 2]) ? 3 : 2;
            return string.Join(".", labels.Skip(Math.Max(0, labels.Length - take)));
        }

        private static Dictionary<string, object> Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return Json.Parse(json) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static string Str(Dictionary<string, object> item, string key)
        {
            object value;
            return item.TryGetValue(key, out value) && value is string ? (string)value : string.Empty;
        }
    }
}
