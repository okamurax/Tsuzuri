using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Tsuzuri
{
    // MainWindow の一部: AI の欄の共通ターミナル（SPEC 19章。2026-11-08）。
    //
    // 上の段の claude と別に、利用者と Claude が一緒に使う PowerShell を下の段に出す（画面に1つ）。中身（文字を置く・画面を読む・書き出す）は SharedTerminal（2026-12-08 に切り出した）。
    // 頼みは今の状態と同じパイプで来る（AiHost.Serve の shell-type・shell-dump・shell-open）。
    // セッションの切り替えのウィンドウの会話は、そのウィンドウの右に並ぶ共通ターミナル（T1・T2…。MainWindow.SessionShells.cs）を使う（2026-12-08。組み替えの 2）。
    public partial class MainWindow
    {
        /// <summary>共通ターミナル。開くまでと閉じたあとは null。</summary>
        private SharedTerminal _aiShell;

        /// <summary>下の段を出しているか（隠しても中の PowerShell は動いたまま）。</summary>
        private bool _aiShellShown;

        /// <summary>タブの段の、共通ターミナルを出し入れするボタン。</summary>
        private Button _aiShellButton;

        /// <summary>毎回の今の状態に入れる行数。</summary>
        private const int AiShellTailLines = SharedTerminal.TailLines;

        /// <summary>タブの段の右に置くボタン。共通ターミナルを出す・隠す。</summary>
        private Button AiShellButton()
        {
            if (_aiShellButton != null) return _aiShellButton;

            // 印は「＋＋」（2026-11-08）。会話を足す「＋」と同じアイコンのフォントの記号を2つ並べる。
            // 前はコマンドプロンプトの記号（潰れて読めなかった）、次は「共通ターミナル」の文字（幅を取りすぎた）。名前はツールチップに出す。
            _aiShellButton = new Button
            {
                Content = "\uE710\uE710",
                ToolTip = "共通ターミナルを、この欄の下に出す・隠す（利用者と Claude が一緒に使う。Claude が文字を置く。Enter は自分で押すか、確かめたうえで Claude が押す）",
                FontFamily = IconFont,
                FontSize = 11,
                Height = 26,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(4, 0, 0, 0),
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var style = Application.Current != null ? Application.Current.Resources["ToolButton"] as Style : null;
            if (style != null) _aiShellButton.Style = style;
            _aiShellButton.Click += delegate { ToggleAiShell(); };
            return _aiShellButton;
        }

        private void ToggleAiShell()
        {
            if (_aiShell != null && _aiShellShown)
            {
                _aiShellShown = false;
                ApplyAiShellRows();
                if (_aiTab != null) FocusAiTerminal(_aiTab);
                return;
            }

            if (_aiShell == null) CreateAiShell();
            _aiShellShown = true;
            ApplyAiShellRows();
            FocusAiShell();
        }

        /// <summary>
        /// Claude が共通ターミナルを出す（2026-11-21。terminal.ps1 -Open。パイプのスレッドから呼ぶ）。キーボードは取らない（利用者が会話のタブで打っていることがある）。
        /// 中の PowerShell が動き出すまで 15 秒まで待つ。
        /// </summary>
        private string OpenAiShellForClaude()
        {
            var already = false;
            SharedTerminal shell = null;
            try
            {
                Dispatcher.Invoke(new Action(delegate
                {
                    already = _aiShell != null && _aiShellShown && _aiShell.IsRunning;
                    if (_aiShell == null) CreateAiShell();
                    if (!_aiShellShown)
                    {
                        _aiShellShown = true;
                        ApplyAiShellRows();
                    }
                    shell = _aiShell;
                }));
            }
            catch (Exception ex)
            {
                return "error\t共通ターミナルを出せなかった: " + ex.Message;
            }
            if (already) return "ok\t共通ターミナルはもう出ていた。";
            return WaitShellRunning(shell, "共通ターミナルを出した");
        }

        /// <summary>出した共通ターミナルの PowerShell が動き出すまで 15 秒まで待つ（パイプのスレッドから）。返すのは「ok」か「error」と一言。</summary>
        private static string WaitShellRunning(SharedTerminal shell, string done)
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < until)
            {
                bool running;
                try
                {
                    running = AppDispatcher.Invoke(new Func<bool>(() => shell != null && shell.IsRunning));
                }
                catch (Exception)
                {
                    running = false;
                }
                if (running) return "ok\t" + done + "（PowerShell が動いている）。";
                System.Threading.Thread.Sleep(200);
            }
            return "error\t" + done + "が、15 秒たっても PowerShell が動き出さない。利用者に伝える。";
        }

        private void CreateAiShell()
        {
            _aiShell = new SharedTerminal(null,
                () => HasDocument && WordPressLinkOf(Active) == null
                    ? Path.GetDirectoryName(Active.FilePath)
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            _aiShell.StatusChanged += text => AiShellStatus.Text = text;
            _aiShell.View.FocusRequested += delegate { if (_aiShellShown) FocusAiShell(); };
            AiShellHost.Children.Add(_aiShell.View);
        }

        private void AiShellClose_Click(object sender, RoutedEventArgs e)
        {
            CloseAiShell();
            if (_aiTab != null && AiPane.Visibility == Visibility.Visible) FocusAiTerminal(_aiTab);
        }

        /// <summary>共通ターミナルを閉じる。中の PowerShell も終わる。エディタを閉じるときも。</summary>
        private void CloseAiShell()
        {
            if (_aiShell == null) return;

            _aiShell.Dispose();
            AiShellHost.Children.Remove(_aiShell.View);
            _aiShell = null;
            _aiShellShown = false;
            AiShellStatus.Text = string.Empty;
            ApplyAiShellRows();
        }

        /// <summary>上下の段の高さと、ボタンの色を合わせる。</summary>
        private void ApplyAiShellRows()
        {
            var shown = _aiShell != null && _aiShellShown;
            var split = _settings.AiShellSplit;
            AiUpperRow.Height = new GridLength(shown ? split : 1, GridUnitType.Star);
            AiShellSplitterRow.Height = new GridLength(shown ? 4 : 0);
            AiShellRow.Height = shown ? new GridLength(1 - split, GridUnitType.Star) : new GridLength(0);
            AiShellSplitter.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            AiShellPane.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (_aiShellButton != null) _aiShellButton.Foreground = (Brush)FindResource(shown ? "AccentText" : "TextMuted");
        }

        /// <summary>上下の仕切りを動かしたら、上の段の割合を覚える。</summary>
        private void AiShellSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            if (e.VerticalChange == 0) return;

            var total = AiUpperRow.ActualHeight + AiShellRow.ActualHeight;
            if (total < 1) return;

            _settings.AiShellSplit = Math.Max(0.15, Math.Min(0.85, AiUpperRow.ActualHeight / total));
            _settings.Save();
            ApplyAiShellRows();
        }

        /// <summary>共通ターミナルにキーボードを渡す。上の段と同じく、受け皿を経てから（日本語の変換の位置がずれないように）。</summary>
        private void FocusAiShell()
        {
            if (_aiShell == null) return;

            Keyboard.Focus(AiFocusSink());
            var shell = _aiShell;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (ReferenceEquals(_aiShell, shell) && _aiShellShown && AiPane.Visibility == Visibility.Visible) shell.View.FocusTerminal();
            }), DispatcherPriority.Background);
        }

        /// <summary>Claude の文字を置く（画面のスレッドで。AiHost.Serve の shell-type）。</summary>
        private string TypeIntoAiShell(string text, bool bracketed, bool enter)
        {
            if (_aiShell == null)
                return "error\t共通ターミナルが開いていない。terminal.ps1 -Open で出してから置き直す。";
            return _aiShell.Type(text, bracketed, enter);
        }

        /// <summary>共通ターミナルの画面を読む（パイプのスレッドから呼ぶ）。出していない・読めなければ null。</summary>
        private SharedTerminal.ShellScreen ReadAiShellScreen(int count, int timeout)
        {
            SharedTerminal shell;
            try
            {
                shell = Dispatcher.Invoke(new Func<SharedTerminal>(() => _aiShell));
            }
            catch (Exception)
            {
                return null;
            }
            return shell != null ? shell.ReadScreen(count, timeout) : null;
        }

        /// <summary>話しかけられたときに、共通ターミナルの画面を読んで覚える（パイプのスレッドから。今の状態に書く）。</summary>
        private void CaptureAiShellScreen()
        {
            SharedTerminal shell;
            try
            {
                shell = Dispatcher.Invoke(new Func<SharedTerminal>(() => _aiShell));
            }
            catch (Exception)
            {
                return;
            }
            if (shell != null) shell.Screen = shell.ReadScreen(AiShellTailLines, 2000);
        }

        /// <summary>今の状態に足す、共通ターミナルの段（画面のスレッドで）。開いていなければ何も足さない。</summary>
        private void AppendAiShellContext(StringBuilder text)
        {
            if (_aiShell == null) return;
            _aiShell.AppendContext(text, _aiShellShown ? null : "今は隠している", Fenced);
        }

        /// <summary>全部を書き出すファイル。画面ごと。エディタを閉じるときに消す。</summary>
        private string AiShellDumpPath
        {
            get { return Path.Combine(AiFolder, "terminal-" + WindowKey + ".txt"); }
        }

        /// <summary>覚えている全部をファイルに書き出す（パイプのスレッドから）。返すのは「ok→パス」か「error→一言」。</summary>
        private string DumpAiShell()
        {
            SharedTerminal shell;
            try
            {
                shell = Dispatcher.Invoke(new Func<SharedTerminal>(() => _aiShell));
            }
            catch (Exception)
            {
                shell = null;
            }
            if (shell == null) return "error\t共通ターミナルが開いていないか、読めなかった。";
            return shell.Dump(AiShellDumpPath);
        }
    }
}
