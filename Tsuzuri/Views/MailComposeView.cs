using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MimeKit;
using Tsuzuri.Mail;

namespace Tsuzuri.Views
{
    /// <summary>書きかけのメール（新規・返信・転送・下書きの編集で、書く画面に入れる初めの中身と、元のメールの情報）。</summary>
    public sealed class MailDraft
    {
        public string Account;
        /// <summary>中身を引き継いだ元のメールのアカウント（PST のメールへの返信では Account は送れるアカウントに替わるので、元はここに残す。2026-12-10。ComposeStart.Choose）。</summary>
        public string Origin;
        /// <summary>元のメール（返信・下書き）のアカウントのつなぐ先（MailLink.Identity）。今のアカウントと違えば、返信済みの印も下書きの差し替えもしない。</summary>
        public string AccountIdentity;
        /// <summary>このメールの Message-ID と、それを作ったときの中身（宛先・件名・本文・添付。中身が同じ送り直し・保存し直しだけ同じ Message-ID を使う）。</summary>
        public string MessageId;
        public string MessageContent;
        public string To = string.Empty;
        public string Cc = string.Empty;
        public string Bcc = string.Empty;
        public string Subject = string.Empty;
        /// <summary>本文（Markdown）。</summary>
        public string Body = string.Empty;
        /// <summary>
        /// 返信・転送で下に付ける元のメール（2026-12-01。元のメールの HTML のまま。書く画面では直せず、本文の下に見えるだけ。送るときに付ける。MailQuote）。無ければ null。
        /// </summary>
        public MailQuote Quote;
        /// <summary>元のメールから引き継ぐ添付（転送・下書きの編集）。</summary>
        public List<MimeEntity> Entities = new List<MimeEntity>();
        /// <summary>
        /// Tsuzuri の書く画面で書いたメールの下書きの編集・転送のとき、そのメール（添付フォルダにあったファイルを戻すため。MailMarkdown.Restore）。
        /// 書く画面を作るときに、本文から参照されているファイルを戻す（本文は Body のまま）。
        /// </summary>
        public MimeMessage Ours;
        /// <summary>返信なら、元のメールの Message-ID と References（送るときに見出しに入れる）。</summary>
        public string InReplyTo;
        public List<string> References = new List<string>();
        /// <summary>返信なら、元のメールのフォルダと UID（送れたら「返信済み」にする）。</summary>
        public string ReplyFolder;
        public uint ReplyUid;
        public uint ReplyValidity;
        /// <summary>下書きを編集しているなら、その下書きのフォルダと UID（送る・保存し直したら、古い下書きを消す）。</summary>
        public string DraftFolder;
        public uint DraftUid;
        public uint DraftValidity;
    }

    /// <summary>
    /// メールを書く画面（2026-11-29。SPEC 23章。前は別の窓 MailComposeWindow）。本文の場所を覆って出す（MainWindow.MailCompose.cs。2026-12-03 からアウトラインは覆わない）。
    /// 上に差出人のアカウント・宛先・CC・BCC・件名・添付、真ん中に本文（文書と同じエディタ。Markdown で書き、画像・図を貼れる）、下の帯に知らせと、真ん中にまとめた「添付する…」「図を足す」「閉じる」「下書きに保存」「送る」。
    /// 本文のエディタは MainWindow が作って渡す（作業用の .md と添付フォルダ）。「送る」「下書きに保存」は MailLink が受けて、裏で送る。
    /// 送っている間は直せなくし、送れたら閉じる（送れなければわけを出して開いたまま）。
    /// </summary>
    public sealed class MailComposeView : DockPanel
    {
        public readonly MailDraft Draft;
        /// <summary>本文の添付フォルダ（画像・図を置く。送るときに、ここの中のファイルだけを埋め込む・添付する）。</summary>
        public readonly string BodyFolder;
        private readonly ComboBox _account = new ComboBox { MinWidth = 320 };
        private readonly TextBox _to = Field();
        private readonly TextBox _cc = Field();
        private readonly TextBox _bcc = Field();
        private readonly TextBox _subject = Field();
        private readonly WrapPanel _files = new WrapPanel();
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly Button _send = new Button { Content = "送る", Margin = new Thickness(8, 0, 0, 0) };
        private readonly Button _save = new Button { Content = "下書きに保存", Margin = new Thickness(8, 0, 0, 0) };
        private readonly Button _attach = new Button { Content = "添付する…", VerticalAlignment = VerticalAlignment.Center };
        private readonly Button _drawing = new Button { Content = "図を足す", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), ToolTip = "図エディタに新しい図を開く。描いたら図エディタの「カーソル位置に挿入」で、この本文のカーソルの位置に入れる（送るときはメールの中の画像になる）" };
        private readonly Button _proof = new Button { Content = "誤字を見る", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), ToolTip = "新しい AI の会話を作り、このメールの件名と本文の誤字・脱字を Claude に確かめてもらう（見つけた所を一覧で答える。直すのは、そのあと頼んでから）。差出人が「AI に渡す」のアカウントのときだけ" };
        private readonly List<string> _paths = new List<string>();
        private readonly List<MimeEntity> _entities;
        private readonly List<string> _accountNames;
        private readonly Func<string> _bodyText;
        private readonly Action<bool> _lockBody;
        private readonly string _initialBody;

        /// <summary>書き始めたときの、本文の添付フォルダのファイルの名前と中身の印（本文の字が同じでも、図を描き直すと変わる。2026-12-15 のレビュー）。</summary>
        private readonly string _initialFiles;
        private bool _busy;
        private bool _done;

        /// <summary>「送る」を押した。</summary>
        public event Action<MailComposeView> SendRequested;
        /// <summary>「下書きに保存」を押した。</summary>
        public event Action<MailComposeView> SaveRequested;
        /// <summary>閉じる（送れた・保存できた・捨てると決めた）。MainWindow が画面から外し、作業用のフォルダを片付ける。</summary>
        public event Action<MailComposeView> Closed;
        /// <summary>「図を足す」を押した。</summary>
        public event Action<MailComposeView> DrawingRequested;
        /// <summary>「誤字を見る」を押した（2026-12-17）。</summary>
        public event Action<MailComposeView> ProofRequested;

        /// <param name="editor">本文のエディタ（MainWindow が作業用の .md で作る）。</param>
        /// <param name="bodyText">本文の今の字。</param>
        /// <param name="lockBody">送っている間、本文を直せなくする・戻す。</param>
        public MailComposeView(List<MailAccount> accounts, MailDraft draft, FrameworkElement editor, Func<string> bodyText, Action<bool> lockBody, string bodyFolder)
        {
            Draft = draft;
            BodyFolder = bodyFolder;
            _bodyText = bodyText;
            _lockBody = lockBody;
            _initialBody = bodyText();
            _initialFiles = FilesMark();
            _entities = draft.Entities.ToList();
            Background = DarkUi.Res("PageBackground");
            LastChildFill = true;

            _accountNames = accounts.Select(account => account.Name).ToList();
            // 差出人として出る名前とアドレスを先に、アカウントの名前を後ろに（アカウントの名前は送るメールには出ない）
            foreach (var account in accounts) _account.Items.Add(FromLabel(account));
            var at = accounts.FindIndex(account => account.Name == draft.Account);
            _account.SelectedIndex = at >= 0 ? at : 0;
            _to.Text = draft.To;
            _cc.Text = draft.Cc;
            _bcc.Text = draft.Bcc;
            _subject.Text = draft.Subject;

            // 上の段: 題（新しいメール・返信・転送・下書き）
            var title = new TextBlock
            {
                Text = draft.DraftFolder != null ? "下書きを直す" : draft.InReplyTo != null ? "返信を書く" : draft.Entities.Count > 0 || draft.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) ? "メールを書く（転送）" : "メールを書く",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = DarkUi.Res("SidebarTextActive"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0),
            };
            var top = new Border
            {
                Height = 32,   // 下の線を含む。アウトラインの上の段とそろえる（2026-12-03）
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = title,
            };
            DockPanel.SetDock(top, Dock.Top);
            Children.Add(top);

            // 見出しの欄（差出人・宛先・CC・BCC・件名）は、枠のない入力を細い線で区切って並べる（Mattermost・Outlook の書く窓のように）
            var head = new StackPanel { Background = DarkUi.Res("PageBackground") };
            var rows = new[] { "差出人", "宛先", "CC", "BCC", "件名" };
            var fields = new Control[] { _account, _to, _cc, _bcc, _subject };
            for (var i = 0; i < rows.Length; i++)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(new TextBlock { Text = rows[i], VerticalAlignment = VerticalAlignment.Center, Foreground = DarkUi.Res("TextMuted"), FontSize = 12 });
                var field = fields[i];
                Grid.SetColumn(field, 1);
                row.Children.Add(field);
                head.Children.Add(new Border
                {
                    BorderBrush = DarkUi.Res("BorderBrushSoft"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(16, field == _account ? 3 : 0, 16, field == _account ? 3 : 0),   // 2026-12-04 に詰めた（利用者の指摘: 本文が下に行き過ぎ）
                    Child = row,
                });
            }
            _account.Height = 26;
            _account.HorizontalAlignment = HorizontalAlignment.Left;
            _subject.FontWeight = FontWeights.SemiBold;
            _to.ToolTip = _cc.ToolTip = _bcc.ToolTip = "アドレスを「,」で区切って並べる（名前 <address@example.com> の形でもよい）。打ち始めると、やり取りしたことのあるアドレスを下に出す（↑↓で選び、Enter か Tab で入れる）";
            foreach (var box in new[] { _to, _cc, _bcc }) HookSuggest(box);
            // 添付（無ければ、ドラッグでも添付できることを薄く出す）
            var filesRow = new Border
            {
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(16, 3, 16, 3),
                Child = _files,
                Background = Brushes.Transparent,
                AllowDrop = true,
            };
            head.Children.Add(filesRow);
            DockPanel.SetDock(head, Dock.Top);
            DarkUi.Apply(head);   // 入力欄・コンボボックスを紺の見た目に（本体の画面の中なので、付けないと白い部品・黒い字になった。2026-11-29 の利用者の指摘）

            // 下の帯: 上の行に知らせ、下の行の真ん中にボタンをまとめる（「添付する」「図を足す」、間を空けて「閉じる」「下書きに保存」「送る」。2026-11-30 の利用者の指摘。前は左右の端に分かれていた）
            _attach.Click += delegate { PickFiles(); };
            _drawing.Click += delegate
            {
                if (_busy) return;
                var handler = DrawingRequested;
                if (handler != null) handler(this);
            };
            _proof.Click += delegate { Request(ProofRequested); };
            var close = new Button { Content = "閉じる", VerticalAlignment = VerticalAlignment.Center };
            close.Click += delegate { RequestClose(); };
            _send.Click += delegate { Request(SendRequested); };
            _save.Click += delegate { Request(SaveRequested); };
            // 本体の画面の中なので、本体のボタンの形（ToolButton）にそろえる。「送る」だけ青い AccentButton（Enter で送らないよう、IsDefault にはしない）
            var tool = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            var accent = Application.Current != null ? Application.Current.TryFindResource("AccentButton") as Style : null;
            foreach (var button in new[] { _attach, _drawing, _proof, close, _save })
            {
                if (tool != null) button.Style = tool;
                button.Padding = new Thickness(12, 5, 12, 5);
            }
            if (accent != null) _send.Style = accent;
            _send.Padding = new Thickness(16, 5, 16, 5);
            _send.FontWeight = FontWeights.SemiBold;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            buttons.Children.Add(_attach);
            buttons.Children.Add(_drawing);
            buttons.Children.Add(_proof);
            close.Margin = new Thickness(32, 0, 0, 0);
            buttons.Children.Add(close);
            buttons.Children.Add(_save);
            buttons.Children.Add(_send);
            var bar = new StackPanel();
            _status.Margin = new Thickness(12, 0, 12, 0);
            _status.HorizontalAlignment = HorizontalAlignment.Center;
            _status.TextAlignment = TextAlignment.Center;
            _status.TextWrapping = TextWrapping.Wrap;
            _status.Foreground = DarkUi.Res("TextMuted");
            _status.Text = "本文は Markdown で書ける（画像は貼り付け・ドラッグ。送るときに HTML と文字の両方にする）";
            bar.Children.Add(_status);
            bar.Children.Add(buttons);
            var foot = new Border
            {
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 8, 12, 8),
                Child = bar,
            };
            DockPanel.SetDock(foot, Dock.Bottom);

            Children.Add(foot);
            Children.Add(head);
            if (draft.Quote != null) Children.Add(QuotePanel(draft.Quote));
            Children.Add(editor);

            // ファイルを見出しの欄・添付の段へ落としたら添付にする（本文へ落としたものは、エディタが取り込んでリンクを入れる。画像は本文の中の画像になる）
            head.AllowDrop = true;
            head.DragOver += (sender, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && !_busy ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            head.Drop += (sender, e) =>
            {
                var dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (dropped == null || _busy) return;
                e.Handled = true;
                foreach (var path in dropped) if (File.Exists(path)) _paths.Add(path);
                ShowFiles();
            };
            ShowFiles();
        }

        // ---------------------------------------------------------------
        // 宛先の候補（2026-12-01。利用者の希望: Gmail と同じく、宛先・CC・BCC に打ち始めたら、やり取りしたことのあるアドレスを絞って出す）。
        // 候補は Mail/MailAddresses.cs が手元の一覧から作る（MainWindow が裏で作って Addresses に入れる。入るまでは出さない）。
        // カーソルのある1つのアドレス（「,」の間）の、頭からカーソルまでの字で絞る。↑↓で選び、Enter か Tab で入れ、Esc で閉じる。押しても入る。
        // ---------------------------------------------------------------

        private MailAddresses _addresses;
        private readonly Popup _suggest = new Popup { Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, Focusable = false };
        private readonly StackPanel _suggestRows = new StackPanel();
        private List<MailContact> _suggested = new List<MailContact>();
        private int _suggestIndex;
        private TextBox _suggestFor;
        private bool _suggestPicking;

        /// <summary>宛先の候補（裏で作り終えたら MainWindow が入れる）。</summary>
        public MailAddresses Addresses
        {
            get { return _addresses; }
            set
            {
                _addresses = value;
                // 作っている間に打ち始めていたら、すぐ出す
                var focused = new[] { _to, _cc, _bcc }.FirstOrDefault(box => box.IsKeyboardFocused);
                if (focused != null) ShowSuggest(focused);
            }
        }

        private void HookSuggest(TextBox box)
        {
            box.TextChanged += delegate
            {
                if (!_suggestPicking && box.IsKeyboardFocused) ShowSuggest(box);
            };
            box.LostKeyboardFocus += delegate
            {
                if (_suggestFor == box) CloseSuggest();
            };
            box.PreviewKeyDown += (sender, e) =>
            {
                if (!_suggest.IsOpen || _suggestFor != box || _suggested.Count == 0) return;
                switch (e.Key)
                {
                    case Key.Down:
                        MarkSuggest((_suggestIndex + 1) % _suggested.Count);
                        e.Handled = true;
                        break;
                    case Key.Up:
                        MarkSuggest((_suggestIndex + _suggested.Count - 1) % _suggested.Count);
                        e.Handled = true;
                        break;
                    case Key.Enter:
                    case Key.Tab:
                        if (Keyboard.Modifiers != ModifierKeys.None) return;
                        PickSuggest(box, _suggested[_suggestIndex]);
                        e.Handled = true;
                        break;
                    case Key.Escape:
                        CloseSuggest();
                        e.Handled = true;
                        break;
                }
            };
        }

        private void ShowSuggest(TextBox box)
        {
            if (_addresses == null || _busy)
            {
                CloseSuggest();
                return;
            }
            var text = box.Text ?? string.Empty;
            var caret = box.CaretIndex;
            int start, end;
            MailAddresses.Segment(text, caret, out start, out end);
            var typed = text.Substring(start, Math.Max(0, caret - start)).Trim();
            var found = typed.Length == 0 ? new List<MailContact>() : _addresses.Find(typed, MailAddresses.Entered(text, caret));
            if (found.Count == 0)
            {
                CloseSuggest();
                return;
            }

            _suggested = found;
            _suggestFor = box;
            _suggestRows.Children.Clear();
            foreach (var contact in found)
            {
                var line = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
                if (!string.IsNullOrEmpty(contact.Name))
                {
                    line.Inlines.Add(new System.Windows.Documents.Run(contact.Name) { Foreground = DarkUi.Res("TextPrimary") });
                    line.Inlines.Add(new System.Windows.Documents.Run("  " + contact.Address) { Foreground = DarkUi.Res("TextMuted") });
                }
                else line.Inlines.Add(new System.Windows.Documents.Run(contact.Address) { Foreground = DarkUi.Res("TextPrimary") });
                var row = new Border { Padding = new Thickness(10, 4, 10, 4), Child = line, Background = Brushes.Transparent, Cursor = Cursors.Hand };
                row.ToolTip = contact.Tier == 0 ? "送ったことのある相手（" + contact.Sent + " 回）"
                              : contact.Tier == 1 ? "返信したことのある相手（" + contact.Replied + " 回）"
                              : "受け取っただけの相手（" + contact.Received + " 通）";
                var picked = contact;
                // 押したら入れる（キーボードは欄に残したまま。押すと欄からキーボードが離れて閉じるので、押した瞬間に入れる）
                row.PreviewMouseLeftButtonDown += (sender, e) =>
                {
                    e.Handled = true;
                    PickSuggest(box, picked);
                };
                row.MouseEnter += delegate { MarkSuggest(found.IndexOf(picked)); };
                _suggestRows.Children.Add(row);
            }
            MarkSuggest(0);

            if (_suggest.Child == null)
            {
                _suggest.Child = new Border
                {
                    Background = DarkUi.Res("SidebarBackground"),
                    BorderBrush = DarkUi.Res("BorderBrushSoft"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(0, 4, 0, 4),
                    Child = _suggestRows,
                };
            }
            ((Border)_suggest.Child).MinWidth = Math.Min(420, Math.Max(240, box.ActualWidth));
            ((Border)_suggest.Child).MaxWidth = Math.Max(420, box.ActualWidth);
            _suggest.PlacementTarget = box;
            _suggest.IsOpen = true;
        }

        private void MarkSuggest(int index)
        {
            if (index < 0 || index >= _suggestRows.Children.Count) return;
            _suggestIndex = index;
            for (var i = 0; i < _suggestRows.Children.Count; i++)
                ((Border)_suggestRows.Children[i]).Background = i == index ? DarkUi.Res("HoverFill") : Brushes.Transparent;
        }

        private void PickSuggest(TextBox box, MailContact contact)
        {
            int caret;
            var text = MailAddresses.Replace(box.Text, box.CaretIndex, contact, out caret);
            _suggestPicking = true;
            try
            {
                box.Text = text;
                box.CaretIndex = Math.Min(caret, text.Length);
            }
            finally
            {
                _suggestPicking = false;
            }
            CloseSuggest();
            box.Focus();
        }

        private void CloseSuggest()
        {
            _suggest.IsOpen = false;
            _suggestFor = null;
            _suggested = new List<MailContact>();
        }

        /// <summary>
        /// 本文の下の、返信・転送で付ける元のメール（2026-12-01。利用者の判断: 引用は直さないので、見えるだけでよい）。
        /// 頭の行（日時と差出人、転送なら差出人・日時・件名・宛先）を出し、押すと元のメールの字を開く（直せない）。送るときは元のメールの見た目（HTML）のまま付く。
        /// </summary>
        private static FrameworkElement QuotePanel(MailQuote quote)
        {
            var text = new TextBox
            {
                Text = quote.Text,
                IsReadOnly = true,
                IsReadOnlyCaretVisible = false,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextMuted"),
                Padding = new Thickness(16, 4, 16, 8),
                Height = 220,
                VerticalContentAlignment = VerticalAlignment.Top,   // 短い引用が真ん中に寄らないように（入力欄の見た目は真ん中に寄せる）
                Visibility = Visibility.Collapsed,
            };
            var firstLine = (quote.Heading ?? string.Empty).Split('\n')[0];
            var toggle = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(16, 6, 16, 6),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextMuted"),
                Cursor = Cursors.Hand,
                ToolTip = "送るときは、この元のメールを元の見た目（HTML）のまま本文の下に付けます。ここでは直せません",
            };
            Action paint = () => toggle.Content = (text.Visibility == Visibility.Visible ? "▾ " : "▸ ") + "元のメールを下に付けます（ここでは直せません）  " + firstLine;
            paint();
            toggle.Click += delegate
            {
                text.Visibility = text.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                paint();
            };
            var tool = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (tool != null) toggle.Style = tool;
            var panel = new StackPanel();
            panel.Children.Add(toggle);
            panel.Children.Add(text);
            var border = new Border
            {
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Background = DarkUi.Res("SidebarBackground"),
                Child = panel,
            };
            DockPanel.SetDock(border, Dock.Bottom);
            return border;
        }

        private static TextBox Field()
        {
            return new TextBox { Padding = new Thickness(2, 3, 2, 3), BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        }

        /// <summary>初めのキーボードの置き場（宛先が空なら宛先、あれば本文）。MainWindow が、本文のエディタへ移す前に尋ねる。</summary>
        public bool WantsToField
        {
            get { return _to.Text.Length == 0; }
        }

        public void FocusTo()
        {
            _to.Focus();
        }

        /// <summary>画面に出ているか（閉じたあとに送り終わったら、知らせを別に出す）。</summary>
        public bool IsOpen { get; set; }

        /// <summary>送っている・保存している途中か。</summary>
        public bool IsBusy
        {
            get { return _busy; }
        }

        /// <summary>選んだ差出人のアカウントの名前（画面を開いた後に mail.json が変わっても、番号でなく名前で引き直す）。</summary>
        public string AccountName
        {
            get { return _account.SelectedIndex >= 0 && _account.SelectedIndex < _accountNames.Count ? _accountNames[_account.SelectedIndex] : null; }
        }

        public string To { get { return _to.Text.Trim(); } }
        public string Cc { get { return _cc.Text.Trim(); } }
        public string Bcc { get { return _bcc.Text.Trim(); } }
        public string Subject { get { return _subject.Text.Trim(); } }
        /// <summary>本文（Markdown の字）。</summary>
        public string Body { get { return _bodyText(); } }
        public List<string> Paths { get { return _paths.ToList(); } }
        public List<MimeEntity> Entities { get { return _entities.ToList(); } }

        /// <summary>
        /// AI に渡す今の中身（2026-12-03。Mail/MailComposeAi.cs）。差出人のアカウントが AI に渡すものかは、MailAi が確かめる。
        /// </summary>
        public ComposeSnapshot Snapshot()
        {
            var snapshot = new ComposeSnapshot
            {
                Account = AccountName ?? string.Empty,
                From = _account.SelectedItem as string ?? string.Empty,
                To = _to.Text.Trim(),
                Cc = _cc.Text.Trim(),
                Bcc = _bcc.Text.Trim(),
                Subject = _subject.Text.Trim(),
                Body = _bodyText(),
                Busy = _busy,
                // 返信・転送・開いた下書きは、元のメールのアカウントの中身（引用・添付・初めの宛先）を引き継ぐ（2026-12-03 のレビュー）
                Origin = Draft.Quote != null || Draft.Entities.Count > 0 || Draft.DraftFolder != null || Draft.InReplyTo != null ? Draft.Origin ?? Draft.Account : null,
            };
            for (var i = 0; i < _entities.Count; i++) snapshot.Attachments.Add(MailClient.AttachmentName(_entities[i], i));
            foreach (var path in _paths) snapshot.Attachments.Add(Path.GetFileName(path));
            if (Draft.Quote != null)
            {
                snapshot.QuoteHeading = Draft.Quote.Heading;
                snapshot.QuoteText = Draft.Quote.Text;
            }
            return snapshot;
        }

        /// <summary>AI が宛先・CC・BCC・件名を直す（null の欄は変えない）。選んで置き換えるので、欄ごとに Ctrl+Z で戻せる。</summary>
        public void SetFields(string to, string cc, string bcc, string subject)
        {
            CloseSuggest();
            _suggestPicking = true;   // 宛先の候補を出さない
            try
            {
                Replace(_to, to);
                Replace(_cc, cc);
                Replace(_bcc, bcc);
                Replace(_subject, subject);
            }
            finally
            {
                _suggestPicking = false;
            }
        }

        private static void Replace(TextBox box, string value)
        {
            if (value == null || box.Text == value) return;
            box.SelectAll();
            box.SelectedText = value;
            box.Select(box.Text.Length, 0);
        }

        /// <summary>書き始めてから何か変えたか（閉じるときに尋ねるか）。</summary>
        public bool IsChanged
        {
            get
            {
                return _bodyText() != _initialBody || _to.Text != Draft.To || _cc.Text != Draft.Cc || _bcc.Text != Draft.Bcc || _subject.Text != Draft.Subject
                       || _paths.Count > 0 || _entities.Count != Draft.Entities.Count || AccountName != Draft.Account
                       || FilesMark() != _initialFiles;   // 図だけを描き直した（同じ名前の .png・.json の中身が変わった）
            }
        }

        /// <summary>本文の添付フォルダのファイルの名前と中身の印（閉じるときに 1 度見るだけ。読めないファイルは大きさと時刻で代える）。</summary>
        private string FilesMark()
        {
            var text = new System.Text.StringBuilder();
            try
            {
                if (string.IsNullOrEmpty(BodyFolder) || !System.IO.Directory.Exists(BodyFolder)) return string.Empty;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    foreach (var file in System.IO.Directory.GetFiles(BodyFolder, "*", System.IO.SearchOption.AllDirectories).OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
                    {
                        text.Append(file.Substring(BodyFolder.Length)).Append('\t');
                        try
                        {
                            using (var stream = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                                text.Append(Convert.ToBase64String(sha.ComputeHash(stream)));
                        }
                        catch (Exception)
                        {
                            var info = new System.IO.FileInfo(file);
                            text.Append(info.Exists ? info.Length + "@" + info.LastWriteTimeUtc.Ticks : "?");
                        }
                        text.Append('\n');
                    }
                }
            }
            catch (Exception)
            {
                text.Append("?");
            }
            return text.ToString();
        }

        private void Request(Action<MailComposeView> handler)
        {
            if (_busy || handler == null) return;
            handler(this);
        }

        /// <summary>
        /// 「閉じる」。書いた中身があれば捨てるか確かめる。送っている途中は閉じない。閉じたら true。
        /// 画面のタブを閉じる・アプリを終えるときも、ここを通す（MainWindow）。
        /// </summary>
        public bool RequestClose()
        {
            if (_busy)
            {
                _status.Foreground = DarkUi.Res("TextMuted");
                _status.Text = "送っている途中です。終わるまで待ってください";
                return false;
            }
            if (!_done && IsChanged)
            {
                var answer = Tsuzuri.Views.Dialog.Show(Window.GetWindow(this), "書いたメールを捨てて閉じますか？（残すなら「いいえ」で戻り、「下書きに保存」を押す）", "メール", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return false;
            }
            _done = true;
            var handler = Closed;
            if (handler != null) handler(this);
            return true;
        }

        /// <summary>
        /// 送っている・保存している間は、書く所も直せなくする（送るのは押した時点の中身なので、その間に書き足すと、送れたときに書き足した分が黙って消えた。2026-11-28 のレビュー）。
        /// </summary>
        private void Lock(bool locked)
        {
            foreach (var box in new[] { _to, _cc, _bcc, _subject }) box.IsReadOnly = locked;
            _lockBody(locked);
            _account.IsEnabled = !locked;
            _attach.IsEnabled = !locked;
            _drawing.IsEnabled = !locked;
            _proof.IsEnabled = !locked;
            _files.IsEnabled = !locked;
        }

        /// <summary>送っている・保存している間（押せなくし、知らせを出す）。</summary>
        public void Busy(string text)
        {
            _busy = true;
            Lock(true);
            _send.IsEnabled = _save.IsEnabled = false;
            _status.Foreground = DarkUi.Res("TextMuted");
            _status.Text = text;
        }

        /// <summary>できなかった（押せるように戻し、わけを出す）。</summary>
        public void Fail(string text)
        {
            _busy = false;
            Lock(false);
            _send.IsEnabled = _save.IsEnabled = true;
            _status.Foreground = Brushes.IndianRed;
            _status.Text = text;
        }

        /// <summary>知らせを出す（できなかったことではないもの）。</summary>
        public void Note(string text)
        {
            _status.Foreground = DarkUi.Res("TextMuted");
            _status.Text = text;
        }

        /// <summary>送れた・保存できた（確かめずに閉じる）。</summary>
        public void Finish()
        {
            _busy = false;
            _done = true;
            var handler = Closed;
            if (handler != null) handler(this);
        }

        private void PickFiles()
        {
            if (_busy) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "添付するファイル" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            _paths.AddRange(dialog.FileNames);
            ShowFiles();
        }

        private void ShowFiles()
        {
            _files.Children.Clear();
            for (var i = 0; i < _entities.Count; i++)
            {
                var entity = _entities[i];
                _files.Children.Add(Chip(MailClient.AttachmentName(entity, i), delegate
                {
                    _entities.Remove(entity);
                    ShowFiles();
                }));
            }
            foreach (var path in _paths.ToList())
            {
                var item = path;
                _files.Children.Add(Chip(Path.GetFileName(path), delegate
                {
                    _paths.Remove(item);
                    ShowFiles();
                }));
            }
            if (_files.Children.Count == 0) _files.Children.Add(new TextBlock { Text = "添付なし（ファイルをこの段へドラッグしても添付できる。本文へ落とした画像は、本文の中の画像になる）", Foreground = DarkUi.Res("TextMuted"), FontSize = 12, Margin = new Thickness(0, 0, 0, 2), VerticalAlignment = VerticalAlignment.Center });
        }

        private static UIElement Chip(string name, Action remove)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            var x = new TextBlock { Text = "×", Cursor = Cursors.Hand, Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "添付から外す" };
            x.MouseEnter += delegate { x.Foreground = Brushes.IndianRed; };
            x.MouseLeave += delegate { x.Foreground = DarkUi.Res("TextMuted"); };
            x.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                remove();
            };
            panel.Children.Add(x);
            return new Border
            {
                Background = DarkUi.Res("HoverFill"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 6, 2),
                Child = panel,
            };
        }

        /// <summary>差出人の欄に出す字（「差出人の名前 &lt;アドレス&gt;」と、後ろにアカウントの名前。部品でなく字にする。部品を入れると、閉じた欄に何も出ないことがある）。</summary>
        private static string FromLabel(MailAccount account)
        {
            var from = string.IsNullOrEmpty(account.DisplayName) ? account.Address : account.DisplayName + " <" + account.Address + ">";
            return from + "　·　" + account.Name;
        }
    }
}
