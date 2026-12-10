using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>宛先の候補の1人。</summary>
    public sealed class MailContact
    {
        public string Address;
        /// <summary>名前（いちばん新しいメールで使われていたもの。無ければ空）。</summary>
        public string Name = string.Empty;
        /// <summary>自分が送った回数（宛先・CC・BCC）。</summary>
        public int Sent;
        /// <summary>この人からのメールに返信した回数（\Answered の付いた受け取ったメール）。</summary>
        public int Replied;
        /// <summary>この人から受け取った回数。</summary>
        public int Received;
        /// <summary>いちばん新しいやり取りの日時（"yyyy-MM-dd HH:mm"。比べるだけ）。</summary>
        public string Last = string.Empty;
        /// <summary>アドレス帳に書いてある（名前はアドレス帳のもの。2026-12-10）。</summary>
        public bool InBook;

        /// <summary>段（-1 = アドレス帳、0 = 送ったことがある、1 = 返信したことがある、2 = 受け取っただけ）。</summary>
        public int Tier
        {
            get { return InBook ? -1 : Sent > 0 ? 0 : Replied > 0 ? 1 : 2; }
        }

        private static readonly char[] Specials = { '(', ')', '<', '>', '[', ']', ':', ';', '@', '\\', ',', '.', '"' };

        /// <summary>欄に入れる形（名前があれば「名前 &lt;アドレス&gt;」。名前に「,」などがあれば引用符で囲む）。</summary>
        public string Text
        {
            get
            {
                if (string.IsNullOrEmpty(Name)) return Address;
                // 記号（「,」「"」「<」など）の無い名前はそのまま（MimeKit は空白のある名前も引用符で囲むが、欄では読みにくい）
                return Name.IndexOfAny(Specials) < 0 ? Name + " <" + Address + ">" : new MailboxAddress(Name, Address).ToString();
            }
        }
    }

    /// <summary>
    /// 宛先の候補（2026-12-01。利用者の希望: Gmail と同じく、宛先に打ち始めたら、やり取りしたことのあるアドレスを絞って出す。2026-12-10 からアドレス帳（mail-addresses.txt）の人を一番上の段に）。
    /// 候補は手元の一覧（各フォルダの index.json。サーバーから読んだ見出し）と、Tsuzuri から送ったときに書く sent-addresses.json から作る。サーバーには聞かない。
    /// 差出人が自分のアカウントのアドレスのメールは「送った」（宛先・CC が候補）、ほかの人からのメールは「受け取った」（差出人が候補）。
    /// 受け取ったメールに返信の印（\Answered）があれば「返信した」。並びは、アドレス帳の人・送った人・返信した人・受け取っただけの人の順で、同じ段ではやり取りの多い順・新しい順。
    /// 受け取っただけの人のうち、返事を受け付けないアドレス（noreply など）は出さない。
    /// 送信済みのフォルダは、開いていなくても見出しを手元に持つ（MailClient.Refresh）。
    /// 画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// </summary>
    public sealed class MailAddresses
    {
        /// <summary>Tsuzuri から送った宛先の覚え（手元の場所の直下）。送信済みが手元に読まれる前でも、すぐ候補に出すため。</summary>
        public const string RecordName = "sent-addresses.json";

        /// <summary>覚えておく送ったメールの数（古いものから捨てる。送信済みの一覧に入れば、そちらで数える）。</summary>
        private const int RecordLimit = 1000;

        private readonly Dictionary<string, MailContact> _contacts = new Dictionary<string, MailContact>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>全部の候補（試験用）。</summary>
        public IEnumerable<MailContact> All
        {
            get { return _contacts.Values; }
        }

        /// <summary>
        /// 手元の一覧と送った宛先の覚えと、アドレス帳（addressBook。AddressBook.Text の字。無ければ null）から作る（重いので、画面のスレッドでは呼ばない）。読めないファイルは飛ばす。
        /// アドレス帳の人は、候補の一番上の段に出し、名前はアドレス帳のものを使う（2026-12-10。利用者の判断: 検索時、アドレス帳優先）。
        /// </summary>
        public static MailAddresses Build(string store, IEnumerable<MailAccount> accounts, string addressBook = null)
        {
            var book = new MailAddresses();
            foreach (var account in accounts ?? Enumerable.Empty<MailAccount>())
            {
                if (!string.IsNullOrEmpty(account.Address)) book._own.Add(account.Address.Trim());
                if (!string.IsNullOrEmpty(account.User) && account.User.Contains("@")) book._own.Add(account.User.Trim());
            }
            if (!string.IsNullOrEmpty(store) && Directory.Exists(store)) book.Learn(store, accounts);
            foreach (var entry in ParseBook(addressBook))
            {
                MailContact contact;
                if (!book._contacts.TryGetValue(entry.Address, out contact)) book._contacts[entry.Address] = contact = new MailContact { Address = entry.Address };
                contact.InBook = true;
                if (entry.Name.Length > 0) contact.Name = entry.Name;   // 名前の無い行なら、やり取りで覚えた名前のまま
            }
            return book;
        }

        /// <summary>手元の一覧と送った宛先の覚えから、やり取りした人を数える。</summary>
        private void Learn(string store, IEnumerable<MailAccount> accounts)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);   // 同じメールを2度数えない（送信済みとほかのフォルダの両方にある・送った覚えにもある）
            foreach (var account in accounts ?? Enumerable.Empty<MailAccount>())
            {
                var folder = MailStore.AccountFolder(store, account);
                if (!Directory.Exists(folder)) continue;
                string[] dirs;
                try
                {
                    dirs = Directory.GetDirectories(folder);
                }
                catch (Exception)
                {
                    continue;
                }
                foreach (var dir in dirs)
                {
                    MailFolderIndex index;
                    try
                    {
                        index = MailStore.Load(dir);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (index.Messages == null) continue;
                    foreach (var item in index.Messages)
                    {
                        if (!string.IsNullOrEmpty(item.MessageId) && !seen.Add(item.MessageId)) continue;
                        Count(item);
                    }
                }
            }

            foreach (var record in LoadRecords(store))
            {
                if (!string.IsNullOrEmpty(record.MessageId) && !seen.Add(record.MessageId)) continue;
                foreach (var text in record.To ?? new List<string>()) Add(text, record.Date, contact => contact.Sent++);
            }
        }

        // ---------------------------------------------------------------
        // アドレス帳（2026-12-10。利用者の希望: 送ると相手に名前が見えるので、名前とアドレスだけを登録したい。テキストに 1 行 1 人でよい）
        // ---------------------------------------------------------------

        /// <summary>アドレス帳の 1 行。</summary>
        public sealed class BookEntry
        {
            public string Address;
            public string Name = string.Empty;
        }

        /// <summary>
        /// アドレス帳の字を読む。1 行に 1 人で、「名前 &lt;アドレス&gt;」「名前, アドレス」「アドレス, 名前」「アドレス」（区切りは「,」「、」かタブ）。
        /// 空の行と「#」で始まる行は飛ばす。読めない行（アドレスが無い・2 つある）は bad に行の番号（1 から）を入れて飛ばす。同じアドレスは後の行を使う（後の行に名前が無ければ、前の行の名前のまま）。
        /// </summary>
        public static List<BookEntry> ParseBook(string text, List<int> bad = null)
        {
            var entries = new Dictionary<string, BookEntry>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            var lines = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var entry = BookLine(line);
                if (entry == null)
                {
                    if (bad != null) bad.Add(i + 1);
                    continue;
                }
                BookEntry before;
                if (!entries.TryGetValue(entry.Address, out before)) order.Add(entry.Address);
                else if (entry.Name.Length == 0) entry.Name = before.Name;   // 後の名前の無い行で、前の行の名前を消さない
                entries[entry.Address] = entry;
            }
            return order.Select(address => entries[address]).ToList();
        }

        /// <summary>
        /// アドレス帳のファイルのバイトを字にする。UTF-16（BOM のあるもの）・UTF-8（BOM はあってもなくてもよい）として読めなければ Shift_JIS として読む
        /// （古いメモ帳などで書いたファイルを化けたまま読み、そのまま保存して名前を壊さないように。2026-12-10 のレビュー）。
        /// </summary>
        public static string DecodeBook(byte[] bytes)
        {
            bytes = bytes ?? new byte[0];
            // UTF-16（メモ帳の「Unicode」）は BOM で見分ける（Shift_JIS として読んで化けたまま保存しないように。2026-12-10 のレビュー）
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(932).GetString(bytes);
            }
        }

        private static readonly Regex AddressPattern = new Regex(@"^[^\s@<>,;""]+@[^\s@<>,;""]+\.[^\s@<>,;""]+$");

        private static BookEntry BookLine(string line)
        {
            // 「名前 <アドレス>」
            var open = line.LastIndexOf('<');
            if (open >= 0 && line.EndsWith(">", StringComparison.Ordinal))
            {
                var address = line.Substring(open + 1, line.Length - open - 2).Trim();
                var name = line.Substring(0, open).Trim().Trim(',', '、', '\t').Trim().Trim('"').Trim();
                // Outlook から写すと名前の所にアドレスが入る（'a@example.com' <a@example.com>）。名前がアドレスと同じなら名前は無しにする
                name = name.Trim('\'', '"').Trim();
                if (string.Equals(name, address, StringComparison.OrdinalIgnoreCase)) name = string.Empty;
                if (!AddressPattern.IsMatch(address) || name.Contains("@")) return null;
                return new BookEntry { Address = address, Name = MailClient.Line(name) };
            }
            // 「名前, アドレス」「アドレス, 名前」「アドレス」
            var parts = line.Split(new[] { ',', '、', '\t' }).Select(part => part.Trim().Trim('"').Trim()).Where(part => part.Length > 0).ToList();
            var addresses = parts.Where(part => part.Contains("@")).ToList();
            if (addresses.Count != 1 || !AddressPattern.IsMatch(addresses[0])) return null;
            return new BookEntry { Address = addresses[0], Name = MailClient.Line(string.Join(" ", parts.Where(part => !part.Contains("@")))) };
        }

        /// <summary>1通を数える。</summary>
        private void Count(MailItem item)
        {
            var from = Parse(item.From).FirstOrDefault();
            if (from != null && _own.Contains(from.Address))
            {
                foreach (var box in Parse(item.To).Concat(Parse(item.Cc))) Add(box, item.Date, contact => contact.Sent++);
                return;
            }
            if (from == null) return;
            Add(from, item.Date, contact =>
            {
                contact.Received++;
                if (item.Answered) contact.Replied++;
            });
        }

        private void Add(string text, string date, Action<MailContact> count)
        {
            foreach (var box in Parse(text)) Add(box, date, count);
        }

        private void Add(MailboxAddress box, string date, Action<MailContact> count)
        {
            var address = (box.Address ?? string.Empty).Trim();
            if (address.Length == 0 || !address.Contains("@") || _own.Contains(address)) return;
            MailContact contact;
            if (!_contacts.TryGetValue(address, out contact)) _contacts[address] = contact = new MailContact { Address = address };
            count(contact);
            date = date ?? string.Empty;
            // 名前は新しいメールのものを使う（無い名前で上書きしない）
            var name = MailClient.Line(box.Name ?? string.Empty);
            if (string.CompareOrdinal(date, contact.Last) >= 0)
            {
                contact.Last = date;
                if (name.Length > 0 && !string.Equals(name, address, StringComparison.OrdinalIgnoreCase)) contact.Name = name;
            }
            else if (contact.Name.Length == 0 && name.Length > 0 && !string.Equals(name, address, StringComparison.OrdinalIgnoreCase))
            {
                contact.Name = name;
            }
        }

        /// <summary>アドレスの並び（MailClient.AddressText の形・欄に打った形）を読む。読めなければ空。</summary>
        public static List<MailboxAddress> Parse(string text)
        {
            var list = new List<MailboxAddress>();
            if (string.IsNullOrWhiteSpace(text)) return list;
            InternetAddressList parsed;
            if (!InternetAddressList.TryParse(text, out parsed)) return list;
            list.AddRange(parsed.Mailboxes);
            return list;
        }

        private static readonly Regex NoReplyPattern = new Regex(@"^(no[-_.]?reply|do[-_.]?not[-_.]?reply|mailer[-_.]?daemon|postmaster|bounces?)([-_.+].*)?$|noreply", RegexOptions.IgnoreCase);

        /// <summary>返事を受け付けないアドレスか（@ の前で見る）。</summary>
        public static bool NoReply(string address)
        {
            var at = (address ?? string.Empty).IndexOf('@');
            var local = at < 0 ? address ?? string.Empty : address.Substring(0, at);
            return NoReplyPattern.IsMatch(local);
        }

        /// <summary>
        /// 打った字に合う候補（多くて max 人）。名前・アドレスの語（空白・「.」「_」「-」「+」「@」で区切る）の頭が合えば出し、
        /// 打った字に英数字でない字（漢字・かなど）があれば、名前の途中と合っても出す。大文字と小文字は区別しない。
        /// except は、もう欄に入っているアドレス（出さない）。
        /// </summary>
        public List<MailContact> Find(string typed, IEnumerable<string> except, int max = 8)
        {
            var query = Fold(typed);
            if (query.Length == 0) return new List<MailContact>();
            var skip = new HashSet<string>(except ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var wide = query.Any(c => c > 0x7F);
            return _contacts.Values
                .Where(contact => !skip.Contains(contact.Address))
                .Where(contact => contact.Tier < 2 || !NoReply(contact.Address))
                .Where(contact => Matches(contact, query, wide))
                .OrderBy(contact => contact.Tier)
                .ThenByDescending(contact => contact.Tier <= 0 ? contact.Sent : contact.Tier == 1 ? contact.Replied : contact.Received)
                .ThenByDescending(contact => contact.Last, StringComparer.Ordinal)
                .ThenBy(contact => contact.Address, StringComparer.OrdinalIgnoreCase)
                .Take(max)
                .ToList();
        }

        private static readonly char[] Breaks = { ' ', '　', '.', '_', '-', '+', '@', '(', ')', '"', '\'', ',' };

        private static bool Matches(MailContact contact, string query, bool wide)
        {
            var address = Fold(contact.Address);
            var name = Fold(contact.Name);
            if (address.StartsWith(query, StringComparison.Ordinal) || name.StartsWith(query, StringComparison.Ordinal)) return true;
            if (address.Split(Breaks, StringSplitOptions.RemoveEmptyEntries).Any(word => word.StartsWith(query, StringComparison.Ordinal))) return true;
            if (name.Split(Breaks, StringSplitOptions.RemoveEmptyEntries).Any(word => word.StartsWith(query, StringComparison.Ordinal))) return true;
            if (!wide) return false;
            // 漢字・かなの名前は区切りが無いことが多い（「山田太郎」を「太郎」で探す・「山田 太郎」を「山田太」で探す）
            return Compact(name).Contains(Compact(query));
        }

        /// <summary>比べる形（全角の英数字を半角に・小文字に）。</summary>
        private static string Fold(string text)
        {
            return (text ?? string.Empty).Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        }

        private static string Compact(string text)
        {
            return new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
        }

        /// <summary>
        /// 欄の字のうち、カーソルのある1つのアドレスの範囲（「,」「;」「、」で区切る。引用符の中と &lt;&gt; の中の区切りは数えない）。
        /// start は区切りの次、end は次の区切り（無ければ字の終わり）。
        /// </summary>
        public static void Segment(string text, int caret, out int start, out int end)
        {
            text = text ?? string.Empty;
            caret = Math.Max(0, Math.Min(caret, text.Length));
            start = 0;
            end = text.Length;
            var quoted = false;
            var angle = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"') quoted = !quoted;
                else if (!quoted && c == '<') angle = true;
                else if (!quoted && c == '>') angle = false;
                else if (!quoted && !angle && (c == ',' || c == ';' || c == '、'))
                {
                    if (i < caret) start = i + 1;
                    else
                    {
                        end = i;
                        break;
                    }
                }
            }
        }

        /// <summary>カーソルのあるアドレスを候補で置き換えた字と、置き換えたあとのカーソルの位置（「, 」のあと）。</summary>
        public static string Replace(string text, int caret, MailContact contact, out int newCaret)
        {
            text = text ?? string.Empty;
            int start, end;
            Segment(text, caret, out start, out end);
            var before = text.Substring(0, start).TrimEnd();
            var after = text.Substring(end);
            var inserted = (before.Length > 0 ? " " : string.Empty) + contact.Text + ", ";
            var head = text.Substring(0, start) + inserted;
            // 後ろに続くアドレスがあれば、その前の区切りを重ねない
            var rest = after.TrimStart(',', ';', '、', ' ');
            newCaret = head.Length;
            return head + rest;
        }

        /// <summary>欄に入っているアドレス（カーソルのある1つを除く）。</summary>
        public static List<string> Entered(string text, int caret)
        {
            int start, end;
            Segment(text, caret, out start, out end);
            var others = (text ?? string.Empty).Substring(0, start) + "," + (text ?? string.Empty).Substring(end);
            return Parse(others).Select(box => box.Address).ToList();
        }

        // ---------------------------------------------------------------
        // Tsuzuri から送った宛先の覚え（sent-addresses.json）
        // ---------------------------------------------------------------

        public sealed class SentRecord
        {
            public string MessageId { get; set; }
            public string Date { get; set; }
            public List<string> To { get; set; }
        }

        private static readonly object RecordLock = new object();

        private static List<SentRecord> LoadRecords(string store)
        {
            try
            {
                var path = Path.Combine(store, RecordName);
                if (!File.Exists(path)) return new List<SentRecord>();
                return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<List<SentRecord>>(File.ReadAllText(path, Encoding.UTF8)) ?? new List<SentRecord>();
            }
            catch (Exception)
            {
                return new List<SentRecord>();   // 壊れていても、候補が少し減るだけ
            }
        }

        /// <summary>送ったメールの宛先・CC・BCC（Record に渡す形）。</summary>
        public static List<string> Recipients(MimeMessage message)
        {
            return message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes)
                .Select(box => string.IsNullOrEmpty(box.Name) ? box.Address : box.ToString()).ToList();
        }

        /// <summary>送れたメールの宛先を覚える（裏のスレッドから呼んでよい）。書けなくても送ったことは変わらないので、黙って捨てる。</summary>
        public static void Record(string store, string messageId, List<string> recipients)
        {
            if (string.IsNullOrEmpty(store) || recipients == null || recipients.Count == 0) return;
            try
            {
                lock (RecordLock)
                {
                    var records = LoadRecords(store);
                    records.Add(new SentRecord
                    {
                        MessageId = messageId,
                        Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        To = recipients,
                    });
                    if (records.Count > RecordLimit) records = records.Skip(records.Count - RecordLimit).ToList();
                    Directory.CreateDirectory(store);
                    SafeFile.WriteAllText(Path.Combine(store, RecordName), new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(records), new UTF8Encoding(false));
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
