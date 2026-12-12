using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Tsuzuri.Office
{
    /// <summary>
    /// AI が書いた Excel の COM の台本（excel.ps1 -Script）に、保存・閉じる・開く・マクロなどの呼び出しの語が無いかを見る（2026-11-25。利用者の判断）。
    /// Tsuzuri と AiLink で同じもの。本当の確かめは excel-guard.ps1（PowerShell の構文解析で、許した形だけを通す）で、これはその前の粗い網。
    /// 文字（'…'・$( の無い "…"）・コメント・変数の名前の中の語は見ない（2026-12-12。Savings のようなシート名・見出しを書く台本まで断っていた）。
    /// 見ない所を広く取りすぎると語を見落とすので、分けられない書き方（閉じていない文字・$( を含む "…"）は、そのまま見る。
    /// 試験は tools/excel-words.sh。
    /// </summary>
    internal static class ExcelScriptWords
    {
        /// <summary>
        /// 含んではいけない語（大文字・小文字を区別しない。語の一部でも）。保存（save を含む語。Saved・AutoSave も）・閉じる・Excel を終える・
        /// ブックを読み込み直す（保存していない変更が消える）・プロセスを止める・キーを送る（Ctrl+S を送れば保存になる）。
        /// </summary>
        private static readonly Regex Forbidden = new Regex(
            // DisplayAlerts・.Open…・.Run・ExecuteExcel4Macro（2026-11-25。利用者の判断）: 確かめを消して保存していない変更を捨てる・開いているブックを開き直す・
            // ブックやファイルを開く・マクロを動かすのを、台本でさせない（AI に渡さない場所のブックを開いて読む道にもなるため）
            @"save|\bclose\b|\bquit\b|changefileaccess|stop-process|taskkill|sendkeys|\bkill\b|displayalerts|\.open|\.run\b|\.runautomacros|executeexcel4macro"
            // 開く・動かすほかの道（パスを渡した Workbooks.Add・FollowHyperlink・Invoke-Item・Start-Process）と、メンバーの名前を文字や変数にした呼び出し（.'Open'(…)・.$m(…)・.'Saved'）
            + @"|workbooks\s*\.\s*add\s*\(\s*[^)\s]|followhyperlink|invoke-item|start-process|(?<!\.)\.\s*['""]|(?<!\.)\.\s*\$|(?<!\.)\.\s*\(",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>含んではいけない語を探す。見つかればその語（元の台本の字のまま）、無ければ null。</summary>
        public static string Find(string script)
        {
            int line;
            return Find(script, out line);
        }

        /// <summary>
        /// 含んではいけない語を探す。見つかればその語（元の台本の字のまま）、無ければ null。
        /// wholeFrom は、見つけた語が「文字やコメントを分けて読むのをやめた所」より後ろにあったとき、やめた所の行の番号（1 から）。前なら 0。
        /// CR だけの改行があって、はじめから分けずに読んだときは -1。
        /// </summary>
        public static string Find(string script, out int wholeFrom)
        {
            wholeFrom = 0;
            if (string.IsNullOrEmpty(script)) return null;
            int stop;
            var match = Forbidden.Match(Mask(script, out stop));
            if (!match.Success) return null;
            if (match.Index >= stop) wholeFrom = CrOnly(script) ? -1 : 1 + script.Take(stop).Count(c => c == '\n');
            return script.Substring(match.Index, match.Length);
        }

        /// <summary>Find で見つけた語で断ったときに、AI に返すわけ（AI に渡す文。変えたら別のエージェントの見直しを通す）。</summary>
        public static string Refusal(string word, int wholeFrom)
        {
            return (wholeFrom < 0
                       ? "台本の改行に CR だけのものがあるので、文字やコメントの中の語も見た（改行は CR+LF か LF にする）。"
                       : wholeFrom > 0
                       ? "台本の " + wholeFrom + " 行目に、文字やコメントの終わりを確かに読めない書き方（$( か ${ を含む \"…\"・全角の引用符・空白のあとでない # など）があったので、"
                         + "そこから後ろは文字やコメントの中の語も見た。"
                       : string.Empty)
                   + "保存・閉じる・Excel を終える・読み込み直す・プロセスを止める・キーを送る・確かめを消す・開く・マクロを動かす呼び出しを含む台本は動かさない（「" + word + "」を含んでいる。"
                   + "save を含む語（Saved・AutoSave・Unsaved なども）・Close・Quit・ChangeFileAccess・Stop-Process・taskkill・SendKeys・Kill・DisplayAlerts・"
                   + ".Open で始まる呼び出し（Workbooks.Open・OpenText など）・.Run・RunAutoMacros・ExecuteExcel4Macro・パスを渡した Workbooks.Add・FollowHyperlink・Invoke-Item・Start-Process の語と、"
                   + "メンバーの名前を文字や変数にした書き方（.'Open'(…)・.$m(…)・.'Saved'）は、コードの中では名前の一部でも使えない。"
                   + "値として書いた文字（'…' と @'…'@、$( を含まない \"…\" と @\"…\"@）・コメント（# の前は行の頭か空白。<# #> も）・$ で始まる変数の名前（$unsaved など）の中なら使える。"
                   + "ただし、$( か ${ を含む \"…\"・‘’“” などの全角の引用符（PowerShell は引用符として読む）・空白のあとでない # があると、そこから後ろは文字やコメントの中の語も断る。"
                   + "\"…\" に $( は使わず、'Saved: ' + $n のように文字を分けて書く）。"
                   + "保存とブックを閉じるのは利用者がする。何もしていない";
        }

        /// <summary>
        /// 文字・コメント・変数の名前の中身を x に替えた写し（字数と改行の位置は元のまま。見つけた語の位置を元の台本で引けるように）。
        /// 引用符と $ は残すので、.'Save'・.$m はそのまま見つかる。
        /// PowerShell と同じに読めるか分からない所に来たら、そこで替えるのをやめ、あとは全部見る（見落とさない側に倒す）:
        /// 閉じていない文字・コメント・here-string・${…}、$( か ${ を含む "…" と @"…"@（その中の引用符で終わりを取り違えるため）、
        /// PowerShell が引用符として読む全角の字（コードの中の ‘’‚‛“”„、'…' の中の ‘’‚‛、"…" の中の “”„、here-string の行の頭の全角の引用符と @）、
        /// 空白や ; { } ( ) | , のあとでない # と <#。CR だけの改行がある台本は、何も替えずに全部見る。
        /// stop は替えるのをやめた所（最後まで替えたら字数）。
        /// （2026-12-12 の見直しで、終わりを取り違えてあとのコードを隠す書き方が見つかったので、この形にした。試験は tools/excel-words.sh）
        /// </summary>
        private static string Mask(string s, out int stop)
        {
            var masked = s.ToCharArray();
            stop = 0;
            if (CrOnly(s)) return s;   // CR だけの改行（here-string の見出しや行の頭を、PowerShell と同じに見分けられない）
            var i = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (IsSmartQuote(c)) break;
                if (c == '`')
                {
                    i += 2;   // ` で逃がした字（` のあとの引用符は文字の始まりではない）
                }
                else if (c == '#')
                {
                    if (!CommentMayStart(s, i)) break;
                    var end = LineEnd(s, i);
                    Blank(masked, i + 1, end);
                    i = end;
                }
                else if (c == '<' && At(s, i + 1, '#'))
                {
                    if (!CommentMayStart(s, i)) break;
                    var end = s.IndexOf("#>", i + 2, StringComparison.Ordinal);
                    if (end < 0) break;
                    Blank(masked, i + 2, end);
                    i = end + 2;
                }
                else if (c == '@' && (At(s, i + 1, '\'') || At(s, i + 1, '"')) && HereStringHeader(s, i + 2) >= 0)
                {
                    var quote = s[i + 1];
                    var body = HereStringHeader(s, i + 2);   // 見出しの行の終わりの \n
                    var end = s.IndexOf("\n" + quote + "@", body, StringComparison.Ordinal);
                    if (end < 0 || HasSmartTerminator(s, body, end, quote)
                        || (quote == '"' && (s.IndexOf("$(", body, end - body, StringComparison.Ordinal) >= 0 || s.IndexOf("${", body, end - body, StringComparison.Ordinal) >= 0))) break;
                    Blank(masked, body + 1, end);
                    i = end + 3;
                }
                else if (c == '\'')
                {
                    var end = i + 1;
                    while (end < s.Length && !IsSmartSingle(s[end]) && !(s[end] == '\'' && !At(s, end + 1, '\''))) end += s[end] == '\'' ? 2 : 1;   // '' は ' の字
                    if (end >= s.Length || IsSmartSingle(s[end])) break;
                    Blank(masked, i + 1, end);
                    i = end + 1;
                }
                else if (c == '"')
                {
                    var end = i + 1;
                    while (end < s.Length && !IsSmartDouble(s[end]) && !(s[end] == '$' && (At(s, end + 1, '(') || At(s, end + 1, '{'))) && !(s[end] == '"' && !At(s, end + 1, '"')))
                        end += s[end] == '`' || s[end] == '"' ? 2 : 1;   // `x と "" は字
                    if (end >= s.Length || s[end] != '"') break;   // 閉じていない・全角の引用符・$( と ${
                    Blank(masked, i + 1, end);
                    i = end + 1;
                }
                else if (c == '$' && At(s, i + 1, '{'))
                {
                    var end = i + 2;
                    while (end < s.Length && s[end] != '}') end += s[end] == '`' ? 2 : 1;
                    if (end >= s.Length) break;
                    Blank(masked, i + 2, end);
                    i = end + 1;
                }
                else if (c == '$' && i + 1 < s.Length && IsNameChar(s[i + 1]))
                {
                    var end = i + 1;
                    while (end < s.Length && IsNameChar(s[end])) end++;
                    // 範囲の付いた変数（$script:saved）も、名前まで替える。$env: などのドライブは替えない（excel-guard.ps1 が断る）
                    if (At(s, end, ':') && end + 1 < s.Length && IsNameChar(s[end + 1]) && Scopes.Contains(s.Substring(i + 1, end - i - 1).ToLowerInvariant()))
                    {
                        end++;
                        while (end < s.Length && IsNameChar(s[end])) end++;
                    }
                    Blank(masked, i + 1, end);
                    i = end;
                }
                else
                {
                    i++;
                }
            }
            stop = Math.Min(i, s.Length);
            return new string(masked);
        }

        private static bool CrOnly(string s)
        {
            return Regex.IsMatch(s, "\r(?!\n)");
        }

        private static readonly string[] Scopes = { "script", "global", "local", "private", "using" };

        private static bool IsNameChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }

        private static bool IsSmartQuote(char c)
        {
            return IsSmartSingle(c) || IsSmartDouble(c);
        }

        /// <summary>PowerShell が ' と同じに読む全角の字。</summary>
        private static bool IsSmartSingle(char c)
        {
            return c == '\u2018' || c == '\u2019' || c == '\u201A' || c == '\u201B';
        }

        /// <summary>PowerShell が " と同じに読む全角の字。</summary>
        private static bool IsSmartDouble(char c)
        {
            return c == '\u201C' || c == '\u201D' || c == '\u201E';
        }

        /// <summary>here-string の中に、全角の引用符で書いた終わりの行（行の頭の ’@ など）があるか。</summary>
        private static bool HasSmartTerminator(string s, int from, int end, char quote)
        {
            for (var i = from; i < end; i++)
                if (s[i] == '\n' && i + 2 < s.Length && (quote == '\'' ? IsSmartSingle(s[i + 1]) : IsSmartDouble(s[i + 1])) && s[i + 2] == '@') return true;
            return false;
        }

        /// <summary># か &lt;# をコメントの始まりとみなしてよいか（行の頭・空白・; { } ( ) | , のあと）。ほかの所の # は、PowerShell がどう読むかで分かれるので、みなさない。</summary>
        private static bool CommentMayStart(string s, int i)
        {
            if (i == 0) return true;
            var before = s[i - 1];
            return char.IsWhiteSpace(before) || ";{}()|,".IndexOf(before) >= 0;
        }

        /// <summary>行の終わり（\n か \r。PowerShell は \r だけでも行のコメントを終える）。無ければ文字の終わり。</summary>
        private static int LineEnd(string s, int from)
        {
            var end = s.IndexOfAny(new[] { '\n', '\r' }, from);
            return end < 0 ? s.Length : end;
        }

        private static bool At(string s, int index, char c)
        {
            return index < s.Length && s[index] == c;
        }

        /// <summary>here-string の見出し（@' か @" のあとに空白だけが続いて改行）なら、その改行の位置。違えば -1。</summary>
        private static int HereStringHeader(string s, int from)
        {
            var i = from;
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r')) i++;
            return i < s.Length && s[i] == '\n' ? i : -1;
        }

        /// <summary>from から end の手前までを x に替える（改行はそのまま）。</summary>
        private static void Blank(char[] text, int from, int end)
        {
            for (var i = from; i < end && i < text.Length; i++)
                if (text[i] != '\n' && text[i] != '\r') text[i] = 'x';
        }
    }
}
