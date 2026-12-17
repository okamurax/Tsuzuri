using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Tsuzuri.Office
{
    /// <summary>
    /// CSV のファイル（.csv）を読んで、Excel ビューワーが描ける形（シート 1 枚のブック）にする（2026-12-16。利用者の希望: Excel のファイルだけでなく CSV も Excel ビューワーで）。
    /// 読むだけ。書く口は無い。
    /// ・区切りはコンマ。二重引用符で囲んだ欄の中のコンマ・改行・「""」（引用符 1 つ）を読む。行の終わりは CRLF・LF・CR のどれでも
    /// ・文字コードは、BOM があればそれ（UTF-8・UTF-16）。無ければ、UTF-8 として正しければ UTF-8、そうでなければ Shift_JIS
    /// ・欄の字は、ファイルに書いてあるとおりに出す（Excel のように、頭の 0 を落としたり、日付に直したりしない）。数に見える欄は右に寄せるだけ
    /// 画面に頼らないので、tools/xlsx-check.sh で確かめる。
    /// </summary>
    internal static class CsvSheet
    {
        public static bool IsCsvFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                return string.Equals(System.IO.Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>ファイルの中身から読む。name はシートの名前（ファイルの名前）。読めなければ XlsxProblem。</summary>
        public static XlsxBook Open(byte[] bytes, string name)
        {
            return Open(Decode(bytes), name);
        }

        /// <summary>文字にする（BOM・UTF-8・Shift_JIS）。</summary>
        internal static string Decode(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (ArgumentException)
            {
                // UTF-8 として正しくない: Shift_JIS（読めない字は置き換える。見るだけなので、開けないよりよい）
            }
            try
            {
                return Encoding.GetEncoding(932).GetString(bytes);
            }
            catch (Exception)
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }

        internal static XlsxBook Open(string text, string name)
        {
            var sheet = new XlsxSheet { Name = string.IsNullOrEmpty(name) ? "CSV" : name };
            var widths = new List<double>();
            var texts = new List<string>();
            var field = new StringBuilder();
            long cells = 0;
            var row = 0;
            var quoted = false;      // 引用符の中
            var wasQuoted = false;   // この欄は引用符で始まった（空でも欄として数える）
            var any = false;         // この行に何か（字か区切り）があった

            Action endField = () =>
            {
                texts.Add(field.ToString());
                field.Length = 0;
                wasQuoted = false;
            };
            Action endRow = () =>
            {
                if (any || texts.Count > 0)
                {
                    if (row >= XlsxFile.MaxRows) throw new XlsxProblem("行が多すぎます（" + XlsxFile.MaxRows + " 行まで）。Excel で開いてください");
                    if (texts.Count > XlsxFile.MaxColumns) throw new XlsxProblem("列が多すぎます（" + XlsxFile.MaxColumns + " 列まで）。Excel で開いてください");
                    // 空の欄はセルにしない（字のある欄だけ）
                    var count = 0;
                    for (var i = 0; i < texts.Count; i++)
                        if (texts[i].Length > 0) count++;
                    cells += count;
                    if (cells > XlsxFile.MaxCells) throw new XlsxProblem("セルが多すぎます（" + XlsxFile.MaxCells + " 個まで）。Excel で開いてください");
                    if (count > 0)
                    {
                        var made = new XlsxRow { Columns = new int[count], Texts = new string[count], Styles = new int[count], Numeric = new bool[count] };
                        var at = 0;
                        for (var i = 0; i < texts.Count; i++)
                        {
                            if (texts[i].Length == 0) continue;
                            made.Columns[at] = i;
                            made.Texts[at] = texts[i];
                            made.Numeric[at] = LooksNumeric(texts[i]);
                            at++;
                            // 列の幅は、初めの 2000 行の字の長さから
                            if (row < 2000)
                            {
                                while (widths.Count <= i) widths.Add(0);
                                var width = Measure(texts[i]);
                                if (width > widths[i]) widths[i] = width;
                            }
                        }
                        sheet.Cells[row] = made;
                    }
                    if (texts.Count > sheet.Columns) sheet.Columns = texts.Count;
                }
                row++;
                texts.Clear();
                any = false;
            };

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quoted)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else quoted = false;
                    }
                    else field.Append(c);
                    continue;
                }
                if (c == '"' && field.Length == 0 && !wasQuoted)
                {
                    quoted = true;
                    wasQuoted = true;
                    any = true;
                }
                else if (c == ',')
                {
                    endField();
                    any = true;
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (any || field.Length > 0) endField();
                    endRow();
                }
                else
                {
                    field.Append(c);
                    any = true;
                }
            }
            // 終わりに改行の無い最後の行
            if (any || field.Length > 0)
            {
                endField();
                endRow();
            }
            // 終わりの空の行は数えない
            var last = -1;
            foreach (var key in sheet.Cells.Keys)
                if (key > last) last = key;
            sheet.Rows = last + 1;

            for (var i = 0; i < widths.Count; i++)
                if (widths[i] > sheet.DefaultWidth) sheet.Widths[i] = Math.Min(widths[i], 420);

            var book = new XlsxBook();
            book.Sheets.Add(sheet);
            book.SheetParts.Add(null);
            book.Loaded.Add(true);
            return book;
        }

        /// <summary>数に見えるか（右に寄せるだけ。字は変えない）。頭が 0 の番号（0123）・電話番号・日付は数にしない。</summary>
        internal static bool LooksNumeric(string text)
        {
            if (text.Length == 0 || text.Length > 30) return false;
            var start = text[0] == '-' || text[0] == '+' ? 1 : 0;
            if (start >= text.Length) return false;
            var digits = 0;
            var dot = false;
            for (var i = start; i < text.Length; i++)
            {
                var c = text[i];
                if (c >= '0' && c <= '9') digits++;
                else if (c == '.' && !dot) dot = true;
                else if (c == ',' && i > start && i + 1 < text.Length)
                {
                    // 桁区切り
                }
                else return false;
            }
            if (digits == 0) return false;
            // 頭の 0 は、0 だけ・0.x のとき以外は番号とみる
            if (text[start] == '0' && text.Length > start + 1 && text[start + 1] != '.') return false;
            double value;
            return double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>字の幅の見積もり（ピクセル。半角は 7、全角は 13。改行のある欄は長い行で）。</summary>
        private static double Measure(string text)
        {
            double best = 0, width = 0;
            foreach (var c in text)
            {
                if (c == '\n' || c == '\r')
                {
                    if (width > best) best = width;
                    width = 0;
                    continue;
                }
                width += c < 0x2E80 && !(c >= 0xFF01 && c <= 0xFF60) ? 7 : 13;
            }
            if (width > best) best = width;
            return best + 12;
        }
    }
}
