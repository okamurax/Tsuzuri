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
                Tool("mesh_status", "選んである端末と、それが今 MeshCentral につながっているか、答えを待っているコマンド・操作と、端末のエージェントが今コマンドを動かしているかと、この会話が送ったコマンドのまだ渡していない答え（待つ秒のうちに済まなかったもの・「結果は分かったが、出力は届いていない」もの（待つのをやめた・つながりが切れた・断られたなど）も）を返す。許していなくても、まだ渡していない答えは返す。" + MeshCommon, Schema()),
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
            if (name.StartsWith("mesh_", StringComparison.Ordinal) && name != "mesh_status")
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
