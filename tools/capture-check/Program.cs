using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Tsuzuri.Capture;

// Claude が画面を見る仕組みの確かめ（2026-12-03。2026-12-10 から、Mac の受け口は撮って送るだけ）。本物の Mac の受け口を作業用のフォルダで動かし（capture-check.sh）、
// 本体の MacLink でつないで頼む。
// 引数: 受け口のフォルダ・作業用のフォルダ・受け口のプロセスの番号（止まったときの試験で止める）・偽の画面で動かした受け口のフォルダ・その偽の画面のフォルダ・
// 偽の画面の受け口のプロセスの番号・受け口のプログラム（起動し直す試験で使う）
internal static class Program
{
    private static int _failed;

    private static int Main(string[] args)
    {
        var folder = args[0];
        var work = args[1];
        var helper = int.Parse(args[2]);
        var fakeFolder = args[3];
        var fake = args[4];
        var faker = int.Parse(args[5]);
        var program = args[6];
        string problem, kind;

        // 待ち受けの場所と合言葉
        int port;
        string key;
        System.Collections.Generic.List<string> addresses;
        Expect("link.txt を読める", MacLink.ReadLink(folder, out port, out key, out addresses, out problem) && addresses.Count > 0, problem);

        // 合言葉が違えば断る
        Expect("合言葉が違えば断る", Hello(addresses[0], port, "0123456789abcdef0123456789abcdef").StartsWith("error\tbadkey"), null);
        Expect("合言葉が合えばつながる", Hello(addresses[0], port, key) == "ok", null);

        // 一覧
        var link = new MacLink(() => folder);
        var list = link.List(out problem);
        Expect("一覧を読める", list != null && list.Count > 0, problem);
        if (list == null || list.Count == 0) return Finish();
        Expect("一覧の題に制御文字が無い", list.All(window => !(window.Title ?? "").Any(char.IsControl)), null);
        Expect("一覧に Program Manager が無い", list.All(window => window.Title != "Program Manager"), null);

        // 撮る（本物の画面。ScreenCaptureKit）: 許していなければ断り、許した画面だけを撮る
        var target = list.FirstOrDefault(window => window.Onscreen && !string.IsNullOrEmpty(window.Title)) ?? list.FirstOrDefault(window => window.Onscreen) ?? list[0];
        Console.WriteLine("  撮る画面: " + target.Label);
        var frame = link.Shoot(target.Id, FrameDiff.MaxEdge, out kind, out problem);
        Expect("許していなければ撮らない", frame == null && kind == "denied", kind + " " + problem);
        link.Allow(target.Id, out problem);
        frame = link.Shoot(target.Id, FrameDiff.MaxEdge, out kind, out problem);
        Expect("許した画面は撮れる", frame != null && Math.Max(frame.Width, frame.Height) <= FrameDiff.MaxEdge && frame.Pixels.Any(value => value != 0 && value != 255), frame == null ? kind + " " + problem : frame.Width + "x" + frame.Height);
        if (frame != null)
        {
            WritePng(frame, Path.Combine(Environment.GetEnvironmentVariable("CAPTURE_CHECK_KEEP") ?? work, "real.png"));
            var timer = Stopwatch.StartNew();
            for (var index = 0; index < 10; index++) link.Shoot(target.Id, FrameDiff.MaxEdge, out kind, out problem);
            Console.WriteLine("  " + frame.Width + "×" + frame.Height + " を 1 枚撮って届くまで: 平均 " + timer.ElapsedMilliseconds / 10 + " ミリ秒（本物の画面）");
        }
        var hidden = list.FirstOrDefault(window => !window.Onscreen);
        if (hidden != null)
        {
            link.Allow(hidden.Id, out problem);
            frame = link.Shoot(hidden.Id, FrameDiff.MaxEdge, out kind, out problem);
            Expect("画面に出ていないウィンドウは、黒い絵を渡さずに断る", frame == null && kind == "hidden", kind + " " + problem);
            link.Allow(target.Id, out problem);
        }
        var another = list.FirstOrDefault(window => window.Id != target.Id);
        if (another != null)
        {
            frame = link.Shoot(another.Id, FrameDiff.MaxEdge, out kind, out problem);
            Expect("許したのと別の画面は撮らない", frame == null && kind == "denied", kind);
        }
        link.Allow(999999999, out problem);
        frame = link.Shoot(999999999, FrameDiff.MaxEdge, out kind, out problem);
        Expect("無い画面は gone で断る", frame == null && kind == "gone" && problem.Contains("見つからない"), kind + " " + problem);
        link.Disallow();
        frame = link.Shoot(target.Id, FrameDiff.MaxEdge, out kind, out problem);
        Expect("許しを切ったら断る", frame == null && kind == "denied", kind);
        link.Dispose();

        // 見張る・つなぎ直す（偽の画面で動かした、もう 1 つの受け口。WatchCheck.cs）
        WatchCheck.Run(fakeFolder, fake, work, () => faker = Restart(faker, program, fakeFolder, fake), Expect);

        // 範囲を指して撮る（範囲の計算。RegionCheck.cs）
        RegionCheck.Run(Expect);

        // Tsuzuri の中で撮る見張り（比べ方・見張りの流れ。LocalCheck.cs）
        LocalCheck.Run(work, Expect);

        // 一覧の読み方
        var parsed = MacCapture.ParseList("12\tApp\tTitle\t100\t200\t1\nxx\tbad\n\n34\tOther\t\t1\t1\t0\n");
        Expect("一覧の読み方", parsed.Count == 2 && parsed[0].Label == "App — Title" && parsed[0].Onscreen && parsed[1].Label == "Other" && !parsed[1].Onscreen, null);

        // 受け口のフォルダが無い・link.txt が古い
        Expect("フォルダが無ければ断る", new MacLink(() => Path.Combine(work, "none")).List(out problem) == null && problem.Contains("install.sh"), problem);
        var old = Path.Combine(work, "oldbox");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "alive.txt"), "2026-12-09T00:00:00Z\nv4\n");
        File.WriteAllText(Path.Combine(old, "link.txt"), "tsuzuri-capture 0\n1\nx\n");
        Expect("古い受け口には頼まず、入れ直しを伝える", new MacLink(() => old).List(out problem) == null && problem.Contains("install.sh"), problem);

        // 受け口が止まった（link.txt は残っている）
        try { Process.GetProcessById(helper).Kill(); } catch (Exception) { }
        Thread.Sleep(300);
        var started = DateTime.UtcNow;
        Expect("止まった受け口は断る", new MacLink(() => folder).List(out problem) == null && problem.Contains("止まっている"), problem);
        Expect("止まった受け口は待たせない", DateTime.UtcNow - started < TimeSpan.FromSeconds(5), (DateTime.UtcNow - started).TotalSeconds.ToString("0.0"));
        try { Process.GetProcessById(faker).Kill(); } catch (Exception) { }

        return Finish();
    }

    /// <summary>撮った絵を見るために、PNG で書く（CAPTURE_CHECK_KEEP にフォルダを渡すと、そこに残す）。</summary>
    private static void WritePng(RawFrame frame, string path)
    {
        if (Environment.GetEnvironmentVariable("CAPTURE_CHECK_KEEP") == null) return;
        var raw = new byte[(frame.Width * 3 + 1) * frame.Height];
        for (var y = 0; y < frame.Height; y++)
            for (var x = 0; x < frame.Width; x++)
                for (var c = 0; c < 3; c++) raw[y * (frame.Width * 3 + 1) + 1 + x * 3 + c] = frame.Pixels[(y * frame.Width + x) * 4 + 2 - c];
        WatchCheck.WritePngFile(path, frame.Width, frame.Height, raw);
    }

    /// <summary>合言葉を送って、答えの 1 行を返す。</summary>
    private static string Hello(string address, int port, string key)
    {
        using (var client = new TcpClient(address, port))
        {
            var stream = client.GetStream();
            stream.ReadTimeout = 5000;
            var bytes = Encoding.UTF8.GetBytes("hello\t1\t" + key + "\n");
            stream.Write(bytes, 0, bytes.Length);
            var answer = new StringBuilder();
            int value;
            while ((value = stream.ReadByte()) >= 0 && value != '\n') answer.Append((char)value);
            return answer.ToString();
        }
    }

    /// <summary>偽の画面の受け口を止めて起動し直し、link.txt が書き直されるまで待つ。</summary>
    private static int Restart(int pid, string program, string folder, string fake)
    {
        try { Process.GetProcessById(pid).Kill(); } catch (Exception) { }
        Thread.Sleep(300);
        File.Delete(Path.Combine(folder, "link.txt"));
        var start = new ProcessStartInfo(program, "\"" + folder + "\"") { UseShellExecute = false };
        start.Environment["TSUZURI_CAPTURE_FAKE"] = fake;
        start.Environment["TSUZURI_CAPTURE_LISTEN"] = "127.0.0.1";
        start.Environment["TSUZURI_CAPTURE_PORT"] = "0";
        start.Environment["TSUZURI_CAPTURE_ALLOW_LIFE"] = "2";
        var process = Process.Start(start);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(Path.Combine(folder, "link.txt")) && DateTime.UtcNow < until) Thread.Sleep(100);
        return process.Id;
    }

    private static void Expect(string name, bool ok, string detail)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (detail != null ? "（" + detail + "）" : ""));
        if (!ok) _failed++;
    }

    private static int Finish()
    {
        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG（" + _failed + " 件）");
        return _failed == 0 ? 0 : 1;
    }
}
