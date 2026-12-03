using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Tsuzuri
{
    // MainWindow の一部: 自前のメーラーの出し入れ（2026-11-29。利用者の判断。前は COM のエクスプローラの3つ目のタブ「メール」）。
    // 本文の左下のつまみの一番上「メール」（2026-11-30 まで4つ目）・Alt+M で出し入れする。カレンダー・ランチャー・COM のエクスプローラと同じく本文の場所いっぱいに重ね、いつもどれか1つだけ。
    // 図エディタの上にも重ねられる（ランチャー・COM のエクスプローラと同じ）。外を押しても Esc でも閉じない。中身は Mail/MailLink.cs と Views/MailListView.cs。
    public partial class MainWindow
    {
        /// <summary>メーラーを出しているか。</summary>
        private bool MailOpen
        {
            get { return MailHost.Visibility == Visibility.Visible; }
        }

        private void ToggleMail()
        {
            if (ComposeBlocks()) return;   // 書く画面の下に隠れて見えないので、出し入れしない
            if (MailOpen) HideMail();
            else ShowMail();
        }

        private void ShowMail()
        {
            if (MailOpen) return;
            // カレンダー・ランチャー・COM のエクスプローラとはどれか1つだけ。予定の欄に読めない打ちかけがあれば、カレンダーを閉じられないので出さない
            if (_calendar != null && !CloseCalendar()) return;
            if (_launcher != null) CloseLauncher();
            HideComExplorer();
            MeasureSideTab(Mail == null ? "メーラー（作る）" : "メーラー（残しておいたもの）");
            EnsureMail();
            MailHost.Visibility = Visibility.Visible;
            PaintSideTabs();
            Mail.Refresh(false);   // 初めて出したときに読む
            // 覆われたエディタにキー入力が届かないよう、フォーカスをこちらへ移す（ランチャーと同じ。組み版のあとで）
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (MailOpen && !MailHost.IsKeyboardFocusWithin) Keyboard.Focus(MailHost);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void HideMail()
        {
            if (!MailOpen) return;
            NoteUi("画面 " + _windowNumber + " のメーラーを閉じた");
            var hadFocus = MailHost.IsKeyboardFocusWithin;
            MailHost.Visibility = Visibility.Collapsed;
            PaintSideTabs();
            // 中にキーボードがあったら、下（図エディタを出していればそれ、無ければエディタ）へ戻す
            if (hadFocus && _drawing != null) _drawing.View.FocusCanvas();
            else if (hadFocus && Active != null) Active.TextArea.Focus();
        }

        /// <summary>
        /// 画面の出し入れの記録 ui-log.txt（%LOCALAPPDATA%\Tsuzuri）に、何が起きたかと、どこから呼ばれたか（呼んだ順）を書く（2026-11-30。利用者の不具合:
        /// ごみ箱のメールを消す確かめのダイアログで画面がバラけてちらつき、メーラーが閉じてエディタに戻った。コードを読んでも分からなかったので、起きた順を残す）。
        /// メーラーを閉じた・前に出る画面が替わった・見えなくしていた画面がダイアログで前に出た・バラけた画面を隠し直した、を書く。100 KB を超えたら前の分を捨てる。
        /// </summary>
        internal static void NoteUi(string what)
        {
            try
            {
                var frames = new System.Diagnostics.StackTrace(1, false).GetFrames() ?? new System.Diagnostics.StackFrame[0];
                var names = new System.Collections.Generic.List<string>();
                foreach (var frame in frames)
                {
                    var method = frame.GetMethod();
                    if (method == null || method.DeclaringType == null) continue;
                    names.Add(method.DeclaringType.Name + "." + method.Name);
                    if (names.Count >= 12) break;
                }
                var path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "ui-log.txt");
                var info = new System.IO.FileInfo(path);
                if (info.Exists && info.Length > 100 * 1024) info.Delete();
                System.IO.File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + what + ": " + string.Join(" ← ", names) + "\n", new System.Text.UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 書けなくても続ける
            }
        }

        private void MailTab_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (e.ClickCount > 1) return;   // つい2度押しても、開いてすぐ閉じない
            ToggleMail();
        }

        /// <summary>メーラーを作って、上の段（題と「新規作成」「設定」）と一緒に MailHost に入れる（初めて出すとき）。</summary>
        private void EnsureMail()
        {
            if (Mail != null) return;
            Mail = new Tsuzuri.Mail.MailLink(() => this);
            Mail.ComposeHost = ShowCompose;   // 書く画面は、本文の場所を覆って出す（MainWindow.MailCompose.cs。2026-12-03 からアウトラインは覆わない）
            Mail.CalendarRequested += RegisterMailOnCalendar;   // 読む欄の「カレンダーに登録」（MainWindow.ScheduleMail.cs）
            Mail.LargeRequested += OpenLargeMail;   // 一覧のメールをダブルクリック: 本文の場所に大きく見る（MainWindow.ScheduleMail.cs。2026-12-03）
            // 列の幅は app.json に覚え、次に出したとき・次の起動で戻す（2026-11-29。全部の画面で共有）
            Mail.View.SetColumns(_settings.MailFolderWidth, _settings.MailListWidth);
            Mail.View.ColumnsChanged += (folder, list) =>
            {
                _settings.MailFolderWidth = Math.Floor(folder);
                _settings.MailListWidth = Math.Floor(list);
                _settings.Save();
            };
            // 読む欄の上の星付きと下書きの段の高さも覚える（2026-11-30）
            Mail.View.SetPinnedHeight(_settings.MailPinnedHeight);
            Mail.View.PinnedChanged += height =>
            {
                _settings.MailPinnedHeight = Math.Floor(height);
                _settings.Save();
            };
            var head = Mail.View.DetachHead();
            var bar = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(head, Dock.Right);
            bar.Children.Add(head);
            bar.Children.Add(new TextBlock
            {
                Text = "メール",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("SidebarTextActive"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0),
            });
            var top = new Border
            {
                Height = 32,   // 下の線を含む。左のアウトライン・右の AI の欄・カレンダーの上の段とそろえる（2026-12-03 の利用者の指摘。前は 36）
                BorderBrush = (System.Windows.Media.Brush)FindResource("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 8, 0),
                Child = bar,
            };
            DockPanel.SetDock(top, Dock.Top);
            var root = new DockPanel();
            root.Children.Add(top);
            root.Children.Add(Mail.View);
            MailHost.Child = root;
        }
    }
}
