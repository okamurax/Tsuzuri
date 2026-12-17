using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace TsuzuriMcp
{
    /// <summary>Tsuzuri の答え（パイプの 1 行を読んだもの）。</summary>
    public sealed class Answer
    {
        /// <summary>ok（済んだ・できた）・run（見張りが続いている）・error。</summary>
        public string Kind;
        public string Text;
        /// <summary>答えに付ける画像のファイル（MCP の頼みのときだけ Tsuzuri が付ける）。</summary>
        public List<string> Images = new List<string>();

        /// <summary>Tsuzuri から空の行が返ったときの文。</summary>
        public const string NoAnswer = "Tsuzuri から答えが無かった。";

        /// <summary>パイプの 1 行（種類\tBase64(文)[\tBase64(画像のパスを改行で並べたもの)]）を読む。</summary>
        public static Answer FromLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return new Answer { Kind = "error", Text = NoAnswer };
            var parts = line.Split('\t');
            var answer = new Answer { Kind = parts[0], Text = parts.Length > 1 ? Decode(parts[1]) : string.Empty };
            if (parts.Length > 2)
                foreach (var path in Decode(parts[2]).Split('\n'))
                    if (path.Trim().Length > 0) answer.Images.Add(path.Trim());
            return answer;
        }

        private static string Decode(string base64)
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            }
            catch (FormatException)
            {
                return base64;
            }
        }
    }

    /// <summary>
    /// Tsuzuri の「画面を見る」を MCP の道具にする（2026-12-10。試し。利用者の判断: watch だけ MCP で試す）。
    /// 道具の呼び出しを、watch.ps1 と同じパイプの頼み（watch-start・watch-status・watch-frame・watch-stop）に置き換えて、Tsuzuri の答えを道具の答えにする。
    /// 頼みの終わりに「mcp」を付けると、Tsuzuri はコマの画像のパスを答えに足し、ここで画像として道具の答えに付ける（Read で読み直す往復が要らない）。
    /// 画面には頼らない（Mac の試験 tools/mcp-check で、パイプの代わりを渡して動かす）。
    /// </summary>
    public sealed partial class McpServer
    {
        private readonly string _tab;
        private readonly Func<string, Answer> _ask;
        private readonly Func<string, byte[]> _read;
        private readonly Action<int> _sleep;
        private readonly Func<DateTime> _now;

        public const int MaxSeconds = 3600;
        public const int MaxWaitSeconds = 90;

        /// <param name="tab">会話の印（MDEDITOR_AI_TAB と同じ）。記録・コマ・止めるは、始めた会話だけ。</param>
        /// <param name="ask">Tsuzuri に 1 行の頼みを送り、答えを返す。</param>
        /// <param name="read">画像のファイルを読む（読めなければ例外）。</param>
        public McpServer(string tab, Func<string, Answer> ask, Func<string, byte[]> read, Action<int> sleep, Func<DateTime> now)
        {
            _tab = tab ?? string.Empty;
            _ask = ask;
            _read = read;
            _sleep = sleep;
            _now = now;
        }

        private const string Common = "Tsuzuri の「画面を見る」（この会話でまだ読んでいなければ、使う前に Tsuzuri の決まりのファイル rules-watch.md を読む。今の状態に「画面を見る」の段があるときだけ。見るだけ）。";

        /// <summary>受け口の案内（initialize の instructions。道具ごとに繰り返さない）。</summary>
        public const string Instructions =
            "Tsuzuri の「画面を見る」の道具（watch_shot・watch_start・watch_status・watch_frame・watch_stop）。決まりは Tsuzuri の決まりのファイル rules-watch.md（watch.ps1 と同じ働き）。" +
            "決まりのファイル・今の状態・答えの文の中の watch.ps1 の書き方は、この道具のことと読み替える: -Shot は watch_shot、-Start は watch_start（-Seconds は seconds、-Interval は interval、-Small は small、-NoWait は no_wait、-Area \"x,y,w,h\" は x・y・width・height、-Until は until、-All は keep_all）、" +
            "-Shot -Ref n は watch_shot の ref、-Shot -Area \"x,y,w,h\" は watch_shot の x・y・width・height、-Status は watch_status、-Frame N は watch_frame の number（-Whole は whole）、-Stop は watch_stop。画像は答えに付いてくるので、Read で読み直さなくてよい（答えに「読めなかった」とある画像だけ Read で読む）。" +
            "\nTsuzuri のブラウザの道具（browser_*）。決まりは Tsuzuri の決まりのファイル rules-browser.md（browser.ps1 と同じ働き）。1 回に 1 つ呼び、答えを見てから次を呼ぶ（並べて呼ばない）。決まりのファイル・今の状態・答えの文の中の browser.ps1 の書き方は、この道具のことと読み替える: " +
            "-Read は browser_read、-Click -Ref n は browser_click の ref（-Double は double）、-Fill -Ref n -Text は browser_fill の ref と text（-TextFile も text）、" +
            "-Select -Ref n -Choice は browser_select の ref と choice、-Key は browser_key、-Scroll -Pages は browser_scroll の pages、-Go は browser_go、-Back は browser_back、" +
            "-Tabs は browser_tabs、-Tab n は browser_tab の number、-Net は browser_net（-Filter は filter）、-Net -Request n は browser_net_request の number、-Net -Save n は browser_net_save、" +
            "-Net -Clear は browser_net_clear、-Console は browser_console、-Dom は browser_dom（-Selector は selector、-Depth は depth）、-Html -Selector は browser_html の selector。-From n は、どの道具でも from（-Net -Filter … -From n なら filter も同じに付ける）。" +
            "\nTsuzuri の MeshCentral の端末の道具（mesh_run・mesh_cancel・mesh_screenshot・mesh_download・mesh_upload・mesh_lan・mesh_term_open・mesh_term_send・mesh_term_read・mesh_term_close・mesh_files・mesh_input・mesh_power・mesh_info・mesh_status）。決まりは Tsuzuri の決まりのファイル rules-mesh.md（mesh.ps1 と同じ働き）。1 回に 1 つ呼び、答えを見てから次を呼ぶ。決まりのファイル・今の状態・答えの文の中の mesh.ps1 の書き方は、この道具のことと読み替える: " +
            "-Run は mesh_run（-Device は device、-Command と -CommandFile の中身は command、-Shell は shell、-Seconds は seconds、-AsUser は as_user）、-Cancel は mesh_cancel、-Screenshot は mesh_screenshot、" +
            "-Download は mesh_download（-Path は path）、-Upload は mesh_upload（-File は file、-Path は path、-Overwrite は overwrite）、-Lan は mesh_lan（-Subnet は subnet、-Snmp は snmp、-Ports は ports）、-Status は mesh_status。-Screenshot・-Download・-Upload・-Lan の -Seconds も seconds。" +
            "-Term open は mesh_term_open（-Shell は shell、-AsUser は as_user）、-Term send は mesh_term_send（-Name は name、-Text と -TextFile の中身は text、-Key は key、-NoEnter は enter を false、-Until は until、-Seconds は seconds）、" +
            "-Term read は mesh_term_read（-Name は name、-Until は until、-Seconds は seconds）、-Term close は mesh_term_close（-Name は name）、" +
            "-Files ls・mkdir・rm・rename・copy・move・get・put・cancel は mesh_files の action（-Path は path、-To は to、-File は file、-Recurse は recurse、-Overwrite は overwrite、-Seconds は seconds）、" +
            "-Desktop は mesh_input（-Actions と -ActionsFile の中身は actions、-Image 幅x高さ は image_width と image_height）、-Power wake・reset・sleep・off は mesh_power の action、-Info は mesh_info。" +
            "\nTsuzuri の通信の解析の道具（net_lan・net_listen・net_terminal・net_browser・net_who・net_read・net_stop・net_list）。決まりは Tsuzuri の決まりのファイル rules-net.md（net.ps1 と同じ働き）。決まりのファイル・答えの文の中の net.ps1 の書き方は、この道具のことと読み替える: " +
            "-Lan は net_lan（-Subnet は subnet、-Snmp は snmp、-Ports は ports）、-Listen は net_listen（-Seconds は seconds、-After は after）、-Terminal は net_terminal（同じ）、-Browser は net_browser（-After は after）、-Who は net_who の target、" +
            "-Read -Id n は net_read の id（-From は from）、-Stop -Id n は net_stop の id、-List は net_list。" +
            "\nどれも、答えが「Tsuzuri の MCP の受け口で失敗した」のときに書いてある「台本の browser.ps1」「台本の watch.ps1」「台本の mesh.ps1」「台本の net.ps1」だけは読み替えない（道具ではなく台本そのもの。Bash で powershell -File で動かす）。";

        /// <summary>道具の一覧（tools/list）。</summary>
        public static List<object> Tools()
        {
            return new List<object>
            {
                Tool("watch_shot", "今の対象を 1 枚撮って、その画像をこの答えに付けて返す。範囲を指すと、新しく撮った全体の絵からその所だけを切り出して返す（渡す絵が小さくなる。画素の細かさは全体と同じで、拡大はしない）: " +
                                   "x・y・width・height は全体の絵の画素（左上が 0,0。前に読んだ全体の絵の上で測ったもの）。ref はブラウザの部品の番号（この会話が最後に browser_read で読んだ一覧のもの。今の状態の「画面を見る」の段の対象が「Tsuzuri のブラウザのウィンドウ」のときだけ。その部品の周りを撮る）。範囲を指さなければ全体。" + Common,
                    Schema(
                        Prop("ref", "integer", "ブラウザの部品の番号（この会話が最後に browser_read で読んだ一覧のもの）"),
                        Prop("x", "integer", "範囲の左（全体の絵の画素。x・y・width・height は 4 つそろえて付ける）"),
                        Prop("y", "integer", "範囲の上（全体の絵の画素）"),
                        Prop("width", "integer", "範囲の幅（画素）"),
                        Prop("height", "integer", "範囲の高さ（画素）"))),
                Tool("watch_start", "対象をしばらく録画（見張り）する。細かい間隔で撮って変わったコマだけを残し、何秒にどこが変わったかの記録の文を返す（画像は watch_frame で選んで見る）。" +
                                    "no_wait が無ければ、見張りが済むまで待ってから記録を返す（seconds が " + MaxWaitSeconds + " を超えるときは no_wait が要る。そのときは watch_status で記録を読む）。" + Common,
                    Schema(
                        Prop("seconds", "integer", "見張る長さ（秒。1〜" + MaxSeconds + "。無ければ 30）"),
                        Prop("interval", "number", "撮る間隔（秒。0.2〜10。無ければ 1。一瞬で消える変化を捕まえたいときは短く（そのときは seconds も短く）、動き続ける画面は 1 くらい）"),
                        Prop("small", "boolean", "点滅するカーソルのような小さな変化も拾う（範囲を指して、小さな印の変化を待つときも付ける）"),
                        Prop("no_wait", "boolean", "見張りを始めたらすぐ返す（済むのを待たない）"),
                        Prop("x", "integer", "見張る範囲の左（全体の絵の画素。x・y・width・height は 4 つそろえて付ける。付けなければウィンドウ全体）"),
                        Prop("y", "integer", "見張る範囲の上（画素）"),
                        Prop("width", "integer", "見張る範囲の幅（画素）"),
                        Prop("height", "integer", "見張る範囲の高さ（画素）"),
                        Prop("until", "string", "早く済ませる決まり。change: 変わったらすぐ済む。settle: 1 秒ほど（撮る間隔 2 つ分より短くはしない）変わらなければ済む（一度も変わらないまま済むこともある）。付ければ seconds は「長くても、ここまで」、付けなければ seconds まで"),
                        Prop("keep_all", "boolean", "間引かない（変わっていないコマも全部残す。3600 枚まで。seconds ÷ interval + 1 が 3600 を超える頼みは断られる）"))),
                Tool("watch_status", "この会話の、動いている見張りか最後の見張りの記録を返す（ほかの会話の見張りは読めない）。" + Common, Schema()),
                Tool("watch_frame", "記録のコマの画像をこの答えに付けて返す。ふつうは変わった所だけ（離れていくつかあれば、場所ごとの画像）。whole なら全体。" + Common,
                    Schema(new[] { "number" },
                        Prop("number", "integer", "コマの番号（記録の文にあるもの）"),
                        Prop("whole", "boolean", "変わった所だけでなく、全体の画像にする"))),
                Tool("watch_stop", "この会話が始めた、動いている見張りを止めて、記録を返す。" + Common, Schema()),
            }.Concat(BrowserTools()).Concat(MeshTools()).Concat(NetTools()).ToList();
        }

        private static Dictionary<string, object> Tool(string name, string description, Dictionary<string, object> schema)
        {
            return new Dictionary<string, object> { { "name", name }, { "description", description }, { "inputSchema", schema } };
        }

        private static KeyValuePair<string, object> Prop(string name, string type, string description)
        {
            return new KeyValuePair<string, object>(name, new Dictionary<string, object> { { "type", type }, { "description", description } });
        }

        private static Dictionary<string, object> Schema(params KeyValuePair<string, object>[] props)
        {
            return Schema(new string[0], props);
        }

        private static Dictionary<string, object> Schema(string[] required, params KeyValuePair<string, object>[] props)
        {
            var properties = new Dictionary<string, object>();
            foreach (var prop in props) properties[prop.Key] = prop.Value;
            var schema = new Dictionary<string, object> { { "type", "object" }, { "properties", properties }, { "additionalProperties", false } };
            if (required.Length > 0) schema["required"] = new List<object>(required);
            return schema;
        }

        /// <summary>
        /// JSON-RPC の 1 行を受け取り、返す 1 行を返す（知らせ（id の無いもの）には null）。
        /// </summary>
        public string Handle(string line)
        {
            try
            {
                return HandleCore(line);
            }
            catch (Exception ex)
            {
                return Error(null, -32603, "Tsuzuri の MCP の受け口で失敗した: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        private string HandleCore(string line)
        {
            Dictionary<string, object> message;
            try
            {
                message = Json.Parse(line) as Dictionary<string, object>;
            }
            catch (FormatException ex)
            {
                return Error(null, -32700, "JSON として読めない: " + ex.Message);
            }
            if (message == null) return Error(null, -32600, "頼みの形ではない");

            object id;
            var hasId = message.TryGetValue("id", out id);
            var method = Get(message, "method") as string;
            var parameters = Get(message, "params") as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (!hasId) return null;   // 知らせ（notifications/initialized など）には答えない

            switch (method)
            {
                case "initialize":
                    var version = Get(parameters, "protocolVersion") as string;
                    return Result(id, new Dictionary<string, object>
                    {
                        { "protocolVersion", string.IsNullOrEmpty(version) ? "2025-06-18" : version },
                        { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object>() } } },
                        { "serverInfo", new Dictionary<string, object> { { "name", "tsuzuri" }, { "version", "1" } } },
                        { "instructions", Instructions },
                    });
                case "ping":
                    return Result(id, new Dictionary<string, object>());
                case "tools/list":
                    return Result(id, new Dictionary<string, object> { { "tools", Tools() } });
                case "tools/call":
                    var name = Get(parameters, "name") as string;
                    var arguments = Get(parameters, "arguments") as Dictionary<string, object> ?? new Dictionary<string, object>();
                    try
                    {
                        return Result(id, Call(name, arguments));
                    }
                    catch (Exception ex)
                    {
                        // 答えを返さないと、Claude Code は道具の呼び出しを待ち続ける
                        return Result(id, Refuse("Tsuzuri の MCP の受け口で失敗した（" + ex.GetType().Name + " " + ex.Message + "）。" + Fallback(name)));
                    }
                default:
                    return Error(id, -32601, "知らない頼み: " + method);
            }
        }

        /// <summary>受け口が失敗したときの続け方。ブラウザの操作は Tsuzuri に届いたあとで失敗したこともあるので、やり直す前に今のページを見る。</summary>
        private static string Fallback(string name)
        {
            if (name != null && name.StartsWith("browser_", StringComparison.Ordinal))
                return Array.IndexOf(BrowserReadTools, name) >= 0
                    ? "台本の browser.ps1（道具ではない。Bash で powershell -File で動かす）で頼み直してよい。"
                    : "台本の browser.ps1（道具ではない。Bash で powershell -File で動かす）を使う。頼んだ操作がされたかは分からないので、同じ操作をする前に、台本の browser.ps1 -Read で今のページを見て確かめる。";
            if (name != null && name.StartsWith("mesh_", StringComparison.Ordinal))
                return name == "mesh_status" || name == "mesh_info" || name == "mesh_term_read"
                    ? "台本の mesh.ps1（道具ではない。Bash で powershell -File で動かす）の " + (name == "mesh_status" ? "-Status" : name == "mesh_info" ? "-Info" : "-Term read") + " で頼み直してよい。"
                    : "台本の mesh.ps1（道具ではない。Bash で powershell -File で動かす）を使う。送ったか分からないので、同じ頼みを送る前に、台本の mesh.ps1 で確かめる（" +
                      (name == "mesh_term_send" || name == "mesh_term_open" || name == "mesh_term_close" ? "-Status で開いている対話の端末を見て、-Term read で、打った文が出力に出ているかを見る（出ていなくても、送られていないとは限らない。届かなかった答えと一緒に読まれて、もう残っていないことがある。打ち直す前に、読むだけのコマンドで結果を確かめる）"
                       : name == "mesh_files" ? "-Files ls でフォルダを見て、-Status で続いている送り受けを見る"
                       : name == "mesh_input" ? "-Screenshot で画面を撮って、操作が効いたかを見る"
                       : name == "mesh_power" ? "-Status で、端末がつながっているかを見る"
                       : "-Status で、答えを待っているコマンド・まだ渡していない答えがあるかを見る") + "）。";
            if (name != null && name.StartsWith("net_", StringComparison.Ordinal))
                return name == "net_lan" || name == "net_listen" || name == "net_terminal" || name == "net_stop"
                    ? "台本の net.ps1（道具ではない。Bash で powershell -File で動かす）を使う。始まったか・止まったか分からないので、同じ頼みの前に、台本の net.ps1 -List で確かめる。"
                    : "台本の net.ps1（道具ではない。Bash で powershell -File で動かす）で頼み直してよい。";
            return "台本の watch.ps1（道具ではない。Bash で powershell -File で動かす）で頼み直してよい。";
        }

        /// <summary>道具を呼ぶ（tools/call の result）。</summary>
        public Dictionary<string, object> Call(string name, Dictionary<string, object> arguments)
        {
            switch (name)
            {
                case "watch_shot":
                    return Shot(arguments);
                case "watch_start":
                    return Start(arguments);
                case "watch_status":
                    return Reply(_ask(Request("watch-status")));
                case "watch_frame":
                    int number;
                    if (!Integer(arguments, "number", out number)) return Refuse("number（コマの番号）を付ける（何も頼んでいない）。");
                    return Reply(_ask(Request("watch-frame", number.ToString(CultureInfo.InvariantCulture), Flag(arguments, "whole") ? "whole" : "part")));
                case "watch_stop":
                    return Reply(_ask(Request("watch-stop")));
                default:
                    return CallBrowser(name, arguments) ?? CallMesh(name, arguments) ?? CallNet(name, arguments) ?? Refuse("知らない道具: " + name);
            }
        }

        /// <summary>1 枚撮る（範囲を指せば、その所だけ。2026-12-10）。範囲が無ければ今までどおり watch-start の 0 秒。</summary>
        private Dictionary<string, object> Shot(Dictionary<string, object> arguments)
        {
            var area = new[] { "x", "y", "width", "height" };
            var given = area.Count(arguments.ContainsKey);
            if (arguments.ContainsKey("ref"))
            {
                int reference;
                if (given > 0) return Refuse("ref と x・y・width・height は、どちらか一方だけ（何も頼んでいない）。");
                if (!Integer(arguments, "ref", out reference) || reference < 1) return Refuse("ref は 1 以上の整数（browser_read の部品の番号。何も頼んでいない）。");
                return Reply(_ask(Request("watch-shot", "ref:" + reference.ToString(CultureInfo.InvariantCulture))));
            }
            if (given == 0) return Reply(_ask(Request("watch-start", "0", "1000", "0")));
            if (given < 4) return Refuse("x・y・width・height は 4 つそろえて付ける（何も頼んでいない）。");
            var values = new int[4];
            for (var index = 0; index < 4; index++)
                if (!Integer(arguments, area[index], out values[index])) return Refuse(area[index] + " は整数（何も頼んでいない）。");
            if (values[0] < 0 || values[1] < 0 || values[2] < 1 || values[3] < 1) return Refuse("x・y は 0 以上、width・height は 1 以上（何も頼んでいない）。");
            return Reply(_ask(Request("watch-shot", "area:" + string.Join(",", values.Select(value => value.ToString(CultureInfo.InvariantCulture))))));
        }

        private Dictionary<string, object> Start(Dictionary<string, object> arguments)
        {
            int seconds;
            if (!arguments.ContainsKey("seconds")) seconds = 30;
            else if (!Integer(arguments, "seconds", out seconds)) return Refuse("seconds は整数の秒（何も頼んでいない）。");
            double interval = 1;
            if (arguments.ContainsKey("interval") && !(Get(arguments, "interval") is double)) return Refuse("interval は秒の数（何も頼んでいない）。");
            if (arguments.ContainsKey("interval")) interval = (double)arguments["interval"];
            var noWait = Flag(arguments, "no_wait");
            if (seconds < 1) return Refuse("seconds は 1 以上（1 枚だけなら watch_shot。何も頼んでいない）。");
            if (!noWait && seconds > MaxWaitSeconds) return Refuse("seconds が " + MaxWaitSeconds + " を超えるときは no_wait を付け、記録は watch_status で読む（何も頼んでいない）。");

            var ms = (int)Math.Round(interval * 1000);
            var flags = Flag(arguments, "small") ? "1" : "0";
            var names = new[] { "x", "y", "width", "height" };
            var given = names.Count(arguments.ContainsKey);
            if (given > 0)
            {
                var values = new int[4];
                if (given < 4) return Refuse("範囲は x・y・width・height の 4 つをそろえて付ける（何も頼んでいない）。");
                for (var index = 0; index < 4; index++)
                    if (!Integer(arguments, names[index], out values[index])) return Refuse("x・y・width・height は整数（画素。何も頼んでいない）。");
                if (values[0] < 0 || values[1] < 0 || values[2] < 1 || values[3] < 1) return Refuse("x・y は 0 以上、width・height は 1 以上（何も頼んでいない）。");
                flags += ";area:" + string.Join(",", values.Select(value => value.ToString(CultureInfo.InvariantCulture)));
            }
            if (arguments.ContainsKey("until"))
            {
                var until2 = Get(arguments, "until") as string;
                if (until2 != "change" && until2 != "settle") return Refuse("until は change か settle（何も頼んでいない）。");
                flags += ";until:" + until2;
            }
            if (Flag(arguments, "keep_all")) flags += ";all";
            var answer = _ask(Request("watch-start", seconds.ToString(CultureInfo.InvariantCulture), ms.ToString(CultureInfo.InvariantCulture), flags));
            if (noWait || answer.Kind != "run") return Reply(answer);

            // 済むまで待ってから、記録を 1 度だけ返す（watch.ps1 と同じ）
            var until = _now().AddSeconds(seconds + 25);
            while (true)
            {
                _sleep(arguments.ContainsKey("until") ? 300 : 1000);   // 早く済ませる決まりがあれば、済んだのを早く知る
                answer = _ask(Request("watch-status"));
                if (answer.Kind != "run" || _now() > until) break;
            }
            return Reply(answer);
        }

        /// <summary>頼みの 1 行（タブ区切り。終わりに会話の印と「mcp」）。</summary>
        private string Request(string kind, params string[] fields)
        {
            var builder = new StringBuilder(kind);
            foreach (var field in fields) builder.Append('\t').Append(field);
            builder.Append('\t').Append(_tab).Append('\t').Append("mcp");
            return builder.ToString();
        }

        private Dictionary<string, object> Reply(Answer answer)
        {
            var content = new List<object> { Text(answer.Text) };
            var index = 0;
            var attached = 0;
            foreach (var path in answer.Images)
            {
                index++;
                try
                {
                    content.Add(new Dictionary<string, object> { { "type", "image" }, { "data", Convert.ToBase64String(_read(path)) }, { "mimeType", "image/png" } });
                    attached++;
                }
                catch (Exception ex)
                {
                    content.Add(Text("画像 " + index + " を読めなかった（" + ex.Message + "）。上の文の画像のファイルを Read で読む。"));
                }
            }
            if (answer.Images.Count > 0)
                content[0] = Text(answer.Text + (attached == answer.Images.Count
                    ? "\n（画像は、上の文に書いた順に、この答えに付けてある。Read で読み直さなくてよい）"
                    : "\n（画像は、上の文に書いた順に、この答えに付けてある。付けられなかった画像は、下の行のとおり Read で読む）"));
            return new Dictionary<string, object> { { "content", content }, { "isError", answer.Kind == "error" } };
        }

        private static Dictionary<string, object> Refuse(string text)
        {
            return new Dictionary<string, object> { { "content", new List<object> { Text(text) } }, { "isError", true } };
        }

        private static Dictionary<string, object> Text(string text)
        {
            return new Dictionary<string, object> { { "type", "text" }, { "text", text ?? string.Empty } };
        }

        private static object Get(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }

        private static bool Flag(Dictionary<string, object> map, string key)
        {
            return Get(map, key) is bool && (bool)map[key];
        }

        private static bool Integer(Dictionary<string, object> map, string key, out int value)
        {
            value = 0;
            var number = Get(map, key);
            if (!(number is double)) return false;
            var d = (double)number;
            if (d != Math.Floor(d) || d < int.MinValue || d > int.MaxValue) return false;
            value = (int)d;
            return true;
        }

        private static string Result(object id, object result)
        {
            return Json.Write(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "result", result } });
        }

        private static string Error(object id, int code, string message)
        {
            return Json.Write(new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" }, { "id", id }, { "error", new Dictionary<string, object> { { "code", code }, { "message", message } } },
            });
        }
    }
}
