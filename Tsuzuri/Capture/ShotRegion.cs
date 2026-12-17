using System;
using System.Globalization;

namespace Tsuzuri.Capture
{
    /// <summary>絵の上の四角（画素。全体の左上から）。</summary>
    public struct PixelRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;

        public PixelRect(int x, int y, int width, int height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public bool IsEmpty
        {
            get { return Width <= 0 || Height <= 0; }
        }

        public override string ToString()
        {
            return "左から " + X + "・上から " + Y + " の " + Width + "×" + Height;
        }
    }

    /// <summary>
    /// 撮って渡すエンジンの「範囲」（2026-12-10。利用者の考え: 撮って渡すエンジンは 1 つのまま、ブラウザもアプリも通し、そこを C# で改善していく。
    /// その最初の段として、1 枚撮った全体の絵から、指した範囲だけを切り出して渡す）。
    /// 範囲の指し方は 2 つ: 絵の上の四角（area。前に撮った全体の絵の画素）と、ブラウザの部品の番号（ref。ページの中の部品の場所を、画面の上の場所に直してから絵の上に移す）。
    /// ここは画面にも Windows にも頼らない（tools/capture-check で確かめる）。切り出しそのもの（絵を読む・書く）は Capture/WatchHost.Shot.cs。
    /// </summary>
    public static class ShotRegion
    {
        /// <summary>部品の周りに足す余白（絵の画素）。縁の線や影まで入るように。</summary>
        public const int Margin = 12;

        /// <summary>ウィンドウの縦横の比と、撮った絵の縦横の比が、これより離れていたら、部品の場所を絵の上に移せないとして断る（絵にウィンドウの外のものが写っている・欠けている）。</summary>
        public const double RatioTolerance = 0.04;

        /// <summary>
        /// 頼みの範囲の欄を読む。"" は全体、"ref:12" は部品の番号、"area:x,y,w,h" は絵の上の四角。
        /// </summary>
        public static bool Parse(string text, out int reference, out PixelRect area, out string problem)
        {
            reference = 0;
            area = new PixelRect();
            problem = null;
            text = (text ?? string.Empty).Trim();
            if (text.Length == 0) return true;
            if (text.StartsWith("ref:", StringComparison.Ordinal))
            {
                if (!int.TryParse(text.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out reference) || reference < 1)
                {
                    reference = 0;
                    problem = "部品の番号は 1 以上の整数（撮っていない）。";
                    return false;
                }
                return true;
            }
            if (text.StartsWith("area:", StringComparison.Ordinal))
            {
                var parts = text.Substring(5).Split(',');
                var values = new int[4];
                if (parts.Length != 4)
                {
                    problem = "範囲は x・y・width・height の 4 つの整数（撮っていない）。";
                    return false;
                }
                for (var index = 0; index < 4; index++)
                {
                    if (!int.TryParse(parts[index].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out values[index]))
                    {
                        problem = "範囲は x・y・width・height の 4 つの整数（撮っていない）。";
                        return false;
                    }
                }
                if (values[0] < 0 || values[1] < 0 || values[2] < 1 || values[3] < 1)
                {
                    problem = "範囲の x・y は 0 以上、width・height は 1 以上（撮っていない）。";
                    return false;
                }
                area = new PixelRect(values[0], values[1], values[2], values[3]);
                return true;
            }
            problem = "知らない範囲の指し方「" + text + "」（撮っていない）。";
            return false;
        }

        /// <summary>絵の上の四角を、絵の中に収める（はみ出た所は切る。全く重ならなければ断る）。</summary>
        public static bool Clamp(PixelRect area, int fullWidth, int fullHeight, out PixelRect result, out string problem)
        {
            result = new PixelRect();
            problem = null;
            var left = Math.Max(0, area.X);
            var top = Math.Max(0, area.Y);
            var right = Math.Min(fullWidth, (long)area.X + area.Width);
            var bottom = Math.Min(fullHeight, (long)area.Y + area.Height);
            if (right <= left || bottom <= top)
            {
                problem = "範囲が絵の外（全体は " + fullWidth + "×" + fullHeight + "。撮ったが、渡していない）。";
                return false;
            }
            result = new PixelRect(left, top, (int)(right - left), (int)(bottom - top));
            return true;
        }

        /// <summary>
        /// 画面の上の部品の四角（物理の画素）を、撮った絵の上の四角に移す。frame は撮ったウィンドウの見えている枠（物理の画素）。
        /// 絵は枠と同じ所を写したものとして、比で移す（Mac の受け口の絵は、Mac の画面の倍率で大きさが違うため）。周りに Margin を足して、絵の中に収める。
        /// </summary>
        public static bool FromScreen(double partLeft, double partTop, double partRight, double partBottom,
                                      double frameLeft, double frameTop, double frameRight, double frameBottom,
                                      int fullWidth, int fullHeight, out PixelRect result, out string problem)
        {
            result = new PixelRect();
            problem = null;
            var frameWidth = frameRight - frameLeft;
            var frameHeight = frameBottom - frameTop;
            if (frameWidth <= 0 || frameHeight <= 0 || fullWidth <= 0 || fullHeight <= 0)
            {
                problem = "ウィンドウか絵の大きさが分からない（撮ったが、渡していない）。";
                return false;
            }
            var scaleX = fullWidth / frameWidth;
            var scaleY = fullHeight / frameHeight;
            if (Math.Abs(scaleX - scaleY) / Math.Max(scaleX, scaleY) > RatioTolerance)
            {
                problem = "撮った絵（" + fullWidth + "×" + fullHeight + "）とブラウザのウィンドウ（" + Math.Round(frameWidth) + "×" + Math.Round(frameHeight)
                          + "）の縦横の比が合わないので、部品の場所を絵の上に移せない（撮ったが、渡していない）。範囲は x・y・width・height（全体の絵の画素）で指す。";
                return false;
            }
            var left = (int)Math.Floor((partLeft - frameLeft) * scaleX) - Margin;
            var top = (int)Math.Floor((partTop - frameTop) * scaleY) - Margin;
            var right = (int)Math.Ceiling((partRight - frameLeft) * scaleX) + Margin;
            var bottom = (int)Math.Ceiling((partBottom - frameTop) * scaleY) + Margin;
            if (right - left <= 2 * Margin || bottom - top <= 2 * Margin)
            {
                problem = "部品の大きさが無い（撮ったが、渡していない）。";
                return false;
            }
            if (!Clamp(new PixelRect(left, top, right - left, bottom - top), fullWidth, fullHeight, out result, out problem))
            {
                problem = "部品がウィンドウの見えている所の外（撮ったが、渡していない）。";
                return false;
            }
            return true;
        }
    }
}
