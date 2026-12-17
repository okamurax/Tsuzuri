using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tsuzuri;

// ファイラーの列の間のコピーと移動（FileTransfer）の確かめ。一時のフォルダの中だけで動かす。
internal static class Program
{
    private static int _bad;
    private static int _count;

    private static void Check(string what, bool ok)
    {
        _count++;
        if (ok) return;
        _bad++;
        Console.WriteLine("NG: " + what);
    }

    private static string Companion(string path)
    {
        return path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? Path.Combine(Path.GetDirectoryName(path), "." + Path.GetFileName(path)) : null;
    }

    private static string Text(string path)
    {
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private static int Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "transfer-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            Run(root);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
        }

        Console.WriteLine(_bad == 0 ? "OK（" + _count + " 件）" : "NG が " + _bad + " 件（" + _count + " 件中）");
        return _bad == 0 ? 0 : 1;
    }

    private static string Make(string root, string name)
    {
        var a = Path.Combine(root, name, "a");
        var b = Path.Combine(root, name, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        return Path.Combine(root, name);
    }

    private static void Run(string root)
    {
        // --- コピー: 同じ名前が無ければそのまま ---
        {
            var dir = Make(root, "copy");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "x.txt"), "one");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "x.txt") }, b, false, Companion);
            Check("コピー: 同じ名前が無いのに Conflict", !steps[0].Conflict);
            FileTransfer.Run(steps, false);
            Check("コピー: 済んでいない", steps[0].Done && steps[0].Error == null);
            Check("コピー: 先に無い", Text(Path.Combine(b, "x.txt")) == "one");
            Check("コピー: 元が消えた", Text(Path.Combine(a, "x.txt")) == "one");
        }

        // --- 同じ名前: 上書きせず番号を付ける ---
        {
            var dir = Make(root, "conflict");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "x.txt"), "new");
            File.WriteAllText(Path.Combine(b, "x.txt"), "old");
            File.WriteAllText(Path.Combine(b, "x 2.txt"), "old2");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "x.txt") }, b, true, Companion);
            Check("同名: Conflict でない", steps[0].Conflict);
            Check("同名: 名前が x 3.txt でない", Path.GetFileName(steps[0].To) == "x 3.txt");
            FileTransfer.Run(steps, true);
            Check("同名: 先の元のものが変わった", Text(Path.Combine(b, "x.txt")) == "old" && Text(Path.Combine(b, "x 2.txt")) == "old2");
            Check("同名: 番号の名前で置かれていない", Text(Path.Combine(b, "x 3.txt")) == "new");
            Check("同名: 移動なのに元が残った", !File.Exists(Path.Combine(a, "x.txt")));
        }

        // --- 予定のあとに同じ名前が届いた: 上書きせず失敗、元は残る ---
        {
            var dir = Make(root, "late");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "x.txt"), "new");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "x.txt") }, b, true, Companion);
            File.WriteAllText(Path.Combine(b, "x.txt"), "arrived");
            FileTransfer.Run(steps, true);
            Check("あとから届いた同名: 上書きした", Text(Path.Combine(b, "x.txt")) == "arrived");
            Check("あとから届いた同名: 失敗になっていない", !steps[0].Done && steps[0].Error != null);
            Check("あとから届いた同名: 元が消えた", Text(Path.Combine(a, "x.txt")) == "new");
        }

        // --- 番号の付け方 ---
        {
            Func<string, bool> free = name => true;
            Check("番号: 写真.jpg", FileTransfer.NumberedName("写真.jpg", false, free) == "写真 2.jpg");
            Check("番号: 拡張子なし", FileTransfer.NumberedName("README", false, free) == "README 2");
            Check("番号: .gitignore", FileTransfer.NumberedName(".gitignore", false, free) == ".gitignore 2");
            Check("番号: フォルダ v1.2", FileTransfer.NumberedName("v1.2", true, free) == "v1.2 2");
            Check("番号: a.tar.gz", FileTransfer.NumberedName("a.tar.gz", false, free) == "a.tar 2.gz");
            var used = new HashSet<string> { "x 2.txt", "x 3.txt" };
            Check("番号: 空いている最初", FileTransfer.NumberedName("x.txt", false, name => !used.Contains(name)) == "x 4.txt");
        }

        // --- 1 回で同じ名前を 2 つ運ぶ（別のフォルダから来た同名は無いが、大文字小文字だけ違う名前） ---
        {
            var dir = Make(root, "batch");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            var c = Path.Combine(dir, "c");
            Directory.CreateDirectory(c);
            File.WriteAllText(Path.Combine(a, "n.txt"), "A");
            File.WriteAllText(Path.Combine(c, "N.txt"), "C");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "n.txt"), Path.Combine(c, "N.txt") }, b, false, Companion);
            FileTransfer.Run(steps, false);
            Check("同じ回の同名: どちらも済んでいない", steps.All(step => step.Done));
            Check("同じ回の同名: 2 つ目に番号が付いていない", steps.Count(step => step.Conflict) == 1);
            Check("同じ回の同名: 中身が 2 つ無い", Directory.GetFiles(b).Select(File.ReadAllText).OrderBy(text => text).SequenceEqual(new[] { "A", "C" }));
        }

        // --- フォルダ: 中身ごとコピー・移動 ---
        {
            var dir = Make(root, "folder");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            Directory.CreateDirectory(Path.Combine(a, "f", "sub"));
            File.WriteAllText(Path.Combine(a, "f", "1.txt"), "1");
            File.WriteAllText(Path.Combine(a, "f", "sub", "2.txt"), "2");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "f") }, b, false, Companion);
            FileTransfer.Run(steps, false);
            Check("フォルダのコピー: 中身が無い", Text(Path.Combine(b, "f", "1.txt")) == "1" && Text(Path.Combine(b, "f", "sub", "2.txt")) == "2");
            Check("フォルダのコピー: 元が消えた", Text(Path.Combine(a, "f", "sub", "2.txt")) == "2");

            // 同じ名前のフォルダがある所へ移動: 混ぜずに番号
            File.WriteAllText(Path.Combine(a, "f", "1.txt"), "changed");
            steps = FileTransfer.Plan(new[] { Path.Combine(a, "f") }, b, true, Companion);
            FileTransfer.Run(steps, true);
            Check("フォルダの移動（同名）: 先のフォルダに混ざった", Text(Path.Combine(b, "f", "1.txt")) == "1");
            Check("フォルダの移動（同名）: f 2 に無い", Text(Path.Combine(b, "f 2", "1.txt")) == "changed" && Text(Path.Combine(b, "f 2", "sub", "2.txt")) == "2");
            Check("フォルダの移動（同名）: 元が残った", !Directory.Exists(Path.Combine(a, "f")));
        }

        // --- フォルダを自分の中へ: 断る ---
        {
            var dir = Make(root, "inside");
            var a = Path.Combine(dir, "a");
            Directory.CreateDirectory(Path.Combine(a, "f", "sub"));
            File.WriteAllText(Path.Combine(a, "f", "1.txt"), "1");
            foreach (var move in new[] { false, true })
            {
                var steps = FileTransfer.Plan(new[] { Path.Combine(a, "f") }, Path.Combine(a, "f", "sub"), move, Companion);
                Check("自分の中へ: 断っていない", steps[0].Refusal != null && steps[0].To == null);
                steps = FileTransfer.Plan(new[] { Path.Combine(a, "f") }, Path.Combine(a, "f"), move, Companion);
                Check("自分自身へ: 断っていない", steps[0].Refusal != null);
                FileTransfer.Run(steps, move);
                Check("自分の中へ: 何か動いた", Text(Path.Combine(a, "f", "1.txt")) == "1" && Directory.GetFileSystemEntries(Path.Combine(a, "f", "sub")).Length == 0);
            }
            // 名前が前だけ同じ隣のフォルダ（f と f2）は、中ではない
            Directory.CreateDirectory(Path.Combine(a, "f2"));
            var near = FileTransfer.Plan(new[] { Path.Combine(a, "f") }, Path.Combine(a, "f2"), true, Companion);
            Check("隣のフォルダ（f → f2）を断った", near[0].Refusal == null && near[0].To != null);
        }

        // --- 元と同じフォルダ: 移動は何もしない、コピーは番号の写し ---
        {
            var dir = Make(root, "same");
            var a = Path.Combine(dir, "a");
            File.WriteAllText(Path.Combine(a, "x.txt"), "one");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "x.txt") }, a + Path.DirectorySeparatorChar, true, Companion);
            Check("同じフォルダへの移動: Skip でない", steps[0].Skip && steps[0].Refusal == null);
            FileTransfer.Run(steps, true);
            Check("同じフォルダへの移動: 何か動いた", Directory.GetFiles(a).Length == 1 && Text(Path.Combine(a, "x.txt")) == "one");

            steps = FileTransfer.Plan(new[] { Path.Combine(a, "x.txt") }, a, false, Companion);
            FileTransfer.Run(steps, false);
            Check("同じフォルダへのコピー: 番号の写しが無い", steps[0].Conflict && Text(Path.Combine(a, "x 2.txt")) == "one" && Text(Path.Combine(a, "x.txt")) == "one");
        }

        // --- 無いもの ---
        {
            var dir = Make(root, "missing");
            var steps = FileTransfer.Plan(new[] { Path.Combine(dir, "a", "none.txt") }, Path.Combine(dir, "b"), true, Companion);
            Check("無いもの: 断っていない", steps[0].Refusal != null);
            FileTransfer.Run(steps, true);
            Check("無いもの: 何かできた", Directory.GetFileSystemEntries(Path.Combine(dir, "b")).Length == 0);
        }

        // --- 文書と添付フォルダ: 一緒に運ぶ ---
        {
            var dir = Make(root, "doc");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "d.md"), "# d");
            Directory.CreateDirectory(Path.Combine(a, ".d.md"));
            File.WriteAllText(Path.Combine(a, ".d.md", "fig.png"), "png");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "d.md") }, b, false, Companion);
            FileTransfer.Run(steps, false);
            Check("文書のコピー: 添付が付いて来ない", Text(Path.Combine(b, "d.md")) == "# d" && Text(Path.Combine(b, ".d.md", "fig.png")) == "png");
            Check("文書のコピー: 元が消えた", Text(Path.Combine(a, ".d.md", "fig.png")) == "png");

            // もう一度: 文書も添付も番号の名前でそろう
            steps = FileTransfer.Plan(new[] { Path.Combine(a, "d.md") }, b, true, Companion);
            Check("文書（同名）: Conflict でない", steps[0].Conflict && Path.GetFileName(steps[0].To) == "d 2.md");
            FileTransfer.Run(steps, true);
            Check("文書（同名）: 添付が番号の名前に付いて来ない", Text(Path.Combine(b, "d 2.md")) == "# d" && Text(Path.Combine(b, ".d 2.md", "fig.png")) == "png");
            Check("文書（同名）: 先の添付に混ざった", Directory.GetFiles(Path.Combine(b, ".d.md")).Length == 1);
            Check("文書（同名）: 移動なのに元が残った", !File.Exists(Path.Combine(a, "d.md")) && !Directory.Exists(Path.Combine(a, ".d.md")));
        }

        // --- 先に、持ち主の無い同じ名前の添付フォルダだけがある: 混ぜずに文書ごと番号 ---
        {
            var dir = Make(root, "orphan");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "d.md"), "# d");
            Directory.CreateDirectory(Path.Combine(a, ".d.md"));
            File.WriteAllText(Path.Combine(a, ".d.md", "fig.png"), "png");
            Directory.CreateDirectory(Path.Combine(b, ".d.md"));
            File.WriteAllText(Path.Combine(b, ".d.md", "other.png"), "other");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "d.md") }, b, true, Companion);
            FileTransfer.Run(steps, true);
            Check("持ち主の無い添付: Conflict でない", steps[0].Conflict && steps[0].Done);
            Check("持ち主の無い添付: 混ざった", Directory.GetFiles(Path.Combine(b, ".d.md")).Length == 1 && Text(Path.Combine(b, ".d 2.md", "fig.png")) == "png");
        }

        // --- 文書と添付フォルダを両方選んだ: 2 回運ばない ---
        {
            var dir = Make(root, "both");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "d.md"), "# d");
            Directory.CreateDirectory(Path.Combine(a, ".d.md"));
            File.WriteAllText(Path.Combine(a, ".d.md", "fig.png"), "png");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "d.md"), Path.Combine(a, ".d.md") }, b, true, Companion);
            FileTransfer.Run(steps, true);
            Check("文書と添付の両方: 済んでいない", steps.All(step => step.Done && !step.Conflict));
            Check("文書と添付の両方: 先にそろっていない", Text(Path.Combine(b, "d.md")) == "# d" && Text(Path.Combine(b, ".d.md", "fig.png")) == "png"
                && Directory.GetFileSystemEntries(b).Length == 2);
        }

        // --- 文書と添付フォルダを両方選び、先に同じ名前の文書がある: 添付は自分の文書に付いて行く（先の文書に付けない。2026-12-16 のレビュー） ---
        {
            var dir = Make(root, "both-conflict");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "d.md"), "# mine");
            Directory.CreateDirectory(Path.Combine(a, ".d.md"));
            File.WriteAllText(Path.Combine(a, ".d.md", "fig.png"), "png");
            File.WriteAllText(Path.Combine(b, "d.md"), "# theirs");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, ".d.md"), Path.Combine(a, "d.md") }, b, true, Companion);
            FileTransfer.Run(steps, true);
            Check("両方＋先に同名の文書: 先の文書に添付が付いた", !Directory.Exists(Path.Combine(b, ".d.md")) && Text(Path.Combine(b, "d.md")) == "# theirs");
            Check("両方＋先に同名の文書: 番号の文書に添付が付いて来ない", Text(Path.Combine(b, "d 2.md")) == "# mine" && Text(Path.Combine(b, ".d 2.md", "fig.png")) == "png");
        }
        {
            var dir = Make(root, "both-orphan");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(a, "d.md"), "# mine");
            Directory.CreateDirectory(Path.Combine(a, ".d.md"));
            File.WriteAllText(Path.Combine(a, ".d.md", "fig.png"), "png");
            Directory.CreateDirectory(Path.Combine(b, ".d.md"));
            File.WriteAllText(Path.Combine(b, ".d.md", "other.png"), "other");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "d.md"), Path.Combine(a, ".d.md") }, b, true, Companion);
            FileTransfer.Run(steps, true);
            Check("両方＋先に同名の添付だけ: 先の添付を拾った", !File.Exists(Path.Combine(b, "d.md")) && Directory.GetFiles(Path.Combine(b, ".d.md")).Length == 1);
            Check("両方＋先に同名の添付だけ: 番号でそろっていない", Text(Path.Combine(b, "d 2.md")) == "# mine" && Text(Path.Combine(b, ".d 2.md", "fig.png")) == "png");
        }
        {
            var dir = Make(root, "both-same");
            var a = Path.Combine(dir, "a");
            File.WriteAllText(Path.Combine(a, "d.md"), "# mine");
            Directory.CreateDirectory(Path.Combine(a, ".d.md"));
            File.WriteAllText(Path.Combine(a, ".d.md", "fig.png"), "png");
            var steps = FileTransfer.Plan(new[] { Path.Combine(a, "d.md"), Path.Combine(a, ".d.md") }, a, false, Companion);
            FileTransfer.Run(steps, false);
            Check("両方＋同じフォルダへコピー: 番号でそろっていない", Text(Path.Combine(a, "d 2.md")) == "# mine" && Text(Path.Combine(a, ".d 2.md", "fig.png")) == "png"
                && Directory.GetFileSystemEntries(a).Length == 4);
        }

        // --- 別のドライブへのフォルダの移動（写してから消す）: 写したものだけを消す（2026-12-16 のレビュー） ---
        {
            var dir = Make(root, "other-drive");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            FileTransfer.TestOtherDrive = (from, to) => true;
            try
            {
                Directory.CreateDirectory(Path.Combine(a, "f", "sub"));
                File.WriteAllText(Path.Combine(a, "f", "1.txt"), "1");
                File.WriteAllText(Path.Combine(a, "f", "sub", "2.txt"), "2");
                var steps = FileTransfer.Plan(new[] { Path.Combine(a, "f") }, b, true, Companion);
                FileTransfer.Run(steps, true);
                Check("別のドライブ: 済んでいない", steps[0].Done && steps[0].Error == null && steps[0].Warning == null);
                Check("別のドライブ: 先に中身が無い", Text(Path.Combine(b, "f", "1.txt")) == "1" && Text(Path.Combine(b, "f", "sub", "2.txt")) == "2");
                Check("別のドライブ: 元が残った", !Directory.Exists(Path.Combine(a, "f")));

                // 写している間に、元へファイルが足された: それは消さずに残し、知らせる
                Directory.CreateDirectory(Path.Combine(a, "g", "sub"));
                File.WriteAllText(Path.Combine(a, "g", "1.txt"), "1");
                FileTransfer.TestAfterCopy = () => File.WriteAllText(Path.Combine(a, "g", "sub", "late.txt"), "late");
                steps = FileTransfer.Plan(new[] { Path.Combine(a, "g") }, b, true, Companion);
                FileTransfer.Run(steps, true);
                FileTransfer.TestAfterCopy = null;
                Check("別のドライブ（あとから足された）: 足されたものが消えた", Text(Path.Combine(a, "g", "sub", "late.txt")) == "late");
                Check("別のドライブ（あとから足された）: 写したものが元に残った", !File.Exists(Path.Combine(a, "g", "1.txt")));
                Check("別のドライブ（あとから足された）: 先に無い", Text(Path.Combine(b, "g", "1.txt")) == "1");
                Check("別のドライブ（あとから足された）: 知らせが無い", steps[0].Done && steps[0].Warning != null);

                // 写しかけで失敗（先に同じ名前のファイルが届いた）: 写しかけを消し、元は全部残る
                Directory.CreateDirectory(Path.Combine(a, "h"));
                File.WriteAllText(Path.Combine(a, "h", "1.txt"), "1");
                steps = FileTransfer.Plan(new[] { Path.Combine(a, "h") }, b, true, Companion);
                Directory.CreateDirectory(Path.Combine(b, "h"));
                File.WriteAllText(Path.Combine(b, "h", "theirs.txt"), "theirs");
                FileTransfer.Run(steps, true);
                Check("別のドライブ（先にできていた）: 失敗になっていない", !steps[0].Done && steps[0].Error != null);
                Check("別のドライブ（先にできていた）: 先のものを消した・混ぜた", Text(Path.Combine(b, "h", "theirs.txt")) == "theirs" && Directory.GetFiles(Path.Combine(b, "h")).Length == 1);
                Check("別のドライブ（先にできていた）: 元が消えた", Text(Path.Combine(a, "h", "1.txt")) == "1");
            }
            finally
            {
                FileTransfer.TestOtherDrive = null;
                FileTransfer.TestAfterCopy = null;
            }
        }

        // --- 添付フォルダを運べない（予定のあとに先に同じ名前ができた）: 文書も戻す ---
        {
            var dir = Make(root, "rollback");
            var a = Path.Combine(dir, "a"); var b = Path.Combine(dir, "b");
            foreach (var move in new[] { true, false })
            {
                File.WriteAllText(Path.Combine(a, "d.md"), "# d");
                Directory.CreateDirectory(Path.Combine(a, ".d.md"));
                File.WriteAllText(Path.Combine(a, ".d.md", "fig.png"), "png");
                var steps = FileTransfer.Plan(new[] { Path.Combine(a, "d.md") }, b, move, Companion);
                Directory.CreateDirectory(Path.Combine(b, ".d.md"));
                FileTransfer.Run(steps, move);
                Check("添付を運べない: 失敗になっていない", !steps[0].Done && steps[0].Error != null);
                Check("添付を運べない: 文書が先に残った", !File.Exists(Path.Combine(b, "d.md")));
                Check("添付を運べない: 元がそろっていない", Text(Path.Combine(a, "d.md")) == "# d" && Text(Path.Combine(a, ".d.md", "fig.png")) == "png");
                Directory.Delete(Path.Combine(b, ".d.md"), true);
            }
        }
    }
}
