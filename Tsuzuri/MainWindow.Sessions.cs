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
    // MainWindow の一部: セッションの切り替え（2026-12-05。利用者の希望: 昔の Windows の 3D の Alt+Tab のように、Claude のセッションを素早く見回して、
    // そのまま会話を続けられる画面。軽く単体で動かしたいので、つまみから出す独立したウィンドウ）。
    // アプリの AI の会話は全部ここに並ぶ（2026-12-08 の組み替えの 3 で、エディタの AI の欄をやめて一本化。利用者の判断）。
    // 会話はアプリの本体の受け持ち（2026-12-08。AiHost。どのエディタの画面にも属さないので、エディタを閉じても止まらない）。
    // 端末はこのウィンドウに置く。会話どうしは名前（#1…）で互いに頼み合える。中身は Views/SessionSwitcherView。
    // 最後に触ったウィンドウ（AI に渡す「開いているウィンドウ」の段）には数えない（会話を選ぶための道具で、AI に頼む相手ではないため）。
    public partial class MainWindow
    {
        /// <summary>セッションの切り替えのウィンドウ（アプリに1つ）。</summary>
        private static AppWindow _sessionsWindow;

        private static SessionSwitcherView _sessions;

        private static bool SessionsShown
        {
            get { return _sessionsWindow != null && _sessionsWindow.IsVisible && _sessionsWindow.WindowState != WindowState.Minimized; }
        }

        /// <summary>つまみ: セッションの切り替えを出す（出していれば閉じる）。</summary>
        private void ToggleSessions()
        {
            if (AppCore.HideIfShown(_sessionsWindow)) return;
            ShowSessions(true);
        }

        private static void ShowSessions(bool activate)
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
                };
                _sessions.NewShell = AddSessionShellByUser;   // 右の共通ターミナル（2026-12-08。MainWindow.SessionShells.cs）
                _sessions.ShellWidth = AppCore.Settings.SessionShellWidth;
                _sessions.ShellWidthChanged += width =>
                {
                    AppCore.Settings.SessionShellWidth = width;
                    AppCore.Settings.Save();
                };
                _sessions.Footer = BuildSessionBar();   // 端末の下の段（渡した状態・ファイル・プロジェクトフォルダ・画面。MainWindow.SessionBar.cs）
                _sessions.LiveChanged += OnSessionLiveChanged;
                _sessionsWindow = AppCore.CreateAppWindow("セッション — Tsuzuri", _sessions, "sessions", false);
                _sessions.CloseRequested = () => _sessionsWindow.Close();
                _sessions.Status = message => _sessionsWindow.Status(message);
            }
            return _sessions;
        }

        /// <summary>このウィンドウの会話（作った順）。</summary>
        private static List<SessionCardInfo> SessionCards()
        {
            var cards = new List<SessionCardInfo>();
            if (_appAi == null) return cards;
            foreach (var tab in _appAi.Tabs)
                cards.Add(new SessionCardInfo
                {
                    Id = tab.Id,
                    Title = AiTabHeaderText(tab),
                    Folder = !string.IsNullOrEmpty(tab.Project) ? "プロジェクトフォルダ: " + tab.Project : string.Empty,
                    Where = string.Empty,
                });
            return cards;
        }

        /// <summary>アプリの中の会話を番号で探す。無ければ null。</summary>
        private static AiTab FindAiTab(string id)
        {
            return AllAiTabs.FirstOrDefault(item => item.Id == id);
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
        /// 端末はセッションの切り替えのウィンドウに置き、claude はカードを押して初めて端末を出したときに続きから起動する。
        /// 話しかける前に閉じた会話は、claude がディスクに残していないので戻さない。
        /// </summary>
        private static void RestoreSessionTabs()
        {
            var saved = AppCore.Settings.SessionTabs;
            if (saved == null || _appAi != null) return;
            foreach (var state in saved.ToList())
            {
                if (!ClaudeConversationExists(state.Session)) continue;
                AddSwitcherTab(null, state);
            }
            AppAi.Store();   // 戻せなかった会話を覚えから外す
        }

        /// <summary>会話を閉じる（中の PowerShell と claude も終わる）。</summary>
        private static void CloseSession(string id)
        {
            var found = FindAiTab(id);
            if (found == null) return;
            DisposeAiTab(found);
        }
    }
}
