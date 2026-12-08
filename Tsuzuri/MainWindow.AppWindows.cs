using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: つまみで出すアプリの独立したウィンドウ（2026-12-04。一覧とつまみは 2026-12-08 から AppCore で、ここはエディタの画面の側の分。SPEC 4章。利用者の判断: つまみで出すものは、押すと最初から独立したウィンドウで開く。
    // エディタの画面とは結びつけず、AI にはエディタの情報と別に「開いているアプリ」の情報として渡す）。
    // ランチャー（launcher）・カレンダー（calendar）・メーラー（mail）・COM のエクスプローラ（com）・図エディタ（drawing）・セッションの切り替え（sessions。2026-12-05）。どれもアプリに1つで、どの画面のつまみから出しても同じウィンドウ。
    // 中身の状態（一覧・選んだもの・開いている図など）もアプリに1つ（static）。つまみ・Alt+キーは「出す（出していれば前に出す）」で、閉じるのはウィンドウの × か、光っているつまみをもう一度押す（隠すだけ。2026-12-08）。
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
            var front = FrontWindow();
            if (front != null) return front;
            // 隠れていれば、隠す前に前に出ていた画面（今の状態の「隠れていれば前の画面」と合わせる）
            return _frontWindow != null && OpenWindows.Contains(_frontWindow) ? _frontWindow : OpenWindows.FirstOrDefault();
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

        /// <summary>アプリのウィンドウから出すダイアログの持ち主（そのウィンドウを出していればそれ、無ければ見えているウィンドウ。しまったエディタを持ち主にすると、ダイアログが見えなくなる）。</summary>
        private static Window DialogOwnerFor(AppWindow window)
        {
            return window != null && window.IsVisible ? window : VisibleOwner();
        }

        /// <summary>見えているウィンドウ（前に出ているエディタの画面、無ければ出しているアプリのウィンドウ）。無ければ null。</summary>
        private static Window VisibleOwner()
        {
            return (Window)FrontWindow() ?? AppCore.AppWindows.Values.FirstOrDefault(window => window != null && !window.IsClosed && window.IsVisible) ?? AppCore.FirstShownFrame();
        }

        /// <summary>
        /// エディタの画面に頼む（文書を開くなど。2026-12-08。組み替えの 1d）。エディタの画面が無ければ最初の画面を作り、前回のファイルを開き終えてから頼む。
        /// しまっているだけなら、その画面に頼む（開いたあとの BringEditorForward が出す）。
        /// </summary>
        private static void WithEditor(Action<MainWindow> act)
        {
            var editor = Editor();
            if (editor != null)
            {
                // 隠れていれば、先に隠す前の場所に出す（尋ねるダイアログの持ち主が隠れた窓にならないように。2026-12-08 のレビュー）
                if (FrontWindow() == null)
                {
                    editor = _frontWindow != null && OpenWindows.Contains(_frontWindow) ? _frontWindow : editor;
                    ShowEditorAt(AppCore.BoundsOf(editor), editor.WindowState == WindowState.Maximized);
                }
                act(editor);
                return;
            }
            var made = new MainWindow(AppCore.Settings);
            if (Application.Current != null && Application.Current.MainWindow == null) Application.Current.MainWindow = made;
            made.Show();
            made.Activate();
            RememberEditorShown(true);
            made.Dispatcher.BeginInvoke(new Action(() => { if (OpenWindows.Contains(made)) act(made); }), DispatcherPriority.ApplicationIdle);
        }

        /// <summary>
        /// アプリを終える（つまみの「終了」・ツールバーの「終了」・最後のウィンドウの ×。2026-12-08。組み替えの 1d）。
        /// 先に、考え中・許可待ちの AI の会話があれば終えてよいか尋ねる。エディタの画面があれば今までどおり全部の画面を閉じる（保存していない文書・図・書きかけのメールは、そこで尋ねる）。
        /// エディタの画面が無ければ、図・書きかけのメール・打ちかけの予定を尋ねてから、アプリのウィンドウを閉じて終える。
        /// </summary>
        /// <param name="ask">AI の会話が作業中でなくても「終了しますか」と尋ねる（つまみの「終了」。押し間違えで終えないように。2026-12-08）。</param>
        internal static void ExitApp(bool ask = false)
        {
            if (_exiting || _closingAll) return;   // 尋ねている最中・全部を閉じている最中にもう一度押しても重ねない
            _exiting = true;
            ConfirmBusyThen(ask, ok =>
            {
                _exiting = false;
                if (!ok) return;
                var window = FrontWindow() ?? OpenWindows.FirstOrDefault();
                if (window != null)
                {
                    _editorShownAtExit = FrontWindow() != null;   // 次の起動でエディタを出すか（しまっていたら出さない）
                    window.CloseAllWindows();
                    return;
                }
                if (!CloseAppsForExit()) return;
                EndApp(false);
            });
        }

        /// <summary>「終了」で全部の画面を閉じるときの、終える前にエディタを出していたか（OnClosing の EndApp に渡す）。</summary>
        private static bool _editorShownAtExit = true;

        /// <summary>終える流れの途中（尋ねている間に、もう一度押されても重ねない）。</summary>
        private static bool _exiting;

        /// <summary>終えたかどうかで、尋ねたあとにアプリのウィンドウの × などの続きをするため、AI の会話を読み終えたら then(終えてよいか) を呼ぶ。</summary>
        private static async void ConfirmBusyThen(bool ask, Action<bool> then)
        {
            // いつも、呼んだ処理（ウィンドウの OnClosing など）が済んでから続ける（閉じている最中のウィンドウに Close を呼ばないように。2026-12-08 のレビュー）
            await Task.Yield();
            var busy = new List<string>();
            foreach (var tab in AllAiTabs.Where(tab => tab.View != null && tab.View.IsRunning).ToList())
            {
                string[] lines = null;
                try
                {
                    var task = ReadSessionScreen(tab.Id, 14);
                    if (await Task.WhenAny(task, Task.Delay(1500)) == task) lines = task.Result;
                }
                catch (Exception)
                {
                }
                var state = SessionSwitcherView.StateOf(lines);
                if (state == "考え中" || state == "許可待ち") busy.Add((tab.Name ?? "会話") + "（" + state + "）");
            }
            if (busy.Count == 0)
            {
                if (!ask)
                {
                    then(true);
                    return;
                }
                var plain = Tsuzuri.Views.Dialog.Show(VisibleOwner(), "Tsuzuri を終了しますか？", "終了", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                then(plain == MessageBoxResult.OK);
                return;
            }
            var owner = VisibleOwner();
            var answer = Tsuzuri.Views.Dialog.Show(owner,
                "AI の会話 " + string.Join("・", busy) + " が作業中です。終了すると止まります。" + Environment.NewLine + "Tsuzuri を終了しますか？",
                "終了", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            then(answer == MessageBoxResult.OK);
        }

        /// <summary>
        /// アプリを終える前に、アプリに1つのもの（図エディタの図・書きかけのメール・打ちかけの予定）を片付ける。取りやめたら false（終えない）。
        /// エディタの最後の画面を閉じるとき（OnClosing）と、エディタの画面が無いときに終えるとき（ExitApp）に使う。
        /// </summary>
        private static bool CloseAppsForExit()
        {
            // 図エディタで図を開いていれば先に閉じる（変えていればそれぞれ保存するかを尋ねる。キャンセル・保存できなければ終えない。2026-11-23）
            if (_drawings.Count > 0)
            {
                AppCore.ShowAppWindow(_drawingWindow, true);
                if (!CloseAllDrawings()) return false;
            }
            // メールを書く画面を出していれば、先に閉じる（書いた中身があれば捨てるか尋ねる。送っている途中なら閉じない。2026-11-29）
            if (_compose != null)
            {
                ShowMail(true);
                if (!CloseComposeForClosing()) return false;
            }
            // カレンダーの欄で打ちかけの予定は、閉じる前に保存する（保存できない日付なら、閉じない。SPEC 22章）
            if (_calendar != null && !_calendar.CommitEdit())
            {
                ShowCalendarWindow(true);
                CalendarStatus("予定の欄に直すところがあります。直して保存するか、「キャンセル」を押してから閉じてください");
                return false;
            }
            return true;
        }

        /// <summary>
        /// アプリの本体のものを片付けて終える（エディタの最後の画面を閉じたとき・エディタの画面が無いときの終了）。尋ねるのは済んでいる。
        /// editorShown は、終えたときにエディタを出していたか（次の起動でエディタを出すか）。
        /// </summary>
        private static void EndApp(bool editorShown)
        {
            AppCore.Settings.EditorShown = editorShown;
            AppCore.Settings.Save();
            AppCore.BeginEnding();
            CloseLauncherWindow();
            AppCore.CloseAppWindows();
            if (_appAi != null) _appAi.Stop();
            CloseSessionShells();
            if (OpenWindows.Count == 0 && Application.Current != null) Application.Current.Shutdown();
        }

        /// <summary>光っている「エディタ」のつまみを押した: 前に出ているエディタの画面を閉じる（その画面の × と同じ）。</summary>
        internal static void CloseFrontEditor()
        {
            var editor = FrontWindow();
            if (editor != null) editor.Close();
        }

        /// <summary>出ているエディタの画面（前に出ている画面）。しまっていれば null。</summary>
        internal static Window ShownEditor()
        {
            return FrontWindow();
        }

        /// <summary>except のほかに、出ているエディタの画面があるか。</summary>
        internal static bool EditorShownExcept(Window except)
        {
            return OpenWindows.Any(window => !ReferenceEquals(window, except) && window.IsOnScreen);
        }

        /// <summary>
        /// エディタをしまう（2026-12-08。組み替えの 1d。つまみでエディタの場所にほかのアプリを出したとき）。画面（タブ）を全部隠すだけで、文書は開いたまま。つまみで出し直せば戻る。
        /// </summary>
        internal static void StowEditor()
        {
            // Hide ではなく、画面のタブを切り替えるときと同じ見えなくする仕組み（DWM の cloak）でしまう（2026-12-08。Hide した画面を出し直すと、見えないままのことがあった）
            _editorStowed = true;
            foreach (var window in OpenWindows.ToList())
            {
                if (!window.IsVisible) continue;
                window.SetCloaked(true);
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;   // 見えなくしてから戻す（ちらつかないように）
            }
            RememberEditorShown(false);
            AppCore.PaintTabs();
        }

        /// <summary>エディタをしまっている（どの画面も見えなくしている）か。しまっている間は、画面を閉じても隣の画面を出さない。</summary>
        private static bool _editorStowed;

        /// <summary>
        /// エディタを bounds に出す（2026-12-08。組み替えの 1d。つまみの「エディタ」）。しまっていれば戻し、前の画面（タブ）を前に、ほかの画面は見えないまま後ろに置く。
        /// エディタの画面が1つも無ければ、最初の画面を作る（前回のファイルを開く）。
        /// </summary>
        internal static void ShowEditorAt(Rect bounds, bool maximized)
        {
            _editorStowed = false;
            MainWindow front;
            if (OpenWindows.Count == 0)
            {
                front = new MainWindow(AppCore.Settings);
                if (Application.Current != null && Application.Current.MainWindow == null) Application.Current.MainWindow = front;
                front.PlaceAt(bounds, maximized);
                front.Show();
                front.Activate();
            }
            else
            {
                front = _frontWindow != null && OpenWindows.Contains(_frontWindow) ? _frontWindow : OpenWindows[0];
                foreach (var other in OpenWindows.Where(window => !ReferenceEquals(window, front) && !window.IsVisible).ToList()) other.ShowCloaked();
                front.PlaceAt(bounds, maximized);
                front.BringForward(null, true);
                front.Activate();
            }
            // エディタを出したあとの様子を ui-log.txt に書く（2026-12-08。つまみで出せないことがあったので、出したあとと落ち着いたあとを残す）
            front.NoteEditorState("エディタを出した");
            var shown = front;
            AppDispatcher.BeginInvoke(new Action(() => shown.NoteEditorState("エディタを出して落ち着いた")), DispatcherPriority.ApplicationIdle);
            // エディタを最後に触ったものにする（前に出たエディタの窓の AI の欄で話しかけたとき、ほかのアプリを「これ」にしないように。2026-12-07 のレビュー）
            AppCore.LastTouchedApp = "editor";
            _caretInCompose = false;
            RememberEditorShown(true);
            AppCore.PaintTabs();
        }

        /// <summary>
        /// エディタを出しているかを app.json の editorShown に書いておく（出した・隠した・最後の画面を閉じたとき）。終えるときに書けなかった（ログオフ・落ちた）ときも、次の起動で合うように（2026-12-08 のレビュー）。
        /// </summary>
        internal static void RememberEditorShown(bool shown)
        {
            if (AppCore.Settings == null || AppCore.Settings.EditorShown == shown) return;
            AppCore.Settings.EditorShown = shown;
            AppCore.Settings.Save();
        }

        /// <summary>この画面の様子を ui-log.txt に書く（見えているか・隠しているか・位置・大きさ・全部の画面の様子）。</summary>
        private void NoteEditorState(string what)
        {
            NoteUi(what + ": 画面 " + _windowNumber + " 見える=" + IsVisible + " 隠し=" + _cloaked + " 状態=" + WindowState
                   + " 位置=" + Math.Round(Left) + "," + Math.Round(Top) + " 大きさ=" + Math.Round(ActualWidth) + "x" + Math.Round(ActualHeight)
                   + " 前=" + (FrontWindow() != null ? FrontWindow()._windowNumber.ToString() : "なし")
                   + " 全部=" + string.Join(" ", OpenWindows.Select(window => window._windowNumber + (window.IsVisible ? (window._cloaked ? "隠" : "見") : "非"))));
        }

        /// <summary>この画面を bounds に置く（最大化も）。bounds が空なら今のまま。</summary>
        private void PlaceAt(Rect bounds, bool maximized)
        {
            if (bounds.IsEmpty || double.IsNaN(bounds.Left)) return;
            WindowStartupLocation = WindowStartupLocation.Manual;
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            Left = bounds.Left;
            Top = bounds.Top;
            Width = bounds.Width;
            Height = bounds.Height;
            if (maximized) WindowState = WindowState.Maximized;
        }

        /// <summary>
        /// 起動したとき、終えたときにエディタをしまっていた（app.json の editorShown が false）なら、エディタの画面を作らずに、
        /// 出していたアプリのウィンドウ・空のウィンドウと、セッションの切り替えの会話を戻して true（2026-12-08。組み替えの 1d）。
        /// 戻すものが1つも無ければ false（エディタを出す）。
        /// </summary>
        internal static bool StartWithoutEditor()
        {
            var settings = AppCore.Settings;
            if (settings.EditorShown) return false;
            var keys = new[] { "launcher", "com", "calendar", "mail", "sessions" };
            var anything = settings.AppWindows != null && settings.AppWindows.Any(state => state != null && state.Open && (state.Key == "frame" || keys.Contains(state.Key)));
            if (!anything) return false;
            StartMailBadge();
            RestoreAppWindows();
            AppDispatcher.BeginInvoke(new Action(RestoreSessionTabs), DispatcherPriority.ApplicationIdle);
            // 戻すはずのものが1つも出なかったら（覚えだけが残っていた等）、エディタを出す（見えないまま動き続けないように。2026-12-08 のレビュー）
            AppDispatcher.BeginInvoke(new Action(delegate
            {
                if (!AppCore.AnyShown() && OpenWindows.Count == 0) ShowEditorAt(Rect.Empty, false);
            }), DispatcherPriority.ContextIdle);
            return true;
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
        /// エディタの画面を押した・そこで打った。エディタを最後に触ったものにする（コンストラクタで PreviewMouseDown・PreviewKeyDown につなぐ）。
        /// </summary>
        private void NoteEditorTouched(object source)
        {
            if (!(source is System.Windows.Media.Visual)) return;
            AppCore.LastTouchedApp = "editor";
            _caretInCompose = false;   // 図エディタの「カーソル位置に挿入」は、エディタの文書へ（2026-12-07）
        }
    }
}
