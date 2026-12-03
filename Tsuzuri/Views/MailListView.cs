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
    }

    /// <summary>探した結果（null なら探していない）。</summary>
    public sealed class MailSearchView
    {
        public string Text;
        public bool Running;
        public string Problem;
        public List<MailHit> Hits = new List<MailHit>();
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
        private readonly ContentControl _reader = new ContentControl();

        // 右の列の上の、星付きと下書きの段（2026-11-30。利用者の希望: 星を「やること」、下書きを「メモ」に使っていて、受信トレイを見ている間もいつも見たい）。
        // 上から星付き、続けて下書きを、間を空けずに1つの並びに詰める（2026-11-30 の利用者の指摘。初めは2段に分け、それぞれの中でスクロールしていた）。
        // 段の中だけがスクロールする（数が増えても読む欄の高さは変わらない）。読む欄との境を掴んで高さを変え、MainWindow が app.json に覚える。
        private readonly Grid _right = new Grid();
        private readonly StackPanel _pinnedList = new StackPanel();
        private const double PinnedDefault = 300;

        /// <summary>星付きと下書きの段の高さを変え終えた（高さ）。MainWindow が app.json に覚える。</summary>
        public event Action<double> PinnedChanged;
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
        /// <summary>「新規作成」を押した。</summary>
        public event Action ComposeRequested;
        /// <summary>「設定」を押した・設定が無い知らせを押した（設定の窓を開く）。</summary>
        public event Action SetupRequested;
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
            _head.Children.Add(HeadButton("設定", "アカウント（サーバー・ユーザー・パスワード・フォルダの根・送る先・署名など）を足す・直す", style, () => Raise(SetupRequested)));

            // 知らせの段（上の端。空なら隠す）
            _notice = new TextBlock { Margin = new Thickness(12, 6, 12, 6), Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap };
            _noticeBar = new Border { Child = _notice, Background = Brush("SidebarBackground"), BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Visibility = Visibility.Collapsed };
            DockPanel.SetDock(_noticeBar, Dock.Top);
            Children.Add(_noticeBar);

            // 3列: フォルダ | 一覧 | 読む欄
            _columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230), MinWidth = 150 });
            _columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(380), MinWidth = 240 });
            _columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 260 });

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
                ToolTip = "件名・差出人・宛先・本文で探す（Enter。全部のアカウントの、ごみ箱と迷惑メールのほかの全部のフォルダ）。Esc でやめる",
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
            var searchIcon = new TextBlock { Text = "", FontFamily = Icons, FontSize = 12, Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0) };
            var searchRow = new DockPanel();
            DockPanel.SetDock(searchIcon, Dock.Left);
            DockPanel.SetDock(clear, Dock.Right);
            searchRow.Children.Add(searchIcon);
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
            var title = new DockPanel { Margin = new Thickness(14, 0, 12, 8) };
            DockPanel.SetDock(_listCount, Dock.Right);
            title.Children.Add(_listCount);
            title.Children.Add(_listTitle);

            _mailScroll.Content = _mails;
            _mailScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _mailScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _mailScroll.Focusable = true;
            _mailScroll.FocusVisualStyle = null;
            _mailScroll.PreviewKeyDown += ListKeyDown;
            var middle = new DockPanel { Background = Brush("PageBackground") };
            DockPanel.SetDock(searchFrame, Dock.Top);
            DockPanel.SetDock(title, Dock.Top);
            middle.Children.Add(searchFrame);
            middle.Children.Add(title);
            middle.Children.Add(new Border { BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 1, 0, 0), Child = _mailScroll });
            var center = new Border { Child = middle, BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 1, 0) };
            Grid.SetColumn(center, 1);
            _columns.Children.Add(center);

            // 右: 上に星付きと下書きの段（上下2段）、境の仕切り、下に読む欄（2026-11-30）
            _right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PinnedDefault), MinHeight = 90 });
            _right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 160 });
            var pinned = new ScrollViewer { Content = _pinnedList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Background = Brush("PageBackground") };
            _right.Children.Add(pinned);
            var split = new GridSplitter
            {
                Height = 5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                ResizeDirection = GridResizeDirection.Rows,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Background = Brush("BorderBrushSoft"),
                Focusable = false,
                ToolTip = "掴んで、スター付きと下書きの段の高さを変える",
            };
            split.DragCompleted += delegate
            {
                var handler = PinnedChanged;
                if (handler != null) handler(_right.RowDefinitions[0].ActualHeight);
            };
            Grid.SetRow(split, 1);
            _right.Children.Add(split);
            var right = new Border { Child = _reader, Background = Brush("PageBackground") };
            Grid.SetRow(right, 2);
            _right.Children.Add(right);
            Grid.SetColumn(_right, 2);
            _columns.Children.Add(_right);

            // 列の幅を変える仕切り（線の上の見えない取っ手）
            foreach (var splitter in new[] { Splitter(0), Splitter(1) })
            {
                splitter.DragCompleted += delegate
                {
                    var handler = ColumnsChanged;
                    if (handler != null) handler(_columns.ColumnDefinitions[0].ActualWidth, _columns.ColumnDefinitions[1].ActualWidth);
                };
                _columns.Children.Add(splitter);
            }
            Children.Add(_columns);
            ShowReaderEmpty("メールを選ぶと、ここに本文が出ます");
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
        public void SetPinnedHeight(double height)
        {
            if (height > 0) _right.RowDefinitions[0].Height = new GridLength(height);
        }

        /// <summary>スター付き・下書きの見出し（名前・数。アイコンは付けない。2026-11-30 の利用者の指摘）。</summary>
        private static UIElement PinnedHead(string title, int count, string tip, bool first)
        {
            var head = new DockPanel { Margin = new Thickness(12, first ? 6 : 10, 12, 3), Background = Brushes.Transparent, ToolTip = tip };
            var number = new TextBlock { Text = count + " 通", FontSize = 12, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(number, Dock.Right);
            head.Children.Add(number);
            head.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });
            return head;
        }

        /// <summary>星付きと下書きを出し直す（全部のアカウントから。上から星付きを日の新しい順に、続けて下書きを保存した新しい順に、間を空けずに）。</summary>
        private void ShowPinned(List<MailAccountState> states)
        {
            var many = states.Count > 1;
            var stars = states.SelectMany(each => each.Starred).Where(hit => hit.Item.Flagged).OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
            var drafts = states.SelectMany(each => each.Drafts).ToList();
            _pinnedList.Children.Clear();
            _pinnedList.Children.Add(PinnedHead("スター付き", stars.Count, "スターを付けたメール（全部のアカウントの、ごみ箱と迷惑メールのほかのフォルダから）。押すと下に本文を出す。★を押すとスターを外す", true));
            foreach (var hit in stars) _pinnedList.Children.Add(PinnedRow(hit, false, many));
            if (stars.Count == 0) _pinnedList.Children.Add(SmallNote("スターを付けたメールはありません（メールの ☆ を押すと付く）"));
            _pinnedList.Children.Add(PinnedHead("下書き", drafts.Count, "下書きのフォルダのメール（全部のアカウント。新しく保存した順）。押すと下に本文を出し、「編集する」で直せる", false));
            foreach (var hit in drafts) _pinnedList.Children.Add(PinnedRow(hit, true, many));
            foreach (var state in states.Where(each => each.DraftsProblem != null)) _pinnedList.Children.Add(SmallNote((states.Count > 1 ? state.Account.Name + ": " : string.Empty) + state.DraftsProblem));
            if (drafts.Count == 0 && !states.Any(each => each.DraftsProblem != null)) _pinnedList.Children.Add(SmallNote("下書きはありません"));
        }

        private static UIElement SmallNote(string text)
        {
            return new TextBlock { Text = text, FontSize = 12, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 2, 12, 4) };
        }

        /// <summary>
        /// 星付き・下書きの段の1行（1行だけ）。星付きは「差出人 - 件名」、下書きは「件名（無ければ（件名なし））- 本文の頭」と日時。押すと下の読む欄に本文を出す。
        /// 星付きの行の★を押すと星を外す。アカウントが2つ以上なら、右にアカウントの名前も出す。
        /// </summary>
        private UIElement PinnedRow(MailHit hit, bool draft, bool many)
        {
            var item = hit.Item;
            var account = hit.Account;
            var folder = hit.Folder;
            var key = Key(account, folder, item.Uid);
            var open = key == _bodyKey;
            var unread = !draft && !item.Seen;

            var line = new DockPanel();
            if (!draft)
            {
                var star = new TextBlock { Text = "\uE735", FontFamily = Icons, FontSize = 12, Foreground = Brushes.Gold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand, ToolTip = "スターを外す" };
                star.MouseLeftButtonDown += (source, e) =>
                {
                    e.Handled = true;
                    if (e.ClickCount > 1) return;
                    Command("unflag", account, folder, item.Uid, item.UidValidity, null, false);
                };
                DockPanel.SetDock(star, Dock.Left);
                line.Children.Add(star);
            }
            var date = new TextBlock { Text = ShortDate(item.Date), FontSize = 11.5, Foreground = unread ? Brush("AccentText") : Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(date, Dock.Right);
            line.Children.Add(date);
            if (many)
            {
                var where = new TextBlock { Text = account, FontSize = 11, Foreground = Brush("TextMuted"), MaxWidth = 90, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                DockPanel.SetDock(where, Dock.Right);
                line.Children.Add(where);
            }
            var subject = string.IsNullOrEmpty(item.Subject) ? "（件名なし）" : item.Subject;
            var head = draft ? subject : (ShortFrom(item.From).Length > 0 ? ShortFrom(item.From) : "（差出人なし）");
            var tail = draft ? (item.Preview ?? string.Empty) : subject;
            var text = new TextBlock { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            text.Inlines.Add(new Run(head) { Foreground = unread || draft ? Brush("TextPrimary") : Brush("SidebarText"), FontWeight = unread ? FontWeights.SemiBold : FontWeights.Normal });
            if (tail.Length > 0) text.Inlines.Add(new Run("  " + tail) { Foreground = Brush("TextMuted") });
            line.Children.Add(text);

            var row = new Border
            {
                Child = line,
                Padding = new Thickness(12, 5, 12, 5),
                Background = open ? Brush("SelectionFill") : Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = subject + "\n" + (draft ? "宛先: " + (item.To ?? string.Empty) : item.From ?? string.Empty) + "\n" + (item.Date ?? string.Empty) + "\n" + account + " / " + hit.FolderName
                          + "\n押すと下に本文を出す" + (draft ? "（「編集する」で直せる）" : string.Empty),
            };
            row.MouseEnter += delegate { if (!open) row.Background = Brush("HoverFill"); };
            row.MouseLeave += delegate { if (!open) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonUp += (source, e) =>
            {
                e.Handled = true;
                var clicked = MailClicked;
                if (clicked == null) return;
                _anchorKey = key;
                clicked(new MailRequest { Account = account, Folder = folder, Uid = item.Uid, Validity = item.UidValidity });
            };
            return row;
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

        /// <summary>覚えていた列の幅に戻す（0 なら標準のまま）。読む欄は残りを取る。</summary>
        public void SetColumns(double folder, double list)
        {
            if (folder > 0) _columns.ColumnDefinitions[0].Width = new GridLength(folder);
            if (list > 0) _columns.ColumnDefinitions[1].Width = new GridLength(list);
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

        /// <summary>「新規作成」「設定」の並び（と、読んでいる間の「読んでいます…」）を返す（OfficeTabs がタブの段に置く）。</summary>
        public FrameworkElement DetachHead()
        {
            DockPanel.SetDock(_head, Dock.Right);
            return _head;
        }

        /// <summary>サーバーと話している間（「読んでいます…」を出す）。</summary>
        public void SetBusy(bool busy)
        {
            _busyText.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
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
            _listTitle.Text = "メール";
            _listCount.Text = string.Empty;
            var text = Link(problem + "。ここを押すか、上の「設定」で、アカウント（サーバー・ユーザー・パスワード）を足してください", () => Raise(SetupRequested));
            text.Margin = new Thickness(14, 10, 10, 10);
            text.TextWrapping = TextWrapping.Wrap;
            _folders.Children.Add(text);
            ShowReaderEmpty("アカウントを足すと、ここにメールが出ます");
        }

        // ---------------------------------------------------------------
        // 出し直す
        // ---------------------------------------------------------------

        private List<MailAccountState> _states = new List<MailAccountState>();
        private Func<string, bool> _selected = key => false;

        /// <summary>読む欄に今出しているものの印（同じなら作り直さない）。</summary>
        private string _readerStamp;

        /// <summary>一覧を、開いた行の所まで動かしたメール（開くメールが変わったときだけ動かす。描き直すたびに動かすと、一覧を自分で動かせなかった）。</summary>
        private string _scrolledKey;

        /// <summary>一覧に並べているメールの順（↑↓で次の・前のメールへ移るため）。</summary>
        private readonly List<Tuple<string, string, uint, uint>> _order = new List<Tuple<string, string, uint, uint>>();

        /// <summary>一覧に並べている行（キーごと。右クリックで選び直したあと、作り直した行でメニューを開くため）。</summary>
        private readonly Dictionary<string, Border> _rows = new Dictionary<string, Border>(StringComparer.Ordinal);
        private string _bodyKey;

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
            ShowPinned(states);
            // 読む欄は、出すメールと中身が変わったときだけ作り直す（選びや星を変えた・裏で読み直しただけで作り直すと、本文の読んでいた位置と選んだ文字が消えた。2026-11-28 のレビュー）
            var stamp = body == null ? null : string.Join("\u0001", body.Key, body.Validity, body.Loaded, body.Draft, body.Subject, body.From, body.To, body.Cc, body.Date,
                                                         (body.Text ?? string.Empty).GetHashCode(), (body.Html ?? string.Empty).GetHashCode(), string.Join("\u0002", body.Attachments));
            if (stamp != null && stamp == _readerStamp) return;
            _readerStamp = stamp;
            if (body != null) ShowReader(body);
            else ShowReaderEmpty("メールを選ぶと、ここに本文が出ます");
        }

        public static string Key(string account, string folder, uint uid)
        {
            return account + "\u0001" + folder + "\u0001" + uid.ToString(CultureInfo.InvariantCulture);
        }

        // ---------------- 左: フォルダ ----------------

        private void ShowFolders(List<MailAccountState> states, string folderKey, Func<string, string, bool> marking)
        {
            _folders.Children.Clear();
            // 一番上の「スター付き」は置かない（2026-11-30。利用者の判断。右の上の「スター付き」でいつも見えるので要らない）
            foreach (var state in states)
            {
                _folders.Children.Add(AccountHead(state));
                foreach (var folder in state.Folders)
                {
                    var key = state.Account.Name + "\u0001" + folder.FullName;
                    _folders.Children.Add(FolderRow(state.Account.Name, folder, key == folderKey, marking(state.Account.Name, folder.FullName), RoleIcon(folder.Role)));
                }
            }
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

        /// <summary>name が parent の中のフォルダか（区切りの字はサーバーのもの）。</summary>
        private static bool IsInside(string name, string parent, char separator)
        {
            return separator != '\0' && name.Length > parent.Length + 1 && name.StartsWith(parent, StringComparison.Ordinal) && name[parent.Length] == separator;
        }

        private UIElement AccountHead(MailAccountState state)
        {
            var panel = new StackPanel { Margin = new Thickness(14, 14, 10, 4), Background = Brushes.Transparent };
            if (!state.AuthFailed && state.Folders.Count > 0)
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
            panel.Children.Add(new TextBlock
            {
                Text = state.Account.Name,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("SidebarHeaderText"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = state.Account.User + " @ " + state.Account.Host,
            });
            if (state.Problem != null)
            {
                panel.Children.Add(new TextBlock { Text = state.Problem, FontSize = 12, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
                if (state.AuthFailed || state.Folders.Count == 0)
                {
                    var account = state.Account.Name;
                    var link = Link("パスワードを入れる", () =>
                    {
                        var requested = PasswordRequested;
                        if (requested != null) requested(account);
                    });
                    link.FontSize = 12;
                    link.Margin = new Thickness(0, 3, 0, 0);
                    panel.Children.Add(link);
                }
            }
            return panel;
        }

        /// <summary>フォルダの行のポップアップ: サーバー上の名前・サーバーの印・役をどう選んだか・操作。</summary>
        private static string FolderTip(MailFolderInfo folder)
        {
            var text = "サーバー上の名前: " + folder.FullName
                       + "\nサーバーの印: " + (string.IsNullOrEmpty(folder.Marks) ? "なし" : folder.Marks);
            if (folder.Role != null && folder.Role != "inbox")
                text += "\n役: " + folder.Name + "（" + (folder.RoleSource == "設定" ? "設定の「特別なフォルダ」で指定"
                                                         : folder.RoleSource == "サーバーの印" ? "サーバーの印から選んだ"
                                                         : "よくある名前から選んだ。違えば設定の「特別なフォルダ」で指定する") + "）";
            return text + (folder.Selectable ? "\nメールをここへドラッグすると移す。右クリックで「すべて既読にする」・フォルダを作る・名前を変える・移動・削除" : "\n入れ物だけのフォルダ（メールは無い）");
        }

        private UIElement FolderRow(string account, MailFolderInfo folder, bool chosen, bool marking, string icon)
        {
            var starredRow = account == null;
            var content = new DockPanel();
            var glyph = new TextBlock { Text = icon, FontFamily = Icons, FontSize = 14, Width = 24, Foreground = starredRow ? Brushes.Gold : chosen ? Brush("SidebarTextActive") : Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(glyph, Dock.Left);
            content.Children.Add(glyph);
            var unread = !starredRow && folder.Unread > 0 && !marking;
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
                FontWeight = unread || chosen ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = chosen || unread ? Brush("SidebarTextActive") : folder.Selectable ? Brush("SidebarText") : Brush("TextMuted"),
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
                Padding = new Thickness(8 + 14 * folder.Depth, 5, 8, 5),
                CornerRadius = new CornerRadius(4),
                Background = chosen ? Brush("SelectionFill") : Brushes.Transparent,
                ToolTip = starredRow ? "スターを付けたメール（全部のアカウントの、ごみ箱と迷惑メールのほかのフォルダから）" : FolderTip(folder),
                Cursor = folder.Selectable ? Cursors.Hand : null,
                AllowDrop = !starredRow && folder.Selectable,
            };
            row.MouseEnter += delegate { if (!chosen) row.Background = Brush("HoverFill"); };
            row.MouseLeave += delegate { if (!chosen) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1 || !folder.Selectable) return;
                var toggled = FolderToggled;
                if (toggled != null) toggled(account, folder.FullName);
            };
            if (starredRow) return row;

            var menu = new ContextMenu();
            if (folder.Selectable)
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
            AddFolderMenu(menu, account, folder);
            row.ContextMenu = menu;
            if (!folder.Selectable) return row;

            // メールをドラッグして離すと、このフォルダへ移す（同じアカウントで、別のフォルダから来たときだけ）
            DragEventHandler over = (sender, e) =>
            {
                e.Handled = true;
                var keys = e.Data.GetDataPresent(DragFormat) ? e.Data.GetData(DragFormat) as string : null;
                var ok = keys != null && keys.StartsWith(account + "\u0001", StringComparison.Ordinal) && !keys.StartsWith(account + "\u0001" + folder.FullName + "\u0001", StringComparison.Ordinal);
                e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
                row.Background = ok ? Brush("AccentFillHover") : chosen ? Brush("SelectionFill") : Brushes.Transparent;
            };
            row.DragEnter += over;
            row.DragOver += over;
            row.DragLeave += delegate { row.Background = chosen ? Brush("SelectionFill") : Brushes.Transparent; };
            row.Drop += (sender, e) =>
            {
                e.Handled = true;
                row.Background = chosen ? Brush("SelectionFill") : Brushes.Transparent;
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
            _order.Clear();
            _rows.Clear();
            if (search != null)
            {
                _listTitle.Text = "「" + search.Text + "」";
                _listCount.Text = search.Running ? "探しています…" : search.Hits.Count + " 通";
                if (search.Problem != null) _mails.Children.Add(Note(search.Problem));
                foreach (var hit in search.Hits) _mails.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item));
                if (!search.Running && search.Hits.Count == 0 && search.Problem == null) _mails.Children.Add(Note("見つかりませんでした"));
                return;
            }
            if (folderKey == StarredKey)
            {
                var hits = states.SelectMany(each => each.Starred).Where(hit => hit.Item.Flagged).OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
                _listTitle.Text = "スター付き";
                _listCount.Text = hits.Count + " 通";
                foreach (var hit in hits) _mails.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item));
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
            _listCount.Text = info == null ? string.Empty : (info.Unread > 0 ? "未読 " + info.Unread + " ・ " : string.Empty) + "全 " + info.Count + " 通";
            if (page == null || (page.Loading && page.Items.Count == 0))
            {
                _mails.Children.Add(Note("読んでいます…"));
                return;
            }
            if (page.Problem != null) _mails.Children.Add(Note(page.Problem));
            var count = Math.Min(page.Shown, page.Items.Count);
            for (var i = 0; i < count; i++) _mails.Children.Add(MailRow(account, name, null, page.Items[i]));
            if (page.Items.Count > count)
            {
                var more = Link("さらに出す（あと " + (page.Items.Count - count) + " 通）", () =>
                {
                    var requested = MoreRequested;
                    if (requested != null) requested(account, name);
                });
                more.Margin = new Thickness(14, 10, 10, 14);
                _mails.Children.Add(more);
            }
            else if (page.Items.Count == 0 && page.Problem == null) _mails.Children.Add(Note("メールはありません"));
        }

        private Point _pressedAt;
        private string _pressedKey;

        /// <summary>
        /// メールの行（2行）: 1行目に差出人（未読は白の太字）と日時と星、2行目に件名と印（添付・返信済み）。未読は左の端に青い線。
        /// place があれば（探した結果・星付き）、2行目の右にアカウントとフォルダも出す。
        /// </summary>
        private UIElement MailRow(string account, string folder, string place, MailItem item)
        {
            var key = Key(account, folder, item.Uid);
            _order.Add(Tuple.Create(account, folder, item.Uid, item.UidValidity));
            var open = key == _bodyKey;
            // 選んだ色は選びに入っているメールだけ（開いているが選びから外したメールは薄い色。Delete で消えるものと色を合わせる。2026-11-28 のレビュー）
            var chosen = _selected(key);
            var unread = !item.Seen;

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
            var sender = ShortFrom(item.From);
            first.Children.Add(new TextBlock
            {
                Text = sender.Length > 0 ? sender : "（差出人なし）",
                FontSize = 13,
                FontWeight = unread ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = unread || chosen ? Brush("SidebarTextActive") : Brush("TextPrimary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var second = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
            if (place != null)
            {
                var where = new TextBlock { Text = place, FontSize = 11, Foreground = Brush("TextMuted"), Margin = new Thickness(8, 0, 0, 0), MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(where, Dock.Right);
                second.Children.Add(where);
            }
            if (item.Attached) second.Children.Add(Mark("", "添付あり（右の読む欄に、添付の名前と「開く」「保存」が出る）"));
            if (item.Answered) second.Children.Add(Mark("", "返信済み"));
            second.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(item.Subject) ? "（件名なし）" : item.Subject,
                FontSize = 12.5,
                Foreground = unread ? Brush("TextPrimary") : Brush("SidebarText"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var lines = new StackPanel();
            lines.Children.Add(first);
            lines.Children.Add(second);
            var row = new Border
            {
                Child = lines,
                Padding = new Thickness(13, 8, 12, 8),
                BorderBrush = unread ? Brush("AccentBrush") : Brushes.Transparent,
                BorderThickness = new Thickness(3, 0, 0, 0),
                Background = chosen ? Brush("SelectionFill") : open ? Brush("CenterHover") : Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = (item.Subject ?? string.Empty) + "\n" + (item.From ?? string.Empty) + "\n" + (item.Date ?? string.Empty)
                          + "\n押すと右に本文を出す（未読ならサーバーでも既読にする）。ダブルクリックで大きく見る（下書きなら書く画面で開く）。Ctrl を押しながらで選びに足す・外す。Shift を押しながらで範囲を選ぶ。↑↓で前後のメール、Delete で削除。右クリックで返信・移動・削除など。フォルダへドラッグすると移す",
            };
            var line = new Border { Child = row, BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 0, 1) };
            row.MouseEnter += delegate { if (!chosen) row.Background = Brush("HoverFill"); };
            row.MouseLeave += delegate { if (!chosen) row.Background = open ? Brush("CenterHover") : Brushes.Transparent; };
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
            row.ContextMenu = Menu(account, folder, item);
            _rows[key] = row;
            // 右クリックした行が選びに入っていなければ、その行だけを選び直してからメニューを出す（開いているメールは替えない。
            // 前は選んだ色が別のメールに残ったまま、右クリックした行に効いた。2026-11-30 の利用者の指摘）。選び直すと一覧を作り直すので、新しい行でメニューを開き直す
            row.ContextMenuOpening += (source, e) =>
            {
                if (_selected(key)) return;
                var clicked = MailClicked;
                if (clicked == null) return;
                e.Handled = true;
                _anchorKey = key;
                clicked(new MailRequest { Account = account, Folder = folder, Uid = item.Uid, Validity = item.UidValidity, Range = new List<Tuple<string, uint>> { Tuple.Create(key, item.UidValidity) } });
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Border again;
                    if (!_rows.TryGetValue(key, out again) || again.ContextMenu == null || !again.IsVisible) return;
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

        /// <summary>↑↓で前後のメールへ、Delete で削除（一覧にキーボードがあるとき）。</summary>
        private void ListKeyDown(object sender, KeyEventArgs e)
        {
            if (_order.Count == 0) return;
            var at = _order.FindIndex(item => Key(item.Item1, item.Item2, item.Item3) == _bodyKey);
            if (e.Key == System.Windows.Input.Key.Down || e.Key == System.Windows.Input.Key.Up)
            {
                e.Handled = true;
                var next = at < 0 ? 0 : Math.Max(0, Math.Min(_order.Count - 1, at + (e.Key == System.Windows.Input.Key.Down ? 1 : -1)));
                if (next == at) return;
                var target = _order[next];
                _anchorKey = Key(target.Item1, target.Item2, target.Item3);   // ↑↓で開いたメールを、Shift の基点にする（2026-11-30 のレビュー）
                var clicked = MailClicked;
                if (clicked != null) clicked(new MailRequest { Account = target.Item1, Folder = target.Item2, Uid = target.Item3, Validity = target.Item4 });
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
            if (info != null && info.Role == "drafts") add("編集する", "edit");
            add("返信", "reply");
            add("全員に返信", "replyAll");
            add("転送", "forward");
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
            // メーラーを閉じた・隠れたら（Alt+C などで）閉じる（浮いたまま残り、押すと見えない所で登録した。2026-11-29 のレビュー）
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

        // ---------------- 右: 読む欄 ----------------

        private void ShowReaderEmpty(string text)
        {
            _shownBody = null;
            if (text != "メールを選ぶと、ここに本文が出ます") _readerStamp = null;
            var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            panel.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 40, Foreground = Brush("BorderBrushSoft"), HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = text, Foreground = Brush("TextMuted"), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 360, TextAlignment = TextAlignment.Center });
            _reader.Content = panel;
        }

        private void ShowReader(MailBodyView body)
        {
            _shownBody = body.Loaded ? body : null;
            if (!body.Loaded)
            {
                ShowReaderEmpty(body.Text ?? "読んでいます…");
                return;
            }
            var first = body.Key.IndexOf('\u0001');
            var last = body.Key.LastIndexOf('\u0001');
            var account = body.Key.Substring(0, first);
            var folder = body.Key.Substring(first + 1, last - first - 1);
            var uid = uint.Parse(body.Key.Substring(last + 1), CultureInfo.InvariantCulture);
            var root = new DockPanel();

            // 操作の段
            var bar = new WrapPanel { Margin = new Thickness(16, 10, 16, 2) };
            if (body.Draft) bar.Children.Add(ActionButton("", "編集する", () => Command("edit", account, folder, uid, body.Validity, null, false)));
            bar.Children.Add(ActionButton("", "返信", () => Command("reply", account, folder, uid, body.Validity, null, false)));
            bar.Children.Add(ActionButton("", "全員に返信", () => Command("replyAll", account, folder, uid, body.Validity, null, false)));
            bar.Children.Add(ActionButton("", "転送", () => Command("forward", account, folder, uid, body.Validity, null, false)));
            // カレンダーに登録（2026-11-29。利用者の希望）: 小さなカレンダーで日を選ぶと、写しを保存して予定に入れる（MainWindow）
            var calendarButton = ActionButton("\uE787", "カレンダーに登録", null);
            calendarButton.Click += delegate { PickCalendarDate(calendarButton, account, folder, uid, body.Validity); };
            bar.Children.Add(calendarButton);
            bar.Children.Add(ActionButton("", "未読にする", () => Command("unseen", account, folder, uid, body.Validity, null, false)));
            if (_states.Any(entry => entry.Account.Name == account))
            {
                var moveButton = ActionButton("", "移動", null);
                moveButton.Click += delegate
                {
                    var state = _states.FirstOrDefault(entry => entry.Account.Name == account);   // 押したときのフォルダの一覧で
                    if (state == null) return;
                    var menu = new ContextMenu { PlacementTarget = moveButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                    var move = MoveMenu(state, account, folder, uid, body.Validity, false);
                    foreach (var entry in move.Items.Cast<object>().ToList())
                    {
                        move.Items.Remove(entry);
                        menu.Items.Add(entry);
                    }
                    menu.IsOpen = true;
                };
                bar.Children.Add(moveButton);
            }
            bar.Children.Add(ActionButton("", "削除", () => Command("delete", account, folder, uid, body.Validity, null, false)));
            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);

            // 見出し: 件名・差出人（頭文字の丸）・宛先・日時・添付
            var head = new StackPanel { Margin = new Thickness(24, 10, 24, 14) };
            head.Children.Add(Selectable(string.IsNullOrEmpty(body.Subject) ? "（件名なし）" : body.Subject, 19, FontWeights.SemiBold, Brush("TextPrimary")));
            var fromRow = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
            var name = ShortFrom(body.From);
            var avatar = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = AvatarFill(body.From ?? string.Empty),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?", Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            DockPanel.SetDock(avatar, Dock.Left);
            fromRow.Children.Add(avatar);
            var date = new TextBlock { Text = body.Date ?? string.Empty, FontSize = 12, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 2, 0, 0) };
            DockPanel.SetDock(date, Dock.Right);
            fromRow.Children.Add(date);
            var who = new StackPanel();
            who.Children.Add(Selectable(body.From ?? string.Empty, 13, FontWeights.SemiBold, Brush("TextPrimary")));
            if (!string.IsNullOrEmpty(body.To)) who.Children.Add(Selectable("宛先: " + body.To, 12, FontWeights.Normal, Brush("TextMuted")));
            if (!string.IsNullOrEmpty(body.Cc)) who.Children.Add(Selectable("CC: " + body.Cc, 12, FontWeights.Normal, Brush("TextMuted")));
            fromRow.Children.Add(who);
            head.Children.Add(fromRow);
            if (body.Attachments.Count > 0)
            {
                var files = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
                for (var i = 0; i < body.Attachments.Count; i++) files.Children.Add(Chip(body.Attachments[i], i));
                head.Children.Add(files);
            }
            // HTML のメールは、見出しの下に HTML のまま見せる（2026-11-29。利用者の希望）。HTML の欄は自分でスクロールするので、見出しは上に置き、多ければ見出しだけでスクロールする
            if (body.Html != null && !_htmlFailed && !_asText.Contains(AllowKey(body)))
            {
                _lastBody = body;
                var headScroll = new ScrollViewer { Content = head, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
                DockPanel.SetDock(headScroll, Dock.Top);
                root.Children.Add(headScroll);
                var allowed = _remoteAllowed.Contains(AllowKey(body));
                var strip = new DockPanel { Margin = new Thickness(24, 0, 24, 8) };
                var asText = Link("文字で見る", () =>
                {
                    _asText.Add(AllowKey(body));
                    _readerStamp = null;
                    ShowReader(body);
                });
                asText.FontSize = 12;
                DockPanel.SetDock(asText, Dock.Right);
                strip.Children.Add(asText);
                if (!allowed && MailHtml.HasRemote(body.Html))
                {
                    var show = Link("表示する", () =>
                    {
                        _remoteAllowed.Add(AllowKey(body));
                        _readerStamp = null;
                        ShowReader(body);
                    });
                    show.FontSize = 12;
                    show.Margin = new Thickness(8, 0, 0, 0);
                    var note = new StackPanel { Orientation = Orientation.Horizontal };
                    note.Children.Add(new TextBlock { Text = "外部の画像を表示していません（表示すると、開いたことが送り主に知られることがあります）", FontSize = 12, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center });
                    note.Children.Add(show);
                    strip.Children.Add(note);
                }
                else strip.Children.Add(new TextBlock());
                DockPanel.SetDock(strip, Dock.Top);
                root.Children.Add(strip);
                var view = HtmlView;
                var holder = view.Parent as Panel;
                if (holder != null) holder.Children.Remove(view);
                root.Children.Add(view);
                view.Show(body.Html, body.Inline, allowed);
                _reader.Content = root;
                return;
            }
            // 「HTML で見る」は、HTML のときの「文字で見る」と同じ所（本文の上の段の右）に出す（2026-11-29。利用者の指摘。前は見出しの中の左に出ていた）
            UIElement backRow = null;
            if (body.Html != null && _asText.Contains(AllowKey(body)) && !_htmlFailed)
            {
                var back = Link("HTML で見る", () =>
                {
                    _asText.Remove(AllowKey(body));
                    _readerStamp = null;
                    ShowReader(body);
                });
                back.FontSize = 12;
                back.HorizontalAlignment = HorizontalAlignment.Right;
                backRow = new Border { Margin = new Thickness(24, 0, 24, 8), Child = back };
            }

            // 件名・差出人・宛先・添付・本文を、まとめて1つのスクロールにする（宛先や添付が多いと、上の部分だけで欄を使い切り、本文や添付の下に届かなかった。2026-11-28 のレビュー）。
            // 操作の段だけは上に残す
            var flow = new StackPanel();
            flow.Children.Add(head);
            if (backRow != null) flow.Children.Add(backRow);
            flow.Children.Add(new Border { Height = 1, Background = Brush("BorderBrushSoft"), Margin = new Thickness(24, 0, 24, 0) });
            var text = body.Text ?? string.Empty;
            if (text.Length > 60000) text = text.Substring(0, 60000) + "\n…（続きは手元の .txt・.eml で）";
            flow.Children.Add(new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Brush("TextPrimary"),
                FontSize = 13.5,
                Padding = new Thickness(24, 16, 24, 24),
                SelectionBrush = Theme.Selection,
            });
            root.Children.Add(new ScrollViewer { Content = flow, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false });
            _reader.Content = root;
        }

        private MailHtmlView _htmlView;
        /// <summary>WebView2 を使えなかった（以後は文字だけを出す）。</summary>
        private bool _htmlFailed;
        private MailBodyView _lastBody;
        /// <summary>Shift での範囲選択の基点（最後に Shift なしで押したメールのキー）。</summary>
        private string _anchorKey;
        /// <summary>今読む欄に出しているメール（何も出していなければ null）。</summary>
        private MailBodyView _shownBody;
        /// <summary>外部の画像を「表示する」を押したメール（キー。アプリを閉じるまで覚える）。</summary>
        private readonly HashSet<string> _remoteAllowed = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>「文字で見る」にしたメール（キー）。</summary>
        private readonly HashSet<string> _asText = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>「表示する」「文字で見る」を覚えるキー（UIDVALIDITY も入れる。番号の振り直しで同じ UID の別のメールに許可が効いた。2026-11-29 の別のスレッドのレビュー）。</summary>
        private static string AllowKey(MailBodyView body)
        {
            return body.Key + "\u0001" + body.Validity.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>HTML のメールを見せる欄（1つを使い回す）。</summary>
        private MailHtmlView HtmlView
        {
            get
            {
                if (_htmlView == null)
                {
                    _htmlView = new MailHtmlView();
                    _htmlView.Failed += problem =>
                    {
                        _htmlFailed = true;
                        _readerStamp = null;
                        // 今出しているメールが HTML で出したものなら、それを文字で出し直す（遅れて届いたときに、もう出していない古いメールを出し直した。2026-11-29 の別のスレッドのレビュー）
                        if (_lastBody != null && ReferenceEquals(_lastBody, _shownBody)) ShowReader(_lastBody);
                        Notice(problem);
                    };
                }
                return _htmlView;
            }
        }

        private static TextBox Selectable(string text, double size, FontWeight weight, Brush foreground)
        {
            return new TextBox { Text = text, FontSize = size, FontWeight = weight, Foreground = foreground, Background = Brushes.Transparent, BorderThickness = new Thickness(0), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 2), SelectionBrush = Theme.Selection };
        }

        /// <summary>差出人ごとに決まる、頭文字の丸の色（同じ人はいつも同じ色）。</summary>
        private static Brush AvatarFill(string from)
        {
            var colors = new[] { "#4A7CE8", "#3E9C82", "#9A6BD8", "#C7744A", "#3A8FB5", "#B2557A", "#6A8F3A", "#8A6F3E" };
            var hash = 0;
            foreach (var c in from) hash = unchecked(hash * 31 + c);
            return (Brush)new BrushConverter().ConvertFromString(colors[(hash & 0x7FFFFFFF) % colors.Length]);
        }

        /// <summary>操作のボタン（アイコンと字）。</summary>
        internal static Button ActionButton(string glyph, string text, System.Action click)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button { Content = panel, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 4, 4), Focusable = false };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) button.Style = style;
            if (click != null) button.Click += delegate { click(); };
            return button;
        }

        /// <summary>添付の札（クリップ・名前・開く・保存）。</summary>
        private UIElement Chip(string name, int index)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 13, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            panel.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name });
            var open = Link("開く", () => Attachment(index, true));
            open.Margin = new Thickness(12, 0, 0, 0);
            open.FontSize = 12;
            var save = Link("保存", () => Attachment(index, false));
            save.Margin = new Thickness(8, 0, 0, 0);
            save.FontSize = 12;
            panel.Children.Add(open);
            panel.Children.Add(save);
            return new Border
            {
                Child = panel,
                Background = Brush("SidebarBackground"),
                BorderBrush = Brush("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 8, 8),
            };
        }

        private void Attachment(int index, bool open)
        {
            var requested = AttachmentRequested;
            if (requested != null) requested(index, open);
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
