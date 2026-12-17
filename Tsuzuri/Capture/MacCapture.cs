using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Text;

namespace Tsuzuri.Capture
{
    /// <summary>Claude が見る画面（利用者が「ウィンドウを選ぶ」で選んだもの。app.json には覚えない）。</summary>
    [DataContract]
    public sealed class CaptureWindow : IExtensibleDataObject
    {
        /// <summary>この版が知らない項目。読んだまま書き戻す（AppSettings と同じ）。</summary>
        ExtensionDataObject IExtensibleDataObject.ExtensionData { get; set; }

        /// <summary>Mac の画面の番号（CGWindowID）。アプリを起動し直すと変わる。</summary>
        [DataMember(Name = "id")]
        public long Id { get; set; }

        /// <summary>
        /// Windows のウィンドウのハンドル（2026-12-10）。0 でなければ、Mac の受け口ではなく、Tsuzuri の中で撮る（Capture/LocalWatch.cs・WindowSource.cs）。
        /// 今は Tsuzuri のブラウザと図エディタのウィンドウだけ。Id は使わない。
        /// </summary>
        public long Handle { get; set; }

        /// <summary>一覧を聞いたときに、画面に出ていたか（Dock にしまった・隠した・ほかの操作スペースなら false。そのままでは撮れない）。</summary>
        public bool Onscreen { get; set; } = true;

        /// <summary>Tsuzuri の中で撮る（Windows のウィンドウ）。</summary>
        public bool Local
        {
            get { return Handle != 0; }
        }

        /// <summary>アプリの名前（Coherence の Windows の画面は Windows のアプリの名前）。</summary>
        [DataMember(Name = "owner")]
        public string Owner { get; set; }

        /// <summary>画面の題（撮ったとき・選んだときのもの）。</summary>
        [DataMember(Name = "title")]
        public string Title { get; set; }

        /// <summary>画面に出す名前（「アプリ — 題」。題が無ければアプリだけ）。</summary>
        public string Label
        {
            get
            {
                var owner = Owner ?? string.Empty;
                var title = Title ?? string.Empty;
                if (title.Length == 0 || title == owner) return owner;
                return owner + " — " + title;
            }
        }
    }

    /// <summary>
    /// Mac の受け口（tools/mac-capture。2026-12-03。2026-12-10 から、撮って送るだけ。SPEC 19章）とのつながり。
    /// Tsuzuri は Parallels の Windows で動くので、Mac のアプリの画面は、Mac に常駐させた受け口に撮ってもらう。受け口は、Parallels の VM とだけつながる網か Mac の LAN のアドレス（Mac 自身からの接続だけを受ける。2026-12-16）で待ち受け、
    /// 頼まれたウィンドウを撮って、絵をそのまま（メモリのまま）送り返す。比べる・切り出す・見張るは Tsuzuri（FrameDiff・LocalWatch）。
    /// 待ち受けの場所と合言葉は、受け口のフォルダの link.txt（Parallels の共有フォルダで読む）。頼みと答えの形は tools/mac-capture/TsuzuriCapture.swift の頭を見る。
    /// つながりは 1 本を使い回し、切れたらつなぎ直す（つなぎ直したら、持っている許しを送り直す）。どのスレッドからでも（頼みは 1 つずつ）。
    /// 画面にも Windows にも頼らない（tools/capture-check で、本物の受け口とつないで確かめる）。
    /// </summary>
    public sealed class MacLink : IDisposable
    {
        /// <summary>受け口のフォルダの標準（Parallels が Mac のホームを \\Mac\Home で見せるとき）。app.json の captureFolder で替えられる。</summary>
        public const string DefaultFolder = @"\\Mac\Home\Library\Application Support\TsuzuriCapture";

        private readonly Func<string> _folder;
        private readonly object _gate = new object();
        private TcpClient _client;
        private NetworkStream _stream;
        private readonly byte[] _buffer = new byte[65536];
        private int _start, _end;

        /// <summary>
        /// 今送っている許し（空なら無し。「allow」に続ける番号の並び）。つなぎ直したら送り直す。
        /// 2026-12-15 から、いくつかの画面を同時に許せる（会話ごとに別の画面を見られるように。番号が 1 つなら、前の受け口にもそのまま通じる形）。
        /// </summary>
        private string _allowed = string.Empty;

        /// <summary>答えを待つ時間（撮るのに時間がかかることがある）。</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

        public MacLink(Func<string> folder)
        {
            _folder = folder;
        }

        /// <summary>画面の一覧（前にあるものから）。読めなければ null と、わけ。</summary>
        public List<CaptureWindow> List(out string problem)
        {
            lock (_gate)
            {
                string head;
                byte[] body;
                if (!Ask("list", out head, out body, out problem)) return null;
                if (body == null)
                {
                    problem = "Mac の受け口の答えが読めない（" + head + "）";
                    return null;
                }
                return MacCapture.ParseList(Encoding.UTF8.GetString(body));
            }
        }

        /// <summary>「利用者がこの画面を見ることを許している」と知らせる（許している間、数秒ごとに）。届かなければ false と、わけ。</summary>
        public bool Allow(long windowId, out string problem)
        {
            return Allow(new[] { windowId }, out problem);
        }

        /// <summary>
        /// 「利用者がこれらの画面を見ることを許している」と知らせる（許している間、数秒ごとに。送った並びが、このつながりの許しの全部になる。前に送って今回入れなかった番号は切れる）。
        /// 空なら <see cref="Disallow"/> と同じ。届かなければ false と、わけ。
        /// </summary>
        public bool Allow(IEnumerable<long> windowIds, out string problem)
        {
            var ids = string.Join("\t", windowIds.Distinct().Select(id => id.ToString(CultureInfo.InvariantCulture)));
            if (ids.Length == 0)
            {
                Disallow();
                problem = null;
                return true;
            }
            lock (_gate)
            {
                _allowed = ids;
                string head;
                byte[] body;
                return Ask("allow\t" + ids, out head, out body, out problem);
            }
        }

        /// <summary>許しを切ったと知らせる（届かなくても、受け口は 15 秒で切る。つながりも切る）。</summary>
        public void Disallow()
        {
            lock (_gate)
            {
                if (_allowed.Length == 0 && _client == null) return;
                _allowed = string.Empty;
                if (_client != null)
                {
                    string head, problem;
                    byte[] body;
                    Ask("disallow", out head, out body, out problem, false);
                }
                Drop();
            }
        }

        /// <summary>
        /// ウィンドウを撮る（長い辺は longest まで）。撮れなければ null と、わけの種類（denied・gone・hidden・access・fail・lost = 受け口に届かない）と、わけ。
        /// </summary>
        public RawFrame Shoot(long windowId, int longest, out string kind, out string problem)
        {
            lock (_gate)
            {
                kind = null;
                string head;
                byte[] body;
                if (!Ask("shot\t" + windowId.ToString(CultureInfo.InvariantCulture) + "\t" + longest.ToString(CultureInfo.InvariantCulture), out head, out body, out problem))
                {
                    kind = _lastKind ?? "lost";
                    return null;
                }
                var parts = head.Split('\t');
                int width, height;
                if (parts.Length != 3 || parts[0] != "frame" || !int.TryParse(parts[1], out width) || !int.TryParse(parts[2], out height) || body == null || body.Length != width * height * 4 || width < 1 || height < 1)
                {
                    kind = "fail";
                    problem = "Mac の受け口の答えが読めない（" + head + "）";
                    Drop();
                    return null;
                }
                return new RawFrame(width, height, body);
            }
        }

        /// <summary>最後に断られたわけの種類（つながっていて、受け口が error で答えたとき）。</summary>
        private string _lastKind;

        /// <summary>
        /// 頼んで答えを読む（_gate の中で）。答えが list・frame なら、その中身も読む。error なら false とそのわけ。
        /// つながりが切れていたら、1 度だけつなぎ直して頼み直す（retry が true のとき）。
        /// </summary>
        private bool Ask(string request, out string head, out byte[] body, out string problem, bool retry = true)
        {
            head = null;
            body = null;
            problem = null;
            _lastKind = null;
            for (var attempt = 0; attempt < (retry ? 2 : 1); attempt++)
            {
                if (!Connect(out problem)) return false;
                try
                {
                    Send(request);
                    head = ReadLine();
                    var parts = head.Split('\t');
                    if (parts[0] == "error")
                    {
                        _lastKind = parts.Length > 1 ? parts[1] : "fail";
                        problem = parts.Length > 2 ? parts[2] : "Mac の受け口が断った（わけは無し）";
                        return false;
                    }
                    if (parts[0] == "list" && parts.Length == 2)
                    {
                        int count;
                        if (!int.TryParse(parts[1], out count) || count < 0 || count > 16 * 1024 * 1024) throw new IOException("一覧の大きさが読めない");
                        body = ReadExact(count);
                    }
                    else if (parts[0] == "frame" && parts.Length == 3)
                    {
                        int width, height;
                        if (!int.TryParse(parts[1], out width) || !int.TryParse(parts[2], out height) || width < 1 || height < 1 || (long)width * height > 64L * 1024 * 1024) throw new IOException("絵の大きさが読めない");
                        body = ReadExact(width * height * 4);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    // 切れた・応えない: つなぎ直して、もう一度（受け口が起動し直したなど）
                    Drop();
                    problem = "Mac の受け口とのつながりが切れた（" + ex.Message + "）";
                }
            }
            return false;
        }

        /// <summary>つながっていなければ、link.txt を読んでつなぐ（_gate の中で）。</summary>
        private bool Connect(out string problem)
        {
            problem = null;
            if (_client != null && _client.Connected) return true;
            Drop();
            var folder = _folder();
            int port;
            string key;
            List<string> addresses;
            if (!ReadLink(folder, out port, out key, out addresses, out problem)) return false;
            string why = null;
            foreach (var address in addresses)
            {
                IPAddress ip;
                if (!IPAddress.TryParse(address, out ip)) continue;
                var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                try
                {
                    var connecting = client.ConnectAsync(ip, port);
                    if (!connecting.Wait(TimeSpan.FromSeconds(2)) || !client.Connected)
                    {
                        client.Close();
                        continue;
                    }
                    _client = client;
                    _stream = client.GetStream();
                    _stream.ReadTimeout = (int)Timeout.TotalMilliseconds;
                    _stream.WriteTimeout = (int)Timeout.TotalMilliseconds;
                    _start = _end = 0;
                    Send("hello\t1\t" + key);
                    var answer = ReadLine();
                    if (answer != "ok")
                    {
                        Drop();
                        problem = "Mac の受け口に断られた（" + answer + "）";
                        return false;
                    }
                    // つなぎ直した: 持っている許しを送り直す（許しは、つながりごとのもの）
                    if (_allowed.Length > 0)
                    {
                        Send("allow\t" + _allowed);
                        if (ReadLine() != "ok") throw new IOException("許しを送れなかった");
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    Drop();
                    client.Close();
                    why = ex.GetBaseException().Message;
                }
            }
            problem = "Mac の受け口が止まっている（" + string.Join("・", addresses) + " につなげなかった" + (why != null ? "。" + why : string.Empty) + "）。Mac にログインしているか、Mac のターミナルで bash tools/mac-capture/install.sh を動かし直す";
            return false;
        }

        /// <summary>link.txt（待ち受けの番号・合言葉・アドレス）を読む。</summary>
        public static bool ReadLink(string folder, out int port, out string key, out List<string> addresses, out string problem)
        {
            port = 0;
            key = null;
            addresses = new List<string>();
            problem = null;
            var path = Path.Combine(folder, "link.txt");
            string[] lines;
            try
            {
                if (!File.Exists(path))
                {
                    problem = "Mac の受け口が見つからない（" + path + " が無い）。Mac のターミナルで bash tools/mac-capture/install.sh を一度動かす";
                    return false;
                }
                lines = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n").Split('\n');
            }
            catch (Exception ex)
            {
                problem = "Mac の受け口のフォルダを読めない（" + folder + "。" + ex.Message + "）";
                return false;
            }
            if (lines.Length < 4 || lines[0].Trim() != "tsuzuri-capture 1" || !int.TryParse(lines[1].Trim(), out port) || port < 1 || port > 65535 || lines[2].Trim().Length < 16)
            {
                problem = "Mac の受け口が古いか、link.txt が読めない。Mac のターミナルで bash tools/mac-capture/install.sh を動かし直す";
                return false;
            }
            key = lines[2].Trim();
            addresses.AddRange(lines[3].Split('\t').Select(each => each.Trim()).Where(each => each.Length > 0));
            if (addresses.Count == 0)
            {
                problem = "Mac の受け口が待ち受けていない（Mac がネットワークにつながっていないか、Parallels の網がまだ無い）。Mac を Wi-Fi か有線につなぐか、VM を起動してから 10 秒ほど待つ";
                return false;
            }
            return true;
        }

        private void Send(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            _stream.Write(bytes, 0, bytes.Length);
        }

        private string ReadLine()
        {
            var text = new List<byte>();
            while (true)
            {
                if (_start == _end) Fill();
                var at = Array.IndexOf(_buffer, (byte)10, _start, _end - _start);
                if (at >= 0)
                {
                    for (var index = _start; index < at; index++) text.Add(_buffer[index]);
                    _start = at + 1;
                    return Encoding.UTF8.GetString(text.ToArray()).TrimEnd('\r');
                }
                for (var index = _start; index < _end; index++) text.Add(_buffer[index]);
                _start = _end;
                if (text.Count > 65536) throw new IOException("答えの行が長すぎる");
            }
        }

        private byte[] ReadExact(int count)
        {
            var result = new byte[count];
            var have = Math.Min(count, _end - _start);
            Buffer.BlockCopy(_buffer, _start, result, 0, have);
            _start += have;
            while (have < count)
            {
                var got = _stream.Read(result, have, count - have);
                if (got <= 0) throw new IOException("つながりが切れた");
                have += got;
            }
            return result;
        }

        private void Fill()
        {
            _start = 0;
            _end = _stream.Read(_buffer, 0, _buffer.Length);
            if (_end <= 0)
            {
                _end = 0;
                throw new IOException("つながりが切れた");
            }
        }

        private void Drop()
        {
            try
            {
                if (_client != null) _client.Close();
            }
            catch (Exception)
            {
            }
            _client = null;
            _stream = null;
            _start = _end = 0;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _allowed = string.Empty;
                Drop();
            }
        }
    }

    /// <summary>Mac の受け口に撮ってもらうウィンドウ（LocalWatch に渡す）。</summary>
    public sealed class MacWindowSource : IFrameSource
    {
        private readonly MacLink _link;
        private readonly long _id;
        private volatile bool _gone;

        public MacWindowSource(MacLink link, long windowId)
        {
            _link = link;
            _id = windowId;
        }

        public string Problem { get; private set; }

        public bool Refused { get; private set; }

        public bool Exists()
        {
            return !_gone;
        }

        public RawFrame Shoot()
        {
            string kind, problem;
            var frame = _link.Shoot(_id, FrameDiff.MaxEdge, out kind, out problem);
            Problem = frame == null ? problem : null;
            Refused = frame == null && kind == "denied";
            if (kind == "gone") _gone = true;
            return frame;
        }
    }

    /// <summary>画面の一覧の読み方と、撮った画像を置く所の片づけ。</summary>
    public static class MacCapture
    {
        /// <summary>一覧の行（「番号\tアプリ\t題\t幅\t高さ\t画面に出ているか」）を読む。読めない行は飛ばす。</summary>
        public static List<CaptureWindow> ParseList(string text)
        {
            var list = new List<CaptureWindow>();
            foreach (var line in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                var parts = line.Split('\t');
                long id;
                if (parts.Length < 2 || !long.TryParse(parts[0], out id)) continue;
                list.Add(new CaptureWindow { Id = id, Owner = parts[1].Trim(), Title = parts.Length > 2 ? parts[2].Trim() : string.Empty, Onscreen = parts.Length <= 5 || parts[5].Trim() != "0" });
            }
            return list;
        }

        internal static string Clean(string text)
        {
            return (text ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        /// <summary>見張りのコマ（watch-番号 のフォルダ）を全部合わせて、ここまで持つ（超えたら古いものから消す）。</summary>
        public const long SweepMaxBytes = 10L * 1024 * 1024 * 1024;

        /// <summary>
        /// 撮った画像を置く所の古いもの（3 日より前）を消す。見張りのコマは、全部の合計が maxBytes を超えていたら、古いフォルダから消す
        /// （2026-12-14。利用者の判断: 録画の上限は多めにして、代わりに定期的に掃除する）。10 分より新しいフォルダは、大きくても消さない（今読んでいる・書いている見張り）。
        /// </summary>
        /// <param name="keep">消さない見張りのフォルダ（会話がまだ記録とコマを読める、最後の見張り）。</param>
        public static void Sweep(string captures, long maxBytes = SweepMaxBytes, ICollection<string> keep = null)
        {
            Func<string, bool> kept = directory => keep != null && keep.Any(each => string.Equals(each, directory, StringComparison.OrdinalIgnoreCase));
            try
            {
                if (!Directory.Exists(captures)) return;
                var old = DateTime.Now.AddDays(-3);
                foreach (var file in Directory.GetFiles(captures, "browser-body-*").Where(file => File.GetLastWriteTime(file) < old)) TryDelete(file);
                // 見張りのコマ（watch-番号 のフォルダ）
                foreach (var directory in Directory.GetDirectories(captures, "watch-*").Where(directory => Directory.GetLastWriteTime(directory) < old && !kept(directory)))
                {
                    try
                    {
                        Directory.Delete(directory, true);
                    }
                    catch (Exception)
                    {
                    }
                }
                var recent = DateTime.Now.AddMinutes(-10);
                long total = 0;
                foreach (var directory in Directory.GetDirectories(captures, "watch-*").OrderByDescending(Directory.GetLastWriteTime))
                {
                    long size = 0;
                    try
                    {
                        size = new DirectoryInfo(directory).GetFiles().Sum(file => file.Length);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    // 新しいものから足して、上限を超えた所から先（それより古いもの）は全部消す（消した分を引き直すと、間のものだけ消えて、いちばん古いものが残る。2026-12-14 のレビュー）
                    total += size;
                    if (total <= maxBytes || Directory.GetLastWriteTime(directory) >= recent || kept(directory)) continue;
                    try
                    {
                        Directory.Delete(directory, true);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
                // 消せなくても続ける
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
            }
        }
    }
}
