using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// 返信・転送で付ける元のメール（2026-12-01。利用者の判断。Gmail と同じく、元のメールの HTML をそのまま引用の枠に入れて、書いた本文の下に付ける）。
    /// 前は元のメールを文字にして「> 」を付け、書く画面の本文（Markdown）に入れていたので、元の見た目（表・色・画像）が消え、
    /// 送るときに引用の字が Markdown として読み直されて崩れた（「*」で斜体、行頭の「#」で見出し、「----」の上の行が見出し など）。
    /// 引用は書く画面では直せない（下に見えるだけ）。送るときに、HTML の部分には元の HTML を、文字の部分には「> 」を付けた元の文字を付ける。
    /// 元のメールの埋め込みの画像（cid:）は、写しをメールに入れる。
    /// 下書きに保存して開き直せるよう、本文（Markdown）の長さを X-Tsuzuri-Quote に書き、HTML の引用には data-tsuzuri-quote の印を付ける。
    /// 画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// </summary>
    public sealed class MailQuote
    {
        /// <summary>文字の部分のうち、頭から何文字（改行は \n で数える）が書いた本文（Markdown）か。残りは空の行を挟んで引用。</summary>
        public const string Header = "X-Tsuzuri-Quote";

        /// <summary>HTML の引用の枠の印。</summary>
        private const string Marker = "data-tsuzuri-quote";

        /// <summary>引用の頭（返信は「2026年12月1日(火) 10:00 名前 &lt;アドレス&gt;:」、転送は「---------- 転送するメール ----------」と差出人・日時・件名・宛先）。書く画面に出す。</summary>
        public string Heading = string.Empty;

        /// <summary>HTML の部分に付ける引用（印の付いた div の全部）。</summary>
        public string Html = string.Empty;

        /// <summary>文字の部分に付ける引用（頭の行と、返信なら「> 」を付けた元の文字）。</summary>
        public string Text = string.Empty;

        /// <summary>引用の HTML が使う埋め込みの画像（元のメールの部品の写し）。</summary>
        public List<MimePart> Resources = new List<MimePart>();

        /// <summary>返信の引用。</summary>
        public static MailQuote ForReply(MimeMessage original)
        {
            var heading = MailCompose.Attribution(original);
            var text = MailClient.BodyText(original);
            var quote = new MailQuote
            {
                Heading = heading,
                Text = heading + "\n" + string.Join("\n", text.Split('\n').Select(line => "> " + line)),
            };
            quote.Html = "<div class=\"gmail_quote\" " + Marker + "=\"reply\"><div class=\"gmail_attr\">" + Encode(heading) + "<br></div>"
                         + "<blockquote class=\"gmail_quote\" style=\"margin:0 0 0 .8ex;border-left:1px solid #ccc;padding-left:1ex\">"
                         + BodyHtml(original, text) + "</blockquote></div>";
            quote.Resources = Images(original, quote.Html);
            return quote;
        }

        /// <summary>転送の引用（字下げはしない。Gmail と同じ）。</summary>
        public static MailQuote ForForward(MimeMessage original)
        {
            var lines = new List<string>
            {
                "---------- 転送するメール ----------",
                "差出人: " + MailClient.AddressText(original.From),
                "日時: " + MailCompose.When(original),
                "件名: " + MailClient.Line(original.Subject ?? string.Empty),
                "宛先: " + MailClient.AddressText(original.To),
            };
            if (original.Cc.Count > 0) lines.Add("CC: " + MailClient.AddressText(original.Cc));
            var heading = string.Join("\n", lines);
            var text = MailClient.BodyText(original);
            var quote = new MailQuote { Heading = heading, Text = heading + "\n\n" + text };
            quote.Html = "<div class=\"gmail_quote\" " + Marker + "=\"forward\"><div class=\"gmail_attr\">" + string.Join("<br>", lines.Select(Encode)) + "<br></div><br>"
                         + BodyHtml(original, text) + "</div>";
            quote.Resources = Images(original, quote.Html);
            return quote;
        }

        /// <summary>
        /// 送る形（MailMarkdown.Render の結果）に引用を付け、文字の部分のどこまでが本文かを見出しに書く（markdown は書いた本文）。
        /// 付けたあとで MailMarkdown.Fill し、AddResources で埋め込みの画像を入れる。
        /// </summary>
        public void AttachTo(MailMarkdown.Result body, string markdown, MimeMessage message)
        {
            markdown = (markdown ?? string.Empty).Replace("\r\n", "\n");
            body.Text = markdown.Replace("\n", "\r\n") + "\r\n\r\n" + Text.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";
            body.Html = AppendHtml(body.Html, Html);
            message.Headers.Remove(Header);
            message.Headers.Add(Header, markdown.Length.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>引用の埋め込みの画像を入れる（組み立てるたびに写しを作る。同じ部品を2つのメールに入れないように）。</summary>
        public void AddResources(BodyBuilder builder)
        {
            foreach (var part in Resources)
            {
                var copy = Clone(part);
                if (copy != null) builder.LinkedResources.Add(copy);
            }
        }

        /// <summary>
        /// Tsuzuri で書いた下書き（MailMarkdown.IsOurs）を開き直す: 文字の部分を本文（markdown）と引用に分け、HTML の引用と埋め込みの画像を取り出す。
        /// 引用が無い（X-Tsuzuri-Quote が無い・形が合わない）なら null で、markdown は文字の部分の全部。
        /// </summary>
        public static MailQuote FromDraft(MimeMessage draft, out string markdown)
        {
            var text = (draft.TextBody ?? string.Empty).Replace("\r\n", "\n");
            markdown = text;
            int length;
            if (!int.TryParse(draft.Headers[Header] ?? string.Empty, NumberStyles.None, CultureInfo.InvariantCulture, out length)) return null;
            if (length > text.Length || !text.Substring(length).StartsWith("\n\n", StringComparison.Ordinal)) return null;
            markdown = text.Substring(0, length);
            var quote = new MailQuote { Text = text.Substring(length + 2).TrimEnd('\n') };
            var firstBreak = quote.Text.IndexOf('\n');
            quote.Heading = firstBreak < 0 ? quote.Text : quote.Text.Substring(0, firstBreak);
            if (quote.Heading.StartsWith("---------- ", StringComparison.Ordinal))
            {
                var blank = quote.Text.IndexOf("\n\n", StringComparison.Ordinal);
                quote.Heading = blank < 0 ? quote.Text : quote.Text.Substring(0, blank);
            }
            var html = draft.HtmlBody ?? string.Empty;
            var mark = html.IndexOf(Marker + "=", StringComparison.Ordinal);
            var start = mark < 0 ? -1 : html.LastIndexOf("<div", mark, StringComparison.OrdinalIgnoreCase);
            if (start >= 0)
            {
                var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                if (end < start) end = html.Length;
                quote.Html = html.Substring(start, end - start).Trim();
                quote.Resources = Images(draft, quote.Html);
            }
            else
            {
                // HTML の引用が見つからない（ほかのメーラーで直された等）: 文字の引用から作り直す
                quote.Html = "<div class=\"gmail_quote\" " + Marker + "=\"text\"><div style=\"white-space:pre-wrap\">" + Encode(quote.Text) + "</div></div>";
            }
            return quote;
        }

        /// <summary>HTML の本文の終わり（&lt;/body&gt; の前）に引用を入れる。</summary>
        public static string AppendHtml(string html, string quote)
        {
            html = html ?? string.Empty;
            var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            return end < 0 ? html + quote + "\r\n" : html.Substring(0, end) + quote + "\r\n" + html.Substring(end);
        }

        private static readonly Regex BodyOpen = new Regex(@"<body[^>]*>", RegexOptions.IgnoreCase);
        private static readonly Regex BodyClose = new Regex(@"</body\s*>", RegexOptions.IgnoreCase);
        private static readonly Regex Dropped = new Regex(@"<(script|head|title)\b[^>]*>.*?</\1\s*>|<!DOCTYPE[^>]*>|</?(html|body)\b[^>]*>|<meta\b[^>]*>|<base\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex Cid = new Regex(@"cid:([^""'\s\)>]+)", RegexOptions.IgnoreCase);

        /// <summary>
        /// 元のメールの本文を、引用の枠に入れる HTML にする。HTML があれば body の中だけ（head の style・台本は入れない。入れると書いた本文の見た目まで変わる）。
        /// 文字だけのメールは、字をそのまま（改行・空白を残して）出す。
        /// </summary>
        private static string BodyHtml(MimeMessage original, string text)
        {
            var html = MailHtml.Html(original);
            if (html == null) return "<div style=\"white-space:pre-wrap\">" + Encode(text) + "</div>";
            var open = BodyOpen.Match(html);
            if (open.Success)
            {
                var rest = html.Substring(open.Index + open.Length);
                var close = BodyClose.Match(rest);
                html = close.Success ? rest.Substring(0, close.Index) : rest;
            }
            return Dropped.Replace(html, string.Empty);
        }

        /// <summary>HTML が cid: で使っている、メールの中の埋め込みの部品の写し（Tsuzuri の添付フォルダの印は外す）。</summary>
        private static List<MimePart> Images(MimeMessage message, string html)
        {
            var used = new HashSet<string>(Cid.Matches(html).Cast<Match>().Select(match => WebUtility.UrlDecode(match.Groups[1].Value)), StringComparer.OrdinalIgnoreCase);
            var parts = new List<MimePart>();
            if (used.Count == 0) return parts;
            foreach (var pair in MailHtml.Inline(message))
            {
                if (!used.Contains(pair.Key)) continue;
                var copy = Clone(pair.Value);
                if (copy == null) continue;   // 写せない部品は付けない（画像が1つ欠けるだけで、返信は書ける）
                copy.Headers.Remove(MailMarkdown.FileHeader);
                parts.Add(copy);
            }
            return parts;
        }

        /// <summary>部品の写し（写せなければ null）。</summary>
        private static MimePart Clone(MimePart part)
        {
            try
            {
                using (var memory = new MemoryStream())
                {
                    part.WriteTo(memory);
                    memory.Position = 0;
                    return MimeEntity.Load(memory) as MimePart;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Encode(string text)
        {
            return WebUtility.HtmlEncode(text ?? string.Empty).Replace("\r\n", "\n").Replace("\n", "<br>");
        }
    }
}
