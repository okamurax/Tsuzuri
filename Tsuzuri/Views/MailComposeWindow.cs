using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MimeKit;
using Tsuzuri.Mail;

namespace Tsuzuri.Views
{
    /// <summary>書きかけのメール（新規・返信・転送・下書きの編集で、窓に入れる初めの中身と、元のメールの情報）。</summary>
    public sealed class MailDraft
    {
        public string Account;
        /// <summary>元のメール（返信・下書き）のアカウントのつなぐ先（MailLink.Identity）。今のアカウントと違えば、返信済みの印も下書きの差し替えもしない。</summary>
        public string AccountIdentity;
        /// <summary>このメールの Message-ID と、それを作ったときの中身（宛先・件名・本文・添付。中身が同じ送り直し・保存し直しだけ同じ Message-ID を使う）。</summary>
        public string MessageId;
        public string MessageContent;
        public string To = string.Empty;
        public string Cc = string.Empty;
        public string Bcc = string.Empty;
        public string Subject = string.Empty;
        public string Body = string.Empty;
        /// <summary>元のメールから引き継ぐ添付（転送・下書きの編集）。</summary>
        public List<MimeEntity> Entities = new List<MimeEntity>();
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
    /// メールを書く窓（2026-11-28。SPEC 23章）。差出人のアカウント・宛先・CC・BCC・件名・本文（文字だけ）・添付（「添付する」かファイルをドラッグ）。
    /// 「送る」「下書きに保存」は MailLink が受けて、裏で送る。送っている間は押せなくし、送れたら閉じる（送れなければわけを出して開いたまま）。
    /// </summary>
    public sealed class MailComposeWindow : Window
    {
        public readonly MailDraft Draft;
        private readonly ComboBox _account = new ComboBox { MinWidth = 260 };
        private readonly TextBox _to = Field();
        private readonly TextBox _cc = Field();
        private readonly TextBox _bcc = Field();
        private readonly TextBox _subject = Field();
        private readonly TextBox _body = new TextBox { AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas, Meiryo, Yu Gothic UI"), FontSize = 13, Padding = new Thickness(4) };
        private readonly WrapPanel _files = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        private readonly Button _send = new Button { Content = "送る", Margin = new Thickness(8, 0, 0, 0) };
        private readonly Button _save = new Button { Content = "下書きに保存", Margin = new Thickness(8, 0, 0, 0) };
        private readonly List<string> _paths = new List<string>();
        private readonly List<MimeEntity> _entities;
        private readonly List<string> _accountNames;
        private bool _busy;
        private bool _done;

        /// <summary>「送る」を押した。</summary>
        public event Action<MailComposeWindow> SendRequested;
        /// <summary>「下書きに保存」を押した。</summary>
        public event Action<MailComposeWindow> SaveRequested;

        public MailComposeWindow(List<MailAccount> accounts, MailDraft draft)
        {
            Draft = draft;
            _entities = draft.Entities.ToList();
            Title = string.IsNullOrEmpty(draft.Subject) ? "新しいメール" : draft.Subject;
            Width = 760;
            Height = 640;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;   // 持ち主の窓は付けない（MailLink.Compose）
            DarkUi.Prepare(this);

            _accountNames = accounts.Select(account => account.Name).ToList();
            foreach (var account in accounts) _account.Items.Add(account.Name + "（" + account.Address + "）");
            var at = accounts.FindIndex(account => account.Name == draft.Account);
            _account.SelectedIndex = at >= 0 ? at : 0;
            _to.Text = draft.To;
            _cc.Text = draft.Cc;
            _bcc.Text = draft.Bcc;
            _subject.Text = draft.Subject;
            _body.Text = draft.Body;

            var grid = new Grid { Margin = new Thickness(16) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var rows = new[] { "差出人", "宛先", "CC", "BCC", "件名" };
            var fields = new FrameworkElement[] { _account, _to, _cc, _bcc, _subject };
            for (var i = 0; i < rows.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock { Text = rows[i], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 12, 3), Foreground = DarkUi.Res("TextMuted") };
                Grid.SetRow(label, i);
                grid.Children.Add(label);
                fields[i].Margin = new Thickness(0, 3, 0, 3);
                fields[i].MinHeight = 30;
                Grid.SetRow(fields[i], i);
                Grid.SetColumn(fields[i], 1);
                grid.Children.Add(fields[i]);
            }
            _to.ToolTip = _cc.ToolTip = _bcc.ToolTip = "アドレスを「,」で区切って並べる（名前 <address@example.com> の形でもよい）";

            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var attach = new Button { Content = "添付する…", Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            attach.Click += delegate { PickFiles(); };
            _attach = attach;
            var attachRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            DockPanel.SetDock(attach, Dock.Left);
            attachRow.Children.Add(attach);
            attachRow.Children.Add(_files);
            Grid.SetRow(attachRow, rows.Length);
            Grid.SetColumn(attachRow, 1);
            grid.Children.Add(attachRow);

            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _body.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetRow(_body, rows.Length + 1);
            Grid.SetColumnSpan(_body, 2);
            grid.Children.Add(_body);

            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var close = new Button { Content = "閉じる" };
            close.Click += delegate { Close(); };
            _send.Click += delegate { Request(SendRequested); };
            _save.Click += delegate { Request(SaveRequested); };
            // 「送る」だけ青くする（Enter で送らないよう、IsDefault にはしない）
            _send.Background = DarkUi.Res("AccentBrush");
            _send.BorderBrush = DarkUi.Res("AccentBrush");
            _send.Foreground = Brushes.White;
            _send.FontWeight = FontWeights.SemiBold;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            buttons.Children.Add(close);
            buttons.Children.Add(_save);
            buttons.Children.Add(_send);
            var bottom = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            bottom.Children.Add(buttons);
            bottom.Children.Add(_status);
            Grid.SetRow(bottom, rows.Length + 2);
            Grid.SetColumnSpan(bottom, 2);
            grid.Children.Add(bottom);
            Content = grid;

            // ファイルをどこへ落としても添付にする
            AllowDrop = true;
            DragOver += (sender, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            Drop += (sender, e) =>
            {
                var dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (dropped == null || _busy) return;
                e.Handled = true;
                foreach (var path in dropped) if (File.Exists(path)) _paths.Add(path);
                ShowFiles();
            };
            _body.PreviewDragOver += (sender, e) =>
            {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            };
            _body.PreviewDrop += (sender, e) =>
            {
                var dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (dropped == null || _busy) return;
                e.Handled = true;
                foreach (var path in dropped) if (File.Exists(path)) _paths.Add(path);
                ShowFiles();
            };
            // 書いている途中で閉じるときは確かめる
            Closing += (sender, e) =>
            {
                if (_done || _busy)
                {
                    e.Cancel = _busy;
                    return;
                }
                if (_body.Text == draft.Body && _to.Text == draft.To && _cc.Text == draft.Cc && _bcc.Text == draft.Bcc && _subject.Text == draft.Subject
                    && _paths.Count == 0 && _entities.Count == draft.Entities.Count && AccountName == draft.Account) return;
                var answer = Tsuzuri.Views.Dialog.Show(this, "書いたメールを捨てて閉じますか？（残すなら「いいえ」で戻り、「下書きに保存」を押す）", "メール", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) e.Cancel = true;
            };
            Loaded += delegate
            {
                if (_to.Text.Length == 0) _to.Focus();
                else
                {
                    _body.Focus();
                    _body.CaretIndex = 0;
                }
            };
            ShowFiles();
        }

        private static TextBox Field()
        {
            return new TextBox { Padding = new Thickness(3, 2, 3, 2) };
        }

        /// <summary>選んだ差出人のアカウントの名前（窓を開いた後に mail.json が変わっても、番号でなく名前で引き直す）。</summary>
        public string AccountName
        {
            get { return _account.SelectedIndex >= 0 && _account.SelectedIndex < _accountNames.Count ? _accountNames[_account.SelectedIndex] : null; }
        }

        public string To { get { return _to.Text.Trim(); } }
        public string Cc { get { return _cc.Text.Trim(); } }
        public string Bcc { get { return _bcc.Text.Trim(); } }
        public string Subject { get { return _subject.Text.Trim(); } }
        public string Body { get { return _body.Text; } }
        public List<string> Paths { get { return _paths.ToList(); } }
        public List<MimeEntity> Entities { get { return _entities.ToList(); } }

        private void Request(Action<MailComposeWindow> handler)
        {
            if (_busy || handler == null) return;
            handler(this);
        }

        /// <summary>添付するボタン（送っている間は押せなくする）。</summary>
        private Button _attach;

        /// <summary>
        /// 送っている・保存している間は、書く所も直せなくする（送るのは押した時点の中身なので、その間に書き足すと、送れたときに書き足した分が黙って消えた。2026-11-28 のレビュー）。
        /// </summary>
        private void Lock(bool locked)
        {
            foreach (var box in new[] { _to, _cc, _bcc, _subject, _body }) box.IsReadOnly = locked;
            _account.IsEnabled = !locked;
            if (_attach != null) _attach.IsEnabled = !locked;
            _files.IsEnabled = !locked;
            AllowDrop = !locked;
        }

        /// <summary>送っている・保存している間（押せなくし、知らせを出す）。</summary>
        public void Busy(string text)
        {
            _busy = true;
            Lock(true);
            _send.IsEnabled = _save.IsEnabled = false;
            _status.Foreground = MailListView.Brush("TextMuted");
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

        /// <summary>送れた・保存できた（確かめずに閉じる）。</summary>
        public void Finish()
        {
            _busy = false;
            _done = true;
            Close();
        }

        private void PickFiles()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "添付するファイル" };
            if (dialog.ShowDialog(this) != true) return;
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
            if (_files.Children.Count == 0) _files.Children.Add(new TextBlock { Text = "（ファイルをこの窓へドラッグしても添付できる）", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
        }

        private static UIElement Chip(string name, Action remove)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 2) };
            panel.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            var x = new TextBlock { Text = " ×", Cursor = Cursors.Hand, Foreground = Brushes.IndianRed, VerticalAlignment = VerticalAlignment.Center, ToolTip = "添付から外す" };
            x.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                remove();
            };
            panel.Children.Add(x);
            return panel;
        }
    }
}
