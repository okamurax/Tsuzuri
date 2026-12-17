using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Tsuzuri.Remote;
using TsuzuriMcp;

/// <summary>
/// 中継の口（Tsuzuri/Remote/MeshTunnel.cs・MeshTerminal.cs・MeshFileTunnel.cs・MeshDesktop.cs。2026-12-15）を、偽の MeshCentral と偽のエージェントで確かめる。
/// 偽のエージェントは、MeshCentral 1.3.2 の agents/meshcore.js と同じ形で答える（端末は打った字を出力に返し、ファイルは辞書で持つ）。
/// </summary>
internal static class TunnelCheck
{
    private static Action<string, bool, string> _expect;

    private static void Expect(string name, bool ok, string detail = null)
    {
        _expect(name, ok, detail);
    }

    public static void Run(Action<string, bool, string> expect)
    {
        _expect = expect;
        TerminalText();
        Desktop();
        Paths();
        using (var server = new FakeMesh(null))
        {
            Terminal(server);
            DesktopRun(server);
            Files(server);
            FileOps(server);
            Refused(server);
            PowerAndInfo(server);
        }
    }

    // ---------------------------------------------------------------
    // 画面に頼らない部品

    private static string Clean(params string[] parts)
    {
        var text = new MeshTerminalText();
        foreach (var part in parts) text.Feed(part);
        return text.Take() + "|" + text.Pending;
    }

    private static void TerminalText()
    {
        Expect("端末の文: ふつうの行", Clean("abc\r\ndef\r\n") == "abc\ndef\n|");
        Expect("端末の文: 色を除く", Clean("\u001b[32mgreen\u001b[0m text\r\n") == "green text\n|", Clean("\u001b[32mgreen\u001b[0m text\r\n"));
        Expect("端末の文: 行の頭に戻って書き直す", Clean("10%\r50%\r100%\r\n") == "100%\n|", Clean("10%\r50%\r100%\r\n"));
        Expect("端末の文: 短く書き直したら残りを消す指示に従う", Clean("loading...\rdone\u001b[K\r\n") == "done\n|", Clean("loading...\rdone\u001b[K\r\n"));
        Expect("端末の文: カーソルを右へは空白", Clean("a\u001b[3Cb\r\n") == "a   b\n|", Clean("a\u001b[3Cb\r\n"));
        Expect("端末の文: 窓の題を除く", Clean("\u001b]0;Administrator: cmd\u0007C:\\>") == "|C:\\>", Clean("\u001b]0;Administrator: cmd\u0007C:\\>"));
        Expect("端末の文: 書きかけの行（プロンプト）", Clean("out\r\nPS C:\\> ") == "out\n|PS C:\\>", Clean("out\r\nPS C:\\> "));
        Expect("端末の文: 切れ目をまたぐ指示", Clean("x\u001b[3", "1my\r\n") == "xy\n|", Clean("x\u001b[3", "1my\r\n"));
        Expect("端末の文: 別の行へ動いたら改行", Clean("\u001b[1;1Hone\u001b[2;1Htwo\u001b[3;1H") == "one\ntwo\n|", Clean("\u001b[1;1Hone\u001b[2;1Htwo\u001b[3;1H"));
        Expect("端末の文: 同じ行の中の動きは書き直し", Clean("\u001b[5;1Habcdef\u001b[5;3HXY\r\n") == "abXYef\n|", Clean("\u001b[5;1Habcdef\u001b[5;3HXY\r\n"));
        Expect("端末の文: 空の行は 2 つまで", Clean("a\r\n\r\n\r\n\r\n\r\nb\r\n") == "a\n\n\nb\n|", Clean("a\r\n\r\n\r\n\r\n\r\nb\r\n"));
        Expect("端末の文: 後退で消して打ち直す", Clean("abc\b\bXY\r\n") == "aXY\n|", Clean("abc\b\bXY\r\n"));
        Expect("端末の文: 日本語", Clean("\u001b[1mこんにちは\u001b[m\r\n") == "こんにちは\n|");
        // でたらめな列でも落ちない
        var random = new Random(7);
        var fuzz = new MeshTerminalText();
        var pool = "\u001b[]0123456789;?HJKmCX\r\n\b\tabc\u0007\\(B ";
        for (var i = 0; i < 20000; i++) fuzz.Feed(pool[random.Next(pool.Length)].ToString());
        Expect("端末の文: でたらめな列で落ちない", fuzz.Take() != null);
    }

    /// <summary>画面の口を、偽の端末（100×100 の画面）で動かす（2026-12-15 のレビュー: 画面の外で終わるドラッグが、押したまま止まった）。</summary>
    private static void DesktopRun(FakeMesh server)
    {
        var tunnels = new List<Dictionary<string, object>>();
        var received = new List<string>();
        server.Scenario = Control(tunnels);
        server.Relay = (socket, query) =>
        {
            Program.Send(socket, "c");
            byte[] data;
            bool text;
            ReceiveRaw(socket, out data, out text);   // 口の番号
            SendBinary(socket, new byte[] { 0, 7, 0, 8, 0, 100, 0, 100 });
            while (ReceiveRaw(socket, out data, out text))
            {
                if (data.Length > 0 && data[0] == (byte)'{') continue;
                lock (received) received.Add(Hex(data));
            }
        };
        var none = CancellationToken.None;
        string problem = null, fingerprint;
        Func<string, Func<bool>, string> run = (script, allowed) =>
        {
            lock (received) received.Clear();
            string parse;
            var steps = MeshDesktop.Parse(script, out parse);
            var done = MeshDesktop.Run(Account(server), Device, steps, 0, 0, none, out problem, out fingerprint, allowed);
            Thread.Sleep(200);
            return done;
        };
        var ok = run("click 10 20", null);
        lock (received) Expect("画面の口: 押して離す", ok != null && received.SequenceEqual(new[] { "0002000A0000000A0014", "0002000A0002000A0014", "0002000A0004000A0014" }), problem + " / " + string.Join(" ", received));
        var outside = run("click 5 5\ndrag 10 10 120 10", null);
        lock (received) Expect("画面の口: 終わりが画面の外のドラッグは、何も送らずに断る（前の行も送らない）", outside == null && received.Count == 0 && problem.Contains("何も操作していない"), problem + " / " + string.Join(" ", received));
        // 押したあとで許しが無くなった: 押したままにしない
        Func<int, Func<bool>> until = count => () => { lock (received) return received.Count < count; };
        var held = run("drag 10 10 90 10", until(2));
        lock (received) Expect("画面の口: ドラッグの途中でやめたら、ボタンを離す", held == null && received.Count >= 2 && received.Contains("0002000A0002000A000A") && received.Last().StartsWith("0002000A0004", StringComparison.Ordinal), problem + " / " + string.Join(" ", received));
        var keys = run("key ctrl+shift+s", until(2));
        lock (received) Expect("画面の口: キーを押している途中でやめたら、押したキーを離す", keys == null && received.Contains("000100060011") && received.Contains("000100060010") && received.Contains("000100060111") && received.Contains("000100060110") && !received.Contains("000100060053"), problem + " / " + string.Join(" ", received));
        Expect("画面の口: 途中でやめたら、どこまで送ったかを言う", problem != null && problem.Contains("残りは送っていない") && problem.Contains("離した"), problem);
    }

    private static string Hex(byte[] data)
    {
        return data == null ? "null" : BitConverter.ToString(data).Replace("-", string.Empty);
    }

    private static void Desktop()
    {
        string problem;
        var steps = MeshDesktop.Parse("click 300 200\nkey ctrl+s\ntype Hello, 世界\nwait 500\nscroll 10 20 -120\n# 注\ndrag 1 2 9 10\ndblclick 5 6\nclick 7 8 right", out problem);
        Expect("画面の操作: 台本を読む", steps != null && problem == null, problem);
        if (steps != null)
        {
            Expect("画面の操作: click は動かす・押す・離す", steps[0].Kind == "move" && steps[1].Kind == "down" && steps[2].Kind == "up" && steps[1].Value == 2);
            Expect("画面の操作: 左を押す形", Hex(MeshDesktop.Encode(steps[1])) == "0002000A0002012C00C8", Hex(MeshDesktop.Encode(steps[1])));
            Expect("画面の操作: 左を離す形", Hex(MeshDesktop.Encode(steps[2])) == "0002000A0004012C00C8", Hex(MeshDesktop.Encode(steps[2])));
            Expect("画面の操作: 動かす形", Hex(MeshDesktop.Encode(steps[0])) == "0002000A0000012C00C8", Hex(MeshDesktop.Encode(steps[0])));
            Expect("画面の操作: ctrl+s は ctrl・s を押して、s・ctrl を離す", steps[3].Kind == "keydown" && steps[3].Value == 17 && steps[4].Value == 83 && steps[5].Kind == "keyup" && steps[5].Value == 83 && steps[6].Value == 17);
            Expect("画面の操作: キーを押す形", Hex(MeshDesktop.Encode(steps[3])) == "000100060011", Hex(MeshDesktop.Encode(steps[3])));
            Expect("画面の操作: キーを離す形", Hex(MeshDesktop.Encode(steps[5])) == "000100060153", Hex(MeshDesktop.Encode(steps[5])));
            Expect("画面の操作: 打つ文はそのまま", steps[7].Kind == "text" && steps[7].Text == "Hello, 世界", steps[7].Text);
            var typed = MeshDesktop.Encode(new MeshDesktop.Step { Kind = "text", Text = "A世" });
            Expect("画面の操作: 文は 1 字ずつ押して離す", Hex(typed) == "0055000700" + "0041" + "0055000701" + "0041" + "0055000700" + "4E16" + "0055000701" + "4E16", Hex(typed));
            var scroll = steps.First(step => step.Kind == "scroll");
            Expect("画面の操作: 下へ回す形", Hex(MeshDesktop.Encode(scroll)) == "0002000C0000000A0014FF87", Hex(MeshDesktop.Encode(scroll)));
            Expect("画面の操作: 上へ回す形", Hex(MeshDesktop.Encode(new MeshDesktop.Step { Kind = "scroll", X = 10, Y = 20, Value = 120 })) == "0002000C0000000A00140078");
            Expect("画面の操作: ダブルクリックの形", Hex(MeshDesktop.Encode(steps.First(step => step.Kind == "dblclick"))) == "0002000A008800050006");
            var right = steps.Last(step => step.Kind == "down");
            Expect("画面の操作: 右を押す・離す形", right.Value == 8 && Hex(MeshDesktop.Encode(steps.Last())) == "0002000A001000070008", Hex(MeshDesktop.Encode(steps.Last())));
            Expect("画面の操作: drag は途中を通る", steps.Count(step => step.Kind == "move") >= 12);
        }
        foreach (var bad in new[] { "", "jump 1 2", "click 1", "click a b", "click 1 2 big", "key ctrl+", "key hyper+x", "wait 0", "wait 99999", "scroll 1 2 0", "type", "move 70000 1", "click -1 5" })
            Expect("画面の操作: 読めない台本を断る「" + bad + "」", MeshDesktop.Parse(bad, out problem) == null && problem != null);
        Expect("画面の操作: キーの番号", MeshDesktop.KeyCode("enter") == 13 && MeshDesktop.KeyCode("F5") == 116 && MeshDesktop.KeyCode("a") == 65 && MeshDesktop.KeyCode("9") == 57 && MeshDesktop.KeyCode("あ") == 0);
        int w, h;
        Expect("画面の操作: 画面の大きさの知らせ", MeshDesktop.ScreenSize(new byte[] { 0, 7, 0, 8, 0x07, 0x80, 0x04, 0x38 }, out w, out h) && w == 1920 && h == 1080);
        Expect("画面の操作: ほかの知らせのあとの大きさ", MeshDesktop.ScreenSize(new byte[] { 0, 14, 0, 4, 0, 7, 0, 8, 0x05, 0x00, 0x03, 0x00 }, out w, out h) && w == 1280 && h == 768);
        Expect("画面の操作: 絵の知らせは大きさではない", !MeshDesktop.ScreenSize(new byte[] { 0, 3, 0, 9, 0, 0, 0, 0, 1 }, out w, out h));
        Expect("画面の操作: 読めない形で落ちない", !MeshDesktop.ScreenSize(new byte[] { 0, 7, 0, 0, 1 }, out w, out h) && !MeshDesktop.ScreenSize(new byte[] { 0, 7 }, out w, out h) && !MeshDesktop.ScreenSize(null, out w, out h));
    }

    private static void Paths()
    {
        string folder, name;
        Expect("場所: Windows のファイル", MeshFileTunnel.Split("C:\\Data\\a.txt", true, out folder, out name) && folder == "C:\\Data" && name == "a.txt");
        Expect("場所: ドライブの直下", MeshFileTunnel.Split("C:\\a.txt", true, out folder, out name) && folder == "C:\\" && name == "a.txt", folder);
        Expect("場所: / でも書ける", MeshFileTunnel.Split("C:/Data/sub/", true, out folder, out name) && folder == "C:\\Data" && name == "sub", folder + "|" + name);
        Expect("場所: ドライブそのものは分けられない", !MeshFileTunnel.Split("C:\\", true, out folder, out name));
        Expect("場所: Linux のファイル", MeshFileTunnel.Split("/var/log/syslog", false, out folder, out name) && folder == "/var/log" && name == "syslog");
        Expect("場所: ルートの直下", MeshFileTunnel.Split("/etc", false, out folder, out name) && folder == "/" && name == "etc");
        Expect("場所: ルートそのものは分けられない", !MeshFileTunnel.Split("/", false, out folder, out name));
        Expect("場所: 形", MeshFileTunnel.Rooted("C:\\x", true) && MeshFileTunnel.Rooted("\\\\srv\\share\\x", true) && !MeshFileTunnel.Rooted("x\\y", true) && !MeshFileTunnel.Rooted("/etc", true) && MeshFileTunnel.Rooted("/etc", false) && !MeshFileTunnel.Rooted("etc", false));
    }

    // ---------------------------------------------------------------
    // 偽の MeshCentral と偽のエージェント

    private static MeshAccount Account(FakeMesh server)
    {
        return new MeshAccount { Url = server.Url, User = "admin", Password = "secret" };
    }

    private static readonly MeshDevice Device = new MeshDevice { Id = "node//abc", Name = "pc-01", Windows = true, Online = true };

    private static bool ReceiveRaw(WebSocket socket, out byte[] data, out bool text)
    {
        data = null;
        text = false;
        var buffer = new byte[65536];
        try
        {
            using (var message = new MemoryStream())
            {
                WebSocketReceiveResult result;
                do
                {
                    result = socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).Result;
                    if (result.MessageType == WebSocketMessageType.Close) return false;
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                data = message.ToArray();
                text = result.MessageType == WebSocketMessageType.Text;
                return true;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void SendBinary(WebSocket socket, byte[] data)
    {
        socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, CancellationToken.None).Wait();
    }

    private static void SendBinary(WebSocket socket, string text)
    {
        SendBinary(socket, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>control.ashx の側: ログインの印を返し、エージェントへの頼み（tunnel）を覚える。reply があれば、それを tunnel の頼みの答えとして返す。</summary>
    private static Action<WebSocket, string> Control(List<Dictionary<string, object>> tunnels, string reply = "OK")
    {
        return (socket, auth) =>
        {
            while (true)
            {
                string text;
                try { text = Program.Receive(socket); } catch (Exception) { return; }
                if (text == null) return;
                var message = Json.Parse(text) as Dictionary<string, object>;
                var action = message["action"] as string;
                if (action == "authcookie") Program.Send(socket, "{\"action\":\"authcookie\",\"cookie\":\"CK+1\",\"rcookie\":\"RCK\"}");
                else if (action == "msg" && message["type"] as string == "tunnel")
                {
                    lock (tunnels) tunnels.Add(message);
                    Program.Send(socket, Json.Write(new Dictionary<string, object> { { "action", "msg" }, { "result", reply }, { "responseid", message["responseid"] } }));
                }
            }
        };
    }

    private static void Terminal(FakeMesh server)
    {
        var tunnels = new List<Dictionary<string, object>>();
        var queries = new List<string>();
        var received = new List<string>();
        server.Scenario = Control(tunnels);
        server.Relay = (socket, query) =>
        {
            lock (queries) queries.Add(query);
            Program.Send(socket, "c");
            byte[] data;
            bool text;
            // 付け足し（options）と口の番号
            ReceiveRaw(socket, out data, out text);
            lock (received) received.Add("options:" + Encoding.UTF8.GetString(data));
            ReceiveRaw(socket, out data, out text);
            lock (received) received.Add("protocol:" + Encoding.UTF8.GetString(data));
            SendBinary(socket, "{\"ctrlChannel\":\"102938\",\"type\":\"console\",\"msg\":\"Waiting for user to grant access...\",\"msgid\":1}");
            SendBinary(socket, "\u001b]0;Windows PowerShell\u0007Windows PowerShell\r\n\r\nPS C:\\> ");
            while (ReceiveRaw(socket, out data, out text))
            {
                var typed = Encoding.UTF8.GetString(data);
                lock (received) received.Add((text ? "text:" : "bytes:") + typed);
                if (typed.StartsWith("{\"ctrlChannel\"", StringComparison.Ordinal)) { if (typed.Contains("\"close\"")) return; continue; }
                if (typed == "hostname\r") SendBinary(socket, "hostname\r\n\u001b[32mPC-01\u001b[0m\r\nPS C:\\> ");
                else if (typed == "slow\r")
                {
                    SendBinary(socket, "slow\r\nstep 1\r\n");
                    Thread.Sleep(2500);
                    SendBinary(socket, "step 2\r\nDONE\r\nPS C:\\> ");
                }
                else if (typed == "exit\r") return;
                else if (typed == "\u0003") SendBinary(socket, "^C\r\nPS C:\\> ");
            }
        };
        string problem, fingerprint;
        var terminal = MeshTerminal.Open(Account(server), Device, "powershell", false, 200, 50, "tab-1", out problem, out fingerprint);
        Expect("対話の端末: 開く", terminal != null, problem);
        if (terminal == null) return;
        string waited;
        long dropped;
        List<string> notes;
        var first = terminal.Read(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(400), null, out waited, out dropped, out notes);
        Expect("対話の端末: 初めの出力（題の指示を除き、プロンプトまで）", first == "Windows PowerShell\n\nPS C:\\>" && waited == "quiet", first.Replace("\n", "\\n") + " / " + waited);
        Expect("対話の端末: エージェントの知らせを別に渡す", notes.Count == 1 && notes[0].Contains("Waiting for user"), string.Join("|", notes));
        lock (tunnels)
        {
            var value = tunnels.Count == 1 ? tunnels[0]["value"] as string : null;
            Expect("対話の端末: エージェントへの頼みの形", value != null && value.StartsWith("*/meshrelay.ashx?p=6&nodeid=node//abc&id=", StringComparison.Ordinal) && value.EndsWith("&rauth=RCK", StringComparison.Ordinal) && (double)tunnels[0]["usage"] == 1 && tunnels[0]["nodeid"] as string == "node//abc", value);
        }
        lock (queries) Expect("対話の端末: 中継の口の場所", queries.Count == 1 && queries[0].StartsWith("browser=1&p=6&nodeid=node%2F%2Fabc&id=", StringComparison.Ordinal) && queries[0].EndsWith("&auth=CK%2B1", StringComparison.Ordinal), queries.FirstOrDefault());
        lock (received) Expect("対話の端末: 幅と行数を先に、次に口の番号", received.Count >= 2 && received[0].Contains("\"type\":\"options\"") && received[0].Contains("\"cols\":200") && received[0].Contains("\"rows\":50") && received[1] == "protocol:6", string.Join(" | ", received));

        Expect("対話の端末: 打つ", terminal.Send("hostname", true));
        var output = terminal.Read(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(400), null, out waited, out dropped, out notes);
        // 打った行は、前に見せたプロンプトの続きに出る（画面と同じ並び）
        Expect("対話の端末: 出力を読む（色を除く）", output == "PS C:\\> hostname\nPC-01\nPS C:\\>", output.Replace("\n", "\\n"));
        lock (received) Expect("対話の端末: Enter は CR、バイトの知らせで", received.Contains("bytes:hostname\r"), string.Join(" | ", received));
        var again = terminal.Read(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(100), null, out waited, out dropped, out notes);
        Expect("対話の端末: 読んだ分は 2 度出ない", again.Length == 0, again);

        terminal.Send("slow", true);
        var part = terminal.Read(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(5000), "DONE", out waited, out dropped, out notes);
        Expect("対話の端末: 待つ文がまだなら時間切れ", waited == "time" && part.Contains("step 1") && !part.Contains("DONE"), waited + " / " + part);
        var rest = terminal.Read(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(5000), "DONE", out waited, out dropped, out notes);
        Expect("対話の端末: 待つ文が出たら読む", waited == "until" && rest.Contains("step 2") && rest.Contains("DONE") && !rest.Contains("step 1"), waited + " / " + rest);
        // 2026-12-15 のレビュー: もう読んだプロンプトと同じ文を待つと、新しい出力が無いのに「出た」として済んだ（済む前に次を打つもとになる）
        var stale = terminal.Read(TimeSpan.FromMilliseconds(800), TimeSpan.FromMilliseconds(5000), "PS C:\\>", out waited, out dropped, out notes);
        Expect("対話の端末: もう読んだプロンプトと同じ文を待っても、新しい出力が無ければ済まない", waited == "time" && stale.Length == 0, waited + " / " + stale);
        terminal.Send("slow", true);
        var fresh = terminal.Read(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(5000), "PS C:\\>", out waited, out dropped, out notes);
        Expect("対話の端末: 打った行の頭の（もう読んだ）プロンプトではなく、新しく出たプロンプトまで待つ", waited == "until" && fresh.Contains("DONE") && fresh.EndsWith("PS C:\\>", StringComparison.Ordinal), waited + " / " + fresh.Replace("\n", "\\n"));

        terminal.Send("\u0003", false);
        var stopped = terminal.Read(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(400), null, out waited, out dropped, out notes);
        Expect("対話の端末: Ctrl+C を送る", stopped.Contains("^C"), stopped);

        terminal.Send("exit", true);
        terminal.Read(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(400), null, out waited, out dropped, out notes);
        Expect("対話の端末: シェルが終わると切れたと分かる", waited == "ended" && terminal.Ended != null, waited);
        Expect("対話の端末: 切れたあとは送れない", !terminal.Send("x", true));

        // 閉じる: エージェントに閉じる知らせを送る
        var second = MeshTerminal.Open(Account(server), Device, "cmd", true, 120, 30, "tab-1", out problem, out fingerprint);
        Expect("対話の端末: ログインしている人の cmd を開く", second != null, problem);
        if (second != null)
        {
            second.Read(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(400), null, out waited, out dropped, out notes);
            lock (received) Expect("対話の端末: ログインしている人の cmd は口 8", received.Contains("protocol:8"), string.Join(" | ", received));
            var book = new MeshTerminals();
            second.Name = book.NextName();
            book.Add(second);
            Expect("対話の端末: 帳面で名前から探す（会話ごと）", book.Find("tab-1", "m1") == second && book.Find("tab-2", "M1") == null && book.Find(null, "M1") == null);
            var caller = Thread.CurrentThread.ManagedThreadId;
            var closedOn = new List<int>();
            var closed = book.CloseWhere(item => item.Owner == "tab-1", "試験で閉じた", item => { lock (closedOn) closedOn.Add(Thread.CurrentThread.ManagedThreadId); });
            Expect("対話の端末: 閉じて除いたものを返す（その場で、切れたことになる）", closed.Count > 0 && closed.All(item => item.Owner == "tab-1" && item.Ended != null && !item.Send("x", true)));
            for (var i = 0; i < 50 && closedOn.Count < closed.Count; i++) Thread.Sleep(100);
            lock (closedOn) Expect("対話の端末: 端末への「閉じる」は裏のスレッドで（画面のスレッドを止めない）", closedOn.Count == closed.Count && closedOn.All(id => id != caller), string.Join(",", closedOn) + " / " + caller);
            Expect("対話の端末: 閉じるとわけが残り、帳面から除く", second.Ended == "試験で閉じた" && book.Of("tab-1").Count == 0);
            Thread.Sleep(300);
            lock (received) Expect("対話の端末: 閉じる知らせを送る", received.Any(item => item.Contains("\"type\":\"close\"")), string.Join(" | ", received));
        }
    }

    private static void Refused(FakeMesh server)
    {
        var tunnels = new List<Dictionary<string, object>>();
        server.Scenario = Control(tunnels, "Agent not connected");
        server.Relay = (socket, query) => { Thread.Sleep(500); };
        string problem, fingerprint;
        var terminal = MeshTerminal.Open(Account(server), Device, "powershell", false, 200, 50, "tab-1", out problem, out fingerprint);
        Expect("中継: MeshCentral が断ったら、そのわけを返す", terminal == null && problem != null && problem.Contains("つながっていない") && problem.Contains("何も動いていない"), problem);

        var asked = 0;
        server.Scenario = Control(tunnels);
        server.Relay = (socket, query) => { asked++; };
        var none = MeshClient.OpenTunnel(Account(server), Device, MeshClient.TunnelFiles, null, out problem, out fingerprint, () => false);
        Expect("中継: つないでいる間に許しが無くなったら、エージェントに頼まない", none == null && asked == 0 && problem.Contains("何も送っていない"), problem);

        MeshClient.TunnelWait = TimeSpan.FromSeconds(1);
        server.Relay = (socket, query) => { Thread.Sleep(3000); };
        var late = MeshClient.OpenTunnel(Account(server), Device, MeshClient.TunnelFiles, null, out problem, out fingerprint);
        Expect("中継: エージェントがつながらなければ時間切れ", late == null && problem.Contains("つながらなかった"), problem);
        MeshClient.TunnelWait = TimeSpan.FromSeconds(40);

        var wrong = new MeshAccount { Url = server.Url, User = "admin", Password = "bad" };
        var denied = MeshClient.OpenTunnel(wrong, Device, MeshClient.TunnelFiles, null, out problem, out fingerprint);
        Expect("中継: ログインできなければ断る", denied == null && problem.Contains("ログインできなかった"), problem);
    }

    /// <summary>偽のエージェントのファイルの口（辞書でファイルを持つ。meshcore.js と同じ答え方）。</summary>
    private sealed class FakeFiles
    {
        public readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "C:\\Data" };
        public bool CorruptUpload;
        public bool DenyOpen;
        /// <summary>true を返した頼みは、何もせず、答えもしない（失敗のまね。ls なら一覧が届かない）。</summary>
        public Func<Dictionary<string, object>, bool> Skip;
        /// <summary>true を返した頼みで、つながりを切る。</summary>
        public Func<Dictionary<string, object>, bool> Drop;
        /// <summary>頼みが届くたびに呼ぶ（試験が、途中で許しを切るのに使う）。</summary>
        public Action<Dictionary<string, object>> OnRequest;
        /// <summary>move で元を消さない（消す権限が無い、のまね）。</summary>
        public bool KeepSourceOnMove;
        /// <summary>copy・move で、先に同じ大きさの違う中身を置く。</summary>
        public bool CorruptCopy;
        public readonly List<string> Requests = new List<string>();

        private static string Join(string folder, string name)
        {
            return folder.TrimEnd('\\') + "\\" + name;
        }

        public void Serve(WebSocket socket, string query)
        {
            Program.Send(socket, "c");
            byte[] data;
            bool text;
            ReceiveRaw(socket, out data, out text);   // 口の番号
            lock (Requests) Requests.Add("protocol:" + Encoding.UTF8.GetString(data));
            string uploadPath = null, uploadId = null;
            MemoryStream upload = null;
            string downloadId = null;
            byte[] download = null;
            var downloadAt = 0;
            while (ReceiveRaw(socket, out data, out text))
            {
                if (upload != null && !(data.Length > 0 && data[0] == (byte)'{'))
                {
                    if (data[0] == 0) upload.Write(data, 1, data.Length - 1);
                    else upload.Write(data, 0, data.Length);
                    SendBinary(socket, "{\"action\":\"uploadack\",\"reqid\":\"" + uploadId + "\"}");
                    continue;
                }
                var message = Json.Parse(Encoding.UTF8.GetString(data)) as Dictionary<string, object>;
                var action = message["action"] as string;
                lock (Requests) Requests.Add(action);
                Func<string, string> field = key => message.ContainsKey(key) ? message[key] as string : null;
                if (OnRequest != null) OnRequest(message);
                if (Drop != null && Drop(message)) return;
                if (Skip != null && Skip(message)) continue;
                switch (action)
                {
                    case "ls":
                    {
                        var path = field("path") ?? string.Empty;
                        var items = new List<object>();
                        if (path.Length == 0) items.Add(new Dictionary<string, object> { { "n", "C:" }, { "t", 1.0 }, { "s", 1000000.0 }, { "f", 400000.0 } });
                        else if (!Folders.Contains(path.TrimEnd('\\')) && path != "C:\\")
                        {
                            SendBinary(socket, Json.Write(new Dictionary<string, object> { { "path", path }, { "dir", null }, { "reqid", field("reqid") } }));
                            break;
                        }
                        else
                        {
                            var prefix = path.TrimEnd('\\') + "\\";
                            foreach (var folder in Folders.Where(item => item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && item.Substring(prefix.Length).IndexOf('\\') < 0))
                                items.Add(new Dictionary<string, object> { { "n", folder.Substring(prefix.Length) }, { "t", 2.0 }, { "d", "2026-12-01T00:00:00.000Z" } });
                            foreach (var file in Files.Where(item => item.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && item.Key.Substring(prefix.Length).IndexOf('\\') < 0))
                                items.Add(new Dictionary<string, object> { { "n", file.Key.Substring(prefix.Length) }, { "t", 3.0 }, { "s", (double)file.Value.Length }, { "d", "2026-12-02T00:00:00.000Z" } });
                        }
                        SendBinary(socket, Json.Write(new Dictionary<string, object> { { "path", path }, { "dir", items }, { "reqid", field("reqid") } }));
                        break;
                    }
                    case "mkdir": Folders.Add(field("path")); break;
                    case "rm":
                        foreach (var name in ((List<object>)message["delfiles"]).Cast<string>())
                        {
                            Files.Remove(Join(field("path"), name));
                            Folders.Remove(Join(field("path"), name));
                        }
                        break;
                    case "rename":
                    {
                        var from = Join(field("path"), field("oldname"));
                        var to = Join(field("path"), field("newname"));
                        byte[] content;
                        if (Files.TryGetValue(from, out content) && !Files.ContainsKey(to)) { Files.Remove(from); Files[to] = content; }
                        break;
                    }
                    case "copy":
                    case "move":
                        foreach (var name in ((List<object>)message["names"]).Cast<string>())
                        {
                            byte[] content;
                            if (!Files.TryGetValue(Join(field("scpath"), name), out content)) continue;
                            Files[Join(field("dspath"), name)] = CorruptCopy ? content.Select(b => (byte)(b ^ 0x55)).ToArray() : content;
                            if (action == "move" && !KeepSourceOnMove) Files.Remove(Join(field("scpath"), name));
                        }
                        break;
                    case "upload":
                        uploadPath = Join(field("path"), field("name"));
                        uploadId = field("reqid");
                        if (!Folders.Contains(field("path").TrimEnd('\\'))) { SendBinary(socket, "{\"action\":\"uploaderror\",\"reqid\":\"" + uploadId + "\"}"); break; }
                        upload = new MemoryStream();
                        SendBinary(socket, "{\"action\":\"uploadstart\",\"reqid\":\"" + uploadId + "\"}");
                        break;
                    case "uploaddone":
                        if (upload != null)
                        {
                            var content = upload.ToArray();
                            if (CorruptUpload && content.Length > 0) content[0] ^= 0xFF;
                            Files[uploadPath] = content;
                            upload = null;
                            SendBinary(socket, "{\"action\":\"uploaddone\",\"reqid\":\"" + uploadId + "\"}");
                        }
                        break;
                    case "uploadcancel":
                        upload = null;
                        break;
                    case "uploadhash":
                    {
                        byte[] content;
                        var hash = Files.TryGetValue(Join(field("path"), field("name")), out content) ? BitConverter.ToString(SHA384.HashData(content)).Replace("-", string.Empty).ToLowerInvariant() : null;
                        SendBinary(socket, Json.Write(new Dictionary<string, object> { { "action", "uploadhash" }, { "reqid", field("reqid") }, { "hash", hash } }));
                        break;
                    }
                    case "download":
                    {
                        var sub = field("sub");
                        if (sub == "start")
                        {
                            if (DenyOpen || !Files.TryGetValue(field("path"), out download))
                            {
                                SendBinary(socket, "{\"action\":\"download\",\"sub\":\"cancel\",\"id\":\"" + field("id") + "\"}");
                                break;
                            }
                            downloadId = field("id");
                            downloadAt = 0;
                            SendBinary(socket, "{\"action\":\"download\",\"sub\":\"start\",\"id\":\"" + downloadId + "\"}");
                        }
                        else if ((sub == "startack" || sub == "ack") && download != null && field("id") == downloadId)
                        {
                            var count = Math.Min(16380, download.Length - downloadAt);
                            var block = new byte[count + 4];
                            block[0] = 1;
                            if (count < 16380) block[3] = 1;
                            Buffer.BlockCopy(download, downloadAt, block, 4, count);
                            downloadAt += count;
                            if (count < 16380) download = null;
                            SendBinary(socket, block);
                        }
                        break;
                    }
                }
            }
        }
    }

    private static void Files(FakeMesh server)
    {
        var tunnels = new List<Dictionary<string, object>>();
        var agent = new FakeFiles();
        server.Scenario = Control(tunnels);
        server.Relay = agent.Serve;
        var none = CancellationToken.None;
        var temp = Path.Combine(Path.GetTempPath(), "mesh-tunnel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string problem, fingerprint;
            var tunnel = MeshFileTunnel.Open(Account(server), Device, out problem, out fingerprint);
            Expect("ファイルの口: 開く", tunnel != null, problem);
            if (tunnel == null) return;
            using (tunnel)
            {
                lock (tunnels) Expect("ファイルの口: 口の番号は 5", (tunnels.Last()["value"] as string).Contains("?p=5&"), tunnels.Last()["value"] as string);
                var drives = MeshFileTunnel.List(tunnel, string.Empty, none, out problem);
                Expect("ファイルの口: ドライブの一覧", drives != null && drives.Count == 1 && drives[0].Kind == 1 && drives[0].Name == "C:" && drives[0].Free == 400000, problem);
                Expect("ファイルの口: 無いフォルダは読めない", MeshFileTunnel.List(tunnel, "C:\\Nope", none, out problem) == null && problem != null, problem);

                // 送る: 頭が { や 0 の塊も、そのまま届く（エージェントが頼みと取り違えない）
                var content = new byte[200000];
                new Random(3).NextBytes(content);
                content[0] = (byte)'{';
                content[65000] = 0;
                content[130000] = (byte)'{';
                var local = Path.Combine(temp, "send.bin");
                File.WriteAllBytes(local, content);
                long progress = 0;
                Expect("ファイルの口: 送る", MeshFileTunnel.Upload(tunnel, local, "C:\\Data", "send.bin", none, done => progress = done, out problem), problem);
                Expect("ファイルの口: 届いた中身が同じ", agent.Files.ContainsKey("C:\\Data\\send.bin") && agent.Files["C:\\Data\\send.bin"].SequenceEqual(content) && progress == content.Length, "progress " + progress);
                string localHash;
                using (var stream = File.OpenRead(local)) localHash = MeshFileTunnel.Sha384(stream);
                Expect("ファイルの口: 端末のハッシュが同じ", MeshFileTunnel.Hash(tunnel, "C:\\Data", "send.bin", none, out problem) == localHash, problem);
                Expect("ファイルの口: 無いファイルのハッシュは計れない", MeshFileTunnel.Hash(tunnel, "C:\\Data", "nope.bin", none, out problem) == null && problem != null);
                Expect("ファイルの口: 無いフォルダには送れない", !MeshFileTunnel.Upload(tunnel, local, "C:\\Nope", "x.bin", none, null, out problem) && problem.Contains("作れなかった"), problem);

                var listed = MeshFileTunnel.List(tunnel, "C:\\Data", none, out problem);
                Expect("ファイルの口: フォルダの一覧（大きさ）", listed != null && listed.Count == 1 && listed[0].Kind == 3 && listed[0].Size == content.Length && listed[0].Date.StartsWith("2026-12-02", StringComparison.Ordinal), problem);
                Expect("ファイルの口: 名前で探す（Windows は大文字と小文字を区別しない）", MeshFileTunnel.Find(tunnel, "C:\\Data", "SEND.BIN", true, none, out problem) != null && MeshFileTunnel.Find(tunnel, "C:\\Data", "SEND.BIN", false, none, out problem) == null);

                // 受け取る
                var back = Path.Combine(temp, "back.bin");
                long length;
                Expect("ファイルの口: 受け取る", MeshFileTunnel.Download(tunnel, "C:\\Data\\send.bin", back, none, null, out length, out problem) && length == content.Length, problem);
                Expect("ファイルの口: 受け取った中身が同じ", File.ReadAllBytes(back).SequenceEqual(content));
                Expect("ファイルの口: 無いファイルは受け取れない", !MeshFileTunnel.Download(tunnel, "C:\\Data\\nope.bin", Path.Combine(temp, "nope.bin"), none, null, out length, out problem) && problem.Contains("開けなかった"), problem);
                Expect("ファイルの口: 受け取る先がもうあれば上書きしない", Throws(() => MeshFileTunnel.Download(tunnel, "C:\\Data\\send.bin", back, none, null, out length, out problem)));

                // 16380 バイトちょうどの倍数（終わりの塊が空）と、空のファイル
                agent.Files["C:\\Data\\even.bin"] = new byte[16380 * 2];
                agent.Files["C:\\Data\\empty.bin"] = new byte[0];
                Expect("ファイルの口: 塊ちょうどの大きさ", MeshFileTunnel.Download(tunnel, "C:\\Data\\even.bin", Path.Combine(temp, "even.bin"), none, null, out length, out problem) && length == 16380 * 2, problem);
                Expect("ファイルの口: 空のファイル", MeshFileTunnel.Download(tunnel, "C:\\Data\\empty.bin", Path.Combine(temp, "empty.bin"), none, null, out length, out problem) && length == 0, problem);
                var emptyLocal = Path.Combine(temp, "empty-send.bin");
                File.WriteAllBytes(emptyLocal, new byte[0]);
                Expect("ファイルの口: 空のファイルを送る", MeshFileTunnel.Upload(tunnel, emptyLocal, "C:\\Data", "empty2.bin", none, null, out problem) && agent.Files["C:\\Data\\empty2.bin"].Length == 0, problem);

                // 答えの無い頼みは、送ったあとの一覧で確かめられる
                MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "mkdir" }, { "reqid", "x" }, { "path", "C:\\Data\\sub" } });
                var made = MeshFileTunnel.Find(tunnel, "C:\\Data", "sub", true, none, out problem);
                Expect("ファイルの口: フォルダを作って一覧で確かめる", made != null && made.Kind == 2);
                MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rename" }, { "reqid", "x" }, { "path", "C:\\Data" }, { "oldname", "send.bin" }, { "newname", "renamed.bin" } });
                Expect("ファイルの口: 名前を変えて一覧で確かめる", MeshFileTunnel.Find(tunnel, "C:\\Data", "renamed.bin", true, none, out problem) != null && MeshFileTunnel.Find(tunnel, "C:\\Data", "send.bin", true, none, out problem) == null);
                MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rm" }, { "reqid", "x" }, { "path", "C:\\Data" }, { "delfiles", new List<object> { "renamed.bin" } }, { "rec", false } });
                Expect("ファイルの口: 消して一覧で確かめる", MeshFileTunnel.Find(tunnel, "C:\\Data", "renamed.bin", true, none, out problem) == null && problem == null);

                // 途中でやめる
                agent.Files["C:\\Data\\big.bin"] = new byte[16380 * 400];
                var cancel = new CancellationTokenSource();
                var stopAt = Path.Combine(temp, "stopped.bin");
                var stopped = MeshFileTunnel.Download(tunnel, "C:\\Data\\big.bin", stopAt, cancel.Token, done => { if (done > 16380 * 20) cancel.Cancel(); }, out length, out problem);
                Expect("ファイルの口: 受け取りを途中でやめる", !stopped && length < 16380 * 400 && problem == "やめた", problem + " " + length);
            }
            // 届いたものが違えば、ハッシュで分かる
            agent.CorruptUpload = true;
            var again = MeshFileTunnel.Open(Account(server), Device, out problem, out fingerprint);
            using (again)
            {
                var local = Path.Combine(temp, "send.bin");
                string localHash;
                using (var stream = File.OpenRead(local)) localHash = MeshFileTunnel.Sha384(stream);
                MeshFileTunnel.Upload(again, local, "C:\\Data", "bad.bin", none, null, out problem);
                var remote = MeshFileTunnel.Hash(again, "C:\\Data", "bad.bin", none, out problem);
                Expect("ファイルの口: 届いた中身が違えばハッシュが合わない", remote != null && remote != localHash);
            }
            // エージェントが答えないときは時間切れ（開けないファイルで黙る版がある）
            MeshFileTunnel.AnswerWait = TimeSpan.FromSeconds(1);
            server.Relay = (socket, query) =>
            {
                Program.Send(socket, "c");
                byte[] data;
                bool text;
                while (ReceiveRaw(socket, out data, out text)) { }
            };
            var silent = MeshFileTunnel.Open(Account(server), Device, out problem, out fingerprint);
            using (silent)
            {
                long length;
                Expect("ファイルの口: 答えが無ければ時間切れ（一覧）", MeshFileTunnel.List(silent, "C:\\Data", none, out problem) == null && problem.Contains("秒のうちに"), problem);
            }
            var silent2 = MeshFileTunnel.Open(Account(server), Device, out problem, out fingerprint);
            using (silent2)
            {
                long length;
                Expect("ファイルの口: 答えが無ければ時間切れ（受け取る）", !MeshFileTunnel.Download(silent2, "C:\\Data\\x", Path.Combine(temp, "silent.bin"), none, null, out length, out problem) && problem.Contains("開けなかったらしい"), problem);
                Expect("ファイルの口: 受け取れなかったときは、このパソコンに置かない", !File.Exists(Path.Combine(temp, "silent.bin")));
            }
            MeshFileTunnel.AnswerWait = TimeSpan.FromSeconds(45);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception) { }
        }
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// ファイルの口の、端末を変える操作を、失敗する偽の端末で動かす（2026-12-15 のレビュー: 上書きで名前を変えられないと前のファイルも新しいファイルも消えた・
    /// 一覧を読んでいる間に止められても消す頼みを送った・一覧を読めなかったのを「無い」と同じに扱って、置けていない・移っていないのに「できた」と答えた）。
    /// </summary>
    private static void FileOps(FakeMesh server)
    {
        var tunnels = new List<Dictionary<string, object>>();
        server.Scenario = Control(tunnels);
        var none = CancellationToken.None;
        var temp = Path.Combine(Path.GetTempPath(), "mesh-ops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var local = Path.Combine(temp, "new.txt");
        File.WriteAllText(local, "NEW");
        var old = Encoding.ASCII.GetBytes("OLD");
        var fresh = Encoding.ASCII.GetBytes("NEW");
        const string place = "C:\\Data\\a.txt";
        MeshFileTunnel.AnswerWait = TimeSpan.FromSeconds(1);
        Func<Dictionary<string, object>, string, string> text = (message, key) => message.ContainsKey(key) ? message[key] as string : null;
        Func<Dictionary<string, object>, string, bool> renameFrom = (message, ending) => text(message, "action") == "rename" && (text(message, "oldname") ?? string.Empty).EndsWith(ending, StringComparison.Ordinal);
        Func<Dictionary<string, object>, string, bool> renameTo = (message, ending) => text(message, "action") == "rename" && (text(message, "newname") ?? string.Empty).EndsWith(ending, StringComparison.Ordinal);
        // 1 つの場面: 新しい偽の端末（a.txt = OLD）につなぎ、頼みを動かす
        Func<Action<FakeFiles>, Func<MeshTunnel, FakeFiles, string>, FakeFiles> scene = (prepare, act) =>
        {
            var agent = new FakeFiles();
            agent.Folders.Add("C:\\Other");
            agent.Files[place] = old;
            if (prepare != null) prepare(agent);
            server.Relay = agent.Serve;
            string problem, fingerprint;
            var tunnel = MeshFileTunnel.Open(Account(server), Device, out problem, out fingerprint);
            if (tunnel == null) { Expect("ファイルの決まり: 開く", false, problem); return agent; }
            using (tunnel) _answer = act(tunnel, agent);
            Thread.Sleep(100);
            return agent;
        };
        Func<FakeFiles, string> names = agent => string.Join(",", agent.Files.Keys.OrderBy(key => key).Select(key => key.Substring(key.LastIndexOf('\\') + 1) + "=" + Encoding.ASCII.GetString(agent.Files[key])));
        Func<FakeFiles, string, string> backupOf = (agent, content) => agent.Files.Where(pair => pair.Key.EndsWith(".old", StringComparison.Ordinal) && Encoding.ASCII.GetString(pair.Value) == content).Select(pair => pair.Key.Substring(pair.Key.LastIndexOf('\\') + 1)).FirstOrDefault();
        Func<MeshTunnel, Func<bool>, bool> put = (tunnel, allowed) =>
        {
            string result;
            var ok = MeshFileOps.Put(tunnel, true, local, "C:\\Data", "a.txt", true, allowed, none, null, null, out result);
            _answer = result;
            return ok;
        };
        try
        {
            var done = false;
            var a = scene(null, (tunnel, agent) => { done = put(tunnel, null); return _answer; });
            Expect("上書き: 置き換える（退かした写しも書きかけも残らない）", done && names(a) == "a.txt=NEW" && _answer.Contains("置いたものの中身は同じ"), names(a) + " / " + _answer);

            a = scene(agent => agent.Skip = message => renameFrom(message, ".part"), (tunnel, agent) => { done = put(tunnel, null); return _answer; });
            Expect("上書き: 置く所の名前に変えられなければ、前のファイルを元に戻す（消えない）", !done && names(a) == "a.txt=OLD" && _answer.Contains("元の名前に戻した") && _answer.Contains("置いていない"), names(a) + " / " + _answer);

            a = scene(agent => agent.Skip = message => renameTo(message, ".old"), (tunnel, agent) => { done = put(tunnel, null); return _answer; });
            Expect("上書き: 前のファイルを退かせなければ、そのままにしてやめる", !done && names(a) == "a.txt=OLD" && _answer.Contains("前のファイルはそのまま"), names(a) + " / " + _answer);

            a = scene(agent => agent.Skip = message => renameFrom(message, ".part") || renameFrom(message, ".old"), (tunnel, agent) => { done = put(tunnel, null); return _answer; });
            Expect("上書き: 元に戻せなければ、退かした写しを残して、その名前を答える", !done && backupOf(a, "OLD") != null && _answer.Contains(backupOf(a, "OLD") ?? "?") && !a.Files.ContainsKey(place), names(a) + " / " + _answer);

            a = scene(agent => agent.Drop = message => renameFrom(message, ".part"), (tunnel, agent) => { done = put(tunnel, null); return _answer; });
            Expect("上書き: 置く直前につながりが切れても、前のファイルは写しに残り、その名前を答える", !done && backupOf(a, "OLD") != null && _answer.Contains(backupOf(a, "OLD") ?? "?") && !_answer.Contains("置いた（"), names(a) + " / " + _answer);

            // 同じ大きさで中身が違う: 名前を変える頼みが全部効かず、そのあとの一覧も届かない → できたと言わない
            var renames = 0;
            a = scene(agent => agent.Skip = message =>
            {
                if (text(message, "action") == "rename") { renames++; return true; }
                return renames > 0 && text(message, "action") == "ls";
            }, (tunnel, agent) => { done = put(tunnel, null); return _answer; });
            Expect("上書き: 確かめられなければ、置いたと答えない（端末は前のまま）", !done && names(a).StartsWith("a.txt=OLD", StringComparison.Ordinal) && !_answer.Contains("置いた（") && _answer.Contains("確かめられなかった"), names(a) + " / " + _answer);

            // 置く所の名前に、ほかのものが同じ大きさの違う中身を置いた → 中身を確かめて、置いたと答えない
            a = scene(agent => agent.OnRequest = message => { if (renameFrom(message, ".part")) agent.Files[place] = Encoding.ASCII.GetBytes("XYZ"); }, (tunnel, agent) => { done = put(tunnel, null); return _answer; });
            Expect("上書き: 置く所のファイルの中身が違えば、置いたと答えない（前のファイルは写しに残る）", !done && _answer.Contains("中身が、送ったファイルと違う") && backupOf(a, "OLD") != null, names(a) + " / " + _answer);

            // 送っている間に許しが切れた: 置かない・退かさない・片付けの頼みも送らない
            var allowed = true;
            a = scene(agent => agent.OnRequest = message => { if (text(message, "action") == "uploaddone") allowed = false; }, (tunnel, agent) => { done = put(tunnel, () => allowed); return _answer; });
            lock (a.Requests) Expect("上書き: 送り終える前に許しが切れたら、名前を変える・消す頼みを送らない", !done && a.Files[place].SequenceEqual(old) && !a.Requests.Contains("rename") && !a.Requests.Contains("rm") && _answer.Contains("前のファイルはそのまま"), string.Join(",", a.Requests) + " / " + _answer);

            // 一覧を読んでいる間に許しが切れた: 端末を変える頼みを送らない
            foreach (var action in new[] { "rm", "mkdir", "rename", "copy", "move" })
            {
                allowed = true;
                var path = action == "mkdir" ? "C:\\Data\\made" : place;
                var name = action == "mkdir" ? "made" : "a.txt";
                var second = action == "rename" ? "b.txt" : action == "copy" || action == "move" ? "C:\\Other" : string.Empty;
                a = scene(agent => agent.OnRequest = message => { if (text(message, "action") == "ls") allowed = false; }, (tunnel, agent) =>
                {
                    string result;
                    done = MeshFileOps.Quick(tunnel, true, action, path, "C:\\Data", name, second, false, () => allowed, none, out result);
                    return result;
                });
                lock (a.Requests) Expect("止めたあと: 一覧を読んでいる間に許しが切れたら、" + action + " を送らない", !done && !a.Requests.Contains(action) && names(a) == "a.txt=OLD" && !a.Folders.Contains("C:\\Data\\made") && _answer.Contains("送らなかった"), string.Join(",", a.Requests) + " / " + _answer);
            }
            // 許していれば、どれもできる
            foreach (var action in new[] { "rm", "mkdir", "rename", "copy", "move" })
            {
                var path = action == "mkdir" ? "C:\\Data\\made" : place;
                var name = action == "mkdir" ? "made" : "a.txt";
                var second = action == "rename" ? "b.txt" : action == "copy" || action == "move" ? "C:\\Other" : string.Empty;
                a = scene(null, (tunnel, agent) =>
                {
                    string result;
                    done = MeshFileOps.Quick(tunnel, true, action, path, "C:\\Data", name, second, false, () => true, none, out result);
                    return result;
                });
                var expected = action == "rm" ? string.Empty : action == "mkdir" ? "a.txt=OLD" : action == "rename" ? "b.txt=OLD" : action == "copy" ? "a.txt=OLD,a.txt=OLD" : "a.txt=OLD";
                Expect("ファイルの決まり: " + action + " ができる", done && names(a) == expected && (action != "mkdir" || a.Folders.Contains("C:\\Data\\made")) && (action != "move" || a.Files.ContainsKey("C:\\Other\\a.txt")), names(a) + " / " + _answer);
            }
            Func<Action<FakeFiles>, string, bool> move = (prepare, action) =>
            {
                var ok = false;
                _agent = scene(prepare, (tunnel, agent) =>
                {
                    string result;
                    ok = MeshFileOps.Quick(tunnel, true, action, place, "C:\\Data", "a.txt", "C:\\Other", false, () => true, none, out result);
                    return result;
                });
                return ok;
            };
            Expect("移す: 元が残っていれば、移したと答えない", !move(agent => agent.KeepSourceOnMove = true, "move") && _answer.Contains("元がまだ残っている"), _answer);
            var moved = false;
            Expect("移す: 移したあとで元のフォルダの一覧が届かなければ、移したと答えない", !move(agent =>
            {
                agent.KeepSourceOnMove = true;
                agent.Skip = message =>
                {
                    if (text(message, "action") == "move") { moved = true; return false; }
                    return moved && text(message, "action") == "ls" && text(message, "path") == "C:\\Data";
                };
            }, "move") && _answer.Contains("確かめられなかった"), _answer);
            Expect("写す: 先のものの中身が違えば（大きさが同じでも）、写したと答えない", !move(agent => agent.CorruptCopy = true, "copy") && _answer.Contains("中身が元と違う"), _answer);
            var sent = false;
            Expect("消す: 消したあとの一覧が届かなければ、消したと答えない", !scene(agent => agent.Skip = message =>
            {
                if (text(message, "action") == "rm") { sent = true; return false; }
                return sent && text(message, "action") == "ls";
            }, (tunnel, agent) =>
            {
                string result;
                done = MeshFileOps.Quick(tunnel, true, "rm", place, "C:\\Data", "a.txt", string.Empty, false, () => true, none, out result);
                return result;
            }).Files.ContainsKey(place) && !done && _answer.Contains("確かめられなかった"), _answer);
        }
        finally
        {
            MeshFileTunnel.AnswerWait = TimeSpan.FromSeconds(45);
            try { Directory.Delete(temp, true); } catch (Exception) { }
        }

        // 選ぶたびに別の写し: 外して選び直しても、前の操作の許しは戻らない
        var picked = new MeshDevice { Id = "node//abc", Name = "pc-01", Windows = true, Online = true };
        var first = picked.Selected();
        var second2 = picked.Selected();
        var grants = new List<MeshDevice> { first };
        Func<MeshDevice, bool> allowedNow = device => grants.Contains(device);
        grants = new List<MeshDevice>();            // 外す
        grants = new List<MeshDevice> { second2 };  // すぐ選び直す
        Expect("許し: 外して選び直しても、前に始まった操作の許しは戻らない", !allowedNow(first) && allowedNow(second2) && !ReferenceEquals(first, second2) && MeshClient.SameDevice(MeshClient.Shown(first.Name, first.Id), second2));
    }

    private static string _answer;
    private static FakeFiles _agent;

    private static void PowerAndInfo(FakeMesh server)
    {
        var seen = new List<Dictionary<string, object>>();
        string wakeResult = "ok";
        server.Scenario = (socket, auth) =>
        {
            while (true)
            {
                string text;
                try { text = Program.Receive(socket); } catch (Exception) { return; }
                if (text == null) return;
                var message = Json.Parse(text) as Dictionary<string, object>;
                lock (seen) seen.Add(message);
                var action = message["action"] as string;
                if (action == "poweraction") Program.Send(socket, Json.Write(new Dictionary<string, object> { { "action", "poweraction" }, { "responseid", message["responseid"] }, { "result", "ok" } }));
                else if (action == "wakedevices") Program.Send(socket, Json.Write(new Dictionary<string, object> { { "action", "wakedevices" }, { "responseid", message["responseid"] }, { "result", wakeResult } }));
                else if (action == "getsysinfo") Program.Send(socket, "{\"action\":\"getsysinfo\",\"nodeid\":\"node//abc\",\"hardware\":{\"identifiers\":{\"board_name\":\"X1\"}}}");
                else if (action == "getnetworkinfo") Program.Send(socket, "{\"action\":\"getnetworkinfo\",\"nodeid\":\"node//abc\",\"netif2\":{\"eth0\":[{\"address\":\"192.168.1.5\",\"mac\":\"00:11:22:33:44:55\"}]}}");
                else if (action == "lastconnect") Program.Send(socket, "{\"action\":\"lastconnect\",\"nodeid\":\"node//abc\",\"time\":1765756800000,\"addr\":\"203.0.113.9:5555\"}");
            }
        };
        string fingerprint, problem;
        Expect("電源: 再起動を頼む", MeshClient.Power(Account(server), Device, "reset", out fingerprint) == null);
        lock (seen) Expect("電源: 再起動の頼みの形", seen.Any(message => message["action"] as string == "poweraction" && (double)message["actiontype"] == 3 && ((List<object>)message["nodeids"])[0] as string == "node//abc"));
        Expect("電源: スリープ・切る", MeshClient.Power(Account(server), Device, "sleep", out fingerprint) == null && MeshClient.Power(Account(server), Device, "off", out fingerprint) == null);
        lock (seen) Expect("電源: スリープは 4・切るは 2", seen.Any(message => message["action"] as string == "poweraction" && (double)message["actiontype"] == 4) && seen.Any(message => message["action"] as string == "poweraction" && (double)message["actiontype"] == 2));
        Expect("電源: 起こす", MeshClient.Power(Account(server), Device, "wake", out fingerprint) == null);
        // 本物の MeshCentral の答え（2026-12-15 に試しの端末で見た形）: 合図を送った台数を言う。断りではない
        wakeResult = "Used 39 device[s] to send wake packets";
        var used = MeshClient.Power(Account(server), Device, "wake", out fingerprint);
        Expect("電源: 「何台から合図を送った」は、受けたとみなす", used == null, used);
        wakeResult = "Used 3 device(s) to send wake packets";
        used = MeshClient.Power(Account(server), Device, "wake", out fingerprint);
        Expect("電源: 「何台から合図を送った」（丸かっこの形）", used == null, used);
        wakeResult = "Used 0 device(s) to send wake packets";
        used = MeshClient.Power(Account(server), Device, "wake", out fingerprint);
        Expect("電源: 合図を送れる端末が 0 台なら、送れなかったと返す", used != null && used.Contains("0 台"), used);
        wakeResult = "No known MAC addresses for this device";
        var refused = MeshClient.Power(Account(server), Device, "wake", out fingerprint);
        Expect("電源: 起こせないわけを返す", refused != null && refused.Contains("No known MAC"), refused);
        Expect("電源: 知らない操作を断る", MeshClient.Power(Account(server), Device, "explode", out fingerprint) != null);
        var before = seen.Count;
        var held = MeshClient.Power(Account(server), Device, "off", out fingerprint, () => false);
        Thread.Sleep(200);
        lock (seen) Expect("電源: つないでいる間に許しが無くなったら送らない", held != null && seen.Count == before, held);

        var info = MeshClient.Info(Account(server), Device, out problem, out fingerprint);
        Expect("情報: 3 つとも読む", info != null && info.Count == 3 && info.ContainsKey("getsysinfo") && info.ContainsKey("getnetworkinfo") && info.ContainsKey("lastconnect"), problem);
    }
}
