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

        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG: " + _failed);
        return _failed == 0 ? 0 : 1;
    }
}
