using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Tsuzuri
{
    /// <summary>
    /// 起動の入口。前提が揃わなければ起動しない（SPEC 2章）。
    /// ここで弾いておけば、中では「アプリが2つ動いている」「設定が読めていない」を考えなくてよい。
    /// </summary>
    public partial class App : Application
    {
        // 生きている間持っておく。手放すと、2つ目の起動を止められない。
        private static Mutex _instance;

        protected override void OnStartup(StartupEventArgs e)
        {
            PerfLog.BootEntered();   // 起動の時間を測る始まり（perfLog のときだけ書く。2026-12-01）
            base.OnStartup(e);

            bool first;
            _instance = new Mutex(true, @"Local\Tsuzuri.SingleInstance", out first);
            // PDF のファイルを渡して起動された（Windows で PDF を Tsuzuri に関連付けて、ダブルクリックした。2026-12-16）
            var pdfs = PdfArguments(e.Args);
            if (!first)
            {
                // もう動いている Tsuzuri に PDF を渡して、こちらは黙って終える。渡すものが無い・渡せなければ、今までどおり知らせる
                if (pdfs.Count == 0 || !SendToRunning(pdfs))
                    MessageBox.Show(pdfs.Count == 0 ? "Tsuzuri はすでに起動しています。" : "Tsuzuri はすでに起動していますが、PDF を渡せませんでした。少し待ってから、もう一度開いてください。",
                        "起動", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            ListenForFiles();

            // 漏れた例外（2026-11-20）。画面のスレッドのものは、記録して知らせ、続ける（前はそのまま落ちた。未保存の分は各画面が別名で残す）。
            // 続けられない（短い間に何度も起きる）ときだけ落とす。裏のスレッドのものは止められないので、記録だけ残す。
            DispatcherUnhandledException += OnUiException;
            AppDomain.CurrentDomain.UnhandledException += (sender, args) => LogCrash("裏のスレッド（終了します）", args.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (sender, args) =>
            {
                LogCrash("待たれなかったタスク", args.Exception);
                args.SetObserved();
            };

            AppSettings settings;
            try
            {
                settings = AppSettings.Load();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // 開けない（ほかのプログラムが使っている・共有フォルダに一時つながらない等）。中身は正しいかもしれないので、退かさずに起動しない（2026-11-26 のレビュー）
                MessageBox.Show(
                    "設定ファイル（app.json）を開けないため、起動しません。少し待ってから起動し直してください。" + Environment.NewLine + Environment.NewLine +
                    AppSettings.StorePath + Environment.NewLine + ex.Message,
                    "起動", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown();
                return;
            }
            catch (Exception ex)
            {
                // 中身が読めない設定は消さずに退かし、初めの状態で始めるかを尋ねる（手で直して \ を書き損じたときに、起動できなくならないように。2026-11-25・26 のレビュー）。
                // 退かす名前には時刻を付ける（前に退かしたファイルを消さない）
                var aside = AppSettings.StorePath + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
                var answer = MessageBox.Show(
                    "設定ファイル（app.json）の中身を読めません。" + Environment.NewLine +
                    "「はい」で、このファイルを " + Path.GetFileName(aside) + " という名前に退かして、初めの状態で起動します（設定は初めに戻ります。退かしたファイルから手で戻せます）。" + Environment.NewLine +
                    "「いいえ」で、起動しません（ファイルを直してから起動してください。パスの \\ は \\\\ と書きます）。" + Environment.NewLine + Environment.NewLine +
                    AppSettings.StorePath + Environment.NewLine + ex.Message,
                    "起動", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    Shutdown();
                    return;
                }
                try
                {
                    SafeFile.Move(AppSettings.StorePath, aside);
                }
                catch (Exception moveError)
                {
                    MessageBox.Show("設定ファイルを退かせませんでした: " + moveError.Message, "起動", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Shutdown();
                    return;
                }
                settings = new AppSettings();
            }

            // 窓を作る前に決める（作ったあとでは効かない窓がある）。
            if (settings.SoftwareRendering) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            Tsuzuri.Views.TerminalView.NoGpu = settings.SoftwareRendering;   // 端末（WebView2 と xterm.js）も GPU を使わない（2026-12-11）

            // 打ってから画面に出るまでの時間を測る（2026-11-04。perfLog が true のときだけ）。
            PerfLog.Enabled = settings.PerfLog;
            if (PerfLog.Enabled) CompositionTarget.Rendering += delegate { PerfLog.Rendered(); };
            PerfLog.BeginBoot();

            // 終えるのは、最後のウィンドウを閉じたとき・「終了」のとき（2026-12-08。組み替えの 1d。エディタの画面が無くても、アプリのウィンドウを出していれば続く）
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            AppCore.Start(settings);
            Tsuzuri.MainWindow.BeginBoot();   // 起動が落ち着く（下ごしらえが済む）まで、操作を受け付けない（2026-12-08。利用者の考え）
            Tsuzuri.MainWindow.GuardWordPressRecovery();   // WordPress の記事の逃げ道は、次の起動で消す一時フォルダに書かせない
            // 終えたときにエディタをしまっていた（アプリのウィンドウだけを出していた）なら、エディタは出さずにそれらを戻す
            if (!Tsuzuri.MainWindow.StartWithoutEditor())
            {
                var window = new Tsuzuri.MainWindow(settings);
                MainWindow = window;
                var showing = PerfLog.Start();
                window.Show();
                PerfLog.BootStep("出す", showing);
                Tsuzuri.MainWindow.RememberEditorShown(true);
            }
            AppCore.RestoreFrames();   // つまみだけの空のウィンドウ
            Tsuzuri.MainWindow.PrewarmApps();   // 手すきの間に、つまみのアプリを裏で作っておく（2026-12-08。利用者の希望）

            // カレンダーの予定の通知を Windows の通知で出す（2026-11-22。カレンダーを開いていなくても、動いている間は出す）
            ScheduleNotifier.Start(() => Tsuzuri.MainWindow.SchedulePathOf(settings), Tsuzuri.MainWindow.ShowCalendarFromNotice);
            Exit += delegate { ScheduleNotifier.Stop(); Tsuzuri.MainWindow.StopTraffic(); NetDrive.CloseAll(); };
            // 前の Tsuzuri が落ちて残した、プロジェクトフォルダのためのドライブの割り当てを外す（裏で。会話を起動する前にも NetDrive が確かめる）
            System.Threading.Tasks.Task.Run(() => NetDrive.CleanLeftovers());
            foreach (var pdf in pdfs) QueuePdf(pdf);
            PerfLog.BootMark("OnStartup終わり");
        }

        // ---- PDF を渡して起動されたとき（2026-12-16。SPEC 25章）。2つ目の起動は、動いている Tsuzuri に場所を渡して終える。
        // 受け口は、この利用者のこのセッションだけのパイプ。受け取るのは、今ある .pdf のファイルの場所だけ（PDF ビューワーで開く。ほかのことはしない）

        private static string OpenPipeName
        {
            get { return "Tsuzuri.Open." + System.Diagnostics.Process.GetCurrentProcess().SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);

        /// <summary>起動の引数のうち、今ある .pdf のファイル（フルパスにして）。</summary>
        private static System.Collections.Generic.List<string> PdfArguments(string[] args)
        {
            var found = new System.Collections.Generic.List<string>();
            foreach (var arg in args ?? new string[0])
            {
                try
                {
                    if (!Tsuzuri.MainWindow.IsPdfFile(arg)) continue;
                    var full = Path.GetFullPath(arg);
                    if (File.Exists(full)) found.Add(full);
                }
                catch (Exception)
                {
                }
            }
            return found;
        }

        /// <summary>動いている Tsuzuri に PDF の場所を渡す。渡せたら true。</summary>
        private static bool SendToRunning(System.Collections.Generic.List<string> paths)
        {
            try
            {
                AllowSetForegroundWindow(-1);   // 動いている Tsuzuri が、PDF ビューワーを前に出せるように
                using (var client = new System.IO.Pipes.NamedPipeClientStream(".", OpenPipeName, System.IO.Pipes.PipeDirection.Out))
                {
                    client.Connect(5000);
                    using (var writer = new StreamWriter(client, new System.Text.UTF8Encoding(false)))
                    {
                        foreach (var path in paths) writer.WriteLine(path);
                        writer.Flush();
                    }
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>2つ目の起動から届く PDF の場所を受ける（裏のスレッドで待つ）。</summary>
        private void ListenForFiles()
        {
            var thread = new Thread(delegate ()
            {
                while (true)
                {
                    try
                    {
                        using (var server = new System.IO.Pipes.NamedPipeServerStream(OpenPipeName, System.IO.Pipes.PipeDirection.In, 1))
                        {
                            server.WaitForConnection();
                            using (var reader = new StreamReader(server, System.Text.Encoding.UTF8))
                            {
                                string line;
                                var count = 0;
                                while ((line = reader.ReadLine()) != null && count++ < 50)
                                    foreach (var pdf in PdfArguments(new[] { line })) QueuePdf(pdf);
                            }
                        }
                    }
                    catch (Exception)
                    {
                        Thread.Sleep(1000);   // 受け口を作れない・途中で切れた。少し待って作り直す
                    }
                }
            }) { IsBackground = true, Name = "Tsuzuri.Open" };
            thread.Start();
        }

        /// <summary>手すきになったら（起動の途中なら、落ち着いてから）、PDF ビューワーで開く。</summary>
        private void QueuePdf(string path)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                try
                {
                    Tsuzuri.MainWindow.OpenPdf(path);
                }
                catch (Exception ex)
                {
                    LogCrash("PDF を開く（起動の引数）", ex);
                }
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        /// <summary>画面のスレッドで漏れた例外の時刻（短い間に何度も起きたら、続けずに落とす）。</summary>
        private static readonly List<DateTime> _uiErrors = new List<DateTime>();
        private static bool _showingError;

        private void OnUiException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            LogCrash("画面のスレッド", e.Exception);

            var now = DateTime.Now;
            _uiErrors.RemoveAll(time => now - time > TimeSpan.FromSeconds(30));
            _uiErrors.Add(now);
            if (_uiErrors.Count > 3) return;   // 続けても同じことが起きる。落とす（未保存の分は別名で残してある）

            e.Handled = true;
            if (_showingError) return;
            _showingError = true;
            try
            {
                MessageBox.Show(
                    "思わぬエラーが起きました。未保存の編集は、念のため別名（.recovered-）でも残しました。" + Environment.NewLine +
                    "このまま使えますが、保存して開き直すのを勧めます。" + Environment.NewLine + Environment.NewLine +
                    e.Exception.GetType().Name + ": " + e.Exception.Message + Environment.NewLine + Environment.NewLine +
                    "記録: " + CrashLogPath,
                    "Tsuzuri", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _showingError = false;
            }
        }

        /// <summary>漏れた例外の記録（app.json の隣の crash.log。1MB を越えたら作り直す）。</summary>
        private static string CrashLogPath
        {
            get { return Path.Combine(Path.GetDirectoryName(AppSettings.StorePath) ?? ".", "crash.log"); }
        }

        private static void LogCrash(string where, Exception ex)
        {
            try
            {
                var path = CrashLogPath;
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024) SafeFile.Delete(path);
                var text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + where + Environment.NewLine
                           + (ex == null ? "（例外の中身なし）" : ex.ToString()) + Environment.NewLine + Environment.NewLine;
                // exe の隣（同期のフォルダの中）なので、同期のアプリが握っていたら待ってやり直す
                SafeFile.Retry(() => File.AppendAllText(path, text, new UTF8Encoding(false)));
            }
            catch (Exception)
            {
                // 記録できなくても、元の異常を覆わない
            }
        }
    }
}
