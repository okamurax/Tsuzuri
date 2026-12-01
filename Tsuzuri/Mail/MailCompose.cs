using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// メールを書くときの決まり（返信の宛先・引用・件名の Re:・宛先の読み方・下書きの組み立て）。画面にも Windows にも頼らない
    /// （画面の書く画面（MailLink）と AI の下書き（MailAi）で同じ決まりを使い、tools/mail-check で確かめるため。2026-11-29 に MailLink から分けた）。
    /// </summary>
    public static class MailCompose
    {
        /// <summary>
        /// 返信の宛先。宛先は Reply-To（無ければ差出人）から自分を除いたもの。全部が自分なら（自分が送ったメールへの返信）、元の宛先を宛先にする（2026-11-28 のレビュー。前は自分宛てになった）。
        /// 全員に返信は、元の宛先と CC を CC に足す（自分と、重なりは除く）。
        /// </summary>
        public static void ReplyRecipients(MailAccount account, MimeMessage message, bool all, out List<MailboxAddress> to, out List<MailboxAddress> cc)
        {
            var self = new HashSet<string>(new[] { account.Address, account.User }.Where(text => !string.IsNullOrEmpty(text)), StringComparer.OrdinalIgnoreCase);
            Func<MailboxAddress, bool> mine = box => self.Contains(box.Address ?? string.Empty);
            // 自分が送ったメールか（差出人が全部自分）。そうなら元の宛先へ。そうでなければ Reply-To（自分を除く）、それが空なら差出人（自分を除く）へ
            // （Reply-To が自分だけの他人のメールで、元の宛先＝一斉送信のリストへ返信しないように。2026-11-28 の見直し）
            var fromSelf = message.From.Mailboxes.Any() && message.From.Mailboxes.All(mine);
            var replyTo = fromSelf ? new List<MailboxAddress>() : message.ReplyTo.Mailboxes.Where(box => !mine(box)).ToList();
            if (!fromSelf && replyTo.Count == 0) replyTo = message.From.Mailboxes.Where(box => !mine(box)).ToList();
            var copies = new List<MailboxAddress>();
            Action<IEnumerable<MailboxAddress>, List<MailboxAddress>> addTo = (boxes, into) =>
            {
                foreach (var box in boxes)
                    if (!mine(box) && !replyTo.Concat(copies).Any(other => string.Equals(other.Address, box.Address, StringComparison.OrdinalIgnoreCase))) into.Add(box);
            };
            if (fromSelf)
            {
                // 自分が送ったメールへの返信: 元の宛先へ（全員に返信なら元の CC も CC へ）
                addTo(message.To.Mailboxes, replyTo);
                if (all) addTo(message.Cc.Mailboxes, copies);
            }
            else if (all)
            {
                addTo(message.To.Mailboxes, copies);
                addTo(message.Cc.Mailboxes, copies);
            }
            to = replyTo;
            cc = copies;
        }

        /// <summary>宛先の欄に書く形（名前は MimeKit に引用符で囲ませる。「Doe, John」のような名前で、宛先が分かれたり増えたりしないように）。</summary>
        public static string Join(IEnumerable<MailboxAddress> boxes)
        {
            return string.Join(", ", boxes.Select(box => box.ToString()));
        }

        /// <summary>件名の頭に Re: や Fwd: を付ける（もう付いていれば付けない）。</summary>
        public static string Prefixed(string subject, string prefix)
        {
            subject = MailClient.Line(subject ?? string.Empty);
            return subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? subject : prefix + " " + subject;
        }

        /// <summary>引用の頭に出す日時（無ければ空）。</summary>
        public static string When(MimeMessage message)
        {
            return message.Date == DateTimeOffset.MinValue ? string.Empty : message.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        /// <summary>署名（無ければ空。頭に「-- 」の行）。</summary>
        public static string Signature(MailAccount account)
        {
            return string.IsNullOrEmpty(account.Signature) ? string.Empty : "\n-- \n" + account.Signature.Replace("\r\n", "\n") + "\n";
        }

        /// <summary>返信の引用の頭の行（Gmail の日本語の形。2026-12-01。利用者の判断。前は「日時 に 差出人 さんが書きました:」で、差出人が会社名のときに「さん」が合わなかった。「2026年12月1日(火) 10:00 山田太郎 &lt;taro@example.com&gt;:」。日時が無ければ差出人だけ）。</summary>
        public static string Attribution(MimeMessage message)
        {
            var who = string.Join(", ", message.From.Mailboxes.Select(box =>
                string.IsNullOrWhiteSpace(box.Name) ? box.Address : MailClient.Line(box.Name) + " <" + box.Address + ">"));
            var when = message.Date == DateTimeOffset.MinValue ? string.Empty
                : message.Date.ToLocalTime().ToString("yyyy年M月d日(ddd) HH:mm", CultureInfo.GetCultureInfo("ja-JP")) + " ";
            return when + who + ":";
        }

        /// <summary>返信の References（元の References に、元の Message-ID を足す）。</summary>
        public static List<string> References(MimeMessage message)
        {
            var references = message.References.ToList();
            if (!string.IsNullOrEmpty(message.MessageId)) references.Add(message.MessageId);
            return references;
        }

        /// <summary>
        /// 宛先の欄を読む（「,」で区切る。読めなければ「、」「;」も区切りとして読み直す。引用符の中の「,」は名前の一部）。読めなければ null。
        /// </summary>
        public static InternetAddressList Addresses(string text)
        {
            InternetAddressList list;
            if (InternetAddressList.TryParse(text, out list) && list.Mailboxes.All(box => box.Address.Contains("@"))) return list;
            if (InternetAddressList.TryParse(text.Replace("、", ",").Replace(";", ","), out list) && list.Mailboxes.All(box => box.Address.Contains("@"))) return list;
            return null;
        }

        /// <summary>差出人（設定の差出人の名前とアドレス）。アドレスを読めなければ null。</summary>
        public static MailboxAddress Sender(MailAccount account)
        {
            MailboxAddress from;
            if (!MailboxAddress.TryParse(account.Address, out from)) return null;
            from.Name = account.DisplayName ?? string.Empty;
            return from;
        }

        /// <summary>
        /// 本文（Markdown）と引用から、メールの中身（文字と HTML、引用の埋め込みの画像）を作って入れる（AI の返信の下書き。2026-12-01）。
        /// 書く画面で書いたメールと同じ印（X-Tsuzuri-Markdown・X-Tsuzuri-Quote）を付けるので、Tsuzuri で下書きを開き直すと、本文と引用に分かれて戻る。
        /// 本文の中の手元のファイルへのリンクは送らない（添付フォルダが無い）。
        /// </summary>
        public static void SetBody(MimeMessage message, string markdown, MailQuote quote)
        {
            var body = MailMarkdown.Render(markdown, null);
            if (quote != null) quote.AttachTo(body, markdown, message);
            var builder = new BodyBuilder();
            MailMarkdown.Fill(builder, body);
            if (quote != null) quote.AddResources(builder);
            message.Headers.Remove(MailMarkdown.MarkdownHeader);
            message.Headers.Add(MailMarkdown.MarkdownHeader, "1");
            message.Body = builder.ToMessageBody();
        }

        /// <summary>
        /// 文字だけのメールを組み立てる（AI の下書き。添付は付けない）。組み立てられなければ null（problem にわけ）。
        /// inReplyTo・references は返信のとき（読めないものは飛ばす。形の悪い Message-ID で下書きが作れなくならないように）。
        /// </summary>
        public static MimeMessage Build(MailAccount account, string to, string cc, string subject, string body, string inReplyTo, IEnumerable<string> references, out string problem)
        {
            problem = null;
            var message = new MimeMessage();
            var from = Sender(account);
            if (from == null)
            {
                problem = "差出人のアドレス「" + account.Address + "」を読めない（設定の差出人のアドレスかユーザーを直す）";
                return null;
            }
            message.From.Add(from);
            foreach (var field in new[] { Tuple.Create("宛先", to ?? string.Empty, message.To), Tuple.Create("CC", cc ?? string.Empty, message.Cc) })
            {
                if (field.Item2.Trim().Length == 0) continue;
                var list = Addresses(field.Item2);
                if (list == null)
                {
                    problem = field.Item1 + "のアドレスを読めない（「,」で区切る。名前 <address@example.com> の形でもよい）";
                    return null;
                }
                field.Item3.AddRange(list);
            }
            message.Subject = MailClient.Line(subject ?? string.Empty);
            if (!string.IsNullOrEmpty(inReplyTo))
            {
                try
                {
                    message.InReplyTo = inReplyTo;
                }
                catch (Exception)
                {
                }
            }
            foreach (var reference in references ?? new string[0])
            {
                try
                {
                    message.References.Add(reference);
                }
                catch (Exception)
                {
                }
            }
            message.Body = new BodyBuilder { TextBody = (body ?? string.Empty).Replace("\r\n", "\n").Replace("\n", "\r\n") }.ToMessageBody();
            return message;
        }
    }
}
