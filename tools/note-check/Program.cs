using System;
using System.Collections.Generic;
using System.Linq;
using Tsuzuri;

// ターミナルごとの付箋の決まり（Tsuzuri/NoteRules.cs）の確かめ。bash tools/note-check.sh から動かす。
internal static class Program
{
    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (ok || detail == null ? string.Empty : "（" + detail + "）"));
        if (!ok) _failed++;
    }

    private static int Main()
    {
        const string folder = @"C:\Apps\Tsuzuri\notes\0123456789ab";
        const string unc = @"\\Mac\Home\Apps\Tsuzuri\notes\0123456789ab";

        // 書いてよい
        Check("直下の .md", NoteRules.CanWrite(folder, folder + @"\メモ.md"));
        Check("/ で書いても同じ", NoteRules.CanWrite(folder, "C:/Apps/Tsuzuri/notes/0123456789ab/a.md"));
        Check("大文字小文字は問わない（Windows のパス）", NoteRules.CanWrite(folder, @"c:\apps\tsuzuri\NOTES\0123456789AB\表.MD"));
        Check("共有（\\\\Mac\\Home）の上", NoteRules.CanWrite(unc, unc + @"\要約 2026-12-12 1030 題.md") && NoteRules.CanWrite(unc, "//Mac/Home/Apps/Tsuzuri/notes/0123456789ab/a.md"));
        Check("フォルダの終わりの区切りはあってもよい", NoteRules.CanWrite(folder + @"\", folder + @"\a.md"));

        // 書かせない（尋ねる）
        var refused = new Dictionary<string, string>
        {
            { "exe の隣の app.json", @"C:\Apps\Tsuzuri\app.json" },
            { "notes の直下", @"C:\Apps\Tsuzuri\notes\a.md" },
            { "ほかのターミナルのフォルダ", @"C:\Apps\Tsuzuri\notes\ba9876543210\a.md" },
            { "下のフォルダ", folder + @"\sub\a.md" },
            { ".. で上へ", folder + @"\..\..\app.json" },
            { ".. で上へ出て戻る .md", folder + @"\..\0123456789ab\a.md" },
            { ". の区切り", folder + @"\.\a.md" },
            { "空の区切り", folder + @"\\a.md" },
            { ".md でない", folder + @"\a.txt" },
            { ".md の後ろに点", folder + @"\a.md." },
            { ".md の後ろに空白", folder + @"\a.md " },
            { "ADS（:）", folder + @"\a.md:secret" },
            { "ADS の名前で .md", folder + @"\a:b.md" },
            { "ワイルドカード", folder + @"\*.md" },
            { "隠しファイル", folder + @"\.a.md" },
            { "名前が .md だけ", folder + @"\.md" },
            { "予約の名前", folder + @"\NUL.md" },
            { "予約の名前（拡張子つき）", folder + @"\con.txt.md" },
            { "予約の名前（COM1）", folder + @"\COM1.md" },
            { "題の終わりに点", folder + @"\a..md" },
            { "相対のパス", @"notes\0123456789ab\a.md" },
            { "ドライブの相対", @"C:Apps\Tsuzuri\notes\0123456789ab\a.md" },
            { "\\\\?\\ の形", @"\\?\C:\Apps\Tsuzuri\notes\0123456789ab\a.md" },
            { "\\\\.\\ の形", @"\\.\C:\Apps\Tsuzuri\notes\0123456789ab\a.md" },
            { "似た名前のフォルダ", @"C:\Apps\Tsuzuri\notes\0123456789abc\a.md" },
            { "空", string.Empty },
            { "null", null },
            { "長すぎる名前", folder + @"\" + new string('あ', 130) + ".md" },
            { "制御の文字", folder + "\\a\tb.md" },
            // 図の付箋（.json）。.png は Tsuzuri が作るので書かせない
            { "図の画像（.png）", folder + @"\図.png" },
            { "下のフォルダの .json", folder + @"\sub\図.json" },
            { "ほかのターミナルの .json", @"C:\Apps\Tsuzuri\notes\ba9876543210\図.json" },
            { "notes の直下の .json", @"C:\Apps\Tsuzuri\notes\図.json" },
            { "exe の隣の mesh.json", @"C:\Apps\Tsuzuri\mesh.json" },
            { ".. で上の app.json", folder + @"\..\..\app.json" },
            { "名前が .json だけ", folder + @"\.json" },
            { "隠しの .json", folder + @"\.a.json" },
            { ".json の後ろに点", folder + @"\a.json." },
            { ".json の ADS", folder + @"\a.json:b" },
            { "予約の名前の .json", folder + @"\NUL.json" },
            { "長すぎる名前の .json", folder + @"\" + new string('あ', 122) + ".json" },
            { ".jsonl", folder + @"\a.jsonl" },
        };
        foreach (var item in refused)
            Check("書かせない: " + item.Key, !NoteRules.CanWrite(folder, item.Value), item.Value);
        Check("図の付箋: 直下の .json は書ける", NoteRules.CanWrite(folder, folder + @"\図 2026-12-15 103000.json") && NoteRules.CanWrite(folder, "c:/apps/tsuzuri/notes/0123456789AB/構成.JSON")
                                              && NoteRules.CanWrite(folder, folder + @"\" + new string('あ', 120) + ".json") && NoteRules.CanWrite(folder, folder + @"\" + new string('あ', 120) + ".md"));
        Check("図の付箋: 名前の決まり", NoteRules.IsDrawingName("図.json") && !NoteRules.IsDrawingName("図.md") && !NoteRules.IsDrawingName("図.png") && !NoteRules.IsNoteName("図.json") && !NoteRules.IsDrawingName(null));
        Check("図の付箋: 種類は拡張子で決まる（要約にならない）", NoteRules.KindOf("図.json") == NoteKind.Drawing && NoteRules.KindOf("要約 Claude.json") == NoteKind.Drawing && NoteRules.KindOf("要約 2026-12-12 1030 題.JSON") == NoteKind.Drawing
                                              && !NoteRules.IsSummary("図.json") && !NoteRules.IsSummary("要約 Claude.json") && !NoteRules.IsSummary("メモ.md"));
        Check("フォルダが壊れていれば書かせない", !NoteRules.CanWrite(@"notes\0123456789ab", @"notes\0123456789ab\a.md") && !NoteRules.CanWrite(null, folder + @"\a.md") && !NoteRules.CanWrite(folder + @"\..", @"C:\Apps\Tsuzuri\notes\a.md"));

        // 中か（並べ直すきっかけ）
        Check("中: 下のフォルダも", NoteRules.Inside(@"C:\Apps\Tsuzuri\notes", folder + @"\a.md") && !NoteRules.Inside(@"C:\Apps\Tsuzuri\notes", @"C:\Apps\Tsuzuri\notes2\a.md") && !NoteRules.Inside(@"C:\Apps\Tsuzuri\notes", @"C:\Apps\Tsuzuri\notes"));

        // 印
        var key = NoteRules.NewKey();
        Check("印: 新しい印は印の形", NoteRules.IsKey(key) && NoteRules.NewKey() != key, key);
        Check("印: ほかの形は使わない", !NoteRules.IsKey(null) && !NoteRules.IsKey("..") && !NoteRules.IsKey("0123456789AB") && !NoteRules.IsKey("0123456789ab/") && !NoteRules.IsKey("0123456789a"));

        // 要約
        Check("要約: 要約の形の名前だけ", NoteRules.IsSummary("要約 2026-12-12 1030.md") && NoteRules.IsSummary(NoteRules.ClaudeSummaryName) && NoteRules.IsSummary("要約 引き継ぎ 2026-12-12 1030 題.md")
                                && !NoteRules.IsSummary("メモ 要約.md") && !NoteRules.IsSummary("要約 ページ.md") && !NoteRules.IsSummary(null));

        // カード
        string title;
        List<string> preview;
        NoteRules.ReadCard("# 調べた機器\n\n| IP | 名前 |\n|---|:---:|\n| 192.168.1.1 | ルーター |\n```\ncode\n```\n## 次\n- a\n- b\n- c\n", "x.md", out title, out preview);
        Check("カード: 題は初めの「# 」の行", title == "調べた機器", title);
        Check("カード: 表の区切り・コードの囲みは飛ばし、見出しの # を外す", preview.SequenceEqual(new[] { "| IP | 名前 |", "| 192.168.1.1 | ルーター |", "code", "次" }), string.Join(" / ", preview));
        NoteRules.ReadCard("本文だけ\n", "メモ.md", out title, out preview);
        Check("カード: 題が無ければファイルの名前", title == "メモ" && preview.SequenceEqual(new[] { "本文だけ" }), title);
        NoteRules.ReadCard(null, "a.md", out title, out preview);
        Check("カード: 空でも落ちない", title == "a" && preview.Count == 0);
        NoteRules.ReadCard("# 題\r\n" + new string('x', 200) + "\r\n\u0007鈴", "a.md", out title, out preview);
        Check("カード: 長い行は切り、制御の文字は空白に", preview[0].Length == 81 && preview[1] == "鈴", string.Join(" / ", preview));
        Check("今の状態の 1 行: 改行を空白に", NoteRules.Clean("a\nb\r\n  c") == "a b c", NoteRules.Clean("a\nb\r\n  c"));

        // 復元の題（2026-12-12 の見直し: カードの題は空白を詰めるので、「#1  題」の 2 つの空白で分けると題が取れなかった）
        NoteRules.ReadCard("# 要約 — #1  ログイン修正\n本文", "要約 2026-12-12 1030 ログイン修正.md", out title, out preview);
        Check("要約の題: カードの題から元の題を取り出す（空白を詰めたあとでも）", NoteRules.SummaryTopic(title) == "ログイン修正", NoteRules.SummaryTopic(title));
        Check("要約の題: いろいろな形", NoteRules.SummaryTopic("要約 — #12 題 2") == "題 2" && NoteRules.SummaryTopic("#3  題") == "題" && NoteRules.SummaryTopic("要約 - 題だけ") == "題だけ"
                                     && NoteRules.SummaryTopic("要約 — #1") == null && NoteRules.SummaryTopic("要約") == null && NoteRules.SummaryTopic(null) == null && NoteRules.SummaryTopic("#1#2") == null,
              NoteRules.SummaryTopic("要約 — #12 題 2") + " / " + NoteRules.SummaryTopic("#3  題") + " / " + NoteRules.SummaryTopic("要約 - 題だけ"));
        // 復元を重ねても「（続き）」を重ねない。題の無い要約はファイルの名前が題になるので、日時と種類の語を外す（2026-12-12 の 2 回目の見直し）
        Check("要約の題: 終わりの（続き）を外す", NoteRules.SummaryTopic("要約 — #2  ログイン修正（続き）") == "ログイン修正" && NoteRules.SummaryTopic("要約 — #2  題（続き）（続き）") == "題",
              NoteRules.SummaryTopic("要約 — #2  題（続き）（続き）"));
        Check("要約の題: ファイルの名前の日時と種類の語を外す", NoteRules.SummaryTopic("要約 2026-12-12 1030 題") == "題" && NoteRules.SummaryTopic("要約 引き継ぎ 2026-12-12 1030 題") == "題"
                                     && NoteRules.SummaryTopic("要約 2026-12-12 1030") == null && NoteRules.SummaryTopic("要約 Claude") == null && NoteRules.SummaryTopic("要約 2026-12-12 1030 題 (2)") == "題",
              NoteRules.SummaryTopic("要約 2026-12-12 1030 題") + " / " + NoteRules.SummaryTopic("要約 引き継ぎ 2026-12-12 1030 題") + " / " + NoteRules.SummaryTopic("要約 Claude") + " / " + NoteRules.SummaryTopic("要約 2026-12-12 1030 題 (2)"));

        // 要約の種類は名前で見分ける（2026-12-12 の 2 回目の見直し: 中を読まないと分からず、引き継ぎの写しを Claude が自分の要約とみなして上書きしかねなかった）
        Check("種類: Claude の要約は決まった名前", NoteRules.KindOf(NoteRules.ClaudeSummaryName) == NoteKind.ClaudeSummary && NoteRules.KindOf("要約 claude.MD") == NoteKind.ClaudeSummary);
        Check("種類: 引き継ぎの写し", NoteRules.KindOf("要約 引き継ぎ 2026-12-12 1030 題.md") == NoteKind.Handoff);
        Check("種類: 「要約 日時」で始まるものは要約保存のもの", NoteRules.KindOf("要約 2026-12-12 1030 題.md") == NoteKind.Saved && NoteRules.KindOf("要約 2026-12-12 1030 (2).md") == NoteKind.Saved);
        // 3 回目の見直し: 「このページを要約して付箋に」で Claude が「要約 ページ名.md」と付けると、要約保存の要約になって直せなかった
        Check("種類: ほかの「要約」で始まる名前は付箋", NoteRules.KindOf("要約 ページ.md") == NoteKind.Note && NoteRules.KindOf("要約 Claude (2).md") == NoteKind.Note && NoteRules.KindOf("要約.md") == NoteKind.Note
                                              && NoteRules.KindOf("要約 2026-12-12.md") == NoteKind.Note && NoteRules.KindOf("要約 引き継ぎ.md") == NoteKind.Note);
        Check("種類: ほかは付箋", NoteRules.KindOf("メモ.md") == NoteKind.Note && NoteRules.KindOf("Claude 要約.md") == NoteKind.Note && NoteRules.KindOf(null) == NoteKind.Note);
        Check("種類: Claude の要約の名前は付箋の名前の決まりに合う", NoteRules.IsNoteName(NoteRules.ClaudeSummaryName) && NoteRules.IsSummary(NoteRules.ClaudeSummaryName));

        TopicCheck.Run(Check);   // 「題を付け直す」の会話の抜き書き（2026-12-14）

        Console.WriteLine(_failed == 0 ? "全部 OK" : _failed + " 個 NG");
        return _failed == 0 ? 0 : 1;
    }
}
