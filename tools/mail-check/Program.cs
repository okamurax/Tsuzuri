using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using Tsuzuri;
using Tsuzuri.Mail;

// 自前のメーラーの確かめ（tools/mail-check.sh。2026-11-29。SPEC 23章）。
// 本体の MailClient・MailStore・MailCounts をそのまま、偽の IMAP・SMTP のサーバー（FakeImap.cs・FakeSmtp.cs）と本物の MailKit で動かし、
// 別のスレッドのレビューで見つかった、メールを消しすぎる・取り違える・数を間違える・送れたか言い違える場合を、もう起きないか確かめる。
// 画面（MailLink・MailListView）は動かさない。画面の決まりのうち、画面に頼らない所（MailCounts）だけを確かめる。
public static class Program
{
    private static int _failed;
    private static string _root;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (detail != null ? "（" + detail + "）" : string.Empty));
        if (!ok) _failed++;
    }

    private static MailAccount Account()
    {
        return new MailAccount
        {
            Name = "test", Host = "fake", Port = 993, Security = "ssl", User = "me@example.invalid",
            SmtpHost = "fake", SmtpPort = 465, SmtpSecurity = "ssl", Address = "me@example.invalid",
        };
    }

    /// <summary>この偽のサーバーへつなぐようにする（つなぐたびに新しい接続）。</summary>
    private static void Use(FakeImapServer server)
    {
        MailClient.TestImap = () =>
        {
            var client = new ImapClient(new MailLog());
            client.Connect(server.Open(), "fake", 143, SecureSocketOptions.None);
            client.Authenticate("me@example.invalid", "secret");
            return client;
        };
    }

    private static string Store(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static FakeImapServer Server(bool uidPlus, bool move)
    {
        var server = new FakeImapServer { UidPlus = uidPlus, Move = move };
        server.Box("INBOX");
        server.Box("Trash");
        return server;
    }

    /// <summary>画面の検索の言葉（2026-12-14。MailSearchWords。利用者の希望: 「A B」で両方を含むメール）。</summary>
    private static void SearchWords()
    {
        Check("検索の語: 空白で分ける", string.Join("|", MailSearchWords.Split("A B")) == "A|B");
        Check("検索の語: 全角の空白・続く空白でも分ける", string.Join("|", MailSearchWords.Split(" 見積もり\u3000 請求書  ")) == "見積もり|請求書");
        Check("検索の語: \"…\" で囲んだ所は分けない", string.Join("|", MailSearchWords.Split("\"10 時から\" boss")) == "10 時から|boss");
        Check("検索の語: 全角の “…” でも分けない", string.Join("|", MailSearchWords.Split("\u201C10 時から\u201D")) == "10 時から");
        Check("検索の語: 閉じていない引用は終わりまで1つ", string.Join("|", MailSearchWords.Split("a \"b c")) == "a|b c");
        Check("検索の語: 同じ語（大文字小文字を問わない）は1つ", string.Join("|", MailSearchWords.Split("Abc abc ABC d")) == "Abc|d");
        Check("検索の語: 空白と引用だけなら語は無い", MailSearchWords.Split(" \"\" \u3000").Count == 0);
        Check("検索の語: 語ごとに別の項目でよい", MailSearchWords.Missing(new[] { "boss", "時から" }, "会議", "boss@example.invalid", null, "来週は 10 時から").Count == 0);
        Check("検索の語: どこにも無い語を返す", string.Join("|", MailSearchWords.Missing(new[] { "boss", "請求" }, "会議", "BOSS@example.invalid")) == "請求");
    }

    /// <summary>一覧で1回押したメールを大きく見る画面で出すか（2026-12-14。MailPreview）。</summary>
    private static void Preview()
    {
        Check("1回押した: 出す", MailPreview.Should(false, false, false, 5));
        Check("Ctrl・Shift で選んだ: 選ぶだけ", !MailPreview.Should(true, false, false, 5));
        Check("サーバーの下書き: 選ぶだけ（ダブルクリックで書く画面）", !MailPreview.Should(false, true, false, 5));
        Check("メールを書いている間: 選ぶだけ（出すと一覧が隠れる）", !MailPreview.Should(false, false, true, 5));
        Check("番号の分からないメール: 選ぶだけ", !MailPreview.Should(false, false, false, 0));
        Check("↑↓で待つのは短い間だけ", MailPreview.KeyDelay > 0 && MailPreview.KeyDelay < 1000);
        // 読み終えたときにも、まだそのメールだけを選んでいるかを見る（2026-12-14 のレビュー。前は読み始める前だけ見ていたので、
        // 読んでいる間に Ctrl・Shift で選び直した・ほかのメールを押したあとに、古いメールの本文が出て、一覧の選びと食い違った）
        const string a = "work/INBOX/1";   // 画面の選びの鍵（MailListView.Key）の代わり
        const string b = "work/INBOX/2";
        Check("出す: そのメールだけを選んでいる", MailPreview.StillShown(new[] { a }, a, false));
        Check("出さない: 読んでいる間に Ctrl で選びを足した", !MailPreview.StillShown(new[] { a, b }, a, false));
        Check("出さない: 読んでいる間にほかのメールを押した・Shift で範囲を選んだ", !MailPreview.StillShown(new[] { b }, a, false) && !MailPreview.StillShown(new string[0], a, false));
        Check("出さない: 読んでいる間にメールを書き始めた", !MailPreview.StillShown(new[] { a }, a, true));
    }

    public static int Main()
    {
        _root = Path.Combine(Path.GetTempPath(), "tsuzuri-mail-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        try
        {
            ReuseConnection();
            ServerSaysDoneButKeeps();
            ProtocolLog();
            ReversedRange();
            ExpungeOnlyTheChosen();
            MoveWithoutMove();
            WrongValidityDoesNothing();
            EmptyTrashOnlyCounted();
            UnsolicitedFetch();
            ListPreviews();
        DraftsList();
            AppendAfterExamine();
            HitsWithReversedRange();
            FlagsOnce();
            RoleMarks();
            Folders();
            FolderSafety();
            AiCheck.Run(Check, Store, Use);
            PstCheck.Run(Check, Store);
            XstCheck.Run(Check, Store);
            TreeCheck.Run(Check);
            HtmlPrepare();
            MarkdownBody();
            CacheByValidity();
            FirstReadCaches();
            Counts();
            Preview();
            SearchWords();
            Badge();
            Arrivals();
            Addresses();
            Attribution();
            Quote();
            Smtp();
            StoreLoad();
            Names();
        }
        finally
        {
            MailClient.TestImap = null;
            MailClient.TestSmtp = null;
            try
            {
                Directory.Delete(_root, true);
            }
            catch (Exception)
            {
            }
        }
        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG: " + _failed);
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// 宛先の候補（2026-12-01。MailAddresses）。送信済みは開いていなくても見出しを読む・CC も覚える・送った人＞返信した人＞受け取っただけの人の順・
    /// 返事を受け付けないアドレスと自分は出さない・送った覚えから出す・漢字の名前の途中でも合う・欄のカーソルのある1つだけを置き換える。
    /// </summary>
    private static void Addresses()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        var alice = inbox.Add("from alice", "\\Answered");
        alice.From = "alice@example.invalid";
        inbox.Add("from bob 1").From = "bob@example.invalid";
        inbox.Add("from bob 2").From = "bob@example.invalid";
        inbox.Add("news").From = "noreply@example.invalid";
        var sent = server.Box("Sent");
        sent.Use = "\\Sent";
        sent.NextUid = 100;   // Message-ID が受信トレイのメールと重ならないように（偽のサーバーは UID から作る）
        var mine = sent.Add("to carol");
        mine.From = "me@example.invalid";
        mine.To = "carol@example.invalid";
        mine.Cc = "dave@example.invalid";
        var again = sent.Add("to carol again");
        again.From = "me@example.invalid";
        again.To = "carol@example.invalid";
        Use(server);
        var account = Account();
        var store = Store("addresses");
        var sync = new Dictionary<string, HashSet<string>> { { account.Name, new HashSet<string> { "INBOX" } } };
        MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);

        var sentIndex = MailStore.Load(MailStore.FolderPath(store, account, "Sent"));
        Check("宛先の候補: 開いていない送信済みも見出しを読む", sentIndex.Messages != null && sentIndex.Messages.Count == 2, sentIndex.Messages == null ? "null" : sentIndex.Messages.Count.ToString());
        Check("宛先の候補: CC も覚える", sentIndex.Messages != null && sentIndex.Messages.Any(item => item.Cc == "dave@example.invalid"), string.Join(" / ", (sentIndex.Messages ?? new List<MailItem>()).Select(item => item.Cc ?? "null")));

        var book = MailAddresses.Build(store, new List<MailAccount> { account });
        var all = book.Find("example", null, 20).Select(contact => contact.Address).ToList();
        Check("宛先の候補: 送った人・返信した人・受け取っただけの人の順（noreply と自分は出さない）",
              all.SequenceEqual(new[] { "carol@example.invalid", "dave@example.invalid", "alice@example.invalid", "bob@example.invalid" }), string.Join(", ", all));
        var carol = book.All.FirstOrDefault(contact => contact.Address == "carol@example.invalid");
        Check("宛先の候補: 送った回数を数える", carol != null && carol.Sent == 2 && carol.Tier == 0, carol == null ? "null" : carol.Sent.ToString());
        Check("宛先の候補: 語の頭で絞る", book.Find("da", null).Select(contact => contact.Address).SequenceEqual(new[] { "dave@example.invalid" }));
        Check("宛先の候補: 語の途中では合わない（英字）", book.Find("ave", null).Count == 0);
        Check("宛先の候補: 入っているアドレスは出さない", book.Find("example", new[] { "CAROL@example.invalid" }, 20).All(contact => contact.Address != "carol@example.invalid"));

        // Tsuzuri から送った覚え（送信済みに入る前）と、漢字の名前
        MailAddresses.Record(store, "<sent-1@example.invalid>", new List<string> { "Erin Example <erin@example.invalid>" });
        var other = MailStore.FolderPath(store, account, "Archive");
        Directory.CreateDirectory(other);
        MailStore.Save(other, new MailFolderIndex
        {
            UidValidity = 1,
            Messages = new List<MailItem> { new MailItem { Uid = 1, Date = "2026-11-01 10:00", From = "山田 太郎 <yamada@example.invalid>", To = "me@example.invalid", MessageId = "<y1@example.invalid>" } },
        });
        book = MailAddresses.Build(store, new List<MailAccount> { account });
        var erin = book.Find("erin", null).FirstOrDefault();
        Check("宛先の候補: 送った覚えから出す（名前も）", erin != null && erin.Name == "Erin Example" && erin.Tier == 0 && erin.Text == "Erin Example <erin@example.invalid>", erin == null ? "null" : erin.Text);
        Check("宛先の候補: 漢字の名前の途中で合う", book.Find("太郎", null).Any(contact => contact.Address == "yamada@example.invalid") && book.Find("山田太", null).Any(contact => contact.Address == "yamada@example.invalid"));
        Check("宛先の候補: 全角の英字でも合う", book.Find("ｙａｍａ", null).Any(contact => contact.Address == "yamada@example.invalid"));
        MailAddresses.Record(store, "<sent-1@example.invalid>", new List<string> { "erin@example.invalid" });
        book = MailAddresses.Build(store, new List<MailAccount> { account });
        Check("宛先の候補: 同じメールの覚えは2度数えない", book.All.First(contact => contact.Address == "erin@example.invalid").Sent == 1);

        // 欄の置き換え
        int caret;
        var contactBob = book.All.First(contact => contact.Address == "bob@example.invalid");
        var text = MailAddresses.Replace("alice@example.invalid, bo", 24, contactBob, out caret);
        Check("宛先の候補: 終わりのアドレスを置き換える", text == "alice@example.invalid, bob@example.invalid, " && caret == text.Length, text);
        text = MailAddresses.Replace("ca, bob@example.invalid", 2, carol, out caret);
        Check("宛先の候補: 途中のアドレスを置き換える（後ろは残す）", text == "carol@example.invalid, bob@example.invalid" && caret == "carol@example.invalid, ".Length, text + " @" + caret);
        var quoted = "\"Doe, John\" <john@example.invalid>, ca";
        int start, end;
        MailAddresses.Segment(quoted, quoted.Length, out start, out end);
        Check("宛先の候補: 引用符の中の「,」で区切らない", quoted.Substring(start).Trim() == "ca", quoted.Substring(start));
        var entered = MailAddresses.Entered(quoted, quoted.Length);
        Check("宛先の候補: 入っているアドレスを読む", entered.SequenceEqual(new[] { "john@example.invalid" }), string.Join(", ", entered));
        var yamada = book.All.First(contact => contact.Address == "yamada@example.invalid");
        var back = MailAddresses.Parse(yamada.Text + ", " + erin.Text);
        Check("宛先の候補: 入れた形を読み直せる（漢字の名前・空白のある名前）", back.Count == 2 && back[0].Name == "山田 太郎" && back[0].Address == "yamada@example.invalid" && back[1].Name == "Erin Example",
              string.Join(" / ", back.Select(box => box.Name + "|" + box.Address)));
        Check("宛先の候補: 返事を受け付けないアドレス", MailAddresses.NoReply("no-reply@example.invalid") && MailAddresses.NoReply("noreply+abc@example.invalid") && MailAddresses.NoReply("mailer-daemon@example.invalid") && !MailAddresses.NoReply("nori@example.invalid"));
        // アドレス帳（2026-12-10。名前とアドレスだけ。候補の一番上に出し、名前はアドレス帳のもの）
        var bad = new List<int>();
        var entries = MailAddresses.ParseBook("# 取引先\r\n佐藤 花子 <hanako@example.invalid>\r\n鈴木, suzuki@example.invalid\nbob@example.invalid, ボブ\n\n  plain@example.invalid  \n名前だけ\na@example.invalid, b@example.invalid\n\"Doe, John\" <john@example.invalid>\n田中\tTANAKA@example.invalid\n佐藤 花子（新）, hanako@example.invalid", bad);
        Check("アドレス帳: 「名前 <アドレス>」「名前, アドレス」「アドレス, 名前」「アドレス」・タブ・引用符の名前",
              string.Join(" | ", entries.Select(entry => entry.Name + "=" + entry.Address)) == "佐藤 花子（新）=hanako@example.invalid | 鈴木=suzuki@example.invalid | ボブ=bob@example.invalid | =plain@example.invalid | Doe, John=john@example.invalid | 田中=TANAKA@example.invalid",
              string.Join(" | ", entries.Select(entry => entry.Name + "=" + entry.Address)));
        Check("アドレス帳: 読めない行の番号（アドレスが無い・2 つある）", bad.SequenceEqual(new[] { 7, 8 }), string.Join(",", bad));
        book = MailAddresses.Build(store, new List<MailAccount> { account }, "ボブ様, bob@example.invalid\n新しい人 <new@example.invalid>\n" + "me@example.invalid");
        var order = book.Find("example", null, 20).Select(contact => contact.Address).ToList();
        Check("アドレス帳: 検索ではアドレス帳の人を先に（やり取りの無い人も出す）",
              order.Take(3).OrderBy(address => address).SequenceEqual(new[] { "bob@example.invalid", "me@example.invalid", "new@example.invalid" }) && order.IndexOf("carol@example.invalid") > 2, string.Join(", ", order));
        var bobBook = book.All.First(contact => contact.Address == "bob@example.invalid");
        Check("アドレス帳: 名前はアドレス帳のもの（宛先に入れる形にも）", bobBook.Name == "ボブ様" && bobBook.Text == "ボブ様 <bob@example.invalid>" && bobBook.Received == 2, bobBook.Text);
        Check("アドレス帳: 名前で探せる", book.Find("ボブ", null).Select(contact => contact.Address).FirstOrDefault() == "bob@example.invalid");
        var noName = MailAddresses.Build(store, new List<MailAccount> { account }, "yamada@example.invalid").All.First(contact => contact.Address == "yamada@example.invalid");
        Check("アドレス帳: 名前の無い行なら、やり取りで覚えた名前のまま", noName.InBook && noName.Name == "山田 太郎", noName.Name);
        // レビュー（2026-12-10）: Outlook から写した「'アドレス' <アドレス>」を読めない行にしていた・後の名前の無い行が前の名前を消していた
        var outlookBad = new List<int>();
        var outlook = MailAddresses.ParseBook("'kato@example.invalid' <kato@example.invalid>\n\"ito@example.invalid\" <ito@example.invalid>\n山田 <yamada@example.invalid>\nyamada@example.invalid", outlookBad);
        Check("アドレス帳: 名前がアドレスと同じ形の行も読む・後の名前の無い行で前の名前を消さない",
              outlookBad.Count == 0 && string.Join(" | ", outlook.Select(entry => entry.Name + "=" + entry.Address)) == "=kato@example.invalid | =ito@example.invalid | 山田=yamada@example.invalid",
              string.Join(",", outlookBad) + " / " + string.Join(" | ", outlook.Select(entry => entry.Name + "=" + entry.Address)));
        // レビュー（2026-12-10）: Shift_JIS で書いたアドレス帳を UTF-8 として読み、化けたまま保存していた
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sjisBook = Encoding.GetEncoding(932).GetBytes("佐藤 花子 <hanako@example.invalid>\r\n");
        Check("アドレス帳: Shift_JIS のファイルも化けずに読む・UTF-8（BOM あり・なし）も読む",
              MailAddresses.DecodeBook(sjisBook) == "佐藤 花子 <hanako@example.invalid>\r\n"
              && MailAddresses.DecodeBook(new UTF8Encoding(false).GetBytes("鈴木, s@example.invalid")) == "鈴木, s@example.invalid"
              && MailAddresses.DecodeBook(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("鈴木")).ToArray()) == "鈴木",
              MailAddresses.DecodeBook(sjisBook));
        Check("アドレス帳: UTF-16（メモ帳の「Unicode」）のファイルも読む",
              MailAddresses.DecodeBook(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("佐藤 <s@example.invalid>")).ToArray()) == "佐藤 <s@example.invalid>"
              && MailAddresses.DecodeBook(Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("佐藤")).ToArray()) == "佐藤",
              MailAddresses.DecodeBook(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("佐藤 <s@example.invalid>")).ToArray()));
    }

    /// <summary>完全に削除: UIDPLUS が無ければ消し去らず（印だけ）、あれば選んだメールだけを消し去る。ほかのメーラーが印を付けたメールは消さない。</summary>
    /// <summary>
    /// つなぎを使い回す（2026-11-30。利用者の不具合: 操作のたびにつなぎ直していたので、続けて操作するとサーバーがつなぎを受け付けなくなり、
    /// ごみ箱へ移すのが「つなげない」で失敗して、メールが一覧に戻った）。続けた操作は1つのつなぎで済ませ、切れていたら・相手が替わったらつなぎ直す。
    /// </summary>
    private static void ReuseConnection()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("one");
        inbox.Add("two");
        inbox.Add("three");
        Use(server);
        var account = Account();
        var store = Store("reuse");
        var sync = new Dictionary<string, HashSet<string>> { { account.Name, new HashSet<string> { "INBOX" } } };
        bool authFailed;
        string problem;
        MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        var moved = MailClient.Move(account, "secret", store, "INBOX", new List<uint> { 1 }, inbox.Validity, "Trash", out authFailed, out problem);
        var states = MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        Check("つなぎの使い回し: 移せた", moved, problem);
        Check("つなぎの使い回し: 読み直しに出る", states[0].Problem == null, states[0].Problem);
        Check("つなぎの使い回し: 読む・移す・読むを1つのつなぎでする", server.Connections == 1, server.Connections + " 回つないだ");

        // パスワードが替わったら、前のつなぎは使わない
        MailClient.Refresh(new List<MailAccount> { account }, store, item => "other", sync);
        Check("つなぎの使い回し: パスワードが替わったらつなぎ直す", server.Connections == 2, server.Connections + " 回つないだ");

        // 相手が切ったつなぎは使わずに、つなぎ直す
        server.DropAll();
        var again = MailClient.Move(account, "secret", store, "INBOX", new List<uint> { 2 }, inbox.Validity, "Trash", out authFailed, out problem);
        Check("つなぎの使い回し: 切れていたらつなぎ直して移せる", again && inbox.Mails.All(mail => mail.Uid != 2), problem);

        // 偽のサーバーを替えたら（試験の中だけ）、前のサーバーへのつなぎは使わない
        var other = Server(true, true);
        Use(other);
        MailClient.Refresh(new List<MailAccount> { account }, Store("reuse-other"), item => "secret", sync);
        Check("つなぎの使い回し: つなぐ先が替わったらつなぎ直す", other.Connections == 1, other.Connections + " 回つないだ");
    }

    /// <summary>
    /// サーバーが「できた」と答えたのに、メールが元のフォルダに残る（2026-11-30。利用者のサーバーで、ごみ箱へ移したのに残り、知らせも出なかった）。
    /// 移す・完全に削除のあとに、元のフォルダにまだあるかをサーバーで確かめ、残っていれば失敗として、残った数と頼んだ先を知らせる。
    /// </summary>
    private static void ServerSaysDoneButKeeps()
    {
        foreach (var setting in new[] { Tuple.Create(false, false), Tuple.Create(true, false), Tuple.Create(false, true), Tuple.Create(true, true) })
        {
            var server = Server(setting.Item1, setting.Item2);
            var trash = server.Box("Trash");
            trash.Add("one");
            trash.Add("two");
            trash.Add("three");
            server.Box("Deleted Items");
            server.IgnoreChanges = true;
            Use(server);
            bool authFailed;
            string problem;
            var name = "（UIDPLUS " + (setting.Item1 ? "あり" : "なし") + "・MOVE " + (setting.Item2 ? "あり" : "なし") + "）";
            var moved = MailClient.Move(Account(), "secret", Store("ignored-move" + name), "Trash", new List<uint> { 1, 2, 3 }, trash.Validity, "Deleted Items", out authFailed, out problem);
            Check("できたと答えて移さないサーバー" + name + ": 失敗として知らせる", !moved && problem != null && problem.Contains("3 通"), problem);
            var expunged = MailClient.Expunge(Account(), "secret", Store("ignored-expunge" + name), "Trash", new List<uint> { 1, 2 }, trash.Validity, out authFailed, out problem);
            Check("できたと答えて消さないサーバー" + name + ": 失敗として知らせる", !expunged && problem != null && problem.Contains("2 通"), problem);
        }

        // 移す先が、サーバーの上では元と同じ入れ物（別名）: 元の番号は無くなるが、新しい番号で元に入り直す
        foreach (var setting in new[] { Tuple.Create(false, false), Tuple.Create(true, false), Tuple.Create(true, true) })
        {
            var server = Server(setting.Item1, setting.Item2);
            var trash = server.Box("Trash");
            trash.Add("one");
            trash.Add("two");
            trash.Add("three");
            trash.Add("keep");
            server.Box("Deleted Items");
            server.Redirect["Deleted Items"] = "Trash";
            Use(server);
            bool authFailed;
            string problem;
            var name = "（UIDPLUS " + (setting.Item1 ? "あり" : "なし") + "・MOVE " + (setting.Item2 ? "あり" : "なし") + "）";
            var moved = MailClient.Move(Account(), "secret", Store("alias-move" + name), "Trash", new List<uint> { 1, 2, 3 }, trash.Validity, "Deleted Items", out authFailed, out problem);
            Check("移す先が元と同じ入れ物" + name + ": 失敗として知らせる", !moved && problem != null && problem.Contains("減っていません"), problem);
        }
        {
            // ふつうに移せたときは、知らせない
            var server = Server(true, true);
            var trash = server.Box("Trash");
            trash.Add("one");
            trash.Add("two");
            server.Box("Deleted Items");
            Use(server);
            bool authFailed;
            string problem;
            var moved = MailClient.Move(Account(), "secret", Store("alias-ok"), "Trash", new List<uint> { 1 }, trash.Validity, "Deleted Items", out authFailed, out problem);
            Check("ふつうに移せたら、できたとする", moved, problem);
        }
    }

    /// <summary>
    /// サーバーとのやり取りの記録（2026-11-30。推し量っては直せない不具合のため）。頼んだ命令と答えが残り、パスワード（AUTHENTICATE PLAIN の中身）は残らない。
    /// </summary>
    private static void ProtocolLog()
    {
        var log = Path.Combine(Store("log"), "imap-log.txt");
        MailLog.File = log;
        try
        {
            var server = Server(true, true);
            var trash = server.Box("Trash");
            trash.Add("one");
            server.Box("Deleted Items");
            Use(server);
            bool authFailed;
            string problem;
            MailClient.Move(Account(), "secret", Store("log-move"), "Trash", new List<uint> { 1 }, trash.Validity, "Deleted Items", out authFailed, out problem);
            var text = File.Exists(log) ? File.ReadAllText(log) : string.Empty;
            Check("記録: 移す命令とサーバーの答えが残る", text.Contains("MOVE") && text.Contains("S: "), text.Length > 300 ? text.Substring(0, 300) : text);
            var secret = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0me@example.invalid\0secret"));
            Check("記録: パスワードを残さない", !text.Contains("secret") && !text.Contains(secret) && text.Contains("記録しない"));
        }
        finally
        {
            MailLog.File = null;
        }
    }

    /// <summary>
    /// 逆順の範囲を空として扱うサーバー（2026-11-30。利用者のサーバー Courier-IMAP。一覧の新しい順に選んだ番号を 171:169 と送り、移す・消すが「OK」のまま何もしなかった。
    /// 確かめの検索も同じ逆順で送ったので、すり抜けて知らせも出なかった）。番号は小さい順に送り、確かめは送った範囲に頼らない。
    /// </summary>
    private static void ReversedRange()
    {
        foreach (var setting in new[] { Tuple.Create(false, false), Tuple.Create(true, false), Tuple.Create(true, true) })
        {
            var name = "（UIDPLUS " + (setting.Item1 ? "あり" : "なし") + "・MOVE " + (setting.Item2 ? "あり" : "なし") + "）";
            {
                var server = Server(setting.Item1, setting.Item2);
                server.ReversedRangeIsEmpty = true;
                var trash = server.Box("Trash");
                for (var i = 0; i < 5; i++) trash.Add("mail" + i);
                var deleted = server.Box("Deleted Items");
                Use(server);
                bool authFailed;
                string problem;
                var moved = MailClient.Move(Account(), "secret", Store("reversed-move" + name), "Trash", new List<uint> { 5, 4, 3, 1 }, trash.Validity, "Deleted Items", out authFailed, out problem);
                Check("逆順の範囲を空にするサーバー" + name + ": 新しい順に選んだ4通を移せる", moved && trash.Mails.Where(mail => !mail.Flags.Contains("\\Deleted")).Select(mail => mail.Uid).SequenceEqual(new uint[] { 2 }) && deleted.Mails.Count == 4,
                      problem ?? "残り（削除の印の無いもの） " + string.Join(",", trash.Mails.Where(mail => !mail.Flags.Contains("\\Deleted")).Select(mail => mail.Uid)) + "・移す先 " + deleted.Mails.Count);
            }
            {
                var server = Server(setting.Item1, setting.Item2);
                server.ReversedRangeIsEmpty = true;
                var trash = server.Box("Trash");
                for (var i = 0; i < 3; i++) trash.Add("mail" + i);
                Use(server);
                bool authFailed;
                string problem;
                var expunged = MailClient.Expunge(Account(), "secret", Store("reversed-expunge" + name), "Trash", new List<uint> { 3, 2, 1 }, trash.Validity, out authFailed, out problem);
                var gone = setting.Item1 ? trash.Mails.Count == 0 : trash.Mails.All(mail => mail.Flags.Contains("\\Deleted"));
                Check("逆順の範囲を空にするサーバー" + name + ": 新しい順に選んだ3通を完全に削除できる", expunged && gone, problem);
            }
        }
        {
            // 確かめを、送った範囲に頼らない: 番号の並べ方に関わらず、何もしないサーバーなら知らせる
            var server = Server(true, true);
            server.ReversedRangeIsEmpty = true;
            server.IgnoreChanges = true;
            var trash = server.Box("Trash");
            for (var i = 0; i < 3; i++) trash.Add("mail" + i);
            server.Box("Deleted Items");
            Use(server);
            bool authFailed;
            string problem;
            var moved = MailClient.Move(Account(), "secret", Store("reversed-ignored"), "Trash", new List<uint> { 3, 2, 1 }, trash.Validity, "Deleted Items", out authFailed, out problem);
            Check("逆順の範囲を空にして何もしないサーバー: 失敗として知らせる", !moved && problem != null, problem);
        }
    }

    private static void ExpungeOnlyTheChosen()
    {
        foreach (var uidPlus in new[] { false, true })
        {
            var server = Server(uidPlus, false);
            var inbox = server.Box("INBOX");
            inbox.Add("one");
            inbox.Add("two");
            server.OtherClientDeletes = 2;
            Use(server);
            bool authFailed;
            string problem;
            var done = MailClient.Expunge(Account(), "secret", Store("expunge-" + uidPlus), "INBOX", new List<uint> { 1 }, inbox.Validity, out authFailed, out problem);
            var name = "完全に削除（UIDPLUS " + (uidPlus ? "あり" : "なし") + "）";
            Check(name + ": できた", done, problem);
            Check(name + ": ほかのメーラーが印を付けたメール（UID 2）は残る", inbox.Mails.Any(mail => mail.Uid == 2));
            if (uidPlus) Check(name + ": 選んだメール（UID 1）は消し去る", inbox.Mails.All(mail => mail.Uid != 1));
            else
            {
                Check(name + ": EXPUNGE・CLOSE を送らない", !server.Sent(" EXPUNGE") && !server.Sent(" CLOSE"), string.Join(" | ", server.Log));
                Check(name + ": 選んだメール（UID 1）には削除の印", inbox.Mails.Any(mail => mail.Uid == 1 && mail.Flags.Contains("\\Deleted")));
            }
        }
    }

    /// <summary>移す: MOVE が無いサーバーでも、ほかのメーラーが印を付けたメールを消さない。MOVE があれば MOVE。</summary>
    private static void MoveWithoutMove()
    {
        foreach (var setting in new[] { Tuple.Create(false, false), Tuple.Create(true, false), Tuple.Create(false, true), Tuple.Create(true, true) })
        {
            var server = Server(setting.Item1, setting.Item2);
            var inbox = server.Box("INBOX");
            inbox.Add("one");
            inbox.Add("two");
            server.OtherClientDeletes = 2;
            Use(server);
            bool authFailed;
            string problem;
            var done = MailClient.Move(Account(), "secret", Store("move-" + setting.Item1 + setting.Item2), "INBOX", new List<uint> { 1 }, inbox.Validity, "Trash", out authFailed, out problem);
            var name = "ごみ箱へ移す（UIDPLUS " + (setting.Item1 ? "あり" : "なし") + "・MOVE " + (setting.Item2 ? "あり" : "なし") + "）";
            Check(name + ": できた", done, problem);
            Check(name + ": ごみ箱に入った", server.Box("Trash").Mails.Any(mail => mail.Subject == "one"));
            Check(name + ": ほかのメーラーが印を付けたメール（UID 2）は残る", inbox.Mails.Any(mail => mail.Uid == 2), string.Join(" | ", server.Log));
            if (!setting.Item1 && !setting.Item2) Check(name + ": EXPUNGE・CLOSE を送らない", !server.Sent(" EXPUNGE") && !server.Sent(" CLOSE"));
        }
    }

    /// <summary>番号が振り直されていたら（UIDVALIDITY が違う）、何もしない。</summary>
    private static void WrongValidityDoesNothing()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("one");
        Use(server);
        bool authFailed;
        string problem;
        var done = MailClient.Expunge(Account(), "secret", Store("validity"), "INBOX", new List<uint> { 1 }, inbox.Validity + 1, out authFailed, out problem);
        Check("番号の振り直しのあとの完全に削除: しない", !done && inbox.Mails.Count == 1 && !inbox.Mails[0].Flags.Contains("\\Deleted"), problem);
        var moved = MailClient.Move(Account(), "secret", Store("validity2"), "INBOX", new List<uint> { 1 }, inbox.Validity + 1, "Trash", out authFailed, out problem);
        Check("番号の振り直しのあとの移す: しない", !moved && inbox.Mails.Count == 1 && server.Box("Trash").Mails.Count == 0, problem);
    }

    /// <summary>ごみ箱を空にする: 数えたメールだけを消し、そのあとに入ったメールは消さない。</summary>
    private static void EmptyTrashOnlyCounted()
    {
        var server = Server(true, true);
        var trash = server.Box("Trash");
        trash.Add("a");
        trash.Add("b");
        Use(server);
        uint validity;
        bool authFailed;
        string problem;
        var uids = MailClient.ListUids(Account(), "secret", "Trash", out validity, out authFailed, out problem);
        trash.Add("arrived later");
        var count = MailClient.EmptyFolder(Account(), "secret", Store("empty"), "Trash", validity, uids, out authFailed, out problem);
        Check("ごみ箱を空にする: 数えた2通だけを消す", count == 2 && trash.Mails.Count == 1 && trash.Mails[0].Subject == "arrived later", problem);
    }

    /// <summary>
    /// 逆順の範囲を空にするサーバー（Courier-IMAP）でも、スター付き・下書き・探した結果を全部読める（2026-11-30。利用者の不具合: SEARCH は「15 21 22」と答えたのに、
    /// 新しい順のまま「UID FETCH 22:21,15」と頼んだので 15 の1通しか返らず、下書きは「7:6」で1通も返らなかった）。
    /// </summary>
    private static void HitsWithReversedRange()
    {
        var server = Server(true, true);
        server.ReversedRangeIsEmpty = true;
        server.Box("Drafts").Use = "\\Drafts";
        var drafts = server.Box("Drafts");
        drafts.Add("memo a", "\\Draft");
        drafts.Add("memo b", "\\Draft");
        var inbox = server.Box("INBOX");
        inbox.Add("star 1", "\\Flagged");
        inbox.Add("plain");
        inbox.Add("star 2", "\\Flagged");
        inbox.Add("star 3", "\\Flagged");
        inbox.Add("find me");
        inbox.Add("find me too");
        Use(server);
        var account = Account();
        var states = MailClient.Refresh(new List<MailAccount> { account }, Store("reversed-hits"), item => "secret", null);
        Check("逆順の範囲を空にするサーバー: スター付きを全部読める", states[0].Starred.Count == 3, string.Join(",", states[0].Starred.Select(hit => hit.Item.Subject)));
        Check("逆順の範囲を空にするサーバー: 下書きを全部読める", states[0].Drafts.Count == 2, string.Join(",", states[0].Drafts.Select(hit => hit.Item.Subject)));
        bool authFailed;
        string problem;
        var found = MailClient.Search(account, "secret", states[0].Folders, "find", out authFailed, out problem);
        Check("逆順の範囲を空にするサーバー: 探した結果を全部読める", found != null && found.Count == 2, (found != null ? string.Join(",", found.Select(hit => hit.Item.Subject)) : "null") + " " + problem);
    }

    /// <summary>
    /// 下書きを読んだ（EXAMINE）あとに、同じつなぎで下書きのフォルダへ入れられる（2026-11-30。利用者の不具合: 下書きを編集して保存すると
    /// 「APPEND … NO Current box is selected READ-ONLY」。Courier-IMAP は UNSELECT を持たず、読むだけで開いたフォルダへの APPEND を断る）。
    /// </summary>
    private static void AppendAfterExamine()
    {
        var server = Server(true, false);
        server.NoUnselect = true;
        server.AppendRefusesExamined = true;
        server.Box("Drafts").Use = "\\Drafts";
        var drafts = server.Box("Drafts");
        drafts.Add("memo", "\\Draft", "\\Seen");
        Use(server);
        var account = Account();
        var store = Store("append-after-examine");
        bool marked, authFailed;
        string problem;
        var index = MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", null);
        var validity = index[0].Drafts.Count > 0 ? index[0].Drafts[0].UidValidity : 0;
        var read = MailClient.Read(account, "secret", store, "Drafts", drafts.Mails[0].Uid, validity, false, out marked, out authFailed, out problem);
        var message = new MimeKit.MimeMessage();
        message.Subject = "edited memo";
        message.Body = new MimeKit.TextPart("plain") { Text = "body" };
        var ok = MailClient.Append(account, "secret", "Drafts", message, MailKit.MessageFlags.Draft, out authFailed, out problem);
        Check("書ける形で開いて入れても、CLOSE を送らない（削除の印のメールを消し去らない）", !server.Sent(" CLOSE") && !server.Sent(" EXPUNGE"), string.Join(" | ", server.Log.Skip(Math.Max(0, server.Log.Count - 4))));
        Check("読むだけで開いた下書きのフォルダへ、同じつなぎで入れられる（UNSELECT の無いサーバー）", read != null && ok && drafts.Mails.Any(mail => mail.Subject == "edited memo"), problem + " | " + string.Join(" | ", server.Log.Skip(Math.Max(0, server.Log.Count - 8))));
    }

    /// <summary>
    /// 読み直すと、下書きのフォルダのメール（削除の印の無いもの）が、アカウントの Drafts に新しい順で入る（2026-11-30。読む欄の上の「下書き」の段に出すため）。
    /// ほかのフォルダのメールは入れない。
    /// </summary>
    private static void DraftsList()
    {
        var server = Server(true, true);
        server.Box("Drafts").Use = "\\Drafts";
        var drafts = server.Box("Drafts");
        drafts.Add("old memo", "\\Draft");
        drafts.Add("gone memo", "\\Draft", "\\Deleted");
        drafts.Add("new memo", "\\Draft").Body = "memo first line";
        server.Box("INBOX").Add("not a draft");
        Use(server);
        var account = Account();
        var states = MailClient.Refresh(new List<MailAccount> { account }, Store("drafts"), item => "secret", null);
        var subjects = states[0].Drafts.Select(hit => hit.Item.Subject).ToList();
        Check("下書きの段: 下書きのフォルダの、削除の印の無いメールを新しい順に", states[0].Problem == null && subjects.SequenceEqual(new[] { "new memo", "old memo" })
              && states[0].Drafts.All(hit => hit.Folder == "Drafts" && hit.UidValidity != 0), string.Join(",", subjects) + " " + states[0].Problem);
        server.RefusePartialBody = true;
        states = MailClient.Refresh(new List<MailAccount> { account }, Store("drafts-no-preview"), item => "secret", null);
        Check("下書きの段: 本文の頭を読めないサーバーでも、下書きは並ぶ", states[0].Drafts.Select(hit => hit.Item.Subject).SequenceEqual(new[] { "new memo", "old memo" }), string.Join(",", states[0].Drafts.Select(hit => hit.Item.Subject)) + " " + states[0].Problem);
        server.RefusePartialBody = false;
        states = MailClient.Refresh(new List<MailAccount> { account }, Store("drafts-again"), item => "secret", null);
        var newest = states[0].Drafts.FirstOrDefault();
        Check("下書きの段: 本文の頭も読む（件名の無い下書きを見分けるため）", newest != null && (newest.Item.Preview ?? string.Empty).StartsWith("memo first line", StringComparison.Ordinal),
              (newest != null ? newest.Item.Preview : null) + " | " + string.Join(" | ", server.Log.Where(line => line.Contains("FETCH")).Take(6)));
    }

    /// <summary>
    /// 一覧に出す本文の頭（2026-12-04。MailClient.Previews）: 頼んだメールの本文の頭を返し、手元の一覧にも書く（次の読み込みでも残る）。本文の無いメールは空の文字。
    /// 番号が振り直されていれば書かない。長い本文は PreviewLength で切る。読めないサーバーでは空を返し、一覧は壊さない。
    /// </summary>
    private static void ListPreviews()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("first").Body = "hello first body";
        inbox.Add("second").Body = new string('x', 500);
        inbox.Add("third").Body = string.Empty;
        Use(server);
        var account = Account();
        var store = Store("previews");
        var sync = new Dictionary<string, HashSet<string>> { { account.Name, new HashSet<string> { "INBOX" } } };
        MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        var dir = MailStore.FolderPath(store, account, "INBOX");
        var index = MailStore.Load(dir);
        var uids = index.Messages.Select(item => item.Uid).ToList();
        bool authFailed;
        string problem;
        var got = MailClient.Previews(account, "secret", store, "INBOX", index.UidValidity, uids, out authFailed, out problem);
        var bySubject = index.Messages.ToDictionary(item => item.Subject, item => item.Uid);
        string first, second, third;
        got.TryGetValue(bySubject["first"], out first);
        got.TryGetValue(bySubject["second"], out second);
        got.TryGetValue(bySubject["third"], out third);
        Check("本文の頭: 頼んだメールの本文の頭を返す", problem == null && first != null && first.StartsWith("hello first body", StringComparison.Ordinal), first + " | " + problem);
        Check("本文の頭: 長い本文は切る", second != null && second.Length <= MailClient.PreviewLength, second == null ? "null" : second.Length.ToString());
        Check("本文の頭: 本文の無いメールは空の文字（読み直し続けない）", third != null && third.Length == 0, third ?? "null");
        var again = MailStore.Load(dir);
        Check("本文の頭: 手元の一覧に書く（次の読み込みでも残る）", again.Messages.First(item => item.Uid == bySubject["first"]).Preview == first && again.Messages.All(item => item.Preview != null),
              string.Join(" | ", again.Messages.Select(item => item.Subject + "=" + (item.Preview ?? "null"))));
        MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        Check("本文の頭: 読み直し（合わせ）でも消えない", MailStore.Load(dir).Messages.First(item => item.Uid == bySubject["first"]).Preview == first, null);
        var wrong = MailClient.Previews(account, "secret", Store("previews-wrong"), "INBOX", index.UidValidity + 1, uids, out authFailed, out problem);
        Check("本文の頭: 番号が振り直されていれば読まない", wrong.Count == 0 && problem != null, problem);
        server.RefusePartialBody = true;
        var refused = MailClient.Previews(account, "secret", Store("previews-refused"), "INBOX", index.UidValidity, uids, out authFailed, out problem);
        server.RefusePartialBody = false;
        Check("本文の頭: 読めないサーバーでも落ちない", refused != null, problem);
    }

    /// <summary>サーバーが頼んでいないメールの知らせを混ぜて返しても、一覧・探した結果・星付きに混ぜない。2回目の合わせも止まらない。</summary>
    private static void UnsolicitedFetch()
    {
        var server = Server(true, true);
        server.Unsolicited = true;
        var inbox = server.Box("INBOX");
        inbox.Add("first", "\\Seen");
        inbox.Add("second flagged", "\\Flagged");
        inbox.Add("third");
        Use(server);
        var store = Store("unsolicited");
        var account = Account();
        var sync = new Dictionary<string, HashSet<string>> { { account.Name, new HashSet<string> { "INBOX" } } };
        var states = MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        var index = MailStore.Load(MailStore.FolderPath(store, account, "INBOX"));
        Check("合わせ: 3通が1行ずつ", index.Messages.Count == 3 && index.Messages.Select(item => item.Uid).Distinct().Count() == 3, states[0].Problem);
        inbox.Add("fourth");
        states = MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        index = MailStore.Load(MailStore.FolderPath(store, account, "INBOX"));
        Check("合わせ（2回目）: 止まらずに4通", states[0].Problem == null && index.Messages.Count == 4, states[0].Problem);
        Check("星付き: 星のメールだけ、件名つき", states[0].Starred.Count == 1 && states[0].Starred[0].Item.Subject == "second flagged");
        bool authFailed;
        string problem;
        var hits = MailClient.Search(account, "secret", states[0].Folders, "third", out authFailed, out problem);
        Check("探す: 当たったメールだけ、件名つき", hits != null && hits.Count == 1 && hits[0].Item.Subject == "third", problem);
        // 空白で区切った語の全部を含むメール（並びは問わない。2026-12-14。利用者の希望）
        var both = MailClient.Search(account, "secret", states[0].Folders, "flagged second", out authFailed, out problem);
        Check("探す: 空白で区切った語の全部を含むメール（並びは問わない）", both != null && both.Count == 1 && both[0].Item.Subject == "second flagged", problem + " " + (both == null ? "null" : string.Join(",", both.Select(hit => hit.Item.Subject))));
        var none = MailClient.Search(account, "secret", states[0].Folders, "third second", out authFailed, out problem);
        Check("探す: 語の一部しか含まないメールは出さない", none != null && none.Count == 0, problem + " " + (none == null ? "null" : string.Join(",", none.Select(hit => hit.Item.Subject))));
        var phrase = MailClient.Search(account, "secret", states[0].Folders, "\"flagged second\"", out authFailed, out problem);
        Check("探す: \"…\" で囲んだ語は並びのまま探す", phrase != null && phrase.Count == 0, problem + " " + (phrase == null ? "null" : string.Join(",", phrase.Select(hit => hit.Item.Subject))));
        // 見つけたメールをフォルダごとに渡し、その間はつなぎを手放している（2026-12-13。利用者の希望: 探しながら、見つかったメールを読みたい）
        var parts = new List<string>();
        var otherDone = new List<bool>();
        var again = MailClient.Search(account, "secret", states[0].Folders, "third", out authFailed, out problem, null, null, null, part =>
        {
            parts.Add(string.Join(",", part.Select(hit => hit.Item.Subject)));
            bool otherAuth;
            string otherProblem;
            otherDone.Add(System.Threading.Tasks.Task.Run(() => MailClient.FolderList(account, "secret", out otherAuth, out otherProblem)).Wait(5000));
        });
        Check("探す: 見つけたメールを見つけたときに渡す（全部の結果と同じ）", again != null && parts.Count == 1 && parts[0] == "third", string.Join(" | ", parts) + " " + problem);
        Check("探す: 見つけたメールを渡す間は、ほかの頼みを待たせない（つなぎを手放している）", otherDone.Count == 1 && otherDone[0], string.Join(",", otherDone));
        Check("未読の数を数えた順番が付く", states[0].Folders.All(folder => !folder.Selectable || folder.Observed > 0));
    }

    /// <summary>合わせで、増えたメールの印を見出しと一緒に読んだら、同じメールの印をもう一度読まない（2026-11-29 のレビュー）。前からあるメールの印は読む。</summary>
    private static void FlagsOnce()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("first");
        inbox.Add("second");
        Use(server);
        var store = Store("flags-once");
        var account = Account();
        var sync = new Dictionary<string, HashSet<string>> { { account.Name, new HashSet<string> { "INBOX" } } };
        Func<int> flagsOnly = () => server.Log.Count(line => line.IndexOf("FETCH", StringComparison.OrdinalIgnoreCase) >= 0
            && line.IndexOf("FLAGS", StringComparison.OrdinalIgnoreCase) >= 0 && line.IndexOf("ENVELOPE", StringComparison.OrdinalIgnoreCase) < 0);
        MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        Check("初めての合わせ: 増えたメールの印を読み直さない", flagsOnly() == 0, string.Join(" | ", server.Log.Where(line => line.IndexOf("FETCH", StringComparison.OrdinalIgnoreCase) >= 0)));
        inbox.Mails[0].Flags.Add("\\Seen");
        server.Log.Clear();
        MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", sync);
        var index = MailStore.Load(MailStore.FolderPath(store, account, "INBOX"));
        Check("2回目の合わせ: 前からあるメールの印は読む", flagsOnly() == 1 && index.Messages.First(item => item.Uid == inbox.Mails[0].Uid).Seen);
    }

    /// <summary>フォルダの一覧に、サーバー上の名前・サーバーの印・役をどう選んだかが載る（画面の行とポップアップに出す。2026-11-29）。印の付いたフォルダを名前より先に選ぶ。</summary>
    private static void RoleMarks()
    {
        var server = Server(true, true);
        server.Box("Deleted Items").Use = "\\Trash";
        server.Box("Sent");
        Use(server);
        var account = Account();
        var states = MailClient.Refresh(new List<MailAccount> { account }, Store("marks"), item => "secret", null);
        var folders = states[0].Folders;
        var trash = folders.FirstOrDefault(folder => folder.Role == "trash");
        var plain = folders.FirstOrDefault(folder => folder.FullName == "Trash");
        var sent = folders.FirstOrDefault(folder => folder.Role == "sent");
        Check("サーバーの印のあるフォルダをごみ箱に選ぶ", trash != null && trash.FullName == "Deleted Items" && trash.RoleSource == "サーバーの印" && trash.Marks == "\\Trash" && trash.ServerName == "Deleted Items",
            trash == null ? states[0].Problem : trash.FullName + " / " + trash.RoleSource + " / " + trash.Marks);
        Check("名前が同じだけのフォルダは、ふつうのフォルダとして名前のまま", plain != null && plain.Role == null && plain.Name == "Trash" && plain.Marks.Length == 0);
        Check("印の無いフォルダは、よくある名前から選んだと分かる", sent != null && sent.RoleSource == "よくある名前" && sent.Name == "送信済み" && sent.ServerName == "Sent" && sent.Marks.Length == 0);
    }

    /// <summary>
    /// フォルダを作る・名前を変える・移す・消す（2026-11-30。利用者の希望）。消すのは、中にフォルダが無く、中のメールの数が画面で見た数と同じときだけ
    /// （画面で見たあとに届いたメールまで、確かめずに消さないように）。移す先に自分の中は選べない。
    /// </summary>
    private static void Folders()
    {
        var server = Server(true, true);
        server.Box("Projects");
        server.Box("Projects/Old").Add("old mail");
        server.Box("Keep").Add("a");
        Use(server);
        var account = Account();
        var store = Store("folders");
        bool authFailed;
        string problem;
        var made = MailClient.CreateFolder(account, "secret", null, "New", out authFailed, out problem);
        Check("フォルダ: 一番上に作る", made == "New" && server.Boxes.Any(box => box.Name == "New"), made + " / " + problem);
        made = MailClient.CreateFolder(account, "secret", "Projects", "Sub", out authFailed, out problem);
        Check("フォルダ: 中に作る", made == "Projects/Sub" && server.Boxes.Any(box => box.Name == "Projects/Sub"), made + " / " + problem);
        made = MailClient.CreateFolder(account, "secret", null, "a/b", out authFailed, out problem);
        Check("フォルダ: 名前に区切りの字は使えない", made == null && !server.Boxes.Any(box => box.Name == "a/b" || box.Name == "a"), problem);

        var moved = MailClient.MoveFolder(account, "secret", store, "New", "Projects", "Renamed", out authFailed, out problem);
        Check("フォルダ: 移して名前を変える", moved == "Projects/Renamed" && server.Boxes.Any(box => box.Name == "Projects/Renamed") && !server.Boxes.Any(box => box.Name == "New"), moved + " / " + problem);
        moved = MailClient.MoveFolder(account, "secret", store, "Projects", "Projects/Old", null, out authFailed, out problem);
        Check("フォルダ: 自分の中へは移さない", moved == null && server.Boxes.Any(box => box.Name == "Projects"), problem);
        moved = MailClient.MoveFolder(account, "secret", store, "Projects", null, "Work", out authFailed, out problem);
        Check("フォルダ: 中のフォルダも一緒に移る", moved == "Work" && server.Boxes.Any(box => box.Name == "Work/Old") && server.Boxes.Any(box => box.Name == "Work/Sub"), moved + " / " + problem);

        server.Box("Work/v1.2");
        moved = MailClient.RenameFolder(account, "secret", store, "Work/v1.2", "v1.3", out authFailed, out problem);
        Check("フォルダ: 名前だけ変える（名前の「.」で親を推し量らない）", moved == "Work/v1.3" && server.Boxes.Any(box => box.Name == "Work/v1.3"), moved + " / " + problem);
        var deleted = MailClient.DeleteFolder(account, "secret", store, "Work", 0, 0, 0, out authFailed, out problem);
        Check("フォルダ: 中にフォルダがあれば消さない", !deleted && server.Boxes.Any(box => box.Name == "Work"), problem);
        int keepCount;
        uint keepNext, keepValidity;
        MailClient.FolderStatus(account, "secret", "Keep", out keepCount, out keepNext, out keepValidity, out authFailed, out problem);
        deleted = MailClient.DeleteFolder(account, "secret", store, "Keep", 0, keepNext, keepValidity, out authFailed, out problem);
        Check("フォルダ: 中のメールの数が見た数と違えば消さない", !deleted && server.Boxes.Any(box => box.Name == "Keep"), problem);
        deleted = MailClient.DeleteFolder(account, "secret", store, "Keep", keepCount, keepNext, keepValidity, out authFailed, out problem);
        Check("フォルダ: 見た数のとおりなら消す", deleted && !server.Boxes.Any(box => box.Name == "Keep"), problem);
        deleted = MailClient.DeleteFolder(account, "secret", store, "INBOX", 0, 0, 0, out authFailed, out problem);
        Check("フォルダ: 受信トレイは消さない", !deleted && server.Boxes.Any(box => box.Name == "INBOX"), problem);
    }

    /// <summary>フォルダの操作の安全の決まり（2026-11-30 のレビュー）。</summary>
    private static void FolderSafety()
    {
        bool authFailed;
        string problem;
        // 役のフォルダを中に持つフォルダは、名前を変える・移すをしない（設定や印の名前が変わり、送信済み・下書き・ごみ箱が見つからなくなる）
        var server = Server(true, true);
        server.Box("Holder");
        server.Box("Holder/Sent").Use = "\\Sent";
        server.Box("Mailbox");
        server.Box("Mailbox/Drafts");
        Use(server);
        var account = Account();
        account.Drafts = "Mailbox/Drafts";
        var store = Store("folder-safety");
        var moved = MailClient.RenameFolder(account, "secret", store, "Holder", "Other", out authFailed, out problem);
        Check("フォルダ: 中に役の印のフォルダがあれば名前を変えない", moved == null && server.Boxes.Any(box => box.Name == "Holder/Sent"), problem);
        moved = MailClient.MoveFolder(account, "secret", store, "Mailbox", "Holder", null, out authFailed, out problem);
        Check("フォルダ: 中に設定の特別なフォルダがあれば移さない", moved == null && server.Boxes.Any(box => box.Name == "Mailbox/Drafts"), problem);
        // 一番上に、役のよくある名前のフォルダを作らない（印の無いサーバーで、ごみ箱などの役が新しいフォルダに移りうる）
        var made = MailClient.CreateFolder(account, "secret", null, "Junk", out authFailed, out problem);
        Check("フォルダ: 一番上に役のよくある名前のフォルダは作らない", made == null && !server.Boxes.Any(box => box.Name == "Junk"), problem);
        // 作ったら購読する（購読したフォルダだけを出すメーラーでも見えるように）
        server.Log.Clear();
        made = MailClient.CreateFolder(account, "secret", null, "Plain", out authFailed, out problem);
        Check("フォルダ: 作ったら購読する", made == "Plain" && server.Sent("SUBSCRIBE"), made + " / " + problem);
        // 入れ物だけのフォルダ（\Noselect）は、数えずに消せる
        server.Box("Shell").NoSelect = true;
        var deleted = MailClient.DeleteFolder(account, "secret", store, "Shell", 0, 0, 0, out authFailed, out problem);
        Check("フォルダ: 入れ物だけのフォルダは数えずに消す", deleted && !server.Boxes.Any(box => box.Name == "Shell"), problem);
        // 数が同じでも、確かめたあとに新しいメールが届いていれば消さない（UIDNEXT も比べる）
        var box2 = server.Box("Busy");
        box2.Add("one");
        int count;
        uint next, busyValidity;
        MailClient.FolderStatus(account, "secret", "Busy", out count, out next, out busyValidity, out authFailed, out problem);
        box2.Mails.Clear();
        box2.Add("new one");
        deleted = MailClient.DeleteFolder(account, "secret", store, "Busy", count, next, busyValidity, out authFailed, out problem);
        Check("フォルダ: 数が同じでも、確かめたあとに届いたメールがあれば消さない", !deleted && server.Boxes.Any(box => box.Name == "Busy"), problem);
        // 名前を変えたら、中のフォルダの手元の写しも消す
        server.Box("Tree");
        server.Box("Tree/Leaf");
        foreach (var name in new[] { "Tree", "Tree/Leaf" }) Directory.CreateDirectory(MailStore.FolderPath(store, account, name));
        moved = MailClient.RenameFolder(account, "secret", store, "Tree", "Grove", out authFailed, out problem);
        Check("フォルダ: 名前を変えたら、中のフォルダの手元の写しも消す", moved == "Grove" && !Directory.Exists(MailStore.FolderPath(store, account, "Tree")) && !Directory.Exists(MailStore.FolderPath(store, account, "Tree/Leaf")), moved + " / " + problem);

        // フォルダの根を設定していれば、根の外へ移す・根の外に作るをしない（一覧に出なくなり、戻す道が無くなる）
        var rooted = Server(true, true);
        rooted.Box("Mail");
        rooted.Box("Mail/A");
        rooted.Box("Sent").Use = "\\Sent";
        Use(rooted);
        var account2 = Account();
        account2.Root = "Mail";
        moved = MailClient.MoveFolder(account2, "secret", store, "Mail/A", "INBOX", null, out authFailed, out problem);
        Check("フォルダ: 根の外へは移さない", moved == null && rooted.Boxes.Any(box => box.Name == "Mail/A"), problem);
        made = MailClient.CreateFolder(account2, "secret", "Sent", "X", out authFailed, out problem);
        Check("フォルダ: 根の外には作らない", made == null && !rooted.Boxes.Any(box => box.Name == "Sent/X"), problem);
        made = MailClient.CreateFolder(account2, "secret", null, "B", out authFailed, out problem);
        Check("フォルダ: 一番上に作るのは根の直下", made == "Mail/B", made + " / " + problem);

        // 別のスレッドのレビュー（2026-11-30）
        var third = Server(true, true);
        third.Box("Archive");
        third.Box("Archive/Junk");
        third.Box("Swap").Add("seen mail");
        third.Box("Taken");
        third.Box("Victim");
        Use(third);
        var account3 = Account();
        // 確かめたあとに番号が振り直されて（UIDVALIDITY が変わって）中身が入れ替わったら、通数と UIDNEXT が同じでも消さない
        int swapCount;
        uint swapNext;
        uint swapValidity;
        MailClient.FolderStatus(account3, "secret", "Swap", out swapCount, out swapNext, out swapValidity, out authFailed, out problem);
        var swap = third.Box("Swap");
        swap.Validity = 999;
        swap.Mails.Clear();
        swap.Mails.Add(new FakeMail { Uid = swapNext - 1, Subject = "other mail" });
        deleted = MailClient.DeleteFolder(account3, "secret", store, "Swap", swapCount, swapNext, swapValidity, out authFailed, out problem);
        Check("フォルダ: 確かめたあとに番号が振り直されたら消さない", !deleted && third.Boxes.Any(box => box.Name == "Swap"), problem);
        // 役のよくある名前のフォルダを、名前を変えずに一番上へ移さない（ごみ箱の役が移り、移したメールに完全な削除が効く）
        moved = MailClient.MoveFolder(account3, "secret", store, "Archive/Junk", null, null, out authFailed, out problem);
        Check("フォルダ: 役のよくある名前のフォルダを一番上へ移さない", moved == null && third.Boxes.Any(box => box.Name == "Archive/Junk"), problem);
        // 名前の変更がサーバーで断られたら、購読を外さない
        third.Log.Clear();
        moved = MailClient.RenameFolder(account3, "secret", store, "Victim", "Taken", out authFailed, out problem);
        Check("フォルダ: 名前の変更が断られたら購読を外さない", moved == null && !third.Sent("UNSUBSCRIBE"), problem);
    }

    /// <summary>HTML のメールの下ごしらえ（2026-11-29。読む欄の WebView2 に渡す前）: CSP を一番前に入れる・cid: を仮の場所に・外の画像を見分ける。</summary>
    private static void HtmlPrepare()
    {
        var html = "<html><head><meta http-equiv=\"Content-Security-Policy\" content=\"img-src *\"><title>t</title></head><body><img src=\"cid:logo@x\"><img src=\"https://track.example.invalid/p.gif\"><a href=\"https://example.invalid/\">link</a></body></html>";
        var prepared = MailHtml.Prepare(html, false);
        var ours = prepared.IndexOf("Content-Security-Policy", StringComparison.Ordinal);
        var theirs = prepared.IndexOf("Content-Security-Policy", ours + 1, StringComparison.Ordinal);
        Check("HTML: 台本と外の読み込みを止める CSP を、メールの meta より前に入れる", ours > 0 && theirs > ours && prepared.Substring(ours, 400).Contains("script-src 'none'")
              && !prepared.Substring(ours, 400).Contains(" https: http:"), prepared.Substring(0, Math.Min(500, prepared.Length)));
        Check("HTML: 埋め込みの画像を仮の場所に", prepared.Contains(MailHtml.Origin + "cid/logo%40x") && !prepared.Contains("cid:logo"));
        Check("HTML: 表示するを押したら、外の画像を許す", MailHtml.Prepare(html, true).Contains("img-src " + MailHtml.Origin + " data: https: http:"));
        Check("HTML: 外の画像があると分かる", MailHtml.HasRemote(html));
        Check("HTML: リンクだけなら外の画像とみなさない", !MailHtml.HasRemote("<p><a href=\"https://example.invalid/\">x</a></p>"));
        Check("HTML: head の無い HTML も包む", MailHtml.Prepare("<p>hi</p>", false).StartsWith("<!DOCTYPE html><html><head><meta charset", StringComparison.Ordinal));
        var message = new MimeMessage();
        var builder = new BodyBuilder { HtmlBody = "<p><img src=\"cid:pic\"></p>", TextBody = "text" };
        var image = builder.LinkedResources.Add("pic.png", new byte[] { 1, 2, 3 }, new ContentType("image", "png"));
        image.ContentId = "pic";
        message.Body = builder.ToMessageBody();
        var inline = MailHtml.Inline(message);
        Check("HTML: 埋め込みの部品を Content-Id で引ける", MailHtml.Html(message) != null && inline.ContainsKey("pic") && MailHtml.Bytes(inline["pic"]).Length == 3);
    }

    /// <summary>
    /// 書く画面の本文（Markdown）を送る形にする（2026-11-29。MailMarkdown）。添付フォルダの中の画像だけを埋め込み、外のファイルは送らない。
    /// 改行はそのまま・HTML のタグは字のまま・画像でないファイルは添付。下書きに保存して開き直すと、Markdown の元の字と添付フォルダのファイルが戻る。
    /// </summary>
    private static void MarkdownBody()
    {
        var root = Path.Combine(Path.GetTempPath(), "tsuzuri-mail-md-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, ".mail.md");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "図 1.png"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(folder, "資料.pdf"), new byte[] { 4, 5 });
        File.WriteAllBytes(Path.Combine(root, "外.png"), new byte[] { 9 });
        try
        {
            var markdown = "山田さん\nお世話になります。\n\n![図](<図 1.png>)\n![外](../外.png)\n![絶対](" + Path.Combine(root, "外.png") + ")\n[資料](資料.pdf)\n<script>alert(1)</script>\n![web](https://example.com/a.png)\n\n> 引用\n";
            var result = MailMarkdown.Render(markdown, folder);
            Check("Markdown: 行の終わりはそのまま改行にする", result.Html.Contains("山田さん<br />") || result.Html.Contains("山田さん<br>"), result.Html);
            var inline = result.Parts.Where(part => part.Inline).ToList();
            Check("Markdown: 添付フォルダの中の画像だけを埋め込む", inline.Count == 1 && inline[0].Name == "図 1.png" && result.Html.Contains("cid:" + inline[0].ContentId), string.Join(",", result.Parts.Select(part => part.Name)));
            Check("Markdown: 添付フォルダの外の画像（../・絶対パス）は送らず、字にする", !result.Parts.Any(part => part.Bytes.Length == 1) && result.Skipped.Count == 2 && result.Html.Contains("[画像: 外]") && !result.Html.Contains("外.png\""), result.Html);
            Check("Markdown: 画像でないファイルへのリンクは添付にし、本文は名前の字", result.Parts.Any(part => !part.Inline && part.Name == "資料.pdf") && result.Html.Contains("（添付: 資料.pdf）") && !result.Html.Contains("href=\"資料.pdf\""), result.Html);
            Check("Markdown: 字にしたリンクの中の字が二重にならない", result.Html.Contains("[画像: 外]<br") && result.Html.Contains("資料（添付: 資料.pdf）<br"), result.Html);
            Check("Markdown: HTML のタグは字のまま（台本を送らない）", !result.Html.Contains("<script>") && result.Html.Contains("&lt;script&gt;"), result.Html);
            Check("Markdown: http(s) の画像はそのまま", result.Html.Contains("src=\"https://example.com/a.png\""));
            Check("Markdown: 文字の部分は元の字", result.Text == markdown.Replace("\n", "\r\n"));

            // 組み立てて、下書きとして開き直す
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("me", "me@example.com"));
            message.Headers.Add(MailMarkdown.MarkdownHeader, "1");
            var builder = new BodyBuilder();
            MailMarkdown.Fill(builder, result);
            message.Body = builder.ToMessageBody();
            var raw = new MemoryStream();
            message.WriteTo(raw);
            raw.Position = 0;
            var loaded = MimeMessage.Load(raw);
            Check("Markdown: HTML と文字の両方が入る", loaded.HtmlBody != null && loaded.HtmlBody.Contains("cid:") && loaded.TextBody != null && loaded.TextBody.Contains("![図]"));
            Check("Markdown: Tsuzuri で書いたメールと分かる", MailMarkdown.IsOurs(loaded));
            var again = Path.Combine(root, "again", ".mail.md");
            Directory.CreateDirectory(again);
            string restored;
            var parts = MailMarkdown.Restore(loaded, again, out restored);
            Check("Markdown: 開き直すと、Markdown の元の字と添付フォルダのファイルが戻る", parts.Count == 2 && restored == markdown
                  && File.Exists(Path.Combine(again, "図 1.png")) && File.ReadAllBytes(Path.Combine(again, "図 1.png")).Length == 3 && File.Exists(Path.Combine(again, "資料.pdf")),
                  parts.Count + " / " + restored);
            // 脚注は HTML にも残る（本文のエディタと同じ記法。2026-11-29 の別のスレッドのレビュー）
            var footnote = MailMarkdown.Render("本文[^1]\n\n[^1]: 脚注の説明\n", folder);
            Check("Markdown: 脚注の説明が HTML に残る", footnote.Html.Contains("脚注の説明"), footnote.Html);
            // \ は書いたとおりに送る（\\server\share のようなパスが \server になった。2026-12-10 の利用者の指摘）
            var slashes = MailMarkdown.Render("場所は \\\\server\\share と C:\\work\\\\x です。`\\\\in-code`\n", folder);
            Check("Markdown: \\ は書いたとおりに HTML に出る", slashes.Html.Contains("\\\\server\\share") && slashes.Html.Contains("C:\\work\\\\x") && slashes.Html.Contains("\\\\in-code"), slashes.Html);
            // 本文の行頭の <!--page: …--> を、書く画面の文書の読み込みでページの区切りと見なされない形にする（後ろが落ちた。同じレビュー）
            var marked = MailMarkdown.EscapePageMarkers("前\n<!--page: p1-->\n後ろ\n  <!--page:x-->\n> <!--page: p2-->\n");
            Check("Markdown: 本文の中のページの区切りの形の行を崩す", !System.Text.RegularExpressions.Regex.IsMatch(marked, @"(?m)^ {0,3}<!--page:") && marked.Contains("後ろ") && marked.Contains("> <!--page: p2-->"), marked);

            // 2026-12-15 のレビュー: 名前に # や %XX の形を含むファイルへのリンクで、別のファイルが添付された（# から後ろを切る・%XX を先に解く）
            File.WriteAllBytes(Path.Combine(folder, "quote.pdf"), new byte[1]);
            File.WriteAllBytes(Path.Combine(folder, "quote.pdf#2.pdf"), new byte[2]);
            File.WriteAllBytes(Path.Combine(folder, "quote 1.pdf"), new byte[3]);
            File.WriteAllBytes(Path.Combine(folder, "quote%201.pdf"), new byte[4]);
            File.WriteAllBytes(Path.Combine(folder, "report#1.pdf"), new byte[5]);
            var odd = MailMarkdown.Render("[a](quote.pdf#2.pdf)\n[b](quote%201.pdf)\n[c](report#1.pdf)\n", folder, true);
            var oddNames = string.Join(",", odd.Parts.Select(part => part.Name + ":" + part.Bytes.Length));
            Check("Markdown: 名前に # のあるファイルは、そのファイルを添付する（# の前の名前の別のファイルにしない）", odd.Parts.Any(part => part.Name == "quote.pdf#2.pdf" && part.Bytes.Length == 2) && !odd.Parts.Any(part => part.Name == "quote.pdf"), oddNames);
            Check("Markdown: 名前に %20 のあるファイルは、そのファイルを添付する（解いた名前の別のファイルにしない）", odd.Parts.Any(part => part.Name == "quote%201.pdf" && part.Bytes.Length == 4) && !odd.Parts.Any(part => part.Name == "quote 1.pdf"), oddNames);
            Check("Markdown: # の前の名前のファイルが無くても、名前に # のあるファイルを添付する", odd.Parts.Any(part => part.Name == "report#1.pdf" && part.Bytes.Length == 5) && odd.Skipped.Count == 0, oddNames + " / " + string.Join(",", odd.Skipped));
            var encoded = MailMarkdown.Render("[d](quote.pdf%232.pdf)\n[e](quote%201.pdf)\n[f](quote.pdf#x)\n", folder, true);
            Check("Markdown: %23 と書いたリンクは # のファイル、#x の付いたリンクは # の前のファイル", encoded.Parts.Any(part => part.Name == "quote.pdf#2.pdf") && encoded.Parts.Any(part => part.Name == "quote.pdf" && part.Bytes.Length == 1), string.Join(",", encoded.Parts.Select(part => part.Name)));
            foreach (var each in new[] { odd, encoded })
            {
                var oddMessage = new MimeMessage();
                oddMessage.From.Add(new MailboxAddress("me", "me@example.com"));
                oddMessage.Headers.Add(MailMarkdown.MarkdownHeader, "1");
                var oddBuilder = new BodyBuilder();
                MailMarkdown.Fill(oddBuilder, each);
                oddMessage.Body = oddBuilder.ToMessageBody();
                var oddRaw = new MemoryStream();
                oddMessage.WriteTo(oddRaw);
                oddRaw.Position = 0;
                var oddFolder = Path.Combine(root, "odd-" + Guid.NewGuid().ToString("N"), ".mail.md");
                Directory.CreateDirectory(oddFolder);
                string oddText;
                MailMarkdown.Restore(MimeMessage.Load(oddRaw), oddFolder, out oddText);
                var back = string.Join(",", Directory.GetFiles(oddFolder).Select(file => Path.GetFileName(file) + ":" + new FileInfo(file).Length).OrderBy(name => name));
                Check("Markdown: 名前に # や %XX のあるファイルも、下書きから開き直すと同じ名前・同じ中身で戻る（" + each.Parts.Count + " 個）",
                      each.Parts.All(part => File.Exists(Path.Combine(oddFolder, part.Name)) && new FileInfo(Path.Combine(oddFolder, part.Name)).Length == part.Bytes.Length) && Directory.GetFiles(oddFolder).Length == each.Parts.Count, back);
            }
            foreach (var name in new[] { "quote.pdf", "quote.pdf#2.pdf", "quote 1.pdf", "quote%201.pdf", "report#1.pdf" }) File.Delete(Path.Combine(folder, name));

            // 下書き: 図（.png と同じ名前の .json）の元データも入れ、開き直すと戻る。送るときは入れない（2026-11-29 のレビュー）
            File.WriteAllText(Path.Combine(folder, "図 1.json"), "{\"drawing\":1}");
            var sendForm = MailMarkdown.Render(markdown, folder);
            var draftForm = MailMarkdown.Render(markdown, folder, true);
            Check("Markdown: 送るときは図の .json を入れない", !sendForm.Parts.Any(part => part.Name.EndsWith(".json")));
            Check("Markdown: 下書きには図の .json も入れる", draftForm.Parts.Any(part => part.Name == "図 1.json" && !part.Inline));
            var draftMessage = new MimeMessage();
            draftMessage.Headers.Add(MailMarkdown.MarkdownHeader, "1");
            var draftBuilder = new BodyBuilder();
            MailMarkdown.Fill(draftBuilder, draftForm);
            // 本文から参照されていない部品（a.exe）を混ぜる（下書きのフォルダに置かれた細工）
            var stray = draftBuilder.Attachments.Add("a.exe", new byte[] { 7 });
            stray.Headers.Add(MailMarkdown.FileHeader, "a.exe");
            draftMessage.Body = draftBuilder.ToMessageBody();
            var reopened = Path.Combine(root, "reopen", ".mail.md");
            Directory.CreateDirectory(reopened);
            string draftText;
            MailMarkdown.Restore(draftMessage, reopened, out draftText);
            Check("Markdown: 下書きを開き直すと図の .json も戻る", File.Exists(Path.Combine(reopened, "図 1.json")));
            Check("Markdown: 本文から参照されていないファイルは戻さない", !File.Exists(Path.Combine(reopened, "a.exe")));

            // 名前が添付フォルダの外を指す部品は戻さない
            var evil = new MimeMessage();
            evil.Headers.Add(MailMarkdown.MarkdownHeader, "1");
            var evilBuilder = new BodyBuilder { TextBody = "x" };
            var evilPart = evilBuilder.Attachments.Add("a.txt", new byte[] { 1 });
            evilPart.Headers.Add(MailMarkdown.FileHeader, "../../evil.txt");
            evil.Body = evilBuilder.ToMessageBody();
            MailMarkdown.Restore(evil, again, out restored);
            Check("Markdown: 名前が添付フォルダの外を指す部品は戻さない", !File.Exists(Path.Combine(root, "evil.txt")) && !File.Exists(Path.Combine(root, "again", "evil.txt")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
    }

    /// <summary>本文の写しは UIDVALIDITY ごと。番号が振り直されて同じ UID に別のメールが入っても、古い写しを出さない。</summary>
    private static void CacheByValidity()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("old mail");
        Use(server);
        var store = Store("cache");
        bool marked, authFailed;
        string problem;
        var first = MailClient.Read(Account(), "secret", store, "INBOX", 1, inbox.Validity, false, out marked, out authFailed, out problem);
        Check("本文: 読める", first != null && first.Subject == "old mail", problem);
        inbox.Mails.Clear();
        inbox.Validity++;
        inbox.NextUid = 1;
        inbox.Add("new mail");
        var second = MailClient.Read(Account(), "secret", store, "INBOX", 1, inbox.Validity, false, out marked, out authFailed, out problem);
        Check("番号の振り直しのあとの本文: 新しいメール", second != null && second.Subject == "new mail", second != null ? second.Subject : problem);
    }

    /// <summary>一覧をまだ合わせていないフォルダ（探した結果から開く）でも、本文の写しを置く。</summary>
    private static void FirstReadCaches()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("searched");
        Use(server);
        var store = Store("first");
        bool marked, authFailed;
        string problem;
        var message = MailClient.Read(Account(), "secret", store, "INBOX", 1, inbox.Validity, false, out marked, out authFailed, out problem);
        var dir = MailStore.FolderPath(store, Account(), "INBOX");
        Check("初めて開いた本文の写し: .eml・.txt", message != null && File.Exists(MailStore.EmlPath(dir, inbox.Validity, 1)) && File.Exists(MailStore.TextPath(dir, inbox.Validity, 1)), problem);
    }

    /// <summary>
    /// 未読の数: 既読にした直後にサーバーで数えた数を返す。読み直しと前後しても、新しく数えたほうを使う
    /// （読み直しの最中に開いた・開いている最中に読み直した、のどちらでも合う）。
    /// </summary>
    private static void Counts()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("a");
        inbox.Add("b");
        inbox.Add("c", "\\Seen");
        Use(server);
        var account = Account();
        var store = Store("counts");
        // 読み直しの最中に開いた: 読み直しが先に数え（2）、開いて既読にしたあとに数えた（1）
        var before = MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", null)[0].Folders.First(folder => folder.Role == "inbox");
        bool marked, authFailed;
        int unreadNow;
        long observed;
        string problem;
        MailClient.Read(account, "secret", store, "INBOX", 1, inbox.Validity, true, out marked, out unreadNow, out observed, out authFailed, out problem);
        Check("既読にした直後の数: 1", marked && unreadNow == 1 && observed > before.Observed, problem ?? unreadNow.ToString());
        var shown = new MailFolderInfo { FullName = "INBOX", Unread = 2, Observed = 0 };
        MailCounts.Apply(shown, unreadNow, observed);
        MailCounts.Merge(new[] { shown }, new[] { before });   // 前に数えた読み直しの結果があとから届いた
        Check("読み直しの最中に開いた: 画面の数は 1", before.Unread == 1, before.Unread.ToString());
        // 開いている最中に読み直した: 既読にしたあとに読み直しが数えた（1）。開いた側の古い数（あれば）は使わない
        var after = MailClient.Refresh(new List<MailAccount> { account }, store, item => "secret", null)[0].Folders.First(folder => folder.Role == "inbox");
        var stale = new MailFolderInfo { FullName = "INBOX", Unread = after.Unread, Observed = after.Observed };
        Check("開いている最中に読み直した: 古い数を使わない", !MailCounts.Apply(stale, 2, observed) && stale.Unread == 1, stale.Unread.ToString());
        Check("サーバーの未読の数と同じ", after.Unread == inbox.Mails.Count(mail => !mail.Flags.Contains("\\Seen")));
    }

    /// <summary>
    /// 新しいメールの通知（2026-12-05。利用者の希望）: 初めての確かめは覚えるだけ・次からは後に届いた未読だけ・既読は知らせない・2度知らせない・
    /// 既読にしない（EXAMINE で読む）・番号が振り直されたら覚え直すだけ・古い結果で戻さない・アカウントを外したら忘れる。
    /// </summary>
    private static void Arrivals()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("old one");
        inbox.Add("old two");
        Use(server);
        var account = Account();
        var arrivals = new MailArrivals();
        Func<MailInboxCheck> check = () =>
        {
            bool authFailed;
            string problem;
            var result = MailClient.InboxCheck(account, "secret", validity => arrivals.Since("one", validity), out authFailed, out problem);
            if (result == null) throw new InvalidOperationException(problem ?? "InboxCheck が null");
            return result;
        };
        var first = check();
        var got = arrivals.Accept("one", first);
        Check("通知: 初めての確かめは覚えるだけ（前からある2通を知らせない）", got.Count == 0 && first.Unread == 2 && first.UidNext == 3, got.Count + " / " + first.UidNext);

        var fresh = inbox.Add("新しい件名");
        fresh.From = "boss@example.invalid";
        inbox.Add("ほかで読んだ", "\\Seen");
        var second = check();
        got = arrivals.Accept("one", second);
        Check("通知: 後に届いた未読だけを知らせる（既読は知らせない）", got.Count == 1 && got[0].Subject == "新しい件名" && got[0].Account == "one", string.Join(",", got.Select(mail => mail.Subject)));
        Check("通知: 差出人を読む", got.Count == 1 && MailArrivals.ShortFrom(got[0].From) == "boss@example.invalid", got.Count == 1 ? got[0].From : "");
        Check("通知: 既読にしない", !fresh.Flags.Contains("\\Seen"));
        // 一覧の左の欄: 送信済みと下書きは宛先（2026-12-15）
        Check("一覧の相手: 送信済みは宛先の名前", MailArrivals.ListRecipient("sent", "\"Doe, John\" <john@example.invalid>") == "宛先: Doe, John", MailArrivals.ListRecipient("sent", "\"Doe, John\" <john@example.invalid>"));
        Check("一覧の相手: 名前が無ければアドレス、何人かは「、」でつなぐ", MailArrivals.ListRecipient("sent", "a@example.invalid, B <b@example.invalid>") == "宛先: a@example.invalid、B", MailArrivals.ListRecipient("sent", "a@example.invalid, B <b@example.invalid>"));
        Check("一覧の相手: 下書きも宛先", MailArrivals.ListRecipient("drafts", "a@example.invalid") == "宛先: a@example.invalid");
        Check("一覧の相手: 宛先が無ければ差出人のまま（null）", MailArrivals.ListRecipient("sent", "") == null && MailArrivals.ListRecipient("sent", null) == null && MailArrivals.ListRecipient("drafts", "  ") == null);
        Check("一覧の相手: 受信トレイとほかのフォルダは差出人のまま（null）", MailArrivals.ListRecipient("inbox", "a@example.invalid") == null && MailArrivals.ListRecipient(null, "a@example.invalid") == null && MailArrivals.ListRecipient("trash", "a@example.invalid") == null);
        Check("通知: 未読の数も数える（3）", second.Unread == 3, second.Unread.ToString());

        got = arrivals.Accept("one", check());
        Check("通知: 何も届いていなければ知らせない（2度知らせない）", got.Count == 0, got.Count.ToString());
        got = arrivals.Accept("one", first);
        Check("通知: 古い結果が後から届いても戻さない", got.Count == 0 && arrivals.Since("one", inbox.Validity) == 5, arrivals.Since("one", inbox.Validity).ToString());

        inbox.Add("a");
        inbox.Add("b");
        inbox.Add("c");
        got = arrivals.Accept("one", check());
        var text = MailArrivals.Text(got, false);
        Check("通知: まとめて届いたら1つの通知に（新しいメール 3 通）", got.Count == 3 && text.Item1 == "新しいメール 3 通" && text.Item2.Split('\n').Length == 3, text == null ? "" : text.Item1 + " | " + text.Item2);
        var one = MailArrivals.Text(new List<MailArrival> { new MailArrival { Account = "one", From = "\"Taro Yamada\" <taro@example.invalid>", Subject = "見積もり" } }, true);
        Check("通知: 1通なら題は差出人の名前・本文は件名とアカウント", one.Item1 == "Taro Yamada" && one.Item2 == "見積もり\none", one.Item1 + " | " + one.Item2);

        inbox.Validity = 200;
        inbox.Add("振り直したあと");
        got = arrivals.Accept("one", check());
        Check("通知: 番号が振り直されたら覚え直すだけ", got.Count == 0 && arrivals.Since("one", 200) == inbox.NextUid, arrivals.Since("one", 200).ToString());
        arrivals.Retain(new[] { "two" });
        Check("通知: アカウントを外したら忘れる", arrivals.Since("one", 200) == 0);
    }

    /// <summary>
    /// つまみ「メール」のバッジ（2026-12-01）: 受信トレイの未読だけを数える・全部のアカウントの合計・古い画面の数で新しい数を戻さない・
    /// メーラーが手元で既読にした数を、ほかの画面の古い読み直しの数で戻さない・アカウントを外したら数から外す。
    /// </summary>
    private static void Badge()
    {
        var server = Server(true, true);
        var inbox = server.Box("INBOX");
        inbox.Add("a");
        inbox.Add("b");
        inbox.Add("c", "\\Seen");
        server.Box("Trash").Add("not counted");
        Use(server);
        var account = Account();
        long observed;
        bool authFailed;
        string problem;
        var unread = MailClient.InboxUnread(account, "secret", out observed, out authFailed, out problem);
        Check("バッジ: 受信トレイの未読だけを数える（2）", unread == 2 && observed > 0 && !authFailed, problem ?? unread.ToString());

        // PST のアカウント（見るだけ。既読にできない）の受信トレイは数えない（2026-12-10。利用者の指摘: PST を足したらバッジが 99+ のまま）
        var pstBadge = new MailBadge();
        var imapState = new MailAccountState { Account = new MailAccount { Name = "imap" }, Folders = new List<MailFolderInfo> { new MailFolderInfo { FullName = "INBOX", Role = "inbox", Unread = 2, Observed = MailClient.Observe() } } };
        var pstState = new MailAccountState { Account = new MailAccount { Name = "pst", Pst = "x.pst" }, Folders = new List<MailFolderInfo> { new MailFolderInfo { FullName = "受信トレイ", Role = "inbox", Unread = 150, Observed = MailClient.Observe() } } };
        pstBadge.ReportStates(new object(), new List<MailAccountState> { imapState, pstState }, MailClient.Observe);
        Check("バッジ: PST のアカウントの受信トレイは数えない（2）", pstBadge.Total == 2, pstBadge.Total.ToString());
        // レビュー（2026-12-10）: 同じ名前のまま IMAP から PST に替えたアカウントの、前に数えた数が残っていた
        var switched = new MailBadge();
        switched.Apply("same", 4, MailClient.Observe());
        switched.RetainAccounts(new List<MailAccount> { new MailAccount { Name = "same", Pst = "x.pst" } });
        Check("バッジ: 同じ名前で PST に替えたアカウントの前の数を捨てる（0）", switched.Total == 0, switched.Total.ToString());

        var badge = new MailBadge();
        var changes = 0;
        badge.Changed += () => changes++;
        badge.Apply("one", unread, observed);
        badge.Apply("two", 3, MailClient.Observe());
        Check("バッジ: 全部のアカウントの合計（5）", badge.Total == 5 && changes == 2, badge.Total.ToString());
        Check("バッジ: 古い数は使わない", !badge.Apply("one", 9, observed) && badge.Total == 5, badge.Total.ToString());

        // 画面 A と B のメーラー。B が読み直した（数えた順番 r）。A がそのあと手元で既読にした（順番は r のまま、数だけ減る）
        object a = new object(), b = new object();
        var r = MailClient.Observe();
        badge.Report(a, "one", 4, r, MailClient.Observe);
        badge.Report(b, "one", 4, r, MailClient.Observe);
        Check("バッジ: メーラーの読み直しの数を使う（4+3）", badge.Total == 7, badge.Total.ToString());
        badge.Report(a, "one", 3, r, MailClient.Observe);
        Check("バッジ: 手元で既読にした数を使う（3+3）", badge.Total == 6, badge.Total.ToString());
        badge.Report(b, "one", 4, r, MailClient.Observe);
        Check("バッジ: ほかの画面が古い数を出し直しても戻さない", badge.Total == 6, badge.Total.ToString());
        Check("バッジ: 知らせてくるメーラーがある", badge.HasReporters);
        badge.Report(b, "one", 1, MailClient.Observe(), MailClient.Observe);
        Check("バッジ: あとで読み直した数を使う（1+3）", badge.Total == 4, badge.Total.ToString());

        badge.Retain(new[] { "one" });
        Check("バッジ: 外したアカウントの数を外す（1）", badge.Total == 1, badge.Total.ToString());
        badge.Forget(a);
        badge.Forget(b);
        Check("バッジ: 画面を閉じたら知らせてくるメーラーは無い", !badge.HasReporters);
        Check("バッジ: 字", MailBadge.Label(0) == null && MailBadge.Label(7) == "7" && MailBadge.Label(100) == "99+");
    }

    /// <summary>返信の引用の頭の行は Gmail（日本語）の形（2026-12-01）。「さんが書きました」は付けない。</summary>
    private static void Attribution()
    {
        var local = new DateTime(2026, 12, 1, 10, 5, 0);
        var message = new MimeMessage();
        message.Date = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        message.From.Add(new MailboxAddress("山田 太郎", "taro@example.invalid"));
        var line = MailCompose.Attribution(message);
        Check("引用の頭: Gmail の形", line == "2026年12月1日(火) 10:05 山田 太郎 <taro@example.invalid>:", line);
        var plain = new MimeMessage { Date = DateTimeOffset.MinValue };   // 新しく作ると今の日時が入るので、日時の無いメールにする
        plain.From.Add(new MailboxAddress(string.Empty, "x@example.invalid"));
        Check("引用の頭: 名前も日時も無ければアドレスだけ", MailCompose.Attribution(plain) == "x@example.invalid:", MailCompose.Attribution(plain));
        var quote = MailQuote.ForReply(message);
        Check("引用の頭: さんが書きました を付けない", !quote.Text.Contains("さんが書きました") && quote.Text.StartsWith(line + "\n> ") && quote.Heading == line, quote.Text);
    }

    /// <summary>
    /// 返信・転送の引用（2026-12-01。利用者の判断: Gmail と同じく元のメールの HTML のまま付ける）。前は元のメールを文字にして本文の Markdown に入れ、
    /// 表・画像が消え、「*」「#」「----」などが Markdown として読み直されて崩れた。下書きに保存して開き直しても、本文と引用に分かれて戻るか。
    /// </summary>
    private static void Quote()
    {
        var original = new MimeMessage();
        original.From.Add(new MailboxAddress("送り主", "from@example.invalid"));
        original.To.Add(new MailboxAddress(string.Empty, "me@example.invalid"));
        original.Subject = "見積もり";
        var builder = new BodyBuilder
        {
            TextBody = "*重要* です\n# 番号 1\n署名\n----",
            HtmlBody = "<html><head><style>p{color:red}</style><script>alert(1)</script></head><body class=\"x\"><table><tr><td>表の中</td></tr></table><p>*重要* です</p><img src=\"cid:pic@x\"></body></html>",
        };
        var pic = builder.LinkedResources.Add("pic.png", new byte[] { 1, 2, 3 });
        pic.ContentId = "pic@x";
        original.Body = builder.ToMessageBody();

        var quote = MailQuote.ForReply(original);
        Check("引用: 元の HTML のまま（表が残る）", quote.Html.Contains("<table><tr><td>表の中</td></tr></table>"), quote.Html);
        Check("引用: Markdown として読み直さない（* が斜体にならない）", quote.Html.Contains("<p>*重要* です</p>") && !quote.Html.Contains("<em>"), quote.Html);
        Check("引用: 元の head の style・台本は入れない（書いた本文の見た目を変えない）", !quote.Html.Contains("color:red") && !quote.Html.Contains("<script"), quote.Html);
        Check("引用: 埋め込みの画像の写しを付ける", quote.Resources.Count == 1 && quote.Resources[0].ContentId == "pic@x");
        Check("引用: 文字の引用は「> 」付きの元の文字", quote.Text.Contains("\n> *重要* です\n> # 番号 1\n> 署名\n> ----"), quote.Text);

        // 送る形（書く画面の Build と同じ順）: 本文を HTML と文字にし、引用を付け、画像を入れる
        var markdown = "了解しました。\n\n-- \n署名";
        var folder = Store("quote-folder");
        var body = MailMarkdown.Render(markdown, folder);
        var sent = new MimeMessage();
        sent.From.Add(new MailboxAddress(string.Empty, "me@example.invalid"));
        quote.AttachTo(body, markdown, sent);
        var send = new BodyBuilder();
        MailMarkdown.Fill(send, body);
        quote.AddResources(send);
        sent.Headers.Add(MailMarkdown.MarkdownHeader, "1");
        sent.Body = send.ToMessageBody();
        MimeMessage loaded;
        using (var memory = new MemoryStream())
        {
            sent.WriteTo(memory);
            memory.Position = 0;
            loaded = MimeMessage.Load(memory);
        }
        var html = loaded.HtmlBody ?? string.Empty;
        Check("引用: HTML は書いた本文のあとに元の HTML", html.IndexOf("了解しました", StringComparison.Ordinal) >= 0 && html.IndexOf("了解しました", StringComparison.Ordinal) < html.IndexOf("表の中", StringComparison.Ordinal), html);
        Check("引用: 書いた本文の見た目は本文の枠の中だけ（元の表に罫線を付けない）", html.Contains(".tsuzuri-body table") && !html.Contains("\ntable{") && html.Contains("<div class=\"tsuzuri-body\">"), html);
        Check("引用: 文字の部分は本文のあとに「> 」の引用", (loaded.TextBody ?? string.Empty).Replace("\r\n", "\n").StartsWith(markdown + "\n\n" + quote.Heading + "\n> *重要*"), loaded.TextBody);
        Check("引用: 埋め込みの画像が入っている", MailHtml.Inline(loaded).ContainsKey("pic@x"));

        // 下書きに保存して開き直す: 本文と引用に分かれて戻る
        string back;
        var reopened = MailQuote.FromDraft(loaded, out back);
        Check("引用: 開き直すと本文だけがエディタに戻る", back == markdown, back);
        Check("引用: 開き直しても HTML の引用はそのまま", reopened != null && reopened.Html == quote.Html, reopened != null ? reopened.Html : "null");
        Check("引用: 開き直しても頭の行と画像が戻る", reopened != null && reopened.Heading == quote.Heading && reopened.Resources.Count == 1, reopened != null ? reopened.Heading : "null");
        Check("引用: 開き直しても文字の引用は同じ", reopened != null && reopened.Text == quote.Text.TrimEnd('\n'), reopened != null ? reopened.Text : "null");

        // 引用の無い下書き・印の合わない下書きは、全部を本文に
        var plain = new MimeMessage { Body = new TextPart("plain") { Text = "ただの下書き" } };
        Check("引用: 印の無い下書きは全部が本文", MailQuote.FromDraft(plain, out back) == null && back == "ただの下書き", back);
        plain.Headers.Add(MailQuote.Header, "999");
        Check("引用: 長さの合わない印は使わない", MailQuote.FromDraft(plain, out back) == null && back == "ただの下書き", back);

        // 文字だけのメールの返信: 字をそのまま（Markdown にしない・タグにしない）
        var text = new MimeMessage();
        text.From.Add(new MailboxAddress(string.Empty, "x@example.invalid"));
        text.Body = new TextPart("plain") { Text = "<b>太字ではない</b>\n*星*" };
        var textQuote = MailQuote.ForReply(text);
        Check("引用: 文字だけのメールは字のまま", textQuote.Html.Contains("&lt;b&gt;太字ではない&lt;/b&gt;<br>*星*") && !textQuote.Html.Contains("<em>"), textQuote.Html);

        // 転送: 字下げしない・頭に差出人など
        var forward = MailQuote.ForForward(original);
        Check("転送: 頭に差出人・件名、元の HTML は字下げしない", forward.Heading.StartsWith("---------- 転送するメール ----------\n差出人: ") && forward.Heading.Contains("件名: 見積もり")
              && forward.Html.Contains("表の中") && !forward.Html.Contains("<blockquote") && forward.Resources.Count == 1, forward.Html);
    }

    /// <summary>送る: 送れた・断られた・送れたか分からない、を言い分ける。</summary>
    private static void Smtp()
    {
        var expect = new Dictionary<SmtpCase, Tuple<bool, bool, bool>>
        {
            // 送れた・ログインではねられた・分からない
            { SmtpCase.Success, Tuple.Create(true, false, false) },
            { SmtpCase.AuthRejected, Tuple.Create(false, true, false) },
            { SmtpCase.RecipientRejected, Tuple.Create(false, false, false) },
            { SmtpCase.BodyRejected, Tuple.Create(false, false, false) },
            { SmtpCase.DropBeforeReply, Tuple.Create(false, false, true) },
            { SmtpCase.QuitFails, Tuple.Create(true, false, false) },
        };
        foreach (var pair in expect)
        {
            var which = pair.Key;
            MailClient.TestSmtp = smtp => smtp.Connect(new FakeSmtpConnection(which), "fake", 25, SecureSocketOptions.None);
            var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse("me@example.invalid"));
            message.To.Add(MailboxAddress.Parse("you@example.invalid"));
            message.Subject = "test";
            message.Body = new TextPart("plain") { Text = "hello" };
            bool authFailed, unsure;
            string problem;
            var ok = MailClient.Send(Account(), "secret", message, out authFailed, out unsure, out problem);
            Check("送る（" + which + "）", ok == pair.Value.Item1 && authFailed == pair.Value.Item2 && unsure == pair.Value.Item3,
                  "ok=" + ok + " authFailed=" + authFailed + " unsure=" + unsure + " " + problem);
        }
        MailClient.TestSmtp = null;
    }

    /// <summary>手元の一覧: 同じ UID が2行あっても1行に。読めないファイルは空として扱わない。</summary>
    private static void StoreLoad()
    {
        var dir = Path.Combine(Store("load"), "folder");
        MailStore.Save(dir, new MailFolderIndex { UidValidity = 7, Messages = new List<MailItem> { new MailItem { Uid = 1, Subject = "a" }, new MailItem { Uid = 1, Subject = "b" }, new MailItem { Uid = 2 } } });
        var index = MailStore.Load(dir);
        Check("手元の一覧: 重なりを1行に", index.Messages.Count == 2 && index.Messages.All(item => item.UidValidity == 7));
    }

    /// <summary>添付の名前: 長い名前を縮めても拡張子が残り、終わりの「.」・空白で拡張子の判定をすり抜けない。</summary>
    private static void Names()
    {
        var longName = MailStore.SafeName(new string('a', 55) + ".exe.pdf");
        Check("長い名前の拡張子が残る", longName.EndsWith(".pdf", StringComparison.Ordinal) && longName.Length <= 60, longName);
        var dotted = MailStore.SafeName("run.exe. ");
        Check("終わりの「.」・空白を除く", dotted == "run.exe", dotted);
    }
}
