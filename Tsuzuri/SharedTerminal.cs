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
    /// セッションの切り替えのウィンドウの右に名前付きで幾つでも（T1・T2…。MainWindow.SessionShells.cs。前はエディタの画面の AI の欄の下にも1つあったが、2026-12-08 に欄ごと無くした）。
    /// ・画面を Claude に渡す: 話しかけるたびに、最後の 20 行と選んでいる文字を今の状態に足す。全部が要るときは Claude が
    ///   terminal.ps1 -Read で頼み、覚えている全部（1 万行まで）をファイルに書き出す。パスワードなどの行は伏せる
    /// ・Claude が文字を置く: terminal.ps1 -Type（-TypeFile）で頼み、Enter を付けずに入力欄に置く。Enter は利用者が押す。
    ///   中のプログラムが貼り付けの印（bracketed paste）を受け付けるなら複数行をまとめて置き、受け付けないなら
    ///   （RTX・PowerShell など。改行がそのまま実行になる）1行目だけを置き、残りは利用者が Enter を押すたびに1行ずつ置く
    /// </summary>
    internal sealed class SharedTerminal : IDisposable
    {
        internal sealed class ShellScreen
        {
            public List<string> Lines = new List<string>();
            public string Selection = string.Empty;
            public bool Bracketed;
        }

        /// <summary>毎回の今の状態に入れる行数。</summary>
        internal const int TailLines = 20;

        /// <summary>名前（セッションの切り替えのものは T1・T2…。エディタの画面のものは null）。</summary>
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

        /// <summary>Claude が続けて送っていた行を、利用者が打ったので止めたときの残りの行数（次の今の状態・次の頼みの答えで Claude に伝える。0 なら無い）。</summary>
        private int _stoppedLeft;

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
        }

        internal bool IsRunning
        {
            get { return View.IsRunning; }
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
        /// 利用者が打った。Enter で、入力欄は空になったと見なし、1行ずつ置いている残りがあれば、出力が落ち着くのを待って次を置く。
        /// Esc・Ctrl+C は、残りをやめる。
        /// </summary>
        private void OnInput(string data)
        {
            // Claude が続けて送っている最中に、改行の付いた文字を貼り付けた: 文字を打ったときと同じく残りを止める（Enter としては扱わない）
            if (_autoEnter && data.IndexOf('\r') >= 0 && Regex.Replace(data, @"\x1b(\[[0-9;?]*[ -/]*[@-~]|O.|.)", string.Empty).Any(c => c > ' ' && c != '\x7f'))
            {
                _stoppedLeft = _queue.Count;
                CancelQueue();
                ShowStatus("利用者が打ったので、Claude が送る残りの " + _stoppedLeft + " 行を止めた");
                return;
            }
            if (data.IndexOf('\r') >= 0)
            {
                _pending = false;
                if (_queue.Count > 0)
                {
                    _waitingQuiet = true;
                    RestartQuiet();
                }
                return;
            }

            if (data == "\x1b" || data.IndexOf('\x03') >= 0)
            {
                _pending = false;
                if (_autoEnter) _stoppedLeft = _queue.Count;
                CancelQueue();
                return;
            }

            // 矢印などのキー（ESC で始まる並び）は数えない。字・Backspace は、入力欄に何かある印にする。
            var plain = Regex.Replace(data, @"\x1b(\[[0-9;?]*[ -/]*[@-~]|O.|.)", string.Empty);
            if (!plain.Any(c => c >= ' ' || c == '\b')) return;
            _pending = true;
            if (_autoEnter)
            {
                // Claude が続けて送っている最中に利用者が打った: 打った文字が次の行の頭に付いて実行されないよう、残りを止める（2026-12-08 のレビュー）
                _stoppedLeft = _queue.Count;
                CancelQueue();
                ShowStatus("利用者が打ったので、Claude が送る残りの " + _stoppedLeft + " 行を止めた");
            }
        }

        /// <summary>出力を書いた。Enter のあとで次の行を待っているなら、落ち着くまで待ち直す。</summary>
        private void OnOutput()
        {
            _started = true;
            if (_waitingQuiet) RestartQuiet();
        }

        /// <summary>出力が 0.5 秒止まったら次の行を置く。</summary>
        private void RestartQuiet()
        {
            if (_quiet == null)
            {
                _quiet = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _quiet.Tick += delegate
                {
                    _quiet.Stop();
                    if (!_waitingQuiet) return;
                    _waitingQuiet = false;
                    PlaceNextLine();
                };
            }

            _quiet.Stop();
            _quiet.Start();
        }

        private void PlaceNextLine()
        {
            if (_queue.Count == 0)
            {
                ShowStatus();
                return;
            }

            var line = _queue.Dequeue();
            if (_autoEnter)
            {
                // Claude が Enter まで頼んだ: 次の行を Enter 付きで送り、また出力が落ち着くのを待つ
                View.WriteInput(line + "\r");
                if (_queue.Count > 0)
                {
                    _waitingQuiet = true;
                    RestartQuiet();
                }
                else _autoEnter = false;
                ShowStatus(_queue.Count > 0 ? null : "Claude が実行した");
                return;
            }
            if (line.Length > 0 && View.WriteInput(line)) _pending = true;
            ShowStatus();
        }

        private void CancelQueue()
        {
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
                ? (_autoEnter ? "Claude が実行中 残り " + _queue.Count + " 行（Esc でやめる）" : "残り " + _queue.Count + " 行（Enter で次・Esc でやめる）")
                : text ?? string.Empty);
        }

        /// <summary>
        /// Claude の文字を置く（画面のスレッドで。shell-type）。enter が false なら Enter は付けない（押すのは利用者）。
        /// enter が true なら Enter まで送って実行する（2026-12-08。利用者の判断: Claude が Enter を押してよい。何を押してよいかは指示で決める）。
        /// 返すのは「ok」か「error」と、Claude に見せる一言（タブ区切り）。
        /// </summary>
        internal string Type(string text, bool bracketed, bool enter = false)
        {
            var stopped = TakeStoppedNote();
            var answer = TypeCore(text, bracketed, enter);
            if (stopped == null) return answer;
            var tab = answer.IndexOf('\t');
            return tab < 0 ? answer : answer.Substring(0, tab + 1) + stopped + answer.Substring(tab + 1);
        }

        /// <summary>前に続けて送っていた行を止めたことの一言（一度だけ返す）。無ければ null。</summary>
        private string TakeStoppedNote()
        {
            if (_stoppedLeft <= 0) return null;
            var note = "（前に頼まれて続けて送っていた行は、利用者が打った・止めたので、残りの " + _stoppedLeft + " 行を送らずに止めた）";
            _stoppedLeft = 0;
            return note;
        }

        private string TypeCore(string text, bool bracketed, bool enter)
        {
            if (!View.IsRunning)
                return "error\t" + Label + "が開いていない。terminal.ps1 -Open で出してから置き直す。";
            if (_queue.Count > 0)
                return _autoEnter
                    ? "error\t前に頼まれた行をまだ送っている（残り " + _queue.Count + " 行）。終わるまで待つ（利用者は Esc で止められる）。"
                    : "error\t前に置いた行の残りがまだある（" + _queue.Count + " 行）。利用者が Enter で進めるか、Esc でやめるまで待つ。";
            if (_pending)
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
            if (lines.Length == 1 || bracketed)
            {
                // 印を受け付けるなら、印の中の改行は実行にならない（xterm の貼り付けと同じく、改行は CR で送る）。
                // 1行なら印は要らない。タブは補完になるので、印の外では空白にする。
                var data = lines.Length == 1 && !bracketed
                    ? body.Replace("\t", "    ")
                    : "\x1b[200~" + body.Replace("\n", "\r") + "\x1b[201~";
                if (enter)
                {
                    if (!View.WriteInput(data + "\r")) return "error\t" + Label + "に書けなかった。";
                    ShowStatus("Claude が実行した");
                    return "ok\t" + Where + (lines.Length == 1 ? "1 行" : lines.Length + " 行をまとめて") + "置いて Enter を押した（実行した。結果は -Read か、次に話しかけられたときの画面で見る）。";
                }
                if (!View.WriteInput(data)) return "error\t" + Label + "に書けなかった。";
                _pending = true;
                ShowStatus("Claude が置いた（Enter は自分で）");
                return "ok\t" + Where + (lines.Length == 1 ? "1 行" : lines.Length + " 行をまとめて") + "置いた（Enter は押していない。押すのは利用者）。";
            }

            // 印を受け付けない（改行がそのまま実行になる）。1行目だけを置き、残りは利用者の Enter ごとに。
            // Enter まで頼まれたら、1行ずつ Enter を付けて送り、出力が 0.5 秒落ち着くたびに次を送る（RTX はプロンプトが出る前の文字を捨てるため）
            foreach (var line in lines.Skip(1)) _queue.Enqueue(line.Replace("\t", "    "));
            var first = lines[0].Replace("\t", "    ");
            if (enter)
            {
                _autoEnter = true;
                if (!View.WriteInput(first + "\r"))
                {
                    CancelQueue();
                    return "error\t" + Label + "に書けなかった。";
                }
                _waitingQuiet = true;
                RestartQuiet();
                ShowStatus();
                return "ok\t" + Where + lines.Length + " 行を、1行ずつ Enter を付けて送り始めた（出力が落ち着くたびに次の行。利用者は Esc・Ctrl+C で止められる。結果は -Read で見る）。";
            }
            if (first.Length > 0 && !View.WriteInput(first))
            {
                CancelQueue();
                return "error\t" + Label + "に書けなかった。";
            }
            _pending = first.Length > 0;
            ShowStatus();
            return "ok\t" + Where + "1 行目を置いた。中のプログラムが貼り付けの印を受け付けないので、残りの " + (lines.Length - 1)
                   + " 行は、利用者が Enter を押すたびに1行ずつ置く（Esc でやめられる）。";
        }

        /// <summary>Claude に見せる呼び名（「共通ターミナル T1」）。</summary>
        internal string Label
        {
            get { return Name == null ? "共通ターミナル" : "共通ターミナル " + Name; }
        }

        /// <summary>答えの頭に付ける、どこに置いたか（名前付きのときだけ）。</summary>
        private string Where
        {
            get { return Name == null ? string.Empty : Label + " に"; }
        }

        /// <summary>
        /// 画面を読む（パイプのスレッドから呼ぶ。画面のスレッドは空いていること）。
        /// count 行（0 なら覚えている全部）。出していない・読めなければ null。パスワードなどの行は伏せる。
        /// </summary>
        internal ShellScreen ReadScreen(int count, int timeout)
        {
            Task<string> task;
            try
            {
                task = View.Dispatcher.Invoke(new Func<Task<string>>(() =>
                    View.IsRunning ? View.RunScriptAsync("tsuzuriScreen(" + count + ")") : null));
            }
            catch (Exception)
            {
                return null;
            }

            if (task == null) return null;
            try
            {
                if (!task.Wait(timeout)) return null;
                var value = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(task.Result) as Dictionary<string, object>;
                if (value == null) return null;

                var screen = new ShellScreen();
                object item;
                if (value.TryGetValue("lines", out item) && item is object[])
                    screen.Lines.AddRange(((object[])item).Select(line => MaskSecrets(line as string ?? string.Empty)));
                if (value.TryGetValue("selection", out item) && item is string)
                    screen.Selection = string.Join("\n", ((string)item).Replace("\r\n", "\n").Split('\n').Select(MaskSecrets));
                if (value.TryGetValue("bracketed", out item) && item is bool) screen.Bracketed = (bool)item;
                return screen;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// パスワード・事前共有鍵・community などの値を *** に伏せる（ssh-session.ps1 と同じ決まり）。
        /// RTX の show config はパスワードを * で出すが、Linux の設定ファイルなどを cat したときのため。
        /// </summary>
        internal static string MaskSecrets(string line)
        {
            return Regex.Replace(line, @"(?i)\b(password|passwd|pre-shared-key|secret|community|pp auth username|pp auth myname)(\s*[=:]?\s+|\s*[=:]\s*)\S.*$", "$1$2***");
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
                return;
            }

            // 中に ``` があっても囲みが切れないように、Fenced で囲む（2026-11-22）
            text.Append("の画面の最後の ").Append(screen.Lines.Count).Append(" 行（全部は、共通ターミナルの決まりのファイル（基本の指示の「決まりのファイル」）のとおり -Read で）:\n")
                .Append(fenced(string.Join("\n", screen.Lines)));
            if (screen.Selection.Trim().Length > 0)
                text.Append(Label).Append("で選んでいる文字:\n").Append(fenced(screen.Selection));
            if (_stoppedLeft > 0)
                text.Append(Label).Append("で Claude が続けて送っていた行は、利用者が打った・止めたので、残りの ").Append(_stoppedLeft).Append(" 行を送らずに止めた。\n");
            if (_queue.Count > 0)
                text.Append(Label).Append(_autoEnter ? "には、Claude が続けて送っている残りが " : "には、1行ずつ置いている残りが ").Append(_queue.Count).Append(" 行ある。\n");
            else if (_pending)
                text.Append(Label).Append("の入力欄には文字が残っている（Enter を押していない）。\n");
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

            return "ok\t" + path + "（" + (Name == null ? string.Empty : Label + "。") + screen.Lines.Count + " 行。パスワードなどの行は伏せた）";
        }
    }
}
