using System;
using System.Collections.Generic;
using System.Linq;
using Tsuzuri.Web;

// ブラウザのページの変化の解析（Tsuzuri/Web/PageTree.cs。2026-12-12）の確かめ。
// WebView2 から取る木の代わりに、手で組んだ木を渡し、出てくる行を見る。
internal static class Program
{
    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok) Console.WriteLine("OK  " + name);
        else
        {
            _failed++;
            Console.WriteLine("NG  " + name + (detail != null ? "\n    " + detail.Replace("\n", "\n    ") : string.Empty));
        }
    }

    private static PageNode N(int id, int parent, string tag, string text = "", bool visible = true, string refNumber = null, params string[] attrs)
    {
        var node = new PageNode { Id = id, Parent = parent, Tag = tag, Text = text, Visible = visible, Ref = refNumber };
        for (var i = 0; i + 1 < attrs.Length; i += 2) node.Attrs[attrs[i]] = attrs[i + 1];
        return node;
    }

    private static PageSnapshot S(string token, params PageNode[] nodes)
    {
        return new PageSnapshot { Token = token, Tab = 1, Url = "https://example.com/a", Title = "注文", Time = new DateTime(2026, 12, 12, 12, 0, 0), Nodes = nodes.ToList(), Total = nodes.Length };
    }

    private static string All(PageChange change)
    {
        return string.Join("\n", PageDiff.Lines(change, 100));
    }

    /// <summary>お気に入りの付箋の決まり（Tsuzuri/Web/FavoriteNotes.cs。2026-12-17。お気に入りの 1 行に置き場 1 つ・中に何枚でも・お気に入りを消してもリンク切れとして残る）。</summary>
    private static void NoteKeys()
    {
        Check("付箋の字: 改行をそろえ、終わりの空白を除く", FavoriteNotes.Clean("a\r\nb\rc\n\n  ") == "a\nb\nc");
        Check("付箋の字: 頭の空白と間の空の行は残す", FavoriteNotes.Clean("  a\n\nb") == "  a\n\nb");
        Check("付箋の字: 空白だけなら無し", FavoriteNotes.Clean(" \r\n\t") == null && FavoriteNotes.Clean(null) == null);
        var longText = FavoriteNotes.Clean(new string('a', FavoriteNotes.MaxChars + 10));
        Check("付箋の字: 上限で切る", longText.Length == FavoriteNotes.MaxChars, longText.Length.ToString());

        var notes = new FavoriteNotes();
        Check("付箋: 初めは何も無い", notes.Layouts.Count == 0 && notes.Count("a") == 0 && notes.Notes("a").Count == 0 && notes.Find("a") == null);
        Check("付箋: 空の字では置き場を作らない", !notes.Set("a", 0, "  ", "機器", "https://example.com/") && notes.Layouts.Count == 0);
        Check("付箋: 印が空なら貼らない", !notes.Set(null, 0, "x", null, null) && !notes.Set("", 0, "x", null, null) && notes.Layouts.Count == 0);
        Check("付箋: 1 枚目を貼ると置き場ができる", notes.Set("a", 0, "管理者\r\nadmin", "機器", "https://example.com/login") && notes.Count("a") == 1 && notes.Notes("a")[0] == "管理者\nadmin");
        Check("付箋: 置き場に名前と場所の写し", notes.Find("a").Name == "機器" && notes.Find("a").Url == "https://example.com/login");
        Check("付箋: 2 枚目・3 枚目を下に足す", notes.Set("a", 1, "二", null, null) && notes.Set("a", 2, "三", null, null) && string.Join("|", notes.Notes("a")) == "管理者\nadmin|二|三");
        Check("付箋: 番号が飛んでいれば貼らない", !notes.Set("a", 5, "x", null, null) && !notes.Set("a", -1, "x", null, null) && notes.Count("a") == 3);
        Check("付箋: 書き直す", notes.Set("a", 1, "二の書き直し", null, null) && notes.Notes("a")[1] == "二の書き直し");
        Check("付箋: 同じ字なら変わっていない", !notes.Set("a", 1, "二の書き直し\n", null, null));
        Check("付箋: 空にすると、その 1 枚だけ外れる", notes.Set("a", 0, "", null, null) && string.Join("|", notes.Notes("a")) == "二の書き直し|三");
        Check("付箋: ほかのお気に入りの置き場は別", notes.Set("b", 0, "別", "別の機器", "https://example.com/b") && notes.Count("a") == 2 && notes.Count("b") == 1 && notes.Layouts.Count == 2);

        var live = new Dictionary<string, KeyValuePair<string, string>> { { "a", new KeyValuePair<string, string>("機器（改名）", "https://example.com/new") }, { "b", new KeyValuePair<string, string>("別の機器", "https://example.com/b") }, { "c", new KeyValuePair<string, string>("付箋なし", "https://example.com/c") } };
        Check("付箋: お気に入りの名前と場所が変わったら、写しを直す", notes.Sync(live) && notes.Find("a").Name == "機器（改名）" && notes.Find("a").Url == "https://example.com/new");
        Check("付箋: 変わっていなければ、直していない", !notes.Sync(live));
        Check("付箋: お気に入りが全部あれば、リンク切れは無い", notes.Orphans(live.Keys).Count == 0);
        live.Remove("a");
        var orphans = notes.Orphans(live.Keys);
        Check("付箋: お気に入りを消すと、リンク切れとして残る", orphans.Count == 1 && orphans[0].Id == "a" && orphans[0].Notes.Count == 2 && FavoriteNotes.Label(orphans[0]) == "機器（改名）");
        Check("付箋: リンク切れになっても、写しは消したときのまま", !notes.Sync(live) && notes.Find("a").Name == "機器（改名）");
        Check("付箋: リンク切れにも足せる・外せる", notes.Set("a", 2, "四", null, null) && notes.Set("a", 0, null, null, null) && string.Join("|", notes.Notes("a")) == "三|四");
        Check("付箋: 最後の 1 枚を外すと、置き場ごと消える", notes.Set("a", 0, null, null, null) && notes.Set("a", 0, null, null, null) && notes.Find("a") == null && notes.Orphans(live.Keys).Count == 0);
        Check("付箋: 置き場ごと消す", notes.RemoveLayout("b") && !notes.RemoveLayout("b") && notes.Layouts.Count == 0);

        for (var i = 0; i < FavoriteNotes.MaxNotes; i++) notes.Set("m", i, "n" + i, "多い", null);
        Check("付箋: 枚数の上限より多くは貼らない", notes.Count("m") == FavoriteNotes.MaxNotes && !notes.Set("m", FavoriteNotes.MaxNotes, "x", null, null));
        Check("付箋: 名前が無ければ場所、それも無ければ「（名前なし）」", FavoriteNotes.Label(new NoteLayout { Name = " ", Url = "https://example.com/" }) == "https://example.com/" && FavoriteNotes.Label(new NoteLayout()) == "（名前なし）");

        // 読んだファイル: 印の無いもの・付箋の無いもの・同じ印の 2 つ目は捨てる
        var loaded = new FavoriteNotes();
        loaded.Load(new List<NoteLayout>
        {
            new NoteLayout { Id = "x", Name = null, Url = null, Notes = new List<string> { "一\r\n", "   ", null, "二" } },
            new NoteLayout { Id = "", Notes = new List<string> { "印なし" } },
            new NoteLayout { Id = "y", Notes = new List<string>() },
            new NoteLayout { Id = "z", Notes = null },
            null,
            new NoteLayout { Id = "x", Notes = new List<string> { "同じ印" } },
        });
        Check("付箋: 読んだものを整える", loaded.Layouts.Count == 1 && string.Join("|", loaded.Notes("x")) == "一|二" && loaded.Find("x").Name == string.Empty, loaded.Layouts.Count.ToString());
        loaded.Load(null);
        Check("付箋: 何も読めなければ空", loaded.Layouts.Count == 0);
    }

    private static int Main()
    {
        // 前: 一覧に 2 行・「未処理」3・送信ボタンは押せない
        var before = S("w1",
            N(1, 0, "body"),
            N(2, 1, "main", "", true, null, "id", "orders"),
            N(3, 2, "ul", "", true, null, "role", "list"),
            N(4, 3, "li", "注文 #1041 処理中"),
            N(5, 3, "li", "注文 #1042 処理中"),
            N(6, 2, "dt", "未処理"),
            N(7, 2, "dd", "3"),
            N(8, 2, "button", "送信", true, "17", "disabled", ""),
            N(9, 1, "div", "広告", true, null, "class", "ad"),
            N(10, 1, "span", "12:00", true, null, "id", "clock"));
        // 後: 行が 1 つ増え、#1041 が発送済み、未処理 4、送信が押せる、ダイアログが出た、#1042 が消えた
        var after = S("w1",
            N(1, 0, "body"),
            N(2, 1, "main", "", true, null, "id", "orders"),
            N(3, 2, "ul", "", true, null, "role", "list"),
            N(4, 3, "li", "注文 #1041 発送済み"),
            N(11, 3, "li", "注文 #1043 受付"),
            N(6, 2, "dt", "未処理"),
            N(7, 2, "dd", "4"),
            N(8, 2, "button", "送信", true, "17"),
            N(9, 1, "div", "広告", true, null, "class", "ad2"),
            N(10, 1, "span", "12:01", true, null, "id", "clock"),
            N(12, 1, "div", "", true, null, "role", "dialog", "aria-label", "確認"),
            N(13, 12, "p", "変更を保存しますか？"),
            N(14, 12, "button", "保存", true, "41"),
            N(15, 12, "button", "取り消し", true, "42"));
        var change = PageDiff.Compare(before, after);
        var text = All(change);
        Check("増えた行を、どこの中かと一緒に出す", text.Contains("+ li 「注文 #1043 受付」（ul[list] の中）"), text);
        Check("増えたダイアログは 1 件にまとめ、中の字と押せる部品の番号を添える", text.Contains("div[dialog] 名前「確認」 「変更を保存しますか？ / 保存 / 取り消し」（押せる部品: 保存 [ref 41]・取り消し [ref 42]）") && !text.Contains("+ p "), text);
        Check("字の変化を、前と後で出す", text.Contains("「注文 #1041 処理中」→「注文 #1041 発送済み」"), text);
        Check("数の変化は、隣の見出しで呼ぶ", text.Contains("dd（「未処理」の隣）") && text.Contains("「3」→「4」"), text);
        Check("disabled が外れたら「押せない → 押せる」と、部品の番号", text.Contains("button 「送信」 [ref 17]") && text.Contains("押せない → 押せる"), text);
        Check("消えた行を出す", text.Contains("- 消えた: li 「注文 #1042 処理中」"), text);
        Check("class の変化は出さない（飾りで変わり続けるため）", !text.Contains("ad2"), text);
        Check("id のある部品は、隣の字で呼ばない（「広告」の隣の時計、としない）", text.Contains("~ span#clock: 「12:00」→「12:01」"), text);
        Check("見えている所の変化を、消えたものより先に出す", text.IndexOf("#1043", StringComparison.Ordinal) < text.IndexOf("消えた", StringComparison.Ordinal), text);

        // ページが移った・読み込み直した（世界の印が替わった）ら、番号では比べない
        var moved = S("w2", N(1, 0, "body"), N(2, 1, "h1", "別のページ"));
        moved.Url = "https://example.com/b";
        var navigated = PageDiff.Compare(before, moved);
        Check("ページが移ったら、移ったとだけ言う（番号の違う部品を取り違えない）", navigated.Navigated && navigated.Edits.Count == 0 && All(navigated).Contains("ページが移った → https://example.com/b"), All(navigated));
        var reloaded = S("w3", N(1, 0, "body"));
        var again = PageDiff.Compare(before, reloaded);
        Check("同じ場所で世界の印が替わったら、読み込み直したと言う", again.Reloaded && All(again).Contains("読み込み直された"), All(again));

        // 見える・見えない
        var shownBefore = S("w1", N(1, 0, "body"), N(2, 1, "div", "", false, null, "id", "toast"), N(3, 2, "span", "保存しました", false));
        var shownAfter = S("w1", N(1, 0, "body"), N(2, 1, "div", "", true, null, "id", "toast"), N(3, 2, "span", "保存しました", true));
        var shown = All(PageDiff.Compare(shownBefore, shownAfter));
        Check("見えるようになったものは、外側の 1 件にまとめる", shown.Contains("+ 見えるようになった: div#toast 「保存しました」") && !shown.Contains("span 「保存しました」"), shown);

        // 打ち切った木では、増えた・消えたを出さない（入っていないのか消えたのか分からない）
        var cutAfter = S("w1", N(1, 0, "body"), N(2, 1, "main", "", true, null, "id", "orders"));
        cutAfter.Truncated = true;
        var cut = PageDiff.Compare(before, cutAfter);
        Check("打ち切った木では、消えたと言わない", !cut.Edits.Any(edit => edit.Kind == "remove") && All(cut).Contains("文書の初めのほうだけを比べた"), All(cut));

        // 行の上限
        var many = S("w1", Enumerable.Range(1, 60).Select(i => N(i, 0, "p", "行" + i)).ToArray());
        var manyAfter = S("w1", Enumerable.Range(1, 60).Select(i => N(i, 0, "p", "行" + i + "!")).ToArray());
        var limited = PageDiff.Lines(PageDiff.Compare(many, manyAfter), 10);
        Check("行の上限を超えた分は、数だけ言う", limited.Count == 11 && limited.Last().Contains("ほかに 50 件"), string.Join("\n", limited));

        // 一時的に出たもの
        var flash = PageDiff.Compare(before, before);
        flash.Transient.Add("div 「保存しました」");
        Check("変化が無くても、一時的に出たものは出す", All(flash).Contains("± 出て、すぐ消えた: div 「保存しました」"), All(flash));
        Check("同じ木どうしは変化なし", PageDiff.Compare(before, before).Edits.Count == 0);

        // 記録の時間の流れ: 時計は毎回変わる → 動き続けている所にまとめる。注文の行は 1 回だけ
        var timeline = new PageTimeline { Start = new DateTime(2026, 12, 12, 12, 0, 0) };
        PageSnapshot last = before;
        for (var minute = 1; minute <= 4; minute++)
        {
            var next = S("w1", before.Nodes.Select(node => N(node.Id, node.Parent, node.Tag, node.Id == 10 ? "12:0" + minute : node.Text, node.Visible, node.Ref, node.Attrs.SelectMany(pair => new[] { pair.Key, pair.Value }).ToArray())).ToArray());
            if (minute >= 3) next.Nodes.Insert(5, N(20, 3, "li", "注文 #1050 受付"));
            next.Time = timeline.Start.AddMinutes(minute);
            timeline.Buckets.Add(new PageBucket { Time = next.Time, Change = PageDiff.Compare(last, next), Net = minute == 3 ? "POST /api/orders → 201" : null });
            last = next;
        }
        int more;
        var rendered = timeline.Render(0, 20000, out more);
        Check("時間の流れ: 変わらない区切りは「変化なし」", rendered.Contains("1:00（12:01:00）: 変化なし") && rendered.Contains("4:00（12:04:00）: 変化なし"), rendered);
        Check("時間の流れ: 区切りの変化と通信を出す", rendered.Contains("3:00（12:03:00）: + li 「注文 #1050 受付」") && rendered.Contains("通信: POST /api/orders → 201"), rendered);
        Check("時間の流れ: 毎回変わる時計は、動き続けている所にまとめる", rendered.Contains("動き続けている所") && rendered.Contains("span#clock") && rendered.Contains("4 回の区切りで変わった（最後は「12:04」）") && !rendered.Contains("「12:01」→"), rendered);
        Check("時間の流れ: 続きは無い", more == -1);
        var page = timeline.Render(0, 60, out more);
        Check("時間の流れ: 字の上限を超えたら、続きの区切りの番号を返す", more > 0 && more < 4, page + " / " + more);

        // ページが移ったら、動き続ける所の数え直し
        var reset = new PageTimeline { Start = timeline.Start };
        reset.Buckets.AddRange(timeline.Buckets.Take(2));
        reset.Buckets.Add(new PageBucket { Time = timeline.Start.AddMinutes(3), Change = navigated });
        reset.Buckets.AddRange(timeline.Buckets.Skip(3));
        Check("時間の流れ: ページが移ったら、動き続ける所を数え直す", reset.Busy().Count == 0);

        // ページが移る前の変化は、移ったあとの「動き続けている所」に吸い込まれない（新しいページでは部品の印が 1 から振り直され、同じ印の別の部品になる）
        Func<string, string, PageSnapshot> clockAt = (token, value) => S(token, before.Nodes.Select(node => N(node.Id, node.Parent, node.Tag, node.Id == 10 ? value : node.Text, node.Visible, node.Ref, node.Attrs.SelectMany(pair => new[] { pair.Key, pair.Value }).ToArray())).ToArray());
        var across = new PageTimeline { Start = timeline.Start };
        var once = clockAt("w1", "09:59");
        across.Buckets.Add(new PageBucket { Time = timeline.Start.AddMinutes(1), Change = PageDiff.Compare(before, once) });
        var away = clockAt("w2", "10:00");
        away.Url = "https://example.com/b";
        across.Buckets.Add(new PageBucket { Time = timeline.Start.AddMinutes(2), Change = PageDiff.Compare(once, away) });
        var previous = away;
        for (var minute = 3; minute <= 6; minute++)
        {
            var next = clockAt("w2", "10:0" + minute);
            next.Url = away.Url;
            across.Buckets.Add(new PageBucket { Time = timeline.Start.AddMinutes(minute), Change = PageDiff.Compare(previous, next) });
            previous = next;
        }
        var acrossText = across.Render(0, 20000, out more);
        Check("時間の流れ: 移る前のページの変化は、移ったあとの動き続けている所に隠れない", acrossText.Contains("→「09:59」") && acrossText.Contains("動き続けている所"), acrossText);

        NoteKeys();

        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG: " + _failed);
        return _failed == 0 ? 0 : 1;
    }
}
