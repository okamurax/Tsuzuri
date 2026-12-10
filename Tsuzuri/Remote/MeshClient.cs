using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TsuzuriMcp;

namespace Tsuzuri.Remote
{
    /// <summary>MeshCentral の端末（エージェントを入れた PC）。</summary>
    public sealed class MeshDevice
    {
        /// <summary>MeshCentral の番号（node/ドメイン/…）。</summary>
        public string Id;
        public string Name;
        /// <summary>デバイスグループの名前（分からなければ空）。</summary>
        public string Group = string.Empty;
        /// <summary>OS の説明（エージェントが知らせたもの。無ければ空）。</summary>
        public string Os = string.Empty;
        /// <summary>エージェントが今 MeshCentral につながっている。</summary>
        public bool Online;
        /// <summary>Windows のエージェント（cmd・powershell が使える。ほかは sh）。</summary>
        public bool Windows;

        public string Label
        {
            get { return (string.IsNullOrWhiteSpace(Name) ? "名前の無い端末" : Name) + (Group.Length > 0 ? "（" + Group + "）" : string.Empty); }
        }
    }

    /// <summary>つなぐ先とログイン（2 段階の認証を使うアカウントは、MeshCentral の「ログイントークン」のユーザーとパスワード）。</summary>
    public sealed class MeshAccount
    {
        /// <summary>MeshCentral の場所（https://mesh.example.com など。ドメインがあれば https://mesh.example.com/ドメイン/）。</summary>
        public string Url = string.Empty;
        public string User = string.Empty;
        public string Password = string.Empty;
        /// <summary>信頼すると決めた証明書の SHA-256（自分で作った証明書のサーバー。空なら、ふつうに確かめられる証明書だけ）。</summary>
        public string Pin = string.Empty;
    }

    /// <summary>
    /// 端末に送った 1 つのコマンド（2026-12-10。SPEC 19章「MeshCentral の端末」）。
    /// MeshCentral は、答えを、コマンドを送ったのと同じつながりにだけ返す。なので、送ったつながりを、答えが届くか、切れるか、MaxWait になるまで開けておく（頼んだ側が待つのをやめたあとも）。
    /// 止める仕組みは MeshCentral に無い（つながりを閉じても、端末ではコマンドが動き続ける）。
    /// </summary>
    public sealed class MeshRun
    {
        public string DeviceId;
        public string DeviceName;
        /// <summary>頼んだ会話の印。</summary>
        public string Owner;
        public string Shell;
        public string Command;
        public DateTime Started;

        private readonly ManualResetEventSlim _done = new ManualResetEventSlim(false);
        private readonly CancellationTokenSource _abandon = new CancellationTokenSource();
        private string _output;
        private string _problem;
        private DateTime _ended;

        /// <summary>答えが届いた・待つのをやめた（届かなかった）。</summary>
        public bool Done
        {
            get { return _done.IsSet; }
        }

        /// <summary>端末から届いた出力（届かなければ null）。</summary>
        public string Output
        {
            get { return _done.IsSet ? _output : null; }
        }

        /// <summary>答えが届かなかったわけ（MeshCentral が断った・つながりが切れたなど。届いていれば null）。</summary>
        public string Problem
        {
            get { return _done.IsSet ? _problem : null; }
        }

        public DateTime Ended
        {
            get { return _ended; }
        }

        /// <summary>頼んだ側に、答えを渡し終えた（遅れて届いた答えを、次の様子の頼みで 1 度だけ渡すため）。</summary>
        public bool Delivered;

        public bool Wait(TimeSpan timeout)
        {
            return _done.Wait(timeout);
        }

        private volatile string _abandonReason;

        /// <summary>答えを待つのをやめる（端末ではコマンドが動き続ける）。reason は、やめたわけ（答えの文に入る）。</summary>
        public void Abandon(string reason)
        {
            _abandonReason = reason;
            try
            {
                _abandon.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        internal string AbandonReason
        {
            get { return _abandonReason; }
        }

        internal CancellationToken AbandonToken
        {
            get { return _abandon.Token; }
        }

        internal void Finish(string output, string problem)
        {
            if (_done.IsSet) return;
            _output = output;
            _problem = problem;
            _ended = DateTime.Now;
            _done.Set();
        }
    }

    /// <summary>
    /// MeshCentral のサーバー（1.x。Apache 2.0）に、利用者の Web の画面と同じ口（control.ashx の WebSocket）でつなぎ、
    /// 端末の一覧を読む・端末でコマンドを 1 回動かして出力を受け取る（MeshCentral の meshctrl の listdevices・runcommand --reply と同じ頼み）。
    /// 画面には頼らない（Mac の試験 tools/mesh-check で、偽のサーバーにつないで動かす）。
    /// </summary>
    public static class MeshClient
    {
        /// <summary>頼んだ側が待つのをやめたあとも、答えを待ち続ける長さ。</summary>
        public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(60);

        public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

        /// <summary>シェルの名前と MeshCentral の番号（1 = cmd・2 = PowerShell・3 = Linux・BSD・macOS の sh）。</summary>
        public static int ShellType(string shell)
        {
            switch (shell)
            {
                case "cmd": return 1;
                case "powershell": return 2;
                case "sh": return 3;
                default: return 0;
            }
        }

        /// <summary>
        /// 利用者が書いた場所を、つなぐ口（wss://…/control.ashx）にする。https・wss・場所だけ（mesh.example.com:4430）を受ける。
        /// ws・http（暗号にしない）は、自分の PC（localhost・127.0.0.1・::1）のときだけ（パスワードを平文で流さない）。
        /// </summary>
        public static Uri ControlUri(string url, out string problem)
        {
            problem = null;
            var text = (url ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                problem = "MeshCentral の場所が空です";
                return null;
            }
            if (text.IndexOf("://", StringComparison.Ordinal) < 0) text = "https://" + text;
            Uri parsed;
            if (!Uri.TryCreate(text, UriKind.Absolute, out parsed) || parsed.Host.Length == 0)
            {
                problem = "MeshCentral の場所を読めません（https://mesh.example.com の形）";
                return null;
            }
            string scheme;
            switch (parsed.Scheme.ToLowerInvariant())
            {
                case "https":
                case "wss":
                    scheme = "wss";
                    break;
                case "http":
                case "ws":
                    if (!parsed.IsLoopback)
                    {
                        problem = "MeshCentral の場所が http（暗号にしない）です。パスワードが平文で流れるので、https の場所にしてください（http は、この PC の中のサーバーだけ）";
                        return null;
                    }
                    scheme = "ws";
                    break;
                default:
                    problem = "MeshCentral の場所は https://… の形にしてください";
                    return null;
            }
            var path = parsed.AbsolutePath;
            if (path.EndsWith("/control.ashx", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - "control.ashx".Length);
            if (!path.EndsWith("/", StringComparison.Ordinal)) path += "/";
            var builder = new UriBuilder(scheme, parsed.Host, parsed.Port, path + "control.ashx");
            if (parsed.IsDefaultPort) builder.Port = -1;
            return builder.Uri;
        }

        // ---------------------------------------------------------------
        // 証明書（MeshCentral は、自分で作った証明書のまま使うことが多い）

        /// <summary>
        /// 信頼すると決めた証明書（今の設定の場所と SHA-256 の組。1 つだけ）。.NET Framework では証明書の確かめが全体で 1 つなので、
        /// ほかのつなぎ先（WordPress など）や、前に設定していたサーバーには効かないよう、場所と組にし、つなぐたびに今の設定のものに替える（2026-12-10 のレビュー）。
        /// </summary>
        private static volatile Tuple<string, string> _pin;

        /// <summary>確かめられずに断った証明書（場所 → SHA-256）。利用者に「信頼するか」を尋ねるため。</summary>
        private static readonly ConcurrentDictionary<string, string> Rejected = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static volatile string _lastRejected;
#if !NETCOREAPP
        private static int _hooked;
#endif

        /// <summary>証明書の SHA-256（大文字の 16 進を : で区切ったもの。ブラウザの証明書の画面と同じ形）。</summary>
        public static string Fingerprint(X509Certificate certificate)
        {
            if (certificate == null) return null;
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(certificate.GetRawCertData());
                return string.Join(":", hash.Select(b => b.ToString("X2")));
            }
        }

        /// <summary>指紋を比べる形にする（: や空白を除き、大文字）。</summary>
        public static string NormalizePin(string pin)
        {
            return new string((pin ?? string.Empty).Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        }

        /// <summary>
        /// 証明書を受けるか。ふつうに確かめられる証明書はいつも受ける。確かめられない（自分で作った・名前が違う・期限切れ）ものは、信頼すると決めた指紋と同じときだけ。
        /// 断ったときは、その指紋を覚えておく（host が分かれば場所ごとに）。
        /// </summary>
        public static bool Accept(string host, X509Certificate certificate, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) return true;
            var fingerprint = Fingerprint(certificate);
            if (fingerprint == null) return false;   // 証明書が無い
            var pin = _pin;
            if (pin != null && pin.Item2 == NormalizePin(fingerprint) && (host == null || string.Equals(host, pin.Item1, StringComparison.OrdinalIgnoreCase))) return true;
            _lastRejected = fingerprint;
            if (!string.IsNullOrEmpty(host)) Rejected[host] = fingerprint;
            return false;
        }

        private static void Trust(MeshAccount account, Uri uri)
        {
            var pin = NormalizePin(account.Pin);
            _pin = pin.Length == 64 && uri != null ? Tuple.Create(uri.Host, pin) : null;
#if !NETCOREAPP
            // TLS の版は OS 任せ（SystemDefault）にしない（2026-12-10。ARM の Windows で x64 のエミュレーションで動く .NET Framework は、SystemDefault だと
            // 「SslProtocolType の値が無効」で握手の前に失敗し、「SSL/TLS のチャネルを作成できません」になった。WordPress・Google の接続と同じく TLS 1.2 を足す）
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // .NET Framework の ClientWebSocket は、全体の確かめ（ServicePointManager）を使う（本体の古い形の csproj は NETFRAMEWORK を定めないので、NETCOREAPP（Mac の試験の .NET 8）でないほうをこれにする）。ふつうに確かめられる証明書は今までどおり受けるので、ほかのつなぎ先（WordPress など）には効かない
            if (Interlocked.Exchange(ref _hooked, 1) == 0)
            {
                var previous = ServicePointManager.ServerCertificateValidationCallback;
                ServicePointManager.ServerCertificateValidationCallback = (sender, certificate, chain, errors) =>
                {
                    if (previous != null && previous(sender, certificate, chain, errors)) return true;
                    var request = sender as HttpWebRequest;
                    return Accept(request != null ? request.RequestUri.Host : null, certificate, errors);
                };
            }
#endif
        }

        // ---------------------------------------------------------------
        // つなぐ

        private static string Base64(string text)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? string.Empty));
        }

        /// <summary>
        /// つないでログインの見出しを送る。つなげなければ null（problem にわけ。証明書を確かめられなかったときは fingerprint にその指紋）。
        /// ログインが通ったかは、このあとの最初の答えで分かる（通らなければ、サーバーが「close」を送って切る）。
        /// </summary>
        private static ClientWebSocket Connect(MeshAccount account, out string problem, out string fingerprint)
        {
            fingerprint = null;
            var uri = ControlUri(account.Url, out problem);
            if (uri == null) return null;
            Trust(account, uri);   // ユーザーが空で断るときも、前の設定の指紋を残さない
            if (string.IsNullOrEmpty(account.User) || string.IsNullOrEmpty(account.Password))
            {
                problem = "MeshCentral のユーザーかパスワードが空です（「設定…」で入れる）";
                return null;
            }
            Rejected.TryRemove(uri.Host, out fingerprint);
            fingerprint = null;
            _lastRejected = null;
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("x-meshauth", Base64(account.User) + "," + Base64(account.Password));
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
#if NETCOREAPP
            var host = uri.Host;
            socket.Options.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) => Accept(host, certificate, errors);
#endif
            try
            {
                using (var timeout = new CancellationTokenSource(ConnectTimeout))
                    socket.ConnectAsync(uri, timeout.Token).GetAwaiter().GetResult();
                return socket;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                string rejected;
                if (Rejected.TryRemove(uri.Host, out rejected)) fingerprint = rejected;
                else if (uri.Scheme == "wss" && IsCertificateProblem(ex)) fingerprint = _lastRejected;
                problem = fingerprint != null
                    ? "MeshCentral のサーバーの証明書を確かめられません（自分で作った証明書など）"
                    : ex is OperationCanceledException
                        ? "MeshCentral に " + (int)ConnectTimeout.TotalSeconds + " 秒のうちにつなげませんでした（" + uri.Host + "）"
                        : "MeshCentral につなげませんでした（" + uri.Host + "。" + Describe(ex) + "）";
                return null;
            }
        }

        private static bool IsCertificateProblem(Exception ex)
        {
            for (var inner = ex; inner != null; inner = inner.InnerException)
            {
                if (inner is System.Security.Authentication.AuthenticationException) return true;
                var web = inner as WebException;
                if (web != null && web.Status == WebExceptionStatus.TrustFailure) return true;
            }
            return false;
        }

        private static string Describe(Exception ex)
        {
            var parts = new List<string>();
            for (var inner = ex; inner != null && parts.Count < 3; inner = inner.InnerException)
                if (!parts.Contains(inner.Message)) parts.Add(inner.Message);
            return string.Join(" / ", parts);
        }

        private static void Send(ClientWebSocket socket, Dictionary<string, object> message, CancellationToken token)
        {
            var bytes = Encoding.UTF8.GetBytes(Json.Write(message));
            socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).GetAwaiter().GetResult();
        }

        /// <summary>1 つの知らせ（JSON のオブジェクト）を読む。つながりが閉じたら null。JSON でない・オブジェクトでないものは飛ばす。</summary>
        private static Dictionary<string, object> Receive(ClientWebSocket socket, CancellationToken token)
        {
            var buffer = new byte[16384];
            while (true)
            {
                using (var message = new MemoryStream())
                {
                    WebSocketReceiveResult result;
                    do
                    {
                        result = socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).GetAwaiter().GetResult();
                        if (result.MessageType == WebSocketMessageType.Close) return null;
                        message.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);
                    if (result.MessageType != WebSocketMessageType.Text) continue;
                    try
                    {
                        var parsed = Json.Parse(Encoding.UTF8.GetString(message.ToArray())) as Dictionary<string, object>;
                        if (parsed != null) return parsed;
                    }
                    catch (FormatException)
                    {
                    }
                }
            }
        }

        private static string Text(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) && value is string ? (string)value : null;
        }

        /// <summary>サーバーが切るときの知らせ（{"action":"close","cause":…}）のわけ。</summary>
        public static string CloseReason(Dictionary<string, object> message)
        {
            var cause = Text(message, "cause");
            var msg = Text(message, "msg");
            switch (cause)
            {
                case "noauth":
                    if (msg == "tokenrequired") return "MeshCentral のアカウントが 2 段階の認証を求めている。MeshCentral の「マイアカウント」の「ログイントークン」で作ったユーザーとパスワードを、「設定…」に入れる";
                    if (msg == "nokey") return "MeshCentral の場所に、ログインの鍵（?key=…）が要る";
                    return "MeshCentral にログインできなかった（ユーザーかパスワードが違う。「設定…」で直す）";
                case "locked":
                    return "MeshCentral のアカウントが止められている（管理者に尋ねる）";
                case "banned":
                    return "ログインの失敗が続いたので、MeshCentral がしばらくつなぐのを断っている";
                default:
                    return cause == null && msg == null ? "MeshCentral がつながりを切った（わけ無し）"
                        : "MeshCentral がつながりを切った（MeshCentral から届いたわけ（外の文）: " + Outside((cause ?? string.Empty) + (msg != null ? " " + msg : string.Empty)) + "）";
            }
        }

        /// <summary>
        /// 端末を見分ける印（「#」と 16 進の 6 字。MeshCentral の番号から作る。同じ名前の端末を見分けるため。2026-12-10 のレビュー:
        /// 名前だけで照らし合わせていたので、話しかけられたあとで同じ名前の別の端末が選ばれると、前の端末のつもりのコマンドがその端末に届いた）。
        /// </summary>
        public static string Mark(string id)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(id ?? string.Empty));
                return "#" + BitConverter.ToString(hash, 0, 3).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        /// <summary>AI に渡す端末の呼び名（名前（Outside の形）と、空白と印）。今の状態の「端末「…」」の中と、答えの文に使う。</summary>
        public static string Shown(string name, string id)
        {
            return Outside(name) + " " + Mark(id);
        }

        /// <summary>頼みの端末（asked。今の状態から写したもの）が、この端末か。名前と印の両方が合うときだけ（名前は Outside の形でも、元の名前でもよい）。</summary>
        public static bool SameDevice(string asked, MeshDevice device)
        {
            if (device == null) return false;
            asked = (asked ?? string.Empty).Trim();
            // 名前が空の端末は「 #印」になるので、比べる側も前後の空白を除く
            return asked.Length > 0 && (asked == Shown(device.Name, device.Id).Trim() || asked == ((device.Name ?? string.Empty).Trim() + " " + Mark(device.Id)).Trim());
        }

        /// <summary>
        /// 外から届いた短い文（端末の名前・サーバーのわけ）を、AI に渡す文の中に埋められる形にする: 改行を空白に、
        /// 括弧（「」『』（）()）を別の字に替え（埋めた文の区切りをまねて、Tsuzuri の文の続きに見せられないように）、200 字までにする。
        /// </summary>
        public static string Outside(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var plain = new StringBuilder(text.Length);
            foreach (var c in text)
            {
                switch (c)
                {
                    case '\r': case '\n': case '\t': plain.Append(' '); break;
                    case '「': case '『': case '（': case '(': plain.Append('['); break;
                    case '」': case '』': case '）': case ')': plain.Append(']'); break;
                    default: plain.Append(char.IsControl(c) ? ' ' : c); break;
                }
            }
            var result = plain.ToString().Trim();
            return result.Length > 200 ? result.Substring(0, 200) + "…" : result;
        }

        /// <summary>サーバーがコマンドを断ったときの答え（{"action":"runcommands","result":…}）のわけ。</summary>
        public static string RefusalReason(string result)
        {
            switch (result)
            {
                case "Access denied":
                    return "この MeshCentral のアカウントには、この端末でコマンドを動かす権限（リモートコマンド）が無い（MeshCentral の管理者に権限を足してもらう）";
                case "Agent not connected":
                    return "端末のエージェントが MeshCentral につながっていない（電源が切れている・ネットワークに出ていない・エージェントが止まっているなど）";
                case "Invalid nodeid":
                case "Invalid domain":
                    return "端末が見つからない（MeshCentral から消された・このアカウントから見えなくなった）";
                case "Invalid command type":
                    return "この端末では、そのシェルは使えない（Windows の端末は cmd か powershell、ほかの端末は sh）";
                default:
                    return result == null ? "MeshCentral が断った（わけ無し）" : "MeshCentral が断った（MeshCentral から届いたわけ（外の文）: " + Outside(result) + "）";
            }
        }

        // ---------------------------------------------------------------
        // 端末の一覧

        /// <summary>このアカウントから見える端末の一覧（つながっているものが先）。読めなければ null（problem にわけ。証明書なら fingerprint）。</summary>
        public static List<MeshDevice> Devices(MeshAccount account, out string problem, out string fingerprint)
        {
            var socket = Connect(account, out problem, out fingerprint);
            if (socket == null) return null;
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    Send(socket, new Dictionary<string, object> { { "action", "meshes" }, { "responseid", "tsuzuri-meshes" } }, timeout.Token);
                    Send(socket, new Dictionary<string, object> { { "action", "nodes" }, { "responseid", "tsuzuri-nodes" } }, timeout.Token);
                    var groups = new Dictionary<string, string>(StringComparer.Ordinal);
                    while (true)
                    {
                        var message = Receive(socket, timeout.Token);
                        if (message == null)
                        {
                            problem = "端末の一覧が届く前に、MeshCentral がつながりを切った";
                            return null;
                        }
                        var action = Text(message, "action");
                        if (action == "close")
                        {
                            problem = CloseReason(message);
                            return null;
                        }
                        if (action == "meshes")
                        {
                            object meshes;
                            if (message.TryGetValue("meshes", out meshes) && meshes is List<object>)
                                foreach (var mesh in ((List<object>)meshes).OfType<Dictionary<string, object>>())
                                {
                                    var id = Text(mesh, "_id");
                                    if (id != null) groups[id] = Text(mesh, "name") ?? string.Empty;
                                }
                        }
                        else if (action == "nodes" && Text(message, "responseid") == "tsuzuri-nodes")
                        {
                            object nodes;
                            if (!message.TryGetValue("nodes", out nodes) || !(nodes is Dictionary<string, object>))
                            {
                                problem = (Text(message, "result") == null ? "MeshCentral が端末の一覧を返さなかった（わけ無し）" : "MeshCentral が端末の一覧を返さなかった（MeshCentral から届いたわけ（外の文）: " + Outside(Text(message, "result")) + "）");
                                return null;
                            }
                            var list = new List<MeshDevice>();
                            foreach (var pair in (Dictionary<string, object>)nodes)
                            {
                                var items = pair.Value as List<object>;
                                if (items == null) continue;
                                string group;
                                groups.TryGetValue(pair.Key, out group);
                                foreach (var node in items.OfType<Dictionary<string, object>>())
                                {
                                    var device = ToDevice(node, group);
                                    if (device != null) list.Add(device);
                                }
                            }
                            CloseQuietly(socket);
                            return list.OrderBy(device => device.Online ? 0 : 1).ThenBy(device => device.Group, StringComparer.CurrentCultureIgnoreCase)
                                       .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                problem = ex is OperationCanceledException ? "MeshCentral が 30 秒のうちに端末の一覧を返さなかった" : "端末の一覧を読めなかった（" + Describe(ex) + "）";
                return null;
            }
            finally
            {
                socket.Dispose();
            }
        }

        private static void CloseQuietly(ClientWebSocket socket)
        {
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                    socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, timeout.Token).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }

        private static MeshDevice ToDevice(Dictionary<string, object> node, string group)
        {
            var id = Text(node, "_id");
            if (id == null) return null;
            object conn;
            var connected = node.TryGetValue("conn", out conn) && conn is double && (((long)(double)conn) & 1) != 0;
            object agent;
            var agentId = -1L;
            if (node.TryGetValue("agent", out agent) && agent is Dictionary<string, object>)
            {
                object value;
                if (((Dictionary<string, object>)agent).TryGetValue("id", out value) && value is double) agentId = (long)(double)value;
            }
            return new MeshDevice
            {
                Id = id,
                Name = Text(node, "name") ?? id,
                Group = group ?? string.Empty,
                Os = Text(node, "osdesc") ?? string.Empty,
                Online = connected,
                // MeshCentral が Windows のエージェントとみなす番号（meshuser.js の runcommands と同じ）
                Windows = (agentId > 0 && agentId < 5) || (agentId > 41 && agentId < 44),
            };
        }

        // ---------------------------------------------------------------
        // コマンドを動かす

        /// <summary>
        /// 端末でコマンドを 1 回動かす（MeshCentral の runcommands。reply で出力を受け取る。エージェントの権限（Windows は LocalSystem・ほかは root）で動く）。
        /// 送れなければ null（problem にわけ。証明書なら fingerprint）。送れたら、答えを待つ MeshRun（Wait で待つ）。
        /// </summary>
        /// <param name="stillAllowed">つないだあと・送る直前に尋ねる（false なら送らない。つないでいる間に利用者が「停止」を押した・選び直した・設定を変えたとき）。</param>
        public static MeshRun Start(MeshAccount account, MeshDevice device, string shell, string command, string owner, out string problem, out string fingerprint, Func<bool> stillAllowed = null)
        {
            var type = ShellType(shell);
            if (type == 0)
            {
                fingerprint = null;
                problem = "シェルは cmd・powershell・sh のどれか";
                return null;
            }
            var socket = Connect(account, out problem, out fingerprint);
            if (socket == null) return null;
            if (stillAllowed != null && !stillAllowed())
            {
                CloseQuietly(socket);
                problem = "MeshCentral につないでいる間に、利用者が「停止」を押したか、端末を選び直したか、設定を変えたので、送るのをやめた";
                return null;
            }
            var responseId = "tsuzuri-" + Guid.NewGuid().ToString("N");
            var run = new MeshRun { DeviceId = device.Id, DeviceName = device.Name, Owner = owner, Shell = shell, Command = command, Started = DateTime.Now };
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                    Send(socket, new Dictionary<string, object>
                    {
                        { "action", "runcommands" }, { "nodeids", new List<object> { device.Id } }, { "type", (double)type }, { "cmds", command },
                        { "runAsUser", 0.0 }, { "reply", true }, { "responseid", responseId },
                    }, timeout.Token);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                problem = "MeshCentral にコマンドを送れなかった（" + Describe(ex) + "。送れていないので、端末では動いていない）";
                return null;
            }
            Task.Run(() => Listen(socket, run, responseId));
            return run;
        }

        /// <summary>答えを待つ（送ったつながりで。届く・切れる・MaxWait・やめる まで）。</summary>
        private static void Listen(ClientWebSocket socket, MeshRun run, string responseId)
        {
            try
            {
                using (var limit = new CancellationTokenSource(MaxWait))
                using (var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, run.AbandonToken))
                {
                    while (true)
                    {
                        var message = Receive(socket, either.Token);
                        if (message == null)
                        {
                            run.Finish(null, "答えが届く前に、MeshCentral とのつながりが切れた（端末でコマンドが動いたか・済んだかは分からない）");
                            return;
                        }
                        var action = Text(message, "action");
                        if (action == "close")
                        {
                            // ログインの断り（noauth・locked・banned）は頼みを読む前に切るので、動いていない。ほかのわけは、送ったあとなので分からない
                            var cause = Text(message, "cause");
                            run.Finish(null, CloseReason(message) + (cause == "noauth" || cause == "locked" || cause == "banned"
                                ? "（コマンドは動いていない）" : "（端末でコマンドが動いたか・済んだかは分からない）"));
                            return;
                        }
                        if (Text(message, "responseid") != responseId) continue;
                        if (action == "msg" && Text(message, "type") == "runcommands")
                        {
                            object result;
                            message.TryGetValue("result", out result);
                            run.Finish(result as string ?? string.Empty, null);
                            CloseQuietly(socket);
                            return;
                        }
                        if (action == "runcommands")
                        {
                            run.Finish(null, RefusalReason(Text(message, "result")) + "（コマンドは動いていない）");
                            return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                run.Finish(null, run.AbandonToken.IsCancellationRequested
                    ? (run.AbandonReason ?? "頼まれた") + "ので、答えを待つのをやめた（端末でコマンドが動いたか・済んだかは分からない。動き続けているかもしれない）"
                    : ex is OperationCanceledException
                        ? (int)MaxWait.TotalMinutes + " 分待っても答えが届かなかったので、待つのをやめた（端末でコマンドが動いたか・済んだかは分からない）"
                        : "答えを待つ間に失敗した（" + Describe(ex) + "。端末でコマンドが動いたか・済んだかは分からない）");
            }
            finally
            {
                socket.Dispose();
            }
        }
    }
}
