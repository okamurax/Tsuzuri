using System;
using System.Collections.Generic;
using System.Linq;
using Tsuzuri;

// プロジェクトフォルダがネットワークのパスのときのドライブの割り当ての決まり（Tsuzuri/NetDriveRules.cs）の確かめ（2026-12-15。tools/net-drive-check.sh から動かす）。
// 本体の NetDriveRules をそのままコンパイルする。実際の割り当て（NetDrive.cs）は Windows に頼るので、ここでは動かさない。
// ・分け方: \\server\share\下 を、共有の根と下に分ける。デバイスの名前（\\?\・\\.\）・形の足りないものは扱わない
// ・行き来: ネットワークのパス → ドライブのパス → ネットワークのパスで、字が変わらない。ほかの共有・ほかの文字のパスは変えない
// ・文の書き換え: コマンドの中のドライブのパスを見つけて書き換える（AI に渡さない場所の確かめ用）。語の途中・URL は替えない
// ・文字の選び方: 前に同じ所に使った文字を優先（Claude Code の会話は起動したフォルダごと）。ふさがっている文字は選ばない
// ・覚え書き: 書いて読むと同じ。壊れた行は捨てる
internal static class Program
{
    private static int _ng;

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok) return;
        _ng++;
        Console.WriteLine("NG: " + name + (detail != null ? "（" + detail + "）" : string.Empty));
    }

    private static string SplitText(string path)
    {
        string root, rest;
        return NetDriveRules.Split(path, out root, out rest) ? root + "|" + rest : "-";
    }

    private static string ServerText(string typed)
    {
        string server;
        return NetDriveRules.ServerOnly(typed, out server) ? server : "-";
    }

    private static int Main()
    {
        Split();
        RoundTrip();
        Text();
        Pick();
        Records();
        Fuzz();
        Console.WriteLine(_ng == 0 ? "全部 OK" : "NG: " + _ng + " 件");
        return _ng == 0 ? 0 : 1;
    }

    private static void Split()
    {
        // ---- サーバーだけ（ファイラーのアドレスの欄。共有を並べる）
        Check("サーバーだけ: 名前", ServerText(@"\\server") == "server");
        Check("サーバーだけ: アドレス", ServerText(@"\\192.168.0.10") == "192.168.0.10");
        Check("サーバーだけ: 終わりに \\", ServerText(@"\\server\") == "server" && ServerText(@"\\server\\") == "server");
        Check("サーバーだけ: / でも読む", ServerText("//server/") == "server");
        Check("サーバーだけ: 前後の空白", ServerText(@"  \\server  ") == "server");
        Check("サーバーだけ: 裸のアドレス", ServerText("192.168.0.10") == "192.168.0.10");
        Check("サーバーだけ: 日本語の名前", ServerText(@"\\サーバー") == "サーバー");
        Check("サーバーだけ: 共有の名前まであれば違う", ServerText(@"\\server\share") == "-" && ServerText(@"\\server\share\a") == "-" && ServerText("//server/share") == "-");
        Check("サーバーだけ: デバイスの名前は違う", ServerText(@"\\?\C:\a") == "-" && ServerText(@"\\.\pipe") == "-" && ServerText(@"\\?") == "-" && ServerText(@"\\.") == "-");
        Check("サーバーだけ: ドライブ・ただの名前・空は違う", ServerText(@"C:\") == "-" && ServerText("server") == "-" && ServerText("") == "-" && ServerText(null) == "-" && ServerText(@"\\") == "-" && ServerText(@"\\\") == "-");
        Check("サーバーだけ: アドレスに見えて違うもの", ServerText("192.168.0") == "-" && ServerText("192.168.0.256") == "-" && ServerText("1.2.3.4.5") == "-" && ServerText("1.2.3.a") == "-" && ServerText("1..3.4") == "-" && ServerText("1.2.3.4444") == "-");
        Check("サーバーだけ: 名前に使えない字", ServerText(@"\\ser ver") == "-" && ServerText(@"\\a:b") == "-" && ServerText(@"\\a*b") == "-" && ServerText("\\\\a\"b") == "-");

        Check("分ける: 根と下", SplitText(@"\\server\share\a\b") == @"\\server\share|a\b", SplitText(@"\\server\share\a\b"));
        Check("分ける: 根だけ", SplitText(@"\\server\share") == @"\\server\share|");
        Check("分ける: 根の終わりに \\", SplitText(@"\\server\share\") == @"\\server\share|");
        Check("分ける: / でも読む（根は \\ にそろえる）", SplitText("//server/share/a/b") == @"\\server\share|a/b", SplitText("//server/share/a/b"));
        Check("分ける: 日本語・空白の名前", SplitText(@"\\サーバー\共有 フォルダ\案件 A") == @"\\サーバー\共有 フォルダ|案件 A");
        Check("分ける: アドレスのサーバー", SplitText(@"\\192.168.0.10\data\x") == @"\\192.168.0.10\data|x");
        Check("分ける: ドライブのパスは違う", SplitText(@"C:\a\b") == "-");
        Check("分ける: 相対のパスは違う", SplitText(@"a\b") == "-" && SplitText(@"\a\b") == "-");
        Check("分ける: \\\\?\\ は違う", SplitText(@"\\?\C:\a") == "-" && SplitText(@"\\?\UNC\server\share") == "-");
        Check("分ける: \\\\.\\ は違う", SplitText(@"\\.\pipe\name") == "-");
        Check("分ける: 共有の名前が無い", SplitText(@"\\server") == "-" && SplitText(@"\\server\") == "-" && SplitText(@"\\server\\a") == "-");
        Check("分ける: サーバーの名前が無い", SplitText(@"\\\share\a") == "-");
        Check("分ける: 空・null", SplitText("") == "-" && SplitText(null) == "-");
    }

    private static readonly NetDriveMap[] Maps = { new NetDriveMap('z', @"\\server\share"), new NetDriveMap('Y', @"\\Mac\Home") };

    private static void RoundTrip()
    {
        Check("ドライブへ: 下のパス", NetDriveRules.ToDrive(@"\\server\share\a\b", Maps) == @"Z:\a\b");
        Check("ドライブへ: 根", NetDriveRules.ToDrive(@"\\server\share", Maps) == @"Z:\" && NetDriveRules.ToDrive(@"\\server\share\", Maps) == @"Z:\");
        Check("ドライブへ: 大文字と小文字を区別しない", NetDriveRules.ToDrive(@"\\SERVER\Share\a", Maps) == @"Z:\a");
        Check("ドライブへ: 名前が頭だけ同じ共有は別", NetDriveRules.ToDrive(@"\\server\share2\a", Maps) == @"\\server\share2\a" && NetDriveRules.ToDrive(@"\\server2\share\a", Maps) == @"\\server2\share\a");
        Check("ドライブへ: ネットワークのパスでなければそのまま", NetDriveRules.ToDrive(@"C:\a", Maps) == @"C:\a" && NetDriveRules.ToDrive(null, Maps) == null && NetDriveRules.ToDrive("", Maps) == "");
        Check("ドライブへ: 割り当てが無ければそのまま", NetDriveRules.ToDrive(@"\\server\share\a", null) == @"\\server\share\a" && NetDriveRules.ToDrive(@"\\server\share\a", new NetDriveMap[0]) == @"\\server\share\a");

        Check("戻す: 下のパス", NetDriveRules.ToUnc(@"Z:\a\b", Maps) == @"\\server\share\a\b");
        Check("戻す: 小文字・/", NetDriveRules.ToUnc("z:/a/b", Maps) == @"\\server\share\a/b", NetDriveRules.ToUnc("z:/a/b", Maps));
        Check("戻す: 根", NetDriveRules.ToUnc(@"Z:\", Maps) == @"\\server\share" && NetDriveRules.ToUnc("Z:", Maps) == @"\\server\share");
        Check("戻す: ほかの文字はそのまま", NetDriveRules.ToUnc(@"C:\a", Maps) == @"C:\a" && NetDriveRules.ToUnc(@"X:\a", Maps) == @"X:\a");
        Check("戻す: X:a（相対）は戻さない", NetDriveRules.ToUnc("Z:a", Maps) == "Z:a");
        Check("戻す: ネットワークのパス・相対・空はそのまま", NetDriveRules.ToUnc(@"\\server\share\a", Maps) == @"\\server\share\a" && NetDriveRules.ToUnc("a", Maps) == "a" && NetDriveRules.ToUnc("", Maps) == "" && NetDriveRules.ToUnc(null, Maps) == null);
        Check("戻す: 文字が 2 つ以上の頭（URL の http: など）は違う", NetDriveRules.ToUnc("http://z/a", Maps) == "http://z/a");
    }

    private static void Text()
    {
        Check("文: コマンドの中のパス", NetDriveRules.ToUncText(@"type Z:\secret\a.txt", Maps) == @"type \\server\share\secret\a.txt", NetDriveRules.ToUncText(@"type Z:\secret\a.txt", Maps));
        Check("文: 引用符の中・小文字・/", NetDriveRules.ToUncText("cat \"z:/secret/a b.txt\"", Maps) == "cat \"\\\\server\\share/secret/a b.txt\"", NetDriveRules.ToUncText("cat \"z:/secret/a b.txt\"", Maps));
        Check("文: ドライブだけ（cd Z:）", NetDriveRules.ToUncText("cd Z:", Maps) == @"cd \\server\share" && NetDriveRules.ToUncText("cd Z: && dir", Maps) == @"cd \\server\share && dir");
        Check("文: Git Bash の /z/…", NetDriveRules.ToUncText("ls /z/secret", Maps) == @"ls \\server\share/secret", NetDriveRules.ToUncText("ls /z/secret", Maps));
        Check("文: 2 つの割り当て", NetDriveRules.ToUncText(@"copy Z:\a Y:\b", Maps) == @"copy \\server\share\a \\Mac\Home\b");
        Check("文: 語の途中の z: は替えない", ReferenceEquals(NetDriveRules.ToUncText(@"echo abcz:\x", Maps), @"echo abcz:\x") || NetDriveRules.ToUncText(@"echo abcz:\x", Maps) == @"echo abcz:\x");
        Check("文: URL の途中の /z/ は替えない", NetDriveRules.ToUncText("curl https://example.com/z/a", Maps) == "curl https://example.com/z/a");
        Check("文: ほかのドライブは替えない", NetDriveRules.ToUncText(@"type C:\a.txt", Maps) == @"type C:\a.txt");
        var same = @"dir C:\a";
        Check("文: 替える所が無ければ同じ参照", ReferenceEquals(NetDriveRules.ToUncText(same, Maps), same));
        Check("文: 空・null・割り当てなし", NetDriveRules.ToUncText("", Maps) == "" && NetDriveRules.ToUncText(null, Maps) == null && NetDriveRules.ToUncText(@"Z:\a", null) == @"Z:\a");
        // X:名前（そのドライブの今のフォルダからの相対。2026-12-15 のレビュー: 書き換えず、AI に渡さない場所の確かめをすり抜けた）
        Check("文: X:名前 は、今のフォルダがそのドライブならその下", NetDriveRules.ToUncText(@"type Z:secret\pw.txt", Maps, @"Z:\proj") == @"type \\server\share\proj\secret\pw.txt", NetDriveRules.ToUncText(@"type Z:secret\pw.txt", Maps, @"Z:\proj"));
        Check("文: X:名前 は、今のフォルダがドライブの根ならその下", NetDriveRules.ToUncText("type z:secret", Maps, @"Z:\") == @"type \\server\share\secret", NetDriveRules.ToUncText("type z:secret", Maps, @"Z:\"));
        Check("文: X:名前 は、今のフォルダがほかの所なら共有の根の下", NetDriveRules.ToUncText("type Z:secret", Maps, @"C:\work") == @"type \\server\share\secret" && NetDriveRules.ToUncText("type Z:secret", Maps) == @"type \\server\share\secret");
        Check("文: 今のフォルダを渡しても、X:\\ の形は根から", NetDriveRules.ToUncText(@"type Z:\a.txt", Maps, @"Z:\proj") == @"type \\server\share\a.txt");
        Check("文: 割り当て先に $ があってもそのまま入る", NetDriveRules.ToUncText(@"dir Q:\a", new[] { new NetDriveMap('Q', @"\\server\c$") }) == @"dir \\server\c$\a", NetDriveRules.ToUncText(@"dir Q:\a", new[] { new NetDriveMap('Q', @"\\server\c$") }));
    }

    private static void Pick()
    {
        var none = new List<NetDriveRecord>();
        Check("文字: 空いていれば Z", NetDriveRules.Pick(@"\\s\a", new HashSet<char> { 'C' }, none) == 'Z');
        Check("文字: ふさがっていれば次", NetDriveRules.Pick(@"\\s\a", new HashSet<char> { 'C', 'Z', 'Y' }, none) == 'X');
        Check("文字: 小文字でふさがっていると言われても避ける", NetDriveRules.Pick(@"\\s\a", new HashSet<char> { 'z' }, none) == 'Y');
        var records = new List<NetDriveRecord> { new NetDriveRecord { Letter = 'T', Root = @"\\s\a" }, new NetDriveRecord { Letter = 'Z', Root = @"\\s\b" } };
        Check("文字: 前に同じ所に使った文字", NetDriveRules.Pick(@"\\S\A", new HashSet<char> { 'C' }, records) == 'T');
        Check("文字: 前の文字がふさがっていれば、ほかの所の文字を避けて次", NetDriveRules.Pick(@"\\s\a", new HashSet<char> { 'C', 'T' }, records) == 'Y');
        Check("文字: 初めての所は、ほかの所のために覚えている文字を避ける", NetDriveRules.Pick(@"\\s\c", new HashSet<char> { 'C' }, records) == 'Y');
        var full = new HashSet<char>("DEFGHIJKLMNOPQRSUVWXY");
        Check("文字: ほかに空きが無ければ、覚えている文字も使う", NetDriveRules.Pick(@"\\s\c", full, records) == 'Z', NetDriveRules.Pick(@"\\s\c", full, records).ToString());
        Check("文字: 空きが無ければ無し", NetDriveRules.Pick(@"\\s\c", new HashSet<char>("DEFGHIJKLMNOPQRSTUVWXYZ"), records) == '\0');
        Check("文字: A・B・C は選ばない", NetDriveRules.Pick(@"\\s\c", new HashSet<char>("DEFGHIJKLMNOPQRSTUVWXYZ"), none) == '\0');
    }

    private static void Records()
    {
        var records = new List<NetDriveRecord>
        {
            new NetDriveRecord { Letter = 'Z', Root = @"\\server\share", Owner = 1234 },
            new NetDriveRecord { Letter = 'y', Root = @"\\サーバー\共有 フォルダ", Owner = 0 },
        };
        var text = NetDriveRules.FormatRecords(records);
        var read = NetDriveRules.ParseRecords(text);
        Check("覚え書き: 書いて読むと同じ", read.Count == 2 && read[0].Letter == 'Z' && read[0].Root == @"\\server\share" && read[0].Owner == 1234
            && read[1].Letter == 'Y' && read[1].Root == @"\\サーバー\共有 フォルダ" && read[1].Owner == 0, text);
        Check("覚え書き: CRLF でも読む", NetDriveRules.ParseRecords(text.Replace("\n", "\r\n")).Count == 2);
        Check("覚え書き: 空・null", NetDriveRules.ParseRecords("").Count == 0 && NetDriveRules.ParseRecords(null).Count == 0);
        var owned = NetDriveRules.FormatOwned("0000000000abcdef", new[] { new NetDriveMap('z', @"\\server\share"), new NetDriveMap('Y', @"\\サーバー\共有 フォルダ") });
        string logon;
        List<NetDriveMap> maps;
        Check("持ち物: 書いて読むと同じ", NetDriveRules.ParseOwned(owned, out logon, out maps) && logon == "0000000000abcdef" && maps.Count == 2
            && maps[0].Letter == 'Z' && maps[0].Root == @"\\server\share" && maps[1].Letter == 'Y' && maps[1].Root == @"\\サーバー\共有 フォルダ", owned);
        Check("持ち物: 1 行目が無ければ信じない", !NetDriveRules.ParseOwned("Z\t\\\\s\\a\n", out logon, out maps) && maps.Count == 0 && !NetDriveRules.ParseOwned("", out logon, out maps) && !NetDriveRules.ParseOwned(null, out logon, out maps));
        Check("持ち物: 形の違う行・同じ文字の 2 度目は捨てる", NetDriveRules.ParseOwned("logon\tx\nZ\t\\\\s\\a\nZ\t\\\\s\\b\nQ\tC:\\a\n12\t\\\\s\\c\nW\t\\\\s\\d\\sub\n", out logon, out maps)
            && logon == "x" && maps.Count == 1 && maps[0].Root == @"\\s\a");
        Check("持ち物: 見張りの台本が読む形（文字 TAB 割り当て先。1 行目は 1 文字でない）", owned.Split('\n')[0].Split('\t')[0].Length != 1 && owned.Split('\n')[1] == "Z\t\\\\server\\share");
        var bad = "Z\t\\\\s\\a\t1\n" +          // よい
                  "ZZ\t\\\\s\\b\t1\n" +         // 文字が 2 つ
                  "1\t\\\\s\\b\t1\n" +          // 文字でない
                  "X\tC:\\a\t1\n" +             // ネットワークのパスでない
                  "W\t\\\\s\\b\\sub\t1\n" +     // 根でない
                  "V\t\\\\s\\b\t-1\n" +         // 番号が負
                  "U\t\\\\s\\b\tabc\n" +        // 番号でない
                  "T\t\\\\s\\b\n" +             // 項目が足りない
                  "Z\t\\\\s\\c\t2\n" +          // 同じ文字が 2 度
                  "S\t\\\\s\\b\\\t1\n";         // 根の終わりに \
        var kept = NetDriveRules.ParseRecords(bad);
        Check("覚え書き: 壊れた行は捨てる", kept.Count == 1 && kept[0].Letter == 'Z' && kept[0].Root == @"\\s\a" && kept[0].Owner == 1, string.Join(",", kept.Select(each => each.Letter + "=" + each.Root)));
    }

    /// <summary>でたらめなパスで、行き来しても同じ場所を指すか・割り当てに当てはまらないものを変えないか。</summary>
    private static void Fuzz()
    {
        var random = new Random(20261215);
        var names = new[] { "server", "Mac", "サーバー", "s", "192.168.0.1", "a b", "x$", "share", "Home", "共有", "share2" };
        var parts = new[] { "a", "b c", "案件", ".git", "x.y", "深い フォルダ", "z" };
        for (var round = 0; round < 20000; round++)
        {
            var server = names[random.Next(names.Length)];
            var share = names[random.Next(names.Length)];
            var depth = random.Next(4);
            var rest = string.Join(@"\", Enumerable.Range(0, depth).Select(_ => parts[random.Next(parts.Length)]));
            var root = @"\\" + server + @"\" + share;
            var path = rest.Length > 0 ? root + @"\" + rest : root;
            var letter = (char)('D' + random.Next(23));
            var maps = new[] { new NetDriveMap(letter, root) };

            string gotRoot, gotRest;
            if (!NetDriveRules.Split(path, out gotRoot, out gotRest) || gotRoot != root || gotRest != rest)
            {
                Check("でたらめ: 分けて元に戻る", false, path);
                return;
            }
            var drive = NetDriveRules.ToDrive(path, maps);
            if (drive != letter + @":\" + rest || NetDriveRules.ToUnc(drive, maps) != path)
            {
                Check("でたらめ: 行き来で同じ場所", false, path + " → " + drive + " → " + NetDriveRules.ToUnc(drive, maps));
                return;
            }
            // 文の中でも同じ所に戻る（下のパスに空白があるものは、引用符で囲む）
            var text = "type \"" + drive + "\"";
            if (NetDriveRules.ToUncText(text, maps) != "type \"" + (rest.Length > 0 ? path : root + @"\") + "\"")
            {
                Check("でたらめ: 文の中のパスが戻る", false, text + " → " + NetDriveRules.ToUncText(text, maps));
                return;
            }
            // ほかの共有の割り当てでは変わらない
            var other = new[] { new NetDriveMap(letter, root + "x") };
            if (NetDriveRules.ToDrive(path, other) != path)
            {
                Check("でたらめ: ほかの共有の割り当てでは変わらない", false, path);
                return;
            }
        }
    }
}
