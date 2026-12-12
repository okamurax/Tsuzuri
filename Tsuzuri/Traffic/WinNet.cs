using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Tsuzuri.Traffic
{
    /// <summary>
    /// 通信の解析で Windows に頼る所（2026-12-12）。どれも管理者の権限は要らない（netstat -ano・arp -a と同じ表を読む・ARP を 1 つ送る）。
    /// ・ARP を送って MAC を聞く（SendARP）・ARP の表を読む（GetIpNetTable）
    /// ・TCP・UDP の口の一覧と、持ち主のプロセスの番号（GetExtendedTcpTable・GetExtendedUdpTable）
    /// Mac の試験では動かさない（コンパイルだけ）。
    /// </summary>
    public static class WinNet
    {
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(int destination, int source, byte[] mac, ref int length);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetIpNetTable(IntPtr table, ref int size, bool order);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);

        private const int AfInet = 2, AfInet6 = 23, TcpOwnerPidAll = 5, UdpOwnerPid = 1, ErrorInsufficientBuffer = 122;

        private static int Raw(uint address)
        {
            return BitConverter.ToInt32(IpText.FromNumber(address).GetAddressBytes(), 0);
        }

        /// <summary>ARP を送って MAC を聞く（答えが無ければ空。答えを待つ間、呼んだスレッドは止まる）。</summary>
        public static string Arp(uint target, uint source)
        {
            var mac = new byte[6];
            var length = mac.Length;
            try
            {
                return SendARP(Raw(target), source == 0 ? 0 : Raw(source), mac, ref length) == 0 && length >= 6 ? IpText.Mac(mac) : string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>Windows が覚えている ARP の表（IPv4 → MAC。消えかけ・全部あて・マルチキャストは除く）。</summary>
        public static Dictionary<uint, string> ArpTable()
        {
            var map = new Dictionary<uint, string>();
            var size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return map;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buffer, ref size, false) != 0) return map;
                var count = Marshal.ReadInt32(buffer);
                for (var i = 0; i < count; i++)
                {
                    var row = buffer + 4 + i * 24;
                    var length = Marshal.ReadInt32(row, 4);
                    var bytes = new byte[8];
                    Marshal.Copy(row + 8, bytes, 0, 8);
                    var address = new byte[4];
                    Marshal.Copy(row + 16, address, 0, 4);
                    var type = Marshal.ReadInt32(row, 20);
                    if (type == 2 || length < 6) continue;   // 2: 無効
                    var mac = IpText.Mac(bytes);
                    if (mac.Length == 0 || mac == "ff:ff:ff:ff:ff:ff" || mac.StartsWith("01:00:5e", StringComparison.Ordinal)) continue;
                    uint number;
                    if (IpText.ToNumber(new IPAddress(address), out number)) map[number] = mac;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return map;
        }

        private static readonly string[] States = { "", "CLOSED", "LISTEN", "SYN_SENT", "SYN_RCVD", "ESTABLISHED", "FIN_WAIT1", "FIN_WAIT2", "CLOSE_WAIT", "CLOSING", "LAST_ACK", "TIME_WAIT", "DELETE_TCB" };

        private static int Port(int raw)
        {
            var bytes = BitConverter.GetBytes(raw);
            return (bytes[0] << 8) | bytes[1];
        }

        /// <summary>TCP と UDP の口のうち、pids のプロセスのもの（IPv4 と IPv6）。</summary>
        public static List<ConnRow> Connections(ICollection<int> pids)
        {
            var rows = new List<ConnRow>();
            if (pids == null || pids.Count == 0) return rows;
            Read(true, AfInet, pids, rows);
            Read(true, AfInet6, pids, rows);
            Read(false, AfInet, pids, rows);
            Read(false, AfInet6, pids, rows);
            return rows;
        }

        private static void Read(bool tcp, int family, ICollection<int> pids, List<ConnRow> rows)
        {
            var size = 0;
            var result = tcp ? GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpOwnerPidAll, 0) : GetExtendedUdpTable(IntPtr.Zero, ref size, false, family, UdpOwnerPid, 0);
            if (result != ErrorInsufficientBuffer && result != 0) return;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                size += 4096;   // 読むまでに増えることがある
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    result = tcp ? GetExtendedTcpTable(buffer, ref size, false, family, TcpOwnerPidAll, 0) : GetExtendedUdpTable(buffer, ref size, false, family, UdpOwnerPid, 0);
                    if (result == ErrorInsufficientBuffer) continue;
                    if (result != 0) return;
                    var count = Marshal.ReadInt32(buffer);
                    var v6 = family == AfInet6;
                    var rowSize = tcp ? (v6 ? 56 : 24) : (v6 ? 28 : 12);
                    for (var i = 0; i < count; i++)
                    {
                        var row = buffer + 4 + i * rowSize;
                        var connection = new ConnRow { Tcp = tcp };
                        if (!v6 && tcp)
                        {
                            var state = Marshal.ReadInt32(row, 0);
                            connection.State = state >= 0 && state < States.Length ? States[state] : state.ToString();
                            connection.LocalIp = V4(Marshal.ReadInt32(row, 4));
                            connection.LocalPort = Port(Marshal.ReadInt32(row, 8));
                            connection.RemoteIp = V4(Marshal.ReadInt32(row, 12));
                            connection.RemotePort = Port(Marshal.ReadInt32(row, 16));
                            connection.Pid = Marshal.ReadInt32(row, 20);
                        }
                        else if (v6 && tcp)
                        {
                            connection.LocalIp = V6(row);
                            connection.LocalPort = Port(Marshal.ReadInt32(row, 20));
                            connection.RemoteIp = V6(row + 24);
                            connection.RemotePort = Port(Marshal.ReadInt32(row, 44));
                            var state = Marshal.ReadInt32(row, 48);
                            connection.State = state >= 0 && state < States.Length ? States[state] : state.ToString();
                            connection.Pid = Marshal.ReadInt32(row, 52);
                        }
                        else if (!v6)
                        {
                            connection.LocalIp = V4(Marshal.ReadInt32(row, 0));
                            connection.LocalPort = Port(Marshal.ReadInt32(row, 4));
                            connection.Pid = Marshal.ReadInt32(row, 8);
                        }
                        else
                        {
                            connection.LocalIp = V6(row);
                            connection.LocalPort = Port(Marshal.ReadInt32(row, 20));
                            connection.Pid = Marshal.ReadInt32(row, 24);
                        }
                        if (pids.Contains(connection.Pid)) rows.Add(connection);
                    }
                    return;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        private static string V4(int raw)
        {
            return new IPAddress(BitConverter.GetBytes(raw)).ToString();
        }

        private static string V6(IntPtr at)
        {
            var bytes = new byte[16];
            Marshal.Copy(at, bytes, 0, 16);
            var address = new IPAddress(bytes);
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
        }

        private static readonly Dictionary<int, string> Names = new Dictionary<int, string>();

        /// <summary>プロセスの名前（分からなければ「プロセス 番号」）。番号は使い回されるので、見張りの間だけ覚える（Forget で捨てる）。</summary>
        public static string ProcessName(int pid)
        {
            lock (Names)
            {
                string name;
                if (Names.TryGetValue(pid, out name)) return name;
                try
                {
                    using (var process = Process.GetProcessById(pid)) name = process.ProcessName + ".exe";
                }
                catch (Exception)
                {
                    name = "プロセス " + pid;
                }
                Names[pid] = name;
                return name;
            }
        }

        public static void Forget()
        {
            lock (Names) Names.Clear();
        }
    }
}
