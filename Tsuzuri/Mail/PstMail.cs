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
        /// <summary>中のメールを 1 通ずつ（Messages と同じ並び。区切って読むときに使う。無ければ Messages で一度に読む）。PstMail の錠の中（か、写しを作る裏の仕事の中）で進める。</summary>
        public Func<IEnumerable<PstEntry>> Rows;
    }

    /// <summary>PST の中のメール1通の見出し（一覧に出す分）と、本文を読む仕方。</summary>
    public sealed class PstEntry
    {
        public string Subject;
        /// <summary>
        /// 差出人（MailClient.AddressText と同じ形。「名前 &lt;アドレス&gt;」）。読む仕方 <see cref="Details"/> があれば、初めて使うときに読む。宛先・CC も同じ形でカンマで並べる。
        /// </summary>
        public string From
        {
            get { LoadDetails(); return _from; }
            set { _from = value; }
        }
        /// <summary>写しが無いうちの一覧に出す差出人の名前（<see cref="FromNameLoad"/> があれば初めて使うときに読む。無ければ <see cref="From"/>）。</summary>
        public string FromName
        {
            get
            {
                var load = FromNameLoad;
                if (load != null)
                {
                    FromNameLoad = null;
                    try
                    {
                        _fromName = load();
                    }
                    catch (Exception)
                    {
                        _fromName = null;
                    }
                }
                return !string.IsNullOrEmpty(_fromName) ? _fromName : From;
            }
            set { _fromName = value; }
        }
        /// <summary>
        /// 差出人の名前を読む仕方。PST のフォルダの一覧の表に無く、1 通ずつ PST から読み直すので（数万通のフォルダで 1 通 1 ミリ秒ほど。2026-12-14 の PST Viewer の時間の記録）、
        /// 写しが無いうちの一覧では、出す行の分だけ読む。読んだら null にする。PstMail の錠の中だけで使う。
        /// </summary>
        public Func<string> FromNameLoad;
        /// <summary>Message-ID（差出人と一緒に、初めて使うときに読む）。</summary>
        public string MessageId
        {
            get { LoadDetails(); return _messageId; }
            set { _messageId = value; }
        }
        /// <summary>
        /// 差出人のアドレスと Message-ID を読む仕方。PST のフォルダの一覧の表に無い項目は、XstReader が 1 つ読むたびにメールを PST から読み直すので、
        /// 写しが無いうちの一覧では読まず、探す・写しを作る・スターを見分けるときに 1 通 1 回読む（数万通のフォルダで、一覧がいつまでも出なかった。2026-12-14）。
        /// 読んだら null にする。PstMail の錠の中（か、写しを作る裏の仕事の中）だけで使う。
        /// </summary>
        public Func<Tuple<string, string>> Details;
        private string _from;
        private string _fromName;
        private string _messageId;

        private void LoadDetails()
        {
            var load = Details;
            if (load == null) return;
            Details = null;
            try
            {
                var pair = load();
                _from = pair.Item1;
                _messageId = pair.Item2;
            }
            catch (Exception)
            {
                _from = _from ?? string.Empty;
            }
        }
        /// <summary>宛先（読む仕方 <see cref="Recipients"/> があれば、初めて使うときに読む）。</summary>
        public string To
        {
            get { LoadRecipients(); return _to; }
            set { _to = value; }
        }
        /// <summary>CC（宛先と同じく、初めて使うときに読む）。</summary>
        public string Cc
        {
            get { LoadRecipients(); return _cc; }
            set { _cc = value; }
        }
        /// <summary>
        /// 宛先と CC を読む仕方（PST の宛先の表を読むのは 1 通 1 ミリ秒ほどかかり、数万通のフォルダでは一覧を作るだけで何十秒もかかったので、使うときまで読まない。2026-12-13）。
        /// 読んだら null にする。PstMail の錠の中（か、写しを作る裏の仕事の中）だけで使う。
        /// </summary>
        public Func<Tuple<string, string>> Recipients;
        private string _to;
        private string _cc;

        private void LoadRecipients()
        {
            var load = Recipients;
            if (load == null) return;
            Recipients = null;
            try
            {
                var pair = load();
                _to = pair.Item1;
                _cc = pair.Item2;
            }
            catch (Exception)
            {
                _to = string.Empty;
                _cc = string.Empty;
            }
        }
        public DateTime? Date;
        public bool Read;
        /// <summary>Outlook の旗（<see cref="FlaggedLoad"/> があれば初めて使うときに読む。一覧の表に無いので、一覧を作るときは読まない）。</summary>
        public bool Flagged
        {
            get
            {
                var load = FlaggedLoad;
                if (load != null)
                {
                    FlaggedLoad = null;
                    try
                    {
                        _flagged = load();
                    }
                    catch (Exception)
                    {
                        _flagged = false;
                    }
                }
                return _flagged;
            }
            set { _flagged = value; }
        }
        public Func<bool> FlaggedLoad;
        private bool _flagged;
        public bool Attached;
        public long Size;
        /// <summary>1通を MIME の形に組み立てる（本文・添付を PST から読む）。</summary>
        public Func<MimeMessage> Load;
        /// <summary>本文の文字（探すのと、一覧の本文の頭に使う。PST の文字だけの本文があればそれ、無ければ HTML（タグを除く前のまま）か RTF から）。</summary>
        public Func<string> Body;
        /// <summary>写し（PstCache）から作ったもの（本文は写しの文字で、PST を読まない。写しを作るときに本文を読めなかったメールだけは、本文を PST から読む）。</summary>
        public bool Cached;
        /// <summary>
        /// 本文（<see cref="Body"/>）が、もう文字にしたもの（写しの本文）。探す・本文の頭で、もう一度 HTML として読まない
        /// （2026-12-14 のレビュー。前は写しの文字に残る「&lt;div …&gt;」などの字をタグとして消し、写しができる前は見つかったメールが見つからなくなった）。
        /// </summary>
        public bool BodyIsText;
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
        /// <summary>
        /// 画面や AI からの頼みを待っている・している数。写しを作る裏の仕事は、これが 0 になるまで待つ
        /// （同じ PST を同じときに読むと、どちらも遅くなる。2026-12-14）。
        /// </summary>
        private static int _asking;

        private static T With<T>(MailAccount account, Func<uint, T> work, T failed, out string problem)
        {
            System.Threading.Interlocked.Increment(ref _asking);
            try
            {
                return WithLock(account, work, failed, out problem);
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _asking);
            }
        }

        private static T WithLock<T>(MailAccount account, Func<uint, T> work, T failed, out string problem)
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
            _held = 0;
            BuildFolders();
        }

        /// <summary>
        /// 探す途中で読んだ本文の重さ（<see cref="Held"/>）がこれを超えたら、PST を開き直す（読む部品 XstReader は、読んだメールの中身を手放さないので、
        /// 大きな PST の本文を全部探すとメモリが何 GB にもなった。2026-12-10。利用者の指摘: PST を探したら固まった。試験は小さくする）。
        /// 前は 2000 通ごとに開き直していたが、開き直すたびにフォルダの一覧（宛先を読むので 1 通 1 ミリ秒ほど）を作り直すので、
        /// 数万通のフォルダでは開き直しだけで何分もかかった。文字だけの本文はほとんどメモリを使わないので、通数でなく重さで決める（2026-12-13）。
        /// </summary>
        public static long ReopenBytes = 512L * 1024 * 1024;

        /// <summary>今の PST を開いてから、探すために読んだ本文の重さ（<see cref="Held"/> の和。開き直すと 0）。</summary>
        private static long _held;

        /// <summary>本文を 1 通読んだあとに XstReader が持ち続けるメモリの見積もり（見本の PST で、文字の 6 倍ほどと、1 通 4KB ほどだった。2026-12-13）。</summary>
        private static long Held(string body)
        {
            return 4096 + (long)(body ?? string.Empty).Length * 6;
        }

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
            foreach (var reading in Readings.Values)
            {
                try
                {
                    reading.Rows.Dispose();
                }
                catch (Exception)
                {
                }
            }
            Readings.Clear();
        }

        /// <summary>手放す（Tsuzuri を閉じるとき。ファイルを開いたままにしない。読み込んだ写しもメモリから外す）。</summary>
        public static void CloseAll()
        {
            lock (Gate)
            {
                Close();
                Caches.Clear();
                // 裏で写しを作っている途中なら、やめさせる（作るために開いた PST を握り続けない。メーラーを閉じたら PST を手放す決まりなので）
                System.Threading.Interlocked.Increment(ref _cacheGeneration);
            }
        }

        // ---------------------------------------------------------------
        // 写し（2026-12-13。利用者の希望: 数万通の PST を探すのが遅いので、一度読んだものを写しておく）
        // 一覧と探すのに使う見出しと本文の文字を、アカウントの手元のフォルダの pst-cache.bin に、縮めて暗号で包んで置く（PstCache）。
        // 写しがあれば、一覧・探す・本文の頭は写しから（PST の宛先・本文を読まない）。メールを開くときだけ PST から組み立てる。
        // 写しは裏で、別に開いた PST から作る（錠を持たないので、作っている間もほかの頼みを待たせない）。PST は Tsuzuri からは書かないので、
        // ファイルが変わらない間は写しと食い違わない。Outlook が書き換えたら（番号の世代が変わったら）、写しは使わずに作り直す。
        // ---------------------------------------------------------------

        /// <summary>写しを裏で読む・作るか（試験は自分で PrepareCache を呼ぶので切る）。</summary>
        public static bool AutoCache = true;

        /// <summary>写しのファイルの名前（アカウントの手元のフォルダの中）。</summary>
        public const string CacheFileName = "pst-cache.bin";

        /// <summary>読み込んだ写し（PST の場所 → 写しと、写しから作ったフォルダのメール）。Gate の中で触る。</summary>
        private static readonly Dictionary<string, CacheState> Caches = new Dictionary<string, CacheState>(StringComparer.OrdinalIgnoreCase);

        private sealed class CacheState
        {
            public PstCacheData Data;
            public readonly Dictionary<string, IList<PstEntry>> Lists = new Dictionary<string, IList<PstEntry>>(StringComparer.Ordinal);
        }

        /// <summary>手放した回数（CloseAll で増える。裏で写しを作っている途中で増えたら、やめて使わない）。</summary>
        private static int _cacheGeneration;

        /// <summary>裏で写しを読んでいる・作っている PST の場所（CacheWork の錠の中で触る）。</summary>
        private static readonly HashSet<string> CacheWork = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static string CacheFile(string store, MailAccount account)
        {
            return Path.Combine(MailStore.AccountFolder(store, account), CacheFileName);
        }

        /// <summary>今の PST の写しのフォルダのメール（写しが無い・古い・そのフォルダが無ければ null）。Gate の中で呼ぶ。</summary>
        private static IList<PstEntry> CachedEntries(string fullName)
        {
            CacheState state;
            if (_path == null || !Caches.TryGetValue(_path, out state) || state.Data.Validity != _validity) return null;
            IList<PstEntry> list;
            if (state.Lists.TryGetValue(fullName, out list)) return list;
            List<PstCacheEntry> entries;
            if (!state.Data.Folders.TryGetValue(fullName, out entries)) return null;
            var made = new List<PstEntry>(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var index = i;
                var count = entries.Count;
                var text = entry.Text;
                made.Add(new PstEntry
                {
                    Subject = entry.Subject,
                    From = entry.From,
                    To = entry.To,
                    Cc = entry.Cc,
                    MessageId = entry.MessageId,
                    Date = entry.Date,
                    Read = entry.Read,
                    Flagged = entry.Flagged,
                    Attached = entry.Attached,
                    Size = entry.Size,
                    // 写しを作るときに本文を読めなかったメール（Text が null）は、本文を PST から読む（2026-12-14 のレビュー。前は空の本文を写しに入れ、本文の語で見つからなくなった）
                    Body = text != null ? (Func<string>)(() => text) : () =>
                    {
                        var real = PstEntries(fullName);
                        if (real == null || real.Count != count) throw new PstProblem(Changed);
                        return real[index].Body != null ? real[index].Body() : null;
                    },
                    BodyIsText = text != null,
                    Cached = true,
                    // 組み立てるのは PST から（同じ世代なので並びは写しと同じ。数が違えば、写しを作ったあとに何か変わったので読まない）
                    Load = () =>
                    {
                        var real = PstEntries(fullName);
                        if (real == null || real.Count != count) throw new PstProblem(Changed);
                        return real[index].Load();
                    },
                });
            }
            state.Lists[fullName] = made;
            return made;
        }

        /// <summary>
        /// 写しが今の PST のものでなければ、裏で読む（ファイルの写しが今の PST のものなら）か作る（一覧を読み直すたびに呼ぶ。読んでいる・作っている間は何もしない）。
        /// </summary>
        public static void EnsureCache(MailAccount account, string store)
        {
            if (!AutoCache || string.IsNullOrEmpty(store) || account == null || !account.IsPst) return;
            var path = account.Pst;
            var validity = Validity(path);
            if (validity == 0) return;
            lock (Gate)
            {
                CacheState state;
                if (Caches.TryGetValue(path, out state))
                {
                    if (state.Data.Validity == validity) return;
                    Caches.Remove(path);   // 古い世代の写しはメモリから外す
                }
            }
            lock (CacheWork)
            {
                if (!CacheWork.Add(path)) return;
            }
            var generation = System.Threading.Volatile.Read(ref _cacheGeneration);
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    PrepareCache(account, store, () => System.Threading.Volatile.Read(ref _cacheGeneration) != generation);
                }
                catch (Exception)
                {
                    // 写しは無くても動く（次に一覧を読み直したときにまた試す）
                }
                finally
                {
                    lock (CacheWork) CacheWork.Remove(path);
                }
            });
        }

        /// <summary>
        /// 写しを用意する（ファイルの写しが今の PST のものなら読み、違えば PST から作って書く）。用意できたら true。stop が true を返したら作るのをやめる。
        /// 錠を持たずに、別に開いた PST から読むので、作っている間もほかの頼みを待たせない（時間がかかる。裏で呼ぶ）。
        /// </summary>
        public static bool PrepareCache(MailAccount account, string store, Func<bool> stop = null)
        {
            var path = account.Pst;
            var file = CacheFile(store, account);
            var validity = Validity(path);
            var identity = PstCache.Identity(path);
            if (validity == 0 || identity == null) return false;
            var data = PstCache.Load(file);
            if (data == null || data.Validity != validity || data.Identity != identity)
            {
                data = BuildCache(path, validity, identity, stop);
                if (data == null) return false;
                try
                {
                    PstCache.Save(file, data);
                }
                catch (Exception)
                {
                    // 書けなくても、この起動の間はメモリの写しを使う
                }
            }
            lock (Gate)
            {
                if (stop != null && stop()) return false;   // 読み込んでいる間にメーラーを閉じた
                Caches[path] = new CacheState { Data = data };
            }
            return true;
        }

        /// <summary>PST を別に開いて、全部のメールの見出しと本文の文字を読む（途中でファイルが変わった・やめたら null）。</summary>
        private static PstCacheData BuildCache(string path, uint validity, string identity, Func<bool> stop)
        {
            IPstSource source = null;
            try
            {
                source = Opener(path);
                var layout = Layout(source);
                var data = new PstCacheData { Validity = validity, Identity = identity };
                long held = 0;
                foreach (var folder in layout.Folders)
                {
                    var list = FolderMessages(layout, folder.FullName, stop);
                    var entries = new List<PstCacheEntry>(list.Count);
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (stop != null && stop()) return null;
                        // 画面や AI の頼みがあれば、先に通す
                        while (System.Threading.Volatile.Read(ref _asking) > 0)
                        {
                            if (stop != null && stop()) return null;
                            System.Threading.Thread.Sleep(50);
                        }
                        if (held >= ReopenBytes)
                        {
                            // 読んだ中身を手放す（同じ世代なら並びは同じ）
                            source.Dispose();
                            source = null;
                            if (Validity(path) != validity) return null;
                            source = Opener(path);
                            layout = Layout(source);
                            held = 0;
                            var again = FolderMessages(layout, folder.FullName, stop);
                            if (again.Count != list.Count) return null;
                            list = again;
                        }
                        var entry = list[i];
                        string text;
                        try
                        {
                            var raw = RawBody(entry);
                            held += Held(raw);
                            text = PlainText(raw);
                        }
                        catch (Exception)
                        {
                            // 読めなかった本文は「分からない」（null）にしておき、探すときに PST から読む（空の本文にすると、写しがある間ずっと本文の語で見つからない）
                            held += Held(null);
                            text = null;
                        }
                        entries.Add(new PstCacheEntry
                        {
                            Subject = entry.Subject,
                            From = entry.From,
                            To = entry.To,
                            Cc = entry.Cc,
                            MessageId = entry.MessageId,
                            Date = entry.Date,
                            Read = entry.Read,
                            Flagged = entry.Flagged,
                            Attached = entry.Attached,
                            Size = entry.Size,
                            Text = text,
                        });
                    }
                    data.Folders[folder.FullName] = entries;
                }
                // 作っている間にファイルが変わっていたら使わない
                return Validity(path) == validity && PstCache.Identity(path) == identity ? data : null;
            }
            finally
            {
                if (source != null)
                {
                    try
                    {
                        source.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        /// <summary>写しを作るときのフォルダのメール（読んでいる途中でも、区切りごとに画面や AI の頼みを待つ）。</summary>
        private static IList<PstEntry> FolderMessages(PstLayout layout, string fullName, Func<bool> stop)
        {
            PstNode node;
            if (!layout.Nodes.TryGetValue(fullName, out node)) return new List<PstEntry>();
            if (node.Rows == null) return node.Messages != null ? node.Messages() ?? new List<PstEntry>() : new List<PstEntry>();
            var list = new List<PstEntry>();
            foreach (var entry in node.Rows())
            {
                list.Add(entry);
                if (list.Count % 500 == 0) WaitAsking(stop);
            }
            return list;
        }

        /// <summary>画面や AI の頼みがあれば、済むまで待つ（写しを作る裏の仕事から）。</summary>
        private static void WaitAsking(Func<bool> stop)
        {
            while (System.Threading.Volatile.Read(ref _asking) > 0 && (stop == null || !stop())) System.Threading.Thread.Sleep(50);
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
            var layout = Layout(_source);
            _nodes = layout.Nodes;
            _folders = layout.Folders;
        }

        /// <summary>PST のメールのフォルダの並び（名前 → フォルダと、木の順の一覧）。</summary>
        private sealed class PstLayout
        {
            public readonly Dictionary<string, PstNode> Nodes = new Dictionary<string, PstNode>(StringComparer.Ordinal);
            public readonly List<MailFolderInfo> Folders = new List<MailFolderInfo>();
        }

        /// <summary>開いた PST のフォルダを並べる（BuildFolders と、写しを作る裏の仕事が同じ名前にするよう、開いている PST に頼らない）。</summary>
        private static PstLayout Layout(IPstSource source)
        {
            var layout = new PstLayout();
            var top = (source.Root != null ? source.Root.Children : new List<PstNode>()).Where(node => !SystemFolders.Contains(node.Name ?? string.Empty) && IsMail(node)).ToList();
            // メールの入れ物（Outlook の「Outlook データ ファイルのトップ」「個人用フォルダーの最上位」）。根の横には、名前の決まっていない仕組みのフォルダが並ぶことがある
            // （日本語の Outlook の「検索ルート」など）ので、受信トレイ・送信済みのような役の名前の子をいちばん多く持つものを選ぶ。役の名前の子が無ければ、1 つだけの入れ物を開く
            var container = top.Any(node => RoleOf(node.Name) != null) ? null : top
                               .Select(node => new { node, roles = node.Children.Count(child => IsMail(child) && RoleOf(child.Name) != null) })
                               .Where(item => item.roles > 0).OrderByDescending(item => item.roles).Select(item => item.node).FirstOrDefault();
            if (container != null) top = container.Children.Where(IsMail).ToList();
            while (top.Count == 1 && top[0].Count == 0 && top[0].Children.Count > 0) top = top[0].Children.Where(IsMail).ToList();
            var ordered = top.Select((node, index) => new { node, index, role = RoleOf(node.Name) })
                             .OrderBy(item => RoleOrder(item.role)).ThenBy(item => item.index).Select(item => item.node).ToList();
            Add(layout, ordered, string.Empty, 0);
            return layout;
        }

        private static void Add(PstLayout layout, List<PstNode> nodes, string parent, int depth)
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
                layout.Nodes[fullName] = node;
                layout.Folders.Add(new MailFolderInfo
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
                Add(layout, node.Children, fullName, depth + 1);
            }
        }

        /// <summary>フォルダのメール。今の PST の写しがあれば写しから（宛先・本文を PST から読まない）、無ければ PST から。</summary>
        private static IList<PstEntry> Entries(string fullName)
        {
            return CachedEntries(fullName) ?? PstEntries(fullName);
        }

        /// <summary>フォルダのメール（PST から。メールを組み立てるのはこちら）。</summary>
        private static IList<PstEntry> PstEntries(string fullName)
        {
            IList<PstEntry> list;
            if (Lists.TryGetValue(fullName, out list)) return list;
            if (_nodes == null || !_nodes.ContainsKey(fullName)) return null;
            while (ReadSome(fullName) >= 0)
            {
            }
            return Lists[fullName];
        }

        /// <summary>一覧を一度に読む通数（区切りごとに錠を手放し、ほかの頼み（ほかのフォルダ・メールを開く）を待たせない）。</summary>
        public const int ListChunk = 1000;

        /// <summary>読みかけのフォルダ（同じフォルダの頼みは、続きから読む。PST を開き直したら捨てる）。Gate の中で触る。</summary>
        private static readonly Dictionary<string, FolderReading> Readings = new Dictionary<string, FolderReading>(StringComparer.Ordinal);

        private sealed class FolderReading
        {
            public IEnumerator<PstEntry> Rows;
            public readonly List<PstEntry> List = new List<PstEntry>();
        }

        /// <summary>
        /// フォルダのメールを ListChunk 通まで読み進める。読み終えたら Lists に置いて -1、まだなら読んだ通数を返す。Gate の中で呼ぶ（フォルダがあること）。
        /// 大きなフォルダを一度に読むと、その間ずっと錠を持ち、ほかのフォルダを押してもメールを開いても待たされた（2026-12-14。PST Viewer の時間の記録で 70 秒）。
        /// </summary>
        private static int ReadSome(string fullName)
        {
            if (Lists.ContainsKey(fullName)) return -1;
            var node = _nodes[fullName];
            if (node.Rows == null)
            {
                Lists[fullName] = node.Messages != null ? node.Messages() ?? new List<PstEntry>() : new List<PstEntry>();
                return -1;
            }
            FolderReading reading;
            if (!Readings.TryGetValue(fullName, out reading))
            {
                reading = new FolderReading { Rows = node.Rows().GetEnumerator() };
                Readings[fullName] = reading;
            }
            for (var n = 0; n < ListChunk; n++)
            {
                if (!reading.Rows.MoveNext())
                {
                    reading.Rows.Dispose();
                    Readings.Remove(fullName);
                    Lists[fullName] = reading.List;
                    return -1;
                }
                reading.List.Add(reading.Rows.Current);
            }
            return reading.List.Count;
        }

        /// <summary>
        /// フォルダのメールを ListChunk 通ずつ読み終える（区切りごとに錠を手放し、<see cref="Reading"/> で知らせる）。写しがあれば読まない。
        /// stop が true を返したら途中でやめる（読んだ所までは残り、次は続きから）。読めなければ false（わけは With の決まりどおり）。
        /// </summary>
        private static bool ReadInChunks(MailAccount account, string fullName, Func<bool> stop)
        {
            while (stop == null || !stop())
            {
                string problem;
                var read = With(account, current => _nodes == null || !_nodes.ContainsKey(fullName) || CachedEntries(fullName) != null ? -1 : ReadSome(fullName), -2, out problem);
                if (read == -2 || problem != null) return false;
                if (read < 0) return true;
                var handler = Reading;
                if (handler != null) handler(fullName, read);
            }
            return false;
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

        /// <summary>
        /// 一覧の 1 行（flagged は Tsuzuri で付けたスター。下の「スター」）。full でなければ、PST の一覧の表にある項目だけで作る
        /// （差出人は無し（null。Refresh が上の NamedRows 通に名前を入れ、残りは出すときに <see cref="Senders"/> で）・宛先と CC と Message-ID も無し。
        /// PST からメールを 1 通ずつ読み直さない。<see cref="MailFolderIndex.Light"/>）。
        /// </summary>
        private static MailItem ItemOf(PstEntry entry, uint uid, uint validity, bool flagged, bool full = true)
        {
            return new MailItem
            {
                Uid = uid,
                Date = entry.Date.HasValue ? entry.Date.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty,
                From = full ? MailClient.Line(entry.From ?? string.Empty) : null,
                To = full ? MailClient.Line(entry.To ?? string.Empty) : string.Empty,
                Cc = full && !string.IsNullOrEmpty(entry.Cc) ? MailClient.Line(entry.Cc) : null,
                Subject = MailClient.Line(entry.Subject ?? string.Empty),
                MessageId = full ? entry.MessageId : null,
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

        /// <summary>
        /// 写しが無いうちの仮の一覧（<see cref="MailFolderIndex.Light"/>）に星を付けるメールの番号: 覚えの番号（同じ世代）のメールの鍵を確かめたものだけ。
        /// 全部のメールの鍵を作ると Message-ID を PST から 1 通ずつ読み、数万通のフォルダで一覧がいつまでも出ないため（2026-12-14）。
        /// 同じ鍵のほかのメール・世代の変わったメールの星は、写しから全部の項目の一覧を作り直すときに付く。
        /// </summary>
        private static HashSet<uint> StarUids(List<StarRecord> stars, string folder, IList<PstEntry> list, uint validity)
        {
            var uids = new HashSet<uint>();
            foreach (var record in stars ?? new List<StarRecord>())
                if (record.Folder == folder && record.Validity == validity && record.Uid >= 1 && record.Uid <= list.Count && StarKey(list[(int)record.Uid - 1], record.Uid) == record.Key)
                    uids.Add(record.Uid);
            return uids;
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
                // 写しが無いうちは、選んだメールだけ（全部のメールの鍵を作ると、Message-ID を PST から 1 通ずつ読む。同じ鍵のほかのメールは、写しから一覧を作り直すときに合う）
                if (list.Count > 0 && !list[0].Cached) return new HashSet<uint>(uids);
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
            EnsureCache(account, store);
            string problem;
            // 開いているフォルダは、先に区切って読む（錠を長く持たない。写しがあれば読まない）
            HashSet<string> toRead;
            if (sync != null && sync.TryGetValue(account.Name, out toRead))
                foreach (var name in toRead)
                    if (!ReadInChunks(account, name, null)) break;
            var folders = With(account, validity =>
            {
                var stars = LoadStars(store, account);
                HashSet<string> wanted;
                if (sync != null && sync.TryGetValue(account.Name, out wanted))
                    foreach (var name in wanted)
                    {
                        var list = Entries(name);
                        if (list == null) continue;
                        // 写しがあれば全部の項目で、無ければ PST の一覧の表にある項目だけで作る（Light。写しができたら次の読み直しで作り直す）
                        var full = list.Count == 0 || list[0].Cached;
                        var dir = MailStore.FolderPath(store, account, name);
                        MailFolderIndex index = null;
                        Local("手元の一覧を読めません", () => index = MailStore.Load(dir));
                        if (index.UidValidity == validity && index.Messages.Count == list.Count && !(index.Light && full))
                        {
                            // 作り直さないときも、星はスターの覚えに合わせる（覚えが一時的に読めない間に作り直した一覧に、星が戻らなかった。2026-12-10 のレビュー）
                            if (stars == null) continue;
                            // 写しが無いうちは、全部のメールの鍵（Message-ID を PST から 1 通ずつ読む）を作らない。仮の一覧は覚えの番号で、全部の項目の一覧は写しができてから合わせる
                            if (!full && !index.Light) continue;
                            var marked = StarKeys(stars, name);
                            var light = full ? null : StarUids(stars, name, list, validity);
                            Func<MailItem, bool> want = item => light != null ? light.Contains(item.Uid)
                                : marked.Count > 0 && item.Uid >= 1 && item.Uid <= list.Count && marked.Contains(StarKey(list[(int)item.Uid - 1], item.Uid));
                            if (index.Messages.All(item => item.Flagged == want(item))) continue;
                            Local("手元の一覧を書けません", () => MailStore.Change(dir, latest =>
                            {
                                if (latest.UidValidity != validity) return;
                                foreach (var item in latest.Messages) item.Flagged = want(item);
                            }));
                            continue;
                        }
                        Local("手元の一覧を消せません", () => MailStore.Clear(dir));
                        index = new MailFolderIndex { UidValidity = validity, Messages = new List<MailItem>(), Light = !full };
                        var keys = StarKeys(stars, name);
                        var lightStars = full ? null : StarUids(stars, name, list, validity);
                        for (var i = 0; i < list.Count; i++)
                        {
                            var uid = (uint)(i + 1);
                            var flagged = lightStars != null ? lightStars.Contains(uid) : keys.Count > 0 && keys.Contains(StarKey(list[i], uid));
                            var item = ItemOf(list[i], uid, validity, flagged, full);
                            item.UidValidity = 0;   // index.json には書かない（一覧に出すときに付ける）
                            index.Messages.Add(item);
                        }
                        Sort(index);
                        if (!full)
                            foreach (var item in index.Messages.Take(NamedRows))
                                item.From = MailClient.Line(list[(int)item.Uid - 1].FromName ?? string.Empty);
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

        /// <summary>写しが無いうちの手元の一覧で、作るときに差出人を読む通数（新しい順の上から。残りは出すときに <see cref="Senders"/> で）。</summary>
        public const int NamedRows = 100;

        /// <summary>大きなフォルダを区切って読んでいる途中（フォルダの FullName・読んだ通数）。錠の外で、裏のスレッドから呼ぶ。</summary>
        public static event Action<string, int> Reading;

        /// <summary>一覧に出すメールの差出人の名前（読めたものは index.json にも書く）。</summary>
        public static Dictionary<uint, string> Senders(MailAccount account, string store, string fullName, uint validity, List<uint> uids, out string problem)
        {
            var found = With(account, current =>
            {
                var result = new Dictionary<uint, string>();
                if (validity != current) return result;
                var list = Entries(fullName);
                if (list == null) return result;
                foreach (var uid in uids.Distinct())
                    if (uid >= 1 && uid <= list.Count) result[uid] = MailClient.Line(list[(int)uid - 1].FromName ?? string.Empty);
                return result;
            }, new Dictionary<uint, string>(), out problem);
            if (found.Count > 0)
            {
                try
                {
                    MailStore.Change(MailStore.FolderPath(store, account, fullName), index =>
                    {
                        if (index.UidValidity != validity) return;
                        foreach (var item in index.Messages)
                        {
                            string name;
                            if (item.From == null && found.TryGetValue(item.Uid, out name)) item.From = name;
                        }
                    });
                }
                catch (Exception)
                {
                    // 手元の一覧に書けなくても、画面には出す（次は読み直す）
                }
            }
            return found;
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
            return TextOf(entry, RawBody(entry));
        }

        /// <summary>本文を探す・本文の頭に使う文字にする（写しの本文はもう文字なので、そのまま）。</summary>
        private static string TextOf(PstEntry entry, string raw)
        {
            return entry.BodyIsText ? raw : PlainText(raw);
        }

        private static string RawBody(PstEntry entry)
        {
            return entry.Body != null ? entry.Body() ?? string.Empty : string.Empty;
        }

        private static string PlainText(string body)
        {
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

        /// <summary>一度に錠を持って見る通数（探している間も、メールを開く・本文の頭などのほかの頼みを長く待たせないように、区切って錠を手放す。2026-12-13）。</summary>
        private const int SearchChunk = 50;

        /// <summary>
        /// 条件で探す（MailClient.Search・SearchFor と同じ働き）。text は件名・差出人・宛先・CC・本文のどれか、from は差出人、subject は件名に含む。
        /// words を渡せば text の代わりに、その語の全部を（語ごとに別の項目でもよい）含むメール（画面の検索。MailSearchWords。2026-12-14）。
        /// since・until は日付（until の日も含む）。付けた条件を全部満たすメールを、フォルダごとに新しい順に limit 通まで。
        /// 本文まで見るので、大きな PST では時間がかかる。stop が true を返したら途中でやめて null（problem に「やめました」）。
        /// progress には見た通数を、100 通ごとと終わりに渡す（画面の「探しています…」に出す。2026-12-10。利用者の指摘: PST を探したら固まった）。
        /// found には、見つけたメールを見つけた順に、区切りごとに渡す（画面の一覧に足していく。2026-12-13。利用者の希望: 探しながら、見つかったメールを読みたい）。
        /// 錠は <see cref="SearchChunk"/> 通ごとに手放すので、探している間も同じ PST のメールを開ける。progress・found は錠の外で呼ぶ。
        /// 区切りの間にファイルが変わったら、そこでやめて「変わりました」と言う（番号の取り違えを避ける）。返すのは全部の当たり（新しい順）。
        /// </summary>
        public static List<MailHit> Search(MailAccount account, List<MailFolderInfo> folders, string text, string from, string subject, DateTime? since, DateTime? until, int limit, out string problem,
                                           Func<bool> stop = null, Action<int> progress = null, string store = null, Action<List<MailHit>> found = null, IList<string> words = null)
        {
            // 探す語: words（画面の検索。全部の語をどれかの項目に含む。2026-12-14）、無ければ text をそのまま1つの語（AI の検索）
            var need = words != null ? words.Where(word => !string.IsNullOrEmpty(word)).ToList() : string.IsNullOrEmpty(text) ? new List<string>() : new List<string> { text };
            uint validity = 0;
            List<StarRecord> stars = null;
            if (!With(account, current =>
            {
                validity = current;
                stars = LoadStars(store, account);   // store が無ければ（スターを知らなければ）付けない
                return true;
            }, false, out problem)) return null;
            var hits = new List<MailHit>();
            var seen = 0;
            var reported = 0;
            foreach (var info in folders.Where(item => item.Selectable))
            {
                if (stop != null && stop())
                {
                    problem = Stopped;
                    return null;
                }
                // まだ読んでいないフォルダは区切って読む（錠を長く持たない）
                ReadInChunks(account, info.FullName, stop);
                if (stop != null && stop())
                {
                    problem = Stopped;
                    return null;
                }
                // フォルダの並び（新しい順）を先に決める。番号は PST の中の並びなので、区切って見ても、開き直しても変わらない
                var order = With(account, current =>
                {
                    if (current != validity) throw new PstProblem(Changed);
                    var list = Entries(info.FullName);
                    return list == null ? null : Enumerable.Range(0, list.Count).OrderByDescending(i => list[i].Date ?? DateTime.MinValue).ThenByDescending(i => i).ToList();
                }, null, out problem);
                if (problem != null) return null;
                if (order == null) continue;
                var starKeys = StarKeys(stars, info.FullName);
                var inFolder = 0;
                for (var start = 0; start < order.Count && inFolder < limit; start += SearchChunk)
                {
                    var chunk = With(account, current =>
                    {
                        if (current != validity) throw new PstProblem(Changed);
                        var list = Entries(info.FullName);
                        if (list == null) throw new PstProblem(Changed);
                        var part = new List<MailHit>();
                        var end = Math.Min(order.Count, start + SearchChunk);
                        for (var k = start; k < end && inFolder + part.Count < limit; k++)
                        {
                            if (stop != null && stop()) throw new PstProblem(Stopped);
                            seen++;
                            var i = order[k];
                            if (i >= list.Count) throw new PstProblem(Changed);
                            var entry = list[i];
                            if (!string.IsNullOrEmpty(from) && !Has(entry.From, from)) continue;
                            if (!string.IsNullOrEmpty(subject) && !Has(entry.Subject, subject)) continue;
                            if (since.HasValue && (!entry.Date.HasValue || entry.Date.Value.ToLocalTime().Date < since.Value.Date)) continue;
                            if (until.HasValue && (!entry.Date.HasValue || entry.Date.Value.ToLocalTime().Date > until.Value.Date)) continue;
                            var missing = need.Count == 0 ? need : MailSearchWords.Missing(need, entry.Subject, entry.From, entry.To, entry.Cc);
                            if (missing.Count > 0)
                            {
                                if (!entry.Cached && _held >= ReopenBytes)
                                {
                                    // 読んだ中身を手放す（同じファイル・同じ世代なので、並びと番号は変わらない）。
                                    // 探している途中でファイルが変わっていたら、開き直すと並びが違うので、ここでやめる（番号の取り違え・範囲の外を避ける。2026-12-10 のレビュー）
                                    if (Validity(_path) != validity) throw new PstProblem(Changed);
                                    Open(_path, validity);
                                    list = Entries(info.FullName);
                                    if (list == null || i >= list.Count) throw new PstProblem(Changed);
                                    entry = list[i];
                                }
                                string body;
                                try
                                {
                                    var raw = RawBody(entry);
                                    if (!entry.Cached) _held += Held(raw);
                                    body = TextOf(entry, raw);
                                }
                                catch (Exception)
                                {
                                    if (!entry.Cached) _held += Held(null);
                                    body = null;
                                }
                                if (body == null || MailSearchWords.Missing(missing, body).Count > 0) continue;
                            }
                            part.Add(new MailHit { Account = account.Name, Folder = info.FullName, FolderName = info.Name, UidValidity = validity, Item = ItemOf(entry, (uint)(i + 1), validity, starKeys.Contains(StarKey(entry, (uint)(i + 1)))) });
                        }
                        return part;
                    }, null, out problem);
                    if (chunk == null) return null;
                    inFolder += chunk.Count;
                    hits.AddRange(chunk);
                    if (progress != null && seen / 100 != reported / 100)
                    {
                        reported = seen;
                        progress(seen);
                    }
                    if (found != null && chunk.Count > 0) found(chunk);
                }
            }
            if (progress != null) progress(seen);
            return hits.OrderByDescending(hit => hit.Item.Date, StringComparer.Ordinal).ToList();
        }
    }
}
