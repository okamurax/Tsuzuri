using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuri.Traffic;

// 通信の解析（Tsuzuri/Traffic/。2026-12-12）の確かめ。本物のネットワークには送らない:
// 機器の答えは手で組んだパケットを読ませ、受け口（TrafficHub）は偽のアダプタ・表・逆引き・ブラウザの記録・ターミナルのつながりで動かす。
internal static class Program
{
    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok) Console.WriteLine("OK  " + name);
        else
        {
            _failed++;
            Console.WriteLine("NG  " + name + (detail != null ? "\n    " + detail.Replace("\n", "\n    ") : string.Empty));
        }
    }

    private static int Main()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Addresses();
        Dns();
        NetBios();
        SsdpAndUpnp();
        WsDiscovery();
        Snmp();
        Http();
        Tables();
        LedgerChanges();
        Connections();
        Browser();
        Listening();
        Hub();
        Console.WriteLine(_failed == 0 ? "全部 OK" : _failed + " 個 NG");
        return _failed == 0 ? 0 : 1;
    }

    private static uint Ip(string text)
    {
        uint number;
        IpText.ToNumber(IPAddress.Parse(text), out number);
        return number;
    }

    // ---- アドレス ----

    private static void Addresses()
    {
        uint first;
        int prefix;
        Check("範囲: 192.168.1.77/24 は 192.168.1.0/24", IpText.ParseRange("192.168.1.77/24", out first, out prefix) && IpText.Text(first) == "192.168.1.0" && prefix == 24);
        Check("範囲: 短い書き方（10/8）は受けない", !IpText.ParseRange("10/8", out first, out prefix));
        Check("範囲: /33 は受けない", !IpText.ParseRange("1.2.3.4/33", out first, out prefix));
        Check("範囲: 1 つのアドレスは /32", IpText.ParseRange("10.1.2.3", out first, out prefix) && prefix == 32);
        Check("機器のアドレス: /24 は 254・/31 は 2・/32 は 1", IpText.Hosts(Ip("10.0.0.0"), 24).Count == 254 && IpText.Hosts(Ip("10.0.0.0"), 31).Count == 2 && IpText.Hosts(Ip("10.0.0.5"), 32).Count == 1);
        Check("プライベート: 192.168.0.0/16・172.16.0.0/12・169.254.1.0/24 は中", IpText.RangeIsPrivate(Ip("192.168.0.0"), 16) && IpText.RangeIsPrivate(Ip("172.16.0.0"), 12) && IpText.RangeIsPrivate(Ip("169.254.1.0"), 24));
        Check("プライベート: 172.15.0.0/24・8.8.8.0/24・10.0.0.0/7 は外", !IpText.RangeIsPrivate(Ip("172.15.0.0"), 24) && !IpText.RangeIsPrivate(Ip("8.8.8.0"), 24) && !IpText.RangeIsPrivate(Ip("10.0.0.0"), 7));
        Check("マスク: 255.255.255.0 は 24・続いていないものは -1", IpText.PrefixOf(IPAddress.Parse("255.255.255.0")) == 24 && IpText.PrefixOf(IPAddress.Parse("255.0.255.0")) == -1);
        Check("MAC: 書き方をそろえる", IpText.NormalizeMac("AA-BB-CC-DD-EE-0F") == "aa:bb:cc:dd:ee:0f" && IpText.NormalizeMac("aabb.ccdd.ee0f") == "aa:bb:cc:dd:ee:0f" && IpText.NormalizeMac("xx") == string.Empty);
        Check("MAC: 自分で決めた MAC（スマホのプライベートアドレスなど）を見分ける", IpText.IsLocalMac("da:a1:19:00:00:01") && !IpText.IsLocalMac("00:1a:2b:00:00:01"));
        Check("MAC: 先頭 3 バイト", IpText.Prefix("00:1a:2b:11:22:33") == "001A2B");
        Check("アドレスの性質", IpText.Kind(IPAddress.Parse("192.168.3.4")).Contains("プライベート") && IpText.Kind(IPAddress.Parse("100.64.1.1")).Contains("CGNAT") && IpText.Kind(IPAddress.Parse("203.0.113.5")) == string.Empty
                                && IpText.Kind(IPAddress.Parse("fe80::1")).Contains("リンクローカル") && IpText.Kind(IPAddress.Parse("::ffff:10.1.1.1")).Contains("プライベート"));
    }

    // ---- DNS（mDNS）----

    private sealed class Packet
    {
        private readonly List<byte> _bytes = new List<byte>();
        public readonly Dictionary<string, int> Names = new Dictionary<string, int>();

        public int Length { get { return _bytes.Count; } }

        public Packet Short(int value) { _bytes.Add((byte)(value >> 8)); _bytes.Add((byte)value); return this; }
        public Packet Int(int value) { Short(value >> 16); Short(value & 0xFFFF); return this; }
        public Packet Bytes(params byte[] bytes) { _bytes.AddRange(bytes); return this; }

        /// <summary>名前（前に書いた名前の後ろの部分は、指し先で縮める）。</summary>
        public Packet Name(string name)
        {
            var labels = name.Split('.');
            for (var i = 0; i < labels.Length; i++)
            {
                var rest = string.Join(".", labels.Skip(i));
                int at;
                if (Names.TryGetValue(rest, out at)) { Short(0xC000 | at); return this; }
                Names[rest] = _bytes.Count;
                var bytes = Encoding.UTF8.GetBytes(labels[i]);
                _bytes.Add((byte)bytes.Length);
                _bytes.AddRange(bytes);
            }
            _bytes.Add(0);
            return this;
        }

        public Packet Record(string name, int type, Action<Packet> data)
        {
            Name(name).Short(type).Short(1).Int(120);
            var at = _bytes.Count;
            Short(0);
            data(this);
            var size = _bytes.Count - at - 2;
            _bytes[at] = (byte)(size >> 8);
            _bytes[at + 1] = (byte)size;
            return this;
        }

        public byte[] ToArray() { return _bytes.ToArray(); }
    }

    private static byte[] MdnsAnswer()
    {
        var p = new Packet().Short(0).Short(0x8400).Short(0).Short(2).Short(0).Short(2);
        p.Record("_ipp._tcp.local", Wire.TypePtr, x => x.Name("Office Printer._ipp._tcp.local"));
        p.Record("Office Printer._ipp._tcp.local", Wire.TypeSrv, x => x.Short(0).Short(0).Short(631).Name("printer-3f.local"));
        p.Record("Office Printer._ipp._tcp.local", Wire.TypeTxt, x => { x.Bytes(12).Bytes(Encoding.ASCII.GetBytes("ty=Brother X")); x.Bytes(4).Bytes(Encoding.ASCII.GetBytes("rp=a")); });
        p.Record("printer-3f.local", Wire.TypeA, x => x.Bytes(192, 168, 1, 20));
        return p.ToArray();
    }

    private static void Dns()
    {
        var query = Wire.DnsQuery(7, new[] { new KeyValuePair<string, int>("_services._dns-sd._udp.local", Wire.TypePtr), new KeyValuePair<string, int>(Wire.ReverseName(Ip("192.168.1.20")), Wire.TypePtr) });
        var asked = Wire.DnsQuestions(query, query.Length);
        Check("DNS: 組んだ問い合わせを読み戻せる", asked.SequenceEqual(new[] { "_services._dns-sd._udp.local", "20.1.168.192.in-addr.arpa" }), string.Join(",", asked));
        Check("DNS: 問い合わせは答えとして読まない", Wire.DnsAnswers(query, query.Length).Count == 0);
        Check("DNS: 逆引きの名前とアドレスを行き来できる", Wire.FromReverseName(Wire.ReverseName(Ip("10.2.3.4"))) == Ip("10.2.3.4") && Wire.FromReverseName("x.in-addr.arpa") == 0);
        var answer = MdnsAnswer();
        var records = Wire.DnsAnswers(answer, answer.Length);
        Check("DNS: 縮めた名前の答え（PTR・SRV・TXT・A）を読める", records.Count == 4
              && records[0].Type == Wire.TypePtr && records[0].Data == "Office Printer._ipp._tcp.local"
              && records[1].Type == Wire.TypeSrv && records[1].Data == "printer-3f.local" && records[1].Port == 631
              && records[2].Data == "ty=Brother X; rp=a" && records[3].Data == "192.168.1.20" && records[3].Name == "printer-3f.local",
              string.Join("\n", records.Select(r => r.Type + " " + r.Name + " " + r.Data)));
        Check("DNS: 答えは問い合わせとして読まない", Wire.DnsQuestions(answer, answer.Length).Count == 0);
        Check("DNS: TXT から機種だけを抜く", Scanner.ModelOf("ty=Brother X; rp=a; md=Chromecast") == "ty=Brother X md=Chromecast");
        Check("DNS: サービスの名前", Scanner.ServiceOf("Office Printer._ipp._tcp.local") == "_ipp._tcp");
        // 指し先が自分を指し続ける・途中で切れたパケット
        var loop = new Packet().Short(0).Short(0x8400).Short(0).Short(1).Short(0).Short(0).Short(0xC00C).Short(1).Short(1).Int(1).Short(4).Bytes(1, 2, 3, 4).ToArray();
        Check("DNS: 指し先が回り続ける名前で止まらない・投げない", Wire.DnsAnswers(loop, loop.Length).Count == 0);
        var cut = answer.Take(answer.Length - 7).ToArray();
        var partial = Wire.DnsAnswers(cut, cut.Length);
        Check("DNS: 途中で切れた答えは、読めた所まで", partial.Count == 3, partial.Count.ToString());
        var random = new Random(3);
        var survived = true;
        for (var i = 0; i < 2000; i++)
        {
            var bytes = new byte[random.Next(0, 80)];
            random.NextBytes(bytes);
            if (bytes.Length > 2) bytes[2] |= 0x80;
            try
            {
                Wire.DnsAnswers(bytes, bytes.Length);
                Wire.DnsQuestions(bytes, bytes.Length);
                string mac;
                Wire.NetBiosStatus(bytes, bytes.Length, out mac);
                Wire.SnmpValues(bytes, bytes.Length, 1);
                Wire.Ssdp(bytes, bytes.Length);
                Wire.Wsd(bytes, bytes.Length);
                Wire.HttpHead(bytes, bytes.Length);
            }
            catch (Exception ex)
            {
                survived = false;
                Console.WriteLine("    " + ex.GetType().Name + " " + ex.Message);
                break;
            }
        }
        Check("でたらめなパケットを 2000 個読ませても投げない（DNS・NetBIOS・SNMP・SSDP・WS-Discovery・HTTP）", survived);
    }

    // ---- NetBIOS ----

    private static void NetBios()
    {
        var query = Wire.NetBiosStatusQuery(9);
        Check("NetBIOS: 問い合わせは 50 バイトで、名前は「*」を符号にしたもの", query.Length == 50 && query[12] == 32 && query[13] == (byte)'C' && query[14] == (byte)'K' && query[15] == (byte)'A');
        var p = new Packet().Short(9).Short(0x8400).Short(0).Short(1).Short(0).Short(0);
        p.Bytes(query.Skip(12).Take(34).ToArray()).Short(Wire.TypeNbstat).Short(1).Int(0);
        var names = new[] { Tuple.Create("PC01", 0x00, false), Tuple.Create("WORKGROUP", 0x00, true), Tuple.Create("PC01", 0x20, false), Tuple.Create("TARO", 0x03, false) };
        var data = new List<byte> { (byte)names.Length };
        foreach (var name in names)
        {
            data.AddRange(Encoding.ASCII.GetBytes(name.Item1.PadRight(15)));
            data.Add((byte)name.Item2);
            data.Add((byte)(name.Item3 ? 0x84 : 0x04));
            data.Add(0);
        }
        data.AddRange(new byte[] { 0x00, 0x1a, 0x2b, 0x01, 0x02, 0x03 });
        p.Short(data.Count).Bytes(data.ToArray());
        var bytes = p.ToArray();
        string mac;
        var read = Wire.NetBiosStatus(bytes, bytes.Length, out mac);
        var summary = Wire.NetBiosSummary(read);
        Check("NetBIOS: 名前の一覧と MAC を読む", read.Count == 4 && mac == "00:1a:2b:01:02:03", mac);
        Check("NetBIOS: コンピュータ名・ワークグループ・ファイル共有を一言に", summary.StartsWith("PC01") && summary.Contains("WORKGROUP") && summary.Contains("ファイル共有"), summary);
        Check("NetBIOS: ログオンしている人の名前（0x03）は出さない", !summary.Contains("TARO"), summary);
    }

    // ---- SSDP・UPnP ----

    private static void SsdpAndUpnp()
    {
        var text = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: http://192.168.1.1:5000/rootDesc.xml\r\nSERVER: Linux/3.4 UPnP/1.0 MiniUPnPd/1.9\r\nST: upnp:rootdevice\r\nUSN: uuid:x::upnp:rootdevice\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(text);
        var found = Wire.Ssdp(bytes, bytes.Length);
        Check("SSDP: 答えの頭を読む（名前の大小は問わない）", found != null && found.Kind == "答え" && found["location"] == "http://192.168.1.1:5000/rootDesc.xml" && found["Server"].Contains("MiniUPnPd"));
        var notify = Encoding.ASCII.GetBytes("NOTIFY * HTTP/1.1\r\nNT: urn:schemas-upnp-org:device:MediaServer:1\r\nNTS: ssdp:byebye\r\n\r\n");
        Check("SSDP: 知らせ（NOTIFY）を見分ける", Wire.Ssdp(notify, notify.Length).Kind == "知らせ");
        Check("SSDP: 説明を取りに行くのは、答えた機器そのものの http だけ",
              Scanner.LocationOf("http://192.168.1.1:5000/a.xml", IPAddress.Parse("192.168.1.1")) && !Scanner.LocationOf("http://192.168.1.9/a.xml", IPAddress.Parse("192.168.1.1"))
              && !Scanner.LocationOf("https://192.168.1.1/a.xml", IPAddress.Parse("192.168.1.1")) && !Scanner.LocationOf("http://evil.example.com/a.xml", IPAddress.Parse("192.168.1.1")));
        var xml = "<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\"><specVersion><major>1</major></specVersion><device><deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>" +
                  "<friendlyName>Office Router</friendlyName><manufacturer>Example Corp</manufacturer><modelName>XR-100</modelName><modelNumber>2</modelNumber>" +
                  "<deviceList><device><friendlyName>WAN Device</friendlyName><manufacturer>Other</manufacturer></device></deviceList></device></root>";
        var upnp = Wire.UpnpDescription(xml);
        Check("UPnP: 一番上の機器の名前・メーカー・型番（中の機器のものは取らない）", upnp != null && upnp["friendlyName"] == "Office Router" && upnp["manufacturer"] == "Example Corp" && upnp["modelName"] == "XR-100", upnp == null ? "null" : string.Join(",", upnp.Fields));
        var dtd = "<?xml version=\"1.0\"?><!DOCTYPE root [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><root><device><friendlyName>&x;</friendlyName></device></root>";
        Check("UPnP: DTD のある XML は読まない", Wire.UpnpDescription(dtd) == null);
    }

    // ---- WS-Discovery ----

    private static void WsDiscovery()
    {
        var probe = Wire.WsdProbe(Guid.Parse("11111111-2222-3333-4444-555555555555"));
        var asked = Wire.Wsd(probe, probe.Length);
        Check("WS-Discovery: 組んだ問い合わせは「問い合わせ」と読める", asked != null && asked.Kind == "問い合わせ");
        var match = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:d=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\" xmlns:a=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" xmlns:dn=\"http://www.onvif.org/ver10/network/wsdl\">" +
                    "<s:Body><d:ProbeMatches><d:ProbeMatch><a:EndpointReference><a:Address>urn:uuid:abc</a:Address></a:EndpointReference><d:Types>dn:NetworkVideoTransmitter</d:Types>" +
                    "<d:Scopes>onvif://www.onvif.org/type/video_encoder onvif://www.onvif.org/name/Entrance%20Cam onvif://www.onvif.org/hardware/IPC-100</d:Scopes><d:XAddrs>http://192.168.1.30/onvif/device_service</d:XAddrs></d:ProbeMatch></d:ProbeMatches></s:Body></s:Envelope>";
        var bytes = Encoding.UTF8.GetBytes(match);
        var found = Wire.Wsd(bytes, bytes.Length);
        var summary = Wire.WsdSummary(found);
        Check("WS-Discovery: カメラ（ONVIF）の名前と型番", found != null && found.Kind == "答え" && summary.Contains("カメラ（ONVIF）") && summary.Contains("名前 Entrance Cam") && summary.Contains("型番 IPC-100"), summary);
        var bye = Encoding.UTF8.GetBytes("<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:d=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\"><s:Body><d:Bye><d:Types>wprt:PrintDeviceType</d:Types></d:Bye></s:Body></s:Envelope>");
        var left = Wire.Wsd(bye, bye.Length);
        Check("WS-Discovery: 去る知らせとプリンタ", left != null && left.Kind == "去る" && Wire.WsdSummary(left).Contains("プリンタ"));
    }

    // ---- SNMP ----

    private static byte[] Ber(byte tag, params byte[][] parts)
    {
        var content = parts.SelectMany(p => p).ToArray();
        var head = content.Length < 0x80 ? new[] { tag, (byte)content.Length } : new[] { tag, (byte)0x81, (byte)content.Length };
        return head.Concat(content).ToArray();
    }

    private static byte[] Oid(params byte[] bytes)
    {
        return Ber(0x06, bytes);
    }

    private static void Snmp()
    {
        var request = Wire.SnmpGet(0x5453, "public", Wire.SnmpOids);
        Check("SNMP: 頼みは v2c・community public・GetRequest", request[0] == 0x30 && request.Skip(2).Take(3).SequenceEqual(new byte[] { 0x02, 0x01, 0x01 }) && Encoding.ASCII.GetString(request).Contains("public") && request.Contains((byte)0xA0));
        var descr = Encoding.UTF8.GetBytes("Example Switch XS-24 version 1.2");
        var bind1 = Ber(0x30, Oid(0x2B, 6, 1, 2, 1, 1, 1, 0), Ber(0x04, descr));
        var bind2 = Ber(0x30, Oid(0x2B, 6, 1, 2, 1, 1, 5, 0), Ber(0x04, Encoding.ASCII.GetBytes("sw-3f")));
        var bind3 = Ber(0x30, Oid(0x2B, 6, 1, 2, 1, 1, 2, 0), Oid(0x2B, 6, 1, 4, 1, 0x82, 0x37, 1));
        var bind4 = Ber(0x30, Oid(0x2B, 6, 1, 2, 1, 1, 6, 0), new byte[] { 0x80, 0x00 });
        var pdu = Ber(0xA2, Ber(0x02, new byte[] { 0x54, 0x53 }), Ber(0x02, new byte[] { 0 }), Ber(0x02, new byte[] { 0 }), Ber(0x30, bind1, bind2, bind3, bind4));
        var message = Ber(0x30, Ber(0x02, new byte[] { 1 }), Ber(0x04, Encoding.ASCII.GetBytes("public")), pdu);
        var values = Wire.SnmpValues(message, message.Length, 0x5453);
        Check("SNMP: 答えの sysDescr・sysName・sysObjectID を読む（無い値は飛ばす）", values.Count == 3 && values["1.3.6.1.2.1.1.1.0"] == "Example Switch XS-24 version 1.2" && values["1.3.6.1.2.1.1.5.0"] == "sw-3f" && values["1.3.6.1.2.1.1.2.0"] == "1.3.6.1.4.1.311.1",
              string.Join(",", values.Select(v => v.Key + "=" + v.Value)));
        Check("SNMP: 番号の違う答えは読まない", Wire.SnmpValues(message, message.Length, 1).Count == 0);
        Check("SNMP: 途中で切れた答えで投げない", Wire.SnmpValues(message, message.Length - 9, 0x5453) != null);
    }

    // ---- HTTP ----

    private static void Http()
    {
        var sjis = Encoding.GetEncoding("shift_jis");
        var body = sjis.GetBytes("<html><head><meta charset=\"Shift_JIS\"><title>ルーターの設定 &amp; 状態</title></head></html>");
        var head = Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nServer: httpd\r\nWWW-Authenticate: Basic realm=\"x\"\r\nContent-Type: text/html\r\n\r\n");
        var bytes = head.Concat(body).ToArray();
        var found = Wire.HttpHead(bytes, bytes.Length);
        Check("HTTP: 状態・サーバ名と、meta の charset で読んだ題", found != null && found["status"] == "401" && found["Server"] == "httpd" && found["title"] == "ルーターの設定 & 状態", found == null ? "null" : found["title"]);
        Check("外から届いた字は 1 行にして切る", Wire.Clean("a\r\nb\tc\u0007d" + new string('x', 50), 10) == "a b c dxxx…");
    }

    // ---- 表 ----

    private static Lookup MakeLookup()
    {
        var lookup = new Lookup();
        lookup.LoadVendors("Registry,Assignment,Organization Name,Organization Address\nMA-L,001A2B,\"Ayecom Technology Co., Ltd.\",\"No. 1 Example Rd\"\r\nMA-L,0050C2,IEEE Registration Authority,x\n");
        lookup.LoadAws("{\"syncToken\":\"1\",\"prefixes\":[{\"ip_prefix\":\"13.32.0.0/15\",\"region\":\"GLOBAL\",\"service\":\"AMAZON\"},{\"ip_prefix\":\"13.32.0.0/15\",\"region\":\"GLOBAL\",\"service\":\"CLOUDFRONT\"}," +
                       "{\"ip_prefix\":\"3.5.140.0/22\",\"region\":\"ap-northeast-2\",\"service\":\"EC2\"},{\"ip_prefix\":\"3.5.0.0/16\",\"region\":\"us-east-1\",\"service\":\"AMAZON\"}]," +
                       "\"ipv6_prefixes\":[{\"ipv6_prefix\":\"2600:9000::/28\",\"region\":\"GLOBAL\",\"service\":\"CLOUDFRONT\"}]}");
        lookup.LoadGoogle("{\"prefixes\":[{\"ipv4Prefix\":\"34.1.208.0/20\",\"service\":\"Google Cloud\",\"scope\":\"africa-south1\"}]}", true);
        lookup.LoadGoogle("{\"prefixes\":[{\"ipv4Prefix\":\"34.0.0.0/9\"},{\"ipv4Prefix\":\"8.8.8.0/24\"},{\"ipv6Prefix\":\"2001:4860::/32\"}]}", false);
        lookup.LoadLines("173.245.48.0/20\n203.0.113.0/24\n\nnot-a-range\n", "Cloudflare");
        return lookup;
    }

    private static void Tables()
    {
        var lookup = MakeLookup();
        Check("メーカー表: 引用符の中のカンマも読む", lookup.Vendor("00:1A:2B:44:55:66") == "Ayecom Technology Co., Ltd." && lookup.Vendor("00:50:c2:00:00:01") == "IEEE Registration Authority" && lookup.Vendor("02:00:00:00:00:01") == string.Empty);
        Check("AWS: 同じ範囲なら AMAZON より CLOUDFRONT", lookup.Cloud(IPAddress.Parse("13.33.1.1")) == "AWS CLOUDFRONT", lookup.Cloud(IPAddress.Parse("13.33.1.1")));
        Check("AWS: 細かい範囲が勝つ（region も付く）", lookup.Cloud(IPAddress.Parse("3.5.141.9")) == "AWS EC2（ap-northeast-2）" && lookup.Cloud(IPAddress.Parse("3.5.1.1")) == "AWS（us-east-1）", lookup.Cloud(IPAddress.Parse("3.5.141.9")));
        Check("AWS: IPv6", lookup.Cloud(IPAddress.Parse("2600:9000:1234::1")) == "AWS CLOUDFRONT");
        Check("Google: Cloud の細かい範囲と、サービス全体の範囲", lookup.Cloud(IPAddress.Parse("34.1.210.1")) == "Google Cloud（africa-south1）" && lookup.Cloud(IPAddress.Parse("8.8.8.8")).StartsWith("Google（"));
        Check("Cloudflare と、どれにも当たらないアドレス", lookup.Cloud(IPAddress.Parse("173.245.50.1")) == "Cloudflare" && lookup.Cloud(IPAddress.Parse("198.51.100.1")) == string.Empty && lookup.Cloud(IPAddress.Parse("::ffff:203.0.113.9")) == "Cloudflare");
        Check("名前から CDN の見当", Lookup.NameHint("a23-1-2-3.deploy.static.akamaitechnologies.com.").StartsWith("Akamai") && Lookup.NameHint("server-1-2-3-4.nrt57.r.cloudfront.net").Contains("CloudFront")
                                     && Lookup.NameHint("akamaitechnologies.com.example.org") == string.Empty && Lookup.NameHint("notcloudfront.net") == string.Empty);
        Check("サイトのまとまり", Lookup.Site("www.example.co.jp") == "example.co.jp" && Lookup.Site("a.b.example.com") == "example.com" && Lookup.Site("203.0.113.5") == "203.0.113.5" && Lookup.Site("localhost") == "localhost");
    }

    // ---- 台帳 ----

    private static Device D(string ip, string mac, string name = null)
    {
        var device = new Device { Ip = ip, Mac = mac };
        if (name != null) device.AddName(name);
        return device;
    }

    private static void LedgerChanges()
    {
        var ledger = new Ledger { Network = "192.168.1.0/24" };
        var range = Ip("192.168.1.0");
        var day1 = new DateTime(2026, 12, 1, 10, 0, 0);
        var first = ledger.Merge(new[] { D("192.168.1.10", "00:00:00:00:00:0a", "NAS"), D("192.168.1.11", "00:00:00:00:00:0b", "PC"), D("192.168.1.12", "00:00:00:00:00:0c") }, range, 24, day1);
        Check("台帳: 初めての調べは、変化を出さずに入れるだけ", first.Count == 0 && ledger.Entries.Count == 3);
        var day2 = day1.AddDays(1);
        var second = ledger.Merge(new[] { D("192.168.1.20", "00:00:00:00:00:0a", "NAS"), D("192.168.1.12", "00:00:00:00:00:0c"), D("192.168.1.30", "00:00:00:00:00:0d", "新しい PC") }, range, 24, day2);
        var kinds = second.Select(c => c.Kind).OrderBy(k => k).ToList();
        Check("台帳: IP が変わった・新しい・見えなくなった", kinds.SequenceEqual(new[] { "IP が変わった", "新しい", "見えなくなった" }.OrderBy(k => k)), string.Join("\n", second.Select(c => c.Kind + ": " + c.Text)));
        Check("台帳: 見えなくなった機器は、前の調べの時刻を添える", second.Any(c => c.Kind == "見えなくなった" && c.Text.Contains("192.168.1.11") && c.Text.Contains("2026-12-01 10:00")));
        var day3 = day2.AddDays(1);
        var third = ledger.Merge(new[] { D("192.168.1.20", "00:00:00:00:00:0a"), D("192.168.1.12", "00:00:00:00:00:0e", "替わった機器"), D("192.168.1.30", "00:00:00:00:00:0d") }, range, 24, day3);
        Check("台帳: 同じ IP で MAC が変わった（前の機器は「見えなくなった」に二重に出さない）", third.Count == 1 && third[0].Kind == "MAC が変わった" && third[0].Text.Contains("00:00:00:00:00:0c") && third[0].Text.Contains("00:00:00:00:00:0e"),
              string.Join("\n", third.Select(c => c.Kind + ": " + c.Text)));
        var other = ledger.Merge(new[] { D("192.168.1.20", "00:00:00:00:00:0a"), D("192.168.1.12", "00:00:00:00:00:0e"), D("192.168.1.30", "00:00:00:00:00:0d") }, Ip("192.168.1.0"), 28, day3.AddHours(1));
        Check("台帳: 調べた範囲の外の機器は、見えなくなったにしない", !other.Any(c => c.Text.Contains("192.168.1.20") || c.Text.Contains("192.168.1.30")), string.Join("\n", other.Select(c => c.Kind + ": " + c.Text)));
        var back = Ledger.FromJson(ledger.ToJson());
        Check("台帳: JSON で書いて読み戻せる", back.Network == ledger.Network && back.Entries.Count == ledger.Entries.Count && back.LastScan == ledger.LastScan
                                           && back.Entries.All(e => ledger.Entries.Any(x => x.Key == e.Key && x.Ip == e.Ip && x.Label == e.Label && x.First == e.First && x.Last == e.Last && x.Seen == e.Seen)));
        Check("台帳: 壊れた JSON は空の台帳", Ledger.FromJson("{x").Entries.Count == 0 && Ledger.FromJson(null).Entries.Count == 0);
        Check("台帳: 表にする", ledger.Text(10).Contains("192.168.1.20") && new Ledger().Text(10).Contains("空"));
    }

    // ---- ターミナルのつながり ----

    private static void Connections()
    {
        var tracker = new ConnTracker();
        var t0 = new DateTime(2026, 12, 12, 9, 0, 0);
        tracker.Observe(new[]
        {
            new ConnRow { Pid = 10, Process = "ssh.exe", Tcp = true, LocalIp = "192.168.1.5", LocalPort = 50001, RemoteIp = "192.168.1.1", RemotePort = 22, State = "SYN_SENT" },
            new ConnRow { Pid = 11, Process = "curl.exe", Tcp = true, LocalIp = "192.168.1.5", LocalPort = 50002, RemoteIp = "203.0.113.9", RemotePort = 443, State = "SYN_SENT" },
            new ConnRow { Pid = 12, Process = "python.exe", Tcp = true, LocalIp = "0.0.0.0", LocalPort = 8000, RemoteIp = "0.0.0.0", RemotePort = 0, State = "LISTEN" },
            new ConnRow { Pid = 13, Process = "nslookup.exe", Tcp = false, LocalIp = "0.0.0.0", LocalPort = 53001 },
        }, t0);
        tracker.Observe(new[] { new ConnRow { Pid = 10, Process = "ssh.exe", Tcp = true, LocalIp = "192.168.1.5", LocalPort = 50001, RemoteIp = "192.168.1.1", RemotePort = 22, State = "ESTABLISHED" } }, t0.AddSeconds(1));
        var remotes = tracker.Remotes();
        var ports = tracker.Ports();
        Check("ターミナル: 相手ごとにまとめる（つながったか・つながらなかったかも）", remotes.Count == 2 && remotes.First(r => r.RemotePort == 22).Established && !remotes.First(r => r.RemotePort == 443).Established
                                                                       && remotes.First(r => r.RemotePort == 22).Last == t0.AddSeconds(1));
        Check("ターミナル: 待ち受けと UDP の口は別にまとめる", ports.Count == 2 && ports[0].Tcp && ports[0].LocalPort == 8000 && !ports[1].Tcp && ports[1].Processes.Contains("nslookup.exe"));
    }

    // ---- ブラウザ ----

    private static List<WebHit> Hits()
    {
        var t = new DateTime(2026, 12, 12, 10, 0, 0);
        return new List<WebHit>
        {
            new WebHit { Number = 1, Seen = t, Url = "https://www.example.com/watch?id=1", Type = "Document", Mime = "text/html", Status = 200, Size = 30000, RemoteIp = "198.51.100.10", RemotePort = 443, Protocol = "h2", CertSubject = "www.example.com", CertIssuer = "Example CA", CertValidTo = new DateTime(2027, 3, 1) },
            new WebHit { Number = 2, Seen = t, Url = "https://static.example.com/app.js", Type = "Script", Mime = "application/javascript", Status = 200, Size = 90000, RemoteIp = "198.51.100.11", RemotePort = 443, Protocol = "h2" },
            new WebHit { Number = 3, Seen = t.AddSeconds(1), Url = "https://player.video.example.net/embed/abc", Type = "Document", Status = 200, Size = 5000, RemoteIp = "203.0.113.20", RemotePort = 443, Protocol = "h3", Frame = "https://player.video.example.net/embed/abc" },
            new WebHit { Number = 4, Seen = t.AddSeconds(2), Url = "https://player.video.example.net/hls/master.m3u8?token=SECRET123", Type = "XHR", Mime = "application/vnd.apple.mpegurl", Status = 200, Size = 800, RemoteIp = "203.0.113.20", RemotePort = 443, Protocol = "h3", Frame = "https://player.video.example.net/embed/abc" },
            new WebHit { Number = 5, Seen = t.AddSeconds(3), Url = "https://cdn.example-video.net/seg/000001.ts?sig=SECRET456", Type = "XHR", Mime = "video/mp2t", Status = 200, Size = 2000000, RemoteIp = "203.0.113.50", RemotePort = 443, Protocol = "h2", Frame = "https://player.video.example.net/embed/abc" },
            new WebHit { Number = 6, Seen = t.AddSeconds(5), Url = "https://cdn.example-video.net/seg/000002.ts", Type = "XHR", Mime = "video/mp2t", Status = 200, Size = 2100000, RemoteIp = "203.0.113.51", RemotePort = 443, Protocol = "h2", Frame = "https://player.video.example.net/embed/abc" },
            new WebHit { Number = 7, Seen = t.AddSeconds(6), Url = "wss://live.example.com/socket", Type = "WebSocket", RemoteIp = "198.51.100.12", RemotePort = 443 },
            new WebHit { Number = 8, Seen = t.AddSeconds(7), Url = "https://ads.example.org/pixel", Type = "Ping", Failed = "net::ERR_BLOCKED_BY_CLIENT" },
            new WebHit { Number = 9, Seen = t.AddSeconds(8), Url = "data:image/png;base64,xxxx", Type = "Image" },
            new WebHit { Number = 10, Seen = t.AddSeconds(9), Url = "http://192.168.1.10/api/status", Type = "Fetch", Status = 500, Size = 100, RemoteIp = "192.168.1.10", RemotePort = 80, Protocol = "http/1.1" },
        };
    }

    private static void Browser()
    {
        var text = WebTraffic.Summarize(Hits(), "https://www.example.com/watch?id=1", ip => ip == "203.0.113.50" ? "Cloudflare" : ip == "192.168.1.10" ? "台帳「NAS」" : string.Empty);
        Check("ブラウザ: 受け取った量の多いホストから（動画の中身のホストが先）", text.IndexOf("cdn.example-video.net", StringComparison.Ordinal) < text.IndexOf("static.example.com", StringComparison.Ordinal), text);
        Check("ブラウザ: 同じサイトか・よそか", text.Contains("static.example.com（同じサイト）") && text.Contains("cdn.example-video.net（よそ）"), text);
        Check("ブラウザ: IP とポート・見分け・プロトコル", text.Contains("203.0.113.50:443") && text.Contains("（Cloudflare）") && text.Contains(" h3 ") && text.Contains("台帳「NAS」"), text);
        Check("ブラウザ: マニフェスト（HLS）と細切れの中身の出どころ（iframe の中）", text.Contains("マニフェスト（HLS） https://player.video.example.net/hls/master.m3u8?…") && text.Contains("中身 cdn.example-video.net 2 件") && text.Contains(".ts") && text.Contains("iframe"), text);
        Check("ブラウザ: 場所の ? から後ろ（トークン）は出さない", !text.Contains("SECRET123") && !text.Contains("SECRET456"), text);
        Check("ブラウザ: WebSocket と失敗（状態 500 と、遮られたもの）", text.Contains("WebSocket（1）") && text.Contains("ERR_BLOCKED_BY_CLIENT") && text.Contains("10 http://192.168.1.10/api/status 500"), text);
        Check("ブラウザ: data: は宛先に数えない", text.Contains("data: と blob: の場所の 1 件") && !text.Contains("base64"), text);
        Check("ブラウザ: 動画の見分け", WebTraffic.IsMedia(new WebHit { Url = "https://r1.example.net/videoplayback?x=1" }) && WebTraffic.IsManifest(new WebHit { Url = "https://x/a.mpd" }) && !WebTraffic.IsMedia(new WebHit { Url = "https://x/a.js", Type = "Script" }));
    }

    // ---- 聞き耳 ----

    private static void Listening()
    {
        using (var listener = new Listener(IPAddress.Parse("192.168.1.5")))
        {
            var answer = MdnsAnswer();
            listener.Take("mDNS", answer, answer.Length, new IPEndPoint(IPAddress.Parse("192.168.1.20"), 5353));
            var query = Wire.DnsQuery(0, new[] { new KeyValuePair<string, int>("_airplay._tcp.local", Wire.TypePtr) });
            listener.Take("mDNS", query, query.Length, new IPEndPoint(IPAddress.Parse("192.168.1.21"), 5353));
            var llmnr = Wire.DnsQuery(5, new[] { new KeyValuePair<string, int>("oldserver", Wire.TypeA) });
            listener.Take("LLMNR", llmnr, llmnr.Length, new IPEndPoint(IPAddress.Parse("192.168.1.21"), 5355));
            var bye = Encoding.ASCII.GetBytes("NOTIFY * HTTP/1.1\r\nNT: urn:schemas-upnp-org:device:MediaServer:1\r\nNTS: ssdp:byebye\r\nSERVER: NAS/1\r\nLOCATION: http://192.168.1.22:8200/desc.xml\r\n\r\n");
            listener.Take("SSDP", bye, bye.Length, new IPEndPoint(IPAddress.Parse("192.168.1.22"), 1900));
            listener.Take("SSDP", bye, bye.Length, new IPEndPoint(IPAddress.Parse("192.168.1.5"), 1900));
            var heard = listener.Snapshot();
            var printer = heard.FirstOrDefault(h => h.Ip == "192.168.1.20");
            var asker = heard.FirstOrDefault(h => h.Ip == "192.168.1.21");
            var nas = heard.FirstOrDefault(h => h.Ip == "192.168.1.22");
            Check("聞き耳: 自分の知らせは数えない", heard.Count == 3 && listener.Packets == 4, string.Join(",", heard.Select(h => h.Ip)));
            Check("聞き耳: mDNS の名乗り（名前・サービス・機種）", printer != null && printer.Names.Contains("mDNS printer-3f.local") && printer.Services.Contains("_ipp._tcp") && printer.Models.Contains("mDNS ty=Brother X"),
                  printer == null ? "null" : string.Join(",", printer.Names.Concat(printer.Models)));
            Check("聞き耳: 問い合わせ（mDNS・LLMNR）は、尋ねていた名前として", asker != null && asker.Asked.Contains("mDNS _airplay._tcp.local") && asker.Asked.Contains("LLMNR oldserver") && asker.Counts["LLMNR の問い合わせ"] == 1);
            Check("聞き耳: SSDP の去る知らせと説明の場所", nas != null && nas.Left && nas.Locations.Count == 1 && nas.Models.Contains("SSDP サーバ NAS/1"));
        }
    }

    // ---- 受け口 ----

    private static string Refused(TrafficHub hub, string kind, string owner, string argument, string option)
    {
        try
        {
            hub.Handle(kind, owner, argument, option);
            return null;
        }
        catch (TrafficRefusal ex)
        {
            return ex.Message;
        }
    }

    private static void Hub()
    {
        var folder = Path.Combine(Path.GetTempPath(), "traffic-check-" + Guid.NewGuid().ToString("N"));
        var pids = new HashSet<int>();
        var browser = new BrowserSnapshot { Refusal = "ブラウザは、今、利用者が Claude に任せていない（何もしていない）。" };
        var hub = new TrafficHub(folder)
        {
            Tables = notes => MakeLookup(),
            Reverse = ip => Task.FromResult(ip == "203.0.113.9" ? "edge-1.example.cloudfront.net" : string.Empty),
            Adapters = () => new List<AdapterInfo> { new AdapterInfo { Name = "Ethernet", Local = IPAddress.Parse("192.168.50.10"), Prefix = 24, Gateway = Ip("192.168.50.1"), Dns = new List<string> { "192.168.50.1" } } },
            ArpTable = () => new Dictionary<uint, string> { { Ip("192.168.50.1"), "00:1a:2b:00:00:01" } },
            TerminalPids = () => new HashSet<int>(pids),
            Connections = watched => watched.Contains(100)
                ? new List<ConnRow> { new ConnRow { Pid = 100, Tcp = true, LocalIp = "192.168.50.10", LocalPort = 50000, RemoteIp = "203.0.113.9", RemotePort = 443, State = "ESTABLISHED" } }
                : new List<ConnRow>(),
            ProcessName = pid => "curl.exe",
            Browser = () => browser,
        };
        try
        {
            Check("LAN: プライベートアドレスの外は断る", (Refused(hub, "lan", "a", "8.8.8.0/24", string.Empty) ?? string.Empty).Contains("プライベートアドレス"));
            Check("LAN: /22 より広い範囲は断る", (Refused(hub, "lan", "a", "10.0.0.0/16", string.Empty) ?? string.Empty).Contains("1024"));
            Check("LAN: 読めない範囲は断る", (Refused(hub, "lan", "a", "192.168.1", string.Empty) ?? string.Empty).Contains("192.168.1.0/24"));
            Check("ブラウザ: 任せていなければ断る", (Refused(hub, "browser", "a", string.Empty, "0") ?? string.Empty).Contains("任せていない"));
            browser = new BrowserSnapshot { Hits = Hits(), PageUrl = "https://www.example.com/watch?id=1", Title = "動画", TabId = 2, Last = 10 };
            var all = hub.Handle("browser", "a", string.Empty, "0");
            var later = hub.Handle("browser", "a", string.Empty, "6");
            Check("ブラウザ: まとめと、次に渡す番号", all.Contains("通信 1〜10 の 10 件") && all.Contains("-After 10") && all.Contains("cdn.example-video.net") && all.Contains("Cloudflare"), all);
            Check("ブラウザ: -After で、その番号より後だけ", later.Contains("通信 7〜10 の 4 件") && !later.Contains("cdn.example-video.net"), later);
            var who = hub.Handle("who", "a", "203.0.113.9", string.Empty);
            Check("見分け: クラウドの表と、逆引きの名前からの見当", who.Contains("Cloudflare") && who.Contains("逆引き edge-1.example.cloudfront.net → Amazon CloudFront（CDN）"), who);
            var gateway = hub.Handle("who", "a", "192.168.50.1", string.Empty);
            Check("見分け: 社内のアドレスは ARP の表の MAC とメーカー", gateway.Contains("プライベートアドレス") && gateway.Contains("00:1a:2b:00:00:01 Ayecom"), gateway);
            Check("台帳: まだ調べていなければ空", hub.Handle("ledger", "a", string.Empty, string.Empty).Contains("空"));
            Check("ターミナル: 共通ターミナルが無ければ断る", (Refused(hub, "terminal", "a", string.Empty, "60,0") ?? string.Empty).Contains("共通ターミナル"));
            pids.Add(100);
            Check("記録: -Seconds の範囲", (Refused(hub, "terminal", "a", string.Empty, "5,0") ?? string.Empty).Contains("10〜3600") && (Refused(hub, "listen", "a", string.Empty, "60,-1") ?? string.Empty).Contains("-After"));
            var started = hub.Handle("terminal", "a", string.Empty, "600,0");
            Check("記録: 始めた答えに番号と読み方", started.StartsWith("ターミナルの接続 1 を始めた") && started.Contains("-Read -Id 1"), started);
            hub.Handle("terminal", "b", string.Empty, "600,600");
            hub.Handle("terminal", "b", string.Empty, "600,0");
            Check("記録: 同時に動かせるのは 3 つまで（始めを待っているものも数える）", (Refused(hub, "terminal", "a", string.Empty, "600,0") ?? string.Empty).Contains("3 つまで"));
            Thread.Sleep(1200);
            var reading = hub.Handle("read", "a", string.Empty, "1,0");
            Check("記録: 途中でも読める（相手とプロセス）", reading.Contains("この会話が始めた") && reading.Contains("203.0.113.9:443") && reading.Contains("curl.exe") && reading.Contains("途中"), reading);
            Check("記録: ほかの会話の記録は止められない", (Refused(hub, "stop", "b", string.Empty, "1") ?? string.Empty).Contains("ほかの会話"));
            var list = hub.Handle("list", "b", string.Empty, string.Empty);
            Check("記録: 一覧に、この会話・ほかの会話と様子", list.Contains("1 ターミナルの接続（ほかの会話） 動いている") && list.Contains("2 ターミナルの接続（この会話） 待っている"), list);
            var stopped = hub.Handle("stop", "a", string.Empty, "1");
            var done = hub.Handle("read", "a", string.Empty, "1,0");
            Check("記録: 止めると、そこまでの結果に見分けが付く", stopped.Contains("止めた") && done.Contains("止めた）") && done.Contains("逆引き edge-1.example.cloudfront.net") && !done.Contains("途中"), done);
            Check("記録: 待っている記録を止める", hub.Handle("stop", "b", string.Empty, "2").Contains("止めた") && hub.Handle("read", "b", string.Empty, "2,0").Contains("止めた"));
            hub.Handle("stop", "b", string.Empty, "3");
            Check("記録: 無い番号は断る", (Refused(hub, "read", "a", string.Empty, "99,0") ?? string.Empty).Contains("無い"));
            Check("記録: 読み終わりより後の -From", hub.Handle("read", "a", string.Empty, "1,999999").Contains("後ろは無い"));
            Check("知らない頼みは断る", Refused(hub, "x", "a", string.Empty, string.Empty) != null);
        }
        finally
        {
            hub.StopAll();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
