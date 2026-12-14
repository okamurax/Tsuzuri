using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Mail;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 自前のメーラーの設定の窓（2026-11-28。利用者の希望。前は mail.json をメモ帳で書くしかなかった）。
    /// 見た目は本体と同じ紺（DarkUi）で、VS Code の設定のように、項目ごとに名前・説明・入力欄を縦に並べ、区分（アカウント・差出人・受け取り・送り・特別なフォルダ・手元）に見出しを付ける。
    /// 左にアカウントの一覧（足す）、右に選んだアカウントの項目と「このアカウントを消す」、下に「やめる」「保存」。
    /// 「保存」で mail.json に書く（空の項目は書かず、既定の値に任せる）。パスワードは入れたときだけ、DPAPI で暗号にして置き直す。
    /// </summary>
    public sealed class MailSettingsWindow : Window
    {
        private readonly List<Dictionary<string, object>> _accounts;
        private readonly Dictionary<Dictionary<string, object>, string> _passwords = new Dictionary<Dictionary<string, object>, string>();
        private readonly ListBox _list = new ListBox();
        private readonly TextBox _store = new TextBox();
        private readonly Dictionary<string, Control> _fields = new Dictionary<string, Control>();
        /// <summary>PST のアカウントの項目（名前・ファイル・AI に渡す。2026-12-10）。</summary>
        private readonly Dictionary<string, Control> _pstFields = new Dictionary<string, Control>();
        /// <summary>今作っている項目の入れ先（BuildForm の間だけ替える）。</summary>
        private Dictionary<string, Control> _building;
        private StackPanel _buildingPart;
        private readonly PasswordBox _password = new PasswordBox();
        private readonly StackPanel _form = new StackPanel { Margin = new Thickness(24, 4, 24, 20), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
        private Dictionary<string, object> _current;
        /// <summary>一覧を作り直している間（選びが変わったことにしない）。</summary>
        private bool _quiet;

        /// <summary>保存した（呼んだ側が読み直す）。</summary>
        public bool Saved { get; private set; }

        public MailSettingsWindow(string store, List<Dictionary<string, object>> accounts)
        {
            _accounts = accounts.Select(item => new Dictionary<string, object>(item)).ToList();
            Title = "メールの設定";
            Width = 820;
            Height = 640;
            MinWidth = 640;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            // タスクバーにボタンを出さない（ほかの尋ねる窓と同じ。2026-11-29。利用者の指摘。ボタンを出すと、隠している画面のボタンまでタスクバーに並んだ）
            ShowInTaskbar = false;
            DarkUi.Prepare(this);

            // 下: やめる・保存
            var save = new Button { Content = "保存", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
            var cancel = new Button { Content = "やめる", IsCancel = true };
            save.Click += delegate { Save(); };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            var foot = new Border
            {
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(14, 8, 14, 8),
                Child = buttons,
            };
            DockPanel.SetDock(foot, Dock.Bottom);

            // 左: アカウントの一覧と「＋ アカウントを足す」
            var add = new TextBlock { Text = "＋ アカウントを足す", Foreground = DarkUi.Res("AccentText"), Cursor = Cursors.Hand, Margin = new Thickness(14, 8, 8, 12) };
            add.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                Commit();
                var account = new Dictionary<string, object> { { "name", "新しいアカウント" }, { "security", "ssl" } };
                _accounts.Add(account);
                _current = account;
                Fill();
                Show(account);
                ((TextBox)_fields["name"]).Focus();
                ((TextBox)_fields["name"]).SelectAll();
            };
            // PST ファイル（Outlook のデータファイル）を見るだけのアカウントを足す（2026-12-10。利用者の希望）
            var addPst = new TextBlock { Text = "＋ PST ファイルを足す", Foreground = DarkUi.Res("AccentText"), Cursor = Cursors.Hand, Margin = new Thickness(14, 0, 8, 12), ToolTip = "Outlook のデータファイル（.pst・.ost）を、見るだけのアカウントとして並べる" };
            addPst.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                Commit();
                var path = PickPst(null);
                if (path == null) return;
                var account = new Dictionary<string, object> { { "name", UniqueName(System.IO.Path.GetFileNameWithoutExtension(path)) }, { "pst", path } };
                _accounts.Add(account);
                _current = account;
                Fill();
                Show(account);
            };
            _list.BorderThickness = new Thickness(0);
            _list.Background = Brushes.Transparent;
            _list.Padding = new Thickness(6, 0, 6, 0);
            var leftHead = new TextBlock { Text = "アカウント", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("SidebarHeaderText"), Margin = new Thickness(16, 12, 8, 6) };
            var left = new DockPanel();
            DockPanel.SetDock(leftHead, Dock.Top);
            DockPanel.SetDock(addPst, Dock.Bottom);
            DockPanel.SetDock(add, Dock.Bottom);
            left.Children.Add(leftHead);
            left.Children.Add(addPst);
            left.Children.Add(add);
            left.Children.Add(_list);
            var sidebar = new Border
            {
                Width = 196,
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 1, 0),
                Child = left,
            };
            DockPanel.SetDock(sidebar, Dock.Left);

            BuildForm();
            var scroll = new ScrollViewer { Content = _form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Background = DarkUi.Res("PageBackground") };

            var root = new DockPanel();
            root.Children.Add(foot);
            root.Children.Add(sidebar);
            root.Children.Add(scroll);
            Content = root;

            _list.SelectionChanged += delegate
            {
                if (_quiet) return;
                Commit();
                _current = _list.SelectedIndex >= 0 && _list.SelectedIndex < _accounts.Count ? _accounts[_list.SelectedIndex] : null;
                Show(_current);
            };
            _current = _accounts.Count > 0 ? _accounts[0] : null;
            _store.Text = store ?? string.Empty;
            Fill();
            Show(_current);
        }

        // ---------------------------------------------------------------
        // 項目
        // ---------------------------------------------------------------

        private StackPanel _accountPart;
        private TextBlock _empty;

        private void BuildForm()
        {
            _empty = new TextBlock { Text = "左の「＋ アカウントを足す」で、メールのアカウントを足してください（Outlook の PST ファイルを見るだけなら「＋ PST ファイルを足す」）。", Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(0, 24, 0, 0), TextWrapping = TextWrapping.Wrap };
            _form.Children.Add(_empty);
            _accountPart = new StackPanel();
            _form.Children.Add(_accountPart);
            _pstPart = new StackPanel();
            _form.Children.Add(_pstPart);
            _building = _fields;
            _buildingPart = _accountPart;

            // アカウントの名前（一覧の見出し）と差出人の名前（送るメールに出る）は別の項目（2026-11-29。利用者の指摘。前は両方「名前」で、別に付けられると分からなかった）
            Section("アカウント");
            Field("name", "アカウントの名前", "左の一覧とメーラーのフォルダの一覧の見出しに出す名前。送るメールには出ない。空ならユーザー", new TextBox());

            Field("ai", "AI に渡す", "入れると、このアカウントのメールを AI の会話（セッションの切り替え）の Claude が探す・読む・添付を保存する・下書きに保存する（送る・消す・移すはしない）。中身は Claude（クラウド）に渡るので、会社の決まりは確かめる", new CheckBox { Content = "渡す" });

            Section("差出人");
            Field("displayName", "差出人の名前", "送るメールの差出人に出す名前（アカウントの名前とは別）。空なら名前を付けずアドレスだけ", new TextBox());
            Field("address", "差出人のアドレス", "空ならユーザー", new TextBox());
            Field("signature", "署名", "書くときに本文の下に付ける", new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

            Section("受け取り（IMAP）");
            Field("host", "受信サーバー", "例: mail.example.com", new TextBox());
            Pair(Field("port", "ポート", "993（SSL）・143（STARTTLS）。空なら暗号に合わせる", new TextBox(), false),
                 Field("security", "暗号", "ふつうは ssl", Choice("ssl", "starttls", "auto"), false));
            Field("user", "ユーザー", "ログインの名前（たいていメールアドレス）", new TextBox());
            Field("password", "パスワード", "入れたときだけ置き直す（空なら今のまま）。この Windows の利用者だけが読める形で、exe の隣に置く", _password);
            Field("root", "フォルダの根", "フォルダが全部「INBOX.送信済み」のように受信トレイの下にあるサーバーでは INBOX と書く", new TextBox());

            Section("送り（SMTP）");
            Field("smtpHost", "送信サーバー", "空なら受信サーバーと同じ", new TextBox());
            Pair(Field("smtpPort", "ポート", "465（SSL）・587（STARTTLS）。空なら暗号に合わせる", new TextBox(), false),
                 Field("smtpSecurity", "暗号", "空ならポートに合わせる", Choice("", "ssl", "starttls"), false));
            Field("saveSent", "送ったメールを送信済みに入れる", "サーバーが自分で入れる（Gmail など）なら外す", new CheckBox { Content = "入れる" });

            Section("特別なフォルダ");
            _accountPart.Children.Add(DarkUi.Note("空なら、サーバーの印か、よくある名前（Sent・Trash・送信済み など）から探す。違うフォルダが選ばれたら、フォルダの名前（INBOX.Sent など）を書く"));
            Pair(Field("drafts", "下書き", null, new TextBox(), false), Field("sent", "送信済み", null, new TextBox(), false));
            Pair(Field("trash", "ごみ箱", null, new TextBox(), false), Field("junk", "迷惑メール", null, new TextBox(), false));

            _accountPart.Children.Add(RemoveLink("このアカウントを設定から消しますか？（サーバーのメールは消えない）"));

            // PST のアカウント（見るだけ）
            _building = _pstFields;
            _buildingPart = _pstPart;
            Section("PST ファイル（見るだけ）");
            _pstPart.Children.Add(DarkUi.Note("Outlook のデータファイル（.pst・.ost）のフォルダとメールを、ほかのアカウントと同じように並べて見る。送る・消す・移す・既読にするなどはできない（ファイルには書かない）。返信・転送は、送れるアカウントで書く"));
            Field("name", "アカウントの名前", "メーラーのフォルダの一覧の見出しに出す名前", new TextBox());
            var file = new TextBox();
            var browse = new Button { Content = "選ぶ…", Margin = new Thickness(8, 5, 0, 0), Padding = new Thickness(12, 0, 12, 0), Height = FieldHeight, VerticalAlignment = VerticalAlignment.Top };
            browse.Click += delegate
            {
                var path = PickPst(file.Text.Trim());
                if (path != null) file.Text = path;
            };
            var filePanel = (StackPanel)Field("pst", "PST ファイル", "Outlook で開いていると読めないことがある（そのときは Outlook を閉じてから読み直す）", file, false);
            var row = new DockPanel();
            filePanel.Children.Remove(file);
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            row.Children.Add(file);
            filePanel.Children.Add(row);
            _pstPart.Children.Add(filePanel);
            Field("ai", "AI に渡す", "入れると、この PST のメールを AI の会話（セッションの切り替え）の Claude が探す・読む・添付を保存する（下書きに保存はできない）。中身は Claude（クラウド）に渡るので、会社の決まりは確かめる", new CheckBox { Content = "渡す" });
            _pstPart.Children.Add(RemoveLink("この PST ファイルを設定から外しますか？（ファイルは消えない）"));
            _building = null;
            _buildingPart = null;

            // 全体（アカウントに依らない）
            var whole = new StackPanel();
            whole.Children.Add(SectionHeader("手元"));
            whole.Children.Add(new TextBlock { Text = "貯める場所", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) });
            whole.Children.Add(DarkUi.Note("メールを手元に貯めるフォルダ。空なら " + MailSettings.DefaultStore + "（同期の外）"));
            _store.Margin = new Thickness(0, 5, 0, 0);
            _store.Height = FieldHeight;
            _store.Padding = SingleLinePadding;
            whole.Children.Add(_store);
            _form.Children.Add(whole);
        }

        /// <summary>1行の入力欄・コンボボックスの高さ（どれも同じにする）。</summary>
        private const double FieldHeight = 30;

        /// <summary>
        /// 高さを決めた1行の入力欄の中の余白（2026-12-14。利用者の指摘: 字の上が切れて潰れて見えた。入力欄の見た目の余白（上下 5）と枠を高さ 30 から引くと、
        /// 字に 18 しか残らず、日本語の字の行の高さに足りなかった）。上下を 2 にして字に 24 を残す。
        /// </summary>
        private static readonly Thickness SingleLinePadding = new Thickness(6, 2, 6, 2);

        private StackPanel _pstPart;

        private void Section(string title)
        {
            var header = SectionHeader(title);
            if (_buildingPart.Children.Count == 0) header.Margin = new Thickness(0, 14, 0, 0);   // いちばん上は詰める
            _buildingPart.Children.Add(header);
        }

        private TextBlock RemoveLink(string question)
        {
            var remove = new TextBlock { Text = _building == _pstFields ? "この PST ファイルを外す" : "このアカウントを消す", Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0x6B, 0x6B)), Cursor = Cursors.Hand, Margin = new Thickness(0, 20, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            remove.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                if (_current == null) return;
                if (Dialog.Show(this, question, "メールの設定", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                _accounts.Remove(_current);
                _passwords.Remove(_current);
                _current = _accounts.Count > 0 ? _accounts[0] : null;
                Fill();
                Show(_current);
            };
            return remove;
        }

        /// <summary>PST ファイルを選ぶ（やめたら null）。</summary>
        private string PickPst(string initial)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "PST ファイルを選ぶ",
                Filter = "Outlook のデータファイル (*.pst;*.ost)|*.pst;*.ost|すべてのファイル (*.*)|*.*",
                CheckFileExists = true,
            };
            try
            {
                if (!string.IsNullOrEmpty(initial) && System.IO.File.Exists(initial)) dialog.InitialDirectory = System.IO.Path.GetDirectoryName(initial);
            }
            catch (Exception)
            {
            }
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        }

        /// <summary>ほかのアカウントと重ならない名前（重なれば「 (2)」を足す）。</summary>
        private string UniqueName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "PST";
            var unique = name;
            for (var n = 2; _accounts.Any(account => string.Equals(Text(account, "name"), unique, StringComparison.OrdinalIgnoreCase)); n++) unique = name + " (" + n + ")";
            return unique;
        }

        private static bool IsPst(Dictionary<string, object> account)
        {
            return account != null && account.ContainsKey("pst");
        }

        /// <summary>区分の見出し（VS Code の設定のように、少し大きい字だけで区切る。線は引かない）。</summary>
        private static TextBlock SectionHeader(string title)
        {
            return new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("TextPrimary"), Margin = new Thickness(0, 26, 0, 0) };
        }

        /// <summary>項目（名前・説明・入力欄を縦に）。add なら右の欄にそのまま足す（false なら Pair で横に並べる）。</summary>
        private FrameworkElement Field(string key, string label, string note, Control field, bool add = true)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrEmpty(note)) panel.Children.Add(DarkUi.Note(note));
            field.Margin = new Thickness(0, 5, 0, 0);
            // 1行の入力欄とコンボボックスは同じ高さにする（2026-11-29。利用者の指摘。入力欄は中の余白と字で高くなり、横に並べた暗号の欄と高さが違った）。署名のような複数行の欄だけ伸ばす
            var box = field as TextBox;
            if (box != null && box.AcceptsReturn) field.MinHeight = 72;
            else if (!(field is CheckBox))
            {
                field.Height = FieldHeight;
                field.VerticalContentAlignment = VerticalAlignment.Center;
                if (field is TextBox || field is PasswordBox) field.Padding = SingleLinePadding;
            }
            panel.Children.Add(field);
            if (key != "password") _building[key] = field;
            if (key == "name" || key == "user")
                field.LostFocus += delegate
                {
                    Commit();
                    Fill();
                };
            if (add) _buildingPart.Children.Add(panel);
            return panel;
        }

        /// <summary>
        /// 二つの項目を横に並べる（ポートと暗号など）。名前・説明・入力欄をそれぞれ同じ行に置き直し、片方の説明が折り返しても入力欄の高さがそろうようにする（2026-11-29。利用者の指摘。前は項目ごとに縦に積んでいて、説明の長いほうだけ入力欄が下にずれた）。
        /// </summary>
        private void Pair(FrameworkElement first, FrameworkElement second)
        {
            var grid = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (var row = 0; row < 3; row++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var column = 0;
            foreach (var part in new[] { (StackPanel)first, (StackPanel)second })
            {
                var children = part.Children.Cast<UIElement>().ToList();
                part.Children.Clear();
                // 名前は1行目、入力欄は3行目、その間（説明）は2行目
                for (var i = 0; i < children.Count; i++)
                {
                    var row = i == 0 ? 0 : i == children.Count - 1 ? 2 : 1;
                    Grid.SetRow(children[i], row);
                    Grid.SetColumn(children[i], column);
                    if (row == 2) ((FrameworkElement)children[i]).VerticalAlignment = VerticalAlignment.Top;
                    grid.Children.Add(children[i]);
                }
                column = 2;
            }
            _buildingPart.Children.Add(grid);
        }

        private static ComboBox Choice(params string[] items)
        {
            var combo = new ComboBox();
            foreach (var item in items) combo.Items.Add(item);
            return combo;
        }

        // ---------------------------------------------------------------
        // 出す・書き戻す・保存
        // ---------------------------------------------------------------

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
            _accountPart.Visibility = account != null && !IsPst(account) ? Visibility.Visible : Visibility.Collapsed;
            _pstPart.Visibility = IsPst(account) ? Visibility.Visible : Visibility.Collapsed;
            _empty.Visibility = account != null ? Visibility.Collapsed : Visibility.Visible;
            _password.Password = account != null && _passwords.ContainsKey(account) ? _passwords[account] : string.Empty;
            foreach (var pair in Fields(account))
            {
                var value = account != null ? Text(account, pair.Key) : string.Empty;
                var box = pair.Value as TextBox;
                if (box != null) box.Text = value;
                var combo = pair.Value as ComboBox;
                if (combo != null) combo.SelectedItem = combo.Items.Contains(value) ? value : pair.Key == "security" ? "ssl" : string.Empty;
                var check = pair.Value as CheckBox;
                if (check != null)
                {
                    // 送信済みに入れるは既定で入れる、AI に渡すは既定で渡さない
                    object raw;
                    var fallback = pair.Key != "ai";
                    check.IsChecked = account == null ? fallback : account.TryGetValue(pair.Key, out raw) && raw is bool ? (bool)raw : fallback;
                }
            }
        }

        /// <summary>右の項目を、選んでいるアカウントに書き戻す。</summary>
        private void Commit()
        {
            if (_current == null) return;
            var pst = IsPst(_current);
            foreach (var pair in Fields(_current))
            {
                var box = pair.Value as TextBox;
                var combo = pair.Value as ComboBox;
                var check = pair.Value as CheckBox;
                if (check != null)
                {
                    // 既定と同じなら書かない（送信済みに入れるは既定で入れる、AI に渡すは既定で渡さない）
                    var on = check.IsChecked == true;
                    if (on == (pair.Key != "ai")) _current.Remove(pair.Key);
                    else _current[pair.Key] = on;
                    continue;
                }
                var text = box != null ? box.Text.Trim() : combo != null ? Convert.ToString(combo.SelectedItem ?? string.Empty) : string.Empty;
                if (pair.Key == "signature" && box != null) text = box.Text.Replace("\r\n", "\n").TrimEnd();
                if (text.Length == 0)
                {
                    if (pst && pair.Key == "pst") _current["pst"] = string.Empty;   // 空でも PST のアカウントのまま（保存のときに尋ねる）
                    else _current.Remove(pair.Key);
                    continue;
                }
                int number;
                if ((pair.Key == "port" || pair.Key == "smtpPort") && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) _current[pair.Key] = number;
                else _current[pair.Key] = text;
            }
            if (!pst && _password.Password.Length > 0) _passwords[_current] = _password.Password;
        }

        /// <summary>そのアカウントの項目（PST か IMAP か）。</summary>
        private Dictionary<string, Control> Fields(Dictionary<string, object> account)
        {
            return IsPst(account) ? _pstFields : _fields;
        }

        private void Save()
        {
            Commit();
            foreach (var account in _accounts)
            {
                if (IsPst(account))
                {
                    if (Text(account, "pst").Length == 0)
                    {
                        Dialog.Show(this, "「" + (Text(account, "name").Length > 0 ? Text(account, "name") : "（名前なし）") + "」の PST ファイルを選んでください", "メールの設定", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    if (Text(account, "name").Length == 0) account["name"] = UniqueName(System.IO.Path.GetFileNameWithoutExtension(Text(account, "pst")));
                    continue;
                }
                if (Text(account, "host").Length == 0 || Text(account, "user").Length == 0)
                {
                    Dialog.Show(this, "「" + (Text(account, "name").Length > 0 ? Text(account, "name") : "（名前なし）") + "」の受信サーバーとユーザーを入れてください", "メールの設定", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            var names = _accounts.Select(account => Text(account, "name").Length > 0 ? Text(account, "name") : Text(account, "user")).ToList();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            {
                Dialog.Show(this, "名前の同じアカウントがあります。名前を変えてください", "メールの設定", MessageBoxButton.OK, MessageBoxImage.Warning);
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
                Dialog.Show(this, "保存できませんでした: " + ex.Message, "メールの設定", MessageBoxButton.OK, MessageBoxImage.Error);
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
