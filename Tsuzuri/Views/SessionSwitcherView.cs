using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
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
    /// セッションの切り替え（2026-12-05。利用者の希望: 昔の Windows の 3D の Alt+Tab のように、Claude のセッションを素早く見回して、そのまま会話を続けられる画面）。
    /// このウィンドウの会話（エディタに結びつけない、つまみで出すアプリを扱うための会話。2026-12-07）を、3D のカード（中は端末の今の文字）で横に並べる。ホイール・←→ でくるくる回す（端から反対の端へ回る）。
    /// 2026-12-08 から、アプリの AI の会話は全部ここに並ぶ（エディタの AI の欄はやめた）。
    /// 端末（TerminalView）はこのウィンドウが持ち、カードを押して「確定」すると、その会話の本物の端末をカードに重ねて出す（選択肢を選ぶ・画像を貼るなど）。
    /// 端末は、初めて出したときに claude を起動する（大きさが決まらないと起動しないため。戻した会話は、カードを押すと続きから起動する）。
    /// 端末にキーボードがある間のキー（Esc・←→ も）は端末のもの。確定していないときの Esc で閉じる。
    /// 中身は端末の画像ではなく文字（terminal.html の tsuzuriScreen）を読んで描く（画像より軽い）。見えている間だけ1秒ごとに読む。
    /// </summary>
    public sealed class SessionSwitcherView : Grid
    {
        /// <summary>並べる会話（このウィンドウの会話。全部の画面の分）。</summary>
        public Func<List<SessionCardInfo>> List;
        /// <summary>会話の端末の今の文字（終わりの何行か）。読めなければ null。</summary>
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

        /// <summary>カードの文字の大きさと行の高さ（terminal.html の fontSize 15・lineHeight 1.15）。ウィンドウの大きさでは変えない（2026-12-05。利用者の希望）。</summary>
        private const double ScreenFontSize = 15;
        private const double ScreenLineHeight = 18;

        /// <summary>回しているときのカードの大きさ（画面の点。ウィンドウが小さければ縮める）。</summary>
        private const double BrowseWidth = 760;
        private const double BrowseHeight = 470;

        /// <summary>カードの中の、文字の欄のほかの高さ（上下の余白と、名前の行）。</summary>
        private const double CardChrome = 12 + 12 + 8 + 22;

        private sealed class Card
        {
            public SessionCardInfo Info;
            public Viewport2DVisual3D Visual;
            public AxisAngleRotation3D Rotation;
            public TranslateTransform3D Offset;
            public Border Frame;
            public TextBlock Title;
            public TextBlock State;
            public TextBlock Screen;
            public string Text;
            /// <summary>読んだ行（全部か終わりの何行か）。</summary>
            public string[] Lines;
            /// <summary>中身に出せる行の数（カードの高さで決まる）。</summary>
            public int VisibleLines = 20;
            public MeshGeometry3D Mesh;
            /// <summary>下から何行さかのぼって見ているか（0 なら一番下で、新しい出力に付いていく）。</summary>
            public int Scroll;
            public string StateText;
            public bool Reading;
        }

        private readonly Viewport3D _viewport = new Viewport3D { ClipToBounds = true };
        private readonly ModelVisual3D _light = new ModelVisual3D { Content = new AmbientLight(Colors.White) };
        private readonly List<Card> _cards = new List<Card>();
        private readonly TextBlock _heading = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _sub = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        /// <summary>確定したカードに重ねる、本物の端末の枠。</summary>
        private readonly Border _live = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 8),
        };
        /// <summary>このウィンドウの会話の端末（重ねて置き、確定した会話のものだけを見せる）。</summary>
        private readonly Grid _terminals = new Grid();
        private readonly Dictionary<string, TerminalView> _owned = new Dictionary<string, TerminalView>();
        private readonly TextBlock _liveTitle = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };

        /// <summary>端末にキーボードを渡す前に、いったん移す見えない欄（日本語の変換の位置がずれないように）。</summary>
        private readonly TextBox _liveSink = new TextBox { Width = 1, Height = 1, Opacity = 0, IsTabStop = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };

        /// <summary>出している端末と、その会話（出していなければ null）。</summary>
        private TerminalView _liveView;
        private string _liveId;
        private readonly TextBlock _empty = new TextBlock
        {
            Text = "AI の会話はまだありません。下の「＋ 新しい会話」で始めると、ここに並びます。話しかけると、前に出ているエディタの文書と、つまみで出すアプリ（メール・カレンダーなど）の様子を Claude に渡します。",
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(32),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        private readonly DispatcherTimer _timer;

        /// <summary>
        /// 右の共通ターミナルのタイル（2026-12-08。組み替えの 2。利用者の判断: 回すのは会話のカードだけで、共通ターミナルは右にタイル状に並べる。
        /// 1つなら右の全部、2つなら上下に2等分、3つなら3等分）。中身は MainWindow.SessionShells.cs が渡す。
        /// </summary>
        private sealed class ShellTile
        {
            public string Name;
            public TerminalView View;
            public Border Frame;
            public TextBlock Status;
            public Button Stop;
        }

        private readonly List<ShellTile> _shells = new List<ShellTile>();
        private readonly Grid _shellPanel = new Grid { Visibility = Visibility.Collapsed };
        private readonly GridSplitter _shellSplitter = new GridSplitter { Width = 4, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Visibility = Visibility.Collapsed };
        private readonly ColumnDefinition _shellColumn = new ColumnDefinition { Width = new GridLength(0) };
        private readonly ColumnDefinition _shellSplitterColumn = new ColumnDefinition { Width = new GridLength(0) };
        private double _shellWidth = 560;

        /// <summary>共通ターミナルにキーボードを渡す前に、いったん移す見えない欄（会話の端末と同じ）。</summary>
        private readonly TextBox _shellSink = new TextBox { Width = 1, Height = 1, Opacity = 0, IsTabStop = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };

        /// <summary>「＋ 共通ターミナル」を押した（作るのは MainWindow.SessionShells.cs）。</summary>
        public Action NewShell;

        /// <summary>共通ターミナルの列の幅を変えた（覚えるのは呼ぶ側）。</summary>
        public event Action<double> ShellWidthChanged;

        /// <summary>共通ターミナルの列の幅（覚えていたもの）。</summary>
        public double ShellWidth
        {
            get { return _shellWidth; }
            set
            {
                if (value >= 200) _shellWidth = value;
                ApplyShellColumn();
            }
        }

        /// <summary>
        /// 右の列の上の付箋（2026-12-08。利用者の希望: 共通ターミナルと同じ場所に、カードの形のメモを置く。文字だけ。高さは文字の分だけで、空なら1行。
        /// 足すと一番下。左の握りをつかんで上下に動かすと並び替える）。中身は StickyNotes が持ち、ここは見せるだけ（MainWindow.Stickies.cs がつなぐ）。
        /// </summary>
        private sealed class StickyCard
        {
            public int Id;
            public Border Frame;
            public TextBox Box;
            /// <summary>× の「消す?」を元に戻す。</summary>
            public Action ResetClose;
        }

        private readonly List<StickyCard> _stickies = new List<StickyCard>();
        private readonly StackPanel _stickyStack = new StackPanel();
        private readonly ScrollViewer _stickyScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Visibility = Visibility.Collapsed };
        private readonly RowDefinition _stickyRow = new RowDefinition { Height = new GridLength(0) };
        private readonly RowDefinition _shellRow = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };

        /// <summary>画面の側から付箋の文字を入れている最中（打ったことにしない）。</summary>
        private bool _stickySync;

        /// <summary>「＋ 付箋」を押した（足すのは MainWindow.Stickies.cs）。</summary>
        public Action NewSticky;

        /// <summary>付箋の文字を打った（番号・文字。改行は \n）。</summary>
        public Action<int, string> StickyEdited;

        /// <summary>付箋の × を押した。</summary>
        public Action<int> StickyRemoved;

        /// <summary>付箋を並び替えた（番号・上から何枚目か。0 が一番上）。</summary>
        public Action<int, int> StickyMoved;

        private int _selected;
        private string _selectedId;

        /// <summary>正面のカードを「確定」しているか（ホイールで中身をスクロールする）。</summary>
        private bool _confirmed;

        private readonly PerspectiveCamera _camera = new PerspectiveCamera(new Point3D(0, 0, 3.5), new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), 45);

        /// <summary>正面のカードの奥行きと、カメラからの距離。</summary>
        private const double FrontZ = 0.45;
        private const double CameraDistance = 3.0;

        /// <summary>正面のカードの面で、3D の1の長さが画面の何点か（ウィンドウの横幅で決まる）。</summary>
        private double _scale = 400;

        /// <summary>回しているときのカードの大きさと、確定したカードの大きさ（画面の点）。</summary>
        private double _browseWidth = BrowseWidth, _browseHeight = BrowseHeight, _confirmedWidth = BrowseWidth, _confirmedHeight = BrowseHeight;

        /// <summary>
        /// ウィンドウの大きさに合わせて、カードの大きさを決める（2026-12-05。利用者の希望: 文字は端末と同じ大きさで固定し、ウィンドウを大きくしても全体を拡大しない。
        /// 確定したら上下の空きを無くす）。正面のカードの面で、カードの1点が画面の1点になるようにし（文字が拡大も縮小もされない）、大きくするときはカードそのものを大きくする。
        /// 回しているときのカードは 760×470 点（ウィンドウが小さければ、横の 50%・縦の 70% まで縮める）。確定したカードは、縦はウィンドウいっぱい（上下に 8 点）、横は 82%（1300 点まで）。
        /// </summary>
        private void FitCamera()
        {
            var width = _viewport.ActualWidth;
            var height = _viewport.ActualHeight;
            if (width < 10 || height < 10) return;
            var tan = Math.Tan(_camera.FieldOfView * Math.PI / 360);   // 横の画角の半分（WPF のカメラの画角は横の角度）
            _camera.Position = new Point3D(0, 0, FrontZ + CameraDistance);
            _scale = width / (2 * CameraDistance * tan);
            _browseWidth = Math.Min(BrowseWidth, width * 0.5);
            _browseHeight = Math.Min(BrowseHeight, height * 0.7);
            _confirmedWidth = Math.Max(_browseWidth, Math.Min(1300, width * 0.82));
            _confirmedHeight = Math.Max(_browseHeight, height - 16);
        }

        /// <summary>カードの大きさを変える（画面の点。3D の面も合わせる）。中身に出せる行の数も決め直す。</summary>
        private void SetSize(Card card, double width, double height)
        {
            if (Math.Abs(card.Frame.Width - width) > 0.5 || Math.Abs(card.Frame.Height - height) > 0.5)
            {
                card.Frame.Width = width;
                card.Frame.Height = height;
            }
            var w = width / _scale / 2;
            var h = height / _scale / 2;
            card.Mesh.Positions = new Point3DCollection { new Point3D(-w, h, 0), new Point3D(-w, -h, 0), new Point3D(w, -h, 0), new Point3D(w, h, 0) };
            var lines = Math.Max(3, (int)Math.Floor((height - CardChrome) / ScreenLineHeight));
            if (lines != card.VisibleLines)
            {
                card.VisibleLines = lines;
                Render(card);
            }
        }

        /// <summary>ホイールの回した量の端数（タッチパッドの細かい量をためて、120 で1枚回す）。</summary>
        private int _wheel;

        public SessionSwitcherView()
        {
            Background = Brush("PageBackground");
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });
            ColumnDefinitions.Add(_shellSplitterColumn);
            ColumnDefinitions.Add(_shellColumn);

            _viewport.Camera = _camera;
            _viewport.SizeChanged += delegate
            {
                FitCamera();
                Layout(false);
                SizeLive();
            };
            _viewport.Children.Add(_light);
            var stage = new Grid { Background = Brushes.Transparent };
            stage.MouseWheel += (sender, e) =>
            {
                e.Handled = true;
                OnWheel(e.Delta);
            };
            // 何もない所を押したら、確定をやめる（カードを押したときはカードが受ける）
            stage.MouseLeftButtonDown += (sender, e) =>
            {
                if (!_confirmed)
                {
                    Keyboard.Focus(this);   // カードの並びへキーボードを戻す（共通ターミナルで打ったあと、←→ で回せるように）
                    return;
                }
                e.Handled = true;
                Confirm(false);
            };
            stage.Children.Add(_viewport);
            _empty.Foreground = Brush("TextMuted");
            stage.Children.Add(_empty);
            Children.Add(stage);

            // 確定したカードに重ねる、その会話の本物の端末（2026-12-07。利用者の希望: 確定したら端末として使いたい。選択肢を選ぶ・画像を貼るなど）
            _liveTitle.Foreground = Brush("TextPrimary");
            var back = new Button { Content = "カードに戻す", Padding = new Thickness(12, 2, 12, 2), Focusable = false, ToolTip = "端末をしまって、またカードを回せるようにする（会話は動いたまま。何もない所を押しても同じ）" };
            var openHere = new Button { Content = "この会話を閉じる", Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(4, 0, 0, 0), Focusable = false, ToolTip = "この会話を閉じる（中の PowerShell と Claude Code も終わる）" };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null)
            {
                back.Style = style;
                openHere.Style = style;
            }
            back.Foreground = Brush("SidebarText");
            openHere.Foreground = Brush("SidebarText");
            back.Click += delegate { Confirm(false); };
            openHere.Click += delegate { CloseNow(); };
            var liveHead = new DockPanel { Margin = new Thickness(4, 0, 0, 6) };
            var liveButtons = new StackPanel { Orientation = Orientation.Horizontal };
            liveButtons.Children.Add(back);
            liveButtons.Children.Add(openHere);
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
            _live.MouseLeftButtonDown += (sender, e) => e.Handled = true;   // 端末の枠を押しても、確定をやめない
            stage.Children.Add(_live);

            // 下: 正面の会話の名前と、「＋ 新しい会話」（送る欄は 2026-12-07 にやめた。確定すれば本物の端末で打てる。「タブを開く」も同じ日にやめた）
            _heading.Foreground = Brush("TextPrimary");
            _sub.Foreground = Brush("TextMuted");
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(_heading);
            names.Children.Add(_sub);
            // 右に「＋ 新しい会話」（2026-12-07 から、エディタの画面を選ぶ欄は無い。会話はエディタに結びつけない）
            var add = new Button { Content = "＋ 新しい会話", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "新しい会話を作る（claude を起動する。話しかけると、前に出ているエディタの文書とアプリの様子を渡す）" };
            if (style != null) add.Style = style;
            add.Foreground = Brush("AccentText");
            add.Click += delegate { CreateNow(); };
            var top = new DockPanel();
            DockPanel.SetDock(add, Dock.Right);
            top.Children.Add(add);
            top.Children.Add(names);
            var bottom = new StackPanel { Margin = new Thickness(24, 6, 24, 16) };
            bottom.Children.Add(top);
            bottom.Children.Add(new TextBlock
            {
                Text = "ホイール・←→ で回す　カードを押すと、その会話の端末をここでそのまま使える（選択肢・画像の貼り付けも）　「カードに戻す」・何もない所で戻る",
                FontSize = 11,
                Foreground = Brush("TextMuted"),
                Margin = new Thickness(0, 6, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            SetRow(bottom, 1);
            Children.Add(bottom);

            // 右の共通ターミナルのタイル（2026-12-08）。「＋ 共通ターミナル」は下の段の右に
            var addShell = new Button { Content = "＋ 共通ターミナル", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "右に共通ターミナル（利用者と Claude が一緒に使う PowerShell）を足す。T1・T2… と名前が付き、このウィンドウのどの会話からも使える（Claude は名前で選ぶ）" };
            if (style != null) addShell.Style = style;
            addShell.Foreground = Brush("AccentText");
            addShell.Click += delegate { if (NewShell != null) NewShell(); };
            DockPanel.SetDock(addShell, Dock.Right);
            top.Children.Insert(0, addShell);
            // 「＋ 付箋」（2026-12-08）。右の列の上に、文字だけのカードを足す
            var addSticky = new Button { Content = "＋ 付箋", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "右に付箋（文字だけのメモ）を1枚足す。一番下に入る。Claude に「付箋に書いておいて」と頼んでも足せる（付箋は Claude にも見えている）" };
            if (style != null) addSticky.Style = style;
            addSticky.Foreground = Brush("AccentText");
            addSticky.Click += delegate { if (NewSticky != null) NewSticky(); };
            DockPanel.SetDock(addSticky, Dock.Right);
            top.Children.Insert(0, addSticky);
            _shellSplitter.Background = Brush("BorderBrushSoft");
            _shellSplitter.DragCompleted += delegate
            {
                if (_shellColumn.ActualWidth < 200) return;
                _shellWidth = Math.Floor(_shellColumn.ActualWidth);
                var changed = ShellWidthChanged;
                if (changed != null) changed(_shellWidth);
                ApplyShellColumn();   // 狭いウィンドウで広げすぎたら、縮め直す
            };
            SetColumn(_shellSplitter, 1);
            SetRowSpan(_shellSplitter, 2);
            Children.Add(_shellSplitter);
            // 右の列: 上に付箋、下に共通ターミナル（どちらかだけなら、その全部）
            _shellPanel.Margin = new Thickness(4, 8, 8, 8);
            var right = new Grid();
            right.RowDefinitions.Add(_stickyRow);
            right.RowDefinitions.Add(_shellRow);
            _stickyScroll.Content = _stickyStack;
            _stickyScroll.Margin = new Thickness(4, 8, 8, 2);
            SetRow(_stickyScroll, 0);
            right.Children.Add(_stickyScroll);
            SetRow(_shellPanel, 1);
            right.Children.Add(_shellPanel);
            SetColumn(right, 2);
            SetRowSpan(right, 2);
            Children.Add(right);
            Children.Add(_shellSink);

            PreviewKeyDown += OnKey;
            // カードの並びで ←→・Esc を受けられるよう、このビューがキーボードを持てるようにする（2026-12-08 のレビュー。前は持てず、端末をしまうと ←→ も Esc も効かなかった）
            Focusable = true;
            FocusVisualStyle = null;
            KeyboardNavigation.SetIsTabStop(this, false);   // Tab の止まりにはしない（見た目が無いので、Tab で消えたように見える）
            // ウィンドウが前に出たら、キーボードを出している端末（無ければカードの並び）へ渡す。キーボードを渡すのは、ウィンドウが前に出ているときだけ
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
                            if (!_liveView.IsKeyboardFocusWithin && !_shells.Any(tile => tile.View.IsKeyboardFocusWithin) && !(Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase && !ReferenceEquals(Keyboard.FocusedElement, _liveSink)))
                                FocusLive();
                        }
                        else if (!IsKeyboardFocusWithin) Keyboard.Focus(this);
                    }), DispatcherPriority.Input);
                };
            };
            // 見えない欄に残った文字は捨てる（キーボードを端末へ渡す途中で打たれた分）
            _liveSink.LostKeyboardFocus += delegate { _liveSink.Clear(); };
            _shellSink.LostKeyboardFocus += delegate { _shellSink.Clear(); };
            SizeChanged += delegate { ApplyShellColumn(); };
            _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += delegate { Tick(); };
            IsVisibleChanged += delegate
            {
                HookWheel(IsVisible);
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
                        if (at >= 0 && _liveView == null)
                        {
                            if (at != _selected) Select(at);
                            Confirm(true);   // キーボードは、ウィンドウが前に出ていれば渡る（FocusLive）。出ていなければ、前に出たときに渡す（Activated）
                        }
                        else if (_liveView == null && IsWindowActive()) Keyboard.Focus(this);
                    }), DispatcherPriority.Input);
                }
                else
                {
                    _timer.Stop();
                    _resumeId = _liveId;
                    if (_confirmed) Confirm(false);   // 隠したら、端末をしまう（会話は動いたまま。出し直したときに、同じ会話の端末を出す）
                    else HideLive();
                }
            };
        }

        private HwndSource _wheelSource;

        /// <summary>
        /// ホイールは、ウィンドウに来たメッセージ（WM_MOUSEWHEEL）をそのまま受ける（2026-12-06。利用者の指摘: 確定していないとき、ホイールで回らなかった。
        /// 3D のカードの上などで WPF のイベントが舞台まで届かないことがあるため、どこの上でも同じに効くようにする）。
        /// 下の書く欄と画面の選びの上は、その部品に任せる。横のホイール（タッチパッドの横の動き）でも回す。
        /// </summary>
        private void HookWheel(bool on)
        {
            if (_wheelSource != null)
            {
                _wheelSource.RemoveHook(WheelHook);
                _wheelSource = null;
            }
            if (!on) return;
            _wheelSource = PresentationSource.FromVisual(this) as HwndSource;
            if (_wheelSource != null) _wheelSource.AddHook(WheelHook);
        }

        private IntPtr WheelHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E;
            if (msg != WM_MOUSEWHEEL && msg != WM_MOUSEHWHEEL) return IntPtr.Zero;
            if (_liveView != null) return IntPtr.Zero;   // 端末を出している間のホイールは端末のもの
            if (_shellSplitter.IsVisible && Mouse.GetPosition(_shellSplitter).X >= 0) return IntPtr.Zero;   // 右の列（仕切りから右）の上のホイールは、共通ターミナル・付箋のもの
            var delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            handled = true;
            OnWheel(msg == WM_MOUSEHWHEEL ? -delta : delta);   // 横は右へ動かすと次（縦の下へと同じ）
            return IntPtr.Zero;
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

        /// <summary>並べる会話を読み直す（出したとき・1秒ごと。タブが増えた・減ったときだけ作り直す）。</summary>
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
                    if (_liveId != null && list[i].Id == _liveId) _liveTitle.Text = list[i].Title;   // あとから付いた題を、出している端末の見出しにも
                }
                ShowHeading();
                return;
            }
            var old = _cards.ToDictionary(card => card.Info.Id, card => card);
            foreach (var card in _cards) _viewport.Children.Remove(card.Visual);
            _cards.Clear();
            foreach (var info in list)
            {
                Card card;
                if (old.TryGetValue(info.Id, out card))
                {
                    card.Info = info;
                    card.Title.Text = info.Title;
                }
                else card = MakeCard(info);
                _cards.Add(card);
                _viewport.Children.Add(card.Visual);
            }
            if (_liveId != null && !list.Any(item => item.Id == _liveId))
            {
                // 出していた会話が閉じた（端末はもう外してある）
                HideLive();
                _confirmed = false;
            }
            var at = _selectedId != null ? _cards.FindIndex(card => card.Info.Id == _selectedId) : -1;
            _selected = at >= 0 ? at : Math.Min(_selected, Math.Max(0, _cards.Count - 1));
            _empty.Visibility = _cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Layout(false);
            ShowHeading();
            foreach (var card in _cards) Read(card);
        }

        private Card MakeCard(SessionCardInfo info)
        {
            var card = new Card { Info = info };
            card.Title = new TextBlock { Text = info.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis };
            card.State = new TextBlock { FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            card.Screen = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono, BIZ UDGothic, Consolas, MS Gothic"),
                FontSize = ScreenFontSize,
                LineHeight = ScreenLineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = new SolidColorBrush(Color.FromRgb(0xDD, 0xDF, 0xE4)),
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Bottom,
                Text = "（読んでいます…）",
            };
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(card.State, Dock.Right);
            head.Children.Add(card.State);
            head.Children.Add(card.Title);
            var body = new Border { ClipToBounds = true, Child = card.Screen };
            var panel = new DockPanel();
            DockPanel.SetDock(head, Dock.Top);
            panel.Children.Add(head);
            panel.Children.Add(body);
            card.Frame = new Border
            {
                Width = _browseWidth,
                Height = _browseHeight,
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x27)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 12, 16, 12),
                Child = panel,
                Cursor = Cursors.Hand,
            };
            card.Frame.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                var index = _cards.IndexOf(card);
                if (index < 0) return;
                // 押したカードを正面に出して確定する（確定している間のホイールは、中身のスクロール）
                Select(index);
                Confirm(true);
            };

            var mesh = new MeshGeometry3D
            {
                TextureCoordinates = new PointCollection { new Point(0, 0), new Point(0, 1), new Point(1, 1), new Point(1, 0) },
                TriangleIndices = new Int32Collection { 0, 1, 2, 0, 2, 3 },
            };
            var material = new DiffuseMaterial { Brush = Brushes.White };
            Viewport2DVisual3D.SetIsVisualHostMaterial(material, true);
            card.Rotation = new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0);
            card.Offset = new TranslateTransform3D(0, 0, -3);
            var transform = new Transform3DGroup();
            transform.Children.Add(new RotateTransform3D(card.Rotation));
            transform.Children.Add(card.Offset);
            card.Visual = new Viewport2DVisual3D { Geometry = mesh, Material = material, Visual = card.Frame, Transform = transform };
            card.Mesh = mesh;
            SetSize(card, _browseWidth, _browseHeight);
            return card;
        }

        /// <summary>カードを並べる（正面は手前にまっすぐ、左右は奥へ斜めに）。animate なら動かして移す。</summary>
        private void Layout(bool animate)
        {
            var count = _cards.Count;
            var unit = _browseWidth / _scale;   // 回しているときのカードの幅（3D の長さ）
            var front = (_confirmed ? _confirmedWidth : _browseWidth) / _scale;
            for (var i = 0; i < count; i++)
            {
                var card = _cards[i];
                var d = Distance(i);
                double angle, x, z;
                if (d == 0)
                {
                    // 正面は、カードの1点が画面の1点になる面に置く（文字を拡大しない）。確定したら、カードそのものを大きくする
                    angle = 0;
                    x = 0;
                    z = FrontZ;
                    if (_confirmed) SetSize(card, _confirmedWidth, _confirmedHeight);
                    else SetSize(card, _browseWidth, _browseHeight);
                }
                else
                {
                    var side = Math.Sign(d);
                    var far = Math.Abs(d) - 1;
                    angle = -side * 62;
                    x = side * (front / 2 + unit * 0.16 + unit * 0.19 * far);
                    z = FrontZ - unit * 0.62 - unit * 0.075 * far;
                    SetSize(card, _browseWidth, _browseHeight);
                }
                // 回って反対の端へ移るカードは、正面を横切らないよう、動かさずに移す
                var jump = animate && Math.Abs(card.Offset.OffsetX - x) > unit * 0.9;
                Animate(card.Rotation, AxisAngleRotation3D.AngleProperty, angle, animate && !jump);
                Animate(card.Offset, TranslateTransform3D.OffsetXProperty, x, animate && !jump);
                Animate(card.Offset, TranslateTransform3D.OffsetZProperty, z, animate && !jump);
                // 枠は細い線だけ（2026-12-05。利用者の指摘: 正面の太い枠は要らない。正面かどうかは大きさと向きで分かる）
                card.Frame.BorderBrush = Brush("BorderBrushSoft");
                card.Frame.BorderThickness = new Thickness(1);
                card.Frame.Opacity = Math.Abs(d) > 4 ? 0 : 1;
                card.Frame.IsHitTestVisible = Math.Abs(d) <= 4;   // 見えないカードは押せないように（会話が多いとき、何もない所を押したつもりで遠い会話が出ないように）
            }
        }

        /// <summary>正面から何枚目か（輪にして近いほうへ。左は負）。</summary>
        private int Distance(int index)
        {
            var count = _cards.Count;
            var d = index - _selected;
            if (count <= 2) return d;
            d = ((d % count) + count) % count;
            if (d > count / 2) d -= count;
            return d;
        }

        private void OnWheel(int delta)
        {
            if (_confirmed)
            {
                // 確定している: そのカードの中身をスクロール（1目盛り 3 行）
                var card = Current;
                if (card == null) return;
                card.Scroll += delta > 0 ? 3 : -3;
                Render(card);
                return;
            }
            // 1回のホイールで1枚（2026-12-06。利用者の指摘: 回らない。Parallels の仮想マシンでは1目盛りが 360（3 目盛り分）で来て、120 ごとに1枚だと
            // 会話が3つのとき3枚回って元に戻っていた）。タッチパッドの細かい量だけはためて、120 になったら1枚
            _wheel += delta;
            if (Math.Abs(_wheel) < 120) return;
            var step = _wheel > 0 ? -1 : 1;
            _wheel = 0;
            Move(step);
        }

        /// <summary>確定する・やめる。確定したら、そのカードはさかのぼれる全部を読む。やめたら一番下に戻す。</summary>
        private void Confirm(bool on)
        {
            var card = Current;
            if (_confirmed == on && !on)
            {
                HideLive();
                return;
            }
            _confirmed = on && card != null;
            if (card != null && !_confirmed)
            {
                card.Scroll = 0;
                Render(card);
            }
            if (_confirmed) ShowLive(card);
            else HideLive();
            Layout(true);
            ShowHeading();
            if (card != null && _liveView == null) Read(card);
        }

        /// <summary>
        /// このウィンドウの会話の端末を受け取る（会話を作った・戻したとき）。見せずに置いておき、確定したときに見せる。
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
            if (ReferenceEquals(view, _liveView))
            {
                HideLive();
                _confirmed = false;
                Layout(true);
                ShowHeading();
            }
            foreach (var pair in _owned.Where(pair => ReferenceEquals(pair.Value, view)).ToList()) _owned.Remove(pair.Key);
            _terminals.Children.Remove(view);
        }

        /// <summary>確定したカードの会話の端末を、カードに重ねて出す（無ければ、今までどおりカードの文字をスクロールする）。</summary>
        private void ShowLive(Card card)
        {
            if (_liveView != null && _liveId == card.Info.Id) return;
            HideLive();
            TerminalView view;
            if (!_owned.TryGetValue(card.Info.Id, out view) || view == null)
            {
                if (Status != null) Status("この会話の端末を出せませんでした（カードの文字をスクロールして見られます）");
                return;
            }
            _liveView = view;
            _liveId = card.Info.Id;
            if (!_terminals.Children.Contains(view)) _terminals.Children.Add(view);
            view.Visibility = Visibility.Visible;
            _liveTitle.Text = card.Info.Title;
            view.FocusRequested += FocusLive;
            SizeLive();
            _live.Visibility = Visibility.Visible;
            FocusLive();
            var changed = LiveChanged;
            if (changed != null) changed(_liveId);
        }

        /// <summary>出している端末をしまう（会話は動いたまま）。</summary>
        private void HideLive()
        {
            _live.Visibility = Visibility.Collapsed;
            var view = _liveView;
            if (view == null) return;
            view.FocusRequested -= FocusLive;
            var hadKeyboard = view.IsKeyboardFocusWithin || ReferenceEquals(Keyboard.FocusedElement, _liveSink) || _live.IsKeyboardFocusWithin;
            view.Visibility = Visibility.Collapsed;
            _liveView = null;
            _liveId = null;
            var changed = LiveChanged;
            if (changed != null) changed(null);
            // 端末にあったキーボードは、カードの並びへ移す（←→ で回す・Esc で閉じるが効くように）。端末をマウスで直接押したときは WPF の上の持ち主が変わらないことがあるので、
            // ウィンドウが前に出ていて、持ち主が共通ターミナル・文字の欄でなければ、移す
            var elsewhere = _shells.Any(tile => tile.View.IsKeyboardFocusWithin) || ReferenceEquals(Keyboard.FocusedElement, _shellSink)
                            || (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase && !ReferenceEquals(Keyboard.FocusedElement, _liveSink));
            if (IsVisible && IsWindowActive() && (hadKeyboard || !elsewhere)) Keyboard.Focus(this);
        }

        /// <summary>出している端末にキーボードを戻す（下の段のボタンを押したあと）。</summary>
        public void FocusLiveTerminal()
        {
            FocusLive();
        }

        /// <summary>端末の枠の大きさ（確定したカードと同じ）。</summary>
        private void SizeLive()
        {
            _live.Width = _confirmedWidth;
            _live.Height = _confirmedHeight;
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

        private static void Animate(Animatable target, DependencyProperty property, double to, bool animate)
        {
            if (!animate)
            {
                target.BeginAnimation(property, null);
                target.SetValue(property, to);
                return;
            }
            target.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        private void Move(int step)
        {
            if (_cards.Count == 0) return;
            if (_confirmed) Confirm(false);
            Select(((_selected + step) % _cards.Count + _cards.Count) % _cards.Count);   // 端から反対の端へ回る
        }

        private void Select(int index)
        {
            if (index == _selected || index < 0 || index >= _cards.Count) return;
            var old = Current;
            if (_confirmed) _confirmed = false;
            HideLive();
            if (old != null && old.Scroll != 0)
            {
                old.Scroll = 0;
                Render(old);
            }
            _selected = index;
            _selectedId = _cards[index].Info.Id;
            Layout(true);
            ShowHeading();
            Read(_cards[index]);
        }

        private Card Current
        {
            get { return _selected >= 0 && _selected < _cards.Count ? _cards[_selected] : null; }
        }

        private void ShowHeading()
        {
            var card = Current;
            if (card == null)
            {
                _heading.Text = "会話がありません";
                _sub.Text = string.Empty;
                return;
            }
            _selectedId = card.Info.Id;
            _heading.Text = card.Info.Title + (string.IsNullOrEmpty(card.StateText) ? string.Empty : "　— " + card.StateText) + (_confirmed ? (_liveView != null ? "　（確定。この会話の端末をそのまま使えます）" : "　（確定。ホイールで中身をスクロール）") : string.Empty);
            _sub.Text = string.Join("　", new[] { card.Info.Where, card.Info.Folder }.Where(part => !string.IsNullOrEmpty(part)));
        }

        private void Tick()
        {
            // 最小化している間は読まない（見えていないので。2026-12-08 のレビュー）
            var window = Window.GetWindow(this);
            if (window != null && window.WindowState == WindowState.Minimized) return;
            Reload();
            // 正面と両隣は毎秒、ほかは数秒に1回で足りるが、数が少ないので見えているものは全部読む
            // （端末を出している間、その下に隠れている正面のカードは読まない。様子は下の行に出すので、数秒に1回だけ読む）
            var skipFront = _liveView != null && ++_frontSkips % 3 != 0;
            for (var i = 0; i < _cards.Count; i++)
                if (Math.Abs(Distance(i)) <= 4 && !(skipFront && i == _selected)) Read(_cards[i]);
        }

        private int _frontSkips;

        private async void Read(Card card)
        {
            if (card.Reading || ReadScreen == null) return;
            card.Reading = true;
            string[] lines = null;
            try
            {
                var task = ReadScreen(card.Info.Id, ReferenceEquals(card, Current) && _confirmed && _liveView == null ? 0 : 60);
                // 表示が固まって答えが返らないと、このカードが二度と読まれなくなるので、5 秒で諦める（2026-12-08 のレビュー）
                if (task != null && await System.Threading.Tasks.Task.WhenAny(task, System.Threading.Tasks.Task.Delay(5000)) == task) lines = await task;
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
                if (card.Text == null) card.Screen.Text = "（まだ起動していません。カードを押すと起動します）";
                return;
            }
            // さかのぼって見ている間に新しい出力が来たら、見ている所を動かさない（足された行の分だけさかのぼる量を増やす）
            if (card.Scroll > 0 && card.Lines != null && lines.Length > card.Lines.Length && ReferenceEquals(card, Current) && _confirmed)
                card.Scroll += lines.Length - card.Lines.Length;
            card.Lines = lines;
            Render(card);
            var state = StateOf(lines);
            if (state != card.StateText)
            {
                card.StateText = state;
                card.State.Text = state;
                card.State.Foreground = state == "許可待ち" ? Brushes.Orange : state == "考え中" ? Brush("AccentText") : Brush("TextMuted");
                if (ReferenceEquals(card, Current)) ShowHeading();
            }
        }

        /// <summary>カードの中身を描く（下から Scroll 行さかのぼった所までの、カードに出せるだけの行）。</summary>
        private void Render(Card card)
        {
            var lines = card.Lines;
            if (lines == null) return;
            var shown = Math.Max(1, card.VisibleLines - (card.Scroll > 0 ? 1 : 0));   // さかのぼっている間は、終わりの1行に知らせを出す
            var max = Math.Max(0, lines.Length - shown);
            card.Scroll = Math.Max(0, Math.Min(card.Scroll, max));
            var end = lines.Length - card.Scroll;
            var text = string.Join("\n", lines.Skip(Math.Max(0, end - shown)).Take(Math.Min(shown, end)));
            if (card.Scroll > 0) text += "\n―― " + card.Scroll + " 行さかのぼって見ています（ホイールを下へで戻る） ――";
            if (text != card.Text)
            {
                card.Text = text;
                card.Screen.Text = text.Length > 0 ? text : "（空）";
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
            // 端末にキーボードがある間のキー（Esc・←→・Enter も）は端末のもの（Claude Code の取り消し・選択肢を選ぶなど）
            if (_liveView != null && (_liveView.IsKeyboardFocusWithin || ReferenceEquals(Keyboard.FocusedElement, _liveSink))) return;
            if (ReferenceEquals(Keyboard.FocusedElement, _shellSink) || _shells.Any(tile => tile.View.IsKeyboardFocusWithin)) return;   // 共通ターミナルのキーも
            // キーの出どころが端末（会話・共通ターミナル）の中なら、端末のもの（2026-12-08 のレビュー。端末をマウスで直接押したときは、WPF の上のキーボードの持ち主が変わらないことがあり、
            // 上の確かめだけでは、端末から回ってきた Esc・←→ をここで取っていた。前の AI の欄は出どころも見ていた）
            var source = e.OriginalSource as Visual;
            if (source != null && (Within(_terminals, source) || Within(_shellPanel, source))) return;
            // 文字を打つ欄（プロジェクトフォルダなど）のキーは、その欄のもの。Esc だけは、端末へキーボードを戻す
            var box = Keyboard.FocusedElement as System.Windows.Controls.Primitives.TextBoxBase;
            if (box != null && !ReferenceEquals(box, _liveSink) && !ReferenceEquals(box, _shellSink))
            {
                if (e.Key == Key.Escape && _liveView != null)
                {
                    e.Handled = true;
                    FocusLive();
                }
                return;
            }
            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = true;
                    if (_confirmed) Confirm(false);   // 確定していれば、まず確定をやめる
                    else if (CloseRequested != null) CloseRequested();
                    break;
                case Key.Left:
                case Key.Right:
                    e.Handled = true;
                    Move(e.Key == Key.Left ? -1 : 1);
                    break;
            }
        }

        private static bool Within(Visual parent, Visual child)
        {
            return ReferenceEquals(parent, child) || parent.IsAncestorOf(child);
        }

        /// <summary>共通ターミナルを右に足す（作った・出したとき）。名前の順に並べる。</summary>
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
            // 残りの行があるときだけ出す「止める」（2026-12-08 のレビュー。キーボードはふつう会話の端末にあり、そこで Esc を押しても、ここへ送るのは止まらないため）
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
                Margin = new Thickness(0, 0, 0, 6),
            };
            var tile = new ShellTile { Name = name, View = view, Frame = frame, Status = status, Stop = halt };
            view.FocusRequested += () => FocusShell(view);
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
            Keyboard.Focus(_shellSink);
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_shells.Any(each => ReferenceEquals(each.View, view))) view.FocusTerminal();
            }), DispatcherPriority.Background);
        }

        /// <summary>タイルを並べ直す（同じ高さで上から。1つなら全部）。無ければ列ごと畳む。</summary>
        private void LayoutShells()
        {
            _shellPanel.Children.Clear();
            _shellPanel.RowDefinitions.Clear();
            for (var i = 0; i < _shells.Count; i++)
            {
                _shellPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                SetRow(_shells[i].Frame, i);
                _shellPanel.Children.Add(_shells[i].Frame);
            }
            ApplyShellColumn();
        }

        private void ApplyShellColumn()
        {
            var shells = _shells.Count > 0;
            var notes = _stickies.Count > 0;
            var shown = shells || notes;
            _shellPanel.Visibility = shells ? Visibility.Visible : Visibility.Collapsed;
            _stickyScroll.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
            // 付箋だけなら列の全部、共通ターミナルもあれば、付箋は文字の分だけ（列の高さの半分まで。超えたらスクロール）で、残りが共通ターミナル
            _stickyRow.Height = !notes ? new GridLength(0) : shells ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            _shellRow.Height = shells ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            _stickyScroll.MaxHeight = notes && shells ? Math.Max(80, ActualHeight * 0.5) : double.PositiveInfinity;
            _shellSplitter.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            _shellSplitterColumn.Width = new GridLength(shown ? 4 : 0);
            // ウィンドウが狭いときは、左（会話のカード。最小 360）を残して縮める（覚えた幅は変えない。2026-12-08 のレビュー: 前は右にはみ出して切れた）
            var room = ActualWidth > 0 ? Math.Max(200, ActualWidth - 364) : _shellWidth;
            _shellColumn.Width = new GridLength(shown ? Math.Min(_shellWidth, room) : 0);
            _shellColumn.MinWidth = shown ? 200 : 0;
        }

        /// <summary>付箋の紙と字の色（黄色い紙に濃い字）。</summary>
        private static readonly Brush StickyPaper = Frozen(Color.FromRgb(0xF4, 0xE5, 0x9A)), StickyInk = Frozen(Color.FromRgb(0x2A, 0x26, 0x14)), StickyFaint = Frozen(Color.FromRgb(0x8C, 0x7F, 0x45)), StickyDanger = Frozen(Color.FromRgb(0xB0, 0x2A, 0x1E));

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        /// <summary>付箋を、渡した並び（番号と文字。上から）に合わせる。今あるカードは使い回す（打っている最中のカーソルを残す）。</summary>
        public void SetStickies(IList<KeyValuePair<int, string>> notes)
        {
            _stickySync = true;
            try
            {
                var ordered = new List<StickyCard>();
                foreach (var note in notes)
                {
                    var card = _stickies.FirstOrDefault(each => each.Id == note.Key) ?? MakeSticky(note.Key);
                    if (StickyNotes.Normalize(card.Box.Text) != note.Value)
                    {
                        card.Box.Text = note.Value;
                        card.ResetClose();   // 「消す?」のまま中身が替わったら、確かめ直す（見ていない中身を2度目で消さない）
                    }
                    ordered.Add(card);
                }
                _stickies.Clear();
                _stickies.AddRange(ordered);
                // 違う所だけ当てる（全部を外して付け直すと、打っている・変換している最中の付箋からキーボードが外れる。足すだけなら、今あるカードには触らない）
                for (var i = _stickyStack.Children.Count - 1; i >= 0; i--)
                    if (!ordered.Any(card => ReferenceEquals(card.Frame, _stickyStack.Children[i]))) _stickyStack.Children.RemoveAt(i);
                for (var i = 0; i < ordered.Count; i++)
                {
                    var frame = ordered[i].Frame;
                    // 順が違う: そこへ来るべきカードを差し込む（新しいカードは足すだけ）。来るべきカードがキーボードを持っているときは、それを動かさず、
                    // 手前にいるカードのほうを後ろへ送る（打っている・変換している最中のカードを外さない）
                    while (i < _stickyStack.Children.Count && !ReferenceEquals(_stickyStack.Children[i], frame))
                    {
                        if (!ordered[i].Box.IsKeyboardFocusWithin || !_stickyStack.Children.Contains(frame)) break;
                        var ahead = _stickyStack.Children[i];
                        _stickyStack.Children.RemoveAt(i);
                        _stickyStack.Children.Add(ahead);
                    }
                    if (i < _stickyStack.Children.Count && ReferenceEquals(_stickyStack.Children[i], frame)) continue;
                    if (_stickyStack.Children.Contains(frame)) _stickyStack.Children.Remove(frame);
                    _stickyStack.Children.Insert(i, frame);
                }
            }
            finally
            {
                _stickySync = false;
            }
            ApplyShellColumn();
        }

        /// <summary>その付箋にキーボードを渡し、見える所までスクロールする（「＋ 付箋」で足したとき）。</summary>
        public void FocusSticky(int id)
        {
            var card = _stickies.FirstOrDefault(each => each.Id == id);
            if (card == null) return;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!_stickies.Contains(card)) return;
                card.Frame.BringIntoView();
                Keyboard.Focus(card.Box);
                card.Box.CaretIndex = card.Box.Text.Length;
            }), DispatcherPriority.Input);
        }

        private StickyCard MakeSticky(int id)
        {
            var box = new TextBox
            {
                AcceptsReturn = true,
                AcceptsTab = false,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = StickyInk,
                CaretBrush = StickyInk,
                FontSize = 13,
                Padding = new Thickness(0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalAlignment = VerticalAlignment.Center,
            };
            box.TextChanged += delegate
            {
                if (_stickySync) return;
                var edited = StickyEdited;
                if (edited != null) edited(id, StickyNotes.Normalize(box.Text));
            };
            var grip = new Border
            {
                Width = 16,
                Background = Brushes.Transparent,
                Cursor = Cursors.SizeNS,
                ToolTip = "つかんで上下に動かすと、並び替える",
                Child = new TextBlock { Text = "⋮", FontSize = 14, Foreground = StickyFaint, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top },
            };
            var close = new TextBlock
            {
                Text = "×",
                FontSize = 14,
                Width = 18,
                TextAlignment = TextAlignment.Center,
                Foreground = StickyFaint,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Top,
                ToolTip = "この付箋を消す（中身があれば、もう一度押して消す。消したものは戻せない）",
                Opacity = 0,
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(grip);
            SetColumn(box, 1);
            grid.Children.Add(box);
            SetColumn(close, 2);
            grid.Children.Add(close);
            var frame = new Border
            {
                Child = grid,
                CornerRadius = new CornerRadius(4),
                Background = StickyPaper,
                Padding = new Thickness(2, 7, 2, 7),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var card = new StickyCard { Id = id, Frame = frame, Box = box, ResetClose = delegate { } };
            // × は、中身のある付箋では2度押しで消す（1度目で「消す?」に変わる。握りや字のすぐ横なので、押し間違いで消さない。消したものは戻せない）
            var asking = false;
            Action reset = delegate
            {
                asking = false;
                close.Text = "×";
                close.Width = 18;
                close.FontSize = 14;
                close.Foreground = StickyFaint;
                close.FontWeight = FontWeights.Normal;
            };
            card.ResetClose = reset;
            frame.MouseEnter += delegate { close.Opacity = 1; };
            frame.MouseLeave += delegate
            {
                close.Opacity = 0;
                reset();
            };
            // 紙の余白を押しても、字を打てるように
            frame.MouseLeftButtonDown += (sender, e) =>
            {
                if (e.Handled) return;
                Keyboard.Focus(box);
                e.Handled = true;
            };
            close.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (!asking && box.Text.Trim().Length > 0)
                {
                    asking = true;
                    close.Text = "消す?";
                    close.Width = double.NaN;
                    close.FontSize = 12;
                    close.Foreground = StickyDanger;
                    close.FontWeight = FontWeights.SemiBold;
                    return;
                }
                var removed = StickyRemoved;
                if (removed != null) removed(id);
            };
            HookStickyDrag(card, grip);
            return card;
        }

        /// <summary>握りをつかんで上下に動かすと、放した所へ並び替える（動かしている間は、そのカードが付いてくる）。</summary>
        private void HookStickyDrag(StickyCard card, Border grip)
        {
            var dragging = false;
            var startY = 0.0;
            var shift = new TranslateTransform();
            Action<bool> finish = commit =>
            {
                if (!dragging) return;
                dragging = false;
                grip.ReleaseMouseCapture();
                var moved = shift.Y;
                card.Frame.RenderTransform = null;
                card.Frame.Opacity = 1;
                Panel.SetZIndex(card.Frame, 0);
                if (!commit || Math.Abs(moved) < 4) return;
                // 放した所: 動かしたカードの真ん中より上に真ん中があるほかのカードの数が、新しい順番
                var from = _stickies.IndexOf(card);
                if (from < 0) return;
                var middle = card.Frame.TranslatePoint(new Point(0, card.Frame.ActualHeight / 2), _stickyStack).Y + moved;
                var index = _stickies.Count(each => !ReferenceEquals(each, card) && each.Frame.TranslatePoint(new Point(0, each.Frame.ActualHeight / 2), _stickyStack).Y < middle);
                if (index == from) return;
                var done = StickyMoved;
                if (done != null) done(card.Id, index);
            };
            grip.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (!grip.CaptureMouse()) return;
                dragging = true;
                startY = e.GetPosition(_stickyStack).Y;
                shift.Y = 0;
                card.Frame.RenderTransform = shift;
                card.Frame.Opacity = 0.85;
                Panel.SetZIndex(card.Frame, 1);
            };
            grip.MouseMove += (sender, e) =>
            {
                if (dragging) shift.Y = e.GetPosition(_stickyStack).Y - startY;
            };
            grip.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;
                finish(true);
            };
            grip.LostMouseCapture += delegate { finish(false); };
        }

        private void CreateNow()
        {
            if (NewSession == null) return;
            var id = NewSession();
            if (id == null) return;
            _selectedId = id;
            _confirmed = false;
            Reload();
            var at = _cards.FindIndex(card => card.Info.Id == id);
            if (at >= 0 && at != _selected) Select(at);
            Confirm(true);   // すぐ端末を出す（出すと claude が起動する）
            if (Status != null) Status("新しい会話を作りました（claude を起動しています）");
        }

        /// <summary>出している会話を閉じる（「この会話を閉じる」）。</summary>
        private void CloseNow()
        {
            var card = Current;
            if (card == null || CloseSession == null) return;
            CloseSession(card.Info.Id);
            Reload();
        }

        private static Brush Brush(string key)
        {
            return (Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null) ?? Brushes.Gray;
        }
    }
}
