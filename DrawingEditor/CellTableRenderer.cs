using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DrawingEditor
{
    /// <summary>
    /// 図に置く表（CellTable）を描く（2026-12-14）。画面（図エディタ）と画像（書き出し）で同じ描き方を使う。
    /// 描くのは塗り・罫線・字だけ（罫線の無い所の、画面のうすい区切りの線は、図エディタが別に描く。画像には出ない）。
    /// 呼ぶ側が mm から画面への拡大を DrawingContext に入れておく。
    /// </summary>
    internal static class CellTableRenderer
    {
        /// <summary>セルの中の字の、左右と上下の余白（紙の上の mm）。</summary>
        public const double PadX = 1.0;
        public const double PadY = 0.4;

        public static double SizeOf(CellData cell)
        {
            return cell != null && cell.Size > 0 ? cell.Size : Geometry.DefaultTextSize;
        }

        /// <summary>セル（結合していれば結合した範囲）の四角（図の mm）。</summary>
        public static Rect RectOf(CellTable table, CellRange area)
        {
            var left = table.LeftOf(area.C1);
            var top = table.TopOf(area.R1);
            return new Rect(left, top, Math.Max(0, table.LeftOf(area.C2 + 1) - left), Math.Max(0, table.TopOf(area.R2 + 1) - top));
        }

        public static Rect RectOf(CellTable table, CellData cell)
        {
            return RectOf(table, new CellRange(cell.Row, cell.Col, cell.LastRow, cell.LastCol));
        }

        /// <param name="area">描く範囲（図の mm。これにかからないセルは描かない）。</param>
        /// <param name="skipText">字を描かないセル（打っている途中のセル。打つ欄が上に重なる）。</param>
        public static void Draw(DrawingContext dc, CellTable table, Brush ink, double unit, Rect area, CellData skipText)
        {
            if (table == null || table.CellCount == 0 || area.IsEmpty) return;

            // 塗り。隣り合う塗りの間に地の色の筋が出ないよう、ほんの少し広げて重ねる。
            var seam = 0.03 * unit;
            var lines = false;
            var texts = new List<CellData>();
            foreach (var cell in table.EachCell())
            {
                if (cell.Top > 0 || cell.Right > 0 || cell.Bottom > 0 || cell.Left > 0) lines = true;
                if (cell.Fill == null && !cell.HasText) continue;
                var rect = RectOf(table, cell);
                // 字は、行が範囲にかかれば描く（セルが範囲の外でも、隣へはみ出した字が範囲に入ることがある。切るのは DrawText に任せる）
                if (cell.HasText && rect.Bottom >= area.Top && rect.Top <= area.Bottom) texts.Add(cell);
                if (!rect.IntersectsWith(area)) continue;
                var fill = Fills.BrushOf(cell.Fill);
                if (fill == null) continue;
                rect.Inflate(seam, seam);
                dc.DrawRectangle(fill, null, rect);
            }

            if (lines) DrawLines(dc, table, ink, unit, area);

            foreach (var cell in texts)
            {
                if (ReferenceEquals(cell, skipText)) continue;
                DrawText(dc, table, cell, ink, unit);
            }
        }

        /// <summary>罫線。同じ太さで続く所は 1 本の線にまとめる（角がきれいにつながる）。</summary>
        private static void DrawLines(DrawingContext dc, CellTable table, Brush ink, double unit, Rect area)
        {
            // 見えている範囲のうち、中身のある所まで（線を持つセルはその中にしか無い。大きな面でも、なめるマス目を増やさない）
            int usedRow, usedCol;
            table.LastUsed(out usedRow, out usedCol);
            var c1 = Math.Max(0, table.ColAt(area.Left));
            var c2 = Math.Min(usedCol, table.ColAt(area.Right));
            var r1 = Math.Max(0, table.RowAt(area.Top));
            var r2 = Math.Min(usedRow, table.RowAt(area.Bottom));
            if (c2 < c1 || r2 < r1) return;

            // 見えている範囲の境の位置（c1 〜 c2 + 1、r1 〜 r2 + 1）
            var xs = new double[c2 - c1 + 2];
            xs[0] = table.LeftOf(c1);
            for (var c = c1; c <= c2; c++) xs[c - c1 + 1] = xs[c - c1] + table.WidthOf(c);
            var ys = new double[r2 - r1 + 2];
            ys[0] = table.TopOf(r1);
            for (var r = r1; r <= r2; r++) ys[r - r1 + 1] = ys[r - r1] + table.HeightOf(r);

            var pens = new Dictionary<double, Pen>();

            for (var r = r1; r <= r2 + 1; r++)
            {
                var y = ys[r - r1];
                var start = -1;
                var width = 0.0;
                for (var c = c1; c <= c2 + 1; c++)
                {
                    var w = c <= c2 ? table.LineAbove(r, c) : 0;
                    if (start >= 0 && w != width)
                    {
                        dc.DrawLine(PenOf(pens, ink, width * unit), new Point(xs[start - c1], y), new Point(xs[c - c1], y));
                        start = -1;
                    }
                    if (w > 0 && start < 0)
                    {
                        start = c;
                        width = w;
                    }
                }
            }

            for (var c = c1; c <= c2 + 1; c++)
            {
                var x = xs[c - c1];
                var start = -1;
                var width = 0.0;
                for (var r = r1; r <= r2 + 1; r++)
                {
                    var w = r <= r2 ? table.LineLeftOf(r, c) : 0;
                    if (start >= 0 && w != width)
                    {
                        dc.DrawLine(PenOf(pens, ink, width * unit), new Point(x, ys[start - r1]), new Point(x, ys[r - r1]));
                        start = -1;
                    }
                    if (w > 0 && start < 0)
                    {
                        start = r;
                        width = w;
                    }
                }
            }
        }

        private static Pen PenOf(Dictionary<double, Pen> pens, Brush ink, double width)
        {
            Pen pen;
            if (pens.TryGetValue(width, out pen)) return pen;
            pen = new Pen(ink, width);
            pen.StartLineCap = PenLineCap.Square;   // 角で縦と横の線がつながるように
            pen.EndLineCap = PenLineCap.Square;
            pen.Freeze();
            pens[width] = pen;
            return pen;
        }

        public static FormattedText MakeText(CellData cell, string text, Brush ink, double unit)
        {
            return new FormattedText(text ?? string.Empty, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                cell != null && cell.Bold ? Geometry.BoldFace : Geometry.Face,
                Math.Max(0.01, Geometry.PtToMm(SizeOf(cell)) * unit), Fills.BrushOf(cell == null ? null : cell.Color) ?? ink, 1.0);
        }

        public static TextAlignment AlignOf(CellData cell)
        {
            if (cell == null) return TextAlignment.Left;
            return cell.Align == "center" ? TextAlignment.Center : cell.Align == "right" ? TextAlignment.Right : TextAlignment.Left;
        }

        /// <summary>
        /// セルの字。折り返すセルは、セルの幅で折り返してセルの中に収める。折り返さないセルは、収まらなければ、字の無い隣のセルへはみ出して見せる
        /// （Excel と同じ。左そろえは右へ、右そろえは左へ、中央は両方へ。字のあるセル・結合したセルの手前で止める）。上下は、いつもセルの中で切る。
        /// </summary>
        private static void DrawText(DrawingContext dc, CellTable table, CellData cell, Brush ink, double unit)
        {
            var rect = RectOf(table, cell);
            if (rect.Width <= 0 || rect.Height <= 0) return;

            var padX = Math.Min(PadX * unit, rect.Width / 2);
            var padY = Math.Min(PadY * unit, rect.Height / 2);
            var inner = Math.Max(0.01, rect.Width - padX * 2);
            var align = AlignOf(cell);
            var text = MakeText(cell, cell.Text, ink, unit);
            var clip = rect;
            double x;

            if (cell.Wrap)
            {
                text.MaxTextWidth = inner;
                text.TextAlignment = align;
                x = rect.Left + padX;
            }
            else
            {
                var width = text.WidthIncludingTrailingWhitespace;
                x = align == TextAlignment.Center ? rect.Left + (rect.Width - width) / 2
                    : align == TextAlignment.Right ? rect.Right - padX - width
                    : rect.Left + padX;

                // 何行かある字は、行どうしもそろえる（いちばん長い行の幅の中で）
                text.MaxTextWidth = width + Math.Max(0.01, text.Height * 0.05);
                text.TextAlignment = align;
                if (align == TextAlignment.Right) x -= text.MaxTextWidth - width;
                else if (align == TextAlignment.Center) x -= (text.MaxTextWidth - width) / 2;

                if (width > inner && !cell.IsMerged)
                {
                    var left = rect.Left;
                    var right = rect.Right;
                    if (align != TextAlignment.Right)
                    {
                        var need = (align == TextAlignment.Center ? rect.Left + rect.Width / 2 + width / 2 : rect.Left + padX + width) + padX;
                        for (var c = cell.Col + 1; c < table.ColCount && right < need; c++)
                        {
                            if (Blocks(table, cell.Row, c)) break;
                            right += table.WidthOf(c);
                        }
                    }
                    if (align != TextAlignment.Left)
                    {
                        var need = (align == TextAlignment.Center ? rect.Left + rect.Width / 2 - width / 2 : rect.Right - padX - width) - padX;
                        for (var c = cell.Col - 1; c >= 0 && left > need; c--)
                        {
                            if (Blocks(table, cell.Row, c)) break;
                            left -= table.WidthOf(c);
                        }
                    }
                    clip = new Rect(left, rect.Top, right - left, rect.Height);
                }
            }

            var y = cell.VAlign == "top" ? rect.Top + padY
                : cell.VAlign == "bottom" ? rect.Bottom - padY - text.Height
                : rect.Top + (rect.Height - text.Height) / 2;

            dc.PushClip(new RectangleGeometry(clip));
            dc.DrawText(text, new Point(x, y));
            dc.Pop();
        }

        /// <summary>はみ出す字を止めるセルか（字がある・結合している）。</summary>
        private static bool Blocks(CellTable table, int row, int col)
        {
            var owner = table.Owner(row, col);
            return owner != null && (owner.HasText || owner.IsMerged);
        }
    }
}
