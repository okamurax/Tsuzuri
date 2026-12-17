using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Office;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // つまみの「Excel」（Excel ビューワー。2026-12-16。利用者の希望: Excel は COM だと遅い。セルと簡単な図形の資料なら、Tsuzuri の中で軽く開きたい。
    // 上書きできないよう読み取り専用で開き、Excel で開き直すボタンを付ける）。
    // 2026-12-18 に MainWindow から切り出した（前は MainWindow.ExcelViewer.cs）。COM で開いている Excel を扱う ExcelHost とは別のもの（こちらは読むだけで、AI に渡さない）。
    //
    // PDF ビューワーと同じ形: つまみで出す独立したウィンドウ（Views/AppWindow。アプリに1つ。キーは "excel"）に、Excel のファイル（.xlsx・.xlsm・.xls・.csv）をタブでいくつでも開く。
    // ・中身は Views/SheetView（Office/XlsxFile が Excel を起動せずに読んだものを描く）。開くのは「開く…」・ファイラー・ランチャー・本文のリンクから
    // ・読むだけ。書く口は無い（ファイルは読み取りで開いてすぐ手放すので、Excel で開いている最中のファイルも見られ、こちらが開いていても Excel で保存できる）
    // ・「Excel で開き直す」: 見えているファイルを、Windows の既定のアプリ（Excel）で開く（書き換える・計算し直す・グラフを見るとき）
    // ・「図形を図エディタで開く」: 見えているシートの図形を、図エディタの新しい図に写す（Office/XlsxDrawing）
    // ・中身は AI に渡さない（今の状態に段は無く、最後に触ったウィンドウにも数えない。表エディタと同じ）。次の起動で出し直さない
    internal static partial class SheetHost
    {
        /// <summary>Excel ビューワーで開いているファイル（タブ1つ）。</summary>
        private sealed class SheetSession
        {
            public string Path;
            public Border Tab;
            public TextBlock TabText;
            /// <summary>読めたら、その画面（読んでいる途中・読めなかったら null）。</summary>
            public SheetView View;
            /// <summary>読んでいる途中・読めなかったときに出す文。</summary>
            public TextBlock Note;
            public string Problem;
            /// <summary>読み直しの番号（古い読みの答えを捨てる）。</summary>
            public int Run;
        }

        private static readonly List<SheetSession> _sheetFiles = new List<SheetSession>();

        /// <summary>見えているファイル（選んでいるタブ）。開いていなければ null。</summary>
        private static SheetSession _sheetFile;

        internal static AppWindow _sheetWindow;
        private static StackPanel _sheetStrip;
        private static Grid _sheetBody;
        private static TextBlock _sheetEmpty;

        internal static bool SheetShown
        {
            get { return _sheetWindow != null && _sheetWindow.IsShown; }
        }

        /// <summary>Excel ビューワーで開けるファイル（.xlsx・.xlsm・.xls・.csv）か。</summary>
        internal static bool IsSheetFile(string path)
        {
            return XlsxFile.IsSheetFile(path);
        }

        internal static void ShowSheetWindow(bool activate)
        {
            EnsureSheetWindow();
            AppCore.ShowAppWindow(_sheetWindow, activate);
            if (activate && _sheetFile != null && _sheetFile.View != null) _sheetFile.View.FocusView();
        }

        internal static void EnsureSheetWindow()
        {
            if (_sheetWindow != null) return;

            _sheetStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_sheetStrip);
            row.Children.Add(ViewerControls.ToolButton("開く…", "Excel のファイル（.xlsx・.xlsm・.xls・.csv）を選んで、タブで開く（ファイラー・ランチャー・本文のリンクで開いても、ここに開く）。読むだけで、書き換えない", ChooseSheetFile));
            row.Children.Add(ViewerControls.ToolButton("Excel で開き直す", "見えているファイルを、Excel で開く（書き換える・計算し直す・グラフを見るとき）。ここのタブは開いたまま残る", ReopenInExcel));
            row.Children.Add(ViewerControls.ToolButton("図形を図エディタで開く", "見えているシートの図形（四角・丸・線・文字の箱）を、図エディタの新しい図に写して開く（Excel のファイルは変えない。画像とグラフの中身は写さない）", SheetShapesToDrawing));
            row.Children.Add(ViewerControls.ToolButton("読み直す", "見えているファイルを、ファイルから読み直す（Excel で書き換えて保存したとき）", ReloadSheetFile));
            var scroll = new ScrollViewer
            {
                Content = row,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
            };
            var bar = new Border
            {
                Child = scroll,
                Padding = new Thickness(6, 4, 6, 0),
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("FrameBorder"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            DockPanel.SetDock(bar, Dock.Top);
            _sheetEmpty = new TextBlock
            {
                Text = "Excel のファイルを開いていません。上の「開く…」か、ファイラー・ランチャー・本文のリンクで .xlsx・.xlsm・.xls・.csv を開くと、ここにタブで開きます（読むだけ。Excel は起動しません）。ファイルをここに落としても開きます。",
                Foreground = DarkUi.Res("SidebarText"),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(40),
            };
            _sheetBody = new Grid { Background = Brushes.Transparent };
            _sheetBody.Children.Add(_sheetEmpty);
            var host = new DockPanel { LastChildFill = true, AllowDrop = true };
            host.Children.Add(bar);
            host.Children.Add(_sheetBody);
            // ファイルをウィンドウに落とすと開く
            host.DragOver += (sender, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            host.Drop += (sender, e) =>
            {
                e.Handled = true;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null) return;
                foreach (var file in files.Where(IsSheetFile)) OpenSheetFile(file);
            };
            // 中身は AI に渡さないので、最後に触ったウィンドウに数えない（表エディタと同じ）
            _sheetWindow = AppCore.CreateAppWindow("Excel — Tsuzuri", host, "excel", false);
        }

        /// <summary>「開く…」: Excel のファイルを選んで開く（いくつでも）。</summary>
        private static void ChooseSheetFile()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Excel・CSV (*.xlsx;*.xlsm;*.xls;*.csv)|*.xlsx;*.xlsm;*.xls;*.csv", Multiselect = true, Title = "Excel のファイルを開く（読むだけ）" };
            if (_sheetFile != null)
            {
                var folder = System.IO.Path.GetDirectoryName(_sheetFile.Path);
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) dialog.InitialDirectory = folder;
            }
            if (dialog.ShowDialog(MainWindow.DialogOwnerFor(_sheetWindow)) != true) return;
            foreach (var file in dialog.FileNames) OpenSheetFile(file);
        }

        /// <summary>
        /// Excel のファイルをタブで開いて、Excel ビューワーを前に出す（もう開いていれば、そのタブに切り替える）。ファイラー・ランチャー・本文のリンク・「開く…」から。
        /// ファイルがあれば true（中身は裏で読む。読めなければ、タブの中にわけを出す。そこから「Excel で開き直す」で Excel に任せられる）。
        /// </summary>
        internal static bool OpenSheetFile(string path)
        {
            string full;
            try
            {
                full = System.IO.Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return false;
            }
            if (!IsSheetFile(full) || !File.Exists(full)) return false;
            EnsureSheetWindow();
            var session = _sheetFiles.FirstOrDefault(other => string.Equals(other.Path, full, StringComparison.OrdinalIgnoreCase));
            if (session == null)
            {
                session = new SheetSession { Path = full };
                session.Note = new TextBlock
                {
                    Foreground = DarkUi.Res("SidebarText"),
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(40),
                };
                _sheetFiles.Add(session);
                MakeSheetTab(session);
                _sheetBody.Children.Add(session.Note);
                LoadSheetFile(session);
            }
            SelectSheetFile(session);
            AppCore.ShowAppWindow(_sheetWindow, true);
            AppCore.PaintTabs();
            return true;
        }

        /// <summary>ファイルを裏で読んで、読めたら画面を作る（大きなファイルは時間がかかるので、画面を止めない）。</summary>
        private static void LoadSheetFile(SheetSession session)
        {
            var run = ++session.Run;
            session.Problem = null;
            session.Note.Text = "読んでいます… " + session.Path;
            session.Note.Visibility = Visibility.Visible;
            if (session.View != null)
            {
                _sheetBody.Children.Remove(session.View);
                session.View = null;
            }
            SheetStatus(session);
            var path = session.Path;
            Task.Run(() =>
            {
                XlsxBook book = null;
                string problem = null;
                try
                {
                    book = XlsxFile.Open(path);
                }
                catch (XlsxProblem ex)
                {
                    problem = ex.Message;
                }
                catch (Exception ex)
                {
                    problem = "読めませんでした（" + ex.Message + "）";
                }
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_sheetFiles.Contains(session) || session.Run != run) return;
                    if (book == null)
                    {
                        session.Problem = problem;
                        session.Note.Text = problem + Environment.NewLine + Environment.NewLine + "上の「Excel で開き直す」で、Excel で開けます。" + Environment.NewLine + session.Path;
                        SheetStatus(session);
                        return;
                    }
                    session.Note.Visibility = Visibility.Collapsed;
                    session.View = new SheetView(book) { Visibility = session == _sheetFile ? Visibility.Visible : Visibility.Collapsed };
                    session.View.Status += text => { if (session == _sheetFile && _sheetWindow != null && !string.IsNullOrEmpty(text)) _sheetWindow.Status(text); };
                    _sheetBody.Children.Add(session.View);
                    if (session == _sheetFile && _sheetWindow.IsActive) session.View.FocusView();
                }));
            });
        }

        private static void MakeSheetTab(SheetSession session)
        {
            session.TabText = new TextBlock
            {
                Text = System.IO.Path.GetFileName(session.Path),
                MaxWidth = 240,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 6, 0),
            };
            var close = new TextBlock
            {
                Text = "",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 10,
                Padding = new Thickness(5),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Background = Brushes.Transparent,
                ToolTip = "このファイルを閉じる（ファイルは変わらない）",
            };
            close.MouseEnter += delegate { close.Background = DarkUi.Res("HoverFill"); };
            close.MouseLeave += delegate { close.Background = Brushes.Transparent; };
            close.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                CloseSheetFile(session);
            };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(session.TabText);
            panel.Children.Add(close);
            session.Tab = new Border
            {
                Child = panel,
                Height = 30,
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                Margin = new Thickness(0, 0, 2, 0),
                Cursor = Cursors.Hand,
                ToolTip = session.Path,
            };
            session.Tab.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                SelectSheetFile(session);
            };
            session.Tab.MouseDown += (sender, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                CloseSheetFile(session);
            };
            session.Tab.MouseEnter += delegate { PaintSheetTabs(); };
            session.Tab.MouseLeave += delegate { PaintSheetTabs(); };
            _sheetStrip.Children.Add(session.Tab);
        }

        /// <summary>このファイルを見せる（タブを切り替える）。</summary>
        private static void SelectSheetFile(SheetSession session)
        {
            if (session != null && !_sheetFiles.Contains(session)) return;
            _sheetFile = session;
            foreach (var other in _sheetFiles)
            {
                if (other.View != null) other.View.Visibility = other == session ? Visibility.Visible : Visibility.Collapsed;
                other.Note.Visibility = other == session && other.View == null ? Visibility.Visible : Visibility.Collapsed;
            }
            _sheetEmpty.Visibility = session == null ? Visibility.Visible : Visibility.Collapsed;
            _sheetWindow.Title = session == null ? "Excel — Tsuzuri" : "Excel — " + System.IO.Path.GetFileName(session.Path) + "（読むだけ） — Tsuzuri";
            PaintSheetTabs();
            if (session == null) return;
            session.Tab.BringIntoView();
            SheetStatus(session);
            if (_sheetWindow.IsActive && session.View != null) session.View.FocusView();
        }

        private static void PaintSheetTabs()
        {
            foreach (var session in _sheetFiles)
            {
                var shown = session == _sheetFile;
                var hover = session.Tab.IsMouseOver;
                session.Tab.Background = shown ? DarkUi.Res(hover ? "AccentFillHover" : "AccentFill") : hover ? DarkUi.Res("HoverFill") : Brushes.Transparent;
                session.TabText.Foreground = DarkUi.Res(shown ? "AccentText" : hover ? "SidebarTextActive" : "SidebarText");
            }
        }

        private static void SheetStatus(SheetSession session)
        {
            if (session != _sheetFile || _sheetWindow == null) return;
            if (session.Problem != null) _sheetWindow.Status(session.Problem + ": " + session.Path);
            else if (session.View == null) _sheetWindow.Status("読んでいます: " + session.Path);
            else _sheetWindow.Status(session.Path + "　読むだけ（書き換えるなら「Excel で開き直す」）");
        }

        private static void CloseSheetFile(SheetSession session)
        {
            if (!_sheetFiles.Contains(session)) return;
            var index = _sheetFiles.IndexOf(session);
            session.Run++;
            _sheetFiles.Remove(session);
            _sheetStrip.Children.Remove(session.Tab);
            _sheetBody.Children.Remove(session.Note);
            if (session.View != null) _sheetBody.Children.Remove(session.View);
            if (_sheetFile == session) SelectSheetFile(_sheetFiles.Count == 0 ? null : _sheetFiles[Math.Min(index, _sheetFiles.Count - 1)]);
            if (_sheetFiles.Count == 0) _sheetWindow.Status("閉じました（ファイルは変えていません）");
            AppCore.PaintTabs();
        }

        private static void ReloadSheetFile()
        {
            if (_sheetFile == null)
            {
                if (_sheetWindow != null) _sheetWindow.Status("Excel のファイルを開いていません");
                return;
            }
            if (!File.Exists(_sheetFile.Path))
            {
                _sheetWindow.Status("ファイルが見つかりません: " + _sheetFile.Path);
                return;
            }
            LoadSheetFile(_sheetFile);
            SelectSheetFile(_sheetFile);
        }

        /// <summary>「Excel で開き直す」: 見えているファイルを、Windows の既定のアプリ（Excel）で開く。</summary>
        private static void ReopenInExcel()
        {
            if (_sheetFile == null)
            {
                if (_sheetWindow != null) _sheetWindow.Status("Excel のファイルを開いていません");
                return;
            }
            if (!File.Exists(_sheetFile.Path))
            {
                _sheetWindow.Status("ファイルが見つかりません: " + _sheetFile.Path);
                return;
            }
            _sheetWindow.Status("Excel で開いています: " + _sheetFile.Path + "（Excel で保存したら、ここの「読み直す」で見直せます）");
            MainWindow.Launch(_sheetFile.Path, message => _sheetWindow.Status(message));
        }

        /// <summary>「図形を図エディタで開く」: 見えているシートの図形を、図エディタの新しい図に写す。</summary>
        private static void SheetShapesToDrawing()
        {
            if (_sheetFile == null || _sheetFile.View == null || _sheetFile.View.Sheet == null)
            {
                if (_sheetWindow != null) _sheetWindow.Status("シートを開いていません");
                return;
            }
            var sheet = _sheetFile.View.Sheet;
            int images;
            var json = XlsxDrawing.ToJson(sheet, out images);
            if (json == null)
            {
                _sheetWindow.Status(images > 0 ? "このシートの図形は画像だけなので、図エディタに写せません" : "このシートに図形はありません");
                return;
            }
            string refusal;
            if (!MainWindow.NewDrawingFrom(json, System.IO.Path.GetFileNameWithoutExtension(_sheetFile.Path) + " " + sheet.Name, out refusal))
            {
                _sheetWindow.Status("図エディタで開けませんでした" + (refusal != null ? ": " + refusal : string.Empty));
                return;
            }
            if (images > 0 && MainWindow._drawingWindow != null) MainWindow._drawingWindow.Status("Excel の図形を写しました（画像 " + images + " 個は写していません）。「カーソル位置に挿入」で本文に入れられます");
        }
    }
}
