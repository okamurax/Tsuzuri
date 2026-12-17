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
    /// 上からエディタ・メーラー・カレンダー・ランチャー・図エディタ・表エディタ・セッションの切り替え・共通ターミナル・ブラウザ・Mattermost・PDF ビューワー・Excel ビューワー、線を挟んで「別のウィンドウで開く」・「このウィンドウ以外を閉じる」と、一番下に「終了」（どのウィンドウにも共通の機能）。
    /// 中身の上に重ねず、ウィンドウの左端の細い帯の下に置く（メールの画面・セッションの切り替えの入力欄などにかぶらないように）。
    /// 押したときの動き（そのアプリをこのウィンドウに出し、ここに出ていたものはしまう。「終了」は Tsuzuri を終える）は AppCore.Summon、
    /// 光っているつまみ（このウィンドウのアプリ）をもう一度押すと、このウィンドウを閉じる（ウィンドウの × と同じ。AppCore.CloseOwn）。
    /// </summary>
    public sealed class AppSideTabs : Border
    {
        /// <summary>つまみ 1 つの大きさ（2026-12-10。利用者の希望: もう少し大きく。前は 32）。</summary>
        public const double TabSize = 36;

        /// <summary>つまみの絵の字の大きさ（前は 16）。</summary>
        private const double GlyphSize = 18;

        /// <summary>つまみを置く、ウィンドウの左端の帯の幅（前は 48。エディタの画面の SideStrip・AppWindow.SetTabs）。</summary>
        public const double StripWidth = 52;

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

        /// <summary>Mattermost のつまみの右上の、自分宛ての数か未読の点（2026-12-14）。</summary>
        private readonly Border _chatBadge;
        private readonly TextBlock _chatBadgeText;

        /// <summary>エディタのつまみの右上の、保存していない文書がある印（2026-12-10）。</summary>
        private readonly Border _unsaved;

        /// <summary>セッションの切り替え・共通ターミナルのつまみの右下の、今の数（2026-12-10）。</summary>
        private readonly Dictionary<string, Tuple<Border, TextBlock>> _counts = new Dictionary<string, Tuple<Border, TextBlock>>();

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
            Add(stack, "drawing", "");
            Add(stack, "table", "");   // 表エディタ（2026-12-11。表の格子の形）
            Add(stack, "sessions", "");
            Add(stack, "terminals", "");   // 共通ターミナル（2026-12-09。前はセッションの切り替えのウィンドウの右の列）
            Add(stack, "browser", "");   // ブラウザ（2026-12-09。地球の形）
            Add(stack, "mattermost", "\uE716");   // Mattermost（2026-12-14。人が 2 人の形。初めは吹き出しの形で、セッションの切り替えと同じだった）
            Add(stack, "pdf", "\uEA90");   // PDF ビューワー（2026-12-16。PDF の形）
            Add(stack, "excel", "\uE9F9");   // Excel ビューワー（2026-12-16。表の載った紙の形）
            // 線を挟んで「別のウィンドウで開く」（アプリのつまみだけの小さな板を出し、押したアプリを別のウィンドウで開く。ShowApart。2026-12-09。前は、つまみだけの空のウィンドウを開いた）と「終了」（アプリではなく、どのウィンドウにも共通の機能なので分ける）
            stack.Children.Add(new Border { Height = 1, Margin = new Thickness(4, 6, 4, 2), Background = DarkUi.Res("BorderBrushSoft") });
            Add(stack, "newframe", "");
            _tabs.Find(tab => tab.Key == "newframe").Grid.MouseEnter += delegate
            {
                var hovered = ApartHovered;
                if (hovered != null) hovered();
            };
            // 「このウィンドウ以外を閉じる」（2026-12-16。利用者の希望。重なったウィンドウの形に小さな ×。AppCore.CloseOthers）
            Add(stack, "others", "\uE7C4");
            _tabs.Find(tab => tab.Key == "others").Grid.Children.Add(new TextBlock
            {
                Text = "\uE711",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 9,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 3, 4),
                Foreground = DarkUi.Res("SidebarTextActive"),
                IsHitTestVisible = false,
            });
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

            // Mattermost のつまみの右上の、自分宛て（メンションとダイレクトメッセージ）の数。未読だけなら点（メーラーと同じ形と色）
            _chatBadgeText = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _chatBadge = new Border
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
                Child = _chatBadgeText,
            };
            _tabs.Find(tab => tab.Key == "mattermost").Grid.Children.Add(_chatBadge);

            // エディタのつまみの右上の、保存していない文書がある印（数ではなく点。メールの未読の赤と取り違えないよう、色を変える）
            _unsaved = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 1, 0),
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xA5, 0x30)),
                BorderBrush = DarkUi.Res("SidebarBackground"),
                BorderThickness = new Thickness(1.5),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            _tabs.Find(tab => tab.Key == "editor").Grid.Children.Add(_unsaved);

            // セッションの切り替え（AI の会話）・共通ターミナルのつまみの右下の、今の数（知らせではないので、落ち着いた色）
            foreach (var key in new[] { "sessions", "terminals" })
            {
                var text = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var count = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, -4, -3),
                    MinWidth = 15,
                    Height = 15,
                    CornerRadius = new CornerRadius(7.5),
                    Padding = new Thickness(3, 0, 3, 0),
                    Background = new SolidColorBrush(Color.FromRgb(0x5B, 0x64, 0x70)),
                    BorderBrush = DarkUi.Res("SidebarBackground"),
                    BorderThickness = new Thickness(1),
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false,
                    Child = text,
                };
                _tabs.Find(tab => tab.Key == key).Grid.Children.Add(count);
                _counts[key] = Tuple.Create(count, text);
            }
        }

        private void Add(StackPanel stack, string key, string glyph)
        {
            var tab = new Tab { Key = key };
            tab.Grid = new Grid { Width = TabSize, Height = TabSize, Cursor = Cursors.Hand, Background = Brushes.Transparent, Margin = new Thickness(0, _tabs.Count == 0 ? 0 : 4, 0, 0) };
            tab.Back = new Border { CornerRadius = new CornerRadius(8), Background = Brushes.Transparent };
            tab.Bar = new Border
            {
                Width = 3,
                Height = 18,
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
                FontSize = GlyphSize,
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
        private static readonly string[] AppKeys = { "editor", "mail", "calendar", "launcher", "drawing", "table", "sessions", "terminals", "browser", "mattermost", "pdf", "excel" };

        private System.Windows.Controls.Primitives.Popup _apart;

        /// <summary>「別のウィンドウで開く」のつまみにマウスが載った（板を出す。2026-12-10）。</summary>
        public event Action ApartHovered;

        /// <summary>
        /// 「別のウィンドウで開く」のつまみの右に、アプリのつまみだけの小さな板を出す（2026-12-09。利用者の考え: つまみのアプリの部分だけが別に出てきて、
        /// それを押したら、別のウィンドウでアプリを開ける）。押すと pick。
        /// 2026-12-10 から、つまみにマウスを載せると出し、つまみと板のどちらからもマウスが外れたら消す（利用者の希望: ホバーで出し、ホバーの領域から外れたら消える）。
        /// つまみと板の間のすき間を渡る間は消さないよう、外れてから少し待って、どちらにも載っていなければ消す。押しても出す（出ていれば何もしない）。Esc・ウィンドウが前から退く・動くでも消す。
        /// </summary>
        /// <param name="tip">つまみの説明。</param>
        /// <param name="shown">そのアプリを、今どこかのウィンドウに出しているか（左の縁に棒を出す）。</param>
        public void ShowApart(Func<string, string> tip, Func<string, bool> shown, Action<string> pick)
        {
            if (_apart != null && _apart.IsOpen) return;
            var anchor = _tabs.Find(tab => tab.Key == "newframe");
            if (anchor == null) return;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var popup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = anchor.Grid,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Right,
                HorizontalOffset = 6,
                StaysOpen = true,   // 消すのはマウスが外れたとき（下の leave）。外を押しただけでは消さない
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
                var grid = new Grid { Width = TabSize, Height = TabSize, Cursor = Cursors.Hand, Background = Brushes.Transparent, Margin = new Thickness(row.Children.Count == 0 ? 0 : 4, 0, 0, 0), ToolTip = tip != null ? tip(key) : null };
                var back = new Border { CornerRadius = new CornerRadius(8), Background = own ? DarkUi.Res("AccentFill") : Brushes.Transparent };
                // このウィンドウのアプリは青・ほかのウィンドウに出ているアプリは灰色の棒（左のつまみと同じ見分け。板は横並びなので、棒は下の縁に）
                var bar = new Border
                {
                    Width = 16, Height = 3, CornerRadius = new CornerRadius(1.5), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, -5),
                    Background = DarkUi.Res(own ? "AccentBrush" : "TextMuted"), Visibility = own || open ? Visibility.Visible : Visibility.Hidden, IsHitTestVisible = false,
                };
                var icon = new TextBlock
                {
                    Text = source.Icon.Text, FontFamily = source.Icon.FontFamily, FontSize = GlyphSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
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
            // つまみと板のどちらからもマウスが外れたら、少し待って（すき間を渡る間）、どちらにも載っていなければ消す
            var panel = (FrameworkElement)popup.Child;
            var leave = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            leave.Tick += delegate
            {
                leave.Stop();
                if (!anchor.Grid.IsMouseOver && !panel.IsMouseOver) popup.IsOpen = false;
            };
            MouseEventHandler left = delegate { leave.Stop(); leave.Start(); };
            MouseEventHandler entered = delegate { leave.Stop(); };
            anchor.Grid.MouseLeave += left;
            panel.MouseLeave += left;
            anchor.Grid.MouseEnter += entered;
            panel.MouseEnter += entered;
            // Esc は、板ではなくこのウィンドウに届く（板はフォーカスを取らない）ので、出ている間だけウィンドウのキーで受ける
            var host = Window.GetWindow(this);
            KeyEventHandler escape = (sender, e) =>
            {
                if (e.Key != Key.Escape || !popup.IsOpen) return;
                e.Handled = true;
                popup.IsOpen = false;
            };
            // 外を押しても消さない作り（StaysOpen）なので、ウィンドウが前から退いた・動いた・隠れたときは消す（板だけが残らないように）
            EventHandler away = delegate { popup.IsOpen = false; };
            DependencyPropertyChangedEventHandler hidden = delegate { popup.IsOpen = false; };
            if (host != null)
            {
                host.PreviewKeyDown += escape;
                host.Deactivated += away;
                host.LocationChanged += away;
                host.IsVisibleChanged += hidden;
            }
            popup.Closed += delegate
            {
                leave.Stop();
                anchor.Grid.MouseLeave -= left;
                anchor.Grid.MouseEnter -= entered;
                if (host != null)
                {
                    host.PreviewKeyDown -= escape;
                    host.Deactivated -= away;
                    host.LocationChanged -= away;
                    host.IsVisibleChanged -= hidden;
                }
            };
            _apart = popup;
            popup.IsOpen = true;
            // 出したときにもう外れていたら（さっと通り過ぎた）、待ってから消す
            if (!anchor.Grid.IsMouseOver) leave.Start();
        }

        /// <summary>エディタのつまみに、保存していない文書がある印を出すか。</summary>
        public void SetUnsaved(bool unsaved)
        {
            _unsaved.Visibility = unsaved ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>セッションの切り替え（"sessions"）・共通ターミナル（"terminals"）のつまみの今の数（0 なら出さない。100 以上は「99+」）。</summary>
        public void SetCount(string key, int count)
        {
            Tuple<Border, TextBlock> badge;
            if (!_counts.TryGetValue(key, out badge)) return;
            badge.Item1.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            badge.Item2.Text = count > 99 ? "99+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>メーラーのつまみの未読の数（null なら出さない）。</summary>
        public void SetBadge(string label)
        {
            _badge.Visibility = label != null ? Visibility.Visible : Visibility.Collapsed;
            _badgeText.Text = label ?? string.Empty;
        }

        /// <summary>Mattermost のつまみの、自分宛ての数か未読の点（null なら出さない）。</summary>
        public void SetChatBadge(string label)
        {
            _chatBadge.Visibility = label != null ? Visibility.Visible : Visibility.Collapsed;
            _chatBadgeText.Text = label ?? string.Empty;
        }
    }
}
