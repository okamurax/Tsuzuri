using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    public partial class MainWindow
    {
        /// <summary>
        /// 会話の受け持ち（2026-12-08。組み替えの 1c。利用者の判断: エディタを特別扱いせず、AI の会話はいずれセッションの切り替え（3D）に一本化する）。
        /// claude を起動する設定、フックの受け口（パイプ・HTTP）、今の状態の書き出し、会話の一覧と覚えを持つ。
        /// エディタの画面ごとに1つ（AI の欄の会話。Editor がその画面）と、アプリの本体に1つ（セッションの切り替えの会話。Editor は null）。
        /// アプリの本体の会話は、どのエディタの画面にも属さないので、エディタの画面を閉じても止まらない。
        /// 中の会話から MainWindow の部品（文書・図エディタ・メーラーなど）を使うので、MainWindow の中の型にしている。
        /// </summary>
        private sealed partial class AiHost
        {
            /// <summary>受け持ちを見分ける名前（パイプ・設定・今の状態のファイルの名前に使う）。エディタの画面なら WindowKey、アプリの本体なら「プロセスの番号-app」。</summary>
            internal readonly string Key;

            /// <summary>この受け持ちのエディタの画面。アプリの本体の会話（セッションの切り替え）なら null。</summary>
            internal readonly MainWindow Editor;

            internal AiHost(string key, MainWindow editor)
            {
                Key = key;
                Editor = editor;
            }

            /// <summary>この受け持ちだけのパイプの名前。受け持ちが2つあっても、それぞれのフックがそれぞれへ知らせる（2026-10-31。前はアプリに1つ）。</summary>
            internal string PipeName
            {
                get { return "Tsuzuri-" + Key; }
            }

            /// <summary>今の状態を書き出すファイル。claude を一度でも起動するまでは null（書き出さない）。</summary>
            internal string ContextPath;

            /// <summary>Claude Code に渡す設定（フック）のファイル。閉じるときに消す（2026-10-27）。書くまでは null。</summary>
            internal string SettingsPath;

            /// <summary>
            /// 話しかけられた頼み（保存と状態の書き出し）に応えている最中か（2026-10-27）。保存の確かめのダイアログの最中にも
            /// 次の頼み（ほかのタブから）が届くので、入れ子で保存しないようにする。画面のスレッドだけで触る。
            /// </summary>
            private bool _promptHandling;

            private Thread _listener;

            /// <summary>つながりを待っている口（閉じるときに閉じて、待つスレッドを終わらせる）。</summary>
            private volatile NamedPipeServerStream _waiting;

            /// <summary>閉じている最中か。閉じるときに claude が終わっても、開いていた会話の覚えを消さないようにする。</summary>
            internal volatile bool Stopping;

            /// <summary>この受け持ちの会話。作った順（エディタの画面なら AI の欄のタブの並び）。隠しても claude は動いたまま。</summary>
            internal readonly List<AiTab> Tabs = new List<AiTab>();

            /// <summary>知らせ（エディタの画面ならそのステータスバー、アプリの本体ならセッションの切り替えのウィンドウの下の行。無ければ前に出ているエディタの画面）。</summary>
            internal void Status(string message)
            {
                if (Editor != null) Editor.Status(message);
                else if (_sessionsWindow != null && _sessionsWindow.IsVisible) _sessionsWindow.Status(message);
                else EditorStatus(message);
            }

            /// <summary>
            /// 共通ターミナルを持つエディタの画面（共通ターミナルは、まだエディタの画面ごと。組み替えの 2 でセッションの切り替えのカードにする）。
            /// エディタの画面の会話ならその画面。アプリの本体の会話なら、その会話に利用者が最後に話しかけたときに前に出ていたエディタの画面（AiTab.ShellWindow。
            /// 今の状態の段と、そのあとの -Type などの届く先をそろえる。2026-12-08 のレビュー）。その画面を閉じていれば・会話が分からなければ、前に出ているエディタの画面。無ければ null。画面のスレッドで呼ぶ。
            /// </summary>
            internal MainWindow ShellWindow(AiTab tab)
            {
                if (Editor != null) return Editor;
                var kept = tab != null ? tab.ShellWindow : null;
                return kept != null && OpenWindows.Contains(kept) ? kept : MainWindow.Editor();
            }

            /// <summary>裏のスレッドから、会話（番号。分からなければ null）の共通ターミナルを持つエディタの画面を選ぶ（会話と画面の一覧は画面のスレッドで見る）。選べなければ null。</summary>
            private MainWindow ShellWindowFromWorker(string tabId)
            {
                if (Editor != null) return Editor;   // エディタの画面の会話は、いつもその画面（画面のスレッドを待たない）
                try
                {
                    return AppDispatcher.Invoke(new Func<MainWindow>(() => ShellWindow(FindTab(tabId, null))), TimeSpan.FromSeconds(5)) as MainWindow;
                }
                catch (Exception)
                {
                    return null;
                }
            }

            /// <summary>今の状態・図の描き直しで見る、開いているページ（エディタの画面ならその画面の、アプリの本体なら全部の画面の）。</summary>
            private List<MarkdownView> Views()
            {
                return Editor != null ? Editor._stack.ToList() : OpenWindows.SelectMany(window => window._stack).ToList();
            }

            /// <summary>外で書き換わった文書を読み直す（エディタの画面ならその画面、アプリの本体なら全部の画面）。</summary>
            private void ReloadDocuments()
            {
                if (Editor != null) Editor.ReloadChangedDocuments();
                else foreach (var window in OpenWindows.ToList()) window.ReloadChangedDocuments();
            }

            /// <summary>どれかの受け持ちが、話しかけられた頼みに応えている最中か。</summary>
            private static bool AnyPromptHandling
            {
                get { return OpenWindows.Any(window => window._ai != null && window._ai._promptHandling) || _appAi != null && _appAi._promptHandling; }
            }

            /// <summary>この受け持ちの会話を番号か会話の番号で探す（番号を先に。無ければ null）。</summary>
            internal AiTab FindTab(string tabId, string session)
            {
                if (!string.IsNullOrEmpty(tabId))
                {
                    var byId = Tabs.FirstOrDefault(tab => tab.Id == tabId);
                    if (byId != null) return byId;
                }
                if (!string.IsNullOrEmpty(session))
                    return Tabs.FirstOrDefault(tab => string.Equals(tab.SessionId, session, StringComparison.OrdinalIgnoreCase));
                return null;
            }

            /// <summary>渡した状態を出す（エディタの画面なら AI の欄の下端、アプリの本体ならセッションの切り替えのウィンドウの下の段）。</summary>
            private void ShowSummary(AiTab tab)
            {
                if (Editor != null)
                {
                    Editor.ShowAiContextSummary(tab);
                    return;
                }
                if (tab == null) return;
                tab.Summary = tab.Name + " に渡した状態  アプリの情報（" + ShownAppsLabel() + "）" + ExcelSummaryPart() + "  " + DateTime.Now.ToString("HH:mm:ss");
                RefreshSessionBar();
            }

            /// <summary>
            /// 欄の端末で起動するコマンド。中は普通の PowerShell（2026-10-24。まず端末として確実に動かし、動いてから下を付け直した）。
            /// タブを作ると、今の状態を渡すフック（AiSettings）と指示を付けた Claude Code をすぐ起動する（start）。claude が終わったあとも、
            /// その PowerShell で claude と打てば同じ設定で起動する（PowerShell の関数 claude で、本物の claude.exe を設定付きで呼び直す）。欄の外で起動した claude には付かない。
            /// 設定を書けなければ、関数は置かず、ただの PowerShell にする（claude も設定なしで動く）。
            /// </summary>
            /// <param name="start">PowerShell が起動したら続けて動かす claude の引数（AddAiTab）。null なら何も動かさない。</param>
            /// <param name="tabId">タブの番号（AiTab.Id）。環境変数 MDEDITOR_AI_TAB で claude のフックに渡す。</param>
            internal string CommandLine(string start, string tabId, string name)
            {
                // Claude Code の入る場所（%USERPROFILE%\.local\bin）を PATH の先頭に足す。中の PowerShell はこのアプリの PATH を受け継ぐが、
                // 入れる前から動いていたアプリ（や、それを起動した Visual Studio）の PATH には入っていず、claude が見つからなかった（2026-10-24）。
                // exe の隣に置いた git（MinGit）も足す。Claude が変更の履歴を読むときは、自分で git を動かすため（2026-10-25）。
                var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
                foreach (var folder in new[] { DocumentHistory.BundledGitFolder, local })
                {
                    var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                    if (Directory.Exists(folder) && path.IndexOf(folder, StringComparison.OrdinalIgnoreCase) < 0)
                        Environment.SetEnvironmentVariable("PATH", folder + ";" + path);
                }

                var powershell = "\"" + Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") + "\" -NoLogo";

                var claude = FindClaude();
                if (claude == null)
                {
                    if (start == null) return powershell;

                    // claude を起動するはずが見つからなければ、黙って PowerShell だけにせず知らせる（2026-10-27）。
                    Status("claude（Claude Code）が見つかりませんでした。PowerShell だけを起動します。");
                    var missing = "Write-Host " + Quote("claude（Claude Code）が見つかりませんでした（" + local + " にも PATH にもありません）。"
                                                       + "入れてから、＋ で会話を開き直してください。") + " -ForegroundColor Yellow";
                    return powershell + " -NoExit -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(missing));
                }

                string settings, instructions;
                try
                {
                    Directory.CreateDirectory(AiFolder);

                    MaybeDeleteStaleAiFiles();

                    var id = Key;   // 受け持ちごとに分ける（プロセスの番号-画面の番号か、プロセスの番号-app）
                    ContextPath = Path.Combine(AiFolder, "context-" + id + ".md");
                    settings = Path.Combine(AiFolder, "settings-" + id + ".json");
                    instructions = Path.Combine(AiFolder, "instructions.md");
                    SettingsPath = settings;

                    var askpass = Path.Combine(AiFolder, "ssh-askpass.cmd");
                    WriteIfChanged(askpass, AiSshAskpass);
                    foreach (var script in AiScripts)
                    {
                        var source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ai", script);
                        if (File.Exists(source)) WriteIfChanged(Path.Combine(AiFolder, script), File.ReadAllText(source, Encoding.UTF8));
                    }
                    CopySshFolder(Status);
                    // 決まりのファイル（要るときだけ読ませる。2026-12-07）。利用者が書いた「Excel で AI にいつも伝えること」「Outlook で AI にいつも伝えること」（Office/OfficeNotes.cs）は、
                    // それぞれの決まりのファイルの終わりに付ける（メモの中の「上の「下書き」の決まり」などがそのファイルの中を指すように。メモは埋めた後に足す）
                    foreach (var rule in AiRules)
                    {
                        var notes = rule.Key == "rules-excel.md" ? ExcelNotes.Section(true) : rule.Key == "rules-outlook.md" ? OutlookNotes.Section(true) : string.Empty;
                        WriteIfChanged(Path.Combine(AiFolder, rule.Key), FillAiInstructions(rule.Value, askpass) + notes);
                    }
                    WriteIfChanged(instructions, FillAiInstructions(AiInstructions, askpass));
                    File.WriteAllText(settings, AiSettings(ContextPath, PipeName, StartHttp()), new UTF8Encoding(false));
                    WriteContext(null);
                    AppDispatcher.BeginInvoke(new Action(() => { if (Editor != null) Editor.RefreshAiFileLinks(); else RefreshSessionBar(); }));   // 今の状態・フックの設定を書いたので、下端のボタンに出す（2026-11-08）
                }
                catch (Exception ex)
                {
                    Status("AI に渡す設定を書けませんでした: " + ex.Message);
                    return powershell;
                }

                StartListener();

                // 引数は -EncodedCommand にまとめる（引用符や $ を気にしなくて済む）。
                // 起動したときに出していた claude の使い方の1行は外した（2026-10-30。タブが戻るので「続き」の案内は要らず、履歴は claude --resume）。
                // TSUZURI_AI_PIPE は、Claude が共通ターミナルに文字を置く・画面を読む台本（terminal.ps1）が使う（2026-11-08）。
                // TSUZURI_AI_NAME（tab1 など）: excel.ps1 が、この会話の作業ファイル（excel-write-tab1.tsv など）を選ぶのに使う（2026-11-25。MainWindow.Excel.cs の AiExcelFileSuffix）
                // AiLink の環境変数は消す（AiLink のタブから Tsuzuri を起動すると受け継ぎ、同じ excel.ps1 が AiLink のほうへ頼んでしまう。excel.ps1 は AILINK_PIPE を先に見る。2026-11-26）
                var command = "Remove-Item Env:AILINK_PIPE,Env:AILINK_NAME,Env:AILINK_WORK,Env:AILINK_TAB -ErrorAction SilentlyContinue;$env:MDEDITOR_AI_TAB=" + Quote(tabId) + ";$env:TSUZURI_AI_PIPE=" + Quote(PipeName) + ";"
                             + (string.IsNullOrEmpty(name) ? string.Empty : "$env:TSUZURI_AI_NAME=" + Quote(AiExcelFileSuffix(name)) + ";")
                             + "function claude { & " + Quote(claude) + " --settings " + Quote(settings)
                             + " --append-system-prompt-file " + Quote(instructions)
                             + (string.IsNullOrEmpty(name) ? string.Empty : " --name " + Quote(name)) + " @args }";
                if (start != null) command += ";claude " + start;
                return powershell + " -NoExit -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
            }

            /// <summary>
            /// 受け持ちを閉じるとき（エディタの画面を閉じる・アプリを終える）。claude も終わらせる（残すと窓の無いまま動き続ける）。
            /// WebView2 も片付け、この受け持ちの設定・状態のファイル（settings-番号.json・context-番号.md）も消す（2026-10-27。前は溜まっていった）。
            /// </summary>
            internal void Stop()
            {
                Stopping = true;
                StopHttp();

                // つながりを待っている口を閉じて、待つスレッドを終わらせる。
                var waiting = _waiting;
                if (waiting != null)
                {
                    try
                    {
                        waiting.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                }

                foreach (var tab in Tabs)
                {
                    if (tab.InSwitcher && _sessions != null) _sessions.Remove(tab.View);   // セッションの切り替えのウィンドウから外す
                    tab.View.Dispose();
                }

                var tabContexts = Tabs.Select(TabContextPath).Where(path => path != null).ToList();
                foreach (var path in new[] { SettingsPath, ContextPath }.Concat(tabContexts))
                {
                    if (path == null) continue;

                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception)
                    {
                        // 消せなくても閉じるのは止めない。次に起動したとき DeleteStaleAiFiles が片付ける。
                    }
                }

                DeleteExcelSheets(Key);
                Tabs.Clear();
                ContextPath = null;
                SettingsPath = null;
            }
            /// <summary>
            /// フックからの頼みを受ける。待つのは別のスレッドで、頼まれたことは画面のスレッドでやる。
            /// 「prompt」は、保存と状態の書き出しが済むまで待ってから「ok」を返す（フックはそのあとで状態を読む）。
            /// つながったら、そのつながりは別のスレッドに任せて、すぐ次の口を開く（2026-10-27）。前は口が1つだけで、
            /// あるタブの「prompt」に応えている間（保存の確かめのダイアログを出している間など）、ほかのタブの知らせがつながらずに落ちた。
            /// </summary>
            internal void StartListener()
            {
                if (_listener != null) return;

                // 画面を閉じたら（StopAi）、待っている口を閉じてループを抜ける（2026-11-02）。前は止めず、閉じた画面ごとスレッドが残っていた。
                _listener = new Thread(delegate ()
                {
                    while (!Stopping)
                    {
                        NamedPipeServerStream server = null;
                        try
                        {
                            server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                                PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, AiPipeSecurity());
                            _waiting = server;
                            if (Stopping) throw new ObjectDisposedException(PipeName);
                            server.WaitForConnection();
                            _waiting = null;
                        }
                        catch (Exception)
                        {
                            // つないですぐ切られた等。少し置いて待ち直す。閉じたのなら終わる。
                            _waiting = null;
                            if (server != null) server.Dispose();
                            if (Stopping) break;
                            Thread.Sleep(100);
                            continue;
                        }

                        var connection = server;
                        try
                        {
                            var worker = new Thread(delegate () { Serve(connection); });
                            worker.IsBackground = true;   // 終了を止めない
                            worker.Start();
                        }
                        catch (Exception)
                        {
                            connection.Dispose();   // スレッドを作れなかった。落ちずに待ち受けを続ける（2026-11-26 のレビュー）
                        }
                    }
                });
                _listener.IsBackground = true;   // 終了を止めない
                _listener.Start();
            }

            /// <summary>
            /// PreToolUse のフックの「guard→ツール→フォルダ→項目の名前→値…」（どれも Base64）を読んで、AiGuard で確かめる。断るなら理由、よければ null。
            /// 断ったら、下端の状態の行でも知らせる。読めない頼みは止めない。
            /// </summary>
            internal string CheckGuard(string request)
            {
                var parts = request.Split('\t').Skip(1).Select(part =>
                {
                    try
                    {
                        return Encoding.UTF8.GetString(Convert.FromBase64String(part));
                    }
                    catch (FormatException)
                    {
                        return string.Empty;
                    }
                }).ToList();
                if (parts.Count < 2) return null;

                var input = new List<KeyValuePair<string, string>>();
                for (var i = 2; i + 1 < parts.Count; i += 2) input.Add(new KeyValuePair<string, string>(parts[i], parts[i + 1]));

                return CheckGuard(parts[0], parts[1], input);
            }

            /// <summary>AiGuard で確かめる。断ったら、下端の状態の行でも知らせる。断るなら理由、よければ null。HTTP のフックとパイプのフックの両方がここを通る。</summary>
            internal string CheckGuard(string tool, string cwd, IList<KeyValuePair<string, string>> input)
            {
                string answer;
                try
                {
                    answer = AiGuard.Check(tool, cwd, input);
                }
                catch (Exception)
                {
                    // 確かめられなければ断る（通さない。AiLink と同じ。2026-11-26。前は何も返さず、Claude Code が通していた）
                    AppDispatcher.BeginInvoke(new Action(() => Status("AI に渡さない場所かを確かめられなかったので、断りました（" + tool + "）。")));
                    return "Tsuzuri が AI に渡さない場所かを確かめられなかったので、この操作は断った。少し待ってからやり直す。続くなら利用者に伝える。";
                }
                if (answer != null)
                    AppDispatcher.BeginInvoke(new Action(() => Status("Claude が AI に渡さない場所（" + AiGuard.MarkerName + "）を開こうとしたので、断りました（" + tool + "）。")));
                return answer;
            }

            /// <summary>
            /// 話しかけられたとき（UserPromptSubmit）。共通ターミナルの画面を読み、保存して今の状態を書き出す。済むまで待つ（パイプのスレッド・HTTP のスレッドから）。
            /// </summary>
            /// <param name="tabId">頼んできたタブの番号（パイプのフック）。分からなければ null。</param>
            /// <param name="session">頼んできた会話の番号（HTTP のフックの session_id）。分からなければ null。</param>
            /// <returns>書き出した今の状態。書けなければ・間に合わなければ null。</returns>
            /// <param name="prompt">話しかけた文（HTTP のフックの prompt。会話の題を作るのに使う）。分からなければ null。</param>
            internal string PreparePrompt(string tabId, string session, string prompt = null)
            {
                // 共通ターミナルの画面を先に読む（2026-11-08）。読むのはページの中の式で、画面のスレッドが空いていないと返らないので、ここで待つ。
                // アプリの本体の会話は、話しかけたときに前に出ていたエディタの画面の共通ターミナルを、その会話に覚えて使う（今の状態の段と、そのあとの -Type などの届く先をそろえる）
                MainWindow shell = Editor;
                if (Editor == null)
                {
                    try
                    {
                        shell = AppDispatcher.Invoke(new Func<MainWindow>(() =>
                        {
                            var asked = FindTab(tabId, session);
                            if (asked != null) asked.ShellWindow = MainWindow.Editor();
                            return ShellWindow(asked);
                        }), TimeSpan.FromSeconds(5)) as MainWindow;
                    }
                    catch (Exception)
                    {
                        shell = null;
                    }
                }
                if (shell != null) shell._aiShellScreen = shell.ReadAiShellScreen(AiShellTailLines, 2000);

                // 未保存の編集があれば、保存してから渡す（2026-10-25。話しかけたら保存してよいと決めた）。
                // 外で書き換わっていて上書きするか尋ねている間はフックが待つ。止まったままにはしないよう、
                // 4分半で諦めて前の状態を渡させる（フックの持ち時間は5分）。
                return AppDispatcher.Invoke(new Func<string>(() => HandlePrompt(FindTab(tabId, session), prompt)), TimeSpan.FromSeconds(270)) as string;
            }

            /// <summary>
            /// Claude が書き換えたあと（PostToolUse）。図の画像を先に作り（読み直した本文に新しい図が出るように。待つのは 20 秒まで）、外で変わった文書を読み直す。
            /// 作れなかった図があればその知らせ、無ければ null。
            /// </summary>
            /// <param name="file">書いたファイル（tool_input.file_path）。無ければ null。</param>
            /// <param name="folder">作業のフォルダ（cwd）。</param>
            internal string HandleChanged(string file, string folder)
            {
                var written = WrittenPath(file, folder);
                string problem = null;
                try
                {
                    problem = AppDispatcher.Invoke(new Func<string>(() => RenderDrawings(written)), TimeSpan.FromSeconds(20)) as string;
                }
                catch (Exception)
                {
                    // 作れなくても、読み直しは続ける
                }

                AppDispatcher.BeginInvoke(new Action(ReloadDocuments), DispatcherPriority.Background);
                return problem;
            }

            /// <summary>つながった1つの頼みに応える（そのつながり用のスレッドで）。</summary>
            internal void Serve(NamedPipeServerStream server)
            {
                try
                {
                    using (server)
                    {
                        var reader = new StreamReader(server, new UTF8Encoding(false), false, 256, true);
                        var request = reader.ReadLine();
                        // つないですぐ切れた相手（何も送らなかった）には答えない（下の「書き換えたあと」の扱いに落として、図の描き直しや一覧の読み直しを走らせないように。2026-11-26 のレビュー）
                        if (request == null) return;

                        if (request == "prompt" || (request != null && request.StartsWith("prompt\t", StringComparison.Ordinal)))
                        {
                            // 「prompt→タブの番号」（2026-11-22。タブごとのフォルダ・固定したカーソルを渡すため）。前の形（番号なし）も受ける
                            // 書けたときだけ「ok」。書けなければ「stale」で、フックは前の状態に断りを付けて出す（2026-11-22）
                            string written = null;
                            try
                            {
                                written = PreparePrompt(request.Length > 7 ? request.Substring(7) : null, null);
                            }
                            catch (Exception)
                            {
                            }

                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(written != null ? "ok" : "stale");
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && (request == "shell-dump" || request == "shell-open" || request.StartsWith("shell-dump\t", StringComparison.Ordinal)
                                                     || request.StartsWith("shell-open\t", StringComparison.Ordinal) || request.StartsWith("shell-type\t", StringComparison.Ordinal)))
                        {
                            // 共通ターミナル（2026-11-08。terminal.ps1）。全部を書き出す・文字を置く・出す（2026-11-21）。
                            // 終わりに会話の番号が付いていれば（2026-12-08）、その会話の共通ターミナル（アプリの本体の会話は、話しかけたときに前に出ていた画面のもの）へ
                            var fields = request.Split('\t');
                            var kind = fields[0];
                            var tabId = kind == "shell-type" ? (fields.Length > 2 ? fields[2] : null) : (fields.Length > 1 ? fields[1] : null);
                            string answer;
                            var shell = ShellWindowFromWorker(tabId);   // 共通ターミナルは、まだエディタの画面ごと（組み替えの 2 で、セッションの切り替えのカードにする）
                            if (shell == null)
                            {
                                answer = "error\t共通ターミナルを出すエディタの画面が無い。";
                            }
                            else if (kind == "shell-open")
                            {
                                answer = shell.OpenAiShellForClaude();
                            }
                            else if (kind == "shell-dump")
                            {
                                answer = shell.DumpAiShell();
                            }
                            else
                            {
                                string text = null;
                                try
                                {
                                    text = Encoding.UTF8.GetString(Convert.FromBase64String(fields.Length > 1 ? fields[1] : string.Empty));
                                }
                                catch (FormatException)
                                {
                                }

                                var screen = shell.ReadAiShellScreen(1, 2000);
                                answer = text == null
                                    ? "error\t置く文字を読めなかった。"
                                    : AppDispatcher.Invoke(new Func<string>(() => shell.TypeIntoAiShell(text, screen != null && screen.Bracketed)));
                            }

                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer.Replace("\r", " ").Replace("\n", " "));
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && (request.StartsWith("excel-read\t", StringComparison.Ordinal) || request.StartsWith("excel-write\t", StringComparison.Ordinal)
                                                     || request.StartsWith("excel-script\t", StringComparison.Ordinal) || request.StartsWith("excel-overview\t", StringComparison.Ordinal)))
                        {
                            // Excel を範囲を指定して読む・書く・COM の台本を動かす（2026-11-24・25。excel.ps1。MainWindow.Excel.cs）。画面のスレッドは使わない
                            MaybeDeleteStaleAiFiles();
                            var answer = request.StartsWith("excel-read\t", StringComparison.Ordinal) ? ServeExcelRead(request)
                                         : request.StartsWith("excel-write\t", StringComparison.Ordinal) ? ServeExcelWrite(request, Status)
                                         : request.StartsWith("excel-overview\t", StringComparison.Ordinal) ? ServeExcelOverview(request) : ServeExcelScript(request, Status);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer.Replace("\r", " ").Replace("\n", " "));
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (Tsuzuri.Mail.MailAi.Handles(request))
                        {
                            // 自前のメーラーを探す・読む・下書きに保存する（2026-11-29。mail.ps1。MainWindow.Mail.cs・Mail/MailAi.cs）。画面のスレッドは、書いているメールを読む・直すとき（-Compose・-ComposeSet）だけ使う（20 秒まで待つ）
                            var answer = ServeMail(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer.Replace("\r", " ").Replace("\n", " "));
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (Tsuzuri.Office.OutlookLink.Handles(request))
                        {
                            // Outlook を探す・読む・下書きに保存する（2026-11-26。outlook.ps1。MainWindow.Outlook.cs・Office/OutlookLink.cs）。画面のスレッドは使わない
                            var answer = ServeOutlook(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer.Replace("\r", " ").Replace("\n", " "));
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && request.StartsWith("guard\t", StringComparison.Ordinal))
                        {
                            // 読み書きの前（2026-11-09。AiGuard）。画面のスレッドは使わない
                            var answer = CheckGuard(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer ?? "ok");
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && (request.StartsWith("session\t", StringComparison.Ordinal)
                                                     || request.StartsWith("ended\t", StringComparison.Ordinal)))
                        {
                            var parts = request.Split('\t');
                            if (parts.Length >= 3)
                                AppDispatcher.BeginInvoke(new Action(delegate
                                {
                                    OnSession(parts[0] == "session", parts[1], parts[2], parts.Length > 3 ? parts[3] : null);
                                }));
                        }
                        else
                        {
                            // 図の画像を先に作る（読み直した本文に、新しい図が出るように）。待つのは 20 秒まで。
                            // 「changed→書いたファイル→フォルダ」。
                            var parts = (request ?? string.Empty).Split('\t');
                            var problem = HandleChanged(parts.Length > 1 ? parts[1] : null, parts.Length > 2 ? parts[2] : null);

                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(problem == null ? "ok" : problem.Replace("\r", " ").Replace("\n", " "));
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                    }
                }
                catch (Exception)
                {
                    // つないですぐ切られた・エディタを閉じている途中等。フックは前の状態を出す。
                }
            }

            /// <summary>見て回って作れなかった図の .json と、そのときの更新時刻。同じ中身のままなら、2度は試さない。</summary>
            private readonly Dictionary<string, DateTime> _drawingFailures = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

            /// <summary>
            /// Claude が書いた図の画像を作る（2026-11-01。SPEC 19章）。図（.json）を、図エディタを開かずに描いて .png を書く（DrawingEditorHost.RenderPng）。
            /// ・その呼び出しで書いたファイル（written）が .json なら、それを必ず描く。作れなければ、何がいけないかを返す（書いた会話の Claude に知らせる）。
            ///   名前が「図 」で始まるか "shapes" があれば、"kind" の無い JSON も図として扱い、そのわけを返す（前は黙って飛ばし、Claude は描けたと思っていた）
            /// ・そのほか（Bash で書いた）は、この画面で開いている文書の添付フォルダを見て回り、.png が無いか古い図を描く。
            ///   作れなかった図は知らせない（2026-11-02）。誰が書いたか分からず、ほかの会話の Claude や、同期で来たほかの版の図を「直して」と頼んでしまうため
            /// 作れなかった図の知らせ（返す相手がいるとき）。無ければ null。
            /// </summary>
            internal string RenderDrawings(string written)
            {
                var problems = new List<string>();
                var rendered = new List<string>();
                var dpiScale = Editor != null ? VisualTreeHelper.GetDpi(Editor).DpiScaleX : AppDpiScale();

                if (written != null && string.Equals(Path.GetExtension(written), ".json", StringComparison.OrdinalIgnoreCase) && File.Exists(written))
                {
                    string json = null;
                    try
                    {
                        json = File.ReadAllText(written, Encoding.UTF8);
                    }
                    catch (Exception ex)
                    {
                        problems.Add(Path.GetFileName(written) + ": 読めませんでした: " + ex.Message);
                    }

                    if (json != null && LooksLikeDrawing(written, json))
                    {
                        _drawingFailures.Remove(written);
                        bool broken;
                        var problem = RenderAiDrawing(written, json, dpiScale, out broken);
                        if (problem == null) rendered.Add(Path.GetFileName(Path.ChangeExtension(written, ".png")));
                        else problems.Add(problem);
                    }
                }

                foreach (var jsonPath in DrawingsToRender(Views()))
                {
                    if (written != null && string.Equals(jsonPath, written, StringComparison.OrdinalIgnoreCase)) continue;

                    DateTime at;
                    string json;
                    try
                    {
                        at = File.GetLastWriteTimeUtc(jsonPath);
                        json = File.ReadAllText(jsonPath, Encoding.UTF8);
                    }
                    catch (Exception)
                    {
                        continue;   // 書いている最中など。次の知らせで見る
                    }

                    if (json.IndexOf(DrawingMarker, StringComparison.Ordinal) < 0) continue;   // 図ではない JSON

                    DateTime failedAt;
                    if (_drawingFailures.TryGetValue(jsonPath, out failedAt) && failedAt == at) continue;

                    bool broken;
                    if (RenderAiDrawing(jsonPath, json, dpiScale, out broken) == null)
                    {
                        _drawingFailures.Remove(jsonPath);
                        rendered.Add(Path.GetFileName(Path.ChangeExtension(jsonPath, ".png")));
                    }
                    else if (broken)
                    {
                        _drawingFailures[jsonPath] = at;   // 図の誤りは、直るまで試さない。書けなかっただけなら、次の知らせでまた試す
                    }
                }

                if (rendered.Count > 0)
                {
                    foreach (var view in Views()) view.RefreshImages();
                    Status("AI が書いた図を描きました: " + string.Join("、", rendered));
                }

                if (problems.Count == 0) return null;

                Status("AI が書いた図を描けませんでした: " + string.Join(" / ", problems));
                return "Tsuzuri: 図の .png を作れませんでした。 " + string.Join(" / ", problems);
            }

            /// <summary>
            /// 話しかけられた頼み（フックの「prompt」）に応える。保存して、今の状態を書き出す。
            /// ダイアログを出している間（保存するか尋ねている・上書きするか尋ねている等）は保存しない（2026-10-27）。
            /// その最中にも頼みは届き、ここで保存すると、利用者が「保存しない」「キャンセル」を選ぼうとしている文書まで保存してしまった。
            /// そのときは状態だけ書き出し、保存しなかったことを状態に書き添える。
            /// </summary>
            private string HandlePrompt(AiTab tab, string prompt = null)
            {
                RequestAiTopic(this, tab, prompt);   // 題がまだ無ければ、話しかけた文から作る（2026-11-22。MainWindow.AiTopic.cs）

                string skipped = null;
                if (_promptHandling || Editor == null && AnyPromptHandling) skipped = "前の頼みに応えている最中だった";   // アプリの本体の会話は、どこかの画面が保存している最中なら（全部の画面の文書を読み直すため。2026-12-08 のレビュー）
                else if (Editor != null ? Editor.IsShowingDialog() : OpenWindows.Any(window => window.IsShowingDialog())) skipped = "ダイアログを出していた";

                if (Editor == null) { }   // セッションの切り替えの会話は文書を渡さないので、話しかけても保存しない（2026-12-07 のレビュー）
                else if (skipped == null)
                {
                    _promptHandling = true;
                    try
                    {
                        Editor.SaveForAi();
                    }
                    finally
                    {
                        _promptHandling = false;
                    }
                }
                else if (Editor._stack.Any(view => view.IsDirty) && skipped != null)
                {
                    Status("AI に渡す前の保存をしませんでした（" + skipped + "ため）。");
                }

                // 外で書き換わった文書を、渡す前に読み直す（2026-11-22。Claude が書いた直後は、書き換えの知らせの読み直しより先にここへ来ることがあり、古い行番号を渡していた）
                if (skipped == null) ReloadDocuments();

                // 図エディタを出していれば、今の図をファイルに書いてから渡す（2026-11-23。Claude はファイルを読むので。MainWindow.Drawing.cs）
                string drawingNote = null;
                if (skipped == null) drawingNote = FlushDrawingForAi();
                else foreach (var drawing in _drawings) drawing.FileIsCurrent = false;

                var note = skipped == null ? null
                    : tab != null && tab.InSwitcher ? "エディタは" + skipped + "ため、今回は図エディタの図と、外で書き換わった文書を読み直していない。"
                    : "エディタは" + skipped + "ため、今回は保存していない。";
                if (drawingNote != null) note = note == null ? drawingNote : note + "\n" + drawingNote;
                var context = WriteContext(note, tab);
                ShowSummary(tab);
                return context;
            }

            /// <summary>
            /// エディタの今の状態を書き出す。話しかけられたときと、claude を起動するとき。
            /// claude をまだ起動していなければ何もしない。書けなくても編集の邪魔はしない。
            /// </summary>
            /// <param name="note">状態に書き添えること（保存しなかった理由など）。無ければ null。</param>
            /// <param name="tab">話しかけてきた会話のタブ（そのタブのフォルダ・固定したカーソルを足す）。分からなければ null。</param>
            /// <returns>書いた今の状態。書けなければ null。</returns>
            internal string WriteContext(string note, AiTab tab = null)
            {
                if (ContextPath == null) return null;

                try
                {
                    var context = Editor != null ? Editor.AiContext(note, tab) : AppSessionContext(note, tab);
                    File.WriteAllText(ContextPath, context, new UTF8Encoding(false));
                    if (tab != null) File.WriteAllText(TabContextPath(tab), context, new UTF8Encoding(false));   // パイプのフックはタブの分を読む
                    return context;
                }
                catch (Exception ex)
                {
                    Status("AI に今の状態を渡せませんでした: " + ex.Message);
                    return null;
                }
            }

            /// <summary>タブごとの今の状態のファイル（パイプのフックが読む。2026-11-22）。claude を起動する前は null。</summary>
            internal string TabContextPath(AiTab tab)
            {
                if (ContextPath == null || tab == null) return null;
                return ContextPath.Substring(0, ContextPath.Length - 3) + "-" + tab.Id + ".md";
            }

            /// <summary>
            /// claude のフックの知らせ（2026-10-27）。会話が始まった（新しく・続きから・/clear で作り直した）ら、その番号をタブに覚える。
            /// 終わった（/exit など）なら、その会話はもう戻さない。始まりと終わりの知らせは前後しうるので、終わりは同じ番号のときだけ消す。
            /// </summary>
            internal void OnSession(bool started, string tabId, string session, string folder)
            {
                if (Stopping) return;

                var tab = Tabs.FirstOrDefault(other => other.Id == tabId);
                if (tab == null || !Guid.TryParse(session, out _)) return;

                if (started)
                {
                    tab.SessionId = session;
                    if (!string.IsNullOrEmpty(folder)) tab.Folder = folder;
                }
                else if (tab.SessionId == session)
                {
                    tab.SessionId = null;
                }
                else
                {
                    return;
                }

                Store();
            }

            /// <summary>
            /// claude の会話のある会話を、並びのまま app.json に書く（次の起動で戻す）。PowerShell だけのタブは書かない。
            /// 落ちても残るように、変わるたびに書く。閉じている最中（claude を終わらせている）は書かない。
            /// エディタの画面の会話はその画面の覚え（画面ごと。2026-10-31）、アプリの本体の会話（セッションの切り替え）は app.json の sessionTabs（2026-12-08）。
            /// </summary>
            internal void Store()
            {
                if (Stopping) return;

                var tabs = Tabs.Where(tab => tab.SessionId != null)
                               .Select(tab => new AiTabState { Session = tab.SessionId, Folder = tab.Folder, Name = tab.Name, Project = tab.Project, Pin = tab.Pin, Topic = tab.Topic, Switcher = tab.InSwitcher })
                               .ToList();
                if (Editor != null)
                {
                    Editor.StorePaneTabs(tabs);
                    return;
                }
                AppCore.Settings.SessionTabs = tabs.Count > 0 ? tabs : null;
                AppCore.Settings.Save();
            }
        }
    }
}
