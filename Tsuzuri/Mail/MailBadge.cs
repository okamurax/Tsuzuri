using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// 左端の帯の下のつまみ「メール」に出す、受信トレイの未読の数（全部のアカウントの合計。2026-12-01。利用者の希望: iPhone のバッジのように）。
    /// 全部の画面で1つ（Shared）。数を持ってくるのは2か所: 各画面のメーラー（MailLink。出したことのある画面）と、どの画面もメーラーを出していないときに
    /// 5 分ごとに受信トレイの数だけを数える裏の見回り（MainWindow.MailBadge.cs）。
    /// 数はアカウントごとに、サーバーで数えた順番（MailClient.Observe）が大きいほうを使う（MailCounts と同じ考え。古い画面の数で、既読にした直後の数を戻さない）。
    /// メーラーが手元で数を動かした（既読にした・移した。順番は変わらない）ときは、そのとき新しい順番を振る。画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// 画面のスレッドだけで触る。
    /// </summary>
    public sealed class MailBadge
    {
        public static readonly MailBadge Shared = new MailBadge();

        private sealed class Entry
        {
            public int Unread;
            public long Observed;
        }

        /// <summary>アカウントの名前 → 今の数。</summary>
        private readonly Dictionary<string, Entry> _counts = new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>メーラーごとに、前に知らせてきた数と順番（そのままの値。手元で動かしたかを見分ける）。</summary>
        private readonly Dictionary<object, Dictionary<string, Entry>> _reported = new Dictionary<object, Dictionary<string, Entry>>();

        /// <summary>合計が変わった。</summary>
        public event Action Changed;

        /// <summary>受信トレイの未読の合計（数えられたアカウントの分だけ）。</summary>
        public int Total
        {
            get { return _counts.Values.Sum(entry => Math.Max(0, entry.Unread)); }
        }

        /// <summary>数を知らせてくるメーラーがあるか（あれば、裏の見回りはしない。メーラーが 5 分ごとに読み直す）。</summary>
        public bool HasReporters
        {
            get { return _reported.Count > 0; }
        }

        /// <summary>
        /// 裏の見回りが数えた数（unread、数えた順番 observed）。今の数より新しければ使う。合計が変わったら Changed。
        /// </summary>
        public bool Apply(string account, int unread, long observed)
        {
            if (account == null || unread < 0) return false;
            Entry entry;
            if (_counts.TryGetValue(account, out entry) && observed <= entry.Observed) return false;
            var before = Total;
            _counts[account] = new Entry { Unread = unread, Observed = observed };
            if (Total != before) Raise();
            return true;
        }

        /// <summary>
        /// メーラー（reporter）が出している受信トレイの数（unread、その数を数えた順番 observed）。
        /// 前に知らせた数から、順番が同じまま数だけが変わっていれば、手元で動かした（既読にした等）ので、新しい順番（observe）を振る。
        /// 同じなら何もしない（古い数を出し直しても、ほかの画面の新しい数を戻さない）。
        /// </summary>
        public bool Report(object reporter, string account, int unread, long observed, Func<long> observe)
        {
            if (reporter == null || account == null || unread < 0 || observed <= 0) return false;
            Dictionary<string, Entry> mine;
            if (!_reported.TryGetValue(reporter, out mine)) _reported[reporter] = mine = new Dictionary<string, Entry>(StringComparer.Ordinal);
            Entry last;
            var known = mine.TryGetValue(account, out last);
            if (known && last.Unread == unread && last.Observed == observed) return false;
            var effective = known && last.Observed == observed ? observe() : observed;
            mine[account] = new Entry { Unread = unread, Observed = observed };
            return Apply(account, unread, effective);
        }

        /// <summary>
        /// メーラー（reporter）が出しているアカウントの受信トレイの数を、全部知らせる（MailLink が出し直すたびに呼ぶ）。
        /// PST のアカウントは数えない（見るだけで既読にできないので、数が減らない。2026-12-10。利用者の指摘: PST を足したらバッジが 99+ のまま。裏の見回りも PST は見ない）。
        /// </summary>
        public void ReportStates(object reporter, IEnumerable<MailAccountState> states, Func<long> observe)
        {
            foreach (var state in states ?? Enumerable.Empty<MailAccountState>())
            {
                if (state.Account == null || state.Account.IsPst) continue;
                var inbox = state.Folders.FirstOrDefault(item => item.Role == "inbox");
                if (inbox != null) Report(reporter, state.Account.Name, inbox.Unread, inbox.Observed, observe);
            }
        }

        /// <summary>このメーラーはもう知らせてこない（画面を閉じた）。</summary>
        public void Forget(object reporter)
        {
            if (reporter != null) _reported.Remove(reporter);
        }

        /// <summary>今のアカウント（mail.json）に無いアカウントの数を捨てる。合計が変わったら Changed。</summary>
        public void Retain(IEnumerable<string> accounts)
        {
            var keep = new HashSet<string>(accounts ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var gone = _counts.Keys.Where(name => !keep.Contains(name)).ToList();
            if (gone.Count == 0) return;
            var before = Total;
            foreach (var name in gone) _counts.Remove(name);
            foreach (var mine in _reported.Values)
                foreach (var name in gone) mine.Remove(name);
            if (Total != before) Raise();
        }

        /// <summary>
        /// 今のアカウント（mail.json）のうち、数えるもの（PST のほか）の数だけを残す
        /// （同じ名前のまま IMAP から PST に替えたアカウントの、前に数えた数を残さない。2026-12-10 のレビュー）。
        /// </summary>
        public void RetainAccounts(IEnumerable<MailAccount> accounts)
        {
            Retain((accounts ?? Enumerable.Empty<MailAccount>()).Where(account => !account.IsPst).Select(account => account.Name));
        }

        private void Raise()
        {
            var handler = Changed;
            if (handler != null) handler();
        }

        /// <summary>つまみに出す字（0 なら null で出さない。100 以上は 99+）。</summary>
        public static string Label(int total)
        {
            if (total <= 0) return null;
            return total > 99 ? "99+" : total.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
