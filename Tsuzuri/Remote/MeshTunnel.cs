using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TsuzuriMcp;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// 端末のエージェントとの中継のつながり（2026-12-15。利用者の希望: MeshCentral を AI ターミナルからフルに使えるように）。
    /// MeshCentral の Web の画面の「ターミナル」「ファイル」「デスクトップ」と同じ口（meshrelay.ashx）。つないだあとは、端末のエージェントと直に、文字かバイトの知らせをやりとりする。
    /// 送るのはどのスレッドからでもよい（1 つずつ順に送る）。読むのは 1 つのスレッドから。
    /// </summary>
    public sealed class MeshTunnel : IDisposable
    {
        private readonly ClientWebSocket _socket;
        private readonly object _sendGate = new object();
        private readonly byte[] _buffer = new byte[32768];
        private int _closed;

        /// <summary>MeshCentral がこのつながりを録っている（サーバーの設定。つないだときの知らせが「cr」）。</summary>
        public bool Recorded { get; internal set; }

        internal MeshTunnel(ClientWebSocket socket)
        {
            _socket = socket;
        }

        public bool Closed
        {
            get { return _closed != 0 || _socket.State != WebSocketState.Open; }
        }

        /// <summary>文字の知らせを送る。送れなければ false。</summary>
        public bool SendText(string text)
        {
            return Send(Encoding.UTF8.GetBytes(text ?? string.Empty), 0, -1, WebSocketMessageType.Text);
        }

        /// <summary>バイトの知らせを送る。送れなければ false。</summary>
        public bool SendBinary(byte[] data, int offset = 0, int count = -1)
        {
            return Send(data, offset, count, WebSocketMessageType.Binary);
        }

        private bool Send(byte[] data, int offset, int count, WebSocketMessageType type)
        {
            if (count < 0) count = data.Length - offset;
            try
            {
                lock (_sendGate)
                {
                    if (Closed) return false;
                    using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                        _socket.SendAsync(new ArraySegment<byte>(data, offset, count), type, true, limit.Token).GetAwaiter().GetResult();
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 1 つの知らせを読む。つながりが閉じた・切れた・token でやめたら false（token でやめると、つながりは使えなくなる）。
        /// text は、文字の知らせなら true。
        /// </summary>
        public bool Receive(out byte[] data, out bool text, CancellationToken token)
        {
            data = null;
            text = false;
            try
            {
                using (var message = new MemoryStream())
                {
                    WebSocketReceiveResult result;
                    do
                    {
                        result = _socket.ReceiveAsync(new ArraySegment<byte>(_buffer), token).GetAwaiter().GetResult();
                        if (result.MessageType == WebSocketMessageType.Close) return false;
                        message.Write(_buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);
                    data = message.ToArray();
                    text = result.MessageType == WebSocketMessageType.Text;
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// エージェントの知らせ（{"ctrlChannel":"102938","type":…}。届いたものが文字でもバイトでも）なら、その中身。ほかは null。
        /// 端末の出力の中に同じ形の文があっても、頭がぴったり同じときだけ（MeshCentral の meshctrl と同じ見分け方）。
        /// </summary>
        public static Dictionary<string, object> Control(byte[] data)
        {
            const string head = "{\"ctrlChannel\":\"102938\",\"type\":\"";
            if (data == null || data.Length < head.Length || data[0] != (byte)'{') return null;
            for (var i = 0; i < head.Length; i++) if (data[i] != (byte)head[i]) return null;
            try
            {
                return Json.Parse(Encoding.UTF8.GetString(data)) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>エージェントに送る知らせ（ctrlChannel の印を付けた JSON）。</summary>
        public bool SendControl(string type, Dictionary<string, object> fields = null)
        {
            var message = new Dictionary<string, object> { { "ctrlChannel", "102938" }, { "type", type } };
            if (fields != null) foreach (var pair in fields) message[pair.Key] = pair.Value;
            return SendText(Json.Write(message));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try
            {
                if (_socket.State == WebSocketState.Open)
                    using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                        _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, limit.Token).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
            _socket.Dispose();
        }
    }

    public static partial class MeshClient
    {
        /// <summary>中継の口の番号（MeshCentral の agents/meshcore.js）。</summary>
        public const int TunnelTerminal = 1, TunnelDesktop = 2, TunnelFiles = 5, TunnelPowerShell = 6, TunnelUserTerminal = 8, TunnelUserPowerShell = 9;

        /// <summary>エージェントが中継につながるのを待つ長さ（端末の側で、使っている人に許可を尋ねる設定のグループは、その答えを待つ）。</summary>
        public static TimeSpan TunnelWait = TimeSpan.FromSeconds(40);

        private static string RandomHex(int bytes)
        {
            var data = new byte[bytes];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(data);
            return BitConverter.ToString(data).Replace("-", string.Empty).ToLowerInvariant();
        }

        /// <summary>中継の口の場所（control.ashx の隣の meshrelay.ashx）。</summary>
        public static Uri RelayUri(Uri control, int protocol, string nodeId, string tunnelId, string cookie)
        {
            var builder = new UriBuilder(control);
            builder.Path = control.AbsolutePath.Substring(0, control.AbsolutePath.Length - "control.ashx".Length) + "meshrelay.ashx";
            builder.Query = "browser=1&p=" + protocol + "&nodeid=" + Uri.EscapeDataString(nodeId) + "&id=" + tunnelId + "&auth=" + Uri.EscapeDataString(cookie);
            return builder.Uri;
        }

        /// <summary>
        /// 端末のエージェントとの中継のつながりを開く（meshctrl の shell・upload・download と同じ手順）:
        /// control.ashx でログインの印（authcookie）をもらい、エージェントに「中継につなげ」と頼み（msg の tunnel）、自分も meshrelay.ashx につなぎ、両方がつながった知らせ（c か cr）を待ってから、
        /// 付け足し（options。端末の幅と行数など）と口の番号（protocol）を送る。
        /// 開けなければ null（problem にわけ。証明書なら fingerprint）。
        /// </summary>
        /// <param name="stillAllowed">つないだあと・エージェントに頼む直前に尋ねる（false なら頼まない。つないでいる間に利用者が「停止」を押した・端末を外したとき）。</param>
        public static MeshTunnel OpenTunnel(MeshAccount account, MeshDevice device, int protocol, Dictionary<string, object> options, out string problem, out string fingerprint, Func<bool> stillAllowed = null)
        {
            var control = Connect(account, out problem, out fingerprint);
            if (control == null) return null;
            ClientWebSocket relay = null;
            try
            {
                string cookie = null, rcookie = null;
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    Send(control, new Dictionary<string, object> { { "action", "authcookie" } }, limit.Token);
                    while (cookie == null)
                    {
                        var message = Receive(control, limit.Token);
                        if (message == null)
                        {
                            problem = "中継の印が届く前に、MeshCentral がつながりを切った（何も送っていない）";
                            return null;
                        }
                        var action = Text(message, "action");
                        if (action == "close")
                        {
                            problem = CloseReason(message) + "（何も送っていない）";
                            return null;
                        }
                        if (action != "authcookie") continue;
                        cookie = Text(message, "cookie");
                        rcookie = Text(message, "rcookie");
                        if (string.IsNullOrEmpty(cookie) || string.IsNullOrEmpty(rcookie))
                        {
                            problem = "MeshCentral が中継の印を返さなかった（何も送っていない）";
                            return null;
                        }
                    }
                }
                if (stillAllowed != null && !stillAllowed())
                {
                    problem = "MeshCentral につないでいる間に、利用者が「停止」を押したか、端末を外したか、設定を変えたので、やめた（何も送っていない）";
                    return null;
                }
                var tunnelId = RandomHex(6);
                var responseId = "tsuzuri-" + RandomHex(8);
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                    Send(control, new Dictionary<string, object>
                    {
                        { "action", "msg" }, { "nodeid", device.Id }, { "type", "tunnel" }, { "usage", 1.0 },
                        { "value", "*/meshrelay.ashx?p=" + protocol + "&nodeid=" + device.Id + "&id=" + tunnelId + "&rauth=" + rcookie },
                        { "responseid", responseId },
                    }, limit.Token);

                // エージェントへの頼みを MeshCentral が断ったら、その答えがこのつながりに届く（中継を待つ間、裏で読む）
                string refused = null;
                var watch = new CancellationTokenSource();
                var controlSocket = control;
                var watching = Task.Run(() =>
                {
                    try
                    {
                        while (true)
                        {
                            var message = Receive(controlSocket, watch.Token);
                            if (message == null) return;
                            if (Text(message, "action") == "close") { refused = CloseReason(message); return; }
                            if (Text(message, "responseid") != responseId) continue;
                            var result = Text(message, "result");
                            if (result != null && !string.Equals(result, "OK", StringComparison.OrdinalIgnoreCase)) { refused = RefusalReason(result); return; }
                        }
                    }
                    catch (Exception)
                    {
                    }
                });

                var controlUri = ControlUri(account.Url, out problem);
                var relayUri = RelayUri(controlUri, protocol, device.Id, tunnelId, cookie);
                relay = new ClientWebSocket();
                relay.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
#if NETCOREAPP
                var host = relayUri.Host;
                relay.Options.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) => Accept(host, certificate, errors);
#endif
                var tunnel = new MeshTunnel(relay);
                try
                {
                    using (var limit = new CancellationTokenSource(ConnectTimeout))
                        relay.ConnectAsync(relayUri, limit.Token).GetAwaiter().GetResult();
                    using (var limit = new CancellationTokenSource(TunnelWait))
                    {
                        while (true)
                        {
                            byte[] data;
                            bool text;
                            if (!tunnel.Receive(out data, out text, limit.Token))
                            {
                                watch.Cancel();
                                try { watching.Wait(TimeSpan.FromSeconds(1)); } catch (Exception) { }
                                problem = refused != null ? refused + "（端末では何も動いていない）"
                                    : limit.IsCancellationRequested
                                        ? "端末のエージェントが " + (int)TunnelWait.TotalSeconds + " 秒のうちに中継につながらなかった（端末が今つながっていない・このアカウントにその操作の権限が無い・端末の側で、使っている人が許可を断ったか答えなかった、など。端末では何も動いていない）"
                                        : "中継のつながりが、端末のエージェントとつながる前に切れた（このアカウントにその操作の権限が無い・端末が今つながっていない、など。端末では何も動いていない）";
                                tunnel.Dispose();
                                relay = null;
                                return null;
                            }
                            var word = Encoding.UTF8.GetString(data);
                            if (word == "c" || word == "cr")
                            {
                                tunnel.Recorded = word == "cr";
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    watch.Cancel();
                    problem = "MeshCentral の中継の口につなげなかった（" + Describe(ex) + "。端末では何も動いていない）";
                    tunnel.Dispose();
                    relay = null;
                    return null;
                }
                watch.Cancel();
                if (options != null && !tunnel.SendControl("options", options) || !tunnel.SendText(protocol.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                {
                    problem = "中継のつながりが、始める前に切れた（端末では何も動いていない）";
                    tunnel.Dispose();
                    relay = null;
                    return null;
                }
                relay = null;   // 渡す
                problem = null;
                return tunnel;
            }
            catch (Exception ex)
            {
                problem = ex is OperationCanceledException ? "MeshCentral が 20 秒のうちに答えなかった（何も送っていない）" : "MeshCentral とのやりとりに失敗した（" + Describe(ex) + "。端末では何も動いていない）";
                return null;
            }
            finally
            {
                if (relay != null) relay.Dispose();
                control.Dispose();
            }
        }

        // ---------------------------------------------------------------
        // 電源と端末の情報（control.ashx の 1 回の頼み。2026-12-15）

        /// <summary>
        /// 電源の操作（wake = LAN 越しに起こす・reset = 再起動・sleep = スリープ・off = 電源を切る）。MeshCentral が受けたら null、断ったらわけ。
        /// MeshCentral は「受けた」としか答えない（端末が実際に起きた・再起動したかは分からない）。
        /// </summary>
        public static string Power(MeshAccount account, MeshDevice device, string action, out string fingerprint, Func<bool> stillAllowed = null)
        {
            var responseId = "tsuzuri-" + RandomHex(8);
            Dictionary<string, object> request;
            string name;
            switch (action)
            {
                case "wake":
                    name = "wakedevices";
                    request = new Dictionary<string, object> { { "action", name }, { "nodeids", new List<object> { device.Id } }, { "responseid", responseId } };
                    break;
                case "off":
                case "reset":
                case "sleep":
                    name = "poweraction";
                    request = new Dictionary<string, object>
                    {
                        { "action", name }, { "nodeids", new List<object> { device.Id } }, { "actiontype", action == "off" ? 2.0 : action == "reset" ? 3.0 : 4.0 }, { "responseid", responseId },
                    };
                    break;
                default:
                    fingerprint = null;
                    return "電源の操作は wake・reset・sleep・off のどれか";
            }
            string problem;
            var answer = Exchange(account, new[] { request }, message => Text(message, "action") == name && Text(message, "responseid") == responseId, TimeSpan.FromSeconds(20), out problem, out fingerprint, stillAllowed);
            if (answer == null)
                return problem != null && problem.Contains("秒のうちに答えが届かなかった")
                    ? "MeshCentral が答えなかった（このアカウントにその端末の" + (action == "wake" ? "「端末を起こす」" : "「再起動・電源を切る」") + "の権限が無い・端末が見つからない、など。頼みが届いたかは分からない）"
                    : problem;
            var result = Text(answer, "result");
            if (result == null || string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase)) return null;
            // 起こす合図の答えは「Used 39 device(s) to send wake packets」（合図を送った、同じ LAN の端末の数。meshuser.js の wakedevices）。断りではない
            var used = System.Text.RegularExpressions.Regex.Match(result, @"^Used (\d+) device");
            if (name == "wakedevices" && used.Success)
                return used.Groups[1].Value == "0" ? "起こす合図を送れる端末が 0 台だった（同じ LAN でつながっているほかの端末が無い。ほかの端末からは合図は送られていない。MeshCentral のサーバーが端末と同じ LAN にあるときだけ、サーバーから送られていることがある）" : null;
            return RefusalReason(result);
        }

        /// <summary>
        /// 端末の詳しい情報（MeshCentral が覚えているもの: 機種・OS・ネットワーク・最後につながった時刻。端末には尋ねない）。読めたものだけを入れた表（action → 答え）。
        /// 何も読めなければ null（problem にわけ）。
        /// </summary>
        public static Dictionary<string, Dictionary<string, object>> Info(MeshAccount account, MeshDevice device, out string problem, out string fingerprint)
        {
            var wanted = new[] { "getsysinfo", "getnetworkinfo", "lastconnect" };
            var got = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            var requests = new List<Dictionary<string, object>>();
            foreach (var name in wanted) requests.Add(new Dictionary<string, object> { { "action", name }, { "nodeid", device.Id }, { "nodeinfo", true }, { "tag", "tsuzuri" } });
            Exchange(account, requests, message =>
            {
                var action = Text(message, "action");
                if (action != null && Array.IndexOf(wanted, action) >= 0 && Text(message, "nodeid") == device.Id && !got.ContainsKey(action)) got[action] = message;
                return got.Count == wanted.Length;
            }, TimeSpan.FromSeconds(15), out problem, out fingerprint);
            if (got.Count == 0) return null;
            problem = null;
            return got;
        }
    }
}
