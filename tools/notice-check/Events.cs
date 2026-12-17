using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Tsuzuri;

// Mac で通知を押したら Tsuzuri に戻る所（MacNotice の覚え・MacNoticeEvents・MacNoticeJson）の確かめ（2026-12-17）。
// 偽の受け口（この機械の中だけで待ち受ける TCP。/notify と /events の WebSocket を自前で話す）で、本体のものをそのまま動かす。本物のネットワークには送らない。
// ・覚え: 出した id にだけ応える・1 度だけ・古いものから忘れる・渡せなかった通知は忘れる
// ・つなぎ方: GET /events に合言葉・版・WebSocket の頭を付ける。101 と正しい Accept でつながる
// ・知らせ: click の id を渡す。ping・知らない種類・形の違う JSON は無視。分けて届いた知らせもつなぐ。Ping には覆いを掛けた Pong で答える
// ・切る: 覆いの掛かったフレーム・大きすぎる知らせ・黙ったまま（Silence）で切って、つなぎ直す
// ・断られた（404・401）: link.txt が替わるまでつなぎに行かない。通知を渡せたら、待たずにつなぎに行く
internal static class Events
{
    private const string Key = "0123456789abcdefKEY";
    private static Action<string, bool> _check;
    private static string _folder;

    public static void Run(Action<string, bool> check, string folder)
    {
        _check = check;
        _folder = folder;
        Remember();
        Json();
        Connect();
        Frames();
        Drops();
        Refused();
        Wake();
        StopQuickly();
    }

    private static void Check(string name, bool ok)
    {
        _check(name, ok);
    }

    // ---- 覚え

    private static void Remember()
    {
        var hit = 0;
        var id = MacNotice.NewId();
        Check("覚え: id は 32 桁の 0-9a-f", MacNotice.IsId(id));
        Check("覚え: 大文字・短い・null は id でない", !MacNotice.IsId(id.ToUpperInvariant().Replace('0', 'A')) && !MacNotice.IsId("abc") && !MacNotice.IsId(null) && !MacNotice.IsId(id + "0"));
        MacNotice.Remember(id, delegate { hit++; });
        Check("覚え: 覚えていない id は null", MacNotice.Clicked(MacNotice.NewId()) == null);
        var clicked = MacNotice.Clicked(id);
        Check("覚え: 出した id の動きを返す", clicked != null);
        if (clicked != null) clicked();
        Check("覚え: 動きはその通知のもの", hit == 1);
        Check("覚え: 2 度目は返さない", MacNotice.Clicked(id) == null);

        var first = MacNotice.NewId();
        MacNotice.Remember(first, delegate { });
        for (var index = 0; index < MacNotice.RememberCount; index++) MacNotice.Remember(MacNotice.NewId(), delegate { });
        Check("覚え: 数を超えたら古いものから忘れる", MacNotice.Clicked(first) == null);

        var forgotten = MacNotice.NewId();
        MacNotice.Remember(forgotten, delegate { });
        MacNotice.Forget(forgotten);
        Check("覚え: 忘れたら返さない", MacNotice.Clicked(forgotten) == null);

        // Post: 渡せた通知だけ覚える（渡した JSON の id と同じもの）
        using (var fake = new Fake())
        {
            var folder = WriteLink("post", fake.Port, Key);
            var done = new ManualResetEventSlim();
            var opened = 0;
            MacNotice.Post(folder, "mail", "題", "本文", delegate { opened++; }, null);
            MacNotice.Post(Path.Combine(_folder, "post-missing"), "mail", "題", "本文", delegate { opened += 100; }, delegate { done.Set(); });
            Check("Post: 済む", done.Wait(TimeSpan.FromSeconds(10)));
            var sentId = fake.NotifyIds.FirstOrDefault();
            var action = sentId != null ? MacNotice.Clicked(sentId) : null;
            Check("Post: 渡した id で動きが取り出せる", action != null);
            if (action != null) action();
            Check("Post: 取り出した動きはその通知のもの", opened == 1);
        }
    }

    // ---- JSON

    private static void Json()
    {
        var fields = MacNoticeJson.Flat("{\"type\":\"click\",\"id\":\"abc\"}");
        Check("JSON: 読める", fields != null && fields["type"] == "click" && fields["id"] == "abc");
        fields = MacNoticeJson.Flat(" { \"id\" : \"a\\u0062c\" , \"type\" : \"click\" , \"n\" : 3 , \"b\" : true , \"z\" : null } ");
        Check("JSON: 並び・空白・\\u・字でない値", fields != null && fields["id"] == "abc" && fields["type"] == "click" && fields["n"] == null);
        Check("JSON: 空の {}", MacNoticeJson.Flat("{}") != null);
        foreach (var bad in new[] { "", "click", "[]", "{\"a\":{}}", "{\"a\":[1]}", "{\"a\":\"x\"", "{\"a\":\"x\"}x", "{\"a\":\"x\",}", "{a:\"x\"}",
                                    "{\"a\":\"x\",\"a\":\"y\"}", "{\"a\":\"\\q\"}", "{\"a\":\"\\u12\"}", "{\"a\":\"改\n行\"}", "{\"a\":abc}", null })
            Check("JSON: 読まない（" + (bad ?? "null") + "）", MacNoticeJson.Flat(bad) == null);
    }

    // ---- 偽の受け口

    /// <summary>この機械の中だけで待ち受ける偽の受け口。/notify は 200 ok、/events は Behave で決める。</summary>
    private sealed class Fake : IDisposable
    {
        public readonly int Port;
        public readonly List<string> NotifyIds = new List<string>();
        public readonly List<Dictionary<string, string>> Upgrades = new List<Dictionary<string, string>>();
        public readonly List<byte[]> FromClient = new List<byte[]>();

        /// <summary>/events への答え。null なら 101 でつないで Session を動かす。番号なら、その番号で断る。</summary>
        public volatile int Refuse;

        /// <summary>受け口の合言葉（違えば 404）。</summary>
        public volatile string Token = Key;

        /// <summary>101 で返す Accept を壊す。</summary>
        public volatile bool BadAccept;

        /// <summary>つながったあとにすること（ストリームを渡す）。戻ったら閉じる。</summary>
        public Action<NetworkStream> Session = stream => Thread.Sleep(Timeout.Infinite);

        private readonly TcpListener _listener;
        private readonly List<TcpClient> _clients = new List<TcpClient>();

        public Fake()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            new Thread(Accept) { IsBackground = true }.Start();
        }

        public int EventsCount
        {
            get { lock (Upgrades) return Upgrades.Count; }
        }

        private void Accept()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    return;
                }
                lock (_clients) _clients.Add(client);
                new Thread(() => Serve(client)) { IsBackground = true }.Start();
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var head = ReadHead(stream);
                    if (head == null) return;
                    var first = head[""];
                    if (first.StartsWith("POST /notify "))
                    {
                        var length = int.Parse(head["content-length"]);
                        var body = new byte[length];
                        var done = 0;
                        while (done < length) done += stream.Read(body, done, length - done);
                        using (var parsed = JsonDocument.Parse(body))
                            lock (NotifyIds) NotifyIds.Add(parsed.RootElement.GetProperty("id").GetString());
                        Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                        return;
                    }
                    // 本物と同じく、行き先の字が合言葉ごと一致したときだけ（違えば 404）
                    if (!first.StartsWith("GET /events"))
                    {
                        Write(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }
                    lock (Upgrades) Upgrades.Add(head);
                    var refuse = Refuse;
                    if (refuse == 0 && !first.StartsWith("GET /events?token=" + Token + " ")) refuse = 404;
                    if (refuse != 0)
                    {
                        Write(stream, "HTTP/1.1 " + refuse + " No\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }
                    string challenge;
                    head.TryGetValue("sec-websocket-key", out challenge);
                    var accept = MacNoticeEvents.AcceptOf(challenge ?? string.Empty);
                    if (BadAccept) accept = MacNoticeEvents.AcceptOf("x");
                    Write(stream, "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
                    Session(stream);
                }
            }
            catch (Exception)
            {
            }
        }

        private static Dictionary<string, string> ReadHead(Stream stream)
        {
            var bytes = new List<byte>();
            while (true)
            {
                var one = stream.ReadByte();
                if (one < 0) return null;
                bytes.Add((byte)one);
                var count = bytes.Count;
                if (count >= 4 && bytes[count - 4] == '\r' && bytes[count - 3] == '\n' && bytes[count - 2] == '\r' && bytes[count - 1] == '\n') break;
            }
            var lines = Encoding.ASCII.GetString(bytes.ToArray()).Split("\r\n");
            var head = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "", lines[0] } };
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) head[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }
            return head;
        }

        private static void Write(Stream stream, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        public void Dispose()
        {
            _listener.Stop();
            lock (_clients)
                foreach (var client in _clients) client.Close();
        }
    }

    /// <summary>受け口からのフレーム（覆いなし。masked なら覆いを掛けた形＝決まり違反）。</summary>
    private static byte[] Frame(int op, byte[] payload, bool fin = true, bool masked = false)
    {
        var frame = new List<byte> { (byte)((fin ? 0x80 : 0) | op) };
        var mark = masked ? 0x80 : 0;
        if (payload.Length < 126) frame.Add((byte)(mark | payload.Length));
        else if (payload.Length < 65536)
        {
            frame.Add((byte)(mark | 126));
            frame.Add((byte)(payload.Length >> 8));
            frame.Add((byte)payload.Length);
        }
        else
        {
            frame.Add((byte)(mark | 127));
            for (var shift = 56; shift >= 0; shift -= 8) frame.Add((byte)((long)payload.Length >> shift));
        }
        if (masked)
        {
            var mask = new byte[] { 1, 2, 3, 4 };
            frame.AddRange(mask);
            frame.AddRange(payload.Select((each, index) => (byte)(each ^ mask[index % 4])));
        }
        else frame.AddRange(payload);
        return frame.ToArray();
    }

    private static byte[] Text(string text)
    {
        return Frame(1, Encoding.UTF8.GetBytes(text));
    }

    private static string Click(string id)
    {
        return "{\"type\":\"click\",\"id\":\"" + id + "\"}";
    }

    private static string WriteLink(string name, int port, string key, string addresses = "127.0.0.1")
    {
        var folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "link.txt"), MacNotice.Header + "\n" + port + "\n" + key + "\n" + addresses + "\n", new UTF8Encoding(false));
        return folder;
    }

    private static MacNoticeEvents Start(string folder, Action<string> clicked, int silenceMs = 5000)
    {
        var events = new MacNoticeEvents(folder, clicked)
        {
            Silence = TimeSpan.FromMilliseconds(silenceMs),
            ConnectWait = TimeSpan.FromSeconds(2),
            LinkRecheck = TimeSpan.FromMilliseconds(300),
            Retry = new[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200) },
        };
        events.Start();
        return events;
    }

    private static bool Until(Func<bool> condition, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            if (condition()) return true;
            Thread.Sleep(20);
        }
        return condition();
    }

    // ---- つなぎ方

    private static void Connect()
    {
        using (var fake = new Fake())
        {
            var ids = new List<string>();
            var id = MacNotice.NewId();
            fake.Session = stream =>
            {
                var bytes = Text(Click(id));
                stream.Write(bytes, 0, bytes.Length);
                Thread.Sleep(Timeout.Infinite);
            };
            var events = Start(WriteLink("connect", fake.Port, Key), got => { lock (ids) ids.Add(got); });
            try
            {
                Check("つなぐ: click の id が届く", Until(() => { lock (ids) return ids.Count == 1; }) && ids[0] == id);
                var head = fake.Upgrades.FirstOrDefault();
                Check("つなぐ: 合言葉は行き先に入れる（GET /events?token=合言葉）", head != null && head[""] == "GET /events?token=" + Key + " HTTP/1.1");
                Check("つなぐ: 合言葉を頭には入れない・版は付ける", head != null && !head.ContainsKey("x-zero-reach-token") && head["x-zero-reach-version"] == "1");
                Check("つなぐ: WebSocket の頭", head != null && head["upgrade"] == "websocket" && head["connection"] == "Upgrade" && head["sec-websocket-version"] == "13"
                    && Convert.FromBase64String(head["sec-websocket-key"]).Length == 16);
                Check("つなぐ: つながっている", events.Connected && events.Connects == 1);
                Thread.Sleep(400);
                Check("つなぐ: つながっている間は、つなぎ直さない", fake.EventsCount == 1);
            }
            finally
            {
                events.Stop();
            }
        }
    }

    // ---- 知らせ

    private static void Frames()
    {
        using (var fake = new Fake())
        {
            var ids = new List<string>();
            var a = MacNotice.NewId();
            var b = MacNotice.NewId();
            var c = MacNotice.NewId();
            var pong = new ManualResetEventSlim();
            byte[] pongFrame = null;
            fake.Session = stream =>
            {
                var parts = new List<byte[]>
                {
                    Text("{\"type\":\"ping\"}"),
                    Text("{\"type\":\"other\",\"id\":\"" + a + "\"}"),
                    Text("{\"type\":\"click\",\"id\":\"" + a.ToUpperInvariant() + "\"}"),
                    Text("{\"type\":\"click\",\"id\":\"" + a + "\""),
                    Text("{\"type\":\"click\",\"id\":{\"x\":\"" + a + "\"}}"),
                    Frame(2, Encoding.UTF8.GetBytes(Click(a))),   // 字でないフレーム
                    Text(Click(a)),
                    // 分けて届く知らせ（間に Ping が挟まる）
                    Frame(1, Encoding.UTF8.GetBytes(Click(b).Substring(0, 10)), fin: false),
                    Frame(9, new byte[] { 7, 8, 9 }),
                    Frame(0, Encoding.UTF8.GetBytes(Click(b).Substring(10)), fin: true),
                    Text(" { \"id\" : \"" + c + "\" , \"type\" : \"click\" , \"at\" : 12 } "),
                };
                foreach (var part in parts) stream.Write(part, 0, part.Length);
                // Pong を読む（覆いを掛けた 3 バイト）
                var head = new byte[2];
                stream.ReadExactly(head, 0, 2);
                var mask = new byte[4];
                stream.ReadExactly(mask, 0, 4);
                var payload = new byte[head[1] & 0x7f];
                stream.ReadExactly(payload, 0, payload.Length);
                pongFrame = new[] { head[0], head[1] }.Concat(payload.Select((each, index) => (byte)(each ^ mask[index % 4]))).ToArray();
                pong.Set();
                Thread.Sleep(Timeout.Infinite);
            };
            var events = Start(WriteLink("frames", fake.Port, Key), got => { lock (ids) ids.Add(got); });
            try
            {
                Check("知らせ: 正しい click だけが届く（ping・ほかの種類・大文字・壊れた JSON・入れ子・字でないフレームは無視）", Until(() => { lock (ids) return ids.Count >= 3; })
                    && ids.SequenceEqual(new[] { a, b, c }));
                Check("知らせ: Ping に Pong で答える（覆いを掛けて・同じ中身）", pong.Wait(TimeSpan.FromSeconds(5)) && pongFrame[0] == 0x8a && (pongFrame[1] & 0x80) != 0
                    && pongFrame.Skip(2).SequenceEqual(new byte[] { 7, 8, 9 }));
                Check("知らせ: 無視しても切らない", events.Connects == 1);
            }
            finally
            {
                events.Stop();
            }
        }
    }

    // ---- 切る

    private static void Drops()
    {
        var cases = new List<Tuple<string, Func<byte[]>>>
        {
            // 中身の無いものにする（覆いを見落とすと、覆いの 4 バイトを次のフレームと読んで黙って待つので、見落としが分かる）
            Tuple.Create("覆いの掛かったフレーム", new Func<byte[]>(() => Frame(1, new byte[0], masked: true))),
            Tuple.Create("大きすぎる知らせ", new Func<byte[]>(() => Text("{\"type\":\"ping\",\"pad\":\"" + new string('x', MacNoticeEvents.MaxMessage) + "\"}"))),
            Tuple.Create("大きすぎる知らせ（分けて）", new Func<byte[]>(() => Frame(1, new byte[3000], fin: false).Concat(Frame(0, new byte[3000], fin: false)).ToArray())),
            Tuple.Create("続きだけのフレーム", new Func<byte[]>(() => Frame(0, Encoding.UTF8.GetBytes("x")))),
            Tuple.Create("長い Ping", new Func<byte[]>(() => Frame(9, new byte[126]))),
            Tuple.Create("拡張の印", new Func<byte[]>(() => { var frame = Text("{}"); frame[0] |= 0x40; return frame; })),
            Tuple.Create("閉じる", new Func<byte[]>(() => Frame(8, new byte[] { 3, 232 }))),
        };
        foreach (var each in cases)
        {
            using (var fake = new Fake())
            {
                var bytes = each.Item2();
                fake.Session = stream =>
                {
                    stream.Write(bytes, 0, bytes.Length);
                    Thread.Sleep(Timeout.Infinite);
                };
                var events = Start(WriteLink("drop-" + Guid.NewGuid().ToString("N"), fake.Port, Key), null);
                try
                {
                    // Silence（5 秒）より前に切れること（黙っているから切ったのではない）
                    Check("切る: " + each.Item1 + " で切って、つなぎ直す", Until(() => fake.EventsCount >= 2, 2000));
                }
                finally
                {
                    events.Stop();
                }
            }
        }

        // 黙ったまま（受け口が止まった・VM がスリープから戻った）: Silence で切ってつなぎ直す
        using (var fake = new Fake())
        {
            var events = Start(WriteLink("silent", fake.Port, Key), null, silenceMs: 400);
            try
            {
                Check("切る: 黙ったままなら切って、つなぎ直す", Until(() => fake.EventsCount >= 2, 4000));
            }
            finally
            {
                events.Stop();
            }
        }

        // ping が届いている間は切らない
        using (var fake = new Fake())
        {
            var ping = Text("{\"type\":\"ping\"}");
            fake.Session = stream =>
            {
                while (true)
                {
                    stream.Write(ping, 0, ping.Length);
                    Thread.Sleep(150);
                }
            };
            var events = Start(WriteLink("pinging", fake.Port, Key), null, silenceMs: 400);
            try
            {
                Thread.Sleep(1500);
                Check("切る: ping が届いている間は切らない", fake.EventsCount == 1 && events.Connected);
            }
            finally
            {
                events.Stop();
            }
        }
    }

    // ---- 断られた

    private static void Refused()
    {
        foreach (var status in new[] { 404, 401, 409 })
        {
            using (var fake = new Fake { Refuse = status })
            {
                var folder = WriteLink("refused" + status, fake.Port, Key);
                var events = Start(folder, null);
                try
                {
                    Until(() => fake.EventsCount >= 1);
                    Thread.Sleep(1000);
                    Check("断られた（" + status + "）: link.txt が替わるまでつなぎに行かない", fake.EventsCount == 1);
                    fake.Refuse = 0;
                    fake.Token = Key + "2";
                    WriteLink("refused" + status, fake.Port, Key + "2");
                    Check("断られた（" + status + "）: link.txt が替わったら、つなぎに行く", Until(() => events.Connected));
                }
                finally
                {
                    events.Stop();
                }
            }
        }

        // 合言葉が違う（受け口が起動し直して合言葉が替わったのに、古い link.txt を読んだ）: 404 で断られ、link.txt が書き直されたらつなぐ
        using (var fake = new Fake { Token = Key + "new" })
        {
            var events = Start(WriteLink("token", fake.Port, Key), null);
            try
            {
                Until(() => fake.EventsCount >= 1);
                Thread.Sleep(800);
                Check("合言葉が違う: つながらず、link.txt が替わるまで待つ", !events.Connected && fake.EventsCount == 1);
                WriteLink("token", fake.Port, Key + "new");
                Check("合言葉が違う: link.txt が書き直されたら、つなぐ", Until(() => events.Connected));
            }
            finally
            {
                events.Stop();
            }
        }

        // 行き先にそのまま書けない字の合言葉: つなぎに行かない（書き方で受け口と食い違う）
        foreach (var key in new[] { "0123456789abcdef&x=1", "0123456789abcdef#frag", "0123456789abcdef%41", "0123456789abcdef+plus", "0123456789abcdef/../" })
        {
            using (var fake = new Fake { Token = key })
            {
                var events = Start(WriteLink("plain" + Guid.NewGuid().ToString("N"), fake.Port, key), null);
                Thread.Sleep(500);
                Check("合言葉の字: " + key + " ではつなぎに行かない", fake.EventsCount == 0);
                events.Stop();
            }
        }
        Check("合言葉の字: 英数字と - . _ ~ は書ける", MacNoticeEvents.PlainKey("Az09-._~Az09-._~") && !MacNoticeEvents.PlainKey("") && !MacNoticeEvents.PlainKey(null));

        using (var fake = new Fake { BadAccept = true })
        {
            var events = Start(WriteLink("accept", fake.Port, Key), null);
            try
            {
                Until(() => fake.EventsCount >= 1);
                Thread.Sleep(800);
                Check("断る: Accept が合わなければ、つながったことにしない", !events.Connected && events.Connects == 0 && fake.EventsCount == 1);
            }
            finally
            {
                events.Stop();
            }
        }

        // 答えない（受け口が止まっている）: 間を空けてつなぎ直す
        var dead = new TcpListener(IPAddress.Loopback, 0);
        dead.Start();
        var port = ((IPEndPoint)dead.LocalEndpoint).Port;
        dead.Stop();
        var gone = Start(WriteLink("dead", port, Key), null);
        Thread.Sleep(500);
        Check("つなげない: つながったことにしない", !gone.Connected && gone.Connects == 0);
        gone.Stop();
    }

    // ---- 通知を渡せたら、待たずにつなぎに行く

    private static void Wake()
    {
        using (var fake = new Fake { Refuse = 503 })
        {
            var folder = WriteLink("wake", fake.Port, Key);
            var events = new MacNoticeEvents(folder, null)
            {
                ConnectWait = TimeSpan.FromSeconds(2),
                LinkRecheck = TimeSpan.FromSeconds(60),
                Retry = new[] { TimeSpan.FromSeconds(60) },
            };
            events.Start();
            try
            {
                Until(() => fake.EventsCount >= 1);
                fake.Refuse = 0;
                Thread.Sleep(300);
                Check("起こす: 503 のあとは間を空ける", fake.EventsCount == 1);
                var done = new ManualResetEventSlim();
                MacNotice.Post(folder, "mail", "題", "本文", null, null);
                MacNotice.Post(Path.Combine(_folder, "wake-missing"), "mail", "題", "本文", null, delegate { done.Set(); });
                done.Wait(TimeSpan.FromSeconds(10));
                Check("起こす: 通知を渡せたら、待たずにつなぎに行く", Until(() => events.Connected, 3000));
            }
            finally
            {
                events.Stop();
            }
        }
    }

    private static void StopQuickly()
    {
        using (var fake = new Fake())
        {
            var events = Start(WriteLink("stop", fake.Port, Key), null, silenceMs: 60000);
            Until(() => events.Connected);
            var started = DateTime.UtcNow;
            events.Stop();
            Check("止める: つながっていても、すぐ切れる", Until(() => !events.Connected, 2000) && DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
            Thread.Sleep(500);
            Check("止める: 止めたあとはつなぎ直さない", fake.EventsCount == 1);
        }
    }
}
