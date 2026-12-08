using System;
using System.IO;
using System.Linq;
using Tsuzuri.Capture;

// 「画面を渡す」の確かめ（2026-12-03）。本物の Mac の受け口を作業用のフォルダで動かし（capture-check.sh）、本体の MacCapture で頼む。
// 引数: 受け口のフォルダ・作業用のフォルダ・受け口のプロセスの番号（止まったときの試験で止める）・偽の画面で動かした受け口のフォルダ・その偽の画面のフォルダ
internal static class Program
{
    private static int _failed;

    private static int Main(string[] args)
    {
        var folder = args[0];
        var work = args[1];
        var helper = int.Parse(args[2]);
        var timeout = TimeSpan.FromSeconds(5);
        string problem;

        // 受け口が動いている
        Expect("受け口が動いている", MacCapture.Alive(folder, out problem), problem);

        // 一覧
        var list = MacCapture.List(folder, timeout, out problem);
        Expect("一覧を読める", list != null && list.Count > 0, problem);
        if (list == null || list.Count == 0) return Finish();
        Expect("一覧の題に制御文字が無い", list.All(window => !(window.Title ?? "").Any(char.IsControl)), null);
        Expect("一覧に Program Manager が無い", list.All(window => window.Title != "Program Manager"), null);
        var target = list.FirstOrDefault(window => !string.IsNullOrEmpty(window.Title)) ?? list[0];
        Console.WriteLine("  撮る画面: " + target.Label);

        // 撮る
        CaptureWindow shot;
        var save = Path.Combine(work, "out", "screen-1.png");
        Expect("撮れる", MacCapture.Shot(folder, target, save, timeout, out shot, out problem), problem);
        Expect("PNG が置かれた", File.Exists(save) && IsPng(save), null);
        Expect("撮った画面が同じ", shot != null && shot.Id == target.Id, shot == null ? null : shot.Label);
        Expect("受け口のフォルダに結果を残さない", !Directory.GetFiles(folder).Any(file => file.Contains(".png") || file.EndsWith(".shot.txt")), string.Join(", ", Directory.GetFiles(folder).Select(Path.GetFileName)));

        // 番号が変わっていたら、アプリと題で探し直す
        var moved = new CaptureWindow { Id = 1, Owner = target.Owner, Title = target.Title };
        var save2 = Path.Combine(work, "out", "screen-2.png");
        Expect("番号が変わっても探し直して撮る", MacCapture.Shot(folder, moved, save2, timeout, out shot, out problem) && shot.Id == target.Id, problem);

        // 無いアプリ
        var gone = new CaptureWindow { Id = 1, Owner = "NoSuchApp-xxxx", Title = "x" };
        var save3 = Path.Combine(work, "out", "screen-3.png");
        Expect("無いアプリは断る", !MacCapture.Shot(folder, gone, save3, timeout, out shot, out problem) && problem.Contains("見つからない") && !File.Exists(save3), problem);
        Expect("断ったわけのファイルを残さない", !Directory.GetFiles(folder).Any(file => file.EndsWith(".error.txt")), null);

        // 選んでいない
        Expect("選んでいなければ断る", !MacCapture.Shot(folder, null, save3, timeout, out shot, out problem), problem);

        // 前に渡した絵と比べる・見張る（偽の画面で動かした、もう 1 つの受け口。WatchCheck.cs）
        WatchCheck.Run(args[3], args[4], work, Expect);

        // 一覧の読み方
        var parsed = MacCapture.ParseList("12\tApp\tTitle\t100\t200\nxx\tbad\n\n34\tOther\t\t1\t1\n");
        Expect("一覧の読み方", parsed.Count == 2 && parsed[0].Label == "App — Title" && parsed[1].Label == "Other", null);

        // 受け口のフォルダが無い
        Expect("フォルダが無ければ断る", !MacCapture.Alive(Path.Combine(work, "none"), out problem) && problem.Contains("install.sh"), problem);

        // 受け口が止まった（alive.txt が古い）
        try { System.Diagnostics.Process.GetProcessById(helper).Kill(); } catch (Exception) { }
        System.Threading.Thread.Sleep(300);
        File.SetLastWriteTimeUtc(Path.Combine(folder, "alive.txt"), DateTime.UtcNow.AddMinutes(-5));
        Expect("止まった受け口は断る", !MacCapture.Shot(folder, target, save3, timeout, out shot, out problem) && problem.Contains("止まっている"), problem);

        // alive.txt は新しいのに応えない（固まった）
        File.SetLastWriteTimeUtc(Path.Combine(folder, "alive.txt"), DateTime.UtcNow);
        var started = DateTime.UtcNow;
        Expect("応えなければ時間で断る", !MacCapture.Shot(folder, target, save3, TimeSpan.FromSeconds(1), out shot, out problem) && problem.Contains("応えなかった"), problem);
        Expect("応えないときに頼みを残さない", !Directory.GetFiles(folder).Any(file => file.EndsWith(".req")), null);

        return Finish();
    }

    private static bool IsPng(string path)
    {
        var head = new byte[8];
        using (var stream = File.OpenRead(path)) stream.Read(head, 0, 8);
        return head[0] == 0x89 && head[1] == (byte)'P' && head[2] == (byte)'N' && head[3] == (byte)'G';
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
