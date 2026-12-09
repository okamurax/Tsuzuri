using System;
using System.IO;
using System.Linq;
using System.Text;
using Tsuzuri;
using Tsuzuri.Markdown;

// 保存の共通部分（Tsuzuri/SafeFile.cs）と、保存できないときの逃げ道（PageDocument.SaveRecoveryCopy）の確かめ（2026-12-08。tools/safe-file.sh から動かす）。
// 本体の SafeFile・PageDocument をそのままコンパイルし、一時フォルダのファイルで動かす。
// ・新しく作る（CreateNew）: 確かめてから置くまでの間に同じ名前のファイルが届いても、上書きしない
// ・置き換え（Write）: 入れ替えも名前替えもできないときの上書きが途中で切れても、元の中身がどこかに残る
// ・逃げ道: 次の起動で消す場所（WordPress の記事の一時フォルダ）の文書は、その隣に書かず、添付フォルダも一緒に残す
// 間違うと利用者のファイルを失うので、見つかった場面はここに足してから直す。
internal static class Program
{
    private static int _ng;
    private static string _folder;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    private static int Main()
    {
        _folder = Path.Combine(Path.GetTempPath(), "tsuzuri-safe-file-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        try
        {
            CreateNew();
            Overwrite();
            Recovery();
        }
        finally
        {
            SafeFile.TestBeforePut = null;
            SafeFile.TestFail = null;
            Directory.Delete(_folder, true);
        }

        Console.WriteLine(_ng == 0 ? "全部 OK" : "NG: " + _ng + " 件");
        return _ng == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        if (ok)
        {
            Console.WriteLine("OK  " + what);
            return;
        }
        _ng++;
        Console.WriteLine("NG  " + what);
    }

    private static string Sub(string name)
    {
        var folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string[] Leftovers(string folder, string keep)
    {
        return Directory.GetFiles(folder).Select(Path.GetFileName).Where(name => name != keep).ToArray();
    }

    // ---- 新しく作る
    private static void CreateNew()
    {
        var folder = Sub("new");

        var path = Path.Combine(folder, "a.md");
        Check(SafeFile.CreateNew(path, Utf8.GetBytes("# a\n\n")) && File.ReadAllText(path) == "# a\n\n", "新しく作る: 無ければ作る");
        Check(!SafeFile.CreateNew(path, Utf8.GetBytes("別の中身")) && File.ReadAllText(path) == "# a\n\n", "新しく作る: もうあれば触れずに false");

        // 確かめたあと、一時ファイルを書いている間に、同じ名前のファイルが届いた（同期・AI）
        var raced = Path.Combine(folder, "b.md");
        SafeFile.TestBeforePut = target => File.WriteAllText(target, "同期で届いた中身");
        bool made;
        try
        {
            made = SafeFile.CreateNew(raced, Utf8.GetBytes("# b\n\n"));
        }
        finally
        {
            SafeFile.TestBeforePut = null;
        }
        Check(!made && File.ReadAllText(raced) == "同期で届いた中身", "新しく作る: 置く直前に届いたファイルを上書きしない");
        Check(Leftovers(folder, "a.md").SequenceEqual(new[] { "b.md" }), "新しく作る: 一時ファイルを残さない");

        // 写して新しく作る（添付の取り込み。2026-12-09）: 置く直前に同じ名前が届いたら触れずに false
        var source = Path.Combine(folder, "source.png");
        File.WriteAllText(source, "取り込む中身");
        var copied = Path.Combine(folder, "copied.png");
        Check(SafeFile.CopyNew(source, copied) && File.ReadAllText(copied) == "取り込む中身", "写して新しく作る: 無ければ写す");
        var copyRaced = Path.Combine(folder, "raced.png");
        SafeFile.TestBeforePut = target => File.WriteAllText(target, "同期で届いた絵");
        try
        {
            made = SafeFile.CopyNew(source, copyRaced);
        }
        finally
        {
            SafeFile.TestBeforePut = null;
        }
        Check(!made && File.ReadAllText(copyRaced) == "同期で届いた絵", "写して新しく作る: 置く直前に届いたファイルを上書きしない");
        File.Delete(source);
        File.Delete(copied);
        File.Delete(copyRaced);

        // 空のファイル（ファイラーの「新しいファイル」）
        var empty = Path.Combine(folder, "c.txt");
        SafeFile.TestBeforePut = target => File.WriteAllText(target, "届いた");
        try
        {
            made = SafeFile.CreateNew(empty, new byte[0]);
        }
        finally
        {
            SafeFile.TestBeforePut = null;
        }
        Check(!made && File.ReadAllText(empty) == "届いた", "新しく作る: 空のファイルでも、届いたファイルを空にしない");
    }

    // ---- 置き換え: 最後の手段の上書き
    private static void Overwrite()
    {
        var folder = Sub("overwrite");

        // ふつうの置き換え
        var path = Path.Combine(folder, "a.md");
        File.WriteAllText(path, "元の中身");
        Check(SafeFile.WriteAllText(path, "新しい中身") && File.ReadAllText(path) == "新しい中身", "置き換え: ふつうに置き換わる");
        Check(!SafeFile.WriteAllText(path, "新しい中身"), "置き換え: 同じ中身なら書かない");
        Check(Leftovers(folder, "a.md").Length == 0, "置き換え: 余りを残さない");

        // 入れ替えも名前替えもできない（ほかのアプリが握っている等）→ 上書きで書ける
        File.WriteAllText(path, "元の中身");
        SafeFile.TestFail = step => step == "replace" || step == "rename";
        try
        {
            SafeFile.WriteAllText(path, "新しい中身");
        }
        finally
        {
            SafeFile.TestFail = null;
        }
        Check(File.ReadAllText(path) == "新しい中身", "上書き: 入れ替えも名前替えもできなくても、上書きで保存できる");
        Check(Leftovers(folder, "a.md").Length == 0, "上書き: うまくいったら、元の写しを残さない");

        // その上書きが途中で切れた（容量・共有が切れた）→ 元の中身がどこかに全部残っている
        var original = string.Concat(Enumerable.Repeat("元の中身の行\n", 200));
        File.WriteAllText(path, original);
        SafeFile.TestFail = step => true;
        string message = null;
        try
        {
            SafeFile.WriteAllText(path, string.Concat(Enumerable.Repeat("新しい中身の行\n", 200)));
        }
        catch (IOException ex)
        {
            message = ex.Message;
        }
        finally
        {
            SafeFile.TestFail = null;
        }
        Check(message != null, "上書きが途中で切れた: 失敗を知らせる");
        var kept = Directory.GetFiles(folder).Any(file => File.ReadAllText(file) == original);
        Check(kept, "上書きが途中で切れた: 元の中身が全部どこかに残っている（本来の名前か、隣の写し）");
        var copy = Directory.GetFiles(folder).FirstOrDefault(file => file != path && File.ReadAllText(file) == original);
        Check(File.ReadAllText(path) == original || (copy != null && message != null && message.Contains(copy)),
            "上書きが途中で切れた: 元の中身の場所を知らせる");
    }

    // ---- 逃げ道
    private static void Recovery()
    {
        // ふつうの文書は、隣に書く（今までどおり）
        var folder = Sub("recovery");
        var path = Path.Combine(folder, "note.md");
        File.WriteAllText(path, "# note\n\n本文\n");
        var document = PageDocument.Load(path);
        var beside = document.SaveRecoveryCopy();
        Check(beside != null && Path.GetDirectoryName(beside) == folder, "逃げ道: ふつうの文書は隣に書く");

        // 次の起動で消す場所の文書（WordPress の記事）は、隣に書かない。添付フォルダも一緒に残し、本文のリンクから開ける
        var temp = Sub("wp-temp");
        var recovered = Sub("recovered");
        var article = Path.Combine(temp, "記事.md");
        File.WriteAllText(article, "# 記事\n\n![図](.記事.md/a.png)\n");
        Directory.CreateDirectory(Path.Combine(temp, ".記事.md", "sub"));
        File.WriteAllBytes(Path.Combine(temp, ".記事.md", "a.png"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(temp, ".記事.md", "sub", "b.png"), new byte[] { 4 });

        var oldGone = PageDocument.GoneNextStart;
        var oldFolder = PageDocument.RecoveryFolder;
        PageDocument.GoneNextStart = file => file.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        PageDocument.RecoveryFolder = recovered;
        try
        {
            var copy = PageDocument.Load(article).SaveRecoveryCopy();
            Check(copy != null && !copy.StartsWith(temp, StringComparison.OrdinalIgnoreCase), "逃げ道: 次の起動で消す場所の文書は、その隣に書かない");
            Check(copy != null && copy.StartsWith(recovered, StringComparison.OrdinalIgnoreCase), "逃げ道: 消えない場所に書く");
            if (copy != null)
            {
                var home = Path.GetDirectoryName(copy);
                Check(File.ReadAllText(copy).Contains("![図](.記事.md/a.png)"), "逃げ道: 本文はそのまま");
                Check(File.Exists(Path.Combine(home, ".記事.md", "a.png")) && File.Exists(Path.Combine(home, ".記事.md", "sub", "b.png")),
                    "逃げ道: 添付フォルダも一緒に残り、本文のリンクから開ける");
            }

            // 2回書いても、前の逃げ道を上書きしない
            var again = PageDocument.Load(article).SaveRecoveryCopy();
            Check(again != null && copy != null && again != copy && File.Exists(copy), "逃げ道: 2回目は別の場所に書く");
        }
        finally
        {
            PageDocument.GoneNextStart = oldGone;
            PageDocument.RecoveryFolder = oldFolder;
        }
    }
}
