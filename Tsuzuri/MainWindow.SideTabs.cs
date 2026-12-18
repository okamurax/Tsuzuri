using System.Linq;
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
        // 利用者の考え: エディタは母艦ではなく、機能の1つ。上からエディタ・メーラー・カレンダー・ランチャー・図エディタ・セッションの切り替え、線を挟んで「終了」。
        // 押すと、そのアプリのウィンドウをこの画面と同じ場所・大きさに移して前に出す（AppCore.Summon）。2026-12-08 から、光っている自分（エディタ）のつまみを押すと、前に出ている画面を閉じる（AppCore.CloseOwn。× と同じ。右クリックで閉じるのはやめた）。
        // 出しているものは青い地と左の縁の棒（Mattermost の左のチームの切り替えに寄せる）。「見出し」とは呼ばない（文書の見出し・アウトラインの見出しと取り違えるため。レビューの指摘）。
        // 経緯: 左端の細い帯の真ん中の 14px 幅のつまみ → 本文の左下に重ねる面取りのつまみ → 本文の左下に浮いた角の丸い板（2026-11-24〜12-07。押すたびに出す・閉じる）→ 今の形。
        // ---------------------------------------------------------------

        /// <summary>カレンダーのウィンドウを出しているか（2026-12-04 から独立したウィンドウ。しまっていても出しているうち）。</summary>
        internal static bool CalendarOnTop
        {
            get { return _calendar != null && _calendarWindow != null && _calendarWindow.IsShown; }
        }

        /// <summary>
        /// つまみで出すものを出すまでの時間を perf.log に書く（2026-11-30。app.json の perfLog が true のときだけ）。初めて出す（作る）ときと、残しておいたものを出すときの差を見るため。
        /// 行は「[ページ移動] つまみ 名前」。出し始めから、配置後・描画・落ち着きまでの経過と、その間の重い処理（PerfLog）を書く。
        /// </summary>
        internal static void MeasureSideTab(string label)
        {
            if (!PerfLog.Enabled) return;
            PerfLog.BeginSteps("つまみ " + label);
            AppDispatcher.BeginInvoke(new System.Action(delegate { PerfLog.StepMark("配置後"); }), System.Windows.Threading.DispatcherPriority.Loaded);
            System.EventHandler rendered = null;
            rendered = delegate
            {
                CompositionTarget.Rendering -= rendered;
                PerfLog.StepMark("描画");
            };
            CompositionTarget.Rendering += rendered;
            AppDispatcher.BeginInvoke(new System.Action(delegate
            {
                CompositionTarget.Rendering -= rendered;
                PerfLog.StepMark("落ち着き");
                PerfLog.EndSteps();
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        /// <summary>この画面の左端の帯の下のつまみ（2026-12-07 からアプリのウィンドウと同じ部品 Views/AppSideTabs）。</summary>
        private AppSideTabs _sideTabs;

        /// <summary>つまみを作って左端の帯に入れる（画面を作ったときに1回）。押すと、そのアプリのウィンドウをこの画面の場所に呼んでくる（AppCore.Summon）。</summary>
        private void BuildSideTabs()
        {
            _sideTabs = new AppSideTabs("editor");
            SideStrip.Width = AppSideTabs.StripWidth;
            SideStrip.Child = _sideTabs;
            AppCore.AddTabs(_sideTabs, this);   // 押す・未読の数は、どの画面のつまみも AppCore で
        }

        /// <summary>
        /// つまみの印と数を今に合わせる（2026-12-10。利用者の希望: エディタに保存していない文書があれば分かるように。AI の会話・共通ターミナルは今の数を出す）。
        /// 文書が変わった・保存した（UpdateChrome）、エディタの画面を閉じた、会話・共通ターミナルを足した・閉じたときに呼ぶ。変わっていなければ何もしない。
        /// </summary>
        internal static void PaintTabCounts()
        {
            var unsaved = OpenWindows.SelectMany(window => window._stack).Select(view => view.Owner).Where(owner => owner != null && owner.IsDirty).Distinct().Count();
            AppCore.SetCounts(unsaved, AllAiTabs.Count(), TerminalsHost.SessionShells.Count);
        }

        /// <summary>つまみの色と説明を塗り直す（どのウィンドウのつまみも。出した・隠した・未読の数が変わった）。</summary>
        private void PaintSideTabs()
        {
            AppCore.PaintTabs();
        }
    }
}
