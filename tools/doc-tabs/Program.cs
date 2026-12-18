using System;
using System.Collections.Generic;
using System.Linq;
using Tsuzuri;

// 同じ文書のタブの並び（Tsuzuri/DocTabOrder.cs）の確かめ。bash tools/doc-tabs.sh から動かす。
// 比べる相手は、タブを 1 本の並び（出しているタブは "*"）で持つ、足し引きの無い素直な作り。
internal static class Program
{
    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (ok || detail == null ? string.Empty : "（" + detail + "）"));
        if (!ok) _failed++;
    }

    private const string Shown = "*";

    private static string Show(DocTabOrder<string> tabs)
    {
        return string.Join(" ", tabs.Order().Select(tab => tab ?? Shown));
    }

    private static int Main()
    {
        // ---- 決まった場面 ----
        var tabs = new DocTabOrder<string>();
        Check("初めは出しているタブだけ", Show(tabs) == "*" && tabs.Neighbor() == null && tabs.ShownIndex == 0);

        tabs.InsertRightOfShown("a");
        Check("足すと、出しているタブのすぐ右", Show(tabs) == "* a");
        tabs.Swap("a", "b");   // a を出して、今までのタブを b としてしまう
        Check("出すタブを替えても、場所は変わらない", Show(tabs) == "b *", Show(tabs));
        tabs.InsertRightOfShown("c");
        tabs.InsertRightOfShown("d");
        Check("続けて足すと、新しいものほど近く", Show(tabs) == "b * d c", Show(tabs));
        Check("出しているタブを閉じるときの代わりは、右隣", tabs.Neighbor() == "d");
        tabs.Swap("c", "e");
        Check("右端を出す", Show(tabs) == "b e d *", Show(tabs));
        Check("右に無ければ、代わりは左隣", tabs.Neighbor() == "d");
        Check("左のタブを閉じても、出しているタブの隣は同じ", tabs.Remove("b") && Show(tabs) == "e d *", Show(tabs));
        Check("無いタブは閉じない", !tabs.Remove("zz") && !tabs.Swap("zz", "y") && !tabs.Swap(null, "y") && Show(tabs) == "e d *", Show(tabs));
        var gone = tabs.RemoveWhere(tab => tab == "e");
        Check("まとめて外す", gone.SequenceEqual(new[] { "e" }) && Show(tabs) == "d *", Show(tabs));
        gone = tabs.RemoveWhere(tab => true);
        Check("全部外すと、出しているタブだけ", gone.Count == 1 && Show(tabs) == "*" && tabs.ShownIndex == 0);

        var restored = new DocTabOrder<string>();
        restored.Add("a");
        restored.Add("b");
        restored.SetShownIndex(1);
        Check("起動のときに戻す", Show(restored) == "a * b", Show(restored));
        restored.SetShownIndex(99);
        Check("覚えていた場所が並びの外なら、右端に寄せる", Show(restored) == "a b *", Show(restored));
        restored.SetShownIndex(-3);
        Check("負なら左端", Show(restored) == "* a b", Show(restored));

        // ---- でたらめ: 素直な作りと比べる ----
        var random = new Random(20261218);
        var mismatches = 0;
        string first = null;
        const int rounds = 2000;
        for (var round = 0; round < rounds; round++)
        {
            var real = new DocTabOrder<string>();
            var model = new List<string> { Shown };
            var serial = 0;
            for (var step = 0; step < 40; step++)
            {
                var others = model.Where(tab => tab != Shown).ToList();
                var pick = others.Count > 0 ? others[random.Next(others.Count)] : null;
                string did;
                switch (random.Next(7))
                {
                    case 0:
                    case 1:
                    {
                        var tab = "t" + serial++;
                        real.InsertRightOfShown(tab);
                        model.Insert(model.IndexOf(Shown) + 1, tab);
                        did = "足す";
                        break;
                    }
                    case 2:
                    case 3:
                    {
                        if (pick == null) continue;
                        var stow = "t" + serial++;
                        real.Swap(pick, stow);
                        var shownAt = model.IndexOf(Shown);
                        var pickAt = model.IndexOf(pick);
                        model[shownAt] = stow;
                        model[pickAt] = Shown;
                        did = "出す";
                        break;
                    }
                    case 4:
                    {
                        if (pick == null) continue;
                        real.Remove(pick);
                        model.Remove(pick);
                        did = "閉じる";
                        break;
                    }
                    case 5:
                    {
                        // 出しているタブを閉じる: 代わり（右隣。無ければ左隣）を出して、しまったタブを閉じる
                        var at = model.IndexOf(Shown);
                        var expected = at + 1 < model.Count ? model[at + 1] : at > 0 ? model[at - 1] : null;
                        var next = real.Neighbor();
                        if (next != expected)
                        {
                            mismatches++;
                            first = first ?? "代わりのタブ: " + (next ?? "null") + " ≠ " + (expected ?? "null") + "（" + string.Join(" ", model) + "）";
                        }
                        if (next == null || expected == null) continue;
                        var stow = "t" + serial++;
                        real.Swap(next, stow);
                        real.Remove(stow);
                        model[model.IndexOf(expected)] = Shown;
                        model.RemoveAt(at);
                        did = "出しているタブを閉じる";
                        break;
                    }
                    default:
                    {
                        if (random.Next(6) != 0) continue;
                        real.RemoveWhere(tab => true);   // 別のファイルを開いた
                        model.RemoveAll(tab => tab != Shown);
                        did = "全部外す";
                        break;
                    }
                }
                var got = Show(real);
                var want = string.Join(" ", model);
                var inRange = real.ShownIndex >= 0 && real.ShownIndex <= real.Others.Count;
                if (got == want && inRange) continue;
                mismatches++;
                first = first ?? did + ": " + got + " ≠ " + want;
                break;
            }
        }
        Check("でたらめな操作で、素直な作りと同じ並び: " + rounds + " 回", mismatches == 0, mismatches + " 回の食い違い。初め: " + first);

        // ---- ドラッグで動かした数を、画面の数に直す ----
        // 画面 3 つ。真ん中（1）は同じ文書のタブを 2 つ持ち（出していないタブ 1 つ）、出しているのは左
        var counts = new[] { 0, 1, 0 };
        Check("動かさなければ 0", DocTabSteps.WindowSteps(counts, 0, 0, 0) == 0);
        Check("タブ 1 つの画面を、タブ 2 つの画面の半分まで: 越える", DocTabSteps.WindowSteps(counts, 0, 0, 1) == 1);
        Check("その先のタブ 1 つの画面は、まだ越えない", DocTabSteps.WindowSteps(counts, 0, 0, 2) == 1);
        Check("3 つ分で、2 画面を越える", DocTabSteps.WindowSteps(counts, 0, 0, 3) == 2);
        Check("端より先へは行かない", DocTabSteps.WindowSteps(counts, 0, 0, 9) == 2 && DocTabSteps.WindowSteps(counts, 0, 0, -9) == 0);
        Check("自分の画面の右のタブの上を通るだけなら、動かない", DocTabSteps.WindowSteps(counts, 1, 0, 1) == 0);
        Check("自分のタブを過ぎて、隣を越える", DocTabSteps.WindowSteps(counts, 1, 0, 2) == 1);
        Check("左へは、自分の左にタブが無いのですぐ越える", DocTabSteps.WindowSteps(counts, 1, 0, -1) == -1);
        Check("出しているのが右なら、左のタブの分を引く", DocTabSteps.WindowSteps(counts, 1, 1, -1) == 0 && DocTabSteps.WindowSteps(counts, 1, 1, -2) == -1);
        Check("タブの多い画面は、半分に届くまで越えない", DocTabSteps.WindowSteps(new[] { 0, 3 }, 0, 0, 1) == 0 && DocTabSteps.WindowSteps(new[] { 0, 3 }, 0, 0, 2) == 1);
        Check("並びに無い画面は 0", DocTabSteps.WindowSteps(counts, -1, 0, 2) == 0 && DocTabSteps.WindowSteps(counts, 3, 0, 2) == 0);

        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG が " + _failed + " 個");
        return _failed == 0 ? 0 : 1;
    }
}
