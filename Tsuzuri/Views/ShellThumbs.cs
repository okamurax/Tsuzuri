using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tsuzuri.Views
{
    /// <summary>
    /// Windows のサムネイル（ファイラーのサムネイルの並び。2026-12-16）。エクスプローラーと同じ作り手（IShellItemImageFactory）に頼む。
    /// サムネイルを作れない種類は、その大きさのアイコンが返る。裏のスレッド（STA）から呼ぶ。返す絵は凍らせてあり、画面のスレッドへ渡せる。
    /// </summary>
    internal static class ShellThumbs
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(SIZE size, int flags, out IntPtr bitmap);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, [In] ref Guid interfaceId,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);

        /// <summary>そのファイル・フォルダの絵（長い辺が size ピクセルまで）。取れなければ null。</summary>
        public static ImageSource Load(string path, int size)
        {
            IShellItemImageFactory item = null;
            var bitmap = IntPtr.Zero;
            try
            {
                var id = typeof(IShellItemImageFactory).GUID;
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out item) != 0 || item == null) return null;
                if (item.GetImage(new SIZE { cx = size, cy = size }, 0, out bitmap) != 0 || bitmap == IntPtr.Zero) return null;

                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (item != null) Marshal.ReleaseComObject(item);
            }
        }
    }
}
