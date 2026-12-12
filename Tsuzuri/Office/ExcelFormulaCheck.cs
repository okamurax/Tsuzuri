using System.Text;
using System.Text.RegularExpressions;

namespace Tsuzuri.Office
{
    /// <summary>
    /// AI が excel.ps1 -Write でセルに書く式を、書く前に確かめる（2026-12-12。TODO の 2026-11-26 の評価の指摘）。
    /// 書く中身は Tsuzuri の手元にあるので、外とつながる式を断れる: 外のブックやフォルダを指す参照（[Book.xlsx]Sheet!A1・'C:\x\[a.xlsx]S'!A1・\\server\…）、
    /// ネットや外のプログラムに触れる関数（WEBSERVICE・IMAGE・RTD など）、DDE（=cmd|' /c …'!A1）。
    /// 台本（-Script）の中の式は確かめられない（AI への指示で避けさせる）。文字（"…"）の中は見ない。
    /// INDIRECT は文字で場所を指すので、文字をどう組み立てても（CHAR(91)・ほかのセルの文字）開いているブックを指せる。文字からは確かめきれないので、
    /// INDIRECT を使うか（UsesIndirect）だけをここで見て、AI に渡さない場所のブックが同じ Excel で開いている間は、書く所（ExcelBridge.WriteCore）で断る（閉じたブックは INDIRECT で指せない）。
    /// 試験は tools/excel-words.sh（台本の断る語と同じ道具）。
    /// </summary>
    internal static class ExcelFormulaCheck
    {
        /// <summary>
        /// セルに書く値が、断る式ならそのわけ（AI に渡す文）、よければ null。
        /// 式とみなすのは = か全角の ＝ で始まるものだけ（2026-12-12 に VM の Excel で Formula2・Formula に入れて確かめた: + - @ で始まる値・頭に空白のある値は、
        /// +cmd|x!A0 も含めて文字か数として入る。＝ で始まれば式になり、そのとき式の中の全角の英字・記号（ｃｍｄ｜・ＷＥＢＳＥＲＶＩＣＥ）も半角に直して読む）。
        /// なので、全角を半角に直した形（NFKC）で確かめる。
        /// </summary>
        public static string Problem(string cell)
        {
            if (string.IsNullOrEmpty(cell)) return null;
            var text = cell.Normalize(NormalizationForm.FormKC);
            if (text.Length == 0 || text[0] != '=') return null;

            var code = WithoutStrings(text);
            var names = WithoutNames(code);
            // シートの名前・列の名前には | を使えるので、伏せてから見る（DDE の cmd|'…'!A0 の | は引用符の外に残る）
            if (names.IndexOf('|') >= 0) return "DDE（|）を含む式は書かない（ほかのプログラムを動かしうる）";
            // \ は列の名前にも使えるが、フォルダの場所を取り違えないよう、伏せる前の式で見る（断る側に倒す）
            var reference = OtherPlace(code);
            if (reference != null) return reference;

            var function = OutsideFunction.Match(names);
            if (function.Success)
            {
                var from = System.Math.Max(0, function.Index - 12);
                var to = System.Math.Min(text.Length, function.Index + function.Length + 12);
                return function.Groups[1].Value.ToUpperInvariant() + " はネットや外のプログラム・データの接続に触れる関数なので書かない（式の「" + text.Substring(from, to - from) + "」の所。"
                       + "LET の名前や定義した名前で同じ語を使っているなら、別の名前にする）";
            }
            return null;
        }

        /// <summary>セルに書く値が、INDIRECT を使う式か（名前だけで渡すのも。全角も）。</summary>
        public static bool UsesIndirect(string cell)
        {
            if (string.IsNullOrEmpty(cell)) return false;
            var text = cell.Normalize(NormalizationForm.FormKC);
            if (text.Length == 0 || text[0] != '=') return false;
            return Indirect.IsMatch(WithoutNames(WithoutStrings(text)));
        }

        /// <summary>外のブック・フォルダを指す参照があれば、断るわけ。無ければ null。</summary>
        private static string OtherPlace(string code)
        {
            if (code.IndexOf('\\') >= 0) return "フォルダやほかのパソコンの場所（\\）を含む式は書かない（外のブックやファイルを指す）";
            foreach (Match quoted in QuotedSheet.Matches(code))
            {
                if (quoted.Groups[1].Value.IndexOfAny(new[] { '[', ']', '/' }) >= 0)
                    return "外のブックを指す参照（" + quoted.Value + "）を含む式は書かない（同じブックのシートは 'シート名'!A1 の形で指す）";
            }
            var book = OtherBook.Match(code);
            if (book.Success) return "外のブックを指す参照（" + book.Value + "）を含む式は書かない（同じブックのシートは シート名!A1 の形で指す）";
            var named = OtherBookName.Match(code);
            if (named.Success) return "外のブックの名前を指す参照（" + named.Value + "）を含む式は書かない";
            return null;
        }

        private static readonly Regex Indirect = new Regex(@"(?<![\w.\['])(?:_xlfn\.)?INDIRECT(?![\w.!'\[\]])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// 'シート名'! の形（'' は ' の字）。中に [ ] / があれば外のブック（シートの名前にはこれらの字を使えない）。
        /// : は同じブックの 3D 参照（'Q1 2025:Q4 2025'!A1）にも出るので見ない（C:\ は \ で、https: は / で断る）。
        /// </summary>
        private static readonly Regex QuotedSheet = new Regex(@"'((?:[^']|'')*)'\s*!", RegexOptions.CultureInvariant);

        /// <summary>
        /// [ブック]シート! の形（[1]Sheet1!・3D 参照の [ブック]Sheet1:Sheet3! も）。テーブルの参照（Table1[列]・[@列]）と分けるため、[ の前が名前の続きでなく、] のすぐあとがシートの名前と ! のもの。
        /// </summary>
        private static readonly Regex OtherBook = new Regex(@"(?<![\w.\]])\[[^\[\]]*\][^\s\[\]!(),+\-*/&=<>^;'""{}%]*!", RegexOptions.CultureInvariant);

        /// <summary>ブック.xlsx!名前 の形（引用符の付いた形は QuotedSheet・\ で断る）。</summary>
        private static readonly Regex OtherBookName = new Regex(@"\.xl[a-z]{0,2}'?\s*!", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// ネット（WEBSERVICE・IMAGE・STOCKHISTORY・TRANSLATE・DETECTLANGUAGE・COPILOT・PY）・外のプログラム（RTD・CALL・REGISTER・EXEC）・
        /// データの接続（CUBE…・SQL.REQUEST）・ファイル（FILES・DIRECTORY・FOPEN など XLM の関数）に触れる関数。名前の前の _xlfn. などの印も見る。
        /// ファイルや URL を読む IMPORTTEXT・IMPORTCSV も。HYPERLINK は押すまで何もしないので通す。
        /// 今の Excel は関数を名前だけで渡せる（=LET(f,WEBSERVICE,f(…))・=MAP(A1:A3,WEBSERVICE)）ので、( が無くても見る。
        /// シートの名前（Files!A1・'Image List'!）とテーブルの列（Table1[Image]・[@Call]）は除く（WithoutNames で伏せたうえで、! の前の名前も除く）。
        /// </summary>
        private static readonly Regex OutsideFunction = new Regex(
            @"(?<![\w.\['])(?:_xlfn\.|_xlws\.|_xludf\.)?(WEBSERVICE|IMAGE|STOCKHISTORY|TRANSLATE|DETECTLANGUAGE|COPILOT|PY|RTD|CALL|REGISTER(?:\.ID)?|EXEC|CUBE\w*|SQL\.REQUEST|IMPORTTEXT|IMPORTCSV|FILES|DIRECTORY|FOPEN|FREAD|FREADLN|FWRITE|FWRITELN|EVALUATE)(?![\w.!'\[\]])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// テーブルの参照の [ ] の中身と、'シート名'! のシートの名前を空白に替えたもの（列やシートの名前の中の語を関数と取り違えないため）。
        /// 外のブックの [ ] は先に OtherPlace で断っているので、ここに残る [ ] はテーブルの参照。[ ] の中の ' は次の字の印（'[ ・'] ・'' など）。
        /// [ ] の数が合わなければ替えない（断る側に倒す）。
        /// </summary>
        private static string WithoutNames(string code)
        {
            var masked = new StringBuilder(code);
            var depth = 0;
            for (var i = 0; i < code.Length; i++)
            {
                var c = code[i];
                if (depth > 0 && c == '\'')
                {
                    masked[i] = ' ';
                    if (i + 1 < code.Length) masked[++i] = ' ';
                    continue;
                }
                if (c == '[') depth++;
                else if (c == ']')
                {
                    if (depth == 0) return code;
                    depth--;
                }
                else if (depth > 0) masked[i] = ' ';
            }
            if (depth != 0) return code;
            foreach (Match quoted in QuotedSheet.Matches(masked.ToString()))
            {
                var name = quoted.Groups[1];
                for (var j = name.Index; j < name.Index + name.Length; j++) masked[j] = ' ';
            }
            return masked.ToString();
        }

        /// <summary>
        /// 式の中の "…" の中身を空白に替えたもの（"" は " の字）。Excel の式の字の区切りに合わせて、'…' のシートの名前（'' は ' の字）と
        /// [ … ] のテーブルの参照・外のブック（入れ子を数え、中の ' は次の字の印）の中の " は文字の始まりにしない（" を含むシート名・列名の間のコードを見落とさないため。2026-12-12 の見直し）。
        /// 区切りが分からなくなった所（閉じていない "・'・[、開いていない ]）からあとは替えない（断る側に倒す）。
        /// </summary>
        private static string WithoutStrings(string formula)
        {
            var code = new StringBuilder(formula);
            var depth = 0;
            var i = 0;
            while (i < formula.Length)
            {
                var c = formula[i];
                if (depth > 0)
                {
                    if (c == '\'') i++;
                    else if (c == '[') depth++;
                    else if (c == ']') depth--;
                    i++;
                    continue;
                }
                if (c == '[')
                {
                    depth++;
                    i++;
                    continue;
                }
                if (c == ']') break;
                if (c == '\'' || c == '"')
                {
                    var end = Closing(formula, i, c);
                    if (end < 0) break;
                    if (c == '"')
                        for (var j = i + 1; j < end; j++) code[j] = ' ';
                    i = end + 1;
                    continue;
                }
                i++;
            }
            return code.ToString();
        }

        /// <summary>from の引用符（' か "）を閉じる位置（2つ続けば中の字）。閉じていなければ -1。</summary>
        private static int Closing(string formula, int from, char quote)
        {
            var end = from + 1;
            while (end < formula.Length)
            {
                if (formula[end] != quote)
                {
                    end++;
                    continue;
                }
                if (end + 1 < formula.Length && formula[end + 1] == quote)
                {
                    end += 2;
                    continue;
                }
                return end;
            }
            return -1;
        }
    }
}
