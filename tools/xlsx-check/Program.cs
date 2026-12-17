using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Tsuzuri.Office;

// Excel のファイルを読む部品の確かめ（tools/xlsx-check.sh から）。手で組んだ xlsx を読ませる。
internal static class Program
{
    private static int _ok, _ng;

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok) _ok++;
        else
        {
            _ng++;
            Console.WriteLine("NG  " + name + (detail != null ? "（" + detail + "）" : string.Empty));
        }
    }

    private static void Same(string name, string expected, string actual)
    {
        Check(name, expected == actual, "期待「" + expected + "」・実際「" + actual + "」");
    }

    private static byte[] Zip(params string[] parts)
    {
        using (var memory = new MemoryStream())
        {
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
                for (var i = 0; i + 1 < parts.Length; i += 2)
                {
                    var entry = zip.CreateEntry(parts[i]);
                    using (var stream = entry.Open())
                    {
                        var bytes = parts[i].EndsWith(".png") ? Convert.FromBase64String(parts[i + 1]) : Encoding.UTF8.GetBytes(parts[i + 1]);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
            return memory.ToArray();
        }
    }

    private const string Ns = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";
    private const string Rel = "xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"";
    private const string RelType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private const string Draw = "xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"";

    /// <summary>1 × 1 の PNG。</summary>
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private static byte[] Book(string sheet1, string strings = null, string styles = null, string drawing = null, string sheet2 = null, string workbookPr = "")
    {
        var parts = new List<string>
        {
            "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>",
            "_rels/.rels", "<Relationships " + Rel + "><Relationship Id=\"rId1\" Type=\"" + RelType + "officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
            "xl/workbook.xml", "<workbook " + Ns + ">" + workbookPr + "<sheets><sheet name=\"見積\" sheetId=\"1\" r:id=\"rId1\"/>"
                               + (sheet2 != null ? "<sheet name=\"隠し\" sheetId=\"2\" state=\"hidden\" r:id=\"rId2\"/>" : string.Empty) + "</sheets></workbook>",
            "xl/_rels/workbook.xml.rels", "<Relationships " + Rel + "><Relationship Id=\"rId1\" Type=\"" + RelType + "worksheet\" Target=\"worksheets/sheet1.xml\"/>"
                                          + (sheet2 != null ? "<Relationship Id=\"rId2\" Type=\"" + RelType + "worksheet\" Target=\"/xl/worksheets/sheet2.xml\"/>" : string.Empty)
                                          + "<Relationship Id=\"rId3\" Type=\"" + RelType + "styles\" Target=\"styles.xml\"/>"
                                          + "<Relationship Id=\"rId4\" Type=\"" + RelType + "sharedStrings\" Target=\"sharedStrings.xml\"/>"
                                          + "<Relationship Id=\"rId5\" Type=\"" + RelType + "theme\" Target=\"theme/theme1.xml\"/></Relationships>",
            "xl/worksheets/sheet1.xml", sheet1,
            "xl/theme/theme1.xml", "<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:themeElements><a:clrScheme name=\"x\">"
                                   + "<a:dk1><a:sysClr val=\"windowText\" lastClr=\"000000\"/></a:dk1><a:lt1><a:sysClr val=\"window\" lastClr=\"FFFFFF\"/></a:lt1>"
                                   + "<a:dk2><a:srgbClr val=\"112233\"/></a:dk2><a:lt2><a:srgbClr val=\"EEEEEE\"/></a:lt2>"
                                   + "<a:accent1><a:srgbClr val=\"4472C4\"/></a:accent1><a:accent2><a:srgbClr val=\"FF0000\"/></a:accent2><a:accent3><a:srgbClr val=\"00FF00\"/></a:accent3>"
                                   + "<a:accent4><a:srgbClr val=\"0000FF\"/></a:accent4><a:accent5><a:srgbClr val=\"FFFF00\"/></a:accent5><a:accent6><a:srgbClr val=\"00FFFF\"/></a:accent6>"
                                   + "<a:hlink><a:srgbClr val=\"0563C1\"/></a:hlink><a:folHlink><a:srgbClr val=\"954F72\"/></a:folHlink></a:clrScheme></a:themeElements></a:theme>",
        };
        if (strings != null) { parts.Add("xl/sharedStrings.xml"); parts.Add(strings); }
        if (styles != null) { parts.Add("xl/styles.xml"); parts.Add(styles); }
        if (sheet2 != null) { parts.Add("xl/worksheets/sheet2.xml"); parts.Add(sheet2); }
        if (drawing != null)
        {
            parts.Add("xl/worksheets/_rels/sheet1.xml.rels");
            parts.Add("<Relationships " + Rel + "><Relationship Id=\"rId1\" Type=\"" + RelType + "drawing\" Target=\"../drawings/drawing1.xml\"/></Relationships>");
            parts.Add("xl/drawings/drawing1.xml");
            parts.Add(drawing);
            parts.Add("xl/drawings/_rels/drawing1.xml.rels");
            parts.Add("<Relationships " + Rel + "><Relationship Id=\"rId1\" Type=\"" + RelType + "image\" Target=\"../media/image1.png\"/></Relationships>");
            parts.Add("xl/media/image1.png");
            parts.Add(Png);
        }
        return Zip(parts.ToArray());
    }

    private static string Problem(Func<object> work)
    {
        try
        {
            work();
            return null;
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

    // ---- CSV（CsvSheet）
    private static void Csv()
    {
        var book = CsvSheet.Open("a,b,c\r\n1,\"x,y\",\"say \"\"hi\"\"\"\n\n\"two\nlines\",,007\r-1.5,\"\",last", "t");
        var sheet = book.Sheet(0);
        Same("CSV: シートの名前", "t", sheet.Name);
        Same("CSV: 行の数（空の行も数える）", "5", sheet.Rows.ToString());
        Same("CSV: 列の数", "3", sheet.Columns.ToString());
        Same("CSV: 頭の行", "a|b|c", sheet.TextAt(0, 0) + "|" + sheet.TextAt(0, 1) + "|" + sheet.TextAt(0, 2));
        Same("CSV: 引用符の中のコンマ", "x,y", sheet.TextAt(1, 1));
        Same("CSV: 引用符の中の引用符", "say \"hi\"", sheet.TextAt(1, 2));
        Check("CSV: 空の行にセルは無い", !sheet.Cells.ContainsKey(2));
        Same("CSV: 引用符の中の改行", "two\nlines", sheet.TextAt(3, 0));
        Same("CSV: 空の欄", "", sheet.TextAt(3, 1));
        Same("CSV: 頭の 0 を落とさない", "007", sheet.TextAt(3, 2));
        Same("CSV: CR だけの改行・終わりに改行が無い", "-1.5||last", sheet.TextAt(4, 0) + "|" + sheet.TextAt(4, 1) + "|" + sheet.TextAt(4, 2));
        Check("CSV: 数は右寄せ", sheet.Cells[1].Numeric[0] && sheet.Cells[4].Numeric[0]);
        Check("CSV: 字・頭が 0 の番号は数にしない", !sheet.Cells[0].Numeric[0] && !sheet.Cells[3].Numeric[1]);
        Check("CSV: 数に見えるもの", CsvSheet.LooksNumeric("0") && CsvSheet.LooksNumeric("0.5") && CsvSheet.LooksNumeric("+12") && CsvSheet.LooksNumeric("1,234"));
        Check("CSV: 数に見えないもの", !CsvSheet.LooksNumeric("03-1234-5678") && !CsvSheet.LooksNumeric("2026/12/16") && !CsvSheet.LooksNumeric("-") && !CsvSheet.LooksNumeric("1.2.3") && !CsvSheet.LooksNumeric("12a"));
        Same("CSV: 終わりの改行だけの行は数えない", "2", CsvSheet.Open("a\nb\n\n\n", "t").Sheet(0).Rows.ToString());
        Same("CSV: 空のファイル", "0", CsvSheet.Open(new byte[0], "t").Sheet(0).Rows.ToString());
        Same("CSV: UTF-8（BOM 付き）", "日本語", CsvSheet.Open(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("日本語,x")).ToArray(), "t").Sheet(0).TextAt(0, 0));
        Same("CSV: UTF-8（BOM 無し）", "日本語", CsvSheet.Open(Encoding.UTF8.GetBytes("日本語,x"), "t").Sheet(0).TextAt(0, 0));
        Same("CSV: Shift_JIS", "見積書", CsvSheet.Open(Encoding.GetEncoding(932).GetBytes("見積書,x"), "t").Sheet(0).TextAt(0, 0));
        Same("CSV: UTF-16", "日本語", CsvSheet.Open(new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("日本語,x")).ToArray(), "t").Sheet(0).TextAt(0, 0));
        Check("CSV: 閉じていない引用符でも落ちない", CsvSheet.Open("a,\"b\nc", "t").Sheet(0).TextAt(0, 1) == "b\nc");
        Check("CSV: 長い欄の列は広げる（上限まで）", CsvSheet.Open(new string('あ', 200) + ",x", "t").Sheet(0).WidthOf(0) == 420);
        Check("CSV: 列が多すぎれば断る", Problem(() => CsvSheet.Open(new string(',', XlsxFile.MaxColumns + 1), "t")) != null);
        Check("CSV: .csv を見分ける", XlsxFile.IsSheetFile("a.CSV") && CsvSheet.IsCsvFile("x/a.csv") && !CsvSheet.IsCsvFile("a.csv.txt"));
        var random = new Random(7);
        for (var n = 0; n < 300; n++)
        {
            var junk = new byte[random.Next(0, 400)];
            random.NextBytes(junk);
            for (var i = 0; i < junk.Length; i++)
                if (random.Next(4) == 0) junk[i] = (byte)",\"\r\n"[random.Next(4)];
            try { CsvSheet.Open(junk, "t"); }
            catch (XlsxProblem) { }
        }
        Check("CSV: でたらめな中身で落ちない", true);
    }

    private static int Main()
    {
        XlsxFormat.Culture = CultureInfo.GetCultureInfo("ja-JP");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);   // Shift_JIS（本体の .NET Framework には初めからある）
        Csv();

        // ---- 表示の形
        Same("標準: 整数", "1234", XlsxFormat.Show(1234, "General", false));
        Same("標準: 小数", "0.1", XlsxFormat.Show(0.1, null, false));
        Same("標準: 丸め", "0.3", XlsxFormat.Show(0.1 + 0.2, "General", false));
        Same("桁区切り", "1,234,568", XlsxFormat.Show(1234567.8, "#,##0", false));
        Same("小数 2 桁", "1,234.50", XlsxFormat.Show(1234.5, XlsxFormat.BuiltIn(4), false));
        Same("パーセント", "12%", XlsxFormat.Show(0.123, "0%", false));
        Same("負の数の赤", "-1,234", XlsxFormat.Show(-1234, "#,##0;[Red]-#,##0", false));
        Same("円", "¥1,234", XlsxFormat.Show(1234, "\"¥\"#,##0", false));
        Same("日付（番号 14）", "2025/1/21", XlsxFormat.Show(45678, XlsxFormat.BuiltIn(14), false));
        Same("日付（年月日）", "2025年1月21日", XlsxFormat.Show(45678, "yyyy\"年\"m\"月\"d\"日\"", false));
        Same("日付と時刻", "2025/1/21 12:00", XlsxFormat.Show(45678.5, "yyyy/m/d h:mm", false));
        Same("曜日", "2025/1/21(火)", XlsxFormat.Show(45678, "yyyy/m/d(aaa)", false));
        Same("曜日（長い）", "火曜日", XlsxFormat.Show(45678, "aaaa", false));
        Same("和暦", "令和7年1月21日", XlsxFormat.Show(45678, "[$-411]ggge\"年\"m\"月\"d\"日\"", false));
        Same("和暦（短い）", "R7.1.21", XlsxFormat.Show(45678, "ge.m.d", false));
        Same("和暦（平成）", "平成30年4月1日", XlsxFormat.Show(43191, "ggge\"年\"m\"月\"d\"日\"", false));
        Same("引用符の中の g は触らない", "kg 5", XlsxFormat.Show(5, "\"kg\" 0", false));
        Same("時刻", "12:00", XlsxFormat.Show(0.5, "h:mm", false));
        Same("1904 年の始まり", "2029/1/22", XlsxFormat.Show(45678, "yyyy/m/d", true));
        Same("1900 年 1 月 1 日", "1900/1/1", XlsxFormat.Show(1, "yyyy/m/d", false));
        Same("日付にならない数は標準で", "-5", XlsxFormat.Show(-5, "yyyy/m/d", false));
        Same("読めない形は標準で", "5", XlsxFormat.Show(5, "[[[", false));
        Same("文字の形", "5", XlsxFormat.Show(5, "@", false));

        // ---- セルの場所
        int row, column;
        Check("B12", XlsxFile.ParseCell("B12", out row, out column) && row == 11 && column == 1);
        Check("$AB$3", XlsxFile.ParseCell("$AB$3", out row, out column) && row == 2 && column == 27);
        Check("XFD1048576", XlsxFile.ParseCell("XFD1048576", out row, out column) && row == 1048575 && column == 16383);
        Check("列が大きすぎる", !XlsxFile.ParseCell("XFE1", out row, out column));
        Check("行が大きすぎる", !XlsxFile.ParseCell("A1048577", out row, out column));
        Check("行が無い", !XlsxFile.ParseCell("A", out row, out column));
        Check("0 行", !XlsxFile.ParseCell("A0", out row, out column));
        Same("列の名前 0", "A", XlsxFile.ColumnName(0));
        Same("列の名前 27", "AB", XlsxFile.ColumnName(27));
        Same("列の名前 16383", "XFD", XlsxFile.ColumnName(16383));
        Same("場所をつなぐ", "/xl/drawings/drawing1.xml", XlsxFile.Resolve("/xl/worksheets/", "../drawings/drawing1.xml"));
        Same("頭からの場所", "/xl/media/a.png", XlsxFile.Resolve("/xl/drawings/", "/xl/media/a.png"));
        Same("_x000A_ を戻す", "a\nb", XlsxFile.Unescape("a_x000D__x000A_b"));
        Same("明るくする", "FF8080", XlsxFile.Tint("FF0000", 0.5));
        Same("暗くする", "800000", XlsxFile.Tint("FF0000", -0.5));

        // ---- セル・書式・結合・幅
        var strings = "<sst " + Ns + "><si><t>品名</t></si><si><r><rPr><b/></rPr><t>太い</t></r><r><t xml:space=\"preserve\"> 字</t></r><rPh sb=\"0\" eb=\"1\"><t>フト</t></rPh><phoneticPr fontId=\"1\"/></si>"
                      + "<si><t>東京</t><rPh sb=\"0\" eb=\"2\"><t>トウキョウ</t></rPh></si><si><t/></si><si><t>行1_x000A_行2</t></si></sst>";
        var styles = "<styleSheet " + Ns + "><numFmts count=\"1\"><numFmt numFmtId=\"176\" formatCode=\"yyyy/m/d(aaa)\"/></numFmts>"
                     + "<fonts><font><sz val=\"11\"/><name val=\"游ゴシック\"/></font><font><b/><i/><sz val=\"14\"/><color rgb=\"FFFF0000\"/><name val=\"游ゴシック\"/></font><font><color theme=\"4\" tint=\"0.5\"/><u/><strike/></font></fonts>"
                     + "<fills><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill><fill><patternFill patternType=\"solid\"><fgColor theme=\"0\" tint=\"-0.5\"/><bgColor indexed=\"64\"/></patternFill></fill>"
                     + "<fill><patternFill patternType=\"solid\"><fgColor indexed=\"5\"/></patternFill></fill></fills>"
                     + "<borders><border><left/><right/><top/><bottom/></border><border><left style=\"thin\"><color auto=\"1\"/></left><right style=\"medium\"><color rgb=\"FF00FF00\"/></right><top style=\"thin\"/><bottom/></border></borders>"
                     + "<cellXfs><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/>"
                     + "<xf numFmtId=\"3\" fontId=\"1\" fillId=\"2\" borderId=\"1\"><alignment horizontal=\"center\" vertical=\"top\" wrapText=\"1\"/></xf>"
                     + "<xf numFmtId=\"176\" fontId=\"2\" fillId=\"3\" borderId=\"0\"><alignment horizontal=\"right\"/></xf>"
                     + "<xf numFmtId=\"14\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellXfs></styleSheet>";
        var sheet = "<worksheet " + Ns + "><sheetViews><sheetView showGridLines=\"0\" workbookViewId=\"0\"/></sheetViews><sheetFormatPr defaultRowHeight=\"18.75\"/>"
                    + "<cols><col min=\"2\" max=\"3\" width=\"20\" customWidth=\"1\"/><col min=\"5\" max=\"5\" width=\"9\" hidden=\"1\"/><col min=\"6\" max=\"16384\" width=\"9\"/></cols>"
                    + "<sheetData>"
                    + "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\" s=\"1\"><v>1</v></c><c r=\"C1\" t=\"s\"><v>2</v></c><c r=\"D1\" t=\"s\"><v>3</v></c><c r=\"E1\" t=\"s\"><v>4</v></c></row>"
                    + "<row r=\"2\" ht=\"30\" customHeight=\"1\"><c r=\"A2\" s=\"1\"><v>1234567.8</v></c><c r=\"B2\" s=\"2\"><v>45678</v></c><c r=\"C2\" s=\"3\"><v>45678</v></c><c r=\"D2\"><f>SUM(A2:A2)</f><v>1234567.8</v></c>"
                    + "<c r=\"E2\" t=\"str\"><f>\"a\"&amp;\"b\"</f><v>ab</v></c><c r=\"F2\" t=\"b\"><v>1</v></c><c r=\"G2\" t=\"e\"><v>#DIV/0!</v></c><c r=\"H2\" t=\"inlineStr\"><is><t>直に</t><rPh><t>ジカ</t></rPh></is></c></row>"
                    + "<row r=\"3\" hidden=\"1\"><c r=\"A3\"><v>3</v></c></row>"
                    + "<row r=\"5\"><c r=\"C5\"><v>5</v></c><c r=\"B5\"><v>99</v></c><c r=\"ZZZZ5\"><v>1</v></c><c r=\"D5\" s=\"99\"><v>7</v></c><c r=\"E5\"/><c r=\"F5\" s=\"2\"/></row>"
                    + "<row><c><v>61</v></c><c><v>62</v></c></row>"
                    + "</sheetData><mergeCells count=\"2\"><mergeCell ref=\"A1:B1\"/><mergeCell ref=\"x\"/><mergeCell ref=\"C7:D9\"/></mergeCells><drawing r:id=\"rId1\"/></worksheet>";
        var drawing = "<xdr:wsDr " + Draw + ">"
                      // 四角（テーマの塗り・字）: B2 の左上から D4 の左上まで
                      + "<xdr:twoCellAnchor><xdr:from><xdr:col>1</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>1</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:to><xdr:col>3</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>3</xdr:row><xdr:rowOff>95250</xdr:rowOff></xdr:to>"
                      + "<xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"2\" name=\"四角 1\"/><xdr:cNvSpPr/></xdr:nvSpPr><xdr:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"1\" cy=\"1\"/></a:xfrm><a:prstGeom prst=\"rect\"/></xdr:spPr>"
                      + "<xdr:style><a:lnRef idx=\"2\"><a:schemeClr val=\"accent1\"><a:shade val=\"50000\"/></a:schemeClr></a:lnRef><a:fillRef idx=\"1\"><a:schemeClr val=\"accent1\"/></a:fillRef><a:effectRef idx=\"0\"/><a:fontRef idx=\"minor\"><a:schemeClr val=\"lt1\"/></a:fontRef></xdr:style>"
                      + "<xdr:txBody><a:bodyPr anchor=\"ctr\"/><a:p><a:pPr algn=\"ctr\"/><a:r><a:rPr sz=\"1400\"/><a:t>受付</a:t></a:r><a:br/><a:r><a:t>2行目</a:t></a:r></a:p><a:p><a:r><a:t>3行目</a:t></a:r></a:p></xdr:txBody></xdr:sp><xdr:clientData/></xdr:twoCellAnchor>"
                      // 文字の箱（塗りなし・線なし）
                      + "<xdr:oneCellAnchor><xdr:from><xdr:col>0</xdr:col><xdr:colOff>95250</xdr:colOff><xdr:row>0</xdr:row><xdr:rowOff>47625</xdr:rowOff></xdr:from><xdr:ext cx=\"952500\" cy=\"476250\"/>"
                      + "<xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"3\" name=\"箱\"/><xdr:cNvSpPr txBox=\"1\"/></xdr:nvSpPr><xdr:spPr><a:prstGeom prst=\"rect\"/><a:noFill/><a:ln><a:noFill/></a:ln></xdr:spPr><xdr:txBody><a:bodyPr/><a:p><a:r><a:t>注: \"x\"</a:t></a:r></a:p></xdr:txBody></xdr:sp><xdr:clientData/></xdr:oneCellAnchor>"
                      // 矢印の線（左右を裏返し・点線）
                      + "<xdr:absoluteAnchor><xdr:pos x=\"952500\" y=\"1905000\"/><xdr:ext cx=\"1905000\" cy=\"952500\"/>"
                      + "<xdr:cxnSp><xdr:nvCxnSpPr><xdr:cNvPr id=\"4\" name=\"線\"/><xdr:cNvCxnSpPr/></xdr:nvCxnSpPr><xdr:spPr><a:xfrm flipH=\"1\"><a:off x=\"0\" y=\"0\"/><a:ext cx=\"1\" cy=\"1\"/></a:xfrm><a:prstGeom prst=\"straightConnector1\"/>"
                      + "<a:ln w=\"19050\"><a:solidFill><a:srgbClr val=\"FF0000\"/></a:solidFill><a:prstDash val=\"dash\"/><a:tailEnd type=\"triangle\"/></a:ln></xdr:spPr></xdr:cxnSp><xdr:clientData/></xdr:absoluteAnchor>"
                      // 画像
                      + "<xdr:absoluteAnchor><xdr:pos x=\"0\" y=\"0\"/><xdr:ext cx=\"95250\" cy=\"95250\"/><xdr:pic><xdr:nvPicPr><xdr:cNvPr id=\"5\" name=\"絵\"/><xdr:cNvPicPr/></xdr:nvPicPr><xdr:blipFill><a:blip r:embed=\"rId1\"/></xdr:blipFill><xdr:spPr/></xdr:pic><xdr:clientData/></xdr:absoluteAnchor>"
                      // グループ（中の座標が 2 倍に広がる）と、その中の丸
                      + "<xdr:absoluteAnchor><xdr:pos x=\"9525000\" y=\"0\"/><xdr:ext cx=\"1905000\" cy=\"1905000\"/><xdr:grpSp><xdr:nvGrpSpPr><xdr:cNvPr id=\"6\" name=\"組\"/><xdr:cNvGrpSpPr/></xdr:nvGrpSpPr>"
                      + "<xdr:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"1905000\" cy=\"1905000\"/><a:chOff x=\"1000\" y=\"1000\"/><a:chExt cx=\"952500\" cy=\"952500\"/></a:xfrm></xdr:grpSpPr>"
                      + "<xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"7\" name=\"丸\"/><xdr:cNvSpPr/></xdr:nvSpPr><xdr:spPr><a:xfrm><a:off x=\"96250\" y=\"1000\"/><a:ext cx=\"476250\" cy=\"476250\"/></a:xfrm><a:prstGeom prst=\"ellipse\"/><a:solidFill><a:srgbClr val=\"00FF00\"/></a:solidFill><a:ln><a:noFill/></a:ln></xdr:spPr></xdr:sp>"
                      + "</xdr:grpSp><xdr:clientData/></xdr:absoluteAnchor>"
                      // 新しい形（Choice）と古い形（Fallback）: 古いほうを読む
                      + "<mc:AlternateContent><mc:Choice Requires=\"x\"><xdr:absoluteAnchor><xdr:pos x=\"0\" y=\"0\"/><xdr:ext cx=\"1\" cy=\"1\"/><xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"8\" name=\"新\"/><xdr:cNvSpPr/></xdr:nvSpPr><xdr:spPr/></xdr:sp></xdr:absoluteAnchor></mc:Choice>"
                      + "<mc:Fallback><xdr:absoluteAnchor><xdr:pos x=\"0\" y=\"9525000\"/><xdr:ext cx=\"952500\" cy=\"952500\"/><xdr:graphicFrame><xdr:nvGraphicFramePr><xdr:cNvPr id=\"9\" name=\"グラフ 1\"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr><xdr:xfrm/></xdr:graphicFrame></xdr:absoluteAnchor></mc:Fallback></mc:AlternateContent>"
                      // 隠した図形は読まない
                      + "<xdr:absoluteAnchor><xdr:pos x=\"0\" y=\"0\"/><xdr:ext cx=\"1\" cy=\"1\"/><xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"10\" name=\"隠\" hidden=\"1\"/><xdr:cNvSpPr/></xdr:nvSpPr><xdr:spPr/></xdr:sp></xdr:absoluteAnchor>"
                      + "</xdr:wsDr>";
        var sheet2 = "<worksheet " + Ns + "><sheetData><row r=\"1\"><c r=\"A1\"><v>2</v></c></row></sheetData></worksheet>";
        var book = XlsxFile.Open(Book(sheet, strings, styles, drawing, sheet2));
        Check("シートは 2 つ", book.Sheets.Count == 2);
        Same("シートの名前", "見積", book.Sheets[0].Name);
        Check("隠したシート", book.Sheets[1].Hidden && !book.Sheets[0].Hidden);
        var one = book.Sheet(0);
        Same("A1", "品名", one.TextAt(0, 0));
        Same("B1（飾りつきの字。ふりがなは読まない）", "太い 字", one.TextAt(0, 1));
        Same("C1（ふりがなは読まない）", "東京", one.TextAt(0, 2));
        Same("D1（空の字）", "", one.TextAt(0, 3));
        Same("E1（改行）", "行1\n行2", one.TextAt(0, 4));
        Same("A2（桁区切り）", "1,234,568", one.TextAt(1, 0));
        Same("B2（曜日つきの日付）", "2025/1/21(火)", one.TextAt(1, 1));
        Same("C2（番号 14 の日付）", "2025/1/21", one.TextAt(1, 2));
        Same("D2（式の値）", "1234567.8", one.TextAt(1, 3));
        Same("D2 の式", "=SUM(A2:A2)", one.FormulaAt(1, 3));
        Same("E2（式の字）", "ab", one.TextAt(1, 4));
        Same("E2 の式", "=\"a\"&\"b\"", one.FormulaAt(1, 4));
        Check("A2 に式は無い", one.FormulaAt(1, 0) == null);
        Same("F2（真偽）", "TRUE", one.TextAt(1, 5));
        Same("G2（エラー）", "#DIV/0!", one.TextAt(1, 6));
        Same("H2（直に書いた字）", "直に", one.TextAt(1, 7));
        Same("C5", "5", one.TextAt(4, 2));
        Same("B5（順が逆のセルは飛ばす）", "", one.TextAt(4, 1));
        Same("D5（知らない書式の番号）", "7", one.TextAt(4, 3));
        Same("A6（場所の無い行とセル）", "61", one.TextAt(5, 0));
        Same("B6", "62", one.TextAt(5, 1));
        Same("無いセル", "", one.TextAt(100, 100));
        Check("数は右寄せの印", one.Cells[1].Numeric[0] && !one.Cells[0].Numeric[0]);
        Check("範囲（行）", one.Rows == 9, one.Rows.ToString());
        Check("範囲（列）", one.Columns == 8, one.Columns.ToString());
        Check("枠線を出さない", !one.GridLines);
        Check("行の高さの標準（18.75pt = 25px）", one.DefaultHeight == 25, one.DefaultHeight.ToString());
        Check("行 2 の高さ（30pt = 40px）", one.HeightOf(1) == 40);
        Check("隠した行", one.HeightOf(2) == 0);
        Check("列 B の幅（20 字 × 8px）", one.WidthOf(1) == 160, one.WidthOf(1).ToString());
        Check("列 C の幅", one.WidthOf(2) == 160);
        Check("隠した列 E", one.WidthOf(4) == 0);
        Check("列の標準の幅（72px）", one.WidthOf(0) == 72, one.WidthOf(0).ToString());
        Check("残り全部の列の指定は、2000 列までしか覚えない", one.Widths.Count <= 2010, one.Widths.Count.ToString());
        Check("結合は 2 つ（読めないものは飛ばす）", one.Merges.Count == 2);
        Check("結合 A1:B1", one.Merges[0].Row == 0 && one.Merges[0].Column == 0 && one.Merges[0].LastRow == 0 && one.Merges[0].LastColumn == 1);
        var bold = book.StyleOf(1);
        Check("太字・斜体・大きさ", bold.Bold && bold.Italic && bold.Size == 14);
        Same("字の色（rgb）", "#FF0000", bold.Color);
        Same("塗り（テーマ 0 = 白を半分暗く）", "#808080", bold.Fill);
        Check("寄せ（中央・上・折り返し）", bold.Align == 'c' && bold.VAlign == 't' && bold.Wrap);
        Same("罫線: 左（自動の色は黒）", "#000000", bold.Border[0]);
        Same("罫線: 上", "#000000", bold.Border[1]);
        Same("罫線: 右（色つき）", "#00FF00", bold.Border[2]);
        Check("罫線: 右は太い・下は無い", bold.Thick[2] && !bold.Thick[0] && bold.Border[3] == null);
        var themed = book.StyleOf(2);
        Same("字の色（テーマ 4 = accent1 を半分明るく）", "#A2B9E2", themed.Color);
        Same("塗り（番号 5 = 黄）", "#FFFF00", themed.Fill);
        Check("下線・取り消し線・右寄せ", themed.Underline && themed.Strike && themed.Align == 'r');
        Check("模様だけの塗り（gray125）は、色が無ければ塗らない", book.StyleOf(0).Fill == null);
        Check("知らない書式の番号は標準", ReferenceEquals(book.StyleOf(99), XlsxFile.Plain));

        // ---- 図形
        Check("図形は 6 つ", one.Shapes.Count == 6, one.Shapes.Count.ToString());
        var rect = one.Shapes[0];
        Same("四角の種類", "rect", rect.Kind);
        // B 列の左 = 72、D 列の左 = 72 + 160 + 160 = 392。行 2 の上 = 25、行 4 の上 = 25 + 40 + 0 = 65、そこから 10px
        Check("四角の場所", rect.X == 72 && rect.Y == 25 && rect.Width == 320 && rect.Height == 50, rect.X + "," + rect.Y + "," + rect.Width + "," + rect.Height);
        Same("四角の字", "受付\n2行目\n3行目", rect.Text);
        Check("四角の字の大きさと寄せ", rect.TextSize == 14 && rect.Align == 'c' && rect.VAlign == 'c');
        Same("四角の塗り（スタイルの accent1）", "#4472C4", rect.Fill);
        Same("四角の線（スタイルの accent1 を暗く）", "#223962", rect.Line);
        Same("四角の字の色（スタイルの lt1）", "#FFFFFF", rect.TextColor);
        var box = one.Shapes[1];
        Same("文字の箱の種類", "text", box.Kind);
        Check("文字の箱の場所", box.X == 10 && box.Y == 5 && box.Width == 100 && box.Height == 50);
        Check("文字の箱は塗りも線も無い", box.Fill == null && box.Line == null);
        var line = one.Shapes[2];
        Same("線の種類", "line", line.Kind);
        Check("線の向き（左右を裏返し）", line.X1 == 300 && line.Y1 == 200 && line.X2 == 100 && line.Y2 == 300, line.X1 + "," + line.Y1 + "→" + line.X2 + "," + line.Y2);
        Check("線の矢印・点線・太さ・色", line.ArrowEnd && !line.ArrowStart && line.Dash && line.LineWidth == 2 && line.Line == "#FF0000");
        Check("画像", one.Shapes[3].Kind == "image" && one.Shapes[3].Image != null && one.Shapes[3].Image.Length > 20);
        var circle = one.Shapes[4];
        Same("グループの中の丸", "ellipse", circle.Kind);
        // グループは 1000px から 200px 四方。中の座標は 952500 EMU = 200px（2 倍）。丸は中の (95250, 0) EMU → +20px、大きさ 476250 EMU → 100px
        Check("グループの中の場所", Math.Abs(circle.X - 1020) < 0.01 && Math.Abs(circle.Y) < 0.01 && Math.Abs(circle.Width - 100) < 0.01 && Math.Abs(circle.Height - 100) < 0.01, circle.X + "," + circle.Y + "," + circle.Width);
        Check("丸の塗りと線なし", circle.Fill == "#00FF00" && circle.Line == null);
        Check("グラフ（古い形のほうを読む）", one.Shapes[5].Kind == "chart" && one.Shapes[5].Y == 1000);

        // ---- 図エディタの図に写す
        int images;
        var json = XlsxDrawing.ToJson(one, out images);
        Check("画像は写さず数える", images == 1);
        Check("図の印", json.Contains("\"kind\": \"markdown-editor-drawing\"") && json.Contains("\"version\": 3"));
        Check("四角と字", json.Contains("\"type\": \"rect\"") && json.Contains("\"text\": \"受付\\n2行目\\n3行目\"") && json.Contains("\"fill\": \"#4472C4\""));
        Check("文字の箱（引用符を逃がす）", json.Contains("\"type\": \"text\"") && json.Contains("\"text\": \"注: \\\"x\\\"\""));
        Check("線", json.Contains("\"type\": \"line\"") && json.Contains("\"arrowEnd\": true") && json.Contains("\"dash\": true") && !json.Contains("arrowStart"));
        Check("丸", json.Contains("\"type\": \"ellipse\""));
        Check("グラフは四角に", json.Contains("\"text\": \"グラフ\""));
        // 図形の広がりは横 0〜1120px（グラフが 0 から）・縦 0〜1100px。mm にして余白 5 を足す
        Check("ボードの大きさ", json.Contains("\"boardWidth\": " + Math.Round(1120 * 25.4 / 96 + 10, 2).ToString(CultureInfo.InvariantCulture)) && json.Contains("\"boardHeight\": " + Math.Round(1100 * 25.4 / 96 + 10, 2).ToString(CultureInfo.InvariantCulture)), json.Substring(0, 200));
        Check("図形が無ければ null", XlsxDrawing.ToJson(book.Sheet(1), out images) == null && images == 0);
        Check("写せる図形があるか", XlsxDrawing.Any(one) && !XlsxDrawing.Any(book.Sheet(1)));
        Same("隠したシートのセル", "2", book.Sheet(1).TextAt(0, 0));

        // ---- 断る・壊れたもの
        Check("ZIP でない", Problem(() => XlsxFile.Open(Encoding.UTF8.GetBytes("これは Excel ではない"))) != null);
        // OLE の頭だけで中身の無いもの（古い形とパスワード付きの読み分けは XlsCheck.cs）
        Check("OLE の頭だけ", (Problem(() => XlsxFile.Open(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0 })) ?? string.Empty).Contains("ブックがありません"));
        Check("空", Problem(() => XlsxFile.Open(new byte[0])) != null);
        Check("ブックが無い ZIP", (Problem(() => XlsxFile.Open(Zip("a.txt", "x"))) ?? string.Empty).Contains("ブック"));
        Check("シートが無い", (Problem(() => XlsxFile.Open(Zip("xl/workbook.xml", "<workbook " + Ns + "><sheets/></workbook>"))) ?? string.Empty).Contains("シート"));
        Check("壊れた XML のブック", (Problem(() => XlsxFile.Open(Zip("xl/workbook.xml", "<workbook"))) ?? "ほかの例外").StartsWith("ほかの例外") == false);
        Check("DTD のある XML は読まない", (Problem(() => XlsxFile.Open(Zip("xl/workbook.xml", "<!DOCTYPE x [<!ENTITY a \"b\">]><workbook " + Ns + "/>"))) ?? "ほかの例外").StartsWith("ほかの例外") == false);
        var broken = XlsxFile.Open(Book("<worksheet " + Ns + "><sheetData><row r=\"1\"><c r=\"A1\"><v>1</v></c>"));
        Check("壊れたシートは、開くときでなく見るときに断る", (Problem(() => broken.Sheet(0)) ?? string.Empty).Contains("シートを読めません"));
        var plain = XlsxFile.Open(Book("<worksheet " + Ns + "><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>5</v></c><c r=\"B1\"><v>1.5</v></c><c r=\"C1\" s=\"3\"><v>x</v></c></row></sheetData></worksheet>"));
        Same("書式も共通の字も無いファイル: 無い番号の字は空", "", plain.Sheet(0).TextAt(0, 0));
        Same("書式が無くても数は出る", "1.5", plain.Sheet(0).TextAt(0, 1));
        Same("数でない値はそのまま", "x", plain.Sheet(0).TextAt(0, 2));
        Check("無いシート", Problem(() => plain.Sheet(3)) != null);
        var date1904 = XlsxFile.Open(Book("<worksheet " + Ns + "><sheetData><row r=\"1\"><c r=\"A1\" s=\"1\"><v>45678</v></c></row></sheetData></worksheet>", null,
            "<styleSheet " + Ns + "><cellXfs><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/></cellXfs></styleSheet>", null, null, "<workbookPr date1904=\"1\"/>"));
        Same("1904 年始まりのブック", "2029/1/22", date1904.Sheet(0).TextAt(0, 0));

        // でたらめな中身でも、XlsxProblem のほかの例外で落ちない
        var random = new Random(20261216);
        var source = Book(sheet, strings, styles, drawing, sheet2);
        var crashed = 0;
        for (var i = 0; i < 300; i++)
        {
            var copy = (byte[])source.Clone();
            for (var n = 0; n < 1 + i % 8; n++) copy[random.Next(copy.Length)] = (byte)random.Next(256);
            var problem = Problem(() =>
            {
                var opened = XlsxFile.Open(copy);
                for (var s = 0; s < opened.Sheets.Count; s++)
                {
                    int count;
                    XlsxDrawing.ToJson(opened.Sheet(s), out count);
                }
                return null;
            });
            if (problem != null && problem.StartsWith("ほかの例外"))
            {
                crashed++;
                if (crashed <= 3) Console.WriteLine("  " + problem);
            }
        }
        Check("でたらめに壊したファイル 300 個で、ほかの例外が出ない", crashed == 0, crashed + " 個");

        // ---- 古い形（.xls。XlsCheck.cs）
        XlsCheck.Run(Check);

        Console.WriteLine(_ng == 0 ? "OK（" + _ok + " 件）" : "NG " + _ng + " 件（OK " + _ok + " 件）");
        return _ng == 0 ? 0 : 1;
    }
}
