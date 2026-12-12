using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Traffic
{
    /// <summary>TCP・UDP の口 1 つ（Windows の表の 1 行）。UDP は相手が分からない（RemoteIp は空）。</summary>
    public sealed class ConnRow
    {
        public int Pid;
        public string Process = string.Empty;
        public bool Tcp;
        public string LocalIp = string.Empty;
        public int LocalPort;
        public string RemoteIp = string.Empty;
        public int RemotePort;
        public string State = string.Empty;
    }

    /// <summary>見張りの間に見た、1 つの相手（IP とポート）へのつながり。</summary>
    public sealed class ConnSeen
    {
        public string RemoteIp = string.Empty;
        public int RemotePort;
        public SortedSet<string> Processes = new SortedSet<string>(StringComparer.Ordinal);
        public SortedSet<string> States = new SortedSet<string>(StringComparer.Ordinal);
        /// <summary>見た手元のポート（つながりの数の見当。同じ口が続いていれば 1 つ）。</summary>
        public HashSet<int> LocalPorts = new HashSet<int>();
        public DateTime First;
        public DateTime Last;
        /// <summary>ESTABLISHED を一度でも見たか（SYN_SENT だけなら、つながらなかったかもしれない）。</summary>
        public bool Established;
    }

    /// <summary>見張りの間に見た、待ち受け（LISTEN）か UDP の口。</summary>
    public sealed class PortSeen
    {
        public bool Tcp;
        public string LocalIp = string.Empty;
        public int LocalPort;
        public SortedSet<string> Processes = new SortedSet<string>(StringComparer.Ordinal);
        public DateTime First;
        public DateTime Last;
    }

    /// <summary>
    /// 共通ターミナルで動いたコマンドのつながりを、時間を追って集める（2026-12-12。通信の解析）。Windows の TCP・UDP の表を短い間隔で読んで渡してもらい（WinNet）、
    /// 相手ごと・待ち受けの口ごとにまとめる。表を読む間隔より短いつながりは拾えない。ICMP（ping）は表に出ない。UDP は相手が分からない。
    /// 画面にも Windows にも頼らない（tools/traffic-check で確かめる）。
    /// </summary>
    public sealed class ConnTracker
    {
        private readonly Dictionary<string, ConnSeen> _remotes = new Dictionary<string, ConnSeen>(StringComparer.Ordinal);
        private readonly Dictionary<string, PortSeen> _ports = new Dictionary<string, PortSeen>(StringComparer.Ordinal);
        private readonly object _gate = new object();

        public int Reads { get; private set; }

        /// <summary>覚える相手・口の数の上限（膨らまないように。超えた分は数えるだけ）。</summary>
        public const int Max = 2000;

        public int Dropped { get; private set; }

        public void Observe(IEnumerable<ConnRow> rows, DateTime now)
        {
            lock (_gate)
            {
                Reads++;
                foreach (var row in rows)
                {
                    var process = string.IsNullOrEmpty(row.Process) ? "プロセス " + row.Pid : row.Process;
                    var remote = row.Tcp && row.RemoteIp.Length > 0 && row.RemoteIp != "0.0.0.0" && row.RemoteIp != "::" && row.State != "LISTEN";
                    if (remote)
                    {
                        var key = row.RemoteIp + "|" + row.RemotePort;
                        ConnSeen seen;
                        if (!_remotes.TryGetValue(key, out seen))
                        {
                            if (_remotes.Count >= Max) { Dropped++; continue; }
                            seen = new ConnSeen { RemoteIp = row.RemoteIp, RemotePort = row.RemotePort, First = now };
                            _remotes[key] = seen;
                        }
                        seen.Last = now;
                        seen.Processes.Add(process);
                        if (row.State.Length > 0) seen.States.Add(row.State);
                        if (row.State == "ESTABLISHED") seen.Established = true;
                        seen.LocalPorts.Add(row.LocalPort);
                    }
                    else
                    {
                        var key = (row.Tcp ? "tcp|" : "udp|") + row.LocalIp + "|" + row.LocalPort;
                        PortSeen seen;
                        if (!_ports.TryGetValue(key, out seen))
                        {
                            if (_ports.Count >= Max) { Dropped++; continue; }
                            seen = new PortSeen { Tcp = row.Tcp, LocalIp = row.LocalIp, LocalPort = row.LocalPort, First = now };
                            _ports[key] = seen;
                        }
                        seen.Last = now;
                        seen.Processes.Add(process);
                    }
                }
            }
        }

        public List<ConnSeen> Remotes()
        {
            lock (_gate)
            {
                return _remotes.Values.Select(r => new ConnSeen
                {
                    RemoteIp = r.RemoteIp, RemotePort = r.RemotePort, Processes = new SortedSet<string>(r.Processes, StringComparer.Ordinal), States = new SortedSet<string>(r.States, StringComparer.Ordinal),
                    LocalPorts = new HashSet<int>(r.LocalPorts), First = r.First, Last = r.Last, Established = r.Established,
                }).OrderBy(r => r.First).ToList();
            }
        }

        public List<PortSeen> Ports()
        {
            lock (_gate)
            {
                return _ports.Values.Select(p => new PortSeen { Tcp = p.Tcp, LocalIp = p.LocalIp, LocalPort = p.LocalPort, Processes = new SortedSet<string>(p.Processes, StringComparer.Ordinal), First = p.First, Last = p.Last })
                    .OrderBy(p => p.Tcp ? 0 : 1).ThenBy(p => p.LocalPort).ToList();
            }
        }
    }
}
