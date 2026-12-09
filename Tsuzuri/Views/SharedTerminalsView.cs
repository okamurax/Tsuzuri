using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Tsuzuri.Views
{
    /// <summary>
    /// つまみの「共通ターミナル」のウィンドウの中身（2026-12-09。利用者の判断: セッションの切り替えのウィンドウの右の列から、つまみで出す自分のウィンドウへ移す）。
    /// 共通ターミナル（利用者と Claude が一緒に使う PowerShell。T1・T2…）をタイルで並べる: 1つなら全部、2つなら左右、3〜4つなら 2×2…（列は ⌈√個数⌉）。
    /// 上の段の「＋ 共通ターミナル」で足し、タイルの「閉じる」で閉じる。中身（PowerShell・Claude の頼み）は MainWindow.SessionShells.cs と SharedTerminal。
    /// </summary>
    public sealed class SharedTerminalsView : DockPanel
    {
        private sealed class ShellTile
        {
            public string Name;
            public TerminalView View;
            public Border Frame;
            public TextBlock Status;
            public Button Stop;
        }

        private readonly List<ShellTile> _shells = new List<ShellTile>();
        private readonly Grid _panel = new Grid { Margin = new Thickness(8, 0, 8, 8) };
        private readonly TextBlock _empty;

        /// <summary>最後にキーボードを持っていた共通ターミナル（ウィンドウが前に出たら、そこへ戻す）。</summary>
        private TerminalView _last;

        /// <summary>共通ターミナルにキーボードを渡す前に、いったん移す見えない欄（会話の端末と同じ。日本語の変換が窓の左上に出ないように）。</summary>
        private readonly TextBox _sink = new TextBox { Width = 1, Height = 1, Opacity = 0, IsTabStop = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };

        /// <summary>「＋ 共通ターミナル」を押した（作るのは MainWindow.SessionShells.cs）。</summary>
        public Action NewShell;

        private Window _hooked;

        public SharedTerminalsView()
        {
            Background = Brush("PageBackground");
            LastChildFill = true;

            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            var add = new Button { Content = "＋ 共通ターミナル", Padding = new Thickness(12, 4, 12, 4), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "共通ターミナル（利用者と Claude が一緒に使う PowerShell）を足す。T1・T2… と名前が付き、どの会話からも使える（Claude は名前で選ぶ）" };
            if (style != null) add.Style = style;
            add.Foreground = Brush("AccentText");
            add.Click += delegate { if (NewShell != null) NewShell(); };
            var hint = new TextBlock
            {
                Text = "自分と Claude が一緒に使う PowerShell。どの会話の Claude からも、名前（T1・T2…）で頼める",
                FontSize = 11,
                Foreground = Brush("TextMuted"),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var top = new DockPanel { Margin = new Thickness(12, 10, 12, 8) };
            DockPanel.SetDock(add, Dock.Left);
            top.Children.Add(add);
            top.Children.Add(hint);
            SetDock(top, Dock.Top);
            Children.Add(top);

            _empty = new TextBlock
            {
                Text = "共通ターミナルはありません。上の「＋ 共通ターミナル」で足せます（Claude に頼まれて出すこともあります）",
                FontSize = 13,
                Foreground = Brush("TextMuted"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(24),
            };
            var body = new Grid();
            body.Children.Add(_empty);
            body.Children.Add(_panel);
            body.Children.Add(_sink);
            Children.Add(body);

            _sink.LostKeyboardFocus += delegate { _sink.Clear(); };
            // ウィンドウが前に出たら、最後に使っていた共通ターミナルへキーボードを渡す（この中を押して前に出したときは、押した所に任せる）
            Loaded += delegate
            {
                var window = Window.GetWindow(this);
                if (window == null || ReferenceEquals(window, _hooked)) return;
                _hooked = window;
                window.Activated += delegate
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!IsVisible || !window.IsActive || _shells.Count == 0) return;
                        if (IsMouseOver && (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)) return;
                        if (_shells.Any(tile => tile.View.IsKeyboardFocusWithin)) return;
                        var target = _last != null && _shells.Any(tile => ReferenceEquals(tile.View, _last)) ? _last : _shells[0].View;
                        FocusShell(target);
                    }), DispatcherPriority.Input);
                };
            };
            LayoutShells();
        }

        /// <summary>共通ターミナルを足す（作ったとき）。名前の順に並べる。</summary>
        /// <param name="stop">見出しの「止める」（Claude が続けて送っている・1行ずつ置いている残りを止める）。</param>
        public void AddShell(string name, TerminalView view, Action close, Action stop)
        {
            if (view == null || _shells.Any(each => ReferenceEquals(each.View, view))) return;
            var title = new TextBlock { Text = "共通ターミナル " + name, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimary"), VerticalAlignment = VerticalAlignment.Center };
            var status = new TextBlock { FontSize = 11, Foreground = Brush("TextMuted"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var shut = new Button { Content = "閉じる", Padding = new Thickness(10, 1, 10, 1), Focusable = false, ToolTip = "この共通ターミナルを閉じる（中の PowerShell も終わる。つないでいる ssh も切れる）" };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) shut.Style = style;
            shut.Foreground = Brush("SidebarText");
            shut.Click += delegate { if (close != null) close(); };
            // 残りの行があるときだけ出す「止める」（キーボードはふつう会話の端末にあり、そこで Esc を押しても、ここへ送るのは止まらないため）
            var halt = new Button { Content = "止める", Padding = new Thickness(10, 1, 10, 1), Margin = new Thickness(0, 0, 6, 0), Focusable = false, Visibility = Visibility.Collapsed, ToolTip = "Claude が続けて送っている・1行ずつ置いている残りの行を止める（もう送った行は取り消せない）" };
            if (style != null) halt.Style = style;
            halt.Foreground = Brush("AccentText");
            halt.Click += delegate { if (stop != null) stop(); };
            var head = new DockPanel { Margin = new Thickness(4, 0, 0, 4) };
            DockPanel.SetDock(shut, Dock.Right);
            head.Children.Add(shut);
            DockPanel.SetDock(halt, Dock.Right);
            head.Children.Add(halt);
            head.Children.Add(title);
            head.Children.Add(status);
            DockPanel.SetDock(head, Dock.Top);
            var body = new DockPanel();
            body.Children.Add(head);
            view.Visibility = Visibility.Visible;
            body.Children.Add(view);
            var frame = new Border
            {
                Child = body,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = Brush("BorderBrushSoft"),
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x27)),
                Padding = new Thickness(8, 6, 8, 8),
                Margin = new Thickness(3),
            };
            var tile = new ShellTile { Name = name, View = view, Frame = frame, Status = status, Stop = halt };
            view.FocusRequested += () => FocusShell(view);
            view.GotKeyboardFocus += delegate { _last = view; };
            _shells.Add(tile);
            _shells.Sort((left, right) => ShellOrder(left.Name).CompareTo(ShellOrder(right.Name)));
            LayoutShells();
        }

        /// <summary>名前（T1・T2…）の番号（並べる順）。</summary>
        private static int ShellOrder(string name)
        {
            int number;
            return name != null && name.Length > 1 && int.TryParse(name.Substring(1), out number) ? number : int.MaxValue;
        }

        /// <summary>共通ターミナルを外す（閉じたとき。片付けは呼ぶ側）。</summary>
        public void RemoveShell(TerminalView view)
        {
            var tile = _shells.FirstOrDefault(each => ReferenceEquals(each.View, view));
            if (tile == null) return;
            _shells.Remove(tile);
            if (ReferenceEquals(_last, view)) _last = null;
            var body = tile.Frame.Child as DockPanel;
            if (body != null) body.Children.Remove(view);
            LayoutShells();
        }

        /// <summary>共通ターミナルの見出しの一言（1行ずつ置いている残り・Claude が置いたこと）。</summary>
        /// <param name="stoppable">残りの行がある（「止める」を出す）。</param>
        public void SetShellStatus(TerminalView view, string text, bool stoppable)
        {
            var tile = _shells.FirstOrDefault(each => ReferenceEquals(each.View, view));
            if (tile == null) return;
            tile.Status.Text = text ?? string.Empty;
            tile.Stop.Visibility = stoppable ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>共通ターミナルにキーボードを渡す（いったん見えない欄を経る。会話の端末と同じ）。</summary>
        public void FocusShell(TerminalView view)
        {
            if (view == null || !_shells.Any(each => ReferenceEquals(each.View, view))) return;
            _last = view;
            Keyboard.Focus(_sink);
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_shells.Any(each => ReferenceEquals(each.View, view))) view.FocusTerminal();
            }), DispatcherPriority.Background);
        }

        /// <summary>タイルを並べ直す（列は ⌈√個数⌉、行はその残り。どれも同じ大きさ）。無ければ案内を出す。</summary>
        private void LayoutShells()
        {
            _panel.Children.Clear();
            _panel.RowDefinitions.Clear();
            _panel.ColumnDefinitions.Clear();
            _empty.Visibility = _shells.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_shells.Count == 0) return;
            var columns = (int)Math.Ceiling(Math.Sqrt(_shells.Count));
            var rows = (int)Math.Ceiling(_shells.Count / (double)columns);
            for (var c = 0; c < columns; c++) _panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var r = 0; r < rows; r++) _panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < _shells.Count; i++)
            {
                Grid.SetRow(_shells[i].Frame, i / columns);
                Grid.SetColumn(_shells[i].Frame, i % columns);
                _panel.Children.Add(_shells[i].Frame);
            }
        }

        private static Brush Brush(string key)
        {
            return (Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null) ?? Brushes.Gray;
        }
    }
}
