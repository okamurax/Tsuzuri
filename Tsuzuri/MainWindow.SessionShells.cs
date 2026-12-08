using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Threading;

namespace Tsuzuri
{
    // MainWindow の一部: セッションの切り替えのウィンドウの共通ターミナル（2026-12-08。組み替えの 2。利用者の判断）。
    // ・ウィンドウの右にタイルで並べる（1つなら右の全部、2つなら上下に2等分…）。回すのは会話のカードだけ
    // ・幾つでも持て、T1・T2… と名前を付ける（使っていないいちばん小さい番号）。このウィンドウのどの会話からも同じものを使う（会話に結びつけない）
    // ・Claude は terminal.ps1 の -Terminal で名前を選ぶ。1つだけなら選ばなくてよい。-Open で、無ければ作って出す。-Open -New でもう1つ作る
    // ・中身（文字を置く・画面を読む・書き出す）は SharedTerminal。アプリの本体のもので、エディタの画面を閉じても切れない。アプリを終えるときに閉じる
    // ・次の起動では戻さない（中の PowerShell や ssh は続けられないため）
    // 2026-12-08 の組み替えの 3 で、エディタの AI の欄（とその下の共通ターミナル）は無くなった。共通ターミナルはここに並ぶものだけ。
    public partial class MainWindow
    {
        /// <summary>セッションの切り替えのウィンドウの共通ターミナル（名前の順とは限らない）。</summary>
        private static readonly List<SharedTerminal> SessionShells = new List<SharedTerminal>();

        /// <summary>次に作る共通ターミナルの番号（閉じた番号は使い回さない。前の頼みで見た T2 と、作り直した別の T2 を取り違えないように。2026-12-08 のレビュー）。</summary>
        private static int _nextShellNumber = 1;

        /// <summary>共通ターミナルを1つ作って右に足す（画面のスレッドで）。ウィンドウを作っていなければ作る。</summary>
        private static SharedTerminal NewSessionShell()
        {
            var number = _nextShellNumber++;
            var made = new SharedTerminal("T" + number, () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            SessionShells.Add(made);
            var view = EnsureSessions();
            made.StatusChanged += text => { if (_sessions != null) _sessions.SetShellStatus(made.View, text); };
            view.AddShell(made.Name, made.View, () => CloseSessionShell(made));
            return made;
        }

        /// <summary>「＋ 共通ターミナル」: 作って出し、キーボードを渡す。</summary>
        private static void AddSessionShellByUser()
        {
            var made = NewSessionShell();
            ShowSessions(true);
            _sessions.FocusShell(made.View);
            SessionStatus("共通ターミナル " + made.Name + " を足しました（このウィンドウのどの会話からも使えます。Claude には名前で頼めます）");
        }

        /// <summary>共通ターミナルを閉じる（中の PowerShell も終わる）。</summary>
        private static void CloseSessionShell(SharedTerminal shell)
        {
            if (!SessionShells.Remove(shell)) return;
            if (_sessions != null) _sessions.RemoveShell(shell.View);
            shell.Dispose();
            try
            {
                File.Delete(SessionShellDumpPath(shell));
            }
            catch (Exception)
            {
            }
        }

        /// <summary>アプリを終えるとき: 全部閉じる。</summary>
        private static void CloseSessionShells()
        {
            foreach (var shell in SessionShells.ToList()) CloseSessionShell(shell);
        }

        /// <summary>全部を書き出すファイル（共通ターミナルごと）。</summary>
        private static string SessionShellDumpPath(SharedTerminal shell)
        {
            return Path.Combine(AiFolder, "terminal-" + Process.GetCurrentProcess().Id + "-app-" + shell.Name + ".txt");
        }

        /// <summary>名前の一覧（「T1・T2」）。</summary>
        private static string SessionShellNames()
        {
            return string.Join("・", SessionShells.OrderBy(shell => shell.Name.Length).ThenBy(shell => shell.Name, StringComparer.Ordinal).Select(shell => shell.Name));
        }

        /// <summary>
        /// 名前で選ぶ（画面のスレッドで）。名前が無ければ、1つだけのときはそれ。選べなければ null と、Claude に返すわけ。
        /// 名前は「T1」「t1」「1」のどれでもよい。
        /// </summary>
        private static SharedTerminal PickSessionShell(string name, out string problem)
        {
            problem = null;
            if (!string.IsNullOrWhiteSpace(name))
            {
                var wanted = name.Trim();
                if (!wanted.StartsWith("T", StringComparison.OrdinalIgnoreCase)) wanted = "T" + wanted;
                var found = SessionShells.FirstOrDefault(shell => string.Equals(shell.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (found == null)
                    problem = "共通ターミナル " + name.Trim() + " は無い。" + (SessionShells.Count == 0 ? "共通ターミナルは1つも無い（-Open で出す）。" : "今あるのは " + SessionShellNames() + "。");
                else if (found.Ended)
                {
                    problem = EndedProblem(found);
                    return null;
                }
                return found;
            }
            if (SessionShells.Count == 1)
            {
                if (!SessionShells[0].Ended) return SessionShells[0];
                problem = EndedProblem(SessionShells[0]);
                return null;
            }
            problem = SessionShells.Count == 0
                ? "共通ターミナルが無い。-Open で出してから頼み直す。"
                : "共通ターミナルが " + SessionShells.Count + " つある（" + SessionShellNames() + "）。-Terminal で名前を付けて頼み直す（どれか分からなければ利用者に尋ねる）。";
            return null;
        }

        /// <summary>中の PowerShell が終わっている共通ターミナルを頼まれたときの断り。</summary>
        private static string EndedProblem(SharedTerminal shell)
        {
            return shell.Label + " は中の PowerShell が終わっている（タイルは残っている）。閉じるのは利用者（タイルの「閉じる」）。別のものが要れば、利用者に頼まれたうえで -Open -New で作る。";
        }

        /// <summary>
        /// セッションの切り替えの会話からの共通ターミナルの頼み（パイプのスレッドから。AiHost.Serve の shell-*）。
        /// kind は shell-open・shell-dump・shell-type、name は -Terminal の名前（無ければ空）、text は置く文字（shell-type だけ）、fresh は -Open -New、enter は -Enter（置いて Enter まで押す）。
        /// 返すのは「ok」か「error」と、Claude に見せる一言（タブ区切り）。
        /// </summary>
        private static string ServeSessionShell(string kind, string name, string text, bool fresh, bool enter)
        {
            if (kind == "shell-open")
            {
                SharedTerminal shell = null;
                string problem = null;
                var already = false;
                try
                {
                    AppDispatcher.Invoke(new Action(delegate
                    {
                        if (fresh || (SessionShells.Count == 0 && string.IsNullOrWhiteSpace(name))) shell = NewSessionShell();
                        else shell = PickSessionShell(name, out problem);
                        if (shell == null) return;
                        already = shell.IsRunning && SessionsShown;
                        if (!SessionsShown) ShowSessions(false);   // 出すだけで、キーボードは取らない（利用者が会話で打っていることがある）
                    }), TimeSpan.FromSeconds(10));
                }
                catch (Exception ex)
                {
                    return "error\t共通ターミナルを出せなかった: " + ex.Message;
                }
                if (shell == null) return "error\t" + (problem ?? "共通ターミナルを出せなかった。");
                if (already) return "ok\t" + shell.Label + " はもう出ていた。";
                return WaitShellRunning(shell, shell.Label + " を出した");
            }

            SharedTerminal target = null;
            string why = null;
            try
            {
                AppDispatcher.Invoke(new Action(delegate { target = PickSessionShell(name, out why); }), TimeSpan.FromSeconds(10));
            }
            catch (Exception)
            {
                why = "画面が応えなかった。少し待ってから頼み直す。";
            }
            if (target == null) return "error\t" + (why ?? "共通ターミナルを選べなかった。");

            if (kind == "shell-dump") return target.Dump(SessionShellDumpPath(target));

            if (text == null) return "error\t置く文字を読めなかった。";
            var screen = target.ReadScreen(1, 2000);
            return AppDispatcher.Invoke(new Func<string>(() => target.Type(text, screen != null && screen.Bracketed, enter)));
        }

        /// <summary>出した共通ターミナルの PowerShell が動き出すまで 15 秒まで待つ（パイプのスレッドから）。返すのは「ok」か「error」と一言。</summary>
        private static string WaitShellRunning(SharedTerminal shell, string done)
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < until)
            {
                bool running;
                try
                {
                    running = AppDispatcher.Invoke(new Func<bool>(() => shell != null && shell.IsRunning));
                }
                catch (Exception)
                {
                    running = false;
                }
                if (running) return "ok\t" + done + "（PowerShell が動いている）。";
                System.Threading.Thread.Sleep(200);
            }
            return "error\t" + done + "が、15 秒たっても PowerShell が動き出さない。利用者に伝える。";
        }

        /// <summary>話しかけられたときに、全部の共通ターミナルの画面を読んで覚える（パイプのスレッドから。今の状態に書く）。</summary>
        private static void CaptureSessionShellScreens()
        {
            List<SharedTerminal> shells;
            try
            {
                shells = AppDispatcher.Invoke(new Func<List<SharedTerminal>>(() => SessionShells.ToList()), TimeSpan.FromSeconds(5)) as List<SharedTerminal>;
            }
            catch (Exception)
            {
                return;
            }
            if (shells == null) return;
            foreach (var shell in shells) shell.Screen = shell.ReadScreen(SharedTerminal.TailLines, 2000);
        }

        /// <summary>今の状態に足す、共通ターミナルの段（画面のスレッドで。名前の順に、動いているもの全部）。無ければ何も足さない。</summary>
        private static void AppendSessionShellsContext(StringBuilder text)
        {
            var shells = SessionShells.OrderBy(shell => shell.Name.Length).ThenBy(shell => shell.Name, StringComparer.Ordinal).ToList();
            if (shells.Count == 0) return;
            if (shells.Count > 1)
                text.Append("共通ターミナルは ").Append(shells.Count).Append(" つ（").Append(string.Join("・", shells.Select(shell => shell.Name))).Append("。中の PowerShell が終わっているものも数える）。terminal.ps1 では -Terminal で名前を付けて選ぶ。\n");
            foreach (var shell in shells)
            {
                if (shell.Ended) text.Append(shell.Label).Append(": 中の PowerShell が終わっている（タイルは残っている。画面は渡していない。使えないので、閉じるのは利用者がタイルの「閉じる」で）。\n");
                else if (!shell.IsRunning) text.Append(shell.Label).Append(": まだ PowerShell が動き出していない（セッションの切り替えのウィンドウを出すと動き出す。-Open で出せる）。\n");
                else shell.AppendContext(text, SessionsShown ? null : "今はセッションの切り替えのウィンドウを出していない", Fenced);
            }
        }
    }
}
