using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Tsuzuri.Capture;

// Mac の受け口で撮って、Tsuzuri の中で見張る確かめ（2026-12-09。2026-12-10 から、受け口は撮って送るだけ）。受け口を TSUZURI_CAPTURE_FAKE で動かし、
// ここで書いた絵（screen.png）を画面として撮らせる。本体の MacLink・MacWindowSource・LocalWatch・ScreenWatch をそのまま使う。
internal static class WatchCheck
{
    private static string _fake;

    /// <summary>コマの絵の代わりに、大きさ（か切り出した所）だけを書く。</summary>
    private static bool Save(RawFrame frame, ShotPiece area, string path)
    {
        File.WriteAllText(path, area == null ? frame.Width + "x" + frame.Height : area.Width + "x" + area.Height);
        return true;
    }

    private static WatchState WaitDone(LocalWatch watch, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        WatchState state;
        while (!(state = watch.Read()).Done && DateTime.UtcNow < until) Thread.Sleep(50);
        return state;
    }

    /// <param name="folder">偽の画面で動いている受け口のフォルダ。</param>
    /// <param name="fake">受け口が画面として読むフォルダ（screen.png を置く）。</param>
    /// <param name="restart">受け口を止めて起動し直す（新しいプロセスの番号を返す）。</param>
    public static void Run(string folder, string fake, string work, Func<int> restart, Action<string, bool, string> expect)
    {
        _fake = fake;
        string problem, kind;
        var link = new MacLink(() => folder);

        // ---- 撮る
        Paint(800, 600, new[] { 10, 10, 30, 30 });
        var list = link.List(out problem);
        expect("偽の受け口の一覧", list != null && list.Count == 1 && list[0].Id == 1 && list[0].Label == "Fake — Screen", problem);
        var frame = link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        expect("許していなければ撮らない", frame == null && kind == "denied" && problem.Contains("許していない"), kind + " " + problem);
        expect("許しを送れる", link.Allow(1, out problem), problem);
        frame = link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        var expected = Raw(800, 600, new[] { 10, 10, 30, 30 });
        expect("許した画面は撮れて、絵はメモリのまま届く（画素が同じ）", frame != null && frame.Width == 800 && frame.Height == 600 && frame.Pixels.SequenceEqual(expected.Pixels), problem);
        frame = link.Shoot(2, FrameDiff.MaxEdge, out kind, out problem);
        expect("許したのと別の番号は撮らない", frame == null && kind == "denied", kind);
        Paint(3200, 2000);
        frame = link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        expect("大きい絵は長い辺を 1568 に縮める", frame != null && frame.Width == 1568 && frame.Height == 980, frame == null ? problem : frame.Width + "x" + frame.Height);
        var timer = Stopwatch.StartNew();
        for (var index = 0; index < 10; index++) link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        Console.WriteLine("  1568×980 を 1 枚撮って届くまで: 平均 " + timer.ElapsedMilliseconds / 10 + " ミリ秒（偽の画面。PNG を読む時間を含む）");

        // ---- 見張る（Tsuzuri の中で比べる）
        Paint(800, 600);
        LocalWatch watch;
        var allowed = true;
        var source = new MacWindowSource(link, 1);
        // 本物の Tsuzuri と同じく、見張りの間は許しを送り続ける（試験の受け口は 2 秒で切れる）
        var beat = new Timer(delegate { string unsent; link.Allow(1, out unsent); }, null, 0, 500);
        Thread.Sleep(100);
        var ok = LocalWatch.Start(Path.Combine(work, "macwatch"), source, Save, () => allowed, "Fake — Screen", 200, 30, 40, false, out watch, out problem);
        expect("Mac の画面の見張りが始まる", ok, problem);
        if (ok)
        {
            Thread.Sleep(500);
            Paint(800, 600, new[] { 700, 40, 50, 50 }, new[] { 40, 500, 50, 50 });
            Thread.Sleep(600);
            Paint(800, 600, new[] { 700, 40, 50, 50 }, new[] { 40, 500, 50, 50 }, new[] { 20, 20, 8, 8 });   // 小さな変化（1 マス）: 拾わない
            Thread.Sleep(600);
            watch.Stop();
            var state = watch.Read();
            var split = state.Find(2);
            expect("見張る: 変わったコマだけ残す（小さな変化は拾わない）", state.Frames.Count == 2 && state.Reason == "stopped", Text(state));
            expect("見張る: 離れた変化は分けた絵", split != null && split.HasPart && split.Pieces.Count == 2 && File.ReadAllText(Path.Combine(watch.Directory, split.PieceFile(0))) == split.Pieces[0].Width + "x" + split.Pieces[0].Height, Text(state));
            var told = state.Describe("Fake — Screen", 30, 200);
            expect("見張る: 記録の文", told.Contains("2 か所が変わった") && told.Contains("右上の ") && told.Contains("左下の "), told);
        }
        beat.Dispose();
        Thread.Sleep(600);

        // 許しの知らせが途切れたら（受け口の側の長さは試験では 2 秒）、受け口が断り、見張りは disallowed で済む
        link.Allow(1, out problem);
        ok = LocalWatch.Start(Path.Combine(work, "macwatch"), new MacWindowSource(link, 1), Save, () => allowed, "Fake — Screen", 500, 30, 40, false, out watch, out problem);
        var lapsed = ok ? WaitDone(watch, 6) : null;
        expect("許しの知らせが途切れたら、受け口が断り、見張りも止まる", lapsed != null && lapsed.Done && lapsed.Reason == "disallowed", lapsed == null ? problem : Text(lapsed));

        // 画面が無くなった
        link.Allow(1, out problem);
        ok = LocalWatch.Start(Path.Combine(work, "macwatch"), new MacWindowSource(link, 1), Save, () => allowed, "Fake — Screen", 200, 30, 40, false, out watch, out problem);
        File.Delete(Path.Combine(_fake, "screen.png"));
        var gone = ok ? WaitDone(watch, 3) : null;
        expect("画面が無くなったら gone", gone != null && gone.Done && gone.Reason == "gone", gone == null ? problem : Text(gone));
        link.Allow(1, out problem);
        ok = LocalWatch.Start(Path.Combine(work, "macwatch"), new MacWindowSource(link, 1), Save, () => allowed, "Fake — Screen", 200, 0, 40, false, out watch, out problem);
        expect("無い画面は「画面が見つからない」で断る（Tsuzuri が許しを切る）", !ok && problem.Contains("画面が見つからない"), problem);

        // つながりが切れたら、受け口はそのつながりの許しを切る
        Paint(800, 600);
        var other = new MacLink(() => folder);
        other.Allow(1, out problem);
        other.Dispose();
        var fresh = new MacLink(() => folder);
        frame = fresh.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        expect("ほかのつながりの許しでは撮らない・切れたつながりの許しは消える", frame == null && kind == "denied", kind);
        fresh.Dispose();

        // 受け口が起動し直した（合言葉が替わる）: つなぎ直して、許しを送り直す
        link.Allow(1, out problem);
        restart();
        frame = link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        expect("受け口が起動し直しても、つなぎ直して撮れる（許しも送り直す）", frame != null && frame.Width == 800, kind + " " + problem);
        link.Disallow();
        frame = link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        expect("許しを切ったら、断る", frame == null && kind == "denied", kind);

        // いくつかの画面を同時に許す（2026-12-15。会話ごとに別の画面。偽の画面は番号 1 だけなので、もう 1 つは無い番号）
        expect("いくつかの画面をまとめて許せる", link.Allow(new long[] { 777, 1 }, out problem), problem);
        frame = link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        expect("まとめて許したうちの 1 つを撮れる", frame != null && frame.Width == 800, kind + " " + problem);
        frame = link.Shoot(777, FrameDiff.MaxEdge, out kind, out problem);
        expect("まとめて許したうちの、無い画面は「許していない」ではなく「見つからない」", frame == null && kind == "gone", kind);
        link.Allow(new long[] { 777 }, out problem);
        frame = link.Shoot(1, FrameDiff.MaxEdge, out kind, out problem);
        expect("許しの並びから外した画面は、もう撮らない", frame == null && kind == "denied", kind);
        link.Allow(new long[0], out problem);
        frame = link.Shoot(777, FrameDiff.MaxEdge, out kind, out problem);
        expect("空の並びを送ると、許しが全部切れる", frame == null && kind == "denied", kind);

        // ---- 文字だけの所
        expect("読めない様子は null", WatchState.Parse("", "") == null && WatchState.Parse("running\t\tx\t1\t1", "") == null, null);
        var where = new Func<int, int, int, int, string>((x, y, w, h) => WatchState.Where(new WatchFrame { X = x, Y = y, Width = w, Height = h, FullWidth = 900, FullHeight = 900 }));
        expect("どの辺りか", where(0, 0, 100, 100) == "左上" && where(400, 400, 100, 100) == "中央" && where(800, 400, 100, 100) == "右" && where(400, 800, 100, 100) == "下" && where(0, 0, 900, 600) == "全体", where(0, 0, 100, 100) + where(400, 400, 100, 100));
        link.Dispose();
    }

    private static string Text(WatchState state)
    {
        if (state == null) return "null";
        return (state.Done ? "done " : "running ") + state.Reason + " " + state.Ms + "ms samples=" + state.Samples + " frames=" + string.Join(" | ", state.Frames.Select(frame => frame.Number + "@" + frame.Ms + ":" + frame.X + "," + frame.Y + " " + frame.Width + "x" + frame.Height + (frame.HasPart ? " part" : "")));
    }

    /// <summary>Paint と同じ絵を、Tsuzuri の中で撮った絵の形（1 画素 4 バイト）で作る。</summary>
    private static RawFrame Raw(int width, int height, params int[][] boxes)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var dark = boxes.Any(box => x >= box[0] && x < box[0] + box[2] && y >= box[1] && y < box[1] + box[3]);
                var at = (y * width + x) * 4;
                pixels[at] = pixels[at + 1] = pixels[at + 2] = (byte)(dark ? 20 : 200);
                pixels[at + 3] = 255;
            }
        }
        return new RawFrame(width, height, pixels);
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
        WritePngFile(Path.Combine(_fake, "screen.png"), width, height, raw);
    }

    /// <summary>RGB の行（頭にフィルタの 0）を PNG で書く（書きかけを読ませないよう、名前を替えて置く）。</summary>
    public static void WritePngFile(string path, int width, int height, byte[] raw)
    {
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
