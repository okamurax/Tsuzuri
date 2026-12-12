using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TsuzuriMcp;

namespace Tsuzuri.Traffic
{
    /// <summary>LAN の調べで見つけた機器 1 台。</summary>
    public sealed class Device
    {
        public string Ip = string.Empty;
        public string Mac = string.Empty;
        public string Vendor = string.Empty;
        /// <summary>見つけた手がかり（ARP・ping・mDNS・SSDP など）。</summary>
        public SortedSet<string> Found = new SortedSet<string>(StringComparer.Ordinal);
        /// <summary>名前（「DNS name」「mDNS name.local」「NetBIOS …」のように、どこで分かったかを前に付ける）。</summary>
        public List<string> Names = new List<string>();
        /// <summary>機器が名乗った種類・機種（UPnP・WS-Discovery・mDNS の TXT・SNMP）。</summary>
        public List<string> Models = new List<string>();
        /// <summary>mDNS で名乗ったサービス（_ipp._tcp など）。</summary>
        public SortedSet<string> Services = new SortedSet<string>(StringComparer.Ordinal);
        public SortedSet<int> OpenPorts = new SortedSet<int>();
        /// <summary>Web の画面（ポートごとの状態・題・サーバ名・証明書）。</summary>
        public List<string> Web = new List<string>();
        public bool Self;
        public bool Gateway;

        public string Key
        {
            get { return Mac.Length > 0 ? Mac : "ip:" + Ip; }
        }

        public void AddName(string name)
        {
            if (!string.IsNullOrEmpty(name) && !Names.Contains(name)) Names.Add(name);
        }

        public void AddModel(string model)
        {
            if (!string.IsNullOrEmpty(model) && !Models.Contains(model)) Models.Add(model);
        }

        /// <summary>台帳に残す一言（名前と機種の最初のもの）。</summary>
        public string Label
        {
            get
            {
                var parts = new List<string>();
                if (Vendor.Length > 0) parts.Add(Vendor);
                if (Names.Count > 0) parts.Add(Names[0]);
                if (Models.Count > 0) parts.Add(Models[0]);
                return Wire.Clean(string.Join(" / ", parts), 200);
            }
        }
    }

    /// <summary>台帳の 1 台（前に見た機器）。</summary>
    public sealed class LedgerEntry
    {
        public string Key = string.Empty;
        public string Ip = string.Empty;
        public string Mac = string.Empty;
        public string Label = string.Empty;
        public DateTime First;
        public DateTime Last;
        public int Seen;
    }

    /// <summary>台帳と比べて変わったこと 1 つ。</summary>
    public sealed class LedgerChange
    {
        /// <summary>「新しい」「見えなくなった」「IP が変わった」「MAC が変わった」。</summary>
        public string Kind = string.Empty;
        public string Text = string.Empty;
    }

    /// <summary>
    /// ネットワークごとの機器の台帳（2026-12-12。通信の解析）。LAN の調べのたびに、前に見た機器と比べて、新しい・見えなくなった・IP が変わった（同じ MAC）・
    /// 同じ IP で MAC が変わった（IP の重なりか、機器の入れ替え・なりすましの疑い）を出し、見たものを足す。会話をまたいで覚えておく（AI 自身には覚えられない）。
    /// 鍵は MAC（分からなければ「ip:アドレス」）。ファイルの読み書きは呼ぶ側（ここは中身と JSON の形だけ。tools/traffic-check で確かめる）。
    /// </summary>
    public sealed class Ledger
    {
        public string Network = string.Empty;
        public DateTime LastScan;
        public List<LedgerEntry> Entries = new List<LedgerEntry>();

        /// <summary>台帳に持つ機器の数（古く見たものから捨てる）。</summary>
        public const int Max = 2000;

        /// <summary>
        /// 調べの結果と比べて、台帳を新しくする。first・prefix は調べた範囲（範囲の外の機器は「見えなくなった」にしない）。
        /// 初めての調べ（台帳が空）なら、全部を「新しい」にはせず、空の変化を返す。
        /// </summary>
        public List<LedgerChange> Merge(IList<Device> devices, uint first, int prefix, DateTime now)
        {
            var changes = new List<LedgerChange>();
            var firstTime = Entries.Count == 0;
            var byKey = Entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var device in devices)
            {
                var key = device.Key;
                seenKeys.Add(key);
                LedgerEntry entry;
                if (byKey.TryGetValue(key, out entry))
                {
                    if (entry.Ip != device.Ip && device.Ip.Length > 0)
                        changes.Add(new LedgerChange { Kind = "IP が変わった", Text = Describe(device) + "（前は " + entry.Ip + "。最後に見たのは " + When(entry.Last) + "）" });
                }
                else
                {
                    // 同じ IP に、前は別の MAC の機器がいた
                    var before = Entries.FirstOrDefault(e => e.Ip == device.Ip && e.Key != key && e.Mac.Length > 0 && device.Mac.Length > 0 && !seenKeys.Contains(e.Key) && !devices.Any(d => d.Key == e.Key));
                    if (before != null)
                        changes.Add(new LedgerChange { Kind = "MAC が変わった", Text = device.Ip + " の MAC が " + before.Mac + "（" + Or(before.Label) + "。最後に見たのは " + When(before.Last) + "）から " + device.Mac + "（" + Or(device.Label) + "）に替わった" });
                    else if (!firstTime)
                        changes.Add(new LedgerChange { Kind = "新しい", Text = Describe(device) });
                    entry = new LedgerEntry { Key = key, First = now };
                    Entries.Add(entry);
                    byKey[key] = entry;
                }
                entry.Ip = device.Ip;
                entry.Mac = device.Mac;
                if (device.Label.Length > 0) entry.Label = device.Label;
                entry.Last = now;
                entry.Seen++;
            }
            if (!firstTime)
            {
                foreach (var entry in Entries.Where(e => !seenKeys.Contains(e.Key) && e.Last >= LastScan && LastScan != default(DateTime)).ToList())
                {
                    uint number;
                    System.Net.IPAddress parsed;
                    if (!System.Net.IPAddress.TryParse(entry.Ip, out parsed) || !IpText.ToNumber(parsed, out number) || !IpText.Contains(first, prefix, number)) continue;
                    if (changes.Any(c => c.Kind == "MAC が変わった" && c.Text.Contains(entry.Mac))) continue;
                    changes.Add(new LedgerChange { Kind = "見えなくなった", Text = entry.Ip + " " + (entry.Mac.Length > 0 ? entry.Mac + " " : string.Empty) + Or(entry.Label) + "（前の調べ " + When(entry.Last) + " にはいた）" });
                }
            }
            LastScan = now;
            if (Entries.Count > Max) Entries = Entries.OrderByDescending(e => e.Last).Take(Max).ToList();
            return changes;
        }

        private static string Describe(Device device)
        {
            return device.Ip + (device.Mac.Length > 0 ? " " + device.Mac : string.Empty) + (device.Label.Length > 0 ? " " + device.Label : string.Empty);
        }

        private static string Or(string label)
        {
            return string.IsNullOrEmpty(label) ? "名乗りなし" : label;
        }

        public static string When(DateTime time)
        {
            return time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        public string ToJson()
        {
            var list = Entries.Select(e => (object)new Dictionary<string, object>
            {
                { "key", e.Key }, { "ip", e.Ip }, { "mac", e.Mac }, { "label", e.Label },
                { "first", e.First.ToString("o", CultureInfo.InvariantCulture) }, { "last", e.Last.ToString("o", CultureInfo.InvariantCulture) }, { "seen", e.Seen },
            }).ToList();
            return Json.Write(new Dictionary<string, object>
            {
                { "network", Network }, { "lastScan", LastScan == default(DateTime) ? string.Empty : LastScan.ToString("o", CultureInfo.InvariantCulture) }, { "devices", list },
            });
        }

        /// <summary>JSON から読む（読めなければ空の台帳）。</summary>
        public static Ledger FromJson(string json)
        {
            var ledger = new Ledger();
            Dictionary<string, object> root;
            try
            {
                root = string.IsNullOrEmpty(json) ? null : Json.Parse(json) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                root = null;
            }
            if (root == null) return ledger;
            ledger.Network = Str(root, "network");
            ledger.LastScan = Time(Str(root, "lastScan"));
            var devices = root.ContainsKey("devices") ? root["devices"] as List<object> : null;
            if (devices == null) return ledger;
            foreach (var item in devices.OfType<Dictionary<string, object>>())
            {
                var entry = new LedgerEntry { Key = Str(item, "key"), Ip = Str(item, "ip"), Mac = Str(item, "mac"), Label = Str(item, "label"), First = Time(Str(item, "first")), Last = Time(Str(item, "last")) };
                object seen;
                if (item.TryGetValue("seen", out seen) && seen is double) entry.Seen = (int)(double)seen;
                if (entry.Key.Length > 0 && ledger.Entries.All(e => e.Key != entry.Key)) ledger.Entries.Add(entry);
            }
            return ledger;
        }

        private static string Str(Dictionary<string, object> item, string key)
        {
            object value;
            return item.TryGetValue(key, out value) && value is string ? (string)value : string.Empty;
        }

        private static DateTime Time(string text)
        {
            DateTime time;
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out time) ? time : default(DateTime);
        }

        /// <summary>台帳を人の読める表に（新しく見た順）。</summary>
        public string Text(int max)
        {
            if (Entries.Count == 0) return "台帳は空（今のネットワークの台帳には、まだ機器が無い。ゲートウェイの分からないネットワークで、-Subnet で範囲を指して -Lan で調べた分は、その範囲ごとの別の台帳に入っていて、ここには出ない）。";
            var lines = new List<string>
            {
                "台帳「" + Network + "」: " + Entries.Count + " 台（最後の調べ " + (LastScan == default(DateTime) ? "不明" : When(LastScan)) + "。名前・機種は外から届いた文）",
            };
            foreach (var entry in Entries.OrderByDescending(e => e.Last).ThenBy(e => IpText.SortKey(e.Ip)).Take(max))
                lines.Add(entry.Ip + "  " + (entry.Mac.Length > 0 ? entry.Mac : "MAC 不明") + "  " + Or(entry.Label) + "  初めて " + When(entry.First) + "・最後 " + When(entry.Last) + "・" + entry.Seen + " 回");
            if (Entries.Count > max) lines.Add("（ほか " + (Entries.Count - max) + " 台は略した）");
            return string.Join("\n", lines);
        }
    }
}
