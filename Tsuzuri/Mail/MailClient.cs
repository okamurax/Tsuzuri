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
        /// <summary>サーバーのフォルダの区切りの字（「/」「.」など。無ければ '\0'。2026-11-30。名前を変えたフォルダの中のフォルダを見分けるため）。</summary>
        public char Separator;
        public int Unread;
        public int Count;
        /// <summary>
        /// Unread・Count をサーバーで数えた順番（MailClient.Observe。大きいほど新しい）。同じフォルダの数が2か所から届いたら、新しく数えたほうを使う（MailCounts）。
        /// </summary>
        public long Observed;
        /// <summary>特別なフォルダの役（"inbox"・"drafts"・"sent"・"junk"・"trash"。ほかは null）。</summary>
        public string Role;
        /// <summary>サーバー上のフォルダの名前（区切りの後ろだけ。Name は役の名前に置き換えることがある）。</summary>
        public string ServerName;
        /// <summary>サーバーがフォルダに付けた役の印（SPECIAL-USE。「\Sent \Trash」の形。無ければ空）。</summary>
        public string Marks = string.Empty;
        /// <summary>役をどう選んだか（「設定」「サーバーの印」「よくある名前」。受信トレイは「受信トレイ」。役が無ければ null）。</summary>
        public string RoleSource;
    }

    /// <summary>アカウント1つの読んだ結果。</summary>
    public sealed class MailAccountState
    {
        public MailAccount Account;
        public List<MailFolderInfo> Folders = new List<MailFolderInfo>();
        /// <summary>読めなかったわけ（読めたら null）。</summary>
        public string Problem;
        /// <summary>パスワードではねられた（アカウントの見出しに「パスワードを入れる」を出す）。</summary>
        public bool AuthFailed;
        /// <summary>星（\Flagged）の付いたメール（ごみ箱と迷惑メールのほかの全部のフォルダから。一覧の一番上の「★ 星」の段に出す）。</summary>
        public List<MailHit> Starred = new List<MailHit>();
        /// <summary>下書きのフォルダのメール（削除の印の無いもの。新しい順に 200 通まで。読む欄の上の「下書き」の段に出す。2026-11-30）。</summary>
        public List<MailHit> Drafts = new List<MailHit>();
        /// <summary>下書きを読めなかったわけ（読めたら null。下書きの段に出す。2026-11-30）。</summary>
        public string DraftsProblem;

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
        /// <summary>探したときのフォルダの UIDVALIDITY（操作のときに比べる）。</summary>
        public uint UidValidity;
        public MailItem Item;
    }

    /// <summary>
    /// IMAP・SMTP でサーバーとやり取りする（2026-11-28。MailKit。SPEC 23章）。IMAP のつなぎはアカウントごとに1つを使い回す（Session。2026-11-30）。SMTP は送るたびにつなぐ。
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

        /// <summary>試験（tools/mail-check）だけが入れる、偽のサーバーへのつなぎ方（ふだんは null で、本当のサーバーへつなぐ）。</summary>
        internal static Func<ImapClient> TestImap;
        internal static Action<SmtpClient> TestSmtp;

        /// <summary>
        /// サーバーで数を数えた順番の番号（数えたときに1つ進める）。サーバーとのやり取りは Gate で1つずつなので、番号の大小は、サーバーで数えた前後と同じ。
        /// 未読の数は、足し引きせずに、新しく数えた数を使う（足し引きは、読み直しと既読にする処理の前後次第で、減りすぎたり減らなかったりした。2026-11-29 のレビュー）。
        /// </summary>
        private static long _observed;

        public static long Observe()
        {
            return Interlocked.Increment(ref _observed);
        }

        private static ImapClient Connect(MailAccount account, string password)
        {
            if (TestImap != null) return TestImap();
            for (var attempt = 0; ; attempt++)
            {
                var client = new ImapClient(new MailLog()) { Timeout = Timeout };
                try
                {
                    try
                    {
                        client.Connect(account.Host, account.Port, Security(account.Security, account.Port));
                    }
                    catch (Exception ex) when (attempt == 0 && (ex is System.Net.Sockets.SocketException || ex is TimeoutException || ex is IOException))
                    {
                        // つなぐ前の失敗（まだサーバーで何もしていない）だけ、少し待って1回だけつなぎ直す
                        client.Dispose();
                        Thread.Sleep(3000);
                        continue;
                    }
                    client.Authenticate(account.User, password);
                    return client;
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }
        }

        /// <summary>使い回しているつなぎ（アカウントの名前ごと）。触るのは Gate の中だけ。</summary>
        private sealed class Kept
        {
            public ImapClient Client;
            /// <summary>つないだ先・ユーザー・パスワード（替わったら使わない）。</summary>
            public string Signature;
            /// <summary>試験の偽のサーバーへのつなぎ方（替わったら使わない）。</summary>
            public object Source;
            public DateTime Used;
        }

        private static readonly Dictionary<string, Kept> KeptClients = new Dictionary<string, Kept>(StringComparer.Ordinal);

        /// <summary>使わずに置いたつなぎを、これより長く置いたら使わない（5 分ごとの読み直しの間は保つ。サーバーが切るのは多くが 30 分）。</summary>
        private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);

        private static string Signature(MailAccount account, string password)
        {
            return string.Join("\u0001", account.Host ?? string.Empty, account.Port.ToString(CultureInfo.InvariantCulture), account.Security ?? string.Empty, account.User ?? string.Empty, password ?? string.Empty);
        }

        /// <summary>
        /// 置いてあるつなぎを取り出す（まだつながっているかを NOOP で確かめる）。使えなければ切って、新しくつなぐ。Gate の中で呼ぶ。
        /// （2026-11-30。利用者の不具合: 操作のたびにつなぎ直していたので、続けて操作するとサーバーがつなぎを受け付けなくなり、ごみ箱へ移すのが失敗してメールが一覧に戻った）
        /// </summary>
        private static ImapClient Take(MailAccount account, string password)
        {
            var name = account.Name ?? string.Empty;
            Kept kept;
            if (KeptClients.TryGetValue(name, out kept))
            {
                KeptClients.Remove(name);
                if (kept.Signature == Signature(account, password) && ReferenceEquals(kept.Source, TestImap) && DateTime.UtcNow - kept.Used < KeepFor
                    && kept.Client.IsConnected && kept.Client.IsAuthenticated)
                {
                    try
                    {
                        kept.Client.NoOp();
                        return kept.Client;
                    }
                    catch (Exception)
                    {
                    }
                }
                Close(kept.Client);
            }
            return Connect(account, password);
        }

        /// <summary>用事の済んだつなぎを置いておく（次の用事で使う）。Gate の中で呼ぶ。</summary>
        private static void Keep(MailAccount account, string password, ImapClient client)
        {
            var name = account.Name ?? string.Empty;
            Kept old;
            if (KeptClients.TryGetValue(name, out old) && old.Client != client) Close(old.Client);
            KeptClients[name] = new Kept { Client = client, Signature = Signature(account, password), Source = TestImap, Used = DateTime.UtcNow };
        }

        /// <summary>置いてあるつなぎを全部切る（Tsuzuri を閉じるとき）。</summary>
        public static void CloseAll()
        {
            if (!Gate.Wait(2000)) return;
            try
            {
                foreach (var kept in KeptClients.Values) Close(kept.Client);
                KeptClients.Clear();
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>
        /// 暗号のやり方。"auto" は、993・465 なら初めから暗号、ほかは STARTTLS を必ず使う（使えなければつながない）。
        /// MailKit の Auto は、STARTTLS が使えないと暗号なしで進み、パスワードが平文で流れうる（2026-11-28 のレビュー）。
        /// </summary>
        private static SecureSocketOptions Security(string security, int port)
        {
            if (security == "ssl") return SecureSocketOptions.SslOnConnect;
            if (security == "starttls") return SecureSocketOptions.StartTls;
            return port == 993 || port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        }

        private const string Stale = "サーバーでメールの番号が振り直されました。何もしていません。フォルダを押して読み直してから、もう一度してください";

        /// <summary>開いたフォルダの UIDVALIDITY が、一覧を作ったときと同じか確かめる（違えば、同じ番号が別のメールを指すので止める。0 は確かめない）。</summary>
        private static void Same(IMailFolder folder, uint validity)
        {
            if (validity != 0 && folder.UidValidity != validity) throw new InvalidOperationException(Stale);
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

        /// <summary>つないで（置いてあるつなぎを使い回して）work をする。はねられたら authFailed、ほかの失敗は problem（どちらも failed を返す）。</summary>
        private static T Session<T>(MailAccount account, string password, Func<ImapClient, T> work, T failed, out bool authFailed, out string problem)
        {
            authFailed = false;
            problem = null;
            // PST のアカウントはサーバーにつながない（見るだけ。読むものは呼ぶ前に PstMail へ分けてある。ここに来るのは書く頼みだけ。2026-12-10）
            if (account.IsPst)
            {
                problem = PstMail.ReadOnly;
                return failed;
            }
            Gate.Wait();
            ImapClient client = null;
            try
            {
                client = Take(account, password);
                var result = work(client);
                // 用事が済んだつなぎは置いておく（途中で失敗したつなぎは、どこまで進んだか分からないので使わずに切る）
                Keep(account, password, client);
                client = null;
                return result;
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
                if (account.IsPst)
                {
                    list.Add(PstMail.Refresh(account, store, sync));
                    continue;
                }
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
                var starred = new List<MailHit>();
                var drafts = new List<MailHit>();
                string draftsProblem = null;
                var folders = Session(account, secret, client =>
                {
                    var found = Folders(client, account);
                    starred.AddRange(Starred(client, account, found));
                    drafts.AddRange(Drafts(client, account, found, out draftsProblem));
                    HashSet<string> wanted = null;
                    if (sync != null && sync.TryGetValue(account.Name, out wanted))
                        foreach (var name in wanted)
                        {
                            var info = found.FirstOrDefault(item => item.FullName == name);
                            if (info == null || !info.Selectable) continue;
                            SyncFolder(client.GetFolder(name), MailStore.FolderPath(store, account, name));
                        }
                    // 送信済みは、開いていなくても見出しを手元に持つ（2026-12-01。宛先の候補に、送ったことのある相手を出すため。MailAddresses）。
                    // 初めは全部の見出しを読み、あとは増えた分だけ。断られても（ほかの読み直しは済んでいる）候補が減るだけなので、ほかを止めない
                    var sentFolder = found.FirstOrDefault(item => item.Role == "sent" && item.Selectable);
                    if (sentFolder != null && (wanted == null || !wanted.Contains(sentFolder.FullName)))
                    {
                        try
                        {
                            SyncFolder(client.GetFolder(sentFolder.FullName), MailStore.FolderPath(store, account, sentFolder.FullName));
                        }
                        catch (ImapCommandException)
                        {
                        }
                    }
                    return found;
                }, null, out authFailed, out problem);
                state.AuthFailed = authFailed;
                state.Starred = starred;
                state.Drafts = drafts;
                state.DraftsProblem = draftsProblem;
                if (folders != null) state.Folders = folders;
                else state.Problem = authFailed ? problem : "つなげませんでした（" + problem + "）";
            }
            return list;
        }

        /// <summary>
        /// 受信トレイの未読の数だけを数える（つまみ「メール」のバッジ。どの画面もメーラーを出していないときの裏の見回り。2026-12-01）。
        /// フォルダの一覧も手元の一覧も読まない（STATUS を1つ送るだけ）。数えられなければ -1（observed は数えた順番。MailClient.Observe）。
        /// </summary>
        public static int InboxUnread(MailAccount account, string password, out long observed, out bool authFailed, out string problem)
        {
            if (account.IsPst)
            {
                // PST は届かない（見回りの数に入れない）
                observed = 0;
                authFailed = false;
                problem = null;
                return -1;
            }
            long counted = 0;
            var unread = Session(account, password, client =>
            {
                var inbox = client.Inbox;
                if (inbox == null) return -1;
                inbox.Status(StatusItems.Unread);
                counted = Observe();
                return inbox.Unread;
            }, -1, out authFailed, out problem);
            observed = counted;
            return unread;
        }

        /// <summary>
        /// 受信トレイの未読の数と、新しく届いたメールを見る（2026-12-05。つまみのバッジの裏の見回りと、新しいメールの通知）。
        /// since は UIDVALIDITY を受けて「この番号から後を読む」を返す（0 なら読まない。MailArrivals.Since）。読むのは差出人・件名・印だけで、既読にはしない（EXAMINE）。
        /// </summary>
        public static MailInboxCheck InboxCheck(MailAccount account, string password, Func<uint, uint> since, out bool authFailed, out string problem)
        {
            if (account.IsPst)
            {
                authFailed = false;
                problem = null;
                return null;
            }
            return Session(account, password, client =>
            {
                var inbox = client.Inbox;
                if (inbox == null) return null;
                inbox.Status(StatusItems.Unread | StatusItems.UidNext | StatusItems.UidValidity);
                var check = new MailInboxCheck
                {
                    Observed = Observe(),
                    Unread = inbox.Unread,
                    Validity = inbox.UidValidity,
                    UidNext = inbox.UidNext.HasValue ? inbox.UidNext.Value.Id : 0,
                };
                var from = since != null ? since(check.Validity) : 0;
                if (from > 0 && check.UidNext > from)
                {
                    // 届いた分だけ（多くても終わりの 50 通）。* を使うと、届いていなくても最後の1通が返るので、終わりも決めて頼む
                    var first = Math.Max(from, check.UidNext > 50 ? check.UidNext - 50 : 1);
                    if (!inbox.IsOpen) inbox.Open(FolderAccess.ReadOnly);
                    var range = new UniqueIdRange(new UniqueId(check.Validity, first), new UniqueId(check.Validity, check.UidNext - 1));
                    foreach (var summary in inbox.Fetch(range, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags))
                    {
                        var item = ItemOf(summary);
                        check.Arrived.Add(new MailArrival { Uid = item.Uid, From = item.From, Subject = item.Subject, Seen = item.Seen });
                    }
                }
                return check;
            }, null, out authFailed, out problem);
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
            var all = folders.ToList();

            // 特別なフォルダの役は、役ごとに mail.json の名前 > サーバーの印 > よくある名前（一番上の段だけ）の順に、全部のフォルダから1つ選ぶ
            // （サーバーの返す順で先のものにすると、mail.json の指定が印に負け、「Archive/2019/Trash」のような深いフォルダもごみ箱になった。2026-11-28 のレビュー）
            var roles = new Dictionary<IMailFolder, string>();
            var sources = new Dictionary<IMailFolder, string>();
            foreach (var role in new[] { "drafts", "sent", "trash", "junk" })
            {
                IMailFolder best = null;
                var bestRank = int.MaxValue;
                // 役は根で絞る前の全部のフォルダから選ぶ（mail.json の名前が根の外でも当たるように）。名前で当てるのは一番上の段と、受信トレイ・根の直下だけ
                // （「INBOX.Trash」のように全部が受信トレイの下にあるサーバーで、根を書いていなくても見つかるように。2026-11-28 のレビュー）
                foreach (var folder in all)
                {
                    if (folder.FullName == inboxName || roles.ContainsKey(folder)) continue;
                    var parent = folder.DirectorySeparator == '\0' ? string.Empty : (folder.FullName.LastIndexOf(folder.DirectorySeparator) < 0 ? string.Empty : folder.FullName.Substring(0, folder.FullName.LastIndexOf(folder.DirectorySeparator)));
                    var top = parent.Length == 0 || string.Equals(parent, inboxName, StringComparison.OrdinalIgnoreCase) || (root.Length > 0 && string.Equals(parent, root, StringComparison.OrdinalIgnoreCase));
                    var rank = RoleRank(folder, account, role, top);
                    // 名前で当てたものは、一番上の段を、受信トレイ・根の直下より強くする（両方に同じ名前があるとき、利用者が作った INBOX/Trash をごみ箱にしないように）
                    if (rank == 3 && parent.Length > 0) rank = 4;
                    if (rank < bestRank)
                    {
                        best = folder;
                        bestRank = rank;
                    }
                }
                if (best == null) continue;
                roles[best] = role;
                sources[best] = bestRank <= 1 ? "設定" : bestRank == 2 ? "サーバーの印" : "よくある名前";
            }

            if (root.Length > 0)
                folders = folders.Where(folder => folder.FullName == inboxName || roles.ContainsKey(folder)
                                                  || (folder.DirectorySeparator != '\0' && folder.FullName.StartsWith(root + folder.DirectorySeparator, StringComparison.OrdinalIgnoreCase))).ToList();

            var infos = new Dictionary<IMailFolder, MailFolderInfo>();
            foreach (var folder in folders)
            {
                var selectable = (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0;
                string role;
                if (folder.FullName == inboxName) role = "inbox";
                else if (!roles.TryGetValue(folder, out role)) role = null;
                string source;
                var info = new MailFolderInfo
                {
                    Separator = folder.DirectorySeparator,
                    FullName = folder.FullName,
                    Name = RoleName(role) ?? folder.Name,
                    Selectable = selectable,
                    Role = role,
                    ServerName = folder.Name,
                    Marks = Marks(folder.Attributes),
                    RoleSource = role == "inbox" ? "受信トレイ" : sources.TryGetValue(folder, out source) ? source : null,
                };
                if (selectable)
                {
                    try
                    {
                        folder.Status(StatusItems.Unread | StatusItems.Count);
                        info.Unread = folder.Unread;
                        info.Count = folder.Count;
                        info.Observed = Observe();
                    }
                    catch (Exception ex) when (!(ex is IOException))
                    {
                        // 数を読めないフォルダ（権限など）。数は出さない
                    }
                }
                infos[folder] = info;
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

        /// <summary>星（\Flagged）の付いたメールを、ごみ箱と迷惑メールのほかのフォルダから集める（フォルダごとに新しい 200 通まで。探せないフォルダは飛ばす）。</summary>
        private static List<MailHit> Starred(ImapClient client, MailAccount account, List<MailFolderInfo> folders)
        {
            var hits = new List<MailHit>();
            foreach (var info in folders.Where(item => item.Selectable && item.Role != "trash" && item.Role != "junk" && item.Count != 0))
            {
                try
                {
                    var folder = client.GetFolder(info.FullName);
                    folder.Open(FolderAccess.ReadOnly);
                    var validity = folder.UidValidity;
                    var found = folder.Search(SearchQuery.Flagged.And(SearchQuery.NotDeleted)).OrderByDescending(uid => uid.Id).Take(200).ToList();
                    if (found.Count > 0) hits.AddRange(Hits(folder, account, info, validity, found));
                    folder.Close();
                }
                catch (Exception ex) when (!(ex is IOException) && !(ex is AuthenticationException))
                {
                }
            }
            return hits;
        }

        /// <summary>下書きのフォルダのメール（削除の印の無いもの）を、新しい順に 200 通まで（2026-11-30。読む欄の上の「下書き」の段）。下書きのフォルダが無い・読めなければ空。</summary>
        private static List<MailHit> Drafts(ImapClient client, MailAccount account, List<MailFolderInfo> folders, out string problem)
        {
            problem = null;
            var info = folders.FirstOrDefault(item => item.Role == "drafts" && item.Selectable);
            if (info == null)
            {
                problem = "下書きのフォルダが見つかりません";
                return new List<MailHit>();
            }
            if (info.Count == 0) return new List<MailHit>();
            try
            {
                var folder = client.GetFolder(info.FullName);
                folder.Open(FolderAccess.ReadOnly);
                var validity = folder.UidValidity;
                var found = folder.Search(SearchQuery.NotDeleted).OrderByDescending(uid => uid.Id).Take(200).ToList();
                var hits = found.Count > 0 ? Hits(folder, account, info, validity, found) : new List<MailHit>();
                // 本文の頭は、見出しとは別に読む（件名の無い下書き＝メモを見分けるため。サーバーに PREVIEW が無ければ、MailKit が本文の頭だけを読んで作る）。
                // 読めなくても、下書きは並べる（2026-11-30。利用者の不具合: 下書きがあるのに段に出なかった。本文の頭まで一緒に読んで、どこかで断られると全部を捨てていた）
                if (hits.Count > 0)
                {
                    try
                    {
                        var byUid = hits.ToDictionary(hit => hit.Item.Uid);
                        foreach (var summary in folder.Fetch(hits.Select(hit => hit.Item.Uid).OrderBy(uid => uid).Select(uid => new UniqueId(uid)).ToList(), new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure | MessageSummaryItems.PreviewText)))
                        {
                            MailHit hit;
                            if (summary.UniqueId.Id != 0 && byUid.TryGetValue(summary.UniqueId.Id, out hit) && summary.PreviewText != null) hit.Item.Preview = Line(summary.PreviewText).Trim();
                        }
                    }
                    catch (Exception ex) when (!(ex is IOException) && !(ex is AuthenticationException))
                    {
                        // 本文の頭は出さない（下書きは並べる）
                    }
                }
                folder.Close();
                return hits.OrderByDescending(hit => hit.Item.Uid).ToList();
            }
            catch (Exception ex) when (!(ex is IOException) && !(ex is AuthenticationException))
            {
                // 黙って空にしない（下書きがあるのに「ありません」と出て、わけが分からなかった。2026-11-30）
                problem = "下書き（" + info.FullName + "）を読めませんでした: " + ex.Message;
                return new List<MailHit>();
            }
        }

        /// <summary>
        /// 見つけたメールの見出しを読む。頼んだ UID で、見出しのそろったものだけを、1通1行で（サーバーが混ぜて返す、ほかのメールの印の知らせを行にしない。
        /// 中身の欠けた行が探した結果・星付きに混ざった。2026-11-28 のレビュー）。
        /// </summary>
        private static List<MailHit> Hits(IMailFolder folder, MailAccount account, MailFolderInfo info, uint validity, IList<UniqueId> found)
        {
            var asked = new HashSet<uint>(found.Select(uid => uid.Id));
            var seen = new HashSet<uint>();
            var hits = new List<MailHit>();
            // 小さい順に並べてから頼む（新しい順のまま頼むと「22:21」の逆順の範囲になり、Courier-IMAP はそれを空として扱って、一部しか返さなかった。2026-11-30。Ids と同じ）
            var ascending = found.Select(uid => uid.Id).Distinct().OrderBy(uid => uid).Select(uid => new UniqueId(uid)).ToList();
            foreach (var summary in folder.Fetch(ascending, new FetchRequest(SummaryItems)))
            {
                var id = summary.UniqueId.Id;
                if (id == 0 || !asked.Contains(id) || summary.Envelope == null || !seen.Add(id)) continue;
                hits.Add(Hit(account, info, validity, summary));
            }
            return hits;
        }

        private static MailHit Hit(MailAccount account, MailFolderInfo info, uint validity, IMessageSummary summary)
        {
            var item = ItemOf(summary);
            item.UidValidity = validity;
            return new MailHit { Account = account.Name, Folder = info.FullName, FolderName = info.Name, UidValidity = validity, Item = item };
        }

        /// <summary>
        /// フォルダがその役にどれだけ当たるか（小さいほど強い。0 = mail.json の名前、1 = サーバーの印（SPECIAL-USE）、2 = よくある名前（top のときだけ）。当たらなければ int.MaxValue）。
        /// </summary>
        private static int RoleRank(IMailFolder folder, MailAccount account, string role, bool top)
        {
            var configured = role == "drafts" ? account.Drafts : role == "sent" ? account.Sent : role == "trash" ? account.Trash : account.Junk;
            if (!string.IsNullOrEmpty(configured))
                return string.Equals(folder.FullName, configured, StringComparison.Ordinal) ? 0
                       : string.Equals(folder.FullName, configured, StringComparison.OrdinalIgnoreCase) ? 1 : int.MaxValue;
            var flag = role == "drafts" ? FolderAttributes.Drafts : role == "sent" ? FolderAttributes.Sent : role == "trash" ? FolderAttributes.Trash : FolderAttributes.Junk;
            if ((folder.Attributes & flag) != 0) return 2;
            if (!top) return int.MaxValue;
            var lower = (folder.Name ?? string.Empty).Trim().ToLowerInvariant();
            string[] names;
            switch (role)
            {
                case "drafts": names = new[] { "drafts", "draft", "下書き" }; break;
                case "sent": names = new[] { "sent", "sent items", "sent messages", "sent mail", "送信済み", "送信済みアイテム", "送信済みメール" }; break;
                case "trash": names = new[] { "trash", "deleted items", "deleted messages", "ごみ箱", "ゴミ箱", "削除済みアイテム" }; break;
                default: names = new[] { "junk", "spam", "junk e-mail", "junk email", "迷惑メール" }; break;
            }
            return names.Contains(lower) ? 3 : int.MaxValue;
        }

        /// <summary>サーバーが付けた役の印（SPECIAL-USE）を「\Sent \Trash」の形に（無ければ空）。</summary>
        public static string Marks(FolderAttributes attributes)
        {
            var marks = new List<string>();
            if ((attributes & FolderAttributes.Drafts) != 0) marks.Add("\\Drafts");
            if ((attributes & FolderAttributes.Sent) != 0) marks.Add("\\Sent");
            if ((attributes & FolderAttributes.Trash) != 0) marks.Add("\\Trash");
            if ((attributes & FolderAttributes.Junk) != 0) marks.Add("\\Junk");
            if ((attributes & FolderAttributes.Archive) != 0) marks.Add("\\Archive");
            if ((attributes & FolderAttributes.All) != 0) marks.Add("\\All");
            if ((attributes & FolderAttributes.Flagged) != 0) marks.Add("\\Flagged");
            return string.Join(" ", marks);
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
                // ほかのメーラーが削除の印（\Deleted）だけを付けて残したメールは出さない
                var uids = folder.Search(SearchQuery.NotDeleted);
                var live = new HashSet<uint>(uids.Select(uid => uid.Id));
                foreach (var gone in index.Messages.Where(item => !live.Contains(item.Uid)).ToList())
                {
                    MailStore.DeleteFiles(dir, index.UidValidity, gone.Uid);
                    index.Messages.Remove(gone);
                }
                var known = index.Messages.GroupBy(item => item.Uid).ToDictionary(group => group.Key, group => group.First());
                var added = uids.Where(uid => !known.ContainsKey(uid.Id)).ToList();
                // 前から知っているメール（印だけ合わせる）は、増えたメールを足す前に決める（足したメールの印は見出しと一緒に読んだので、読み直さない。2026-11-29 のレビュー）
                var old = uids.Where(uid => known.ContainsKey(uid.Id)).ToList();
                for (var i = 0; i < added.Count; i += Batch)
                {
                    var part = added.Skip(i).Take(Batch).ToList();
                    var asked = new HashSet<uint>(part.Select(uid => uid.Id));
                    foreach (var summary in folder.Fetch(part, new FetchRequest(SummaryItems)))
                    {
                        // 頼んだメールで、まだ無いものだけを足す（サーバーは、ほかで印の変わったメールの知らせを混ぜて返すことがある。2026-11-28 のレビュー）
                        if (summary.UniqueId.Id == 0 || !asked.Contains(summary.UniqueId.Id) || known.ContainsKey(summary.UniqueId.Id) || summary.Envelope == null) continue;
                        var item = ItemOf(summary);
                        index.Messages.Add(item);
                        known[item.Uid] = item;
                    }
                }
                // 前から知っているメールは、印（既読・返信済み・旗）だけ合わせる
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

        /// <summary>一覧に出す本文の頭の長さ（2026-12-04）。</summary>
        public const int PreviewLength = 200;

        /// <summary>
        /// 一覧に出す本文の頭を読む（2026-12-04。利用者の希望: Gmail のように件名の後ろに本文の頭も出す）。読めたものを手元の一覧（index.json）にも書き、次からはサーバーに聞かない。
        /// サーバーに PREVIEW が無ければ、MailKit が本文の頭だけを読む（BODY.PEEK[…]&lt;0.512&gt;）。本文が無い・読めないメールは空の文字にする（読み直し続けないように）。
        /// 番号が振り直されていれば（UIDVALIDITY が違う）何も書かない。読めなければ空の辞書と、わけ。
        /// </summary>
        /// <summary>
        /// 一覧に出すメールの差出人（PST の写しが無いうちの手元の一覧は、差出人を出す行の分だけ読む。<see cref="MailFolderIndex.Light"/>）。読めたものは手元の一覧にも書く。
        /// IMAP の一覧はいつも差出人があるので、空の辞書を返す。
        /// </summary>
        public static Dictionary<uint, string> Senders(MailAccount account, string store, string fullName, uint validity, List<uint> uids, out string problem)
        {
            problem = null;
            if (!account.IsPst) return new Dictionary<uint, string>();
            return PstMail.Senders(account, store, fullName, validity, uids, out problem);
        }

        public static Dictionary<uint, string> Previews(MailAccount account, string password, string store, string fullName, uint validity, List<uint> uids, out bool authFailed, out string problem)
        {
            if (account.IsPst)
            {
                authFailed = false;
                return PstMail.Previews(account, store, fullName, validity, uids, out problem);
            }
            var result = Session(account, password, client =>
            {
                var found = new Dictionary<uint, string>();
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadOnly);
                Same(folder, validity);
                var asked = new HashSet<uint>(uids);
                foreach (var summary in folder.Fetch(uids.OrderBy(uid => uid).Select(uid => new UniqueId(uid)).ToList(), new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure | MessageSummaryItems.PreviewText)))
                {
                    if (summary.UniqueId.Id == 0 || !asked.Contains(summary.UniqueId.Id)) continue;   // 頼んでいないメールの知らせは混ぜない
                    var text = Line(summary.PreviewText ?? string.Empty).Trim();
                    found[summary.UniqueId.Id] = text.Length > PreviewLength ? text.Substring(0, PreviewLength) : text;
                }
                return found;
            }, null, out authFailed, out problem);
            if (result == null) return new Dictionary<uint, string>();
            if (result.Count > 0)
            {
                try
                {
                    MailStore.Change(MailStore.FolderPath(store, account, fullName), index =>
                    {
                        if (index.UidValidity != validity) return;
                        foreach (var item in index.Messages)
                        {
                            string text;
                            if (result.TryGetValue(item.Uid, out text)) item.Preview = text;
                        }
                    });
                }
                catch (IOException)
                {
                    // 手元に書けなくても、今回は出す（次にまた読む）
                }
            }
            return result;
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
                Cc = envelope != null && envelope.Cc != null && envelope.Cc.Count > 0 ? Line(AddressText(envelope.Cc)) : null,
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
            // 名前は MimeKit の形で（「Doe, John」のような名前は引用符で囲む。あとで名前を取り出すときに途中で切らないように。2026-11-28 のレビュー）
            return string.Join(", ", list.Mailboxes.Select(box => string.IsNullOrEmpty(box.Name) ? box.Address : box.ToString()));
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
            // サーバーの操作は済んでいる。手元の写しを直せなくても（握られているなど）、次に合わせるときに直るので、失敗にはしない
            // （サーバーでは済んだのに「できなかった」と知らせないように。2026-11-28 の見直し）
            try
            {
                MailStore.Change(MailStore.FolderPath(store, account, folder), change);
            }
            catch (Exception)
            {
            }
        }

        private static IList<UniqueId> Ids(IEnumerable<uint> uids)
        {
            // 小さい順に、重なりなく（一覧の新しい順のまま渡すと「171:169」の逆順の範囲になり、Courier-IMAP はそれを空として扱って、移す・消すが「OK」のまま何もしなかった。
            // 2026-11-30。利用者のサーバーで、選んだメールの一部しか移らなかった）
            return uids.Distinct().OrderBy(uid => uid).Select(uid => new UniqueId(uid)).ToList();
        }

        // ---------------------------------------------------------------
        // 1通を読む
        // ---------------------------------------------------------------

        /// <summary>
        /// 1通を読む: 手元に .eml があればそれを、無ければサーバーから読んで .eml と .txt（見出しと本文の文字）を置く。
        /// markSeen（画面で未読のメールを開いた）なら、サーバーでも既読にする（marked が true）。読めなければ null（problem にわけ）。
        /// validity は一覧を作ったときの UIDVALIDITY（違えば、手元の .eml も使わず、サーバーからも読まない）。
        /// </summary>
        public static MimeMessage Read(MailAccount account, string password, string store, string fullName, uint uid, uint validity, bool markSeen, out bool marked, out bool authFailed, out string problem)
        {
            int unreadNow;
            long observed;
            return Read(account, password, store, fullName, uid, validity, markSeen, out marked, out unreadNow, out observed, out authFailed, out problem);
        }

        /// <summary>
        /// 1通を読む（上と同じ）。既読にしたときは、既読にした直後のそのフォルダの未読の数（unreadNow）と数えた順番（observed）も返す（既読にしなければ -1 と 0）。
        /// </summary>
        public static MimeMessage Read(MailAccount account, string password, string store, string fullName, uint uid, uint validity, bool markSeen, out bool marked, out int unreadNow, out long observed, out bool authFailed, out string problem)
        {
            if (account.IsPst)
            {
                // PST は既読にしない（ファイルに書かない）
                marked = false;
                unreadNow = -1;
                observed = 0;
                authFailed = false;
                return PstMail.Read(account, store, fullName, uid, validity, out problem);
            }
            var counted = -1;
            long when = 0;
            var dir = MailStore.FolderPath(store, account, fullName);
            // 写しは UIDVALIDITY ごとの下のフォルダに置く（番号が分からなければ写しは使わず、置かない）
            var eml = validity != 0 ? MailStore.EmlPath(dir, validity, uid) : null;
            MimeMessage message = null;
            if (eml != null && File.Exists(eml))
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
            var unread = markSeen;
            var set = false;
            if (message == null || unread)
            {
                var local = message;
                message = Session(account, password, client =>
                {
                    var folder = client.GetFolder(fullName);
                    folder.Open(unread ? FolderAccess.ReadWrite : FolderAccess.ReadOnly);
                    Same(folder, validity);
                    var got = message ?? folder.GetMessage(new UniqueId(uid));
                    if (unread)
                    {
                        folder.AddFlags(new UniqueId(uid), MessageFlags.Seen, true);
                        set = true;
                        // 既読にした直後に、そのフォルダの未読を数える（削除の印の付いたものは除く。一覧と同じ数え方）
                        counted = folder.Search(SearchQuery.NotSeen.And(SearchQuery.NotDeleted)).Count;
                        when = Observe();
                    }
                    folder.Close();
                    return got;
                }, null, out authFailed, out problem);
                if (message == null && local != null)
                {
                    // 既読にできなかっただけなら、手元の分を出す（既読はサーバーに合わせたときに直る）
                    marked = false;
                    unreadNow = -1;
                    observed = 0;
                    message = local;
                }
                else if (message == null)
                {
                    marked = false;
                    unreadNow = -1;
                    observed = 0;
                    return null;
                }
                try
                {
                    // サーバーで UIDVALIDITY を確かめて読んだメールを、その番号の下のフォルダに置く（一覧をまだ合わせていないフォルダでも。探した結果・星付きから開いたとき）
                    if (local == null && eml != null) SafeFile.Write(eml, stream => message.WriteTo(stream));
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
            unreadNow = set ? counted : -1;
            observed = set ? when : 0;
            if (set) MailStore.Change(dir, changed => { foreach (var entry in changed.Messages.Where(entry => entry.Uid == uid)) entry.Seen = true; });
            try
            {
                if (eml != null && File.Exists(eml)) SafeFile.WriteAllText(MailStore.TextPath(dir, validity, uid), Describe(message), new UTF8Encoding(false));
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

        /// <summary>添付を1つファイルに書く（一時ファイルから置き換える）。</summary>
        public static void SaveAttachment(MimeEntity part, string path)
        {
            SafeFile.Write(path, stream =>
            {
                var mime = part as MimePart;
                if (mime != null) mime.Content.DecodeTo(stream);
                else if (part is MessagePart) ((MessagePart)part).Message.WriteTo(stream);
                else part.WriteTo(stream);
            });
        }

        internal static string HtmlToText(string html)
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
        public static bool SetSeen(MailAccount account, string password, string store, string fullName, List<uint> uids, uint validity, bool seen, out bool authFailed, out string problem)
        {
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                Same(folder, validity);
                if (seen) folder.AddFlags(Ids(uids), MessageFlags.Seen, true);
                else folder.RemoveFlags(Ids(uids), MessageFlags.Seen, true);
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Update(store, account, fullName, index => { foreach (var item in index.Messages.Where(entry => uids.Contains(entry.Uid))) item.Seen = seen; });
            return done;
        }

        /// <summary>旗を付ける・外す（サーバーと手元の一覧）。</summary>
        public static bool SetFlagged(MailAccount account, string password, string store, string fullName, List<uint> uids, uint validity, bool flagged, out bool authFailed, out string problem)
        {
            if (account.IsPst)
            {
                // PST には書かず、Tsuzuri の手元に覚える（2026-12-10）
                authFailed = false;
                return PstMail.SetFlagged(account, store, fullName, uids, validity, flagged, out problem);
            }
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                Same(folder, validity);
                if (flagged) folder.AddFlags(Ids(uids), MessageFlags.Flagged, true);
                else folder.RemoveFlags(Ids(uids), MessageFlags.Flagged, true);
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Update(store, account, fullName, index => { foreach (var item in index.Messages.Where(entry => uids.Contains(entry.Uid))) item.Flagged = flagged; });
            return done;
        }

        /// <summary>フォルダの今のメールの UID と UIDVALIDITY（ごみ箱を空にする前に、何通を消すかを確かめるため）。読めなければ null。</summary>
        public static List<uint> ListUids(MailAccount account, string password, string fullName, out uint validity, out bool authFailed, out string problem)
        {
            uint found = 0;
            var uids = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadOnly);
                found = folder.UidValidity;
                var all = folder.Search(SearchQuery.All).Select(uid => uid.Id).ToList();
                folder.Close();
                return all;
            }, null, out authFailed, out problem);
            validity = found;
            return uids;
        }

        /// <summary>
        /// ごみ箱を空にする: 確かめたときに数えたメール（uids）だけを完全に消す（確かめたあとに入ったメールは消さない。番号が振り直されていれば何もしない。2026-11-28 のレビュー）。
        /// 消した数（できなければ -1）。
        /// </summary>
        public static int EmptyFolder(MailAccount account, string password, string store, string fullName, uint validity, List<uint> uids, out bool authFailed, out string problem)
        {
            var count = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                Same(folder, validity);
                var ids = Ids(uids);
                if (ids.Count > 0)
                {
                    folder.AddFlags(ids, MessageFlags.Deleted, true);
                    ExpungeOnly(client, folder, ids);
                }
                folder.Close();
                return ids.Count;
            }, -1, out authFailed, out problem);
            if (count >= 0) Forget(store, account, fullName, uids);
            return count;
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
        public static bool Move(MailAccount account, string password, string store, string fullName, List<uint> uids, uint validity, string target, out bool authFailed, out string problem)
        {
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                Same(folder, validity);
                var ids = Ids(uids);
                // 移す前の、元のフォルダの（削除の印の無い）通数と、そのうちの選んだメールの数（移したあとに、その分だけ減ったかを見る）
                // 選んだメールの数も、送る範囲に頼らず、フォルダ全部の一覧と手元で突き合わせる（範囲の読み方がサーバーで違っても数え違えない）
                var beforeLive = folder.Search(SearchQuery.NotDeleted);
                var before = beforeLive.Count;
                var present = beforeLive.Count(id => uids.Contains(id.Id));
                UniqueIdMap map;
                if ((client.Capabilities & ImapCapabilities.Move) != 0) map = folder.MoveTo(ids, client.GetFolder(target));
                else
                {
                    // MOVE の無いサーバー: 写してから削除の印を付け、消し去るのは UIDPLUS で選んだメールだけ（ExpungeOnly）。
                    // MailKit の MoveTo の代わりは、UIDPLUS も無いとフォルダ全部を EXPUNGE し、ほかのメーラーが印を付けたメールまで消した（2026-11-28 の2回目のレビュー）
                    map = folder.CopyTo(ids, client.GetFolder(target));
                    folder.AddFlags(ids, MessageFlags.Deleted, true);
                    ExpungeOnly(client, folder, ids);
                }
                Gone(client, folder, ids, "「" + target + "」へ移した", map);
                // 元の番号は無くなっても、新しい番号で元のフォルダに入り直していれば移っていない（移す先が、サーバーの上で元と同じ入れ物の別名のとき。
                // 2026-11-30。利用者のサーバーで、ごみ箱へ移したメールが知らせもなく元のフォルダに戻って見えた）
                var after = folder.Search(SearchQuery.NotDeleted).Count;
                if (present > 0 && after > before - present)
                    throw new InvalidOperationException("サーバーは「" + target + "」へ移したと答えましたが、元の「" + folder.FullName + "」のメールが減っていません（" + before + " 通 → " + after + " 通。移したのは " + present
                                                        + " 通）。移す先と元が、サーバーの上で同じフォルダ（別名）なのかもしれません。移す先のフォルダを、ほかのメーラーかサーバーの設定の画面で確かめてください");
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Forget(store, account, fullName, uids);
            return done;
        }

        /// <summary>完全に消す（\Deleted を付けて、そのメールだけを消し去る。ごみ箱の中・下書きの差し替え）。</summary>
        public static bool Expunge(MailAccount account, string password, string store, string fullName, List<uint> uids, uint validity, out bool authFailed, out string problem)
        {
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                Same(folder, validity);
                var ids = Ids(uids);
                folder.AddFlags(ids, MessageFlags.Deleted, true);
                ExpungeOnly(client, folder, ids);
                Gone(client, folder, ids, "完全に削除した", null);
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
            if (done) Forget(store, account, fullName, uids);
            return done;
        }

        /// <summary>
        /// 移した・消したメールが、元のフォルダの一覧（削除の印の無いもの）から本当に無くなったかをサーバーで確かめる。残っていれば止める（失敗として知らせる）。
        /// （2026-11-30。利用者のサーバーで、ごみ箱へ移したのに「できた」と答えたまま元のフォルダに残り、知らせも出ずに一覧に戻った。何が起きたかを利用者が伝えられるよう、頼んだことを書く）
        /// </summary>
        private static void Gone(ImapClient client, IMailFolder folder, IList<UniqueId> ids, string what, UniqueIdMap map)
        {
            // 送った範囲で探し直さず、フォルダ全部の（削除の印の無い）一覧と手元で突き合わせる（範囲の読み方がサーバーで違うと、確かめもすり抜けた。2026-11-30）
            var asked = new HashSet<uint>(ids.Select(id => id.Id));
            var left = folder.Search(SearchQuery.NotDeleted).Where(id => asked.Contains(id.Id)).ToList();
            if (left.Count == 0) return;
            var supports = "MOVE " + ((client.Capabilities & ImapCapabilities.Move) != 0 ? "あり" : "なし") + "・UIDPLUS " + ((client.Capabilities & ImapCapabilities.UidPlus) != 0 ? "あり" : "なし");
            var arrived = map != null && map.Destination != null && map.Destination.Count > 0 ? "・移す先に入ったとサーバーが答えた数 " + map.Destination.Count : string.Empty;
            throw new InvalidOperationException("サーバーは" + what + "と答えましたが、" + ids.Count + " 通のうち " + left.Count + " 通がまだ「" + folder.FullName + "」に残っています（サーバー: " + supports + arrived
                                                + "。番号 " + string.Join(",", left.Take(10).Select(id => id.Id.ToString(CultureInfo.InvariantCulture))) + "）");
        }

        /// <summary>
        /// 選んだメールだけを消し去る。UIDPLUS（UID EXPUNGE）のあるサーバーだけ。無いサーバーでは消し去らず、削除の印（\Deleted）を付けたままにする
        /// （無いときの MailKit の代わり（ほかの \Deleted を一度外して EXPUNGE し、付け直す）は、その間にほかのメーラーが付けた印のメールまで消しえた。2026-11-28 のレビュー）。
        /// 印の付いたメールは Tsuzuri の一覧には出ないので、利用者からは消えて見える。消し去るのは、サーバーかほかのメーラーの片付けのとき。
        /// </summary>
        private static void ExpungeOnly(ImapClient client, IMailFolder folder, IList<UniqueId> ids)
        {
            if ((client.Capabilities & ImapCapabilities.UidPlus) != 0) folder.Expunge(ids);
        }

        private static void Forget(string store, MailAccount account, string fullName, List<uint> uids)
        {
            var dir = MailStore.FolderPath(store, account, fullName);
            uint validity = 0;
            try
            {
                validity = MailStore.Load(dir).UidValidity;
            }
            catch (Exception)
            {
            }
            foreach (var uid in uids) MailStore.DeleteFiles(dir, validity, uid);
            Update(store, account, fullName, index => index.Messages.RemoveAll(item => uids.Contains(item.Uid)));
        }

        /// <summary>返信したメールに「返信済み」の印を付ける（できなくても送ったことは変わらないので、失敗は黙る）。</summary>
        public static void MarkAnswered(MailAccount account, string password, string store, string fullName, uint uid, uint validity)
        {
            bool authFailed;
            string problem;
            var done = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                folder.Open(FolderAccess.ReadWrite);
                Same(folder, validity);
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
        /// 画面の検索: text を空白で区切った語（MailSearchWords。"…" で囲んだ所は1つの語）の全部を、件名・差出人・宛先・本文のどれかに含むメールを、folders のフォルダで探す
        /// （2026-12-14 から語ごとの AND。前は字をそのまま1つの語で探した。サーバーの SEARCH。新しい順に、フォルダごとに 200 通まで）。
        /// stop が true を返したら、次のフォルダ（PST は区切りの 50 通ごと）の前でやめる（画面で探し直した・やめた。結果は使わない）。progress は PST で見た通数（PstMail.Search）。
        /// found には見つけたメールを、見つけた順に、フォルダ（PST は区切り）ごとに渡す（画面の一覧に足していく。2026-12-13。利用者の希望: 探しながら、見つかったメールを読みたい）。
        /// IMAP のつなぎもフォルダごとに手放す（探している間も、メールを開くのを探し終わるまで待たせない）。
        /// </summary>
        public static List<MailHit> Search(MailAccount account, string password, List<MailFolderInfo> folders, string text, out bool authFailed, out string problem,
                                           Func<bool> stop = null, Action<int> progress = null, string store = null, Action<List<MailHit>> found = null)
        {
            var words = MailSearchWords.Split(text);
            authFailed = false;
            problem = null;
            if (words.Count == 0) return new List<MailHit>();   // 空白と引用だけ（何でも当たるので探さない）
            if (account.IsPst) return PstMail.Search(account, folders, null, null, null, null, null, 200, out problem, stop, progress, store, found, words);
            var hits = new List<MailHit>();
            SearchQuery query = SearchQuery.NotDeleted;
            foreach (var word in words) query = query.And(SearchQuery.SubjectContains(word).Or(SearchQuery.FromContains(word)).Or(SearchQuery.ToContains(word)).Or(SearchQuery.BodyContains(word)));
            foreach (var info in folders.Where(item => item.Selectable))
            {
                if (stop != null && stop()) break;
                var part = Session(account, password, client =>
                {
                    try
                    {
                        var folder = client.GetFolder(info.FullName);
                        folder.Open(FolderAccess.ReadOnly);
                        var validity = folder.UidValidity;
                        var uids = folder.Search(query).OrderByDescending(uid => uid.Id).Take(200).ToList();
                        var result = uids.Count > 0 ? Hits(folder, account, info, validity, uids) : new List<MailHit>();
                        folder.Close();
                        return result;
                    }
                    catch (Exception ex) when (!(ex is IOException) && !(ex is AuthenticationException))
                    {
                        // 探せないフォルダ（権限・文字の扱いなど）は飛ばす
                        return new List<MailHit>();
                    }
                }, null, out authFailed, out problem);
                if (part == null) return null;
                hits.AddRange(part);
                if (found != null && part.Count > 0) found(part);
            }
            return hits.OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
        }

        /// <summary>フォルダの一覧（未読の数つき。手元の一覧は合わせない。AI の頼み（MailAi）のため）。読めなければ null（problem にわけ）。</summary>
        public static List<MailFolderInfo> FolderList(MailAccount account, string password, out bool authFailed, out string problem)
        {
            if (account.IsPst)
            {
                authFailed = false;
                return PstMail.FolderList(account, out problem);
            }
            return Session(account, password, client => Folders(client, account), null, out authFailed, out problem);
        }

        /// <summary>
        /// 条件で探す（AI の頼み。MailAi）。text は件名・差出人・宛先・本文のどれか、from は差出人、subject は件名に含む。since・until は日付（until の日も含む）。
        /// 付けた条件を全部満たすメールを、folders のフォルダで新しい順に、フォルダごとに limit 通まで。
        /// </summary>
        public static List<MailHit> SearchFor(MailAccount account, string password, List<MailFolderInfo> folders, string text, string from, string subject, DateTime? since, DateTime? until, int limit, out bool authFailed, out string problem,
                                              string store = null)
        {
            if (account.IsPst)
            {
                authFailed = false;
                return PstMail.Search(account, folders, text, from, subject, since, until, limit, out problem, null, null, store);
            }
            return Session(account, password, client =>
            {
                SearchQuery query = SearchQuery.NotDeleted;
                if (!string.IsNullOrEmpty(text)) query = query.And(SearchQuery.SubjectContains(text).Or(SearchQuery.FromContains(text)).Or(SearchQuery.ToContains(text)).Or(SearchQuery.BodyContains(text)));
                if (!string.IsNullOrEmpty(from)) query = query.And(SearchQuery.FromContains(from));
                if (!string.IsNullOrEmpty(subject)) query = query.And(SearchQuery.SubjectContains(subject));
                if (since.HasValue) query = query.And(SearchQuery.SentSince(since.Value.Date));
                if (until.HasValue) query = query.And(SearchQuery.SentBefore(until.Value.Date.AddDays(1)));
                var hits = new List<MailHit>();
                foreach (var info in folders.Where(item => item.Selectable))
                {
                    try
                    {
                        var folder = client.GetFolder(info.FullName);
                        folder.Open(FolderAccess.ReadOnly);
                        var validity = folder.UidValidity;
                        var found = folder.Search(query).OrderByDescending(uid => uid.Id).Take(limit).ToList();
                        if (found.Count > 0) hits.AddRange(Hits(folder, account, info, validity, found));
                        folder.Close();
                    }
                    catch (Exception ex) when (!(ex is IOException) && !(ex is AuthenticationException))
                    {
                        // 探せないフォルダ（権限・文字の扱いなど）は飛ばす
                    }
                }
                return hits;
            }, null, out authFailed, out problem);
        }

        // ---------------------------------------------------------------
        // 送る・下書き
        // ---------------------------------------------------------------

        /// <summary>
        /// SMTP で送る（送信済みに入れるのは呼んだ側が、送れたあとにする）。送れたら true。
        /// 送れなかったら false で、unsure は「送れたかどうか分からない」（ログインのあと、送っている途中で切れた・待ちきれなかった。サーバーは受け取っているかもしれない）。
        /// サーバーが断った（SmtpCommandException。宛先を断られたなど）ときは、何も送られていないので unsure にしない（2026-11-28 のレビュー。前は分からないときも「送れなかった」と言い切り、送り直すと2通届いた）。
        /// </summary>
        public static bool Send(MailAccount account, string password, MimeMessage message, out bool authFailed, out bool unsure, out string problem)
        {
            authFailed = false;
            unsure = false;
            problem = null;
            if (account.IsPst)
            {
                problem = PstMail.ReadOnly;
                return false;
            }
            Gate.Wait();
            var sent = false;
            var authenticated = false;
            try
            {
                using (var smtp = new SmtpClient { Timeout = Timeout * 2 })
                {
                    if (TestSmtp != null) TestSmtp(smtp);
                    else smtp.Connect(account.SmtpHost, account.SmtpPort, Security(account.SmtpSecurity, account.SmtpPort));
                    smtp.Authenticate(account.User, password);
                    authenticated = true;
                    smtp.Send(message);
                    sent = true;
                    // 送れたあとの切り方の失敗は、送れたことにする（「送れなかった」と出て送り直すと、2通届く）
                    try
                    {
                        smtp.Disconnect(true);
                    }
                    catch (Exception)
                    {
                    }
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
                if (!sent)
                {
                    unsure = authenticated && !(ex is SmtpCommandException);
                    problem = ex.Message;
                    return false;
                }
            }
            finally
            {
                Gate.Release();
            }
            return true;
        }

        // ---------------------------------------------------------------
        // フォルダを作る・移す（名前を変える）・消す（2026-11-30。利用者の希望。tools/mail-check の Folders・FolderSafety で確かめる）
        // 安全の決まり（2026-11-30 のレビュー）:
        // ・受信トレイ・役のあるフォルダ（印か設定のもの）と、それを中に持つフォルダは、名前を変える・移すをしない（送信済み・下書き・ごみ箱が見つからなくなる）
        // ・フォルダの根を設定していれば、根の外へ移す・根の外に作るをしない（一覧に出なくなり、戻す道が無くなる）
        // ・一番上の段（と受信トレイ・根の直下）に、役のよくある名前（Trash・送信済み など）のフォルダを作る・名前を変えるをしない（印の無いサーバーで、役が新しいフォルダに移りうる）
        // ・消すのは、中にフォルダが無く、中のメールの数と次に振る番号（UIDNEXT）が確かめたときと同じときだけ（入れ物だけのフォルダは数えない）
        // ・作ったら購読し、名前を変えたら新しい名前で購読し直し、消したら購読を外す（購読したフォルダだけを出すメーラーのため。できなくても止めない）
        // ---------------------------------------------------------------

        /// <summary>親のフォルダ（null なら一番上。設定にフォルダの根があれば根の直下）。</summary>
        private static IMailFolder ParentFolder(ImapClient client, MailAccount account, string parentFullName)
        {
            if (!string.IsNullOrEmpty(parentFullName)) return client.GetFolder(parentFullName);
            if (!string.IsNullOrEmpty(account.Root)) return client.GetFolder(account.Root);
            return client.GetFolder(client.PersonalNamespaces[0]);
        }

        /// <summary>フォルダの名前として使えるか（空・区切りの字・前後の空白は使えない）。使えなければわけ。</summary>
        private static string NameProblem(string name, char separator)
        {
            if (string.IsNullOrWhiteSpace(name)) return "名前がありません";
            if (name != name.Trim()) return "名前の前後に空白は付けられません";
            if (separator != '\0' && name.IndexOf(separator) >= 0) return "名前に「" + separator + "」は使えません（サーバーのフォルダの区切りの字）";
            if (name.IndexOfAny(new[] { '*', '%' }) >= 0) return "名前に「*」「%」は使えません";
            return null;
        }

        /// <summary>parent の直下が、役をよくある名前で当てる段（一番上・受信トレイの直下・根の直下）か。</summary>
        private static bool NamedRoleLevel(ImapClient client, MailAccount account, IMailFolder parent)
        {
            return string.IsNullOrEmpty(parent.FullName)
                   || string.Equals(parent.FullName, client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)
                   || (!string.IsNullOrEmpty(account.Root) && string.Equals(parent.FullName, account.Root, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>役のよくある名前か（RoleRank と同じ一覧）。</summary>
        private static bool RoleLikeName(string name)
        {
            var lower = (name ?? string.Empty).Trim().ToLowerInvariant();
            return new[] { "drafts", "draft", "下書き", "sent", "sent items", "sent messages", "sent mail", "送信済み", "送信済みアイテム", "送信済みメール",
                           "trash", "deleted items", "deleted messages", "ごみ箱", "ゴミ箱", "削除済みアイテム", "junk", "spam", "junk e-mail", "junk email", "迷惑メール" }.Contains(lower);
        }

        /// <summary>parent（その中に置く先）が根の下（か根そのもの）か。根を設定していなければ、いつも true。</summary>
        private static bool InsideRoot(MailAccount account, IMailFolder parent)
        {
            if (string.IsNullOrEmpty(account.Root)) return true;
            var separator = parent.DirectorySeparator;
            return string.Equals(parent.FullName, account.Root, StringComparison.OrdinalIgnoreCase)
                   || (separator != '\0' && parent.FullName.StartsWith(account.Root + separator, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>中のフォルダを全部（孫も。GetSubfolders の引数は「購読しているものだけ」で、中まで全部ではない）。</summary>
        private static List<IMailFolder> Descendants(IMailFolder folder)
        {
            var found = new List<IMailFolder>();
            foreach (var child in folder.GetSubfolders(false))
            {
                found.Add(child);
                found.AddRange(Descendants(child));
            }
            return found;
        }

        /// <summary>folder か、その中のフォルダに、役（印か設定の特別なフォルダ）のあるものがあれば、その名前。無ければ null。</summary>
        private static string RoleInside(ImapClient client, MailAccount account, IMailFolder folder)
        {
            var configured = new[] { account.Drafts, account.Sent, account.Trash, account.Junk }.Where(name => !string.IsNullOrEmpty(name)).ToList();
            var all = new List<IMailFolder> { folder };
            all.AddRange(Descendants(folder));
            const FolderAttributes roles = FolderAttributes.Drafts | FolderAttributes.Sent | FolderAttributes.Trash | FolderAttributes.Junk | FolderAttributes.Archive | FolderAttributes.All | FolderAttributes.Flagged;
            foreach (var item in all)
            {
                if ((item.Attributes & roles) != 0 || configured.Any(name => string.Equals(name, item.FullName, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(item.FullName, client.Inbox.FullName, StringComparison.OrdinalIgnoreCase))
                    return item.FullName;
            }
            return null;
        }

        /// <summary>フォルダを作る（parentFullName の中。null なら一番上）。作ったフォルダの FullName（できなければ null。problem にわけ）。</summary>
        public static string CreateFolder(MailAccount account, string password, string parentFullName, string name, out bool authFailed, out string problem)
        {
            string made = null;
            string refused = null;
            var ok = Session(account, password, client =>
            {
                var parent = ParentFolder(client, account, parentFullName);
                refused = NameProblem(name, parent.DirectorySeparator);
                if (refused == null && !InsideRoot(account, parent)) refused = "設定のフォルダの根（" + account.Root + "）の外には作れません（作っても一覧に出ないため）";
                if (refused == null && NamedRoleLevel(client, account, parent) && RoleLikeName(name))
                    refused = "「" + name + "」は送信済み・ごみ箱などの役のよくある名前なので、この段には作れません（役が新しいフォルダに移ることがあるため。別の名前にするか、ほかのフォルダの中に作ってください）";
                if (refused != null) return false;
                var created = parent.Create(name, true);
                made = created.FullName;
                try
                {
                    created.Subscribe();
                }
                catch (Exception)
                {
                }
                return true;
            }, false, out authFailed, out problem);
            if (refused != null) problem = refused;
            return ok ? made : null;
        }

        /// <summary>
        /// フォルダを parentFullName の中（null なら一番上）へ移し、newName があれば名前も変える（IMAP の RENAME。中のフォルダも一緒に移る）。
        /// 移した先の FullName（できなければ null）。手元に貯めた元のフォルダ（と中のフォルダ）の写しは消す（次に開いたとき新しい名前で読み直す）。
        /// </summary>
        public static string MoveFolder(MailAccount account, string password, string store, string fullName, string parentFullName, string newName, out bool authFailed, out string problem)
        {
            return MoveFolder(account, password, store, fullName, parentFullName, newName, false, out authFailed, out problem);
        }

        /// <summary>今の親のまま名前だけ変える（親を名前の区切りの字で推し量らない。「v1.2」のような名前のフォルダを動かさないように）。</summary>
        public static string RenameFolder(MailAccount account, string password, string store, string fullName, string newName, out bool authFailed, out string problem)
        {
            return MoveFolder(account, password, store, fullName, null, newName, true, out authFailed, out problem);
        }

        private static string MoveFolder(MailAccount account, string password, string store, string fullName, string parentFullName, string newName, bool sameParent, out bool authFailed, out string problem)
        {
            string moved = null;
            string refused = null;
            var olds = new List<string>();
            var ok = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                var role = RoleInside(client, account, folder);
                if (role != null)
                {
                    refused = role == folder.FullName ? "受信トレイと役のあるフォルダは、名前を変える・移すことはできません"
                                                      : "中に役のあるフォルダ（" + role + "）があるので、名前を変える・移すことはできません（送信済み・下書き・ごみ箱などが見つからなくなるため）";
                    return false;
                }
                var parent = sameParent ? (folder.ParentFolder ?? ParentFolder(client, account, null)) : ParentFolder(client, account, parentFullName);
                var separator = folder.DirectorySeparator;
                if (string.Equals(parent.FullName, folder.FullName, StringComparison.OrdinalIgnoreCase)
                    || (separator != '\0' && parent.FullName.StartsWith(folder.FullName + separator, StringComparison.OrdinalIgnoreCase)))
                {
                    refused = "自分の中へは移せません";
                    return false;
                }
                if (!InsideRoot(account, parent))
                {
                    refused = "設定のフォルダの根（" + account.Root + "）の外へは移せません（移すと一覧に出なくなるため）";
                    return false;
                }
                var name = string.IsNullOrEmpty(newName) ? folder.Name : newName;
                refused = NameProblem(name, separator);
                var sameLevel = folder.ParentFolder != null && string.Equals(parent.FullName, folder.ParentFolder.FullName, StringComparison.Ordinal);
                // 名前を変えずに移すときも見る（「Archive/Trash」を一番上へ移すと、ごみ箱の役が移り、移したメールに完全な削除が効いた。2026-11-30 の別のスレッドのレビュー）
                if (refused == null && NamedRoleLevel(client, account, parent) && RoleLikeName(name) && !(sameLevel && string.Equals(name, folder.Name, StringComparison.OrdinalIgnoreCase)))
                    refused = "「" + name + "」は送信済み・ごみ箱などの役のよくある名前なので、この段には置けません（役が移ることがあるため）";
                if (refused == null && string.Equals(parent.FullName, folder.ParentFolder != null ? folder.ParentFolder.FullName : null, StringComparison.Ordinal) && name == folder.Name)
                    refused = "今と同じ場所・同じ名前です";
                if (refused != null) return false;
                olds.Add(folder.FullName);
                olds.AddRange(Descendants(folder).Select(item => item.FullName));
                folder.Rename(parent, name);
                moved = folder.FullName;
                // 購読は移せたあとに付け替える（先に外すと、断られたときに購読だけ外れた。2026-11-30 の別のスレッドのレビュー）。前の名前の購読を外す
                foreach (var old in olds)
                {
                    try
                    {
                        client.GetFolder(old).Unsubscribe();
                    }
                    catch (Exception)
                    {
                    }
                }
                foreach (var item in new[] { folder }.Concat(Descendants(folder)))
                {
                    try
                    {
                        item.Subscribe();
                    }
                    catch (Exception)
                    {
                    }
                }
                return true;
            }, false, out authFailed, out problem);
            if (refused != null) problem = refused;
            if (ok) foreach (var old in olds) DropLocal(store, account, old);
            return ok ? moved : null;
        }

        /// <summary>フォルダの中のメールの数と、次に振る番号（UIDNEXT）。消す前の確かめに使う（入れ物だけのフォルダは 0・0）。</summary>
        public static bool FolderStatus(MailAccount account, string password, string fullName, out int count, out uint uidNext, out uint validity, out bool authFailed, out string problem)
        {
            var result = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                if ((folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0) return Tuple.Create(0, 0u, 0u);
                folder.Open(FolderAccess.ReadOnly);
                var found = Tuple.Create(folder.Count, folder.UidNext.HasValue ? folder.UidNext.Value.Id : 0u, folder.UidValidity);
                folder.Close();
                return found;
            }, null, out authFailed, out problem);
            count = result != null ? result.Item1 : 0;
            uidNext = result != null ? result.Item2 : 0;
            validity = result != null ? result.Item3 : 0;
            return result != null;
        }

        /// <summary>
        /// フォルダを消す（中のメールも、ごみ箱に入らず消える）。消すのは、中にフォルダが無く、中のメールの数と次に振る番号（UIDNEXT）が、確かめたとき（FolderStatus）と同じときだけ
        /// （確かめたあとに届いた・入れ替わったメールまで消さないように）。入れ物だけのフォルダは数えずに消す。受信トレイ・役のあるフォルダは消さない。消したら手元の写しも消す。
        /// </summary>
        public static bool DeleteFolder(MailAccount account, string password, string store, string fullName, int expectedCount, uint expectedUidNext, uint expectedValidity, out bool authFailed, out string problem)
        {
            string refused = null;
            var ok = Session(account, password, client =>
            {
                var folder = client.GetFolder(fullName);
                if (folder.GetSubfolders(false).Count > 0)
                {
                    refused = "中にフォルダがあるので消しません（先に中のフォルダを移すか消してください）";
                    return false;
                }
                if (RoleInside(client, account, folder) != null)
                {
                    refused = "受信トレイと役のあるフォルダは消せません";
                    return false;
                }
                if ((folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0)
                {
                    folder.Open(FolderAccess.ReadOnly);
                    var count = folder.Count;
                    var next = folder.UidNext.HasValue ? folder.UidNext.Value.Id : 0u;
                    var validity = folder.UidValidity;
                    folder.Close();
                    // UIDVALIDITY も比べる（番号が振り直されて中身が入れ替わると、通数と UIDNEXT が同じでも別のメールになる。2026-11-30 の別のスレッドのレビュー）
                    if (count != expectedCount || next != expectedUidNext || validity != expectedValidity)
                    {
                        refused = "確かめたあとに中のメールが変わったので（" + expectedCount + " 通 → " + count + " 通" + (next != expectedUidNext ? "。新しいメールが届いた" : string.Empty)
                                  + (validity != expectedValidity ? "。番号が振り直された" : string.Empty) + "）、消していません（もう一度してください）";
                        return false;
                    }
                }
                folder.Delete();
                // 購読は消せたあとに外す（先に外すと、消すのが断られたときに購読だけ外れた。2026-11-30 の別のスレッドのレビュー）
                try
                {
                    folder.Unsubscribe();
                }
                catch (Exception)
                {
                }
                return true;
            }, false, out authFailed, out problem);
            if (refused != null) problem = refused;
            if (ok) DropLocal(store, account, fullName);
            return ok;
        }

        /// <summary>手元に貯めたそのフォルダの写しを消す（消せなくても止めない）。</summary>
        private static void DropLocal(string store, MailAccount account, string fullName)
        {
            try
            {
                var path = MailStore.FolderPath(store, account, fullName);
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>メールをフォルダに入れる（送信済み・下書き）。</summary>
        public static bool Append(MailAccount account, string password, string fullName, MimeMessage message, MessageFlags flags, out bool authFailed, out string problem)
        {
            return Session(account, password, client =>
            {
                // 日本語の本文などを 7bit に整えてから入れる（整えずに入れると、8bit のまま入り、受け付けないサーバーがある）
                message.Prepare(EncodingConstraint.SevenBit);
                var folder = client.GetFolder(fullName);
                // 入れる先を、書ける形で開いてから入れる（2026-11-30。利用者の不具合: 下書きを編集して保存すると「Current box is selected READ-ONLY」で断られた。
                // Courier-IMAP は UNSELECT を持たないので、読むだけで開いたフォルダ（EXAMINE）を閉じても、MailKit は手元で閉じたことにするだけで、サーバーでは選んだままになる。
                // つなぎを使い回すので、そのあとの APPEND が、読むだけで選んでいるフォルダへのものとして断られた）
                folder.Open(FolderAccess.ReadWrite);
                folder.Append(new AppendRequest(message, flags));
                folder.Close();
                return true;
            }, false, out authFailed, out problem);
        }
    }
}
