using System;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace Tsuzuri
{
    // COM（Excel・Outlook）のオン・オフ（2026-12-18 に MainWindow から切り出した。会話は印と名前だけの AiTalk で受け取る。初めは 2026-12-10。利用者の判断。SPEC 19章）。
    // 利用者の考え: COM のエクスプローラの画面（Excel・Outlook の一覧）はやめて、AI の会話からだけ指示する。触ってほしいときは、対象のブックや Outlook を開いてから話しかける。
    // ブックやフォルダを選ぶ仕組みも「AI にいつも伝えること」も要らない。Excel と Outlook をまとめて、セッションの切り替えの下の段の「COM（Excel・Outlook）」の行の「オン」「オフ」だけ。
    // オンの間、Claude は開いているブックを全部（AI に渡さない場所のものを除く）と、開いている Outlook を扱える。オフなら excel.ps1・outlook.ps1 の頼みを断る。
    // 会話ごとに持ち、覚えない（起動のたびにオフ。会話を閉じる・プロジェクトフォルダで起動し直すと、その会話の分は消える）。
    // 2026-12-15 から会話ごと（利用者の判断: 会話の端末の下の段にボタンがあるものは、その会話だけのもの。前は全部の会話で共有で、オンにした会話を閉じても、ほかの会話から扱えた）。
    // 開いているブックの一覧・Outlook の見張りは、どれかの会話がオンの間だけ動かす（中身はどの会話にも同じ）。
    internal static partial class ComAccess
    {
        /// <summary>COM をオンにしている会話（会話の印）。パイプのスレッドからも読むので、錠の中で触る。</summary>
        private static readonly System.Collections.Generic.HashSet<string> ComTabs = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

        /// <summary>どれかの会話で COM がオンか（ブックの一覧・Outlook の見張りを動かすか。パイプのスレッドからも読む）。</summary>
        internal static bool ComOn
        {
            get { lock (ComTabs) return ComTabs.Count > 0; }
        }

        /// <summary>その会話で COM がオンか（会話の印。分からない会話はオフ。パイプのスレッドからも読む）。</summary>
        internal static bool ComOnFor(string tabId)
        {
            if (string.IsNullOrEmpty(tabId)) return false;
            lock (ComTabs) return ComTabs.Contains(tabId);
        }

        /// <summary>
        /// 頼みの終わりの「tab=会話の印」（excel.ps1・outlook.ps1 が足す。2026-12-15）を外し、その会話の印を返す（無ければ null）。
        /// 頼みの中身の形（終わりの end など）は、外したあとで今までどおりに読む。
        /// </summary>
        internal static string TakeComTab(ref string request)
        {
            var cut = request.LastIndexOf('\t');
            if (cut < 0 || string.CompareOrdinal(request, cut + 1, "tab=", 0, 4) != 0) return null;
            var id = request.Substring(cut + 5).Trim();
            request = request.Substring(0, cut);
            return id;
        }

        private static TextBlock _sessionBarCom;
        private static Button _sessionBarComOn;
        private static Button _sessionBarComOff;

        /// <summary>オンの間、開いているブックの一覧を読み直す（今の状態の「Excel」の段に書くため）。</summary>
        private static System.Windows.Threading.DispatcherTimer _comPoll;

        private const string ComHowToAllow = "利用者に、セッションの切り替えのウィンドウの、この会話の端末（Claude Code が動いている画面）の下の段の「COM（Excel・Outlook）」の行の「オン」を押してもらう（押すのは利用者。こちらからはできない。オン・オフは会話ごとで、ほかの会話でオンにしていても、この会話では扱えない）";

        /// <summary>オフのときの断り（excel.ps1・outlook.ps1 の答え）。</summary>
        /// <param name="tabId">頼んだ会話の印（無い・空なら、どの会話か分からない。オンを押してもらっても通らないので、そう言う）。</param>
        internal static string ComRefusal(string what, string tabId)
        {
            if (string.IsNullOrEmpty(tabId))
                return "どの会話からの頼みか分からないので、" + what + " は扱えない（COM のオン・オフは会話ごと。何もしていない。利用者に「オン」を押してもらっても通らない）。excel.ps1・outlook.ps1 を、この会話の端末からそのまま使う（環境変数 MDEDITOR_AI_TAB を消さない・替えない）。それでも同じなら、利用者に伝える。";
            return what + " は、今は扱えない（この会話では、利用者が COM（Excel・Outlook）をオンにしていない。何もしていない）。扱ってほしいと頼まれているなら、" + ComHowToAllow;
        }

        /// <summary>その会話のオン・オフを切り替える（画面のスレッドで）。どれかの会話がオンの間だけ、ブックの一覧と Outlook の見張りを動かす。</summary>
        private static void SetCom(AiTalk tab, bool on)
        {
            if (tab == null) return;
            bool changed, wasAny, any;
            lock (ComTabs)
            {
                wasAny = ComTabs.Count > 0;
                changed = on ? ComTabs.Add(tab.Id) : ComTabs.Remove(tab.Id);
                any = ComTabs.Count > 0;
            }
            if (!changed) return;
            if (any && !wasAny)
            {
                if (_comPoll == null)
                {
                    _comPoll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    _comPoll.Tick += delegate { ExcelHost.RefreshExcelList(); OutlookHost.RefreshOutlookFront(); };
                }
                _comPoll.Start();
                OutlookHost.NoteComTurnedOn();
                OutlookHost.StartOutlookWatch();
                ExcelHost.RefreshExcelList();
                OutlookHost.RefreshOutlookFront();
            }
            else if (!any)
            {
                if (_comPoll != null) _comPoll.Stop();
                OutlookHost.StopOutlookWatch();
                ExcelHost.ForgetExcelList();
                OutlookHost.ForgetOutlookFront();
            }
            MainWindow.SessionStatus(on
                ? "会話 " + tab.Name + " の COM をオンにしました。この会話の Claude が、開いている Excel のブックと Outlook を扱えます（「オフ」を押すか、この会話を閉じるまで）"
                : "会話 " + tab.Name + " の COM をオフにしました。この会話の Claude は Excel と Outlook を扱えません");
            PaintSessionBarCom();
        }

        /// <summary>会話を閉じた（プロジェクトフォルダで起動し直したときも）。その会話のオンを消す（知らせは出さない）。</summary>
        internal static void ForgetCom(AiTalk tab)
        {
            bool any;
            lock (ComTabs)
            {
                if (!ComTabs.Remove(tab.Id)) return;
                any = ComTabs.Count > 0;
            }
            if (!any)
            {
                if (_comPoll != null) _comPoll.Stop();
                OutlookHost.StopOutlookWatch();
                ExcelHost.ForgetExcelList();
                OutlookHost.ForgetOutlookFront();
            }
            PaintSessionBarCom();
        }

        /// <summary>「COM（Excel・Outlook）」の行を作る（BuildSessionBar から）。</summary>
        internal static void BuildSessionBarCom(Grid grid, int row, Func<string, int, string, TextBlock> label, Func<string, string, Panel, Button> button)
        {
            label("COM（Excel・Outlook）", row, "「オン」の間、この会話の Claude が、開いている Excel のブック（どれでも）と、開いている Outlook（classic）を扱える（会話ごと。ほかの会話からは扱えない。会話を閉じると消える。起動のたびにオフ）。\n扱ってほしいブックや Outlook を開いてから話しかける。AI に渡さない場所のブックは扱わない");
            _sessionBarCom = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(14, 0, 8, 0) };
            Grid.SetRow(_sessionBarCom, row);
            Grid.SetColumn(_sessionBarCom, 2);
            grid.Children.Add(_sessionBarCom);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetRow(buttons, row);
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);
            _sessionBarComOn = button("オン", "この会話の Claude が、開いている Excel のブックと Outlook を扱えるようにする（「オフ」を押すか、この会話を閉じるまで。ほかの会話からは扱えない）。\nExcel を変える前には、Claude が何をするかを示して許可を取る。Outlook には、頼まれたときだけ下書きを置く。保存・送信はしない", buttons);
            _sessionBarComOn.Click += delegate { SetCom(MainWindow.SessionBarTalk(), true); };
            _sessionBarComOff = button("オフ", "この会話の Claude が Excel と Outlook を扱えないようにする（動いている頼みは止まらない）", buttons);
            _sessionBarComOff.Click += delegate { SetCom(MainWindow.SessionBarTalk(), false); };
            PaintSessionBarCom();
        }

        /// <summary>「COM（Excel・Outlook）」の行を出し直す。</summary>
        internal static void PaintSessionBarCom()
        {
            if (_sessionBarCom == null) return;
            var shown = MainWindow.SessionBarTalk();
            var on = shown != null && ComOnFor(shown.Id);
            _sessionBarCom.Text = on ? "オン（この会話の Claude が、開いている Excel のブックと Outlook を扱えます）" : "オフ（この会話の Claude は Excel と Outlook を扱えません）";
            _sessionBarCom.Foreground = MainWindow.BarBrush(on ? "TextPrimary" : "TextMuted", System.Windows.Media.Brushes.Gray);
            _sessionBarComOn.IsEnabled = shown != null && !on;
            _sessionBarComOff.IsEnabled = on;
        }

        /// <summary>
        /// 今の状態の「COM」の段（Excel・Outlook と、その作業ファイル）。オフなら、扱えないことだけを1行。
        /// </summary>
        internal static void AppendComContext(StringBuilder text, string key, AiTalk tab)
        {
            if (tab == null)
            {
                text.Append("COM（Excel・Outlook）: 分からない（どの会話からの頼みか分からなかった。オン・オフは会話ごとなので、この会話でオンかどうかを渡せていない。Excel・Outlook を扱う頼みなら、excel.ps1・outlook.ps1 をそのまま試してよく、断られたら答えの手順のとおりにする）\n");
                return;
            }
            if (!ComOnFor(tab.Id))
            {
                text.Append("COM（Excel・Outlook）: オフ（この会話では利用者がオンにしていないので、Excel と Outlook は扱えない。excel.ps1・outlook.ps1 は断られる。扱ってほしいと頼まれたら、")
                    .Append(ComHowToAllow).Append("）\n");
                return;
            }
            text.Append("COM（Excel・Outlook）: オン（この会話で、利用者が「オフ」を押すまで、開いている Excel のブックと、開いている Outlook を扱える）\n");
            ExcelHost.AppendExcelContext(text, key);
            ExcelHost.AppendExcelFiles(text, tab != null ? tab.Name : null);
            OutlookHost.AppendOutlookContext(text);
            OutlookHost.AppendOutlookFiles(text, tab);
        }

        /// <summary>セッションの切り替えの下の段の「渡した状態」の一言に足す分。</summary>
        internal static string ExcelSummaryPart(AiTalk tab)
        {
            return tab != null && ComOnFor(tab.Id) ? "  ・COM オン" : string.Empty;
        }
    }
}
