using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Mail;
using Tsuzuri.Markdown;

namespace Tsuzuri.Views
{
    /// <summary>開いたフォルダの、出しているメール（手元の一覧から）。</summary>
    public sealed class MailFolderPage
    {
        public List<MailItem> Items = new List<MailItem>();
        /// <summary>出す数（「さらに出す」で増える）。</summary>
        public int Shown = MailListView.PageSize;
        public bool Loading;
        public string Problem;
        /// <summary>手元の一覧の UIDVALIDITY（操作のときにサーバーと比べる）。</summary>
        public uint UidValidity;
    }

    /// <summary>読む欄に出しているメール（1通だけ）。</summary>
    public sealed class MailBodyView
    {
        public string Key;
        /// <summary>読めた（返信などのボタンと見出しを出す）。読めていなければ Text に「読んでいます」かわけ。</summary>
        public bool Loaded;
        public string Subject;
        public string From;
        public string To;
        public string Cc;
        public string Date;
        /// <summary>本文の文字（読めていなければ知らせ）。</summary>
        public string Text;
        /// <summary>HTML の本文（HTML のメールだけ。読む欄で HTML のまま見せる）と、埋め込みの部品（Content-Id → 部品）。</summary>
        public string Html;
        public Dictionary<string, MimeKit.MimePart> Inline;
        public List<string> Attachments = new List<string>();
        /// <summary>下書きのフォルダのメール（「編集する」を出す）。</summary>
        public bool Draft;
        /// <summary>開いたときの UIDVALIDITY（読む欄のボタンの頼みに付ける）。</summary>
        public uint Validity;
    }

    /// <summary>
    /// メールへの頼み（2026-11-28 のレビュー）。Validity は、その行・読む欄を出したときの UIDVALIDITY（MailLink はこの値でサーバーと比べ、探し直した値は使わない）。
    /// UseSelection は、選んでいるメールにまとめて効かせてよいか（右クリック・Delete キーは true、読む欄のボタンは開いている1通だけなので false）。
    /// </summary>
    public sealed class MailRequest
    {
        /// <summary>"reply"・"replyAll"・"forward"・"seen"・"unseen"・"flag"・"unflag"（星）・"delete"・"edit"・"move"・"calendar"（Target に日。yyyy-MM-dd）。</summary>
        public string Command;
        public string Account;
        public string Folder;
        public uint Uid;
        public uint Validity;
        /// <summary>移す先（"move" のとき）。</summary>
        public string Target;
        public bool UseSelection;
        /// <summary>Shift を押しながら押した: 基点から押した行までの、一覧に出ている順のメール（キー・UIDVALIDITY。2026-11-30）。null なら範囲ではない。</summary>
        public List<Tuple<string, uint>> Range;
        /// <summary>↑↓で動いた（押したのではない）。大きく見る画面に出すのを少し待つ（2026-12-14。押し続けて通り過ぎるメールまで読んで既読にしないように）。</summary>
        public bool FromKeys;
        /// <summary>1回押して出す（MailLink.LargeRequested。2026-12-14）: キー入力は一覧に残し、もう出しているメールなら何もしない。</summary>
        public bool Preview;
    }

    /// <summary>探した結果（null なら探していない）。</summary>
    public sealed class MailSearchView
    {
        public string Text;
        /// <summary>探したアカウント（null なら全部。2026-12-14）。</summary>
        public string Account;
        public bool Running;
        public string Problem;
        public List<MailHit> Hits = new List<MailHit>();
        /// <summary>出す数（当たりが多いと、行を作るだけで画面が止まるので区切る。「さらに出す」で増える。2026-12-10）。</summary>
        public int Shown = 100;
        /// <summary>探している途中で、PST の中で見たメールの数（PST は本文まで 1 通ずつ見るので時間がかかる）。</summary>
        public int Seen;
    }

    /// <summary>
    /// 自前のメーラーの画面（2026-11-28。SPEC 23章）。本文の左下のつまみの一番上で出す（MainWindow.MailHost.cs。2026-11-29 まで COM のエクスプローラの「メール」のタブ）。
    /// 並びは、Outlook・Thunderbird・Apple Mail と同じ定番の3列（2026-11-28。利用者の希望。前は一覧の中にフォルダ・メール・本文を入れ子に並べていた）:
    /// 左にアカウントとフォルダ（一番上に「★ 星付き」）、中にフォルダのメールの一覧（上に検索。2行の行: 差出人と日時、件名と印）、右に読む欄（操作・件名・差出人・宛先・日時・添付・本文）。
    /// 中身は MailLink が決め、ここは出すだけ（出すたびに作り直す）。画面だけで、AI には渡さない。
    /// </summary>
    public sealed class MailListView : DockPanel
    {
        public const int PageSize = 50;

        /// <summary>「★ 星付き」を選んでいるときのフォルダのキー。</summary>
        public const string StarredKey = "\u0001starred";

        private const string DragFormat = "TsuzuriMailKeys";

        private static readonly FontFamily Icons = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        private readonly StackPanel _folders = new StackPanel { Margin = new Thickness(0, 6, 0, 10) };
        private readonly StackPanel _mails = new StackPanel();
        private readonly ScrollViewer _mailScroll = new ScrollViewer();
        // 一覧の頭の、スター付きと下書きの段（2026-11-30。利用者の希望: 星を「やること」、下書きを「メモ」に使っていて、いつも見たい）。
        // 2026-12-04 から、真ん中の一覧の中に、上からスター付き・下書き・開いているフォルダの順に1つのスクロールで並べる（利用者の判断: Gmail のように。前は右の列の上の段）。
        /// <summary>星付きと下書きの段の高さを変え終えた（2026-12-04 から段が無くなったので起きない。MainWindow のつなぎのために残す）。</summary>
#pragma warning disable 0067
        public event Action<double> PinnedChanged;
#pragma warning restore 0067
        /// <summary>開いているフォルダの名前と数の見出し（一覧の中、スター付き・下書きの下に置く）。</summary>
        private readonly DockPanel _titleRow = new DockPanel { Margin = new Thickness(12, 14, 12, 6) };
        /// <summary>_titleRow を包む帯（受信トレイでスター付き・下書きと並べるときだけ地の色と線を付ける）。</summary>
        private readonly Border _titleBand = new Border();
        private readonly TextBlock _listTitle = new TextBlock();
        private readonly TextBlock _listCount = new TextBlock();
        private readonly StackPanel _head;
        /// <summary>サーバーと話している間に出す「読んでいます…」（ボタンではない。「最新にする」は 2026-11-29 にやめた）。</summary>
        private readonly TextBlock _busyText;
        private readonly TextBlock _notice;
        private readonly Border _noticeBar;
        private readonly TextBox _searchBox;
        private readonly Grid _columns = new Grid();

        /// <summary>読み直してほしい（パスワードの入れ直しの知らせなどから）。</summary>
        public event Action RefreshRequested;
        /// <summary>仕切りを動かし終えた（フォルダの列の幅, 一覧の列の幅）。MainWindow が app.json に覚える（2026-11-29）。</summary>
        public event Action<double, double> ColumnsChanged;
        /// <summary>フォルダを開いた・閉じた（開いたフォルダ, 閉じたフォルダ。キーは MailFolderTree.Key）。MainWindow が app.json に覚える（2026-12-10）。</summary>
        public event Action<List<string>, List<string>> FolderTreeChanged;
        /// <summary>「新規作成」を押した。</summary>
        public event Action ComposeRequested;
        /// <summary>「設定」を押した・設定が無い知らせを押した（設定の窓を開く）。</summary>
        public event Action SetupRequested;
        /// <summary>「アドレス帳」を押した（2026-12-10）。</summary>
        public event Action AddressBookRequested;
        /// <summary>ごみ箱の「空にする」を押した。</summary>
        public event Action<string, string> EmptyRequested;
        /// <summary>アカウントの「パスワードを入れる」を押した。</summary>
        public event Action<string> PasswordRequested;
        /// <summary>フォルダを選んだ（アカウントの名前・フォルダ。「★ 星付き」なら両方 null）。</summary>
        public event Action<string, string> FolderToggled;
        /// <summary>メールを押した（UseSelection は Ctrl を押しながら＝選びに足す・外す。Validity はその行を出したときの UIDVALIDITY）。</summary>
        public event Action<MailRequest> MailClicked;
        /// <summary>一覧のメールをダブルクリックした（2026-12-03。大きく見る画面を出す。下書きなら書く画面）。</summary>
        public event Action<MailRequest> MailOpened;

        /// <summary>前に押したメールの行と時刻（ダブルクリックを見分ける）。</summary>
        private string _lastDownKey;
        private string _lastFolderDownKey;
        private int _lastFolderDownTick;
        private int _lastDownTick;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDoubleClickTime();

        private static int DoubleClickTime
        {
            get
            {
                try
                {
                    return (int)GetDoubleClickTime();
                }
                catch (Exception)
                {
                    return 500;
                }
            }
        }
        /// <summary>メールへの頼み。</summary>
        public event Action<MailRequest> MailCommand;
        /// <summary>添付を開く・保存する（添付の番号・開くか）。</summary>
        public event Action<int, bool> AttachmentRequested;
        /// <summary>「さらに出す」を押した。</summary>
        public event Action<string, string> MoreRequested;
        /// <summary>フォルダの「すべて既読にする」を押した。</summary>
        public event Action<string, string> MarkAllRequested;
        /// <summary>フォルダを作る（アカウント・親の FullName。null なら一番上。2026-11-30）。</summary>
        public event Action<string, string> CreateFolderRequested;
        /// <summary>フォルダの名前を変える（アカウント・FullName）。</summary>
        public event Action<string, string> RenameFolderRequested;
        /// <summary>フォルダを移す（アカウント・FullName・移す先の親の FullName。一番上なら null）。</summary>
        public event Action<string, string, string> MoveFolderRequested;
        /// <summary>フォルダを消す（アカウント・FullName）。</summary>
        public event Action<string, string> DeleteFolderRequested;
        /// <summary>探す（空ならやめる）。</summary>
        public event Action<string> SearchRequested;

        public MailListView()
        {
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            // 「最新にする」は置かない（2026-11-29。利用者の判断。フォルダを押せば、そのアカウントのフォルダの一覧・数・星付きと押したフォルダを読み直し、5 分ごとにも裏で読むので、押す場面がほとんど無かった）
            _busyText = new TextBlock { Text = "読んでいます…", FontSize = 12, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
            _head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _head.Children.Add(_busyText);
            _head.Children.Add(HeadButton("新規作成", "新しいメールを書く", style, () => Raise(ComposeRequested)));
            _head.Children.Add(HeadButton("アドレス帳", "宛先の名前とアドレスを登録する（1 行に 1 人。宛先に打ち始めると、ここの人を先に出す）", style, () => Raise(AddressBookRequested)));
            _head.Children.Add(HeadButton("設定", "アカウント（サーバー・ユーザー・パスワード・フォルダの根・送る先・署名など）を足す・直す", style, () => Raise(SetupRequested)));

            // 知らせの段（上の端。空なら隠す）
            _notice = new TextBlock { Margin = new Thickness(12, 6, 12, 6), Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap };
            _noticeBar = new Border { Child = _notice, Background = Brush("SidebarBackground"), BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Visibility = Visibility.Collapsed };
            DockPanel.SetDock(_noticeBar, Dock.Top);
            Children.Add(_noticeBar);

            // 2列: フォルダ | 一覧（2026-12-04。利用者の判断: Gmail のように、読む欄（プレビュー）はやめて一覧を広くする。読むのはダブルクリックの大きく見る画面）
            _columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230), MinWidth = 150 });
            _columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });

            // 左: フォルダ
            var folderScroll = new ScrollViewer { Content = _folders, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
            _columns.Children.Add(new Border { Child = folderScroll, Background = Brush("SidebarBackground"), BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 1, 0) });

            // 中: 検索・見出し・一覧
            _searchBox = new TextBox
            {
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Theme.Text,
                CaretBrush = Theme.Text,
                SelectionBrush = Theme.Selection,
                FontSize = 13,
                Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "件名・差出人・宛先・本文で探す（Enter。右で選んだアカウント（初めは全部）の、ごみ箱と迷惑メールのほかの全部のフォルダ）。\n"
                          + "空白で区切ると、その語の全部を含むメール（語ごとに件名・差出人などに分かれていてもよい）。\"…\" で囲むと、空白も含めてその並びで探す。Esc でやめる",
            };
            var clear = new Button { Content = "", ToolTip = "探すのをやめる", FontFamily = Icons, FontSize = 11, Padding = new Thickness(7, 0, 7, 0), Margin = new Thickness(1, 3, 1, 3), MinWidth = 22, Visibility = Visibility.Hidden, Focusable = false };
            if (style != null) clear.Style = style;
            clear.Click += delegate
            {
                _searchBox.Text = string.Empty;
                Raise(SearchRequested, string.Empty);
                _searchBox.Focus();
            };
            _searchBox.TextChanged += delegate { clear.Visibility = _searchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Hidden; };
            _searchBox.KeyDown += (sender, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                {
                    e.Handled = true;
                    Raise(SearchRequested, _searchBox.Text.Trim());
                }
                else if (e.Key == System.Windows.Input.Key.Escape)
                {
                    e.Handled = true;
                    _searchBox.Text = string.Empty;
                    Raise(SearchRequested, string.Empty);
                }
            };
            // 探すアカウント（2026-12-14。利用者の希望: アカウントを指定して探したい）。押すとアカウントの一覧を出す。選びは Tsuzuri を終えるまで（app.json には書かない）
            _searchScopeText = new TextBlock { Text = "全部のアカウント", FontSize = 12, Foreground = Theme.Muted, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 160, VerticalAlignment = VerticalAlignment.Center };
            var scopeLine = new StackPanel { Orientation = Orientation.Horizontal };
            scopeLine.Children.Add(_searchScopeText);
            scopeLine.Children.Add(new TextBlock { Text = "\uE70D", FontFamily = Icons, FontSize = 8, Foreground = Theme.Muted, Margin = new Thickness(5, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            var scope = new Button { Content = scopeLine, ToolTip = "探すアカウントを選ぶ", Padding = new Thickness(7, 0, 7, 0), Margin = new Thickness(1, 3, 1, 3), Focusable = false };
            if (style != null) scope.Style = style;
            scope.Click += delegate { ShowScopeMenu(scope); };
            var searchIcon = new TextBlock { Text = "", FontFamily = Icons, FontSize = 12, Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0) };
            var searchRow = new DockPanel();
            DockPanel.SetDock(searchIcon, Dock.Left);
            DockPanel.SetDock(clear, Dock.Right);
            DockPanel.SetDock(scope, Dock.Right);
            searchRow.Children.Add(searchIcon);
            searchRow.Children.Add(scope);
            searchRow.Children.Add(clear);
            searchRow.Children.Add(_searchBox);
            var searchFrame = new Border
            {
                Child = searchRow,
                Background = Brush("SidebarBackground"),
                BorderBrush = Brush("InputBorder"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 0, 2, 0),
                Height = 30,
                Margin = new Thickness(12, 10, 12, 8),
            };
            _searchBox.GotKeyboardFocus += delegate { searchFrame.BorderBrush = Brush("AccentBrush"); };
            _searchBox.LostKeyboardFocus += delegate { searchFrame.BorderBrush = Brush("InputBorder"); };

            _listTitle.FontSize = 15;
            _listTitle.FontWeight = FontWeights.SemiBold;
            _listTitle.Foreground = Brush("TextPrimary");
            _listTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            _listCount.FontSize = 12;
            _listCount.Foreground = Brush("TextMuted");
            _listCount.VerticalAlignment = VerticalAlignment.Bottom;
            _listCount.Margin = new Thickness(8, 0, 0, 1);
            DockPanel.SetDock(_listCount, Dock.Right);
            _titleRow.Children.Add(_listCount);
            _titleRow.Children.Add(_listTitle);
            _titleBand.Child = _titleRow;

            _mailScroll.Content = _mails;
            _mailScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _mailScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _mailScroll.Focusable = true;
            _mailScroll.FocusVisualStyle = null;
            _mailScroll.PreviewKeyDown += ListKeyDown;
            _mailScroll.ScrollChanged += (sender, e) =>
            {
                // 下まで送ったら、続きを足す（「さらに出す」を押したのと同じ。2026-12-14。利用者の希望: スクロールが下まで行ったら読み足す）
                if (_more == null || e.VerticalChange <= 0) return;
                if (_mailScroll.VerticalOffset + _mailScroll.ViewportHeight < _mailScroll.ExtentHeight - 200) return;
                var more = _more;
                _more = null;
                more();
            };
            var middle = new DockPanel { Background = Brush("PageBackground") };
            DockPanel.SetDock(searchFrame, Dock.Top);
            middle.Children.Add(searchFrame);
            middle.Children.Add(new Border { BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 1, 0, 0), Child = _mailScroll });
            var center = new Border { Child = middle };
            Grid.SetColumn(center, 1);
            _columns.Children.Add(center);

            // 列の幅を変える仕切り（線の上の見えない取っ手）
            foreach (var splitter in new[] { Splitter(0) })
            {
                splitter.DragCompleted += delegate
                {
                    var handler = ColumnsChanged;
                    if (handler != null) handler(_columns.ColumnDefinitions[0].ActualWidth, _columns.ColumnDefinitions[1].ActualWidth);
                };
                _columns.Children.Add(splitter);
            }
            Children.Add(_columns);
        }

        private TextBlock _searchScopeText;
        private string _searchAccount;

        /// <summary>探すアカウントの名前（null なら全部。選んだアカウントが設定から無くなっていれば全部）。</summary>
        public string SearchAccount
        {
            get { return _searchAccount != null && _states != null && _states.Any(entry => entry.Account.Name == _searchAccount) ? _searchAccount : null; }
        }

        /// <summary>探すアカウントの一覧を出す。選び直したら、探している途中・探した結果を出していれば、同じ言葉で探し直す。</summary>
        private void ShowScopeMenu(Button anchor)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var current = SearchAccount;
            if (current == null) _searchScopeText.Text = "全部のアカウント";   // 選んでいたアカウントが設定から無くなった
            var names = new List<string> { null };
            if (_states != null) names.AddRange(_states.Select(entry => entry.Account.Name).Distinct());
            foreach (var name in names)
            {
                var picked = name;
                var item = new MenuItem { Header = picked ?? "全部のアカウント", IsCheckable = true, IsChecked = picked == current };
                item.Click += delegate
                {
                    _searchAccount = picked;
                    _searchScopeText.Text = picked ?? "全部のアカウント";
                    var text = _searchBox.Text.Trim();
                    if (_shownSearch != null && text.Length > 0) Raise(SearchRequested, text);
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private static void Raise(Action handler)
        {
            if (handler != null) handler();
        }

        private static void Raise(Action<string> handler, string value)
        {
            if (handler != null) handler(value);
        }

        private static Button HeadButton(string text, string tip, Style style, Action click)
        {
            var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(2, 0, 2, 0), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
            if (style != null) button.Style = style;
            button.Click += delegate { click(); };
            return button;
        }

        /// <summary>覚えていた、星付きと下書きの段の高さに戻す（0 なら標準のまま）。</summary>
        /// <summary>星付きと下書きの段の高さ（2026-12-04 から段が無くなったので何もしない）。</summary>
        public void SetPinnedHeight(double height)
        {
        }

        /// <summary>
        /// スター付き・下書きの見出し（名前・数。アイコンは付けない。2026-11-30 の利用者の指摘）。
        /// 受信トレイの見出しと同じ帯（2026-12-07。利用者の希望: スター付き・下書き・受信トレイの境目を分かりやすく）。
        /// </summary>
        private static UIElement PinnedHead(string title, int count, string tip, bool first)
        {
            var head = new DockPanel { Margin = SectionPadding, ToolTip = tip };
            var number = new TextBlock { Text = count + " 通", FontSize = 12, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 0, 1) };
            DockPanel.SetDock(number, Dock.Right);
            head.Children.Add(number);
            head.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });
            var band = new Border { Child = head };
            SectionBand(band, true, first);
            return band;
        }

        /// <summary>段の見出しの帯の中の余白。</summary>
        private static readonly Thickness SectionPadding = new Thickness(12, 8, 12, 8);

        /// <summary>段の見出しの帯（少し明るい地と上下の線。頭の段のほかは上を空ける）。on でなければ、地も線も付けない。</summary>
        private static void SectionBand(Border band, bool on, bool first)
        {
            band.Background = on ? Brush("ChromeBackground") : Brushes.Transparent;
            band.BorderBrush = Brush("BorderBrushSoft");
            band.BorderThickness = on ? new Thickness(0, first ? 0 : 1, 0, 1) : new Thickness(0);
            band.Margin = on && !first ? new Thickness(0, 20, 0, 0) : new Thickness(0);
        }

        /// <summary>
        /// 一覧の頭に、スター付きと下書きを並べる（全部のアカウントから。上からスター付きを日の新しい順に、続けて下書きを保存した新しい順に。2026-12-04 から一覧の中）。
        /// 行は開いているフォルダの行と同じ形（2行・操作のボタン付き）。↑↓・Shift の範囲は、開いているフォルダの行だけで数える。
        /// </summary>
        private void ShowPinned(List<MailAccountState> states)
        {
            var stars = states.SelectMany(each => each.Starred).Where(hit => hit.Item.Flagged).OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
            var drafts = states.SelectMany(each => each.Drafts).ToList();
            _mails.Children.Add(PinnedHead("スター付き", stars.Count, "スターを付けたメール（全部のアカウントの、ごみ箱と迷惑メールのほかのフォルダから）。★を押すとスターを外す", true));
            foreach (var hit in stars) _mails.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item, false));
            if (stars.Count == 0) _mails.Children.Add(SmallNote("スターを付けたメールはありません（メールの ☆ を押すと付く）"));
            _mails.Children.Add(PinnedHead("下書き", drafts.Count, "下書きのフォルダのメール（全部のアカウント。新しく保存した順）。ダブルクリックか「編集する」で直す", false));
            foreach (var hit in drafts) _mails.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item, false));
            foreach (var state in states.Where(each => each.DraftsProblem != null)) _mails.Children.Add(SmallNote((states.Count > 1 ? state.Account.Name + ": " : string.Empty) + state.DraftsProblem));
            if (drafts.Count == 0 && !states.Any(each => each.DraftsProblem != null)) _mails.Children.Add(SmallNote("下書きはありません"));
        }

        /// <summary>folderKey（アカウント名 \u0001 フォルダの名前）が受信トレイか。</summary>
        private static bool IsInbox(List<MailAccountState> states, string folderKey)
        {
            if (folderKey == null || folderKey == StarredKey) return false;
            var cut = folderKey.IndexOf('\u0001');
            if (cut < 0) return false;
            var account = folderKey.Substring(0, cut);
            var name = folderKey.Substring(cut + 1);
            var state = states.FirstOrDefault(item => item.Account.Name == account);
            var info = state != null ? state.Folders.FirstOrDefault(item => item.FullName == name) : null;
            return info != null && info.Role == "inbox";
        }

        private static UIElement SmallNote(string text)
        {
            return new TextBlock { Text = text, FontSize = 12, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 2, 12, 4) };
        }

        /// <summary>一覧の日時の短い形（今日なら時刻、今年なら月/日、ほかは年/月/日）。</summary>
        private static string ShortDate(string value)
        {
            DateTime when;
            if (!DateTime.TryParseExact(value ?? string.Empty, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out when)) return string.Empty;
            return when.Date == DateTime.Today ? when.ToString("HH:mm", CultureInfo.InvariantCulture)
                   : when.Year == DateTime.Today.Year ? when.ToString("M/d", CultureInfo.InvariantCulture)
                   : when.ToString("yyyy/M/d", CultureInfo.InvariantCulture);
        }

        /// <summary>覚えていたフォルダの開き方に戻す（2026-12-10）。</summary>
        public void SetFolderTree(IEnumerable<string> open, IEnumerable<string> closed)
        {
            _openFolders = new HashSet<string>(open ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            _closedFolders = new HashSet<string>(closed ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        }

        /// <summary>覚えていた列の幅に戻す（0 なら標準のまま）。読む欄は残りを取る。</summary>
        public void SetColumns(double folder, double list)
        {
            if (folder > 0) _columns.ColumnDefinitions[0].Width = new GridLength(folder);   // 一覧は残りを取る（2026-12-04 から読む欄が無い）
        }

        private static GridSplitter Splitter(int column)
        {
            var splitter = new GridSplitter
            {
                Width = 6,
                Margin = new Thickness(0, 0, -3, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = Brushes.Transparent,
                ResizeBehavior = GridResizeBehavior.CurrentAndNext,
                Focusable = false,
            };
            Grid.SetColumn(splitter, column);
            Panel.SetZIndex(splitter, 5);
            return splitter;
        }

        /// <summary>「新規作成」「設定」の並び（と、読んでいる間の「読んでいます…」）を返す（メールのウィンドウが上の段に置く）。</summary>
        public FrameworkElement DetachHead()
        {
            DockPanel.SetDock(_head, Dock.Right);
            return _head;
        }

        /// <summary>サーバーと話している間（「読んでいます…」を出す）。</summary>
        public void SetBusy(bool busy)
        {
            _busyText.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy) _busyText.Text = "読んでいます…";
        }

        /// <summary>PST の大きなフォルダを読んでいる途中の通数を「読んでいます…」に出す（読み終えたら SetBusy(false) で戻す）。</summary>
        public void ShowReading(int count)
        {
            if (_busyText.Visibility != Visibility.Visible) return;
            _busyText.Text = "読んでいます…（" + count.ToString("N0", CultureInfo.InvariantCulture) + " 通）";
        }

        /// <summary>裏で読んだ差出人を、開いているフォルダの行に入れる（作り直さない。PST の写しが無いうちの一覧）。</summary>
        public void ShowSenders(string account, string folder, Dictionary<uint, string> senders)
        {
            foreach (var parts in _allRows)
            {
                if (!parts.InFolder || parts.ShowsRecipient || parts.Account != account || parts.Folder != folder) continue;
                var cut = parts.Key.LastIndexOf('\u0001');
                uint uid;
                string name;
                if (!uint.TryParse(parts.Key.Substring(cut + 1), NumberStyles.None, CultureInfo.InvariantCulture, out uid) || !senders.TryGetValue(uid, out name)) continue;
                var sender = ShortFrom(name);
                parts.From.Text = sender.Length > 0 ? sender : "（差出人なし）";
            }
        }

        /// <summary>上の端に知らせを出す（null で消す）。</summary>
        public void Notice(string text)
        {
            _notice.Text = text ?? string.Empty;
            _noticeBar.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>設定が無い・使えない（押すと設定の窓を開く）。</summary>
        public void ShowSetup(string problem)
        {
            _folders.Children.Clear();
            _mails.Children.Clear();
            _order.Clear();
            _rows.Clear();
            _allRows.Clear();
            _listTitle.Text = "メール";
            _listCount.Text = string.Empty;
            var text = Link(problem + "。ここを押すか、上の「設定」で、アカウント（サーバー・ユーザー・パスワード）を足してください", () => Raise(SetupRequested));
            text.Margin = new Thickness(14, 10, 10, 10);
            text.TextWrapping = TextWrapping.Wrap;
            _folders.Children.Add(text);
        }

        // ---------------------------------------------------------------
        // 出し直す
        // ---------------------------------------------------------------

        private List<MailAccountState> _states = new List<MailAccountState>();
        private Func<string, bool> _selected = key => false;


        /// <summary>一覧を、開いた行の所まで動かしたメール（開くメールが変わったときだけ動かす。描き直すたびに動かすと、一覧を自分で動かせなかった）。</summary>
        private string _scrolledKey;

        /// <summary>一覧に並べているメールの順（↑↓で次の・前のメールへ移るため）。</summary>
        private readonly List<Tuple<string, string, uint, uint>> _order = new List<Tuple<string, string, uint, uint>>();

        /// <summary>一覧に並べている行（キーごと。右クリックで選び直したあと、作り直した行でメニューを開くため。同じメールが頭のスター付きと下のフォルダの両方にあれば、後の方）。</summary>
        private readonly Dictionary<string, MailRowParts> _rows = new Dictionary<string, MailRowParts>(StringComparer.Ordinal);

        /// <summary>一覧に並べている行の全部（選んだ色・本文の頭を、作り直さずにその場で塗り替えるため。2026-12-05）。</summary>
        private readonly List<MailRowParts> _allRows = new List<MailRowParts>();

        /// <summary>
        /// メールの行の、後から塗り替える部品（2026-12-05。利用者の指摘: フォルダやメールを押すと色が残る・移らない・遅い。
        /// 前は1通押すたびにフォルダの欄と一覧を全部作り直していて、行に操作のボタンを足してから重くなった。選んだ色と本文の頭は、作り直さずにここを塗り替える）。
        /// </summary>
        private sealed class MailRowParts
        {
            public string Key;
            public Border Row;
            public TextBlock From;
            public TextBlock Subject;
            public Run Preview;
            public bool Open;
            public bool Unread;
            /// <summary>開いているフォルダの一覧の行か（頭のスター付き・下書き・探した結果ではない）。本文の頭はこの行にだけ足す。</summary>
            public bool InFolder;
            /// <summary>左の欄に差出人ではなく宛先を出している（送信済み・下書き）。裏で読んだ差出人で上書きしない。</summary>
            public bool ShowsRecipient;
            public string Folder;
            public string Account;
            /// <summary>右クリックのメニューの中身を作る（開くときに初めて作る。前は行ごとに、移動の先の全部のフォルダまで先に作っていた）。</summary>
            public Action FillMenu;
        }

        private void Paint(MailRowParts parts)
        {
            var chosen = _selected(parts.Key);
            parts.Row.Background = chosen ? Brush("SelectionFill") : parts.Row.IsMouseOver ? Brush("HoverFill") : parts.Open ? Brush("CenterHover") : Brushes.Transparent;
            parts.From.Foreground = parts.Unread || chosen ? Brush("SidebarTextActive") : Brush("TextPrimary");
        }

        private static string SearchCount(MailSearchView search)
        {
            if (!search.Running) return search.Hits.Count + " 通";
            var parts = new List<string>();
            if (search.Hits.Count > 0) parts.Add(search.Hits.Count.ToString("N0", CultureInfo.InvariantCulture) + " 通見つけた");
            if (search.Seen > 0) parts.Add("PST の " + search.Seen.ToString("N0", CultureInfo.InvariantCulture) + " 通を見た");
            return "探しています…" + (parts.Count > 0 ? "（" + string.Join("・", parts) + "）" : string.Empty) + "  Esc でやめる";
        }

        /// <summary>探している途中の数だけを出し直す（作り直さない。2026-12-10）。</summary>
        public void ShowSearchProgress(MailSearchView search)
        {
            if (search != null && ReferenceEquals(search, _shownSearch)) _listCount.Text = SearchCount(search);
        }

        /// <summary>
        /// 探している途中で増えた当たり・探し終わったこと（数・知らせ）を、一覧を作り直さずに出す（出している行の下に足す。2026-12-13。
        /// 利用者の希望: 探しながら、見つかったメールを読みたい。作り直すと、読んでいる所・押しかけた行が動く）。出している探した結果でなければ何もしない。
        /// </summary>
        public void ShowSearchHits(MailSearchView search)
        {
            if (search == null || !ReferenceEquals(search, _shownSearch)) return;
            _listCount.Text = SearchCount(search);
            AddSearchRows(search);
        }

        /// <summary>出している探した結果の行の数（この下に足していく）。</summary>
        private int _searchRows;
        /// <summary>探せなかったわけ（一覧の上）。</summary>
        private UIElement _searchNote;
        /// <summary>一覧の下の「さらに出す」か「見つかりませんでした」。</summary>
        private UIElement _searchTail;

        /// <summary>下まで送ったときに続きを足す仕方（「さらに出す」が無ければ null）。</summary>
        private Action _more;

        /// <summary>まだ出していない当たりの行（出す数まで）と、わけ・「さらに出す」を足す。</summary>
        private void AddSearchRows(MailSearchView search)
        {
            if (_searchTail != null) _mails.Children.Remove(_searchTail);
            _searchTail = null;
            _more = null;
            if (search.Problem != null && _searchNote == null)
            {
                _searchNote = Note(search.Problem);
                _mails.Children.Insert(_mails.Children.IndexOf(_titleBand) + 1, _searchNote);
            }
            var shown = Math.Min(search.Shown, search.Hits.Count);
            for (var i = _searchRows; i < shown; i++)
            {
                var hit = search.Hits[i];
                _mails.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item, true));
            }
            _searchRows = Math.Max(_searchRows, shown);
            if (search.Hits.Count > shown)
            {
                Action next = () =>
                {
                    search.Shown += 100;
                    ShowSearchHits(search);
                };
                var more = Link("さらに出す（あと " + (search.Hits.Count - shown) + " 通）", next);
                _more = next;
                more.Margin = new Thickness(14, 10, 10, 14);
                _searchTail = more;
            }
            else if (!search.Running && search.Hits.Count == 0 && search.Problem == null) _searchTail = Note("見つかりませんでした");
            if (_searchTail != null) _mails.Children.Add(_searchTail);
        }

        /// <summary>選んでいるメールが変わっただけのとき: 作り直さず、行の色だけを塗り替える（2026-12-05）。</summary>
        public void ShowSelection(Func<string, bool> selected)
        {
            _selected = selected;
            foreach (var parts in _allRows) Paint(parts);
        }

        /// <summary>裏で読んだ本文の頭を、開いているフォルダの行に足す（作り直さない。2026-12-05）。</summary>
        public void ShowPreviews(string account, string folder, Dictionary<uint, string> previews)
        {
            foreach (var parts in _allRows)
            {
                if (!parts.InFolder || parts.Preview != null || parts.Account != account || parts.Folder != folder) continue;
                var cut = parts.Key.LastIndexOf('\u0001');
                uint uid;
                string text;
                if (!uint.TryParse(parts.Key.Substring(cut + 1), NumberStyles.None, CultureInfo.InvariantCulture, out uid) || !previews.TryGetValue(uid, out text) || string.IsNullOrEmpty(text)) continue;
                parts.Preview = new Run(" - " + text) { Foreground = Brush("TextMuted") };
                parts.Subject.Inlines.Add(parts.Preview);
            }
        }
        private string _bodyKey;
        /// <summary>Shift での範囲選択の基点・↑↓の今の行（最後に Shift なしで押したメールのキー）。</summary>
        private string _anchorKey;

        /// <summary>
        /// 画面を出し直す。folderKey は選んでいるフォルダ（アカウント \u0001 フォルダ。StarredKey なら「★ 星付き」。null なら選んでいない）、page はそのフォルダのメール、
        /// marking は「既読にしています」のフォルダ、selected は選んでいるメール（キー）、body は読む欄のメール、search は探した結果（あれば一覧の代わりに出す）。
        /// </summary>
        public void Show(List<MailAccountState> states, string folderKey, MailFolderPage page, Func<string, string, bool> marking,
                         Func<string, bool> selected, MailBodyView body, MailSearchView search)
        {
            _states = states;
            _selected = selected;
            _bodyKey = body != null ? body.Key : null;
            ShowFolders(states, folderKey, marking);
            ShowList(states, folderKey, page, search);
            _shownSearch = search;
        }

        private MailSearchView _shownSearch;

        public static string Key(string account, string folder, uint uid)
        {
            return account + "\u0001" + folder + "\u0001" + uid.ToString(CultureInfo.InvariantCulture);
        }

        // ---------------- 左: フォルダ ----------------

        /// <summary>フォルダの行の、押したときにすぐ塗り替える部品（2026-12-05。押してから読み終えて作り直すまで、前のフォルダの色が残り、押したフォルダに色が移らなかった）。</summary>
        private sealed class FolderRowParts
        {
            public string Key;
            public Border Row;
            public TextBlock Glyph;
            public TextBlock Label;
            public bool Chosen;
            public bool Unread;
            public bool Selectable;
        }

        private readonly List<FolderRowParts> _folderRows = new List<FolderRowParts>();

        // フォルダの開き方（2026-12-10。利用者の希望: Outlook のようにフォルダを開く・閉じる。PST でフォルダが全部並び、多すぎた）。決まりは MailFolderTree
        private HashSet<string> _openFolders = new HashSet<string>(StringComparer.Ordinal);
        private HashSet<string> _closedFolders = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>上のフォルダを開いて見えるようにした、選んでいるフォルダ（選び直したときだけ開く。開いたあとで利用者が閉じたら、そのままにする）。</summary>
        private string _revealedKey;
        private string _shownFolderKey;
        private Func<string, string, bool> _shownMarking;

        private void Paint(FolderRowParts parts)
        {
            parts.Row.Background = parts.Chosen ? Brush("SelectionFill") : parts.Row.IsMouseOver ? Brush("HoverFill") : Brushes.Transparent;
            parts.Glyph.Foreground = parts.Chosen ? Brush("SidebarTextActive") : Brush("TextMuted");
            parts.Label.FontWeight = parts.Unread || parts.Chosen ? FontWeights.SemiBold : FontWeights.Normal;
            parts.Label.Foreground = parts.Chosen || parts.Unread ? Brush("SidebarTextActive") : parts.Selectable ? Brush("SidebarText") : Brush("TextMuted");
        }

        private void ShowFolders(List<MailAccountState> states, string folderKey, Func<string, string, bool> marking)
        {
            _folders.Children.Clear();
            _folderRows.Clear();
            _shownFolderKey = folderKey;
            _shownMarking = marking;
            // 選び直したフォルダ（AI や探した結果から開いたものも）が閉じたフォルダの中なら、上を開いて見えるようにする
            if (folderKey != _revealedKey)
            {
                var revealed = false;
                foreach (var state in states)
                {
                    if (folderKey == null || !folderKey.StartsWith(state.Account.Name + "\u0001", StringComparison.Ordinal)) continue;
                    var fullName = folderKey.Substring(state.Account.Name.Length + 1);
                    if (state.Folders.Any(folder => folder.FullName == fullName))
                    {
                        revealed = true;
                        if (MailFolderTree.Reveal(state.Account.Name, state.Folders, fullName, _openFolders, _closedFolders)) TellFolderTree();
                    }
                }
                if (revealed || folderKey == null) _revealedKey = folderKey;   // まだフォルダの一覧が届いていなければ、届いてから開く
            }
            // 一番上の「スター付き」は置かない（2026-11-30。利用者の判断。右の上の「スター付き」でいつも見えるので要らない）
            foreach (var state in states)
            {
                _folders.Children.Add(AccountHead(state));
                foreach (var row in MailFolderTree.Rows(state.Account.Name, state.Folders, _openFolders, _closedFolders))
                {
                    var folder = row.Folder;
                    var key = MailFolderTree.Key(state.Account.Name, folder.FullName);
                    _folders.Children.Add(FolderRow(state.Account.Name, folder, key == folderKey, marking(state.Account.Name, folder.FullName), RoleIcon(folder.Role), row.HasChildren, row.Open));
                }
            }
        }

        /// <summary>アカウントを畳む・広げる（見出しを押した）。フォルダの列だけを作り直す。</summary>
        private void ToggleAccount(string account)
        {
            MailFolderTree.ToggleAccount(account, _openFolders, _closedFolders);
            TellFolderTree();
            RedrawFolders();
        }

        /// <summary>フォルダを開く・閉じる（左の印を押した・行をダブルクリックした）。フォルダの列だけを作り直す。</summary>
        private void ToggleFolder(string account, string fullName)
        {
            var state = _states == null ? null : _states.FirstOrDefault(entry => entry.Account.Name == account);
            if (state == null) return;
            MailFolderTree.Toggle(account, state.Folders, fullName, _openFolders, _closedFolders);
            TellFolderTree();
            RedrawFolders();
        }

        private void RedrawFolders()
        {
            // 押して色だけ移したフォルダがあれば、その色のまま作り直す（読み終えて全部を作り直すまでの間）
            var chosen = _folderRows.FirstOrDefault(parts => parts.Chosen);
            var scroll = _folders.Parent as ScrollViewer;
            var offset = scroll != null ? scroll.VerticalOffset : 0;
            var shown = chosen != null ? chosen.Key : _shownFolderKey;
            // 押したフォルダ（色だけ移したもの）の上を、読み終える前に閉じたなら、そのあと開き直さない（2026-12-10 のレビュー）。
            // 押したフォルダが無いとき（選び直したフォルダの一覧がまだ届かず、届いたら開くのを待っている）は、待っているほうを残す
            if (chosen != null) _revealedKey = shown;
            ShowFolders(_states, shown, _shownMarking ?? ((a, f) => false));
            if (scroll != null) scroll.ScrollToVerticalOffset(offset);
        }

        private void TellFolderTree()
        {
            var changed = FolderTreeChanged;
            if (changed != null) changed(_openFolders.OrderBy(key => key, StringComparer.Ordinal).ToList(), _closedFolders.OrderBy(key => key, StringComparer.Ordinal).ToList());
        }

        private static string RoleIcon(string role)
        {
            switch (role)
            {
                case "inbox": return "";
                case "drafts": return "";
                case "sent": return "";
                case "junk": return "";
                case "trash": return "";
                default: return "";
            }
        }

        /// <summary>
        /// フォルダの右クリックの、フォルダを作る・名前を変える・移動・削除（2026-11-30。利用者の希望）。受信トレイと役のフォルダ（下書き・送信済み・迷惑メール・ごみ箱）は、
        /// 名前を変える・移す・消すをしない（ほかのメーラーや設定が、その名前で使っているため）。
        /// </summary>
        private void AddFolderMenu(ContextMenu menu, string account, MailFolderInfo folder)
        {
            // 根を設定していれば、根の外のフォルダ（受信トレイ・根の外の役のフォルダ）の中には作らない（作っても一覧に出ない。サーバーでも断る）
            var outside = !string.IsNullOrEmpty(_states.Where(entry => entry.Account.Name == account).Select(entry => entry.Account.Root).FirstOrDefault())
                          && folder.FullName != _states.First(entry => entry.Account.Name == account).Account.Root
                          && !IsInside(folder.FullName, _states.First(entry => entry.Account.Name == account).Account.Root, folder.Separator);
            var create = new MenuItem { Header = "この中にフォルダを作る…", IsEnabled = !outside, ToolTip = outside ? "設定のフォルダの根の外には作れません（作っても一覧に出ないため）" : null };
            ToolTipService.SetShowOnDisabled(create, true);
            create.Click += delegate
            {
                var requested = CreateFolderRequested;
                if (requested != null) requested(account, folder.FullName);
            };
            menu.Items.Add(create);
            var state = _states.FirstOrDefault(entry => entry.Account.Name == account);
            // 中に役のあるフォルダ（Gmail の [Gmail] など）を持つフォルダも、名前を変える・移すをしない（送信済み・下書き・ごみ箱が見つからなくなる。サーバーでも断る。2026-11-30 のレビュー）
            var roleInside = state != null && state.Folders.Any(entry => entry.Role != null && IsInside(entry.FullName, folder.FullName, folder.Separator));
            var fixedFolder = folder.Role != null || roleInside;
            var why = folder.Role == "inbox" ? "受信トレイは" : folder.Role != null ? "役のあるフォルダ（下書き・送信済み・迷惑メール・ごみ箱）は" : "中に役のあるフォルダがあるので";
            var rename = new MenuItem { Header = "名前を変える…", IsEnabled = !fixedFolder };
            rename.Click += delegate
            {
                var requested = RenameFolderRequested;
                if (requested != null) requested(account, folder.FullName);
            };
            var move = new MenuItem { Header = "移動", IsEnabled = !fixedFolder };
            var root = state != null ? state.Account.Root : null;
            if (!fixedFolder && state != null)
            {
                var top = new MenuItem { Header = "（一番上）" };
                top.Click += delegate
                {
                    var requested = MoveFolderRequested;
                    if (requested != null) requested(account, folder.FullName, null);
                };
                move.Items.Add(top);
                foreach (var target in state.Folders)
                {
                    // 自分と自分の中・受信トレイのほかの役のフォルダへは移さない
                    if (target.FullName == folder.FullName || IsInside(target.FullName, folder.FullName, folder.Separator) || (target.Role != null && target.Role != "inbox")) continue;
                    // フォルダの根を設定していれば、根の外（受信トレイを含む）へは移さない（一覧に出なくなる。サーバーでも断る）
                    if (!string.IsNullOrEmpty(root) && target.FullName != root && !IsInside(target.FullName, root, target.Separator)) continue;
                    var to = target.FullName;
                    var item = new MenuItem { Header = new string(' ', target.Depth * 3) + target.Name, ToolTip = to };
                    item.Click += delegate
                    {
                        var requested = MoveFolderRequested;
                        if (requested != null) requested(account, folder.FullName, to);
                    };
                    move.Items.Add(item);
                }
            }
            var delete = new MenuItem { Header = "フォルダを削除…", IsEnabled = !fixedFolder };
            delete.Click += delegate
            {
                var requested = DeleteFolderRequested;
                if (requested != null) requested(account, folder.FullName);
            };
            if (fixedFolder)
            {
                foreach (var item in new[] { rename, move, delete }) { item.ToolTip = why + "、名前を変える・移す・消すことはできません"; ToolTipService.SetShowOnDisabled(item, true); }
            }
            menu.Items.Add(rename);
            menu.Items.Add(move);
            menu.Items.Add(delete);
        }

        /// <summary>
        /// PST ファイルを見るだけのアカウントか（2026-12-10。利用者の指摘: 既読にできないので、未読の数や太字が消えずに困る）。
        /// PST のアカウントでは、未読の数・未読の太字と青い線を出さず、既読・未読・移動・削除・すべて既読にするのボタンとメニューも出さない（押しても断るだけなので）。
        /// </summary>
        private bool IsPst(string account)
        {
            return account != null && _states != null && _states.Any(entry => entry.Account.Name == account && entry.Account.IsPst);
        }

        /// <summary>name が parent の中のフォルダか（区切りの字はサーバーのもの）。</summary>
        private static bool IsInside(string name, string parent, char separator)
        {
            return separator != '\0' && name.Length > parent.Length + 1 && name.StartsWith(parent, StringComparison.Ordinal) && name[parent.Length] == separator;
        }

        private UIElement AccountHead(MailAccountState state)
        {
            var panel = new StackPanel { Margin = new Thickness(6, 10, 6, 2), Background = Brushes.Transparent };
            if (!state.AuthFailed && state.Folders.Count > 0 && !state.Account.IsPst)
            {
                // アカウントの見出しの右クリックで、一番上にフォルダを作る（2026-11-30）
                var name = state.Account.Name;
                var make = new MenuItem { Header = "フォルダを作る…" };
                make.Click += delegate
                {
                    var requested = CreateFolderRequested;
                    if (requested != null) requested(name, null);
                };
                var headMenu = new ContextMenu();
                headMenu.Items.Add(make);
                panel.ContextMenu = headMenu;
            }
            // アカウントごと畳める（2026-12-12。利用者の希望: PST や IMAP を足していくと、全部広がっていると邪魔）。見出しを押すと畳む・広げる。
            // 印はフォルダの開く・閉じると同じ形・同じ位置。畳んでいる間は、未読の数（迷惑メールとごみ箱のほか）を右に出す
            var accountName = state.Account.Name;
            var open = MailFolderTree.AccountOpen(accountName, _closedFolders);
            var line = new DockPanel();
            var chevron = new TextBlock { Text = open ? "\uE70D" : "\uE76C", FontFamily = Icons, FontSize = 10, Width = 16, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(chevron, Dock.Left);
            line.Children.Add(chevron);
            var hidden = open || state.Account.IsPst ? 0 : state.Folders.Where(folder => folder.Role != "junk" && folder.Role != "trash").Sum(folder => Math.Max(0, folder.Unread));
            if (hidden > 0)
            {
                var count = new TextBlock { Text = hidden.ToString(CultureInfo.InvariantCulture), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("AccentText"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(count, Dock.Right);
                line.Children.Add(count);
            }
            line.Children.Add(new TextBlock
            {
                Text = accountName,
                FontSize = 13,   // フォルダと同じ大きさ（2026-12-10。利用者の判断。前は 12 で小さかった）。見出しとは太字と上の空きで分ける
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("SidebarHeaderText"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var head = new Border
            {
                Child = line,
                Padding = new Thickness(2, 5, 8, 5),
                CornerRadius = new CornerRadius(4),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = (state.Account.IsPst ? "PST ファイル（見るだけ）: " + state.Account.Pst : state.Account.User + " @ " + state.Account.Host) + "\n押すと" + (open ? "畳む" : "広げる"),
            };
            head.MouseEnter += delegate { head.Background = Brush("HoverFill"); };
            head.MouseLeave += delegate { head.Background = Brushes.Transparent; };
            head.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                ToggleAccount(accountName);
            };
            panel.Children.Add(head);
            if (state.Problem != null)
            {
                panel.Children.Add(new TextBlock { Text = state.Problem, FontSize = 12, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18, 3, 8, 0) });
                if (state.AuthFailed || state.Folders.Count == 0)
                {
                    var account = state.Account.Name;
                    var link = Link("パスワードを入れる", () =>
                    {
                        var requested = PasswordRequested;
                        if (requested != null) requested(account);
                    });
                    link.FontSize = 12;
                    link.Margin = new Thickness(18, 3, 0, 0);
                    panel.Children.Add(link);
                }
            }
            return panel;
        }

        /// <summary>フォルダの行のポップアップ: サーバー上の名前・サーバーの印・役をどう選んだか・操作。</summary>
        private static string FolderTip(MailFolderInfo folder, bool pst)
        {
            if (pst) return "PST の中のフォルダ: " + folder.FullName + "（見るだけ）";
            var text = "サーバー上の名前: " + folder.FullName
                       + "\nサーバーの印: " + (string.IsNullOrEmpty(folder.Marks) ? "なし" : folder.Marks);
            if (folder.Role != null && folder.Role != "inbox")
                text += "\n役: " + folder.Name + "（" + (folder.RoleSource == "設定" ? "設定の「特別なフォルダ」で指定"
                                                         : folder.RoleSource == "サーバーの印" ? "サーバーの印から選んだ"
                                                         : "よくある名前から選んだ。違えば設定の「特別なフォルダ」で指定する") + "）";
            return text + (folder.Selectable ? "\nメールをここへドラッグすると移す。右クリックで「すべて既読にする」・フォルダを作る・名前を変える・移動・削除" : "\n入れ物だけのフォルダ（メールは無い）");
        }

        private UIElement FolderRow(string account, MailFolderInfo folder, bool chosen, bool marking, string icon, bool hasChildren = false, bool open = false)
        {
            var starredRow = account == null;
            var content = new DockPanel();
            // 開く・閉じるの印（中にフォルダがあるときだけ。無い行も同じ幅を空けて、名前の位置をそろえる）
            var chevron = new TextBlock
            {
                Text = hasChildren ? (open ? "\uE70D" : "\uE76C") : string.Empty,
                FontFamily = Icons,
                FontSize = 10,
                Width = 16,
                Foreground = Brush("TextMuted"),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = hasChildren ? Cursors.Hand : null,
                ToolTip = hasChildren ? (open ? "閉じる" : "開く") : null,
            };
            if (hasChildren)
            {
                chevron.MouseLeftButtonDown += (sender, e) =>
                {
                    e.Handled = true;
                    ToggleFolder(account, folder.FullName);
                };
            }
            DockPanel.SetDock(chevron, Dock.Left);
            if (!starredRow) content.Children.Add(chevron);
            var glyph = new TextBlock { Text = icon, FontFamily = Icons, FontSize = 14, Width = 24, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(glyph, Dock.Left);
            content.Children.Add(glyph);
            var unread = !starredRow && folder.Unread > 0 && !marking && !IsPst(account);
            var number = starredRow ? folder.Count : unread ? folder.Unread : 0;
            if (number > 0)
            {
                var count = new TextBlock { Text = number.ToString(CultureInfo.InvariantCulture), FontSize = 12, FontWeight = unread ? FontWeights.SemiBold : FontWeights.Normal, Foreground = unread ? Brush("AccentText") : Brush("TextMuted"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(count, Dock.Right);
                content.Children.Add(count);
            }
            if (marking)
            {
                var busy = new TextBlock { Text = "既読にしています…", FontSize = 12, Foreground = Brush("TextMuted"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(busy, Dock.Right);
                content.Children.Add(busy);
            }
            var label = new TextBlock
            {
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.Inlines.Add(new System.Windows.Documents.Run(folder.Name));
            // 役の名前に置き換えたフォルダは、サーバー上の名前を、サーバーの印があれば印も、後ろに小さく出す（2026-11-29。利用者の希望。
            // 同じ役のフォルダが2組あるサーバーで、どちらが選ばれているか分からなかった）
            var server = !starredRow && folder.Role != null && folder.Role != "inbox" && !string.Equals(folder.ServerName, folder.Name, StringComparison.Ordinal) ? folder.ServerName : null;
            var aside = string.Join("  ", new[] { server, string.IsNullOrEmpty(folder.Marks) ? null : folder.Marks }.Where(part => !string.IsNullOrEmpty(part)));
            if (!starredRow && aside.Length > 0)
                label.Inlines.Add(new System.Windows.Documents.Run("  " + aside) { FontSize = 11, FontWeight = FontWeights.Normal, Foreground = Brush("TextMuted") });
            content.Children.Add(label);
            var row = new Border
            {
                Child = content,
                Margin = new Thickness(6, 1, 6, 1),
                Padding = new Thickness(2 + 14 * folder.Depth, 5, 8, 5),
                CornerRadius = new CornerRadius(4),
                ToolTip = starredRow ? "スターを付けたメール（全部のアカウントの、ごみ箱と迷惑メールのほかのフォルダから）" : FolderTip(folder, IsPst(account)),
                Cursor = folder.Selectable ? Cursors.Hand : null,
                AllowDrop = !starredRow && folder.Selectable && !IsPst(account),   // PST の中へは移せない
            };
            var parts = new FolderRowParts { Key = account + "\u0001" + folder.FullName, Row = row, Glyph = glyph, Label = label, Chosen = chosen, Unread = unread, Selectable = folder.Selectable };
            Paint(parts);
            if (starredRow) glyph.Foreground = Brushes.Gold;
            else _folderRows.Add(parts);
            row.MouseEnter += delegate { Paint(parts); if (starredRow) glyph.Foreground = Brushes.Gold; };
            row.MouseLeave += delegate { Paint(parts); if (starredRow) glyph.Foreground = Brushes.Gold; };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                // 1 回目の押しで選んだフォルダを読むと、フォルダの列を作り直すので、2 回目は別の行の部品に来る。
                // ClickCount だけに頼らず、同じフォルダの行を Windows のダブルクリックの間に 2 度押したかも自分で見る（メールの行と同じ。2026-12-10 のレビュー）
                var now = Environment.TickCount;
                var twice = e.ClickCount == 2 || (_lastFolderDownKey == parts.Key && unchecked(now - _lastFolderDownTick) >= 0 && unchecked(now - _lastFolderDownTick) <= DoubleClickTime);
                _lastFolderDownKey = twice ? null : parts.Key;
                _lastFolderDownTick = now;
                if (twice && hasChildren)
                {
                    // ダブルクリックでも開く・閉じる（Outlook と同じ）
                    ToggleFolder(account, folder.FullName);
                    return;
                }
                if (twice || !folder.Selectable) return;
                // 押したフォルダにすぐ色を移し、画面に出してから読む（2026-12-05。前は手元の一覧を読んで全部を作り直すまで、色が前のフォルダに残った）
                foreach (var other in _folderRows)
                {
                    other.Chosen = ReferenceEquals(other, parts);
                    Paint(other);
                }
                var toggled = FolderToggled;
                if (toggled != null) Dispatcher.BeginInvoke(new Action(() => toggled(account, folder.FullName)), System.Windows.Threading.DispatcherPriority.Background);
            };
            if (starredRow) return row;

            var menu = new ContextMenu();
            if (folder.Selectable && !IsPst(account))
            {
                var all = new MenuItem { Header = "すべて既読にする", IsEnabled = folder.Unread > 0 && !marking };
                all.Click += delegate
                {
                    var requested = MarkAllRequested;
                    if (requested != null) requested(account, folder.FullName);
                };
                menu.Items.Add(all);
                if (folder.Role == "trash")
                {
                    var empty = new MenuItem { Header = "ごみ箱を空にする" };
                    empty.Click += delegate
                    {
                        var requested = EmptyRequested;
                        if (requested != null) requested(account, folder.FullName);
                    };
                    menu.Items.Add(empty);
                }
                menu.Items.Add(new Separator());
            }
            if (!IsPst(account))
            {
                // PST はフォルダを作る・名前を変える・移す・消すができないので、右クリックのメニューを出さない
                AddFolderMenu(menu, account, folder);
                row.ContextMenu = menu;
            }
            if (!folder.Selectable) return row;

            // メールをドラッグして離すと、このフォルダへ移す（同じアカウントで、別のフォルダから来たときだけ）
            DragEventHandler over = (sender, e) =>
            {
                e.Handled = true;
                var keys = e.Data.GetDataPresent(DragFormat) ? e.Data.GetData(DragFormat) as string : null;
                var ok = keys != null && keys.StartsWith(account + "\u0001", StringComparison.Ordinal) && !keys.StartsWith(account + "\u0001" + folder.FullName + "\u0001", StringComparison.Ordinal);
                e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
                if (ok) row.Background = Brush("AccentFillHover");
                else Paint(parts);
            };
            row.DragEnter += over;
            row.DragOver += over;
            row.DragLeave += delegate { Paint(parts); };
            row.Drop += (sender, e) =>
            {
                e.Handled = true;
                Paint(parts);
                var data = e.Data.GetDataPresent(DragFormat) ? e.Data.GetData(DragFormat) as string : null;
                if (data == null) return;
                // 後ろに UIDVALIDITY（\u0002 のあと）。キーは、アカウントは初めの区切りまで、UID は最後の区切りから、フォルダはその間（MailLink と同じ分け方）
                var mark = data.LastIndexOf('\u0002');
                uint validity;
                if (mark < 0 || !uint.TryParse(data.Substring(mark + 1), out validity)) return;
                var keys = data.Substring(0, mark);
                var first = keys.IndexOf('\u0001');
                var last = keys.LastIndexOf('\u0001');
                uint uid;
                if (first < 0 || last <= first || !uint.TryParse(keys.Substring(last + 1), out uid)) return;
                var source = keys.Substring(first + 1, last - first - 1);
                if (keys.Substring(0, first) != account || source == folder.FullName) return;
                var target = folder.FullName;
                Dispatcher.BeginInvoke(new Action(() => Command("move", account, source, uid, validity, target, true)));
            };
            return row;
        }

        // ---------------- 中: 一覧 ----------------

        private void ShowList(List<MailAccountState> states, string folderKey, MailFolderPage page, MailSearchView search)
        {
            _mails.Children.Clear();
            _more = null;
            _order.Clear();
            _rows.Clear();
            _allRows.Clear();
            var titleParent = _titleBand.Parent as Panel;
            if (titleParent != null) titleParent.Children.Remove(_titleBand);
            // 受信トレイを開いているときだけ、頭にスター付きと下書きを並べ、その下に受信トレイ（2026-12-04。2026-12-06 から受信トレイだけ。利用者の判断: ほかのフォルダでは要らない）
            var pinned = search == null && IsInbox(states, folderKey);
            if (pinned) ShowPinned(states);
            SectionBand(_titleBand, pinned, false);
            _titleRow.Margin = pinned ? SectionPadding : new Thickness(12, 14, 12, 6);
            _mails.Children.Add(_titleBand);
            _searchRows = 0;
            _searchNote = null;
            _searchTail = null;
            if (search != null)
            {
                _listTitle.Text = "「" + search.Text + "」" + (search.Account != null ? "（" + search.Account + "）" : string.Empty);
                _listCount.Text = SearchCount(search);
                AddSearchRows(search);
                return;
            }
            if (folderKey == StarredKey)
            {
                var hits = states.SelectMany(each => each.Starred).Where(hit => hit.Item.Flagged).OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
                _listTitle.Text = "スター付き";
                _listCount.Text = hits.Count + " 通";
                foreach (var hit in hits) _mails.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item, true));
                if (hits.Count == 0) _mails.Children.Add(Note("スターを付けたメールはありません（メールの ☆ を押すと付く）"));
                return;
            }
            if (folderKey == null)
            {
                _listTitle.Text = "メール";
                _listCount.Text = string.Empty;
                _mails.Children.Add(Note("左でフォルダを選んでください"));
                return;
            }
            var cut = folderKey.IndexOf('\u0001');
            var account = folderKey.Substring(0, cut);
            var name = folderKey.Substring(cut + 1);
            var state = states.FirstOrDefault(item => item.Account.Name == account);
            var info = state != null ? state.Folders.FirstOrDefault(item => item.FullName == name) : null;
            _listTitle.Text = info != null ? info.Name : name;
            _listCount.Text = info == null ? string.Empty : (info.Unread > 0 && !IsPst(account) ? "未読 " + info.Unread + " ・ " : string.Empty) + "全 " + info.Count + " 通";
            if (page == null || (page.Loading && page.Items.Count == 0))
            {
                _mails.Children.Add(Note("読んでいます…"));
                return;
            }
            if (page.Problem != null) _mails.Children.Add(Note(page.Problem));
            var count = Math.Min(page.Shown, page.Items.Count);
            for (var i = 0; i < count; i++) _mails.Children.Add(MailRow(account, name, null, page.Items[i], true));
            if (page.Items.Count > count)
            {
                Action next = () =>
                {
                    var requested = MoreRequested;
                    if (requested != null) requested(account, name);
                };
                var more = Link("さらに出す（あと " + (page.Items.Count - count) + " 通）", next);
                _more = next;
                more.Margin = new Thickness(14, 10, 10, 14);
                _mails.Children.Add(more);
            }
            else if (page.Items.Count == 0 && page.Problem == null) _mails.Children.Add(Note("メールはありません"));
        }

        private Point _pressedAt;
        private string _pressedKey;

        /// <summary>
        /// メールの行（2行。2026-12-04 に Gmail のように並べ替えた。利用者の判断）: 1行目に差出人（未読は白の太字）・件名・印（返信済み・添付）・日時・星、
        /// 2行目に操作のボタン（未読にする／既読にする・返信・全員に返信・転送・カレンダーに登録・移動・削除。下書きは編集する・移動・削除。前は右の読む欄の上にあった）。未読は左の端に青い線。
        /// place があれば（探した結果・スター付き・下書き）、1行目の日時の左にアカウントとフォルダも出す。counted が false なら ↑↓・Shift の範囲に数えない（頭のスター付き・下書き）。
        /// </summary>
        private UIElement MailRow(string account, string folder, string place, MailItem item, bool counted)
        {
            var key = Key(account, folder, item.Uid);
            if (counted) _order.Add(Tuple.Create(account, folder, item.Uid, item.UidValidity));
            var open = key == _bodyKey;
            var unread = !item.Seen && !IsPst(account);

            var star = new TextBlock
            {
                Text = item.Flagged ? "" : "",
                FontFamily = Icons,
                FontSize = 13,
                Foreground = item.Flagged ? Brushes.Gold : Brush("TextMuted"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Opacity = item.Flagged ? 1 : 0.55,
                ToolTip = item.Flagged ? "スターを外す" : "スターを付ける（右の上の「スター付き」に並ぶ。サーバーの旗と同じ）",
            };
            star.MouseLeftButtonDown += (source, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                Command(item.Flagged ? "unflag" : "flag", account, folder, item.Uid, item.UidValidity, null, false);
            };

            var when = DateTime.MinValue;
            DateTime.TryParseExact(item.Date ?? string.Empty, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out when);
            var date = new TextBlock
            {
                Text = when == DateTime.MinValue ? string.Empty : when.Date == DateTime.Today ? when.ToString("HH:mm", CultureInfo.InvariantCulture) : when.Year == DateTime.Today.Year ? when.ToString("M/d", CultureInfo.InvariantCulture) : when.ToString("yyyy/M/d", CultureInfo.InvariantCulture),
                FontSize = 12,
                Foreground = unread ? Brush("AccentText") : Brush("TextMuted"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                ToolTip = item.Date,
            };
            var first = new DockPanel();
            DockPanel.SetDock(star, Dock.Right);
            DockPanel.SetDock(date, Dock.Right);
            first.Children.Add(star);
            first.Children.Add(date);
            if (place != null)
            {
                var where = new TextBlock { Text = place, FontSize = 11, Foreground = Brush("TextMuted"), Margin = new Thickness(8, 0, 0, 0), MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(where, Dock.Right);
                first.Children.Add(where);
            }
            if (item.Attached) first.Children.Add(Mark("", "添付あり（ダブルクリックして大きく見る画面で、開く・保存する）"));
            if (item.Answered) first.Children.Add(Mark("", "返信済み"));
            var sender = ShortFrom(item.From);
            // 送信済みと下書きのフォルダでは、差出人（自分）の代わりに宛先を出す（2026-12-15。利用者の希望）
            var rowState = _states == null ? null : _states.FirstOrDefault(entry => entry.Account.Name == account);
            var rowFolder = rowState != null ? rowState.Folders.FirstOrDefault(entry => entry.FullName == folder) : null;
            var recipient = MailArrivals.ListRecipient(rowFolder != null ? rowFolder.Role : null, item.To);
            var fromText = new TextBlock
            {
                // 差出人がまだ無い（null）のは、PST の写しが無いうちの一覧で、まだ読んでいない行（MailLink が裏で読んで入れる）
                Text = recipient != null ? recipient : item.From == null ? string.Empty : sender.Length > 0 ? sender : "（差出人なし）",
                FontSize = 14,   // 差出人と件名は 14（2026-12-07。利用者の希望: Gmail より読みにくかった）
                Width = 180,
                FontWeight = unread ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(fromText, Dock.Left);
            first.Children.Add(fromText);
            // 件名の後ろに、灰色で本文の頭（2026-12-04。利用者の希望: Gmail のように。まだ読んでいなければ件名だけ。MailLink が裏で読んで埋める）
            var subjectText = new TextBlock
            {
                FontSize = 14,
                Margin = new Thickness(12, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            subjectText.Inlines.Add(new Run(string.IsNullOrEmpty(item.Subject) ? "（件名なし）" : item.Subject)
            {
                FontWeight = unread ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = unread ? Brush("TextPrimary") : Brush("SidebarText"),
            });
            Run preview = null;
            if (!string.IsNullOrEmpty(item.Preview)) subjectText.Inlines.Add(preview = new Run(" - " + item.Preview) { Foreground = Brush("TextMuted") });
            first.Children.Add(subjectText);

            var lines = new StackPanel();
            lines.Children.Add(first);
            lines.Children.Add(RowButtons(account, folder, item));
            var row = new Border
            {
                Child = lines,
                Padding = new Thickness(13, 7, 12, 5),
                BorderBrush = unread ? Brush("AccentBrush") : Brushes.Transparent,
                BorderThickness = new Thickness(3, 0, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = (item.Subject ?? string.Empty) + "\n" + (recipient != null ? "宛先: " + item.To : item.From ?? string.Empty) + "\n" + (item.Date ?? string.Empty)
                          + "\n押すと選び、右に大きく見る画面で出す（未読ならサーバーでも既読にする。サーバーの下書き・メールを書いている間は選ぶだけ）。ダブルクリック（か Enter）で大きく見る画面にキー入力を移す（下書きなら書く画面で開く）。Ctrl を押しながらで選びに足す・外す。Shift を押しながらで範囲を選ぶ。↑↓で前後のメール、Delete で削除。右クリックでも返信・移動・削除など。フォルダへドラッグすると移す",
            };
            var line = new Border { Child = row, BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 0, 1) };
            var parts = new MailRowParts { Key = key, Row = row, From = fromText, Subject = subjectText, Preview = preview, Open = open, Unread = unread, InFolder = counted && place == null, Account = account, Folder = folder, ShowsRecipient = recipient != null };
            Paint(parts);
            _allRows.Add(parts);
            row.MouseEnter += delegate { Paint(parts); };
            row.MouseLeave += delegate { Paint(parts); };
            row.MouseLeftButtonDown += (source, e) =>
            {
                e.Handled = true;
                _mailScroll.Focus();
                // ダブルクリックで、メールを大きく見る画面を出す（2026-12-03。利用者の希望）。1回目の押しで本文を読んで一覧を作り直すと、2回目は別の行の部品に来るので、
                // ClickCount だけに頼らず、同じメールの行を Windows のダブルクリックの間に2度押したかも自分で見る
                var now = Environment.TickCount;
                var twice = e.ClickCount == 2 || (_lastDownKey == key && unchecked(now - _lastDownTick) >= 0 && unchecked(now - _lastDownTick) <= DoubleClickTime);
                _lastDownKey = key;
                _lastDownTick = now;
                if (twice && Keyboard.Modifiers == ModifierKeys.None)
                {
                    _lastDownKey = null;
                    _pressedKey = null;
                    var opened = MailOpened;
                    if (opened != null) opened(new MailRequest { Account = account, Folder = folder, Uid = item.Uid, Validity = item.UidValidity });
                    return;
                }
                _pressedKey = e.ClickCount > 1 ? null : key;
                _pressedAt = e.GetPosition(row);
            };
            row.MouseLeftButtonUp += (source, e) =>
            {
                e.Handled = true;
                if (_pressedKey != key) return;
                _pressedKey = null;
                var clicked = MailClicked;
                if (clicked == null) return;
                // Shift: 基点（前に押した行。無ければ開いている行）から押した行までを選ぶ（2026-11-30。利用者の希望）
                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    // 基点が一覧に無ければ（フォルダを替えた・消えた）開いているメール、それも無ければ押した1通だけを選ぶ（開かない。2026-11-30 のレビュー）
                    var from = _order.FindIndex(entry => Key(entry.Item1, entry.Item2, entry.Item3) == _anchorKey);
                    if (from < 0) from = _order.FindIndex(entry => Key(entry.Item1, entry.Item2, entry.Item3) == _bodyKey);
                    var to = _order.FindIndex(entry => Key(entry.Item1, entry.Item2, entry.Item3) == key);
                    if (from < 0) from = to;
                    if (to >= 0)
                    {
                        var range = _order.Skip(Math.Min(from, to)).Take(Math.Abs(to - from) + 1).Select(entry => Tuple.Create(Key(entry.Item1, entry.Item2, entry.Item3), entry.Item4)).ToList();
                        clicked(new MailRequest { Account = account, Folder = folder, Uid = item.Uid, Validity = item.UidValidity, Range = range });
                        return;
                    }
                }
                _anchorKey = key;
                clicked(new MailRequest { Account = account, Folder = folder, Uid = item.Uid, Validity = item.UidValidity, UseSelection = (Keyboard.Modifiers & ModifierKeys.Control) != 0 });
            };
            row.MouseMove += (source, e) =>
            {
                if (_pressedKey != key || e.LeftButton != MouseButtonState.Pressed) return;
                var moved = e.GetPosition(row) - _pressedAt;
                if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                _pressedKey = null;
                DragDrop.DoDragDrop(row, new DataObject(DragFormat, key + "\u0002" + item.UidValidity.ToString(CultureInfo.InvariantCulture)), DragDropEffects.Move);
            };
            // 右クリックのメニューは、開くときに中身を作る（2026-12-05。行ごとに先に作ると、移動の先のフォルダの数だけ重くなった）
            var menu = new ContextMenu();
            row.ContextMenu = menu;
            parts.FillMenu = () =>
            {
                if (menu.Items.Count > 0) return;
                var built = Menu(account, folder, item);
                while (built.Items.Count > 0)
                {
                    var entry = built.Items[0];
                    built.Items.RemoveAt(0);
                    menu.Items.Add(entry);
                }
            };
            _rows[key] = parts;
            // 右クリックした行が選びに入っていなければ、その行だけを選び直してからメニューを出す（開いているメールは替えない。
            // 前は選んだ色が別のメールに残ったまま、右クリックした行に効いた。2026-11-30 の利用者の指摘）。選び直すと一覧を作り直すので、新しい行でメニューを開き直す
            row.ContextMenuOpening += (source, e) =>
            {
                parts.FillMenu();
                if (_selected(key)) return;
                var clicked = MailClicked;
                if (clicked == null) return;
                e.Handled = true;
                _anchorKey = key;
                clicked(new MailRequest { Account = account, Folder = folder, Uid = item.Uid, Validity = item.UidValidity, Range = new List<Tuple<string, uint>> { Tuple.Create(key, item.UidValidity) } });
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    MailRowParts againParts;
                    if (!_rows.TryGetValue(key, out againParts)) return;
                    var again = againParts.Row;
                    if (again.ContextMenu == null || !again.IsVisible) return;
                    againParts.FillMenu();
                    again.ContextMenu.PlacementTarget = again;
                    again.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                    again.ContextMenu.IsOpen = true;
                }), System.Windows.Threading.DispatcherPriority.Input);
            };
            if (open && _scrolledKey != key)
            {
                _scrolledKey = key;
                line.Loaded += delegate { line.BringIntoView(); };
            }
            return line;
        }

        /// <summary>
        /// 行の2行目の操作のボタン（2026-12-04。前は右の読む欄の上の段。どれもこの1通だけに効く。押しても行は選ばない）。
        /// 下書きは編集する・移動・削除、ほかは未読にする（未読なら既読にする）・返信・全員に返信・転送・カレンダーに登録・移動・削除（ごみ箱なら完全に削除）。
        /// </summary>
        private UIElement RowButtons(string account, string folder, MailItem item)
        {
            var bar = new WrapPanel { Margin = new Thickness(180 + 12, 3, 0, 0) };
            var state = _states.FirstOrDefault(entry => entry.Account.Name == account);
            var info = state != null ? state.Folders.FirstOrDefault(entry => entry.FullName == folder) : null;
            var pst = IsPst(account);
            var draft = info != null && info.Role == "drafts" && !pst;   // PST の下書きは直せない（見るだけ）。ほかのメールと同じく返信・転送を出す
            Func<string, string, string, Button> add = (glyph, text, command) =>
            {
                var button = RowButton(glyph, text);
                if (command != null) button.Click += delegate { Command(command, account, folder, item.Uid, item.UidValidity, null, false); };
                bar.Children.Add(button);
                return button;
            };
            if (draft) add("", "編集する", "edit");
            else
            {
                // 未読にする・既読にするは一番左（2026-12-07。利用者の判断: 一番使う）。PST は見るだけなので出さない
                if (pst) { }
                else if (item.Seen) add("", "未読にする", "unseen");
                else add("", "既読にする", "seen");
                add("", "返信", "reply");
                add("", "全員に返信", "replyAll");
                add("", "転送", "forward");
                var calendar = add("", "カレンダーに登録", null);
                calendar.Click += delegate { PickCalendarDate(calendar, account, folder, item.Uid, item.UidValidity); };
            }
            // PST は移動・削除もしない（見るだけ）
            if (state != null && !pst)
            {
                var move = add("", "移動", null);
                move.Click += delegate
                {
                    var now = _states.FirstOrDefault(entry => entry.Account.Name == account);   // 押したときのフォルダの一覧で
                    if (now == null) return;
                    var menu = new ContextMenu { PlacementTarget = move, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                    var items = MoveMenu(now, account, folder, item.Uid, item.UidValidity, false);
                    foreach (var entry in items.Items.Cast<object>().ToList())
                    {
                        items.Items.Remove(entry);
                        menu.Items.Add(entry);
                    }
                    menu.IsOpen = true;
                };
            }
            if (!pst) add("", info != null && info.Role == "trash" ? "完全に削除" : "削除", "delete");
            // ボタンを押しても、行の押し（選ぶ・ダブルクリックで開く・ドラッグ）にしない
            bar.PreviewMouseLeftButtonDown += (source, e) =>
            {
                if (IsInsideButton(e.OriginalSource as DependencyObject)) _pressedKey = null;
            };
            bar.MouseLeftButtonDown += (source, e) => e.Handled = true;
            bar.MouseLeftButtonUp += (source, e) => e.Handled = true;
            return bar;
        }

        /// <summary>行の操作の小さなボタン（アイコンと字）。</summary>
        private static Button RowButton(string glyph, string text)
        {
            // 字は1つの TextBlock に2つの Run で（2026-12-05。行ごとに7つあるので、部品を減らして軽くする）
            var label = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            label.Inlines.Add(new Run(glyph) { FontFamily = Icons });
            label.Inlines.Add(new Run("  " + text));
            var button = new Button { Content = label, Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(0, 0, 2, 0), Focusable = false, Foreground = Brush("SidebarText") };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) button.Style = style;
            return button;
        }

        private static bool IsInsideButton(DependencyObject source)
        {
            for (var node = source; node != null; node = node is Visual || node is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
                if (node is Button) return true;
            return false;
        }

        /// <summary>↑↓で前後のメールへ、Delete で削除（一覧にキーボードがあるとき）。</summary>
        private void ListKeyDown(object sender, KeyEventArgs e)
        {
            // 探している途中は、一覧の行を押したあとでも Esc でやめられる（「Esc でやめる」と出しているので。2026-12-10 のレビュー）
            if (e.Key == System.Windows.Input.Key.Escape && _shownSearch != null && _shownSearch.Running)
            {
                e.Handled = true;
                _searchBox.Text = string.Empty;
                Raise(SearchRequested, string.Empty);
                return;
            }
            if (_order.Count == 0) return;
            // 今の行は、最後に押した行（Shift の基点。2026-12-04 から押しても開かないので、開いているメールではなく）
            var at = _order.FindIndex(item => Key(item.Item1, item.Item2, item.Item3) == _anchorKey);
            if (at < 0) at = _order.FindIndex(item => Key(item.Item1, item.Item2, item.Item3) == _bodyKey);
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                // Enter: 今の行を大きく見る（ダブルクリックと同じ。2026-12-04）
                e.Handled = true;
                if (at < 0 || e.IsRepeat) return;
                var opened = MailOpened;
                if (opened != null) opened(new MailRequest { Account = _order[at].Item1, Folder = _order[at].Item2, Uid = _order[at].Item3, Validity = _order[at].Item4 });
                return;
            }
            if (e.Key == System.Windows.Input.Key.Down || e.Key == System.Windows.Input.Key.Up)
            {
                e.Handled = true;
                var next = at < 0 ? 0 : Math.Max(0, Math.Min(_order.Count - 1, at + (e.Key == System.Windows.Input.Key.Down ? 1 : -1)));
                if (next == at) return;
                var target = _order[next];
                _anchorKey = Key(target.Item1, target.Item2, target.Item3);   // ↑↓で開いたメールを、Shift の基点にする（2026-11-30 のレビュー）
                var clicked = MailClicked;
                if (clicked != null) clicked(new MailRequest { Account = target.Item1, Folder = target.Item2, Uid = target.Item3, Validity = target.Item4, FromKeys = true });
                MailRowParts moved;
                if (_rows.TryGetValue(_anchorKey, out moved) && moved.Row.IsVisible) moved.Row.BringIntoView();   // 一覧を作り直さなくなったので、見えない所へ動いたら見える所まで動かす（2026-12-05）
            }
            else if (e.Key == System.Windows.Input.Key.Delete)
            {
                // 選んでいるメールがあれば選んだ全部に、無ければ開いている1通に効かせる（色の付いた行と、消えるものを合わせる）
                e.Handled = true;
                if (e.IsRepeat) return;   // 押し続けで、次に開いたメールまで消さないように
                var chosen = _order.FirstOrDefault(item => _selected(Key(item.Item1, item.Item2, item.Item3)));
                if (chosen != null) Command("delete", chosen.Item1, chosen.Item2, chosen.Item3, chosen.Item4, null, true);
                else if (at >= 0) Command("delete", _order[at].Item1, _order[at].Item2, _order[at].Item3, _order[at].Item4, null, false);
            }
        }

        /// <summary>行の右端の印（アイコンの字）。</summary>
        private static TextBlock Mark(string glyph, string tip)
        {
            var mark = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 14, Foreground = Brush("SidebarText"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
            DockPanel.SetDock(mark, Dock.Right);
            return mark;
        }

        /// <summary>メールの右クリックのメニュー（選んでいるメールがあり、このメールもその中なら、選んでいる全部に効く。MailLink が決める）。</summary>
        private ContextMenu Menu(string account, string folder, MailItem item)
        {
            var menu = new ContextMenu();
            Action<string, string> add = (header, command) =>
            {
                var entry = new MenuItem { Header = header };
                entry.Click += delegate { Command(command, account, folder, item.Uid, item.UidValidity, null, true); };
                menu.Items.Add(entry);
            };
            var state = _states.FirstOrDefault(entry => entry.Account.Name == account);
            var info = state != null ? state.Folders.FirstOrDefault(entry => entry.FullName == folder) : null;
            if (info != null && info.Role == "drafts" && !IsPst(account)) add("編集する", "edit");
            add("返信", "reply");
            add("全員に返信", "replyAll");
            add("転送", "forward");
            if (IsPst(account)) return menu;   // PST は返信・転送だけ（既読・未読・移動・削除は、見るだけのファイルにはできない）
            menu.Items.Add(new Separator());
            add("既読にする", "seen");
            add("未読にする", "unseen");
            if (state != null) menu.Items.Add(MoveMenu(state, account, folder, item.Uid, item.UidValidity, true));
            menu.Items.Add(new Separator());
            add(info != null && info.Role == "trash" ? "完全に削除" : "削除", "delete");
            return menu;
        }

        private MenuItem MoveMenu(MailAccountState state, string account, string folder, uint uid, uint validity, bool useSelection)
        {
            var move = new MenuItem { Header = "移動" };
            foreach (var target in state.Folders.Where(entry => entry.Selectable && entry.FullName != folder))
            {
                var entry = new MenuItem { Header = new string(' ', target.Depth * 2) + target.Name };
                var name = target.FullName;
                entry.Click += delegate { Command("move", account, folder, uid, validity, name, useSelection); };
                move.Items.Add(entry);
            }
            return move;
        }

        /// <summary>「カレンダーに登録」: ボタンの下に小さなカレンダーを出し、日を選んだら頼む（選ばずに外を押したらやめる）。</summary>
        private void PickCalendarDate(Button anchor, string account, string folder, uint uid, uint validity)
        {
            var picker = new MiniCalendar();   // 本体のカレンダーと同じ色の自前のもの（2026-11-29。利用者の指摘。前は WPF の標準の Calendar で白く、毎月1日に青い囲いが出た）
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "登録する日を選ぶ（メールの写しを保存して、その日の予定にする）", Foreground = Brush("TextMuted"), FontSize = 12, Margin = new Thickness(2, 0, 2, 8), TextWrapping = TextWrapping.Wrap, MaxWidth = 210 });
            panel.Children.Add(picker);
            var popup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = anchor,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                Child = new Border { Background = Brush("SidebarBackground"), BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 12, 10), Child = panel },
            };
            // メーラーを閉じた・隠れたら閉じる（浮いたまま残り、押すと見えない所で登録した。2026-11-29 のレビュー）
            DependencyPropertyChangedEventHandler hidden = null;
            hidden = (sender, e) =>
            {
                if (IsVisible) return;
                popup.IsOpen = false;
            };
            IsVisibleChanged += hidden;
            popup.Closed += delegate { IsVisibleChanged -= hidden; };
            picker.Chosen += date =>
            {
                popup.IsOpen = false;
                Command("calendar", account, folder, uid, validity, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), false);
            };
            popup.IsOpen = true;
        }

        private void Command(string command, string account, string folder, uint uid, uint validity, string target, bool useSelection)
        {
            var handler = MailCommand;
            if (handler != null) handler(new MailRequest { Command = command, Account = account, Folder = folder, Uid = uid, Validity = validity, Target = target, UseSelection = useSelection });
        }

        /// <summary>差出人の名前だけ（無ければアドレス）。</summary>
        private static string ShortFrom(string from)
        {
            if (string.IsNullOrEmpty(from)) return string.Empty;
            // アドレスの決まりで読む（「Doe, John」のような名前を「,」で切らないように。2026-11-28 のレビュー）
            MimeKit.InternetAddressList list;
            if (MimeKit.InternetAddressList.TryParse(from, out list))
            {
                var box = list.Mailboxes.FirstOrDefault();
                if (box != null) return string.IsNullOrEmpty(box.Name) ? box.Address : box.Name;
            }
            var first = from.Split(new[] { ", " }, StringSplitOptions.None)[0];
            var cut = first.IndexOf(" <", StringComparison.Ordinal);
            return (cut > 0 ? first.Substring(0, cut) : first).Trim('"');
        }

        /// <summary>操作のボタン（アイコンと字）。</summary>
        internal static Button ActionButton(string glyph, string text, System.Action click)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button { Content = panel, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 4, 2), Focusable = false };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) button.Style = style;
            if (click != null) button.Click += delegate { click(); };
            return button;
        }

        private UIElement Note(string text)
        {
            return new TextBlock { Text = text, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 12, 12, 12) };
        }

        private static TextBlock Link(string text, System.Action clicked)
        {
            var link = new TextBlock { Text = text, Foreground = Brush("AccentText"), Cursor = Cursors.Hand };
            link.MouseEnter += delegate { link.TextDecorations = TextDecorations.Underline; };
            link.MouseLeave += delegate { link.TextDecorations = null; };
            link.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                clicked();
            };
            return link;
        }

        public static Brush Brush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Gray;
        }
    }
}
