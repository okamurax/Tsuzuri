using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using DrawingEditor;

// 図エディタの表（図形の 1 つ）の中身（DrawingEditor/CellTable.cs）の、画面に頼らない決まりの確かめ（2026-12-14）。
// 本体の CellTable をそのままコンパイルして動かす。
internal static class Program
{
    private static int _ng;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (!ok && detail != null ? "（" + detail + "）" : string.Empty));
        if (!ok) _ng++;
    }

    private static string Write(CellTable sheet)
    {
        sheet.BeforeWrite();
        try
        {
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(CellTable)).WriteObject(stream, sheet);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
        finally
        {
            sheet.AfterWrite();
        }
    }

    private static CellTable Read(string json, out List<string> problems)
    {
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
        {
            var sheet = (CellTable)new DataContractJsonSerializer(typeof(CellTable)).ReadObject(stream);
            problems = sheet.AfterRead();
            return sheet;
        }
    }

    private static CellTable Read(string json)
    {
        List<string> problems;
        return Read(json, out problems);
    }

    /// <summary>広い表（100 列 × 100 行）。決まりを 1 つずつ見るときに、表の端を気にしないで済むように。</summary>
    private static CellTable Big()
    {
        return new CellTable { ColCount = 100, RowCount = 100 };
    }

    private static CellRange R(string text)
    {
        var parts = text.Split(':');
        int r1, c1, r2, c2;
        CellTable.TryParseRef(parts[0], out r1, out c1);
        CellTable.TryParseRef(parts[parts.Length - 1], out r2, out c2);
        return new CellRange(r1, c1, r2, c2);
    }

    private static CellData At(CellTable sheet, string cell)
    {
        var range = R(cell);
        return sheet.Get(range.R1, range.C1);
    }

    private static void Set(CellTable sheet, string cell, string text)
    {
        var range = R(cell);
        sheet.SetText(range.R1, range.C1, text);
    }

    private static string Text(CellTable sheet, string cell)
    {
        var range = R(cell);
        return sheet.TextOf(range.R1, range.C1);
    }

    /// <summary>セルの中身を、比べられる文字にする（場所=字 を上から・左から）。</summary>
    private static string Dump(CellTable sheet)
    {
        return string.Join(" ", sheet.AllCells().Select(cell => CellTable.RefOf(cell.Row, cell.Col) + "=" + (cell.Text ?? "")
            + (cell.IsMerged ? "[" + cell.Rows + "x" + cell.Cols + "]" : "")));
    }

    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);

        // ---- 場所の呼び名 ----
        Check("列の呼び名: A・Z・AA・AB・ZZ・AAA", CellTable.ColName(0) == "A" && CellTable.ColName(25) == "Z" && CellTable.ColName(26) == "AA" && CellTable.ColName(27) == "AB" && CellTable.ColName(701) == "ZZ" && CellTable.ColName(702) == "AAA");
        var roundTrip = true;
        for (var c = 0; c < CellTable.MaxCols; c++)
        {
            int row, col;
            if (!CellTable.TryParseRef(CellTable.RefOf(7, c), out row, out col) || row != 7 || col != c) roundTrip = false;
        }
        Check("場所の呼び名: すべての列で往復する", roundTrip);
        int pr, pc;
        Check("場所を読む: 小文字・$ も読む", CellTable.TryParseRef("$b$12", out pr, out pc) && pr == 11 && pc == 1);
        foreach (var bad in new[] { null, "", "B", "12", "B0", "B-1", "1B", "B2:C3", "B 2", "あ1", "B2x", "A5001", CellTable.ColName(CellTable.MaxCols) + "1", "ZZZZZZZZZZ1", "A99999999999999999999" })
            Check("場所を読む: 読めない形は断る「" + (bad ?? "null") + "」", !CellTable.TryParseRef(bad, out pr, out pc));
        Check("場所を読む: 限りの端は読む", CellTable.TryParseRef(CellTable.ColName(CellTable.MaxCols - 1) + CellTable.MaxRows, out pr, out pc) && pr == CellTable.MaxRows - 1 && pc == CellTable.MaxCols - 1);
        Check("範囲の呼び名", new CellRange(3, 3, 1, 1).ToString() == "B2:D4" && new CellRange(0, 0, 0, 0).ToString() == "A1");

        // ---- 列の幅・行の高さ ----
        var s = new CellTable { X = 10, Y = 5, ColWidth = 20, RowHeight = 6 };
        s.SetWidth(1, 35);
        s.SetHeight(2, 12);
        Check("列の左の端: 幅を変えた列の後ろは、その分ずれる", s.LeftOf(0) == 10 && s.LeftOf(1) == 30 && s.LeftOf(2) == 65 && s.LeftOf(5) == 125);
        Check("行の上の端", s.TopOf(0) == 5 && s.TopOf(2) == 17 && s.TopOf(3) == 29 && s.TopOf(4) == 35);
        Check("位置から列: 境はその右の列", s.ColAt(10) == 0 && s.ColAt(29.9) == 0 && s.ColAt(30) == 1 && s.ColAt(64.9) == 1 && s.ColAt(65) == 2 && s.ColAt(125) == 5);
        Check("位置から列: 左より外は -1・数でない値も -1", s.ColAt(9.9) == -1 && s.ColAt(double.NaN) == -1 && s.RowAt(4.9) == -1 && s.RowAt(double.NaN) == -1);
        Check("位置から列: 限りより右は最後の列", s.ColAt(1e12) == CellTable.MaxCols - 1 && s.RowAt(1e12) == CellTable.MaxRows - 1 && s.ColAt(double.PositiveInfinity) == CellTable.MaxCols - 1);
        var consistent = true;
        for (var c = 0; c < 40; c++) if (s.ColAt(s.LeftOf(c) + s.WidthOf(c) / 2) != c) consistent = false;
        for (var r = 0; r < 40; r++) if (s.RowAt(s.TopOf(r) + s.HeightOf(r) / 2) != r) consistent = false;
        Check("位置から列・行: 端の計算と合う", consistent);
        s.SetWidth(3, double.NaN);
        s.SetWidth(-1, 10);
        s.SetWidth(CellTable.MaxCols, 10);
        s.SetWidth(4, 0);
        s.SetWidth(5, 1e12);
        Check("列の幅: 数でない値・限りの外の列は入れない。小さすぎ・大きすぎは限りに収める", s.WidthOf(3) == 20 && s.WidthOf(4) == CellTable.MinSize && s.WidthOf(5) == CellTable.MaxSize);

        // ---- 字・何も持たないセル ----
        s = Big();
        Check("新しい表は、何も持たない", s.CellCount == 0);
        Set(s, "B2", "あ");
        Check("字を入れると、持つ", s.CellCount == 1 && Text(s, "B2") == "あ");
        Set(s, "B2", "");
        Check("字を消すと、何も持たないセルは捨てる", s.CellCount == 0);
        s = Big();
        s.Format(R("A1:C3"), cell => cell.Fill = "#DCE8F8");
        Check("書式: 範囲のセルに当たる", s.CellCount == 9 && At(s, "C3").Fill == "#DCE8F8");
        s.Format(R("A1:C3"), cell => cell.Fill = null);
        Check("書式: 既定に戻したセルは捨てる", s.CellCount == 0);
        Check("限りの外のセルは作らない", s.Touch(-1, 0) == null && s.Touch(0, CellTable.MaxCols) == null && s.Touch(CellTable.MaxRows, 0) == null);

        // ---- そろっているか ----
        s = Big();
        s.Format(R("A1:B2"), cell => cell.Bold = true);
        bool bold;
        Check("そろっているか: 範囲がみな太字", s.Same(R("A1:B2"), cell => cell.Bold, out bold) && bold);
        Check("そろっているか: 持っていないセルが混ざれば、そろっていない", !s.Same(R("A1:C2"), cell => cell.Bold, out bold));
        Check("そろっているか: 何も無い範囲は既定の値", s.Same(R("D5:E6"), cell => cell.Bold, out bold) && !bold);
        s.Merge(R("A1:B2"));
        Check("そろっているか: 結合に覆われた場所は数えない", s.Same(R("A1:B2"), cell => cell.Bold, out bold) && bold);

        // ---- 結合 ----
        s = Big();
        Set(s, "B2", "左上でない字");
        Set(s, "C3", "捨てる字");
        s.Format(R("A1"), cell => cell.Fill = "#FFF3C4");
        Check("結合: 1 つのセルは結合しない", !s.Merge(R("A1")));
        Check("結合する", s.Merge(R("A1:C3")));
        Check("結合: 初めに字のあるセルの字が残り、ほかは捨てる。書式は左上", Dump(s) == "A1=左上でない字[3x3]" && At(s, "A1").Fill == "#FFF3C4", Dump(s));
        Check("結合: 覆われた場所の持ち主は左上", ReferenceEquals(s.Owner(2, 2), At(s, "A1")) && s.Area(1, 1).ToString() == "A1:C3" && s.TextOf(2, 1) == "左上でない字");
        Check("結合: ちょうどその範囲か", s.IsMergedArea(R("A1:C3")) && !s.IsMergedArea(R("A1:B2")) && s.HasMerge(R("C3:D4")) && !s.HasMerge(R("D4:E5")));
        Check("結合: またぐ範囲は、結合を含むまで広げる", s.Expand(R("C3:D4")).ToString() == "A1:D4" && s.Expand(R("E5")).ToString() == "E5");
        Set(s, "B2", "覆われた場所に入れた字");
        Check("結合: 覆われた場所に入れた字は、左上に入る", Dump(s) == "A1=覆われた場所に入れた字[3x3]", Dump(s));
        s.Format(R("B2"), cell => cell.Bold = true);
        Check("結合: 覆われた場所への書式は、左上に当たる（覆われたセルは作らない）", s.CellCount == 1 && At(s, "A1").Bold);
        Set(s, "D1", "隣");
        s.Merge(R("C3:D4"));
        Check("結合: 結合をまたいで結合すると、広げた範囲が 1 つになる", Dump(s) == "A1=覆われた場所に入れた字[4x4]", Dump(s));
        Check("結合を解く", s.Unmerge(R("B2")) && Dump(s) == "A1=覆われた場所に入れた字" && !s.Unmerge(R("A1:D4")));
        s = Big();
        s.Merge(R("A1:B1"));
        Check("結合: 字も書式も無くても、結合は残る", s.CellCount == 1 && At(s, "A1").IsMerged);

        // ---- 罫線 ----
        s = Big();
        s.SetBorders(R("B2:C3"), BorderKind.All, 0.25);
        var grid = true;
        for (var r = 1; r <= 3; r++) for (var c = 1; c <= 2; c++) if (s.LineAbove(r, c) != 0.25) grid = false;
        for (var r = 1; r <= 2; r++) for (var c = 1; c <= 3; c++) if (s.LineLeftOf(r, c) != 0.25) grid = false;
        Check("罫線・格子: 範囲のすべての境に線", grid);
        Check("罫線・格子: 範囲の外には引かない", s.LineAbove(1, 0) == 0 && s.LineAbove(1, 3) == 0 && s.LineLeftOf(0, 1) == 0 && s.LineLeftOf(3, 1) == 0 && s.LineAbove(4, 1) == 0);
        s.SetBorders(R("B2:C3"), BorderKind.Outer, 0.6);
        Check("罫線・外枠: 外側だけ太くなり、中の線は細いまま", s.LineAbove(1, 1) == 0.6 && s.LineAbove(3, 2) == 0.6 && s.LineLeftOf(1, 1) == 0.6 && s.LineLeftOf(2, 3) == 0.6 && s.LineAbove(2, 1) == 0.25 && s.LineLeftOf(1, 2) == 0.25);
        s.SetBorders(R("B2:C3"), BorderKind.None, 0);
        Check("罫線・消す: 範囲の線がすべて消え、セルも残らない", s.CellCount == 0, Dump(s));

        // 隣のセルが持っている線を、こちらの範囲から消す・細くする
        s = Big();
        s.SetBorders(R("B2"), BorderKind.All, 0.6);
        s.SetBorders(R("B3"), BorderKind.None, 0);
        Check("罫線・消す: 隣のセルが持つ境の線も消える（B2 の下を B3 から消す）", s.LineAbove(2, 1) == 0 && s.LineAbove(1, 1) == 0.6);
        s.SetBorders(R("C2"), BorderKind.Left, 0.25);
        Check("罫線: 隣が太い線を持つ境を細く引き直すと、細くなる", s.LineLeftOf(1, 2) == 0.25);
        s = Big();
        s.SetBorders(R("B2:D2"), BorderKind.Bottom, 0.25);
        Check("罫線・下: 範囲の下の辺だけ", s.LineAbove(2, 1) == 0.25 && s.LineAbove(2, 3) == 0.25 && s.LineAbove(1, 1) == 0 && s.LineLeftOf(1, 1) == 0 && s.LineAbove(2, 4) == 0);
        s.SetBorders(R("A1"), BorderKind.Top, 0.25);
        s.SetBorders(R("A1"), BorderKind.Left, 0.25);
        Check("罫線: 表の端（上・左）にも引ける", s.LineAbove(0, 0) == 0.25 && s.LineLeftOf(0, 0) == 0.25);
        s.SetBorders(R("A1"), BorderKind.All, -1);
        Check("罫線: 太さが正でなければ細い線", s.LineAbove(0, 0) == CellTable.ThinLine);

        // 結合と罫線
        s = Big();
        s.Merge(R("B2:C3"));
        s.SetBorders(R("B2"), BorderKind.All, 0.25);
        Check("罫線: 結合したセルは外側だけ（中に線は無い）", s.LineAbove(1, 1) == 0.25 && s.LineAbove(1, 2) == 0.25 && s.LineAbove(3, 2) == 0.25 && s.LineLeftOf(2, 1) == 0.25 && s.LineLeftOf(2, 3) == 0.25
            && s.LineAbove(2, 1) == 0 && s.LineAbove(2, 2) == 0 && s.LineLeftOf(1, 2) == 0 && s.LineLeftOf(2, 2) == 0);
        s = Big();
        s.SetBorders(R("B2:C3"), BorderKind.All, 0.25);
        s.Merge(R("B2:C3"));
        Check("罫線: 格子を引いてから結合すると、外枠が残り、中の線は消える", s.LineAbove(1, 1) == 0.25 && s.LineAbove(3, 1) == 0.25 && s.LineLeftOf(1, 1) == 0.25 && s.LineLeftOf(1, 3) == 0.25 && s.LineAbove(2, 1) == 0 && s.LineLeftOf(1, 2) == 0 && s.CellCount == 1, Dump(s));
        s = Big();
        s.SetBorders(R("B2:C3"), BorderKind.All, 0.25);
        Check("罫線: 線は範囲の中のセルが持つ（外のセルは作らない）", s.CellCount == 4 && s.AllCells().All(cell => cell.Top > 0 && cell.Bottom > 0 && cell.Left > 0 && cell.Right > 0));
        var bordered = s.CopyCells(R("B2:C3"));
        s.PasteCells(5, 5, bordered, 2, 2);
        Check("罫線: コピーして貼ると、外枠の右と下も付いてくる", s.LineAbove(7, 5) == 0.25 && s.LineLeftOf(5, 7) == 0.25 && s.LineAbove(5, 6) == 0.25);
        s.DeleteRows(1, 1);
        Check("罫線: 行を消しても、残った行の線はそのまま", s.LineAbove(1, 1) == 0.25 && s.LineAbove(2, 1) == 0.25);

        // ---- 行・列を足す・消す ----
        s = Big();
        Set(s, "A1", "a");
        Set(s, "A2", "b");
        Set(s, "A3", "c");
        Set(s, "B3", "d");
        s.SetHeight(1, 10);
        s.InsertRows(1, 2);
        Check("行を足す: 後ろのセルが送られる", Dump(s) == "A1=a A4=b A5=c B5=d", Dump(s));
        Check("行を足す: 決めた高さも送られる", s.HeightOf(1) == s.RowHeight && s.HeightOf(3) == 10);
        s.DeleteRows(1, 2);
        Check("行を消す: 元に戻る", Dump(s) == "A1=a A2=b A3=c B3=d" && s.HeightOf(1) == 10, Dump(s));
        s.DeleteRows(1, 1);
        Check("行を消す: 消した行のセルは無くなり、後ろが詰まる", Dump(s) == "A1=a A2=c B2=d" && s.HeightOf(1) == s.RowHeight, Dump(s));
        s.InsertCols(0, 1);
        Check("列を足す", Dump(s) == "B1=a B2=c C2=d", Dump(s));
        s.DeleteCols(1, 1);
        Check("列を消す", Dump(s) == "B2=d", Dump(s));

        s = Big();
        Set(s, "B2", "結合");
        s.Merge(R("B2:C4"));
        s.InsertRows(2, 1);
        Check("行を足す: またぐ結合は広がる", Dump(s) == "B2=結合[4x2]", Dump(s));
        s.DeleteRows(2, 2);
        Check("行を消す: またぐ結合は縮む", Dump(s) == "B2=結合[2x2]", Dump(s));
        s.DeleteRows(0, 2);
        Check("行を消す: 結合の上の行を消すと、残りが上へ詰まる（字は残る）", Dump(s) == "B1=結合[1x2]", Dump(s));
        s.DeleteCols(1, 2);
        Check("列を消す: 結合をすべて消すと、無くなる", s.CellCount == 0, Dump(s));
        s = new CellTable { ColCount = 2, RowCount = CellTable.MaxRows };
        Set(s, "A" + CellTable.MaxRows, "端");
        s.InsertRows(0, 1);
        Check("行を足す: 行の数が限りに届いていれば、足さない（セルは動かない）", s.RowCount == CellTable.MaxRows && Dump(s) == "A" + CellTable.MaxRows + "=端", Dump(s));
        s = new CellTable { ColCount = 2, RowCount = CellTable.MaxRows - 1 };
        s.InsertRows(0, 5);
        Check("行を足す: 限りを超える分は足さない", s.RowCount == CellTable.MaxRows);
        s = Big();
        Set(s, "A1", "a");
        s.InsertRows(-1, 1);
        s.InsertRows(0, 0);
        s.DeleteRows(CellTable.MaxRows, 1);
        s.DeleteCols(0, -3);
        Check("行・列を足す消す: おかしな値では何もしない", Dump(s) == "A1=a");

        // ---- 列・行の数の決まった表（図形の 1 つ） ----
        s = new CellTable { ColCount = 3, RowCount = 2, ColWidth = 20, RowHeight = 6, X = 100, Y = 50 };
        Check("表の広さ: 列の幅・行の高さの合計", s.TotalWidth == 60 && s.TotalHeight == 12 && s.Bounds.ToString() == "A1:C2" && s.LeftOf(3) == 160 && s.TopOf(2) == 62);
        Check("表の外にセルは作らない", s.Touch(2, 0) == null && s.Touch(0, 3) == null && s.Touch(1, 2) != null);
        s.Format(R("A1:C2"), cell => cell.Fill = null);
        Set(s, "D1", "外");
        Set(s, "A3", "外");
        Check("表の外に字は入らない", s.CellCount == 0);
        s.Format(R("B2:E5"), cell => cell.Bold = true);
        Check("書式: 表の外へはみ出した範囲は、中の分だけに当たる", Dump(s) == "B2= C2=", Dump(s));
        Check("結合: 表の外の範囲は結合しない・はみ出した範囲は中の分だけ", !s.Merge(R("D1:E2")) && s.Merge(R("B1:E1")) && Dump(s) == "B1=[1x2] B2= C2=", Dump(s));
        s.SetBorders(R("D4:F6"), BorderKind.All, 0.25);
        Check("罫線: 表の外の範囲には何もしない", Dump(s) == "B1=[1x2] B2= C2=" && At(s, "B2").Top == 0);
        s.Scale(2, 0.5);
        Check("大きさを変える: 列の幅・行の高さが同じ割合で変わる", s.TotalWidth == 120 && s.TotalHeight == 6 && s.WidthOf(1) == 40 && s.HeightOf(0) == 3 && s.ColCount == 3);
        s.Scale(double.NaN, -1);
        Check("大きさを変える: 数でない・負の割合では変えない", s.TotalWidth == 120 && s.TotalHeight == 6);

        // 行・列を足すと、隣の書式と罫線を引き継ぐ（表の形が続く）
        s = new CellTable { ColCount = 2, RowCount = 2, ColWidth = 20, RowHeight = 6 };
        s.SetBorders(s.Bounds, BorderKind.All, 0.25);
        s.SetBorders(s.Bounds, BorderKind.Outer, 0.6);
        s.Format(R("A2:B2"), cell => { cell.Fill = "#DCE8F8"; cell.Align = "center"; });
        s.SetHeight(1, 9);
        Set(s, "A2", "字");
        s.InsertRows(s.RowCount, 1);
        Check("行を最後に足す: 行が増え、高さは上の行と同じ", s.RowCount == 3 && s.HeightOf(2) == 9 && s.TotalHeight == 24);
        Check("行を最後に足す: 書式は上の行から写り、字は写らない", At(s, "A3") != null && At(s, "A3").Fill == "#DCE8F8" && At(s, "B3").Align == "center" && Text(s, "A3") == "" && Text(s, "A2") == "字");
        Check("行を最後に足す: 上の行との境は細い線、外枠（下・左・右）は太いまま外へ移る",
            s.LineAbove(2, 0) == 0.25 && s.LineAbove(2, 1) == 0.25 && s.LineAbove(3, 0) == 0.6 && s.LineAbove(3, 1) == 0.6 && s.LineLeftOf(2, 0) == 0.6 && s.LineLeftOf(2, 2) == 0.6 && s.LineLeftOf(2, 1) == 0.25
            && s.LineAbove(0, 0) == 0.6 && s.LineAbove(1, 0) == 0.25, Dump(s));
        s.InsertCols(0, 1);
        Check("列を先頭に足す: 右の列との境は細い線、外枠（左・上・下）は太いまま外へ移る",
            s.ColCount == 3 && s.WidthOf(0) == 20 && s.LineLeftOf(0, 0) == 0.6 && s.LineLeftOf(0, 1) == 0.25 && s.LineLeftOf(1, 1) == 0.25 && s.LineAbove(0, 0) == 0.6 && s.LineAbove(3, 0) == 0.6 && s.LineAbove(1, 0) == 0.25
            && s.LineLeftOf(0, 3) == 0.6 && At(s, "A3").Fill == "#DCE8F8" && Text(s, "B2") == "字", Dump(s));
        s.InsertRows(1, 2);
        Check("行を途中に足す: 足した行も格子になり、前後の線は変わらない",
            s.RowCount == 5 && s.LineAbove(1, 1) == 0.25 && s.LineAbove(2, 1) == 0.25 && s.LineAbove(3, 1) == 0.25 && s.LineLeftOf(1, 0) == 0.6 && s.LineLeftOf(2, 3) == 0.6 && s.LineLeftOf(2, 2) == 0.25
            && s.LineAbove(5, 0) == 0.6 && Text(s, "B4") == "字" && At(s, "B2").Fill == null, Dump(s));
        s = new CellTable { ColCount = 2, RowCount = 2 };
        s.SetBorders(R("A1:B2"), BorderKind.Outer, 0.25);
        s.InsertRows(2, 1);
        Check("行を足す: 外枠だけの表の下に足すと、足した行も外枠だけ（中に線は増えない）", s.LineAbove(2, 0) == 0 && s.LineAbove(1, 0) == 0 && s.LineAbove(3, 0) == 0.25 && s.LineAbove(3, 1) == 0.25 && s.LineLeftOf(2, 0) == 0.25 && s.LineLeftOf(2, 2) == 0.25 && s.LineLeftOf(2, 1) == 0 && s.LineAbove(0, 0) == 0.25, Dump(s));
        s = new CellTable { ColCount = 3, RowCount = 2 };
        s.SetBorders(s.Bounds, BorderKind.All, 0.25);
        s.Merge(R("A2:B2"));
        s.InsertRows(2, 1);
        Check("行を足す: 上の行が横の結合なら、覆う場所ごとに写す（結合は増えない。結合の中だった境に線は引かない）", s.RowCount == 3 && At(s, "A3") != null && At(s, "B3") != null && At(s, "C3").Bottom == 0.25 && s.LineAbove(3, 0) == 0.25 && s.LineAbove(3, 1) == 0.25
            && s.LineLeftOf(2, 0) == 0.25 && s.LineLeftOf(2, 1) == 0 && s.LineLeftOf(2, 2) == 0.25 && !s.HasMerge(R("A3:C3")), Dump(s));
        s = new CellTable { ColCount = 2, RowCount = 3 };
        s.SetBorders(s.Bounds, BorderKind.All, 0.25);
        s.Merge(R("A2:A3"));
        s.InsertRows(3, 1);
        Check("行を足す: 上の行が縦の結合なら、その場所には写さない（隣の行だけでは形が決まらない）", s.RowCount == 4 && At(s, "A4") == null && At(s, "B4") != null && At(s, "A2").RowSpan == 2, Dump(s));
        s = new CellTable { ColCount = 3, RowCount = 3 };
        Set(s, "B2", "残る");
        s.DeleteRows(0, 10);
        Check("行を消す: 全部は消せない（1 行は残る）", s.RowCount == 1);
        s.DeleteCols(1, 5);
        Check("列を消す: 最後までなら、その分だけ消える", s.ColCount == 1);
        s.DeleteCols(0, 1);
        Check("列を消す: 1 列だけの表では消さない", s.ColCount == 1 && s.RowCount == 1);
        s = new CellTable { ColCount = 2, RowCount = 2, ColWidth = 20, RowHeight = 6 };
        var grown = s.PasteText(1, 1, CellTable.ParseTsv("1\t2\t3\n4\t5\t6\n7\t8\t9"));
        Check("字の貼り付け: 表より広ければ、表を広げる", grown.ToString() == "B2:D4" && s.ColCount == 4 && s.RowCount == 4 && Text(s, "D4") == "9" && s.TotalWidth == 80);
        var signature = s.Signature();
        s.SetWidth(3, 33);
        Check("中身の印: 列の幅が変われば変わる・写しは同じ", s.Signature() != signature && s.Clone().Signature() == s.Signature() && s.Clone().ColCount == 4);

        // 2026-12-14 のレビュー: 隣の行に横の結合があると、足した行のその列に書式も罫線も入らず、表の下の外枠が欠けた
        s = new CellTable { ColCount = 3, RowCount = 3 };
        s.SetBorders(s.Bounds, BorderKind.All, 0.25);
        s.SetBorders(s.Bounds, BorderKind.Outer, 0.6);
        s.Merge(R("A3:B3"));
        s.InsertRows(3, 1);
        Check("行を足す: 上の行が横の結合でも、足した行に外枠が続く（結合は増えない）",
            s.RowCount == 4 && !s.HasMerge(R("A4:C4")) && s.LineAbove(4, 0) == 0.6 && s.LineAbove(4, 1) == 0.6 && s.LineAbove(4, 2) == 0.6 && s.LineLeftOf(3, 0) == 0.6 && s.LineLeftOf(3, 3) == 0.6
            && s.LineAbove(3, 0) == 0.25 && s.LineAbove(3, 1) == 0.25 && s.LineAbove(3, 2) == 0.25, Dump(s));
        s = new CellTable { ColCount = 3, RowCount = 3 };
        s.SetBorders(s.Bounds, BorderKind.All, 0.25);
        s.Merge(R("C2:C3"));
        s.InsertCols(3, 1);
        Check("列を足す: 左の列が縦の結合でも、足した列に線が続く", s.ColCount == 4 && s.LineLeftOf(1, 4) == 0.25 && s.LineLeftOf(2, 4) == 0.25 && s.LineAbove(1, 3) == 0.25 && s.LineAbove(3, 3) == 0.25 && !s.HasMerge(R("D1:D3")), Dump(s));
        // 2026-12-14 のレビュー: 貼り付けで広がった行・列が、既定の 20・6 になった（基準が 1 でない図では、紙の上でつぶれる）
        s = new CellTable { ColCount = 2, RowCount = 2 };
        s.SetWidth(0, 40); s.SetWidth(1, 50); s.SetHeight(0, 12); s.SetHeight(1, 14);
        s.PasteText(0, 0, CellTable.ParseTsv("1\t2\t3\n4\t5\t6\n7\t8\t9"));
        Check("字の貼り付け: 広がった列・行は、最後の列・行と同じ大きさ", s.ColCount == 3 && s.RowCount == 3 && s.WidthOf(2) == 50 && s.HeightOf(2) == 14, s.WidthOf(2) + " " + s.HeightOf(2));

        // 2026-12-14 のレビュー（別の会話）: 結合にかかる字の貼り付けが、貼る範囲の外の字を書き換えた・同じセルに 2 回書いて先の字が消えた
        s = new CellTable { ColCount = 3, RowCount = 3 };
        Set(s, "B1", "元の字");
        s.Merge(R("B1:B2"));
        s.PasteText(1, 0, CellTable.ParseTsv("x\ty"));
        Check("字の貼り付け: 貼る範囲の外に左上のある結合には書かない（範囲の外の字は変わらない）", Text(s, "B1") == "元の字" && Text(s, "A2") == "x" && At(s, "B1").RowSpan == 2, Dump(s));
        s = new CellTable { ColCount = 3, RowCount = 2 };
        s.Merge(R("A1:B1"));
        s.PasteText(0, 0, CellTable.ParseTsv("1\t\t3"));
        Check("字の貼り付け: 結合には左上の場所の字だけが入る（覆われた場所の空欄で消えない）", Text(s, "A1") == "1" && Text(s, "C1") == "3" && At(s, "A1").ColSpan == 2, Dump(s));
        s.PasteText(0, 0, CellTable.ParseTsv("1\t2\t3"));
        Check("字の貼り付け: 結合に覆われた場所の字は捨てる（左上の字を書き換えない）", Text(s, "A1") == "1" && Text(s, "C1") == "3", Dump(s));

        // 2026-12-14 のレビュー（別の会話）: 結合が鎖のようにつながる表では、範囲を広げるのが 64 回で打ち切られ、結合が重なったファイルを書けた
        s = new CellTable { ColCount = 200, RowCount = 3 };
        for (var c = 0; c + 1 < 200; c += 2) s.Merge(new CellRange(c % 4 == 0 ? 0 : 1, c, c % 4 == 0 ? 0 : 1, c + 1));   // 行 1 と行 2 に、互い違いの横の結合
        for (var c = 1; c + 1 < 199; c += 2) s.Merge(new CellRange(2, c, 2, c + 1));
        var chain = new CellTable { ColCount = 200, RowCount = 2 };
        for (var c = 0; c + 1 < 200; c += 2) chain.Merge(new CellRange(0, c, 0, c + 1));      // A1:B1, C1:D1, …
        for (var c = 1; c + 1 < 200; c += 2) chain.Merge(new CellRange(1, c, 1, c + 1));      // B2:C2, D2:E2, …（上の結合と 1 列ずつずれて、鎖になる）
        Check("範囲を広げる: 鎖のようにつながる結合を、最後まで含める", chain.Expand(R("A1:A2")).ToString() == "A1:" + CellTable.ColName(199) + "2", chain.Expand(R("A1:A2")).ToString());
        chain.Merge(R("A1:A2"));
        List<string> chainProblems;
        Read(Write(chain), out chainProblems);
        Check("結合: 鎖のようにつながる結合をまたいで結合しても、書いたものを読むと誤りが無い", chainProblems.Count == 0 && chain.CellCount == 1, chainProblems.Count + " 件 / セル " + chain.CellCount);

        // 2026-12-14 のレビュー（別の会話）: 限りの中の大きな表で、貼り付けと読み込みが何秒も止まった（セルごと・結合ごとに全部のセルをなめていた）
        var watch = System.Diagnostics.Stopwatch.StartNew();
        s = new CellTable { ColCount = 1, RowCount = 1 };
        var bigRows = new List<List<string>>();
        for (var r = 0; r < 500; r++) bigRows.Add(Enumerable.Range(0, 200).Select(c => "v" + r + "," + c).ToList());
        s.PasteText(0, 0, bigRows);
        var pasteMs = watch.ElapsedMilliseconds;
        Check("字の貼り付け: 10 万セルでも 2 秒かからない", s.CellCount == 100000 && Text(s, "B2") == "v1,1" && pasteMs < 2000, pasteMs + " ms");
        var bigJson = new StringBuilder("{\"cols\":[");
        for (var c = 0; c < 200; c++) bigJson.Append(c == 0 ? "" : ",").Append("10");
        bigJson.Append("],\"rows\":[");
        for (var r = 0; r < 400; r++) bigJson.Append(r == 0 ? "" : ",").Append("5");
        bigJson.Append("],\"cells\":[");
        for (var r = 0; r < 400; r++)
            for (var c = 0; c < 200; c += 2) bigJson.Append(r == 0 && c == 0 ? "" : ",").Append("{\"cell\":\"").Append(CellTable.RefOf(r, c)).Append("\",\"text\":\"m\",\"colspan\":2}");
        bigJson.Append("]}");
        watch.Restart();
        List<string> bigProblems;
        var bigBack = Read(bigJson.ToString(), out bigProblems);
        var readMs = watch.ElapsedMilliseconds;
        Check("読み込み: 4 万個の結合でも 2 秒かからない", bigBack.CellCount == 40000 && bigProblems.Count == 0 && readMs < 2000, readMs + " ms");

        // 2026-12-14 のレビュー（別の会話）: 最後の列の縦の結合から Tab を押すと、次の行へ行かずに行を足した
        s = new CellTable { ColCount = 3, RowCount = 3 };
        s.Merge(R("C1:C3"));
        int tabRow, tabCol;
        bool tabAdd;
        var tabOk = s.TabTarget(0, 2, false, out tabRow, out tabCol, out tabAdd);
        Check("Tab: 最後の列の縦の結合から、たどって来た行の次の行の左端へ（行を足さない）", tabOk && tabRow == 1 && tabCol == 0 && !tabAdd, tabRow + "," + tabCol + " 足す=" + tabAdd);
        tabOk = s.TabTarget(1, 1, false, out tabRow, out tabCol, out tabAdd);
        Check("Tab: 縦の結合へは、同じ行のまま入る", tabOk && tabRow == 1 && tabCol == 2 && !tabAdd, tabRow + "," + tabCol);
        tabOk = s.TabTarget(1, 2, false, out tabRow, out tabCol, out tabAdd);
        Check("Tab: 縦の結合の途中の行からも、その次の行へ", tabOk && tabRow == 2 && tabCol == 0 && !tabAdd, tabRow + "," + tabCol + " 足す=" + tabAdd);
        tabOk = s.TabTarget(2, 2, false, out tabRow, out tabCol, out tabAdd);
        Check("Tab: 最後の行の右端からは、行を足してその左端へ", tabOk && tabRow == 3 && tabCol == 0 && tabAdd, tabRow + "," + tabCol + " 足す=" + tabAdd);
        tabOk = s.TabTarget(1, 0, true, out tabRow, out tabCol, out tabAdd);
        Check("Shift+Tab: 行の左端からは、前の行の右端へ", tabOk && tabRow == 0 && tabCol == 2 && !tabAdd, tabRow + "," + tabCol);
        tabOk = s.TabTarget(0, 0, true, out tabRow, out tabCol, out tabAdd);
        Check("Shift+Tab: 最初のセルからは動かない", !tabOk, tabRow + "," + tabCol);
        s = new CellTable { ColCount = 4, RowCount = 2 };
        s.Merge(R("B1:C1"));
        tabOk = s.TabTarget(0, 1, false, out tabRow, out tabCol, out tabAdd);
        Check("Tab: 横の結合は 1 つとして越える", tabOk && tabRow == 0 && tabCol == 3, tabRow + "," + tabCol);
        tabOk = s.TabTarget(0, 3, true, out tabRow, out tabCol, out tabAdd);
        var tabBack = s.Area(tabRow, tabCol);
        tabOk = tabOk && s.TabTarget(0, tabBack.C1, true, out tabRow, out tabCol, out tabAdd);
        Check("Shift+Tab: 横の結合は 1 つとして越える", tabOk && tabRow == 0 && tabCol == 0, tabRow + "," + tabCol);

        // 幅・高さをそろえる
        s = new CellTable { ColCount = 4, RowCount = 3, ColWidth = 20, RowHeight = 6 };
        s.SetWidth(1, 50);
        s.Even(false, 1, 1);
        Check("幅をそろえる: 1 列だけを選んでいれば、表のすべての列を等分する（表の幅は変わらない）", s.WidthOf(0) == 27.5 && s.WidthOf(1) == 27.5 && s.WidthOf(3) == 27.5 && s.TotalWidth == 110);
        s.SetWidth(2, 12.5);
        s.Even(false, 3, 2);
        Check("幅をそろえる: 範囲を選んでいれば、その列だけを等分する（逆向きの範囲も）", s.WidthOf(2) == 20 && s.WidthOf(3) == 20 && s.WidthOf(0) == 27.5 && s.TotalWidth == 95);
        s.SetHeight(0, 12);
        s.Even(true, 0, 9);
        Check("高さをそろえる: 表の外まで選んでも、表の中の行を等分する", s.HeightOf(0) == 8 && s.HeightOf(2) == 8 && s.TotalHeight == 24);
        s = new CellTable { ColCount = 1, RowCount = 1 };
        s.Even(false, 0, 0);
        Check("幅をそろえる: 1 列だけの表では何もしない", s.ColCount == 1 && s.WidthOf(0) == CellTable.DefaultColWidth);

        // ---- コピー・貼り付け ----
        s = Big();
        Set(s, "A1", "見出し");
        s.Format(R("A1"), cell => { cell.Fill = "#2F4A7A"; cell.Color = "#FFFFFF"; cell.Bold = true; });
        Set(s, "B2", "x");
        s.Merge(R("A1:B1"));
        var copied = s.CopyCells(R("A1:B2"));
        Set(s, "E6", "消える");
        s.Merge(R("D5:D6"));
        var pasted = s.PasteCells(4, 3, copied, 2, 2);
        Check("セルの貼り付け: 字・書式・結合ごと写り、貼る先は置き換わる", pasted.ToString() == "D5:E6" && Text(s, "D5") == "見出し" && At(s, "D5").Bold && At(s, "D5").ColSpan == 2 && At(s, "D5").RowSpan == 0 && Text(s, "E6") == "x", Dump(s));
        Check("セルの貼り付け: 元は変わらない", Text(s, "A1") == "見出し" && At(s, "A1").IsMerged && Text(s, "B2") == "x");
        s.PasteCells(CellTable.MaxRows - 1, CellTable.MaxCols - 1, copied, 2, 2);
        Check("セルの貼り付け: 限りの外へはみ出す分は捨て、結合は限りで切る", s.Get(CellTable.MaxRows - 1, CellTable.MaxCols - 1) != null && !s.Get(CellTable.MaxRows - 1, CellTable.MaxCols - 1).IsMerged);

        s = Big();
        Set(s, "A1", "a\tb");
        Set(s, "B1", "改\n行");
        Set(s, "A2", "\"引用\"");
        var tsv = s.ToTsv(R("A1:B2"));
        var parsed = CellTable.ParseTsv(tsv);
        Check("字の書き出し: タブ・改行・\" を含む字も、読み直すと元どおり", parsed.Count == 2 && parsed[0].Count == 2 && parsed[0][0] == "a\tb" && parsed[0][1] == "改\n行" && parsed[1][0] == "\"引用\"" && parsed[1][1] == "", tsv);
        parsed = CellTable.ParseTsv("1\t2\t3\r\n4\t\t6\r\n");
        Check("字の読み込み: Excel の範囲（タブと改行）", parsed.Count == 2 && string.Join("|", parsed[0]) == "1|2|3" && string.Join("|", parsed[1]) == "4||6");
        Check("字の読み込み: 最後の行に改行が無くても読む・空なら何も無い", CellTable.ParseTsv("a\tb").Count == 1 && CellTable.ParseTsv("a\n\nb").Count == 3 && CellTable.ParseTsv("").Count == 0 && CellTable.ParseTsv(null).Count == 0);
        Check("字の読み込み: 欄の途中の \" は字のまま", CellTable.ParseTsv("5\" の板\tb")[0][0] == "5\" の板");
        s = Big();
        s.Format(R("B2"), cell => cell.Fill = "#DCE8F8");
        var where = s.PasteText(1, 1, CellTable.ParseTsv("1\t2\r\n3\t4\r\n"));
        Check("字の貼り付け: 今のセルを左上にして入り、書式は変わらない", where.ToString() == "B2:C3" && Dump(s) == "B2=1 C2=2 B3=3 C3=4" && At(s, "B2").Fill == "#DCE8F8", Dump(s));
        Check("字を消す: 書式は残る", s.ClearText(R("B2:C3")) && Dump(s) == "B2=" && !s.ClearText(R("B2:C3")), Dump(s));

        // ---- ファイルの往復 ----
        s = new CellTable { X = 3, Y = 4, ColWidth = 25, RowHeight = 7, ColCount = 3, RowCount = 4 };
        s.SetWidth(2, 40);
        s.SetHeight(0, 12);
        Set(s, "A1", "題");
        s.Format(R("A1"), cell => { cell.Size = 14; cell.Bold = true; cell.Align = "center"; cell.VAlign = "top"; cell.Wrap = true; cell.Fill = "#DCE8F8"; cell.Color = "#C62828"; });
        s.Merge(R("A1:C1"));
        s.SetBorders(R("A1:C3"), BorderKind.All, 0.25);
        Set(s, "B3", "改\n行");
        var json = Write(s);
        var back = Read(json);
        Check("往復: 書いて読むと、同じ中身", Write(back) == json, json);
        var a1 = At(back, "A1");
        Check("往復: 列・行の数と、どの列・行の大きさも戻る（左上は書かない。図形の左上）", back.ColCount == 3 && back.RowCount == 4 && back.WidthOf(0) == 25 && back.WidthOf(2) == 40 && back.HeightOf(0) == 12 && back.HeightOf(3) == 7
            && back.X == 0 && back.Y == 0 && json.Contains("\"cols\":[25,25,40]") && json.Contains("\"rows\":[12,7,7,7]") && !json.Contains("\"x\"") && !json.Contains("colWidth"), json);
        Check("往復: 字・書式・結合・罫線", a1 != null && a1.Text == "題" && a1.Size == 14 && a1.Bold && a1.Align == "center" && a1.VAlign == "top" && a1.Wrap && a1.Fill == "#DCE8F8" && a1.Color == "#C62828"
            && a1.ColSpan == 3 && Text(back, "B3") == "改\n行" && back.LineAbove(3, 2) == 0.25 && back.LineLeftOf(2, 0) == 0.25);
        Check("往復: 書いたあとも、元の表はそのまま使える", Text(s, "A1") == "題" && s.Cells == null && s.CellCount == back.CellCount);
        Check("往復: 既定の値の欄は書かない", !json.Contains("\"bold\":false") && !json.Contains("\"rowspan\"") && json.Contains("\"cell\":\"A1\""), json);
        var clone = s.Clone();
        Set(clone, "A1", "写しだけ変える");
        clone.SetWidth(2, 99);
        Check("写し: 写しを変えても元は変わらない", Text(s, "A1") == "題" && s.WidthOf(2) == 40 && Write(s) == json);

        // ---- 崩れたファイル（AI や手で書いた JSON） ----
        List<string> problems;
        back = Read("{}", out problems);
        Check("崩れ: 何も無い表は、既定の大きさの 1 列 × 1 行", back.CellCount == 0 && back.ColCount == 1 && back.RowCount == 1 && back.WidthOf(0) == CellTable.DefaultColWidth && back.HeightOf(0) == CellTable.DefaultRowHeight && problems.Count == 0);
        back = Read("{\"x\":1e999,\"colWidth\":-5,\"rowHeight\":0,\"cols\":[0,-3,30,1e999],\"rows\":[]}", out problems);
        Check("崩れ: 数でない・負の大きさは既定に直す（列の数は、並びの長さのまま）", back.ColCount == 4 && back.RowCount == 1 && back.WidthOf(0) == CellTable.DefaultColWidth && back.WidthOf(1) == CellTable.DefaultColWidth && back.WidthOf(2) == 30 && back.WidthOf(3) == CellTable.DefaultColWidth);
        back = Read("{\"cols\":[10,10],\"rows\":[5],\"cells\":[{\"cell\":\"D3\",\"text\":\"先\"},{\"cell\":\"A1\",\"colspan\":3,\"rowspan\":2}]}", out problems);
        Check("崩れ: cols・rows より先にセル（結合も）があれば、列・行の数をそこまで増やす（捨てない）", back.ColCount == 4 && back.RowCount == 3 && Text(back, "D3") == "先" && problems.Count == 0 && back.WidthOf(1) == 10 && back.WidthOf(3) == CellTable.DefaultColWidth);
        back = Read("{\"cells\":[null,{\"text\":\"場所なし\"},{\"cell\":\"B2:C3\",\"text\":\"範囲\"},{\"cell\":\"ZZZZ1\",\"text\":\"外\"},{\"cell\":\"b2\",\"text\":\"ok\"},{\"cell\":\"B2\",\"text\":\"重なり\"}]}", out problems);
        Check("崩れ: 場所の読めないセル・限りの外・重なったセルは捨てて、わけを返す", Dump(back) == "B2=ok" && problems.Count == 4, Dump(back) + " / " + string.Join(" / ", problems));
        back = Read("{\"cells\":[{\"cell\":\"A1\",\"text\":\"a\",\"align\":\"middle\",\"valign\":\"center\",\"size\":-3,\"top\":-1,\"left\":1e999,\"right\":99,\"colspan\":-2,\"rowspan\":1,\"fill\":\"\",\"color\":\" \"}]}", out problems);
        a1 = At(back, "A1");
        Check("崩れ: 知らないそろえ方・負の大きさ・数でない線・負の結合は既定に直す", a1.Align == null && a1.VAlign == null && a1.Size == 0 && a1.Top == 0 && a1.Left == 0 && a1.Right == 5 && !a1.IsMerged && a1.Fill == null && a1.Color == null);
        back = Read("{\"cells\":[{\"cell\":\"A1\",\"text\":\"左上\",\"colspan\":2,\"rowspan\":2},{\"cell\":\"B2\",\"text\":\"覆われる\"},{\"cell\":\"B1\",\"colspan\":3,\"text\":\"重なる結合\"},{\"cell\":\"D4\",\"text\":\"外\"}]}", out problems);
        Check("崩れ: 結合に覆われたセル・重なった結合は捨てて、わけを返す", Dump(back) == "A1=左上[2x2] D4=外" && problems.Count >= 2, Dump(back) + " / " + string.Join(" / ", problems));
        back = Read("{\"cells\":[{\"cell\":\"" + CellTable.ColName(CellTable.MaxCols - 1) + CellTable.MaxRows + "\",\"text\":\"端\",\"colspan\":50,\"rowspan\":50}]}", out problems);
        Check("崩れ: 限りを越える結合は、限りで切る", !back.Get(CellTable.MaxRows - 1, CellTable.MaxCols - 1).IsMerged && problems.Count == 0);
        var many = new StringBuilder("{\"cols\":[");
        for (var i = 0; i < CellTable.MaxCols + 500; i++) many.Append(i == 0 ? "" : ",").Append("7");
        many.Append("]}");
        back = Read(many.ToString(), out problems);
        Check("崩れ: 限りより多い列の幅は切る", back.ColCount == CellTable.MaxCols && back.TotalWidth == 7 * CellTable.MaxCols);

        // ---- でたらめな操作を続けても、決まりが崩れない ----
        var random = new Random(20261214);
        var broken = (string)null;
        for (var round = 0; round < 300 && broken == null; round++)
        {
            var sheet = new CellTable { ColCount = 1 + random.Next(7), RowCount = 1 + random.Next(7) };
            for (var step = 0; step < 60 && broken == null; step++)
            {
                var range = new CellRange(random.Next(8), random.Next(8), random.Next(8), random.Next(8));
                switch (random.Next(11))
                {
                    case 0: sheet.SetText(range.R1, range.C1, random.Next(3) == 0 ? "" : "t" + step); break;
                    case 1: sheet.Merge(range); break;
                    case 2: sheet.Unmerge(range); break;
                    case 3: sheet.SetBorders(range, (BorderKind)random.Next(7), random.Next(2) == 0 ? 0.25 : 0.6); break;
                    case 4: sheet.InsertRows(range.R1, 1 + random.Next(2)); break;
                    case 5: sheet.DeleteRows(range.R1, 1 + random.Next(2)); break;
                    case 6: sheet.InsertCols(range.C1, 1 + random.Next(2)); break;
                    case 7: sheet.DeleteCols(range.C1, 1 + random.Next(2)); break;
                    case 8: sheet.Format(range, cell => cell.Fill = random.Next(2) == 0 ? null : "#DCE8F8"); break;
                    case 9: sheet.PasteCells(range.R1, range.C1, sheet.CopyCells(new CellRange(random.Next(8), random.Next(8), random.Next(8), random.Next(8))), range.RowCount, range.ColCount); break;
                    case 10: sheet.ClearText(range); break;
                }

                // 決まり: 結合は重ならない・結合に覆われた場所にセルは無い・何も持たないセルは無い・書いて読むと同じ
                var cells = sheet.AllCells();
                var seen = new HashSet<long>();
                if (sheet.ColCount < 1 || sheet.RowCount < 1 || sheet.ColCount > CellTable.MaxCols || sheet.RowCount > CellTable.MaxRows) broken = "列・行の数がおかしい " + sheet.ColCount + "×" + sheet.RowCount;
                if (!(sheet.TotalWidth > 0) || !(sheet.TotalHeight > 0)) broken = "表の広さが無い";
                foreach (var cell in cells)
                {
                    if (cell.LastRow >= sheet.RowCount || cell.LastCol >= sheet.ColCount) broken = "表の外にセルがある " + CellTable.RefOf(cell.Row, cell.Col);
                    if (cell.IsBlank) broken = "何も持たないセルが残った " + CellTable.RefOf(cell.Row, cell.Col);
                    for (var r = cell.Row; r <= cell.LastRow; r++)
                        for (var c = cell.Col; c <= cell.LastCol; c++)
                            if (!seen.Add(((long)r << 20) | (uint)c)) broken = "セルが重なった " + CellTable.RefOf(r, c);
                }
                if (broken != null) break;
                var text = Write(sheet);
                List<string> found;
                var again = Read(text, out found);
                if (found.Count > 0) broken = "書いたものを読むと、わけが返った: " + string.Join(" / ", found);
                else if (Write(again) != text) broken = "書いて読むと変わった";
                else if (again.ColCount != sheet.ColCount || again.RowCount != sheet.RowCount) broken = "書いて読むと、列・行の数が変わった";
                if (broken != null) broken += "（" + round + " 回目の " + step + " 手目。" + Dump(sheet) + "）";
            }
        }
        Check("でたらめな操作を続けても、結合が重ならず、表の外にセルが出ず、書いて読むと同じ", broken == null, broken);

        Console.WriteLine();
        Console.WriteLine(_ng == 0 ? "すべて OK" : "NG が " + _ng + " 件");
        return _ng == 0 ? 0 : 1;
    }
}
