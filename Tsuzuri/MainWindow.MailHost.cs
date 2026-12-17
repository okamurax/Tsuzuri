using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 自前のメーラーの出し入れ（2026-11-29。利用者の判断。前は COM のエクスプローラの3つ目のタブ「メール」）。
    // 2026-12-04 から独立したウィンドウ（Views/AppWindow。アプリに1つ。MainWindow.AppWindows.cs。利用者の判断）。左下のつまみの上から2つ目で出す（つまみは出す・前に出す。閉じるのはウィンドウの ×・光っているつまみ。キー Alt+M は 2026-12-08 にやめた。利用者の判断: 使っていない）。
    // メールを書く画面・写しを見る画面・大きく見る画面は、メーラーのウィンドウの中に出す（2026-12-07 から左右に並べる。利用者の判断: 1つ目はウィンドウの右半分（左半分は一覧のまま）、
    // 2つ目は左半分（一覧は隠れる）。右のを閉じると左のが右へ移る。出せるのは2つまで。前は一覧の上に1つだけ重ねていた）。中身は Mail/MailLink.cs と Views/MailListView.cs。
    public partial class MainWindow
    {
        /// <summary>メーラーのウィンドウ（初めて出すときに作る）。</summary>
        private static AppWindow _mailWindow;

        /// <summary>メーラーのウィンドウの中身（左右の2列。一覧（_mailRoot）と、書く画面・見る画面の枠を置く）。</summary>
        private static Grid _mailLayers;

        /// <summary>上の段と一覧（画面を2つ出している間は隠す）。</summary>
        private static FrameworkElement _mailRoot;

        /// <summary>出している書く画面・見る画面（ComposeSession か SavedMailSession）。[0] が右半分（先に開いた方）、[1] が左半分。</summary>
        private static readonly System.Collections.Generic.List<object> _mailPanes = new System.Collections.Generic.List<object>();

        /// <summary>画面ごとの枠（並べ替えても枠ごと列を替えるだけで、中身（WebView2・エディタ）を付け替えない）。</summary>
        private static readonly System.Collections.Generic.Dictionary<object, Border> _mailPaneFrames = new System.Collections.Generic.Dictionary<object, Border>();

        /// <summary>メーラーのウィンドウの中で最後に触った画面（_mailPanes のどれか。一覧なら null）。AI に渡す「このメール」などを決める。</summary>
        private static object _mailTouched;

        /// <summary>メーラーのウィンドウを出しているか（しまっていても出しているうち）。</summary>
        internal static bool MailOpen
        {
            get { return _mailWindow != null && _mailWindow.IsShown; }
        }

        /// <summary>自前のメーラー（2026-11-28。SPEC 23章。2026-11-29 からつまみ（2026-12-07 から上から2つ目））。初めて出したときに作る。</summary>
        private static Tsuzuri.Mail.MailLink Mail;   // アプリに1つ（2026-12-04 から独立したウィンドウ）

        internal static void ShowMail(bool activate)
        {
            var created = Mail == null;
            if (created) MeasureSideTab("メーラー（作る）");
            EnsureMail();
            AppCore.ShowAppWindow(_mailWindow, activate);
            if (created || !_mailRefreshed)
            {
                _mailRefreshed = true;
                Mail.Refresh(false);   // 初めて出したときに読む
            }
        }

        private static bool _mailRefreshed;

        /// <summary>メーラーの知らせ（ウィンドウの下の行。まだ無ければエディタのステータスバー）。</summary>
        private static void MailStatus(string message)
        {
            if (_mailWindow != null && _mailWindow.IsShown) _mailWindow.Status(message);
            else
            {
                var editor = Editor();
                if (editor != null) editor.Status(message);
            }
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

        /// <summary>メーラーを作って、上の段（題と「新規作成」「設定」）と一緒にメーラーのウィンドウに入れる（初めて出すとき）。</summary>
        private static void EnsureMail()
        {
            if (Mail != null) return;
            Mail = new Tsuzuri.Mail.MailLink(() => DialogOwnerFor(_mailWindow));   // ダイアログはメーラーのウィンドウの前に
            Mail.ComposeHost = (accounts, draft) => ShowCompose(accounts, draft);   // 書く画面は、メーラーのウィンドウの中に出す（左右に並べる。MainWindow.MailCompose.cs）
            Mail.ComposeBusy = () => _compose != null;   // 書く画面を出せないときは、返信の元のメールも出さない
            Mail.CalendarRequested += (account, message, date) => RegisterMailOnCalendar(account, message, date);   // 読む欄の「カレンダーに登録」（MainWindow.ScheduleMail.cs）
            Mail.LargeRequested += (request, message, heading) => OpenLargeMail(request, message, heading);   // 一覧のメールをダブルクリック: メーラーのウィンドウの中に大きく見る（2026-12-03）
            // 列の幅は app.json に覚え、次に出したとき・次の起動で戻す（2026-11-29。全部の画面で共有）
            Mail.View.SetColumns(AppCore.Settings.MailFolderWidth, AppCore.Settings.MailListWidth);
            Mail.View.ColumnsChanged += (folder, list) =>
            {
                AppCore.Settings.MailFolderWidth = Math.Floor(folder);
                AppCore.Settings.MailListWidth = Math.Floor(list);
                AppCore.Settings.Save();
            };
            // フォルダの開き方も覚える（2026-12-10。全部の画面で共有）
            Mail.View.SetFolderTree(AppCore.Settings.MailOpenFolders, AppCore.Settings.MailClosedFolders);
            Mail.View.FolderTreeChanged += (open, closed) =>
            {
                AppCore.Settings.MailOpenFolders = open.Count > 0 ? open : null;
                AppCore.Settings.MailClosedFolders = closed.Count > 0 ? closed : null;
                AppCore.Settings.Save();
            };
            // 読む欄の上の星付きと下書きの段の高さも覚える（2026-11-30）
            Mail.View.SetPinnedHeight(AppCore.Settings.MailPinnedHeight);
            Mail.View.PinnedChanged += height =>
            {
                AppCore.Settings.MailPinnedHeight = Math.Floor(height);
                AppCore.Settings.Save();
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
                Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("SidebarTextActive"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0),
            });
            var top = new Border
            {
                Height = 32,   // 下の線を含む。左のアウトライン・カレンダーの上の段とそろえる（2026-12-03 の利用者の指摘。前は 36）
                BorderBrush = (System.Windows.Media.Brush)Application.Current.FindResource("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 8, 0),
                Child = bar,
            };
            DockPanel.SetDock(top, Dock.Top);
            var root = new DockPanel();
            root.Children.Add(top);
            root.Children.Add(Mail.View);
            // 左右の2列。一覧は画面を出していなければ2列にまたがる（LayoutMailPanes）
            _mailLayers = new Grid();
            _mailLayers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _mailLayers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _mailRoot = root;
            Grid.SetColumnSpan(root, 2);
            _mailLayers.Children.Add(root);
            root.PreviewMouseDown += delegate { _mailTouched = null; };
            root.AddHandler(UIElement.GotFocusEvent, new RoutedEventHandler(delegate { _mailTouched = null; }), true);   // 中の WebView2 を押したときも（2026-12-07 のレビュー）
            root.IsKeyboardFocusWithinChanged += (sender, e) =>
            {
                if ((bool)e.NewValue) _mailTouched = null;
            };
            _mailWindow = AppCore.CreateAppWindow("メール — Tsuzuri", _mailLayers, "mail");
            Mail.Host = _mailWindow;   // 見回りとつなぎは、このウィンドウが閉じたら止める（エディタの画面を閉じても止めない）
            // × は、書く画面を出していれば書く画面の「閉じる」と同じ（書いた中身があれば捨てるか尋ねる）。見る画面は閉じてから隠す
            _mailWindow.CanHide = () =>
            {
                if (_compose != null && !_compose.View.RequestClose()) return false;
                foreach (var saved in SavedMails.ToList()) EndSavedMail(saved, false);
                return true;
            };
            // Ctrl+S: 書く画面を出していれば、書いている中身を作業用のフォルダに書く（2026-11-29 のレビュー。前は本体の Ctrl+S で）
            _mailWindow.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control || _compose == null) return;
                e.Handled = true;
                _compose.View.Note(SaveComposeWork() ? "書きかけを手元に書きました（落ちても残ります。サーバーに残すなら「下書きに保存」）" : "書きかけを手元に書けませんでした");
            };
        }

        /// <summary>書く画面・見る画面の中身。</summary>
        private static FrameworkElement MailPaneView(object pane)
        {
            var compose = pane as ComposeSession;
            return compose != null ? (FrameworkElement)compose.View : ((SavedMailSession)pane).View;
        }

        /// <summary>
        /// 書く画面・見る画面を出す（2026-12-07）。1つ目は右半分、2つ目は左半分。もう2つ出していれば、見る画面のうち最後に触っていない方（同じなら先に開いた方）を閉じて場所を空ける
        /// （書く画面は1通までなので、見る画面が必ず1つはある）。出した画面を、最後に触った画面にする（キー入力も移す）。
        /// </summary>
        /// <param name="right">右半分（先頭）に入れる（今ある画面は左へ。一覧から大きく見る画面を出すとき。2026-12-07）。</param>
        private static void AddMailPane(object pane, bool right = false)
        {
            if (_mailPanes.Count >= 2)
            {
                var saved = SavedMails.ToList();
                var old = saved.FirstOrDefault(each => each != _mailTouched) ?? saved.FirstOrDefault();
                if (old != null) EndSavedMail(old, false);
            }
            var frame = new Border
            {
                Background = (System.Windows.Media.Brush)Application.Current.FindResource("PageBackground"),
                BorderBrush = (System.Windows.Media.Brush)Application.Current.FindResource("BorderBrushSoft"),
                BorderThickness = new Thickness(1, 0, 0, 0),
                Focusable = false,
                Child = MailPaneView(pane),
            };
            KeyboardNavigation.SetTabNavigation(frame, KeyboardNavigationMode.Cycle);
            frame.PreviewMouseDown += delegate { _mailTouched = pane; };
            // 本文の HTML（WebView2。別の窓なので PreviewMouseDown は来ない）を押したときも、キー入力が入れば触ったことにする（2026-12-07 のレビュー）
            frame.AddHandler(UIElement.GotFocusEvent, new RoutedEventHandler(delegate { _mailTouched = pane; }), true);
            frame.IsKeyboardFocusWithinChanged += (sender, e) =>
            {
                if ((bool)e.NewValue) _mailTouched = pane;
            };
            _mailPaneFrames[pane] = frame;
            _mailLayers.Children.Add(frame);
            if (right) _mailPanes.Insert(0, pane);
            else _mailPanes.Add(pane);
            _mailTouched = pane;
            LayoutMailPanes();
            AppCore.PaintTabs();
        }

        /// <summary>書く画面・見る画面を外す（中身の後始末は呼ぶ側）。残った画面を右へ寄せる。外した画面にキー入力があれば、残った画面（無ければ一覧）へ移す。</summary>
        private static void RemoveMailPane(object pane)
        {
            Border frame;
            // キー入力がこの画面にあったか（本文の HTML の中だと WPF からは見えないので、最後に触った画面だったかでも見る）
            var hadFocus = _mailPaneFrames.TryGetValue(pane, out frame) && (frame.IsKeyboardFocusWithin || _mailTouched == pane);
            _mailPanes.Remove(pane);
            if (frame != null)
            {
                frame.Child = null;
                _mailLayers.Children.Remove(frame);
                _mailPaneFrames.Remove(pane);
            }
            var rest = _mailPanes.LastOrDefault();
            if (_mailTouched == pane) _mailTouched = rest;
            LayoutMailPanes();
            AppCore.PaintTabs();
            if (!hadFocus || _mailWindow == null || !_mailWindow.IsActive) return;   // しまうときに、メーラーを前に出さない（2026-12-07 のレビュー）
            var composeRest = rest as ComposeSession;   // 書く画面の枠（DockPanel）はキーを受けないので、本文のエディタへ（2026-12-07 の安定性のレビュー）
            if (composeRest != null) composeRest.Editor.TextArea.Focus();
            else if (rest != null) Keyboard.Focus(MailPaneView(rest));
            else if (Mail != null) Keyboard.Focus(Mail.View);
        }

        /// <summary>画面の並びを列に映す（[0] は右、[1] は左。2つなら一覧を隠す。1つなら一覧は左半分、無ければ全体）。</summary>
        private static void LayoutMailPanes()
        {
            if (_mailLayers == null) return;
            for (var i = 0; i < _mailPanes.Count; i++)
            {
                Border frame;
                if (_mailPaneFrames.TryGetValue(_mailPanes[i], out frame)) Grid.SetColumn(frame, i == 0 ? 1 : 0);
            }
            Grid.SetColumnSpan(_mailRoot, _mailPanes.Count > 0 ? 1 : 2);
            // 隠すのは画面を2つ出している間だけ（一覧の中身はそのまま残し、閉じると戻る）
            _mailRoot.Visibility = _mailPanes.Count > 1 ? Visibility.Hidden : Visibility.Visible;
            if (_mailPanes.Count > 1 && _mailTouched == null) _mailTouched = _mailPanes[_mailPanes.Count - 1];
        }
    }
}
