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
        // エディタの画面とは結びつけない）。どの画面のつまみから出しても同じウィンドウで、出していれば前に出す。× で隠す（捨てずに残し、次はそのまま見せる）。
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
        /// ランチャーの右のファイラー（SPEC 9章）。2026-12-16 から左右 2 つの列（利用者の頼み。列の間で、下の段のボタンでコピー・移動する）。
        /// ランチャーのウィンドウと一緒に1度だけ作り、隠しても持ったまま。まだ作っていなければ null。
        /// 最後に見たフォルダは、移るたびに app.json（左は FilerFolder、右は FilerFolderRight）に覚える（2026-11-05）。
        /// </summary>
        private static FilerView _filerLeft;
        private static FilerView _filerRight;

        /// <summary>
        /// 最後に触った列（初めは左）。ランチャーのフォルダはこの列で開き、Claude に渡す「ファイラーのフォルダ」・「開く…」の最初のフォルダもこの列のもの。
        /// </summary>
        private static FilerView _filer;

        /// <summary>列の間のコピー・移動の最中か（終わるまで、次を始めない）。</summary>
        private static bool _filerBusy;

        /// <summary>ランチャーのウィンドウを出しているか（しまっていても出しているうち）。</summary>
        internal static bool LauncherShown
        {
            get { return _launcherWindow != null && _launcherWindow.IsShown; }
        }

        /// <summary>ランチャーのウィンドウを出す。activate が false なら前に出さない（起動したときに戻す）。</summary>
        internal static void ShowLauncherWindow(bool activate)
        {
            var created = _launcherWindow == null;
            if (created) MeasureSideTab("ランチャー（作る）");
            EnsureLauncherWindow();
            if (!created) _launcherKept.RefreshIfChanged();
            AppCore.ShowAppWindow(_launcherWindow, activate);
        }

        /// <summary>ランチャーとファイラーのウィンドウを作る（初めて出すとき）。開く・作る・名前を変えるなどは、そのとき前に出ている画面に頼む。</summary>
        private static void EnsureLauncherWindow()
        {
            if (_launcherWindow != null) return;
            var settings = AppCore.Settings;
            Action<string> status = message => { if (_launcherWindow != null) _launcherWindow.Status(message); };

            _filerLeft = MakeFiler(false, status);
            _filerRight = MakeFiler(true, status);
            _filer = _filerLeft;
            _filerLeft.SetActive(true);

            // 前回最後に見ていたフォルダから。無ければ見ているページのフォルダ、それも無ければドキュメント。右の列は、無ければ左と同じ所
            var folder = settings.FilerFolder;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) folder = Editor() != null ? Editor().CurrentFolder() : null;
            if (string.IsNullOrEmpty(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var second = settings.FilerFolderRight;
            if (string.IsNullOrEmpty(second) || !Directory.Exists(second)) second = folder;
            _filerLeft.Sort = settings.FilerSort;
            _filerRight.Sort = settings.FilerSortRight;
            _filerLeft.Thumbnails = settings.FilerThumbnails;
            _filerRight.Thumbnails = settings.FilerThumbnailsRight;
            _filerLeft.Navigate(folder);
            _filerRight.Navigate(second);
            // 移ったらすぐ覚える（2026-11-05）。アプリで1つ。
            _filerLeft.FolderChanged += moved =>
            {
                if (string.Equals(moved, settings.FilerFolder, StringComparison.OrdinalIgnoreCase)) return;
                settings.FilerFolder = moved;
                settings.Save();
            };
            _filerRight.FolderChanged += moved =>
            {
                if (string.Equals(moved, settings.FilerFolderRight, StringComparison.OrdinalIgnoreCase)) return;
                settings.FilerFolderRight = moved;
                settings.Save();
            };
            foreach (var pane in new[] { _filerLeft, _filerRight })
            {
                var mine = pane;
                var other = pane == _filerLeft ? _filerRight : _filerLeft;
                mine.Touched += delegate
                {
                    if (_filer == mine) return;
                    _filer = mine;
                    mine.SetActive(true);
                    other.SetActive(false);
                };
                mine.SelectionChanged += RefreshFilerTargets;
                mine.TransferRequested += move => TransferBetweenFilers(mine, other, move);
                mine.FilesChanged += delegate { other.ReloadIfChanged(); };
                mine.ViewChanged += delegate
                {
                    settings.FilerSort = _filerLeft.Sort == "name" ? null : _filerLeft.Sort;
                    settings.FilerSortRight = _filerRight.Sort == "name" ? null : _filerRight.Sort;
                    settings.FilerThumbnails = _filerLeft.Thumbnails;
                    settings.FilerThumbnailsRight = _filerRight.Thumbnails;
                    settings.Save();
                };
            }
            RefreshFilerTargets();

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
                    else if (IsEditorFile(path)) WithEditor(front => front.OpenFromLauncher(path), _launcherWindow);
                    else if (PdfHost.IsPdfFile(path)) PdfHost.OpenPdf(path);   // PDF は PDF ビューワーで（2026-12-16）
                    else if (SheetHost.IsSheetFile(path)) SheetHost.OpenSheetFile(path);   // Excel のファイル（.xlsx・.xlsm・.xls・.csv）は Excel ビューワーで（読むだけ。2026-12-16）
                    else if (FilerView.IsScript(path)) RunScript(path, status);
                    else Launch(path, status);
                },
                status,
                moved =>
                {
                    _filer.Navigate(moved);
                    status("ファイラーで開きました: " + moved);
                });

            // 左がランチャー、右がファイラー（左右 2 つの列。2026-12-16）
            // 列の最小の幅は、下の段のボタン 4 つが入る幅
            const double paneMin = 270;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            var filerColumn = new ColumnDefinition { Width = new GridLength(Math.Max(settings.FilerWidth, paneMin * 2 + 4)), MinWidth = paneMin * 2 + 4 };
            grid.ColumnDefinitions.Add(filerColumn);
            grid.Children.Add(_launcherKept);
            var splitter = new GridSplitter { Width = 4, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            Grid.SetColumn(splitter, 1);
            splitter.DragCompleted += delegate
            {
                if (filerColumn.ActualWidth < paneMin * 2) return;
                settings.FilerWidth = Math.Floor(filerColumn.ActualWidth);
                settings.Save();
            };
            grid.Children.Add(splitter);

            // 2 つの列。間の仕切りで左右の割合を変える。割合で持つ（幅で持つと、ファイラー全体を狭めたときに右の列が切れる。2026-12-16 のレビュー）。
            // 覚えていなければ半分ずつ。仕切りをダブルクリックすると、2 つの列の幅をそろえる（利用者の頼み）
            var panes = new Grid();
            Grid.SetColumn(panes, 2);
            var share = settings.FilerLeftShare > 0 ? settings.FilerLeftShare : 0.5;
            var leftColumn = new ColumnDefinition { MinWidth = paneMin, Width = new GridLength(share, GridUnitType.Star) };
            var rightColumn = new ColumnDefinition { MinWidth = paneMin, Width = new GridLength(1 - share, GridUnitType.Star) };
            panes.ColumnDefinitions.Add(leftColumn);
            panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            panes.ColumnDefinitions.Add(rightColumn);
            panes.Children.Add(_filerLeft);
            var middle = new GridSplitter
            {
                Width = 4, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                ToolTip = "ドラッグで 2 つの列の幅を変える。ダブルクリックで幅をそろえる",
            };
            Grid.SetColumn(middle, 1);
            middle.DragCompleted += delegate
            {
                var total = leftColumn.ActualWidth + rightColumn.ActualWidth;
                if (total <= 0) return;
                settings.FilerLeftShare = Math.Round(leftColumn.ActualWidth / total, 3);
                settings.Save();
            };
            middle.MouseDoubleClick += (sender, e) =>
            {
                e.Handled = true;
                leftColumn.Width = new GridLength(1, GridUnitType.Star);
                rightColumn.Width = new GridLength(1, GridUnitType.Star);
                settings.FilerLeftShare = 0;   // 半分ずつ（覚えを消す）
                settings.Save();
            };
            panes.Children.Add(middle);
            Grid.SetColumn(_filerRight, 2);
            panes.Children.Add(_filerRight);
            grid.Children.Add(panes);

            _launcherWindow = AppCore.CreateAppWindow("ランチャー — Tsuzuri", grid, "launcher");
            // 前に出たら: Claude が変えたかもしれないファイラーの一覧を確かめる
            _launcherWindow.Activated += delegate { ReloadFilersIfChanged(); };
        }

        /// <summary>ファイラーの列を 1 つ作る。開く・作る・名前を変えるなどは、そのとき前に出ている画面に頼む。</summary>
        private static FilerView MakeFiler(bool right, Action<string> status)
        {
            FilerView made = null;
            made = new FilerView(status,
                path =>
                {
                    // スクリプトはエディタを出さずに動かす（2026-12-08。エディタをしまっていても出てこないように）
                    if (FilerView.IsScript(path)) RunScript(path, status);
                    else if (PdfHost.IsPdfFile(path)) PdfHost.OpenPdf(path);   // PDF は PDF ビューワーで（2026-12-16）
                    else if (SheetHost.IsSheetFile(path)) SheetHost.OpenSheetFile(path);   // Excel のファイル（.xlsx・.xlsm・.xls・.csv）は Excel ビューワーで（読むだけ。2026-12-16）
                    else WithEditor(front => front.OpenInApp(path), _launcherWindow);
                },
                path =>
                {
                    // エディタを出していれば、その画面で作って開く。しまっている・無いときは、出して（作って）から作り、開いた文書を見せる
                    // （2026-12-08 のレビュー。前は、しまったエディタの中で見えないまま開き、未保存の文書を尋ねる画面も見えない窓から出た）
                    var front = FrontWindow();
                    if (front != null) return front.CreateFromFiler(path);
                    WithEditor(editor =>
                    {
                        if (editor.CreateFromFiler(path)) editor.BringEditorForward();
                        else status("作れませんでした（エディタの下の段の知らせを見てください）: " + Path.GetFileName(path));
                        ReloadFilersIfChanged();
                    }, _launcherWindow);
                    return true;
                },
                IsInUse,
                OnFilerRenamed,
                right);
            return made;
        }

        /// <summary>ファイラーの 2 つの列を、フォルダの中身（名前）が変わっていれば読み直す。</summary>
        private static void ReloadFilersIfChanged()
        {
            if (_filerLeft != null) _filerLeft.ReloadIfChanged();
            if (_filerRight != null) _filerRight.ReloadIfChanged();
        }

        /// <summary>それぞれの列の下の段に、相手の列の移し先を出し直す（選択・フォルダが変わるたび）。</summary>
        private static void RefreshFilerTargets()
        {
            if (_filerLeft == null || _filerRight == null) return;
            _filerLeft.SetTarget(_filerRight.TargetFolder);
            _filerRight.SetTarget(_filerLeft.TargetFolder);
        }

        /// <summary>
        /// ファイラーの下の段の「コピー」「移動」（2026-12-16）。from の列で選んでいるものを、to の列の移し先（フォルダを 1 つだけ選んでいればそのフォルダ、
        /// それ以外は見ているフォルダ）へ運ぶ。上書きはしない（同じ名前があれば、1 回だけ尋ねてから番号を付けた名前で置く。FileTransfer）。
        /// 運ぶのは裏のスレッド。終わったら両方の列を読み直し、運べなかったものがあれば理由と一緒に出す。
        /// エディタで開いているもの（フォルダならその中）は移さない。移した文書は、名前を変えたときと同じく、覚えているパスを付け替える（OnFilerRenamed）。
        /// </summary>
        private static void TransferBetweenFilers(FilerView from, FilerView to, bool move)
        {
            Action<string> status = message => { if (_launcherWindow != null) _launcherWindow.Status(message); };
            var word = move ? "移動" : "コピー";
            if (_filerBusy)
            {
                status("コピー・移動の最中です。終わってからにしてください");
                return;
            }

            var sources = from.SelectedPaths;
            if (sources.Count == 0) return;
            var destination = to.TargetFolder;
            if (string.IsNullOrEmpty(destination) || !Directory.Exists(destination))
            {
                status("移し先のフォルダが見つかりません");
                return;
            }
            var destinationName = Path.GetFileName(destination.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(destinationName)) destinationName = destination;

            if (move)
            {
                var used = sources.FirstOrDefault(IsInUse);
                if (used != null)
                {
                    status("エディタで開いている（か、中のファイルを開いている）ため、移動できません。閉じてからにしてください: " + Path.GetFileName(used.TrimEnd('\\', '/')));
                    return;
                }
            }

            List<FileTransfer.Step> steps;
            try
            {
                steps = FileTransfer.Plan(sources, destination, move, path => IsMarkdown(path) ? Attachments.FolderOf(path) : null);
            }
            catch (Exception ex)
            {
                status(word + "できませんでした: " + ex.Message);
                return;
            }

            var owner = DialogOwnerFor(_launcherWindow);
            var conflicts = steps.Where(step => step.Conflict).ToList();
            if (conflicts.Count > 0)
            {
                var text = "「" + destinationName + "」に同じ名前のものがあります。" + Environment.NewLine + Environment.NewLine
                    + string.Join(Environment.NewLine, conflicts.Take(8).Select(step => "・" + step.Name))
                    + (conflicts.Count > 8 ? Environment.NewLine + "…ほか " + (conflicts.Count - 8) + " 個" : string.Empty)
                    + Environment.NewLine + Environment.NewLine
                    + "「OK」で、両方とも残します（" + word + "する方に番号を付けて置きます。上書きはしません）。";
                if (Tsuzuri.Views.Dialog.Show(owner, text, word, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.OK) != MessageBoxResult.OK) return;
            }

            if (steps.All(step => step.Skip))
            {
                status("移し先が元と同じフォルダなので、何もしませんでした");
                return;
            }

            _filerBusy = true;
            from.SetBusy(word + "中…");
            to.SetBusy(word + "中…");
            System.Threading.Tasks.Task.Run(() => FileTransfer.Run(steps, move)).ContinueWith(task =>
            {
                _filerBusy = false;
                from.SetBusy(null);
                to.SetBusy(null);

                // 移したものを覚えているパス（前回のファイル・ランチャーの登録など）を付け替える
                if (move)
                {
                    foreach (var step in steps.Where(step => step.Done))
                    {
                        try
                        {
                            OnFilerRenamed(step.From, step.To, step.IsFolder);
                        }
                        catch (Exception)
                        {
                            // 付け替えられなくても、移したものはそのまま
                        }
                    }
                }

                from.Reload();
                to.Reload();
                RefreshFilerTargets();

                var done = steps.Count(step => step.Done);
                var failed = steps.Where(step => step.Refusal != null || step.Error != null).ToList();
                var warned = steps.Where(step => step.Done && step.Warning != null).ToList();   // 移したが、元を消し切れなかった
                if (task.IsFaulted || failed.Count > 0 || warned.Count > 0)
                {
                    var text = string.Empty;
                    if (task.IsFaulted || failed.Count > 0)
                    {
                        text = (failed.Count > 0 ? failed.Count + " 個を" : string.Empty) + word + "できませんでした。" + Environment.NewLine + Environment.NewLine
                            + string.Join(Environment.NewLine, failed.Take(8).Select(step => "・" + step.Name + ": " + (step.Refusal ?? step.Error)))
                            + (failed.Count > 8 ? Environment.NewLine + "…ほか " + (failed.Count - 8) + " 個" : string.Empty)
                            + (task.IsFaulted && task.Exception != null ? Environment.NewLine + task.Exception.GetBaseException().Message : string.Empty)
                            + Environment.NewLine + Environment.NewLine + word + "できなかった元のものは、そのまま残っています。";
                    }
                    if (warned.Count > 0)
                    {
                        text += (text.Length > 0 ? Environment.NewLine + Environment.NewLine : string.Empty)
                            + string.Join(Environment.NewLine, warned.Take(8).Select(step => "・" + step.Warning))
                            + (warned.Count > 8 ? Environment.NewLine + "…ほか " + (warned.Count - 8) + " 個" : string.Empty);
                    }
                    Tsuzuri.Views.Dialog.Show(owner, text, word, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                status(done > 0 ? done + " 個を「" + destinationName + "」へ" + word + "しました" + (failed.Count > 0 ? "（" + failed.Count + " 個はできませんでした）" : string.Empty)
                    : word + "しませんでした");
            }, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>アプリを終えるとき（最後の画面を閉じたとき。CloseAppWindows から）。ファイラーを止める（ウィンドウは CloseAppWindows が閉じる）。</summary>
        private static void CloseLauncherWindow()
        {
            if (_filerLeft != null) _filerLeft.Stop();
            if (_filerRight != null) _filerRight.Stop();
            if (_launcherKept != null) _launcherKept.Close();
            _launcherWindow = null;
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
        internal void BringEditorForward()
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
            AppCore.Touch("editor");   // 開いた文書を見せたので、エディタを最後に触ったものにする（2026-12-04 のレビュー）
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
