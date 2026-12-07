using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: つまみで出すアプリの独立したウィンドウ（2026-12-04。SPEC 4章。利用者の判断: つまみで出すものは、押すと最初から独立したウィンドウで開く。
    // エディタの画面とは結びつけず、AI にはエディタの情報と別に「開いているアプリ」の情報として渡す）。
    // ランチャー（launcher）・カレンダー（calendar）・メーラー（mail）・COM のエクスプローラ（com）・図エディタ（drawing）・セッションの切り替え（sessions。2026-12-05）。どれもアプリに1つで、どの画面のつまみから出しても同じウィンドウ。
    // 中身の状態（一覧・選んだもの・開いている図など）もアプリに1つ（static）。つまみ・Alt+キーは「出す（出していれば前に出す）」で、閉じるのはウィンドウの × かつまみの右クリック（隠すだけ）。
    // 位置・大きさ・出していたかは app.json の appWindows に覚え、次の起動で戻す。どのウィンドウを最後に触ったかを覚え、AI に渡す（「これ」などを解くため）。
    public partial class MainWindow
    {
        /// <summary>作ったアプリのウィンドウ（キーごと）。</summary>
        private static readonly Dictionary<string, AppWindow> AppWindows = new Dictionary<string, AppWindow>();

        /// <summary>
        /// 利用者が最後に触った（前に出した）ウィンドウ（2026-12-04）。"editor"（エディタの画面）・"launcher"・"calendar"・"mail"・"com"・"drawing"。
        /// AI の欄で話しかけるとエディタの窓に移るので、AI の欄の端末に移る前の分を覚えておく（エディタの窓に戻ったのが AI の欄に入るためなら、エディタにしない）。
        /// </summary>
        private static string _lastTouchedApp = "editor";

        /// <summary>アプリのウィンドウを作る（初めて出すとき）。出した・隠したら全部の画面のつまみを塗り直し、前に出たら最後に触ったものとして覚える。</summary>
        private AppWindow CreateAppWindow(string title, UIElement content, string key, bool touched = true)
        {
            var window = new AppWindow(title, content, _settings.AppWindowOf(key), _settings.Save);
            window.ShownChanged += delegate
            {
                foreach (var other in OpenWindows) other.PaintSideTabs();
                if (!window.IsVisible && _lastTouchedApp == key) _lastTouchedApp = "editor";
            };
            // touched が false なら、最後に触ったものに数えない（セッションの切り替え。AI に頼む相手ではないため。2026-12-05）
            if (touched) window.Activated += delegate { _lastTouchedApp = key; };
            // しまった（最小化）ら、隠したときと同じくエディタに戻す（利用者には見えていないため。2026-12-04 のレビュー）
            window.StateChanged += delegate
            {
                if (window.WindowState == WindowState.Minimized && _lastTouchedApp == key) _lastTouchedApp = "editor";
                foreach (var other in OpenWindows) other.PaintSideTabs();   // しまった・戻したら、つまみの色も（2026-12-07 のレビュー）
            };
            // 左下のつまみ（2026-12-07。押すと、そのアプリのウィンドウをこのウィンドウの場所に呼んでくる）
            var tabs = new AppSideTabs(key);
            tabs.Clicked += target => SummonApp(target, window);
            tabs.RightClicked += CloseApp;
            tabs.HoverChanged += PaintAppTabs;
            window.SetTabs(tabs);
            AppTabs.Add(tabs);
            AppWindows[key] = window;
            PaintAppTabs();
            tabs.SetBadge(Tsuzuri.Mail.MailBadge.Label(Tsuzuri.Mail.MailBadge.Shared.Total));
            return window;
        }

        /// <summary>アプリのウィンドウの左下のつまみ（ウィンドウごとに1つ）。</summary>
        private static readonly List<AppSideTabs> AppTabs = new List<AppSideTabs>();

        /// <summary>つまみで出すアプリの呼び名（つまみの説明に使う）。</summary>
        private static string AppName(string key)
        {
            switch (key)
            {
                case "editor": return "エディタ";
                case "mail": return "メール";
                case "calendar": return "カレンダー";
                case "launcher": return "ランチャー";
                case "com": return "COM のエクスプローラ";
                case "drawing": return "図エディタ";
                case "sessions": return "セッションの切り替え";
                default: return key;
            }
        }

        /// <summary>そのアプリのウィンドウを出しているか（エディタのつまみの色と同じ見分け）。</summary>
        private static bool AppShown(string key)
        {
            switch (key)
            {
                case "editor": return OpenWindows.Any(window => window.IsOnScreen && window.WindowState != WindowState.Minimized);
                case "mail": return MailOpen;
                case "calendar": return CalendarOnTop;
                case "launcher": return LauncherShown;
                case "com": return ComExplorerOpen;
                case "drawing": return DrawingShown;
                case "sessions": return SessionsShown;
                default: return false;
            }
        }

        /// <summary>どのウィンドウのつまみも塗り直す（出した・隠した・マウスが載った）。エディタの画面のつまみも同じ（2026-12-07）。</summary>
        private static void PaintAppTabs()
        {
            foreach (var tabs in AppTabs)
            {
                var owner = tabs.Owner;
                tabs.Paint(AppShown, key => AppTabTip(key, owner));
            }
        }

        /// <summary>つまみの説明。owner はつまみを置いたウィンドウ。</summary>
        private static string AppTabTip(string key, string owner)
        {
            if (key == "exit") return "Tsuzuri を終了する（ツールバーの「終了」と同じ。保存していない文書があれば尋ねる）";
            var where = key == "editor" ? "エディタの画面" : AppName(key) + "のウィンドウ";
            var close = key == "editor" ? "右クリックで、前に出ているエディタの画面を閉じる（その画面の × と同じ。最後の画面なら Tsuzuri を終える）" : "右クリックで閉じる（ウィンドウの × と同じ）";
            if (key == owner) return "このウィンドウ（" + AppName(key) + "）。" + close;
            var tip = AppName(key) + "をここに出す（" + where + "を、このウィンドウと同じ場所・大きさに移して前に出す。このウィンドウは閉じずに後ろに残る）。" + close;
            return key == "mail" ? tip + MailBadgeTip() : tip;
        }

        /// <summary>
        /// つまみを押した（2026-12-07。利用者の判断）: key のアプリのウィンドウを、from と同じ場所・大きさ（最大化も）に移して前に出す。
        /// ウィンドウはアプリに1つのままで、別の場所にあればそこからいなくなる。from は閉じずに後ろに残す（書きかけのメールなどを捨てるか尋ねないように）。
        /// 自分のつまみは何もしない。まだ作っていなければ、覚えの位置を from に合わせてから作る。
        /// 同じ日から、エディタの画面にも同じつまみがあり（from がエディタの画面）、エディタ（"editor"。前に出ている画面を呼んでくる）と「終了」（"exit"）もつまみにある。
        /// </summary>
        private void SummonApp(string key, Window from)
        {
            if (key == "exit")
            {
                (FrontWindow() ?? this).CloseAllWindows();
                return;
            }
            if (key == "editor")
            {
                if (from is MainWindow) return;   // エディタの画面の自分のつまみ
                SummonEditor(from);
                return;
            }
            AppWindow target;
            AppWindows.TryGetValue(key, out target);
            if (target == from) return;
            var bounds = from.WindowState == WindowState.Normal ? new Rect(from.Left, from.Top, from.ActualWidth, from.ActualHeight) : from.RestoreBounds;
            var maximized = from.WindowState == WindowState.Maximized;
            if (bounds.IsEmpty || double.IsNaN(bounds.Left)) return;
            if (target != null)
            {
                if (target.WindowState != WindowState.Normal) target.WindowState = WindowState.Normal;
                target.Left = bounds.Left;
                target.Top = bounds.Top;
                target.Width = bounds.Width;
                target.Height = bounds.Height;
                if (maximized && target.IsVisible) target.WindowState = WindowState.Maximized;
            }
            else
            {
                var state = _settings.AppWindowOf(key);
                state.Left = Math.Floor(bounds.Left);
                state.Top = Math.Floor(bounds.Top);
                state.Width = Math.Floor(bounds.Width);
                state.Height = Math.Floor(bounds.Height);
                state.Maximized = maximized;
            }
            var front = FrontWindow() ?? this;
            switch (key)
            {
                case "mail": front.ShowMail(true); break;
                case "calendar": front.ShowCalendarWindow(true); break;
                case "launcher": front.ShowLauncherWindow(true); break;
                case "com": front.ShowComExplorer(true); break;
                case "drawing": front.ShowDrawingWindow(); break;
                case "sessions": front.ShowSessions(true); break;
            }
            // 隠していたウィンドウは、出してから最大化する（隠したまま最大化すると、出したときに元の画面で最大化することがある）
            if (target != null && maximized && target.IsVisible && target.WindowState != WindowState.Maximized) target.WindowState = WindowState.Maximized;
        }

        /// <summary>
        /// つまみを右クリックした（2026-12-07。利用者の希望）: そのアプリのウィンドウを閉じる（ウィンドウの × と同じ。アプリのウィンドウは隠すだけで、書きかけのメールなどは × と同じに尋ねる）。
        /// エディタは、前に出ているエディタの画面を閉じる（その画面の × と同じ。最後の画面なら Tsuzuri を終える。保存していない文書があれば尋ねる）。出していなければ何もしない。
        /// </summary>
        private static void CloseApp(string key)
        {
            if (key == "exit") return;
            if (key == "editor")
            {
                var editor = FrontWindow();
                if (editor != null) editor.Close();
                return;
            }
            AppWindow window;
            if (!AppWindows.TryGetValue(key, out window) || window == null || window.IsClosed || !window.IsVisible) return;
            if (window.IsClosing)   // もう × の確かめを尋ねている（もう一度 Close すると例外）
            {
                window.Activate();
                return;
            }
            window.Close();   // AppWindow は × で隠すだけ（CanHide が断れば隠さない）
        }

        /// <summary>
        /// アプリのウィンドウのつまみ「エディタ」: 前に出ているエディタの画面を、from と同じ場所・大きさ（最大化も）に移して前に出す（2026-12-07）。
        /// ほかの画面（画面のタブ）は、切り替えたときにこの画面の場所に合わせて出る（BringForward の PlaceLike）。
        /// </summary>
        private void SummonEditor(Window from)
        {
            var editor = FrontWindow() ?? this;
            var bounds = from.WindowState == WindowState.Normal ? new Rect(from.Left, from.Top, from.ActualWidth, from.ActualHeight) : from.RestoreBounds;
            if (!bounds.IsEmpty && !double.IsNaN(bounds.Left))
            {
                if (editor.WindowState != WindowState.Normal) editor.WindowState = WindowState.Normal;
                editor.Left = bounds.Left;
                editor.Top = bounds.Top;
                editor.Width = bounds.Width;
                editor.Height = bounds.Height;
                if (from.WindowState == WindowState.Maximized) editor.WindowState = WindowState.Maximized;
            }
            else if (editor.WindowState == WindowState.Minimized) editor.WindowState = WindowState.Normal;
            editor.Activate();
            // エディタを最後に触ったものにする（前に出たエディタの窓の AI の欄で話しかけたとき、後ろに残ったアプリを「これ」にしないように。2026-12-07 のレビュー）
            _lastTouchedApp = "editor";
            _caretInCompose = false;
        }

        /// <summary>
        /// つまみ・Alt+キー: 出していれば（しまって（最小化して）いなければ）しまう（ウィンドウの × と同じ。2026-12-04。利用者の希望: もう一度押したらしまう）。
        /// 出していない・しまっているなら show で出す（前に出す）。しまったら true。
        /// </summary>
        private static bool HideIfShown(AppWindow window)
        {
            if (window == null || window.IsClosed || !window.IsVisible || window.WindowState == WindowState.Minimized) return false;
            if (window.IsClosing)   // もう × の確かめを尋ねている（もう一度 Close すると例外。2026-12-07 の安定性のレビュー）
            {
                window.Activate();
                return true;
            }
            window.Close();   // AppWindow は × で隠すだけ（CanHide が断れば隠さない）
            return true;
        }

        /// <summary>アプリのウィンドウを出す。activate が false なら前に出さない（起動したときに戻す）。</summary>
        private static void ShowAppWindow(AppWindow window, bool activate)
        {
            if (window == null || window.IsClosed) return;
            if (activate)
            {
                window.Bring();
                return;
            }
            if (window.IsVisible) return;
            window.ShowActivated = false;
            window.Show();
            window.ShowActivated = true;
        }

        /// <summary>アプリを終えるとき（最後の画面を閉じるとき）。アプリのウィンドウを本当に閉じる（隠したウィンドウが残ると、アプリが終わらないため）。</summary>
        private static void CloseAppWindows()
        {
            CloseLauncherWindow();
            foreach (var window in AppWindows.Values.ToList())
            {
                window.Ending = true;
                if (!window.IsClosing && !window.IsClosed) window.Close();   // 確かめの最中なら、答えたあとに閉じ直す（AppWindow.OnClosing）
            }
            AppWindows.Clear();
        }

        /// <summary>
        /// 終えたときに出していたアプリのウィンドウを、窓が落ち着いてから前に出さずに出す（最初の画面が起動したときに1回。2026-12-04）。
        /// 図エディタは図を開いていないと出せないので戻さない。
        /// </summary>
        private void RestoreAppWindows()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_settings.AppWindowOf("launcher").Open) ShowLauncherWindow(false);
                if (_settings.AppWindowOf("com").Open) ShowComExplorer(false);
                if (_settings.AppWindowOf("calendar").Open) ShowCalendarWindow(false);
                if (_settings.AppWindowOf("mail").Open) ShowMail(false);
                if (_settings.AppWindowOf("sessions").Open) ShowSessions(false);
            }), DispatcherPriority.ApplicationIdle);
        }

        /// <summary>
        /// エディタの画面を押した・そこで打った（AI の欄の中は数えない。AI の欄で話しかけるのは、ほかのウィンドウを見ながらのことがあるため）。
        /// エディタを最後に触ったものにする（コンストラクタで PreviewMouseDown・PreviewKeyDown につなぐ）。
        /// </summary>
        private void NoteEditorTouched(object source)
        {
            var visual = source as System.Windows.Media.Visual;
            if (visual == null || ReferenceEquals(visual, AiPane) || AiPane.IsAncestorOf(visual)) return;
            _lastTouchedApp = "editor";
            _caretInCompose = false;   // 図エディタの「カーソル位置に挿入」は、エディタの文書へ（2026-12-07）
        }
    }
}
