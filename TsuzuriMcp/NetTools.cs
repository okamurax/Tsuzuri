using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TsuzuriMcp
{
    /// <summary>
    /// 通信の解析を MCP の道具にする（2026-12-12。net.ps1 と同じ働き）。道具の呼び出しを、net.ps1 と同じパイプの頼み（net\t種類\t会話の印\tBase64(引数)\t数）に置き換える。
    /// 引数の決まり（要るもの・範囲）は net.ps1 と同じに、頼む前にここで確かめる（範囲の細かい確かめは Tsuzuri の TrafficHub）。
    /// </summary>
    public sealed partial class McpServer
    {
        private const string NetCommon = "Tsuzuri の通信の解析（この会話でまだ読んでいなければ、使う前に Tsuzuri の決まりのファイル rules-net.md を読む。パケットキャプチャはしない。ping・tracert・arp -a などは自分でコマンドで。頼まれた調べにだけ使う）。";

        /// <summary>通信の解析の道具（どれも許可を尋ねずに使わせる。MainWindow.Ai.cs の McpAllowed と合わせる）。</summary>
        public static readonly string[] NetToolNames = { "net_lan", "net_listen", "net_terminal", "net_browser", "net_who", "net_read", "net_stop", "net_list" };

        private static List<object> NetTools()
        {
            return new List<object>
            {
                Tool("net_lan", "LAN の機器を洗い出す（同じサブネットなら ARP と ping、名乗り（逆引き DNS・NetBIOS・mDNS・SSDP と UPnP・WS-Discovery）、主なポート・あいさつ（SSH などのバナー）・Web の画面・TTL、MAC のメーカー、種類の見当）。答えの終わりに、比べる用の短い一覧（IP MAC 名前。毎回同じ形）が付く（Tsuzuri は前の調べと比べない。比べ方は rules-net.md）。プライベートアドレスとリンクローカルの中で /22 まで。50 秒まで待ち、それより長ければ番号を返す（net_read で読む）。" + NetCommon,
                    Schema(Prop("subnet", "string", "調べる範囲（「192.168.1.0/24」。無ければ、このパソコンのいるサブネット。/22 より広ければ、このパソコンのいる /24）"),
                        Prop("snmp", "boolean", "SNMP（v2c。community は public だけ）でも機種を尋ねる（ほかで機種が分からないときだけ）"),
                        Prop("ports", "string", "決まったポートのほかに見るポート（「8014,10443」。32 個まで）"))),
                Tool("net_listen", "聞いている間は何も送らずに、機器が自分から流す知らせ（mDNS・SSDP・WS-Discovery・LLMNR）を seconds 秒集める記録を始め、番号を返す（net_read で読む。終わったときに、SSDP の知らせにあった機器の説明を 20 台まで取りに行く）。" + NetCommon,
                    Schema(new[] { "seconds" }, Prop("seconds", "integer", "記録する秒（10〜3600）"), Prop("after", "integer", "何秒後に始めるか（0〜3600。無ければすぐ）"))),
                Tool("net_terminal", "共通ターミナルのコマンドがつないだ相手（TCP）と UDP の口を seconds 秒記録し始め、番号を返す（net_read で読む）。" + NetCommon,
                    Schema(new[] { "seconds" }, Prop("seconds", "integer", "記録する秒（10〜3600）"), Prop("after", "integer", "何秒後に始めるか（0〜3600。無ければすぐ）"))),
                Tool("net_browser", "Tsuzuri のブラウザの通信の記録（任せてからのもの。iframe・Worker の中も）を、宛先のホストごと（IP・見分け・プロトコル・量・種類・証明書）と、動画・音声・WebSocket・失敗にまとめて返す。ブラウザを任せていなければ断られる。" + NetCommon,
                    Schema(Prop("after", "integer", "前の答えに出た番号。そのあとに始まったか済んだ通信だけ（browser_net の通信の番号とは別のもの）"))),
                Tool("net_who", "IP かホストの名前が何かを返す（アドレスの性質・ARP の表の MAC とメーカー・クラウドと CDN・逆引きの名前）。" + NetCommon,
                    Schema(new[] { "target" }, Prop("target", "string", "IP かホストの名前"))),
                Tool("net_read", "調べ・記録の結果を返す（net_listen・net_terminal は途中でも読める。net_lan は済むまで結果が無い）。" + NetCommon,
                    Schema(new[] { "id" }, Prop("id", "integer", "調べ・記録の番号"), Prop("from", "integer", "何字目から（答えの終わりの -From n の n。初めからなら 0 か無し）"))),
                Tool("net_stop", "この会話が始めた調べ・記録を止める（net_listen・net_terminal は、そこまでの結果を net_read で読める。net_lan は止めると結果は無い）。" + NetCommon,
                    Schema(new[] { "id" }, Prop("id", "integer", "記録の番号"))),
                Tool("net_list", "調べ・記録の一覧（全部の会話で共通。様子と、この会話のものか）を返す。" + NetCommon, Schema()),
            };
        }

        private Dictionary<string, object> NetSend(string kind, string argument, string option)
        {
            var request = "net\t" + kind + "\t" + _tab.Replace('\t', ' ') + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(argument ?? string.Empty)) + "\t" + option;
            return Reply(_ask(request));
        }

        private static bool OptionalInteger(Dictionary<string, object> arguments, string key, out int value)
        {
            value = 0;
            return !arguments.ContainsKey(key) || Integer(arguments, key, out value);
        }

        /// <summary>通信の解析の道具を呼ぶ（通信の解析の道具でなければ null）。</summary>
        private Dictionary<string, object> CallNet(string name, Dictionary<string, object> arguments)
        {
            int seconds, after, id, from;
            switch (name)
            {
                case "net_lan":
                    string subnet;
                    if (!OptionalWords(arguments, "subnet", out subnet)) return Refuse("subnet は文字列（「192.168.1.0/24」。何もしていない）。");
                    bool snmp;
                    if (!Flag(arguments, "snmp", out snmp)) return Refuse("snmp は true か false（何もしていない）。");
                    string ports;
                    if (!OptionalWords(arguments, "ports", out ports)) return Refuse("ports は文字列（「8014,10443」。何もしていない）。");
                    var parts = new List<string>();
                    if (snmp) parts.Add("snmp");
                    if (ports.Trim().Length > 0) parts.Add("ports=" + System.Text.RegularExpressions.Regex.Replace(ports, @"\s", string.Empty));
                    return NetSend("lan", subnet.Trim(), string.Join(";", parts));
                case "net_listen":
                case "net_terminal":
                    if (!arguments.ContainsKey("seconds") || !Integer(arguments, "seconds", out seconds)) return Refuse("seconds（記録する秒。10〜3600）を整数で付ける（何もしていない）。");
                    if (!OptionalInteger(arguments, "after", out after)) return Refuse("after は整数の秒（何もしていない）。");
                    return NetSend(name == "net_listen" ? "listen" : "terminal", string.Empty, seconds.ToString(CultureInfo.InvariantCulture) + "," + after.ToString(CultureInfo.InvariantCulture));
                case "net_browser":
                    if (!OptionalInteger(arguments, "after", out after)) return Refuse("after は整数（前の net_browser の答えに出た番号。browser_net の通信の番号ではない。何もしていない）。");
                    return NetSend("browser", string.Empty, after.ToString(CultureInfo.InvariantCulture));
                case "net_who":
                    string target;
                    if (!Words(arguments, "target", out target) || target.Trim().Length == 0) return Refuse("target（IP かホストの名前）を付ける（何もしていない）。");
                    return NetSend("who", target.Trim(), string.Empty);
                case "net_read":
                    if (!arguments.ContainsKey("id") || !Integer(arguments, "id", out id)) return Refuse("id（調べ・記録の番号）を整数で付ける（何もしていない）。");
                    if (!OptionalInteger(arguments, "from", out from)) return Refuse("from は整数（何もしていない）。");
                    return NetSend("read", string.Empty, id.ToString(CultureInfo.InvariantCulture) + "," + from.ToString(CultureInfo.InvariantCulture));
                case "net_stop":
                    if (!arguments.ContainsKey("id") || !Integer(arguments, "id", out id)) return Refuse("id（記録の番号）を整数で付ける（何もしていない）。");
                    return NetSend("stop", string.Empty, id.ToString(CultureInfo.InvariantCulture));
                case "net_list":
                    return NetSend("list", string.Empty, string.Empty);
                default:
                    return null;
            }
        }
    }
}
