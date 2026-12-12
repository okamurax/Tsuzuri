using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Tsuzuri.Traffic
{
    /// <summary>聞き耳で、1 つの送り手（IP）から聞いたもの。</summary>
    public sealed class Heard
    {
        public string Ip = string.Empty;
        public DateTime First;
        public DateTime Last;
        public SortedDictionary<string, int> Counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        public List<string> Names = new List<string>();
        public List<string> Models = new List<string>();
        public SortedSet<string> Services = new SortedSet<string>(StringComparer.Ordinal);
        /// <summary>この機器がほかに尋ねていた名前（LLMNR・mDNS の問い合わせ。何を探しているか）。</summary>
        public List<string> Asked = new List<string>();
        public List<string> Locations = new List<string>();
        public bool Left;

        public void Add(List<string> list, string text, int max)
        {
            if (!string.IsNullOrEmpty(text) && !list.Contains(text) && list.Count < max) list.Add(text);
        }
    }

    /// <summary>
    /// 聞き耳（2026-12-12。通信の解析）。こちらからは何も送らず、機器が自分から流す知らせ（mDNS の名乗り・SSDP の NOTIFY・WS-Discovery の Hello と Bye・
    /// LLMNR の問い合わせ）をしばらく集める。問い合わせに答えない機器や、あとから来た・去った機器も分かる。
    /// 口（5353・1900・3702・5355）は Windows のほかの部品も使っているので、分け合う形（ReuseAddress）で開く。開けなかった口は、そのことを残す（その知らせは取れない）。
    /// 管理者の権限は使わない（パケットそのものを横から見ることはしない）。
    /// </summary>
    public sealed class Listener : IDisposable
    {
        private readonly IPAddress _local;
        private readonly List<Socket> _sockets = new List<Socket>();
        private readonly Dictionary<string, Heard> _heard = new Dictionary<string, Heard>(StringComparer.Ordinal);
        private readonly object _gate = new object();
        private readonly List<string> _notes = new List<string>();
        private readonly List<Thread> _threads = new List<Thread>();
        private CancellationTokenSource _stop = new CancellationTokenSource();

        public int Packets { get; private set; }

        /// <summary>1 つの送り手について覚える数・送り手の数の上限（流れ続けるネットワークで膨らまないように）。</summary>
        public const int SenderMax = 1000;

        public Listener(IPAddress local)
        {
            _local = local;
        }

        public List<string> Notes
        {
            get { lock (_gate) return _notes.ToList(); }
        }

        private static readonly Tuple<int, string, string>[] Ports =
        {
            Tuple.Create(5353, "224.0.0.251", "mDNS"),
            Tuple.Create(1900, "239.255.255.250", "SSDP"),
            Tuple.Create(3702, "239.255.255.250", "WS-Discovery"),
            Tuple.Create(5355, "224.0.0.252", "LLMNR"),
        };

        public void Start()
        {
            foreach (var port in Ports)
            {
                Socket socket = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    socket.Bind(new IPEndPoint(IPAddress.Any, port.Item1));
                    var group = IPAddress.Parse(port.Item2);
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, _local != null ? new MulticastOption(group, _local) : new MulticastOption(group));
                    _sockets.Add(socket);
                    var captured = socket;
                    var kind = port.Item3;
                    var thread = new Thread(() => Scanner.Collect(captured, TimeSpan.FromDays(1), _stop.Token, (data, count, from) => Take(kind, data, count, from))) { IsBackground = true, Name = "Tsuzuri listen " + kind };
                    _threads.Add(thread);
                    thread.Start();
                }
                catch (SocketException ex)
                {
                    if (socket != null) socket.Dispose();
                    lock (_gate) _notes.Add(port.Item3 + "（UDP " + port.Item1 + "）の口を開けなかったので、その知らせは取れていない（" + ex.Message + "）");
                }
            }
        }

        public void Stop()
        {
            _stop.Cancel();
            foreach (var socket in _sockets) socket.Dispose();
            _sockets.Clear();
        }

        public void Dispose()
        {
            Stop();
        }

        /// <summary>受け取った 1 つを読んで、送り手ごとにまとめる（試験からも呼ぶ）。</summary>
        public void Take(string kind, byte[] data, int count, IPEndPoint from)
        {
            uint number;
            if (!IpText.ToNumber(from.Address, out number)) return;
            if (_local != null && from.Address.Equals(_local)) return;   // 自分の知らせ
            var now = DateTime.Now;
            lock (_gate)
            {
                Packets++;
                Heard heard;
                var ip = IpText.Text(number);
                if (!_heard.TryGetValue(ip, out heard))
                {
                    if (_heard.Count >= SenderMax) return;
                    heard = new Heard { Ip = ip, First = now };
                    _heard[ip] = heard;
                }
                heard.Last = now;
                switch (kind)
                {
                    case "mDNS":
                    {
                        var records = Wire.DnsAnswers(data, count);
                        if (records.Count == 0)
                        {
                            Count(heard, "mDNS の問い合わせ");
                            foreach (var name in Wire.DnsQuestions(data, count).Take(3)) heard.Add(heard.Asked, "mDNS " + name, 10);
                            break;
                        }
                        Count(heard, "mDNS の名乗り");
                        foreach (var record in records)
                        {
                            if (record.Type == Wire.TypeA && record.Data == ip) heard.Add(heard.Names, "mDNS " + Wire.Clean(record.Name, 100), 10);
                            else if (record.Type == Wire.TypeSrv) { heard.Add(heard.Names, "mDNS " + Wire.Clean(record.Data, 100), 10); heard.Services.Add(Scanner.ServiceOf(record.Name)); }
                            else if (record.Type == Wire.TypePtr && record.Name.StartsWith("_", StringComparison.Ordinal) && !record.Name.StartsWith("_services.", StringComparison.Ordinal)) heard.Services.Add(Scanner.ServiceOf(record.Name));
                            else if (record.Type == Wire.TypeTxt) heard.Add(heard.Models, "mDNS " + Scanner.ModelOf(record.Data), 10);
                        }
                        heard.Models.RemoveAll(m => m == "mDNS ");
                        break;
                    }
                    case "SSDP":
                    {
                        var found = Wire.Ssdp(data, count);
                        if (found == null) break;
                        if (found.Kind == "問い合わせ") { Count(heard, "SSDP の問い合わせ"); heard.Add(heard.Asked, "SSDP " + found["ST"], 10); break; }
                        Count(heard, "SSDP の知らせ");
                        if (found["NTS"].IndexOf("byebye", StringComparison.OrdinalIgnoreCase) >= 0) heard.Left = true;
                        if (found["SERVER"].Length > 0) heard.Add(heard.Models, "SSDP サーバ " + found["SERVER"], 10);
                        if (found["NT"].StartsWith("urn:", StringComparison.OrdinalIgnoreCase)) heard.Add(heard.Models, "SSDP 種類 " + found["NT"].Replace("urn:schemas-upnp-org:", string.Empty), 10);
                        if (Scanner.LocationOf(found["LOCATION"], from.Address)) heard.Add(heard.Locations, found["LOCATION"], 3);
                        break;
                    }
                    case "WS-Discovery":
                    {
                        var found = Wire.Wsd(data, count);
                        if (found == null) break;
                        if (found.Kind == "問い合わせ") { Count(heard, "WS-Discovery の問い合わせ"); break; }
                        Count(heard, "WS-Discovery の" + (found.Kind == "去る" ? "去る知らせ" : "知らせ"));
                        if (found.Kind == "去る") heard.Left = true;
                        var summary = Wire.WsdSummary(found);
                        if (summary.Length > 0) heard.Add(heard.Models, "WS-Discovery " + summary, 10);
                        break;
                    }
                    case "LLMNR":
                    {
                        Count(heard, "LLMNR の問い合わせ");
                        foreach (var name in Wire.DnsQuestions(data, count).Take(3)) heard.Add(heard.Asked, "LLMNR " + name, 10);
                        break;
                    }
                }
            }
        }

        private static void Count(Heard heard, string what)
        {
            int count;
            heard.Counts.TryGetValue(what, out count);
            heard.Counts[what] = count + 1;
        }

        public List<Heard> Snapshot()
        {
            lock (_gate)
            {
                return _heard.Values.Select(h => new Heard
                {
                    Ip = h.Ip, First = h.First, Last = h.Last, Counts = new SortedDictionary<string, int>(h.Counts, StringComparer.Ordinal),
                    Names = h.Names.ToList(), Models = h.Models.ToList(), Services = new SortedSet<string>(h.Services, StringComparer.Ordinal),
                    Asked = h.Asked.ToList(), Locations = h.Locations.ToList(), Left = h.Left,
                }).OrderBy(h => IpText.SortKey(h.Ip)).ToList();
            }
        }
    }
}
