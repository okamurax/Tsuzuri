using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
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
    /// <summary>セッションの切り替えに並べる会話1つ（AI の欄の会話のタブ1つ）。</summary>
    public sealed class SessionCardInfo
    {
        /// <summary>タブを見分ける番号（AiTab.Id）。</summary>
        public string Id;
        /// <summary>「#1  題」。</summary>
        public string Title;
        /// <summary>作業しているフォルダ（無ければ空）。</summary>
        public string Folder;
        /// <summary>どの画面のタブか（「画面 2」など。画面が1つなら空）。</summary>
        public string Where;
    }

    /// <summary>
    /// セッションの切り替え（2026-12-05。利用者の希望: 昔の Windows の 3D の Alt+Tab のように、Claude のセッションを素早く見回して、そのまま会話を続けられる画面）。
    /// AI の欄の会話のタブを、3D のカード（中は端末の今の文字）で横に並べ、正面のカードの会話へ、下の欄から切り替えずに送れる。
    /// ホイール・←→ でくるくる回す（端から反対の端へ回る）。カードを押すと、それを正面に出して「確定」し、確定している間のホイールは、そのカードの中身
    /// （端末の文字）を AI の欄の端末と同じにスクロールする（2026-12-05。利用者の希望）。Esc・何もない所を押す・←→ で確定をやめ、また回せる。
    /// Enter で送る（空なら、その会話のタブを開く）。確定していないときの Esc で閉じる。
    /// 中身は端末の画像ではなく文字（terminal.html の tsuzuriScreen）を読んで描く（隠れているタブも今の中身が出る。画像より軽い）。見えている間だけ1秒ごとに読む。
    /// </summary>
    public sealed class SessionSwitcherView : Grid
    {
        /// <summary>並べる会話（全部の画面の AI の欄のタブ）。</summary>
        public Func<List<SessionCardInfo>> List;
        /// <summary>会話の端末の今の文字（終わりの何行か）。読めなければ null。</summary>
        /// <summary>会話の端末の今の文字。2つ目は終わりの何行か（0 なら、さかのぼれる全部）。</summary>
        public Func<string, int, Task<string[]>> ReadScreen;
        /// <summary>会話に送る（打って Enter と同じ）。送れたら true。</summary>
        public Func<string, string, bool> Send;
        /// <summary>その会話のタブを、エディタの AI の欄で開く。</summary>
        public Action<string> OpenTab;
        /// <summary>閉じてほしい（Esc・タブを開いたあと）。</summary>
        public Action CloseRequested;
        /// <summary>下の知らせの行へ。</summary>
        public Action<string> Status;
        /// <summary>新しい会話を作れるエディタの画面（キーと、出す名前）。2つ以上なら、どこに作るかを選ぶ欄を出す（2026-12-05）。</summary>
        public Func<List<KeyValuePair<string, string>>> Screens;
        /// <summary>初めに選んでおく画面（最後に使ったエディタの画面）のキー。</summary>
        public Func<string> DefaultScreen;
        /// <summary>その画面の AI の欄に新しい会話のタブを作る。作ったタブの番号（作らなかったら null）。</summary>
        public Func<string, string> NewSession;

        /// <summary>カードの文字の大きさと行の高さ（AI の欄の端末と同じ。terminal.html の fontSize 15・lineHeight 1.15）。ウィンドウの大きさでは変えない（2026-12-05。利用者の希望）。</summary>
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
        private readonly TextBox _input = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 34,
            MaxHeight = 120,
            FontSize = 13,
            Padding = new Thickness(8, 6, 8, 6),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        private readonly TextBlock _empty = new TextBlock
        {
            Text = "AI の会話のタブがありません。エディタの AI の欄の「＋」で会話を始めると、ここに並びます。",
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(32),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        private readonly DispatcherTimer _timer;
        private readonly StarField _stars = new StarField();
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
        /// ウィンドウの大きさに合わせて、カードの大きさを決める（2026-12-05。利用者の希望: 文字は AI の欄の端末と同じ大きさで固定し、ウィンドウを大きくしても全体を拡大しない。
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

            _viewport.Camera = _camera;
            _viewport.SizeChanged += delegate
            {
                FitCamera();
                Layout(false);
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
                if (!_confirmed) return;
                e.Handled = true;
                Confirm(false);
            };
            stage.Children.Add(_stars);   // 後ろの星（2026-12-05。利用者の希望: 小さな星のような光がいつも動いて、進んでいるように）
            stage.Children.Add(_viewport);
            _empty.Foreground = Brush("TextMuted");
            stage.Children.Add(_empty);
            Children.Add(stage);

            // 下: 正面の会話の名前と、送る欄
            _heading.Foreground = Brush("TextPrimary");
            _sub.Foreground = Brush("TextMuted");
            _input.Background = Brush("SidebarBackground");
            _input.Foreground = Brush("TextPrimary");
            _input.CaretBrush = Brush("TextPrimary");
            _input.BorderBrush = Brush("BorderBrushSoft");
            var send = new Button { Content = "送る", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0), Focusable = false, ToolTip = "正面の会話に送る（Enter。改行は Shift+Enter）" };
            var open = new Button { Content = "タブを開く", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(4, 0, 0, 0), Focusable = false, ToolTip = "正面の会話のタブを、エディタの AI の欄で開く（欄が空のときの Enter）" };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null)
            {
                send.Style = style;
                open.Style = style;
            }
            send.Foreground = Brush("AccentText");
            open.Foreground = Brush("SidebarText");
            send.Click += delegate { SendNow(); };
            open.Click += delegate { OpenNow(); };
            var names = new StackPanel();
            names.Children.Add(_heading);
            names.Children.Add(_sub);
            // 右に「＋ 新しい会話」と、どの画面に作るか（画面が2つ以上のときだけ）。2026-12-05。利用者の判断: 最後に使ったエディタの画面の AI の欄のタブにする
            var add = new Button { Content = "＋ 新しい会話", Padding = new Thickness(12, 4, 12, 4), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "選んだエディタの画面の AI の欄に、新しい会話のタブを作る（AI の欄を閉じていれば開く）" };
            if (style != null) add.Style = style;
            add.Foreground = Brush("AccentText");
            add.Click += delegate { CreateNow(); };
            _screen.VerticalAlignment = VerticalAlignment.Center;
            _screen.Margin = new Thickness(12, 0, 0, 0);
            _screen.MinWidth = 180;
            _screen.MaxWidth = 320;
            _screen.Focusable = false;
            _screen.ToolTip = "新しい会話を作るエディタの画面";
            var dark = Application.Current != null ? Application.Current.TryFindResource("DarkComboBox") as Style : null;   // ほかの選ぶ欄と同じ暗い配色
            if (dark != null) _screen.Style = dark;
            _screen.DropDownOpened += delegate { FillScreens(false); };
            // 上の段と下の段の右の端をそろえる（2026-12-05。利用者の指摘: 右側のずれが気持ち悪い）。列は 送る欄・「送る」・「タブを開く」の3つで、
            // 画面を選ぶ欄は送る欄と同じ列の右に（右の端が送る欄とそろう）、「＋ 新しい会話」は「送る」「タブを開く」の2列の右に（右の端が「タブを開く」とそろう）
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var top = new DockPanel();
            DockPanel.SetDock(_screen, Dock.Right);
            top.Children.Add(_screen);
            top.Children.Add(names);
            grid.Children.Add(top);
            add.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(add, 1);
            Grid.SetColumnSpan(add, 2);
            grid.Children.Add(add);
            Grid.SetRow(_input, 2);
            Grid.SetRow(send, 2);
            Grid.SetColumn(send, 1);
            Grid.SetRow(open, 2);
            Grid.SetColumn(open, 2);
            send.VerticalAlignment = VerticalAlignment.Center;
            open.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(_input);
            grid.Children.Add(send);
            grid.Children.Add(open);
            var bottom = new StackPanel { Margin = new Thickness(24, 6, 24, 16) };
            bottom.Children.Add(grid);
            bottom.Children.Add(new TextBlock
            {
                Text = "ホイール・←→ で回す　カードを押すと確定（ホイールで中身をスクロール。Esc・何もない所で戻る）　Enter で送る（空なら、その会話のタブを開く）　Shift+Enter で改行",
                FontSize = 11,
                Foreground = Brush("TextMuted"),
                Margin = new Thickness(0, 6, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            SetRow(bottom, 1);
            Children.Add(bottom);

            PreviewKeyDown += OnKey;
            _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += delegate { Tick(); };
            IsVisibleChanged += delegate
            {
                _stars.Running = IsVisible;
                HookWheel(IsVisible);
                if (IsVisible)
                {
                    FillScreens(true);
                    Reload();
                    _timer.Start();
                    Dispatcher.BeginInvoke(new Action(() => _input.Focus()), DispatcherPriority.Input);
                }
                else _timer.Stop();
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
            if (_mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
            if (!on) return;
            _wheelSource = PresentationSource.FromVisual(this) as HwndSource;
            if (_wheelSource != null) _wheelSource.AddHook(WheelHook);
            // OS に来たホイールを、どのウィンドウに送られるかの前に受ける（2026-12-06。利用者の指摘: 新しい会話を作ると、ホイールが効かなくなった。
            // 作った会話の端末（WebView2）がキーボードを持っていくと、ホイールがこのウィンドウに来なくなるため）。
            // マウスの下の一番上のウィンドウがこのウィンドウのときだけ受けて、ほかへは送らない。ほかのときは、そのまま OS に任せる
            if (_mouseProc == null) _mouseProc = MouseHook;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
        }

        private const int WH_MOUSE_LL = 14;
        private IntPtr _mouseHook;
        private LowLevelMouseProc _mouseProc;   // 呼ばれている間に片付けられないよう、持っておく

        private delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseHookData
        {
            public int X;
            public int Y;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int id, LowLevelMouseProc proc, IntPtr module, uint thread);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativePoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        private IntPtr MouseHook(int code, IntPtr message, IntPtr data)
        {
            const int WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E;
            var msg = message.ToInt32();
            if (code >= 0 && (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL) && _wheelSource != null && IsVisible)
            {
                try
                {
                    var info = (MouseHookData)Marshal.PtrToStructure(data, typeof(MouseHookData));
                    var under = GetAncestor(WindowFromPoint(new NativePoint { X = info.X, Y = info.Y }), 2);   // GA_ROOT
                    if (under == _wheelSource.Handle && !Over(_input, info.X, info.Y) && !Over(_screen, info.X, info.Y) && !_screen.IsDropDownOpen)
                    {
                        var delta = (short)((info.MouseData >> 16) & 0xFFFF);
                        var value = msg == WM_MOUSEHWHEEL ? -delta : delta;   // 横は右へ動かすと次（縦の下へと同じ）
                        Dispatcher.BeginInvoke(new Action(() => OnWheel(value)));   // フックはすぐ返す（遅いと OS に外される）
                        return new IntPtr(1);
                    }
                }
                catch (Exception)
                {
                    // 読めなければ OS に任せる
                }
            }
            return CallNextHookEx(_mouseHook, code, message, data);
        }

        /// <summary>画面の点（物理の画素）が、その部品の上か。</summary>
        private static bool Over(FrameworkElement element, int x, int y)
        {
            if (element == null || !element.IsVisible || PresentationSource.FromVisual(element) == null) return false;
            var point = element.PointFromScreen(new Point(x, y));
            return point.X >= 0 && point.Y >= 0 && point.X < element.ActualWidth && point.Y < element.ActualHeight;
        }

        private IntPtr WheelHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E;
            if (msg != WM_MOUSEWHEEL && msg != WM_MOUSEHWHEEL) return IntPtr.Zero;
            if (_input.IsMouseOver || _screen.IsMouseOver || _screen.IsDropDownOpen) return IntPtr.Zero;
            var delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            handled = true;
            OnWheel(msg == WM_MOUSEHWHEEL ? -delta : delta);   // 横は右へ動かすと次（縦の下へと同じ）
            return IntPtr.Zero;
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
                if (index == _selected && e.ClickCount >= 2)
                {
                    OpenNow();
                    return;
                }
                // 押したカードを正面に出して確定する（確定している間のホイールは、中身のスクロール）
                Select(index);
                Confirm(true);
                _input.Focus();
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
                // 確定している: そのカードの中身をスクロール（1目盛り 3 行。AI の欄の端末と同じ）
                var card = Current;
                if (card == null) return;
                card.Scroll += delta > 0 ? 3 : -3;
                Render(card);
                return;
            }
            _wheel += delta;
            while (Math.Abs(_wheel) >= 120)
            {
                Move(_wheel > 0 ? -1 : 1);
                _wheel -= Math.Sign(_wheel) * 120;
            }
        }

        /// <summary>確定する・やめる。確定したら、そのカードはさかのぼれる全部を読む。やめたら一番下に戻す。</summary>
        private void Confirm(bool on)
        {
            var card = Current;
            if (_confirmed == on && !on) return;
            _confirmed = on && card != null;
            if (card != null && !_confirmed)
            {
                card.Scroll = 0;
                Render(card);
            }
            Layout(true);
            ShowHeading();
            if (card != null) Read(card);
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
            _heading.Text = card.Info.Title + (string.IsNullOrEmpty(card.StateText) ? string.Empty : "　— " + card.StateText) + (_confirmed ? "　（確定。ホイールで中身をスクロール）" : string.Empty);
            _sub.Text = string.Join("　", new[] { card.Info.Where, card.Info.Folder }.Where(part => !string.IsNullOrEmpty(part)));
        }

        private void Tick()
        {
            Reload();
            // 正面と両隣は毎秒、ほかは数秒に1回で足りるが、数が少ないので見えているものは全部読む
            for (var i = 0; i < _cards.Count; i++)
                if (Math.Abs(Distance(i)) <= 4) Read(_cards[i]);
        }

        private async void Read(Card card)
        {
            if (card.Reading || ReadScreen == null) return;
            card.Reading = true;
            string[] lines = null;
            try
            {
                var task = ReadScreen(card.Info.Id, ReferenceEquals(card, Current) && _confirmed ? 0 : 60);
                if (task != null) lines = await task;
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
                if (card.Text == null) card.Screen.Text = "（まだ読めません。エディタの AI の欄でこのタブを一度出すと読めます）";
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
            var empty = _input.Text.Length == 0;
            var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = true;
                    if (_confirmed) Confirm(false);   // 確定していれば、まず確定をやめる
                    else if (CloseRequested != null) CloseRequested();
                    break;
                case Key.Left:
                case Key.Right:
                    if (!empty && !ctrl) return;   // 書いている間は、欄の中でカーソルを動かす（Ctrl+←→ なら回す）
                    e.Handled = true;
                    Move(e.Key == Key.Left ? -1 : 1);
                    break;
                case Key.Enter:
                    if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;   // 改行
                    e.Handled = true;
                    if (empty) OpenNow();
                    else SendNow();
                    break;
            }
        }

        private void SendNow()
        {
            var card = Current;
            var text = _input.Text.TrimEnd();
            if (card == null || text.Length == 0 || Send == null) return;
            if (!Send(card.Info.Id, text))
            {
                if (Status != null) Status(card.Info.Title + " に送れませんでした（会話が動いていない）");
                return;
            }
            _input.Clear();
            if (Status != null) Status(card.Info.Title + " に送りました");
            var later = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
            later.Tick += delegate
            {
                later.Stop();
                Read(card);
            };
            later.Start();
        }

        private readonly ComboBox _screen = new ComboBox();

        /// <summary>どの画面に作るかの欄を作り直す。reset なら最後に使った画面を選ぶ（出したとき）。そうでなければ今の選びを残す（開いたとき）。</summary>
        private void FillScreens(bool reset)
        {
            var screens = Screens != null ? Screens() ?? new List<KeyValuePair<string, string>>() : new List<KeyValuePair<string, string>>();
            var keep = reset ? (DefaultScreen != null ? DefaultScreen() : null) : (_screen.SelectedItem as ComboBoxItem)?.Tag as string ?? (DefaultScreen != null ? DefaultScreen() : null);
            _screen.Items.Clear();
            foreach (var screen in screens)
            {
                var item = new ComboBoxItem { Content = screen.Value, Tag = screen.Key };
                _screen.Items.Add(item);
                if (screen.Key == keep) _screen.SelectedItem = item;
            }
            if (_screen.SelectedItem == null && _screen.Items.Count > 0) _screen.SelectedIndex = 0;
            _screen.Visibility = screens.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CreateNow()
        {
            if (NewSession == null) return;
            FillScreens(false);   // 閉じた画面を選んだままにしない
            var key = (_screen.SelectedItem as ComboBoxItem)?.Tag as string ?? (DefaultScreen != null ? DefaultScreen() : null);
            if (key == null)
            {
                if (Status != null) Status("新しい会話を作るエディタの画面がありません");
                return;
            }
            var id = NewSession(key);
            if (id == null) return;
            _selectedId = id;
            _confirmed = false;
            Reload();
            var at = _cards.FindIndex(card => card.Info.Id == id);
            if (at >= 0 && at != _selected) Select(at);
            if (Status != null) Status("新しい会話を作りました（claude を起動しています）");
            _input.Focus();
        }

        private void OpenNow()
        {
            var card = Current;
            if (card == null || OpenTab == null) return;
            OpenTab(card.Info.Id);
        }

        private static Brush Brush(string key)
        {
            return (Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null) ?? Brushes.Gray;
        }
    }

    /// <summary>
    /// セッションの切り替えの後ろの星（2026-12-05。利用者の希望: ウィンドウの後ろに、小さな星のような光がいつも動いて、前へ進んでいるように）。
    /// 奥から手前へ来る点を、真ん中から外へ広がるように描く（近いほど大きく明るい）。出している間だけ、画面を描くたびに少し進める
    /// （隠した・しまったら止める。点は 160 個で、1つの要素に描くので軽い）。
    /// </summary>
    internal sealed class StarField : FrameworkElement
    {
        private const int Count = 160;
        private const double Speed = 0.06;   // 1秒に進む奥行き（奥は 1、手前は 0）。2026-12-05 に利用者の希望で 0.12 から半分に
        private readonly double[] _x = new double[Count];
        private readonly double[] _y = new double[Count];
        private readonly double[] _z = new double[Count];
        private readonly Random _random = new Random();
        private readonly SolidColorBrush[] _brushes = new SolidColorBrush[8];
        private bool _running;
        private TimeSpan _last;

        public StarField()
        {
            IsHitTestVisible = false;
            for (var i = 0; i < Count; i++) Spawn(i, _random.NextDouble());
            for (var i = 0; i < _brushes.Length; i++)
            {
                var alpha = (byte)(40 + 215 * i / (_brushes.Length - 1));
                _brushes[i] = new SolidColorBrush(Color.FromArgb(alpha, 0xC8, 0xD4, 0xFF));
                _brushes[i].Freeze();
            }
        }

        public bool Running
        {
            get { return _running; }
            set
            {
                if (_running == value) return;
                _running = value;
                _last = TimeSpan.Zero;
                if (value) CompositionTarget.Rendering += OnRendering;
                else CompositionTarget.Rendering -= OnRendering;
            }
        }

        private void Spawn(int i, double z)
        {
            // 真ん中から見た向き（-1〜1）。真ん中の近くばかりにならないよう、少し外へ寄せる
            _x[i] = (_random.NextDouble() * 2 - 1) * 1.2;
            _y[i] = (_random.NextDouble() * 2 - 1) * 1.2;
            _z[i] = z;
        }

        private void OnRendering(object sender, EventArgs e)
        {
            var args = e as RenderingEventArgs;
            var now = args != null ? args.RenderingTime : TimeSpan.Zero;
            var step = _last == TimeSpan.Zero ? 0 : Math.Min(0.1, (now - _last).TotalSeconds);
            if (now == _last && _last != TimeSpan.Zero) return;   // 同じ描画の回に2度来た
            _last = now;
            var window = Window.GetWindow(this);
            if (!IsVisible || (window != null && window.WindowState == WindowState.Minimized)) return;
            for (var i = 0; i < Count; i++)
            {
                _z[i] -= Speed * step;
                if (_z[i] <= 0.02) Spawn(i, 1);
            }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext context)
        {
            var width = ActualWidth;
            var height = ActualHeight;
            if (width < 1 || height < 1) return;
            var cx = width / 2;
            var cy = height / 2;
            var reach = Math.Max(width, height) * 0.5;
            for (var i = 0; i < Count; i++)
            {
                var z = _z[i];
                var px = cx + _x[i] / z * reach * 0.35;
                var py = cy + _y[i] / z * reach * 0.35;
                if (px < -4 || py < -4 || px > width + 4 || py > height + 4)
                {
                    Spawn(i, 1);
                    continue;
                }
                var near = 1 - z;   // 0（奥）〜1（手前）
                var radius = 0.4 + near * near * 1.8;
                var brush = _brushes[Math.Max(0, Math.Min(_brushes.Length - 1, (int)(near * _brushes.Length)))];
                context.DrawEllipse(brush, null, new Point(px, py), radius, radius);
            }
        }
    }
}
