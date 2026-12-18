using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Tsuzuri.Markdown;

namespace Tsuzuri
{
    // Claude Code のフックを HTTP で受ける口（2026-11-15。SPEC 19章）。
    // フックを PowerShell で動かすと、Claude がツールを使うたびに powershell.exe を起動し（1 回 0.3〜1 秒）、返事が目に見えて遅くなった。
    // Claude Code の HTTP のフック（"type": "http"）なら、フックの入力の JSON をそのまま POST してくるので、プロセスを起動しない。
    // 受けるのは、読み書きの前（PreToolUse）・書き換えたあと（PostToolUse）・話しかけたとき（UserPromptSubmit）・許可待ちの知らせ（Notification。2026-12-15）。
    // 会話の始まり・終わり（SessionStart・SessionEnd）は今までどおり PowerShell とパイプ（始まりは HTTP を使えない。どちらも1回だけ）。
    // 共通ターミナルの terminal.ps1 もパイプのまま。
    //
    // ・受けるのはこのパソコンの中（127.0.0.1）だけ。番号は空いているものを Windows に選ばせる
    // ・同じパソコンのほかのプロセスからも届くので、URL に合言葉（受け持ちごとに作る乱数）を入れ、合わなければ答えない。
    //   合言葉はフックの設定（%LOCALAPPDATA%\Tsuzuri\ai\settings-*.json。本人だけが読める場所）にだけ書く
    // ・HTTP は最小限だけ読む（Content-Length の付いた POST。答えたら閉じる）。Claude Code（axios）はこの形で送ってくる
    // ・答えられなかったとき（エディタが閉じている・エラー・時間切れ）、Claude Code は通す（今までのフックと同じ）
    public partial class MainWindow
    {
        internal sealed partial class AiHost
        {
            private TcpListener _aiHttp;

            /// <summary>フックの URL の頭（http://127.0.0.1:番号/合言葉/）。開いていなければ null。</summary>
            private string _aiHttpBase;

            private string _aiHttpToken;

            /// <summary>受ける本文の上限。Write の中身も来る（読むのは場所の項目だけ）。</summary>
            private const int AiHttpMaxBody = 64 * 1024 * 1024;

            /// <summary>HTTP の口を開き、フックの URL の頭を返す。開けなければ null（フックは PowerShell にする）。</summary>
            internal string StartHttp()
            {
                if (_aiHttp != null) return _aiHttpBase;

                try
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    _aiHttpToken = Guid.NewGuid().ToString("N");
                    _aiHttpBase = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/" + _aiHttpToken + "/";
                    _aiHttp = listener;

                    var thread = new Thread(() => AcceptAiHttp(listener)) { IsBackground = true, Name = "Tsuzuri AI HTTP" };
                    thread.Start();
                    return _aiHttpBase;
                }
                catch (Exception ex)
                {
                    _aiHttp = null;
                    _aiHttpBase = null;
                    Status("AI のフックの口（HTTP）を開けなかったので、PowerShell で動かします: " + ex.Message);
                    return null;
                }
            }

            /// <summary>受け持ちを閉じたとき（Stop）。待っている口を閉じる。</summary>
            internal void StopHttp()
            {
                var listener = _aiHttp;
                _aiHttp = null;
                if (listener == null) return;

                try
                {
                    listener.Stop();
                }
                catch (Exception)
                {
                }
            }

            private void AcceptAiHttp(TcpListener listener)
            {
                while (!Stopping)
                {
                    TcpClient client;
                    try
                    {
                        client = listener.AcceptTcpClient();
                    }
                    catch (Exception)
                    {
                        if (Stopping || !ReferenceEquals(listener, _aiHttp)) break;
                        Thread.Sleep(100);
                        continue;
                    }

                    // 頼みごとに別のスレッドで答える（話しかけたときは保存の確かめで待つことがあり、その間もほかのタブのフックに答えるため）
                    // 合言葉を確かめる前の接続の数に上限（127.0.0.1 には同じ PC のどのプロセスもつなげるので、つなぎっぱなしでスレッドを増やされないように。2026-11-26 のレビュー）。
                    // 合言葉の合った接続（Claude Code のフック）は数えない（上限を埋められても、本物のフックが断られて確かめが外れないように）
                    if (!AiHttpSlots.Wait(0))
                    {
                        client.Close();
                        continue;
                    }
                    var connection = client;
                    try
                    {
                        var worker = new Thread(() =>
                        {
                            var slot = 1;
                            Action release = () => { if (Interlocked.Exchange(ref slot, 0) == 1) AiHttpSlots.Release(); };
                            try
                            {
                                ServeAiHttp(connection, release);
                            }
                            finally
                            {
                                release();
                            }
                        }) { IsBackground = true };
                        worker.Start();
                    }
                    catch (Exception)
                    {
                        AiHttpSlots.Release();   // スレッドを作れなかった。待ち受けは続ける
                        client.Close();
                    }
                }
            }

            /// <summary>合言葉を確かめる前の接続の数の上限。</summary>
            private static readonly SemaphoreSlim AiHttpSlots = new SemaphoreSlim(64, 64);

            /// <param name="authorized">合言葉が合ったら呼ぶ（上限の枠を返す）。</param>
            private void ServeAiHttp(TcpClient client, Action authorized)
            {
                try
                {
                    using (client)
                    {
                        client.ReceiveTimeout = 10000;
                        client.SendTimeout = 10000;
                        var stream = client.GetStream();

                        string method, path;
                        int length;
                        byte[] body;
                        string[] parts;
                        // 頭を受け取るまでは 5 秒、本文を受け取り終えるまでは 30 秒の締め切り（少しずつ送られて、いつまでも離さないことがないように。答えを作る間の待ちは数えない）。
                        // 受け取り終えたら印を立て、そのあとに締め切りが来ても閉じない
                        var received = 0;
                        using (var deadline = new Timer(_ => { if (Volatile.Read(ref received) == 0) client.Close(); }, null, 5000, Timeout.Infinite))
                        {
                            if (!ReadAiHttpHead(stream, out method, out path, out length) || length < 0 || length > AiHttpMaxBody)
                            {
                                WriteAiHttp(stream, 400, string.Empty);
                                return;
                            }

                            // 合言葉を、本文の領域を取る前に確かめる（知らない相手に大きな領域を取らせない）
                            parts = path.Trim('/').Split('/');
                            if (method != "POST" || parts.Length != 2 || !string.Equals(parts[0], _aiHttpToken, StringComparison.Ordinal))
                            {
                                WriteAiHttp(stream, 404, string.Empty);
                                return;
                            }
                            authorized();
                            deadline.Change(30000, Timeout.Infinite);

                            body = new byte[length];
                            var read = 0;
                            while (read < length)
                            {
                                var count = stream.Read(body, read, length - read);
                                if (count <= 0) return;
                                read += count;
                            }
                            Volatile.Write(ref received, 1);
                        }

                        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                        var input = serializer.DeserializeObject(Encoding.UTF8.GetString(body)) as Dictionary<string, object>;
                        if (input == null)
                        {
                            WriteAiHttp(stream, 400, string.Empty);
                            return;
                        }

                        object answer = null;
                        switch (parts[1])
                        {
                            case "pre":
                                answer = AiHttpPreToolUse(input);
                                break;
                            case "post":
                                answer = AiHttpPostToolUse(input);
                                break;
                            case "prompt":
                                answer = AiHttpPrompt(input);
                                break;
                            case "notice":
                                AiHttpNotice(input);
                                break;
                            default:
                                WriteAiHttp(stream, 404, string.Empty);
                                return;
                        }

                        // 答えが無ければ空の本文（Claude Code では「何もしない」）
                        WriteAiHttp(stream, 200, answer == null ? string.Empty : serializer.Serialize(answer));
                    }
                }
                catch (Exception)
                {
                    // 切られた・読めない頼み等。Claude Code は通す
                }
            }

            /// <summary>
            /// 読み書きの前。AI に渡さない場所なら断る（permissionDecision: deny と理由）。
            /// その会話のターミナルの付箋のフォルダの直下の .md への Write・Edit なら、尋ねずに通す（permissionDecision: allow。2026-12-12。NotesHost.cs）。
            /// </summary>
            private object AiHttpPreToolUse(Dictionary<string, object> input)
            {
                var tool = Text(input, "tool_name");
                var cwd = Text(input, "cwd");
                var items = new List<KeyValuePair<string, string>>();
                var toolInput = input.ContainsKey("tool_input") ? input["tool_input"] as Dictionary<string, object> : null;
                if (toolInput != null)
                {
                    foreach (var key in AiGuard.TextKeys)
                    {
                        var value = Text(toolInput, key);
                        if (value != null) items.Add(new KeyValuePair<string, string>(key, value));
                    }
                }

                var refusal = CheckGuard(tool, cwd, items);
                if (refusal == null)
                {
                    var file = items.Where(item => item.Key == "file_path").Select(item => item.Value).FirstOrDefault();
                    if (!NotesHost.NoteWriteAllowed(this, tool, Text(input, "session_id"), file)) return null;
                    return new Dictionary<string, object>
                    {
                        {
                            "hookSpecificOutput", new Dictionary<string, object>
                            {
                                { "hookEventName", "PreToolUse" },
                                { "permissionDecision", "allow" },
                                { "permissionDecisionReason", "この会話のターミナルの付箋（Tsuzuri）" },
                            }
                        },
                    };
                }

                return new Dictionary<string, object>
                {
                    {
                        "hookSpecificOutput", new Dictionary<string, object>
                        {
                            { "hookEventName", "PreToolUse" },
                            { "permissionDecision", "deny" },
                            { "permissionDecisionReason", refusal },
                        }
                    },
                };
            }

            /// <summary>書き換えたあと。図の画像を作り、読み直す。作れなかった図があれば、その知らせを Claude に見せる（decision: block と理由。ツールは取り消さない）。</summary>
            private object AiHttpPostToolUse(Dictionary<string, object> input)
            {
                var toolInput = input.ContainsKey("tool_input") ? input["tool_input"] as Dictionary<string, object> : null;
                var problem = HandleChanged(toolInput != null ? Text(toolInput, "file_path") : null, Text(input, "cwd"));
                if (problem == null) return null;

                return new Dictionary<string, object>
                {
                    { "decision", "block" },
                    { "reason", problem },
                };
            }

            /// <summary>
            /// Claude Code の知らせ（Notification のフック。2026-12-15）。許可待ち（permission_prompt）だけを、Tsuzuri の通知で出す（利用者の希望: ほかのことをしていて、許可待ちで止まっているのに気づかない）。
            /// Claude Code は、許可を尋ねる画面を出してから 6 秒ほど、キーを打たずに待ったときに知らせる（すぐ答えれば来ない）。答えは空（知らせは、何を返しても Claude Code の動きを変えない）。
            /// </summary>
            private void AiHttpNotice(Dictionary<string, object> input)
            {
                if (Text(input, "notification_type") != "permission_prompt") return;
                var session = Text(input, "session_id");
                var message = Text(input, "message");
                AppDispatcher.BeginInvoke(new Action(delegate
                {
                    var tab = FindTab(null, session);
                    if (tab != null) NotifyPermission(tab, message);
                }));
            }

            /// <summary>話しかけたとき。保存して今の状態を書き出し、それを Claude への文脈として返す（additionalContext）。</summary>
            /// 書いたものをそのまま返す（2026-11-22。ファイルから読み直すと、同時に話しかけたほかのタブの分を返しかねない。中身はタブごとに違う）。
            /// どのタブの会話かは session_id で見分ける（会話が始まったときに SessionStart のフックで覚えた番号）。
            private object AiHttpPrompt(Dictionary<string, object> input)
            {
                string context = null;
                try
                {
                    context = PreparePrompt(null, Text(input, "session_id"), Text(input, "prompt"));
                }
                catch (Exception)
                {
                    // 間に合わなかった等。この会話の前に書いた状態を渡す（無ければ、渡せないことだけ）
                }

                if (string.IsNullOrEmpty(context))
                {
                    // その会話の分だけを渡す（2026-12-07 のレビュー）。無ければ・会話が見つからなければ、画面に1つの分（ほかの会話のために書いたものかもしれない）は渡さず、
                    // 渡せないことだけを伝える（2026-12-15 のレビュー: 断りを付けても、ほかの会話のプロジェクトフォルダや文書が AI に渡っていた）。会話の一覧は画面のスレッドで見る
                    string own = null;
                    try
                    {
                        var session = Text(input, "session_id");
                        own = (string)AppDispatcher.Invoke(new Func<string>(() =>
                        {
                            var asked = FindTab(null, session);
                            return asked != null ? TabContextPath(asked) : null;
                        }), TimeSpan.FromSeconds(2));
                    }
                    catch (Exception)
                    {
                        // 見つけられなければ、渡せないことだけを伝える
                    }
                    try
                    {
                        // 前に書いた状態は前の時点のもの。今のものとして信じないよう、頭に断る
                        if (own != null && File.Exists(own))
                            context = AiStaleNote + File.ReadAllText(own, Encoding.UTF8);   // 指示と同じ断りの文（パイプのフックとも同じ）
                    }
                    catch (Exception)
                    {
                    }
                    if (string.IsNullOrEmpty(context)) context = AiNoStateNote;
                }
                if (string.IsNullOrEmpty(context)) return null;

                return new Dictionary<string, object>
                {
                    {
                        "hookSpecificOutput", new Dictionary<string, object>
                        {
                            { "hookEventName", "UserPromptSubmit" },
                            { "additionalContext", context },
                        }
                    },
                };
            }

            private static string Text(Dictionary<string, object> values, string key)
            {
                object value;
                return values.TryGetValue(key, out value) ? value as string : null;
            }

            /// <summary>要求行とヘッダーを読む（空行まで。64KB まで）。本文の長さは Content-Length（無ければ 0）。</summary>
            private static bool ReadAiHttpHead(Stream stream, out string method, out string path, out int length)
            {
                method = path = null;
                length = 0;

                var head = new MemoryStream();
                var last = new byte[4];
                while (head.Length < 64 * 1024)
                {
                    var value = stream.ReadByte();
                    if (value < 0) return false;
                    head.WriteByte((byte)value);
                    last[0] = last[1];
                    last[1] = last[2];
                    last[2] = last[3];
                    last[3] = (byte)value;
                    if (last[0] == '\r' && last[1] == '\n' && last[2] == '\r' && last[3] == '\n') break;
                }

                var lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
                var request = lines[0].Split(' ');
                if (request.Length < 2) return false;
                method = request[0];
                path = request[1];

                foreach (var line in lines)
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var name = line.Substring(0, colon).Trim();
                    if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(line.Substring(colon + 1).Trim(), out length)) return false;
                    }
                    else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;   // chunked は読まない（Claude Code は Content-Length を付けて送る）
                    }
                }
                return true;
            }

            private static void WriteAiHttp(Stream stream, int status, string body)
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                var reason = status == 200 ? "OK" : status == 404 ? "Not Found" : "Bad Request";
                var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\n"
                                                   + "Content-Type: application/json; charset=utf-8\r\n"
                                                   + "Content-Length: " + bytes.Length + "\r\n"
                                                   + "Connection: close\r\n\r\n");
                stream.Write(head, 0, head.Length);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
        }
    }
}
