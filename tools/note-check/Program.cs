using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Tsuzuri;

// 共通ノート（Tsuzuri/SharedNotes.cs）の確かめ。足しても今あるファイルに触れないか・同時に足してもぶつからないか・
// 名前と題の決め方・一覧の順・Claude の頼み（Serve）がフォルダの外に届かないか、を見る。
internal static class Program
{
    private static int _bad;

    private static void Check(bool ok, string what)
    {
        if (ok) return;
        _bad++;
        Console.WriteLine("NG: " + what);
    }

    private static string B64(string text)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    private static int Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "note-check-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "notes");
        try
        {
            var now = new DateTime(2026, 12, 9, 14, 32, 0);

            // フォルダが無くても一覧は空で、足すとフォルダごとできる
            Check(SharedNotes.List(folder).Count == 0, "フォルダが無いときの一覧が空でない");
            var first = SharedNotes.Add(folder, "買うもの", "- 牛乳\r\n- 卵\n", now);
            Check(first.Name == "2026-12-09 1432 買うもの.md", "ファイル名: " + first.Name);
            Check(File.ReadAllText(first.Path) == "# 買うもの\n\n- 牛乳\n- 卵\n", "中身: " + File.ReadAllText(first.Path).Replace("\n", "\\n"));
            Check(first.Title == "買うもの" && first.Snippet == "- 牛乳\n- 卵", "題と初めのほう: " + first.Title + " / " + first.Snippet);

            // 同じ時刻・同じ題: 上書きせず、別の名前で足す
            var second = SharedNotes.Add(folder, "買うもの", "別の中身", now);
            Check(second.Name == "2026-12-09 1432 買うもの (2).md", "同じ名前の 2 件目: " + second.Name);
            Check(File.ReadAllText(first.Path).Contains("牛乳"), "同じ名前で足して、前のメモが変わった");

            // 添付のフォルダだけが残っている名前は使わない
            Directory.CreateDirectory(Path.Combine(folder, ".2026-12-09 1432 買うもの (3).md"));
            var third = SharedNotes.Add(folder, "買うもの", "x", now);
            Check(third.Name == "2026-12-09 1432 買うもの (4).md", "添付のフォルダが残る名前を避ける: " + third.Name);

            // ファイル名に使えない字・長い題・頭の #・改行
            var odd = SharedNotes.Add(folder, "## a/b:c*d?\"e<f>g|h\n続き", "x", now.AddMinutes(1));
            Check(odd.Name == "2026-12-09 1433 a b c d e f g h 続き.md", "使えない字: " + odd.Name);
            Check(File.ReadAllText(odd.Path).StartsWith("# a/b:c*d?\"e<f>g|h 続き\n\n"), "題の行: " + File.ReadAllText(odd.Path).Split('\n')[0]);
            var longTitle = new string('あ', 200);
            var big = SharedNotes.Add(folder, longTitle, "x", now.AddMinutes(2));
            Check(Path.GetFileNameWithoutExtension(big.Name).Length == "2026-12-09 1434 ".Length + SharedNotes.MaxNameTitle, "長い題のファイル名: " + big.Name.Length);
            Check(big.Title.Length == SharedNotes.MaxTitle, "長い題: " + big.Title.Length);
            var dots = SharedNotes.Add(folder, "...", "x", now.AddMinutes(3));
            Check(dots.Name == "2026-12-09 1435.md", "点だけの題: " + dots.Name);

            // 題が空・本文が長すぎる: 断る
            try
            {
                SharedNotes.Add(folder, "  # ", "x", now);
                Check(false, "空の題を断らない");
            }
            catch (ArgumentException)
            {
            }
            try
            {
                SharedNotes.Add(folder, "t", new string('x', SharedNotes.MaxBody + 1), now);
                Check(false, "長すぎる本文を断らない");
            }
            catch (ArgumentException)
            {
            }

            // 一覧: 新しい順。.md でないもの・隠しファイル・フォルダは出さない。題は「# 」の行から（直したら変わる）
            File.WriteAllText(Path.Combine(folder, "memo.txt"), "x");
            File.WriteAllText(Path.Combine(folder, ".hidden.md"), "x");
            File.WriteAllText(Path.Combine(folder, "page.mdx"), "x");
            File.WriteAllText(first.Path, "\n# 買うもの（直した）\n\n本文\n");
            var list = SharedNotes.List(folder);
            Check(list.Count == 6, "一覧の件数: " + list.Count);
            Check(list[0].Name == dots.Name && list[list.Count - 1].Created == now, "一覧の順: " + string.Join(", ", list.Select(note => note.Name)));
            Check(list.Any(note => note.Name == first.Name && note.Title == "買うもの（直した）" && note.Snippet == "本文"), "直した題が一覧に出ない");
            // 日時の付かない名前（利用者が自分で置いたファイル）も並ぶ。題はファイル名
            File.WriteAllText(Path.Combine(folder, "手で置いた.md"), "見出しなし\n");
            var manual = SharedNotes.List(folder).FirstOrDefault(note => note.Name == "手で置いた.md");
            Check(manual != null && manual.Title == "手で置いた" && manual.Snippet == "見出しなし", "手で置いたファイル");

            // 同時に足す: どれも別のファイルになり、1 つも失われない
            var parallel = Path.Combine(root, "parallel");
            Parallel.For(0, 40, i => SharedNotes.Add(parallel, "同じ題", "本文 " + i, now));
            var made = SharedNotes.List(parallel);
            Check(made.Count == 40, "同時に足した件数: " + made.Count);
            Check(made.Select(note => File.ReadAllText(note.Path)).Distinct().Count() == 40, "同時に足して、中身が重なった・失われた");
            Check(Directory.GetFiles(parallel).Length == 40, "同時に足して、余分なファイルが残った: " + Directory.GetFiles(parallel).Length);

            // Claude の頼み
            var removed = new List<string>();
            Func<string, string> remove = path =>
            {
                removed.Add(path);
                return null;
            };
            var served = Path.Combine(root, "served");
            var answer = SharedNotes.Serve(new[] { "note-list" }, served, now, remove);
            Check(answer.Key && answer.Value.Contains("1 件も無い") && answer.Value.Contains(served), "空の一覧: " + answer.Value);
            answer = SharedNotes.Serve(new[] { "note-add", B64("題 $100"), B64("本文\n2 行目") }, served, now, remove);
            Check(answer.Key && answer.Value.Contains("2026-12-09 1432 題 $100.md"), "足す: " + answer.Value);
            Check(File.ReadAllText(Path.Combine(served, "2026-12-09 1432 題 $100.md")) == "# 題 $100\n\n本文\n2 行目\n", "足した中身");
            Check(!SharedNotes.Serve(new[] { "note-add", B64(" "), B64("x") }, served, now, remove).Key, "空の題を断らない");
            Check(!SharedNotes.Serve(new[] { "note-add", B64("t"), B64(" \n") }, served, now, remove).Key, "空の本文を断らない");
            Check(!SharedNotes.Serve(new[] { "note-add", B64("t") }, served, now, remove).Key, "本文の無い頼みを断らない");
            Check(!SharedNotes.Serve(new[] { "note-add", "###", "###" }, served, now, remove).Key, "Base64 でない頼みを断らない");
            Check(Directory.GetFiles(served).Length == 1, "断った頼みでファイルができた");
            answer = SharedNotes.Serve(new[] { "note-list" }, served, now, remove);
            Check(answer.Key && answer.Value.Contains("2026-12-09 1432 題 $100.md ｜ 題 $100 ｜ 2026-12-09 14:32"), "一覧: " + answer.Value);

            // 消す: フォルダの直下の .md だけ。ほかの場所・フォルダ・区切りの入った名前は断る
            var outside = Path.Combine(root, "outside.md");
            File.WriteAllText(outside, "x");
            Directory.CreateDirectory(Path.Combine(served, "sub"));
            File.WriteAllText(Path.Combine(served, "sub", "inner.md"), "x");
            foreach (var name in new[] { "..\\outside.md", "../outside.md", outside, "sub\\inner.md", "sub/inner.md", "sub", "", " ", ".", "..", "無い.md", "*.md", "C:outside.md" })
            {
                answer = SharedNotes.Serve(new[] { "note-remove", B64(name) }, served, now, remove);
                Check(!answer.Key, "消すのを断らない: " + name);
            }
            Check(removed.Count == 0, "断るはずの名前で、消す所まで行った: " + string.Join(", ", removed));
            answer = SharedNotes.Serve(new[] { "note-remove", B64("2026-12-09 1432 題 $100") }, served, now, remove);
            Check(answer.Key && removed.Count == 1 && removed[0] == Path.Combine(served, "2026-12-09 1432 題 $100.md"), "拡張子を省いた名前で消す: " + answer.Value);
            answer = SharedNotes.Serve(new[] { "note-remove", B64("2026-12-09 1432 題 $100.md") }, served, now, path => "開いている。");
            Check(!answer.Key && answer.Value == "開いている。", "消せないわけを、そのまま返さない（足した・削った）: " + answer.Value);
            // 今の状態のための一覧は、上の件数だけ中身を読む（残りは名前から）
            var partly = SharedNotes.List(folder, 1);
            Check(partly.Count == SharedNotes.List(folder).Count && partly.Skip(1).All(note => note.Snippet.Length == 0), "件数を限った一覧が、全部を読んだ・件数が違う");
            Check(!SharedNotes.Serve(new[] { "note-zzz" }, served, now, remove).Key, "知らない頼みを断らない");

            // 今の状態: 無ければ何も足さない。多ければ新しいものだけ
            var context = new StringBuilder();
            SharedNotes.AppendContext(context, Path.Combine(root, "none"));
            Check(context.Length == 0, "メモが無いのに段を書いた");
            var many = Path.Combine(root, "many");
            for (var i = 0; i < SharedNotes.ContextCount + 3; i++) SharedNotes.Add(many, "件 " + i, "x", now.AddMinutes(i));
            SharedNotes.AppendContext(context, many);
            var text = context.ToString();
            Check(text.StartsWith("共通ノート（全部で " + (SharedNotes.ContextCount + 3) + " 件。フォルダ: " + many), "段の頭: " + text.Split('\n')[0]);
            Check(text.Split('\n').Count(line => line.StartsWith("- ")) == SharedNotes.ContextCount, "段の件数");
            Check(text.Contains("件 " + (SharedNotes.ContextCount + 2)) && !text.Contains("｜ 件 2\n") && text.Contains("古い 3 件は出していない"), "段は新しいものから: " + text);
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception)
            {
            }
        }
        Console.WriteLine(_bad == 0 ? "共通ノート: OK" : "共通ノート: NG " + _bad + " 件");
        return _bad == 0 ? 0 : 1;
    }
}
