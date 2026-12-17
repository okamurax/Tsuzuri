using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuri.Remote;

// MeshCentral の端末（Tsuzuri/Remote/。2026-12-10）を、本物の MeshCentral と、試してよい端末で確かめる（2026-12-11）。
// tools/mesh-check は偽のサーバーで決まりを見る。こちらは、本物のサーバーとエージェントが、決まりの前提（答えの形・一度に 1 つ・字の形・大きな出力など）のとおりに動くかを見る。
// 設定は Tsuzuri と同じ mesh.json・mesh-password.dat（exe の隣。tools/mesh-live.sh が写して、終わったら消す）。端末は引数で名前を渡す（コードに書かない）。
// 端末でコマンドを本当に動かす（エージェントの権限で）ので、壊れてもよい試しの端末だけに使う。端末に作るのは %windir%\Temp の試しのファイルだけで、終わりに消す。
internal static class Program
{
    private static int _failed;
    private static MeshAccount _account;
    private static MeshDevice _device;
    private static readonly List<string> Notes = new List<string>();

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length < 1 || args[0].Trim().Length == 0)
        {
            Console.WriteLine("使い方: MeshLive.exe <試す端末の名前（MeshCentral の名前そのまま）> [--skip-badlogin] [--skip-stdin]");
            return 2;
        }
        var name = args[0].Trim();
        var skipBadLogin = args.Contains("--skip-badlogin");
        var skipStdin = args.Contains("--skip-stdin");

        string problem;
        _account = MeshSettings.Load(out problem);
        if (_account == null || _account.Url.Length == 0 || _account.User.Length == 0 || _account.Password.Length == 0)
        {
            Console.WriteLine("設定を読めない（mesh.json・mesh-password.dat を exe の隣に置き、この Windows の利用者で動かす）: " + (problem ?? "場所・ユーザー・パスワードのどれかが空"));
            return 2;
        }
        Expect("場所を口にできる", MeshClient.ControlUri(_account.Url, out problem) != null, problem);
        Note("信頼した証明書の指紋: " + (_account.Pin.Length > 0 ? "あり（自分で作った証明書を指紋で受ける）" : "無し（ふつうに確かめられる証明書）"));

        // 端末の一覧
        string fingerprint;
        var watch = Stopwatch.StartNew();
        var list = MeshClient.Devices(_account, out problem, out fingerprint);
        Expect("端末の一覧を読める", list != null, problem + (fingerprint != null ? " 指紋 " + fingerprint : string.Empty));
        if (list == null) return Finish();
        Note("一覧: " + list.Count + " 台・" + watch.ElapsedMilliseconds + " ms");
        var matches = list.Where(device => device.Name == name).ToList();
        Expect("試す端末が一覧に 1 台だけある", matches.Count == 1, matches.Count + " 台");
        if (matches.Count != 1) return Finish();   // ほかの端末の名前は出さない（人の名前のことがある）
        _device = matches[0];
        Expect("試す端末がつながっている", _device.Online);
        Expect("試す端末が Windows とみなされる", _device.Windows, _device.Os);
        Note("端末: " + MeshClient.Shown(_device.Name, _device.Id) + " / " + _device.Group + " / " + _device.Os);
        if (!_device.Online) return Finish();

        if (args.Contains("--debugshot"))
        {
            foreach (var asUser in new[] { false, true })
            {
                string p1, f1;
                var run = MeshClient.Start(_account, _device, "powershell", MeshFiles.ScreenshotScript("C:\\Windows\\Temp\\tsuzuri-debug-shot.jpg"), "mesh-live", out p1, out f1, null, asUser);
                run.Wait(TimeSpan.FromSeconds(60));
                var text = run.Output ?? run.Problem ?? "";
                Console.WriteLine("asUser=" + asUser + " exit=" + run.Exit + " len=" + text.Length + "\n" + (text.Length > 1500 ? text.Substring(0, 1500) : text));
            }
            return 0;
        }
        var sizes = Array.IndexOf(args, "--sizes");
        if (sizes >= 0 && sizes + 1 < args.Length)
        {
            // 送れるコマンドの大きさを探る（包まずに送る。コメントで長くした PowerShell）
            foreach (var size in args[sizes + 1].Split(',').Select(int.Parse))
            {
                string problem2, fingerprint2;
                var id = "size-" + size;
                var answer = MeshClient.Exchange(_account, new[]
                {
                    new Dictionary<string, object> { { "action", "runcommands" }, { "nodeids", new List<object> { _device.Id } }, { "type", 2.0 }, { "cmds", "'size-ok' # " + new string('z', size) }, { "runAsUser", args.Contains("--asuser") ? 1.0 : 0.0 }, { "reply", true }, { "responseid", id } },
                }, message => (message.ContainsKey("responseid") && (message["responseid"] as string) == id), TimeSpan.FromSeconds(15), out problem2, out fingerprint2);
                Console.WriteLine(size + " 字: " + (answer != null ? Short(TsuzuriMcp.Json.Write(answer), 200) : "答え無し（" + problem2 + "）"));
            }
            return 0;
        }
        var raw = Array.IndexOf(args, "--raw");
        if (raw >= 0 && raw + 2 < args.Length)
        {
            Raw(Encoding.UTF8.GetString(Convert.FromBase64String(args[raw + 1])), int.Parse(args[raw + 2]));
            return 0;
        }

        // 中継の口（対話の端末・ファイルの口・画面の操作・電源・情報。2026-12-15）だけを確かめる
        if (args.Contains("--tunnel"))
        {
            Tunnel();
            return Finish();
        }

        Basic();
        Text();
        Scripts();
        Errors();
        Big();
        Files();
        Timing();
        Busy();
        Abandon();
        Cancel();
        AsUser();
        Operations();
        Refusals(skipBadLogin);
        CommandLog();
        PlacedScript();
        if (!skipStdin) Stdin();
        return Finish();
    }

    private static string ReadAll(MeshTerminal terminal, int seconds, string until = null)
    {
        string waited;
        long dropped;
        List<string> notes;
        var text = terminal.Read(TimeSpan.FromSeconds(seconds), TimeSpan.FromMilliseconds(1500), until, out waited, out dropped, out notes);
        if (notes.Count > 0) Note("エージェントの知らせ: " + string.Join(" / ", notes));
        return text + "〔" + waited + "〕";
    }

    /// <summary>中継の口（2026-12-15）: 対話の端末・ファイルの口・画面の大きさと動かすだけの操作・情報。再起動などの電源の操作は送らない（起こす合図だけ）。</summary>
    private static void Tunnel()
    {
        string problem, fingerprint;
        // 対話の端末（PowerShell・LocalSystem）
        var watch = Stopwatch.StartNew();
        var shell = MeshTerminal.Open(_account, _device, "powershell", false, 200, 50, "mesh-live", out problem, out fingerprint);
        Expect("対話の端末（powershell）を開ける", shell != null, problem);
        if (shell != null)
        {
            Note("開くまで " + watch.ElapsedMilliseconds + " ms");
            var first = ReadAll(shell, 15);
            Expect("初めにプロンプトが出る", first.Contains("PS ") && first.Contains(">"), Short(first, 300));
            shell.Send("whoami; 'mark-' + (6*7)", true);
            var who = ReadAll(shell, 15, "mark-42");
            Expect("打った行の出力を読める", who.Contains("mark-42") && who.Contains("〔until〕"), Short(who, 400));
            Expect("LocalSystem で動く", who.IndexOf("system", StringComparison.OrdinalIgnoreCase) >= 0, Short(who, 400));
            shell.Send("Write-Output 'こんにちは 端末'", true);
            var japanese = ReadAll(shell, 15);
            Expect("日本語の出力", japanese.Contains("こんにちは 端末"), Short(japanese, 400));
            shell.Send("$x = 5; 1..3 | ForEach-Object { Start-Sleep -Milliseconds 700; \"tick $_\" }; \"x=$x\"", true);
            var ticks = ReadAll(shell, 20, "x=5");
            Expect("続く出力を、待つ文が出るまで読む", ticks.Contains("tick 3") && ticks.Contains("x=5"), Short(ticks, 400));
            shell.Send("Start-Sleep -Seconds 60", true);
            Thread.Sleep(1500);
            shell.Send("\u0003", false);
            var broke = ReadAll(shell, 10);
            shell.Send("'after-' + 'break'", true);
            var after = ReadAll(shell, 10, "after-break");
            Expect("Ctrl+C で止めて、続けて打てる", after.Contains("after-break"), Short(broke + " / " + after, 400));
            shell.Close("試験で閉じた");
            Expect("閉じられる", shell.Ended != null);
        }
        // 対話の端末（cmd）
        var cmd = MeshTerminal.Open(_account, _device, "cmd", false, 120, 30, "mesh-live", out problem, out fingerprint);
        Expect("対話の端末（cmd）を開ける", cmd != null, problem);
        if (cmd != null)
        {
            ReadAll(cmd, 15);
            cmd.Send("echo cmd-ok & ver", true);
            var text = ReadAll(cmd, 15);
            Expect("cmd の出力", text.Contains("cmd-ok") && text.Contains("Windows"), Short(text, 400));
            cmd.Send("exit", true);
            var end = ReadAll(cmd, 10);
            Expect("exit で切れたと分かる", end.Contains("〔ended〕") || cmd.Ended != null, Short(end, 200));
            cmd.Close("試験で閉じた");
        }
        // ログインしている人として
        var user = MeshTerminal.Open(_account, _device, "powershell", true, 200, 50, "mesh-live", out problem, out fingerprint);
        if (user == null) Note("ログインしている人の対話の端末は開けなかった（だれもログインしていない、など）: " + problem);
        else
        {
            ReadAll(user, 15);
            user.Send("whoami; 'user-' + 'mark'", true);
            var who = ReadAll(user, 15, "user-mark");
            Expect("ログインしている人として動く", who.Contains("user-mark") && who.IndexOf("nt authority\\system", StringComparison.OrdinalIgnoreCase) < 0, Short(who.Replace(Environment.UserName, "（名前）"), 60).Length > 0 ? "（名前は出さない）" : null);
            user.Close("試験で閉じた");
        }

        // ファイルの口
        var none = CancellationToken.None;
        var tunnel = MeshFileTunnel.Open(_account, _device, out problem, out fingerprint);
        Expect("ファイルの口を開ける", tunnel != null, problem);
        if (tunnel != null)
        {
            using (tunnel)
            {
                var drives = MeshFileTunnel.List(tunnel, string.Empty, none, out problem);
                Expect("ドライブの一覧", drives != null && drives.Any(entry => entry.Kind == 1 && entry.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase)), problem + " " + (drives != null ? string.Join(",", drives.Select(entry => entry.Name + ":" + entry.Kind)) : string.Empty));
                var folder = "C:\\Windows\\Temp";
                var listed = MeshFileTunnel.List(tunnel, folder, none, out problem);
                Expect("フォルダの一覧", listed != null, problem);
                if (listed != null) Note("C:\\Windows\\Temp に " + listed.Count + " 個。日付の形の例: " + (listed.FirstOrDefault(entry => entry.Date.Length > 0)?.Date ?? "無し"));
                Expect("無いフォルダは読めない", MeshFileTunnel.List(tunnel, "C:\\tsuzuri-no-such-folder", none, out problem) == null, problem);

                var local = Path.Combine(Path.GetTempPath(), "tsuzuri-live-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bin");
                var back = local + ".back";
                var content = new byte[3 * 1024 * 1024 + 123];
                new Random(11).NextBytes(content);
                content[0] = (byte)'{';
                content[65000] = 0;
                File.WriteAllBytes(local, content);
                try
                {
                    var name = "tsuzuri-live-tunnel-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".bin";
                    watch.Restart();
                    var sent = MeshFileTunnel.Upload(tunnel, local, folder, name + ".part", none, null, out problem);
                    Expect("3 MB を送る", sent, problem);
                    Note("送るのに " + watch.ElapsedMilliseconds + " ms");
                    string localHash;
                    using (var stream = File.OpenRead(local)) localHash = MeshFileTunnel.Sha384(stream);
                    var remoteHash = MeshFileTunnel.Hash(tunnel, folder, name + ".part", none, out problem);
                    Expect("端末のハッシュ（SHA-384）が同じ", remoteHash == localHash, problem + " " + remoteHash);
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rename" }, { "reqid", "x" }, { "path", folder }, { "oldname", name + ".part" }, { "newname", name } });
                    var placed = MeshFileTunnel.Find(tunnel, folder, name, true, none, out problem);
                    Expect("名前を変えて、一覧で確かめる", placed != null && placed.Size == content.Length && MeshFileTunnel.Find(tunnel, folder, name + ".part", true, none, out problem) == null, problem);
                    watch.Restart();
                    long length;
                    var got = MeshFileTunnel.Download(tunnel, folder + "\\" + name, back, none, null, out length, out problem);
                    Expect("3 MB を受け取る", got && length == content.Length, problem + " " + length);
                    Note("受け取るのに " + watch.ElapsedMilliseconds + " ms");
                    Expect("受け取った中身が同じ", got && File.ReadAllBytes(back).SequenceEqual(content));
                    long ignored;
                    var missing = MeshFileTunnel.Download(tunnel, folder + "\\tsuzuri-no-such-file.bin", back + ".none", none, null, out ignored, out problem);
                    Expect("無いファイルは受け取れない", !missing, problem);
                    Note("無いファイルの断り: " + problem);
                    // 同じ名前があるときの名前の変更（上書きしないはず）
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "mkdir" }, { "reqid", "x" }, { "path", folder + "\\" + name + ".dir" } });
                    var dir = MeshFileTunnel.Find(tunnel, folder, name + ".dir", true, none, out problem);
                    Expect("フォルダを作る", dir != null && dir.Kind == 2, problem);
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "copy" }, { "reqid", "x" }, { "scpath", folder }, { "dspath", folder + "\\" + name + ".dir" }, { "names", new List<object> { name } } });
                    var copied = MeshFileTunnel.Find(tunnel, folder + "\\" + name + ".dir", name, true, none, out problem);
                    Expect("写す", copied != null && copied.Size == content.Length, problem);
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rm" }, { "reqid", "x" }, { "path", folder }, { "delfiles", new List<object> { name + ".dir" } }, { "rec", false } });
                    var still = MeshFileTunnel.Find(tunnel, folder, name + ".dir", true, none, out problem);
                    Note("中身のあるフォルダを、中身ごとでなく消す: " + (still != null ? "残った（消えない）" : "消えた"));
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rm" }, { "reqid", "x" }, { "path", folder }, { "delfiles", new List<object> { name + ".dir", name } }, { "rec", true } });
                    Expect("消す（中身ごと）", MeshFileTunnel.Find(tunnel, folder, name, true, none, out problem) == null && MeshFileTunnel.Find(tunnel, folder, name + ".dir", true, none, out problem) == null, problem);
                }
                finally
                {
                    try { File.Delete(local); File.Delete(back); File.Delete(back + ".none"); } catch (Exception) { }
                }
            }
        }

        // 端末を変える決まり（MeshFileOps。2026-12-15 のレビュー）: 置く・上書き（前のファイルを退かしてから置く）・写す・移す・名前を変える・消す
        var ops = MeshFileTunnel.Open(_account, _device, out problem, out fingerprint);
        Expect("ファイルの口を開ける（決まり）", ops != null, problem);
        if (ops != null)
        {
            using (ops)
            {
                var folder = "C:\\Windows\\Temp";
                var name = "tsuzuri-live-ops-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt";
                var sub = name + ".dir";
                var first = Path.Combine(Path.GetTempPath(), "tsuzuri-live-a-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
                var second = first + ".2";
                File.WriteAllText(first, "OLD-" + new string('a', 5000));
                File.WriteAllText(second, "NEW-" + new string('b', 5000));
                try
                {
                    string result;
                    Func<string> left = () =>
                    {
                        string why;
                        var list = MeshFileTunnel.List(ops, folder, none, out why);
                        return list == null ? "?" : string.Join(",", list.Where(entry => entry.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).Select(entry => entry.Name.Substring(name.Length) + ":" + entry.Size));
                    };
                    Expect("置く（新しいファイル）", MeshFileOps.Put(ops, true, first, folder, name, false, null, none, null, null, out result) && left() == ":5004", result + " / " + left());
                    Expect("もうあれば、上書きを付けないと断る", !MeshFileOps.Put(ops, true, second, folder, name, false, null, none, null, null, out result) && result.Contains("もうファイルがある"), result);
                    Expect("上書き（退かした写しも書きかけも残らない）", MeshFileOps.Put(ops, true, second, folder, name, true, null, none, null, null, out result) && left() == ":5004" && result.Contains("前のファイルは置き換えた"), result + " / " + left());
                    string localHash;
                    using (var stream = File.OpenRead(second)) localHash = MeshFileTunnel.Sha384(stream);
                    Expect("上書きしたあとの中身は、新しいファイル", MeshFileTunnel.Hash(ops, folder, name, none, out problem) == localHash, problem);
                    Expect("フォルダを作る", MeshFileOps.Quick(ops, true, "mkdir", folder + "\\" + sub, folder, sub, string.Empty, false, () => true, none, out result), result);
                    Expect("写す（中身を比べる）", MeshFileOps.Quick(ops, true, "copy", folder + "\\" + name, folder, name, folder + "\\" + sub, false, () => true, none, out result), result);
                    Expect("名前を変える", MeshFileOps.Quick(ops, true, "rename", folder + "\\" + name, folder, name, name + ".renamed", false, () => true, none, out result), result);
                    Expect("同じ名前が先にあれば、移さない", !MeshFileOps.Quick(ops, true, "move", folder + "\\" + sub + "\\" + name, folder + "\\" + sub, name, folder + "\\" + sub, false, () => true, none, out result), result);
                    Expect("移す（元が消えたのを確かめる）", MeshFileOps.Quick(ops, true, "move", folder + "\\" + sub + "\\" + name, folder + "\\" + sub, name, folder, false, () => true, none, out result), result);
                    Expect("許しが無ければ、消す頼みを送らない", !MeshFileOps.Quick(ops, true, "rm", folder + "\\" + name, folder, name, string.Empty, false, () => false, none, out result) && result.Contains("送らなかった") && left().Contains(":5004"), result);
                    Expect("消す（ファイル）", MeshFileOps.Quick(ops, true, "rm", folder + "\\" + name, folder, name, string.Empty, false, () => true, none, out result), result);
                    Expect("消す（名前を変えたもの）", MeshFileOps.Quick(ops, true, "rm", folder + "\\" + name + ".renamed", folder, name + ".renamed", string.Empty, false, () => true, none, out result), result);
                    Expect("消す（空のフォルダ）", MeshFileOps.Quick(ops, true, "rm", folder + "\\" + sub, folder, sub, string.Empty, false, () => true, none, out result) && left().Length == 0, result + " / " + left());
                }
                finally
                {
                    try { File.Delete(first); File.Delete(second); } catch (Exception) { }
                }
            }
        }

        // 画面: 大きさの知らせを待って、マウスを動かすだけ（押さない・打たない）
        var steps = MeshDesktop.Parse("move 40 40\nwait 200\nmove 60 60", out problem);
        var done = MeshDesktop.Run(_account, _device, steps, 0, 0, none, out problem, out fingerprint);
        Expect("画面につないで、マウスを動かす", done != null, problem);
        if (done != null) Note("画面: " + done);

        // 情報
        var info = MeshClient.Info(_account, _device, out problem, out fingerprint);
        Expect("端末の情報を読める", info != null && info.Count > 0, problem);
        if (info != null) Note("情報: " + string.Join("・", info.Select(pair => pair.Key + "（" + TsuzuriMcp.Json.Write(pair.Value).Length + " 字）")));

        // 電源: つながっている端末に、起こす合図だけ（害が無い）。再起動・切るは送らない
        var wake = MeshClient.Power(_account, _device, "wake", out fingerprint);
        Note("起こす合図: " + (wake ?? "MeshCentral が受けた"));
    }

    /// <summary>調べる: JSON の頼み（"$NODE" を試す端末の番号に替える）を送り、seconds 秒の間に届いた知らせを出す（アカウントの中身の知らせは、名前だけ）。</summary>
    private static void Raw(string json, int seconds)
    {
        var request = (Dictionary<string, object>)TsuzuriMcp.Json.Parse(json.Replace("$NODE", _device.Id));
        string problem, fingerprint;
        var shown = new[] { "msg", "sysinfo", "software", "runcommands", "getsysinfo", "lastconnect", "poweraction", "wakedevices", "getnetworkinfo" };
        MeshClient.Exchange(_account, new[] { request }, message =>
        {
            object action;
            message.TryGetValue("action", out action);
            var text = TsuzuriMcp.Json.Write(message);
            Console.WriteLine(shown.Contains(action as string) || (action as string == "event" && text.Contains(_device.Id)) ? Short(text, 6000) : "（" + action + " の知らせ。" + text.Length + " 字）");
            return false;
        }, TimeSpan.FromSeconds(seconds), out problem, out fingerprint);
        Console.WriteLine("終わり: " + problem);
    }

    private static int Finish()
    {
        Console.WriteLine();
        Console.WriteLine("---- 分かったこと");
        foreach (var note in Notes) Console.WriteLine("・" + note);
        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG: " + _failed);
        return _failed == 0 ? 0 : 1;
    }

    private static void Expect(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (detail != null ? "（" + detail + "）" : string.Empty));
        if (!ok) _failed++;
    }

    private static void Note(string text)
    {
        Console.WriteLine("    … " + text);
        Notes.Add(text);
    }

    private static string Short(string text, int max = 160)
    {
        if (text == null) return "(null)";
        var one = text.Replace("\r", "\\r").Replace("\n", "\\n");
        return one.Length > max ? one.Substring(0, max) + "…（" + text.Length + " 字）" : one;
    }

    /// <summary>送って、済むまで待つ（seconds）。送れなければ null。</summary>
    private static MeshRun Run(string shell, string command, int seconds = 60, MeshDevice device = null, MeshAccount account = null)
    {
        string problem, fingerprint;
        var run = MeshClient.Start(account ?? _account, device ?? _device, shell, command, "mesh-live", out problem, out fingerprint);
        if (run == null)
        {
            Console.WriteLine("    （送れなかった: " + problem + "）");
            return null;
        }
        if (!run.Wait(TimeSpan.FromSeconds(seconds)))
        {
            // 端末がふさがったままにならないよう、止める（止めると、エージェントはそこまでの出力を答える）
            var pid = MeshClient.RunningCommand(account ?? _account, device ?? _device, true, out problem, out fingerprint);
            var answered = run.Wait(TimeSpan.FromSeconds(15));
            Console.WriteLine("    （" + seconds + " 秒で済まなかったので止めた: プロセス " + pid + (pid < 0 ? "・" + problem : string.Empty) + "。止めたあとの答え: " + (answered ? Short(run.Output ?? run.Problem) : "無し") + "）");
            if (!answered) run.Abandon("試験で止めた");
        }
        return run;
    }

    private static string Out(MeshRun run)
    {
        return run == null ? null : (run.Output ?? string.Empty).Replace("\r\n", "\n");
    }

    private static double Seconds(MeshRun run)
    {
        return run != null && run.Done ? (run.Ended - run.Started).TotalSeconds : -1;
    }

    // ---------------------------------------------------------------

    private static void Basic()
    {
        var run = Run("powershell", "Write-Output 'tsuzuri-ok'");
        Expect("powershell: 出力が届く", Out(run) != null && Out(run).Trim() == "tsuzuri-ok", Short(Out(run)) + " / " + (run != null ? run.Problem : null));
        Note("powershell の 1 回: " + Seconds(run).ToString("0.0") + " 秒");

        Expect("powershell: 終わりの様子が分かる", run != null && run.Exit == "PowerShell のエラーは出なかった", run != null ? run.Exit : null);

        run = Run("cmd", "echo tsuzuri-ok");
        Expect("cmd: 出力が届く（打った行やプロンプトが混ざらない）", Out(run) != null && Out(run).Trim() == "tsuzuri-ok", Short(Out(run)));
        Expect("cmd: 終了コードが分かる", run != null && run.Exit == "終了コード 0", run != null ? run.Exit : null);
        Note("cmd の 1 回: " + Seconds(run).ToString("0.0") + " 秒");

        run = Run("powershell", "[Security.Principal.WindowsIdentity]::GetCurrent().Name; (Get-Location).Path; $PSVersionTable.PSVersion.ToString(); [Console]::OutputEncoding.WebName; $OutputEncoding.WebName");
        Expect("powershell: エージェントの権限（LocalSystem）で動く", Out(run) != null && Out(run).IndexOf("NT AUTHORITY\\SYSTEM", StringComparison.OrdinalIgnoreCase) >= 0, Short(Out(run)));
        Note("powershell の様子（利用者・作業フォルダ・版・出力の字の形）: " + Short(Out(run), 300));

        run = Run("cmd", "whoami & cd & chcp");
        Expect("cmd: エージェントの権限（LocalSystem）で動く", Out(run) != null && Out(run).IndexOf("nt authority\\system", StringComparison.OrdinalIgnoreCase) >= 0, Short(Out(run)));
        Note("cmd の様子（利用者・作業フォルダ・コードページ）: " + Short(Out(run), 300));

        run = Run("powershell", "$null");
        Expect("powershell: 出力の無いコマンドは空で済む", run != null && run.Done && run.Problem == null && Out(run).Trim().Length == 0, Short(Out(run)));
    }

    private const string Japanese = "かな漢字・①・é・✓";

    private static void Text()
    {
        // 送るコマンドに日本語がある（ファイル名・検索語などでよく使う）
        var run = Run("powershell", "Write-Output '" + Japanese + "'");
        var ok = Out(run) != null && Out(run).Trim() == Japanese;
        Expect("powershell: コマンドの中の日本語が、そのまま出て戻る", ok, Short(Out(run)));
        if (!ok && run != null) Note("powershell の日本語は崩れる: 送った「" + Japanese + "」→ 届いた「" + Short(Out(run)) + "」");

        // 出力だけに日本語がある（コマンドは ASCII。ファイル名・エラーの文など）
        var escaped = string.Concat(Japanese.Select(c => c < 128 ? c.ToString() : "$([char]0x" + ((int)c).ToString("X4") + ")"));
        run = Run("powershell", "Write-Output \"" + escaped + "\"");
        ok = Out(run) != null && Out(run).Trim() == Japanese;
        Expect("powershell: 出力の日本語が、そのまま届く（コマンドは ASCII）", ok, Short(Out(run)));
        if (!ok && run != null) Note("powershell の出力の日本語は崩れる: 「" + Japanese + "」→「" + Short(Out(run)) + "」");

        run = Run("cmd", "echo " + Japanese);
        ok = Out(run) != null && Out(run).Trim() == Japanese;
        Expect("cmd: コマンドの中の日本語が、そのまま出て戻る", ok, Short(Out(run)));
        if (!ok && run != null) Note("cmd の日本語は崩れる: 送った「" + Japanese + "」→ 届いた「" + Short(Out(run)) + "」");

        // Windows の日本語のメッセージ（OS の言語のまま出る文）
        run = Run("cmd", "dir C:\\tsuzuri-no-such-folder-1234");
        Note("cmd の OS のメッセージ（日本語の Windows なら日本語）: " + Short(Out(run)) + " / " + (run != null ? run.Exit : null));
        // chcp 65001 の下では、cmd の Windows のメッセージは英語になる（化けはしない）
        Expect("cmd: 標準エラーも届き、化けない", Out(run) != null && Out(run).Contains("File Not Found") && !Out(run).Contains("\uFFFD") && run.Exit == "終了コード 1", Short(Out(run)) + " / " + (run != null ? run.Exit : null));
        run = Run("powershell", "Get-Item C:\\tsuzuri-no-such-file-1234");
        Expect("powershell: OS の日本語のエラーが化けずに届き、エラーの数が分かる", Out(run) != null && Out(run).Any(c => c >= 0x3040 && c <= 0x30FF) && run.Exit != null && run.Exit.StartsWith("PowerShell のエラーが 1 個出た（"), Short(Out(run)) + " / " + (run != null ? run.Exit : null));
        // 日本語の名前のファイルを作って読む
        run = Run("powershell", "$p=Join-Path $env:windir 'Temp\\試し-" + Japanese.Substring(0, 4) + ".txt'; Set-Content -LiteralPath $p -Value '" + Japanese + "' -Encoding UTF8; Get-Content -LiteralPath $p -Encoding UTF8; Remove-Item -LiteralPath $p");
        Expect("powershell: 日本語の名前のファイルに日本語を書いて読める", Out(run) != null && Out(run).Trim() == Japanese, Short(Out(run)));
    }

    private static void Scripts()
    {
        const string script = "$a = \"x`\"y\"\n$b = 'single $notvar'\n\"A=$a\"\n\"B=$b\"\n1..3 | ForEach-Object { \"line $_\" }\nif ($true) {\n  'block'\n}";
        const string expected = "A=x\"y\nB=single $notvar\nline 1\nline 2\nline 3\nblock";
        var run = Run("powershell", script);
        Expect("powershell: 何行もあり \" ' $ ` を含む台本（LF）", Out(run) != null && Out(run).Trim() == expected, Short(Out(run)));
        run = Run("powershell", script.Replace("\n", "\r\n"));
        Expect("powershell: 同じ台本（CRLF）", Out(run) != null && Out(run).Trim() == expected, Short(Out(run)));

        run = Run("cmd", "set A=one\r\necho %A% two\r\nfor %%i in (x y) do echo item %%i\r\necho \"quoted & amp\"");
        Note("cmd の何行もある台本（%%i・%A%・&）: " + Short(Out(run), 400));
        Expect("cmd: バッチファイルとして動く（%A%・for の %%i・\"&\"）", Out(run) != null && Out(run).Trim() == "one two\nitem x\nitem y\n\"quoted & amp\"", Short(Out(run)));

        // 長いコマンド（端末に送る形で MaxSentBytes まで。それを超えると、エージェントは答えずに捨てる）
        var big = new StringBuilder();
        while (big.Length < 40000) big.Append("# ").Append(new string('z', 96)).Append('\n');
        big.Append("'long-ok'");
        run = Run("powershell", big.ToString(), 90);
        Expect("powershell: 4 万字の台本も届いて動く", Out(run) != null && Out(run).Trim().EndsWith("long-ok"), Short(Out(run)) + " / " + (run != null ? run.Problem : null));
        while (big.Length < 90000) big.Insert(0, "# " + new string('z', 96) + "\n");
        string problem, fingerprint;
        var refused = MeshClient.Start(_account, _device, "powershell", big.ToString(), "mesh-live", out problem, out fingerprint);
        Expect("powershell: 長すぎる台本は送らずに断る", refused == null && problem != null && problem.Contains("長すぎる"), problem);
    }

    private static void Errors()
    {
        var run = Run("powershell", "Write-Error 'tsuzuri-err'; 'after-err'");
        Note("powershell の Write-Error（stderr）: " + Short(Out(run), 300));
        Expect("powershell: エラーの後の行も動いて届く", Out(run) != null && Out(run).Contains("after-err"), Short(Out(run)));

        run = Run("powershell", "throw 'tsuzuri-throw'");
        Note("powershell の throw: " + Short(Out(run), 300));
        Expect("powershell: throw でも済み、エラーが出力に出て、途中で止まったと分かる", run != null && run.Done && run.Problem == null && Out(run).Contains("tsuzuri-throw") && run.Exit != null && run.Exit.Contains("途中で止まった"), run != null ? run.Exit : null);
        run = Run("powershell", "'before-stop'; Get-Item C:\\tsuzuri-no-such-file -ErrorAction Stop; 'not-here'");
        Expect("powershell: -ErrorAction Stop で止まったら、その後は動かず、途中で止まったと分かる", Out(run) != null && Out(run).Contains("before-stop") && !Out(run).Contains("not-here") && run.Exit != null && run.Exit.Contains("途中で止まった"), Short(Out(run)) + " / " + (run != null ? run.Exit : null));
        run = Run("powershell", "try { throw 'inner' } catch { 'caught' }; 'after-catch'");
        Expect("powershell: 自分で受けた throw は止まったことにしない", Out(run) != null && Out(run).Contains("after-catch") && run.Exit != null && !run.Exit.Contains("途中で止まった"), run != null ? run.Exit : null);

        run = Run("powershell", "'before-exit'; exit 3; 'not-here'");
        Expect("powershell: exit で終わり、その前の出力は届く", Out(run) != null && Out(run).Contains("before-exit") && !Out(run).Contains("not-here"), Short(Out(run)));

        run = Run("cmd", "echo before & exit /b 5");
        Expect("cmd: exit /b の終了コードが分かる", Out(run) != null && Out(run).Trim() == "before" && run.Exit == "終了コード 5", Short(Out(run)) + " / " + (run != null ? run.Exit : null));
        run = Run("powershell", "cmd /c exit 7; 'after-native'");
        Expect("powershell: 外のプログラムの終了コードが分かる", Out(run) != null && Out(run).Trim() == "after-native" && run.Exit != null && run.Exit.EndsWith(" 7"), run != null ? run.Exit : null);

        run = Run("powershell", "[Console]::Error.WriteLine('raw-stderr'); 'stdout-line'");
        Note("powershell の標準エラーへの直書き: " + Short(Out(run), 300));
    }

    private static void Big()
    {
        var line = new string('x', 100);
        var run = Run("powershell", "1..3000 | ForEach-Object { '{0:D5} " + line + "' -f $_ }", 120);
        var lines = Out(run) == null ? new string[0] : Out(run).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Expect("powershell: 30 万字の出力が全部届く（3000 行）", lines.Length == 3000 && lines[0].StartsWith("00001 ") && lines[2999].StartsWith("03000 "),
               lines.Length + " 行・" + (Out(run) ?? string.Empty).Length + " 字・" + Seconds(run).ToString("0.0") + " 秒");

        run = Run("powershell", "1..20000 | ForEach-Object { '{0:D5} " + line + "' -f $_ }", 240);
        lines = Out(run) == null ? new string[0] : Out(run).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var full = lines.Length == 20000 && lines[19999].StartsWith("20000 ");
        Note("200 万字の出力: " + lines.Length + " 行・" + (Out(run) ?? string.Empty).Length + " 字・" + Seconds(run).ToString("0.0") + " 秒" + (run != null && run.Problem != null ? "・" + run.Problem : string.Empty));
        Expect("powershell: 200 万字の出力も全部届く", full);
    }

    private static void Files()
    {
        var marker = "tsuzuri-mesh-live-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt";
        var path = "$env:windir\\Temp\\" + marker;
        var run = Run("powershell", "Set-Content -LiteralPath \"" + path + "\" -Value 'made-by-mesh-live' -Encoding UTF8; (Get-Item -LiteralPath \"" + path + "\").FullName");
        Expect("端末にファイルを作れる", Out(run) != null && Out(run).Trim().EndsWith(marker), Short(Out(run)));
        run = Run("cmd", "type %windir%\\Temp\\" + marker);
        Expect("ほかのつながり（cmd）から同じファイルを読める", Out(run) != null && Out(run).Contains("made-by-mesh-live"), Short(Out(run)));
        run = Run("powershell", "Remove-Item -LiteralPath \"" + path + "\"; Test-Path -LiteralPath \"" + path + "\"");
        Expect("作ったファイルを消せる", Out(run) != null && Out(run).Trim() == "False", Short(Out(run)));
    }

    private static void Timing()
    {
        var times = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var run = Run("powershell", "'t" + i + "'");
            if (run != null && run.Done && run.Problem == null) times.Add(Seconds(run));
        }
        Expect("続けて 5 回送れる", times.Count == 5, string.Join(" / ", times.Select(t => t.ToString("0.0"))));
        if (times.Count > 0) Note("5 回の速さ: 平均 " + times.Average().ToString("0.0") + " 秒（最短 " + times.Min().ToString("0.0") + "・最長 " + times.Max().ToString("0.0") + "）");

        // 待つ秒のうちに済まない → あとで済む
        string problem, fingerprint;
        var slow = MeshClient.Start(_account, _device, "powershell", "Start-Sleep -Seconds 20; 'slept'", "mesh-live", out problem, out fingerprint);
        Expect("長いコマンドを送れる", slow != null, problem);
        if (slow == null) return;
        Expect("長いコマンド: 5 秒では済まない", !slow.Wait(TimeSpan.FromSeconds(5)));
        // 待っている間に、ほかのつながりで一覧を読める
        var list = MeshClient.Devices(_account, out problem, out fingerprint);
        Expect("長いコマンドを待っている間も、一覧を読める", list != null, problem);
        Expect("長いコマンド: あとで済み、出力が届く", slow.Wait(TimeSpan.FromSeconds(60)) && Out(slow).Trim() == "slept", Short(Out(slow)) + " / " + Seconds(slow).ToString("0.0") + " 秒");
    }

    private static void Busy()
    {
        // 一度に 1 つ: 動いている間に送ったものは、端末に黙って捨てられる（meshcore.js）、という本体の前提を見る
        string problem, fingerprint;
        var first = MeshClient.Start(_account, _device, "powershell", "Start-Sleep -Seconds 15; 'first-done'", "mesh-live", out problem, out fingerprint);
        Expect("ふさがり: 1 つ目を送れる", first != null, problem);
        if (first == null) return;
        Thread.Sleep(3000);
        var second = MeshClient.Start(_account, _device, "powershell", "'second-done'", "mesh-live", out problem, out fingerprint);
        Expect("ふさがり: 2 つ目もサーバーには送れる", second != null, problem);
        Expect("ふさがり: 1 つ目は済む", first.Wait(TimeSpan.FromSeconds(60)) && Out(first).Contains("first-done"), Short(Out(first)));
        if (second == null) return;
        var answered = second.Wait(TimeSpan.FromSeconds(30));
        Note("動いている間に送った 2 つ目: " + (answered ? "答えが届いた（" + Short(second.Output ?? second.Problem) + "）" : "1 つ目が済んで 30 秒たっても答えが無い（捨てられた）"));
        Expect("ふさがり: 動いている間に送ったものは捨てられる（本体の前提）", !answered || (second.Output ?? string.Empty).Trim().Length == 0, answered ? Short(second.Output ?? second.Problem) : null);
        if (!answered) second.Abandon("試験");
        var after = Run("powershell", "'after-busy'");
        Expect("ふさがり: 済んだら次を送れる", Out(after) != null && Out(after).Trim() == "after-busy", Short(Out(after)));
    }

    private static void Abandon()
    {
        string problem, fingerprint;
        var run = MeshClient.Start(_account, _device, "powershell", "Start-Sleep -Seconds 12; 'abandoned-done'", "mesh-live", out problem, out fingerprint);
        Expect("やめる: 送れる", run != null, problem);
        if (run == null) return;
        Thread.Sleep(2000);
        run.Abandon("試験でやめた");
        Expect("やめる: すぐ済んだことになり、わけが付く", run.Wait(TimeSpan.FromSeconds(5)) && run.Problem != null && run.Problem.Contains("試験でやめた"), Short(run.Problem));
        Thread.Sleep(14000);   // 端末では動き続けている。済むのを待ってから次へ
        var after = Run("powershell", "'after-abandon'");
        Expect("やめる: 端末で済んだあとは次を送れる", Out(after) != null && Out(after).Trim() == "after-abandon", Short(Out(after)));
    }

    private static void Cancel()
    {
        string problem, fingerprint;
        Expect("止める: 動いていないときは 0", MeshClient.RunningCommand(_account, _device, false, out problem, out fingerprint) == 0, problem);
        var run = MeshClient.Start(_account, _device, "powershell", "'cancel-start'; Start-Sleep -Seconds 120; 'not-here'", "mesh-live", out problem, out fingerprint);
        Expect("止める: 長いコマンドを送れる", run != null, problem);
        if (run == null) return;
        Thread.Sleep(4000);
        var pid = MeshClient.RunningCommand(_account, _device, false, out problem, out fingerprint);
        Expect("止める: 動いているコマンドのプロセスが分かる", pid > 0, pid + " " + problem);
        var stopped = MeshClient.RunningCommand(_account, _device, true, out problem, out fingerprint);
        Expect("止める: 止めたプロセスは同じ", stopped == pid, stopped + " " + problem);
        Expect("止める: 止めると、そこまでの出力が答えとして届く", run.Wait(TimeSpan.FromSeconds(15)) && Out(run).Contains("cancel-start") && !Out(run).Contains("not-here"), Short(Out(run) ?? run.Problem));
        Expect("止める: 止めたあとは動いていない", MeshClient.RunningCommand(_account, _device, false, out problem, out fingerprint) == 0, problem);
        var after = Run("powershell", "'after-cancel'");
        Expect("止める: すぐ次を送れる", Out(after) != null && Out(after).Trim() == "after-cancel", Short(Out(after)));

        // 子のプロセス（cmd のバッチ・PowerShell から起こしたプログラム）も止まるか（包みの PowerShell だけを止めると、子は動き続ける。2026-12-11 の見直し）
        foreach (var shell in new[] { "cmd", "powershell" })
        {
            var command = shell == "cmd" ? "echo child-start\r\nping -n 90 127.0.0.1 >nul\r\necho not-here" : "'child-start'; ping.exe -n 90 127.0.0.1 | Out-Null; 'not-here'";
            var child = MeshClient.Start(_account, _device, shell, command, "mesh-live", out problem, out fingerprint);
            if (child == null) { Expect("止める（" + shell + " の子）: 送れる", false, problem); continue; }
            Thread.Sleep(5000);
            MeshClient.RunningCommand(_account, _device, true, out problem, out fingerprint);
            child.Wait(TimeSpan.FromSeconds(15));
            Thread.Sleep(2000);
            var count = Run("powershell", "@(Get-Process ping -ErrorAction SilentlyContinue).Count", 30);
            Expect("止める（" + shell + " の子）: 子のプロセス（ping）も止まる", Out(count) != null && Out(count).Trim() == "0" && !(Out(child) ?? string.Empty).Contains("not-here"), Short(Out(count)) + " / " + Short(Out(child) ?? child.Problem));
            Run("powershell", "Get-Process ping -ErrorAction SilentlyContinue | Stop-Process -Force", 30);   // 試験の片付け
        }
    }

    private static void AsUser()
    {
        string problem, fingerprint;
        var run = MeshClient.Start(_account, _device, "powershell", "(Get-Process -Id $PID).SessionId; [Security.Principal.WindowsIdentity]::GetCurrent().Name", "mesh-live", out problem, out fingerprint, null, true);
        Expect("ログインしている人のセッション: 送れる", run != null, problem);
        if (run == null) return;
        run.Wait(TimeSpan.FromSeconds(60));
        var lines = (Out(run) ?? string.Empty).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Expect("ログインしている人のセッション: セッション 0 でない所で動く", lines.Length >= 2 && lines[0].Trim() != "0", Short(Out(run)));
        Note("ログインしている人のセッションでの利用者（エージェントの版による）: " + (lines.Length >= 2 ? lines[1].Trim() : "?"));
    }

    /// <summary>Remote/MeshHost.cs と同じ形で、1 回ずつ動かす。</summary>
    private static string Step(MeshRun op, string script, bool asUser, bool cleanup, out string why)
    {
        why = null;
        if (op.Done && !cleanup) { why = "やめた"; return null; }
        string fingerprint;
        var run = MeshClient.Start(_account, _device, "powershell", script, "mesh-live", out why, out fingerprint, null, asUser);
        if (run == null) return null;
        if (!run.Wait(TimeSpan.FromSeconds(120)))
        {
            MeshClient.RunningCommand(_account, _device, true, out why, out fingerprint);
            run.Wait(TimeSpan.FromSeconds(15));
            why = "120 秒で済まなかった";
            return null;
        }
        if (run.Problem != null) { why = run.Problem; return null; }
        return run.Output;
    }

    private static void Operations()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tsuzuri-mesh-live-ops-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        try
        {
            // 画面を撮る
            var op = MeshFiles.NewOperation(_device, "mesh-live", "画面を撮る", "（画面を撮る）");
            var watch = Stopwatch.StartNew();
            MeshFiles.Screenshot(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), folder);
            Expect("画面: 撮って JPEG を置く", op.Problem == null && op.Output != null && op.Output.Contains(".jpg"), Short(op.Output ?? op.Problem, 300));
            if (op.Problem == null)
            {
                var shot = Directory.GetFiles(folder, "screen-*.jpg").FirstOrDefault();
                var bytes = shot != null ? File.ReadAllBytes(shot) : new byte[0];
                Expect("画面: 中身は JPEG", bytes.Length > 1000 && bytes[0] == 0xFF && bytes[1] == 0xD8, bytes.Length + " バイト");
                Note("画面: " + bytes.Length + " バイト・" + watch.Elapsed.TotalSeconds.ToString("0.0") + " 秒");
                if (shot != null) File.Copy(shot, Path.Combine(Path.GetTempPath(), "tsuzuri-mesh-live-shot.jpg"), true);   // 目で確かめる用（試しの VM の一時フォルダ）
                var left = Run("powershell", "@(Get-ChildItem -LiteralPath (Join-Path $env:windir 'Temp') -Filter 'tsuzuri-screen-*.jpg').Count");
                Expect("画面: 端末の一時ファイルは残らない", Out(left) != null && Out(left).Trim() == "0", Short(Out(left)));
            }

            // 受け取る: 端末に作った 5MB の決まった中身と、空のファイル、日本語の名前
            var name = "tsuzuri-mesh-live-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var remote = "C:\\Windows\\Temp\\" + name + "-受け取り.bin";
            var make = Run("powershell", "$b=New-Object byte[] 5242883; for($i=0;$i -lt $b.Length;$i++){$b[$i]=[byte](($i*7+3)%251)}; [IO.File]::WriteAllBytes('" + remote + "',$b); (Get-Item -LiteralPath '" + remote + "').Length", 120);
            Expect("受け取る: 端末に試しのファイルを作れる", Out(make) != null && Out(make).Trim() == "5242883", Short(Out(make)));
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを受け取る", remote);
            watch.Restart();
            MeshFiles.Download(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), remote, folder);
            Expect("受け取る: 5MB を受け取り、端末のものと同じ", op.Problem == null && op.Output != null && op.Output.Contains("5242883 バイト"), Short(op.Output ?? op.Problem, 300));
            var local = Directory.GetDirectories(folder, "download-*").SelectMany(Directory.GetFiles).FirstOrDefault(f => f.EndsWith("-受け取り.bin"));
            var expected = new byte[5242883];
            for (var i = 0; i < expected.Length; i++) expected[i] = (byte)((i * 7 + 3) % 251);
            Expect("受け取る: 置いた中身が同じで、名前も同じ", local != null && File.ReadAllBytes(local).SequenceEqual(expected), local);
            Note("受け取る 5MB: " + watch.Elapsed.TotalSeconds.ToString("0.0") + " 秒");

            var empty = "C:\\Windows\\Temp\\" + name + "-空.txt";
            Run("powershell", "[IO.File]::WriteAllBytes('" + empty + "',[byte[]]@())");
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを受け取る", empty);
            MeshFiles.Download(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), empty, folder);
            Expect("受け取る: 空のファイル", op.Problem == null && op.Output != null && op.Output.Contains("（0 バイト"), Short(op.Output ?? op.Problem, 300));

            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを受け取る", "missing");
            MeshFiles.Download(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), "C:\\Windows\\Temp\\" + name + "-無い.txt", folder);
            Expect("受け取る: 無いファイルは断る", op.Problem != null && op.Problem.Contains("が無い"), op.Problem);
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを受け取る", "folder");
            MeshFiles.Download(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), "C:\\Windows\\Temp", folder);
            Expect("受け取る: フォルダは断る", op.Problem != null && op.Problem.Contains("フォルダ"), op.Problem);

            // 送る
            var data = new byte[200003];
            new Random(5).NextBytes(data);
            var target = "C:\\Windows\\Temp\\" + name + "-送り.bin";
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", target);
            watch.Restart();
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), data, "local.bin", target, false);
            Expect("送る: 200KB を置き、端末で確かめて同じ", op.Problem == null && op.Output != null && op.Output.Contains("200003 バイト"), Short(op.Output ?? op.Problem, 300));
            Note("送る 200KB: " + watch.Elapsed.TotalSeconds.ToString("0.0") + " 秒");
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create()) hash = string.Concat(sha.ComputeHash(data).Select(b => b.ToString("X2")));
            var check = Run("powershell", "(Get-FileHash -LiteralPath '" + target + "' -Algorithm SHA256).Hash; @(Get-ChildItem C:\\Windows\\Temp -Filter '" + name + "-送り.bin.tsuzuri-*').Count -gt 0");
            Expect("送る: 端末のファイルの SHA-256 が同じで、書きかけは残らない", Out(check) != null && Out(check).Trim() == hash + "\nFalse", Short(Out(check)));

            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", target);
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), new byte[] { 1, 2, 3 }, "local.bin", target, false);
            Expect("送る: もうあれば、上書きを付けないと断る", op.Problem != null && op.Problem.Contains("もうある"), op.Problem);
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", target);
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), new byte[] { 1, 2, 3 }, "local.bin", target, true);
            check = Run("powershell", "(Get-Item -LiteralPath '" + target + "').Length");
            Expect("送る: 上書きを付ければ置き換える", op.Problem == null && Out(check) != null && Out(check).Trim() == "3", Short(op.Problem ?? Out(check)));
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", "nofolder");
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), new byte[] { 1 }, "local.bin", "C:\\tsuzuri-no-such-folder-9\\x.bin", false);
            Expect("送る: 置くフォルダが無ければ断る", op.Problem != null && op.Problem.Contains("フォルダが無い"), op.Problem);

            // 送っている途中でやめる（帳面の「停止」と同じ）: 書きかけを消す
            var large = new byte[3 * 1024 * 1024];
            new Random(6).NextBytes(large);
            var partial = "C:\\Windows\\Temp\\" + name + "-途中.bin";
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", partial);
            var stopAt = DateTime.Now.AddSeconds(4);
            var steps = 0;
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) =>
            {
                steps++;
                if (DateTime.Now > stopAt && !cleanup) { why = "試験でやめた"; return null; }
                return Step(op, script, asUser, cleanup, out why);
            }, large, "local.bin", partial, false);
            check = Run("powershell", "Test-Path -LiteralPath '" + partial + "'; @(Get-ChildItem C:\\Windows\\Temp -Filter '" + name + "-途中.bin.tsuzuri-*').Count -gt 0");
            Expect("送る: 途中でやめると、置かず、書きかけも消す", op.Problem != null && op.Problem.Contains("試験でやめた") && Out(check) != null && Out(check).Trim() == "False\nFalse", Short(op.Problem) + " / " + Short(Out(check)) + " / " + steps + " 回");

            // 2026-12-11 の別のスレッドのレビュー（本物の PowerShell での動き）
            // 上書きなし: 送っている間にほかが置いたファイルを置き換えない
            var race = "C:\\Windows\\Temp\\" + name + "-競り合い.bin";
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", race);
            var made = false;
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) =>
            {
                var output = Step(op, script, asUser, cleanup, out why);
                if (!made && script.Contains("[IO.SeekOrigin]::End")) { made = true; Run("powershell", "[IO.File]::WriteAllText('" + race + "','theirs')", 30); }
                return output;
            }, data, "local.bin", race, false);
            check = Run("powershell", "[IO.File]::ReadAllText('" + race + "'); @(Get-ChildItem C:\\Windows\\Temp -Filter '" + name + "-競り合い.bin.tsuzuri-*').Count");
            Expect("送る（上書きなし）: 送っている間にほかが置いたファイルは置き換えず、もうあると答え、書きかけも残さない", op.Problem != null && op.Problem.Contains("もうある") && Out(check) != null && Out(check).Trim() == "theirs\n0",
                   Short(op.Output ?? op.Problem) + " / " + Short(Out(check)));

            // 置く所をほかのプロセスが開いている: 置いたと答えない・置く所を変えない・書きかけを残さない
            var locked = "C:\\Windows\\Temp\\" + name + "-開いている.bin";
            Run("powershell", "[IO.File]::WriteAllText('" + locked + "','theirs'); Start-Process powershell -WindowStyle Hidden -ArgumentList '-NoProfile','-Command',\"`$f=[IO.File]::Open('" + locked + "','Open','Read','None'); Start-Sleep -Seconds 40\"; Start-Sleep -Seconds 3", 30);
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", locked);
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), data, "local.bin", locked, true);
            Thread.Sleep(42000 - 3000);
            check = Run("powershell", "[IO.File]::ReadAllText('" + locked + "'); @(Get-ChildItem C:\\Windows\\Temp -Filter '" + name + "-開いている.bin.tsuzuri-*').Count");
            Expect("送る: 置く所をほかが開いていて移せなければ、置いたと答えず、元のファイルを変えず、書きかけを残さない", op.Problem != null && op.Output == null && !op.Problem.Contains("形式") && Out(check) != null && Out(check).Trim() == "theirs\n0",
                   Short(op.Output ?? op.Problem) + " / " + Short(Out(check)));

            // 置く所の隣に、同じ名前の書きかけ（前の版の名前）があっても、中身を変えない
            var near = "C:\\Windows\\Temp\\" + name + "-隣.bin";
            Run("powershell", "[IO.File]::WriteAllText('" + near + ".tsuzuri-part','sentinel')", 30);
            op = MeshFiles.NewOperation(_device, "mesh-live", "ファイルを送る", near);
            MeshFiles.Upload(op, (string script, bool asUser, bool cleanup, out string why) => Step(op, script, asUser, cleanup, out why), data, "local.bin", near, false);
            check = Run("powershell", "[IO.File]::ReadAllText('" + near + ".tsuzuri-part'); (Get-Item -LiteralPath '" + near + "').Length");
            Expect("送る: 隣の同じ名前のファイル（….tsuzuri-part）の中身を変えない", op.Problem == null && Out(check) != null && Out(check).Trim() == "sentinel\n" + data.Length, Short(op.Problem) + " / " + Short(Out(check)));

            Run("powershell", "Remove-Item -LiteralPath '" + remote + "','" + empty + "','" + target + "','" + race + "','" + locked + "','" + near + "','" + near + ".tsuzuri-part' -Force -ErrorAction SilentlyContinue");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }
    }

    private static void Refusals(bool skipBadLogin)
    {
        var run = Run("sh", "echo x");
        Note("Windows の端末に sh: " + Short(run != null ? run.Problem ?? "出力 " + run.Output : "送れなかった"));
        Expect("Windows の端末に sh は動かない", run == null || run.Problem != null || Out(run).Trim().Length == 0);

        var ghost = new MeshDevice { Id = _device.Id + "0", Name = "no-such", Windows = true };
        run = Run("powershell", "'ghost'", 30, ghost);
        Note("無い端末: " + Short(run != null ? run.Problem ?? "出力 " + run.Output : "送れなかった"));
        Expect("無い端末には動かない（わけが届く）", run != null && run.Done && run.Problem != null);

        if (skipBadLogin) return;
        var wrong = new MeshAccount { Url = _account.Url, User = _account.User, Password = _account.Password + "-wrong", Pin = _account.Pin };
        string problem, fingerprint;
        var list = MeshClient.Devices(wrong, out problem, out fingerprint);
        Expect("違うパスワードは断られ、わけが分かる", list == null && problem != null && problem.Contains("ログインできなかった"), problem);
    }

    private static void CommandLog()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tsuzuri-mesh-live-log-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        try
        {
            var log = new MeshLog(folder);
            string problem, fingerprint;
            var id = log.BeforeSend("mesh-live", _account, _device, "powershell", "'logged-run'", out problem);
            Expect("記録: 送る前に書ける", id != null, problem);
            var run = MeshClient.Start(_account, _device, "powershell", "'logged-run'", "mesh-live", out problem, out fingerprint);
            if (run != null) run.Wait(TimeSpan.FromSeconds(60));
            if (id != null && run != null) log.Finished(id, run);
            var text = Directory.Exists(folder) ? string.Concat(Directory.GetFiles(folder).Select(File.ReadAllText)) : string.Empty;
            Expect("記録: コマンドと出力が残る", text.Contains("'logged-run'") && text.Split(new[] { "logged-run" }, StringSplitOptions.None).Length >= 3, text.Length + " 字");
            Expect("記録: パスワードは残らない", !text.Contains(_account.Password));
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }
    }

    /// <summary>端末に置いた .ps1（BOM の無い UTF-8。Claude の Write の形）を、決まりの書き方で動かして、日本語が化けないか。</summary>
    private static void PlacedScript()
    {
        var name = "C:\\Windows\\Temp\\tsuzuri-mesh-live-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".ps1";
        var write = Run("powershell", "[IO.File]::WriteAllText('" + name + "', \"'置いた台本の日本語'\", (New-Object Text.UTF8Encoding $false)); 'written'", 30);
        var same = Run("powershell", "& ([ScriptBlock]::Create([IO.File]::ReadAllText('" + name + "')))", 30);
        Expect("置いた .ps1（BOM 無しの UTF-8）を ScriptBlock で動かすと、日本語が化けない", Out(write) != null && Out(same) != null && Out(same).Trim() == "置いた台本の日本語", Short(Out(same) ?? (same != null ? same.Problem : null)));
        var other = Run("powershell", "powershell -NoProfile -ExecutionPolicy Bypass -File '" + name + "'", 30);
        Note("同じ .ps1 を powershell -File で動かしたとき: " + Short(Out(other)));
        Run("powershell", "Remove-Item -LiteralPath '" + name + "' -ErrorAction SilentlyContinue", 30);
    }

    private static void Stdin()
    {
        // 入力を待つコマンド（対話するシェルは無い）。端末がふさがったままにならないかを見る（最後に回す）
        var run = Run("powershell", "$x = Read-Host 'type'; \"got=[$x]\"", 30);
        Note("powershell の Read-Host: " + (run != null && run.Done ? Short(run.Output ?? run.Problem) + "（" + Seconds(run).ToString("0.0") + " 秒）" : "30 秒で済まない（入力を待ってふさがる）"));
        if (run != null && !run.Done) run.Abandon("試験");
        run = Run("cmd", "set /p X=type: & echo got=[%X%]", 30);
        Note("cmd の set /p: " + (run != null && run.Done ? Short(run.Output ?? run.Problem) + "（" + Seconds(run).ToString("0.0") + " 秒）" : "30 秒で済まない（入力を待ってふさがる）"));
        if (run != null && !run.Done) run.Abandon("試験");
        var after = Run("powershell", "'after-stdin'", 30);
        Expect("入力を待つコマンドのあとも、次を送れる", Out(after) != null && Out(after).Trim() == "after-stdin", Short(Out(after)) + " / " + (after != null ? after.Problem : null));
        // 止めた cmd のバッチファイルは finally が動かずに残る。次の cmd が動く前に消す
        var echo = Run("cmd", "echo cmd-after-cancel", 30);
        var left = Run("powershell", "@(Get-ChildItem (Join-Path $env:windir 'Temp') -Filter 'tsuzuri-*.cmd').Count", 30);
        Expect("止めた cmd のバッチファイルは、次の cmd で消え、残らない", Out(echo) != null && Out(echo).Trim() == "cmd-after-cancel" && Out(left) != null && Out(left).Trim() == "0", Short(Out(echo)) + " / " + Short(Out(left)));
    }
}
