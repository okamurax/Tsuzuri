using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Web
{
    // ブラウザのページの変化を、Tsuzuri の側で解析する部品（2026-12-12。利用者の考え: AI が自分の決めた時点でページの木を取っておかせ、
    // あとで動いたときに、その間の変化を Tsuzuri がまとめたものを受け取る。HTML をプロンプトで解析するより確かにするため、解析そのものを道具にする）。
    // 画面に頼らない（WebView2 から取った木を受け取り、比べてまとめた文を返すだけ）。試験は tools/page-diff.sh。
    // 部品の見分け: ページの中の Tsuzuri だけの世界（isolated world）で、部品ごとに通し番号を付けて覚えておくので、2 つの時点の同じ部品を推測でなく番号で合わせられる。
    // 番号はページ（文書）ごと。ページが移る・読み込み直すと、世界ごと作り直され、番号の続きは無い（Token が替わる）。

    /// <summary>木の 1 つの部品（要素）。</summary>
    public sealed class PageNode
    {
        public int Id;
        /// <summary>親の番号（一番上は 0）。</summary>
        public int Parent;
        public string Tag;
        /// <summary>その部品のすぐ下の字（子の部品の字は含まない。空白は 1 つにまとめてある）。</summary>
        public string Text;
        public Dictionary<string, string> Attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        public bool Visible;
        /// <summary>-Read の部品の番号（その読みで振ったもの。無ければ null）。</summary>
        public string Ref;
    }

    /// <summary>ある時点の木（スナップ）。部品は文書の順（親のすぐあとに子孫が続く）。</summary>
    public sealed class PageSnapshot
    {
        public int Number;
        public DateTime Time;
        public int Tab;
        /// <summary>部品の番号を振った世界の印。違えば別のページ（移った・読み込み直した）で、番号では比べられない。</summary>
        public string Token;
        public string Url;
        public string Title;
        public string Selector;
        /// <summary>セレクタに合う部品が無かった（Nodes は空）。</summary>
        public bool Missing;
        public List<PageNode> Nodes = new List<PageNode>();
        /// <summary>数の上限で打ち切った（文書の後ろのほうは入っていない）。</summary>
        public bool Truncated;
        public int Total;

        private Dictionary<int, int> _index;

        public int IndexOf(int id)
        {
            if (_index == null)
            {
                _index = new Dictionary<int, int>();
                for (var i = 0; i < Nodes.Count; i++) _index[Nodes[i].Id] = i;
            }
            int found;
            return _index.TryGetValue(id, out found) ? found : -1;
        }

        public PageNode Find(int id)
        {
            var index = IndexOf(id);
            return index >= 0 ? Nodes[index] : null;
        }
    }

    /// <summary>変化の 1 件。</summary>
    public sealed class PageEdit
    {
        /// <summary>add・remove・text・attr・show・hide・move。</summary>
        public string Kind;
        public int Id;
        public string What;
        public string Where;
        public string Attr;
        public string Before;
        public string After;
        public bool Visible;
        /// <summary>比べた木の世界の印（ページが移ると印も替わり、部品の印は 1 から振り直される）。</summary>
        public string Token;
        /// <summary>動き続ける所を見分けるための鍵（世界と部品と種類と属性。移る前のページの同じ印の別の部品と混ぜない）。</summary>
        public string Key
        {
            get { return (Token ?? string.Empty) + "/" + Id.ToString(CultureInfo.InvariantCulture) + "/" + Kind + "/" + (Attr ?? string.Empty); }
        }
    }

    /// <summary>2 つの時点の間の変化。</summary>
    public sealed class PageChange
    {
        public bool Navigated;
        public bool Reloaded;
        public string FromUrl;
        public string ToUrl;
        public string ToTitle;
        public bool Missing;
        public bool Truncated;
        public List<PageEdit> Edits = new List<PageEdit>();
        /// <summary>その間に出て、次の時点までに消えた部品（ページの中で見張った分）。</summary>
        public List<string> Transient = new List<string>();
        public int Count
        {
            get { return Edits.Count + Transient.Count; }
        }
    }

    public static class PageDiff
    {
        /// <summary>比べる属性（class・style は見た目の飾りで変わり続けることが多いので比べない。見える・見えないは Visible で見る）。</summary>
        public static readonly string[] Watched =
        {
            "role", "aria-label", "aria-expanded", "aria-selected", "aria-checked", "aria-pressed", "aria-hidden", "aria-disabled", "aria-current", "aria-busy",
            "disabled", "checked", "selected", "open", "hidden", "value", "href", "src", "title", "alt", "placeholder", "name", "type",
        };

        private static readonly HashSet<string> Landmarks = new HashSet<string>(StringComparer.Ordinal)
        {
            "dialog", "alertdialog", "alert", "status", "region", "form", "navigation", "main", "table", "grid", "list", "listbox", "menu", "tabpanel", "banner", "complementary", "search", "log",
        };

        private const int EditMax = 300, LineMax = 240;

        /// <summary>a から b への変化。部品は番号で合わせる。世界の印かタブが違えば、ページが移ったとだけ返す。</summary>
        public static PageChange Compare(PageSnapshot a, PageSnapshot b)
        {
            var change = new PageChange { FromUrl = a.Url, ToUrl = b.Url, ToTitle = b.Title, Missing = b.Missing };
            if (a.Tab != b.Tab || a.Token != b.Token)
            {
                if (string.Equals(a.Url, b.Url, StringComparison.Ordinal)) change.Reloaded = true;
                else change.Navigated = true;
                return change;
            }
            change.Truncated = a.Truncated || b.Truncated;
            var edits = change.Edits;

            // 増えた部品（親は前からあるもの。増えた中の子孫はまとめて 1 件）
            if (!a.Truncated)
            {
                foreach (var node in b.Nodes)
                {
                    if (a.IndexOf(node.Id) >= 0) continue;
                    if (node.Parent != 0 && a.IndexOf(node.Parent) < 0 && b.IndexOf(node.Parent) >= 0) continue;
                    edits.Add(new PageEdit { Kind = "add", Id = node.Id, What = Describe(b, node, true), Where = Where(b, node), Visible = node.Visible });
                }
            }
            // 消えた部品（親が残っているもの。消えた中の子孫はまとめて 1 件）。打ち切った木では、入っていないのか消えたのか分からないので出さない
            if (!b.Truncated)
            {
                foreach (var node in a.Nodes)
                {
                    if (b.IndexOf(node.Id) >= 0) continue;
                    if (node.Parent != 0 && b.IndexOf(node.Parent) < 0 && a.IndexOf(node.Parent) >= 0) continue;
                    edits.Add(new PageEdit { Kind = "remove", Id = node.Id, What = Describe(a, node, true), Where = Where(a, node), Visible = node.Visible });
                }
            }
            // 両方にある部品
            foreach (var after in b.Nodes)
            {
                var before = a.Find(after.Id);
                if (before == null) continue;
                if (before.Parent != after.Parent && a.Find(before.Parent) != null && b.Find(after.Parent) != null)
                    edits.Add(new PageEdit { Kind = "move", Id = after.Id, What = Describe(b, after, true), Where = Where(b, after), Visible = after.Visible });
                if (!string.Equals(before.Text ?? string.Empty, after.Text ?? string.Empty, StringComparison.Ordinal))
                    edits.Add(new PageEdit { Kind = "text", Id = after.Id, What = Label(b, after), Where = Where(b, after), Before = before.Text ?? string.Empty, After = after.Text ?? string.Empty, Visible = after.Visible || before.Visible });
                foreach (var name in Watched)
                {
                    string was, now;
                    before.Attrs.TryGetValue(name, out was);
                    after.Attrs.TryGetValue(name, out now);
                    if (string.Equals(was, now, StringComparison.Ordinal)) continue;
                    edits.Add(new PageEdit { Kind = "attr", Id = after.Id, Attr = name, What = Describe(b, after, false), Where = Where(b, after), Before = was, After = now, Visible = after.Visible });
                }
                if (before.Visible != after.Visible)
                {
                    // 親も同じように替わったなら、親の 1 件にまとめる
                    var parentBefore = a.Find(before.Parent);
                    var parentAfter = b.Find(after.Parent);
                    if (parentBefore != null && parentAfter != null && parentBefore.Visible == before.Visible && parentAfter.Visible == after.Visible && parentBefore.Id == parentAfter.Id) continue;
                    edits.Add(new PageEdit { Kind = after.Visible ? "show" : "hide", Id = after.Id, What = Describe(b, after, true), Where = Where(b, after), Visible = true });
                }
            }
            if (edits.Count > EditMax) edits.RemoveRange(EditMax, edits.Count - EditMax);
            foreach (var edit in edits) edit.Token = a.Token;
            return change;
        }

        /// <summary>変化を、AI に渡す行にする（見えている所を先に。maxLines を超えた分は数だけ）。skip に入った鍵の変化は出さない（動き続ける所）。</summary>
        public static List<string> Lines(PageChange change, int maxLines, ICollection<string> skip = null)
        {
            var lines = new List<string>();
            if (change.Navigated)
            {
                lines.Add("ページが移った → " + change.ToUrl + "（題「" + change.ToTitle + "」）。Tsuzuri の中の部品の見分けの印がつながらないので、前のページとは比べない（記録なら、次の区切りから新しいページで比べる。-Diff なら、新しいページで -Snap を取り直す）");
                return lines;
            }
            if (change.Reloaded)
            {
                lines.Add("ページが読み込み直された（か、Tsuzuri がページを見る仕組みを作り直した。場所は同じ " + change.ToUrl + "）。Tsuzuri の中の部品の見分けの印がつながらないので、前とは比べない（記録なら、次の区切りから比べ直す。-Diff なら -Snap を取り直す）");
                return lines;
            }
            if (change.Missing)
            {
                lines.Add("セレクタに合う部品が無い（消えたか、まだ出ていない）");
                return lines;
            }
            var shown = change.Edits.Where(edit => skip == null || !skip.Contains(edit.Key)).ToList();
            // 見えている所の、増えた・出た・字・属性 を先に。見えていない所と消えたものは後ろ
            var ordered = shown.Where(edit => edit.Visible && edit.Kind != "remove" && edit.Kind != "hide")
                .Concat(shown.Where(edit => edit.Kind == "remove" || edit.Kind == "hide"))
                .Concat(shown.Where(edit => !edit.Visible && edit.Kind != "remove" && edit.Kind != "hide"))
                .ToList();
            foreach (var edit in ordered)
            {
                if (lines.Count >= maxLines) break;
                lines.Add(Cut(Line(edit), LineMax));
            }
            var rest = ordered.Count - Math.Min(ordered.Count, maxLines);
            foreach (var gone in change.Transient)
            {
                if (lines.Count >= maxLines)
                {
                    rest++;
                    continue;
                }
                lines.Add(Cut("± 出て、すぐ消えた: " + gone, LineMax));
            }
            if (rest > 0) lines.Add("（ほかに " + rest + " 件の変化。次に -Snap・-Record を -Selector 付きで取ると、範囲を絞れる）");
            if (change.Truncated) lines.Add("（部品が多いので、文書の初めのほうだけを比べた。増えた・消えたは、全部を比べられたときだけ出す。次に -Selector 付きで取ると確か）");
            return lines;
        }

        private static string Line(PageEdit edit)
        {
            var where = string.IsNullOrEmpty(edit.Where) ? string.Empty : "（" + edit.Where + " の中）";
            var hidden = edit.Visible ? string.Empty : "［見えていない所］";
            switch (edit.Kind)
            {
                case "add": return "+ " + hidden + edit.What + where;
                case "remove": return "- 消えた: " + edit.What + where;
                case "show": return "+ 見えるようになった: " + edit.What + where;
                case "hide": return "- 見えなくなった: " + edit.What + where;
                case "move": return "↔ 置き場所が変わった: " + edit.What + where;
                case "text": return "~ " + hidden + edit.What + where + ": 「" + Cut(edit.Before, 80) + "」→「" + Cut(edit.After, 80) + "」";
                default: return "~ " + hidden + edit.What + where + ": " + AttrChange(edit.Attr, edit.Before, edit.After);
            }
        }

        private static string AttrChange(string name, string before, string after)
        {
            Func<string, bool> on = value => value != null && value != "false";
            switch (name)
            {
                case "disabled":
                case "aria-disabled":
                    return on(before) == on(after) ? name + " " + Show(before) + " → " + Show(after) : on(after) ? "押せる → 押せない" : "押せない → 押せる";
                case "checked":
                case "aria-checked":
                    return on(before) == on(after) ? name + " " + Show(before) + " → " + Show(after) : on(after) ? "チェックが入った" : "チェックが外れた";
                case "selected":
                case "aria-selected":
                    return on(before) == on(after) ? name + " " + Show(before) + " → " + Show(after) : on(after) ? "選ばれた" : "選ばれなくなった";
                case "open":
                case "aria-expanded":
                    return on(before) == on(after) ? name + " " + Show(before) + " → " + Show(after) : on(after) ? "開いた" : "閉じた";
                case "hidden":
                case "aria-hidden":
                    return on(before) == on(after) ? name + " " + Show(before) + " → " + Show(after) : on(after) ? "隠された（" + name + "）" : "隠すのをやめた（" + name + "）";
                case "aria-busy":
                    return on(before) == on(after) ? name + " " + Show(before) + " → " + Show(after) : on(after) ? "読み込み中になった" : "読み込みが済んだ";
                case "value": return "値「" + Cut(before ?? string.Empty, 60) + "」→「" + Cut(after ?? string.Empty, 60) + "」";
                case "href": return "リンク先 " + Show(before) + " → " + Show(after);
                default: return name + " " + Show(before) + " → " + Show(after);
            }
        }

        private static string Show(string value)
        {
            return value == null ? "（無し）" : value.Length == 0 ? "（あり）" : "「" + Cut(value, 60) + "」";
        }

        /// <summary>部品の見出し（タグ・#id・役・名前と、字。subtree なら子孫の字もまとめ、押せる部品の番号を添える）。</summary>
        public static string Describe(PageSnapshot snapshot, PageNode node, bool subtree)
        {
            var head = Head(node);
            string text;
            var refs = new List<string>();
            if (subtree)
            {
                var parts = new List<string>();
                var start = snapshot.IndexOf(node.Id);
                var budget = 120;
                var depthOf = new Dictionary<int, bool> { { node.Id, true } };
                for (var i = start; i >= 0 && i < snapshot.Nodes.Count; i++)
                {
                    var each = snapshot.Nodes[i];
                    if (i > start && !depthOf.ContainsKey(each.Parent)) break;   // 子孫が終わった
                    depthOf[each.Id] = true;
                    if (!string.IsNullOrEmpty(each.Text) && budget > 0)
                    {
                        parts.Add(Cut(each.Text, budget));
                        budget -= each.Text.Length;
                    }
                    if (i > start && !string.IsNullOrEmpty(each.Ref) && refs.Count < 4) refs.Add(RefLabel(each));
                }
                text = string.Join(" / ", parts);
            }
            else text = node.Text ?? string.Empty;
            var line = head + (text.Length > 0 ? " 「" + Cut(text, 120) + "」" : string.Empty) + (string.IsNullOrEmpty(node.Ref) ? string.Empty : " [ref " + node.Ref + "]");
            if (refs.Count > 0) line += "（押せる部品: " + string.Join("・", refs) + "）";
            return line;
        }

        private static string RefLabel(PageNode node)
        {
            string name;
            var label = !string.IsNullOrEmpty(node.Text) ? node.Text : node.Attrs.TryGetValue("aria-label", out name) ? name : node.Tag;
            return Cut(label, 30) + " [ref " + node.Ref + "]";
        }

        private static string Head(PageNode node)
        {
            var head = new StringBuilder(node.Tag ?? "?");
            string value;
            if (node.Attrs.TryGetValue("id", out value) && value.Length > 0 && value.Length <= 40) head.Append('#').Append(value);
            if (node.Attrs.TryGetValue("role", out value) && value.Length > 0) head.Append("[").Append(value).Append(']');
            if (node.Attrs.TryGetValue("aria-label", out value) && value.Length > 0) head.Append(" 名前「").Append(Cut(value, 40)).Append('」');
            else if (node.Attrs.TryGetValue("name", out value) && value.Length > 0) head.Append(" name=").Append(Cut(value, 30));
            return head.ToString();
        }

        /// <summary>字が変わった部品の呼び名（その部品の見出しと、すぐ前の兄弟の短い字。「未処理」「3」の並びなら「未処理」）。</summary>
        private static string Label(PageSnapshot snapshot, PageNode node)
        {
            var head = Head(node);
            if (node.Attrs.ContainsKey("id") || node.Attrs.ContainsKey("aria-label")) return head;   // 自分の名前があれば、隣の字で呼ばない
            var index = snapshot.IndexOf(node.Id);
            for (var i = index - 1; i >= 0; i--)
            {
                var each = snapshot.Nodes[i];
                if (each.Id == node.Parent) break;
                if (each.Parent != node.Parent) continue;
                if (!string.IsNullOrEmpty(each.Text) && each.Text.Length <= 30) return head + "（「" + each.Text + "」の隣）";
                break;
            }
            return head;
        }

        /// <summary>どこの中か（近い祖先のうち、id・名前・目印の役（dialog・form・table など）のあるもの）。</summary>
        public static string Where(PageSnapshot snapshot, PageNode node)
        {
            var parent = snapshot.Find(node.Parent);
            for (var guard = 0; parent != null && guard < 200; guard++)
            {
                string value;
                var role = parent.Attrs.TryGetValue("role", out value) ? value : null;
                var named = parent.Attrs.ContainsKey("aria-label") || (parent.Attrs.TryGetValue("id", out value) && value.Length > 0 && value.Length <= 40);
                if (named || (role != null && Landmarks.Contains(role)) || parent.Tag == "dialog" || parent.Tag == "form" || parent.Tag == "table" || parent.Tag == "main" || parent.Tag == "nav")
                    return Head(parent);
                parent = snapshot.Find(parent.Parent);
            }
            return null;
        }

        public static string Cut(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
            text = text.Replace("\r", " ").Replace("\n", " ");
            return text.Length > max ? text.Substring(0, max) + "…" : text;
        }
    }

    /// <summary>記録の 1 区切り。</summary>
    public sealed class PageBucket
    {
        public DateTime Time;
        public PageChange Change;
        /// <summary>その区切りの通信のまとめ（無ければ null）。</summary>
        public string Net;
        /// <summary>取れなかったわけ（取れたなら null）。</summary>
        public string Problem;
    }

    /// <summary>
    /// 記録の時間の流れ。区切りごとの変化を並べ、何度も変わり続ける所（時計・広告・数え続けるもの）は、区切りの行から外して「動き続けている」の行にまとめる。
    /// </summary>
    public sealed class PageTimeline
    {
        public readonly List<PageBucket> Buckets = new List<PageBucket>();
        public DateTime Start;

        /// <summary>区切りの行の上限（1 区切りの変化の行）。</summary>
        public int LinesPerBucket = 25;

        /// <summary>動き続けている所の鍵（3 区切り以上で変わり、区切りの半分以上で変わったもの）と、その見出し・回数・最後の値。</summary>
        public Dictionary<string, Tuple<string, int, string>> Busy()
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var last = new Dictionary<string, PageEdit>(StringComparer.Ordinal);
            var compared = 0;
            foreach (var bucket in Buckets)
            {
                if (bucket.Change == null) continue;
                if (bucket.Change.Navigated || bucket.Change.Reloaded)
                {
                    // ページが替わったら、番号はつながらない。数え直す
                    counts.Clear();
                    last.Clear();
                    compared = 0;
                    continue;
                }
                compared++;
                foreach (var key in bucket.Change.Edits.Where(edit => edit.Kind == "text" || edit.Kind == "attr").Select(edit => edit.Key).Distinct())
                {
                    int count;
                    counts.TryGetValue(key, out count);
                    counts[key] = count + 1;
                }
                foreach (var edit in bucket.Change.Edits.Where(edit => edit.Kind == "text" || edit.Kind == "attr")) last[edit.Key] = edit;
            }
            var busy = new Dictionary<string, Tuple<string, int, string>>(StringComparer.Ordinal);
            foreach (var pair in counts)
            {
                if (pair.Value < 3 || pair.Value * 2 < compared) continue;
                var edit = last[pair.Key];
                var label = edit.What + (string.IsNullOrEmpty(edit.Where) ? string.Empty : "（" + edit.Where + " の中）") + (edit.Kind == "attr" ? " の " + edit.Attr : string.Empty);
                busy[pair.Key] = Tuple.Create(label, pair.Value, edit.After ?? "（無し）");
            }
            return busy;
        }

        /// <summary>from 番目の区切りから、max 字までの文。続きがあれば next にその番号（無ければ -1）。</summary>
        public string Render(int from, int max, out int next)
        {
            next = -1;
            var busy = Busy();
            var skip = new HashSet<string>(busy.Keys, StringComparer.Ordinal);
            var text = new StringBuilder();
            for (var i = Math.Max(0, from); i < Buckets.Count; i++)
            {
                var bucket = Buckets[i];
                var block = new StringBuilder();
                block.Append(Offset(bucket.Time - Start)).Append("（").Append(bucket.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("）: ");
                if (bucket.Problem != null) block.Append("取れなかった（").Append(bucket.Problem).Append("）\n");
                else
                {
                    var lines = PageDiff.Lines(bucket.Change, LinesPerBucket, skip);
                    if (lines.Count == 0) block.Append("変化なし");
                    else if (lines.Count == 1) block.Append(lines[0]);
                    else foreach (var line in lines) block.Append("\n  ").Append(line);
                    if (!string.IsNullOrEmpty(bucket.Net)) block.Append(lines.Count > 1 ? "\n  " : "  ").Append("通信: ").Append(bucket.Net);
                    block.Append('\n');
                }
                if (text.Length > 0 && text.Length + block.Length > max)
                {
                    next = i;
                    break;
                }
                text.Append(block);
            }
            if (busy.Count > 0)
            {
                text.Append("動き続けている所（区切りの行からは外した）:\n");
                foreach (var item in busy.Values.OrderByDescending(item => item.Item2).Take(10))
                    text.Append("  ").Append(PageDiff.Cut(item.Item1, 160)).Append(": ").Append(item.Item2).Append(" 回の区切りで変わった（最後は「").Append(PageDiff.Cut(item.Item3, 60)).Append("」）\n");
            }
            return text.ToString();
        }

        public static string Offset(TimeSpan span)
        {
            var seconds = Math.Max(0, (int)Math.Round(span.TotalSeconds));
            return (seconds / 60).ToString(CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);
        }
    }
}
