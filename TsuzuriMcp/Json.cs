using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TsuzuriMcp
{
    /// <summary>
    /// 小さな JSON の読み書き（MCP の頼みと答えだけに使う。.NET Framework 4.8 と、Mac の試験の .NET 8 の両方で同じに動くよう、部品に頼らない）。
    /// 読むと、オブジェクトは Dictionary&lt;string, object&gt;、配列は List&lt;object&gt;、数は double、ほかは string・bool・null。
    /// </summary>
    public static class Json
    {
        public static object Parse(string text)
        {
            var at = 0;
            var value = ReadValue(text, ref at);
            SkipSpace(text, ref at);
            if (at != text.Length) throw new FormatException("JSON の後ろに余計なものがある");
            return value;
        }

        private static void SkipSpace(string text, ref int at)
        {
            while (at < text.Length && (text[at] == ' ' || text[at] == '\t' || text[at] == '\r' || text[at] == '\n')) at++;
        }

        private static object ReadValue(string text, ref int at)
        {
            SkipSpace(text, ref at);
            if (at >= text.Length) throw new FormatException("JSON が途中で終わった");
            var c = text[at];
            if (c == '{')
            {
                at++;
                var map = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipSpace(text, ref at);
                if (at < text.Length && text[at] == '}') { at++; return map; }
                while (true)
                {
                    SkipSpace(text, ref at);
                    if (at >= text.Length || text[at] != '"') throw new FormatException("名前が無い");
                    var key = ReadString(text, ref at);
                    SkipSpace(text, ref at);
                    if (at >= text.Length || text[at] != ':') throw new FormatException(": が無い");
                    at++;
                    map[key] = ReadValue(text, ref at);
                    SkipSpace(text, ref at);
                    if (at < text.Length && text[at] == ',') { at++; continue; }
                    if (at < text.Length && text[at] == '}') { at++; return map; }
                    throw new FormatException("} が無い");
                }
            }
            if (c == '[')
            {
                at++;
                var list = new List<object>();
                SkipSpace(text, ref at);
                if (at < text.Length && text[at] == ']') { at++; return list; }
                while (true)
                {
                    list.Add(ReadValue(text, ref at));
                    SkipSpace(text, ref at);
                    if (at < text.Length && text[at] == ',') { at++; continue; }
                    if (at < text.Length && text[at] == ']') { at++; return list; }
                    throw new FormatException("] が無い");
                }
            }
            if (c == '"') return ReadString(text, ref at);
            if (Word(text, ref at, "true")) return true;
            if (Word(text, ref at, "false")) return false;
            if (Word(text, ref at, "null")) return null;
            var start = at;
            while (at < text.Length && "+-0123456789.eE".IndexOf(text[at]) >= 0) at++;
            double number;
            if (at == start || !double.TryParse(text.Substring(start, at - start), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                throw new FormatException("読めない値");
            return number;
        }

        private static bool Word(string text, ref int at, string word)
        {
            if (string.CompareOrdinal(text, at, word, 0, word.Length) != 0) return false;
            at += word.Length;
            return true;
        }

        private static string ReadString(string text, ref int at)
        {
            at++;   // "
            var builder = new StringBuilder();
            while (at < text.Length)
            {
                var c = text[at++];
                if (c == '"') return builder.ToString();
                if (c != '\\') { builder.Append(c); continue; }
                if (at >= text.Length) break;
                var e = text[at++];
                switch (e)
                {
                    case '"': builder.Append('"'); break;
                    case '\\': builder.Append('\\'); break;
                    case '/': builder.Append('/'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'u':
                        if (at + 4 > text.Length) throw new FormatException("\\u が途中で終わった");
                        builder.Append((char)int.Parse(text.Substring(at, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        at += 4;
                        break;
                    default: throw new FormatException("知らない \\ の書き方");
                }
            }
            throw new FormatException("文字列が閉じていない");
        }

        public static string Write(object value)
        {
            var builder = new StringBuilder();
            Write(builder, value);
            return builder.ToString();
        }

        private static void Write(StringBuilder builder, object value)
        {
            if (value == null) { builder.Append("null"); return; }
            var text = value as string;
            if (text != null) { WriteString(builder, text); return; }
            if (value is bool) { builder.Append((bool)value ? "true" : "false"); return; }
            if (value is int || value is long || value is double)
            {
                builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }
            var map = value as IDictionary<string, object>;
            if (map != null)
            {
                builder.Append('{');
                var first = true;
                foreach (var pair in map)
                {
                    if (!first) builder.Append(',');
                    first = false;
                    WriteString(builder, pair.Key);
                    builder.Append(':');
                    Write(builder, pair.Value);
                }
                builder.Append('}');
                return;
            }
            var list = value as IEnumerable;
            if (list != null)
            {
                builder.Append('[');
                var first = true;
                foreach (var item in list)
                {
                    if (!first) builder.Append(',');
                    first = false;
                    Write(builder, item);
                }
                builder.Append(']');
                return;
            }
            throw new ArgumentException("JSON にできない値: " + value.GetType().Name);
        }

        private static void WriteString(StringBuilder builder, string text)
        {
            builder.Append('"');
            foreach (var c in text)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (c < 0x20) builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else builder.Append(c);
                        break;
                }
            }
            builder.Append('"');
        }
    }
}
