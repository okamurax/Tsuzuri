using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Tsuzuri
{
    /// <summary>
    /// 共通ターミナル（SharedTerminal）の、文字だけで決まる判断（2026-12-08 のレビューで切り出した。画面に頼らないので tools/terminal-text.sh で確かめられる）。
    /// ・画面の最後の行が、プロンプトだけの行か・問い（パスワード・(Y/N)）か・それ以外か
    /// ・利用者が打ったキーの並びが、何を意味するか（止める・Enter・字を打った・入力欄に字が残る）
    /// ・Claude に渡す画面の、秘密の値を伏せる
    /// 間違えると、機器に意図しない行を実行させる・秘密を Claude に渡すので、変えたら試験に足してから。
    /// </summary>
    internal static class TerminalText
    {
        internal enum LineKind { Prompt, Question, Busy }

        /// <summary>
        /// 画面の最後の行（カーソルの行）が何か。
        /// Prompt: プロンプトだけの行（「PS C:\&gt;」「RTX1210#」「user@host:~$」のように、終わりが &gt; # $ % ❯ の行。後ろに打った字が無い）。
        ///   終わりが % でも、前が数字（と空白）なら進み具合（「45%」）なのでプロンプトにしない。
        /// Question: 問い（パスワード・パスフレーズ・(Y/N) など）で止まっている。
        /// Busy: それ以外（まだ動いている・入力欄に字がある・プロンプトの形が違う・空）。
        /// 迷ったら Prompt にしない（Prompt のときだけ Claude の行を Enter 付きで送るため）。
        /// </summary>
        internal static LineKind KindOf(string line)
        {
            var text = (line ?? string.Empty).TrimEnd();
            if (text.Length == 0) return LineKind.Busy;
            // (Y/N)・[y/N]・(yes/no) は、行のどこにあっても問い（「Save new configuration ? (Y/N)」）
            if (Regex.IsMatch(text, @"(?i)[\(\[<]\s*y(es)?\s*/\s*n(o)?\b[^\)\]>]*[\)\]>]")) return LineKind.Question;
            // password・passphrase は、そのあと行の終わりまでにプロンプトの記号（> # $ %）が無ければ問い（「Password:」「Enter passphrase for key '…':」「パスワード:」）
            // （「Enter password>」のように、終わりがプロンプトの記号の問いも）
            if (Regex.IsMatch(text, @"(?i)(password|passphrase|パスワード|パスフレーズ)[^>#$%❯]*[>:：]?$")) return LineKind.Question;
            if (Regex.IsMatch(text, @"[0-9]\s*%$")) return LineKind.Busy;   // 進み具合
            if (!Regex.IsMatch(text, @"[>#$%❯]$")) return LineKind.Busy;
            // 出力の途中の行で、たまたま終わりが記号のものを除く（2026-12-08 のレビュー）:
            // ・< で始まる行（「</html>」「<done>」）
            // ・記号の前が、記号や線の並び（「#####」「=====>」「---->」）。プロンプトなら、記号の前は名前・場所・括弧など（英数字・) ] ~ \ / : 空白）
            // 記号だけの「>」「#」「$」「%」と、続きの行の「>>」「>>>」はプロンプト
            var trimmed = text.TrimStart();
            if (trimmed == ">>" || trimmed == ">>>") return LineKind.Prompt;
            if (trimmed.StartsWith("<", StringComparison.Ordinal)) return LineKind.Busy;
            if (trimmed.Length == 1) return LineKind.Prompt;
            var before = trimmed[trimmed.Length - 2];
            return char.IsLetterOrDigit(before) || ")]~\\/: ".IndexOf(before) >= 0 ? LineKind.Prompt : LineKind.Busy;
        }

        /// <summary>
        /// プロンプトの頭（「RTX1210#」の RTX1210、「user@host:~$」の user@host、「PS C:\work&gt;」の PS、「[root@host ~]#」の root@host）。
        /// 続けて送っている途中で、つなぎ先が変わった・切れた（ssh が終わって手元の PowerShell に戻った）のを見分ける（2026-12-08 のレビュー。
        /// 前は、戻った PowerShell のプロンプトもプロンプトなので、機器向けの残りの行を手元で実行した）。フォルダを移る・管理者に入る・設定のモードに入るだけでは変わらない。
        /// </summary>
        internal static string PromptHead(string line)
        {
            var match = Regex.Match((line ?? string.Empty).TrimStart().TrimStart('[', '('), @"^[A-Za-z0-9_.\-@]*");
            return match.Value;
        }

        /// <summary>手元の PowerShell のプロンプトか（「PS C:\work&gt;」。共通ターミナルの中はいつも PowerShell なので、ssh が切れるとここへ戻る）。</summary>
        internal static bool IsLocalPrompt(string line)
        {
            return Regex.IsMatch((line ?? string.Empty).Trim(), @"^PS .*>$");
        }

        /// <summary>
        /// 続けて送っている途中で、つなぎ先が変わったか（start は送り始めたときのプロンプトの行、now は今のプロンプトの行。2026-12-08 の再レビュー）。
        /// ・手元の PowerShell のプロンプトへ戻った・手元の PowerShell から別の相手へ入った: 変わった（頭の無いプロンプト「# 」「&gt; 」の相手でも見分ける）
        /// ・頭がどちらもあって、片方がもう片方で始まらない: 変わった（「RTX1210」→「RTX1210pp1」は、機器の中でモードが変わっただけなので同じ）
        /// ・続きの行（「&gt;&gt;」）・頭の無いどうし: 同じと見なす（見分けられない）
        /// </summary>
        internal static bool TargetChanged(string start, string now)
        {
            var text = (now ?? string.Empty).Trim();
            if (text == ">>" || text == ">>>") return false;
            if (IsLocalPrompt(start) != IsLocalPrompt(now)) return true;
            var from = PromptHead(start);
            var to = PromptHead(now);
            if (from.Length == 0 || to.Length == 0) return false;
            return !to.StartsWith(from, StringComparison.Ordinal) && !from.StartsWith(to, StringComparison.Ordinal);
        }

        /// <summary>
        /// カーソルの行が、送った行のエコーが出ただけの行か（プロンプト＋送った行。送った行が % や # で終わると、プロンプトに見える）。
        /// 送った行を除いた残りがプロンプトのときだけエコーと見る（送った行が「#」だけのとき、プロンプトそのものをエコーと取り違えない）。
        /// </summary>
        internal static bool IsEcho(string line, string sent)
        {
            var text = (line ?? string.Empty).TrimEnd();
            var typed = (sent ?? string.Empty).Trim();
            if (typed.Length == 0 || !text.EndsWith(typed, StringComparison.Ordinal)) return false;
            return KindOf(text.Substring(0, text.Length - typed.Length)) == LineKind.Prompt;
        }

        /// <summary>利用者が打ったキーの並び（端末が送ってきた文字）の意味。</summary>
        internal sealed class Input
        {
            /// <summary>画面を動かしうる（Key か、履歴の呼び出しなど Typed のもの）。画面を読んでから置くまでの間にこれがあれば、読んだ画面はもう古い。</summary>
            public bool Activity;

            /// <summary>何かのキーを押した（ESC で始まる並び（矢印・フォーカスの知らせなど）だけなら false）。Claude が続けて送っている最中は、これで止める。</summary>
            public bool Key;

            /// <summary>止める（Esc だけ・Ctrl+C）。</summary>
            public bool Cancel;

            /// <summary>Ctrl+C を含む（入力欄は空になったと見なす）。</summary>
            public bool CtrlC;

            /// <summary>Enter だけ（字が混ざっていない。入力欄は空になったと見なす）。</summary>
            public bool EnterOnly;

            /// <summary>字を打った・貼り付けた・履歴を呼び出した（Claude が続けて送っているなら、止める）。</summary>
            public bool Typed;

            /// <summary>このあと入力欄に字が残っていそうか（Typed のとき）。</summary>
            public bool LeavesText;
        }

        // ESC で始まる並び。端末が自分で返す答え（OSC「ESC ] … BEL か ESC \」・DCS「ESC P … ESC \」）も含める（先に見る。キーを押したことにしない）
        private const string Escapes = @"\x1b(\][^\x07\x1b]*(\x07|\x1b\\)|P[^\x1b]*\x1b\\|\[[0-9;?]*[ -/]*[@-~]|O.|.)";

        private static bool HasText(string text)
        {
            return text.Any(c => c > ' ' && c != '\x7f');
        }

        /// <summary>
        /// 打ったキーの並びを読む。
        /// ・Esc だけ・Ctrl+C: 止める。Ctrl+C は入力欄を空にする。Esc は、PowerShell では空にするが bash・ネットワーク機器では残るので、空になったとは見なさない
        /// ・貼り付けの印（ESC[200~）の付いた貼り付け・履歴の呼び出し（↑↓）: 入力欄に字が残る（改行があっても Enter とは数えない）
        /// ・字と改行の混ざった貼り付け: 打ったと見なし、最後の改行より後ろに字があれば入力欄に残る
        /// ・Enter だけ: 入力欄は空
        /// ・字・Backspace・Tab: 入力欄に字がある。矢印などのキー（ESC で始まる並び）だけなら何もしない
        /// </summary>
        internal static Input ReadInput(string data)
        {
            var input = ReadInputCore(data);
            input.Activity = input.Key || input.Typed;
            return input;
        }

        private static Input ReadInputCore(string data)
        {
            var input = new Input();
            data = data ?? string.Empty;
            input.Key = data == "\x1b" || Regex.Replace(data, Escapes, string.Empty).Length > 0;
            if (data == "\x1b" || data.IndexOf('\x03') >= 0)
            {
                input.Cancel = true;
                input.CtrlC = data.IndexOf('\x03') >= 0;
                return input;
            }

            var plain = Regex.Replace(data, Escapes, string.Empty);
            var pasted = data.IndexOf("\x1b[200~", StringComparison.Ordinal) >= 0;
            var recalled = Regex.IsMatch(data, @"\x1b(\[|O)[AB]");
            var enter = data.IndexOf('\r') >= 0;
            if (pasted || recalled || (enter && HasText(plain)))
            {
                input.Typed = true;
                var tail = enter ? Regex.Replace(data.Substring(data.LastIndexOf('\r') + 1), Escapes, string.Empty) : plain;
                input.LeavesText = pasted || recalled || HasText(tail);
                return input;
            }
            if (enter)
            {
                input.EnterOnly = true;
                return input;
            }
            if (plain.Any(c => c >= ' ' || c == '\b' || c == '\t'))   // Tab は補完で入力欄に字が入る
            {
                input.Typed = true;
                input.LeavesText = true;
            }
            return input;
        }

        /// <summary>鍵の本体らしい行（Base64 だけの長い行）。</summary>
        private static bool LooksLikeKeyBody(string line)
        {
            return Regex.IsMatch((line ?? string.Empty).Trim(), @"^[A-Za-z0-9+/]{40,}={0,2}$");
        }

        /// <summary>
        /// 行の並びを伏せる（1行ごとの MaskSecrets と、秘密鍵の塊）。
        /// ・-----BEGIN … PRIVATE KEY-----（PGP の … PRIVATE KEY BLOCK----- も）から END まで。END が無ければ終わりまで
        /// ・BEGIN が無いのに END がある（Claude に渡す「最後の 20 行」が鍵の途中から始まる。2026-12-08 の再レビュー）: 頭から END までを伏せる
        /// ・BEGIN も END も無くても、Base64 だけの長い行が2行以上続く所（鍵の途中）は伏せる。1行だけ（コミットの番号など）は伏せない
        /// </summary>
        internal static IEnumerable<string> MaskLines(IEnumerable<string> lines)
        {
            const string begin = @"-----BEGIN [A-Z ]*PRIVATE KEY( BLOCK)?-----";
            const string end = @"-----END [A-Z ]*PRIVATE KEY( BLOCK)?-----";
            var source = lines.Select(line => line ?? string.Empty).ToList();
            var hidden = new bool[source.Count];

            var inKey = false;
            var openedAt = -1;
            for (var i = 0; i < source.Count; i++)
            {
                var isBegin = Regex.IsMatch(source[i], begin);
                var isEnd = Regex.IsMatch(source[i], end);
                if (isBegin)
                {
                    inKey = !isEnd;
                    openedAt = i;
                    hidden[i] = true;
                    continue;
                }
                if (isEnd)
                {
                    // BEGIN を見ていない END: 頭（か、前の塊の終わり）からここまでが鍵の後ろ半分
                    if (!inKey) for (var k = openedAt + 1; k <= i; k++) hidden[k] = true;
                    hidden[i] = true;
                    inKey = false;
                    openedAt = i;
                    continue;
                }
                if (inKey) hidden[i] = true;
            }
            // Base64 だけの長い行が続く所
            for (var i = 0; i < source.Count; i++)
            {
                if (!LooksLikeKeyBody(source[i])) continue;
                var last = i;
                while (last + 1 < source.Count && LooksLikeKeyBody(source[last + 1])) last++;
                if (last > i) for (var k = i; k <= last; k++) hidden[k] = true;
                i = last;
            }

            for (var i = 0; i < source.Count; i++) yield return hidden[i] ? "***" : MaskSecrets(source[i]);
        }

        /// <summary>
        /// パスワード・事前共有鍵・community・トークン・鍵などの値を *** に伏せる（ssh-session.ps1 の決まりを広げたもの）。
        /// RTX の show config はパスワードを * で出すが、Linux の設定ファイルなどを cat したときのため。
        /// 名前の前後に字が付いたもの（DB_PASSWORD=・AWS_SECRET_ACCESS_KEY=）・引用符の付いたもの（JSON の "password": "…"）・Authorization の行も伏せる。
        /// 伏せすぎる側に倒す（「password is wrong」のような文も伏せる）。名前だけで値の無い行（「Password:」の問い）は変えない。
        /// </summary>
        internal static string MaskSecrets(string line)
        {
            // URL の中の「利用者:パスワード@」
            var text = Regex.Replace(line ?? string.Empty, @"(://[^/\s:@]+:)[^/\s@]+@", "$1***@");
            return Regex.Replace(text,
                @"(?i)((?:[\w\-]*(?:password|passwd|passphrase|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|pre-?shared-?key|psk|community|authorization)[\w\-]*|pp auth username|pp auth myname|auth user|usm user|tunnel auth on)[""']?)(\s*[=:]\s*|\s+)\S.*$",
                "$1$2***");
        }
    }
}
