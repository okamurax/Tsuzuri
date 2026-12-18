using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: Claude が図エディタのウィンドウを画面で見る許し（2026-12-13。利用者の考え: ブラウザと同じく、図エディタも Claude が自分で画面を見られるように）。
    //
    // 図エディタのタブの並びの右端の「AI に見せる」を押すと、図エディタのウィンドウを「画面を見る」（watch.ps1・MCP の watch_*）の対象にする。
    // 許しは、会話を限らない許し（どの会話からも。ブラウザとどちらか 1 つ。Capture/WatchHost.Grant.cs の _screenApp が ScreenDrawing）。ブラウザを見せていれば、図エディタに替わる（会話ごとの「ウィンドウを選ぶ」のウィンドウはそのまま）。
    // 図エディタの「停止」・画面の「停止」（右上の知らせ・セッションの切り替えの下の段）・図エディタを隠す・しまうと切れる。見せている間は、図の周りに赤い枠を出す。
    // 撮るのは Tsuzuri の中（Capture/WindowSource.cs。ブラウザと同じ）。見るだけで、図を描く・直すのは今までどおり .json を書き換える（rules-drawing）。
    // 撮る直前に、Claude などが書き換えた .json を図エディタに読み込む（書いた直後に撮っても、新しい図が写るように）。
    internal static partial class DrawingHost
    {
        private static Button _drawingShow, _drawingStop;

        /// <summary>図の周りの枠（見せている間は赤）。</summary>
        private static Border _drawingFrame;

        private static readonly Brush ScreenFrameBrush = MakeScreenFrameBrush();

        private static Brush MakeScreenFrameBrush()
        {
            var brush = new SolidColorBrush(Color.FromRgb(0xE5, 0x3E, 0x3E));   // ブラウザのページの枠と同じ色
            brush.Freeze();
            return brush;
        }

        /// <summary>タブの並びの右端に置く「AI に見せる」「停止」。</summary>
        private static FrameworkElement BuildDrawingScreenButtons()
        {
            Func<string, string, Button> make = (text, tip) =>
            {
                var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 2), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
                var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
                if (style != null) button.Style = style;
                return button;
            };
            _drawingShow = make("AI に見せる", "図エディタのウィンドウを、Claude が画面で見られるようにする（「停止」を押すまで、Claude が自分の好きなときに見る・しばらく録画できる。どの会話からも。見せている間は道具と図の周りが赤い枠になる）。\n"
                                             + "見るだけで、マウスとキーボードの操作はさせない。ブラウザを任せて見せていた画面があれば、図エディタに替わる（会話ごとの「ウィンドウを選ぶ」のウィンドウはそのまま。その会話は、選んだウィンドウのほうを見る）。\n"
                                             + "図エディタが隠れる（× で閉じる・最後の図を保存する・「カーソル位置に挿入」を押す・閉じる・図エディタのウィンドウでほかのつまみを押す）・しまうと切れる");
            _drawingStop = make("停止", "Claude が図エディタのウィンドウを見るのをやめる（赤い枠が消える。動いている録画も止まる）");
            _drawingShow.Click += delegate { AllowDrawingScreen(); };
            _drawingStop.Click += delegate { if (WatchHost.ScreenIsDrawing()) WatchHost.SetScreenAllowed(false); };
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(_drawingShow);
            row.Children.Add(_drawingStop);
            return row;
        }

        /// <summary>隠した・しまったら、見せるのをやめる（利用者に見えていない図エディタを撮らない。ブラウザと同じ）。</summary>
        private static void WatchDrawingScreen()
        {
            _drawingWindow.ShownChanged += delegate
            {
                if (!_drawingWindow.IsShown && WatchHost.ScreenIsDrawing())
                {
                    WatchHost.SetScreenAllowed(false);
                    _drawingWindow.Status("図エディタを隠したので、Claude に見せるのをやめました");
                }
            };
            _drawingWindow.StateChanged += delegate
            {
                if (_drawingWindow.WindowState == WindowState.Minimized && WatchHost.ScreenIsDrawing())
                {
                    WatchHost.SetScreenAllowed(false);
                    _drawingWindow.Status("図エディタをしまったので、Claude に見せるのをやめました");
                }
            };
        }

        /// <summary>「AI に見せる」: 図エディタのウィンドウを、Claude が見る・録画する対象にする（画面のスレッドで）。</summary>
        private static void AllowDrawingScreen()
        {
            if (_drawingWindow == null || WatchHost.ScreenIsDrawing()) return;
            var handle = new System.Windows.Interop.WindowInteropHelper(_drawingWindow).Handle;
            if (handle == IntPtr.Zero || !_drawingWindow.IsShown || _drawingWindow.WindowState == WindowState.Minimized)
            {
                _drawingWindow.Status("図エディタのウィンドウを撮る用意ができていないので、見せられませんでした（出してから、もう一度押してください）");
                return;
            }
            var browser = WatchHost.ScreenIsBrowser();
            WatchHost.SetScreenAllowed(true, WatchHost.ScreenDrawing, new Capture.CaptureWindow { Handle = handle.ToInt64(), Owner = "Tsuzuri", Title = "図エディタ" });
            _drawingWindow.Status("Claude に図エディタのウィンドウを見せています（見るだけ。やめるときは「停止」）"
                                  + (browser ? "。ブラウザの画面を見せていたのは、図エディタに替えました（ブラウザを任せるのはそのまま）" : string.Empty));
        }

        /// <summary>見せているかを見た目に出す（赤い枠と、押せるボタン）。許しが変わるたびに（SetScreenAllowed から）。</summary>
        internal static void RefreshDrawingScreen()
        {
            if (_drawingFrame == null) return;
            var showing = WatchHost.ScreenIsDrawing();
            _drawingFrame.BorderBrush = showing ? ScreenFrameBrush : Brushes.Transparent;
            _drawingShow.IsEnabled = !showing;
            _drawingStop.IsEnabled = showing;
        }

        /// <summary>
        /// 図エディタを撮る直前に（見張りのスレッドから）: Claude などが書き換えた図のファイルを図エディタに読み込み、描き終わるのを待つ。
        /// 書いた直後に撮ると、まだ前の図が写っていることがある（読み込むのは、エディタの画面が読み直すときと、図エディタが前に出たときだけなので）。
        /// </summary>
        internal static void LoadDrawingBeforeShot()
        {
            try
            {
                var loaded = false;
                var reached = Application.Current.Dispatcher.Invoke(new Func<bool>(delegate
                {
                    if (WatchHost.ScreenIsDrawing() && _drawings.Count > 0) loaded = ReloadDrawingIfChanged();
                    return true;
                }), TimeSpan.FromSeconds(5)) is bool;
                if (!reached) return;
                // 描き直し（Render）が済むまで待つ（ほかのきっかけで読み込んだばかりで、まだ描いていないこともあるので、いつも）。自分で読み込んだら、画面に出るまで少しおく
                Application.Current.Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ContextIdle, TimeSpan.FromSeconds(5));
                System.Threading.Thread.Sleep(loaded ? 150 : 50);
            }
            catch (Exception)
            {
                // 読み込めなくても、今の図エディタを撮る
            }
        }
    }
}
