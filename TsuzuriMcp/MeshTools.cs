using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TsuzuriMcp
{
    /// <summary>
    /// MeshCentral の端末でコマンドを動かすことを MCP の道具にする（2026-12-10。mesh.ps1 と同じ働き。2026-12-11 に止める・画面・ファイル・ログインしている人のセッションを足した）。
    /// 道具の呼び出しを、mesh.ps1 と同じパイプの頼み（mesh-run\t会話の印\tシェル\t秒\tBase64(コマンド)\tBase64(端末の「名前 #印」)\t1（ログインしている人のセッション）か 0・
    /// mesh-cancel\t会話の印\tBase64(端末)・mesh-shot\t会話の印\tBase64(端末)\t秒・mesh-get\t会話の印\tBase64(端末)\t秒\tBase64(端末の場所)・
    /// mesh-put\t会話の印\tBase64(端末)\t秒\tBase64(端末の場所)\tBase64(このパソコンのファイル)\t1（上書き）か 0・
    /// mesh-lan\t会話の印\tBase64(端末)\t秒\tBase64(範囲)\t付け足し（net.ps1 の -Lan と同じ「snmp;ports=…」）・mesh-status\t会話の印）に置き換える。
    /// コマンドは文字列のまま渡せる（台本のように、引数の書き方やファイルに気をつけなくてよい）。
    /// </summary>
    public sealed partial class McpServer
    {
        private const string MeshCommon = "Tsuzuri の MeshCentral の端末（この会話でまだ読んでいなければ、使う前に Tsuzuri の決まりのファイル rules-mesh.md を読む。mesh_status 以外の道具は、今の状態に「MeshCentral: 利用者が許している」の段があるときだけ。mesh_status は、その段があるときと、「MeshCentral（今は許していない…）」の段にまだ渡していない答えがあると書いてあるとき。動かすのは利用者の頼みに要るコマンドだけで、頼まれていない変更はしない。1 回に 1 つ呼び、答えを見てから次を呼ぶ）。";

        public static readonly string[] MeshShells = { "cmd", "powershell", "sh" };

        public const int MeshMaxSeconds = 540;

        private const string MeshDevice = "端末（今の状態の「MeshCentral: 利用者が許している（端末「…」」の「」の中を、名前と後ろの # の印までそのまま。今、許している端末と名前か印が違えば、何も送らずに断る）";

        private const string MeshTermName = "対話の端末の名前（M1 のような。共通ターミナルの T1 とは別のもの。mesh_term_open の答えと、今の状態の「開いている対話の端末」に出ている）";

        public static readonly string[] MeshFileActions = { "ls", "mkdir", "rm", "rename", "copy", "move", "get", "put", "cancel" };

        public static readonly string[] MeshPowerActions = { "wake", "reset", "sleep", "off" };

        /// <summary>端末でなく、対話の端末の名前で指す道具。</summary>
        private static readonly string[] MeshByName = { "mesh_term_send", "mesh_term_read", "mesh_term_close" };

        private static List<object> MeshTools()
        {
            return new List<object>
            {
                Tool("mesh_run", "利用者が選んだ端末でコマンドを 1 回動かし、済むまで待って出力と終わりの様子を返す（対話はできない）。seconds のうちに済まなければ、そう返す（端末では動き続け、出力はあとで mesh_status で読む。止まっていれば mesh_cancel。答えに「会話が分からない」とあれば mesh_cancel は断られるので、利用者に伝える）。" + MeshCommon,
                    Schema(new[] { "device", "command" },
                        Prop("device", "string", MeshDevice),
                        Prop("command", "string", "動かすコマンド（何行でもよい。powershell は 1 つの台本として、cmd はバッチファイルとして、sh は標準入力から 1 行ずつ動く）"),
                        Choice("shell", "シェル（Windows の端末は powershell か cmd。付けなければ powershell。ほかの端末は sh）", MeshShells),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 60）"),
                        Prop("as_user", "boolean", "端末にログインしている人のセッションで動かす（画面・その人のアプリに関わるときだけ。決まりのファイルのとおり）"))),
                Tool("mesh_cancel", "端末のエージェントが今動かしているコマンドを止める（止めたコマンドのそこまでの出力は、送った会話が mesh_status で読める。止めてよいのは、この会話が送り、Tsuzuri が今答えを待っているもの（待つのをやめたものは、この会話が送ったものでも利用者に尋ねる）で済みそうにないものと、利用者が止めてよいと言ったときだけ。ほかの会話が送って Tsuzuri が答えを待っているものは、Tsuzuri が断る）。" + MeshCommon,
                    Schema(new[] { "device" }, Prop("device", "string", MeshDevice))),
                Tool("mesh_screenshot", "端末（Windows）にログインしている人の画面を撮り、JPEG のファイルに置いて、その場所を返す（Read で見る）。" + MeshCommon,
                    Schema(new[] { "device" }, Prop("device", "string", MeshDevice), Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 60）"))),
                Tool("mesh_download", "端末（Windows）のファイルを、このパソコンに受け取り、置いた場所を返す（100 MB まで）。" + MeshCommon,
                    Schema(new[] { "device", "path" }, Prop("device", "string", MeshDevice), Prop("path", "string", "端末のファイルの場所（C:\\… のようにドライブから）"),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 300）"))),
                Tool("mesh_upload", "このパソコンのファイルを、端末（Windows）の場所に置く（20 MB まで。端末にもうあれば、overwrite を付けないと断る）。" + MeshCommon,
                    Schema(new[] { "device", "file", "path" }, Prop("device", "string", MeshDevice), Prop("file", "string", "このパソコンのファイルの場所（C:\\… のようにドライブからの絶対パスで）"),
                        Prop("path", "string", "端末に置く場所（C:\\… のようにドライブから。ファイルの名前まで）"),
                        Prop("overwrite", "boolean", "端末にもうあれば上書きする（上書きしてよいと頼まれているときだけ）"),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 300）"))),
                Tool("mesh_lan", "端末（Windows）から、その端末のいる LAN の機器を洗い出す（net_lan と同じ調べを端末で。Tsuzuri が決まった読むだけの台本を送り、端末には何も残さない）。答えの終わりに、比べる用の短い一覧（IP MAC 名前。毎回同じ形）が付く（Tsuzuri は前の調べと比べない。比べ方は rules-mesh.md）。プライベートアドレスとリンクローカルの中で /22 まで。端末での調べは 1 回 120 秒まで（超えれば「端末の 1 回分が 120 秒のうちに済まなかったので止めた」と答え、結果は無い。範囲が /22・/23 なら subnet で /24 ずつに、/24 でも済まなければ /25 に分けるか ports・snmp を外す。それでも済まなければ利用者に伝える。subnet なしで止まれば、mesh_run の ipconfig などで、端末のデフォルトゲートウェイのあるアダプタのサブネットを確かめてから分ける。「（Tsuzuri が続けている）」とあれば待つ秒が切れただけなので、mesh_status で読む）。" + MeshCommon,
                    Schema(new[] { "device" }, Prop("device", "string", MeshDevice),
                        Prop("subnet", "string", "調べる範囲（「192.168.1.0/24」。付けなければ端末のサブネット。/22 より広ければ端末のいる /24）"),
                        Prop("snmp", "boolean", "SNMP（v2c。community は public だけ）でも機種を尋ねる（ほかで機種が分からないときだけ）"),
                        Prop("ports", "string", "決まったポートのほかに見るポート（「8014,10443」。32 個まで）"),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 150）"))),
                Tool("mesh_term_open", "利用者が選んだ端末で、対話の端末（MeshCentral の「ターミナル」と同じ。開いたまま、続けて打てる）を開き、その名前（M1・M2…）と初めの出力を返す。閉じるまで端末で動き続ける。対話の要るもの・長く動かして途中を見たいものに使う（1 回で済むコマンドは mesh_run）。" + MeshCommon,
                    Schema(new[] { "device" }, Prop("device", "string", MeshDevice),
                        Choice("shell", "シェル（Windows の端末は powershell か cmd。付けなければ powershell。ほかの端末は sh）", MeshShells),
                        Prop("as_user", "boolean", "端末にログインしている人として開く（その人のアプリ・ファイルに関わるときだけ。付けなければ端末のエージェントの権限）"))),
                Tool("mesh_term_send", "開いてある対話の端末に、字を打つ（text。付けなければ Enter も押す）か、キーを 1 つ送る（key）。そのあと待って、新しい出力を返す（until を付けなければ、出力が 1.5 秒静かになるか seconds が過ぎるまで。until を付けたときは、その文が出るか seconds が過ぎるまでで、出力が静かになっても待ち続ける）。text と key はどちらか 1 つ。パスワード・鍵などの秘密は打たない（尋ねられたら利用者に伝える）。確かめに「はい」と答えるのは、頼まれて決まっている変更のときだけ。" + MeshCommon,
                    Schema(new[] { "name" }, Prop("name", "string", MeshTermName),
                        Prop("text", "string", "打つ字（何行でもよい。行の区切りは Enter として打つ）"),
                        Prop("key", "string", "送るキー（ctrl+c・ctrl+d・ctrl+z・enter・tab・esc・backspace・delete・up・down・left・right・home・end・pageup・pagedown・space など）"),
                        Prop("enter", "boolean", "text のあとに Enter を押す（付けなければ押す。押さないなら false）"),
                        Prop("until", "string", "この文が出力に出たら待つのをやめる"),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 10）"))),
                Tool("mesh_term_read", "開いてある対話の端末の、まだ読んでいない出力を返す（mesh_term_send と同じ待ち方）。" + MeshCommon,
                    Schema(new[] { "name" }, Prop("name", "string", MeshTermName),
                        Prop("until", "string", "この文が出力に出たら待つのをやめる"),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 10）"))),
                Tool("mesh_term_close", "開いてある対話の端末を閉じる（その中で動いているものも終わる）。使い終わったら閉じる。" + MeshCommon,
                    Schema(new[] { "name" }, Prop("name", "string", MeshTermName))),
                Tool("mesh_files", "利用者が選んだ端末のファイルを扱う（MeshCentral の「ファイル」と同じ。Windows でもほかでも。大きさの上限は無く、mesh_run の 1 つだけの枠を使わない）。action: ls（一覧。path なしは Windows のドライブか /）・mkdir・rm（recurse でフォルダを中身ごと）・rename（to は新しい名前だけ）・copy と move（to は行き先のフォルダ。ファイルだけ）・get（このパソコンに受け取る）・put（file を path に置く）・cancel（続いている get・put を止める）。get と put は、seconds のうちに済まなければ Tsuzuri が続ける（結果は mesh_status、止めるのは cancel）。rm・move・上書きは、利用者に頼まれたものだけ。" + MeshCommon,
                    Schema(new[] { "device", "action" }, Prop("device", "string", MeshDevice),
                        Choice("action", "すること", MeshFileActions),
                        Prop("path", "string", "端末の場所（C:\\… か /…。ls と cancel のほかは要る。get・put・rm・rename・copy・move はファイルやフォルダの名前まで）"),
                        Prop("to", "string", "rename の新しい名前、copy・move の行き先のフォルダ（この 3 つのときだけ、要る）"),
                        Prop("file", "string", "put で送る、このパソコンのファイルの場所（絶対パス。put のときだけ、要る）"),
                        Prop("recurse", "boolean", "rm で、フォルダを中身ごと消す（rm のときだけ）"),
                        Prop("overwrite", "boolean", "put で、端末にもうあれば上書きする（put のときだけ。上書きしてよいと頼まれているときだけ）"),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ get・put は 300、ほかは 60。cancel には付けない）"))),
                Tool("mesh_input", "利用者が選んだ端末の画面に、マウスとキーボードの操作を送る（MeshCentral の「デスクトップ」と同じ。端末を使っている人の画面がそのまま動く）。actions は 1 行に 1 つ: move X Y / click X Y [left|right|middle] / dblclick X Y / drag X1 Y1 X2 Y2 / scroll X Y 量 / type 文字 / key ctrl+s / wait ミリ秒。送る前に mesh_screenshot で画面を見て、送ったあとも撮って確かめる。パスワードなどの秘密は打たない。利用者に頼まれた操作だけ。" + MeshCommon,
                    Schema(new[] { "device", "actions" }, Prop("device", "string", MeshDevice),
                        Prop("actions", "string", "操作（1 行に 1 つ）"),
                        Prop("image_width", "integer", "X・Y が絵（mesh_screenshot の絵）の上の点のとき、その絵の幅（image_height と一緒に。付けなければ、X・Y は端末の本当の画面の点）"),
                        Prop("image_height", "integer", "その絵の高さ"))),
                Tool("mesh_power", "利用者が選んだ端末の電源: wake（LAN 越しに起こす）・reset（再起動）・sleep（スリープ）・off（電源を切る）。reset・sleep・off は、利用者にはっきり頼まれたときだけ（端末を使っている人の、保存していない作業が失われる）。" + MeshCommon,
                    Schema(new[] { "device", "action" }, Prop("device", "string", MeshDevice), Choice("action", "すること", MeshPowerActions))),
                Tool("mesh_info", "利用者が選んだ端末について、MeshCentral が覚えている情報（機種・OS・ネットワーク・最後につながった時刻）を返す（端末には何も送らない。つながっていない端末でも読める）。" + MeshCommon,
                    Schema(new[] { "device" }, Prop("device", "string", MeshDevice))),
                Tool("mesh_status", "選んである端末（何台かあれば全部）と、それぞれが今 MeshCentral につながっているか、この会話が開いた対話の端末（読んでいない出力があるか・切れているか）と、続いている mesh_files の get・put の進み具合と、答えを待っているコマンド・操作と、端末のエージェントが今コマンドを動かしているかと、この会話が送ったコマンドのまだ渡していない答え（待つ秒のうちに済まなかったもの・「結果は分かったが、出力は届いていない」もの（待つのをやめた・つながりが切れた・断られたなど）も）を返す。許していなくても、まだ渡していない答えは返す。" + MeshCommon, Schema()),
            };
        }

        /// <summary>MeshCentral の道具を呼ぶ（MeshCentral の道具でなければ null）。</summary>
        private static string B64(string text)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        }

        /// <summary>送る頼みの答え（届かなかった・答えが無かったときは、送ったかどうかが分からない）。</summary>
        private Dictionary<string, object> MeshSend(string request, string what)
        {
            var answer = _ask(request);
            if (answer.Kind == "error" && (answer.Text.StartsWith("Tsuzuri に届かなかった", StringComparison.Ordinal) || answer.Text.StartsWith(Answer.NoAnswer, StringComparison.Ordinal)))
                answer.Text += "（送ったか分からない。同じ" + what + "を確かめずに送り直さない。利用者に伝え、Tsuzuri が動いていれば、mesh_status で、答えを待っているもの・まだ渡していない答えがあるかを確かめる）";
            return Reply(answer);
        }

        private static bool MeshSeconds(Dictionary<string, object> arguments, int fallback, out int seconds, out Dictionary<string, object> refusal)
        {
            refusal = null;
            if (!arguments.ContainsKey("seconds")) seconds = fallback;
            else if (!Integer(arguments, "seconds", out seconds))
            {
                refusal = Refuse("seconds は整数の秒（何も送っていない）。");
                return false;
            }
            if (seconds < 1 || seconds > MeshMaxSeconds)
            {
                refusal = Refuse("seconds は 1〜" + MeshMaxSeconds + "（何も送っていない）。");
                return false;
            }
            return true;
        }

        private static bool Flag(Dictionary<string, object> arguments, string key, out bool value)
        {
            object raw;
            value = false;
            if (!arguments.TryGetValue(key, out raw) || raw == null) return true;
            if (!(raw is bool)) return false;
            value = (bool)raw;
            return true;
        }

        private Dictionary<string, object> CallMesh(string name, Dictionary<string, object> arguments)
        {
            var me = _tab.Replace('\t', ' ');
            string device = null;
            string term = null;
            if (Array.IndexOf(MeshByName, name) >= 0)
            {
                if (!Words(arguments, "name", out term) || term.Trim().Length == 0 || term.IndexOf('\t') >= 0) return Refuse("name（対話の端末の名前。M1 のような）を付ける（何も送っていない）。");
                term = term.Trim();
            }
            else if (name.StartsWith("mesh_", StringComparison.Ordinal) && name != "mesh_status")
            {
                if (!Words(arguments, "device", out device) || device.Trim().Length == 0) return Refuse("device（今の状態に出ている端末の「」の中。名前と # の印）を付ける（何も送っていない）。");
                device = device.Trim();
            }
            int seconds;
            Dictionary<string, object> refusal;
            string path;
            switch (name)
            {
                case "mesh_status":
                    return Reply(_ask("mesh-status\t" + me));
                case "mesh_cancel":
                    return MeshSend("mesh-cancel\t" + me + "\t" + B64(device), "頼み");
                case "mesh_screenshot":
                    if (!MeshSeconds(arguments, 60, out seconds, out refusal)) return refusal;
                    return MeshSend("mesh-shot\t" + me + "\t" + B64(device) + "\t" + seconds.ToString(CultureInfo.InvariantCulture), "頼み");
                case "mesh_download":
                    if (!Words(arguments, "path", out path) || path.Trim().Length == 0) return Refuse("path（端末のファイルの場所）を付ける（何も送っていない）。");
                    if (!MeshSeconds(arguments, 300, out seconds, out refusal)) return refusal;
                    return MeshSend("mesh-get\t" + me + "\t" + B64(device) + "\t" + seconds.ToString(CultureInfo.InvariantCulture) + "\t" + B64(path.Trim()), "頼み");
                case "mesh_upload":
                    string file;
                    if (!Words(arguments, "file", out file) || file.Trim().Length == 0) return Refuse("file（このパソコンのファイルの場所）を付ける（何も送っていない）。");
                    if (!Words(arguments, "path", out path) || path.Trim().Length == 0) return Refuse("path（端末に置く場所）を付ける（何も送っていない）。");
                    bool overwrite;
                    if (!Flag(arguments, "overwrite", out overwrite)) return Refuse("overwrite は true か false（何も送っていない）。");
                    if (!MeshSeconds(arguments, 300, out seconds, out refusal)) return refusal;
                    string full;
                    try
                    {
                        full = System.IO.Path.GetFullPath(file.Trim());
                    }
                    catch (Exception)
                    {
                        return Refuse("file（このパソコンのファイルの場所）を読めない（何も送っていない）。");
                    }
                    return MeshSend("mesh-put\t" + me + "\t" + B64(device) + "\t" + seconds.ToString(CultureInfo.InvariantCulture) + "\t" + B64(path.Trim()) + "\t" + B64(full) + "\t" + (overwrite ? "1" : "0"), "頼み");
                case "mesh_lan":
                    string subnet, ports;
                    if (!OptionalWords(arguments, "subnet", out subnet)) return Refuse("subnet は文字列（「192.168.1.0/24」。何も送っていない）。");
                    bool snmp;
                    if (!Flag(arguments, "snmp", out snmp)) return Refuse("snmp は true か false（何も送っていない）。");
                    if (!OptionalWords(arguments, "ports", out ports)) return Refuse("ports は文字列（「8014,10443」。何も送っていない）。");
                    if (!MeshSeconds(arguments, 150, out seconds, out refusal)) return refusal;
                    var parts = new List<string>();
                    if (snmp) parts.Add("snmp");
                    if (ports.Trim().Length > 0) parts.Add("ports=" + System.Text.RegularExpressions.Regex.Replace(ports, @"\s", string.Empty));
                    return MeshSend("mesh-lan\t" + me + "\t" + B64(device) + "\t" + seconds.ToString(CultureInfo.InvariantCulture) + "\t" + B64(subnet.Trim()) + "\t" + string.Join(";", parts), "頼み");
                case "mesh_term_open":
                {
                    bool user;
                    if (!Flag(arguments, "as_user", out user)) return Refuse("as_user は true か false（何も送っていない）。");
                    string kind;
                    if (!OptionalWords(arguments, "shell", out kind)) return Refuse("shell は文字列（何も送っていない）。");
                    if (kind.Length > 0 && Array.IndexOf(MeshShells, kind) < 0) return Refuse("shell は " + string.Join("・", MeshShells) + " のどれか（何も送っていない）。");
                    return MeshSend("mesh-term\t" + me + "\topen\t" + B64(device) + "\t" + kind + "\t" + (user ? "1" : "0"), "頼み");
                }
                case "mesh_term_send":
                {
                    var hasText = arguments.ContainsKey("text") && arguments["text"] != null;
                    var hasKey = arguments.ContainsKey("key") && arguments["key"] != null;
                    if (hasText == hasKey) return Refuse("text（打つ字）か key（送るキー）の、どちらか 1 つを付ける（何も送っていない）。");
                    string typed = string.Empty, key = string.Empty, until;
                    if (hasText && !Words(arguments, "text", out typed)) return Refuse("text は文字列（何も送っていない）。");
                    if (hasKey && (!Words(arguments, "key", out key) || key.Trim().Length == 0 || key.IndexOf('\t') >= 0)) return Refuse("key は、キーの名前（ctrl+c・enter・tab など。何も送っていない）。");
                    var enter = true;
                    if (arguments.ContainsKey("enter") && arguments["enter"] != null)
                    {
                        if (!(arguments["enter"] is bool)) return Refuse("enter は true か false（何も送っていない）。");
                        enter = (bool)arguments["enter"];
                    }
                    if (hasKey && arguments.ContainsKey("enter") && arguments["enter"] != null) return Refuse("enter は text と一緒のときだけ（key で Enter を送るなら key を enter にする。何も送っていない）。");
                    if (!OptionalWords(arguments, "until", out until)) return Refuse("until は文字列（何も送っていない）。");
                    if (!MeshSeconds(arguments, 10, out seconds, out refusal)) return refusal;
                    return MeshSend("mesh-term\t" + me + "\tsend\t" + term + "\t" + B64(typed) + "\t" + (enter ? "1" : "0") + "\t" + seconds.ToString(CultureInfo.InvariantCulture) + "\t" + B64(until) + "\t" + key.Trim(), "入力");
                }
                case "mesh_term_read":
                {
                    string until;
                    if (!OptionalWords(arguments, "until", out until)) return Refuse("until は文字列（何も送っていない）。");
                    if (!MeshSeconds(arguments, 10, out seconds, out refusal)) return refusal;
                    return Reply(_ask("mesh-term\t" + me + "\tread\t" + term + "\t" + seconds.ToString(CultureInfo.InvariantCulture) + "\t" + B64(until)));
                }
                case "mesh_term_close":
                    return MeshSend("mesh-term\t" + me + "\tclose\t" + term, "頼み");
                case "mesh_files":
                {
                    string action, to, local;
                    if (!Words(arguments, "action", out action) || Array.IndexOf(MeshFileActions, action) < 0) return Refuse("action は " + string.Join("・", MeshFileActions) + " のどれか（何も送っていない）。");
                    if (!OptionalWords(arguments, "path", out path)) return Refuse("path は文字列（何も送っていない）。");
                    if (!OptionalWords(arguments, "to", out to)) return Refuse("to は文字列（何も送っていない）。");
                    if (!OptionalWords(arguments, "file", out local)) return Refuse("file は文字列（何も送っていない）。");
                    bool recurse, replace;
                    if (!Flag(arguments, "recurse", out recurse)) return Refuse("recurse は true か false（何も送っていない）。");
                    if (!Flag(arguments, "overwrite", out replace)) return Refuse("overwrite は true か false（何も送っていない）。");
                    path = path.Trim();
                    if (action == "cancel" && path.Length > 0) return Refuse("cancel に path は付けない（何も送っていない）。");
                    if (action != "ls" && action != "cancel" && path.Length == 0) return Refuse("path（端末の場所）を付ける（何も送っていない）。");
                    var needsTo = action == "rename" || action == "copy" || action == "move";
                    if (needsTo != (to.Trim().Length > 0)) return Refuse("to（rename の新しい名前、copy・move の行き先のフォルダ）は、rename・copy・move のときだけ、要る（何も送っていない）。");
                    if ((action == "put") != (local.Trim().Length > 0)) return Refuse("file（このパソコンのファイルの場所）は、put のときだけ、要る（何も送っていない）。");
                    if (recurse && action != "rm") return Refuse("recurse は rm のときだけ（何も送っていない）。");
                    if (replace && action != "put") return Refuse("overwrite は put のときだけ（何も送っていない）。");
                    if (action == "cancel" && arguments.ContainsKey("seconds")) return Refuse("cancel に seconds は付けない（何も送っていない）。");
                    if (!MeshSeconds(arguments, action == "get" || action == "put" ? 300 : 60, out seconds, out refusal)) return refusal;
                    var second = to;
                    if (action == "put")
                    {
                        try
                        {
                            second = System.IO.Path.GetFullPath(local.Trim());
                        }
                        catch (Exception)
                        {
                            return Refuse("file（このパソコンのファイルの場所）を読めない（何も送っていない）。");
                        }
                    }
                    var line = "mesh-files\t" + me + "\t" + B64(device) + "\t" + action + "\t" + B64(path) + "\t" + B64(second) + "\t" + (recurse || replace ? "1" : "0") + "\t" + seconds.ToString(CultureInfo.InvariantCulture);
                    return action == "ls" ? Reply(_ask(line)) : MeshSend(line, "頼み");
                }
                case "mesh_input":
                {
                    string actions;
                    if (!Words(arguments, "actions", out actions) || actions.Trim().Length == 0) return Refuse("actions（操作。1 行に 1 つ）を付ける（何も送っていない）。");
                    int width = 0, height = 0;
                    var hasWidth = arguments.ContainsKey("image_width");
                    if (hasWidth != arguments.ContainsKey("image_height")) return Refuse("image_width と image_height は一緒に付ける（何も送っていない）。");
                    if (hasWidth && (!Integer(arguments, "image_width", out width) || !Integer(arguments, "image_height", out height) || width < 10 || height < 10 || width > 99999 || height > 99999))
                        return Refuse("image_width と image_height は、絵の大きさ（10〜99999 の整数。何も送っていない）。");
                    return MeshSend("mesh-input\t" + me + "\t" + B64(device) + "\t" + B64(actions) + "\t" + width.ToString(CultureInfo.InvariantCulture) + "\t" + height.ToString(CultureInfo.InvariantCulture), "操作");
                }
                case "mesh_power":
                {
                    string action;
                    if (!Words(arguments, "action", out action) || Array.IndexOf(MeshPowerActions, action) < 0) return Refuse("action は " + string.Join("・", MeshPowerActions) + " のどれか（何も送っていない）。");
                    return MeshSend("mesh-power\t" + me + "\t" + B64(device) + "\t" + action, "頼み");
                }
                case "mesh_info":
                    return Reply(_ask("mesh-info\t" + me + "\t" + B64(device)));
                case "mesh_run":
                    string command;
                    if (!Words(arguments, "command", out command) || command.Trim().Length == 0) return Refuse("command（動かすコマンド）を付ける（何も送っていない）。");
                    bool asUser;
                    if (!Flag(arguments, "as_user", out asUser)) return Refuse("as_user は true か false（何も送っていない）。");
                    string shell;
                    if (!OptionalWords(arguments, "shell", out shell)) return Refuse("shell は文字列（何も送っていない）。");
                    if (shell.Length > 0 && Array.IndexOf(MeshShells, shell) < 0) return Refuse("shell は " + string.Join("・", MeshShells) + " のどれか（何も送っていない）。");
                    if (!MeshSeconds(arguments, 60, out seconds, out refusal)) return refusal;
                    return MeshSend("mesh-run\t" + me + "\t" + shell + "\t" + seconds.ToString(CultureInfo.InvariantCulture) + "\t" + B64(command) + "\t" + B64(device) + "\t" + (asUser ? "1" : "0"), "コマンド");
                default:
                    return null;
            }
        }
    }
}
