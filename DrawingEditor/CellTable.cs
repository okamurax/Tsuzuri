using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;

namespace DrawingEditor
{
    /// <summary>
    /// 図に置く表のセル 1 つ（2026-12-14。CellTable）。場所は Excel と同じ呼び名（"B2"）。字・塗り・字の色・そろえ方・罫線・結合を持つ。
    /// 何も持たないセルは、ファイルに書かない。
    /// </summary>
    [DataContract]
    internal sealed class CellData
    {
        /// <summary>場所（"B2"）。ファイルではこれで指す。読んだあとは Row・Col（0 から）を使う。</summary>
        [DataMember(Name = "cell", Order = 0)] public string Ref;
        [DataMember(Name = "text", Order = 1, EmitDefaultValue = false)] public string Text;

        /// <summary>字の大きさ（pt。図形の文字と同じく紙の上の大きさ）。0 なら既定（10.5pt）。</summary>
        [DataMember(Name = "size", Order = 2, EmitDefaultValue = false)] public double Size;
        [DataMember(Name = "bold", Order = 3, EmitDefaultValue = false)] public bool Bold;

        /// <summary>字の色（"#RRGGBB"）。null なら黒。</summary>
        [DataMember(Name = "color", Order = 4, EmitDefaultValue = false)] public string Color;

        /// <summary>塗り（"#RRGGBB"）。null なら塗らない。</summary>
        [DataMember(Name = "fill", Order = 5, EmitDefaultValue = false)] public string Fill;

        /// <summary>横のそろえ方（left・center・right）。null なら left。</summary>
        [DataMember(Name = "align", Order = 6, EmitDefaultValue = false)] public string Align;

        /// <summary>縦のそろえ方（top・middle・bottom）。null なら middle。</summary>
        [DataMember(Name = "valign", Order = 7, EmitDefaultValue = false)] public string VAlign;

        /// <summary>セルの幅で折り返す。折り返さない字は、空いている隣のセルへはみ出して見える（Excel と同じ）。</summary>
        [DataMember(Name = "wrap", Order = 8, EmitDefaultValue = false)] public bool Wrap;

        /// <summary>結合（このセルが左上）。1 より大きければ、右・下のセルを覆う。0・1 は結合なし。</summary>
        [DataMember(Name = "colspan", Order = 9, EmitDefaultValue = false)] public int ColSpan;
        [DataMember(Name = "rowspan", Order = 10, EmitDefaultValue = false)] public int RowSpan;

        /// <summary>罫線の太さ（紙の上の mm。0 なら線なし）。結合したセルでは、結合した範囲の外側の辺。</summary>
        [DataMember(Name = "top", Order = 11, EmitDefaultValue = false)] public double Top;
        [DataMember(Name = "right", Order = 12, EmitDefaultValue = false)] public double Right;
        [DataMember(Name = "bottom", Order = 13, EmitDefaultValue = false)] public double Bottom;
        [DataMember(Name = "left", Order = 14, EmitDefaultValue = false)] public double Left;

        public int Row;
        public int Col;

        public int Cols
        {
            get { return ColSpan > 1 ? ColSpan : 1; }
        }

        public int Rows
        {
            get { return RowSpan > 1 ? RowSpan : 1; }
        }

        public bool IsMerged
        {
            get { return ColSpan > 1 || RowSpan > 1; }
        }

        public int LastRow
        {
            get { return Row + Rows - 1; }
        }

        public int LastCol
        {
            get { return Col + Cols - 1; }
        }

        public bool HasText
        {
            get { return !string.IsNullOrEmpty(Text); }
        }

        /// <summary>何も持たない（ファイルに書かない・覚えておかない）。</summary>
        public bool IsBlank
        {
            get
            {
                return !HasText && Size <= 0 && !Bold && Color == null && Fill == null && Align == null && VAlign == null && !Wrap
                    && !IsMerged && Top <= 0 && Right <= 0 && Bottom <= 0 && Left <= 0;
            }
        }

        public CellData Clone()
        {
            return (CellData)MemberwiseClone();
        }

        /// <summary>字と書式だけを写す（場所・結合・罫線は写さない）。</summary>
        public void CopyLook(CellData from)
        {
            Text = from.Text;
            Size = from.Size;
            Bold = from.Bold;
            Color = from.Color;
            Fill = from.Fill;
            Align = from.Align;
            VAlign = from.VAlign;
            Wrap = from.Wrap;
        }
    }

    /// <summary>セルの範囲（どちらの端も含む。0 から）。</summary>
    internal struct CellRange
    {
        public int R1;
        public int C1;
        public int R2;
        public int C2;

        public CellRange(int r1, int c1, int r2, int c2)
        {
            R1 = Math.Min(r1, r2);
            R2 = Math.Max(r1, r2);
            C1 = Math.Min(c1, c2);
            C2 = Math.Max(c1, c2);
        }

        /// <summary>端を入れ替えずに作る（表の外へ出た範囲を切ると、中身の無い範囲になる。IsNone）。</summary>
        public CellRange(int r1, int c1, int r2, int c2, bool asIs)
        {
            R1 = r1;
            R2 = r2;
            C1 = c1;
            C2 = c2;
        }

        /// <summary>中身の無い範囲（表の外へ出た範囲を切ったもの）。</summary>
        public bool IsNone
        {
            get { return R1 > R2 || C1 > C2; }
        }

        public int RowCount
        {
            get { return R2 - R1 + 1; }
        }

        public int ColCount
        {
            get { return C2 - C1 + 1; }
        }

        public bool IsSingle
        {
            get { return R1 == R2 && C1 == C2; }
        }

        public bool Contains(int row, int col)
        {
            return row >= R1 && row <= R2 && col >= C1 && col <= C2;
        }

        public bool Intersects(CellData cell)
        {
            return cell.Row <= R2 && cell.LastRow >= R1 && cell.Col <= C2 && cell.LastCol >= C1;
        }

        /// <summary>Excel と同じ呼び名（"B2" か "B2:D4"）。</summary>
        public override string ToString()
        {
            var first = CellTable.RefOf(R1, C1);
            return IsSingle ? first : first + ":" + CellTable.RefOf(R2, C2);
        }
    }

    /// <summary>罫線を引く場所（右の欄のボタン）。</summary>
    internal enum BorderKind
    {
        None,     // 範囲の線をすべて消す
        All,      // 格子（外枠と中の線）
        Outer,    // 外枠だけ
        Top,
        Bottom,
        Left,
        Right,
    }

    /// <summary>
    /// 図に置く表（図形の 1 つ。Kinds.Table）の中身（2026-12-14。利用者の希望: 表のオブジェクトを挿入して、その中で罫線・塗り・字の色・行と列の幅を変えたい。
    /// 初めは図の背景をまるごと Excel のようなセルにしたが、印象が違ったのでやめた）。
    /// 列と行の数は決まっている（ColCount・RowCount。ファイルでは cols・rows の並びの長さ）。列の幅・行の高さは図の mm（図形と同じ実寸）。
    /// 字の大きさ・罫線の太さは、図形と同じく紙の上の大きさ（DrawingFile.Unit を掛けて描く）。
    /// 左上（X・Y）はファイルに書かない（図形の x1・y1。Shape.SyncTable が入れる）。
    /// 画面に頼らない決まりはここに置き、tools/cell-table-check.sh で確かめる。
    /// </summary>
    [DataContract]
    internal sealed class CellTable
    {
        /// <summary>列・行の数の限り（これより先のセルは持たない）。</summary>
        public const int MaxCols = 200;
        public const int MaxRows = 1000;

        /// <summary>列の幅・行の高さの限り（図の mm）。</summary>
        public const double MinSize = 0.5;
        public const double MaxSize = 100000;

        /// <summary>列の幅・行の高さの既定（紙の上の mm。表を作るときに基準を掛ける）。</summary>
        public const double DefaultColWidth = 20;
        public const double DefaultRowHeight = 6;

        /// <summary>罫線の太さ（紙の上の mm）。細い線と太い線。</summary>
        public const double ThinLine = 0.25;
        public const double ThickLine = 0.6;

        /// <summary>左上（図の mm）。ファイルには書かない（図形の左上）。</summary>
        public double X;
        public double Y;

        /// <summary>列・行の数（1 以上）。ファイルでは cols・rows の並びの長さ（中身のあるセルがその先にあれば、そこまで）。</summary>
        public int ColCount = 1;
        public int RowCount = 1;

        /// <summary>幅・高さの書いていない（0 の）列・行の大きさ（図の mm）。ファイルには書かない（書くときは、どの列・行にも大きさを書く）。</summary>
        public double ColWidth = DefaultColWidth;
        public double RowHeight = DefaultRowHeight;

        /// <summary>左（上）から順の、列の幅（行の高さ）。0 と、並びより先は ColWidth・RowHeight。</summary>
        [DataMember(Name = "cols", Order = 4, EmitDefaultValue = false)] public List<double> Cols;
        [DataMember(Name = "rows", Order = 5, EmitDefaultValue = false)] public List<double> Rows;

        /// <summary>ファイルの並び（読む・書くときだけ使う。ふだんは _cells）。</summary>
        [DataMember(Name = "cells", Order = 6, EmitDefaultValue = false)] public List<CellData> Cells;

        private Dictionary<long, CellData> _cells = new Dictionary<long, CellData>();

        // 結合で覆われた場所から、その左上のセルを引く表（結合を変えたら作り直す）。
        private Dictionary<long, CellData> _cover;

        private static long Key(int row, int col)
        {
            return ((long)row << 20) | (uint)col;
        }

        // =====================================================================
        // 読む・書く
        // =====================================================================

        /// <summary>
        /// 読んだあとに呼ぶ（読み込みではコンストラクタが走らない）。場所の読めないセル・限りの外のセル・重なったセルを捨て、数でない大きさを直す。
        /// 捨てた数を返す（AI が書いた図で、何がいけないかを知らせるため）。
        /// </summary>
        public List<string> AfterRead()
        {
            var problems = new List<string>();
            _cells = new Dictionary<long, CellData>();
            _cover = null;

            if (!IsFinite(X)) X = 0;
            if (!IsFinite(Y)) Y = 0;
            if (!IsFinite(ColWidth) || ColWidth <= 0) ColWidth = DefaultColWidth;
            if (!IsFinite(RowHeight) || RowHeight <= 0) RowHeight = DefaultRowHeight;
            ColWidth = ClampSize(ColWidth);
            RowHeight = ClampSize(RowHeight);
            ColCount = Math.Max(1, Math.Min(MaxCols, Cols == null ? 0 : Cols.Count));
            RowCount = Math.Max(1, Math.Min(MaxRows, Rows == null ? 0 : Rows.Count));
            Cols = CleanSizes(Cols, MaxCols);
            Rows = CleanSizes(Rows, MaxRows);

            if (Cells != null)
            {
                foreach (var cell in Cells)
                {
                    if (cell == null) continue;
                    int row, col;
                    if (!TryParseRef(cell.Ref, out row, out col))
                    {
                        problems.Add("セルの場所「" + (cell.Ref ?? string.Empty) + "」が読めません（\"cell\": \"B2\" のように、列の英字と行の番号で書く。列は " + ColName(MaxCols - 1) + " まで、行は " + MaxRows + " まで）");
                        continue;
                    }
                    if (_cells.ContainsKey(Key(row, col)))
                    {
                        problems.Add("セル " + RefOf(row, col) + " が 2 つあります（1 つにまとめる）");
                        continue;
                    }
                    cell.Row = row;
                    cell.Col = col;
                    CleanCell(cell);
                    if (cell.IsBlank) continue;
                    _cells[Key(row, col)] = cell;
                }
            }
            Cells = null;

            // 結合が重なっていれば、後ろ（下・右）のほうの結合を解く。結合に覆われたセルは消す（Excel と同じく、左上のセルだけが残る）。
            // 結合が占める場所を表に書きながら見る（結合どうし・結合とセルを総当たりで比べると、限りの中の大きな表で何秒も止まる）。
            var merged = _cells.Values.Where(cell => cell.IsMerged).OrderBy(cell => cell.Row).ThenBy(cell => cell.Col).ToList();
            var taken = new Dictionary<long, CellData>();
            foreach (var cell in merged)
            {
                var overlaps = false;
                for (var r = cell.Row; r <= cell.LastRow && !overlaps; r++)
                    for (var c = cell.Col; c <= cell.LastCol && !overlaps; c++)
                        overlaps = taken.ContainsKey(Key(r, c));
                if (overlaps)
                {
                    problems.Add("セル " + RefOf(cell.Row, cell.Col) + " の結合が、ほかの結合と重なっています（重ならないようにする）");
                    cell.ColSpan = cell.RowSpan = 0;
                    continue;
                }
                for (var r = cell.Row; r <= cell.LastRow; r++)
                    for (var c = cell.Col; c <= cell.LastCol; c++)
                        taken[Key(r, c)] = cell;
            }
            foreach (var covered in _cells.Values.OrderBy(cell => cell.Row).ThenBy(cell => cell.Col).ToList())
            {
                CellData anchor;
                if (!taken.TryGetValue(Key(covered.Row, covered.Col), out anchor) || ReferenceEquals(anchor, covered)) continue;
                if (covered.HasText) problems.Add("セル " + RefOf(covered.Row, covered.Col) + " は、" + RefOf(anchor.Row, anchor.Col) + " の結合に覆われています（字は結合の左上のセルに書く）");
                _cells.Remove(Key(covered.Row, covered.Col));
            }
            Prune();
            GrowToCells();
            return problems;
        }

        /// <summary>中身のあるセル（結合も）が列・行の数の先にあれば、数をそこまで増やす（AI が cols・rows を短く書いても、セルを捨てない）。</summary>
        private void GrowToCells()
        {
            foreach (var cell in _cells.Values)
            {
                if (cell.LastRow >= RowCount) RowCount = Math.Min(MaxRows, cell.LastRow + 1);
                if (cell.LastCol >= ColCount) ColCount = Math.Min(MaxCols, cell.LastCol + 1);
            }
        }

        private static void CleanCell(CellData cell)
        {
            if (!IsFinite(cell.Size) || cell.Size < 0) cell.Size = 0;
            if (cell.Size > 400) cell.Size = 400;
            cell.Align = cell.Align == "center" || cell.Align == "right" ? cell.Align : null;
            cell.VAlign = cell.VAlign == "top" || cell.VAlign == "bottom" ? cell.VAlign : null;
            if (string.IsNullOrEmpty(cell.Text)) cell.Text = null;
            if (string.IsNullOrWhiteSpace(cell.Color)) cell.Color = null;
            if (string.IsNullOrWhiteSpace(cell.Fill)) cell.Fill = null;
            cell.ColSpan = cell.ColSpan > 1 ? Math.Min(cell.ColSpan, MaxCols - cell.Col) : 0;
            cell.RowSpan = cell.RowSpan > 1 ? Math.Min(cell.RowSpan, MaxRows - cell.Row) : 0;
            if (cell.ColSpan <= 1) cell.ColSpan = 0;
            if (cell.RowSpan <= 1) cell.RowSpan = 0;
            cell.Top = CleanLine(cell.Top);
            cell.Right = CleanLine(cell.Right);
            cell.Bottom = CleanLine(cell.Bottom);
            cell.Left = CleanLine(cell.Left);
        }

        private static double CleanLine(double width)
        {
            return IsFinite(width) && width > 0 ? Math.Min(width, 5) : 0;
        }

        private static List<double> CleanSizes(List<double> sizes, int limit)
        {
            if (sizes == null) return null;
            var list = new List<double>();
            foreach (var size in sizes)
            {
                if (list.Count >= limit) break;
                list.Add(IsFinite(size) && size > 0 ? ClampSize(size) : 0);
            }
            while (list.Count > 0 && list[list.Count - 1] <= 0) list.RemoveAt(list.Count - 1);
            return list.Count == 0 ? null : list;
        }

        /// <summary>書く前に呼ぶ（Cells を、上から・左からの順に並べる）。書いたら AfterWrite。</summary>
        public void BeforeWrite()
        {
            Prune();
            GrowToCells();
            // どの列・行にも大きさを書く（並びの長さが、列・行の数）
            var cols = new List<double>();
            for (var c = 0; c < ColCount; c++) cols.Add(WidthOf(c));
            var rows = new List<double>();
            for (var r = 0; r < RowCount; r++) rows.Add(HeightOf(r));
            Cols = cols;
            Rows = rows;
            var list = _cells.Values.OrderBy(cell => cell.Row).ThenBy(cell => cell.Col).ToList();
            foreach (var cell in list) cell.Ref = RefOf(cell.Row, cell.Col);
            Cells = list.Count == 0 ? null : list;
        }

        public void AfterWrite()
        {
            Cells = null;
        }

        public CellTable Clone()
        {
            var copy = new CellTable { X = X, Y = Y, ColWidth = ColWidth, RowHeight = RowHeight, ColCount = ColCount, RowCount = RowCount };
            copy.Cols = Cols == null ? null : new List<double>(Cols);
            copy.Rows = Rows == null ? null : new List<double>(Rows);
            foreach (var pair in _cells) copy._cells[pair.Key] = pair.Value.Clone();
            return copy;
        }

        /// <summary>中身を 1 つの文字にしたもの（書き換えで中身が変わったかを見るため。元に戻すの段を、変わったときだけ積む）。</summary>
        public string Signature()
        {
            Prune();
            var text = new StringBuilder();
            for (var c = 0; c < ColCount; c++) text.Append(WidthOf(c).ToString("R", CultureInfo.InvariantCulture)).Append(',');
            text.Append('|');
            for (var r = 0; r < RowCount; r++) text.Append(HeightOf(r).ToString("R", CultureInfo.InvariantCulture)).Append(',');
            text.Append('|');
            foreach (var cell in _cells.Values.OrderBy(cell => cell.Row).ThenBy(cell => cell.Col))
            {
                text.Append(cell.Row).Append(',').Append(cell.Col).Append(',').Append(cell.Text).Append('\u0001').Append(cell.Size.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                    .Append(cell.Bold).Append(',').Append(cell.Color).Append(',').Append(cell.Fill).Append(',').Append(cell.Align).Append(',').Append(cell.VAlign).Append(',')
                    .Append(cell.Wrap).Append(',').Append(cell.Cols).Append(',').Append(cell.Rows).Append(',')
                    .Append(cell.Top.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(cell.Right.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                    .Append(cell.Bottom.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(cell.Left.ToString("R", CultureInfo.InvariantCulture)).Append('\u0002');
            }
            return text.ToString();
        }

        /// <summary>何も持たないセルを捨てる。</summary>
        private void Prune()
        {
            List<long> blank = null;
            foreach (var pair in _cells)
            {
                if (!pair.Value.IsBlank) continue;
                if (blank == null) blank = new List<long>();
                blank.Add(pair.Key);
            }
            if (blank == null) return;
            foreach (var key in blank) _cells.Remove(key);
        }

        // =====================================================================
        // 場所の呼び名
        // =====================================================================

        /// <summary>列の呼び名（0 → A、25 → Z、26 → AA）。</summary>
        public static string ColName(int col)
        {
            var name = string.Empty;
            for (var n = col + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
            return name;
        }

        public static string RefOf(int row, int col)
        {
            return ColName(col) + (row + 1).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>"B2" を読む（小文字・$ も読む）。限りの外なら false。</summary>
        public static bool TryParseRef(string text, out int row, out int col)
        {
            row = col = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim().Replace("$", string.Empty).ToUpperInvariant();

            var i = 0;
            long column = 0;
            while (i < text.Length && text[i] >= 'A' && text[i] <= 'Z')
            {
                column = column * 26 + (text[i] - 'A' + 1);
                if (column > MaxCols) return false;
                i++;
            }
            if (i == 0 || i == text.Length) return false;

            long number = 0;
            for (var j = i; j < text.Length; j++)
            {
                if (text[j] < '0' || text[j] > '9') return false;
                number = number * 10 + (text[j] - '0');
                if (number > MaxRows) return false;
            }
            if (number < 1) return false;

            row = (int)number - 1;
            col = (int)column - 1;
            return true;
        }

        // =====================================================================
        // 列の幅・行の高さ
        // =====================================================================

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static double ClampSize(double size)
        {
            return Math.Max(MinSize, Math.Min(MaxSize, size));
        }

        public double WidthOf(int col)
        {
            return Cols != null && col < Cols.Count && Cols[col] > 0 ? Cols[col] : ColWidth;
        }

        public double HeightOf(int row)
        {
            return Rows != null && row < Rows.Count && Rows[row] > 0 ? Rows[row] : RowHeight;
        }

        /// <summary>表の広さ（図の mm）。</summary>
        public double TotalWidth
        {
            get { return LeftOf(ColCount) - X; }
        }

        public double TotalHeight
        {
            get { return TopOf(RowCount) - Y; }
        }

        /// <summary>表のセルの全体。</summary>
        public CellRange Bounds
        {
            get { return new CellRange(0, 0, RowCount - 1, ColCount - 1); }
        }

        /// <summary>列の幅を fx 倍、行の高さを fy 倍にする（図形のつまみで表の大きさを変えたとき）。</summary>
        public void Scale(double fx, double fy)
        {
            if (IsFinite(fx) && fx > 0)
            {
                for (var c = 0; c < ColCount; c++) SetWidth(c, WidthOf(c) * fx);
                ColWidth = ClampSize(ColWidth * fx);
            }
            if (IsFinite(fy) && fy > 0)
            {
                for (var r = 0; r < RowCount; r++) SetHeight(r, HeightOf(r) * fy);
                RowHeight = ClampSize(RowHeight * fy);
            }
        }

        /// <summary>
        /// 列の幅（rows なら行の高さ）をそろえる: first から last までを、その合計を等分した大きさにする（表の広さは変わらない）。
        /// 1 つだけ（first と last が同じ）なら、表のすべての列（行）をそろえる（1 つだけ変えてしまった幅を、元のそろった形に戻せるように）。
        /// </summary>
        public void Even(bool rows, int first, int last)
        {
            var count = rows ? RowCount : ColCount;
            if (first > last) { var swap = first; first = last; last = swap; }
            first = Math.Max(0, first);
            last = Math.Min(count - 1, last);
            if (first >= last) { first = 0; last = count - 1; }
            if (first >= last) return;

            double total = 0;
            for (var i = first; i <= last; i++) total += rows ? HeightOf(i) : WidthOf(i);
            var size = total / (last - first + 1);
            for (var i = first; i <= last; i++)
            {
                if (rows) SetHeight(i, size);
                else SetWidth(i, size);
            }
        }

        public void SetWidth(int col, double width)
        {
            if (col < 0 || col >= MaxCols || !IsFinite(width)) return;
            if (Cols == null) Cols = new List<double>();
            while (Cols.Count <= col) Cols.Add(0);
            Cols[col] = ClampSize(width);
        }

        public void SetHeight(int row, double height)
        {
            if (row < 0 || row >= MaxRows || !IsFinite(height)) return;
            if (Rows == null) Rows = new List<double>();
            while (Rows.Count <= row) Rows.Add(0);
            Rows[row] = ClampSize(height);
        }

        /// <summary>列の左の端（図の mm）。col は MaxCols まで（右の端を引くため）。</summary>
        public double LeftOf(int col)
        {
            var x = X;
            var known = Cols == null ? 0 : Math.Min(col, Cols.Count);
            for (var i = 0; i < known; i++) x += Cols[i] > 0 ? Cols[i] : ColWidth;
            return x + (col - known) * ColWidth;
        }

        public double TopOf(int row)
        {
            var y = Y;
            var known = Rows == null ? 0 : Math.Min(row, Rows.Count);
            for (var i = 0; i < known; i++) y += Rows[i] > 0 ? Rows[i] : RowHeight;
            return y + (row - known) * RowHeight;
        }

        /// <summary>その位置（図の mm）の列。セルの左より外なら -1、限りより右なら MaxCols - 1。</summary>
        public int ColAt(double x)
        {
            if (!(x >= X)) return -1;
            var edge = X;
            var known = Cols == null ? 0 : Cols.Count;
            for (var i = 0; i < known; i++)
            {
                edge += Cols[i] > 0 ? Cols[i] : ColWidth;
                if (x < edge) return i;
            }
            var more = Math.Floor((x - edge) / ColWidth);
            return more >= MaxCols - known ? MaxCols - 1 : known + (int)more;
        }

        public int RowAt(double y)
        {
            if (!(y >= Y)) return -1;
            var edge = Y;
            var known = Rows == null ? 0 : Rows.Count;
            for (var i = 0; i < known; i++)
            {
                edge += Rows[i] > 0 ? Rows[i] : RowHeight;
                if (y < edge) return i;
            }
            var more = Math.Floor((y - edge) / RowHeight);
            return more >= MaxRows - known ? MaxRows - 1 : known + (int)more;
        }

        // =====================================================================
        // セル
        // =====================================================================

        public CellData Get(int row, int col)
        {
            CellData cell;
            return _cells.TryGetValue(Key(row, col), out cell) ? cell : null;
        }

        /// <summary>そのセルを（無ければ作って）返す。限りの外なら null。</summary>
        public CellData Touch(int row, int col)
        {
            if (row < 0 || col < 0 || row >= RowCount || col >= ColCount) return null;   // 表の外にセルは作らない
            var cell = Get(row, col);
            if (cell != null) return cell;
            cell = new CellData { Row = row, Col = col };
            _cells[Key(row, col)] = cell;
            return cell;
        }

        /// <summary>持っているセル（上から・左から）。</summary>
        public List<CellData> AllCells()
        {
            return _cells.Values.OrderBy(cell => cell.Row).ThenBy(cell => cell.Col).ToList();
        }

        /// <summary>持っているセル（並びは決まっていない。描くとき用）。</summary>
        public IEnumerable<CellData> EachCell()
        {
            return _cells.Values;
        }

        /// <summary>中身のある最後の行・列（セルと、幅・高さを決めた列・行）。何も無ければ -1。</summary>
        public void LastUsed(out int row, out int col)
        {
            row = RowCount - 1;
            col = ColCount - 1;
            foreach (var cell in _cells.Values)
            {
                if (cell.LastRow > row) row = cell.LastRow;
                if (cell.LastCol > col) col = cell.LastCol;
            }
        }

        public int CellCount
        {
            get { return _cells.Count; }
        }

        private Dictionary<long, CellData> Cover
        {
            get
            {
                if (_cover != null) return _cover;
                _cover = new Dictionary<long, CellData>();
                foreach (var cell in _cells.Values)
                {
                    if (!cell.IsMerged) continue;
                    for (var r = cell.Row; r <= cell.LastRow; r++)
                        for (var c = cell.Col; c <= cell.LastCol; c++)
                            _cover[Key(r, c)] = cell;
                }
                return _cover;
            }
        }

        /// <summary>その場所を持つセル: 結合に覆われていれば結合の左上のセル、そうでなければその場所のセル（無ければ null）。</summary>
        public CellData Owner(int row, int col)
        {
            CellData cell;
            if (Cover.TryGetValue(Key(row, col), out cell)) return cell;
            return Get(row, col);
        }

        /// <summary>その場所の結合の範囲（結合していなければ、その 1 つ）。</summary>
        public CellRange Area(int row, int col)
        {
            CellData cell;
            if (Cover.TryGetValue(Key(row, col), out cell)) return new CellRange(cell.Row, cell.Col, cell.LastRow, cell.LastCol);
            return new CellRange(row, col, row, col);
        }

        /// <summary>
        /// Tab（back なら Shift+Tab）の行き先。travelRow は、Tab で進んでいる行（縦に結合したセルに居ても、今のセルの左上の行ではなく、たどって来た行）。
        /// 行の右端からは次の行の左端へ、左端からは前の行の右端へ。最後の行の右端からなら addRow が true（行を 1 つ足してから、その行の左端へ）。
        /// 行き先が無ければ（最初の行の左端から戻る）false。
        /// </summary>
        public bool TabTarget(int travelRow, int col, bool back, out int row, out int nextCol, out bool addRow)
        {
            travelRow = Math.Max(0, Math.Min(RowCount - 1, travelRow));
            col = Math.Max(0, Math.Min(ColCount - 1, col));
            var area = Area(travelRow, col);
            row = travelRow;
            nextCol = col;
            addRow = false;
            if (!back)
            {
                if (area.C2 < ColCount - 1) { nextCol = area.C2 + 1; return true; }
                row = travelRow + 1;
                nextCol = 0;
                addRow = travelRow >= RowCount - 1;
                return true;
            }
            if (area.C1 > 0) { nextCol = area.C1 - 1; return true; }
            if (travelRow <= 0) return false;
            row = travelRow - 1;
            nextCol = ColCount - 1;
            return true;
        }

        /// <summary>範囲を、またいでいる結合を丸ごと含むまで広げる。</summary>
        public CellRange Expand(CellRange range)
        {
            while (true)   // 広がらなくなるまで回す（回数で打ち切ると、鎖のようにつながる結合を取りこぼし、重なった結合ができる）
            {
                var grown = range;
                foreach (var cell in _cells.Values)
                {
                    if (!cell.IsMerged || !grown.Intersects(cell)) continue;
                    grown = new CellRange(Math.Min(grown.R1, cell.Row), Math.Min(grown.C1, cell.Col), Math.Max(grown.R2, cell.LastRow), Math.Max(grown.C2, cell.LastCol));
                }
                if (grown.R1 == range.R1 && grown.R2 == range.R2 && grown.C1 == range.C1 && grown.C2 == range.C2) break;
                range = grown;
            }
            return range;
        }

        /// <summary>範囲を、表の中に収める（表の外にはみ出した分は捨てる。まるごと外なら、中身の無い範囲になる）。</summary>
        private CellRange Clip(CellRange range)
        {
            return new CellRange(Math.Max(0, range.R1), Math.Max(0, range.C1), Math.Min(RowCount - 1, range.R2), Math.Min(ColCount - 1, range.C2), true);
        }

        /// <summary>範囲を、列・行の数の限りの中に収める（貼り付けで表を広げるとき）。</summary>
        private static CellRange ClipToLimit(CellRange range)
        {
            return new CellRange(Math.Max(0, range.R1), Math.Max(0, range.C1), Math.Min(MaxRows - 1, range.R2), Math.Min(MaxCols - 1, range.C2), true);
        }

        /// <summary>範囲の中の、字や書式を持つ場所（結合に覆われた場所は除く）。作りながら回す。</summary>
        private IEnumerable<CellData> TouchAll(CellRange range)
        {
            range = Clip(Expand(range));
            for (var r = range.R1; r <= range.R2; r++)
            {
                for (var c = range.C1; c <= range.C2; c++)
                {
                    var owner = Owner(r, c);
                    if (owner != null && owner.IsMerged && (owner.Row != r || owner.Col != c)) continue;   // 結合に覆われた場所
                    yield return Touch(r, c);
                }
            }
        }

        /// <summary>範囲のセルの書式を変える（結合に覆われた場所は、左上のセルに当てる）。</summary>
        public void Format(CellRange range, Action<CellData> change)
        {
            foreach (var cell in TouchAll(range).ToList()) change(cell);
            Prune();
        }

        /// <summary>範囲のセルが、どれも同じ値か（右の欄のボタンを明るくするか）。持っていないセルは既定の値。</summary>
        public bool Same<T>(CellRange range, Func<CellData, T> read, out T value)
        {
            var blank = new CellData();
            var first = true;
            value = default(T);
            range = Clip(Expand(range));
            // 持っているセルと、持っていないセル（既定）が混ざるかを見る
            var seen = 0;
            foreach (var cell in _cells.Values)
            {
                if (!range.Contains(cell.Row, cell.Col)) continue;
                seen++;
                var v = read(cell);
                if (first)
                {
                    value = v;
                    first = false;
                }
                else if (!EqualityComparer<T>.Default.Equals(value, v)) return false;
            }

            long total = (long)range.RowCount * range.ColCount;
            long covered = 0;
            foreach (var cell in _cells.Values)
                if (cell.IsMerged && range.Contains(cell.Row, cell.Col)) covered += (long)cell.Rows * cell.Cols - 1;
            if (seen < total - covered)
            {
                var v = read(blank);
                if (first) value = v;
                else if (!EqualityComparer<T>.Default.Equals(value, v)) return false;
            }
            return true;
        }

        public void SetText(int row, int col, string text)
        {
            var area = Area(row, col);
            var cell = Touch(area.R1, area.C1);
            if (cell == null) return;
            cell.Text = string.IsNullOrEmpty(text) ? null : text;
            Prune();
        }

        public string TextOf(int row, int col)
        {
            var cell = Owner(row, col);
            return cell == null ? string.Empty : cell.Text ?? string.Empty;
        }

        /// <summary>範囲の字を消す（書式・罫線・結合は残す。Excel の Delete と同じ）。変えたら true。</summary>
        public bool ClearText(CellRange range)
        {
            range = Expand(range);
            var any = false;
            foreach (var cell in _cells.Values)
            {
                if (!range.Contains(cell.Row, cell.Col) || !cell.HasText) continue;
                cell.Text = null;
                any = true;
            }
            Prune();
            return any;
        }

        // =====================================================================
        // 結合
        // =====================================================================

        /// <summary>範囲が、ちょうど 1 つの結合か。</summary>
        public bool IsMergedArea(CellRange range)
        {
            var cell = Get(range.R1, range.C1);
            return cell != null && cell.IsMerged && cell.LastRow == range.R2 && cell.LastCol == range.C2;
        }

        public bool HasMerge(CellRange range)
        {
            return _cells.Values.Any(cell => cell.IsMerged && range.Intersects(cell));
        }

        /// <summary>
        /// 範囲を 1 つのセルに結合する。字は、範囲の中で初めに字のあるセル（上から・左から）のものを残し、ほかは捨てる（Excel と同じ）。
        /// 書式は左上のセルのもの。外側の罫線は、範囲の端のセルのものを引き継ぐ。1 つのセルなら何もしない。
        /// </summary>
        public bool Merge(CellRange range)
        {
            range = Clip(Expand(range));
            if (range.IsNone || range.IsSingle) return false;

            var inside = _cells.Values.Where(cell => range.Contains(cell.Row, cell.Col)).OrderBy(cell => cell.Row).ThenBy(cell => cell.Col).ToList();
            var text = inside.Where(cell => cell.HasText).Select(cell => cell.Text).FirstOrDefault();
            var top = EdgeTop(range.R1, range.C1);
            var left = EdgeLeft(range.R1, range.C1);
            var bottom = EdgeBottom(range.R2, range.C1);
            var right = EdgeRight(range.R1, range.C2);

            var anchor = Touch(range.R1, range.C1);
            foreach (var cell in inside)
                if (!ReferenceEquals(cell, anchor)) _cells.Remove(Key(cell.Row, cell.Col));

            anchor.Text = text;
            anchor.ColSpan = range.ColCount > 1 ? range.ColCount : 0;
            anchor.RowSpan = range.RowCount > 1 ? range.RowCount : 0;
            anchor.Top = top;
            anchor.Left = left;
            anchor.Bottom = bottom;
            anchor.Right = right;
            _cover = null;
            return true;
        }

        /// <summary>範囲にかかる結合を解く。字と書式は左上のセルに残る。解いたら true。</summary>
        public bool Unmerge(CellRange range)
        {
            var any = false;
            foreach (var cell in _cells.Values)
            {
                if (!cell.IsMerged || !range.Intersects(cell)) continue;
                cell.ColSpan = cell.RowSpan = 0;
                any = true;
            }
            if (any) _cover = null;
            Prune();
            return any;
        }

        // =====================================================================
        // 罫線
        //
        // 罫線はセルの 4 辺に持つ。隣り合う 2 つのセルの間の線は、どちらかが持っていれば引く（太いほう）。
        // 消すときは両側から消す。結合したセルは、結合した範囲の外側の辺だけを持つ（中に線は無い）。
        // =====================================================================

        /// <summary>その場所の上の辺の線の太さ（そのセルが持つ分。結合の中の辺なら 0）。</summary>
        private double EdgeTop(int row, int col)
        {
            var owner = Owner(row, col);
            return owner == null || owner.Row != row ? 0 : owner.Top;
        }

        private double EdgeBottom(int row, int col)
        {
            var owner = Owner(row, col);
            return owner == null || owner.LastRow != row ? 0 : owner.Bottom;
        }

        private double EdgeLeft(int row, int col)
        {
            var owner = Owner(row, col);
            return owner == null || owner.Col != col ? 0 : owner.Left;
        }

        private double EdgeRight(int row, int col)
        {
            var owner = Owner(row, col);
            return owner == null || owner.LastCol != col ? 0 : owner.Right;
        }

        /// <summary>行 row の上の境（row - 1 との間）の、列 col の所の線の太さ（紙の上の mm。0 なら線なし）。row は 0 〜 MaxRows。</summary>
        public double LineAbove(int row, int col)
        {
            var below = row < MaxRows ? EdgeTop(row, col) : 0;
            var above = row > 0 ? EdgeBottom(row - 1, col) : 0;
            // 結合の中の境には引かない（上下が同じ結合）
            if (row > 0 && row < MaxRows)
            {
                var a = Owner(row - 1, col);
                if (a != null && a.IsMerged && ReferenceEquals(a, Owner(row, col))) return 0;
            }
            return Math.Max(below, above);
        }

        /// <summary>列 col の左の境（col - 1 との間）の、行 row の所の線の太さ。col は 0 〜 MaxCols。</summary>
        public double LineLeftOf(int row, int col)
        {
            var right = col < MaxCols ? EdgeLeft(row, col) : 0;
            var left = col > 0 ? EdgeRight(row, col - 1) : 0;
            if (col > 0 && col < MaxCols)
            {
                var a = Owner(row, col - 1);
                if (a != null && a.IsMerged && ReferenceEquals(a, Owner(row, col))) return 0;
            }
            return Math.Max(right, left);
        }

        private void SetTop(int row, int col, double width, bool force)
        {
            if (row < 0 || row >= RowCount || col < 0 || col >= ColCount) return;
            var owner = Owner(row, col);
            if (owner != null && owner.Row != row) return;   // 結合の中の辺
            if (owner == null)
            {
                if (!force || width <= 0) return;
                owner = Touch(row, col);
            }
            if (force || owner.Top > 0) owner.Top = width;
        }

        private void SetBottom(int row, int col, double width, bool force)
        {
            if (row < 0 || row >= RowCount || col < 0 || col >= ColCount) return;
            var owner = Owner(row, col);
            if (owner != null && owner.LastRow != row) return;
            if (owner == null)
            {
                if (!force || width <= 0) return;
                owner = Touch(row, col);
            }
            if (force || owner.Bottom > 0) owner.Bottom = width;
        }

        private void SetLeft(int row, int col, double width, bool force)
        {
            if (row < 0 || row >= RowCount || col < 0 || col >= ColCount) return;
            var owner = Owner(row, col);
            if (owner != null && owner.Col != col) return;
            if (owner == null)
            {
                if (!force || width <= 0) return;
                owner = Touch(row, col);
            }
            if (force || owner.Left > 0) owner.Left = width;
        }

        private void SetRight(int row, int col, double width, bool force)
        {
            if (row < 0 || row >= RowCount || col < 0 || col >= ColCount) return;
            var owner = Owner(row, col);
            if (owner != null && owner.LastCol != col) return;
            if (owner == null)
            {
                if (!force || width <= 0) return;
                owner = Touch(row, col);
            }
            if (force || owner.Right > 0) owner.Right = width;
        }

        /// <summary>
        /// 行 row の上の境の、列 col の所の線を width にする（0 で消す）。upper・lower は、境の上・下のセルに線を持たせるか
        /// （持たせない側も、もう線を持っていれば同じ太さにそろえる。消すときは両側から消える）。
        /// </summary>
        private void SetLineAbove(int row, int col, double width, bool upper, bool lower)
        {
            SetBottom(row - 1, col, width, upper);
            SetTop(row, col, width, lower);
        }

        private void SetLineLeftOf(int row, int col, double width, bool left, bool right)
        {
            SetRight(row, col - 1, width, left);
            SetLeft(row, col, width, right);
        }

        /// <summary>
        /// 範囲に罫線を引く・消す。width は紙の上の mm（None のときは使わない）。
        /// 線は範囲の中のセルに持たせる（外枠は内側のセル、中の線は両側のセル）。範囲をコピーしたとき・行や列を消したときに、線がセルに付いていくように。
        /// </summary>
        public void SetBorders(CellRange range, BorderKind kind, double width)
        {
            range = Clip(Expand(range));
            if (range.IsNone) return;
            if (kind == BorderKind.None) width = 0;
            else if (!(width > 0)) width = ThinLine;

            var outer = kind == BorderKind.None || kind == BorderKind.All || kind == BorderKind.Outer;
            var inner = kind == BorderKind.None || kind == BorderKind.All;

            for (var c = range.C1; c <= range.C2; c++)
            {
                if (outer || kind == BorderKind.Top) SetLineAbove(range.R1, c, width, false, true);
                if (outer || kind == BorderKind.Bottom) SetLineAbove(range.R2 + 1, c, width, true, false);
                if (inner)
                    for (var r = range.R1 + 1; r <= range.R2; r++) SetLineAbove(r, c, width, true, true);
            }
            for (var r = range.R1; r <= range.R2; r++)
            {
                if (outer || kind == BorderKind.Left) SetLineLeftOf(r, range.C1, width, false, true);
                if (outer || kind == BorderKind.Right) SetLineLeftOf(r, range.C2 + 1, width, true, false);
                if (inner)
                    for (var c = range.C1 + 1; c <= range.C2; c++) SetLineLeftOf(r, c, width, true, true);
            }
            Prune();
        }

        // =====================================================================
        // 行・列を足す・消す
        // =====================================================================

        /// <summary>at の行の前に count 行を足す（at が行の数なら、いちばん下に足す）。足した行の高さは、隣（上。無ければ下）の行と同じ。限りを超える分は足さない。</summary>
        public void InsertRows(int at, int count)
        {
            count = Math.Min(count, MaxRows - RowCount);
            if (count <= 0 || at < 0 || at > RowCount) return;
            var height = HeightOf(at > 0 ? at - 1 : 0);
            for (var r = 0; r < RowCount; r++) SetHeight(r, HeightOf(r));   // 並びを行の数まで埋める
            Shift(count, at, true, true);
            Rows.InsertRange(at, Enumerable.Repeat(height, count));
            RowCount += count;
            CopyLine(true, at, count);
        }

        /// <summary>at から count 行を消す。行は 1 つは残す（全部は消せない）。</summary>
        public void DeleteRows(int at, int count)
        {
            if (at < 0 || at >= RowCount) return;
            count = Math.Min(count, RowCount - at);
            if (count >= RowCount) count = RowCount - 1;
            if (count <= 0) return;
            for (var r = 0; r < RowCount; r++) SetHeight(r, HeightOf(r));
            Shift(count, at, true, false);
            Rows.RemoveRange(at, count);
            RowCount -= count;
        }

        public void InsertCols(int at, int count)
        {
            count = Math.Min(count, MaxCols - ColCount);
            if (count <= 0 || at < 0 || at > ColCount) return;
            var width = WidthOf(at > 0 ? at - 1 : 0);
            for (var c = 0; c < ColCount; c++) SetWidth(c, WidthOf(c));
            Shift(count, at, false, true);
            Cols.InsertRange(at, Enumerable.Repeat(width, count));
            ColCount += count;
            CopyLine(false, at, count);
        }

        /// <summary>
        /// 足した行（列）に、隣の行（列）の書式と罫線を写す（Excel と同じ。字と結合は写さない）。隣は、上（左）の行。いちばん上（左）に足したときは、下（右）の行。
        /// 罫線は、表の形が続くように写す: 隣の行と足した行の境と、足した行どうしの境は、隣の行の中の線の太さ（上と下の細いほう）。
        /// 足した行の外側の辺は、隣の行が持っていた外側の線（表の外枠が太ければ、太いまま外へ移る）。
        /// 隣の行のセルが、足す向きにまたがる結合（行を足すなら縦の結合）なら、その場所には写さない。横の結合なら、覆う場所ごとに写す（結合は増やさない）。
        /// </summary>
        private void CopyLine(bool rows, int at, int count)
        {
            var above = at > 0;                       // 隣が手前（上・左）にあるか
            var source = above ? at - 1 : at + count;
            var others = rows ? ColCount : RowCount;
            var inners = new Dictionary<CellData, double>();   // 隣の行のセルと、その足した行の側の辺に入れる線（写し終えてから入れる。途中で変えると、結合したセルの 2 つ目の列で読む値が変わる）

            for (var i = 0; i < others; i++)
            {
                // 隣の行の、その場所の持ち主。足す向きにまたがる結合（行を足すなら縦の結合）は、隣の行だけでは形が決まらないので写さない。
                // 足す向きに 1 つ分の結合（行を足すなら横の結合）は、覆う場所ごとに写す（2026-12-14 のレビュー: 写さないと、表の外枠がそこだけ欠けた）。結合は増やさない。
                var from = rows ? Owner(source, i) : Owner(i, source);
                if (from == null || (rows ? from.Rows : from.Cols) > 1) continue;

                var near = rows ? (above ? from.Bottom : from.Top) : (above ? from.Right : from.Left);    // 隣の行の、足した行の側の辺
                var far = rows ? (above ? from.Top : from.Bottom) : (above ? from.Left : from.Right);
                var inner = Math.Min(near, far);
                // 横の辺（行を足すなら左右）は、結合の端の場所だけが持つ
                var side1 = i == (rows ? from.Col : from.Row) ? (rows ? from.Left : from.Top) : 0;
                var side2 = i == (rows ? from.LastCol : from.LastRow) ? (rows ? from.Right : from.Bottom) : 0;

                for (var n = 0; n < count; n++)
                {
                    var index = at + n;
                    if (Cover.ContainsKey(rows ? Key(index, i) : Key(i, index))) continue;   // またいで広がった結合の中
                    var cell = rows ? Touch(index, i) : Touch(i, index);
                    if (cell == null) continue;
                    cell.CopyLook(from);
                    cell.Text = null;
                    var outerEdge = above ? n == count - 1 : n == 0;   // 足した行のうち、隣から遠い端
                    var outward = outerEdge ? near : inner;            // 隣から遠い側の辺
                    if (rows)
                    {
                        cell.Left = side1;
                        cell.Right = side2;
                        cell.Bottom = above ? outward : inner;
                        cell.Top = above ? inner : outward;
                    }
                    else
                    {
                        cell.Top = side1;
                        cell.Bottom = side2;
                        cell.Right = above ? outward : inner;
                        cell.Left = above ? inner : outward;
                    }
                }

                inners[from] = inner;
            }

            // 隣の行の、足した行の側の辺は、中の線になる
            foreach (var pair in inners)
            {
                if (rows) { if (above) pair.Key.Bottom = pair.Value; else pair.Key.Top = pair.Value; }
                else { if (above) pair.Key.Right = pair.Value; else pair.Key.Left = pair.Value; }
            }
            Prune();
        }

        public void DeleteCols(int at, int count)
        {
            if (at < 0 || at >= ColCount) return;
            count = Math.Min(count, ColCount - at);
            if (count >= ColCount) count = ColCount - 1;
            if (count <= 0) return;
            for (var c = 0; c < ColCount; c++) SetWidth(c, WidthOf(c));
            Shift(count, at, false, false);
            Cols.RemoveRange(at, count);
            ColCount -= count;
        }

        /// <summary>
        /// セルを行（rows なら行、そうでなければ列）の向きにずらす。足すとき: at より後ろのセルを count だけ送り、at をまたぐ結合は広げる。
        /// 消すとき: 消す所のセルを捨て、後ろのセルを詰め、またぐ結合は縮める（残りが無ければ捨てる）。限りの外へ出たセルは捨てる。
        /// </summary>
        private void Shift(int count, int at, bool rows, bool insert)
        {
            var limit = rows ? MaxRows : MaxCols;
            var moved = new Dictionary<long, CellData>();
            foreach (var cell in _cells.Values)
            {
                var first = rows ? cell.Row : cell.Col;
                var span = rows ? cell.Rows : cell.Cols;
                var last = first + span - 1;

                if (insert)
                {
                    if (first >= at) first += count;
                    else if (last >= at) span += count;
                }
                else
                {
                    var end = at + count - 1;   // 消す所の最後
                    if (first > end)
                    {
                        first -= count;
                    }
                    else if (last >= at)
                    {
                        var removed = Math.Min(last, end) - Math.Max(first, at) + 1;
                        span -= removed;
                        if (span <= 0) continue;
                        first = Math.Min(first, at);
                    }
                }

                if (first >= limit) continue;
                if (first + span > limit) span = limit - first;

                if (rows)
                {
                    cell.Row = first;
                    cell.RowSpan = span > 1 ? span : 0;
                }
                else
                {
                    cell.Col = first;
                    cell.ColSpan = span > 1 ? span : 0;
                }
                moved[Key(cell.Row, cell.Col)] = cell;
            }
            _cells = moved;
            _cover = null;
            Prune();
        }

        // =====================================================================
        // コピー・貼り付け
        // =====================================================================

        /// <summary>範囲のセルの写し（Row・Col は範囲の左上からの数）。</summary>
        public List<CellData> CopyCells(CellRange range)
        {
            range = Expand(range);
            var list = new List<CellData>();
            foreach (var cell in _cells.Values.OrderBy(cell => cell.Row).ThenBy(cell => cell.Col))
            {
                if (!range.Contains(cell.Row, cell.Col)) continue;
                var copy = cell.Clone();
                copy.Row -= range.R1;
                copy.Col -= range.C1;
                list.Add(copy);
            }
            return list;
        }

        /// <summary>
        /// 写したセルを (row, col) を左上にして貼る（rows × cols の広さ）。貼る先にかかる結合は解き、貼る先の字・書式・罫線は置き換える。
        /// 貼った範囲を返す。
        /// </summary>
        public CellRange PasteCells(int row, int col, List<CellData> cells, int rows, int cols)
        {
            // 貼る広さは、写したセル（結合も）が収まるまで広げる（結合が貼る先の外のセルに重ならないように）
            foreach (var source in cells)
            {
                rows = Math.Max(rows, source.Row + source.Rows);
                cols = Math.Max(cols, source.Col + source.Cols);
            }
            var target = ClipToLimit(new CellRange(row, col, row + Math.Max(1, rows) - 1, col + Math.Max(1, cols) - 1));
            if (target.IsNone) return new CellRange(Math.Max(0, Math.Min(RowCount - 1, row)), Math.Max(0, Math.Min(ColCount - 1, col)), Math.Max(0, Math.Min(RowCount - 1, row)), Math.Max(0, Math.Min(ColCount - 1, col)));
            GrowTo(target);   // 貼るものが表より広ければ、表を広げる
            Unmerge(target);
            foreach (var old in _cells.Values.Where(cell => target.Contains(cell.Row, cell.Col)).ToList()) _cells.Remove(Key(old.Row, old.Col));

            foreach (var source in cells)
            {
                var r = row + source.Row;
                var c = col + source.Col;
                if (r < 0 || c < 0 || r >= MaxRows || c >= MaxCols) continue;
                var copy = source.Clone();
                copy.Row = r;
                copy.Col = c;
                copy.ColSpan = copy.ColSpan > 1 ? Math.Min(copy.ColSpan, MaxCols - c) : 0;
                copy.RowSpan = copy.RowSpan > 1 ? Math.Min(copy.RowSpan, MaxRows - r) : 0;
                if (copy.ColSpan <= 1) copy.ColSpan = 0;
                if (copy.RowSpan <= 1) copy.RowSpan = 0;
                _cells[Key(r, c)] = copy;
            }
            _cover = null;
            Prune();
            GrowTo(target);
            return target;
        }

        /// <summary>範囲が列・行の数の先に出ていれば、数をそこまで増やす（貼り付けたものが表より広いとき、表を広げる）。</summary>
        public void GrowTo(CellRange range)
        {
            // 増えた行・列の大きさは、最後の行・列と同じ（2026-12-14 のレビュー: 既定の 20・6 にすると、基準が 1 でない図では紙の上でつぶれる）
            var rows = RowCount;
            var cols = ColCount;
            var height = HeightOf(rows - 1);
            var width = WidthOf(cols - 1);
            if (range.R2 >= RowCount) RowCount = Math.Min(MaxRows, range.R2 + 1);
            if (range.C2 >= ColCount) ColCount = Math.Min(MaxCols, range.C2 + 1);
            GrowToCells();
            for (var r = rows; r < RowCount; r++) SetHeight(r, height);
            for (var c = cols; c < ColCount; c++) SetWidth(c, width);
        }

        /// <summary>範囲の字を、タブと改行で区切った文字にする（Excel へ貼れる形。改行・タブ・" を含む字は " で囲む）。</summary>
        public string ToTsv(CellRange range)
        {
            range = Expand(range);
            var text = new StringBuilder();
            for (var r = range.R1; r <= range.R2; r++)
            {
                for (var c = range.C1; c <= range.C2; c++)
                {
                    if (c > range.C1) text.Append('\t');
                    var cell = Get(r, c);
                    var value = cell == null ? string.Empty : cell.Text ?? string.Empty;
                    if (value.IndexOfAny(new[] { '\t', '\n', '\r', '"' }) >= 0) value = "\"" + value.Replace("\"", "\"\"") + "\"";
                    text.Append(value);
                }
                text.Append("\r\n");
            }
            return text.ToString();
        }

        /// <summary>タブと改行で区切った文字（Excel でコピーしたもの）を、行ごとの字の並びにする。" で囲んだ字の中の改行・タブはそのまま。</summary>
        public static List<List<string>> ParseTsv(string text)
        {
            var rows = new List<List<string>>();
            if (string.IsNullOrEmpty(text)) return rows;

            var row = new List<string>();
            var field = new StringBuilder();
            var quoted = false;
            var start = true;   // 欄の初めか（" で始まる欄だけを囲みとして読む）
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else quoted = false;
                    }
                    else if (ch != '\r') field.Append(ch);
                    continue;
                }

                if (ch == '"' && start)
                {
                    quoted = true;
                    start = false;
                }
                else if (ch == '\t')
                {
                    row.Add(field.ToString());
                    field.Clear();
                    start = true;
                }
                else if (ch == '\n' || ch == '\r')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(field.ToString());
                    field.Clear();
                    rows.Add(row);
                    row = new List<string>();
                    start = true;
                }
                else
                {
                    field.Append(ch);
                    start = false;
                }
            }
            if (field.Length > 0 || row.Count > 0)
            {
                row.Add(field.ToString());
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>
        /// 字の並び（ParseTsv）を (row, col) を左上にして入れる。書式・罫線は変えない。結合には、左上の場所に当たる字だけを入れる。
        /// 結合に覆われた場所に当たる字は捨てる（左上に入れると、貼る範囲の外の字を書き換えたり、同じセルに 2 回書いて先の字を消したりする）。
        /// 入れた範囲を返す（何も無ければ、その 1 つ）。
        /// </summary>
        public CellRange PasteText(int row, int col, List<List<string>> rows)
        {
            var width = 1;
            for (var r = 0; r < rows.Count; r++) width = Math.Max(width, rows[r].Count);
            var target = ClipToLimit(new CellRange(row, col, row + Math.Max(1, rows.Count) - 1, col + width - 1));
            if (target.IsNone) return new CellRange(Math.Max(0, Math.Min(RowCount - 1, row)), Math.Max(0, Math.Min(ColCount - 1, col)), Math.Max(0, Math.Min(RowCount - 1, row)), Math.Max(0, Math.Min(ColCount - 1, col)));
            GrowTo(target);   // 貼る字が表より広ければ、表を広げる
            for (var r = 0; r < rows.Count; r++)
            {
                for (var c = 0; c < rows[r].Count; c++)
                {
                    if (row + r < 0 || col + c < 0 || row + r >= RowCount || col + c >= ColCount) continue;
                    CellData owner;
                    if (Cover.TryGetValue(Key(row + r, col + c), out owner) && (owner.Row != row + r || owner.Col != col + c)) continue;   // 結合に覆われた場所
                    var cell = Touch(row + r, col + c);
                    if (cell != null) cell.Text = string.IsNullOrEmpty(rows[r][c]) ? null : rows[r][c];
                }
            }
            Prune();   // セルごとに掃除すると、大きな貼り付けで何秒も止まる
            return target;
        }
    }
}
