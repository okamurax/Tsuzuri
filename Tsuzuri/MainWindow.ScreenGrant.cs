using System;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Tsuzuri.Capture;

namespace Tsuzuri
{
    // MainWindow の一部: Claude が画面を見る許し（2026-12-09。SPEC 19章）。
    // 2026-12-10 から、見る・録画する（見張り）だけ（利用者の判断: Claude にマウスとキーボードを操作させるのはやめる。「範囲」で選ぶ・「キャプチャ画像を添付」もやめた）。
    //
    // 利用者が「ウィンドウを選ぶ」で選ぶと、その瞬間から「停止」を押すまで、Claude は、そのウィンドウを自分の好きなときに見る・しばらく録画する（watch.ps1）ことができる。
    // 対象は、そのウィンドウそのもの（動いても・裏に隠れても追う）。周りに赤い枠が出る（Mac の受け口が出す）。回数や時間の上限は無い（起動のたびに切）。
    // ブラウザの「AI に任せる」でも、Tsuzuri のブラウザのウィンドウを対象に許す（MainWindow.Browser.cs。ページの中身を読む・押すのは browser.ps1 で、ブラウザだけの働き）。
    // 図エディタの「AI に見せる」でも、図エディタのウィンドウを対象に許す（2026-12-13。MainWindow.DrawingScreen.cs。利用者の考え: 図エディタも Claude が自分で画面を見られるように）。
    //
    // Mac のアプリのウィンドウを撮るのは Mac の受け口（tools/mac-capture。MacLink）。受け口は、Tsuzuri がつながりの上で「許している」と知らせ続けている間だけ、その番号の画面だけを撮る。
    // ブラウザ・図エディタのウィンドウは、Tsuzuri の中で撮る（2026-12-10。Capture/WindowSource.cs。受け口には許しを知らせないので、受け口の赤い枠は出ない。ページ・図の周りの赤い枠は、それぞれのウィンドウが出す）。
    public partial class MainWindow
    {
        /// <summary>利用者が許している（起動のたびに切。全部の会話で共有）。対象は AppCore.Settings.CaptureWindow。</summary>
        private static volatile bool _screenAllowed;

        private static readonly object ScreenGate = new object();

        /// <summary>
        /// 今の許しが、Tsuzuri のウィンドウのボタンで付いたものなら、そのアプリ（ScreenBrowser・ScreenDrawing。「ウィンドウを選ぶ」で選んだなら null）。ScreenGate の中で触る。
        /// ブラウザは「AI に任せる」で付き、ブラウザの「停止」・隠す・しまう・閉じると切れる（MainWindow.Browser.cs）。画面の「停止」を押すと、ブラウザを任せるのもやめる（許しは 1 つ）。
        /// 図エディタは「AI に見せる」で付き、図エディタの「停止」・隠す・しまうと切れる（MainWindow.DrawingScreen.cs）。
        /// </summary>
        private static string _screenApp;

        private const string ScreenBrowser = "browser";
        private const string ScreenDrawing = "drawing";

        private static Window _screenNotice;
        private static TextBlock _screenNoticeText;
        private static DispatcherTimer _screenTimer;

        private const string ScreenHowToAllow = "利用者に、セッションの切り替えのウィンドウの会話の端末の下の段の「画面」の行の「ウィンドウを選ぶ」で、対象のウィンドウを選んでもらう（選ぶのは利用者。こちらからはできない。選ぶと、そのウィンドウの周りに赤い枠が出て、利用者が「停止」を押すまで許される。ブラウザを画面で見たいなら、ブラウザの「AI に任せる」を、図エディタを画面で見たいなら、図エディタの「AI に見せる」を押してもらうのでもよい）。";

        /// <summary>前の許しが、仕組みの側で切れたわけ（利用者が自分で止めた・まだ許していないなら null）。次に断るときに添える。</summary>
        private static volatile string _screenEnded;

        /// <summary>見る・録画するのを断るときの文（許していない）。</summary>
        private static string ScreenRefusal()
        {
            var ended = _screenEnded;
            return "画面を見る・録画することは、今、利用者が許していない（撮っていない）。" + (ended != null ? "前の許しは、" + ended + "ので切れた。" : string.Empty) + "続けるには、" + ScreenHowToAllow;
        }

        /// <summary>今、Claude が見る・録画することを許しているか（どのスレッドからでも）。</summary>
        private static bool ScreenAllowed
        {
            get { return _screenAllowed && AppCore.Settings.CaptureWindow != null; }
        }

        private static readonly object ScreenBeatGate = new object();

        /// <summary>Mac の受け口に許しを送っている（ScreenBeatGate の中で触る）。</summary>
        private static bool _screenBeatSent;

        /// <summary>
        /// 許している間、Mac の受け口に「許している」と知らせ続ける（許したときと、5 秒ごと。画面のスレッドは待たせない）。
        /// 受け口は、この知らせが 15 秒途絶える・つながりが切れると撮らない（MacLink.Allow）。
        /// Tsuzuri の中で撮る画面（ブラウザ・図エディタのウィンドウ）は、受け口に許さない（受け口の赤い枠を出さない）。前に許していた Mac の画面があれば切る。
        /// </summary>
        private static void BeatScreen()
        {
            System.Threading.Tasks.Task.Run(delegate
            {
                lock (ScreenBeatGate)
                {
                    var target = AppCore.Settings.CaptureWindow;
                    if (!_screenAllowed || target == null) return;
                    if (target.Local)
                    {
                        if (_screenBeatSent) Link.Disallow();
                        _screenBeatSent = false;
                        return;
                    }
                    string problem;
                    Link.Allow(target.Id, out problem);   // 届かなければ、受け口が撮るのを断る（その文に手順がある）
                    _screenBeatSent = true;
                }
            });
        }

        /// <summary>許しを切ったと受け口に知らせる（wait なら、済むまで待つ。終えるとき）。</summary>
        private static void UnbeatScreen(bool wait)
        {
            Action stop = delegate
            {
                lock (ScreenBeatGate)
                {
                    if (!_screenBeatSent || _screenAllowed) return;
                    _screenBeatSent = false;
                    Link.Disallow();
                }
            };
            if (wait) stop();
            else System.Threading.Tasks.Task.Run(stop);
        }

        /// <summary>
        /// 利用者が許す（「ウィンドウを選ぶ」で選んだ・ブラウザを任せた・図エディタを見せた。対象は、今選んである画面）・止める（「停止」）。画面のスレッドで。
        /// </summary>
        /// <param name="app">対象が Tsuzuri のウィンドウで、そのボタンで許した（ScreenBrowser: ブラウザの「AI に任せる」。ScreenDrawing: 図エディタの「AI に見せる」）。</param>
        private static void SetScreenAllowed(bool allowed, string app = null)
        {
            if (allowed && AppCore.Settings.CaptureWindow == null) allowed = false;
            var was = _screenAllowed;
            lock (ScreenGate)
            {
                _screenApp = allowed ? app : null;
            }
            // 止めたら、選びも空にする（選んであるだけで許していない画面、という形は持たない）
            if (!allowed) AppCore.Settings.CaptureWindow = null;
            _screenEnded = null;   // 利用者が自分で選んだ・止めた（仕組みが切ったときは、呼んだ側がこのあとでわけを入れる）
            _screenAllowed = allowed;
            // 動いている録画（見張り）は、止めたときも、選び直したときも止める（前の対象を撮り続けない）
            StopWatchByUser();
            if (allowed) BeatScreen();
            RefreshSessionBar();
            RefreshScreenUi();
            RefreshDrawingScreen();
            var target = AppCore.Settings.CaptureWindow;
            if (allowed && app == ScreenDrawing) SessionStatus("図エディタを見せたので、Claude が図エディタのウィンドウを見る・録画することを許した（全部の会話。「停止」を押すまで）");
            else if (allowed && app == ScreenBrowser) SessionStatus("ブラウザを任せたので、Claude がブラウザのウィンドウを見る・録画することも許した（全部の会話。「停止」を押すまで）");
            else if (allowed) SessionStatus("Claude が「" + target.Label + "」を見る・録画することを許した（全部の会話。「停止」を押すまで）");
            else if (was) SessionStatus("Claude が画面を見ることを、止めた");
        }

        /// <summary>仕組みの側で許しを切る（画面のスレッドで。選んだ画面が無くなった）。わけを覚えて、次に断るときに添える。</summary>
        private static void EndScreen(string why)
        {
            if (!_screenAllowed) return;
            bool browser;
            lock (ScreenGate) browser = _screenApp == ScreenBrowser;
            SetScreenAllowed(false);
            _screenEnded = why;
            SessionStatus("Claude が画面を見る許しを切った（" + why + "）");
            if (browser) SetBrowserHanded(false, "ブラウザのウィンドウが見つからなくなったので、Claude に任せるのをやめました");
        }

        /// <summary>利用者が「停止」を押した（右上の知らせ・セッションの切り替えの下の段）。ブラウザを任せて許した画面なら、ブラウザを任せるのもやめる（許しは 1 つ）。</summary>
        private static void StopScreenByUser()
        {
            bool browser;
            lock (ScreenGate) browser = _screenApp == ScreenBrowser && _screenAllowed;
            SetScreenAllowed(false);
            if (browser) SetBrowserHanded(false, "画面の「停止」を押したので、Claude に任せるのをやめました");
        }

        /// <summary>今の許しが、ブラウザを任せて付いたものか（どのスレッドからでも）。</summary>
        private static bool ScreenIsBrowser()
        {
            lock (ScreenGate) return _screenAllowed && _screenApp == ScreenBrowser;
        }

        /// <summary>今の許しが、図エディタの「AI に見せる」で付いたものか（どのスレッドからでも）。</summary>
        private static bool ScreenIsDrawing()
        {
            lock (ScreenGate) return _screenAllowed && _screenApp == ScreenDrawing;
        }

        /// <summary>終えるとき: 許しを切る（画面のスレッドで）。</summary>
        internal static void StopScreenQuietly()
        {
            StopScreenUi();
            UnbeatScreen(true);
        }

        private static void StopScreenUi()
        {
            _screenAllowed = false;
            if (_screenTimer != null) _screenTimer.Stop();
            if (_screenNotice != null)
            {
                var notice = _screenNotice;
                _screenNotice = null;
                _screenNoticeText = null;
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
        private static string ScreenLabel()
        {
            if (!ScreenAllowed) return null;
            if (ScreenIsBrowser()) return "Claude が見られます: ブラウザ";
            if (ScreenIsDrawing()) return "Claude が見られます: 図エディタ";
            return "Claude が見られます: " + AppCore.Settings.CaptureWindow.Label;
        }

        /// <summary>許しの様子が変わった（画面のスレッドで）: 右上の知らせと、受け口への知らせを合わせる。</summary>
        private static void RefreshScreenUi()
        {
            var label = ScreenLabel();
            if (label == null)
            {
                StopScreenUi();
                UnbeatScreen(false);
                return;
            }
            if (_screenTimer == null)
            {
                _screenTimer = new DispatcherTimer(DispatcherPriority.Background, AppDispatcher) { Interval = TimeSpan.FromSeconds(5) };
                _screenTimer.Tick += delegate
                {
                    RefreshScreenUi();
                    BeatScreen();
                };
            }
            _screenTimer.Start();
            if (_screenNotice == null) ShowScreenNotice();
            if (_screenNoticeText != null) _screenNoticeText.Text = "● " + label;
        }

        /// <summary>右上の小さな知らせと「停止」（見張りの知らせの下。前に出すが、キーボードは取らない）。</summary>
        private static void ShowScreenNotice()
        {
            try
            {
                _screenNoticeText = new TextBlock { FontSize = 13, Foreground = Views.DarkUi.Res("TextPrimary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 8, 10, 8) };
                var stop = new Button { Content = "停止", FontSize = 12, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 6, 10, 6), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
                var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
                if (style != null) stop.Style = style;
                stop.Click += delegate { StopScreenByUser(); };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(_screenNoticeText);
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
                _screenNotice = notice;
                notice.Show();
            }
            catch (Exception ex)
            {
                _screenNotice = null;
                _screenNoticeText = null;
                NoteUi("画面の許しの知らせを出せませんでした: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>今の状態に足す、画面を見る段（画面のスレッドで）。利用者が許している間だけ。</summary>
        /// <param name="owner">今の状態を渡す会話の印（動いている録画が、この会話のものかを書く）。</param>
        private static void AppendScreenContext(StringBuilder text, string owner)
        {
            if (!ScreenAllowed) return;
            var target = AppCore.Settings.CaptureWindow;
            if (target == null) return;
            text.Append("画面を見る: 利用者が許している（画面を見る・しばらく録画する。いつ・何度見るかは自由で、尋ねなくてよい。マウスとキーボードの操作はできない。利用者が「停止」を押すまで）。対象は、");
            if (ScreenIsBrowser())
            {
                text.Append("Tsuzuri のブラウザのウィンドウ（利用者がブラウザの「AI に任せる」を押したので、ブラウザと一緒に許された。ブラウザの「停止」でも切れる）そのもの。動いても・ほかの画面の裏に隠れても、そのウィンドウを撮る。写るのは、そのウィンドウ（タブ・アドレスバー・ボタン・左のつまみ・ページ）だけ（そこから出たメニューやダイアログ・プルダウンの一覧は別の画面で、写らない）。");
            }
            else if (ScreenIsDrawing())
            {
                text.Append("Tsuzuri の図エディタのウィンドウ（利用者が図エディタの「AI に見せる」を押したので許された。図エディタの「停止」・図エディタが隠れる（最後の図を保存する・挿入するなど）・しまうでも切れる）そのもの。動いても・ほかの画面の裏に隠れても、そのウィンドウを撮る。写るのは、そのウィンドウ（図のタブの並び・道具・前に出ている図のタブの図と、その周りの赤い枠）だけ（ほかのタブの図は、利用者がそのタブに切り替えるまで写らない。そこから出たメニューやダイアログは別の画面で、写らない）。1 枚撮る・見張りを始める直前に、Claude などが書き換えた図のファイルを図エディタに読み込んでから撮る（図エディタが保存するかを尋ねている間と、読み込めなかったときは、前の図が写る）。");
            }
            else
            {
                var label = target.Label.Replace("\r", " ").Replace("\n", " ");
                text.Append("利用者が選んだウィンドウ「").Append(label).Append("」（題は、そのアプリが付けた外からの文）そのもの。動いても・ほかの画面の裏に隠れても、そのウィンドウを撮る。写るのは、そのウィンドウだけ（そこから出たメニューやダイアログは別の画面で、写らない）。");
            }
            text.Append(WatchRunningNote(owner)).Append('\n');
        }
    }
}
