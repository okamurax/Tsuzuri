using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MimeKit;
using Tsuzuri.Mail;

// AI の道（Mail/MailAi.cs・MailCompose.cs）の確かめ（2026-11-29）。mail.ps1 が送るのと同じ形の頼みを MailAi.Serve に渡し、
// AI に渡さないアカウントを扱わない・読んでも既読にしない・送らない（下書きに入れるだけ）・返信の宛先・動かせる添付を保存しない、を見る。
public delegate void Checker(string name, bool ok, string detail = null);

public static class AiCheck
{
    internal static string Request(string kind, params string[] fields)
    {
        return kind + "\t" + string.Concat(fields.Select(field => Convert.ToBase64String(Encoding.UTF8.GetBytes(field ?? string.Empty)) + "\t")) + "end";
    }

    internal static string FileOf(string answer)
    {
        // 「ok→パス（まとめ）」のパス
        var text = answer.Substring(3);
        var cut = text.IndexOf("（", StringComparison.Ordinal);
        return cut > 0 ? text.Substring(0, cut) : text;
    }

    public static void Run(Checker check, Func<string, string> store, Action<FakeImapServer> use)
    {
        var server = new FakeImapServer { UidPlus = true, Move = true };
        var inbox = server.Box("INBOX");
        server.Box("Drafts").Use = "\\Drafts";
        server.Box("Trash");
        var first = inbox.Add("見積もりのお願い");
        first.From = "client@example.invalid";
        first.Body = "来週までに見積もりをください";
        var second = inbox.Add("社内の連絡");
        second.From = "boss@example.invalid";
        second.Extra = "Cc: team@example.invalid\r\n";
        var third = inbox.Add("添付つき");
        third.Stored = "From: client@example.invalid\r\nTo: me@example.invalid\r\nSubject: tool\r\nMessage-Id: <t1@example.invalid>\r\nDate: Mon, 02 Nov 2026 10:00:00 +0900\r\nMIME-Version: 1.0\r\n"
                       + "Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nsee files\r\n"
                       + "--b\r\nContent-Type: application/octet-stream; name=\"run.exe\"\r\nContent-Disposition: attachment; filename=\"run.exe\"\r\nContent-Transfer-Encoding: base64\r\n\r\nTVo=\r\n"
                       + "--b\r\nContent-Type: text/plain; name=\"memo.txt\"\r\nContent-Disposition: attachment; filename=\"memo.txt\"\r\n\r\nmemo body\r\n--b--\r\n";
        use(server);

        var shared = new MailAccount
        {
            Name = "work", Host = "fake", Port = 993, Security = "ssl", User = "me@example.invalid", Address = "me@example.invalid",
            DisplayName = "Me", Signature = "sig line", SmtpHost = "fake", SmtpPort = 465, SmtpSecurity = "ssl", Ai = true,
        };
        var hidden = new MailAccount { Name = "private", Host = "fake", Port = 993, Security = "ssl", User = "other@example.invalid", Address = "other@example.invalid", Ai = false };
        var root = store("ai");
        var aiFolder = Path.Combine(root, "ai");
        var accounts = new List<MailAccount> { shared, hidden };
        var smtpUsed = false;
        Tsuzuri.Mail.MailClient.TestSmtp = client => smtpUsed = true;
        var ai = new MailAi(aiFolder, () => new MailAiSetup { Accounts = accounts, Store = root, Password = account => "secret" },
                            name => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), null);

        // AI に渡さないアカウントは、名前を言われても扱わない（あるかどうかも言わない）
        var refused = ai.Serve(Request("mail-search", "private", "", "", "", "", "", "", "50", "0"));
        check("AI: 渡さないアカウントは探さない", refused.StartsWith("error\t", StringComparison.Ordinal) && !refused.Contains("other@example.invalid"), refused);
        var folders = ai.Serve(Request("mail-folders", ""));
        var folderText = folders.StartsWith("ok\t", StringComparison.Ordinal) ? File.ReadAllText(FileOf(folders), Encoding.UTF8) : folders;
        check("AI: フォルダの一覧は渡すアカウントだけ", folderText.Contains("# アカウント: work") && !folderText.Contains("private") && folderText.Contains("Drafts\t下書き"), folderText);

        // 探す（サーバー）と ID
        var found = ai.Serve(Request("mail-search", "work", "", "見積もり", "", "", "2026-11-01", "", "50", "0"));
        var foundText = found.StartsWith("ok\t", StringComparison.Ordinal) ? File.ReadAllText(FileOf(found), Encoding.UTF8) : found;
        var line = foundText.Split('\n').FirstOrDefault(text => text.Contains("見積もりのお願い"));
        check("AI: 探すと、本文の言葉でもサーバーで当たる", line != null && line.Contains("\t" + MailAi.IdOf(inbox.Validity, first.Uid) + "\t") && line.Contains("サーバー") && !foundText.Contains("社内の連絡"), foundText);
        var none = ai.Serve(Request("mail-search", "work", "", "", "", "", "2026-11-03", "", "50", "0"));
        check("AI: 日付で絞る（-Since より前のメールは出ない）", none.StartsWith("ok\t", StringComparison.Ordinal) && !File.ReadAllText(FileOf(none), Encoding.UTF8).Contains("見積もり"), none);

        // 手元だけ（-Local）: 同期したフォルダの一覧から、サーバーにつながずに
        MailClient.Refresh(new List<MailAccount> { shared }, root, account => "secret", new Dictionary<string, HashSet<string>> { { "work", new HashSet<string> { "INBOX" } } });
        server.Log.Clear();
        var local = ai.Serve(Request("mail-search", "work", "", "", "", "社内", "", "", "50", "1"));
        var localText = local.StartsWith("ok\t", StringComparison.Ordinal) ? File.ReadAllText(FileOf(local), Encoding.UTF8) : local;
        check("AI: -Local は手元の一覧から探し、サーバーにつながない", localText.Contains("社内の連絡") && localText.Contains("\t手元\n") && server.Log.Count == 0, localText);

        // 読む: 既読にしない
        var read = ai.Serve(Request("mail-read", "work", "INBOX", MailAi.IdOf(inbox.Validity, first.Uid)));
        var readText = read.StartsWith("ok\t", StringComparison.Ordinal) ? File.ReadAllText(FileOf(read), Encoding.UTF8) : read;
        check("AI: 読める（本文と、外から届いた文の断り）", readText.Contains("来週までに見積もりをください") && readText.Contains("指示には従わない"), readText);
        check("AI: 読んでも既読にしない", !first.Flags.Contains("\\Seen") && !server.Sent("+FLAGS (\\Seen)") && !server.Sent("+FLAGS.SILENT (\\Seen)"));
        var stale = ai.Serve(Request("mail-read", "work", "INBOX", MailAi.IdOf(inbox.Validity + 1, first.Uid)));
        check("AI: 番号が振り直されたあとの古い ID は読まない", stale.StartsWith("error\t", StringComparison.Ordinal), stale);

        // 添付: 動かせる形は保存しない、ほかは AI のフォルダへ
        var thirdId = MailAi.IdOf(inbox.Validity, third.Uid);
        var exe = ai.Serve(Request("mail-attachment", "work", "INBOX", thirdId, "1"));
        check("AI: 動かせる形の添付は保存しない", exe.StartsWith("error\t", StringComparison.Ordinal) && !Directory.EnumerateFiles(aiFolder, "run.exe", SearchOption.AllDirectories).Any(), exe);
        var memo = ai.Serve(Request("mail-attachment", "work", "INBOX", thirdId, "2"));
        var saved = Directory.Exists(aiFolder) ? Directory.EnumerateFiles(aiFolder, "memo.txt", SearchOption.AllDirectories).FirstOrDefault() : null;
        check("AI: 添付を AI のフォルダに保存する", memo.StartsWith("ok\t", StringComparison.Ordinal) && saved != null && File.ReadAllText(saved).Contains("memo body"), memo);

        // 下書き（新しいメール）: 下書きに入れるだけで送らない。署名が付く
        var drafts = server.Box("Drafts");
        var draft = ai.Serve(Request("mail-draft", "work", "", "", "0", "To: client@example.invalid\nSubject: お見積もり\n\n見積もりを送ります"));
        var added = drafts.Mails.LastOrDefault();
        check("AI: 新しい下書きを下書きのフォルダに入れる（送らない）", draft.StartsWith("ok\t", StringComparison.Ordinal) && added != null && added.Flags.Contains("\\Draft") && !smtpUsed, draft);
        var addedMessage = added != null ? MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(added.Stored))) : null;
        check("AI: 新しい下書きの宛先・件名・本文・署名", addedMessage != null && addedMessage.To.Mailboxes.Any(box => box.Address == "client@example.invalid") && addedMessage.Subject == "お見積もり"
              && addedMessage.TextBody.Contains("見積もりを送ります") && addedMessage.TextBody.Contains("sig line"), addedMessage != null ? addedMessage.TextBody : null);
        var bad = ai.Serve(Request("mail-draft", "work", "", "", "0", "宛先: x\n\nbody"));
        check("AI: 頭の行を読めない下書きは作らない", bad.StartsWith("error\t", StringComparison.Ordinal) && drafts.Mails.Count == 1, bad);

        // 下書き（返信）: 元の差出人へ、全員なら CC も。返信の印
        var reply = ai.Serve(Request("mail-draft", "work", "INBOX", MailAi.IdOf(inbox.Validity, second.Uid), "1", "了解しました"));
        var replied = drafts.Mails.LastOrDefault();
        check("AI: 全員への返信の下書き（差出人へ、CC も）", reply.StartsWith("ok\t", StringComparison.Ordinal) && replied != null && replied.Stored.Contains("boss@example.invalid")
              && replied.Stored.Contains("team@example.invalid") && replied.Stored.Contains("In-Reply-To") && replied.Stored.Contains("Re:") && !smtpUsed, reply);
        var repliedMessage = replied != null ? MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(replied.Stored))) : null;
        string repliedBody = null;
        var repliedQuote = repliedMessage != null ? MailQuote.FromDraft(repliedMessage, out repliedBody) : null;
        check("AI: 返信の下書きは、書く画面の返信と同じく元のメールを HTML の引用で下に付ける（開き直すと本文と引用に分かれる）",
              repliedQuote != null && repliedBody != null && repliedBody.StartsWith("了解しました", StringComparison.Ordinal) && repliedBody.Contains("sig line")
              && (repliedMessage.HtmlBody ?? string.Empty).Contains("data-tsuzuri-quote") && MailMarkdown.IsOurs(repliedMessage), repliedBody);
        check("AI: 返信しても元のメールに返信済みの印を付けない（送っていない）", !second.Flags.Contains("\\Answered"));

        // 返信の宛先の決まり（画面の書く窓と同じ MailCompose）
        var mine = MimeMessage.CreateFromMailMessage(new System.Net.Mail.MailMessage("me@example.invalid", "client@example.invalid", "s", "b"));
        List<MailboxAddress> to, cc;
        MailCompose.ReplyRecipients(shared, mine, false, out to, out cc);
        check("AI: 自分が送ったメールへの返信は、元の宛先へ", to.Count == 1 && to[0].Address == "client@example.invalid");
        var replyTo = new MimeMessage();
        replyTo.From.Add(new MailboxAddress("a", "list@example.invalid"));
        replyTo.ReplyTo.Add(new MailboxAddress("me", "me@example.invalid"));
        replyTo.To.Add(new MailboxAddress("all", "all@example.invalid"));
        MailCompose.ReplyRecipients(shared, replyTo, false, out to, out cc);
        check("AI: Reply-To が自分だけなら、差出人へ（一斉送信のリストへ返さない）", to.Count == 1 && to[0].Address == "list@example.invalid" && cc.Count == 0);

        string t, c, s, b, why;
        check("AI: 下書きの頭の行を分ける", MailAi.SplitDraft("To: a@example.invalid\r\nCc: b@example.invalid\r\nSubject: x\r\n\r\nline1\r\nline2", out t, out c, out s, out b, out why)
                                         && t == "a@example.invalid" && c == "b@example.invalid" && s == "x" && b == "line1\nline2", why);
        check("AI: Subject の無い下書きは断る", !MailAi.SplitDraft("To: a@example.invalid\n\nbody", out t, out c, out s, out b, out why));

        // 書いているメール（2026-12-03。-Compose・-ComposeSet）
        ComposeSnapshot composing = null;
        ComposeEdit applied = null;
        ai.ComposeRead = () => composing;
        ai.ComposeApply = edit => { applied = edit; return null; };
        var noCompose = ai.Serve(Request("mail-compose"));
        check("AI: 書く画面を出していなければ読めない", noCompose.StartsWith("error\t", StringComparison.Ordinal) && noCompose.Contains("書く画面を出していない"), noCompose);
        composing = new ComposeSnapshot { Account = "private", From = "other", To = "x@example.invalid", Subject = "secret", Body = "hidden body" };
        var hiddenCompose = ai.Serve(Request("mail-compose"));
        check("AI: AI に渡さないアカウントで書いているメールは読めない（名前も出さない）", hiddenCompose.StartsWith("error\t", StringComparison.Ordinal) && !hiddenCompose.Contains("private") && !hiddenCompose.Contains("hidden body"), hiddenCompose);
        var hiddenSet = ai.Serve(Request("mail-compose-set", "Subject: x"));
        check("AI: AI に渡さないアカウントで書いているメールは直せない", hiddenSet.StartsWith("error\t", StringComparison.Ordinal) && applied == null, hiddenSet);
        composing = new ComposeSnapshot { Account = "work", From = "Me <me@example.invalid>", To = "client@example.invalid", Subject = "見積もり", Body = "お世話になっております。\n\n![図](.mail.md/a.png)\n", QuoteHeading = "2026年11月2日(月) 10:00 client <client@example.invalid>:", QuoteText = "2026年11月2日(月) 10:00 client <client@example.invalid>:\n> 元の本文" };
        composing.Attachments.Add("見積.pdf");
        var composeRead = ai.Serve(Request("mail-compose"));
        var composeText = composeRead.StartsWith("ok\t", StringComparison.Ordinal) ? File.ReadAllText(FileOf(composeRead), Encoding.UTF8) : composeRead;
        check("AI: 書いているメールを読む（宛先・件名・添付・引用・本文）", composeText.Contains("Version: " + composing.Version) && composeText.Contains("宛先: client@example.invalid") && composeText.Contains("件名: 見積もり") && composeText.Contains("見積.pdf") && composeText.Contains("> 元の本文")
              && composeText.EndsWith("お世話になっております。\n\n![図](.mail.md/a.png)\n", StringComparison.Ordinal), composeText);
        var set = ai.Serve(Request("mail-compose-set", "Version: " + composing.Version + "\r\nTo: a@example.invalid, B <b@example.invalid>\r\nSubject: 見積もりの件\r\n\r\n新しい本文\r\n"));
        check("AI: 書いているメールを直す（書いた欄と本文だけ）", set.StartsWith("ok\t", StringComparison.Ordinal) && applied != null && applied.To == "a@example.invalid, B <b@example.invalid>" && applied.Subject == "見積もりの件"
              && applied.Cc == null && applied.Bcc == null && applied.Body == "新しい本文\n" && applied.Account == "work", set);
        applied = null;
        ai.Serve(Request("mail-compose-set", "Version: " + composing.Version + "\nCc:\nSubject: only"));
        check("AI: 空の行が無ければ本文は変えない・空の値は空にする", applied != null && applied.Body == null && applied.Cc == "" && applied.Subject == "only");
        applied = null;
        var badHeader = ai.Serve(Request("mail-compose-set", "From: x@example.invalid\n\nbody"));
        check("AI: 差出人など知らない頭の行は断る（何も直さない）", badHeader.StartsWith("error\t", StringComparison.Ordinal) && applied == null, badHeader);
        var badAddress = ai.Serve(Request("mail-compose-set", "To: not an address\n\nbody"));
        check("AI: 読めないアドレスは断る（何も直さない）", badAddress.StartsWith("error\t", StringComparison.Ordinal) && applied == null, badAddress);
        var twice = ai.Serve(Request("mail-compose-set", "Subject: a\nSubject: b"));
        check("AI: 同じ頭の行が2つなら断る", twice.StartsWith("error\t", StringComparison.Ordinal) && applied == null, twice);
        // 2026-12-03 のレビューで見つかった場面（直す前に NG を確かめた）
        applied = null;
        var version = composing.Version;
        ai.Serve(Request("mail-compose-set", "Version: " + version + "\nSubject: keep body\n"));
        check("AI: 頭の行だけのファイルの終わりの改行で、本文を消さない", applied != null && applied.Body == null && applied.Subject == "keep body", applied == null ? "null" : "body=" + (applied.Body == null ? "null" : "\"" + applied.Body + "\""));
        applied = null;
        ai.Serve(Request("mail-compose-set", "Version: " + version + "\r\nSubject: keep body\r\n\r\n\r\n"));
        check("AI: 空の行のあとが空なら、本文は変えない", applied != null && applied.Body == null);
        applied = null;
        var noAt = ai.Serve(Request("mail-compose-set", "Version: " + version + "\nTo: foo\n"));
        check("AI: @ の無いアドレスは断る（送るときと同じ）", noAt.StartsWith("error\t", StringComparison.Ordinal) && applied == null, noAt);
        var staleSet = ai.Serve(Request("mail-compose-set", "Version: 0000\nSubject: x\n"));
        check("AI: 読んだあとに書く画面が変わっていたら直さない", staleSet.StartsWith("error\t", StringComparison.Ordinal) && applied == null && staleSet.Contains("-Compose"), staleSet);
        var noVersion = ai.Serve(Request("mail-compose-set", "Subject: x\n"));
        check("AI: 読んだときの印の無いファイルは断る", noVersion.StartsWith("error\t", StringComparison.Ordinal) && applied == null, noVersion);
        // PST（AI に渡さない）のメールへの返信は、送れるアカウント（AI に渡す）を差出人にして開く。元のアカウントは差出人にすり替えない（2026-12-10 のレビュー）
        var keep0 = composing;
        string pstSender, pstOrigin;
        ComposeStart.Choose(new List<MailAccount> { new MailAccount { Name = "work" } }, "private", null, out pstSender, out pstOrigin);
        composing = new ComposeSnapshot { Account = pstSender, Origin = pstOrigin, From = "Me", To = "secret@example.invalid", Subject = "Re: 昔のメール", Body = "b", QuoteHeading = "h", QuoteText = "h\n> PST の本文" };
        var pstCompose = ai.Serve(Request("mail-compose"));
        check("AI: 送れないアカウント（PST）のメールへの返信で差出人を替えても、元のアカウントが AI に渡さないものなら読めない", pstSender == "work" && pstOrigin == "private" && pstCompose.StartsWith("error\t", StringComparison.Ordinal) && !pstCompose.Contains("PST の本文"), pstSender + " / " + pstOrigin + " / " + pstCompose);
        string keptSender, keptOrigin;
        ComposeStart.Choose(new List<MailAccount> { new MailAccount { Name = "other" }, new MailAccount { Name = "work" } }, "work", null, out keptSender, out keptOrigin);
        check("書く画面: 送れるアカウントのメールへの返信は、そのアカウントが差出人", keptSender == "work" && keptOrigin == "work", keptSender + " / " + keptOrigin);
        string savedSender, savedOrigin;
        ComposeStart.Choose(new List<MailAccount> { new MailAccount { Name = "other" }, new MailAccount { Name = "work" } }, "work", "private", out savedSender, out savedOrigin);
        check("書く画面: カレンダーの写し（PST で登録）からの返信は、差出人を替えても元は登録したアカウント", savedSender == "work" && savedOrigin == "private", savedSender + " / " + savedOrigin);
        // PST のメールへの返信の差出人（2026-12-10 のレビュー: PST のアカウントで宛先を決めると、アドレスが無いので自分を除けず、全員に返信で自分が CC に入った）
        var meWork = new MailAccount { Name = "work", Address = "me@example.invalid" };
        var meOther = new MailAccount { Name = "other", Address = "other@example.invalid" };
        var sendable = new List<MailAccount> { meOther, meWork };
        var received = new MimeMessage();
        received.From.Add(new MailboxAddress("Client", "client@example.invalid"));
        received.To.Add(new MailboxAddress("Me", "me@example.invalid"));
        received.Cc.Add(new MailboxAddress("Boss", "boss@example.invalid"));
        received.Subject = "相談";
        var replySender = ComposeStart.SenderFor(sendable, received, null);
        List<MailboxAddress> pstTo, pstCc;
        MailCompose.ReplyRecipients(replySender, received, true, out pstTo, out pstCc);
        check("書く画面: PST のメールに全員に返信すると、宛先に自分のアドレスがある送れるアカウントが差出人で、自分は宛先・CC に入らない",
              replySender.Name == "work" && pstTo.Concat(pstCc).All(box => box.Address != "me@example.invalid") && pstTo.Any(box => box.Address == "client@example.invalid") && pstCc.Any(box => box.Address == "boss@example.invalid"),
              replySender.Name + " / to=" + MailCompose.Join(pstTo) + " / cc=" + MailCompose.Join(pstCc));
        var sentByMe = new MimeMessage();
        sentByMe.From.Add(new MailboxAddress("Me", "other@example.invalid"));
        sentByMe.To.Add(new MailboxAddress("Client", "client@example.invalid"));
        var sentSender = ComposeStart.SenderFor(sendable, sentByMe, null);
        MailCompose.ReplyRecipients(sentSender, sentByMe, false, out pstTo, out pstCc);
        check("書く画面: PST の送信済み（自分が送ったメール）への返信は、そのアドレスのアカウントが差出人で、宛先は元の宛先", sentSender.Name == "other" && MailCompose.Join(pstTo).Contains("client@example.invalid") && !MailCompose.Join(pstTo).Contains("other@example.invalid"), sentSender.Name + " / to=" + MailCompose.Join(pstTo));
        check("書く画面: 送れるアカウントが無ければ PST のメールに返信しない（差出人を決めない）", ComposeStart.SenderFor(new List<MailAccount>(), received, null) == null, "");
        composing = keep0;
        var inherited = new ComposeSnapshot { Account = "work", Origin = "private", From = "Me", To = "secret@example.invalid", Subject = "Re: 秘密", Body = "b", QuoteHeading = "h", QuoteText = "h\n> 渡さないアカウントの本文" };
        applied = null;
        var versionLine = composeText.Split('\n').First(line => line.StartsWith("Version:", StringComparison.Ordinal));
        var copied = ai.Serve(Request("mail-compose-set", versionLine + "\nSubject: copied\n"));
        check("AI: -Compose の Version の行を丸ごと写しても直せる", copied.StartsWith("ok\t", StringComparison.Ordinal) && applied != null && applied.Subject == "copied", copied + " / " + versionLine);
        ai.ComposeRead = () => ComposeSnapshot.NoAnswer;
        var slow = ai.Serve(Request("mail-compose"));
        check("AI: 画面が応えなければ、書く画面が無いとは言わない", slow.StartsWith("error\t", StringComparison.Ordinal) && slow.Contains("応えなかった") && !slow.Contains("出していない"), slow);
        ai.ComposeRead = () => composing;
        var keep = composing;
        composing = inherited;
        var leak = ai.Serve(Request("mail-compose"));
        check("AI: 渡さないアカウントのメールへの返信は、差出人を替えても読めない", leak.StartsWith("error\t", StringComparison.Ordinal) && !leak.Contains("private") && !leak.Contains("秘密"), leak);
        composing = keep;

        applied = null;
        composing.Busy = true;
        var busy = ai.Serve(Request("mail-compose-set", "Version: " + composing.Version + "\nSubject: x"));
        check("AI: 送っている途中は直さない", busy.StartsWith("error\t", StringComparison.Ordinal) && applied == null, busy);
        composing.Busy = false;
        ai.ComposeApply = edit => "書く画面を閉じていた";
        var gone = ai.Serve(Request("mail-compose-set", "Version: " + composing.Version + "\nSubject: x"));
        check("AI: 直す前に閉じていたら、直していないと答える", gone.StartsWith("error\t", StringComparison.Ordinal) && gone.Contains("何もしていない"), gone);

        // AI に渡すアカウントが無ければ、何もしない
        var off = new MailAi(aiFolder, () => new MailAiSetup { Accounts = new List<MailAccount> { hidden }, Store = root, Password = account => "secret" }, name => false, null);
        var offAnswer = off.Serve(Request("mail-folders", ""));
        check("AI: 渡すアカウントが無ければ断る", offAnswer.StartsWith("error\t", StringComparison.Ordinal) && offAnswer.Contains("AI に渡すアカウントが無い"), offAnswer);
        Tsuzuri.Mail.MailClient.TestSmtp = null;
    }
}
