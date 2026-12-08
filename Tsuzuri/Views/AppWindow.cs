using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 本文の左下のつまみで出すアプリ（ランチャーなど）を入れる、独立したウィンドウ（2026-12-04。SPEC 4章。利用者の判断: つまみで出すものは、
    /// 押すと最初から独立したウィンドウで開く。エディタの画面とは結びつけない）。アプリに1つだけで、どの画面のつまみから出しても同じウィンドウ。
    /// 中身と、下の細い知らせの行だけを持つ（サイドバー・つまみは持たない）。× では捨てずに隠し、次に出すときはそのまま見せる（中身を作り直さない）。
    /// 位置・大きさ・出していたかは app.json（appWindows）に覚え、次の起動で戻す。
    /// </summary>
    public sealed class AppWindow : Window
    {
        private readonly TextBlock _status;
        private readonly DispatcherTimer _statusReset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        private readonly AppWindowState _state;
        private readonly Action _save;
        private readonly DockPanel _root;
        private UIElement _content;

        /// <summary>アプリを終えるとき（本当に閉じる）。それまでは × でも隠すだけ。</summary>
        public bool Ending;

        /// <summary>× で隠してよいか（false なら隠さない。カレンダーの打ちかけの予定を保存できないときなど）。無ければいつも隠す。</summary>
        public Func<bool> CanHide;

        /// <summary>出した・隠した（つまみの色を塗り直す・覚え直す）。</summary>
        public event Action ShownChanged;

        /// <summary>どのアプリのウィンドウか（"mail" など。空のウィンドウは "frame"）。</summary>
        public string Key
        {
            get { return _state.Key; }
        }

        /// <summary>
        /// つまみだけの空のウィンドウ（2026-12-08。組み替えの 1d）。× で隠さずに閉じる（閉じたら無くなる）。
        /// </summary>
        public bool Disposable;

        /// <summary>
        /// × で閉じる（隠す）直前に呼ぶ。最後に出ているウィンドウなら、アプリを終える流れ（尋ねてから終える）を始めて true を返す。そのときは隠さない（2026-12-08。組み替えの 1d。AppCore.ClosingLast）。
        /// </summary>
        public static Func<AppWindow, bool> ClosingLast;

        public AppWindow(string title, UIElement content, AppWindowState state, Action save)
        {
            _state = state;
            _save = save;
            Title = title;
            ShowInTaskbar = true;
            DarkUi.Prepare(this);
            Background = DarkUi.Res("SidebarBackground");
            try
            {
                Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/App.ico"));
            }
            catch (Exception)
            {
                // アイコンが無くても開く
            }

            _status = new TextBlock { FontSize = 12, Margin = new Thickness(12, 3, 12, 4), Foreground = DarkUi.Res("TextMuted"), TextTrimming = TextTrimming.CharacterEllipsis };
            var bar = new Border { BorderBrush = DarkUi.Res("BorderBrushSoft"), BorderThickness = new Thickness(0, 1, 0, 0), Child = _status };
            DockPanel.SetDock(bar, Dock.Bottom);
            _root = new DockPanel();
            _root.Children.Add(bar);
            SetContent(content);
            Content = _root;
            _statusReset.Tick += delegate
            {
                _statusReset.Stop();
                _status.Text = string.Empty;
            };

            // 覚えた位置・大きさ（画面の外なら覚えを捨てて、真ん中に出す）
            Width = state.Width >= 360 ? state.Width : 1100;
            Height = state.Height >= 240 ? state.Height : 720;
            if (OnScreen(state))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = state.Left;
                Top = state.Top;
            }
            else WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (state.Maximized) WindowState = WindowState.Maximized;

            IsVisibleChanged += delegate
            {
                var changed = ShownChanged;
                if (changed != null) changed();
            };
            LocationChanged += delegate { Remember(false); };
            SizeChanged += delegate { Remember(false); };
            StateChanged += delegate { Remember(false); };
        }

        /// <summary>
        /// 左端の細い帯と、その下のつまみ（2026-12-07。Views/AppSideTabs）。中身の左に置き、中身には重ねない。
        /// </summary>
        public void SetTabs(UIElement tabs)
        {
            var strip = new Border
            {
                Width = 48,
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 1, 0),
                Child = tabs,
            };
            DockPanel.SetDock(strip, Dock.Left);
            _root.Children.Insert(1, strip);   // 下の行（0）の次、中身（最後）の前
        }

        /// <summary>中身を入れ替える（カレンダーの保存先が替わって作り直したときなど）。null なら空にする。</summary>
        public void SetContent(UIElement content)
        {
            if (_content != null) _root.Children.Remove(_content);
            _content = content;
            if (content != null) _root.Children.Add(content);
        }

        /// <summary>下の行に知らせを出す（しばらくすると消す）。</summary>
        public void Status(string message)
        {
            _status.Text = message ?? string.Empty;
            _statusReset.Stop();
            _statusReset.Start();
        }

        /// <summary>
        /// しまう（2026-12-08。組み替えの 1d。ほかのウィンドウにこのアプリの代わりを出したとき）。× と違って尋ねない（書きかけのメールなどはそのまま残り、出し直せば続きから）。
        /// </summary>
        public void Stow()
        {
            if (IsClosed || IsClosing || !IsVisible) return;
            Remember(true);
            _state.Open = false;
            _save();
            Hide();
        }

        /// <summary>出す（隠していれば見せ、しまっていれば戻し、前に出す）。</summary>
        public void Bring()
        {
            if (IsClosed) return;
            if (IsClosing)   // × の確かめの最中（出し直さず、前に出すだけ）
            {
                Activate();
                return;
            }
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            _state.Open = true;
            _save();
        }

        /// <summary>
        /// × の確かめ（CanHide。保存するかなどを尋ねている）の最中か（2026-12-07 の安定性のレビュー）。
        /// この間に Close・Show を呼ぶと WPF が例外を投げる（尋ねるダイアログは親の窓しか止めないので、ほかの窓のつまみからは押せる）。
        /// </summary>
        public bool IsClosing { get; private set; }

        /// <summary>本当に閉じた（アプリを終えるとき）。もう出せない。</summary>
        public bool IsClosed { get; private set; }

        protected override void OnClosed(EventArgs e)
        {
            IsClosed = true;
            base.OnClosed(e);
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            Remember(true);
            if (!Ending)
            {
                // × では隠すだけ（中身を作り直さない。次に出すときはそのまま）
                e.Cancel = true;
                bool canHide;
                IsClosing = true;
                try
                {
                    canHide = CanHide == null || CanHide();
                }
                finally
                {
                    IsClosing = false;
                }
                if (Ending)
                {
                    // 尋ねている間にアプリを終えることになった: 閉じ直す（今は閉じている最中なので、落ち着いてから）
                    Dispatcher.BeginInvoke(new Action(delegate { if (!IsClosed) Close(); }));
                    return;
                }
                if (!canHide) return;
                var last = ClosingLast;
                if (last != null && last(this)) return;   // 最後のウィンドウ: アプリを終える流れへ（隠さない。終えるときに覚えを残す）
                if (Disposable)
                {
                    // 空のウィンドウは閉じたら無くなる（閉じている最中なので、落ち着いてから閉じ直す）
                    Ending = true;
                    Dispatcher.BeginInvoke(new Action(delegate { if (!IsClosed) Close(); }));
                    return;
                }
                _state.Open = false;
                _save();
                Hide();
                return;
            }
            base.OnClosing(e);
        }

        private bool _rememberQueued;

        /// <summary>位置・大きさを覚える（動かしている最中は書かず、落ち着いてから1回。now なら今すぐ）。</summary>
        private void Remember(bool now)
        {
            if (!IsLoaded) return;
            if (!now)
            {
                if (_rememberQueued) return;
                _rememberQueued = true;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _rememberQueued = false;
                    Remember(true);
                }), DispatcherPriority.ApplicationIdle);
                return;
            }
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            if (bounds.IsEmpty || double.IsNaN(bounds.Left) || bounds.Width < 360 || bounds.Height < 240) return;
            var maximized = WindowState == WindowState.Maximized;
            if (_state.Left == bounds.Left && _state.Top == bounds.Top && _state.Width == bounds.Width && _state.Height == bounds.Height && _state.Maximized == maximized) return;
            _state.Left = Math.Floor(bounds.Left);
            _state.Top = Math.Floor(bounds.Top);
            _state.Width = Math.Floor(bounds.Width);
            _state.Height = Math.Floor(bounds.Height);
            _state.Maximized = maximized;
            _save();
        }

        /// <summary>覚えた位置の左上の近くが、どれかの画面の中にあるか（つないでいた画面を外したときに、見えない所に出さない）。</summary>
        private static bool OnScreen(AppWindowState state)
        {
            if (state.Width < 360 || state.Height < 240 || double.IsNaN(state.Left) || double.IsNaN(state.Top)) return false;
            var left = SystemParameters.VirtualScreenLeft;
            var top = SystemParameters.VirtualScreenTop;
            return state.Left + 80 >= left && state.Top >= top
                && state.Left + 80 <= left + SystemParameters.VirtualScreenWidth && state.Top + 40 <= top + SystemParameters.VirtualScreenHeight;
        }
    }

    /// <summary>アプリのウィンドウ1つの覚え（app.json の appWindows）。</summary>
    [System.Runtime.Serialization.DataContract]
    public sealed class AppWindowState
    {
        /// <summary>どのアプリか（"launcher" など）。</summary>
        [System.Runtime.Serialization.DataMember(Name = "key")]
        public string Key { get; set; }

        /// <summary>終えたときに出していたか（次の起動で出す）。</summary>
        [System.Runtime.Serialization.DataMember(Name = "open")]
        public bool Open { get; set; }

        [System.Runtime.Serialization.DataMember(Name = "left")]
        public double Left { get; set; }

        [System.Runtime.Serialization.DataMember(Name = "top")]
        public double Top { get; set; }

        [System.Runtime.Serialization.DataMember(Name = "width")]
        public double Width { get; set; }

        [System.Runtime.Serialization.DataMember(Name = "height")]
        public double Height { get; set; }

        [System.Runtime.Serialization.DataMember(Name = "maximized")]
        public bool Maximized { get; set; }
    }
}
