using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;

namespace Tsuzuri.Office
{
    // Excel のファイル（.xlsx・.xlsm）を、Excel を起動せずに読む（2026-12-16。利用者の希望: COM は遅い。セルと簡単な図形の資料なら、Tsuzuri の中で軽く開きたい）。
    // ・読むだけ。書く口は無い（ファイルは読み取りで開いて、メモリに写したらすぐ手放す。Excel で開いている最中のファイルも読める）
    // ・xlsx は ZIP の中の XML。ZIP と XML は .NET のものを使い、表示の形（#,##0・yyyy/m/d など）だけ ExcelNumberFormat に任せる
    // ・読むもの: シートの名前・セルの見えている字（式は、Excel が最後に計算して入れた値）・式の字・書式（太字・色・塗り・寄せ・罫線）・結合・列の幅・行の高さ・
    //   図形（四角・丸・線・文字の箱・画像・グラフの場所）
    // ・読まないもの: 計算し直し・条件付き書式・グラフの中身・ピボット・マクロ・枠の固定・列や行まるごとの書式
    // 画面にも Windows にも頼らない（tools/xlsx-check で、手で組んだ xlsx を読ませて確かめる）。

    /// <summary>読めないわけ（利用者に見せる文）。</summary>
    internal sealed class XlsxProblem : Exception
    {
        public XlsxProblem(string message) : base(message)
        {
        }
    }

    /// <summary>セルの書式（styles.xml の cellXfs の 1 つ）。色は「#RRGGBB」か null。</summary>
    internal sealed class XlsxStyle
    {
        public bool Bold, Italic, Underline, Strike, Wrap;
        public double Size = 11;
        public string Color;
        public string Fill;
        /// <summary>横の寄せ（l・c・r。g は決めていない: 数は右・字は左）。</summary>
        public char Align = 'g';
        /// <summary>縦の寄せ（t・c・b）。</summary>
        public char VAlign = 'b';
        /// <summary>罫線の色（左・上・右・下。無ければ null）と、太いか。</summary>
        public string[] Border = new string[4];
        public bool[] Thick = new bool[4];
        public int NumFmt;
        public string Format;
    }

    /// <summary>1 行のセル（列の番号の小さい順）。</summary>
    internal sealed class XlsxRow
    {
        public int[] Columns;
        public string[] Texts;
        public int[] Styles;
        /// <summary>数・日付か（寄せを決めていないセルを右に寄せる）。</summary>
        public bool[] Numeric;
        /// <summary>式の字（「=」は付かない。式の無い行は null）。</summary>
        public string[] Formulas;

        public int Find(int column)
        {
            var at = Array.BinarySearch(Columns, column);
            return at < 0 ? -1 : at;
        }
    }

    internal sealed class XlsxMerge
    {
        public int Row, Column, LastRow, LastColumn;
    }

    /// <summary>図形（場所と大きさは、シートの左上からのピクセル）。</summary>
    internal sealed class XlsxShape
    {
        /// <summary>rect・round・ellipse・line・text・image・chart・other（知らない形。四角で描く）。</summary>
        public string Kind;
        public string Name;
        public double X, Y, Width, Height;
        /// <summary>線: 始点と終点（X・Y・Width・Height は外側の四角）。</summary>
        public double X1, Y1, X2, Y2;
        public bool ArrowStart, ArrowEnd, Dash;
        public string Text;
        public double TextSize = 11;
        public string TextColor;
        /// <summary>字の寄せ（横 l・c・r、縦 t・c・b）。</summary>
        public char Align = 'l', VAlign = 't';
        /// <summary>塗りと線の色（無ければ null）。</summary>
        public string Fill, Line;
        public double LineWidth = 1;
        /// <summary>画像の中身（PNG・JPEG など。読めなければ null）。</summary>
        public byte[] Image;
    }

    internal sealed class XlsxSheet
    {
        public string Name;
        public bool Hidden;
        /// <summary>中身のある範囲（行と列の数。0 から数えた最後の番号 + 1）。</summary>
        public int Rows, Columns;
        public readonly Dictionary<int, XlsxRow> Cells = new Dictionary<int, XlsxRow>();
        public readonly List<XlsxMerge> Merges = new List<XlsxMerge>();
        public readonly List<XlsxShape> Shapes = new List<XlsxShape>();
        public bool GridLines = true;
        public double DefaultWidth = 64, DefaultHeight = 20;
        /// <summary>幅・高さを決めてある列・行（ピクセル。隠してあれば 0）。</summary>
        public readonly Dictionary<int, double> Widths = new Dictionary<int, double>();
        public readonly Dictionary<int, double> Heights = new Dictionary<int, double>();

        public double WidthOf(int column)
        {
            double width;
            return Widths.TryGetValue(column, out width) ? width : DefaultWidth;
        }

        public double HeightOf(int row)
        {
            double height;
            return Heights.TryGetValue(row, out height) ? height : DefaultHeight;
        }

        /// <summary>セルの字（無ければ空）。</summary>
        public string TextAt(int row, int column)
        {
            XlsxRow cells;
            if (!Cells.TryGetValue(row, out cells)) return string.Empty;
            var at = cells.Find(column);
            return at < 0 ? string.Empty : cells.Texts[at] ?? string.Empty;
        }

        /// <summary>セルの式（「=」付き。無ければ null）。</summary>
        public string FormulaAt(int row, int column)
        {
            XlsxRow cells;
            if (!Cells.TryGetValue(row, out cells) || cells.Formulas == null) return null;
            var at = cells.Find(column);
            return at < 0 || cells.Formulas[at] == null ? null : "=" + cells.Formulas[at];
        }
    }

    /// <summary>開いた Excel のファイル。シートの中身は、初めて見るときに読む（<see cref="Sheet"/>）。</summary>
    internal sealed class XlsxBook
    {
        public string Path;
        public readonly List<XlsxSheet> Sheets = new List<XlsxSheet>();
        public readonly List<XlsxStyle> Styles = new List<XlsxStyle>();

        internal byte[] Bytes;
        internal readonly List<string> SheetParts = new List<string>();
        internal readonly List<bool> Loaded = new List<bool>();
        internal readonly List<string> Strings = new List<string>();
        internal string[] Theme;
        internal bool Date1904;
        internal double DigitWidth = 7;

        public XlsxStyle StyleOf(int index)
        {
            return index >= 0 && index < Styles.Count ? Styles[index] : XlsxFile.Plain;
        }

        /// <summary>シートを読んで返す（もう読んでいれば、そのまま）。読めなければ XlsxProblem。</summary>
        public XlsxSheet Sheet(int index)
        {
            if (index < 0 || index >= Sheets.Count) throw new XlsxProblem("シートがありません");
            if (!Loaded[index])
            {
                XlsxFile.LoadSheet(this, index);
                Loaded[index] = true;
            }
            return Sheets[index];
        }
    }

    internal static class XlsxFile
    {
        /// <summary>読むファイルの大きさの上限（これより大きいものは、Excel に任せる）。</summary>
        public const long MaxFileBytes = 300L * 1024 * 1024;

        /// <summary>ZIP の中の 1 つを広げた大きさの上限（小さな ZIP が巨大に広がるものを読み続けない）。</summary>
        public const long MaxPartBytes = 600L * 1024 * 1024;

        /// <summary>1 シートのセルの数の上限。</summary>
        public const int MaxCells = 3000000;

        public const int MaxRows = 1048576;
        public const int MaxColumns = 16384;

        public static readonly XlsxStyle Plain = new XlsxStyle();

        private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string DrawNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
        private const string SheetDrawNs = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
        private const string CompatNs = "http://schemas.openxmlformats.org/markup-compatibility/2006";

        public static bool IsSheetFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string extension;
            try
            {
                extension = System.IO.Path.GetExtension(path);
            }
            catch (Exception)
            {
                return false;
            }
            return string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase) || string.Equals(extension, ".xlsm", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".xls", StringComparison.OrdinalIgnoreCase)   // 古い形も（2026-12-17。XlsFile が読む）
                || string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase);   // CSV も（2026-12-16。CsvSheet が読む）
        }

        /// <summary>ファイルを読む（読み取りで開き、メモリに写して手放す）。読めなければ XlsxProblem。</summary>
        public static XlsxBook Open(string path)
        {
            byte[] bytes;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > MaxFileBytes) throw new XlsxProblem("ファイルが大きすぎます（" + (stream.Length / 1024 / 1024) + " MB）。Excel で開いてください");
                    bytes = new byte[stream.Length];
                    var read = 0;
                    while (read < bytes.Length)
                    {
                        var got = stream.Read(bytes, read, bytes.Length - read);
                        if (got <= 0) break;
                        read += got;
                    }
                    if (read != bytes.Length) Array.Resize(ref bytes, read);
                }
            }
            catch (XlsxProblem)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new XlsxProblem("ファイルを読めませんでした（" + ex.Message + "）");
            }
            var book = CsvSheet.IsCsvFile(path) ? CsvSheet.Open(bytes, System.IO.Path.GetFileNameWithoutExtension(path)) : Open(bytes);
            book.Path = path;
            return book;
        }

        /// <summary>ファイルの中身から読む（試験からも呼ぶ）。</summary>
        public static XlsxBook Open(byte[] bytes)
        {
            // 古い形（.xls）と、パスワードの付いた xlsx は、ZIP ではない（OLE の形）。.xls は XlsFile が読む（2026-12-17）。名前ではなく中身で見分ける（.xls の名前の xlsx・その逆もある）
            if (XlsFile.IsCompound(bytes)) return XlsFile.Open(bytes);
            var book = new XlsxBook { Bytes = bytes };
            try
            {
                using (var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read))
                {
                    var workbookPart = WorkbookPart(zip);
                    var workbook = Load(zip, workbookPart);
                    if (workbook == null) throw new XlsxProblem("Excel のファイルの形ではありません（ブックがありません）");
                    var rels = Relations(zip, workbookPart);
                    var names = new XmlNamespaceManager(workbook.NameTable);
                    names.AddNamespace("m", MainNs);
                    var pr = workbook.SelectSingleNode("/m:workbook/m:workbookPr", names) as XmlElement;
                    book.Date1904 = pr != null && IsTrue(pr.GetAttribute("date1904"));
                    foreach (XmlElement sheet in workbook.SelectNodes("/m:workbook/m:sheets/m:sheet", names))
                    {
                        var id = sheet.GetAttribute("id", RelNs);
                        string part;
                        if (!rels.TryGetValue(id, out part)) continue;
                        // グラフだけのシート・マクロのシートは飛ばす（セルが無い）
                        if (part.IndexOf("/worksheets/", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        book.Sheets.Add(new XlsxSheet { Name = sheet.GetAttribute("name"), Hidden = sheet.GetAttribute("state").Length > 0 && sheet.GetAttribute("state") != "visible" });
                        book.SheetParts.Add(part);
                        book.Loaded.Add(false);
                    }
                    if (book.Sheets.Count == 0) throw new XlsxProblem("シートがありません");
                    book.Theme = ReadTheme(zip, rels.Values.FirstOrDefault(part => part.IndexOf("/theme/", StringComparison.OrdinalIgnoreCase) >= 0));
                    ReadStyles(zip, rels.Values.FirstOrDefault(part => part.EndsWith("styles.xml", StringComparison.OrdinalIgnoreCase)), book);
                    ReadStrings(zip, rels.Values.FirstOrDefault(part => part.EndsWith("sharedStrings.xml", StringComparison.OrdinalIgnoreCase)), book);
                }
            }
            catch (XlsxProblem)
            {
                throw;
            }
            catch (InvalidDataException)
            {
                throw new XlsxProblem("Excel のファイル（.xlsx）の形ではありません。Excel で開いてください");
            }
            catch (XmlException ex)
            {
                throw new XlsxProblem("ファイルの中身を読めませんでした（" + ex.Message + "）");
            }
            return book;
        }

        internal static void LoadSheet(XlsxBook book, int index)
        {
            try
            {
                using (var zip = new ZipArchive(new MemoryStream(book.Bytes, false), ZipArchiveMode.Read))
                    ReadSheet(zip, book, book.Sheets[index], book.SheetParts[index]);
            }
            catch (XlsxProblem)
            {
                throw;
            }
            catch (InvalidDataException)
            {
                throw new XlsxProblem("シートを読めませんでした（ファイルが壊れています）");
            }
            catch (XmlException ex)
            {
                throw new XlsxProblem("シートを読めませんでした（" + ex.Message + "）");
            }
        }

        // ---------------------------------------------------------------
        // ZIP と XML
        // ---------------------------------------------------------------

        private static XmlReaderSettings Settings()
        {
            return new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true };
        }

        private static ZipArchiveEntry Entry(ZipArchive zip, string part)
        {
            if (string.IsNullOrEmpty(part)) return null;
            var name = part.TrimStart('/');
            var entry = zip.GetEntry(name);
            if (entry == null) entry = zip.Entries.FirstOrDefault(each => string.Equals(each.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (entry != null && entry.Length > MaxPartBytes) throw new XlsxProblem("ファイルの中身が大きすぎます。Excel で開いてください");
            return entry;
        }

        private static XmlDocument Load(ZipArchive zip, string part)
        {
            var entry = Entry(zip, part);
            if (entry == null) return null;
            var document = new XmlDocument { XmlResolver = null };
            using (var stream = entry.Open())
            using (var reader = XmlReader.Create(stream, Settings()))
                document.Load(reader);
            return document;
        }

        private static byte[] Bytes(ZipArchive zip, string part, long limit)
        {
            var entry = Entry(zip, part);
            if (entry == null || entry.Length > limit) return null;
            using (var stream = entry.Open())
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                return memory.ToArray();
            }
        }

        /// <summary>ブックの場所（_rels/.rels の officeDocument。無ければいつもの場所）。</summary>
        private static string WorkbookPart(ZipArchive zip)
        {
            var root = Load(zip, "_rels/.rels");
            if (root != null)
                foreach (XmlElement rel in root.GetElementsByTagName("Relationship"))
                    if (rel.GetAttribute("Type").EndsWith("/officeDocument", StringComparison.Ordinal)) return "/" + rel.GetAttribute("Target").TrimStart('/');
            return "/xl/workbook.xml";
        }

        /// <summary>その部品の関係（番号 → ZIP の中の場所）。外へのリンクは入れない。</summary>
        private static Dictionary<string, string> Relations(ZipArchive zip, string part)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var slash = part.LastIndexOf('/');
            var folder = part.Substring(0, slash + 1);
            var document = Load(zip, folder + "_rels/" + part.Substring(slash + 1) + ".rels");
            if (document == null) return result;
            foreach (XmlElement rel in document.GetElementsByTagName("Relationship"))
            {
                if (rel.GetAttribute("TargetMode") == "External") continue;
                result[rel.GetAttribute("Id")] = Resolve(folder, rel.GetAttribute("Target"));
            }
            return result;
        }

        /// <summary>「../drawings/drawing1.xml」を、ZIP の頭からの場所にする。</summary>
        internal static string Resolve(string folder, string target)
        {
            if (target.StartsWith("/", StringComparison.Ordinal)) return target;
            var parts = new List<string>(folder.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));
            foreach (var each in target.Split('/'))
            {
                if (each == "." || each.Length == 0) continue;
                if (each == "..")
                {
                    if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                }
                else parts.Add(each);
            }
            return "/" + string.Join("/", parts);
        }

        private static bool IsTrue(string value)
        {
            return value == "1" || value == "true";
        }

        private static double Number(string text, double fallback)
        {
            double value;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value) ? value : fallback;
        }

        private static int Whole(string text, int fallback)
        {
            int value;
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        // ---------------------------------------------------------------
        // 色
        // ---------------------------------------------------------------

        /// <summary>標準の字の、数字 1 つの幅（ピクセル。列の幅はこれで決まる。日本語の字は幅が広い）。.xls を読む XlsFile も使う。</summary>
        internal static double DigitWidthOf(string family, double points)
        {
            family = family ?? string.Empty;
            var wide = family.IndexOf("游", StringComparison.Ordinal) >= 0 || family.IndexOf("Yu Gothic", StringComparison.OrdinalIgnoreCase) >= 0
                       || family.IndexOf("ゴシック", StringComparison.Ordinal) >= 0 || family.IndexOf("明朝", StringComparison.Ordinal) >= 0 || family.IndexOf("Meiryo", StringComparison.OrdinalIgnoreCase) >= 0
                       || family.IndexOf("メイリオ", StringComparison.Ordinal) >= 0;
            return Math.Max(4, Math.Round((wide ? 8.0 : 7.0) * points / 11));
        }

        /// <summary>番号で指す昔の色（indexed）。</summary>
        internal static readonly string[] Indexed =
        {
            "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF",
            "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF",
            "800000", "008000", "000080", "808000", "800080", "008080", "C0C0C0", "808080",
            "9999FF", "993366", "FFFFCC", "CCFFFF", "660066", "FF8080", "0066CC", "CCCCFF",
            "000080", "FF00FF", "FFFF00", "00FFFF", "800080", "800000", "008080", "0000FF",
            "00CCFF", "CCFFFF", "CCFFCC", "FFFF99", "99CCFF", "FF99CC", "CC99FF", "FFCC99",
            "3366FF", "33CCCC", "99CC00", "FFCC00", "FF9900", "FF6600", "666699", "969696",
            "003366", "339966", "003300", "333300", "993300", "993366", "333399", "333333",
        };

        /// <summary>テーマが無いときの色（Office の標準）。並びは dk1・lt1・dk2・lt2・accent1〜6・hlink・folHlink。</summary>
        private static readonly string[] OfficeTheme = { "000000", "FFFFFF", "44546A", "E7E6E6", "4472C4", "ED7D31", "A5A5A5", "FFC000", "5B9BD5", "70AD47", "0563C1", "954F72" };

        private static string[] ReadTheme(ZipArchive zip, string part)
        {
            var colors = (string[])OfficeTheme.Clone();
            var document = Load(zip, part);
            if (document == null) return colors;
            var names = new XmlNamespaceManager(document.NameTable);
            names.AddNamespace("a", DrawNs);
            var scheme = document.SelectSingleNode("//a:clrScheme", names);
            if (scheme == null) return colors;
            var order = new[] { "dk1", "lt1", "dk2", "lt2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink" };
            for (var i = 0; i < order.Length; i++)
            {
                var item = scheme.SelectSingleNode("a:" + order[i], names);
                if (item == null) continue;
                var rgb = item.SelectSingleNode("a:srgbClr", names) as XmlElement;
                var system = item.SelectSingleNode("a:sysClr", names) as XmlElement;
                var value = rgb != null ? rgb.GetAttribute("val") : system != null ? system.GetAttribute("lastClr") : null;
                if (Hex(value) != null) colors[i] = Hex(value);
            }
            return colors;
        }

        /// <summary>「RRGGBB」「AARRGGBB」を「RRGGBB」に（形が違えば null）。</summary>
        private static string Hex(string value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            if (value.Length == 8) value = value.Substring(2);
            if (value.Length != 6) return null;
            foreach (var each in value)
                if (!Uri.IsHexDigit(each)) return null;
            return value.ToUpperInvariant();
        }

        /// <summary>セルの色（rgb・theme と tint・indexed）を「#RRGGBB」に。自動（auto）・読めないものは null。</summary>
        private static string CellColor(XmlElement color, string[] theme)
        {
            if (color == null) return null;
            string hex = null;
            if (color.HasAttribute("rgb")) hex = Hex(color.GetAttribute("rgb"));
            else if (color.HasAttribute("theme"))
            {
                // セルのテーマの番号は、0 と 1・2 と 3 が入れ替わっている（0 = lt1・1 = dk1・2 = lt2・3 = dk2）
                var index = Whole(color.GetAttribute("theme"), -1);
                var swap = new[] { 1, 0, 3, 2 };
                if (index >= 0 && index < 4) index = swap[index];
                if (index >= 0 && index < theme.Length) hex = theme[index];
            }
            else if (color.HasAttribute("indexed"))
            {
                var index = Whole(color.GetAttribute("indexed"), -1);
                if (index >= 0 && index < Indexed.Length) hex = Indexed[index];
            }
            if (hex == null) return null;
            var tint = Number(color.GetAttribute("tint"), 0);
            return "#" + (tint == 0 ? hex : Tint(hex, tint));
        }

        /// <summary>明るさを変える（tint が正なら白へ、負なら黒へ）。</summary>
        internal static string Tint(string hex, double tint)
        {
            var channels = new int[3];
            for (var i = 0; i < 3; i++)
            {
                double value = int.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                value = tint < 0 ? value * (1 + tint) : value + (255 - value) * tint;
                channels[i] = Math.Max(0, Math.Min(255, (int)Math.Round(value, MidpointRounding.AwayFromZero)));
            }
            return channels[0].ToString("X2", CultureInfo.InvariantCulture) + channels[1].ToString("X2", CultureInfo.InvariantCulture) + channels[2].ToString("X2", CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------------
        // 書式・字
        // ---------------------------------------------------------------

        private static void ReadStyles(ZipArchive zip, string part, XlsxBook book)
        {
            var document = Load(zip, part);
            if (document == null) return;
            var names = new XmlNamespaceManager(document.NameTable);
            names.AddNamespace("m", MainNs);
            var formats = new Dictionary<int, string>();
            foreach (XmlElement format in document.SelectNodes("/m:styleSheet/m:numFmts/m:numFmt", names))
                formats[Whole(format.GetAttribute("numFmtId"), -1)] = format.GetAttribute("formatCode");
            var fonts = document.SelectNodes("/m:styleSheet/m:fonts/m:font", names);
            var fills = document.SelectNodes("/m:styleSheet/m:fills/m:fill", names);
            var borders = document.SelectNodes("/m:styleSheet/m:borders/m:border", names);
            // 列の幅は、標準の字（初めのフォント）の数字の幅で決まる（日本語の Excel の標準の字は幅が広い）
            if (fonts.Count > 0)
            {
                var name = fonts[0].SelectSingleNode("m:name", names) as XmlElement;
                var family = name != null ? name.GetAttribute("val") : string.Empty;
                var size = fonts[0].SelectSingleNode("m:sz", names) as XmlElement;
                var points = size != null ? Number(size.GetAttribute("val"), 11) : 11;
                book.DigitWidth = DigitWidthOf(family, points);
            }
            foreach (XmlElement xf in document.SelectNodes("/m:styleSheet/m:cellXfs/m:xf", names))
            {
                var style = new XlsxStyle();
                var font = Whole(xf.GetAttribute("fontId"), 0);
                if (font >= 0 && font < fonts.Count)
                {
                    var node = fonts[font];
                    style.Bold = On(node.SelectSingleNode("m:b", names));
                    style.Italic = On(node.SelectSingleNode("m:i", names));
                    style.Strike = On(node.SelectSingleNode("m:strike", names));
                    var underline = node.SelectSingleNode("m:u", names) as XmlElement;
                    style.Underline = underline != null && underline.GetAttribute("val") != "none";
                    var size = node.SelectSingleNode("m:sz", names) as XmlElement;
                    if (size != null) style.Size = Math.Max(1, Math.Min(400, Number(size.GetAttribute("val"), 11)));
                    style.Color = CellColor(node.SelectSingleNode("m:color", names) as XmlElement, book.Theme);
                }
                var fill = Whole(xf.GetAttribute("fillId"), 0);
                if (fill >= 0 && fill < fills.Count)
                {
                    var pattern = fills[fill].SelectSingleNode("m:patternFill", names) as XmlElement;
                    if (pattern != null && pattern.GetAttribute("patternType").Length > 0 && pattern.GetAttribute("patternType") != "none")
                        // 塗りつぶしの色は fgColor（模様のときは、模様の色で代える）
                        style.Fill = CellColor(pattern.SelectSingleNode("m:fgColor", names) as XmlElement, book.Theme) ?? CellColor(pattern.SelectSingleNode("m:bgColor", names) as XmlElement, book.Theme);
                }
                var border = Whole(xf.GetAttribute("borderId"), 0);
                if (border >= 0 && border < borders.Count)
                {
                    var sides = new[] { "left", "top", "right", "bottom" };
                    for (var i = 0; i < 4; i++)
                    {
                        var side = borders[border].SelectSingleNode("m:" + sides[i], names) as XmlElement;
                        // 古い書き方（start・end）も見る
                        if (side == null && i == 0) side = borders[border].SelectSingleNode("m:start", names) as XmlElement;
                        if (side == null && i == 2) side = borders[border].SelectSingleNode("m:end", names) as XmlElement;
                        var kind = side != null ? side.GetAttribute("style") : string.Empty;
                        if (kind.Length == 0 || kind == "none") continue;
                        style.Border[i] = CellColor(side.SelectSingleNode("m:color", names) as XmlElement, book.Theme) ?? "#000000";
                        style.Thick[i] = kind == "medium" || kind == "thick" || kind == "double" || kind.StartsWith("medium", StringComparison.Ordinal);
                    }
                }
                var alignment = xf.SelectSingleNode("m:alignment", names) as XmlElement;
                if (alignment != null)
                {
                    var horizontal = alignment.GetAttribute("horizontal");
                    style.Align = horizontal == "center" || horizontal == "centerContinuous" || horizontal == "distributed" ? 'c' : horizontal == "right" ? 'r' : horizontal == "left" || horizontal == "justify" || horizontal == "fill" ? 'l' : 'g';
                    var vertical = alignment.GetAttribute("vertical");
                    style.VAlign = vertical == "top" ? 't' : vertical == "center" || vertical == "distributed" || vertical == "justify" ? 'c' : 'b';
                    style.Wrap = IsTrue(alignment.GetAttribute("wrapText"));
                }
                style.NumFmt = Whole(xf.GetAttribute("numFmtId"), 0);
                string code;
                style.Format = formats.TryGetValue(style.NumFmt, out code) ? code : XlsxFormat.BuiltIn(style.NumFmt);
                book.Styles.Add(style);
            }
        }

        private static bool On(XmlNode node)
        {
            var element = node as XmlElement;
            return element != null && element.GetAttribute("val") != "0" && element.GetAttribute("val") != "false";
        }

        /// <summary>共通の字（sharedStrings.xml）。ふりがな（rPh）は読まない。</summary>
        private static void ReadStrings(ZipArchive zip, string part, XlsxBook book)
        {
            var entry = Entry(zip, part);
            if (entry == null) return;
            using (var stream = entry.Open())
            using (var reader = XmlReader.Create(stream, Settings()))
            {
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "si") continue;
                    book.Strings.Add(ReadRichText(reader));
                    if (book.Strings.Count > 20000000) throw new XlsxProblem("ファイルの中の字が多すぎます。Excel で開いてください");
                }
            }
        }

        /// <summary>si・is の中の字（t と、r の中の t をつなぐ。ふりがな rPh・その設定 phoneticPr は読まない）。読み終えると、閉じる印の上にいる。</summary>
        private static string ReadRichText(XmlReader reader)
        {
            if (reader.IsEmptyElement) return string.Empty;
            var text = new StringBuilder();
            var depth = reader.Depth;
            var skip = -1;
            var inText = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (reader.Depth == depth) break;
                    if (reader.Depth == skip) skip = -1;
                    if (reader.LocalName == "t") inText = false;
                    continue;
                }
                if (skip >= 0) continue;
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (reader.LocalName == "rPh" || reader.LocalName == "phoneticPr")
                    {
                        if (!reader.IsEmptyElement) skip = reader.Depth;
                    }
                    else if (reader.LocalName == "t") inText = !reader.IsEmptyElement;
                    continue;
                }
                if (inText && (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.SignificantWhitespace || reader.NodeType == XmlNodeType.Whitespace || reader.NodeType == XmlNodeType.CDATA))
                    text.Append(reader.Value);
            }
            return Unescape(text.ToString());
        }

        /// <summary>今の要素を読み飛ばす（読み終えると、閉じる印の上にいる。XmlReader.Skip は次の節まで進むので、Read の輪の中では使わない）。</summary>
        private static void ToEnd(XmlReader reader)
        {
            if (reader.IsEmptyElement) return;
            var depth = reader.Depth;
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) return;
        }

        /// <summary>「_x000D_」のような書き方（XML に書けない字）を戻す。</summary>
        internal static string Unescape(string text)
        {
            if (text.IndexOf("_x", StringComparison.Ordinal) < 0) return text;
            var result = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '_' && i + 6 < text.Length && text[i + 1] == 'x' && text[i + 6] == '_')
                {
                    int code;
                    if (int.TryParse(text.Substring(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                    {
                        if (code != 0x0D) result.Append((char)code);   // 改行の CR は捨てる（LF が続く）
                        i += 6;
                        continue;
                    }
                }
                result.Append(text[i]);
            }
            return result.ToString();
        }

        // ---------------------------------------------------------------
        // シート
        // ---------------------------------------------------------------

        /// <summary>「B12」を、0 から数えた行と列に。読めなければ false。</summary>
        internal static bool ParseCell(string reference, out int row, out int column)
        {
            row = 0;
            column = 0;
            var i = 0;
            while (i < reference.Length && (reference[i] == '$' || (reference[i] >= 'A' && reference[i] <= 'Z') || (reference[i] >= 'a' && reference[i] <= 'z')))
            {
                if (reference[i] != '$') column = column * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
                if (column > MaxColumns) return false;
                i++;
            }
            if (column == 0 || i == reference.Length) return false;
            long number = 0;
            for (; i < reference.Length; i++)
            {
                if (reference[i] == '$') continue;
                if (reference[i] < '0' || reference[i] > '9') return false;
                number = number * 10 + (reference[i] - '0');
                if (number > MaxRows) return false;
            }
            if (number == 0) return false;
            row = (int)number - 1;
            column--;
            return true;
        }

        /// <summary>列の番号（0 から）を「A」「AB」に。</summary>
        public static string ColumnName(int column)
        {
            var name = string.Empty;
            for (var n = column + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
            return name;
        }

        private static void ReadSheet(ZipArchive zip, XlsxBook book, XlsxSheet sheet, string part)
        {
            var entry = Entry(zip, part);
            if (entry == null) throw new XlsxProblem("シート「" + sheet.Name + "」がファイルの中にありません");
            sheet.DefaultWidth = Math.Round(8 * book.DigitWidth + 5 + (book.DigitWidth >= 8 ? 3 : 0));
            string drawing = null;
            var cells = 0;
            var columns = new List<int>();
            var texts = new List<string>();
            var styles = new List<int>();
            var numeric = new List<bool>();
            var formulas = new List<string>();
            using (var stream = entry.Open())
            using (var reader = XmlReader.Create(stream, Settings()))
            {
                var next = -1;
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    switch (reader.LocalName)
                    {
                        case "sheetView":
                            if (reader.GetAttribute("showGridLines") != null) sheet.GridLines = IsTrue(reader.GetAttribute("showGridLines"));
                            break;
                        case "sheetFormatPr":
                            if (reader.GetAttribute("defaultColWidth") != null) sheet.DefaultWidth = Math.Round(Number(reader.GetAttribute("defaultColWidth"), 9) * book.DigitWidth);
                            if (reader.GetAttribute("defaultRowHeight") != null) sheet.DefaultHeight = Math.Max(1, Math.Round(Number(reader.GetAttribute("defaultRowHeight"), 15) * 96 / 72));
                            break;
                        case "col":
                        {
                            var min = Whole(reader.GetAttribute("min"), 0);
                            var max = Math.Min(Whole(reader.GetAttribute("max"), 0), MaxColumns);
                            if (min < 1 || max < min) break;
                            var hidden = IsTrue(reader.GetAttribute("hidden"));
                            var width = reader.GetAttribute("width") != null ? Math.Round(Math.Max(0, Math.Min(255, Number(reader.GetAttribute("width"), 9))) * book.DigitWidth) : sheet.DefaultWidth;
                            // 「残り全部の列」のような広い指定は、幅が標準と同じなら覚えない
                            if (!hidden && Math.Abs(width - sheet.DefaultWidth) < 0.5) break;
                            if (max - min > 2000) max = min + 2000;
                            for (var column = min; column <= max; column++) sheet.Widths[column - 1] = hidden ? 0 : width;
                            break;
                        }
                        case "row":
                        {
                            var number = Whole(reader.GetAttribute("r"), next + 2) - 1;
                            if (number < 0 || number >= MaxRows) { ToEnd(reader); break; }
                            next = number;
                            if (IsTrue(reader.GetAttribute("hidden"))) sheet.Heights[number] = 0;
                            else if (reader.GetAttribute("ht") != null) sheet.Heights[number] = Math.Max(0, Math.Round(Number(reader.GetAttribute("ht"), 15) * 96 / 72));
                            if (reader.IsEmptyElement) break;
                            columns.Clear();
                            texts.Clear();
                            styles.Clear();
                            numeric.Clear();
                            formulas.Clear();
                            var anyFormula = false;
                            var last = -1;
                            var depth = reader.Depth;
                            while (reader.Read())
                            {
                                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "c") continue;
                                int cellRow, column;
                                var reference = reader.GetAttribute("r");
                                if (reference == null) column = last + 1;
                                else if (!ParseCell(reference, out cellRow, out column)) { ToEnd(reader); continue; }
                                // 列は左から順に並ぶ決まり。そうでないもの（壊れたファイル）は飛ばす
                                if (column <= last || column >= MaxColumns) { ToEnd(reader); continue; }
                                var type = reader.GetAttribute("t");
                                var style = Whole(reader.GetAttribute("s"), 0);
                                string value = null, formula = null;
                                if (!reader.IsEmptyElement)
                                {
                                    var cellDepth = reader.Depth;
                                    while (reader.Read())
                                    {
                                        if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == cellDepth) break;
                                        if (reader.NodeType != XmlNodeType.Element) continue;
                                        if (reader.LocalName == "v") value = reader.IsEmptyElement ? string.Empty : ReadText(reader);
                                        else if (reader.LocalName == "f") formula = reader.IsEmptyElement ? string.Empty : ReadText(reader);
                                        else if (reader.LocalName == "is") value = ReadRichText(reader);
                                    }
                                }
                                bool number2;
                                var text = CellText(book, type, style, value, out number2);
                                if (text.Length == 0 && style == 0 && string.IsNullOrEmpty(formula)) continue;
                                if (++cells > MaxCells) throw new XlsxProblem("シート「" + sheet.Name + "」のセルが多すぎます（" + MaxCells.ToString("N0", CultureInfo.InvariantCulture) + " 個より多い）。Excel で開いてください");
                                columns.Add(column);
                                texts.Add(text);
                                styles.Add(style);
                                numeric.Add(number2);
                                formulas.Add(string.IsNullOrEmpty(formula) ? null : formula);
                                if (!string.IsNullOrEmpty(formula)) anyFormula = true;
                                last = column;
                                if (text.Length > 0 || !string.IsNullOrEmpty(formula) || book.StyleOf(style).Fill != null || book.StyleOf(style).Border.Any(each => each != null))
                                {
                                    sheet.Rows = Math.Max(sheet.Rows, number + 1);
                                    sheet.Columns = Math.Max(sheet.Columns, column + 1);
                                }
                            }
                            if (columns.Count > 0)
                                sheet.Cells[number] = new XlsxRow { Columns = columns.ToArray(), Texts = texts.ToArray(), Styles = styles.ToArray(), Numeric = numeric.ToArray(), Formulas = anyFormula ? formulas.ToArray() : null };
                            break;
                        }
                        case "mergeCell":
                        {
                            var range = (reader.GetAttribute("ref") ?? string.Empty).Split(':');
                            int row, column, lastRow, lastColumn;
                            if (range.Length != 2 || !ParseCell(range[0], out row, out column) || !ParseCell(range[1], out lastRow, out lastColumn)) break;
                            if (lastRow < row || lastColumn < column || sheet.Merges.Count >= 100000) break;
                            sheet.Merges.Add(new XlsxMerge { Row = row, Column = column, LastRow = lastRow, LastColumn = lastColumn });
                            sheet.Rows = Math.Max(sheet.Rows, Math.Min(lastRow + 1, row + 10000));
                            sheet.Columns = Math.Max(sheet.Columns, Math.Min(lastColumn + 1, column + 1000));
                            break;
                        }
                        case "drawing":
                            drawing = reader.GetAttribute("id", RelNs);
                            break;
                    }
                }
            }
            if (drawing != null)
            {
                string target;
                if (Relations(zip, part).TryGetValue(drawing, out target))
                {
                    try
                    {
                        ReadDrawing(zip, book, sheet, target);
                    }
                    catch (XmlException)
                    {
                        // 図形を読めなくても、セルは見せる
                    }
                }
            }
        }

        /// <summary>今の要素の中の字（子の要素は無い前提。読み終えると、閉じる印の上にいる）。</summary>
        private static string ReadText(XmlReader reader)
        {
            var text = new StringBuilder();
            var depth = reader.Depth;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
                if (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.SignificantWhitespace || reader.NodeType == XmlNodeType.Whitespace || reader.NodeType == XmlNodeType.CDATA)
                    text.Append(reader.Value);
            }
            return text.ToString();
        }

        /// <summary>セルの見えている字。number は、数・日付か（寄せを決めていないセルを右に寄せる）。</summary>
        private static string CellText(XlsxBook book, string type, int style, string value, out bool number)
        {
            number = false;
            if (value == null) return string.Empty;
            switch (type)
            {
                case "s":
                {
                    var index = Whole(value, -1);
                    return index >= 0 && index < book.Strings.Count ? book.Strings[index] : string.Empty;
                }
                case "str":
                case "inlineStr":
                    return Unescape(value);
                case "b":
                    return value == "1" ? "TRUE" : "FALSE";
                case "e":
                    return value;
                case "d":
                    number = true;
                    return value;
                default:
                {
                    if (value.Length == 0) return string.Empty;
                    double parsed;
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return value;
                    number = true;
                    return XlsxFormat.Show(parsed, book.StyleOf(style).Format, book.Date1904);
                }
            }
        }

        // ---------------------------------------------------------------
        // 図形（drawing の XML）
        // ---------------------------------------------------------------

        /// <summary>列・行の左上までのピクセル（図形の場所を決める）。</summary>
        private static double Offset(XlsxSheet sheet, int index, bool column)
        {
            var sizes = column ? sheet.Widths : sheet.Heights;
            var standard = column ? sheet.DefaultWidth : sheet.DefaultHeight;
            double total = index * standard;
            foreach (var each in sizes)
                if (each.Key < index) total += each.Value - standard;
            return total;
        }

        private const double Emu = 9525;

        private static void ReadDrawing(ZipArchive zip, XlsxBook book, XlsxSheet sheet, string part)
        {
            var document = Load(zip, part);
            if (document == null || document.DocumentElement == null) return;
            var rels = Relations(zip, part);
            var names = new XmlNamespaceManager(document.NameTable);
            names.AddNamespace("xdr", SheetDrawNs);
            names.AddNamespace("a", DrawNs);
            foreach (XmlNode node in document.DocumentElement.ChildNodes)
            {
                var anchor = Unwrap(node as XmlElement);
                if (anchor == null || anchor.NamespaceURI != SheetDrawNs) continue;
                double x, y, width, height;
                if (anchor.LocalName == "twoCellAnchor")
                {
                    double x2, y2;
                    if (!Corner(sheet, anchor.SelectSingleNode("xdr:from", names), names, out x, out y) || !Corner(sheet, anchor.SelectSingleNode("xdr:to", names), names, out x2, out y2)) continue;
                    width = x2 - x;
                    height = y2 - y;
                }
                else if (anchor.LocalName == "oneCellAnchor")
                {
                    if (!Corner(sheet, anchor.SelectSingleNode("xdr:from", names), names, out x, out y)) continue;
                    var ext = anchor.SelectSingleNode("xdr:ext", names) as XmlElement;
                    if (ext == null) continue;
                    width = Number(ext.GetAttribute("cx"), 0) / Emu;
                    height = Number(ext.GetAttribute("cy"), 0) / Emu;
                }
                else if (anchor.LocalName == "absoluteAnchor")
                {
                    var pos = anchor.SelectSingleNode("xdr:pos", names) as XmlElement;
                    var ext = anchor.SelectSingleNode("xdr:ext", names) as XmlElement;
                    if (pos == null || ext == null) continue;
                    x = Number(pos.GetAttribute("x"), 0) / Emu;
                    y = Number(pos.GetAttribute("y"), 0) / Emu;
                    width = Number(ext.GetAttribute("cx"), 0) / Emu;
                    height = Number(ext.GetAttribute("cy"), 0) / Emu;
                }
                else continue;
                if (width < 0 || height < 0 || x < 0 || y < 0) continue;
                foreach (XmlNode child in anchor.ChildNodes)
                {
                    var element = Unwrap(child as XmlElement);
                    if (element == null || element.NamespaceURI != SheetDrawNs) continue;
                    if (sheet.Shapes.Count >= 5000) return;
                    AddShape(zip, book, sheet, rels, names, element, x, y, width, height, 1, 1, 0, 0, 0);
                }
            }
        }

        /// <summary>mc:AlternateContent なら、古い形（Fallback）の中身を選ぶ（無ければ Choice）。</summary>
        private static XmlElement Unwrap(XmlElement element)
        {
            if (element == null || element.NamespaceURI != CompatNs || element.LocalName != "AlternateContent") return element;
            XmlElement choice = null, fallback = null;
            foreach (XmlNode child in element.ChildNodes)
            {
                var each = child as XmlElement;
                if (each == null) continue;
                if (each.LocalName == "Fallback") fallback = each;
                else if (each.LocalName == "Choice" && choice == null) choice = each;
            }
            foreach (var holder in new[] { fallback, choice })
            {
                if (holder == null) continue;
                foreach (XmlNode child in holder.ChildNodes)
                    if (child is XmlElement) return (XmlElement)child;
            }
            return null;
        }

        private static bool Corner(XlsxSheet sheet, XmlNode node, XmlNamespaceManager names, out double x, out double y)
        {
            x = 0;
            y = 0;
            if (node == null) return false;
            var column = node.SelectSingleNode("xdr:col", names);
            var row = node.SelectSingleNode("xdr:row", names);
            if (column == null || row == null) return false;
            var c = Whole(column.InnerText, -1);
            var r = Whole(row.InnerText, -1);
            if (c < 0 || r < 0 || c > MaxColumns || r > MaxRows) return false;
            var columnOff = node.SelectSingleNode("xdr:colOff", names);
            var rowOff = node.SelectSingleNode("xdr:rowOff", names);
            x = Offset(sheet, c, true) + (columnOff != null ? Number(columnOff.InnerText, 0) / Emu : 0);
            y = Offset(sheet, r, false) + (rowOff != null ? Number(rowOff.InnerText, 0) / Emu : 0);
            return true;
        }

        /// <summary>
        /// 図形 1 つを足す。x・y・width・height は置く四角（グループの中なら、グループの四角）。
        /// scaleX・scaleY・childX・childY は、グループの中の座標（EMU）をシートのピクセルに直すもの（グループでなければ使わない）。depth はグループの深さ。
        /// </summary>
        private static void AddShape(ZipArchive zip, XlsxBook book, XlsxSheet sheet, Dictionary<string, string> rels, XmlNamespaceManager names, XmlElement element,
            double x, double y, double width, double height, double scaleX, double scaleY, double childX, double childY, int depth)
        {
            var inGroup = depth > 0;
            var properties = element.SelectSingleNode(element.LocalName == "grpSp" ? "xdr:grpSpPr" : "xdr:spPr", names) as XmlElement;
            var transform = properties != null ? properties.SelectSingleNode("a:xfrm", names) as XmlElement : null;
            if (element.LocalName == "graphicFrame") transform = element.SelectSingleNode("xdr:xfrm", names) as XmlElement;
            if (inGroup)
            {
                // グループの中の図形は、自分の xfrm（グループの中の座標）で場所が決まる
                if (transform == null) return;
                var off = transform.SelectSingleNode("a:off", names) as XmlElement;
                var ext = transform.SelectSingleNode("a:ext", names) as XmlElement;
                if (off == null || ext == null) return;
                var left = x + (Number(off.GetAttribute("x"), 0) - childX) * scaleX;
                var top = y + (Number(off.GetAttribute("y"), 0) - childY) * scaleY;
                width = Number(ext.GetAttribute("cx"), 0) * scaleX;
                height = Number(ext.GetAttribute("cy"), 0) * scaleY;
                x = left;
                y = top;
            }
            if (element.LocalName == "grpSp")
            {
                if (depth >= 8 || transform == null) return;
                var chOff = transform.SelectSingleNode("a:chOff", names) as XmlElement;
                var chExt = transform.SelectSingleNode("a:chExt", names) as XmlElement;
                if (chOff == null || chExt == null) return;
                var cx = Number(chExt.GetAttribute("cx"), 0);
                var cy = Number(chExt.GetAttribute("cy"), 0);
                if (cx <= 0 || cy <= 0) return;
                foreach (XmlNode child in element.ChildNodes)
                {
                    var each = Unwrap(child as XmlElement);
                    if (each == null || each.NamespaceURI != SheetDrawNs) continue;
                    if (each.LocalName == "nvGrpSpPr" || each.LocalName == "grpSpPr") continue;
                    if (sheet.Shapes.Count >= 5000) return;
                    AddShape(zip, book, sheet, rels, names, each, x, y, width, height, width / cx, height / cy, Number(chOff.GetAttribute("x"), 0), Number(chOff.GetAttribute("y"), 0), depth + 1);
                }
                return;
            }
            if (element.LocalName != "sp" && element.LocalName != "cxnSp" && element.LocalName != "pic" && element.LocalName != "graphicFrame") return;

            var shape = new XlsxShape { X = x, Y = y, Width = width, Height = height };
            var naming = element.SelectSingleNode("*/xdr:cNvPr", names) as XmlElement;
            shape.Name = naming != null ? naming.GetAttribute("name") : string.Empty;
            if (naming != null && IsTrue(naming.GetAttribute("hidden"))) return;
            var flipH = transform != null && IsTrue(transform.GetAttribute("flipH"));
            var flipV = transform != null && IsTrue(transform.GetAttribute("flipV"));

            if (element.LocalName == "graphicFrame")
            {
                shape.Kind = "chart";
                shape.Text = "グラフ（Tsuzuri では描けません。Excel で開くと見られます）";
                shape.Line = "#999999";
                shape.Align = 'c';
                shape.VAlign = 'c';
                sheet.Shapes.Add(shape);
                return;
            }
            if (element.LocalName == "pic")
            {
                shape.Kind = "image";
                var blip = element.SelectSingleNode("xdr:blipFill/a:blip", names) as XmlElement;
                string target;
                if (blip != null && rels.TryGetValue(blip.GetAttribute("embed", RelNs), out target))
                {
                    var lower = target.ToLowerInvariant();
                    if (lower.EndsWith(".png") || lower.EndsWith(".jpg") || lower.EndsWith(".jpeg") || lower.EndsWith(".gif") || lower.EndsWith(".bmp") || lower.EndsWith(".tif") || lower.EndsWith(".tiff"))
                        shape.Image = Bytes(zip, target, 50L * 1024 * 1024);
                }
                if (shape.Image == null)
                {
                    shape.Text = "画像（Tsuzuri では描けない形）";
                    shape.Line = "#999999";
                    shape.Align = 'c';
                    shape.VAlign = 'c';
                }
                sheet.Shapes.Add(shape);
                return;
            }

            var geometry = properties != null ? properties.SelectSingleNode("a:prstGeom", names) as XmlElement : null;
            var preset = geometry != null ? geometry.GetAttribute("prst") : string.Empty;
            var connector = element.LocalName == "cxnSp" || preset == "line" || preset.IndexOf("Connector", StringComparison.Ordinal) >= 0;
            var textBox = element.SelectSingleNode("xdr:nvSpPr/xdr:cNvSpPr[@txBox='1']", names) != null;
            var styleNode = element.SelectSingleNode("xdr:style", names);

            // 線: spPr の ln。書いていなければ、図形のスタイル（style の lnRef）の色
            var line = properties != null ? properties.SelectSingleNode("a:ln", names) as XmlElement : null;
            var lineOff = line != null && line.SelectSingleNode("a:noFill", names) != null;
            if (!lineOff)
            {
                shape.Line = line != null ? DrawColor(line.SelectSingleNode("a:solidFill", names), names, book.Theme) : null;
                if (shape.Line == null && styleNode != null) shape.Line = StyleColor(styleNode.SelectSingleNode("a:lnRef", names) as XmlElement, names, book.Theme);
                if (shape.Line == null && (connector || (!textBox && styleNode == null && line != null))) shape.Line = "#000000";
                if (line != null && line.HasAttribute("w")) shape.LineWidth = Math.Max(0.5, Math.Min(20, Number(line.GetAttribute("w"), Emu) / Emu));
                var dash = line != null ? line.SelectSingleNode("a:prstDash", names) as XmlElement : null;
                shape.Dash = dash != null && dash.GetAttribute("val") != "solid";
            }

            if (connector)
            {
                shape.Kind = "line";
                shape.X1 = flipH ? x + width : x;
                shape.Y1 = flipV ? y + height : y;
                shape.X2 = flipH ? x : x + width;
                shape.Y2 = flipV ? y : y + height;
                var head = line != null ? line.SelectSingleNode("a:headEnd", names) as XmlElement : null;
                var tail = line != null ? line.SelectSingleNode("a:tailEnd", names) as XmlElement : null;
                shape.ArrowStart = head != null && head.GetAttribute("type").Length > 0 && head.GetAttribute("type") != "none";
                shape.ArrowEnd = tail != null && tail.GetAttribute("type").Length > 0 && tail.GetAttribute("type") != "none";
                if (shape.Line == null) shape.Line = "#000000";
                sheet.Shapes.Add(shape);
                return;
            }

            shape.Kind = textBox ? "text" : preset == "rect" || preset.Length == 0 ? "rect" : preset == "ellipse" ? "ellipse" : preset == "roundRect" || preset == "flowChartAlternateProcess" ? "round" : "other";
            // 塗り: spPr の solidFill。noFill なら無し。書いていなければ、図形のスタイル（style の fillRef）の色
            if (properties != null && properties.SelectSingleNode("a:noFill", names) == null)
            {
                shape.Fill = DrawColor(properties.SelectSingleNode("a:solidFill", names), names, book.Theme);
                if (shape.Fill == null && properties.SelectSingleNode("a:gradFill", names) != null)
                    shape.Fill = DrawColor(properties.SelectSingleNode("a:gradFill/a:gsLst/a:gs", names), names, book.Theme);
                if (shape.Fill == null && styleNode != null && properties.SelectSingleNode("a:solidFill|a:gradFill|a:pattFill|a:blipFill", names) == null)
                    shape.Fill = StyleColor(styleNode.SelectSingleNode("a:fillRef", names) as XmlElement, names, book.Theme);
            }

            // 字
            var body = element.SelectSingleNode("xdr:txBody", names);
            if (body != null)
            {
                var text = new StringBuilder();
                var first = true;
                foreach (XmlNode paragraph in body.SelectNodes("a:p", names))
                {
                    if (!first) text.Append('\n');
                    first = false;
                    foreach (XmlNode run in paragraph.ChildNodes)
                    {
                        if (run.LocalName == "r" || run.LocalName == "fld")
                        {
                            var t = run.SelectSingleNode("a:t", names);
                            if (t != null) text.Append(t.InnerText);
                        }
                        else if (run.LocalName == "br") text.Append('\n');
                    }
                }
                shape.Text = text.ToString().TrimEnd('\n');
                var runProperties = body.SelectSingleNode("a:p/a:r/a:rPr", names) as XmlElement;
                if (runProperties != null)
                {
                    if (runProperties.HasAttribute("sz")) shape.TextSize = Math.Max(1, Math.Min(400, Number(runProperties.GetAttribute("sz"), 1100) / 100));
                    shape.TextColor = DrawColor(runProperties.SelectSingleNode("a:solidFill", names), names, book.Theme);
                }
                if (shape.TextColor == null && styleNode != null) shape.TextColor = StyleColor(styleNode.SelectSingleNode("a:fontRef", names) as XmlElement, names, book.Theme);
                var paragraphProperties = body.SelectSingleNode("a:p/a:pPr", names) as XmlElement;
                var align = paragraphProperties != null ? paragraphProperties.GetAttribute("algn") : string.Empty;
                shape.Align = align == "ctr" ? 'c' : align == "r" ? 'r' : 'l';
                var bodyProperties = body.SelectSingleNode("a:bodyPr", names) as XmlElement;
                var anchor = bodyProperties != null ? bodyProperties.GetAttribute("anchor") : string.Empty;
                shape.VAlign = anchor == "ctr" ? 'c' : anchor == "b" ? 'b' : 't';
            }
            sheet.Shapes.Add(shape);
        }

        /// <summary>図形の色（solidFill の中の srgbClr・schemeClr・sysClr）を「#RRGGBB」に。明るさの変え（lumMod・lumOff・tint・shade）はおおよそ。</summary>
        private static string DrawColor(XmlNode holder, XmlNamespaceManager names, string[] theme)
        {
            if (holder == null) return null;
            foreach (XmlNode child in holder.ChildNodes)
            {
                var element = child as XmlElement;
                if (element == null) continue;
                string hex = null;
                if (element.LocalName == "srgbClr") hex = Hex(element.GetAttribute("val"));
                else if (element.LocalName == "sysClr") hex = Hex(element.GetAttribute("lastClr"));
                else if (element.LocalName == "schemeClr") hex = SchemeColor(element.GetAttribute("val"), theme);
                else if (element.LocalName == "prstClr") hex = element.GetAttribute("val") == "white" ? "FFFFFF" : element.GetAttribute("val") == "black" ? "000000" : null;
                if (hex == null) continue;
                foreach (XmlNode change in element.ChildNodes)
                {
                    var each = change as XmlElement;
                    if (each == null) continue;
                    var amount = Number(each.GetAttribute("val"), 100000) / 100000;
                    if (each.LocalName == "lumMod" || each.LocalName == "shade") hex = Tint(hex, -(1 - Math.Max(0, Math.Min(1, amount))));
                    else if (each.LocalName == "lumOff") hex = Tint(hex, Math.Max(0, Math.Min(1, amount)));
                    else if (each.LocalName == "tint") hex = Tint(hex, 1 - Math.Max(0, Math.Min(1, amount)));
                }
                return "#" + hex;
            }
            return null;
        }

        /// <summary>図形のスタイルの色（lnRef・fillRef・fontRef。idx が 0 なら「無し」）。</summary>
        private static string StyleColor(XmlElement reference, XmlNamespaceManager names, string[] theme)
        {
            if (reference == null) return null;
            if (reference.HasAttribute("idx") && (reference.GetAttribute("idx") == "0" || reference.GetAttribute("idx") == "none")) return null;
            return DrawColor(reference, names, theme);
        }

        private static string SchemeColor(string name, string[] theme)
        {
            switch (name)
            {
                case "dk1": case "tx1": return theme[0];
                case "lt1": case "bg1": return theme[1];
                case "dk2": case "tx2": return theme[2];
                case "lt2": case "bg2": return theme[3];
                case "accent1": return theme[4];
                case "accent2": return theme[5];
                case "accent3": return theme[6];
                case "accent4": return theme[7];
                case "accent5": return theme[8];
                case "accent6": return theme[9];
                case "hlink": return theme[10];
                case "folHlink": return theme[11];
                default: return null;
            }
        }
    }
}
