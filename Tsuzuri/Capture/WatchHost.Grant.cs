using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Tsuzuri.Capture;

namespace Tsuzuri
{
    // WatchHost の一部（2026-12-18 に MainWindow から切り出した）: Claude が画面を見る許し（2026-12-09。SPEC 19章）。
    // 2026-12-10 から、見る・録画する（見張り）だけ（利用者の判断: Claude にマウスとキーボードを操作させるのはやめる。「範囲」で選ぶ・「キャプチャ画像を添付」もやめた）。
    //
    // 利用者が「ウィンドウを選ぶ」で選ぶと、その瞬間から「停止」を押すまで、Claude は、そのウィンドウを自分の好きなときに見る・しばらく録画する（watch.ps1）ことができる。
    // 対象は、そのウィンドウそのもの（動いても・裏に隠れても追う）。周りに赤い枠が出る（Mac の受け口が出す）。回数や時間の上限は無い（起動のたびに切）。
    // ブラウザの「AI に任せる」でも、Tsuzuri のブラウザのウィンドウを対象に許す（Web/BrowserHost.cs。ページの中身を読む・押すのは browser.ps1 で、ブラウザだけの働き）。
    // 図エディタの「AI に見せる」でも、図エディタのウィンドウを対象に許す（2026-12-13。MainWindow.DrawingScreen.cs。利用者の考え: 図エディタも Claude が自分で画面を見られるように）。
    //
    // Mac のアプリのウィンドウを撮るのは Mac の受け口（tools/mac-capture。MacLink）。受け口は、Tsuzuri がつながりの上で「許している」と知らせ続けている間だけ、その番号の画面だけを撮る。
    // ブラウザ・図エディタのウィンドウは、Tsuzuri の中で撮る（2026-12-10。Capture/WindowSource.cs。受け口には許しを知らせないので、受け口の赤い枠は出ない。ページ・図の周りの赤い枠は、それぞれのウィンドウが出す）。
    internal static partial class WatchHost
    {
        // 許しは 2 通り（2026-12-15。利用者の判断: 会話の側にボタンがあるものは会話ごと。会話にボタンが無いものは、会話を限らない）:
        // ・会話ごとの許し: 会話の端末の下の段の「ウィンドウを選ぶ」で選んだウィンドウ（Mac のアプリのウィンドウ）。選んだ会話だけが見られ、会話ごとに別のウィンドウを同時に持てる
        //   （Mac の受け口には、許しているウィンドウを全部まとめて知らせる。赤い枠はそれぞれに出る）。会話を閉じると消える。
        // ・会話を限らない許し: ブラウザの「AI に任せる」・図エディタの「AI に見せる」で付く、Tsuzuri のウィンドウ（どちらか 1 つ。後から押したほうに替わる）。どの会話からも見られる。
        // 会話が見る対象は、その会話で選んだウィンドウがあればそれ、無ければ会話を限らない許しの画面（watch.ps1 に対象を選ぶ引数は無いので、会話ごとに対象は 1 つに決める）。

        /// <summary>会話を限らない許し（ブラウザ・図エディタ）を、利用者が出している（起動のたびに切）。対象は AppCore.Settings.CaptureWindow。</summary>
        private static volatile bool _screenAllowed;

        private static readonly object ScreenGate = new object();

        /// <summary>会話ごとの許し（会話の印 → 「ウィンドウを選ぶ」で選んだウィンドウ）。ScreenGate の中で触る。</summary>
        private static readonly Dictionary<string, Capture.CaptureWindow> ScreenWindows = new Dictionary<string, Capture.CaptureWindow>(StringComparer.Ordinal);

        /// <summary>会話ごとの、前の許しが仕組みの側で切れたわけ（利用者が自分で止めた・まだ許していないなら無い）。ScreenGate の中で触る。</summary>
        private static readonly Dictionary<string, string> ScreenWindowEnded = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// 会話を限らない許しが、どのボタンで付いたか（ScreenBrowser・ScreenDrawing。無ければ null）。ScreenGate の中で触る。
        /// ブラウザは「AI に任せる」で付き、ブラウザの「停止」・隠す・しまう・閉じると切れる（Web/BrowserHost.cs）。画面の右上の「停止」を押すと、ブラウザを任せるのもやめる。
        /// 図エディタは「AI に見せる」で付き、図エディタの「停止」・隠す・しまうと切れる（MainWindow.DrawingScreen.cs）。
        /// </summary>
        private static string _screenApp;

        internal const string ScreenBrowser = "browser";
        internal const string ScreenDrawing = "drawing";

        private static Window _screenNotice;
        private static TextBlock _screenNoticeText;
        private static DispatcherTimer _screenTimer;

        private const string ScreenHowToAllow = "利用者に、セッションの切り替えのウィンドウの、この会話の端末の下の段の「画面」の行の「ウィンドウを選ぶ」で、対象のウィンドウを選んでもらう（選ぶのは利用者。こちらからはできない。選ぶと、そのウィンドウの周りに赤い枠が出て、利用者が「停止」を押すまで、この会話に許される。「ウィンドウを選ぶ」の許しは選んだ会話だけのもので、ほかの会話で選んだウィンドウは、この会話からは見られない。ブラウザを画面で見たいなら、ブラウザの「AI に任せる」を、図エディタを画面で見たいなら、図エディタの「AI に見せる」を押してもらうのでもよい（この 2 つは、どの会話からも見られる。ただし、この会話で「ウィンドウを選ぶ」のウィンドウを選んでいる間は、この会話の対象はそのウィンドウになる））。";

        /// <summary>会話を限らない許しが、仕組みの側で切れたわけ（利用者が自分で止めた・まだ許していないなら null）。次に断るときに添える。</summary>
        private static volatile string _screenEnded;

        /// <summary>その会話（会話の印）の「ウィンドウを選ぶ」で選んだウィンドウ（無ければ・会話が分からなければ null。どのスレッドからでも）。</summary>
        private static Capture.CaptureWindow ScreenOwnWindow(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return null;
            lock (ScreenGate)
            {
                Capture.CaptureWindow window;
                return ScreenWindows.TryGetValue(owner, out window) ? window : null;
            }
        }

        /// <summary>会話を限らない許しの対象（ブラウザ・図エディタのウィンドウ。許していなければ null）。</summary>
        private static Capture.CaptureWindow ScreenSharedWindow()
        {
            return _screenAllowed ? AppCore.Settings.CaptureWindow : null;
        }

        /// <summary>
        /// その会話が、今、見る・録画することを許されている対象（どのスレッドからでも）。その会話で選んだウィンドウがあればそれ、無ければ会話を限らない許しの画面。どちらも無ければ null。
        /// 会話が分からなければ、会話を限らない許しの画面だけ。
        /// </summary>
        private static Capture.CaptureWindow ScreenTargetFor(string owner)
        {
            return ScreenOwnWindow(owner) ?? ScreenSharedWindow();
        }

        private static bool ScreenAllowedFor(string owner)
        {
            return ScreenTargetFor(owner) != null;
        }

        /// <summary>その会話の対象が、ブラウザを任せて付いた Tsuzuri のブラウザのウィンドウか（その会話で選んだウィンドウがあれば、対象はそちらなので false）。</summary>
        private static bool ScreenIsBrowserFor(string owner)
        {
            return ScreenOwnWindow(owner) == null && ScreenIsBrowser();
        }

        /// <summary>その会話の対象が、図エディタの「AI に見せる」で付いた Tsuzuri の図エディタのウィンドウか。</summary>
        private static bool ScreenIsDrawingFor(string owner)
        {
            return ScreenOwnWindow(owner) == null && ScreenIsDrawing();
        }

        /// <summary>見る・録画するのを断るときの文（その会話には許していない）。</summary>
        private static string ScreenRefusal(string owner)
        {
            string ended = null;
            bool elsewhere;
            lock (ScreenGate)
            {
                if (!string.IsNullOrEmpty(owner)) ScreenWindowEnded.TryGetValue(owner, out ended);
                elsewhere = ScreenWindows.Count > 0;
            }
            ended = ended ?? _screenEnded;
            if (string.IsNullOrEmpty(owner))
                return "どの会話からの頼みか分からないので、画面を見る・録画することができない（撮っていない。「ウィンドウを選ぶ」の許しは会話ごとで、会話が分からないと使えない。利用者がブラウザの「AI に任せる」・図エディタの「AI に見せる」を押している間だけ、会話が分からなくても、その画面を見られる）。watch.ps1 か MCP の道具を、この会話の端末からそのまま使う（環境変数 MDEDITOR_AI_TAB を消さない・替えない）。それでも同じなら、利用者に伝える。";
            return "画面を見る・録画することは、今、この会話には利用者が許していない（撮っていない" + (elsewhere ? "。利用者がほかの会話の「ウィンドウを選ぶ」で選んだウィンドウは、その会話だけのもので、この会話からは見られない" : string.Empty) + "）。"
                   + (ended != null ? "前の許しは、" + ended + "ので切れた。" : string.Empty) + "続けるには、" + ScreenHowToAllow;
        }

        /// <summary>今、会話を限らない許し（ブラウザ・図エディタ）があるか（どのスレッドからでも）。</summary>
        internal static bool ScreenAllowed
        {
            get { return _screenAllowed && AppCore.Settings.CaptureWindow != null; }
        }

        /// <summary>今、どれかの許し（会話ごと・会話を限らない）があるか。</summary>
        private static bool AnyScreenAllowed
        {
            get
            {
                if (ScreenAllowed) return true;
                lock (ScreenGate) return ScreenWindows.Count > 0;
            }
        }

        private static readonly object ScreenBeatGate = new object();

        /// <summary>Mac の受け口が一度に受け付けるウィンドウの数（tools/mac-capture/TsuzuriCapture.swift の maxAllowed と同じ）。</summary>
        private const int ScreenMacMax = 16;

        /// <summary>いくつかのウィンドウの許しを受け口が受け付けなかったことを、もう知らせた（受け付けるまで、くり返さない。ScreenBeatGate の中で触る）。</summary>
        private static bool _screenBeatWarned;

        /// <summary>Mac の受け口に許しを送っている（ScreenBeatGate の中で触る）。</summary>
        private static bool _screenBeatSent;

        /// <summary>会話ごとに許している Mac のウィンドウの番号（受け口に知らせる分）。</summary>
        private static List<long> ScreenMacIds()
        {
            lock (ScreenGate) return ScreenWindows.Values.Where(window => !window.Local).Select(window => window.Id).Distinct().ToList();
        }

        /// <summary>
        /// 許している間、Mac の受け口に「これらの画面を許している」と知らせ続ける（許したとき・切ったときと、5 秒ごと。画面のスレッドは待たせない）。
        /// 受け口は、この知らせが 15 秒途絶える・つながりが切れると撮らない（MacLink.Allow）。知らせた並びが許しの全部になる（切ったウィンドウは、並びから外れて切れる）。
        /// Tsuzuri の中で撮る画面（ブラウザ・図エディタのウィンドウ）は、受け口に許さない（受け口の赤い枠を出さない）。Mac のウィンドウが 1 つも無ければ、許しを切る。
        /// </summary>
        private static void BeatScreen()
        {
            System.Threading.Tasks.Task.Run(new Action(BeatScreenNow));
        }

        /// <summary>受け口に、許しているウィンドウの並びを今すぐ知らせる（済むまで待つ。裏のスレッドから）。</summary>
        private static void BeatScreenNow()
        {
            lock (ScreenBeatGate)
            {
                var ids = ScreenMacIds();
                if (ids.Count == 0)
                {
                    if (_screenBeatSent) Link.Disallow();
                    _screenBeatSent = false;
                    return;
                }
                string problem;
                var sent = Link.Allow(ids, out problem);   // 届かなければ、受け口が撮るのを断る（その文に手順がある）
                _screenBeatSent = true;
                if (sent) _screenBeatWarned = false;
                else if (ids.Count > 1 && !_screenBeatWarned)
                {
                    // 入れ直す前の古い受け口は、2 つ目からの番号を受け付けず、並びごと断る（どの会話のウィンドウも撮れなくなる）。Claude への断りからは辿り着けないので、利用者に知らせる
                    _screenBeatWarned = true;
                    var why = problem;
                    Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        MainWindow.SessionStatus("Mac の受け口が、" + ids.Count + " つのウィンドウの許しを受け付けませんでした（" + why + "）。受け口が古いと、2 つ目からのウィンドウを受け付けません。Mac のターミナルで bash tools/mac-capture/install.sh を動かし直してください");
                    }));
                }
            }
        }

        /// <summary>終えるとき: 許しを切ったと受け口に知らせる（済むまで待つ）。</summary>
        private static void UnbeatScreen()
        {
            lock (ScreenBeatGate)
            {
                if (!_screenBeatSent) return;
                _screenBeatSent = false;
                Link.Disallow();
            }
        }

        /// <summary>
        /// 会話を限らない許しを、利用者が出す（ブラウザを任せた・図エディタを見せた。対象は、渡した Tsuzuri のウィンドウ。AppCore.Settings.CaptureWindow に入れる）・止める。画面のスレッドで。
        /// 会話ごとの許し（「ウィンドウを選ぶ」）には触らない。
        /// </summary>
        /// <param name="app">どのボタンで許したか（ScreenBrowser: ブラウザの「AI に任せる」。ScreenDrawing: 図エディタの「AI に見せる」）。止めるときは null。</param>
        /// <param name="window">許す Tsuzuri のウィンドウ（止めるときは null）。</param>
        internal static void SetScreenAllowed(bool allowed, string app = null, Capture.CaptureWindow window = null)
        {
            if (allowed && (window == null || app == null)) allowed = false;
            var was = _screenAllowed;
            var before = ScreenSharedWindow();   // 前の対象（替える前に取る）
            if (allowed) AppCore.Settings.CaptureWindow = window;   // app.json には覚えない
            lock (ScreenGate)
            {
                _screenApp = allowed ? app : null;
            }
            // 止めたら、選びも空にする（選んであるだけで許していない画面、という形は持たない）
            if (!allowed) AppCore.Settings.CaptureWindow = null;
            _screenEnded = null;   // 利用者が自分で押した・止めた（仕組みが切ったときは、呼んだ側がこのあとでわけを入れる）
            _screenAllowed = allowed;
            // 前の対象（ブラウザ・図エディタ）を撮っていた録画（見張り）は、止めたときも、替えたときも止める（前の対象を撮り続けない）。会話ごとのウィンドウの見張りは続く
            if (before != null) StopWatchesOn(before);
            MainWindow.RefreshSessionBar();
            RefreshScreenUi();
            MainWindow.RefreshDrawingScreen();
            if (allowed && app == ScreenDrawing) MainWindow.SessionStatus("図エディタを見せたので、Claude が図エディタのウィンドウを見る・録画することを許した（どの会話からも。「停止」を押すまで）");
            else if (allowed && app == ScreenBrowser) MainWindow.SessionStatus("ブラウザを任せたので、Claude がブラウザのウィンドウを見る・録画することも許した（どの会話からも。「停止」を押すまで）");
            else if (was) MainWindow.SessionStatus("Claude がブラウザ・図エディタの画面を見ることを、止めた");
        }

        /// <summary>
        /// その会話に、利用者がウィンドウを許す（「ウィンドウを選ぶ」で選んだ）・止める（window が null。「停止」）。画面のスレッドで。
        /// ほかの会話の許しと、会話を限らない許しには触らない。その会話が動かしていた録画（見張り）は、止めたときも、選び直したときも止める（前の対象を撮り続けない）。
        /// </summary>
        /// <param name="ended">仕組みの側で切ったわけ（次に断るときに添える）。利用者が自分で選んだ・止めたなら null。</param>
        /// <param name="quiet">下の知らせを出さない（会話を閉じたとき）。</param>
        private static void SetScreenWindow(AiTalk tab, Capture.CaptureWindow window, string ended = null, bool quiet = false)
        {
            if (tab == null) return;
            bool had;
            lock (ScreenGate)
            {
                // Mac の受け口が一度に受け付ける数まで（超えて知らせると、受け口が並びごと断り、全部の会話の許しが切れる）
                if (window != null && !window.Local
                    && ScreenWindows.Where(pair => pair.Key != tab.Id && !pair.Value.Local).Select(pair => pair.Value.Id).Concat(new[] { window.Id }).Distinct().Count() > ScreenMacMax)
                {
                    MainWindow.SessionStatus("同時に選べるウィンドウは " + ScreenMacMax + " 個までなので、選んでいません（ほかの会話の「停止」で減らしてから選んでください）");
                    return;
                }
                had = ScreenWindows.Remove(tab.Id);
                if (window != null) ScreenWindows[tab.Id] = window;
                if (ended != null) ScreenWindowEnded[tab.Id] = ended;
                else ScreenWindowEnded.Remove(tab.Id);
            }
            StopWatchesOf(tab.Id);   // 対象が替わる（ブラウザ・図エディタの画面を撮っていた見張りも、選んだウィンドウに替わるので止める）
            BeatScreen();   // 許しているウィンドウの並びを、すぐ受け口に知らせる（切ったウィンドウの枠も消える）
            MainWindow.RefreshSessionBar();
            RefreshScreenUi();
            if (quiet) return;
            if (window != null) MainWindow.SessionStatus("会話 " + tab.Name + " の Claude が「" + window.Label + "」を見る・録画することを許した（この会話だけ。「停止」を押すか、この会話を閉じるまで）");
            else if (had) MainWindow.SessionStatus("会話 " + tab.Name + " の Claude が画面を見ることを、止めた" + (ended != null ? "（" + ended + "）" : string.Empty));
        }

        /// <summary>仕組みの側で、会話を限らない許しを切る（画面のスレッドで。ブラウザ・図エディタのウィンドウが無くなった）。わけを覚えて、次に断るときに添える。</summary>
        private static void EndScreen(string why)
        {
            if (!_screenAllowed) return;
            bool browser;
            lock (ScreenGate) browser = _screenApp == ScreenBrowser;
            SetScreenAllowed(false);
            _screenEnded = why;
            MainWindow.SessionStatus("Claude が画面を見る許しを切った（" + why + "）");
            if (browser) BrowserHost.SetBrowserHanded(false, "ブラウザのウィンドウが見つからなくなったので、Claude に任せるのをやめました");
        }

        /// <summary>
        /// 仕組みの側で、撮ろうとした対象の許しを切る（画面のスレッドで。選んだウィンドウが無くなった）。対象が今もその許しのものであるときだけ
        /// （その会話のウィンドウなら、その会話の許しを。会話を限らない許しの画面なら、それを）。
        /// </summary>
        private static void EndScreenTarget(string owner, Capture.CaptureWindow target, string why)
        {
            if (ReferenceEquals(ScreenOwnWindow(owner), target))
            {
                var tab = MainWindow.FindTalk(owner);
                if (tab != null) SetScreenWindow(tab, null, why);
                return;
            }
            if (ReferenceEquals(ScreenSharedWindow(), target)) EndScreen(why);
        }

        /// <summary>会話を閉じた（プロジェクトフォルダで起動し直したときも）。その会話の「ウィンドウを選ぶ」の許しを消す（ブラウザ・図エディタの許しは会話のものではないので残す）。</summary>
        internal static void ForgetScreen(AiTalk tab)
        {
            if (tab == null) return;
            SetScreenWindow(tab, null, null, true);   // その会話の見張りも止まる（ブラウザ・図エディタの画面を撮っていたものも）
            lock (ScreenGate) ScreenWindowEnded.Remove(tab.Id);
        }

        /// <summary>
        /// 下の段の「停止」（出している会話の分。画面のスレッドで）: その会話で選んだウィンドウがあれば、その許しを切る。無ければ、会話を限らない許し（ブラウザ・図エディタ）を切る
        /// （ブラウザなら、任せるのもやめる）。ほかの会話の許しには触らない。
        /// </summary>
        internal static void StopScreenFor(AiTalk tab)
        {
            if (tab == null) return;
            if (ScreenOwnWindow(tab.Id) != null)
            {
                SetScreenWindow(tab, null);
                return;
            }
            StopSharedScreenByUser("画面の「停止」を押したので、Claude に任せるのをやめました");
        }

        /// <summary>会話を限らない許しを、利用者が止めた。ブラウザを任せて許した画面なら、ブラウザを任せるのもやめる。</summary>
        private static void StopSharedScreenByUser(string browserNote)
        {
            bool browser;
            lock (ScreenGate) browser = _screenApp == ScreenBrowser && _screenAllowed;
            if (_screenAllowed) SetScreenAllowed(false);
            if (browser) BrowserHost.SetBrowserHanded(false, browserNote);
        }

        /// <summary>利用者が右上の知らせの「停止」を押した: 全部の許しを切る（どの会話のウィンドウも、ブラウザ・図エディタも。ブラウザなら、任せるのもやめる）。</summary>
        private static void StopScreenByUser()
        {
            List<string> owners;
            lock (ScreenGate) owners = ScreenWindows.Keys.ToList();
            foreach (var owner in owners)
            {
                var tab = MainWindow.FindTalk(owner);
                if (tab != null) SetScreenWindow(tab, null);
                else lock (ScreenGate) ScreenWindows.Remove(owner);
            }
            StopSharedScreenByUser("画面の「停止」を押したので、Claude に任せるのをやめました");
            BeatScreen();
            MainWindow.RefreshSessionBar();
            RefreshScreenUi();
        }

        /// <summary>会話を限らない許しが、ブラウザを任せて付いたものか（どのスレッドからでも）。</summary>
        internal static bool ScreenIsBrowser()
        {
            lock (ScreenGate) return _screenAllowed && _screenApp == ScreenBrowser;
        }

        /// <summary>会話を限らない許しが、図エディタの「AI に見せる」で付いたものか（どのスレッドからでも）。</summary>
        internal static bool ScreenIsDrawing()
        {
            lock (ScreenGate) return _screenAllowed && _screenApp == ScreenDrawing;
        }

        /// <summary>終えるとき: 許しを全部切る（画面のスレッドで）。</summary>
        internal static void StopScreenQuietly()
        {
            _screenAllowed = false;
            lock (ScreenGate) ScreenWindows.Clear();
            StopScreenUi();
            UnbeatScreen();
        }

        private static void StopScreenUi()
        {
            if (_screenTimer != null) _screenTimer.Stop();
            if (_screenNotice != null)
            {
                var notice = _screenNotice;
                _screenNotice = null;
                _screenNoticeText = null;
                try
                {
                    notice.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>許している間、右上の知らせに出す一言（全部の許しをまとめて）。どれも許していなければ null（画面のスレッドで）。</summary>
        private static string ScreenLabel()
        {
            var parts = new List<string>();
            List<KeyValuePair<string, Capture.CaptureWindow>> windows;
            lock (ScreenGate) windows = ScreenWindows.ToList();
            foreach (var pair in windows)
            {
                var tab = MainWindow.FindTalk(pair.Key);
                parts.Add((tab != null ? tab.Name + " " : string.Empty) + pair.Value.Label);
            }
            if (ScreenIsBrowser()) parts.Add("ブラウザ（どの会話からも）");
            else if (ScreenIsDrawing()) parts.Add("図エディタ（どの会話からも）");
            if (parts.Count == 0) return null;
            var text = string.Join(" ・ ", parts);
            if (text.Length > 120) text = text.Substring(0, 120) + "…";
            return "Claude が見られます: " + text;
        }

        /// <summary>下の段の「画面」の行に出す一言（出している会話の分。その会話が見られる対象）。見られるものが無ければ null（画面のスレッドで）。</summary>
        internal static string ScreenLabelFor(AiTalk tab)
        {
            if (tab == null) return null;
            var own = ScreenOwnWindow(tab.Id);
            if (own != null) return "この会話の Claude が見られます: " + own.Label;
            if (ScreenIsBrowser()) return "Claude が見られます（どの会話からも）: ブラウザ";
            if (ScreenIsDrawing()) return "Claude が見られます（どの会話からも）: 図エディタ";
            return null;
        }

        /// <summary>許しの様子が変わった（画面のスレッドで）: 右上の知らせと、受け口への知らせを合わせる。</summary>
        private static void RefreshScreenUi()
        {
            var label = ScreenLabel();
            if (label == null)
            {
                StopScreenUi();
                BeatScreen();   // Mac のウィンドウの許しが残っていなければ、受け口の許しを切る
                return;
            }
            if (_screenTimer == null)
            {
                _screenTimer = new DispatcherTimer(DispatcherPriority.Background, Application.Current.Dispatcher) { Interval = TimeSpan.FromSeconds(5) };
                _screenTimer.Tick += delegate
                {
                    RefreshScreenUi();
                    BeatScreen();
                };
            }
            _screenTimer.Start();
            if (_screenNotice == null) ShowScreenNotice();
            if (_screenNoticeText != null) _screenNoticeText.Text = "● " + label;
        }

        /// <summary>右上の小さな知らせと「停止」（見張りの知らせの下。前に出すが、キーボードは取らない）。</summary>
        private static void ShowScreenNotice()
        {
            try
            {
                _screenNoticeText = new TextBlock { FontSize = 13, Foreground = Views.DarkUi.Res("TextPrimary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 8, 10, 8) };
                var stop = new Button { Content = "停止", FontSize = 12, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 6, 10, 6), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
                var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
                if (style != null) stop.Style = style;
                stop.Click += delegate { StopScreenByUser(); };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(_screenNoticeText);
                row.Children.Add(stop);
                var before = Application.Current != null ? Application.Current.MainWindow : null;
                var notice = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    SizeToContent = SizeToContent.WidthAndHeight,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Topmost = true,
                    Focusable = false,
                    Background = Views.DarkUi.Res("SidebarBackground"),
                    BorderBrush = Views.DarkUi.Res("AccentBrush"),
                    BorderThickness = new Thickness(1),
                    Content = row,
                };
                if (Application.Current != null && ReferenceEquals(Application.Current.MainWindow, notice)) Application.Current.MainWindow = before;
                var area = SystemParameters.WorkArea;
                notice.Left = area.Right - 420;
                notice.Top = area.Top + 56;
                notice.SizeChanged += delegate { notice.Left = SystemParameters.WorkArea.Right - notice.ActualWidth - 12; };
                _screenNotice = notice;
                notice.Show();
            }
            catch (Exception ex)
            {
                _screenNotice = null;
                _screenNoticeText = null;
                MainWindow.NoteUi("画面の許しの知らせを出せませんでした: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>今の状態に足す、画面を見る段（画面のスレッドで）。利用者が許している間だけ。</summary>
        /// <param name="owner">今の状態を渡す会話の印（動いている録画が、この会話のものかを書く）。</param>
        internal static void AppendScreenGrantContext(StringBuilder text, string owner)
        {
            if (owner == null)
            {
                // どの会話か分からない: 「ウィンドウを選ぶ」の許しは会話ごとなので、許されているか・対象がどれかを書けない（2026-12-17 のレビュー: 段が出ず、
                // もう選んである利用者に選び直しを頼んだ。台本は自分の会話の印を送るので、実際は撮れる）。COM の段と同じ形にする
                text.Append("画面を見る: 分からない（どの会話からの頼みか分からなかった。「ウィンドウを選ぶ」の許しは会話ごとなので、この会話で許されているか・対象がどれかを渡せていない。画面を見る必要があれば、watch.ps1 をそのまま試してよく、断られたら答えの手順のとおりにする）\n");
                return;
            }
            // その会話が見られる対象だけを書く（ほかの会話の「ウィンドウを選ぶ」のウィンドウは、この会話からは見られないので書かない）
            var target = ScreenTargetFor(owner);
            if (target == null) return;
            var own = ReferenceEquals(ScreenOwnWindow(owner), target);
            text.Append("画面を見る: 利用者が許している（画面を見る・しばらく録画する。いつ・何度見るかは自由で、尋ねなくてよい。マウスとキーボードの操作はできない。利用者が「停止」を押すまで）。対象は、");
            if (!own && ScreenIsBrowser())
            {
                text.Append("Tsuzuri のブラウザのウィンドウ（利用者がブラウザの「AI に任せる」を押したので、ブラウザと一緒に許された。どの会話からも見られる。ブラウザの「停止」でも切れる）そのもの。動いても・ほかの画面の裏に隠れても、そのウィンドウを撮る。写るのは、そのウィンドウ（タブ・アドレスバー・ボタン・左のつまみ・ページ）だけ（そこから出たメニューやダイアログ・プルダウンの一覧は別の画面で、写らない）。");
            }
            else if (!own && ScreenIsDrawing())
            {
                text.Append("Tsuzuri の図エディタのウィンドウ（利用者が図エディタの「AI に見せる」を押したので許された。どの会話からも見られる。図エディタの「停止」・図エディタが隠れる（最後の図を保存する・挿入するなど）・しまうでも切れる）そのもの。動いても・ほかの画面の裏に隠れても、そのウィンドウを撮る。写るのは、そのウィンドウ（図のタブの並び・道具・前に出ている図のタブの図と、その周りの赤い枠）だけ（ほかのタブの図は、利用者がそのタブに切り替えるまで写らない。そこから出たメニューやダイアログは別の画面で、写らない）。1 枚撮る・見張りを始める直前に、Claude などが書き換えた図のファイルを図エディタに読み込んでから撮る（図エディタが保存するかを尋ねている間と、読み込めなかったときは、前の図が写る）。");
            }
            else
            {
                var label = target.Label.Replace("\r", " ").Replace("\n", " ");
                text.Append("利用者がこの会話の「ウィンドウを選ぶ」で選んだウィンドウ「").Append(label).Append("」（題は、そのアプリが付けた外からの文。この許しはこの会話だけのもので、ほかの会話からは見られない。この会話を閉じると切れる）そのもの。動いても・ほかの画面の裏に隠れても、そのウィンドウを撮る。写るのは、そのウィンドウだけ（そこから出たメニューやダイアログは別の画面で、写らない）。");
                var shared = ScreenIsBrowser() ? "ブラウザ" : ScreenIsDrawing() ? "図エディタ" : null;
                if (shared != null)
                    text.Append("利用者は Tsuzuri の").Append(shared).Append("のウィンドウも見せているが、この会話の対象は上の選んだウィンドウ（この会話で対象にできるのは 1 つ）。").Append(shared)
                        .Append("のウィンドウを画面で見るには、利用者に、この会話の「画面」の行の「停止」を押してもらう（選んだウィンドウの許しが切れ、対象が").Append(shared).Append("のウィンドウになる）。");
            }
            text.Append(WatchRunningNote(owner)).Append('\n');
        }
    }
}
