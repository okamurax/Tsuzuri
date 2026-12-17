using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TsuzuriMcp;

// MCP の受け口（TsuzuriMcp）の確かめ（2026-12-10。試し: 画面を見るを MCP の道具にする）。
// 1. 中身（McpServer）を、偽の Tsuzuri（頼みを覚えて、決めた答えを返す）で動かす
// 2. 受け口そのもの（Program。.NET 8 でコンパイルし直したもの）を別のプロセスで動かし、標準入出力の MCP と、本物の名前付きパイプで偽の Tsuzuri に届くかを見る
// 引数: 受け口の dll（.NET 8 でコンパイルし直したもの）・作業用のフォルダ
internal static class Program
{
    private static int _failed;

    private static int Main(string[] args)
    {
        var bridge = args[0];
        var work = args[1];

        Core(work);
        Browser();
        Mesh();
        Net();
        Allowed(args.Length > 2 ? args[2] : null);
        EndToEnd(bridge, work);

        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG: " + _failed);
        return _failed == 0 ? 0 : 1;
    }

    private static void Expect(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (detail != null ? "（" + detail + "）" : string.Empty));
        if (!ok) _failed++;
    }

    private static string Line(string kind, string text, params string[] images)
    {
        var line = kind + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        if (images.Length > 0) line += "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join("\n", images)));
        return line;
    }

    private static Dictionary<string, object> Map(object value)
    {
        return value as Dictionary<string, object>;
    }

    private static List<object> List(object value)
    {
        return value as List<object>;
    }

    /// <summary>tools/call を投げ、result を返す。</summary>
    private static Dictionary<string, object> Call(McpServer server, string name, string arguments)
    {
        var reply = server.Handle("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + arguments + "}}");
        return Map(Map(Json.Parse(reply))["result"]);
    }

    private static string FirstText(Dictionary<string, object> result)
    {
        return Map(List(result["content"])[0])["text"] as string;
    }

    private static void Core(string work)
    {
        var requests = new List<string>();
        var answers = new Queue<string>();
        var clock = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var image = Path.Combine(work, "frame-1.png");
        File.WriteAllBytes(image, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 });
        var server = new McpServer("tab-1", line =>
        {
            requests.Add(line);
            return Answer.FromLine(answers.Count > 0 ? answers.Dequeue() : Line("error", "答えを用意していない"));
        }, File.ReadAllBytes, ms => clock = clock.AddMilliseconds(ms), () => clock);

        // 始めの挨拶
        var init = Map(Json.Parse(server.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}")));
        var result = Map(init["result"]);
        Expect("initialize: 版をそのまま返し、道具を持つと言う", result["protocolVersion"] as string == "2025-06-18" && Map(Map(result["capabilities"])).ContainsKey("tools")
               && (double)init["id"] == 1);
        Expect("initialize: 読み替えの案内を 1 か所で渡す", (result["instructions"] as string ?? "").Contains("-Frame N は watch_frame の number"));
        Expect("知らせ（id が無い）には答えない", server.Handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}") == null);
        var unknown = Map(Json.Parse(server.Handle("{\"jsonrpc\":\"2.0\",\"id\":\"x\",\"method\":\"resources/list\"}")));
        Expect("知らない頼みはエラー（id は文字でもそのまま）", Map(unknown["error"]) != null && (double)Map(unknown["error"])["code"] == -32601 && unknown["id"] as string == "x");
        var broken = Map(Json.Parse(server.Handle("{\"jsonrpc\":")));
        Expect("壊れた JSON はエラー", Map(broken["error"]) != null && (double)Map(broken["error"])["code"] == -32700);

        // 道具の一覧
        var tools = List(Map(Map(Json.Parse(server.Handle("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}")))["result"])["tools"]);
        var names = tools.Select(tool => Map(tool)["name"] as string).ToList();
        Expect("画面を見る道具は 5 つ", names.Take(5).SequenceEqual(new[] { "watch_shot", "watch_start", "watch_status", "watch_frame", "watch_stop" }), string.Join(",", names));
        Expect("ブラウザの道具は 23 個・MeshCentral の道具は 15・通信の解析の道具は 8", names.Count(n => n.StartsWith("browser_")) == 23 && names.Count(n => n.StartsWith("mesh_")) == 15 && names.Count(n => n.StartsWith("net_")) == 8 && names.Count == 51, string.Join(",", names));
        Expect("道具の名前は重ならない", names.Distinct().Count() == names.Count);
        var frameTool = Map(tools.First(tool => Map(tool)["name"] as string == "watch_frame"));
        Expect("watch_frame は number が要る", List(Map(frameTool["inputSchema"])["required"]).Contains("number"));
        Expect("説明は日本語のまま往復する", (Map(tools[0])["description"] as string).Contains("画面を見る"));

        // 1 枚撮る: 頼みの形と、画像を付けること
        requests.Clear();
        answers.Enqueue(Line("ok", "コマ 1（0 秒。「メモ」）の全体（800×600）\n画像のファイル（Read で読む）: " + image, image));
        result = Call(server, "watch_shot", "{}");
        var content = List(result["content"]);
        Expect("watch_shot の頼みは watch-start 0 秒・会話の印・mcp", requests.SequenceEqual(new[] { "watch-start\t0\t1000\t0\ttab-1\tmcp" }), string.Join("|", requests));
        Expect("watch_shot は画像を付ける", content.Count == 2 && Map(content[1])["type"] as string == "image" && Map(content[1])["mimeType"] as string == "image/png"
               && Map(content[1])["data"] as string == Convert.ToBase64String(File.ReadAllBytes(image)));
        Expect("画像を付けたことを文に添える", FirstText(result).Contains("この答えに付けてある") && FirstText(result).StartsWith("コマ 1"));
        Expect("できたときは isError が false", (bool)result["isError"] == false);

        // 範囲を指して 1 枚（2026-12-10）: 頼みの形と、頼む前に断るもの
        foreach (var item in new[] {
            ("{\"ref\":12}", "watch-shot\tref:12\ttab-1\tmcp"),
            ("{\"x\":10,\"y\":20,\"width\":300,\"height\":40}", "watch-shot\tarea:10,20,300,40\ttab-1\tmcp"),
        })
        {
            requests.Clear();
            answers.Enqueue(Line("ok", "切り出した\n画像のファイル（Read で読む）: " + image, image));
            result = Call(server, "watch_shot", item.Item1);
            Expect("watch_shot " + item.Item1 + " の頼みは " + item.Item2.Replace("\t", " "), requests.SequenceEqual(new[] { item.Item2 }) && List(result["content"]).Count == 2, string.Join("|", requests));
        }
        foreach (var bad in new[] { "{\"ref\":0}", "{\"ref\":\"3\"}", "{\"ref\":1,\"x\":0,\"y\":0,\"width\":1,\"height\":1}", "{\"x\":0,\"y\":0,\"width\":10}",
                                    "{\"x\":-1,\"y\":0,\"width\":10,\"height\":10}", "{\"x\":0,\"y\":0,\"width\":0,\"height\":10}", "{\"x\":1.5,\"y\":0,\"width\":10,\"height\":10}" })
        {
            requests.Clear();
            result = Call(server, "watch_shot", bad);
            Expect("watch_shot " + bad + " は頼まずに断る", requests.Count == 0 && (bool)result["isError"]);
        }

        // 読めない画像は、文で知らせる（答えそのものは返す）
        answers.Enqueue(Line("ok", "コマ 2", Path.Combine(work, "無い.png")));
        result = Call(server, "watch_frame", "{\"number\":2}");
        content = List(result["content"]);
        Expect("読めない画像は文で知らせる", content.Count == 2 && (Map(content[1])["text"] as string).Contains("読めなかった"));
        Expect("読めない画像があれば「読み直さなくてよい」と言わない", !FirstText(result).Contains("読み直さなくてよい") && FirstText(result).Contains("付けられなかった"));

        // 中で失敗しても、答えは返す（返さないと Claude Code が待ち続ける）
        var throwing = new McpServer("t", line => { throw new InvalidOperationException("わざと"); }, File.ReadAllBytes, ms => { }, () => clock);
        var thrown = Map(Json.Parse(throwing.Handle("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"watch_status\",\"arguments\":{}}}")));
        Expect("中で失敗しても、同じ id に isError で答える", (double)thrown["id"] == 5 && (bool)Map(thrown["result"])["isError"] && FirstText(Map(thrown["result"])).Contains("わざと"));

        // コマ: whole と part
        requests.Clear();
        answers.Enqueue(Line("ok", "コマ 3"));
        answers.Enqueue(Line("ok", "コマ 3"));
        Call(server, "watch_frame", "{\"number\":3,\"whole\":true}");
        Call(server, "watch_frame", "{\"number\":3}");
        Expect("watch_frame の頼み（whole・part）", requests.SequenceEqual(new[] { "watch-frame\t3\twhole\ttab-1\tmcp", "watch-frame\t3\tpart\ttab-1\tmcp" }), string.Join("|", requests));

        // 断り: 番号が無い・整数でない → 何も頼まない
        requests.Clear();
        result = Call(server, "watch_frame", "{}");
        Expect("番号が無ければ頼まずに断る", requests.Count == 0 && (bool)result["isError"]);
        result = Call(server, "watch_frame", "{\"number\":1.5}");
        Expect("番号が整数でなければ頼まずに断る", requests.Count == 0 && (bool)result["isError"]);

        // Tsuzuri の断りは isError
        answers.Enqueue(Line("error", "画面を見る・録画することは、今、利用者が許していない（撮っていない）。"));
        result = Call(server, "watch_status", "{}");
        Expect("Tsuzuri の断りは isError で、文はそのまま", (bool)result["isError"] && FirstText(result).Contains("許していない"));

        // 見張り: 待つ
        requests.Clear();
        answers.Enqueue(Line("run", "見張りを始めた"));
        answers.Enqueue(Line("run", "見張り: 続いている"));
        answers.Enqueue(Line("ok", "見張り: 済んだ（頼んだ長さになった）"));
        var started = clock;
        result = Call(server, "watch_start", "{\"seconds\":5,\"interval\":0.5,\"small\":true}");
        Expect("watch_start の頼み（秒・ミリ秒・小さな変化）と、済むまで様子を聞く",
               requests.SequenceEqual(new[] { "watch-start\t5\t500\t1\ttab-1\tmcp", "watch-status\ttab-1\tmcp", "watch-status\ttab-1\tmcp" }), string.Join("|", requests));
        Expect("済んだ記録を返す", FirstText(result).Contains("済んだ") && !(bool)result["isError"]);
        Expect("1 秒ごとに聞いた", (clock - started).TotalMilliseconds == 2000);

        // 見張り: 待ち切れない（受け口が止まらない）ときも、長さ + 25 秒で返す
        requests.Clear();
        answers.Enqueue(Line("run", "見張りを始めた"));
        for (var i = 0; i < 100; i++) answers.Enqueue(Line("run", "見張り: 続いている"));
        result = Call(server, "watch_start", "{\"seconds\":3}");
        Expect("止まらないときも、長さ + 25 秒で返す", requests.Count >= 28 && requests.Count <= 30 && FirstText(result).Contains("続いている"), requests.Count.ToString());
        answers.Clear();

        // 見張り: 待たない
        requests.Clear();
        answers.Enqueue(Line("run", "見張りを始めた"));
        result = Call(server, "watch_start", "{\"seconds\":120,\"no_wait\":true}");
        Expect("no_wait はすぐ返す（既定の間隔 1 秒）", requests.SequenceEqual(new[] { "watch-start\t120\t1000\t0\ttab-1\tmcp" }) && FirstText(result) == "見張りを始めた", string.Join("|", requests));

        // 見張り: 範囲・早く済ませる決まり・間引かない（2026-12-14）
        requests.Clear();
        answers.Enqueue(Line("run", "見張りを始めた"));
        result = Call(server, "watch_start", "{\"seconds\":20,\"interval\":0.2,\"no_wait\":true,\"x\":10,\"y\":20,\"width\":300,\"height\":100,\"until\":\"settle\",\"keep_all\":true}");
        Expect("watch_start の付け足し（範囲・until・keep_all）は 3 つ目の欄に", requests.SequenceEqual(new[] { "watch-start\t20\t200\t0;area:10,20,300,100;until:settle;all\ttab-1\tmcp" }), string.Join("|", requests));
        requests.Clear();
        result = Call(server, "watch_start", "{\"seconds\":20,\"x\":10,\"y\":20}");
        Expect("範囲が 4 つそろっていなければ断る", requests.Count == 0 && (bool)result["isError"] && FirstText(result).Contains("4 つ"));
        result = Call(server, "watch_start", "{\"seconds\":20,\"until\":\"done\"}");
        Expect("知らない until は断る", requests.Count == 0 && (bool)result["isError"] && FirstText(result).Contains("change か settle"));
        result = Call(server, "watch_start", "{\"seconds\":20,\"x\":0,\"y\":0,\"width\":0,\"height\":10}");
        Expect("幅 0 の範囲は断る", requests.Count == 0 && (bool)result["isError"]);

        // 見張り: 断り（頼まない）
        requests.Clear();
        result = Call(server, "watch_start", "{\"seconds\":120}");
        Expect("90 秒を超えて待つ頼みは断る", requests.Count == 0 && (bool)result["isError"] && FirstText(result).Contains("no_wait"));
        result = Call(server, "watch_start", "{\"seconds\":0}");
        Expect("0 秒は断る（watch_shot を勧める）", requests.Count == 0 && (bool)result["isError"] && FirstText(result).Contains("watch_shot"));
        result = Call(server, "watch_start", "{\"seconds\":\"30\"}");
        Expect("秒が文字なら断る", requests.Count == 0 && (bool)result["isError"]);

        // 止める
        answers.Enqueue(Line("ok", "見張り: 済んだ（止められた）"));
        result = Call(server, "watch_stop", "{}");
        Expect("watch_stop の頼み", requests.SequenceEqual(new[] { "watch-stop\ttab-1\tmcp" }) && FirstText(result).Contains("止められた"));

        // 知らない道具
        result = Call(server, "watch_click", "{}");
        Expect("知らない道具は断る", (bool)result["isError"]);

        // JSON: 特殊な字の往復
        var tricky = "引用符\" と \\ と 改行\n とタブ\t と \u0001";
        Expect("JSON: 特殊な字の往復", Json.Parse(Json.Write(tricky)) as string == tricky);
        Expect("JSON: \\u の読み", Json.Parse("\"\\u3042\\u0041\"") as string == "あA");
    }

    /// <summary>ブラウザの道具: browser.ps1 と同じ頼みの形になるか、要る引数が無ければ頼まずに断るか。</summary>
    private static void Browser()
    {
        var requests = new List<string>();
        var reply = Line("ok", "できた");
        var server = new McpServer("tab-2", line => { requests.Add(line); return Answer.FromLine(reply); }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        Func<string, string> b64 = text => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var upload = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mesh-upload.txt"));
        var cases = new (string Name, string Args, string Expected)[]
        {
            ("browser_read", "{}", "browser\tread\ttab-2\t" + b64("0") + "\t"),
            ("browser_read", "{\"from\":20000}", "browser\tread\ttab-2\t" + b64("20000") + "\t"),
            ("browser_click", "{\"ref\":12}", "browser\tclick\ttab-2\t" + b64("") + "\t12"),
            ("browser_click", "{\"ref\":12,\"double\":true}", "browser\tclick\ttab-2\t" + b64("double") + "\t12"),
            ("browser_fill", "{\"ref\":13,\"text\":\"日本語\\n2 行目 \\\"引用\\\"\"}", "browser\tfill\ttab-2\t" + b64("日本語\n2 行目 \"引用\"") + "\t13"),
            ("browser_fill", "{\"ref\":13,\"text\":\"\"}", "browser\tfill\ttab-2\t" + b64("") + "\t13"),
            ("browser_select", "{\"ref\":14,\"choice\":\"東京\"}", "browser\tselect\ttab-2\t" + b64("東京") + "\t14"),
            ("browser_key", "{\"key\":\"enter\"}", "browser\tkey\ttab-2\t" + b64("enter") + "\t"),
            ("browser_scroll", "{\"pages\":-0.5}", "browser\tscroll\ttab-2\t" + b64("-0.5") + "\t"),
            ("browser_go", "{\"address\":\"https://example.com/\"}", "browser\tgo\ttab-2\t" + b64("https://example.com/") + "\t"),
            ("browser_back", "{}", "browser\tback\ttab-2\t" + b64("") + "\t"),
            ("browser_tabs", "{}", "browser\ttabs\ttab-2\t" + b64("") + "\t"),
            ("browser_tab", "{\"number\":3}", "browser\ttab\ttab-2\t" + b64("3") + "\t"),
            ("browser_net", "{}", "browser\tnet\ttab-2\t" + b64("") + "\t0"),
            ("browser_net", "{\"filter\":\"api\",\"from\":5}", "browser\tnet\ttab-2\t" + b64("api") + "\t5"),
            ("browser_net_request", "{\"number\":7}", "browser\tnetshow\ttab-2\t" + b64("0") + "\t7"),
            ("browser_net_request", "{\"number\":7,\"from\":100}", "browser\tnetshow\ttab-2\t" + b64("100") + "\t7"),
            ("browser_net_save", "{\"number\":7}", "browser\tnetsave\ttab-2\t" + b64("") + "\t7"),
            ("browser_net_clear", "{}", "browser\tnetclear\ttab-2\t" + b64("") + "\t"),
            ("browser_console", "{}", "browser\tconsole\ttab-2\t" + b64("") + "\t0"),
            ("browser_dom", "{}", "browser\tdom\ttab-2\t" + b64("") + "\t6"),
            ("browser_dom", "{\"selector\":\"main\",\"depth\":3}", "browser\tdom\ttab-2\t" + b64("main") + "\t3"),
            ("browser_html", "{\"selector\":\"#id\"}", "browser\thtml\ttab-2\t" + b64("#id") + "\t0"),
            // ページの変化を Tsuzuri で解析する道具（2026-12-12）
            ("browser_snap", "{}", "browser\tsnap\ttab-2\t" + b64("") + "\t"),
            ("browser_snap", "{\"selector\":\"#orders\"}", "browser\tsnap\ttab-2\t" + b64("#orders") + "\t"),
            ("browser_diff", "{\"base\":3}", "browser\tdiff\ttab-2\t" + b64("") + "\t3,0"),
            ("browser_diff", "{\"base\":3,\"target\":5}", "browser\tdiff\ttab-2\t" + b64("") + "\t3,5"),
            ("browser_record", "{\"every\":60,\"duration\":600}", "browser\trecord\ttab-2\t" + b64("") + "\t60,600,0"),
            ("browser_record", "{\"every\":30,\"duration\":300,\"after\":120,\"selector\":\"main\"}", "browser\trecord\ttab-2\t" + b64("main") + "\t30,300,120"),
            ("browser_record_read", "{\"id\":2}", "browser\trecordread\ttab-2\t" + b64("") + "\t2,0"),
            ("browser_record_read", "{\"id\":2,\"from\":7}", "browser\trecordread\ttab-2\t" + b64("") + "\t2,7"),
            ("browser_record_stop", "{\"id\":2}", "browser\trecordstop\ttab-2\t" + b64("") + "\t2"),
            ("browser_changes", "{}", "browser\tchanges\ttab-2\t" + b64("") + "\t"),
        };
        foreach (var item in cases)
        {
            requests.Clear();
            var result = Call(server, item.Name, item.Args);
            Expect("ブラウザ: " + item.Name + " " + item.Args + " の頼みが browser.ps1 と同じ形", requests.Count == 1 && requests[0] == item.Expected && !(bool)result["isError"],
                   requests.Count == 1 ? requests[0].Replace("\t", "|") : requests.Count.ToString());
        }

        var refusals = new (string Name, string Args)[]
        {
            ("browser_click", "{}"), ("browser_click", "{\"ref\":\"12\"}"), ("browser_fill", "{\"ref\":1}"), ("browser_fill", "{\"text\":\"a\"}"),
            ("browser_select", "{\"ref\":1}"), ("browser_select", "{\"ref\":1,\"choice\":\"\"}"), ("browser_key", "{\"key\":\"f5\"}"), ("browser_key", "{}"),
            ("browser_scroll", "{}"), ("browser_go", "{\"address\":\"\"}"), ("browser_tab", "{}"), ("browser_net_request", "{}"), ("browser_net_save", "{}"),
            ("browser_html", "{}"), ("browser_read", "{\"from\":1.5}"), ("browser_dom", "{\"depth\":\"3\"}"),
            ("browser_click", "{\"ref\":1,\"double\":\"true\"}"), ("browser_net", "{\"filter\":5}"), ("browser_dom", "{\"selector\":1}"),
            ("browser_diff", "{}"), ("browser_diff", "{\"base\":\"3\"}"), ("browser_record", "{\"every\":60}"), ("browser_record", "{\"duration\":600}"),
            ("browser_record", "{\"every\":60,\"duration\":600,\"selector\":1}"), ("browser_record_read", "{}"), ("browser_record_stop", "{}"), ("browser_snap", "{\"selector\":2}"),
        };
        foreach (var item in refusals)
        {
            requests.Clear();
            var result = Call(server, item.Name, item.Args);
            Expect("ブラウザ: " + item.Name + " " + item.Args + " は頼まずに断る", requests.Count == 0 && (bool)result["isError"]);
        }

        reply = Line("error", "利用者が Claude に任せていない（何もしていない）。");
        var refused = Call(server, "browser_read", "{}");
        Expect("ブラウザ: Tsuzuri の断りは isError で、文はそのまま", (bool)refused["isError"] && FirstText(refused).Contains("任せていない"));
        var unreachable = new McpServer("t", line => new Answer { Kind = "error", Text = "Tsuzuri に届かなかった（…）: x" }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        var lost = Call(unreachable, "browser_click", "{\"ref\":1}");
        Expect("ブラウザ: 届かなかったときは、されたか分からないと添える", (bool)lost["isError"] && FirstText(lost).Contains("されたかは分からない"));
        var silent = new McpServer("t", line => Answer.FromLine(string.Empty), File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        var empty = Call(silent, "browser_click", "{\"ref\":1}");
        Expect("ブラウザ: 答えが空のときも、されたか分からないと添える", (bool)empty["isError"] && FirstText(empty).Contains("されたかは分からない"));
        var broken = new McpServer("t", line => { throw new InvalidOperationException("x"); }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        var failedClick = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"browser_click\",\"arguments\":{\"ref\":1}}}");
        Expect("ブラウザ: 受け口が失敗したら、押す道具は今のページを見てからと言う（watch.ps1 を勧めない）", failedClick.Contains("台本の browser.ps1 -Read") && !failedClick.Contains("watch.ps1"), failedClick);
        var failedRead = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"browser_read\",\"arguments\":{}}}");
        Expect("ブラウザ: 受け口が失敗したら、読む道具は browser.ps1 で頼み直してよい", failedRead.Contains("台本の browser.ps1（道具ではない"), failedRead);
        var failedWatch = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"watch_status\",\"arguments\":{}}}");
        Expect("画面: 受け口が失敗したら、watch.ps1 で頼み直してよい", failedWatch.Contains("台本の watch.ps1（道具ではない"), failedWatch);
    }

    /// <summary>MeshCentral の道具（mesh_run・mesh_status・mesh_cancel・mesh_screenshot・mesh_download・mesh_upload・mesh_lan）が、mesh.ps1 と同じ頼みを送るか・引数を確かめてから送るか。</summary>
    private static void Mesh()
    {
        var requests = new List<string>();
        var reply = Line("ok", "済んだ");
        var server = new McpServer("tab-3", line => { requests.Add(line); return Answer.FromLine(reply); }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        Func<string, string> b64 = text => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var upload = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mesh-upload.txt"));
        var cases = new (string Name, string Args, string Expected)[]
        {
            ("mesh_status", "{}", "mesh-status\ttab-3"),
            ("mesh_run", "{\"device\":\"経理の PC\",\"command\":\"Get-Service\"}", "mesh-run\ttab-3\t\t60\t" + b64("Get-Service") + "\t" + b64("経理の PC") + "\t0"),
            ("mesh_run", "{\"device\":\" web01 \",\"command\":\"dir\\nver \\\"x\\\"\",\"shell\":\"cmd\",\"seconds\":540}", "mesh-run\ttab-3\tcmd\t540\t" + b64("dir\nver \"x\"") + "\t" + b64("web01") + "\t0"),
            ("mesh_run", "{\"device\":\"mac\",\"command\":\"uname -a\",\"shell\":\"sh\",\"seconds\":1}", "mesh-run\ttab-3\tsh\t1\t" + b64("uname -a") + "\t" + b64("mac") + "\t0"),
            ("mesh_run", "{\"device\":\"d\",\"command\":\"whoami\",\"as_user\":true}", "mesh-run\ttab-3\t\t60\t" + b64("whoami") + "\t" + b64("d") + "\t1"),
            ("mesh_cancel", "{\"device\":\" d \"}", "mesh-cancel\ttab-3\t" + b64("d")),
            ("mesh_screenshot", "{\"device\":\"d\"}", "mesh-shot\ttab-3\t" + b64("d") + "\t60"),
            ("mesh_download", "{\"device\":\"d\",\"path\":\" C:\\\\a\\\\b.txt \",\"seconds\":540}", "mesh-get\ttab-3\t" + b64("d") + "\t540\t" + b64("C:\\a\\b.txt")),
            ("mesh_download", "{\"device\":\"d\",\"path\":\"C:\\\\a.txt\"}", "mesh-get\ttab-3\t" + b64("d") + "\t300\t" + b64("C:\\a.txt")),
            ("mesh_upload", "{\"device\":\"d\",\"file\":\"" + upload.Replace("\\", "\\\\") + "\",\"path\":\"C:\\\\x.txt\",\"overwrite\":true}", "mesh-put\ttab-3\t" + b64("d") + "\t300\t" + b64("C:\\x.txt") + "\t" + b64(upload) + "\t1"),
            ("mesh_upload", "{\"device\":\"d\",\"file\":\"" + upload.Replace("\\", "\\\\") + "\",\"path\":\"C:\\\\x.txt\"}", "mesh-put\ttab-3\t" + b64("d") + "\t300\t" + b64("C:\\x.txt") + "\t" + b64(upload) + "\t0"),
            ("mesh_lan", "{\"device\":\"d\"}", "mesh-lan\ttab-3\t" + b64("d") + "\t150\t" + b64("") + "\t"),
            ("mesh_lan", "{\"device\":\"d\",\"subnet\":\" 192.168.20.0/24 \",\"snmp\":true,\"ports\":\"8014, 10443\",\"seconds\":300}",
             "mesh-lan\ttab-3\t" + b64("d") + "\t300\t" + b64("192.168.20.0/24") + "\tsnmp;ports=8014,10443"),
            // 中継の口（2026-12-15）
            ("mesh_term_open", "{\"device\":\" d \"}", "mesh-term\ttab-3\topen\t" + b64("d") + "\t\t0"),
            ("mesh_term_open", "{\"device\":\"d\",\"shell\":\"cmd\",\"as_user\":true}", "mesh-term\ttab-3\topen\t" + b64("d") + "\tcmd\t1"),
            ("mesh_term_send", "{\"name\":\" T1 \",\"text\":\"dir\\nver\"}", "mesh-term\ttab-3\tsend\tT1\t" + b64("dir\nver") + "\t1\t10\t" + b64("") + "\t"),
            ("mesh_term_send", "{\"name\":\"T2\",\"text\":\"y\",\"enter\":false,\"until\":\"done\",\"seconds\":540}", "mesh-term\ttab-3\tsend\tT2\t" + b64("y") + "\t0\t540\t" + b64("done") + "\t"),
            ("mesh_term_send", "{\"name\":\"T1\",\"text\":\"\"}", "mesh-term\ttab-3\tsend\tT1\t" + b64("") + "\t1\t10\t" + b64("") + "\t"),
            ("mesh_term_send", "{\"name\":\"T1\",\"key\":\" ctrl+c \"}", "mesh-term\ttab-3\tsend\tT1\t" + b64("") + "\t1\t10\t" + b64("") + "\tctrl+c"),
            ("mesh_term_read", "{\"name\":\"T1\"}", "mesh-term\ttab-3\tread\tT1\t10\t" + b64("")),
            ("mesh_term_read", "{\"name\":\"T1\",\"until\":\"x=5\",\"seconds\":30}", "mesh-term\ttab-3\tread\tT1\t30\t" + b64("x=5")),
            ("mesh_term_close", "{\"name\":\"T1\"}", "mesh-term\ttab-3\tclose\tT1"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"ls\"}", "mesh-files\ttab-3\t" + b64("d") + "\tls\t" + b64("") + "\t" + b64("") + "\t0\t60"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"ls\",\"path\":\" /var/log \"}", "mesh-files\ttab-3\t" + b64("d") + "\tls\t" + b64("/var/log") + "\t" + b64("") + "\t0\t60"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"rm\",\"path\":\"C:\\\\t\\\\a\",\"recurse\":true}", "mesh-files\ttab-3\t" + b64("d") + "\trm\t" + b64("C:\\t\\a") + "\t" + b64("") + "\t1\t60"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"rename\",\"path\":\"C:\\\\t\\\\a\",\"to\":\"b\"}", "mesh-files\ttab-3\t" + b64("d") + "\trename\t" + b64("C:\\t\\a") + "\t" + b64("b") + "\t0\t60"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"get\",\"path\":\"C:\\\\t\\\\a\"}", "mesh-files\ttab-3\t" + b64("d") + "\tget\t" + b64("C:\\t\\a") + "\t" + b64("") + "\t0\t300"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"put\",\"file\":\"" + upload.Replace("\\", "\\\\") + "\",\"path\":\"C:\\\\x.txt\",\"overwrite\":true,\"seconds\":20}", "mesh-files\ttab-3\t" + b64("d") + "\tput\t" + b64("C:\\x.txt") + "\t" + b64(upload) + "\t1\t20"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"cancel\"}", "mesh-files\ttab-3\t" + b64("d") + "\tcancel\t" + b64("") + "\t" + b64("") + "\t0\t60"),
            ("mesh_input", "{\"device\":\"d\",\"actions\":\"click 10 20\\ntype abc\"}", "mesh-input\ttab-3\t" + b64("d") + "\t" + b64("click 10 20\ntype abc") + "\t0\t0"),
            ("mesh_input", "{\"device\":\"d\",\"actions\":\"move 1 1\",\"image_width\":1920,\"image_height\":1080}", "mesh-input\ttab-3\t" + b64("d") + "\t" + b64("move 1 1") + "\t1920\t1080"),
            ("mesh_power", "{\"device\":\"d\",\"action\":\"reset\"}", "mesh-power\ttab-3\t" + b64("d") + "\treset"),
            ("mesh_info", "{\"device\":\"d\"}", "mesh-info\ttab-3\t" + b64("d")),
        };
        foreach (var item in cases)
        {
            requests.Clear();
            var result = Call(server, item.Name, item.Args);
            Expect("MeshCentral: " + item.Name + " " + item.Args + " の頼みが mesh.ps1 と同じ形", requests.Count == 1 && requests[0] == item.Expected && !(bool)result["isError"],
                   requests.Count == 1 ? requests[0].Replace("\t", "|") : requests.Count.ToString());
        }
        var refusals = new (string Name, string Args)[]
        {
            ("mesh_run", "{}"), ("mesh_run", "{\"command\":\"x\"}"), ("mesh_run", "{\"device\":\" \",\"command\":\"x\"}"), ("mesh_run", "{\"device\":1,\"command\":\"x\"}"), ("mesh_run", "{\"device\":\"d\",\"command\":\"  \"}"), ("mesh_run", "{\"device\":\"d\",\"command\":1}"), ("mesh_run", "{\"device\":\"d\",\"command\":\"x\",\"shell\":\"bash\"}"),
            ("mesh_run", "{\"device\":\"d\",\"command\":\"x\",\"seconds\":0}"), ("mesh_run", "{\"device\":\"d\",\"command\":\"x\",\"seconds\":541}"), ("mesh_run", "{\"device\":\"d\",\"command\":\"x\",\"seconds\":1.5}"),
            ("mesh_run", "{\"device\":\"d\",\"command\":\"x\",\"shell\":2}"), ("mesh_run", "{\"device\":\"d\",\"command\":\"x\",\"as_user\":\"yes\"}"),
            ("mesh_cancel", "{}"), ("mesh_screenshot", "{}"), ("mesh_screenshot", "{\"device\":\"d\",\"seconds\":0}"),
            ("mesh_download", "{\"device\":\"d\"}"), ("mesh_download", "{\"device\":\"d\",\"path\":\" \"}"), ("mesh_download", "{\"path\":\"C:\\\\a\"}"),
            ("mesh_upload", "{\"device\":\"d\",\"path\":\"C:\\\\a\"}"), ("mesh_upload", "{\"device\":\"d\",\"file\":\"a.txt\"}"), ("mesh_upload", "{\"device\":\"d\",\"file\":\"a.txt\",\"path\":\"C:\\\\a\",\"overwrite\":1}"),
            ("mesh_lan", "{}"), ("mesh_lan", "{\"device\":\"d\",\"snmp\":\"yes\"}"), ("mesh_lan", "{\"device\":\"d\",\"subnet\":1}"), ("mesh_lan", "{\"device\":\"d\",\"ports\":8014}"),
            ("mesh_lan", "{\"device\":\"d\",\"seconds\":541}"),
            ("mesh_term_open", "{}"), ("mesh_term_open", "{\"device\":\"d\",\"shell\":\"bash\"}"), ("mesh_term_open", "{\"device\":\"d\",\"as_user\":1}"),
            ("mesh_term_send", "{\"text\":\"x\"}"), ("mesh_term_send", "{\"name\":\"T1\"}"), ("mesh_term_send", "{\"name\":\"T1\",\"text\":\"x\",\"key\":\"enter\"}"), ("mesh_term_send", "{\"name\":\"T1\",\"text\":1}"),
            ("mesh_term_send", "{\"name\":\"T1\",\"key\":\" \"}"), ("mesh_term_send", "{\"name\":\"T1\",\"key\":\"enter\",\"enter\":true}"), ("mesh_term_send", "{\"name\":\"T1\",\"text\":\"x\",\"enter\":\"no\"}"),
            ("mesh_term_send", "{\"name\":\"T1\",\"text\":\"x\",\"seconds\":0}"), ("mesh_term_send", "{\"name\":\"T\\t1\",\"text\":\"x\"}"), ("mesh_term_send", "{\"name\":\"T1\",\"text\":\"x\",\"until\":3}"),
            ("mesh_term_read", "{}"), ("mesh_term_read", "{\"name\":\"T1\",\"seconds\":541}"), ("mesh_term_close", "{}"), ("mesh_term_close", "{\"name\":\" \"}"),
            ("mesh_files", "{\"device\":\"d\"}"), ("mesh_files", "{\"action\":\"ls\"}"), ("mesh_files", "{\"device\":\"d\",\"action\":\"format\"}"), ("mesh_files", "{\"device\":\"d\",\"action\":\"rm\"}"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"rename\",\"path\":\"C:\\\\a\"}"), ("mesh_files", "{\"device\":\"d\",\"action\":\"rm\",\"path\":\"C:\\\\a\",\"to\":\"b\"}"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"put\",\"path\":\"C:\\\\a\"}"), ("mesh_files", "{\"device\":\"d\",\"action\":\"get\",\"path\":\"C:\\\\a\",\"file\":\"a.txt\"}"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"mkdir\",\"path\":\"C:\\\\a\",\"recurse\":true}"), ("mesh_files", "{\"device\":\"d\",\"action\":\"get\",\"path\":\"C:\\\\a\",\"overwrite\":true}"),
            ("mesh_files", "{\"device\":\"d\",\"action\":\"cancel\",\"path\":\"C:\\\\a\"}"), ("mesh_files", "{\"device\":\"d\",\"action\":\"cancel\",\"seconds\":5}"), ("mesh_files", "{\"device\":\"d\",\"action\":\"ls\",\"seconds\":0}"),
            ("mesh_input", "{\"device\":\"d\"}"), ("mesh_input", "{\"device\":\"d\",\"actions\":\" \"}"), ("mesh_input", "{\"actions\":\"move 1 1\"}"), ("mesh_input", "{\"device\":\"d\",\"actions\":\"move 1 1\",\"image_width\":1920}"),
            ("mesh_input", "{\"device\":\"d\",\"actions\":\"move 1 1\",\"image_width\":0,\"image_height\":1080}"),
            ("mesh_power", "{\"device\":\"d\"}"), ("mesh_power", "{\"device\":\"d\",\"action\":\"explode\"}"), ("mesh_power", "{\"action\":\"off\"}"), ("mesh_info", "{}"),
        };
        foreach (var item in refusals)
        {
            requests.Clear();
            var result = Call(server, item.Name, item.Args);
            Expect("MeshCentral: " + item.Name + " " + item.Args + " は頼まずに断る", requests.Count == 0 && (bool)result["isError"]);
        }
        reply = Line("run", "60 秒のうちに済まなかった");
        var late = Call(server, "mesh_run", "{\"device\":\"d\",\"command\":\"x\"}");
        Expect("MeshCentral: 待つ秒のうちに済まなかった答え（run）は、断りにしない", !(bool)late["isError"] && FirstText(late).Contains("済まなかった"));
        var unreachable = new McpServer("t", line => new Answer { Kind = "error", Text = "Tsuzuri に届かなかった（…）: x" }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        var lost = Call(unreachable, "mesh_run", "{\"device\":\"d\",\"command\":\"x\"}");
        Expect("MeshCentral: 届かなかったときは、送ったか分からないと添える", (bool)lost["isError"] && FirstText(lost).Contains("送ったか分からない"));
        var broken = new McpServer("t", line => { throw new InvalidOperationException("x"); }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        var failedRun = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"mesh_run\",\"arguments\":{\"device\":\"d\",\"command\":\"x\"}}}");
        Expect("MeshCentral: 受け口が失敗したら、送り直す前に mesh.ps1 -Status で確かめると言う", failedRun.Contains("mesh.ps1 で確かめる（-Status で") && !failedRun.Contains("watch.ps1"), failedRun);
        var failedType = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"mesh_term_send\",\"arguments\":{\"name\":\"T1\",\"text\":\"x\"}}}");
        Expect("MeshCentral: 打つ道具も、受け口が失敗したら、送り直す前に -Term read で確かめると言う", failedType.Contains("送ったか分からない") && failedType.Contains("-Term read"), failedType);
        var failedInfo = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"mesh_info\",\"arguments\":{\"device\":\"d\"}}}");
        Expect("MeshCentral: 読むだけの道具は、台本で頼み直してよいと言う", failedInfo.Contains("-Info で頼み直してよい"), failedInfo);
        var lostType = Call(unreachable, "mesh_term_send", "{\"name\":\"T1\",\"text\":\"x\"}");
        Expect("MeshCentral: 打った字が届かなかったときは、打ち直す前に確かめると添える", (bool)lostType["isError"] && FirstText(lostType).Contains("送ったか分からない") && FirstText(lostType).Contains("同じ入力"));
        var lostRead = Call(unreachable, "mesh_term_read", "{\"name\":\"T1\"}");
        Expect("MeshCentral: 読むだけの道具は、届かなくても「送ったか分からない」と言わない", (bool)lostRead["isError"] && !FirstText(lostRead).Contains("送ったか分からない"));
        var tools = McpServer.Tools().Select(tool => Map(tool)["name"] as string).ToList();
        Expect("MeshCentral: 道具の一覧に mesh_run・mesh_status・mesh_cancel・mesh_screenshot・mesh_download・mesh_upload・mesh_lan がある", new[] { "mesh_run", "mesh_status", "mesh_cancel", "mesh_screenshot", "mesh_download", "mesh_upload", "mesh_lan" }.All(tools.Contains));
    }

    /// <summary>通信の解析の道具（net_*。2026-12-12）が、net.ps1 と同じ頼みを送るか・引数を確かめてから送るか。</summary>
    private static void Net()
    {
        var requests = new List<string>();
        var server = new McpServer("tab-3", line => { requests.Add(line); return Answer.FromLine(Line("ok", "済んだ")); }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        Func<string, string> b64 = text => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var empty = b64(string.Empty);
        var cases = new (string Name, string Args, string Expected)[]
        {
            ("net_lan", "{}", "net\tlan\ttab-3\t" + empty + "\t"),
            ("net_lan", "{\"subnet\":\" 192.168.1.0/24 \",\"snmp\":true}", "net\tlan\ttab-3\t" + b64("192.168.1.0/24") + "\tsnmp"),
            ("net_lan", "{\"ports\":\"8014, 10443\"}", "net\tlan\ttab-3\t" + empty + "\tports=8014,10443"),
            ("net_lan", "{\"ports\":\"8014,\\t10443\\n\"}", "net\tlan\ttab-3\t" + empty + "\tports=8014,10443"),
            ("net_listen", "{\"seconds\":300}", "net\tlisten\ttab-3\t" + empty + "\t300,0"),
            ("net_terminal", "{\"seconds\":120,\"after\":30}", "net\tterminal\ttab-3\t" + empty + "\t120,30"),
            ("net_browser", "{}", "net\tbrowser\ttab-3\t" + empty + "\t0"),
            ("net_browser", "{\"after\":57}", "net\tbrowser\ttab-3\t" + empty + "\t57"),
            ("net_who", "{\"target\":\" example.com \"}", "net\twho\ttab-3\t" + b64("example.com") + "\t"),
            ("net_read", "{\"id\":2}", "net\tread\ttab-3\t" + empty + "\t2,0"),
            ("net_read", "{\"id\":2,\"from\":20000}", "net\tread\ttab-3\t" + empty + "\t2,20000"),
            ("net_stop", "{\"id\":4}", "net\tstop\ttab-3\t" + empty + "\t4"),
            ("net_list", "{}", "net\tlist\ttab-3\t" + empty + "\t"),
        };
        foreach (var item in cases)
        {
            requests.Clear();
            var result = Call(server, item.Name, item.Args);
            Expect("通信の解析: " + item.Name + " " + item.Args + " の頼みが net.ps1 と同じ形", requests.Count == 1 && requests[0] == item.Expected && !(bool)result["isError"],
                   requests.Count == 1 ? requests[0].Replace("\t", "|") : requests.Count.ToString());
        }
        var refusals = new (string Name, string Args)[]
        {
            ("net_lan", "{\"subnet\":1}"), ("net_lan", "{\"snmp\":\"yes\"}"), ("net_listen", "{}"), ("net_listen", "{\"seconds\":1.5}"), ("net_terminal", "{\"seconds\":60,\"after\":\"x\"}"),
            ("net_browser", "{\"after\":\"x\"}"), ("net_who", "{}"), ("net_who", "{\"target\":\" \"}"), ("net_read", "{}"), ("net_read", "{\"id\":1,\"from\":\"x\"}"), ("net_stop", "{}"),
            ("net_lan", "{\"ports\":8014}"),
        };
        foreach (var item in refusals)
        {
            requests.Clear();
            var result = Call(server, item.Name, item.Args);
            Expect("通信の解析: " + item.Name + " " + item.Args + " は頼まずに断る", requests.Count == 0 && (bool)result["isError"]);
        }
        var broken = new McpServer("t", line => { throw new InvalidOperationException("x"); }, File.ReadAllBytes, ms => { }, () => DateTime.UtcNow);
        var failedLan = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"net_lan\",\"arguments\":{}}}");
        Expect("通信の解析: 受け口が失敗したら、頼み直す前に net.ps1 -List で確かめると言う", failedLan.Contains("net.ps1 -List") && !failedLan.Contains("watch.ps1"), failedLan);
        var failedWho = broken.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"net_who\",\"arguments\":{\"target\":\"x\"}}}");
        Expect("通信の解析: 読むだけの道具は net.ps1 で頼み直してよい", failedWho.Contains("台本の net.ps1（道具ではない") && failedWho.Contains("頼み直してよい"), failedWho);
    }

    /// <summary>Tsuzuri が許可を尋ねずに使わせる道具（MainWindow.Ai.cs の McpAllowed）が、画面を見る道具と、ブラウザの読むだけの道具（McpServer.BrowserReadTools）にそろっているか。</summary>
    private static void Allowed(string aiFile)
    {
        if (aiFile == null) return;
        var source = File.ReadAllText(aiFile);
        var match = System.Text.RegularExpressions.Regex.Match(source, @"McpAllowed =\s*\{([^}]*)\}");
        var listed = System.Text.RegularExpressions.Regex.Matches(match.Groups[1].Value, "\"([a-z_]+)\"").Select(m => m.Groups[1].Value).OrderBy(n => n).ToList();
        var expected = new[] { "watch_shot", "watch_start", "watch_status", "watch_frame", "watch_stop", "mesh_run", "mesh_status", "mesh_cancel", "mesh_screenshot", "mesh_download", "mesh_upload", "mesh_lan", "mesh_term_open", "mesh_term_send", "mesh_term_read", "mesh_term_close", "mesh_files", "mesh_input", "mesh_power", "mesh_info" }.Concat(McpServer.BrowserReadTools).Concat(McpServer.NetToolNames).OrderBy(n => n).ToList();
        Expect("尋ねない道具は、画面を見る道具・ブラウザの読むだけの道具・MeshCentral の道具（利用者の判断: 許している間は確かめずに）・通信の解析の道具（利用者の考え: AI が自由に使う）だけ（MainWindow.Ai.cs の McpAllowed）", match.Success && listed.SequenceEqual(expected), string.Join(",", listed));
        var tools = McpServer.Tools().Select(tool => Map(tool)["name"] as string).ToList();
        Expect("尋ねない道具は、どれも本当にある道具", listed.All(tools.Contains));
    }

    /// <summary>受け口のプロセスを動かし、標準入出力と本物のパイプで確かめる。</summary>
    private static void EndToEnd(string bridge, string work)
    {
        var pipe = "tsuzuri-mcp-check-" + Process.GetCurrentProcess().Id;
        var received = new List<string>();
        var image = Path.Combine(work, "shot.png");
        File.WriteAllBytes(image, new byte[] { 1, 2, 3, 4 });
        var cancel = new CancellationTokenSource();
        var serverTask = Task.Run(() =>
        {
            while (!cancel.IsCancellationRequested)
            {
                using (var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                {
                    try
                    {
                        server.WaitForConnectionAsync(cancel.Token).Wait();
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    var reader = new StreamReader(server, Encoding.UTF8);
                    var line = reader.ReadLine();
                    lock (received) received.Add(line);
                    var answer = line.StartsWith("watch-start") ? Line("ok", "撮った「日本語の題」", image) : Line("error", "許していない");
                    var writer = new StreamWriter(server, new UTF8Encoding(false));
                    writer.WriteLine(answer);
                    writer.Flush();   // WaitForPipeDrain は Mac では使えない（読み終わるのは受け口の側が 1 行を読んだとき）
                    reader.ReadLine();   // 受け口が閉じるまで待つ（閉じれば null）
                }
            }
        });

        var start = new ProcessStartInfo("dotnet", "\"" + bridge + "\" --pipe " + pipe + " --tab T9")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        using (var process = Process.Start(start))
        {
            var input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            input.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}");
            var first = Read(process);
            Expect("受け口: initialize に答える", first != null && first.Contains("\"protocolVersion\":\"2025-06-18\""), first);
            input.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            input.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"watch_shot\",\"arguments\":{}}}");
            var shot = Read(process);
            var reply = shot != null ? Map(Json.Parse(shot)) : null;
            var content = reply != null ? List(Map(reply["result"])["content"]) : null;
            Expect("受け口: パイプで頼み、日本語の答えと画像を返す", content != null && content.Count == 2 && (Map(content[0])["text"] as string).StartsWith("撮った「日本語の題」")
                   && Map(content[1])["data"] as string == Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }), shot);
            lock (received) Expect("受け口: 頼みに会話の印（引数の --tab）と mcp が付く", received.Contains("watch-start\t0\t1000\t0\tT9\tmcp"), string.Join("|", received));

            // 届かないパイプ: 答えは isError（落ちない）
            input.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"watch_status\",\"arguments\":{}}}");
            var status = Read(process);
            Expect("受け口: Tsuzuri の断りは isError", status != null && status.Contains("\"isError\":true") && status.Contains("許していない"), status);

            // 頼んですぐ標準入力を閉じても、答えは書いてから終わる
            input.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/list\"}");
            input.Close();   // 標準入力を閉じたら終わる
            var last = Read(process);
            Expect("受け口: 標準入力を閉じる直前の頼みにも答える", last != null && last.Contains("watch_shot"), last);
            Expect("受け口: 標準入力を閉じたら終わる", process.WaitForExit(5000));
            if (!process.HasExited) process.Kill();
        }
        cancel.Cancel();
        try
        {
            serverTask.Wait(2000);
        }
        catch (Exception)
        {
        }
    }

    private static string Read(Process process)
    {
        var task = process.StandardOutput.ReadLineAsync();
        return task.Wait(10000) ? task.Result : null;
    }
}
