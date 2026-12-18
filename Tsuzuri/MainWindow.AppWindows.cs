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
    // ランチャー（launcher）・カレンダー（calendar）・メーラー（mail）・図エディタ（drawing）・セッションの切り替え（sessions。2026-12-05）。どれもアプリに1つで、どの画面のつまみから出しても同じウィンドウ。
    // 中身の状態（一覧・選んだもの・開いている図など）もアプリに1つ（static）。つまみは「出す（出していれば前に出す）」で、閉じるのはウィンドウの × か、光っているつまみをもう一度押す（隠すだけ。2026-12-08）。
    // 位置・大きさ・出していたかは app.json の appWindows に覚え、次の起動で戻す。どのウィンドウを最後に触ったかを覚え、AI に渡す（「これ」などを解くため）。
    public partial class MainWindow
    {
        /// <summary>そのアプリのウィンドウを出しているか（エディタのつまみの色と同じ見分け）。</summary>
        internal static bool AppShown(string key)
        {
            var app = AppCatalog.Find(key);
            return app != null && app.IsShown();
        }

        /// <summary>エディタの画面を出しているか（AppCatalog のエディタの行）。</summary>
        internal static bool EditorShown()
        {
            return OpenWindows.Any(window => window.IsOnScreen && window.WindowState != WindowState.Minimized);
        }

        /// <summary>
        /// つまみで出すアプリのウィンドウを出して前に出す（AppCore.Summon から。位置は呼ぶ前に合わせてある）。
        /// どのアプリもエディタの画面に頼らずに作る（2026-12-08。組み替えの 1b）。出し方は AppCatalog.cs（エディタの行は出し方を持たない）。
        /// </summary>
        internal static void ShowApp(string key)
        {
            var app = AppCatalog.Find(key);
            if (app != null && app.Show != null) app.Show(true);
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
        internal static void EditorStatus(string message)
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
        internal static Window DialogOwnerFor(AppWindow window)
        {
            return window != null && window.IsShown ? window : VisibleOwner();
        }

        /// <summary>見えているウィンドウ（前に出ているエディタの画面、無ければ出しているアプリのウィンドウ）。無ければ null。</summary>
        private static Window VisibleOwner()
        {
            // 最小化していないものを先に（最小化したエディタの中の帯で尋ねると、気づけない。2026-12-08 のレビュー）
            var front = FrontWindow();
            if (front != null && front.WindowState != WindowState.Minimized) return front;
            var apps = AppCore.AppWindows.Values.Where(window => window != null && !window.IsClosed && window.IsShown).ToList();
            return apps.FirstOrDefault(window => window.WindowState != WindowState.Minimized) ?? AppCore.FirstShownFrame() ?? (Window)front ?? apps.FirstOrDefault();
        }

        /// <summary>アプリを終える流れの最中か（尋ねている・全部を閉じている）。</summary>
        internal static bool ExitingApp
        {
            get { return _exiting || _closingAll; }
        }

        /// <summary>
        /// 落ちる直前とログオフ・シャットダウンのとき、アプリに1つのもの（書きかけのメール）を手元に書く（AppCore.Start がつなぐ。エディタの画面が無くても）。
        /// </summary>
        internal static void KeepAppWorkQuietly()
        {
            try
            {
                MailHost.SaveComposeWork();
            }
            catch (Exception)
            {
            }
            try
            {
                NotesHost.KeepOpenNote();   // 広げて書いている付箋（2026-12-15 のレビュー。コードブロックが閉じていないと保存できないので、別のファイルに残す）
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// エディタの画面に頼む（文書を開くなど。2026-12-08。組み替えの 1d）。エディタの画面が無ければ最初の画面を作り、前回のファイルを開き終えてから頼む。
        /// しまっているだけなら、その画面に頼む（開いたあとの BringEditorForward が出す）。
        /// </summary>
        /// <param name="from">頼んだアプリのウィンドウ（ランチャー・カレンダーなど）。エディタが隠れている・無いときは、つまみの「エディタ」を押したのと同じに、このウィンドウの場所にエディタを出す
        /// （このウィンドウのアプリは隠れる。2026-12-08。利用者の指摘: ランチャーから文書を押すと、エディタが別のウィンドウで出た。どのウィンドウも「アプリ1つ」の決まりに合わせる）。
        /// null・出していないなら、エディタを隠す前の場所に出す。エディタをほかのウィンドウに出しているときは、そこで開く（from はそのまま）。</param>
        private static void WithEditor(Action<MainWindow> act, AppWindow from = null)
        {
            var editor = Editor();
            var slot = from != null && !from.IsClosed && from.IsShown && from.WindowState != WindowState.Minimized ? from : null;
            if (editor != null)
            {
                // 隠れていれば、先に出す（尋ねるダイアログの持ち主が隠れた窓にならないように。2026-12-08 のレビュー）
                if (FrontWindow() == null)
                {
                    editor = _frontWindow != null && OpenWindows.Contains(_frontWindow) ? _frontWindow : editor;
                    if (slot != null) AppCore.SummonEditor(slot);
                    if (FrontWindow() == null) ShowEditorAt(AppCore.BoundsOf(editor), editor.WindowState == WindowState.Maximized);   // 頼んだウィンドウに出せなかった・無いときは、隠す前の場所に
                }
                act(editor);
                return;
            }
            if (slot != null)
            {
                // エディタの画面が無い: 頼んだウィンドウの場所に作って出し、前回のファイルを開き終えてから頼む
                AppCore.SummonEditor(slot);
                var summoned = Editor();
                if (summoned != null)
                {
                    summoned.Dispatcher.BeginInvoke(new Action(() => { if (OpenWindows.Contains(summoned)) act(summoned); }), DispatcherPriority.ApplicationIdle);
                    return;
                }
            }
            var made = new MainWindow(AppCore.Settings);
            if (Application.Current != null && Application.Current.MainWindow == null) Application.Current.MainWindow = made;
            _editorStowed = false;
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
        /// <param name="from">押したウィンドウ（そこで尋ねる。分からなければ見えているウィンドウ）。</param>
        internal static void ExitApp(bool ask = false, Window from = null)
        {
            if (_exiting || _closingAll) return;   // 尋ねている最中・全部を閉じている最中にもう一度押しても重ねない

            // 確かめの帯を出している画面があれば、先にそれに答えてもらう（2026-12-08 のレビュー。帯の最中は画面を閉じられないので、
            // 終える流れを進めると、アプリのウィンドウと AI の会話だけが閉じてエディタが残った）
            var asking = OpenWindows.FirstOrDefault(window => window._confirmBar != null);
            if (asking != null)
            {
                if (asking.WindowState == WindowState.Minimized) asking.WindowState = WindowState.Normal;
                asking.Activate();
                const string wait = "エディタの確かめの帯に答えてから終了してください";
                asking.Status(wait);
                var app = from as AppWindow;
                if (app != null) app.Status(wait);
                return;
            }

            _exiting = true;
            ConfirmBusyThen(ask, from, ok =>
            {
                // 片付けが済むまで、終える流れの印は立てたままにする（2026-12-08 のレビュー。先に下ろすと、エディタの画面が無いときの片付けの途中で、
                // 図エディタが「終える流れではない」と見て空のウィンドウを出し、次の起動に残った）
                try
                {
                    if (!ok) return;
                    // 尋ねている間に確かめの帯が出ていたら、やめる（片付けたあとで、その画面が閉じるのを断ることになる）
                    var asked = OpenWindows.FirstOrDefault(each => each._confirmBar != null);
                    if (asked != null)
                    {
                        asked.Activate();
                        asked.Status("エディタの確かめの帯に答えてから終了してください");
                        return;
                    }
                    var window = FrontWindow() ?? OpenWindows.FirstOrDefault();
                    if (window != null)
                    {
                        _editorShownAtExit = FrontWindow() != null;   // 次の起動でエディタを出すか（しまっていたら出さない）
                        window.CloseAllWindows();
                        return;
                    }
                    if (!CloseAppsForExit()) return;
                    EndApp(false);
                }
                finally
                {
                    _exiting = false;
                }
            });
        }

        /// <summary>「終了」で全部の画面を閉じるときの、終える前にエディタを出していたか（OnClosing の EndApp に渡す）。</summary>
        private static bool _editorShownAtExit = true;

        /// <summary>終える流れの途中（尋ねている間に、もう一度押されても重ねない）。</summary>
        private static bool _exiting;

        /// <summary>終えたかどうかで、尋ねたあとにアプリのウィンドウの × などの続きをするため、AI の会話を読み終えたら then(終えてよいか) を呼ぶ。</summary>
        private static async void ConfirmBusyThen(bool ask, Window from, Action<bool> then)
        {
            // いつも、呼んだ処理（ウィンドウの OnClosing など）が済んでから続ける（閉じている最中のウィンドウに Close を呼ばないように。2026-12-08 のレビュー）
            await Task.Yield();
            bool? answered = null;
            try
            {
                answered = await AskExit(ask, from);
            }
            catch (Exception)
            {
            }
            if (answered == null)
            {
                _exiting = false;   // 尋ねる途中で失敗した: 終える流れをやめる（印が立ったままだと、以後「終了」が効かなくなる。2026-12-08 のレビュー）
                return;
            }
            try
            {
                then(answered.Value);
            }
            catch (Exception)
            {
                _exiting = false;
                if (_closingAll)
                {
                    var left = OpenWindows.FirstOrDefault();
                    if (left != null) left.CancelClosingAll();
                    else _closingAll = false;
                }
                throw;
            }
        }

        /// <summary>終えてよいか尋ねる（考え中・許可待ちの AI の会話があればそれを伝えて。無ければ ask のときだけ）。尋ねるのは押したウィンドウで。</summary>
        private static async Task<bool> AskExit(bool ask, Window from)
        {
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
            if (busy.Count == 0 && !ask) return true;

            // 尋ねるのは押したウィンドウで（見えていて最小化していなければ）。ほかは見えているウィンドウ。前に出してから尋ねる
            // （2026-12-08 のレビュー。前は、最小化した・後ろにあるエディタの中の帯で尋ねて、押したウィンドウには何も出なかった）
            var owner = from != null && from.IsVisible && from.WindowState != WindowState.Minimized && !(from is MainWindow && !((MainWindow)from).IsOnScreen)
                ? from : VisibleOwner();
            if (owner != null)
            {
                if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
                owner.Activate();
            }
            var message = busy.Count == 0
                ? "Tsuzuri を終了しますか？"
                : "AI の会話 " + string.Join("・", busy) + " が作業中です。終了すると止まります。" + Environment.NewLine + "Tsuzuri を終了しますか？";
            return Tsuzuri.Views.Dialog.Show(owner, message, "終了", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        }

        /// <summary>
        /// アプリを終える前に、アプリに1つのもの（図エディタの図・書きかけのメール・打ちかけの予定）を片付ける。取りやめたら false（終えない）。
        /// エディタの最後の画面を閉じるとき（OnClosing）と、エディタの画面が無いときに終えるとき（ExitApp）に使う。
        /// </summary>
        private static bool CloseAppsForExit()
        {
            // 図エディタで図を開いていれば先に閉じる（変えていればそれぞれ保存するかを尋ねる。キャンセル・保存できなければ終えない。2026-11-23）
            if (DrawingHost.OpenDrawings.Count > 0)
            {
                AppCore.ShowAppWindow(DrawingHost.DrawingWindow, true);
                if (!DrawingHost.CloseAllDrawings()) return false;
            }
            // 表エディタで表を開いていれば先に閉じる（変えていればそれぞれ書き戻すか・入れるかを尋ねる。キャンセル・書き戻せなければ終えない。2026-12-11）
            if (TableHost.AnyTableOpen)
            {
                AppCore.ShowAppWindow(TableHost.TableWindow, true);
                if (!TableHost.CloseAllTables()) return false;
            }
            // メールを書く画面を出していれば、先に閉じる（書いた中身があれば捨てるか尋ねる。送っている途中なら閉じない。2026-11-29）
            if (MailHost.ComposeOpen)
            {
                MailHost.ShowMail(true);
                if (!MailHost.CloseComposeForClosing()) return false;
            }
            // カレンダーの欄で打ちかけの予定は、閉じる前に保存する（保存できない日付なら、閉じない。SPEC 22章）。
            // しまっている・隠しているカレンダーにも打ちかけが残りうるので、作ってあるもの（_calendarKept）を見る（2026-12-08 のレビュー）
            if (_calendarKept != null && !_calendarKept.CommitEdit())
            {
                ShowCalendarWindow(true);
                CalendarStatus(_calendarKept.CommitNote ?? "予定の欄に直すところがあります。直して保存するか、「キャンセル」を押してから閉じてください");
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
            try
            {
                NotesHost.KeepOpenNote();   // 広げて書いている付箋を保存する（保存できなければ別のファイルに残す。終えると決まってから 1 度だけ。2026-12-15 のレビュー）
            }
            catch (Exception)
            {
            }

            AppCore.Settings.EditorShown = editorShown;
            AppCore.Settings.Save();
            AppCore.BeginEnding();
            CloseLauncherWindow();
            AppCore.CloseAppWindows();
            if (_appAi != null)
            {
                _appAi.Store();   // 打ったままのプロジェクトフォルダなども、終える前に覚える（2026-12-08 のレビュー。止めたあとは書かない）
                _appAi.Stop();
            }
            TerminalsHost.CloseSessionShells();
            WatchHost.StopWatchQuietly();   // Claude の画面の見張りが動いていれば、止めさせる（Capture/WatchHost.cs）
            WatchHost.StopScreenQuietly();   // Claude が画面を見る許しを切る（Capture/WatchHost.Grant.cs）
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
            // エディタを最後に触ったものにする（出したエディタを AI への「これ」にする。2026-12-07 のレビュー）
            AppCore.Touch("editor");
            DrawingHost.SetCaretInCompose(false);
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
            var keys = AppCatalog.Restored.Select(app => app.Key).ToArray();   // 次の起動で出し直すアプリ（AppCatalog.cs）
            var anything = settings.AppWindows != null && settings.AppWindows.Any(state => state != null && state.Open && (state.Key == "frame" || keys.Contains(state.Key)));
            if (!anything) return false;
            MailHost.StartMailBadge();
            MattermostHost.StartMattermostWatch();
            RestoreAppWindows();
            AppDispatcher.BeginInvoke(new Action(RestoreSessionTabs), DispatcherPriority.ApplicationIdle);
            // 戻すはずのものが1つも出なかったら（覚えだけが残っていた等）、エディタを出す（見えないまま動き続けないように。2026-12-08 のレビュー）
            // 戻す処理（ApplicationIdle）より後に走るよう、それより低い SystemIdle で積む（2026-12-08 のレビュー。前は ContextIdle で、戻す前に走っていつもエディタを出していた）
            AppDispatcher.BeginInvoke(new Action(delegate
            {
                if (!AppCore.AnyShown()) ShowEditorAt(Rect.Empty, false);
            }), DispatcherPriority.SystemIdle);
            return true;
        }

        /// <summary>
        /// 起動のあと、手すきの間に、つまみのアプリを全部裏で作っておく（2026-12-08。利用者の希望: 初めてつまみで出すときに待たされる。とくにエディタ）。
        /// ・エディタをしまって終えていて、エディタの画面が無ければ、見えなくしたまま作って前回の文書を開いておく（つまみで出すと、すぐ出る）
        /// ・ランチャー・カレンダー・メーラー・セッションの切り替えは、中身とウィンドウを作り、見えないまま一度出して描かせてから隠す（利用者には出さない。IsShown は false のまま）
        /// ・図エディタは、中身とウィンドウを作るだけ
        /// 1つずつ、手すきのたびに作る（まとめて作って画面を止めない）。出しているか・次の起動で戻すかの覚えは変えない。
        /// </summary>
        internal static void PrewarmApps()
        {
            // 段は、済んだら done を呼ぶ（見えないまま一度出す段は、描き終えて隠してから呼ぶ。AppWindow.WarmShow）
            // 名前（perf.log に出す）と段を 1 つの並びで持つ（2026-12-18。前は別々の並びで、段を足し引きするうちに名前が 1 つずれ、セッションの切り替えの時間が「COM」と出ていた）
            var steps = new Queue<KeyValuePair<string, Action<Action>>>();
            Action<string, Action<Action>> add = (name, step) => steps.Enqueue(new KeyValuePair<string, Action<Action>>(name, step));
            add("エディタ", done =>
            {
                if (OpenWindows.Count == 0)
                {
                    // 見えなくしたまま作る（しまったエディタと同じ扱い。前回の文書は Loaded で開く。尋ねることがあれば、その画面が出てきて尋ねる。WatchDialogs）
                    var made = new MainWindow(AppCore.Settings);
                    if (Application.Current != null && Application.Current.MainWindow == null) Application.Current.MainWindow = made;
                    _editorStowed = true;
                    made.ShowCloaked();
                    AppCore.PaintTabs();
                }
                done();
            });
            add("ランチャー", done => { EnsureLauncherWindow(); Warm(_launcherWindow); WarmShow(_launcherWindow, done); });
            // カレンダーは、見えないまま出すことはしない（初めて出したときに今週へ合わせる処理が Loaded にあり、見えないまま走らせると、あとで出す大きさと合わない恐れがある。2026-12-08 のレビュー）
            add("カレンダー", done => { EnsureCalendar(); Warm(_calendarWindow); done(); });
            add("メーラー", done =>
            {
                MailHost.EnsureMail();
                // 初めの読み込み（手元の一覧を出す・サーバーに合わせ始める）も済ませておく（尋ねることがあるときはしない。そのときは今までどおり、出したときに読む）
                MailHost.RefreshMailQuietlyOnce();
                Warm(MailHost.MailWindow);
                done();
            });
            add("セッションの切り替え", done => { EnsureSessions(); Warm(_sessionsWindow); WarmShow(_sessionsWindow, done); });
            // 図エディタは、見えないまま出すことはしない（図を開いていないと出せないウィンドウ。出しているかで「図を開いている」を見る所がある）
            add("図エディタ", done => { DrawingHost.EnsureDrawingWindow(); Warm(DrawingHost.DrawingWindow); done(); });
            // 表エディタも同じく、見えないまま出すことはしない（表を開いていないと出せないウィンドウ）
            add("表エディタ", done => { TableHost.EnsureTableWindow(); Warm(TableHost.TableWindow); done(); });
            add("メーラーの一覧", done => { Warm(MailHost.MailWindow); WarmShow(MailHost.MailWindow, done); });   // 読み込んだ一覧の行も済ませてから、見えないまま一度出す
            // Excel ビューワーも、見えないまま一度出しておく（2026-12-16。利用者の指摘: つまみで替えたときに少しちらついた。ファイルを開いていなくても出せるウィンドウ）
            // 共通ターミナルとブラウザのウィンドウも（2026-12-16。利用者の希望: つまみで替えたときのちらつきを無くす。ブラウザは、ページを出す部品（WebView2）もここで起きる）
            add("共通ターミナル", done => { TerminalsHost.EnsureTerminals(); Warm(TerminalsHost._terminalsWindow); WarmShow(TerminalsHost._terminalsWindow, done); });
            add("ブラウザ", done => { BrowserHost.EnsureBrowser(); Warm(BrowserHost._browserWindow); WarmShow(BrowserHost._browserWindow, done); });
            add("PDF ビューワー", done => { PdfHost.EnsurePdfWindow(); Warm(PdfHost._pdfWindow); WarmShow(PdfHost._pdfWindow, done); });   // PDF ビューワーのウィンドウも同じ（PDF を読む部品は、PDF を開いたときに作る）
            add("Excel ビューワー", done => { SheetHost.EnsureSheetWindow(); Warm(SheetHost._sheetWindow); WarmShow(SheetHost._sheetWindow, done); });
            // Mattermost は、場所を設定してあるときだけ、見えないまま一度出して画面を読み込ませておく（つまみを押す前から、未読の数をつまみに出すため。2026-12-14）
            if (MattermostHost.MattermostConfigured())
            {
                add("Mattermost", done => { MattermostHost.EnsureMattermost(); Warm(MattermostHost._mattermostWindow); WarmShow(MattermostHost._mattermostWindow, done); });
            }

            PrewarmLeft = steps.Count;
            Action next = null;
            next = delegate
            {
                if (steps.Count == 0 || ExitingApp || Application.Current == null)
                {
                    PrewarmLeft = 0;
                    EndBoot();   // 起動が落ち着いた。ここから操作を受け付ける（MainWindow.Boot.cs）
                    return;
                }
                var entry = steps.Dequeue();
                var step = entry.Value;
                var name = entry.Key;
                var started = PerfLog.Start();
                var finished = false;
                Action done = delegate
                {
                    if (finished) return;
                    finished = true;
                    PrewarmLeft = steps.Count;
                    PerfLog.Write("[下ごしらえ] " + name + "=" + PerfLog.Since(started).ToString("0") + "ms 残り=" + steps.Count);   // 1つにかかった時間（見えないまま出す段は、描き終えて隠すまで）
                    AppDispatcher.BeginInvoke(next, DispatcherPriority.SystemIdle);
                };
                try
                {
                    step(done);
                }
                catch (Exception ex)
                {
                    NoteUi("下ごしらえで例外（続ける）: " + ex.GetType().Name + " " + ex.Message);   // 作れなくても、つまみで出すときにもう一度作る
                    done();
                }
            };
            AppDispatcher.BeginInvoke(next, DispatcherPriority.SystemIdle);
        }

        /// <summary>
        /// 下ごしらえ: 見えないまま一度出して、描かせてから隠す（AppWindow.WarmShow）。済んだら done。
        /// もう出している・エディタなどでダイアログを出している最中（持ち主の取り違えを避ける）なら、しないで done。
        /// </summary>
        private static void WarmShow(AppWindow window, Action done)
        {
            if (window == null || window.IsClosed || window.IsVisible || ExitingApp || AnyWindowAsking())
            {
                done();
                return;
            }
            window.WarmShow(done);
        }

        /// <summary>下ごしらえでまだ作っていないものの数（perf.log のつまみの行に書く。0 なら済んだ）。</summary>
        internal static int PrewarmLeft;

        /// <summary>作ったウィンドウの下ごしらえ（出さずに、Windows の窓を作り、中身の配置と初めの描画を済ませておく）。</summary>
        private static void Warm(AppWindow window)
        {
            if (window == null || window.IsClosed) return;
            new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();

            // 窓を作るだけでは、初めて出すときに中身の配置と描画がまるごと残る（2026-12-08。perf.log: 初めて出すメーラーは見えるまで 0.9 秒、2回目からは 0.1 秒）。
            // 出さないまま、中身をウィンドウの大きさで配置して、画面の外の絵に一度描かせておく（部品の組み立て・字の形の用意が済む）。
            // ウィンドウは出さない（IsVisible は変えない）ので、「出ているウィンドウ」の判定・つまみの色・次の起動で戻す覚えには響かない
            if (window.IsVisible) return;
            try
            {
                var root = window.Content as FrameworkElement;
                var width = window.Width;
                var height = window.Height;
                if (root == null || double.IsNaN(width) || double.IsNaN(height) || width < 100 || height < 100 || width > 8000 || height > 8000) return;
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
                var picture = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
                picture.Render(root);
            }
            catch (Exception ex)
            {
                NoteUi("下ごしらえの配置で例外（続ける）: " + ex.GetType().Name + " " + ex.Message);
            }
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
                foreach (var app in AppCatalog.Restored) if (settings.AppWindowOf(app.Key).Open) app.Show(false);   // 出し直すものと順は AppCatalog.cs
            }), DispatcherPriority.ApplicationIdle);
        }

        /// <summary>
        /// エディタの画面を押した・そこで打った。エディタを最後に触ったものにする（コンストラクタで PreviewMouseDown・PreviewKeyDown につなぐ）。
        /// </summary>
        private void NoteEditorTouched(object source)
        {
            if (!(source is System.Windows.Media.Visual)) return;
            AppCore.Touch("editor");
            DrawingHost.SetCaretInCompose(false);   // 図エディタの「カーソル位置に挿入」は、エディタの文書へ（2026-12-07）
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
    }
}
