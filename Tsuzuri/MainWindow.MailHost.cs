using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 自前のメーラーの出し入れ（2026-11-29。利用者の判断。前は COM のエクスプローラの3つ目のタブ「メール」）。
    // 2026-12-04 から独立したウィンドウ（Views/AppWindow。アプリに1つ。MainWindow.AppWindows.cs。利用者の判断）。本文の左下のつまみの一番上・Alt+M で出す（出していれば前に出す。閉じるのはウィンドウの ×）。
    // メールを書く画面・写しを見る画面・大きく見る画面は、メーラーのウィンドウの中に重ねて出す（_mailOverlay。前は本文の場所を覆っていた）。中身は Mail/MailLink.cs と Views/MailListView.cs。
    public partial class MainWindow
    {
        /// <summary>メーラーのウィンドウ（初めて出すときに作る）。</summary>
        private static AppWindow _mailWindow;

        /// <summary>メーラーのウィンドウの中で、一覧の上に重ねる所（メールを書く画面・写しを見る画面・大きく見る画面）。</summary>
        private static Border _mailOverlay;

        /// <summary>メーラーのウィンドウを出しているか（しまっていても出しているうち）。</summary>
        private static bool MailOpen
        {
            get { return _mailWindow != null && _mailWindow.IsVisible; }
        }

        /// <summary>つまみ・Alt+M: メーラーのウィンドウを出す（出していれば前に出す）。</summary>
        private void ToggleMail()
        {
            if (HideIfShown(_mailWindow)) return;   // 書く画面を出していれば、書く画面の「閉じる」と同じ
            ShowMail(true);
        }

        private void ShowMail(bool activate)
        {
            var created = Mail == null;
            if (created) MeasureSideTab("メーラー（作る）");
            EnsureMail();
            ShowAppWindow(_mailWindow, activate);
            if (created || !_mailRefreshed)
            {
                _mailRefreshed = true;
                Mail.Refresh(false);   // 初めて出したときに読む
            }
        }

        private static bool _mailRefreshed;

        /// <summary>メーラーの知らせ（ウィンドウの下の行。まだ無ければエディタのステータスバー）。</summary>
        private void MailStatus(string message)
        {
            if (_mailWindow != null && _mailWindow.IsVisible) _mailWindow.Status(message);
            else Status(message);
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

        /// <summary>メーラーを作って、上の段（題と「新規作成」「設定」）と一緒にメーラーのウィンドウに入れる（初めて出すとき）。</summary>
        private void EnsureMail()
        {
            if (Mail != null) return;
            Mail = new Tsuzuri.Mail.MailLink(() => _mailWindow != null && _mailWindow.IsVisible ? (Window)_mailWindow : (Window)(FrontWindow() ?? this));   // ダイアログはメーラーのウィンドウの前に
            Mail.ComposeHost = (accounts, draft) => (FrontWindow() ?? this).ShowCompose(accounts, draft);   // 書く画面は、メーラーのウィンドウの中に重ねて出す（MainWindow.MailCompose.cs）
            Mail.CalendarRequested += (account, message, date) => (FrontWindow() ?? this).RegisterMailOnCalendar(account, message, date);   // 読む欄の「カレンダーに登録」（MainWindow.ScheduleMail.cs）
            Mail.LargeRequested += (request, message, heading) => (FrontWindow() ?? this).OpenLargeMail(request, message, heading);   // 一覧のメールをダブルクリック: メーラーのウィンドウの中に大きく見る（2026-12-03）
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
            // 一覧の上に、書く画面・見る画面を重ねる所
            _mailOverlay = new Border { Visibility = Visibility.Collapsed, Background = (System.Windows.Media.Brush)FindResource("PageBackground"),
                                        Focusable = false };
            KeyboardNavigation.SetTabNavigation(_mailOverlay, KeyboardNavigationMode.Cycle);
            var layers = new Grid();
            layers.Children.Add(root);
            layers.Children.Add(_mailOverlay);
            _mailWindow = CreateAppWindow("メール — Tsuzuri", layers, "mail");
            // × は、書く画面を出していれば書く画面の「閉じる」と同じ（書いた中身があれば捨てるか尋ねる）。見る画面は閉じてから隠す
            _mailWindow.CanHide = () =>
            {
                if (_compose != null && !_compose.View.RequestClose()) return false;
                if (_savedMail != null) (FrontWindow() ?? this).EndSavedMail(_savedMail, false);
                return true;
            };
            // Ctrl+S: 書く画面を出していれば、書いている中身を作業用のフォルダに書く（2026-11-29 のレビュー。前は本体の Ctrl+S で）
            _mailWindow.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control || _compose == null) return;
                e.Handled = true;
                _compose.View.Note((FrontWindow() ?? this).SaveComposeWork() ? "書きかけを手元に書きました（落ちても残ります。サーバーに残すなら「下書きに保存」）" : "書きかけを手元に書けませんでした");
            };
        }
    }
}
