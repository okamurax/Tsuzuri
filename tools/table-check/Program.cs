using System;
using System.Collections.Generic;
using System.Text;
using TableEditor;

// 表エディタ（TableEditor/）の、画面に頼らない決まりの確かめ（2026-12-10）。
// シートの広さ（TableData.SheetExtent。TableGrid.Normalize が使う）が、上限より大きな表の字を切り捨てないか・書き戻しで字が消えないかを見る。
internal static class Program
{
    private static int _ng;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (detail != null ? "（" + detail + "）" : string.Empty));
        if (!ok) _ng++;
    }

    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Check("シートの広さ: 要る所の次まで", TableData.SheetExtent(50, 10, 10000) == 51);
        Check("シートの広さ: 上限で止める（空きは上限まで）", TableData.SheetExtent(20000, 10, 10000) == 10000);
        Check("シートの広さ: 字のある所は上限を超えても切らない", TableData.SheetExtent(100, 10500, 10000) == 10501, TableData.SheetExtent(100, 10500, 10000).ToString());
        // レビュー（2026-12-10）: 上限より大きな表で、最後の行の字を消すと、今のセル（その行）がシートの外に出て描かれなかった
        Check("シートの広さ: 上限の外の今のセル・選びの端もシートに残す", TableData.SheetExtent(11999, 11998, 10000, 11999) == 12000, TableData.SheetExtent(11999, 11998, 10000, 11999).ToString());
        Check("シートの広さ: 上限の中の今のセルは、今までどおり", TableData.SheetExtent(50, 10, 10000, 40) == 51);

        // 上限（10,000 行・702 列）より大きな表を開いて、Normalize と同じ手順で広さを合わせ、書き戻す（2026-12-10 のレビュー: 10,001 行目・703 列目の字が消えた）
        const int rows = 10001, columns = 703;
        var text = new StringBuilder();
        for (var r = 0; r < rows; r++)
        {
            var cells = new string[columns];
            for (var c = 0; c < columns; c++) cells[c] = (r == rows - 1 && c == 0) || (r == 0 && c == columns - 1) || (r == rows - 1 && c == columns - 1) ? "v" + r + "_" + c : string.Empty;
            text.Append(string.Join("\t", cells)).Append('\n');
        }
        var data = TableData.Parse(text.ToString());
        int lastRow, lastColumn;
        data.UsedRange(out lastRow, out lastColumn);
        var sheetRows = TableData.SheetExtent(Math.Max(lastRow + 1, 99), lastRow, 10000);
        var sheetColumns = TableData.SheetExtent(Math.Max(lastColumn + 1, 25), lastColumn, 702);
        data.EnsureSize(sheetRows, sheetColumns);
        data.TrimTo(sheetRows, sheetColumns);
        var back = data.ToExchange();
        Check("上限より大きな表: 最後の行・最後の列の字が書き戻しに残る",
              back.Contains("v" + (rows - 1) + "_0") && back.Contains("v0_" + (columns - 1)) && back.Contains("v" + (rows - 1) + "_" + (columns - 1)),
              data.RowCount + " 行 × " + data.ColumnCount + " 列");

        Console.WriteLine(_ng == 0 ? "全部 OK" : "NG: " + _ng);
        return _ng == 0 ? 0 : 1;
    }
}
