using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Office;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 開いている Outlook（classic）のメールのフォルダの一覧（2026-11-26。利用者の考え。Tsuzuri と AiLink で同じファイルを使う。AiLink はリンクしてコンパイルする）。
    /// Excel の一覧と同じ所に、タブで切り替えて出す（OfficeTabs）。ストア（メールボックス・PST など）を見出しに、その下にメールのフォルダを字下げして並べる。
    /// フォルダの行の頭の開閉の矢印を押すと、その下にフォルダのメールを件名だけで並べる箱を開く（初めは閉じている。利用者の考え）。箱は高さに上限があって自分のスクロールバーを持ち、
    /// 一番下までスクロールすると次の分を読む（読むのは OutlookLink）。
    /// 選び方はエクスプローラーと同じ: 押すとそれだけを選び（ほかは外れる）、Ctrl を押しながらだと足す・外す、何もない所を押すと全部外す。ストアの行は押せない。
    /// 選んだフォルダ（パス）とメール（フォルダ・件名・日時・ID）が AI に渡る（OutlookLink）。Outlook の側は何も切り替えない。
    /// 選び直したときは色だけを塗り直す（作り直すと、開いた箱のスクロールの位置が戻るため）。
    /// </summary>
    public sealed class OutlookListView : DockPanel
    {
        /// <summary>メールの箱の高さの上限。</summary>
        private const double MailBoxHeight = 240;

        /// <summary>本文を開いている間の、箱の高さの上限。</summary>
        private const double MailBoxTallHeight = 440;

        private readonly StackPanel _list = new StackPanel();
        private readonly ScrollViewer _scroll = new ScrollViewer();

        /// <summary>選べる行（フォルダとメール）。キーはフォルダならパス、メールなら MailKey。色を塗り直すのに使う。</summary>
        private readonly List<KeyValuePair<string, Border>> _rows = new List<KeyValuePair<string, Border>>();

        /// <summary>フォルダの行（パス → 行）。未読の数を直すときに使う。</summary>
        private readonly Dictionary<string, Border> _folderRows = new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);

        /// <summary>開いているフォルダの箱（パス → 箱）。</summary>
        private readonly Dictionary<string, MailBox> _boxes = new Dictionary<string, MailBox>(StringComparer.OrdinalIgnoreCase);

        /// <summary>本文を開いているメールのキー（無ければ null）と、出している文・読んでいる途中か。一覧を作り直しても、その行の下に出し直す。</summary>
        private string _bodyKey;
        private string _bodyText;
        private bool _bodyLoading;
        private Border _bodyPanel;

        private Func<string, bool> _chosen = key => false;

        /// <summary>ブックマーク（星）が付いたメールか（OutlookLink が入れる）。</summary>
        public Func<OutlookBridge.Mail, bool> IsStarred = mail => false;

        /// <summary>ブックマークしたメール（一覧の一番上の段に並べる）と、その段の置き場所・箱。</summary>
        private List<OutlookBridge.Mail> _bookmarks = new List<OutlookBridge.Mail>();
        private readonly StackPanel _bookmarkHost = new StackPanel();
        private MailBox _bookmarkBox;
        private string _notice;

        /// <summary>メールの行の星（キー・星の字・行）。星を付け外ししたとき、一覧を作り直さずに塗り直す。</summary>
        private readonly List<Tuple<OutlookBridge.Mail, TextBlock, Border>> _stars = new List<Tuple<OutlookBridge.Mail, TextBlock, Border>>();

        /// <summary>最後にメールを押した箱（本文はその箱の中に開く。同じメールがブックマークの段とフォルダの箱の両方にあるとき）。</summary>
        private MailBox _clickedBox;

        /// <summary>ブックマークの段の箱のキー（フォルダのパスと重ならない）。</summary>
        private const string BookmarksFolder = "\u0002bookmarks";

        /// <summary>フォルダの行を押した: フォルダのパス（\\ストア\受信トレイ\…）、Ctrl を押していたか。</summary>
        public event Action<string, bool> RowClicked;

        /// <summary>メールの行を押した: メール、Ctrl を押していたか。</summary>
        public event Action<OutlookBridge.Mail, bool> MailClicked;

        /// <summary>開いた本文の欄を押した（閉じる）。</summary>
        public event Action BodyClicked;

        /// <summary>メールの頭の星を押した（ブックマークを付ける・外す）。</summary>
        public event Action<OutlookBridge.Mail> StarClicked;

        /// <summary>フォルダの開閉の矢印を押した（開く・閉じる）。</summary>
        public event Action<string> ToggleRequested;

        /// <summary>ストアの開閉の矢印を押した（フォルダを隠す・出す）。引数はストアの名前。</summary>
        public event Action<string> StoreToggleRequested;

        /// <summary>開いた箱を一番下までスクロールした（次の分を読む）。</summary>
        public event Action<string> MoreRequested;

        /// <summary>一覧の何もない所を押した（選んでいるものを全部外す）。</summary>
        public event Action EmptyClicked;

        /// <summary>「最新にする」を押した（Outlook の「すべて送受信」を始め、フォルダとメールを読み直す）。</summary>
        public event Action SendReceiveRequested;

        /// <summary>ストアの見出しをドラッグして離した（動かすストア・離した所のストア・その後ろか）。</summary>
        public event Action<string, string, bool> StoreMoveRequested;

        /// <summary>ストアの見出しのドラッグで渡す形の名前（ほかから来たものは受けない）。</summary>
        private const string StoreDragFormat = "TsuzuriOutlookStore";

        /// <summary>ストアの見出しで押し始めた名前と位置（動かさずに離したら開閉、少し動かしたらドラッグ）。</summary>
        private string _pressedStore;
        private Point _pressedAt;

        /// <summary>フォルダの行の「既読にする」を押した（そのフォルダの未読を全部既読にする）。</summary>
        public event Action<string> MarkFolderReadRequested;

        /// <summary>既読にしている最中のフォルダ（一覧を作り直しても「既読にしています…」を出し続ける）。</summary>
        private readonly HashSet<string> _marking = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool IsMarking(string path)
        {
            return _marking.Contains(path);
        }

        /// <summary>フォルダを既読にしている最中か（始めたら数を消して「既読にしています…」を出し、終わったら戻す）。</summary>
        public void SetMarking(string path, bool marking)
        {
            if (marking) _marking.Add(path);
            else _marking.Remove(path);
            Border row;
            if (_folderRows.TryGetValue(path, out row)) SetFolderUnread(row, path, marking ? 0 : CountOf(row));
        }

        /// <summary>フォルダの行が出している未読の数。</summary>
        private static int CountOf(Border row)
        {
            foreach (var child in ((DockPanel)row.Child).Children)
            {
                var text = child as TextBlock;
                int count;
                if (text != null && ReferenceEquals(text.Tag, UnreadTag) && text.Visibility == Visibility.Visible && int.TryParse(text.Text, out count)) return count;
            }
            return 0;
        }

        /// <summary>一番下の「Outlook で AI にいつも伝えること」を押した（メモ帳で開く。OfficeNotes）。</summary>
        public event Action NotesRequested;

        public OutlookListView()
        {
            var title = new TextBlock
            {
                Text = "Outlook",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("SidebarText"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            // 「最新にする」（2026-11-28。利用者の判断。前は「送受信」と「更新」の2つのボタンだった）: 送受信を始め、フォルダの一覧と開いているフォルダのメールを読み直す
            var sync = new Button
            {
                Content = SyncLabel,
                FontSize = 12,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 2, 0),
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = SyncTip,
            };
            if (style != null) sync.Style = style;
            sync.Click += delegate
            {
                var requested = SendReceiveRequested;
                if (requested != null) requested();
            };
            _sync = sync;

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(sync);
            DockPanel.SetDock(buttons, Dock.Right);

            var head = new DockPanel { Margin = new Thickness(12, 0, 6, 0), Height = 28 };
            _head = head;
            _refresh = buttons;
            head.Children.Add(buttons);
            head.Children.Add(title);
            DockPanel.SetDock(head, Dock.Top);
            Children.Add(head);

            // 一番下に1行: Outlook を扱うときに AI へいつも伝える前提（ExcelListView と同じ形）
            var notes = new TextBlock
            {
                Text = "Outlook で AI にいつも伝えること",
                FontSize = 13,
                Foreground = Brush("AccentBrush"),
                Margin = new Thickness(12, 4, 8, 6),
                Cursor = Cursors.Hand,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = "メールを探す・読む・下書きを作るときに AI へいつも伝える前提（言葉の意味・下書きの書き方の好み・宛名や結び・署名・社内の決まりなど）を、メモ帳で書く。\n次に開く会話から AI に渡る（今の会話には渡らない）",
            };
            notes.MouseEnter += delegate { notes.TextDecorations = TextDecorations.Underline; };
            notes.MouseLeave += delegate { notes.TextDecorations = null; };
            notes.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                var requested = NotesRequested;
                if (requested != null) requested();
            };
            DockPanel.SetDock(notes, Dock.Bottom);
            Children.Add(notes);
            _notes = notes;

            _scroll.Content = _list;
            _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            // 何もない所でも押せるように地を塗り、フォーカスを取らせない（ExcelListView と同じ。取れると押されたことを自分で止めてしまう）
            _scroll.Background = Brushes.Transparent;
            _scroll.Focusable = false;
            _scroll.MouseLeftButtonDown += (sender, e) =>
            {
                if (e.ClickCount > 1) return;
                var empty = EmptyClicked;
                if (empty != null) empty();
            };
            Children.Add(_scroll);

            ShowNote("押すと読みます（「最新にする」）");
        }

        private DockPanel _head;
        private StackPanel _refresh;
        private Button _sync;

        private const string SyncLabel = "最新にする";

        private const string SyncTip = "Outlook の「すべて送受信」（F9 と同じ。送信トレイのメールも送られる）を始め、フォルダの一覧（作った・名前を変えたフォルダ、未読の数）と開いているフォルダのメールを読み直す。\n送受信は Outlook の裏で進むので、少しおいてもう一度読み直す";

        /// <summary>送受信を頼んでいる最中か（Outlook から戻るまでボタンを押せなくし、そのことを出す）。</summary>
        public void SetSyncing(bool syncing)
        {
            _sync.IsEnabled = !syncing;
            _sync.Content = syncing ? "送受信を始めています…" : SyncLabel;
            _sync.ToolTip = syncing ? "Outlook に送受信を頼んでいます" : SyncTip;
        }

        private TextBlock _notes;

        /// <summary>一番下の「Outlook で AI にいつも伝えること」の行の左の空き（Tsuzuri は本文の左下のつまみの板にかからないように広げる。2026-11-27）。</summary>
        public void IndentNotes(double left)
        {
            var margin = _notes.Margin;
            _notes.Margin = new Thickness(left, margin.Top, margin.Right, margin.Bottom);
        }

        /// <summary>
        /// 見出しの段（題と「最新にする」）を外し、「最新にする」のボタンの並びを返す（OfficeTabs がタブの段に置く。2026-11-26。Excel と Outlook をタブで切り替えるため）。
        /// </summary>
        public FrameworkElement DetachHead()
        {
            Children.Remove(_head);
            _head.Children.Remove(_refresh);
            DockPanel.SetDock(_refresh, Dock.Right);
            return _refresh;
        }

        /// <summary>メールの行のキー（フォルダのパスと ID）。</summary>
        public static string MailKey(string folder, string entryId)
        {
            return folder + "\u0001" + entryId;
        }

        /// <summary>
        /// 一覧を出し直す。null なら読めなかった（problem にわけ）。chosen はフォルダのパスかメールのキーを選んでいるか、
        /// expanded は開いているフォルダか、pageOf は開いたフォルダの読んだ分（無ければ null）。
        /// </summary>
        public void Show(List<OutlookBridge.Store> stores, Func<string, bool> chosen, Func<string, bool> expanded, Func<string, OutlookLink.MailPage> pageOf, Func<string, bool> storeClosed, string problem)
        {
            _chosen = chosen ?? (key => false);
            _list.Children.Clear();
            _rows.Clear();
            _folderRows.Clear();
            _boxes.Clear();
            _stars.Clear();
            _bookmarkBox = null;
            _bodyPanel = null;   // 前の一覧に入っていた本文の欄は捨てる（開いたままなら、作り直す箱の中に出し直す）
            if (stores == null)
            {
                ShowNote(string.IsNullOrEmpty(problem) ? "Outlook を読めませんでした" : problem);
                return;
            }
            if (stores.Count == 0)
            {
                ShowNote("Outlook にメールのフォルダがありません");
                return;
            }

            _list.Children.Add(_bookmarkHost);
            FillBookmarks();
            foreach (var store in stores)
            {
                var closed = storeClosed != null && storeClosed(store.Name);
                _list.Children.Add(StoreRow(store, closed));
                if (closed) continue;   // 閉じたストアのフォルダは出さない
                if (!string.IsNullOrEmpty(store.Problem) && store.Folders.Count == 0)
                {
                    _list.Children.Add(Row(null, null, store.Problem, 34, false, false, store.Problem));
                    continue;
                }
                foreach (var folder in store.Folders)
                {
                    var open = expanded != null && expanded(folder.Path);
                    _list.Children.Add(FolderRow(folder, open));
                    if (!open) continue;
                    var box = new MailBox(this, folder.Path, 34 + 14 * folder.Depth + 18);
                    _boxes[folder.Path] = box;
                    _list.Children.Add(box.Root);
                    box.Fill(pageOf != null ? pageOf(folder.Path) : null);
                }
            }
        }

        /// <summary>開いたフォルダの箱を、読んだ分で出し直す（新しく読んだ行を足す。スクロールの位置はそのまま）。</summary>
        public void SetMails(string folder, OutlookLink.MailPage page)
        {
            MailBox box;
            if (_boxes.TryGetValue(folder, out box)) box.Fill(page);
        }

        /// <summary>
        /// メールの本文を、そのメールの行のすぐ下に開く（2026-11-27。利用者の考え）。key が null なら閉じる。loading なら「読んでいます」の形で出す。
        /// 本文は自分のスクロールバーを持たず、メールの箱のスクロールで読む（箱の中にもう一段スクロールする場所を作らないように）。
        /// </summary>
        public void ShowBody(string key, string text, bool loading)
        {
            _bodyKey = key;
            _bodyText = text;
            _bodyLoading = loading;
            if (_bodyPanel != null)
            {
                var parent = _bodyPanel.Parent as Panel;
                if (parent != null) parent.Children.Remove(_bodyPanel);
                _bodyPanel = null;
            }
            foreach (var box in AllBoxes()) box.Tall(false);
            if (key == null) return;
            if (_clickedBox != null && AllBoxes().Contains(_clickedBox) && _clickedBox.PlaceBody(key)) return;
            foreach (var box in AllBoxes())
                if (box.PlaceBody(key)) return;
        }

        /// <summary>ブックマークの段の箱と、開いているフォルダの箱。</summary>
        private List<MailBox> AllBoxes()
        {
            var all = new List<MailBox>();
            if (_bookmarkBox != null) all.Add(_bookmarkBox);
            all.AddRange(_boxes.Values);
            return all;
        }

        /// <summary>ブックマークを入れ替える（一番上の段を作り直し、ほかの箱の星を塗り直す。フォルダの箱は作り直さない）。</summary>
        public void SetBookmarks(List<OutlookBridge.Mail> bookmarks)
        {
            _bookmarks = new List<OutlookBridge.Mail>(bookmarks);
            _notice = null;
            if (_bookmarkHost.Parent != null) FillBookmarks();
            foreach (var star in _stars) PaintStar(star.Item2, IsStarred(star.Item1));
            // 本文をブックマークの段で開いていて、その星を外した: 同じメールがフォルダの箱にあれば、そこに開き直す
            if (_bodyKey != null && (_bodyPanel == null || _bodyPanel.Parent == null))
                foreach (var box in AllBoxes())
                    if (box.PlaceBody(_bodyKey)) break;
        }

        /// <summary>本文の欄が一覧のどこかに出ているか。</summary>
        public bool BodyShown
        {
            get { return _bodyPanel != null && _bodyPanel.Parent != null; }
        }

        /// <summary>一番上の段に、短い知らせを出す（次にブックマークを入れ替えるまで）。</summary>
        public void Notice(string message)
        {
            _notice = message;
            if (_bookmarkHost.Parent != null) FillBookmarks();
        }

        /// <summary>一番上の「★ ブックマーク」の段を作る（無ければ何も出さない）。</summary>
        private void FillBookmarks()
        {
            if (_bookmarkBox != null)
            {
                var gone = _bookmarkBox;
                _rows.RemoveAll(row => gone.Owns(row.Value));
                _stars.RemoveAll(star => gone.Owns(star.Item3));
                if (_bodyPanel != null && gone.Owns(_bodyPanel)) _bodyPanel = null;
            }
            _bookmarkHost.Children.Clear();
            _bookmarkBox = null;
            if (_notice != null)
                _bookmarkHost.Children.Add(new TextBlock { Text = _notice, FontSize = 12, Foreground = Brush("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 4, 8, 4) });
            if (_bookmarks.Count == 0) return;
            var head = new TextBlock
            {
                Text = "★ ブックマーク（" + _bookmarks.Count + "）",
                FontSize = 14,
                Foreground = Brush("SidebarText"),
                Margin = new Thickness(10, 4, 8, 3),
                ToolTip = "星を付けたメール（この PC のこのアプリが覚えている。Outlook のメールは変えない）。メールが移されていたら、本文を開くときにメッセージ ID で探し直す",
            };
            head.MouseLeftButtonDown += (sender, e) => e.Handled = true;
            _bookmarkHost.Children.Add(head);
            _bookmarkBox = new MailBox(this, BookmarksFolder, 30);
            _bookmarkHost.Children.Add(_bookmarkBox.Root);
            _bookmarkBox.Fill(new OutlookLink.MailPage { Mails = new List<OutlookBridge.Mail>(_bookmarks), Total = _bookmarks.Count, Exhausted = true });
        }

        /// <summary>星の字を塗る（付いていれば「★」、無ければ薄い「☆」）。</summary>
        private static void PaintStar(TextBlock star, bool on)
        {
            star.Text = on ? "★" : "☆";
            star.Foreground = on ? new SolidColorBrush(Color.FromRgb(0xE8, 0xB3, 0x39)) : Brush("TextMuted");
            star.Opacity = on ? 1 : 0.55;
        }

        /// <summary>メールの行の頭に置く星（押すとブックマークを付ける・外す。行を押したことにはしない）。</summary>
        private Border Star(OutlookBridge.Mail mail, Border row)
        {
            var star = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            PaintStar(star, IsStarred(mail));
            var holder = new Border
            {
                Child = star,
                Width = 18,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = "ブックマーク（星）を付ける・外す。付けたメールは一覧の一番上に並ぶ",
            };
            holder.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                var clicked = StarClicked;
                if (clicked != null) clicked(mail);
            };
            _stars.Add(Tuple.Create(mail, star, row));
            return holder;
        }

        /// <summary>本文の欄を作る。</summary>
        private Border BodyPanel(double indent)
        {
            var text = new TextBlock
            {
                Text = _bodyLoading ? _bodyText : Clean(_bodyText),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = _bodyLoading ? Brush("TextMuted") : Brush("TextPrimary"),
            };
            var panel = new Border
            {
                Child = text,
                Padding = new Thickness(indent, 6, 10, 8),
                Background = Brush("HoverFill"),
                Cursor = Cursors.Hand,
                ToolTip = _bodyLoading ? "押すと閉じる" : "利用者が見るためだけの本文（AI には渡さない）。本文のどこを押しても閉じる（メールをもう一度押しても閉じる）",
            };
            // 本文のどこを押しても閉じる（2026-11-27。利用者の判断）。何もない所を押したこと（全部外す）にはしない
            panel.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                var clicked = BodyClicked;
                if (clicked != null) clicked();
            };
            _bodyPanel = panel;
            return panel;
        }

        /// <summary>本文を見せる形に: 制御文字を空白にし、3つ以上続く空の行を1つにし、長ければ切る。</summary>
        private static string Clean(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "（本文は空）";
            var lines = new List<string>();
            var blank = 0;
            foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                var line = new string(Array.ConvertAll(raw.ToCharArray(), c => char.IsControl(c) && c != '\t' ? ' ' : c)).TrimEnd();
                blank = line.Trim().Length == 0 ? blank + 1 : 0;
                if (blank <= 1) lines.Add(line);
            }
            var joined = string.Join("\n", lines).Trim('\n');
            if (joined.Length <= OutlookBridge.MaxShownBody) return joined;
            var cut = OutlookBridge.MaxShownBody;
            if (char.IsHighSurrogate(joined[cut - 1])) cut--;
            return joined.Substring(0, cut) + "\n\n…（長いので先頭の " + OutlookBridge.MaxShownBody + " 字だけ。続きは Outlook で）";
        }

        /// <summary>選んでいる行の色を塗り直す（一覧は作り直さない）。</summary>
        public void RefreshSelection(Func<string, bool> chosen)
        {
            _chosen = chosen ?? (key => false);
            foreach (var row in _rows) Paint(row.Value, _chosen(row.Key));
        }

        private void ShowNote(string message)
        {
            _list.Children.Clear();
            _rows.Clear();
            _folderRows.Clear();
            _boxes.Clear();
            _stars.Clear();
            _bookmarkBox = null;
            _bodyPanel = null;   // 前の一覧に入っていた本文の欄は捨てる（開いたままなら、作り直す箱の中に出し直す）
            _list.Children.Add(new TextBlock
            {
                Text = message,
                FontSize = 13,
                Foreground = Brush("TextMuted"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 4, 8, 4),
            });
        }

        /// <summary>ストアの見出しの行: 頭に開閉の矢印（開いていれば下向き）。行のどこを押しても開く・閉じる（ストアは選べない）。</summary>
        private UIElement StoreRow(OutlookBridge.Store store, bool closed)
        {
            var arrow = Arrow(!closed);
            var text = new TextBlock
            {
                Text = store.Name,
                FontSize = 14,
                Foreground = Brush("SidebarText"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var content = new DockPanel();
            DockPanel.SetDock(arrow, Dock.Left);
            content.Children.Add(arrow);
            content.Children.Add(text);
            var row = new Border
            {
                Child = content,
                Padding = new Thickness(6, 3, 8, 3),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = store.Name + (string.IsNullOrEmpty(store.Problem) ? string.Empty : "\n" + store.Problem)
                          + (closed ? "\n押すと、このメールボックスのフォルダを出す" : "\n押すと、このメールボックスのフォルダを隠す（中で選んでいたフォルダ・メールは外れる）")
                          + "\nドラッグすると、メールボックスの並びを変えられる",
            };
            row.MouseEnter += delegate { row.Background = Brush("HoverFill"); };
            row.MouseLeave += delegate { row.Background = Brushes.Transparent; };
            // 押して離したら開閉。押したまま動かしたら、見出しをドラッグして並べ替える（2026-11-28。利用者の判断。Outlook の並びは COM で読めないため）
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;   // 何もない所を押したこと（全部外す）にしない
                _pressedStore = e.ClickCount > 1 ? null : store.Name;
                _pressedAt = e.GetPosition(row);
            };
            row.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;
                var pressed = _pressedStore;
                _pressedStore = null;
                if (pressed != store.Name) return;
                var toggle = StoreToggleRequested;
                if (toggle != null) toggle(store.Name);
            };
            row.MouseMove += (sender, e) =>
            {
                if (_pressedStore != store.Name || e.LeftButton != MouseButtonState.Pressed) return;
                var moved = e.GetPosition(row) - _pressedAt;
                if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                _pressedStore = null;   // 離しても開閉しない
                DragDrop.DoDragDrop(row, new DataObject(StoreDragFormat, store.Name), DragDropEffects.Move);
            };
            row.AllowDrop = true;
            Action clearMark = () =>
            {
                row.BorderThickness = new Thickness(0);
                row.Padding = new Thickness(6, 3, 8, 3);
            };
            DragEventHandler over = (sender, e) =>
            {
                e.Handled = true;
                var from = e.Data.GetDataPresent(StoreDragFormat) ? e.Data.GetData(StoreDragFormat) as string : null;
                if (from == null || from == store.Name)
                {
                    e.Effects = DragDropEffects.None;
                    clearMark();
                    return;
                }
                e.Effects = DragDropEffects.Move;
                // 離す所に線（上半分なら上、下半分なら下）。線の分だけ余白を減らし、文字は動かさない
                var after = e.GetPosition(row).Y > row.ActualHeight / 2;
                row.BorderBrush = Brush("AccentBrush");
                row.BorderThickness = after ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0);
                row.Padding = after ? new Thickness(6, 3, 8, 1) : new Thickness(6, 1, 8, 3);
            };
            row.DragEnter += over;
            row.DragOver += over;
            row.DragLeave += (sender, e) => clearMark();
            row.Drop += (sender, e) =>
            {
                e.Handled = true;
                clearMark();
                var from = e.Data.GetDataPresent(StoreDragFormat) ? e.Data.GetData(StoreDragFormat) as string : null;
                if (from == null || from == store.Name) return;
                var after = e.GetPosition(row).Y > row.ActualHeight / 2;
                var target = store.Name;
                var requested = StoreMoveRequested;
                // 一覧を作り直すので、ドラッグが終わってから
                if (requested != null) Dispatcher.BeginInvoke(new Action(() => requested(from, target, after)));
            };
            return row;
        }

        /// <summary>フォルダの行: 頭に開閉の矢印、その右に名前（押すと選ぶ）。</summary>
        private UIElement FolderRow(OutlookBridge.Folder folder, bool open)
        {
            var row = Row(folder.Path, null, folder.Name, 34 + 14 * folder.Depth, false, true,
                          folder.Path + "\n押すとこのフォルダだけを選んで、パスを AI に渡す（「このフォルダ」になる。メールは渡さない）。Ctrl を押しながらだと足す・外す。何もない所を押すと全部外す");
            var arrow = Arrow(open);
            arrow.Cursor = Cursors.Hand;
            arrow.ToolTip = open ? "メールの一覧を閉じる" : "このフォルダのメールを件名で並べる（新しい順。スクロールすると続きを読む）";
            arrow.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;   // 行を押したこと（選ぶ）にしない
                if (e.ClickCount > 1) return;   // 2度押しで開いてすぐ閉じないように
                var toggle = ToggleRequested;
                if (toggle != null) toggle(folder.Path);
            };
            var content = (DockPanel)row.Child;
            DockPanel.SetDock(arrow, Dock.Left);
            content.Children.Insert(0, arrow);
            // 未読があれば、名前を太字にし、行の右に数を出す（2026-11-28。利用者の希望。数は「最新にする」で読み直し、画面でメールを開いて既読にしたら減らす）
            var count = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("AccentBrush"),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = UnreadTag,
            };
            DockPanel.SetDock(count, Dock.Right);
            content.Children.Insert(1, count);
            // 数の左に「既読にする」（行に載せたときだけ。押すとそのフォルダの未読を全部既読にする。2026-11-28。利用者の希望）。既読にしている間は「既読にしています…」を出し続ける
            var mark = new TextBlock
            {
                FontSize = 12,
                Foreground = Brush("AccentBrush"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Visibility = Visibility.Collapsed,
                Tag = MarkTag,
                ToolTip = "このフォルダの未読を全部既読にする（Outlook でも既読になる。下のフォルダはそのまま）",
            };
            mark.MouseEnter += delegate { if (!_marking.Contains(folder.Path)) mark.TextDecorations = TextDecorations.Underline; };
            mark.MouseLeave += delegate { mark.TextDecorations = null; };
            mark.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;   // 行を押したこと（選ぶ）にしない
                if (e.ClickCount > 1 || _marking.Contains(folder.Path)) return;
                var requested = MarkFolderReadRequested;
                if (requested != null) requested(folder.Path);
            };
            DockPanel.SetDock(mark, Dock.Right);
            content.Children.Insert(2, mark);
            row.MouseEnter += delegate { ShowMark(row, folder.Path, true); };
            row.MouseLeave += delegate { ShowMark(row, folder.Path, false); };
            _folderRows[folder.Path] = row;
            SetFolderUnread(row, folder.Path, _marking.Contains(folder.Path) ? 0 : folder.Unread);
            row.Padding = new Thickness(Math.Max(0, row.Padding.Left - 18), row.Padding.Top, row.Padding.Right, row.Padding.Bottom);
            return row;
        }

        /// <summary>
        /// 開閉の矢印（Tsuzuri のアウトラインの開閉 App.xaml の ExpandToggle と同じ形。2026-11-27。利用者の判断）: 右向きの「›」を線で描き、開いていれば 90 度回して下向きにする。
        /// AiLink にはその Style が無いので、ここで同じ形を描く。
        /// </summary>
        private static Border Arrow(bool open)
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
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return new Border { Child = path, Width = 18, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Stretch };
        }

        /// <summary>
        /// 行。key が null なら押せない（ストアの見出し・知らせ）。mail があればメールの行。selectable なら選んだ色を塗る（_rows に覚える）。
        /// </summary>
        private Border Row(string key, OutlookBridge.Mail mail, string label, double indent, bool isStore, bool selectable, string tip)
        {
            var text = new TextBlock
            {
                Text = label,
                FontSize = isStore ? 14 : 13,
                Foreground = isStore || key != null ? Brush("SidebarText") : Brush("TextMuted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var content = new DockPanel { LastChildFill = true };
            content.Children.Add(text);
            var row = new Border
            {
                Child = content,
                Padding = new Thickness(indent, 3, 8, 3),
                Background = Brushes.Transparent,
                ToolTip = tip,
            };
            if (key == null)
            {
                // 押せない行（ストアの見出し・知らせ）を押しても、何もない所を押したことにしない（選びを外さない）
                row.MouseLeftButtonDown += (sender, e) => e.Handled = true;
                return row;
            }

            if (selectable)
            {
                _rows.Add(new KeyValuePair<string, Border>(key, row));
                Paint(row, _chosen(key));
            }
            row.Cursor = Cursors.Hand;
            row.MouseEnter += delegate { if (!_chosen(key)) row.Background = Brush("HoverFill"); };
            row.MouseLeave += delegate { Paint(row, _chosen(key)); };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (e.ClickCount > 1) return;
                var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                if (mail != null)
                {
                    var clicked = MailClicked;
                    _clickedBox = row.Tag as MailBox;
                    if (clicked != null) clicked(mail, ctrl);
                }
                else
                {
                    var clicked = RowClicked;
                    if (clicked != null) clicked(key, ctrl);
                }
            };
            return row;
        }

        private void Paint(Border row, bool chosen)
        {
            row.Background = chosen ? Brush("SelectionFill") : Brushes.Transparent;
            var content = row.Child as DockPanel;
            if (content == null) return;
            foreach (var child in content.Children)
            {
                var text = child as TextBlock;
                if (text == null || ReferenceEquals(text.Tag, UnreadTag) || ReferenceEquals(text.Tag, UnreadDotTag) || ReferenceEquals(text.Tag, MarkTag)) continue;   // 開閉の矢印（Border）・未読の数・点は塗り替えない
                // 未読は白の太字（太字だけでは日本語の字で見分けにくかった。2026-11-28。利用者の指摘）
                var unread = ReferenceEquals(text.Tag, UnreadLabelTag);
                text.FontWeight = unread ? FontWeights.Bold : chosen ? FontWeights.SemiBold : FontWeights.Normal;
                text.Foreground = unread ? Brushes.White : chosen ? Brush("TextPrimary") : Brush("SidebarText");
            }
        }

        /// <summary>開いたフォルダのメールの箱（高さに上限があり、自分でスクロールする。一番下まで来たら次の分を頼む）。</summary>
        private sealed class MailBox
        {
            private readonly OutlookListView _owner;
            private readonly string _folder;
            private readonly double _indent;
            private readonly StackPanel _mails = new StackPanel();
            private readonly TextBlock _foot;
            private readonly ScrollViewer _scroll;
            private readonly HashSet<string> _shown = new HashSet<string>(StringComparer.Ordinal);
            private readonly Dictionary<string, Border> _mailRows = new Dictionary<string, Border>(StringComparer.Ordinal);
            private bool _more;
            private string _first;
            private bool _retry;

            public Border Root { get; private set; }

            /// <summary>ブックマークの段の箱（フォルダをまたいで並べる。読み足さない・下の知らせを出さない）。</summary>
            private bool Bookmarks
            {
                get { return _folder == BookmarksFolder; }
            }

            /// <summary>element がこの箱の中のものか。</summary>
            public bool Owns(UIElement element)
            {
                return element != null && _mails.Children.Contains(element);
            }

            public MailBox(OutlookListView owner, string folder, double indent)
            {
                _owner = owner;
                _folder = folder;
                _indent = indent;
                _foot = new TextBlock { FontSize = 12, Foreground = Brush("TextMuted"), Margin = new Thickness(indent, 3, 8, 4), TextWrapping = TextWrapping.Wrap };
                var inner = new StackPanel();
                inner.Children.Add(_mails);
                inner.Children.Add(_foot);
                _scroll = new ScrollViewer
                {
                    Content = inner,
                    MaxHeight = MailBoxHeight,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Focusable = false,
                    Background = Brushes.Transparent,
                };
                // 失敗のあとのやり直しは、利用者がスクロールしたときだけ（高さが変わっただけ・見えただけでは、やり直さない。自動で回り続けないように）
                _scroll.ScrollChanged += (sender, e) => AskMoreIfAtEnd(e.VerticalChange != 0);
                // 隠れていた（Excel のタブを出していた）箱が見えたら、見直す
                _scroll.IsVisibleChanged += (sender, e) => AskMoreIfAtEnd(false);
                // 箱の端でさらにホイールを回したら、外の一覧を動かす（ScrollViewer は動けなくても回したことを止めてしまうため）
                _scroll.PreviewMouseWheel += (sender, e) =>
                {
                    var atTop = _scroll.VerticalOffset <= 0;
                    var atBottom = _scroll.VerticalOffset >= _scroll.ScrollableHeight;
                    if (e.Delta < 0 && atBottom) AskMoreIfAtEnd(true);   // 下端では ScrollChanged が来ないので、ここで失敗のあとのやり直しを頼む
                    if (!((e.Delta > 0 && atTop) || (e.Delta < 0 && atBottom))) return;
                    e.Handled = true;
                    var outer = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = _scroll };
                    _owner._scroll.RaiseEvent(outer);
                };
                // 箱の中の何もない所を押しても、全部外したことにしない
                _scroll.MouseLeftButtonDown += (sender, e) => e.Handled = true;
                Root = new Border
                {
                    Child = _scroll,
                    BorderBrush = Brush("BorderBrushSoft"),
                    BorderThickness = new Thickness(0, 1, 0, 1),
                    Margin = new Thickness(0, 1, 0, 3),
                };
            }

            /// <summary>読んだ分で出し直す。まだ出していないメールだけを足す。</summary>
            public void Fill(OutlookLink.MailPage page)
            {
                if (page == null)
                {
                    _foot.Text = "読んでいます…";
                    _more = false;
                    return;
                }
                // 先頭が変わった（新しいメールが届いた・消えた）なら作り直す（足すだけだと新しい順でなくなるため）
                if (page.Mails.Count > 0 && _first != null && page.Mails[0].EntryId != _first)
                {
                    foreach (UIElement child in _mails.Children)
                    {
                        _owner._rows.RemoveAll(row => ReferenceEquals(row.Value, child));
                        _owner._stars.RemoveAll(star => ReferenceEquals(star.Item3, child));
                    }
                    _mails.Children.Clear();
                    _shown.Clear();
                    _mailRows.Clear();
                }
                // 読み直した一覧（いつも頭から読む）に無いメールの行は外す（2026-11-29 のレビュー。前は先頭が同じだと、消えたメールの行が残った）
                if (!Bookmarks && !page.Loading && page.Problem == null)
                {
                    var keep = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var mail in page.Mails) keep.Add(MailKey(mail.Folder, mail.EntryId));
                    foreach (var pair in _mailRows.Where(pair => !keep.Contains(pair.Key)).ToList())
                    {
                        var row = pair.Value;
                        _mails.Children.Remove(row);
                        _owner._rows.RemoveAll(item => ReferenceEquals(item.Value, row));
                        _owner._stars.RemoveAll(star => ReferenceEquals(star.Item3, row));
                        _mailRows.Remove(pair.Key);
                        _shown.Remove(pair.Key.Substring(pair.Key.IndexOf('\u0001') + 1));
                        if (pair.Key == _owner._bodyKey && _owner._bodyPanel != null && ReferenceEquals(_owner._bodyPanel.Parent, _mails))
                        {
                            _mails.Children.Remove(_owner._bodyPanel);   // 消えたメールの本文も閉じる
                            _owner._bodyPanel = null;
                            Tall(false);
                        }
                    }
                    if (page.Mails.Count == 0) _first = null;
                }
                if (page.Mails.Count > 0) _first = page.Mails[0].EntryId;
                foreach (var mail in page.Mails)
                {
                    if (!_shown.Add(mail.EntryId))
                    {
                        // 出している行は、読み直した未読の印に合わせる（Outlook で読んだ・未読に戻したなど。ブックマークは未読を覚えないので触らない）
                        Border shownRow;
                        var shownKey = MailKey(mail.Folder, mail.EntryId);
                        if (!Bookmarks && _mailRows.TryGetValue(shownKey, out shownRow)) _owner.SetUnread(shownRow, shownKey, mail.Unread);
                        continue;
                    }
                    var when = mail.Received == DateTime.MinValue ? string.Empty : mail.Received.ToString("M/d HH:mm", CultureInfo.InvariantCulture) + "  ";
                    var subject = mail.Subject.Length == 0 ? "（件名なし）" : mail.Subject;
                    var key = MailKey(mail.Folder, mail.EntryId);
                    var row = _owner.Row(key, mail, when + subject, _indent, false, true, null);
                    row.ToolTip = MailTip(mail, subject, Bookmarks);
                    row.Tag = this;
                    // 頭に星（字下げの分に置く）
                    var star = _owner.Star(mail, row);
                    DockPanel.SetDock(star, Dock.Left);
                    ((DockPanel)row.Child).Children.Insert(0, star);
                    // 星の右に未読の青い点（既読なら隠す）
                    var dot = new TextBlock
                    {
                        Text = "●",
                        FontSize = 8,
                        Foreground = Brush("AccentBrush"),
                        Margin = new Thickness(0, 0, 5, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Visibility = Visibility.Hidden,
                        Tag = UnreadDotTag,
                    };
                    DockPanel.SetDock(dot, Dock.Left);
                    ((DockPanel)row.Child).Children.Insert(1, dot);
                    row.Padding = new Thickness(Math.Max(0, _indent - 18), row.Padding.Top, row.Padding.Right, row.Padding.Bottom);
                    if (mail.Unread) _owner.SetUnread(row, key, true);
                    _mails.Children.Add(row);
                    _mailRows[key] = row;
                    if (key == _owner._bodyKey && (_owner._bodyPanel == null || _owner._bodyPanel.Parent == null))
                    {
                        _mails.Children.Add(_owner.BodyPanel(_indent));
                        Tall(true);
                    }
                }
                var shown = _shown.Count;
                if (Bookmarks)
                {
                    _more = false;
                    _retry = false;
                    _foot.Visibility = Visibility.Collapsed;
                    return;
                }
                // 続きがあれば、一番下まで来たら読む。読めなかったときは、利用者が一番下までスクロールしたときだけやり直す
                _more = !page.Loading && page.Problem == null && !page.Exhausted && shown < page.Total && shown < OutlookBridge.MaxListedMails;
                _retry = !page.Loading && page.Problem != null;
                _foot.Text = page.Loading ? "読んでいます…"
                             : page.Problem != null ? page.Problem + "（下までスクロールすると、やり直します）"
                             : page.Total == 0 ? "メールはありません"
                             : shown < page.Total ? (shown >= OutlookBridge.MaxListedMails ? "ここまで（" + page.Total + " 通のうち新しい " + shown + " 通。古いものは AI に探させる）" : "全 " + page.Total + " 通のうち " + shown + " 通（下までスクロールすると続きを読む）")
                             : "全 " + page.Total + " 通";
                _owner.Dispatcher.BeginInvoke(new Action(() => AskMoreIfAtEnd(false)), System.Windows.Threading.DispatcherPriority.Background);
            }

            /// <summary>メールの行のポップアップ: 件名・日時と、押したときのこと。</summary>
            private static object MailTip(OutlookBridge.Mail mail, string subject, bool withFolder)
            {
                var panel = new StackPanel { MaxWidth = 420 };
                panel.Children.Add(new TextBlock { Text = subject, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                if (mail.Received != DateTime.MinValue)
                    panel.Children.Add(new TextBlock { Text = mail.Received.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Opacity = 0.7, Margin = new Thickness(0, 2, 0, 0) });
                if (withFolder)
                    panel.Children.Add(new TextBlock { Text = "フォルダ: " + mail.Folder, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
                panel.Children.Add(new TextBlock
                {
                    Text = "押すと、このメールだけを選んで件名・日時・ID を AI に渡し、すぐ下に本文を開く（本文は AI に渡さない。もう一度押すか、本文を押すと閉じる）。Ctrl を押しながらだと、選びに足す・外すだけ",
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7,
                    Margin = new Thickness(0, 6, 0, 0),
                });
                return panel;
            }

            /// <summary>key のメールがこの箱にあれば、その行のすぐ下に本文の欄を入れる（見える所までスクロールする）。</summary>
            public bool PlaceBody(string key)
            {
                Border row;
                if (!_mailRows.TryGetValue(key, out row)) return false;
                var index = _mails.Children.IndexOf(row);
                if (index < 0) return false;
                var panel = _owner.BodyPanel(_indent);
                _mails.Children.Insert(index + 1, panel);
                Tall(true);
                // 本文の頭が見える所まで（長い本文の終わりまで飛ばないように、頭の分だけ）
                panel.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (panel.IsVisible) panel.BringIntoView(new Rect(0, 0, panel.ActualWidth, Math.Min(panel.ActualHeight, 80)));
                }), System.Windows.Threading.DispatcherPriority.Background);
                return true;
            }

            /// <summary>本文を開いている間は箱を高くする（狭い箱の中で本文を読まなくて済むように）。</summary>
            public void Tall(bool tall)
            {
                _scroll.MaxHeight = tall ? MailBoxTallHeight : MailBoxHeight;
            }

            /// <summary>一番下まで来ていて、続きがあれば頼む（中身が箱より短くて、スクロールできないときも）。byUser は利用者がスクロールしたとき（失敗のあとのやり直しはそのときだけ）。</summary>
            private void AskMoreIfAtEnd(bool byUser)
            {
                if (!_more && !(byUser && _retry)) return;
                if (!_scroll.IsVisible || _scroll.ViewportHeight <= 0) return;   // 隠れている箱は並べ直されず、いつも「一番下」に見えるため
                if (_scroll.ScrollableHeight - _scroll.VerticalOffset > 8) return;
                _more = false;   // 次の分が届くまで、何度も頼まない
                _retry = false;
                var more = _owner.MoreRequested;
                if (more != null) more(_folder);
            }
        }

        /// <summary>未読の数の TextBlock の印（Paint で名前と一緒に塗り替えないように）。</summary>
        private static readonly object UnreadTag = new object();

        /// <summary>未読の名前（フォルダ・件名）の TextBlock の印（Paint で太字にする）。</summary>
        private static readonly object UnreadLabelTag = new object();

        /// <summary>メールの行の、未読の青い点の印（既読なら隠す。場所は残し、件名の頭をそろえる）。</summary>
        private static readonly object UnreadDotTag = new object();

        /// <summary>行の名前の TextBlock（Row で最初に入れ、ほかは前に差し込むので、いつも最後）。</summary>
        private static TextBlock Label(Border row)
        {
            var content = row.Child as DockPanel;
            return content != null && content.Children.Count > 0 ? content.Children[content.Children.Count - 1] as TextBlock : null;
        }

        /// <summary>行の名前を、未読なら太字に、そうでなければ戻す。</summary>
        private void SetUnread(Border row, string key, bool unread)
        {
            var label = Label(row);
            if (label == null) return;
            label.Tag = unread ? UnreadLabelTag : null;
            foreach (var child in ((DockPanel)row.Child).Children)
            {
                var dot = child as TextBlock;
                if (dot != null && ReferenceEquals(dot.Tag, UnreadDotTag)) dot.Visibility = unread ? Visibility.Visible : Visibility.Hidden;
            }
            Paint(row, _chosen(key));
        }

        /// <summary>フォルダの行の「既読にする」の印（Paint で塗り替えない）。</summary>
        private static readonly object MarkTag = new object();

        /// <summary>フォルダの行の未読の数と太字を直す（0 なら数を隠す）。</summary>
        private void SetFolderUnread(Border row, string path, int unread)
        {
            foreach (var child in ((DockPanel)row.Child).Children)
            {
                var text = child as TextBlock;
                if (text == null || !ReferenceEquals(text.Tag, UnreadTag)) continue;
                text.Text = unread.ToString(CultureInfo.InvariantCulture);
                text.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            SetUnread(row, path, unread > 0);
            ShowMark(row, path, row.IsMouseOver);
        }

        /// <summary>
        /// フォルダの行の「既読にする」を出し直す: 既読にしている間は「既読にしています…」を出し続け、それ以外は、行に載せていて未読があるときだけ出す。
        /// </summary>
        private void ShowMark(Border row, string path, bool over)
        {
            var marking = _marking.Contains(path);
            var unread = CountOf(row) > 0;
            foreach (var child in ((DockPanel)row.Child).Children)
            {
                var text = child as TextBlock;
                if (text == null || !ReferenceEquals(text.Tag, MarkTag)) continue;
                text.Text = marking ? "既読にしています…" : "既読にする";
                text.Foreground = marking ? Brush("TextMuted") : Brush("AccentBrush");
                text.Cursor = marking ? null : Cursors.Hand;
                text.Visibility = marking || (over && unread) ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>
        /// メールを既読にした: そのメールの行（開いたフォルダの箱・ブックマーク）の太字を戻し、フォルダの未読の数を folderUnread にする（負なら数は触らない）。
        /// </summary>
        public void MarkRead(string mailKey, string folderPath, int folderUnread)
        {
            foreach (var row in _rows)
                if (row.Key == mailKey) SetUnread(row.Value, mailKey, false);
            Border folderRow;
            if (folderUnread >= 0 && _folderRows.TryGetValue(folderPath, out folderRow)) SetFolderUnread(folderRow, folderPath, folderUnread);
        }

        private static Brush Brush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Gray;
        }
    }
}
