using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Capture
{
    /// <summary>撮った絵（左上から、1 画素 4 バイト。色の並びは比べるのに関係しない。Windows で撮ったものは B・G・R・A）。</summary>
    public sealed class RawFrame
    {
        public int Width { get; private set; }
        public int Height { get; private set; }
        public byte[] Pixels { get; private set; }

        public RawFrame(int width, int height, byte[] pixels)
        {
            if (width < 1 || height < 1) throw new ArgumentException("絵の大きさが 0");
            if (pixels == null || pixels.Length != width * height * 4) throw new ArgumentException("画素の数が大きさと合わない");
            Width = width;
            Height = height;
            Pixels = pixels;
            SourceWidth = width;
            SourceHeight = height;
        }

        /// <summary>縮める前の、撮った相手の大きさ（画素。撮る側が分かるときだけ入れる。分からなければ絵と同じ）。ウィンドウの大きさが変わったかを、縮めた絵が同じ大きさでも見分ける。</summary>
        public int SourceWidth { get; set; }
        public int SourceHeight { get; set; }
    }

    /// <summary>
    /// 2 枚の絵を比べて、変わった所を出す（2026-12-10。撮って渡すエンジンを Tsuzuri の C# に移す。Mac の受け口 tools/mac-capture/TsuzuriCapture.swift の
    /// changed・changedPieces と同じ決まり。どちらかを変えたら、もう片方も合わせる）。画面にも Windows にも頼らない（tools/capture-check で確かめる）。
    ///
    /// 絵を 16 画素のマスに切り、マスの中に色の違う画素（どれかのバイトが 16 より大きく違う）があれば、そのマスは変わったとする。
    /// 変わったマスを囲む四角に 16 画素の余白を付けたものが「変わった所」。
    /// </summary>
    public static class FrameDiff
    {
        /// <summary>長い辺がこれより大きければ縮める（AI に渡す大きさ。Mac の受け口の maxEdge と同じ。わけはそちらに書いてある）。</summary>
        public const int MaxEdge = 1568;

        public const int Cell = 16;
        public const int Margin = 16;

        /// <summary>まとめる・まとめないの境（マスの数。わけは Mac の受け口の joinGain）。</summary>
        public const int JoinGain = 400;

        /// <summary>固まりがこれより多ければ、まとめる手間をかけずに全体にする。</summary>
        public const int MaxBoxes = 300;

        /// <summary>縮めたあとの大きさ（長い辺が MaxEdge 以下なら、そのまま）。</summary>
        public static void FitSize(int width, int height, out int fitWidth, out int fitHeight)
        {
            fitWidth = width;
            fitHeight = height;
            var longer = Math.Max(width, height);
            if (longer <= MaxEdge) return;
            fitWidth = Math.Max(1, (int)Math.Round((double)width * MaxEdge / longer, MidpointRounding.AwayFromZero));
            fitHeight = Math.Max(1, (int)Math.Round((double)height * MaxEdge / longer, MidpointRounding.AwayFromZero));
        }

        /// <summary>同じ絵か（大きさと画素が全部同じ）。</summary>
        public static bool Same(RawFrame before, RawFrame after)
        {
            if (before.Width != after.Width || before.Height != after.Height) return false;
            var a = before.Pixels;
            var b = after.Pixels;
            for (var index = 0; index < a.Length; index++)
            {
                if (a[index] != b[index]) return false;
            }
            return true;
        }

        /// <summary>変わったマス（同じ大きさの絵だけ。変わったものが無ければ null）。</summary>
        private static bool[] Grid(RawFrame before, RawFrame after, out int columns, out int rows, out int count)
        {
            var width = after.Width;
            var height = after.Height;
            columns = (width + Cell - 1) / Cell;
            rows = (height + Cell - 1) / Cell;
            count = 0;
            var grid = new bool[columns * rows];
            var a = before.Pixels;
            var b = after.Pixels;
            for (var row = 0; row < rows; row++)
            {
                var y0 = row * Cell;
                var y1 = Math.Min(height, y0 + Cell);
                for (var column = 0; column < columns; column++)
                {
                    var x0 = column * Cell;
                    var x1 = Math.Min(width, x0 + Cell);
                    var differs = false;
                    for (var y = y0; y < y1 && !differs; y++)
                    {
                        var end = (y * width + x1) * 4;
                        for (var i = (y * width + x0) * 4; i < end; i++)
                        {
                            var d = a[i] - b[i];
                            if (d > 16 || d < -16)
                            {
                                differs = true;
                                break;
                            }
                        }
                    }
                    if (differs)
                    {
                        grid[row * columns + column] = true;
                        count++;
                    }
                }
            }
            return grid;
        }

        /// <summary>マスの四角（左・上・右・下。端を含む）を、画素の四角（余白つき・絵に収める）にする。</summary>
        private static ShotPiece ToPixels(int left, int top, int right, int bottom, int width, int height)
        {
            var x = Math.Max(0, left * Cell - Margin);
            var y = Math.Max(0, top * Cell - Margin);
            var x2 = Math.Min(width, (right + 1) * Cell + Margin);
            var y2 = Math.Min(height, (bottom + 1) * Cell + Margin);
            return new ShotPiece { X = x, Y = y, Width = x2 - x, Height = y2 - y };
        }

        /// <summary>
        /// 2 枚を比べて、変わった所（余白つき）を返す。大きさが違えば全体。変わったマスが minCells より少なければ null
        /// （見張りでは 3。カーソルの点滅などを拾わない。頼みで小さな変化も拾うときは 1）。
        /// </summary>
        public static ShotPiece Changed(RawFrame before, RawFrame after, int minCells)
        {
            var width = after.Width;
            var height = after.Height;
            if (before.Width != width || before.Height != height) return new ShotPiece { X = 0, Y = 0, Width = width, Height = height };
            if (Same(before, after)) return null;
            int columns, rows, count;
            var grid = Grid(before, after, out columns, out rows, out count);
            if (count < Math.Max(1, minCells)) return null;
            int left = columns, right = -1, top = rows, bottom = -1;
            for (var index = 0; index < grid.Length; index++)
            {
                if (!grid[index]) continue;
                var column = index % columns;
                var row = index / columns;
                left = Math.Min(left, column);
                right = Math.Max(right, column);
                top = Math.Min(top, row);
                bottom = Math.Max(bottom, row);
            }
            return ToPixels(left, top, right, bottom, width, height);
        }

        private struct Box
        {
            public int L, T, R, B;

            public int Area
            {
                get { return (R - L + 1) * (B - T + 1); }
            }

            public static Box Join(Box a, Box b)
            {
                return new Box { L = Math.Min(a.L, b.L), T = Math.Min(a.T, b.T), R = Math.Max(a.R, b.R), B = Math.Max(a.B, b.B) };
            }
        }

        /// <summary>
        /// 2 枚を比べて、変わった所を、固まりごとの四角（余白つき）で返す（離れた所が変わったとき、全部を囲む大きな四角 1 枚より、画素（トークン）が減る）。
        /// 大きさが違えば全体 1 つ。変わっていなければ空。2 マスより離れていない変わったマスは同じ固まり。四角どうしが重なる・触れるもの（1 マスの余白で）と、
        /// まとめて増える広さが JoinGain より小さい組は、まとめる（数の上限は無い）。上から、同じ高さなら左から並べる。
        /// </summary>
        public static List<ShotPiece> ChangedPieces(RawFrame before, RawFrame after)
        {
            var width = after.Width;
            var height = after.Height;
            if (before.Width != width || before.Height != height) return new List<ShotPiece> { new ShotPiece { X = 0, Y = 0, Width = width, Height = height } };
            if (Same(before, after)) return new List<ShotPiece>();
            int columns, rows, count;
            var grid = Grid(before, after, out columns, out rows, out count);
            if (count == 0) return new List<ShotPiece>();

            // 固まりに分ける
            var boxes = new List<Box>();
            var done = new bool[grid.Length];
            var stack = new Stack<int>();
            for (var start = 0; start < grid.Length; start++)
            {
                if (!grid[start] || done[start]) continue;
                var box = new Box { L = start % columns, T = start / columns, R = start % columns, B = start / columns };
                done[start] = true;
                stack.Push(start);
                while (stack.Count > 0)
                {
                    var at = stack.Pop();
                    var c = at % columns;
                    var r = at / columns;
                    box.L = Math.Min(box.L, c);
                    box.T = Math.Min(box.T, r);
                    box.R = Math.Max(box.R, c);
                    box.B = Math.Max(box.B, r);
                    for (var dr = -2; dr <= 2; dr++)
                    {
                        for (var dc = -2; dc <= 2; dc++)
                        {
                            var nc = c + dc;
                            var nr = r + dr;
                            if (nc < 0 || nr < 0 || nc >= columns || nr >= rows) continue;
                            var next = nr * columns + nc;
                            if (grid[next] && !done[next])
                            {
                                done[next] = true;
                                stack.Push(next);
                            }
                        }
                    }
                }
                boxes.Add(box);
            }
            if (boxes.Count > MaxBoxes) return new List<ShotPiece> { new ShotPiece { X = 0, Y = 0, Width = width, Height = height } };

            // 重なる・触れるものをまとめ、そのあと、まとめたほうが軽い組を、増える広さが小さいものからまとめる
            while (boxes.Count > 1)
            {
                int bestI = -1, bestJ = -1, bestCost = int.MaxValue;
                for (var i = 0; i < boxes.Count; i++)
                {
                    for (var j = i + 1; j < boxes.Count; j++)
                    {
                        var a = boxes[i];
                        var b = boxes[j];
                        var touches = a.L - 2 <= b.R && b.L - 2 <= a.R && a.T - 2 <= b.B && b.T - 2 <= a.B;
                        var cost = touches ? -1 : Box.Join(a, b).Area - a.Area - b.Area;
                        if (cost < bestCost)
                        {
                            bestI = i;
                            bestJ = j;
                            bestCost = cost;
                        }
                    }
                }
                if (bestCost >= JoinGain) break;
                var joined = Box.Join(boxes[bestI], boxes[bestJ]);
                boxes.RemoveAt(bestJ);
                boxes[bestI] = joined;
            }
            return boxes.OrderBy(box => box.T).ThenBy(box => box.L).Select(box => ToPixels(box.L, box.T, box.R, box.B, width, height)).ToList();
        }
    }
}
