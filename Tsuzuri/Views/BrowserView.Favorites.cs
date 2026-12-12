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
    // BrowserView の一部: お気に入りバー（2026-12-09。利用者の希望: バーしか使わないので、バーだけあればいい）。
    // ・アドレスバーの下の 1 段。サイトはアイコン（名前があれば名前も）、フォルダはフォルダの印（押すと中身のメニュー。フォルダの中のフォルダも）。入りきらない分は右端の「»」
    // ・足す: アドレスバーの右の ☆（今のページをバーの右端に。もう入っていれば ★ で、押すと外すかを尋ねる）。バーの何もない所の右クリックでも足せる・フォルダを作れる
    // ・並べ替え: つかんで動かす（フォルダの真ん中に落とすと、そのフォルダの中へ。フォルダの中のものもつかんでバーへ出せる）。右クリックで名前・場所を変える・消す・バーへ出す
    // ・取り込み: Chrome・Edge の「ブックマークをエクスポート」の HTML から、ブックマークバーの中身を（アイコンも）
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
        }

        private List<FavoriteItem> _favorites = new List<FavoriteItem>();
        private bool _favoritesBroken;
        private StackPanel _favoriteStrip;
        private Button _favoriteMore;
        private Button _star;
        private Border _favoriteBar;
        private Point _dragFrom;
        private FavoriteItem _dragItem;
        /// <summary>メニューの中で左ボタンを押した項目（つかむ前）。</summary>
        private FavoriteItem _menuPress;

        private static string FavoritesPath
        {
            get { return Path.Combine(Path.GetDirectoryName(AppSettings.StorePath), "browser-favorites.json"); }
        }

        private UIElement BuildFavoritesBar()
        {
            LoadFavorites();
            _favoriteStrip = new StackPanel { Orientation = Orientation.Horizontal };
            _favoriteMore = new Button { Style = RoundStyle, Content = new TextBlock { Text = "»", FontSize = 15, Foreground = DarkUi.Res("TextPrimary") }, Width = 28, Height = 28, Padding = new Thickness(0), Visibility = Visibility.Collapsed, ToolTip = "入りきらないお気に入り" };
            _favoriteMore.Click += delegate { ShowOverflow(); };
            var clip = new Border { ClipToBounds = true, Child = _favoriteStrip, Background = Brushes.Transparent };
            var row = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(_favoriteMore, Dock.Right);
            row.Children.Add(_favoriteMore);
            row.Children.Add(clip);
            _favoriteBar = new Border { Child = row, Padding = new Thickness(8, 0, 8, 4), MinHeight = 32, Background = Brushes.Transparent, AllowDrop = true };
            _favoriteBar.SizeChanged += delegate { FitFavorites(); };
            _favoriteBar.DragOver += OnFavoriteDragOver;
            _favoriteBar.Drop += OnFavoriteDrop;
            _favoriteBar.ContextMenu = BarMenu();
            RebuildFavorites();
            FetchMissingIcons();
            return _favoriteBar;
        }

        private Button BuildStar()
        {
            _star = IconButton(GlyphStar, "このページをお気に入りバーに追加");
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

        private void RebuildFavorites()
        {
            if (_favoriteStrip == null) return;
            _favoriteStrip.Children.Clear();
            if (_favoritesBroken)
                _favoriteStrip.Children.Add(new TextBlock { Text = "お気に入りを読めませんでした（ファイルは上書きしません）", Foreground = DarkUi.Res("TextMuted"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) });
            else if (_favorites.Count == 0)
                _favoriteStrip.Children.Add(new TextBlock { Text = "☆ でこのページを追加。右クリックで、フォルダを作る・Chrome のブックマークを取り込む", Foreground = DarkUi.Res("TextMuted"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) });
            foreach (var item in _favorites) _favoriteStrip.Children.Add(FavoriteButton(item));
            UpdateStar();
            Dispatcher.BeginInvoke(new Action(FitFavorites), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private Button FavoriteButton(FavoriteItem item)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(IconOf(item));
            var name = (item.Name ?? string.Empty).Trim();
            if (name.Length > 0) content.Children.Add(new TextBlock { Text = name.Length > 20 ? name.Substring(0, 20) + "…" : name, FontSize = 12, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = DarkUi.Res("TextPrimary") });
            // Chrome のお気に入りバーの形: 丸みのある地が上に乗ったときだけ出る。アイコン 16 点・字 12 点
            var button = new Button { Style = RoundStyle, Content = content, Tag = item, Height = 28, Padding = new Thickness(name.Length > 0 ? 8 : 6, 0, name.Length > 0 ? 10 : 6, 0), Margin = new Thickness(0, 0, 2, 0) };
            button.ToolTip = item.Items != null ? (name.Length > 0 ? name : "フォルダ") + "（" + item.Items.Count + " 件）" : (name.Length > 0 ? name + "\n" : string.Empty) + item.Url;
            button.Click += delegate
            {
                if (_dragItem != null) return;
                if (item.Items != null) OpenFolder(button, item);
                else Open(item);
            };
            button.PreviewMouseLeftButtonDown += (sender, e) => { _dragFrom = e.GetPosition(this); _dragItem = null; };
            button.PreviewMouseMove += (sender, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _favoritesBroken) return;
                var now = e.GetPosition(this);
                if (Math.Abs(now.X - _dragFrom.X) < 6 && Math.Abs(now.Y - _dragFrom.Y) < 6) return;
                _dragItem = item;
                try
                {
                    DragDrop.DoDragDrop(button, new DataObject(typeof(FavoriteItem), item), DragDropEffects.Move);
                }
                finally
                {
                    Dispatcher.BeginInvoke(new Action(() => _dragItem = null));
                }
            };
            button.ContextMenu = ItemMenu(item, _favorites);
            return button;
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

        /// <summary>入りきらないものを隠して、「»」に回す。</summary>
        private void FitFavorites()
        {
            if (_favoriteStrip == null || _favoriteBar == null) return;
            var total = 0.0;
            foreach (UIElement child in _favoriteStrip.Children)
            {
                child.Visibility = Visibility.Visible;
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                total += child.DesiredSize.Width;
            }
            // 全部入るなら「»」の分を空けない
            var room = total <= _favoriteBar.ActualWidth ? double.PositiveInfinity : _favoriteBar.ActualWidth - 36;
            var used = 0.0;
            var hidden = false;
            foreach (UIElement child in _favoriteStrip.Children)
            {
                used += child.DesiredSize.Width;
                if (used > room && child is Button)
                {
                    child.Visibility = Visibility.Collapsed;
                    hidden = true;
                }
            }
            _favoriteMore.Visibility = hidden ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShowOverflow()
        {
            var menu = ChromeMenu();   // Chrome の形のメニュー（BrowserView.Chrome.cs）
            menu.PlacementTarget = _favoriteMore;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            foreach (UIElement child in _favoriteStrip.Children)
            {
                var button = child as Button;
                if (button == null || button.Visibility == Visibility.Visible) continue;
                menu.Items.Add(MenuOf((FavoriteItem)button.Tag, _favorites));
            }
            ShowFavoriteMenu(menu);
        }

        private void OpenFolder(Button button, FavoriteItem folder)
        {
            var menu = ChromeMenu();
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            FillFolderMenu(menu.Items, folder);
            ShowFavoriteMenu(menu);
        }

        // メニューの中の項目もつかめる（2026-12-11。利用者の指摘: バーに作ったフォルダの中から、バーへ移せない）。
        // 中のフォルダ（サブメニュー）の項目の知らせも、外のメニューへ順に届くので、いちばん外のメニューで動きを見る
        private void ShowFavoriteMenu(ContextMenu menu)
        {
            _menuPress = null;
            menu.PreviewMouseMove += (sender, e) =>
            {
                var item = _menuPress;
                if (item == null || e.LeftButton != MouseButtonState.Pressed || _favoritesBroken) return;
                var now = e.GetPosition(this);
                if (Math.Abs(now.X - _dragFrom.X) < 6 && Math.Abs(now.Y - _dragFrom.Y) < 6) return;
                _menuPress = null;
                _dragItem = item;
                e.Handled = true;
                // ボタンを押している今、その場で運び始める。メニューは運んでいる間に閉じる（運ぶ間も知らせは回るので、BeginInvoke の閉じるが先に効く）。
                // 前はメニューを閉じてから、あとでボタンを押したままかを確かめて運んでいたが、メニューの窓が消えたあとはボタンが離れたと見えることがあり、
                // 運び始めなかった（2026-12-12。利用者の指摘: お気に入りのフォルダからバーにドラッグできない）
                Dispatcher.BeginInvoke(new Action(() => menu.IsOpen = false));
                try
                {
                    DragDrop.DoDragDrop(this, new DataObject(typeof(FavoriteItem), item), DragDropEffects.Move);
                }
                finally
                {
                    _dragItem = null;
                    menu.IsOpen = false;
                }
            };
            menu.PreviewMouseLeftButtonUp += delegate { _menuPress = null; };
            menu.IsOpen = true;
        }

        private void FillFolderMenu(ItemCollection items, FavoriteItem folder)
        {
            if (folder.Items.Count == 0) items.Add(new MenuItem { Header = "（空）", IsEnabled = false });
            foreach (var child in folder.Items) items.Add(MenuOf(child, folder.Items));
            items.Add(new Separator());
            var add = new MenuItem { Header = "このページをこのフォルダに追加" };
            add.Click += delegate { AddCurrentTo(folder.Items); };
            items.Add(add);
        }

        private MenuItem MenuOf(FavoriteItem item, List<FavoriteItem> owner)
        {
            var name = (item.Name ?? string.Empty).Trim();
            // 名前の無いものはアイコンだけ（2026-12-12。利用者の希望: Chrome と同じく、フォルダの中でもアイコンだけで出せるように。前は場所を出していた）
            var entry = new MenuItem { Header = name, Icon = IconOf(item), ToolTip = item.Items != null ? (name.Length > 0 ? name : "フォルダ") + "（" + item.Items.Count + " 件）" : (name.Length > 0 ? name + "\n" : string.Empty) + item.Url };
            if (item.Items != null)
            {
                // サブメニューは開くときに作る（深いフォルダでも、開くまで中を作らない）
                entry.Items.Add(new MenuItem { Header = "…" });
                entry.SubmenuOpened += (sender, e) =>
                {
                    if (!ReferenceEquals(e.OriginalSource, entry)) return;
                    entry.Items.Clear();
                    FillFolderMenu(entry.Items, item);
                };
            }
            else entry.Click += (sender, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, entry)) return;
                Open(item);
            };
            // フォルダの中（開いたメニューの中）の項目は、WPF がメニューを開いている間、項目の ContextMenu を出さない（2026-12-09。利用者の指摘:
            // フォルダに入れたものを右クリックしてもメニューが出ない）。右ボタンを離したときに、こちらでマウスの所に出す。
            // 外のフォルダの項目にも同じ知らせが先に届く（下へ降りる Preview）ので、押したのがこの項目かを確かめる
            entry.PreviewMouseLeftButtonDown += (sender, e) =>
            {
                if (InnermostMenuItem(e.OriginalSource) != entry) return;
                _menuPress = item;
                _dragFrom = e.GetPosition(this);
            };
            entry.PreviewMouseRightButtonDown += (sender, e) => { if (InnermostMenuItem(e.OriginalSource) == entry) e.Handled = true; };
            entry.PreviewMouseRightButtonUp += (sender, e) =>
            {
                if (InnermostMenuItem(e.OriginalSource) != entry) return;
                e.Handled = true;
                var menu = ItemMenu(item, owner);
                menu.PlacementTarget = this;
                menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                Dispatcher.BeginInvoke(new Action(() => menu.IsOpen = true));
            };
            return entry;
        }

        /// <summary>押した所を含む、一番内側のメニューの項目。</summary>
        private static MenuItem InnermostMenuItem(object source)
        {
            var node = source as DependencyObject;
            while (node != null && !(node is MenuItem))
                node = node is Visual || node is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            return node as MenuItem;
        }

        private ContextMenu ItemMenu(FavoriteItem item, List<FavoriteItem> owner)
        {
            var menu = ChromeMenu();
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
                add.Click += delegate { AddCurrentTo(item.Items); };
                menu.Items.Add(add);
            }
            if (!ReferenceEquals(owner, _favorites))
            {
                var toBar = new MenuItem { Header = "バーへ出す" };
                toBar.Click += delegate
                {
                    if (!CanEditFavorites() || !owner.Remove(item)) return;
                    _favorites.Add(item);
                    Commit();
                };
                menu.Items.Add(toBar);
            }
            var remove = new MenuItem { Header = item.Items != null ? "このフォルダを消す（中身も）" : "消す" };
            remove.Click += delegate
            {
                if (!CanEditFavorites()) return;
                if (item.Items != null && item.Items.Count > 0 &&
                    Dialog.Show(Window.GetWindow(this), "フォルダ「" + (item.Name ?? string.Empty) + "」と、その中の " + Count(item.Items) + " 件を消しますか？", "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                owner.Remove(item);
                Commit();
            };
            menu.Items.Add(remove);
            return menu;
        }

        private ContextMenu BarMenu()
        {
            var menu = ChromeMenu();
            var add = new MenuItem { Header = "このページを追加" };
            add.Click += delegate { AddCurrentTo(_favorites); };
            var folder = new MenuItem { Header = "新しいフォルダ…" };
            folder.Click += delegate
            {
                if (!CanEditFavorites()) return;
                var name = AskText("フォルダの名前", "新しいフォルダ");
                if (name == null) return;
                _favorites.Add(new FavoriteItem { Name = name.Trim(), Items = new List<FavoriteItem>() });
                Commit();
            };
            var import = new MenuItem { Header = "Chrome・Edge のブックマークを取り込む…（書き出した HTML）" };
            import.Click += delegate { ImportBookmarks(); };
            menu.Items.Add(add);
            menu.Items.Add(folder);
            menu.Items.Add(new Separator());
            menu.Items.Add(import);
            return menu;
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
            _star.ToolTip = found ? "お気に入りに入っている（押すと外す）" : "このページをお気に入りバーに追加";
        }

        private void ToggleCurrent()
        {
            if (string.IsNullOrEmpty(Url) || !CanEditFavorites()) return;
            List<FavoriteItem> owner;
            var found = FindByUrl(_favorites, Url, out owner);
            if (found == null)
            {
                AddCurrentTo(_favorites);
                return;
            }
            if (Dialog.Show(Window.GetWindow(this), "このページ（" + (string.IsNullOrEmpty(found.Name) ? found.Url : found.Name) + "）をお気に入りから外しますか？", "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            owner.Remove(found);
            Commit();
        }

        private void AddCurrentTo(List<FavoriteItem> items)
        {
            if (string.IsNullOrEmpty(Url) || Url == "about:blank" || !CanEditFavorites()) return;
            items.Add(new FavoriteItem { Name = PageTitle, Url = Url, Icon = _tab != null && _tab.Favicon != null && _tab.FaviconUrl == Url ? "data:image/png;base64," + Convert.ToBase64String(_tab.Favicon) : null });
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

        // ---- つかんで並べ替える

        private void OnFavoriteDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(typeof(FavoriteItem)) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnFavoriteDrop(object sender, DragEventArgs e)
        {
            var moved = e.Data.GetData(typeof(FavoriteItem)) as FavoriteItem;
            if (moved == null || !CanEditFavorites()) return;
            e.Handled = true;
            var x = e.GetPosition(_favoriteStrip).X;
            // 落とした所の部品を探す（フォルダの真ん中なら、その中へ。ほかは、その前か後ろへ）
            var index = _favorites.Count;
            FavoriteItem into = null;
            foreach (UIElement child in _favoriteStrip.Children)
            {
                var button = child as Button;
                if (button == null || button.Visibility != Visibility.Visible) continue;
                var item = (FavoriteItem)button.Tag;
                var width = button.ActualWidth;
                var at = button.TranslatePoint(new Point(0, 0), _favoriteStrip).X;
                if (x < at || x > at + width) continue;
                var part = (x - at) / Math.Max(1, width);
                if (item.Items != null && !ReferenceEquals(item, moved) && part > 0.25 && part < 0.75) into = item;
                else index = _favorites.IndexOf(item) + (part >= 0.5 ? 1 : 0);
                break;
            }
            if (into != null && Contains(moved, into)) return;   // フォルダを自分の中へは入れない
            // フォルダの中（メニュー）からつかんだものは、入っていたフォルダから抜いてバーへ（または落としたフォルダへ）
            var owner = OwnerOf(_favorites, moved);
            if (owner == null) return;   // 運んでいる間にほかで消えた
            if (into != null && ReferenceEquals(owner, into.Items)) return;   // もうそのフォルダの中
            var from = owner.IndexOf(moved);
            owner.RemoveAt(from);
            if (into == null && ReferenceEquals(owner, _favorites) && from < index) index--;
            if (into != null) into.Items.Add(moved);
            else _favorites.Insert(Math.Max(0, Math.Min(index, _favorites.Count)), moved);
            Commit();
        }

        /// <summary>その項目が入っている一覧（バーか、どこかのフォルダの中身）。無ければ null。</summary>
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
