using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuri.Office;

namespace Tsuzuri.Views
{
    /// <summary>
    /// Excel のファイルを見る画面（2026-12-16。Excel ビューワーのタブ 1 つ。読むだけ）。中身は XlsxFile が読んだもの。
    /// 表エディタのマス目と同じ作り方で、見えている範囲だけを 1 枚の面にまとめて描く（部品をセルの数だけ作らないので、大きなシートでも軽い）。
    /// ・上の段: 選んだセルの場所と中身（式があれば式も。長い字はここで全部読める・写せる）
    /// ・真ん中: シート（白い紙。セルの塗り・字の色・罫線・結合・図形・画像）。押して選ぶ・ドラッグで範囲・Ctrl+C で写す（タブ区切り）・矢印で動く・列の境目をドラッグで幅を変える（見るためだけ）
    /// ・下の段: シートのタブ（隠したシートは薄く出す）
    /// 書き換える口は無い。
    /// </summary>
    internal sealed class SheetView : Grid
    {
        private const double HeaderHeight = 22;
        private const double Pad = 3;
        private const int CacheLimit = 4000;

        private sealed class Surface : FrameworkElement
        {
            private readonly Action<DrawingContext> _render;

            public Surface(Action<DrawingContext> render)
            {
                _render = render;
                ClipToBounds = true;
                Focusable = true;
                FocusVisualStyle = null;
            }

            protected override void OnRender(DrawingContext drawingContext)
            {
                _render(drawingContext);
            }
        }

        private static readonly Brush Paper = Brushes.White;
        private static readonly Brush Ink = Brushes.Black;
        private static readonly Brush GridBrush = Frozen(Color.FromRgb(0xD8, 0xDB, 0xE0));
        private static readonly Brush SelectionFill = Frozen(Color.FromArgb(0x30, 0x4A, 0x7C, 0xE8));
        private static readonly Typeface[] Faces =
        {
            new Typeface(new FontFamily("Yu Gothic UI, Meiryo UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            new Typeface(new FontFamily("Yu Gothic UI, Meiryo UI, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            new Typeface(new FontFamily("Yu Gothic UI, Meiryo UI, Segoe UI"), FontStyles.Italic, FontWeights.Normal, FontStretches.Normal),
            new Typeface(new FontFamily("Yu Gothic UI, Meiryo UI, Segoe UI"), FontStyles.Italic, FontWeights.Bold, FontStretches.Normal),
        };

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private readonly XlsxBook _book;
        private readonly Surface _surface;
        private readonly ScrollBar _vertical;
        private readonly ScrollBar _horizontal;
        private readonly StackPanel _tabs;
        private readonly TextBlock _address;
        private readonly TextBox _content;
        private readonly TextBlock _note;
        private readonly Dictionary<string, Brush> _brushes = new Dictionary<string, Brush>(StringComparer.Ordinal);
        private readonly Dictionary<ValueTuple<string, int, int>, FormattedText> _texts = new Dictionary<ValueTuple<string, int, int>, FormattedText>();
        private readonly Dictionary<XlsxShape, ImageSource> _images = new Dictionary<XlsxShape, ImageSource>();

        private XlsxSheet _sheet;
        private int _index = -1;
        private int _loading = -1;
        private int _rows, _columns;
        private double[] _left, _top;
        private double _headerWidth = 46;
        private double _scrollX, _scrollY;
        private int _row, _column, _extentRow, _extentColumn;
        private bool _dragging;
        private int _resizing = -1;
        private double _resizeFrom, _resizeWidth;
        private bool _scrolling;
        private double _dip = 1;

        /// <summary>下の知らせの行に出す文（選んだセル・読めなかったわけ）。</summary>
        public event Action<string> Status;

        /// <summary>見えているシート（まだ読んでいなければ null）。</summary>
        public XlsxSheet Sheet
        {
            get { return _sheet; }
        }

        public XlsxBook Book
        {
            get { return _book; }
        }

        public SheetView(XlsxBook book)
        {
            _book = book;
            Background = DarkUi.Res("PageBackground");
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 上の段: 選んだセルの場所と中身
            _address = new TextBlock { Width = 76, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0), Foreground = DarkUi.Res("SidebarText"), FontSize = 12 };
            _content = new TextBox
            {
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextPrimary"),
                CaretBrush = DarkUi.Res("TextPrimary"),
                FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 86,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(2, 3, 2, 3),
                ToolTip = "選んだセルの中身（式があれば、式と、Excel が最後に計算した値）。読むだけで、書き換えられない",
            };
            var bar = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(_address, Dock.Left);
            bar.Children.Add(_address);
            bar.Children.Add(_content);
            var top = new Border { Child = bar, MinHeight = 26, BorderBrush = DarkUi.Res("FrameBorder"), BorderThickness = new Thickness(0, 0, 0, 1), Background = DarkUi.Res("ChromeBackground") };
            SetColumnSpan(top, 2);
            Children.Add(top);

            _surface = new Surface(Render);
            SetRow(_surface, 1);
            Children.Add(_surface);
            _note = new TextBlock
            {
                Foreground = DarkUi.Res("SidebarText"),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(40),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            SetRow(_note, 1);
            Children.Add(_note);

            _vertical = new ScrollBar { Orientation = Orientation.Vertical, Focusable = false };
            SetRow(_vertical, 1);
            SetColumn(_vertical, 1);
            Children.Add(_vertical);

            // 下の段: シートのタブと、横のスクロールバー
            _tabs = new StackPanel { Orientation = Orientation.Horizontal };
            var tabScroll = new ScrollViewer { Content = _tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
            tabScroll.PreviewMouseWheel += (sender, e) =>
            {
                tabScroll.ScrollToHorizontalOffset(tabScroll.HorizontalOffset - e.Delta / 2.0);
                e.Handled = true;
            };
            _horizontal = new ScrollBar { Orientation = Orientation.Horizontal, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
            var bottom = new Grid { Background = DarkUi.Res("SidebarBackground") };
            // タブが並びきらないときにたどり着けるよう、左に送るボタンと、全部のシートの一覧を置く（2026-12-16。前はホイールでしか送れず、見えないシートを選べなかった）
            var tabButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
            tabButtons.Children.Add(TabButton("\uE76B", "シートのタブを左へ送る", () => tabScroll.ScrollToHorizontalOffset(tabScroll.HorizontalOffset - Math.Max(120, tabScroll.ViewportWidth * 0.7))));
            tabButtons.Children.Add(TabButton("\uE76C", "シートのタブを右へ送る", () => tabScroll.ScrollToHorizontalOffset(tabScroll.HorizontalOffset + Math.Max(120, tabScroll.ViewportWidth * 0.7))));
            Border listButton = null;
            listButton = TabButton("\uE8FD", "全部のシートの一覧から選ぶ（Ctrl+PageUp・Ctrl+PageDown で隣のシートへ）", () => ShowSheetList(listButton));
            tabButtons.Children.Add(listButton);
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 120 });
            bottom.Children.Add(tabButtons);
            SetColumn(tabScroll, 1);
            bottom.Children.Add(tabScroll);
            SetColumn(_horizontal, 2);
            bottom.Children.Add(_horizontal);
            var bottomBorder = new Border { Child = bottom, BorderBrush = DarkUi.Res("FrameBorder"), BorderThickness = new Thickness(0, 1, 0, 0) };
            SetRow(bottomBorder, 2);
            SetColumnSpan(bottomBorder, 2);
            Children.Add(bottomBorder);

            _vertical.ValueChanged += delegate { if (!_scrolling) ScrollTo(_scrollX, _vertical.Value); };
            _horizontal.ValueChanged += delegate { if (!_scrolling) ScrollTo(_horizontal.Value, _scrollY); };
            _surface.SizeChanged += delegate { UpdateScrollBars(); _surface.InvalidateVisual(); };
            _surface.MouseLeftButtonDown += OnMouseDown;
            _surface.MouseMove += OnMouseMove;
            _surface.MouseLeftButtonUp += OnMouseUp;
            _surface.LostMouseCapture += delegate { _dragging = false; _resizing = -1; };
            _surface.MouseWheel += OnWheel;
            _surface.KeyDown += OnKey;
            Loaded += delegate
            {
                _dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                _texts.Clear();
                _surface.InvalidateVisual();
            };

            for (var i = 0; i < book.Sheets.Count; i++) _tabs.Children.Add(MakeTab(i));
            // 初めに見せるのは、隠していない初めのシート
            var first = book.Sheets.FindIndex(sheet => !sheet.Hidden);
            Select(first < 0 ? 0 : first);
        }

        public void FocusView()
        {
            _surface.Focus();
        }

        // ---------------------------------------------------------------
        // シートのタブ
        // ---------------------------------------------------------------

        private static Border TabButton(string glyph, string tip, Action click)
        {
            var text = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11, Foreground = DarkUi.Res("SidebarText"), Margin = new Thickness(6, 5, 6, 5) };
            var button = new Border { Child = text, Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip, CornerRadius = new CornerRadius(3) };
            button.MouseEnter += delegate { button.Background = DarkUi.Res("HoverFill"); };
            button.MouseLeave += delegate { button.Background = Brushes.Transparent; };
            button.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                click();
            };
            return button;
        }

        /// <summary>全部のシートの一覧（タブが並びきらないときに、ここから選ぶ）。</summary>
        private void ShowSheetList(UIElement anchor)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, MaxHeight = 520 };
            var shown = _loading >= 0 ? _loading : _index;
            for (var i = 0; i < _book.Sheets.Count; i++)
            {
                var index = i;
                var sheet = _book.Sheets[i];
                var item = new MenuItem { Header = (sheet.Hidden ? sheet.Name + "（隠してあるシート）" : sheet.Name).Replace("_", "__"), IsChecked = i == shown };
                item.Click += delegate
                {
                    Select(index);
                    FocusView();
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        /// <summary>隣のシートへ（Ctrl+PageUp・Ctrl+PageDown）。</summary>
        private void Step(int by)
        {
            var next = (_loading >= 0 ? _loading : _index) + by;
            if (next >= 0 && next < _book.Sheets.Count) Select(next);
        }

        private UIElement MakeTab(int index)
        {
            var sheet = _book.Sheets[index];
            var text = new TextBlock { Text = sheet.Name, FontSize = 12, Margin = new Thickness(12, 4, 12, 5), MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis };
            var tab = new Border { Child = text, Cursor = Cursors.Hand, Tag = index, ToolTip = sheet.Hidden ? sheet.Name + "（Excel では隠してあるシート）" : sheet.Name, Background = Brushes.Transparent };
            tab.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                Select(index);
                FocusView();
            };
            tab.MouseEnter += delegate { PaintTabs(); };
            tab.MouseLeave += delegate { PaintTabs(); };
            return tab;
        }

        private void PaintTabs()
        {
            foreach (Border tab in _tabs.Children)
            {
                var index = (int)tab.Tag;
                var shown = index == (_loading >= 0 ? _loading : _index);
                var hover = tab.IsMouseOver;
                tab.Background = shown ? DarkUi.Res(hover ? "AccentFillHover" : "AccentFill") : hover ? DarkUi.Res("HoverFill") : Brushes.Transparent;
                var text = (TextBlock)tab.Child;
                text.Foreground = DarkUi.Res(shown ? "AccentText" : hover ? "SidebarTextActive" : "SidebarText");
                text.Opacity = _book.Sheets[index].Hidden && !shown ? 0.55 : 1;
            }
        }

        /// <summary>シートを見せる。まだ読んでいなければ、裏で読んでから（大きなシートは時間がかかる）。</summary>
        private void Select(int index)
        {
            if (index < 0 || index >= _book.Sheets.Count || index == _index && _loading < 0) return;
            _loading = index;
            PaintTabs();
            ((FrameworkElement)_tabs.Children[index]).BringIntoView();   // 一覧やキーで選んだシートのタブを、見える所へ送る
            ShowNote("読んでいます…");
            Task.Run(() =>
            {
                XlsxSheet sheet = null;
                string problem = null;
                try
                {
                    lock (_book) sheet = _book.Sheet(index);
                }
                catch (XlsxProblem ex)
                {
                    problem = ex.Message;
                }
                catch (Exception ex)
                {
                    problem = "シートを読めませんでした（" + ex.Message + "）";
                }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_loading != index) return;   // 読んでいる間に、ほかのシートを押した
                    _loading = -1;
                    if (sheet == null)
                    {
                        // 読めなかったシートは空で見せ、わけを出す（ほかのシートは見られる）
                        _index = index;
                        _sheet = null;
                        PaintTabs();
                        ShowNote(problem + "　上の「Excel で開き直す」で、Excel で開けます");
                        Tell(problem);
                        _surface.InvalidateVisual();
                        return;
                    }
                    Show(index, sheet);
                }));
            });
        }

        private void ShowNote(string text)
        {
            _note.Text = text ?? string.Empty;
            _note.Visibility = text != null ? Visibility.Visible : Visibility.Collapsed;
            _surface.Visibility = text != null ? Visibility.Hidden : Visibility.Visible;
        }

        private void Show(int index, XlsxSheet sheet)
        {
            _index = index;
            _sheet = sheet;
            _texts.Clear();
            _images.Clear();
            ShowNote(null);
            // 出す範囲: 中身のある範囲と図形の端に、少し余白を足す
            var shapesRight = sheet.Shapes.Count > 0 ? sheet.Shapes.Max(shape => shape.X + shape.Width) : 0;
            var shapesBottom = sheet.Shapes.Count > 0 ? sheet.Shapes.Max(shape => shape.Y + shape.Height) : 0;
            _columns = Math.Min(XlsxFile.MaxColumns, Math.Max(26, sheet.Columns + 8));
            _rows = Math.Min(XlsxFile.MaxRows, Math.Max(100, sheet.Rows + 40));
            Measure(shapesRight, shapesBottom);
            _headerWidth = Math.Max(46, 14 + _rows.ToString(CultureInfo.InvariantCulture).Length * 8);
            _scrollX = _scrollY = 0;
            _row = _column = _extentRow = _extentColumn = 0;
            PaintTabs();
            UpdateScrollBars();
            _surface.InvalidateVisual();
            ShowCell();
        }

        /// <summary>列の左・行の上までのピクセルを並べる。図形が端より先にあれば、そこまで列・行を足す。</summary>
        private void Measure(double shapesRight, double shapesBottom)
        {
            var sheet = _sheet;
            while (_columns < XlsxFile.MaxColumns && _columns < 2000)
            {
                double total = 0;
                for (var c = 0; c < _columns; c++) total += sheet.WidthOf(c);
                if (total >= shapesRight + 40) break;
                _columns = Math.Min(XlsxFile.MaxColumns, _columns + 10);
            }
            _left = new double[_columns + 1];
            for (var c = 0; c < _columns; c++) _left[c + 1] = _left[c] + sheet.WidthOf(c);
            while (true)
            {
                _top = new double[_rows + 1];
                for (var r = 0; r < _rows; r++) _top[r + 1] = _top[r] + sheet.HeightOf(r);
                if (_top[_rows] >= shapesBottom + 40 || _rows >= XlsxFile.MaxRows || _rows >= 200000) break;
                _rows = Math.Min(XlsxFile.MaxRows, _rows + 100);
            }
        }

        // ---------------------------------------------------------------
        // 送る
        // ---------------------------------------------------------------

        private double ViewWidth
        {
            get { return Math.Max(0, _surface.ActualWidth - _headerWidth); }
        }

        private double ViewHeight
        {
            get { return Math.Max(0, _surface.ActualHeight - HeaderHeight); }
        }

        private void UpdateScrollBars()
        {
            if (_sheet == null || _left == null) return;
            _scrolling = true;
            try
            {
                var maxX = Math.Max(0, _left[_columns] - ViewWidth + 40);
                var maxY = Math.Max(0, _top[_rows] - ViewHeight + 40);
                _scrollX = Math.Max(0, Math.Min(_scrollX, maxX));
                _scrollY = Math.Max(0, Math.Min(_scrollY, maxY));
                _horizontal.Maximum = maxX;
                _horizontal.ViewportSize = Math.Max(1, ViewWidth);
                _horizontal.LargeChange = Math.Max(1, ViewWidth * 0.9);
                _horizontal.SmallChange = 64;
                _horizontal.Value = _scrollX;
                _vertical.Maximum = maxY;
                _vertical.ViewportSize = Math.Max(1, ViewHeight);
                _vertical.LargeChange = Math.Max(1, ViewHeight * 0.9);
                _vertical.SmallChange = 20;
                _vertical.Value = _scrollY;
            }
            finally
            {
                _scrolling = false;
            }
        }

        private void ScrollTo(double x, double y)
        {
            _scrollX = x;
            _scrollY = y;
            UpdateScrollBars();
            _surface.InvalidateVisual();
        }

        private void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (_sheet == null) return;
            e.Handled = true;
            var step = -e.Delta / 120.0 * 3;
            if (Keyboard.Modifiers == ModifierKeys.Shift) ScrollTo(_scrollX + step * 64, _scrollY);
            else ScrollTo(_scrollX, _scrollY + step * Math.Max(16, _sheet.DefaultHeight));
        }

        /// <summary>その位置（面の上の点）の行・列（見出しの上なら -1）。範囲の外は端に寄せる。</summary>
        private void Locate(Point point, out int row, out int column)
        {
            row = point.Y < HeaderHeight ? -1 : Find(_top, _rows, point.Y - HeaderHeight + _scrollY);
            column = point.X < _headerWidth ? -1 : Find(_left, _columns, point.X - _headerWidth + _scrollX);
        }

        /// <summary>その場所を含む行・列（幅 0 の隠した行・列は選ばない）。</summary>
        private static int Find(double[] edges, int count, double at)
        {
            if (at <= 0) return 0;
            if (at >= edges[count]) return count - 1;
            int low = 0, high = count - 1;
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (edges[middle] <= at) low = middle;
                else high = middle - 1;
            }
            return low;
        }

        // ---------------------------------------------------------------
        // 選ぶ・写す
        // ---------------------------------------------------------------

        /// <summary>そのセルが結合の中なら、結合（無ければ null）。</summary>
        private XlsxMerge MergeAt(int row, int column)
        {
            foreach (var merge in _sheet.Merges)
                if (row >= merge.Row && row <= merge.LastRow && column >= merge.Column && column <= merge.LastColumn) return merge;
            return null;
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            _surface.Focus();
            if (_sheet == null) return;
            var point = e.GetPosition(_surface);
            // 列の見出しの境目: 幅を変える（見るためだけ。ファイルは変えない）
            if (point.Y < HeaderHeight && point.X >= _headerWidth)
            {
                var edge = EdgeAt(point.X);
                if (edge >= 0)
                {
                    _resizing = edge;
                    _resizeFrom = point.X;
                    _resizeWidth = _left[edge + 1] - _left[edge];
                    _surface.CaptureMouse();
                    e.Handled = true;
                    return;
                }
            }
            int row, column;
            Locate(point, out row, out column);
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (row < 0 && column < 0)
            {
                // 左上の角: 全部
                _row = _column = 0;
                _extentRow = _rows - 1;
                _extentColumn = _columns - 1;
            }
            else if (row < 0)
            {
                if (!shift) _column = column;
                _row = 0;
                _extentRow = _rows - 1;
                _extentColumn = column;
            }
            else if (column < 0)
            {
                if (!shift) _row = row;
                _column = 0;
                _extentColumn = _columns - 1;
                _extentRow = row;
            }
            else
            {
                var merge = MergeAt(row, column);
                if (merge != null && !shift)
                {
                    row = merge.Row;
                    column = merge.Column;
                }
                if (!shift)
                {
                    _row = row;
                    _column = column;
                }
                _extentRow = row;
                _extentColumn = column;
                _dragging = true;
                _surface.CaptureMouse();
            }
            e.Handled = true;
            _surface.InvalidateVisual();
            ShowCell();
        }

        /// <summary>列の見出しの上で、境目（その左の列の番号）に近ければその列。遠ければ -1。</summary>
        private int EdgeAt(double x)
        {
            var at = x - _headerWidth + _scrollX;
            var column = Find(_left, _columns, at);
            if (at - _left[column] <= 4 && column > 0) return column - 1;
            if (_left[column + 1] - at <= 4) return column;
            return -1;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_sheet == null) return;
            var point = e.GetPosition(_surface);
            if (_resizing >= 0)
            {
                var width = Math.Max(8, Math.Min(1200, _resizeWidth + point.X - _resizeFrom));
                _sheet.Widths[_resizing] = Math.Round(width);
                for (var c = _resizing; c < _columns; c++) _left[c + 1] = _left[c] + _sheet.WidthOf(c);
                _texts.Clear();
                UpdateScrollBars();
                _surface.InvalidateVisual();
                return;
            }
            _surface.Cursor = point.Y < HeaderHeight && point.X >= _headerWidth && EdgeAt(point.X) >= 0 ? Cursors.SizeWE : Cursors.Arrow;
            if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
            int row, column;
            Locate(point, out row, out column);
            row = Math.Max(0, row);
            column = Math.Max(0, column);
            if (row == _extentRow && column == _extentColumn) return;
            _extentRow = row;
            _extentColumn = column;
            Reveal(row, column);
            _surface.InvalidateVisual();
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            _dragging = false;
            _resizing = -1;
            if (_surface.IsMouseCaptured) _surface.ReleaseMouseCapture();
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && (e.Key == Key.PageUp || e.Key == Key.PageDown))
            {
                Step(e.Key == Key.PageUp ? -1 : 1);
                e.Handled = true;
                return;
            }
            if (_sheet == null) return;
            var control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (control && e.Key == Key.C)
            {
                Copy();
                e.Handled = true;
                return;
            }
            if (control && e.Key == Key.A)
            {
                _row = _column = 0;
                _extentRow = Math.Max(0, _sheet.Rows - 1);
                _extentColumn = Math.Max(0, _sheet.Columns - 1);
                _surface.InvalidateVisual();
                e.Handled = true;
                return;
            }
            var row = shift ? _extentRow : _row;
            var column = shift ? _extentColumn : _column;
            var page = Math.Max(1, (int)(ViewHeight / Math.Max(8, _sheet.DefaultHeight)) - 1);
            switch (e.Key)
            {
                case Key.Up: row = Step(row, -1, false); break;
                case Key.Down: row = Step(row, 1, false); break;
                case Key.Left: column = Step(column, -1, true); break;
                case Key.Right: column = Step(column, 1, true); break;
                case Key.PageUp: row = Math.Max(0, row - page); break;
                case Key.PageDown: row = Math.Min(_rows - 1, row + page); break;
                case Key.Home:
                    column = 0;
                    if (control) row = 0;
                    break;
                case Key.End:
                    if (control)
                    {
                        row = Math.Max(0, _sheet.Rows - 1);
                        column = Math.Max(0, _sheet.Columns - 1);
                    }
                    else column = Math.Max(0, _sheet.Columns - 1);
                    break;
                default: return;
            }
            e.Handled = true;
            // 結合の中へ入ったら、その先へ進めるよう、結合の端まで飛ぶ
            if (!shift)
            {
                var merge = MergeAt(row, column);
                if (merge != null)
                {
                    if (e.Key == Key.Down && row > merge.Row && _row >= merge.Row && _row <= merge.LastRow) row = Math.Min(_rows - 1, merge.LastRow + 1);
                    else if (e.Key == Key.Right && column > merge.Column && _column >= merge.Column && _column <= merge.LastColumn) column = Math.Min(_columns - 1, merge.LastColumn + 1);
                    merge = MergeAt(row, column);
                    if (merge != null)
                    {
                        row = merge.Row;
                        column = merge.Column;
                    }
                }
                _row = row;
                _column = column;
            }
            _extentRow = row;
            _extentColumn = column;
            Reveal(row, column);
            _surface.InvalidateVisual();
            ShowCell();
        }

        /// <summary>隣の行・列へ（隠してあるものは飛ばす）。</summary>
        private int Step(int at, int by, bool column)
        {
            var count = column ? _columns : _rows;
            var edges = column ? _left : _top;
            var next = at + by;
            while (next >= 0 && next < count && edges[next + 1] - edges[next] <= 0) next += by;
            return next < 0 || next >= count ? at : next;
        }

        /// <summary>そのセルが見える所まで送る。</summary>
        private void Reveal(int row, int column)
        {
            var x = _scrollX;
            var y = _scrollY;
            if (_left[column] < x) x = _left[column];
            else if (_left[column + 1] > x + ViewWidth) x = Math.Min(_left[column], _left[column + 1] - ViewWidth);
            if (_top[row] < y) y = _top[row];
            else if (_top[row + 1] > y + ViewHeight) y = Math.Min(_top[row], _top[row + 1] - ViewHeight);
            if (x != _scrollX || y != _scrollY) ScrollTo(x, y);
        }

        public static string CellName(int row, int column)
        {
            return XlsxFile.ColumnName(column) + (row + 1).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>上の段と下の知らせの行に、選んだセルを出す。</summary>
        private void ShowCell()
        {
            if (_sheet == null) return;
            var text = _sheet.TextAt(_row, _column);
            var formula = _sheet.FormulaAt(_row, _column);
            _address.Text = CellName(_row, _column);
            _content.Text = formula != null ? formula + "　→　" + text : text;
            Tell(null);
        }

        private void Tell(string problem)
        {
            var handler = Status;
            if (handler == null) return;
            if (problem != null || _sheet == null)
            {
                handler(problem ?? string.Empty);
                return;
            }
            var shapes = _sheet.Shapes.Count;
            handler("シート「" + _sheet.Name + "」 " + _sheet.Rows.ToString("N0", CultureInfo.InvariantCulture) + " 行 × " + _sheet.Columns.ToString("N0", CultureInfo.InvariantCulture) + " 列"
                    + (shapes > 0 ? "・図形 " + shapes + " 個" : string.Empty) + "　読むだけ（書き換えるなら「Excel で開き直す」）");
        }

        /// <summary>選んだ範囲を、タブ区切りの字でクリップボードに写す（Excel・表エディタに貼れる形。中身のある範囲まで）。</summary>
        private void Copy()
        {
            var top = Math.Min(_row, _extentRow);
            var bottom = Math.Min(Math.Max(_row, _extentRow), Math.Max(top, _sheet.Rows - 1));
            var left = Math.Min(_column, _extentColumn);
            var right = Math.Min(Math.Max(_column, _extentColumn), Math.Max(left, _sheet.Columns - 1));
            if ((long)(bottom - top + 1) * (right - left + 1) > 2000000)
            {
                Tell("範囲が広すぎて写せません（200 万セルまで）");
                return;
            }
            var text = new StringBuilder();
            for (var row = top; row <= bottom; row++)
            {
                for (var column = left; column <= right; column++)
                {
                    if (column > left) text.Append('\t');
                    var value = _sheet.TextAt(row, column);
                    if (value.IndexOfAny(new[] { '\t', '\n', '"' }) >= 0) value = "\"" + value.Replace("\"", "\"\"") + "\"";
                    text.Append(value);
                }
                if (bottom > top) text.Append("\r\n");
            }
            try
            {
                Clipboard.SetDataObject(text.ToString(), true);
            }
            catch (Exception)
            {
                Tell("クリップボードに写せませんでした（ほかのアプリが使っています）");
            }
        }

        // ---------------------------------------------------------------
        // 描く
        // ---------------------------------------------------------------

        private Brush BrushOf(string color, Brush fallback)
        {
            if (color == null) return fallback;
            Brush brush;
            if (_brushes.TryGetValue(color, out brush)) return brush;
            try
            {
                brush = Frozen((Color)ColorConverter.ConvertFromString(color));
            }
            catch (Exception)
            {
                brush = fallback;
            }
            _brushes[color] = brush;
            return brush;
        }

        private double Snap(double value)
        {
            return Math.Round(value * _dip) / _dip;
        }

        private FormattedText TextOf(string text, int styleIndex, XlsxStyle style, double wrapWidth)
        {
            var key = ValueTuple.Create(text, styleIndex, (int)wrapWidth);
            FormattedText made;
            if (_texts.TryGetValue(key, out made)) return made;
            if (_texts.Count > CacheLimit) _texts.Clear();
            // とても長い字は、見える分だけ作る（1 つのセルに数万字あると、作るだけで止まる）
            var shown = text.Length > 2000 ? text.Substring(0, 2000) : text;
            made = new FormattedText(shown, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Faces[(style.Bold ? 1 : 0) + (style.Italic ? 2 : 0)],
                Math.Max(1, style.Size * 96 / 72), BrushOf(style.Color, Ink), _dip);
            if (wrapWidth > 0) made.MaxTextWidth = Math.Max(1, wrapWidth);
            if (style.Underline || style.Strike)
            {
                var decorations = new TextDecorationCollection();
                if (style.Underline) decorations.Add(TextDecorations.Underline);
                if (style.Strike) decorations.Add(TextDecorations.Strikethrough);
                made.SetTextDecorations(decorations);
            }
            _texts[key] = made;
            return made;
        }

        private void Render(DrawingContext dc)
        {
            var width = _surface.ActualWidth;
            var height = _surface.ActualHeight;
            dc.DrawRectangle(Paper, null, new Rect(0, 0, width, height));
            var sheet = _sheet;
            if (sheet == null || _left == null) return;

            var firstRow = Find(_top, _rows, _scrollY);
            var lastRow = Find(_top, _rows, _scrollY + ViewHeight);
            var firstColumn = Find(_left, _columns, _scrollX);
            var lastColumn = Find(_left, _columns, _scrollX + ViewWidth);
            Func<int, double> x = column => Snap(_headerWidth + _left[column] - _scrollX);
            Func<int, double> y = row => Snap(HeaderHeight + _top[row] - _scrollY);

            dc.PushClip(new RectangleGeometry(new Rect(_headerWidth, HeaderHeight, Math.Max(0, width - _headerWidth), Math.Max(0, height - HeaderHeight))));

            // 見えている結合（中のセルは、左上のセルが代わりに描く）
            var merges = new List<XlsxMerge>();
            foreach (var merge in sheet.Merges)
                if (merge.LastRow >= firstRow && merge.Row <= lastRow && merge.LastColumn >= firstColumn && merge.Column <= lastColumn) merges.Add(merge);
            var covered = new Dictionary<long, XlsxMerge>();
            foreach (var merge in merges)
                for (var r = Math.Max(merge.Row, firstRow); r <= Math.Min(merge.LastRow, lastRow); r++)
                    for (var c = Math.Max(merge.Column, firstColumn); c <= Math.Min(merge.LastColumn, lastColumn); c++)
                        covered[((long)r << 20) | (uint)c] = merge;

            // 枠線
            if (sheet.GridLines)
            {
                for (var r = firstRow; r <= lastRow + 1 && r <= _rows; r++) dc.DrawRectangle(GridBrush, null, new Rect(_headerWidth, y(r) - 1 / _dip, Math.Max(0, Math.Min(width, x(_columns)) - _headerWidth), 1 / _dip));
                for (var c = firstColumn; c <= lastColumn + 1 && c <= _columns; c++) dc.DrawRectangle(GridBrush, null, new Rect(x(c) - 1 / _dip, HeaderHeight, 1 / _dip, Math.Max(0, Math.Min(height, y(_rows)) - HeaderHeight)));
            }

            // 塗り（結合は、左上のセルの塗りで全体を。塗りが無くても、中の枠線を消すために紙の色で塗る）
            for (var r = firstRow; r <= lastRow; r++)
            {
                XlsxRow cells;
                if (!sheet.Cells.TryGetValue(r, out cells) || _top[r + 1] - _top[r] <= 0) continue;
                var at = Array.BinarySearch(cells.Columns, firstColumn);
                if (at < 0) at = ~at;
                for (; at < cells.Columns.Length && cells.Columns[at] <= lastColumn; at++)
                {
                    var c = cells.Columns[at];
                    if (covered.ContainsKey(((long)r << 20) | (uint)c)) continue;
                    var fill = _book.StyleOf(cells.Styles[at]).Fill;
                    if (fill != null) dc.DrawRectangle(BrushOf(fill, Paper), null, new Rect(x(c), y(r), Math.Max(0, x(c + 1) - x(c)), Math.Max(0, y(r + 1) - y(r))));
                }
            }
            foreach (var merge in merges)
            {
                var style = StyleAt(merge.Row, merge.Column);
                var rect = MergeRect(merge, x, y);
                dc.DrawRectangle(BrushOf(style.Fill, Paper), null, sheet.GridLines && style.Fill == null ? new Rect(rect.X, rect.Y, Math.Max(0, rect.Width - 1 / _dip), Math.Max(0, rect.Height - 1 / _dip)) : rect);
            }

            // 罫線
            for (var r = firstRow; r <= lastRow; r++)
            {
                XlsxRow cells;
                if (!sheet.Cells.TryGetValue(r, out cells) || _top[r + 1] - _top[r] <= 0) continue;
                var at = Array.BinarySearch(cells.Columns, firstColumn);
                if (at < 0) at = ~at;
                for (; at < cells.Columns.Length && cells.Columns[at] <= lastColumn; at++)
                {
                    var c = cells.Columns[at];
                    var style = _book.StyleOf(cells.Styles[at]);
                    if (style.Border[0] == null && style.Border[1] == null && style.Border[2] == null && style.Border[3] == null) continue;
                    // 結合の中のセルは、結合の外側の辺だけを描く（Excel と同じ。中の辺の罫線は、ファイルに残っていても見えない。前は全部描いて、結合の中に線が残った）
                    XlsxMerge inside;
                    covered.TryGetValue(((long)r << 20) | (uint)c, out inside);
                    DrawBorders(dc, style, new Rect(x(c), y(r), Math.Max(0, x(c + 1) - x(c)), Math.Max(0, y(r + 1) - y(r))),
                        inside == null || c == inside.Column, inside == null || r == inside.Row, inside == null || c == inside.LastColumn, inside == null || r == inside.LastRow);
                }
            }

            // 字
            for (var r = firstRow; r <= lastRow; r++)
            {
                XlsxRow cells;
                if (!sheet.Cells.TryGetValue(r, out cells) || _top[r + 1] - _top[r] <= 0) continue;
                // 左へはみ出す字（右寄せ）・右へはみ出す字（左寄せ）があるので、見えている範囲の少し外のセルも見る
                for (var at = 0; at < cells.Columns.Length; at++)
                {
                    var c = cells.Columns[at];
                    if (c > lastColumn) break;
                    var text = cells.Texts[at];
                    if (string.IsNullOrEmpty(text) || covered.ContainsKey(((long)r << 20) | (uint)c) || _left[c + 1] - _left[c] <= 0) continue;
                    var style = _book.StyleOf(cells.Styles[at]);
                    var align = style.Align == 'g' ? (cells.Numeric[at] ? 'r' : 'l') : style.Align;
                    var cell = new Rect(x(c), y(r), Math.Max(0, x(c + 1) - x(c)), Math.Max(0, y(r + 1) - y(r)));
                    var clip = cell;
                    if (!style.Wrap && !cells.Numeric[at] && align == 'l')
                    {
                        // 左寄せの字は、右の空のセルへはみ出して見える（Excel と同じ）。次に字のあるセル・結合の手前まで
                        var limit = at + 1 < cells.Columns.Length ? NextFilled(cells, at + 1) : _columns;
                        var until = Math.Min(limit, lastColumn + 1);
                        for (var n = c + 1; n < until; n++)
                            if (covered.ContainsKey(((long)r << 20) | (uint)n)) { until = n; break; }
                        if (until > c + 1) clip = new Rect(cell.X, cell.Y, Math.Max(0, x(until) - cell.X), cell.Height);
                    }
                    if (c < firstColumn && clip.Right <= _headerWidth) continue;
                    DrawText(dc, text, cells.Styles[at], style, align, cell, clip);
                }
            }
            foreach (var merge in merges)
            {
                XlsxRow cells;
                if (!sheet.Cells.TryGetValue(merge.Row, out cells)) continue;
                var at = cells.Find(merge.Column);
                if (at < 0 || string.IsNullOrEmpty(cells.Texts[at])) continue;
                var style = _book.StyleOf(cells.Styles[at]);
                var rect = MergeRect(merge, x, y);
                DrawText(dc, cells.Texts[at], cells.Styles[at], style, style.Align == 'g' ? (cells.Numeric[at] ? 'r' : 'l') : style.Align, rect, rect);
            }
            // 結合の右下のセルがファイルに無い（左上のセルにだけ書式を持たせた作り）ときは、左上のセルの罫線で全体を囲む
            foreach (var merge in merges)
            {
                if (merge.LastRow == merge.Row && merge.LastColumn == merge.Column) continue;
                XlsxRow last;
                if (sheet.Cells.TryGetValue(merge.LastRow, out last) && last.Find(merge.LastColumn) >= 0) continue;
                var style = StyleAt(merge.Row, merge.Column);
                if (style.Border.Any(each => each != null)) DrawBorders(dc, style, MergeRect(merge, x, y), true, true, true, true);
            }

            // 図形（セルの上に重なる）
            foreach (var shape in sheet.Shapes) DrawShape(dc, shape);

            // 選んだ範囲
            var top = Math.Min(_row, _extentRow);
            var bottom = Math.Max(_row, _extentRow);
            var left = Math.Min(_column, _extentColumn);
            var right = Math.Max(_column, _extentColumn);
            var active = MergeAt(_row, _column);
            if (active != null)
            {
                top = Math.Min(top, active.Row);
                bottom = Math.Max(bottom, active.LastRow);
                left = Math.Min(left, active.Column);
                right = Math.Max(right, active.LastColumn);
            }
            bottom = Math.Min(bottom, _rows - 1);
            right = Math.Min(right, _columns - 1);
            var selection = new Rect(x(left), y(top), Math.Max(0, x(right + 1) - x(left)), Math.Max(0, y(bottom + 1) - y(top)));
            if (top != bottom || left != right) dc.DrawRectangle(SelectionFill, null, selection);
            var accent = DarkUi.Res("AccentBrush");
            dc.DrawRectangle(null, new Pen(accent, 2), new Rect(selection.X, selection.Y, Math.Max(0, selection.Width - 1), Math.Max(0, selection.Height - 1)));
            dc.Pop();

            // 見出し（列の字・行の番号）
            var headBack = DarkUi.Res("SidebarBackground");
            var headLine = DarkUi.Res("FrameBorder");
            var headText = DarkUi.Res("SidebarText");
            var headOn = DarkUi.Res("AccentFill");
            var face = Faces[0];
            dc.DrawRectangle(headBack, null, new Rect(0, 0, width, HeaderHeight));
            dc.DrawRectangle(headBack, null, new Rect(0, 0, _headerWidth, height));
            dc.PushClip(new RectangleGeometry(new Rect(_headerWidth, 0, Math.Max(0, width - _headerWidth), HeaderHeight)));
            for (var c = firstColumn; c <= lastColumn; c++)
            {
                var w = x(c + 1) - x(c);
                if (w <= 0) continue;
                if (c >= left && c <= right) dc.DrawRectangle(headOn, null, new Rect(x(c), 0, w, HeaderHeight));
                dc.DrawRectangle(headLine, null, new Rect(x(c + 1) - 1 / _dip, 0, 1 / _dip, HeaderHeight));
                var name = new FormattedText(XlsxFile.ColumnName(c), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 11, headText, _dip);
                if (name.Width <= w) dc.DrawText(name, new Point(x(c) + (w - name.Width) / 2, (HeaderHeight - name.Height) / 2));
            }
            dc.Pop();
            dc.PushClip(new RectangleGeometry(new Rect(0, HeaderHeight, _headerWidth, Math.Max(0, height - HeaderHeight))));
            for (var r = firstRow; r <= lastRow; r++)
            {
                var h = y(r + 1) - y(r);
                if (h <= 0) continue;
                if (r >= top && r <= bottom) dc.DrawRectangle(headOn, null, new Rect(0, y(r), _headerWidth, h));
                dc.DrawRectangle(headLine, null, new Rect(0, y(r + 1) - 1 / _dip, _headerWidth, 1 / _dip));
                var name = new FormattedText((r + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 11, headText, _dip);
                if (name.Height <= h + 2) dc.DrawText(name, new Point((_headerWidth - name.Width) / 2, y(r) + (h - name.Height) / 2));
            }
            dc.Pop();
            dc.DrawRectangle(headLine, null, new Rect(0, HeaderHeight - 1 / _dip, width, 1 / _dip));
            dc.DrawRectangle(headLine, null, new Rect(_headerWidth - 1 / _dip, 0, 1 / _dip, height));
        }

        private static int NextFilled(XlsxRow cells, int from)
        {
            for (var at = from; at < cells.Columns.Length; at++)
                if (!string.IsNullOrEmpty(cells.Texts[at])) return cells.Columns[at];
            return int.MaxValue;
        }

        private XlsxStyle StyleAt(int row, int column)
        {
            XlsxRow cells;
            if (!_sheet.Cells.TryGetValue(row, out cells)) return XlsxFile.Plain;
            var at = cells.Find(column);
            return at < 0 ? XlsxFile.Plain : _book.StyleOf(cells.Styles[at]);
        }

        private Rect MergeRect(XlsxMerge merge, Func<int, double> x, Func<int, double> y)
        {
            var lastColumn = Math.Min(merge.LastColumn + 1, _columns);
            var lastRow = Math.Min(merge.LastRow + 1, _rows);
            var column = Math.Min(merge.Column, _columns);
            var row = Math.Min(merge.Row, _rows);
            return new Rect(x(column), y(row), Math.Max(0, x(lastColumn) - x(column)), Math.Max(0, y(lastRow) - y(row)));
        }

        private void DrawBorders(DrawingContext dc, XlsxStyle style, Rect rect, bool left, bool top, bool right, bool bottom)
        {
            var thin = 1 / _dip;
            if (left && style.Border[0] != null) { var w = style.Thick[0] ? 2 : thin; dc.DrawRectangle(BrushOf(style.Border[0], Ink), null, new Rect(rect.X - thin, rect.Y - thin, w, rect.Height + thin)); }
            if (top && style.Border[1] != null) { var w = style.Thick[1] ? 2 : thin; dc.DrawRectangle(BrushOf(style.Border[1], Ink), null, new Rect(rect.X - thin, rect.Y - thin, rect.Width + thin, w)); }
            if (right && style.Border[2] != null) { var w = style.Thick[2] ? 2 : thin; dc.DrawRectangle(BrushOf(style.Border[2], Ink), null, new Rect(rect.Right - w, rect.Y - thin, w, rect.Height + thin)); }
            if (bottom && style.Border[3] != null) { var w = style.Thick[3] ? 2 : thin; dc.DrawRectangle(BrushOf(style.Border[3], Ink), null, new Rect(rect.X - thin, rect.Bottom - w, rect.Width + thin, w)); }
        }

        private void DrawText(DrawingContext dc, string text, int styleIndex, XlsxStyle style, char align, Rect cell, Rect clip)
        {
            if (cell.Width <= 0 || cell.Height <= 0) return;
            var made = TextOf(text, styleIndex, style, style.Wrap ? cell.Width - Pad * 2 : 0);
            var left = align == 'c' ? cell.X + (cell.Width - made.Width) / 2 : align == 'r' ? cell.Right - Pad - made.Width : cell.X + Pad;
            // 折り返す字は、幅の中で寄せる
            if (style.Wrap)
            {
                made.TextAlignment = align == 'c' ? TextAlignment.Center : align == 'r' ? TextAlignment.Right : TextAlignment.Left;
                left = cell.X + Pad;
            }
            var top = style.VAlign == 't' ? cell.Y + 1 : style.VAlign == 'c' ? cell.Y + (cell.Height - made.Height) / 2 : cell.Bottom - made.Height - 1;
            if (top < cell.Y) top = cell.Y;   // 高さに入り切らない字は、上から見せる
            dc.PushClip(new RectangleGeometry(clip));
            dc.DrawText(made, new Point(Snap(left), Snap(top)));
            dc.Pop();
        }

        private void DrawShape(DrawingContext dc, XlsxShape shape)
        {
            var rect = new Rect(_headerWidth + shape.X - _scrollX, HeaderHeight + shape.Y - _scrollY, shape.Width, shape.Height);
            if (rect.Right < _headerWidth - 20 || rect.Bottom < HeaderHeight - 20 || rect.X > _surface.ActualWidth + 20 || rect.Y > _surface.ActualHeight + 20) return;
            var pen = shape.Line != null ? new Pen(BrushOf(shape.Line, Ink), shape.LineWidth) : null;
            if (pen != null && shape.Dash) pen.DashStyle = DashStyles.Dash;
            if (shape.Kind == "line")
            {
                var from = new Point(_headerWidth + shape.X1 - _scrollX, HeaderHeight + shape.Y1 - _scrollY);
                var to = new Point(_headerWidth + shape.X2 - _scrollX, HeaderHeight + shape.Y2 - _scrollY);
                if (pen == null) pen = new Pen(Ink, 1);
                dc.DrawLine(pen, from, to);
                var solid = new Pen(pen.Brush, pen.Thickness);
                if (shape.ArrowEnd) DrawArrow(dc, solid, to, from);
                if (shape.ArrowStart) DrawArrow(dc, solid, from, to);
                return;
            }
            if (shape.Kind == "image" && shape.Image != null)
            {
                ImageSource image;
                if (!_images.TryGetValue(shape, out image))
                {
                    try
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.StreamSource = new MemoryStream(shape.Image);
                        bitmap.EndInit();
                        bitmap.Freeze();
                        image = bitmap;
                    }
                    catch (Exception)
                    {
                        image = null;
                    }
                    _images[shape] = image;
                }
                if (image != null)
                {
                    dc.DrawImage(image, rect);
                    return;
                }
                pen = new Pen(GridBrush, 1);
            }
            var fill = shape.Fill != null ? BrushOf(shape.Fill, Paper) : null;
            if (shape.Kind == "ellipse") dc.DrawEllipse(fill, pen, new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), rect.Width / 2, rect.Height / 2);
            else if (shape.Kind == "round")
            {
                var radius = Math.Min(rect.Width, rect.Height) / 6;
                dc.DrawRoundedRectangle(fill, pen, rect, radius, radius);
            }
            else dc.DrawRectangle(fill, pen, rect);
            var text = shape.Kind == "image" ? "画像（読めない形）" : shape.Text;
            if (string.IsNullOrEmpty(text) || rect.Width < 4 || rect.Height < 4) return;
            var made = new FormattedText(text.Length > 4000 ? text.Substring(0, 4000) : text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Faces[0],
                Math.Max(1, shape.TextSize * 96 / 72), BrushOf(shape.TextColor, Ink), _dip);
            made.MaxTextWidth = Math.Max(1, rect.Width - 8);
            made.TextAlignment = shape.Align == 'c' ? TextAlignment.Center : shape.Align == 'r' ? TextAlignment.Right : TextAlignment.Left;
            var top = shape.VAlign == 'c' ? rect.Y + (rect.Height - made.Height) / 2 : shape.VAlign == 'b' ? rect.Bottom - made.Height - 4 : rect.Y + 4;
            dc.PushClip(new RectangleGeometry(new Rect(rect.X, rect.Y, rect.Width, Math.Max(rect.Height, 0))));
            dc.DrawText(made, new Point(rect.X + 4, Math.Max(rect.Y, top)));
            dc.Pop();
        }

        private static void DrawArrow(DrawingContext dc, Pen pen, Point tip, Point from)
        {
            var direction = tip - from;
            if (direction.Length < 0.5) return;
            direction.Normalize();
            var normal = new Vector(-direction.Y, direction.X);
            var size = 6 + pen.Thickness * 2;
            var figure = new PathFigure { StartPoint = tip, IsClosed = true, IsFilled = true };
            figure.Segments.Add(new LineSegment(tip - direction * size + normal * size * 0.45, true));
            figure.Segments.Add(new LineSegment(tip - direction * size - normal * size * 0.45, true));
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            dc.DrawGeometry(pen.Brush, null, geometry);
        }
    }
}
