using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Tsuzuri.Views;

namespace Tsuzuri
{
    /// <summary>
    /// アプリの本体（2026-12-08。利用者の判断: エディタを特別扱いせず、エディタ・セッションの切り替え・メーラー・カレンダーなどを対等なアプリにする）。
    /// どの画面にも属さず、アプリに1つ。設定、つまみで出すアプリのウィンドウの一覧、全部の画面のつまみを持つ。
    /// 組み替えの段階（memory の「画面の作りの組み替え」・SPEC 4章）: 1a でここに一覧とつまみを移した。アプリのウィンドウの中身を作るのは、まだ MainWindow の部分クラス。
    /// </summary>
    internal static class AppCore
    {
        /// <summary>設定（app.json）。App.OnStartup で読んで置く。どの画面も同じものを使う。</summary>
        internal static AppSettings Settings { get; set; }

        /// <summary>作ったアプリのウィンドウ（キーごと）。</summary>
        internal static readonly Dictionary<string, AppWindow> AppWindows = new Dictionary<string, AppWindow>();

        /// <summary>全部の画面（エディタの画面とアプリのウィンドウ）の左下のつまみ。</summary>
        private static readonly List<AppSideTabs> Tabs = new List<AppSideTabs>();

        /// <summary>
        /// 利用者が最後に触った（前に出した）ウィンドウ（2026-12-04）。"editor"（エディタの画面）・"launcher"・"calendar"・"mail"・"com"・"drawing"。
        /// AI の欄で話しかけるとエディタの窓に移るので、AI の欄の端末に移る前の分を覚えておく（エディタの窓に戻ったのが AI の欄に入るためなら、エディタにしない）。
        /// </summary>
        internal static string LastTouchedApp = "editor";

        /// <summary>アプリのウィンドウを作る（初めて出すとき）。出した・隠したら全部の画面のつまみを塗り直し、前に出たら最後に触ったものとして覚える。</summary>
        internal static AppWindow CreateAppWindow(string title, UIElement content, string key, bool touched = true)
        {
            var window = new AppWindow(title, content, Settings.AppWindowOf(key), Settings.Save);
            window.ShownChanged += delegate
            {
                PaintTabs();
                if (!window.IsVisible && LastTouchedApp == key) LastTouchedApp = "editor";
            };
            // touched が false なら、最後に触ったものに数えない（セッションの切り替え。AI に頼む相手ではないため。2026-12-05）
            if (touched) window.Activated += delegate { LastTouchedApp = key; };
            // しまった（最小化）ら、隠したときと同じくエディタに戻す（利用者には見えていないため。2026-12-04 のレビュー）
            window.StateChanged += delegate
            {
                if (window.WindowState == WindowState.Minimized && LastTouchedApp == key) LastTouchedApp = "editor";
                PaintTabs();   // しまった・戻したら、つまみの色も（2026-12-07 のレビュー）
            };
            var tabs = new AppSideTabs(key);
            window.SetTabs(tabs);
            AddTabs(tabs, window);
            AppWindows[key] = window;
            return window;
        }

        /// <summary>
        /// 画面の左下のつまみをつなぐ（2026-12-07。どの画面も同じ部品）。押すと、そのアプリのウィンドウをこの画面の場所に呼んでくる（Summon）。
        /// 右クリックで閉じる（Close）。画面を閉じたら一覧から外す。
        /// </summary>
        internal static void AddTabs(AppSideTabs tabs, Window owner)
        {
            tabs.Clicked += target => Summon(target, owner);
            tabs.RightClicked += Close;
            tabs.HoverChanged += PaintTabs;
            Tabs.Add(tabs);
            owner.Closed += delegate { Tabs.Remove(tabs); };
            tabs.SetBadge(Tsuzuri.Mail.MailBadge.Label(Tsuzuri.Mail.MailBadge.Shared.Total));
            PaintTabs();
        }

        /// <summary>全部の画面のつまみに、未読の数を出す。</summary>
        internal static void SetBadge(string label)
        {
            foreach (var tabs in Tabs) tabs.SetBadge(label);
        }

        /// <summary>つまみで出すアプリの呼び名（つまみの説明に使う）。</summary>
        internal static string AppName(string key)
        {
            switch (key)
            {
                case "editor": return "エディタ";
                case "mail": return "メール";
                case "calendar": return "カレンダー";
                case "launcher": return "ランチャー";
                case "com": return "COM のエクスプローラ";
                case "drawing": return "図エディタ";
                case "sessions": return "セッションの切り替え";
                default: return key;
            }
        }

        /// <summary>どのウィンドウのつまみも塗り直す（出した・隠した・マウスが載った）。</summary>
        internal static void PaintTabs()
        {
            foreach (var tabs in Tabs)
            {
                var owner = tabs.Owner;
                tabs.Paint(MainWindow.AppShown, key => TabTip(key, owner));
            }
        }

        /// <summary>つまみの説明。owner はつまみを置いたウィンドウ。</summary>
        private static string TabTip(string key, string owner)
        {
            if (key == "exit") return "Tsuzuri を終了する（ツールバーの「終了」と同じ。保存していない文書があれば尋ねる）";
            var where = key == "editor" ? "エディタの画面" : AppName(key) + "のウィンドウ";
            var close = key == "editor" ? "右クリックで、前に出ているエディタの画面を閉じる（その画面の × と同じ。最後の画面なら Tsuzuri を終える）" : "右クリックで閉じる（ウィンドウの × と同じ）";
            if (key == owner) return "このウィンドウ（" + AppName(key) + "）。" + close;
            var tip = AppName(key) + "をここに出す（" + where + "を、このウィンドウと同じ場所・大きさに移して前に出す。このウィンドウは閉じずに後ろに残る）。" + close;
            return key == "mail" ? tip + MainWindow.MailBadgeTip() : tip;
        }

        /// <summary>
        /// つまみを押した（2026-12-07。利用者の判断）: key のアプリのウィンドウを、from と同じ場所・大きさ（最大化も）に移して前に出す。
        /// ウィンドウはアプリに1つのままで、別の場所にあればそこからいなくなる。from は閉じずに後ろに残す（書きかけのメールなどを捨てるか尋ねないように）。
        /// 自分のつまみは何もしない。まだ作っていなければ、覚えの位置を from に合わせてから作る。
        /// エディタ（"editor"。前に出ている画面を呼んでくる）と「終了」（"exit"）もつまみにある。
        /// </summary>
        private static void Summon(string key, Window from)
        {
            if (key == "exit")
            {
                MainWindow.ExitApp();
                return;
            }
            if (key == "editor")
            {
                if (from is MainWindow) return;   // エディタの画面の自分のつまみ
                MainWindow.SummonEditor(from);
                return;
            }
            AppWindow target;
            AppWindows.TryGetValue(key, out target);
            if (target == from) return;
            var bounds = BoundsOf(from);
            var maximized = from.WindowState == WindowState.Maximized;
            if (bounds.IsEmpty || double.IsNaN(bounds.Left)) return;
            if (target != null)
            {
                if (target.WindowState != WindowState.Normal) target.WindowState = WindowState.Normal;
                target.Left = bounds.Left;
                target.Top = bounds.Top;
                target.Width = bounds.Width;
                target.Height = bounds.Height;
                if (maximized && target.IsVisible) target.WindowState = WindowState.Maximized;
            }
            else
            {
                var state = Settings.AppWindowOf(key);
                state.Left = Math.Floor(bounds.Left);
                state.Top = Math.Floor(bounds.Top);
                state.Width = Math.Floor(bounds.Width);
                state.Height = Math.Floor(bounds.Height);
                state.Maximized = maximized;
            }
            MainWindow.ShowApp(key);
            // 隠していたウィンドウは、出してから最大化する（隠したまま最大化すると、出したときに元の画面で最大化することがある）
            if (target != null && maximized && target.IsVisible && target.WindowState != WindowState.Maximized) target.WindowState = WindowState.Maximized;
        }

        /// <summary>ウィンドウの元の位置・大きさ（最大化・最小化していれば、戻したときのもの）。</summary>
        internal static Rect BoundsOf(Window window)
        {
            return window.WindowState == WindowState.Normal ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight) : window.RestoreBounds;
        }

        /// <summary>
        /// つまみを右クリックした（2026-12-07。利用者の希望）: そのアプリのウィンドウを閉じる（ウィンドウの × と同じ。アプリのウィンドウは隠すだけで、書きかけのメールなどは × と同じに尋ねる）。
        /// エディタは、前に出ているエディタの画面を閉じる（その画面の × と同じ。最後の画面なら Tsuzuri を終える。保存していない文書があれば尋ねる）。出していなければ何もしない。
        /// </summary>
        private static void Close(string key)
        {
            if (key == "exit") return;
            if (key == "editor")
            {
                MainWindow.CloseFrontEditor();
                return;
            }
            AppWindow window;
            if (!AppWindows.TryGetValue(key, out window) || window == null || window.IsClosed || !window.IsVisible) return;
            if (window.IsClosing)   // もう × の確かめを尋ねている（もう一度 Close すると例外）
            {
                window.Activate();
                return;
            }
            window.Close();   // AppWindow は × で隠すだけ（CanHide が断れば隠さない）
        }

        /// <summary>
        /// つまみ・Alt+キー: 出していれば（しまって（最小化して）いなければ）しまう（ウィンドウの × と同じ。2026-12-04。利用者の希望: もう一度押したらしまう）。
        /// 出していない・しまっているなら show で出す（前に出す）。しまったら true。
        /// </summary>
        internal static bool HideIfShown(AppWindow window)
        {
            if (window == null || window.IsClosed || !window.IsVisible || window.WindowState == WindowState.Minimized) return false;
            if (window.IsClosing)   // もう × の確かめを尋ねている（もう一度 Close すると例外。2026-12-07 の安定性のレビュー）
            {
                window.Activate();
                return true;
            }
            window.Close();   // AppWindow は × で隠すだけ（CanHide が断れば隠さない）
            return true;
        }

        /// <summary>アプリのウィンドウを出す。activate が false なら前に出さない（起動したときに戻す）。</summary>
        internal static void ShowAppWindow(AppWindow window, bool activate)
        {
            if (window == null || window.IsClosed) return;
            if (activate)
            {
                window.Bring();
                return;
            }
            if (window.IsVisible) return;
            window.ShowActivated = false;
            window.Show();
            window.ShowActivated = true;
        }

        /// <summary>アプリを終えるとき（最後の画面を閉じるとき）。アプリのウィンドウを本当に閉じる（隠したウィンドウが残ると、アプリが終わらないため）。</summary>
        internal static void CloseAppWindows()
        {
            foreach (var window in AppWindows.Values.ToList())
            {
                window.Ending = true;
                if (!window.IsClosing && !window.IsClosed) window.Close();   // 確かめの最中なら、答えたあとに閉じ直す（AppWindow.OnClosing）
            }
            AppWindows.Clear();
        }
    }
}
