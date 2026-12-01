using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// 偽の IMAP のサーバー（試験だけ）。メールボックスの中身（UID・印・件名）を持ち、MailKit の本物の ImapClient からの命令に答える。
// UIDPLUS・MOVE の有無、頼んでいないメールの FETCH を混ぜて返す、ほかのメーラーが削除の印を付ける、を切り替えられる。
// 分からない命令が来たら例外にする（試験で気づくように）
public sealed class FakeMail
{
    public uint Uid;
    public string Subject = "subject";
    public string From = "sender@example.invalid";
    /// <summary>宛先（ENVELOPE で返す）。</summary>
    public string To = "me@example.invalid";
    /// <summary>CC（ENVELOPE で返す。無ければ null）。</summary>
    public string Cc;
    public HashSet<string> Flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public string Body = "body";
    /// <summary>APPEND で受け取ったメールの元の形（あればそれを返す）。</summary>
    public string Stored;
    /// <summary>頭に足す見出しの行（"Cc: x@example.invalid\r\n" など）。</summary>
    public string Extra = string.Empty;

    public string Raw()
    {
        if (Stored != null) return Stored;
        return Extra + "From: " + From + "\r\nTo: me@example.invalid\r\nSubject: " + Subject + "\r\nMessage-Id: <m" + Uid + "@example.invalid>\r\nDate: Mon, 02 Nov 2026 10:00:00 +0900\r\n"
               + "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n" + Body + "\r\n";
    }
}

public sealed class FakeBox
{
    public string Name;
    /// <summary>LIST で返すサーバーの印（SPECIAL-USE。"\\Trash" など。無ければ null）。</summary>
    public string Use;
    /// <summary>入れ物だけのフォルダ（\Noselect。SELECT・EXAMINE を断る）。</summary>
    public bool NoSelect;
    public uint Validity = 100;
    public uint NextUid = 1;
    public List<FakeMail> Mails = new List<FakeMail>();

    public FakeMail Add(string subject, params string[] flags)
    {
        var mail = new FakeMail { Uid = NextUid++, Subject = subject };
        foreach (var flag in flags) mail.Flags.Add(flag);
        Mails.Add(mail);
        return mail;
    }
}

public sealed class FakeImapServer
{
    public bool UidPlus;
    public bool Move;
    /// <summary>UID FETCH のたびに、頼んでいないメールの印の知らせ（FETCH）を混ぜて返す。</summary>
    public bool Unsolicited;
    /// <summary>こちらが削除の印を付けた直後に、ほかのメーラーがこの UID に削除の印を付ける（0 ならしない）。</summary>
    public uint OtherClientDeletes;
    /// <summary>移す・写す・印を付ける・消し去るに「できた」と答えるが、何もしない（2026-11-30。利用者のサーバーで、ごみ箱へ移したのに元のフォルダに残り、知らせも出なかった）。</summary>
    public bool IgnoreChanges;
    /// <summary>逆順の範囲（171:169 など）を空として扱う（2026-11-30。利用者のサーバー Courier-IMAP がそうで、選んだメールを移す・消すが「OK」のまま何もしなかった）。</summary>
    public bool ReversedRangeIsEmpty;
    /// <summary>UNSELECT を持たない（Courier-IMAP と同じ。2026-11-30）。</summary>
    public bool NoUnselect;
    /// <summary>EXAMINE で開いている（読むだけで選んでいる）フォルダへの APPEND を断る（Courier-IMAP の「Current box is selected READ-ONLY」。2026-11-30）。</summary>
    public bool AppendRefusesExamined;
    /// <summary>本文の一部を読む FETCH（BODY.PEEK[TEXT]<…>）を断る（2026-11-30。下書きの段の本文の頭が読めないサーバー）。</summary>
    public bool RefusePartialBody;
    /// <summary>移す・写す先の名前を、サーバーの中で別のフォルダに読み替える（別名。2026-11-30。移す先と元が同じ入れ物だと、新しい番号で元に入り直す）。</summary>
    public readonly Dictionary<string, string> Redirect = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public readonly List<FakeBox> Boxes = new List<FakeBox>();
    public readonly List<string> Log = new List<string>();

    public FakeBox Box(string name)
    {
        var box = Boxes.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (box == null) Boxes.Add(box = new FakeBox { Name = name });
        return box;
    }

    public string Capabilities()
    {
        return "IMAP4rev1 AUTH=PLAIN SASL-IR" + (NoUnselect ? string.Empty : " UNSELECT") + (UidPlus ? " UIDPLUS" : string.Empty) + (Move ? " MOVE" : string.Empty);
    }

    /// <summary>つないだ回数（つなぎを使い回しているかを見る）。</summary>
    public int Connections;

    /// <summary>上げると、それまでのつなぎを全部切ったことにする（そのつなぎへの書き込みは失敗する）。</summary>
    public int Generation;

    public void DropAll()
    {
        Generation++;
    }

    public Stream Open()
    {
        Connections++;
        return new FakeImapConnection(this);
    }

    public bool Sent(string command)
    {
        return Log.Any(line => line.IndexOf(command, StringComparison.OrdinalIgnoreCase) >= 0);
    }
}

public sealed class FakeImapConnection : Stream
{
    private readonly FakeImapServer _server;
    private readonly Queue<byte> _output = new Queue<byte>();
    private readonly List<byte> _input = new List<byte>();
    private FakeBox _selected;
    private bool _readOnly;
    private int _literal = -1;
    private string _pending;
    private readonly int _generation;

    public FakeImapConnection(FakeImapServer server)
    {
        _server = server;
        _generation = server.Generation;
        Send("* OK [CAPABILITY " + server.Capabilities() + "] fake ready\r\n");
    }

    /// <summary>LIST の型（* はどれでも、% は「/」のほかどれでも）。</summary>
    private static bool Matches(string pattern, string name)
    {
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("%", "[^/]*") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private void Send(string text)
    {
        foreach (var b in Encoding.UTF8.GetBytes(text)) _output.Enqueue(b);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = 0;
        while (n < count && _output.Count > 0) buffer[offset + n++] = _output.Dequeue();
        if (n == 0) throw new IOException("fake server has nothing to say");
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (_generation != _server.Generation) throw new IOException("fake server dropped the connection");
        for (var i = 0; i < count; i++)
        {
            _input.Add(buffer[offset + i]);
            if (_literal >= 0)
            {
                if (_input.Count < _literal) continue;
                var data = Encoding.UTF8.GetString(_input.ToArray());
                _input.Clear();
                _literal = -1;
                _pending += data;
                continue;
            }
            var length = _input.Count;
            if (length < 2 || _input[length - 2] != '\r' || _input[length - 1] != '\n') continue;
            var line = Encoding.UTF8.GetString(_input.ToArray(), 0, length - 2);
            _input.Clear();
            if (_pending != null)
            {
                line = _pending + line;
                _pending = null;
            }
            // 文字の塊（{n}）を待つ
            var open = line.LastIndexOf('{');
            if (line.EndsWith("}") && open >= 0)
            {
                _literal = int.Parse(line.Substring(open + 1, line.Length - open - 2).TrimEnd('+'), CultureInfo.InvariantCulture);
                _pending = line + "\r\n";
                Send("+ go ahead\r\n");
                continue;
            }
            Handle(line);
        }
    }

    private void Handle(string line)
    {
        _server.Log.Add(line);
        var cut = line.IndexOf(' ');
        var tag = line.Substring(0, cut);
        var rest = line.Substring(cut + 1);
        var tokens = Tokens(rest);
        var command = tokens[0].ToUpperInvariant();
        var uid = false;
        if (command == "UID")
        {
            uid = true;
            tokens.RemoveAt(0);
            command = tokens[0].ToUpperInvariant();
        }
        tokens.RemoveAt(0);
        switch (command)
        {
            case "CAPABILITY":
                Send("* CAPABILITY " + _server.Capabilities() + "\r\n" + tag + " OK done\r\n");
                return;
            case "AUTHENTICATE":
            case "LOGIN":
                Send(tag + " OK [CAPABILITY " + _server.Capabilities() + "] logged in\r\n");
                return;
            case "LIST":
                {
                    var pattern = tokens.Count > 1 ? tokens[1] : string.Empty;
                    var builder = new StringBuilder();
                    if (pattern.Length == 0) builder.Append("* LIST (\\Noselect) \"/\" \"\"\r\n");
                    else
                        foreach (var box in _server.Boxes.Where(item => Matches(pattern, item.Name)))
                        {
                            var children = _server.Boxes.Any(other => other.Name.StartsWith(box.Name + "/", StringComparison.OrdinalIgnoreCase));
                            builder.Append("* LIST (").Append(children ? "\\HasChildren" : "\\HasNoChildren").Append(box.NoSelect ? " \\Noselect" : string.Empty).Append(box.Use != null ? " " + box.Use : string.Empty).Append(") \"/\" \"").Append(box.Name).Append("\"\r\n");
                        }
                    Send(builder + tag + " OK list\r\n");
                    return;
                }
            case "LSUB":
                {
                    // 購読の一覧（試験では、全部のフォルダを購読しているものとする）
                    var pattern = tokens.Count > 1 ? tokens[1] : string.Empty;
                    var builder = new StringBuilder();
                    foreach (var box in _server.Boxes.Where(item => Matches(pattern, item.Name)))
                        builder.Append("* LSUB () \"/\" \"").Append(box.Name).Append("\"\r\n");
                    Send(builder + tag + " OK lsub\r\n");
                    return;
                }
            case "SUBSCRIBE":
            case "UNSUBSCRIBE":
                Send(tag + " OK " + command.ToLowerInvariant() + "d\r\n");
                return;
            case "CREATE":
                {
                    var name = tokens[0].TrimEnd('/');
                    if (_server.Boxes.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))) { Send(tag + " NO [ALREADYEXISTS] exists\r\n"); return; }
                    _server.Box(name);
                    Send(tag + " OK created\r\n");
                    return;
                }
            case "DELETE":
                {
                    var name = tokens[0];
                    if (string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase)) { Send(tag + " NO cannot delete INBOX\r\n"); return; }
                    var removed = _server.Boxes.RemoveAll(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                    Send(removed > 0 ? tag + " OK deleted\r\n" : tag + " NO no such mailbox\r\n");
                    return;
                }
            case "RENAME":
                {
                    var from = tokens[0];
                    var to = tokens[1];
                    if (_server.Boxes.Any(item => string.Equals(item.Name, to, StringComparison.OrdinalIgnoreCase))) { Send(tag + " NO [ALREADYEXISTS] exists\r\n"); return; }
                    foreach (var box in _server.Boxes.Where(item => string.Equals(item.Name, from, StringComparison.OrdinalIgnoreCase) || item.Name.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase)).ToList())
                        box.Name = to + box.Name.Substring(from.Length);
                    Send(tag + " OK renamed\r\n");
                    return;
                }
            case "SELECT":
            case "EXAMINE":
                {
                    var chosen = _server.Box(tokens[0]);
                    if (chosen.NoSelect)
                    {
                        Send(tag + " NO cannot select\r\n");
                        return;
                    }
                    _selected = chosen;
                    _readOnly = command == "EXAMINE";
                    Send("* FLAGS (\\Seen \\Answered \\Flagged \\Deleted \\Draft)\r\n* " + _selected.Mails.Count + " EXISTS\r\n* 0 RECENT\r\n"
                         + "* OK [UIDVALIDITY " + _selected.Validity + "] ok\r\n* OK [UIDNEXT " + _selected.NextUid + "] ok\r\n"
                         + tag + " OK [" + (_readOnly ? "READ-ONLY" : "READ-WRITE") + "] selected\r\n");
                    return;
                }
            case "STATUS":
                {
                    var box = _server.Box(tokens[0]);
                    var unseen = box.Mails.Count(mail => !mail.Flags.Contains("\\Seen") && !mail.Flags.Contains("\\Deleted"));
                    Send("* STATUS \"" + box.Name + "\" (MESSAGES " + box.Mails.Count + " UNSEEN " + unseen + " UIDVALIDITY " + box.Validity + " UIDNEXT " + box.NextUid + ")\r\n" + tag + " OK status\r\n");
                    return;
                }
            case "SEARCH":
                {
                    var position = 0;
                    if (tokens.Count > 1 && tokens[0].ToUpperInvariant() == "CHARSET") position = 2;
                    var found = _selected.Mails.Where(mail => Matches(mail, tokens, position)).ToList();
                    Send("* SEARCH" + string.Concat(found.Select(mail => " " + (uid ? mail.Uid : (uint)(_selected.Mails.IndexOf(mail) + 1)))) + "\r\n" + tag + " OK search\r\n");
                    // 探した直後にも、ほかのメーラーが印を付ける（MailKit の UIDPLUS の無いときの代わり（印のあるメールを探して外してから EXPUNGE）の、探したあとの割り込み）
                    OtherClientMarks();
                    return;
                }
            case "FETCH":
                {
                    var targets = Pick(tokens[0], uid);
                    var builder = new StringBuilder();
                    if (_server.Unsolicited)
                    {
                        // 頼んでいないメールの印の知らせ（ほかの端末で印が変わったときにサーバーが混ぜて返すもの）
                        var other = _selected.Mails.FirstOrDefault(mail => !targets.Contains(mail));
                        if (other != null) builder.Append("* ").Append(_selected.Mails.IndexOf(other) + 1).Append(" FETCH (UID ").Append(other.Uid).Append(" FLAGS (").Append(string.Join(" ", other.Flags)).Append("))\r\n");
                    }
                    var items = rest.ToUpperInvariant();
                    foreach (var mail in targets)
                    {
                        builder.Append("* ").Append(_selected.Mails.IndexOf(mail) + 1).Append(" FETCH (UID ").Append(mail.Uid);
                        if (items.Contains("FLAGS")) builder.Append(" FLAGS (").Append(string.Join(" ", mail.Flags)).Append(")");
                        if (items.Contains("INTERNALDATE")) builder.Append(" INTERNALDATE \"02-Nov-2026 10:00:00 +0900\"");
                        if (items.Contains("RFC822.SIZE")) builder.Append(" RFC822.SIZE ").Append(Encoding.UTF8.GetByteCount(mail.Raw()));
                        if (items.Contains("ENVELOPE"))
                            builder.Append(" ENVELOPE (\"Mon, 02 Nov 2026 10:00:00 +0900\" \"").Append(mail.Subject).Append("\" ((NIL NIL \"").Append(mail.From.Split('@')[0]).Append("\" \"").Append(mail.From.Split('@')[1])
                                   .Append("\")) NIL NIL ((NIL NIL \"").Append(mail.To.Split('@')[0]).Append("\" \"").Append(mail.To.Split('@')[1]).Append("\")) ")
                                   .Append(mail.Cc == null ? "NIL" : "((NIL NIL \"" + mail.Cc.Split('@')[0] + "\" \"" + mail.Cc.Split('@')[1] + "\"))")
                                   .Append(" NIL NIL \"<m").Append(mail.Uid).Append("@example.invalid>\")");
                        if (items.Contains("BODYSTRUCTURE")) builder.Append(" BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"utf-8\") NIL NIL \"7BIT\" 4 1 NIL NIL NIL NIL)");
                        // 本文の頭（MailKit の PreviewText は、サーバーに PREVIEW が無いと BODY.PEEK[TEXT]<0.512> で読む。2026-11-30）
                        var partial = System.Text.RegularExpressions.Regex.Match(items, @"BODY(?:\.PEEK)?\[TEXT\]<(\d+)\.(\d+)>");
                        if (partial.Success && _server.RefusePartialBody)
                        {
                            Send(tag + " BAD partial fetch not supported\r\n");
                            return;
                        }
                        if (partial.Success)
                        {
                            var text = mail.Body + "\r\n";
                            var start = Math.Min(int.Parse(partial.Groups[1].Value), text.Length);
                            var slice = text.Substring(start, Math.Min(int.Parse(partial.Groups[2].Value), text.Length - start));
                            builder.Append(" BODY[TEXT]<").Append(start).Append("> {").Append(Encoding.UTF8.GetByteCount(slice)).Append("}\r\n").Append(slice);
                        }
                        if (items.Contains("BODY.PEEK[]") || items.Contains("BODY[]"))
                        {
                            var raw = mail.Raw();
                            builder.Append(" BODY[] {").Append(Encoding.UTF8.GetByteCount(raw)).Append("}\r\n").Append(raw);
                        }
                        builder.Append(")\r\n");
                    }
                    Send(builder + tag + " OK fetch\r\n");
                    return;
                }
            case "STORE":
                {
                    if (_server.IgnoreChanges)
                    {
                        Send(tag + " OK ignored\r\n");
                        return;
                    }
                    var targets = Pick(tokens[0], uid);
                    var mode = tokens[1].ToUpperInvariant();
                    var flags = Flags(tokens.Skip(2));
                    foreach (var mail in targets)
                    {
                        if (mode.StartsWith("+")) foreach (var flag in flags) mail.Flags.Add(flag);
                        else if (mode.StartsWith("-")) foreach (var flag in flags) mail.Flags.Remove(flag);
                        else
                        {
                            mail.Flags.Clear();
                            foreach (var flag in flags) mail.Flags.Add(flag);
                        }
                    }
                    // こちらが削除の印を付けた・外した直後に、ほかのメーラーが印を付ける（外したあと EXPUNGE までの割り込みも作る）
                    if (flags.Contains("\\Deleted")) OtherClientMarks();
                    Send(tag + " OK store\r\n");
                    return;
                }
            case "EXPUNGE":
                {
                    if (_server.IgnoreChanges)
                    {
                        Send(tag + " OK ignored\r\n");
                        return;
                    }
                    if (uid && !_server.UidPlus) throw new InvalidOperationException("UID EXPUNGE without UIDPLUS");
                    var limit = uid ? Pick(tokens[0], true) : null;
                    Send(Expunge(limit) + tag + " OK expunge\r\n");
                    return;
                }
            case "CLOSE":
                Send(Expunge(null) + tag + " OK closed\r\n");   // CLOSE は削除の印のメールを消し去る（本物と同じ）
                _selected = null;
                return;
            case "UNSELECT":
                _selected = null;
                Send(tag + " OK unselected\r\n");
                return;
            case "COPY":
            case "MOVE":
                {
                    if (_server.IgnoreChanges)
                    {
                        Send(tag + " OK ignored\r\n");
                        return;
                    }
                    if (command == "MOVE" && !_server.Move) throw new InvalidOperationException("MOVE without MOVE capability");
                    var targets = Pick(tokens[0], uid);
                    string redirected;
                    var into = _server.Box(_server.Redirect.TryGetValue(tokens[1], out redirected) ? redirected : tokens[1]);
                    foreach (var mail in targets)
                    {
                        var copy = into.Add(mail.Subject, mail.Flags.Where(flag => flag != "\\Deleted").ToArray());
                        copy.Body = mail.Body;
                        copy.From = mail.From;
                    }
                    var text = string.Empty;
                    if (command == "MOVE")
                        foreach (var mail in targets.OrderByDescending(item => _selected.Mails.IndexOf(item)))
                        {
                            text += "* " + (_selected.Mails.IndexOf(mail) + 1) + " EXPUNGE\r\n";
                            _selected.Mails.Remove(mail);
                        }
                    Send(text + tag + " OK copied\r\n");
                    return;
                }
            case "APPEND":
                {
                    var box = _server.Box(tokens[0]);
                    if (_server.AppendRefusesExamined && _readOnly && ReferenceEquals(_selected, box))
                    {
                        Send(tag + " NO Current box is selected READ-ONLY.\r\n");
                        return;
                    }
                    var flags = tokens.Count > 2 && tokens[1].StartsWith("(") ? Flags(new[] { tokens[1] }) : new List<string>();
                    var mail = box.Add("appended", flags.ToArray());
                    var raw = line.Substring(line.IndexOf("}\r\n", StringComparison.Ordinal) + 3);
                    var subject = raw.Split(new[] { "\r\n" }, StringSplitOptions.None).FirstOrDefault(text => text.StartsWith("Subject:", StringComparison.OrdinalIgnoreCase));
                    if (subject != null) mail.Subject = subject.Substring(8).Trim();
                    mail.Stored = raw;   // 試験で中身（宛先・返信の印・本文）を見る
                    Send(tag + " OK appended\r\n");
                    return;
                }
            case "LOGOUT":
                Send("* BYE bye\r\n" + tag + " OK logout\r\n");
                return;
            case "NOOP":
                Send(tag + " OK noop\r\n");
                return;
            default:
                throw new InvalidOperationException("fake IMAP does not know: " + line);
        }
    }

    /// <summary>ほかのメーラーが、決めた UID に削除の印を付ける（こちらが削除の印を付けた直後と、探した直後）。</summary>
    private void OtherClientMarks()
    {
        if (_server.OtherClientDeletes == 0 || _selected == null) return;
        var other = _selected.Mails.FirstOrDefault(mail => mail.Uid == _server.OtherClientDeletes);
        if (other != null) other.Flags.Add("\\Deleted");
    }

        private string Expunge(List<FakeMail> limit)
    {
        if (_selected == null) return string.Empty;
        var text = new StringBuilder();
        foreach (var mail in _selected.Mails.Where(item => item.Flags.Contains("\\Deleted") && (limit == null || limit.Contains(item))).OrderByDescending(item => _selected.Mails.IndexOf(item)).ToList())
        {
            text.Append("* ").Append(_selected.Mails.IndexOf(mail) + 1).Append(" EXPUNGE\r\n");
            _selected.Mails.Remove(mail);
        }
        return text.ToString();
    }

    private static List<string> Flags(IEnumerable<string> tokens)
    {
        return tokens.SelectMany(token => token.Trim('(', ')').Split(' ')).Where(flag => flag.Length > 0).ToList();
    }

    /// <summary>番号の並び（1:3,5 や 2:*）のメール。UID か、並びの番号か。</summary>
    private List<FakeMail> Pick(string set, bool uid)
    {
        var picked = new List<FakeMail>();
        foreach (var part in set.Split(','))
        {
            var range = part.Split(':');
            Func<string, uint> number = text => text == "*" ? uint.MaxValue : uint.Parse(text, CultureInfo.InvariantCulture);
            var low = number(range[0]);
            var high = range.Length > 1 ? number(range[1]) : low;
            if (low > high && _server.ReversedRangeIsEmpty) continue;
            if (low > high)
            {
                var swap = low;
                low = high;
                high = swap;
            }
            for (var i = 0; i < _selected.Mails.Count; i++)
            {
                var mail = _selected.Mails[i];
                var key = uid ? mail.Uid : (uint)(i + 1);
                if (key >= low && key <= high && !picked.Contains(mail)) picked.Add(mail);
            }
        }
        return picked;
    }

    /// <summary>探す条件（ALL・DELETED・SEEN・FLAGGED・NOT・OR・UID・SUBJECT・FROM・TO・BODY・TEXT・括弧）。並びはどれも満たす（AND）。</summary>
    private bool Matches(FakeMail mail, List<string> tokens, int position)
    {
        var at = position;
        while (at < tokens.Count)
            if (!One(mail, tokens, ref at)) return false;
        return true;
    }

    private bool One(FakeMail mail, List<string> tokens, ref int at)
    {
        var token = tokens[at++];
        if (token.StartsWith("("))
        {
            var inner = Tokens(token.Substring(1, token.Length - 2));
            return Matches(mail, inner, 0);
        }
        switch (token.ToUpperInvariant())
        {
            case "ALL": return true;
            case "DELETED": return mail.Flags.Contains("\\Deleted");
            case "UNDELETED": return !mail.Flags.Contains("\\Deleted");
            case "SEEN": return mail.Flags.Contains("\\Seen");
            case "UNSEEN": return !mail.Flags.Contains("\\Seen");
            case "FLAGGED": return mail.Flags.Contains("\\Flagged");
            case "UNFLAGGED": return !mail.Flags.Contains("\\Flagged");
            case "NOT": return !One(mail, tokens, ref at);
            case "OR":
                {
                    var left = One(mail, tokens, ref at);
                    var right = One(mail, tokens, ref at);
                    return left || right;
                }
            case "UID": return Pick(tokens[at++], true).Contains(mail);
            // 偽のメールはどれも 2026-11-02 に送った
            case "SENTSINCE": return new DateTime(2026, 11, 2) >= DateTime.ParseExact(tokens[at++], "d-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture);
            case "SENTBEFORE": return new DateTime(2026, 11, 2) < DateTime.ParseExact(tokens[at++], "d-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture);
            case "SUBJECT": return mail.Subject.IndexOf(Term(tokens[at++]), StringComparison.OrdinalIgnoreCase) >= 0;
            case "FROM": return mail.From.IndexOf(Term(tokens[at++]), StringComparison.OrdinalIgnoreCase) >= 0;
            case "TO": return "me@example.invalid".IndexOf(Term(tokens[at++]), StringComparison.OrdinalIgnoreCase) >= 0;
            case "BODY":
            case "TEXT": return mail.Body.IndexOf(Term(tokens[at++]), StringComparison.OrdinalIgnoreCase) >= 0;
            default: throw new InvalidOperationException("fake IMAP does not know the search key: " + token);
        }
    }

    /// <summary>探す言葉（日本語などは {n} の塊で届くので、塊の中身を取り出す）。</summary>
    private static string Term(string token)
    {
        var cut = token.IndexOf("}\r\n", StringComparison.Ordinal);
        return token.StartsWith("{") && cut > 0 ? token.Substring(cut + 3) : token;
    }

    /// <summary>命令を、語・"引用"・(括弧) に分ける（引用の中の \" も読む）。</summary>
    private static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == ' ')
            {
                i++;
                continue;
            }
            if (text[i] == '"')
            {
                var builder = new StringBuilder();
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length) i++;
                    builder.Append(text[i++]);
                }
                i++;
                tokens.Add(builder.ToString());
                continue;
            }
            if (text[i] == '(')
            {
                var depth = 0;
                var start = i;
                do
                {
                    if (text[i] == '(') depth++;
                    else if (text[i] == ')') depth--;
                    i++;
                }
                while (i < text.Length && depth > 0);
                tokens.Add(text.Substring(start, i - start));
                continue;
            }
            var begin = i;
            while (i < text.Length && text[i] != ' ') i++;
            tokens.Add(text.Substring(begin, i - begin));
        }
        return tokens;
    }

    public override bool CanRead { get { return true; } }
    public override bool CanWrite { get { return true; } }
    public override bool CanSeek { get { return false; } }
    public override long Length { get { throw new NotSupportedException(); } }
    public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
    public override void SetLength(long value) { throw new NotSupportedException(); }
}
