using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tsuzuri.Traffic
{
    /// <summary>洗い出しの頼み。</summary>
    public sealed class ScanPlan
    {
        public uint First;
        public int Prefix;
        /// <summary>範囲が自分のアダプタのサブネットの中か（ARP で探せる。外なら ping と名乗りだけ）。</summary>
        public bool OnLink;
        public IPAddress Local;
        public string Adapter = string.Empty;
        public uint Gateway;
        public List<string> Dns = new List<string>();
        public bool Snmp;
    }

    /// <summary>洗い出しの結果。</summary>
    public sealed class ScanResult
    {
        public List<Device> Devices = new List<Device>();
        public List<string> Notes = new List<string>();
        public DateTime Started;
        public DateTime Ended;
    }

    /// <summary>
    /// 同じ LAN の機器の洗い出し（2026-12-12。通信の解析。利用者の考え: 社内 SE が初めてのネットワークで、どんな機器がいるかを知る。
    /// ping・arp -a のように AI がその場でできることではなく、その場で組むのが大変な所を道具にする）。
    /// 1. いるか: 同じサブネットなら全部のアドレスに ARP（機器のファイアウォールで止まらない）と ping。サブネットの外なら ping だけ。
    /// 2. 名乗り: 逆引き DNS・NetBIOS の名前の一覧・mDNS（サービスと逆引き）・SSDP と UPnP の機器の説明・WS-Discovery・SNMP（付けたときだけ。community は public）。
    /// 3. 主なポートが開いているか（決まった少数だけ）と、Web の画面の題・サーバ名・証明書。
    /// 送る量は抑える（同時に送る数・待つ長さに上限）。Windows に頼る所（ARP を送る・ARP の表を読む）は arp・table で渡してもらう。
    /// </summary>
    public static class Scanner
    {
        /// <summary>開いているかを見るポート（決まった少数だけ。全部のポートは見ない）。</summary>
        public static readonly int[] Ports = { 21, 22, 23, 53, 80, 135, 139, 443, 445, 515, 554, 631, 1883, 3389, 5900, 8080, 8443, 9100 };

        private static readonly Dictionary<int, string> PortNames = new Dictionary<int, string>
        {
            { 21, "FTP" }, { 22, "SSH" }, { 23, "Telnet" }, { 53, "DNS" }, { 80, "HTTP" }, { 135, "RPC" }, { 139, "NetBIOS" }, { 443, "HTTPS" }, { 445, "SMB" },
            { 515, "LPD" }, { 554, "RTSP" }, { 631, "IPP" }, { 1883, "MQTT" }, { 3389, "RDP" }, { 5900, "VNC" }, { 8080, "HTTP" }, { 8443, "HTTPS" }, { 9100, "印刷" },
        };

        public static string PortName(int port)
        {
            string name;
            return port.ToString(CultureInfo.InvariantCulture) + (PortNames.TryGetValue(port, out name) ? "(" + name + ")" : string.Empty);
        }

        /// <summary>mDNS で尋ねるサービス（一覧を尋ねるのに答えない機器もあるので、よくあるものは名指しで）。</summary>
        private static readonly string[] MdnsServices =
        {
            "_services._dns-sd._udp.local", "_http._tcp.local", "_ipp._tcp.local", "_ipps._tcp.local", "_printer._tcp.local", "_pdl-datastream._tcp.local",
            "_scanner._tcp.local", "_uscan._tcp.local", "_smb._tcp.local", "_afpovertcp._tcp.local", "_airplay._tcp.local", "_raop._tcp.local",
            "_googlecast._tcp.local", "_device-info._tcp.local", "_workstation._tcp.local", "_ssh._tcp.local", "_hap._tcp.local", "_spotify-connect._tcp.local",
        };

        /// <summary>mDNS の TXT のうち、機種を表す鍵。</summary>
        private static readonly string[] ModelKeys = { "md", "model", "ty", "product", "usb_MFG", "usb_MDL", "am", "fn" };

        public static async Task<ScanResult> RunAsync(ScanPlan plan, Func<uint, string> arp, Func<Dictionary<uint, string>> table, Lookup lookup, CancellationToken cancel)
        {
            var result = new ScanResult { Started = DateTime.Now };
            var devices = new ConcurrentDictionary<uint, Device>();
            Func<uint, Device> device = address => devices.GetOrAdd(address, a => new Device { Ip = IpText.Text(a) });
            var hosts = IpText.Hosts(plan.First, plan.Prefix);
            uint local = 0;
            if (plan.Local != null) IpText.ToNumber(plan.Local, out local);

            // 1. いるか（ARP と ping を同時に）
            var alive = new List<Task>();
            if (plan.OnLink && arp != null)
                alive.Add(ForEach(hosts.Where(h => h != local), hosts.Count > 256 ? 128 : 64, cancel, h =>
                {
                    var mac = arp(h);
                    if (mac.Length > 0)
                    {
                        var found = device(h);
                        lock (found)
                        {
                            found.Mac = mac;
                            found.Found.Add("ARP");
                        }
                    }
                    return Task.FromResult(0);
                }));
            alive.Add(ForEach(hosts.Where(h => h != local), 64, cancel, async h =>
            {
                try
                {
                    using (var ping = new Ping())
                    {
                        var reply = await ping.SendPingAsync(IpText.FromNumber(h), 800);
                        if (reply.Status == IPStatus.Success) lock (device(h)) device(h).Found.Add("ping");
                    }
                }
                catch (PingException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }));
            await Task.WhenAll(alive);
            if (plan.OnLink && table != null)
            {
                // 送った ARP の答えのほか、Windows が覚えている ARP の表（読むだけ）
                foreach (var pair in table())
                {
                    if (!IpText.Contains(plan.First, plan.Prefix, pair.Key) || pair.Value.Length == 0) continue;
                    var found = device(pair.Key);
                    if (found.Mac.Length == 0) found.Mac = pair.Value;
                    found.Found.Add("ARP の表");
                }
            }
            if (local != 0 && IpText.Contains(plan.First, plan.Prefix, local))
            {
                var self = device(local);
                self.Self = true;
                self.Found.Add("このパソコン");
            }
            if (plan.Gateway != 0 && devices.ContainsKey(plan.Gateway)) devices[plan.Gateway].Gateway = true;
            cancel.ThrowIfCancellationRequested();

            // 2. 名乗り（同時に。どれも数秒で切る）
            var inRange = new Func<IPAddress, bool>(address =>
            {
                uint number;
                return IpText.ToNumber(address, out number) && IpText.Contains(plan.First, plan.Prefix, number);
            });
            var found1 = devices.Keys.Where(k => k != local).ToList();
            var named = new List<Task>
            {
                ForEach(devices.Keys.ToList(), 32, cancel, async h =>
                {
                    var name = await ReverseAsync(IpText.FromNumber(h), 2000);
                    if (name.Length > 0) lock (device(h)) device(h).AddName("DNS " + name);
                }),
                Task.Run(() => NetBios(found1, plan.Local, device, result.Notes, cancel)),
                Task.Run(() => Mdns(found1, plan, inRange, device, result.Notes, cancel)),
                Task.Run(() => Ssdp(plan, inRange, device, result.Notes, cancel)),
                Task.Run(() => Wsd(plan, inRange, device, result.Notes, cancel)),
            };
            if (plan.Snmp) named.Add(Task.Run(() => Snmp(found1, plan.Local, device, result.Notes, cancel)));
            await Task.WhenAll(named);
            cancel.ThrowIfCancellationRequested();

            // 3. ポートと Web の画面（名乗りで見つかった機器も含める）
            var targets = devices.Keys.Where(k => k != local).ToList();
            await ForEach(targets.SelectMany(h => Ports.Select(p => new KeyValuePair<uint, int>(h, p))).ToList(), 96, cancel, async pair =>
            {
                if (await OpenAsync(IpText.FromNumber(pair.Key), pair.Value, 700)) lock (device(pair.Key)) device(pair.Key).OpenPorts.Add(pair.Value);
            });
            await ForEach(targets.SelectMany(h => device(h).OpenPorts.Where(p => p == 80 || p == 443 || p == 8080 || p == 8443).Select(p => new KeyValuePair<uint, int>(h, p))).ToList(), 8, cancel, async pair =>
            {
                var text = await WebAsync(IpText.FromNumber(pair.Key), pair.Value, pair.Value == 443 || pair.Value == 8443, 3000);
                if (text.Length > 0) lock (device(pair.Key)) device(pair.Key).Web.Add(text);
            });

            foreach (var item in devices.Values)
            {
                if (item.Mac.Length > 0 && lookup != null) item.Vendor = lookup.Vendor(item.Mac);
                if (item.Mac.Length > 0 && item.Vendor.Length == 0 && IpText.IsLocalMac(item.Mac)) item.Vendor = "（自分で決めた MAC。スマホ・パソコンのプライベートアドレスか仮想マシンのことが多い）";
                item.Names.Sort(StringComparer.Ordinal);
                item.Web.Sort(StringComparer.Ordinal);
            }
            result.Devices = devices.Values.OrderBy(d => IpText.SortKey(d.Ip)).ToList();
            result.Ended = DateTime.Now;
            return result;
        }

        /// <summary>並べて動かす（同時に count まで）。</summary>
        private static async Task ForEach<T>(IEnumerable<T> items, int count, CancellationToken cancel, Func<T, Task> work)
        {
            using (var gate = new SemaphoreSlim(count))
            {
                var tasks = new List<Task>();
                foreach (var item in items)
                {
                    if (cancel.IsCancellationRequested) break;
                    await gate.WaitAsync(cancel).ConfigureAwait(false);
                    var captured = item;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await work(captured).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // 1 台の失敗で全体を止めない
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }));
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }

        public static async Task<string> ReverseAsync(IPAddress address, int milliseconds)
        {
            try
            {
                var lookup = Dns.GetHostEntryAsync(address);
                if (await Task.WhenAny(lookup, Task.Delay(milliseconds)).ConfigureAwait(false) != lookup) return string.Empty;
                var name = lookup.Result.HostName ?? string.Empty;
                return name == address.ToString() ? string.Empty : Wire.Clean(name, 120);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        public static async Task<bool> OpenAsync(IPAddress address, int port, int milliseconds)
        {
            using (var client = new TcpClient(address.AddressFamily))
            {
                try
                {
                    var connect = client.ConnectAsync(address, port);
                    if (await Task.WhenAny(connect, Task.Delay(milliseconds)).ConfigureAwait(false) != connect) return false;
                    await connect.ConfigureAwait(false);
                    return client.Connected;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>Web の画面を 1 回だけ GET して、状態・題・サーバ名・行き先・（https なら）証明書の名前と期限を 1 行に。読めなければ空。</summary>
        public static async Task<string> WebAsync(IPAddress address, int port, bool secure, int milliseconds)
        {
            var deadline = Task.Delay(milliseconds);
            using (var client = new TcpClient(address.AddressFamily))
            {
                try
                {
                    var connect = client.ConnectAsync(address, port);
                    if (await Task.WhenAny(connect, deadline).ConfigureAwait(false) != connect) return string.Empty;
                    await connect.ConfigureAwait(false);
                    System.IO.Stream stream = client.GetStream();
                    var cert = string.Empty;
                    if (secure)
                    {
                        System.Security.Cryptography.X509Certificates.X509Certificate2 seen = null;
                        // 見るだけ（中身は送らない）ので、どの証明書でも受けて、名前と期限を読む
                        var ssl = new SslStream(stream, false, (sender, certificate, chain, errors) =>
                        {
                            if (certificate != null) seen = new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate);
                            return true;
                        });
                        var hello = ssl.AuthenticateAsClientAsync(address.ToString());
                        if (await Task.WhenAny(hello, deadline).ConfigureAwait(false) != hello) return string.Empty;
                        await hello.ConfigureAwait(false);
                        stream = ssl;
                        if (seen != null) cert = CertText(seen);
                    }
                    var request = Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\nHost: " + address + "\r\nUser-Agent: Tsuzuri\r\nAccept: text/html\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(request, 0, request.Length).ConfigureAwait(false);
                    var buffer = new byte[65536];
                    var length = 0;
                    while (length < buffer.Length)
                    {
                        var read = stream.ReadAsync(buffer, length, buffer.Length - length);
                        if (await Task.WhenAny(read, deadline).ConfigureAwait(false) != read) break;
                        var count = await read.ConfigureAwait(false);
                        if (count <= 0) break;
                        length += count;
                    }
                    var head = Wire.HttpHead(buffer, length);
                    var parts = new List<string> { port.ToString(CultureInfo.InvariantCulture) + (secure ? "(HTTPS)" : "(HTTP)") };
                    if (head != null)
                    {
                        parts.Add(head["status"]);
                        if (head["title"].Length > 0) parts.Add("題「" + head["title"] + "」");
                        if (head["Server"].Length > 0) parts.Add("サーバ " + head["Server"]);
                        if (head["WWW-Authenticate"].Length > 0) parts.Add("認証 " + Wire.Clean(head["WWW-Authenticate"].Split(' ')[0], 30));
                        if (head["Location"].Length > 0) parts.Add("行き先 " + head["Location"]);
                    }
                    else if (length == 0 && cert.Length == 0) return string.Empty;
                    if (cert.Length > 0) parts.Add(cert);
                    return string.Join(" ", parts.Where(p => p.Length > 0));
                }
                catch (Exception)
                {
                    return string.Empty;
                }
            }
        }

        public static string CertText(System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
        {
            var subject = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false) ?? string.Empty;
            var issuer = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, true) ?? string.Empty;
            var self = cert.Subject == cert.Issuer;
            return "証明書 " + Wire.Clean(subject, 80) + (self ? "（自己署名）" : " 発行 " + Wire.Clean(issuer, 60)) + " 期限 " + cert.NotAfter.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + (cert.NotAfter < DateTime.Now ? "（切れている）" : string.Empty);
        }

        /// <summary>UDP の口を作る（local に結ぶ。マルチキャストを送るなら、そのアダプタから）。</summary>
        private static Socket Udp(IPAddress local, bool multicast)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(local ?? IPAddress.Any, 0));
            if (multicast)
            {
                if (local != null) socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
            }
            return socket;
        }

        /// <summary>決めた長さだけ受け取り続ける。</summary>
        public static void Collect(Socket socket, TimeSpan duration, CancellationToken cancel, Action<byte[], int, IPEndPoint> handle)
        {
            var until = DateTime.UtcNow + duration;
            var buffer = new byte[65536];
            while (!cancel.IsCancellationRequested)
            {
                var left = until - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) break;
                try
                {
                    if (!socket.Poll((int)Math.Min(left.TotalMilliseconds * 1000, 500000), SelectMode.SelectRead)) continue;
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    var count = socket.ReceiveFrom(buffer, SocketFlags.None, ref from);
                    try
                    {
                        handle(buffer, count, (IPEndPoint)from);
                    }
                    catch (Exception)
                    {
                        // 読めない答えは飛ばす
                    }
                }
                catch (SocketException)
                {
                    // ICMP の「届かない」が次の受け取りで返ることがある（Windows の UDP）。続ける
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private static void NetBios(List<uint> hosts, IPAddress local, Func<uint, Device> device, List<string> notes, CancellationToken cancel)
        {
            if (hosts.Count == 0) return;
            try
            {
                using (var socket = Udp(local, false))
                {
                    var query = Wire.NetBiosStatusQuery(0x5453);
                    foreach (var host in hosts)
                    {
                        try
                        {
                            socket.SendTo(query, new IPEndPoint(IpText.FromNumber(host), 137));
                        }
                        catch (SocketException)
                        {
                        }
                    }
                    Collect(socket, TimeSpan.FromSeconds(2), cancel, (data, count, from) =>
                    {
                        uint number;
                        if (!IpText.ToNumber(from.Address, out number)) return;
                        string mac;
                        var names = Wire.NetBiosStatus(data, count, out mac);
                        var summary = Wire.NetBiosSummary(names);
                        if (summary.Length == 0) return;
                        var found = device(number);
                        lock (found)
                        {
                            found.AddName("NetBIOS " + summary);
                            found.Found.Add("NetBIOS");
                        }
                    });
                }
            }
            catch (SocketException ex)
            {
                lock (notes) notes.Add("NetBIOS を尋ねられなかった（" + ex.Message + "）");
            }
        }

        private static void Mdns(List<uint> hosts, ScanPlan plan, Func<IPAddress, bool> inRange, Func<uint, Device> device, List<string> notes, CancellationToken cancel)
        {
            try
            {
                using (var socket = Udp(plan.Local, true))
                {
                    var target = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
                    var names = new ConcurrentDictionary<string, uint>(StringComparer.OrdinalIgnoreCase);   // 名前.local → アドレス
                    var instances = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // サービスの実体 → ホスト名
                    var types = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    Action<byte[], int, IPEndPoint> handle = (data, count, from) =>
                    {
                        uint sender;
                        if (!IpText.ToNumber(from.Address, out sender) || !inRange(from.Address)) return;
                        var records = Wire.DnsAnswers(data, count);
                        if (records.Count == 0) return;
                        var found = device(sender);
                        lock (found) found.Found.Add("mDNS");
                        foreach (var record in records)
                        {
                            switch (record.Type)
                            {
                                case Wire.TypeA:
                                    IPAddress address;
                                    uint number;
                                    if (IPAddress.TryParse(record.Data, out address) && IpText.ToNumber(address, out number) && inRange(address)) names[record.Name] = number;
                                    break;
                                case Wire.TypePtr:
                                    var reverse = Wire.FromReverseName(record.Name);
                                    if (reverse != 0)
                                    {
                                        var host = device(reverse);
                                        lock (host) host.AddName("mDNS " + Wire.Clean(record.Data, 100));
                                    }
                                    else if (record.Name.Equals("_services._dns-sd._udp.local", StringComparison.OrdinalIgnoreCase)) types[record.Data] = true;
                                    else if (record.Name.StartsWith("_", StringComparison.Ordinal))
                                    {
                                        instances.TryAdd(record.Data, string.Empty);
                                        lock (found) found.Services.Add(ServiceOf(record.Name));
                                    }
                                    break;
                                case Wire.TypeSrv:
                                    instances[record.Name] = record.Data;
                                    lock (found)
                                    {
                                        found.Services.Add(ServiceOf(record.Name));
                                        found.AddName("mDNS " + Wire.Clean(record.Data, 100));
                                    }
                                    break;
                                case Wire.TypeTxt:
                                    var model = ModelOf(record.Data);
                                    if (model.Length > 0) lock (found) found.AddModel("mDNS " + model);
                                    break;
                            }
                        }
                    };
                    // 逆引き（30 ずつ）とサービス
                    var reverseQuestions = hosts.Select(h => new KeyValuePair<string, int>(Wire.ReverseName(h), Wire.TypePtr)).ToList();
                    for (var i = 0; i < reverseQuestions.Count; i += 30) Send(socket, Wire.DnsQuery(0, reverseQuestions.Skip(i).Take(30)), target);
                    Send(socket, Wire.DnsQuery(0, MdnsServices.Select(s => new KeyValuePair<string, int>(s, Wire.TypePtr))), target);
                    Collect(socket, TimeSpan.FromSeconds(2.5), cancel, handle);
                    // 一覧で分かった、名指ししていないサービスをもう一度
                    var more = types.Keys.Where(t => !MdnsServices.Contains(t, StringComparer.OrdinalIgnoreCase)).Take(40).ToList();
                    if (more.Count > 0)
                    {
                        for (var i = 0; i < more.Count; i += 20) Send(socket, Wire.DnsQuery(0, more.Skip(i).Take(20).Select(s => new KeyValuePair<string, int>(s, Wire.TypePtr))), target);
                        Collect(socket, TimeSpan.FromSeconds(1.5), cancel, handle);
                    }
                    // 名前.local のアドレスが分かったものは、その機器の名前に
                    foreach (var pair in names)
                    {
                        var host = device(pair.Value);
                        lock (host) host.AddName("mDNS " + Wire.Clean(pair.Key, 100));
                    }
                }
            }
            catch (SocketException ex)
            {
                lock (notes) notes.Add("mDNS で尋ねられなかった（" + ex.Message + "）");
            }
        }

        private static void Send(Socket socket, byte[] data, EndPoint target)
        {
            try
            {
                socket.SendTo(data, target);
            }
            catch (SocketException)
            {
            }
        }

        /// <summary>「Printer._ipp._tcp.local」→「_ipp._tcp」。</summary>
        public static string ServiceOf(string name)
        {
            var labels = (name ?? string.Empty).Split('.');
            for (var i = 0; i + 1 < labels.Length; i++)
                if (labels[i].StartsWith("_", StringComparison.Ordinal) && (labels[i + 1] == "_tcp" || labels[i + 1] == "_udp")) return labels[i] + "." + labels[i + 1];
            return Wire.Clean(name, 60);
        }

        /// <summary>mDNS の TXT（「k=v; k=v」）から機種を表すものだけ。</summary>
        public static string ModelOf(string txt)
        {
            var parts = new List<string>();
            foreach (var pair in (txt ?? string.Empty).Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries))
            {
                var equal = pair.IndexOf('=');
                if (equal <= 0) continue;
                var key = pair.Substring(0, equal);
                if (ModelKeys.Contains(key, StringComparer.OrdinalIgnoreCase) && pair.Length > equal + 1) parts.Add(key + "=" + Wire.Clean(pair.Substring(equal + 1), 60));
            }
            return string.Join(" ", parts.Distinct());
        }

        private static void Ssdp(ScanPlan plan, Func<IPAddress, bool> inRange, Func<uint, Device> device, List<string> notes, CancellationToken cancel)
        {
            var locations = new ConcurrentDictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var socket = Udp(plan.Local, true))
                {
                    var target = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                    var search = Wire.SsdpSearch();
                    Send(socket, search, target);
                    Thread.Sleep(300);
                    Send(socket, search, target);
                    Collect(socket, TimeSpan.FromSeconds(3), cancel, (data, count, from) =>
                    {
                        uint sender;
                        if (!IpText.ToNumber(from.Address, out sender) || !inRange(from.Address)) return;
                        var found = Wire.Ssdp(data, count);
                        if (found == null || found.Kind != "答え") return;
                        var host = device(sender);
                        lock (host)
                        {
                            host.Found.Add("SSDP");
                            if (found["SERVER"].Length > 0) host.AddModel("SSDP サーバ " + found["SERVER"]);
                        }
                        var location = found["LOCATION"];
                        if (LocationOf(location, from.Address)) locations.TryAdd(location, sender);
                    });
                }
            }
            catch (SocketException ex)
            {
                lock (notes) notes.Add("SSDP で尋ねられなかった（" + ex.Message + "）");
                return;
            }
            // 機器の説明（1 台に 2 つまで）
            foreach (var group in locations.GroupBy(p => p.Value))
                foreach (var pair in group.Take(2))
                {
                    if (cancel.IsCancellationRequested) return;
                    var text = UpnpAsync(pair.Key, 3000).Result;
                    if (text.Length == 0) continue;
                    var host = device(pair.Value);
                    lock (host) host.AddModel("UPnP " + text);
                }
        }

        /// <summary>LOCATION が、答えた機器そのものの http の場所か（ほかの所へ取りに行かない）。</summary>
        public static bool LocationOf(string location, IPAddress sender)
        {
            Uri uri;
            if (!Uri.TryCreate(location ?? string.Empty, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttp) return false;
            IPAddress host;
            return IPAddress.TryParse(uri.Host, out host) && host.Equals(sender);
        }

        /// <summary>UPnP の機器の説明を取りに行き、一言に（256 KB まで）。取れなければ空。</summary>
        public static async Task<string> UpnpAsync(string location, int milliseconds)
        {
            try
            {
                var uri = new Uri(location);
                IPAddress address;
                if (!IPAddress.TryParse(uri.Host, out address)) return string.Empty;
                var deadline = Task.Delay(milliseconds);
                using (var client = new TcpClient(address.AddressFamily))
                {
                    var connect = client.ConnectAsync(address, uri.Port);
                    if (await Task.WhenAny(connect, deadline).ConfigureAwait(false) != connect) return string.Empty;
                    await connect.ConfigureAwait(false);
                    var stream = client.GetStream();
                    var request = Encoding.ASCII.GetBytes("GET " + uri.PathAndQuery + " HTTP/1.0\r\nHost: " + uri.Authority + "\r\nUser-Agent: Tsuzuri\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(request, 0, request.Length).ConfigureAwait(false);
                    var buffer = new byte[256 * 1024];
                    var length = 0;
                    while (length < buffer.Length)
                    {
                        var read = stream.ReadAsync(buffer, length, buffer.Length - length);
                        if (await Task.WhenAny(read, deadline).ConfigureAwait(false) != read) break;
                        var count = await read.ConfigureAwait(false);
                        if (count <= 0) break;
                        length += count;
                    }
                    var text = Encoding.UTF8.GetString(buffer, 0, length);
                    var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    var found = Wire.UpnpDescription(split < 0 ? text : text.Substring(split + 4));
                    if (found == null) return string.Empty;
                    var parts = new List<string>();
                    if (found["friendlyName"].Length > 0) parts.Add("「" + found["friendlyName"] + "」");
                    var model = string.Join(" ", new[] { found["manufacturer"], found["modelName"], found["modelNumber"] }.Where(s => s.Length > 0).Distinct());
                    if (model.Length > 0) parts.Add(model);
                    if (found["deviceType"].Length > 0) parts.Add("種類 " + found["deviceType"].Replace("urn:schemas-upnp-org:device:", string.Empty));
                    return string.Join(" ", parts);
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static void Wsd(ScanPlan plan, Func<IPAddress, bool> inRange, Func<uint, Device> device, List<string> notes, CancellationToken cancel)
        {
            try
            {
                using (var socket = Udp(plan.Local, true))
                {
                    Send(socket, Wire.WsdProbe(Guid.NewGuid()), new IPEndPoint(IPAddress.Parse("239.255.255.250"), 3702));
                    Collect(socket, TimeSpan.FromSeconds(3), cancel, (data, count, from) =>
                    {
                        uint sender;
                        if (!IpText.ToNumber(from.Address, out sender) || !inRange(from.Address)) return;
                        var found = Wire.Wsd(data, count);
                        if (found == null || found.Kind != "答え") return;
                        var host = device(sender);
                        lock (host)
                        {
                            host.Found.Add("WS-Discovery");
                            var summary = Wire.WsdSummary(found);
                            if (summary.Length > 0) host.AddModel("WS-Discovery " + summary);
                        }
                    });
                }
            }
            catch (SocketException ex)
            {
                lock (notes) notes.Add("WS-Discovery で尋ねられなかった（" + ex.Message + "）");
            }
        }

        private static void Snmp(List<uint> hosts, IPAddress local, Func<uint, Device> device, List<string> notes, CancellationToken cancel)
        {
            if (hosts.Count == 0) return;
            try
            {
                using (var socket = Udp(local, false))
                {
                    const int id = 0x5453;
                    var query = Wire.SnmpGet(id, "public", Wire.SnmpOids);
                    foreach (var host in hosts) Send(socket, query, new IPEndPoint(IpText.FromNumber(host), 161));
                    Collect(socket, TimeSpan.FromSeconds(2.5), cancel, (data, count, from) =>
                    {
                        uint sender;
                        if (!IpText.ToNumber(from.Address, out sender)) return;
                        var values = Wire.SnmpValues(data, count, id);
                        if (values.Count == 0) return;
                        var parts = new List<string>();
                        for (var i = 0; i < Wire.SnmpOids.Length; i++)
                        {
                            string value;
                            if (values.TryGetValue(Wire.SnmpOids[i], out value) && value.Length > 0) parts.Add(Wire.SnmpNames[i] + "「" + value + "」");
                        }
                        if (parts.Count == 0) return;
                        var host = device(sender);
                        lock (host)
                        {
                            host.Found.Add("SNMP");
                            host.AddModel("SNMP " + string.Join(" ", parts));
                        }
                    });
                }
            }
            catch (SocketException ex)
            {
                lock (notes) notes.Add("SNMP で尋ねられなかった（" + ex.Message + "）");
            }
        }
    }
}
