using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Tsuzuri.Capture;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // WatchHost の一部（2026-12-18 に MainWindow から切り出した）: 範囲を指して 1 枚撮る（2026-12-10。利用者の考え: 撮って渡すエンジンは 1 つのまま、ブラウザもアプリも同じものを通し、そこを C# で改善していく）。
    // 撮るのは今までどおりの 1 枚（StartWatch の 0 秒。Mac の受け口か、ブラウザのウィンドウなら Tsuzuri の中）。その全体の絵から、指した範囲だけをここで切り出して渡す。
    // 範囲は、絵の上の四角（area。前に撮った全体の絵の画素）か、ブラウザの部品の番号（ref。見ている画面がブラウザのウィンドウのときだけ）。範囲の計算は Capture/ShotRegion.cs。
    // 頼みは watch-shot→範囲（""・"ref:12"・"area:x,y,w,h"）→会話の印（→ MCP なら "mcp"）。答えは watch-frame と同じ形（MCP なら後ろに画像のパス）。
    internal static partial class WatchHost
    {
        private static string ShotAnswer(string region, string owner, bool mcp)
        {
            int reference;
            PixelRect area;
            string problem;
            if (!ShotRegion.Parse(region, out reference, out area, out problem)) return PipeAnswer.Make("error", problem);
            if (reference == 0 && area.IsEmpty) return StartWatch("0", "1000", false, owner, mcp);   // 範囲が無ければ、今までどおり全体

            // 部品の番号なら、撮る前に部品の場所と、ブラウザのウィンドウの見えている枠を測る（どちらも画面の物理の画素）
            var part = Rect.Empty;
            var frame = Rect.Empty;
            var clipped = false;
            var target = ScreenTargetFor(owner);   // 測ってから撮るまでに、利用者が対象を替えていないかを、撮ったあとで確かめる
            if (reference > 0)
            {
                if (target == null) return PipeAnswer.Make("error", ScreenRefusal(owner));
                if (!ScreenIsBrowserFor(owner))
                    return PipeAnswer.Make("error", "部品の番号（-Ref。道具なら ref）で撮れるのは、今の状態の「画面を見る」の段の対象が「Tsuzuri のブラウザのウィンドウ」のとき（ブラウザの「AI に任せる」で付いた許し）だけ"
                                                + "（「ウィンドウを選ぶ」でブラウザのウィンドウを選んだときも、この会話で「ウィンドウを選ぶ」のウィンドウを選んでいる間も使えない。撮っていない）。範囲は -Area \"x,y,width,height\"（道具なら x・y・width・height。全体の絵の画素）で指す。");
                Task<Tuple<Rect, bool>> measuring = null;
                var unread = false;
                var reached = Application.Current.Dispatcher.Invoke(new Func<bool>(delegate
                {
                    if (!BrowserHost._browserHanded || !BrowserHost.BrowserShown || BrowserHost._browserView == null) return true;
                    // 番号は、この会話が最後に読んだ一覧のものだけ（ほかの会話や利用者の操作で読み直された・タブが替わったなら、番号の指す部品が違う）
                    if (!BrowserHost.HoldsRead(owner, BrowserHost._browserView))
                    {
                        unread = true;
                        return true;
                    }
                    frame = VisibleFrame(BrowserHost._browserWindow);
                    measuring = BrowserHost._browserView.PartScreenRectAsync(reference);
                    return true;
                }), TimeSpan.FromSeconds(10)) is bool;
                if (!reached) return PipeAnswer.Make("error", "Tsuzuri の画面が忙しく、部品の場所を測れなかった（撮っていない）。少しおいて頼み直す。");
                if (unread)
                    return PipeAnswer.Make("error", "この会話は、前に出ているタブの今の部品の番号を持っていない（撮っていない。この会話がまだ読んでいない・そのあとタブが替わった・ほかの会話か利用者の操作で読み直された）。"
                                                + "ブラウザの -Read（道具なら browser_read）で読んでから、その一覧の番号で頼む。");
                if (measuring == null) return PipeAnswer.Make("error", BrowserHost.BrowserNotHanded);
                try
                {
                    if (!measuring.Wait(TimeSpan.FromSeconds(10))) return PipeAnswer.Make("error", "部品の場所を測れなかった（ページが答えない。撮っていない）。少しおいて頼み直す。");
                    part = measuring.Result.Item1;
                    clipped = measuring.Result.Item2;
                }
                catch (AggregateException ex)
                {
                    var inner = ex.InnerException;
                    return PipeAnswer.Make("error", inner is BrowserRefusal ? inner.Message : "部品の場所を測れなかった（" + (inner ?? ex).Message + "。撮っていない）。");
                }
                if (frame.IsEmpty) return PipeAnswer.Make("error", "ブラウザのウィンドウの場所が分からない（撮っていない）。");
            }

            // 全体を 1 枚撮る（今までどおり。断られたらその答えをそのまま返す）
            WatchRun run;
            var shot = StartWatch("0", "1000", false, owner, false, out run);
            if (!shot.StartsWith("ok\t", StringComparison.Ordinal) || run == null) return shot;
            if (!ReferenceEquals(ScreenTargetFor(owner), target) || (reference > 0 && !ScreenIsBrowserFor(owner)))
                return PipeAnswer.Make("error", "撮っている間に、利用者が見る画面を替えた（切り出していない）。今の状態の「画面を見る」の段を見てから頼み直す。");
            if (reference > 0)
            {
                // 部品の場所を測ってから撮るまでの間に、タブが替わった・読み直されたなら、測った場所には別のものが写っている（同じウィンドウの中なので、上の確かめは通る。2026-12-14 のレビュー）
                var still = Application.Current.Dispatcher.Invoke(new Func<bool>(() => BrowserHost._browserHanded && BrowserHost.BrowserShown && BrowserHost._browserView != null && BrowserHost.HoldsRead(owner, BrowserHost._browserView)), TimeSpan.FromSeconds(10));
                if (!(still is bool) || !(bool)still)
                    return PipeAnswer.Make("error", "撮っている間に、ブラウザのタブが替わったか、部品の一覧が読み直された（ほかの会話か利用者の操作。切り出していない。測った場所に、別のものが写っているかもしれない）。ブラウザの -Read（道具なら browser_read）で読んでから、その一覧の番号で頼み直す。");
            }
            WatchFrame first;
            lock (WatchGate) first = run.State != null ? run.State.Find(1) : null;
            if (first == null) return PipeAnswer.Make("error", "撮った絵を見つけられなかった。少しおいて頼み直す。");
            var whole = Path.Combine(run.Local, first.WholeFile);

            BitmapSource image;
            try
            {
                image = ReadPng(whole);
            }
            catch (Exception ex)
            {
                return PipeAnswer.Make("error", "撮った絵を読めなかった（" + ex.Message + "）。");
            }
            PixelRect cut;
            var ok = reference > 0
                ? ShotRegion.FromScreen(part.Left, part.Top, part.Right, part.Bottom, frame.Left, frame.Top, frame.Right, frame.Bottom, image.PixelWidth, image.PixelHeight, out cut, out problem)
                : ShotRegion.Clamp(area, image.PixelWidth, image.PixelHeight, out cut, out problem);
            if (!ok) return PipeAnswer.Make("error", problem + "\n全体の絵のファイル（Read で読む）: " + whole);

            var path = Path.Combine(run.Local, "frame-1.cut-" + DateTime.Now.ToString("HHmmss-fff") + ".png");
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(new CroppedBitmap(image, new Int32Rect(cut.X, cut.Y, cut.Width, cut.Height))));
                if (!SafeFile.CreateNew(path, stream => encoder.Save(stream))) return PipeAnswer.Make("error", "切り出した絵を置けなかった（同じ名前のファイルがある）。頼み直す。");
            }
            catch (Exception ex)
            {
                return PipeAnswer.Make("error", "切り出せなかった（" + ex.Message + "）。全体の絵のファイル（Read で読む）: " + whole);
            }

            if (!WatchReadable(run)) return PipeAnswer.Make("error", WatchRevoked(run));   // 切り出している間に許しが切れたら、渡さない
            var text = new StringBuilder();
            text.Append("「").Append(run.Window.Label).Append("」を撮り、全体 ").Append(image.PixelWidth).Append("×").Append(image.PixelHeight).Append(" のうち、")
                .Append(cut).Append(" を切り出した（").Append(reference > 0 ? "部品 [" + reference + "] の周り。余白 " + ShotRegion.Margin + " 画素" + (clipped ? "。部品の一部がページの見えている所の外にあるので、見えている所だけ" : string.Empty) : "頼んだ範囲を絵に収めたもの").Append("）。");
            text.Append("\n画素の細かさは全体の絵と同じ（拡大はしていない）。この絵の中で測った場所を範囲に使うときは、上の「左から・上から」を足す。");
            text.Append("\n画像のファイル（Read で読む）: ").Append(path);
            text.Append("\n全体の絵のファイル（要るときだけ Read で読む").Append(mcp ? "。この答えには付けていない。付けたのは上の「画像のファイル」の絵だけ" : string.Empty).Append("）: ").Append(whole);
            var answer = PipeAnswer.Make("ok", text.ToString());
            if (mcp) answer += "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(path));
            return answer;
        }

        private static BitmapSource ReadPng(string path)
        {
            using (var stream = File.OpenRead(path))
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                frame.Freeze();
                return frame;
            }
        }

        /// <summary>ウィンドウの見えている枠（画面の物理の画素。Windows 10 からの見えない縁を除く。DWM に聞けなければ GetWindowRect）。画面のスレッドで。</summary>
        private static Rect VisibleFrame(Window window)
        {
            if (window == null) return Rect.Empty;
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return Rect.Empty;
            NativeRect bounds;
            if (DwmGetWindowAttribute(handle, DwmwaExtendedFrameBounds, out bounds, Marshal.SizeOf(typeof(NativeRect))) != 0 && !GetWindowRect(handle, out bounds)) return Rect.Empty;
            return new Rect(bounds.Left, bounds.Top, Math.Max(0, bounds.Right - bounds.Left), Math.Max(0, bounds.Bottom - bounds.Top));
        }

        private const int DwmwaExtendedFrameBounds = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    }
}
