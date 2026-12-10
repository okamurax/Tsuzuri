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
