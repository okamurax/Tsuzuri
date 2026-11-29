using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// HTML のメールを読む欄で見せるための下ごしらえ（2026-11-29。利用者の希望。前は HTML からタグを除いた文字だけを出していた）。画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// 見せるのは WebView2（Views/MailHtmlView.cs）で、台本は動かさない。外から届いた HTML なので、次の決まりで包む:
    /// ・頭に Content-Security-Policy を足し、読み込めるのは、このアプリの仮の場所（埋め込みの画像）と data: だけ。外の画像・部品は、利用者がそのメールで「表示する」を押したときだけ（開いたことが送り主に知られるため）
    /// ・埋め込みの画像（cid:）は、仮の場所の /cid/〜 に書き換え、メールの中の部品から出す
    /// ・台本・フォーム・frame・object は CSP で止める（WebView2 の側でも台本を切る）
    /// </summary>
    public static class MailHtml
    {
        /// <summary>読む欄の仮の場所（外には出ない。WebView2 が WebResourceRequested で答える）。</summary>
        public const string Origin = "https://mail.tsuzuri.invalid/";

        /// <summary>HTML の本文（無ければ null）。</summary>
        public static string Html(MimeMessage message)
        {
            var html = message.HtmlBody;
            return string.IsNullOrWhiteSpace(html) ? null : html;
        }

        /// <summary>埋め込みの部品（Content-Id → 部品）。</summary>
        public static Dictionary<string, MimePart> Inline(MimeMessage message)
        {
            var parts = new Dictionary<string, MimePart>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in message.BodyParts.OfType<MimePart>())
            {
                if (string.IsNullOrEmpty(part.ContentId)) continue;
                var id = part.ContentId.Trim('<', '>');
                if (!parts.ContainsKey(id)) parts[id] = part;
            }
            return parts;
        }

        /// <summary>部品の中身（埋め込みの画像を出すため）。読めなければ null。</summary>
        public static byte[] Bytes(MimePart part)
        {
            try
            {
                using (var memory = new MemoryStream())
                {
                    part.Content.DecodeTo(memory);
                    return memory.ToArray();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static readonly Regex Cid = new Regex(@"cid:([^""'\s\)>]+)", RegexOptions.IgnoreCase);
        private static readonly Regex Remote = new Regex(@"(?:src|background|href)\s*=\s*[""']?\s*(?:https?:)?//|url\(\s*[""']?\s*(?:https?:)?//|@import", RegexOptions.IgnoreCase);
        private static readonly Regex Head = new Regex(@"<head[^>]*>", RegexOptions.IgnoreCase);
        private static readonly Regex HtmlTag = new Regex(@"<html[^>]*>", RegexOptions.IgnoreCase);

        /// <summary>外の画像・部品を読み込もうとしているか（「外部の画像を表示していません」を出すため）。リンク（a の href）は数えない。</summary>
        public static bool HasRemote(string html)
        {
            if (string.IsNullOrEmpty(html)) return false;
            var withoutLinks = Regex.Replace(html, @"<a\s[^>]*>", "<a>", RegexOptions.IgnoreCase);
            return Remote.IsMatch(withoutLinks);
        }

        /// <summary>
        /// 見せる形にする: cid: を仮の場所に書き換え、CSP と、文字コード・見た目の下地（白い地・余白・横にはみ出さない）を頭に足す。
        /// allowRemote なら、外の画像・部品（https と http）も読み込ませる。
        /// </summary>
        public static string Prepare(string html, bool allowRemote)
        {
            var body = Cid.Replace(html ?? string.Empty, match => Origin + "cid/" + Uri.EscapeDataString(Uri.UnescapeDataString(match.Groups[1].Value)));
            var remote = allowRemote ? " https: http:" : string.Empty;
            var policy = "default-src 'none'; img-src " + Origin + " data:" + remote + "; style-src 'unsafe-inline' " + Origin + remote + "; font-src data:" + remote
                         + "; media-src 'none'; script-src 'none'; object-src 'none'; frame-src 'none'; child-src 'none'; form-action 'none'; base-uri 'none'";
            var prelude = "<meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"" + policy + "\">"
                          + "<meta name=\"referrer\" content=\"no-referrer\">"
                          + "<style>html{background:#ffffff;}body{margin:16px 20px;color:#202124;font-family:'Segoe UI','Yu Gothic UI',Meiryo,sans-serif;font-size:14px;line-height:1.5;word-wrap:break-word;overflow-wrap:anywhere;}"
                          + "img{max-width:100%;height:auto;}table{max-width:100%;}pre{white-space:pre-wrap;}</style>";
            // 頭の印を、本文の head の一番前に入れる（メールの meta で CSP を上書きさせない。CSP は先に読んだものと重なってより厳しくなるだけ）
            var head = Head.Match(body);
            if (head.Success) return body.Insert(head.Index + head.Length, prelude);
            var tag = HtmlTag.Match(body);
            if (tag.Success) return body.Insert(tag.Index + tag.Length, "<head>" + prelude + "</head>");
            return "<!DOCTYPE html><html><head>" + prelude + "</head><body>" + body + "</body></html>";
        }
    }
}
