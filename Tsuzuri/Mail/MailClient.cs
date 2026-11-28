using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>サーバーのフォルダ1つ（一覧に出す分）。</summary>
    public sealed class MailFolderInfo
    {
        public string FullName;
        /// <summary>出す名前（特別なフォルダは「受信トレイ」「下書き」などに置き換える）。</summary>
        public string Name;
        /// <summary>木の深さ（一番上が 0。根を指定したら根の下が 0）。</summary>
        public int Depth;
        /// <summary>中にメールを置けるフォルダか（置けない入れ物だけのフォルダもある）。</summary>
        public bool Selectable;
        public int Unread;
        public int Count;
        /// <summary>特別なフォルダの役（"inbox"・"drafts"・"sent"・"junk"・"trash"。ほかは null）。</summary>
        public string Role;
    }

    /// <summary>アカウント1つの読んだ結果。</summary>
    public sealed class MailAccountState
    {
        public MailAccount Account;
        public List<MailFolderInfo> Folders = new List<MailFolderInfo>();
        /// <summary>読めなかったわけ（読めたら null）。</summary>
        public string Problem;
        /// <summary>パスワードではねられた（覚えているパスワードを消して、尋ね直す）。</summary>
        public bool AuthFailed;

        public string FolderOf(string role)
        {
            var folder = Folders.FirstOrDefault(item => item.Role == role && item.Selectable);
            return folder != null ? folder.FullName : null;
        }
    }

    /// <summary>探した1通（どのフォルダか付き）。</summary>
    public sealed class MailHit
    {
        public string Account;
        public string Folder;
        public string FolderName;
        public MailItem Item;
    }

    /// <summary>
    /// IMAP・SMTP でサーバーとやり取りする（2026-11-28。MailKit。SPEC 23章）。どの呼び出しも、つなぐ・ログイン・用事・切る、を1回でする（つなぎっぱなしにしない）。
    /// 一度に1つだけ（Gate）。呼ぶのは裏のスレッドから。手元の一覧（MailStore）も、ここでサーバーに合わせて直す。
    /// </summary>
    public static class MailClient
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        /// <summary>1回のやり取りを待つ上限（ミリ秒）。</summary>
        private const int Timeout = 30000;

        /// <summary>一度に読む一覧の数（大きなフォルダでも、1つの命令を大きくしすぎないように）。</summary>
        private const int Batch = 300;

        private const string LoginFailed = "ログインできませんでした（パスワードが違うか、サーバーが受け付けない）";

        private static ImapClient Connect(MailAccount account, string password)
        {
            var client = new ImapClient { Timeout = Timeout };
            try
            {
                client.Connect(account.Host, account.Port, Security(account.Security));
                client.Authenticate(account.User, password);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private static SecureSocketOptions Security(string security)
        {
            return security == "ssl" ? SecureSocketOptions.SslOnConnect
                   : security == "starttls" ? SecureSocketOptions.StartTls
                   : SecureSocketOptions.Auto;
        }

        private static void Close(ImapClient client)
        {
            try
            {
                if (client.IsConnected) client.Disconnect(true);
            }
            catch (Exception)
            {
            }
            client.Dispose();
        }

        /// <summary>つないで work をし、切る。はねられたら authFailed、ほかの失敗は problem（どちらも failed を返す）。</summary>
        private static T Session<T>(MailAccount account, string password, Func<ImapClient, T> work, T failed, out bool authFailed, out string problem)
        {
            authFailed = false;
            problem = null;
            Gate.Wait();
            ImapClient client = null;
            try
            {
                client = Connect(account, password);
                return work(client);
            }
            catch (AuthenticationException)
            {
                authFailed = true;
                problem = LoginFailed;
                return failed;
            }
            catch (Exception ex)
            {
                problem = ex.Message;
                return failed;
            }
            finally
            {
                if (client != null) Close(client);
                Gate.Release();
            }
        }

        // ---------------------------------------------------------------
        // フォルダの一覧と、手元の一覧を合わせる
        // ---------------------------------------------------------------

        /// <summary>
        /// アカウントごとにフォルダの一覧（未読の数つき）を読み、sync に入っているフォルダ（アカウントの名前 → フォルダの FullName）の手元の一覧を、サーバーに合わせる。
        /// パスワードが無いアカウントは読まない（Problem に書く）。
        /// </summary>
        public static List<MailAccountState> Refresh(List<MailAccount> accounts, string store, Func<MailAccount, string> password, Dictionary<string, HashSet<string>> sync)
        {
            var list = new List<MailAccountState>();
            foreach (var account in accounts)
            {
                var state = new MailAccountState { Account = account };
                list.Add(state);
                var secret = password(account);
                if (secret == null)
                {
                    state.Problem = "パスワードがまだありません";
                    continue;
                }
                bool authFailed;
                string problem;
                var folders = Session(account, secret, client =>
                {
                    var found = Folders(client, account);
                    HashSet<string> wanted;
                    if (sync != null && sync.TryGetValue(account.Name, out wanted))
                        foreach (var name in wanted)
                        {
                            var info = found.FirstOrDefault(item => item.FullName == name);
                            if (info == null || !info.Selectable) continue;
                            SyncFolder(client.GetFolder(name), MailStore.FolderPath(store, account, name));
                        }
                    return found;
                }, null, out authFailed, out problem);
                state.AuthFailed = authFailed;
                if (folders != null) state.Folders = folders;
                else state.Problem = authFailed ? problem : "つなげませんでした（" + problem + "）";
            }
            return list;
        }

        /// <summary>
        /// フォルダの一覧を木の順に（親のすぐ下に子。兄弟は 受信トレイ・下書き・送信済み・迷惑メール・ごみ箱・ほかは名前の順）。
        /// 根を指定していれば、根の下のフォルダだけを、根の下を一番上の段にして出す（受信トレイは必ず出す）。
        /// </summary>
        private static List<MailFolderInfo> Folders(ImapClient client, MailAccount account)
        {
            var space = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', string.Empty);
            var folders = client.GetFolders(space, false).ToList();
            var inbox = client.Inbox;
            if (inbox != null && !folders.Any(folder => folder.FullName == inbox.FullName)) folders.Insert(0, inbox);
            var inboxName = inbox != null ? inbox.FullName : "INBOX";
            var root = account.Root ?? string.Empty;
            Func<IMailFolder, string> parentOf = folder =>
            {
                if (folder.FullName == inboxName || folder.DirectorySeparator == '\0') return string.Empty;
                var cut = folder.FullName.LastIndexOf(folder.DirectorySeparator);
                var parent = cut < 0 ? string.Empty : folder.FullName.Substring(0, cut);
                return root.Length > 0 && string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) ? string.Empty : parent;
            };
            if (root.Length > 0)
                folders = folders.Where(folder => folder.FullName == inboxName
                                                  || (folder.DirectorySeparator != '\0' && folder.FullName.StartsWith(root + folder.DirectorySeparator, StringComparison.OrdinalIgnoreCase))).ToList();

            var infos = new Dictionary<IMailFolder, MailFolderInfo>();
            foreach (var folder in folders)
            {
                var selectable = (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0;
                var role = folder.FullName == inboxName ? "inbox" : RoleOf(folder, account);
                var info = new MailFolderInfo
                {
                    FullName = folder.FullName,
                    Name = RoleName(role) ?? folder.Name,
                    Selectable = selectable,
                    Role = role,
                };
                if (selectable)
                {
                    try
                    {
                        folder.Status(StatusItems.Unread | StatusItems.Count);
                        info.Unread = folder.Unread;
                        info.Count = folder.Count;
                    }
                    catch (Exception ex) when (!(ex is IOException))
                    {
                        // 数を読めないフォルダ（権限など）。数は出さない
                    }
                }
                infos[folder] = info;
            }
            // 同じ役のフォルダが2つあれば、初めのほうだけを特別に扱う
            foreach (var group in infos.Values.Where(item => item.Role != null && item.Role != "inbox").GroupBy(item => item.Role))
                foreach (var extra in group.Skip(1))
                {
                    extra.Role = null;
                    extra.Name = folders.First(folder => folder.FullName == extra.FullName).Name;
                }

            var children = folders.GroupBy(parentOf).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
            var listed = new HashSet<string>(folders.Select(folder => folder.FullName), StringComparer.Ordinal);
            // 親が一覧に無いフォルダは、一番上に出す
            foreach (var folder in folders)
            {
                var parent = parentOf(folder);
                if (parent.Length > 0 && !listed.Contains(parent))
                {
                    children[parent].Remove(folder);
                    List<IMailFolder> top;
                    if (!children.TryGetValue(string.Empty, out top)) children[string.Empty] = top = new List<IMailFolder>();
                    top.Add(folder);
                }
            }
            var list = new List<MailFolderInfo>();
            Action<string, int> walk = null;
            walk = (parent, depth) =>
            {
                List<IMailFolder> kids;
                if (!children.TryGetValue(parent, out kids)) return;
                foreach (var folder in kids.OrderBy(item => RoleOrder(infos[item].Role)).ThenBy(item => infos[item].Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var info = infos[folder];
                    info.Depth = depth;
                    list.Add(info);
                    if (list.Count > 2000) return;
                    walk(folder.FullName, depth + 1);
                }
            };
            walk(string.Empty, 0);
            return list;
        }

        /// <summary>特別なフォルダの役。mail.json の名前・サーバーの印（SPECIAL-USE）・よくある名前の順で見る。</summary>
        private static string RoleOf(IMailFolder folder, MailAccount account)
        {
            Func<string, bool> named = name => !string.IsNullOrEmpty(name) && string.Equals(folder.FullName, name, StringComparison.OrdinalIgnoreCase);
            if (named(account.Drafts)) return "drafts";
            if (named(account.Sent)) return "sent";
            if (named(account.Trash)) return "trash";
            if (named(account.Junk)) return "junk";
            var attributes = folder.Attributes;
            if ((attributes & FolderAttributes.Drafts) != 0) return "drafts";
            if ((attributes & FolderAttributes.Sent) != 0) return "sent";
            if ((attributes & FolderAttributes.Trash) != 0) return "trash";
            if ((attributes & FolderAttributes.Junk) != 0) return "junk";
            var lower = (folder.Name ?? string.Empty).Trim().ToLowerInvariant();
            if (lower == "drafts" || lower == "draft" || lower == "下書き") return "drafts";
            if (lower == "sent" || lower == "sent items" || lower == "sent messages" || lower == "sent mail" || lower == "送信済み" || lower == "送信済みアイテム" || lower == "送信済みメール") return "sent";
            if (lower == "trash" || lower == "deleted items" || lower == "deleted messages" || lower == "ごみ箱" || lower == "ゴミ箱" || lower == "削除済みアイテム") return "trash";
            if (lower == "junk" || lower == "spam" || lower == "junk e-mail" || lower == "junk email" || lower == "迷惑メール") return "junk";
            return null;
        }

        private static string RoleName(string role)
        {
            switch (role)
            {
                case "inbox": return "受信トレイ";
                case "drafts": return "下書き";
                case "sent": return "送信済み";
                case "junk": return "迷惑メール";
                case "trash": return "ごみ箱";
                default: return null;
            }
        }

        private static int RoleOrder(string role)
        {
            switch (role)
            {
                case "inbox": return 0;
                case "drafts": return 1;
                case "sent": return 2;
                case "junk": return 3;
                case "trash": return 4;
                default: return 5;
            }
        }

        /// <summary>
        /// 手元の一覧をサーバーに合わせる: 番号の振り直し（UIDVALIDITY）なら作り直し、消えたメールを消し、増えたメールの見出しを読み、既読などの印を合わせる。
        /// </summary>
        private static void SyncFolder(IMailFolder folder, string dir)
        {
            folder.Open(FolderAccess.ReadOnly);
            try
            {
                var index = MailStore.Load(dir);
                if (index.UidValidity != folder.UidValidity)
                {
                    MailStore.Clear(dir);
                    index = new MailFolderIndex { UidValidity = folder.UidValidity, Messages = new List<MailItem>() };
                }
                var uids = folder.Search(SearchQuery.All);
                var live = new HashSet<uint>(uids.Select(uid => uid.Id));
                foreach (var gone in index.Messages.Where(item => !live.Contains(item.Uid)).ToList())
                {
                    MailStore.DeleteFiles(dir, gone.Uid);
                    index.Messages.Remove(gone);
                }
                var known = index.Messages.ToDictionary(item => item.Uid);
                var added = uids.Where(uid => !known.ContainsKey(uid.Id)).ToList();
                for (var i = 0; i < added.Count; i += Batch)
                {
                    var part = added.Skip(i).Take(Batch).ToList();
                    foreach (var summary in folder.Fetch(part, new FetchRequest(SummaryItems)))
                        index.Messages.Add(ItemOf(summary));
                }
                // 前から知っているメールは、印（既読・返信済み・旗）だけ合わせる
                var old = uids.Where(uid => known.ContainsKey(uid.Id)).ToList();
                for (var i = 0; i < old.Count; i += Batch * 4)
                {
                    var part = old.Skip(i).Take(Batch * 4).ToList();
                    foreach (var summary in folder.Fetch(part, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags)))
                    {
                        MailItem item;
                        if (summary.Flags.HasValue && known.TryGetValue(summary.UniqueId.Id, out item)) ApplyFlags(item, summary.Flags.Value);
                    }
                }
                Sort(index);
                MailStore.Save(dir, index);
            }
            finally
            {
                try
                {
                    folder.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        private const MessageSummaryItems SummaryItems = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure;

        private static void Sort(MailFolderIndex index)
        {
            index.Messages = index.Messages.OrderByDescending(item => item.Date, StringComparer.Ordinal).ThenByDescending(item => item.Uid).ToList();
        }

        private static void ApplyFlags(MailItem item, MessageFlags flags)
        {
            item.Seen = (flags & MessageFlags.Seen) != 0;
            item.Answered = (flags & MessageFlags.Answered) != 0;
            item.Flagged = (flags & MessageFlags.Flagged) != 0;
        }

        private static MailItem ItemOf(IMessageSummary summary)
        {
            var envelope = summary.Envelope;
            DateTimeOffset? when = envelope != null && envelope.Date.HasValue ? envelope.Date : summary.InternalDate;
            var item = new MailItem
            {
                Uid = summary.UniqueId.Id,
                Date = when.HasValue ? when.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty,
                From = envelope != null && envelope.From != null ? Line(AddressText(envelope.From)) : string.Empty,
                To = envelope != null && envelope.To != null ? Line(AddressText(envelope.To)) : string.Empty,
                Subject = envelope != null ? Line(envelope.Subject ?? string.Empty) : string.Empty,
                MessageId = envelope != null ? envelope.MessageId : null,
                Size = summary.Size.HasValue ? (long)summary.Size.Value : 0,
                Attached = summary.Attachments != null && summary.Attachments.Any(),
            };
            if (summary.Flags.HasValue) ApplyFlags(item, summary.Flags.Value);
            return item;
        }

        public static string AddressText(InternetAddressList list)
        {
            return string.Join(", ", list.Mailboxes.Select(box => string.IsNullOrEmpty(box.Name) ? box.Address : box.Name + " <" + box.Address + ">"));
        }

        /// <summary>改行・制御文字を空白にした1行。</summary>
        public static string Line(string text)
        {
            var builder = new StringBuilder(text.Length);
            foreach (var c in text) builder.Append(char.IsControl(c) ? ' ' : c);
            return builder.ToString().Trim();
        }

        /// <summary>手元の一覧を読み、直して書く（無いフォルダなら何もしない）。</summary>
        private static void Update(string store, MailAccount account, string folder, Action<MailFolderIndex> change)
        {
            var dir = MailStore.FolderPath(store, account, folder);
            if (!Directory.Exists(dir)) return;
            var index = MailStore.Load(dir);
            change(index);
            MailStore.Save(dir, index);
        }

        private static IList<UniqueId> Ids(IEnumerable<uint> uids)
        {
            return uids.Select(uid => new UniqueId(uid)).ToList();
        }

        // ---------------------------------------------------------------
        // 1通を読む
        // ---------------------------------------------------------------

        /// <summary>
        /// 1通を読む: 手元に .eml があればそれを、無ければサーバーから読んで .eml と .txt（見出しと本文の文字）を置く。
        /// markSeen で未読なら、サーバーでも既読にする（marked が true）。読めなければ null（problem にわけ）。
        /// </summary>
        public static MimeMessage Read(MailAccount account, string password, string store, string fullName, uint uid, bool markSeen, out bool marked, out bool authFailed, out string problem)
        {
            var dir = MailStore.FolderPath(store, account, fullName);
            var eml = MailStore.EmlPath(dir, uid);
            var index = MailStore.Load(dir);
            var item = index.Messages.FirstOrDefault(entry => entry.Uid == uid);
            MimeMessage message = null;
            if (File.Exists(eml))
            {
                try
                {
                    message = MimeMessage.Load(eml);
                }
                catch (Exception)
                {
                    message = null;   // 壊れていれば読み直す
                }
            }
            var unread = markSeen && item != null && !item.Seen;
            var set = false;
            if (message == null || unread)
            {
                var local = message;
                message = Session(account, password, client =>
                {
                    var folder = client.GetFolder(fullName);
                    folder.Open(unread ? FolderAccess.ReadWrite : FolderAccess.ReadOnly);
                    var got = message ?? folder.GetMessage(new UniqueId(uid));
                    if (unread)
                    {
                        folder.AddFlags(new UniqueId(uid), MessageFlags.Seen, true);
                        set = true;
                    }
                    folder.Close();
                    return got;
                }, null, out authFailed, out problem);
                if (message == null && local != null)
                {
                    // 既読にできなかっただけなら、手元の分を出す（既読はサーバーに合わせたときに直る）
                    marked = false;
                    message = local;
                }
                else if (message == null)
                {
                    marked = false;
                    return null;
                }
                try
                {
                    Directory.CreateDirectory(dir);
                    if (!File.Exists(eml)) message.WriteTo(eml);
                }
                catch (Exception)
                {
                }
            }
            else
            {
                authFailed = false;
                problem = null;
            }
            marked = set;
            if (set)
            {
                item.Seen = true;
                MailStore.Save(dir, index);
            }
            try
            {
                File.WriteAllText(MailStore.TextPath(dir, uid), Describe(message), new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 文字の版を置けなくても、画面には出す
            }
            return message;
        }

        /// <summary>見出し（差出人・宛先・日時・件名・添付）と本文の文字。HTML だけのメールは、タグを除いた文字にする。</summary>
        public static string Describe(MimeMessage message)
        {
            var builder = new StringBuilder();
            builder.Append("差出人: ").Append(AddressText(message.From)).Append('\n');
            if (message.To.Count > 0) builder.Append("宛先: ").Append(AddressText(message.To)).Append('\n');
            if (message.Cc.Count > 0) builder.Append("CC: ").Append(AddressText(message.Cc)).Append('\n');
            if (message.Date != DateTimeOffset.MinValue) builder.Append("日時: ").Append(message.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append('\n');
            builder.Append("件名: ").Append(Line(message.Subject ?? string.Empty)).Append('\n');
            var attached = AttachmentNames(message);
            if (attached.Count > 0) builder.Append("添付: ").Append(string.Join("、", attached)).Append('\n');
            builder.Append('\n');
            builder.Append(BodyText(message));
            return builder.ToString();
        }

        /// <summary>本文の文字（テキストの部分。無ければ HTML からタグを除いた文字）。</summary>
        public static string BodyText(MimeMessage message)
        {
            var body = message.TextBody;
            if (string.IsNullOrWhiteSpace(body) && message.HtmlBody != null) body = HtmlToText(message.HtmlBody);
            return (body ?? string.Empty).Replace("\r\n", "\n").TrimEnd();
        }

        /// <summary>添付の部品（名前の無いものは「添付」）。</summary>
        public static List<MimeEntity> Attachments(MimeMessage message)
        {
            return message.Attachments.ToList();
        }

        public static string AttachmentName(MimeEntity part, int index)
        {
            var name = part is MimePart ? ((MimePart)part).FileName : part is MessagePart ? "転送されたメール.eml" : null;
            if (string.IsNullOrEmpty(name)) name = part.ContentType.Name;
            return string.IsNullOrEmpty(name) ? "添付" + (index + 1) : name;
        }

        public static List<string> AttachmentNames(MimeMessage message)
        {
            return Attachments(message).Select((part, index) => AttachmentName(part, index)).ToList();
        }

        /// <summary>添付を1つファイルに書く。</summary>
        public static void SaveAttachment(MimeEntity part, string path)
        {
            using (var stream = File.Create(path))
            {
                var mime = part as MimePart;
                if (mime != null) mime.Content.DecodeTo(stream);
                else if (part is MessagePart) ((MessagePart)part).Message.WriteTo(stream);
                else part.WriteTo(stream);
            }
        }

        private static string HtmlToText(string html)
        {
            var text = Regex.Replace(html, @"<(script|style|head)[^>]*>.*?</\1>", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<br\s*/?>|</p>|</div>|</tr>|</li>|</h[1-6]>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<[^>]+>", string.Empty);
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"[ \t ]+", " ");
            text = Regex.Replace(text, @"\n[ \t]+", "\n");
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            return text.Trim();
        }

        // ---------------------------------------------------------------
        // 印・移す・消す
        // ---------------------------------------------------------------

        /// <summary>既読・未読にする（サーバーと手元の一覧）。</summary>
        public static bool SetSeen(MailAccount account, string password, string store, string fullName, List<uint> uids, bool seen, out bool authFailed, out string problem)
        {
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                if (seen) folder.AddFlags(Ids(uids), MessageFlags.Seen, true);
                else folder.RemoveFlags(Ids(uids), MessageFlags.Seen, true);
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Update(store, account, fullName, index => { foreach (var item in index.Messages.Where(entry => uids.Contains(entry.Uid))) item.Seen = seen; });
            return done;
        }

        /// <summary>旗を付ける・外す（サーバーと手元の一覧）。</summary>
        public static bool SetFlagged(MailAccount account, string password, string store, string fullName, List<uint> uids, bool flagged, out bool authFailed, out string problem)
        {
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                if (flagged) folder.AddFlags(Ids(uids), MessageFlags.Flagged, true);
                else folder.RemoveFlags(Ids(uids), MessageFlags.Flagged, true);
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Update(store, account, fullName, index => { foreach (var item in index.Messages.Where(entry => uids.Contains(entry.Uid))) item.Flagged = flagged; });
            return done;
        }

        /// <summary>フォルダの未読を全部既読にする（サーバーで）。既読にした数（できなければ -1。problem にわけ）。</summary>
        public static int MarkAllSeen(MailAccount account, string password, string store, string fullName, out bool authFailed, out string problem)
        {
            var count = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                var unseen = folder.Search(SearchQuery.NotSeen);
                if (unseen.Count > 0) folder.AddFlags(unseen, MessageFlags.Seen, true);
                folder.Close();
                return unseen.Count;
            }, -1, out authFailed, out problem);
            if (count >= 0) Update(store, account, fullName, index => { foreach (var item in index.Messages) item.Seen = true; });
            return count;
        }

        /// <summary>別のフォルダへ移す（サーバーで。手元は元のフォルダから消し、移した先は次に合わせるときに読む）。</summary>
        public static bool Move(MailAccount account, string password, string store, string fullName, List<uint> uids, string target, out bool authFailed, out string problem)
        {
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                folder.MoveTo(Ids(uids), client.GetFolder(target));
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Forget(store, account, fullName, uids);
            return done;
        }

        /// <summary>完全に消す（\Deleted を付けて消し去る。ごみ箱の中・ごみ箱が無いとき）。</summary>
        public static bool Expunge(MailAccount account, string password, string store, string fullName, List<uint> uids, out bool authFailed, out string problem)
        {
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                var ids = Ids(uids);
                folder.AddFlags(ids, MessageFlags.Deleted, true);
                if (client.Capabilities.HasFlag(ImapCapabilities.UidPlus)) folder.Expunge(ids);
                else folder.Expunge();
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Forget(store, account, fullName, uids);
            return done;
        }

        private static void Forget(string store, MailAccount account, string fullName, List<uint> uids)
        {
            var dir = MailStore.FolderPath(store, account, fullName);
            foreach (var uid in uids) MailStore.DeleteFiles(dir, uid);
            Update(store, account, fullName, index => index.Messages.RemoveAll(item => uids.Contains(item.Uid)));
        }

        /// <summary>返信したメールに「返信済み」の印を付ける（できなくても送ったことは変わらないので、失敗は黙る）。</summary>
        public static void MarkAnswered(MailAccount account, string password, string store, string fullName, uint uid)
        {
            bool authFailed;
            string problem;
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                folder.AddFlags(new UniqueId(uid), MessageFlags.Answered, true);
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Update(store, account, fullName, index => { foreach (var item in index.Messages.Where(entry => entry.Uid == uid)) item.Answered = true; });
        }

        // ---------------------------------------------------------------
        // 探す
        // ---------------------------------------------------------------

        /// <summary>
        /// 件名・差出人・宛先・本文に text を含むメールを、folders のフォルダで探す（サーバーの SEARCH。新しい順に、フォルダごとに 200 通まで）。
        /// </summary>
        public static List<MailHit> Search(MailAccount account, string password, List<MailFolderInfo> folders, string text, out bool authFailed, out string problem)
        {
            return Session(account, password, client =>
            {
                var hits = new List<MailHit>();
                var query = SearchQuery.SubjectContains(text).Or(SearchQuery.FromContains(text)).Or(SearchQuery.ToContains(text)).Or(SearchQuery.BodyContains(text));
                foreach (var info in folders.Where(item => item.Selectable))
                {
                    try
                    {
                        var folder = client.GetFolder(info.FullName);
                        folder.Open(FolderAccess.ReadOnly);
                        var found = folder.Search(query).OrderByDescending(uid => uid.Id).Take(200).ToList();
                        if (found.Count > 0)
                            foreach (var summary in folder.Fetch(found, new FetchRequest(SummaryItems)))
                                hits.Add(new MailHit { Account = account.Name, Folder = info.FullName, FolderName = info.Name, Item = ItemOf(summary) });
                        folder.Close();
                    }
                    catch (Exception ex) when (!(ex is IOException) && !(ex is AuthenticationException))
                    {
                        // 探せないフォルダ（権限・文字の扱いなど）は飛ばす
                    }
                }
                return hits.OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
            }, null, out authFailed, out problem);
        }

        // ---------------------------------------------------------------
        // 送る・下書き
        // ---------------------------------------------------------------

        /// <summary>
        /// SMTP で送り、送信済みに入れる（account.SaveSent で、送信済みのフォルダがあれば）。送れなければ false（problem にわけ）。
        /// 送れたが送信済みに入れられなかったときは true で、problem にそのことを書く。
        /// </summary>
        public static bool Send(MailAccount account, string password, MimeMessage message, string sentFolder, out bool authFailed, out string problem)
        {
            authFailed = false;
            problem = null;
            Gate.Wait();
            try
            {
                using (var smtp = new SmtpClient { Timeout = Timeout * 2 })
                {
                    smtp.Connect(account.SmtpHost, account.SmtpPort, Security(account.SmtpSecurity));
                    smtp.Authenticate(account.User, password);
                    smtp.Send(message);
                    smtp.Disconnect(true);
                }
            }
            catch (AuthenticationException)
            {
                authFailed = true;
                problem = LoginFailed;
                return false;
            }
            catch (Exception ex)
            {
                problem = ex.Message;
                return false;
            }
            finally
            {
                Gate.Release();
            }
            if (account.SaveSent && !string.IsNullOrEmpty(sentFolder))
            {
                bool failedLogin;
                string why;
                if (!Append(account, password, sentFolder, message, MessageFlags.Seen, out failedLogin, out why))
                    problem = "送りましたが、送信済みに入れられませんでした（" + why + "）";
            }
            return true;
        }

        /// <summary>メールをフォルダに入れる（送信済み・下書き）。</summary>
        public static bool Append(MailAccount account, string password, string fullName, MimeMessage message, MessageFlags flags, out bool authFailed, out string problem)
        {
            return Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Append(new AppendRequest(message, flags));
                return true;
            }, false, out authFailed, out problem);
        }
    }
}
