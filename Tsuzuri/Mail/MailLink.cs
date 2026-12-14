using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MailKit;
using MimeKit;
using Tsuzuri.Views;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// 自前のメーラーの画面とサーバーの間を取り持つ（2026-11-28。利用者の判断。SPEC 23章）。画面のスレッドで使い、サーバーとのやり取りは裏で（MailClient）。
    /// 受け取る（5 分ごとにも）・読む・既読と未読・旗・移す・消す・探す・添付・書く（新規・返信・全員に返信・転送・下書き）。AI に渡すのは、設定で「AI に渡す」にしたアカウントだけ（選んだものは Chosen、AI の頼みは MailAi）。
    /// </summary>
    public sealed class MailLink
    {
        public readonly MailListView View = new MailListView();

        private readonly Func<Window> _owner;

        /// <summary>このメーラーを入れているウィンドウ（閉じたら、見回りとつなぎを止める）。</summary>
        public Window Host;
        private List<MailAccount> _accounts;
        private string _store;
        private List<MailAccountState> _states = new List<MailAccountState>();
        /// <summary>開いているフォルダ（アカウントの名前 \u0001 フォルダ）。</summary>
        private readonly HashSet<string> _open = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, MailFolderPage> _pages = new Dictionary<string, MailFolderPage>(StringComparer.Ordinal);
        private readonly HashSet<string> _marking = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>選んでいるメール（キー）。</summary>
        /// <summary>選んでいるメール（キー → 選んだときの UIDVALIDITY。読み直して番号が変わったものは外す）。</summary>
        private readonly Dictionary<string, uint> _selected = new Dictionary<string, uint>(StringComparer.Ordinal);
        private MailBodyView _body;
        private MimeMessage _bodyMessage;
        private int _bodyRequest;
        private MailSearchView _search;
        private volatile int _searchRequest;   // 裏の検索が「探し直したか」を見る（MailLink.Search）
        private bool _busy;
        /// <summary>読んでいる途中に操作したので、終わったらもう一度読み直す。</summary>
        private bool _again;
        /// <summary>読んでいる途中に設定を保存したので、終わったら設定から読み直す。</summary>
        private bool _reloadSettings;
        private bool _loaded;
        private DispatcherTimer _timer;

        /// <summary>裏で新しいメールを見に行く間（分）。</summary>
        private const int CheckMinutes = 5;

        /// <summary>
        /// 書く画面を出す（2026-11-29。MainWindow が本文の場所を覆って出す（2026-12-03 からアウトラインは覆わない）。MainWindow.MailCompose.cs）。出せなければ null（MainWindow が知らせる）。
        /// </summary>
        public Func<List<MailAccount>, MailDraft, MailComposeView> ComposeHost;

        /// <summary>今は書く画面を出せない（もう書いている・図エディタで図を開いている）か。返信・転送の元のメールを先に出すかを決める（2026-12-07）。</summary>
        public Func<bool> ComposeBusy;

        /// <summary>読む欄の「カレンダーに登録」で日を選んだ（2026-11-29。アカウントの名前・メール・日。MainWindow が写しを保存して予定に入れる）。</summary>
        public event Action<string, MimeMessage, DateTime> CalendarRequested;

        /// <summary>一覧のメールをダブルクリックした: 大きく見る画面を出す（2026-12-03。メール・題。MainWindow.ScheduleMail.cs が本文の場所に出す）。</summary>
        public event Action<MailRequest, MimeMessage, string> LargeRequested;

        public MailLink(Func<Window> owner)
        {
            _owner = owner;
            View.RefreshRequested += () => Refresh(true);
            View.ComposeRequested += () => Compose(new MailDraft { Account = CurrentAccount() });
            View.SetupRequested += Setup;
            View.AddressBookRequested += AddressBook;
            View.PasswordRequested += name =>
            {
                var account = Account(name);
                if (account != null && AskPassword(account)) Refresh(true);
            };
            View.FolderToggled += SelectFolder;
            View.MailClicked += ClickMail;
            View.MailOpened += OpenLarge;
            View.MailCommand += Command;
            View.AttachmentRequested += Attachment;
            View.MoreRequested += (account, folder) =>
            {
                MailFolderPage page;
                if (!_pages.TryGetValue(Key(account, folder), out page)) return;
                page.Shown += MailListView.PageSize;
                Render();
            };
            View.MarkAllRequested += MarkAll;
            View.CreateFolderRequested += CreateFolder;
            View.RenameFolderRequested += RenameFolder;
            View.MoveFolderRequested += (account, folder, parent) => MoveFolder(account, folder, parent, null);
            View.DeleteFolderRequested += DeleteFolder;
            View.SearchRequested += Search;
            View.EmptyRequested += EmptyFolder;
        }

        private static string Key(string account, string folder)
        {
            return account + "\u0001" + folder;
        }

        private MailAccount Account(string name)
        {
            return _accounts != null ? _accounts.FirstOrDefault(item => item.Name == name) : null;
        }

        /// <summary>PST を見るだけのアカウントなら、そう知らせて true（変える操作の入口で。2026-12-10）。</summary>
        private bool ReadOnlyAccount(MailAccount account)
        {
            if (account == null || !account.IsPst) return false;
            View.Notice(PstMail.ReadOnly);
            return true;
        }

        /// <summary>送れるアカウント（PST は除く）。</summary>
        private List<MailAccount> Sendable()
        {
            return _accounts != null ? _accounts.Where(account => !account.IsPst).ToList() : new List<MailAccount>();
        }

        private MailAccountState State(string name)
        {
            return _states.FirstOrDefault(item => item.Account.Name == name);
        }

        private MailFolderInfo FolderInfo(string account, string folder)
        {
            var state = State(account);
            return state != null ? state.Folders.FirstOrDefault(item => item.FullName == folder) : null;
        }

        /// <summary>新規作成の差出人（開いている本文か、開いているフォルダのアカウント。無ければ初めのアカウント）。</summary>
        private string CurrentAccount()
        {
            if (_body != null) return _body.Key.Substring(0, _body.Key.IndexOf('\u0001'));
            var open = _open.FirstOrDefault();
            if (open != null) return open.Substring(0, open.IndexOf('\u0001'));
            return _accounts != null && _accounts.Count > 0 ? _accounts[0].Name : null;
        }

        /// <summary>覚えているパスワード。無ければ ask のときだけ尋ねる。</summary>
        private string Password(MailAccount account, bool ask)
        {
            var password = MailSettings.Password(account);
            if (password == null && ask && AskPassword(account)) password = MailSettings.Password(account);
            return password;
        }

        // ---------------------------------------------------------------
        // 読み直す
        // ---------------------------------------------------------------

        /// <summary>
        /// 起動のあとの下ごしらえ（2026-12-08。メーラーを出す前に、初めの読み込みを済ませておく。初めて出すときの 1 秒ほどの待ちを無くす）。
        /// 尋ねることがあるとき（設定が無い・読めない、パスワードを覚えていないアカウントがある）は何もせず false（隠れたウィンドウから問いを出さない。出したときに読む）。
        /// </summary>
        public bool RefreshQuietly()
        {
            if (_busy || _loaded) return _loaded;
            try
            {
                string store;
                bool missing;
                string problem;
                var accounts = MailSettings.Load(out store, out missing, out problem);
                if (accounts == null || accounts.Count == 0 || accounts.Any(account => MailSettings.Password(account) == null)) return false;
            }
            catch (Exception)
            {
                return false;
            }
            Refresh(false);
            return _loaded;
        }

        /// <summary>
        /// 設定を読み、フォルダの一覧と未読の数をサーバーから読み直し、開いているフォルダの手元の一覧をサーバーに合わせる。
        /// force でなければ、まだ一度も読んでいないときだけ（タブを出したとき）。パスワードの無いアカウントは、ここで尋ねる。
        /// </summary>
        public void Refresh(bool force)
        {
            if (_busy || (!force && _loaded)) return;
            string store;
            bool missing;
            string problem;
            var accounts = MailSettings.Load(out store, out missing, out problem);
            if (accounts == null)
            {
                _accounts = null;
                MailBadge.Shared.Retain(null);   // アカウントが無ければ、つまみのバッジも出さない
                View.ShowSetup(problem);
                return;
            }
            // アカウントが変わった（mail.json を直した）なら、開いていたフォルダと本文を閉じ、覚えている開いたフォルダを読み直す
            if (_accounts == null || _store != store || !accounts.Select(Identity).SequenceEqual(_accounts.Select(Identity)))
            {
                _open.Clear();
                _pages.Clear();
                _selected.Clear();
                _body = null;
                _search = null;
                ++_searchRequest;   // 裏で探している途中なら止める（アカウントが変わったので、結果はもう出さない。2026-12-10 のレビュー）
                if (_accounts != null && _accounts.Any(item => item.IsPst)) Task.Run(() => PstMail.CloseAll());   // 外した PST ファイルを握ったままにしない（使う PST は次に読むときに開き直す）
                _states = accounts.Select(item => new MailAccountState { Account = item }).ToList();
                _accounts = accounts;
                _store = store;
                LoadOpenFolders();
            }
            _accounts = accounts;
            _store = store;
            MailBadge.Shared.RetainAccounts(accounts);   // mail.json から外したアカウントの数を、つまみのバッジから外す
            MailLog.File = Path.Combine(store, "imap-log.txt");   // サーバーとのやり取りの記録（パスワードは書かない）
            _loaded = true;
            foreach (var account in accounts) Password(account, true);
            Run(accounts, OpenFolders(null), false);
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background, View.Dispatcher) { Interval = TimeSpan.FromMinutes(CheckMinutes) };
                _timer.Tick += delegate
                {
                    // 裏で見に行く（パスワードは尋ねない。読んでいる途中・設定が無いなら次の回）
                    if (_busy || _accounts == null) return;
                    // ログインではねられたアカウントは、パスワードを入れ直すまで見に行かない（何度も失敗して締め出されないように）
                    var reachable = _accounts.Where(account => { var state = State(account.Name); return state == null || !state.AuthFailed; }).ToList();
                    if (reachable.Count > 0) Run(reachable, OpenFolders(null), true);
                };
                _timer.Start();
                // 本体の画面を閉じたら止める（止めないと、タイマーがこの画面を持ち続け、閉じた画面のメーラーが受け取りを続けた。2026-11-28 のレビュー）
                // メーラーのウィンドウ（Host）が閉じたら止める。Host が無いときだけ、ダイアログの持ち主で代える
                // （2026-12-08 のレビュー: 起動のあとの下ごしらえで読むと、メーラーはまだ出ていないので持ち主はエディタの画面になり、その画面を閉じると見回りが止まった）
                var owner = Host ?? _owner();
                PstMail.Reading += ShowReading;
                if (owner != null)
                    owner.Closed += delegate
                    {
                        PstMail.Reading -= ShowReading;
                        if (_timer != null) _timer.Stop();
                        _timer = null;
                        MailBadge.Shared.Forget(this);   // つまみのバッジの数は、ほかの画面のメーラーか裏の見回りが持ってくる
                        ++_searchRequest;   // 裏で探している途中なら止める
                        // 使い回しているつなぎを切り、開いている PST ファイルを手放す（画面を止めないように裏で。PST は前は手放さず、Tsuzuri を閉じるまで握っていた。2026-12-10 のレビュー）
                        Task.Run(() =>
                        {
                            MailClient.CloseAll();
                            PstMail.CloseAll();
                        });
                    };
            }
        }

        private static string Identity(MailAccount account)
        {
            return account.Name + "\u0001" + account.Host + "\u0001" + account.User + "\u0001" + account.Root + "\u0001" + account.Pst;
        }

        /// <summary>開いているフォルダ（account を指せば、そのアカウントの分だけ）。</summary>
        private Dictionary<string, HashSet<string>> OpenFolders(string account)
        {
            var sync = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var key in _open)
            {
                var cut = key.IndexOf('\u0001');
                var name = key.Substring(0, cut);
                if (account != null && name != account) continue;
                HashSet<string> set;
                if (!sync.TryGetValue(name, out set)) sync[name] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(key.Substring(cut + 1));
            }
            return sync;
        }

        /// <summary>
        /// 裏でサーバーを読み、終わったら結果を入れ替えて出し直す（読んだアカウントの分だけ入れ替える）。
        /// quiet（5 分ごと）なら知らせを消さず、受信トレイの未読が増えたときだけ知らせる。
        /// </summary>
        private void Run(List<MailAccount> accounts, Dictionary<string, HashSet<string>> sync, bool quiet)
        {
            _busy = true;
            View.SetBusy(true);
            if (!quiet) View.Notice(null);
            Render();
            var store = _store;
            var dispatcher = View.Dispatcher;
            var before = accounts.ToDictionary(account => account.Name, account => InboxUnread(account.Name));
            Task.Run(() =>
            {
                List<MailAccountState> states = null;
                string failure = null;
                try
                {
                    states = MailClient.Refresh(accounts, store, MailSettings.Password, sync);
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    _busy = false;
                    View.SetBusy(false);
                    if (_reloadSettings)
                    {
                        // 読んでいる途中に設定を保存した: この結果は捨てて、新しい設定で読み直す
                        _reloadSettings = false;
                        _again = false;
                        Refresh(true);
                        return;
                    }
                    if (states == null)
                    {
                        if (!quiet) View.Notice("メールを読めませんでした: " + failure);
                        Render();
                        return;
                    }
                    if (store != _store) return;   // その間に設定が変わった
                    var arrived = 0;
                    foreach (var state in states)
                    {
                        var at = _states.FindIndex(item => item.Account.Name == state.Account.Name);
                        // 読み直すより後に数えた数（メールを開いて既読にした直後の数）は引き継ぐ
                        if (at >= 0) MailCounts.Merge(_states[at].Folders, state.Folders);
                        // 読めなかったアカウントは、前に読めたフォルダを残す（つながらないだけで一覧が消えないように）
                        if (state.Problem != null && at >= 0 && state.Folders.Count == 0) state.Folders = _states[at].Folders;
                        // 星と下書きの段も、読めなかったときは前の分を残す（つながらないだけで段が空にならないように。2026-11-30）
                        if (state.Problem != null && at >= 0 && state.Starred.Count == 0) state.Starred = _states[at].Starred;
                        if (state.Problem != null && at >= 0 && state.Drafts.Count == 0)
                        {
                            state.Drafts = _states[at].Drafts;
                            state.DraftsProblem = _states[at].DraftsProblem;
                        }
                        if (at >= 0) _states[at] = state;
                        int old;
                        if (state.Problem == null && before.TryGetValue(state.Account.Name, out old) && old >= 0) arrived += Math.Max(0, InboxUnread(state.Account.Name) - old);
                    }
                    if (quiet && arrived > 0) View.Notice("新しいメールが " + arrived + " 通あります（" + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture) + "）");
                    // 読めたアカウントのサーバーに無くなったフォルダ（ほかで名前を変えた・消した。こちらの操作が済んだのに応答の前に切れた）は、開いている覚えから外す（2026-11-30 のレビュー）
                    foreach (var key in _open.ToList())
                    {
                        var cut = key.IndexOf('\u0001');
                        var state = states.FirstOrDefault(item => item.Account.Name == key.Substring(0, cut));
                        if (state == null || state.Problem != null || state.Folders.Count == 0) continue;
                        if (state.Folders.Any(folder => folder.FullName == key.Substring(cut + 1))) continue;
                        _open.Remove(key);
                        _pages.Remove(key);
                        SaveOpenFolders();
                    }
                    // 開いているフォルダは全部、手元の一覧から出し直す（読んでいる途中に開いたフォルダの「読んでいます」も、ここで外れる）
                    foreach (var key in _open.ToList())
                    {
                        var cut = key.IndexOf('\u0001');
                        LoadLocal(key.Substring(0, cut), key.Substring(cut + 1));
                    }
                    Prune();
                    Render();
                    if (_again && _accounts != null)
                    {
                        _again = false;
                        Run(_accounts, OpenFolders(null), true);
                        return;
                    }
                    if (!_busy) ChooseDefaultFolder();
                }));
            });
        }

        /// <summary>選んでいるメールと開いている本文のうち、今の一覧に無いもの（消えた・番号が振り直された）を外す（古い番号のまま操作しないように）。</summary>
        private void Prune()
        {
            // キーと UIDVALIDITY の両方が今の一覧と合うものだけを残す（星付き・探した結果も、番号が振り直されたら同じ UID でも別のメール。2026-11-28 の見直し）
            var live = new Dictionary<string, HashSet<uint>>(StringComparer.Ordinal);
            Action<string, uint> add = (key, validity) =>
            {
                HashSet<uint> set;
                if (!live.TryGetValue(key, out set)) live[key] = set = new HashSet<uint>();
                set.Add(validity);
            };
            foreach (var pair in _pages)
            {
                var cut = pair.Key.IndexOf('\u0001');
                foreach (var item in pair.Value.Items) add(MailListView.Key(pair.Key.Substring(0, cut), pair.Key.Substring(cut + 1), item.Uid), item.UidValidity);
            }
            if (_search != null) foreach (var hit in _search.Hits) add(MailListView.Key(hit.Account, hit.Folder, hit.Item.Uid), hit.Item.UidValidity);
            foreach (var hit in Starred) add(MailListView.Key(hit.Account, hit.Folder, hit.Item.Uid), hit.Item.UidValidity);
            foreach (var hit in Drafts) add(MailListView.Key(hit.Account, hit.Folder, hit.Item.Uid), hit.Item.UidValidity);
            Func<string, uint, bool> alive = (key, validity) => { HashSet<uint> set; return live.TryGetValue(key, out set) && set.Contains(validity); };
            foreach (var gone in _selected.Where(pair => !alive(pair.Key, pair.Value)).Select(pair => pair.Key).ToList()) _selected.Remove(gone);
            if (_body != null && !alive(_body.Key, _body.Validity))
            {
                _body = null;
                _bodyMessage = null;
            }
        }


        /// <summary>受信トレイの未読の数（まだ読んでいなければ -1）。</summary>
        private int InboxUnread(string account)
        {
            var state = State(account);
            var inbox = state != null ? state.Folders.FirstOrDefault(item => item.Role == "inbox") : null;
            return inbox != null ? inbox.Unread : -1;
        }

        /// <summary>開いたフォルダのメールを、手元の一覧から読む（出している数はそのまま）。</summary>
        private void LoadLocal(string account, string folder)
        {
            var item = Account(account);
            if (item == null) return;
            MailFolderPage page;
            if (!_pages.TryGetValue(Key(account, folder), out page)) _pages[Key(account, folder)] = page = new MailFolderPage();
            MailFolderIndex index;
            try
            {
                index = MailStore.Load(MailStore.FolderPath(_store, item, folder));
            }
            catch (Exception ex)
            {
                page.Problem = "手元の一覧を読めませんでした（" + ex.Message + "）";
                page.Loading = false;
                return;
            }
            // 番号が振り直されていたら、そのフォルダで選んでいたメールと開いていた本文を外す（古い番号のまま操作しないように）
            if (page.UidValidity != 0 && page.UidValidity != index.UidValidity)
            {
                var prefix = Key(account, folder) + "\u0001";
                foreach (var gone in _selected.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList()) _selected.Remove(gone);
                if (_body != null && _body.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    _body = null;
                    _bodyMessage = null;
                }
            }
            page.Items = index.Messages;
            page.UidValidity = index.UidValidity;
            page.Problem = null;
            page.Loading = false;
        }

        /// <summary>「★ 星付き」を選んでいる（_open は空）。</summary>
        private bool _starredView;

        private void Render()
        {
            var folderKey = _starredView ? MailListView.StarredKey : _open.FirstOrDefault();
            MailFolderPage page = null;
            if (folderKey != null && !_starredView) _pages.TryGetValue(folderKey, out page);
            View.Show(_states, folderKey, page,
                      (account, folder) => _marking.Contains(Key(account, folder)),
                      key => _selected.ContainsKey(key),
                      _body, _search);
            ReportBadge();
            if (page != null && folderKey != null && !_starredView)
            {
                RequestSenders(folderKey, page);
                RequestPreviews(folderKey, page);
            }
        }

        /// <summary>PST の大きなフォルダを区切って読んでいる途中（裏のスレッドから）: 上の「読んでいます…」に読んだ通数を出す。</summary>
        private void ShowReading(string folder, int count)
        {
            View.Dispatcher.BeginInvoke(new Action(() => View.ShowReading(count)));
        }

        /// <summary>差出人を頼んだメール（キー。読めなかったものはこの起動の中では頼み直さない）。</summary>
        private readonly HashSet<string> _senderAsked = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// 一覧に出しているメールのうち、差出人がまだ無いもの（PST の写しが無いうちの手元の一覧。<see cref="MailFolderIndex.Light"/>）を裏で読み、読めたら行に入れる。
        /// 差出人は PST の一覧の表に無く、1 通ずつ読み直すので、出している分（「さらに出す」の前）だけ読む（2026-12-14）。
        /// </summary>
        private void RequestSenders(string folderKey, MailFolderPage page)
        {
            var cut = folderKey.IndexOf('\u0001');
            if (cut < 0 || page.Loading || page.UidValidity == 0) return;
            var account = folderKey.Substring(0, cut);
            var folder = folderKey.Substring(cut + 1);
            var target = Account(account);
            if (target == null || !target.IsPst) return;
            var wanted = page.Items.Take(page.Shown).Where(item => item.From == null && item.UidValidity == page.UidValidity
                                                                  && !_senderAsked.Contains(MailListView.Key(account, folder, item.Uid))).ToList();
            if (wanted.Count == 0) return;
            foreach (var item in wanted) _senderAsked.Add(MailListView.Key(account, folder, item.Uid));
            var store = _store;
            var validity = page.UidValidity;
            var uids = wanted.Select(item => item.Uid).ToList();
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                Dictionary<uint, string> got;
                try
                {
                    string problem;
                    got = MailClient.Senders(target, store, folder, validity, uids, out problem);
                }
                catch (Exception)
                {
                    got = new Dictionary<uint, string>();
                }
                if (got.Count == 0) return;
                dispatcher.BeginInvoke(new Action(() =>
                {
                    MailFolderPage now;
                    if (!_pages.TryGetValue(folderKey, out now) || now.UidValidity != validity) return;
                    foreach (var item in now.Items)
                    {
                        string name;
                        if (item.From == null && got.TryGetValue(item.Uid, out name)) item.From = name;
                    }
                    View.ShowSenders(account, folder, got);
                }));
            });
        }

        /// <summary>選んでいるメールが変わっただけのとき: 一覧を作り直さず、色だけを塗り替える（2026-12-05。利用者の指摘: 押してから色が移るのが遅い）。</summary>
        private void RenderSelection()
        {
            View.ShowSelection(key => _selected.ContainsKey(key));
        }

        /// <summary>本文の頭を頼んだ・頼んで読めなかったメール（キー。読めなかったものはこの起動の中では頼み直さない）。</summary>
        private readonly HashSet<string> _previewAsked = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// 一覧に出しているメールのうち、本文の頭をまだ読んでいないもの（Preview が null）を裏で読み、読めたら出し直す（2026-12-04。利用者の希望: Gmail のように件名の後ろに本文の頭も出す）。
        /// 一覧は見出しだけですぐ出し、本文の頭は後から埋める。読むのは出している分（「さらに出す」の前）だけ。読んだものは手元の一覧に書くので、次からはサーバーに聞かない（MailClient.Previews）。
        /// </summary>
        private void RequestPreviews(string folderKey, MailFolderPage page)
        {
            var cut = folderKey.IndexOf('\u0001');
            if (cut < 0 || page.Loading || page.UidValidity == 0) return;
            var account = folderKey.Substring(0, cut);
            var folder = folderKey.Substring(cut + 1);
            var wanted = page.Items.Take(page.Shown).Where(item => item.Preview == null && item.UidValidity == page.UidValidity
                                                                  && !_previewAsked.Contains(MailListView.Key(account, folder, item.Uid))).ToList();
            if (wanted.Count == 0) return;
            var target = Account(account);
            var password = target != null ? Password(target, false) : null;   // パスワードを尋ねてまでは読まない
            if (password == null) return;
            foreach (var item in wanted) _previewAsked.Add(MailListView.Key(account, folder, item.Uid));
            var store = _store;
            var validity = page.UidValidity;
            var uids = wanted.Select(item => item.Uid).ToList();
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                Dictionary<uint, string> got;
                try
                {
                    bool authFailed;
                    string problem;
                    got = MailClient.Previews(target, password, store, folder, validity, uids, out authFailed, out problem);
                }
                catch (Exception)
                {
                    got = new Dictionary<uint, string>();
                }
                if (got.Count == 0) return;   // 読めなかった（頼み直さない）
                dispatcher.BeginInvoke(new Action(() =>
                {
                    MailFolderPage now;
                    if (!_pages.TryGetValue(folderKey, out now) || now.UidValidity != validity) return;
                    foreach (var item in now.Items)
                    {
                        string text;
                        if (item.Preview == null && got.TryGetValue(item.Uid, out text)) item.Preview = text;
                    }
                    // 一覧を作り直さず、出している行に足すだけ（2026-12-05。作り直すと、押した・選んだ所が一瞬止まった）
                    View.ShowPreviews(account, folder, got);
                }));
            });
        }

        /// <summary>
        /// つまみ「メール」のバッジへ、アカウントごとの受信トレイの未読の数を知らせる（2026-12-01）。出し直すたびに呼ぶ（読み直した・既読にした・移した・消した）。
        /// 数えられていない受信トレイ（読めなかった）は知らせない（前の数を残す）。
        /// </summary>
        private void ReportBadge()
        {
            MailBadge.Shared.ReportStates(this, _states, MailClient.Observe);
        }

        /// <summary>フォルダをまだ選んでいなければ、初めのアカウントの受信トレイを選ぶ（読み直したあと）。</summary>
        private void ChooseDefaultFolder()
        {
            if (_starredView || _open.Count > 0) return;
            foreach (var state in _states)
            {
                var inbox = state.Folders.FirstOrDefault(item => item.Role == "inbox" && item.Selectable);
                if (inbox == null) continue;
                SelectFolder(state.Account.Name, inbox.FullName);
                return;
            }
        }

        /// <summary>操作のあと、そのアカウントのフォルダの数と開いているフォルダを読み直す（読んでいる途中なら、手元の分だけ出し直す）。</summary>
        private void AfterChange(string account)
        {
            var target = Account(account);
            if (target == null) return;
            if (_busy)
            {
                // 読んでいる途中なら、終わってからもう一度合わせる（途中の結果で、移した・消したメールが一覧に戻って見えないように。2026-11-28 のレビュー）
                _again = true;
                Render();
                return;
            }
            Run(new List<MailAccount> { target }, OpenFolders(account), true);
        }

        // ---------------------------------------------------------------
        // 開いたフォルダを覚える
        // ---------------------------------------------------------------

        private string OpenFoldersFile
        {
            get { return Path.Combine(_store, "open-folders.txt"); }
        }

        private void LoadOpenFolders()
        {
            try
            {
                if (!File.Exists(OpenFoldersFile)) return;
                foreach (var line in File.ReadAllLines(OpenFoldersFile, Encoding.UTF8))
                {
                    var cut = line.IndexOf('\t');
                    if (cut <= 0 || Account(line.Substring(0, cut)) == null) continue;
                    _open.Add(Key(line.Substring(0, cut), line.Substring(cut + 1)));
                    LoadLocal(line.Substring(0, cut), line.Substring(cut + 1));
                    break;   // 選ぶフォルダは1つ（3列の並び）
                }
            }
            catch (Exception)
            {
                // 読めなければ全部閉じた形で始める
            }
        }

        private void SaveOpenFolders()
        {
            try
            {
                Directory.CreateDirectory(_store);
                SafeFile.WriteAllLines(OpenFoldersFile, _open.Select(key => key.Replace('\u0001', '\t')), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// フォルダを選んだ（3列の並びになって、開くフォルダは1つ。2026-11-28）: 中の一覧をそのフォルダにし、まず手元の一覧を出してから、サーバーに合わせる。
        /// account が null なら「★ 星付き」。同じフォルダをもう一度押したら、サーバーに合わせ直すだけ。
        /// </summary>
        private void SelectFolder(string account, string folder)
        {
            if (_search != null)
            {
                _search = null;   // 探した結果を出していたら、フォルダの一覧に戻る
                ++_searchRequest;
            }
            if (account == null)
            {
                _starredView = true;
                _open.Clear();
                _pages.Clear();
                _selected.Clear();
                Render();
                return;
            }
            var key = Key(account, folder);
            var same = !_starredView && _open.Contains(key);
            _starredView = false;
            if (!same)
            {
                _open.Clear();
                _pages.Clear();
                _selected.Clear();
                _open.Add(key);
                SaveOpenFolders();
                LoadLocal(account, folder);
                MailFolderPage page;
                if (_pages.TryGetValue(key, out page)) page.Loading = true;
            }
            if (_busy)
            {
                _again = true;   // 読んでいる途中なら、手元の分だけ出し、読み終えてから選んだフォルダも合わせる（2026-11-28 のレビュー）
                Render();
                return;
            }
            var target = Account(account);
            if (target == null) return;
            Run(new List<MailAccount> { target }, new Dictionary<string, HashSet<string>> { { account, new HashSet<string> { folder } } }, true);
        }

        // ---------------------------------------------------------------
        // 読む・選ぶ
        // ---------------------------------------------------------------

        /// <summary>メールを押した: Ctrl なら選びに足す・外す。そうでなければそれだけを選び、大きく見る画面で出す（2026-12-14 から。12-04 から 12-14 までは選ぶだけで、読むのはダブルクリックだけだった）。</summary>
        private void ClickMail(MailRequest request)
        {
            var account = request.Account;
            var folder = request.Folder;
            var uid = request.Uid;
            var key = MailListView.Key(account, folder, uid);
            StopPreview();
            if (request.Range != null)
            {
                // Shift: 範囲を選ぶ（2026-11-30）。まとめて効くのは1つのフォルダの中だけなので、押した行と同じフォルダのメールだけにする（探した結果・星付きで混ざっていても）
                _selected.Clear();
                foreach (var entry in request.Range.Where(entry => SameFolder(entry.Item1, account, folder))) _selected[entry.Item1] = entry.Item2;
                RenderSelection();
                return;
            }
            if (request.UseSelection)
            {
                // Ctrl: 選べるのは1つのフォルダの中だけ（別のフォルダのメールを足したら、そちらだけにする）
                if (_selected.Keys.Any(item => !SameFolder(item, account, folder))) _selected.Clear();
                if (!_selected.Remove(key)) _selected[key] = request.Validity;
                RenderSelection();
                return;
            }
            _selected.Clear();
            _selected[key] = request.Validity;
            RenderSelection();
            Preview(request);
        }

        private DispatcherTimer _previewTimer;
        private MailRequest _previewWaiting;

        /// <summary>
        /// 1回押した・↑↓で動いたメールを、大きく見る画面で出す（2026-12-14。利用者の希望。出すかは MailPreview.Should）。
        /// 本文は OpenMail で読み、未読ならサーバーでも既読にする（ダブルクリックと同じ）。↑↓は MailPreview.KeyDelay だけ止まってから出す。
        /// </summary>
        private void Preview(MailRequest request)
        {
            var account = Account(request.Account);
            if (account == null) return;
            var info = FolderInfo(request.Account, request.Folder);
            var serverDraft = info != null && info.Role == "drafts" && !account.IsPst;
            var composing = ComposeBusy != null && ComposeBusy();
            if (!MailPreview.Should(request.UseSelection || request.Range != null, serverDraft, composing, request.Validity)) return;
            if (!request.FromKeys)
            {
                ShowPreview(request);
                return;
            }
            _previewWaiting = request;
            if (_previewTimer == null)
            {
                _previewTimer = new DispatcherTimer(DispatcherPriority.Input, View.Dispatcher) { Interval = TimeSpan.FromMilliseconds(MailPreview.KeyDelay) };
                _previewTimer.Tick += delegate
                {
                    _previewTimer.Stop();
                    var waiting = _previewWaiting;
                    _previewWaiting = null;
                    if (waiting != null) ShowPreview(waiting);
                };
            }
            _previewTimer.Start();
        }

        /// <summary>↑↓で待っている出しをやめる（押し直した・ダブルクリック・Enter。読んでいる途中のダブルクリックの本文を、あとから出す方が取り消さないように）。</summary>
        private void StopPreview()
        {
            if (_previewTimer != null) _previewTimer.Stop();
            _previewWaiting = null;
        }

        private void ShowPreview(MailRequest request)
        {
            // 待つ間に選び直した・ほかのメールを選んだ・メールを書き始めたら出さない
            var key = MailListView.Key(request.Account, request.Folder, request.Uid);
            if (!MailPreview.StillShown(_selected.Keys, key, ComposeBusy != null && ComposeBusy())) return;
            var info = FolderInfo(request.Account, request.Folder);
            var heading = "メール（" + request.Account + " · " + (info != null ? info.Name : request.Folder) + "）";
            var shown = new MailRequest { Account = request.Account, Folder = request.Folder, Uid = request.Uid, Validity = request.Validity, Preview = true };
            OpenMail(request.Account, request.Folder, request.Uid, request.Validity, message =>
            {
                // 読んでいる間に選び直した（Ctrl・Shift・ほかのメール）・メールを書き始めたら出さない（一覧の選びと出しているメールを食い違わせない）
                if (!MailPreview.StillShown(_selected.Keys, key, ComposeBusy != null && ComposeBusy())) return;
                var handler = LargeRequested;
                if (handler != null) handler(shown, message, heading);
            });
        }

        /// <summary>
        /// 一覧のメールをダブルクリックした・Enter（2026-12-03。利用者の希望）: 大きく見る画面を出す。下書きなら、書く画面で開く（右クリックの「編集する」と同じ）。
        /// 本文は OpenMail で読み、未読ならサーバーでも既読にする（2026-12-04 から。前は1回の押しで読む欄に出したときに既読にしていた）。
        /// </summary>
        private void OpenLarge(MailRequest request)
        {
            StopPreview();
            var account = Account(request.Account);
            if (account == null) return;
            if (request.Validity == 0)
            {
                View.Notice("このメールの番号が分かりません。フォルダを押して読み直してから、もう一度してください");
                return;
            }
            var info = FolderInfo(request.Account, request.Folder);
            if (info != null && info.Role == "drafts" && !account.IsPst)   // PST の下書きは直せないので、ほかのメールと同じく大きく見る
            {
                Command(new MailRequest { Command = "edit", Account = request.Account, Folder = request.Folder, Uid = request.Uid, Validity = request.Validity });
                return;
            }
            // 選んでいるのは、大きく見るメールだけにする（1回目の押しで Ctrl・Shift を押していても。AI に渡す「選んだメール」と食い違わないように。2026-12-03 のレビュー）
            var key = MailListView.Key(request.Account, request.Folder, request.Uid);
            if (_selected.Count != 1 || !_selected.ContainsKey(key))
            {
                _selected.Clear();
                _selected[key] = request.Validity;
                RenderSelection();
            }
            var heading = "メール（" + request.Account + " · " + (info != null ? info.Name : request.Folder) + "）";
            OpenMail(request.Account, request.Folder, request.Uid, request.Validity, message =>
            {
                var handler = LargeRequested;
                if (handler != null) handler(request, message, heading);
            });
        }

        /// <summary>返信・転送の元のメールを、大きく見る画面で出す（既読にはしない。ダブルクリックと同じ題）。</summary>
        private void ShowSource(string account, string folder, uint uid, uint validity, MimeMessage message)
        {
            var handler = LargeRequested;
            if (handler == null) return;
            // 選んでいるのは元のメールだけにする（ダブルクリックと同じ。AI に渡す「選んだメール」と、大きく見ているメールを食い違わせない。2026-12-07 のレビュー）
            var key = MailListView.Key(account, folder, uid);
            if (_selected.Count != 1 || !_selected.ContainsKey(key))
            {
                _selected.Clear();
                _selected[key] = validity;
                RenderSelection();
            }
            var info = FolderInfo(account, folder);
            handler(new MailRequest { Account = account, Folder = folder, Uid = uid, Validity = validity }, message, "メール（" + account + " · " + (info != null ? info.Name : folder) + "）");
        }

        /// <summary>大きく見る画面の「返信」などを、一覧の右クリックと同じく行う（"reply"・"replyAll"・"forward"）。</summary>
        public void Act(MailRequest request, string command)
        {
            Command(new MailRequest { Command = command, Account = request.Account, Folder = request.Folder, Uid = request.Uid, Validity = request.Validity });
        }

        /// <summary>本文を読む（未読ならサーバーでも既読にする）。読めたら then に渡す（大きく見る画面。2026-12-04）。</summary>
        private void OpenMail(string account, string folder, uint uid, uint validity, Action<MimeMessage> then)
        {
            var key = MailListView.Key(account, folder, uid);
            var request = ++_bodyRequest;
            if (_body != null && _body.Key == key && _body.Validity == validity && _body.Loaded && _bodyMessage != null)
            {
                Render();   // 同じメールをもう一度開いても、読み直さない
                if (then != null) then(_bodyMessage);
                return;
            }
            var target = Account(account);
            if (target == null) return;
            var password = Password(target, true);
            if (password == null) return;
            var info = FolderInfo(account, folder);
            var known = Item(account, folder, uid);
            var unread = known != null && known.UidValidity == validity && !known.Seen;
            // UIDVALIDITY は押した行のもの（探し直さない）
            _body = new MailBodyView { Key = key, Text = "本文を読んでいます…", Draft = info != null && info.Role == "drafts", Validity = validity };
            _bodyMessage = null;
            Render();
            var store = _store;
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                var marked = false;
                var authFailed = false;
                var unreadNow = -1;
                long observed = 0;
                string problem = null;
                MimeMessage message = null;
                string text = null;
                string html = null;
                Dictionary<string, MimePart> inline = null;
                var names = new List<string>();
                try
                {
                    message = MailClient.Read(target, password, store, folder, uid, validity, unread, out marked, out unreadNow, out observed, out authFailed, out problem);
                    if (message != null)
                    {
                        text = MailClient.BodyText(message);
                        names = MailClient.AttachmentNames(message);
                        html = MailHtml.Html(message);   // HTML のメールは読む欄で HTML のまま見せる（2026-11-29。Views/MailHtmlView.cs）
                        if (html != null) inline = MailHtml.Inline(message);
                    }
                }
                catch (Exception ex)
                {
                    message = null;
                    problem = ex.Message;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (marked)
                    {
                        // 未読の数を減らすのは、まだ未読として出していたときだけ（同じメールを読み込み中に開き直すと、二重に減った。2026-11-28 のレビュー）
                        // 未読の数は、既読にした直後にサーバーで数えた数を、今の数より新しければ使う（足し引きはしない。読み直しと前後しても合う。2026-11-29）
                        SetLocal(account, folder, new List<uint> { uid }, validity, item => item.Seen = true, 0);
                        MailCounts.Apply(FolderInfo(account, folder), unreadNow, observed);
                    }
                    if (request != _bodyRequest || _body == null || _body.Key != key)
                    {
                        Render();
                        return;   // その間に閉じた・別のメールを押した
                    }
                    if (message == null)
                    {
                        _body.Text = "本文を読めませんでした（" + Problem(target, authFailed, problem) + "）。もう一度開くと読み直します";
                        if (then != null) View.Notice("メールを読めませんでした: " + Problem(target, authFailed, problem));
                    }
                    else
                    {
                        _body.Subject = MailClient.Line(message.Subject ?? string.Empty);
                        _body.From = MailClient.AddressText(message.From);
                        _body.To = MailClient.AddressText(message.To);
                        _body.Cc = MailClient.AddressText(message.Cc);
                        _body.Date = message.Date == DateTimeOffset.MinValue ? string.Empty : message.Date.ToLocalTime().ToString("yyyy/M/d (ddd) HH:mm", CultureInfo.GetCultureInfo("ja-JP"));
                        _body.Text = text;
                        if (problem != null && target.IsPst) View.Notice(problem);   // 読めたが、PST から読めなかった添付がある（2026-12-10 のレビュー。IMAP の既読にできなかったわけなどは出さない）
                        _body.Html = html;
                        _body.Inline = inline;
                        _body.Attachments = names;
                        _body.Loaded = true;
                        _bodyMessage = message;
                    }
                    Render();
                    if (message != null && then != null) then(message);
                }));
            });
        }

        /// <summary>星の段のメール（全部のアカウント）。</summary>
        private IEnumerable<MailHit> Starred
        {
            get { return _states.SelectMany(state => state.Starred); }
        }

        /// <summary>下書きの段のメール（全部のアカウントの下書きのフォルダ。2026-11-30）。</summary>
        private IEnumerable<MailHit> Drafts
        {
            get { return _states.SelectMany(state => state.Drafts); }
        }

        /// <summary>出している一覧（開いたフォルダと探した結果）のメールを直し、フォルダの未読の数を unreadChange だけ動かす。</summary>
        /// <remarks>
        /// 直すのは UIDVALIDITY が validity と同じメールだけ（番号が振り直されたあとに古い頼みが終わって、同じ UID の別のメールの表示を変えないように。2026-11-28 の5回目のレビュー）。
        /// </remarks>
        private void SetLocal(string account, string folder, List<uint> uids, uint validity, Action<MailItem> change, int unreadChange)
        {
            Func<MailItem, bool> match = item => item.UidValidity == validity && uids.Contains(item.Uid);
            MailFolderPage page;
            if (_pages.TryGetValue(Key(account, folder), out page))
                foreach (var item in page.Items.Where(match)) change(item);
            if (_search != null)
                foreach (var hit in _search.Hits.Where(entry => entry.Account == account && entry.Folder == folder && match(entry.Item))) change(hit.Item);
            foreach (var hit in Starred.Where(entry => entry.Account == account && entry.Folder == folder && match(entry.Item)).ToList()) change(hit.Item);
            foreach (var hit in Drafts.Where(entry => entry.Account == account && entry.Folder == folder && match(entry.Item)).ToList()) change(hit.Item);
            var info = FolderInfo(account, folder);
            if (info != null && unreadChange != 0) info.Unread = Math.Max(0, info.Unread + unreadChange);
        }

        /// <summary>出している一覧から消す（移した・消した）。</summary>
        /// <remarks>消すのは UIDVALIDITY が validity と同じメールだけ（SetLocal と同じわけ）。</remarks>
        private int RemoveLocal(string account, string folder, List<uint> uids, uint validity)
        {
            Func<MailItem, bool> match = item => item.UidValidity == validity && uids.Contains(item.Uid);
            // 一覧の上の「全 N 通」も、消えたのが分かっているメールの分だけその場で減らす（前は読み直すまで減らなかった。2026-11-30 の利用者の指摘）。
            // 知らないメールは数えない（減らしすぎない）。読み直せば、サーバーで数えた数に戻る
            var removed = uids.Distinct().Count(uid => Item(account, folder, uid, validity) != null);
            var counted = FolderInfo(account, folder);
            if (counted != null) counted.Count = Math.Max(0, counted.Count - removed);
            MailFolderPage page;
            if (_pages.TryGetValue(Key(account, folder), out page)) page.Items = page.Items.Where(item => !match(item)).ToList();
            if (_search != null) _search.Hits.RemoveAll(hit => hit.Account == account && hit.Folder == folder && match(hit.Item));
            foreach (var state in _states) state.Starred.RemoveAll(hit => hit.Account == account && hit.Folder == folder && match(hit.Item));
            foreach (var state in _states) state.Drafts.RemoveAll(hit => hit.Account == account && hit.Folder == folder && match(hit.Item));
            foreach (var uid in uids)
            {
                var key = MailListView.Key(account, folder, uid);
                uint chosen;
                if (_selected.TryGetValue(key, out chosen) && chosen == validity) _selected.Remove(key);
                if (_body != null && _body.Key == key && _body.Validity == validity)
                {
                    _body = null;
                    _bodyMessage = null;
                }
            }
            return removed;
        }

        /// <summary>選んでいるメール1通（AI に渡す今の状態のため）。</summary>
        public sealed class ChosenMail
        {
            public string Account;
            public string Folder;
            public uint Validity;
            public uint Uid;
            /// <summary>一覧に出ている見出し（出していなければ null）。</summary>
            public MailItem Item;
        }

        /// <summary>
        /// AI に渡す今の状態のための、画面で開いているものと選んでいるもの（画面のスレッドで呼ぶ）。
        /// view は「フォルダ」「星付き」「探した結果」「無し」のどれか。フォルダなら openAccount・openFolder。
        /// </summary>
        public void Chosen(out string view, out string openAccount, out string openFolder, out List<ChosenMail> mails)
        {
            openAccount = openFolder = null;
            if (_search != null) view = "探した結果";
            else if (_starredView) view = "スター付き";
            else
            {
                var open = _open.FirstOrDefault();
                view = open != null ? "フォルダ" : "無し";
                if (open != null)
                {
                    openAccount = open.Substring(0, open.IndexOf('\u0001'));
                    openFolder = open.Substring(open.IndexOf('\u0001') + 1);
                }
            }
            mails = new List<ChosenMail>();
            foreach (var pair in _selected)
            {
                var first = pair.Key.IndexOf('\u0001');
                var last = pair.Key.LastIndexOf('\u0001');
                if (first <= 0 || last <= first) continue;
                var account = pair.Key.Substring(0, first);
                var folder = pair.Key.Substring(first + 1, last - first - 1);
                var uid = UidOf(pair.Key);
                mails.Add(new ChosenMail { Account = account, Folder = folder, Validity = pair.Value, Uid = uid, Item = Item(account, folder, uid, pair.Value) });
            }
        }

        /// <summary>設定の「AI に渡す」を入れているアカウントの名前（まだ設定を読んでいなければ空）。</summary>
        public List<string> AiAccounts()
        {
            return _accounts != null ? _accounts.Where(account => account.Ai).Select(account => account.Name).ToList() : new List<string>();
        }

        /// <summary>メールの状態（出している一覧から。無ければ null）。</summary>
        /// <param name="validity">0 でなければ、その UIDVALIDITY のメールだけ（選んだメールの ID と件名が、番号の振り直しの前後で別のメールにならないように。2026-11-29 の別のスレッドのレビュー）。</param>
        private MailItem Item(string account, string folder, uint uid, uint validity = 0)
        {
            Func<MailItem, bool> same = entry => entry.Uid == uid && (validity == 0 || entry.UidValidity == validity);
            MailFolderPage page;
            if (_pages.TryGetValue(Key(account, folder), out page))
            {
                var item = page.Items.FirstOrDefault(same);
                if (item != null) return item;
            }
            if (_search != null)
            {
                var hit = _search.Hits.FirstOrDefault(entry => entry.Account == account && entry.Folder == folder && same(entry.Item));
                if (hit != null) return hit.Item;
            }
            var starred = Starred.FirstOrDefault(entry => entry.Account == account && entry.Folder == folder && same(entry.Item));
            if (starred != null) return starred.Item;
            var draft = Drafts.FirstOrDefault(entry => entry.Account == account && entry.Folder == folder && same(entry.Item));
            return draft != null ? draft.Item : null;
        }

        // ---------------------------------------------------------------
        // メールへの頼み（右クリック・本文の上のボタン・ドラッグ）
        // ---------------------------------------------------------------

        private void Command(MailRequest request)
        {
            var command = request.Command;
            var account = request.Account;
            var folder = request.Folder;
            var uid = request.Uid;
            var target = request.Target;
            var key = MailListView.Key(account, folder, uid);
            // UIDVALIDITY は、行・読む欄を出したときの値を使う（探し直さない。出したあとに番号が振り直されていたら、サーバーで止まる。2026-11-28 のレビュー）
            var validity = request.Validity;
            var mailAccount = Account(account);
            if (mailAccount == null) return;
            // PST は見るだけ: 返信・転送（送れるアカウントで書く）とカレンダーに入れる・スター（PST には書かず手元に覚える。2026-12-10）はよい。ほかの変える操作は断る
            if (mailAccount.IsPst && command != "reply" && command != "replyAll" && command != "forward" && command != "calendar" && command != "flag" && command != "unflag" && ReadOnlyAccount(mailAccount)) return;
            if (validity == 0)
            {
                View.Notice("このメールの番号が分かりません。フォルダを押して読み直してから、もう一度してください");
                return;
            }
            // 右クリック・Delete キーで、押したメールが選んだメールの中なら、選んだ全部に効かせる（返信・転送・編集は押したメールだけ）。
            // 選んだメールのうち、今の一覧に出ている同じフォルダのものだけ（探すのをやめた後などに、見えないメールまで消さないように。2026-11-28 のレビュー）
            var single = command == "reply" || command == "replyAll" || command == "forward" || command == "edit";
            var visible = VisibleKeys();
            var uids = request.UseSelection && !single && _selected.ContainsKey(key)
                ? _selected.Where(pair => pair.Value == validity && visible.Contains(pair.Key) && SameFolder(pair.Key, account, folder)).Select(pair => UidOf(pair.Key)).ToList()
                : new List<uint> { uid };
            if (uids.Count == 0) uids.Add(uid);
            switch (command)
            {
                case "reply":
                case "replyAll":
                case "forward":
                case "edit":
                    WithMessage(mailAccount, folder, uid, validity, message =>
                    {
                        // 返信・転送は、元のメールを先に大きく見る画面で出す（2026-12-07。利用者の判断: 元のメールを右、書く画面を左に並べる。もう出していれば、それを選び直すだけ）
                        if (command != "edit" && (ComposeBusy == null || !ComposeBusy())) ShowSource(account, folder, uid, validity, message);
                        if (mailAccount.IsPst)
                        {
                            // PST のメール（2026-12-10 のレビュー）: 差出人（宛先から自分を除く・署名）は送れるアカウントで先に決め、元のアカウントは Origin に残す。
                            // 返信済みの印は付けない（元のフォルダと番号を渡さない。渡すと、差出人のアカウントの同じ名前・番号のメールに印を付けかねない）
                            var sender = ComposeStart.SenderFor(Sendable(), message, null);
                            if (sender == null)
                            {
                                View.Notice("送れるアカウントがありません（PST は見るだけです。メーラーの「設定」で IMAP のアカウントを足してください）");
                                return;
                            }
                            var draft = command == "forward" ? Forward(sender, message) : Reply(sender, message, command == "replyAll", null, 0, 0);
                            draft.Origin = mailAccount.Name;
                            Compose(draft);
                            return;
                        }
                        Compose(command == "forward" ? Forward(mailAccount, message)
                                : command == "edit" ? EditDraft(mailAccount, message, folder, uid, validity)
                                : Reply(mailAccount, message, command == "replyAll", folder, uid, validity));
                    });
                    return;
                case "calendar":
                    {
                        DateTime date;
                        if (!DateTime.TryParseExact(request.Target ?? string.Empty, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return;
                        WithMessage(mailAccount, folder, uid, validity, message =>
                        {
                            var handler = CalendarRequested;
                            if (handler != null) handler(mailAccount.Name, message, date);
                        }, "カレンダーに入れるメールの写しには、読めた添付だけが入ります");
                        return;
                    }
                case "seen":
                case "unseen":
                    {
                        var seen = command == "seen";
                        var changing = uids.Where(item => { var mail = Item(account, folder, item); return mail == null || mail.UidValidity != validity || mail.Seen != seen; }).ToList();
                        if (changing.Count == 0) return;
                        var counted = changing.Count(item => { var mail = Item(account, folder, item); return mail != null && mail.UidValidity == validity; });   // 数を動かすのは、出している同じ世代の行の分だけ
                        SetLocal(account, folder, changing, validity, item => item.Seen = seen, seen ? -counted : counted);
                        Render();
                        Background(mailAccount, (password, store) =>
                        {
                            bool authFailed;
                            string problem;
                            return MailClient.SetSeen(mailAccount, password, store, folder, changing, validity, seen, out authFailed, out problem) ? null : Problem(mailAccount, authFailed, problem);
                        }, seen ? "既読にできませんでした" : "未読にできませんでした");
                        return;
                    }
                case "flag":
                case "unflag":
                    {
                        var flagged = command == "flag";
                        SetLocal(account, folder, uids, validity, item => item.Flagged = flagged, 0);
                        // 星を付けたら、星の段にも並べる（外したら段から消える。段は Flagged のものだけ出す）
                        var starState = State(account);
                        var folderInfo = FolderInfo(account, folder);
                        if (flagged && starState != null)
                            foreach (var flaggedUid in uids)
                            {
                                var mail = Item(account, folder, flaggedUid);
                                if (mail != null && !starState.Starred.Any(hit => hit.Folder == folder && hit.Item.Uid == flaggedUid))
                                    starState.Starred.Add(new MailHit { Account = account, Folder = folder, FolderName = folderInfo != null ? folderInfo.Name : folder, UidValidity = validity, Item = mail });
                            }
                        Render();
                        Background(mailAccount, (password, store) =>
                        {
                            bool authFailed;
                            string problem;
                            return MailClient.SetFlagged(mailAccount, password, store, folder, uids, validity, flagged, out authFailed, out problem) ? null : Problem(mailAccount, authFailed, problem);
                        }, "旗を変えられませんでした");
                        return;
                    }
                case "move":
                    if (string.IsNullOrEmpty(target) || target == folder) return;
                    MoveMails(mailAccount, folder, uids, validity, target, "移せませんでした");
                    return;
                case "delete":
                    {
                        var state = State(account);
                        if (state == null || state.Folders.Count == 0)
                        {
                            // フォルダの一覧を読めていないと、ごみ箱が分からず、完全に削除になってしまう
                            View.Notice("フォルダの一覧を読めていないので、削除できません。フォルダを押して読み直してから、もう一度してください");
                            return;
                        }
                        var trash = state.FolderOf("trash");
                        if (trash == null && !string.IsNullOrEmpty(mailAccount.Trash))
                        {
                            // ごみ箱を指定しているのに見つからない: 完全に削除はせずに止める（名前の書き違いで、毎回消し去ることにならないように）
                            View.Notice("設定のごみ箱のフォルダ「" + mailAccount.Trash + "」が見つからないので、削除しません。設定のごみ箱のフォルダを直してください");
                            return;
                        }
                        if (trash != null && trash != folder)
                        {
                            // 2通以上をまとめてごみ箱へ移すときは、数を確かめる
                            if (uids.Count > 1 && Tsuzuri.Views.Dialog.Show(Owner(), uids.Count + " 通をごみ箱へ移します。よろしいですか？", "メール", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                            MoveMails(mailAccount, folder, uids, validity, trash, "ごみ箱へ移せませんでした");
                            return;
                        }
                        // ごみ箱の中か、ごみ箱が無い: 確かめてから完全に消す（既定のボタンは「キャンセル」。Enter の打ち間違いで消さないように）
                        var answer = Tsuzuri.Views.Dialog.Show(Owner(), uids.Count + " 通を完全に削除します（元に戻せません）。よろしいですか？" + (trash == null ? "\n（ごみ箱のフォルダが見つかりません。設定でごみ箱のフォルダを書くと、そこへ移すようになります）" : string.Empty),
                                                     "メール", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                        if (answer != MessageBoxResult.OK) return;
                        var unread = uids.Count(item => { var mail = Item(account, folder, item); return mail != null && mail.UidValidity == validity && !mail.Seen; });
                        RemoveLocal(account, folder, uids, validity);
                        var info = FolderInfo(account, folder);
                        if (info != null) info.Unread = Math.Max(0, info.Unread - unread);
                        Render();
                        Background(mailAccount, (password, store) =>
                        {
                            bool authFailed;
                            string problem;
                            return MailClient.Expunge(mailAccount, password, store, folder, uids, validity, out authFailed, out problem) ? null : Problem(mailAccount, authFailed, problem);
                        }, "削除できませんでした");
                        return;
                    }
            }
        }

        /// <summary>今の一覧（探した結果・星付き・選んだフォルダの出している分）に出ているメールのキー。</summary>
        private HashSet<string> VisibleKeys()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (_search != null)
                foreach (var hit in _search.Hits) keys.Add(MailListView.Key(hit.Account, hit.Folder, hit.Item.Uid));
            else if (_starredView)
                // 画面と同じく、星の付いているものだけ（星を外して見えなくなったメールを、まとめて操作する対象に残さない。2026-11-28 のレビュー）
                foreach (var hit in Starred.Where(entry => entry.Item.Flagged)) keys.Add(MailListView.Key(hit.Account, hit.Folder, hit.Item.Uid));
            else
                foreach (var pair in _pages)
                {
                    var cut = pair.Key.IndexOf('\u0001');
                    foreach (var item in pair.Value.Items.Take(pair.Value.Shown)) keys.Add(MailListView.Key(pair.Key.Substring(0, cut), pair.Key.Substring(cut + 1), item.Uid));
                }
            return keys;
        }

        /// <summary>キーが、そのアカウントのそのフォルダのメールか（フォルダの名前は、初めの区切りと最後の区切りの間と、そのまま比べる）。</summary>
        private static bool SameFolder(string key, string account, string folder)
        {
            var first = key.IndexOf('\u0001');
            var last = key.LastIndexOf('\u0001');
            return first > 0 && last > first && key.Substring(0, first) == account && key.Substring(first + 1, last - first - 1) == folder;
        }

        private static uint UidOf(string key)
        {
            return uint.Parse(key.Substring(key.LastIndexOf('\u0001') + 1), CultureInfo.InvariantCulture);
        }

        private void MoveMails(MailAccount account, string folder, List<uint> uids, uint validity, string target, string failure)
        {
            var unread = uids.Count(item => { var mail = Item(account.Name, folder, item); return mail != null && mail.UidValidity == validity && !mail.Seen; });
            var moved = RemoveLocal(account.Name, folder, uids, validity);
            var from = FolderInfo(account.Name, folder);
            if (from != null) from.Unread = Math.Max(0, from.Unread - unread);
            var to = FolderInfo(account.Name, target);
            if (to != null)
            {
                to.Unread += unread;
                to.Count += moved;
            }
            Render();
            Background(account, (password, store) =>
            {
                bool authFailed;
                string problem;
                return MailClient.Move(account, password, store, folder, uids, validity, target, out authFailed, out problem) ? null : Problem(account, authFailed, problem);
            }, failure);
        }

        /// <summary>
        /// できなかったわけ。ログインではねられても、覚えているパスワードは消さない（つなぐたびにログインするので、サーバーの回数の制限で一時的に断られることもある。
        /// 消すと 5 分ごとの読み込みが黙って止まった。2026-11-28 のレビュー）。入れ直すのはアカウントの「パスワードを入れる」から。
        /// </summary>
        private static string Problem(MailAccount account, bool authFailed, string problem)
        {
            return authFailed ? (problem ?? "ログインできませんでした") + "。アカウントの見出しの「パスワードを入れる」で入れ直せます" : problem ?? "わけが分かりません";
        }

        // ---------------------------------------------------------------
        // フォルダを作る・名前を変える・移す・消す（2026-11-30。利用者の希望。サーバーでの決まりは MailClient、tools/mail-check で確かめる）
        // ---------------------------------------------------------------

        private void CreateFolder(string accountName, string parent)
        {
            var account = Account(accountName);
            if (account == null || ReadOnlyAccount(account)) return;
            var name = AskFolderName("フォルダを作る", parent == null ? "アカウント「" + accountName + "」の一番上に作るフォルダの名前" : "「" + parent + "」の中に作るフォルダの名前", string.Empty);
            if (name == null) return;
            Background(account, (password, store) =>
            {
                bool authFailed;
                string problem;
                var made = MailClient.CreateFolder(account, password, parent, name, out authFailed, out problem);
                return made != null ? null : Problem(account, authFailed, problem);
            }, "フォルダを作れませんでした", () => View.Notice("フォルダ「" + name + "」を作りました"));
        }

        private void RenameFolder(string accountName, string folder)
        {
            if (ReadOnlyAccount(Account(accountName))) return;
            var info = FolderInfo(accountName, folder);
            var name = AskFolderName("フォルダの名前を変える", "「" + folder + "」の新しい名前", info != null ? info.ServerName ?? info.Name : string.Empty);
            if (name == null) return;
            MoveFolder(accountName, folder, null, name, true);
        }

        /// <summary>フォルダを parent の中（null なら一番上）へ移す。newName があれば名前も変える。移せたら、開いているフォルダの覚えを新しい名前に付け替える。</summary>
        private void MoveFolder(string accountName, string folder, string parent, string newName, bool sameParent = false)
        {
            var account = Account(accountName);
            var info = FolderInfo(accountName, folder);
            if (account == null || info == null || ReadOnlyAccount(account)) return;
            if (info.Role != null)
            {
                View.Notice("受信トレイと役のあるフォルダは、名前を変える・移すことはできません");
                return;
            }
            string moved = null;
            Background(account, (password, store) =>
            {
                bool authFailed;
                string problem;
                moved = sameParent ? MailClient.RenameFolder(account, password, store, folder, newName, out authFailed, out problem)
                                   : MailClient.MoveFolder(account, password, store, folder, parent, newName, out authFailed, out problem);
                return moved != null ? null : Problem(account, authFailed, problem);
            }, newName != null ? "名前を変えられませんでした" : "フォルダを移せませんでした", () =>
            {
                Forget(accountName, folder, moved);
                View.Notice((newName != null ? "名前を変えました: " : "フォルダを移しました: ") + folder + " → " + moved);
            });
        }

        /// <summary>
        /// フォルダを消す（中のメールも、ごみ箱に入らず消える）。先にサーバーで今の通数と次に振る番号を数え、その通数を見せて確かめ、
        /// 消すときにもう一度サーバーで同じかを比べる（画面の古い通数で確かめない。確かめたあとに届いたメールまで消さない。2026-11-30 のレビュー）。
        /// </summary>
        private void DeleteFolder(string accountName, string folder)
        {
            var account = Account(accountName);
            var info = FolderInfo(accountName, folder);
            if (account == null || info == null || ReadOnlyAccount(account)) return;
            if (info.Role != null)
            {
                View.Notice("受信トレイと役のあるフォルダは消せません");
                return;
            }
            var password = Password(account, true);
            if (password == null) return;
            var dispatcher = View.Dispatcher;
            View.Notice("フォルダ「" + folder + "」の中を数えています…");
            Task.Run(() =>
            {
                int count;
                uint next, validity;
                bool authFailed;
                string problem;
                var ok = MailClient.FolderStatus(account, password, folder, out count, out next, out validity, out authFailed, out problem);
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ok)
                    {
                        View.Notice("フォルダを消せませんでした: " + Problem(account, authFailed, problem));
                        return;
                    }
                    View.Notice(null);
                    var text = "フォルダ「" + folder + "」を消しますか？" + (count > 0
                        ? "\n\n中のメール " + count + " 通も、ごみ箱に入らず完全に消えます。元に戻せません。\n（残すなら「いいえ」で戻り、先にメールをほかのフォルダへ移してください）"
                        : "\n\n中のメールはありません。") + "\n中にフォルダがあると消しません。";
                    if (Tsuzuri.Views.Dialog.Show(Owner(), text, "フォルダを削除", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                    Background(account, (pw, store) =>
                    {
                        bool failedLogin;
                        string why;
                        return MailClient.DeleteFolder(account, pw, store, folder, count, next, validity, out failedLogin, out why) ? null : Problem(account, failedLogin, why);
                    }, "フォルダを消せませんでした", () =>
                    {
                        Forget(accountName, folder, null);
                        View.Notice("フォルダ「" + folder + "」を消しました");
                    });
                }));
            });
        }

        /// <summary>
        /// 名前を変えた・移した・消したフォルダ（と中のフォルダ）の、開いている覚え・一覧・選び・読む欄を付け替える（moved が null なら外す）。
        /// </summary>
        private void Forget(string account, string folder, string moved)
        {
            var info = FolderInfo(account, folder);
            var separator = info != null ? info.Separator : '/';
            Func<string, string> rename = name =>
            {
                if (name == folder) return moved;
                if (separator != '\0' && name.Length > folder.Length + 1 && name.StartsWith(folder, StringComparison.Ordinal) && name[folder.Length] == separator)
                    return moved == null ? null : moved + name.Substring(folder.Length);
                return name;
            };
            foreach (var key in _open.ToList())
            {
                var cut = key.IndexOf('\u0001');
                if (key.Substring(0, cut) != account) continue;
                var name = key.Substring(cut + 1);
                var now = rename(name);
                if (now == name) continue;
                _open.Remove(key);
                if (now != null) _open.Add(Key(account, now));
            }
            foreach (var key in _pages.Keys.ToList())
            {
                var cut = key.IndexOf('\u0001');
                if (key.Substring(0, cut) == account && rename(key.Substring(cut + 1)) != key.Substring(cut + 1)) _pages.Remove(key);
            }
            foreach (var key in _selected.Keys.ToList())
            {
                var first = key.IndexOf('\u0001');
                var last = key.LastIndexOf('\u0001');
                if (key.Substring(0, first) == account && rename(key.Substring(first + 1, last - first - 1)) != key.Substring(first + 1, last - first - 1)) _selected.Remove(key);
            }
            // 探した結果の行も外す（古いフォルダの名前のまま残ると、開く・移すが失敗した。2026-11-30 の別のスレッドのレビュー）
            if (_search != null) _search.Hits.RemoveAll(hit => hit.Account == account && rename(hit.Folder) != hit.Folder);
            if (_body != null)
            {
                var first = _body.Key.IndexOf('\u0001');
                var last = _body.Key.LastIndexOf('\u0001');
                if (_body.Key.Substring(0, first) == account && rename(_body.Key.Substring(first + 1, last - first - 1)) != _body.Key.Substring(first + 1, last - first - 1))
                {
                    _body = null;
                    _bodyMessage = null;
                }
            }
            SaveOpenFolders();
            foreach (var key in _open.Where(key => key.StartsWith(account + "\u0001", StringComparison.Ordinal)).ToList())
            {
                LoadLocal(account, key.Substring(key.IndexOf('\u0001') + 1));
                MailFolderPage page;
                if (_pages.TryGetValue(key, out page) && page.Items.Count == 0) page.Loading = true;   // 写しを消したので、読み直すまで「メールはありません」と出さない
            }
        }

        /// <summary>フォルダの名前を尋ねる（やめたら null）。</summary>
        private string AskFolderName(string title, string label, string initial)
        {
            var box = new TextBox { Text = initial, Margin = new Thickness(0, 10, 0, 12), MinWidth = 320, MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
            var ok = new Button { Content = "決める", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
            var cancel = new Button { Content = "やめる", IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 16) };
            panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 });
            panel.Children.Add(box);
            panel.Children.Add(buttons);
            var window = new Window
            {
                Title = title,
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
            };
            DarkUi.Prepare(window);
            var owner = Owner();
            if (owner != null) window.Owner = owner;
            ok.Click += delegate { window.DialogResult = true; };
            window.Loaded += delegate
            {
                box.Focus();
                box.SelectAll();
            };
            if (window.ShowDialog() != true) return null;
            var name = box.Text.Trim();
            return name.Length > 0 ? name : null;
        }

        /// <summary>裏でサーバーを変え、終わったら（できなくても）そのアカウントを読み直して合わせる。work はできなければわけを返す。できたら done（画面のスレッドで）。</summary>
        private void Background(MailAccount account, Func<string, string, string> work, string failure, Action done = null)
        {
            var password = Password(account, true);
            if (password == null)
            {
                AfterChange(account.Name);
                return;
            }
            var store = _store;
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                string problem;
                try
                {
                    problem = work(password, store);
                }
                catch (Exception ex)
                {
                    problem = ex.Message;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (problem != null) View.Notice(failure + ": " + problem);
                    else if (done != null) done();
                    AfterChange(account.Name);
                }));
            });
        }

        /// <summary>1通のメールを（手元か、サーバーから）読んでから use を呼ぶ（既読にはしない）。</summary>
        private void WithMessage(MailAccount account, string folder, uint uid, uint validity, Action<MimeMessage> use, string partialNote = "返信・転送には、読めた添付だけが入ります")
        {
            // 番号の振り直し（UIDVALIDITY）も比べる（同じ UID の古い本文を、新しい下書きの編集元にして、保存で新しい下書きを古い中身に置き換えた。2026-11-29 の別のスレッドのレビュー）
            if (_bodyMessage != null && _body != null && _body.Key == MailListView.Key(account.Name, folder, uid) && _body.Validity == validity)
            {
                use(_bodyMessage);
                return;
            }
            var password = Password(account, true);
            if (password == null) return;
            var store = _store;
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                bool marked;
                var authFailed = false;
                string problem;
                MimeMessage message;
                try
                {
                    message = MailClient.Read(account, password, store, folder, uid, validity, false, out marked, out authFailed, out problem);
                }
                catch (Exception ex)
                {
                    message = null;
                    problem = ex.Message;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (message == null) View.Notice("メールを読めませんでした: " + Problem(account, authFailed, problem));
                    else
                    {
                        // PST から読めなかった添付があれば、返信・転送（カレンダーの写し）には読めた添付だけが入ることを知らせる（2026-12-10 のレビュー）
                        if (problem != null && account.IsPst) View.Notice(problem + "。" + partialNote);
                        use(message);
                    }
                }));
            });
        }

        // ---------------------------------------------------------------
        // 添付
        // ---------------------------------------------------------------

        /// <summary>
        /// 「開く」で開いてよい形（ほかは保存だけ）。危ない形を並べるやり方では、並べ漏れ（.doc・.html・.one など）が残ったので、開いてよい形を並べる（2026-11-28 のレビュー）。
        /// マクロの入りうる古い Office（.doc・.xls・.ppt）や HTML は入れない。
        /// </summary>
        private static readonly HashSet<string> Openable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".txt", ".csv", ".log", ".md", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic",
            ".docx", ".xlsx", ".pptx", ".zip", ".eml", ".mp3", ".m4a", ".wav", ".mp4", ".mov",
        };

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        /// <summary>
        /// 保存した添付に「インターネットから来た」印（Zone.Identifier の ZoneId=3）を付ける。Office の保護ビューや、実行の前の警告が働くように（2026-11-28 のレビュー）。
        /// .NET Framework の FileStream は「:」の付いた名前を開けないので、CreateFileW で開く。付けられなくても保存は止めない。
        /// </summary>
        public static void MarkFromInternet(string path)
        {
            try
            {
                using (var handle = CreateFileW(path + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0, IntPtr.Zero))
                {
                    if (handle.IsInvalid) return;
                    using (var stream = new FileStream(handle, FileAccess.Write))
                    {
                        var bytes = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private void Attachment(int index, bool open)
        {
            if (_body == null || _bodyMessage == null) return;
            var parts = MailClient.Attachments(_bodyMessage);
            if (index < 0 || index >= parts.Count) return;
            var part = parts[index];
            var name = MailStore.SafeName(MailClient.AttachmentName(part, index));
            try
            {
                if (open)
                {
                    if (!Openable.Contains(Path.GetExtension(name)))
                    {
                        View.Notice("「" + name + "」は、ここからは開かない形です（「保存」で保存してから、確かめて開いてください）");
                        return;
                    }
                    var first = _body.Key.IndexOf('\u0001');
                    var last = _body.Key.LastIndexOf('\u0001');
                    var account = Account(_body.Key.Substring(0, first));
                    if (account == null || _body.Validity == 0) return;
                    // 置き場所は、UIDVALIDITY・UID・添付の番号ごとに分ける（同じ名前の添付・名前を縮めて重なった添付・番号の振り直しのあとの別のメールの添付を取り違えないように）。
                    // もう置いてあれば書き直さずにそれを開く（開いた先で直して保存したものを、開き直しで元に戻さないように。2026-11-28 のレビュー）
                    var dir = Path.Combine(MailStore.FolderPath(_store, account, _body.Key.Substring(first + 1, last - first - 1)), "attachments",
                                           "v" + _body.Validity.ToString(CultureInfo.InvariantCulture), _body.Key.Substring(last + 1), index.ToString(CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(dir);
                    var path = Path.Combine(dir, name);
                    if (!File.Exists(path))
                    {
                        MailClient.SaveAttachment(part, path);
                        MarkFromInternet(path);
                    }
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                else
                {
                    var dialog = new Microsoft.Win32.SaveFileDialog { FileName = name, Title = "添付を保存" };
                    if (dialog.ShowDialog(Owner()) != true) return;
                    MailClient.SaveAttachment(part, dialog.FileName);
                    MarkFromInternet(dialog.FileName);
                    View.Notice("保存しました: " + dialog.FileName);
                }
            }
            catch (Exception ex)
            {
                View.Notice("添付を" + (open ? "開け" : "保存でき") + "ませんでした: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------
        // 探す
        // ---------------------------------------------------------------

        private void Search(string text)
        {
            var request = ++_searchRequest;
            _selected.Clear();   // 探す・やめるたびに選びを外す（見えなくなったメールを選んだまま残さない。2026-11-28 のレビュー）
            if (string.IsNullOrEmpty(text) || _accounts == null)
            {
                _search = null;
                Render();
                return;
            }
            var only = View.SearchAccount;   // 探すアカウント（null なら全部。2026-12-14。利用者の希望）
            _search = new MailSearchView { Text = text, Account = only, Running = true };
            _body = null;
            _bodyMessage = null;
            _selected.Clear();
            Render();
            var work = new List<Tuple<MailAccount, string, List<MailFolderInfo>>>();
            foreach (var account in _accounts.Where(item => only == null || item.Name == only))
            {
                var password = Password(account, false);
                var state = State(account.Name);
                if (password == null || state == null) continue;
                work.Add(Tuple.Create(account, password, state.Folders.Where(item => item.Role != "trash" && item.Role != "junk").ToList()));
            }
            var dispatcher = View.Dispatcher;
            var search = _search;
            var store = _store;   // PST のスター（手元に覚えている）を結果に付けるため
            // 探し直した・やめた（Esc）ら、裏の検索も止める（2026-12-10。利用者の指摘: PST を探したら固まった。やめても裏で PST の本文を読み続け、ほかの PST の操作を待たせた）
            Func<bool> stop = () => request != _searchRequest;
            // 見つけたメールは、見つけた順に一覧の下に足していく（作り直さない。探しながら、見つかったメールを開いて読める。2026-12-13。利用者の希望）
            Action<List<MailHit>> found = part => dispatcher.BeginInvoke(new Action(() =>
            {
                if (request != _searchRequest || !ReferenceEquals(_search, search)) return;
                search.Hits.AddRange(part);
                View.ShowSearchHits(search);
            }));
            Task.Run(() =>
            {
                var problems = new List<string>();
                var seenBefore = 0;
                foreach (var entry in work)
                {
                    if (stop()) return;
                    var authFailed = false;
                    string problem;
                    List<MailHit> result;
                    var seenHere = 0;
                    try
                    {
                        // PST は本文まで 1 通ずつ見るので、見た通数を「探しています…」に出す
                        result = MailClient.Search(entry.Item1, entry.Item2, entry.Item3, text, out authFailed, out problem, stop, seen =>
                        {
                            seenHere = seen;
                            var total = seenBefore + seen;
                            dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (request != _searchRequest || !search.Running) return;
                                search.Seen = total;
                                View.ShowSearchProgress(search);
                            }));
                        }, store, found);
                        seenBefore += seenHere;
                    }
                    catch (Exception ex)
                    {
                        result = null;
                        problem = ex.Message;
                    }
                    if (result == null) problems.Add(entry.Item1.Name + ": " + problem);
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (request != _searchRequest || !ReferenceEquals(_search, search)) return;
                    search.Running = false;
                    search.Problem = problems.Count > 0 ? "探せなかった: " + string.Join("、", problems) : work.Count == 0 ? "探せるアカウントがありません（まだつないでいない）" : null;
                    View.ShowSearchHits(search);
                }));
            });
        }

        // ---------------------------------------------------------------
        // 書く・送る
        // ---------------------------------------------------------------

        /// <summary>
        /// カレンダーに登録したメールの写しから、返信・全員に返信・転送を書く（2026-11-29）。元のメールはサーバーで探さない（返信済みの印は付けない）。
        /// 差出人のアカウントは、登録したときのアカウント（preferred）、無ければ写しの宛先・CC に自分のアドレスがあるアカウント（無ければ初めのアカウント）。
        /// </summary>
        public void ComposeFromSaved(MimeMessage message, string command, string preferred = null)
        {
            // メーラーをまだ一度も出していなければ、設定を読んでフォルダの一覧も読み始める（送信済み・下書きのフォルダを知るため）
            Refresh(false);
            if (_accounts == null || _accounts.Count == 0)
            {
                Tsuzuri.Views.Dialog.Show(Owner(), "メールのアカウントがありません（メーラーの「設定」で足してください）", "メール", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            // 登録したときのアカウントがあればそれ（2026-11-29 の別のスレッドのレビュー。無ければ宛先・CC から選ぶ）
            var sendable = Sendable();
            if (sendable.Count == 0)
            {
                Tsuzuri.Views.Dialog.Show(Owner(), "送れるアカウントがありません（PST は見るだけです。メーラーの「設定」で IMAP のアカウントを足してください）", "メール", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var account = ComposeStart.SenderFor(sendable, message, preferred);
            var draft = command == "forward" ? Forward(account, message) : Reply(account, message, command == "replyAll", null, 0, 0);
            // 写しの中身は登録したアカウントのもの（PST なら差出人は別のアカウントになるが、AI に渡すかは登録したアカウントで決める。2026-12-10 のレビュー）
            if (!string.IsNullOrEmpty(preferred)) draft.Origin = preferred;
            Compose(draft);
        }

        private void Compose(MailDraft draft)
        {
            if (_accounts == null || _accounts.Count == 0)
            {
                View.Notice("メールのアカウントがありません（設定）");
                return;
            }
            // 差出人に選べるのは送れるアカウントだけ（PST のメールへの返信・転送は、送れるアカウントで書く。2026-12-10）
            var sendable = Sendable();
            if (sendable.Count == 0)
            {
                View.Notice("送れるアカウントがありません（PST は見るだけです。メーラーの「設定」で IMAP のアカウントを足してください）");
                return;
            }
            string sender, origin;
            ComposeStart.Choose(sendable, draft.Account, draft.Origin, out sender, out origin);
            draft.Account = sender;
            draft.Origin = origin;
            var window = ComposeHost != null ? ComposeHost(sendable, draft) : null;
            if (window == null) return;
            // 開いたときの各アカウントのつなぐ先・差出人を覚える（送るときに今の設定と比べ、違えば選び直させる。画面に出ている差出人と違う所から黙って送らないように）
            _composeIdentities[window] = sendable.ToDictionary(account => account.Name, SendIdentity);
            window.Closed += delegate { _composeIdentities.Remove(window); };
            window.SendRequested += Send;
            window.SaveRequested += SaveDraft;
        }

        /// <summary>書く画面ごとの、開いたときのアカウントの写し（名前 → SendIdentity）。</summary>
        private readonly Dictionary<MailComposeView, Dictionary<string, string>> _composeIdentities = new Dictionary<MailComposeView, Dictionary<string, string>>();

        /// <summary>送るのに使うものの全部（つなぐ先・ユーザー・差出人・送る先）。</summary>
        private static string SendIdentity(MailAccount account)
        {
            return string.Join("\u0001", account.Name, account.Host, account.User, account.Root, account.Address, account.DisplayName, account.SmtpHost, account.SmtpPort.ToString(CultureInfo.InvariantCulture), account.SmtpSecurity);
        }

        /// <summary>窓の差出人のアカウント（開いたあとに設定が変わっていたら null。problem にわけ）。</summary>
        private MailAccount ComposeAccount(MailComposeView window, out string problem)
        {
            problem = null;
            var account = Account(window.AccountName);
            Dictionary<string, string> then;
            string identity;
            if (account == null || !_composeIdentities.TryGetValue(window, out then) || !then.TryGetValue(account.Name, out identity) || identity != SendIdentity(account))
            {
                problem = "書く画面を開いたあとに、差出人のアカウントの設定が変わりました。書いた中身を写してから、開き直してください（書く画面は閉じずに残します）";
                return null;
            }
            return account;
        }

        /// <summary>元のメール（返信・下書き）が、今も同じアカウント（つなぐ先・ユーザー・根）か。違えば、返信済みの印や下書きの差し替えをしない。</summary>
        private bool SameOrigin(MailDraft draft, MailAccount account)
        {
            return draft.Account == account.Name && draft.AccountIdentity != null && draft.AccountIdentity == Identity(account);
        }

        private string Signature(MailAccount account)
        {
            return MailCompose.Signature(account);
        }

        private static string Join(IEnumerable<MailboxAddress> boxes)
        {
            return MailCompose.Join(boxes);
        }

        private static string Prefixed(string subject, string prefix)
        {
            return MailCompose.Prefixed(subject, prefix);
        }

        /// <summary>
        /// 返信の宛先。宛先は Reply-To（無ければ差出人）から自分を除いたもの。全部が自分なら（自分が送ったメールへの返信）、元の宛先を宛先にする（2026-11-28 のレビュー。前は自分宛てになった）。
        /// 全員に返信は、元の宛先と CC を CC に足す（自分と、重なりは除く）。
        /// </summary>
        private MailDraft Reply(MailAccount account, MimeMessage message, bool all, string folder, uint uid, uint validity)
        {
            // 宛先・引用の決まりは MailCompose（AI の下書きと同じ。tools/mail-check で確かめる）
            List<MailboxAddress> to, cc;
            MailCompose.ReplyRecipients(account, message, all, out to, out cc);
            return new MailDraft
            {
                Account = account.Name,
                AccountIdentity = Identity(account),
                To = MailCompose.Join(to),
                Cc = MailCompose.Join(cc),
                Subject = MailCompose.Prefixed(message.Subject, "Re:"),
                // 元のメールは本文に入れず、HTML のまま引用にして、送るときに下に付ける（2026-12-01。利用者の判断。MailQuote）。本文は空の行と署名
                Body = "\n\n" + MailCompose.Signature(account),
                Quote = MailQuote.ForReply(message),
                InReplyTo = message.MessageId,
                References = MailCompose.References(message),
                ReplyFolder = folder,
                ReplyUid = uid,
                ReplyValidity = validity,
            };
        }

        private MailDraft Forward(MailAccount account, MimeMessage message)
        {
            // 元のメールは本文に入れず、HTML のまま（埋め込みの画像も）引用にして、送るときに下に付ける（2026-12-01。利用者の判断。MailQuote。
            // 前は文字にして本文に入れ、Tsuzuri で書いたメールは Markdown の元の字と画像を書く画面へ戻していた）。添付は全部引き継ぐ
            return new MailDraft
            {
                Account = account.Name,
                AccountIdentity = Identity(account),
                Subject = Prefixed(message.Subject, "Fwd:"),
                Body = "\n\n" + Signature(account),
                Quote = MailQuote.ForForward(message),
                Entities = CloneParts(message),
            };
        }

        private MailDraft EditDraft(MailAccount account, MimeMessage message, string folder, uint uid, uint validity)
        {
            // Tsuzuri の書く画面で書いた下書きは、文字の部分（Markdown の元の字）を本文にし、埋め込んだ画像・本文から添付にしたファイルは書く画面の添付フォルダへ戻す（MainWindow が MailMarkdown.Restore で）
            var ours = MailMarkdown.IsOurs(message);
            // 返信・転送の引用を付けた下書きは、本文と引用に分けて戻す（引用は書く画面では直せず、送るときにまた下に付く。MailQuote）
            string markdown = null;
            var quote = ours ? MailQuote.FromDraft(message, out markdown) : null;
            return new MailDraft
            {
                Account = account.Name,
                AccountIdentity = Identity(account),
                To = Join(message.To.Mailboxes),
                Cc = Join(message.Cc.Mailboxes),
                Bcc = Join(message.Bcc.Mailboxes),
                Subject = MailClient.Line(message.Subject ?? string.Empty),
                Body = ours ? markdown : MailClient.BodyText(message),
                Quote = quote,
                Entities = ours ? CloneParts(message).Where(part => !part.Headers.Contains(MailMarkdown.FileHeader)).ToList() : CloneParts(message),
                Ours = ours ? message : null,
                InReplyTo = message.InReplyTo,
                References = message.References.ToList(),
                DraftFolder = folder,
                DraftUid = uid,
                DraftValidity = validity,
            };
        }

        /// <summary>
        /// 添付の写し（転送・下書きの編集で、元のメールの部品をそのまま使うと、読む欄の「開く」「保存」と送る処理が同じ中身を同時に読み、壊れうる。2026-11-28 のレビュー）。
        /// </summary>
        private static List<MimeEntity> CloneParts(MimeMessage message)
        {
            var parts = new List<MimeEntity>();
            foreach (var part in MailClient.Attachments(message))
            {
                using (var memory = new MemoryStream())
                {
                    part.WriteTo(memory);
                    memory.Position = 0;
                    parts.Add(MimeEntity.Load(memory));
                }
            }
            return parts;
        }

        /// <summary>窓の中身からメールを作る。作れなければ null（problem にわけ。例外も受け止める）。</summary>
        private MimeMessage Build(MailComposeView window, MailAccount account, bool needRecipient, out string problem)
        {
            problem = null;
            try
            {
                var message = new MimeMessage();
                var from = MailCompose.Sender(account);
                if (from == null)
                {
                    problem = "差出人のアドレス「" + account.Address + "」を読めません（設定の差出人のアドレスかユーザーを直してください）";
                    return null;
                }
                message.From.Add(from);
                var fields = new[] { Tuple.Create("宛先", window.To, message.To), Tuple.Create("CC", window.Cc, message.Cc), Tuple.Create("BCC", window.Bcc, message.Bcc) };
                foreach (var field in fields)
                {
                    if (field.Item2.Length == 0) continue;
                    // そのまま読めなければ、「、」「;」も区切りとして読み直す（引用符の中の「,」は名前の一部。MailCompose）
                    var list = MailCompose.Addresses(field.Item2);
                    if (list == null)
                    {
                        problem = field.Item1 + "のアドレスを読めません（「,」で区切る。名前 <address@example.com> の形でもよい）";
                        return null;
                    }
                    field.Item3.AddRange(list);
                }
                if (needRecipient && message.To.Count + message.Cc.Count + message.Bcc.Count == 0)
                {
                    problem = "宛先がありません";
                    return null;
                }
                message.Subject = MailClient.Line(window.Subject);
                var draft = window.Draft;
                // 返信の印は、読めないものを飛ばす（形の悪い Message-ID で、返信が送れなくならないように）
                if (!string.IsNullOrEmpty(draft.InReplyTo))
                {
                    try
                    {
                        message.InReplyTo = draft.InReplyTo;
                    }
                    catch (Exception)
                    {
                    }
                }
                foreach (var reference in draft.References)
                {
                    try
                    {
                        message.References.Add(reference);
                    }
                    catch (Exception)
                    {
                    }
                }
                // Message-ID は、中身（宛先・件名・本文・添付）が前に組み立てたときと同じなら前のものを使う（送れたか分からず送り直したときに、受け手が同じメールと分かるように）。
                // 中身を直したら新しくする（同じ Message-ID だと、受け手の側で直した版が重なりとして捨てられうる。2026-11-28 の見直し）
                // 添付のファイルは1回だけ読み、その同じ中身からハッシュと添付を作る（2回読むと、その間に書き換わったとき、比べた中身と送る中身が食い違った。2026-11-28 の3回目のレビュー）
                var files = new List<Tuple<string, byte[]>>();
                foreach (var path in window.Paths)
                {
                    try
                    {
                        byte[] bytes = null;
                        SafeFile.Retry(() =>
                        {
                            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var memory = new MemoryStream())
                            {
                                stream.CopyTo(memory);
                                bytes = memory.ToArray();
                            }
                        });
                        files.Add(Tuple.Create(path, bytes));
                    }
                    catch (Exception ex)
                    {
                        problem = "添付を読めません（" + Path.GetFileName(path) + "。" + ex.Message + "）";
                        return null;
                    }
                }
                // 本文の Markdown を、HTML と文字の両方にする（画像は書く画面の添付フォルダの中のものだけを埋め込む。MailMarkdown）
                MailMarkdown.Result body;
                try
                {
                    body = MailMarkdown.Render(window.Body, window.BodyFolder, !needRecipient);   // 下書きには図の元データ（.json）も入れる
                }
                catch (Exception ex)
                {
                    problem = "本文の画像か添付を読めません（" + ex.Message + "）";
                    return null;
                }
                // 送らない画像・リンク（添付フォルダの外・見つからない）があれば、送る前に確かめる（2026-11-29 のレビュー。前は黙って字にして送った）
                if (needRecipient && body.Skipped.Count > 0)
                {
                    var list = string.Join("\n", body.Skipped.Distinct().Take(8).Select(item => "・" + item)) + (body.Skipped.Distinct().Count() > 8 ? "\n…" : string.Empty);
                    var answer = Tsuzuri.Views.Dialog.Show(Owner(), "次の画像・リンクは、書く画面の添付フォルダの中に無いので送りません（本文では字になります）。\n\n" + list
                                                           + "\n\nこのまま送りますか？（画像を送るなら「いいえ」で戻り、画像を本文に貼り直してください）", "メール", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes)
                    {
                        problem = "送るのをやめました（添付フォルダの中に無い画像・リンクがあります）";
                        return null;
                    }
                }
                // 返信・転送の引用（元のメールの HTML）を下に付ける（2026-12-01。MailQuote）
                if (draft.Quote != null) draft.Quote.AttachTo(body, window.Body, message);
                var content = string.Join("\u0001", SendIdentity(account), window.To, window.Cc, window.Bcc, message.Subject, window.Body, draft.Quote != null ? Hash(System.Text.Encoding.UTF8.GetBytes(draft.Quote.Html)) : string.Empty,
                                          string.Join("\u0002", window.Entities.Select((entity, index) => MailClient.AttachmentName(entity, index))),
                                          string.Join("\u0002", files.Select(file => file.Item1 + "|" + Hash(file.Item2))),
                                          string.Join("\u0002", body.Parts.Select(part => part.Name + "|" + Hash(part.Bytes))));
                var reuse = !string.IsNullOrEmpty(draft.MessageId) && draft.MessageContent == content;
                if (reuse)
                {
                    try
                    {
                        message.MessageId = draft.MessageId;
                    }
                    catch (Exception)
                    {
                        reuse = false;
                    }
                }
                if (!reuse) draft.MessageId = message.MessageId;
                draft.MessageContent = content;
                var builder = new BodyBuilder();
                MailMarkdown.Fill(builder, body);
                if (draft.Quote != null) draft.Quote.AddResources(builder);
                message.Headers.Add(MailMarkdown.MarkdownHeader, "1");
                foreach (var entity in window.Entities) builder.Attachments.Add(entity);
                foreach (var file in files) builder.Attachments.Add(Path.GetFileName(file.Item1), file.Item2);
                message.Body = builder.ToMessageBody();
                return message;
            }
            catch (Exception ex)
            {
                problem = "メールを組み立てられませんでした（" + ex.Message + "）";
                return null;
            }
        }

        /// <summary>
        /// 「送る」: SMTP で送る。送れたらすぐ窓を閉じて知らせ、そのあと裏で、送信済みに入れる・元のメールに返信済みの印・古い下書きを消す（2026-11-28 のレビュー。前は全部が済むまで窓が閉じられなかった）。
        /// 古い下書きを消すのは、送信済みに控えが入ったとき（か、送信済みに入れない設定のとき）だけ。
        /// 送れたかどうか分からないとき（送っている途中で切れた）は、そう知らせて窓を残す（同じ Message-ID なので、送り直しても受け手は見分けられる）。
        /// </summary>
        private void Send(MailComposeView window)
        {
            string problem;
            var account = ComposeAccount(window, out problem);
            if (account == null)
            {
                window.Fail(problem);
                return;
            }
            var message = Build(window, account, true, out problem);
            if (message == null)
            {
                window.Fail(problem);
                return;
            }
            var password = Password(account, true);
            if (password == null)
            {
                window.Fail("パスワードがありません");
                return;
            }
            var state = State(account.Name);
            var sent = state != null ? state.FolderOf("sent") : null;
            var draft = window.Draft;
            var same = SameOrigin(draft, account);
            var store = _store;
            window.Busy("送っています…");
            var dispatcher = View.Dispatcher;
            // 送る前に、送るメールの全部を手元に控える（送信済みに入れられなかったときも、送った中身と添付を取り戻せるように。2026-11-28 のレビュー）。
            // 送信済みに入ったら消し、入れられなければ残して場所を知らせる
            var copy = Path.Combine(MailStore.AccountFolder(store, account), "sent-local",
                                    DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-" + MailStore.SafeName(message.Subject ?? "mail") + ".eml");
            // 名前に送るたびに違う印を足す（同じ秒・同じ件名で別の窓から送ると、控えが上書きされた。2026-11-28 の2回目のレビュー）
            Task.Run(() =>
            {
                var authFailed = false;
                var unsure = false;
                string why;
                bool ok;
                string copyProblem = null;
                try
                {
                    SafeFile.Write(copy, stream => message.WriteTo(stream));
                }
                catch (Exception ex)
                {
                    copyProblem = ex.Message;
                }
                if (copyProblem != null)
                {
                    // 控えを置けなければ送らない（送信済みにも入れられなかったとき、送った中身がどこにも残らなくなるため。2026-11-28 の2回目のレビュー）
                    ok = false;
                    copy = null;
                    why = "送る前の控えを手元に置けないので、送りませんでした（" + copyProblem + "）";
                }
                else
                {
                    try
                    {
                        ok = MailClient.Send(account, password, message, out authFailed, out unsure, out why);
                    }
                    catch (Exception ex)
                    {
                        ok = false;
                        unsure = true;
                        why = ex.Message;
                    }
                }
                // 送れなかった（言い切れる）ときは、窓に中身が残るので控えは消す
                if (!ok && !unsure && copy != null)
                {
                    try
                    {
                        SafeFile.Delete(copy);
                    }
                    catch (Exception)
                    {
                    }
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ok)
                    {
                        var text = unsure
                            ? "送れたかどうか分かりません（" + why + "）。相手に届いているか、送信済みにあるかを確かめてから、送り直してください（送り直しても、同じメールとして見分けられます）"
                            : "送れませんでした: " + Problem(account, authFailed, why);
                        if (window.IsOpen) window.Fail(text);
                        else Notify(text);
                        return;
                    }
                    // 片付けが済むまで、アプリを終わらせない（本体の画面が最後の窓でも、閉じた瞬間に控えの途中で止まらないように。2026-11-28 の見直し）
                    Hold(true);
                    // 宛先の候補に、送った相手をすぐ足す（送信済みが手元に読まれる前でも。2026-12-01）。宛先はここで取り出す（裏では、送信済みへの控えがメールを読んでいる）
                    var recipients = MailAddresses.Recipients(message);
                    var messageId = message.MessageId;
                    Task.Run(() => MailAddresses.Record(store, messageId, recipients));
                    window.Finish();
                    View.Notice("送りました（" + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture) + "）。送信済みへの控えなどを続けています…");
                    if (draft.ReplyFolder != null && same) SetLocal(account.Name, draft.ReplyFolder, new List<uint> { draft.ReplyUid }, draft.ReplyValidity, item => item.Answered = true, 0);
                    AfterSend(account, password, store, message, sent, draft, same, copy);
                }));
            });
        }

        /// <summary>送れたあとの残り（送信済みへの控え・返信済みの印・古い下書きを消す）。結果を上の段に知らせる。</summary>
        private void AfterSend(MailAccount account, string password, string store, MimeMessage message, string sent, MailDraft draft, bool same, string copy)
        {
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                var notes = new List<string>();
                var kept = !account.SaveSent;
                try
                {
                    if (account.SaveSent)
                    {
                        if (string.IsNullOrEmpty(sent)) notes.Add("送信済みのフォルダが分からず、控えを入れていません（設定の送信済みのフォルダを書く）");
                        else
                        {
                            bool failedLogin;
                            string why;
                            kept = MailClient.Append(account, password, sent, message, MessageFlags.Seen, out failedLogin, out why);
                            if (!kept) notes.Add("送信済みに控えを入れられませんでした（" + why + "）");
                        }
                    }
                    if (draft.ReplyFolder != null && same) MailClient.MarkAnswered(account, password, store, draft.ReplyFolder, draft.ReplyUid, draft.ReplyValidity);
                    if (draft.DraftFolder != null)
                    {
                        if (!same) notes.Add("元の下書きは別のアカウントのものなので、残しました");
                        else if (!kept) notes.Add("控えが無いので、元の下書きは残しました");
                        else
                        {
                            bool failedLogin;
                            string why;
                            if (!MailClient.Expunge(account, password, store, draft.DraftFolder, new List<uint> { draft.DraftUid }, draft.DraftValidity, out failedLogin, out why))
                                notes.Add("元の下書きを消せませんでした（" + why + "）。下書きに残っています");
                        }
                    }
                }
                catch (Exception ex)
                {
                    notes.Add("送ったあとの片付けで失敗しました（" + ex.Message + "）");
                }
                // 手元の控え: 送信済みに入った（か、入れない設定）なら消す。入れられなければ残して場所を知らせる
                if (copy != null)
                {
                    if (kept)
                    {
                        try
                        {
                            SafeFile.Delete(copy);
                        }
                        catch (Exception)
                        {
                        }
                    }
                    else notes.Add("送ったメールの控えを " + copy + " に残しました");
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var text = "送りました（" + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture) + "）" + (notes.Count > 0 ? "。" + string.Join("。", notes) : string.Empty);
                        if (notes.Count > 0) Notify(text);
                        else View.Notice(text);
                        if (draft.DraftFolder != null && same && kept && notes.Count == 0) RemoveLocal(account.Name, draft.DraftFolder, new List<uint> { draft.DraftUid }, draft.DraftValidity);
                    }
                    finally
                    {
                        Hold(false);   // 知らせで例外が出ても、アプリを終われるように戻す
                    }
                    if (View.IsVisible) AfterChange(account.Name);
                }));
            });
        }

        /// <summary>添付の中身のハッシュ（同じ中身のときだけ Message-ID を使い回す）。</summary>
        private static string Hash(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes));
        }

        /// <summary>送ったあとの片付けの途中の数（アプリ全体で1つ。画面ごとのメーラーが別々に数えると、片方が済んだだけで終われるように戻した。2026-11-28 のレビュー）。</summary>
        private static int _holding;

        /// <summary>
        /// 送ったあとの片付けの間、アプリを終わらせない（終わりは明示にして、片付けが全部済んだら元に戻し、窓が1つも無ければ終える）。
        /// </summary>
        private void Hold(bool on)
        {
            var application = Application.Current;
            if (application == null) return;
            _holding += on ? 1 : -1;
            if (_holding > 0)
            {
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                return;
            }
            _holding = 0;
            application.ShutdownMode = ShutdownMode.OnLastWindowClose;
            if (application.Windows.Count == 0) application.Shutdown();
        }

        /// <summary>知らせる（メーラーが見えていればその上の段に。本体の画面を閉じていて見えなければ、知らせの窓で）。</summary>
        private void Notify(string text)
        {
            if (View.IsVisible) View.Notice(text);
            else Tsuzuri.Views.Dialog.Show(text, "メール", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void SaveDraft(MailComposeView window)
        {
            string problem;
            var account = ComposeAccount(window, out problem);
            if (account == null)
            {
                window.Fail(problem);
                return;
            }
            var state = State(account.Name);
            var drafts = state != null ? state.FolderOf("drafts") : null;
            if (drafts == null)
            {
                window.Fail("下書きのフォルダが見つかりません（フォルダを押して読み直してから。無ければ設定の下書きのフォルダを書く）");
                return;
            }
            var message = Build(window, account, false, out problem);
            if (message == null)
            {
                window.Fail(problem);
                return;
            }
            var password = Password(account, true);
            if (password == null)
            {
                window.Fail("パスワードがありません");
                return;
            }
            var draft = window.Draft;
            var same = SameOrigin(draft, account);
            var store = _store;
            window.Busy("下書きに保存しています…");
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                var authFailed = false;
                string why;
                bool ok;
                string note = null;
                try
                {
                    ok = MailClient.Append(account, password, drafts, message, MessageFlags.Draft | MessageFlags.Seen, out authFailed, out why);
                }
                catch (Exception ex)
                {
                    ok = false;
                    why = ex.Message;
                }
                // 新しい下書きが入ってから、古い下書きを消す（同じアカウントのときだけ）
                if (ok && draft.DraftFolder != null)
                {
                    try
                    {
                        bool failedLogin;
                        string ignored;
                        if (!same) note = "元の下書きは別のアカウントのものなので、残しました";
                        else if (!MailClient.Expunge(account, password, store, draft.DraftFolder, new List<uint> { draft.DraftUid }, draft.DraftValidity, out failedLogin, out ignored))
                            note = "元の下書きを消せませんでした（" + ignored + "）。下書きが2つあります";
                    }
                    catch (Exception ex)
                    {
                        note = "元の下書きを消せませんでした（" + ex.Message + "）。下書きが2つあります";
                    }
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ok)
                    {
                        var text = "下書きに保存できませんでした: " + Problem(account, authFailed, why);
                        if (window.IsOpen) window.Fail(text);
                        else Notify(text);
                        return;
                    }
                    window.Finish();
                    View.Notice("下書きに保存しました" + (note != null ? "。" + note : string.Empty));
                    if (draft.DraftFolder != null && same && note == null) RemoveLocal(account.Name, draft.DraftFolder, new List<uint> { draft.DraftUid }, draft.DraftValidity);
                    AfterChange(account.Name);
                }));
            });
        }

        // ---------------------------------------------------------------
        // フォルダの「既読にする」・設定・パスワード
        // ---------------------------------------------------------------

        /// <summary>フォルダの「既読にする」: サーバーで未読を全部既読にし、終わったら数と一覧を直す。</summary>
        private void MarkAll(string account, string folder)
        {
            var key = Key(account, folder);
            if (_marking.Contains(key)) return;
            var target = Account(account);
            if (target == null || ReadOnlyAccount(target)) return;
            var password = Password(target, true);
            if (password == null) return;
            _marking.Add(key);
            Render();
            var store = _store;
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                var authFailed = false;
                string problem;
                int count;
                try
                {
                    count = MailClient.MarkAllSeen(target, password, store, folder, out authFailed, out problem);
                }
                catch (Exception ex)
                {
                    count = -1;
                    problem = ex.Message;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    _marking.Remove(key);
                    if (count < 0) View.Notice("既読にできませんでした: " + Problem(target, authFailed, problem));
                    else
                    {
                        var info = FolderInfo(account, folder);
                        if (info != null) info.Unread = 0;
                        MailFolderPage page;
                        if (_pages.TryGetValue(key, out page)) foreach (var item in page.Items) item.Seen = true;
                        // 探した結果・星付きの同じフォルダの行も既読に（2026-11-28 のレビュー）
                        if (_search != null) foreach (var hit in _search.Hits.Where(entry => entry.Account == account && entry.Folder == folder)) hit.Item.Seen = true;
                        foreach (var hit in Starred.Where(entry => entry.Account == account && entry.Folder == folder)) hit.Item.Seen = true;
                    }
                    Render();
                }));
            });
        }

        /// <summary>アドレス帳の窓を開く（2026-12-10。次に開く書く画面の宛先の候補から使う）。</summary>
        private void AddressBook()
        {
            var text = MailSettings.LoadAddressBook();
            if (text == null)
            {
                View.Notice("アドレス帳（mail-addresses.txt）を読めません。ほかのアプリで開いていれば閉じてください");
                return;
            }
            var window = new MailAddressBookWindow(text);
            var owner = Owner();
            if (owner != null) window.Owner = owner;
            window.ShowDialog();
        }

        /// <summary>設定の窓を開く（保存したら読み直す）。</summary>
        private void Setup()
        {
            string store;
            string problem;
            var accounts = MailSettings.LoadRaw(out store, out problem);
            if (accounts == null)
            {
                View.Notice(problem + "。mail.json を直すか消してください");
                return;
            }
            var window = new MailSettingsWindow(store, accounts);
            var owner = Owner();
            if (owner != null) window.Owner = owner;
            window.ShowDialog();
            if (!window.Saved) return;
            View.Notice(null);
            if (_busy)
            {
                // 読んでいる途中なら、終わってから読み直す（「最新にする」はやめたので、押してもらわない）
                _reloadSettings = true;
                View.Notice("保存しました。読んでいる途中なので、終わったら読み直します");
                return;
            }
            Refresh(true);
        }

        /// <summary>ごみ箱の「空にする」: 確かめてから、サーバーでごみ箱のメールを全部完全に消す。</summary>
        private void EmptyFolder(string account, string folder)
        {
            var target = Account(account);
            var info = FolderInfo(account, folder);
            if (target == null || info == null || info.Role != "trash" || ReadOnlyAccount(target)) return;
            var password = Password(target, true);
            if (password == null) return;
            // 先にサーバーで今のごみ箱のメールを数え（UID と UIDVALIDITY を控える）、その数で確かめ、控えたメールだけを消す
            // （確かめたあとに入ったメールまで消さないように。前の数は古いことがあった。2026-11-28 のレビュー）
            View.Notice("ごみ箱のメールを数えています…");
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                uint validity = 0;
                var authFailed = false;
                string problem;
                List<uint> uids;
                try
                {
                    uids = MailClient.ListUids(target, password, folder, out validity, out authFailed, out problem);
                }
                catch (Exception ex)
                {
                    uids = null;
                    problem = ex.Message;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    View.Notice(null);
                    if (uids == null)
                    {
                        View.Notice("ごみ箱を数えられませんでした: " + Problem(target, authFailed, problem));
                        return;
                    }
                    if (uids.Count == 0)
                    {
                        View.Notice("ごみ箱は空です");
                        return;
                    }
                    var answer = Tsuzuri.Views.Dialog.Show(Owner(), account + " のごみ箱のメール " + uids.Count + " 通を、全部完全に削除します（元に戻せません）。よろしいですか？",
                                                           "メール", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                    if (answer != MessageBoxResult.OK) return;
                    RemoveLocal(account, folder, uids, validity);
                    info.Unread = 0;
                    info.Count = Math.Max(0, info.Count - uids.Count);
                    Render();
                    Background(target, (secret, store) =>
                    {
                        bool failedLogin;
                        string why;
                        return MailClient.EmptyFolder(target, secret, store, folder, validity, uids, out failedLogin, out why) >= 0 ? null : Problem(target, failedLogin, why);
                    }, "ごみ箱を空にできませんでした");
                }));
            });
        }

        private Window Owner()
        {
            var owner = _owner();
            return owner != null && owner.IsVisible ? owner : null;
        }

        /// <summary>パスワードを尋ねて覚える。入れたら true。</summary>
        private bool AskPassword(MailAccount account)
        {
            var box = new PasswordBox { Margin = new Thickness(0, 10, 0, 6), MinWidth = 320, MinHeight = 30 };
            var ok = new Button { Content = "覚える", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
            var cancel = new Button { Content = "やめる", IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 16) };
            panel.Children.Add(new TextBlock { Text = account.Name + "（" + account.User + " / " + account.Host + "）のパスワード", TextWrapping = TextWrapping.Wrap, MaxWidth = 360 });
            panel.Children.Add(box);
            var note = DarkUi.Note("この Windows の利用者だけが読める形（DPAPI）で、exe の隣に覚えます");
            note.MaxWidth = 360;
            note.Margin = new Thickness(0, 0, 0, 12);
            panel.Children.Add(note);
            panel.Children.Add(buttons);
            var window = new Window
            {
                Title = "メールのパスワード",
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
            };
            DarkUi.Prepare(window);
            var owner = Owner();
            if (owner != null) window.Owner = owner;
            ok.Click += delegate { window.DialogResult = true; };
            window.Loaded += delegate { box.Focus(); };
            if (window.ShowDialog() != true || box.Password.Length == 0) return false;
            try
            {
                MailSettings.SavePassword(account, box.Password);
                return true;
            }
            catch (Exception ex)
            {
                View.Notice("パスワードを覚えられませんでした: " + ex.Message);
                return false;
            }
        }
    }
}
