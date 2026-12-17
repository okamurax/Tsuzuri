using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Tsuzuri.Views
{
    /// <summary>セッションの切り替えに並べる会話1つ（アプリの AI の会話1つ）。</summary>
    public sealed class SessionCardInfo
    {
        /// <summary>タブを見分ける番号（AiTab.Id）。</summary>
        public string Id;
        /// <summary>「#1  題」。</summary>
        public string Title;
        /// <summary>作業しているフォルダ（無ければ空）。</summary>
        public string Folder;
        /// <summary>添える一言（今は使わない。空）。</summary>
        public string Where;
    }

    /// <summary>
    /// セッションの切り替え（2026-12-05。利用者の希望: Claude のセッションを素早く見回して、そのまま会話を続けられる画面）。
    /// 2026-12-14 から、会話を左の列にカード（右の付箋と同じ形）で上から詰めて並べる（利用者の判断: 3D のカードを回すのはやめる）。
    /// カードはつかんで上下に動かすと並べ替えられ（並びは MoveSession で会話の並びに書き、次の起動でも同じ）、押すと、その会話の本物の端末を真ん中に大きく出す。
    /// 2026-12-05 から 12-14 までは、3D のカード（中は端末の今の文字）を横に並べ、ホイール・←→ で回していた。
    /// 2026-12-08 から、アプリの AI の会話は全部ここに並ぶ（エディタの AI の欄はやめた）。
    /// 端末（TerminalView）はこのウィンドウが持つ。端末は、初めて出したときに claude を起動する（大きさが決まらないと起動しないため。戻した会話は、カードを押すと続きから起動する）。
    /// 端末にキーボードがある間のキー（Esc・↑↓ も）は端末のもの。カードの列にキーボードがあるときは ↑↓ で選ぶカードを動かし（端末を出していれば端末も替える。キーボードは列に残す）、Enter で端末へ、Esc で閉じる。
    /// 端末を出している間は、選んでいるカードはいつも真ん中の端末の会話（右の付箋の列・要約保存・下の段が同じ会話を指す）。
    /// カードの中身は端末の画像ではなく文字（terminal.html の tsuzuriScreen）の終わりの何行かを読んで出す（画像より軽い）。見えている間だけ1秒ごとに読む。
    /// </summary>
    public sealed class SessionSwitcherView : Grid
    {
        /// <summary>並べる会話（このウィンドウの会話。全部の画面の分）。</summary>
        public Func<List<SessionCardInfo>> List;
        /// <summary>会話の端末の今の文字。2つ目は終わりの何行か（0 なら、さかのぼれる全部）。</summary>
        public Func<string, int, Task<string[]>> ReadScreen;
        /// <summary>その会話を閉じる（claude も終わる）。</summary>
        public Action<string> CloseSession;
        /// <summary>閉じてほしい（Esc）。</summary>
        public Action CloseRequested;
        /// <summary>下の知らせの行へ。</summary>
        public Action<string> Status;
        /// <summary>このウィンドウに新しい会話を作る。作った会話の番号（作らなかったら null）。</summary>
        public Func<string> NewSession;
        /// <summary>会話の並びを変える（番号と、並びの中の新しい位置。2026-12-14。カードをつかんで動かした）。</summary>
        public Action<string, int> MoveSession;

        /// <summary>「題を付け直す」を押した（出している会話の番号。付けるのは MainWindow.AiTopic.cs）。</summary>
        public Action<string> Retitle;

        /// <summary>「要約保存」を押した（出している会話の番号。作るのは MainWindow.Notes.cs）。</summary>
        public Action<string> SaveSummary;

        /// <summary>右の列（選んでいるターミナルの付箋の一覧。2026-12-12。中身は MainWindow.Notes.cs が作る。前は全部の会話の要約、その前は共通ターミナルを並べていた）。</summary>
        public UIElement Side
        {
            set
            {
                if (_side != null) Children.Remove(_side);
                _side = value;
                if (value == null) return;
                SetColumn(value, 2);
                Children.Add(value);
                FitSide();
            }
        }

        private UIElement _side;

        /// <summary>真ん中の端末の列の最小の幅。</summary>
        private const double CenterMinWidth = 360;

        /// <summary>右の列がこれより狭くはならない幅（ウィンドウがとても狭いとき）。</summary>
        private const double SideMinWidth = 200;

        /// <summary>
        /// 右の列（付箋）の幅の上限を、ウィンドウに収まる幅にする（2026-12-14 のレビュー。付箋を広げると 680 になり、左の列と真ん中の最小の幅と合わせて
        /// 1360 要るので、初めの幅 1100 のウィンドウでは右が切れ、右上のコピーのボタンが外に出た）。広げた幅（Width）はそのままで、収まらないときだけ狭める。
        /// </summary>
        private void FitSide()
        {
            var side = _side as FrameworkElement;
            if (side == null || ActualWidth <= 0) return;
            var room = ActualWidth - CardsWidth - CenterMinWidth - side.Margin.Left - side.Margin.Right;
            side.MaxWidth = Math.Max(SideMinWidth, room);
        }

        /// <summary>選んでいる会話の番号。無ければ null。</summary>
        public string SelectedId
        {
            get
            {
                var card = Current;
                return card != null ? card.Info.Id : null;
            }
        }

        /// <summary>選んでいる会話が替わった（新しい番号。無くなったら null）。右の列（ターミナルごとの付箋）を替えるため。</summary>
        public event Action<string> SelectedChanged;
        private string _announcedId;

        private void AnnounceSelected()
        {
            var id = SelectedId;
            if (id == _announcedId) return;
            _announcedId = id;
            var handler = SelectedChanged;
            if (handler != null) handler(id);
        }

        /// <summary>作った会話を選んで、端末を出す（「復元してスレッド作成」で作ったとき）。</summary>
        public void OpenSession(string id)
        {
            if (id == null) return;
            _selectedId = id;
            Reload();
            var at = _cards.FindIndex(card => card.Info.Id == id);
            if (at >= 0) Open(at);
        }

        /// <summary>出している端末が替わった（出した会話の番号。しまったら null）。下の段（渡した状態など）を出し直すため。</summary>
        public event Action<string> LiveChanged;

        /// <summary>端末の下に置く段（渡した状態・Claude が読むファイル・プロジェクトフォルダ・画面。MainWindow.SessionBar.cs が作る）。</summary>
        public UIElement Footer
        {
            set
            {
                if (_footer != null) _liveDock.Children.Remove(_footer);
                _footer = value;
                if (value == null) return;
                DockPanel.SetDock(value, Dock.Bottom);
                _liveDock.Children.Insert(1, value);   // 上の段の次、端末の前（DockPanel は最後のものが残りを取る）
            }
        }
        private UIElement _footer;
        private readonly DockPanel _liveDock = new DockPanel();

        /// <summary>左の列の幅（右の付箋の列と同じ）。</summary>
        private const double CardsWidth = 320;

        /// <summary>カードに出す、端末の終わりの行の数（空の行は除く）。</summary>
        private const int PreviewLines = 4;

        private sealed class Card
        {
            public SessionCardInfo Info;
            public Border Frame;
            public TextBlock Title;
            public TextBlock State;
            public TextBlock Folder;
            public TextBlock Screen;
            public string StateText;
            public bool Reading;
        }

        private readonly List<Card> _cards = new List<Card>();
        /// <summary>左の列のカードを入れる所（上から詰める）。</summary>
        private readonly StackPanel _cardList = new StackPanel();
        private readonly ScrollViewer _cardScroll;

        /// <summary>真ん中: 押したカードの会話の、本物の端末の枠。</summary>
        private readonly Border _live = new Border
        {
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 8),
            Margin = new Thickness(0, 12, 12, 12),
        };
        /// <summary>このウィンドウの会話の端末（重ねて置き、出している会話のものだけを見せる）。</summary>
        private readonly Grid _terminals = new Grid();
        private readonly Dictionary<string, TerminalView> _owned = new Dictionary<string, TerminalView>();
        // 題は切らずに折り返す（2026-12-14。利用者の希望: 長めの題を全部見たい）
        private readonly TextBlock _liveTitle = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0) };

        /// <summary>端末にキーボードを渡す前に、いったん移す見えない欄（日本語の変換の位置がずれないように）。</summary>
        private readonly TextBox _liveSink = new TextBox { Width = 1, Height = 1, Opacity = 0, IsTabStop = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };

        /// <summary>出している端末と、その会話（出していなければ null）。</summary>
        private TerminalView _liveView;
        private string _liveId;

        /// <summary>真ん中に、端末を出していないときの案内（会話が無いときも）。</summary>
        private readonly TextBlock _hint = new TextBlock
        {
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(32),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly DispatcherTimer _timer;

        private int _selected;
        private string _selectedId;

        public SessionSwitcherView()
        {
            Background = Brush("PageBackground");
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CardsWidth) });   // 左: カードの列
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = CenterMinWidth });   // 真ん中: 端末
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 右: 付箋の列（無ければ畳む）

            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;

            // 左: 「＋ 新しい会話」と、カードの列
            var add = new Button { Content = "＋ 新しい会話", Padding = new Thickness(12, 4, 12, 4), Focusable = false, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "新しい会話を作る（claude を起動する。話しかけると、前に出ているエディタの文書とアプリの様子を渡す）" };
            if (style != null) add.Style = style;
            add.Foreground = Brush("AccentText");
            add.Click += delegate { CreateNow(); };
            var hint = new TextBlock
            {
                Text = "押すと真ん中に大きく出す。つかんで上下に動かすと並べ替え",
                FontSize = 11,
                Foreground = Brush("TextMuted"),
                Margin = new Thickness(4, 4, 0, 8),
                TextWrapping = TextWrapping.Wrap,
            };
            var leftHead = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
            leftHead.Children.Add(add);
            leftHead.Children.Add(hint);
            _cardScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _cardList, Focusable = false };
            var left = new DockPanel { Margin = new Thickness(12, 12, 12, 12) };
            DockPanel.SetDock(leftHead, Dock.Top);
            left.Children.Add(leftHead);
            left.Children.Add(_cardScroll);
            // 何もない所を押したら、カードの列へキーボードを戻す（共通ターミナルで打ったあと、↑↓ で選べるように）
            left.Background = Brushes.Transparent;
            left.MouseLeftButtonDown += delegate { Keyboard.Focus(this); };
            SetColumn(left, 0);
            Children.Add(left);

            // 真ん中: 押したカードの会話の本物の端末（2026-12-07。利用者の希望: 端末として使いたい。選択肢を選ぶ・画像を貼るなど）
            var center = new Grid();
            _hint.Foreground = Brush("TextMuted");
            center.Children.Add(_hint);
            _liveTitle.Foreground = Brush("TextPrimary");
            var retitle = new Button { Content = "題を付け直す", Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(0, 0, 4, 0), Focusable = false, ToolTip = "今の会話の中身（最初の頼みと最近のやり取り）から、長めの題を付け直す。会話には何も足さない（会話の記録を読んで Haiku に付けさせる）。しばらくかかる" };
            var summary = new Button { Content = "要約保存", Padding = new Thickness(12, 2, 12, 2), Focusable = false, ToolTip = "この会話の要約（新しい会話への引き継ぎ）を作って、右の列（この会話の付箋）に置く。会話には何も足さない（写しを裏で開いて作らせる）。しばらくかかる" };
            var closeIt = new Button { Content = "この会話を閉じる", Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(4, 0, 0, 0), Focusable = false, ToolTip = "この会話を閉じる（中の PowerShell と Claude Code も終わる）" };
            if (style != null)
            {
                retitle.Style = style;
                summary.Style = style;
                closeIt.Style = style;
            }
            retitle.Foreground = Brush("SidebarText");
            summary.Foreground = Brush("SidebarText");
            closeIt.Foreground = Brush("SidebarText");
            summary.Click += delegate
            {
                if (_liveId != null && SaveSummary != null) SaveSummary(_liveId);
            };
            retitle.Click += delegate
            {
                if (_liveId != null && Retitle != null) Retitle(_liveId);
            };
            closeIt.Click += delegate { CloseNow(); };
            var liveHead = new DockPanel { Margin = new Thickness(4, 0, 0, 6) };
            var liveButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            liveButtons.Children.Add(retitle);
            liveButtons.Children.Add(summary);
            liveButtons.Children.Add(closeIt);
            DockPanel.SetDock(liveButtons, Dock.Right);
            liveHead.Children.Add(liveButtons);
            _liveTitle.VerticalAlignment = VerticalAlignment.Center;
            liveHead.Children.Add(_liveTitle);
            DockPanel.SetDock(liveHead, Dock.Top);
            var liveBody = new Grid();
            liveBody.Children.Add(_liveSink);
            liveBody.Children.Add(_terminals);
            _liveDock.Children.Add(liveHead);
            _liveDock.Children.Add(liveBody);
            _live.Child = _liveDock;
            _live.Background = new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x27));
            _live.BorderBrush = Brush("BorderBrushSoft");
            center.Children.Add(_live);
            SetColumn(center, 1);
            Children.Add(center);

            SizeChanged += delegate { FitSide(); };   // 右の列をウィンドウに収める
            PreviewKeyDown += OnKey;
            // カードの列で ↑↓・Enter・Esc を受けられるよう、このビューがキーボードを持てるようにする（2026-12-08 のレビュー）
            Focusable = true;
            FocusVisualStyle = null;
            KeyboardNavigation.SetIsTabStop(this, false);   // Tab の止まりにはしない（見た目が無いので、Tab で消えたように見える）
            // ウィンドウが前に出たら、キーボードを出している端末（無ければカードの列）へ渡す。キーボードを渡すのは、ウィンドウが前に出ているときだけ
            // （2026-12-08 のレビュー。前に出さずに出す道（起動のときの戻し・Claude が共通ターミナルを出すとき）で、ほかのウィンドウで打っている字を奪わないように）
            Loaded += delegate
            {
                var window = Window.GetWindow(this);
                if (window == null || ReferenceEquals(window, _hooked)) return;
                _hooked = window;
                window.Activated += delegate
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!IsVisible || !IsWindowActive()) return;
                        if (IsMouseOver && (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)) return;   // この中を押して前に出した: 押した所に任せる
                        if (_liveView != null)
                        {
                            if (!_liveView.IsKeyboardFocusWithin && !(Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase && !ReferenceEquals(Keyboard.FocusedElement, _liveSink)))
                                FocusLive();
                        }
                        else if (!IsKeyboardFocusWithin) Keyboard.Focus(this);
                    }), DispatcherPriority.Input);
                };
            };
            // 見えない欄に残った文字は捨てる（キーボードを端末へ渡す途中で打たれた分）
            _liveSink.LostKeyboardFocus += delegate { _liveSink.Clear(); };
            _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += delegate { Tick(); };
            IsVisibleChanged += delegate
            {
                if (IsVisible)
                {
                    Reload();
                    _timer.Start();
                    // 隠す前に出していた会話の端末を、そのまま出し直す（2026-12-08。利用者の判断: つまみでほかのアプリへ行って戻るたびに、カードを押し直さなくて済むように）
                    var resume = _resumeId;
                    _resumeId = null;
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!IsVisible) return;
                        var at = resume != null ? _cards.FindIndex(card => card.Info.Id == resume) : -1;
                        if (at >= 0 && _liveView == null) Open(at);   // キーボードは、ウィンドウが前に出ていれば渡る（FocusLive）。出ていなければ、前に出たときに渡す（Activated）
                        else if (_liveView == null && IsWindowActive()) Keyboard.Focus(this);
                    }), DispatcherPriority.Input);
                }
                else
                {
                    _timer.Stop();
                    _resumeId = _liveId;
                    HideLive();   // 隠したら、端末をしまう（会話は動いたまま。出し直したときに、同じ会話の端末を出す）
                }
            };
        }

        /// <summary>隠す前に出していた会話（出し直したときに、その端末を出す）。</summary>
        private string _resumeId;

        private Window _hooked;

        /// <summary>このビューのウィンドウが前に出ているか。</summary>
        private bool IsWindowActive()
        {
            var window = Window.GetWindow(this);
            return window != null && window.IsActive;
        }

        /// <summary>並べる会話を読み直す（出したとき・1秒ごと。会話が増えた・減った・並びが変わったときだけ作り直す）。</summary>
        public void Reload()
        {
            var list = List != null ? List() ?? new List<SessionCardInfo>() : new List<SessionCardInfo>();
            var same = list.Count == _cards.Count && list.Select(item => item.Id).SequenceEqual(_cards.Select(card => card.Info.Id));
            if (same)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    _cards[i].Info = list[i];
                    _cards[i].Title.Text = list[i].Title;
                    ShowFolder(_cards[i]);
                    if (_liveId != null && list[i].Id == _liveId) _liveTitle.Text = list[i].Title;   // あとから付いた題を、出している端末の見出しにも
                }
                ShowHint();
                return;
            }
            if (_dragging != null) EndDrag(false);   // つかんでいる間に会話が増えた・減った: つかむのをやめる
            var old = _cards.ToDictionary(card => card.Info.Id, card => card);
            _cards.Clear();
            _cardList.Children.Clear();
            foreach (var info in list)
            {
                Card card;
                if (old.TryGetValue(info.Id, out card))
                {
                    card.Info = info;
                    card.Title.Text = info.Title;
                }
                else card = MakeCard(info);
                ShowFolder(card);
                _cards.Add(card);
                _cardList.Children.Add(card.Frame);
            }
            if (_liveId != null && !list.Any(item => item.Id == _liveId)) HideLive();   // 出していた会話が閉じた（端末はもう外してある）
            var at = _selectedId != null ? _cards.FindIndex(card => card.Info.Id == _selectedId) : -1;
            _selected = at >= 0 ? at : Math.Min(_selected, Math.Max(0, _cards.Count - 1));
            if (_cards.Count > 0) _selectedId = _cards[_selected].Info.Id;
            Paint();
            ShowHint();
            AnnounceSelected();
            foreach (var card in _cards) Read(card);
        }

        private Card MakeCard(SessionCardInfo info)
        {
            var card = new Card { Info = info };
            // 題は切らずに折り返す（2026-12-14。利用者の希望: 長めの題を途中で切らずに）
            card.Title = new TextBlock { Text = info.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimary"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
            card.State = new TextBlock { FontSize = 11, Margin = new Thickness(8, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            card.Folder = new TextBlock { FontSize = 11, Foreground = Brush("TextMuted"), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            card.Screen = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono, BIZ UDGothic, Consolas, MS Gothic"),
                FontSize = 11,
                Foreground = Brush("TextMuted"),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0),
                Text = "（読んでいます…）",
            };
            var head = new DockPanel();

            // カードの ×: 端末を出さなくても、この会話を閉じられる（2026-12-18。利用者の希望）。確かめは「この会話を閉じる」と同じ（作業中・付箋があるときに尋ねる）
            var close = new Button
            {
                Content = "\uE711",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 9,
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                Margin = new Thickness(6, -2, -4, 0),
                Focusable = false,
                Cursor = Cursors.Arrow,
                VerticalAlignment = VerticalAlignment.Top,
                Foreground = Brush("TextMuted"),
                ToolTip = "この会話を閉じる（中の PowerShell と Claude Code も終わる。端末を出さなくても閉じられる）",
                Style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null,
            };
            close.Click += delegate
            {
                if (CloseSession == null) return;
                CloseSession(card.Info.Id);
                Reload();
            };
            DockPanel.SetDock(close, Dock.Right);
            head.Children.Add(close);
            DockPanel.SetDock(card.State, Dock.Right);
            head.Children.Add(card.State);
            head.Children.Add(card.Title);
            var stack = new StackPanel();
            stack.Children.Add(head);
            stack.Children.Add(card.Folder);
            stack.Children.Add(card.Screen);
            // 右の付箋のカードと同じ形（角の丸い板・細い線・地の色）
            card.Frame = new Border
            {
                Child = stack,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 10, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
                ToolTip = "押すと、この会話の端末を真ん中に大きく出す。つかんで上下に動かすと並べ替え",
            };
            card.Frame.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                _pressed = card;
                _pressedAt = e.GetPosition(_cardList);
                card.Frame.CaptureMouse();
            };
            card.Frame.MouseMove += (sender, e) =>
            {
                if (!ReferenceEquals(_pressed, card) || e.LeftButton != MouseButtonState.Pressed) return;
                var at = e.GetPosition(_cardList);
                if (_dragging == null)
                {
                    if (Math.Abs(at.Y - _pressedAt.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
                    StartDrag(card);
                }
                DragTo(at.Y);
            };
            card.Frame.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;
                var wasPressed = ReferenceEquals(_pressed, card);
                _pressed = null;
                if (_dragging != null)
                {
                    EndDrag(true);
                    return;
                }
                if (card.Frame.IsMouseCaptured) card.Frame.ReleaseMouseCapture();
                if (!wasPressed) return;
                var index = _cards.IndexOf(card);
                if (index >= 0) Open(index);
            };
            card.Frame.LostMouseCapture += delegate
            {
                if (ReferenceEquals(_dragging, card)) EndDrag(true);
                if (ReferenceEquals(_pressed, card)) _pressed = null;
            };
            card.Frame.MouseEnter += delegate { Paint(card); };
            card.Frame.MouseLeave += delegate { Paint(card); };
            Paint(card);
            return card;
        }

        private void ShowFolder(Card card)
        {
            var text = string.Join("　", new[] { card.Info.Where, card.Info.Folder }.Where(part => !string.IsNullOrEmpty(part)));
            card.Folder.Text = text;
            card.Folder.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- つかんで並べ替える ----

        private Card _pressed;
        private Point _pressedAt;
        private Card _dragging;
        private int _dragFrom;

        private void StartDrag(Card card)
        {
            _dragging = card;
            _dragFrom = _cards.IndexOf(card);
            card.Frame.Opacity = 0.75;
            if (!card.Frame.IsMouseCaptured) card.Frame.CaptureMouse();
        }

        /// <summary>つかんだカードを、マウスの高さの所へ動かす（ほかのカードの真ん中を越えたら入れ替える）。</summary>
        private void DragTo(double y)
        {
            var card = _dragging;
            if (card == null) return;
            var from = _cards.IndexOf(card);
            if (from < 0) return;
            var to = 0;
            for (var i = 0; i < _cards.Count; i++)
            {
                if (i == from) continue;
                var frame = _cards[i].Frame;
                var top = frame.TranslatePoint(new Point(0, 0), _cardList).Y;
                if (y > top + frame.ActualHeight / 2) to++;
            }
            if (to == from) return;
            _cards.RemoveAt(from);
            _cards.Insert(to, card);
            _cardList.Children.Remove(card.Frame);
            _cardList.Children.Insert(to, card.Frame);
            _selected = _cards.FindIndex(item => item.Info.Id == _selectedId);
            if (_selected < 0) _selected = 0;
            // 列の端へ運んだら、列をスクロールする
            var inView = card.Frame.TranslatePoint(new Point(0, 0), _cardScroll).Y;
            if (inView < 0) _cardScroll.ScrollToVerticalOffset(_cardScroll.VerticalOffset + inView);
            else if (inView + card.Frame.ActualHeight > _cardScroll.ViewportHeight) _cardScroll.ScrollToVerticalOffset(_cardScroll.VerticalOffset + inView + card.Frame.ActualHeight - _cardScroll.ViewportHeight);
        }

        /// <summary>つかむのをやめる。keep なら、動かした並びを会話の並びに書く（やめるだけなら、次の読み直しで元の並びに戻る）。</summary>
        private void EndDrag(bool keep)
        {
            var card = _dragging;
            _dragging = null;
            if (card == null) return;
            card.Frame.Opacity = 1;
            if (card.Frame.IsMouseCaptured) card.Frame.ReleaseMouseCapture();
            var to = _cards.IndexOf(card);
            if (keep && to >= 0 && to != _dragFrom && MoveSession != null) MoveSession(card.Info.Id, to);
        }

        // ---- 選ぶ・出す ----

        /// <summary>カードの色（選んでいるものは青い線と地、上にマウスがあれば少し明るく）。</summary>
        private void Paint(Card card)
        {
            var selected = ReferenceEquals(card, Current);
            card.Frame.BorderBrush = selected ? Brush("AccentBrush") : Brush("BorderBrushSoft");
            card.Frame.Background = selected ? Brush("AccentFill") : card.Frame.IsMouseOver ? Brush("HoverFill") : Brush("ChromeBackground");
        }

        private void Paint()
        {
            foreach (var card in _cards) Paint(card);
        }

        /// <summary>カードを選ぶ（端末は替えない。↑↓）。</summary>
        private void Select(int index)
        {
            if (index < 0 || index >= _cards.Count) return;
            _selected = index;
            _selectedId = _cards[index].Info.Id;
            Paint();
            ShowHint();
            AnnounceSelected();
            _cards[index].Frame.BringIntoView();
            Read(_cards[index]);
        }

        /// <summary>カードを選んで、その会話の端末を真ん中に出す。focus が false なら、キーボードはカードの列に残す（↑↓ で続けて選べるように）。</summary>
        private void Open(int index, bool focus = true)
        {
            if (index < 0 || index >= _cards.Count) return;
            Select(index);
            ShowLive(_cards[index], focus);
        }

        /// <summary>その会話の端末を一度でも出したか（出すと claude が起動する。まだなら、↑↓ で通っただけでは出さない）。</summary>
        private bool Started(Card card)
        {
            TerminalView view;
            return _owned.TryGetValue(card.Info.Id, out view) && view != null && _terminals.Children.Contains(view);
        }

        private Card Current
        {
            get { return _selected >= 0 && _selected < _cards.Count ? _cards[_selected] : null; }
        }

        /// <summary>端末を出していないときの、真ん中の案内。</summary>
        private void ShowHint()
        {
            _hint.Text = _cards.Count == 0
                ? "AI の会話はまだありません。左上の「＋ 新しい会話」で始めると、左に並びます。話しかけると、前に出ているエディタの文書と、つまみで出すアプリ（メール・カレンダーなど）の様子を Claude に渡します。"
                : "左のカードを押すと、その会話の端末をここに大きく出します（選択肢を選ぶ・画像を貼るなど、そのまま使えます）。" + (Current != null ? "\n選んでいる会話: " + Current.Info.Title + "（Enter で出す）" : string.Empty);
            _hint.Visibility = _liveView == null ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// このウィンドウの会話の端末を受け取る（会話を作った・戻したとき）。見せずに置いておき、カードを押したときに見せる。
        /// 覚えておくだけで、枠に入れるのは初めて出すとき（ShowLive）。そのときに端末の部品（WebView2）ができ、claude を起動する。
        /// </summary>
        public void Adopt(string id, TerminalView view)
        {
            if (view == null || id == null) return;
            view.Visibility = Visibility.Collapsed;
            _owned[id] = view;
            // 枠に入れるのは、初めて出すとき（ShowLive）。2026-12-08 のレビュー: 前はここで入れていて、ウィンドウを初めて出したときに、戻した全部の会話の
            // 表示の部品（WebView2 のプロセス）が一度にできた。押していない会話の分のメモリと、初めて出すときの引っかかりを減らす
        }

        /// <summary>会話を閉じる（その会話の端末を外す。片付けは持ち主の画面がする）。</summary>
        public void Remove(TerminalView view)
        {
            if (view == null) return;
            if (ReferenceEquals(view, _liveView)) HideLive();
            foreach (var pair in _owned.Where(pair => ReferenceEquals(pair.Value, view)).ToList()) _owned.Remove(pair.Key);
            _terminals.Children.Remove(view);
        }

        /// <summary>カードの会話の端末を、真ん中に出す（focus なら、キーボードも渡す）。</summary>
        private void ShowLive(Card card, bool focus = true)
        {
            if (_liveView != null && _liveId == card.Info.Id)
            {
                if (focus) FocusLive();
                return;
            }
            HideLive();
            TerminalView view;
            if (!_owned.TryGetValue(card.Info.Id, out view) || view == null)
            {
                if (Status != null) Status("この会話の端末を出せませんでした");
                return;
            }
            _liveView = view;
            _liveId = card.Info.Id;
            if (!_terminals.Children.Contains(view)) _terminals.Children.Add(view);
            view.Visibility = Visibility.Visible;
            _liveTitle.Text = card.Info.Title;
            view.FocusRequested += FocusLive;
            _live.Visibility = Visibility.Visible;
            ShowHint();
            if (focus) FocusLive();
            else if (IsWindowActive()) Keyboard.Focus(this);   // HideLive で移したキーボードを、カードの列に残す
            var changed = LiveChanged;
            if (changed != null) changed(_liveId);
        }

        /// <summary>出している端末をしまう（会話は動いたまま）。</summary>
        private void HideLive()
        {
            _live.Visibility = Visibility.Collapsed;
            var view = _liveView;
            if (view == null)
            {
                ShowHint();
                return;
            }
            view.FocusRequested -= FocusLive;
            var hadKeyboard = view.IsKeyboardFocusWithin || ReferenceEquals(Keyboard.FocusedElement, _liveSink) || _live.IsKeyboardFocusWithin;
            view.Visibility = Visibility.Collapsed;
            _liveView = null;
            _liveId = null;
            ShowHint();
            var changed = LiveChanged;
            if (changed != null) changed(null);
            // 端末にあったキーボードは、カードの列へ移す（↑↓ で選ぶ・Esc で閉じるが効くように）。端末をマウスで直接押したときは WPF の上の持ち主が変わらないことがあるので、
            // ウィンドウが前に出ていて、持ち主が共通ターミナル・文字の欄でなければ、移す
            var elsewhere = (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase && !ReferenceEquals(Keyboard.FocusedElement, _liveSink));
            if (IsVisible && IsWindowActive() && (hadKeyboard || !elsewhere)) Keyboard.Focus(this);
        }

        /// <summary>出している端末にキーボードを戻す（下の段のボタンを押したあと）。</summary>
        public void FocusLiveTerminal()
        {
            FocusLive();
        }

        /// <summary>出している端末にキーボードを渡す（いったん見えない欄を経る）。</summary>
        private void FocusLive()
        {
            if (_liveView == null) return;
            if (!IsWindowActive()) return;   // 前に出ていないウィンドウでは、キーボードを取らない（前に出たときに渡す）
            Keyboard.Focus(_liveSink);
            var view = _liveView;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (ReferenceEquals(view, _liveView)) view.FocusTerminal();
            }), DispatcherPriority.Background);
        }

        private void Tick()
        {
            // 最小化している間は読まない（見えていないので。2026-12-08 のレビュー）
            var window = Window.GetWindow(this);
            if (window != null && window.WindowState == WindowState.Minimized) return;
            if (_dragging == null) Reload();
            // 端末を出している会話のカードは、数秒に1回だけ読む（中身は真ん中に見えている）
            var skipLive = _liveId != null && ++_liveSkips % 3 != 0;
            foreach (var card in _cards)
                if (!(skipLive && card.Info.Id == _liveId)) Read(card);
        }

        private int _liveSkips;

        private async void Read(Card card)
        {
            if (card.Reading || ReadScreen == null) return;
            card.Reading = true;
            string[] lines = null;
            try
            {
                var task = ReadScreen(card.Info.Id, 30);
                // 表示が固まって答えが返らないと、このカードが二度と読まれなくなるので、5 秒で諦める（2026-12-08 のレビュー）
                if (task != null && await Task.WhenAny(task, Task.Delay(5000)) == task) lines = await task;
            }
            catch (Exception)
            {
                lines = null;
            }
            finally
            {
                card.Reading = false;
            }
            if (!_cards.Contains(card)) return;
            if (lines == null)
            {
                if (card.StateText == null) card.Screen.Text = "（まだ起動していません。押すと起動します）";
                return;
            }
            // 終わりの空でない何行か（入力の欄の枠などもそのまま）
            var shown = lines.Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line.TrimEnd()).ToList();
            var text = string.Join("\n", shown.Skip(Math.Max(0, shown.Count - PreviewLines)));
            if (card.Screen.Text != text) card.Screen.Text = text.Length > 0 ? text : "（空）";
            var state = StateOf(lines);
            if (state != card.StateText)
            {
                card.StateText = state;
                card.State.Text = state;
                card.State.Foreground = state == "許可待ち" ? Brushes.Orange : state == "考え中" ? Brush("AccentText") : Brush("TextMuted");
            }
        }

        /// <summary>画面の文字から、会話の今の様子を見当で（Claude Code の画面の決まった言い回しで見る）。</summary>
        public static string StateOf(string[] lines)
        {
            if (lines == null || lines.Length == 0) return string.Empty;
            var tail = lines.Skip(Math.Max(0, lines.Length - 14)).ToList();
            if (tail.Any(line => line.IndexOf("Do you want to", StringComparison.OrdinalIgnoreCase) >= 0
                                 || line.IndexOf("Would you like to", StringComparison.OrdinalIgnoreCase) >= 0)) return "許可待ち";
            if (tail.Any(line => line.IndexOf("esc to interrupt", StringComparison.OrdinalIgnoreCase) >= 0)) return "考え中";
            return "入力待ち";
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            // 端末にキーボードがある間のキー（Esc・↑↓・Enter も）は端末のもの（Claude Code の取り消し・選択肢を選ぶなど）
            if (_liveView != null && (_liveView.IsKeyboardFocusWithin || ReferenceEquals(Keyboard.FocusedElement, _liveSink))) return;
            // キーの出どころが端末（会話・共通ターミナル）の中なら、端末のもの（2026-12-08 のレビュー。端末をマウスで直接押したときは、WPF の上のキーボードの持ち主が変わらないことがある）
            var source = e.OriginalSource as Visual;
            if (source != null && Within(_terminals, source)) return;
            // 文字を打つ欄（プロジェクトフォルダなど）のキーは、その欄のもの。Esc だけは、端末へキーボードを戻す
            var box = Keyboard.FocusedElement as System.Windows.Controls.Primitives.TextBoxBase;
            if (box != null && !ReferenceEquals(box, _liveSink))
            {
                if (e.Key == Key.Escape && _liveView != null)
                {
                    e.Handled = true;
                    FocusLive();
                }
                return;
            }
            // 右の付箋の列の中のキーは、その列のもの
            if (_side != null && source != null && Within((Visual)_side, source)) return;
            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = true;
                    if (_dragging != null) EndDrag(false);
                    else if (CloseRequested != null) CloseRequested();
                    break;
                case Key.Up:
                case Key.Down:
                    e.Handled = true;
                    if (_cards.Count == 0) break;
                    var next = Math.Max(0, Math.Min(_cards.Count - 1, _selected + (e.Key == Key.Up ? -1 : 1)));
                    // 端末を出していれば、その端末も替える（選んでいるカードと真ん中の端末を食い違わせない。右の付箋の列・要約保存・下の段が別の会話を指さないように。
                    // 2026-12-14 の見直し）。キーボードはカードの列に残し、Enter で端末へ渡す
                    // まだ一度も出していない会話（戻した会話）は、通っただけで起動しないよう、端末をしまって選ぶだけにする（Enter・押すと起動する）
                    if (_liveView != null && Started(_cards[next])) Open(next, false);
                    else
                    {
                        HideLive();
                        Select(next);
                    }
                    break;
                case Key.Enter:
                    e.Handled = true;
                    if (Current != null) Open(_selected);
                    break;
            }
        }

        private static bool Within(Visual parent, Visual child)
        {
            return ReferenceEquals(parent, child) || parent.IsAncestorOf(child);
        }

        private void CreateNow()
        {
            if (NewSession == null) return;
            var id = NewSession();
            if (id == null) return;
            _selectedId = id;
            Reload();
            var at = _cards.FindIndex(card => card.Info.Id == id);
            if (at >= 0) Open(at);   // すぐ端末を出す（出すと claude が起動する）
            if (Status != null) Status("新しい会話を作りました（claude を起動しています）");
        }

        /// <summary>出している会話を閉じる（「この会話を閉じる」）。</summary>
        private void CloseNow()
        {
            if (_liveId == null || CloseSession == null) return;
            CloseSession(_liveId);
            Reload();
        }

        private static Brush Brush(string key)
        {
            return (Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null) ?? Brushes.Gray;
        }
    }
}
