using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: セッションの切り替え（2026-12-05。利用者の希望: Claude のセッションを素早く見回して、そのまま会話を続けられる画面。
    // 軽く単体で動かしたいので、つまみから出す独立したウィンドウ。2026-12-14 から、3D のカードを回すのをやめ、左の列にカードで並べる）。
    // アプリの AI の会話は全部ここに並ぶ（2026-12-08 の組み替えの 3 で、エディタの AI の欄をやめて一本化。利用者の判断）。
    // 会話はアプリの本体の受け持ち（2026-12-08。AiHost。どのエディタの画面にも属さないので、エディタを閉じても止まらない）。
    // 端末はこのウィンドウに置く。会話どうしは名前（#1…）で互いに頼み合える。中身は Views/SessionSwitcherView。
    // 最後に触ったウィンドウ（AI に渡す「開いているウィンドウ」の段）には数えない（会話を選ぶための道具で、AI に頼む相手ではないため）。
    public partial class MainWindow
    {
        /// <summary>セッションの切り替えのウィンドウ（アプリに1つ）。</summary>
        private static AppWindow _sessionsWindow;

        private static SessionSwitcherView _sessions;

        /// <summary>セッションの切り替えのウィンドウが見えているか（最小化していても見えている扱い。付箋の列の見回りに使う）。</summary>
        internal static bool SessionsWindowVisible
        {
            get { return _sessionsWindow != null && _sessionsWindow.IsVisible; }
        }

        /// <summary>セッションの切り替えのウィンドウの中身を作ってあるか。</summary>
        internal static bool SessionsReady
        {
            get { return _sessions != null; }
        }

        /// <summary>セッションの切り替えで選んでいる会話の印。ウィンドウをまだ作っていなければ null。</summary>
        internal static string SelectedSessionId
        {
            get { return _sessions != null ? _sessions.SelectedId : null; }
        }

        /// <summary>セッションの切り替えで、その会話を選んで開く（ウィンドウは作ってあること）。</summary>
        internal static void OpenSessionCard(string id)
        {
            _sessions.OpenSession(id);
        }

        internal static bool SessionsShown
        {
            get { return _sessionsWindow != null && _sessionsWindow.IsShown && _sessionsWindow.WindowState != WindowState.Minimized; }
        }

        internal static void ShowSessions(bool activate)
        {
            EnsureSessions();
            AppCore.ShowAppWindow(_sessionsWindow, activate);
        }

        /// <summary>セッションの切り替えのウィンドウを作る（出さない。会話を戻すとき・作るときにも呼ぶ）。</summary>
        private static SessionSwitcherView EnsureSessions()
        {
            if (_sessionsWindow == null)
            {
                _sessions = new SessionSwitcherView
                {
                    List = SessionCards,
                    ReadScreen = ReadSessionScreen,
                    CloseSession = CloseSession,
                    NewSession = NewSessionIn,
                    MoveSession = MoveSessionTo,   // 左の列のカードをつかんで並べ替えた（2026-12-14）
                };
                _sessions.Retitle = AiTopicHost.RetitleSession;   // 「題を付け直す」（2026-12-14。Ai/AiTopicHost.cs）
                _sessions.SaveSummary = NotesHost.SaveSessionSummary;   // 「要約保存」と右の列のターミナルごとの付箋（2026-12-12。NotesHost.cs）
                _sessions.Side = NotesHost.BuildNotesPanel();
                _sessions.SelectedChanged += NotesHost.OnSessionSelected;   // 選ぶターミナルが替わったら、右の列もそのターミナルの付箋に
                _sessions.Footer = BuildSessionBar();   // 端末の下の段（渡した状態・ファイル・プロジェクトフォルダ・画面。MainWindow.SessionBar.cs）
                _sessions.LiveChanged += OnSessionLiveChanged;
                _sessionsWindow = AppCore.CreateAppWindow("セッション — Tsuzuri", _sessions, "sessions", false);
                // カードの並びでの Esc: ウィンドウを閉じる（隠す）。最後に出ているウィンドウなら何もしない（Esc 一発で、尋ねずにアプリを終えないように。2026-12-08）
                _sessions.CloseRequested = () =>
                {
                    if (AppCore.AnyShown(_sessionsWindow)) _sessionsWindow.Close();
                    else _sessionsWindow.Status("最後のウィンドウなので、Esc では閉じません（Tsuzuri を終えるなら、ウィンドウの × かつまみの「終了」）");
                };
                _sessions.Status = message => _sessionsWindow.Status(message);
            }
            return _sessions;
        }

        /// <summary>
        /// 会話の並びを変える（2026-12-14。利用者の希望: セッションの切り替えの左の列のカードを、手で並べ替えたい）。並びはそのまま app.json の sessionTabs に書き、次の起動でも同じ並びで戻す。
        /// 会話の名前（#1…）は変えない。
        /// </summary>
        private static void MoveSessionTo(string id, int index)
        {
            if (_appAi == null) return;
            var tab = _appAi.Tabs.FirstOrDefault(item => item.Id == id);
            if (tab == null) return;
            _appAi.Tabs.Remove(tab);
            _appAi.Tabs.Insert(Math.Max(0, Math.Min(index, _appAi.Tabs.Count)), tab);
            AppAi.Store();
        }

        /// <summary>このウィンドウの会話（並べ替えた並び。並べ替えていなければ作った順）。</summary>
        private static List<SessionCardInfo> SessionCards()
        {
            var cards = new List<SessionCardInfo>();
            if (_appAi == null) return cards;
            foreach (var tab in _appAi.Tabs)
                cards.Add(new SessionCardInfo
                {
                    Id = tab.Id,
                    Title = AiTopicHost.AiTabHeaderText(tab),
                    Folder = !string.IsNullOrEmpty(tab.Project) ? "プロジェクトフォルダ: " + tab.Project : string.Empty,
                    Where = string.Empty,
                });
            return cards;
        }

        /// <summary>アプリの中の会話を番号で探す。無ければ null。</summary>
        internal static AiTab FindAiTab(string id)
        {
            return AllAiTabs.FirstOrDefault(item => item.Id == id);
        }

        /// <summary>アプリの中の会話を番号で探して、機能の側に渡す形（印と名前）で返す。無ければ null（画面のスレッドで）。</summary>
        internal static AiTalk FindTalk(string id)
        {
            return TalkOf(FindAiTab(id));
        }

        /// <summary>今ある会話の印（画面のスレッドで。撮った絵の掃除が、閉じた会話の分を見分けるのに使う）。</summary>
        internal static HashSet<string> LiveTalkIds()
        {
            return new HashSet<string>(AppAi.Tabs.Select(tab => tab.Id ?? string.Empty), StringComparer.Ordinal);
        }

        /// <summary>
        /// 会話が許可待ちで止まっているのを通知で知らせる（2026-12-15。利用者の希望。Claude Code の Notification のフックから。MainWindow.AiHttp.cs）。
        /// セッションのウィンドウが前に出ていて、その会話の端末を出して触っている最中なら知らせない（見えているので。メーラー・Mattermost と同じ）。
        /// 題は会話の名前、文は Claude Code の知らせの文（「Claude needs your permission to use Bash」など。そのまま）。押すと、セッションのウィンドウを出して、その会話の端末を開く（2026-12-17。会話がもう無ければウィンドウを出すだけ）。
        /// </summary>
        private static void NotifyPermission(AiTab tab, string message)
        {
            if (_sessionsWindow != null && _sessionsWindow.IsVisible && _sessionsWindow.IsActive && _sessionsWindow.WindowState != WindowState.Minimized
                && _sessionBarId == tab.Id) return;
            ScheduleNotifier.Notify("claude", "許可待ち: " + (string.IsNullOrWhiteSpace(tab.Name) ? "会話" : tab.Name),
                string.IsNullOrWhiteSpace(message) ? "Claude が許可を待っています" : message.Trim(), delegate
                {
                    var id = tab.Id;
                    ShowSessions(true);
                    if (_sessions != null && FindAiTab(id) != null) _sessions.OpenSession(id);
                });
        }

        /// <summary>会話の端末の今の文字（count 行。カーソルの行まで。0 なら、さかのぼれる全部）。読めなければ null。</summary>
        private static async Task<string[]> ReadSessionScreen(string id, int count)
        {
            var found = FindAiTab(id);
            if (found == null || found.View == null) return null;
            var task = found.View.RunScriptAsync("window.tsuzuriScreen ? window.tsuzuriScreen(" + Math.Max(0, count).ToString(System.Globalization.CultureInfo.InvariantCulture) + ") : null");
            if (task == null) return null;
            var json = await task;
            if (string.IsNullOrEmpty(json) || json == "null") return null;
            try
            {
                var screen = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
                object lines;
                if (screen == null || !screen.TryGetValue("lines", out lines) || !(lines is IEnumerable)) return null;
                return ((IEnumerable)lines).Cast<object>().Select(line => line as string ?? string.Empty).ToArray();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// このウィンドウに新しい会話を作る（2026-12-07。作業フォルダは AppSessionFolder）。作った会話の番号。
        /// 会話はアプリの本体の受け持ち（2026-12-08。どのエディタの画面にも属さないので、エディタの画面を閉じても止まらない）。
        /// </summary>
        private static string NewSessionIn()
        {
            return AddSwitcherTab(string.Empty, null).Id;
        }

        /// <summary>
        /// 起動したとき、セッションの切り替えの会話を戻す（app.json の sessionTabs。アプリで1回）。画面が前に出るのを待たない。
        /// 端末はセッションの切り替えのウィンドウに置き、claude は左の列のカードを押して初めて端末を出したときに続きから起動する。
        /// 話しかける前に閉じた会話は、claude がディスクに残していないので戻さない。
        /// ただし付箋のあるターミナルは、戻せない会話（ほかのパソコンの会話・話しかける前に終えた会話）や /exit した会話でも、新しい会話のターミナルとして戻す
        /// （2026-12-12 の 2 回目の見直し。付箋が消えるのは、利用者がターミナルを閉じたときだけ）。
        /// </summary>
        private static void RestoreSessionTabs()
        {
            var saved = AppCore.Settings.SessionTabs;
            if (saved == null || _appAi != null) return;
            foreach (var state in saved.ToList())
            {
                if (!string.IsNullOrEmpty(state.Session) && ClaudeConversationExists(state.Session))
                {
                    AddSwitcherTab(null, state);
                    continue;
                }
                if (!NotesHost.NotesFolderHasAny(state.Notes))
                {
                    NotesHost.DeleteEmptyNotesFolder(state.Notes);
                    continue;
                }
                // 新しい会話なので、前の会話のフォルダでは起動しない（今の状態が「続きから起動した」と言わないように）。プロジェクトフォルダがあればそこ、無ければ Tsuzuri のフォルダ
                string stamp = null;
                var retired = NotesHost.RetireClaudeSummary(state.Notes, ref stamp);
                var carried = AddSwitcherTab(string.Empty, new AiTabState { Session = null, Folder = state.Project, Name = state.Name, Project = state.Project, Topic = state.Topic, Notes = state.Notes });
                carried.NotesCarried = true;
                carried.NotesCarriedWhy = "前の会話を戻せなかった（記録がこのパソコンに無い・claude を終えていた・話しかける前に終えた）ので、Tsuzuri を起動したときに";
                carried.NotesCarriedRetired = retired;
                carried.NotesCarriedStamp = stamp;
            }
            AppAi.Store();   // 戻せなかった会話を覚えから外す
        }

        /// <summary>
        /// 会話を閉じる（中の PowerShell と claude も終わる。次の起動でも戻さない）。考え中・許可待ちなら、先に尋ねる
        /// （2026-12-08 のレビュー。前は「カードに戻す」の隣のボタン1回で、作業中の claude も止めていた。アプリを終えるときは尋ねるのに、1つ閉じるときは尋ねなかった）。
        /// </summary>
        private static async void CloseSession(string id)
        {
            var found = FindAiTab(id);
            if (found == null || found.Closing) return;
            found.Closing = true;
            try
            {
                string[] lines = null;
                if (found.View != null && found.View.IsRunning)
                {
                    try
                    {
                        var task = ReadSessionScreen(id, 14);
                        if (await Task.WhenAny(task, Task.Delay(1500)) == task) lines = task.Result;
                    }
                    catch (Exception)
                    {
                    }
                }
                var state = SessionSwitcherView.StateOf(lines);
                // 消すのはフォルダごとなので、付箋の決まりに合わないファイル（画像など）も数える（2026-12-12 の他スレッドのレビュー: 画像だけのフォルダが確かめずに消えた）
                var notes = NotesHost.NoteCount(found);
                var others = Math.Max(0, NotesHost.NotesFolderFileCount(found) - notes);
                var notesNote = notes > 0 || others > 0
                    ? "この会話の" + (notes > 0 ? "付箋 " + notes + " 件" : string.Empty) + (notes > 0 && others > 0 ? "と、" : string.Empty)
                      + (others > 0 ? "付箋のフォルダのほかのファイル " + others + " 件（画像など）" : string.Empty) + "も消えます（残したいものは、カードのコピーでエディタへ）。"
                    : string.Empty;
                if (state == "考え中" || state == "許可待ち")
                {
                    var answer = Tsuzuri.Views.Dialog.Show(DialogOwnerFor(_sessionsWindow),
                        "会話 " + (found.Name ?? string.Empty) + " は作業中です（" + state + "）。閉じると止まり、次の起動でも戻しません。" + notesNote + Environment.NewLine + "この会話を閉じますか？",
                        "この会話を閉じる", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                    if (answer != MessageBoxResult.OK) return;
                }
                else
                {
                    // 付箋があれば、消えることを確かめる（2026-12-12 の見直し: 要約を作った直後に 1 回押すだけで消えていた）
                    if (notesNote.Length > 0)
                    {
                        var answer = Tsuzuri.Views.Dialog.Show(DialogOwnerFor(_sessionsWindow),
                            "会話 " + (found.Name ?? string.Empty) + " を閉じると、" + notesNote + Environment.NewLine + "この会話を閉じますか？",
                            "この会話を閉じる", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                        if (answer != MessageBoxResult.OK) return;
                    }
                }
                if (FindAiTab(id) != found) return;   // 尋ねている間に閉じた・終えた
                DisposeAiTab(found);
                NotesHost.DeleteNotesOf(found);   // 閉じたターミナルの付箋はフォルダごと消す（2026-12-12。利用者の判断）
                if (_sessions != null) _sessions.Reload();
            }
            finally
            {
                found.Closing = false;
            }
        }
    }
}
