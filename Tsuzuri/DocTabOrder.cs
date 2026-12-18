using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri
{
    /// <summary>
    /// 同じ文書のタブの並び（2026-12-18。前は MainWindow.DocTabs.cs の _otherTabs と _tabIndex を、あちこちで直に足し引きしていた）。
    /// 1 つの画面のタブを左から並べたもので、出しているタブが 1 つ、ほかは出していないタブ（<typeparamref name="T"/>）。
    /// 画面に頼らない: どのタブがどこにあるかだけを持つ。タブの中身（ページの並び・入れ物）は呼ぶ側が持つ。試験は tools/doc-tabs.sh。
    /// </summary>
    internal sealed class DocTabOrder<T> where T : class
    {
        /// <summary>出していないタブ。タブの並びの順（出しているタブを除いて）。</summary>
        private readonly List<T> _others = new List<T>();

        /// <summary>タブの並びの中の、出しているタブの場所（_others の何番目の前か。0 ならいちばん左）。いつも 0 〜 _others.Count。</summary>
        private int _shownIndex;

        /// <summary>出していないタブ（左から。出しているタブを除いて）。</summary>
        public IReadOnlyList<T> Others
        {
            get { return _others; }
        }

        /// <summary>出しているタブの場所（左から 0）。</summary>
        public int ShownIndex
        {
            get { return _shownIndex; }
        }

        /// <summary>タブの並び（左から。出しているタブは null、ほかはそのタブ）。</summary>
        public List<T> Order()
        {
            var order = new List<T>(_others);
            order.Insert(_shownIndex, null);
            return order;
        }

        public bool Contains(T tab)
        {
            return _others.Contains(tab);
        }

        /// <summary>出しているタブのすぐ右に、出していないタブを足す。</summary>
        public void InsertRightOfShown(T tab)
        {
            _others.Insert(_shownIndex, tab);
        }

        /// <summary>いちばん右に、出していないタブを足す（起動のときに戻す）。</summary>
        public void Add(T tab)
        {
            _others.Add(tab);
        }

        /// <summary>出しているタブの場所を決める（起動のときに戻す。並びの外なら端に寄せる）。</summary>
        public void SetShownIndex(int index)
        {
            _shownIndex = Math.Max(0, Math.Min(index, _others.Count));
        }

        /// <summary>
        /// 出すタブを替える。タブの場所は変わらない: <paramref name="show"/> のあった場所が出しているタブになり、
        /// 今まで出していたタブのあった場所に <paramref name="stow"/>（しまったタブ）が入る。<paramref name="show"/> が並びに無ければ何もせず false。
        /// </summary>
        public bool Swap(T show, T stow)
        {
            var order = Order();
            var tabAt = order.IndexOf(show);
            if (show == null || tabAt < 0) return false;
            order[_shownIndex] = stow;
            order[tabAt] = null;
            _shownIndex = tabAt;
            _others.Clear();
            _others.AddRange(order.Where(each => each != null));
            return true;
        }

        /// <summary>出していないタブを並びから外す。出しているタブの場所（どのタブの隣か）は変わらない。並びに無ければ false。</summary>
        public bool Remove(T tab)
        {
            var at = _others.IndexOf(tab);
            if (at < 0) return false;
            if (at < _shownIndex) _shownIndex--;
            _others.RemoveAt(at);
            return true;
        }

        /// <summary>
        /// 条件に合う、出していないタブをまとめて外す（別のファイルを開いたとき）。外したタブを返す。
        /// 出しているタブの場所は数え直さず、並びの中に収まるように寄せるだけ（前からの動き。ふつうは全部外れて 0 になる）。
        /// </summary>
        public List<T> RemoveWhere(Func<T, bool> stale)
        {
            var removed = _others.Where(stale).ToList();
            foreach (var tab in removed) _others.Remove(tab);
            _shownIndex = Math.Max(0, Math.Min(_shownIndex, _others.Count));
            return removed;
        }

        /// <summary>出しているタブを閉じるときに、代わりに出すタブ（右隣。無ければ左隣）。ほかのタブが無ければ null。</summary>
        public T Neighbor()
        {
            return _others.Count == 0 ? null : _others[Math.Min(_shownIndex, _others.Count - 1)];
        }
    }

    /// <summary>タブの段の上の数え方（画面に頼らない）。</summary>
    internal static class DocTabSteps
    {
        /// <summary>
        /// タブの段でタブをドラッグして動かした数（タブで数えた数）を、画面で数えた数に直す。同じ文書のタブは 1 つの画面なので、まとめて動く。
        /// 隣の画面のタブの半分より先まで動かしたら、その画面を越える。
        /// </summary>
        /// <param name="otherCounts">画面ごとの、出していないタブの数（タブの段の左から）。</param>
        /// <param name="index">動かす画面が何番目か。</param>
        /// <param name="shownIndex">動かす画面の、出しているタブの場所。</param>
        /// <param name="tabSteps">タブで数えた動かす数（右が正）。</param>
        public static int WindowSteps(IReadOnlyList<int> otherCounts, int index, int shownIndex, int tabSteps)
        {
            if (index < 0 || index >= otherCounts.Count) return 0;
            var direction = Math.Sign(tabSteps);

            // 動かす向きにある、自分の画面のタブの分は数えない（その上を通っても、画面は動かない。2026-12-18 のレビュー）
            var left = Math.Abs(tabSteps) - (direction > 0 ? otherCounts[index] - shownIndex : shownIndex);
            if (left <= 0) return 0;
            var crossed = 0;
            for (var i = index + direction; i >= 0 && i < otherCounts.Count; i += direction)
            {
                var cost = 1 + otherCounts[i];
                if (left * 2 < cost) break;
                left -= cost;
                crossed++;
            }
            return crossed * direction;
        }
    }
}
