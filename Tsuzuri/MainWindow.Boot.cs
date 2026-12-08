using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 起動が落ち着くまで、操作を受け付けない（2026-12-08。利用者の考え: 起動の最中も操作を受け付けるので、そのタイミングの動きが不安定。
    // スプラッシュのように、安定するまで弾く）。
    // 起動してから、起動のあとの下ごしらえ（PrewarmApps）が済むまでの間、エディタの画面・アプリのウィンドウ・空のウィンドウへのキー・字の入力・マウスのボタンとホイールを捨てる
    // （ためておいて後で流すことはしない）。その間、画面の真ん中に小さな知らせを出し、マウスは待ちの形にする。
    // 尋ねている最中（ダイアログ・確かめの帯）の画面と、ダイアログの窓（設定・パスワードなど）への操作は止めない。ウィンドウの枠（動かす・×）も止めない。
    public partial class MainWindow
    {
        /// <summary>起動が落ち着くまでの間か（操作を捨てている）。</summary>
        internal static bool Booting { get; private set; }

        private static Window _bootNotice;
        private static DispatcherTimer _bootTimer;
        private static DateTime _bootStarted;

        /// <summary>下ごしらえが終わらないときに、操作を受け付け始めるまでの長さ（止まったままにしない）。</summary>
        private static readonly TimeSpan BootLimit = TimeSpan.FromSeconds(30);

        /// <summary>起動の初め（ウィンドウを作る前）に呼ぶ。EndBoot まで操作を捨てる。</summary>
        internal static void BeginBoot()
        {
            if (Booting) return;
            Booting = true;
            _bootStarted = DateTime.UtcNow;
            TerminalView.InputBlocked = true;   // 端末（WebView2）のキーは WPF の入力を通らないので、端末の側で捨てる
            InputManager.Current.PreProcessInput += BootInput;
            Mouse.OverrideCursor = Cursors.AppStarting;
            ShowBootNotice();
            // 尋ねている間は知らせを引っ込める（前に出したままだと、真ん中に出るダイアログに重なる）。終わらないときの見切りもここで
            _bootTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
            _bootTimer.Tick += delegate
            {
                if (!Booting) return;
                if (ExitingApp || Application.Current == null || DateTime.UtcNow - _bootStarted > BootLimit)
                {
                    EndBoot();
                    return;
                }
                if (_bootNotice == null) return;
                var asking = BootAsking();
                if (asking && _bootNotice.IsVisible) _bootNotice.Hide();
                else if (!asking && !_bootNotice.IsVisible) _bootNotice.Show();
            };
            _bootTimer.Start();
        }

        /// <summary>起動が落ち着いた（下ごしらえが済んだ・やめた）。操作を受け付け始める。何度呼んでもよい。</summary>
        internal static void EndBoot()
        {
            if (!Booting) return;
            Booting = false;
            TerminalView.InputBlocked = false;
            InputManager.Current.PreProcessInput -= BootInput;
            Mouse.OverrideCursor = null;
            if (_bootTimer != null) _bootTimer.Stop();
            _bootTimer = null;
            var notice = _bootNotice;
            _bootNotice = null;
            if (notice != null) notice.Close();
            PerfLog.Write("[起動] 操作を受け付け始めた " + (DateTime.UtcNow - _bootStarted).TotalMilliseconds.ToString("0") + "ms");
        }

        /// <summary>エディタの画面・アプリのウィンドウ・空のウィンドウのほかに、出ている窓があるか（ダイアログ）。または、どれかの画面が尋ねているか。</summary>
        private static bool BootAsking()
        {
            if (AnyWindowAsking()) return true;
            var app = Application.Current;
            if (app == null) return false;
            return app.Windows.OfType<Window>().Any(window => window.IsVisible && !(window is MainWindow) && !(window is AppWindow) && !ReferenceEquals(window, _bootNotice));
        }

        /// <summary>起動の間の操作を捨てる（キー・字の入力・マウスのボタンとホイール）。尋ねている画面とダイアログの窓は通す。</summary>
        private static void BootInput(object sender, PreProcessInputEventArgs e)
        {
            if (!Booting) return;
            var input = e.StagingItem.Input;
            if (!(input is KeyEventArgs) && !(input is TextCompositionEventArgs) && !(input is MouseButtonEventArgs) && !(input is MouseWheelEventArgs)) return;
            // どの窓への操作か（キーはキーボードのある窓、マウスは下にある窓。メニューなどの浮いた窓は Window でないので通る）
            var source = input.Device != null ? input.Device.ActiveSource : null;
            var target = source != null ? source.RootVisual as Window : null;
            if (target == null)
            {
                var origin = input.OriginalSource as DependencyObject;
                if (origin != null) target = origin as Window ?? Window.GetWindow(origin);
            }
            var editor = target as MainWindow;
            if (editor != null)
            {
                if (!editor.IsShowingDialog()) e.Cancel();   // 確かめの帯に答えるキー・押すのは通す
                return;
            }
            if (target is AppWindow) e.Cancel();
        }

        /// <summary>真ん中の小さな知らせ（前に出すが、キーボードは取らない。タスクバーにも出さない）。</summary>
        private static void ShowBootNotice()
        {
            try
            {
                var text = new TextBlock
                {
                    Text = "Tsuzuri を準備しています…",
                    FontSize = 14,
                    Foreground = DarkUi.Res("TextPrimary"),
                    Margin = new Thickness(28, 16, 28, 16),
                };
                var notice = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    SizeToContent = SizeToContent.WidthAndHeight,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Topmost = true,
                    Focusable = false,
                    IsHitTestVisible = false,
                    Background = DarkUi.Res("SidebarBackground"),
                    BorderBrush = DarkUi.Res("FrameBorder"),
                    BorderThickness = new Thickness(1),
                    Content = text,
                };
                // 最初に作った窓はアプリの MainWindow になる。知らせをそれにしない（エディタなしの起動で、あとから作るエディタを MainWindow にする所がある）
                if (Application.Current != null && ReferenceEquals(Application.Current.MainWindow, notice)) Application.Current.MainWindow = null;
                _bootNotice = notice;
                notice.Show();
            }
            catch (Exception ex)
            {
                _bootNotice = null;   // 知らせを出せなくても、起動は続ける
                NoteUi("起動の知らせを出せませんでした: " + ex.GetType().Name + " " + ex.Message);
            }
        }
    }
}
