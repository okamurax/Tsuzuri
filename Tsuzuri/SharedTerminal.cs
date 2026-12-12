using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using Tsuzuri.Views;

namespace Tsuzuri
{
    /// <summary>
    /// 共通ターミナル1つ（SPEC 19章。2026-11-08。2026-12-08 に MainWindow.AiShell.cs から部品に切り出した）。利用者と Claude が一緒に使う PowerShell。
    /// つまみの「共通ターミナル」のウィンドウに名前付きで幾つでも（T1・T2…。MainWindow.SessionShells.cs。2026-12-08〜09 はセッションの切り替えのウィンドウの右の列。前はエディタの画面の AI の欄の下にも1つあったが、2026-12-08 に欄ごと無くした）。
    /// ・画面を Claude に渡す: 話しかけるたびに、最後の 20 行と選んでいる文字を今の状態に足す。全部が要るときは Claude が
    ///   terminal.ps1 -Read で頼み、覚えている全部（1 万行まで）をファイルに書き出す。パスワードなどの行は伏せる
    /// ・Claude が文字を置く: terminal.ps1 -Type（-TypeFile）で頼み、Enter を付けずに入力欄に置く。Enter は利用者が押す。
    ///   中のプログラムが貼り付けの印（bracketed paste）を受け付けるなら複数行をまとめて置き、受け付けないなら
    ///   （RTX・PowerShell など。改行がそのまま実行になる）1行目だけを置き、残りは利用者が Enter を押すたびに1行ずつ置く
    /// ・Claude が Enter まで押す: -Enter（2026-12-08）。プロンプトだけの行で待っているときにだけ送る（画面の最後の行を読んで確かめる）。
    ///   複数行はいつも1行ずつ送り、次の行は、出力が落ち着いて、またプロンプトが出たのを確かめてから。パスワード・(Y/N) などの問いで止まっていれば、
    ///   残りを送らずに止める（2026-12-08 のレビュー。前は出力が 0.5 秒止まっただけで次を送り、遅い機器で行が欠け、問いに次の行が答えとして入った）
    /// </summary>
    internal sealed class SharedTerminal : IDisposable
    {
        internal sealed class ShellScreen
        {
            public List<string> Lines = new List<string>();
            public string Selection = string.Empty;
            public bool Bracketed;

            /// <summary>
            /// カーソルのある行そのもの（伏せる前。空なら空）。プロンプトだけの行かを見るためだけに使い、Claude には渡さない
            /// （2026-12-08 のレビュー。伏せたあとの行で判定すると、名前に password を含むプロンプトが問いに、token を含む問いが「それ以外」に化けた）。読めなければ null。
            /// </summary>
            public string CursorLine;

            /// <summary>前に印を付けた行（行を送った所）から、カーソルが何行下にあるか。印が無い・消えたら -1。</summary>
            public int Moved = -1;

            /// <summary>読んだときの、打鍵と出力の通し番号（読んでから置くまでに画面が動いたかを見る）。</summary>
            public int Activity;
        }

        /// <summary>毎回の今の状態に入れる行数。</summary>
        internal const int TailLines = 20;

        /// <summary>名前（T1・T2…）。</summary>
        internal readonly string Name;

        internal readonly TerminalView View;

        /// <summary>
        /// 入力欄に文字が残っていそうか（利用者が打ちかけている・Claude が置いたまま）。Enter・Ctrl+C・Esc で空と見なす。
        /// 残っているときは Claude の文字を置かない（混ざって、思わぬコマンドになるため）。
        /// </summary>
        private bool _pending;

        /// <summary>1行ずつ置く残りの行。利用者が Enter を押し、出力が落ち着いたら次を置く。</summary>
        private readonly Queue<string> _queue = new Queue<string>();

        /// <summary>Enter のあと、出力が落ち着くのを待っている（落ち着いたら次の行を置く。RTX はプロンプトが出る前の文字を捨てる）。</summary>
        private bool _waitingQuiet;

        private DispatcherTimer _quiet;

        /// <summary>1行ずつ置いている残りを、Enter も付けて出力が落ち着くたびに続けて送っているか（Claude が -Enter で頼んだ。2026-12-08）。</summary>
        private bool _autoEnter;

        /// <summary>続けて送っていた・1行ずつ置いていた行を止めたときの残りの行数（次の今の状態・次の頼みの答えで Claude に伝える。0 なら無い）。</summary>
        private int _stoppedLeft;

        /// <summary>止めたわけ（「利用者が打った・止めた」「パスワードなどの問いで止まっている」など）と、止めた時刻。</summary>
        private string _stoppedWhy;
        private DateTime _stoppedAt;

        /// <summary>最後に送った行（エコーが出ただけの行を、プロンプトと取り違えないため）。</summary>
        private string _lastSent = string.Empty;

        /// <summary>続けて送り始めたときのプロンプトの行。途中でつなぎ先が変わったら（TerminalText.TargetChanged。切れて手元の PowerShell に戻ったなど）残りを止める。分からなければ null。</summary>
        private string _promptStart;

        /// <summary>止めた行を頼んだ会話の番号（その会話に伝えるまで、止めた知らせを消さない）。分からなければ null。</summary>
        private string _stoppedFor;

        /// <summary>今の列（続けて送っている・1行ずつ置いている行）を頼んだ会話の番号。</summary>
        private string _queueFor;

        /// <summary>プロンプトを確かめている最中（画面を読むのを待っている間に、もう1つ走らせない）。</summary>
        private bool _checking;

        /// <summary>打鍵と出力の通し番号（利用者が打つ・中のプログラムが書くたびに進む）。画面を読んでから置くまでに進んでいたら、読んだ画面はもう古い。</summary>
        private int _activity;

        /// <summary>最後に行を送ってから、中のプログラムが何かを書いたか（エコーもプロンプトも来ないうちは、次の行を送らない）。</summary>
        private bool _outputSince;

        /// <summary>次の行を待つ限り（これを過ぎてもプロンプトが出なければ、残りを止める）。</summary>
        private DateTime _waitUntil;

        /// <summary>行の列の世代（止めた・新しく始めたら進める。画面を読んでいる間に変わっていたら、読んだ結果を使わない）。</summary>
        private int _generation;

        /// <summary>次の行を送るまで待つ長さ（プロンプトが戻らないコマンドの途中で、残りを送らないため）。</summary>
        private static readonly TimeSpan PromptWait = TimeSpan.FromSeconds(30);

        /// <summary>中の PowerShell が一度でも何かを書いたか（動き出したか）。</summary>
        private bool _started;

        /// <summary>話しかけられたときに読んだ画面（今の状態に書く）。読めなければ null。</summary>
        internal volatile ShellScreen Screen;

        /// <summary>見出しの一言（1行ずつ置いている残り・Claude が置いたこと）が変わった。</summary>
        internal event Action<string> StatusChanged;

        /// <param name="folder">PowerShell を始めるフォルダ（初めて出したときに聞く）。</param>
        internal SharedTerminal(string name, Func<string> folder)
        {
            Name = name;
            var powershell = "\"" + Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") + "\" -NoLogo";
            View = new TerminalView(() => powershell, folder);
            View.UserInput += OnInput;
            View.OutputWritten += OnOutput;
            // 中の PowerShell が終わったら、残りの行を止める（2026-12-08 のレビュー。前は列が残り、Enter で起動し直した別の PowerShell に続きが送られた）
            View.Ended += delegate
            {
                _pending = false;
                if (_queue.Count > 0) StopQueue("中の PowerShell が終わった");
            };
        }

        internal bool IsRunning
        {
            get { return View.IsRunning; }
        }

        /// <summary>中の PowerShell と、そこから動いたもののプロセスの番号（通信の解析。どのスレッドから呼んでもよい）。</summary>
        internal int[] ProcessIds()
        {
            return View.ProcessIds();
        }

        /// <summary>中の PowerShell が動いたあとで終わったか（exit など。タイル・欄は閉じるまで残る）。まだ起動していないものは false。</summary>
        internal bool Ended
        {
            get { return _started && !View.IsRunning; }
        }

        /// <summary>1行ずつ置いている残りの行数。</summary>
        internal int QueueCount
        {
            get { return _queue.Count; }
        }

        /// <summary>入力欄に文字が残っていそうか。</summary>
        internal bool Pending
        {
            get { return _pending; }
        }

        public void Dispose()
        {
            View.Dispose();
            _pending = false;
            Screen = null;
            CancelQueue();
        }

        /// <summary>
        /// 利用者が打った。Enter で、入力欄は空になったと見なし、1行ずつ置いている残りがあれば、出力が落ち着いてプロンプトが出るのを待って次を置く。
        /// Esc・Ctrl+C は、残りをやめる。字を打つ・貼り付ける・履歴を呼び出す（↑↓）と、入力欄に何かある印にし、残りがあれば止める。
        /// </summary>
        private void OnInput(string data)
        {
            var input = TerminalText.ReadInput(data);
            if (input.Activity) ++_activity;   // 履歴の呼び出し（↑↓）も画面を動かす（2026-12-08 の再レビュー）
            // Claude が続けて送っている最中は、利用者のどのキーでも残りを止める（ESC で始まる並び（矢印・フォーカスの知らせ）だけは除く。2026-12-08 のレビュー。
            // Tab（補完）・Ctrl+Z（機器の設定モードを抜ける）・Ctrl+D・Enter でも、そのあとの行が別の文脈で実行されうる）
            if (_autoEnter && _queue.Count > 0 && input.Key)
            {
                if (input.CtrlC || input.EnterOnly) _pending = false;
                else if (input.Typed) _pending = input.LeavesText;
                StopQueue(input.Cancel ? "利用者が止めた" : "利用者がキーを押した");
                return;
            }
            if (input.Cancel)
            {
                // Ctrl+C は入力欄を空にする。Esc は、PowerShell では空にするが、bash・ネットワーク機器では残るので、空になったとは見なさない（2026-12-08 のレビュー）
                if (input.CtrlC) _pending = false;
                if (_queue.Count > 0) StopQueue("利用者が止めた");
                return;
            }
            if (input.EnterOnly)
            {
                _pending = false;
                if (_queue.Count > 0 && !_autoEnter) WaitForPrompt();   // 1行ずつ置いている: 利用者の Enter のあと、プロンプトが出たら次を置く
                return;
            }
            if (!input.Typed) return;   // 矢印などのキーだけ

            // 字を打った・貼り付けた・履歴を呼び出した（↑↓）: 入力欄に何かある印にする（改行の付いた貼り付けは、Enter 1回とは数えない）。
            // 残りの行があれば止める（打った文字が次の行の頭に付いて実行されないように。1行ずつ置いているときも、貼り付けと混ざるので止める。2026-12-08 のレビュー）
            _pending = input.LeavesText;
            if (_queue.Count > 0 && (_autoEnter || data.IndexOf('\r') >= 0 || data.IndexOf("\x1b[200~", StringComparison.Ordinal) >= 0)) StopQueue("利用者が打った");
        }

        /// <summary>出力を書いた。次の行を待っているなら、落ち着くまで待ち直す。</summary>
        private void OnOutput()
        {
            _started = true;
            _outputSince = true;
            ++_activity;
            if (!_waitingQuiet) return;
            // 出力が出続けるコマンド（ビルド・ping など）でも、限りを過ぎたら残りを止める（2026-12-08 のレビュー。出力が止まったときにしか限りを見ないと、
            // 何分でも待ち、終わってプロンプトが出たとたんに残りを送る。その間に Claude は「止まった」と考えて送り直しうる）
            if (DateTime.UtcNow > _waitUntil)
            {
                StopQueue("前の行のあと " + (int)PromptWait.TotalSeconds + " 秒たってもプロンプトが出ない（まだ動いている）");
                return;
            }
            RestartQuiet();
        }

        /// <summary>行を送った・利用者が Enter を押した: 次の行を、出力が落ち着いてプロンプトが出るまで待つ。</summary>
        private void WaitForPrompt()
        {
            ++_generation;   // 待ちごとに世代を進める（前の待ちで読みかけていた画面を、この待ちの判断に使わない。2026-12-08 のレビュー）
            _outputSince = false;
            _waitUntil = DateTime.UtcNow + PromptWait;
            _waitingQuiet = true;
            RestartQuiet();
        }

        /// <summary>出力が 0.5 秒止まったら、画面の最後の行を読んで、プロンプトなら次の行を置く。</summary>
        private void RestartQuiet()
        {
            if (_quiet == null)
            {
                _quiet = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _quiet.Tick += delegate
                {
                    _quiet.Stop();
                    if (_waitingQuiet) CheckPromptThenPlace();
                };
            }

            _quiet.Stop();
            _quiet.Start();
        }

        /// <summary>
        /// 出力が落ち着いた。画面の最後の行（カーソルの行）を読み、プロンプトだけなら次の行を置く。パスワード・(Y/N) などの問いなら残りを止める。
        /// まだ何も書かれていない・プロンプトが出ていないなら待ち直し、限りを過ぎたら残りを止める。
        /// </summary>
        private async void CheckPromptThenPlace()
        {
            if (_checking)
            {
                RestartQuiet();   // 前の確かめが画面を読んでいる最中: 待ち直す（前の確かめが世代違いで戻ると、待ちが止まったままになるため）
                return;
            }
            var generation = _generation;
            if (!View.IsRunning)
            {
                StopQueue("中の PowerShell が終わった");
                return;
            }

            ShellScreen screen = null;
            if (_outputSince)
            {
                _checking = true;
                var activity = _activity;
                try
                {
                    // moved は、印（前の行を送った所。PlaceNextLine・置く直前の読み取りが付ける）から、カーソルが何行下か。ここでは印を付け直さない
                    // （まだ動いている最中の行に付け直すと、そのあと同じ行に出たプロンプトを「進んでいない」と見てしまう）
                    screen = ParseScreen(await View.RunScriptAsync("tsuzuriScreen(1)"));
                }
                catch (Exception)
                {
                }
                finally
                {
                    _checking = false;
                }
                if (generation != _generation || !_waitingQuiet) return;   // 読んでいる間に止めた・終わった・次の待ちに移った
                if (activity != _activity)
                {
                    RestartQuiet();   // 読んでいる間に画面が動いた（出力・利用者のキー）: 読んだ画面はもう古いので、落ち着くのを待ち直す
                    return;
                }
            }

            var line = screen != null ? screen.CursorLine : null;
            var kind = line == null ? TerminalText.LineKind.Busy : TerminalText.KindOf(line);
            if (kind == TerminalText.LineKind.Prompt)
            {
                // 前の行を送った所から、カーソルが下へ進んでいない: 送る前の古いプロンプトが見えているだけ（エコーがまだ届いていない。遅い回線・遅い機器）。まだ送らない
                if (screen.Moved == 0) kind = TerminalText.LineKind.Busy;
                // 送った行のエコーが出ただけ（行の終わりが、送った行そのもの）なら、まだプロンプトではない（送った行が % や $ で終わると、プロンプトに見える）
                else if (TerminalText.IsEcho(line, _lastSent)) kind = TerminalText.LineKind.Busy;
            }
            if (kind == TerminalText.LineKind.Question)
            {
                StopQueue("中のプログラムがパスワード・(Y/N) などを尋ねて止まっている（答えるのは利用者）");
                return;
            }
            if (kind == TerminalText.LineKind.Prompt)
            {
                // つなぎ先が、送り始めたときと変わった・切れた（ssh が終わって手元の PowerShell に戻ったなど）。残りを別の相手で実行しない
                if (_promptStart != null && TerminalText.TargetChanged(_promptStart, line))
                {
                    StopQueue("プロンプトが、送り始めたときの「" + TerminalText.PromptHead(_promptStart) + "」のものから「" + TerminalText.PromptHead(line) + "」のものに変わった（つなぎ先が変わったか、接続が切れた）");
                    return;
                }
                _waitingQuiet = false;
                PlaceNextLine();
                return;
            }
            if (DateTime.UtcNow > _waitUntil)
            {
                StopQueue("前の行のあと " + (int)PromptWait.TotalSeconds + " 秒たってもプロンプトが出ない（まだ動いているか、応えが無い）");
                return;
            }
            RestartQuiet();   // まだ動いている: 待ち直す
        }

        private void PlaceNextLine()
        {
            if (_queue.Count == 0)
            {
                ShowStatus();
                return;
            }

            var line = _queue.Dequeue();
            // 送る前に、今のカーソルの行（プロンプトの行）に印を付ける（次の確かめで、ここから下へ進んだかを見る）。印を付ける頼みは、このあとの出力より先に端末に届く
            try
            {
                View.RunScriptAsync("tsuzuriMark()");
            }
            catch (Exception)
            {
            }
            if (_autoEnter)
            {
                // Claude が Enter まで頼んだ: 次の行を Enter 付きで送り、またプロンプトが出るのを待つ
                if (!View.WriteInput(line + "\r"))
                {
                    _queue.Enqueue(line);   // 送れなかった行も残りに数える
                    StopQueue("共通ターミナルに書けなかった");
                    return;
                }
                _lastSent = line;
                if (_queue.Count > 0) WaitForPrompt();
                else _autoEnter = false;
                ShowStatus(_queue.Count > 0 ? null : "Claude が実行した");
                return;
            }
            if (line.Length > 0)
            {
                if (!View.WriteInput(line))
                {
                    _queue.Enqueue(line);
                    StopQueue("共通ターミナルに書けなかった");
                    return;
                }
                _pending = true;
            }
            ShowStatus();
        }

        /// <summary>残りの行を止めて、止めたことを覚える（次の今の状態・次の頼みの答えで Claude に伝える）。</summary>
        private void StopQueue(string why)
        {
            _stoppedLeft = _queue.Count;
            _stoppedWhy = why;
            _stoppedAt = DateTime.Now;
            _stoppedFor = _queueFor;
            var auto = _autoEnter;
            CancelQueue();
            if (_stoppedLeft > 0) ShowStatus((auto ? "Claude が送る残りの " : "1行ずつ置く残りの ") + _stoppedLeft + " 行を止めた（" + why + "）");
        }

        /// <summary>利用者が見出しの「止める」を押した: 残りの行を止める。</summary>
        internal void StopByUser()
        {
            if (_queue.Count > 0) StopQueue("利用者が止めた");
        }

        private void CancelQueue()
        {
            ++_generation;
            _queue.Clear();
            _waitingQuiet = false;
            _autoEnter = false;
            if (_quiet != null) _quiet.Stop();
            ShowStatus();
        }

        /// <summary>見出しに、1行ずつ置いている残りか、Claude が置いたことを出す。</summary>
        private void ShowStatus(string text = null)
        {
            var handler = StatusChanged;
            if (handler == null) return;
            handler(_queue.Count > 0
                ? (_autoEnter ? "Claude が実行中 残り " + _queue.Count + " 行（「止める」か、ここを押してから Esc でやめる）" : "残り " + _queue.Count + " 行（Enter で次・「止める」か Esc でやめる）")
                : text ?? string.Empty);
        }

        /// <summary>
        /// Claude の文字を置く（画面のスレッドで。shell-type）。enter が false なら Enter は付けない（押すのは利用者）。
        /// enter が true なら Enter まで送って実行する（2026-12-08。利用者の判断: Claude が Enter を押してよい。何を押してよいかは指示で決める）。
        /// 返すのは「ok」か「error」と、Claude に見せる一言（タブ区切り）。
        /// </summary>
        /// <param name="cursorLine">置く直前に読んだ画面の最後の行（カーソルの行）。読めなければ null。</param>
        /// <param name="oneByOne">複数行を、貼り付けの印を使わずに1行ずつ置く（-Lines。ネットワーク機器など、印を受け付けない相手に確かに1行ずつ送るため）。</param>
        /// <param name="activity">画面を読んだときの通し番号（ShellScreen.Activity）。読めなかったら -1。</param>
        /// <param name="requester">頼んだ会話の番号（止めた知らせを、その行を頼んだ会話に伝えるまで消さないため）。分からなければ空。</param>
        internal string Type(string text, bool bracketed, bool enter, string cursorLine, bool oneByOne, int activity, string requester)
        {
            // 画面を読んでから置くまでの間に、利用者が打った・中のプログラムが書いた: 読んだ「プロンプトだけ」はもう古い。Enter まで押すのはやめる
            // （2026-12-08 のレビュー。打った字の後ろに Claude の行が付いて実行されるのを防ぐ）
            if (enter && cursorLine != null && activity != _activity)
                return "error\t" + Label + "の画面を読んだあと、置くまでの間に、利用者が打ったか出力が動いたので、Enter まで押すのはやめた（何も送っていない）。少し待って頼み直す。";

            var stopped = TakeStoppedNote(requester);
            // 前に頼まれた行を途中で止めていて、それをまだ Claude に伝えていないなら、Enter まで押す頼みは一度断る（2026-12-08 のレビュー。
            // 設定の途中で止まったのを知らないまま、続き（save など）を実行させない。止まったことを伝え、画面で確かめてから頼み直させる）
            if (stopped != null && enter)
                return "error\t" + stopped + "今回の行は送っていない（何も実行していない）。-Read でどこまで実行されたかを確かめ、利用者に伝えてから、要れば頼み直す。";
            // 手元の PowerShell のプロンプトなら、貼り付けの印を受け付けるという端末の覚えを信じない（前につないでいた相手の印が残っているだけのことがある。
            // まとめて置くと、改行ごとに実行される。2026-12-08 の再レビュー）
            var local = cursorLine != null && TerminalText.IsLocalPrompt(cursorLine);
            var answer = TypeCore(text, bracketed && !oneByOne && !local, enter, cursorLine, oneByOne);
            if (_queue.Count > 0) _queueFor = string.IsNullOrEmpty(requester) ? null : requester;
            if (stopped == null) return answer;
            var tab = answer.IndexOf('\t');
            return tab < 0 ? answer : answer.Substring(0, tab + 1) + stopped + answer.Substring(tab + 1);
        }

        /// <summary>前に続けて送っていた行を止めたことの一言（一度だけ返す）。無ければ null。</summary>
        /// <summary>
        /// 止めた知らせ。消すのは、その行を頼んだ会話（か、頼んだ会話が分からないとき）に返したときだけ（2026-12-08 の再レビュー。前は、別の会話の頼みが先に消して、
        /// 頼んだ会話には止まったことが伝わらなかった）。
        /// </summary>
        private string TakeStoppedNote(string requester)
        {
            if (_stoppedLeft <= 0) return null;
            var note = "（" + StoppedText() + "）";
            if (_stoppedFor != null && !string.IsNullOrEmpty(requester) && requester != _stoppedFor) return note;   // 別の会話: 伝えるが、消さない
            _stoppedLeft = 0;
            _stoppedWhy = null;
            _stoppedFor = null;
            return note;
        }

        /// <summary>止めたことの文（どの会話の頼みかは分からないので、そう書く）。</summary>
        private string StoppedText()
        {
            return "この共通ターミナルで前に Claude が頼んだ行（この会話の頼みとは限らない）は、" + _stoppedAt.ToString("HH:mm") + " に、残りの " + _stoppedLeft + " 行を送らずに止めた。わけ: " + _stoppedWhy;
        }

        private string TypeCore(string text, bool bracketed, bool enter, string cursorLine, bool oneByOne)
        {
            if (!View.IsRunning)
                return "error\t" + Label + "が開いていない。terminal.ps1 -Open -Terminal " + Name + " で出してから置き直す。";
            if (_queue.Count > 0)
                return _autoEnter
                    ? "error\t前に頼まれた行をまだ送っている（残り " + _queue.Count + " 行）。終わるまで待つ（利用者はタイルの「止める」で止められる）。"
                    : "error\t前に置いた行の残りがまだある（" + _queue.Count + " 行）。利用者が Enter で進めるか、「止める」・Esc でやめるまで待つ。";

            // 画面の最後の行（カーソルの行）で確かめる（2026-12-08 のレビュー）。問い（パスワード・(Y/N) など）で止まっていれば、置かない（置いた行が答えになる）。
            // Enter まで押すのは、プロンプトだけの行で待っているときだけ（履歴を呼び出した・貼り付けたなどで入力欄に字が残っていると、その後ろに付いて実行されるため。
            // 打ったキーから推し量る _pending より確か）
            var kind = cursorLine == null ? TerminalText.LineKind.Busy : TerminalText.KindOf(cursorLine);
            if (kind == TerminalText.LineKind.Question)
                return "error\t" + Label + "は、中のプログラムがパスワード・(Y/N) などを尋ねて止まっている。置かない（置いた行が答えになる）。答えるのは利用者。";
            if (enter && cursorLine == null)
                return "error\t" + Label + "の画面を読めなかったので、Enter まで押すのはやめた（何も送っていない）。少し待って頼み直す。続くなら利用者に伝える。";
            // 続きの行（PowerShell の「>>」）で待っている: 利用者が打ちかけた塊の続きに足して実行することになるので、最初の行は断る
            if (enter && cursorLine.Trim() == ">>")
                return "error\t" + Label + "は、入力の続きの行（>>）で待っている（利用者が複数行を打ちかけている）ので、Enter まで押すのはやめた（何も送っていない）。利用者に Ctrl+C で空にしてもらう。";
            if (enter && kind != TerminalText.LineKind.Prompt)
                return "error\t" + Label + "のカーソルの行がプロンプトだけになっていない（前のコマンドがまだ動いている・入力欄に文字が残っている・プロンプトの終わりが > # $ % でない相手、のどれか）ので、"
                       + "Enter まで押すのはやめた（何も送っていない）。-Read か今の状態の画面で様子を見る。動いている最中なら、-Enter なしでも置かない（置いた字が、動いているプログラムへの入力になる）。"
                       + "入力欄に文字が残っているなら、利用者に Enter か Ctrl+C で空にしてもらう。";
            if (_pending && !enter)
                return "error\t入力欄に文字が残っている（利用者が打ちかけているか、前に置いた文字のまま）。利用者に Enter か Ctrl+C で空にしてもらう。";

            // 制御の文字は落とす（貼り付けの印の終わりや Enter を中に混ぜて、勝手に実行させないため）。最後の改行も付けない。
            var normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            var clean = new StringBuilder(normalized.Length);
            foreach (var c in normalized)
            {
                if (c == '\n' || c == '\t' || (c >= ' ' && c != '\x7f')) clean.Append(c);
            }
            var body = clean.ToString().TrimEnd('\n');
            if (body.Trim().Length == 0) return "error\t置く文字が無い。";

            var lines = body.Split('\n');
            // Enter まで押す複数行は、いつも1行ずつ（プロンプトを確かめながら）送る。貼り付けの印でまとめて送ると、印を受け付けない相手（前の相手の印が残っているとき）で
            // 待たずに全部が実行される（2026-12-08 のレビュー）
            if (lines.Length == 1 || (bracketed && !enter))
            {
                // 印を受け付けるなら、印の中の改行は実行にならない（xterm の貼り付けと同じく、改行は CR で送る）。
                // 1行なら印は要らない。タブは補完になるので、印の外では空白にする。
                // Enter まで押す1行には、印を付けない（印の覚えが古いと、印の字ごと実行される。2026-12-08 の再レビュー）
                var data = lines.Length == 1 && (!bracketed || enter)
                    ? body.Replace("\t", "    ")
                    : "\x1b[200~" + body.Replace("\n", "\r") + "\x1b[201~";
                if (enter)
                {
                    if (!View.WriteInput(data + "\r")) return "error\t" + Label + "に書けなかった。";
                    _lastSent = lines[0];
                    _pending = false;
                    ShowStatus("Claude が実行した");
                    return "ok\t" + Where + "1 行置いて Enter を押した（実行した。結果は -Read か、次に話しかけられたときの画面で見る）。";
                }
                if (!View.WriteInput(data)) return "error\t" + Label + "に書けなかった。";
                _pending = true;
                ShowStatus("Claude が置いた（Enter は自分で）");
                return "ok\t" + Where + (lines.Length == 1 ? "1 行" : lines.Length + " 行をまとめて") + "置いた（Enter は押していない。押すのは利用者）。";
            }

            // 印を受け付けない（改行がそのまま実行になる）。1行目だけを置き、残りは利用者の Enter ごとに。
            // Enter まで頼まれたら、1行ずつ Enter を付けて送り、出力が落ち着いてプロンプトが出たのを確かめるたびに次を送る（RTX はプロンプトが出る前の文字を捨てるため）
            foreach (var line in lines.Skip(1)) _queue.Enqueue(line.Replace("\t", "    "));
            var first = lines[0].Replace("\t", "    ");
            if (enter)
            {
                _autoEnter = true;
                _promptStart = cursorLine;
                if (!View.WriteInput(first + "\r"))
                {
                    CancelQueue();
                    return "error\t" + Label + "に書けなかった。";
                }
                _lastSent = first;
                _pending = false;
                WaitForPrompt();
                ShowStatus();
                return "ok\t" + Where + lines.Length + " 行を、1行ずつ Enter を付けて送り始めた（まだ1行目だけ。次の行は、出力が落ち着いてプロンプトが出たのを確かめてから送る。"
                       + "パスワード・(Y/N) などの問いで止まる・" + (int)PromptWait.TotalSeconds + " 秒プロンプトが出ない・利用者が打つか止めると、残りを送らずに止める。"
                       + "全部送れたか・止まったかは、-Read か次に話しかけられたときの今の状態で確かめる）。";
            }
            _promptStart = cursorLine != null && TerminalText.KindOf(cursorLine) == TerminalText.LineKind.Prompt ? cursorLine : null;
            if (first.Length > 0 && !View.WriteInput(first))
            {
                CancelQueue();
                return "error\t" + Label + "に書けなかった。";
            }
            _pending = first.Length > 0;
            ShowStatus();
            return "ok\t" + Where + "1 行目を置いた。" + (oneByOne ? "-Lines なので、" : "中のプログラムが貼り付けの印を受け付けないので、") + "残りの " + (lines.Length - 1)
                   + " 行は、利用者が Enter を押すたびに、プロンプトが出たのを確かめて1行ずつ置く（問いで止まった・" + (int)PromptWait.TotalSeconds + " 秒プロンプトが出ない・利用者が止めると、残りは置かない）。";
        }

        /// <summary>Claude に見せる呼び名（「共通ターミナル T1」）。</summary>
        internal string Label
        {
            get { return "共通ターミナル " + Name; }
        }

        /// <summary>答えの頭に付ける、どこに置いたか。</summary>
        private string Where
        {
            get { return Label + " に"; }
        }

        /// <summary>
        /// 画面を読む（パイプのスレッドから呼ぶ。画面のスレッドは空いていること）。
        /// count 行（0 なら覚えている全部）。出していない・読めなければ null。パスワードなどの行は伏せる。
        /// </summary>
        /// <param name="mark">読んだあと、カーソルの行に印を付ける（これから行を置く。置く直前の読み取りだけ）。</param>
        internal ShellScreen ReadScreen(int count, int timeout, bool mark = false)
        {
            Task<string> task;
            var activity = 0;
            try
            {
                task = View.Dispatcher.Invoke(new Func<Task<string>>(delegate
                {
                    activity = _activity;
                    // 印を付けるのは、列が無いときだけ（続けて送っている最中に、断られる頼みが印を動かさないように）
                    return View.IsRunning ? View.RunScriptAsync("tsuzuriScreen(" + count + (mark && _queue.Count == 0 ? ", true)" : ")")) : null;
                }), TimeSpan.FromSeconds(10)) as Task<string>;
            }
            catch (Exception)
            {
                return null;
            }

            if (task == null) return null;
            try
            {
                if (!task.Wait(timeout)) return null;
                var screen = ParseScreen(task.Result);
                if (screen != null) screen.Activity = activity;
                return screen;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>tsuzuriScreen の答え（JSON）を読む。パスワードなどの行は伏せる。読めなければ null。</summary>
        private static ShellScreen ParseScreen(string json)
        {
            var value = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json) as Dictionary<string, object>;
            if (value == null) return null;

            var screen = new ShellScreen();
            object item;
            if (value.TryGetValue("lines", out item) && item is object[])
                screen.Lines.AddRange(TerminalText.MaskLines(((object[])item).Select(line => line as string ?? string.Empty)));
            if (value.TryGetValue("selection", out item) && item is string)
            {
                var selection = ((string)item).Replace("\r\n", "\n");
                screen.Selection = string.Join("\n", TerminalText.MaskLines(selection.Split('\n')));
                // 選んだ文字のある行（行の全部）を伏せると変わるなら、選んだ文字は伏せる行の一部（値だけを選んだなど）: 伏せた行のほうを渡す（2026-12-08 のレビュー）
                object around;
                if (selection.Trim().Length > 0 && value.TryGetValue("selectionLines", out around) && around is object[])
                {
                    var whole = ((object[])around).Select(line => line as string ?? string.Empty).ToList();
                    var masked = TerminalText.MaskLines(whole).ToList();
                    if (!whole.SequenceEqual(masked)) screen.Selection = string.Join("\n", masked);
                }
            }
            if (value.TryGetValue("bracketed", out item) && item is bool) screen.Bracketed = (bool)item;
            if (value.TryGetValue("cursor", out item) && item is string) screen.CursorLine = (string)item;
            // 全画面のプログラム（vim・less など。代わりの画面）の中: カーソルの行がたまたま記号で終わっていても、プロンプトではない
            if (value.TryGetValue("alternate", out item) && item is bool && (bool)item && screen.CursorLine != null) screen.CursorLine = string.Empty;
            if (value.TryGetValue("moved", out item) && item is int) screen.Moved = (int)item;
            return screen;
        }

        /// <summary>
        /// 今の状態に足す、この共通ターミナルの段（画面のスレッドで）。開いていなければ何も足さない。
        /// note は呼び名のあとの括弧に足す一言（「今は隠している」など。無ければ null）。fenced は中身を囲む関数（MainWindow.Fenced）。
        /// </summary>
        internal void AppendContext(StringBuilder text, string note, Func<string, string> fenced)
        {
            if (!View.IsRunning) return;

            text.Append(Label).Append("（利用者と一緒に使う PowerShell").Append(string.IsNullOrEmpty(note) ? string.Empty : "。" + note).Append("）");
            var screen = Screen;
            if (screen == null)
            {
                text.Append(": 画面を読めなかった。\n");
                AppendQueueNotes(text);
                return;
            }

            // 中に ``` があっても囲みが切れないように、Fenced で囲む（2026-11-22）
            text.Append("の画面の最後の ").Append(screen.Lines.Count).Append(" 行（全部は、共通ターミナルの決まりのファイル（基本の指示の「決まりのファイル」）のとおり -Read で）:\n")
                .Append(fenced(string.Join("\n", screen.Lines)));
            if (screen.Selection.Trim().Length > 0)
                text.Append(Label).Append("で選んでいる文字:\n").Append(fenced(screen.Selection));
            AppendQueueNotes(text);
        }

        /// <summary>止めた知らせ（消さない）。無ければ空。中の PowerShell が終わったときの断り・今の状態の行に添える。</summary>
        internal string StoppedNote()
        {
            return _stoppedLeft > 0 ? StoppedText() + "。" : string.Empty;
        }

        /// <summary>今の状態に足す、止めた行・残りの行・入力欄の様子。</summary>
        private void AppendQueueNotes(StringBuilder text)
        {
            if (_stoppedLeft > 0)
                text.Append(StoppedText()).Append("。\n");
            if (_queue.Count > 0)
                text.Append(Label).Append(_autoEnter ? "には、Claude が続けて送っている残りが " : "には、1行ずつ置いている残りが ").Append(_queue.Count).Append(" 行ある（まだ送り終えていない）。\n");
            else if (_pending)
                text.Append(Label).Append("の入力欄には文字が残っているかもしれない（Enter を押していない）。\n");
        }

        /// <summary>覚えている全部をファイルに書き出す（パイプのスレッドから）。返すのは「ok→パス」か「error→一言」。</summary>
        internal string Dump(string path)
        {
            var screen = ReadScreen(0, 10000);
            if (screen == null) return "error\t" + Label + "が開いていないか、読めなかった。";

            try
            {
                File.WriteAllText(path, string.Join("\n", screen.Lines) + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                return "error\t書き出せなかった: " + ex.Message.Replace("\r", " ").Replace("\n", " ");
            }

            // 続けて送っている最中か・途中で止めたかも添える（2026-12-08 のレビュー。-Read で「全部送れたか」を確かめさせるので、ここに出ないと全部送れたと読める）。
            // 止めた知らせは消さない（次の -Type の答えでも伝える）
            string notes;
            try
            {
                notes = View.Dispatcher.Invoke(new Func<string>(delegate
                {
                    var text = new StringBuilder();
                    AppendQueueNotes(text);
                    return text.ToString().Replace("\n", " ").Trim();
                }), TimeSpan.FromSeconds(5)) as string ?? string.Empty;
            }
            catch (Exception)
            {
                notes = string.Empty;
            }
            return "ok\t" + path + "（" + Label + "。" + screen.Lines.Count + " 行。パスワードなどの行は伏せた）" + (notes.Length > 0 ? " " + notes : string.Empty);
        }
    }
}
