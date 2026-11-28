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
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>サーバーのフォルダ1つ（一覧に出す分）。</summary>
    public sealed class MailFolderInfo
    {
        public string FullName;
        public string Name;
        /// <summary>木の深さ（一番上が 0）。</summary>
        public int Depth;
        /// <summary>中にメールを置けるフォルダか（置けない入れ物だけのフォルダもある）。</summary>
        public bool Selectable;
        public int Unread;
        public int Count;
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
    }

    /// <summary>
    /// IMAP でサーバーとやり取りする（2026-11-28。MailKit。SPEC 23章）。どの呼び出しも、つなぐ・ログイン・用事・切る、を1回でする（つなぎっぱなしにしない）。
    /// 一度に1つだけ（Gate）。呼ぶのは裏のスレッドから。
    /// </summary>
    public static class MailClient
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        /// <summary>1回のやり取りを待つ上限（ミリ秒）。</summary>
        private const int Timeout = 30000;

        /// <summary>一度に読む一覧の数（大きなフォルダでも、1つの命令を大きくしすぎないように）。</summary>
        private const int Batch = 300;

        private static ImapClient Connect(MailAccount account, string password)
        {
            var client = new ImapClient { Timeout = Timeout };
            try
            {
                var security = account.Security == "ssl" ? SecureSocketOptions.SslOnConnect
                               : account.Security == "starttls" ? SecureSocketOptions.StartTls
                               : SecureSocketOptions.Auto;
                client.Connect(account.Host, account.Port, security);
                client.Authenticate(account.User, password);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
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

        /// <summary>
        /// アカウントごとにフォルダの一覧（未読の数つき）を読み、sync に入っているフォルダ（アカウントの名前 → フォルダの FullName）の手元の一覧を、サーバーに合わせる。
        /// パスワードが無いアカウントは読まない（Problem に書く）。
        /// </summary>
        public static List<MailAccountState> Refresh(List<MailAccount> accounts, string store, Func<MailAccount, string> password, Dictionary<string, HashSet<string>> sync)
        {
            Gate.Wait();
            try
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
                    ImapClient client = null;
                    try
                    {
                        client = Connect(account, secret);
                        state.Folders = Folders(client);
                        HashSet<string> wanted;
                        if (sync != null && sync.TryGetValue(account.Name, out wanted))
                            foreach (var name in wanted)
                            {
                                var info = state.Folders.FirstOrDefault(item => item.FullName == name);
                                if (info == null || !info.Selectable) continue;
                                SyncFolder(client.GetFolder(name), MailStore.FolderPath(store, account, name));
                            }
                    }
                    catch (AuthenticationException)
                    {
                        state.AuthFailed = true;
                        state.Problem = "ログインできませんでした（パスワードが違うか、サーバーが受け付けない）";
                    }
                    catch (Exception ex)
                    {
                        state.Problem = "つなげませんでした（" + ex.Message + "）";
                    }
                    finally
                    {
                        if (client != null) Close(client);
                    }
                }
                return list;
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>フォルダの一覧。受信トレイを先に、そのあとは名前の順（子は親のすぐ下）。</summary>
        private static List<MailFolderInfo> Folders(ImapClient client)
        {
            var space = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', string.Empty);
            var folders = client.GetFolders(space, false).ToList();
            var inbox = client.Inbox;
            if (inbox != null && !folders.Any(folder => folder.FullName == inbox.FullName)) folders.Insert(0, inbox);
            var inboxName = inbox != null ? inbox.FullName : "INBOX";
            Func<IMailFolder, string> key = folder =>
                folder.FullName == inboxName ? "\u0000"
                : folder.FullName.StartsWith(inboxName + folder.DirectorySeparator, StringComparison.Ordinal) ? "\u0000" + folder.FullName.Substring(inboxName.Length)
                : folder.FullName;
            var list = new List<MailFolderInfo>();
            foreach (var folder in folders.OrderBy(key, StringComparer.OrdinalIgnoreCase))
            {
                var selectable = (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0;
                var info = new MailFolderInfo
                {
                    FullName = folder.FullName,
                    Name = folder.FullName == inboxName ? "受信トレイ" : folder.Name,
                    Depth = folder.DirectorySeparator == '\0' ? 0 : folder.FullName.Count(c => c == folder.DirectorySeparator),
                    Selectable = selectable,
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
                list.Add(info);
            }
            return list;
        }

        /// <summary>
        /// 手元の一覧をサーバーに合わせる: 番号の振り直し（UIDVALIDITY）なら作り直し、消えたメールを消し、増えたメールの見出しを読み、既読の印を合わせる。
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
                    foreach (var summary in folder.Fetch(part, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size)))
                        index.Messages.Add(ItemOf(summary));
                }
                // 前から知っているメールは、既読の印だけ合わせる
                var old = uids.Where(uid => known.ContainsKey(uid.Id)).ToList();
                for (var i = 0; i < old.Count; i += Batch * 4)
                {
                    var part = old.Skip(i).Take(Batch * 4).ToList();
                    foreach (var summary in folder.Fetch(part, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags)))
                    {
                        MailItem item;
                        if (summary.Flags.HasValue && known.TryGetValue(summary.UniqueId.Id, out item)) item.Seen = (summary.Flags.Value & MessageFlags.Seen) != 0;
                    }
                }
                index.Messages = index.Messages.OrderByDescending(item => item.Date, StringComparer.Ordinal).ThenByDescending(item => item.Uid).ToList();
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

        private static MailItem ItemOf(IMessageSummary summary)
        {
            var envelope = summary.Envelope;
            DateTimeOffset? when = envelope != null && envelope.Date.HasValue ? envelope.Date : summary.InternalDate;
            return new MailItem
            {
                Uid = summary.UniqueId.Id,
                Date = when.HasValue ? when.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty,
                From = envelope != null && envelope.From != null ? Line(AddressText(envelope.From)) : string.Empty,
                Subject = envelope != null ? Line(envelope.Subject ?? string.Empty) : string.Empty,
                Seen = summary.Flags.HasValue && (summary.Flags.Value & MessageFlags.Seen) != 0,
                MessageId = envelope != null ? envelope.MessageId : null,
                Size = summary.Size.HasValue ? (long)summary.Size.Value : 0,
            };
        }

        private static string AddressText(InternetAddressList list)
        {
            return string.Join(", ", list.Mailboxes.Select(box => string.IsNullOrEmpty(box.Name) ? box.Address : box.Name + " <" + box.Address + ">"));
        }

        /// <summary>改行・制御文字を空白にした1行。</summary>
        private static string Line(string text)
        {
            var builder = new StringBuilder(text.Length);
            foreach (var c in text) builder.Append(char.IsControl(c) ? ' ' : c);
            return builder.ToString().Trim();
        }

        /// <summary>
        /// 1通を読む: 手元に .eml があればそれを、無ければサーバーから読んで .eml と .txt（見出しと本文の文字）を置く。
        /// 未読なら、サーバーでも既読にする（marked が true）。読めなければ null（problem にわけ。authFailed はパスワードではねられた）。
        /// </summary>
        public static string Read(MailAccount account, string password, string store, string fullName, uint uid, out bool marked, out bool authFailed, out string problem)
        {
            marked = false;
            authFailed = false;
            problem = null;
            Gate.Wait();
            ImapClient client = null;
            try
            {
                var dir = MailStore.FolderPath(store, account, fullName);
                var index = MailStore.Load(dir);
                var item = index.Messages.FirstOrDefault(entry => entry.Uid == uid);
                MimeMessage message = null;
                var eml = MailStore.EmlPath(dir, uid);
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
                var unread = item != null && !item.Seen;
                if (message == null || unread)
                {
                    client = Connect(account, password);
                    var folder = client.GetFolder(fullName);
                    folder.Open(unread ? FolderAccess.ReadWrite : FolderAccess.ReadOnly);
                    if (message == null)
                    {
                        message = folder.GetMessage(new UniqueId(uid));
                        Directory.CreateDirectory(dir);
                        message.WriteTo(eml);
                    }
                    if (unread)
                    {
                        folder.AddFlags(new UniqueId(uid), MessageFlags.Seen, true);
                        marked = true;
                        item.Seen = true;
                        MailStore.Save(dir, index);
                    }
                    folder.Close();
                }
                var text = Describe(message);
                try
                {
                    File.WriteAllText(MailStore.TextPath(dir, uid), text, new UTF8Encoding(false));
                }
                catch (Exception)
                {
                    // 文字の版を置けなくても、画面には出す
                }
                return text;
            }
            catch (AuthenticationException)
            {
                authFailed = true;
                problem = "ログインできませんでした（パスワードが違うか、サーバーが受け付けない）";
                return null;
            }
            catch (Exception ex)
            {
                problem = ex.Message;
                return null;
            }
            finally
            {
                if (client != null) Close(client);
                Gate.Release();
            }
        }

        /// <summary>フォルダの未読を全部既読にする（サーバーで）。既読にした数（できなければ -1。problem にわけ）。</summary>
        public static int MarkAllSeen(MailAccount account, string password, string store, string fullName, out bool authFailed, out string problem)
        {
            authFailed = false;
            problem = null;
            Gate.Wait();
            ImapClient client = null;
            try
            {
                client = Connect(account, password);
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                var unseen = folder.Search(SearchQuery.NotSeen);
                if (unseen.Count > 0) folder.AddFlags(unseen, MessageFlags.Seen, true);
                folder.Close();
                var dir = MailStore.FolderPath(store, account, fullName);
                var index = MailStore.Load(dir);
                if (index.Messages.Any(item => !item.Seen))
                {
                    foreach (var item in index.Messages) item.Seen = true;
                    MailStore.Save(dir, index);
                }
                return unseen.Count;
            }
            catch (AuthenticationException)
            {
                authFailed = true;
                problem = "ログインできませんでした（パスワードが違うか、サーバーが受け付けない）";
                return -1;
            }
            catch (Exception ex)
            {
                problem = ex.Message;
                return -1;
            }
            finally
            {
                if (client != null) Close(client);
                Gate.Release();
            }
        }

        /// <summary>見出し（差出人・宛先・日時・件名・添付）と本文の文字。HTML だけのメールは、タグを除いた文字にする。</summary>
        private static string Describe(MimeMessage message)
        {
            var builder = new StringBuilder();
            builder.Append("差出人: ").Append(AddressText(message.From)).Append('\n');
            if (message.To.Count > 0) builder.Append("宛先: ").Append(AddressText(message.To)).Append('\n');
            if (message.Cc.Count > 0) builder.Append("CC: ").Append(AddressText(message.Cc)).Append('\n');
            if (message.Date != DateTimeOffset.MinValue) builder.Append("日時: ").Append(message.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append('\n');
            builder.Append("件名: ").Append(Line(message.Subject ?? string.Empty)).Append('\n');
            var attached = message.Attachments.Select(part => part is MimePart ? ((MimePart)part).FileName : part.ContentType.Name).Where(name => !string.IsNullOrEmpty(name)).ToList();
            if (attached.Count > 0) builder.Append("添付: ").Append(string.Join("、", attached)).Append('\n');
            builder.Append('\n');
            var body = message.TextBody;
            if (string.IsNullOrWhiteSpace(body) && message.HtmlBody != null) body = HtmlToText(message.HtmlBody);
            builder.Append((body ?? string.Empty).Replace("\r\n", "\n").TrimEnd());
            return builder.ToString();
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
    }
}
