using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using ExcelNumberFormat;

namespace Tsuzuri.Office
{
    /// <summary>
    /// Excel のセルの数を、表示の形（#,##0・0%・yyyy/m/d など）で字にする（2026-12-16。XlsxFile から）。
    /// 形の読み取りは ExcelNumberFormat に任せ、それが読めない日本語の書き方（曜日の aaa・和暦の ggge）だけ、先にこちらで字に置き換える。
    /// 読めない形は、形を付けない字（標準）で出す（見えなくなるより、値が見えるほうがよい）。
    /// </summary>
    internal static class XlsxFormat
    {
        /// <summary>曜日・区切りの文化（試験で替える）。</summary>
        public static CultureInfo Culture = CultureInfo.CurrentCulture;

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, NumberFormat> Cache = new Dictionary<string, NumberFormat>(StringComparer.Ordinal);

        /// <summary>番号で決まっている形（styles.xml に書かれない）。日付は日本の並び（年/月/日）。</summary>
        public static string BuiltIn(int id)
        {
            switch (id)
            {
                case 0: return "General";
                case 1: return "0";
                case 2: return "0.00";
                case 3: return "#,##0";
                case 4: return "#,##0.00";
                case 5: return "\"¥\"#,##0;\"¥\"-#,##0";
                case 6: return "\"¥\"#,##0;[Red]\"¥\"-#,##0";
                case 7: return "\"¥\"#,##0.00;\"¥\"-#,##0.00";
                case 8: return "\"¥\"#,##0.00;[Red]\"¥\"-#,##0.00";
                case 9: return "0%";
                case 10: return "0.00%";
                case 11: return "0.00E+00";
                case 12: return "# ?/?";
                case 13: return "# ??/??";
                case 14: return "yyyy/m/d";
                case 15: return "d-mmm-yy";
                case 16: return "d-mmm";
                case 17: return "mmm-yy";
                case 18: return "h:mm AM/PM";
                case 19: return "h:mm:ss AM/PM";
                case 20: return "h:mm";
                case 21: return "h:mm:ss";
                case 22: return "yyyy/m/d h:mm";
                case 27: case 28: case 29: case 50: case 51: case 54: case 57: return "ge.m.d";
                case 30: return "m/d/yy";
                case 31: return "yyyy\"年\"m\"月\"d\"日\"";
                case 32: return "h\"時\"mm\"分\"";
                case 33: return "h\"時\"mm\"分\"ss\"秒\"";
                case 34: return "yyyy\"年\"m\"月\"";
                case 35: return "m\"月\"d\"日\"";
                case 36: return "ge.m.d";
                case 37: return "#,##0;-#,##0";
                case 38: return "#,##0;[Red]-#,##0";
                case 39: return "#,##0.00;-#,##0.00";
                case 40: return "#,##0.00;[Red]-#,##0.00";
                case 45: return "mm:ss";
                case 46: return "[h]:mm:ss";
                case 47: return "mm:ss.0";
                case 48: return "##0.0E+0";
                case 49: return "@";
                case 52: case 55: return "yyyy\"年\"m\"月\"";
                case 53: case 56: return "m\"月\"d\"日\"";
                case 58: return "ggge\"年\"m\"月\"d\"日\"";
                default: return "General";
            }
        }

        /// <summary>形を付けない数（標準）。11 桁までは普通に、それより大きい・小さいものは指数で。</summary>
        public static string General(double value)
        {
            if (value == Math.Floor(value) && Math.Abs(value) < 1e11) return value.ToString("0", CultureInfo.InvariantCulture);
            var text = value.ToString("G10", CultureInfo.InvariantCulture);
            return text;
        }

        /// <summary>数を、その形の字にする。</summary>
        public static string Show(double value, string format, bool date1904)
        {
            if (string.IsNullOrEmpty(format) || format == "@" || string.Equals(format, "General", StringComparison.OrdinalIgnoreCase)) return General(value);
            try
            {
                var date = ToDate(value, date1904);
                var code = Japanese(format, date);
                NumberFormat parsed;
                lock (Gate)
                {
                    if (!Cache.TryGetValue(code, out parsed))
                    {
                        if (Cache.Count > 5000) Cache.Clear();
                        parsed = new NumberFormat(code);
                        Cache[code] = parsed;
                    }
                }
                if (!parsed.IsValid) return General(value);
                if (parsed.IsDateTimeFormat)
                {
                    if (!date.HasValue) return General(value);
                    return parsed.Format(date.Value, Culture);
                }
                return parsed.Format(value, Culture);
            }
            catch (Exception)
            {
                return General(value);
            }
        }

        /// <summary>数を日付に（Excel の日付は 1900 年 1 月 1 日を 1 とする日数。日付にならない数は null）。</summary>
        public static DateTime? ToDate(double value, bool date1904)
        {
            if (date1904) value += 1462;
            if (value < 0 || value >= 2958466) return null;
            try
            {
                // Excel は 1900 年 2 月 29 日（無い日）を数えているので、それより前は 1 日ずれる
                return DateTime.FromOADate(value < 60 ? value + 1 : value);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static readonly string[] Weekdays = { "日", "月", "火", "水", "木", "金", "土" };

        /// <summary>
        /// 日本語の書き方を、ExcelNumberFormat が読める形にする: 頭の [$-411] などを取る・曜日（aaa・aaaa）と和暦（g・gg・ggg・e・ee）を、その日付の字（引用符で囲む）に置き換える。
        /// 引用符の中と \ の次の字には触らない。和暦・曜日の字が無ければ、そのまま返す。
        /// </summary>
        internal static string Japanese(string format, DateTime? date)
        {
            // 頭の言語の指定（[$-411]・[$-F800] など。通貨の記号の無いもの）を取る
            var code = format;
            while (code.StartsWith("[$-", StringComparison.Ordinal))
            {
                var end = code.IndexOf(']');
                if (end < 0) break;
                var tag = code.Substring(3, end - 3);
                code = code.Substring(end + 1);
                // システムの長い日付・時刻（中身が飾りのもの）
                if (tag.StartsWith("F800", StringComparison.OrdinalIgnoreCase)) return "yyyy\"年\"m\"月\"d\"日\"";
                if (tag.StartsWith("F400", StringComparison.OrdinalIgnoreCase)) return "h:mm:ss";
            }
            code = code.Replace("[DBNum1]", string.Empty).Replace("[DBNum2]", string.Empty).Replace("[DBNum3]", string.Empty);
            if (code.IndexOf("aaa", StringComparison.OrdinalIgnoreCase) < 0 && code.IndexOf('g') < 0 && code.IndexOf('G') < 0) return code;
            if (string.Equals(code, "General", StringComparison.OrdinalIgnoreCase)) return code;
            var result = new StringBuilder();
            var era = date.HasValue ? Era(date.Value) : null;
            for (var i = 0; i < code.Length; i++)
            {
                var each = code[i];
                if (each == '"')
                {
                    var close = code.IndexOf('"', i + 1);
                    if (close < 0) close = code.Length - 1;
                    result.Append(code, i, close - i + 1);
                    i = close;
                    continue;
                }
                if (each == '\\' && i + 1 < code.Length)
                {
                    result.Append(each).Append(code[i + 1]);
                    i++;
                    continue;
                }
                if (each == '[')
                {
                    var close = code.IndexOf(']', i);
                    if (close < 0) close = code.Length - 1;
                    result.Append(code, i, close - i + 1);
                    i = close;
                    continue;
                }
                var lower = char.ToLowerInvariant(each);
                if (lower == 'a' || lower == 'g' || lower == 'e')
                {
                    var count = 1;
                    while (i + count < code.Length && char.ToLowerInvariant(code[i + count]) == lower) count++;
                    string put = null;
                    if (lower == 'a' && count >= 3 && date.HasValue) put = Weekdays[(int)date.Value.DayOfWeek] + (count >= 4 ? "曜日" : string.Empty);
                    else if (lower == 'g' && era != null) put = count >= 3 ? era.Item1 : count == 2 ? era.Item1.Substring(0, 1) : era.Item2;
                    else if (lower == 'e' && era != null) put = count >= 2 ? era.Item3.ToString("00", CultureInfo.InvariantCulture) : era.Item3.ToString(CultureInfo.InvariantCulture);
                    if (put != null)
                    {
                        result.Append('"').Append(put).Append('"');
                        i += count - 1;
                        continue;
                    }
                }
                result.Append(each);
            }
            return result.ToString();
        }

        /// <summary>和暦（元号の名前・ローマ字の頭文字・年）。明治より前は null。</summary>
        private static Tuple<string, string, int> Era(DateTime date)
        {
            if (date >= new DateTime(2019, 5, 1)) return Tuple.Create("令和", "R", date.Year - 2018);
            if (date >= new DateTime(1989, 1, 8)) return Tuple.Create("平成", "H", date.Year - 1988);
            if (date >= new DateTime(1926, 12, 25)) return Tuple.Create("昭和", "S", date.Year - 1925);
            if (date >= new DateTime(1912, 7, 30)) return Tuple.Create("大正", "T", date.Year - 1911);
            if (date >= new DateTime(1868, 1, 25)) return Tuple.Create("明治", "M", date.Year - 1867);
            return null;
        }
    }
}
