using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DrawingEditor
{
    /// <summary>
    /// 図に置く表（図形の 1 つ。Kinds.Table。2026-12-14。利用者の希望: 表のオブジェクトを挿入して、その中で罫線・塗り・字の色・行と列の幅を変えたい。
    /// 初めは図の背景をまるごと Excel のようなセルにしたが、印象が違ったのでやめた）。表の中身と決まりは CellTable、描くのは CellTableRenderer。
    /// ・表は、ほかの図形と同じく、ドラッグで動かし、つまみで大きさを変える（列の幅・行の高さが同じ割合で伸び縮みする）
    /// ・表を動かさずに押すと、押したセルを選ぶ（ドラッグか Shift で範囲）。そのまま打つと字が入る（F2・ダブルクリックで打ち直す。Enter で下へ、Tab で右へ、
    ///   Alt+Enter でセルの中の改行）。いちばん最後のセルで Tab を押すと、行が足される。Esc でセルの選択をやめる（表は選んだまま）
    /// ・セルを選んでいる間は、表の中の境（と右・下の辺）をドラッグして、列の幅・行の高さを変える。表を動かすには、左か上の辺をつかむ（か、Esc のあとでドラッグ）
    /// ・表を選んでいる間は、右と下に「+」が出る。押すと、列・行が 1 つ足される（隣の書式と罫線を引き継ぐ）
    /// ・セルの選択は、その表 1 つだけを選んでいる間だけ（_cellActive なら、_selection はその表 1 つ）
    /// </summary>
    internal sealed partial class DrawingCanvas
    {
        private const double BoundaryGrip = 4;    // 表の境・辺をつかめる距離（画面）
        private const double PlusOffset = 16;     // 「+」を表の辺からどれだけ離すか（画面）
        private const double PlusRadius = 8;

        private static readonly Brush GridLine = Freeze(new SolidColorBrush(Color.FromRgb(0xD5, 0xDA, 0xE2)));    // 罫線の無い所の、セルの区切りの線（画面だけ）
        // 選んでいるセルの枠（Accent と同じ色。partial の別のファイルの static は、初期化の順が決まっていないので、ここで色から作る）
        private static readonly Brush CellAccent = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0x7C, 0xE8)));
        private static readonly Pen CellPen = Freeze(new Pen(CellAccent, 2));
        private static readonly Pen PlusPen = Freeze(new Pen(CellAccent, 1.5));
        private static readonly CellTable NoTable = new CellTable();

        private enum CellMode
        {
            Ready,   // 選んでいるだけ（打つ欄は見えない）
            Enter,   // 打ち始めた（矢印で決めて隣へ移る）
            Edit,    // F2・ダブルクリックで打ち直している（矢印は字の中を動く）
        }

        // 選んでいるセル。(_cellRow, _cellCol) が今のセル（打つ先）、(_cellRow2, _cellCol2) が範囲の反対の端。
        private bool _cellActive;
        private int _cellRow;
        private int _cellCol;
        private int _cellRow2;
        private int _cellCol2;

        private TextBox _cellBox;
        private CellMode _cellMode = CellMode.Ready;
        private bool _cellQuiet;

        // 列の幅・行の高さをドラッグで変えている間。
        private int _sizeIndex;
        private double _sizeOriginal;

        // コピーしたセル（図エディタを閉じても残す。別の図へ貼れるように）。
        private int _tabRow = -1;      // Tab でたどっている行（_tabAtRow・_tabAtCol のセルに Tab で入ったときだけ意味がある）
        private int _tabAtRow = -1;
        private int _tabAtCol = -1;
        private static List<CellData> _cellClipboard;
        private static int _cellClipboardRows;
        private static int _cellClipboardCols;
        private const string CellsFormat = "Tsuzuri.DrawingCells";

        /// <summary>セルの選択・中身が変わった（右の欄の値を合わせる）。</summary>
        public event EventHandler CellsChanged;

        private void InitCells(Canvas overlay)
        {
            _cellBox = new TextBox();
            _cellBox.AcceptsReturn = false;   // Enter は決めて下へ。改行は Alt+Enter
            _cellBox.AcceptsTab = false;
            _cellBox.BorderThickness = new Thickness(0);
            _cellBox.FontFamily = Geometry.Font;
            _cellBox.FocusVisualStyle = null;
            _cellBox.Visibility = Visibility.Collapsed;
            _cellBox.TextChanged += delegate
            {
                // 選んでいるだけのときに字が入った（打ち始めた・日本語の入力が始まった）ら、打つ欄を見せる
                if (_cellQuiet || _cellMode != CellMode.Ready || _cellBox.Text.Length == 0) return;
                _cellMode = CellMode.Enter;
                PlaceCellBox();
                _surface.InvalidateVisual();
            };
            _cellBox.LostKeyboardFocus += delegate { EndCellEdit(true); };
            overlay.Children.Add(_cellBox);

            // セルを選んでいる間に描く面へキーが戻ってきたら（右の欄のボタンを押したあとなど）、打つ欄へ渡す
            GotKeyboardFocus += (sender, e) =>
            {
                if (ReferenceEquals(e.NewFocus, this) && _cellActive && _textShape == null) _cellBox.Focus();
            };
        }

        // =====================================================================
        // 外から使うもの
        // =====================================================================

        public bool HasCellSelection
        {
            get { return _cellActive; }
        }

        /// <summary>選んでいるセルの範囲（結合をまたいでいれば、結合を含むまで広げたもの）。</summary>
        private CellRange CellSelection
        {
            get { return _sheet.Expand(new CellRange(_cellRow, _cellCol, _cellRow2, _cellCol2)); }
        }

        /// <summary>選んでいるセルの呼び名（"B2" か "B2:D4"）。選んでいなければ null。</summary>
        public string CellSelectionName
        {
            get { return _cellActive ? CellSelection.ToString() : null; }
        }

        /// <summary>選んでいるセルで値がそろっていれば、その値。そろっていなければ mixed。</summary>
        private T CellValue<T>(Func<CellData, T> read, T mixed)
        {
            T value;
            return _cellActive && _sheet.Same(CellSelection, read, out value) ? value : mixed;
        }

        /// <summary>塗り。そろっていなければ空の文字。</summary>
        public string CellFill
        {
            get { return CellValue(cell => cell.Fill == null ? null : cell.Fill.ToUpperInvariant(), string.Empty); }
        }

        public string CellColor
        {
            get { return CellValue(cell => cell.Color == null ? null : cell.Color.ToUpperInvariant(), string.Empty); }
        }

        /// <summary>横のそろえ方（left・center・right）。そろっていなければ null。</summary>
        public string CellAlign
        {
            get { return CellValue(cell => cell.Align ?? "left", null); }
        }

        public string CellVAlign
        {
            get { return CellValue(cell => cell.VAlign ?? "middle", null); }
        }

        public bool? CellWrap
        {
            get { return CellValue(cell => (bool?)cell.Wrap, null); }
        }

        public bool? CellBold
        {
            get { return CellValue(cell => (bool?)cell.Bold, null); }
        }

        /// <summary>選んでいる範囲が、ちょうど 1 つの結合か。</summary>
        public bool CellsMerged
        {
            get { return _cellActive && _sheet.IsMergedArea(CellSelection); }
        }

        /// <summary>選んでいるセルの書式を変える（元に戻すの 1 段）。</summary>
        private void FormatCells(Action<CellData> change)
        {
            EditCells(() => _sheet.Format(CellSelection, change));
        }

        /// <summary>セルの表を書き換える。中身が変わったときだけ、元に戻すの 1 段にする（何も変わらない操作で段を増やさない）。</summary>
        private void EditCells(Action edit)
        {
            if (!_cellActive) return;
            EndTextEdit();
            var before = Capture();
            var signature = _sheet.Signature();
            edit();
            if (_sheet.Signature() == signature) return;
            PushSnapshot(before);
            CellsEdited();
        }

        /// <summary>セルを書き換えたあと。</summary>
        private void CellsEdited()
        {
            SyncSelectedTable();
            Changed();
            Raise(CellsChanged);
        }

        public void SetCellFill(string fill)
        {
            if (string.Equals(CellFill, fill == null ? null : fill.ToUpperInvariant(), StringComparison.Ordinal)) return;
            FormatCells(cell => cell.Fill = fill);
        }

        public void SetCellColor(string color)
        {
            if (string.Equals(CellColor, color == null ? null : color.ToUpperInvariant(), StringComparison.Ordinal)) return;
            FormatCells(cell => cell.Color = color);
        }

        public void SetCellAlign(string align)
        {
            if (CellAlign == align) return;
            FormatCells(cell => cell.Align = align == "left" ? null : align);
        }

        public void SetCellVAlign(string align)
        {
            if (CellVAlign == align) return;
            FormatCells(cell => cell.VAlign = align == "middle" ? null : align);
        }

        public void SetCellWrap(bool wrap)
        {
            if (CellWrap == wrap) return;
            FormatCells(cell => cell.Wrap = wrap);
        }

        public void SetCellBold(bool bold)
        {
            if (CellBold == bold) return;
            FormatCells(cell => cell.Bold = bold);
        }

        /// <summary>選んでいる範囲に罫線を引く・消す（width は紙の上の mm）。</summary>
        public void SetCellBorders(BorderKind kind, double width)
        {
            EditCells(() => _sheet.SetBorders(CellSelection, kind, width));
        }

        public void MergeCells()
        {
            if (!_cellActive || CellSelection.IsSingle || CellsMerged) return;
            EndTextEdit();
            PushUndo();
            var range = CellSelection;
            _sheet.Merge(range);
            _cellRow = range.R1;
            _cellCol = range.C1;
            _cellRow2 = range.R2;
            _cellCol2 = range.C2;
            CellsEdited();
        }

        public void UnmergeCells()
        {
            if (!_cellActive || !_sheet.HasMerge(CellSelection)) return;
            EndTextEdit();
            PushUndo();
            _sheet.Unmerge(CellSelection);
            CellsEdited();
        }

        /// <summary>選んでいる範囲の行（rows でなければ列）の数だけ、その手前に足す（insert）か、選んでいる行・列を消す。</summary>
        public void ChangeCellLines(bool rows, bool insert)
        {
            ChangeCellLines(rows, insert, false);
        }

        /// <summary>同じ。after なら、選んでいる範囲の後ろ（下・右）に足す。</summary>
        public void ChangeCellLines(bool rows, bool insert, bool after)
        {
            EndCellEdit(true);
            EditCells(() =>
            {
                var range = CellSelection;
                if (rows && insert) _sheet.InsertRows(after ? range.R2 + 1 : range.R1, range.RowCount);
                else if (rows) _sheet.DeleteRows(range.R1, range.RowCount);
                else if (insert) _sheet.InsertCols(after ? range.C2 + 1 : range.C1, range.ColCount);
                else _sheet.DeleteCols(range.C1, range.ColCount);
                ClampCells();
            });
        }

        /// <summary>
        /// 選んでいる列の幅（rows なら行の高さ）をそろえる（合計を等分する。表の広さは変わらない）。1 列（1 行）だけを選んでいれば、表のすべての列（行）をそろえる。
        /// </summary>
        public void EvenCellLines(bool rows)
        {
            EndCellEdit(true);
            EditCells(() =>
            {
                var range = CellSelection;
                _sheet.Even(rows, rows ? range.R1 : range.C1, rows ? range.R2 : range.C2);
            });
        }

        /// <summary>選んでいるセルの字を消す（書式は残す）。</summary>
        private void ClearCellText()
        {
            if (!_cellActive) return;
            EndCellEdit(false);
            EndTextEdit();
            var before = Capture();
            if (!_sheet.ClearText(CellSelection)) return;
            PushSnapshot(before);
            CellsEdited();
        }

        /// <summary>セルを選んでいるときの、右の欄の寸法。</summary>
        private List<Field> CellFields()
        {
            var area = _sheet.Area(_cellRow, _cellCol);
            return new List<Field>
            {
                MakeField("cw", "列の幅", _sheet.WidthOf(area.C1)),
                MakeField("rh", "行の高さ", _sheet.HeightOf(area.R1)),
                MakeField("csize", "文字（pt）", CellTableRenderer.SizeOf(_sheet.Get(area.R1, area.C1))),
            };
        }

        private void SetCellField(string key, double value)
        {
            if (!Geometry.IsFinite(value) || value <= 0 || value > Geometry.MaxFieldValue) return;
            EditCells(() =>
            {
                var range = CellSelection;
                switch (key)
                {
                    case "cw":
                        for (var c = range.C1; c <= range.C2; c++) _sheet.SetWidth(c, value);
                        break;
                    case "rh":
                        for (var r = range.R1; r <= range.R2; r++) _sheet.SetHeight(r, value);
                        break;
                    case "csize":
                        var size = Math.Max(1, Math.Min(400, value));
                        _sheet.Format(range, cell => cell.Size = Math.Abs(size - Geometry.DefaultTextSize) < 1e-9 ? 0 : size);
                        break;
                }
            });
        }

        // =====================================================================
        // 表
        // =====================================================================

        /// <summary>選んでいるのが表 1 つなら、その表（セルを選んでいてもいなくても）。</summary>
        private Shape SelectedTable
        {
            get { return _selection.Count == 1 && _selection[0].IsTable ? _selection[0] : null; }
        }

        /// <summary>選んでいる表の中身。表を選んでいなければ、空の表（何もしないで済むように）。</summary>
        private CellTable _sheet
        {
            get
            {
                var shape = SelectedTable;
                return shape != null ? shape.Table : NoTable;
            }
        }

        /// <summary>表の中身（列の幅・行と列の数）を変えたあと、図形の右下を合わせる。</summary>
        private void SyncSelectedTable()
        {
            var shape = SelectedTable;
            if (shape != null) shape.SyncTable();
        }

        /// <summary>
        /// 表を置く（道具の「表」）。3 列 × 3 行で、どのセルにも細い罫線。置く所は、見えている面の真ん中。置いたら、左上のセルを選んでおく（そのまま打てる）。
        /// </summary>
        public void InsertTable()
        {
            EndCellEdit(true);
            EndTextEdit();
            if (_gesture != Gesture.None) CancelGesture();
            CurrentTool = Tool.Select;

            var table = new CellTable { ColCount = 3, RowCount = 3, ColWidth = CellTable.DefaultColWidth * Unit, RowHeight = CellTable.DefaultRowHeight * Unit };
            table.SetBorders(table.Bounds, BorderKind.All, CellTable.ThinLine);
            var center = _surface.ActualWidth > 0 ? ToModel(new Point(_surface.ActualWidth / 2, _surface.ActualHeight / 2)) : new Point(_board.Left + _board.Width / 2, _board.Top + _board.Height / 2);
            var shape = new Shape { Type = Kinds.Table, Id = Shape.NewId(), Table = table };
            shape.X1 = center.X - table.TotalWidth / 2;
            shape.Y1 = center.Y - table.TotalHeight / 2;
            shape.SyncTable();

            PushUndo();
            _shapes.Add(shape);
            SetSelection(new[] { shape });
            EnterCells(shape, 0, 0, false);
            Changed();
        }

        /// <summary>選んでいる表の最後に、行（rows でなければ列）を 1 つ足す（「+」）。</summary>
        public void AddTableLine(bool rows)
        {
            var shape = SelectedTable;
            if (shape == null) return;
            EndCellEdit(true);
            EndTextEdit();
            var before = Capture();
            var signature = shape.Table.Signature();
            if (rows) shape.Table.InsertRows(shape.Table.RowCount, 1);
            else shape.Table.InsertCols(shape.Table.ColCount, 1);
            if (shape.Table.Signature() == signature) return;   // 限りに届いていて、足せなかった
            PushSnapshot(before);
            CellsEdited();
        }

        /// <summary>選んでいる表（か、表のセル）があるか（右の欄に表の操作を出すか）。</summary>
        public bool HasTableSelection
        {
            get { return SelectedTable != null; }
        }

        /// <summary>その表のセルを選ぶ（表を選び、セルの選択に入る）。edit なら、そのセルを打ち直す。</summary>
        private void EnterCells(Shape table, int row, int col, bool edit)
        {
            if (table == null || !table.IsTable) return;
            if (!ReferenceEquals(SelectedTable, table)) SetSelection(new[] { table });
            row = Math.Max(0, Math.Min(table.Table.RowCount - 1, row));
            col = Math.Max(0, Math.Min(table.Table.ColCount - 1, col));
            SelectCell(row, col, false);
            if (edit) BeginCellEdit(CellMode.Edit, _sheet.TextOf(_cellRow, _cellCol));
        }

        private void EnterCells(Shape table, Point model, bool edit)
        {
            if (table == null || !table.IsTable) return;
            table.SyncTable();
            EnterCells(table, table.Table.RowAt(model.Y), table.Table.ColAt(model.X), edit);
        }

        /// <summary>セルの選択をやめる（知らせは出さない。打っている字は決める）。</summary>
        private void DropCells()
        {
            if (!_cellActive) return;
            EndCellEdit(true);
            _cellActive = false;
            var focused = _cellBox.IsKeyboardFocusWithin;
            _cellBox.Visibility = Visibility.Collapsed;
            if (focused && IsVisible) Focus();
        }

        /// <summary>元に戻したあとも、セルを選んだままにする（表が小さくなっていれば、中に収める）。</summary>
        private void KeepCells()
        {
            _cellActive = true;
            ClampCells();
            PlaceCellBox();
            if (IsKeyboardFocusWithin) _cellBox.Focus();
        }

        /// <summary>選んでいるセルを、表の中に収める（行・列を消したあと）。</summary>
        private void ClampCells()
        {
            var table = _sheet;
            _cellRow = Math.Max(0, Math.Min(table.RowCount - 1, _cellRow));
            _cellRow2 = Math.Max(0, Math.Min(table.RowCount - 1, _cellRow2));
            _cellCol = Math.Max(0, Math.Min(table.ColCount - 1, _cellCol));
            _cellCol2 = Math.Max(0, Math.Min(table.ColCount - 1, _cellCol2));
        }

        /// <summary>セルのある範囲（表の全体）。表を選んでいなければ false。</summary>
        private bool GridRange(out CellRange range)
        {
            range = _sheet.Bounds;
            return SelectedTable != null;
        }

        /// <summary>その点（図の mm）のセル。選んでいる表の外なら false。</summary>
        private bool CellAt(Point model, out int row, out int col)
        {
            row = col = -1;
            var shape = SelectedTable;
            if (shape == null || !Geometry.Bounds(shape, Unit).Contains(model)) return false;
            return NearestCell(model, out row, out col);
        }

        /// <summary>その点にいちばん近いセル（ドラッグで表の外へ出たとき用）。</summary>
        private bool NearestCell(Point model, out int row, out int col)
        {
            row = col = 0;
            CellRange grid;
            if (!GridRange(out grid)) return false;
            col = Math.Max(grid.C1, Math.Min(grid.C2, _sheet.ColAt(model.X)));
            row = Math.Max(grid.R1, Math.Min(grid.R2, _sheet.RowAt(model.Y)));
            return true;
        }

        /// <summary>セルを選ぶ。extend なら、今のセルからそこまでの範囲にする。</summary>
        private void SelectCell(int row, int col, bool extend)
        {
            if (SelectedTable == null) return;
            EndCellEdit(true);
            EndTextEdit();

            var toggled = !_cellActive;
            if (extend && _cellActive)
            {
                _cellRow2 = row;
                _cellCol2 = col;
            }
            else
            {
                var area = _sheet.Area(row, col);
                _cellRow = _cellRow2 = area.R1;
                _cellCol = _cellCol2 = area.C1;
            }
            _cellActive = true;

            Refresh();
            _cellBox.Focus();
            Raise(toggled ? SelectionChanged : CellsChanged);
        }

        /// <summary>表のセルをすべて選ぶ（Ctrl+A）。</summary>
        private void SelectAllCells()
        {
            if (!_cellActive) return;
            EndCellEdit(true);
            var all = _sheet.Bounds;
            _cellRow = all.R1;
            _cellCol = all.C1;
            _cellRow2 = all.R2;
            _cellCol2 = all.C2;
            Refresh();
            Raise(CellsChanged);
        }

        /// <summary>Tab: 右のセルへ。行の最後なら次の行の先頭へ。表の最後のセルなら、行を 1 つ足してその先頭へ（Word・PowerPoint の表と同じ）。Shift なら逆へ。</summary>
        private void TabCell(bool back)
        {
            if (!_cellActive) return;
            EndCellEdit(true);

            // 縦に結合したセルに Tab で入ったら、たどって来た行を覚えておき、次の Tab はその行の続きへ進む
            // （結合の左上・右下の行で決めると、行を飛ばしたり、最後の行でないのに行を足したりする。2026-12-14 のレビュー）。
            var area = _sheet.Area(_cellRow, _cellCol);
            var travel = _tabAtRow == _cellRow && _tabAtCol == _cellCol && _tabRow >= area.R1 && _tabRow <= area.R2 ? _tabRow : _cellRow;

            int row, col;
            bool addRow;
            if (!_sheet.TabTarget(travel, _cellCol, back, out row, out col, out addRow)) return;
            if (addRow)
            {
                AddTableLine(true);
                if (row >= _sheet.RowCount) return;   // 限りに届いていて、足せなかった
            }
            SelectCell(row, col, false);
            _tabRow = row;
            _tabAtRow = _cellRow;
            _tabAtCol = _cellCol;
            ShowCell(_cellRow, _cellCol);
        }

        /// <summary>セルの選択を外す（打っている字は決める）。</summary>
        private void ClearCells()
        {
            if (!_cellActive) return;
            DropCells();
            Raise(SelectionChanged);
            _surface.InvalidateVisual();
        }

        /// <summary>今のセルを (dr, dc) だけ動かす。extend なら範囲の端を動かす。結合したセルは 1 つとして越える。</summary>
        private void MoveCell(int dr, int dc, bool extend)
        {
            CellRange grid;
            if (!_cellActive || !GridRange(out grid)) return;

            var row = extend ? _cellRow2 : _cellRow;
            var col = extend ? _cellCol2 : _cellCol;
            var area = _sheet.Area(row, col);
            row = dr > 0 ? area.R2 + 1 : dr < 0 ? area.R1 - 1 : row;
            col = dc > 0 ? area.C2 + 1 : dc < 0 ? area.C1 - 1 : col;
            row = Math.Max(grid.R1, Math.Min(grid.R2, row));
            col = Math.Max(grid.C1, Math.Min(grid.C2, col));

            SelectCell(row, col, extend);
            ShowCell(row, col);
        }

        /// <summary>そのセルが見えていなければ、見える所まで面を動かす。</summary>
        private void ShowCell(int row, int col)
        {
            var rect = CellTableRenderer.RectOf(_sheet, _sheet.Area(row, col));
            var left = _originX + 4 / Scale;
            var top = _originY + 4 / Scale;
            var right = _originX + (_surface.ActualWidth - 4) / Scale;
            var bottom = _originY + (_surface.ActualHeight - 4) / Scale;
            if (right <= left || bottom <= top) return;

            var moved = false;
            if (rect.Left < left) { _originX -= left - rect.Left; moved = true; }
            else if (rect.Right > right) { _originX += Math.Min(rect.Right - right, rect.Left - left); moved = true; }
            if (rect.Top < top) { _originY -= top - rect.Top; moved = true; }
            else if (rect.Bottom > bottom) { _originY += Math.Min(rect.Bottom - bottom, rect.Top - top); moved = true; }
            if (moved) Refresh();
        }

        // =====================================================================
        // 打つ
        // =====================================================================

        /// <summary>打つ欄を今のセルに重ねる。選んでいるだけの間は見えない（透明）。</summary>
        private void PlaceCellBox()
        {
            if (_cellBox == null) return;
            if (!_cellActive)
            {
                _cellBox.Visibility = Visibility.Collapsed;
                return;
            }

            var area = _sheet.Area(_cellRow, _cellCol);
            var cell = _sheet.Get(area.R1, area.C1);
            var rect = ToScreen(CellTableRenderer.RectOf(_sheet, area));
            var editing = _cellMode != CellMode.Ready;
            var ink = Fills.BrushOf(cell == null ? null : cell.Color) ?? Ink;
            var pad = Math.Max(0, CellTableRenderer.PadX * Unit * Scale - 2);   // TextBox の中の余白（2px）の分を引く

            _cellBox.Visibility = Visibility.Visible;
            _cellBox.IsHitTestVisible = editing;
            _cellBox.Background = editing ? (Fills.BrushOf(cell == null ? null : cell.Fill) ?? Paper) : Brushes.Transparent;
            _cellBox.Foreground = ink;
            _cellBox.CaretBrush = editing ? ink : Brushes.Transparent;
            _cellBox.FontSize = Math.Max(1, Geometry.PtToMm(CellTableRenderer.SizeOf(cell)) * Unit * Scale);
            _cellBox.FontWeight = cell != null && cell.Bold ? FontWeights.Bold : FontWeights.Normal;
            _cellBox.TextAlignment = CellTableRenderer.AlignOf(cell);
            _cellBox.VerticalContentAlignment = cell == null || cell.VAlign == null ? VerticalAlignment.Center
                : cell.VAlign == "top" ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            _cellBox.Padding = new Thickness(pad, 0, pad, 0);

            var wrap = cell != null && cell.Wrap;
            _cellBox.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
            _cellBox.MinWidth = Math.Max(1, rect.Width);
            _cellBox.MaxWidth = wrap ? Math.Max(1, rect.Width) : Math.Max(rect.Width, _surface.ActualWidth - rect.X - 1);   // 折り返さない字は右へ広げる
            _cellBox.MinHeight = Math.Max(1, rect.Height);
            Canvas.SetLeft(_cellBox, rect.X);
            Canvas.SetTop(_cellBox, rect.Y);
        }

        /// <summary>今のセルを打ち始める。text が初めの字（打ち直すなら今の字）。</summary>
        private void BeginCellEdit(CellMode mode, string text)
        {
            if (!_cellActive) return;
            _cellMode = mode;
            _cellQuiet = true;
            _cellBox.Text = text ?? string.Empty;
            _cellBox.CaretIndex = _cellBox.Text.Length;
            _cellQuiet = false;
            PlaceCellBox();
            _cellBox.Focus();
            _surface.InvalidateVisual();
        }

        /// <summary>打った字を決める（commit でなければ捨てる）。字が変わっていれば、元に戻すの 1 段。</summary>
        private void EndCellEdit(bool commit)
        {
            if (_cellBox == null || _cellMode == CellMode.Ready) return;

            var text = _cellBox.Text;
            _cellMode = CellMode.Ready;
            _cellQuiet = true;
            _cellBox.Text = string.Empty;
            _cellQuiet = false;

            if (commit && SelectedTable != null && text != _sheet.TextOf(_cellRow, _cellCol))
            {
                EndTextEdit();
                PushUndo();
                _sheet.SetText(_cellRow, _cellCol, text);
                CellsEdited();
            }
            else
            {
                Refresh();
            }
        }

        /// <summary>打っているセル（描くときに、その字を描かない）。</summary>
        private CellData EditingCell
        {
            get { return _cellActive && _cellMode != CellMode.Ready ? _sheet.Owner(_cellRow, _cellCol) : null; }
        }

        // =====================================================================
        // キー
        // =====================================================================

        /// <summary>セルを選んでいるときのキー。受けたら Handled にする。受けなかったキーは打つ欄へ行く（字なら打ち始める）。</summary>
        private void OnCellKey(KeyEventArgs e)
        {
            if (e.Key == Key.ImeProcessed) return;   // 日本語の入力の途中。打つ欄に任せる

            var modifiers = Keyboard.Modifiers;
            var ctrl = (modifiers & ModifierKeys.Control) != 0;
            var shift = (modifiers & ModifierKeys.Shift) != 0;
            var alt = (modifiers & ModifierKeys.Alt) != 0;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;   // Alt を押している間は SystemKey に入る
            var editing = _cellMode != CellMode.Ready;
            var handled = true;

            // つかんでいる途中（境のドラッグ・範囲のドラッグ）は、Esc でやめるほかは受けない（途中で元に戻すの段を積むと、Esc が別の段を捨てる。2026-12-14 のレビュー）
            if (_gesture != Gesture.None)
            {
                if (key == Key.Escape) CancelGesture();
                e.Handled = true;
                return;
            }

            switch (key)
            {
                case Key.Enter:
                    if (alt && editing)
                    {
                        // セルの中の改行
                        _cellBox.SelectedText = "\n";
                        _cellBox.CaretIndex = _cellBox.SelectionStart + _cellBox.SelectionLength;
                        _cellBox.SelectionLength = 0;
                    }
                    else if (alt)
                    {
                        handled = false;
                    }
                    else
                    {
                        EndCellEdit(true);
                        if (!ctrl) MoveCell(shift ? -1 : 1, 0, false);
                    }
                    break;

                case Key.Tab:
                    EndCellEdit(true);
                    TabCell(shift);
                    break;

                case Key.Escape:
                    if (editing) EndCellEdit(false);
                    else if (_gesture != Gesture.None) CancelGesture();
                    else ClearCells();
                    break;

                case Key.Left:
                case Key.Right:
                case Key.Up:
                case Key.Down:
                    if (_cellMode == CellMode.Edit || alt)
                    {
                        handled = false;   // 打ち直している間は、字の中を動く
                        break;
                    }
                    EndCellEdit(true);
                    MoveCell(key == Key.Up ? -1 : key == Key.Down ? 1 : 0, key == Key.Left ? -1 : key == Key.Right ? 1 : 0, shift && !editing);
                    break;

                case Key.F2:
                    if (editing) _cellMode = CellMode.Edit;
                    else BeginCellEdit(CellMode.Edit, _sheet.TextOf(_cellRow, _cellCol));
                    break;

                case Key.Delete:
                case Key.Back:
                    if (editing) handled = false;
                    else if (key == Key.Delete) ClearCellText();
                    else BeginCellEdit(CellMode.Enter, string.Empty);   // 消して打ち直す（Excel と同じ）
                    break;

                default:
                    handled = false;
                    break;
            }

            if (!handled && ctrl && !alt && !editing)
            {
                handled = true;
                switch (key)
                {
                    case Key.C: CopyCells(); break;
                    case Key.X: if (CopyCells()) ClearCellText(); break;   // クリップボードに置けなかったら消さない（消すと、どこにも残らない）
                    case Key.V: PasteIntoCells(); break;
                    case Key.Z: Undo(); break;
                    case Key.Y: Redo(); break;
                    case Key.A: SelectAllCells(); break;
                    case Key.D: break;   // 図形の複製。セルでは何もしない（打つ欄にも渡さない）
                    default: handled = false; break;
                }
            }

            if (handled) e.Handled = true;
        }

        // =====================================================================
        // コピー・貼り付け
        // =====================================================================

        /// <summary>
        /// 選んでいるセルをコピーする。Windows のクリップボードには字（タブと改行で区切ったもの。Excel へ貼れる）と印を置く。
        /// クリップボードに置けなければ false（貼り付けはクリップボードの印を見て決めるので、置けなかったものは貼れない。切り取りは消さずにやめる）。
        /// </summary>
        private bool CopyCells()
        {
            if (!_cellActive) return false;
            var range = CellSelection;
            var cells = _sheet.CopyCells(range);

            try
            {
                var data = new DataObject();
                data.SetText(_sheet.ToTsv(range));
                data.SetData(CellsFormat, "cells");
                Clipboard.SetDataObject(data, true);
            }
            catch (Exception)
            {
                return false;   // クリップボードがほかのアプリにつかまれている等。前にコピーしたものは、そのまま残す
            }

            _cellClipboard = cells;
            _cellClipboardRows = range.RowCount;
            _cellClipboardCols = range.ColCount;
            return true;
        }

        /// <summary>
        /// セルを選んでいるときの貼り付け。図エディタでコピーしたセルなら書式ごと、ほかのアプリの字（Excel の範囲など）なら字だけを、今のセルを左上にして入れる。
        /// 図形・画像なら、今までどおり図に貼る。
        /// </summary>
        private void PasteIntoCells()
        {
            var cells = false;
            string text = null;
            try
            {
                cells = Clipboard.ContainsData(CellsFormat) && _cellClipboard != null;
                if (!cells && !Clipboard.ContainsData(ShapesFormat) && !Clipboard.ContainsImage() && !Clipboard.ContainsData("PNG") && Clipboard.ContainsText())
                    text = Clipboard.GetText();
            }
            catch (Exception)
            {
                // クリップボードがつかまれている。下で図形・画像の貼り付けに任せる（読めなければ、そこで知らせる）
            }

            if (!cells && string.IsNullOrEmpty(text))
            {
                Paste();
                return;
            }

            // 貼る先は、選んでいる範囲の左上（Excel と同じ。右下から選んでいても）
            var at = CellSelection;
            EndTextEdit();
            PushUndo();
            var range = cells
                ? _sheet.PasteCells(at.R1, at.C1, _cellClipboard, _cellClipboardRows, _cellClipboardCols)
                : _sheet.PasteText(at.R1, at.C1, CellTable.ParseTsv(text));
            _cellRow = range.R1;
            _cellCol = range.C1;
            _cellRow2 = range.R2;
            _cellCol2 = range.C2;
            CellsEdited();
        }

        // =====================================================================
        // マウス
        // =====================================================================

        /// <summary>
        /// セルを選んでいる表の、境をつかんだか。1 なら列の境（index はその左の列）、2 なら行の境（index はその上の行）。右と下の辺も境（最後の列・行）。
        /// 左と上の辺は境でない（表を動かす）。
        /// </summary>
        private int HitBoundary(Point screen, out int index)
        {
            index = -1;
            var shape = SelectedTable;
            if (shape == null || !_cellActive || _tool != Tool.Select || _textShape != null) return 0;

            var table = shape.Table;
            var r = ToScreen(Geometry.Bounds(shape, Unit));
            if (screen.X < r.Left - BoundaryGrip || screen.X > r.Right + BoundaryGrip || screen.Y < r.Top - BoundaryGrip || screen.Y > r.Bottom + BoundaryGrip) return 0;

            if (screen.Y >= r.Top && screen.Y <= r.Bottom)
            {
                var x = r.Left;
                for (var c = 0; c < table.ColCount; c++)
                {
                    x += table.WidthOf(c) * Scale;
                    if (Math.Abs(screen.X - x) > BoundaryGrip) continue;
                    index = c;
                    // 幅がほとんど無い列が続くときは、右の列の境を取る（狭くした列を広げ直せるように）
                    while (index < table.ColCount - 1 && table.WidthOf(index + 1) * Scale < 1 && screen.X >= x) index++;
                    return 1;
                }
            }

            if (screen.X >= r.Left && screen.X <= r.Right)
            {
                var y = r.Top;
                for (var row = 0; row < table.RowCount; row++)
                {
                    y += table.HeightOf(row) * Scale;
                    if (Math.Abs(screen.Y - y) > BoundaryGrip) continue;
                    index = row;
                    while (index < table.RowCount - 1 && table.HeightOf(index + 1) * Scale < 1 && screen.Y >= y) index++;
                    return 2;
                }
            }

            return 0;
        }

        /// <summary>セルを選んでいる表の、左か上の辺の近くか（つかむと表を動かす）。</summary>
        private bool NearMoveEdge(Point screen)
        {
            var shape = SelectedTable;
            if (shape == null) return false;
            var r = ToScreen(Geometry.Bounds(shape, Unit));
            var inX = screen.X >= r.Left - BoundaryGrip && screen.X <= r.Right + BoundaryGrip;
            var inY = screen.Y >= r.Top - BoundaryGrip && screen.Y <= r.Bottom + BoundaryGrip;
            return (inY && Math.Abs(screen.X - r.Left) <= BoundaryGrip) || (inX && Math.Abs(screen.Y - r.Top) <= BoundaryGrip);
        }

        /// <summary>「+」の真ん中（画面）。columns なら列を足す「+」（表の右）、そうでなければ行を足す「+」（表の下）。</summary>
        private Point PlusCenter(Shape table, bool columns)
        {
            var r = ToScreen(Geometry.Bounds(table, Unit));
            return columns ? new Point(r.Right + PlusOffset, r.Top + r.Height / 2) : new Point(r.Left + r.Width / 2, r.Bottom + PlusOffset);
        }

        /// <summary>「+」を押したか。1 なら列、2 なら行。</summary>
        private int HitPlus(Point screen)
        {
            var shape = SelectedTable;
            if (shape == null || _tool != Tool.Select || _textShape != null) return 0;
            if ((PlusCenter(shape, true) - screen).Length <= PlusRadius + 1) return 1;
            if ((PlusCenter(shape, false) - screen).Length <= PlusRadius + 1) return 2;
            return 0;
        }

        /// <summary>
        /// 表を選んでいるときの押下: 「+」なら列・行を足す。セルを選んでいる間は、境なら幅・高さを変え始め、セルならセルを選ぶ（ドラッグで範囲）。
        /// 受けなければ false（表を動かす・ほかの図形を選ぶなど、いつもの流れ）。
        /// </summary>
        private bool TableMouseDown(Point screen, Point model, bool shift)
        {
            var shape = SelectedTable;
            if (shape == null) return false;

            var plus = HitPlus(screen);
            if (plus != 0)
            {
                AddTableLine(plus == 2);
                return true;
            }

            if (!_cellActive) return false;

            int index;
            var kind = HitBoundary(screen, out index);
            if (kind != 0)
            {
                EndCellEdit(true);
                _sizeIndex = index;
                _sizeOriginal = kind == 1 ? _sheet.WidthOf(index) : _sheet.HeightOf(index);
                StartGesture(kind == 1 ? Gesture.ColSize : Gesture.RowSize);
                return true;
            }

            if (NearMoveEdge(screen)) return false;                  // 左・上の辺は、表を動かす
            if (!ReferenceEquals(HitShape(model), shape)) return false;   // 表の上に載っているほかの図形
            int row, col;
            if (!CellAt(model, out row, out col)) return false;

            SelectCell(row, col, shift);
            StartGesture(Gesture.Cells);
            Refresh();
            return true;
        }

        /// <summary>表の上のカーソル。「+」は手、境は幅・高さを変える矢印、セルは十字、左・上の辺は動かす矢印。表に関わらなければ null。</summary>
        private Cursor TableCursor(Point screen, Point model)
        {
            var shape = SelectedTable;
            if (shape == null) return null;
            if (HitPlus(screen) != 0) return Cursors.Hand;
            if (!_cellActive) return null;

            int index;
            var kind = HitBoundary(screen, out index);
            if (kind != 0) return kind == 1 ? Cursors.SizeWE : Cursors.SizeNS;
            if (NearMoveEdge(screen)) return Cursors.SizeAll;
            int row, col;
            if (ReferenceEquals(HitShape(model), shape) && CellAt(model, out row, out col)) return Cursors.Arrow;
            return null;
        }

        /// <summary>セルの範囲・列の幅・行の高さのドラッグ。</summary>
        private void DragCells(Point model)
        {
            if (_gesture == Gesture.ColSize || _gesture == Gesture.RowSize)
            {
                var columns = _gesture == Gesture.ColSize;
                var size = Math.Max(Math.Max(CellTable.MinSize, 3 / Scale), _sizeOriginal + (columns ? model.X - _downModel.X : model.Y - _downModel.Y));
                if (!_undoPushed)
                {
                    if (Math.Abs(size - _sizeOriginal) * Scale < 1) return;   // 押しただけ
                    PushUndo();
                    _undoPushed = true;
                }

                if (columns) _sheet.SetWidth(_sizeIndex, size);
                else _sheet.SetHeight(_sizeIndex, size);
                SyncSelectedTable();
                Raise(CellsChanged);
                return;
            }

            int row, col;
            if (!NearestCell(model, out row, out col)) return;
            if (row == _cellRow2 && col == _cellCol2) return;
            _cellRow2 = row;
            _cellCol2 = col;
            Raise(CellsChanged);
        }

        /// <summary>列の幅・行の高さのドラッグをやめる（Esc）。変えていれば戻す。</summary>
        private void CancelSizing()
        {
            if (!_undoPushed) return;
            if (_gesture == Gesture.ColSize) _sheet.SetWidth(_sizeIndex, _sizeOriginal);
            else _sheet.SetHeight(_sizeIndex, _sizeOriginal);
            SyncSelectedTable();
            DropGestureUndo();
        }

        // =====================================================================
        // 描く
        // =====================================================================

        /// <summary>
        /// 表のセルの区切りのうすい線（画面だけ。画像には出ない）。罫線を消した所でも、セルの並びが見えるように。図形より先に描く（塗りと罫線は、この上に重なる）。
        /// </summary>
        private void DrawTableGrids(DrawingContext dc)
        {
            if (!Geometry.IsFinite(Scale) || !Geometry.IsFinite(_originX) || !Geometry.IsFinite(_originY)) return;
            var width = _surface.ActualWidth;
            var height = _surface.ActualHeight;

            foreach (var shape in _shapes)
            {
                if (!shape.IsTable) continue;
                var table = shape.Table;
                var r = ToScreen(Geometry.Bounds(shape, Unit));
                if (r.Right < 0 || r.Bottom < 0 || r.Left > width || r.Top > height) continue;
                var top = Math.Max(0, r.Top);
                var bottom = Math.Min(height, r.Bottom);
                var left = Math.Max(0, r.Left);
                var right = Math.Min(width, r.Right);

                var x = r.Left;
                for (var c = 0; c <= table.ColCount && x <= width; c++)
                {
                    if (x >= 0) dc.DrawRectangle(GridLine, null, new Rect(Math.Round(x), top, 1, Math.Max(0, bottom - top)));
                    if (c < table.ColCount) x += table.WidthOf(c) * Scale;
                }
                var y = r.Top;
                for (var row = 0; row <= table.RowCount && y <= height; row++)
                {
                    if (y >= 0) dc.DrawRectangle(GridLine, null, new Rect(left, Math.Round(y), Math.Max(0, right - left), 1));
                    if (row < table.RowCount) y += table.HeightOf(row) * Scale;
                }
            }
        }

        /// <summary>表を選んでいる間の、列・行を足す「+」（表の右と下）。</summary>
        private void DrawTablePlus(DrawingContext dc)
        {
            var shape = SelectedTable;
            if (shape == null || _tool != Tool.Select || _textShape != null || _gesture == Gesture.Move || _gesture == Gesture.Resize) return;

            foreach (var columns in new[] { true, false })
            {
                var center = PlusCenter(shape, columns);
                dc.DrawEllipse(Paper, PlusPen, center, PlusRadius, PlusRadius);
                dc.DrawLine(PlusPen, new Point(center.X - 4, center.Y), new Point(center.X + 4, center.Y));
                dc.DrawLine(PlusPen, new Point(center.X, center.Y - 4), new Point(center.X, center.Y + 4));
            }
        }

        /// <summary>選んでいるセルの枠（範囲はうすく塗り、今のセルは塗らない）。</summary>
        private void DrawCellSelection(DrawingContext dc)
        {
            if (!_cellActive) return;

            var range = CellSelection;
            var all = ToScreen(CellTableRenderer.RectOf(_sheet, range));
            var active = ToScreen(CellTableRenderer.RectOf(_sheet, _sheet.Area(_cellRow, _cellCol)));

            if (!range.IsSingle && !_sheet.IsMergedArea(range))
            {
                var shade = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(all), new RectangleGeometry(active));
                dc.DrawGeometry(AccentFill, null, shade);
            }
            dc.DrawRectangle(null, CellPen, all);
        }
    }
}
