using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Editing;
using Tsuzuri.Export;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: ランチャーとファイラー（2026-12-04 から独立したウィンドウ）と、ページが消えたときの書き出し。
    // MainWindow.xaml.cs が大きくなりすぎたので、受け持ちごとにファイルを分けた（2026-10-14。中身は変えていない）。
    public partial class MainWindow
    {
        // ---------------------------------------------------------------
        // ランチャーとファイラー（SPEC 4章・9章）
        //
        // 起動の起点。ランチャーはファイル・フォルダ・ショートカット・バッチを固定のマス目に登録する。ファイラーと2つで1つの画面にする（2026-10-14）。
        // 2026-12-04 から、独立したウィンドウ（Views/AppWindow。アプリに1つ）で出す（利用者の判断: つまみで出すものは、押すと最初から独立したウィンドウで開く。
        // エディタの画面とは結びつけない）。どの画面のつまみ・Alt+L から出しても同じウィンドウで、出していれば前に出す。× で隠す（捨てずに残し、次はそのまま見せる）。
        // ランチャー・ファイラーで開いた文書は、前に出ている画面で開き、その画面を前に出す（ランチャーのウィンドウは閉じない）。
        // カレンダー・メーラー・COM のエクスプローラ・図エディタとは関わらない（前は本文の場所に重ね、どれか1つだけだった）。
        // 経緯: 本文の右側に滑らせて重ねていた → 独立した最前面のウィンドウ（2026-10-28）→ 上半分（2026-10-31）→ 本文の場所いっぱい（2026-11-20）→ 今の形。
        // ---------------------------------------------------------------

        /// <summary>ランチャーとファイラーのウィンドウ（初めて出すときに作る。アプリに1つ）。</summary>
        private static AppWindow _launcherWindow;

        /// <summary>
        /// 一度作ったランチャー（2026-11-30。利用者の考え: 開くのを速く）。ウィンドウを隠しても捨てずに残す。
        /// 登録がほかの所で変わっていたら、出すときにマスを作り直す（LauncherView.RefreshIfChanged）。
        /// </summary>
        private static LauncherView _launcherKept;

        /// <summary>
        /// ランチャーの右のファイラー（SPEC 9章）。ランチャーのウィンドウと一緒に1度だけ作り、隠しても持ったまま。まだ作っていなければ null。
        /// 最後に見たフォルダは、移るたびに app.json（FilerFolder）に覚える（2026-11-05）。
        /// </summary>
        private static FilerView _filer;

        private static Button _filerUseFolder;

        /// <summary>ランチャーのウィンドウを出しているか（しまっていても出しているうち）。</summary>
        private static bool LauncherShown
        {
            get { return _launcherWindow != null && _launcherWindow.IsVisible; }
        }

        /// <summary>
        /// 左端の帯の下のつまみの「ランチャー」・Alt+L。ランチャーとファイラーのウィンドウを出す（出していれば前に出す。閉じるのはウィンドウの × か光っているつまみ）。
        /// エディタは閉じない・動かさない。
        /// </summary>
        private void ToggleLauncher()
        {
            if (AppCore.HideIfShown(_launcherWindow)) return;
            ShowLauncherWindow(true);
        }

        /// <summary>ランチャーのウィンドウを出す。activate が false なら前に出さない（起動したときに戻す）。</summary>
        private static void ShowLauncherWindow(bool activate)
        {
            var created = _launcherWindow == null;
            if (created) MeasureSideTab("ランチャー（作る）");
            EnsureLauncherWindow();
            if (!created) _launcherKept.RefreshIfChanged();
            PaintFilerUseFolder();
            AppCore.ShowAppWindow(_launcherWindow, activate);
        }

        /// <summary>ランチャーとファイラーのウィンドウを作る（初めて出すとき）。開く・作る・名前を変えるなどは、そのとき前に出ている画面に頼む。</summary>
        private static void EnsureLauncherWindow()
        {
            if (_launcherWindow != null) return;
            var settings = AppCore.Settings;
            Action<string> status = message => { if (_launcherWindow != null) _launcherWindow.Status(message); };

            _filer = new FilerView(status,
                path =>
                {
                    // スクリプトはエディタを出さずに動かす（2026-12-08。エディタをしまっていても出てこないように）
                    if (FilerView.IsScript(path)) RunScript(path, status);
                    else WithEditor(front => front.OpenInApp(path));
                },
                path =>
                {
                    // エディタを出していれば、その画面で作って開く。しまっている・無いときは、出して（作って）から作り、開いた文書を見せる
                    // （2026-12-08 のレビュー。前は、しまったエディタの中で見えないまま開き、未保存の文書を尋ねる画面も見えない窓から出た）
                    var front = FrontWindow();
                    if (front != null) return front.CreateFromFiler(path);
                    WithEditor(made =>
                    {
                        if (made.CreateFromFiler(path)) made.BringEditorForward();
                        else status("作れませんでした（エディタの下の段の知らせを見てください）: " + Path.GetFileName(path));
                        if (_filer != null) _filer.ReloadIfChanged();
                    });
                    return true;
                },
                IsInUse,
                OnFilerRenamed);
            // 前回最後に見ていたフォルダから。無ければ見ているページのフォルダ、それも無ければドキュメント。
            var folder = settings.FilerFolder;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) folder = Editor() != null ? Editor().CurrentFolder() : null;
            if (string.IsNullOrEmpty(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _filer.Navigate(folder);
            // 移ったらすぐ覚える（2026-11-05）。アプリで1つ。
            _filer.FolderChanged += moved =>
            {
                if (string.Equals(moved, settings.FilerFolder, StringComparison.OrdinalIgnoreCase)) return;
                settings.FilerFolder = moved;
                settings.Save();
            };

            _launcherKept = new LauncherView(settings,
                path =>
                {
                    // 文書（.md・.txt）だけエディタで開く。フォルダ・スクリプト・exe などはエディタを出さずに扱う
                    // （2026-12-08。利用者の指摘: エディタをしまっていると、フォルダを押しただけでエディタが別のウィンドウに出てきた）
                    if (Directory.Exists(path))
                    {
                        _filer.Navigate(path);
                        status("ファイラーで開きました: " + path);
                    }
                    else if (IsEditorFile(path)) WithEditor(front => front.OpenFromLauncher(path));
                    else if (FilerView.IsScript(path)) RunScript(path, status);
                    else Launch(path, status);
                },
                status,
                moved =>
                {
                    _filer.Navigate(moved);
                    status("ファイラーで開きました: " + moved);
                });

            // 左がランチャー、右がファイラー（その上に、AI の会話のプロジェクトフォルダを渡す段）
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            var filerColumn = new ColumnDefinition { Width = new GridLength(settings.FilerWidth), MinWidth = 180 };
            grid.ColumnDefinitions.Add(filerColumn);
            grid.Children.Add(_launcherKept);
            var splitter = new GridSplitter { Width = 4, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            Grid.SetColumn(splitter, 1);
            splitter.DragCompleted += delegate
            {
                if (filerColumn.ActualWidth < 180) return;
                settings.FilerWidth = Math.Floor(filerColumn.ActualWidth);
                settings.Save();
            };
            grid.Children.Add(splitter);

            var right = new DockPanel();
            Grid.SetColumn(right, 2);
            _filerUseFolder = new Button
            {
                Content = "このフォルダをプロジェクトフォルダにする",
                Margin = new Thickness(8, 0, 8, 0),
                Padding = new Thickness(8, 1, 8, 1),
                FontSize = 12,
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var toolButton = Application.Current.TryFindResource("ToolButton") as Style;
            if (toolButton != null) _filerUseFolder.Style = toolButton;
            _filerUseFolder.Click += delegate { UseFilerFolderForAi(); };
            var head = new Border { Height = 32, BorderBrush = (Brush)Application.Current.FindResource("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Child = _filerUseFolder };
            DockPanel.SetDock(head, Dock.Top);
            right.Children.Add(head);
            right.Children.Add(_filer);
            grid.Children.Add(right);

            _launcherWindow = AppCore.CreateAppWindow("ランチャー — Tsuzuri", grid, "launcher");
            // 前に出たら: どの画面の会話に渡すかを出し直し、Claude が変えたかもしれないファイラーの一覧を確かめる
            _launcherWindow.Activated += delegate
            {
                PaintFilerUseFolder();
                if (_filer != null) _filer.ReloadIfChanged();
            };
        }

        /// <summary>アプリを終えるとき（最後の画面を閉じたとき。CloseAppWindows から）。ファイラーを止める（ウィンドウは CloseAppWindows が閉じる）。</summary>
        private static void CloseLauncherWindow()
        {
            if (_filer != null) _filer.Stop();
            if (_launcherKept != null) _launcherKept.Close();
            _launcherWindow = null;
        }

        /// <summary>
        /// ファイラーの上の「このフォルダをプロジェクトフォルダにする」（2026-11-24。AI の会話のプロジェクトフォルダはここから渡す）。
        /// ファイラーで今見ているフォルダを、最後に使った会話（セッションの切り替えで出した会話。2026-12-07）のプロジェクトフォルダにする。
        /// </summary>
        private static void UseFilerFolderForAi()
        {
            var tab = ProjectTargetTab();
            var folder = _filer != null ? _filer.Folder : null;
            Action<string> status = message => { if (_launcherWindow != null) _launcherWindow.Status(message); };
            if (tab == null)
            {
                status("AI の会話がありません（セッションの切り替えのウィンドウで会話を始めてから）");
                return;
            }
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                status("フォルダが見つかりません");
                return;
            }
            tab.Project = folder;
            tab.Host.Store();
            RefreshSessionBar();
            status("AI の会話" + (string.IsNullOrEmpty(tab.Name) ? string.Empty : " " + tab.Name) + " のプロジェクトフォルダにしました: " + folder);
        }

        /// <summary>どの会話に渡すかをツールチップに出す。会話が無ければ押せない（ランチャーのウィンドウを出すとき・前に出たとき・会話を選び直したとき）。</summary>
        private static void PaintFilerUseFolder()
        {
            if (_filerUseFolder == null) return;
            var tab = ProjectTargetTab();
            _filerUseFolder.IsEnabled = tab != null;
            _filerUseFolder.ToolTip = tab == null
                ? "AI の会話が無いので渡せない（セッションの切り替えのウィンドウで会話を始めてから）"
                : "ファイラーで今見ているフォルダを、最後に使った会話" + (string.IsNullOrEmpty(tab.Name) ? string.Empty : "（" + tab.Name + "。"
                    + "セッションの切り替えのウィンドウの会話）")
                  + "のプロジェクトフォルダにする。話しかけるたびに Claude に伝える";
        }

        /// <summary>エディタで開くファイルか（.md と、.txt。2026-11-21）。</summary>
        private static bool IsEditorFile(string path)
        {
            return string.Equals(Path.GetExtension(path), ".md", StringComparison.OrdinalIgnoreCase) || Attachments.IsPlainText(path);
        }

        /// <summary>
        /// ランチャーのマスの文書（.md・.txt）を、このエディタで開く。フォルダ・スクリプト・exe などは、ランチャーのウィンドウがエディタを通さずに扱う（EnsureLauncherWindow）。
        /// </summary>
        private void OpenFromLauncher(string path)
        {
            // 新しい画面（タブ）で開く（2026-11-03。前はこの画面の連鎖を捨てて開き直していた）。開いたものを見せるため、エディタの窓を前に出す（2026-12-04 から。ランチャーのウィンドウは閉じない）。
            // この画面が何も開いていなければ、この画面で開く（空のタブを残さない。「新規作成」と同じ）。
            // この画面・ほかの画面ですでに開いていれば、その画面のルートページを出す（リンクで別の文書を開くときと同じ。OpenLinkedFile）。
            if (!HasDocument) OpenRoot(path);
            else OpenLinkedFile(path, null);
            BringEditorForward();
        }

        /// <summary>
        /// ファイラーで文書（.md・.txt）を開いた。このエディタで開く。スクリプトは、ランチャーのウィンドウがエディタを通さずに動かす（EnsureLauncherWindow の RunScript。
        /// ファイラーが自分で開かずに回すのは、Windows に任せると .ps1 はメモ帳が開くため）。
        /// </summary>
        private void OpenInApp(string path)
        {
            // ランチャーと同じく、新しい画面（タブ）で開く（2026-11-03。ランチャーとファイラーは1つの画面に並んでいて、片方だけ今のタブで開くと戸惑うため）。
            if (!HasDocument) OpenRoot(path);
            else OpenLinkedFile(path, null);
            BringEditorForward();
        }

        /// <summary>ランチャーのウィンドウから文書を開いたあと、開いた文書の見えるエディタの窓を前に出す（2026-12-04）。</summary>
        private void BringEditorForward()
        {
            if (FrontWindow() == null)
            {
                // エディタをしまっていた（2026-12-08。組み替えの 1d）: この画面を前の画面にして、しまう前の場所に出す
                if (OpenWindows.Contains(this)) _frontWindow = this;
                ShowEditorAt(new Rect(Left, Top, Width, Height), WindowState == WindowState.Maximized);
                return;
            }
            var front = IsOnScreen ? this : FrontWindow() ?? this;   // 文書を開いた画面（見えていれば）を前に出す
            if (front.WindowState == WindowState.Minimized) front.WindowState = WindowState.Normal;
            front.Activate();
            AppCore.LastTouchedApp = "editor";   // 開いた文書を見せたので、エディタを最後に触ったものにする（2026-12-04 のレビュー）
        }

        /// <summary>
        /// 開いているページが、ファイルから消えていた（元に戻す・やり直すでページが消えた等）。
        /// エディタはそれ以上打てなくなるが、画面にある内容は保存先が無い。黙って捨てずに別名で書き出して知らせる。
        /// </summary>
        private void OnPageLost(MarkdownView view)
        {
            string path = null;
            try
            {
                path = PageDocument.SaveLostText(view.FilePath, view.Text);
            }
            catch (Exception)
            {
            }

            Tsuzuri.Views.Dialog.Show(this,
                "このページはファイルから消えています（元に戻す・やり直すなどで）。" + Environment.NewLine +
                "これ以上は打てません。画面の内容は保存されないので、" +
                (path != null
                    ? "別名で書き出しました。" + Environment.NewLine + Environment.NewLine + path
                    : "書き出せませんでした。必要なら選んでコピーしてください。"),
                "ページが見つかりません", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

    }
}
