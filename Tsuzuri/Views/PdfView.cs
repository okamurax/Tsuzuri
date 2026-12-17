using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Tsuzuri.Views
{
    /// <summary>利用者が PDF ビューワーで囲んで切り出した範囲（画像と、その中の文字）。</summary>
    public sealed class PdfCut
    {
        public int Page;

        /// <summary>ページの中の範囲（左上が 0,0・右下が 1,1 の割合）。</summary>
        public double X0, Y0, X1, Y1;
        public int Width, Height;
        public byte[] Png;
        public string Text;
    }

    /// <summary>
    /// PDF を 1 つ見せる欄（2026-12-16。利用者の希望: 資料は Excel と PDF でほぼできているので、PDF も Tsuzuri の中で開いて Claude に精度よく渡したい。SPEC 25章）。
    /// WebView2 の中で、同梱の PDF.js の標準ビューワー（exe の隣の Pdf フォルダ。Apache 2.0）を動かす。ビューワーのファイルには手を入れず、
    /// ページを作るたびに橋の台本（Pdf\tsuzuri-bridge.js）を先に入れて、今のページ・選んでいる文字を受け取り、ページの文字・画像を頼む。
    /// ・読み込みはすべてここで答える: 仮の場所（Origin）の app/ はビューワーのファイル、doc/ はこの欄の PDF。ほかの場所（外のサーバーも）は通さない
    ///   （PDF の中のリンクや部品が、勝手に外へ読みに行かない）
    /// ・PDF の中の台本は動かさない（橋が設定する）。リンクは中で開かず、http・https だけ LinkRequested で知らせる（つまみのブラウザで開く）
    /// ・WebView2 の作業フォルダは、端末・メールとは別（%LOCALAPPDATA%\Tsuzuri\WebView2-pdf）。前に見ていたページは、ビューワーがここに覚える
    /// </summary>
    public sealed class PdfView : Border
    {
        /// <summary>ビューワーと PDF を出す仮の場所（外には無い名前）。</summary>
        public const string Origin = "https://pdf.tsuzuri.invalid/";

        private static readonly Dictionary<string, string> Types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".html", "text/html; charset=utf-8" }, { ".mjs", "text/javascript; charset=utf-8" }, { ".js", "text/javascript; charset=utf-8" },
            { ".css", "text/css; charset=utf-8" }, { ".json", "application/json; charset=utf-8" }, { ".ftl", "text/plain; charset=utf-8" },
            { ".svg", "image/svg+xml" }, { ".gif", "image/gif" }, { ".png", "image/png" }, { ".wasm", "application/wasm" },
        };

        private readonly WebView2 _web = new WebView2();
        private readonly TextBlock _problemText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24), Visibility = Visibility.Collapsed };
        private CoreWebView2 _core;
        private bool _initializing;
        private bool _released;
        private int _askSerial;
        private readonly Dictionary<string, TaskCompletionSource<Dictionary<string, object>>> _asks = new Dictionary<string, TaskCompletionSource<Dictionary<string, object>>>();

        /// <summary>見せている PDF のファイル。</summary>
        public string FilePath { get; private set; }

        /// <summary>読み込んだときのファイルの更新の時刻（UTC。あとで書き換わったかを見る）。読めなければ MinValue。</summary>
        public DateTime LoadedWriteUtc { get; private set; }

        /// <summary>PDF を読み込み終えたか。</summary>
        public bool Ready { get; private set; }

        /// <summary>見えているページ（先頭から数えた番号。1 から）と、全体のページ数。読み込む前は 0。</summary>
        public int Page { get; private set; }
        public int Pages { get; private set; }

        /// <summary>ページの中で選んでいる文字（無ければ空）。長すぎて切ったなら SelectionCut。SelectionFirst〜SelectionLast は、選んだ範囲のページ。</summary>
        public string Selection { get; private set; }
        public bool SelectionCut { get; private set; }
        public int SelectionFirst { get; private set; }
        public int SelectionLast { get; private set; }

        /// <summary>開けなかった・表示が止まったわけ（無ければ null）。</summary>
        public string Problem { get; private set; }

        /// <summary>ページ・選んでいる文字・読み込みの様子が変わった。</summary>
        public event Action StateChanged;

        /// <summary>利用者がこの欄を押した・そこで打った（WebView2 の中の入力は WPF に届かないので、橋が知らせる）。</summary>
        public event Action Touched;

        /// <summary>範囲の切り出しが済んだ（切り出せたら cut、やめた・できなかったら null とわけ）。</summary>
        public event Action<PdfCut, string> CutDone;

        /// <summary>PDF の中の http・https のリンクを押した。</summary>
        public event Action<string> LinkRequested;

        public PdfView(string path)
        {
            FilePath = path;
            Selection = string.Empty;
            Background = System.Windows.Media.Brushes.White;
            var grid = new Grid();
            grid.Children.Add(_web);
            grid.Children.Add(_problemText);
            Child = grid;
            Loaded += delegate { Initialize(); };
        }

        /// <summary>WebView2 を捨てる（タブを閉じたとき）。</summary>
        public void Release()
        {
            if (_released) return;
            _released = true;
            foreach (var ask in _asks.Values) ask.TrySetCanceled();
            _asks.Clear();
            try
            {
                Child = null;
                _core = null;
                _web.Dispose();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>キー入力をビューワーへ移す。</summary>
        public void FocusView()
        {
            try
            {
                if (!_released && _core != null) _web.Focus();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>ファイルを読み直す（外で書き換わったとき）。</summary>
        public void Reload()
        {
            if (_core == null || _released) return;
            ResetState();
            _problemText.Visibility = Visibility.Collapsed;
            _web.Visibility = Visibility.Visible;
            try
            {
                Navigate();
            }
            catch (Exception ex)
            {
                Fail("PDF を読み直せませんでした。このタブを閉じて、開き直してください: " + ex.Message);
                return;
            }
            Raise(StateChanged);
        }

        /// <summary>範囲の切り出しを始める（利用者がドラッグで囲む。済んだら CutDone）。</summary>
        public void StartCut()
        {
            if (_core == null || _released) return;
            FocusView();
            Run("window.__tsuzuri && window.__tsuzuri.startCut()");
        }

        /// <summary>そのページを見せる。</summary>
        public void GoTo(int page)
        {
            if (_core == null || _released) return;
            Run("window.__tsuzuri && window.__tsuzuri.goTo(" + page.ToString(CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>保存していない注釈・フォームの入力があるか（ビューワーに尋ねる。分からなければ false）。</summary>
        public async Task<bool> HasUnsavedEditsAsync()
        {
            if (_core == null || _released || !Ready) return false;
            try
            {
                var answer = await _core.ExecuteScriptAsync("!!(window.PDFViewerApplication && PDFViewerApplication.pdfDocument && PDFViewerApplication.pdfDocument.annotationStorage.size > 0)");
                return answer == "true";
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 橋に頼む（kind は text・image・state）。答えは橋の知らせ（ok・result か error）。時間の内に答えが無ければ null。画面のスレッドで呼ぶ。
        /// </summary>
        public async Task<Dictionary<string, object>> AskAsync(string kind, Dictionary<string, object> args, TimeSpan timeout)
        {
            if (_core == null || _released) return null;
            var id = "a" + (++_askSerial).ToString(CultureInfo.InvariantCulture);
            var source = new TaskCompletionSource<Dictionary<string, object>>();
            _asks[id] = source;
            try
            {
                var serializer = new JavaScriptSerializer();
                Run("window.__tsuzuri ? window.__tsuzuri.ask(" + serializer.Serialize(id) + "," + serializer.Serialize(kind) + "," + serializer.Serialize(args ?? new Dictionary<string, object>()) + ") : null");
                var done = await Task.WhenAny(source.Task, Task.Delay(timeout));
                if (done != source.Task || source.Task.IsCanceled) return null;
                return source.Task.Result;
            }
            finally
            {
                _asks.Remove(id);
            }
        }

        private void Run(string script)
        {
            try
            {
                var unused = _core.ExecuteScriptAsync(script);
            }
            catch (Exception)
            {
            }
        }

        private void ResetState()
        {
            Ready = false;
            Page = 0;
            Pages = 0;
            Selection = string.Empty;
            SelectionCut = false;
            SelectionFirst = 0;
            SelectionLast = 0;
            Problem = null;
        }

        private void Navigate()
        {
            try
            {
                LoadedWriteUtc = File.GetLastWriteTimeUtc(FilePath);
            }
            catch (Exception)
            {
                LoadedWriteUtc = DateTime.MinValue;
            }
            // ビューワーは、file の場所が自分と同じ仮の場所のときだけ開く。名前は、ビューワーの「保存」の名前になる（どの名前でも、答えるのはこの欄の PDF）
            var name = Uri.EscapeDataString(Path.GetFileName(FilePath) ?? "document.pdf");
            _core.Navigate(Origin + "app/web/viewer.html?file=" + Uri.EscapeDataString("/doc/" + name));
        }

        private async void Initialize()
        {
            if (_initializing || _core != null || _released) return;
            _initializing = true;
            try
            {
                var root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Pdf");
                var bridge = File.ReadAllText(Path.Combine(root, "tsuzuri-bridge.js"));
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "WebView2-pdf");
                var environment = await CoreWebView2Environment.CreateAsync(null, data, TerminalView.NoGpu ? new CoreWebView2EnvironmentOptions("--disable-gpu") : null);
                if (_released) return;
                await _web.EnsureCoreWebView2Async(environment);
                if (_released) return;
                var core = _web.CoreWebView2;
                var settings = core.Settings;
                settings.AreDevToolsEnabled = false;
                settings.AreHostObjectsAllowed = false;
                settings.IsGeneralAutofillEnabled = false;
                settings.IsPasswordAutosaveEnabled = false;
                settings.IsStatusBarEnabled = false;
                settings.IsZoomControlEnabled = false;            // 拡大・縮小はビューワーが受け持つ
                settings.AreBrowserAcceleratorKeysEnabled = false;   // F5 の読み直しなどを止める（Ctrl+F・Ctrl+P はビューワーが自分で受ける）
                await core.AddScriptToExecuteOnDocumentCreatedAsync(bridge);
                if (_released) return;
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += OnResource;
                core.WebMessageReceived += OnMessage;
                core.NavigationStarting += OnNavigationStarting;
                core.NewWindowRequested += OnNewWindow;
                core.FrameNavigationStarting += (sender, e) => e.Cancel = true;
                core.PermissionRequested += (sender, e) => e.State = CoreWebView2PermissionState.Deny;
                core.ProcessFailed += (sender, e) => Fail("PDF の表示（WebView2）が止まりました。このタブを閉じて、開き直してください");
                _core = core;
                Navigate();
            }
            catch (Exception ex)
            {
                _initializing = false;
                Fail("PDF を出せませんでした（WebView2 か、同梱の PDF.js を使えません）: " + ex.Message);
            }
        }

        private void Fail(string message)
        {
            if (_released) return;
            ResetState();
            Problem = message;
            _problemText.Text = message;
            _problemText.Visibility = Visibility.Visible;
            _web.Visibility = Visibility.Collapsed;
            var changed = StateChanged;
            if (changed != null) changed();
        }

        /// <summary>読み込みの頼みに答える: 仮の場所の app/ はビューワーのファイル、doc/ はこの欄の PDF。ほかは通さない。</summary>
        private void OnResource(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            var core = _core ?? _web.CoreWebView2;
            if (core == null) return;
            var uri = e.Request.Uri ?? string.Empty;
            // ページが自分で作った中身（blob:・data:）は、そのまま通す
            if (uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                if (uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase))
                {
                    var path = uri.Substring(Origin.Length);
                    var end = path.IndexOfAny(new[] { '?', '#' });
                    if (end >= 0) path = path.Substring(0, end);
                    if (path.StartsWith("doc/", StringComparison.Ordinal))
                    {
                        // ほかのプログラムが書き換え・消せるように、つかまずに読む
                        var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK",
                            "Content-Type: application/pdf\r\nContent-Length: " + stream.Length.ToString(CultureInfo.InvariantCulture) + "\r\nCache-Control: no-store");
                        return;
                    }
                    if (path.StartsWith("app/", StringComparison.Ordinal))
                    {
                        var root = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Pdf"));
                        var file = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(path.Substring(4)).Replace('/', Path.DirectorySeparatorChar)));
                        if (file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(file))
                        {
                            string type;
                            if (!Types.TryGetValue(Path.GetExtension(file), out type)) type = "application/octet-stream";
                            e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(File.ReadAllBytes(file)), 200, "OK", "Content-Type: " + type + "\r\nCache-Control: no-store");
                            return;
                        }
                    }
                    e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(new byte[0]), 404, "Not Found", "Content-Type: text/plain");
                    return;
                }
            }
            catch (Exception)
            {
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(new byte[0]), 404, "Not Found", "Content-Type: text/plain");
                return;
            }
            e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(new byte[0]), 403, "Blocked", "Content-Type: text/plain");
        }

        /// <summary>ビューワーのページから離れる移動は止める。利用者が押した http・https のリンクは知らせる。</summary>
        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            var uri = e.Uri ?? string.Empty;
            if (uri.StartsWith(Origin + "app/web/viewer.html", StringComparison.OrdinalIgnoreCase)) return;
            e.Cancel = true;
            if (e.IsUserInitiated) RequestLink(uri);
        }

        private void OnNewWindow(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            if (e.IsUserInitiated) RequestLink(e.Uri);
        }

        private void RequestLink(string uri)
        {
            Uri parsed;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)) return;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                var requested = LinkRequested;
                if (requested != null && !_released) requested(parsed.AbsoluteUri);
            }));
        }

        private static int Int(Dictionary<string, object> map, string key)
        {
            object value;
            if (map == null || !map.TryGetValue(key, out value) || value == null) return 0;
            try
            {
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static double Number(Dictionary<string, object> map, string key)
        {
            object value;
            if (map == null || !map.TryGetValue(key, out value) || value == null) return 0;
            try
            {
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static string Text(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value as string ?? string.Empty : string.Empty;
        }

        private static bool Flag(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) && value is bool && (bool)value;
        }

        /// <summary>橋の知らせ（state・touch・problem・answer・cut）。</summary>
        private void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_released) return;
            Dictionary<string, object> message;
            try
            {
                message = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
            }
            catch (Exception)
            {
                return;
            }
            if (message == null) return;
            switch (Text(message, "type"))
            {
                case "state":
                    Ready = Flag(message, "loaded");
                    Page = Int(message, "page");
                    Pages = Int(message, "pages");
                    Selection = Text(message, "selection");
                    SelectionCut = Flag(message, "selectionCut");
                    SelectionFirst = Int(message, "selectionFirst");
                    SelectionLast = Int(message, "selectionLast");
                    if (Ready) Problem = null;
                    Raise(StateChanged);
                    break;
                case "touch":
                    Raise(Touched);
                    break;
                case "problem":
                    // 開けなかった（壊れている・PDF ではない・パスワードを入れなかったなど）。ビューワーが自分でも知らせを出す
                    if (Text(message, "message") != "style")
                    {
                        Ready = false;
                        Problem = "PDF を開けませんでした";
                        Raise(StateChanged);
                    }
                    break;
                case "answer":
                    TaskCompletionSource<Dictionary<string, object>> source;
                    if (_asks.TryGetValue(Text(message, "id"), out source)) source.TrySetResult(message);
                    break;
                case "cut":
                    var done = CutDone;
                    if (done == null) break;
                    if (!Flag(message, "ok"))
                    {
                        done(null, Text(message, "reason"));
                        break;
                    }
                    try
                    {
                        var rect = message.ContainsKey("rect") ? message["rect"] as Dictionary<string, object> : null;
                        done(new PdfCut
                        {
                            Page = Int(message, "page"),
                            Width = Int(message, "width"),
                            Height = Int(message, "height"),
                            Png = Convert.FromBase64String(Text(message, "png")),
                            Text = Text(message, "text"),
                            X0 = Number(rect, "x0"), Y0 = Number(rect, "y0"), X1 = Number(rect, "x1"), Y1 = Number(rect, "y1"),
                        }, null);
                    }
                    catch (FormatException)
                    {
                        done(null, "image");
                    }
                    break;
            }
        }

        private static void Raise(Action action)
        {
            if (action != null) action();
        }
    }
}
