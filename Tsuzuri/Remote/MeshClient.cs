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

        /// <summary>
        /// 利用者が選んだときの写し（選ぶたびに別のもの）。許しは「この写しが、今も許しの並びにあるか」で確かめるので、
        /// 外してすぐ同じ端末を選び直しても、外す前に始まった操作の許しは戻らない（2026-12-15 のレビュー: 一覧を開いたまま外して選び直すと、同じものが使い回され、止めたはずの操作が続けられた）。
        /// </summary>
        public MeshDevice Selected()
        {
            return (MeshDevice)MemberwiseClone();
        }

        /// <summary>「端末を選ぶ」の一覧に出す 1 行（名前・グループ・OS・つながっているか）。</summary>
        public string Line
        {
            get { return Label + "  —  " + (Os.Length > 0 ? Os : Windows ? "Windows" : "Windows 以外") + (Online ? string.Empty : "（今つながっていない）"); }
        }

        /// <summary>
        /// 「端末を選ぶ」の絞り込みに合うか（2026-12-15。端末が多いので、打った字で絞る）。
        /// 空白で区切った語が全部、一覧の 1 行（Line）のどこかにあれば合う。大文字と小文字・全角と半角・ひらがなとカタカナは区別しない。空なら全部合う。
        /// </summary>
        public bool Matches(string query)
        {
            var line = Line;
            var compare = System.Globalization.CultureInfo.InvariantCulture.CompareInfo;
            const System.Globalization.CompareOptions loose = System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreWidth | System.Globalization.CompareOptions.IgnoreKanaType;
            foreach (var word in (query ?? string.Empty).Split(new[] { ' ', '\u3000', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                if (compare.IndexOf(line, word, loose) < 0) return false;
            return true;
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
    /// つながりを閉じても、端末ではコマンドが動き続ける。止めるのは MeshClient.RunningCommand（エージェントのコンソールで、動いているプロセスを止める。2026-12-11）。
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
        /// <summary>端末にログインしている人のセッションで動かした（MeshCentral の runAsUser 1。2026-12-11）。</summary>
        public bool AsUser;

        /// <summary>中継の口でのファイルの送り受け（端末の「一度に 1 つ」のコマンドの枠を使わない。2026-12-15）。</summary>
        public bool Tunnel;

        /// <summary>途中の様子（送り受けの進み具合。無ければ null）。</summary>
        public volatile string Progress;

        /// <summary>何回かに分けて動かす操作（「画面を撮る」など。MeshFiles）なら、その名前。1 つのコマンドなら null（2026-12-11）。Output は Tsuzuri の文。</summary>
        public string Operation;

        /// <summary>送るときに包んだ印（MeshClient.Wrap。答えの終わりの終了の様子を見つけて取り除く）。包んでいなければ null。</summary>
        internal string Marker;
        internal string ShellKind;
        private string _exit;

        /// <summary>終了の様子（「終了コード 0」など。分からなければ null: コマンドが exit で終えた・止めた・届かなかった）。</summary>
        public string Exit
        {
            get { return _done.IsSet ? _exit : null; }
        }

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
            if (output != null && Marker != null) output = MeshClient.Unwrap(output, Marker, ShellKind, out _exit);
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
    public static partial class MeshClient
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
        // 送る形（2026-12-11）

        /// <summary>
        /// 端末のシェルに渡す形にする。エージェント（agents/meshcore.js）は、コマンドをそのままシェルの標準入力に書き（後ろに exit）、出力を UTF-8 として読む。
        /// 本物の端末（日本語の Windows 11・PowerShell 5.1）で確かめると、標準入力と出力が Shift_JIS なので、コマンドに日本語があると PowerShell は済まずに止まり、
        /// 出力の日本語は消えるか化けた。{ } をまたぐかたまりも、標準入力から 1 行ずつ読まれて、閉じた所で止まった（2026-12-11。tools/mesh-live）。
        /// なので Windows では、コマンドを Base64 にして ASCII だけの PowerShell の 1 行で包み、出力を UTF-8 にさせ、丸ごと 1 つのスクリプトブロックとして動かす。
        /// cmd は、UTF-8 のバッチファイル（@echo off・chcp 65001）に書いて cmd /c で動かす（打った行やプロンプトが出力に混ざらない。for の変数は %%i）。
        /// 終わりに、改行と marker と終了の様子を書かせる（Unwrap で取り除く）。sh は、そのまま送り、終わりに $? を書かせる。
        /// </summary>
        /// <summary>
        /// 端末に送るコマンド（包んだ形）の上限（UTF-8 のバイト）。エージェントへの 1 つの頼みは 64KB ほどまでで、超えると答えも無く捨てられた
        /// （2026-12-11。本物の端末で、64000 字は届き、66000 字は届かなかった。tools/mesh-live --sizes）。頼みの JSON の分の余裕をみる。
        /// </summary>
        public const int MaxSentBytes = 60000;

        /// <summary>このコマンドを送ると、何バイトになるか（Start が包む形で）。MaxSentBytes を超えるものは Start が断る。</summary>
        public static int SentBytes(MeshDevice device, string shell, string command)
        {
            var type = ShellType(shell);
            var wrap = device.Windows ? type != 3 : type == 3;
            return Encoding.UTF8.GetByteCount(wrap ? Wrap(shell, command, "tsuzuri-end-000000000000:") : command ?? string.Empty);
        }

        public static string Wrap(string shell, string command, string marker)
        {
            var text = command ?? string.Empty;
            if (shell == "sh") return text.Replace("\r", string.Empty) + "\nprintf '\\n%s%s' '" + marker + "' \"$?\"";
            var head = "$ProgressPreference='SilentlyContinue';$tsuzuriU=New-Object Text.UTF8Encoding $false;[Console]::OutputEncoding=$tsuzuriU;$OutputEncoding=$tsuzuriU;$global:LASTEXITCODE=$null;";
            if (shell == "cmd")
            {
                var batch = "@echo off\r\nchcp 65001 >nul\r\n" + text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n") + "\r\n";
                // 止めた（-Cancel）コマンドのバッチファイルは、finally が動かずに残る。エージェントは一度に 1 つしか動かさないので、動かす前に残りを消す（2026-12-11 の本物の端末）
                return head + "Remove-Item -Path (Join-Path $env:windir 'Temp\\tsuzuri-" + new string('?', 32) + ".cmd') -Force -ErrorAction SilentlyContinue;" +
                       "$tsuzuriF=Join-Path $env:windir ('Temp\\tsuzuri-'+[Guid]::NewGuid().ToString('N')+'.cmd');" +
                       "[IO.File]::WriteAllText($tsuzuriF," + PowerShellString(batch) + ",$tsuzuriU);" +
                       "try{& $env:ComSpec /d /c ($tsuzuriF+' 2>&1')}finally{Remove-Item -LiteralPath $tsuzuriF -ErrorAction SilentlyContinue};" +
                       "[Console]::Out.Write([Environment]::NewLine+'" + marker + "'+$LASTEXITCODE)";
            }
            // エラーは $Error の増え方で数える（スクリプトブロックの中のエラーは、& のあとの $? に出ないことがあった。2026-12-11 の本物の端末）
            // throw・-ErrorAction Stop のエラーで止まると、印を書く所まで来なかった（2026-12-11 の見直し）。受け止めてエラーをそのまま出し、止まったことを印に書く
            return head + "$tsuzuriE=$Error.Count;$tsuzuriT=0;try{& ([ScriptBlock]::Create(" + PowerShellString(text) + "))}catch{$tsuzuriT=1;[Console]::Out.Write(($_|Out-String))};" +
                   "[Console]::Out.Write([Environment]::NewLine+'" + marker + "'+$LASTEXITCODE+'|'+($Error.Count-$tsuzuriE)+'|'+$tsuzuriT)";
        }

        /// <summary>
        /// 文を、ASCII だけの PowerShell の 1 行の式にする（値は元の文のまま。改行も）。
        /// 英数字と記号だけの文は、読める形（'行','行' を改行でつなぐ）にする: Base64 にして ScriptBlock で動かす形は、画面を撮る台本で
        /// Windows Defender（AMSI）に悪いものとして止められた（読める形なら通った。2026-12-11 の本物の端末）。MeshCentral のイベントの記録にも、動かしたものが読める形で残る。
        /// 日本語などを含む文は、そのまま送ると端末の PowerShell が止まる（2026-12-11）ので、UTF-8 の Base64 にする。
        /// </summary>
        public static string PowerShellString(string text)
        {
            text = text ?? string.Empty;
            if (text.All(c => c == '\r' || c == '\n' || c == '\t' || (c >= 0x20 && c < 0x7F)))
            {
                // 改行がどれも CRLF なら CRLF でつなぐ（行ごとに CR を足すと長くなる）
                var crlf = text.Contains("\r\n") && text.Replace("\r\n", string.Empty).IndexOfAny(new[] { '\r', '\n' }) < 0;
                // ほかの CR とタブは、字のまま残さず [char] で足す（1 行の式に制御文字を入れない）。+ は , より弱いので、足した行は括弧に入れる
                var lines = (crlf ? text.Replace("\r\n", "\n") : text).Split('\n').Select(line =>
                {
                    var quoted = "'" + line.Replace("'", "''").Replace("\r", "'+[char]13+'").Replace("\t", "'+[char]9+'") + "'";
                    return quoted.Contains("'+[char]") ? "(" + quoted + ")" : quoted;
                });
                return "((" + string.Join(",", lines) + ") -join " + (crlf ? "([char]13+[char]10))" : "[char]10)");
            }
            return "([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "')))";
        }

        /// <summary>Wrap で包んだコマンドの出力から、終わりの印と終了の様子を取り除く（exit に終了の様子。印が無ければ null: コマンドが exit で終えた・止めた）。</summary>
        public static string Unwrap(string output, string marker, string shell, out string exit)
        {
            exit = null;
            var at = output.LastIndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return output;
            var tail = output.Substring(at + marker.Length).Trim();
            var body = output.Substring(0, at);
            if (body.EndsWith("\r\n", StringComparison.Ordinal)) body = body.Substring(0, body.Length - 2);
            else if (body.EndsWith("\n", StringComparison.Ordinal)) body = body.Substring(0, body.Length - 1);
            if (shell == "powershell")
            {
                // 終了コード|エラーの数|エラーで止まったか（1）
                var parts = tail.Split('|');
                var code = parts.Length >= 2 ? parts[0] : string.Empty;
                var errors = parts.Length >= 2 ? parts[1] : tail;
                var stopped = parts.Length >= 3 && parts[2] == "1";
                exit = (stopped ? "PowerShell のエラー（throw か -ErrorAction Stop など）で途中で止まった（エラーは出力の終わりにある。$Error に増えたエラーは " + errors + " 個）"
                                : errors == "0" ? "PowerShell のエラーは出なかった" : "PowerShell のエラーが " + errors + " 個出た（-ErrorAction SilentlyContinue で伏せたもの・try/catch で受けたものも数える）") +
                       (code.Length > 0 ? "・最後に動いた外のプログラムの終了コード " + code : string.Empty);
            }
            else exit = tail.Length > 0 ? "終了コード " + tail : null;
            return body;
        }

        // ---------------------------------------------------------------
        // 1 回の頼みと答え（端末の様子・プロセス・サービスなど。2026-12-11）

        /// <summary>
        /// つないで requests を順に送り、answer が true を返す知らせ（JSON のオブジェクト）が届くまで待つ（届いたものを返す）。
        /// 届かなければ null（problem にわけ。証明書なら fingerprint）。answer が null なら、送るだけで、少し待ってから閉じる（答えの無い頼み。届いたかは分からない）。
        /// </summary>
        public static Dictionary<string, object> Exchange(MeshAccount account, IList<Dictionary<string, object>> requests, Func<Dictionary<string, object>, bool> answer, TimeSpan timeout, out string problem, out string fingerprint, Func<bool> stillAllowed = null)
        {
            var socket = Connect(account, out problem, out fingerprint);
            if (socket == null) return null;
            if (stillAllowed != null && !stillAllowed())
            {
                CloseQuietly(socket);
                problem = "つないでいる間に、利用者が「停止」を押したか、その端末を外した（何も送っていない）";
                return null;
            }
            try
            {
                using (var limit = new CancellationTokenSource(timeout))
                {
                    foreach (var request in requests) Send(socket, request, limit.Token);
                    if (answer == null)
                    {
                        // 答えの無い頼みは、サーバーが読む前に閉じないよう、ログインの答え（最初の知らせ）を 1 つ待ってから閉じる
                        Receive(socket, limit.Token);
                        CloseQuietly(socket);
                        return new Dictionary<string, object>();
                    }
                    while (true)
                    {
                        var message = Receive(socket, limit.Token);
                        if (message == null)
                        {
                            problem = "答えが届く前に、MeshCentral がつながりを切った";
                            return null;
                        }
                        if (Text(message, "action") == "close")
                        {
                            problem = CloseReason(message);
                            return null;
                        }
                        if (answer(message))
                        {
                            CloseQuietly(socket);
                            return message;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                problem = ex is OperationCanceledException ? "MeshCentral から " + (int)timeout.TotalSeconds + " 秒のうちに答えが届かなかった" : "MeshCentral とのやりとりに失敗した（" + Describe(ex) + "）";
                return null;
            }
            finally
            {
                socket.Dispose();
            }
        }

        /// <summary>
        /// 端末のエージェントが今動かしているコマンド（runcommands の子のプロセス。エージェントは一度に 1 つしか動かさない）の番号。動かしていなければ 0。分からなければ -1（problem にわけ）。
        /// エージェントのコンソール（eval。決まった式だけを送る）で尋ねるので、MeshCentral の「リモート操作」と「エージェントのコンソール」の権限が要る（2026-12-11。agents/meshcore.js の mesh.cmdchild）。
        /// </summary>
        /// <param name="stillAllowed">つないだあと・送る直前に尋ねる（false なら送らない。つないでいる間に利用者が「停止」を押した・選び直したとき）。</param>
        public static int RunningCommand(MeshAccount account, MeshDevice device, bool stop, out string problem, out string fingerprint, TimeSpan? timeout = null, Func<bool> stillAllowed = null)
        {
            var marker = "tsuzuri-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ":";
            // コンソールの引数は "…" で 1 つにまとめる（中の文字列は ' だけを使う）
            // Windows では、包みの PowerShell だけを止めると、子（cmd のバッチ・起こしたプログラム）は動き続けた（2026-12-11 の本物の端末）。taskkill /T で木ごと止める。
            // 場所の \ はコンソールの引数で崩れうるので / で書く
            var kill = !stop ? string.Empty : device.Windows
                ? "try{require('child_process').execFile(process.env['windir']+'/System32/taskkill.exe',['taskkill','/F','/T','/PID',''+p]).waitExit();}catch(e){}try{process.kill(p);}catch(e){}"
                : "process.kill(p);";
            var script = "(function(){var c=mesh.cmdchild;if(c==null)return '" + marker + "0';var p=c.pid;" + kill + "return '" + marker + "'+p;})()";
            var answer = Exchange(account, new[]
            {
                new Dictionary<string, object> { { "action", "msg" }, { "type", "console" }, { "nodeid", device.Id }, { "value", "eval \"" + script + "\"" } },
            }, message => Text(message, "action") == "msg" && Text(message, "type") == "console" && (Text(message, "value") ?? string.Empty).Contains(marker),
               timeout ?? TimeSpan.FromSeconds(15), out problem, out fingerprint, stillAllowed);
            if (answer == null)
            {
                if (problem != null && problem.Contains("秒のうちに答えが届かなかった"))
                    problem = "端末のエージェントが答えなかった（このアカウントに「エージェントのコンソール」と「リモート操作」の権限が無い・エージェントがつながっていない・古い版など）";
                return -1;
            }
            var value = Text(answer, "value");
            var start = value.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
            var digits = new string(value.Substring(start).TakeWhile(char.IsDigit).ToArray());
            int pid;
            if (!int.TryParse(digits, out pid))
            {
                problem = "端末のエージェントの答えを読めなかった";
                return -1;
            }
            return pid;
        }

        // ---------------------------------------------------------------
        // コマンドを動かす

        /// <summary>
        /// 端末でコマンドを 1 回動かす（MeshCentral の runcommands。reply で出力を受け取る。エージェントの権限（Windows は LocalSystem・ほかは root）で動く）。
        /// 送れなければ null（problem にわけ。証明書なら fingerprint）。送れたら、答えを待つ MeshRun（Wait で待つ）。
        /// </summary>
        /// <param name="stillAllowed">つないだあと・送る直前に尋ねる（false なら送らない。つないでいる間に利用者が「停止」を押した・選び直した・設定を変えたとき）。</param>
        public static MeshRun Start(MeshAccount account, MeshDevice device, string shell, string command, string owner, out string problem, out string fingerprint, Func<bool> stillAllowed = null, bool asUser = false)
        {
            var type = ShellType(shell);
            if (type == 0)
            {
                fingerprint = null;
                problem = "シェルは cmd・powershell・sh のどれか";
                return null;
            }
            if (SentBytes(device, shell, command) > MaxSentBytes)
            {
                fingerprint = null;
                problem = "コマンドが長すぎる（端末に送る形で " + MaxSentBytes + " バイトまで。英数字と記号だけならおよそ 55000 字。日本語などが 1 字でも入ると、英数字でおよそ 45000 字・日本語でおよそ 15000 字。送っていないので、端末では動いていない）";
                return null;
            }
            var socket = Connect(account, out problem, out fingerprint);
            if (socket == null) return null;
            if (stillAllowed != null && !stillAllowed())
            {
                CloseQuietly(socket);
                problem = "MeshCentral につないでいる間に、利用者が「停止」を押したか、その端末を外したか、設定を変えたので、送るのをやめた";
                return null;
            }
            var responseId = "tsuzuri-" + Guid.NewGuid().ToString("N");
            var run = new MeshRun { DeviceId = device.Id, DeviceName = device.Name, Owner = owner, Shell = shell, Command = command, Started = DateTime.Now, AsUser = asUser };
            var sent = command;
            if (device.Windows ? type != 3 : type == 3)
            {
                run.Marker = "tsuzuri-end-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ":";
                run.ShellKind = shell;
                sent = Wrap(shell, command, run.Marker);
                type = device.Windows ? 2 : 3;
            }
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                    Send(socket, new Dictionary<string, object>
                    {
                        { "action", "runcommands" }, { "nodeids", new List<object> { device.Id } }, { "type", (double)type }, { "cmds", sent },
                        { "runAsUser", asUser ? 1.0 : 0.0 }, { "reply", true }, { "responseid", responseId },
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
