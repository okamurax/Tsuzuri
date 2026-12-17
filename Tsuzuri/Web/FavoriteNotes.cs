using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Web
{
    /// <summary>お気に入りの 1 行に結んだ、付箋の置き場（中に付箋を何枚でも貼れる）。</summary>
    public sealed class NoteLayout
    {
        /// <summary>結んだお気に入りの印（FavoriteItem.Id）。</summary>
        public string Id { get; set; }
        /// <summary>お気に入りの名前と場所の写し（お気に入りを消したあと、「リンク切れの付箋」の一覧に出す名前）。</summary>
        public string Name { get; set; }
        public string Url { get; set; }
        /// <summary>付箋（1 枚ずつの字。上から並べる）。</summary>
        public List<string> Notes { get; set; }
    }

    /// <summary>
    /// ブラウザのお気に入りの付箋（2026-12-17。BrowserView.Notes.cs）の決まり。
    /// 初めはページのアドレスに結んでいたが、ログインのページなどは自動で別のアドレスへ移るものが多く、出したい所で出なかった（利用者の指摘）。
    /// いまは、お気に入りの 1 行に置き場を 1 つ結び、その行のボタンで出す。お気に入りを消しても付箋は消さず、「リンク切れの付箋」として残す。
    /// 画面と Windows に頼らない（tools/page-diff で確かめる）。
    /// </summary>
    public sealed class FavoriteNotes
    {
        /// <summary>付箋 1 枚の字数の上限（越えた分は覚えない）。</summary>
        public const int MaxChars = 4000;

        /// <summary>置き場 1 つの付箋の枚数の上限。</summary>
        public const int MaxNotes = 50;

        private readonly List<NoteLayout> _layouts = new List<NoteLayout>();

        /// <summary>覚えている置き場（付箋が 1 枚も無いものは入れない）。保存するのはこれ。</summary>
        public List<NoteLayout> Layouts
        {
            get { return _layouts; }
        }

        /// <summary>読んだものを入れる（印の無いもの・付箋の無いもの・同じ印の 2 つ目は捨て、字はそろえる）。</summary>
        public void Load(IEnumerable<NoteLayout> loaded)
        {
            _layouts.Clear();
            if (loaded == null) return;
            foreach (var each in loaded)
            {
                if (each == null || string.IsNullOrEmpty(each.Id) || Find(each.Id) != null) continue;
                var notes = (each.Notes ?? new List<string>()).Select(Clean).Where(text => text != null).Take(MaxNotes).ToList();
                if (notes.Count == 0) continue;
                _layouts.Add(new NoteLayout { Id = each.Id, Name = each.Name ?? string.Empty, Url = each.Url ?? string.Empty, Notes = notes });
            }
        }

        public static string NewId()
        {
            return Guid.NewGuid().ToString("N");
        }

        /// <summary>覚える字（改行をそろえ、終わりの空白を除き、上限で切る）。何も無ければ null（その付箋を外す）。</summary>
        public static string Clean(string text)
        {
            var value = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            if (value.Trim().Length == 0) return null;
            return value.Length > MaxChars ? value.Substring(0, MaxChars) : value;
        }

        public NoteLayout Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (var each in _layouts)
                if (each.Id == id) return each;
            return null;
        }

        /// <summary>その置き場の付箋の枚数。</summary>
        public int Count(string id)
        {
            var layout = Find(id);
            return layout == null ? 0 : layout.Notes.Count;
        }

        /// <summary>その置き場の付箋（無ければ空）。</summary>
        public IReadOnlyList<string> Notes(string id)
        {
            var layout = Find(id);
            return layout == null ? new List<string>() : layout.Notes;
        }

        /// <summary>
        /// 付箋を書く。index が今の枚数なら、新しい 1 枚を下に足す。字が空（Clean が null）なら、その 1 枚を外す（新しい 1 枚なら何もしない）。
        /// 付箋が 1 枚も無くなった置き場は消す。変わったら true。印が空・番号が合わない・枚数の上限なら何もしない。
        /// name と url は、置き場を初めて作るときの、お気に入りの名前と場所。
        /// </summary>
        public bool Set(string id, int index, string text, string name, string url)
        {
            if (string.IsNullOrEmpty(id)) return false;
            var layout = Find(id);
            var count = layout == null ? 0 : layout.Notes.Count;
            if (index < 0 || index > count) return false;
            var clean = Clean(text);
            if (index == count)
            {
                if (clean == null || count >= MaxNotes) return false;
                if (layout == null)
                {
                    layout = new NoteLayout { Id = id, Name = name ?? string.Empty, Url = url ?? string.Empty, Notes = new List<string>() };
                    _layouts.Add(layout);
                }
                layout.Notes.Add(clean);
                return true;
            }
            if (clean == null)
            {
                layout.Notes.RemoveAt(index);
                if (layout.Notes.Count == 0) _layouts.Remove(layout);
                return true;
            }
            if (layout.Notes[index] == clean) return false;
            layout.Notes[index] = clean;
            return true;
        }

        /// <summary>置き場ごと消す（リンク切れの付箋を全部消す）。あったら true。</summary>
        public bool RemoveLayout(string id)
        {
            var layout = Find(id);
            return layout != null && _layouts.Remove(layout);
        }

        /// <summary>
        /// 今あるお気に入り（印 → 名前と場所）と合わせる: 結んだお気に入りの名前・場所が変わっていれば、写しを直す（あとで消されたときに、今の名前で出せるように）。
        /// 変わったら true。
        /// </summary>
        public bool Sync(IDictionary<string, KeyValuePair<string, string>> live)
        {
            var changed = false;
            foreach (var layout in _layouts)
            {
                KeyValuePair<string, string> now;
                if (!live.TryGetValue(layout.Id, out now)) continue;
                var name = now.Key ?? string.Empty;
                var url = now.Value ?? string.Empty;
                if (layout.Name == name && layout.Url == url) continue;
                layout.Name = name;
                layout.Url = url;
                changed = true;
            }
            return changed;
        }

        /// <summary>リンク切れの置き場（結んだお気に入りがもう無いもの。覚えた順）。</summary>
        public List<NoteLayout> Orphans(ICollection<string> liveIds)
        {
            return _layouts.Where(layout => !liveIds.Contains(layout.Id)).ToList();
        }

        /// <summary>一覧に出す名前（名前が無ければ場所、それも無ければ「（名前なし）」）。</summary>
        public static string Label(NoteLayout layout)
        {
            if (layout == null) return string.Empty;
            if (!string.IsNullOrWhiteSpace(layout.Name)) return layout.Name.Trim();
            return string.IsNullOrWhiteSpace(layout.Url) ? "（名前なし）" : layout.Url.Trim();
        }
    }
}
