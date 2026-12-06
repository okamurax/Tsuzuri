using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Tsuzuri
{
    public partial class MainWindow
    {
        // ---------------------------------------------------------------
        // 本文の左下のつまみ（2026-11-24。利用者の考え。SPEC 22章・4章）
        //
        // 上からメール（2026-11-29 から。2026-11-30 に一番下から一番上へ。利用者の判断）・カレンダー・ランチャー・COM のエクスプローラのアイコンのボタンを縦に4つ並べた、浮いた小さな板を本文の左下に重ねる。見た目は Mattermost の左のチームの切り替えに寄せる。
        // 経緯（同じ日）: 左端の細い帯の真ん中から 14px 幅のつまみ（アイコンが見えなかった）→ 左下に重ねる面取りのつまみ（形がしっくりこない）→ 今の形。
        // 2026-12-04 から、つまみで出すもの（メーラー・カレンダー・ランチャー・COM のエクスプローラ・図エディタ）はどれも独立したウィンドウ（MainWindow.AppWindows.cs）。
        // 押すたびに出す・閉じる（隠す。最小化しているときは出す）。いくつでも同時に出せる。出しているもののつまみは色を付ける。
        // 前は本文の場所に重ね、どれか1つだけだった（2026-11-26〜12-04）。
        // つまみの色はそれぞれ自分を出しているかだけで決める。
        // 「見出し」とは呼ばない（文書の見出し・アウトラインの見出しと取り違えるため。レビューの指摘）。
        // 前は、カレンダーは帯の真ん中の持ち手（2026-11-23）、ランチャーは画面のタブの並びの一番右のボタンだった。
        // ---------------------------------------------------------------

        /// <summary>カレンダーのウィンドウを出しているか（2026-12-04 から独立したウィンドウ。しまっていても出しているうち）。</summary>
        private static bool CalendarOnTop
        {
            get { return _calendar != null && _calendarWindow != null && _calendarWindow.IsVisible; }
        }

        private void CalendarTab_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (e.ClickCount > 1) return;   // つい2度押しても、開いてすぐ閉じない
            ToggleCalendar();
        }

        private void LauncherTab_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (e.ClickCount > 1) return;
            ToggleLauncher();
        }

        /// <summary>
        /// つまみで出すものを出すまでの時間を perf.log に書く（2026-11-30。app.json の perfLog が true のときだけ）。初めて出す（作る）ときと、残しておいたものを出すときの差を見るため。
        /// 行は「[ページ移動] つまみ 名前」。出し始めから、配置後・描画・落ち着きまでの経過と、その間の重い処理（PerfLog）を書く。
        /// </summary>
        private void MeasureSideTab(string label)
        {
            if (!PerfLog.Enabled) return;
            PerfLog.BeginSteps("つまみ " + label);
            Dispatcher.BeginInvoke(new System.Action(delegate { PerfLog.StepMark("配置後"); }), System.Windows.Threading.DispatcherPriority.Loaded);
            System.EventHandler rendered = null;
            rendered = delegate
            {
                CompositionTarget.Rendering -= rendered;
                PerfLog.StepMark("描画");
            };
            CompositionTarget.Rendering += rendered;
            Dispatcher.BeginInvoke(new System.Action(delegate
            {
                CompositionTarget.Rendering -= rendered;
                PerfLog.StepMark("落ち着き");
                PerfLog.EndSteps();
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        private void SideTab_Hover(object sender, MouseEventArgs e)
        {
            PaintSideTabs();
        }

        /// <summary>前に覚えた、つまみで出しているもの（変わったときだけ画面の状態を覚え直す）。</summary>
        private string _sideTabRemembered;

        /// <summary>つまみの色と説明。出しているものは選んだ色、マウスが載ればその色。それぞれ自分を出しているかだけで決める（相手の下に隠れていても、出していれば選んだ色）。</summary>
        private void PaintSideTabs()
        {
            var launcherOpen = LauncherShown;   // ランチャーは独立したウィンドウ（2026-12-04）
            var comOpen = ComExplorerOpen;
            var mailOpen = MailOpen;

            // 図エディタが見えている間は隠す（2026-11-25。利用者の判断。描くのに邪魔なので）。カレンダーは図エディタの間は出せず、ランチャーは Alt+L で出せる。
            // COM のエクスプローラかメーラーを図エディタの上に出したときは、押して閉じられるように出す。
            // 前は、図エディタの間は窓の左端の下へ移していた（本文の列のままだと、キャンバスの中ほどにかかるため）
            SideTabs.Visibility = Visibility.Visible;   // 2026-12-04 から、つまみで出すものはどれも独立したウィンドウで、本文を覆うものが無いので、いつも出す
            PaintSideTab(CalendarTab, CalendarTabBack, CalendarTabBar, CalendarTabIcon, CalendarOnTop);
            PaintSideTab(LauncherTab, LauncherTabBack, LauncherTabBar, LauncherTabIcon, launcherOpen);
            PaintSideTab(ComTab, ComTabBack, ComTabBar, ComTabIcon, comOpen);
            PaintSideTab(MailTab, MailTabBack, MailTabBar, MailTabIcon, mailOpen);
            PaintSideTab(DrawingTab, DrawingTabBack, DrawingTabBar, DrawingTabIcon, DrawingShown);
            PaintSideTab(SessionsTab, SessionsTabBack, SessionsTabBar, SessionsTabIcon, SessionsShown);
            SessionsTab.ToolTip = Closable(_sessionsWindow) ? "セッションの切り替えを閉じる"
                : "セッションの切り替えを出す。AI の会話のタブを 3D のカードで並べ、見回してそのまま会話を続ける。別のウィンドウで出す";
            DrawingTab.ToolTip = !Closable(_drawingWindow) ? "図エディタを出す。図を開くのは、本文の図を押すか、ツールバーの「図を追加」"
                : _drawing != null ? "図エディタを閉じる（「" + _drawing.Stem + "」を閉じる。変えていれば保存するかを尋ねる）"
                : DrawingShown ? "図エディタを閉じる（図は開いていない）"
                : "図エディタを出す。図を開くのは、本文の図を押すか、ツールバーの「図を追加」";

            CalendarTab.ToolTip = !CalendarOnTop ? "カレンダーを出す（Alt+C）。予定を週の行で下へずっと並べ、ここで直接打つ。別のウィンドウで出す"
                : !Closable(_calendarWindow) ? "カレンダーを出す（Alt+C）" : "カレンダーを閉じる（Alt+C）";
            LauncherTab.ToolTip = Closable(_launcherWindow) ? "ランチャーを閉じる（Alt+L）" : "ランチャーを出す（Alt+L）。ランチャーとファイラーを別のウィンドウで出す";
            ComTab.ToolTip = Closable(_comWindow) ? "COM のエクスプローラを閉じる（Alt+X）" : "COM のエクスプローラを出す（Alt+X）。開いている Excel と Outlook の一覧を、別のウィンドウで出す";
            // 出しているものが変わったら、画面の状態を覚え直す（起動し直しても戻すため。2026-12-01。落ちても前の分に戻らないよう、終了を待たずに書く）
            var shown = OpenSideTab();
            if (shown != _sideTabRemembered)
            {
                _sideTabRemembered = shown;
                if (_screenReady) ScheduleRememberScreens();
            }

            MailTab.ToolTip = (Closable(_mailWindow) ? "メールを閉じる（Alt+M）" : "メールを出す（Alt+M）。Tsuzuri のメーラーを、別のウィンドウで出す") + MailBadgeTip();
        }

        /// <summary>つまみを押すと閉じるか（出していて、最小化していない。HideIfShown と同じ見分け）。ツールチップの言い方を決める。</summary>
        private static bool Closable(Views.AppWindow window)
        {
            return window != null && window.IsVisible && window.WindowState != WindowState.Minimized;
        }

        /// <summary>ふだんは地なしで薄い字、載せると地を付けて白、出しているものは青い地（AccentFill）に青いアイコンと左の縁の棒（Mattermost に寄せる）。</summary>
        private void PaintSideTab(Grid tab, Border back, Border bar, TextBlock icon, bool open)
        {
            var hover = tab.IsMouseOver;
            back.Background = open ? (Brush)FindResource(hover ? "AccentFillHover" : "AccentFill")
                : hover ? (Brush)FindResource("HoverFill") : Brushes.Transparent;
            bar.Visibility = open ? Visibility.Visible : Visibility.Hidden;
            icon.Foreground = (Brush)FindResource(open ? "AccentText" : hover ? "SidebarTextActive" : "SidebarText");
        }
    }
}
