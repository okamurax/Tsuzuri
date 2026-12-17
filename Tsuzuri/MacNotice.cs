using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tsuzuri
{
    /// <summary>
    /// Tsuzuri の通知（予定・新しいメール・Mattermost・AI ターミナルの許可待ち）を、Mac の側の受け口に渡す（2026-12-15。利用者の希望）。
    /// Windows の吹き出しは Windows の画面にしか出ず、数秒で消える。Mac で常に動いている利用者のプログラムが、自分のタスクバーに出して音を鳴らす。
    /// 受け口は Tsuzuri の外のもの（このリポジトリには無い）。決まりは SPEC「通知を Mac に渡す」。
    /// ・Mac の側が link.txt（1 行目 zero-reach-notify http 1・ポート・合言葉・アドレス）を置く。Windows からは共有フォルダ越しに読む
    /// ・通知 1 件ごとに HTTP の POST（/notify。頭に合言葉と版、中身は 1 行の JSON）。200 で中身が ok なら渡せた
    /// ・渡せなかったら false（呼ぶ側が Windows の吹き出しで出す。受け口を入れていない・Mac の側が止まっているときに、通知が黙って消えないように）
    /// ・通知の中身（差出人・件名・チャットの文）は、ここではファイルにもログにも書かない
    /// ・Mac で通知を押したら、受け口が WebSocket（/events。つなぎっぱなし）で id を返し、Tsuzuri がその通知の画面を開く（2026-12-17。MacNoticeEvents）
    /// </summary>
    internal static class MacNotice
    {
        /// <summary>Mac の受け口が link.txt を置くフォルダ（Windows から見た場所）。</summary>
        public const string DefaultFolder = @"\\Mac\Home\Library\Application Support\ZeroReachNotify";

        /// <summary>link.txt の 1 行目。版が上がって形が変わったら、古い Tsuzuri は渡さずに Windows の側に出す。</summary>
        public const string Header = "zero-reach-notify http 1";

        /// <summary>つないで答えが返るまで待つ長さ（ミリ秒）。VM と Mac の間なので、普通はすぐ返る。</summary>
        private const int Wait = 3000;

        private static readonly object Gate = new object();

        /// <summary>link.txt を確かめるのにこれより掛かったら、共有フォルダが見えていないと見て、しばらく確かめない。</summary>
        private static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan SlowSkip = TimeSpan.FromMinutes(1);
        private static string _slowFolder;
        private static DateTime _slowUntil;
        private static Task _tail = Task.FromResult(0);

        /// <summary>渡せた（受け口が動いている）。MacNoticeEvents が、つながっていなければすぐつなぎに行く（受け口が動き出してから 1 分待たないように）。</summary>
        public static event Action Delivered;

        /// <summary>
        /// 裏で渡す（届いた順のまま、1 件ずつ）。渡せなかったら failed を裏のスレッドで呼ぶ（呼ぶ側が画面のスレッドに移す）。
        /// clicked は、Mac でその通知を押したとき（受け口が /events で id を返したとき。Clicked で取り出す）。
        /// </summary>
        public static void Post(string folder, string kind, string title, string text, Action clicked, Action failed)
        {
            lock (Gate)
            {
                _tail = _tail.ContinueWith(delegate
                {
                    var sent = false;
                    var id = NewId();
                    if (clicked != null) Remember(id, clicked);
                    try
                    {
                        sent = Send(folder, id, kind, title, text);
                    }
                    catch (Exception)
                    {
                    }
                    if (sent)
                    {
                        var delivered = Delivered;
                        if (delivered != null)
                        {
                            try
                            {
                                delivered();
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }
                    else Forget(id);
                    if (sent || failed == null) return;
                    try
                    {
                        failed();
                    }
                    catch (Exception)
                    {
                    }
                }, TaskScheduler.Default);
            }
        }

        /// <summary>1 件を渡す（呼んだスレッドで、済むまで待つ）。Mac の側が 200 と ok を返したら true。</summary>
        public static bool Send(string folder, string kind, string title, string text)
        {
            return Send(folder, NewId(), kind, title, text);
        }

        /// <summary>id を決めて 1 件を渡す。</summary>
        public static bool Send(string folder, string id, string kind, string title, string text)
        {
            int port;
            string key;
            List<string> addresses;
            // 共有フォルダが見えない（Mac でない・共有を切っている・VM を起動した直後）と、ファイルを確かめるだけで何秒も待たされる。
            // そのあと 1 分は確かめずに「渡せなかった」とする（通知のたびに待たされて、Windows の吹き出しが遅れて溜まらないように）
            var now = DateTime.UtcNow;
            lock (Gate)
            {
                if (string.Equals(_slowFolder, folder, StringComparison.OrdinalIgnoreCase) && now < _slowUntil) return false;
            }
            var read = ReadLink(folder, out port, out key, out addresses);
            if (!read)
            {
                if (DateTime.UtcNow - now > SlowAfter)
                {
                    lock (Gate)
                    {
                        _slowFolder = folder;
                        _slowUntil = DateTime.UtcNow + SlowSkip;
                    }
                }
                return false;
            }
            var body = Encoding.UTF8.GetBytes(Line(id, kind, title, text));
            foreach (var address in addresses)
            {
                IPAddress ip;
                if (!IPAddress.TryParse(address, out ip) || ip.AddressFamily != AddressFamily.InterNetwork) continue;
                bool refused;
                if (Post(ip, port, key, body, out refused)) return true;
                // 合言葉が違う・版が合わない・形が違うと断られた: ほかのアドレスでも同じなので、ここでやめる
                if (refused) return false;
            }
            return false;
        }

        /// <summary>1 つのアドレスへ POST する。refused は、受け口が答えたうえで断った（つなげない・応えないのとは別）。</summary>
        private static bool Post(IPAddress ip, int port, string key, byte[] body, out bool refused)
        {
            refused = false;
            try
            {
                var request = (HttpWebRequest)WebRequest.Create("http://" + ip + ":" + port.ToString(CultureInfo.InvariantCulture) + "/notify");
                request.Method = "POST";
                request.Proxy = null;   // Windows のプロキシの設定を通さない（通知の中身をほかへ渡さない。Mac の側のアドレスはプロキシから届かない）
                request.AllowAutoRedirect = false;   // 合言葉を付けたまま、ほかへ送り直さない
                request.KeepAlive = false;
                request.ServicePoint.Expect100Continue = false;   // 中身を送る前に受け口の返事を待たない（待つと 1 件ごとに 0.3 秒ほど遅れる）
                request.Timeout = Wait;
                request.ReadWriteTimeout = Wait;
                request.ContentType = "application/json; charset=utf-8";
                request.ContentLength = body.Length;
                request.Headers["X-Zero-Reach-Token"] = key;
                request.Headers["X-Zero-Reach-Version"] = "1";
                using (var stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        refused = true;
                        return false;
                    }
                    using (var stream = response.GetResponseStream())
                    {
                        // 答えは ok だけ。長い答えを読み続けない
                        var bytes = new byte[16];
                        var count = 0;
                        while (count < bytes.Length)
                        {
                            var read = stream.Read(bytes, count, bytes.Length - count);
                            if (read <= 0) break;
                            count += read;
                        }
                        if (Encoding.UTF8.GetString(bytes, 0, count).Trim() == "ok") return true;
                        refused = true;
                        return false;
                    }
                }
            }
            catch (WebException ex)
            {
                // 401（合言葉）・409（版）・400（形）など、答えがあった
                var response = ex.Response as HttpWebResponse;
                if (response != null)
                {
                    refused = true;
                    response.Close();
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ---- 押した通知を覚える（2026-12-17）
        // 受け口は、Tsuzuri が渡した id を返すだけ。Tsuzuri は、自分が出した覚えのある id にだけ応える（ほかの id・古い id は無視する）

        /// <summary>覚えておく通知の数と長さ。古いものから忘れる。</summary>
        public const int RememberCount = 200;
        public static readonly TimeSpan RememberFor = TimeSpan.FromHours(24);

        private sealed class Remembered
        {
            public string Id;
            public Action Clicked;
            public DateTime At;
        }

        private static readonly List<Remembered> Clicks = new List<Remembered>();

        /// <summary>通知の id（32 桁の 0-9a-f）。</summary>
        public static string NewId()
        {
            return Guid.NewGuid().ToString("N");
        }

        /// <summary>id の形（32 桁の 0-9a-f）。受け口から届いた字を、覚えと比べる前に確かめる。</summary>
        public static bool IsId(string id)
        {
            return id != null && id.Length == 32 && id.All(each => each >= '0' && each <= '9' || each >= 'a' && each <= 'f');
        }

        public static void Remember(string id, Action clicked)
        {
            lock (Clicks)
            {
                Prune(DateTime.UtcNow);
                Clicks.Add(new Remembered { Id = id, Clicked = clicked, At = DateTime.UtcNow });
                if (Clicks.Count > RememberCount) Clicks.RemoveRange(0, Clicks.Count - RememberCount);
            }
        }

        public static void Forget(string id)
        {
            lock (Clicks) Clicks.RemoveAll(each => each.Id == id);
        }

        /// <summary>押された通知の動きを取り出す（1 度だけ。覚えの無い・古い id なら null）。</summary>
        public static Action Clicked(string id)
        {
            if (!IsId(id)) return null;
            lock (Clicks)
            {
                Prune(DateTime.UtcNow);
                var found = Clicks.FirstOrDefault(each => each.Id == id);
                if (found == null) return null;
                Clicks.Remove(found);
                return found.Clicked;
            }
        }

        private static void Prune(DateTime now)
        {
            Clicks.RemoveAll(each => now - each.At > RememberFor || each.At > now + TimeSpan.FromMinutes(5));
        }

        /// <summary>link.txt（待ち受けの番号・合言葉・アドレス）を読む。無い・古い・形が違えば false。</summary>
        public static bool ReadLink(string folder, out int port, out string key, out List<string> addresses)
        {
            port = 0;
            key = null;
            addresses = new List<string>();
            string[] lines;
            try
            {
                var path = Path.Combine(folder, "link.txt");
                if (!File.Exists(path)) return false;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    lines = reader.ReadToEnd().Replace("\r\n", "\n").Split('\n');
            }
            catch (Exception)
            {
                return false;
            }
            return ParseLink(lines, out port, out key, out addresses);
        }

        /// <summary>link.txt の中身を読む（ファイルに頼らない部分。試験から呼ぶ）。</summary>
        public static bool ParseLink(string[] lines, out int port, out string key, out List<string> addresses)
        {
            port = 0;
            key = null;
            addresses = new List<string>();
            if (lines == null || lines.Length < 4 || lines[0].Trim() != Header) return false;
            if (!int.TryParse(lines[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535) return false;
            key = lines[2].Trim();
            // 合言葉は HTTP の頭に入れるので、空白・制御文字・ASCII でない字があるものは使わない
            if (key.Length < 16 || key.Any(each => each < 0x21 || each >= 0x7f)) return false;
            addresses.AddRange(lines[3].Split('\t').Select(each => each.Trim()).Where(each => each.Length > 0));
            return addresses.Count > 0;
        }

        /// <summary>渡す 1 行（JSON。改行や制御文字は \n・\uXXXX にするので、必ず 1 行になる）。</summary>
        public static string Line(string id, string kind, string title, string text)
        {
            var line = new StringBuilder();
            line.Append("{\"id\":");
            Quote(line, id);
            line.Append(",\"kind\":");
            Quote(line, kind);
            line.Append(",\"title\":");
            Quote(line, title);
            line.Append(",\"text\":");
            Quote(line, text);
            line.Append('}');
            return line.ToString();
        }

        private static void Quote(StringBuilder line, string value)
        {
            line.Append('"');
            value = value ?? string.Empty;
            for (var index = 0; index < value.Length; index++)
            {
                var each = value[index];
                if (each == '"') line.Append("\\\"");
                else if (each == '\\') line.Append("\\\\");
                else if (each == '\n') line.Append("\\n");
                else if (each == '\r') line.Append("\\r");
                else if (each == '\t') line.Append("\\t");
                // 制御文字・行を分ける文字（U+2028・U+2029）は \uXXXX に
                else if (each < 0x20 || each == 0x7f || each == '\u2028' || each == '\u2029')
                    line.Append("\\u").Append(((int)each).ToString("x4", CultureInfo.InvariantCulture));
                else if (char.IsSurrogate(each))
                {
                    // 絵文字などの 2 つ組は \uXXXX\uXXXX に。片方だけのもの（途中で切れた字）は、読めない JSON になるので「?」の印（U+FFFD）に替える
                    if (char.IsHighSurrogate(each) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                    {
                        line.Append("\\u").Append(((int)each).ToString("x4", CultureInfo.InvariantCulture))
                            .Append("\\u").Append(((int)value[index + 1]).ToString("x4", CultureInfo.InvariantCulture));
                        index++;
                    }
                    else line.Append("\\ufffd");
                }
                else line.Append(each);
            }
            line.Append('"');
        }
    }

    /// <summary>
    /// Mac の受け口から「通知が押された」を受け取る（2026-12-17。利用者の希望: 通知を押したら、その画面を開きたい。1 秒ごとに見に行くのではなく、つなぎっぱなしの線で）。
    /// ・Tsuzuri から受け口へ WebSocket（GET /events?token=合言葉。link.txt と同じポート・アドレス）を 1 本つなぎ、そのまま待つ。Tsuzuri から Mac へつなぐので、Windows のファイアウォールの穴は要らない
    ///   合言葉は行き先に入れる（受け口（Hammerspoon の hs.httpserver）は、つなぐときの頭を見られない。行き先の字がそのまま一致したときだけつなぐ。
    ///   合言葉違いも 404 で断る）。行き先にそのまま書ける字（英数字と - . _ ~）でない合言葉なら、つなぎに行かない
    /// ・受け口は最後につないだ 1 本にだけ送る（Tsuzuri は 1 つしか動かないので足りる）。受け口は Tsuzuri から Ping・Pong・閉じるのフレームが来ると切るが、Tsuzuri はそれを自分からは送らない
    /// ・受け口は 1 フレームに 1 行の JSON を送る: {"type":"click","id":"…"}（押された）・{"type":"ping"}（20 秒ごと）。Tsuzuri からは何も送らない（閉じる・Ping への答えだけ）
    /// ・Silence（60 秒）何も届かなければ切れたとみなして、つなぎ直す。切れたときだけ 5・15・60 秒と間を空けてつなぎ直す
    /// ・link.txt が無い・受け口に /events が無い・合言葉が違う（どちらも 404）・ほかに断られた（4xx）ときは、1 分ごとに link.txt を見直すだけ
    ///   （断られた受け口には、link.txt が書き変わるまでつなぎに行かない。合言葉が替わるときは、受け口が必ず link.txt を書き直す）
    /// ・WebSocket は自前で話す（.NET Framework の ClientWebSocket は、断られた番号を区別できず、Ping をアプリに見せないため。試験でも同じものが動く）
    /// ・届いた id は、MacNotice が覚えている id のときだけ動く（clicked を呼ぶのは裏のスレッド。呼ぶ側が画面のスレッドに移す）
    /// </summary>
    internal sealed class MacNoticeEvents
    {
        public TimeSpan Silence = TimeSpan.FromSeconds(60);
        public TimeSpan ConnectWait = TimeSpan.FromSeconds(3);
        public TimeSpan LinkRecheck = TimeSpan.FromSeconds(60);
        public TimeSpan[] Retry = { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60) };

        /// <summary>受け口から届く 1 つの知らせの上限（バイト）。click と ping しか来ないので小さく。</summary>
        public const int MaxMessage = 4096;

        private const string Accept = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        private enum Result { Unreachable, Old, Dropped }

        private readonly string _folder;
        private readonly Action<string> _clicked;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly object _gate = new object();
        private Thread _thread;
        private TcpClient _client;
        private volatile bool _stopped;
        private volatile bool _connected;
        private int _connects;

        /// <summary>clicked は、受け口から click が届いたとき（id。覚えがあるかは呼ぶ側が MacNotice.Clicked で見る）。</summary>
        public MacNoticeEvents(string folder, Action<string> clicked)
        {
            _folder = folder;
            _clicked = clicked;
        }

        /// <summary>つながった（101 が返った）回数（試験から見る）。</summary>
        public int Connects { get { return Volatile.Read(ref _connects); } }

        /// <summary>今つながっているか。</summary>
        public bool Connected { get { return _connected; } }

        public void Start()
        {
            if (_thread != null) return;
            MacNotice.Delivered += Wake;
            _thread = new Thread(Run) { IsBackground = true, Name = "MacNoticeEvents" };
            _thread.Start();
        }

        public void Stop()
        {
            _stopped = true;
            MacNotice.Delivered -= Wake;
            _wake.Set();
            lock (_gate)
            {
                if (_client != null) _client.Close();
            }
        }

        /// <summary>通知を渡せた: 受け口は動いているので、つながっていなければ、待たずにつなぎに行く。</summary>
        private void Wake()
        {
            if (!_connected) _wake.Set();
        }

        private void Run()
        {
            var failures = 0;
            string refusedLink = null;
            while (!_stopped)
            {
                int port;
                string key;
                List<string> addresses;
                if (!MacNotice.ReadLink(_folder, out port, out key, out addresses))
                {
                    _wake.WaitOne(LinkRecheck);
                    continue;
                }
                var link = port.ToString(CultureInfo.InvariantCulture) + "\n" + key + "\n" + string.Join("\t", addresses);
                if (link == refusedLink || !PlainKey(key))
                {
                    _wake.WaitOne(LinkRecheck);
                    continue;
                }
                refusedLink = null;
                var result = Listen(port, key, addresses);
                if (_stopped) return;
                if (result == Result.Old)
                {
                    refusedLink = link;
                    failures = 0;
                    _wake.WaitOne(LinkRecheck);
                }
                else if (result == Result.Dropped)
                {
                    failures = 0;
                    _wake.WaitOne(Retry[0]);
                }
                else
                {
                    _wake.WaitOne(Retry[Math.Min(failures, Retry.Length - 1)]);
                    failures++;
                }
            }
        }

        /// <summary>行き先にそのまま書ける合言葉か（英数字と - . _ ~。ほかの字は書き方で受け口と食い違うので、つなぎに行かない）。</summary>
        public static bool PlainKey(string key)
        {
            return !string.IsNullOrEmpty(key) && key.All(each => each >= 'A' && each <= 'Z' || each >= 'a' && each <= 'z' || each >= '0' && each <= '9'
                || each == '-' || each == '.' || each == '_' || each == '~');
        }

        private Result Listen(int port, string key, List<string> addresses)
        {
            foreach (var address in addresses)
            {
                IPAddress ip;
                if (!IPAddress.TryParse(address, out ip) || ip.AddressFamily != AddressFamily.InterNetwork) continue;
                var result = Session(ip, port, key);
                if (result != Result.Unreachable || _stopped) return result;
            }
            return Result.Unreachable;
        }

        /// <summary>1 つのアドレスにつないで、切れるまで読む。</summary>
        private Result Session(IPAddress ip, int port, string key)
        {
            var client = new TcpClient(AddressFamily.InterNetwork);
            lock (_gate)
            {
                if (_stopped)
                {
                    client.Close();
                    return Result.Unreachable;
                }
                _client = client;
            }
            var upgraded = false;
            try
            {
                var connect = client.BeginConnect(ip, port, null, null);
                if (!connect.AsyncWaitHandle.WaitOne(ConnectWait)) return Result.Unreachable;
                client.EndConnect(connect);
                client.NoDelay = true;
                var stream = client.GetStream();
                stream.ReadTimeout = (int)ConnectWait.TotalMilliseconds;
                stream.WriteTimeout = (int)ConnectWait.TotalMilliseconds;

                var nonce = new byte[16];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(nonce);
                var challenge = Convert.ToBase64String(nonce);
                var request = "GET /events?token=" + key + " HTTP/1.1\r\n"
                    + "Host: " + ip + ":" + port.ToString(CultureInfo.InvariantCulture) + "\r\n"
                    + "Upgrade: websocket\r\n"
                    + "Connection: Upgrade\r\n"
                    + "Sec-WebSocket-Key: " + challenge + "\r\n"
                    + "Sec-WebSocket-Version: 13\r\n"
                    + "X-Zero-Reach-Version: 1\r\n\r\n";
                var bytes = Encoding.ASCII.GetBytes(request);
                stream.Write(bytes, 0, bytes.Length);

                int status;
                Dictionary<string, string> headers;
                if (!ReadHead(stream, out status, out headers)) return Result.Unreachable;
                if (status != 101)
                {
                    // 答えたうえで断った（/events の無い古い受け口・合言葉が違うの 404 など）: link.txt が替わるまで、つなぎに行かない
                    return status >= 400 && status < 500 ? Result.Old : Result.Unreachable;
                }
                string upgrade, connection, accept;
                if (!headers.TryGetValue("upgrade", out upgrade) || !string.Equals(upgrade.Trim(), "websocket", StringComparison.OrdinalIgnoreCase)
                    || !headers.TryGetValue("connection", out connection) || connection.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) < 0
                    || !headers.TryGetValue("sec-websocket-accept", out accept) || accept.Trim() != AcceptOf(challenge))
                    return Result.Old;

                upgraded = true;
                _connected = true;
                Interlocked.Increment(ref _connects);
                stream.ReadTimeout = (int)Silence.TotalMilliseconds;
                ReadFrames(stream);
                return Result.Dropped;
            }
            catch (Exception)
            {
                return upgraded ? Result.Dropped : Result.Unreachable;
            }
            finally
            {
                _connected = false;
                lock (_gate)
                {
                    if (_client == client) _client = null;
                }
                client.Close();
            }
        }

        public static string AcceptOf(string challenge)
        {
            using (var sha = SHA1.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(challenge + Accept)));
        }

        /// <summary>答えの頭（状態の行と頭の欄）を読む。8 KB を超える・形が違えば false。</summary>
        private static bool ReadHead(Stream stream, out int status, out Dictionary<string, string> headers)
        {
            status = 0;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var head = new List<byte>();
            while (true)
            {
                var one = stream.ReadByte();
                if (one < 0) return false;
                head.Add((byte)one);
                var count = head.Count;
                if (count >= 4 && head[count - 4] == '\r' && head[count - 3] == '\n' && head[count - 2] == '\r' && head[count - 1] == '\n') break;
                if (count > 8192) return false;
            }
            var lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2 || !first[0].StartsWith("HTTP/1.", StringComparison.Ordinal)
                || !int.TryParse(first[1], NumberStyles.None, CultureInfo.InvariantCulture, out status)) return false;
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }
            return true;
        }

        /// <summary>切れるまでフレームを読む（形が違う・大きすぎる・Silence の間何も来ない、で戻る）。</summary>
        private void ReadFrames(Stream stream)
        {
            var message = new MemoryStream();
            var collecting = false;
            var kind = 0;
            while (!_stopped)
            {
                var head = ReadExact(stream, 2);
                var fin = (head[0] & 0x80) != 0;
                var op = head[0] & 0x0f;
                if ((head[0] & 0x70) != 0) return;   // 拡張は決めていない
                if ((head[1] & 0x80) != 0) return;   // 受け口からのフレームは覆わない決まり（RFC 6455 5.1）
                long length = head[1] & 0x7f;
                if (length == 126)
                {
                    var more = ReadExact(stream, 2);
                    length = more[0] << 8 | more[1];
                }
                else if (length == 127)
                {
                    var more = ReadExact(stream, 8);
                    length = 0;
                    for (var index = 0; index < 8; index++) length = length << 8 | more[index];
                    if (length < 0) return;
                }
                if (op >= 8)
                {
                    // 閉じる・Ping・Pong（途中で分けない・125 バイトまで）
                    if (!fin || length > 125) return;
                    var payload = ReadExact(stream, (int)length);
                    if (op == 8)
                    {
                        SendFrame(stream, 8, payload.Length >= 2 ? new[] { payload[0], payload[1] } : new byte[0]);
                        return;
                    }
                    if (op == 9) SendFrame(stream, 10, payload);
                    continue;
                }
                if (length > MaxMessage - message.Length) return;
                var data = ReadExact(stream, (int)length);
                if (op == 0)
                {
                    if (!collecting) return;
                }
                else if (op == 1 || op == 2)
                {
                    if (collecting) return;
                    collecting = true;
                    kind = op;
                    message.SetLength(0);
                }
                else return;
                message.Write(data, 0, data.Length);
                if (!fin) continue;
                collecting = false;
                if (kind == 1) Handle(Encoding.UTF8.GetString(message.ToArray()));
            }
        }

        private void Handle(string text)
        {
            var fields = MacNoticeJson.Flat(text);
            if (fields == null) return;
            string type, id;
            if (!fields.TryGetValue("type", out type) || type != "click") return;   // ping などは、届いたこと（切れていないこと）だけで足りる
            if (!fields.TryGetValue("id", out id) || !MacNotice.IsId(id)) return;
            try
            {
                if (_clicked != null) _clicked(id);
            }
            catch (Exception)
            {
            }
        }

        private static byte[] ReadExact(Stream stream, int count)
        {
            var bytes = new byte[count];
            var done = 0;
            while (done < count)
            {
                var read = stream.Read(bytes, done, count - done);
                if (read <= 0) throw new IOException("切れた");
                done += read;
            }
            return bytes;
        }

        /// <summary>Tsuzuri から送るフレーム（閉じる・Pong だけ。125 バイトまで。覆いを掛ける決まり）。</summary>
        private static void SendFrame(Stream stream, int op, byte[] payload)
        {
            var mask = new byte[4];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(mask);
            var frame = new byte[6 + payload.Length];
            frame[0] = (byte)(0x80 | op);
            frame[1] = (byte)(0x80 | payload.Length);
            Array.Copy(mask, 0, frame, 2, 4);
            for (var index = 0; index < payload.Length; index++) frame[6 + index] = (byte)(payload[index] ^ mask[index % 4]);
            stream.Write(frame, 0, frame.Length);
        }
    }

    /// <summary>受け口から届く 1 行の JSON を読む（値が字・数・true・false・null だけの平らなもの。入れ子があれば読まない）。</summary>
    internal static class MacNoticeJson
    {
        public static Dictionary<string, string> Flat(string text)
        {
            if (text == null) return null;
            var at = 0;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            Space(text, ref at);
            if (at >= text.Length || text[at] != '{') return null;
            at++;
            Space(text, ref at);
            if (at < text.Length && text[at] == '}')
            {
                at++;
                Space(text, ref at);
                return at == text.Length ? fields : null;
            }
            while (true)
            {
                Space(text, ref at);
                var name = String(text, ref at);
                if (name == null) return null;
                Space(text, ref at);
                if (at >= text.Length || text[at] != ':') return null;
                at++;
                Space(text, ref at);
                if (at >= text.Length) return null;
                string value;
                if (text[at] == '"')
                {
                    value = String(text, ref at);
                    if (value == null) return null;
                }
                else
                {
                    var start = at;
                    while (at < text.Length && (char.IsLetterOrDigit(text[at]) || text[at] == '-' || text[at] == '+' || text[at] == '.')) at++;
                    var word = text.Substring(start, at - start);
                    double number;
                    if (word != "true" && word != "false" && word != "null"
                        && !double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return null;
                    value = null;   // 字でない値は使わない
                }
                if (fields.ContainsKey(name)) return null;   // 同じ名前が 2 度: どちらを使うかで食い違うので読まない
                fields[name] = value;
                Space(text, ref at);
                if (at >= text.Length) return null;
                if (text[at] == ',')
                {
                    at++;
                    continue;
                }
                if (text[at] != '}') return null;
                at++;
                Space(text, ref at);
                return at == text.Length ? fields : null;
            }
        }

        private static void Space(string text, ref int at)
        {
            while (at < text.Length && (text[at] == ' ' || text[at] == '\t' || text[at] == '\r' || text[at] == '\n')) at++;
        }

        private static string String(string text, ref int at)
        {
            if (at >= text.Length || text[at] != '"') return null;
            at++;
            var value = new StringBuilder();
            while (at < text.Length)
            {
                var each = text[at++];
                if (each == '"') return value.ToString();
                if (each < 0x20) return null;
                if (each != '\\')
                {
                    value.Append(each);
                    continue;
                }
                if (at >= text.Length) return null;
                var escaped = text[at++];
                switch (escaped)
                {
                    case '"': value.Append('"'); break;
                    case '\\': value.Append('\\'); break;
                    case '/': value.Append('/'); break;
                    case 'b': value.Append('\b'); break;
                    case 'f': value.Append('\f'); break;
                    case 'n': value.Append('\n'); break;
                    case 'r': value.Append('\r'); break;
                    case 't': value.Append('\t'); break;
                    case 'u':
                        int code;
                        if (at + 4 > text.Length || !int.TryParse(text.Substring(at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code)) return null;
                        value.Append((char)code);
                        at += 4;
                        break;
                    default: return null;
                }
            }
            return null;
        }
    }
}
