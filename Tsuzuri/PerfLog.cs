using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Windows.Threading;
using System.IO;
using System.Text;

namespace Tsuzuri
{
    /// <summary>
    /// 打ってから画面に出るまでの時間を測って書き出す（2026-11-04。app.json の perfLog が true のときだけ）。
    /// 日本語の確定から画面に出るまでが、大きな文書ほど遅い原因を探すためのもの。exe の隣の perf.log に追記する。
    /// 1回の入力（確定）ごとに、文字が届いてから、文書の書き換え・行の組み立て・描画までの経過を1行にまとめる。
    /// ページを移るとき・画面のタブを切り替えるときの段ごとの時間も、別の行に書く（下の BeginSteps から）。
    /// </summary>
    public static class PerfLog
    {
        public static bool Enabled;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly StringBuilder Line = new StringBuilder();
        private static double _start = -1;
        private static int _gen0, _gen1, _gen2;

        private static string FilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "perf.log"); }
        }

        private static double Now
        {
            get { return Clock.Elapsed.TotalMilliseconds; }
        }

        /// <summary>入力の始まり（文字が届いた）。続けて届いた文字は、同じ入力にまとめる。</summary>
        public static void Input(string text, int lineCount)
        {
            if (!Enabled) return;

            if (_start < 0)
            {
                _start = Now;
                _gen0 = GC.CollectionCount(0);
                _gen1 = GC.CollectionCount(1);
                _gen2 = GC.CollectionCount(2);
                Line.Clear();
                Line.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(" 行数=").Append(lineCount).Append(" |");
            }

            Line.Append(" 文字'").Append(text).Append("'@").Append(Elapsed());
        }

        /// <summary>途中の印（かかった時間つき）。</summary>
        public static void Mark(string name, double milliseconds)
        {
            if (!Enabled || _start < 0) return;
            Line.Append(' ').Append(name).Append('=').Append(milliseconds.ToString("0.0")).Append("ms@").Append(Elapsed());
        }

        /// <summary>途中の印（時刻だけ）。</summary>
        public static void Mark(string name)
        {
            if (!Enabled || _start < 0) return;
            Line.Append(' ').Append(name).Append('@').Append(Elapsed());
        }

        /// <summary>描画の直前（CompositionTarget.Rendering）。入力があれば、ここまでを1行にして書き出す。</summary>
        public static void Rendered()
        {
            if (!Enabled || _start < 0) return;

            Line.Append(" 描画@").Append(Elapsed())
                .Append(" GC=").Append(GC.CollectionCount(0) - _gen0).Append('/').Append(GC.CollectionCount(1) - _gen1).Append('/').Append(GC.CollectionCount(2) - _gen2);
            _start = -1;

            try
            {
                File.AppendAllText(FilePath, Line.ToString() + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 書けなくても動作は止めない。
            }
        }

        // ---------------------------------------------------------------
        // ページを移るとき（MainWindow.Stack.cs）と、画面のタブを切り替えるとき（MainWindow.Windows.cs）の時間（2026-11-05）。
        // 2万行の本体からサブページへ行って戻るのが遅い原因を探すために入れ、タブの切り替えにも使うようにした。
        // 打鍵の行とは別に1行にまとめる。移り始めから、組み直し・アウトライン・配置・描画・落ち着くまでの経過を書く。
        // 行の頭の印は、どちらでも「[ページ移動]」のまま。どちらかは続くラベル（「開く」「戻る」か「タブ」）で見分ける。
        // ---------------------------------------------------------------

        private static readonly StringBuilder StepLine = new StringBuilder();
        private static double _stepStart = -1;
        private static int _stepGen0, _stepGen1, _stepGen2;

        public static bool Stepping
        {
            get { return Enabled && _stepStart >= 0; }
        }

        /// <summary>ページを移り始めた・画面のタブを切り替え始めた。label はその中身（「開く p3」「タブ 2 …」など）。</summary>
        public static void BeginSteps(string label)
        {
            if (!Enabled) return;

            _stepStart = Now;
            _stepGen0 = GC.CollectionCount(0);
            _stepGen1 = GC.CollectionCount(1);
            _stepGen2 = GC.CollectionCount(2);
            StepLine.Clear();
            StepLine.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(" [ページ移動] ").Append(label).Append(" |");
            WatchOperations();
        }

        // ---------------------------------------------------------------
        // 移っている間に、画面のスレッドで重かった処理（2026-11-30）。タブの切り替えで、入れ替えは数十 ms なのに「落ち着き」まで 0.3〜1 秒かかることがあり、
        // その間に何が動いているかが分からなかった。Dispatcher の処理ごとに時間を測り、15ms 以上かかったものを名前ごとにまとめて行の終わりに書く。
        // 名前は処理の関数（Dispatcher の中の _method。取れなければ「?」）。配置と描画は MediaContext の処理として出る。
        // ---------------------------------------------------------------

        private const double HeavyMilliseconds = 15;
        private static readonly FieldInfo OperationMethod = typeof(DispatcherOperation).GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly Dictionary<DispatcherOperation, double> Running = new Dictionary<DispatcherOperation, double>();
        private static readonly Dictionary<string, double[]> Heavy = new Dictionary<string, double[]>();
        private static Dispatcher _watched;

        private static void WatchOperations()
        {
            StopWatchingOperations();
            Running.Clear();
            Heavy.Clear();
            _watched = Dispatcher.FromThread(System.Threading.Thread.CurrentThread);
            if (_watched == null) return;
            _watched.Hooks.OperationStarted += OperationStarted;
            _watched.Hooks.OperationCompleted += OperationEnded;
            _watched.Hooks.OperationAborted += OperationEnded;
        }

        private static void StopWatchingOperations()
        {
            if (_watched == null) return;
            _watched.Hooks.OperationStarted -= OperationStarted;
            _watched.Hooks.OperationCompleted -= OperationEnded;
            _watched.Hooks.OperationAborted -= OperationEnded;
            _watched = null;
        }

        private static void OperationStarted(object sender, DispatcherHookEventArgs e)
        {
            if (e.Operation != null) Running[e.Operation] = Now;
        }

        private static void OperationEnded(object sender, DispatcherHookEventArgs e)
        {
            double started;
            if (e.Operation == null || !Running.TryGetValue(e.Operation, out started)) return;
            Running.Remove(e.Operation);
            var took = Now - started;
            if (took < HeavyMilliseconds) return;
            var name = OperationName(e.Operation);
            double[] total;
            if (!Heavy.TryGetValue(name, out total)) Heavy[name] = total = new double[2];
            total[0] += took;
            total[1] += 1;
        }

        private static string OperationName(DispatcherOperation operation)
        {
            try
            {
                var method = OperationMethod != null ? OperationMethod.GetValue(operation) as Delegate : null;
                if (method == null || method.Method == null) return "?";
                var type = method.Method.DeclaringType;
                // 名前の無い関数（delegate { }）は、作った側の型の名前が入る（MainWindow+<>c__DisplayClass… など）。外側の型と関数の名前にする
                while (type != null && type.DeclaringType != null && type.Name.StartsWith("<", StringComparison.Ordinal)) type = type.DeclaringType;
                return (type != null ? type.Name : "?") + "." + method.Method.Name + "(" + operation.Priority + ")";
            }
            catch (Exception)
            {
                return "?";
            }
        }

        /// <summary>1つの段にかかった時間（started は Start() の値）。</summary>
        public static void Step(string name, double started)
        {
            if (!Stepping) return;
            StepLine.Append(' ').Append(name).Append('=').Append((Now - started).ToString("0.0")).Append("ms");
        }

        /// <summary>途中の印（移り始めからの経過）。</summary>
        public static void StepMark(string name)
        {
            if (!Stepping) return;
            StepLine.Append(' ').Append(name).Append('@').Append((Now - _stepStart).ToString("0.0"));
        }

        /// <summary>補足（数など）。</summary>
        public static void StepNote(string name, object value)
        {
            if (!Stepping) return;
            StepLine.Append(' ').Append(name).Append('=').Append(value);
        }

        /// <summary>書き出して終わる。</summary>
        public static void EndSteps()
        {
            if (!Stepping) return;

            StopWatchingOperations();
            if (Heavy.Count > 0)
            {
                StepLine.Append(" 重い処理:");
                foreach (var pair in Heavy.OrderByDescending(each => each.Value[0]).Take(8))
                    StepLine.Append(' ').Append(pair.Key).Append('=').Append(pair.Value[0].ToString("0")).Append("ms×").Append(pair.Value[1]);
            }

            StepLine.Append(" 計=").Append((Now - _stepStart).ToString("0.0")).Append("ms")
                .Append(" GC=").Append(GC.CollectionCount(0) - _stepGen0).Append('/').Append(GC.CollectionCount(1) - _stepGen1).Append('/').Append(GC.CollectionCount(2) - _stepGen2);
            _stepStart = -1;

            try
            {
                File.AppendAllText(FilePath, StepLine.ToString() + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 書けなくても動作は止めない。
            }
        }

        // ---------------------------------------------------------------
        // 起動にかかる時間（2026-12-01。利用者: 起動が遅い。スプラッシュを出すか、速くするかを決める前に、どこに時間がかかっているかを測る）。
        // 1回の起動を「[起動]」の1行にまとめる。数はどれも App.OnStartup に入ってからの経過（ms）で、「入口まで」だけはプロセスが始まってから
        // OnStartup に入るまで（.NET と WPF を読み込み、機械語にする時間）。画面の数の段は「画面N:」を頭に付ける（N は画面の番号。1 が最初の画面）。
        // 起動のあいだに画面のスレッドで 15ms 以上かかった処理も、名前ごとにまとめて行の終わりに書く（タブの切り替えの行と同じ見方）。
        // 終わりは、最初の画面の Loaded のあと、画面のスレッドが2度手すきになったとき（ほかの画面の作り直しのあと）。
        // ---------------------------------------------------------------

        private static readonly StringBuilder BootLine = new StringBuilder();
        private static double _bootEntered = -1;
        private static bool _booting;
        private static readonly Dictionary<DispatcherOperation, double> BootRunning = new Dictionary<DispatcherOperation, double>();
        private static readonly Dictionary<string, double[]> BootHeavy = new Dictionary<string, double[]>();
        private static Dispatcher _bootWatched;

        /// <summary>App.OnStartup の頭で呼ぶ（app.json を読む前なので、perfLog に関わらず時刻だけ取る）。</summary>
        public static void BootEntered()
        {
            _bootEntered = Now;
        }

        /// <summary>perfLog を読んだあとで呼ぶ。ここまで（設定を読む）を書き、画面のスレッドの重い処理を見始める。</summary>
        public static void BeginBoot()
        {
            if (!Enabled || _bootEntered < 0) return;

            _booting = true;
            BootLine.Clear();
            BootLine.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(" [起動] |");
            try
            {
                var sinceProcess = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                BootLine.Append(" 入口まで=").Append((sinceProcess - (Now - _bootEntered)).ToString("0")).Append("ms");
            }
            catch (Exception)
            {
                // プロセスの開始の時刻が取れなくても、ほかは測る
            }
            BootLine.Append(" 設定=").Append((Now - _bootEntered).ToString("0.0")).Append("ms");

            BootRunning.Clear();
            BootHeavy.Clear();
            _bootWatched = Dispatcher.FromThread(System.Threading.Thread.CurrentThread);
            if (_bootWatched == null) return;
            _bootWatched.Hooks.OperationStarted += BootOperationStarted;
            _bootWatched.Hooks.OperationCompleted += BootOperationEnded;
            _bootWatched.Hooks.OperationAborted += BootOperationEnded;
        }

        public static bool Booting
        {
            get { return Enabled && _booting; }
        }

        /// <summary>途中の印（OnStartup に入ってからの経過）。</summary>
        public static void BootMark(string name)
        {
            if (!Booting) return;
            BootLine.Append(' ').Append(name).Append('@').Append((Now - _bootEntered).ToString("0"));
        }

        /// <summary>1つの段にかかった時間（started は Start() の値）。</summary>
        public static void BootStep(string name, double started)
        {
            if (!Booting) return;
            BootLine.Append(' ').Append(name).Append('=').Append((Now - started).ToString("0.0")).Append("ms");
        }

        /// <summary>補足（数など）。</summary>
        public static void BootNote(string name, object value)
        {
            if (!Booting) return;
            BootLine.Append(' ').Append(name).Append('=').Append(value);
        }

        /// <summary>画面のスレッドが2度手すきになったら書き出して終わる（最初の画面の Loaded から呼ぶ）。</summary>
        public static void EndBootWhenIdle(Dispatcher dispatcher)
        {
            if (!Booting) return;
            dispatcher.BeginInvoke(new Action(delegate
            {
                // 1度目の手すきのあとに、ほかの画面を前に出す処理が同じ手すきの順で並んでいるので、もう1度待つ
                dispatcher.BeginInvoke(new Action(EndBoot), DispatcherPriority.ApplicationIdle);
            }), DispatcherPriority.ApplicationIdle);
        }

        private static void EndBoot()
        {
            if (!Booting) return;

            _booting = false;
            if (_bootWatched != null)
            {
                _bootWatched.Hooks.OperationStarted -= BootOperationStarted;
                _bootWatched.Hooks.OperationCompleted -= BootOperationEnded;
                _bootWatched.Hooks.OperationAborted -= BootOperationEnded;
                _bootWatched = null;
            }
            if (BootHeavy.Count > 0)
            {
                BootLine.Append(" 重い処理:");
                foreach (var pair in BootHeavy.OrderByDescending(each => each.Value[0]).Take(10))
                    BootLine.Append(' ').Append(pair.Key).Append('=').Append(pair.Value[0].ToString("0")).Append("ms×").Append(pair.Value[1]);
            }
            BootLine.Append(" 計=").Append((Now - _bootEntered).ToString("0")).Append("ms")
                .Append(" GC=").Append(GC.CollectionCount(0)).Append('/').Append(GC.CollectionCount(1)).Append('/').Append(GC.CollectionCount(2));

            try
            {
                File.AppendAllText(FilePath, BootLine.ToString() + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 書けなくても動作は止めない。
            }
        }

        private static void BootOperationStarted(object sender, DispatcherHookEventArgs e)
        {
            if (e.Operation != null) BootRunning[e.Operation] = Now;
        }

        private static void BootOperationEnded(object sender, DispatcherHookEventArgs e)
        {
            double started;
            if (e.Operation == null || !BootRunning.TryGetValue(e.Operation, out started)) return;
            BootRunning.Remove(e.Operation);
            var took = Now - started;
            if (took < HeavyMilliseconds) return;
            var name = OperationName(e.Operation);
            double[] total;
            if (!BootHeavy.TryGetValue(name, out total)) BootHeavy[name] = total = new double[2];
            total[0] += took;
            total[1] += 1;
        }

        /// <summary>
        /// 1行をそのまま書く（2026-12-08。つまみの切り替え・起動のあとの下ごしらえ。ページの移動の行（BeginSteps）と重なっても混ざらないよう、別に書く）。
        /// </summary>
        public static void Write(string text)
        {
            if (!Enabled) return;
            try
            {
                File.AppendAllText(FilePath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 書けなくても動作は止めない。
            }
        }

        /// <summary>今の時計（ミリ秒）。かかった時間を測るときの始まりに使う。</summary>
        public static double Start()
        {
            return Enabled ? Now : 0;
        }

        public static double Since(double start)
        {
            return Now - start;
        }

        private static string Elapsed()
        {
            return (Now - _start).ToString("0.0");
        }
    }
}
