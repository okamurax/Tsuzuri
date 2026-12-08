using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuri.Capture;

namespace Tsuzuri
{
    // MainWindow の一部: 画面を撮って会話に付ける（2026-12-03。SPEC 19章。利用者の希望: Mac のスクリーンショットを保存して貼るのが毎回面倒）。
    // 2026-12-08 から、押すのはセッションの切り替えのウィンドウの、会話の端末の下の段の「画面」の行だけ（MainWindow.SessionBar.cs。AI の欄はやめた）。
    //
    // 一度「選ぶ」で画面を選んでおけば、「渡す」を押すたびにその画面を撮り、選んでいる会話の Claude Code に画像として付ける（送るのは利用者）。
    // 撮るのは Mac の受け口（tools/mac-capture。Capture/MacCapture.cs）。Coherence なら Windows のアプリの画面も Mac の画面として出ているので、
    // Mac と Windows の画面を同じ一覧から選べ、ほかの画面の裏にあっても撮れる（Dock にしまった画面は撮れない）。
    // 付けるのは、手で貼るときと同じく、画像をクリップボードに入れて Alt+V（Claude Code がクリップボードの画像を付ける。terminal.html の貼り付けと同じ）。
    // 撮った画像は %LOCALAPPDATA%\Tsuzuri\ai\captures にも残す（3 日で消す）。選んだ画面は会話どうしで共有し、app.json には覚えない（起動し直すと空。撮ろうとして見つからなければ空に戻す）。
    public partial class MainWindow
    {
        /// <summary>撮っている・一覧を聞いている最中（アプリで1つ）。</summary>
        private static bool _captureBusy;

        /// <summary>受け口に頼んで待つ時間（撮る・一覧）。</summary>
        private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(8);

        private static string CaptureFolder
        {
            get { return string.IsNullOrWhiteSpace(AppCore.Settings.CaptureFolder) ? MacCapture.DefaultFolder : Environment.ExpandEnvironmentVariables(AppCore.Settings.CaptureFolder.Trim()); }
        }

        private static string CaptureSaveFolder
        {
            get { return Path.Combine(AiFolder, "captures"); }
        }

        /// <summary>Mac の受け口に画面の一覧を聞き、メニューで選ばせる。sendAfter なら、選んだらそのまま撮って付ける。</summary>
        /// <param name="placement">メニューを出す所（セッションの切り替えの下の段の「選ぶ」）。</param>
        /// <param name="tab">付ける会話。status・focus は知らせる先とキーボードを戻す先。</param>
        private static void PickCaptureWindow(bool sendAfter, UIElement placement, AiTab tab, Action<string> status, Action focus)
        {
            if (_captureBusy) return;
            var folder = CaptureFolder;
            _captureBusy = true;
            status("画面の一覧を聞いています…");
            Task.Run(() =>
            {
                string problem;
                var list = MacCapture.List(folder, CaptureTimeout, out problem);
                AppDispatcher.BeginInvoke(new Action(delegate
                {
                    _captureBusy = false;
                    if (list == null)
                    {
                        status(problem);
                        return;
                    }
                    if (list.Count == 0)
                    {
                        status("撮れる画面が無い（Mac の「画面収録」で TsuzuriCapture を許可しているか確かめる）");
                        return;
                    }
                    ShowCaptureMenu(list, sendAfter, placement, tab, status, focus);
                }));
            });
        }

        private static void ShowCaptureMenu(System.Collections.Generic.List<CaptureWindow> list, bool sendAfter, UIElement placement, AiTab tab, Action<string> status, Action focus)
        {
            var menu = new ContextMenu { PlacementTarget = placement, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
            menu.Items.Add(Views.FilerView.MenuTitle("撮る画面（Mac の画面と、Coherence の Windows の画面）"));
            menu.Items.Add(new Separator());
            var current = AppCore.Settings.CaptureWindow;
            // アプリごとにまとめる（並びは、そのアプリの一番前の画面の順）
            foreach (var group in list.GroupBy(window => window.Owner))
            {
                foreach (var window in group)
                {
                    var chosen = window;
                    var label = window.Label;
                    if (label.Length > 90) label = label.Substring(0, 90) + "…";
                    var item = new MenuItem { Header = label, IsCheckable = false };
                    item.IsChecked = current != null && current.Id == window.Id;
                    item.Click += delegate
                    {
                        AppCore.Settings.CaptureWindow = chosen;   // app.json には覚えない（起動し直すと空）
                        RefreshSessionBar();   // セッションの切り替えの下の段に出す
                        if (sendAfter) SendCapture(tab, status, focus);
                    };
                    menu.Items.Add(item);
                }
            }
            menu.IsOpen = true;
        }

        /// <summary>選んだ画面を撮って、選んでいる会話の Claude Code に画像として付ける。選んでいなければ、まず選ばせる。</summary>
        /// <param name="tab">付ける会話（セッションの切り替えの会話）。status・focus は知らせる先とキーボードを戻す先。</param>
        private static void SendCapture(AiTab tab, Action<string> status, Action focus)
        {
            if (_captureBusy) return;
            if (tab == null || !tab.View.IsRunning)
            {
                status(tab != null ? "画像を付ける会話がまだ起動していない" : "画像を付ける会話が無い（カードを押して会話を出してから押す）");
                return;
            }
            var target = AppCore.Settings.CaptureWindow;
            if (target == null)
            {
                PickCaptureWindow(true, null, tab, status, focus);
                return;
            }
            var folder = CaptureFolder;
            var save = Path.Combine(CaptureSaveFolder, "screen-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
            _captureBusy = true;
            status("撮っています… " + target.Label);
            Task.Run(() =>
            {
                MacCapture.Sweep(CaptureSaveFolder);
                CaptureWindow shot;
                string problem;
                var ok = MacCapture.Shot(folder, target, save, CaptureTimeout, out shot, out problem);
                AppDispatcher.BeginInvoke(new Action(delegate
                {
                    // 撮った画面の番号・題を覚え直す（アプリを起動し直して番号が変わっても、次からはすぐ見つかる）
                    if (ok && shot != null && ReferenceEquals(AppCore.Settings.CaptureWindow, target) && (shot.Id != target.Id || shot.Title != target.Title))
                    {
                        AppCore.Settings.CaptureWindow = shot;
                    }
                    _captureBusy = false;
                    if (!ok)
                    {
                        // 撮る画面を閉じていた（Mac の受け口の「見つからない」）: 選びを空に戻す（2026-12-08。利用者の希望: 閉じた画面が欄に残らないように）
                        if (problem != null && problem.Contains("画面が見つからない") && ReferenceEquals(AppCore.Settings.CaptureWindow, target))
                        {
                            AppCore.Settings.CaptureWindow = null;
                            RefreshSessionBar();
                        }
                        status(problem);
                        return;
                    }
                    if (!AllAiTabs.Contains(tab) || !tab.View.IsRunning)
                    {
                        status("撮っている間に会話が閉じた（画像は " + save + "）");
                        return;
                    }
                    string why;
                    if (!PutImageOnClipboard(save, out why))
                    {
                        status("撮った画像をクリップボードに入れられなかった（" + why + "。画像は " + save + "）");
                        return;
                    }
                    // Claude Code は Alt+V で、クリップボードの画像を入力欄に付ける（手で貼るときと同じ。terminal.html）
                    tab.View.WriteInput("\u001bv");
                    if (focus != null) focus();
                    status("「" + (shot ?? target).Label + "」を撮って、" + (tab.Name ?? "会話") + " に付けた（送るのは Enter）");
                }));
            });
        }

        /// <summary>PNG をクリップボードに入れる。ほかのアプリが掴んでいれば少し待って試し直す。</summary>
        private static bool PutImageOnClipboard(string path, out string problem)
        {
            problem = null;
            BitmapImage image;
            try
            {
                image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;   // ファイルを掴んだままにしない
                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();
            }
            catch (Exception ex)
            {
                problem = "画像を読めない: " + ex.Message;
                return false;
            }
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetImage(image);
                    return true;
                }
                catch (System.Runtime.InteropServices.COMException ex)
                {
                    problem = ex.Message;
                    System.Threading.Thread.Sleep(60);
                }
            }
            return false;
        }
    }
}
