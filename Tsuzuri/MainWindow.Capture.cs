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
    // MainWindow の一部: AI の欄の下端の「画面」の行（2026-12-03。SPEC 19章。利用者の希望: Mac のスクリーンショットを保存して貼るのが毎回面倒）。
    //
    // 一度「選ぶ」で画面を選んでおけば、「渡す」を押すたびにその画面を撮り、選んでいる会話の Claude Code に画像として付ける（送るのは利用者）。
    // 撮るのは Mac の受け口（tools/mac-capture。Capture/MacCapture.cs）。Coherence なら Windows のアプリの画面も Mac の画面として出ているので、
    // Mac と Windows の画面を同じ一覧から選べ、ほかの画面の裏にあっても撮れる（Dock にしまった画面は撮れない）。
    // 付けるのは、手で貼るときと同じく、画像をクリップボードに入れて Alt+V（Claude Code がクリップボードの画像を付ける。terminal.html の貼り付けと同じ）。
    // 撮った画像は %LOCALAPPDATA%\Tsuzuri\ai\captures にも残す（3 日で消す）。選んだ画面は app.json（captureWindow）に覚え、全部の画面・会話で共有する。
    public partial class MainWindow
    {
        private TextBlock _captureText;
        private Button _captureSend;
        private Button _capturePick;
        private bool _captureBusy;

        /// <summary>受け口に頼んで待つ時間（撮る・一覧）。</summary>
        private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(8);

        private string CaptureFolder
        {
            get { return string.IsNullOrWhiteSpace(_settings.CaptureFolder) ? MacCapture.DefaultFolder : Environment.ExpandEnvironmentVariables(_settings.CaptureFolder.Trim()); }
        }

        private static string CaptureSaveFolder
        {
            get { return Path.Combine(AiFolder, "captures"); }
        }

        /// <summary>下端の行（プロジェクトフォルダ・カーソルの下）に「画面」の行を足す（EnsureAiPinRows から）。</summary>
        private void AddCaptureRow(Grid rows, Func<string, int, TextBlock> label, Style buttonStyle)
        {
            var row = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            label("画面", row).ToolTip = "「渡す」を押すたびに、選んだ画面（Mac の画面・Coherence の Windows の画面）を撮って、選んでいる会話に画像として付ける（送るのは自分）";

            _captureText = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(_captureText, row);
            Grid.SetColumn(_captureText, 1);
            rows.Children.Add(_captureText);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            Grid.SetRow(buttons, row);
            Grid.SetColumn(buttons, 2);
            rows.Children.Add(buttons);
            Func<string, string, Button> button = (text, tip) =>
            {
                var created = new Button { Content = text, ToolTip = tip, FontSize = 12, Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(6, 2, 0, 2), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
                if (buttonStyle != null) created.Style = buttonStyle;
                buttons.Children.Add(created);
                return created;
            };
            _capturePick = button("選ぶ", "撮る画面を選ぶ（Mac で開いている画面の一覧。Coherence の Windows の画面も出る）");
            _capturePick.Click += delegate { PickCaptureWindow(false); };
            _captureSend = button("渡す", "選んだ画面を今撮って、選んでいる会話に画像として付ける（クリップボードの中身は撮った画像に替わる）");
            _captureSend.Click += delegate { SendCapture(); };
            ShowCaptureTarget();
        }

        private void ShowCaptureTarget()
        {
            if (_captureText == null) return;
            if (_captureSend != null) _captureSend.IsEnabled = !_captureBusy;
            if (_capturePick != null) _capturePick.IsEnabled = !_captureBusy;
            if (_captureBusy) return;   // 「撮っています…」を出したままにする
            var target = _settings.CaptureWindow;
            if (target == null)
            {
                _captureText.Text = "未選択（「選ぶ」で撮る画面を選ぶ）";
                _captureText.Foreground = TryFindResource("TextMuted") as Brush ?? Brushes.Gray;
                _captureText.ToolTip = null;
            }
            else
            {
                _captureText.Text = target.Label;
                _captureText.Foreground = TryFindResource("TextPrimary") as Brush ?? SystemColors.ControlTextBrush;
                _captureText.ToolTip = target.Label + "\n「渡す」で今の様子を撮って付ける";
            }
        }

        private void SetCaptureBusy(bool busy, string text)
        {
            _captureBusy = busy;
            ShowCaptureTarget();
            if (busy && text != null && _captureText != null)
            {
                _captureText.Text = text;
                _captureText.Foreground = TryFindResource("TextMuted") as Brush ?? Brushes.Gray;
            }
        }

        /// <summary>Mac の受け口に画面の一覧を聞き、メニューで選ばせる。sendAfter なら、選んだらそのまま撮って付ける。</summary>
        /// <param name="placement">メニューを出す所（null なら AI の欄の「選ぶ」）。</param>
        /// <param name="tab">付ける会話（null なら AI の欄で選んでいる会話）。status・focus は知らせる先とキーボードを戻す先（null なら AI の欄のもの）。</param>
        private void PickCaptureWindow(bool sendAfter, UIElement placement = null, AiTab tab = null, Action<string> status = null, Action focus = null)
        {
            status = status ?? Status;
            if (_captureBusy) return;
            var folder = CaptureFolder;
            SetCaptureBusy(true, "画面の一覧を聞いています…");
            Task.Run(() =>
            {
                string problem;
                var list = MacCapture.List(folder, CaptureTimeout, out problem);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetCaptureBusy(false, null);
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

        private void ShowCaptureMenu(System.Collections.Generic.List<CaptureWindow> list, bool sendAfter, UIElement placement, AiTab tab, Action<string> status, Action focus)
        {
            var menu = new ContextMenu { PlacementTarget = placement ?? _capturePick, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
            menu.Items.Add(Views.FilerView.MenuTitle("撮る画面（Mac の画面と、Coherence の Windows の画面）"));
            menu.Items.Add(new Separator());
            var current = _settings.CaptureWindow;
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
                        _settings.CaptureWindow = chosen;   // app.json には覚えない（起動し直すと空）
                        ShowCaptureTarget();
                        RefreshSessionBar();   // セッションの切り替えの段にも出す
                        if (sendAfter) SendCapture(tab, status, focus);
                    };
                    menu.Items.Add(item);
                }
            }
            menu.IsOpen = true;
        }

        /// <summary>選んだ画面を撮って、選んでいる会話の Claude Code に画像として付ける。選んでいなければ、まず選ばせる。</summary>
        /// <param name="tab">付ける会話（null なら AI の欄で選んでいる会話。セッションの切り替えの会話にも付ける。2026-12-07）。status・focus は知らせる先とキーボードを戻す先。</param>
        private void SendCapture(AiTab tab = null, Action<string> status = null, Action focus = null)
        {
            if (_captureBusy) return;
            tab = tab ?? _aiTab;
            status = status ?? Status;
            if (tab == null || !tab.View.IsRunning)
            {
                status(tab != null && tab.InSwitcher ? "画像を付ける会話がまだ起動していない" : "画像を付ける会話が無い（AI の欄で会話を開いてから押す）");
                return;
            }
            var target = _settings.CaptureWindow;
            if (target == null)
            {
                PickCaptureWindow(true, null, tab, status, focus);
                return;
            }
            var folder = CaptureFolder;
            var save = Path.Combine(CaptureSaveFolder, "screen-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
            SetCaptureBusy(true, "撮っています… " + target.Label);
            Task.Run(() =>
            {
                MacCapture.Sweep(CaptureSaveFolder);
                CaptureWindow shot;
                string problem;
                var ok = MacCapture.Shot(folder, target, save, CaptureTimeout, out shot, out problem);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    // 撮った画面の番号・題を覚え直す（アプリを起動し直して番号が変わっても、次からはすぐ見つかる）
                    if (ok && shot != null && ReferenceEquals(_settings.CaptureWindow, target) && (shot.Id != target.Id || shot.Title != target.Title))
                    {
                        _settings.CaptureWindow = shot;
                    }
                    SetCaptureBusy(false, null);
                    if (!ok)
                    {
                        // 撮る画面を閉じていた（Mac の受け口の「見つからない」）: 選びを空に戻す（2026-12-08。利用者の希望: 閉じた画面が欄に残らないように）
                        if (problem != null && problem.Contains("画面が見つからない") && ReferenceEquals(_settings.CaptureWindow, target))
                        {
                            _settings.CaptureWindow = null;
                            foreach (var window in OpenWindows) window.ShowCaptureTarget();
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
                    else if (ReferenceEquals(_aiTab, tab) && AiPane.Visibility == Visibility.Visible) FocusAiTerminal(tab);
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
