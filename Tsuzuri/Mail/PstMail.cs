using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MimeKit;

namespace Tsuzuri.Mail
{
    /// <summary>PST の中のフォルダ1つ（読む部品 PstXst が作る。試験は偽の木を作る）。</summary>
    public sealed class PstNode
    {
        public string Name;
        /// <summary>フォルダの種類（PidTagContainerClass。「IPF.Note」がメール。予定表・連絡先などは出さない。空ならメールとみなす）。</summary>
        public string Class;
        public int Count;
        public int Unread;
        public List<PstNode> Children = new List<PstNode>();
        /// <summary>中のメール（読むたびに PST から読む。並びは PST の中の並びで、番号（UID）はこの並びの 1 から）。</summary>
        public Func<IList<PstEntry>> Messages;
    }

    /// <summary>PST の中のメール1通の見出し（一覧に出す分）と、本文を読む仕方。</summary>
    public sealed class PstEntry
    {
        public string Subject;
        /// <summary>差出人・宛先・CC（MailClient.AddressText と同じ形。「名前 &lt;アドレス&gt;」をカンマで並べる）。</summary>
        public string From;
        public string To;
        public string Cc;
        public string MessageId;
        public DateTime? Date;
        public bool Read;
        public bool Flagged;
        public bool Attached;
        public long Size;
        /// <summary>1通を MIME の形に組み立てる（本文・添付を PST から読む）。</summary>
        public Func<MimeMessage> Load;
        /// <summary>本文の文字（HTML ならタグを除く前のまま。探すのと、一覧の本文の頭に使う）。</summary>
        public Func<string> Body;
    }

    /// <summary>PST は読めたが、頼みに応えられない（番号が無い・ファイルが変わった）。</summary>
    public sealed class PstProblem : Exception
    {
        public PstProblem(string message) : base(message)
        {
        }
    }

    /// <summary>開いた PST ファイル。</summary>
    public interface IPstSource : IDisposable
    {
        PstNode Root { get; }
    }

    /// <summary>
    /// 自前のメーラーで PST ファイル（Outlook のデータファイル）を見るだけのアカウントにする（2026-12-10。利用者の希望: IMAP と同じように 1 つのトレイとして並べる。送れなくてよい、見られればよい）。
    /// PST のフォルダとメールを、IMAP と同じ手元の形（MailStore の index.json と、開いたメールの .eml・.txt）に写すので、一覧・読む欄・探す・AI の頼み（MailAi）はそのまま動く。
    /// PST ファイルには書かない（既読・旗・移す・消す・送る・下書きは MailClient.Session の入口で断る）。
    /// 番号: UID はフォルダの中の並びの 1 から、UIDVALIDITY はファイルの大きさと更新日時から作る（ファイルが変われば番号の世代が変わり、手元の一覧を作り直す）。
    /// 読む部品（XstReader）は 1 つのスレッドから使う前提なので、ここでは全部 1 つの錠の中で扱う。
    /// </summary>
    public static class PstMail
    {
        public const string ReadOnly = "PST ファイルのメールは見るだけです（送る・下書きに保存する・消す・移す・既読を変える・フォルダを作ることはできません。スターは Tsuzuri の中で付けられます）";

        private const string Stopped = "探すのをやめました";

        /// <summary>
        /// 組み立てたメールに、PST から読めなかった添付の名前を書く見出し（PstXst.Build が付ける）。付いたメールは手元に貯めず（次に開くと PST から読み直す）、
        /// Read の problem で知らせる（メールは返す）。2026-12-10 のレビュー: 黙って飛ばし、欠けたメールを手元に貯めて、次も転送でも欠けたままだった。
        /// </summary>
        public const string MissingHeader = "X-Tsuzuri-Pst-Missing";
        /// <summary>中の添付を読めなかった、添付のメールの名前（そのメール自体は添付にある）。</summary>
        public const string MissingInnerHeader = "X-Tsuzuri-Pst-Missing-Inner";
        /// <summary>添付の一覧そのものを読めなかった（ほかにも添付があったかもしれない）。</summary>
        public const string MissingListHeader = "X-Tsuzuri-Pst-Missing-List";

        /// <summary>Tsuzuri の印の見出しか（PST に残っている元の見出しからは写さない。送り手が偽の印を書けないように。2026-12-10 のレビュー）。</summary>
        public static bool IsMissingHeader(string field)
        {
            return string.Equals(field, MissingHeader, StringComparison.OrdinalIgnoreCase) || string.Equals(field, MissingInnerHeader, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(field, MissingListHeader, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>組み立てたメールに印を付ける（PstXst.Build。名前は 1 行にし、区切りの「/」を替える）。</summary>
        public static void MarkMissing(MimeMessage message, IEnumerable<string> missing, IEnumerable<string> innerMissing, bool listUnread)
        {
            foreach (var field in new[] { MissingHeader, MissingInnerHeader, MissingListHeader }) message.Headers.RemoveAll(field);
            // 名前は外から届いた文なので、括弧は [ ] に替える（Tsuzuri の添え書き「（添付のメールそのものは開ける）」などをまねられないように。2026-12-10 のレビュー）
            Func<string, string> plain = name => new string(MailClient.Line(name ?? string.Empty).Replace("/", "／")
                .Select(c => c == '（' || c == '(' || c == '「' || c == '『' ? '[' : c == '）' || c == ')' || c == '」' || c == '』' ? ']' : c).ToArray());
            Func<IEnumerable<string>, string> join = names => string.Join(" / ", names.Select(plain));
            var direct = (missing ?? Enumerable.Empty<string>()).ToList();
            var inner = (innerMissing ?? Enumerable.Empty<string>()).ToList();
            if (direct.Count > 0) message.Headers.Add(MissingHeader, join(direct));
            if (inner.Count > 0) message.Headers.Add(MissingInnerHeader, join(inner));
            if (listUnread) message.Headers.Add(MissingListHeader, "1");
        }

        /// <summary>PST から読めなかった添付があるか（Build が印を付けたか）。</summary>
        public static bool IsPartial(MimeMessage message)
        {
            return message != null && (message.Headers.Contains(MissingHeader) || message.Headers.Contains(MissingInnerHeader) || message.Headers.Contains(MissingListHeader));
        }

        /// <summary>読めなかったものの説明（人と AI に見せる。名前は外から届いた文）。無ければ null。</summary>
        public static string MissingText(MimeMessage message)
        {
            if (!IsPartial(message)) return null;
            var parts = new List<string>();
            var direct = message.Headers[MissingHeader];
            var inner = message.Headers[MissingInnerHeader];
            if (!string.IsNullOrWhiteSpace(direct)) parts.Add("添付 " + direct.Trim());
            if (!string.IsNullOrWhiteSpace(inner)) parts.Add("添付のメール " + inner.Trim() + " の中の添付（添付のメールそのものは開ける）");
            if (message.Headers.Contains(MissingListHeader)) parts.Add("添付の一覧（ほかにも添付があったかもしれない）");
            return string.Join("、", parts);
        }

        private const string Changed = "PST ファイルが変わりました。何もしていません。フォルダを押して読み直してから、もう一度してください";

        /// <summary>PST を開く仕方（試験は偽の木に替える）。</summary>
        public static Func<string, IPstSource> Opener = path => PstXst.Open(path);

        private static readonly object Gate = new object();
        private static string _path;
        private static uint _validity;
        private static IPstSource _source;
        private static Dictionary<string, PstNode> _nodes;
        private static List<MailFolderInfo> _folders;
        private static readonly Dictionary<string, IList<PstEntry>> Lists = new Dictionary<string, IList<PstEntry>>(StringComparer.Ordinal);

        /// <summary>ファイルの番号の世代（大きさと更新日時から。0 にはしない）。読めなければ 0。</summary>
        public static uint Validity(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return 0;
                unchecked
                {
                    var mixed = (ulong)info.Length * 1000003UL ^ (ulong)info.LastWriteTimeUtc.Ticks;
                    var value = (uint)(mixed ^ (mixed >> 32));
                    return value == 0 ? 1u : value;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>開いた PST で work をする（違うファイル・変わったファイルなら開き直す）。読めなければ failed（problem にわけ）。</summary>
        private static T With<T>(MailAccount account, Func<uint, T> work, T failed, out string problem)
        {
            problem = null;
            lock (Gate)
            {
                try
                {
                    var path = account.Pst;
                    if (!File.Exists(path))
                    {
                        problem = "PST ファイルが見つかりません（" + path + "）";
                        Close();
                        return failed;
                    }
                    var validity = Validity(path);
                    if (_source == null || !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase) || _validity != validity) Open(path, validity);
                    return work(validity);
                }
                catch (PstProblem ex)
                {
                    // 番号が無い・ファイルが変わったなど（ファイルは読めている）
                    problem = ex.Message;
                    return failed;
                }
                catch (Exception ex)
                {
                    // 読めない・Outlook が開いていて共有できないなど。次は開き直す
                    problem = "PST ファイルを読めません（" + ex.Message + "。Outlook で開いていれば、Outlook を閉じてから読み直してください）";
                    Close();
                    return failed;
                }
            }
        }

        /// <summary>
        /// 手元のファイル（スターの覚え・手元の一覧）の読み書き。失敗は PST のわけにしない（With が「PST ファイルを読めません…Outlook を閉じて」と案内し、PST を閉じてしまうので。
        /// 2026-12-10 のレビュー）。
        /// </summary>
        private static void Local(string what, Action work)
        {
            try
            {
                work();
            }
            catch (PstProblem)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new PstProblem(what + "（" + ex.Message + "）");
            }
        }

        private static void Open(string path, uint validity)
        {
            Close();
            _source = Opener(path);
            _path = path;
            _validity = validity;
            BuildFolders();
        }

        /// <summary>
        /// 本文をこの通数読むごとに、PST を開き直す（読む部品 XstReader は、読んだメールの中身を手放さないので、大きな PST の本文を全部探すとメモリが何 GB にもなった。
        /// 2026-12-10。利用者の指摘: PST を探したら固まった。試験は小さくする）。
        /// </summary>
        public static int ReopenAfter = 2000;

        private static void Close()
        {
            if (_source != null)
            {
                try
                {
                    _source.Dispose();
                }
                catch (Exception)
                {
                }
            }
            _source = null;
            _path = null;
            _validity = 0;
            _nodes = null;
            _folders = null;
            Lists.Clear();
        }

        /// <summary>手放す（Tsuzuri を閉じるとき。ファイルを開いたままにしない）。</summary>
        public static void CloseAll()
        {
            lock (Gate) Close();
        }

        // ---------------------------------------------------------------
        // フォルダの木
        // ---------------------------------------------------------------

        /// <summary>PST の根にある、メールではない仕組みのフォルダ（出さない）。</summary>
        private static readonly HashSet<string> SystemFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Search Root", "SPAM Search Folder 2", "IPM_COMMON_VIEWS", "IPM_VIEWS", "Freebusy Data", "Finder", "Shortcuts", "Views", "Common Views",
            "Reminders", "Deferred Action", "Schedule", "To-Do Search", "Tracked Mail Processing", "ItemProcSearch", "MS-OLK-BGPooledSearchFolder",
        };

        private static bool IsMail(PstNode node)
        {
            return string.IsNullOrEmpty(node.Class) || node.Class.StartsWith("IPF.Note", StringComparison.OrdinalIgnoreCase) || node.Class.StartsWith("IPF.Imap", StringComparison.OrdinalIgnoreCase);
        }

        private static string RoleOf(string name)
        {
            switch ((name ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "inbox": case "受信トレイ": return "inbox";
                case "drafts": case "下書き": return "drafts";
                case "sent items": case "sent": case "送信済みアイテム": case "送信済み": return "sent";
                case "junk email": case "junk e-mail": case "迷惑メール": return "junk";
                case "deleted items": case "削除済みアイテム": return "trash";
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

        /// <summary>
        /// メールのフォルダを木の順に並べる（親のすぐ下に子。一番上の段だけ、受信トレイ・下書き・送信済み・迷惑メール・ごみ箱を先に、ほかは PST の並び）。
        /// 根にある仕組みのフォルダは出さず、「Outlook データ ファイルのトップ」のような入れ物（受信トレイなどの役の名前の子を持つもの。無ければ 1 つだけの入れ物）は、その中を一番上の段にする。
        /// 名前は区切り「/」でつないだもの（同じ名前の兄弟には「 (2)」を足す。名前の中の「/」は「／」に替える）。
        /// </summary>
        private static void BuildFolders()
        {
            _nodes = new Dictionary<string, PstNode>(StringComparer.Ordinal);
            _folders = new List<MailFolderInfo>();
            var top = (_source.Root != null ? _source.Root.Children : new List<PstNode>()).Where(node => !SystemFolders.Contains(node.Name ?? string.Empty) && IsMail(node)).ToList();
            // メールの入れ物（Outlook の「Outlook データ ファイルのトップ」「個人用フォルダーの最上位」）。根の横には、名前の決まっていない仕組みのフォルダが並ぶことがある
            // （日本語の Outlook の「検索ルート」など）ので、受信トレイ・送信済みのような役の名前の子をいちばん多く持つものを選ぶ。役の名前の子が無ければ、1 つだけの入れ物を開く
            var container = top.Any(node => RoleOf(node.Name) != null) ? null : top
                               .Select(node => new { node, roles = node.Children.Count(child => IsMail(child) && RoleOf(child.Name) != null) })
                               .Where(item => item.roles > 0).OrderByDescending(item => item.roles).Select(item => item.node).FirstOrDefault();
            if (container != null) top = container.Children.Where(IsMail).ToList();
            while (top.Count == 1 && top[0].Count == 0 && top[0].Children.Count > 0) top = top[0].Children.Where(IsMail).ToList();
            var ordered = top.Select((node, index) => new { node, index, role = RoleOf(node.Name) })
                             .OrderBy(item => RoleOrder(item.role)).ThenBy(item => item.index).Select(item => item.node).ToList();
            Add(ordered, string.Empty, 0);
        }

        private static void Add(List<PstNode> nodes, string parent, int depth)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            var roles = new HashSet<string>();
            foreach (var node in nodes)
            {
                if (!IsMail(node)) continue;
                var name = string.IsNullOrWhiteSpace(node.Name) ? "（名前なし）" : node.Name.Replace('/', '／').Trim();
                var unique = name;
                for (var n = 2; !used.Add(unique); n++) unique = name + " (" + n + ")";
                var fullName = parent.Length == 0 ? unique : parent + "/" + unique;
                var role = depth == 0 ? RoleOf(node.Name) : null;
                if (role != null && !roles.Add(role)) role = null;   // 同じ役は初めの 1 つだけ
                _nodes[fullName] = node;
                _folders.Add(new MailFolderInfo
                {
                    FullName = fullName,
                    Name = RoleName(role) ?? unique,
                    ServerName = unique,
                    Depth = depth,
                    Selectable = true,
                    Separator = '/',
                    Unread = node.Unread,
                    Count = node.Count,
                    Role = role,
                    RoleSource = role != null ? "よくある名前" : null,
                });
                Add(node.Children, fullName, depth + 1);
            }
        }

        private static IList<PstEntry> Entries(string fullName)
        {
            IList<PstEntry> list;
            if (Lists.TryGetValue(fullName, out list)) return list;
            PstNode node;
            if (_nodes == null || !_nodes.TryGetValue(fullName, out node)) return null;
            list = node.Messages != null ? node.Messages() ?? new List<PstEntry>() : new List<PstEntry>();
            Lists[fullName] = list;
            return list;
        }

        private static List<MailFolderInfo> CopyFolders()
        {
            return _folders.Select(folder => new MailFolderInfo
            {
                FullName = folder.FullName, Name = folder.Name, ServerName = folder.ServerName, Depth = folder.Depth, Selectable = folder.Selectable, Separator = folder.Separator,
                Unread = folder.Unread, Count = folder.Count, Observed = MailClient.Observe(), Role = folder.Role, RoleSource = folder.RoleSource,
            }).ToList();
        }

        // ---------------------------------------------------------------
        // 一覧
        // ---------------------------------------------------------------

        /// <summary>一覧の 1 行（flagged は Tsuzuri で付けたスター。下の「スター」）。</summary>
        private static MailItem ItemOf(PstEntry entry, uint uid, uint validity, bool flagged)
        {
            return new MailItem
            {
                Uid = uid,
                Date = entry.Date.HasValue ? entry.Date.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty,
                From = MailClient.Line(entry.From ?? string.Empty),
                To = MailClient.Line(entry.To ?? string.Empty),
                Cc = string.IsNullOrEmpty(entry.Cc) ? null : MailClient.Line(entry.Cc),
                Subject = MailClient.Line(entry.Subject ?? string.Empty),
                MessageId = entry.MessageId,
                Size = entry.Size,
                Seen = entry.Read,
                Flagged = flagged,
                Attached = entry.Attached,
                UidValidity = validity,
            };
        }

        private static void Sort(MailFolderIndex index)
        {
            index.Messages = index.Messages.OrderByDescending(item => item.Date, StringComparer.Ordinal).ThenByDescending(item => item.Uid).ToList();
        }

        // ---------------------------------------------------------------
        // スター（2026-12-10。利用者の希望: 過去のメールを何通か読み返したいので、PST でもスターを付けたい）
        // PST には書かず、アカウントの手元のフォルダの pst-stars.json に覚える。Outlook のフラグは使わない（Tsuzuri から外せないため）。
        // 番号はファイルが変わると振り直されるので、メールは Message-ID（無ければ日時・差出人・件名）で覚え、番号は見つけ直す。
        // ---------------------------------------------------------------

        /// <summary>スターを付けた 1 通（フォルダ・見分ける鍵・最後に分かった番号と世代）。</summary>
        public sealed class StarRecord
        {
            public string Folder { get; set; }
            public string Key { get; set; }
            public uint Uid { get; set; }
            public uint Validity { get; set; }
        }

        private const string StarFile = "pst-stars.json";

        private static string StarPath(string store, MailAccount account)
        {
            return Path.Combine(MailStore.AccountFolder(store, account), StarFile);
        }

        /// <summary>覚えているスター（無ければ空。読めなければ null。読めないファイルは上書きしない）。</summary>
        private static List<StarRecord> LoadStars(string store, MailAccount account)
        {
            if (string.IsNullOrEmpty(store)) return new List<StarRecord>();
            try
            {
                var path = StarPath(store, account);
                if (!File.Exists(path)) return new List<StarRecord>();
                var list = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<List<StarRecord>>(File.ReadAllText(path, Encoding.UTF8));
                return (list ?? new List<StarRecord>()).Where(record => record != null && !string.IsNullOrEmpty(record.Folder) && !string.IsNullOrEmpty(record.Key)).ToList();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void SaveStars(string store, MailAccount account, List<StarRecord> stars)
        {
            var path = StarPath(store, account);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            SafeFile.WriteAllText(path, new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(stars), new UTF8Encoding(false));
        }

        /// <summary>
        /// スターの鍵。Message-ID、無ければ日時・差出人・件名。それも全部空なら番号（見分ける手が無いので、ファイルが変わると外れるか、同じ番号の別の空のメールに移る。
        /// 前は全部空のメールが同じ鍵になり、1 通に付けると全部に付いた。2026-12-10 のレビュー）。
        /// </summary>
        private static string StarKey(PstEntry entry, uint uid)
        {
            if (!string.IsNullOrWhiteSpace(entry.MessageId)) return "id:" + entry.MessageId.Trim();
            if (!entry.Date.HasValue && string.IsNullOrEmpty(entry.From) && string.IsNullOrEmpty(entry.Subject)) return "n:" + uid.ToString(CultureInfo.InvariantCulture);
            return "h:" + (entry.Date.HasValue ? entry.Date.Value.Ticks.ToString(CultureInfo.InvariantCulture) : string.Empty) + "|" + (entry.From ?? string.Empty) + "|" + (entry.Subject ?? string.Empty);
        }

        /// <summary>そのフォルダでスターを付けたメールの鍵。</summary>
        private static HashSet<string> StarKeys(List<StarRecord> stars, string folder)
        {
            return new HashSet<string>((stars ?? new List<StarRecord>()).Where(record => record.Folder == folder).Select(record => record.Key), StringComparer.Ordinal);
        }

        /// <summary>スターを付ける・外す（PST には書かず、手元に覚える。手元の一覧の印も変える）。validity が今の PST と違えば変えない。</summary>
        public static bool SetFlagged(MailAccount account, string store, string fullName, List<uint> uids, uint validity, bool flagged, out string problem)
        {
            // 手元の一覧で印を変えるメール: 選んだメールと、同じ鍵（同じ Message-Id など）のメール。スターは鍵で覚えるので、作り直した一覧と同じにする（2026-12-10 のレビュー）
            var affected = With(account, current =>
            {
                if (validity != current) throw new PstProblem(Changed);
                var list = Entries(fullName);
                if (list == null) throw new PstProblem("PST ファイルにフォルダ「" + fullName + "」がありません");
                var stars = LoadStars(store, account);
                if (stars == null) throw new PstProblem("スターの覚え（" + StarFile + "）を読めないので、スターを変えていません");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var uid in uids.Distinct())
                {
                    if (uid < 1 || uid > list.Count) throw new PstProblem("このメールは PST ファイルにありません。フォルダを押して読み直してください");
                    var key = StarKey(list[(int)uid - 1], uid);
                    keys.Add(key);
                    stars.RemoveAll(record => record.Folder == fullName && record.Key == key);
                    if (flagged) stars.Add(new StarRecord { Folder = fullName, Key = key, Uid = uid, Validity = current });
                }
                Local("スターの覚え（" + StarFile + "）を書けないので、スターを変えていません", () => SaveStars(store, account, stars));
                var same = new HashSet<uint>();
                for (var i = 0; i < list.Count; i++)
                    if (keys.Contains(StarKey(list[i], (uint)(i + 1)))) same.Add((uint)(i + 1));
                return same;
            }, null, out problem);
            if (affected == null) return false;
            try
            {
                MailStore.Change(MailStore.FolderPath(store, account, fullName), index =>
                {
                    if (index.UidValidity != validity) return;
                    foreach (var item in index.Messages.Where(entry => affected.Contains(entry.Uid))) item.Flagged = flagged;
                });
            }
            catch (Exception)
            {
                // 手元の一覧は次に読み直すときに合う
            }
            return true;
        }

        /// <summary>星の段に出す、スターを付けたメール（番号は今の PST で見つけ直す。見つからないものは出さないが、覚えは残す）。With の中で呼ぶ。</summary>
        private static List<MailHit> Starred(MailAccount account, string store, uint validity)
        {
            var hits = new List<MailHit>();
            var stars = LoadStars(store, account);
            if (stars == null || stars.Count == 0) return hits;
            var changed = false;
            foreach (var group in stars.GroupBy(record => record.Folder))
            {
                var info = _folders.FirstOrDefault(folder => folder.FullName == group.Key);
                if (info == null || info.Role == "trash" || info.Role == "junk") continue;   // IMAP と同じく、ごみ箱と迷惑メールのものは出さない
                var list = Entries(group.Key);
                if (list == null) continue;
                Dictionary<string, int> byKey = null;
                foreach (var record in group)
                {
                    var uid = record.Uid;
                    if (record.Validity != validity || uid < 1 || uid > list.Count || StarKey(list[(int)uid - 1], uid) != record.Key)
                    {
                        if (byKey == null)
                        {
                            byKey = new Dictionary<string, int>(StringComparer.Ordinal);
                            for (var i = 0; i < list.Count; i++)
                            {
                                var key = StarKey(list[i], (uint)(i + 1));
                                if (!byKey.ContainsKey(key)) byKey[key] = i + 1;
                            }
                        }
                        int found;
                        if (!byKey.TryGetValue(record.Key, out found)) continue;
                        uid = (uint)found;
                        record.Uid = uid;
                        record.Validity = validity;
                        changed = true;
                    }
                    hits.Add(new MailHit { Account = account.Name, Folder = group.Key, FolderName = info.Name, UidValidity = validity, Item = ItemOf(list[(int)uid - 1], uid, validity, true) });
                }
            }
            if (changed)
            {
                try
                {
                    SaveStars(store, account, stars);
                }
                catch (Exception)
                {
                    // 次の読み直しで、また見つけ直す
                }
            }
            return hits;
        }

        /// <summary>
        /// フォルダの一覧を読み、sync（アカウントの名前 → フォルダの FullName）のフォルダの手元の一覧を PST に合わせる（番号の世代が同じで数も同じなら、前の一覧をそのまま使う）。
        /// 下書きの段には出さない。星の段には、Tsuzuri でスターを付けたメールを出す（2026-12-10。利用者の希望: 過去のメールを何通か読み返したい。前は星の段にも出さなかった）。
        /// </summary>
        public static MailAccountState Refresh(MailAccount account, string store, Dictionary<string, HashSet<string>> sync)
        {
            var state = new MailAccountState { Account = account };
            string problem;
            var folders = With(account, validity =>
            {
                var stars = LoadStars(store, account);
                HashSet<string> wanted;
                if (sync != null && sync.TryGetValue(account.Name, out wanted))
                    foreach (var name in wanted)
                    {
                        var list = Entries(name);
                        if (list == null) continue;
                        var dir = MailStore.FolderPath(store, account, name);
                        MailFolderIndex index = null;
                        Local("手元の一覧を読めません", () => index = MailStore.Load(dir));
                        if (index.UidValidity == validity && index.Messages.Count == list.Count)
                        {
                            // 作り直さないときも、星はスターの覚えに合わせる（覚えが一時的に読めない間に作り直した一覧に、星が戻らなかった。2026-12-10 のレビュー）
                            if (stars == null) continue;
                            var marked = StarKeys(stars, name);
                            Func<MailItem, bool> want = item => item.Uid >= 1 && item.Uid <= list.Count && marked.Contains(StarKey(list[(int)item.Uid - 1], item.Uid));
                            if (index.Messages.All(item => item.Flagged == want(item))) continue;
                            Local("手元の一覧を書けません", () => MailStore.Change(dir, latest =>
                            {
                                if (latest.UidValidity != validity) return;
                                foreach (var item in latest.Messages) item.Flagged = want(item);
                            }));
                            continue;
                        }
                        Local("手元の一覧を消せません", () => MailStore.Clear(dir));
                        index = new MailFolderIndex { UidValidity = validity, Messages = new List<MailItem>() };
                        var keys = StarKeys(stars, name);
                        for (var i = 0; i < list.Count; i++)
                        {
                            var item = ItemOf(list[i], (uint)(i + 1), validity, keys.Contains(StarKey(list[i], (uint)(i + 1))));
                            item.UidValidity = 0;   // index.json には書かない（一覧に出すときに付ける）
                            index.Messages.Add(item);
                        }
                        Sort(index);
                        Local("手元の一覧を書けません", () => MailStore.Save(dir, index));
                    }
                state.Starred = Starred(account, store, validity);
                return CopyFolders();
            }, null, out problem);
            if (folders != null) state.Folders = folders;
            else state.Problem = problem;
            return state;
        }

        /// <summary>フォルダの一覧（AI の頼み）。</summary>
        public static List<MailFolderInfo> FolderList(MailAccount account, out string problem)
        {
            return With(account, validity => CopyFolders(), null, out problem);
        }

        // ---------------------------------------------------------------
        // 1通を読む
        // ---------------------------------------------------------------

        /// <summary>
        /// 1通を読む（手元に .eml があればそれを、無ければ PST から組み立てて .eml と .txt を置く）。validity が今の PST と違えば読まない。
        /// 読めなかった添付があれば、メールは返すが手元に置かず、problem にそのことを書く（Missing）。
        /// </summary>
        public static MimeMessage Read(MailAccount account, string store, string fullName, uint uid, uint validity, out string problem)
        {
            var dir = MailStore.FolderPath(store, account, fullName);
            var read = With(account, current =>
            {
                if (validity != 0 && validity != current) throw new PstProblem(Changed);
                var eml = MailStore.EmlPath(dir, current, uid);
                MimeMessage message = null;
                if (File.Exists(eml))
                {
                    try
                    {
                        message = MimeMessage.Load(eml);
                    }
                    catch (Exception)
                    {
                        message = null;
                    }
                }
                if (message == null)
                {
                    var list = Entries(fullName);
                    if (list == null) throw new PstProblem("PST ファイルにフォルダ「" + fullName + "」がありません");
                    if (uid < 1 || uid > list.Count) throw new PstProblem("このメールは PST ファイルにありません。フォルダを押して読み直してください");
                    message = list[(int)uid - 1].Load();
                    if (IsPartial(message)) return message;   // 欠けたメールは手元に置かない（前に置いた .txt も無い。.eml が無ければ書かないので）
                    try
                    {
                        SafeFile.Write(eml, stream => message.WriteTo(stream));
                    }
                    catch (Exception)
                    {
                    }
                }
                try
                {
                    if (File.Exists(eml)) SafeFile.WriteAllText(MailStore.TextPath(dir, current, uid), MailClient.Describe(message), new UTF8Encoding(false));
                }
                catch (Exception)
                {
                }
                return message;
            }, null, out problem);
            var missing = MissingText(read);
            if (missing != null) problem = "PST ファイルから読めなかったもの: " + missing + "（本文とほかの添付は読めています）。このメールは手元に貯めないので、次に開くと読み直します";
            return read;
        }

        /// <summary>一覧に出す本文の頭（読めたものは index.json にも書く。読めないものは空の文字）。</summary>
        public static Dictionary<uint, string> Previews(MailAccount account, string store, string fullName, uint validity, List<uint> uids, out string problem)
        {
            var dir = MailStore.FolderPath(store, account, fullName);
            var found = With(account, current =>
            {
                var result = new Dictionary<uint, string>();
                if (validity != current) return result;
                var list = Entries(fullName);
                if (list == null) return result;
                foreach (var uid in uids.Distinct())
                {
                    if (uid < 1 || uid > list.Count) continue;
                    string text;
                    try
                    {
                        text = PlainBody(list[(int)uid - 1]);
                    }
                    catch (Exception)
                    {
                        text = string.Empty;
                    }
                    text = MailClient.Line(text.Replace("\r", " ").Replace("\n", " ")).Trim();
                    while (text.Contains("  ")) text = text.Replace("  ", " ");
                    result[uid] = text.Length > MailClient.PreviewLength ? text.Substring(0, MailClient.PreviewLength) : text;
                }
                return result;
            }, new Dictionary<uint, string>(), out problem);
            if (found.Count > 0)
            {
                try
                {
                    MailStore.Change(dir, index =>
                    {
                        if (index.UidValidity != validity) return;
                        foreach (var item in index.Messages)
                        {
                            string text;
                            if (found.TryGetValue(item.Uid, out text)) item.Preview = text;
                        }
                    });
                }
                catch (Exception)
                {
                }
            }
            return found;
        }

        private static string PlainBody(PstEntry entry)
        {
            var body = entry.Body != null ? entry.Body() ?? string.Empty : string.Empty;
            return body.IndexOf('<') >= 0 && body.IndexOf('>') > 0 && (body.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 || body.IndexOf("<body", StringComparison.OrdinalIgnoreCase) >= 0 || body.IndexOf("<div", StringComparison.OrdinalIgnoreCase) >= 0)
                ? MailClient.HtmlToText(body)
                : body;
        }

        // ---------------------------------------------------------------
        // 探す
        // ---------------------------------------------------------------

        private static bool Has(string text, string part)
        {
            return !string.IsNullOrEmpty(text) && text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 条件で探す（MailClient.Search・SearchFor と同じ働き）。text は件名・差出人・宛先・CC・本文のどれか、from は差出人、subject は件名に含む。
        /// since・until は日付（until の日も含む）。付けた条件を全部満たすメールを、フォルダごとに新しい順に limit 通まで。
        /// 本文まで見るので、大きな PST では時間がかかる。stop が true を返したら途中でやめて null（problem に「やめました」。錠を早く手放し、ほかの PST の操作を待たせない）。
        /// progress には見た通数を、100 通ごとと終わりに渡す（画面の「探しています…」に出す。2026-12-10。利用者の指摘: PST を探したら固まった）。
        /// </summary>
        public static List<MailHit> Search(MailAccount account, List<MailFolderInfo> folders, string text, string from, string subject, DateTime? since, DateTime? until, int limit, out string problem,
                                           Func<bool> stop = null, Action<int> progress = null, string store = null)
        {
            return With(account, validity =>
            {
                var stars = LoadStars(store, account);   // store が無ければ（スターを知らなければ）付けない
                var hits = new List<MailHit>();
                var seen = 0;
                var bodies = 0;
                var path = _path;
                foreach (var info in folders.Where(item => item.Selectable))
                {
                    if (stop != null && stop()) throw new PstProblem(Stopped);
                    var list = Entries(info.FullName);
                    if (list == null) continue;
                    var found = new List<MailHit>();
                    var starKeys = StarKeys(stars, info.FullName);
                    var order = Enumerable.Range(0, list.Count).OrderByDescending(i => list[i].Date ?? DateTime.MinValue).ThenByDescending(i => i);
                    foreach (var i in order)
                    {
                        if (stop != null && stop()) throw new PstProblem(Stopped);
                        seen++;
                        if (progress != null && seen % 100 == 0) progress(seen);
                        var entry = list[i];
                        if (!string.IsNullOrEmpty(from) && !Has(entry.From, from)) continue;
                        if (!string.IsNullOrEmpty(subject) && !Has(entry.Subject, subject)) continue;
                        if (since.HasValue && (!entry.Date.HasValue || entry.Date.Value.ToLocalTime().Date < since.Value.Date)) continue;
                        if (until.HasValue && (!entry.Date.HasValue || entry.Date.Value.ToLocalTime().Date > until.Value.Date)) continue;
                        if (!string.IsNullOrEmpty(text) && !Has(entry.Subject, text) && !Has(entry.From, text) && !Has(entry.To, text) && !Has(entry.Cc, text))
                        {
                            if (bodies >= ReopenAfter)
                            {
                                // 読んだ中身を手放す（同じファイル・同じ世代なので、並びと番号は変わらない）。
                                // 探している途中でファイルが変わっていたら、開き直すと並びが違うので、ここでやめる（番号の取り違え・範囲の外を避ける。2026-12-10 のレビュー）
                                if (stop != null && stop()) throw new PstProblem(Stopped);
                                if (Validity(path) != validity) throw new PstProblem(Changed);
                                Open(path, validity);
                                bodies = 0;
                                list = Entries(info.FullName);
                                if (list == null || i >= list.Count) throw new PstProblem(Changed);
                                entry = list[i];
                            }
                            bodies++;
                            string body;
                            try
                            {
                                body = PlainBody(entry);
                            }
                            catch (Exception)
                            {
                                body = null;
                            }
                            if (!Has(body, text)) continue;
                        }
                        found.Add(new MailHit { Account = account.Name, Folder = info.FullName, FolderName = info.Name, UidValidity = validity, Item = ItemOf(entry, (uint)(i + 1), validity, starKeys.Contains(StarKey(entry, (uint)(i + 1)))) });
                        if (found.Count >= limit) break;
                    }
                    hits.AddRange(found);
                }
                if (progress != null) progress(seen);
                return hits.OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
            }, null, out problem);
        }
    }
}
