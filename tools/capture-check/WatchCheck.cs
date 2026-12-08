using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Tsuzuri.Capture;

// 「渡す」の比べ方と、画面の見張りの確かめ（2026-12-09）。受け口を TSUZURI_CAPTURE_FAKE で動かし、ここで書いた絵（screen.png）を画面として撮らせる。
// 本体の MacCapture・ScreenWatch をそのまま使う。
internal static class WatchCheck
{
    private static string _fake;

    /// <param name="folder">偽の画面で動いている受け口のフォルダ。</param>
    /// <param name="fake">受け口が画面として読むフォルダ（screen.png を置く）。</param>
    public static void Run(string folder, string fake, string work, Action<string, bool, string> expect)
    {
        _fake = fake;
        var timeout = TimeSpan.FromSeconds(5);
        var target = new CaptureWindow { Id = 1, Owner = "Fake", Title = "Screen" };
        string problem;
        ShotResult result;
        var save = Path.Combine(work, "out", "diff.png");

        // ---- 「渡す」: 前に渡した絵と比べる
        Paint(800, 600);
        expect("偽の受け口は見張りを知っている", MacCapture.CanWatch(folder), null);
        var ok = MacCapture.Shot(folder, target, save, "talk1", false, timeout, out result, out problem);
        expect("初めては全体", ok && result.Kind == ShotResult.Whole && result.FullWidth == 800 && result.FullHeight == 600 && Size(save) == "800x600", problem ?? Kind(result) + " " + Size(save));

        File.Delete(save);
        ok = MacCapture.Shot(folder, target, save, "talk1", false, timeout, out result, out problem);
        expect("変わっていなければ same で、絵を置かない", ok && result.Kind == ShotResult.Same && !File.Exists(save), problem ?? Kind(result));

        Paint(800, 600, new[] { 500, 400, 100, 40 });
        ok = MacCapture.Shot(folder, target, save, "talk1", false, timeout, out result, out problem);
        expect("少し変われば、変わった所だけ",
            ok && result.Kind == ShotResult.Part && result.X <= 500 && result.Y <= 400 && result.X + result.Width >= 600 && result.Y + result.Height >= 440
            && result.Width <= 180 && result.Height <= 120 && Size(save) == result.Width + "x" + result.Height && result.FullWidth == 800,
            problem ?? Kind(result) + " " + Size(save));
        expect("添える一言に場所と大きさがある", ok && result.PartNote().Contains("800×600") && result.PartNote().Contains("左から " + result.X), ok ? result.PartNote() : null);

        ok = MacCapture.Shot(folder, target, save, "talk2", false, timeout, out result, out problem);
        expect("別の会話（鍵）は、初めてなので全体", ok && result.Kind == ShotResult.Whole, problem ?? Kind(result));

        ok = MacCapture.Shot(folder, target, save, "talk1", true, timeout, out result, out problem);
        expect("whole と頼めば、同じでも全体", ok && result.Kind == ShotResult.Whole && Size(save) == "800x600", problem ?? Kind(result));

        Paint(800, 600, new[] { 0, 0, 800, 400 });
        ok = MacCapture.Shot(folder, target, save, "talk1", false, timeout, out result, out problem);
        expect("半分より広く変われば全体", ok && result.Kind == ShotResult.Whole, problem ?? Kind(result));

        Paint(640, 480, new[] { 0, 0, 800, 400 });
        ok = MacCapture.Shot(folder, target, save, "talk1", false, timeout, out result, out problem);
        expect("大きさが変われば全体", ok && result.Kind == ShotResult.Whole && result.FullWidth == 640, problem ?? Kind(result));

        MacCapture.Forget(folder, "talk1", timeout);
        ok = MacCapture.Shot(folder, target, save, "talk1", false, timeout, out result, out problem);
        expect("前の絵を捨てさせたら、同じでも全体", ok && result.Kind == ShotResult.Whole, problem ?? Kind(result));

        ok = MacCapture.Shot(folder, target, save, "../../x y", false, timeout, out result, out problem);
        expect("鍵にファイルの名前に使えない字があっても、フォルダの外に書かない", ok && !File.Exists(Path.Combine(Path.GetDirectoryName(folder), "x y.png")) && Directory.GetFiles(folder, "base-*").All(file => Path.GetFileName(file).All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')), problem);

        Paint(3200, 2000);
        CaptureWindow shot;
        ok = MacCapture.Shot(folder, target, save, timeout, out shot, out problem);
        expect("大きい絵は長い辺を 1600 に縮める（鍵なしは今までどおり全体）", ok && Size(save) == "1600x1000", problem ?? Size(save));

        // ---- 見張り
        Paint(800, 600);
        string token;
        ok = MacCapture.WatchStart(folder, target, 200, 0, 40, false, timeout, out token, out shot, out problem);
        var state = ok ? Wait(folder, token, 3) : null;
        expect("長さ 0 は、1 枚撮って済む", state != null && state.Done && state.Reason == "time" && state.Frames.Count == 1 && state.Frames[0].FullWidth == 800 && Size(Path.Combine(MacCapture.WatchFolder(folder, token), "frame-1.png")) == "800x600", problem ?? Text(state));

        ok = MacCapture.WatchStart(folder, target, 200, 3, 40, false, timeout, out token, out shot, out problem);
        expect("見張りが始まる", ok && shot != null && shot.Owner == "Fake", problem);
        Thread.Sleep(700);
        Paint(800, 600, new[] { 600, 480, 120, 60 });          // 右下
        Thread.Sleep(700);
        Paint(800, 600, new[] { 600, 480, 120, 60 }, new[] { 20, 20, 8, 8 });   // 小さな変化（1 マス）: 拾わない
        Thread.Sleep(700);
        var running = MacCapture.WatchRead(folder, token);
        expect("続いている間も読める", running != null && !running.Done && running.Frames.Count == 2, Text(running));
        state = Wait(folder, token, 6);
        var directory = MacCapture.WatchFolder(folder, token);
        expect("長さになったら済む", state != null && state.Done && state.Reason == "time" && state.Ms >= 2800 && state.Samples >= 8, Text(state));
        expect("変わったコマだけ残す（小さな変化は拾わない）", state != null && state.Frames.Count == 2, Text(state));
        var second = state != null ? state.Find(2) : null;
        expect("変わった所と時刻",
            second != null && second.HasPart && second.X <= 600 && second.X + second.Width >= 720 && second.Y <= 480 && second.Width <= 200 && second.Ms >= 500 && second.Ms <= 1500
            && Size(Path.Combine(directory, second.PartFile)) == second.Width + "x" + second.Height && Size(Path.Combine(directory, second.WholeFile)) == "800x600", Text(state));
        var told = state != null ? state.Describe("Fake — Screen", 3, 200, 12) : string.Empty;
        expect("記録の文", told.Contains("済んだ（頼んだ長さになった）") && told.Contains("コマ 1  0.0 秒  初めの画面（全体 800×600）") && told.Contains("右下の ") && told.Contains("コマ 2 のあと ") && told.Contains("あと 12 枚"), told);

        Paint(800, 600);
        ok = MacCapture.WatchStart(folder, target, 200, 30, 40, true, timeout, out token, out shot, out problem);
        Thread.Sleep(500);
        Paint(800, 600, new[] { 20, 20, 8, 8 });
        Thread.Sleep(700);
        var stopped = MacCapture.WatchStop(folder, token, timeout);
        state = Wait(folder, token, 3);
        expect("止められる", ok && stopped && state != null && state.Done && state.Reason == "stopped" && state.Ms < 5000, Text(state));
        expect("小さな変化も拾うよう頼める", state != null && state.Frames.Count == 2 && state.Frames[1].Width <= 64, Text(state));

        Paint(800, 600);
        ok = MacCapture.WatchStart(folder, target, 200, 30, 3, false, timeout, out token, out shot, out problem);
        for (var step = 1; step <= 6; step++)
        {
            Thread.Sleep(450);
            Paint(800, 600, new[] { 40 * step, 100, 120, 120 });
        }
        state = Wait(folder, token, 3);
        expect("コマの上限で止まる", ok && state != null && state.Done && state.Reason == "frames" && state.Frames.Count == 3, Text(state));

        Paint(800, 600);
        ok = MacCapture.WatchStart(folder, target, 200, 30, 40, false, timeout, out token, out shot, out problem);
        Thread.Sleep(500);
        Paint(800, 600, new[] { 0, 0, 800, 600 });
        Thread.Sleep(600);
        Paint(640, 480);
        Thread.Sleep(600);
        File.Delete(Path.Combine(_fake, "screen.png"));
        state = Wait(folder, token, 5);
        expect("画面が無くなったら止まる", ok && state != null && state.Done && state.Reason == "gone", Text(state));
        expect("全体が変わった・大きさが変わったコマは、全体だけ", state != null && state.Frames.Count == 3 && !state.Frames[1].HasPart && !state.Frames[2].HasPart && state.Frames[2].FullWidth == 640
            && !File.Exists(Path.Combine(MacCapture.WatchFolder(folder, token), "frame-2.part.png")), Text(state));
        told = state != null ? state.Describe("Fake — Screen", 30, 200, 0) : string.Empty;
        expect("記録の文（全体・大きさ）", told.Contains("全体にわたって変わった") && told.Contains("画面の大きさが変わった（640×480") && told.Contains("画面が無くなった"), told);

        ok = MacCapture.WatchStart(folder, target, 200, 30, 40, false, timeout, out token, out shot, out problem);
        expect("画面を撮れなければ、見張りを始めない", !ok && problem != null && problem.Contains("撮れなかった") && !Directory.Exists(MacCapture.WatchFolder(folder, token ?? "none")), problem);

        Paint(800, 600);
        string first;
        MacCapture.WatchStart(folder, target, 200, 30, 40, false, timeout, out first, out shot, out problem);
        ok = MacCapture.WatchStart(folder, target, 200, 30, 40, false, timeout, out token, out shot, out problem);
        state = Wait(folder, first, 3);
        var live = MacCapture.WatchRead(folder, token);
        expect("次の見張りを始めると、前のは済む", ok && state != null && state.Done && state.Reason == "replaced" && live != null && !live.Done, Text(state));
        MacCapture.WatchStop(folder, first, timeout);
        Thread.Sleep(300);
        live = MacCapture.WatchRead(folder, token);
        expect("前の見張りの番号で止めても、今のは止まらない", live != null && !live.Done, Text(live));
        MacCapture.WatchStop(folder, token, timeout);

        // 見張りは、選んだ画面そのものだけ（同じアプリのほかの画面で代わりにしない。「渡す」は今までどおり代わりを撮る）
        var other = new CaptureWindow { Id = 9, Owner = "Fake", Title = "Other" };
        ok = MacCapture.WatchStart(folder, other, 200, 0, 40, false, timeout, out token, out shot, out problem);
        expect("見張りは、題の違う同じアプリの画面を代わりに撮らない", !ok && problem != null && problem.Contains("見つからない"), problem);
        ok = MacCapture.Shot(folder, other, save, timeout, out shot, out problem);
        expect("「渡す」は、同じアプリの画面を代わりに撮る（今までどおり）", ok && shot != null && shot.Title == "Screen", problem);
        var moved = new CaptureWindow { Id = 9, Owner = "Fake", Title = "Screen" };
        ok = MacCapture.WatchStart(folder, moved, 200, 0, 40, false, timeout, out token, out shot, out problem);
        expect("見張りも、番号が変わっただけなら同じ題の画面を撮る", ok && shot != null && shot.Id == 1, problem);

        // 答えを待たずに止める頼みを置く（終えるとき）
        ok = MacCapture.WatchStart(folder, target, 200, 30, 40, false, timeout, out token, out shot, out problem);
        MacCapture.WatchStopNoWait(folder, token);
        state = Wait(folder, token, 3);
        expect("待たずに置いた頼みでも止まる", ok && state != null && state.Done && state.Reason == "stopped", Text(state));

        // ---- 文字だけの所
        var parsed = ShotResult.Parse("5\tApp\tTitle\n", target);
        expect("古い受け口の答え（形が無い）は全体", parsed.Kind == ShotResult.Whole && parsed.Window.Id == 5, Kind(parsed));
        parsed = ShotResult.Parse("5\tApp\tTitle\npart\t1\t2\t-3\t4\t5\t6\n", target);
        expect("読めない形は全体", parsed.Kind == ShotResult.Whole, Kind(parsed));
        expect("読めない様子は null", WatchState.Parse("", "") == null && WatchState.Parse("running\t\tx\t1\t1", "") == null, null);
        var where = new Func<int, int, int, int, string>((x, y, w, h) => WatchState.Where(new WatchFrame { X = x, Y = y, Width = w, Height = h, FullWidth = 900, FullHeight = 900 }));
        expect("どの辺りか", where(0, 0, 100, 100) == "左上" && where(400, 400, 100, 100) == "中央" && where(800, 400, 100, 100) == "右" && where(400, 800, 100, 100) == "下" && where(0, 0, 900, 600) == "全体", where(0, 0, 100, 100) + where(400, 400, 100, 100));
        var old = Path.Combine(work, "oldbox");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "alive.txt"), "2026-12-09T00:00:00Z\n");
        ok = MacCapture.WatchStart(old, target, 200, 3, 40, false, timeout, out token, out shot, out problem);
        expect("古い受け口には見張りを頼まず、入れ直しを伝える", !ok && problem == MacCapture.OldHelper && !Directory.GetFiles(old).Any(file => file.EndsWith(".req")), problem);
    }

    private static string Kind(ShotResult result)
    {
        return result == null ? "null" : result.Kind + " " + result.X + "," + result.Y + " " + result.Width + "x" + result.Height + " / " + result.FullWidth + "x" + result.FullHeight;
    }

    private static string Text(WatchState state)
    {
        if (state == null) return "null";
        return (state.Done ? "done " : "running ") + state.Reason + " " + state.Ms + "ms samples=" + state.Samples + " frames=" + string.Join(" | ", state.Frames.Select(frame => frame.Number + "@" + frame.Ms + ":" + frame.X + "," + frame.Y + " " + frame.Width + "x" + frame.Height + (frame.HasPart ? " part" : "")));
    }

    private static WatchState Wait(string folder, string token, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        WatchState state = null;
        while (DateTime.UtcNow < until)
        {
            state = MacCapture.WatchRead(folder, token) ?? state;
            if (state != null && state.Done) return state;
            Thread.Sleep(100);
        }
        return state;
    }

    private static string Size(string path)
    {
        if (!File.Exists(path)) return "none";
        var head = new byte[24];
        using (var stream = File.OpenRead(path)) stream.Read(head, 0, 24);
        return ((head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19]) + "x" + ((head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23]);
    }

    /// <summary>灰色の地に、黒い四角（x・y・幅・高さ）を描いた絵を screen.png に置く（書きかけを読ませないよう、名前を替えて置く）。</summary>
    private static void Paint(int width, int height, params int[][] boxes)
    {
        var raw = new byte[(width * 3 + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var row = y * (width * 3 + 1);
            for (var x = 0; x < width; x++)
            {
                var dark = boxes.Any(box => x >= box[0] && x < box[0] + box[2] && y >= box[1] && y < box[1] + box[3]);
                var value = (byte)(dark ? 20 : 200);
                raw[row + 1 + x * 3] = value;
                raw[row + 2 + x * 3] = value;
                raw[row + 3 + x * 3] = value;
            }
        }
        var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
        var header = new byte[13];
        Big(header, 0, width);
        Big(header, 4, height);
        header[8] = 8;   // 深さ
        header[9] = 2;   // RGB
        Chunk(png, "IHDR", header);
        var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, true)) zlib.Write(raw, 0, raw.Length);
        Chunk(png, "IDAT", packed.ToArray());
        Chunk(png, "IEND", new byte[0]);
        var path = Path.Combine(_fake, "screen.png");
        File.WriteAllBytes(path + ".tmp", png.ToArray());
        File.Move(path + ".tmp", path, true);
    }

    private static void Big(byte[] buffer, int at, int value)
    {
        buffer[at] = (byte)(value >> 24);
        buffer[at + 1] = (byte)(value >> 16);
        buffer[at + 2] = (byte)(value >> 8);
        buffer[at + 3] = (byte)value;
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        var length = new byte[4];
        Big(length, 0, data.Length);
        png.Write(length, 0, 4);
        var body = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        png.Write(body, 0, body.Length);
        var crc = 0xFFFFFFFFu;
        foreach (var value in body)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        var sum = new byte[4];
        Big(sum, 0, (int)(crc ^ 0xFFFFFFFFu));
        png.Write(sum, 0, 4);
    }
}
