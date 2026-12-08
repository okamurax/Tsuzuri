using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MimeKit;
using Tsuzuri.Mail;

namespace Tsuzuri.Views
{
    /// <summary>
    /// カレンダーに登録したメールの写しを見る画面（2026-11-29。SPEC 22・23章。利用者の判断）。メールを書く画面と同じ場所（本文の場所を覆う。2026-12-03 からアウトラインは覆わない）に、同じ形で出す。メーラーの一覧でダブルクリックしたメールを大きく見るときも、この画面を使う（2026-12-03。題を替え、「カレンダーから外す」を出さない）。
    /// 見ているのはサーバーのメールではなく、登録したときに保存した写し（.eml）。上に件名・差出人・宛先・CC・日時・添付（保存）、真ん中に本文（HTML のメールは HTML で）、
    /// 上の段に「返信」「全員に返信」「転送」（読む欄と同じ形のボタン）と、題の右に「閉じる」。返信・転送は写しから書く画面を開く（送るのはサーバーに頼らないので、写しからでもできる）。
    /// </summary>
    public sealed class MailSavedView : DockPanel
    {
        public readonly MimeMessage Message;
        /// <summary>写しのファイル。</summary>
        public readonly string FilePath;
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
        private readonly ContentControl _body = new ContentControl { Focusable = false };
        private MailHtmlView _html;
        private bool _remote;
        private bool _asText;

        /// <summary>「返信」（false）・「全員に返信」（true）を押した。</summary>
        public event Action<bool> ReplyRequested;
        public event Action ForwardRequested;
        public event Action CloseRequested;
        /// <summary>「カレンダーから外す」を押した。</summary>
        public event Action RemoveRequested;

        /// <param name="path">カレンダーの写しのファイル（メーラーのメールを大きく見るときは null）。</param>
        /// <param name="heading">上の段の題（null ならカレンダーの写しの題）。</param>
        /// <param name="removable">「カレンダーから外す」を出すか（カレンダーの写しだけ）。</param>
        public MailSavedView(MimeMessage message, string path, string heading = null, bool removable = true)
        {
            Message = message;
            FilePath = path;
            Background = DarkUi.Res("PageBackground");
            LastChildFill = true;
            // キーボードを受けられるようにする（中のボタンは Focusable でないので、受けないと、下に隠れた文書のエディタにキーボードが残った。2026-11-29 のレビュー）
            Focusable = true;
            FocusVisualStyle = null;
            // Esc で閉じる（2026-12-03）
            PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Escape || System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.None) return;
                e.Handled = true;
                var handler = CloseRequested;
                if (handler != null) handler();
            };

            // 上の段: 題と、右に「閉じる」
            var title = new DockPanel { LastChildFill = true };
            var close = MailListView.ActionButton("\uE711", "閉じる", () => { var handler = CloseRequested; if (handler != null) handler(); });
            close.Margin = new Thickness(0);
            close.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(close, Dock.Right);
            title.Children.Add(close);
            title.Children.Add(new TextBlock
            {
                Text = heading ?? "カレンダーに登録したメール（登録したときの写し。サーバーのメールではない）",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = DarkUi.Res("SidebarTextActive"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var top = new Border
            {
                Height = 32,   // 下の線を含む。アウトライン・AI の欄の上の段とそろえる（2026-12-03）
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 8, 0),
                Child = title,
            };
            DockPanel.SetDock(top, Dock.Top);
            Children.Add(top);

            // 操作の段（読む欄と同じ形のボタン。2026-11-29 の利用者の指摘。前は下の帯の飾りの無いボタンだった）
            var actions = new DockPanel { Margin = new Thickness(16, 6, 16, 2), LastChildFill = true };   // 2026-12-04 に見出しを詰めた（利用者の指摘: 本文が下に行き過ぎ）
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(MailListView.ActionButton("\uE97A", "返信", () => { var handler = ReplyRequested; if (handler != null) handler(false); }));
            buttons.Children.Add(MailListView.ActionButton("\uEE35", "全員に返信", () => { var handler = ReplyRequested; if (handler != null) handler(true); }));
            buttons.Children.Add(MailListView.ActionButton("\uE72D", "転送", () => { var handler = ForwardRequested; if (handler != null) handler(); }));
            // カレンダーから外す（2026-11-29。利用者の指摘。帯を2度押すとこの画面が出るので、ほかの予定の欄の「削除」に当たる入口が無かった）
            var remove = MailListView.ActionButton("\uE74D", "カレンダーから外す", () => { var handler = RemoveRequested; if (handler != null) handler(); });
            remove.ToolTip = "この予定をカレンダーから消して、カレンダーに戻る（Ctrl+Z で戻せる。写しのファイルは残す）";
            if (removable) buttons.Children.Add(remove);
            DockPanel.SetDock(buttons, Dock.Left);
            actions.Children.Add(buttons);
            actions.Children.Add(_status);
            DockPanel.SetDock(actions, Dock.Top);
            Children.Add(actions);

            // 見出しの欄（書く画面と同じく、枠のない欄を細い線で区切って並べる。選んで写せる）
            var head = new StackPanel();
            Row(head, "件名", string.IsNullOrEmpty(message.Subject) ? "（件名なし）" : MailClient.Line(message.Subject), true);
            Row(head, "差出人", MailClient.AddressText(message.From), false);
            Row(head, "宛先", MailClient.AddressText(message.To), false);
            if (message.Cc.Count > 0) Row(head, "CC", MailClient.AddressText(message.Cc), false);
            Row(head, "日時", MailCompose.When(message), false);
            var parts = MailClient.Attachments(message);
            if (parts.Count > 0)
            {
                var files = new WrapPanel();
                for (var i = 0; i < parts.Count; i++)
                {
                    var part = parts[i];
                    var name = MailClient.AttachmentName(part, i);
                    var chip = new Button { Content = name + "　保存…", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 2), ToolTip = "この添付をファイルに保存する" };
                    var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
                    if (style != null) chip.Style = style;
                    chip.Click += delegate { SaveAttachment(part, name); };
                    files.Children.Add(chip);
                }
                head.Children.Add(Line(Label("添付"), files));
            }
            DockPanel.SetDock(head, Dock.Top);
            Children.Add(head);

            Children.Add(_body);
            ShowBody();
        }

        /// <summary>本文を出す（HTML のメールは HTML で。外の画像は「表示する」を押したときだけ。WebView2 を使えなければ文字で）。</summary>
        private void ShowBody()
        {
            var html = MailHtml.Html(Message);
            if (html == null || _asText)
            {
                var root = new DockPanel();
                if (html != null) root.Children.Add(Strip(null, "HTML で見る", delegate { _asText = false; ShowBody(); }));
                var text = MailClient.BodyText(Message);
                root.Children.Add(new TextBox
                {
                    Text = text.Length > 60000 ? text.Substring(0, 60000) + "\n…" : text,
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    Foreground = DarkUi.Res("TextPrimary"),
                    FontSize = 13.5,
                    Padding = new Thickness(24, 16, 24, 24),
                    VerticalContentAlignment = VerticalAlignment.Top,   // 入力欄の見た目（DarkUi）は真ん中に寄せるので、短い本文が下にずれていた（2026-12-08 の利用者の指摘）
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                });
                _body.Content = root;
                return;
            }
            var panel = new DockPanel();
            var remote = !_remote && MailHtml.HasRemote(html);
            panel.Children.Add(Strip(remote ? "外部の画像は読み込んでいない" : null, "文字で見る", delegate { _asText = true; ShowBody(); }, remote ? (Action)delegate { _remote = true; ShowBody(); } : null));
            if (_html == null)
            {
                _html = new MailHtmlView();
                _html.Failed += problem =>
                {
                    _asText = true;
                    _status.Text = problem;
                    ShowBody();
                };
            }
            if (_html.Parent is Panel) ((Panel)_html.Parent).Children.Remove(_html);
            panel.Children.Add(_html);
            _html.Show(html, MailHtml.Inline(Message), _remote);
            _body.Content = panel;
        }

        /// <summary>本文の上の段（左に外部の画像の知らせと「表示する」、右に切り替え）。</summary>
        private static UIElement Strip(string notice, string toggle, Action onToggle, Action onRemote = null)
        {
            var strip = new DockPanel { Margin = new Thickness(24, 4, 24, 4), LastChildFill = false };
            var switcher = new Button { Content = toggle, Padding = new Thickness(8, 2, 8, 2) };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) switcher.Style = style;
            switcher.Click += delegate { onToggle(); };
            DockPanel.SetDock(switcher, Dock.Right);
            strip.Children.Add(switcher);
            if (notice != null)
            {
                strip.Children.Add(new TextBlock { Text = notice, Foreground = DarkUi.Res("TextMuted"), VerticalAlignment = VerticalAlignment.Center });
                if (onRemote != null)
                {
                    var show = new Button { Content = "表示する", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0) };
                    if (style != null) show.Style = style;
                    show.Click += delegate { onRemote(); };
                    strip.Children.Add(show);
                }
            }
            DockPanel.SetDock(strip, Dock.Top);
            return strip;
        }

        private void SaveAttachment(MimeEntity part, string name)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = MailStore.SafeName(name), Title = "添付を保存" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                MailClient.SaveAttachment(part, dialog.FileName);
                MailLink.MarkFromInternet(dialog.FileName);   // 読む欄と同じく「インターネットから来た」印（2026-11-29 のレビュー）
                _status.Text = "保存しました: " + dialog.FileName;
            }
            catch (Exception ex)
            {
                _status.Text = "保存できませんでした: " + ex.Message;
            }
        }

        /// <summary>HTML の欄（WebView2）を捨てる（閉じたとき。捨てないと開くたびに増えた）。</summary>
        public void Release()
        {
            if (_html != null) _html.Release();
            _html = null;
        }

        public void Note(string text)
        {
            _status.Text = text;
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = DarkUi.Res("TextMuted"), FontSize = 12 };
        }

        private static void Row(StackPanel head, string label, string value, bool strong)
        {
            var box = new TextBox
            {
                Text = value ?? string.Empty,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextPrimary"),
                Padding = new Thickness(2, 3, 2, 3),
                FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
            };
            head.Children.Add(Line(Label(label), box));
        }

        private static Border Line(UIElement label, UIElement value)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(label);
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            return new Border
            {
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(16, 0, 16, 0),
                Child = row,
            };
        }
    }
}
