using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Xml;

namespace Tsuzuri.Traffic
{
    /// <summary>DNS（mDNS）の答えの 1 件。</summary>
    public sealed class DnsRecord
    {
        public string Name = string.Empty;
        public int Type;
        /// <summary>A・AAAA はアドレス、PTR・CNAME は行き先の名前、SRV は行き先の名前、TXT は「k=v; k=v」。</summary>
        public string Data = string.Empty;
        public int Port;
    }

    /// <summary>NetBIOS の名前の 1 つ（NBSTAT の答え）。</summary>
    public sealed class NetBiosName
    {
        public string Name = string.Empty;
        public int Suffix;
        public bool Group;
    }

    /// <summary>SSDP・WS-Discovery・UPnP の説明から読んだもの。</summary>
    public sealed class Announcement
    {
        public string Kind = string.Empty;
        public Dictionary<string, string> Fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string this[string key]
        {
            get { string value; return Fields.TryGetValue(key, out value) ? value : string.Empty; }
        }
    }

    /// <summary>
    /// 機器に名乗らせる問い合わせの形を組み立てて、答えを読む（2026-12-12。通信の解析）。mDNS（DNS の形）・NetBIOS の名前の一覧（NBSTAT）・SSDP・UPnP の機器の説明・
    /// WS-Discovery・SNMP（v2c の GET）。どれも答えは外から届いたもの: 長さや形がおかしければ、そこで読むのをやめて、読めた分だけ返す（投げない）。
    /// 画面にも Windows にも頼らない（tools/traffic-check で、組み立てた形を読み戻して確かめる）。
    /// </summary>
    public static class Wire
    {
        public const int TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeAaaa = 28, TypeSrv = 33, TypeCname = 5, TypeNbstat = 0x21, TypeAny = 255;

        /// <summary>DNS の問い合わせ（questions は 名前と種類。mDNS へ、5353 でない口から送ると、答えは送った口へ直に返る（RFC 6762 の 6.7））。</summary>
        public static byte[] DnsQuery(ushort id, IEnumerable<KeyValuePair<string, int>> questions)
        {
            var list = questions.ToList();
            var stream = new MemoryStream();
            WriteShort(stream, id);
            WriteShort(stream, 0);              // 問い合わせ・再帰なし
            WriteShort(stream, list.Count);
            WriteShort(stream, 0);
            WriteShort(stream, 0);
            WriteShort(stream, 0);
            foreach (var question in list)
            {
                WriteName(stream, question.Key);
                WriteShort(stream, question.Value);
                WriteShort(stream, 1);          // IN
            }
            return stream.ToArray();
        }

        /// <summary>IPv4 の逆引きの名前（192.168.1.5 → 5.1.168.192.in-addr.arpa）。</summary>
        public static string ReverseName(uint address)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}.{3}.in-addr.arpa", address & 0xFF, (address >> 8) & 0xFF, (address >> 16) & 0xFF, address >> 24);
        }

        /// <summary>逆引きの名前からアドレス（読めなければ 0）。</summary>
        public static uint FromReverseName(string name)
        {
            var parts = (name ?? string.Empty).TrimEnd('.').Split('.');
            if (parts.Length != 6 || !parts[4].Equals("in-addr", StringComparison.OrdinalIgnoreCase) || !parts[5].Equals("arpa", StringComparison.OrdinalIgnoreCase)) return 0;
            uint number = 0;
            for (var i = 3; i >= 0; i--)
            {
                byte part;
                if (!byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out part)) return 0;
                number = (number << 8) | part;
            }
            return number;
        }

        private static void WriteShort(Stream stream, int value)
        {
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        private static void WriteName(Stream stream, string name)
        {
            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                if (bytes.Length == 0 || bytes.Length > 63) throw new ArgumentException("名前の区切りの長さが合わない: " + name);
                stream.WriteByte((byte)bytes.Length);
                stream.Write(bytes, 0, bytes.Length);
            }
            stream.WriteByte(0);
        }

        /// <summary>DNS の答えを読む（答え・権威・追加の全部の段）。答えでない・読めなければ空。</summary>
        public static List<DnsRecord> DnsAnswers(byte[] data, int length)
        {
            var records = new List<DnsRecord>();
            if (data == null || length < 12) return records;
            if ((data[2] & 0x80) == 0) return records;   // 問い合わせ（ほかの機器のもの）
            var questions = Short(data, 4);
            var total = Short(data, 6) + Short(data, 8) + Short(data, 10);
            var at = 12;
            for (var i = 0; i < questions; i++)
            {
                string skipped;
                if (!ReadName(data, length, ref at, out skipped) || at + 4 > length) return records;
                at += 4;
            }
            for (var i = 0; i < total && i < 500; i++)
            {
                string name;
                if (!ReadName(data, length, ref at, out name) || at + 10 > length) return records;
                var type = Short(data, at);
                var size = Short(data, at + 8);
                at += 10;
                if (at + size > length) return records;
                var record = new DnsRecord { Name = name, Type = type };
                var inner = at;
                switch (type)
                {
                    case TypeA:
                        if (size == 4) record.Data = new IPAddress(new[] { data[at], data[at + 1], data[at + 2], data[at + 3] }).ToString();
                        break;
                    case TypeAaaa:
                        if (size == 16)
                        {
                            var bytes = new byte[16];
                            Array.Copy(data, at, bytes, 0, 16);
                            record.Data = new IPAddress(bytes).ToString();
                        }
                        break;
                    case TypePtr:
                    case TypeCname:
                        string target;
                        if (ReadName(data, length, ref inner, out target)) record.Data = target;
                        break;
                    case TypeSrv:
                        if (size >= 7)
                        {
                            record.Port = Short(data, at + 4);
                            inner = at + 6;
                            string host;
                            if (ReadName(data, length, ref inner, out host)) record.Data = host;
                        }
                        break;
                    case TypeTxt:
                        var parts = new List<string>();
                        var end = at + size;
                        while (inner < end)
                        {
                            var count = data[inner++];
                            if (inner + count > end) break;
                            if (count > 0) parts.Add(Encoding.UTF8.GetString(data, inner, count));
                            inner += count;
                        }
                        record.Data = string.Join("; ", parts);
                        break;
                }
                at += size;
                if (record.Data.Length > 0) records.Add(record);
            }
            return records;
        }

        /// <summary>DNS の形の問い合わせ（mDNS・LLMNR。答えではないもの）の、尋ねている名前。答えなら空。</summary>
        public static List<string> DnsQuestions(byte[] data, int length)
        {
            var names = new List<string>();
            if (data == null || length < 12 || (data[2] & 0x80) != 0) return names;
            var count = Short(data, 4);
            var at = 12;
            for (var i = 0; i < count && i < 50; i++)
            {
                string name;
                if (!ReadName(data, length, ref at, out name) || at + 4 > length) break;
                at += 4;
                if (name.Length > 0) names.Add(Clean(name, 100));
            }
            return names;
        }

        private static int Short(byte[] data, int at)
        {
            return (data[at] << 8) | data[at + 1];
        }

        /// <summary>DNS の名前を読む（縮めた書き方（指し先）も。指し先を辿るのは 20 回まで）。</summary>
        private static bool ReadName(byte[] data, int length, ref int at, out string name)
        {
            var labels = new List<string>();
            var position = at;
            var jumped = false;
            var hops = 0;
            name = string.Empty;
            while (true)
            {
                if (position >= length) return false;
                var count = data[position];
                if (count == 0)
                {
                    position++;
                    break;
                }
                if ((count & 0xC0) == 0xC0)
                {
                    if (position + 1 >= length || ++hops > 20) return false;
                    var target = ((count & 0x3F) << 8) | data[position + 1];
                    if (!jumped) at = position + 2;
                    jumped = true;
                    position = target;
                    continue;
                }
                if ((count & 0xC0) != 0 || position + 1 + count > length) return false;
                labels.Add(Encoding.UTF8.GetString(data, position + 1, count));
                position += 1 + count;
                if (labels.Count > 128) return false;
            }
            if (!jumped) at = position;
            name = string.Join(".", labels);
            return true;
        }

        // ---- NetBIOS ----

        /// <summary>NetBIOS の名前の一覧を尋ねる形（NBSTAT。名前「*」）。UDP の 137 へ、機器ごとに直に送る。</summary>
        public static byte[] NetBiosStatusQuery(ushort id)
        {
            var stream = new MemoryStream();
            WriteShort(stream, id);
            WriteShort(stream, 0);
            WriteShort(stream, 1);
            WriteShort(stream, 0);
            WriteShort(stream, 0);
            WriteShort(stream, 0);
            stream.WriteByte(32);
            var raw = new byte[16];
            raw[0] = (byte)'*';
            foreach (var b in raw)
            {
                stream.WriteByte((byte)('A' + (b >> 4)));
                stream.WriteByte((byte)('A' + (b & 0x0F)));
            }
            stream.WriteByte(0);
            WriteShort(stream, TypeNbstat);
            WriteShort(stream, 1);
            return stream.ToArray();
        }

        /// <summary>NBSTAT の答えを読む（名前の一覧と、答えに入っている MAC）。</summary>
        public static List<NetBiosName> NetBiosStatus(byte[] data, int length, out string mac)
        {
            mac = string.Empty;
            var names = new List<NetBiosName>();
            if (data == null || length < 12 || (data[2] & 0x80) == 0 || Short(data, 6) < 1) return names;
            var at = 12;
            string skipped;
            if (!ReadName(data, length, ref at, out skipped) || at + 10 > length) return names;
            if (Short(data, at) != TypeNbstat) return names;
            var size = Short(data, at + 8);
            at += 10;
            var end = Math.Min(length, at + size);
            if (at >= end) return names;
            var count = data[at++];
            for (var i = 0; i < count; i++)
            {
                if (at + 18 > end) return names;
                var name = Encoding.ASCII.GetString(data, at, 15).TrimEnd(' ', '\0');
                var suffix = data[at + 15];
                var flags = Short(data, at + 16);
                names.Add(new NetBiosName { Name = new string(name.Where(c => c >= 0x20 && c < 0x7F).ToArray()), Suffix = suffix, Group = (flags & 0x8000) != 0 });
                at += 18;
            }
            if (at + 6 <= end)
            {
                var bytes = new byte[6];
                Array.Copy(data, at, bytes, 0, 6);
                mac = IpText.Mac(bytes);
            }
            return names;
        }

        /// <summary>
        /// NetBIOS の名前の一覧を、人の読める一言に（コンピュータ名・ワークグループかドメイン・役割）。
        /// ログオンしている人の名前（印 0x03 の、コンピュータ名と違うもの）は渡さない（機器を見分けるのに要らない人の名前）。
        /// </summary>
        public static string NetBiosSummary(List<NetBiosName> names)
        {
            if (names == null || names.Count == 0) return string.Empty;
            var computer = names.FirstOrDefault(n => n.Suffix == 0x00 && !n.Group);
            var group = names.FirstOrDefault(n => n.Suffix == 0x00 && n.Group);
            var roles = new List<string>();
            if (names.Any(n => n.Suffix == 0x20 && !n.Group)) roles.Add("ファイル共有");
            if (names.Any(n => n.Suffix == 0x1C && n.Group)) roles.Add("ドメインコントローラ");
            if (names.Any(n => n.Suffix == 0x1B && !n.Group)) roles.Add("ドメインのマスターブラウザ");
            var text = computer != null ? computer.Name : string.Empty;
            if (group != null) text += (text.Length > 0 ? " " : string.Empty) + "（ワークグループかドメイン " + group.Name + "）";
            if (roles.Count > 0) text += " " + string.Join("・", roles);
            return text.Trim();
        }

        // ---- SSDP・UPnP ----

        public static byte[] SsdpSearch()
        {
            return Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: ssdp:all\r\nUSER-AGENT: Tsuzuri/1 UPnP/1.1\r\n\r\n");
        }

        /// <summary>SSDP の答え・知らせ（HTTP の形の頭だけ）を読む。Kind は「答え」「知らせ」（NOTIFY）「問い合わせ」（ほかの機器の M-SEARCH）。読めなければ null。</summary>
        public static Announcement Ssdp(byte[] data, int length)
        {
            if (data == null || length < 10) return null;
            var text = Encoding.UTF8.GetString(data, 0, Math.Min(length, 8192));
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            var first = lines[0].Trim();
            string kind;
            if (first.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase)) kind = "答え";
            else if (first.StartsWith("NOTIFY", StringComparison.OrdinalIgnoreCase)) kind = "知らせ";
            else if (first.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase)) kind = "問い合わせ";
            else return null;
            var found = new Announcement { Kind = kind };
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0) break;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                found.Fields[line.Substring(0, colon).Trim()] = Clean(line.Substring(colon + 1).Trim(), 300);
            }
            return found;
        }

        /// <summary>
        /// UPnP の機器の説明（LOCATION の XML）から、一番上の機器の名前・メーカー・型番などを読む。
        /// DTD は読まない（外の XML）。読めなければ null。
        /// </summary>
        public static Announcement UpnpDescription(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            var wanted = new[] { "friendlyName", "manufacturer", "modelName", "modelNumber", "modelDescription", "deviceType", "presentationURL" };
            var found = new Announcement { Kind = "UPnP" };
            try
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersInDocument = 512 * 1024 };
                using (var reader = XmlReader.Create(new StringReader(xml), settings))
                {
                    var depthOfDevice = -1;
                    reader.Read();
                    while (!reader.EOF)
                    {
                        // ReadElementContentAsString は次の部品まで進めるので、そのときは Read しない（続く部品を読み飛ばさない）
                        if (reader.NodeType == XmlNodeType.Element && depthOfDevice >= 0 && reader.Depth == depthOfDevice + 1 && wanted.Contains(reader.LocalName) && !found.Fields.ContainsKey(reader.LocalName))
                        {
                            var name = reader.LocalName;
                            var value = reader.ReadElementContentAsString();
                            if (value.Trim().Length > 0) found.Fields[name] = Clean(value.Trim(), 200);
                            continue;
                        }
                        if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "device" && depthOfDevice < 0) depthOfDevice = reader.Depth;
                        reader.Read();
                    }
                }
            }
            catch (XmlException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            return found.Fields.Count > 0 ? found : null;
        }

        // ---- WS-Discovery ----

        public static byte[] WsdProbe(Guid id)
        {
            var text = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                       "<soap:Envelope xmlns:soap=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:wsa=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" xmlns:wsd=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\">" +
                       "<soap:Header><wsa:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</wsa:To><wsa:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</wsa:Action>" +
                       "<wsa:MessageID>urn:uuid:" + id.ToString("D") + "</wsa:MessageID></soap:Header><soap:Body><wsd:Probe/></soap:Body></soap:Envelope>";
            return Encoding.UTF8.GetBytes(text);
        }

        /// <summary>WS-Discovery の答え・知らせ（ProbeMatches・Hello・Bye）。Kind は「答え」「知らせ」「去る」「問い合わせ」。読めなければ null。</summary>
        public static Announcement Wsd(byte[] data, int length)
        {
            if (data == null || length < 20) return null;
            var found = new Announcement();
            try
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersInDocument = 256 * 1024 };
                using (var reader = XmlReader.Create(new MemoryStream(data, 0, length), settings))
                {
                    reader.Read();
                    while (!reader.EOF)
                    {
                        if (reader.NodeType == XmlNodeType.Element)
                        {
                            var name = reader.LocalName;
                            if (name == "Types" || name == "Scopes" || name == "XAddrs" || name == "Address")
                            {
                                // ReadElementContentAsString は次の部品まで進めるので、Read しない
                                var value = reader.ReadElementContentAsString().Trim();
                                if (value.Length > 0 && !found.Fields.ContainsKey(name)) found.Fields[name] = Clean(value, 600);
                                continue;
                            }
                            if (name == "ProbeMatch") found.Kind = "答え";
                            else if (name == "Hello") found.Kind = "知らせ";
                            else if (name == "Bye") found.Kind = "去る";
                            else if (name == "Probe" && found.Kind.Length == 0) found.Kind = "問い合わせ";
                        }
                        reader.Read();
                    }
                }
            }
            catch (XmlException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            return found.Kind.Length > 0 ? found : null;
        }

        /// <summary>WS-Discovery の種類と範囲から、人の読める一言（「プリンタ」「カメラ（ONVIF） 名前 …」など）。</summary>
        public static string WsdSummary(Announcement found)
        {
            if (found == null) return string.Empty;
            var types = found["Types"];
            var words = new List<string>();
            if (types.IndexOf("PrintDevice", StringComparison.OrdinalIgnoreCase) >= 0 || types.IndexOf("PrinterServiceType", StringComparison.OrdinalIgnoreCase) >= 0) words.Add("プリンタ");
            if (types.IndexOf("ScanDevice", StringComparison.OrdinalIgnoreCase) >= 0 || types.IndexOf("ScannerServiceType", StringComparison.OrdinalIgnoreCase) >= 0) words.Add("スキャナ");
            if (types.IndexOf("NetworkVideoTransmitter", StringComparison.OrdinalIgnoreCase) >= 0) words.Add("カメラ（ONVIF）");
            if (types.IndexOf("Computer", StringComparison.Ordinal) >= 0) words.Add("コンピュータ");
            foreach (var scope in found["Scopes"].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var key in new[] { "/name/", "/hardware/", "/location/" })
                {
                    var at = scope.IndexOf(key, StringComparison.OrdinalIgnoreCase);
                    if (at < 0 || !scope.StartsWith("onvif://", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = Uri.UnescapeDataString(scope.Substring(at + key.Length));
                    words.Add((key == "/name/" ? "名前 " : key == "/hardware/" ? "型番 " : "場所 ") + Clean(value, 80));
                }
            }
            if (words.Count == 0 && types.Length > 0) words.Add("種類 " + Clean(types, 120));
            return string.Join(" ", words.Distinct());
        }

        // ---- SNMP（v2c の GET。利用者の判断: AI がはっきり付けたときだけ、community は public だけ）----

        public static readonly string[] SnmpOids = { "1.3.6.1.2.1.1.1.0", "1.3.6.1.2.1.1.5.0", "1.3.6.1.2.1.1.2.0", "1.3.6.1.2.1.1.6.0" };

        public static readonly string[] SnmpNames = { "sysDescr", "sysName", "sysObjectID", "sysLocation" };

        public static byte[] SnmpGet(int requestId, string community, IEnumerable<string> oids)
        {
            var binds = new List<byte[]>();
            foreach (var oid in oids) binds.Add(Ber(0x30, Concat(Ber(0x06, OidBytes(oid)), new byte[] { 0x05, 0x00 })));
            var pdu = Ber(0xA0, Concat(Ber(0x02, IntBytes(requestId)), Ber(0x02, new byte[] { 0 }), Ber(0x02, new byte[] { 0 }), Ber(0x30, Concat(binds.ToArray()))));
            return Ber(0x30, Concat(Ber(0x02, new byte[] { 1 }), Ber(0x04, Encoding.ASCII.GetBytes(community)), pdu));
        }

        /// <summary>SNMP の答え（GetResponse）から、OID → 値（字・OID）。読めない・答えでなければ空。</summary>
        public static Dictionary<string, string> SnmpValues(byte[] data, int length, int requestId)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var at = 0;
                int end;
                if (!Enter(data, length, ref at, 0x30, out end)) return values;
                Skip(data, end, ref at);                 // 版
                Skip(data, end, ref at);                 // community
                int pduEnd;
                if (!Enter(data, end, ref at, 0xA2, out pduEnd)) return values;
                int idEnd;
                if (!Enter(data, pduEnd, ref at, 0x02, out idEnd)) return values;
                long id = 0;
                for (var i = at; i < idEnd; i++) id = (id << 8) | data[i];
                if (id != requestId) return values;
                at = idEnd;
                Skip(data, pduEnd, ref at);              // error-status
                Skip(data, pduEnd, ref at);              // error-index
                int listEnd;
                if (!Enter(data, pduEnd, ref at, 0x30, out listEnd)) return values;
                while (at < listEnd)
                {
                    int bindEnd;
                    if (!Enter(data, listEnd, ref at, 0x30, out bindEnd)) break;
                    int oidEnd;
                    if (!Enter(data, bindEnd, ref at, 0x06, out oidEnd)) break;
                    var oid = OidText(data, at, oidEnd);
                    at = oidEnd;
                    if (at >= bindEnd) break;
                    var tag = data[at];
                    int valueEnd;
                    if (!Enter(data, bindEnd, ref at, tag, out valueEnd)) break;
                    string value = null;
                    if (tag == 0x04) value = Clean(Encoding.UTF8.GetString(data, at, valueEnd - at), 300);
                    else if (tag == 0x06) value = OidText(data, at, valueEnd);
                    if (!string.IsNullOrEmpty(value)) values[oid] = value;
                    at = bindEnd;
                }
            }
            catch (IndexOutOfRangeException)
            {
            }
            return values;
        }

        private static bool Enter(byte[] data, int limit, ref int at, byte tag, out int end)
        {
            end = at;
            if (at + 2 > limit || data[at] != tag) return false;
            at++;
            int size = data[at++];
            if ((size & 0x80) != 0)
            {
                var count = size & 0x7F;
                if (count == 0 || count > 3 || at + count > limit) return false;
                size = 0;
                for (var i = 0; i < count; i++) size = (size << 8) | data[at++];
            }
            end = at + size;
            return end <= limit;
        }

        private static void Skip(byte[] data, int limit, ref int at)
        {
            int end;
            if (at < limit && Enter(data, limit, ref at, data[at], out end)) at = end;
            else at = limit;
        }

        private static byte[] Ber(byte tag, byte[] content)
        {
            var stream = new MemoryStream();
            stream.WriteByte(tag);
            if (content.Length < 0x80) stream.WriteByte((byte)content.Length);
            else if (content.Length < 0x100) { stream.WriteByte(0x81); stream.WriteByte((byte)content.Length); }
            else { stream.WriteByte(0x82); stream.WriteByte((byte)(content.Length >> 8)); stream.WriteByte((byte)content.Length); }
            stream.Write(content, 0, content.Length);
            return stream.ToArray();
        }

        private static byte[] Concat(params byte[][] parts)
        {
            return parts.SelectMany(p => p).ToArray();
        }

        private static byte[] IntBytes(int value)
        {
            var bytes = new List<byte>();
            var v = (uint)value;
            do { bytes.Insert(0, (byte)v); v >>= 8; } while (v != 0);
            if ((bytes[0] & 0x80) != 0) bytes.Insert(0, 0);
            return bytes.ToArray();
        }

        private static byte[] OidBytes(string oid)
        {
            var parts = oid.Split('.').Select(p => uint.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            var bytes = new List<byte> { (byte)(parts[0] * 40 + parts[1]) };
            foreach (var part in parts.Skip(2))
            {
                var chunk = new List<byte>();
                var v = part;
                chunk.Insert(0, (byte)(v & 0x7F));
                v >>= 7;
                while (v != 0) { chunk.Insert(0, (byte)(0x80 | (v & 0x7F))); v >>= 7; }
                bytes.AddRange(chunk);
            }
            return bytes.ToArray();
        }

        private static string OidText(byte[] data, int at, int end)
        {
            if (at >= end) return string.Empty;
            var parts = new List<string> { (data[at] / 40).ToString(CultureInfo.InvariantCulture), (data[at] % 40).ToString(CultureInfo.InvariantCulture) };
            ulong value = 0;
            for (var i = at + 1; i < end; i++)
            {
                value = (value << 7) | (uint)(data[i] & 0x7F);
                if ((data[i] & 0x80) == 0)
                {
                    parts.Add(value.ToString(CultureInfo.InvariantCulture));
                    value = 0;
                }
            }
            return string.Join(".", parts);
        }

        // ---- HTTP の頭と題 ----

        /// <summary>HTTP の答えの頭（状態の行・ヘッダー）と、本文の &lt;title&gt;。字の符号は、Content-Type か meta の charset（読めなければ UTF-8）。</summary>
        public static Announcement HttpHead(byte[] data, int length)
        {
            if (data == null || length < 12) return null;
            var split = IndexOf(data, length, new byte[] { 13, 10, 13, 10 });
            var headEnd = split < 0 ? length : split;
            var head = Encoding.ASCII.GetString(data, 0, Math.Min(headEnd, 16384));
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (!lines[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase)) return null;
            var found = new Announcement { Kind = "HTTP" };
            var status = lines[0].Split(new[] { ' ' }, 3);
            if (status.Length >= 2) found.Fields["status"] = status[1];
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) found.Fields[line.Substring(0, colon).Trim()] = Clean(line.Substring(colon + 1).Trim(), 300);
            }
            if (split < 0) return found;
            var bodyStart = split + 4;
            var body = Decode(data, bodyStart, length - bodyStart, found["Content-Type"]);
            var meta = System.Text.RegularExpressions.Regex.Match(body, "<meta[^>]+charset=[\"']?([A-Za-z0-9_\\-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (meta.Success && found["Content-Type"].IndexOf("charset", StringComparison.OrdinalIgnoreCase) < 0) body = Decode(data, bodyStart, length - bodyStart, "charset=" + meta.Groups[1].Value);
            var title = System.Text.RegularExpressions.Regex.Match(body, "<title[^>]*>(.*?)</title>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
            if (title.Success) found.Fields["title"] = Clean(WebUtilityDecode(title.Groups[1].Value), 120);
            return found;
        }

        private static string WebUtilityDecode(string text)
        {
            return WebUtility.HtmlDecode(text ?? string.Empty);
        }

        private static string Decode(byte[] data, int at, int count, string contentType)
        {
            if (count <= 0) return string.Empty;
            var match = System.Text.RegularExpressions.Regex.Match(contentType ?? string.Empty, "charset=\"?([A-Za-z0-9_\\-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            Encoding encoding = Encoding.UTF8;
            if (match.Success)
            {
                try
                {
                    encoding = Encoding.GetEncoding(match.Groups[1].Value);
                }
                catch (ArgumentException)
                {
                }
                catch (NotSupportedException)
                {
                }
            }
            return encoding.GetString(data, at, count);
        }

        private static int IndexOf(byte[] data, int length, byte[] pattern)
        {
            for (var i = 0; i + pattern.Length <= length; i++)
            {
                var same = true;
                for (var j = 0; j < pattern.Length && same; j++) same = data[i + j] == pattern[j];
                if (same) return i;
            }
            return -1;
        }

        /// <summary>外から届いた字を 1 行に（制御文字・改行を空白に。長ければ切る）。</summary>
        /// <summary>
        /// つないだときに機器が先に送ってくる文字（SSH・Telnet・FTP・SMTP のあいさつ）を 1 行に。Telnet の取り決め（IAC で始まる並び）は飛ばす。
        /// 初めの 2 行まで、160 字まで。読める字が無ければ空。
        /// </summary>
        public static string Banner(byte[] data, int length)
        {
            if (data == null) return string.Empty;
            length = Math.Min(length, data.Length);
            var bytes = new List<byte>(length);
            for (var i = 0; i < length; i++)
            {
                var b = data[i];
                if (b != 255)
                {
                    bytes.Add(b);
                    continue;
                }
                if (i + 1 >= length) break;
                var command = data[i + 1];
                if (command == 255)
                {
                    i++;
                    continue;
                }
                if (command >= 251 && command <= 254)
                {
                    i += 2;
                    continue;
                }
                if (command == 250)
                {
                    // SB … IAC SE まで
                    var j = i + 2;
                    while (j + 1 < length && !(data[j] == 255 && data[j + 1] == 240)) j++;
                    i = j + 1;
                    continue;
                }
                i++;
            }
            var text = Encoding.UTF8.GetString(bytes.ToArray());
            var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => Clean(l, 160)).Where(l => l.Length > 0 && l.Any(char.IsLetterOrDigit)).Take(2).ToList();
            return Clean(string.Join(" / ", lines), 160);
        }

        /// <summary>
        /// 外から届いた文（機器の名乗り・あいさつ・題・取り込んだ表のポートの名前など）の【】を [] に替える。
        /// 答えの中で【】は Tsuzuri の印（【利用者・Claude のメモ: …】【このパソコン】など）にだけ使い、機器がそれを真似できないように。
        /// </summary>
        public static string Outside(string text)
        {
            return string.IsNullOrEmpty(text) ? string.Empty : text.Replace('【', '[').Replace('】', ']');
        }

        public static string Clean(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var builder = new StringBuilder(text.Length);
            foreach (var c in text) builder.Append(char.IsControl(c) ? ' ' : c);
            var line = System.Text.RegularExpressions.Regex.Replace(builder.ToString(), " {2,}", " ").Trim();
            return line.Length > max ? line.Substring(0, max) + "…" : line;
        }
    }
}
