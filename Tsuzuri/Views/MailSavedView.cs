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
    /// カレンダーに登録したメールの写しを見る画面（2026-11-29。SPEC 22・23章。利用者の判断）。メールを書く画面と同じ場所（アウトラインと本文を覆う）に、同じ形で出す。
    /// 見ているのはサーバーのメールではなく、登録したときに保存した写し（.eml）。上に件名・差出人・宛先・CC・日時・添付（保存）、真ん中に本文（HTML のメールは HTML で）、
    /// 下の帯に「返信」「全員に返信」「転送」と「閉じる」。返信・転送は写しから書く画面を開く（送るのはサーバーに頼らないので、写しからでもできる）。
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

        public MailSavedView(MimeMessage message, string path)
        {
            Message = message;
            FilePath = path;
            Background = DarkUi.Res("PageBackground");
            LastChildFill = true;

            var top = new Border
            {
                Height = 36,
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = new TextBlock
                {
                    Text = "カレンダーに登録したメール（登録したときの写し。サーバーのメールではない）",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = DarkUi.Res("SidebarTextActive"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(14, 0, 0, 0),
                },
            };
            DockPanel.SetDock(top, Dock.Top);
            Children.Add(top);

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

            // 下の帯
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(FootButton("返信", delegate { var handler = ReplyRequested; if (handler != null) handler(false); }));
            left.Children.Add(FootButton("全員に返信", delegate { var handler = ReplyRequested; if (handler != null) handler(true); }));
            left.Children.Add(FootButton("転送", delegate { var handler = ForwardRequested; if (handler != null) handler(); }));
            var close = new Button { Content = "閉じる", VerticalAlignment = VerticalAlignment.Center };
            close.Click += delegate { var handler = CloseRequested; if (handler != null) handler(); };
            var bar = new DockPanel();
            DockPanel.SetDock(left, Dock.Left);
            DockPanel.SetDock(close, Dock.Right);
            bar.Children.Add(left);
            bar.Children.Add(close);
            bar.Children.Add(_status);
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
            var strip = new DockPanel { Margin = new Thickness(24, 8, 24, 8), LastChildFill = false };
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
                _status.Text = "保存しました: " + dialog.FileName;
            }
            catch (Exception ex)
            {
                _status.Text = "保存できませんでした: " + ex.Message;
            }
        }

        public void Note(string text)
        {
            _status.Text = text;
        }

        private static Button FootButton(string text, RoutedEventHandler click)
        {
            var button = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            button.Click += click;
            return button;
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
                Padding = new Thickness(2, 6, 2, 6),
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
                Padding = new Thickness(16, 2, 16, 2),
                Child = row,
            };
        }
    }
}
