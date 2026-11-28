using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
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

    /// <summary>開いている本文（1通だけ）。</summary>
    public sealed class MailBodyView
    {
        public string Key;
        public string Text;
        public List<string> Attachments = new List<string>();
        /// <summary>読めた（返信などのボタンを出す）。</summary>
        public bool Loaded;
        /// <summary>下書きのフォルダのメール（「編集する」を出す）。</summary>
        public bool Draft;
        /// <summary>どこで押したか（"starred" なら星の段の行の下に、ほかはフォルダの一覧の行の下に開く。同じメールが両方に並ぶため）。</summary>
        public string Place;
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
    /// 自前のメーラーの一覧（2026-11-28。利用者の判断。SPEC 23章）。COM のエクスプローラの「メール」のタブに出す（Outlook の隣。移るまで見比べられるように）。
    /// アカウントを見出しに、フォルダを字下げして並べ（未読があれば白の太字と数）、フォルダを押すとメールを新しい順に並べる。メールを押すと、すぐ下に本文を開く。
    /// メールの右クリックで返信・既読・移動・削除など、メールをフォルダへドラッグして移す。上の欄で探す。
    /// 中身は MailLink が決め、ここは出すだけ（出すたびに作り直す）。画面だけで、AI には渡さない。
    /// </summary>
    public sealed class MailListView : DockPanel
    {
        public const int PageSize = 50;

        private const string DragFormat = "TsuzuriMailKeys";

        private readonly StackPanel _list = new StackPanel();
        private readonly ScrollViewer _scroll = new ScrollViewer();
        private readonly DockPanel _head;
        private readonly StackPanel _buttons;
        private readonly Button _sync;
        private readonly TextBlock _notice;
        private readonly TextBox _searchBox;

        /// <summary>「最新にする」を押した。</summary>
        public event Action RefreshRequested;
        /// <summary>「新規作成」を押した。</summary>
        public event Action ComposeRequested;
        /// <summary>「設定」を押した・設定が無い知らせを押した（設定の窓を開く）。</summary>
        public event Action SetupRequested;
        /// <summary>ごみ箱の「空にする」を押した。</summary>
        public event Action<string, string> EmptyRequested;
        /// <summary>アカウントの「パスワードを入れる」を押した。</summary>
        public event Action<string> PasswordRequested;
        /// <summary>フォルダを押した（アカウントの名前・フォルダ）。</summary>
        public event Action<string, string> FolderToggled;
        /// <summary>メールを押した（アカウントの名前・フォルダ・UID・Ctrl を押しながらか）。</summary>
        public event Action<string, string, uint, bool> MailClicked;
        /// <summary>メールへの頼み（"reply"・"replyAll"・"forward"・"seen"・"unseen"・"flag"・"unflag"（星）・"delete"・"edit"・"move" と、アカウント・フォルダ・UID、移す先）。</summary>
        public event Action<string, string, string, uint, string> MailCommand;
        /// <summary>添付を開く・保存する（添付の番号・開くか）。</summary>
        public event Action<int, bool> AttachmentRequested;
        /// <summary>「さらに出す」を押した。</summary>
        public event Action<string, string> MoreRequested;
        /// <summary>フォルダの「既読にする」を押した。</summary>
        public event Action<string, string> MarkAllRequested;
        /// <summary>探す（空ならやめる）。</summary>
        public event Action<string> SearchRequested;

        public MailListView()
        {
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            var compose = new Button
            {
                Content = "新規作成",
                FontSize = 12,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 4, 0),
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "新しいメールを書く",
            };
            if (style != null) compose.Style = style;
            compose.Click += delegate
            {
                var requested = ComposeRequested;
                if (requested != null) requested();
            };
            _sync = new Button
            {
                Content = "最新にする",
                FontSize = 12,
                Padding = new Thickness(6, 2, 6, 2),
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "サーバーからフォルダの一覧と未読の数を読み直し、開いているフォルダのメールを手元に合わせる（5 分ごとにも裏で読む）",
            };
            if (style != null) _sync.Style = style;
            _sync.Click += delegate
            {
                var requested = RefreshRequested;
                if (requested != null) requested();
            };
            var settings = new Button
            {
                Content = "設定",
                FontSize = 12,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(4, 0, 0, 0),
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "アカウント（サーバー・ユーザー・パスワード・フォルダの根・送る先・署名など）を足す・直す",
            };
            if (style != null) settings.Style = style;
            settings.Click += delegate
            {
                var requested = SetupRequested;
                if (requested != null) requested();
            };
            _buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _buttons.Children.Add(compose);
            _buttons.Children.Add(_sync);
            _buttons.Children.Add(settings);
            DockPanel.SetDock(_buttons, Dock.Right);
            _head = new DockPanel { Margin = new Thickness(12, 0, 6, 0), Height = 28 };
            _head.Children.Add(_buttons);
            _head.Children.Add(new TextBlock { Text = "メール", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("SidebarText"), VerticalAlignment = VerticalAlignment.Center });
            DockPanel.SetDock(_head, Dock.Top);
            Children.Add(_head);

            // 探す欄（Enter で探す。Esc か × でやめる）。見た目は本文の上の検索の段と同じ（ラベル「検索」・枠の無い欄・下の線。2026-11-28。利用者の指摘）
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
            var clear = new Button
            {
                Content = "\uE711",
                ToolTip = "探すのをやめる",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11,
                Padding = new Thickness(7, 0, 7, 0),
                Margin = new Thickness(1, 3, 1, 3),
                MinWidth = 22,
                Visibility = Visibility.Hidden,
                Focusable = false,
            };
            if (style != null) clear.Style = style;
            clear.Click += delegate
            {
                _searchBox.Text = string.Empty;
                Search(string.Empty);
                _searchBox.Focus();
            };
            _searchBox.TextChanged += delegate { clear.Visibility = _searchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Hidden; };
            _searchBox.KeyDown += (sender, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                {
                    e.Handled = true;
                    Search(_searchBox.Text.Trim());
                }
                else if (e.Key == System.Windows.Input.Key.Escape)
                {
                    e.Handled = true;
                    _searchBox.Text = string.Empty;
                    Search(string.Empty);
                }
            };
            var searchLabel = new TextBlock { Text = "検索", FontSize = 12, Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 10, 0) };
            var searchRow = new DockPanel { Margin = new Thickness(8, 0, 8, 0) };
            DockPanel.SetDock(searchLabel, Dock.Left);
            DockPanel.SetDock(clear, Dock.Right);
            searchRow.Children.Add(searchLabel);
            searchRow.Children.Add(clear);
            searchRow.Children.Add(_searchBox);
            var searchArea = new Border
            {
                Height = 32,
                Background = Theme.Background,
                BorderBrush = Theme.Divider,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = searchRow,
            };
            DockPanel.SetDock(searchArea, Dock.Top);
            Children.Add(searchArea);

            _notice = new TextBlock { Margin = new Thickness(12, 2, 8, 4), Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            DockPanel.SetDock(_notice, Dock.Top);
            Children.Add(_notice);

            _scroll.Content = _list;
            _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _scroll.Focusable = false;
            Children.Add(_scroll);
        }

        private void Search(string text)
        {
            var requested = SearchRequested;
            if (requested != null) requested(text);
        }

        /// <summary>見出しの段を外し、「新規作成」「最新にする」の並びを返す（OfficeTabs がタブの段に置く）。</summary>
        public FrameworkElement DetachHead()
        {
            Children.Remove(_head);
            _head.Children.Remove(_buttons);
            DockPanel.SetDock(_buttons, Dock.Right);
            return _buttons;
        }

        /// <summary>サーバーと話している間（ボタンを押せなくする）。</summary>
        public void SetBusy(bool busy)
        {
            _sync.IsEnabled = !busy;
            _sync.Content = busy ? "読んでいます…" : "最新にする";
        }

        /// <summary>一番上の段に知らせを出す（null で消す）。</summary>
        public void Notice(string text)
        {
            _notice.Text = text ?? string.Empty;
            _notice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>設定が無い・使えない（押すと mail.json のひな形を作って開く）。</summary>
        public void ShowSetup(string problem)
        {
            _list.Children.Clear();
            var text = Link(problem + "。ここを押すか、上の「設定」で、アカウント（サーバー・ユーザー・パスワード）を足してください", delegate
            {
                var requested = SetupRequested;
                if (requested != null) requested();
            });
            text.Margin = new Thickness(12, 8, 8, 8);
            text.TextWrapping = TextWrapping.Wrap;
            _list.Children.Add(text);
        }

        // ---------------------------------------------------------------
        // 出し直す
        // ---------------------------------------------------------------

        private List<MailAccountState> _states = new List<MailAccountState>();
        private Func<string, bool> _selected = key => false;
        private Func<string, string, bool> _isOpen = (account, folder) => false;
        private Func<string, string, MailFolderPage> _pageOf = (account, folder) => null;
        private Func<string, string, bool> _marking = (account, folder) => false;

        /// <summary>最後にメールを押した段（"starred"・"list"・"search"）。MailLink が本文をどこに開くかに使う。</summary>
        public string ClickedPlace { get; private set; }

        /// <summary>
        /// 一覧を出し直す。search があれば探した結果だけを出す。isOpen はフォルダを開いているか、pageOf は開いたフォルダのメール、
        /// marking は「既読にしています」のフォルダ、selected は選んでいるメール（キー）、body は開いている本文。
        /// </summary>
        public void Show(List<MailAccountState> states, Func<string, string, bool> isOpen, Func<string, string, MailFolderPage> pageOf, Func<string, string, bool> marking,
                         Func<string, bool> selected, MailBodyView body, MailSearchView search)
        {
            _states = states;
            _selected = selected;
            _isOpen = isOpen;
            _pageOf = pageOf;
            _marking = marking;
            _list.Children.Clear();
            if (search != null)
            {
                ShowSearch(search, body);
                return;
            }
            ShowStarred(states, body);
            foreach (var state in states)
            {
                var name = state.Account.Name;
                _list.Children.Add(AccountRow(state));
                foreach (var folder in state.Folders)
                {
                    var open = folder.Selectable && isOpen(name, folder.FullName);
                    _list.Children.Add(FolderRow(name, folder, open, marking(name, folder.FullName)));
                    if (!open) continue;
                    var page = pageOf(name, folder.FullName);
                    var indent = 34 + 14 * folder.Depth + 18;
                    if (page == null || (page.Loading && page.Items.Count == 0))
                    {
                        _list.Children.Add(Note("読んでいます…", indent));
                        continue;
                    }
                    if (page.Problem != null) _list.Children.Add(Note(page.Problem, indent));
                    var count = Math.Min(page.Shown, page.Items.Count);
                    for (var i = 0; i < count; i++)
                    {
                        var item = page.Items[i];
                        var key = Key(name, folder.FullName, item.Uid);
                        var isBody = body != null && key == body.Key && body.Place != "starred";
                        _list.Children.Add(MailRow(name, folder.FullName, null, item, indent, isBody, "list"));
                        if (isBody) _list.Children.Add(BodyPanel(body, name, folder.FullName, item.Uid, indent));
                    }
                    if (page.Items.Count > count) _list.Children.Add(MoreRow(name, folder.FullName, page.Items.Count - count, indent));
                    else if (page.Items.Count == 0 && page.Problem == null) _list.Children.Add(Note("メールはありません", indent));
                }
            }
        }

        /// <summary>星の段を開いているか（初めは開いている）。</summary>
        private bool _starredOpen = true;

        /// <summary>
        /// 一番上の「★ 星（n）」の段（2026-11-28。利用者の希望。Outlook の一覧の星と同じく、星を付けたメールを上にまとめる）。
        /// 星はサーバーの旗（\Flagged）なので、ほかのメーラーの旗とも同じ。全部のアカウントの、ごみ箱と迷惑メールのほかのフォルダから、日時の新しい順に。
        /// </summary>
        private void ShowStarred(List<MailAccountState> states, MailBodyView body)
        {
            var hits = states.SelectMany(state => state.Starred).Where(hit => hit.Item.Flagged).OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
            if (hits.Count == 0) return;
            var head = new DockPanel { Margin = new Thickness(10, 6, 8, 2), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "押すと開け閉めする" };
            var arrow = Arrow(_starredOpen, true);
            DockPanel.SetDock(arrow, Dock.Left);
            head.Children.Add(arrow);
            head.Children.Add(new TextBlock { Text = "★ 星（" + hits.Count + "）", FontSize = 14, Foreground = Brush("SidebarText"), VerticalAlignment = VerticalAlignment.Center });
            head.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                _starredOpen = !_starredOpen;
                Show(_states, _isOpen, _pageOf, _marking, _selected, body, null);
            };
            _list.Children.Add(head);
            if (!_starredOpen) return;
            foreach (var hit in hits)
            {
                var key = Key(hit.Account, hit.Folder, hit.Item.Uid);
                var isBody = body != null && key == body.Key && body.Place == "starred";
                _list.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item, 34, isBody, "starred"));
                if (isBody) _list.Children.Add(BodyPanel(body, hit.Account, hit.Folder, hit.Item.Uid, 34));
            }
        }

        private void ShowSearch(MailSearchView search, MailBodyView body)
        {
            var head = new DockPanel { Margin = new Thickness(12, 6, 8, 4) };
            var close = Link("探すのをやめる", delegate
            {
                _searchBox.Text = string.Empty;
                Search(string.Empty);
            });
            DockPanel.SetDock(close, Dock.Right);
            head.Children.Add(close);
            head.Children.Add(new TextBlock
            {
                Text = "「" + search.Text + "」" + (search.Running ? " を探しています…" : " の結果: " + search.Hits.Count + " 通（フォルダごとに新しい 200 通まで）"),
                Foreground = Brush("SidebarText"),
                TextWrapping = TextWrapping.Wrap,
            });
            _list.Children.Add(head);
            if (search.Problem != null) _list.Children.Add(Note(search.Problem, 0));
            foreach (var hit in search.Hits)
            {
                var key = Key(hit.Account, hit.Folder, hit.Item.Uid);
                var isBody = body != null && key == body.Key;
                _list.Children.Add(MailRow(hit.Account, hit.Folder, hit.Account + " / " + hit.FolderName, hit.Item, 16, isBody, "search"));
                if (isBody) _list.Children.Add(BodyPanel(body, hit.Account, hit.Folder, hit.Item.Uid, 16));
            }
        }

        public static string Key(string account, string folder, uint uid)
        {
            return account + "\u0001" + folder + "\u0001" + uid.ToString(CultureInfo.InvariantCulture);
        }

        private UIElement AccountRow(MailAccountState state)
        {
            var panel = new StackPanel { Margin = new Thickness(10, 6, 8, 2) };
            panel.Children.Add(new TextBlock { Text = state.Account.Name, FontSize = 14, Foreground = Brush("SidebarText"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = state.Account.User + " @ " + state.Account.Host });
            if (state.Problem != null)
            {
                panel.Children.Add(new TextBlock { Text = state.Problem, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 2, 0, 0) });
                if (state.AuthFailed || state.Folders.Count == 0)
                {
                    var account = state.Account.Name;
                    var link = Link("パスワードを入れる", delegate
                    {
                        var requested = PasswordRequested;
                        if (requested != null) requested(account);
                    });
                    link.Margin = new Thickness(14, 2, 0, 0);
                    panel.Children.Add(link);
                }
            }
            return panel;
        }

        private UIElement FolderRow(string account, MailFolderInfo folder, bool open, bool marking)
        {
            var content = new DockPanel();
            var arrow = Arrow(open, folder.Selectable);
            DockPanel.SetDock(arrow, Dock.Left);
            content.Children.Add(arrow);
            var unread = folder.Unread > 0 && !marking;
            if (unread)
            {
                var count = new TextBlock { Text = folder.Unread.ToString(CultureInfo.InvariantCulture), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("AccentBrush"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(count, Dock.Right);
                content.Children.Add(count);
            }
            var mark = new TextBlock
            {
                Text = marking ? "既読にしています…" : "既読にする",
                FontSize = 12,
                Foreground = marking ? Brush("TextMuted") : Brush("AccentBrush"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = marking ? null : Cursors.Hand,
                Visibility = marking ? Visibility.Visible : Visibility.Collapsed,
                ToolTip = "このフォルダの未読を全部既読にする（サーバーでも既読になる。下のフォルダはそのまま）",
            };
            if (!marking)
                mark.MouseLeftButtonDown += (sender, e) =>
                {
                    e.Handled = true;
                    var requested = MarkAllRequested;
                    if (requested != null) requested(account, folder.FullName);
                };
            DockPanel.SetDock(mark, Dock.Right);
            content.Children.Add(mark);
            // ごみ箱は「空にする」（行に載せたときだけ。2026-11-28。利用者の希望）
            TextBlock empty = null;
            if (folder.Role == "trash" && folder.Selectable)
            {
                empty = new TextBlock
                {
                    Text = "空にする",
                    FontSize = 12,
                    Foreground = Brush("AccentBrush"),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = Cursors.Hand,
                    Visibility = Visibility.Collapsed,
                    ToolTip = "ごみ箱のメールを全部、完全に削除する（確かめてから。元に戻せない）",
                };
                empty.MouseLeftButtonDown += (sender, e) =>
                {
                    e.Handled = true;
                    if (e.ClickCount > 1) return;
                    var requested = EmptyRequested;
                    if (requested != null) requested(account, folder.FullName);
                };
                DockPanel.SetDock(empty, Dock.Right);
                content.Children.Add(empty);
            }
            content.Children.Add(new TextBlock
            {
                Text = folder.Name,
                FontSize = 13,
                FontWeight = unread ? FontWeights.Bold : FontWeights.Normal,
                Foreground = unread ? Brushes.White : folder.Selectable ? Brush("SidebarText") : Brush("TextMuted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var row = new Border
            {
                Child = content,
                Padding = new Thickness(16 + 14 * folder.Depth, 3, 8, 3),
                Background = Brushes.Transparent,
                ToolTip = folder.FullName + (folder.Selectable ? "\n押すと、このフォルダのメールを新しい順に並べる（もう一度押すと閉じる）。メールをここへドラッグすると移す" : "\n入れ物だけのフォルダ（メールは無い）"),
                Cursor = folder.Selectable ? Cursors.Hand : null,
                AllowDrop = folder.Selectable,
            };
            row.MouseEnter += delegate
            {
                row.Background = Brush("HoverFill");
                if (unread) mark.Visibility = Visibility.Visible;
                if (empty != null) empty.Visibility = Visibility.Visible;
            };
            row.MouseLeave += delegate
            {
                row.Background = Brushes.Transparent;
                if (!marking) mark.Visibility = Visibility.Collapsed;
                if (empty != null) empty.Visibility = Visibility.Collapsed;
            };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1 || !folder.Selectable) return;
                var toggled = FolderToggled;
                if (toggled != null) toggled(account, folder.FullName);
            };
            // メールをドラッグして離すと、このフォルダへ移す（同じアカウントで、別のフォルダから来たときだけ）
            DragEventHandler over = (sender, e) =>
            {
                e.Handled = true;
                var keys = e.Data.GetDataPresent(DragFormat) ? e.Data.GetData(DragFormat) as string : null;
                var ok = keys != null && keys.StartsWith(account + "\u0001", StringComparison.Ordinal) && !keys.StartsWith(account + "\u0001" + folder.FullName + "\u0001", StringComparison.Ordinal);
                e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
                row.Background = ok ? Brush("SelectionFill") : Brushes.Transparent;
            };
            row.DragEnter += over;
            row.DragOver += over;
            row.DragLeave += delegate { row.Background = Brushes.Transparent; };
            row.Drop += (sender, e) =>
            {
                e.Handled = true;
                row.Background = Brushes.Transparent;
                var keys = e.Data.GetDataPresent(DragFormat) ? e.Data.GetData(DragFormat) as string : null;
                if (keys == null) return;
                // アカウントは初めの区切りまで、UID は最後の区切りから、フォルダはその間（フォルダの名前に区切りの字があっても取り違えないように。MailLink と同じ分け方）
                var first = keys.IndexOf('\u0001');
                var last = keys.LastIndexOf('\u0001');
                uint uid;
                if (first < 0 || last <= first || !uint.TryParse(keys.Substring(last + 1), out uid)) return;
                var source = keys.Substring(first + 1, last - first - 1);
                if (keys.Substring(0, first) != account || source == folder.FullName) return;
                var target = folder.FullName;
                // 一覧を作り直すので、ドラッグが終わってから
                Dispatcher.BeginInvoke(new Action(() => Command("move", account, source, uid, target)));
            };
            return row;
        }

        private Point _pressedAt;
        private string _pressedKey;

        private UIElement MailRow(string account, string folder, string place, MailItem item, double indent, bool open, string section)
        {
            var key = Key(account, folder, item.Uid);
            var chosen = open || _selected(key);
            var content = new DockPanel();
            // 頭に星（Outlook の一覧と同じ ☆／★。押すと付ける・外す。付けたメールは一番上の「★ 星」の段に並ぶ。行を押したことにはしない）
            var star = new TextBlock
            {
                Text = item.Flagged ? "★" : "☆",
                FontSize = 13,
                Foreground = item.Flagged ? Brushes.Gold : Brush("TextMuted"),
                Width = 18,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                ToolTip = item.Flagged ? "星を外す" : "星を付ける（一番上の「★ 星」の段に並ぶ。サーバーの旗と同じ）",
            };
            star.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                Command(item.Flagged ? "unflag" : "flag", account, folder, item.Uid, null);
            };
            DockPanel.SetDock(star, Dock.Left);
            content.Children.Add(star);
            var dot = new TextBlock { Text = "●", FontSize = 8, Foreground = Brush("AccentBrush"), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = item.Seen ? Visibility.Hidden : Visibility.Visible };
            DockPanel.SetDock(dot, Dock.Left);
            content.Children.Add(dot);
            var when = DateTime.MinValue;
            DateTime.TryParseExact(item.Date ?? string.Empty, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out when);
            var date = new TextBlock
            {
                Text = when == DateTime.MinValue ? string.Empty : when.Year == DateTime.Today.Year ? when.ToString("M/d HH:mm", CultureInfo.InvariantCulture) : when.ToString("yyyy/M/d", CultureInfo.InvariantCulture),
                Width = 76,
                Foreground = Brush("TextMuted"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(date, Dock.Left);
            content.Children.Add(date);
            var from = new TextBlock { Text = ShortFrom(item.From), Width = 130, Foreground = Brush("TextMuted"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(from, Dock.Left);
            content.Children.Add(from);
            // 右に印（返信済み・旗・添付）と、探した結果ならアカウントとフォルダ
            // 右端に印。添付はクリップ、返信済みは返信の矢印（Segoe Fluent Icons で大きめに。2026-11-28。利用者の希望。前は 📎 の字で小さく分かりにくかった）。探した結果ならアカウントとフォルダも
            if (place != null)
            {
                var where = new TextBlock { Text = place, Foreground = Brush("TextMuted"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis };
                DockPanel.SetDock(where, Dock.Right);
                content.Children.Add(where);
            }
            if (item.Attached) content.Children.Add(Mark("\uE723", "添付あり（本文を開くと、上に添付の名前と「開く」「保存」が出る）"));
            if (item.Answered) content.Children.Add(Mark("\uE97A", "返信済み"));
            content.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(item.Subject) ? "（件名なし）" : item.Subject,
                FontWeight = item.Seen ? FontWeights.Normal : FontWeights.Bold,
                Foreground = item.Seen ? Brush("SidebarText") : Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var row = new Border
            {
                Child = content,
                Padding = new Thickness(Math.Max(0, indent - 18), 3, 8, 3),
                Background = chosen ? Brush("SelectionFill") : Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = (item.Subject ?? string.Empty) + "\n" + (item.From ?? string.Empty) + "\n" + (item.Date ?? string.Empty)
                          + "\n押すと、すぐ下に本文を開く（未読ならサーバーでも既読にする）。もう一度押すと閉じる。Ctrl を押しながらで選びに足す・外す。右クリックで返信・移動・削除など。フォルダへドラッグすると移す",
            };
            row.MouseEnter += delegate { if (!chosen) row.Background = Brush("HoverFill"); };
            row.MouseLeave += delegate { if (!chosen) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                _pressedKey = e.ClickCount > 1 ? null : key;
                _pressedAt = e.GetPosition(row);
            };
            row.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;
                if (_pressedKey != key) return;
                _pressedKey = null;
                ClickedPlace = section;
                var clicked = MailClicked;
                if (clicked != null) clicked(account, folder, item.Uid, (Keyboard.Modifiers & ModifierKeys.Control) != 0);
            };
            row.MouseMove += (sender, e) =>
            {
                if (_pressedKey != key || e.LeftButton != MouseButtonState.Pressed) return;
                var moved = e.GetPosition(row) - _pressedAt;
                if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                _pressedKey = null;
                DragDrop.DoDragDrop(row, new DataObject(DragFormat, key), DragDropEffects.Move);
            };
            row.ContextMenu = Menu(account, folder, item, section);
            return row;
        }

        /// <summary>行の右端の印（アイコンの字。右に寄せる）。</summary>
        private static TextBlock Mark(string glyph, string tip)
        {
            var mark = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 15,
                Foreground = Brush("SidebarText"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = tip,
            };
            DockPanel.SetDock(mark, Dock.Right);
            return mark;
        }

        /// <summary>メールの右クリックのメニュー（選んでいるメールがあり、このメールもその中なら、選んでいる全部に効く。MailLink が決める）。</summary>
        private ContextMenu Menu(string account, string folder, MailItem item, string section)
        {
            var menu = new ContextMenu();
            Action<string, string> add = (header, command) =>
            {
                var entry = new MenuItem { Header = header };
                entry.Click += delegate
                {
                    ClickedPlace = section;
                    Command(command, account, folder, item.Uid, null);
                };
                menu.Items.Add(entry);
            };
            var state = _states.FirstOrDefault(entry => entry.Account.Name == account);
            var info = state != null ? state.Folders.FirstOrDefault(entry => entry.FullName == folder) : null;
            if (info != null && info.Role == "drafts") add("編集する", "edit");
            add("返信", "reply");
            add("全員に返信", "replyAll");
            add("転送", "forward");
            menu.Items.Add(new Separator());
            // 既読・未読は両方出す（選んだメールが混ざっていても、どちらにもそろえられるように。2026-11-28。利用者の指摘）。星は行の頭の ☆ で付ける
            add("既読にする", "seen");
            add("未読にする", "unseen");
            if (state != null)
            {
                var move = new MenuItem { Header = "移動" };
                foreach (var target in state.Folders.Where(entry => entry.Selectable && entry.FullName != folder))
                {
                    var entry = new MenuItem { Header = new string(' ', target.Depth * 2) + target.Name };
                    var name = target.FullName;
                    entry.Click += delegate { Command("move", account, folder, item.Uid, name); };
                    move.Items.Add(entry);
                }
                menu.Items.Add(move);
            }
            menu.Items.Add(new Separator());
            add(info != null && info.Role == "trash" ? "完全に削除" : "削除", "delete");
            return menu;
        }

        private void Command(string command, string account, string folder, uint uid, string target)
        {
            var handler = MailCommand;
            if (handler != null) handler(command, account, folder, uid, target);
        }

        /// <summary>差出人の名前だけ（無ければアドレス）。</summary>
        private static string ShortFrom(string from)
        {
            if (string.IsNullOrEmpty(from)) return string.Empty;
            var first = from.Split(new[] { ", " }, StringSplitOptions.None)[0];
            var cut = first.IndexOf(" <", StringComparison.Ordinal);
            return cut > 0 ? first.Substring(0, cut) : first;
        }

        private UIElement BodyPanel(MailBodyView body, string account, string folder, uint uid, double indent)
        {
            var panel = new StackPanel();
            if (body.Loaded)
            {
                var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
                Action<string, string> button = (label, command) =>
                {
                    var link = Link(label, delegate { Command(command, account, folder, uid, null); });
                    link.Margin = new Thickness(0, 0, 14, 0);
                    bar.Children.Add(link);
                };
                if (body.Draft) button("編集する", "edit");
                button("返信", "reply");
                button("全員に返信", "replyAll");
                button("転送", "forward");
                button("未読にする", "unseen");
                button("削除", "delete");
                panel.Children.Add(bar);
                if (body.Attachments.Count > 0)
                {
                    var files = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
                    files.Children.Add(new TextBlock { Text = "添付: ", Foreground = Brush("TextMuted") });
                    for (var i = 0; i < body.Attachments.Count; i++)
                    {
                        var number = i;
                        files.Children.Add(new TextBlock { Text = body.Attachments[i], Foreground = Brush("TextPrimary"), Margin = new Thickness(0, 0, 4, 0) });
                        var open = Link("開く", delegate { Attachment(number, true); });
                        open.Margin = new Thickness(0, 0, 4, 0);
                        files.Children.Add(open);
                        var save = Link("保存", delegate { Attachment(number, false); });
                        save.Margin = new Thickness(0, 0, 14, 0);
                        files.Children.Add(save);
                    }
                    panel.Children.Add(files);
                }
            }
            var text = body.Text ?? string.Empty;
            if (text.Length > 20000) text = text.Substring(0, 20000) + "\n…（続きは手元の .txt・.eml で）";
            panel.Children.Add(new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Brush("TextPrimary"),
                Padding = new Thickness(0),
            });
            return new Border
            {
                Child = panel,
                Margin = new Thickness(indent, 2, 12, 8),
                Padding = new Thickness(10, 8, 10, 8),
                BorderBrush = Brush("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
            };
        }

        private void Attachment(int index, bool open)
        {
            var requested = AttachmentRequested;
            if (requested != null) requested(index, open);
        }

        private UIElement MoreRow(string account, string folder, int rest, double indent)
        {
            var text = Link("さらに出す（あと " + rest + " 通）", delegate
            {
                var requested = MoreRequested;
                if (requested != null) requested(account, folder);
            });
            text.Margin = new Thickness(indent + 13, 4, 8, 6);
            return text;
        }

        private UIElement Note(string text, double indent)
        {
            return new TextBlock { Text = text, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(indent + 13, 3, 8, 3) };
        }

        private static TextBlock Link(string text, Action clicked)
        {
            var link = new TextBlock { Text = text, Foreground = Brush("AccentBrush"), Cursor = Cursors.Hand };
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

        /// <summary>開閉の矢印（OutlookListView と同じ形）。押せないフォルダは空き。</summary>
        private static UIElement Arrow(bool open, bool visible)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 5,3 L 10,8 L 5,13"),
                Stroke = Brush("TextMuted"),
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 16,
                Height = 16,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = open ? new RotateTransform(90) : null,
                Visibility = visible ? Visibility.Visible : Visibility.Hidden,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return new Border { Child = path, Width = 18, Background = Brushes.Transparent };
        }

        public static Brush Brush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Gray;
        }
    }
}
