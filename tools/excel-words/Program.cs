using System;
using Tsuzuri.Office;

// Excel の台本の断る語（ExcelScriptWords。2026-12-12）の確かめ。
// 呼び出しとして書いた語は断り、文字・コメント・変数の名前の中の語は通すか。分けられない書き方は、見落とさない側（断る）に倒れているか。
internal static class Program
{
    private static int _failed;

    private static int Main()
    {
        // --- 断る: 呼び出しとして書いたもの ---
        Refuse("Save", "$wb.Save()", "Save");
        Refuse("SaveAs", "$wb.SaveAs('C:\\x.xlsx')", "Save");
        Refuse("Saved に代入", "$wb.Saved = $true", "Save");
        Refuse("Close", "$excel.ActiveWorkbook.Close()", "Close");
        Refuse("Quit", "$excel.Quit()", "Quit");
        Refuse("DisplayAlerts", "$excel.DisplayAlerts = $false", "DisplayAlerts");
        Refuse("Workbooks.Open", "$excel.Workbooks.Open('C:\\x.xlsx')", ".Open");
        Refuse("Run", "$excel.Run('Macro1')", ".Run");
        Refuse("Stop-Process", "Stop-Process -Name excel", "Stop-Process");
        Refuse("名前を文字にした呼び出し", "$wb.'Save'()", null);
        Refuse("名前を文字にした呼び出し（ほかの名前）", "$wb.'Foo'()", null);
        Refuse("名前を変数にした呼び出し", "$wb.$m()", null);
        Refuse("パスを渡した Workbooks.Add", "$excel.Workbooks.Add('C:\\t.xltx')", null);
        Refuse("文字のあとの呼び出し", "$ws.Range('A1').Value2 = 'Saved'; $wb.Save()", "Save");
        Refuse("コメントのあとの行", "# 合計を書く\n$wb.Close()", "Close");
        Refuse("{} で囲んだ変数", "${wb}.Save()", "Save");

        // --- 断る: 文字の中にコードがあるもの・分けられない書き方（見落とさない側に倒す） ---
        Refuse("\"…\" の中の $( )", "\"x $($wb.Save()) y\"", "Save");
        Refuse("\"…\" の中の $( )（読むだけでも）", "\"Total: $($wb.Saved)\"", "Save");
        Refuse("閉じていない '…'", "$x = 'abc\n$wb.Save()", "Save");
        Refuse("閉じていない \"…\"", "$x = \"abc\n$wb.Save()", "Save");
        Refuse("here-string の中の '", "$x = @'\nit's\n'@\n$wb.Save() # 'x'", "Save");
        Refuse("here-string（\"）の中の $( )", "$x = @\"\n$($wb.Save())\n\"@", "Save");
        Refuse("閉じていない here-string", "$x = @'\nabc\n$wb.Save()", "Save");
        Refuse("` で逃がした '", "Write-Output `'x; $wb.Save(); $y = 'z'", "Save");
        Refuse("語の途中の #", "$a#b; $wb.Save()", "Save");
        Refuse("語の途中の <#", "$x = 1<# $wb.Save() #>", "Save");
        Refuse("閉じていない <#", "<# note\n$wb.Save()", "Save");
        Refuse("全角の引用符（PowerShell は引用符として読む）", "$ws.Range(‘A1’).Value2 = ‘Save’", "Save");

        // --- 断る: 見直しで見つかったすり抜け（2026-12-12） ---
        Refuse("$( の中の引用符で \"…\" の終わりを見誤る", "Write-Output \"Name: $($ws.Name -replace \"'\", '')\"\n$wb.Save()\n$x = 'a'", "Save");
        Refuse("$( の中の \"", "$t = \"$('\"')\"; $wb.Save(); $u = 'x'", "Save");
        Refuse("; のあとのコメントの中の '", "$a = 1;# it's here\n$wb.Save()\n$b = 'x'", "Save");
        Refuse("数のあとの <# の中の '", "$x = 1<# ' #> ; $wb.Save(); $y = 'a'", "Save");
        Refuse("全角の ’ で閉じる", "$a = 'abc’; $wb.Save(); $b = 'x'", "Save");
        Refuse("全角の ‘ で始める", "$a = ‘x'; $wb.Save(); $b = 'y'", "Save");
        Refuse("全角の ” で閉じる", "$a = \"abc”; $wb.Save(); $b = \"x\"", "Save");
        Refuse("’' の逃がし", "$a = 'it’'s'; $wb.Save(); $b = 'x'", "Save");
        Refuse("${…} の中の '", "${a'} = 1; $wb.Save(); ${b'} = 2", "Save");
        Refuse("${…} の中の #", "${a #} = 1; $wb.Close()", "Close");
        Refuse("CR だけの改行で終わるコメント", "# note\r$wb.Save()", "Save");
        Refuse("名前を文字にしたプロパティ", "$wb.'Saved' = $true", null);
        Refuse("名前を変数にしたプロパティ", "$wb.$p = $true", null);

        // --- 断る: 2 回目の見直しで見つかったすり抜け（2026-12-12） ---
        Refuse("\"…\" の中の ${…} の \"", "$t = \"x ${a\"} y\"; $wb.Save(); $u = \"z\"", "Save");
        Refuse("括弧で書いたメンバーの名前", "$wb.('Save')()", null);
        Refuse("括弧で書いたプロパティの名前", "$wb.('Saved') = $true", null);
        Refuse("CR だけの改行の here-string", "$x = @'\rit's\r'@\r$wb.Save()\r$y = 'a'", "Save");

        // --- 通す: 文字・コメント・変数の名前の中の語 ---
        Allow("シート名", "$ws = $wb.Worksheets.Item('Unsaved')");
        Allow("見出しを書く", "$ws.Range('A1').Value2 = 'Saved'");
        Allow("比べる", "if ($ws.Name -eq 'Save Plan') { 'found' }");
        Allow("\"…\" の中の語と変数", "\"Saved: $total\"");
        Allow("\"…\" の中の Close", "$ws.Range('B1').Value2 = \"Close date\"");
        Allow("'' で逃がした '", "$ws.Range('A1').Value2 = 'it''s saved'");
        Allow("\"\" で逃がした \"", "$ws.Range('A1').Value2 = \"say \"\"save\"\" now\"");
        Allow("` で逃がした \"", "$ws.Range('A1').Value2 = \"a `\"save`\" b\"");
        Allow("行のコメント", "$ws.Range('A1').Value2 = 1   # save later (by the user)");
        Allow("行の頭のコメント", "# do not close the book\n$ws.Range('A1').Value2 = 1");
        Allow("ブロックのコメント", "<# do not save #>\n$ws.Range('A1').Value2 = 1");
        Allow("変数の名前", "$unsaved = 0; $saveCount = 1; $savings = $ws.Range('A1').Value2");
        Allow("here-string（'）", "$x = @'\nSave the file. Quit.\n'@");
        Allow("here-string（\"・$( なし）", "$x = @\"\nSaved by $user\n\"@");
        Allow("いくつもの文字", "$ws.Cells.Item(1,1).Value2 = 'Save'; $ws.Cells.Item(1,2).Value2 = 'Kill switch'; $ws.Cells.Item(1,3).Value2 = 'Quit'");
        Allow("文字の中の .Open(", "$ws.Range('A1').Value2 = 'x.Open(1)'");
        Allow("; のあとのコメント", "$x = 1;# save later");
        Allow(") のあとのコメント", "$x = ($y)# save");
        Allow("範囲付きの変数", "$script:saved = 1; $global:closeCount = 0");
        Allow("{} の変数", "${saved count} = 1");
        Allow("範囲の .. のあとの変数", "foreach ($i in 1..$n) { $i }");
        Allow("文字の . ", "$parts = $s -split '.'; $t = \"a.\" + 'b'");
        Allow("'…' の中の全角の “”", "$ws.Range('A1').Value2 = 'He said “hi”'; $ws.Range('A2').Value2 = 'Saved'");
        Allow("\"…\" の中の全角の ’", "$ws.Range('A1').Value2 = \"Don’t\"; $ws.Range('A2').Value2 = 'Saved'");
        Allow("here-string の中の全角の ’", "$x = @'\nDon’t save\n'@");
        Allow("文字を分けて書く", "Write-Output ('Saved: ' + $n); Write-Output 'Done.'");
        Allow("ふつうの台本", "$ws = $excel.ActiveSheet\nforeach ($r in $ws.UsedRange.Rows) { $r.Cells.Item(1,1).Text }");

        // --- 断るわけに出す「何行目から後ろは全部見たか」 ---
        Whole("$( のあとの行で断る", "$n = 1\nWrite-Output \"Rows: $($n)\"\n$ws.Range('A1').Value2 = 'Saved'", 2);
        Whole("CR だけの改行", "$x = 'Saved'\r$y = 1", -1);
        Whole("ふつうに断る", "$ws.Range('A1').Value2 = 'x'\n$wb.Save()", 0);

        _failed += Formulas.Run();

        Console.WriteLine(_failed == 0 ? "OK" : "NG: " + _failed);
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>断ること。word を渡したら、返る語がそれと同じ（大文字・小文字を区別しない）であること。</summary>
    private static void Refuse(string name, string script, string word)
    {
        var found = ExcelScriptWords.Find(script);
        if (found == null) Fail(name, "断らなかった");
        else if (word != null && !string.Equals(found, word, StringComparison.OrdinalIgnoreCase)) Fail(name, "返った語が違う: " + found);
    }

    private static void Whole(string name, string script, int line)
    {
        int whole;
        if (ExcelScriptWords.Find(script, out whole) == null) Fail(name, "断らなかった");
        else if (whole != line) Fail(name, "行の番号が違う: " + whole);
    }

    private static void Allow(string name, string script)
    {
        var found = ExcelScriptWords.Find(script);
        if (found != null) Fail(name, "断った: " + found);
    }

    private static void Fail(string name, string why)
    {
        _failed++;
        Console.WriteLine("NG " + name + ": " + why);
    }
}
