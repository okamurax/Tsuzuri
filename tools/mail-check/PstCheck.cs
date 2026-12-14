using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MessageFlags = MailKit.MessageFlags;
using MimeKit;
using Tsuzuri.Mail;

// PST を見るだけのアカウント（Mail/PstMail.cs。2026-12-10）の確かめ。
// 偽の PST の木（IPstSource）を本体の PstMail・MailClient・MailAi にそのまま渡し、フォルダの並び・手元の一覧・読む・探す・本文の頭・AI の頼みと、
// PST に書く操作（既読・移す・消す・送る・下書き・フォルダ）を全部断るか（スターは PST に書かず手元に覚える）、ファイルが変わったら古い番号で読まないかを見る。
// 本物の PST の読み（PstXst.cs・XstReader）は、偽の木では通らない（利用者の PST で確かめる）。RTF を文字にする所（Rtf.ToText）はここで見る。
public static class PstCheck
{
    private sealed class FakePst : IPstSource
    {
        public PstNode Root { get; set; }
        public int Opened;
        public void Dispose() { }
    }

    private static int _loads;
    /// <summary>PST から本文を読んだ数（写しがあれば読まない）。</summary>
    private static int _bodyReads;
    /// <summary>PST から宛先を読んだ数（一覧を作るときは読まない）。</summary>
    private static int _recipientReads;
    /// <summary>PST から差出人のアドレス・Message-ID を読んだ数（一覧を作るときは読まない）。</summary>
    private static int _detailReads;
    /// <summary>PST から差出人の名前を読んだ数（写しが無いうちの一覧では、出す行の分だけ読む）。</summary>
    private static int _nameReads;

    private static PstEntry Entry(string subject, string from, DateTime date, string body, bool read = true, bool html = false)
    {
        return new PstEntry
        {
            Subject = subject,
            FromNameLoad = () =>
            {
                _nameReads++;
                return from;
            },
            Details = () =>
            {
                _detailReads++;
                return Tuple.Create(from, (string)null);
            },
            Recipients = () =>
            {
                _recipientReads++;
                return Tuple.Create("me@example.invalid", string.Empty);
            },
            Date = DateTime.SpecifyKind(date, DateTimeKind.Utc),
            Read = read,
            Size = 100,
            Body = () =>
            {
                _bodyReads++;
                return body;
            },
            Load = () =>
            {
                _loads++;
                var message = new MimeMessage();
                message.From.Add(MailboxAddress.Parse(from));
                message.To.Add(MailboxAddress.Parse("me@example.invalid"));
                message.Subject = subject;
                message.Date = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc));
                var builder = new BodyBuilder();
                if (html) builder.HtmlBody = body;
                else builder.TextBody = body;
                message.Body = builder.ToMessageBody();
                return message;
            },
        };
    }

    private static IEnumerable<PstEntry> BigEntries()
    {
        return Enumerable.Range(1, 2500).Select(n => Entry("件名 " + n, "s" + n + "@example.invalid", new DateTime(2018, 1, 1).AddMinutes(n), "短い本文 #" + n + "#"));
    }

    private static PstNode Folder(string name, string kind, params PstEntry[] entries)
    {
        return new PstNode { Name = name, Class = kind, Count = entries.Length, Unread = entries.Count(entry => !entry.Read), Messages = () => entries.ToList() };
    }

    public static void Run(Checker check, Func<string, string> store)
    {
        // 写しは裏で作らせない（試験は PrepareCache を自分で呼ぶ）。Windows の暗号（DPAPI）は Mac に無いので、元に戻せる偽の包み方にする
        PstMail.AutoCache = false;
        var protect = PstCache.Protect;
        var unprotect = PstCache.Unprotect;
        var sealedCount = 0;
        PstCache.Protect = data =>
        {
            sealedCount++;
            return data.Select(b => (byte)(b ^ 0x5A)).ToArray();
        };
        PstCache.Unprotect = data => data.Select(b => (byte)(b ^ 0x5A)).ToArray();
        var root = store("pst");
        var file = Path.Combine(root, "old.pst");
        File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
        var inbox = Folder("Inbox", "IPF.Note",
            Entry("古い見積もり", "client@example.invalid", new DateTime(2020, 1, 10, 1, 0, 0), "見積もりの本文です"),
            Entry("会議のお知らせ", "boss@example.invalid", new DateTime(2020, 3, 5, 1, 0, 0), "<html><body><p>来週の<b>会議</b>は 10 時から</p></body></html>", false, true),
            Entry("請求書", "billing@example.invalid", new DateTime(2020, 2, 1, 1, 0, 0), "請求書を送ります"));
        var projects = Folder("Projects", "IPF.Note", Entry("案件 A", "a@example.invalid", new DateTime(2019, 5, 1), "A の話"));
        projects.Children.Add(Folder("A/B", "IPF.Note"));
        var top = new PstNode { Name = "Top of Personal Folders", Count = 0 };
        top.Children.Add(Folder("Calendar", "IPF.Appointment", Entry("予定", "x@example.invalid", new DateTime(2020, 1, 1), "予定")));
        top.Children.Add(projects);
        top.Children.Add(Folder("Sent Items", "IPF.Note"));
        top.Children.Add(inbox);
        top.Children.Add(Folder("Projects", "IPF.Note"));
        top.Children.Add(Folder("Deleted Items", "IPF.Note"));
        var pstRoot = new PstNode { Name = "root" };
        pstRoot.Children.Add(new PstNode { Name = "Search Root" });
        pstRoot.Children.Add(top);
        var fake = new FakePst { Root = pstRoot };
        // 通数の多い PST（開き直しの試験）
        var bigFile = Path.Combine(root, "big.pst");
        File.WriteAllBytes(bigFile, new byte[] { 4, 5, 6 });
        var bigRoot = new PstNode { Name = "root" };
        bigRoot.Children.Add(Folder("Inbox", "IPF.Note", BigEntries().ToArray()));
        // 本物（XstReader）と同じく、読むたびに新しい見出しを作る（前に読んだ宛先が残っていると、一覧で宛先を読んだかが分からない）
        bigRoot.Children[0].Messages = () => BigEntries().ToList();
        bigRoot.Children[0].Rows = () => BigEntries();
        var bigFake = new FakePst { Root = bigRoot };
        PstMail.Opener = path =>
        {
            if (Path.GetFileName(path) == "big.pst")
            {
                bigFake.Opened++;
                return bigFake;
            }
            fake.Opened++;
            return fake;
        };
        var account = new MailAccount { Name = "古い PST", Pst = file, Ai = true };
        try
        {
            // フォルダの並び
            var state = MailClient.Refresh(new List<MailAccount> { account }, root, a => "", new Dictionary<string, HashSet<string>> { { "古い PST", new HashSet<string> { "Inbox" } } })[0];
            var names = state.Folders.Select(folder => folder.FullName + "=" + folder.Name + "@" + folder.Depth).ToList();
            check("PST: 仕組みのフォルダ・予定表は出さず、最上位の入れ物の中を一番上にする",
                  state.Problem == null && !names.Any(name => name.Contains("Search Root") || name.Contains("Calendar") || name.Contains("Top of")), string.Join(" | ", names));
            check("PST: 受信トレイ・送信済み・ごみ箱を先に、役の名前で出す", names.Take(3).SequenceEqual(new[] { "Inbox=受信トレイ@0", "Sent Items=送信済み@0", "Deleted Items=ごみ箱@0" }), string.Join(" | ", names));
            check("PST: 子のフォルダ・名前の「/」・同じ名前の兄弟", names.Contains("Projects/A／B=A／B@1") && names.Contains("Projects (2)=Projects (2)@0") && names.IndexOf("Projects/A／B=A／B@1") == names.IndexOf("Projects=Projects@0") + 1, string.Join(" | ", names));
            var inboxInfo = state.Folders.First(folder => folder.FullName == "Inbox");
            check("PST: 未読と通数", inboxInfo.Count == 3 && inboxInfo.Unread == 1);

            // 手元の一覧
            var validity = PstMail.Validity(file);
            var dir = MailStore.FolderPath(root, account, "Inbox");
            var index = MailStore.Load(dir);
            check("PST: 開いたフォルダの手元の一覧（番号は PST の並びの 1 から、新しい順、世代はファイルから）",
                  index.UidValidity == validity && index.Messages.Select(item => item.Uid).SequenceEqual(new uint[] { 2, 3, 1 }) && index.Messages[0].Subject == "会議のお知らせ" && !index.Messages[0].Seen,
                  string.Join(",", index.Messages.Select(item => item.Uid + ":" + item.Subject)));

            // 読む
            _loads = 0;
            bool marked, authFailed;
            string problem;
            var message = MailClient.Read(account, "", root, "Inbox", 1, validity, true, out marked, out authFailed, out problem);
            check("PST: 読める（既読にはしない）", message != null && message.Subject == "古い見積もり" && !marked && problem == null, problem);
            check("PST: 読んだメールを手元に置く（.eml と .txt）", File.Exists(MailStore.EmlPath(dir, validity, 1)) && File.ReadAllText(MailStore.TextPath(dir, validity, 1)).Contains("見積もりの本文です"));
            MailClient.Read(account, "", root, "Inbox", 1, validity, false, out marked, out authFailed, out problem);
            check("PST: 2 回目は手元の写しを使う（PST から組み立て直さない）", _loads == 1, _loads.ToString());
            var none = MailClient.Read(account, "", root, "Inbox", 9, validity, false, out marked, out authFailed, out problem);
            check("PST: 無い番号は読まない", none == null && problem != null && problem.Contains("ありません"), problem);

            // 本文の頭（HTML はタグを除く）
            var previews = MailClient.Previews(account, "", root, "Inbox", validity, new List<uint> { 2 }, out authFailed, out problem);
            string preview;
            check("PST: 本文の頭（HTML はタグを除いた文字）", previews.TryGetValue(2, out preview) && preview.Contains("来週の会議は 10 時から") && !preview.Contains("<"), preview);
            check("PST: 本文の頭を手元の一覧にも書く", MailStore.Load(dir).Messages.First(item => item.Uid == 2).Preview == preview);

            // 探す
            var folders = MailClient.FolderList(account, "", out authFailed, out problem);
            var hits = MailClient.SearchFor(account, "", folders, "会議", null, null, null, null, 50, out authFailed, out problem);
            check("PST: 本文の言葉で探せる（HTML の本文も）", hits != null && hits.Count == 1 && hits[0].Item.Uid == 2 && hits[0].UidValidity == validity, hits == null ? problem : hits.Count.ToString());
            hits = MailClient.SearchFor(account, "", folders, null, "billing", null, null, null, 50, out authFailed, out problem);
            check("PST: 差出人で探せる", hits.Count == 1 && hits[0].Item.Subject == "請求書");
            hits = MailClient.SearchFor(account, "", folders, null, null, null, new DateTime(2020, 2, 1), new DateTime(2020, 2, 28), 50, out authFailed, out problem);
            check("PST: 日付で絞れる（-Until の日も含む）", hits.Count == 1 && hits[0].Item.Subject == "請求書", string.Join(",", hits.Select(hit => hit.Item.Subject)));
            // 探すのをやめる（2026-12-10。利用者の指摘: PST を探したら固まった。本文を全部読み、やめても裏で読み続け、その間ほかの PST の操作も待たされた）
            var asked = 0;
            var stopped = PstMail.Search(account, folders, "見つからない言葉", null, null, null, null, 50, out problem, () => ++asked > 2);
            check("PST: 探すのをやめられる（やめたら途中で返し、わけを言う）", stopped == null && problem != null && problem.Contains("やめ") && asked == 3, (stopped == null ? "null" : stopped.Count.ToString()) + " / " + asked + " / " + problem);
            var seenCounts = new List<int>();
            PstMail.Search(account, folders, "見つからない言葉", null, null, null, null, 50, out problem, null, seen => seenCounts.Add(seen));
            check("PST: 探している途中で、見た通数を知らせる（終わりにも）", seenCounts.Count > 0 && seenCounts.Last() == 4 && problem == null, string.Join(",", seenCounts) + " / " + problem);
            var opensBefore = fake.Opened;
            var reopenBytes = PstMail.ReopenBytes;
            PstMail.ReopenBytes = 1;
            var reopened = PstMail.Search(account, folders, "10 時から", null, null, null, null, 50, out problem);
            PstMail.ReopenBytes = reopenBytes;
            check("PST: 本文を探す途中で開き直しても（読んだ中身を手放す）、同じメールが見つかる", reopened != null && reopened.Count == 1 && reopened[0].Item.Uid == 2 && fake.Opened > opensBefore,
                  (reopened == null ? problem : reopened.Count + "") + " / 開いた " + (fake.Opened - opensBefore));
            // 開き直すのは読んだ本文の重さで（2026-12-13。利用者の指摘: 数万通の PST を探すのが遅い。2000 通ごとに開き直し、そのたびにフォルダの一覧を作り直していた）
            var bigAccount = new MailAccount { Name = "大きな PST", Pst = bigFile, Ai = true };
            var bigFolders = MailClient.FolderList(bigAccount, "", out authFailed, out problem);
            var bigOpens = bigFake.Opened;
            var bigHits = PstMail.Search(bigAccount, bigFolders, "#2500#", null, null, null, null, 50, out problem);
            check("PST: 小さな本文を 2000 通より多く探しても、開き直さない（フォルダの一覧を作り直さない）", bigHits != null && bigHits.Count == 1 && bigHits[0].Item.Uid == 2500 && bigFake.Opened == bigOpens,
                  (bigHits == null ? problem : bigHits.Count + "") + " / 開いた " + (bigFake.Opened - bigOpens));
            // 探している間も錠を手放す（2026-12-13。利用者の希望: 探しながら、見つかったメールを読みたい。前は探し終わるまで PST の錠を持ち、メールを開けなかった）
            var others = new List<bool>();
            PstMail.Search(bigAccount, bigFolders, "見つからない言葉", null, null, null, null, 50000, out problem, null, seen =>
            {
                if (others.Count > 0) return;
                string otherProblem;
                others.Add(System.Threading.Tasks.Task.Run(() => PstMail.FolderList(bigAccount, out otherProblem)).Wait(3000));
            });
            check("PST: 探している途中でも、ほかの頼み（フォルダの一覧）が探し終わるのを待たない", others.Count == 1 && others[0], string.Join(",", others));
            var pieces = new List<int>();
            var allHits = PstMail.Search(bigAccount, bigFolders, "短い本文", null, null, null, null, 50000, out problem, null, null, null, part => pieces.Add(part.Count));
            check("PST: 見つけたメールを区切りごとに、見つけた順に渡す（合わせると全部の結果）", allHits != null && allHits.Count == 2500 && pieces.Count == 50 && pieces.Sum() == 2500,
                  (allHits == null ? problem : allHits.Count + "") + " / " + pieces.Count + " 回");
            PstMail.ReopenBytes = 100 * 1000;
            bigOpens = bigFake.Opened;
            bigHits = PstMail.Search(bigAccount, bigFolders, "#1#", null, null, null, null, 50, out problem);
            PstMail.ReopenBytes = reopenBytes;
            check("PST: 読んだ本文の重さがたまれば開き直し、開き直しても同じメールが見つかる", bigHits != null && bigHits.Count == 1 && bigHits[0].Item.Uid == 1 && bigFake.Opened - bigOpens >= 20,
                  (bigHits == null ? problem : bigHits.Count + "") + " / 開いた " + (bigFake.Opened - bigOpens));
            var changedPieces = 0;
            var changedHits = PstMail.Search(bigAccount, bigFolders, "短い本文", null, null, null, null, 50000, out problem, null, null, null, part =>
            {
                if (changedPieces++ == 0) File.WriteAllBytes(bigFile, new byte[] { 4, 5, 6, 7 });
            });
            check("PST: 探している区切りの間にファイルが変わったら、そこでやめて変わったと言う（番号を取り違えない）", changedHits == null && changedPieces == 1 && problem != null && problem.Contains("変わりました"),
                  (changedHits == null ? "null" : changedHits.Count + "") + " / " + changedPieces + " / " + problem);

            // 一覧を作るときは、PST の一覧の表に無い項目（宛先）を読まない（2026-12-14。利用者の指摘: 数万通の受信トレイの一覧がいつまでも出なかった。1 通ごとに宛先を読んでいた）
            PstMail.CloseAll();
            var bigSync = new Dictionary<string, HashSet<string>> { { "大きな PST", new HashSet<string> { "Inbox" } } };
            var bigDir = MailStore.FolderPath(root, bigAccount, "Inbox");
            _recipientReads = 0;
            _detailReads = 0;
            _nameReads = 0;
            // 大きなフォルダは区切って読み、区切りごとに錠を手放す（2026-12-14。PST Viewer の時間の記録: 12 万通のフォルダを読む間、ほかのフォルダを押しても 70 秒待たされた）
            var readingCounts = new List<int>();
            var othersWhileReading = new List<bool>();
            Action<string, int> onReading = (name, count) =>
            {
                readingCounts.Add(count);
                if (othersWhileReading.Count > 0) return;
                string otherProblem;
                othersWhileReading.Add(System.Threading.Tasks.Task.Run(() => PstMail.FolderList(bigAccount, out otherProblem)).Wait(3000));
            };
            PstMail.Reading += onReading;
            try
            {
                MailClient.Refresh(new List<MailAccount> { bigAccount }, root, a => "", bigSync);
            }
            finally
            {
                PstMail.Reading -= onReading;
            }
            var bigIndex = MailStore.Load(bigDir);
            check("PST: 大きなフォルダは区切って読み、読んでいる途中でもほかの頼み（フォルダの一覧）を待たせない", readingCounts.Count >= 2 && othersWhileReading.Count == 1 && othersWhileReading[0],
                  string.Join(",", readingCounts) + " / " + string.Join(",", othersWhileReading));
            check("PST: 写しが無いうちは、差出人の名前を上から " + PstMail.NamedRows + " 通の分だけ読む（残りは無しにしておく）",
                  _nameReads <= PstMail.NamedRows && bigIndex.Messages.Take(PstMail.NamedRows).All(item => !string.IsNullOrEmpty(item.From)) && bigIndex.Messages.Skip(PstMail.NamedRows).All(item => item.From == null),
                  "読んだ " + _nameReads);
            var laterUids = bigIndex.Messages.Skip(PstMail.NamedRows).Take(50).Select(item => item.Uid).ToList();
            _nameReads = 0;
            var senders = MailClient.Senders(bigAccount, root, "Inbox", bigIndex.UidValidity, laterUids, out problem);
            string laterName;
            check("PST: 出す行の差出人は、あとから読んで手元の一覧にも書く（読むのはその分だけ）",
                  senders.Count == 50 && _nameReads == 50 && senders.TryGetValue(laterUids[0], out laterName) && laterName == "s" + laterUids[0] + "@example.invalid"
                  && MailStore.Load(bigDir).Messages.First(item => item.Uid == laterUids[0]).From == laterName,
                  senders.Count + " / 読んだ " + _nameReads + " / " + problem);
            check("PST: 写しが無いうちは、宛先を読まずに手元の一覧を作る", bigIndex.Messages.Count == 2500 && _recipientReads == 0,
                  bigIndex.Messages.Count + " 通 / 宛先を読んだ " + _recipientReads);
            check("PST: 写しが無いうちは、差出人のアドレス・Message-ID も読まない（名前だけで出し、全部ではない印を付ける）",
                  _detailReads == 0 && bigIndex.Light && bigIndex.Messages[0].From == "s2500@example.invalid" && bigIndex.Messages.All(item => string.IsNullOrEmpty(item.To)),
                  "読んだ " + _detailReads + " / " + bigIndex.Light);
            _detailReads = 0;
            MailClient.Refresh(new List<MailAccount> { bigAccount }, root, a => "", bigSync);
            check("PST: 写しが無いままなら、印の付いた一覧をそのまま使う（スターが無ければ見分けるために読まない）", _detailReads == 0 && _recipientReads == 0 && MailStore.Load(bigDir).Light,
                  "読んだ " + _detailReads + " / " + _recipientReads);

            // 写し（2026-12-13。利用者の希望: 数万通の PST を探すのが遅いので、一度読んだものを写しておく）
            PstMail.CloseAll();
            var cacheFile = PstMail.CacheFile(root, bigAccount);
            _bodyReads = 0;
            var sealedBefore = sealedCount;
            var prepared = PstMail.PrepareCache(bigAccount, root);
            var cacheBytes = File.Exists(cacheFile) ? File.ReadAllBytes(cacheFile) : new byte[0];
            check("PST: 写しを作り、包んでファイルに書く（本文の文字がそのまま無い）", prepared && cacheBytes.Length > 0 && sealedCount == sealedBefore + 1 && _bodyReads == 2500
                  && Encoding.UTF8.GetString(cacheBytes).IndexOf("短い本文", StringComparison.Ordinal) < 0, prepared + " / " + cacheBytes.Length + " / 読んだ " + _bodyReads);
            _recipientReads = 0;
            _detailReads = 0;
            MailClient.Refresh(new List<MailAccount> { bigAccount }, root, a => "", bigSync);
            var fullIndex = MailStore.Load(bigDir);
            var fullFirst = fullIndex.Messages.FirstOrDefault(item => item.Uid == 2500);
            check("PST: 写しができたら、次の読み直しで写しから全部の項目の一覧に作り直す（PST からは読まない）",
                  !fullIndex.Light && fullIndex.Messages.Count == 2500 && fullFirst != null && fullFirst.To == "me@example.invalid" && fullFirst.From == "s2500@example.invalid" && _recipientReads == 0 && _detailReads == 0,
                  fullIndex.Light + " / " + (fullFirst == null ? "無い" : fullFirst.To) + " / 読んだ " + _recipientReads + "・" + _detailReads);
            bigFolders = MailClient.FolderList(bigAccount, "", out authFailed, out problem);
            _bodyReads = 0;
            var cachedHits = PstMail.Search(bigAccount, bigFolders, "#2500#", null, null, null, null, 50, out problem);
            check("PST: 写しがあれば、PST の本文を読まずに探す", cachedHits != null && cachedHits.Count == 1 && cachedHits[0].Item.Uid == 2500 && _bodyReads == 0,
                  (cachedHits == null ? problem : cachedHits.Count + "") + " / 読んだ " + _bodyReads);
            var bigValidity = PstMail.Validity(bigFile);
            _loads = 0;
            var openedFromCache = MailClient.Read(bigAccount, "", root, "Inbox", 2500, bigValidity, false, out marked, out authFailed, out problem);
            check("PST: 写しで見つけたメールを開くと、PST から組み立てる", openedFromCache != null && openedFromCache.Subject == "件名 2500" && _loads == 1, (openedFromCache == null ? problem : openedFromCache.Subject) + " / " + _loads);
            var cachedPreviews = MailClient.Previews(bigAccount, "", root, "Inbox", bigValidity, new List<uint> { 7 }, out authFailed, out problem);
            string cachedPreview;
            check("PST: 本文の頭も写しから", cachedPreviews.TryGetValue(7, out cachedPreview) && cachedPreview.Contains("#7#") && _bodyReads == 0, cachedPreview + " / 読んだ " + _bodyReads);

            PstMail.CloseAll();
            _bodyReads = 0;
            prepared = PstMail.PrepareCache(bigAccount, root);
            var reloaded = PstMail.Search(bigAccount, bigFolders, "#1234#", null, null, null, null, 50, out problem);
            check("PST: 次の起動では、写しのファイルを読む（PST の本文を読み直さない）", prepared && reloaded != null && reloaded.Count == 1 && reloaded[0].Item.Uid == 1234 && _bodyReads == 0,
                  prepared + " / " + (reloaded == null ? problem : reloaded.Count + "") + " / 読んだ " + _bodyReads);

            File.WriteAllBytes(cacheFile, Encoding.UTF8.GetBytes("壊れた写し"));
            PstMail.CloseAll();
            _bodyReads = 0;
            prepared = PstMail.PrepareCache(bigAccount, root);
            check("PST: 写しのファイルが壊れていれば、作り直す", prepared && _bodyReads == 2500 && PstCache.Load(cacheFile) != null, prepared + " / 読んだ " + _bodyReads);

            PstCache.Unprotect = data => { throw new InvalidOperationException("ほかのユーザーの写し"); };
            PstMail.CloseAll();
            _bodyReads = 0;
            prepared = PstMail.PrepareCache(bigAccount, root);
            PstCache.Unprotect = data => data.Select(b => (byte)(b ^ 0x5A)).ToArray();
            check("PST: 写しを解けなければ（ほかのユーザー・別の PC）、作り直す", prepared && _bodyReads == 2500, prepared + " / 読んだ " + _bodyReads);

            // 大きさと更新日時が同じで中身の違うファイル（番号の世代は同じになる）の写しは使わない
            var stamp = File.GetLastWriteTimeUtc(bigFile);
            var bigBytes = File.ReadAllBytes(bigFile);
            bigBytes[bigBytes.Length - 1] ^= 0xFF;
            File.WriteAllBytes(bigFile, bigBytes);
            File.SetLastWriteTimeUtc(bigFile, stamp);
            PstMail.CloseAll();
            _bodyReads = 0;
            var sameValidity = PstMail.Validity(bigFile) == bigValidity;
            prepared = PstMail.PrepareCache(bigAccount, root);
            check("PST: 大きさと更新日時が同じでも、中身の違うファイルの写しは使わない（作り直す）", sameValidity && prepared && _bodyReads == 2500, sameValidity + " / " + prepared + " / 読んだ " + _bodyReads);

            // PST が変わったら（Outlook が書き換えた）、写しは使わずに PST を直に探す
            File.WriteAllBytes(bigFile, new byte[] { 4, 5, 6, 7, 8 });
            bigFolders = MailClient.FolderList(bigAccount, "", out authFailed, out problem);
            _bodyReads = 0;
            var direct = PstMail.Search(bigAccount, bigFolders, "#2500#", null, null, null, null, 50, out problem);
            check("PST: PST ファイルが変わったら、古い写しは使わない（PST を直に探す）", direct != null && direct.Count == 1 && _bodyReads == 2500 && direct[0].UidValidity == PstMail.Validity(bigFile),
                  (direct == null ? problem : direct.Count + "") + " / 読んだ " + _bodyReads);
            _bodyReads = 0;
            prepared = PstMail.PrepareCache(bigAccount, root);
            var loadedAgain = PstCache.Load(cacheFile);
            check("PST: 変わった PST の写しは作り直す（新しい世代で）", prepared && _bodyReads == 2500 && loadedAgain != null && loadedAgain.Validity == PstMail.Validity(bigFile), prepared + " / 読んだ " + _bodyReads);

            // 作っている途中で PST が変わったら、その写しは使わない
            var changing = 0;
            PstMail.CloseAll();
            File.Delete(cacheFile);
            prepared = PstMail.PrepareCache(bigAccount, root, () =>
            {
                if (++changing == 100) File.WriteAllBytes(bigFile, new byte[] { 4, 5, 6, 7, 8, 9 });
                return false;
            });
            check("PST: 写しを作っている途中で PST が変わったら、その写しは使わず書かない", !prepared && !File.Exists(cacheFile), prepared + " / " + File.Exists(cacheFile));
            // 作っている途中でやめた（メーラーを閉じた・Tsuzuri を閉じた）ら、書かない・使わない（次に最初から作り直す）
            var stopAsked = 0;
            prepared = PstMail.PrepareCache(bigAccount, root, () => ++stopAsked > 300);
            _bodyReads = 0;
            var afterStop = PstMail.Search(bigAccount, MailClient.FolderList(bigAccount, "", out authFailed, out problem), "#2500#", null, null, null, null, 50, out problem);
            check("PST: 写しを作っている途中でやめたら、書かず使わない", !prepared && !File.Exists(cacheFile) && afterStop != null && afterStop.Count == 1 && _bodyReads > 0,
                  prepared + " / " + File.Exists(cacheFile) + " / 読んだ " + _bodyReads);

            // 写しを作るときに本文を読めなかったメールは、写しの本文を「分からない」にして、探すときに PST から読む（2026-12-14 のレビュー。
            // 前は空の本文を写しに入れたので、写しができたあとは同じ語で見つからなくなった）。
            // 写しの本文は文字にしたあとのものなので、探すときにもう一度 HTML として読まない（前は、文字として見せていた <div …> をタグとして消し、見つからなくなった）
            var flakyFile = Path.Combine(root, "flaky.pst");
            File.WriteAllBytes(flakyFile, new byte[] { 7, 7, 7 });
            var failing = true;
            var flakyBodyReads = 0;
            var flaky = Entry("読めなかったメール", "f@example.invalid", new DateTime(2021, 1, 1), "ふるい本文 zebra");
            flaky.Body = () =>
            {
                flakyBodyReads++;
                if (failing) throw new IOException("一時的に読めない");
                return "ふるい本文 zebra";
            };
            var shownTag = Entry("タグの書き方", "t@example.invalid", new DateTime(2021, 1, 2), "<html><body><p>&lt;div id=abc123&gt; の書き方</p></body></html>", true, true);
            var flakyRoot = new PstNode { Name = "root" };
            flakyRoot.Children.Add(Folder("Inbox", "IPF.Note", flaky, shownTag));
            var flakyFake = new FakePst { Root = flakyRoot };
            var opener = PstMail.Opener;
            PstMail.Opener = path => Path.GetFileName(path) == "flaky.pst" ? flakyFake : opener(path);
            try
            {
                var flakyAccount = new MailAccount { Name = "読めない PST", Pst = flakyFile };
                var flakyFolders = MailClient.FolderList(flakyAccount, "", out authFailed, out problem);
                var tagBefore = PstMail.Search(flakyAccount, flakyFolders, "abc123", null, null, null, null, 50, out problem);
                PstMail.CloseAll();
                var flakyPrepared = PstMail.PrepareCache(flakyAccount, root);
                failing = false;
                flakyBodyReads = 0;
                flakyFolders = MailClient.FolderList(flakyAccount, "", out authFailed, out problem);
                var afterFail = PstMail.Search(flakyAccount, flakyFolders, "zebra", null, null, null, null, 50, out problem);
                check("PST: 写しを作るときに本文を読めなかったメールも、写しができたあとに本文の語で見つかる（そのメールだけ PST から読む）",
                      flakyPrepared && afterFail != null && afterFail.Count == 1 && afterFail[0].Item.Subject == "読めなかったメール" && flakyBodyReads == 1,
                      flakyPrepared + " / " + (afterFail == null ? problem : afterFail.Count + "") + " / 読んだ " + flakyBodyReads);
                var tagAfter = PstMail.Search(flakyAccount, flakyFolders, "abc123", null, null, null, null, 50, out problem);
                check("PST: HTML のメールに文字で書いた <div …> も、写しができる前と同じく見つかる（写しの本文をもう一度 HTML として読まない）",
                      tagBefore != null && tagBefore.Count == 1 && tagAfter != null && tagAfter.Count == 1,
                      (tagBefore == null ? "null" : tagBefore.Count + "") + " → " + (tagAfter == null ? problem : tagAfter.Count + ""));
            }
            finally
            {
                PstMail.CloseAll();
                PstMail.Opener = opener;
            }

            // 宛先は使うときまで読まない（数万通のフォルダで一覧を作るだけで何十秒もかかった）
            var recipientReads = 0;
            var lazy = new PstEntry { Subject = "s", Recipients = () => { recipientReads++; return Tuple.Create("to@example.invalid", "cc@example.invalid"); } };
            var beforeUse = recipientReads;
            var lazyText = lazy.Subject + " " + lazy.To + " " + lazy.Cc;
            check("PST: 宛先と CC は使うときに 1 回だけ読む", beforeUse == 0 && recipientReads == 1 && lazyText == "s to@example.invalid cc@example.invalid", recipientReads + " / " + lazyText);
            hits = MailClient.Search(account, "", folders, "example.invalid", out authFailed, out problem);
            check("PST: 画面の検索も通る（新しい順）", hits.Count == 4 && hits[0].Item.Subject == "会議のお知らせ", string.Join(",", hits.Select(hit => hit.Item.Subject)));
            // 空白で区切った語の全部を含むメール（語ごとに別の項目でよい。差出人と本文。2026-12-14。利用者の希望）
            hits = MailClient.Search(account, "", folders, "時から boss", out authFailed, out problem);
            check("PST: 画面の検索は、空白で区切った語の全部を含むメール（差出人と本文に分かれていても）", hits != null && hits.Count == 1 && hits[0].Item.Subject == "会議のお知らせ", problem + " " + (hits == null ? "null" : string.Join(",", hits.Select(hit => hit.Item.Subject))));
            hits = MailClient.Search(account, "", folders, "見積もり 請求書", out authFailed, out problem);
            check("PST: 画面の検索は、語の一部しか含まないメールを出さない", hits != null && hits.Count == 0, problem + " " + (hits == null ? "null" : string.Join(",", hits.Select(hit => hit.Item.Subject))));
            hits = MailClient.Search(account, "", folders, "\"10 時から\"", out authFailed, out problem);
            check("PST: 画面の検索は、\"…\" で囲んだ語を並びのまま探す", hits != null && hits.Count == 1 && hits[0].Item.Subject == "会議のお知らせ", problem + " " + (hits == null ? "null" : string.Join(",", hits.Select(hit => hit.Item.Subject))));
            hits = MailClient.SearchFor(account, "", folders, "10 時から", null, null, null, null, 50, out authFailed, out problem);
            check("PST: AI の検索は今までどおり、字をそのまま1つの語で探す", hits != null && hits.Count == 1 && hits[0].Item.Subject == "会議のお知らせ", problem);

            // スター（2026-12-10。利用者の希望: 過去のメールを何通か読み返したいので、PST でもスターを付けたい）。PST には書かず、Tsuzuri の手元に覚える
            var sync = new Dictionary<string, HashSet<string>> { { "古い PST", new HashSet<string> { "Inbox" } } };
            var starOk = MailClient.SetFlagged(account, "", root, "Inbox", new List<uint> { 1 }, validity, true, out authFailed, out problem);
            check("PST: スターは付けられる（PST には書かず、手元に覚える）", starOk && problem == null, problem);
            check("PST: スターを手元の一覧にも付ける", MailStore.Load(dir).Messages.First(item => item.Uid == 1).Flagged);
            var starred = MailClient.Refresh(new List<MailAccount> { account }, root, a => "", sync)[0].Starred;
            check("PST: スターを付けたメールを星の段に出す", starred.Count == 1 && starred[0].Folder == "Inbox" && starred[0].Item.Uid == 1 && starred[0].UidValidity == validity && starred[0].FolderName == "受信トレイ" && starred[0].Item.Subject == "古い見積もり",
                  string.Join(",", starred.Select(hit => hit.Folder + "#" + hit.Item.Uid + ":" + hit.Item.Subject)));
            var starHits = MailClient.Search(account, "", folders, "見積もり", out authFailed, out problem, null, null, root);
            check("PST: 探した結果にもスターが付く", starHits.Count == 1 && starHits[0].Item.Flagged, string.Join(",", starHits.Select(hit => hit.Item.Subject + ":" + hit.Item.Flagged)));

            // 書く操作は全部断る（PST に書かない・サーバーにもつながない）
            var uids = new List<uint> { 1 };
            var refusals = new List<Tuple<string, bool, string>>();
            Func<string, bool, string, bool> refused = (name, ok, why) => { refusals.Add(Tuple.Create(name, ok, why)); return !ok && why == PstMail.ReadOnly; };
            var all = true;
            all &= refused("既読", MailClient.SetSeen(account, "", root, "Inbox", uids, validity, true, out authFailed, out problem), problem);
            all &= refused("移す", MailClient.Move(account, "", root, "Inbox", uids, validity, "Projects", out authFailed, out problem), problem);
            all &= refused("消す", MailClient.Expunge(account, "", root, "Inbox", uids, validity, out authFailed, out problem), problem);
            all &= refused("下書き", MailClient.Append(account, "", "Inbox", new MimeMessage(), MessageFlags.Draft, out authFailed, out problem), problem);
            bool unsure;
            all &= refused("送る", MailClient.Send(account, "", new MimeMessage(), out authFailed, out unsure, out problem), problem);
            all &= refused("フォルダを作る", MailClient.CreateFolder(account, "", null, "x", out authFailed, out problem) != null, problem);
            all &= refused("全部既読", MailClient.MarkAllSeen(account, "", root, "Inbox", out authFailed, out problem) >= 0, problem);
            check("PST: 書く操作（既読・移す・消す・下書き・送る・フォルダ・全部既読）は全部断る", all, string.Join(" / ", refusals.Select(item => item.Item1 + ":" + item.Item2 + ":" + item.Item3)));
            check("PST: 受信の見回りに入れない", MailClient.InboxCheck(account, "", validity2 => 0, out authFailed, out problem) == null && problem == null);

            // AI の頼み（mail.ps1 と同じ形）
            var aiFolder = Path.Combine(root, "ai");
            var ai = new MailAi(aiFolder, () => new MailAiSetup { Accounts = new List<MailAccount> { account }, Store = root, Password = a => "" }, name => false, null);
            var found = ai.Serve(AiCheck.Request("mail-search", "古い PST", "", "見積もり", "", "", "", "", "50", "0"));
            var foundText = found.StartsWith("ok\t", StringComparison.Ordinal) ? File.ReadAllText(AiCheck.FileOf(found), Encoding.UTF8) : found;
            var id = MailAi.IdOf(validity, 1);
            check("PST: AI が探せる", foundText.Contains("古い見積もり") && foundText.Contains(id), foundText);
            var read = ai.Serve(AiCheck.Request("mail-read", "古い PST", "Inbox", id));
            var readText = read.StartsWith("ok\t", StringComparison.Ordinal) ? File.ReadAllText(AiCheck.FileOf(read), Encoding.UTF8) : read;
            check("PST: AI が読める", readText.Contains("見積もりの本文です"), readText);
            var draft = ai.Serve(AiCheck.Request("mail-draft", "古い PST", "", "", "0", "To: client@example.invalid\nSubject: x\n\nbody"));
            check("PST: AI の下書きは断る（見るだけのアカウントと言う）", draft.StartsWith("error\t", StringComparison.Ordinal) && draft.Contains("PST ファイルを見るだけ"), draft);

            // ファイルが変わったら、古い番号では読まない・一覧を作り直す
            File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4, 5 });
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
            var opened = fake.Opened;
            var stale = MailClient.Read(account, "", root, "Inbox", 1, validity, false, out marked, out authFailed, out problem);
            check("PST: ファイルが変わったら、前の番号では読まない（開き直す）", stale == null && problem != null && problem.Contains("変わりました") && fake.Opened == opened + 1, problem);
            var staleReply = ai.Serve(AiCheck.Request("mail-draft", "古い PST", "Inbox", id, "0", "返事の本文"));
            check("PST: 返信の下書きは、元のメールを読む前に断る（ファイルが変わっていても「探し直す」と言わない）", staleReply.StartsWith("error\t", StringComparison.Ordinal) && staleReply.Contains("PST ファイルを見るだけ") && !staleReply.Contains("変わりました"), staleReply);
            MailClient.Refresh(new List<MailAccount> { account }, root, a => "", new Dictionary<string, HashSet<string>> { { "古い PST", new HashSet<string> { "Inbox" } } });
            check("PST: 一覧は新しい世代で作り直す", MailStore.Load(dir).UidValidity == PstMail.Validity(file) && PstMail.Validity(file) != validity);
            var restarred = MailClient.Refresh(new List<MailAccount> { account }, root, a => "", sync)[0].Starred;
            check("PST: ファイルが変わっても、スターは同じメールに残る（新しい世代の番号で）", restarred.Count == 1 && restarred[0].Item.Subject == "古い見積もり" && restarred[0].UidValidity == PstMail.Validity(file) && MailStore.Load(dir).Messages.First(item => item.Uid == 1).Flagged,
                  string.Join(",", restarred.Select(hit => hit.Item.Subject + "@" + hit.UidValidity)));
            MailClient.SetFlagged(account, "", root, "Inbox", new List<uint> { 1 }, PstMail.Validity(file), false, out authFailed, out problem);
            var unstarred = MailClient.Refresh(new List<MailAccount> { account }, root, a => "", sync)[0].Starred;
            check("PST: スターを外せる", unstarred.Count == 0 && problem == null && !MailStore.Load(dir).Messages.First(item => item.Uid == 1).Flagged, problem);

            // ファイルが無い
            var missing = new MailAccount { Name = "無い", Pst = Path.Combine(root, "none.pst") };
            var gone = MailClient.Refresh(new List<MailAccount> { missing }, root, a => "", null)[0];
            check("PST: ファイルが無ければ、そう言う", gone.Problem != null && gone.Problem.Contains("見つかりません") && gone.Folders.Count == 0, gone.Problem);

            // 開けない（壊れている・Outlook が開いている）
            PstMail.Opener = path => { throw new IOException("locked"); };
            var broken = MailClient.Refresh(new List<MailAccount> { account }, root, a => "", null)[0];
            check("PST: 開けなければ、わけと Outlook を閉じる手順", broken.Problem != null && broken.Problem.Contains("locked") && broken.Problem.Contains("Outlook"), broken.Problem);

            // 日本語の Outlook の PST（根に「Outlook データ ファイルのトップ」と、名前の知らない仕組みのフォルダが並ぶ。利用者の PST で、トップが一番上の段に出て役も付かなかった。2026-12-10）
            var jpFile = Path.Combine(root, "jp.pst");
            File.WriteAllBytes(jpFile, new byte[] { 9 });
            var jpTop = new PstNode { Name = "Outlook データ ファイルのトップ" };
            var work = Folder("仕事", "IPF.Note");
            work.Children.Add(Folder("2025", "IPF.Note"));
            jpTop.Children.Add(Folder("削除済みアイテム", "IPF.Note"));
            jpTop.Children.Add(Folder("受信トレイ", "IPF.Note", Entry("こんにちは", "x@example.invalid", new DateTime(2025, 1, 1), "本文")));
            jpTop.Children.Add(Folder("送信済みアイテム", "IPF.Note"));
            jpTop.Children.Add(work);
            jpTop.Children.Add(Folder("予定表", "IPF.Appointment"));
            var jpRoot = new PstNode { Name = "" };
            jpRoot.Children.Add(new PstNode { Name = "検索ルート" });
            jpRoot.Children.Add(jpTop);
            jpRoot.Children.Add(new PstNode { Name = "SPAM Search Folder 2" });
            jpRoot.Children.Add(new PstNode { Name = "スヌーズ" });
            PstMail.Opener = path => new FakePst { Root = jpRoot };
            var jp = new MailAccount { Name = "日本語の PST", Pst = jpFile };
            var jpState = MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", null)[0];
            var jpNames = jpState.Folders.Select(folder => folder.FullName + "=" + folder.Name + "@" + folder.Depth + ":" + folder.Role).ToList();
            check("PST: 根にほかのフォルダが並んでいても、受信トレイの入っている入れ物の中を一番上の段にする（入れ物・仕組みのフォルダ・予定表は出さない）",
                  jpState.Problem == null && jpNames.SequenceEqual(new[] { "受信トレイ=受信トレイ@0:inbox", "送信済みアイテム=送信済み@0:sent", "削除済みアイテム=ごみ箱@0:trash", "仕事=仕事@0:", "仕事/2025=2025@1:" }),
                  string.Join(" | ", jpNames));

            // 読めなかった添付（2026-12-10 のレビュー: 黙って飛ばし、欠けたメールを手元に貯めて、次も転送でも欠けたままだった）
            var partialLoads = 0;
            var partial = Entry("添付が壊れたメール", "z@example.invalid", new DateTime(2025, 2, 1), "本文");
            partial.Load = () =>
            {
                partialLoads++;
                var message = new MimeMessage();
                message.From.Add(MailboxAddress.Parse("z@example.invalid"));
                message.Subject = "添付が壊れたメール";
                message.Body = new TextPart("plain") { Text = "本文" };
                PstMail.MarkMissing(message, new[] { "見積書.pdf" }, null, false);
                return message;
            };
            jpTop.Children[1].Messages = () => new List<PstEntry> { partial };
            PstMail.CloseAll();
            var jpValidity = PstMail.Validity(jpFile);
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", null);
            var jpDir = MailStore.FolderPath(root, jp, "受信トレイ");
            var got = MailClient.Read(jp, "", root, "受信トレイ", 1, jpValidity, false, out marked, out authFailed, out problem);
            check("PST: 読めなかった添付があれば、メールは見せて、そう言う（名前も）", got != null && problem != null && problem.Contains("見積書.pdf") && PstMail.MissingText(got) == "添付 見積書.pdf", problem);
            // レビュー（2026-12-10）: 添付の名前（外から届いた文）で、Tsuzuri の添え書きをまねられた
            var forged = new MimeMessage();
            PstMail.MarkMissing(forged, new[] { "a.pdf（添付のメールそのものは開ける）" }, new[] { "「x」" }, false);
            check("PST: 読めなかった添付の名前の括弧は [ ] に替える（添え書きをまねられない）",
                  PstMail.MissingText(forged) == "添付 a.pdf[添付のメールそのものは開ける]、添付のメール [x] の中の添付（添付のメールそのものは開ける）", PstMail.MissingText(forged));
            check("PST: 欠けたメールは手元に貯めない", !File.Exists(MailStore.EmlPath(jpDir, jpValidity, 1)) && !File.Exists(MailStore.TextPath(jpDir, jpValidity, 1)));
            MailClient.Read(jp, "", root, "受信トレイ", 1, jpValidity, false, out marked, out authFailed, out problem);
            check("PST: 次に開くと PST から読み直す", partialLoads == 2 && problem != null, partialLoads.ToString());

            // スターのレビュー（2026-12-10）: 同じ Message-Id のメールが 2 通あると、星の段と一覧の星が食い違った。
            // スターの覚えが一時的に読めないときに一覧を作り直すと、星の無い一覧のまま、PST が変わるまで直らなかった
            var twinA = Entry("同じメール", "t@example.invalid", new DateTime(2025, 3, 1), "一通目");
            var twinB = Entry("同じメール", "t@example.invalid", new DateTime(2025, 3, 1), "二通目");
            foreach (var twin in new[] { twinA, twinB }) twin.Details = () => Tuple.Create("t@example.invalid", "<same@example.invalid>");
            work.Messages = () => new List<PstEntry> { twinA, twinB };
            work.Count = 2;
            var jpSync = new Dictionary<string, HashSet<string>> { { "日本語の PST", new HashSet<string> { "仕事" } } };
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", jpSync);
            jpValidity = PstMail.Validity(jpFile);
            var workDir = MailStore.FolderPath(root, jp, "仕事");
            Func<string> workFlags = () => string.Join(",", MailStore.Load(workDir).Messages.OrderBy(item => item.Uid).Select(item => item.Uid + ":" + item.Flagged));
            MailClient.SetFlagged(jp, "", root, "仕事", new List<uint> { 2 }, jpValidity, true, out authFailed, out problem);
            // 写しが無いうちは、全部のメールの鍵（Message-ID を PST から 1 通ずつ読む）を作らない（2026-12-14。数万通のフォルダで一覧がいつまでも出なかった）
            check("PST: 写しが無いうちは、スターを付けたメールだけに一覧の星を付ける", workFlags() == "1:False,2:True", workFlags() + " / " + problem);
            check("PST: 写しを用意できる（日本語の PST）", PstMail.PrepareCache(jp, root));
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", jpSync);
            check("PST: 写しができたら、一覧でも同じ鍵のメールに星が付く（作り直したときと同じ）", workFlags() == "1:True,2:True", workFlags() + " / " + problem);
            MailClient.SetFlagged(jp, "", root, "仕事", new List<uint> { 1 }, jpValidity, false, out authFailed, out problem);
            check("PST: 同じ鍵のメールのスターを外すと、一覧でも同じ鍵のメールから外れる", workFlags() == "1:False,2:False", workFlags() + " / " + problem);
            MailClient.SetFlagged(jp, "", root, "仕事", new List<uint> { 1 }, jpValidity, true, out authFailed, out problem);
            var starPath = Path.Combine(MailStore.AccountFolder(root, jp), "pst-stars.json");
            var starText = File.ReadAllText(starPath, Encoding.UTF8);
            File.WriteAllText(starPath, "{ 壊れた", Encoding.UTF8);
            File.WriteAllBytes(jpFile, new byte[] { 9, 9 });
            File.SetLastWriteTimeUtc(jpFile, DateTime.UtcNow.AddMinutes(7));
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", jpSync);
            File.WriteAllText(starPath, starText, Encoding.UTF8);
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", jpSync);
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", jpSync);
            check("PST: スターの覚えが読めない間に一覧を作り直しても、読めるようになったら一覧に星が戻る（写しが無いうちは、スターを付けたメールに）", workFlags() == "1:True,2:False", workFlags());
            check("PST: 変わった PST の写しを用意できる", PstMail.PrepareCache(jp, root));
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", jpSync);
            check("PST: 写しができたら、同じ鍵のメールにも星が戻る", workFlags() == "1:True,2:True", workFlags());
            // レビュー（2026-12-10）: 手元のファイル（スターの覚え・一覧）を書けないときも「PST ファイルを読めません…Outlook を閉じて」と案内していた
            var accountDir = MailStore.AccountFolder(root, jp);
            File.SetUnixFileMode(accountDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            bool lockedOk;
            try
            {
                lockedOk = MailClient.SetFlagged(jp, "", root, "仕事", new List<uint> { 1 }, PstMail.Validity(jpFile), false, out authFailed, out problem);
            }
            finally
            {
                File.SetUnixFileMode(accountDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var leftAt = problem == null ? -1 : problem.IndexOf("中身の全部は ", StringComparison.Ordinal);
            var leftEnd = leftAt < 0 ? -1 : problem.IndexOf(" に残って", leftAt, StringComparison.Ordinal);
            if (leftEnd > 0) File.Delete(problem.Substring(leftAt + "中身の全部は ".Length, leftEnd - leftAt - "中身の全部は ".Length));   // 書けなかった中身の写し（試験のもの）を残さない
            check("PST: 手元のファイルを書けないときは、PST や Outlook のせいにしない", !lockedOk && problem != null && !problem.Contains("Outlook") && !problem.Contains("PST ファイルを読めません") && problem.Contains("スター"), problem);
            // レビュー（2026-12-10）: Message-ID・日時・差出人・件名が全部空のメールは鍵が同じになり、1 通にスターを付けると全部に付いた
            var blankA = new PstEntry { Subject = "", From = "", Size = 1, Body = () => "", Load = () => new MimeMessage() };
            var blankB = new PstEntry { Subject = "", From = "", Size = 1, Body = () => "", Load = () => new MimeMessage() };
            work.Messages = () => new List<PstEntry> { blankA, blankB };
            File.WriteAllBytes(jpFile, new byte[] { 9, 9, 9 });
            File.SetLastWriteTimeUtc(jpFile, DateTime.UtcNow.AddMinutes(9));
            MailClient.Refresh(new List<MailAccount> { jp }, root, a => "", jpSync);
            MailClient.SetFlagged(jp, "", root, "仕事", new List<uint> { 1 }, PstMail.Validity(jpFile), true, out authFailed, out problem);
            check("PST: 中身の空のメールは、スターを付けたメールだけに付く", workFlags() == "1:True,2:False", workFlags() + " / " + problem);
        }
        finally
        {
            PstMail.CloseAll();
            PstMail.Opener = path => PstXst.Open(path);
            PstMail.AutoCache = true;
            PstCache.Protect = protect;
            PstCache.Unprotect = unprotect;
        }

        // 見出しの組み立て（2026-12-13。PST Viewer を作るときに分かった: MimeKit が新しいメールに初めから付ける今の日時・Message-Id が残り、
        // 元の見出しに Date の無いメールは、読む欄の日時が開いた時刻になった。件名・宛先の無い見出しでは、PST にある件名・宛先も出なかった）
        var sent = new DateTime(2011, 6, 22, 8, 49, 0, DateTimeKind.Utc);
        Func<PstHeaderFallback> fallback = () => new PstHeaderFallback
        {
            From = new MailboxAddress("差出人", "from@example.com"),
            To = new List<MailboxAddress> { new MailboxAddress("宛先", "to@example.com") },
            Cc = new List<MailboxAddress> { new MailboxAddress("写し", "cc@example.com") },
            Subject = "PST の件名",
            Date = sent,
            MessageId = "<pst-id@example.com>",
        };
        var gapped = PstXst.Headers("From: Someone <someone@example.com>\r\nX-Mailer: test\r\n", fallback());
        check("PST: 元の見出しに日時が無ければ、PST の日時（今の日時にしない）", gapped.Date.UtcDateTime == sent, gapped.Date.ToString("o"));
        check("PST: 元の見出しに件名が無ければ、PST の件名", gapped.Subject == "PST の件名", gapped.Subject);
        check("PST: 元の見出しに宛先・CC が無ければ、PST の宛先・CC", gapped.To.Mailboxes.Any(box => box.Address == "to@example.com") && gapped.Cc.Mailboxes.Any(box => box.Address == "cc@example.com"), gapped.To + " / " + gapped.Cc);
        check("PST: 元の見出しに Message-ID が無ければ、PST の Message-ID（作った番号にしない）", gapped.MessageId == "pst-id@example.com", gapped.MessageId);
        check("PST: 元の見出しの差出人はそのまま", gapped.From.Mailboxes.Single().Address == "someone@example.com", gapped.From.ToString());
        var full = PstXst.Headers("From: a@example.com\r\nTo: b@example.com\r\nSubject: 元の件名\r\nDate: Tue, 21 Jun 2011 10:00:00 +0900\r\nMessage-ID: <orig@example.com>\r\n", fallback());
        check("PST: 元の見出しがそろっていれば、元の見出しのまま", full.Subject == "元の件名" && full.Date == new DateTimeOffset(2011, 6, 21, 10, 0, 0, TimeSpan.FromHours(9)) && full.MessageId == "orig@example.com"
              && full.To.Mailboxes.Single().Address == "b@example.com" && full.Cc.Count == 0 && full.Headers.Count(header => header.Id == HeaderId.Date) == 1,
              full.Subject + " / " + full.Date.ToString("o") + " / " + full.MessageId + " / " + full.To + " / " + full.Cc);
        var noDate = fallback();
        noDate.Date = null;
        var bare = PstXst.Headers("", noDate);
        check("PST: 元の見出しも PST の日時も無ければ、日時を付けない（今の日時にしない）", !bare.Headers.Contains(HeaderId.Date), bare.Date.ToString("o"));
        check("PST: 元の見出しが無ければ、PST の項目から", bare.Subject == "PST の件名" && bare.From.Mailboxes.Single().Address == "from@example.com" && bare.MessageId == "pst-id@example.com", bare.Subject + " / " + bare.From + " / " + bare.MessageId);

        // RTF を文字に
        var rtf = "{\\rtf1\\ansi\\ansicpg932\\deff0{\\fonttbl{\\f0 MS Gothic;}}{\\colortbl;\\red0\\green0\\blue0;}\\f0 \\'82\\'a0\\'82\\'a2 abc\\par \\u12358?\\u12360? end{\\*\\generator x}\\par\\htmlrtf skip\\htmlrtf0 keep}";
        var text = Rtf.ToText(rtf);
        check("PST: RTF を文字に（\\'hh の日本語・\\uN・段落・書式の表と \\* と \\htmlrtf は捨てる）", text == "あい abc\nうえ end\nkeep", text.Replace("\n", "⏎"));
        check("PST: RTF でなければそのまま", Rtf.ToText("plain") == "plain");
    }
}
