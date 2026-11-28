using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Tsuzuri.Mail;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 自前のメーラーの設定の窓（2026-11-28。利用者の希望。前は mail.json をメモ帳で書くしかなかった）。
    /// 左にアカウントの一覧（足す・消す）、右に選んだアカウントの項目（つなぐ先・ユーザー・パスワード・フォルダの根・送る先・差出人・署名・特別なフォルダの名前）。
    /// 「保存」で mail.json に書く（空の項目は書かず、既定の値に任せる）。パスワードは入れたときだけ、DPAPI で暗号にして置き直す。
    /// </summary>
    public sealed class MailSettingsWindow : Window
    {
        private readonly List<Dictionary<string, object>> _accounts;
        private readonly Dictionary<Dictionary<string, object>, string> _passwords = new Dictionary<Dictionary<string, object>, string>();
        private readonly ListBox _list = new ListBox { MinWidth = 180 };
        private readonly TextBox _store = new TextBox();
        private readonly Dictionary<string, Control> _fields = new Dictionary<string, Control>();
        private readonly PasswordBox _password = new PasswordBox();
        private readonly StackPanel _form = new StackPanel();
        private Dictionary<string, object> _current;
        /// <summary>一覧を作り直している間（選びが変わったことにしない）。</summary>
        private bool _quiet;

        /// <summary>保存した（呼んだ側が読み直す）。</summary>
        public bool Saved { get; private set; }

        private static readonly string[][] Rows =
        {
            new[] { "name", "名前", "見出しに出す名前（書かなければユーザー）" },
            new[] { "host", "受信サーバー（IMAP）", "例: mail.example.com" },
            new[] { "port", "ポート", "993（SSL）か 143（STARTTLS）。空なら暗号に合わせる" },
            new[] { "security", "暗号", "" },
            new[] { "user", "ユーザー", "ログインの名前（たいていメールアドレス）" },
            new[] { "password", "パスワード", "入れたときだけ置き直す（空なら今のまま）" },
            new[] { "root", "フォルダの根", "フォルダが全部「INBOX.送信済み」のように受信トレイの下にあるサーバーでは INBOX と書く" },
            new[] { "smtpHost", "送信サーバー（SMTP）", "空なら受信サーバーと同じ" },
            new[] { "smtpPort", "送信のポート", "465（SSL）か 587（STARTTLS）。空なら暗号に合わせる" },
            new[] { "smtpSecurity", "送信の暗号", "" },
            new[] { "displayName", "差出人の名前", "送ったメールの差出人に出す名前" },
            new[] { "address", "差出人のアドレス", "空ならユーザー" },
            new[] { "signature", "署名", "書くときに本文の下に付ける" },
            new[] { "saveSent", "送信済みに入れる", "サーバーが自分で入れる（Gmail など）なら外す" },
            new[] { "drafts", "下書きのフォルダ", "空なら探す（サーバーの印か、よくある名前）" },
            new[] { "sent", "送信済みのフォルダ", "空なら探す" },
            new[] { "trash", "ごみ箱のフォルダ", "空なら探す" },
            new[] { "junk", "迷惑メールのフォルダ", "空なら探す" },
        };

        public MailSettingsWindow(string store, List<Dictionary<string, object>> accounts)
        {
            _accounts = accounts.Select(item => new Dictionary<string, object>(item)).ToList();
            Title = "メールの設定";
            Width = 760;
            Height = 680;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new DockPanel { Margin = new Thickness(12) };

            var storeRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var storeLabel = new TextBlock { Text = "貯める場所", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), Width = 140 };
            DockPanel.SetDock(storeLabel, Dock.Left);
            storeRow.Children.Add(storeLabel);
            _store.Text = store ?? string.Empty;
            _store.ToolTip = "メールを手元に貯めるフォルダ。空なら " + MailSettings.DefaultStore + "（同期の外）";
            storeRow.Children.Add(_store);
            DockPanel.SetDock(storeRow, Dock.Top);
            root.Children.Add(storeRow);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var save = new Button { Content = "保存", IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(8, 3, 8, 3) };
            var cancel = new Button { Content = "やめる", IsCancel = true, MinWidth = 90, Padding = new Thickness(8, 3, 8, 3) };
            save.Click += delegate { Save(); };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);

            var left = new DockPanel { Margin = new Thickness(0, 0, 12, 0) };
            var listButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var add = new Button { Content = "足す", MinWidth = 60, Margin = new Thickness(0, 0, 6, 0) };
            var remove = new Button { Content = "消す", MinWidth = 60 };
            add.Click += delegate
            {
                Commit();
                var account = new Dictionary<string, object> { { "name", "新しいアカウント" }, { "security", "ssl" } };
                _accounts.Add(account);
                _current = account;
                Fill();
                Show(account);
            };
            remove.Click += delegate
            {
                if (_current == null) return;
                if (MessageBox.Show(this, "このアカウントを設定から消しますか？（サーバーのメールは消えない）", "メールの設定", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                _accounts.Remove(_current);
                _passwords.Remove(_current);
                _current = _accounts.Count > 0 ? _accounts[0] : null;
                Fill();
                Show(_current);
            };
            listButtons.Children.Add(add);
            listButtons.Children.Add(remove);
            DockPanel.SetDock(listButtons, Dock.Bottom);
            left.Children.Add(listButtons);
            left.Children.Add(_list);
            DockPanel.SetDock(left, Dock.Left);
            root.Children.Add(left);

            BuildForm();
            root.Children.Add(new ScrollViewer { Content = _form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = root;

            _list.SelectionChanged += delegate
            {
                if (_quiet) return;
                Commit();
                _current = _list.SelectedIndex >= 0 && _list.SelectedIndex < _accounts.Count ? _accounts[_list.SelectedIndex] : null;
                Show(_current);
            };
            _current = _accounts.Count > 0 ? _accounts[0] : null;
            Fill();
            Show(_current);
        }

        private void BuildForm()
        {
            foreach (var row in Rows)
            {
                var key = row[0];
                var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var label = new TextBlock { Text = row[1], Width = 140, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 10, 0), ToolTip = row[2] };
                DockPanel.SetDock(label, Dock.Left);
                line.Children.Add(label);
                Control field;
                if (key == "password") field = _password;
                else if (key == "security" || key == "smtpSecurity")
                {
                    var combo = new ComboBox();
                    foreach (var choice in key == "security" ? new[] { "ssl", "starttls", "auto" } : new[] { "", "ssl", "starttls" }) combo.Items.Add(choice);
                    field = combo;
                }
                else if (key == "saveSent") field = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
                else if (key == "signature") field = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                else field = new TextBox();
                field.ToolTip = row[2];
                if (key != "password") _fields[key] = field;
                if (key == "name" || key == "user")
                    field.LostFocus += delegate
                    {
                        Commit();
                        Fill();
                    };
                line.Children.Add(field);
                _form.Children.Add(line);
                if (key == "root" || key == "saveSent")
                    _form.Children.Add(new TextBlock { Text = row[2], Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(150, 0, 0, 6) });
            }
        }

        /// <summary>左の一覧を作り直す（名前か、無ければユーザー）。</summary>
        private void Fill()
        {
            _quiet = true;
            try
            {
                var index = _current != null ? _accounts.IndexOf(_current) : -1;
                _list.Items.Clear();
                foreach (var account in _accounts)
                {
                    var name = Text(account, "name");
                    _list.Items.Add(name.Length > 0 ? name : Text(account, "user").Length > 0 ? Text(account, "user") : "（名前なし）");
                }
                _list.SelectedIndex = index;
            }
            finally
            {
                _quiet = false;
            }
        }

        private void Show(Dictionary<string, object> account)
        {
            _form.IsEnabled = account != null;
            _password.Password = account != null && _passwords.ContainsKey(account) ? _passwords[account] : string.Empty;
            foreach (var pair in _fields)
            {
                var value = account != null ? Text(account, pair.Key) : string.Empty;
                var box = pair.Value as TextBox;
                if (box != null) box.Text = value;
                var combo = pair.Value as ComboBox;
                if (combo != null) combo.SelectedItem = combo.Items.Contains(value) ? value : pair.Key == "security" ? "ssl" : string.Empty;
                var check = pair.Value as CheckBox;
                if (check != null)
                {
                    object raw;
                    check.IsChecked = account == null || !account.TryGetValue("saveSent", out raw) || !(raw is bool) || (bool)raw;
                }
            }
        }

        /// <summary>右の項目を、選んでいるアカウントに書き戻す。</summary>
        private void Commit()
        {
            if (_current == null) return;
            foreach (var pair in _fields)
            {
                var box = pair.Value as TextBox;
                var combo = pair.Value as ComboBox;
                var check = pair.Value as CheckBox;
                if (check != null)
                {
                    if (check.IsChecked == true) _current.Remove(pair.Key);
                    else _current[pair.Key] = false;
                    continue;
                }
                var text = box != null ? box.Text.Trim() : combo != null ? Convert.ToString(combo.SelectedItem ?? string.Empty) : string.Empty;
                if (pair.Key == "signature" && box != null) text = box.Text.Replace("\r\n", "\n").TrimEnd();
                if (text.Length == 0)
                {
                    _current.Remove(pair.Key);
                    continue;
                }
                int number;
                if ((pair.Key == "port" || pair.Key == "smtpPort") && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) _current[pair.Key] = number;
                else _current[pair.Key] = text;
            }
            if (_password.Password.Length > 0) _passwords[_current] = _password.Password;
        }

        private void Save()
        {
            Commit();
            foreach (var account in _accounts)
            {
                if (Text(account, "host").Length == 0 || Text(account, "user").Length == 0)
                {
                    MessageBox.Show(this, "「" + (Text(account, "name").Length > 0 ? Text(account, "name") : "（名前なし）") + "」の受信サーバーとユーザーを入れてください", "メールの設定", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            var names = _accounts.Select(account => Text(account, "name").Length > 0 ? Text(account, "name") : Text(account, "user")).ToList();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            {
                MessageBox.Show(this, "名前の同じアカウントがあります。名前を変えてください", "メールの設定", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                MailSettings.SaveRaw(_store.Text.Trim(), _accounts);
                foreach (var pair in _passwords)
                {
                    var account = new MailAccount { Name = Text(pair.Key, "name").Length > 0 ? Text(pair.Key, "name") : Text(pair.Key, "user"), Host = Text(pair.Key, "host"), User = Text(pair.Key, "user") };
                    MailSettings.SavePassword(account, pair.Value);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "保存できませんでした: " + ex.Message, "メールの設定", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            Saved = true;
            DialogResult = true;
        }

        private static string Text(Dictionary<string, object> account, string key)
        {
            object value;
            return account.TryGetValue(key, out value) && value != null ? Convert.ToString(value, CultureInfo.InvariantCulture).Trim() : string.Empty;
        }
    }
}
