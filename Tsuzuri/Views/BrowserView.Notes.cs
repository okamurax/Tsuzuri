using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Web;

namespace Tsuzuri.Views
{
    // BrowserView の一部: お気に入りの付箋（2026-12-17。利用者の希望）。
    // ・初めはページのアドレスに結んで、そのページを開くと出る作りだった。ログインのページなどは自動で別のアドレスへ移るものが多く、出したい所で出なかったので、
    //   お気に入りの 1 行に結ぶ形に変えた（同じ日。利用者の指摘）
    // ・お気に入りのサイトの行の右端に付箋のボタン。押すと、ページの右の列にその行の付箋が出る（ページは移らない。列は、ページが移っても × で閉じるまで出たまま）
    // ・お気に入りの 1 行に結ぶのは、付箋の置き場 1 つ。置き場の中に、付箋を何枚でも貼れる（カードで上から並べる。AI ターミナルのウィンドウの右の列と同じ見た目）
    // ・付箋のあるお気に入りを押して開くと、その付箋の列も一緒に出る
    // ・お気に入りを消しても、付箋は消さない。お気に入りの列の一番下の「リンク切れの付箋」に、消したお気に入りの名前で並ぶ（押すと出る。右クリックで全部消す）
    // ・カードの行を押すと、その行をコピーする。鉛筆で書き直し、チェックで終える（ほかの所を押しても覚えて終える。Esc でやめる）。空にして終えるか、ゴミ箱で外す
    // ・ページ（WebView2）は別の窓で、上に WPF の部品を重ねられないので、ページの右に列として並べる
    // ・ただのメモ（利用者の判断）。字はそのままファイルに書くので、パスワードの置き場にはしない
    // ・保存先: app.json の隣の browser-favorite-notes.json。読めなければ上書きしない（直せなくする）。決まりは Web/FavoriteNotes.cs（tools/page-diff で確かめる）
    // ・Claude には渡さない（利用者の道具。お気に入りと同じ。今の状態にも出さない）
    public sealed partial class BrowserView
    {
        private readonly FavoriteNotes _noteStore = new FavoriteNotes();
        private bool _notesBroken;
        private Border _notePanel;
        private TextBlock _noteHead, _noteEmpty;
        private StackPanel _noteCards;
        /// <summary>列に出している置き場（出していなければ null）。</summary>
        private string _noteLayoutId;
        /// <summary>書き直している付箋の番号（枚数と同じなら、新しい 1 枚。書いていなければ -1）。</summary>
        private int _noteEditIndex = -1;
        private TextBox _noteEdit;

        private const string GlyphNote = "", GlyphEdit = "", GlyphDone = "", GlyphCopy = "";
        private const double NoteWidth = 320;
        private static readonly Brush NoteYellow = new SolidColorBrush(Color.FromRgb(0xE8, 0xC5, 0x47));

        private static string NotesPath
        {
            get { return Path.Combine(Path.GetDirectoryName(AppSettings.StorePath), "browser-favorite-notes.json"); }
        }

        /// <summary>page の右に付箋の列を置いたもの（出していない間は列が無い）。</summary>
        private UIElement BuildNoteSide(UIElement page)
        {
            LoadNotes();
            _noteHead = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) };
            var add = new Button { Content = "＋ 付箋", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(4, 0, 0, 0), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "このお気に入りに、新しい付箋を貼って書く" };
            var tool = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (tool != null) add.Style = tool;
            add.Foreground = DarkUi.Res("AccentText");
            add.Click += delegate { BeginNoteEdit(_noteStore.Count(_noteLayoutId)); };
            var close = SmallButton(GlyphCancel, "付箋の列を閉じる（付箋は消えない。お気に入りの行のボタンでまた出せる）");
            close.Click += delegate { CloseNotes(); };
            var headRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(close, Dock.Right);
            DockPanel.SetDock(add, Dock.Right);
            headRow.Children.Add(close);
            headRow.Children.Add(add);
            headRow.Children.Add(_noteHead);

            _noteCards = new StackPanel();
            _noteEmpty = new TextBlock { Text = "付箋は、まだありません。「＋ 付箋」で貼れます（何枚でも）。", FontSize = 12, Foreground = DarkUi.Res("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 4, 4, 8) };
            var list = new StackPanel();
            list.Children.Add(_noteEmpty);
            list.Children.Add(_noteCards);
            var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };

            var body = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(headRow, Dock.Top);
            body.Children.Add(headRow);
            body.Children.Add(scroll);
            _notePanel = new Border { Width = NoteWidth, Padding = new Thickness(12, 8, 8, 8), Child = body, Visibility = Visibility.Collapsed };

            var dock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(_notePanel, Dock.Right);
            dock.Children.Add(_notePanel);
            dock.Children.Add(page);
            return dock;
        }

        private static Button SmallButton(string glyph, string tip)
        {
            var button = IconButton(glyph, tip, 12);
            button.Width = 24;
            button.Height = 24;
            button.Margin = new Thickness(1, 0, 1, 0);
            return button;
        }

        // ---- 読む・書く

        private void LoadNotes()
        {
            try
            {
                if (!File.Exists(NotesPath)) return;
                _noteStore.Load(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<List<NoteLayout>>(File.ReadAllText(NotesPath, Encoding.UTF8)));
            }
            catch (Exception)
            {
                _notesBroken = true;   // 読めないファイルは上書きしない（中の付箋が消える）
            }
        }

        private bool SaveNotes()
        {
            if (_notesBroken) return false;
            try
            {
                SafeFile.WriteAllText(NotesPath, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(_noteStore.Layouts), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                Dialog.Show(Window.GetWindow(this), "付箋を保存できませんでした: " + ex.Message, "ブラウザ");
                return false;
            }
        }

        private bool CanEditNotes()
        {
            if (!_notesBroken) return true;
            Dialog.Show(Window.GetWindow(this), "付箋のファイル（" + NotesPath + "）を読めなかったので、付箋は直せません（上書きすると中身が消えるため）。ファイルを直すか退かしてから、Tsuzuri を起動し直してください。", "ブラウザ");
            return false;
        }

        // ---- お気に入りとの結び

        private static FavoriteItem FindById(List<FavoriteItem> items, string id)
        {
            foreach (var item in items)
            {
                if (item.Items == null)
                {
                    if (item.Id == id) return item;
                    continue;
                }
                var found = FindById(item.Items, id);
                if (found != null) return found;
            }
            return null;
        }

        private static void CollectLive(List<FavoriteItem> items, Dictionary<string, KeyValuePair<string, string>> live)
        {
            foreach (var item in items)
            {
                if (item.Items != null) CollectLive(item.Items, live);
                else if (!string.IsNullOrEmpty(item.Id)) live[item.Id] = new KeyValuePair<string, string>(item.Name, item.Url);
            }
        }

        /// <summary>お気に入りの行の右端の、付箋のボタン（サイトの行だけ）。</summary>
        private Button NoteButtonFor(FavoriteItem item)
        {
            var count = _noteStore.Count(item.Id);
            var button = IconButton(GlyphNote, count > 0 ? "このお気に入りの付箋（" + count + " 枚）を出す" : "このお気に入りに付箋を貼る", 11);
            button.Width = 22;
            button.Height = 22;
            button.Margin = new Thickness(4, 0, 0, 0);
            if (count > 0) SetGlyph(button, GlyphNote, NoteYellow);
            else
            {
                SetGlyph(button, GlyphNote, DarkUi.Res("TextMuted"));
                button.Opacity = 0.5;
            }
            button.Click += delegate { ShowNotesFor(item, true); };
            return button;
        }

        /// <summary>
        /// そのお気に入りの付箋の列を出す。always でなければ、付箋が 1 枚でもあるときだけ（お気に入りを押して開いたとき）。
        /// 結ぶ印は、初めてボタンを押したときにお気に入りに付ける。
        /// </summary>
        private void ShowNotesFor(FavoriteItem item, bool always)
        {
            if (item == null || item.Items != null || _notePanel == null) return;
            if (!always && _noteStore.Count(item.Id) == 0)
            {
                // 付箋のないお気に入りを開いた: ほかのお気に入りの付箋を出したままにしない
                if (_noteLayoutId != null && _noteLayoutId != item.Id) CloseNotes();
                return;
            }
            if (string.IsNullOrEmpty(item.Id))
            {
                if (!CanEditFavorites()) return;
                item.Id = FavoriteNotes.NewId();
                if (!SaveFavorites())
                {
                    item.Id = null;
                    return;
                }
            }
            // 同じ行のボタンをもう一度押したら、列を閉じる
            if (always && _noteLayoutId == item.Id && _notePanel.Visibility == Visibility.Visible)
            {
                CloseNotes();
                return;
            }
            ShowLayout(item.Id);
        }

        private void ShowLayout(string id)
        {
            if (_noteEditIndex >= 0) EndNoteEdit(true);
            _noteLayoutId = id;
            _notePanel.Visibility = Visibility.Visible;
            RenderNotes();
        }

        private void CloseNotes()
        {
            if (_noteEditIndex >= 0) EndNoteEdit(true);
            _noteLayoutId = null;
            if (_notePanel != null) _notePanel.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// お気に入りを並べ直したとき（RebuildFavorites から）: 名前・場所の写しを今のお気に入りに合わせ、一番下に「リンク切れの付箋」を並べる。
        /// 出している置き場の題（リンク切れになったか）も合わせる。
        /// </summary>
        private void AddOrphanRows()
        {
            if (_notePanel == null) return;
            var live = new Dictionary<string, KeyValuePair<string, string>>(StringComparer.Ordinal);
            CollectLive(_favorites, live);
            if (_noteStore.Sync(live)) SaveNotes();
            if (_favoritesBroken) return;   // お気に入りを読めていないのに、全部をリンク切れとは言わない

            var orphans = _noteStore.Orphans(live.Keys);
            if (orphans.Count > 0)
            {
                _favoriteRows.Children.Add(new Border { Height = 1, Background = DarkUi.Res("BorderBrushSoft"), Margin = new Thickness(4, 12, 8, 6) });
                _favoriteRows.Children.Add(new TextBlock { Text = "リンク切れの付箋", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(8, 0, 8, 4), ToolTip = "消したお気に入りに貼ってあった付箋。押すと出る。右クリックで全部消す" });
                foreach (var orphan in orphans) _favoriteRows.Children.Add(OrphanRow(orphan));
            }
            if (_noteLayoutId != null && _noteEditIndex < 0) RenderNotes();
        }

        private Border OrphanRow(NoteLayout layout)
        {
            var id = layout.Id;
            var icon = new TextBlock { Text = GlyphNote, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, Foreground = NoteYellow, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 8, 0) };
            var count = new TextBlock { Text = layout.Notes.Count.ToString(), FontSize = 11, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };
            var label = new TextBlock { Text = FavoriteNotes.Label(layout), FontSize = 12.5, Foreground = DarkUi.Res("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var line = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(icon, Dock.Left);
            DockPanel.SetDock(count, Dock.Right);
            line.Children.Add(icon);
            line.Children.Add(count);
            line.Children.Add(label);
            var row = new Border
            {
                Child = line,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4, 0, 4, 0),
                Margin = new Thickness(0, 0, 4, 0),
                Background = Brushes.Transparent,
                ToolTip = FavoriteNotes.Label(layout) + (string.IsNullOrEmpty(layout.Url) ? string.Empty : "\n" + layout.Url) + "\n（お気に入りは消してある。付箋 " + layout.Notes.Count + " 枚）",
                Cursor = Cursors.Hand,
            };
            row.MouseEnter += delegate { row.Background = DarkUi.Res("HoverFill"); };
            row.MouseLeave += delegate { row.Background = Brushes.Transparent; };
            row.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;
                if (_noteLayoutId == id && _notePanel.Visibility == Visibility.Visible) CloseNotes();
                else ShowLayout(id);
            };
            var menu = ChromeMenu();
            var remove = new MenuItem { Header = "この付箋を全部消す" };
            remove.Click += delegate { RemoveOrphan(id); };
            menu.Items.Add(remove);
            row.ContextMenu = menu;
            return row;
        }

        private void RemoveOrphan(string id)
        {
            var layout = _noteStore.Find(id);
            if (layout == null || !CanEditNotes()) return;
            var question = "リンク切れの付箋「" + FavoriteNotes.Label(layout) + "」の " + layout.Notes.Count + " 枚を全部消しますか？（書いた字は消えます）";
            if (Dialog.Show(Window.GetWindow(this), question, "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (_noteLayoutId == id) CloseNotes();
            var kept = new NoteLayout { Id = layout.Id, Name = layout.Name, Url = layout.Url, Notes = layout.Notes.ToList() };
            _noteStore.RemoveLayout(id);
            if (!SaveNotes()) _noteStore.Load(_noteStore.Layouts.Concat(new[] { kept }).ToList());   // 書けなかったら戻す
            RebuildFavorites();
        }

        // ---- 列の中身

        private void RenderNotes()
        {
            if (_noteLayoutId == null) return;
            var favorite = FindById(_favorites, _noteLayoutId);
            var layout = _noteStore.Find(_noteLayoutId);
            if (favorite == null && layout == null)
            {
                // 付箋の無いまま、お気に入りを消した・リンク切れの最後の 1 枚を外した
                if (_noteEditIndex < 0)
                {
                    _noteLayoutId = null;
                    _notePanel.Visibility = Visibility.Collapsed;
                    return;
                }
            }
            var name = favorite != null ? (string.IsNullOrWhiteSpace(favorite.Name) ? favorite.Url ?? string.Empty : favorite.Name.Trim()) : FavoriteNotes.Label(layout) + "（リンク切れ）";
            _noteHead.Text = name;
            _noteHead.ToolTip = name;

            var notes = _noteStore.Notes(_noteLayoutId);
            _noteCards.Children.Clear();
            for (var i = 0; i < notes.Count; i++) _noteCards.Children.Add(i == _noteEditIndex ? EditCard(i, notes[i]) : NoteCard(i, notes[i]));
            if (_noteEditIndex == notes.Count) _noteCards.Children.Add(EditCard(notes.Count, string.Empty));
            _noteEmpty.Visibility = notes.Count == 0 && _noteEditIndex < 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static Border CardFrame(UIElement child)
        {
            // AI ターミナルのウィンドウの右の列のカードと同じ形
            return new Border
            {
                Child = child,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                Background = DarkUi.Res("ChromeBackground"),
                Padding = new Thickness(8, 6, 4, 8),
                Margin = new Thickness(0, 0, 0, 8),
            };
        }

        /// <summary>読むだけのカード（1 行ずつ。押すとその行をコピーする）。</summary>
        private Border NoteCard(int index, string text)
        {
            var hint = new TextBlock { FontSize = 11, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            var copy = SmallButton(GlyphCopy, "この付箋を全部コピーする");
            copy.Click += delegate { hint.Text = CopyText(text) ? "全部コピーしました" : "コピーできませんでした"; };
            var edit = SmallButton(GlyphEdit, "この付箋を書き直す");
            edit.Click += delegate { BeginNoteEdit(index); };
            var remove = SmallButton(GlyphDelete, "この付箋を外す");
            remove.Click += delegate { RemoveNote(index); };
            var head = new DockPanel { LastChildFill = true };
            foreach (var button in new[] { remove, edit, copy })
            {
                DockPanel.SetDock(button, Dock.Right);
                head.Children.Add(button);
            }
            head.Children.Add(hint);

            var stack = new StackPanel();
            stack.Children.Add(head);
            var first = true;
            foreach (var line in text.Split('\n'))
            {
                if (line.Trim().Length == 0)
                {
                    stack.Children.Add(new Border { Height = 8 });
                    continue;
                }
                var value = line.Trim();
                var row = new Border
                {
                    Background = Brushes.Transparent,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 2, 4, 2),
                    Cursor = Cursors.Hand,
                    ToolTip = "押すと、この行をコピーする",
                    Child = new TextBlock { Text = line, FontSize = first ? 13 : 12.5, FontWeight = first ? FontWeights.SemiBold : FontWeights.Normal, Foreground = DarkUi.Res("TextPrimary"), TextWrapping = TextWrapping.Wrap },
                };
                first = false;
                row.MouseEnter += delegate { row.Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)); };
                row.MouseLeave += delegate { row.Background = Brushes.Transparent; };
                row.MouseLeftButtonUp += delegate { hint.Text = CopyText(value) ? "コピーしました" : "コピーできませんでした"; };
                stack.Children.Add(row);
            }
            return CardFrame(stack);
        }

        private static bool CopyText(string text)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (Exception)
            {
                return false;   // ほかのアプリがクリップボードをつかんでいる
            }
        }

        /// <summary>書いている途中のカード。</summary>
        private Border EditCard(int index, string text)
        {
            var box = new TextBox
            {
                Text = (text ?? string.Empty).Replace("\n", "\r\n"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextPrimary"),
                CaretBrush = DarkUi.Res("TextPrimary"),
                FontSize = 13,
                Padding = new Thickness(2),
                MinHeight = 80,
                MaxHeight = 360,
                MaxLength = FavoriteNotes.MaxChars,
            };
            _noteEdit = box;
            var done = SmallButton(GlyphDone, "書き終える（覚える。Esc でやめる。空にして終えると、この付箋を外す）");
            done.Click += delegate { if (ReferenceEquals(_noteEdit, box)) EndNoteEdit(true); };
            var hint = new TextBlock { Text = "1 行目が題。行を押すとコピーできる", FontSize = 11, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            var head = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(done, Dock.Right);
            head.Children.Add(done);
            head.Children.Add(hint);
            // Esc: やめる（前の字のまま）。ほかの所を押した: 書いた字を覚えて終える（押し忘れて消えないように）
            box.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != Key.Escape || !ReferenceEquals(_noteEdit, box)) return;
                e.Handled = true;
                EndNoteEdit(false);
            };
            box.LostKeyboardFocus += (sender, e) =>
            {
                if (ReferenceEquals(_noteEdit, box) && _noteEditIndex == index && e.NewFocus != done) EndNoteEdit(true);
            };
            box.Loaded += delegate
            {
                if (!ReferenceEquals(_noteEdit, box)) return;
                box.Focus();
                box.CaretIndex = box.Text.Length;
            };
            var stack = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(head, Dock.Top);
            stack.Children.Add(head);
            stack.Children.Add(box);
            var card = CardFrame(stack);
            card.BorderBrush = DarkUi.Res("AccentBrush");
            return card;
        }

        private void BeginNoteEdit(int index)
        {
            if (_noteLayoutId == null || !CanEditNotes()) return;
            if (_noteEditIndex >= 0) EndNoteEdit(true);
            var count = _noteStore.Count(_noteLayoutId);
            if (index < 0 || index > count) return;
            if (index == count && count >= FavoriteNotes.MaxNotes)
            {
                Dialog.Show(Window.GetWindow(this), "付箋は、1 つのお気に入りに " + FavoriteNotes.MaxNotes + " 枚までです。", "ブラウザ");
                return;
            }
            _noteEditIndex = index;
            RenderNotes();
        }

        /// <summary>書き終える。save なら覚える（空なら、その付箋を外す）。書けなかったら、書いている途中のままにする（書いた字を捨てない）。</summary>
        private void EndNoteEdit(bool save)
        {
            if (_noteEditIndex < 0 || _noteLayoutId == null || _noteEdit == null)
            {
                _noteEditIndex = -1;
                _noteEdit = null;
                return;
            }
            var index = _noteEditIndex;
            var box = _noteEdit;
            var changed = false;
            if (save)
            {
                var id = _noteLayoutId;
                var favorite = FindById(_favorites, id);
                var before = _noteStore.Layouts.Select(layout => new NoteLayout { Id = layout.Id, Name = layout.Name, Url = layout.Url, Notes = layout.Notes.ToList() }).ToList();
                changed = _noteStore.Set(id, index, box.Text, favorite != null ? favorite.Name : null, favorite != null ? favorite.Url : null);
                if (changed && !SaveNotes())
                {
                    _noteStore.Load(before);
                    return;
                }
            }
            _noteEditIndex = -1;
            _noteEdit = null;
            // 枚数が変わると、お気に入りの行のボタンの色・リンク切れの一覧も変わる（並べ直しの中で、列も描き直す）
            if (changed) RebuildFavorites();
            else RenderNotes();
        }

        private void RemoveNote(int index)
        {
            if (_noteLayoutId == null || !CanEditNotes()) return;
            if (_noteEditIndex >= 0) EndNoteEdit(true);
            if (index < 0 || index >= _noteStore.Count(_noteLayoutId)) return;
            if (Dialog.Show(Window.GetWindow(this), "この付箋を外しますか？（書いた字は消えます）", "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var before = _noteStore.Layouts.Select(layout => new NoteLayout { Id = layout.Id, Name = layout.Name, Url = layout.Url, Notes = layout.Notes.ToList() }).ToList();
            if (!_noteStore.Set(_noteLayoutId, index, null, null, null)) return;
            if (!SaveNotes())
            {
                _noteStore.Load(before);
                return;
            }
            RebuildFavorites();
        }
    }
}
