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
    // 並べるのは、このウィンドウの会話だけ（2026-12-07。利用者の判断: AI の欄の会話を2か所に出さない。前は全部の画面の AI の欄の会話のタブを並べ、確定すると端末を借りていた）。
    // 会話はどれかのエディタの画面のもの（AiTab.InSwitcher。作るときに選んだ画面の文書を話題にし、フック・今の状態・名前 #1…・次の起動で戻すのは AI の欄の会話と同じ）で、
    // 端末だけをこのウィンドウに置く。AI の欄の会話とは、名前（#1…）で互いに頼み合える。中身は Views/SessionSwitcherView。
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
                _sessions.Footer = BuildSessionBar();   // 端末の下の段（渡した状態・ファイル・プロジェクトフォルダ・画面。MainWindow.SessionBar.cs）
                _sessions.LiveChanged += OnSessionLiveChanged;
                _sessionsWindow = AppCore.CreateAppWindow("セッション — Tsuzuri", _sessions, "sessions", false);
                _sessions.CloseRequested = () => _sessionsWindow.Close();
                _sessions.Status = message => _sessionsWindow.Status(message);
            }
            return _sessions;
        }

        /// <summary>このウィンドウの会話（持ち主の画面の順、その中は作った順。持ち主の画面は仕組みのためだけなので、題には出さない）。</summary>
        private static List<SessionCardInfo> SessionCards()
        {
            var cards = new List<SessionCardInfo>();
            foreach (var window in OpenWindows)
                foreach (var tab in window._aiTabs.Where(item => item.InSwitcher))
                    cards.Add(new SessionCardInfo
                    {
                        Id = tab.Id,
                        Title = AiTabHeaderText(tab),
                        Folder = !string.IsNullOrEmpty(tab.Project) ? "プロジェクトフォルダ: " + tab.Project : string.Empty,
                        Where = string.Empty,
                    });
            return cards;
        }

        private static Tuple<MainWindow, AiTab> FindAiTab(string id)
        {
            foreach (var window in OpenWindows)
            {
                var tab = window._aiTabs.FirstOrDefault(item => item.Id == id);
                if (tab != null) return Tuple.Create(window, tab);
            }
            return null;
        }

        /// <summary>会話の端末の今の文字（count 行。カーソルの行まで。0 なら、さかのぼれる全部）。読めなければ null。</summary>
        private static async Task<string[]> ReadSessionScreen(string id, int count)
        {
            var found = FindAiTab(id);
            if (found == null || found.Item2.View == null) return null;
            var task = found.Item2.View.RunScriptAsync("window.tsuzuriScreen ? window.tsuzuriScreen(" + Math.Max(0, count).ToString(System.Globalization.CultureInfo.InvariantCulture) + ") : null");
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
        /// このウィンドウに新しい会話を作る（2026-12-07。エディタに結びつけない、つまみで出すアプリを扱うための会話。作業フォルダは AppSessionFolder）。作った会話の番号（作らなかったら null）。
        /// 会話のフック・名前の仕組みは画面ごとなので、前に出ている画面に預ける（その画面の文書は渡さない）。
        /// </summary>
        private static string NewSessionIn()
        {
            var window = FrontWindow() ?? OpenWindows.FirstOrDefault();
            if (window == null) return null;
            return window.AddAiTab(string.Empty, null, true).Id;
        }

        /// <summary>
        /// 起動したとき、この画面のものだったセッションの切り替えの会話を戻す（2026-12-07 のレビュー。AI の欄の会話と違い、画面が前に出るのを待たない）。
        /// 端末はセッションの切り替えのウィンドウに置き、claude はカードを押して初めて端末を出したときに続きから起動する。
        /// </summary>
        private void RestoreSwitcherTabs()
        {
            var saved = SavedAiTabs;
            if (saved == null) return;
            foreach (var state in saved.Where(item => item.Switcher).ToList())
            {
                if (!ClaudeConversationExists(state.Session)) continue;
                if (_aiTabs.Any(tab => tab.SessionId == state.Session)) continue;
                AddAiTab(null, state);
            }
        }

        /// <summary>このウィンドウの会話を閉じる（中の PowerShell と claude も終わる。AI の欄のタブの × と同じ）。</summary>
        private static void CloseSession(string id)
        {
            var found = FindAiTab(id);
            if (found == null || !found.Item2.InSwitcher) return;
            found.Item1.CloseAiTab(found.Item2);
        }

        /// <summary>
        /// この画面だけを閉じるとき（アプリは続く）: この画面に預けていたセッションの切り替えの会話を、ほかの画面に預け直して続きから開き直す（2026-12-07）。
        /// 会話のフック・今の状態は画面ごとなので、端末はそのまま移せず、claude を --resume で起動し直す（考えている途中なら、そこで止まる）。
        /// まだ話しかけていない会話は claude が残していないので、開き直さない。StopAi のあとに呼ぶ。
        /// </summary>
        private void HandOverSwitcherSessions()
        {
            var front = FrontWindow();
            var target = front != null && !ReferenceEquals(front, this) ? front : OpenWindows.FirstOrDefault(window => !ReferenceEquals(window, this));
            if (target == null) return;
            var moved = 0;
            foreach (var tab in _aiTabs.Where(item => item.InSwitcher && item.SessionId != null).ToList())
            {
                if (!ClaudeConversationExists(tab.SessionId)) continue;
                var state = new AiTabState { Session = tab.SessionId, Folder = tab.Folder, Name = tab.Name, Project = tab.Project, Pin = tab.Pin, Topic = tab.Topic, Switcher = true };
                tab.Name = null;   // 名前（#1…）を、開き直す会話がそのまま使えるように空ける
                target.AddAiTab(null, state);
                moved++;
            }
            if (moved == 0) return;
            target.StoreAiTabs();
            if (_sessionsWindow != null) _sessionsWindow.Status("閉じた画面に預けていた会話 " + moved + " つを、続きから開き直しました（カードを押すと起動します）");
        }
    }
}
