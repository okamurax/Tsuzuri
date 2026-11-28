using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// 偽の SMTP のサーバー（試験だけ）。MailKit の本物の SmtpClient からの命令に答える。
// 場合ごとに、ログインを断る・宛先を断る・本文を断る・本文を受け取ったあと返事の前に切れる・受け取ったあと QUIT で切れる、を作れる
public enum SmtpCase
{
    Success,
    AuthRejected,
    RecipientRejected,
    BodyRejected,
    DropBeforeReply,
    QuitFails,
}

public sealed class FakeSmtpConnection : Stream
{
    private readonly SmtpCase _case;
    private readonly Queue<byte> _output = new Queue<byte>();
    private readonly StringBuilder _line = new StringBuilder();
    private bool _data;
    private bool _dropped;
    public int Accepted;

    public FakeSmtpConnection(SmtpCase which)
    {
        _case = which;
        Send("220 fake ESMTP\r\n");
    }

    private void Send(string text)
    {
        foreach (var b in Encoding.ASCII.GetBytes(text)) _output.Enqueue(b);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_dropped && _output.Count == 0) throw new IOException("fake SMTP dropped the connection");
        var n = 0;
        while (n < count && _output.Count > 0) buffer[offset + n++] = _output.Dequeue();
        if (n == 0) throw new IOException("fake SMTP has nothing to say");
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            _line.Append((char)buffer[offset + i]);
            if (buffer[offset + i] != '\n') continue;
            var line = _line.ToString().TrimEnd('\r', '\n');
            _line.Clear();
            Handle(line);
        }
    }

    private void Handle(string line)
    {
        if (_data)
        {
            if (line != ".") return;
            _data = false;
            if (_case == SmtpCase.BodyRejected)
            {
                Send("554 rejected\r\n");
                return;
            }
            Accepted++;
            if (_case == SmtpCase.DropBeforeReply)
            {
                _dropped = true;   // 受け取ったが、返事の前に切れた（送れたかどうか分からない）
                return;
            }
            Send("250 queued\r\n");
            return;
        }
        var upper = line.ToUpperInvariant();
        if (upper.StartsWith("EHLO")) Send("250-fake\r\n250-AUTH PLAIN\r\n250 8BITMIME\r\n");
        else if (upper.StartsWith("AUTH")) Send(_case == SmtpCase.AuthRejected ? "535 bad credentials\r\n" : "235 ok\r\n");
        else if (upper.StartsWith("MAIL FROM")) Send("250 ok\r\n");
        else if (upper.StartsWith("RCPT TO")) Send(_case == SmtpCase.RecipientRejected ? "550 no such user\r\n" : "250 ok\r\n");
        else if (upper == "DATA")
        {
            _data = true;
            Send("354 go\r\n");
        }
        else if (upper == "QUIT")
        {
            if (_case == SmtpCase.QuitFails) _dropped = true;
            else Send("221 bye\r\n");
        }
        else if (upper == "RSET") Send("250 ok\r\n");
        else throw new InvalidOperationException("fake SMTP does not know: " + line);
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
