using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace Tsuzuri.Views
{
    // BrowserView の一部: お気に入り（2026-12-09 にアドレスバーの下のバーとして作り、2026-12-14 に左の列にした。利用者の希望: フォルダで階層に分け、
    // 手で並べ替え、上の検索で打つたびに絞り込みたい）。
    // ・ページの左の列。上の段に「追加」（今のページ）・「新しいフォルダ」・「削除」（選んでいるもの）のボタン、その下に検索の欄
    //   （打つたびに、名前か場所に全部の語を含むものに絞る。✕ か Esc で消す。Enter で一番上のサイトを開く）、その下にフォルダの木
    // ・サイトは 1 回押すと今のタブで開く。フォルダは 1 回押すと開く・閉じる（開き方はファイルに覚える）。押したものが選んだもの（削除・追加の場所）
    // ・並べ替え: つかんで動かす（行の上の端・下の端は、その前・後ろへ。フォルダの真ん中は、その中へ。何もない所は一番下へ）。
    //   右クリックで名前・場所を変える・この中にフォルダを作る・このページを追加・削除。何もない所の右クリックで、フォルダを作る・Chrome のブックマークを取り込む
    // ・列の幅は境をつかんで変えられ、app.json に覚える（FavoritesWidthChanged → MainWindow.Browser.cs）
    // ・アドレスバーの右の ☆ でも今のページを足せる（もう入っていれば ★ で、押すと外すかを尋ねる）
    // ・保存先: app.json の隣の browser-favorites.json。読めなければ上書きしない（直せなくする）。アイコンは小さな PNG にして中に入れる
    // ・Claude には渡さない（利用者の道具。今の状態にも出さない）
    public sealed partial class BrowserView
    {
        public sealed class FavoriteItem
        {
            public string Name { get; set; }
            /// <summary>サイトの場所。フォルダなら null。</summary>
            public string Url { get; set; }
            /// <summary>アイコン（data:image/png;base64,… など。無ければ null）。</summary>
            public string Icon { get; set; }
            /// <summary>フォルダの中身（サイトなら null）。</summary>
            public List<FavoriteItem> Items { get; set; }
            /// <summary>フォルダを列で開いているか（2026-12-14。開き方を次の起動でも戻す）。</summary>
            public bool Open { get; set; }
            /// <summary>付箋の置き場と結ぶ印（2026-12-17。初めて付箋のボタンを押したときに付ける。無ければ null。BrowserView.Notes.cs）。</summary>
            public string Id { get; set; }
        }

        private List<FavoriteItem> _favorites = new List<FavoriteItem>();
        private bool _favoritesBroken;
        private Button _star;
        private StackPanel _favoriteRows;
        private TextBox _favoriteSearch;
        private Button _favoriteSearchClear;
        private Button _favoriteDelete;
        private ColumnDefinition _favoriteColumn;
        /// <summary>選んでいるもの（押したもの。削除するもの・追加する場所）。無ければ null。</summary>
        private FavoriteItem _favoriteSelected;
        private Point _dragFrom;
        /// <summary>左ボタンを押した行のもの（つかみ始める前）。</summary>
        private FavoriteItem _favoritePress;
        private bool _favoriteDragging;
        /// <summary>運んでいる間に印を付けている行。</summary>
        private Border _favoriteMark;

        private const double FavoritesDefaultWidth = 260, FavoritesMinWidth = 160, FavoritesMaxWidth = 640;

        /// <summary>お気に入りの列の幅を変えた（境を離したとき。覚えるのは MainWindow.Browser.cs）。</summary>
        public event Action<double> FavoritesWidthChanged;

        /// <summary>お気に入りの列の幅（覚えていた幅。0 なら標準）。</summary>
        public void SetFavoritesWidth(double width)
        {
            if (_favoriteColumn == null) return;
            _favoriteColumn.Width = new GridLength(width > 0 ? Math.Max(FavoritesMinWidth, Math.Min(FavoritesMaxWidth, width)) : FavoritesDefaultWidth);
        }

        private static string FavoritesPath
        {
            get { return Path.Combine(Path.GetDirectoryName(AppSettings.StorePath), "browser-favorites.json"); }
        }

        /// <summary>左にお気に入りの列、境、右に page を置いたもの。</summary>
        private UIElement BuildFavoritesSidebar(UIElement page)
        {
            LoadFavorites();

            var add = IconButton(GlyphAdd, "このページをお気に入りに追加（フォルダを選んでいればその中、サイトを選んでいればその下）");
            add.Click += delegate { AddCurrent(); };
            var folder = IconButton(GlyphNewFolder, "新しいフォルダ（フォルダを選んでいればその中）");
            folder.Click += delegate { NewFolder(); };
            _favoriteDelete = IconButton(GlyphDelete, "選んでいるお気に入りを削除");
            _favoriteDelete.Click += delegate { DeleteFavorite(_favoriteSelected); };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(add);
            buttons.Children.Add(folder);
            buttons.Children.Add(_favoriteDelete);
            var title = new TextBlock { Text = "お気に入り", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            var head = new DockPanel { Margin = new Thickness(2, 2, 2, 6) };
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);
            head.Children.Add(title);

            // 検索の欄（アドレスバーと同じ丸い形。左に虫眼鏡、右に ✕）
            _favoriteSearch = new TextBox
            {
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextPrimary"),
                CaretBrush = DarkUi.Res("TextPrimary"),
                FontSize = 12,
                Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var hint = new TextBlock { Text = "お気に入りを検索", FontSize = 12, Foreground = DarkUi.Res("TextMuted"), IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var glass = new TextBlock { Text = GlyphSearch, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            _favoriteSearchClear = IconButton(GlyphCancel, "検索の字を消す（Esc）", 10);
            _favoriteSearchClear.Width = 22;
            _favoriteSearchClear.Height = 22;
            _favoriteSearchClear.Visibility = Visibility.Collapsed;
            _favoriteSearchClear.Click += delegate
            {
                _favoriteSearch.Clear();
                _favoriteSearch.Focus();
            };
            var searchText = new Grid();
            searchText.Children.Add(hint);
            searchText.Children.Add(_favoriteSearch);
            var searchRow = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(glass, Dock.Left);
            DockPanel.SetDock(_favoriteSearchClear, Dock.Right);
            searchRow.Children.Add(glass);
            searchRow.Children.Add(_favoriteSearchClear);
            searchRow.Children.Add(searchText);
            var searchFrame = new Border
            {
                Child = searchRow,
                CornerRadius = new CornerRadius(15),
                Background = DarkUi.Res("ChromeBackground"),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(2),
                Padding = new Thickness(10, 0, 2, 0),
                Height = 30,
                Margin = new Thickness(4, 0, 4, 6),
                Cursor = Cursors.IBeam,
            };
            searchFrame.MouseLeftButtonDown += (sender, e) =>
            {
                Keyboard.Focus(_favoriteSearch);
                e.Handled = true;
            };
            _favoriteSearch.IsKeyboardFocusWithinChanged += delegate { searchFrame.BorderBrush = _favoriteSearch.IsKeyboardFocusWithin ? DarkUi.Res("AccentBrush") : Brushes.Transparent; };
            _favoriteSearch.TextChanged += delegate
            {
                var empty = _favoriteSearch.Text.Length == 0;
                hint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                _favoriteSearchClear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                RebuildFavorites();
            };
            _favoriteSearch.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key == Key.Escape && _favoriteSearch.Text.Length > 0)
                {
                    _favoriteSearch.Clear();
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter)
                {
                    // 絞り込んだ中の一番上のサイトを開く
                    var first = FavoriteRowsShown().FirstOrDefault(item => item.Items == null);
                    if (first != null)
                    {
                        Select(first);
                        Open(first);
                    }
                    e.Handled = true;
                }
            };

            _favoriteRows = new StackPanel { Margin = new Thickness(0, 0, 0, 24) };
            var scroll = new ScrollViewer { Content = _favoriteRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Background = Brushes.Transparent, AllowDrop = true, Focusable = false };
            scroll.DragOver += OnFavoriteDragOver;
            scroll.DragLeave += delegate { MarkDrop(null, DropPlace.None); };
            scroll.Drop += OnFavoriteDrop;
            scroll.ContextMenu = ListMenu();

            var side = new DockPanel { LastChildFill = true, Margin = new Thickness(6, 0, 0, 6) };
            DockPanel.SetDock(head, Dock.Top);
            DockPanel.SetDock(searchFrame, Dock.Top);
            side.Children.Add(head);
            side.Children.Add(searchFrame);
            side.Children.Add(scroll);

            // 境（つかんで幅を変える。離したら覚える）
            var splitter = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Focusable = false, ToolTip = "つかんで、お気に入りの列の幅を変える" };
            splitter.DragCompleted += delegate
            {
                var changed = FavoritesWidthChanged;
                if (changed != null && _favoriteColumn != null) changed(Math.Floor(_favoriteColumn.ActualWidth));
            };

            var grid = new Grid();
            _favoriteColumn = new ColumnDefinition { Width = new GridLength(FavoritesDefaultWidth), MinWidth = FavoritesMinWidth, MaxWidth = FavoritesMaxWidth };
            grid.ColumnDefinitions.Add(_favoriteColumn);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 });
            Grid.SetColumn(side, 0);
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(page, 2);
            grid.Children.Add(side);
            grid.Children.Add(splitter);
            grid.Children.Add(page);

            RebuildFavorites();
            FetchMissingIcons();
            return grid;
        }

        private Button BuildStar()
        {
            _star = IconButton(GlyphStar, "このページをお気に入りに追加");
            _star.Click += delegate { ToggleCurrent(); };
            return _star;
        }

        // ---- 読み書き

        private void LoadFavorites()
        {
            try
            {
                if (!File.Exists(FavoritesPath)) return;
                var loaded = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<List<FavoriteItem>>(File.ReadAllText(FavoritesPath, Encoding.UTF8));
                _favorites = loaded ?? new List<FavoriteItem>();
            }
            catch (Exception)
            {
                _favoritesBroken = true;   // 読めないファイルは上書きしない（中のお気に入りが消える）
            }
        }

        private bool SaveFavorites()
        {
            if (_favoritesBroken) return false;
            try
            {
                SafeFile.WriteAllText(FavoritesPath, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(_favorites), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                Dialog.Show(Window.GetWindow(this), "お気に入りを保存できませんでした: " + ex.Message, "ブラウザ");
                return false;
            }
        }

        private bool CanEditFavorites()
        {
            if (!_favoritesBroken) return true;
            Dialog.Show(Window.GetWindow(this), "お気に入りのファイル（" + FavoritesPath + "）を読めなかったので、お気に入りは直せません（上書きすると中身が消えるため）。ファイルを直すか退かしてから、Tsuzuri を起動し直してください。", "ブラウザ");
            return false;
        }

        // ---- 見た目

        /// <summary>検索の語（空白で区切る。無ければ空）。</summary>
        private string[] FavoriteWords()
        {
            var text = _favoriteSearch != null ? _favoriteSearch.Text : string.Empty;
            return text.Split(new[] { ' ', '　', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>名前か場所に、全部の語を含むか（大文字小文字は問わない）。</summary>
        private static bool FavoriteMatches(FavoriteItem item, string[] words)
        {
            var text = (item.Name ?? string.Empty) + "\n" + (item.Url ?? string.Empty);
            return words.All(word => text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>絞り込んで出すか（自分が合う・中に合うものがある）。</summary>
        private static bool FavoriteShown(FavoriteItem item, string[] words)
        {
            if (words.Length == 0 || FavoriteMatches(item, words)) return true;
            return item.Items != null && item.Items.Any(child => FavoriteShown(child, words));
        }

        /// <summary>今列に出している順のもの。</summary>
        private IEnumerable<FavoriteItem> FavoriteRowsShown()
        {
            if (_favoriteRows == null) yield break;
            foreach (var child in _favoriteRows.Children)
            {
                var row = child as Border;
                var item = row != null ? row.Tag as FavoriteItem : null;
                if (item != null) yield return item;
            }
        }

        private void RebuildFavorites()
        {
            if (_favoriteRows == null) return;
            _favoriteRows.Children.Clear();
            var words = FavoriteWords();
            if (_favoritesBroken)
                _favoriteRows.Children.Add(Note("お気に入りを読めませんでした（ファイルは上書きしません）"));
            else if (_favorites.Count == 0)
                _favoriteRows.Children.Add(Note("上の ＋ か、アドレスバーの ☆ で、このページを追加。右クリックで、フォルダを作る・Chrome のブックマークを取り込む"));
            else
            {
                AddRows(_favorites, 0, words);
                if (_favoriteRows.Children.Count == 0) _favoriteRows.Children.Add(Note("「" + string.Join(" ", words) + "」を含むお気に入りはありません"));
            }
            AddOrphanRows();   // 一番下に、リンク切れの付箋（BrowserView.Notes.cs）
            if (_favoriteSelected != null && OwnerOf(_favorites, _favoriteSelected) == null) _favoriteSelected = null;   // 消した
            if (_favoriteDelete != null) _favoriteDelete.IsEnabled = _favoriteSelected != null && !_favoritesBroken;
            UpdateStar();
        }

        private TextBlock Note(string text)
        {
            return new TextBlock { Text = text, Foreground = DarkUi.Res("TextMuted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 6, 8, 0) };
        }

        private void AddRows(List<FavoriteItem> items, int depth, string[] words)
        {
            foreach (var item in items)
            {
                if (!FavoriteShown(item, words)) continue;
                _favoriteRows.Children.Add(FavoriteRow(item, depth));
                if (item.Items == null) continue;
                // 絞り込んでいる間は、合うものの入ったフォルダを開いて出す（フォルダの名前が合えば中身を全部）。開き方の覚えは変えない
                var open = words.Length > 0 || item.Open;
                if (!open) continue;
                AddRows(item.Items, depth + 1, words.Length > 0 && FavoriteMatches(item, words) ? new string[0] : words);
            }
        }

        private Border FavoriteRow(FavoriteItem item, int depth)
        {
            var folder = item.Items != null;
            var open = folder && (item.Open || FavoriteWords().Length > 0);
            var line = new DockPanel { LastChildFill = true };
            var chevron = new TextBlock
            {
                Text = folder ? (open ? GlyphChevronDown : GlyphChevronRight) : string.Empty,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 9,
                Width = 14,
                Foreground = DarkUi.Res("TextMuted"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var icon = IconOf(item);
            icon.Margin = new Thickness(2, 0, 8, 0);
            var name = (item.Name ?? string.Empty).Trim();
            if (name.Length == 0) name = folder ? "（名前の無いフォルダ）" : item.Url ?? string.Empty;
            var label = new TextBlock { Text = name, FontSize = 12.5, Foreground = DarkUi.Res("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(chevron, Dock.Left);
            DockPanel.SetDock(icon, Dock.Left);
            line.Children.Add(chevron);
            line.Children.Add(icon);
            if (folder)
            {
                var count = new TextBlock { Text = item.Items.Count.ToString(), FontSize = 11, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };
                DockPanel.SetDock(count, Dock.Right);
                line.Children.Add(count);
            }
            else if (!string.IsNullOrEmpty(item.Url))
            {
                // 右端に付箋のボタン（サイトの行だけ。BrowserView.Notes.cs）
                var note = NoteButtonFor(item);
                DockPanel.SetDock(note, Dock.Right);
                line.Children.Add(note);
            }
            line.Children.Add(label);
            var selected = ReferenceEquals(item, _favoriteSelected);
            var row = new Border
            {
                Child = line,
                Tag = item,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4 + depth * 16, 0, 4, 0),
                Margin = new Thickness(0, 0, 4, 0),
                BorderThickness = new Thickness(0, 2, 0, 2),
                BorderBrush = Brushes.Transparent,
                Background = selected ? DarkUi.Res("AccentFill") : Brushes.Transparent,
                ToolTip = folder ? name + "（" + Count(item.Items) + " 件）" : (string.IsNullOrEmpty(item.Name) ? string.Empty : item.Name + "\n") + item.Url,
                Cursor = Cursors.Hand,
            };
            row.MouseEnter += delegate { if (!ReferenceEquals(item, _favoriteSelected)) row.Background = DarkUi.Res("HoverFill"); };
            row.MouseLeave += delegate { if (!ReferenceEquals(item, _favoriteSelected)) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonDown += (sender, e) =>
            {
                _favoritePress = item;
                _dragFrom = e.GetPosition(this);
            };
            row.MouseMove += (sender, e) =>
            {
                if (_favoritePress != item || e.LeftButton != MouseButtonState.Pressed || _favoritesBroken) return;
                var now = e.GetPosition(this);
                if (Math.Abs(now.X - _dragFrom.X) < 6 && Math.Abs(now.Y - _dragFrom.Y) < 6) return;
                _favoritePress = null;
                _favoriteDragging = true;
                try
                {
                    DragDrop.DoDragDrop(row, new DataObject(typeof(FavoriteItem), item), DragDropEffects.Move);
                }
                finally
                {
                    _favoriteDragging = false;
                    MarkDrop(null, DropPlace.None);
                }
            };
            row.MouseLeftButtonUp += (sender, e) =>
            {
                // 押して、つかまずに離したら: サイトは開く、フォルダは開く・閉じる
                if (_favoritePress != item || _favoriteDragging) return;
                _favoritePress = null;
                e.Handled = true;
                Select(item);
                if (folder)
                {
                    if (FavoriteWords().Length > 0) return;   // 絞り込んでいる間は、合うものの入ったフォルダを開いたまま出す（開き方の覚えは変えない）
                    item.Open = !item.Open;
                    SaveFavorites();   // 開き方を覚える
                    RebuildFavorites();
                }
                else Open(item);
            };
            // 真ん中のボタンで押したら、新しいタブで開く（Chrome と同じ）
            row.MouseDown += (sender, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle || folder || string.IsNullOrEmpty(item.Url)) return;
                e.Handled = true;
                Select(item);
                OpenTab(item.Url);
                ShowNotesFor(item, false);   // 付箋があれば、その列も出す
            };
            row.MouseRightButtonUp += delegate { Select(item); };
            row.ContextMenu = ItemMenu(item);
            return row;
        }

        /// <summary>選ぶ（行の地を合わせる）。</summary>
        private void Select(FavoriteItem item)
        {
            _favoriteSelected = item;
            if (_favoriteRows != null)
            {
                foreach (var child in _favoriteRows.Children)
                {
                    var row = child as Border;
                    if (row == null || !(row.Tag is FavoriteItem)) continue;
                    row.Background = ReferenceEquals(row.Tag, item) ? DarkUi.Res("AccentFill") : Brushes.Transparent;
                }
            }
            if (_favoriteDelete != null) _favoriteDelete.IsEnabled = item != null && !_favoritesBroken;
        }

        /// <summary>その中身の一覧を開いて（入っているフォルダを全部開いて）、選んで見えるようにする。</summary>
        private void Reveal(FavoriteItem item)
        {
            OpenParents(_favorites, item);
            _favoriteSelected = item;
            RebuildFavorites();
            foreach (var child in _favoriteRows.Children)
            {
                var row = child as Border;
                if (row != null && ReferenceEquals(row.Tag, item)) row.BringIntoView();
            }
        }

        private static bool OpenParents(List<FavoriteItem> items, FavoriteItem target)
        {
            foreach (var item in items)
            {
                if (ReferenceEquals(item, target)) return true;
                if (item.Items != null && OpenParents(item.Items, target))
                {
                    item.Open = true;
                    return true;
                }
            }
            return false;
        }

        private FrameworkElement IconOf(FavoriteItem item)
        {
            if (item.Items != null) return FolderIcon();   // Chrome の形のフォルダ（BrowserView.Chrome.cs）
            var image = DecodeIcon(item.Icon);
            if (image != null) return new Image { Source = image, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            // アイコンが無いサイトは、名前か場所の頭の 1 字を丸に
            var label = (item.Name ?? string.Empty).Trim();
            if (label.Length == 0)
            {
                Uri parsed;
                label = Uri.TryCreate(item.Url ?? string.Empty, UriKind.Absolute, out parsed) ? parsed.Host.Replace("www.", string.Empty) : "?";
            }
            if (label.Length == 0) label = "?";
            return new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(8),
                Background = DarkUi.Res("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = label.Substring(0, 1).ToUpperInvariant(), FontSize = 10, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
        }

        private static readonly Dictionary<string, ImageSource> IconCache = new Dictionary<string, ImageSource>(StringComparer.Ordinal);

        private static ImageSource DecodeIcon(string icon)
        {
            if (string.IsNullOrEmpty(icon)) return null;
            ImageSource cached;
            if (IconCache.TryGetValue(icon, out cached)) return cached;
            ImageSource made = null;
            try
            {
                var comma = icon.IndexOf(',');
                var bytes = Convert.FromBase64String(comma >= 0 ? icon.Substring(comma + 1) : icon);
                using (var stream = new MemoryStream(bytes))
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 32;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    made = image;
                }
            }
            catch (Exception)
            {
                made = null;
            }
            if (IconCache.Count > 2000) IconCache.Clear();
            IconCache[icon] = made;
            return made;
        }

        // ---- 右クリック

        private ContextMenu ItemMenu(FavoriteItem item)
        {
            var menu = ChromeMenu();   // Chrome の形のメニュー（BrowserView.Chrome.cs）
            if (item.Items == null)
            {
                var open = new MenuItem { Header = "開く" };
                open.Click += delegate { Open(item); };
                var newTab = new MenuItem { Header = "新しいタブで開く" };
                newTab.Click += delegate
                {
                    if (string.IsNullOrEmpty(item.Url)) return;
                    OpenTab(item.Url);
                    ShowNotesFor(item, false);
                };
                menu.Items.Add(open);
                menu.Items.Add(newTab);
                menu.Items.Add(new Separator());
            }
            var rename = new MenuItem { Header = "名前を変える…" };
            rename.Click += delegate
            {
                if (!CanEditFavorites()) return;
                var name = AskText("名前", item.Name ?? string.Empty);
                if (name == null) return;
                item.Name = name.Trim();
                Commit();
            };
            menu.Items.Add(rename);
            if (item.Items == null)
            {
                var place = new MenuItem { Header = "場所（URL）を変える…" };
                place.Click += delegate
                {
                    if (!CanEditFavorites()) return;
                    var url = AskText("場所（URL）", item.Url ?? string.Empty);
                    if (url == null) return;
                    // 打ち間違えが検索の場所になって黙って残らないように、http・https の場所だけ受ける
                    Uri parsed;
                    if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                    {
                        Dialog.Show(Window.GetWindow(this), "http:// か https:// で始まる場所を入れてください（変えていません）。", "ブラウザ");
                        return;
                    }
                    item.Url = parsed.AbsoluteUri;
                    Commit();
                };
                menu.Items.Add(place);
            }
            else
            {
                var add = new MenuItem { Header = "このページをこのフォルダに追加" };
                add.Click += delegate
                {
                    Select(item);
                    AddCurrent();
                };
                var sub = new MenuItem { Header = "この中に新しいフォルダ…" };
                sub.Click += delegate
                {
                    Select(item);
                    NewFolder();
                };
                menu.Items.Add(add);
                menu.Items.Add(sub);
            }
            menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = item.Items != null ? "このフォルダを削除（中身も）" : "削除" };
            remove.Click += delegate { DeleteFavorite(item); };
            menu.Items.Add(remove);
            return menu;
        }

        /// <summary>列の何もない所の右クリック。</summary>
        private ContextMenu ListMenu()
        {
            var menu = ChromeMenu();
            var add = new MenuItem { Header = "このページを一番下に追加" };
            add.Click += delegate
            {
                Select(null);
                AddCurrent();
            };
            var folder = new MenuItem { Header = "新しいフォルダ（一番下に）…" };
            folder.Click += delegate
            {
                Select(null);
                NewFolder();
            };
            var import = new MenuItem { Header = "Chrome・Edge のブックマークを取り込む…（書き出した HTML）" };
            import.Click += delegate { ImportBookmarks(); };
            menu.Items.Add(add);
            menu.Items.Add(folder);
            menu.Items.Add(new Separator());
            menu.Items.Add(import);
            return menu;
        }

        // ---- 足す・作る・消す

        /// <summary>
        /// 新しいものを入れる場所（選んでいるのがフォルダならその中の終わり、サイトならその下、無ければ一番下）。
        /// </summary>
        private void PlaceForNew(out List<FavoriteItem> owner, out int index)
        {
            var selected = _favoriteSelected;
            var selectedOwner = selected != null ? OwnerOf(_favorites, selected) : null;
            if (selected != null && selected.Items != null && selectedOwner != null)
            {
                owner = selected.Items;
                index = owner.Count;
                selected.Open = true;
                return;
            }
            if (selected != null && selectedOwner != null)
            {
                owner = selectedOwner;
                index = selectedOwner.IndexOf(selected) + 1;
                return;
            }
            owner = _favorites;
            index = _favorites.Count;
        }

        /// <summary>今のページを足す（もう入っていれば、それを選んで見せるだけ）。</summary>
        private void AddCurrent()
        {
            if (string.IsNullOrEmpty(Url) || Url == "about:blank" || !CanEditFavorites()) return;
            List<FavoriteItem> found;
            var existing = FindByUrl(_favorites, Url, out found);
            if (existing != null)
            {
                if (_favoriteSearch != null) _favoriteSearch.Clear();
                Reveal(existing);
                Dialog.Show(Window.GetWindow(this), "このページはもうお気に入りに入っています（選んで見せました）。", "ブラウザ");
                return;
            }
            List<FavoriteItem> owner;
            int index;
            PlaceForNew(out owner, out index);
            var item = new FavoriteItem { Name = PageTitle, Url = Url, Icon = _tab != null && _tab.Favicon != null && _tab.FaviconUrl == Url ? "data:image/png;base64," + Convert.ToBase64String(_tab.Favicon) : null };
            owner.Insert(Math.Max(0, Math.Min(index, owner.Count)), item);
            _favoriteSelected = item;
            if (_favoriteSearch != null) _favoriteSearch.Clear();
            Commit();
            Reveal(item);
        }

        private void NewFolder()
        {
            if (!CanEditFavorites()) return;
            var name = AskText("フォルダの名前", "新しいフォルダ");
            if (name == null) return;
            List<FavoriteItem> owner;
            int index;
            PlaceForNew(out owner, out index);
            var folder = new FavoriteItem { Name = name.Trim(), Items = new List<FavoriteItem>(), Open = true };
            owner.Insert(Math.Max(0, Math.Min(index, owner.Count)), folder);
            _favoriteSelected = folder;
            if (_favoriteSearch != null) _favoriteSearch.Clear();
            Commit();
            Reveal(folder);
        }

        private void DeleteFavorite(FavoriteItem item)
        {
            if (item == null || !CanEditFavorites()) return;
            var owner = OwnerOf(_favorites, item);
            if (owner == null) return;
            var name = string.IsNullOrEmpty(item.Name) ? item.Url ?? "（名前なし）" : item.Name;
            var question = item.Items != null && item.Items.Count > 0
                ? "フォルダ「" + name + "」と、その中の " + Count(item.Items) + " 件を削除しますか？"
                : "「" + name + "」を削除しますか？";
            if (Dialog.Show(Window.GetWindow(this), question, "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            // 消したあとは、同じ所の次（無ければ前、無ければ入っていたフォルダ）を選ぶ（続けて消せるように）
            var at = owner.IndexOf(item);
            owner.RemoveAt(at);
            _favoriteSelected = owner.Count > 0 ? owner[Math.Min(at, owner.Count - 1)] : ParentOf(_favorites, owner);
            Commit();
        }

        /// <summary>その一覧を中身に持つフォルダ（一番上の一覧なら null）。</summary>
        private static FavoriteItem ParentOf(List<FavoriteItem> items, List<FavoriteItem> list)
        {
            foreach (var item in items)
            {
                if (item.Items == null) continue;
                if (ReferenceEquals(item.Items, list)) return item;
                var found = ParentOf(item.Items, list);
                if (found != null) return found;
            }
            return null;
        }

        private static int Count(List<FavoriteItem> items)
        {
            return items.Sum(item => item.Items != null ? 1 + Count(item.Items) : 1);
        }

        private void Commit()
        {
            SaveFavorites();
            RebuildFavorites();
            FetchMissingIcons();
        }

        // ---- つかんで並べ替える

        private enum DropPlace { None, Before, After, Into }

        /// <summary>運んでいる所の行と、その行のどこか（上の端は前、下の端は後ろ、フォルダの真ん中は中へ）。行の外なら null。</summary>
        private Border DropTarget(DragEventArgs e, out DropPlace place)
        {
            place = DropPlace.None;
            foreach (var child in _favoriteRows.Children)
            {
                var row = child as Border;
                var item = row != null ? row.Tag as FavoriteItem : null;
                if (item == null) continue;
                var y = e.GetPosition(row).Y;
                if (y < 0 || y > row.ActualHeight) continue;
                var part = y / Math.Max(1, row.ActualHeight);
                if (item.Items != null) place = part < 0.25 ? DropPlace.Before : part > 0.75 ? DropPlace.After : DropPlace.Into;
                else place = part < 0.5 ? DropPlace.Before : DropPlace.After;
                return row;
            }
            return null;
        }

        private void MarkDrop(Border row, DropPlace place)
        {
            if (_favoriteMark != null && !ReferenceEquals(_favoriteMark, row))
            {
                _favoriteMark.BorderBrush = Brushes.Transparent;
                var old = _favoriteMark.Tag as FavoriteItem;
                _favoriteMark.Background = old != null && ReferenceEquals(old, _favoriteSelected) ? DarkUi.Res("AccentFill") : Brushes.Transparent;
            }
            _favoriteMark = row;
            if (row == null) return;
            var accentBrush = DarkUi.Res("AccentBrush") as SolidColorBrush;
            var accent = accentBrush != null ? accentBrush.Color : Colors.DodgerBlue;
            if (place == DropPlace.Into)
            {
                row.BorderBrush = Brushes.Transparent;
                row.Background = DarkUi.Res("HoverFill");
                return;
            }
            // 前・後ろは、行の上か下の線で示す（Border の上下の線を、どちらかだけ色にする）
            row.BorderBrush = new LinearGradientBrush(new GradientStopCollection
            {
                new GradientStop(place == DropPlace.Before ? accent : Colors.Transparent, 0),
                new GradientStop(place == DropPlace.Before ? accent : Colors.Transparent, 0.5),
                new GradientStop(place == DropPlace.After ? accent : Colors.Transparent, 0.5),
                new GradientStop(place == DropPlace.After ? accent : Colors.Transparent, 1),
            }, 90);
        }

        private void OnFavoriteDragOver(object sender, DragEventArgs e)
        {
            var moved = e.Data.GetData(typeof(FavoriteItem)) as FavoriteItem;
            e.Effects = moved != null ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
            if (moved == null) return;
            DropPlace place;
            var row = DropTarget(e, out place);
            var target = row != null ? (FavoriteItem)row.Tag : null;
            // 自分の上・自分の中へは落とせない
            if (target != null && (ReferenceEquals(target, moved) || Contains(moved, target))) row = null;
            MarkDrop(row, place);
        }

        private void OnFavoriteDrop(object sender, DragEventArgs e)
        {
            MarkDrop(null, DropPlace.None);
            var moved = e.Data.GetData(typeof(FavoriteItem)) as FavoriteItem;
            if (moved == null || !CanEditFavorites()) return;
            e.Handled = true;
            DropPlace place;
            var row = DropTarget(e, out place);
            var target = row != null ? (FavoriteItem)row.Tag : null;
            if (target != null && (ReferenceEquals(target, moved) || Contains(moved, target))) return;   // 自分の上・自分の中へは入れない
            var from = OwnerOf(_favorites, moved);
            if (from == null) return;   // 運んでいる間にほかで消えた
            List<FavoriteItem> into;
            int index;
            if (target == null)
            {
                into = _favorites;   // 何もない所: 一番下へ
                index = _favorites.Count;
            }
            else if (place == DropPlace.Into)
            {
                into = target.Items;
                index = into.Count;
                target.Open = true;
            }
            else
            {
                into = OwnerOf(_favorites, target);
                if (into == null) return;
                index = into.IndexOf(target) + (place == DropPlace.After ? 1 : 0);
            }
            var old = from.IndexOf(moved);
            from.RemoveAt(old);
            if (ReferenceEquals(from, into) && old < index) index--;
            into.Insert(Math.Max(0, Math.Min(index, into.Count)), moved);
            _favoriteSelected = moved;
            Commit();
        }

        // ---- アイコン（ファビコン）を取りに行く（2026-12-09。利用者の希望: お気に入りバーのアイコンはファビコンを取得して）。
        // アイコンの無いお気に入りについて、そのページの HTML の <link rel="icon"> を探し、無ければ /favicon.ico を、Tsuzuri から直に取りに行く
        // （外のアイコンのサービスには尋ねない。Cookie は送らない）。サイトごとに 1 度だけ（起動している間。取れなければ、そのページを開いたときに付く）

        private readonly HashSet<string> _iconTried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void FetchMissingIcons()
        {
            if (_favoritesBroken) return;
            var wanted = new List<string>();
            CollectMissing(_favorites, wanted);
            foreach (var url in wanted)
            {
                Uri page;
                if (!Uri.TryCreate(url, UriKind.Absolute, out page) || !_iconTried.Add(page.Host + ":" + page.Port)) continue;
                var host = page.Host;
                System.Threading.Tasks.Task.Run(() => FetchIcon(page)).ContinueWith(task =>
                {
                    var png = task.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? task.Result : null;
                    if (png == null || _favoritesBroken) return;
                    if (!FillIcons(_favorites, null, host, "data:image/png;base64," + Convert.ToBase64String(png))) return;
                    try
                    {
                        SafeFile.WriteAllText(FavoritesPath, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(_favorites), new UTF8Encoding(false));
                    }
                    catch (Exception)
                    {
                    }
                    RebuildFavorites();
                }, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
            }
        }

        private static void CollectMissing(List<FavoriteItem> items, List<string> wanted)
        {
            foreach (var item in items)
            {
                if (item.Items != null) CollectMissing(item.Items, wanted);
                else if (string.IsNullOrEmpty(item.Icon) && !string.IsNullOrEmpty(item.Url)) wanted.Add(item.Url);
            }
        }

        /// <summary>ページのアイコンを取ってきて、32 画素の PNG にする（裏のスレッドで）。取れなければ null。</summary>
        private static byte[] FetchIcon(Uri page)
        {
            var candidates = new List<Uri>();
            try
            {
                Uri final;
                var html = Fetch(page, 512 * 1024, out final);
                if (html != null)
                {
                    var text = Encoding.UTF8.GetString(html);
                    foreach (Match link in Regex.Matches(text, "<link\\b[^>]*>", RegexOptions.IgnoreCase))
                    {
                        var tag = link.Value;
                        var rel = Regex.Match(tag, "rel\\s*=\\s*[\"']?([^\"'>]+)", RegexOptions.IgnoreCase).Groups[1].Value.ToLowerInvariant();
                        if (!rel.Contains("icon")) continue;
                        var href = Regex.Match(tag, "href\\s*=\\s*[\"']?([^\"'\\s>]+)", RegexOptions.IgnoreCase).Groups[1].Value;
                        Uri icon;
                        if (href.Length == 0 || href.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(final ?? page, WebUtility.HtmlDecode(href), out icon)) continue;
                        if (icon.Scheme != Uri.UriSchemeHttp && icon.Scheme != Uri.UriSchemeHttps) continue;
                        if (rel.Contains("apple-touch")) candidates.Add(icon);   // 大きめ。ほかが無いときに
                        else candidates.Insert(0, icon);
                    }
                }
            }
            catch (Exception)
            {
            }
            candidates.Add(new Uri(page, "/favicon.ico"));
            foreach (var icon in candidates)
            {
                try
                {
                    Uri final;
                    var bytes = Fetch(icon, 1024 * 1024, out final);
                    var png = bytes != null ? Shrink(bytes) : null;
                    if (png != null) return png;
                }
                catch (Exception)
                {
                }
            }
            return null;
        }

        private static byte[] Fetch(Uri url, int max, out Uri final)
        {
            final = null;
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Timeout = 8000;
            request.ReadWriteTimeout = 8000;
            request.AllowAutoRedirect = true;
            request.MaximumAutomaticRedirections = 5;
            request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36 Edg/120.0";
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                if ((int)response.StatusCode >= 400) return null;
                final = response.ResponseUri;
                using (var stream = response.GetResponseStream())
                using (var copy = new MemoryStream())
                {
                    var buffer = new byte[16384];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        copy.Write(buffer, 0, read);
                        if (copy.Length > max) break;
                    }
                    return copy.ToArray();
                }
            }
        }

        private void Open(FavoriteItem item)
        {
            if (string.IsNullOrEmpty(item.Url)) return;
            Go(item.Url);
            ShowNotesFor(item, false);   // 付箋があれば、その列も出す
            if (_web != null) _web.Focus();
        }

        // ---- 足す・外す

        private FavoriteItem FindByUrl(List<FavoriteItem> items, string url, out List<FavoriteItem> owner)
        {
            foreach (var item in items)
            {
                if (item.Items == null && string.Equals(item.Url, url, StringComparison.Ordinal))
                {
                    owner = items;
                    return item;
                }
                if (item.Items != null)
                {
                    var found = FindByUrl(item.Items, url, out owner);
                    if (found != null) return found;
                }
            }
            owner = null;
            return null;
        }

        private void UpdateStar()
        {
            if (_star == null) return;
            List<FavoriteItem> owner;
            var found = !string.IsNullOrEmpty(Url) && FindByUrl(_favorites, Url, out owner) != null;
            SetGlyph(_star, found ? GlyphStarFilled : GlyphStar, found ? DarkUi.Res("AccentText") : null);
            _star.ToolTip = found ? "お気に入りに入っている（押すと外す）" : "このページをお気に入りに追加";
        }

        private void ToggleCurrent()
        {
            if (string.IsNullOrEmpty(Url) || !CanEditFavorites()) return;
            List<FavoriteItem> owner;
            var found = FindByUrl(_favorites, Url, out owner);
            if (found == null)
            {
                AddCurrent();
                return;
            }
            if (Dialog.Show(Window.GetWindow(this), "このページ（" + (string.IsNullOrEmpty(found.Name) ? found.Url : found.Name) + "）をお気に入りから外しますか？", "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            owner.Remove(found);
            Commit();
        }

        /// <summary>ページのアイコンが変わった（覚えておき、アイコンの無いお気に入りで同じ場所・同じサイトのものに付ける）。</summary>
        private async void OnFaviconChanged(Tab tab)
        {
            if (tab.Core == null || tab.Closed) return;
            var url = tab.Core.Source ?? string.Empty;
            byte[] png = null;
            try
            {
                using (var stream = await tab.Core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png))
                {
                    if (stream != null)
                    {
                        using (var copy = new MemoryStream())
                        {
                            stream.CopyTo(copy);
                            png = Shrink(copy.ToArray());
                        }
                    }
                }
            }
            catch (Exception)
            {
                png = null;
            }
            if (tab.Closed || url != (tab.Core.Source ?? string.Empty)) return;   // 待つ間にページが移った・タブを閉じた
            tab.Favicon = png;
            tab.FaviconUrl = url;
            UpdateTabIcon(tab);
            if (png == null || _favoritesBroken) return;
            Uri page;
            if (!Uri.TryCreate(url, UriKind.Absolute, out page)) return;
            var icon = "data:image/png;base64," + Convert.ToBase64String(png);
            if (FillIcons(_favorites, url, page.Host, icon))
            {
                // アイコンを付けただけなので、保存できなくても尋ねない（ページを開くたびに知らせが出ないように）
                try
                {
                    SafeFile.WriteAllText(FavoritesPath, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(_favorites), new UTF8Encoding(false));
                }
                catch (Exception)
                {
                }
                RebuildFavorites();
            }
        }

        private static bool FillIcons(List<FavoriteItem> items, string url, string host, string icon)
        {
            var changed = false;
            foreach (var item in items)
            {
                if (item.Items != null)
                {
                    changed |= FillIcons(item.Items, url, host, icon);
                    continue;
                }
                if (!string.IsNullOrEmpty(item.Icon)) continue;
                Uri parsed;
                if ((url != null && item.Url == url) || (Uri.TryCreate(item.Url ?? string.Empty, UriKind.Absolute, out parsed) && string.Equals(parsed.Host, host, StringComparison.OrdinalIgnoreCase)))
                {
                    item.Icon = icon;
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>アイコンを 32 画素の PNG に縮める（保存するファイルを小さく）。読めなければ null。</summary>
        private static byte[] Shrink(byte[] bytes)
        {
            try
            {
                using (var stream = new MemoryStream(bytes))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapSource frame = decoder.Frames[0];
                    if (frame.PixelWidth > 32) frame = new TransformedBitmap(frame, new ScaleTransform(32.0 / frame.PixelWidth, 32.0 / frame.PixelWidth));
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(frame));
                    using (var output = new MemoryStream())
                    {
                        encoder.Save(output);
                        return output.ToArray();
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>その項目が入っている一覧（一番上の一覧か、どこかのフォルダの中身）。無ければ null。</summary>
        private static List<FavoriteItem> OwnerOf(List<FavoriteItem> items, FavoriteItem target)
        {
            foreach (var item in items)
            {
                if (ReferenceEquals(item, target)) return items;
                if (item.Items == null) continue;
                var found = OwnerOf(item.Items, target);
                if (found != null) return found;
            }
            return null;
        }

        private static bool Contains(FavoriteItem folder, FavoriteItem target)
        {
            if (ReferenceEquals(folder, target)) return true;
            return folder.Items != null && folder.Items.Any(child => Contains(child, target));
        }

        // ---- 取り込み（Chrome・Edge の「ブックマークをエクスポート」の HTML）

        private void ImportBookmarks()
        {
            if (!CanEditFavorites()) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "書き出したブックマーク（HTML）を選ぶ", Filter = "ブックマークの HTML (*.html;*.htm)|*.html;*.htm|すべてのファイル (*.*)|*.*" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            List<FavoriteItem> bar;
            try
            {
                bar = ParseBookmarks(File.ReadAllText(dialog.FileName, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                Dialog.Show(Window.GetWindow(this), "読めませんでした: " + ex.Message, "ブラウザ");
                return;
            }
            if (bar.Count == 0)
            {
                Dialog.Show(Window.GetWindow(this), "ブックマークが見つかりませんでした（Chrome なら、ブックマーク マネージャの「︙」→「ブックマークをエクスポート」で書き出した HTML を選んでください）。", "ブラウザ");
                return;
            }
            var replace = _favorites.Count > 0 && Dialog.Show(Window.GetWindow(this), Count(bar) + " 件を見つけました。今のお気に入り（" + Count(_favorites) + " 件）を置き換えますか？\n「いいえ」なら、今のものの後ろに足します。", "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (replace) _favorites.Clear();
            _favorites.AddRange(bar);
            Commit();
        }

        /// <summary>ブックマークの HTML（Netscape の形）を読む。ブックマークバー（PERSONAL_TOOLBAR_FOLDER）があればその中身、無ければ全部。</summary>
        internal static List<FavoriteItem> ParseBookmarks(string html)
        {
            var root = new FavoriteItem { Items = new List<FavoriteItem>() };
            var stack = new Stack<FavoriteItem>();
            stack.Push(root);
            FavoriteItem pendingFolder = null;
            FavoriteItem toolbar = null;
            var token = new Regex("<DT>\\s*<H3([^>]*)>(.*?)</H3>|<DT>\\s*<A([^>]*)>(.*?)</A>|<DL>|</DL>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match match in token.Matches(html))
            {
                if (match.Groups[1].Success)
                {
                    var folder = new FavoriteItem { Name = WebUtility.HtmlDecode(Regex.Replace(match.Groups[2].Value, "<[^>]+>", string.Empty)).Trim(), Items = new List<FavoriteItem>() };
                    stack.Peek().Items.Add(folder);
                    pendingFolder = folder;
                    if (toolbar == null && Regex.IsMatch(match.Groups[1].Value, "PERSONAL_TOOLBAR_FOLDER\\s*=\\s*\"true\"", RegexOptions.IgnoreCase)) toolbar = folder;
                }
                else if (match.Groups[3].Success)
                {
                    var attributes = match.Groups[3].Value;
                    var href = Attribute(attributes, "HREF");
                    Uri parsed;
                    if (!Uri.TryCreate(href, UriKind.Absolute, out parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)) continue;   // javascript: などは取り込まない
                    var icon = Attribute(attributes, "ICON");
                    stack.Peek().Items.Add(new FavoriteItem
                    {
                        Name = WebUtility.HtmlDecode(Regex.Replace(match.Groups[4].Value, "<[^>]+>", string.Empty)).Trim(),
                        Url = parsed.AbsoluteUri,
                        Icon = icon.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ? icon : null,
                    });
                }
                else if (match.Value.Equals("<DL>", StringComparison.OrdinalIgnoreCase))
                {
                    if (pendingFolder != null) stack.Push(pendingFolder);
                    else stack.Push(stack.Peek());   // 頭の <DL>（ルート）
                    pendingFolder = null;
                }
                else if (stack.Count > 1) stack.Pop();
            }
            if (toolbar != null) return toolbar.Items;
            return root.Items;
        }

        private static string Attribute(string attributes, string name)
        {
            var match = Regex.Match(attributes, name + "\\s*=\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : string.Empty;
        }

        // ---- 字を尋ねる小さな窓

        private string AskText(string label, string initial)
        {
            var owner = Window.GetWindow(this);
            var box = new TextBox { Text = initial, FontSize = 13, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 6, 0, 12), MinWidth = 380 };
            var ok = new Button { Content = "OK", IsDefault = true, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            var body = new StackPanel { Margin = new Thickness(16) };
            body.Children.Add(new TextBlock { Text = label, Foreground = DarkUi.Res("TextPrimary") });
            body.Children.Add(box);
            body.Children.Add(buttons);
            var window = new Window { Title = "ブラウザ — " + label, Content = body, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = owner, ShowInTaskbar = false, Background = DarkUi.Res("PageBackground") };
            DarkUi.Prepare(window);
            ok.Click += delegate { window.DialogResult = true; };
            window.Loaded += delegate
            {
                box.Focus();
                box.SelectAll();
            };
            return window.ShowDialog() == true ? box.Text : null;
        }
    }
}
