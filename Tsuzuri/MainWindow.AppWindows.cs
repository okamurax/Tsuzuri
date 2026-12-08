using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: つまみで出すアプリの独立したウィンドウ（2026-12-04。一覧とつまみは 2026-12-08 から AppCore で、ここはエディタの画面の側の分。SPEC 4章。利用者の判断: つまみで出すものは、押すと最初から独立したウィンドウで開く。
    // エディタの画面とは結びつけず、AI にはエディタの情報と別に「開いているアプリ」の情報として渡す）。
    // ランチャー（launcher）・カレンダー（calendar）・メーラー（mail）・COM のエクスプローラ（com）・図エディタ（drawing）・セッションの切り替え（sessions。2026-12-05）。どれもアプリに1つで、どの画面のつまみから出しても同じウィンドウ。
    // 中身の状態（一覧・選んだもの・開いている図など）もアプリに1つ（static）。つまみ・Alt+キーは「出す（出していれば前に出す）」で、閉じるのはウィンドウの × かつまみの右クリック（隠すだけ）。
    // 位置・大きさ・出していたかは app.json の appWindows に覚え、次の起動で戻す。どのウィンドウを最後に触ったかを覚え、AI に渡す（「これ」などを解くため）。
    public partial class MainWindow
    {
        /// <summary>そのアプリのウィンドウを出しているか（エディタのつまみの色と同じ見分け）。</summary>
        internal static bool AppShown(string key)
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

        /// <summary>
        /// つまみで出すアプリのウィンドウを出して前に出す（AppCore.Summon から。位置は呼ぶ前に合わせてある）。
        /// どのアプリもエディタの画面に頼らずに作る（2026-12-08。組み替えの 1b）。
        /// </summary>
        internal static void ShowApp(string key)
        {
            switch (key)
            {
                case "mail": ShowMail(true); break;
                case "calendar": ShowCalendarWindow(true); break;
                case "launcher": ShowLauncherWindow(true); break;
                case "com": ShowComExplorer(true); break;
                case "drawing": ShowDrawingWindow(); break;
                case "sessions": ShowSessions(true); break;
            }
        }

        /// <summary>
        /// エディタの画面に頼むこと（文書を開く・エディタの知らせ）の頼み先。前に出ている画面、無ければ最初の画面（2026-12-08。組み替えの 1b）。
        /// アプリのウィンドウ（カレンダー・メーラーなど）の中身は、エディタの画面に頼らず作る。エディタにしかできないことだけ、ここで選んだ画面に頼む。
        /// </summary>
        internal static MainWindow Editor()
        {
            return FrontWindow() ?? OpenWindows.FirstOrDefault();
        }

        /// <summary>エディタの画面のステータスバーに知らせる（エディタの画面が無ければ何もしない）。</summary>
        private static void EditorStatus(string message)
        {
            var editor = Editor();
            if (editor != null) editor.Status(message);
        }

        /// <summary>画面の倍率（エディタの画面が無いときの図の描き直しに使う。前に出ているエディタの画面か、主のディスプレイの倍率）。</summary>
        private static double AppDpiScale()
        {
            var editor = Editor();
            if (editor != null) return VisualTreeHelper.GetDpi(editor).DpiScaleX;
            using (var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters()))
                return source.CompositionTarget != null ? source.CompositionTarget.TransformToDevice.M11 : 1.0;
        }

        /// <summary>アプリの画面のスレッド（エディタの画面に頼らずに、裏のスレッドから画面のことを頼む）。</summary>
        private static Dispatcher AppDispatcher
        {
            get { return Application.Current.Dispatcher; }
        }

        /// <summary>アプリのウィンドウから出すダイアログの持ち主（そのウィンドウを出していればそれ、無ければエディタの画面）。</summary>
        private static Window DialogOwnerFor(AppWindow window)
        {
            return window != null && window.IsVisible ? window : (Window)Editor();
        }

        /// <summary>つまみの「終了」。ツールバーの「終了」と同じ（全部の画面を閉じる）。</summary>
        internal static void ExitApp()
        {
            var window = FrontWindow() ?? OpenWindows.FirstOrDefault();
            if (window != null) window.CloseAllWindows();
        }

        /// <summary>つまみの「エディタ」の右クリック: 前に出ているエディタの画面を閉じる（その画面の × と同じ）。</summary>
        internal static void CloseFrontEditor()
        {
            var editor = FrontWindow();
            if (editor != null) editor.Close();
        }

        /// <summary>
        /// アプリのウィンドウのつまみ「エディタ」: 前に出ているエディタの画面を、from と同じ場所・大きさ（最大化も）に移して前に出す（2026-12-07）。
        /// ほかの画面（画面のタブ）は、切り替えたときにこの画面の場所に合わせて出る（BringForward の PlaceLike）。
        /// </summary>
        internal static void SummonEditor(Window from)
        {
            var editor = FrontWindow() ?? OpenWindows.FirstOrDefault();
            if (editor == null) return;
            var bounds = AppCore.BoundsOf(from);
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
            AppCore.LastTouchedApp = "editor";
            _caretInCompose = false;
        }

        /// <summary>
        /// 終えたときに出していたアプリのウィンドウを、窓が落ち着いてから前に出さずに出す（最初の画面が起動したときに1回。2026-12-04）。
        /// 図エディタは図を開いていないと出せないので戻さない。
        /// </summary>
        private static void RestoreAppWindows()
        {
            AppDispatcher.BeginInvoke(new Action(delegate
            {
                var settings = AppCore.Settings;
                if (settings.AppWindowOf("launcher").Open) ShowLauncherWindow(false);
                if (settings.AppWindowOf("com").Open) ShowComExplorer(false);
                if (settings.AppWindowOf("calendar").Open) ShowCalendarWindow(false);
                if (settings.AppWindowOf("mail").Open) ShowMail(false);
                if (settings.AppWindowOf("sessions").Open) ShowSessions(false);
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
            AppCore.LastTouchedApp = "editor";
            _caretInCompose = false;   // 図エディタの「カーソル位置に挿入」は、エディタの文書へ（2026-12-07）
        }
    }
}
