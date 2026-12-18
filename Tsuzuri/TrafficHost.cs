using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using Tsuzuri.Traffic;

namespace Tsuzuri
{
    // 通信の解析の受け口（2026-12-18 に MainWindow から切り出した。前は MainWindow.Traffic.cs。Traffic/ は試験がまるごとコンパイルする、画面に頼らない部品の置き場なので、ここには置かない。2026-12-12。net.ps1 → パイプ（net→…）・MCP の net_*。中身は Traffic/TrafficHub.cs）。
    // 利用者の考え: 社内 SE の仕事で、LAN にどんな機器がいるか・ブラウザのページや共通ターミナルのコマンドがどこと通信しているかを解析する。
    // パケットの中身までは見ない（管理者の権限・ドライバは使わない）。AI は自分でコマンドを組んで解析してもよく、この道具を使ってもよい。
    // ブラウザの通信は、利用者が「AI に任せる」を押している間の記録だけ（BrowserView.DevTools.cs。任せていなければ断る）。
    internal static partial class TrafficHost
    {
        private static TrafficHub _traffic;
        private static readonly object TrafficGate = new object();

        internal static TrafficHub Hub
        {
            get
            {
                lock (TrafficGate)
                {
                    if (_traffic != null) return _traffic;
                    var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "net");
                    _traffic = new TrafficHub(folder)
                    {
                        Arp = WinNet.Arp,
                        ArpTable = WinNet.ArpTable,
                        Connections = WinNet.Connections,
                        ProcessName = WinNet.ProcessName,
                        TerminalPids = TrafficTerminalPids,
                        Browser = BrowserHost.BrowserTrafficSnapshot,
                    };
                    return _traffic;
                }
            }
        }

        /// <summary>Tsuzuri を終えるとき、動いている調べ・記録を止める（聞き耳の口を閉じる）。使っていなければ何もしない。</summary>
        internal static void StopTraffic()
        {
            TrafficHub hub;
            lock (TrafficGate) hub = _traffic;
            hub?.StopAll();
        }

        private static List<SharedTerminal> _trafficShells;
        private static DateTime _trafficShellsAt;

        /// <summary>全部の共通ターミナルの中のプロセスの番号（パイプのスレッドから）。
        /// 共通ターミナルの一覧は 2 秒ごとに画面のスレッドで取り直し、中のプロセスは毎回（0.25 秒ごと）ジョブに尋ねる。</summary>
        private static HashSet<int> TrafficTerminalPids()
        {
            List<SharedTerminal> shells;
            bool stale;
            lock (TrafficGate)
            {
                shells = _trafficShells;
                stale = shells == null || (DateTime.UtcNow - _trafficShellsAt).TotalSeconds >= 2;
            }
            if (stale)
            {
                try
                {
                    shells = Application.Current.Dispatcher.Invoke(new Func<List<SharedTerminal>>(() => TerminalsHost.SessionShells.ToList()), TimeSpan.FromSeconds(5)) as List<SharedTerminal>;
                }
                catch (Exception)
                {
                    shells = null;
                }
                lock (TrafficGate)
                {
                    _trafficShells = shells;
                    _trafficShellsAt = DateTime.UtcNow;
                }
            }
            var pids = new HashSet<int>();
            if (shells == null) return pids;
            foreach (var shell in shells)
            {
                try
                {
                    foreach (var pid in shell.ProcessIds()) pids.Add(pid);
                }
                catch (Exception)
                {
                    // 閉じた直後など
                }
            }
            return pids;
        }

        /// <summary>net.ps1 の頼み（パイプのスレッドで）。形は net→種類→会話の番号→引数（Base64）→数。答えは「ok・error」と Base64 で包んだ文。</summary>
        internal static string ServeTraffic(string request)
        {
            var fields = request.Split('\t');
            Func<int, string> field = index => fields.Length > index ? fields[index] : string.Empty;
            string argument;
            try
            {
                argument = Encoding.UTF8.GetString(Convert.FromBase64String(field(3)));
            }
            catch (FormatException)
            {
                return PipeAnswer.Make("error", "頼みを読めなかった（何もしていない）。");
            }
            try
            {
                return PipeAnswer.Make("ok", Hub.Handle(field(1), field(2), argument, field(4)));
            }
            catch (TrafficRefusal ex)
            {
                return PipeAnswer.Make("error", ex.Message);
            }
            catch (Exception ex)
            {
                return PipeAnswer.Make("error", "通信の解析の頼みを扱えなかった（" + ex.GetType().Name + " " + ex.Message + "）。-List で様子を見てから続ける。");
            }
        }
    }
}
