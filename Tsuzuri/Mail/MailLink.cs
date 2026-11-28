using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Tsuzuri.Views;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// 自前のメーラーの画面とサーバーの間を取り持つ（2026-11-28。利用者の判断。SPEC 23章）。画面のスレッドで使い、サーバーとのやり取りは裏で（MailClient）。
    /// 最初の版は画面だけで、AI には渡さない（手元のファイルは AI も読める形で置く）。
    /// </summary>
    public sealed class MailLink
    {
        public readonly MailListView View = new MailListView();

        private readonly Func<Window> _owner;
        private List<MailAccount> _accounts;
        private string _store;
        private List<MailAccountState> _states = new List<MailAccountState>();
        /// <summary>開いているフォルダ（アカウントの名前 \u0001 フォルダ）。</summary>
        private readonly HashSet<string> _open = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, MailFolderPage> _pages = new Dictionary<string, MailFolderPage>(StringComparer.Ordinal);
        private readonly HashSet<string> _marking = new HashSet<string>(StringComparer.Ordinal);
        private string _bodyKey;
        private string _bodyText;
        private int _bodyRequest;
        private bool _busy;
        private bool _loaded;

        public MailLink(Func<Window> owner)
        {
            _owner = owner;
            View.RefreshRequested += () => Refresh(true);
            View.SetupRequested += Setup;
            View.PasswordRequested += name =>
            {
                var account = _accounts != null ? _accounts.FirstOrDefault(item => item.Name == name) : null;
                if (account != null && AskPassword(account)) Refresh(true);
            };
            View.FolderToggled += ToggleFolder;
            View.MailClicked += OpenMail;
            View.MoreRequested += (account, folder) =>
            {
                MailFolderPage page;
                if (!_pages.TryGetValue(Key(account, folder), out page)) return;
                page.Shown += MailListView.PageSize;
                Render();
            };
            View.MarkAllRequested += MarkAll;
        }

        private static string Key(string account, string folder)
        {
            return account + "\u0001" + folder;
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
                View.ShowSetup(problem);
                return;
            }
            // アカウントが変わった（mail.json を直した）なら、開いていたフォルダと本文を閉じる
            if (_accounts == null || _store != store || !accounts.Select(item => item.Name + "\u0001" + item.Host + "\u0001" + item.User).SequenceEqual(_accounts.Select(item => item.Name + "\u0001" + item.Host + "\u0001" + item.User)))
            {
                _open.Clear();
                _pages.Clear();
                _bodyKey = null;
                _states = accounts.Select(item => new MailAccountState { Account = item }).ToList();
            }
            _accounts = accounts;
            _store = store;
            _loaded = true;
            foreach (var account in accounts)
                if (MailSettings.Password(account) == null) AskPassword(account);
            Run(accounts, OpenFolders(null));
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

        /// <summary>裏でサーバーを読み、終わったら結果を入れ替えて出し直す（読んだアカウントの分だけ入れ替える）。</summary>
        private void Run(List<MailAccount> accounts, Dictionary<string, HashSet<string>> sync)
        {
            _busy = true;
            View.SetBusy(true);
            View.Notice(null);
            Render();
            var store = _store;
            var dispatcher = View.Dispatcher;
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
                    if (states == null)
                    {
                        View.Notice("メールを読めませんでした: " + failure);
                        Render();
                        return;
                    }
                    if (store != _store) return;   // その間に設定が変わった
                    foreach (var state in states)
                    {
                        if (state.AuthFailed) MailSettings.ForgetPassword(state.Account);
                        var at = _states.FindIndex(item => item.Account.Name == state.Account.Name);
                        // 読めなかったアカウントは、前に読めたフォルダを残す（つながらないだけで一覧が消えないように）
                        if (state.Problem != null && at >= 0 && state.Folders.Count == 0) state.Folders = _states[at].Folders;
                        if (at >= 0) _states[at] = state;
                    }
                    // 開いているフォルダは全部、手元の一覧から出し直す（読んでいる途中に開いたフォルダの「読んでいます」も、ここで外れる）
                    foreach (var key in _open.ToList())
                    {
                        var cut = key.IndexOf('\u0001');
                        LoadLocal(key.Substring(0, cut), key.Substring(cut + 1));
                    }
                    Render();
                }));
            });
        }

        /// <summary>開いたフォルダのメールを、手元の一覧から読む（出している数はそのまま）。</summary>
        private void LoadLocal(string account, string folder)
        {
            var item = _accounts != null ? _accounts.FirstOrDefault(entry => entry.Name == account) : null;
            if (item == null) return;
            MailFolderPage page;
            if (!_pages.TryGetValue(Key(account, folder), out page)) _pages[Key(account, folder)] = page = new MailFolderPage();
            page.Items = MailStore.Load(MailStore.FolderPath(_store, item, folder)).Messages;
            page.Loading = false;
        }

        private void Render()
        {
            View.Show(_states,
                      (account, folder) => _open.Contains(Key(account, folder)),
                      (account, folder) => { MailFolderPage page; return _pages.TryGetValue(Key(account, folder), out page) ? page : null; },
                      (account, folder) => _marking.Contains(Key(account, folder)),
                      _bodyKey, _bodyText);
        }

        /// <summary>フォルダの矢印: 閉じていれば開いて、まず手元の一覧を出し、サーバーに合わせる。開いていれば閉じる。</summary>
        private void ToggleFolder(string account, string folder)
        {
            var key = Key(account, folder);
            if (_open.Remove(key))
            {
                _pages.Remove(key);
                if (_bodyKey != null && _bodyKey.StartsWith(key + "\u0001", StringComparison.Ordinal)) _bodyKey = null;
                Render();
                return;
            }
            _open.Add(key);
            LoadLocal(account, folder);
            MailFolderPage page;
            if (_pages.TryGetValue(key, out page)) page.Loading = true;
            if (_busy)
            {
                Render();   // 読んでいる途中なら、手元の分だけ出す（次の「最新にする」で合わせる）
                return;
            }
            var target = _accounts.FirstOrDefault(item => item.Name == account);
            if (target == null) return;
            Run(new List<MailAccount> { target }, new Dictionary<string, HashSet<string>> { { account, new HashSet<string> { folder } } });
        }

        /// <summary>メールを押した: 本文を開く（開いていれば閉じる）。未読ならサーバーでも既読にする。</summary>
        private void OpenMail(string account, string folder, uint uid)
        {
            var key = MailListView.Key(account, folder, uid);
            var request = ++_bodyRequest;
            if (_bodyKey == key)
            {
                _bodyKey = null;
                Render();
                return;
            }
            var target = _accounts != null ? _accounts.FirstOrDefault(item => item.Name == account) : null;
            if (target == null) return;
            var password = MailSettings.Password(target);
            if (password == null && AskPassword(target)) password = MailSettings.Password(target);
            if (password == null) return;
            _bodyKey = key;
            _bodyText = "本文を読んでいます…";
            Render();
            var store = _store;
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                bool marked;
                bool authFailed;
                string problem;
                var text = MailClient.Read(target, password, store, folder, uid, out marked, out authFailed, out problem);
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (authFailed) MailSettings.ForgetPassword(target);
                    if (marked) MarkedSeen(account, folder, uid);
                    if (request != _bodyRequest || _bodyKey != key) return;   // その間に閉じた・別のメールを押した
                    _bodyText = text ?? "本文を読めませんでした（" + problem + "）。もう一度押すと閉じます";
                    Render();
                }));
            });
        }

        /// <summary>1通を既読にした: 出している一覧とフォルダの未読の数を直す。</summary>
        private void MarkedSeen(string account, string folder, uint uid)
        {
            MailFolderPage page;
            if (_pages.TryGetValue(Key(account, folder), out page))
                foreach (var item in page.Items)
                    if (item.Uid == uid) item.Seen = true;
            var info = FolderInfo(account, folder);
            if (info != null) info.Unread = Math.Max(0, info.Unread - 1);
            Render();
        }

        private MailFolderInfo FolderInfo(string account, string folder)
        {
            var state = _states.FirstOrDefault(item => item.Account.Name == account);
            return state != null ? state.Folders.FirstOrDefault(item => item.FullName == folder) : null;
        }

        /// <summary>フォルダの「既読にする」: サーバーで未読を全部既読にし、終わったら数と一覧を直す。</summary>
        private void MarkAll(string account, string folder)
        {
            var key = Key(account, folder);
            if (_marking.Contains(key)) return;
            var target = _accounts != null ? _accounts.FirstOrDefault(item => item.Name == account) : null;
            if (target == null) return;
            var password = MailSettings.Password(target);
            if (password == null) return;
            _marking.Add(key);
            Render();
            var store = _store;
            var dispatcher = View.Dispatcher;
            Task.Run(() =>
            {
                bool authFailed;
                string problem;
                var count = MailClient.MarkAllSeen(target, password, store, folder, out authFailed, out problem);
                dispatcher.BeginInvoke(new Action(() =>
                {
                    _marking.Remove(key);
                    if (authFailed) MailSettings.ForgetPassword(target);
                    if (count < 0) View.Notice("既読にできませんでした: " + problem);
                    else
                    {
                        var info = FolderInfo(account, folder);
                        if (info != null) info.Unread = 0;
                        MailFolderPage page;
                        if (_pages.TryGetValue(key, out page)) foreach (var item in page.Items) item.Seen = true;
                    }
                    Render();
                }));
            });
        }

        /// <summary>mail.json のひな形を作ってメモ帳で開く。</summary>
        private void Setup()
        {
            try
            {
                MailSettings.WriteTemplate();
                Process.Start(new ProcessStartInfo("notepad.exe", "\"" + MailSettings.StorePath + "\"") { UseShellExecute = true });
                View.Notice("mail.json を書いて保存したら、「最新にする」を押してください");
            }
            catch (Exception ex)
            {
                View.Notice("mail.json を作れませんでした: " + ex.Message);
            }
        }

        /// <summary>パスワードを尋ねて覚える。入れたら true。</summary>
        private bool AskPassword(MailAccount account)
        {
            var box = new PasswordBox { Margin = new Thickness(0, 8, 0, 12), MinWidth = 280 };
            var ok = new Button { Content = "覚える", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "やめる", IsCancel = true, MinWidth = 80 };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = account.Name + "（" + account.User + " / " + account.Host + "）のパスワード", TextWrapping = TextWrapping.Wrap, MaxWidth = 360 });
            panel.Children.Add(box);
            panel.Children.Add(new TextBlock { Text = "この Windows の利用者だけが読める形（DPAPI）で、exe の隣に覚えます", TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 12) });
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
            var owner = _owner();
            if (owner != null && owner.IsVisible) window.Owner = owner;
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
