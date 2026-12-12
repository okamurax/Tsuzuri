using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Tsuzuri.Remote;

/// <summary>
/// 画面を撮る・ファイルを受け取る・送る（Tsuzuri/Remote/MeshFiles.cs。2026-12-11）を、偽の端末で確かめる。
/// 偽の端末は、台本から場所・位置・中身を読み、端末のファイルを辞書で持って、本物の台本と同じ形（TSZ-…）で答える。本物の端末での確かめは tools/mesh-live。
/// </summary>
internal sealed class FakeDevice
{
    public readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<string> Folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "C:", "C:\\Windows\\Temp", "C:\\Data" };
    public readonly List<string> Scripts = new List<string>();
    public readonly List<bool> Cleanups = new List<bool>();
    public string Session = "1";
    public string ScreenError;
    /// <summary>何回目の頼みで失敗させるか（-1 なら失敗させない）。</summary>
    public int FailAt = -1;
    public bool FailCleanup;
    /// <summary>受け取りの途中で、ファイルの中身を替える（大きさが変わる）。</summary>
    public bool GrowWhileReading;
    public bool WrongHash;
    /// <summary>書いている途中（1 回目の足しのあと）に、ほかのものが置く所に作るファイル。</summary>
    public byte[] AppearsWhileSending;
    /// <summary>置く所を、ほかのプロセスが開いている（移せない）。</summary>
    public readonly HashSet<string> Locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    /// <summary>送り終える台本を動かした（移した）のに、答えが届かない（止めた・つながりが切れたなど）。</summary>
    public bool LoseEndAnswer;

    private static string Text(string script, int index)
    {
        return Program.Inner(script, index);
    }

    /// <summary>送る中身（$b=[Convert]::FromBase64String('…')）。</summary>
    private static byte[] Bytes(string script)
    {
        return Convert.FromBase64String(Regex.Match(script, "\\$b=\\[Convert\\]::FromBase64String\\('([A-Za-z0-9+/=]*)'\\)").Groups[1].Value);
    }

    private static string Hash(byte[] data)
    {
        using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("X2")));
    }

    public string Step(string script, bool asUser, bool cleanup, out string problem)
    {
        problem = null;
        Scripts.Add(script);
        Cleanups.Add(cleanup);
        if (FailAt >= 0 && Scripts.Count - 1 >= FailAt && !cleanup)
        {
            problem = "試験で失敗させた";
            return null;
        }
        if (cleanup && FailCleanup)
        {
            problem = "片付けも失敗させた";
            return null;
        }
        if (script.Contains("CopyFromScreen"))
        {
            if (!asUser) return "TSZ-ERR:ログインしている人のセッションで動かしていない";
            if (ScreenError != null) return "TSZ-SESSION:" + Session + "\nTSZ-ERR:" + ScreenError + "\n";
            Files[Text(script, 0)] = new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 };
            return "TSZ-SESSION:" + Session + "\nTSZ-SIZE:2560x1440\n";
        }
        if (script.StartsWith("Remove-Item -LiteralPath "))
        {
            // 画面の一時ファイル（DeleteScript）と、書きかけ（UploadCleanupScript。この操作の名前だけ）
            Files.Remove(Text(script, 0));
            return "TSZ-OK\n";
        }
        if (script.Contains("[IO.SeekOrigin]::End"))
        {
            // 足す（UploadChunkScript）。書きかけが無ければ作らずに失敗する
            var part = Text(script, 0);
            if (!Files.ContainsKey(part)) return "Exception calling \"Open\": Could not find file\n";
            Files[part] = Files[part].Concat(Bytes(script)).ToArray();
            if (AppearsWhileSending != null) { Files[Regex.Replace(part, "\\.tsuzuri-[0-9a-f]{12}\\.part$", string.Empty)] = AppearsWhileSending; AppearsWhileSending = null; }
            return "TSZ-LEN:" + Files[part].Length + "\n";
        }
        if (script.Contains("$f.Seek("))
        {
            var path = Text(script, 0);
            if (!Files.ContainsKey(path)) return Folders.Contains(path) ? "TSZ-ERR:folder\n" : "TSZ-ERR:missing\n";
            var data = Files[path];
            var offset = long.Parse(Regex.Match(script, "\\$o=\\[long\\](\\d+)").Groups[1].Value);
            var length = int.Parse(Regex.Match(script, "Min\\(\\[long\\](\\d+)").Groups[1].Value);
            var answer = "TSZ-LEN:" + data.Length + "\n" + "TSZ-DATA:" + Convert.ToBase64String(data, (int)Math.Min(offset, data.Length), (int)Math.Max(0, Math.Min(length, data.Length - offset))) + "\n";
            if (GrowWhileReading) Files[path] = data.Concat(new byte[] { 9 }).ToArray();
            return answer;
        }
        if (script.Contains("TSZ-HASH:"))
        {
            var path = Text(script, 0);
            return "TSZ-HASH:" + (WrongHash ? new string('0', 64) : Hash(Files[path])) + "\n";
        }
        if (script.Contains("[IO.FileMode]::CreateNew"))
        {
            // 送り始める（UploadBeginScript）
            var path = Text(script, 0);
            var part = Text(script, 1);
            var folder = path.Substring(0, Math.Max(0, path.LastIndexOf('\\')));
            if (!Folders.Contains(folder)) return "TSZ-ERR:nofolder\n";
            if (Folders.Contains(path)) return "TSZ-ERR:folder\n";
            if (script.Contains("if([IO.File]::Exists($p))") && Files.ContainsKey(path)) return "TSZ-ERR:exists\n";
            if (Files.ContainsKey(part)) return "TSZ-ERR:part:The file exists.\n";
            Files[part] = new byte[0];
            return "TSZ-LEN:0\n";
        }
        if (script.Contains("$h -ne '"))
        {
            // 送り終える（UploadEndScript）
            var path = Text(script, 0);
            var partName = Text(script, 1);
            var overwrite = script.Contains("[IO.File]::Replace");
            var expected = Regex.Match(script, "if\\(\\$h -ne '([0-9A-F]+)'\\)").Groups[1].Value;
            var part = Files[partName];
            if (WrongHash || Hash(part) != expected) { Files.Remove(partName); return "TSZ-ERR:hash\n"; }
            if (Locked.Contains(path) || (!overwrite && Files.ContainsKey(path)))
            {
                Files.Remove(partName);
                if (!overwrite && Files.ContainsKey(path)) return "TSZ-ERR:exists\n";
                return "TSZ-ERR:move:The process cannot access the file because it is being used by another process.\n";
            }
            Files.Remove(partName);
            Files[path] = part;
            if (LoseEndAnswer) { problem = "答えが届く前に、MeshCentral がつながりを切った"; return null; }
            return "TSZ-OK\n";
        }
        return "知らない台本";
    }
}

internal static class MeshFilesCheck
{
    private static readonly MeshDevice Device = new MeshDevice { Id = "node//f", Name = "倉庫の PC", Windows = true, Online = true };

    public static void Run(Action<string, bool, string> expect)
    {
        var folder = Path.Combine(Path.GetTempPath(), "mesh-files-check-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        try
        {
            Fields(expect);
            Screen(expect, folder);
            Download(expect, folder);
            Upload(expect);
            Races(expect);
            Names(expect);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void Fields(Action<string, bool, string> expect)
    {
        expect("台本の答え: TSZ-名前:値 を読む（CRLF も・長い値も・無ければ null）",
               MeshFiles.Field("x\r\nTSZ-LEN:12\r\nTSZ-DATA:" + new string('A', 5000) + "\r\n", "LEN") == "12" && MeshFiles.Field("TSZ-DATA:" + new string('A', 5000), "DATA").Length == 5000 &&
               MeshFiles.Field("TSZ-OK\n", "OK") == string.Empty && MeshFiles.Field("TSZ-LENGTH:1", "LEN") == null && MeshFiles.Field(null, "LEN") == null, null);
        foreach (var text in new[] { "Get-Date", "a'b\r\nc,d\t'e'\r\n\r\n", "", "'", "x\ry", "@echo off\r\nfor %%i in (a) do echo '%%i'\r\n", "日本語 'x'\r\n", "a\r\nb\nc\r\n", "a\r\n\r\nb\r", "\r\n" })
        {
            var expression = MeshClient.PowerShellString(text);
            expect("文を PowerShell の式に: 元に戻せる・ASCII の 1 行（" + text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "）",
                   Program.Inner(expression, 0) == text && expression.All(c => c >= 0x20 && c < 0x7F), expression);
        }
        expect("文を PowerShell の式に: 英数字だけなら Base64 にせず読める形（Base64 を ScriptBlock で動かす形は Defender が止めた）",
               !MeshClient.PowerShellString("Get-Date\r\n'x'").Contains("Base64") && MeshClient.PowerShellString("日本語").Contains("FromBase64String"), null);
        expect("画面を撮る台本は、どこにも Base64 を使わない（英数字の場所）", !MeshFiles.ScreenshotScript("C:\\Windows\\Temp\\tsuzuri-screen-0123456789ab.jpg").Contains("Base64"), null);
        var script = MeshFiles.DownloadScript("C:\\Data\\it's 日本語 $x `y.txt", 5, 10);
        expect("台本: 場所は Base64 の UTF-8 で埋める（' $ ` 日本語が台本を崩さない）", !script.Contains("日本語") && !script.Contains("it's") && script.Contains("FromBase64String('"), null);
    }

    private static MeshRun Op(string what)
    {
        return MeshFiles.NewOperation(Device, "tab-1", what, what);
    }

    private static void Screen(Action<string, bool, string> expect, string folder)
    {
        var device = new FakeDevice();
        var op = Op("画面を撮る");
        MeshFiles.Screenshot(op, device.Step, folder);
        var shot = Directory.Exists(folder) ? Directory.GetFiles(folder, "screen-*.jpg").FirstOrDefault() : null;
        expect("画面: 撮り（ログインしている人のセッション）、一時ファイルを受け取って JPEG を置き、場所を答える", op.Problem == null && op.Output != null && shot != null && op.Output.Contains(shot) && op.Output.Contains("2560x1440") &&
               File.ReadAllBytes(shot).SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 }), op.Output ?? op.Problem);
        expect("画面: 撮ることと中身を返すことは別の台本（1 つにすると Windows Defender が止めた）", device.Scripts[0].Contains("CopyFromScreen") && !device.Scripts[0].Contains("ToBase64String"), null);
        expect("画面: 端末の一時ファイルを片付ける（片付けとして）", device.Files.Count == 0 && device.Cleanups.Last(), string.Join(",", device.Files.Keys));

        device = new FakeDevice { Session = "0", ScreenError = "ハンドルが無効です。" };
        op = Op("画面を撮る");
        MeshFiles.Screenshot(op, device.Step, folder);
        expect("画面: ログインしている人がいなければ、そう答える", op.Problem != null && op.Problem.Contains("ログインしている人がいない"), op.Problem);
        device = new FakeDevice { ScreenError = "ロック（中）" };
        op = Op("画面を撮る");
        MeshFiles.Screenshot(op, device.Step, folder);
        expect("画面: 撮れなければ、端末のわけを外の文として（括弧を替えて）答え、片付ける", op.Problem != null && op.Problem.Contains("ロック[中]") && device.Scripts.Last().StartsWith("Remove-Item"), op.Problem);
        device = new FakeDevice { FailAt = 1 };
        op = Op("画面を撮る");
        MeshFiles.Screenshot(op, device.Step, folder);
        expect("画面: 受け取りに失敗しても、端末の一時ファイルは片付ける", op.Problem != null && device.Files.Count == 0 && device.Cleanups.Last(), op.Problem);
        device = new FakeDevice { FailAt = 0 };
        op = Op("画面を撮る");
        MeshFiles.Screenshot(op, device.Step, folder);
        expect("画面: 撮る台本の答えが無くても（止めた・停止など）、一時ファイルの片付けを送り、消せたら何も足さない", op.Problem != null && device.Scripts.Count == 2 && device.Scripts[1].StartsWith("Remove-Item") && device.Cleanups[1] && !op.Problem.Contains("残っているかもしれない"), op.Problem);
        device = new FakeDevice { FailAt = 1, FailCleanup = true };
        op = Op("画面を撮る");
        MeshFiles.Screenshot(op, device.Step, folder);
        expect("画面: 一時ファイルを消せなければ、残っているかもしれないと答える", op.Problem != null && op.Problem.Contains("tsuzuri-screen-") && op.Problem.Contains("残っているかもしれない"), op.Problem);
    }

    private static void Download(Action<string, bool, string> expect, string folder)
    {
        var data = new byte[MeshFiles.DownloadChunk * 2 + 12345];
        new Random(1).NextBytes(data);
        var device = new FakeDevice();
        device.Files["C:\\Data\\売上 2026.xlsx"] = data;
        var op = Op("ファイルを受け取る");
        MeshFiles.Download(op, device.Step, "C:\\Data\\売上 2026.xlsx", folder);
        var local = Directory.GetDirectories(folder, "download-*").SelectMany(Directory.GetFiles).FirstOrDefault();
        expect("受け取る: 何回かに分けて受け取り、同じ名前で新しいフォルダに置く", op.Problem == null && local != null && Path.GetFileName(local) == "売上 2026.xlsx" && File.ReadAllBytes(local).SequenceEqual(data) &&
               op.Output.Contains(data.Length + " バイト") && op.Output.Contains(local), op.Output ?? op.Problem);
        expect("受け取る: 3 回に分けて読み、最後に端末で SHA-256 を確かめる", device.Scripts.Count == 4 && device.Scripts[3].Contains("TSZ-HASH:"), device.Scripts.Count.ToString());

        device = new FakeDevice();
        device.Files["C:\\Data\\empty.txt"] = new byte[0];
        op = Op("ファイルを受け取る");
        MeshFiles.Download(op, device.Step, "C:\\Data\\empty.txt", folder);
        expect("受け取る: 空のファイル", op.Problem == null && op.Output.Contains("（0 バイト"), op.Output ?? op.Problem);

        foreach (var item in new[] { Tuple.Create("C:\\Data\\無い.txt", "が無い"), Tuple.Create("C:\\Data", "フォルダ") })
        {
            op = Op("ファイルを受け取る");
            var before = Directory.GetDirectories(folder, "download-*").Length;
            MeshFiles.Download(op, new FakeDevice().Step, item.Item1, folder);
            expect("受け取る: " + item.Item2 + "は断り、空のフォルダを残さない", op.Problem != null && op.Problem.Contains(item.Item2) && Directory.GetDirectories(folder, "download-*").Length == before, op.Problem);
        }

        device = new FakeDevice { GrowWhileReading = true };
        device.Files["C:\\Data\\log.txt"] = data;
        op = Op("ファイルを受け取る");
        var count = Directory.GetDirectories(folder, "download-*").SelectMany(Directory.GetFiles).Count();
        MeshFiles.Download(op, device.Step, "C:\\Data\\log.txt", folder);
        expect("受け取る: 途中で大きさが変われば断り、受け取りかけを残さない", op.Problem != null && op.Problem.Contains("大きさが変わった") && Directory.GetDirectories(folder, "download-*").SelectMany(Directory.GetFiles).Count() == count, op.Problem);

        device = new FakeDevice { WrongHash = true };
        device.Files["C:\\Data\\a.bin"] = new byte[] { 1, 2, 3 };
        op = Op("ファイルを受け取る");
        MeshFiles.Download(op, device.Step, "C:\\Data\\a.bin", folder);
        expect("受け取る: 端末の SHA-256 と合わなければ断り、残さない", op.Problem != null && op.Problem.Contains("合わなかった") && Directory.GetDirectories(folder, "download-*").SelectMany(Directory.GetFiles).Count() == count, op.Problem);

        device = new FakeDevice();
        device.Files["C:\\Data\\big.bin"] = new byte[0];
        op = Op("ファイルを受け取る");
        MeshFiles.Download(op, (string script, bool asUser, bool cleanup, out string problem) =>
        {
            problem = null;
            return "TSZ-LEN:" + (MeshFiles.MaxDownload + 1) + "\nTSZ-DATA:\n";
        }, "C:\\Data\\big.bin", folder);
        expect("受け取る: 大きすぎるファイルは断る", op.Problem != null && op.Problem.Contains("大きすぎる"), op.Problem);
    }

    private static void Upload(Action<string, bool, string> expect)
    {
        var data = new byte[MeshFiles.UploadChunk * 3 + 7];
        new Random(2).NextBytes(data);
        var device = new FakeDevice();
        var op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\a.bin", false);
        expect("送る: 書きかけに分けて足し、SHA-256 を確かめてから置く", op.Problem == null && device.Files["C:\\Data\\a.bin"].SequenceEqual(data) && !device.Files.Keys.Any(k => k.Contains(".tsuzuri-")) &&
               device.Scripts.Count == 6 && op.Output.Contains(data.Length + " バイト"), op.Output ?? op.Problem);
        expect("送る: 1 回分は、包んで送れる大きさ（MaxSentBytes）に収まる", device.Scripts.All(script => MeshClient.SentBytes(Device, "powershell", script) <= MeshClient.MaxSentBytes),
               device.Scripts.Max(script => MeshClient.SentBytes(Device, "powershell", script)).ToString());

        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, new byte[] { 1 }, "C:\\local\\a.bin", "C:\\Data\\a.bin", false);
        expect("送る: 端末にもうあれば、上書きを付けないと断る（置き換えない）", op.Problem != null && op.Problem.Contains("もうある") && device.Files["C:\\Data\\a.bin"].SequenceEqual(data), op.Problem);
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, new byte[] { 1 }, "C:\\local\\a.bin", "C:\\Data\\a.bin", true);
        expect("送る: 上書きを付ければ置き換える", op.Problem == null && device.Files["C:\\Data\\a.bin"].SequenceEqual(new byte[] { 1 }), op.Problem);
        expect("送る: 上書きの台本は、控えの場所に $null を渡さない（PowerShell が空の文字列にして失敗した）", device.Scripts.Any(x => x.Contains("[IO.File]::Replace($t,$p,[NullString]::Value)")) && !device.Scripts.Any(x => x.Contains("Replace($t,$p,$null)")), null);
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, new FakeDevice().Step, new byte[] { 1 }, "C:\\local\\a.bin", "C:\\無い\\a.bin", false);
        expect("送る: 置くフォルダが無ければ断る", op.Problem != null && op.Problem.Contains("フォルダが無い"), op.Problem);
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, new FakeDevice().Step, new byte[] { 1 }, "C:\\local\\a.bin", "C:\\Data", false);
        expect("送る: フォルダを指せば断る", op.Problem != null && op.Problem.Contains("フォルダ（ファイルを指す）"), op.Problem);

        device = new FakeDevice { FailAt = 2 };
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\b.bin", false);
        expect("送る: 途中で失敗・やめたら、置かず、書きかけを片付けとして消し、そう答える", op.Problem != null && op.Problem.Contains("試験で失敗させた") && op.Problem.Contains("書きかけのファイルは消した") &&
               !device.Files.ContainsKey("C:\\Data\\b.bin") && !device.Files.Keys.Any(k => k.Contains(".tsuzuri-")) && device.Cleanups.Last(), op.Problem);
        device = new FakeDevice { FailAt = 2, FailCleanup = true };
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\b.bin", false);
        expect("送る: 書きかけを消せなかったら、残っているかもしれないと答える（消したと言わない）", op.Problem != null && op.Problem.Contains("残っているかもしれない") && !op.Problem.Contains("消した"), op.Problem);
        device = new FakeDevice { WrongHash = true };
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\c.bin", false);
        expect("送る: 端末で SHA-256 が合わなければ置かない", op.Problem != null && op.Problem.Contains("合わなかった") && !device.Files.ContainsKey("C:\\Data\\c.bin") && !device.Files.Keys.Any(k => k.Contains(".tsuzuri-")), op.Problem);
    }

    /// <summary>2026-12-11 の別のスレッドのレビュー（vm2 で再現）: 競り合い・失敗・同じ名前の書きかけ・AI に渡さない場所。</summary>
    private static void Races(Action<string, bool, string> expect)
    {
        var data = new byte[MeshFiles.UploadChunk * 2 + 5];
        new Random(3).NextBytes(data);
        var theirs = new byte[] { 7, 7, 7 };

        var device = new FakeDevice { AppearsWhileSending = theirs };
        var op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\race.bin", false);
        expect("送る（上書きなし）: 送っている間にほかが置いたファイルは置き換えず、もうあると答える", op.Problem != null && op.Problem.Contains("もうある") && device.Files["C:\\Data\\race.bin"].SequenceEqual(theirs) &&
               !device.Files.Keys.Any(k => k.StartsWith("C:\\Data\\race.bin.") ), op.Output ?? op.Problem);

        device = new FakeDevice();
        device.Files["C:\\Data\\locked.bin"] = theirs;
        device.Locked.Add("C:\\Data\\locked.bin");
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\locked.bin", true);
        expect("送る: 置く所に移せなければ、置いたと答えず、書きかけを片付ける", op.Problem != null && op.Output == null && !device.Files.Keys.Any(k => k.StartsWith("C:\\Data\\locked.bin.")) && device.Files["C:\\Data\\locked.bin"].SequenceEqual(theirs),
               (op.Output ?? op.Problem) + " / " + string.Join(",", device.Files.Keys));

        device = new FakeDevice();
        var sentinel = new byte[] { 1, 2, 3, 4 };
        device.Files["C:\\Data\\s.bin.tsuzuri-part"] = sentinel;
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\s.bin", false);
        expect("送る: 置く所の隣に同じ名前のファイル（….tsuzuri-part）があっても、中身を変えない・消さない", op.Problem == null && device.Files.ContainsKey("C:\\Data\\s.bin.tsuzuri-part") &&
               device.Files["C:\\Data\\s.bin.tsuzuri-part"].SequenceEqual(sentinel) && device.Files["C:\\Data\\s.bin"].SequenceEqual(data), op.Output ?? op.Problem);

        device = new FakeDevice { LoseEndAnswer = true };
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\lost.bin", false);
        expect("送る: 送り終える台本の答えが届かなければ、置いていないと言わず、置いたか分からないと答える", op.Problem != null && op.Problem.Contains("置いたかどうか分からない") && !op.Problem.Contains("置いていない"), op.Problem);
        device = new FakeDevice { WrongHash = true };
        op = Op("ファイルを送る");
        MeshFiles.Upload(op, device.Step, data, "C:\\local\\a.bin", "C:\\Data\\h.bin", false);
        expect("送る: 「置いていない」をくり返さない", op.Problem != null && System.Text.RegularExpressions.Regex.Matches(op.Problem, "置いていない").Count == 1, op.Problem);

        var guarded = Path.Combine(Path.GetTempPath(), "mesh-guard-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(Path.Combine(guarded, "inner"));
        try
        {
            File.WriteAllText(Path.Combine(guarded, Tsuzuri.Markdown.AiGuard.MarkerName), string.Empty);
            var secret = Path.Combine(guarded, "inner", "secret.txt");
            File.WriteAllText(secret, "DUMMY");
            string refusal;
            var read = MeshFiles.ReadUpload(secret, out refusal);
            expect("送る: AI に渡さない場所（目印 .tsuzuri-no-ai のあるフォルダの下）のファイルは読まずに断る", read == null && refusal != null && refusal.Contains("AI に渡さない"), refusal);
            var plain = Path.Combine(Path.GetTempPath(), "mesh-plain-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
            File.WriteAllText(plain, "ok");
            read = MeshFiles.ReadUpload(plain, out refusal);
            expect("送る: ふつうの場所のファイルは読める", read != null && refusal == null, refusal);
            File.Delete(plain);
        }
        finally
        {
            Directory.Delete(guarded, true);
        }
    }

    private static void Names(Action<string, bool, string> expect)
    {
        expect("このパソコンに置く名前: 最後の部分・使えない字は _", MeshFiles.LocalName("C:\\a\\b\\報告 1.txt") == "報告 1.txt" && MeshFiles.LocalName("\\\\srv\\share\\x?.log") == "x_.log" &&
               MeshFiles.LocalName("C:\\") == "file" && MeshFiles.LocalName("C:/a/b.txt") == "b.txt", MeshFiles.LocalName("\\\\srv\\share\\x?.log"));
    }
}
