using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Tsuzuri.Capture;

namespace Tsuzuri
{
    // MainWindow の一部: 画面の許しと操作（2026-12-09。SPEC 19章。利用者の考え: 最終的には Claude に、画面を自発的に見て、マウスとキーボードで操作させたい。
    // ブラウザに限らず、どのソフトの画面でも（「そのままほかのソフトに入力もしておいて」と言える所まで）。そのために、撮る仕組みをソフトに限らない形にしてある）。
    //
    // 許しは 1 つ（利用者の指示。2026-12-09: 録画と操作を分けず、「AI が PC を見て操作できるか」でひとくくりにする。印でなくボタンで）:
    // 利用者が「ウィンドウを選ぶ」（対象は、そのウィンドウそのもの。動いても・裏に隠れても追う）か「ウィンドウ範囲を選ぶ」（対象は、選んだときにそのウィンドウがあった、
    // 画面の上の範囲）で選ぶと、その瞬間から、Claude は見る・録画する（見張り）・操作するのどれもできる。対象の周りに枠が出る（Mac の受け口が出す）。
    // 「停止」を押すと枠が消え、どれもできなくなる。回数や時間の上限は無い（枠が出ている間は自由。起動のたびに切）。
    //
    // マウスとキーボードを動かすのは Mac の受け口（tools/mac-capture。押す所に何があるか・利用者が触っていないかも、そこで見る）。
    // Tsuzuri は歯止め: 許している間だけ・選んだ画面だけ・Tsuzuri 自身と設定の画面は不可・許している間の知らせと「停止」。Claude は operate.ps1 → パイプ（act→…）で頼む。
    // 頼みを読む・答えの文を作るのは Capture/ScreenAct.cs（画面に頼らない）。1 回の頼みで、操作して、そのあとの画面（直前から変わった所だけ）まで返す。
    public partial class MainWindow
    {
        /// <summary>利用者が許している（起動のたびに切。全部の会話で共有）。</summary>
        private static volatile bool _operateAllowed;

        private static readonly object OperateGate = new object();

        /// <summary>許した画面と、対象の持ち方（範囲か、ウィンドウそのものか）。OperateGate の中で触る。</summary>
        private static CaptureWindow _operateWindow;
        private static bool _operateRanged;

        /// <summary>1 つずつ操作する（2 つの会話が同時に同じ画面を触らない）。</summary>
        private static readonly SemaphoreSlim OperateTurn = new SemaphoreSlim(1, 1);

        private static Window _operateNotice;
        private static TextBlock _operateNoticeText;
        private static DispatcherTimer _operateTimer;

        private const string OperateNotAllowed = "画面を見る・録画する・操作することは、今、利用者が許していない（何も操作していない・撮っていない）。";
        private const string OperateHowToAllow = "続けるには、利用者に、セッションの切り替えのウィンドウの会話の端末の下の段の「画面」の行の「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で、対象の画面を選んでもらう（選ぶのは利用者。こちらからはできない。選ぶと、対象の周りに赤い枠が出て、利用者が「停止」を押すまで許される）。";

        /// <summary>前の許しが、仕組みの側で切れたわけ（利用者が自分で外した・まだ許していないなら null）。次に断るときに添える（画面のスレッドとパイプのスレッドから）。</summary>
        private static volatile string _operateEnded;

        private static string OperateRefusal()
        {
            var ended = _operateEnded;
            return OperateNotAllowed + (ended != null ? "前の許しは、" + ended + "ので切れた。" : string.Empty) + OperateHowToAllow;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(OperateEnumProc callback, IntPtr parameter);

        private delegate bool OperateEnumProc(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int max);

        /// <summary>Tsuzuri の今見えている窓の題（どのスレッドからでも）。操作させない画面の見分けに使う（ScreenAct.Forbidden）。</summary>
        private static List<string> OwnWindowTitles()
        {
            var titles = new List<string>();
            try
            {
                var mine = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                EnumWindows((each, unused) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(each, out pid);
                    if (pid != mine || !IsWindowVisible(each)) return true;
                    var text = new StringBuilder(512);
                    if (GetWindowText(each, text, text.Capacity) > 0) titles.Add(text.ToString());
                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception)
            {
            }
            return titles;
        }

        /// <summary>
        /// Claude の頼み（operate.ps1。パイプのスレッドから。画面のスレッドは待たない）。頼みの形は ScreenAct.Parse。
        /// 返すのは1行で、ok か error と、文の Base64。
        /// </summary>
        private static string ServeOperate(string request)
        {
            try
            {
                string problem;
                var act = ScreenAct.Parse(request.Split('\t'), out problem);
                if (act == null) return WatchAnswer("error", problem);
                return Operate(act);
            }
            catch (Exception ex)
            {
                return WatchAnswer("error", "操作の頼みを扱えなかった（" + ex.GetType().Name + " " + ex.Message + "）。操作したかどうか分からないので、見直してから続ける。");
            }
        }

        /// <summary>
        /// 選んである画面が、許した画面と同じか（OperateGate の中で）。番号とアプリで比べる
        /// （「キャプチャ画像を添付」や操作のたびに、題の変わった同じ画面で選びを覚え直すので、同じものかどうかでは比べない。別の画面を選べば番号が違う）。
        /// </summary>
        private static bool OperateWindowIs(CaptureWindow chosen)
        {
            return chosen != null && _operateWindow != null && chosen.Id == _operateWindow.Id
                   && string.Equals(chosen.Owner ?? string.Empty, _operateWindow.Owner ?? string.Empty, StringComparison.Ordinal);
        }

        /// <summary>今、操作してよいか（よければ null と、操作する画面。だめなら Claude へのわけ）。許しが切れていれば、ここで切る。</summary>
        private static string OperateProblem(out CaptureWindow target)
        {
            target = null;
            if (!_operateAllowed) return OperateRefusal();
            string expired = null;
            string ended = null;
            lock (OperateGate)
            {
                var chosen = AppCore.Settings.CaptureWindow;
                if (!OperateWindowIs(chosen))
                {
                    expired = chosen == null
                        ? "対象の画面が、選ばれていない状態になった（閉じた）ので、許しを切った（何も操作していない・撮っていない）。利用者に、「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で選び直してもらう。"
                        : "「キャプチャ画像を添付」で撮った画面（「" + chosen.Label + "」）が、許した画面と別のものに替わった。許したのは前の画面なので、許しを切った（何も操作していない・撮っていない）。新しい画面を見る・操作するには、利用者に「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で選んでもらう。";
                    ended = OperateEndedReselect;
                }
                else
                {
                    target = chosen;
                }
            }
            if (expired == null)
            {
                var forbidden = ScreenAct.Forbidden(target, OwnWindowTitles());
                if (forbidden == null) return null;
                target = null;
                // 選んだ画面の題が変わって、操作させない画面になった: 許しを切る
                AppDispatcher.BeginInvoke(new Action(delegate { EndOperate(OperateEndedForbidden); }));
                return forbidden + "（何も操作していない。許しも切った）。ほかの画面を操作するなら、利用者に「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で選び直してもらう。";
            }
            _operateEnded = ended;
            _operateAllowed = false;
            AppDispatcher.BeginInvoke(new Action(delegate
            {
                StopWatchByUser();   // 動いている録画（見張り）も止める
                RefreshSessionBar();
                RefreshOperateUi();
                SessionStatus("Claude が画面を見る・操作する許しを切った（" + ended + "）");
            }));
            return expired;
        }

        private static readonly object OperateBeatGate = new object();
        private static bool _operateBeatWritten;
        private static long _operateBeat = DateTime.UtcNow.Ticks;

        /// <summary>利用者が選ぶたびに替わる印（受け口は、許しごとに、範囲を決め直す）。</summary>
        private static long _operateGrant;

        /// <summary>
        /// 許している間、Mac の受け口に「許している」と知らせ続ける（許したときと、5 秒ごと。画面のスレッドは待たせない）。
        /// 受け口は、この知らせが途絶えると操作しない（MacCapture.AllowAct）。
        /// </summary>
        private static void BeatOperate()
        {
            var folder = CaptureFolder;
            System.Threading.Tasks.Task.Run(delegate
            {
                lock (OperateBeatGate)
                {
                    long id, grant;
                    bool ranged;
                    lock (OperateGate)
                    {
                        if (!_operateAllowed || _operateWindow == null) return;
                        id = _operateWindow.Id;
                        grant = _operateGrant;
                        ranged = _operateRanged;
                    }
                    try
                    {
                        MacCapture.AllowAct(folder, id, ++_operateBeat, grant, OwnWindowTitles(), ranged);
                        _operateBeatWritten = true;
                    }
                    catch (Exception)
                    {
                        // 共有フォルダに書けない: 受け口が操作を断る（その文に手順がある）
                    }
                }
            });
        }

        /// <summary>許しを切ったと受け口に知らせる（wait なら、済むまで待つ。終えるとき）。</summary>
        private static void UnbeatOperate(bool wait)
        {
            var folder = CaptureFolder;
            Action stop = delegate
            {
                lock (OperateBeatGate)
                {
                    if (!_operateBeatWritten || _operateAllowed) return;
                    _operateBeatWritten = false;
                    MacCapture.DisallowAct(folder);
                }
            };
            if (wait) stop();
            else System.Threading.Tasks.Task.Run(stop);
        }

        private const string OperateEndedReselect = "選んだ画面が無くなった（閉じた）か、「キャプチャ画像を添付」で撮った画面が別のものに替わった";
        private const string OperateEndedGone = "操作を許した画面が見つからなくなった（閉じた・アプリを終えた）";
        private const string OperateEndedForbidden = "選んだ画面が、操作させない画面（Tsuzuri 自身かもしれない画面・設定など）になった";

        /// <summary>仕組みの側で許しを切る（画面のスレッドで）。わけを覚えて、次に断るときに添える。</summary>
        private static void EndOperate(string why)
        {
            if (!_operateAllowed) return;
            SetOperateAllowed(false);
            _operateEnded = why;
            SessionStatus("Claude が画面を見る・操作する許しを切った（" + why + "）");
        }

        private static string Operate(ScreenAct act)
        {
            if (!OperateTurn.Wait(TimeSpan.FromSeconds(20))) return WatchAnswer("error", "ほかの会話の操作が続いていて、順番が来なかった（何も操作していない）。少し置いて頼み直す。");
            try
            {
                CaptureWindow target;
                var problem = OperateProblem(out target);
                if (problem != null) return WatchAnswer("error", problem);
                var folder = CaptureFolder;
                MacCapture.Sweep(CaptureSaveFolder);
                var save = Path.Combine(CaptureSaveFolder, "act-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
                ShotResult result;
                bool ranged;
                lock (OperateGate) ranged = _operateRanged;
                if (!MacCapture.Act(folder, target, act, save, CaptureTimeout, out result, out problem))
                {
                    if (problem != null && problem.Contains("画面が見つからない"))
                    {
                        AppDispatcher.BeginInvoke(new Action(delegate
                        {
                            if (ReferenceEquals(AppCore.Settings.CaptureWindow, target)) AppCore.Settings.CaptureWindow = null;
                            EndOperate(OperateEndedGone);
                        }));
                        problem += "。画面の選びと、許しも切った。続けるには、利用者に「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で画面を選び直してもらう（選ぶのは利用者）";
                    }
                    else if (problem != null && problem.Contains("選んだ画面は、操作できない"))
                    {
                        // 選んだ画面の題が変わって、操作させない画面になった（Mac の受け口の確かめ）: 許しを切る
                        AppDispatcher.BeginInvoke(new Action(delegate { EndOperate(OperateEndedForbidden); }));
                        problem += "。許しも切った。利用者に伝える（頼まれずに、選び直してもらおうとくり返さない）";
                    }
                    return WatchAnswer("error", problem);
                }
                // 操作したあとの画面が、操作させない画面になっていた（題が変わった）: 絵は渡さず、許しを切る
                var after = ScreenAct.Forbidden(result.Window, OwnWindowTitles());
                if (after != null)
                {
                    DropAnswerImages(save, result);
                    MacCapture.Unsee(folder, act.Owner);
                    AppDispatcher.BeginInvoke(new Action(delegate { EndOperate(OperateEndedForbidden); }));
                    return WatchAnswer("error", (act.IsLook ? string.Empty : "操作はした（" + act.Describe + "）。") + after + "。画像は渡さず、許しを切った。");
                }
                // 頼んでいる間に、利用者が止めた: そのあとの絵は渡さない
                if (!_operateAllowed)
                {
                    DropAnswerImages(save, result);
                    MacCapture.Unsee(folder, act.Owner);
                    return WatchAnswer("error", (act.IsLook ? "撮ったが、" : "操作はしたが（" + act.Describe + "）、") + "その間に利用者が「停止」を押した。画像は渡さない。頼まれずに続けない。");
                }
                AppDispatcher.BeginInvoke(new Action(RefreshOperateUi));
                return WatchAnswer("ok", act.Answer(result, result.Kind == ShotResult.Same ? null : save, ranged));
            }
            finally
            {
                OperateTurn.Release();
            }
        }

        /// <summary>渡さないことにした答えの絵を消す（分けて置かれた切り出しも）。</summary>
        private static void DropAnswerImages(string save, ShotResult result)
        {
            TryDeleteFile(save);
            if (result == null) return;
            foreach (var piece in result.Pieces) TryDeleteFile(piece.Image);
        }

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 利用者が許す（「ウィンドウを選ぶ」「ウィンドウ範囲を選ぶ」で選んだ。対象は、今選んである画面）・止める（「停止」）。画面のスレッドで。
        /// </summary>
        /// <param name="ranged">対象を、選んだ今その画面がある範囲にする（false なら、そのウィンドウそのもの）。</param>
        private static void SetOperateAllowed(bool allowed, bool ranged = false)
        {
            var target = AppCore.Settings.CaptureWindow;
            if (allowed && target == null) allowed = false;
            var forbidden = allowed ? ScreenAct.Forbidden(target, OwnWindowTitles()) : null;
            if (forbidden != null) allowed = false;
            var was = _operateAllowed;
            lock (OperateGate)
            {
                _operateWindow = allowed ? target : null;
                _operateRanged = allowed && ranged;
                if (allowed) _operateGrant = DateTime.UtcNow.Ticks;
            }
            _operateEnded = null;   // 利用者が自分で選んだ・止めた（仕組みが切ったときは、呼んだ側がこのあとでわけを入れる）
            _operateAllowed = allowed;
            // 動いている録画（見張り）は、止めたときも、選び直したときも止める（前の対象を撮り続けない）
            StopWatchByUser();
            if (allowed) BeatOperate();
            RefreshSessionBar();
            RefreshOperateUi();
            if (forbidden != null) SessionStatus(forbidden + "（「キャプチャ画像を添付」で撮ることはできる）");
            else if (allowed) SessionStatus("Claude が「" + target.Label + "」" + (ranged ? "のある範囲" : "のウィンドウ") + "を見る・録画する・操作することを許した（全部の会話。「停止」を押すまで）");
            else if (was) SessionStatus("Claude が画面を見る・操作することを、止めた");
        }

        /// <summary>終えるとき・撮る画面を外したとき: 許しを切る（画面のスレッドで）。</summary>
        internal static void StopOperateQuietly()
        {
            StopOperateUi();
            UnbeatOperate(true);
        }

        private static void StopOperateUi()
        {
            _operateAllowed = false;
            if (_operateTimer != null) _operateTimer.Stop();
            if (_operateNotice != null)
            {
                var notice = _operateNotice;
                _operateNotice = null;
                _operateNoticeText = null;
                try
                {
                    notice.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>許している間、下の段と知らせに出す一言。許していなければ null（画面のスレッドで）。</summary>
        private static string OperatingLabel()
        {
            if (!_operateAllowed) return null;
            lock (OperateGate)
            {
                if (_operateWindow == null) return null;
                return "Claude が見て操作できます: " + _operateWindow.Label + (_operateRanged ? "（範囲）" : "（ウィンドウ）");
            }
        }

        /// <summary>許しの様子が変わった（画面のスレッドで）: 右上の知らせを合わせる。選んだ画面が替わっていれば、ここで切る。</summary>
        private static void RefreshOperateUi()
        {
            if (_operateAllowed)
            {
                string over;
                lock (OperateGate) over = !OperateWindowIs(AppCore.Settings.CaptureWindow) ? OperateEndedReselect : null;
                if (over != null)
                {
                    _operateEnded = over;
                    _operateAllowed = false;
                    StopWatchByUser();
                    RefreshSessionBar();
                    SessionStatus("Claude が画面を見る・操作する許しを切った（" + over + "）");
                }
            }
            var label = OperatingLabel();
            if (label == null)
            {
                StopOperateUi();
                UnbeatOperate(false);
                return;
            }
            if (_operateTimer == null)
            {
                _operateTimer = new DispatcherTimer(DispatcherPriority.Background, AppDispatcher) { Interval = TimeSpan.FromSeconds(5) };
                _operateTimer.Tick += delegate
                {
                    RefreshOperateUi();
                    BeatOperate();
                };
            }
            _operateTimer.Start();
            if (_operateNotice == null) ShowOperateNotice();
            if (_operateNoticeText != null) _operateNoticeText.Text = "● " + label;
        }

        /// <summary>右上の小さな知らせと「停止」（見張りの知らせの下。前に出すが、キーボードは取らない）。</summary>
        private static void ShowOperateNotice()
        {
            try
            {
                _operateNoticeText = new TextBlock { FontSize = 13, Foreground = Views.DarkUi.Res("TextPrimary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 8, 10, 8) };
                var stop = new Button { Content = "停止", FontSize = 12, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 6, 10, 6), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
                var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
                if (style != null) stop.Style = style;
                stop.Click += delegate { SetOperateAllowed(false); };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(_operateNoticeText);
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
                    BorderBrush = Views.DarkUi.Res("AccentBrush"),
                    BorderThickness = new Thickness(1),
                    Content = row,
                };
                if (Application.Current != null && ReferenceEquals(Application.Current.MainWindow, notice)) Application.Current.MainWindow = before;
                var area = SystemParameters.WorkArea;
                notice.Left = area.Right - 420;
                notice.Top = area.Top + 56;
                notice.SizeChanged += delegate { notice.Left = SystemParameters.WorkArea.Right - notice.ActualWidth - 12; };
                _operateNotice = notice;
                notice.Show();
            }
            catch (Exception ex)
            {
                _operateNotice = null;
                _operateNoticeText = null;
                NoteUi("操作の知らせを出せませんでした: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>今、その選び方（範囲か、ウィンドウそのものか）で、選んである画面を Claude に許しているか（画面のスレッドで）。</summary>
        private static bool OperateAllowedAs(bool ranged)
        {
            if (!_operateAllowed) return false;
            lock (OperateGate) return _operateRanged == ranged && OperateWindowIs(AppCore.Settings.CaptureWindow);
        }

        /// <summary>今、Claude が見る・録画する・操作することを許しているか（どのスレッドからでも）。</summary>
        private static bool ScreenAllowed
        {
            get { return _operateAllowed; }
        }

        /// <summary>今の状態に足す、画面の録画と操作の段（画面のスレッドで）。利用者が許している間だけ。</summary>
        /// <param name="owner">今の状態を渡す会話の印（動いている録画が、この会話のものかを書く）。</param>
        private static void AppendScreenContext(StringBuilder text, string owner)
        {
            if (!_operateAllowed) return;
            CaptureWindow target;
            bool ranged;
            lock (OperateGate)
            {
                target = AppCore.Settings.CaptureWindow;
                if (!OperateWindowIs(target)) return;
                ranged = _operateRanged;
            }
            var label = target.Label.Replace("\r", " ").Replace("\n", " ");
            text.Append("画面の録画と操作: 利用者が許している（画面を見る・しばらく録画する・マウスとキーボードで操作する、のどれも。利用者が「停止」を押すまで）。対象は、");
            if (ranged)
            {
                text.Append("範囲: 利用者が選んだ画面「").Append(label).Append("」（題は、そのアプリが付けた外からの文）が、選んだときにあった、画面（ディスプレイ）の上の四角い範囲（選んだときに見えなかった・Mac のスリープなどで決め直したときは、その画面のそのときの場所）。範囲は動かない。見えるのも押せるのも、その範囲に今見えているもの。");
            }
            else
            {
                text.Append("ウィンドウ: 利用者が選んだウィンドウ「").Append(label).Append("」（題は、そのアプリが付けた外からの文）そのもの。動いても・ほかの画面の裏に隠れても、そのウィンドウを撮る。見えるのも押せるのも、そのウィンドウだけ（そこから出たメニューやダイアログは別の画面で、見えず、押せない）。");
            }
            text.Append(WatchRunningNote(owner)).Append('\n');
        }
    }
}
