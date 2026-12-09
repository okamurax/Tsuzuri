using System;
using System.IO;
using System.Linq;
using Tsuzuri.Capture;

// Claude が画面を見る仕組みの確かめ（2026-12-03。2026-12-10 から、見る・録画するだけ）。本物の Mac の受け口を作業用のフォルダで動かし（capture-check.sh）、本体の MacCapture で頼む。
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

        // 撮る（1 枚だけの見張り）。許しの知らせが無ければ断り、選んだ画面を許している間だけ撮る
        CaptureWindow shot;
        string token;
        Expect("許していなければ撮らない", !MacCapture.WatchStart(folder, target, 1000, 0, 1, false, timeout, out token, out shot, out problem) && problem.Contains("許していない"), problem);
        MacCapture.AllowScreen(folder, target.Id, 1, 1);
        System.Threading.Thread.Sleep(2600);   // 受け口は、起動してから最初に読んだ知らせを数えない。書き直しが見えてから
        MacCapture.AllowScreen(folder, target.Id, 2, 1);
        System.Threading.Thread.Sleep(600);
        var ok = MacCapture.WatchStart(folder, target, 1000, 0, 1, false, timeout, out token, out shot, out problem);
        var frame = ok ? Path.Combine(MacCapture.WatchFolder(folder, token), "frame-1.png") : null;
        Expect("許している画面は撮れる", ok && File.Exists(frame) && IsPng(frame), problem);
        Expect("撮った画面が同じ", shot != null && shot.Id == target.Id, shot == null ? null : shot.Label);

        // 無いアプリ
        var gone = new CaptureWindow { Id = 1, Owner = "NoSuchApp-xxxx", Title = "x" };
        Expect("無いアプリは断る", !MacCapture.WatchStart(folder, gone, 1000, 0, 1, false, timeout, out token, out shot, out problem) && problem.Contains("見つからない"), problem);
        Expect("断ったわけのファイルを残さない", !Directory.GetFiles(folder).Any(file => file.EndsWith(".error.txt")), null);

        // 選んでいない
        Expect("選んでいなければ断る", !MacCapture.WatchStart(folder, null, 1000, 0, 1, false, timeout, out token, out shot, out problem), problem);
        MacCapture.DisallowScreen(folder);

        // 見張る（偽の画面で動かした、もう 1 つの受け口。WatchCheck.cs）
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
        Expect("止まった受け口は断る", MacCapture.List(folder, timeout, out problem) == null && problem.Contains("止まっている"), problem);

        // alive.txt は新しいのに応えない（固まった）
        File.SetLastWriteTimeUtc(Path.Combine(folder, "alive.txt"), DateTime.UtcNow);
        var started = DateTime.UtcNow;
        Expect("応えなければ時間で断る", MacCapture.List(folder, TimeSpan.FromSeconds(1), out problem) == null && problem.Contains("応えなかった"), problem);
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
