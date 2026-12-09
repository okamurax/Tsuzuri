using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Tsuzuri
{
    // MainWindow の一部: セッションの切り替えのウィンドウの、出した端末の下の段（2026-12-07。利用者の判断: AI の欄の下端の項目のうち、
    // エディタに結びつけない会話でも要るものを置く。カーソルの固定は文書を扱わないので置かない）。
    // 上から、最後に渡した状態の一言・Claude が読むファイルのボタン（2段）・プロジェクトフォルダ・画面（撮って付ける）。
    // どれも、出している会話（_sessionBarId）のものに効く。ウィンドウはアプリに1つなので、段も1つ（static）。
    public partial class MainWindow
    {
        private static Border _sessionBar;
        private static TextBlock _sessionBarSummary;
        private static StackPanel _sessionBarFiles;
        private static TextBox _sessionBarProject;
        private static TextBlock _sessionBarCapture;
        private static Button _sessionBarPick;
        private static Button _sessionBarSend;
        private static Button _sessionBarRange;
        private static Button _sessionBarStop;

        /// <summary>段に出している会話（出している端末の会話。しまっていれば null）。</summary>
        private static string _sessionBarId;

        /// <summary>会話を替えて欄に入れ直している最中（そのときの TextChanged は会話に書かない）。</summary>
        private static bool _sessionBarRefreshing;

        private static int _sessionBarGeneration;

        /// <summary>
        /// 最後に使った会話（セッションの切り替えで出した会話）。ランチャーのファイラーの「このフォルダをプロジェクトフォルダにする」が渡す先。
        /// </summary>
        private static AiTab _lastTerminalTab;

        /// <summary>ファイラーのボタンが渡す会話。最後に使った会話がもう無ければ null。</summary>
        private static AiTab ProjectTargetTab()
        {
            var last = _lastTerminalTab;
            return last != null && AllAiTabs.Contains(last) ? last : null;
        }

        private static AiTab SessionBarTab()
        {
            if (_sessionBarId == null) return null;
            var found = FindAiTab(_sessionBarId);
            return found;
        }

        private static Brush BarBrush(string key, Brush fallback)
        {
            return (Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null) ?? fallback;
        }

        /// <summary>段を作る（セッションの切り替えのウィンドウを作るときに1回）。</summary>
        private static UIElement BuildSessionBar()
        {
            var muted = BarBrush("TextMuted", Brushes.Gray);
            var buttonStyle = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;

            var grid = new Grid { Margin = new Thickness(4, 2, 4, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (var i = 0; i < 4; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _sessionBarSummary = new TextBlock { FontSize = 13, Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 4, 8, 2) };
            Grid.SetColumnSpan(_sessionBarSummary, 3);
            grid.Children.Add(_sessionBarSummary);

            _sessionBarFiles = new StackPanel { Margin = new Thickness(2, 0, 2, 2) };
            Grid.SetRow(_sessionBarFiles, 1);
            Grid.SetColumnSpan(_sessionBarFiles, 3);
            grid.Children.Add(_sessionBarFiles);

            Func<string, int, string, TextBlock> label = (text, row, tip) =>
            {
                var block = new TextBlock { Text = text, FontSize = 12, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0), ToolTip = tip };
                Grid.SetRow(block, row);
                grid.Children.Add(block);
                return block;
            };
            Func<string, string, Panel, Button> button = (text, tip, panel) =>
            {
                var created = new Button { Content = text, ToolTip = tip, FontSize = 12, Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(6, 2, 0, 2), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
                if (buttonStyle != null) created.Style = buttonStyle;
                panel.Children.Add(created);
                return created;
            };

            // プロジェクトフォルダ（この会話のもの）
            label("プロジェクトフォルダ", 2, "この会話で扱うプロジェクトのフォルダ。入れておくと、話しかけるたびに Claude に伝える");
            _sessionBarProject = new TextBox
            {
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 8, 2),
                AllowDrop = true,
                Background = Brushes.Transparent,
                BorderBrush = BarBrush("BorderBrushSoft", Brushes.Gray),
                BorderThickness = new Thickness(0, 0, 0, 1),
                CaretBrush = BarBrush("TextPrimary", Brushes.White),
                Foreground = BarBrush("TextPrimary", Brushes.White),
                ToolTip = "空なら「指定なし」と伝える。ランチャーのファイラーの「このフォルダをプロジェクトフォルダにする」でも入る（最後に使った会話に入る。打つ・エクスプローラーから落とすのでも入る）",
            };
            Grid.SetRow(_sessionBarProject, 2);
            Grid.SetColumn(_sessionBarProject, 1);
            Grid.SetColumnSpan(_sessionBarProject, 2);
            grid.Children.Add(_sessionBarProject);
            _sessionBarProject.TextChanged += delegate
            {
                var tab = SessionBarTab();
                if (_sessionBarRefreshing || tab == null) return;
                var text = _sessionBarProject.Text.Trim().Trim('"');
                tab.Project = text.Length == 0 ? null : text;
            };
            _sessionBarProject.LostKeyboardFocus += delegate { StoreSessionBarTab(); };
            _sessionBarProject.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                StoreSessionBarTab();
                if (_sessions != null) _sessions.FocusLiveTerminal();
            };
            _sessionBarProject.PreviewDragOver += (sender, e) =>
            {
                e.Effects = DroppedFolder(e.Data) != null ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            _sessionBarProject.PreviewDrop += (sender, e) =>
            {
                var folder = DroppedFolder(e.Data);
                if (folder == null) return;
                e.Handled = true;
                _sessionBarProject.Text = folder;
                StoreSessionBarTab();
            };

            // 画面（撮って、この会話に画像として付ける。選んだ画面は会話どうしで共有）
            label("画面", 3, "「キャプチャ画像を添付」を押すたびに、選んだ画面を撮って、この会話に画像として付ける（送るのは自分）。前に渡したときから変わった所だけを付ける・変わっていなければ付けない（Shift を押しながらで、いつも全体）");
            _sessionBarCapture = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(_sessionBarCapture, 3);
            Grid.SetColumn(_sessionBarCapture, 1);
            grid.Children.Add(_sessionBarCapture);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetRow(buttons, 3);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
            // 並びは、ウィンドウを選ぶ → ウィンドウ範囲を選ぶ → 停止 → キャプチャ画像を添付（利用者の指示。2026-12-09: 印でなくボタンで。録画と操作を分けず、
            // 選んだ瞬間から「停止」まで、Claude は見る・録画する・操作するのどれもできる。対象の周りに枠が出る。MainWindow.Operate.cs）
            _sessionBarPick = button("ウィンドウを選ぶ", "Claude が見て操作するウィンドウを選ぶ（Mac で開いている画面の一覧。Coherence の Windows の画面も出る）。\n選んだ瞬間から「停止」を押すまで、Claude は、そのウィンドウを見る・録画する・マウスとキーボードで操作することができる（全部の会話で共有。起動のたびに切）。\n対象は、そのウィンドウそのもの: 動いても・ほかの画面の裏に隠れても、そのウィンドウを追う（周りに赤い枠が出る）。そこから出たメニューやダイアログは、別の画面なので、Claude には見えない（それも操作させるなら「ウィンドウ範囲を選ぶ」）。\n自分でマウスやキーボードを触っている間は、Claude は操作しない。Tsuzuri 自身の画面と、設定の画面は操作させない", buttons);
            _sessionBarPick.Click += delegate
            {
                var tab = SessionBarTab();
                if (tab == null) return;
                PickCaptureWindow(false, _sessionBarPick, tab, SessionStatus, FocusSessionTerminal, false);
            };
            _sessionBarRange = button("ウィンドウ範囲を選ぶ", "Claude が見て操作する範囲を、ウィンドウで選ぶ。\n選んだ瞬間から「停止」を押すまで、Claude は、その範囲を見る・録画する・マウスとキーボードで操作することができる（全部の会話で共有。起動のたびに切）。\n対象は、選んだときにそのウィンドウがあった、画面の上の範囲: そのあとウィンドウが動いても、範囲は動かない（周りに赤い枠が出る）。範囲に今見えているもの（メニュー・ダイアログ・重なったほかの画面も）が見え、操作される。\n自分でマウスやキーボードを触っている間は、Claude は操作しない。Tsuzuri 自身の画面と、設定の画面は操作させない", buttons);
            _sessionBarRange.Click += delegate
            {
                var tab = SessionBarTab();
                if (tab == null) return;
                PickCaptureWindow(false, _sessionBarRange, tab, SessionStatus, FocusSessionTerminal, true);
            };
            _sessionBarStop = button("停止", "Claude が画面を見る・録画する・操作することを、止める（枠が消える。動いている録画も止まる）。もう一度許すには、「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で選び直す", buttons);
            _sessionBarStop.IsEnabled = false;
            _sessionBarStop.Click += delegate { SetOperateAllowed(false); };
            _sessionBarSend = button("キャプチャ画像を添付", "選んだ画面を今撮って、この会話に画像として付ける（クリップボードの中身は撮った画像に替わる）。\nこの会話に前に渡したときから変わった所だけを付ける・変わっていなければ付けない。Shift を押しながら押すと、比べずに全体を付ける", buttons);
            _sessionBarSend.Click += delegate
            {
                var tab = SessionBarTab();
                if (tab == null) return;
                SendCapture(tab, SessionStatus, FocusSessionTerminal, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
            };

            _sessionBar = new Border
            {
                BorderBrush = BarBrush("BorderBrushSoft", Brushes.Gray),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Margin = new Thickness(0, 6, 0, 0),
                Child = grid,
            };
            RefreshSessionBar();
            return _sessionBar;
        }

        private static void SessionStatus(string message)
        {
            if (_sessionsWindow != null) _sessionsWindow.Status(message);
        }

        private static void FocusSessionTerminal()
        {
            if (_sessions != null) _sessions.FocusLiveTerminal();
        }

        /// <summary>入れたプロジェクトフォルダを、次の起動でも戻すよう覚える（app.json の sessionTabs に書く）。</summary>
        private static void StoreSessionBarTab()
        {
            var found = _sessionBarId != null ? FindAiTab(_sessionBarId) : null;
            if (found != null) found.Host.Store();
        }

        /// <summary>出している端末が替わった（セッションの切り替えのウィンドウから）。段を出し直し、ファイラーのボタンが渡す先にする。</summary>
        private static void OnSessionLiveChanged(string id)
        {
            _sessionBarId = id;
            var found = id != null ? FindAiTab(id) : null;
            if (found != null) _lastTerminalTab = found;
            RefreshSessionBar();
            var front = FrontWindow();
            PaintFilerUseFolder();
        }

        /// <summary>段を、出している会話の分で出し直す（渡した・選んだ画面を替えた・プロジェクトフォルダを入れた・会話を替えた）。</summary>
        private static void RefreshSessionBar()
        {
            if (_sessionBar == null) return;
            var found = _sessionBarId != null ? FindAiTab(_sessionBarId) : null;
            var tab = found;
            _sessionBar.IsEnabled = tab != null;

            _sessionBarSummary.Text = tab != null && tab.Summary != null ? tab.Summary : "Claude に話しかけると、渡した状態（前に出ているエディタの文書・ページ・カーソルの行）をここに出します";
            _sessionBarRefreshing = true;
            try
            {
                var project = tab != null ? tab.Project ?? string.Empty : string.Empty;
                if (_sessionBarProject.Text != project) _sessionBarProject.Text = project;
            }
            finally
            {
                _sessionBarRefreshing = false;
            }

            PaintSessionBarCapture();

            RefreshSessionBarFiles(found);
        }

        /// <summary>「画面」の行だけを出し直す（見張りの間は、秒が進むたびに呼ぶ）。</summary>
        private static void PaintSessionBarCapture()
        {
            if (_sessionBar == null) return;
            var found = _sessionBarId != null ? FindAiTab(_sessionBarId) : null;
            var target = found != null ? AppCore.Settings.CaptureWindow : null;
            var watching = WatchingLabel();
            var allowed = OperatingLabel();
            _sessionBarCapture.Text = watching ?? allowed ?? (target != null ? target.Label + "（Claude には許していない）" : "未選択（「ウィンドウを選ぶ」か「ウィンドウ範囲を選ぶ」で、対象の画面を選ぶ）");
            _sessionBarCapture.Foreground = BarBrush(target != null || watching != null ? "TextPrimary" : "TextMuted", Brushes.Gray);
            _sessionBarStop.IsEnabled = _operateAllowed;
        }

        /// <summary>Claude が読むファイルのボタン（2段。ファイルがあるかは裏で見る）。</summary>
        private static void RefreshSessionBarFiles(AiTab found)
        {
            var generation = ++_sessionBarGeneration;
            if (found == null)
            {
                _sessionBarFiles.Children.Clear();
                return;
            }
            var tab = found;
            var host = tab.Host;
            var folder = !string.IsNullOrEmpty(tab.Folder) ? tab.Folder : AppSessionFolder();
            var tsuzuri = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("指示", Path.Combine(AiFolder, "instructions.md")),
                new KeyValuePair<string, string>("今の状態", host.TabContextPath(tab)),
                new KeyValuePair<string, string>("図の書き方", AiDrawingFormat),
                new KeyValuePair<string, string>("設定（フック）", host.SettingsPath),
            };
            System.Threading.Tasks.Task.Run(() =>
            {
                var claude = ClaudeCodeFiles(folder);
                var exists = tsuzuri.Where(file => !string.IsNullOrEmpty(file.Value) && File.Exists(file.Value))
                    .Select(file => new AiFile { Label = file.Key, Path = file.Value, Exists = true }).ToList();
                AppDispatcher.BeginInvoke(new Action(delegate
                {
                    if (generation != _sessionBarGeneration || _sessionBarFiles == null) return;   // 後から頼んだ分がある
                    _sessionBarFiles.Children.Clear();
                    var first = MakeAiFileRow("Claude Code", claude, RefreshSessionBar);   // .md はエディタで開く（しまっていれば出す。OpenAiFile）
                    if (first != null) _sessionBarFiles.Children.Add(first);
                    var second = MakeAiFileRow("Tsuzuri", exists, RefreshSessionBar);
                    if (second != null) _sessionBarFiles.Children.Add(second);
                }));
            });
        }

        /// <summary>今出しているアプリの呼び名（渡した状態の一言に使う）。</summary>
        private static string ShownAppsLabel()
        {
            var names = new List<string>();
            if (MailOpen) names.Add("メーラー");
            if (CalendarOnTop) names.Add("カレンダー");
            if (LauncherShown) names.Add("ランチャー");
            if (ComExplorerOpen) names.Add("COM のエクスプローラ");
            if (DrawingShown) names.Add("図エディタ");
            return names.Count > 0 ? string.Join("・", names) : "出しているアプリなし";
        }
    }
}
