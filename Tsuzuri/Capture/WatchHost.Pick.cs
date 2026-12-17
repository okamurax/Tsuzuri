using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Tsuzuri.Capture;

namespace Tsuzuri
{
    // WatchHost の一部（2026-12-18 に MainWindow から切り出した）: Claude が見る画面を選ぶ（2026-12-03。SPEC 19章）。
    // 押すのはセッションの切り替えのウィンドウの、会話の端末の下の段の「画面」の行の「ウィンドウを選ぶ」（MainWindow.SessionBar.cs）。
    // Mac の受け口（tools/mac-capture。Capture/MacCapture.cs の MacLink）に画面の一覧を聞き、メニューで選ばせる。Coherence なら Windows のアプリの画面も Mac の画面として出ているので、
    // Mac と Windows の画面を同じ一覧から選べ、ほかの画面の裏にあっても撮れる（Dock にしまった・隠した・ほかの操作スペースの画面は撮れない。一覧に印を付ける）。
    // 選んだ瞬間に、Claude が見る・録画するのを許す（Capture/WatchHost.Grant.cs）。Claude が撮る・見張るのは Capture/WatchHost.cs。
    // 2026-12-10 に、「ウィンドウ範囲を選ぶ」と「キャプチャ画像を添付」（撮って会話に付ける）をやめた（利用者の判断: 見るだけにする）。
    // 撮った画像は %LOCALAPPDATA%\Tsuzuri\ai\captures に置く（3 日で消す）。選んだ画面は、選んだ会話だけのもの（会話ごとに別の画面を持てる。2026-12-15）で、app.json には覚えない。
    internal static partial class WatchHost
    {
        /// <summary>撮っている・一覧を聞いている最中（アプリで1つ）。</summary>
        internal static bool _captureBusy;

        private static string CaptureFolder
        {
            get { return string.IsNullOrWhiteSpace(AppCore.Settings.CaptureFolder) ? MacLink.DefaultFolder : Environment.ExpandEnvironmentVariables(AppCore.Settings.CaptureFolder.Trim()); }
        }

        /// <summary>Mac の受け口とのつながり（1 本を使い回す。待ち受けの場所と合言葉は、受け口のフォルダの link.txt）。</summary>
        private static readonly MacLink Link = new MacLink(() => CaptureFolder);

        internal static string CaptureSaveFolder
        {
            get { return Path.Combine(AiFiles.Folder, "captures"); }
        }

        /// <summary>Mac の受け口に画面の一覧を聞き、メニューで選ばせる。選んだら、Claude が見る・録画するのを許す。</summary>
        /// <param name="placement">メニューを出す所（セッションの切り替えの下の段の「ウィンドウを選ぶ」）。status は知らせる先。</param>
        internal static void PickCaptureWindow(UIElement placement, Action<string> status)
        {
            if (_captureBusy) return;
            _captureBusy = true;
            status("画面の一覧を聞いています…");
            Task.Run(() =>
            {
                string problem;
                var list = Link.List(out problem);
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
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
                    ShowCaptureMenu(list, placement);
                }));
            });
        }

        /// <summary>「ウィンドウを選ぶ」を押したときに出していた会話（選んだ画面は、この会話にだけ許す）。</summary>
        internal static AiTalk _capturePickTab;

        private static void ShowCaptureMenu(System.Collections.Generic.List<CaptureWindow> list, UIElement placement)
        {
            var menu = new ContextMenu { PlacementTarget = placement, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
            menu.Items.Add(Views.FilerView.MenuTitle("Claude が見るウィンドウ（動いても・裏に隠れても、そのウィンドウ）"));
            menu.Items.Add(new Separator());
            var current = _capturePickTab != null ? ScreenOwnWindow(_capturePickTab.Id) : null;
            // アプリごとにまとめる（並びは、そのアプリの一番前の画面の順）
            foreach (var group in list.GroupBy(window => window.Owner))
            {
                foreach (var window in group)
                {
                    var chosen = window;
                    var label = window.Label;
                    if (label.Length > 90) label = label.Substring(0, 90) + "…";
                    if (!window.Onscreen) label += "（今は画面に出ていない。出すまで撮れない）";
                    // 印は、今 Claude に許している画面にだけ付ける
                    var item = new MenuItem { Header = label, IsCheckable = false, IsChecked = current != null && !current.Local && current.Id == window.Id };
                    item.Click += delegate
                    {
                        // 許すのは、「ウィンドウを選ぶ」を押したときに出していた会話だけ（2026-12-15。一覧を読んでいる間に会話を替えた・閉じたら、許さない）
                        var tab = MainWindow.SessionBarTalk();
                        if (tab == null || !AiTalk.Same(tab, _capturePickTab))
                        {
                            MainWindow.SessionStatus("一覧を出したあとで会話を替えたので、選んでいません（もう一度「ウィンドウを選ぶ」を押してください）");
                            return;
                        }
                        SetScreenWindow(tab, chosen);   // 選んだ瞬間に、この会話に許す（枠が出る。app.json には覚えない）
                    };
                    menu.Items.Add(item);
                }
            }
            menu.IsOpen = true;
        }
    }
}
