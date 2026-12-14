using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DrawingEditor
{
    /// <summary>
    /// 図のファイルに「file」で書いた画像のファイルを読んで、図に入れる（2026-12-13。利用者の希望: AI からも図に画像を貼れるように）。
    /// AI は画像の中身（Base64）を書けないので、画像の図形に、画像のファイルの場所だけを書く。図を描く・開く・読み込むときに、Tsuzuri がそのファイルを読み、
    /// 図エディタで貼った画像と同じ形（PNG の Base64。Shape.Image）にし、file は消す。図エディタで開いている図は、AI に渡す前の書き出し・保存で図のファイルに中身が入る。
    /// 場所は、絶対パスか、図のファイル（.json）のあるフォルダからの相対パス。ネットワークの場所（\\server\…）と Web のアドレスは読まない
    /// （外から届いた文に誘われて、知らない機械に Windows の資格情報を送らないように）。
    /// </summary>
    internal static class ImageImport
    {
        /// <summary>読むファイルの大きさの上限（バイト）。</summary>
        public const long MaxBytes = 50L * 1024 * 1024;

        /// <summary>入れるときの長い辺の上限（画素）。写真で図のファイルが大きくなりすぎないように、貼り付け（2400）より小さくする。幅 160mm の本文で 250dpi ほど。</summary>
        public const int MaxPixels = 1600;

        private static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff" };

        /// <summary>
        /// 読んではいけない場所なら、そのわけを返す（本体が入れる。DrawingEditorHost.ImageRefuser。2026-12-13 のレビュー）。引数は、画像のフルパスと、図のファイルのフォルダ。
        /// Tsuzuri は、AI に渡さない場所（目印のフォルダ）の画像を、その外の図に入れさせない（入れると、Claude が .png で中身を見られる）。ファイルがあるかを確かめる前に聞く。
        /// </summary>
        public static Func<string, string, string> Refuse;

        /// <summary>file の場所を、フルパスにする。だめなら null と problem。</summary>
        public static string Resolve(string file, string folder, out string problem)
        {
            problem = null;
            var text = (file ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                problem = "file が空です";
                return null;
            }
            if (text.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                problem = "Web のアドレスは読みません。先に画像をファイルに保存して、その場所を書いてください";
                return null;
            }
            var slashes = text.Replace('/', '\\');
            if (slashes.StartsWith("\\\\", StringComparison.Ordinal))
            {
                problem = "ネットワークの場所（\\\\server\\…）は読みません。手元のフォルダに写してから、その場所を書いてください";
                return null;
            }
            string full;
            try
            {
                if (Path.IsPathRooted(slashes))
                {
                    // 「\foo」のようなドライブの無いパスは、どこを指すか決まらないので断る
                    if (!(slashes.Length >= 3 && char.IsLetter(slashes[0]) && slashes[1] == ':' && slashes[2] == '\\'))
                    {
                        problem = "場所は、C:\\… のような絶対パスか、図のファイルのあるフォルダからの相対パスで書いてください";
                        return null;
                    }
                    full = Path.GetFullPath(slashes);
                }
                else
                {
                    if (string.IsNullOrEmpty(folder))
                    {
                        problem = "相対パスですが、図のファイルのフォルダが分かりません。絶対パスで書いてください";
                        return null;
                    }
                    full = Path.GetFullPath(Path.Combine(folder, slashes));
                }
            }
            catch (Exception ex)
            {
                problem = "場所として読めません（" + ex.Message + "）";
                return null;
            }
            if (!Extensions.Contains(Path.GetExtension(full).ToLowerInvariant()))
            {
                problem = "画像のファイルは " + string.Join("・", Extensions) + " のどれかにしてください（webp・svg・heic などは、png か jpg にしてから）";
                return null;
            }
            return full;
        }

        /// <summary>
        /// 画像のファイルを読んで、PNG の Base64 にする（写真の向き（Exif）に合わせて回し、長い辺を MaxPixels に縮める）。
        /// だめなら null と problem（AI が読んで直せるように、具体的に）。
        /// </summary>
        public static string Load(string file, string folder, out int pixelWidth, out int pixelHeight, out string problem)
        {
            pixelWidth = pixelHeight = 0;
            var path = Resolve(file, folder, out problem);
            if (path == null) return null;
            var refuse = Refuse;
            if (refuse != null)
            {
                try
                {
                    problem = refuse(path, folder);
                }
                catch (Exception ex)
                {
                    problem = "読んでよい場所かを確かめられません（" + ex.Message + "）";
                }
                if (problem != null) return null;
            }
            byte[] bytes;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    problem = "ファイルがありません（" + path + "）";
                    return null;
                }
                if (info.Length > MaxBytes)
                {
                    problem = "ファイルが大きすぎます（" + (info.Length / 1024 / 1024) + "MB。" + (MaxBytes / 1024 / 1024) + "MB まで）";
                    return null;
                }
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                problem = "ファイルを読めません（" + ex.Message + "）";
                return null;
            }

            try
            {
                BitmapSource bitmap;
                ushort orientation = 1;
                using (var stream = new MemoryStream(bytes))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count == 0)
                    {
                        problem = "画像が入っていません";
                        return null;
                    }
                    var frame = decoder.Frames[0];
                    try
                    {
                        var metadata = frame.Metadata as BitmapMetadata;
                        var value = metadata != null && metadata.ContainsQuery("System.Photo.Orientation") ? metadata.GetQuery("System.Photo.Orientation") : null;
                        if (value is ushort) orientation = (ushort)value;
                    }
                    catch (Exception)
                    {
                        // 向きの読めない画像は、そのまま
                    }
                    bitmap = frame;
                }
                if (bitmap.PixelWidth < 1 || bitmap.PixelHeight < 1)
                {
                    problem = "画像の大きさが 0 です";
                    return null;
                }

                // PNG に書けない形（CMYK など）は、色の形をそろえる
                if (bitmap.Format != PixelFormats.Bgra32 && bitmap.Format != PixelFormats.Bgr32 && bitmap.Format != PixelFormats.Bgr24
                    && bitmap.Format != PixelFormats.Pbgra32 && bitmap.Format != PixelFormats.Rgb24 && bitmap.Format != PixelFormats.Gray8)
                    bitmap = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);

                var turn = Orientation(orientation);
                if (turn != null) bitmap = new TransformedBitmap(bitmap, turn);

                var longest = Math.Max(bitmap.PixelWidth, bitmap.PixelHeight);
                if (longest > MaxPixels)
                {
                    var factor = (double)MaxPixels / longest;
                    bitmap = new TransformedBitmap(bitmap, new ScaleTransform(factor, factor));
                }

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = new MemoryStream())
                {
                    encoder.Save(output);
                    pixelWidth = bitmap.PixelWidth;
                    pixelHeight = bitmap.PixelHeight;
                    return Convert.ToBase64String(output.ToArray());
                }
            }
            catch (Exception ex)
            {
                problem = "画像として読めません（" + ex.GetType().Name + " " + ex.Message + "）";
                return null;
            }
        }

        /// <summary>写真の向き（Exif の Orientation。1〜8）を、まっすぐにする変形。そのままでよければ null。</summary>
        private static Transform Orientation(ushort value)
        {
            switch (value)
            {
                case 2: return new ScaleTransform(-1, 1);
                case 3: return new RotateTransform(180);
                case 4: return new ScaleTransform(1, -1);
                case 5: return Group(new ScaleTransform(-1, 1), new RotateTransform(270));
                case 6: return new RotateTransform(90);
                case 7: return Group(new ScaleTransform(-1, 1), new RotateTransform(90));
                case 8: return new RotateTransform(270);
                default: return null;
            }
        }

        private static Transform Group(Transform first, Transform second)
        {
            var group = new TransformGroup();
            group.Children.Add(first);
            group.Children.Add(second);
            return group;
        }

        /// <summary>
        /// 入れた画像の四角を、画像の縦横の比に合わせる（mm）。x1・y1 が左上。
        /// x2・y2 の両方があれば（x2 &gt; x1・y2 &gt; y1）、その四角に収まる最大の大きさで真ん中に置く（画像は歪めない）。
        /// x2 だけなら幅をそれにして高さを比から、y2 だけなら高さから幅を決める。どちらも無ければ、画像の画素を画面の大きさ（96dpi）で mm にした大きさ
        /// （図エディタで貼ったときと同じ。ボードの幅・高さの 8 割に収まるよう縮める）。
        /// </summary>
        public static void Fit(Shape shape, int pixelWidth, int pixelHeight, Rect board)
        {
            var ratio = (double)pixelHeight / pixelWidth;
            var left = Geometry.IsFinite(shape.X1) ? shape.X1 : board.Left;
            var top = Geometry.IsFinite(shape.Y1) ? shape.Y1 : board.Top;
            var hasWidth = Geometry.IsFinite(shape.X2) && shape.X2 > left;
            var hasHeight = Geometry.IsFinite(shape.Y2) && shape.Y2 > top;
            double width, height;
            if (hasWidth && hasHeight)
            {
                var boxWidth = shape.X2 - left;
                var boxHeight = shape.Y2 - top;
                width = Math.Min(boxWidth, boxHeight / ratio);
                height = width * ratio;
                left += (boxWidth - width) / 2;
                top += (boxHeight - height) / 2;
            }
            else if (hasWidth)
            {
                width = shape.X2 - left;
                height = width * ratio;
            }
            else if (hasHeight)
            {
                height = shape.Y2 - top;
                width = height / ratio;
            }
            else
            {
                width = pixelWidth / Geometry.PxPerMm;
                height = pixelHeight / Geometry.PxPerMm;
                var fit = Math.Min(1, Math.Min(board.Width * 0.8 / width, board.Height * 0.8 / height));
                width *= fit;
                height *= fit;
            }
            shape.X1 = left;
            shape.Y1 = top;
            shape.X2 = left + width;
            shape.Y2 = top + height;
        }
    }
}
