using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Tsuzuri.Capture
{
    /// <summary>撮る相手（Windows のウィンドウなど）。どのスレッドからでも呼ばれる。</summary>
    public interface IFrameSource
    {
        /// <summary>撮る相手がまだある（閉じていない）。</summary>
        bool Exists();

        /// <summary>今の絵（長い辺は FrameDiff.MaxEdge まで）。撮れなければ null（しまってある・一時的に撮れない）。</summary>
        RawFrame Shoot();

        /// <summary>最後に撮れなかったわけ（分からなければ null）。</summary>
        string Problem { get; }

        /// <summary>最後に撮れなかったのは、撮る側（Mac の受け口）に「許していない」と断られたから。</summary>
        bool Refused { get; }
    }

    /// <summary>絵（area があればその所だけ）を PNG で path に書く。書けなければ false。</summary>
    public delegate bool FrameSaver(RawFrame frame, ShotPiece area, string path);

    /// <summary>
    /// Tsuzuri の中で撮る見張り（2026-12-10。利用者の考え: 撮って渡すエンジンは Tsuzuri で持ち、ブラウザもアプリも同じものを通して改善していく。
    /// Coherence の Windows のウィンドウを Mac の側から撮ると、古い所やカーソルの跡が残るので、Windows のウィンドウは Windows の中で撮る）。
    /// 2026-12-10 まで Mac の受け口（tools/mac-capture）がしていた見張りと同じ動き・同じファイル（frame-N.png・.part.png・.pK.png・log.txt・state.txt）を、
    /// フォルダ「watch-番号」に書く。様子は Read（WatchState）で読む。Mac のアプリのウィンドウも、受け口に 1 枚ずつ撮ってもらって、ここで比べる（MacWindowSource）。
    /// 一度に 1 つ（次が始まれば前のものは replaced で済む）。画面にも Windows にも頼らない（撮る・書くは渡された IFrameSource と FrameSaver。tools/capture-check で確かめる）。
    /// </summary>
    public sealed class LocalWatch
    {
        private static readonly object CurrentGate = new object();
        private static LocalWatch _current;

        private readonly object _gate = new object();
        private readonly ManualResetEvent _wake = new ManualResetEvent(false);
        private readonly IFrameSource _source;
        private readonly FrameSaver _save;
        private readonly Func<bool> _allowed;
        private readonly int _intervalMs;
        private readonly int _seconds;
        private readonly int _maxFrames;
        private readonly int _minCells;
        private readonly DateTime _started = DateTime.UtcNow;
        private readonly StringBuilder _log = new StringBuilder();
        private RawFrame _last;
        private int _frames = 1;
        private int _samples = 1;
        private int _misses;
        private bool _ended;

        /// <summary>今の state.txt と log.txt の中身（ファイルは読む側が開いていると書き直せないことがあるので、Tsuzuri の中ではこちらを読む）。_gate の中で触る。</summary>
        private string _stateText = string.Empty;

        /// <summary>見張りの番号（WatchRead に渡す）。</summary>
        public string Token { get; private set; }

        /// <summary>コマを書くフォルダ（root の下の watch-番号）。</summary>
        public string Directory { get; private set; }

        private LocalWatch(IFrameSource source, FrameSaver save, Func<bool> allowed, int intervalMs, int seconds, int maxFrames, bool small)
        {
            _source = source;
            _save = save;
            _allowed = allowed;
            _intervalMs = intervalMs;
            _seconds = seconds;
            _maxFrames = maxFrames;
            _minCells = small ? 1 : 3;
        }

        /// <summary>
        /// 見張りを始める。初めの画面（frame-1）を撮って書いてから返す。seconds が 0 なら、その 1 枚で済む（state は done・time）。
        /// 撮れなければ false と、わけ（相手が無いなら「画面が見つからない」を含む）。間隔・長さ・コマの上限は Mac の受け口と同じに寄せる（200〜60000 ミリ秒・0〜300 秒・1〜200 枚）。
        /// allowed は、撮るたびに聞く「まだ許されているか」（false なら disallowed で済む）。label は、わけに書く撮る相手の名前。
        /// </summary>
        public static bool Start(string root, IFrameSource source, FrameSaver save, Func<bool> allowed, string label, int intervalMs, int seconds, int maxFrames, bool small, out LocalWatch watch, out string problem)
        {
            watch = null;
            problem = null;
            if (source == null || save == null)
            {
                problem = "撮る画面を選んでいない";
                return false;
            }
            if (allowed != null && !allowed())
            {
                problem = "Tsuzuri が今、この画面を見ることを許していない（撮っていない）";
                return false;
            }
            if (!source.Exists())
            {
                problem = "「" + label + "」の画面が見つからない（閉じた）。撮っていない";
                return false;
            }
            var made = new LocalWatch(source, save, allowed, Math.Min(60000, Math.Max(200, intervalMs)), Math.Min(300, Math.Max(0, seconds)), Math.Min(200, Math.Max(1, maxFrames)), small);
            made.Token = DateTime.Now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            made.Directory = Path.Combine(root, "watch-" + made.Token);
            var first = source.Shoot();
            if (first == null)
            {
                problem = !source.Exists() ? "「" + label + "」の画面が見つからない（閉じた）。撮っていない"
                    : source.Problem ?? "「" + label + "」の画面を撮れなかった（しまってある（最小化）など）。撮っていない";
                return false;
            }
            try
            {
                System.IO.Directory.CreateDirectory(made.Directory);
            }
            catch (Exception ex)
            {
                problem = "撮った絵を置くフォルダを作れなかった（" + ex.Message + "）";
                return false;
            }
            if (!made.Put(first, null, "frame-1.png"))
            {
                problem = "撮った絵を書けなかった（" + made.Directory + "）";
                return false;
            }
            // 前の見張りは、次が始まったので済ませる（一度に 1 つ）
            // （前のものの鍵は、CurrentGate の外で取る。前のもののスレッドは、自分の鍵の中で CurrentGate を取るので、逆の順で取ると止まる）
            LocalWatch before;
            lock (CurrentGate)
            {
                before = _current;
                _current = made;
            }
            if (before != null) before.End("replaced");
            lock (made._gate)
            {
                made._last = first;
                made._log.Append("1\t0\t0\t0\t").Append(first.Width).Append('\t').Append(first.Height).Append('\t').Append(first.Width).Append('\t').Append(first.Height).Append("\t0\n");
                made.PutText(made._log.ToString(), "log.txt");
                if (made._seconds == 0 || made._maxFrames == 1) made.EndLocked(made._seconds == 0 ? "time" : "frames");
                else made.State(null);
            }
            if (!made.Ended)
            {
                var thread = new Thread(made.Loop) { IsBackground = true, Name = "Tsuzuri watch " + made.Token };
                thread.Start();
            }
            watch = made;
            return true;
        }

        /// <summary>止める（待たない。どのスレッドからでも。済んでいれば何もしない）。state は、その場で done・stopped になる。</summary>
        public void Stop()
        {
            End("stopped");
        }

        /// <summary>今の様子（state.txt・log.txt と同じもの。ファイルを介さない）。</summary>
        public WatchState Read()
        {
            lock (_gate) return WatchState.Parse(_stateText, _log.ToString());
        }

        /// <summary>済んだか。</summary>
        public bool Ended
        {
            get
            {
                lock (_gate) return _ended;
            }
        }

        private void End(string reason)
        {
            lock (_gate) EndLocked(reason);
        }

        private void EndLocked(string reason)
        {
            if (_ended) return;
            _ended = true;
            State(reason);
            _wake.Set();
            lock (CurrentGate)
            {
                if (ReferenceEquals(_current, this)) _current = null;
            }
        }

        private int Elapsed
        {
            get { return (int)(DateTime.UtcNow - _started).TotalMilliseconds; }
        }

        private void Loop()
        {
            try
            {
                var next = _started.AddMilliseconds(_intervalMs);
                while (true)
                {
                    var wait = next - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero && _wake.WaitOne(wait)) return;   // 止められた
                    var now = DateTime.UtcNow;
                    var interval = TimeSpan.FromMilliseconds(_intervalMs);
                    var later = now + TimeSpan.FromMilliseconds(_intervalMs / 2.0);
                    next = next + interval > later ? next + interval : later;
                    lock (_gate)
                    {
                        if (_ended) return;
                    }
                    // 見張りの途中でも、許しが切れたら止める（利用者が「停止」を押した・ほかの画面を選び直した）
                    if (_allowed != null && !_allowed())
                    {
                        End("disallowed");
                        return;
                    }
                    var over = (now - _started).TotalSeconds >= _seconds;
                    var frame = _source.Shoot();   // 撮るのは、鍵の外で（止めるのを待たせない）
                    lock (_gate)
                    {
                        if (_ended) return;
                        if (!Step(frame)) return;
                        if (_frames >= _maxFrames) EndLocked("frames");
                        else if (over) EndLocked("time");
                        else State(null);
                        if (_ended) return;
                    }
                }
            }
            catch (Exception)
            {
                // 思わぬ失敗: 撮れなくなったものとして済ませる（「続いている」のまま残さない）
                End("gone");
            }
        }

        /// <summary>撮った 1 枚を比べて、変わっていればコマとして残す（_gate の中で）。済ませたら false。</summary>
        private bool Step(RawFrame frame)
        {
            if (frame == null)
            {
                // 撮る側に「許していない」と断られた（Mac の受け口への許しの知らせが途切れた）
                if (_source.Refused)
                {
                    EndLocked("disallowed");
                    return false;
                }
                // 一度撮れないだけでは止めない（動かしている最中など）。続けて 3 回、か、相手が無くなったら済む
                _misses++;
                if (_misses >= 3 || !_source.Exists())
                {
                    EndLocked("gone");
                    return false;
                }
                return true;
            }
            _misses = 0;
            _samples++;
            var area = FrameDiff.Changed(_last, frame, _minCells);
            if (area == null) return true;
            _frames++;
            var resized = frame.Width != _last.Width || frame.Height != _last.Height;
            // 変わった所は、固まりごとに分けて置く。全部の広さの 2 倍が全体より大きければ、全体だけ（分けても軽くならない）
            var pieces = resized ? new List<ShotPiece>() : FrameDiff.ChangedPieces(_last, frame);
            var part = !resized && pieces.Count > 0 && pieces.Sum(piece => (long)piece.Width * piece.Height) * 2 <= (long)frame.Width * frame.Height;
            Put(frame, null, "frame-" + _frames + ".png");
            var listed = string.Empty;
            if (part && pieces.Count > 1)
            {
                for (var index = 0; index < pieces.Count; index++) Put(frame, pieces[index], "frame-" + _frames + ".p" + (index + 1) + ".png");
                listed = string.Join(";", pieces.Select(piece => piece.X + "," + piece.Y + "," + piece.Width + "," + piece.Height));
            }
            else if (part)
            {
                Put(frame, pieces[0], "frame-" + _frames + ".part.png");
            }
            var box = part && pieces.Count == 1 ? pieces[0] : area;
            _log.Append(_frames).Append('\t').Append(Elapsed).Append('\t').Append(box.X).Append('\t').Append(box.Y).Append('\t').Append(box.Width).Append('\t').Append(box.Height)
                .Append('\t').Append(frame.Width).Append('\t').Append(frame.Height).Append('\t').Append(part ? 1 : 0).Append('\t').Append(listed).Append('\n');
            PutText(_log.ToString(), "log.txt");
            _last = frame;
            return true;
        }

        /// <summary>state.txt を書く（reason が null なら、続いている。_gate の中で）。</summary>
        private void State(string reason)
        {
            _stateText = (reason == null ? "running\t" : "done\t" + reason) + "\t" + Elapsed + "\t" + _samples + "\t" + _frames + "\n";
            PutText(_stateText, "state.txt");
        }

        /// <summary>絵を書く（書きかけを読ませないよう、別の名前で書いてから替える）。</summary>
        private bool Put(RawFrame frame, ShotPiece area, string name)
        {
            var path = Path.Combine(Directory, name);
            var temp = path + ".tmp";
            try
            {
                if (!_save(frame, area, temp)) return false;
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
                return true;
            }
            catch (Exception)
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception)
                {
                }
                return false;
            }
        }

        private void PutText(string text, string name)
        {
            var path = Path.Combine(Directory, name);
            var temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
            catch (Exception)
            {
                // 書けなければ、次で書き直す（読む側は、読めなければ次で読む）
            }
        }
    }
}
