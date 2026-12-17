using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Tsuzuri.Views
{
    // BrowserView の一部: タブ（2026-12-09。利用者の指摘: 新しいタブで開くリンクを押すと、どうしようもなくなった）。
    // ・タブごとに WebView2 を 1 つ持つ（作業フォルダ・ログイン・パスワードは全部のタブで同じ）。前に出ているタブだけを見せる
    // ・新しい窓で開くリンク・window.open は、新しいタブにして前に出す（開いたページとのつながり window.opener は残る。ログインの小窓が閉じれば、そのタブも閉じる）
    // ・上の帯に Chrome の形のタブ（アイコン・題・×）と「+」。Ctrl+T で新しいタブ、Ctrl+W で閉じる、Ctrl+Tab・Ctrl+Shift+Tab で隣へ、Alt+Shift+Z で右側のタブをすべて閉じる（タブの右クリックにもある）。最後のタブを閉じると、空のタブが 1 つ残る
    // ・Claude が読む・押すのは前に出ているタブ（-Tabs で一覧、-Tab 番号で前に出す）。タブの番号は開いた順の通し番号で、閉じても詰めない
    public sealed partial class BrowserView
    {
        private sealed class Tab
        {
            public int Id;
            public WebView2 Web;
            public CoreWebView2 Core;
            /// <summary>ページを移り始めた回数と、読み込みが済んだ回数（Claude の操作のあと、移り終わるまで待つため）。</summary>
            public int Started;
            public int Completed;
            public bool Loading;
            public bool Closed;
            public byte[] Favicon;
            public string FaviconUrl;
            /// <summary>開発者ツールの記録を、このタブで有効にしてあるか（BrowserView.DevTools.cs）。</summary>
            public bool Recording;
            /// <summary>記録の間につないだ iframe・Worker の DevTools のセッション → その場所（BrowserView.DevTools.cs。2026-12-12）。</summary>
            public readonly Dictionary<string, string> Sessions = new Dictionary<string, string>(StringComparer.Ordinal);
            public Border Header;
            public Image Icon;
            public TextBlock Title;
            public Button Close;
        }

        private readonly List<Tab> _tabs = new List<Tab>();
        private Tab _tab;
        private int _tabNext = 1;
        private Grid _pages;
        private StackPanel _tabStrip;
        private Button _newTab;
        private Task<CoreWebView2Environment> _environment;

        /// <summary>タブを開いた回数（Claude の操作のあとに、新しいタブが開いたかを見る）。</summary>
        private int _tabsOpened;

        private WebView2 _web
        {
            get { return _tab != null ? _tab.Web : null; }
        }

        private CoreWebView2 _core
        {
            get { return _tab != null ? _tab.Core : null; }
        }

        private bool _loading
        {
            get { return _tab != null && _tab.Loading; }
        }

        private UIElement BuildTabStrip()
        {
            _tabStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
            _newTab = IconButton("", "新しいタブ（Ctrl+T）", 12);
            _newTab.Width = 28;
            _newTab.Height = 28;
            _newTab.Margin = new Thickness(4, 0, 0, 3);
            _newTab.VerticalAlignment = VerticalAlignment.Bottom;
            _newTab.Click += delegate { OpenTab(null); };
            var row = new DockPanel { LastChildFill = true, Margin = new Thickness(8, 6, 8, 0) };
            var holder = new StackPanel { Orientation = Orientation.Horizontal };
            // タブが一番狭くしても入りきらないときは、タブの並びだけを横に送る（ホイールで動かし、前に出たタブは見える所へ）。
            // 新しいタブのボタンは並びの外に置き、いつも見える（2026-12-12 の他スレッドのレビュー: 右端のタブと新しいタブのボタンが見切れて押せなかった）
            _tabScroll = new ScrollViewer { Content = _tabStrip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, VerticalAlignment = VerticalAlignment.Bottom };
            _tabScroll.PreviewMouseWheel += (sender, e) =>
            {
                if (_tabScroll.ScrollableWidth <= 0) return;
                _tabScroll.ScrollToHorizontalOffset(_tabScroll.HorizontalOffset - e.Delta);
                e.Handled = true;
            };
            holder.Children.Add(_tabScroll);
            holder.Children.Add(_newTab);
            row.Children.Add(holder);
            row.SizeChanged += delegate { FitTabs(); };
            var strip = new Border { Background = DarkUi.Res("SidebarBackground"), Child = row, ClipToBounds = true };
            _stripRow = row;
            return strip;
        }

        private DockPanel _stripRow;
        private ScrollViewer _tabScroll;

        /// <summary>タブの幅を、入りきるように縮める（Chrome と同じく、広いときは 240 まで、狭いときは 48 まで）。</summary>
        private void FitTabs()
        {
            if (_stripRow == null || _tabs.Count == 0) return;
            var room = Math.Max(0, _stripRow.ActualWidth - 40);
            var width = Math.Max(48, Math.Min(240, Math.Floor(room / _tabs.Count)));
            if (_tabScroll != null) _tabScroll.MaxWidth = room;   // これより多いタブは送って見る
            foreach (var tab in _tabs)
            {
                tab.Header.Width = width;
                // 狭いときは題を隠し、前に出ているタブだけ × を残す（Chrome と同じ）
                tab.Title.Visibility = width < 72 ? Visibility.Collapsed : Visibility.Visible;
                tab.Close.Visibility = width < 72 && tab != _tab ? Visibility.Collapsed : Visibility.Visible;
            }
            // 前に出ているタブを、見える所へ（並べ直したあとで）
            var shown = _tab;
            if (shown != null && _tabScroll != null)
                Dispatcher.BeginInvoke(new Action(delegate { if (shown.Header.IsLoaded) shown.Header.BringIntoView(); }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private Task<CoreWebView2Environment> Environment2()
        {
            if (_environment == null || _environment.IsFaulted)
            {
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "WebView2-browser");
                // 設定の softwareRendering なら GPU を使わない（2026-12-11）。覆われた窓でも描かせる（CalculateNativeWinOcclusion を切る）のは、
                // Coherence のちらつきを疑って 2026-12-14 に試したが効かず（原因は左下のリンクの小窓だった）、外した
                _environment = CoreWebView2Environment.CreateAsync(null, data, TerminalView.NoGpu ? new CoreWebView2EnvironmentOptions("--disable-gpu") : null);
            }
            return _environment;
        }

        /// <summary>新しいタブを開いて前に出す（url が null なら空のタブで、アドレスバーに字を打てるようにする）。</summary>
        private void OpenTab(string url)
        {
            var tab = AddTab();
            Activate(tab);
            var unused = StartTab(tab, url, null);
            if (url == null) Dispatcher.BeginInvoke(new Action(() => Keyboard.Focus(_address)));
        }

        /// <summary>その場所を新しいタブで開く（ほかの画面から。Mattermost のつまみの、新しい窓で開くリンクなど）。http(s) でなければ開かない。</summary>
        public void OpenInNewTab(string url)
        {
            Uri parsed;
            if (!Uri.TryCreate(url, UriKind.Absolute, out parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)) return;
            OpenTab(parsed.AbsoluteUri);
        }

        /// <summary>タブの見た目と WebView2 を作って並べる（中身を始めるのは StartTab）。</summary>
        private Tab AddTab()
        {
            var tab = new Tab { Id = _tabNext++, Web = new WebView2 { Visibility = Visibility.Collapsed } };
            _tabsOpened++;
            tab.Icon = new Image { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(tab.Icon, BitmapScalingMode.HighQuality);
            tab.Title = new TextBlock { Text = "新しいタブ", FontSize = 12, Foreground = DarkUi.Res("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            tab.Close = new Button
            {
                Style = RoundStyle,
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "タブを閉じる（Ctrl+W）",
                Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 8, Foreground = DarkUi.Res("TextPrimary"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            tab.Close.Click += delegate { CloseTab(tab); FocusPageLater(); };
            var inner = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(tab.Icon, Dock.Left);
            DockPanel.SetDock(tab.Close, Dock.Right);
            inner.Children.Add(tab.Icon);
            inner.Children.Add(tab.Close);
            inner.Children.Add(tab.Title);
            tab.Header = new Border
            {
                Child = inner,
                Height = 34,
                Width = 240,
                CornerRadius = new CornerRadius(8, 8, 0, 0),
                Padding = new Thickness(12, 0, 6, 0),
                Margin = new Thickness(0, 0, 1, 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Arrow,
            };
            tab.Header.MouseLeftButtonDown += (sender, e) =>
            {
                Activate(tab);
                FocusPageLater();
                e.Handled = true;
            };
            // 真ん中のボタンで閉じる（Chrome と同じ）
            tab.Header.MouseDown += (sender, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                CloseTab(tab);
                FocusPageLater();
                e.Handled = true;
            };
            // 右クリック: このタブ・右側のタブを閉じる（2026-12-14。利用者が Chrome で使っていた拡張 CloseRightTabs と同じことを、ここでもできるように）
            var tabMenu = ChromeMenu();
            var closeThis = new MenuItem { Header = "タブを閉じる（Ctrl+W）" };
            closeThis.Click += delegate { CloseTab(tab); FocusPageLater(); };
            var closeRight = new MenuItem { Header = "右側のタブを閉じる（Alt+Shift+Z）" };
            closeRight.Click += delegate { CloseTabsRightOf(tab); FocusPageLater(); };
            tabMenu.Items.Add(closeThis);
            tabMenu.Items.Add(closeRight);
            tabMenu.Opened += delegate { closeRight.IsEnabled = !tab.Closed && _tabs.IndexOf(tab) < _tabs.Count - 1; };
            tab.Header.ContextMenu = tabMenu;
            tab.Header.MouseEnter += delegate { if (tab != _tab) tab.Header.Background = DarkUi.Res("HoverFill"); };
            tab.Header.MouseLeave += delegate { if (tab != _tab) tab.Header.Background = Brushes.Transparent; };
            var index = _tab != null ? _tabs.IndexOf(_tab) + 1 : _tabs.Count;
            _tabs.Insert(index, tab);
            _tabStrip.Children.Insert(index, tab.Header);
            _pages.Children.Add(tab.Web);
            FitTabs();
            UpdateTabIcon(tab);
            return tab;
        }

        /// <summary>タブの WebView2 を始める（request があれば、そのページが開こうとした新しい窓として。url があればそこへ移る）。始められたら true。</summary>
        private async Task<bool> StartTab(Tab tab, string url, CoreWebView2NewWindowRequestedEventArgs request)
        {
            try
            {
                var environment = await Environment2();
                await tab.Web.EnsureCoreWebView2Async(environment);
                if (tab.Closed) return false;
                var core = tab.Web.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                // パスワードと入力の候補を覚える（2026-12-09。利用者の判断: WebView2 にもともとある機能で。保存先はこのブラウザの作業フォルダで、Windows の仕組みで暗号にして置く。
                // Edge・Chrome のパスワードとは別。Claude には渡らない（パスワードの欄の値は -Read でも出さない））
                core.Settings.IsPasswordAutosaveEnabled = true;
                core.Settings.IsGeneralAutofillEnabled = true;
                // リンクの行き先は左下の小窓でなく、下の行に出す（2026-12-14。BrowserView の _linkText）
                core.Settings.IsStatusBarEnabled = false;
                core.StatusBarTextChanged += delegate { if (tab == _tab) ShowLink(core.StatusBarText); };
                core.NewWindowRequested += (sender, e) => OnNewWindow(e);
                core.WindowCloseRequested += delegate { CloseTab(tab); };   // ページが window.close() を呼んだ（ログインの小窓など）
                core.NavigationStarting += delegate
                {
                    tab.Started++;
                    tab.Loading = true;
                    if (tab == _tab) UpdateNavigation();
                };
                core.NavigationCompleted += delegate
                {
                    tab.Completed = tab.Started;
                    tab.Loading = false;
                    TabChanged(tab);
                };
                core.HistoryChanged += delegate { if (tab == _tab) UpdateNavigation(); };
                core.SourceChanged += delegate { TabChanged(tab); };
                core.DocumentTitleChanged += delegate { TabChanged(tab); };
                core.FaviconChanged += delegate { OnFaviconChanged(tab); };
                core.DownloadStarting += (sender, e) => OnDownloadStarting(e);   // BrowserView.Downloads.cs
                tab.Core = core;
                HookDevTools(tab);   // BrowserView.DevTools.cs
                if (request != null) request.NewWindow = core;
                else
                {
                    // 用意の途中に Go で頼まれた場所があれば、そちらへ
                    if (tab == _tab && _pending != null)
                    {
                        url = _pending;
                        _pending = null;
                    }
                    if (url != null) core.Navigate(url);
                }
                TabChanged(tab);
                return true;
            }
            catch (Exception ex)
            {
                if (tab.Closed) return false;
                if (request != null) return false;
                var message = new TextBlock { Text = "ブラウザを出せませんでした（WebView2 を使えません）。" + System.Environment.NewLine + ex.Message, Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(16), TextWrapping = TextWrapping.Wrap };
                _pages.Children.Add(message);
                return false;
            }
        }

        /// <summary>ページが新しい窓を開こうとした（リンクの target=_blank・window.open）。新しいタブにして前に出す。</summary>
        private async void OnNewWindow(CoreWebView2NewWindowRequestedEventArgs e)
        {
            Uri parsed;
            var allowed = e.Uri == "about:blank" || (Uri.TryCreate(e.Uri, UriKind.Absolute, out parsed) && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps));
            if (!allowed)
            {
                e.Handled = true;   // ほかのアプリを呼ぶ場所（mailto: など）は開かない
                return;
            }
            var deferral = e.GetDeferral();
            try
            {
                var tab = AddTab();
                Activate(tab);
                if (!await StartTab(tab, null, e))
                {
                    e.Handled = true;
                    CloseTab(tab);
                }
            }
            catch (Exception)
            {
                e.Handled = true;
            }
            finally
            {
                deferral.Complete();
            }
        }

        /// <summary>下の行にリンクの行き先を出す（空なら消す）。</summary>
        private void ShowLink(string text)
        {
            if (_linkText != null) _linkText.Text = text ?? string.Empty;
        }

        /// <summary>タブを前に出す（ほかのタブは隠す。Claude が読んだ部品の番号は使えなくなる）。</summary>
        private void Activate(Tab tab)
        {
            if (tab == null || tab.Closed || tab == _tab) return;
            _tab = tab;
            Activations++;
            ShowLink(tab.Web.CoreWebView2 != null ? tab.Web.CoreWebView2.StatusBarText : null);
            foreach (var each in _tabs)
            {
                var active = each == tab;
                each.Web.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                each.Header.Background = active ? DarkUi.Res("PageBackground") : Brushes.Transparent;
                each.Title.Foreground = active ? DarkUi.Res("TextPrimary") : DarkUi.Res("TextMuted");
            }
            ReadSerial = 0;   // 前のタブで読んだ番号では押させない
            FitTabs();
            Changed();
        }

        /// <summary>タブを閉じる（最後の 1 つなら、空のタブを開く）。</summary>
        private void CloseTab(Tab tab)
        {
            if (tab == null || tab.Closed) return;
            var index = _tabs.IndexOf(tab);
            tab.Closed = true;
            _tabs.Remove(tab);
            _tabStrip.Children.Remove(tab.Header);
            _pages.Children.Remove(tab.Web);
            try
            {
                tab.Web.Dispose();
            }
            catch (Exception)
            {
            }
            if (_tabs.Count == 0)
            {
                _tab = null;
                OpenTab(null);
                return;
            }
            if (tab == _tab)
            {
                _tab = null;
                Activate(_tabs[Math.Min(index, _tabs.Count - 1)]);
            }
            FitTabs();
        }

        /// <summary>
        /// 利用者がタブを閉じた・タブを押したあとに、前に出ているページへキーを移す（2026-12-17。Ctrl+W でキーを受けていたページを閉じると、
        /// キーの行き先が無くなり、次の Ctrl+PageUp・Ctrl+PageDown がブラウザに届かなかった。閉じたページの片付けが済んでから移す）。
        /// </summary>
        private void FocusPageLater()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_web != null && IsVisible) _web.Focus();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>そのタブより右のタブをすべて閉じる（そのタブと左は残す。前に出ているタブが右にあれば、そのタブが前に出る）。</summary>
        private void CloseTabsRightOf(Tab tab)
        {
            if (tab == null || tab.Closed) return;
            var index = _tabs.IndexOf(tab);
            if (index < 0) return;
            var right = _tabs.Skip(index + 1).ToList();
            if (right.Count == 0) return;
            if (right.Contains(_tab)) Activate(tab);   // 先に移しておく（閉じるたびに隣が前に出て、消すページを見せないように）
            foreach (var each in right) CloseTab(each);
        }

        private void TabChanged(Tab tab)
        {
            if (tab.Closed) return;
            var title = tab.Core != null ? tab.Core.DocumentTitle : null;
            var url = tab.Core != null ? tab.Core.Source : null;
            tab.Title.Text = !string.IsNullOrEmpty(title) ? title : !string.IsNullOrEmpty(url) && url != "about:blank" ? url : "新しいタブ";
            tab.Header.ToolTip = tab.Title.Text;
            UpdateTabIcon(tab);
            if (tab == _tab) Changed();
        }

        private void UpdateTabIcon(Tab tab)
        {
            var url = tab.Core != null ? tab.Core.Source : null;
            tab.Icon.Source = tab.Favicon != null && tab.FaviconUrl == url ? DecodeIcon("data:image/png;base64," + Convert.ToBase64String(tab.Favicon)) : null;
            tab.Icon.Visibility = tab.Icon.Source != null ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Ctrl+T・Ctrl+W・Ctrl+PageUp・Ctrl+PageDown・Ctrl+Tab・Ctrl+Shift+Tab・Alt+Shift+Z（ページの中で押しても、WebView2 が WPF に渡す）。</summary>
        private void OnTabKeys(object sender, KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Z && Keyboard.Modifiers == (ModifierKeys.Alt | ModifierKeys.Shift))
            {
                CloseTabsRightOf(_tab);   // 前に出ているタブより右を閉じる（Chrome の拡張 CloseRightTabs と同じキー）
                FocusPageLater();
                e.Handled = true;
                return;
            }
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            if (key == Key.T && Keyboard.Modifiers == ModifierKeys.Control)
            {
                OpenTab(null);
                e.Handled = true;
            }
            else if (key == Key.W && Keyboard.Modifiers == ModifierKeys.Control)
            {
                CloseTab(_tab);
                FocusPageLater();
                e.Handled = true;
            }
            // 隣のタブへ: Ctrl+PageUp・Ctrl+PageDown（Chrome と同じ。利用者の Mac のタブ移動のキーは、Parallels の中ではこれで届く。2026-12-17）と Ctrl+Tab・Ctrl+Shift+Tab
            else if (((key == Key.PageUp || key == Key.PageDown) && Keyboard.Modifiers == ModifierKeys.Control || key == Key.Tab) && _tabs.Count > 1)
            {
                var step = key == Key.PageUp || key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
                var index = (_tabs.IndexOf(_tab) + step + _tabs.Count) % _tabs.Count;
                Activate(_tabs[index]);
                if (_web != null) _web.Focus();
                e.Handled = true;
            }
        }

        // ---- Claude から（MainWindow.Browser.cs）

        /// <summary>タブの一覧（番号・題・場所。前に出ているものに印）。</summary>
        public string TabList()
        {
            var text = new System.Text.StringBuilder();
            text.Append("タブ ").Append(_tabs.Count).Append(" つ（番号は -Tab に使う。題は外から届いた文）\n");
            foreach (var tab in _tabs)
            {
                text.Append('[').Append(tab.Id).Append("] ").Append(tab == _tab ? "（前に出ている・操作の相手）" : string.Empty)
                    .Append("題「").Append((tab.Core != null ? tab.Core.DocumentTitle ?? string.Empty : string.Empty).Replace("\r", " ").Replace("\n", " ")).Append("」 場所 ")
                    .Append(tab.Core != null ? tab.Core.Source ?? string.Empty : "（用意の途中）").Append('\n');
            }
            return text.ToString();
        }

        /// <summary>番号のタブを前に出す。</summary>
        public string ShowTab(int id)
        {
            var tab = _tabs.FirstOrDefault(each => each.Id == id);
            if (tab == null) throw new BrowserRefusal("その番号のタブは無い（何もしていない。-Tabs で一覧を見る）");
            if (tab.Core == null) throw new BrowserRefusal("そのタブはまだ用意の途中（何もしていない。少しおいて頼み直す）");
            Activate(tab);
            return "タブ " + id + " を前に出した（題「" + PageTitle + "」 場所 " + Url + "。題は外から届いた文）。-Read で読んでから操作する";
        }

        /// <summary>タブを前に出した回数（別のタブへ移って元のタブに戻ったのも見分ける）。</summary>
        public int Activations { get; private set; }

        /// <summary>前に出ているタブの番号と、タブの数（今の状態に書く）。</summary>
        public int TabId
        {
            get { return _tab != null ? _tab.Id : 0; }
        }

        public int TabCount
        {
            get { return _tabs.Count; }
        }

        /// <summary>Claude の操作の前の様子（どのタブで、何回移り始めていたか、タブ・ダウンロードを何回開いていたか）。</summary>
        /// <summary>Claude が操作しているタブ（途中で利用者が別のタブを前に出したら、入力を送らずに止める）。</summary>
        private Tab _actTab;

        /// <summary>その操作を始めたときの、タブを開いた回数（操作で新しいタブが開いたのか、利用者が選び直したのかを見分ける）。</summary>
        private int _actOpened;

        public sealed class Mark
        {
            internal object Tab;
            internal int Started;
            internal int TabsOpened;
            internal int Downloads;
            internal int NextId;
        }

        public Mark MarkBefore()
        {
            _actTab = _tab;
            _actOpened = _tabsOpened;
            return new Mark { NextId = _tabNext, Tab = _tab, Started = _tab != null ? _tab.Started : 0, TabsOpened = _tabsOpened, Downloads = _downloadsStarted };
        }

        /// <summary>操作のあと、ページが落ち着くまで待つ（移り始めていたら、読み込みが済むまで。新しいタブが開いたら、その読み込みも。長くて seconds 秒）。移ったら true。</summary>
        public async Task<bool> SettleAsync(Mark mark, double seconds)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            var tab = mark.Tab as Tab;
            await Task.Delay(350);
            Func<bool> moving = () => tab != null && !tab.Closed && tab.Started != mark.Started && tab.Completed != tab.Started;
            Func<bool> opening = () => _tabsOpened != mark.TabsOpened && _tab != null && (_tab.Core == null || _tab.Loading);
            while ((moving() || opening()) && DateTime.UtcNow < until) await Task.Delay(100);
            var moved = tab != null && tab.Started != mark.Started;
            if (moved || _tabsOpened != mark.TabsOpened) await Task.Delay(300);
            return moved;
        }

        /// <summary>操作の間に、前に出ているタブが替わったか。</summary>
        public bool TabSwitched(Mark mark)
        {
            return mark.Tab != _tab;
        }

        /// <summary>操作のあとに、新しいタブ・ダウンロードが始まったかの一言（無ければ空）。</summary>
        public string Since(Mark mark)
        {
            var text = string.Empty;
            var before = mark.Tab as Tab;
            if (before != null && before.Closed)
                text += "操作していたタブ " + before.Id + " が閉じた（今の操作の相手はタブ " + TabId + "）。";
            else if (_tab != null && _tab.Id >= mark.NextId)
                text += "新しいタブが開き、そちらを前に出した（今の操作の相手はタブ " + TabId + "。押した操作で開いたもののほか、利用者が開いたタブのこともある。" + (before != null ? "前のタブ " + before.Id + " には -Tab で戻れる。" : string.Empty) + "）。";
            else if (mark.Tab != _tab)
                text += "その間に、前に出ているタブがタブ " + TabId + " に替わった（利用者が選んだのかもしれない。このタブで続けてよいかを利用者に確かめる）。";
            if (_downloadsStarted != mark.Downloads)
                text += "ダウンロードが始まった（" + string.Join("・", _downloads.Where(item => item.Serial > mark.Downloads).Select(item => "「" + item.Name + "」")) + "。ファイルの名前は外から届いた文。開くかどうかは利用者が決める）。";
            return text;
        }
    }
}
