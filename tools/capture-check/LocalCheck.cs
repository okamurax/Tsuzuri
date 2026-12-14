using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Tsuzuri.Capture;

// Tsuzuri の中で撮る見張り（2026-12-10）の確かめ。本体の Capture/FrameDiff.cs（比べ方）と LocalWatch.cs（見張りの流れ・ファイル）をそのまま使い、
// 撮る相手は決まった絵を返す偽物、書くのは大きさだけを書く偽物にする（Windows の画面には頼らない）。
internal static class LocalCheck
{
    /// <summary>決まった絵を順に返す相手（最後の絵を返し続ける）。null の絵は「撮れなかった」。</summary>
    private sealed class FakeSource : IFrameSource
    {
        private readonly object _gate = new object();
        private RawFrame _now;
        public bool Alive = true;
        public int Shots;
        /// <summary>撮っている最中に起きること（撮るのを待つ間に、利用者が「停止」を押した、など）。</summary>
        public Action WhileShooting;

        public FakeSource(RawFrame first)
        {
            _now = first;
        }

        public void Show(RawFrame frame)
        {
            lock (_gate) _now = frame;
        }

        public bool Exists()
        {
            return Alive;
        }

        public string Problem
        {
            get { return null; }
        }

        public bool Refused
        {
            get { return false; }
        }

        public RawFrame Shoot()
        {
            var during = WhileShooting;
            if (during != null) during();
            lock (_gate)
            {
                Shots++;
                return Alive ? _now : null;
            }
        }
    }

    private static bool FakeSave(RawFrame frame, ShotPiece area, string path)
    {
        File.WriteAllText(path, area == null ? frame.Width + "x" + frame.Height : area.X + "," + area.Y + "," + area.Width + "," + area.Height);
        return true;
    }

    private static RawFrame Blank(int width, int height, byte value = 0)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index++) pixels[index] = value;
        return new RawFrame(width, height, pixels);
    }

    /// <summary>絵の写しに、四角を塗る。</summary>
    private static RawFrame Paint(RawFrame frame, int x, int y, int width, int height, byte value = 255)
    {
        var pixels = (byte[])frame.Pixels.Clone();
        for (var row = y; row < y + height; row++)
            for (var column = x; column < x + width; column++)
                for (var channel = 0; channel < 3; channel++) pixels[(row * frame.Width + column) * 4 + channel] = value;
        return new RawFrame(frame.Width, frame.Height, pixels);
    }

    private static string Text(ShotPiece piece)
    {
        return piece == null ? "null" : piece.X + "," + piece.Y + "," + piece.Width + "," + piece.Height;
    }

    private static string Text(List<ShotPiece> pieces)
    {
        return string.Join(" ", pieces.Select(Text));
    }

    /// <summary>済むまで待つ（待ちきれなければ最後の様子）。</summary>
    private static WatchState WaitDone(LocalWatch watch, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        WatchState state;
        while (!(state = watch.Read()).Done && DateTime.UtcNow < until) Thread.Sleep(50);
        return state;
    }

    public static void Run(string work, Action<string, bool, string> expect)
    {
        // ---- 大きさ
        int fitWidth, fitHeight;
        FrameDiff.FitSize(3000, 2000, out fitWidth, out fitHeight);
        expect("中で撮る: 長い辺を 1568 に縮める", fitWidth == 1568 && fitHeight == 1045, fitWidth + "x" + fitHeight);
        FrameDiff.FitSize(1000, 500, out fitWidth, out fitHeight);
        expect("中で撮る: 小さな絵は縮めない", fitWidth == 1000 && fitHeight == 500, fitWidth + "x" + fitHeight);

        // ---- 比べ方（Mac の受け口と同じ決まり）
        var empty = Blank(320, 240);
        expect("比べる: 同じ絵は変わっていない", FrameDiff.Changed(empty, Blank(320, 240), 1) == null && FrameDiff.ChangedPieces(empty, Blank(320, 240)).Count == 0, null);
        expect("比べる: 16 以下の色の違いは変わっていない", FrameDiff.Changed(empty, Paint(empty, 0, 0, 320, 240, 16), 1) == null, null);
        var dot = Paint(empty, 40, 50, 1, 1);
        expect("比べる: 1 マスだけは、見張りでは拾わない", FrameDiff.Changed(empty, dot, 3) == null, null);
        // マス (2,3) → 余白 16 を付けて 16,32 から 48×48
        expect("比べる: 小さな変化も拾うなら 1 マスでも", Text(FrameDiff.Changed(empty, dot, 1)) == "16,32,48,48", Text(FrameDiff.Changed(empty, dot, 1)));
        expect("比べる: 大きさが違えば全体", Text(FrameDiff.Changed(empty, Blank(300, 240), 3)) == "0,0,300,240", null);
        var corner = Paint(empty, 300, 220, 20, 20);
        expect("比べる: 端では余白を絵に収める", Text(FrameDiff.Changed(empty, corner, 1)) == "272,192,48,48", Text(FrameDiff.Changed(empty, corner, 1)));

        // 固まりに分ける
        var big = Blank(1200, 800);
        var two = Paint(Paint(big, 0, 0, 48, 48), 1104, 704, 48, 48);
        var pieces = FrameDiff.ChangedPieces(big, two);
        expect("分ける: 離れた 2 か所は 2 つ", pieces.Count == 2 && Text(pieces[0]) == "0,0,64,64" && Text(pieces[1]) == "1088,688,80,80", Text(pieces));
        var near = Paint(Paint(big, 0, 0, 16, 16), 32, 0, 16, 16);   // マス 0 と 2（2 マスより離れていない）
        expect("分ける: 近い所は 1 つ", FrameDiff.ChangedPieces(big, near).Count == 1, Text(FrameDiff.ChangedPieces(big, near)));
        var cheap = Paint(Paint(big, 0, 0, 16, 16), 0, 96, 16, 16);   // 縦に 6 マス離れた 2 つ: まとめて増えるのは 4 マス（400 より小さい）
        expect("分ける: まとめたほうが軽ければ 1 つ", FrameDiff.ChangedPieces(big, cheap).Count == 1, Text(FrameDiff.ChangedPieces(big, cheap)));
        var many = big;
        for (var row = 0; row < 16; row++)
            for (var column = 0; column < 25; column++) many = Paint(many, column * 48, row * 48, 2, 2);   // 3 マスずつ離れた 400 個
        expect("分ける: 固まりが 300 より多ければ全体", Text(FrameDiff.ChangedPieces(big, many)) == "0,0,1200,800", Text(FrameDiff.ChangedPieces(big, many)).Length.ToString());

        // ---- 見張り
        var root = Path.Combine(work, "local");
        Directory.CreateDirectory(root);
        LocalWatch watch;
        string problem;
        var allowed = true;
        Func<bool> allow = () => allowed;

        var source = new FakeSource(big);
        var ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 1000, 0, 40, false, out watch, out problem);
        var state = ok ? WaitDone(watch, 2) : null;
        expect("中で撮る: 1 枚だけは、その場で済む", ok && state.Done && state.Reason == "time" && state.Frames.Count == 1 && state.Frames[0].FullWidth == 1200, problem ?? (state == null ? null : state.Reason));
        expect("中で撮る: 初めの絵を書く", ok && File.ReadAllText(Path.Combine(watch.Directory, "frame-1.png")) == "1200x800", null);
        expect("中で撮る: state.txt と log.txt も書く", ok && WatchState.Parse(File.ReadAllText(Path.Combine(watch.Directory, "state.txt")), File.ReadAllText(Path.Combine(watch.Directory, "log.txt"))) != null, null);
        expect("中で撮る: フォルダは watch-番号", ok && Path.GetFileName(watch.Directory) == "watch-" + watch.Token, null);

        // 動きを追う: 2 か所が変わる → 分けた絵、1 か所 → part、大きさが変わる → 全体だけ
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out watch, out problem);
        Thread.Sleep(350);
        source.Show(two);
        Thread.Sleep(450);
        source.Show(Paint(two, 608, 400, 32, 32));
        Thread.Sleep(450);
        source.Show(Blank(1000, 800));
        Thread.Sleep(450);
        state = watch.Read();
        var frames = state.Frames;
        expect("見張る: 続いている", ok && !state.Done && state.Samples >= 5, state.Samples.ToString());
        expect("見張る: 変わったときだけコマを残す", frames.Count == 4, string.Join(" ", frames.Select(frame => frame.Number + ":" + frame.Width + "x" + frame.Height)));
        if (frames.Count == 4)
        {
            expect("見張る: 2 か所は分けた絵", frames[1].HasPart && frames[1].Pieces.Count == 2 && File.Exists(Path.Combine(watch.Directory, "frame-2.p1.png")) && File.Exists(Path.Combine(watch.Directory, "frame-2.p2.png")), null);
            expect("見張る: 1 か所は part", frames[2].HasPart && frames[2].Pieces.Count == 0 && File.ReadAllText(Path.Combine(watch.Directory, "frame-3.part.png")) == "592,384,64,64", Text(new ShotPiece { X = frames[2].X, Y = frames[2].Y, Width = frames[2].Width, Height = frames[2].Height }));
            expect("見張る: 大きさが変われば全体だけ", !frames[3].HasPart && frames[3].FullWidth == 1000 && !File.Exists(Path.Combine(watch.Directory, "frame-4.part.png")), null);
            expect("見張る: 記録の文になる", state.Describe("「Fake」", 30, 200).Contains("2 か所が変わった"), null);
            var timed = state.Describe("「Fake」", 30, 200, watch.StartedUtc);
            expect("見張る: 始めた時刻と、コマごとの時刻（ミリ秒まで）を書く", timed.Contains("始めた時刻: " + WatchState.Clock(watch.StartedUtc, 0)) && timed.Contains("（" + WatchState.Clock(watch.StartedUtc, frames[1].Ms) + "）")
                && WatchState.Clock(new DateTime(2026, 12, 14, 9, 5, 7, 42)) == "09:05:07.042", timed);
            expect("見張る: 時刻を渡さなければ、今までどおり", !state.Describe("「Fake」", 30, 200).Contains("始めた時刻"), null);
        }
        // 止める: その場で済む
        var before = source.Shots;
        watch.Stop();
        state = watch.Read();
        Thread.Sleep(500);
        expect("見張る: 止めるとその場で済む", state.Done && state.Reason == "stopped", state.Reason);
        expect("見張る: 止めたら撮らない", source.Shots <= before + 1, before + " → " + source.Shots);

        // 許しが切れたら止まる
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out watch, out problem);
        allowed = false;
        state = ok ? WaitDone(watch, 3) : null;
        expect("見張る: 許しが切れたら止まる", ok && state.Done && state.Reason == "disallowed", state == null ? problem : state.Reason);
        expect("見張る: 許していなければ始めない", !LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out watch, out problem) && problem.Contains("許していない"), problem);
        allowed = true;

        // 初めの 1 枚を撮るのを待つ間に許しが切れたら、撮れた絵は書かずに断る（2026-12-14 のレビュー）
        source = new FakeSource(big);
        source.WhileShooting = () => allowed = false;
        var already = Directory.GetDirectories(root).Length;
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out watch, out problem);
        expect("見張る: 初めの 1 枚を撮る間に許しが切れたら、始めない", !ok && problem != null && problem.Contains("許していない"), ok ? "始まった" : problem);
        expect("見張る: 初めの 1 枚を撮る間に許しが切れたら、絵を書かない", Directory.GetDirectories(root).Length == already, already + " → " + Directory.GetDirectories(root).Length);
        if (ok) watch.Stop();
        allowed = true;

        // 見張りの途中で、撮るのを待つ間に許しが切れたら、その絵はコマにしない
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out watch, out problem);
        Thread.Sleep(300);
        source.Show(two);
        source.WhileShooting = () => allowed = false;
        state = ok ? WaitDone(watch, 3) : null;
        expect("見張る: 撮る間に許しが切れたら disallowed で止まる", ok && state.Done && state.Reason == "disallowed", state == null ? problem : state.Reason);
        expect("見張る: 撮る間に許しが切れたら、その絵はコマにしない", ok && state.Frames.Count == 1 && !File.Exists(Path.Combine(watch.Directory, "frame-2.png")) && !File.Exists(Path.Combine(watch.Directory, "frame-2.part.png")), state == null ? problem : state.Frames.Count.ToString());
        allowed = true;

        // ---- 範囲を指す・変わったら済む・落ち着いたら済む・間引かない（2026-12-14）
        // 範囲: 比べるのも絵も、その範囲だけ。外の変化は拾わない
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, new WatchOptions { Area = new PixelRect(96, 96, 208, 112) }, out watch, out problem);
        expect("範囲: 初めの絵は範囲だけ", ok && File.ReadAllText(Path.Combine(watch.Directory, "frame-1.png")) == "208x112" && watch.Region.X == 96 && watch.FullWidth == 1200, problem);
        source.Show(Paint(big, 800, 600, 64, 64));
        Thread.Sleep(700);
        state = watch.Read();
        expect("範囲: 外の変化は拾わない", !state.Done && state.Frames.Count == 1 && state.Samples >= 3, state.Frames.Count + " 枚 " + state.Samples + " 回");
        source.Show(Paint(big, 128, 128, 32, 32));
        Thread.Sleep(700);
        state = watch.Read();
        expect("範囲: 中の変化はコマになる（場所は範囲の左上から）", state.Frames.Count == 2 && state.Frames[1].FullWidth == 208 && state.Frames[1].X < 48, state.Frames.Count == 2 ? state.Frames[1].X + "," + state.Frames[1].Y : state.Frames.Count + " 枚");
        expect("範囲: 記録の文は「見張った範囲」と書く", state.Describe("「Fake」", 30, 200, watch.StartedUtc, "見張った範囲: …", true).Contains("初めの画面（見張った範囲 208×112）"), null);
        // ウィンドウの大きさが変わったら、範囲がずれるので済ませる
        source.Show(Blank(1000, 800));
        state = WaitDone(watch, 3);
        expect("範囲: 大きさが変わったら resized で済む", state.Done && state.Reason == "resized" && state.Frames.Count == 2, state.Reason);
        expect("範囲: 絵の外なら始めない", !LocalWatch.Start(root, new FakeSource(big), FakeSave, allow, "Fake", 200, 30, 40, false, new WatchOptions { Area = new PixelRect(5000, 5000, 10, 10) }, out watch, out problem) && problem.Contains("範囲が絵の外"), problem);
        // 絵からはみ出た範囲は、絵の中に収める
        ok = LocalWatch.Start(root, new FakeSource(big), FakeSave, allow, "Fake", 200, 30, 40, false, new WatchOptions { Area = new PixelRect(1100, 700, 500, 500) }, out watch, out problem);
        expect("範囲: はみ出た所は切る", ok && watch.Region.Width == 100 && watch.Region.Height == 100, problem);
        if (ok) watch.Stop();
        // 切り出し
        var cropped = LocalWatch.Crop(Paint(big, 100, 100, 10, 10), new PixelRect(100, 100, 20, 20));
        expect("範囲: 切り出した絵の画素", cropped.Width == 20 && cropped.Pixels[0] == 255 && cropped.Pixels[(10 * 20 + 10) * 4] == 0 && cropped.Pixels[(9 * 20 + 9) * 4] == 255, null);

        // 変わったら済む
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, new WatchOptions { Until = "change" }, out watch, out problem);
        Thread.Sleep(500);
        expect("変わったら済む: 変わるまでは続く", ok && !watch.Read().Done, null);
        source.Show(two);
        state = ok ? WaitDone(watch, 3) : null;
        expect("変わったら済む: 変わったコマを残して changed で済む", ok && state.Done && state.Reason == "changed" && state.Frames.Count == 2 && state.Ms < 5000, state == null ? problem : state.Reason + " " + state.Frames.Count);

        // 落ち着いたら済む: 変わっている間は続き、変わらないまま 1 秒たてば済む
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, new WatchOptions { Until = "settle" }, out watch, out problem);
        for (var turn = 0; turn < 6 && ok; turn++)
        {
            source.Show(Paint(big, 100 + turn * 64, 100, 32, 32));
            Thread.Sleep(300);
        }
        var moving = ok ? watch.Read() : null;
        expect("落ち着いたら済む: 変わっている間は続く", ok && !moving.Done && moving.Frames.Count >= 4, moving == null ? problem : moving.Reason + " " + moving.Frames.Count);
        state = ok ? WaitDone(watch, 4) : null;
        var lastChange = state == null || state.Frames.Count == 0 ? 0 : state.Frames[state.Frames.Count - 1].Ms;
        expect("落ち着いたら済む: settled で済む（最後の変化から 1 秒より後）", ok && state.Done && state.Reason == "settled" && state.Ms - lastChange >= 1000 && state.Ms - lastChange < 2500, state == null ? problem : state.Reason + " " + (state.Ms - lastChange));
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, new WatchOptions { Until = "settle" }, out watch, out problem);
        state = ok ? WaitDone(watch, 4) : null;
        expect("落ち着いたら済む: 一度も変わらなくても済む", ok && state.Done && state.Reason == "settled" && state.Frames.Count == 1, state == null ? problem : state.Reason);
        expect("落ち着いたとする長さは、間隔 2 つ分より短くしない", watch.SettleMs == 1000, watch.SettleMs.ToString());

        // 間引かない: 変わっていないコマも残す
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 2, 200, false, new WatchOptions { KeepAll = true }, out watch, out problem);
        Thread.Sleep(500);
        source.Show(two);
        state = ok ? WaitDone(watch, 5) : null;
        expect("間引かない: 撮れたコマを全部残す", ok && state.Done && state.Reason == "time" && state.Frames.Count == state.Samples && state.Frames.Count >= 6, state == null ? problem : state.Frames.Count + " 枚 " + state.Samples + " 回");
        if (ok && state.Frames.Count >= 6)
        {
            var told = state.Describe("「Fake」", 2, 200, watch.StartedUtc, null, false, true);
            expect("間引かない: 変わっていないコマと、変わったコマを書き分ける", told.Contains("1 つ前のコマと同じ（変わっていない）") && told.Contains("2 か所が変わった") && told.Contains("間引かずに"), told);
            expect("間引かない: 変わっていないコマが続く所は 1 行にまとめる", told.Contains("どれも 1 つ前のコマと同じ（変わっていない。") && told.Split('\n').Length < state.Frames.Count + 4, told);
            expect("間引かない: 変わっていないコマの絵もある", File.Exists(Path.Combine(watch.Directory, "frame-2.png")) && state.Frames.Count(frame => frame.Width > 0 && frame.Number > 1) == 1, null);
        }
        // 間引かない + 変わったら済む
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 200, false, new WatchOptions { KeepAll = true, Until = "change" }, out watch, out problem);
        Thread.Sleep(500);
        source.Show(two);
        state = ok ? WaitDone(watch, 3) : null;
        expect("間引かない + 変わったら済む: 変わる前のコマも残っている", ok && state.Reason == "changed" && state.Frames.Count >= 3 && state.Frames[state.Frames.Count - 1].Width > 0, state == null ? problem : state.Reason + " " + state.Frames.Count);
        expect("済んだわけの言葉", WatchState.ReasonText("changed").Contains("変わった") && WatchState.ReasonText("settled").Contains("落ち着いた") && WatchState.ReasonText("resized").Contains("範囲がずれた"), null);

        // 絵を書けなかったコマは、記録に載せない（2026-12-14 のレビュー: 書けなくても -Until change が changed で済み、無い絵を案内していた）
        var writes = 0;
        FrameSaver flaky = (frame, area, path) => ++writes == 1 && FakeSave(frame, area, path);
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, flaky, allow, "Fake", 200, 30, 40, false, new WatchOptions { Until = "change" }, out watch, out problem);
        source.Show(two);
        state = ok ? WaitDone(watch, 4) : null;
        expect("書けない: 変わっても、絵を書けなければ changed にしない（続けて 3 回で unsaved）", ok && state.Done && state.Reason == "unsaved" && state.Frames.Count == 1 && !File.Exists(Path.Combine(watch.Directory, "frame-2.png")), state == null ? problem : state.Reason + " " + state.Frames.Count);
        // 1 度書けなくても、次に書ければコマになる
        writes = 0;
        FrameSaver once = (frame, area, path) => ++writes != 2 && FakeSave(frame, area, path);
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, once, allow, "Fake", 200, 30, 40, false, new WatchOptions { Until = "change" }, out watch, out problem);
        source.Show(two);
        state = ok ? WaitDone(watch, 4) : null;
        expect("書けない: 次に書ければ、そのときコマにして changed", ok && state.Done && state.Reason == "changed" && state.Frames.Count == 2 && File.Exists(Path.Combine(watch.Directory, "frame-2.png")), state == null ? problem : state.Reason + " " + state.Frames.Count);
        expect("済んだわけの言葉（書けなかった）", WatchState.ReasonText("unsaved").Contains("書けなかった"), null);

        // 範囲: 縮めた絵が同じ大きさでも、縮める前のウィンドウの大きさが変わったら resized（1920×1080 と 2560×1440 は、縮めるとどちらも 1568×882）
        var scaled = Blank(1200, 800);
        scaled.SourceWidth = 1920;
        scaled.SourceHeight = 1280;
        source = new FakeSource(scaled);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, new WatchOptions { Area = new PixelRect(96, 96, 208, 112) }, out watch, out problem);
        Thread.Sleep(500);
        expect("範囲: 同じ大きさなら続く", ok && !watch.Read().Done, null);
        var grown = Blank(1200, 800);
        grown.SourceWidth = 2560;
        grown.SourceHeight = 1707;
        source.Show(grown);
        state = ok ? WaitDone(watch, 3) : null;
        expect("範囲: 縮める前の大きさが変わったら resized", ok && state.Done && state.Reason == "resized", state == null ? problem : state.Reason);

        // 掃除: 合計が上限を超えたら、古い見張りのフォルダから消す（10 分より新しいものは消さない。3 日より古いものは消す）
        var swept = Path.Combine(work, "sweep");
        Directory.CreateDirectory(swept);
        Func<string, int, DateTime, string> folderOf = (name, bytes, time) =>
        {
            var made = Path.Combine(swept, name);
            Directory.CreateDirectory(made);
            File.WriteAllBytes(Path.Combine(made, "frame-1.png"), new byte[bytes]);
            Directory.SetLastWriteTime(made, time);
            return made;
        };
        var ancient = folderOf("watch-ancient", 10, DateTime.Now.AddDays(-4));
        var oldest = folderOf("watch-oldest", 10, DateTime.Now.AddDays(-2));
        var older = folderOf("watch-older", 600, DateTime.Now.AddHours(-5));
        var newer = folderOf("watch-newer", 600, DateTime.Now.AddHours(-1));
        var fresh = folderOf("watch-fresh", 5000, DateTime.Now.AddMinutes(-1));
        var other = folderOf("other", 5000, DateTime.Now.AddHours(-5));
        MacCapture.Sweep(swept, 6000);
        expect("掃除: 3 日より古い見張りは消す", !Directory.Exists(ancient), null);
        expect("掃除: 合計が上限を超えたら、古い見張りから消す", !Directory.Exists(older) && Directory.Exists(newer), Directory.Exists(older) + " " + Directory.Exists(newer));
        expect("掃除: 上限を超えた所より古い見張りは、小さくても消す（古いものが残らない）", !Directory.Exists(oldest), null);
        expect("掃除: 10 分より新しい見張りと、見張りでないフォルダは消さない", Directory.Exists(fresh) && Directory.Exists(other), null);
        // 会話がまだ読める見張り（keep）は、古くても大きくても消さない
        var held = folderOf("watch-held", 9000, DateTime.Now.AddDays(-5));
        MacCapture.Sweep(swept, 6000, new[] { held });
        expect("掃除: 会話がまだ読める見張りは消さない", Directory.Exists(held), null);
        Directory.Delete(held, true);
        // 記録の行が多すぎるときは、初めと終わりだけ
        var longState = new WatchState { Done = true, Reason = "frames", Ms = 500000, Samples = 500 };
        for (var number = 1; number <= 500; number++) longState.Frames.Add(new WatchFrame { Number = number, Ms = number * 1000, X = 0, Y = 0, Width = 100, Height = 100, FullWidth = 1200, FullHeight = 800, HasPart = true });
        var longText = longState.Describe("A", 500, 1000);
        expect("記録: 行が多すぎるときは間を省く", longText.Contains("間の 200 行は省いた") && longText.Contains("コマ 120 ") && !longText.Contains("コマ 121 ") && longText.Contains("コマ 321 ") && longText.Contains("コマ 500 "), longText.Length.ToString());
        MacCapture.Sweep(swept);
        expect("掃除: 上限の中なら消さない", Directory.Exists(newer) && Directory.Exists(fresh), null);

        // 相手が無くなった
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out watch, out problem);
        source.Alive = false;
        state = ok ? WaitDone(watch, 3) : null;
        expect("見張る: 相手が無くなったら gone", ok && state.Done && state.Reason == "gone", state == null ? problem : state.Reason);
        expect("中で撮る: 無い相手は「画面が見つからない」で断る", !LocalWatch.Start(root, source, FakeSave, allow, "Fake", 1000, 0, 40, false, out watch, out problem) && problem.Contains("画面が見つからない"), problem);

        // コマの上限
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 2, false, out watch, out problem);
        Thread.Sleep(300);
        source.Show(two);
        state = ok ? WaitDone(watch, 3) : null;
        expect("見張る: コマの上限で止まる", ok && state.Done && state.Reason == "frames" && state.Frames.Count == 2, state == null ? problem : state.Reason);

        // 次が始まれば、前のものは replaced
        source = new FakeSource(big);
        LocalWatch first;
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out first, out problem);
        var second = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 30, 40, false, out watch, out problem);
        state = ok ? first.Read() : null;
        expect("見張る: 次が始まれば前のものは replaced", ok && second && state.Done && state.Reason == "replaced" && !watch.Read().Done, state == null ? problem : state.Reason);
        watch.Stop();

        // 長さになれば time
        source = new FakeSource(big);
        ok = LocalWatch.Start(root, source, FakeSave, allow, "Fake", 200, 1, 40, false, out watch, out problem);
        state = ok ? WaitDone(watch, 4) : null;
        expect("見張る: 長さになれば time", ok && state.Done && state.Reason == "time" && state.Samples >= 4, state == null ? problem : state.Reason + " " + state.Samples);
    }
}
