using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TsuzuriMcp
{
    /// <summary>
    /// MeshCentral の端末でコマンドを動かすことを MCP の道具にする（2026-12-10。mesh.ps1 と同じ働き）。
    /// 道具の呼び出しを、mesh.ps1 と同じパイプの頼み（mesh-run\t会話の印\tシェル\t秒\tBase64(コマンド)\tBase64(端末の「名前 #印」)・mesh-status\t会話の印）に置き換える。
    /// コマンドは文字列のまま渡せる（台本のように、引数の書き方やファイルに気をつけなくてよい）。
    /// </summary>
    public sealed partial class McpServer
    {
        private const string MeshCommon = "Tsuzuri の MeshCentral の端末（この会話でまだ読んでいなければ、使う前に Tsuzuri の決まりのファイル rules-mesh.md を読む。mesh_run は、今の状態に「MeshCentral: 利用者が許している」の段があるときだけ。mesh_status は、その段があるときと、「MeshCentral（今は許していない…）」の段にまだ渡していない答えがあると書いてあるとき。動かすのは利用者の頼みに要るコマンドだけで、頼まれていない変更はしない。1 回に 1 つ呼び、答えを見てから次を呼ぶ）。";

        public static readonly string[] MeshShells = { "cmd", "powershell", "sh" };

        public const int MeshMaxSeconds = 540;

        private static List<object> MeshTools()
        {
            return new List<object>
            {
                Tool("mesh_run", "利用者が選んだ端末でコマンドを 1 回動かし、済むまで待って出力を返す（対話はできない。途中で止める仕組みは無い）。seconds のうちに済まなければ、そう返す（端末では動き続け、出力はあとで mesh_status で読む）。" + MeshCommon,
                    Schema(new[] { "device", "command" },
                        Prop("device", "string", "端末（今の状態の「MeshCentral: 利用者が許している（端末「…」」の「」の中を、名前と後ろの # の印までそのまま。今、許している端末と名前か印が違えば、何も送らずに断る）"),
                        Prop("command", "string", "動かすコマンド（何行でもよい。シェルの標準入力に 1 行ずつ渡る）"),
                        Choice("shell", "シェル（Windows の端末は powershell か cmd。付けなければ powershell。ほかの端末は sh）", MeshShells),
                        Prop("seconds", "integer", "待つ秒（1〜" + MeshMaxSeconds + "。付けなければ 60）"))),
                Tool("mesh_status", "選んである端末と、それが今 MeshCentral につながっているか、答えを待っているコマンドと、この会話が送ったコマンドのまだ渡していない答え（待つ秒のうちに済まなかったもの・「結果は分かったが、出力は届いていない」もの（待つのをやめた・つながりが切れた・断られたなど）も）を返す。許していなくても、まだ渡していない答えは返す。" + MeshCommon, Schema()),
            };
        }

        /// <summary>MeshCentral の道具を呼ぶ（MeshCentral の道具でなければ null）。</summary>
        private Dictionary<string, object> CallMesh(string name, Dictionary<string, object> arguments)
        {
            switch (name)
            {
                case "mesh_status":
                    return Reply(_ask("mesh-status\t" + _tab.Replace('\t', ' ')));
                case "mesh_run":
                    string command;
                    if (!Words(arguments, "command", out command) || command.Trim().Length == 0) return Refuse("command（動かすコマンド）を付ける（何も送っていない）。");
                    string device;
                    if (!Words(arguments, "device", out device) || device.Trim().Length == 0) return Refuse("device（今の状態に出ている端末の「」の中。名前と # の印）を付ける（何も送っていない）。");
                    string shell;
                    if (!OptionalWords(arguments, "shell", out shell)) return Refuse("shell は文字列（何も送っていない）。");
                    if (shell.Length > 0 && Array.IndexOf(MeshShells, shell) < 0) return Refuse("shell は " + string.Join("・", MeshShells) + " のどれか（何も送っていない）。");
                    int seconds;
                    if (!arguments.ContainsKey("seconds")) seconds = 60;
                    else if (!Integer(arguments, "seconds", out seconds)) return Refuse("seconds は整数の秒（何も送っていない）。");
                    if (seconds < 1 || seconds > MeshMaxSeconds) return Refuse("seconds は 1〜" + MeshMaxSeconds + "（何も送っていない）。");
                    var answer = _ask("mesh-run\t" + _tab.Replace('\t', ' ') + "\t" + shell + "\t" + seconds.ToString(CultureInfo.InvariantCulture) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(command)) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(device.Trim())));
                    // 届かなかった・答えが無かったときは、送ったかどうかが分からない
                    if (answer.Kind == "error" && (answer.Text.StartsWith("Tsuzuri に届かなかった", StringComparison.Ordinal) || answer.Text.StartsWith(Answer.NoAnswer, StringComparison.Ordinal)))
                        answer.Text += "（送ったか分からない。同じコマンドを確かめずに送り直さない。利用者に伝え、Tsuzuri が動いていれば、mesh_status で、答えを待っているコマンド・まだ渡していない答えがあるかを確かめる）";
                    return Reply(answer);
                default:
                    return null;
            }
        }
    }
}
