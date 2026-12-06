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
    // 並べるのは、全部の画面の AI の欄の会話のタブ（今は開いていない過去の会話は並べない。利用者の判断で、まずこれだけ）。中身は Views/SessionSwitcherView。
    // 最後に触ったウィンドウ（AI に渡す「開いているウィンドウ」の段）には数えない（会話を選ぶための道具で、AI に頼む相手ではないため）。
    public partial class MainWindow
    {
        /// <summary>セッションの切り替えのウィンドウ（アプリに1つ）。</summary>
        private static AppWindow _sessionsWindow;

        private static SessionSwitcherView _sessions;

        private bool SessionsShown
        {
            get { return _sessionsWindow != null && _sessionsWindow.IsVisible && _sessionsWindow.WindowState != WindowState.Minimized; }
        }

        private void SessionsTab_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (e.ClickCount > 1) return;
            ToggleSessions();
        }

        /// <summary>つまみ: セッションの切り替えを出す（出していれば閉じる）。</summary>
        private void ToggleSessions()
        {
            if (HideIfShown(_sessionsWindow)) return;
            ShowSessions(true);
        }

        private void ShowSessions(bool activate)
        {
            if (_sessionsWindow == null)
            {
                _sessions = new SessionSwitcherView
                {
                    List = SessionCards,
                    ReadScreen = ReadSessionScreen,
                    Send = SendToSession,
                    OpenTab = OpenSessionTab,
                    Screens = SessionScreens,
                    DefaultScreen = () => FrontWindow()?._windowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    NewSession = NewSessionIn,
                    ProjectOf = SessionProject,
                    SetProject = SetSessionProject,
                };
                // 確定したときに右に出すファイラー（2026-12-06。ランチャーのファイラーと同じ部品をもう1つ。開く・作る・名前を変えるは、ランチャーのファイラーと同じく前に出ている画面に頼む）
                _sessions.Filer = new FilerView(message => { if (_sessionsWindow != null) _sessionsWindow.Status(message); },
                    path => { var front = FrontWindow(); if (front != null) front.OpenInApp(path); },
                    path => { var front = FrontWindow(); return front != null && front.CreateFromFiler(path); },
                    path => { var front = FrontWindow(); return front != null && front.IsInUse(path); },
                    (from, to, isFolder) => { var front = FrontWindow(); return front != null ? front.OnFilerRenamed(from, to, isFolder) : null; });
                _sessionsWindow = CreateAppWindow("セッション — Tsuzuri", _sessions, "sessions", false);
                _sessions.CloseRequested = () => _sessionsWindow.Close();
                _sessions.Status = message => _sessionsWindow.Status(message);
            }
            ShowAppWindow(_sessionsWindow, activate);
        }

        /// <summary>全部の画面の AI の欄の会話のタブ（画面の順、その中はタブの順）。</summary>
        private static List<SessionCardInfo> SessionCards()
        {
            var many = OpenWindows.Count(window => window._aiTabs.Count > 0) > 1;
            var cards = new List<SessionCardInfo>();
            foreach (var window in OpenWindows)
            {
                // 題の前に、その画面で開いている文書の名前を付ける（2026-12-06。利用者の希望: どのファイルの端末か分かるように）
                var document = window.HasDocument ? System.IO.Path.GetFileNameWithoutExtension(window.Active.FilePath) + " — " : string.Empty;
                foreach (var tab in window._aiTabs)
                    cards.Add(new SessionCardInfo
                    {
                        Id = tab.Id,
                        Title = document + AiTabHeaderText(tab),
                        Folder = tab.Folder ?? string.Empty,
                        Where = many ? "画面 " + window._windowNumber : string.Empty,
                    });
            }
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
        /// 会話に送る（打って Enter と同じ）。1行なら打つのと同じに文字を送り、何行もあれば貼り付けの形（bracketed paste）で送る（途中の改行で送られないように）。
        /// Enter は少しあとに送る（続けて送ると、貼り付けの途中と取られることがある）。
        /// </summary>
        private static bool SendToSession(string id, string text)
        {
            var found = FindAiTab(id);
            if (found == null || found.Item2.View == null || !found.Item2.View.IsRunning) return false;
            var view = found.Item2.View;
            var body = text.Replace("\r\n", "\n");
            var sent = body.Contains("\n") ? view.WriteInput("\u001b[200~" + body.Replace("\n", "\r") + "\u001b[201~") : view.WriteInput(body);
            if (!sent) return false;
            var enter = new DispatcherTimer(DispatcherPriority.Normal, found.Item1.Dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
            enter.Tick += delegate
            {
                enter.Stop();
                view.WriteInput("\r");
            };
            enter.Start();
            return true;
        }

        /// <summary>その会話のプロジェクトフォルダ（無ければ null）と、会話を始めたフォルダ（無ければ null）。</summary>
        private static Tuple<string, string> SessionProject(string id)
        {
            var found = FindAiTab(id);
            return found == null ? null : Tuple.Create(found.Item2.Project, found.Item2.Folder);
        }

        /// <summary>
        /// その会話のプロジェクトフォルダを替える（セッションの切り替えの右のファイラーの「このフォルダをプロジェクトフォルダにする」。2026-12-06）。
        /// ランチャーのファイラーの同じボタン（UseFilerFolderForAi）と同じく、AI の欄の段を描き直して覚える。
        /// </summary>
        private static string SetSessionProject(string id, string folder)
        {
            var found = FindAiTab(id);
            if (found == null) return "会話が見つかりません";
            if (string.IsNullOrEmpty(folder) || !System.IO.Directory.Exists(folder)) return "フォルダが見つかりません";
            var window = found.Item1;
            var tab = found.Item2;
            tab.Project = folder;
            if (ReferenceEquals(window._aiTab, tab)) window.RefreshAiPinRows();
            window.StoreAiTabs();
            return "AI の会話" + (string.IsNullOrEmpty(tab.Name) ? string.Empty : " " + tab.Name) + " のプロジェクトフォルダにしました: " + folder;
        }

        /// <summary>新しい会話を作れるエディタの画面（「画面 2 — 文書の名前」）。</summary>
        private static List<KeyValuePair<string, string>> SessionScreens()
        {
            return OpenWindows.Select(window => new KeyValuePair<string, string>(
                window._windowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "画面 " + window._windowNumber + (window.HasDocument ? " — " + System.IO.Path.GetFileNameWithoutExtension(window.Active.FilePath) : "（文書なし）"))).ToList();
        }

        /// <summary>
        /// その画面の AI の欄に、新しい会話のタブを作る（エディタの AI の欄の「＋」と同じ。2026-12-05。利用者の判断: 最後に使ったエディタの画面の AI の欄のタブにする）。
        /// 文書を開いていない画面なら、「＋」と同じく .md を作って開くかを尋ねる（CanStartAi）。AI の欄を閉じていれば開く（閉じたままだと端末の大きさが無く、claude が起動しないため）。
        /// 作ったあとは、セッションの切り替えを前に戻す（作った会話は、切り替えの中でそのまま続けられる）。
        /// </summary>
        private static string NewSessionIn(string key)
        {
            var window = OpenWindows.FirstOrDefault(item => item._windowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) == key);
            if (window == null) return null;
            if (!window.CanStartAi()) return null;
            var before = window._aiTabs.ToList();
            window.AddAiTab(string.Empty);
            var tab = window._aiTabs.FirstOrDefault(item => !before.Contains(item));
            if (tab == null) return null;
            if (window.AiPane.Visibility != Visibility.Visible) window.ShowAiPane();
            if (_sessionsWindow != null)
                window.Dispatcher.BeginInvoke(new Action(() => _sessionsWindow.Activate()), DispatcherPriority.ApplicationIdle);   // 端末に移ったキーボードを、切り替えへ戻す
            return tab.Id;
        }

        /// <summary>その会話のタブを、エディタの AI の欄で開く（画面を前に出し、欄を出してタブを選ぶ）。セッションの切り替えは閉じる。</summary>
        private static void OpenSessionTab(string id)
        {
            var found = FindAiTab(id);
            if (found == null) return;
            var window = found.Item1;
            if (_sessionsWindow != null) _sessionsWindow.Close();
            if (!window.IsOnScreen) window.BringForward(FrontWindow(), true);
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            if (window.AiPane.Visibility != Visibility.Visible) window.ShowAiPane();
            window.SelectAiTab(found.Item2);
            window.FocusAiTerminal(found.Item2);
        }
    }
}
