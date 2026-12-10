using System;
using Tsuzuri.Capture;

// 範囲を指して撮る（2026-12-10）の、範囲の計算の確かめ。本体の Capture/ShotRegion.cs をそのまま使う（画面には頼らない）。
internal static class RegionCheck
{
    public static void Run(Action<string, bool, string> expect)
    {
        int reference;
        PixelRect area, result;
        string problem;

        // 頼みの欄の読み方
        expect("範囲: 空は全体", ShotRegion.Parse("", out reference, out area, out problem) && reference == 0 && area.IsEmpty, problem);
        expect("範囲: ref:12 は部品の番号", ShotRegion.Parse("ref:12", out reference, out area, out problem) && reference == 12 && area.IsEmpty, problem);
        expect("範囲: area は 4 つの整数", ShotRegion.Parse("area:10,20,300,40", out reference, out area, out problem) && reference == 0 && area.X == 10 && area.Y == 20 && area.Width == 300 && area.Height == 40, problem);
        foreach (var bad in new[] { "ref:0", "ref:-1", "ref:x", "ref:1.5", "area:1,2,3", "area:1,2,0,4", "area:-1,0,10,10", "area:a,b,c,d", "whole", "area:1,2,3,4,5" })
            expect("範囲: 「" + bad + "」は断る", !ShotRegion.Parse(bad, out reference, out area, out problem) && problem != null, problem);

        // 絵の中に収める
        expect("範囲: はみ出た所は切る", ShotRegion.Clamp(new PixelRect(700, 500, 300, 300), 800, 600, out result, out problem) && result.X == 700 && result.Y == 500 && result.Width == 100 && result.Height == 100, result.ToString());
        expect("範囲: 絵の外は断る", !ShotRegion.Clamp(new PixelRect(900, 10, 50, 50), 800, 600, out result, out problem), problem);
        expect("範囲: 大きな数でもあふれない", ShotRegion.Clamp(new PixelRect(10, 10, int.MaxValue, int.MaxValue), 800, 600, out result, out problem) && result.Width == 790 && result.Height == 590, result.ToString());

        // 画面の上の部品 → 絵の上（Mac の画面の倍率 2 で、ウィンドウの 2 倍の大きさの絵）
        var moved = ShotRegion.FromScreen(150, 260, 250, 290, 100, 200, 900, 800, 1600, 1200, out result, out problem);
        expect("部品: 倍率 2 の絵に移す（余白つき）", moved && result.X == 100 - ShotRegion.Margin && result.Y == 120 - ShotRegion.Margin && result.Width == 200 + 2 * ShotRegion.Margin && result.Height == 60 + 2 * ShotRegion.Margin, moved ? result.ToString() : problem);
        moved = ShotRegion.FromScreen(100, 200, 140, 220, 100, 200, 900, 800, 800, 600, out result, out problem);
        expect("部品: 左上の隅は、余白を絵の中に収める", moved && result.X == 0 && result.Y == 0 && result.Width == 40 + ShotRegion.Margin && result.Height == 20 + ShotRegion.Margin, moved ? result.ToString() : problem);
        expect("部品: 縦横の比が合わない絵には移さない", !ShotRegion.FromScreen(150, 260, 250, 290, 100, 200, 900, 800, 1600, 800, out result, out problem) && problem.Contains("比が合わない"), problem);
        expect("部品: 比の小さなずれ（縁の 1〜2 画素）は許す", ShotRegion.FromScreen(150, 260, 250, 290, 100, 200, 900, 800, 1602, 1196, out result, out problem), problem);
        expect("部品: ウィンドウの外は断る", !ShotRegion.FromScreen(1000, 260, 1100, 290, 100, 200, 900, 800, 1600, 1200, out result, out problem) && problem.Contains("外"), problem);
        expect("部品: 大きさの無い部品は断る", !ShotRegion.FromScreen(150, 260, 150, 290, 100, 200, 900, 800, 1600, 1200, out result, out problem), problem);
        // 頼んだ間隔で撮れていなければ、実際の間隔を記録に書く（0.2 秒の下限。2026-12-10）
        var slow = new WatchState { Done = true, Reason = "time", Ms = 4000, Samples = 11 };
        expect("間隔: 撮れていなければ実際の平均を書く", slow.Describe("A", 4, 200).Contains("実際は平均 0.4 秒ごと"), slow.Describe("A", 4, 200));
        var even = new WatchState { Done = true, Reason = "time", Ms = 2000, Samples = 11 };
        expect("間隔: 撮れていれば書かない", !even.Describe("A", 2, 200).Contains("実際は平均"), null);
        expect("部品: 枠の大きさが無ければ断る", !ShotRegion.FromScreen(150, 260, 250, 290, 100, 200, 100, 800, 1600, 1200, out result, out problem), problem);
    }
}
