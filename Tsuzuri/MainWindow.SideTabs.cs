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
        // どちらも押すたびに開け閉めし、外を押しても Esc でも閉じない（ランチャーもカレンダーに合わせた）。出しているもののつまみは色を付ける。
        // カレンダー・ランチャー・COM のエクスプローラは、いつもどれか1つだけ（2026-11-26 にカレンダーとランチャー。前は別々に開け閉めして重ねていた。
        // 3つ目の COM のエクスプローラ（2026-11-27）は初め本文の右に並べていたが、同じ日にほかと同じく本文の場所に重ねる形にそろえた）。
        // つまみの色はそれぞれ自分を出しているかだけで決める。
        // 「見出し」とは呼ばない（文書の見出し・アウトラインの見出しと取り違えるため。レビューの指摘）。
        // 前は、カレンダーは帯の真ん中の持ち手（2026-11-23）、ランチャーは画面のタブの並びの一番右のボタンだった。
        // ---------------------------------------------------------------

        /// <summary>カレンダーとランチャーを両方出していて、カレンダーを後から出した（カレンダーが上）。</summary>
        private bool _calendarAboveLauncher;

        /// <summary>カレンダーが見えている（ランチャーとはどちらか一方だけなので、出していれば見えている）。</summary>
        private bool CalendarOnTop
        {
            get { return _calendar != null; }   // カレンダーとランチャーはどちらか一方だけなので（2026-11-26）、出していれば見えている
        }

        /// <summary>
        /// カレンダーとランチャーの重なりの順。カレンダーは本文の場所（StackHost）の中にあるので、カレンダーを上にするときは StackHost ごとランチャー（ZIndex 3）の上へ出す。
        /// カレンダーと図エディタは同時に出さない（図エディタを出すとカレンダーは閉じ、図エディタの間は出せない）ので、図エディタの上にかかることはない。
        /// </summary>
        private void StackOverlays()
        {
            Panel.SetZIndex(StackHost, _calendar != null && _launcher != null && _calendarAboveLauncher ? 4 : 0);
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
            var launcherOpen = _launcher != null;
            var comOpen = ComExplorerOpen;
            var mailOpen = MailOpen;

            // 図エディタが見えている間は隠す（2026-11-25。利用者の判断。描くのに邪魔なので）。カレンダーは図エディタの間は出せず、ランチャーは Alt+L で出せる。
            // ランチャーを図エディタの上に出したときは、ランチャーを押して閉じられるように出す（ランチャーの左下）。
            // 前は、図エディタの間は窓の左端の下へ移していた（本文の列のままだと、キャンバスの中ほどにかかるため）
            SideTabs.Visibility = MailOverlayOpen || (_drawing != null && !launcherOpen && !comOpen && !mailOpen) ? Visibility.Collapsed : Visibility.Visible;   // メールを書く画面を出している間も隠す（2026-11-29）   // COM のエクスプローラ・メーラーもランチャーと同じ
            PaintSideTab(CalendarTab, CalendarTabBack, CalendarTabBar, CalendarTabIcon, _calendar != null);
            PaintSideTab(LauncherTab, LauncherTabBack, LauncherTabBar, LauncherTabIcon, launcherOpen);
            PaintSideTab(ComTab, ComTabBack, ComTabBar, ComTabIcon, comOpen);
            PaintSideTab(MailTab, MailTabBack, MailTabBar, MailTabIcon, mailOpen);

            CalendarTab.ToolTip = _calendar == null ? "カレンダーを出す（Alt+C）。予定を週の行で下へずっと並べ、ここで直接打つ"
                : "カレンダーを閉じる（Alt+C）";
            LauncherTab.ToolTip = launcherOpen ? "ランチャーを閉じる（Alt+L）" : "ランチャーを出す（Alt+L）。ランチャーとファイラーを本文の場所に重ねて出す";
            ComTab.ToolTip = comOpen ? "COM のエクスプローラを閉じる（Alt+X）" : "COM のエクスプローラを出す（Alt+X）。開いている Excel と Outlook の一覧を、本文の場所に重ねて出す";
            // 出しているものが変わったら、画面の状態を覚え直す（起動し直しても戻すため。2026-12-01。落ちても前の分に戻らないよう、終了を待たずに書く）
            var shown = launcherOpen ? "launcher" : OpenSideTab();
            if (shown != _sideTabRemembered)
            {
                _sideTabRemembered = shown;
                if (_screenReady) ScheduleRememberScreens();
            }

            MailTab.ToolTip = (mailOpen ? "メールを閉じる（Alt+M）" : "メールを出す（Alt+M）。Tsuzuri のメーラーを、本文の場所に重ねて出す") + MailBadgeTip();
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
