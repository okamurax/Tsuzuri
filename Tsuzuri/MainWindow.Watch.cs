using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Tsuzuri.Capture;

namespace Tsuzuri
{
    // MainWindow の一部: 画面の見張り（2026-12-09。SPEC 19章。利用者の希望: Claude が必要だと判断したときに、許した画面だけを自分で撮る・
    // 動きを掴む。全部の絵を渡すとトークンが無駄なので、手元で撮って変わった所だけを掴み、Claude には記録の文を渡して、絵は選んだ分だけ見せる。
    // Claude が止め忘れても、こちらで止める）。
    //
    // 撮る・比べるのは Mac の受け口（tools/mac-capture。細かい間隔で撮り、最後に残したコマから変わったものだけを残す）。
    // Tsuzuri は歯止め: 利用者が許している間だけ（許しは操作と 1 つ。MainWindow.Operate.cs）・選んだ対象だけ・長さと間隔とコマの数と渡す絵の枚数の上限・
    // 見張っている間の知らせと「止める」。Claude は watch.ps1 → パイプ（watch-…）で頼む。記録を文にするのは Capture/ScreenWatch.cs（画面に頼らない）。
    // コマの絵は %LOCALAPPDATA%\Tsuzuri\ai\captures\watch-日時 に写す（3 日で消す）。Claude には、選んだコマのファイルの場所を返す（Read で読む）。
    public partial class MainWindow
    {
        internal const int WatchMaxSeconds = 180;
        private const int WatchDefaultSeconds = 30;
        private const int WatchMinInterval = 500;
        private const int WatchMaxInterval = 10000;

        /// <summary>1 回の見張りで残すコマの上限（達したら早めに止まる）と、Claude に渡す絵の上限。</summary>
        private const int WatchMaxFrames = 40;
        private const int WatchMaxImages = 12;

        private static readonly object WatchGate = new object();

        /// <summary>今の、または最後の見張り（WatchGate の中で触る）。</summary>
        private static WatchRun _watch;

        /// <summary>会話ごとの、最後の見張り（記録とコマを読むのは、始めた会話だけ。ほかの会話が次を始めても、自分の記録は残る。WatchGate の中で触る）。</summary>
        private static readonly Dictionary<string, WatchRun> WatchRuns = new Dictionary<string, WatchRun>(StringComparer.Ordinal);

        /// <summary>始める頼みを受け口に出している最中（重ねて始めさせない）と、それを頼んだ会話。</summary>
        private static bool _watchStarting;
        private static string _watchStartingOwner;

        private static Window _watchNotice;
        private static TextBlock _watchNoticeText;

        /// <summary>知らせの窓を出せなかった（その見張りの間は、出し直そうとしない。下の段の一言と「停止」は出ている）。</summary>
        private static bool _watchNoticeFailed;

        private sealed class WatchRun
        {
            public string Token;

            /// <summary>始めた会話（会話の印。記録を読む・コマを読む・止めるのは、この会話だけ）。</summary>
            public string Owner;
            public CaptureWindow Window;
            public string Folder;
            public string Local;
            public int Seconds;
            public int IntervalMs;
            public DateTime Started = DateTime.UtcNow;
            public WatchState State;
            public readonly HashSet<string> Images = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public bool Done
            {
                get { return State != null && State.Done; }
            }
        }

        private const string WatchNotAllowed = "画面を見る・録画することは、今、利用者が許していない（撮っていない）。利用者に、セッションの切り替えのウィンドウの会話の端末の下の段の「画面」の行の「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で、対象の画面を選んでもらってから、頼み直す（選ぶのは利用者。こちらからはできない）。";
        private const string WatchNoTarget = "撮る画面が選ばれていない（撮っていない）。利用者に、セッションの切り替えのウィンドウの会話の端末の下の段の「画面」の行の「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で、対象の画面を選んでもらってから、頼み直す（選ぶのは利用者。こちらからはできない）。";

        private static string WatchAnswer(string kind, string message)
        {
            return kind + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(message ?? string.Empty));
        }

        /// <summary>
        /// Claude の頼み（watch.ps1。パイプのスレッドから。画面のスレッドは待たない）。頼みは watch-start→秒→間隔(ミリ秒)→小さな変化も拾うか(0/1)→会話の印、
        /// watch-status→会話の印、watch-frame→コマの番号→whole か part→会話の印、watch-stop→会話の印。返すのは1行で、ok（済んだ・できた）・run（見張りが続いている）・error と、文の Base64。
        /// 記録・コマ・止めるは、始めた会話だけ（ほかの会話が止めたり、渡せる絵の枚数を使ったりしない）。
        /// </summary>
        private static string ServeWatch(string request)
        {
            try
            {
                var fields = request.Split('\t');
                Func<int, string> field = index => fields.Length > index ? fields[index].Trim() : string.Empty;
                switch (fields[0])
                {
                    case "watch-start": return StartWatch(field(1), field(2), field(3) == "1", field(4));
                    case "watch-status": return WatchStatus(field(1));
                    case "watch-frame": return WatchFrameAnswer(field(1), field(2) == "whole", field(3));
                    case "watch-stop": return StopWatchByClaude(field(1));
                    default: return WatchAnswer("error", "知らない頼み（" + fields[0] + "）。watch.ps1 を使う。");
                }
            }
            catch (Exception ex)
            {
                return WatchAnswer("error", "見張りの頼みを扱えなかった（" + ex.GetType().Name + " " + ex.Message + "）。");
            }
        }

        private const string WatchOthers = "今動いている見張りは、ほかの会話が始めたものなので、この会話からは止められない（何もしていない）。この会話で見張りたいときは、それが済むのを待つか、利用者に画面の右上の「止める」で止めてもらう。";
        private const string WatchRevoked = "利用者が「停止」を押している（か、許しが切れた）。動いていた録画は止まり、撮ってあった記録とコマも、今は読めない。頼まれずに始め直さない。続けるには、利用者に「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で選び直してもらう（選び直せば、前の記録とコマはまた読める）。";

        /// <summary>この会話が最後に始めた見張り（無ければ null。WatchGate の中で）。</summary>
        private static WatchRun MyWatch(string owner)
        {
            WatchRun run;
            return WatchRuns.TryGetValue(owner ?? string.Empty, out run) ? run : null;
        }

        /// <summary>今の（最後の）見張りが、ほかの会話のものか（WatchGate の中で）。</summary>
        private static bool OthersWatch(WatchRun run, string owner)
        {
            return run != null && !string.Equals(run.Owner ?? string.Empty, owner ?? string.Empty, StringComparison.Ordinal);
        }

        private static string StartWatch(string secondsText, string intervalText, bool small, string owner)
        {
            int seconds, interval;
            if (!int.TryParse(secondsText, out seconds)) seconds = WatchDefaultSeconds;
            if (!int.TryParse(intervalText, out interval)) interval = 1000;
            if (seconds < 0 || seconds > WatchMaxSeconds) return WatchAnswer("error", "見張る長さ（-Seconds）は 1〜" + WatchMaxSeconds + " 秒（" + seconds + " 秒は頼めない。撮っていない）。");
            if (seconds > 0 && (interval < WatchMinInterval || interval > WatchMaxInterval)) return WatchAnswer("error", "間隔は " + (WatchMinInterval / 1000.0).ToString("0.0") + "〜" + (WatchMaxInterval / 1000) + " 秒（撮っていない）。");
            if (!ScreenAllowed) return WatchAnswer("error", WatchNotAllowed);
            var target = AppCore.Settings.CaptureWindow;
            if (target == null) return WatchAnswer("error", WatchNoTarget);
            lock (WatchGate)
            {
                if (_watchStarting || (_watch != null && !_watch.Done))
                {
                    var mine = _watchStarting ? string.Equals(_watchStartingOwner ?? string.Empty, owner ?? string.Empty, StringComparison.Ordinal) : !OthersWatch(_watch, owner);
                    return WatchAnswer("error", mine
                        ? "この会話が始めた見張りが、まだ動いている（一度に 1 つ。新しくは始めていない。-Shot もできない）。-Status で様子を見るか、-Stop で止めてから頼み直す。"
                        : "ほかの会話が見張っている（一度に 1 つ。新しくは始めていない。この会話からは止められない）。済むのを待つか、利用者に画面の右上の「止める」で止めてもらう。");
                }
                _watchStarting = true;
                _watchStartingOwner = owner;
            }
            WatchRun run = null;
            try
            {
                var folder = CaptureFolder;
                MacCapture.Sweep(CaptureSaveFolder);
                string token, problem;
                CaptureWindow shot;
                if (!MacCapture.WatchStart(folder, target, interval, seconds, WatchMaxFrames, small, CaptureTimeout, out token, out shot, out problem))
                {
                    // 撮る画面を閉じていた: 「キャプチャ画像を添付」と同じく、選びを空に戻す
                    if (problem != null && problem.Contains("画面が見つからない"))
                    {
                        AppDispatcher.BeginInvoke(new Action(delegate
                        {
                            if (ReferenceEquals(AppCore.Settings.CaptureWindow, target)) AppCore.Settings.CaptureWindow = null;
                            RefreshSessionBar();
                        }));
                        return WatchAnswer("error", "選んであった画面「" + target.Label + "」が見つからない（閉じた・アプリを終えた・題が変わった。撮っていない）。利用者に、「画面」の行の「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で選び直してもらう。");
                    }
                    return WatchAnswer("error", "見張りを始められなかった（撮っていない）: " + problem);
                }
                // 許しを、頼んでいる間に外していた: 始まったものを止める
                if (!ScreenAllowed)
                {
                    MacCapture.WatchStop(folder, token, CaptureTimeout);
                    return WatchAnswer("error", WatchNotAllowed);
                }
                run = new WatchRun
                {
                    Token = token, Owner = owner, Window = shot ?? target, Folder = folder, Seconds = seconds, IntervalMs = interval,
                    Local = Path.Combine(CaptureSaveFolder, "watch-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")),
                };
                lock (WatchGate)
                {
                    _watch = run;
                    WatchRuns[owner ?? string.Empty] = run;
                }
            }
            finally
            {
                lock (WatchGate) _watchStarting = false;
            }
            Task.Run(() => FollowWatch(run));
            AppDispatcher.BeginInvoke(new Action(RefreshWatchUi));
            if (seconds == 0)
            {
                // 1 枚撮るだけ: 済むのを少し待って、その絵の場所まで返す
                var until = DateTime.UtcNow.AddSeconds(4);
                while (DateTime.UtcNow < until && !run.Done) Thread.Sleep(80);
                if (!run.Done) return WatchAnswer("error", "撮ったが、絵を持ってこられなかった。少し置いて -Status で確かめる。");
                return WatchFrameAnswer(run, 1, true);
            }
            return WatchAnswer("run", "見張りを始めた: 「" + run.Window.Label + "」を " + seconds + " 秒、" + WatchState.Seconds(interval) + "ごとに撮る。");
        }

        /// <summary>受け口の様子を追い、コマの絵を手元に写す（見張りごとの裏のスレッド）。済んだ・応えなくなったら終わる。</summary>
        private static void FollowWatch(WatchRun run)
        {
            try
            {
                FollowWatchLoop(run);
            }
            catch (Exception ex)
            {
                // 思わぬ失敗で追えなくなっても、「見張っている」のまま残さない
                Task.Run(() => MacCapture.WatchStopNoWait(run.Folder, run.Token));
                EndWatchLocally(run, "lost");
                AppDispatcher.BeginInvoke(new Action(delegate
                {
                    NoteUi("見張りを追えなくなりました: " + ex.GetType().Name + " " + ex.Message);
                    RefreshWatchUi();
                }));
            }
        }

        /// <summary>受け口の答えを待たずに、こちらで済んだことにする（もう済んでいれば何もしない）。</summary>
        private static void EndWatchLocally(WatchRun run, string reason)
        {
            lock (WatchGate)
            {
                if (run.Done) return;
                var last = run.State ?? new WatchState();
                last.Done = true;
                last.Reason = reason;
                run.State = last;
            }
        }

        private static void FollowWatchLoop(WatchRun run)
        {
            var failures = 0;
            var limit = run.Started.AddSeconds(run.Seconds + 20);
            while (true)
            {
                var state = MacCapture.WatchRead(run.Folder, run.Token);
                if (state != null)
                {
                    // 絵を写してから、様子を見せる（Claude がコマを頼んだときに、絵がもうある）
                    var copied = CopyWatchFrames(run, state);
                    if (copied || ++failures > 5)
                    {
                        failures = 0;
                        lock (WatchGate)
                        {
                            if (run.Done) return;   // こちらで先に済ませた（利用者が止めた・許しを外した）。あとから届いた様子で戻さない
                            run.State = state;
                        }
                        AppDispatcher.BeginInvoke(new Action(RefreshWatchUi));
                        if (state.Done) return;
                    }
                }
                if (DateTime.UtcNow > limit)
                {
                    // 受け口が止まった・共有フォルダが切れた: こちらで済んだことにする（受け口が動いていれば、止めさせる）
                    Task.Run(() => MacCapture.WatchStop(run.Folder, run.Token, TimeSpan.FromSeconds(2)));
                    EndWatchLocally(run, "lost");
                    AppDispatcher.BeginInvoke(new Action(RefreshWatchUi));
                    return;
                }
                Thread.Sleep(400);
                lock (WatchGate)
                {
                    if (run.Done) return;
                }
            }
        }

        private static bool CopyWatchFrames(WatchRun run, WatchState state)
        {
            try
            {
                var source = MacCapture.WatchFolder(run.Folder, run.Token);
                Directory.CreateDirectory(run.Local);
                foreach (var frame in state.Frames)
                {
                    foreach (var name in frame.HasPart ? new[] { frame.WholeFile }.Concat(frame.PartFiles) : new[] { frame.WholeFile })
                    {
                        var to = Path.Combine(run.Local, name);
                        if (File.Exists(to)) continue;
                        // 写しかけを Claude に読ませないよう、別の名前で写してから替える
                        File.Copy(Path.Combine(source, name), to + ".tmp", true);
                        File.Move(to + ".tmp", to);
                    }
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string WatchStatus(string owner)
        {
            WatchRun run;
            WatchState state;
            int left;
            bool others;
            lock (WatchGate)
            {
                run = MyWatch(owner);
                state = run != null ? run.State : null;
                left = run != null ? WatchMaxImages - run.Images.Count : 0;
                others = _watch != null && !_watch.Done && OthersWatch(_watch, owner);
            }
            if (run == null)
            {
                return WatchAnswer("error", "この会話の見張りの記録は無い（この起動では、この会話はまだ一度も始めていない）。"
                    + (others ? "今は、ほかの会話が始めた見張りが動いている（その記録は読めない。済むまで、この会話からは始められない）。" : "-Start か -Shot で始める。"));
            }
            // 許しを外したあとは、前の記録も渡さない
            if (!ScreenAllowed) return WatchAnswer("error", WatchRevoked);
            if (state == null) return WatchAnswer("run", "見張りを始めたところ（まだ様子が届いていない）: 「" + run.Window.Label + "」");
            var text = state.Describe("「" + run.Window.Label + "」", run.Seconds, run.IntervalMs, left);
            return WatchAnswer(state.Done ? "ok" : "run", text);
        }

        private static string WatchFrameAnswer(string numberText, bool whole, string owner)
        {
            int number;
            if (!int.TryParse(numberText, out number)) return WatchAnswer("error", "コマの番号を -Frame に付ける。");
            WatchRun run;
            lock (WatchGate) run = MyWatch(owner);
            if (run == null) return WatchAnswer("error", "この会話の見張りの記録は無い（コマも無い。ほかの会話の見張りのコマは読めない）。-Start か -Shot で始める。");
            return WatchFrameAnswer(run, number, whole);
        }

        private static string WatchFrameAnswer(WatchRun run, int number, bool whole)
        {
            // 許しを外したあとは、前に撮った絵も渡さない
            if (!ScreenAllowed) return WatchAnswer("error", WatchRevoked);
            lock (WatchGate)
            {
                var state = run.State;
                if (state == null) return WatchAnswer("error", "見張りを始めたところで、まだ様子が届いていない。少し置いて -Status で確かめる。");
                var frame = state.Find(number);
                if (frame == null) return WatchAnswer("error", "コマ " + number + " は無い（ある番号は " + string.Join("・", state.Frames.Select(item => item.Number)) + "）。");
                var part = !whole && frame.HasPart;
                // 変わった所が離れていくつかあるコマは、固まりごとの小さな絵に分けてある（1 回の頼みで全部を返し、渡した画像の数は 1 枚に数える: 合わせても全体の半分より狭い）
                var pieces = part && frame.Pieces.Count > 1 ? frame.PartFiles.Select(name => Path.Combine(run.Local, name)).ToList() : null;
                var path = pieces != null ? pieces[0] : Path.Combine(run.Local, part ? frame.PartFile : frame.WholeFile);
                if (!File.Exists(path) || (pieces != null && pieces.Any(each => !File.Exists(each)))) return WatchAnswer("error", "コマ " + number + " の絵を持ってこられなかった（Mac の受け口のフォルダから写せなかった）。");
                if (!run.Images.Contains(path) && run.Images.Count >= WatchMaxImages)
                {
                    return WatchAnswer("error", "この見張りで渡せる画像は " + WatchMaxImages + " 枚までで、もう渡しきった（コマ " + number + " は渡していない）。前に渡したコマは、同じ頼みでもう一度読める。足りなければ、分かったことと足りないことを利用者に伝える。");
                }
                run.Images.Add(path);
                var text = new StringBuilder();
                text.Append("コマ ").Append(frame.Number).Append("（").Append(WatchState.Seconds(frame.Ms)).Append("。「").Append(run.Window.Label).Append("」）の");
                if (pieces != null)
                {
                    text.Append("変わった所だけを、").Append(pieces.Count).Append(" つに分けた画像（全体 ").Append(frame.FullWidth).Append("×").Append(frame.FullHeight).Append(" のうち。ほかは 1 つ前のコマ ").Append(frame.Number - 1).Append(" と同じ）:");
                    for (var index = 0; index < pieces.Count; index++)
                    {
                        var piece = frame.Pieces[index];
                        text.Append("\n  ").Append(index + 1).Append(") 左から ").Append(piece.X).Append("・上から ").Append(piece.Y).Append(" の ").Append(piece.Width).Append("×").Append(piece.Height)
                            .Append("  画像のファイル（Read で読む）: ").Append(pieces[index]);
                    }
                    text.Append("\n要る画像だけ読めばよい。");
                }
                else if (part) text.Append("変わった所だけ: 全体 ").Append(frame.FullWidth).Append("×").Append(frame.FullHeight).Append(" のうち、左から ").Append(frame.X).Append("・上から ").Append(frame.Y).Append(" の ").Append(frame.Width).Append("×").Append(frame.Height).Append("（ほかは 1 つ前のコマ ").Append(frame.Number - 1).Append(" と同じ）");
                else text.Append("全体（").Append(frame.FullWidth).Append("×").Append(frame.FullHeight).Append("）").Append(!whole && frame.Number > 1 ? "。このコマは、変わった所だけの絵が無い" : string.Empty);
                if (pieces == null) text.Append("\n画像のファイル（Read で読む）: ").Append(path);
                if (run.Seconds > 0) text.Append("\nこの見張りで渡せる画像は、あと ").Append(WatchMaxImages - run.Images.Count).Append(" 枚。");
                return WatchAnswer("ok", text.ToString());
            }
        }

        private static string StopWatchByClaude(string owner)
        {
            WatchRun run;
            lock (WatchGate)
            {
                if (_watch != null && !_watch.Done && OthersWatch(_watch, owner)) return WatchAnswer("error", WatchOthers);
                run = MyWatch(owner);
            }
            if (run == null || run.Done) return WatchAnswer("ok", "この会話の見張りは動いていない（止めるものが無い）。" + (run != null ? "この会話の最後の見張りの記録は -Status で読める。" : string.Empty));
            var reached = MacCapture.WatchStop(run.Folder, run.Token, CaptureTimeout);
            var until = DateTime.UtcNow.AddSeconds(3);
            while (reached && DateTime.UtcNow < until && !run.Done) Thread.Sleep(80);
            // 受け口が応えなくても、こちらでは済んだことにする（「続いている」のまま、ほかの会話まで待たせない。受け口は頼んだ長さで止まる）
            EndWatchLocally(run, "stopped");
            AppDispatcher.BeginInvoke(new Action(RefreshWatchUi));
            return WatchStatus(owner);
        }

        /// <summary>利用者が止める（知らせの「止める」・下の段の「止める」・許しを外した）。</summary>
        private static void StopWatchByUser()
        {
            WatchRun run;
            lock (WatchGate) run = _watch;
            if (run == null || run.Done) return;
            // こちらでは今すぐ済んだことにする（受け口に届くのを待たない。Claude にも「止められた」と返る）。受け口には、届くまで何度か頼む
            EndWatchLocally(run, "stopped");
            Task.Run(() =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (MacCapture.WatchStop(run.Folder, run.Token, CaptureTimeout)) return;
                }
            });
            RefreshWatchUi();
        }

        /// <summary>終えるとき: 動いている見張りを止める頼みを置く（置けるまで少しだけ待つ。届かなくても、受け口が頼んだ長さで止める）。</summary>
        internal static void StopWatchQuietly()
        {
            WatchRun run;
            lock (WatchGate) run = _watch;
            if (run == null || run.Done) return;
            EndWatchLocally(run, "stopped");
            try
            {
                Task.Run(() => MacCapture.WatchStopNoWait(run.Folder, run.Token)).Wait(TimeSpan.FromMilliseconds(800));
            }
            catch (Exception)
            {
            }
        }

        /// <summary>見張っている最中なら、下の段と知らせに出す一言。していなければ null（画面のスレッドで）。</summary>
        private static string WatchingLabel()
        {
            lock (WatchGate)
            {
                var run = _watch;
                if (run == null || run.Done || run.Seconds == 0) return null;   // 1 枚撮るだけ（長さ 0）は、すぐ済むので出さない
                var passed = (int)(DateTime.UtcNow - run.Started).TotalSeconds;
                return "Claude が見張っています: " + run.Window.Label + "（" + Math.Min(passed, run.Seconds) + " / " + run.Seconds + " 秒）";
            }
        }

        /// <summary>見張りの様子が変わった（画面のスレッドで）: 下の段と、右上の知らせを合わせる。</summary>
        private static void RefreshWatchUi()
        {
            PaintSessionBarCapture();
            var label = WatchingLabel();
            if (label == null)
            {
                _watchNoticeFailed = false;
                if (_watchNotice != null)
                {
                    var notice = _watchNotice;
                    _watchNotice = null;
                    _watchNoticeText = null;
                    notice.Close();
                    string reason;
                    lock (WatchGate) reason = _watch != null && _watch.State != null ? _watch.State.Reason : null;
                    SessionStatus("Claude の見張りが済んだ（" + WatchState.ReasonText(reason) + "）");
                }
                return;
            }
            if (_watchNotice == null && !_watchNoticeFailed) ShowWatchNotice();
            if (_watchNoticeText != null) _watchNoticeText.Text = "● " + label;
        }

        /// <summary>右上の小さな知らせと「止める」（前に出すが、キーボードは取らない。セッションの切り替えのウィンドウを隠していても見える）。</summary>
        private static void ShowWatchNotice()
        {
            try
            {
                _watchNoticeText = new TextBlock { FontSize = 13, Foreground = Views.DarkUi.Res("TextPrimary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 8, 10, 8) };
                var stop = new Button { Content = "止める", FontSize = 12, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 6, 10, 6), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
                var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
                if (style != null) stop.Style = style;
                stop.Click += delegate { StopWatchByUser(); };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(_watchNoticeText);
                row.Children.Add(stop);
                var before = Application.Current != null ? Application.Current.MainWindow : null;
                var notice = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    SizeToContent = SizeToContent.WidthAndHeight,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Topmost = true,
                    Focusable = false,
                    Background = Views.DarkUi.Res("SidebarBackground"),
                    BorderBrush = Views.DarkUi.Res("FrameBorder"),
                    BorderThickness = new Thickness(1),
                    Content = row,
                };
                // 最初に作った窓はアプリの MainWindow になる。知らせをそれにしない（起動の知らせと同じ）
                if (Application.Current != null && ReferenceEquals(Application.Current.MainWindow, notice)) Application.Current.MainWindow = before;
                var area = SystemParameters.WorkArea;
                notice.Left = area.Right - 420;
                notice.Top = area.Top + 12;
                // 大きさが決まったら、右上に寄せる（文字が変わって幅が変わっても）
                notice.SizeChanged += delegate { notice.Left = SystemParameters.WorkArea.Right - notice.ActualWidth - 12; };
                _watchNotice = notice;
                notice.Show();
            }
            catch (Exception ex)
            {
                _watchNotice = null;
                _watchNoticeText = null;
                _watchNoticeFailed = true;
                NoteUi("見張りの知らせを出せませんでした: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>今の状態の段に足す、動いている録画の一言（無ければ空）。</summary>
        private static string WatchRunningNote(string owner)
        {
            lock (WatchGate)
            {
                if (_watch != null && !_watch.Done && _watch.Seconds > 0)
                {
                    return OthersWatch(_watch, owner) ? "今、ほかの会話が始めた録画（見張り）が動いている（済むまで、この会話からは watch.ps1 では撮れない。operate.ps1 の -Look と操作はできる）。" : "今、この会話が始めた録画（見張り）が動いている。";
                }
            }
            return string.Empty;
        }
    }
}
