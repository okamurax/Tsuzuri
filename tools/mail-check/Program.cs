using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            var client = new ImapClient();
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

    public static int Main()
    {
        _root = Path.Combine(Path.GetTempPath(), "tsuzuri-mail-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        try
        {
            ExpungeOnlyTheChosen();
            MoveWithoutMove();
            WrongValidityDoesNothing();
            EmptyTrashOnlyCounted();
            UnsolicitedFetch();
            FlagsOnce();
            RoleMarks();
            AiCheck.Run(Check, Store, Use);
            HtmlPrepare();
            MarkdownBody();
            CacheByValidity();
            FirstReadCaches();
            Counts();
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

    /// <summary>完全に削除: UIDPLUS が無ければ消し去らず（印だけ）、あれば選んだメールだけを消し去る。ほかのメーラーが印を付けたメールは消さない。</summary>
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
            // 本文の行頭の <!--page: …--> を、書く画面の文書の読み込みでページの区切りと見なされない形にする（後ろが落ちた。同じレビュー）
            var marked = MailMarkdown.EscapePageMarkers("前\n<!--page: p1-->\n後ろ\n  <!--page:x-->\n> <!--page: p2-->\n");
            Check("Markdown: 本文の中のページの区切りの形の行を崩す", !System.Text.RegularExpressions.Regex.IsMatch(marked, @"(?m)^ {0,3}<!--page:") && marked.Contains("後ろ") && marked.Contains("> <!--page: p2-->"), marked);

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
