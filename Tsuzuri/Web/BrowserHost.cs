using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Tsuzuri.Traffic;
using Tsuzuri.Views;
using Tsuzuri.Capture;

namespace Tsuzuri
{
    // つまみの「ブラウザ」（2026-12-18 に MainWindow から切り出した。初めは 2026-12-09。利用者の考え: 利用者がページを開いて要る所まで進めたら、Claude に引き継ぐ）。
    // 画面は Views/BrowserView（アドレスバーとページ。WebView2）。Claude は browser.ps1 → パイプ（browser→…）で、ページを読む・部品を押す・入力欄に打つ。
    // 許しは、利用者がブラウザの「AI に任せる」を押してから「停止」を押すまで（どの会話からも）。ウィンドウを隠した・閉じたら切る。
    // 任せていない間は、ページの場所も題も Claude に渡さない（今の状態の段にも出さない）。
    internal static partial class BrowserHost
    {
        internal static AppWindow _browserWindow;
        internal static BrowserView _browserView;

        /// <summary>利用者が Claude に任せているか（画面のスレッドで読み書きする）。</summary>
        internal static bool _browserHanded;

        /// <summary>今のページの題と場所（ページが変わるたびに覚える。今の状態に書くとき WebView2 に触れないため）。</summary>
        private static volatile string _browserTitle = string.Empty;
        private static volatile string _browserUrl = string.Empty;

        /// <summary>会話ごとの、最後に読んだ読みの番号（ほかの会話が読み直したら、前の番号では押させない）。</summary>
        private static readonly Dictionary<string, int> _browserReads = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>会話ごとの、最後に読んだ・前に出したタブの番号（前に出ているタブが替わったら、読み直すまで、番号を使わない操作（キー・スクロール・戻る・開く）もさせない）。</summary>
        private static readonly Dictionary<string, int> _browserTabs = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>会話ごとの、最後に読んだときのタブを前に出した回数（別のタブへ移って同じタブに戻ったときも、読み直させる）。</summary>
        private static readonly Dictionary<string, int> _browserActivations = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>1 回の読みで渡す本文の長さ（字）。</summary>
        internal const int BrowserReadMax = 20000;

        internal static bool BrowserShown
        {
            get { return _browserWindow != null && _browserWindow.IsShown && _browserWindow.WindowState != WindowState.Minimized; }
        }

        /// <summary>ブラウザの通信の記録の写し（通信の解析の道具へ。任せていなければ断る文。パイプのスレッドから。TrafficHost.cs）。</summary>
        internal static BrowserSnapshot BrowserTrafficSnapshot()
        {
            try
            {
                return Application.Current.Dispatcher.Invoke(new Func<BrowserSnapshot>(() =>
                {
                    if (!_browserHanded || !BrowserShown || _browserView == null) return new BrowserSnapshot { Refusal = BrowserNotHanded };
                    return _browserView.TrafficSnapshot();
                }), TimeSpan.FromSeconds(10)) as BrowserSnapshot;
            }
            catch (Exception ex)
            {
                return new BrowserSnapshot { Refusal = "ブラウザの記録を読めなかった（" + ex.GetType().Name + "。何もしていない）。" };
            }
        }

        /// <summary>つまみのブラウザを前に出して、その場所を新しいタブで開く（PDF の中のリンク・Mattermost のリンクなど）。</summary>
        internal static void OpenInBrowser(string url)
        {
            ShowBrowser(true);
            if (_browserView != null) _browserView.OpenInNewTab(url);
        }

        internal static void ShowBrowser(bool activate)
        {
            EnsureBrowser();
            AppCore.ShowAppWindow(_browserWindow, activate);
        }

        /// <summary>ブラウザのウィンドウを作る（まだなら。出さない）。起動のあとの下ごしらえ（PrewarmApps）からも呼ぶ。</summary>
        internal static void EnsureBrowser()
        {
            if (_browserWindow == null)
            {
                _browserView = new BrowserView();
                // お気に入りの列の幅は app.json に覚え、次の起動で戻す（2026-12-14）
                _browserView.SetFavoritesWidth(AppCore.Settings.BrowserFavoritesWidth);
                _browserView.FavoritesWidthChanged += width =>
                {
                    AppCore.Settings.BrowserFavoritesWidth = width;
                    AppCore.Settings.Save();
                };
                // 最後に触ったものには数えない（AI に頼む相手を決める材料ではない。任せたときだけ、今の状態の「ブラウザ」の段で渡す）
                _browserWindow = AppCore.CreateAppWindow("ブラウザ — Tsuzuri", _browserView, "browser", false);
                _browserView.HandOffClicked += handed => SetBrowserHanded(handed, null);
                _browserView.Allowed = () => _browserHanded && BrowserShown;
                _browserView.PageChanged += delegate
                {
                    var title = _browserView.PageTitle;
                    _browserTitle = title;
                    _browserUrl = _browserView.Url;
                    _browserWindow.Title = (title.Length > 0 ? title + " — " : string.Empty) + "ブラウザ — Tsuzuri";
                };
                // 隠した・しまった・閉じたら、任せるのをやめる（利用者に見えていない所で動かさない）
                _browserWindow.ShownChanged += delegate { if (!_browserWindow.IsShown) SetBrowserHanded(false, "ブラウザのウィンドウを隠したので、Claude に任せるのをやめました"); };
                _browserWindow.StateChanged += delegate { if (_browserWindow.WindowState == WindowState.Minimized) SetBrowserHanded(false, "ブラウザのウィンドウをしまったので、Claude に任せるのをやめました"); };
                _browserWindow.Closed += delegate { _browserHanded = false; };
            }
        }

        internal static void SetBrowserHanded(bool handed, string note)
        {
            if (handed && (!BrowserShown || _browserView == null || !_browserView.Ready))
            {
                if (_browserWindow != null && _browserWindow.IsShown) _browserWindow.Status("ページの用意がまだです。ページが出てから、もう一度「AI に任せる」を押してください");
                return;
            }
            var was = _browserHanded;
            _browserHanded = handed;
            _browserReads.Clear();
            _browserTabs.Clear();
            _browserActivations.Clear();
            if (_browserView != null) _browserView.SetHandedOff(handed);
            if (_browserWindow != null && _browserWindow.IsShown)
            {
                if (handed && !was) _browserWindow.Status("Claude に任せました。会話で頼んでください（やめるときは「停止」）");
                else if (!handed && was) _browserWindow.Status(note ?? "Claude に任せるのをやめました");
            }
            // 画面を見るのも、任せるのと一緒に（会話を限らない許し。図エディタとはどちらか 1 つ。MainWindow.ScreenGrant.cs の _screenApp）。やめたら、ブラウザの画面の許しも切る
            if (handed && !was) AllowBrowserScreen();
            else if (!handed && MainWindow.ScreenIsBrowser()) MainWindow.SetScreenAllowed(false);
        }

        /// <summary>
        /// ブラウザを任せたとき、ブラウザのウィンドウを、Claude が見る・録画する対象にもする（2026-12-09。利用者の考え: ページを読むのも、画面を見るのも自由に。
        /// 撮って変わった所だけを渡す仕組みは、ほかの画面と同じもの（watch.ps1・見張りの決まり）を使う。画面は見るだけ（マウスとキーボードの操作はさせない。
        /// ページの中の要素を押す・打つのは、browser.ps1 で、ブラウザだけの働き）。
        /// 2026-12-10 から、ブラウザのウィンドウは Tsuzuri の中で撮る（Capture/LocalWatch.cs・WindowSource.cs。利用者の判断: Mac の側から撮ると古い所やカーソルの跡が残る。
        /// Mac の受け口に一覧を聞かないので、受け口が無くても見られる。Mac の受け口の赤い枠も出ない（ブラウザのページの赤い枠だけ）。
        /// </summary>
        private static void AllowBrowserScreen()
        {
            if (_browserWindow == null || !_browserHanded) return;
            var handle = new System.Windows.Interop.WindowInteropHelper(_browserWindow).Handle;
            if (handle == IntPtr.Zero)
            {
                _browserWindow.Status("Claude に任せました（ページを読む・押すだけ。ブラウザのウィンドウを撮る用意ができていなかったので、画面を見るのは付けていない。「停止」を押して任せ直す）");
                return;
            }
            var other = MainWindow.ScreenAllowed && !MainWindow.ScreenIsBrowser();
            MainWindow.SetScreenAllowed(true, MainWindow.ScreenBrowser, new Capture.CaptureWindow { Handle = handle.ToInt64(), Owner = "Tsuzuri", Title = "ブラウザ" });
            _browserWindow.Status("Claude に任せました。ページを読む・押すのと、ブラウザのウィンドウを見ることも（やめるときは「停止」）"
                                  + (other ? "。図エディタを見せていたのは、ブラウザに替えました" : string.Empty));
        }

        internal const string BrowserNotHanded = "ブラウザは、今、利用者が Claude に任せていない（何もしていない）。利用者に、つまみの「ブラウザ」のウィンドウで要るページを開いてから、アドレスバーの右の「AI に任せる」を押してもらい、頼み直す（押すのは利用者。こちらからはできない）。";

        /// <summary>browser.ps1 の頼み（パイプのスレッドで）。形は browser→種類→会話の番号→引数（Base64）…。答えは「ok・error」と Base64 で包んだ文。</summary>
        internal static string ServeBrowser(string request)
        {
            var fields = request.Split('\t');
            Func<int, string> field = index => fields.Length > index ? fields[index] : string.Empty;
            Func<int, string> text = index =>
            {
                try
                {
                    return Encoding.UTF8.GetString(Convert.FromBase64String(field(index)));
                }
                catch (FormatException)
                {
                    return null;
                }
            };
            var kind = field(1);
            var owner = field(2);
            try
            {
                Task<string> task = null;
                Application.Current.Dispatcher.Invoke(new Action(delegate { task = BrowserAct(kind, owner, text(3), field(4)); }));
                if (task == null) return PipeAnswer.Make("error", "頼みを扱えなかった（何もしていない）。");
                if (!task.Wait(TimeSpan.FromSeconds(40)))
                    return PipeAnswer.Make("error", ChangeKinds.Contains(kind)
                        ? "40 秒のうちに済まなかった（済んだかどうか分からない。ページは変えていない。スナップや記録が取れていたかは -Changes で見る）。"
                        : "40 秒のうちに済まなかった（済んだかどうか分からない。-Read で今のページを見て確かめてから続ける）。");
                return PipeAnswer.Make("ok", task.Result);
            }
            catch (AggregateException ex)
            {
                var inner = ex.InnerException;
                if (inner is BrowserRefusal) return PipeAnswer.Make("error", inner.Message);
                return PipeAnswer.Make("error", "ページへの働きかけに失敗した（" + (inner != null ? inner.GetType().Name + " " + inner.Message : ex.Message) + "）。"
                    + (ChangeKinds.Contains(kind) ? "ページは変えていない。スナップや変化の記録が取れていたかは -Changes で見る。" : "済んだかどうか分からないので、-Read で確かめてから続ける。"));
            }
            catch (Exception ex)
            {
                return PipeAnswer.Make("error", "ブラウザの頼みを扱えなかった（" + ex.GetType().Name + " " + ex.Message + "）。済んだかどうか分からないので、-Read で確かめてから続ける。");
            }
        }

        /// <summary>頼みを 1 つ行う（画面のスレッドで始め、待つのは呼んだ側）。断るときは BrowserRefusal を投げる。</summary>
        private static async Task<string> BrowserAct(string kind, string owner, string argument, string option)
        {
            // 頼みは 1 つずつ（入力欄を選んでから打つまでの間に、ほかの頼みがフォーカスを動かすと、別の欄に入る。2026-12-09 のレビュー）。
            // 待たせずに断る（40 秒で諦めた頼みが、まだ動いていることもある）。
            // ページに触らず Tsuzuri が持っている記録を読むだけの頼みは、前の頼みが残っていても通す（2026-12-12 の他スレッドのレビュー:
            // ページが答えなくなると、前の頼みがいつまでも残り、40 秒の答えが勧める -Changes まで断っていた）
            if (QuietKinds.Contains(kind)) return await BrowserActOne(kind, owner, argument, option);
            if (_browserBusy) throw new BrowserRefusal("ブラウザは、前の頼み（ほかの会話のものかもしれない）をまだ扱っている（何もしていない）。少しおいて -Read で今のページを見てから、頼み直す。"
                                                       + "Tsuzuri の記録を読むだけの頼み（-Changes・-Record -Id n（読むだけ。-Stop は除く）・-Tabs・-Net（一覧だけ。-Request・-Save・-Clear は除く）・-Console）は今も使える。何度頼み直しても同じなら、ページが答えなくなっているので、利用者にブラウザのページを読み込み直してもらう。");
            _browserBusy = true;
            try
            {
                return await BrowserActOne(kind, owner, argument, option);
            }
            finally
            {
                _browserBusy = false;
            }
        }

        /// <summary>ページの変化の道具の頼み（ページを変えない。BrowserView.Changes.cs）。</summary>
        /// <summary>ページに触らず、Tsuzuri が持っている記録を読むだけの頼み（前の頼みが残っていても通す。WebView2 を待たない）。</summary>
        private static readonly HashSet<string> QuietKinds = new HashSet<string> { "changes", "recordread", "tabs", "net", "console" };

        private static readonly HashSet<string> ChangeKinds = new HashSet<string> { "snap", "diff", "record", "recordread", "recordstop", "changes" };

        /// <summary>扱っている頼みがあるか（画面のスレッドだけで触る）。</summary>
        private static bool _browserBusy;

        /// <summary>
        /// この会話が、前に出ているタブを読んだあと、そのタブがそのままで、この会話の読みの番号が今の番号か（画面のスレッドで）。
        /// 部品の番号は、この会話が最後に読んだ一覧のものだけを使わせる（ほかの会話が読み直すと、番号の指す部品が変わる）。watch_shot の ref もこれで見る。
        /// </summary>
        internal static bool HoldsRead(string owner, BrowserView view)
        {
            int lastTab, lastActivation, known;
            return _browserTabs.TryGetValue(owner, out lastTab) && lastTab == view.TabId
                && _browserActivations.TryGetValue(owner, out lastActivation) && lastActivation == view.Activations
                && _browserReads.TryGetValue(owner, out known) && known == view.ReadSerial;
        }

        private static async Task<string> BrowserActOne(string kind, string owner, string argument, string option)
        {
            if (!_browserHanded || !BrowserShown || _browserView == null) throw new BrowserRefusal(BrowserNotHanded);
            var view = _browserView;
            if (!view.Ready && kind != "tabs" && kind != "tab" && kind != "net" && kind != "netshow" && kind != "netclear" && kind != "console"
                && kind != "diff" && kind != "recordread" && kind != "recordstop" && kind != "changes")
                throw new BrowserRefusal("前に出ているタブが、まだ用意の途中（何もしていない。任せるのは続いている。少しおいて -Tabs で確かめてから頼み直す）。");
            if (kind == "read")
            {
                int from;
                int.TryParse(argument ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out from);
                var read = await view.ReadAsync(from, BrowserReadMax);
                if (read == null) throw new BrowserRefusal("ページを読めなかった（何もしていない。読み込みの途中などで、ページが答えなかった。少しおいて -Read で読み直す）");
                _browserReads[owner] = view.ReadSerial;
                _browserTabs[owner] = view.TabId;
                _browserActivations[owner] = view.Activations;
                return read;
            }

            // 開発者ツール（Claude だけが読む。通信・コンソール・エレメント。記録は任せてからのもの。BrowserView.DevTools.cs）
            int number, start;
            int.TryParse(option ?? string.Empty, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
            int.TryParse(kind == "netshow" ? argument ?? string.Empty : option ?? string.Empty, NumberStyles.Integer, CultureInfo.InvariantCulture, out start);
            switch (kind)
            {
                case "net":
                    return view.NetList(argument, start);
                case "netshow":
                    return await view.NetShowAsync(number, start);
                case "netsave":
                    MainWindow.SweepCaptures();
                    return await view.NetSaveAsync(number, MainWindow.CaptureSaveFolder);
                case "netclear":
                    return view.NetClear();
                case "console":
                    return view.ConsoleList(start);
                case "dom":
                    return await view.DomAsync(argument, number > 0 ? number : 6);
                case "html":
                    int.TryParse(option ?? string.Empty, NumberStyles.Integer, CultureInfo.InvariantCulture, out start);
                    return await view.HtmlAsync(argument, start);
                case "tabs":
                    return view.TabList();
                // ページの変化を Tsuzuri で解析する道具（2026-12-12。BrowserView.Changes.cs・Web/PageTree.cs）。ページは変えない
                case "snap":
                    return await view.SnapCommand(owner, argument);
                case "diff":
                {
                    var numbers = Numbers(option, 2);
                    if (numbers[0] <= 0) throw new BrowserRefusal("-Base にスナップの番号を渡す（何もしていない。-Changes で一覧を見る）。");
                    return await view.DiffCommand(owner, numbers[0], numbers[1]);
                }
                case "record":
                {
                    var numbers = Numbers(option, 3);
                    return await view.RecordCommand(owner, argument, numbers[0], numbers[1], numbers[2]);
                }
                case "recordread":
                {
                    var numbers = Numbers(option, 2);
                    if (numbers[0] <= 0) throw new BrowserRefusal("-Id に記録の番号を渡す（何もしていない。-Changes で一覧を見る）。");
                    return view.RecordRead(owner, numbers[0], Math.Max(0, numbers[1]));
                }
                case "recordstop":
                {
                    var numbers = Numbers(option, 1);
                    if (numbers[0] <= 0) throw new BrowserRefusal("-Id に記録の番号を渡す（何もしていない。-Changes で一覧を見る）。");
                    return view.RecordStop(owner, numbers[0]);
                }
                case "changes":
                    return view.ChangesList(owner);
                case "tab":
                    int tab;
                    if (!int.TryParse(argument ?? string.Empty, NumberStyles.Integer, CultureInfo.InvariantCulture, out tab) || tab <= 0) throw new BrowserRefusal("-Tab にタブの番号を渡す（何もしていない。-Tabs で一覧を見る）。");
                    return view.ShowTab(tab);   // 前に出しただけでは、読んだことにしない（-Read で読むまで操作させない）
            }

            // ここからは、ページを変える頼み。押す・入力する・選ぶは、この会話が今の読みの番号を持っているときだけ
            int reference = 0;
            int lastTab;
            if (!_browserTabs.TryGetValue(owner, out lastTab))
                throw new BrowserRefusal("この会話は、まだどのタブも読んでいない（何もしていない。初めての操作と、利用者が「AI に任せる」を押し直したあとは、先に -Read で今のタブを読む）。");
            int lastActivation;
            if (lastTab != view.TabId || !_browserActivations.TryGetValue(owner, out lastActivation) || lastActivation != view.Activations)
                throw new BrowserRefusal("前に出ているタブ " + view.TabId + " を、この会話はまだ読んでいない（何もしていない。" + "この会話が最後に読んだのはタブ " + lastTab + "。そのあと、-Tab で前に出した・新しいタブが開いた・利用者が別のタブを選んだ・タブが閉じた。別のタブへ移って同じタブに戻ったときも、読み直すまで操作しない）。-Tabs で見て、このタブで続けるなら -Read で読んでから頼む。");
            if (kind == "click" || kind == "fill" || kind == "select")
            {
                int known;
                if (!_browserReads.TryGetValue(owner, out known) || known != view.ReadSerial)
                    throw new BrowserRefusal("この会話は、今のページの部品の番号を持っていない（何もしていない。ほかの会話か利用者の操作のあとで、読み直された・まだ読んでいない）。-Read で読んでから、新しい番号で頼む。");
                if (!int.TryParse(option, NumberStyles.Integer, CultureInfo.InvariantCulture, out reference) || reference <= 0)
                    throw new BrowserRefusal("-Ref に部品の番号を渡す（何もしていない）。");
            }
            var before = view.MarkBefore();
            var at = DateTime.Now;   // 頼みを始めた時刻（通信・画面の見張りのコマの時刻と並べられるように、答えに書く）
            string done;
            switch (kind)
            {
                case "click":
                    done = await view.ClickAsync(reference, argument == "double");
                    break;
                case "fill":
                    if (argument == null) throw new BrowserRefusal("入力する字を読めなかった（何もしていない）。");
                    if (argument.Length > 5000) throw new BrowserRefusal("入力する字が長すぎる（5000 字まで。何もしていない）。");
                    done = await view.FillAsync(reference, argument);
                    break;
                case "select":
                    if (argument == null) throw new BrowserRefusal("選ぶ候補の字を読めなかった（何もしていない）。");
                    done = await view.SelectAsync(reference, argument);
                    break;
                case "key":
                    done = await view.KeyAsync(argument);
                    break;
                case "scroll":
                    double pages;
                    if (!double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out pages) || pages == 0 || Math.Abs(pages) > 20)
                        throw new BrowserRefusal("-Pages は 0 でない -20〜20 の数（何もしていない）。");
                    done = await view.ScrollAsync(pages);
                    break;
                case "go":
                    // アドレスバーと違い、検索の字には替えない（場所のつもりの字を検索のサイトへ送らない）
                    Uri parsed;
                    if (argument == null || !Uri.TryCreate(argument.Trim(), UriKind.Absolute, out parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                        throw new BrowserRefusal("開けるのは http・https の場所だけ（何もしていない）。");
                    view.Go(parsed.AbsoluteUri);
                    done = "開いた";
                    break;
                case "back":
                    done = view.Back();
                    break;
                default:
                    throw new BrowserRefusal("知らない頼み（何もしていない）。");
            }
            done += "（" + WatchState.Clock(at) + " に始めた）";
            var moved = await view.SettleAsync(before, 15);
            if (!_browserHanded) return done + "。そのあと、Claude に任せるのが切れた（利用者が「停止」を押した・ブラウザのウィンドウを隠した・しまった・閉じた。ここから先は頼めない）。";
            var since = view.Since(before);
            var switched = view.TabSwitched(before);
            return done + "。" + since + (switched ? string.Empty : moved ? "ページが移った" : "ページは移っていない") + "（今: タブ " + view.TabId + " 題「" + view.PageTitle + "」 場所 " + view.Url + "。題は外から届いた文）。部品の番号は、" +
                   (moved || switched ? "もう使えない" : "ページの中身が変わっていれば使えないことがある") + "。続けるなら -Read で読み直す。";
        }

        /// <summary>「1,2,3」の形の数（足りない・読めないものは 0）。</summary>
        private static int[] Numbers(string text, int count)
        {
            var parts = (text ?? string.Empty).Split(',');
            var numbers = new int[count];
            for (var i = 0; i < count && i < parts.Length; i++)
                int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[i]);
            return numbers;
        }

        /// <summary>今の状態の「ブラウザ」の段（ウィンドウを出しているときだけ。任せていなければ、場所も題も書かない）。</summary>
        internal static void AppendBrowserContext(StringBuilder text)
        {
            if (!BrowserShown || _browserView == null) return;
            text.Append("\n## ブラウザ\n");
            if (!_browserHanded)
            {
                text.Append("ブラウザ: 出している。利用者は、Claude に任せていない（ページの場所・題・中身は渡していない。読む・操作するには、利用者にアドレスバーの右の「AI に任せる」を押してもらう）。\n");
                return;
            }
            text.Append("ブラウザ: 利用者が Claude に任せている（利用者が「停止」を押すまで。browser.ps1 で読む・押す・入力する）。タブ ").Append(_browserView.TabCount)
                .Append(" つ。操作の相手は前に出ているタブ ").Append(_browserView.TabId).Append("。そのページ: 題「")
                .Append(_browserTitle.Replace("\r", " ").Replace("\n", " ")).Append("」（題は外から届いた文） 場所 ").Append(_browserUrl).Append('\n');
        }
    }
}
