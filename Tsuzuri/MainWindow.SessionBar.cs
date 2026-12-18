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
    // 上から、最後に渡した状態の一言（右に「ファイル ▾」: Claude が読むファイルの一覧）・プロジェクトフォルダ・画面（Claude が見るウィンドウ）・MeshCentral（Claude がコマンドを動かす端末）。
    // どれも、出している会話（_sessionBarId）のものに効く。ウィンドウはアプリに1つなので、段も1つ（static）。
    public partial class MainWindow
    {
        private static Border _sessionBar;
        private static TextBlock _sessionBarSummary;
        private static Button _sessionBarFiles;
        private static TextBlock _sessionBarProject;
        private static Button _sessionBarProjectPick;
        private static Button _sessionBarProjectClear;
        private static TextBlock _sessionBarCapture;
        private static Button _sessionBarPick;
        private static Button _sessionBarStop;

        /// <summary>段に出している会話（出している端末の会話。しまっていれば null）。</summary>
        private static string _sessionBarId;

        private static AiTab SessionBarTab()
        {
            if (_sessionBarId == null) return null;
            var found = FindAiTab(_sessionBarId);
            return found;
        }

        /// <summary>下の段に出している会話の、MeshCentral の所（Remote/MeshHost.cs）に渡す分（印と名前）。無ければ null。</summary>
        internal static AiTalk SessionBarTalk()
        {
            return TalkOf(SessionBarTab());
        }

        private static AiTalk TalkOf(AiTab tab)
        {
            return tab != null ? new AiTalk(tab.Id, tab.Name) : null;
        }

        /// <summary>セッションの切り替えのウィンドウから出すダイアログの持ち主（MeshCentral の設定・証明書の確かめ）。</summary>
        internal static Window SessionsDialogOwner()
        {
            return DialogOwnerFor(_sessionsWindow);
        }

        /// <summary>その印の会話が、まだ開いているか。</summary>
        internal static bool HasAiTab(string id)
        {
            return FindAiTab(id) != null;
        }

        internal static Brush BarBrush(string key, Brush fallback)
        {
            return (Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null) ?? fallback;
        }

        /// <summary>段を作る（セッションの切り替えのウィンドウを作るときに1回）。</summary>
        private static UIElement BuildSessionBar()
        {
            var muted = BarBrush("TextMuted", Brushes.Gray);
            var buttonStyle = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;

            var grid = new Grid { Margin = new Thickness(4, 2, 4, 0) };
            // 列は、呼び名・ボタン・今の値の順（2026-12-15。利用者の指摘: ボタンが右の端で、左の呼び名から離れすぎて使いづらい。前は 呼び名・値・ボタン）
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < 5; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _sessionBarSummary = new TextBlock { FontSize = 13, Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(14, 4, 8, 2), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_sessionBarSummary, 2);
            grid.Children.Add(_sessionBarSummary);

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

            // Claude が読むファイル（2026-12-10。利用者の判断: 2 段のボタンはふだん見ないので、1 つのボタンにまとめ、押すと一覧を出す）
            label("Claude が読むファイル", 0, "CLAUDE.md・MEMORY.md と、Tsuzuri が渡している指示・今の状態など。右の欄は、最後に話しかけたときに渡した状態");
            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetColumn(top, 1);
            grid.Children.Add(top);
            _sessionBarFiles = button("ファイル ▾", "Claude が読むファイル（CLAUDE.md・MEMORY.md と、Tsuzuri が渡している指示・今の状態・図の書き方・設定（フック））の一覧を出す。押すと開く", top);
            _sessionBarFiles.Click += delegate { ShowSessionBarFiles(); };

            // プロジェクトフォルダ（この会話のもの。2026-12-10 から、打つ欄でなくボタン。利用者の判断: 選ぶと、そのフォルダで Claude Code を起動し直す。MainWindow.AiProject.cs）
            label("プロジェクトフォルダ", 2, "この会話で扱うプロジェクトのフォルダ。選ぶと、その会話を閉じて、そのフォルダで新しい会話を起動し直す（起動する前に尋ねる）");
            _sessionBarProject = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(14, 0, 8, 0) };
            Grid.SetRow(_sessionBarProject, 2);
            Grid.SetColumn(_sessionBarProject, 2);
            grid.Children.Add(_sessionBarProject);
            var projectButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetRow(projectButtons, 2);
            Grid.SetColumn(projectButtons, 1);
            grid.Children.Add(projectButtons);
            _sessionBarProjectPick = button("フォルダを選ぶ", "フォルダを選ぶと、この会話を閉じて、そのフォルダで Claude Code の新しい会話を起動し直す（起動する前に尋ねる。今の会話の続きには戻らない）。\nプロジェクトの CLAUDE.md・.claude の設定も読まれ、Claude が尋ねずに触れるのはそのフォルダの中になる。", projectButtons);
            _sessionBarProjectPick.Click += delegate
            {
                var tab = SessionBarTab();
                if (tab == null) return;
                var folder = Tsuzuri.Views.FolderPicker.Pick(DialogOwnerFor(_sessionsWindow), "プロジェクトフォルダ（そのフォルダで会話を起動し直す）", tab.Project, SessionStatus);
                if (folder != null) RestartInProject(tab, folder, DialogOwnerFor(_sessionsWindow), SessionStatus);
            };
            _sessionBarProjectClear = button("外す", "プロジェクトフォルダの指定をやめ、この会話を閉じて、Tsuzuri の決まったフォルダで新しい会話を起動し直す（起動する前に尋ねる）", projectButtons);
            _sessionBarProjectClear.Click += delegate
            {
                var tab = SessionBarTab();
                if (tab != null) RestartInProject(tab, null, DialogOwnerFor(_sessionsWindow), SessionStatus);
            };

            // 画面（Claude が見る・録画するウィンドウ。「ウィンドウを選ぶ」の許しは選んだ会話だけ。2026-12-15。会話ごとに別のウィンドウを同時に持てる）
            label("画面", 3, "「ウィンドウを選ぶ」で選んだウィンドウを、「停止」を押すまで、この会話の Claude が自分の好きなときに見る・しばらく録画することができる（会話ごと。ほかの会話からは見られない。会話を閉じると切れる。会話ごとに別のウィンドウを同時に選べ、ほかの会話で選んでも、こちらは切れない。ブラウザの「AI に任せる」・図エディタの「AI に見せる」で許した画面は、どの会話からも見られるが、ウィンドウを選んである会話は、選んだウィンドウのほうを見る）。マウスとキーボードの操作はさせない");
            _sessionBarCapture = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(14, 0, 8, 0) };
            Grid.SetRow(_sessionBarCapture, 3);
            Grid.SetColumn(_sessionBarCapture, 2);
            grid.Children.Add(_sessionBarCapture);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetRow(buttons, 3);
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);
            // 並びは、ウィンドウを選ぶ → 停止（利用者の指示。2026-12-09: 印でなくボタンで。2026-12-10: 範囲・添付・操作をやめ、見るだけに。Capture/WatchHost.Grant.cs）
            _sessionBarPick = button("ウィンドウを選ぶ", "Claude が見るウィンドウを選ぶ（Mac で開いている画面の一覧。Coherence の Windows の画面も出る）。\n選んだ瞬間から「停止」を押すまで、この会話の Claude は、そのウィンドウを自分の好きなときに見る・しばらく録画することができる（会話ごと。ほかの会話からは見られず、会話ごとに別のウィンドウを同時に選べる。会話を閉じると切れる。起動のたびに切）。マウスとキーボードの操作はさせない。\n対象は、そのウィンドウそのもの: 動いても・ほかの画面の裏に隠れても、そのウィンドウを追う（周りに赤い枠が出る）。そこから出たメニューやダイアログは、別の画面なので写らない", buttons);
            _sessionBarPick.Click += delegate
            {
                if (SessionBarTab() == null) return;
                if (!WatchHost._captureBusy) WatchHost._capturePickTab = SessionBarTalk();   // 一覧を聞いている最中の押し直しでは替えない（出てくる一覧は、前に押した会話のもの）
                WatchHost.PickCaptureWindow(_sessionBarPick, SessionStatus);
            };
            _sessionBarStop = button("停止", "この会話の Claude が画面を見る・録画することを、止める（枠が消える。この会話の動いている録画も止まる。ほかの会話で選んだウィンドウはそのまま）。もう一度許すには、「ウィンドウを選ぶ」で選び直す。\nこの会話でウィンドウを選んでいなくて、ブラウザ・図エディタを見せているときは、それを止める（どの会話からも見られなくなる）", buttons);
            _sessionBarStop.IsEnabled = false;
            _sessionBarStop.Click += delegate { WatchHost.StopScreenFor(SessionBarTalk()); };

            // COM（Excel・Outlook）のオン・オフ（2026-12-10。COM のエクスプローラの画面の代わり。オンは会話ごと（2026-12-15）。Office/ComAccess.cs）
            ComAccess.BuildSessionBarCom(grid, 1, label, button);

            // MeshCentral の端末（Claude がコマンドを動かす端末。許しは会話ごと（2026-12-15）。2026-12-10。Remote/MeshHost.cs）
            MeshHost.BuildSessionBarMesh(grid, 4, label, button);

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

        internal static void SessionStatus(string message)
        {
            if (_sessionsWindow != null) _sessionsWindow.Status(message);
        }

        /// <summary>出している端末が替わった（セッションの切り替えのウィンドウから）。段を出し直す。</summary>
        private static void OnSessionLiveChanged(string id)
        {
            _sessionBarId = id;
            RefreshSessionBar();
        }

        /// <summary>段を、出している会話の分で出し直す（渡した・選んだ画面を替えた・プロジェクトフォルダを入れた・会話を替えた）。</summary>
        internal static void RefreshSessionBar()
        {
            if (_sessionBar == null) return;
            var found = _sessionBarId != null ? FindAiTab(_sessionBarId) : null;
            var tab = found;
            _sessionBar.IsEnabled = tab != null;

            _sessionBarSummary.Text = tab != null && tab.Summary != null ? tab.Summary : "Claude に話しかけると、渡した状態（前に出ているエディタの文書・ページ・カーソルの行）をここに出します";
            var project = tab != null ? tab.Project : null;
            _sessionBarProject.Text = project ?? "指定なし";
            _sessionBarProject.ToolTip = project;
            _sessionBarProject.Foreground = BarBrush(project != null ? "TextPrimary" : "TextMuted", Brushes.Gray);
            _sessionBarProjectClear.Visibility = project != null ? Visibility.Visible : Visibility.Collapsed;

            PaintSessionBarCapture();
            ComAccess.PaintSessionBarCom();    // COM・MeshCentral は会話ごと（2026-12-15）。出している会話の分を出す
            MeshHost.PaintSessionBarMesh();
        }

        /// <summary>「画面」の行だけを出し直す（見張りの間は、秒が進むたびに呼ぶ）。</summary>
        internal static void PaintSessionBarCapture()
        {
            if (_sessionBar == null) return;
            var found = _sessionBarId != null ? FindAiTab(_sessionBarId) : null;
            // 出している会話が見られる対象だけを出す（その会話で選んだウィンドウ。無ければ、ブラウザ・図エディタの画面。ほかの会話で選んだウィンドウは出さない。2026-12-15）
            var watching = found != null ? WatchHost.WatchingLabelFor(found.Id) : null;
            var allowed = WatchHost.ScreenLabelFor(TalkOf(found));
            _sessionBarCapture.Text = watching ?? allowed ?? "未選択（「ウィンドウを選ぶ」で、この会話の Claude が見るウィンドウを選ぶ）";
            _sessionBarCapture.Foreground = BarBrush(allowed != null || watching != null ? "TextPrimary" : "TextMuted", Brushes.Gray);
            _sessionBarStop.IsEnabled = allowed != null;
        }

        /// <summary>「ファイル ▾」: Claude が読むファイルの一覧をメニューで出す（ファイルがあるかは裏で見てから出す）。</summary>
        private static void ShowSessionBarFiles()
        {
            var tab = SessionBarTab();
            if (tab == null) return;
            var host = AppAi;   // 受け持ちはアプリに 1 つ
            var folder = !string.IsNullOrEmpty(tab.Folder) ? tab.Folder : AppSessionFolder();
            var tsuzuri = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("指示", Path.Combine(AiFiles.Folder, "instructions.md")),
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
                    if (_sessionBarFiles == null || SessionBarTab() != tab) return;   // 待つ間に会話を替えた
                    var menu = new ContextMenu { PlacementTarget = _sessionBarFiles, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                    AddAiFileItems(menu, "Claude Code", claude);   // .md はエディタで開く（しまっていれば出す。OpenAiFile）
                    AddAiFileItems(menu, "Tsuzuri", exists);
                    if (menu.Items.Count == 0) return;
                    menu.IsOpen = true;
                }));
            });
        }

        /// <summary>今出しているアプリの呼び名（渡した状態の一言に使う）。</summary>
        private static string ShownAppsLabel()
        {
            var names = new List<string>();
            if (MailHost.MailOpen) names.Add("メーラー");
            if (CalendarOnTop) names.Add("カレンダー");
            if (LauncherShown) names.Add("ランチャー");
            if (DrawingHost.DrawingShown) names.Add("図エディタ");
            return names.Count > 0 ? string.Join("・", names) : "出しているアプリなし";
        }
    }
}
