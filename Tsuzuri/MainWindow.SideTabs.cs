using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Views;

namespace Tsuzuri
{
    public partial class MainWindow
    {
        // ---------------------------------------------------------------
        // 左端の帯の下のつまみ（2026-11-24。利用者の考え。SPEC 22章・4章）
        //
        // 2026-12-07 から、アプリのウィンドウ（メーラー・カレンダーなど）と同じ部品（Views/AppSideTabs）で、同じ場所（ウィンドウの左端の細い帯の下）・同じ動き。
        // 利用者の考え: エディタは母艦ではなく、機能の1つ。上からエディタ・メーラー・カレンダー・ランチャー・COM のエクスプローラ・図エディタ・セッションの切り替え、線を挟んで「終了」。
        // 押すと、そのアプリのウィンドウをこの画面と同じ場所・大きさに移して前に出す（MainWindow.AppWindows.cs の SummonApp）。自分（エディタ）のつまみは何もしない。右クリックでそのアプリを閉じる（CloseApp。ウィンドウの × と同じ。2026-12-07）。Alt+キーは今までどおり出す・閉じる。
        // 出しているものは青い地と左の縁の棒（Mattermost の左のチームの切り替えに寄せる）。「見出し」とは呼ばない（文書の見出し・アウトラインの見出しと取り違えるため。レビューの指摘）。
        // 経緯: 左端の細い帯の真ん中の 14px 幅のつまみ → 本文の左下に重ねる面取りのつまみ → 本文の左下に浮いた角の丸い板（2026-11-24〜12-07。押すたびに出す・閉じる）→ 今の形。
        // ---------------------------------------------------------------

        /// <summary>カレンダーのウィンドウを出しているか（2026-12-04 から独立したウィンドウ。しまっていても出しているうち）。</summary>
        private static bool CalendarOnTop
        {
            get { return _calendar != null && _calendarWindow != null && _calendarWindow.IsVisible; }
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

        /// <summary>この画面の左端の帯の下のつまみ（2026-12-07 からアプリのウィンドウと同じ部品 Views/AppSideTabs）。</summary>
        private AppSideTabs _sideTabs;

        /// <summary>つまみを作って左端の帯に入れる（画面を作ったときに1回）。押すと、そのアプリのウィンドウをこの画面の場所に呼んでくる（SummonApp）。</summary>
        private void BuildSideTabs()
        {
            _sideTabs = new AppSideTabs("editor");
            _sideTabs.Clicked += target => SummonApp(target, this);
            _sideTabs.RightClicked += CloseApp;
            _sideTabs.HoverChanged += PaintAppTabs;
            SideStrip.Child = _sideTabs;
            AppTabs.Add(_sideTabs);
            Closed += delegate { AppTabs.Remove(_sideTabs); };
            _sideTabs.SetBadge(Tsuzuri.Mail.MailBadge.Label(Tsuzuri.Mail.MailBadge.Shared.Total));
            PaintAppTabs();
        }

        /// <summary>つまみの色と説明を塗り直す（どのウィンドウのつまみも。出した・隠した・未読の数が変わった）。</summary>
        private void PaintSideTabs()
        {
            PaintAppTabs();
        }
    }
}
