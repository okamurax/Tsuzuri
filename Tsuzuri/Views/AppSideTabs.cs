using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Tsuzuri.Views
{
    /// <summary>
    /// どのウィンドウ（エディタの画面・メーラー・カレンダーなど）にもある、左下のつまみ（2026-12-07。利用者の希望: アプリのウィンドウからも、つまみでほかのアプリに切り替えたい。
    /// 同じ日に、エディタも1つの機能としてつまみに入れ、エディタの画面のつまみもこの部品にして同じ場所・同じ動きにした。利用者の考え: エディタは母艦ではなく、機能の1つ）。
    /// 上からエディタ・メーラー・カレンダー・ランチャー・COM のエクスプローラ・図エディタ・セッションの切り替え・共通ターミナル・ブラウザ、線を挟んで「別のウィンドウで開く」と、一番下に「終了」（どのウィンドウにも共通の機能）。
    /// 中身の上に重ねず、ウィンドウの左端の細い帯の下に置く（メールの画面・セッションの切り替えの入力欄などにかぶらないように）。
    /// 押したときの動き（そのアプリをこのウィンドウに出し、ここに出ていたものはしまう。「終了」は Tsuzuri を終える）は AppCore.Summon、
    /// 光っているつまみ（このウィンドウのアプリ）をもう一度押すと、このウィンドウを閉じる（ウィンドウの × と同じ。AppCore.CloseOwn）。
    /// </summary>
    public sealed class AppSideTabs : Border
    {
        private sealed class Tab
        {
            public string Key;
            public Grid Grid;
            public Border Back;
            public Border Bar;
            public TextBlock Icon;
        }

        private readonly List<Tab> _tabs = new List<Tab>();
        private readonly Border _badge;
        private readonly TextBlock _badgeText;

        /// <summary>このつまみを置いたウィンドウのアプリ（"editor"・"mail" など）。</summary>
        public readonly string Owner;

        /// <summary>つまみを押した（押したアプリのキー。「終了」は "exit"）。</summary>
        public event Action<string> Clicked;


        /// <summary>塗り直す（マウスが載った・外れた）。MainWindow がつまみの色を決める。</summary>
        public event Action HoverChanged;

        public AppSideTabs(string owner)
        {
            Owner = owner;
            Padding = new Thickness(4);
            CornerRadius = new CornerRadius(10);
            Background = DarkUi.Res("SidebarBackground");
            BorderBrush = DarkUi.Res("FrameBorder");
            BorderThickness = new Thickness(1);
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Bottom;
            Margin = new Thickness(0, 0, 0, 12);
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Direction = 270, Opacity = 0.35, Color = Colors.Black };
            var stack = new StackPanel();
            Child = stack;
            Add(stack, "editor", "");
            Add(stack, "mail", "");
            Add(stack, "calendar", "");
            Add(stack, "launcher", "");
            Add(stack, "com", "");
            Add(stack, "drawing", "");
            Add(stack, "sessions", "");
            Add(stack, "terminals", "");   // 共通ターミナル（2026-12-09。前はセッションの切り替えのウィンドウの右の列）
            Add(stack, "browser", "");   // ブラウザ（2026-12-09。地球の形）
            // 線を挟んで「別のウィンドウで開く」（アプリのつまみだけの小さな板を出し、押したアプリを別のウィンドウで開く。ShowApart。2026-12-09。前は、つまみだけの空のウィンドウを開いた）と「終了」（アプリではなく、どのウィンドウにも共通の機能なので分ける）
            stack.Children.Add(new Border { Height = 1, Margin = new Thickness(4, 6, 4, 2), Background = DarkUi.Res("BorderBrushSoft") });
            Add(stack, "newframe", "");
            Add(stack, "exit", "");

            // メーラーのつまみの右上の、受信トレイの未読の数（エディタのつまみと同じ）
            _badgeText = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _badge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -4, -4, 0),
                MinWidth = 16,
                Height = 16,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4, 0, 4, 0),
                Background = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = _badgeText,
            };
            _tabs.Find(tab => tab.Key == "mail").Grid.Children.Add(_badge);
        }

        private void Add(StackPanel stack, string key, string glyph)
        {
            var tab = new Tab { Key = key };
            tab.Grid = new Grid { Width = 32, Height = 32, Cursor = Cursors.Hand, Background = Brushes.Transparent, Margin = new Thickness(0, _tabs.Count == 0 ? 0 : 4, 0, 0) };
            tab.Back = new Border { CornerRadius = new CornerRadius(8), Background = Brushes.Transparent };
            tab.Bar = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(-5, 0, 0, 0),
                Background = DarkUi.Res("AccentBrush"),
                Visibility = Visibility.Hidden,
            };
            tab.Icon = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = DarkUi.Res("SidebarText"),
                IsHitTestVisible = false,
            };
            tab.Grid.Children.Add(tab.Back);
            tab.Grid.Children.Add(tab.Bar);
            tab.Grid.Children.Add(tab.Icon);
            tab.Grid.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;   // つい2度押しても、行って戻らない
                var clicked = Clicked;
                if (clicked != null) clicked(key);
            };
            MouseEventHandler hover = delegate
            {
                var changed = HoverChanged;
                if (changed != null) changed();
            };
            tab.Grid.MouseEnter += hover;
            tab.Grid.MouseLeave += hover;
            _tabs.Add(tab);
            stack.Children.Add(tab.Grid);
        }

        /// <summary>
        /// つまみの色と説明。光らせる（青い地と左の縁の棒）のは、このウィンドウに出ているアプリのつまみだけ（2026-12-08。利用者の判断: 自分のウィンドウのアプリだけを光らせる。
        /// 光っているつまみをもう一度押すと、このウィンドウを閉じる）。マウスが載れば地を付ける。tip は説明。
        /// ほかのウィンドウに出ているアプリ（elsewhere）のつまみには、地は付けず、左の縁に灰色の棒だけを出す（2026-12-08。利用者の考え: 押すと自分のウィンドウに持ってきてしまうことが分かるように）。
        /// </summary>
        public void Paint(Func<string, string> tip, Func<string, bool> elsewhere)
        {
            foreach (var tab in _tabs)
            {
                var shown = tab.Key == Owner;
                var hover = tab.Grid.IsMouseOver;
                tab.Back.Background = shown ? DarkUi.Res(hover ? "AccentFillHover" : "AccentFill") : hover ? DarkUi.Res("HoverFill") : Brushes.Transparent;
                var away = !shown && elsewhere != null && elsewhere(tab.Key);
                tab.Bar.Background = DarkUi.Res(shown ? "AccentBrush" : "TextMuted");
                tab.Bar.Visibility = shown || away ? Visibility.Visible : Visibility.Hidden;
                tab.Icon.Foreground = DarkUi.Res(shown ? "AccentText" : hover || away ? "SidebarTextActive" : "SidebarText");
                tab.Grid.ToolTip = tip(tab.Key);
            }
        }

        /// <summary>アプリのつまみ（「別のウィンドウで開く」の板に並べるもの。線より上のもの）。</summary>
        private static readonly string[] AppKeys = { "editor", "mail", "calendar", "launcher", "com", "drawing", "sessions", "terminals", "browser" };

        private System.Windows.Controls.Primitives.Popup _apart;

        /// <summary>板が消えた時刻（つまみをもう一度押すと、外を押したとして先に板が消えるので、その直後の押しでは出し直さない）。</summary>
        private DateTime _apartClosed = DateTime.MinValue;

        /// <summary>
        /// 「別のウィンドウで開く」のつまみの右に、アプリのつまみだけの小さな板を出す（2026-12-09。利用者の考え: つまみのアプリの部分だけが別に出てきて、
        /// それを押したら、別のウィンドウでアプリを開ける）。押すと pick。板の外を押す・Esc で消える。
        /// </summary>
        /// <param name="tip">つまみの説明。</param>
        /// <param name="shown">そのアプリを、今どこかのウィンドウに出しているか（左の縁に棒を出す）。</param>
        public void ShowApart(Func<string, string> tip, Func<string, bool> shown, Action<string> pick)
        {
            if (_apart != null && _apart.IsOpen)
            {
                _apart.IsOpen = false;
                return;
            }
            if ((DateTime.UtcNow - _apartClosed).TotalMilliseconds < 300) return;
            var anchor = _tabs.Find(tab => tab.Key == "newframe");
            if (anchor == null) return;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var popup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = anchor.Grid,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Right,
                HorizontalOffset = 10,
                StaysOpen = false,
                AllowsTransparency = true,
                Child = new Border
                {
                    Padding = new Thickness(4),
                    Margin = new Thickness(0, 0, 8, 8),
                    CornerRadius = new CornerRadius(10),
                    Background = DarkUi.Res("SidebarBackground"),
                    BorderBrush = DarkUi.Res("FrameBorder"),
                    BorderThickness = new Thickness(1),
                    Child = row,
                },
            };
            foreach (var each in AppKeys)
            {
                var key = each;
                var source = _tabs.Find(tab => tab.Key == key);
                if (source == null) continue;
                var own = key == Owner;
                var open = shown != null && shown(key);
                var grid = new Grid { Width = 32, Height = 32, Cursor = Cursors.Hand, Background = Brushes.Transparent, Margin = new Thickness(row.Children.Count == 0 ? 0 : 4, 0, 0, 0), ToolTip = tip != null ? tip(key) : null };
                var back = new Border { CornerRadius = new CornerRadius(8), Background = own ? DarkUi.Res("AccentFill") : Brushes.Transparent };
                // このウィンドウのアプリは青・ほかのウィンドウに出ているアプリは灰色の棒（左のつまみと同じ見分け。板は横並びなので、棒は下の縁に）
                var bar = new Border
                {
                    Width = 16, Height = 3, CornerRadius = new CornerRadius(1.5), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, -5),
                    Background = DarkUi.Res(own ? "AccentBrush" : "TextMuted"), Visibility = own || open ? Visibility.Visible : Visibility.Hidden, IsHitTestVisible = false,
                };
                var icon = new TextBlock
                {
                    Text = source.Icon.Text, FontFamily = source.Icon.FontFamily, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = DarkUi.Res(own ? "AccentText" : open ? "SidebarTextActive" : "SidebarText"), IsHitTestVisible = false,
                };
                grid.Children.Add(back);
                grid.Children.Add(bar);
                grid.Children.Add(icon);
                if (!own)
                {
                    grid.MouseEnter += delegate { back.Background = DarkUi.Res("HoverFill"); };
                    grid.MouseLeave += delegate { back.Background = Brushes.Transparent; };
                }
                grid.MouseLeftButtonDown += (sender, e) =>
                {
                    e.Handled = true;
                    popup.IsOpen = false;
                    if (pick != null) pick(key);
                };
                row.Children.Add(grid);
            }
            // Esc は、板ではなくこのウィンドウに届く（板はフォーカスを取らない）ので、出ている間だけウィンドウのキーで受ける
            var host = Window.GetWindow(this);
            KeyEventHandler escape = (sender, e) =>
            {
                if (e.Key != Key.Escape || !popup.IsOpen) return;
                e.Handled = true;
                popup.IsOpen = false;
            };
            if (host != null)
            {
                host.PreviewKeyDown += escape;
                popup.Closed += delegate { host.PreviewKeyDown -= escape; };
            }
            popup.Closed += delegate { _apartClosed = DateTime.UtcNow; };
            _apart = popup;
            popup.IsOpen = true;
        }

        /// <summary>メーラーのつまみの未読の数（null なら出さない）。</summary>
        public void SetBadge(string label)
        {
            _badge.Visibility = label != null ? Visibility.Visible : Visibility.Collapsed;
            _badgeText.Text = label ?? string.Empty;
        }
    }
}
