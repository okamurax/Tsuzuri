using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Tsuzuri.Mail;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 自前のメーラーのアドレス帳の窓（2026-12-10。利用者の希望: 送ると相手に名前が見えるので、名前とアドレスを登録したいだけ。テキストに 1 行 1 人でよい）。
    /// 1 つの大きな欄に、mail-addresses.txt の字をそのまま出して直す。「保存」で書く。読めない行があれば、行の番号を見せて、そのまま保存するかを尋ねる（読めない行は使わない）。
    /// </summary>
    public sealed class MailAddressBookWindow : Window
    {
        private readonly TextBox _text;
        private readonly string _original;

        /// <summary>保存した。</summary>
        public bool Saved { get; private set; }

        public MailAddressBookWindow(string text)
        {
            Title = "アドレス帳";
            Width = 620;
            Height = 560;
            MinWidth = 420;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            DarkUi.Prepare(this);

            var save = new Button { Content = "保存", Margin = new Thickness(8, 0, 0, 0) };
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

            var note = DarkUi.Note("1 行に 1 人。「名前 <アドレス>」「名前, アドレス」「アドレス, 名前」のどれでもよい（名前は送ったときに相手に見える）。# で始まる行は覚え書き。"
                                   + "宛先に打ち始めると、ここの人を先に出す。");
            note.Margin = new Thickness(16, 12, 16, 8);
            DockPanel.SetDock(note, Dock.Top);

            _text = new TextBox
            {
                Text = text ?? string.Empty,
                AcceptsReturn = true,
                AcceptsTab = true,
                TextWrapping = TextWrapping.NoWrap,
                VerticalContentAlignment = VerticalAlignment.Top,   // 共通の見た目は 1 行の欄に合わせて真ん中なので、上から書く
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas, Meiryo UI"),
                FontSize = 13,
                Margin = new Thickness(16, 0, 16, 12),
                Padding = new Thickness(6),
            };

            var dock = new DockPanel();
            dock.Children.Add(foot);
            dock.Children.Add(note);
            dock.Children.Add(_text);
            Content = dock;
            _original = _text.Text;
            // 直したまま「やめる」・Esc・× で閉じるときは、捨ててよいかを尋ねる（黙って捨てない。2026-12-10 のレビュー）
            Closing += (sender, e) =>
            {
                if (Saved || _text.Text == _original) return;
                var answer = Dialog.Show(this, "直した中身を保存せずに閉じますか？", "アドレス帳", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) e.Cancel = true;
            };
            Loaded += delegate
            {
                _text.Focus();
                _text.CaretIndex = _text.Text.Length;
            };
        }

        private void Save()
        {
            var bad = new List<int>();
            var entries = MailAddresses.ParseBook(_text.Text, bad);
            if (bad.Count > 0)
            {
                var lines = string.Join("、", bad.Take(10).Select(line => line + " 行目")) + (bad.Count > 10 ? " ほか" : string.Empty);
                var answer = Dialog.Show(this, "読めない行があります（" + lines + "。アドレスが無いか、1 行に 2 つある）。\n読めない行は使いません。このまま保存しますか？",
                                         "アドレス帳", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;
            }
            try
            {
                MailSettings.SaveAddressBook(_text.Text);
            }
            catch (Exception ex)
            {
                Dialog.Show(this, "保存できませんでした（" + ex.Message + "）", "アドレス帳");
                return;
            }
            Saved = true;
            Close();
        }
    }
}
