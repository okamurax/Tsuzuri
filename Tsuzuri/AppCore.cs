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

        /// <summary>起動したとき（App.OnStartup）。アプリのウィンドウの × が最後のウィンドウか見られるようにする。</summary>
        internal static void Start(AppSettings settings)
        {
            Settings = settings;
            AppWindow.ClosingLast = ClosingLast;
            MarkdownView.TableEditing = MainWindow.OpenTableEditor;   // 本文の表を押したら、表エディタのタブで開く（2026-12-11）
            // 図に入れる画像のファイル（AI が file で指したもの）は、AI に渡さない場所のものを、その場所の外の図に入れない（2026-12-13。DrawingEditor/ImageImport.cs）
            DrawingEditor.DrawingEditorHost.ImageRefuser = (path, folder) =>
            {
                var guarded = Markdown.AiGuard.GuardedFolderOf(path);
                if (guarded == null) return null;
                var own = string.IsNullOrEmpty(folder) ? null : Markdown.AiGuard.GuardedFolderOf(folder);
                return string.Equals(guarded, own, System.StringComparison.OrdinalIgnoreCase) ? null : "AI に渡さない場所（利用者が目印を置いたフォルダ）の画像は、その外の図に入れません";
            };
            // ログオフ・シャットダウンでは、空のウィンドウの覚えを消さない（Closing を経ずに閉じられるため。2026-12-08 のレビュー）
            // エディタの画面が1つも無くても、書きかけのメールを手元に書く（2026-12-08 のレビュー。前はエディタの画面ごとの受け手だけが書いていて、
            // エディタを閉じたあとのログオフ・落ちるときに残らなかった）
            if (Application.Current != null)
            {
                Application.Current.SessionEnding += delegate
                {
                    _ending = true;
                    MainWindow.KeepAppWorkQuietly();
                };
                Application.Current.DispatcherUnhandledException += delegate { MainWindow.KeepAppWorkQuietly(); };
            }
        }

        /// <summary>作ったアプリのウィンドウ（キーごと）。</summary>
        internal static readonly Dictionary<string, AppWindow> AppWindows = new Dictionary<string, AppWindow>();

        /// <summary>全部の画面（エディタの画面とアプリのウィンドウ）の左下のつまみ。</summary>
        private static readonly List<AppSideTabs> Tabs = new List<AppSideTabs>();

        /// <summary>
        /// 利用者が最後に触った（前に出した）ウィンドウ（2026-12-04）。"editor"（エディタの画面）・"launcher"・"calendar"・"mail"・"drawing"（"com" は 2026-12-10 まで）。
        /// </summary>
        internal static string LastTouchedApp = "editor";

        /// <summary>
        /// 利用者が最後に Tsuzuri のウィンドウ（最後に触ったウィンドウに数えるもの）を触った時刻（2026-12-10）。Outlook で前に出ているものが、これより後に変わったかを
        /// 今の状態に書くため（Outlook は Tsuzuri の外なので、Outlook でメールを開いても最後に触ったウィンドウは変わらない。Office/OutlookHost.cs）。
        /// 利用者がマウスかキーで触ったときだけ進める（Outlook の窓を閉じたときなどに Windows が前に出しただけでは進めない。2026-12-10 のレビュー）。時計の合わせ直しに左右されないよう UTC。
        /// </summary>
        internal static DateTime LastTouchedAt = DateTime.MinValue;

        /// <summary>利用者が触ったウィンドウを、最後に触ったものとして覚える（時刻も）。</summary>
        internal static void Touch(string key)
        {
            LastTouchedApp = key;
            LastTouchedAt = DateTime.UtcNow;
        }

        /// <summary>アプリのウィンドウを作る（初めて出すとき）。出した・隠したら全部の画面のつまみを塗り直し、前に出たら最後に触ったものとして覚える。</summary>
        internal static AppWindow CreateAppWindow(string title, UIElement content, string key, bool touched = true)
        {
            var window = new AppWindow(title, content, Settings.AppWindowOf(key), Settings.Save);
            window.ShownChanged += delegate
            {
                PaintTabs();
                if (!window.IsShown && LastTouchedApp == key) LastTouchedApp = "editor";
            };
            // touched が false なら、最後に触ったものに数えない（セッションの切り替え。AI に頼む相手ではないため。2026-12-05）
            if (touched)
            {
                window.Activated += delegate { if (!window.Warming) LastTouchedApp = key; };
                // 触った時刻は、利用者の入力のときだけ（AppCore.LastTouchedAt）
                window.PreviewMouseDown += delegate { if (!window.Warming) Touch(key); };
                window.PreviewKeyDown += delegate { if (!window.Warming) Touch(key); };
            }   // 下ごしらえで見えないまま出している間は数えない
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
        /// 画面の左下のつまみをつなぐ（2026-12-07。どの画面も同じ部品）。押すと、そのアプリをこの画面に出す（Summon。2026-12-08 からこの画面に出ていたものはしまう）。
        /// 画面を閉じたら一覧から外す。
        /// </summary>
        internal static void AddTabs(AppSideTabs tabs, Window owner)
        {
            // 「別のウィンドウで開く」は、アプリのつまみだけの小さな板を出す。板で押したアプリを、別のウィンドウで開く（OpenApart）。
            // マウスを載せると出し、外れたら消える（2026-12-10。利用者の希望）。押しても出す
            Action apart = () => tabs.ShowApart(key => ApartTip(key, tabs.Owner), key => ShownWindowOf(key) != null, key => OpenApart(key, owner));
            tabs.ApartHovered += apart;
            tabs.Clicked += target =>
            {
                if (target == "newframe") apart();
                else if (target == "others") CloseOthers(owner);
                else Summon(target, owner);
            };
            tabs.HoverChanged += PaintTabs;
            Tabs.Add(tabs);
            owner.Closed += delegate { Tabs.Remove(tabs); };
            tabs.SetBadge(Tsuzuri.Mail.MailBadge.Label(Tsuzuri.Mail.MailBadge.Shared.Total));
            tabs.SetChatBadge(_chatBadge);
            ApplyCounts(tabs);
            PaintTabs();
        }

        /// <summary>保存していない文書の数・AI の会話の数・共通ターミナルの数（つまみの印と数。MainWindow.PaintTabCounts が知らせる）。</summary>
        private static int _unsaved, _sessionCount, _shellCount;

        /// <summary>つまみの印と数を全部のウィンドウのつまみに出す（変わっていなければ何もしない）。</summary>
        internal static void SetCounts(int unsaved, int sessions, int shells)
        {
            if (unsaved == _unsaved && sessions == _sessionCount && shells == _shellCount) return;
            _unsaved = unsaved;
            _sessionCount = sessions;
            _shellCount = shells;
            foreach (var tabs in Tabs) ApplyCounts(tabs);
            PaintTabs();   // 説明にも数を出す
        }

        private static void ApplyCounts(AppSideTabs tabs)
        {
            tabs.SetUnsaved(_unsaved > 0);
            tabs.SetCount("sessions", _sessionCount);
            tabs.SetCount("terminals", _shellCount);
        }

        /// <summary>全部の画面のつまみに、未読の数を出す。</summary>
        internal static void SetBadge(string label)
        {
            foreach (var tabs in Tabs) tabs.SetBadge(label);
        }

        /// <summary>Mattermost のつまみに今出している字（数か点。null なら出していない）。</summary>
        private static string _chatBadge;

        /// <summary>Mattermost の見回りがつながらないわけ（つまみの字が「!」のとき、説明に出す）。</summary>
        private static string _chatProblem;

        /// <summary>全部の画面の Mattermost のつまみに、自分宛ての数か未読の点を出す（2026-12-14。Mattermost の画面が知らせる）。</summary>
        internal static void SetChatBadge(string label, string problem)
        {
            if (label == _chatBadge && problem == _chatProblem) return;
            _chatBadge = label;
            _chatProblem = problem;
            foreach (var tabs in Tabs) tabs.SetChatBadge(label);
            PaintTabs();   // 説明にも出す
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
                case "drawing": return "図エディタ";
                case "table": return "表エディタ";
                case "pdf": return "PDF ビューワー";
                case "excel": return "Excel ビューワー";
                case "sessions": return "セッションの切り替え";
                case "terminals": return "共通ターミナル";
                case "browser": return "ブラウザ";
                case "mattermost": return "Mattermost";
                default: return key;
            }
        }

        /// <summary>どのウィンドウのつまみも塗り直す（出した・隠した・マウスが載った）。</summary>
        internal static void PaintTabs()
        {
            foreach (var tabs in Tabs)
            {
                var owner = tabs.Owner;
                tabs.Paint(key => TabTip(key, owner), key => key != owner && ShownWindowOf(key) != null);
            }
        }

        /// <summary>つまみの説明。owner はつまみを置いたウィンドウ。</summary>
        private static string TabTip(string key, string owner)
        {
            if (key == "exit") return "Tsuzuri を終了する（終了してよいか一度尋ねる。保存していない文書・考え中の AI の会話・書きかけのメールがあれば、それも尋ねる）";
            if (key == "others") return "このウィンドウ以外を閉じる（ほかのウィンドウに出ているアプリは隠すだけで、尋ねない。書きかけのメール・開いている文書などはそのまま残り、つまみで出し直せば続きから。つまみだけの空のウィンドウは閉じる）";
            if (key == "newframe") return null;   // マウスを載せると板が出るので、説明は板のつまみごとに出す（説明が板に重ならないように。2026-12-10）
            var tip = key == owner
                ? "このウィンドウに出ている" + AppName(key) + "。もう一度押すと、" + AppName(key) + "を隠して、このウィンドウをつまみだけの空のウィンドウにする（" + AppName(key) + "は閉じない。つまみで出し直せば続きから。ウィンドウを閉じるのは ×）"
                : ShownWindowOf(key) != null
                    ? "ほかのウィンドウに出ている" + AppName(key) + "を、ここへ持ってくる（そちらはつまみだけの空のウィンドウになる。このウィンドウに出ていたものは隠れる。閉じずに、つまみで出し直せる）"
                    : AppName(key) + "をここに出す（このウィンドウに出ていたものは隠れる。閉じずに、つまみで出し直せる）";
            // つまみの印と数（2026-12-10）も説明に出す
            if (key == "editor" && _unsaved > 0) return tip + "。保存していない文書が " + _unsaved + " 件ある（右上の橙の点）";
            if (key == "sessions" && _sessionCount > 0) return tip + "。AI の会話 " + _sessionCount + " 件";
            if (key == "terminals" && _shellCount > 0) return tip + "。共通ターミナル " + _shellCount + " 個";
            if (key == "mattermost" && _chatBadge == "!") return tip + "。未読の見回りが Mattermost につながらない（新着の通知も出ない。30 秒おきに試し直している）" + (string.IsNullOrEmpty(_chatProblem) ? string.Empty : ": " + _chatProblem);
            if (key == "mattermost" && _chatBadge != null) return tip + (_chatBadge == "\u25CF" ? "。未読がある（自分宛てではない）" : "。自分宛て（メンションとダイレクトメッセージ）の未読 " + _chatBadge + " 件");
            return key == "mail" && key != owner ? tip + MainWindow.MailBadgeTip() : tip;
        }

        /// <summary>
        /// つまみを押した（2026-12-08。組み替えの 1d。利用者の判断: アプリ別の重なりをやめ、どのウィンドウも「空」か「アプリ1つ」にする）:
        /// from のウィンドウに key のアプリを出す。from に出ていたアプリはしまう（閉じない。書きかけなどはそのまま）。from が空のウィンドウなら閉じる（アプリのウィンドウが代わりに入る）。
        /// key のアプリをほかの場所に出していたら、そこはつまみだけの空のウィンドウにする。自分のつまみは何もしない。
        /// アプリはどれもアプリに1つのウィンドウで、場所を移って出る（中身を枠から枠へ入れ替える作りにはしない）。エディタも同じ扱い（画面のタブは、エディタの中のもの）。
        /// </summary>
        /// <summary>
        /// from のウィンドウにエディタを出す（つまみの「エディタ」を押したのと同じ。from のアプリは隠れる）。アプリのウィンドウから文書を開くとき、エディタが隠れていれば使う
        /// （2026-12-08。利用者の指摘: ランチャーから文書を押すと、エディタが別のウィンドウで出た）。
        /// </summary>
        internal static void SummonEditor(Window from)
        {
            Summon("editor", from);
        }

        /// <summary>
        /// アプリのウィンドウから、ほかのアプリへ移る（カレンダーの予定からメールの写しへ・写しを閉じてカレンダーへ）。key のアプリをどこにも出していなければ、
        /// from のウィンドウの場所に出す（つまみを押したのと同じ。from のアプリは隠れる。別のウィンドウを増やさない。2026-12-08。利用者の指摘）。
        /// もう出していれば、そこを前に出す（from はそのまま）。from が無い・出していないなら、そのアプリの覚えている場所に出す。
        /// </summary>
        internal static void SummonApp(string key, Window from)
        {
            if (ShownWindowOf(key) == null && from != null && from.IsVisible && from.WindowState != WindowState.Minimized
                && !(from is AppWindow && !((AppWindow)from).IsShown) && KeyOf(from) != key)
            {
                Summon(key, from);
                if (ShownWindowOf(key) != null) return;
            }
            MainWindow.ShowApp(key);
        }

        private static void Summon(string key, Window from)
        {
            if (key == "exit")
            {
                MainWindow.ExitApp(true, from);   // つまみの「終了」は、押し間違えで終えないよう一度尋ねる（2026-12-08。利用者の希望）。尋ねるのは押したウィンドウで
                return;
            }
            if (key == "newframe") return;   // 板を出すのは、つまみの側（AddTabs）
            // 前の切り替えが済むまで（出したウィンドウが描き終わって、元のウィンドウをしまうまで。長くて 1 秒）は、次の切り替えを受けない
            if (_switching) return;
            var fromKey = KeyOf(from);
            if (key == fromKey)
            {
                // 光っている（このウィンドウに出ている）つまみをもう一度押した: アプリを隠して、このウィンドウを空にする（2026-12-08。利用者の判断。右クリックで閉じるのはやめた）
                CloseOwn(from);
                return;
            }
            var bounds = BoundsOf(from);
            var maximized = from.WindowState == WindowState.Maximized;
            if (bounds.IsEmpty || double.IsNaN(bounds.Left)) return;

            // key のアプリを今どこかに出していれば、そこは空くので、あとで空のウィンドウを置く
            Rect? vacated = null;
            var vacatedMaximized = false;
            var current = ShownWindowOf(key);
            if (current != null && !ReferenceEquals(current, from))
            {
                vacated = BoundsOf(current);
                vacatedMaximized = current.WindowState == WindowState.Maximized;
            }

            _switching = true;
            var waiting = false;
            // 切り替えの時間を perf.log に書く（2026-12-08。利用者の指摘: 起動して最初のつまみが遅い。app.json の perfLog が true のときだけ）。
            // 行は「[つまみ] 元→先」。押してから、出す処理の終わり・見えた（元をしまった）・落ち着きまでの経過と、下ごしらえ（MainWindow.PrewarmApps）の残りの数
            var began = PerfLog.Start();
            var measure = PerfLog.Enabled ? "[つまみ] " + fromKey + "→" + key + " | 下ごしらえの残り=" + MainWindow.PrewarmLeft : null;
            try
            {
                // 先に出してから、from をしまう（出ているウィンドウが一瞬も無くならないように）
                if (key == "editor") MainWindow.ShowEditorAt(bounds, maximized);
                else ShowAppAt(key, bounds, maximized);
                // 出せなかった（図の作業用のフォルダを作れない等）なら、押したウィンドウをしまわない（出ているウィンドウが無くならないように。2026-12-08 のレビュー）
                var shown = ShownWindowOf(key);
                if (shown == null) return;
                if (measure != null) measure += " 出す=" + PerfLog.Since(began).ToString("0") + "ms";
                // from をしまうのは、出したウィンドウの中身が描き終わって見えてから（2026-12-08。利用者の指摘: 切り替えるたびに白く光る。AppWindow.ShowPainted）
                Action finish = delegate
                {
                    try
                    {
                        if (!_ending)
                        {
                            Stow(from);
                            if (vacated.HasValue && !vacated.Value.IsEmpty)
                            {
                                // 空いた所に出す空のウィンドウは、出したアプリのすぐ後ろに置く（2026-12-09。利用者の指摘: 同じディスプレイで、後ろのウィンドウのメールを
                                // 前の空のウィンドウのつまみで呼ぶと、新しく出た空のウィンドウが一番上に来て、呼んだメールを覆っていた。別々のディスプレイなら重ならないので出なかった）
                                var frame = OpenFrame(vacated.Value, vacatedMaximized, false);
                                Action below = delegate
                                {
                                    if (frame.IsClosed || !shown.IsVisible) return;
                                    MainWindow.PlaceBelow(new System.Windows.Interop.WindowInteropHelper(frame).Handle, new System.Windows.Interop.WindowInteropHelper(shown).Handle);
                                };
                                below();
                                frame.WhenPainted(below);
                            }
                        }
                    }
                    finally
                    {
                        _switching = false;
                    }
                    PaintTabs();
                    if (measure != null)
                    {
                        var line = measure + " 見えた@" + PerfLog.Since(began).ToString("0");
                        from.Dispatcher.BeginInvoke(new Action(delegate { PerfLog.Write(line + " 落ち着き@" + PerfLog.Since(began).ToString("0")); }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    }
                };
                var app = shown as AppWindow;
                waiting = true;
                if (app != null) app.WhenPainted(finish);
                else finish();
            }
            finally
            {
                if (!waiting) _switching = false;
            }
            PaintTabs();
        }

        /// <summary>「別のウィンドウで開く」の板のつまみの説明。owner は、板を出したウィンドウのアプリ。</summary>
        private static string ApartTip(string key, string owner)
        {
            if (key == owner) return "このウィンドウに出ている" + AppName(key) + "（もう出ているので、押しても何も起きない）";
            return ShownWindowOf(key) != null
                ? "ほかのウィンドウに出ている" + AppName(key) + "を、前に出す（もう別のウィンドウに出ている。場所は動かさない）"
                : AppName(key) + "を、別のウィンドウで開く（このウィンドウはそのまま）";
        }

        /// <summary>
        /// 「別のウィンドウで開く」の板でアプリを押した（2026-12-09。利用者の考え）: key のアプリを、from とは別のウィンドウで開く（from はそのまま。少しずらした場所に）。
        /// もうどこかのウィンドウに出していれば、そこを前に出すだけ（アプリはどれもアプリに 1 つのウィンドウ。from に出ているなら、何もしない）。
        /// </summary>
        private static void OpenApart(string key, Window from)
        {
            if (_switching) return;
            var current = ShownWindowOf(key);
            if (current != null)
            {
                if (ReferenceEquals(current, from)) return;
                if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
                current.Activate();
                return;
            }
            var at = BoundsOf(from);
            if (at.IsEmpty || double.IsNaN(at.Left)) at = new Rect(100, 100, 1100, 720);
            var bounds = new Rect(at.Left + 40, at.Top + 40, at.Width, at.Height);
            if (key == "editor") MainWindow.ShowEditorAt(bounds, false);
            else ShowAppAt(key, bounds, false);
            PaintTabs();
        }

        /// <summary>つまみを押した場所のウィンドウ（エディタの画面なら "editor"、空のウィンドウなら "frame"、アプリのウィンドウならそのキー）。</summary>
        private static string KeyOf(Window window)
        {
            if (window is MainWindow) return "editor";
            var app = window as AppWindow;
            return app != null ? app.Key : null;
        }

        /// <summary>そのアプリを今出しているウィンドウ（出していなければ null。エディタは前に出ている画面）。</summary>
        private static Window ShownWindowOf(string key)
        {
            if (key == "editor") return MainWindow.ShownEditor();
            AppWindow window;
            return AppWindows.TryGetValue(key, out window) && window != null && !window.IsClosed && window.IsShown ? window : null;
        }

        /// <summary>アプリのウィンドウを bounds に移して出す（まだ作っていなければ、覚えの位置を合わせてから作る）。</summary>
        private static void ShowAppAt(string key, Rect bounds, bool maximized)
        {
            AppWindow target;
            AppWindows.TryGetValue(key, out target);
            if (target != null)
            {
                if (target.WindowState != WindowState.Normal) target.WindowState = WindowState.Normal;
                target.Left = bounds.Left;
                target.Top = bounds.Top;
                target.Width = bounds.Width;
                target.Height = bounds.Height;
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
            AppWindows.TryGetValue(key, out target);
            // 隠していたウィンドウは、出してから最大化する（隠したまま最大化すると、出したときに元の画面で最大化することがある）
            if (target != null && maximized && target.IsShown && target.WindowState != WindowState.Maximized) target.WindowState = WindowState.Maximized;
        }

        /// <summary>つまみを押したウィンドウの中身をしまう（エディタはしまう、アプリのウィンドウは尋ねずにしまう、空のウィンドウは閉じる）。</summary>
        private static void Stow(Window window)
        {
            if (window is MainWindow)
            {
                MainWindow.StowEditor();
                return;
            }
            var app = window as AppWindow;
            if (app == null) return;
            if (app.Disposable)
            {
                app.Ending = true;
                if (!app.IsClosed && !app.IsClosing) app.Close();
                return;
            }
            app.Stow();
        }

        /// <summary>つまみを押して、出す・しまうを入れ替えている最中（この間は「最後のウィンドウ」と見なさない）。</summary>
        private static bool _switching;

        /// <summary>つまみだけの空のウィンドウ（幾つでも。2026-12-08。組み替えの 1d）。</summary>
        private static readonly List<AppWindow> Frames = new List<AppWindow>();

        /// <summary>
        /// つまみだけの空のウィンドウを bounds に出す。覚え（app.json の appWindows の "frame"）も作り、次の起動で戻す。× で閉じたら覚えごと無くなる。
        /// state があれば、その覚えで出す（起動したときに戻す）。
        /// </summary>
        internal static AppWindow OpenFrame(Rect bounds, bool maximized, bool activate, Views.AppWindowState state = null)
        {
            if (state == null)
            {
                state = new Views.AppWindowState { Key = "frame", Open = true, Left = Math.Floor(bounds.Left), Top = Math.Floor(bounds.Top), Width = Math.Floor(bounds.Width), Height = Math.Floor(bounds.Height), Maximized = maximized };
                if (Settings.AppWindows == null) Settings.AppWindows = new List<Views.AppWindowState>();
                Settings.AppWindows.Add(state);
                Settings.Save();
            }
            var hint = new System.Windows.Controls.TextBlock
            {
                Text = "左のつまみで、ここに出すアプリを選んでください",
                FontSize = 14,
                Foreground = Views.DarkUi.Res("TextMuted"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(24),
            };
            var window = new AppWindow("Tsuzuri", hint, state, Settings.Save) { Disposable = true };
            window.ShownChanged += PaintTabs;
            var tabs = new AppSideTabs("frame");
            window.SetTabs(tabs);
            AddTabs(tabs, window);
            Frames.Add(window);
            window.Closed += delegate
            {
                Frames.Remove(window);
                if (!_ending && Settings.AppWindows != null)
                {
                    Settings.AppWindows.Remove(state);   // × で閉じた空のウィンドウは、次の起動で戻さない（終えるときは残す）
                    Settings.Save();
                }
                PaintTabs();
            };
            window.ShowPainted(activate);   // 見えないまま出して、描き終えてから見せる（白く光らないように）
            return window;
        }

        /// <summary>起動したとき、終えたときに出していた空のウィンドウを戻す。</summary>
        internal static void RestoreFrames()
        {
            if (Settings.AppWindows == null) return;
            foreach (var state in Settings.AppWindows.Where(item => item != null && item.Key == "frame").ToList())
                OpenFrame(Rect.Empty, false, false, state);
        }

        /// <summary>アプリを終えている最中（空のウィンドウの覚えを消さない）。ログオフ・シャットダウンのときも（Start で SessionEnding につなぐ）。</summary>
        private static bool _ending;

        /// <summary>出している空のウィンドウ（ダイアログの持ち主の候補）。無ければ null。</summary>
        internal static Window FirstShownFrame()
        {
            return Frames.FirstOrDefault(window => !window.IsClosed && window.IsShown);
        }

        /// <summary>出ているウィンドウ（エディタ・アプリ・空。しまっている（最小化）ものも）があるか。except は数えない。</summary>
        internal static bool AnyShown(Window except = null)
        {
            if (MainWindow.EditorShownExcept(except)) return true;
            if (AppWindows.Values.Any(window => window != null && !ReferenceEquals(window, except) && !window.IsClosed && window.IsShown)) return true;
            return Frames.Any(window => !ReferenceEquals(window, except) && !window.IsClosed && window.IsShown);
        }

        /// <summary>
        /// アプリのウィンドウ・空のウィンドウを × で閉じる直前（AppWindow.ClosingLast）。ほかに出ているウィンドウが無ければ、アプリを終える流れを始めて true（そのウィンドウは隠さない）。
        /// </summary>
        private static bool ClosingLast(AppWindow window)
        {
            if (_switching || _ending || AnyShown(window)) return false;
            MainWindow.ExitApp(false, window);
            return true;
        }

        /// <summary>
        /// アプリのウィンドウを自分で隠したあと（図エディタの最後の図を閉じたとき。× を通らないので ClosingLast が見ない）。
        /// 出ているウィンドウが1つも無ければ、隠したウィンドウのあった場所（bounds）に空のウィンドウを出す（見えるウィンドウが無いまま動き続けないように。2026-12-08 のレビュー）。
        /// </summary>
        internal static void KeepSomethingShown(Rect bounds, bool maximized)
        {
            if (_switching || _ending || AnyShown()) return;
            if (bounds.IsEmpty || double.IsNaN(bounds.Left)) bounds = new Rect(100, 100, 1100, 720);
            OpenFrame(bounds, maximized, true);
        }

        /// <summary>アプリを終える（MainWindow.ExitApp の最後。尋ねるのは済んでいる）。空のウィンドウの覚えを残したまま閉じる。</summary>
        internal static void BeginEnding()
        {
            _ending = true;
            foreach (var frame in Frames.ToList())
            {
                frame.Ending = true;
                if (!frame.IsClosed && !frame.IsClosing) frame.Close();
            }
        }

        /// <summary>ウィンドウの元の位置・大きさ（最大化・最小化していれば、戻したときのもの）。</summary>
        internal static Rect BoundsOf(Window window)
        {
            return window.WindowState == WindowState.Normal ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight) : window.RestoreBounds;
        }

        /// <summary>
        /// 光っているつまみ（このウィンドウに出ているアプリ）をもう一度押した: そのアプリを隠し、このウィンドウはつまみだけの空のウィンドウにする（2026-12-08。利用者の判断）。
        /// アプリは隠れるだけで（尋ねない）、書きかけのメール・開いている文書などはそのまま。つまみで出し直せば続きから。ウィンドウそのものを閉じるのは ×。
        /// </summary>
        private static void CloseOwn(Window window)
        {
            var app = window as AppWindow;
            if (app != null && app.IsClosing)   // × の確かめで尋ねている最中（隠せないので、前に出すだけ）
            {
                app.Activate();
                return;
            }
            var bounds = BoundsOf(window);
            var maximized = window.WindowState == WindowState.Maximized;
            if (bounds.IsEmpty || double.IsNaN(bounds.Left)) return;
            _switching = true;
            var waiting = false;
            try
            {
                // 先に空のウィンドウを同じ場所に出してから、アプリをしまう（出ているウィンドウが一瞬も無くならないように）。しまうのは、空のウィンドウが描き終わって見えてから
                var frame = OpenFrame(bounds, maximized, true);
                waiting = true;
                frame.WhenPainted(delegate
                {
                    try
                    {
                        if (!_ending) Stow(window);
                    }
                    finally
                    {
                        _switching = false;
                    }
                    PaintTabs();
                });
            }
            finally
            {
                if (!waiting) _switching = false;
            }
            PaintTabs();
        }

        /// <summary>
        /// つまみの「このウィンドウ以外を閉じる」（2026-12-16。利用者の希望）: from のほかに出ているウィンドウを全部しまう。つまみでほかのアプリに替えたときと同じしまい方
        /// （Stow。エディタ・アプリのウィンドウは尋ねずに隠すだけで、書きかけのメール・開いている文書・図・表はそのまま。空のウィンドウは閉じる）なので、失うものは無い。
        /// 最小化しているものもしまう。× の確かめで尋ねている最中のウィンドウは、答えを待っているのでそのまま。
        /// </summary>
        private static void CloseOthers(Window from)
        {
            if (_switching || _ending || from == null) return;
            if (!(from is MainWindow) && MainWindow.ShownEditor() != null) MainWindow.StowEditor();
            foreach (var window in AppWindows.Values.ToList())
                if (window != null && !ReferenceEquals(window, from) && !window.IsClosed && window.IsShown) window.Stow();
            foreach (var frame in Frames.ToList())
                if (!ReferenceEquals(frame, from)) Stow(frame);
            PaintTabs();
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
            window.ShowPainted(false);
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
