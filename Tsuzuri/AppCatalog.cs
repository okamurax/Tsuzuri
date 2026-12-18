using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri
{
    /// <summary>つまみで出すアプリ 1 つの決まり（AppCatalog の 1 行）。</summary>
    internal sealed class AppDefinition
    {
        /// <summary>アプリの印（app.json の appWindows・つまみ・AppCore.Summon で使う）。</summary>
        public string Key;
        /// <summary>呼び名（つまみの説明に使う）。</summary>
        public string Name;
        /// <summary>つまみの絵（Segoe Fluent Icons の 1 字）。</summary>
        public string Icon;
        /// <summary>そのアプリのウィンドウを出しているか（つまみの色の見分け）。</summary>
        public Func<bool> IsShown;
        /// <summary>ウィンドウを出す（引数は、前に出すか）。エディタは null（エディタの画面は AppCore が別に扱う）。</summary>
        public Action<bool> Show;
        /// <summary>
        /// 次の起動で出し直す順（1 から。0 は出し直さない）。図エディタ・表エディタは、図・表を開いていないと出せないので出し直さない。
        /// 共通ターミナルと Excel ビューワーも出し直さない。
        /// </summary>
        public int Restore;
    }

    /// <summary>
    /// つまみで出すアプリの一覧（2026-12-18）。並びは、つまみの並び（上から）。
    /// 前は、呼び名（AppCore.AppName）・つまみの絵と並び（Views/AppSideTabs）・出しているか（MainWindow.AppShown）・出す（MainWindow.ShowApp）・
    /// 次の起動で出し直すもの（MainWindow.RestoreAppWindows・StartWithoutEditor）を、別々の所に 1 つずつ書いていた。アプリを足すときは、ここに 1 行足す。
    /// AI に渡す呼び名（最後に触ったウィンドウ・開いているウィンドウの段）は、指示の文とそろえるものなので、ここには置かない（MainWindow.Ai.cs）。
    /// </summary>
    internal static class AppCatalog
    {
        public static readonly IReadOnlyList<AppDefinition> All = new[]
        {
            new AppDefinition { Key = "editor", Name = "エディタ", Icon = "\uE8A5", IsShown = MainWindow.EditorShown, Show = null, Restore = 0 },
            new AppDefinition { Key = "mail", Name = "メール", Icon = "\uE715", IsShown = () => MainWindow.MailOpen, Show = MainWindow.ShowMail, Restore = 3 },
            new AppDefinition { Key = "calendar", Name = "カレンダー", Icon = "\uE787", IsShown = () => MainWindow.CalendarOnTop, Show = MainWindow.ShowCalendarWindow, Restore = 2 },
            new AppDefinition { Key = "launcher", Name = "ランチャー", Icon = "\uE8A9", IsShown = () => MainWindow.LauncherShown, Show = MainWindow.ShowLauncherWindow, Restore = 1 },
            new AppDefinition { Key = "drawing", Name = "図エディタ", Icon = "\uE70F", IsShown = () => MainWindow.DrawingShown, Show = activate => MainWindow.ShowDrawingWindow(), Restore = 0 },
            new AppDefinition { Key = "table", Name = "表エディタ", Icon = "\uE80A", IsShown = () => MainWindow.TableShown, Show = activate => MainWindow.ShowTableWindow(), Restore = 0 },   // 表エディタ（2026-12-11。表の格子の形）
            new AppDefinition { Key = "sessions", Name = "セッションの切り替え", Icon = "\uE8BD", IsShown = () => MainWindow.SessionsShown, Show = MainWindow.ShowSessions, Restore = 4 },
            new AppDefinition { Key = "terminals", Name = "共通ターミナル", Icon = "\uE756", IsShown = () => TerminalsHost.TerminalsShown, Show = TerminalsHost.ShowTerminals, Restore = 0 },   // 共通ターミナル（2026-12-09。前はセッションの切り替えのウィンドウの右の列）
            new AppDefinition { Key = "browser", Name = "ブラウザ", Icon = "\uE774", IsShown = () => BrowserHost.BrowserShown, Show = BrowserHost.ShowBrowser, Restore = 5 },   // ブラウザ（2026-12-09。地球の形）
            new AppDefinition { Key = "mattermost", Name = "Mattermost", Icon = "\uE716", IsShown = () => MattermostHost.MattermostShown, Show = MattermostHost.ShowMattermost, Restore = 6 },   // Mattermost（2026-12-14。人が 2 人の形。初めは吹き出しの形で、セッションの切り替えと同じだった）
            new AppDefinition { Key = "pdf", Name = "PDF ビューワー", Icon = "\uEA90", IsShown = () => PdfHost.PdfShown, Show = PdfHost.ShowPdfWindow, Restore = 7 },   // PDF ビューワー（2026-12-16。PDF の形）
            new AppDefinition { Key = "excel", Name = "Excel ビューワー", Icon = "\uE9F9", IsShown = () => SheetHost.SheetShown, Show = SheetHost.ShowSheetWindow, Restore = 0 },   // Excel ビューワー（2026-12-16。表の載った紙の形）
        };

        /// <summary>その印のアプリ。無ければ null。</summary>
        public static AppDefinition Find(string key)
        {
            foreach (var app in All) if (app.Key == key) return app;
            return null;
        }

        /// <summary>次の起動で出し直すアプリ（出し直す順）。</summary>
        public static IEnumerable<AppDefinition> Restored
        {
            get { return All.Where(app => app.Restore > 0).OrderBy(app => app.Restore); }
        }
    }
}
