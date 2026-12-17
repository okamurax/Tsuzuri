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
        /// アプリに1つ（AppAi。2026-12-08 の組み替えの 3 で、エディタの画面ごとの受け持ち（AI の欄の会話）はやめた。会話はセッションの切り替えのウィンドウに一本化）。
        /// どのエディタの画面にも属さないので、エディタの画面を閉じても止まらない。
        /// 中の会話から MainWindow の部品（文書・図エディタ・メーラーなど）を使うので、MainWindow の中の型にしている。
        /// </summary>
        private sealed partial class AiHost
        {
            /// <summary>受け持ちを見分ける名前（パイプ・設定・今の状態のファイルの名前に使う。「プロセスの番号-app」）。</summary>
            internal readonly string Key;

            internal AiHost(string key)
            {
                Key = key;
            }

            /// <summary>
            /// この受け持ちのパイプの名前。終わりに、起動ごとの当てられない字を付ける（2026-12-08 のレビュー。前はプロセスの番号だけで決まり、
            /// 同じ PC のほかの利用者が先に同じ名前の口を作っておけた）。名前は環境変数（TSUZURI_AI_PIPE）とフックの設定で会話に渡す。
            /// </summary>
            internal string PipeName
            {
                get { return "Tsuzuri-" + Key + "-" + _pipeToken; }
            }

            private readonly string _pipeToken = Guid.NewGuid().ToString("N");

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

            /// <summary>この受け持ちの会話。作った順。隠しても claude は動いたまま。</summary>
            internal readonly List<AiTab> Tabs = new List<AiTab>();

            /// <summary>知らせ（セッションの切り替えのウィンドウの下の行。出していなければ前に出ているエディタの画面）。</summary>
            internal void Status(string message)
            {
                if (_sessionsWindow != null && _sessionsWindow.IsShown) _sessionsWindow.Status(message);
                else EditorStatus(message);
            }

            /// <summary>図の描き直しで見る、開いているページ（全部のエディタの画面の）。</summary>
            private List<MarkdownView> Views()
            {
                return OpenWindows.SelectMany(window => window._stack).ToList();
            }

            /// <summary>外で書き換わった文書を読み直す（全部のエディタの画面）。</summary>
            /// <param name="wait">書かれたばかりの文書も、待って読み直す（AI に渡す直前）。</param>
            private void ReloadDocuments(bool wait = false)
            {
                foreach (var window in OpenWindows.ToList()) window.ReloadChangedDocuments(wait);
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

            /// <summary>渡した状態を出す（セッションの切り替えのウィンドウの、その会話の端末の下の段）。</summary>
            private void ShowSummary(AiTab tab)
            {
                if (tab == null) return;
                tab.Summary = tab.Name + " に渡した状態  " + ContextSummaryPart() + ComAccess.ExcelSummaryPart(TalkOf(tab)) + "  " + DateTime.Now.ToString("HH:mm:ss");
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

                string settings, instructions, mcp = null;
                try
                {
                    Directory.CreateDirectory(AiFiles.Folder);

                    MaybeDeleteStaleAiFiles();

                    var id = Key;   // 受け持ちごとに分ける（プロセスの番号-画面の番号か、プロセスの番号-app）
                    ContextPath = Path.Combine(AiFiles.Folder, "context-" + id + ".md");
                    settings = Path.Combine(AiFiles.Folder, "settings-" + id + ".json");
                    instructions = Path.Combine(AiFiles.Folder, "instructions.md");
                    SettingsPath = settings;

                    var askpass = Path.Combine(AiFiles.Folder, "ssh-askpass.cmd");
                    WriteIfChanged(askpass, AiSshAskpass);
                    foreach (var script in AiScripts)
                    {
                        var source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ai", script);
                        if (File.Exists(source)) WriteIfChanged(Path.Combine(AiFiles.Folder, script), File.ReadAllText(source, Encoding.UTF8));
                    }
                    CopySshFolder(Status);
                    Directory.CreateDirectory(Path.Combine(AiFiles.Folder, "mesh"));   // MeshCentral で動かすコマンドを Claude が書いておく所（rules-mesh.md の {mesh-folder}）
                    // 決まりのファイル（要るときだけ読ませる。2026-12-07）。「Excel・Outlook で AI にいつも伝えること」は 2026-12-10 にやめた（利用者の判断: 使わなかった）
                    foreach (var rule in AiRules) WriteIfChanged(Path.Combine(AiFiles.Folder, rule.Key), FillAiInstructions(rule.Value, askpass));
                    WriteIfChanged(instructions, FillAiInstructions(AiInstructions, askpass));
                    // 中身は起動の間ずっと同じなので、変わっていなければ書かない（2026-12-08 のレビュー。前は会話を起動するたびに空にしてから書き直していて、
                    // 動いているほかの会話の claude が読み直す瞬間と重なると、フック（AI に渡さない場所の確かめも）が外れるおそれがあった）
                    WriteIfChanged(settings, AiSettings(ContextPath, PipeName, StartHttp()));
                    WriteContext(null);
                    mcp = WriteMcpConfig(tabId);
                    AppDispatcher.BeginInvoke(new Action(RefreshSessionBar));   // 今の状態・フックの設定を書いたので、下端のボタンに出す（2026-11-08）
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
                // TSUZURI_AI_NAME（tab1 など）: excel.ps1 が、この会話の作業ファイル（excel-write-tab1.tsv など）を選ぶのに使う（2026-11-25。Ai/AiFiles.cs の AiFiles.TabSuffix）
                var command = "$env:MDEDITOR_AI_TAB=" + Quote(tabId) + ";$env:TSUZURI_AI_PIPE=" + Quote(PipeName) + ";"
                             + (string.IsNullOrEmpty(name) ? string.Empty : "$env:TSUZURI_AI_NAME=" + Quote(AiFiles.TabSuffix(name)) + ";")
                             + "function claude { & " + Quote(claude) + " --settings " + Quote(settings)
                             + " --append-system-prompt-file " + Quote(instructions)
                             + (mcp == null ? string.Empty : " --mcp-config " + Quote(mcp))
                             + (string.IsNullOrEmpty(name) ? string.Empty : " --name " + Quote(name)) + " @args }";
                if (start != null) command += ";claude " + start;
                return powershell + " -NoExit -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
            }

            /// <summary>
            /// 受け持ちを閉じるとき（アプリを終える）。claude も終わらせる（残すと窓の無いまま動き続ける）。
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
                    if (_sessions != null) _sessions.Remove(tab.View);   // セッションの切り替えのウィンドウから外す
                    tab.View.Dispose();
                    if (tab.SessionId == null) DeleteEmptyNotesFolder(tab.Notes);   // 覚えに書かないターミナル（会話も付箋も無い）の空のフォルダだけ片付ける。付箋があれば覚えに書いてある（Store）
                }

                var tabContexts = Tabs.Select(TabContextPath).Concat(Tabs.Select(tab => McpConfigPath(tab.Id))).Where(path => path != null).ToList();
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

                ExcelHost.DeleteExcelSheets(Key);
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
                WatchHost.StartCaptureSweep();   // 撮った絵の掃除（起動のときと 1 時間ごと）

                // 受け持ちを閉じたら（Stop）、待っている口を閉じてループを抜ける（2026-11-02）。前は止めず、スレッドが残っていた。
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
                    // 割り当てたドライブの呼び名（X:\…）でも、AI に渡さない場所を見つける（2026-12-15）。印のあるフォルダはドライブ越しでも見つかるが、
                    // 前に見つけた場所との照らし合わせは文字で見る（ネットワークのパスで覚えている）ので、今のフォルダも値もネットワークのパスに戻した形で、もう一度確かめる。
                    // 今のフォルダがドライブの上なら、値にパスが無くても（Grep・Glob の場所なし・相対のパス・名前だけ）確かめ直す（2026-12-15 のレビュー: 今のフォルダを戻さず、すり抜けた）
                    if (answer == null)
                    {
                        var plainCwd = NetDrive.ToUnc(cwd);
                        var plain = input.Select(item => new KeyValuePair<string, string>(item.Key, NetDrive.ToUncText(item.Value, cwd))).ToList();
                        if (!ReferenceEquals(plainCwd, cwd) || plain.Where((item, index) => !ReferenceEquals(item.Value, input[index].Value)).Any())
                            answer = AiGuard.Check(tool, plainCwd, plain);
                    }
                }
                catch (Exception)
                {
                    // 確かめられなければ断る（通さない。2026-11-26。前は何も返さず、Claude Code が通していた）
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
                // 読むのはセッションの切り替えのウィンドウの右に並ぶもの全部（2026-12-08。組み替えの 2）
                CaptureSessionShellScreens();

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
                // 割り当てたドライブのパスは、ネットワークのパスに戻す（2026-12-15。開いている文書はネットワークのパスで覚えているので、戻さないと読み直しが当たらない）
                var written = WrittenPath(NetDrive.ToUncMade(file), NetDrive.ToUncMade(folder));
                NoteWritten(written);   // 付箋なら右の列をすぐ並べ直す（2026-12-12）
                string problem = null;
                try
                {
                    problem = AppDispatcher.Invoke(new Func<string>(() => RenderDrawings(written)), TimeSpan.FromSeconds(20)) as string;
                }
                catch (Exception)
                {
                    // 作れなくても、読み直しは続ける
                }

                // 読み直しは、頼みが待っている間は重ねない（2026-12-08 のレビュー。いくつかの会話がツールを続けて使うと、その数だけ全部の画面の文書・カレンダー・
                // ファイラーなどを確かめ直していた。まだ走っていない頼みが1つあれば、それが新しい分もまとめて見る）
                if (System.Threading.Interlocked.Exchange(ref _reloadQueued, 1) == 0)
                    AppDispatcher.BeginInvoke(new Action(delegate
                    {
                        System.Threading.Interlocked.Exchange(ref _reloadQueued, 0);
                        ReloadDocuments();
                    }), DispatcherPriority.Background);
                return problem;
            }

            private static int _reloadQueued;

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
                            // 「prompt→タブの番号」（2026-11-22。会話ごとのプロジェクトフォルダを渡すため）。前の形（番号なし）も受ける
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
                            // 頼みの形（2026-12-08）: shell-open→会話の番号→名前→new、shell-dump→会話の番号→名前、shell-type→Base64→会話の番号→名前→enter→lines（後ろは無くてもよい）。
                            // どれかはセッションの切り替えのウィンドウの右に並ぶものから名前で選ぶ（MainWindow.SessionShells.cs）
                            var fields = request.Split('\t');
                            var kind = fields[0];
                            var typed = kind == "shell-type";
                            Func<int, string> field = index => fields.Length > index ? fields[index] : string.Empty;
                            string text = null;
                            if (typed)
                            {
                                try
                                {
                                    text = Encoding.UTF8.GetString(Convert.FromBase64String(field(1)));
                                }
                                catch (FormatException)
                                {
                                }
                            }
                            var answer = ServeSessionShell(kind, field(typed ? 3 : 2), text, kind == "shell-open" && field(3) == "new", typed && field(4) == "enter", typed && field(5) == "lines", field(typed ? 2 : 1));

                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer.Replace("\r", " ").Replace("\n", " "));
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && request.StartsWith("browser\t", StringComparison.Ordinal))
                        {
                            // つまみのブラウザ（2026-12-09。browser.ps1。Web/BrowserHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行
                            var answer = BrowserHost.ServeBrowser(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer);
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && request.StartsWith("pdf\t", StringComparison.Ordinal))
                        {
                            // PDF ビューワーで開いている PDF のページの文字・画像（2026-12-16。pdf.ps1。PdfHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行
                            var answer = PdfHost.ServePdf(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer);
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && request.StartsWith("mattermost\t", StringComparison.Ordinal))
                        {
                            // Mattermost を読む・下書きを置く（2026-12-14。mattermost.ps1。Chat/MattermostHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行。API を呼ぶ間、パイプのスレッドで待つ
                            var answer = MattermostHost.ServeMattermost(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer);
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && request.StartsWith("net\t", StringComparison.Ordinal))
                        {
                            // 通信の解析（2026-12-12。net.ps1・MCP の net_*。TrafficHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行。-Lan は 50 秒まで待つ
                            var answer = TrafficHost.ServeTraffic(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer);
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && request.StartsWith("mesh-", StringComparison.Ordinal))
                        {
                            // MeshCentral の端末でコマンドを動かす（2026-12-10。mesh.ps1。Remote/MeshHost.cs）。答えは「ok・run・error」と Base64 で包んだ文の1行。済むまで待つ（540 秒まで）
                            Action delivered;
                            var answer = MeshHost.ServeMesh(request, out delivered);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer);
                            writer.Flush();
                            server.WaitForPipeDrain();
                            if (delivered != null) delivered();   // 相手が読んでから「渡した」にする（台本が先に切れていれば、次の -Status で渡す）
                        }
                        else if (request != null && request.StartsWith("watch-", StringComparison.Ordinal))
                        {
                            // 画面の見張り（2026-12-09。watch.ps1。Capture/WatchHost.cs）。答えは「ok・run・error」と Base64 で包んだ文の1行
                            var answer = WatchHost.ServeWatch(request);
                            var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                            writer.WriteLine(answer);
                            writer.Flush();
                            server.WaitForPipeDrain();
                        }
                        else if (request != null && (request.StartsWith("excel-read\t", StringComparison.Ordinal) || request.StartsWith("excel-write\t", StringComparison.Ordinal)
                                                     || request.StartsWith("excel-script\t", StringComparison.Ordinal) || request.StartsWith("excel-overview\t", StringComparison.Ordinal)))
                        {
                            // Excel を範囲を指定して読む・書く・COM の台本を動かす（2026-11-24・25。excel.ps1。Office/ExcelHost.cs）。画面のスレッドは使わない
                            MaybeDeleteStaleAiFiles();
                            // その会話で COM がオフなら断る（2026-12-10。2026-12-15 から会話ごと: 頼みの終わりの「tab=会話の印」で見分ける。Office/ComAccess.cs。台本の答えだけは中身を Base64 で包む形）
                            var comTab = ComAccess.TakeComTab(ref request);
                            var answer = !ComAccess.ComOnFor(comTab) ? (request.StartsWith("excel-script\t", StringComparison.Ordinal) ? ExcelHost.ExcelScriptAnswer(false, ComAccess.ComRefusal("Excel", comTab)) : "error\t" + ComAccess.ComRefusal("Excel", comTab))
                                         : request.StartsWith("excel-read\t", StringComparison.Ordinal) ? ExcelHost.ServeExcelRead(request)
                                         : request.StartsWith("excel-write\t", StringComparison.Ordinal) ? ExcelHost.ServeExcelWrite(request, Status)
                                         : request.StartsWith("excel-overview\t", StringComparison.Ordinal) ? ExcelHost.ServeExcelOverview(request) : ExcelHost.ServeExcelScript(request, Status);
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
                            // Outlook を探す・読む・下書きに保存する（2026-11-26。outlook.ps1。Office/OutlookHost.cs・Office/OutlookLink.cs）。画面のスレッドは使わない
                            var comTab = ComAccess.TakeComTab(ref request);
                            var answer = OutlookHost.ServeOutlook(request, comTab);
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
                var dpiScale = AppDpiScale();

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

                    if (json != null && LooksLikeDrawing(written, json, Views()))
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
                if (_promptHandling) skipped = "前の頼みに応えている最中だった";
                else if (AnyWindowAsking()) skipped = "ダイアログ・確かめの帯を出していた";

                // 今の状態に渡すエディタの文書（前に出ているエディタの画面のもの）を保存してから渡す（2026-10-25。話しかけたら保存してよいと決めた。2026-12-08 から 3D の会話でも）
                var editor = MainWindow.Editor();
                if (editor != null && skipped == null)
                {
                    _promptHandling = true;
                    try
                    {
                        editor.SaveForAi();
                    }
                    finally
                    {
                        _promptHandling = false;
                    }
                }
                else if (editor != null && editor._stack.Any(view => view.IsDirty))
                {
                    Status("AI に渡す前の保存をしませんでした（" + skipped + "ため）。");
                }

                // 外で書き換わった文書を、渡す前に読み直す（2026-11-22。Claude が書いた直後は、書き換えの知らせの読み直しより先にここへ来ることがあり、古い行番号を渡していた）
                if (skipped == null) ReloadDocuments(true);   // 書かれたばかりでも、ここでは待って読み直す（後回しにしない）

                // 図エディタを出していれば、今の図をファイルに書いてから渡す（2026-11-23。Claude はファイルを読むので。MainWindow.Drawing.cs）
                string drawingNote = null;
                if (skipped == null) drawingNote = FlushDrawingForAi();
                else foreach (var drawing in _drawings) drawing.FileIsCurrent = false;

                var note = skipped == null ? null : "Tsuzuri は" + skipped + "ため、今回は保存していない（図エディタの図と、外で書き換わった文書も読み直していない）。";
                if (drawingNote != null) note = note == null ? drawingNote : note + "\n" + drawingNote;
                var context = WriteContext(note, tab);
                if (tab != null) tab.PromptedAt = DateTime.UtcNow;   // 次の頼みで、このあとにウィンドウを触ったかを書く（TouchedSincePrompt）
                ShowSummary(tab);
                return context;
            }

            /// <summary>
            /// エディタの今の状態を書き出す。話しかけられたときと、claude を起動するとき。
            /// claude をまだ起動していなければ何もしない。書けなくても編集の邪魔はしない。
            /// </summary>
            /// <param name="note">状態に書き添えること（保存しなかった理由など）。無ければ null。</param>
            /// <param name="tab">話しかけてきた会話（その会話のプロジェクトフォルダを足す）。分からなければ null。</param>
            /// <returns>書いた今の状態。書けなければ null。</returns>
            internal string WriteContext(string note, AiTab tab = null)
            {
                if (ContextPath == null) return null;

                try
                {
                    var context = BuildAiContext(note, tab);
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

            /// <summary>
            /// 会話ごとの MCP の設定（2026-12-10。試し: 画面を見るを MCP の道具にする。TsuzuriMcp）。claude が --mcp-config で読み、TsuzuriMcp.exe を起動する。
            /// 会話の印とパイプの名前は引数で渡す（MCP の受け口に環境変数が受け継がれるかに頼らない）。exe が無ければ書かない（watch.ps1 だけで動く）。
            /// </summary>
            private string WriteMcpConfig(string tabId)
            {
                var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TsuzuriMcp.exe");
                var path = McpConfigPath(tabId);
                if (!File.Exists(exe) || path == null) return null;
                Func<string, string> json = text => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                try
                {
                    WriteIfChanged(path, "{\"mcpServers\":{\"tsuzuri\":{\"type\":\"stdio\",\"command\":" + json(exe)
                                         + ",\"args\":[\"--pipe\"," + json(PipeName) + ",\"--tab\"," + json(tabId) + "]}}}");
                    return path;
                }
                catch (Exception ex)
                {
                    Status("MCP の設定を書けませんでした（画面を見る・ブラウザは watch.ps1・browser.ps1 で続けられます）: " + ex.Message);
                    return null;
                }
            }

            internal string McpConfigPath(string tabId)
            {
                if (ContextPath == null || string.IsNullOrEmpty(tabId)) return null;
                return Path.Combine(AiFiles.Folder, "mcp-" + Key + "-" + tabId + ".json");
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
                    if (tab.SessionId != session) Tsuzuri.Chat.MattermostTool.Forget(tab.Id);   // 同じカードで別の会話になった（/clear・起動し直し）。前の会話が置いた下書きを「この会話が置いた」と言わない
                    tab.SessionId = session;
                    // 割り当てたドライブで起動した会話は、ネットワークのパスで覚える（2026-12-15。次の起動ではドライブがまだ無い。画面と覚え書きは、利用者が選んだパスのまま）
                    // ドライブで起動した会話か（次の起動でも同じにする）は、会話が始まったときに、今の起動の仕方で決める
                    // （2026-12-15 のレビュー: 端末を起動し直して割り当てられなかったときに、前の会話の分まで「ドライブでない」に変えていた）
                    tab.Drive = tab.DriveNow;
                    if (!string.IsNullOrEmpty(folder)) tab.Folder = tab.LaunchFolder = tab.DriveNow ? NetDrive.ToUncFor(tab.Id, folder) : folder;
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
            /// claude の会話のある会話と、付箋のあるターミナル（会話が無くても。次の起動で新しい会話として戻す）を、並びのまま app.json に書く（次の起動で戻す）。
            /// 落ちても残るように、変わるたびに書く。閉じている最中（claude を終わらせている）は書かない。
            /// 覚えは app.json の sessionTabs（2026-12-08）。
            /// </summary>
            internal void Store()
            {
                if (Stopping) return;

                var tabs = Tabs.Where(tab => tab.SessionId != null || NotesFolderHasAny(tab.Notes))
                               .Select(tab => new AiTabState { Session = tab.SessionId, Folder = tab.Folder, Name = tab.Name, Project = tab.Project, Topic = tab.Topic, Notes = tab.Notes, Drive = tab.Drive })
                               .ToList();
                AppCore.Settings.SessionTabs = tabs.Count > 0 ? tabs : null;
                AppCore.Settings.Save();
            }
        }
    }
}
