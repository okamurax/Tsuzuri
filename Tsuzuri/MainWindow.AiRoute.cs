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
        internal sealed partial class AiHost
        {
            /// <summary>
            /// パイプに届いた頼みの 1 行を見て、受け持つ所に振り分け、返す 1 行を作る（2026-12-18。前は Serve の中で、読む・書くと一緒だった）。
            /// そのつながり用のスレッドで呼ばれる（AiPipeServer）。答えを返さない頼み（session・ended の知らせ）は null。
            /// 頼みの頭の語で決める。どれでもなければ「書き換えたあと」（changed）として扱う。何も送らずに切れた相手は、ここに来ない。
            /// </summary>
            private AiPipeReply Route(string request)
            {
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

                    return new AiPipeReply(written != null ? "ok" : "stale");
                }
                else if (request != null && (request == "shell-dump" || request == "shell-open" || request.StartsWith("shell-dump\t", StringComparison.Ordinal)
                                             || request.StartsWith("shell-open\t", StringComparison.Ordinal) || request.StartsWith("shell-type\t", StringComparison.Ordinal)))
                {
                    // 共通ターミナル（2026-11-08。terminal.ps1）。全部を書き出す・文字を置く・出す（2026-11-21）。
                    // 頼みの形（2026-12-08）: shell-open→会話の番号→名前→new、shell-dump→会話の番号→名前、shell-type→Base64→会話の番号→名前→enter→lines（後ろは無くてもよい）。
                    // どれかはセッションの切り替えのウィンドウの右に並ぶものから名前で選ぶ（TerminalsHost.cs）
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
                    var answer = TerminalsHost.ServeSessionShell(kind, field(typed ? 3 : 2), text, kind == "shell-open" && field(3) == "new", typed && field(4) == "enter", typed && field(5) == "lines", field(typed ? 2 : 1));

                    return new AiPipeReply(answer.Replace("\r", " ").Replace("\n", " "));
                }
                else if (request != null && request.StartsWith("browser\t", StringComparison.Ordinal))
                {
                    // つまみのブラウザ（2026-12-09。browser.ps1。Web/BrowserHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行
                    var answer = BrowserHost.ServeBrowser(request);
                    return new AiPipeReply(answer);
                }
                else if (request != null && request.StartsWith("pdf\t", StringComparison.Ordinal))
                {
                    // PDF ビューワーで開いている PDF のページの文字・画像（2026-12-16。pdf.ps1。PdfHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行
                    var answer = PdfHost.ServePdf(request);
                    return new AiPipeReply(answer);
                }
                else if (request != null && request.StartsWith("mattermost\t", StringComparison.Ordinal))
                {
                    // Mattermost を読む・下書きを置く（2026-12-14。mattermost.ps1。Chat/MattermostHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行。API を呼ぶ間、パイプのスレッドで待つ
                    var answer = MattermostHost.ServeMattermost(request);
                    return new AiPipeReply(answer);
                }
                else if (request != null && request.StartsWith("net\t", StringComparison.Ordinal))
                {
                    // 通信の解析（2026-12-12。net.ps1・MCP の net_*。TrafficHost.cs）。答えは「ok・error」と Base64 で包んだ文の1行。-Lan は 50 秒まで待つ
                    var answer = TrafficHost.ServeTraffic(request);
                    return new AiPipeReply(answer);
                }
                else if (request != null && request.StartsWith("mesh-", StringComparison.Ordinal))
                {
                    // MeshCentral の端末でコマンドを動かす（2026-12-10。mesh.ps1。Remote/MeshHost.cs）。答えは「ok・run・error」と Base64 で包んだ文の1行。済むまで待つ（540 秒まで）
                    Action delivered;
                    var answer = MeshHost.ServeMesh(request, out delivered);
                    return new AiPipeReply(answer, delivered);   // 相手が読んでから「渡した」にする（台本が先に切れていれば、次の -Status で渡す）
                }
                else if (request != null && request.StartsWith("watch-", StringComparison.Ordinal))
                {
                    // 画面の見張り（2026-12-09。watch.ps1。Capture/WatchHost.cs）。答えは「ok・run・error」と Base64 で包んだ文の1行
                    var answer = WatchHost.ServeWatch(request);
                    return new AiPipeReply(answer);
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
                    return new AiPipeReply(answer.Replace("\r", " ").Replace("\n", " "));
                }
                else if (Tsuzuri.Mail.MailAi.Handles(request))
                {
                    // 自前のメーラーを探す・読む・下書きに保存する（2026-11-29。mail.ps1。Mail/MailHost.Ai.cs・Mail/MailAi.cs）。画面のスレッドは、書いているメールを読む・直すとき（-Compose・-ComposeSet）だけ使う（20 秒まで待つ）
                    var answer = MailHost.ServeMail(request);
                    return new AiPipeReply(answer.Replace("\r", " ").Replace("\n", " "));
                }
                else if (Tsuzuri.Office.OutlookLink.Handles(request))
                {
                    // Outlook を探す・読む・下書きに保存する（2026-11-26。outlook.ps1。Office/OutlookHost.cs・Office/OutlookLink.cs）。画面のスレッドは使わない
                    var comTab = ComAccess.TakeComTab(ref request);
                    var answer = OutlookHost.ServeOutlook(request, comTab);
                    return new AiPipeReply(answer.Replace("\r", " ").Replace("\n", " "));
                }
                else if (request != null && request.StartsWith("guard\t", StringComparison.Ordinal))
                {
                    // 読み書きの前（2026-11-09。AiGuard）。画面のスレッドは使わない
                    var answer = CheckGuard(request);
                    return new AiPipeReply(answer ?? "ok");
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
                    return null;   // 知らせだけ。答えない
                }
                else
                {
                    // 図の画像を先に作る（読み直した本文に、新しい図が出るように）。待つのは 20 秒まで。
                    // 「changed→書いたファイル→フォルダ」。
                    var parts = (request ?? string.Empty).Split('\t');
                    var problem = HandleChanged(parts.Length > 1 ? parts[1] : null, parts.Length > 2 ? parts[2] : null);

                    return new AiPipeReply(problem == null ? "ok" : problem.Replace("\r", " ").Replace("\n", " "));
                }
            }
        }
    }
}
