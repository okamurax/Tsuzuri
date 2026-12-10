using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>書いているメール（メールを書く画面）の今の中身（AI に渡すとき。画面のスレッドで取る）。</summary>
    public sealed class ComposeSnapshot
    {
        /// <summary>差出人のアカウントの名前（AI に渡すアカウントのときだけ渡す）。</summary>
        public string Account = string.Empty;
        /// <summary>差出人の欄に出している「名前 &lt;アドレス&gt;」。</summary>
        public string From = string.Empty;
        public string To = string.Empty;
        public string Cc = string.Empty;
        public string Bcc = string.Empty;
        public string Subject = string.Empty;
        /// <summary>本文（Markdown）。</summary>
        public string Body = string.Empty;
        public List<string> Attachments = new List<string>();
        /// <summary>返信・転送で本文の下に付く元のメール（無ければ null）。</summary>
        public string QuoteHeading;
        public string QuoteText;
        /// <summary>送っている・保存している途中か（直せない）。</summary>
        public bool Busy;
        /// <summary>
        /// 中身を引き継いだ元のアカウント（返信・転送の元のメール・開いた下書きのアカウント。新しいメールなら null）。
        /// 差出人を替えても、このアカウントが AI に渡さないものなら、引用・添付の名前・初めの宛先が渡るので読ませない（2026-12-03 のレビュー）。
        /// </summary>
        public string Origin;

        /// <summary>画面のスレッドが時間内に応えなかった（書く画面が無いのとは別に断る）。</summary>
        public static readonly ComposeSnapshot NoAnswer = new ComposeSnapshot();

        /// <summary>今の中身の印（-Compose で書き、-ComposeSet の「Version:」で返させる。読んだあとに利用者が書き足した・別のメールを書き始めたら違う）。</summary>
        public string Version
        {
            get
            {
                var all = string.Join("\u0001", Account, To, Cc, Bcc, Subject, (Body ?? string.Empty).Replace("\r\n", "\n"), QuoteHeading ?? string.Empty, string.Join("\u0002", Attachments));
                using (var sha = System.Security.Cryptography.SHA1.Create())
                    return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(all)).Take(6).Select(b => b.ToString("x2")));
            }
        }
    }

    /// <summary>書く画面を開くときの差出人の決め方（2026-12-10。画面の MailLink.Compose から分けた。試験は tools/mail-check）。</summary>
    public static class ComposeStart
    {
        /// <summary>
        /// 差出人は送れるアカウントだけ（wanted が送れなければ、送れる最初のアカウント）。
        /// origin は中身を引き継いだ元のアカウント（from。カレンダーの写しなら登録したアカウント。null なら wanted）で、差出人を替えても元のまま（PST のメールへの返信で、元のアカウントを差出人にすり替えると、AI に渡さない PST の引用を、渡すアカウントのものとして Claude に読ませてしまう。2026-12-10 のレビュー）。
        /// </summary>
        public static void Choose(IList<MailAccount> sendable, string wanted, string from, out string sender, out string origin)
        {
            sender = wanted != null && sendable.Any(account => account.Name == wanted) ? wanted : sendable[0].Name;
            origin = from ?? wanted;
        }

        /// <summary>
        /// 送れないアカウント（PST）のメール・カレンダーの写しに返信・転送するときの差出人: preferred が送れればそれ、無ければ宛先・CC に自分のアドレスがあるアカウント、
        /// 無ければ差出人が自分のアドレスのアカウント（自分が送ったメール）、無ければ送れる最初のアカウント。送れるアカウントが無ければ null。
        /// 宛先の「自分を除く」と署名は、このアカウントで決める（PST のアカウントにはアドレスも署名も無い。2026-12-10 のレビュー）。
        /// </summary>
        public static MailAccount SenderFor(IList<MailAccount> sendable, MimeMessage message, string preferred)
        {
            if (sendable == null || sendable.Count == 0) return null;
            var chosen = sendable.FirstOrDefault(account => preferred != null && account.Name == preferred);
            if (chosen != null) return chosen;
            Func<IEnumerable<MailboxAddress>, MailAccount> mine = boxes =>
            {
                var addresses = boxes.Select(box => box.Address ?? string.Empty).ToList();
                return sendable.FirstOrDefault(account => addresses.Any(address => string.Equals(address, account.Address, StringComparison.OrdinalIgnoreCase)));
            };
            return mine(message.To.Mailboxes.Concat(message.Cc.Mailboxes)) ?? mine(message.From.Mailboxes) ?? sendable[0];
        }
    }

    /// <summary>AI が書いているメールを直す中身（null の欄は変えない）。</summary>
    public sealed class ComposeEdit
    {
        public string To;
        public string Cc;
        public string Bcc;
        public string Subject;
        public string Body;
        /// <summary>読んだときの差出人のアカウント（直すまでに差出人を替えていたら直さない）。</summary>
        public string Account;
        /// <summary>-Compose で読んだときの中身の印（ComposeSnapshot.Version）。</summary>
        public string Version;

        public bool Empty
        {
            get { return To == null && Cc == null && Bcc == null && Subject == null && Body == null; }
        }

        /// <summary>直す欄の名前（知らせに出す）。</summary>
        public List<string> Fields()
        {
            var list = new List<string>();
            if (To != null) list.Add("宛先");
            if (Cc != null) list.Add("CC");
            if (Bcc != null) list.Add("BCC");
            if (Subject != null) list.Add("件名");
            if (Body != null) list.Add("本文");
            return list;
        }
    }

    /// <summary>
    /// AI が書いているメールを読む・直す（2026-12-03。利用者の希望: 書いている途中のメールを AI から扱えないと不便。利用者の判断: 宛先・CC・BCC・件名・本文を読めて、どれも直せる。
    /// 差出人が「AI に渡す」のアカウントのときだけ。送るのは利用者）。mail.ps1 の -Compose（読む）と -ComposeSet（直す。mail-compose-&lt;会話の名前&gt;.txt）。
    /// 直すファイルの形: 頭に「To: …」「Cc: …」「Bcc: …」「Subject: …」の行（書いた欄だけを、書いた値に替える。値が空なら空にする）、空の行のあとに本文（あれば本文の全部を替える。
    /// 空の行が無ければ本文は変えない）。画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// </summary>
    public static class MailComposeAi
    {
        /// <summary>読んだ結果のファイルの中身。</summary>
        public static string Describe(ComposeSnapshot snapshot)
        {
            var text = new StringBuilder();
            text.Append("# 書いているメール（Tsuzuri のメーラーのメールを書く画面。まだ送っていない。送るのは利用者）\n");
            // 説明は別の行に（Version の行を丸ごと写しても、印だけが値になるように。2026-12-03 のレビュー）
            text.Append("# 次の Version の行は今の中身の印。-ComposeSet のファイルの1行目に、この行をそのまま写す（利用者が書き足すと変わり、変わっていたら直せない）\n");
            text.Append("Version: ").Append(snapshot.Version).Append('\n');
            text.Append("アカウント: ").Append(snapshot.Account).Append('\n');
            text.Append("差出人: ").Append(snapshot.From).Append("（AI からは替えられない）\n");
            text.Append("宛先: ").Append(snapshot.To).Append('\n');
            text.Append("CC: ").Append(snapshot.Cc).Append('\n');
            text.Append("BCC: ").Append(snapshot.Bcc).Append('\n');
            text.Append("件名: ").Append(snapshot.Subject).Append('\n');
            text.Append("添付: ").Append(snapshot.Attachments.Count == 0 ? "なし" : string.Join("、", snapshot.Attachments)).Append("（AI からは足せない・外せない）\n");
            if (snapshot.QuoteHeading != null)
            {
                text.Append("# 元のメール（返信・転送で、本文の下に付く。書く画面でも AI からも直せない）\n");
                text.Append((snapshot.QuoteText ?? snapshot.QuoteHeading).Replace("\r\n", "\n").TrimEnd('\n')).Append('\n');
            }
            text.Append("# 本文（Markdown。この行の下から終わりまでの全部。画像・図の行（![…](…)）は書く画面に貼った画像なので、直すときもそのまま残す）\n");
            text.Append((snapshot.Body ?? string.Empty).Replace("\r\n", "\n"));
            return text.ToString();
        }

        /// <summary>直すファイルを読む。読めなければ false（problem にわけ。何も直さない）。</summary>
        public static bool Parse(string content, out ComposeEdit edit, out string problem)
        {
            edit = new ComposeEdit();
            problem = null;
            var text = (content ?? string.Empty).Replace("\r\n", "\n");
            if (text.Length > 0 && text[0] == '﻿') text = text.Substring(1);
            var lines = text.Split('\n');
            var i = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length == 0) break;
                var colon = line.IndexOf(':');
                var name = colon > 0 ? line.Substring(0, colon).Trim() : string.Empty;
                var value = colon > 0 ? line.Substring(colon + 1).Trim() : string.Empty;
                if (!new[] { "Version", "To", "Cc", "Bcc", "Subject" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    problem = "頭の行は「Version: …」「To: …」「Cc: …」「Bcc: …」「Subject: …」だけ（" + (line.Length > 40 ? line.Substring(0, 40) + "…" : line) + "）。本文は空の行のあとに書く。何も直していない";
                    return false;
                }
                if (!seen.Add(name))
                {
                    problem = "「" + name + ":」の行が2つある。何も直していない";
                    return false;
                }
                if (string.Equals(name, "Version", StringComparison.OrdinalIgnoreCase))
                {
                    // 印は最初の空白・括弧までの字（後ろに説明を写してきても読めるように）
                    var end = value.IndexOfAny(new[] { ' ', '\u3000', '（', '(' });
                    edit.Version = end < 0 ? value : value.Substring(0, end);
                }
                else if (string.Equals(name, "To", StringComparison.OrdinalIgnoreCase)) edit.To = value;
                else if (string.Equals(name, "Cc", StringComparison.OrdinalIgnoreCase)) edit.Cc = value;
                else if (string.Equals(name, "Bcc", StringComparison.OrdinalIgnoreCase)) edit.Bcc = value;
                else edit.Subject = value;
            }
            // 空の行のあとが本文。空白・改行だけなら本文は変えない（Write ツールが終わりに付ける改行で、頭の行だけのファイルの本文を消さないように。2026-12-03 のレビュー。本文を空にする道は無い）
            if (i < lines.Length)
            {
                var body = string.Join("\n", lines.Skip(i + 1));
                if (body.Trim().Length > 0) edit.Body = body;
            }
            if (string.IsNullOrEmpty(edit.Version))
            {
                problem = "1行目に、-Compose の結果の「Version: …」の行を書く（読んでから直すため）。何も直していない";
                return false;
            }
            if (edit.Empty)
            {
                problem = "直す欄が無い（Version のほかの頭の行も、空の行のあとの本文も無い）。何も直していない";
                return false;
            }
            foreach (var pair in new[] { Tuple.Create("To", edit.To), Tuple.Create("Cc", edit.Cc), Tuple.Create("Bcc", edit.Bcc) })
            {
                if (string.IsNullOrEmpty(pair.Item2)) continue;
                MimeKit.InternetAddressList parsed;
                // 送るときと同じく、どのアドレスにも @ が要る（MailCompose）
                if (!MimeKit.InternetAddressList.TryParse(pair.Item2.Replace("、", ",").Replace(";", ","), out parsed) || parsed.Mailboxes.Count() == 0
                    || parsed.Mailboxes.Any(box => box.Address == null || !box.Address.Contains("@")))
                {
                    problem = "「" + pair.Item1 + ":」のアドレスを読めない（" + pair.Item2 + "）。アドレスを「,」で区切る（名前 <address@example.com> の形でもよい）。何も直していない";
                    return false;
                }
            }
            return true;
        }
    }
}
