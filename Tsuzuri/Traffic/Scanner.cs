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
        /// <summary>決まったポートのほかに見るポート（-Ports。32 個まで）。</summary>
        public List<int> ExtraPorts = new List<int>();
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
        /// <summary>SNMP の頼みの番号（答えを見分ける）。</summary>
        public const int SnmpId = 0x5453;

        /// <summary>開いているかを見るポート（決まった少数だけ。全部のポートは見ない）。</summary>
        /// 2026-12-12 の 2（実際の調べからの提案）: データベース・WinRM・AD・SMTP・FortiGate の SSL-VPN でよく使うものを足した。ほかは -Ports で。
        public static readonly int[] Ports = { 21, 22, 23, 25, 53, 80, 88, 135, 139, 389, 443, 445, 515, 554, 631, 1433, 1883, 3306, 3389, 5432, 5900, 5985, 5986, 8080, 8443, 9100, 10443 };

        /// <summary>つないだら機器が先に文字を送ってくるポート（読んで見分けに使う）。</summary>
        public static readonly int[] BannerPorts = { 21, 22, 23, 25 };

        /// <summary>Web の画面を見るポート（https か）。</summary>
        public static readonly Dictionary<int, bool> WebPorts = new Dictionary<int, bool> { { 80, false }, { 443, true }, { 8080, false }, { 8443, true }, { 10443, true } };

        private static readonly Dictionary<int, string> PortNames = new Dictionary<int, string>
        {
            { 21, "FTP" }, { 22, "SSH" }, { 23, "Telnet" }, { 25, "SMTP" }, { 53, "DNS" }, { 80, "HTTP" }, { 88, "Kerberos" }, { 135, "RPC" }, { 139, "NetBIOS" }, { 389, "LDAP" },
            { 443, "HTTPS" }, { 445, "SMB" }, { 515, "LPD" }, { 554, "RTSP" }, { 631, "IPP" }, { 1433, "SQL Server" }, { 1883, "MQTT" }, { 3306, "MySQL" }, { 3389, "RDP" },
            { 5432, "PostgreSQL" }, { 5900, "VNC" }, { 5985, "WinRM" }, { 5986, "WinRM-HTTPS" }, { 8080, "HTTP" }, { 8443, "HTTPS" }, { 9100, "印刷" }, { 10443, "HTTPS" },
        };

        public static string PortName(int port)
        {
            string name;
            return port.ToString(CultureInfo.InvariantCulture) + (PortNames.TryGetValue(port, out name) ? "(" + name + ")" : string.Empty);
        }

        /// <summary>mDNS で尋ねるサービス（一覧を尋ねるのに答えない機器もあるので、よくあるものは名指しで）。</summary>
        public static readonly string[] MdnsServices =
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
                        if (reply.Status == IPStatus.Success)
                        {
                            var found = device(h);
                            lock (found)
                            {
                                found.Found.Add("ping");
                                if (reply.Options != null) found.Ttl = reply.Options.Ttl;
                            }
                        }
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
            var ports = Ports.Concat(plan.ExtraPorts).Distinct().ToList();
            await ForEach(targets.SelectMany(h => ports.Select(p => new KeyValuePair<uint, int>(h, p))).ToList(), 128, cancel, async pair =>
            {
                if (await OpenAsync(IpText.FromNumber(pair.Key), pair.Value, 700)) lock (device(pair.Key)) device(pair.Key).OpenPorts.Add(pair.Value);
            });
            cancel.ThrowIfCancellationRequested();
            // あいさつ（SSH・Telnet などと、-Ports で足したポート）
            var extra = new HashSet<int>(plan.ExtraPorts.Where(p => !Ports.Contains(p)));
            await ForEach(targets.SelectMany(h => device(h).OpenPorts.Where(p => BannerPorts.Contains(p) || extra.Contains(p)).Select(p => new KeyValuePair<uint, int>(h, p))).ToList(), 16, cancel, async pair =>
            {
                var text = await BannerAsync(IpText.FromNumber(pair.Key), pair.Value, 2000);
                if (text.Length > 0) lock (device(pair.Key)) device(pair.Key).Banners.Add(pair.Value.ToString(CultureInfo.InvariantCulture) + ": " + Wire.Outside(text));
            });
            // Web の画面（決まったポートと、-Ports で足したポートのうち、あいさつの無かったもの）
            var webTargets = targets.SelectMany(h => device(h).OpenPorts.Where(p => WebPorts.ContainsKey(p) || (extra.Contains(p) && !device(h).Banners.Any(b => b.StartsWith(p.ToString(CultureInfo.InvariantCulture) + ": ", StringComparison.Ordinal))))
                .Select(p => new KeyValuePair<uint, int>(h, p))).ToList();
            await ForEach(webTargets, 8, cancel, async pair =>
            {
                bool secure;
                string text;
                if (WebPorts.TryGetValue(pair.Value, out secure)) text = await WebAsync(IpText.FromNumber(pair.Key), pair.Value, secure, 3000);
                else
                {
                    // 何のポートか分からないので、http で読めなければ https で
                    text = await WebAsync(IpText.FromNumber(pair.Key), pair.Value, false, 3000);
                    if (text.Length == 0 || text == pair.Value.ToString(CultureInfo.InvariantCulture) + "(HTTP)")
                    {
                        text = await WebAsync(IpText.FromNumber(pair.Key), pair.Value, true, 3000);
                        // 何のポートか分からないので、TLS でつなげなかったことは「古い TLS の機器」の見当にしない（Web でないサービスのことが多い）
                        if (text.Contains(" TLS でつなげなかった")) text = string.Empty;
                    }
                }
                if (text.Length > 0) lock (device(pair.Key)) device(pair.Key).Web.Add(Wire.Outside(text));
            });

            result.Devices = Finish(devices.Values, lookup);
            result.Ended = DateTime.Now;
            return result;
        }

        /// <summary>見つけた機器の仕上げ（メーカーを引く・並べる・見当を付ける）。端末（MeshCentral）での調べ（RemoteLan）も同じものを使う。</summary>
        public static List<Device> Finish(IEnumerable<Device> devices, Lookup lookup)
        {
            foreach (var item in devices)
            {
                if (item.Mac.Length > 0 && lookup != null) item.Vendor = lookup.Vendor(item.Mac);
                if (item.Mac.Length > 0 && item.Vendor.Length == 0 && IpText.IsLocalMac(item.Mac)) item.Vendor = "（自分で決めた MAC。スマホ・パソコンのプライベートアドレスか仮想マシンのことが多い）";
                item.Names.Sort(StringComparer.Ordinal);
                item.Web.Sort(StringComparer.Ordinal);
                item.Banners.Sort(StringComparer.Ordinal);
                item.Guess = GuessOf(item);
            }
            return devices.OrderBy(d => IpText.SortKey(d.Ip)).ToList();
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

        /// <summary>
        /// Web の画面を 1 回だけ GET して、状態・題・サーバ名・行き先・（https なら）証明書の名前と期限を 1 行に。読めなければ空。
        /// https で Windows の決まりのつなぎ方が断られたら、TLS 1.0〜1.2 を名指しでもう一度（古い複合機・NAS など。2026-12-12 の 2）。それでもだめなら、そう書いた 1 行。
        /// </summary>
        public static async Task<string> WebAsync(IPAddress address, int port, bool secure, int milliseconds)
        {
            if (!secure) return await WebOnceAsync(address, port, false, null, milliseconds).ConfigureAwait(false);
            var failure = new string[1];
            var text = await WebOnceAsync(address, port, true, null, milliseconds, failure).ConfigureAwait(false);
            if (text.Length > 0 || failure[0] == null) return text;
            var older = await WebOnceAsync(address, port, true, System.Security.Authentication.SslProtocols.Tls | System.Security.Authentication.SslProtocols.Tls11 | System.Security.Authentication.SslProtocols.Tls12, milliseconds, failure).ConfigureAwait(false);
            if (older.Length > 0) return older + "（古い TLS でつないだ）";
            return port.ToString(CultureInfo.InvariantCulture) + "(HTTPS) TLS でつなげなかった（古い TLS か、Windows が受け付けない暗号の機器かもしれない。" + Wire.Clean(failure[0] ?? string.Empty, 80) + "）";
        }

        /// <summary>1 回つないで読む。TLS のつなぎで失敗したら、わけを failure[0] に入れて空を返す。</summary>
        private static async Task<string> WebOnceAsync(IPAddress address, int port, bool secure, System.Security.Authentication.SslProtocols? protocols, int milliseconds, string[] failure = null)
        {
            if (failure != null) failure[0] = null;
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
                        var hello = protocols.HasValue ? ssl.AuthenticateAsClientAsync(address.ToString(), null, protocols.Value, false) : ssl.AuthenticateAsClientAsync(address.ToString());
                        if (await Task.WhenAny(hello, deadline).ConfigureAwait(false) != hello) return string.Empty;
                        try
                        {
                            await hello.ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            if (failure != null) failure[0] = (ex.InnerException ?? ex).Message;
                            return string.Empty;
                        }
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
                    return WebLine(port, secure, buffer, length, cert);
                }
                catch (Exception)
                {
                    return string.Empty;
                }
            }
        }

        /// <summary>
        /// Web の画面の答え（頭と、題までの中身）を 1 行に（状態・題・サーバ名・認証・行き先・証明書）。答えも証明書も無ければ空。
        /// 端末（MeshCentral）での調べ（RemoteLan）も、届いた生の答えをこれで読む。
        /// </summary>
        public static string WebLine(int port, bool secure, byte[] buffer, int length, string cert)
        {
            cert = cert ?? string.Empty;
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

        public static string CertText(System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
        {
            var subject = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false) ?? string.Empty;
            var issuer = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, true) ?? string.Empty;
            var self = cert.Subject == cert.Issuer;
            return "証明書 " + Wire.Clean(subject, 80) + (self ? "（自己署名）" : " 発行 " + Wire.Clean(issuer, 60)) + " 期限 " + cert.NotAfter.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + (cert.NotAfter < DateTime.Now ? "（切れている）" : string.Empty);
        }

        /// <summary>つないで、機器が先に送ってくる文字を milliseconds まで待って読む（こちらからは何も送らない）。無ければ空。</summary>
        public static async Task<string> BannerAsync(IPAddress address, int port, int milliseconds)
        {
            var deadline = Task.Delay(milliseconds);
            using (var client = new TcpClient(address.AddressFamily))
            {
                try
                {
                    var connect = client.ConnectAsync(address, port);
                    if (await Task.WhenAny(connect, deadline).ConfigureAwait(false) != connect) return string.Empty;
                    await connect.ConfigureAwait(false);
                    var stream = client.GetStream();
                    var buffer = new byte[2048];
                    var length = 0;
                    while (length < buffer.Length)
                    {
                        var read = stream.ReadAsync(buffer, length, buffer.Length - length);
                        if (await Task.WhenAny(read, deadline).ConfigureAwait(false) != read) break;
                        var count = await read.ConfigureAwait(false);
                        if (count <= 0) break;
                        length += count;
                        // 1 行目が届いたら、少しだけ続きを待つ
                        if (Array.IndexOf(buffer, (byte)'\n', 0, length) >= 0) deadline = Task.Delay(Math.Min(300, milliseconds));
                    }
                    return Wire.Banner(buffer, length);
                }
                catch (Exception)
                {
                    return string.Empty;
                }
            }
        }

        /// <summary>TTL からの見当（経路の分だけ減るので、近い初めの値に寄せる）。</summary>
        public static string TtlHint(int ttl)
        {
            if (ttl <= 0) return string.Empty;
            if (ttl <= 64) return "64 から（Linux・UNIX・組み込みの機器に多い）";
            if (ttl <= 128) return "128 から（Windows に多い）";
            return "255 から（ネットワーク機器に多い）";
        }

        /// <summary>
        /// 種類の見当（2026-12-12 の 2。利用者のほかのスレッドの提案: TTL・MAC のメーカー・あいさつ・ポートから、スイッチ・プリンター・NAS・Windows などの見当を付ける）。
        /// 名乗り・メーカー・あいさつ・ポート・TTL の決まった手がかりだけで決め、根拠を括弧に書く。当てはまらなければ空。見当なので、確かめるのは名乗りや Web の画面で。
        /// </summary>
        public static string GuessOf(Device device)
        {
            var blob = string.Join(" ", new[] { device.Vendor }.Concat(device.Names).Concat(device.Models).Concat(device.Web).Concat(device.Banners).Concat(device.Services)).ToLowerInvariant();
            var ports = device.OpenPorts;
            Func<string, bool> has = word => blob.Contains(word);
            var ssh = device.Banners.FirstOrDefault(b => b.StartsWith("22: ", StringComparison.Ordinal)) ?? string.Empty;
            if (has("fortigate") || has("fortinet")) return "Fortinet の機器（FortiGate など）（名乗り・証明書・メーカーに Fortinet）";
            if (ssh.IndexOf("cisco", StringComparison.OrdinalIgnoreCase) >= 0) return "Cisco の機器（スイッチ・ルーターなど）（SSH のあいさつ）";
            if (ssh.IndexOf("mpssh", StringComparison.OrdinalIgnoreCase) >= 0) return "HPE の iLO（サーバーの管理口）（SSH のあいさつ mpSSH）";
            if (has("idrac")) return "Dell の iDRAC（サーバーの管理口）（名乗り・題）";
            if (ports.Contains(9100) || ports.Contains(515) || ports.Contains(631) || has("_ipp._tcp") || has("_printer._tcp") || has("_pdl-datastream") || has("printer") || has("multifunction"))
                return "プリンター・複合機（" + Because(ports, new[] { 9100, 515, 631 }, "印刷のポート・名乗り") + "）";
            if (ports.Contains(554) || has("onvif") || has("networkvideotransmitter")) return "カメラ・録画機（" + (ports.Contains(554) ? "RTSP（554）" : "ONVIF の名乗り") + "）";
            if (has("synology") || has("qnap") || has("buffalo") || has("i-o data") || has("terastation") || has("linkstation") || has("readynas")) return "NAS（メーカー・名乗り）";
            if (ports.Contains(88) && ports.Contains(389) && ports.Contains(445)) return "Windows の AD のドメインコントローラーかも（88・389・445）";
            if (ports.Contains(445) && (ports.Contains(135) || (device.Ttl > 64 && device.Ttl <= 128)))
                return "Windows" + (ports.Contains(3389) ? "（リモートデスクトップが開いている）" : string.Empty) + "（" + (ports.Contains(135) ? "135・445" : "445・TTL") + "）";
            if (has("apple")) return "Apple の機器（メーカー・名乗り）";
            if (device.Ttl > 128 && !ports.Contains(445)) return "ネットワーク機器（スイッチ・ルーター・AP など）かも（TTL " + device.Ttl + "）";
            if (device.Ttl > 0 && device.Ttl <= 64 && ports.Contains(22)) return "Linux・UNIX 系か、組み込みの機器（TTL " + device.Ttl + "・SSH）";
            return string.Empty;
        }

        private static string Because(SortedSet<int> ports, int[] wanted, string otherwise)
        {
            var hit = wanted.Where(ports.Contains).ToList();
            return hit.Count > 0 ? string.Join("・", hit) + " 番が開いている" : otherwise;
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
                    Collect(socket, TimeSpan.FromSeconds(2), cancel, (data, count, from) => ReadNetBios(data, count, from, device));
                }
            }
            catch (SocketException ex)
            {
                lock (notes) notes.Add("NetBIOS を尋ねられなかった（" + ex.Message + "）");
            }
        }

        /// <summary>NetBIOS の名前の一覧の答えを 1 つ読んで、送り手の機器に足す。</summary>
        public static void ReadNetBios(byte[] data, int count, IPEndPoint from, Func<uint, Device> device)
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
        }

        /// <summary>mDNS の答えを読んで機器に足す（名前.local のアドレスは、全部読んでから Finish で名前に）。</summary>
        public sealed class MdnsReader
        {
            private readonly Func<IPAddress, bool> _inRange;
            private readonly Func<uint, Device> _device;
            private readonly ConcurrentDictionary<string, uint> _names = new ConcurrentDictionary<string, uint>(StringComparer.OrdinalIgnoreCase);   // 名前.local → アドレス
            private readonly ConcurrentDictionary<string, string> _instances = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // サービスの実体 → ホスト名
            /// <summary>「_services._dns-sd._udp.local」の答えで分かったサービスの種類。</summary>
            public readonly ConcurrentDictionary<string, bool> Types = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            public MdnsReader(Func<IPAddress, bool> inRange, Func<uint, Device> device)
            {
                _inRange = inRange;
                _device = device;
            }

            public void Read(byte[] data, int count, IPEndPoint from)
            {
                uint sender;
                if (!IpText.ToNumber(from.Address, out sender) || !_inRange(from.Address)) return;
                var records = Wire.DnsAnswers(data, count);
                if (records.Count == 0) return;
                var found = _device(sender);
                lock (found) found.Found.Add("mDNS");
                foreach (var record in records)
                {
                    switch (record.Type)
                    {
                        case Wire.TypeA:
                            IPAddress address;
                            uint number;
                            if (IPAddress.TryParse(record.Data, out address) && IpText.ToNumber(address, out number) && _inRange(address)) _names[record.Name] = number;
                            break;
                        case Wire.TypePtr:
                            var reverse = Wire.FromReverseName(record.Name);
                            if (reverse != 0)
                            {
                                var host = _device(reverse);
                                lock (host) host.AddName("mDNS " + Wire.Clean(record.Data, 100));
                            }
                            else if (record.Name.Equals("_services._dns-sd._udp.local", StringComparison.OrdinalIgnoreCase)) Types[record.Data] = true;
                            else if (record.Name.StartsWith("_", StringComparison.Ordinal))
                            {
                                _instances.TryAdd(record.Data, string.Empty);
                                lock (found) found.Services.Add(ServiceOf(record.Name));
                            }
                            break;
                        case Wire.TypeSrv:
                            _instances[record.Name] = record.Data;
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
            }

            /// <summary>名前.local のアドレスが分かったものを、その機器の名前に。</summary>
            public void Finish()
            {
                foreach (var pair in _names)
                {
                    var host = _device(pair.Value);
                    lock (host) host.AddName("mDNS " + Wire.Clean(pair.Key, 100));
                }
            }
        }

        private static void Mdns(List<uint> hosts, ScanPlan plan, Func<IPAddress, bool> inRange, Func<uint, Device> device, List<string> notes, CancellationToken cancel)
        {
            try
            {
                using (var socket = Udp(plan.Local, true))
                {
                    var target = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
                    var reader = new MdnsReader(inRange, device);
                    Action<byte[], int, IPEndPoint> handle = reader.Read;
                    var types = reader.Types;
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
                    reader.Finish();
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
                    Collect(socket, TimeSpan.FromSeconds(3), cancel, (data, count, from) => ReadSsdp(data, count, from, inRange, device, locations));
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

        /// <summary>SSDP の答えを 1 つ読んで、送り手の機器に足す（機器の説明の場所は locations に）。</summary>
        public static void ReadSsdp(byte[] data, int count, IPEndPoint from, Func<IPAddress, bool> inRange, Func<uint, Device> device, ConcurrentDictionary<string, uint> locations)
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
            if (locations != null && LocationOf(location, from.Address)) locations.TryAdd(location, sender);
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
                    return UpnpText(buffer, length);
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>UPnP の機器の説明の答え（HTTP の頭と XML）を一言に。読めなければ空。</summary>
        public static string UpnpText(byte[] buffer, int length)
        {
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

        /// <summary>WS-Discovery の答えを 1 つ読んで、送り手の機器に足す。</summary>
        public static void ReadWsd(byte[] data, int count, IPEndPoint from, Func<IPAddress, bool> inRange, Func<uint, Device> device)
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
        }

        /// <summary>SNMP の答えを 1 つ読んで、送り手の機器に足す（id は送った頼みの番号）。</summary>
        public static void ReadSnmp(byte[] data, int count, IPEndPoint from, int id, Func<uint, Device> device)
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
        }

        private static void Wsd(ScanPlan plan, Func<IPAddress, bool> inRange, Func<uint, Device> device, List<string> notes, CancellationToken cancel)
        {
            try
            {
                using (var socket = Udp(plan.Local, true))
                {
                    Send(socket, Wire.WsdProbe(Guid.NewGuid()), new IPEndPoint(IPAddress.Parse("239.255.255.250"), 3702));
                    Collect(socket, TimeSpan.FromSeconds(3), cancel, (data, count, from) => ReadWsd(data, count, from, inRange, device));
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
                    var query = Wire.SnmpGet(SnmpId, "public", Wire.SnmpOids);
                    foreach (var host in hosts) Send(socket, query, new IPEndPoint(IpText.FromNumber(host), 161));
                    Collect(socket, TimeSpan.FromSeconds(2.5), cancel, (data, count, from) => ReadSnmp(data, count, from, SnmpId, device));
                }
            }
            catch (SocketException ex)
            {
                lock (notes) notes.Add("SNMP で尋ねられなかった（" + ex.Message + "）");
            }
        }
    }
}
