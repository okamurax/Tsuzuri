using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TsuzuriMcp
{
    /// <summary>
    /// Tsuzuri のブラウザを MCP の道具にする（2026-12-10。試し。利用者の判断: watch に続いてブラウザも MCP にする）。
    /// 道具の呼び出しを、browser.ps1 と同じパイプの頼み（browser\t種類\t会話の印\tBase64(引数)\t数）に置き換える。答えは ok か error と文だけ（画像は無い。画面で見るのは watch_*）。
    /// 引数の決まり（要るもの・組み合わせ）は browser.ps1 と同じに、頼む前にここで確かめる。
    /// </summary>
    public sealed partial class McpServer
    {
        private const string BrowserCommon = "Tsuzuri のブラウザ（この会話でまだ読んでいなければ、使う前に Tsuzuri の決まりのファイル rules-browser.md を読む。利用者が「AI に任せる」を押している間だけ。今の状態の「ブラウザ」の段で分かる。browser_* は 1 回に 1 つ: 並べて呼ばず、答えを見てから次を呼ぶ）。";
        private const string FromNote = "（続きを読むとき。答えの終わりの「-From n」の n をそのまま。初めからなら 0 か無し）";

        /// <summary>押せるキー（browser.ps1 の -Key と同じ）。</summary>
        public static readonly string[] BrowserKeys = { "enter", "tab", "escape", "backspace", "delete", "space", "up", "down", "left", "right", "pageup", "pagedown", "home", "end" };

        /// <summary>
        /// ページを変えない道具（読むだけのものと、ページの変化を取って解析する道具（2026-12-12。利用者の考え: AI が自由に始め・止め・読む））。
        /// Tsuzuri はこれだけを許可を尋ねずに使わせる（MainWindow.Ai.cs の AiSettings）。
        /// </summary>
        public static readonly string[] BrowserReadTools = { "browser_read", "browser_tabs", "browser_net", "browser_net_request", "browser_console", "browser_dom", "browser_html",
                                                             "browser_snap", "browser_diff", "browser_record", "browser_record_read", "browser_record_stop", "browser_changes" };

        private static List<object> BrowserTools()
        {
            return new List<object>
            {
                Tool("browser_read", "前に出ているタブのページの場所・題・本文（from の字から 20000 字）と、押せる・入力できる部品の番号付きの一覧を返す。番号はこの読みのもの（ページが変わったら読み直す）。" + BrowserCommon,
                    Schema(Prop("from", "integer", "本文の何字目から（0 から数える）" + FromNote))),
                Tool("browser_click", "部品を押す（番号は browser_read の一覧のもの）。" + BrowserCommon,
                    Schema(new[] { "ref" }, Prop("ref", "integer", "部品の番号"), Prop("double", "boolean", "2 回続けて押す（ダブルクリック）"))),
                Tool("browser_fill", "入力欄の中身を、この文に置き換える。" + BrowserCommon,
                    Schema(new[] { "ref", "text" }, Prop("ref", "integer", "入力欄の番号"), Prop("text", "string", "入れる文（5000 字まで。改行も書いたとおりに入る。空にするなら \"\"）"))),
                Tool("browser_select", "選ぶ欄（select）で、この見出し（か値）の項目を選ぶ。" + BrowserCommon,
                    Schema(new[] { "ref", "choice" }, Prop("ref", "integer", "選ぶ欄の番号"), Prop("choice", "string", "選ぶ項目の見出しか値"))),
                Tool("browser_key", "今キーボードが向いている所で、キーを 1 つ押す。" + BrowserCommon,
                    Schema(new[] { "key" }, Choice("key", "押すキー", BrowserKeys))),
                Tool("browser_scroll", "ページを画面の高さ単位でスクロールする（負の数は上へ）。" + BrowserCommon,
                    Schema(new[] { "pages" }, Prop("pages", "number", "何画面分（0 でない -20〜20。1 で 1 画面下へ。-0.5 で半画面上へ）"))),
                Tool("browser_go", "前に出ているタブで、この場所を開く（http と https だけ）。" + BrowserCommon,
                    Schema(new[] { "address" }, Prop("address", "string", "開く場所（https://example.com/ など）"))),
                Tool("browser_back", "前のページに戻る。" + BrowserCommon, Schema()),
                Tool("browser_tabs", "タブの一覧（番号・題・場所。どれが前に出ているか）を返す。働きかける相手は、いつも前に出ているタブ。" + BrowserCommon, Schema()),
                Tool("browser_tab", "この番号のタブを前に出す（そのあと browser_read で読み直す）。" + BrowserCommon,
                    Schema(new[] { "number" }, Prop("number", "integer", "タブの番号（browser_tabs のもの）"))),
                Tool("browser_net", "開発者ツール: 任せてから記録した通信の一覧（始まった時刻・方式・状態・種類・MIME・大きさ・かかった時間・場所）。" + BrowserCommon,
                    Schema(Prop("filter", "string", "場所・種類・MIME・方式のどれかにこの字を含むものだけ（「status:4」で 400 番台）"), Prop("from", "integer", "絞った一覧の初めから飛ばす件数（行の [番号] ではない）" + FromNote))),
                Tool("browser_net_request", "開発者ツール: 通信 1 件の始まった時刻と済んだ時刻・見出し・送ったデータ・返ってきた中身（秘密は伏せる）。" + BrowserCommon,
                    Schema(new[] { "number" }, Prop("number", "integer", "通信の番号（browser_net のもの）"), Prop("from", "integer", "中身の何字目から（0 から数える）" + FromNote))),
                Tool("browser_net_save", "開発者ツール: 通信 1 件の返ってきた中身をファイルに保存し、その場所を返す。" + BrowserCommon,
                    Schema(new[] { "number" }, Prop("number", "integer", "通信の番号（browser_net のもの）"))),
                Tool("browser_net_clear", "開発者ツール: 記録した通信を忘れる。" + BrowserCommon, Schema()),
                Tool("browser_console", "開発者ツール: コンソールの知らせと、ページのエラー。" + BrowserCommon,
                    Schema(Prop("from", "integer", "初めから飛ばす件数" + FromNote))),
                Tool("browser_dom", "開発者ツール: エレメントの木（body から。selector があれば最初に当たったものから）。" + BrowserCommon,
                    Schema(Prop("selector", "string", "CSS のセレクタ（main・#id など）"), Prop("depth", "integer", "たどる深さ（1〜30。無ければ 6）"))),
                Tool("browser_html", "開発者ツール: セレクタに最初に当たった要素の HTML（外側から）。" + BrowserCommon,
                    Schema(new[] { "selector" }, Prop("selector", "string", "CSS のセレクタ（main・#id など）"), Prop("from", "integer", "HTML の何字目から（0 から数える）" + FromNote))),
                Tool("browser_snap", "ページの変化の解析: 前に出ているタブのページの木を、今の時点で Tsuzuri に取っておかせる（スナップ。番号を返す）。あとで browser_diff で、同じタブ・同じ範囲のその時点からの変化を Tsuzuri がまとめて返す。スナップは全部の会話で 10 個まで（超えると古いものから捨てる）。" + BrowserCommon,
                    Schema(Prop("selector", "string", "CSS のセレクタ（無ければページ全体。あれば最初に当たった部品の中だけ）"))),
                Tool("browser_diff", "ページの変化の解析: スナップ base から、スナップ target（無ければ base と同じタブ・同じ範囲の今）までの変化を、Tsuzuri が部品の見分けの印で合わせてまとめて返す（増えた・消えた・字・属性・見える見えない・その間の通信）。target は base と同じタブ・同じ範囲のスナップだけ。" + BrowserCommon,
                    Schema(new[] { "base" }, Prop("base", "integer", "比べる元のスナップの番号（browser_snap のもの）"), Prop("target", "integer", "比べる先のスナップの番号（無ければ今のページを取って比べる）"))),
                Tool("browser_record", "ページの変化の解析: 前に出ているタブのページの木を、every 秒ごとに duration 秒の間、Tsuzuri が裏で取り続ける（変化の記録。番号を返す。開発者ツールの通信の記録とは別）。Claude が動いていない間も続き、あとで browser_record_read で区切りごとの変化を受け取る。全部の会話で同時に 3 つまで。" + BrowserCommon,
                    Schema(new[] { "every", "duration" }, Prop("every", "integer", "区切りの間隔の秒（10〜3600）"), Prop("duration", "integer", "続ける長さの秒（every 以上、3600 まで）"),
                        Prop("after", "integer", "何秒後に始めるか（0〜3600。無ければすぐ）"), Prop("selector", "string", "CSS のセレクタ（無ければページ全体）"))),
                Tool("browser_record_read", "ページの変化の解析: 変化の記録の区切りごとの変化（Tsuzuri がまとめたもの。動き続ける所は別にまとめる）を返す。記録の途中でも読める。" + BrowserCommon,
                    Schema(new[] { "id" }, Prop("id", "integer", "変化の記録の番号（browser_record のもの）"), Prop("from", "integer", "何番目の区切りから（0 から数える）" + FromNote))),
                Tool("browser_record_stop", "ページの変化の解析: この会話が始めた変化の記録を止める（それまでの区切りは browser_record_read で読める。ほかの会話のものは止められない）。" + BrowserCommon,
                    Schema(new[] { "id" }, Prop("id", "integer", "変化の記録の番号"))),
                Tool("browser_changes", "ページの変化の解析: 持っているスナップと変化の記録の一覧（全部の会話のもの。この会話のものか・番号・時刻・範囲・状態）。" + BrowserCommon, Schema()),
            };
        }

        private static KeyValuePair<string, object> Choice(string name, string description, string[] values)
        {
            return new KeyValuePair<string, object>(name, new Dictionary<string, object>
            {
                { "type", "string" }, { "description", description }, { "enum", new List<object>(values) },
            });
        }

        /// <summary>ブラウザの道具を呼ぶ（ブラウザの道具でなければ null）。</summary>
        private Dictionary<string, object> CallBrowser(string name, Dictionary<string, object> arguments)
        {
            int number;
            string text;
            switch (name)
            {
                case "browser_read":
                    if (!Optional(arguments, "from", out number)) return Refuse("from は整数（何もしていない）。");
                    return BrowserReply(Browser("read", Plain(number), string.Empty));
                case "browser_click":
                    if (!Integer(arguments, "ref", out number)) return Refuse("ref（browser_read の部品の番号）を付ける（何もしていない）。");
                    if (arguments.ContainsKey("double") && !(arguments["double"] is bool)) return Refuse("double は true か false（何もしていない）。");
                    return BrowserReply(Browser("click", Flag(arguments, "double") ? "double" : string.Empty, Plain(number)));
                case "browser_fill":
                    if (!Integer(arguments, "ref", out number)) return Refuse("ref（browser_read の入力欄の番号）を付ける（何もしていない）。");
                    if (!Words(arguments, "text", out text)) return Refuse("text（入れる文）を付ける（空にするなら \"\"。何もしていない）。");
                    return BrowserReply(Browser("fill", text, Plain(number)));
                case "browser_select":
                    if (!Integer(arguments, "ref", out number)) return Refuse("ref（browser_read の選ぶ欄の番号）を付ける（何もしていない）。");
                    if (!Words(arguments, "choice", out text) || text.Length == 0) return Refuse("choice（選ぶ項目の見出しか値）を付ける（何もしていない）。");
                    return BrowserReply(Browser("select", text, Plain(number)));
                case "browser_key":
                    if (!Words(arguments, "key", out text) || Array.IndexOf(BrowserKeys, text) < 0)
                        return Refuse("key は " + string.Join("・", BrowserKeys) + " のどれか（何もしていない）。");
                    return BrowserReply(Browser("key", text, string.Empty));
                case "browser_scroll":
                    if (!(Get(arguments, "pages") is double)) return Refuse("pages（何画面分。負の数は上へ）を付ける（何もしていない）。");
                    return BrowserReply(Browser("scroll", ((double)arguments["pages"]).ToString(CultureInfo.InvariantCulture), string.Empty));
                case "browser_go":
                    if (!Words(arguments, "address", out text) || text.Length == 0) return Refuse("address（開く場所）を付ける（何もしていない）。");
                    return BrowserReply(Browser("go", text, string.Empty));
                case "browser_back":
                    return BrowserReply(Browser("back", string.Empty, string.Empty));
                case "browser_tabs":
                    return BrowserReply(Browser("tabs", string.Empty, string.Empty));
                case "browser_tab":
                    if (!Integer(arguments, "number", out number)) return Refuse("number（browser_tabs のタブの番号）を付ける（何もしていない）。");
                    return BrowserReply(Browser("tab", Plain(number), string.Empty));
                case "browser_net":
                    if (!Optional(arguments, "from", out number)) return Refuse("from は整数（何もしていない）。");
                    if (!OptionalWords(arguments, "filter", out text)) return Refuse("filter は文字列（何もしていない）。");
                    return BrowserReply(Browser("net", text, Plain(number)));
                case "browser_net_request":
                    if (!Integer(arguments, "number", out number)) return Refuse("number（browser_net の通信の番号）を付ける（何もしていない）。");
                    int from;
                    if (!Optional(arguments, "from", out from)) return Refuse("from は整数（何もしていない）。");
                    return BrowserReply(Browser("netshow", Plain(from), Plain(number)));
                case "browser_net_save":
                    if (!Integer(arguments, "number", out number)) return Refuse("number（browser_net の通信の番号）を付ける（何もしていない）。");
                    return BrowserReply(Browser("netsave", string.Empty, Plain(number)));
                case "browser_net_clear":
                    return BrowserReply(Browser("netclear", string.Empty, string.Empty));
                case "browser_console":
                    if (!Optional(arguments, "from", out number)) return Refuse("from は整数（何もしていない）。");
                    return BrowserReply(Browser("console", string.Empty, Plain(number)));
                case "browser_dom":
                    int depth;
                    if (!Optional(arguments, "depth", out depth)) return Refuse("depth は整数（何もしていない）。");
                    if (!OptionalWords(arguments, "selector", out text)) return Refuse("selector は文字列（何もしていない）。");
                    return BrowserReply(Browser("dom", text, arguments.ContainsKey("depth") ? Plain(depth) : "6"));
                case "browser_html":
                    if (!Words(arguments, "selector", out text) || text.Length == 0) return Refuse("selector（CSS のセレクタ。main・#id など）を付ける（何もしていない）。");
                    if (!Optional(arguments, "from", out number)) return Refuse("from は整数（何もしていない）。");
                    return BrowserReply(Browser("html", text, Plain(number)));
                case "browser_snap":
                    if (!OptionalWords(arguments, "selector", out text)) return Refuse("selector は文字列（何もしていない）。");
                    return BrowserReply(Browser("snap", text, string.Empty));
                case "browser_diff":
                {
                    int target;
                    if (!Integer(arguments, "base", out number)) return Refuse("base（browser_snap のスナップの番号）を付ける（何もしていない）。");
                    if (!Optional(arguments, "target", out target)) return Refuse("target は整数（何もしていない）。");
                    return BrowserReply(Browser("diff", string.Empty, Plain(number) + "," + Plain(target)));
                }
                case "browser_record":
                {
                    int duration, after;
                    if (!Integer(arguments, "every", out number)) return Refuse("every（区切りの間隔の秒）を付ける（何もしていない）。");
                    if (!Integer(arguments, "duration", out duration)) return Refuse("duration（続ける長さの秒）を付ける（何もしていない）。");
                    if (!Optional(arguments, "after", out after)) return Refuse("after は整数（何もしていない）。");
                    if (!OptionalWords(arguments, "selector", out text)) return Refuse("selector は文字列（何もしていない）。");
                    return BrowserReply(Browser("record", text, Plain(number) + "," + Plain(duration) + "," + Plain(after)));
                }
                case "browser_record_read":
                {
                    int start;
                    if (!Integer(arguments, "id", out number)) return Refuse("id（browser_record の記録の番号）を付ける（何もしていない）。");
                    if (!Optional(arguments, "from", out start)) return Refuse("from は整数（何もしていない）。");
                    return BrowserReply(Browser("recordread", string.Empty, Plain(number) + "," + Plain(start)));
                }
                case "browser_record_stop":
                    if (!Integer(arguments, "id", out number)) return Refuse("id（記録の番号）を付ける（何もしていない）。");
                    return BrowserReply(Browser("recordstop", string.Empty, Plain(number)));
                case "browser_changes":
                    return BrowserReply(Browser("changes", string.Empty, string.Empty));
                default:
                    return null;
            }
        }

        /// <summary>browser.ps1 と同じ頼みの 1 行（browser\t種類\t会話の印\tBase64(引数)\t数）を送る。</summary>
        private Answer Browser(string kind, string argument, string option)
        {
            return _ask("browser\t" + kind + "\t" + _tab.Replace('\t', ' ') + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(argument ?? string.Empty)) + "\t" + option);
        }

        private static Dictionary<string, object> BrowserReply(Answer answer)
        {
            var text = answer.Text ?? string.Empty;
            // 届かなかった・答えが無かったときは、した・しなかったが分からない（browser.ps1 と同じ断り）
            if (answer.Kind == "error" && (text.StartsWith("Tsuzuri に届かなかった", StringComparison.Ordinal) || text.StartsWith(Answer.NoAnswer, StringComparison.Ordinal)))
                text += "（頼んだことがされたかは分からない。同じ操作を確かめずにやり直さない。Tsuzuri が動いていれば、browser_read で今のページを見て確かめる）";
            return new Dictionary<string, object> { { "content", new List<object> { Text(text) } }, { "isError", answer.Kind != "ok" } };
        }

        private static string Plain(int number)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>無くてもよい整数（無ければ 0 で true。あって整数でなければ false）。無いときの 0 は、browser.ps1 が付けない引数を送る形（"0"）と同じ。</summary>
        private static bool Optional(Dictionary<string, object> map, string key, out int value)
        {
            value = 0;
            return !map.ContainsKey(key) || Integer(map, key, out value);
        }

        /// <summary>無くてもよい文字列（無ければ "" で true。あって文字列でなければ false）。</summary>
        private static bool OptionalWords(Dictionary<string, object> map, string key, out string value)
        {
            value = string.Empty;
            return !map.ContainsKey(key) || Words(map, key, out value);
        }

        private static bool Words(Dictionary<string, object> map, string key, out string value)
        {
            value = Get(map, key) as string;
            return value != null;
        }
    }
}
