using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 本文の左下のつまみで出すアプリの独立したウィンドウ（2026-12-04。SPEC 4章。利用者の判断: つまみで出すものは、押すと最初から独立したウィンドウで開く。
    // エディタの画面とは結びつけず、AI にはエディタの情報と別に「開いているアプリ」の情報として渡す）。
    // ランチャー（launcher）・カレンダー（calendar）・メーラー（mail）・COM のエクスプローラ（com）・図エディタ（drawing）・セッションの切り替え（sessions。2026-12-05）。どれもアプリに1つで、どの画面のつまみから出しても同じウィンドウ。
    // 中身の状態（一覧・選んだもの・開いている図など）もアプリに1つ（static）。つまみ・Alt+キーは「出す（出していれば前に出す）」で、閉じるのはウィンドウの ×（隠すだけ）。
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
            };
            AppWindows[key] = window;
            return window;
        }

        /// <summary>
        /// つまみ・Alt+キー: 出していれば（しまって（最小化して）いなければ）しまう（ウィンドウの × と同じ。2026-12-04。利用者の希望: もう一度押したらしまう）。
        /// 出していない・しまっているなら show で出す（前に出す）。しまったら true。
        /// </summary>
        private static bool HideIfShown(AppWindow window)
        {
            if (window == null || !window.IsVisible || window.WindowState == WindowState.Minimized) return false;
            window.Close();   // AppWindow は × で隠すだけ（CanHide が断れば隠さない）
            return true;
        }

        /// <summary>アプリのウィンドウを出す。activate が false なら前に出さない（起動したときに戻す）。</summary>
        private static void ShowAppWindow(AppWindow window, bool activate)
        {
            if (window == null) return;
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
            if (_sessions != null && _sessions.Filer != null) _sessions.Filer.Stop();   // セッションの切り替えの右のファイラーの検索を止める
            foreach (var window in AppWindows.Values.ToList())
            {
                window.Ending = true;
                window.Close();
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
        }
    }
}
