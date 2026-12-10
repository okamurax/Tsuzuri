using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Tsuzuri.Markdown;
using Tsuzuri.Office;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 開いている Excel を読み書きする（2026-11-24。利用者の考え。SPEC 19章・4章）。
    // ・COM のオン・オフ（2026-12-10。利用者の判断: COM のエクスプローラの画面をやめ、Excel と Outlook をまとめて「オン」「オフ」だけにする。
    //   触ってほしいときは、対象のブックや Outlook を開いてから話しかける。ブックを選ぶ仕組みは要らない。MainWindow.Com.cs）。
    //   オンの間、Claude は開いているブックのどのシートも読める・書ける・COM の台本で操作できる。オフなら excel.ps1 の頼みを断る。
    //   AI に渡さない場所・https:// などの URL の場所・隠れたブックは扱わない（LAN の共有フォルダ・NAS は扱う）。書く前に、Claude が利用者の許可を取る（AI に渡す文で指示する）。保存は利用者がする。
    // ・今の状態の「Excel」の段に、開いているブックとシートの名前と、Excel で前に出ているブック・シートを書く（どのブックの話かを Claude が決められるように。
    //   一覧はオンの間、裏で数秒ごとに読み直す。今の状態を作るときは Excel を呼ばない）。
    // ・Claude が範囲を指定して読む（excel.ps1 → パイプの excel-read）・書く（excel.ps1 -Write → パイプの excel-write）・COM の台本を動かす（excel.ps1 -Script → excel-script）。
    //   読むときは、ブックを付けなければ開いているブックが1冊のときだけそのブック、シートを付けなければそのブックのシートが1枚のときだけそのシート。
    //   書くときは、どちらも付けさせる（付けなければ断る。許可をもらったのと別のシートに書かないように）。
    // ・戻す仕組みは持たない（2026-11-25。利用者の判断。Claude は保存しないので、利用者は保存せずに閉じれば元に戻せる）。
    // COM を使うのは Office/ExcelBridge.cs だけ。
    public partial class MainWindow
    {
        /// <summary>
        /// AI に渡さないブックか。OneDrive・SharePoint などの https の場所は、目印のフォルダ（AiGuard）を確かめられないので渡さない側にする。
        /// </summary>
        private static bool IsGuardedBook(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.IndexOf("://", StringComparison.Ordinal) >= 0) return true;
            return Path.IsPathRooted(path) && AiGuard.IsGuarded(path);
        }

        private static bool SameExcelBook(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>今の状態の段にシートの名前を並べるのは、全部のブックのシートの合計がこれまで。超えたら、名前はファイルに書く。</summary>
        private const int ExcelSheetsInline = 30;

        /// <summary>
        /// シートの名前の一覧を書くファイルの頭（2026-11-25）。画面ごと。中身ごとに別の名前（sheets-画面-中身の印.txt）にし、上書きしない
        /// （前の頼みの今の状態が指すファイルを、あとの頼みで書き換えないため）。閉じるときにまとめて消す。
        /// </summary>
        private static string ExcelSheetsPrefix(string key)
        {
            return "sheets-" + key + "-";
        }

        /// <summary>名前の一覧をファイルに書き、そのパスを返す。中身が同じなら同じファイル。書けなければ null。</summary>
        private static string WriteExcelSheets(string content, string key)
        {
            try
            {
                string mark;
                using (var sha = System.Security.Cryptography.SHA1.Create())
                {
                    mark = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(content)).Take(6).Select(b => b.ToString("x2")));
                }
                var path = Path.Combine(AiFolder, ExcelSheetsPrefix(key) + mark + ".txt");
                if (File.Exists(path)) return path;
                SafeFile.WriteAllText(path, content);   // 一時ファイルから置き換える（途中のファイルを読ませない）
                return path;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>この受け持ち（key）が書いた名前の一覧のファイルを消す（閉じるとき）。</summary>
        private static void DeleteExcelSheets(string key)
        {
            try
            {
                if (!Directory.Exists(AiFolder)) return;
                foreach (var path in Directory.GetFiles(AiFolder, ExcelSheetsPrefix(key) + "*.txt")) File.Delete(path);
            }
            catch (Exception)
            {
                // 消せなくても閉じるのは止めない。次に起動したときに片付ける
            }
        }

        /// <summary>
        /// 今の状態に「Excel」の段を書く（COM がオンのときだけ。MainWindow.Com.cs の AppendComContext から）。Excel は呼ばず、裏で読んだ最後の一覧を使う。
        /// 開いているブック（AI に渡さない場所のブックは数だけ）とシートの名前、Excel で前に出ているブックとシート。シートが多ければ、名前はファイルに書いてそのパスを添える。
        /// </summary>
        private static void AppendExcelContext(StringBuilder text, string key)
        {
            var books = _lastExcelBooks;
            var problem = _excelListProblem;
            var age = _excelListedAt == DateTime.MinValue ? -1 : (int)Math.Max(0, (DateTime.Now - _excelListedAt).TotalSeconds);
            var when = age >= 0 ? "（" + age + " 秒前に読んだ一覧）" : string.Empty;
            if (books == null)
            {
                text.Append("Excel: 開いているブックの一覧をまだ読めていない").Append(problem != null ? "（" + Tsuzuri.Remote.MeshClient.Outside(problem) + "）" : string.Empty)
                    .Append("。ブックの名前は、利用者に尋ねるか、excel.ps1 を動かして返ったわけを見る\n");
                return;
            }
            var guarded = _excelGuarded;
            var shown = books.Where(book => !(book.Path != null && (book.Path.IndexOf("://", StringComparison.Ordinal) >= 0 || (guarded != null && guarded.Contains(book.Path))))).ToList();
            var hidden = books.Count - shown.Count;
            var failed = problem != null ? "。最後の読み直しは失敗した（" + Tsuzuri.Remote.MeshClient.Outside(problem) + "。この一覧は今と違うことがある）" : string.Empty;
            if (books.Count == 0)
            {
                text.Append("Excel: 開いているブックは無い（Excel が動いていないか、ブックを開いていない）").Append(when).Append(failed).Append('\n');
                return;
            }
            if (shown.Count == 0)
            {
                text.Append("Excel: 開いているブックは、どれも AI に渡さない場所のブック（").Append(hidden).Append(" 冊。名前も渡していない。扱えない。尋ねたり探したりしない）").Append(when).Append(failed).Append('\n');
                return;
            }

            var total = shown.Sum(book => book.Sheets.Count);
            string file = null;
            if (total > ExcelSheetsInline)
            {
                var list = new StringBuilder();
                foreach (var book in shown)
                {
                    list.Append("# ブック: ").Append(book.Path ?? book.Name).Append("（シート ").Append(book.Sheets.Count).Append(" 枚）\n");
                    foreach (var sheet in book.Sheets) list.Append(sheet).Append('\n');
                }
                file = WriteExcelSheets(list.ToString(), key);
            }

            text.Append("Excel: AI に渡せる開いているブックは ").Append(shown.Count).Append(" 冊").Append(when).Append(": ");
            var first = true;
            foreach (var book in shown)
            {
                if (!first) text.Append("、");
                first = false;
                text.Append("ブック「").Append(ExcelShown(book.Path ?? book.Name)).Append("」");
                var notes = new List<string>();
                if (book.Path == null) notes.Add("まだ保存していない新しいブック");
                if (book.Unsaved) notes.Add("保存していない変更がある");
                if (file != null) notes.Add("シート " + book.Sheets.Count + " 枚");
                else notes.Add("シート " + string.Join("・", book.Sheets.Select(sheet => "「" + ExcelShown(sheet) + "」")));
                text.Append("（").Append(string.Join("。", notes)).Append("）");
            }
            if (file != null) text.Append("。シートの名前は多いのでここに並べず、ファイル「").Append(file).Append("」に書いた");
            if (hidden > 0) text.Append("。ほかに AI に渡さない場所のブックが ").Append(hidden).Append(" 冊開いている（名前も渡していない。尋ねたり探したりしない）");
            var front = books.FirstOrDefault(book => book.Front);
            if (front == null) text.Append("。Excel で前に出ているブックは分からない");
            else if (!shown.Contains(front)) text.Append("。Excel で前に出ているのは、AI に渡さない場所のブック");
            else text.Append("。Excel で前に出ているのはブック「").Append(ExcelShown(front.Path ?? front.Name)).Append("」")
                     .Append(front.ActiveSheet != null ? "のシート「" + ExcelShown(front.ActiveSheet) + "」" : string.Empty);
            text.Append(failed).Append('\n');
        }

        /// <summary>
        /// 今の状態に書くブック・シートの名前（2026-12-10）。Claude がそのまま -Book・-Sheet に写すので、括弧などは替えない（替えると「見積 (1).xlsx」が読めなかった。レビュー）。
        /// 改行・制御文字は空白に、段の区切りに使う「」は『』に替える。替えた名前で頼まれても、ResolveExcelTarget が一覧の本当の名前に戻す。
        /// </summary>
        private static string ExcelShown(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            var shown = new StringBuilder(name.Length);
            foreach (var c in name) shown.Append(c == '「' ? '『' : c == '」' ? '』' : char.IsControl(c) ? ' ' : c);
            return shown.ToString();
        }

        /// <summary>
        /// 会話の名前（#1）から、Excel の作業ファイルの名前に付ける形（tab1）を作る（2026-11-25）。会話の名前はアプリの中で重ならないので、
        /// 会話ごと（窓をまたいでも）に別のファイルになる。会話が2つ以上あると、同じ名前のファイルを取り合い、別の会話の中身を書いてしまったため。
        /// </summary>
        private static string AiExcelFileSuffix(string name)
        {
            // 数字だけを使う（app.json から戻した名前に \ や .. が入っていても、AI の置き場所の外を指さないように）
            return "tab" + new string((name ?? string.Empty).Where(char.IsDigit).ToArray());
        }

        /// <summary>
        /// 今の状態に「Excel の作業ファイル」の段を書く（この会話が書く中身・台本を作るファイル。excel.ps1 は環境変数 TSUZURI_AI_NAME で同じ名前を選ぶ）。
        /// どの会話か分からなければ、書く・台本を動かすのはやめるよう書く。
        /// </summary>
        private static void AppendExcelFiles(StringBuilder text, AiTab tab)
        {
            if (tab == null || string.IsNullOrEmpty(tab.Name))
            {
                text.Append("Excel の作業ファイル: どの会話からの頼みか分からなかったので渡せていない（Excel に書く・台本を動かすのはやめ、利用者に伝える。読むのはよい）\n");
                return;
            }
            var suffix = AiExcelFileSuffix(tab.Name);
            text.Append("Excel の作業ファイル（この会話専用）: 書く中身は「").Append(Path.Combine(AiFolder, "excel-write-" + suffix + ".tsv"))
                .Append("」、台本は「").Append(Path.Combine(AiFolder, "excel-script-" + suffix + ".ps1")).Append("」\n");
        }

        /// <summary>
        /// 付けなかったブック・シートを埋める（Excel で前に出ているものは使わない）。決まらなければ、わけを返す。
        /// ブックを付けなければ、開いているブック（AI に渡さない場所のものを除く）が1冊のときだけそのブック。シートを付けなければ、そのブックのシートが1枚のときだけそのシート。
        /// instance は、一覧のブックに当たれば、そのときの Excel のプロセスの番号（保存していない新しいブックを、Excel を開き直したあとの同じ名前のブックと取り違えない）。
        /// </summary>
        private static string ResolveExcelTarget(ref string book, ref string sheet, out long instance)
        {
            instance = 0;
            var books = (_lastExcelBooks ?? new List<ExcelBridge.Book>()).Where(item => !IsGuardedBook(item.Path)).ToList();
            if (book.Length == 0)
            {
                if (books.Count != 1) return "どのブックかを -Book で付ける（今の状態の「Excel」の段のブックの名前。どのブックの話か分からなければ利用者に尋ねる）";
                book = books[0].Path ?? books[0].Name;
            }
            var given = book;
            var listed = books.Where(item => SameExcelBook(item.Path ?? item.Name, given) || SameExcelBook(item.Name, given)).ToList();
            if (listed.Count == 0)
            {
                // 今の状態に書いた形（ExcelShown）で付けられたら、一覧の本当の名前に戻す
                listed = books.Where(item => ExcelShown(item.Path ?? item.Name) == given || ExcelShown(item.Name) == given).ToList();
            }
            if (sheet.Length == 0)
            {
                if (listed.Count != 1 || listed[0].Sheets.Count != 1) return "どのシートかを -Sheet で付ける（今の状態の「Excel」の段のシートの名前）";
                sheet = listed[0].Sheets[0];
            }
            if (listed.Count == 1)
            {
                var named = sheet;
                if (!listed[0].Sheets.Any(item => string.Equals(item, named, StringComparison.OrdinalIgnoreCase)))
                {
                    var shown = listed[0].Sheets.Where(item => ExcelShown(item) == named).ToList();
                    if (shown.Count == 1) sheet = shown[0];
                }
                instance = listed[0].Instance;
                book = listed[0].Path ?? listed[0].Name;   // 名前だけで渡されても、一覧のフルパス（同じ名前の別のブックと取り違えない）
            }
            return null;
        }

        /// <summary>
        /// Claude が範囲を指定して読む（パイプの「excel-read→ブック→シート→範囲」。どれも Base64）。開いているブックのどのシートも読める。
        /// 付けなかったブック・シートは ResolveExcelTarget で埋める。範囲が空なら使っている範囲全体。
        /// 結果は AI の置き場所のファイルに書き、「ok→パス（説明）」を返す。読めなければ「error→わけ」。
        /// </summary>
        private static string ServeExcelRead(string request)
        {
            var parts = request.Split('\t');
            string book, sheet, range;
            try
            {
                book = parts.Length > 1 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])).Trim() : string.Empty;
                sheet = parts.Length > 2 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])).Trim() : string.Empty;
                range = parts.Length > 3 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[3])).Trim() : string.Empty;
            }
            catch (FormatException)
            {
                return "error\t頼みを読めなかった。";
            }

            long instance;
            var unresolved = ResolveExcelTarget(ref book, ref sheet, out instance);
            if (unresolved != null) return "error\t" + unresolved;

            string bookShown, sheetShown, problem;
            var grid = ExcelBridge.ReadRange(book, sheet, range, 10000, IsGuardedBook, out bookShown, out sheetShown, out problem);
            if (grid == null) return "error\t" + (problem ?? "Excel を読めなかった。");

            var output = new StringBuilder();
            output.Append("# ブック: ").Append(bookShown).Append('\n');
            output.Append("# シート: ").Append(sheetShown).Append('\n');
            output.Append("# 範囲: ").Append(grid.Address).Append("（").Append(grid.Rows).Append(" 行 × ").Append(grid.Columns).Append(" 列。中身のあるところだけ）\n");
            output.Append("# タブ区切り。1行目は列の名前、各行の頭は行の番号。式のセルは値のあとに「（式 =…）」。セルの中の改行は ↵、タブは →\n");
            if (grid.Rows > 0) output.Append(grid.ToTsv(string.Empty));
            if (grid.Truncated || grid.ColumnsTruncated)
                output.Append("# （多いので").Append(grid.Truncated ? "先頭の " + grid.Cells.Count + " 行" : string.Empty)
                    .Append(grid.Truncated && grid.ColumnsTruncated ? "・" : string.Empty)
                    .Append(grid.ColumnsTruncated ? "左の " + grid.ColumnsRead + " 列" : string.Empty)
                    .Append("だけ。続きは -Range で範囲を絞って読む）\n");

            var file = Path.Combine(AiFolder, "excel-read-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".tsv");   // 頼みごとに別の名前（会話が2つ以上あっても、別の会話の結果で上書きしない。2026-11-25）
            try
            {
                File.WriteAllText(file, output.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                return "error\t書き出せなかった: " + ex.Message;
            }
            return "ok\t" + file + "（ブック " + bookShown + "・シート " + sheetShown + "・範囲 " + grid.Address + "。" + grid.Rows + " 行 × " + grid.Columns + " 列"
                   + (grid.Truncated || grid.ColumnsTruncated ? "。多いので一部だけ（ファイルの最後の行に書いた）" : string.Empty) + "）";
        }

        /// <summary>
        /// シートの概要（パイプの「excel-overview→ブック→シート」。どれも Base64）: 値と式に加え、書式・結合・図形・グラフなどを1つのファイルに書き、
        /// 「ok→パス（説明）」を返す。付けなかったブック・シートは ResolveExcelTarget で埋める（読むときと同じ）。
        /// </summary>
        private static string ServeExcelOverview(string request)
        {
            var parts = request.Split('\t');
            string book, sheet;
            try
            {
                book = parts.Length > 1 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])).Trim() : string.Empty;
                sheet = parts.Length > 2 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])).Trim() : string.Empty;
            }
            catch (FormatException)
            {
                return "error\t頼みを読めなかった。";
            }

            long instance;
            var unresolved = ResolveExcelTarget(ref book, ref sheet, out instance);
            if (unresolved != null) return "error\t" + unresolved;

            string bookShown, sheetShown, problem;
            var mark = Guid.NewGuid().ToString("N").Substring(0, 12);   // 頼みごとに別の名前（会話が2つ以上あっても、別の会話の結果で上書きしない。2026-11-25）
            var text = ExcelBridge.Overview(book, sheet, IsGuardedBook, Path.Combine(AiFolder, "excel-overview-" + mark + ".png"), 45000, out bookShown, out sheetShown, out problem);
            if (text == null) return "error\t" + (problem ?? "Excel を読めなかった。");
            var file = Path.Combine(AiFolder, "excel-overview-" + mark + ".txt");
            try
            {
                File.WriteAllText(file, text, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                return "error\t書き出せなかった: " + ex.Message;
            }
            return "ok\t" + file + "（ブック " + bookShown + "・シート " + sheetShown + " の概要。シートの画像のパス・書式・結合・図形・グラフなどと、セルの値と式。長いことがあるので、Read で全部読み、「## 画像」に書いた画像も Read で見る）";
        }

        /// <summary>
        /// Claude が書く（パイプの「excel-write→ブック→シート→場所→中身」。どれも Base64）。開いているブックのどのシートにも書ける
        /// （書いてよいかは、Claude が書く前に利用者に尋ねる。AI に渡す文の指示）。ブックとシートは両方付けさせる（付けなければ断る。
        /// 許可をもらったあとに利用者が選び直しても、許可をもらったのと別のシートに書かないように）。
        /// 中身はタブ区切りで、1行が Excel の1行。書けたら「ok→説明」、書けなければ「error→わけ」。
        /// </summary>
        private static string ServeExcelWrite(string request, Action<string> status)
        {
            var parts = request.Split('\t');
            string book, sheet, at, content;
            try
            {
                book = parts.Length > 1 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])).Trim() : string.Empty;
                sheet = parts.Length > 2 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])).Trim() : string.Empty;
                at = parts.Length > 3 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[3])).Trim() : string.Empty;
                content = parts.Length > 4 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[4])) : string.Empty;
            }
            catch (FormatException)
            {
                return "error\t頼みを読めなかった。";
            }
            // 終わりの印（excel.ps1 が最後に付ける）が無ければ、途中で切れた頼み（送る途中で excel.ps1 が止められた）。途中までの中身を書かない
            if (parts.Length != 6 || parts[5] != ExcelRequestEnd)
                return "error\t頼みが途中で切れていた（終わりの印が無い）。何も書いていない";

            if (book.Length == 0 || sheet.Length == 0)
                return "error\t書くときは -Book と -Sheet を両方付ける（許可をもらうときに示したブックとシート）。何も書いていない";
            long instance;
            var unresolved = ResolveExcelTarget(ref book, ref sheet, out instance);
            if (unresolved != null) return "error\t" + unresolved + "。何も書いていない";
            if (IsGuardedBook(book)) return "error\tAI に渡さない場所のブックには書かない。何も書いていない";
            if (at.Length == 0) return "error\t書く場所（左上のセル。B3 の形）を -Range で付ける。何も書いていない";

            var lines = content.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').ToList();
            while (lines.Count > 0 && lines[lines.Count - 1].Length == 0) lines.RemoveAt(lines.Count - 1);   // 最後の改行・空行（知らないうちに下のセルを空にしない）
            var cells = lines.Select(line => line.Split('\t')).ToList();
            var width = cells.Count > 0 ? cells.Max(row => row.Length) : 0;
            var padded = cells.Sum(row => width - row.Length);   // 列の足りない行を空のセルで埋める数

            string problem;
            var written = ExcelBridge.Write(book, sheet, at, cells, instance, IsGuardedBook, 10000,
                late => AppDispatcher.BeginInvoke(new Action(() => NoteExcelWrite(late, true, status))), out problem);
            if (written == null) return "error\t" + (problem ?? "書けたかどうか分からない。excel.ps1 で読んで確かめる");

            var where = WhereOf(written);
            AppDispatcher.BeginInvoke(new Action(() => NoteExcelWrite(written, false, status)));
            if (written.Failed) return "error\t" + problem + "（" + where + "）";
            return "ok\t書いた: " + where + "（" + written.Rows + " 行 × " + written.Columns + " 列"
                   + (padded > 0 ? "。列の足りない行を、空のセルで埋めた（" + padded + " セル。そこにあった中身は消えた）" : string.Empty) + "）。"
                   + "保存はしていない（保存は利用者がする）。Excel の Ctrl+Z では戻らない";
        }

        private static string WhereOf(ExcelBridge.Written written)
        {
            return Path.GetFileName(written.Book) + " › " + written.Sheet + "!" + written.Address;
        }

        /// <summary>書いたことを知らせ、一覧の「※」（保存していない変更）を付け直す（画面のスレッドで）。late は、時間切れのあと Excel が遅れて応えて書けた分。</summary>
        private static void NoteExcelWrite(ExcelBridge.Written written, bool late, Action<string> status)
        {
            var where = WhereOf(written);
            if (late)
                status(written.Failed
                    ? "Excel が遅れて応えましたが、Claude が頼んでいた分を書く途中で失敗しました: " + where + "（途中まで書けているかもしれません。Claude には「応答しない」と返していました）"
                    : "Excel が遅れて応え、Claude が頼んでいた分を書きました: " + where + "（Claude には「応答しない」と返していました。保存はしていません）");
            else
                status(written.Failed
                    ? "Claude が Excel に書こうとして失敗しました: " + where + "（途中まで書けているかもしれません）"
                    : "Claude が Excel に書きました: " + where + "（保存はしていません）");
            RefreshExcelList();
        }

        // ---------------------------------------------------------------
        // Claude の COM の台本（excel.ps1 -Script。2026-11-25。利用者の判断）
        //
        // Claude が Excel の COM を使う PowerShell の台本を書き、Tsuzuri が中身を確かめてから、別の PowerShell のプロセスで動かす。
        // 保存・閉じる・Excel を終える呼び出しを含む台本は動かさない（保存は利用者がする。保存しなければ、閉じるときに保存せずに閉じて元に戻せるため。
        // 閉じると、利用者の保存していない作業まで消えるため）。中身の確かめは語で見るだけなので、書き方を変えれば抜けられる（誤って保存するのを防ぐためのもの）。
        // 別のプロセスで動かすのは、COM の参照を持ち続けないため（プロセスが終われば全部手放される）と、止まっても Tsuzuri を巻き込まないため。
        // 動かしている間は、Excel を呼ぶほかの処理（一覧・読む・書く）を待たせる（ExcelBridge.RunExclusive）。
        // ---------------------------------------------------------------

        /// <summary>
        /// 台本に含んではいけない語（大文字・小文字を区別しない。語の一部でも）。保存（save を含む語。Saved・AutoSave も）・閉じる・Excel を終える・
        /// ブックを読み込み直す（保存していない変更が消える）・プロセスを止める・キーを送る（Ctrl+S を送れば保存になる）。
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex ExcelForbidden = new System.Text.RegularExpressions.Regex(
            // DisplayAlerts・.Open…・.Run・ExecuteExcel4Macro（2026-11-25。利用者の判断）: 確かめを消して保存していない変更を捨てる・開いているブックを開き直す・
            // ブックやファイルを開く・マクロを動かすのを、台本でさせない（AI に渡さない場所のブックを開いて読む道にもなるため）
            @"save|\bclose\b|\bquit\b|changefileaccess|stop-process|taskkill|sendkeys|\bkill\b|displayalerts|\.open|\.run\b|\.runautomacros|executeexcel4macro"
            // 開く・動かすほかの道（パスを渡した Workbooks.Add・FollowHyperlink・Invoke-Item・Start-Process）と、メソッドの名前を文字や変数にした呼び出し（.'Open'(…)・.$m(…)）
            + @"|workbooks\s*\.\s*add\s*\(\s*[^)\s]|followhyperlink|invoke-item|start-process|\.\s*['""]\s*\w+\s*['""]\s*\(|\.\s*\$\w+\s*\(",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>台本の出力として返す字数の上限。</summary>
        private const int ExcelScriptOutput = 20000;

        /// <summary>台本を待つ秒の上限（Claude の Bash ツールの上限 600 秒より、Gate を待つ分・止める分だけ短く）。</summary>
        private const int ExcelScriptMaxSeconds = 540;

        /// <summary>包みが「Excel が動いていない」ときに使う終わりの番号（台本自身の exit と取り違えにくい番号）。</summary>
        private const int ExcelNotRunningExit = 87;

        /// <summary>包みが「台本が決まりの外の書き方をしている（excel-guard.ps1 が断った）」ときに使う終わりの番号。</summary>
        private const int ExcelRefusedExit = 86;

        /// <summary>excel.ps1 が書く・台本の頼みの最後に付ける終わりの印（送る途中で切れた頼みを、そろった頼みと取り違えないため。サーバーは改行が来なくても切れ目までを1行として読む）。</summary>
        private const string ExcelRequestEnd = "end";

        /// <summary>
        /// 台本の書き方の確かめ（2026-11-26。利用者の判断）。台本は利用者の権限で囲いの外で動くので、語で見るだけでは足りない（'Sa'+'ve'・[IO.File]::Delete・&amp; cmd など）。
        /// PowerShell の構文解析で、許した形（変数・制御文・$excel からたどる COM・決まった名前のメソッド・一部のコマンドと型）だけを通す。中身は Ai/excel-guard.ps1（Tsuzuri と AiLink で同じファイル）。
        /// </summary>
        private static readonly string ExcelGuardFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ai", "excel-guard.ps1");

        /// <summary>
        /// パイプの「excel-script→台本→待つ秒」（どれも Base64）。答えは「ok→出力」「error→わけ」で、どちらも Base64（台本の出力は何行にもなるため）。
        /// </summary>
        private static string ServeExcelScript(string request, Action<string> status)
        {
            var parts = request.Split('\t');
            string script;
            var seconds = 60;
            try
            {
                script = parts.Length > 1 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])) : string.Empty;
                int asked;
                if (parts.Length > 2 && int.TryParse(Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])), out asked) && asked > 0)
                    seconds = Math.Min(asked, ExcelScriptMaxSeconds);
            }
            catch (FormatException)
            {
                return ExcelScriptAnswer(false, "頼みを読めなかった。何もしていない");
            }
            // 終わりの印が無ければ、途中で切れた頼み。途中までの台本を動かさない
            if (parts.Length != 4 || parts[3] != ExcelRequestEnd) return ExcelScriptAnswer(false, "頼みが途中で切れていた（終わりの印が無い）。何もしていない");
            if (script.Trim().Length == 0) return ExcelScriptAnswer(false, "台本が空。何もしていない");

            var forbidden = ExcelForbidden.Match(script);
            if (forbidden.Success)
                return ExcelScriptAnswer(false, "保存・閉じる・Excel を終える・読み込み直す・プロセスを止める・キーを送る・確かめを消す・開く・マクロを動かす呼び出しを含む台本は動かさない（「" + forbidden.Value + "」を含んでいる。"
                                                + "save を含む語（Saved・AutoSave・Unsaved なども）・Close・Quit・ChangeFileAccess・Stop-Process・taskkill・SendKeys・Kill・DisplayAlerts・"
                                                + ".Open で始まる呼び出し（Workbooks.Open・OpenText など）・.Run・RunAutoMacros・ExecuteExcel4Macro・パスを渡した Workbooks.Add・FollowHyperlink・Invoke-Item・Start-Process の語と、"
                                                + "メソッドの名前を文字や変数にした呼び出し（.'Open'(…)・.$m(…)）は、"
                                                + "コメントや文字・名前の一部でも使えない）。保存とブックを閉じるのは利用者がする。セルに書く文字にこれらの語が入るなら、excel.ps1 -Write で書く。何もしていない");
            // AI に渡さない場所に触れる台本は動かさない（台本は Claude のツールのフックを通らないので、Bash のコマンドと同じ確かめをここでする）
            var guard = AiGuard.Check("Bash", AiFolder, new[] { new KeyValuePair<string, string>("command", script) });
            if (guard != null) return ExcelScriptAnswer(false, guard + "何もしていない");

            bool started;
            string answer = null;
            // 台本のファイルは、Excel への頼みを1つずつ流す中で、頼みごとに別の名前で置く（同時に来た頼みで中身が入れ替わらないように）
            var waited = ExcelBridge.RunExclusive(() => answer = RunExcelScript(script, seconds), 10000, out started);
            if (!started) return ExcelScriptAnswer(false, waited);
            var failed = answer.StartsWith("error\t", StringComparison.Ordinal);
            AppDispatcher.BeginInvoke(new Action(() =>
            {
                status(failed ? "Claude の Excel の台本が、エラーか時間切れで止まりました（途中まで操作されているかもしれません。保存はしていません）"
                              : "Claude が Excel の台本を動かしました（保存はしていません）");
                RefreshExcelList();   // 「※」（保存していない変更）を付け直す
            }));
            return answer;
        }

        private static string ExcelScriptAnswer(bool ok, string message)
        {
            return (ok ? "ok\t" : "error\t") + Convert.ToBase64String(Encoding.UTF8.GetBytes(message));
        }

        /// <summary>台本を別の PowerShell のプロセスで動かし、出力を返す。時間を過ぎたら止める。置いたファイルは終わったら消す。</summary>
        private static string RunExcelScript(string script, int seconds)
        {
            var id = Guid.NewGuid().ToString("N");
            var wrapper = Path.Combine(AiFolder, "excel-script-run-" + id + ".ps1");
            try
            {
                // 書き方の確かめは包みの中に写す（置いたファイルを読み込まない）。台本の文字も包みに埋め、確かめたその文字をそのまま動かす（確かめたあとに差し替えられないように）
                var guard = File.ReadAllText(ExcelGuardFile, Encoding.UTF8);
                // PowerShell 5.1 は BOM の無い台本を ANSI の文字コードで読むので、BOM を付けて書く（日本語のシート名・文字を化けさせない）
                File.WriteAllText(wrapper,
                    "$ErrorActionPreference = 'Stop'\r\n"
                    + "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\r\n"
                    + guard + "\r\n"
                    // 台本の文字は包みの中に埋める（ファイルから読み直すと、C# で確かめたあとに差し替えられる）
                    + "$__text = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('" + Convert.ToBase64String(Encoding.UTF8.GetBytes(script)) + "'))\r\n"
                    + "$__problem = Test-ExcelScript $__text\r\n"
                    + "if ($__problem) { [Console]::Error.WriteLine($__problem); exit " + ExcelRefusedExit + " }\r\n"
                    + "try { $excel = [Runtime.InteropServices.Marshal]::GetActiveObject('Excel.Application') } catch { [Console]::Error.WriteLine('Excel is not running'); exit " + ExcelNotRunningExit + " }\r\n"
                    + "Remove-Item -Path Function:\\Test-ExcelScript\r\n"
                    + ". ([ScriptBlock]::Create($__text))\r\n",
                    new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                TryDelete(wrapper);
                return ExcelScriptAnswer(false, "台本を置けなかった: " + ex.Message + "。何もしていない");
            }

            var output = new StringBuilder();
            var gate = new object();
            var outputDone = new System.Threading.ManualResetEvent(false);
            var errorDone = new System.Threading.ManualResetEvent(false);
            System.Diagnostics.Process process = null;
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + wrapper + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                process = new System.Diagnostics.Process { StartInfo = info };
                process.OutputDataReceived += (sender, e) => Collect(e.Data, output, gate, outputDone);
                process.ErrorDataReceived += (sender, e) => Collect(e.Data, output, gate, errorDone);
                process.Start();
                // Tsuzuri が終わると一緒に終わるようにする（閉じたり落ちたりしたあとも、Excel をつかんだまま動き続けないように。2026-11-25）
                Tsuzuri.Views.PseudoConsole.AssignToAppJob(process.Handle);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                if (!process.WaitForExit(seconds * 1000))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                    }
                    process.WaitForExit(5000);
                    return ExcelScriptAnswer(false, "台本が " + seconds + " 秒で終わらなかったので止めた（Excel が応えない・台本が重いなど）。途中まで操作されているかもしれないので、読んで確かめる。"
                                                    + "長くかかる台本なら -Timeout で秒を延ばす（" + ExcelScriptMaxSeconds + " まで）。出力:\n" + Clipped(output, gate));
                }
                // 出力を読み終えるまで待つ。台本がほかのプログラムを起こして出力をつないだままだと終わりが来ないので、数秒で打ち切る
                System.Threading.WaitHandle.WaitAll(new System.Threading.WaitHandle[] { outputDone, errorDone }, 5000);
                var text = Clipped(output, gate);
                if (process.ExitCode == ExcelNotRunningExit) return ExcelScriptAnswer(false, "Excel が動いていない。何もしていない");
                if (process.ExitCode == ExcelRefusedExit)
                    return ExcelScriptAnswer(false, "台本を動かさなかった（台本で使えない書き方: " + text + "）。何もしていない。"
                                                    + "台本で使える形は、Excel の決まりのファイル（基本の指示の「決まりのファイル」）の「COM の台本」の段のとおり（決まった Excel のメンバーと決まったコマンド・型だけ。コレクションは変数に入れない。"
                                                    + "台本の中で作る表はハッシュ表にして $h['名前'] で読む）。返ったわけを見て、使える形で書き直す。使える形で書けない操作なら、利用者に伝える");
                if (process.ExitCode != 0)
                    return ExcelScriptAnswer(false, "台本がエラーで止まった（終わりの番号 " + process.ExitCode + "）。止まるまでの操作は Excel に残っているので、読んで確かめる。出力:\n" + text);
                return ExcelScriptAnswer(true, text.Length == 0 ? "台本が終わった（出力なし）。保存はしていない" : text);
            }
            catch (Exception ex)
            {
                return ExcelScriptAnswer(false, "台本を動かせなかった: " + ex.Message);
            }
            finally
            {
                if (process != null)
                {
                    // 起動したあとの途中で例外が出ても、台本を動かしたままにしない（Gate を返したあとも Excel を操作し続けないように。2026-11-26 のレビュー）
                    try
                    {
                        if (!process.HasExited) process.Kill();
                    }
                    catch (Exception)
                    {
                    }
                    process.Dispose();
                }
                outputDone.Dispose();
                errorDone.Dispose();
                TryDelete(wrapper);
            }
        }

        private static void Collect(string line, StringBuilder output, object gate, System.Threading.ManualResetEvent done)
        {
            if (line == null)
            {
                try
                {
                    done.Set();
                }
                catch (ObjectDisposedException)
                {
                }
                return;
            }
            lock (gate)
            {
                if (output.Length <= ExcelScriptOutput) output.Append(line).Append('\n');
            }
        }

        private static void TryDelete(string file)
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception)
            {
            }
        }

        private static string Clipped(StringBuilder output, object gate)
        {
            lock (gate)
            {
                var text = output.ToString().TrimEnd('\n');
                return text.Length <= ExcelScriptOutput ? text : text.Substring(0, ExcelScriptOutput) + "\n…（長いので切った）";
            }
        }

        // ---------------------------------------------------------------
        // 開いているブックの一覧（2026-12-10 から、COM がオンの間だけ裏で読む。今の状態の「Excel」の段に書く。
        // 前は COM のエクスプローラの Excel の一覧に出し、選んだシートを渡していた。2026-12-10。利用者の判断で画面をやめた）
        // ---------------------------------------------------------------

        /// <summary>自前のメーラー（2026-11-28。SPEC 23章。2026-11-29 からつまみ（2026-12-07 から上から2つ目）。MainWindow.MailHost.cs）。初めて出したときに作る。</summary>
        private static Tsuzuri.Mail.MailLink Mail;   // アプリに1つ（2026-12-04 から独立したウィンドウ）

        private static bool _excelListing;
        private static bool _excelListPending;

        private static System.Windows.Threading.DispatcherTimer _excelListSoon;

        /// <summary>少し待ってから一覧を読み直す（AI がツールを使うたびに読み直すと、AI の Excel の読み書きと取り合うため。続けて来た分は 1 回にまとめる）。</summary>
        private static void RefreshExcelListSoon()
        {
            if (_excelListSoon == null)
            {
                _excelListSoon = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                _excelListSoon.Tick += delegate
                {
                    _excelListSoon.Stop();
                    RefreshExcelList();
                };
            }
            _excelListSoon.Stop();
            _excelListSoon.Start();
        }

        /// <summary>一覧を読み直す（裏で。COM がオフなら何もしない）。</summary>
        private static void RefreshExcelList()
        {
            if (!ComOn) return;
            if (_excelListing)
            {
                _excelListPending = true;
                return;
            }

            _excelListing = true;
            _excelListPending = false;
            string listProblem = null;
            HashSet<string> guarded = null;
            Task.Run(() =>
            {
                var found = ExcelBridge.ListBooks(5000, out listProblem);
                // AI に渡さない場所かは、ここ（裏）で決めておく（つながらない共有フォルダで、画面を止めないように）
                if (found != null)
                    guarded = new HashSet<string>(found.Where(book => book.Path != null && IsGuardedBook(book.Path)).Select(book => book.Path), StringComparer.OrdinalIgnoreCase);
                return found;
            }).ContinueWith(task =>
            {
                _excelListing = false;
                if (_excelListPending)
                {
                    RefreshExcelList();
                    return;
                }
                // 読んでいる途中で COM をオフにしたなら、読めた一覧を書き戻さない（次にオンにしたとき、オフの前の一覧を渡さない。2026-12-10 のレビュー）
                if (!ComOn) return;
                var books = task.IsFaulted ? null : task.Result;
                if (books != null)
                {
                    _lastExcelBooks = books;
                    _excelGuarded = guarded;
                    _excelListedAt = DateTime.Now;
                }
                _excelListProblem = task.IsFaulted ? task.Exception.GetBaseException().Message : listProblem;
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>最後に読めた一覧（COM をオフにすると消す）。</summary>
        private static volatile List<ExcelBridge.Book> _lastExcelBooks;

        /// <summary>最後に一覧を読めた時刻（今の状態に「何秒前に読んだ一覧か」を書く）。</summary>
        private static DateTime _excelListedAt = DateTime.MinValue;

        /// <summary>最後に一覧を読めなかったわけ（読めたら null）。</summary>
        private static string _excelListProblem;

        /// <summary>最後に読めた一覧のうち、AI に渡さない場所のブック（フルパス）。</summary>
        private static HashSet<string> _excelGuarded;

        /// <summary>COM をオフにしたときに、覚えている一覧を捨てる（次にオンにしたとき、古い一覧を渡さない）。</summary>
        private static void ForgetExcelList()
        {
            _lastExcelBooks = null;
            _excelGuarded = null;
            _excelListProblem = null;
            _excelListedAt = DateTime.MinValue;
        }
    }
}
