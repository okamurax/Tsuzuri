using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Office
{
    /// <summary>
    /// Excel のシートの図形を、図エディタの図（JSON。Tsuzuri/Ai/drawing-format.md の形）に写す（2026-12-16。利用者の希望: 図形は図エディタで開けるとよい）。
    /// 写すのは四角・丸・線（矢印・点線）・文字の箱。角の丸い四角・知らない形は四角に、グラフは「グラフ」と書いた四角にする。画像は写さない（数だけ返す）。
    /// 長さは、Excel のピクセル（96 dpi）を mm にする。図が幅 160mm より広ければ unit を上げ、字と線の太さが図形に対して同じ大きさに見えるよう割る。
    /// 画面に頼らない（tools/xlsx-check で確かめる）。
    /// </summary>
    internal static class XlsxDrawing
    {
        private const double MmPerPixel = 25.4 / 96;
        private const double Margin = 5;

        /// <summary>写せる図形があるか（画像だけ・図形なしなら false）。</summary>
        public static bool Any(XlsxSheet sheet)
        {
            return sheet.Shapes.Any(shape => shape.Kind != "image");
        }

        /// <summary>図の JSON。写せる図形が無ければ null。images は、写さなかった画像の数。</summary>
        public static string ToJson(XlsxSheet sheet, out int images)
        {
            images = sheet.Shapes.Count(shape => shape.Kind == "image");
            var shapes = sheet.Shapes.Where(shape => shape.Kind != "image").Take(2000).ToList();
            if (shapes.Count == 0) return null;
            var left = shapes.Min(shape => shape.X);
            var top = shapes.Min(shape => shape.Y);
            var right = shapes.Max(shape => shape.X + shape.Width);
            var bottom = shapes.Max(shape => shape.Y + shape.Height);
            var width = Math.Max(160, (right - left) * MmPerPixel + Margin * 2);
            var height = Math.Max(20, (bottom - top) * MmPerPixel + Margin * 2);
            // 高さは幅の 10 倍まで（図エディタの決まり）。縦に長い図は、幅を広げて収める
            if (height > width * 10) width = height / 10;
            var unit = width / 160;
            Func<double, string> n = value => Math.Round(value, 2).ToString(CultureInfo.InvariantCulture);
            Func<double, string> px = value => n((value - left) * MmPerPixel + Margin);
            Func<double, string> py = value => n((value - top) * MmPerPixel + Margin);

            var json = new StringBuilder();
            json.Append("{\n  \"kind\": \"markdown-editor-drawing\",\n  \"version\": 3,\n");
            json.Append("  \"boardX\": 0, \"boardY\": 0, \"boardWidth\": ").Append(n(width)).Append(", \"boardHeight\": ").Append(n(height)).Append(",\n");
            json.Append("  \"unit\": ").Append(n(unit)).Append(",\n  \"shapes\": [\n");
            var id = 0;
            foreach (var shape in shapes)
            {
                if (id > 0) json.Append(",\n");
                id++;
                json.Append("    { ");
                var size = n(Math.Max(1, shape.TextSize / unit));
                var lineWidth = n(Math.Max(0.05, shape.LineWidth * MmPerPixel / unit));
                if (shape.Kind == "line")
                {
                    json.Append("\"type\": \"line\", \"id\": \"s").Append(id).Append("\", \"x1\": ").Append(px(shape.X1)).Append(", \"y1\": ").Append(py(shape.Y1))
                        .Append(", \"x2\": ").Append(px(shape.X2)).Append(", \"y2\": ").Append(py(shape.Y2)).Append(", \"lineWidth\": ").Append(lineWidth);
                    if (shape.Dash) json.Append(", \"dash\": true");
                    if (shape.ArrowStart) json.Append(", \"arrowStart\": true");
                    if (shape.ArrowEnd) json.Append(", \"arrowEnd\": true");
                }
                else if (shape.Kind == "text" && shape.Fill == null && shape.Line == null)
                {
                    // 枠も塗りも無い文字の箱は、文字だけ
                    json.Append("\"type\": \"text\", \"id\": \"s").Append(id).Append("\", \"x1\": ").Append(px(shape.X)).Append(", \"y1\": ").Append(py(shape.Y))
                        .Append(", \"text\": ").Append(Quote(shape.Text ?? string.Empty)).Append(", \"size\": ").Append(size);
                }
                else
                {
                    json.Append("\"type\": \"").Append(shape.Kind == "ellipse" ? "ellipse" : "rect").Append("\", \"id\": \"s").Append(id).Append("\", \"x1\": ").Append(px(shape.X)).Append(", \"y1\": ").Append(py(shape.Y))
                        .Append(", \"x2\": ").Append(px(shape.X + shape.Width)).Append(", \"y2\": ").Append(py(shape.Y + shape.Height));
                    var text = shape.Kind == "chart" ? "グラフ" : shape.Text;
                    if (!string.IsNullOrEmpty(text)) json.Append(", \"text\": ").Append(Quote(text)).Append(", \"size\": ").Append(size);
                    if (shape.Fill != null) json.Append(", \"fill\": ").Append(Quote(shape.Fill));
                    json.Append(", \"lineWidth\": ").Append(lineWidth);
                    if (shape.Dash) json.Append(", \"dash\": true");
                }
                json.Append(" }");
            }
            json.Append("\n  ]\n}\n");
            return json.ToString();
        }

        private static string Quote(string value)
        {
            var text = new StringBuilder("\"");
            foreach (var each in value)
            {
                if (each == '"') text.Append("\\\"");
                else if (each == '\\') text.Append("\\\\");
                else if (each == '\n') text.Append("\\n");
                else if (each == '\r') continue;
                else if (each == '\t') text.Append("\\t");
                else if (each < 0x20 || each == (char)0x2028 || each == (char)0x2029) text.Append("\\u").Append(((int)each).ToString("x4", CultureInfo.InvariantCulture));
                else text.Append(each);
            }
            return text.Append('"').ToString();
        }
    }
}
