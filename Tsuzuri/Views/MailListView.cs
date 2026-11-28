using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Mail;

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
    }

    /// <summary>
    /// 自前のメーラーの一覧（2026-11-28。利用者の判断。SPEC 23章）。COM のエクスプローラの「メール」のタブに出す（Outlook の隣。移るまで見比べられるように）。
    /// アカウントを見出しに、フォルダを字下げして並べ（未読があれば白の太字と数）、フォルダの頭の矢印でメールを新しい順に並べる。メールを押すと、すぐ下に本文を開き、サーバーでも既読にする。
    /// 画面だけで、AI には渡さない（最初の版）。中身は MailLink が決め、ここは出すだけ（出すたびに作り直す）。
    /// </summary>
    public sealed class MailListView : DockPanel
    {
        public const int PageSize = 50;

        private readonly StackPanel _list = new StackPanel();
        private readonly ScrollViewer _scroll = new ScrollViewer();
        private readonly DockPanel _head;
        private readonly StackPanel _buttons;
        private readonly Button _sync;
        private readonly TextBlock _notice;

        /// <summary>「最新にする」を押した。</summary>
        public event Action RefreshRequested;
        /// <summary>設定が無い・使えない知らせを押した（mail.json のひな形を作って開く）。</summary>
        public event Action SetupRequested;
        /// <summary>アカウントの「パスワードを入れる」を押した。</summary>
        public event Action<string> PasswordRequested;
        /// <summary>フォルダの矢印を押した（アカウントの名前・フォルダ）。</summary>
        public event Action<string, string> FolderToggled;
        /// <summary>メールを押した（アカウントの名前・フォルダ・UID）。</summary>
        public event Action<string, string, uint> MailClicked;
        /// <summary>「さらに出す」を押した。</summary>
        public event Action<string, string> MoreRequested;
        /// <summary>フォルダの「既読にする」を押した。</summary>
        public event Action<string, string> MarkAllRequested;

        public MailListView()
        {
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            _sync = new Button
            {
                Content = "最新にする",
                FontSize = 12,
                Padding = new Thickness(6, 2, 6, 2),
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "サーバーからフォルダの一覧と未読の数を読み直し、開いているフォルダのメールを手元に合わせる",
            };
            if (style != null) _sync.Style = style;
            _sync.Click += delegate
            {
                var requested = RefreshRequested;
                if (requested != null) requested();
            };
            _buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _buttons.Children.Add(_sync);
            DockPanel.SetDock(_buttons, Dock.Right);
            _head = new DockPanel { Margin = new Thickness(12, 0, 6, 0), Height = 28 };
            _head.Children.Add(_buttons);
            _head.Children.Add(new TextBlock { Text = "メール", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("SidebarText"), VerticalAlignment = VerticalAlignment.Center });
            DockPanel.SetDock(_head, Dock.Top);
            Children.Add(_head);

            _notice = new TextBlock { Margin = new Thickness(12, 4, 8, 4), Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            DockPanel.SetDock(_notice, Dock.Top);
            Children.Add(_notice);

            _scroll.Content = _list;
            _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _scroll.Focusable = false;
            Children.Add(_scroll);
        }

        /// <summary>見出しの段を外し、「最新にする」の並びを返す（OfficeTabs がタブの段に置く）。</summary>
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
            var text = new TextBlock
            {
                Text = problem + "。ここを押すと、exe の隣に mail.json のひな形を作ってメモ帳で開きます（つなぐ先とユーザーを書く。パスワードは初めてつなぐときに尋ねます）",
                Margin = new Thickness(12, 8, 8, 8),
                Foreground = Brush("AccentBrush"),
                TextWrapping = TextWrapping.Wrap,
                Cursor = Cursors.Hand,
            };
            text.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                var requested = SetupRequested;
                if (requested != null) requested();
            };
            _list.Children.Add(text);
        }

        /// <summary>
        /// 一覧を出し直す。isOpen はフォルダを開いているか、pageOf は開いたフォルダのメール、bodyKey・bodyText は本文を開いているメールとその文。
        /// </summary>
        public void Show(List<MailAccountState> states, Func<string, string, bool> isOpen, Func<string, string, MailFolderPage> pageOf, Func<string, string, bool> marking, string bodyKey, string bodyText)
        {
            _list.Children.Clear();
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
                        _list.Children.Add(MailRow(name, folder.FullName, item, indent, key == bodyKey));
                        if (key == bodyKey) _list.Children.Add(BodyPanel(bodyText, indent));
                    }
                    if (page.Items.Count > count) _list.Children.Add(MoreRow(name, folder.FullName, page.Items.Count - count, indent));
                    else if (page.Items.Count == 0 && page.Problem == null) _list.Children.Add(Note("メールはありません", indent));
                }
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
                    var link = new TextBlock { Text = "パスワードを入れる", Foreground = Brush("AccentBrush"), Cursor = Cursors.Hand, Margin = new Thickness(14, 2, 0, 0) };
                    var account = state.Account.Name;
                    link.MouseLeftButtonDown += (sender, e) =>
                    {
                        e.Handled = true;
                        var requested = PasswordRequested;
                        if (requested != null) requested(account);
                    };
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
                ToolTip = folder.FullName + (folder.Selectable ? "\n矢印で、このフォルダのメールを新しい順に並べる" : "\n入れ物だけのフォルダ（メールは無い）"),
                Cursor = folder.Selectable ? Cursors.Hand : null,
            };
            row.MouseEnter += delegate
            {
                row.Background = Brush("HoverFill");
                if (unread) mark.Visibility = Visibility.Visible;
            };
            row.MouseLeave += delegate
            {
                row.Background = Brushes.Transparent;
                if (!marking) mark.Visibility = Visibility.Collapsed;
            };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1 || !folder.Selectable) return;
                var toggled = FolderToggled;
                if (toggled != null) toggled(account, folder.FullName);
            };
            return row;
        }

        private UIElement MailRow(string account, string folder, MailItem item, double indent, bool open)
        {
            var content = new DockPanel();
            var dot = new TextBlock { Text = "●", FontSize = 8, Foreground = Brush("AccentBrush"), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = item.Seen ? Visibility.Hidden : Visibility.Visible };
            DockPanel.SetDock(dot, Dock.Left);
            content.Children.Add(dot);
            var when = DateTime.MinValue;
            DateTime.TryParseExact(item.Date ?? string.Empty, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out when);
            var date = new TextBlock { Text = when == DateTime.MinValue ? string.Empty : when.ToString("M/d HH:mm", CultureInfo.InvariantCulture), Width = 76, Foreground = Brush("TextMuted"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(date, Dock.Left);
            content.Children.Add(date);
            var from = new TextBlock { Text = ShortFrom(item.From), Width = 130, Foreground = Brush("TextMuted"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(from, Dock.Left);
            content.Children.Add(from);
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
                Padding = new Thickness(indent, 3, 8, 3),
                Background = open ? Brush("SelectionFill") : Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = (item.Subject ?? string.Empty) + "\n" + (item.From ?? string.Empty) + "\n" + (item.Date ?? string.Empty) + "\n押すと、すぐ下に本文を開く（未読ならサーバーでも既読にする）。もう一度押すと閉じる",
            };
            row.MouseEnter += delegate { if (!open) row.Background = Brush("HoverFill"); };
            row.MouseLeave += delegate { if (!open) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                var clicked = MailClicked;
                if (clicked != null) clicked(account, folder, item.Uid);
            };
            return row;
        }

        /// <summary>差出人の名前だけ（無ければアドレス）。</summary>
        private static string ShortFrom(string from)
        {
            if (string.IsNullOrEmpty(from)) return string.Empty;
            var first = from.Split(new[] { ", " }, StringSplitOptions.None)[0];
            var cut = first.IndexOf(" <", StringComparison.Ordinal);
            return cut > 0 ? first.Substring(0, cut) : first;
        }

        private UIElement BodyPanel(string text, double indent)
        {
            var body = text ?? string.Empty;
            if (body.Length > 6000) body = body.Substring(0, 6000) + "\n…（続きは手元の .txt・.eml で）";
            var block = new TextBox
            {
                Text = body,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Brush("TextPrimary"),
                Padding = new Thickness(0),
            };
            return new Border
            {
                Child = block,
                Margin = new Thickness(indent, 2, 12, 8),
                Padding = new Thickness(10, 8, 10, 8),
                BorderBrush = Brush("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
            };
        }

        private UIElement MoreRow(string account, string folder, int rest, double indent)
        {
            var text = new TextBlock
            {
                Text = "さらに出す（あと " + rest + " 通）",
                Foreground = Brush("AccentBrush"),
                Cursor = Cursors.Hand,
                Margin = new Thickness(indent + 13, 4, 8, 6),
            };
            text.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                var requested = MoreRequested;
                if (requested != null) requested(account, folder);
            };
            return text;
        }

        private UIElement Note(string text, double indent)
        {
            return new TextBlock { Text = text, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(indent + 13, 3, 8, 3) };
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

        private static Brush Brush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Gray;
        }
    }
}
