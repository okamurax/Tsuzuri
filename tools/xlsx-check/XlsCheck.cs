using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NPOI.HSSF.UserModel;
using NPOI.HSSF.Util;
using NPOI.SS.UserModel;
using NPOI.SS.Util;
using Tsuzuri.Office;

// 古い形の Excel のファイル（.xls。Tsuzuri/Office/XlsFile.cs。2026-12-17）の確かめ。
// ・別の人が作った部品（NPOI）に .xls を書かせて、本体の読む部品で読む（書く側と読む側が同じ思い違いをしないように）
// ・入れ物（OLE の複合ファイル）と記録を手で組んで、NPOI では作りにくい場面（暗号・BIFF5・入れ子のグラフ・まとめた記録）を読ませる
// ・でたらめに壊したもの・途中で切れたものを読ませて、XlsxProblem のほかの例外が出ないのを見る
internal static class XlsCheck
{
    private static Action<string, bool, string> _check;

    private static void Check(string name, bool ok, string detail = null)
    {
        _check(name, ok, detail);
    }

    private static void Same(string name, string expected, string actual)
    {
        Check(name, expected == actual, "期待「" + expected + "」・実際「" + actual + "」");
    }

    public static void Run(Action<string, bool, string> check)
    {
        _check = check;
        // 手元の本物の .xls を読ませて中身を出す（試験には数えない）: TSUZURI_XLS_SAMPLE=ファイル bash tools/xlsx-check.sh
        var sample = Environment.GetEnvironmentVariable("TSUZURI_XLS_SAMPLE");
        if (!string.IsNullOrEmpty(sample)) Dump(sample);
        Written();
        ManyStrings();
        HandBuilt();
        Broken();
    }

    private static void Dump(string path)
    {
        try
        {
            var book = XlsxFile.Open(path);
            Console.WriteLine("数字の幅 " + book.DigitWidth + "・書式 " + book.Styles.Count + " 個・シート " + string.Join("|", book.Sheets.Select(each => each.Name + (each.Hidden ? "（隠し）" : string.Empty))));
            for (var index = 0; index < book.Sheets.Count; index++)
            {
                var sheet = book.Sheet(index);
                Console.WriteLine("== " + sheet.Name + ": " + sheet.Rows + "×" + sheet.Columns + "・結合 " + string.Join(" ", sheet.Merges.Select(each => each.Row + ":" + each.Column + "-" + each.LastRow + ":" + each.LastColumn))
                                  + "・標準の幅 " + sheet.DefaultWidth + "・標準の高さ " + sheet.DefaultHeight + "・枠線 " + sheet.GridLines
                                  + "・幅 " + string.Join(" ", sheet.Widths.Take(8).Select(each => each.Key + "=" + each.Value)) + "・高さ " + string.Join(" ", sheet.Heights.Take(8).Select(each => each.Key + "=" + each.Value)));
                foreach (var row in sheet.Cells.Keys.OrderBy(each => each).Take(12).Concat(sheet.Cells.Keys.OrderBy(each => each).Skip(Math.Max(12, sheet.Cells.Count - 3))))
                {
                    var cells = sheet.Cells[row];
                    var line = new StringBuilder("  " + (row + 1) + ":");
                    for (var i = 0; i < cells.Columns.Length && i < 10; i++)
                    {
                        var style = book.StyleOf(cells.Styles[i]);
                        var text = cells.Texts[i].Length > 40 ? cells.Texts[i].Substring(0, 40) + "…（" + cells.Texts[i].Length + " 字）" : cells.Texts[i];
                        line.Append(" [" + XlsxFile.ColumnName(cells.Columns[i]) + "「" + text + "」" + (style.Bold ? " 太" : string.Empty) + (style.Fill != null ? " 塗" + style.Fill : string.Empty)
                                    + (style.Align != 'g' ? " 寄" + style.Align : string.Empty) + (style.Border.Any(each => each != null) ? " 線" + string.Join(",", style.Border.Select(each => each ?? "-")) : string.Empty)
                                    + " " + style.Size + "pt]");
                    }
                    Console.WriteLine(line);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("読めなかった: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static byte[] Bytes(HSSFWorkbook workbook)
    {
        using (var stream = new MemoryStream())
        {
            workbook.Write(stream);
            return stream.ToArray();
        }
    }

    /// <summary>NPOI に書かせたブック（字・数・日付・式・書式・結合・幅と高さ・隠したシート）。</summary>
    private static byte[] Sample()
    {
        var workbook = new HSSFWorkbook();
        var sheet = workbook.CreateSheet("売上");
        var format = workbook.CreateDataFormat();

        var headFont = workbook.CreateFont();
        headFont.IsBold = true;
        headFont.IsItalic = true;
        headFont.FontHeightInPoints = 14;
        headFont.Color = HSSFColor.Red.Index;
        var head = workbook.CreateCellStyle();
        head.SetFont(headFont);
        head.FillForegroundColor = HSSFColor.Yellow.Index;
        head.FillPattern = FillPattern.SolidForeground;
        head.BorderLeft = BorderStyle.Thin;
        head.BorderTop = BorderStyle.Medium;
        head.BorderRight = BorderStyle.Thin;
        head.BorderBottom = BorderStyle.Thick;
        head.BottomBorderColor = HSSFColor.Blue.Index;
        head.Alignment = HorizontalAlignment.Center;
        head.VerticalAlignment = VerticalAlignment.Center;
        head.WrapText = true;

        var money = workbook.CreateCellStyle();
        money.DataFormat = format.GetFormat("#,##0");
        var day = workbook.CreateCellStyle();
        day.DataFormat = format.GetFormat("yyyy/m/d");
        var right = workbook.CreateCellStyle();
        right.Alignment = HorizontalAlignment.Right;
        right.VerticalAlignment = VerticalAlignment.Top;
        var boxed = workbook.CreateCellStyle();   // 字の無いセルの罫線
        boxed.BorderBottom = BorderStyle.Thin;

        var row = sheet.CreateRow(0);
        var a1 = row.CreateCell(0);
        a1.SetCellValue("品名");
        a1.CellStyle = head;
        var b1 = row.CreateCell(1);
        b1.SetCellValue(1234567.8);
        b1.CellStyle = money;
        var c1 = row.CreateCell(2);
        c1.SetCellValue(45678);
        c1.CellStyle = day;
        row.CreateCell(3).SetCellFormula("B1*2");
        row.CreateCell(4).SetCellValue(true);
        row.CreateCell(5).SetCellFormula("\"a\"&\"b\"");
        row.CreateCell(6).SetCellFormula("1/0");
        row.CreateCell(7).SetCellValue(0.5);
        row.CreateCell(8).SetCellValue(42);

        var row2 = sheet.CreateRow(1);
        row2.HeightInPoints = 30;
        var a2 = row2.CreateCell(0);
        a2.SetCellValue("日本語と ABC");
        a2.CellStyle = right;
        row2.CreateCell(1).SetCellValue("plain ascii");
        var c2 = row2.CreateCell(2);
        c2.SetCellType(CellType.Blank);
        c2.CellStyle = boxed;

        var row3 = sheet.CreateRow(2);
        row3.CreateCell(0).SetCellValue("結合");
        sheet.AddMergedRegion(new CellRangeAddress(2, 3, 0, 2));
        sheet.SetColumnWidth(1, 20 * 256);
        sheet.SetColumnHidden(5, true);

        var hidden = workbook.CreateSheet("隠し");
        hidden.CreateRow(9).CreateCell(3).SetCellValue("遠く");
        hidden.DisplayGridlines = false;
        workbook.SetSheetHidden(1, SheetState.Hidden);

        workbook.CreateSheet("空");
        HSSFFormulaEvaluator.EvaluateAllFormulaCells(workbook);
        return Bytes(workbook);
    }

    private static void Written()
    {
        var bytes = Sample();
        Check("xls: OLE の形と見分ける", XlsFile.IsCompound(bytes));
        XlsxBook book;
        try
        {
            book = XlsxFile.Open(bytes);
        }
        catch (Exception ex)
        {
            Check("xls: NPOI の書いたブックを読める", false, ex.GetType().Name + " " + ex.Message);
            return;
        }
        Same("xls: シートの名前", "売上|隠し|空", string.Join("|", book.Sheets.Select(each => each.Name)));
        Check("xls: 隠したシート", !book.Sheets[0].Hidden && book.Sheets[1].Hidden);
        var sheet = book.Sheet(0);
        Same("xls: 字（日本語）", "品名", sheet.TextAt(0, 0));
        Same("xls: 数と表示の形", "1,234,568", sheet.TextAt(0, 1));
        Same("xls: 日付", "2025/1/21", sheet.TextAt(0, 2));
        Same("xls: 式の答え（数）", "2469135.6", sheet.TextAt(0, 3));
        Same("xls: 真偽", "TRUE", sheet.TextAt(0, 4));
        Same("xls: 式の答え（文字）", "ab", sheet.TextAt(0, 5));
        Same("xls: 式の答え（エラー）", "#DIV/0!", sheet.TextAt(0, 6));
        Same("xls: 小数", "0.5", sheet.TextAt(0, 7));
        Same("xls: 整数", "42", sheet.TextAt(0, 8));
        Same("xls: 字（全角と半角）", "日本語と ABC", sheet.TextAt(1, 0));
        Same("xls: 字（半角だけ）", "plain ascii", sheet.TextAt(1, 1));
        Same("xls: 結合の左上の字", "結合", sheet.TextAt(2, 0));

        var cells = sheet.Cells[0];
        var head = book.StyleOf(cells.Styles[cells.Find(0)]);
        Check("xls: 太字・斜体・大きさ", head.Bold && head.Italic && head.Size == 14, head.Bold + " " + head.Italic + " " + head.Size);
        Same("xls: 字の色", "#FF0000", head.Color);
        Same("xls: 塗り", "#FFFF00", head.Fill);
        Check("xls: 寄せと折り返し", head.Align == 'c' && head.VAlign == 'c' && head.Wrap, head.Align + " " + head.VAlign + " " + head.Wrap);
        Check("xls: 罫線（左・上・右・下）がある", head.Border.All(each => each != null), string.Join(",", head.Border.Select(each => each ?? "無")));
        Check("xls: 罫線の太さ（上は中・下は太い・左右は細い）", !head.Thick[0] && head.Thick[1] && !head.Thick[2] && head.Thick[3], string.Join(",", head.Thick));
        Same("xls: 罫線の色（下は青）", "#0000FF", head.Border[3]);
        Check("xls: 数は数と分かる・字は違う", cells.Numeric[cells.Find(1)] && !cells.Numeric[cells.Find(0)]);
        var plain = book.StyleOf(cells.Styles[cells.Find(8)]);
        Check("xls: 何も決めていないセルは、塗りも罫線も無く、下寄せ", plain.Fill == null && plain.Border.All(each => each == null) && plain.Align == 'g' && plain.VAlign == 'b' && !plain.Bold,
            plain.Fill + " " + plain.Align + " " + plain.VAlign);

        var second = sheet.Cells[1];
        var right = book.StyleOf(second.Styles[second.Find(0)]);
        Check("xls: 右寄せ・上寄せ", right.Align == 'r' && right.VAlign == 't', right.Align + " " + right.VAlign);
        Check("xls: 字の無いセルの罫線も残る", second.Find(2) >= 0 && book.StyleOf(second.Styles[second.Find(2)]).Border[3] != null);

        Check("xls: 結合", sheet.Merges.Count == 1 && sheet.Merges[0].Row == 2 && sheet.Merges[0].LastRow == 3 && sheet.Merges[0].Column == 0 && sheet.Merges[0].LastColumn == 2);
        Check("xls: 列の幅（20 字）", sheet.WidthOf(1) == Math.Round(20 * book.DigitWidth), sheet.WidthOf(1) + " / 数字の幅 " + book.DigitWidth);
        Check("xls: 隠した列は幅 0", sheet.WidthOf(5) == 0, sheet.WidthOf(5).ToString());
        Check("xls: 幅を決めていない列は標準", sheet.WidthOf(3) == sheet.DefaultWidth && sheet.DefaultWidth > 20, sheet.DefaultWidth.ToString());
        Check("xls: 行の高さ（30 ポイント）", sheet.HeightOf(1) == 40, sheet.HeightOf(1).ToString());
        Check("xls: 中身のある範囲", sheet.Rows == 4 && sheet.Columns == 9, sheet.Rows + "×" + sheet.Columns);
        Check("xls: 枠線（出す）", sheet.GridLines);

        var far = book.Sheet(1);
        Same("xls: 2 枚目の離れたセル", "遠く", far.TextAt(9, 3));
        Check("xls: 枠線（出さない）", !far.GridLines);
        Check("xls: 2 枚目の範囲", far.Rows == 10 && far.Columns == 4, far.Rows + "×" + far.Columns);
        var empty = book.Sheet(2);
        Check("xls: 空のシート", empty.Rows == 0 && empty.Cells.Count == 0);
        Check("xls: 式の字は読まない（数式バーには値）", sheet.FormulaAt(0, 3) == null);
    }

    /// <summary>共有の文字の表が、記録の境（8224 バイト）を何度もまたぐ。半角だけの字と全角の混じる字を交ぜる。</summary>
    private static void ManyStrings()
    {
        var workbook = new HSSFWorkbook();
        var sheet = workbook.CreateSheet("字");
        var expected = new List<string>();
        var random = new Random(7);
        for (var i = 0; i < 3000; i++)
        {
            var text = new StringBuilder();
            var wide = i % 3 != 0;
            var length = 1 + random.Next(120);
            for (var k = 0; k < length; k++) text.Append(wide && k % 2 == 0 ? (char)('あ' + random.Next(80)) : (char)('a' + random.Next(26)));
            text.Append('#').Append(i);
            expected.Add(text.ToString());
            sheet.CreateRow(i).CreateCell(0).SetCellValue(text.ToString());
        }
        // 飾り（文字ごとのフォント）の付いた字も、字だけを読む
        var rich = new HSSFRichTextString("飾りの付いた字 rich");
        var font = workbook.CreateFont();
        font.IsBold = true;
        rich.ApplyFont(0, 3, font);
        sheet.GetRow(0).CreateCell(1).SetCellValue(rich);
        sheet.GetRow(2999).CreateCell(1).SetCellValue("最後");

        try
        {
            var read = XlsxFile.Open(Bytes(workbook)).Sheet(0);
            var wrong = 0;
            string firstWrong = null;
            for (var i = 0; i < expected.Count; i++)
            {
                if (read.TextAt(i, 0) == expected[i]) continue;
                wrong++;
                if (firstWrong == null) firstWrong = i + " 行目: 期待「" + expected[i] + "」・実際「" + read.TextAt(i, 0) + "」";
            }
            Check("xls: 3000 個の字が、記録の境をまたいでも合う", wrong == 0, wrong + " 個違う。" + firstWrong);
            Same("xls: 飾りの付いた字", "飾りの付いた字 rich", read.TextAt(0, 1));
            Same("xls: 飾りの付いた字のあとの字もずれない", "最後", read.TextAt(2999, 1));
        }
        catch (Exception ex)
        {
            Check("xls: 3000 個の字のブックを読める", false, ex.GetType().Name + " " + ex.Message);
        }
    }

    // ---- 手で組む（入れ物と記録）

    private static byte[] Record(int id, params byte[] body)
    {
        var made = new byte[4 + body.Length];
        made[0] = (byte)id;
        made[1] = (byte)(id >> 8);
        made[2] = (byte)body.Length;
        made[3] = (byte)(body.Length >> 8);
        Buffer.BlockCopy(body, 0, made, 4, body.Length);
        return made;
    }

    private static byte[] Join(params byte[][] parts)
    {
        return parts.SelectMany(each => each).ToArray();
    }

    private static byte[] W(params int[] values)
    {
        return values.SelectMany(value => new[] { (byte)value, (byte)(value >> 8) }).ToArray();
    }

    private static byte[] D(uint value)
    {
        return BitConverter.GetBytes(value);
    }

    /// <summary>流れ 1 つ（name）だけの OLE の複合ファイル（512 バイトのセクタ。流れは 4096 バイト以上に伸ばして、ふつうの鎖に置く）。</summary>
    private static byte[] Compound(string name, byte[] stream)
    {
        var size = Math.Max(4096, (stream.Length + 511) / 512 * 512);
        var padded = new byte[size];
        Buffer.BlockCopy(stream, 0, padded, 0, stream.Length);
        var count = size / 512;
        var file = new byte[512 * (3 + count)];
        var writer = new BinaryWriter(new MemoryStream(file));
        writer.Write(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });
        writer.Write(new byte[16]);
        writer.Write((ushort)0x3E);
        writer.Write((ushort)3);
        writer.Write((ushort)0xFFFE);
        writer.Write((ushort)9);
        writer.Write((ushort)6);
        writer.Write(new byte[6]);
        writer.Write(0u);            // 目録のセクタの数（版 3 は 0）
        writer.Write(1u);            // FAT のセクタの数
        writer.Write(1u);            // 目録の初めのセクタ
        writer.Write(0u);
        writer.Write(4096u);         // これより小さい流れは、小さな置き場へ
        writer.Write(0xFFFFFFFEu);   // 小さな置き場の表は無い
        writer.Write(0u);
        writer.Write(0xFFFFFFFEu);   // FAT の続きの表は無い
        writer.Write(0u);
        writer.Write(0u);            // FAT はセクタ 0
        for (var i = 1; i < 109; i++) writer.Write(0xFFFFFFFFu);
        // セクタ 0: FAT
        writer.Write(0xFFFFFFFDu);
        writer.Write(0xFFFFFFFEu);
        for (var i = 0; i < count; i++) writer.Write(i == count - 1 ? 0xFFFFFFFEu : (uint)(3 + i));
        for (var i = 2 + count; i < 128; i++) writer.Write(0xFFFFFFFFu);
        // セクタ 1: 目録（根と、流れ 1 つ）
        Action<string, byte, uint, uint> entry = (text, type, start, length) =>
        {
            var chars = Encoding.Unicode.GetBytes(text);
            var block = new byte[128];
            Buffer.BlockCopy(chars, 0, block, 0, chars.Length);
            block[0x40] = (byte)(text.Length == 0 ? 0 : chars.Length + 2);
            block[0x42] = type;
            for (var i = 0x44; i < 0x50; i++) block[i] = 0xFF;
            Buffer.BlockCopy(BitConverter.GetBytes(start), 0, block, 0x74, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, block, 0x78, 4);
            writer.Write(block);
        };
        entry("Root Entry", 5, 0xFFFFFFFE, 0);
        entry(name, 2, 2, (uint)size);
        entry(string.Empty, 0, 0, 0);
        entry(string.Empty, 0, 0, 0);
        writer.Write(padded);
        return file;
    }

    private static byte[] Bof8(int type)
    {
        return Record(0x0809, Join(W(0x0600, type, 0x0DBB, 0x07CC), D(0), D(6)));
    }

    /// <summary>BIFF8 の XF（20 バイト。フォント 0・表示の形 format・ほかは標準）。</summary>
    private static byte[] Xf8(int format)
    {
        return Record(0x00E0, Join(W(0, format, 0x0001), new byte[] { 0x20, 0, 0, 0 }, D(0), D(0), W(0x20C0)));
    }

    private static byte[] Font8(string name)
    {
        return Record(0x0031, Join(W(200, 0, 0x7FFF, 400, 0), new byte[] { 0, 0, 0, 0, (byte)name.Length, 1 }, Encoding.Unicode.GetBytes(name)));
    }

    private static byte[] Sheet8(uint offset, string name)
    {
        return Record(0x0085, Join(D(offset), new byte[] { 0, 0, (byte)name.Length, 1 }, Encoding.Unicode.GetBytes(name)));
    }

    private static void HandBuilt()
    {
        // ブックの前半（BOF・フォント・XF 2 つ・シートの場所）の長さを先に決めて、シートの場所を書く
        Func<byte[], byte[], byte[]> book8 = (globalsExtra, sheet) =>
        {
            Func<uint, byte[]> globals = offset => Join(Bof8(5), globalsExtra, Font8("ＭＳ Ｐゴシック"), Xf8(0), Xf8(4), Xf8(14), Sheet8(offset, "手"), Record(0x000A));
            var length = (uint)globals(0).Length;
            return Compound("Workbook", Join(globals(length), sheet));
        };

        // RK（整数・100 で割る・小数）・MULRK・MULBLANK・LABEL・真偽とエラー・入れ子のグラフ・式の文字の答え
        var rkInt = (uint)(1234 << 2 | 2);
        var rkCent = (uint)(12345 << 2 | 3);                                       // 123.45
        var rkDouble = (uint)(BitConverter.DoubleToInt64Bits(1.5) >> 32) & 0xFFFFFFFC;
        var label = Encoding.Unicode.GetBytes("直に書いた字");
        var answer = Encoding.Unicode.GetBytes("式の字");
        var sheet = Join(
            Bof8(0x10),
            Record(0x027E, Join(W(0, 0, 0), D(rkInt))),
            Record(0x027E, Join(W(0, 1, 1), D(rkCent))),
            Record(0x027E, Join(W(0, 2, 0), D(rkDouble))),
            Record(0x00BD, Join(W(1, 0), W(0), D(rkInt), W(1), D(rkCent), W(1))),   // MULRK: 2 行目の A・B
            Record(0x00BE, Join(W(1, 2), W(1, 1), W(3))),                           // MULBLANK: 2 行目の C・D（書式 1）
            Record(0x0204, Join(W(2, 0, 0, label.Length / 2), new byte[] { 1 }, label)),
            Record(0x0205, Join(W(2, 1, 0), new byte[] { 1, 0 })),
            Record(0x0205, Join(W(2, 2, 0), new byte[] { 0x2A, 1 })),
            Bof8(0x20),                                                             // 埋め込まれたグラフ（中の記録は読まない）
            Record(0x0203, Join(W(9, 9, 0), BitConverter.GetBytes(999.0))),
            Record(0x000A),
            Record(0x0006, Join(W(3, 0, 0), new byte[] { 0, 0, 0, 0, 0, 0, 0xFF, 0xFF }, W(0), D(0), W(0))),
            Record(0x0207, Join(W(answer.Length / 2), new byte[] { 1 }, answer)),
            Record(0x0006, Join(W(3, 1, 1), BitConverter.GetBytes(2.5), W(0), D(0), W(0))),
            Record(0x0203, Join(W(4, 0, 0), BitConverter.GetBytes(-0.25))),
            Record(0x0203, Join(W(4, 300, 0), BitConverter.GetBytes(1.0))),         // 256 列より右（崩れた記録）は捨てる
            Record(0x000A));
        try
        {
            var read = XlsxFile.Open(book8(new byte[0], sheet)).Sheet(0);
            Same("xls（手組み）: RK の整数", "1234", read.TextAt(0, 0));
            Same("xls（手組み）: RK の 100 分の 1 と表示の形", "123.45", read.TextAt(0, 1));
            Same("xls（手組み）: RK の小数", "1.5", read.TextAt(0, 2));
            Same("xls（手組み）: MULRK の 1 つ目", "1234", read.TextAt(1, 0));
            Same("xls（手組み）: MULRK の 2 つ目", "123.45", read.TextAt(1, 1));
            Check("xls（手組み）: MULBLANK のセルが残る", read.Cells[1].Find(2) >= 0 && read.Cells[1].Find(3) >= 0 && read.Cells[1].Find(4) < 0);
            Same("xls（手組み）: LABEL", "直に書いた字", read.TextAt(2, 0));
            Same("xls（手組み）: 真偽", "TRUE", read.TextAt(2, 1));
            Same("xls（手組み）: エラー", "#N/A", read.TextAt(2, 2));
            Same("xls（手組み）: 埋め込まれたグラフの中は読まない", string.Empty, read.TextAt(9, 9));
            Same("xls（手組み）: 式の文字の答え", "式の字", read.TextAt(3, 0));
            Same("xls（手組み）: 式の数の答え", "2.50", read.TextAt(3, 1));
            Same("xls（手組み）: グラフのあとの記録も読む", "-0.25", read.TextAt(4, 0));
            Check("xls（手組み）: 256 列より右は捨てる", read.Columns <= 256 && read.TextAt(4, 300).Length == 0, read.Columns.ToString());
        }
        catch (Exception ex)
        {
            Check("xls（手組み）: ブックを読める", false, ex.GetType().Name + " " + ex.Message);
        }

        // 1904 年から数える日付（DATEMODE）。書式 2 は、番号 14 の日付
        Func<byte[], string> firstCell = bytes =>
        {
            try
            {
                return XlsxFile.Open(bytes).Sheet(0).TextAt(0, 0);
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + " " + ex.Message;
            }
        };
        var dated = Join(Bof8(0x10), Record(0x0203, Join(W(0, 0, 2), BitConverter.GetBytes(1.0))), Record(0x000A));
        Same("xls（手組み）: 1900 年から数える日付", "1900/1/1", firstCell(book8(new byte[0], dated)));
        Same("xls（手組み）: 1904 年から数える日付", "1904/1/2", firstCell(book8(Record(0x0022, W(1)), dated)));

        // 暗号（FILEPASS）
        Check("xls（手組み）: 暗号の掛かったファイルは、わけを言って断る", Message(book8(Record(0x002F, W(1, 1, 1)), Join(Bof8(0x10), Record(0x000A)))).Contains("暗号"));
        // ワークシートが無い
        Check("xls（手組み）: シートが無い", Message(Compound("Workbook", Join(Bof8(5), Record(0x000A)))).Contains("シートがありません"));
        // ブックの流れが無い
        Check("xls（手組み）: ブックが無い", Message(Compound("Other", new byte[10])).Contains("ブックがありません"));
        // パスワードの付いた xlsx（OLE の中に EncryptedPackage）
        Check("xls（手組み）: パスワードの付いた xlsx", Message(Compound("EncryptedPackage", new byte[10])).Contains("パスワード"));
        // BOF で始まらない・古すぎる版
        Check("xls（手組み）: BOF で始まらない", Message(Compound("Workbook", Record(0x0203, new byte[14]))).Contains("形ではありません"));
        Check("xls（手組み）: 古すぎる版", Message(Compound("Workbook", Record(0x0809, Join(W(0x0400, 5), new byte[12])))).Contains("古すぎる"));
        // シートの場所がでたらめ: 空のシートとして見せる
        try
        {
            var stray = Compound("Workbook", Join(Bof8(5), Xf8(0), Sheet8(0x7FFFFFF0, "迷子"), Record(0x000A)));
            var read = XlsxFile.Open(stray);
            Check("xls（手組み）: 場所の合わないシートは空で見せる", read.Sheets.Count == 1 && read.Sheet(0).Rows == 0);
        }
        catch (Exception ex)
        {
            Check("xls（手組み）: 場所の合わないシートは空で見せる", false, ex.GetType().Name + " " + ex.Message);
        }

        // BIFF5（Excel 5.0/95）: 字はコードページ（Shift_JIS）、流れの名前は Book、XF は 16 バイト
        var sjis = Encoding.GetEncoding(932);
        var sheetName = sjis.GetBytes("表");
        var text5 = sjis.GetBytes("日本語の字");
        var font5 = sjis.GetBytes("ＭＳ ゴシック");
        Func<uint, byte[]> globals5 = offset => Join(
            Record(0x0809, W(0x0500, 5, 0, 0)),
            Record(0x0042, W(932)),
            Record(0x0031, Join(W(220, 0, 0x7FFF, 700, 0), new byte[] { 0, 0, 0, 0, (byte)font5.Length }, font5)),
            Record(0x00E0, Join(W(0, 0, 1), new byte[] { 0x20, 0 }, W(0x20C0, 0, 0, 0))),
            Record(0x00E0, Join(W(0, 2, 1), new byte[] { 0x23, 0 }, W(0x20C0 & 0xFF80 | 5, 1 | 1 << 6 | 4 << 9, 1 << 3 | 2 << 9, 3))),   // 右寄せ・塗りは色 5（黄）・下と左に細い線
            Record(0x0085, Join(D(offset), new byte[] { 0, 0, (byte)sheetName.Length }, sheetName)),
            Record(0x000A));
        var sheet5 = Join(
            Record(0x0809, W(0x0500, 0x10, 0, 0)),
            Record(0x0204, Join(W(0, 0, 1, text5.Length), text5)),
            Record(0x0203, Join(W(0, 1, 1), BitConverter.GetBytes(3.14159))),
            Record(0x000A));
        try
        {
            var book = XlsxFile.Open(Compound("Book", Join(globals5((uint)globals5(0).Length), sheet5)));
            var read = book.Sheet(0);
            Same("xls（BIFF5）: シートの名前（Shift_JIS）", "表", read.Name);
            Same("xls（BIFF5）: 字（Shift_JIS）", "日本語の字", read.TextAt(0, 0));
            Same("xls（BIFF5）: 数と表示の形", "3.14", read.TextAt(0, 1));
            var style = book.StyleOf(1);
            Check("xls（BIFF5）: 太字・大きさ・右寄せ", style.Bold && style.Size == 11 && style.Align == 'r', style.Bold + " " + style.Size + " " + style.Align);
            Same("xls（BIFF5）: 塗り", "#FFFF00", style.Fill);
            Check("xls（BIFF5）: 罫線（左と下だけ）", style.Border[0] != null && style.Border[1] == null && style.Border[2] == null && style.Border[3] != null, string.Join(",", style.Border.Select(each => each ?? "無")));
            Same("xls（BIFF5）: 罫線の色（下は青）", "#0000FF", style.Border[3]);
            Check("xls（BIFF5）: 日本語の字の数字の幅", book.DigitWidth == 8, book.DigitWidth.ToString());
        }
        catch (Exception ex)
        {
            Check("xls（BIFF5）: ブックを読める", false, ex.GetType().Name + " " + ex.Message);
        }
    }

    private static string Message(byte[] bytes)
    {
        try
        {
            XlsxFile.Open(bytes);
            return "読めた";
        }
        catch (XlsxProblem ex)
        {
            return ex.Message;
        }
        catch (Exception ex)
        {
            return "ほかの例外: " + ex.GetType().Name + " " + ex.Message;
        }
    }

    /// <summary>でたらめに壊したもの・途中で切れたもの。読めるか、XlsxProblem で断るかのどちらか。</summary>
    private static void Broken()
    {
        var sample = Sample();
        var random = new Random(11);
        var crashed = 0;
        string first = null;
        Action<byte[]> read = bytes =>
        {
            try
            {
                var book = XlsxFile.Open(bytes);
                for (var i = 0; i < book.Sheets.Count; i++) book.Sheet(i);
            }
            catch (XlsxProblem)
            {
            }
            catch (Exception ex)
            {
                crashed++;
                if (first == null) first = ex.GetType().Name + " " + ex.Message;
            }
        };
        for (var round = 0; round < 600; round++)
        {
            var bytes = (byte[])sample.Clone();
            var changes = 1 + random.Next(round % 3 == 0 ? 3 : 40);
            for (var i = 0; i < changes; i++)
            {
                // 3 回に 1 回は、頭（入れ物の見出しと表）を狙う
                var at = round % 3 == 1 ? random.Next(Math.Min(1536, bytes.Length)) : random.Next(bytes.Length);
                bytes[at] = round % 2 == 0 ? (byte)random.Next(256) : (byte)(random.Next(2) == 0 ? 0xFF : 0x00);
            }
            read(bytes);
        }
        Check("xls: でたらめに壊したファイル 600 個で、ほかの例外が出ない", crashed == 0, crashed + " 個。" + first);

        crashed = 0;
        first = null;
        for (var length = 0; length < sample.Length; length += Math.Max(1, sample.Length / 400))
        {
            var bytes = new byte[length];
            Buffer.BlockCopy(sample, 0, bytes, 0, length);
            read(bytes);
        }
        Check("xls: 途中で切れたファイルで、ほかの例外が出ない", crashed == 0, crashed + " 個。" + first);
    }
}
