using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Tsuzuri.Chat;

namespace Tsuzuri.Views
{
    /// <summary>
    /// つまみの「Mattermost」（2026-12-14。SPEC 24章。利用者の考え: 画面は Mattermost の Web 版をそのまま使い、Claude は裏で API を呼ぶ）。
    /// 設定（exe の隣の mattermost.json）の場所の Web 版を、WebView2 でそのまま出す。読む・書く・通知・未読は Mattermost の画面に任せる。
    /// ログインなどを覚える場所は、つまみのブラウザと分ける（ブラウザの「閲覧履歴・キャッシュを消す」でログアウトしないように）。
    /// Claude はこの画面を読まない・操作しない（Claude の道具は mattermost.ps1 → MainWindow.Mattermost.cs → Chat/MattermostClient.cs で、API を呼ぶ）。
    /// 場所が決まっていなければ、設定の欄を出す（場所・個人アクセストークン・Claude に渡すか）。
    /// </summary>
    public sealed class MattermostView : Grid
    {
        private readonly Grid _pages = new Grid();
        private readonly Border _setup;
        private readonly TextBox _url = new TextBox();
        private readonly PasswordBox _token = new PasswordBox();
        private readonly CheckBox _ai = new CheckBox { Content = "Claude に読ませる・下書きを置かせる" };
        private readonly CheckBox _openSaved = new CheckBox { Content = "画面を読み込むたびに、右の「保存済みのメッセージ」を開く" };
        private bool _openSavedNow;
        /// <summary>見えないまま（起動の下ごしらえ）読み込んだので、「保存済みのメッセージ」を開くのを、ウィンドウが出るまで待っている。</summary>
        private bool _savedPending;

        /// <summary>ウィンドウを利用者に出しているか（下ごしらえで見えないまま出している間は false。MainWindow.Mattermost.cs が入れる）。</summary>
        public Func<bool> IsShown;

        /// <summary>ウィンドウを出した（MainWindow.Mattermost.cs から）。待たせていた「保存済みのメッセージ」を開く。</summary>
        public void WindowShown()
        {
            if (!_savedPending) return;
            _savedPending = false;
            if (_openSavedNow) OpenSavedPanel();
        }
        private readonly TextBlock _tokenNote = new TextBlock();
        private readonly TextBlock _result = new TextBlock();
        private readonly Button _cancel;
        private WebView2 _web;
        private string _shownUrl;
        private bool _starting;
        private bool _started;
        private string _wanted;
        private TextBlock _failure;

        /// <summary>ほかのサイトへのリンク（新しい窓で開くもの）を開く先（つまみのブラウザ）。</summary>
        public Action<string> OpenLink;

        /// <summary>つながるかを試す（場所とトークンから、つながった相手の名前か、つながらないわけを返す。裏のスレッドで呼ぶ）。</summary>
        public Func<string, string, string> Test;

        /// <summary>下の行に出す知らせ。</summary>
        public event Action<string> Notice;

        /// <summary>つまみに出す字が変わった（自分宛ての数・未読だけなら点・無ければ null。MattermostText.BadgeLabel）。</summary>
        public event Action<string> UnreadChanged;

        private string _unreadLabel;

        /// <summary>画面から読んだ、つまみに出す字（数・点・null）。</summary>
        public string UnreadLabel { get { return _unreadLabel; } }

        /// <summary>
        /// その投稿を開く（通知を押したとき）。Mattermost の「/_redirect/pl/投稿の ID」（チームが分からなくても、その投稿のある所へ送ってくれる場所）へ行く。
        /// 設定の場所と同じサーバーを出しているときだけ（設定の欄を出している・まだ用意できていないなら、何もしない）。
        /// </summary>
        public void OpenPost(string url, string post)
        {
            if (_web == null || _web.CoreWebView2 == null || _shownUrl != url || _setup.Visibility == Visibility.Visible || !MattermostText.IsId(post)) return;
            try
            {
                _web.CoreWebView2.Navigate(url + "/_redirect/pl/" + post);
            }
            catch (Exception)
            {
            }
        }
        private bool _sidebarUnread;
        private System.Windows.Threading.DispatcherTimer _unreadTimer;

        public MattermostView()
        {
            Background = DarkUi.Res("PageBackground");
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var reload = new Button { Content = "読み込み直す", Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(0, 0, 6, 0), Focusable = false, ToolTip = "Mattermost の画面を読み込み直す" };
            reload.Click += delegate { if (_web != null && _web.CoreWebView2 != null) _web.CoreWebView2.Reload(); };
            var home = new Button { Content = "最初の画面", Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(0, 0, 6, 0), Focusable = false, ToolTip = "設定した場所（Mattermost の最初の画面）へ戻る" };
            home.Click += delegate { if (_web != null && _web.CoreWebView2 != null && _shownUrl != null) _web.CoreWebView2.Navigate(_shownUrl); };
            var settings = new Button { Content = "設定…", Padding = new Thickness(12, 2, 12, 2), Focusable = false, ToolTip = "Mattermost の場所・個人アクセストークン・Claude に渡すかを決める" };
            settings.Click += delegate { ShowSetup(true); };
            var bar = new DockPanel { Margin = new Thickness(8, 6, 10, 6), LastChildFill = false };
            DockPanel.SetDock(reload, Dock.Left);
            DockPanel.SetDock(home, Dock.Left);
            DockPanel.SetDock(settings, Dock.Right);
            bar.Children.Add(reload);
            bar.Children.Add(home);
            bar.Children.Add(settings);
            Children.Add(bar);

            SetRow(_pages, 1);
            Children.Add(_pages);

            // 設定の欄
            var form = new StackPanel { Width = 560, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            form.Children.Add(new TextBlock { Text = "Mattermost の設定", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("TextPrimary"), Margin = new Thickness(0, 0, 0, 14) });
            form.Children.Add(Label("サーバーの場所（例: https://chat.example.com）"));
            _url.Margin = new Thickness(0, 4, 0, 2);
            _url.Padding = new Thickness(6, 4, 6, 4);
            form.Children.Add(_url);
            form.Children.Add(new TextBlock
            {
                Text = "http:// の場所でも使えるが、トークンとやり取りが暗号にならずに流れる（社内の網の中だけで使う）。",
                FontSize = 12,
                Foreground = DarkUi.Res("TextMuted"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
            });
            form.Children.Add(Label("個人アクセストークン（新着の通知・つまみの未読の数と、Claude が API で読む・下書きを置くのに使う。画面を見るだけなら要らない）"));
            _token.Margin = new Thickness(0, 4, 0, 2);
            _token.Padding = new Thickness(6, 4, 6, 4);
            form.Children.Add(_token);
            _tokenNote.FontSize = 12;
            _tokenNote.Foreground = DarkUi.Res("TextMuted");
            _tokenNote.TextWrapping = TextWrapping.Wrap;
            _tokenNote.Margin = new Thickness(0, 0, 0, 12);
            form.Children.Add(_tokenNote);
            _ai.Foreground = DarkUi.Res("TextPrimary");
            form.Children.Add(_ai);
            form.Children.Add(new TextBlock
            {
                Text = "入れると、AI の会話（セッションの切り替え）の Claude が、自分の入っているチャンネルとダイレクトメッセージを読み、返信の下書きを置けるようになる（投稿はしない。送るのは自分）。" +
                       "読んだ中身は Claude（クラウド）に渡るので、会社の決まりは確かめる。",
                FontSize = 12,
                Foreground = DarkUi.Res("TextMuted"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 14),
            });
            _openSaved.Foreground = DarkUi.Res("TextPrimary");
            _openSaved.Margin = new Thickness(0, 0, 0, 14);
            _openSaved.ToolTip = "Mattermost は、右の欄を開いていたことを覚えない。入れると、画面を読み込むたびに Tsuzuri が「保存済みのメッセージ」のボタンを押して開く";
            form.Children.Add(_openSaved);
            var save = new Button { Content = "保存", Padding = new Thickness(18, 3, 18, 3), Margin = new Thickness(0, 0, 8, 0) };
            var test = new Button { Content = "つながるか試す", Padding = new Thickness(14, 3, 14, 3), Margin = new Thickness(0, 0, 8, 0), ToolTip = "入れた場所とトークンで、Mattermost の API につながるかを確かめる（保存はしない）" };
            _cancel = new Button { Content = "やめる", Padding = new Thickness(14, 3, 14, 3) };
            save.Click += delegate { SaveSetup(); };
            test.Click += delegate { RunTest(); };
            _cancel.Click += delegate { ShowSetup(false); };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(save);
            buttons.Children.Add(test);
            buttons.Children.Add(_cancel);
            form.Children.Add(buttons);
            _result.TextWrapping = TextWrapping.Wrap;
            _result.Foreground = DarkUi.Res("TextMuted");
            _result.Margin = new Thickness(0, 12, 0, 0);
            form.Children.Add(_result);
            _setup = new Border { Child = form, Background = DarkUi.Res("PageBackground"), Visibility = Visibility.Collapsed };
            _pages.Children.Add(_setup);

            // 初めて出たときだけ（つまみで別のウィンドウへ移すたびに Loaded が来る。書きかけの設定の欄を戻さない）
            Loaded += delegate
            {
                if (_started) return;
                _started = true;
                Start();
            };
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock { Text = text, Foreground = DarkUi.Res("TextPrimary"), TextWrapping = TextWrapping.Wrap };
        }

        /// <summary>設定を読み、場所が決まっていればその画面を出す。決まっていなければ設定の欄を出す。</summary>
        private void Start()
        {
            string problem;
            var account = MattermostSettings.Load(out problem);
            if (account == null)
            {
                ShowSetup(true);
                _result.Text = problem;
                return;
            }
            if (!MattermostSettings.IsUsableUrl(account.Url))
            {
                ShowSetup(true);
                return;
            }
            _openSavedNow = account.OpenSaved;
            Open(account.Url);
        }

        /// <summary>設定の欄を出す・しまう（出すときは、今の設定を入れる。トークンは入れない）。</summary>
        private void ShowSetup(bool show)
        {
            // WebView2 は WPF の部品の下に隠れない（別の窓として描かれる）ので、設定の欄を出す間は隠す
            if (_web != null) _web.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            if (!show)
            {
                _setup.Visibility = Visibility.Collapsed;
                return;
            }
            string problem;
            var account = MattermostSettings.Load(out problem) ?? new MattermostAccount();
            _url.Text = account.Url;
            _token.Password = string.Empty;
            _tokenNote.Text = account.Token.Length > 0
                ? "トークンは覚えている（空のままなら、今のトークンを使い続ける。替えるときだけ入れる）。Windows の仕組みで暗号にして、この PC のこの利用者だけが読める形で置く。"
                : "Mattermost の「プロフィール › セキュリティ › 個人アクセストークン」で作ったトークンを入れる。Windows の仕組みで暗号にして、この PC のこの利用者だけが読める形で置く。";
            _ai.IsChecked = account.Ai;
            _openSaved.IsChecked = account.OpenSaved;
            _result.Text = problem ?? string.Empty;
            _cancel.Visibility = _web != null || _starting ? Visibility.Visible : Visibility.Collapsed;   // 画面をまだ出していなければ、戻る先が無い
            _setup.Visibility = Visibility.Visible;
            _url.Focus();
        }

        private void SaveSetup()
        {
            var url = MattermostSettings.CleanUrl(_url.Text);
            if (!MattermostSettings.IsUsableUrl(url))
            {
                _result.Text = "サーバーの場所を、https://（か http://）から始まる形で入れてください（例: https://chat.example.com）";
                return;
            }
            var typed = _token.Password.Trim();
            var dropped = false;
            try
            {
                // 場所（ホスト）を替えたのにトークンを入れ直していなければ、覚えているトークンは消す（前のサーバーのトークンを、新しい場所へ送らない）
                string unused;
                var stored = MattermostSettings.Load(out unused);
                dropped = typed.Length == 0 && (stored == null || (stored.Token.Length > 0 && !SameHost(stored.Url, url)));   // 前の設定を読めないときも、消す側に倒す
                var account = new MattermostAccount { Url = url, Ai = _ai.IsChecked == true, OpenSaved = _openSaved.IsChecked == true };
                MattermostSettings.Save(account, typed.Length > 0 ? typed : dropped ? string.Empty : null);
            }
            catch (Exception ex)
            {
                _result.Text = "設定を保存できませんでした（" + ex.Message + "）";
                return;
            }
            _token.Password = string.Empty;
            var opened = _openSavedNow;
            _openSavedNow = _openSaved.IsChecked == true;
            ShowSetup(false);
            if (_openSavedNow && !opened) OpenSavedPanel();   // 今入れたなら、すぐ開く
            var notice = Notice;
            if (notice != null) notice(dropped ? "Mattermost の設定を保存しました。場所を替えた（か、前の設定を読めなかった）ので、覚えていたトークンは消しました（Claude に使わせるなら、「設定…」で入れ直す）" : "Mattermost の設定を保存しました");
            Open(url);
        }

        private void RunTest()
        {
            var test = Test;
            if (test == null) return;
            var url = MattermostSettings.CleanUrl(_url.Text);
            if (!MattermostSettings.IsUsableUrl(url))
            {
                _result.Text = "サーバーの場所を、https://（か http://）から始まる形で入れてください（例: https://chat.example.com）";
                return;
            }
            var token = _token.Password.Trim();
            if (token.Length == 0)
            {
                // 覚えているトークンは、覚えたときと同じ場所（ホスト）にだけ送る
                string problem;
                var stored = MattermostSettings.Load(out problem);
                if (stored != null && stored.Token.Length > 0 && !SameHost(stored.Url, url))
                {
                    _result.Text = "場所が、トークンを覚えたときと違います。この場所で試すには、個人アクセストークンを入れ直してください";
                    return;
                }
                token = stored != null ? stored.Token : string.Empty;
            }
            if (token.Length == 0)
            {
                _result.Text = "個人アクセストークンを入れてから試してください";
                return;
            }
            _result.Text = "試しています…";
            Task.Run(() => test(url, token)).ContinueWith(done =>
            {
                var text = done.Status == TaskStatus.RanToCompletion ? done.Result : "試せませんでした";
                Dispatcher.BeginInvoke(new Action(delegate { _result.Text = text; }));
            });
        }

        /// <summary>
        /// 右の「保存済みのメッセージ」を開く（2026-12-14。利用者の希望: Mattermost は開いていたことを覚えず、起動のたびに閉じている）。
        /// 画面が出そろうのを待って（ログインの画面をはさむこともあるので 5 分まで、1 秒おきに見る）、上の段の「保存済みのメッセージ」のボタンを 1 回押す。
        /// ボタンは、Mattermost の版で場所が変わるので、id と、説明の文（日本語・英語）の両方で探す。もう開いていれば押さない（押すと閉じる）。
        /// </summary>
        private void OpenSavedPanel()
        {
            if (_web == null || _web.CoreWebView2 == null) return;
            // 起動のときは、ボタンが出た直後に押すと、そのあとチームとチャンネルを読み込むときに Mattermost が右の欄を閉じ直す（2026-12-15。起動のときだけ開かなかった）。
            // チャンネルの画面が出る（か、ボタンが出てから 5 秒たつ）のを待ってから押し、押したあとも 20 秒は見ていて、開いたのを見たあとで閉じられたら押し直す（3 回まで）。
            // 押し直すのは、開いたのを一度は見たときだけ（開いているかを見分けられない版で、押し直して閉じてしまわないように）。
            // 押したあとで利用者がページを触ったら（マウスを押した・キーを打った。台本の click は数えない）、そこで見るのをやめる（利用者が自分で閉じた欄を、開き直さない。同じ日のレビュー）。
            const string script =
                "(function(){if(window.top!==window||window.__tsuzuriSaved)return;window.__tsuzuriSaved=true;var n=0,seen=0,clicks=0,after=0,opened=false,touched=false;" +
                "var touch=function(e){if(e.isTrusted)touched=true;};document.addEventListener('pointerdown',touch,true);document.addEventListener('keydown',touch,true);" +
                "var t=setInterval(function(){" +
                "if(++n>300){clearInterval(t);return;}" +
                "var b=document.getElementById('channelHeaderFlagButton');" +
                "if(!b){var all=document.querySelectorAll('button[aria-label],a[aria-label]');for(var i=0;i<all.length;i++){" +
                "if(/保存済み|Saved (messages|posts)/i.test(all[i].getAttribute('aria-label')||'')){b=all[i];break;}}}" +
                "if(!b)return;seen++;" +
                "var on=b.getAttribute('aria-expanded')==='true'||b.getAttribute('aria-pressed')==='true'||/(^|\\s)(active|channel-header__icon--active)(\\s|$)/.test(b.className||'');" +
                "if(clicks===0){if(on){clearInterval(t);return;}" +
                "if(!document.querySelector('#channel_view,#post_textbox,#channelHeaderTitle')&&seen<5)return;" +
                "b.click();clicks=1;return;}" +
                "if(touched||++after>20){clearInterval(t);return;}" +
                "if(on){opened=true;return;}" +
                "if(opened&&clicks<3){b.click();clicks++;opened=false;}},1000);})();";
            try
            {
                var unused = _web.CoreWebView2.ExecuteScriptAsync(script);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// つまみに出す未読（2026-12-14）。自分宛ての数は、Mattermost が題の頭に付ける「(3) 」から読む。
        /// 自分宛てでない未読は、今の Chrome 系では題に出ない（アイコンを替えるだけ）ので、左の列に未読のチャンネル（unread-title）・未読のチーム（team-container unread）があるかを 5 秒おきに見る。
        /// </summary>
        private void ReportUnread()
        {
            var title = _web != null && _web.CoreWebView2 != null ? _web.CoreWebView2.DocumentTitle : null;
            var label = MattermostText.BadgeLabel(MattermostText.TitleMentions(title), _sidebarUnread || MattermostText.TitleUnread(title));
            if (label == _unreadLabel) return;
            _unreadLabel = label;
            var changed = UnreadChanged;
            if (changed != null) changed(label);
        }

        private async void PollUnread()
        {
            if (_web == null || _web.CoreWebView2 == null) return;
            try
            {
                var answer = await _web.CoreWebView2.ExecuteScriptAsync("!!document.querySelector('#SidebarContainer .unread-title, .team-container.unread')");
                _sidebarUnread = answer == "true";
            }
            catch (Exception)
            {
                return;   // 読み込みの途中など。次の回に見る
            }
            ReportUnread();
        }

        /// <summary>2 つの場所が、同じつなぎ方・同じホスト・同じポートか。</summary>
        private static bool SameHost(string a, string b)
        {
            Uri first, second;
            return Uri.TryCreate(a, UriKind.Absolute, out first) && Uri.TryCreate(b, UriKind.Absolute, out second)
                   && first.Scheme == second.Scheme && string.Equals(first.Host, second.Host, StringComparison.OrdinalIgnoreCase) && first.Port == second.Port;
        }

        /// <summary>その場所の画面を出す（もう同じ場所を出していれば何もしない）。</summary>
        private async void Open(string url)
        {
            if (_web != null)
            {
                if (_shownUrl == url || _web.CoreWebView2 == null) return;
                _shownUrl = url;
                _web.CoreWebView2.Navigate(url);
                return;
            }
            if (_starting)
            {
                _wanted = url;   // 用意の間に場所を替えた。用意ができたら、そちらへ
                return;
            }
            _starting = true;
            _wanted = url;
            if (_failure != null)
            {
                _pages.Children.Remove(_failure);
                _failure = null;
            }
            var web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x1E, 0x1E, 0x1E) };
            try
            {
                _pages.Children.Insert(0, web);
                // ログインなどを覚える場所は、つまみのブラウザ（WebView2-browser）と分ける
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "WebView2-mattermost");
                var environment = await CoreWebView2Environment.CreateAsync(null, data, TerminalView.NoGpu ? new CoreWebView2EnvironmentOptions("--disable-gpu") : null);
                await web.EnsureCoreWebView2Async(environment);
                var core = web.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.IsPasswordAutosaveEnabled = true;
                core.Settings.IsGeneralAutofillEnabled = true;
                // リンクに乗せたときの左下の小窓は出さない（Coherence で画面がちらつく。つまみのブラウザと同じ。2026-12-14）。行き先は、ウィンドウの下の行に出す
                core.Settings.IsStatusBarEnabled = false;
                core.StatusBarTextChanged += delegate
                {
                    var notice = Notice;
                    if (notice != null) notice(core.StatusBarText ?? string.Empty);
                };
                core.NewWindowRequested += (sender, e) =>
                {
                    // 新しい窓で開くリンク（ほかのサイト・添付の表示など）は、つまみのブラウザで開く。http(s) でなければ開かない
                    e.Handled = true;
                    Uri parsed;
                    if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)) return;
                    var open = OpenLink;
                    if (open != null) open(e.Uri);
                };
                // 見えないまま読み込んだとき（起動の下ごしらえ）は、ここでは押さない。見えない間に開いても、ウィンドウを出すまでに Mattermost が閉じていて、
                // 押したあとの見張り（20 秒）はとうに終わっている（2026-12-17。利用者の指摘: 起動のときに開かない）。ウィンドウを出したときに押す（WindowShown）
                core.NavigationCompleted += delegate
                {
                    if (!_openSavedNow) return;
                    if (IsShown == null || IsShown()) OpenSavedPanel();
                    else _savedPending = true;
                };
                core.DocumentTitleChanged += delegate { ReportUnread(); };
                _web = web;
                _unreadTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(5) };
                _unreadTimer.Tick += delegate { PollUnread(); };
                _unreadTimer.Start();
                _shownUrl = _wanted ?? url;
                if (_setup.Visibility == Visibility.Visible) web.Visibility = Visibility.Collapsed;   // 用意の間に設定の欄を出していた
                core.Navigate(_shownUrl);
            }
            catch (Exception ex)
            {
                _pages.Children.Remove(web);
                _failure = new TextBlock { Text = "Mattermost の画面を出せませんでした（WebView2 を使えません）。" + Environment.NewLine + ex.Message, Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(16), TextWrapping = TextWrapping.Wrap };
                _pages.Children.Insert(0, _failure);
            }
            finally
            {
                _starting = false;
            }
        }
    }
}
