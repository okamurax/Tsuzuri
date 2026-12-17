using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using Tsuzuri;

// 通知を Mac の受け口に渡す所（Tsuzuri/MacNotice.cs）の確かめ（2026-12-15。tools/notice-check.sh から動かす）。
// 本体の MacNotice をそのままコンパイルし、この機械の中だけで待ち受ける偽の受け口（HTTP）に渡す。本物のネットワークには送らない。
// ・link.txt: 1 行目・ポート・合言葉・アドレスの形が違えば渡さない（古い受け口・書きかけ）
// ・渡す JSON: 改行・引用符・絵文字が入っても必ず 1 行で、読み戻すと元の字になる
// ・渡し方: POST /notify に合言葉と版を付ける。200 と ok で渡せた。断られた・つなげないは渡せなかった（呼ぶ側が Windows に出す）
// ・順番: 続けて頼んだ通知は、頼んだ順に届く
// ・押されたら戻る（2026-12-17）: Events.cs
internal static class Program
{
    private const string Key = "0123456789abcdefKEY";
    private static int _ng;
    private static string _folder;

    private sealed class Got
    {
        public string Method, Path, Token, Version, Type, Body;
    }

    private static int Main()
    {
        _folder = Path.Combine(Path.GetTempPath(), "tsuzuri-notice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        try
        {
            Link();
            Line();
            Send();
            Order();
            Events.Run(Check, _folder);
        }
        finally
        {
            Directory.Delete(_folder, true);
        }
        Console.WriteLine(_ng == 0 ? "全部 OK" : "NG: " + _ng + " 件");
        return _ng == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        if (ok) return;
        _ng++;
        Console.WriteLine("NG: " + name);
    }

    private static bool Parse(params string[] lines)
    {
        int port;
        string key;
        List<string> addresses;
        return MacNotice.ParseLink(lines, out port, out key, out addresses);
    }

    private static void Link()
    {
        int port;
        string key;
        List<string> addresses;
        Check("link: 正しい形を読む", MacNotice.ParseLink(new[] { MacNotice.Header, "49152", Key, "10.0.0.2\t10.0.0.3", "" }, out port, out key, out addresses)
            && port == 49152 && key == Key && addresses.SequenceEqual(new[] { "10.0.0.2", "10.0.0.3" }));
        Check("link: 行の端の空白・CR を落とす", MacNotice.ParseLink(new[] { MacNotice.Header + "\r", " 49152 ", Key + " ", " 10.0.0.2 " }, out port, out key, out addresses)
            && port == 49152 && key == Key && addresses.SequenceEqual(new[] { "10.0.0.2" }));
        Check("link: 1 行目が違う（TCP の形の版）", !Parse("zero-reach-notify 1", "49152", Key, "10.0.0.2"));
        Check("link: 1 行目が違う（次の版）", !Parse("zero-reach-notify http 2", "49152", Key, "10.0.0.2"));
        Check("link: 画面の受け口の link.txt", !Parse("tsuzuri-capture 1", "49152", Key, "10.0.0.2"));
        Check("link: 行が足りない", !Parse(MacNotice.Header, "49152", Key));
        Check("link: ポートが数でない", !Parse(MacNotice.Header, "abc", Key, "10.0.0.2"));
        Check("link: ポートが 0", !Parse(MacNotice.Header, "0", Key, "10.0.0.2"));
        Check("link: ポートが大きすぎる", !Parse(MacNotice.Header, "65536", Key, "10.0.0.2"));
        Check("link: ポートに符号", !Parse(MacNotice.Header, "+80", Key, "10.0.0.2"));
        Check("link: 合言葉が短い", !Parse(MacNotice.Header, "49152", "short", "10.0.0.2"));
        Check("link: 合言葉に空白", !Parse(MacNotice.Header, "49152", "0123456789 abcdefgh", "10.0.0.2"));
        Check("link: 合言葉に ASCII でない字", !Parse(MacNotice.Header, "49152", "0123456789abcdefあ", "10.0.0.2"));
        Check("link: アドレスが無い", !Parse(MacNotice.Header, "49152", Key, " "));
        Check("link: null", !MacNotice.ParseLink(null, out port, out key, out addresses));
        Check("link: ファイルが無い", !MacNotice.ReadLink(Path.Combine(_folder, "none"), out port, out key, out addresses));
    }

    private static void Line()
    {
        var samples = new[]
        {
            "ふつうの文",
            "1 行目\n2 行目\r\n3 行目",
            "引用符 \" と \\ と / とタブ\t",
            "絵文字 😀 と 𠮷",
            "行を分ける字 \u2028 と \u2029 と \u0085",
            "制御文字 \u0000\u0001\u001f\u007f",
            "{\"id\":\"x\"}\n{\"kind\":\"y\"}",
            "",
        };
        foreach (var sample in samples)
        {
            var line = MacNotice.Line("id1", "mail", sample, sample);
            Check("JSON: 1 行になる（" + sample.Length + " 字）", !line.Any(each => each == '\n' || each == '\r' || each == '\u2028' || each == '\u2029' || each < 0x20));
            try
            {
                using (var parsed = JsonDocument.Parse(line))
                {
                    var root = parsed.RootElement;
                    Check("JSON: 元に戻る（" + sample.Length + " 字）", root.GetProperty("id").GetString() == "id1" && root.GetProperty("kind").GetString() == "mail"
                        && root.GetProperty("title").GetString() == sample && root.GetProperty("text").GetString() == sample);
                }
            }
            catch (JsonException)
            {
                Check("JSON: 読める（" + sample.Length + " 字）", false);
            }
        }
        // 途中で切れた絵文字（2 つ組の片方だけ）: そのまま入れると読めない JSON になる（2026-12-15 のレビュー）
        foreach (var broken in new[] { "切れた \ud83d", "\ude00 後ろだけ", "間 \ud83d 間" })
        {
            try
            {
                using (var parsed = JsonDocument.Parse(MacNotice.Line("id1", "mail", broken, broken)))
                    Check("JSON: 片方だけの 2 つ組は印に替える", parsed.RootElement.GetProperty("text").GetString() == broken.Replace('\ud83d', '\ufffd').Replace('\ude00', '\ufffd'));
            }
            catch (JsonException)
            {
                Check("JSON: 片方だけの 2 つ組があっても読める", false);
            }
        }
        using (var parsed = JsonDocument.Parse(MacNotice.Line(null, null, null, null)))
            Check("JSON: null は空の字", parsed.RootElement.GetProperty("title").GetString() == string.Empty);
    }

    /// <summary>偽の受け口。answer が何を返すかを決める（番号と中身）。</summary>
    private sealed class Fake : IDisposable
    {
        public readonly int Port;
        public readonly List<Got> Requests = new List<Got>();
        private readonly HttpListener _listener = new HttpListener();
        private readonly Func<Got, Tuple<int, string>> _answer;

        public Fake(Func<Got, Tuple<int, string>> answer)
        {
            _answer = answer;
            Port = FreePort();
            _listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
            _listener.Start();
            new Thread(Run) { IsBackground = true }.Start();
        }

        private void Run()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = _listener.GetContext();
                }
                catch (Exception)
                {
                    return;
                }
                var got = new Got
                {
                    Method = context.Request.HttpMethod,
                    Path = context.Request.RawUrl,
                    Token = context.Request.Headers["X-Zero-Reach-Token"],
                    Version = context.Request.Headers["X-Zero-Reach-Version"],
                    Type = context.Request.ContentType,
                };
                using (var reader = new StreamReader(context.Request.InputStream, new UTF8Encoding(false)))
                    got.Body = reader.ReadToEnd();
                lock (Requests) Requests.Add(got);
                var answer = _answer(got);
                var bytes = Encoding.UTF8.GetBytes(answer.Item2);
                try
                {
                    context.Response.StatusCode = answer.Item1;
                    context.Response.ContentLength64 = bytes.Length;
                    context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    context.Response.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        public void Dispose()
        {
            _listener.Close();
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string WriteLink(string name, int port, string key, string addresses, string header = null)
    {
        var folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "link.txt"), (header ?? MacNotice.Header) + "\n" + port + "\n" + key + "\n" + addresses + "\n", new UTF8Encoding(false));
        return folder;
    }

    /// <summary>本物の受け口と同じ決まり: 合言葉が違えば 401、版が違えば 409、JSON でなければ 400。</summary>
    private static Tuple<int, string> Real(Got got)
    {
        if (got.Token != Key) return Tuple.Create(401, "token");
        if (got.Version != "1") return Tuple.Create(409, "version");
        try
        {
            using (JsonDocument.Parse(got.Body)) return Tuple.Create(200, "ok");
        }
        catch (JsonException)
        {
            return Tuple.Create(400, "json");
        }
    }

    private static void Send()
    {
        using (var fake = new Fake(Real))
        {
            var folder = WriteLink("ok", fake.Port, Key, "127.0.0.1");
            Check("渡す: 200 と ok で渡せた", MacNotice.Send(folder, "mattermost", "題\n2 行目", "本文 \"x\" 😀"));
            var got = fake.Requests.LastOrDefault();
            Check("渡す: POST /notify", got != null && got.Method == "POST" && got.Path == "/notify");
            Check("渡す: 合言葉と版を付ける", got != null && got.Token == Key && got.Version == "1");
            Check("渡す: 中身は JSON と名乗る", got != null && got.Type != null && got.Type.StartsWith("application/json"));
            Check("渡す: 中身は 1 行", got != null && !got.Body.Contains("\n"));
            if (got != null)
            {
                using (var parsed = JsonDocument.Parse(got.Body))
                {
                    var root = parsed.RootElement;
                    Check("渡す: 種類・題・本文が届く", root.GetProperty("kind").GetString() == "mattermost" && root.GetProperty("title").GetString() == "題\n2 行目"
                        && root.GetProperty("text").GetString() == "本文 \"x\" 😀" && root.GetProperty("id").GetString().Length >= 16);
                }
            }

            var before = fake.Requests.Count;
            Check("渡す: 合言葉が違えば渡せなかった", !MacNotice.Send(WriteLink("badkey", fake.Port, "ffffffffffffffffffff", "127.0.0.1"), "mail", "題", "本文"));
            Check("渡す: 断られたら、同じ受け口のほかのアドレスへ送り直さない", fake.Requests.Count == before + 1
                && !MacNotice.Send(WriteLink("badkey2", fake.Port, "ffffffffffffffffffff", "127.0.0.1\t127.0.0.1"), "mail", "題", "本文") && fake.Requests.Count == before + 2);

            before = fake.Requests.Count;
            Check("渡す: link.txt が古い形なら、つなぎにも行かない", !MacNotice.Send(WriteLink("old", fake.Port, Key, "127.0.0.1", "zero-reach-notify 1"), "mail", "題", "本文") && fake.Requests.Count == before);
            Check("渡す: link.txt が無ければ渡せなかった", !MacNotice.Send(Path.Combine(_folder, "missing"), "mail", "題", "本文") && fake.Requests.Count == before);
            Check("渡す: アドレスが IPv4 でなければ、つなぎに行かない", !MacNotice.Send(WriteLink("host", fake.Port, Key, "localhost\t::1"), "mail", "題", "本文") && fake.Requests.Count == before);

            // 1 つ目のアドレスは誰も待ち受けていない（VM を起動した直後など）: 次のアドレスへ
            Check("渡す: つなげないアドレスは飛ばして、次で渡す", MacNotice.Send(WriteLink("second", fake.Port, Key, "127.0.0.2\t127.0.0.1"), "schedule", "題", "本文") || !Loopback2());
        }

        Check("渡す: 誰も待ち受けていなければ渡せなかった", !MacNotice.Send(WriteLink("dead", FreePort(), Key, "127.0.0.1"), "mail", "題", "本文"));

        using (var fake = new Fake(got => Tuple.Create(200, "ng")))
            Check("渡す: 200 でも中身が ok でなければ渡せなかった", !MacNotice.Send(WriteLink("ng", fake.Port, Key, "127.0.0.1"), "mail", "題", "本文"));
        using (var fake = new Fake(got => Tuple.Create(200, "ok\n")))
            Check("渡す: ok のあとの改行は構わない", MacNotice.Send(WriteLink("oknl", fake.Port, Key, "127.0.0.1"), "mail", "題", "本文"));
        using (var fake = new Fake(got => Tuple.Create(204, "")))
            Check("渡す: 200 でない成功の番号は渡せなかった", !MacNotice.Send(WriteLink("204", fake.Port, Key, "127.0.0.1"), "mail", "題", "本文"));
        using (var fake = new Fake(got => Tuple.Create(500, "ok")))
            Check("渡す: 500 は渡せなかった", !MacNotice.Send(WriteLink("500", fake.Port, Key, "127.0.0.1"), "mail", "題", "本文"));
        using (var other = new Fake(Real))
        using (var fake = new Fake(got => Tuple.Create(302, "")))
        {
            // 302 の行き先は HttpListener では頭に足す
            Check("渡す: ほかへ送り直せと言われても従わない", !MacNotice.Send(WriteLink("302", fake.Port, Key, "127.0.0.1"), "mail", "題", "本文") && other.Requests.Count == 0);
        }
    }

    /// <summary>127.0.0.2 がこの機械で使えるか（Mac では使えない。使えなければ、その試験は見ない）。</summary>
    private static bool Loopback2()
    {
        try
        {
            var probe = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Order()
    {
        using (var fake = new Fake(Real))
        {
            var folder = WriteLink("order", fake.Port, Key, "127.0.0.1");
            var dead = WriteLink("order-dead", FreePort(), Key, "127.0.0.1");
            var failed = new List<string>();
            var done = new ManualResetEventSlim();
            for (var index = 0; index < 5; index++)
            {
                var name = "n" + index;
                MacNotice.Post(index == 2 ? dead : folder, "mail", name, "本文", null, delegate { lock (failed) failed.Add(name); });
            }
            MacNotice.Post(dead, "mail", "last", "本文", null, delegate { done.Set(); });
            Check("順番: 済むまで待てる", done.Wait(TimeSpan.FromSeconds(30)));
            var titles = fake.Requests.Select(each =>
            {
                using (var parsed = JsonDocument.Parse(each.Body)) return parsed.RootElement.GetProperty("title").GetString();
            }).ToList();
            Check("順番: 頼んだ順に届く", titles.SequenceEqual(new[] { "n0", "n1", "n3", "n4" }));
            Check("順番: 渡せなかった分だけ、呼ぶ側に返る", failed.SequenceEqual(new[] { "n2" }));
        }
    }
}
