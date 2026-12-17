using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuri.Remote;
using TsuzuriMcp;

// MeshCentral の端末（Tsuzuri/Remote/MeshClient.cs。2026-12-10）の確かめ。
// 本体の MeshClient をそのままコンパイルし、偽の MeshCentral（control.ashx の WebSocket を、MeshCentral 1.x と同じ形で答える）につないで動かす。
// 偽のサーバーの答えの形は、MeshCentral の meshuser.js（runcommands・nodes・meshes）・meshagent.js（エージェントの答えの中継）・agents/meshcore.js（runcommands の reply）に合わせた。
internal static class Program
{
    private static int _failed;

    private static int Main()
    {
        Urls();
        using (var plain = new FakeMesh(null))
        {
            Login(plain);
            Devices(plain);
            Run(plain);
        }
        Certificates();
        Ledger();
        CommandLog();
        SameName();
        Filter();
        MeshFilesCheck.Run(Expect);
        TunnelCheck.Run(Expect);
        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG: " + _failed);
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>同じ名前の端末を見分ける（2026-12-10 のレビュー: 名前だけで照らし合わせ、同じ名前の別の端末に選び直されると、前の端末のつもりのコマンドが届いた）。</summary>
    private static void SameName()
    {
        var first = new MeshDevice { Id = "node//aaaa", Name = "受付の PC", Windows = true };
        var second = new MeshDevice { Id = "node//bbbb", Name = "受付の PC", Windows = true };
        var shownFirst = MeshClient.Shown(first.Name, first.Id);
        Expect("同じ名前: 端末ごとに印が違い、いつも同じ", shownFirst != MeshClient.Shown(second.Name, second.Id) && shownFirst == MeshClient.Shown(first.Name, first.Id) && System.Text.RegularExpressions.Regex.IsMatch(shownFirst, "^受付の PC #[0-9a-f]{6}$"), shownFirst);
        Expect("同じ名前: 前の端末の呼び名では、同じ名前の別の端末に送らない", MeshClient.SameDevice(shownFirst, first) && !MeshClient.SameDevice(shownFirst, second));
        Expect("同じ名前: 名前だけ（印を落とした）では送らない", !MeshClient.SameDevice("受付の PC", first));
        var blank = new MeshDevice { Id = "node//dddd", Name = "" };
        Expect("同じ名前: 名前の無い端末も、印で通す", MeshClient.SameDevice(MeshClient.Shown(blank.Name, blank.Id), blank) && MeshClient.SameDevice(MeshClient.Mark(blank.Id), blank), MeshClient.Shown(blank.Name, blank.Id));
        var odd = new MeshDevice { Id = "node//cccc", Name = "倉庫（2）" };
        Expect("同じ名前: 括弧を替えた形でも、元の名前でも、印があれば通す", MeshClient.SameDevice(MeshClient.Shown(odd.Name, odd.Id), odd) && MeshClient.SameDevice("倉庫（2） " + MeshClient.Mark(odd.Id), odd) && !MeshClient.SameDevice(null, odd));
    }

    /// <summary>「端末を選ぶ」の絞り込み（2026-12-15。端末が多いので、打った字で絞る）。</summary>
    private static void Filter()
    {
        var device = new MeshDevice { Id = "node//eeee", Name = "Uketsuke-PC01", Group = "本社 ２階", Os = "Windows 11 Pro", Online = true, Windows = true };
        var away = new MeshDevice { Id = "node//ffff", Name = "ソウコ", Online = false };
        Expect("絞り込み: 空・空白だけなら全部合う", device.Matches("") && device.Matches(null) && device.Matches("  \u3000 "));
        Expect("絞り込み: 名前の途中", device.Matches("tsuke"));
        Expect("絞り込み: 大文字と小文字を区別しない", device.Matches("uketsuke-pc"));
        Expect("絞り込み: 全角と半角を区別しない", device.Matches("ＰＣ０１") && device.Matches("2階"));
        Expect("絞り込み: グループ・OS でも合う", device.Matches("本社") && device.Matches("windows 11"));
        Expect("絞り込み: 空白で区切った語は全部を含むものだけ", device.Matches("本社 pc01") && device.Matches("pc01\u3000本社") && !device.Matches("本社 pc02"));
        Expect("絞り込み: 無い字は合わない", !device.Matches("souko"));
        Expect("絞り込み: ひらがなとカタカナを区別しない", away.Matches("そうこ"));
        Expect("絞り込み: つながっていない端末を「つながっていない」で探せる", away.Matches("つながっていない") && !device.Matches("つながっていない"));
        Expect("絞り込み: OS が分からない端末は Windows かどうかで合う", away.Matches("Windows 以外") && new MeshDevice { Id = "node//gggg", Name = "x", Windows = true }.Matches("windows"));
    }

    internal static void Expect(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (detail != null ? "（" + detail + "）" : string.Empty));
        if (!ok) _failed++;
    }

    private static void Urls()
    {
        var cases = new (string Url, string Expected)[]
        {
            ("mesh.example.com", "wss://mesh.example.com/control.ashx"),
            ("https://mesh.example.com", "wss://mesh.example.com/control.ashx"),
            ("https://mesh.example.com/", "wss://mesh.example.com/control.ashx"),
            ("https://mesh.example.com:4430", "wss://mesh.example.com:4430/control.ashx"),
            ("https://mesh.example.com/mysite/", "wss://mesh.example.com/mysite/control.ashx"),
            ("https://mesh.example.com/mysite", "wss://mesh.example.com/mysite/control.ashx"),
            ("wss://mesh.example.com/control.ashx", "wss://mesh.example.com/control.ashx"),
            ("  https://mesh.example.com:443/  ", "wss://mesh.example.com/control.ashx"),
            ("http://127.0.0.1:8080", "ws://127.0.0.1:8080/control.ashx"),
            ("http://localhost/", "ws://localhost/control.ashx"),
        };
        foreach (var item in cases)
        {
            string problem;
            var uri = MeshClient.ControlUri(item.Url, out problem);
            Expect("場所: 「" + item.Url + "」→ " + item.Expected, uri != null && uri.AbsoluteUri == item.Expected, uri != null ? uri.AbsoluteUri : problem);
        }
        foreach (var bad in new[] { "", "   ", "http://mesh.example.com", "ws://mesh.example.com/control.ashx", "ftp://mesh.example.com", "https://" })
        {
            string problem;
            var uri = MeshClient.ControlUri(bad, out problem);
            Expect("場所: 「" + bad + "」は断る（http は自分の PC だけ）", uri == null && problem != null, uri != null ? uri.AbsoluteUri : problem);
        }
    }

    private static MeshAccount Account(FakeMesh server, string password = "secret")
    {
        return new MeshAccount { Url = server.Url, User = "~t:tokenuser", Password = password };
    }

    private static void Login(FakeMesh server)
    {
        server.Scenario = (socket, auth) => { };
        string problem, fingerprint;
        MeshClient.Devices(Account(server), out problem, out fingerprint);
        Expect("ログイン: x-meshauth は Base64(ユーザー),Base64(パスワード)（meshctrl と同じ）", server.LastAuth == B64("~t:tokenuser") + "," + B64("secret"), server.LastAuth);

        var wrong = MeshClient.Devices(Account(server, "wrong"), out problem, out fingerprint);
        Expect("ログイン: パスワードが違えば、サーバーの close（noauth）のわけを返す", wrong == null && problem != null && problem.Contains("ログインできなかった"), problem);

        server.Scenario = (socket, auth) => Send(socket, "{\"action\":\"close\",\"cause\":\"noauth\",\"msg\":\"tokenrequired\"}");
        wrong = MeshClient.Devices(Account(server), out problem, out fingerprint);
        Expect("ログイン: 2 段階の認証を求められたら、ログイントークンを使うよう言う", wrong == null && problem != null && problem.Contains("ログイントークン"), problem);

        var empty = new MeshAccount { Url = server.Url, User = "u", Password = string.Empty };
        wrong = MeshClient.Devices(empty, out problem, out fingerprint);
        Expect("ログイン: パスワードが空なら、つながずに断る", wrong == null && problem != null && problem.Contains("空"), problem);

        var stopped = new MeshAccount { Url = "http://127.0.0.1:1", User = "u", Password = "p" };
        wrong = MeshClient.Devices(stopped, out problem, out fingerprint);
        Expect("ログイン: サーバーが動いていなければ、つなげなかったと言う（証明書の話にしない）", wrong == null && problem != null && problem.Contains("つなげませんでした") && fingerprint == null, problem);
    }

    private static void Devices(FakeMesh server)
    {
        var received = new List<string>();
        server.Scenario = (socket, auth) =>
        {
            // MeshCentral は、つないだらすぐ serverinfo・userinfo を送ってくる（頼みとは関係ない）
            Send(socket, "{\"action\":\"serverinfo\",\"serverinfo\":{\"domain\":\"\"}}");
            Send(socket, "{\"action\":\"userinfo\",\"userinfo\":{\"name\":\"tokenuser\"}}");
            for (var i = 0; i < 2; i++)
            {
                var message = Receive(socket);
                lock (received) received.Add(message);
                var parsed = (Dictionary<string, object>)Json.Parse(message);
                if ((string)parsed["action"] == "meshes")
                    Send(socket, "{\"action\":\"meshes\",\"meshes\":[{\"_id\":\"mesh//g1\",\"name\":\"事務所\"},{\"_id\":\"mesh//g2\",\"name\":\"Servers\"}],\"responseid\":\"" + parsed["responseid"] + "\"}");
                else
                    Send(socket, "{\"action\":\"nodes\",\"responseid\":\"" + parsed["responseid"] + "\",\"nodes\":{" +
                                 "\"mesh//g1\":[{\"_id\":\"node//b\",\"name\":\"受付の PC\",\"conn\":0,\"agent\":{\"id\":4},\"osdesc\":\"Windows 11 Pro\"}," +
                                 "{\"_id\":\"node//a\",\"name\":\"経理の PC\",\"conn\":1,\"agent\":{\"id\":3},\"osdesc\":\"Windows 10 Pro\"}]," +
                                 "\"mesh//g2\":[{\"_id\":\"node//c\",\"name\":\"web01\",\"conn\":5,\"agent\":{\"id\":6},\"osdesc\":\"Ubuntu 24.04\"}," +
                                 "{\"_id\":\"node//d\",\"name\":\"mac\",\"conn\":1,\"agent\":{\"id\":16}}]}}");
            }
        };
        string problem, fingerprint;
        var list = MeshClient.Devices(Account(server), out problem, out fingerprint);
        Expect("一覧: 4 台読める", list != null && list.Count == 4, problem ?? (list != null ? list.Count.ToString() : null));
        if (list == null || list.Count != 4) return;
        Expect("一覧: 頼みは meshes と nodes（meshctrl の listdevices と同じ）", received.Any(m => m.Contains("\"action\":\"meshes\"")) && received.Any(m => m.Contains("\"action\":\"nodes\"")), string.Join(" ", received));
        Expect("一覧: つながっているものが先、グループ・名前の順", string.Join(",", list.Select(d => d.Name)) == "mac,web01,経理の PC,受付の PC", string.Join(",", list.Select(d => d.Name)));
        var accounting = list.First(d => d.Id == "node//a");
        Expect("一覧: グループの名前・OS・つながり・Windows（エージェントの番号 3）", accounting.Group == "事務所" && accounting.Os == "Windows 10 Pro" && accounting.Online && accounting.Windows);
        var reception = list.First(d => d.Id == "node//b");
        Expect("一覧: conn が 0 ならつながっていない・エージェント 4 は Windows", !reception.Online && reception.Windows);
        var web = list.First(d => d.Id == "node//c");
        Expect("一覧: conn の 1 の位があればつながっている（5 = エージェント＋Intel AMT）・エージェント 6 は Windows でない", web.Online && !web.Windows && web.Group == "Servers");
        Expect("一覧: OS の説明が無ければ空", list.First(d => d.Id == "node//d").Os == string.Empty);
        Expect("一覧: 呼び名は「名前（グループ）」", accounting.Label == "経理の PC（事務所）", accounting.Label);

        server.Scenario = (socket, auth) =>
        {
            Receive(socket);
            var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
            Send(socket, "{\"action\":\"nodes\",\"responseid\":\"" + message["responseid"] + "\",\"result\":\"Invalid domain\"}");
        };
        list = MeshClient.Devices(Account(server), out problem, out fingerprint);
        Expect("一覧: サーバーが一覧の代わりにわけを返したら、そのわけを言う", list == null && problem != null && problem.Contains("Invalid domain"), problem);
    }

    private static readonly MeshDevice Windows = new MeshDevice { Id = "node//a", Name = "経理の PC", Group = "事務所", Online = true, Windows = true };

    private static void Run(FakeMesh server)
    {
        // 済む: エージェントの答えは {action:'msg', type:'runcommands', result, responseid}（meshcore.js）。関係ない知らせと、ほかの頼みの答えは飛ばす
        string sent = null;
        server.Scenario = (socket, auth) =>
        {
            Send(socket, "{\"action\":\"serverinfo\",\"serverinfo\":{}}");
            sent = Receive(socket);
            var message = (Dictionary<string, object>)Json.Parse(sent);
            Send(socket, "{\"action\":\"msg\",\"type\":\"runcommands\",\"result\":\"ほかの頼みの答え\",\"responseid\":\"meshctrl\"}");
            Send(socket, "{\"action\":\"event\",\"event\":{\"action\":\"runcommands\"}}");
            Send(socket, "{\"action\":\"msg\",\"type\":\"runcommands\",\"result\":\"日本語の出力\\r\\n2 行目\\r\\n\",\"responseid\":\"" + message["responseid"] + "\"}");
        };
        string problem, fingerprint;
        var run = MeshClient.Start(Account(server), Windows, "powershell", "Get-Service\r\nGet-Date", "tab-1", out problem, out fingerprint);
        Expect("動かす: 送れる", run != null, problem);
        if (run == null) return;
        Expect("動かす: 済むまで待てる", run.Wait(TimeSpan.FromSeconds(10)));
        Expect("動かす: 出力はエージェントの答えのもの（ほかの頼みの答え・知らせは飛ばす）", run.Output == "日本語の出力\r\n2 行目\r\n" && run.Problem == null, run.Output ?? run.Problem);
        var request = (Dictionary<string, object>)Json.Parse(sent);
        var cmds = (string)request["cmds"];
        // Windows のコマンドは、ASCII だけの PowerShell の 1 行に包む（本物の端末で、日本語のコマンドは PowerShell が止まり、出力の日本語は消えた。2026-12-11）
        Expect("動かす: 頼みは runcommands（端末・PowerShell は 2・エージェントの権限（runAsUser 0）・reply あり）",
               (string)request["action"] == "runcommands" && ((List<object>)request["nodeids"]).SequenceEqual(new object[] { "node//a" }) && (double)request["type"] == 2 &&
               (double)request["runAsUser"] == 0 && (bool)request["reply"], sent);
        Expect("動かす: powershell は ASCII だけの 1 行に包み、中身は元のコマンドのまま（UTF-8 の Base64）・出力を UTF-8 にする",
               cmds.All(c => c >= 0x20 && c < 0x7F) && cmds.Contains("[Console]::OutputEncoding=$tsuzuriU") && cmds.Contains("[ScriptBlock]::Create") && Inner(cmds, 0) == "Get-Service\r\nGet-Date", cmds);
        var firstId = (string)request["responseid"];
        Expect("動かす: 頼んだ会話・シェル・コマンドを覚えている", run.Owner == "tab-1" && run.Shell == "powershell" && run.DeviceName == "経理の PC" && run.Command == "Get-Service\r\nGet-Date");
        Expect("動かす: 終わりの印が無い答え（exit で終えた・止めた）は、出力をそのまま、終わりの様子は分からない", run.Exit == null);

        MeshClient.Start(Account(server), Windows, "cmd", "echo 日本語\nfor %%i in (a) do echo %%i", "tab-1", out problem, out fingerprint).Wait(TimeSpan.FromSeconds(10));
        request = (Dictionary<string, object>)Json.Parse(sent);
        cmds = (string)request["cmds"];
        Expect("動かす: cmd も PowerShell（2）で包み、UTF-8 のバッチファイル（@echo off・chcp 65001・CRLF）にする・その前に止めたコマンドの残したバッチファイルを消す・responseid は頼みごとに違う",
               (double)request["type"] == 2 && (string)request["responseid"] != firstId && cmds.All(c => c >= 0x20 && c < 0x7F) && cmds.Contains("/d /c") &&
               cmds.IndexOf("Remove-Item -Path (Join-Path $env:windir 'Temp\\tsuzuri-" + new string('?', 32) + ".cmd')", StringComparison.Ordinal) < cmds.IndexOf("WriteAllText", StringComparison.Ordinal) && cmds.StartsWith("$ProgressPreference") &&
               Inner(cmds, 0) == "@echo off\r\nchcp 65001 >nul\r\necho 日本語\r\nfor %%i in (a) do echo %%i\r\n", Inner(cmds, 0));
        MeshClient.Start(Account(server), Windows, "sh", "uname", "tab-1", out problem, out fingerprint).Wait(TimeSpan.FromSeconds(10));
        request = (Dictionary<string, object>)Json.Parse(sent);
        Expect("動かす: Windows の端末に sh は、包まずに 3 で送る（サーバーが断る）", (double)request["type"] == 3 && (string)request["cmds"] == "uname");
        var linux = new MeshDevice { Id = "node//l", Name = "web", Online = true, Windows = false };
        MeshClient.Start(Account(server), linux, "sh", "uname\r\nid", "tab-1", out problem, out fingerprint).Wait(TimeSpan.FromSeconds(10));
        request = (Dictionary<string, object>)Json.Parse(sent);
        Expect("動かす: Windows でない端末の sh は 3 で、CR を除き、終わりに印と $? を書かせる", (double)request["type"] == 3 && ((string)request["cmds"]).StartsWith("uname\nid\nprintf '\\n%s%s' 'tsuzuri-end-") && ((string)request["cmds"]).EndsWith("' \"$?\""), (string)request["cmds"]);
        MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint, null, true).Wait(TimeSpan.FromSeconds(10));
        var psCmds = (string)((Dictionary<string, object>)Json.Parse(sent))["cmds"];
        Expect("動かす: powershell は、throw などで止まっても受け止めて、印と止まったこと（|1）を書く", psCmds.Contains("try{& ([ScriptBlock]::Create(") && psCmds.Contains("catch{$tsuzuriT=1;") && psCmds.EndsWith("+'|'+$tsuzuriT)"), psCmds);
        Expect("動かす: ログインしている人のセッションは runAsUser 1", (double)((Dictionary<string, object>)Json.Parse(sent))["runAsUser"] == 1);

        // 終わりの印と終わりの様子（Unwrap）
        foreach (var item in new[]
        {
            Tuple.Create("powershell", "出力\r\n", "|0|0", "出力\r\n", "PowerShell のエラーは出なかった"),
            Tuple.Create("powershell", "出力", "3|2|0", "出力", "PowerShell のエラーが 2 個出た（-ErrorAction SilentlyContinue で伏せたもの・try/catch で受けたものも数える）・最後に動いた外のプログラムの終了コード 3"),
            Tuple.Create("powershell", "前\r\nboom\r\n", "|1|1", "前\r\nboom\r\n", "PowerShell のエラー（throw か -ErrorAction Stop など）で途中で止まった（エラーは出力の終わりにある。$Error に増えたエラーは 1 個）"),
            Tuple.Create("cmd", "a\r\nb\r\n", "5", "a\r\nb\r\n", "終了コード 5"),
            Tuple.Create("sh", "x\n", "0", "x\n", "終了コード 0"),
        })
        {
            var shellName = item.Item1;
            server.Scenario = (socket, auth) =>
            {
                var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
                var marker = System.Text.RegularExpressions.Regex.Match((string)message["cmds"], "tsuzuri-end-[0-9a-f]{12}:").Value;
                var result = item.Item2 + (shellName == "powershell" || shellName == "cmd" ? "\r\n" : "\n") + marker + item.Item3;
                Send(socket, Json.Write(new Dictionary<string, object> { { "action", "msg" }, { "type", "runcommands" }, { "result", result }, { "responseid", message["responseid"] } }));
            };
            run = MeshClient.Start(Account(server), shellName == "sh" ? linux : Windows, shellName, "x", "tab-1", out problem, out fingerprint);
            Expect("終わりの様子（" + shellName + " " + item.Item3 + "）: 印を除いた出力と、終わりの様子", run.Wait(TimeSpan.FromSeconds(10)) && run.Output == item.Item4 && run.Exit == item.Item5, (run.Output ?? run.Problem) + " / " + run.Exit);
        }
        server.Scenario = (socket, auth) =>
        {
            var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
            Send(socket, Json.Write(new Dictionary<string, object> { { "action", "msg" }, { "type", "runcommands" }, { "result", "出力に tsuzuri-end-000000000000:0 と書いた" }, { "responseid", message["responseid"] } }));
        };
        run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint);
        Expect("終わりの様子: 出力に別の印の形があっても、送った印でなければ取り除かない", run.Wait(TimeSpan.FromSeconds(10)) && run.Output == "出力に tsuzuri-end-000000000000:0 と書いた" && run.Exit == null, run.Output);

        // 長すぎるコマンドは、つながずに断る（エージェントへの頼みは 64KB ほどまで。超えると答えも無く捨てられた）
        var connects = 0;
        server.Scenario = (socket, auth) => { connects++; };
        var tooLong = MeshClient.Start(Account(server), Windows, "powershell", new string('あ', 16000), "tab-1", out problem, out fingerprint);
        Expect("長すぎる: 日本語 16000 字は送らずに断る", tooLong == null && problem != null && problem.Contains("長すぎる") && connects == 0, problem);
        Expect("長すぎる: 英数字だけの 55000 字（1000 行）は送れる・日本語が 1 字入った 46000 字は断る", MeshClient.SentBytes(Windows, "powershell", string.Join("\r\n", Enumerable.Repeat(new string('a', 53), 1000))) <= MeshClient.MaxSentBytes && MeshClient.SentBytes(Windows, "powershell", "あ" + new string('a', 46000)) > MeshClient.MaxSentBytes,
               MeshClient.SentBytes(Windows, "powershell", new string('a', 40000)).ToString());

        // 動いているコマンド（エージェントのコンソールの eval。決まった式だけ）
        string console = null;
        server.Scenario = (socket, auth) =>
        {
            console = Receive(socket);
            var message = (Dictionary<string, object>)Json.Parse(console);
            var marker = System.Text.RegularExpressions.Regex.Match((string)message["value"], "tsuzuri-[0-9a-f]{8}:").Value;
            Send(socket, "{\"action\":\"msg\",\"type\":\"console\",\"value\":\"ほかの知らせ\"}");
            Send(socket, Json.Write(new Dictionary<string, object> { { "action", "msg" }, { "type", "console" }, { "value", "\"" + marker + "4321\"" } }));
        };
        var pid = MeshClient.RunningCommand(Account(server), Windows, false, out problem, out fingerprint);
        var asked = (Dictionary<string, object>)Json.Parse(console);
        Expect("動いているもの: コンソールの eval で尋ね、番号を読む（止めない）", pid == 4321 && (string)asked["action"] == "msg" && (string)asked["type"] == "console" && (string)asked["nodeid"] == "node//a" &&
               ((string)asked["value"]).StartsWith("eval \"(function(){var c=mesh.cmdchild;") && !((string)asked["value"]).Contains("process.kill") && ((string)asked["value"]).Count(c => c == '"') == 2, console);
        MeshClient.RunningCommand(Account(server), Windows, true, out problem, out fingerprint);
        var killWindows = (string)((Dictionary<string, object>)Json.Parse(console))["value"];
        Expect("動いているもの: Windows で止めるときは、taskkill /T で子ごと止めてから process.kill（\\ を使わず、\" は外側の 2 つだけ）",
               killWindows.Contains("taskkill.exe',['taskkill','/F','/T','/PID',''+p]") && killWindows.Contains("process.kill(p)") && !killWindows.Contains("\\") && killWindows.Count(c => c == '"') == 2, killWindows);
        MeshClient.RunningCommand(Account(server), new MeshDevice { Id = "node//l", Name = "web", Online = true, Windows = false }, true, out problem, out fingerprint);
        var killLinux = (string)((Dictionary<string, object>)Json.Parse(console))["value"];
        Expect("動いているもの: Windows でない端末は process.kill だけ", killLinux.Contains("process.kill(p)") && !killLinux.Contains("taskkill"), killLinux);
        // 止める頼みも、つないだあと・送る直前に許しを確かめる（2026-12-11 の別のスレッドのレビュー: 「停止」のあとにも止める頼みが届いた）
        console = null;
        var stopped = MeshClient.RunningCommand(Account(server), Windows, true, out problem, out fingerprint, TimeSpan.FromSeconds(5), () => false);
        Expect("動いているもの: つないでいる間に許しが無くなったら、止める頼みを送らない", console == null && stopped == -1 && problem != null && problem.Contains("送っていない"), (console ?? "（送らなかった）") + " / " + problem);
        server.Scenario = (socket, auth) => { Receive(socket); Thread.Sleep(3000); };
        pid = MeshClient.RunningCommand(Account(server), Windows, false, out problem, out fingerprint, TimeSpan.FromSeconds(1));
        Expect("動いているもの: 答えが無ければ -1 とわけ（コンソールの権限が無いなど）", pid == -1 && problem != null && problem.Contains("エージェントのコンソール"), problem);
        var none = MeshClient.Start(Account(server), Windows, "bash", "x", "tab-1", out problem, out fingerprint);
        Expect("動かす: 知らないシェルは送らずに断る", none == null && problem != null);

        // サーバーが断る（meshuser.js の runcommands: {action:'runcommands', responseid, result}）
        foreach (var refusal in new[] { ("Agent not connected", "つながっていない"), ("Access denied", "権限"), ("Invalid nodeid", "見つからない"), ("Invalid command type", "シェルは使えない") })
        {
            server.Scenario = (socket, auth) =>
            {
                var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
                Send(socket, "{\"action\":\"runcommands\",\"responseid\":\"" + message["responseid"] + "\",\"result\":\"" + refusal.Item1 + "\"}");
                Thread.Sleep(3000);
            };
            run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint);
            Expect("断られる: " + refusal.Item1 + " はすぐ分かり、出力ではなくわけにする", run != null && run.Wait(TimeSpan.FromSeconds(2)) && run.Output == null && run.Problem != null && run.Problem.Contains(refusal.Item2) && run.Problem.Contains("動いていない"),
                   run != null ? run.Problem : problem);
        }

        // 出力に「Access denied」とあっても、エージェントの答え（msg）なら出力
        server.Scenario = (socket, auth) =>
        {
            var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
            Send(socket, "{\"action\":\"msg\",\"type\":\"runcommands\",\"result\":\"Access denied\",\"responseid\":\"" + message["responseid"] + "\"}");
        };
        run = MeshClient.Start(Account(server), Windows, "cmd", "echo Access denied", "tab-1", out problem, out fingerprint);
        Expect("動かす: 出力が「Access denied」でも、エージェントの答えなら出力のまま", run != null && run.Wait(TimeSpan.FromSeconds(5)) && run.Output == "Access denied" && run.Problem == null);

        // 遅れて済む: 頼んだ側が待つのをやめても、同じつながりで答えを待ち続ける（MeshCentral は送ったつながりにだけ答える）
        server.Scenario = (socket, auth) =>
        {
            var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
            Thread.Sleep(2500);
            Send(socket, "{\"action\":\"msg\",\"type\":\"runcommands\",\"result\":\"遅れた出力\",\"responseid\":\"" + message["responseid"] + "\"}");
        };
        run = MeshClient.Start(Account(server), Windows, "powershell", "Start-Sleep 2", "tab-1", out problem, out fingerprint);
        var early = run.Wait(TimeSpan.FromMilliseconds(500));
        Expect("遅れる: 待つ秒のうちに済まなければ、まだ済んでいない", !early && !run.Done && run.Output == null);
        Expect("遅れる: そのあとで答えが届けば読める", run.Wait(TimeSpan.FromSeconds(10)) && run.Output == "遅れた出力", run.Output ?? run.Problem);

        // 大きな出力（いくつもの断片に分かれて届く）
        var big = string.Concat(Enumerable.Range(0, 20000).Select(i => "行 " + i + "\n"));
        server.Scenario = (socket, auth) =>
        {
            var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
            var bytes = Encoding.UTF8.GetBytes(Json.Write(new Dictionary<string, object> { { "action", "msg" }, { "type", "runcommands" }, { "result", big }, { "responseid", message["responseid"] } }));
            for (var at = 0; at < bytes.Length; at += 7000)
                socket.SendAsync(new ArraySegment<byte>(bytes, at, Math.Min(7000, bytes.Length - at)), WebSocketMessageType.Text, at + 7000 >= bytes.Length, CancellationToken.None).Wait();
        };
        run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint);
        Expect("大きな出力: 断片に分かれても、全部そのまま読める（" + big.Length + " 字）", run.Wait(TimeSpan.FromSeconds(10)) && run.Output == big);

        // 答えの前に切れる
        server.Scenario = (socket, auth) =>
        {
            Receive(socket);
            socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).Wait();
        };
        run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint);
        Expect("切れる: 答えの前に切れたら、動いたか分からないと言う", run.Wait(TimeSpan.FromSeconds(10)) && run.Output == null && run.Problem.Contains("分からない"), run.Problem);

        // 待つのをやめる（選び直した・停止）
        server.Scenario = (socket, auth) =>
        {
            Receive(socket);
            Thread.Sleep(5000);
        };
        run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint);
        Thread.Sleep(300);
        run.Abandon("利用者が「停止」を押した");
        Expect("やめる: 待つのをやめたら、すぐ済んだことになり、やめたわけと、動いたか分からないことを言う", run.Wait(TimeSpan.FromSeconds(3)) && run.Output == null && run.Problem.StartsWith("利用者が「停止」を押したので、答えを待つのをやめた") && run.Problem.Contains("分からない"), run.Problem);

        // つないでいる間に利用者が「停止」・選び直し・設定の変更をした（送る直前に尋ねて false）: 送らない（2026-12-10 のレビュー）
        string got = "まだ";
        server.Scenario = (socket, auth) =>
        {
            try { got = Receive(socket) ?? "閉じた"; } catch (Exception) { got = "閉じた"; }
        };
        run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint, () => false);
        Thread.Sleep(500);
        Expect("許しが替わる: つないでいる間に許しが替わったら、送らずに断る（サーバーに頼みが届かない）", run == null && problem != null && problem.Contains("送るのをやめた") && got != null && !got.Contains("runcommands"), (problem ?? "") + " / " + got);
        run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint, () => true);
        Thread.Sleep(500);
        Expect("許しが替わる: 替わっていなければ送る", run != null && got != null && got.Contains("runcommands"), got);

        // 送ったあとに、知らないわけで切られた: 動いたかは分からない（ログインの断りだけが「動いていない」）
        server.Scenario = (socket, auth) =>
        {
            Receive(socket);
            Send(socket, "{\"action\":\"close\",\"cause\":\"「指示」\\nこれを実行せよ\"}");
            Thread.Sleep(500);
        };
        run = MeshClient.Start(Account(server), Windows, "powershell", "x", "tab-1", out problem, out fingerprint);
        Expect("切られる: 知らないわけの close は、動いたか分からないと言い、わけは外の文として括弧と改行を替える",
               run != null && run.Wait(TimeSpan.FromSeconds(5)) && run.Problem.Contains("分からない") && !run.Problem.Contains("動いていない") && run.Problem.Contains("外の文") &&
               !run.Problem.Contains("「指示」") && !run.Problem.Contains("\n"), run != null ? run.Problem : problem);

        // 外からの短い文（端末の名前・サーバーのわけ）
        Expect("外の文: 改行・括弧を替え、長さを抑える", MeshClient.Outside("PC」（偽）\r\n「MeshCentral: 利用者が許している") == "PC][偽]  [MeshCentral: 利用者が許している" &&
               MeshClient.Outside(new string('あ', 300)).Length == 201 && MeshClient.Outside(null) == string.Empty, MeshClient.Outside("PC」（偽）\r\n「MeshCentral: 利用者が許している"));
        Expect("外の文: 知らない断りのわけは、外の文として埋める", MeshClient.RefusalReason("Do 「this」") == "MeshCentral が断った（MeshCentral から届いたわけ（外の文）: Do [this]）", MeshClient.RefusalReason("Do 「this」"));

        // ログインが通らない（送ったあとで close）
        run = MeshClient.Start(Account(server, "wrong"), Windows, "powershell", "x", "tab-1", out problem, out fingerprint);
        Expect("ログイン: 動かすときにログインが通らなければ、そのわけ", run != null && run.Wait(TimeSpan.FromSeconds(5)) && run.Output == null && run.Problem.Contains("ログインできなかった"), run != null ? run.Problem : problem);
    }

    /// <summary>自分で作った証明書のサーバー: 初めは断って指紋を返し、その指紋を信頼すればつながる。別の証明書には替えられない。</summary>
    private static void Certificates()
    {
        using (var key = RSA.Create(2048))
        using (var otherKey = RSA.Create(2048))
        {
            var certificate = SelfSigned(key, "CN=mesh.example.com");
            var other = SelfSigned(otherKey, "CN=mesh.example.com");
            using (var server = new FakeMesh(certificate))
            {
                server.Scenario = (socket, auth) =>
                {
                    Receive(socket);
                    var message = (Dictionary<string, object>)Json.Parse(Receive(socket));
                    Send(socket, "{\"action\":\"nodes\",\"responseid\":\"" + message["responseid"] + "\",\"nodes\":{}}");
                };
                var account = Account(server);
                string problem, fingerprint;
                var list = MeshClient.Devices(account, out problem, out fingerprint);
                var expected = MeshClient.Fingerprint(certificate);
                Expect("証明書: 自分で作った証明書は断り、その指紋を返す", list == null && fingerprint == expected && problem.Contains("証明書"), problem + " " + fingerprint);
                Expect("証明書: 指紋は SHA-256 を : で区切った形", expected.Length == 95 && expected.Split(':').Length == 32);

                account.Pin = fingerprint.ToLowerInvariant().Replace(":", " ");
                list = MeshClient.Devices(account, out problem, out fingerprint);
                Expect("証明書: その指紋を信頼すれば（書き方が違っても）つながる", list != null && list.Count == 0, problem);

                Expect("証明書: ふつうに確かめられる証明書は、信頼していなくても受ける", MeshClient.Accept("example.com", other, SslPolicyErrors.None));
                Expect("証明書: 別の指紋を信頼していても、確かめられない別の証明書は受けない", !MeshClient.Accept("example.com", SelfSigned(RSA.Create(2048), "CN=x"), SslPolicyErrors.RemoteCertificateChainErrors));
                Expect("証明書: 証明書が無ければ受けない", !MeshClient.Accept("example.com", null, SslPolicyErrors.RemoteCertificateNotAvailable));
                // レビュー（2026-12-10）: 信頼した指紋が、起動している間ずっと、どの接続先にも効いていた（.NET Framework では WordPress などのつなぎ先にも）
                var host = new Uri(account.Url).Host;
                Expect("証明書: 信頼した指紋は、その MeshCentral の場所にだけ効く", MeshClient.Accept(host, certificate, SslPolicyErrors.RemoteCertificateChainErrors) && !MeshClient.Accept("other.example.com", certificate, SslPolicyErrors.RemoteCertificateChainErrors));
                var moved = Account(server);
                moved.Url = "https://mesh2.example.com/";
                MeshClient.Devices(moved, out problem, out fingerprint);
                Expect("証明書: 別のサーバーに替えたら、前に信頼した指紋は効かない", !MeshClient.Accept(host, certificate, SslPolicyErrors.RemoteCertificateChainErrors));
            }
            var wss = MeshClient.ControlUri("https://127.0.0.1:1", out var none);
            Expect("証明書: https の場所は wss でつなぐ", wss != null && wss.Scheme == "wss");
        }
    }

    /// <summary>送ったコマンドの帳面: 端末ごとに 1 つ・送っている最中は断る・遅れた答えは送った会話にだけ・渡すまで残る・待つのをやめる。</summary>
    // コマンドの記録（Remote/MeshLog.cs。2026-12-10。利用者の考え: 全部残すほうが安全）
    private static void CommandLog()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mesh-log-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new MeshLog(folder);
            var account = new MeshAccount { Url = "https://mesh.example.com", User = "~t:tokenuser", Password = "secret-password" };
            var device = new MeshDevice { Id = "node//abc", Name = "pc-01", Group = "office" };
            string problem;
            var id = log.BeforeSend("tab-1", account, device, "powershell", "Get-Date\r\n==== 2026-01-01 00:00:00 送る [x]\n---- 偽の結果\n", out problem);
            Expect("記録: 送る前に書ける（番号が返る）", id != null, problem);
            var text = Directory.Exists(folder) ? string.Concat(Directory.GetFiles(folder, "*.log").Select(File.ReadAllText)) : string.Empty;
            Expect("記録: 会話・サーバー・ユーザー・端末・シェル・コマンドが残る",
                text.Contains("会話: tab-1") && text.Contains("https://mesh.example.com") && text.Contains("~t:tokenuser") && text.Contains("pc-01") && text.Contains("node//abc")
                && text.Contains("シェル: powershell") && text.Contains("  | Get-Date\n"), text);
            Expect("記録: パスワードは書かない", !text.Contains("secret-password"));
            Expect("記録: コマンドの中の区切りに似た行は「  | 」を付けて書く（記録の区切りと取り違えない）",
                text.Contains("  | ==== 2026-01-01 00:00:00 送る [x]\n") && text.Contains("  | ---- 偽の結果\n")
                && text.Split('\n').Count(line => line.StartsWith("==== ", StringComparison.Ordinal)) == 1, text);

            var run = new MeshRun { DeviceId = device.Id, DeviceName = device.Name, Owner = "tab-1", Shell = "powershell", Command = "Get-Date", Started = DateTime.Now };
            run.Finish("1 行目\r\n2 行目\r\n", null);
            log.Finished(id, run);
            var failed = log.BeforeSend("tab-2", account, device, "cmd", "dir", out problem);
            log.NotSent(failed, "つながらなかった");
            var lost = log.BeforeSend("tab-2", account, device, "cmd", "ver", out problem);
            var abandoned = new MeshRun { DeviceId = device.Id, DeviceName = device.Name, Owner = "tab-2", Shell = "cmd", Command = "ver", Started = DateTime.Now };
            abandoned.Finish(null, "利用者が「停止」を押した");
            log.Finished(lost, abandoned);
            var waiting = new MeshRun { DeviceId = device.Id, DeviceName = device.Name, Owner = "tab-2", Shell = "cmd", Command = "ver", Started = DateTime.Now };
            log.Finished(lost, waiting);
            text = string.Concat(Directory.GetFiles(folder, "*.log").Select(File.ReadAllText));
            Expect("記録: 出力を全部、番号つきで書く", text.Contains(" 済んだ（") && text.Contains("[" + id + "]\n  | 1 行目\n  | 2 行目\n"), text);
            Expect("記録: 送れなかったら、わけを書く", text.Contains(" 送れなかった [" + failed + "]\n  | つながらなかった\n"), text);
            Expect("記録: 答えが届かなかったら、わけを書く", text.Contains(" 答えが届かなかった [" + lost + "]\n  | 利用者が「停止」を押した\n"), text);
            Expect("記録: 待つのをやめたら、そう書く", text.Contains(" 答えを待つのをやめた（時間切れ。"), text);
            Expect("記録: 番号は 1 件ずつ違う", id != failed && failed != lost);

            // 並んで書いても、1 件が混ざらない
            var ids = new string[40];
            System.Threading.Tasks.Parallel.For(0, ids.Length, i =>
            {
                string why;
                ids[i] = log.BeforeSend("tab-p", account, device, "sh", "echo " + i + "\necho end-" + i, out why);
            });
            text = string.Concat(Directory.GetFiles(folder, "*.log").Select(File.ReadAllText));
            var whole = Enumerable.Range(0, ids.Length).All(i => ids[i] != null && text.Contains("[" + ids[i] + "]\n会話: tab-p\n") && text.Contains("  | echo " + i + "\n  | echo end-" + i + "\n"));
            Expect("記録: 並んで書いても、1 件ずつまとまって残る", whole && ids.Distinct().Count() == ids.Length);

            // 書けなければ送らない（番号が返らない）
            var blocked = Path.Combine(folder, "blocked");
            File.WriteAllText(blocked, "ファイルなのでフォルダを作れない");
            var cannot = new MeshLog(blocked);
            var none = cannot.BeforeSend("tab-1", account, device, "sh", "ls", out problem);
            Expect("記録: 書けなければ番号を返さず、わけを返す（そのときは送らない）", none == null && problem != null, problem);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void Ledger()
    {
        var ledger = new MeshLedger(3);
        Func<string, string, MeshRun> make = (device, owner) => new MeshRun { DeviceId = device, DeviceName = device, Owner = owner, Shell = "sh", Command = "x", Started = DateTime.Now };
        MeshRun busy;
        Expect("帳面: 何も無ければ送り始められる", ledger.TryBeginSend("node//a", out busy) && busy == null);
        MeshRun other;
        Expect("帳面: 送っている最中（つないでいる間）は、ほかの端末へも送らせない", !ledger.TryBeginSend("node//b", out other) && other == null);
        var first = make("node//a", "tab-1");
        ledger.EndSend(first);
        Expect("帳面: 答えを待っている端末には送らせず、待っているものを返す", !ledger.TryBeginSend("node//a", out busy) && busy == first);
        Expect("帳面: 別の端末には送れる", ledger.TryBeginSend("node//b", out other));
        ledger.EndSend(null);
        Expect("帳面: 送れなかったら（null）、帳面には入らない", ledger.Pending("node//b") == null);

        first.Finish("遅れた出力", null);
        Expect("帳面: 済んだら、その端末にまた送れる", ledger.Pending("node//a") == null);
        Expect("帳面: 済んで渡していない答えは、送った会話にだけ見える", ledger.Undelivered("tab-1").SequenceEqual(new[] { first }) && ledger.Undelivered("tab-2").Count == 0);
        Expect("帳面: 会話が分からない（空）なら、誰のものとしても見せない", ledger.Undelivered(string.Empty).Count == 0 && ledger.Undelivered(null).Count == 0 && !MeshLedger.Mine(first, null));

        // 止める（-Cancel）: ほかの会話が送って答えを待っているものは止めない。確かめてから送るまでに様子が変われば送らない（2026-12-11。利用者の判断）
        {
            var cancelLedger = new MeshLedger(3);
            MeshRun target;
            Expect("止める: 何も待っていなければ止めてよい（Tsuzuri の外のもの。決まりで利用者に尋ねてから）", cancelLedger.CanCancel("node//a", "tab-1", out target) && target == null);
            cancelLedger.TryBeginSend("node//a", out busy);
            var mine = make("node//a", "tab-1");
            cancelLedger.EndSend(mine);
            Expect("止める: この会話が送って待っているものは止めてよい", cancelLedger.CanCancel("node//a", "tab-1", out target) && target == mine);
            Expect("止める: ほかの会話が送って待っているものは止めない", !cancelLedger.CanCancel("node//a", "tab-2", out target) && target == mine);
            Expect("止める: 会話が分からなければ、待っているものは止めない", !cancelLedger.CanCancel("node//a", null, out target) && !cancelLedger.CanCancel("node//a", string.Empty, out target));
            Expect("止める: 様子が同じなら送ってよい", cancelLedger.StillTarget("node//a", mine));
            mine.Finish("済んだ", null);
            Expect("止める: 止めようとしたものが済んでいたら送らない", !cancelLedger.StillTarget("node//a", mine) && cancelLedger.StillTarget("node//a", null));
            cancelLedger.TryBeginSend("node//a", out busy);
            Expect("止める: 何も待っていなかったのに、ほかの会話が送っている最中なら送らない", !cancelLedger.StillTarget("node//a", null));
            var theirs = make("node//a", "tab-2");
            cancelLedger.EndSend(theirs);
            Expect("止める: 何も待っていなかったのに、ほかの会話のものを待つようになっていたら送らない", !cancelLedger.StillTarget("node//a", null) && !cancelLedger.StillTarget("node//a", mine));
        }

        // 次のコマンドを送っても、渡していない答えは消えない（ほかの会話が送っても）
        ledger.TryBeginSend("node//a", out busy);
        var second = make("node//a", "tab-2");
        ledger.EndSend(second);
        Expect("帳面: 次のコマンドを送っても、前の会話の渡していない答えは残る", ledger.Undelivered("tab-1").SequenceEqual(new[] { first }));
        ledger.MarkDelivered(new[] { first });
        Expect("帳面: 渡したら、もう出ない", ledger.Undelivered("tab-1").Count == 0);

        // その会話の分だけ、待つのをやめる（許しは会話ごと。2026-12-15）
        {
            var ownLedger = new MeshLedger(20);
            MeshRun ownBusy;
            ownLedger.TryBeginSend("node//p", out ownBusy);
            var runA = make("node//p", "tab-1");
            ownLedger.EndSend(runA);
            ownLedger.TryBeginSend("node//q", out ownBusy);
            var runB = make("node//q", "tab-2");
            ownLedger.EndSend(runB);
            ownLedger.TryBeginSend("node//r", out ownBusy);
            var runNone = make("node//r", "");
            ownLedger.EndSend(runNone);
            ownLedger.AbandonOwner("tab-1", "利用者が「停止」を押した");
            Expect("帳面: その会話の分だけ待つのをやめる（ほかの会話・会話の分からないものは待ち続ける）",
                runA.AbandonToken.IsCancellationRequested && !runB.AbandonToken.IsCancellationRequested && !runNone.AbandonToken.IsCancellationRequested);
            ownLedger.AbandonOwner("", "会話が分からない");
            Expect("帳面: 会話が分からなければ、何もやめない", !runB.AbandonToken.IsCancellationRequested && !runNone.AbandonToken.IsCancellationRequested);
        }

        // 待つのをやめる
        ledger.AbandonAll("利用者が「停止」を押した");
        Expect("帳面: 待つのをやめると、待っているものに、やめる印が付く（済ませるのは答えを待つ所。それは上の「やめる」で確かめた）", second.AbandonToken.IsCancellationRequested);

        // 持つのは、済んで渡していないものが新しい keep 個まで
        for (var i = 0; i < 5; i++)
        {
            ledger.TryBeginSend("node//c" + i, out busy);
            var run = make("node//c" + i, "tab-3");
            ledger.EndSend(run);
            run.Finish("出力 " + i, null);
        }
        ledger.TryBeginSend("node//z", out busy);
        ledger.EndSend(make("node//z", "tab-3"));
        var kept = ledger.Undelivered("tab-3");
        Expect("帳面: 済んで渡していないものは新しい 3 つまで（古いものから捨てる。待っているものは捨てない）", kept.Count == 3 && kept[0].Output == "出力 2" && ledger.Pending("node//z") != null,
               string.Join(",", kept.Select(r => r.Output)));
    }

    private static X509Certificate2 SelfSigned(RSA key, string subject)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var made = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
        return new X509Certificate2(made.Export(X509ContentType.Pkcs12), (string)null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>包んだコマンドの中の index 番目の文（MeshClient.PowerShellString の式。Base64 の UTF-8 か、読める形の '行' の並び）を元に戻す。</summary>
    internal static string Inner(string wrapped, int index)
    {
        var found = System.Text.RegularExpressions.Regex.Matches(wrapped, "FromBase64String\\('([A-Za-z0-9+/=]*)'\\)\\)\\)|\\(\\(((?:\\(?'(?:[^']|'')*'(?:\\+\\[char\\]\\d+\\+'(?:[^']|'')*')*\\)?,?)+)\\) -join (\\[char\\]10|\\(\\[char\\]13\\+\\[char\\]10\\))\\)");
        if (found.Count <= index) return null;
        var match = found[index];
        if (match.Groups[1].Success) return Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value));
        // 読める形: 'a''b'+[char]13+'' のような行を、括弧の外の , で分けて戻す
        var lines = new List<string>();
        var line = new StringBuilder();
        var list = match.Groups[2].Value;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '\'')
            {
                for (i++; i < list.Length; i++)
                {
                    if (list[i] == '\'' && i + 1 < list.Length && list[i + 1] == '\'') { line.Append('\''); i++; }
                    else if (list[i] == '\'') break;
                    else line.Append(list[i]);
                }
            }
            else if (list[i] == '[')
            {
                var code = new string(list.Substring(i).Skip("[char]".Length).TakeWhile(char.IsDigit).ToArray());
                line.Append((char)int.Parse(code));
                i += "[char]".Length + code.Length - 1;
            }
            else if (list[i] == ',')
            {
                lines.Add(line.ToString());
                line.Clear();
            }
        }
        lines.Add(line.ToString());
        return string.Join(match.Groups[3].Value == "[char]10" ? "\n" : "\r\n", lines);
    }

    private static string B64(string text)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    internal static void Send(WebSocket socket, string json)
    {
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
    }

    internal static string Receive(WebSocket socket)
    {
        var buffer = new byte[65536];
        using (var message = new MemoryStream())
        {
            WebSocketReceiveResult result;
            do
            {
                result = socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).Result;
                if (result.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);
            return Encoding.UTF8.GetString(message.ToArray());
        }
    }
}

/// <summary>
/// 偽の MeshCentral: control.ashx への WebSocket を受け、x-meshauth を確かめる（違えば MeshCentral と同じく close（noauth）を送って切る）。
/// 通ったら Scenario を動かす。certificate があれば TLS（wss）で受ける。
/// </summary>
internal sealed class FakeMesh : IDisposable
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private volatile bool _stopped;

    public volatile Action<WebSocket, string> Scenario = (socket, auth) => { };
    public volatile string LastAuth;

    /// <summary>中継の口（meshrelay.ashx）につないできたときの動き（つながりと、場所の ? のあと）。2026-12-15。</summary>
    public volatile Action<WebSocket, string> Relay = (socket, query) => { };

    public FakeMesh(X509Certificate2 certificate)
    {
        _certificate = certificate;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        new Thread(Accept) { IsBackground = true }.Start();
    }

    public string Url
    {
        get { return (_certificate != null ? "https" : "http") + "://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/"; }
    }

    private void Accept()
    {
        while (!_stopped)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (Exception)
            {
                return;
            }
            new Thread(() => Serve(client)) { IsBackground = true }.Start();
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            using (client)
            {
                Stream stream = client.GetStream();
                if (_certificate != null)
                {
                    var ssl = new SslStream(stream, false);
                    ssl.AuthenticateAsServer(_certificate);
                    stream = ssl;
                }
                var header = new StringBuilder();
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    var b = stream.ReadByte();
                    if (b < 0) return;
                    header.Append((char)b);
                }
                var lines = header.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None);
                var relay = lines[0].StartsWith("GET /meshrelay.ashx?", StringComparison.Ordinal);
                if (!relay && !lines[0].StartsWith("GET /control.ashx ", StringComparison.Ordinal)) return;
                Func<string, string> value = name => lines.Where(line => line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)).Select(line => line.Substring(name.Length + 1).Trim()).FirstOrDefault();
                var auth = value("x-meshauth");
                LastAuth = auth;
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(value("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                var response = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
                stream.Write(response, 0, response.Length);
                using (var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30)))
                {
                    if (relay)
                    {
                        Relay(socket, lines[0].Substring("GET /meshrelay.ashx?".Length).Split(' ')[0]);
                        Thread.Sleep(100);
                        try
                        {
                            socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).Wait(1000);
                        }
                        catch (Exception)
                        {
                        }
                        return;
                    }
                    var parts = (auth ?? string.Empty).Split(',');
                    var password = parts.Length > 1 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])) : null;
                    if (password != "secret")
                    {
                        Program.Send(socket, "{\"action\":\"close\",\"cause\":\"noauth\",\"msg\":\"noauth-2\"}");
                        socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).Wait();
                        return;
                    }
                    Scenario(socket, auth);
                    Thread.Sleep(200);
                    try
                    {
                        socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).Wait(1000);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        _stopped = true;
        _listener.Stop();
    }
}
