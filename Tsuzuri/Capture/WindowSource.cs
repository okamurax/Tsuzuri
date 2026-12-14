using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Tsuzuri.Capture
{
    /// <summary>
    /// Windows のウィンドウ 1 つを、Windows の中で撮る（2026-12-10。Coherence の Windows のウィンドウを Mac の側から撮ると、古い所やカーソルの跡が残るため）。
    /// PrintWindow の PW_RENDERFULLCONTENT で、ほかの画面の裏にあっても、そのウィンドウだけを撮る（WebView2 のような GPU で描く中身も写る。
    /// そこから出たメニューやダイアログは別のウィンドウなので写らない）。しまってある（最小化）ウィンドウは撮れない。
    /// 撮るのは、見えている枠（DWM の EXTENDED_FRAME_BOUNDS。Windows 10 からの見えない縁を除く）で、長い辺を FrameDiff.MaxEdge に縮める。
    /// </summary>
    public sealed class WindowSource : IFrameSource
    {
        private readonly IntPtr _handle;

        public WindowSource(IntPtr handle)
        {
            _handle = handle;
        }

        public bool Exists()
        {
            return _handle != IntPtr.Zero && IsWindow(_handle);
        }

        public string Problem
        {
            get { return null; }
        }

        public bool Refused
        {
            get { return false; }
        }

        public RawFrame Shoot()
        {
            if (!Exists() || IsIconic(_handle)) return null;
            NativeRect window, visible;
            if (!GetWindowRect(_handle, out window)) return null;
            if (DwmGetWindowAttribute(_handle, DwmwaExtendedFrameBounds, out visible, Marshal.SizeOf(typeof(NativeRect))) != 0) visible = window;
            var width = window.Right - window.Left;
            var height = window.Bottom - window.Top;
            if (width < 1 || height < 1) return null;
            // 見えている枠を、ウィンドウの絵の中の四角にする
            var left = Math.Max(0, visible.Left - window.Left);
            var top = Math.Max(0, visible.Top - window.Top);
            var right = Math.Min(width, visible.Right - window.Left);
            var bottom = Math.Min(height, visible.Bottom - window.Top);
            if (right - left < 1 || bottom - top < 1) return null;
            using (var whole = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (var graphics = Graphics.FromImage(whole))
                {
                    var dc = graphics.GetHdc();
                    try
                    {
                        if (!PrintWindow(_handle, dc, PwRenderFullContent)) return null;
                    }
                    finally
                    {
                        graphics.ReleaseHdc(dc);
                    }
                }
                int fitWidth, fitHeight;
                FrameDiff.FitSize(right - left, bottom - top, out fitWidth, out fitHeight);
                using (var fitted = new Bitmap(fitWidth, fitHeight, PixelFormat.Format32bppArgb))
                {
                    using (var graphics = Graphics.FromImage(fitted))
                    using (var attributes = new ImageAttributes())
                    {
                        graphics.CompositingMode = CompositingMode.SourceCopy;
                        graphics.InterpolationMode = fitWidth == right - left ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        attributes.SetWrapMode(WrapMode.TileFlipXY);   // 縁が透けないように
                        graphics.DrawImage(whole, new Rectangle(0, 0, fitWidth, fitHeight), left, top, right - left, bottom - top, GraphicsUnit.Pixel, attributes);
                    }
                    var pixels = new byte[fitWidth * fitHeight * 4];
                    var data = fitted.LockBits(new Rectangle(0, 0, fitWidth, fitHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        for (var y = 0; y < fitHeight; y++) Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * fitWidth * 4, fitWidth * 4);
                    }
                    finally
                    {
                        fitted.UnlockBits(data);
                    }
                    // 撮った絵の透け（PrintWindow は所により透明のまま残す）を無くす
                    for (var index = 3; index < pixels.Length; index += 4) pixels[index] = 255;
                    return new RawFrame(fitWidth, fitHeight, pixels) { SourceWidth = right - left, SourceHeight = bottom - top };
                }
            }
        }

        /// <summary>撮った絵（B・G・R・A）を PNG で書く（area があればその所だけ）。LocalWatch に渡す。</summary>
        public static bool Save(RawFrame frame, ShotPiece area, string path)
        {
            var x = area != null ? area.X : 0;
            var y0 = area != null ? area.Y : 0;
            var width = area != null ? area.Width : frame.Width;
            var height = area != null ? area.Height : frame.Height;
            if (width < 1 || height < 1 || x < 0 || y0 < 0 || x + width > frame.Width || y0 + height > frame.Height) return false;
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    for (var y = 0; y < height; y++) Marshal.Copy(frame.Pixels, ((y0 + y) * frame.Width + x) * 4, data.Scan0 + y * data.Stride, width * 4);
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
                bitmap.Save(path, ImageFormat.Png);
            }
            return true;
        }

        private const uint PwRenderFullContent = 2;
        private const int DwmwaExtendedFrameBounds = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);
    }
}
