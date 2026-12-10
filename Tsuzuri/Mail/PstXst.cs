using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MimeKit;
using XstReader;
using XstReader.ElementProperties;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// PST ファイルを XstReader（MS-PL。Outlook が無くても読める）で読み、PstMail の木（PstNode・PstEntry）にする（2026-12-10）。
    /// 1通は、元の見出し（PidTagTransportMessageHeaders）があればそれを使い、無ければ差出人・宛先・日時・件名から見出しを作って、MIME の形に組み立てる。
    /// 本文は HTML > テキスト > RTF（テキストに直す）の順。添付はファイルと、添付されたメール（中も同じように組み立てる）。
    /// 書くことはしない（XstReader は読むだけ）。
    /// </summary>
    public sealed class PstXst : IPstSource
    {
        private readonly XstFile _file;

        private PstXst(string path)
        {
            _file = new XstFile(path);
            Root = Node(_file.RootFolder);
        }

        public static IPstSource Open(string path)
        {
            return new PstXst(path);
        }

        public PstNode Root { get; private set; }

        public void Dispose()
        {
            _file.Dispose();
        }

        private static PstNode Node(XstFolder folder)
        {
            var node = new PstNode
            {
                Name = folder.DisplayName,
                Class = Text(folder, PropertyCanonicalName.PidTagContainerClass),
                Count = folder.ContentCount,
                Unread = folder.ContentUnreadCount,
            };
            foreach (var child in folder.Folders) node.Children.Add(Node(child));
            node.Messages = () => folder.Messages.Select(Entry).ToList();
            return node;
        }

        private static string Text(XstElement element, PropertyCanonicalName name)
        {
            try
            {
                var value = element.Properties.Contains(name) ? element.Properties[name].Value : null;
                return value as string ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static long Number(XstElement element, PropertyCanonicalName name)
        {
            try
            {
                var value = element.Properties.Contains(name) ? element.Properties[name].Value : null;
                return value == null ? 0 : Convert.ToInt64(value);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static PstEntry Entry(XstMessage message)
        {
            var from = Sender(message);
            return new PstEntry
            {
                Subject = message.Subject ?? string.Empty,
                From = from != null ? Show(from) : message.From ?? string.Empty,
                To = List(Recipients(message.Recipients.To)),
                Cc = List(Recipients(message.Recipients.Cc)),
                MessageId = message.InternetMessageId,
                Date = (message.Date ?? message.SubmittedTime ?? message.ReceivedTime).HasValue ? (DateTime?)Utc((message.Date ?? message.SubmittedTime ?? message.ReceivedTime).Value) : null,
                Read = message.IsRead,
                Flagged = Number(message, PropertyCanonicalName.PidTagFlagStatus) == 2,
                Attached = Safe(() => message.HasAttachmentsVisibleFiles),
                Size = Number(message, PropertyCanonicalName.PidTagMessageSize),
                Load = () => Build(message),
                Body = () => BodyText(message),
            };
        }

        private static bool Safe(Func<bool> read)
        {
            try
            {
                return read();
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>XstReader の日時は UTC のことも、ローカルのこともある（Kind で分かる。分からなければ UTC とみなす）。</summary>
        private static DateTime Utc(DateTime value)
        {
            return value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        // ---------------------------------------------------------------
        // アドレス
        // ---------------------------------------------------------------

        /// <summary>アドレス（SMTP があればそれ。Exchange の中の「/O=…」の形しか無ければ、それを名前に足して、アドレスは空にする）。</summary>
        private static MailboxAddress Box(string name, string address, string smtp)
        {
            var mail = !string.IsNullOrEmpty(smtp) ? smtp : address ?? string.Empty;
            name = name ?? string.Empty;
            if (mail.IndexOf('@') > 0)
            {
                try
                {
                    return new MailboxAddress(name, mail.Trim());
                }
                catch (Exception)
                {
                }
            }
            if (name.Length == 0 && mail.Length == 0) return null;
            try
            {
                return new MailboxAddress(name.Length > 0 ? name : mail, "unknown@invalid");
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static MailboxAddress Sender(XstMessage message)
        {
            var smtp = Text(message, PropertyCanonicalName.PidTagSentRepresentingSmtpAddress);
            if (smtp.Length == 0) smtp = Text(message, PropertyCanonicalName.PidTagSenderSmtpAddress);
            var name = Text(message, PropertyCanonicalName.PidTagSenderName);
            var address = Text(message, PropertyCanonicalName.PidTagSentRepresentingEmailAddress);
            if (address.Length == 0) address = Text(message, PropertyCanonicalName.PidTagSenderEmailAddress);
            var box = Box(name.Length > 0 ? name : message.From, address, smtp);
            return box;
        }

        private static List<MailboxAddress> Recipients(IEnumerable<XstRecipient> recipients)
        {
            var list = new List<MailboxAddress>();
            try
            {
                foreach (var recipient in recipients ?? Enumerable.Empty<XstRecipient>())
                {
                    var box = Box(recipient.DisplayName, recipient.Address, Text(recipient, PropertyCanonicalName.PidTagSmtpAddress));
                    if (box != null) list.Add(box);
                }
            }
            catch (Exception)
            {
            }
            return list;
        }

        private static string Show(MailboxAddress box)
        {
            if (box.Address == "unknown@invalid") return box.Name;
            return string.IsNullOrEmpty(box.Name) ? box.Address : box.ToString();
        }

        private static string List(List<MailboxAddress> boxes)
        {
            return string.Join(", ", boxes.Select(Show));
        }

        // ---------------------------------------------------------------
        // 本文
        // ---------------------------------------------------------------

        private static string BodyText(XstMessage message)
        {
            var body = message.Body;
            if (body == null) return string.Empty;
            if (body.Format == XstMessageBodyFormat.Rtf)
            {
                var plain = Text(message, PropertyCanonicalName.PidTagBody);
                return plain.Length > 0 ? plain : Rtf.ToText(body.Text ?? string.Empty);
            }
            return body.Text ?? string.Empty;
        }

        // ---------------------------------------------------------------
        // 1通を MIME に
        // ---------------------------------------------------------------

        private static readonly HashSet<string> Dropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Content-Type", "Content-Transfer-Encoding", "Content-Disposition", "Content-ID", "Content-Description", "Content-Language", "MIME-Version",
        };

        private static MimeMessage Build(XstMessage source)
        {
            var message = new MimeMessage();
            var headers = Text(source, PropertyCanonicalName.PidTagTransportMessageHeaders);
            var fromHeaders = false;
            if (headers.Trim().Length > 0)
            {
                try
                {
                    using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(headers.TrimEnd() + "\r\n\r\n")))
                    {
                        var list = HeaderList.Load(stream);
                        // Tsuzuri の印（読めなかった添付）は、外から届いた見出しにあっても写さない（送り手が偽の印を書けないように。2026-12-10 のレビュー）
                        foreach (var header in list)
                            if (!Dropped.Contains(header.Field) && !PstMail.IsMissingHeader(header.Field)) message.Headers.Add(header);
                        fromHeaders = message.From.Count > 0;
                    }
                }
                catch (Exception)
                {
                    message = new MimeMessage();
                }
            }
            if (!fromHeaders)
            {
                // 元の見出しが無い（Outlook で作った下書き・送ったメールなど）: PST の項目から作る
                message = new MimeMessage();
                var sender = Sender(source);
                if (sender != null) message.From.Add(sender);
                message.To.AddRange(Recipients(source.Recipients.To));
                message.Cc.AddRange(Recipients(source.Recipients.Cc));
                message.Subject = source.Subject ?? string.Empty;
                var when = source.Date ?? source.SubmittedTime ?? source.ReceivedTime;
                if (when.HasValue) message.Date = new DateTimeOffset(Utc(when.Value));
                if (!string.IsNullOrEmpty(source.InternetMessageId)) message.MessageId = source.InternetMessageId.Trim('<', '>', ' ');
            }

            var builder = new BodyBuilder();
            var listUnread = false;
            var innerMissing = new List<string>();   // 中の添付を読めなかった、添付のメール
            var missing = new List<string>();   // 読めなかった添付（2026-12-10 のレビュー: 黙って飛ばし、欠けたメールを手元に貯めて、次も転送でも欠けたままだった）
            var body = source.Body;
            if (body != null && body.Format == XstMessageBodyFormat.Html) builder.HtmlBody = body.Text ?? string.Empty;
            else builder.TextBody = BodyText(source);
            try
            {
                foreach (var attachment in source.Attachments)
                {
                    string label = null;
                    try
                    {
                        label = !string.IsNullOrEmpty(attachment.LongFileName) ? attachment.LongFileName : !string.IsNullOrEmpty(attachment.FileName) ? attachment.FileName : attachment.DisplayName;
                        if (attachment.IsEmail && attachment.AttachedEmailMessage != null)
                        {
                            var inner = Build(attachment.AttachedEmailMessage);
                            if (PstMail.IsPartial(inner)) innerMissing.Add(string.IsNullOrWhiteSpace(label) ? "名前の無い添付のメール" : label);
                            builder.Attachments.Add(new MessagePart { Message = inner });
                            continue;
                        }
                        // 中身を取れない添付のメールは、黙って飛ばさず読めなかったものにする（前は印を付けずに飛ばし、欠けたメールを手元に貯めて、二度と読み直さなかった。2026-12-10 のレビュー）
                        if (attachment.IsEmail)
                        {
                            missing.Add(string.IsNullOrWhiteSpace(label) ? "名前の無い添付のメール" : label);
                            continue;
                        }
                        // ファイルでない添付（クラウドの添付のリンク・RTF の埋め込みの部品など）は、もともと PST にファイルとして無いので飛ばす
                        // （読めなかったものにすると、普通のメールでも開くたびに知らせが出て、手元にも貯めなかった。同じレビュー）
                        if (!attachment.IsFile) continue;
                        byte[] bytes;
                        using (var stream = new MemoryStream())
                        {
                            attachment.SaveToStream(stream);
                            bytes = stream.ToArray();
                        }
                        var name = !string.IsNullOrEmpty(attachment.LongFileName) ? attachment.LongFileName : !string.IsNullOrEmpty(attachment.FileName) ? attachment.FileName : attachment.DisplayName;
                        if (string.IsNullOrEmpty(name)) name = "添付";
                        if (builder.HtmlBody != null && attachment.HasContentId && !string.IsNullOrEmpty(attachment.ContentId))
                        {
                            var linked = builder.LinkedResources.Add(name, bytes);
                            linked.ContentId = attachment.ContentId.Trim('<', '>', ' ');
                        }
                        else builder.Attachments.Add(name, bytes);
                    }
                    catch (Exception)
                    {
                        // 読めない添付は飛ばし（本文は見せる）、読めなかったと印を付ける（PstMail が手元に貯めず、利用者に知らせる）
                        missing.Add(string.IsNullOrWhiteSpace(label) ? "名前の無い添付" : label);
                    }
                }
            }
            catch (Exception)
            {
                listUnread = true;   // 添付の一覧そのものを読めなかった（名前は分からない）
            }
            message.Body = builder.ToMessageBody();
            PstMail.MarkMissing(message, missing, innerMissing, listUnread);
            return message;
        }
    }

    /// <summary>RTF を文字だけにする（PST の本文が RTF しか無いとき。段落・改行・\'hh・\uN を読み、書式と仕組みのかたまりは捨てる）。</summary>
    public static class Rtf
    {
        private static readonly HashSet<string> Skipped = new HashSet<string>(StringComparer.Ordinal)
        {
            "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "footer", "headerl", "headerr", "footerl", "footerr", "listtable", "listoverridetable", "rsidtbl", "generator", "xmlnstbl", "themedata", "colorschememapping", "latentstyles", "datastore",
        };

        public static string ToText(string rtf)
        {
            if (string.IsNullOrEmpty(rtf) || !rtf.TrimStart().StartsWith("{\\rtf", StringComparison.Ordinal)) return rtf ?? string.Empty;
            var output = new StringBuilder();
            var stack = new Stack<bool>();
            var skip = false;
            var htmlrtf = false;   // HTML を包んだ RTF（\fromhtml1）の、RTF のためだけの所（\htmlrtf … \htmlrtf0）
            var skipCount = 1;   // \ucN（\uN の後ろで飛ばす字の数）
            var pendingSkip = 0;
            Encoding codepage = null;
#if NETCOREAPP
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }
            catch (Exception)
            {
            }
#endif
            var bytes = new List<byte>();
            Action flush = () =>
            {
                if (bytes.Count == 0) return;
                var encoding = codepage ?? Encoding.GetEncoding(1252);
                output.Append(encoding.GetString(bytes.ToArray()));
                bytes.Clear();
            };
            for (var i = 0; i < rtf.Length; i++)
            {
                var c = rtf[i];
                if (c == '{')
                {
                    flush();
                    stack.Push(skip);
                    continue;
                }
                if (c == '}')
                {
                    flush();
                    skip = stack.Count > 0 ? stack.Pop() : false;
                    continue;
                }
                if (c == '\\')
                {
                    if (i + 1 >= rtf.Length) break;
                    var next = rtf[i + 1];
                    if (next == '\\' || next == '{' || next == '}')
                    {
                        flush();
                        if (!skip && !htmlrtf) output.Append(next);
                        i++;
                        continue;
                    }
                    if (next == '*')
                    {
                        skip = true;
                        i++;
                        continue;
                    }
                    if (next == '\'')
                    {
                        if (i + 3 < rtf.Length)
                        {
                            int value;
                            if (int.TryParse(rtf.Substring(i + 2, 2), System.Globalization.NumberStyles.HexNumber, null, out value))
                            {
                                if (pendingSkip > 0) pendingSkip--;
                                else if (!skip && !htmlrtf) bytes.Add((byte)value);
                            }
                        }
                        i += 3;
                        continue;
                    }
                    // 制御語
                    var start = i + 1;
                    var end = start;
                    while (end < rtf.Length && char.IsLetter(rtf[end])) end++;
                    var word = rtf.Substring(start, end - start);
                    var numberStart = end;
                    if (end < rtf.Length && (rtf[end] == '-' || char.IsDigit(rtf[end])))
                    {
                        end++;
                        while (end < rtf.Length && char.IsDigit(rtf[end])) end++;
                    }
                    var numberText = rtf.Substring(numberStart, end - numberStart);
                    int number;
                    var hasNumber = int.TryParse(numberText, out number);
                    if (end < rtf.Length && rtf[end] == ' ') end++;
                    i = end - 1;
                    if (word.Length == 0)
                    {
                        // 「\~」などの記号
                        if (next == '~' && !skip) output.Append(' ');
                        i = start;
                        continue;
                    }
                    if (Skipped.Contains(word))
                    {
                        skip = true;
                        continue;
                    }
                    if (word == "htmlrtf")
                    {
                        flush();
                        htmlrtf = !(hasNumber && number == 0);
                        continue;
                    }
                    if (word == "ansicpg" && hasNumber)
                    {
                        try
                        {
                            codepage = Encoding.GetEncoding(number);
                        }
                        catch (Exception)
                        {
                        }
                        continue;
                    }
                    if (word == "uc" && hasNumber)
                    {
                        skipCount = Math.Max(0, number);
                        continue;
                    }
                    if (word == "u" && hasNumber)
                    {
                        flush();
                        if (!skip && !htmlrtf) output.Append((char)(number < 0 ? number + 65536 : number));
                        pendingSkip = skipCount;
                        continue;
                    }
                    if (skip || htmlrtf) continue;
                    flush();
                    if (word == "par" || word == "line" || word == "sect" || word == "page") output.Append('\n');
                    else if (word == "tab") output.Append('\t');
                    else if (word == "cell") output.Append('\t');
                    else if (word == "row") output.Append('\n');
                    continue;
                }
                if (c == '\r' || c == '\n') continue;
                if (pendingSkip > 0)
                {
                    pendingSkip--;
                    continue;
                }
                if (skip || htmlrtf) continue;
                flush();
                output.Append(c);
            }
            flush();
            return output.ToString().Trim();
        }
    }
}
