using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 画面の状態を覚える・戻す（SPEC 4章・7章。2026-10-25）。
    //
    // 終了したときと同じ画面で起動し、ブックマークを開いたときも登録したときと同じ画面にする。
    // 覚えるのは、開いていたページの並び（別のファイルのページも）と、それぞれのカーソル・スクロール・検索欄、
    // フォーカスのあったページ（今はいつもいちばん右のページ）（ScreenState）。
    // 前は、起動ではルートのページとカーソルの行だけ、ブックマークではいちばん右のページと全幅だけを戻していた。
    public partial class MainWindow
    {
        /// <summary>RestoreScreen の結果。戻した。</summary>
        private const int ScreenRestored = 1;

        /// <summary>RestoreScreen の結果。戻すページが無い・開けなかった（呼び出し側の今までの開き方に任せる）。</summary>
        private const int ScreenNotApplicable = 0;

        /// <summary>RestoreScreen の結果。保存するか尋ねて「キャンセル」された（何もしない）。</summary>
        private const int ScreenCancelled = -1;

        /// <summary>
        /// RestoreScreen の結果。左端（ルート）のファイルを開こうとして、開けないと知らせた・フォルダを作るのを断られた（2026-10-27）。
        /// 戻せなかったことは ScreenNotApplicable と同じだが、起動のときは前回のファイルを開き直さない（同じことを2度尋ねない）。
        /// </summary>
        private const int ScreenOpenFailed = -2;

        /// <summary>今の画面の状態。</summary>
        /// <summary>次の起動で開き直す最初のファイル。添付フォルダ無しで開いた文書なら null（2026-11-08）。</summary>
        private string RememberableFile()
        {
            var path = _stack.Count > 0 ? _stack[0].FilePath : null;
            return Attachments.IsBare(path) && !Attachments.IsPlainText(path) ? null : path;   // テキストファイルは尋ねずに開けるので覚える
        }

        private ScreenState CaptureScreen()
        {
            return CaptureScreen(_stack, Active);
        }

        /// <summary>そのページの並びの状態（出していないタブの並びも。MainWindow.DocTabs.cs）。</summary>
        private ScreenState CaptureScreen(List<MarkdownView> stack, MarkdownView active)
        {
            var screen = new ScreenState
            {
                Pages = new List<PageState>(),
                Focus = Math.Max(0, stack.IndexOf(active)),
                Launcher = false,   // ランチャーは 2026-12-04 から独立したウィンドウで、出していたかは app.json の appWindows に覚える
                SideTab = OpenSideTab(),
            };

            foreach (var view in stack)
            {
                // ファイルから消えたページから右は、戻しても開けないので覚えない。
                // 添付フォルダ無しで開いた文書（Claude が読むファイルのボタンから。2026-11-08）も覚えない。戻すとフォルダを作るか尋ねてしまう。
                if (string.IsNullOrEmpty(view.FilePath) || view.IsLost || (Attachments.IsBare(view.FilePath) && !Attachments.IsPlainText(view.FilePath))) break;

                screen.Pages.Add(new PageState
                {
                    File = view.FilePath,
                    Page = view.PageId ?? string.Empty,
                    Line = view.TextArea.Caret.Line,
                    Column = view.TextArea.Caret.Column,
                    Scroll = view.VerticalOffset,
                    Search = string.IsNullOrEmpty(view.SearchText) ? null : view.SearchText,
                });
            }

            return screen;
        }

        /// <summary>
        /// 画面をその状態に戻す。開いていないファイルは開く。ページが無くなっていれば、そこから右は戻さない。
        /// confirm なら、画面から外れるファイルに未保存の編集があるとき保存するか尋ねる（ブックマークを開くとき）。
        /// requiredFile を渡したら、戻した並びにそのファイルが無いときは戻さない（ブックマークのファイル。2026-10-27）。
        ///
        /// 2026-10-27 に順番を変えた。前は先に「覚えた並びにあるファイル」を残るものとして尋ね、そのあと開けない・ページが無いところで
        /// 止めていたので、止めた所より右のファイルの未保存の編集が、尋ねられないまま捨てられた。また、尋ねたあとで「戻せない」になると、
        /// 呼び出し側の開き方でもう一度尋ねていた。今は、先に戻す並びを決め（スタックには触らない）、戻すと決まってから、
        /// 本当に残る文書のページだけを残るものとして尋ねる。
        /// </summary>
        private int RestoreScreen(ScreenState screen, bool confirm, string requiredFile = null)
        {
            if (screen == null || screen.Pages == null || screen.Pages.Count == 0) return ScreenNotApplicable;

            var saved = screen.Pages;

            // 文書をそろえる。開いていなければ開く（スタックには触らない）。開けない・ページが無いところで止める（そこから右は戻さない）。
            // ここで新しく開いたファイルの状態（state.json）は、戻すと決まるまで手元に置かない（AdoptState しない）。
            // 戻さなかったとき・並びに入らなかったときに、使わない状態やブックマークを残さないため。
            var pages = new List<PageState>();
            var documents = new List<PageDocument>();
            var opened = new Dictionary<PageDocument, DocumentState>();
            var openFailed = false;

            foreach (var page in saved)
            {
                if (page == null || string.IsNullOrEmpty(page.File)) break;

                var path = ShellActions.CanonicalPath(page.File);
                var document = documents.FirstOrDefault(open => SamePath(open.FilePath, path)) ?? FindOpenDocument(path);
                if (document == null)
                {
                    if (!File.Exists(path)) break;

                    // 開けなければ OpenFile が知らせている（フォルダを作るのを断られたときも）。
                    DocumentState state;
                    if (!OpenFile(path, out document, out state))
                    {
                        openFailed = true;
                        break;
                    }

                    opened[document] = state;
                }

                if (!document.Contains(page.Page ?? string.Empty)) break;

                pages.Add(page);
                documents.Add(document);
            }

            // 左端はいつもファイルのルート。そうでなければ戻せない。
            // 左端のファイルを開こうとして知らせた・断られたなら、呼び出し側でもう一度開こうとしない（起動のとき）。
            if (pages.Count == 0) return openFailed ? ScreenOpenFailed : ScreenNotApplicable;
            if (!string.IsNullOrEmpty(pages[0].Page)) return ScreenNotApplicable;

            if (requiredFile != null && !documents.Any(document => SamePath(document.FilePath, requiredFile))) return ScreenNotApplicable;

            // 戻すと決まってから尋ねる。戻したあとも画面に残るのは、戻す並びにある文書のページだけ。
            if (confirm && !ConfirmLeaving(_stack.Where(view => view.Owner != null && documents.Contains(view.Owner)), null))
                return ScreenCancelled;

            // 尋ねている間に、外での書き換えの読み直し（Activated）でページが無くなったら、戻すのをやめる。
            // そこから右を切ると、尋ねたときに残るはずだった文書が画面から外れ、その未保存の編集が尋ねられないまま捨てられるため。
            // まだ何も閉じていないので、「保存しない」を選んでいても編集は画面に残る。
            for (var i = 0; i < pages.Count; i++)
            {
                if (documents[i].Contains(pages[i].Page ?? string.Empty)) continue;

                Status("画面を戻している間にファイルが書き換えられたため、戻すのをやめました。");
                return ScreenCancelled;
            }

            // 新しく開いた文書のうち、戻す並びに入ったものの状態だけを手元に置く。
            foreach (var entry in opened)
            {
                if (documents.Contains(entry.Key)) AdoptState(entry.Key.FilePath, entry.Value);
            }

            // 今の画面に同じページがあれば使い回す（元に戻すの履歴が残る）。無ければ作る。
            var spare = _stack.ToList();
            var views = new List<MarkdownView>();
            for (var i = 0; i < pages.Count; i++)
            {
                var reuse = spare.FirstOrDefault(view => IsSamePage(view, documents[i], pages[i].Page));
                if (reuse != null) spare.Remove(reuse);
                views.Add(reuse ?? NewView(documents[i], pages[i].Page));
            }

            StoreHeadingBookmarks();
            RememberFileStates();

            _stack.Clear();
            _stack.AddRange(views);
            _focused = views[views.Count - 1];

            for (var i = 0; i < views.Count; i++) views[i].SearchText = pages[i].Search;

            if (IsPrimary) _settings.LastFile = views[0].FilePath;

            RebuildStack(false);
            AfterStackChanged();

            // カーソルとスクロールは、並べ終わってから置く（先だとスクロールが効かない）。
            Dispatcher.BeginInvoke(new Action(delegate
            {
                for (var i = 0; i < views.Count; i++)
                {
                    if (_stack.Contains(views[i])) views[i].RestorePosition(pages[i].Line, pages[i].Column, pages[i].Scroll);
                }
            }), DispatcherPriority.Loaded);

            RestorePanels(screen);
            return ScreenRestored;
        }

        /// <summary>前の形（画面ごとに覚えていた）のランチャーを出す（2026-12-04 から app.json の appWindows で、RestoreLastScreen が戻す）。</summary>
        private void RestorePanels(ScreenState screen)
        {
            if (screen == null) return;

            if (screen.Launcher && !LauncherShown) ShowLauncherWindow(false);   // 前の形（画面ごとに覚えていた）の覚えから。次からは appWindows
        }

        /// <summary>
        /// つまみで出しているもの（画面ごとの覚え。2026-12-04 から、つまみで出すものは独立したウィンドウで app.json の appWindows に覚えるので、いつも null）。
        /// </summary>
        private string OpenSideTab()
        {
            return null;
        }

        /// <summary>
        /// 起動したとき、終了したときにつまみで出していたもの（カレンダー・メーラー）を出す（2026-12-01。利用者の希望）。
        /// ランチャーは独立したウィンドウで、RestoreLastScreen が戻す。どれも出していなければ何もしない。出せない（図エディタを出している等）ときは、それぞれが知らせて出さない。
        /// </summary>
        private void RestoreSideTab(ScreenState screen)
        {
            // 前の形（画面ごとの screen の sideTab）の覚えから、一度だけ前に出さずに出す（次からは appWindows）
            if (screen == null || string.IsNullOrEmpty(screen.SideTab)) return;
            var started = PerfLog.Start();
            if (screen.SideTab == "calendar") ShowCalendarWindow(false);
            else if (screen.SideTab == "mail") MailHost.ShowMail(false);
            PerfLog.BootStep("画面" + _windowNumber + ":つまみ" + screen.SideTab, started);
        }

        /// <summary>
        /// 起動したとき、終了したときの画面に戻す（OpenLastFile から）。戻せなければ false（前のファイルのルートを開く）。
        /// 左端のファイルを開こうとして、開けないと知らせた・フォルダを作るのを断られたときも true にして、前のファイルを開き直させない
        /// （2026-10-27。前は同じファイルについてもう一度尋ね・知らせていた）。
        /// </summary>
        private bool RestoreLastScreen()
        {
            // 終えたときに出していたアプリのウィンドウ（2026-12-04）を、窓が落ち着いてから前に出さずに出す（アプリに1つなので最初の画面だけ）
            if (IsPrimary) RestoreAppWindows();

            if (SavedCollapsed != null)
            {
                foreach (var path in SavedCollapsed) _collapsedPaths.Add(path);
            }

            var screen = SavedScreen;
            if (screen == null) return false;

            // WordPress の記事は、一時ファイルを閉じたときに消しているので、WordPress から読み込み直す（2026-10-31）。
            if (screen.WordPressPost > 0)
            {
                _wordPressRestoring = true;   // 読み込み終わるまで、この画面の覚えを書き換えない（ReopenWordPressPost）
                RestorePanels(screen);
                RestoreSideTab(screen);
                ReopenWordPressPost(screen.WordPressSite, screen.WordPressPost);
                return true;
            }

            var started = PerfLog.Start();
            var result = RestoreScreen(screen, false);
            PerfLog.BootStep("画面" + _windowNumber + ":ページ", started);
            if (result == ScreenRestored)
            {
                RestoreSideTab(screen);
                // 同じ文書のほかのタブも戻す（今のタブのカーソルとスクロールを置いたあとで。MainWindow.DocTabs.cs）
                if (screen.Subs != null) Dispatcher.BeginInvoke(new Action(() => RestoreDocTabs(screen)), DispatcherPriority.Loaded);
                return true;
            }

            RestorePanels(screen);
            RestoreSideTab(screen);
            return result == ScreenOpenFailed;
        }

        /// <summary>
        /// 起動のときの画面を戻し終えたか（2026-10-31）。それまでは画面の状態を書かない（RememberLastScreen）。
        /// カーソルは戻したあとで置くので、置き終わってから true にする。WordPress の記事は、読み込み直し終えてから。
        /// </summary>
        private bool _screenReady;

        /// <summary>覚えていた記事を読み込み直せなかったか。何も開いていない間は、覚えを空の画面で上書きしない（ReopenWordPressPost）。</summary>
        private bool _keepSavedScreen;

        /// <summary>WordPress の記事を、起動のときに読み込み直している最中か。</summary>
        private bool _wordPressRestoring;

        /// <summary>起動のときの画面を戻し終えたら呼ぶ（カーソルを置いたあと）。</summary>
        private void MarkScreenReady()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!_wordPressRestoring) _screenReady = true;
            }), DispatcherPriority.ApplicationIdle);
        }

        private static bool _rememberScheduled;

        /// <summary>
        /// 全部の画面の状態を app.json に書く（2026-10-31。前は閉じるときだけで、落ちた・VM ごと止めたときは前回の終了の画面に戻った）。
        /// ファイル・記事を開いた・ページを移ったとき（AfterStackChanged）、保存したとき、ほかのアプリに切り替えたとき（Deactivated）に呼ぶ。
        /// 続けて呼ばれても、手が空いたときに1回だけ書く。
        /// </summary>
        private void ScheduleRememberScreens()
        {
            if (_rememberScheduled) return;

            _rememberScheduled = true;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                _rememberScheduled = false;

                var started = PerfLog.Start();
                foreach (var window in OpenWindows.ToList())
                {
                    window.RememberLastScreen();
                    if (window.IsPrimary && window._screenReady)
                        _settings.LastFile = window.RememberableFile();
                }

                _settings.Save();
                PerfLog.Step("画面の状態を覚える", started);
            }), DispatcherPriority.ApplicationIdle);
        }

        /// <summary>
        /// 今の画面の状態とたたんでいた見出しを、設定（メモリの上）に覚える。終了するとき（app.json に書くのは StoreLayout）と、
        /// ScheduleRememberScreens から（ページを移った・保存した・ほかのアプリに切り替えたとき。app.json に書くのはそちら）。
        /// </summary>
        private void RememberLastScreen()
        {
            // 戻し終わる前（WordPress の記事を読み込み直している最中など）に書くと、覚えていた画面を空の画面で上書きしてしまう。
            if (!_screenReady) return;
            if (_keepSavedScreen && !HasDocument) return;

            var screen = CaptureScreen();
            screen.Subs = CaptureDocTabs();   // 同じ文書の、出していないタブ（MainWindow.DocTabs.cs）
            screen.MainTab = _tabs.Others.Count == 0 ? 0 : _tabs.ShownIndex;

            // WordPress の記事は一時ファイルなので、ページの並びではなく記事を覚える（起動したときに読み込み直す。2026-10-31）。
            var link = _stack.Count > 0 ? WordPressLinkOf(_stack[0]) : null;
            if (link != null)
            {
                screen.Pages = new List<PageState>();
                if (link.Id > 0)
                {
                    screen.WordPressSite = link.Site.Url;
                    screen.WordPressPost = link.Id;
                }
            }

            SavedScreen = screen;
            SavedCollapsed = _collapsedPaths.Count > 0 ? _collapsedPaths.ToList() : null;
        }
    }
}
