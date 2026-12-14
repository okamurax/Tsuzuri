using System;
using System.Collections.Generic;
using System.Globalization;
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
    // 撮って比べるのは Tsuzuri の中（Capture/LocalWatch.cs。細かい間隔で撮り、最後に残したコマから変わったものだけを残す。2026-12-10 から。前は Mac の受け口がしていた）。
    // 撮るのは、Windows のウィンドウ（今は Tsuzuri のブラウザ・図エディタのウィンドウ）なら Windows の中（Capture/WindowSource.cs）、Mac のアプリのウィンドウなら Mac の受け口（MacLink。1 枚ずつ絵をそのまま送ってもらう）。
    // Tsuzuri は歯止め: 利用者が許している間だけ（MainWindow.ScreenGrant.cs）・選んだ対象だけ・長さと間隔とコマの数の上限・
    // 見張っている間の知らせと「止める」。Claude は watch.ps1 → パイプ（watch-…）で頼む。記録を文にするのは Capture/ScreenWatch.cs（画面に頼らない）。
    // コマの絵は %LOCALAPPDATA%\Tsuzuri\ai\captures\watch-番号 に見張りが直に書く（3 日で消す）。Claude には、選んだコマのファイルの場所を返す（Read で読む）。
    public partial class MainWindow
    {
        internal const int WatchMaxSeconds = 3600;   // 2026-12-14 に 180 から（利用者の判断: 録画の上限は多めに。1 時間分くらいあってよい。置く所は Dropbox の外の %LOCALAPPDATA% で、代わりに定期的に掃除する。MacCapture.Sweep）
        private const int WatchDefaultSeconds = 30;
        private const int WatchMinInterval = 200;   // 2026-12-10 に 0.5 秒から（利用者の判断: 一瞬の変化も捕まえられるように。Mac の受け口の下限と同じ）
        private const int WatchMaxInterval = 10000;

        /// <summary>1 回の見張りで残すコマの上限（達したら早めに止まる）。Claude に渡す絵の枚数には上限を付けない（2026-12-10。利用者の判断: 見る頻度と量は Claude の自由）。</summary>
        private const int WatchMaxFrames = 1000;   // 2026-12-14 に 40 から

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
            /// <summary>始めた会話（会話の印。記録を読む・コマを読む・止めるのは、この会話だけ）。</summary>
            public string Owner;
            public CaptureWindow Window;

            /// <summary>コマの絵のフォルダ（見張りが直に書く）。</summary>
            public string Local;
            public int Seconds;
            public int IntervalMs;
            public DateTime Started = DateTime.UtcNow;
            public WatchState State;

            /// <summary>撮って比べている見張り（Tsuzuri の中。2026-12-10）。</summary>
            public LocalWatch Engine;

            public bool Done
            {
                get { return State != null && State.Done; }
            }
        }


        private static System.Threading.Timer _captureSweep;

        /// <summary>
        /// 撮った絵の掃除を、起動のときと 1 時間ごとに回す（2026-12-14。利用者の判断: 録画の上限は多めにして、代わりに定期的に掃除する）。
        /// 3 日より古いものと、合計が MacCapture.SweepMaxBytes を超えた分の古い見張りを消す。見張りを始めるたびにも回す。何度呼んでも 1 つ。
        /// </summary>
        internal static void StartCaptureSweep()
        {
            if (_captureSweep != null) return;
            var timer = new System.Threading.Timer(delegate { SweepCaptures(); }, null, TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
            if (Interlocked.CompareExchange(ref _captureSweep, timer, null) != null) timer.Dispose();
        }

        /// <summary>撮った絵の掃除。会話ごとの最後の見張り（まだ記録とコマを読める）のフォルダは消さない。</summary>
        private static void SweepCaptures()
        {
            // 閉じた会話の見張りは、もう読めないので守らない（一覧からも外す）。会話の一覧は画面のスレッドで読む（読めなければ、今回は外さない）
            HashSet<string> live = null;
            try
            {
                live = AppDispatcher.Invoke(new Func<HashSet<string>>(() => new HashSet<string>(AppAi.Tabs.Select(tab => tab.Id ?? string.Empty), StringComparer.Ordinal)), TimeSpan.FromSeconds(5)) as HashSet<string>;
            }
            catch (Exception)
            {
            }
            List<string> keep;
            lock (WatchGate)
            {
                if (live != null)
                    foreach (var gone in WatchRuns.Where(pair => !live.Contains(pair.Key) && pair.Value.Done && !ReferenceEquals(pair.Value, _watch)).Select(pair => pair.Key).ToList()) WatchRuns.Remove(gone);
                keep = WatchRuns.Values.Where(run => run.Local != null).Select(run => run.Local).ToList();
            }
            MacCapture.Sweep(CaptureSaveFolder, MacCapture.SweepMaxBytes, keep);
        }

        private static string WatchAnswer(string kind, string message)
        {
            return kind + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(message ?? string.Empty));
        }

        /// <summary>
        /// Claude の頼み（watch.ps1。パイプのスレッドから。画面のスレッドは待たない）。頼みは watch-start→秒→間隔(ミリ秒)→小さな変化も拾うか(0/1)→会話の印、
        /// watch-status→会話の印、watch-frame→コマの番号→whole か part→会話の印、watch-stop→会話の印、watch-shot→範囲→会話の印（範囲を指して 1 枚。2026-12-10）。返すのは1行で、ok（済んだ・できた）・run（見張りが続いている）・error と、文の Base64。
        /// MCP の受け口（TsuzuriMcp。2026-12-10）からの頼みは、会話の印の後ろに「mcp」が付く。コマの絵を返す答え（watch-start の 1 枚・watch-frame）だけ、後ろに画像のパスの欄（Base64）を足す。
        /// 記録・コマ・止めるは、始めた会話だけ（ほかの会話が止めたり、記録を読んだりしない）。
        /// </summary>
        private static string ServeWatch(string request)
        {
            try
            {
                var fields = request.Split('\t');
                Func<int, string> field = index => fields.Length > index ? fields[index].Trim() : string.Empty;
                switch (fields[0])
                {
                    case "watch-start": return StartWatch(field(1), field(2), field(3), field(4), field(5) == "mcp");
                    case "watch-shot": return ShotAnswer(field(1), field(2), field(3) == "mcp");   // 範囲を指して 1 枚（2026-12-10。MainWindow.WatchShot.cs）
                    case "watch-status": return WatchStatus(field(1));
                    case "watch-frame": return WatchFrameAnswer(field(1), field(2) == "whole", field(3), field(4) == "mcp");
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
        private const string WatchRevoked = "利用者が「停止」を押している（か、許しが切れた）。動いていた録画は止まり、撮ってあった記録とコマも、今は読めない。頼まれずに始め直さない。続けるには、利用者に「ウィンドウを選ぶ」で選び直してもらう（選び直せば、前の記録とコマはまた読める。ブラウザを画面で見ていたなら、ブラウザの「AI に任せる」を、図エディタを画面で見ていたなら、図エディタの「AI に見せる」を押し直してもらうのでもよい）。";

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

        private static string StartWatch(string secondsText, string intervalText, bool small, string owner, bool mcp)
        {
            WatchRun started;
            return StartWatch(secondsText, intervalText, small, null, owner, mcp, out started);
        }

        private static string StartWatch(string secondsText, string intervalText, bool small, string owner, bool mcp, out WatchRun started)
        {
            return StartWatch(secondsText, intervalText, small, null, owner, mcp, out started);
        }

        /// <summary>
        /// 見張りの頼みの 3 つ目の欄を読んで始める: 「0」か「1」（-Small）の後ろに、「;」で区切って付け足し（2026-12-14）:
        /// area:x,y,w,h（見張る範囲。全体の絵の画素）・until:change（変わったら済む）・until:settle（落ち着いたら済む）・all（間引かない）。
        /// </summary>
        private static string StartWatch(string secondsText, string intervalText, string flags, string owner, bool mcp)
        {
            var parts = (flags ?? string.Empty).Split(';');
            var options = new WatchOptions();
            var any = false;
            for (var index = 1; index < parts.Length; index++)
            {
                var part = parts[index].Trim();
                if (part.Length == 0) continue;
                any = true;
                if (part == "all") options.KeepAll = true;
                else if (part == "until:change" || part == "until:settle") options.Until = part.Substring(6);
                else if (part.StartsWith("area:", StringComparison.Ordinal))
                {
                    int reference;
                    string problem;
                    if (!ShotRegion.Parse(part, out reference, out options.Area, out problem)) return WatchAnswer("error", problem.Replace("（撮っていない）", "（見張りは始めていない）"));
                }
                else return WatchAnswer("error", "知らない付け足し「" + part + "」（見張りは始めていない）。watch.ps1 を使う。");
            }
            WatchRun started;
            return StartWatch(secondsText, intervalText, parts[0].Trim() == "1", any ? options : null, owner, mcp, out started);
        }

        /// <summary>間引かない見張り（-All）で残せるコマの上限）。</summary>
        private const int WatchAllFrames = 3600;   // 2026-12-14 に 200 から

        /// <param name="started">始めた見張り（断ったら null）。範囲を指して撮るとき（MainWindow.WatchShot.cs）に、撮った絵をこの run から直に取る（会話の最後の見張りを探し直すと、並べて頼んだ別の 1 枚を拾うことがある）。</param>
        private static string StartWatch(string secondsText, string intervalText, bool small, WatchOptions options, string owner, bool mcp, out WatchRun started)
        {
            started = null;
            int seconds, interval;
            if (!int.TryParse(secondsText, out seconds)) seconds = WatchDefaultSeconds;
            if (!int.TryParse(intervalText, out interval)) interval = 1000;
            if (seconds < 0 || seconds > WatchMaxSeconds) return WatchAnswer("error", "見張る長さ（-Seconds）は 1〜" + WatchMaxSeconds + " 秒（" + seconds + " 秒は頼めない。撮っていない）。");
            if (seconds > 0 && (interval < WatchMinInterval || interval > WatchMaxInterval)) return WatchAnswer("error", "間隔は " + (WatchMinInterval / 1000.0).ToString("0.0") + "〜" + (WatchMaxInterval / 1000) + " 秒（撮っていない）。");
            if (options != null && seconds == 0) return WatchAnswer("error", "範囲・-Until・-All は、見張り（-Start）に付ける（撮っていない）。");
            if (options != null && options.KeepAll && ((long)seconds * 1000 + interval - 1) / interval + 1 > WatchAllFrames)
                return WatchAnswer("error", "間引かずに残せるのは " + WatchAllFrames + " 枚まで（-Seconds " + seconds + "・-Interval " + (interval / 1000.0).ToString("0.0##", CultureInfo.InvariantCulture) + " では "
                                            + (((long)seconds * 1000 + interval - 1) / interval + 1) + " 枚になる。見張りは始めていない）。-Seconds を短くするか、-Interval を長くする（0.2 秒ごとなら 719 秒まで、1 秒ごとなら 3599 秒まで）。");
            var target = AppCore.Settings.CaptureWindow;
            if (!ScreenAllowed || target == null) return WatchAnswer("error", ScreenRefusal());
            lock (WatchGate)
            {
                if (_watchStarting || (_watch != null && !_watch.Done))
                {
                    var mine = _watchStarting ? string.Equals(_watchStartingOwner ?? string.Empty, owner ?? string.Empty, StringComparison.Ordinal) : !OthersWatch(_watch, owner);
                    if (!mine && (_watchStarting || _watch.Seconds == 0))
                        return WatchAnswer("error", "ほかの会話が今、画面を撮っている（一度に 1 つ。撮っていない）。数秒おいて 1 度だけ頼み直す（また断られたら、利用者に伝える）。");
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
                var folder = CaptureSaveFolder;
                SweepCaptures();
                string problem;
                LocalWatch engine;
                IFrameSource source;
                if (ScreenIsDrawing()) LoadDrawingBeforeShot();   // 図エディタ: Claude が書き換えた図を読み込んでから撮る（MainWindow.DrawingScreen.cs）
                if (target.Local) source = new WindowSource(new IntPtr(target.Handle));
                else
                {
                    // Mac のアプリのウィンドウ: 受け口に 1 枚ずつ撮ってもらう。許しは選んだときから送っているが、届く前に頼まれたときのために、ここでも送る
                    string unsent;
                    Link.Allow(target.Id, out unsent);
                    source = new MacWindowSource(Link, target.Id);
                }
                // 許しは、撮るたびにここで聞く（利用者が「停止」を押した・ほかの画面を選び直したら止まる）
                Func<bool> allowed = () => ScreenAllowed && ReferenceEquals(AppCore.Settings.CaptureWindow, target);
                if (!LocalWatch.Start(folder, source, WindowSource.Save, allowed, target.Label, interval, seconds, options != null && options.KeepAll ? WatchAllFrames : WatchMaxFrames, small, options, out engine, out problem))
                {
                    // 撮る画面を閉じていた: 許しを切る（閉じた画面が欄に残らないように）
                    if (problem != null && problem.Contains("画面が見つからない"))
                    {
                        AppDispatcher.BeginInvoke(new Action(delegate
                        {
                            if (ReferenceEquals(AppCore.Settings.CaptureWindow, target)) EndScreen("選んだウィンドウが見つからなくなった（閉じた・アプリを終えた）");
                        }));
                        string app;
                        lock (ScreenGate) app = _screenApp;
                        return WatchAnswer("error", "選んであったウィンドウ「" + target.Label + "」が見つからない（閉じた・アプリを終えた・題が変わった。撮っていない）。許しも切った。"
                            + (app == ScreenBrowser ? "対象は Tsuzuri のブラウザのウィンドウだったので、ブラウザを任せるのもやめた（browser.ps1 も使えない）。続けるには、利用者にブラウザの「AI に任せる」を押し直してもらう。"
                               : app == ScreenDrawing ? "対象は Tsuzuri の図エディタのウィンドウだった。続けるには、利用者に図エディタの「AI に見せる」を押し直してもらう。"
                               : "続けるには、" + ScreenHowToAllow));
                    }
                    return WatchAnswer("error", "見張りを始められなかった（撮っていない）: " + problem);
                }
                // 許しを、頼んでいる間に外していた: 始まったものを止める
                if (!ScreenAllowed)
                {
                    engine.Stop();
                    return WatchAnswer("error", ScreenRefusal());
                }
                run = new WatchRun { Owner = owner, Window = target, Seconds = seconds, IntervalMs = interval, Engine = engine, Local = engine.Directory };
                lock (WatchGate)
                {
                    _watch = run;
                    WatchRuns[owner ?? string.Empty] = run;
                }
                started = run;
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
                return WatchFrameAnswer(run, 1, true, mcp);
            }
            return WatchAnswer("run", "見張りを始めた: 「" + run.Window.Label + "」を " + (options != null && options.Until.Length > 0 ? "長くて " : string.Empty) + seconds + " 秒、" + WatchState.Seconds(interval) + "ごとに撮る。"
                                      + (options != null ? "\n" + WatchExtra(run.Engine).TrimEnd('\n') : string.Empty));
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
                run.Engine.Stop();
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
                var state = run.Engine.Read();
                if (state != null)
                {
                    lock (WatchGate)
                    {
                        if (run.Done) return;   // こちらで先に済ませた（利用者が止めた・許しを外した）。あとから届いた様子で戻さない
                        run.State = state;
                    }
                    AppDispatcher.BeginInvoke(new Action(RefreshWatchUi));
                    if (state.Done) return;
                }
                if (DateTime.UtcNow > limit)
                {
                    // 見張りが済まないまま長さを過ぎた（撮るのが返ってこないなど）: こちらで済んだことにする
                    run.Engine.Stop();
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

        private static string WatchStatus(string owner)
        {
            WatchRun run;
            WatchState state;
            bool others;
            lock (WatchGate)
            {
                run = MyWatch(owner);
                state = run != null ? run.State : null;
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
            var engine = run.Engine;
            var text = state.Describe("「" + run.Window.Label + "」", run.Seconds, run.IntervalMs, engine != null ? engine.StartedUtc : (DateTime?)null,
                                      engine != null ? WatchExtra(engine) : null, engine != null && !engine.Region.IsEmpty, engine != null && engine.Options.KeepAll);
            return WatchAnswer(state.Done ? "ok" : "run", text);
        }

        /// <summary>見張りの付け足し（範囲・早く済ませる決まり・間引かない）を、記録の文に足す行にする（無ければ空）。Claude に渡す文。</summary>
        private static string WatchExtra(LocalWatch engine)
        {
            var text = new StringBuilder();
            var region = engine.Region;
            if (!region.IsEmpty)
                text.Append("見張った範囲: 全体 ").Append(engine.FullWidth).Append("×").Append(engine.FullHeight).Append(" のうち、").Append(region)
                    .Append("（比べるのも、コマの絵も、この範囲だけ。コマの行と -Frame の答えの「左から・上から」は、この範囲の左上から数えた画素。ウィンドウ全体の絵の画素にするには、左からに ")
                    .Append(region.X).Append("・上からに ").Append(region.Y).Append(" を足す）\n");
            if (engine.Options.Until == "change") text.Append("早く済ませる決まり: 変わったら済む（変わったコマが出たら、そこで済む。変わらなければ、頼んだ長さまで）\n");
            else if (engine.Options.Until == "settle")
                text.Append("早く済ませる決まり: 落ち着いたら済む（").Append(WatchState.Seconds(engine.SettleMs)).Append("の間、撮った絵が変わらなければ、そこで済む。一度も変わらないまま済むこともある。変わり続ければ、頼んだ長さかコマの上限まで）\n");
            if (engine.Options.KeepAll) text.Append("間引かない: 変わっていないコマも全部残す（コマの上限は ").Append(WatchAllFrames).Append(" 枚）\n");
            return text.ToString();
        }

        private static string WatchFrameAnswer(string numberText, bool whole, string owner, bool mcp)
        {
            int number;
            if (!int.TryParse(numberText, out number)) return WatchAnswer("error", "コマの番号を -Frame に付ける。");
            WatchRun run;
            lock (WatchGate) run = MyWatch(owner);
            if (run == null) return WatchAnswer("error", "この会話の見張りの記録は無い（コマも無い。ほかの会話の見張りのコマは読めない）。-Start か -Shot で始める。");
            return WatchFrameAnswer(run, number, whole, mcp);
        }

        /// <param name="mcp">MCP の受け口（TsuzuriMcp）からの頼み。答えの終わりに、画像のパスを並べた欄を足す（受け口が画像を道具の答えに付ける。2026-12-10）。</param>
        private static string WatchFrameAnswer(WatchRun run, int number, bool whole, bool mcp)
        {
            // 許しを外したあとは、前に撮った絵も渡さない
            if (!ScreenAllowed) return WatchAnswer("error", WatchRevoked);
            lock (WatchGate)
            {
                var state = run.State;
                if (state == null) return WatchAnswer("error", "見張りを始めたところで、まだ様子が届いていない。少し置いて -Status で確かめる。");
                var frame = state.Find(number);
                if (frame == null) return WatchAnswer("error", "コマ " + number + " は無い（あるのは コマ 1〜" + state.Frames.Count + "）。");
                var part = !whole && frame.HasPart;
                // 変わった所が離れていくつかあるコマは、固まりごとの小さな絵に分けてある（1 回の頼みで全部を返す）
                var pieces = part && frame.Pieces.Count > 1 ? frame.PartFiles.Select(name => Path.Combine(run.Local, name)).ToList() : null;
                var path = pieces != null ? pieces[0] : Path.Combine(run.Local, part ? frame.PartFile : frame.WholeFile);
                if (!Directory.Exists(run.Local)) return WatchAnswer("error", "コマ " + number + " の絵は、もう無い（古い見張りの絵は、Tsuzuri の掃除で消える。記録の文は -Status で読める。絵が要るなら、見張り直す）。");
                if (!File.Exists(path) || (pieces != null && pieces.Any(each => !File.Exists(each)))) return WatchAnswer("error", "コマ " + number + " の絵が見つからない（撮った絵を書けなかった）。");
                var text = new StringBuilder();
                var region = run.Engine != null ? run.Engine.Region : new PixelRect();
                var all = region.IsEmpty ? "全体" : "見張った範囲";
                var same = frame.Number > 1 && (frame.Width == 0 || frame.Height == 0);   // 間引かない見張りで残した、変わっていないコマ
                text.Append("コマ ").Append(frame.Number).Append("（").Append(WatchState.Seconds(frame.Ms)).Append(run.Engine != null ? "・" + WatchState.Clock(run.Engine.StartedUtc, frame.Ms) + " に撮り終えた" : string.Empty).Append("。「").Append(run.Window.Label).Append("」）の");
                if (pieces != null)
                {
                    text.Append("変わった所だけを、").Append(pieces.Count).Append(" つに分けた画像（").Append(all).Append(" ").Append(frame.FullWidth).Append("×").Append(frame.FullHeight).Append(" のうち。ほかは 1 つ前のコマ ").Append(frame.Number - 1).Append(" と同じ）:");
                    for (var index = 0; index < pieces.Count; index++)
                    {
                        var piece = frame.Pieces[index];
                        text.Append("\n  ").Append(index + 1).Append(") 左から ").Append(piece.X).Append("・上から ").Append(piece.Y).Append(" の ").Append(piece.Width).Append("×").Append(piece.Height)
                            .Append("  画像のファイル（Read で読む）: ").Append(pieces[index]);
                    }
                    text.Append("\n要る画像だけ読めばよい。");
                }
                else if (part) text.Append("変わった所だけ: ").Append(all).Append(" ").Append(frame.FullWidth).Append("×").Append(frame.FullHeight).Append(" のうち、左から ").Append(frame.X).Append("・上から ").Append(frame.Y).Append(" の ").Append(frame.Width).Append("×").Append(frame.Height).Append("（ほかは 1 つ前のコマ ").Append(frame.Number - 1).Append(" と同じ）");
                else text.Append(all).Append("（").Append(frame.FullWidth).Append("×").Append(frame.FullHeight).Append("）")
                    .Append(same ? "。このコマは 1 つ前のコマ " + (frame.Number - 1) + " と同じ（変わっていない。-All で残したもの）" : !whole && frame.Number > 1 ? "。このコマは、変わった所だけの絵が無い" : string.Empty);
                if (pieces == null) text.Append("\n画像のファイル（Read で読む）: ").Append(path);
                if (!region.IsEmpty)
                    text.Append("\nこの見張りは範囲だけ（ウィンドウ全体 ").Append(run.Engine.FullWidth).Append("×").Append(run.Engine.FullHeight).Append(" のうち、").Append(region)
                        .Append("）。上の「左から・上から」は、その範囲の左上から。ウィンドウ全体の絵の画素にするには、左からに ").Append(region.X).Append("・上からに ").Append(region.Y).Append(" を足す。");
                var answer = WatchAnswer("ok", text.ToString());
                if (mcp) answer += "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join("\n", pieces ?? new List<string> { path })));
                return answer;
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
            run.Engine.Stop();
            var until = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < until && !run.Done) Thread.Sleep(80);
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
            // 今すぐ済んだことにする（Claude にも「止められた」と返る）
            EndWatchLocally(run, "stopped");
            run.Engine.Stop();
            RefreshWatchUi();
        }

        /// <summary>終えるとき: 動いている見張りを止める頼みを置く（置けるまで少しだけ待つ。届かなくても、受け口が頼んだ長さで止める）。</summary>
        internal static void StopWatchQuietly()
        {
            WatchRun run;
            lock (WatchGate) run = _watch;
            if (run == null || run.Done) return;
            EndWatchLocally(run, "stopped");
            run.Engine.Stop();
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
                    if (owner == null) return "今、録画（見張り）が動いている（どの会話が始めたものかは分からない。-Status で確かめる）。";
                    return OthersWatch(_watch, owner) ? "今、ほかの会話が始めた録画（見張り）が動いている（済むまで、この会話からは撮れない。-Shot も）。" : "今、この会話が始めた録画（見張り）が動いている。";
                }
            }
            return string.Empty;
        }
    }
}
