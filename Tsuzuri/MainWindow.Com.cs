using System;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace Tsuzuri
{
    // MainWindow の一部: COM（Excel・Outlook）のオン・オフ（2026-12-10。利用者の判断。SPEC 19章）。
    // 利用者の考え: COM のエクスプローラの画面（Excel・Outlook の一覧）はやめて、AI の会話からだけ指示する。触ってほしいときは、対象のブックや Outlook を開いてから話しかける。
    // ブックやフォルダを選ぶ仕組みも「AI にいつも伝えること」も要らない。Excel と Outlook をまとめて、セッションの切り替えの下の段の「COM（Excel・Outlook）」の行の「オン」「オフ」だけ。
    // オンの間、Claude は開いているブックを全部（AI に渡さない場所のものを除く）と、開いている Outlook を扱える。オフなら excel.ps1・outlook.ps1 の頼みを断る。
    // 全部の会話で共有し、覚えない（起動のたびにオフ。MeshCentral の端末と同じ）。
    public partial class MainWindow
    {
        private static volatile bool _comOn;

        /// <summary>COM がオンか（パイプのスレッドからも読む）。</summary>
        private static bool ComOn
        {
            get { return _comOn; }
        }

        private static TextBlock _sessionBarCom;
        private static Button _sessionBarComOn;
        private static Button _sessionBarComOff;

        /// <summary>オンの間、開いているブックの一覧を読み直す（今の状態の「Excel」の段に書くため）。</summary>
        private static System.Windows.Threading.DispatcherTimer _comPoll;

        private const string ComHowToAllow = "利用者に、セッションの切り替えのウィンドウの、会話の端末（Claude Code が動いている画面）の下の段の「COM（Excel・Outlook）」の行の「オン」を押してもらう（押すのは利用者。こちらからはできない）";

        /// <summary>オフのときの断り（excel.ps1・outlook.ps1 の答え）。</summary>
        private static string ComRefusal(string what)
        {
            return what + " は、今は扱えない（利用者が COM（Excel・Outlook）をオフにしている。何もしていない）。扱ってほしいと頼まれているなら、" + ComHowToAllow;
        }

        /// <summary>オン・オフを切り替える（画面のスレッドで）。</summary>
        private static void SetCom(bool on)
        {
            if (_comOn == on) return;
            _comOn = on;
            if (on)
            {
                if (_comPoll == null)
                {
                    _comPoll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    _comPoll.Tick += delegate { RefreshExcelList(); RefreshOutlookFront(); };
                }
                _comPoll.Start();
                NoteComTurnedOn();
                StartOutlookWatch();
                RefreshExcelList();
                RefreshOutlookFront();
                SessionStatus("COM をオンにしました。Claude が、開いている Excel のブックと Outlook を扱えます（全部の会話。「オフ」を押すまで）");
            }
            else
            {
                if (_comPoll != null) _comPoll.Stop();
                StopOutlookWatch();
                ForgetExcelList();
                ForgetOutlookFront();
                SessionStatus("COM をオフにしました。Claude は Excel と Outlook を扱えません");
            }
            PaintSessionBarCom();
        }

        /// <summary>「COM（Excel・Outlook）」の行を作る（BuildSessionBar から）。</summary>
        private static void BuildSessionBarCom(Grid grid, int row, Func<string, int, string, TextBlock> label, Func<string, string, Panel, Button> button)
        {
            label("COM（Excel・Outlook）", row, "「オン」の間、Claude が、開いている Excel のブック（どれでも）と、開いている Outlook（classic）を扱える（全部の会話で共有。起動のたびにオフ）。\n扱ってほしいブックや Outlook を開いてから話しかける。AI に渡さない場所のブックは扱わない");
            _sessionBarCom = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(_sessionBarCom, row);
            Grid.SetColumn(_sessionBarCom, 1);
            grid.Children.Add(_sessionBarCom);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetRow(buttons, row);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
            _sessionBarComOn = button("オン", "Claude が、開いている Excel のブックと Outlook を扱えるようにする（「オフ」を押すまで。全部の会話で共有）。\nExcel を変える前には、Claude が何をするかを示して許可を取る。Outlook には、頼まれたときだけ下書きを置く。保存・送信はしない", buttons);
            _sessionBarComOn.Click += delegate { SetCom(true); };
            _sessionBarComOff = button("オフ", "Claude が Excel と Outlook を扱えないようにする（動いている頼みは止まらない）", buttons);
            _sessionBarComOff.Click += delegate { SetCom(false); };
            PaintSessionBarCom();
        }

        /// <summary>「COM（Excel・Outlook）」の行を出し直す。</summary>
        private static void PaintSessionBarCom()
        {
            if (_sessionBarCom == null) return;
            var on = _comOn;
            _sessionBarCom.Text = on ? "オン（Claude が、開いている Excel のブックと Outlook を扱えます）" : "オフ（Claude は Excel と Outlook を扱えません）";
            _sessionBarCom.Foreground = BarBrush(on ? "TextPrimary" : "TextMuted", System.Windows.Media.Brushes.Gray);
            _sessionBarComOn.IsEnabled = !on;
            _sessionBarComOff.IsEnabled = on;
        }

        /// <summary>
        /// 今の状態の「COM」の段（Excel・Outlook と、その作業ファイル）。オフなら、扱えないことだけを1行。
        /// </summary>
        private static void AppendComContext(StringBuilder text, string key, AiTab tab)
        {
            if (!_comOn)
            {
                text.Append("COM（Excel・Outlook）: オフ（利用者がオフにしているので、Excel と Outlook は扱えない。excel.ps1・outlook.ps1 は断られる。扱ってほしいと頼まれたら、")
                    .Append(ComHowToAllow).Append("）\n");
                return;
            }
            text.Append("COM（Excel・Outlook）: オン（利用者が「オフ」を押すまで、開いている Excel のブックと、開いている Outlook を扱える）\n");
            AppendExcelContext(text, key);
            AppendExcelFiles(text, tab);
            AppendOutlookContext(text);
            AppendOutlookFiles(text, tab);
        }

        /// <summary>セッションの切り替えの下の段の「渡した状態」の一言に足す分。</summary>
        private static string ExcelSummaryPart()
        {
            return _comOn ? "  ・COM オン" : string.Empty;
        }
    }
}
