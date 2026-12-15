using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Tsuzuri.Mail
{
    /// <summary>届いた新しいメール1通（通知に出す分だけ）。</summary>
    public sealed class MailArrival
    {
        public string Account;
        public uint Uid;
        public string From;
        public string Subject;
        public bool Seen;
    }

    /// <summary>受信トレイを見た結果（MailClient.InboxCheck）。</summary>
    public sealed class MailInboxCheck
    {
        /// <summary>未読の数（数えられなければ -1）。</summary>
        public int Unread = -1;
        public long Observed;
        public uint Validity;
        /// <summary>次に振られる番号（UIDNEXT。分からなければ 0）。</summary>
        public uint UidNext;
        /// <summary>前に見た所から後に届いたメール（前に見た所が無ければ空）。</summary>
        public List<MailArrival> Arrived = new List<MailArrival>();
    }

    /// <summary>
    /// 新しいメールの通知の決まり（2026-12-05。利用者の希望: 受信メールが来たら通知を出す）。アプリに1つ。画面に頼らないので mail-check で試す。
    /// アカウントごとに、受信トレイの番号の振り直し（UIDVALIDITY）と、前に見た次の番号（UIDNEXT）を覚える。
    /// ・初めて見たとき（起動して初めの確かめ）・番号が振り直されたときは、覚えるだけで知らせない（前からあるメールをまとめて知らせないように）
    /// ・次からは、前に見た次の番号から後に届いた、未読のメールだけを知らせる（ほかの機械で既読にしたものは知らせない）
    /// ・同じメールを2度知らせない（前に見た所を進める）
    /// </summary>
    public sealed class MailArrivals
    {
        private sealed class Seen
        {
            public uint Validity;
            public uint UidNext;
        }

        private readonly Dictionary<string, Seen> _seen = new Dictionary<string, Seen>(StringComparer.Ordinal);
        private readonly object _gate = new object();

        /// <summary>アプリで1つ。</summary>
        public static readonly MailArrivals Shared = new MailArrivals();

        /// <summary>
        /// サーバーで見た UIDVALIDITY に対して、どの番号から後を読めばよいか（MailClient.InboxCheck が呼ぶ）。0 なら読まない（初めて・振り直された）。
        /// </summary>
        public uint Since(string account, uint validity)
        {
            lock (_gate)
            {
                Seen seen;
                return _seen.TryGetValue(account, out seen) && seen.Validity == validity && validity != 0 ? seen.UidNext : 0;
            }
        }

        /// <summary>見た結果を受け取り、知らせるメールを返す（前に見た所を進める）。</summary>
        public List<MailArrival> Accept(string account, MailInboxCheck check)
        {
            var result = new List<MailArrival>();
            if (check == null || check.Validity == 0 || check.UidNext == 0) return result;
            lock (_gate)
            {
                Seen seen;
                var known = _seen.TryGetValue(account, out seen) && seen.Validity == check.Validity;
                var from = known ? seen.UidNext : uint.MaxValue;
                if (known && check.UidNext <= seen.UidNext) return result;   // 何も届いていない（古い結果が後から届いたときも、戻さない）
                _seen[account] = new Seen { Validity = check.Validity, UidNext = check.UidNext };
                if (!known) return result;
                result.AddRange(check.Arrived.Where(mail => mail.Uid >= from && mail.Uid < check.UidNext && !mail.Seen)
                                             .GroupBy(mail => mail.Uid).Select(group => group.First()).OrderBy(mail => mail.Uid));
                foreach (var mail in result) mail.Account = account;
                return result;
            }
        }

        /// <summary>アカウントを外した・設定を替えたとき: 覚えた所を忘れる（次の確かめは覚えるだけ）。</summary>
        public void Retain(IEnumerable<string> accounts)
        {
            lock (_gate)
            {
                var keep = new HashSet<string>(accounts ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
                foreach (var gone in _seen.Keys.Where(name => !keep.Contains(name)).ToList()) _seen.Remove(gone);
            }
        }

        /// <summary>通知の題と本文（題は 63 文字・本文は 255 文字までなので、呼ぶ側で切る）。manyAccounts なら、どのアカウントかも添える。</summary>
        public static Tuple<string, string> Text(List<MailArrival> mails, bool manyAccounts)
        {
            if (mails == null || mails.Count == 0) return null;
            if (mails.Count == 1)
            {
                var mail = mails[0];
                var title = ShortFrom(mail.From);
                var body = string.IsNullOrEmpty(mail.Subject) ? "（件名なし）" : mail.Subject;
                if (manyAccounts) body += "\n" + mail.Account;
                return Tuple.Create(title.Length > 0 ? title : "新しいメール", body);
            }
            var text = new StringBuilder();
            foreach (var mail in mails.Take(4))
            {
                var name = ShortFrom(mail.From);
                text.Append(name.Length > 0 ? name : "（差出人なし）").Append(" — ").Append(string.IsNullOrEmpty(mail.Subject) ? "（件名なし）" : mail.Subject).Append("\n");
            }
            if (mails.Count > 4) text.Append("ほか ").Append(mails.Count - 4).Append(" 通");
            return Tuple.Create("新しいメール " + mails.Count + " 通", text.ToString().TrimEnd('\n'));
        }

        /// <summary>差出人の名前（無ければアドレス）。</summary>
        public static string ShortFrom(string from)
        {
            if (string.IsNullOrEmpty(from)) return string.Empty;
            MimeKit.InternetAddressList list;
            if (MimeKit.InternetAddressList.TryParse(from, out list))
            {
                var box = list.Mailboxes.FirstOrDefault();
                if (box != null) return string.IsNullOrEmpty(box.Name) ? box.Address : box.Name;
            }
            return from.Trim();
        }

        /// <summary>宛先の名前（無ければアドレス）を「、」でつなぐ。読めなければ空の文字。</summary>
        public static string ShortTo(string to)
        {
            if (string.IsNullOrWhiteSpace(to)) return string.Empty;
            MimeKit.InternetAddressList list;
            if (MimeKit.InternetAddressList.TryParse(to, out list))
            {
                var names = list.Mailboxes.Select(box => string.IsNullOrEmpty(box.Name) ? box.Address : box.Name).Where(name => !string.IsNullOrEmpty(name)).ToList();
                if (names.Count > 0) return string.Join("、", names);
            }
            return to.Trim();
        }

        /// <summary>
        /// 一覧の左の欄に出す相手。送信済みと下書きのフォルダでは差出人が自分なので、宛先を「宛先: 」を付けて出す（2026-12-15。利用者の希望）。
        /// 宛先が無い（PST の写しが無いうちの一覧・宛先を書いていない下書き）ときは null を返し、呼ぶ側が差出人を出す。
        /// </summary>
        public static string ListRecipient(string role, string to)
        {
            if (role != "sent" && role != "drafts") return null;
            var names = ShortTo(to);
            return names.Length > 0 ? "宛先: " + names : null;
        }
    }
}
