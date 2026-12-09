using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Tsuzuri.Capture;

// 「キャプチャ画像を添付」の比べ方と、画面の見張りの確かめ（2026-12-09）。受け口を TSUZURI_CAPTURE_FAKE で動かし、ここで書いた絵（screen.png）を画面として撮らせる。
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

        // ---- 「キャプチャ画像を添付」: 前に渡した絵と比べる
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
        expect("大きい絵は長い辺を 1568 に縮める（鍵なしは今までどおり全体）", ok && Size(save) == "1568x980", problem ?? Size(save));

        // ---- 見張り
        Paint(800, 600);
        string token;
        // 許しの知らせが無ければ、録画も断る（範囲かウィンドウか分からないまま、黙ってウィンドウだけを撮らない。2026-12-09 の見直し）
        MacCapture.DisallowAct(folder);
        Thread.Sleep(600);
        ok = MacCapture.WatchStart(folder, target, 200, 0, 40, false, timeout, out token, out shot, out problem);
        expect("許しの知らせが無ければ、録画も断る", !ok && problem != null && problem.Contains("許していない"), problem);
        // ここからの見張りの試験は、本物の Tsuzuri と同じく、ウィンドウで選んだ許しを知らせ続けながら頼む
        var watchBeating = true;
        long watchBeat = 0;
        var watchBeater = new Thread(() =>
        {
            while (watchBeating)
            {
                try { MacCapture.AllowAct(folder, target.Id, ++watchBeat, 1, null, false); } catch (IOException) { }
                Thread.Sleep(300);
            }
        }) { IsBackground = true };
        watchBeater.Start();
        Thread.Sleep(900);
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

        // 離れた 2 か所が変わったコマは、囲む大きな四角 1 枚でなく、固まりごとの小さな絵に分ける（利用者の考え: Claude とやりとりする絵は、見張りも操作も分ける）
        Paint(800, 600);
        ok = MacCapture.WatchStart(folder, target, 200, 30, 40, false, timeout, out token, out shot, out problem);
        Thread.Sleep(500);
        Paint(800, 600, new[] { 700, 40, 50, 50 }, new[] { 40, 500, 50, 50 });
        Thread.Sleep(700);
        MacCapture.WatchStop(folder, token, timeout);
        state = Wait(folder, token, 3);
        var split = state != null ? state.Find(2) : null;
        var splitFolder = MacCapture.WatchFolder(folder, token);
        expect("見張りのコマも、離れた変化は分けて置く", ok && split != null && split.HasPart && split.Pieces.Count == 2
            && split.Pieces[0].X >= 600 && split.Pieces[0].Y <= 40 && split.Pieces[1].X <= 40 && split.Pieces[1].Y >= 400 && split.Pieces.All(piece => piece.Width < 200 && piece.Height < 200)
            && Size(Path.Combine(splitFolder, split.PieceFile(0))) == split.Pieces[0].Width + "x" + split.Pieces[0].Height && Size(Path.Combine(splitFolder, split.PieceFile(1))) == split.Pieces[1].Width + "x" + split.Pieces[1].Height
            && Size(Path.Combine(splitFolder, split.WholeFile)) == "800x600", Text(state));
        told = state != null ? state.Describe("Fake — Screen", 30, 200, 12) : string.Empty;
        expect("記録の文（分けたコマ）", split != null && told.Contains("コマ 2") && told.Contains("2 か所が変わった") && told.Contains("右上の ") && told.Contains("左下の ") && told.Contains("左から " + split.Pieces[1].X + "・上から " + split.Pieces[1].Y), told);
        File.Delete(Path.Combine(_fake, "screen.png"));   // 次の試験は、画面が無い所から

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

        // 見張りは、選んだ画面そのものだけ（同じアプリのほかの画面で代わりにしない。「キャプチャ画像を添付」は今までどおり代わりを撮る）
        var other = new CaptureWindow { Id = 9, Owner = "Fake", Title = "Other" };
        ok = MacCapture.WatchStart(folder, other, 200, 0, 40, false, timeout, out token, out shot, out problem);
        expect("見張りは、題の違う同じアプリの画面を代わりに撮らない", !ok && problem != null && problem.Contains("見つからない"), problem);
        ok = MacCapture.Shot(folder, other, save, timeout, out shot, out problem);
        expect("「キャプチャ画像を添付」は、同じアプリの画面を代わりに撮る（今までどおり）", ok && shot != null && shot.Title == "Screen", problem);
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

        watchBeating = false;
        watchBeater.Join();
        Act(folder, work, target, timeout, expect);
    }

    private static string B64(string text)
    {
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
    }

    /// <summary>operate.ps1 が送る 1 行を、タブで分けた形で作る（act→操作→会話→幅→高さ→待ち→全体→引数…）。</summary>
    private static string[] Ask(string kind, int width, int height, string wait, bool whole, params string[] rest)
    {
        return new[] { "act", kind, "talk", width.ToString(), height.ToString(), wait, whole ? "1" : "0" }.Concat(rest).ToArray();
    }

    private static string[] Log()
    {
        var path = Path.Combine(_fake, "acts.log");
        return File.Exists(path) ? File.ReadAllLines(path) : new string[0];
    }

    /// <summary>
    /// 画面の操作（2026-12-09）。偽の受け口は、マウスやキーボードを動かす代わりに、送るはずだったものを acts.log に書く
    /// （画面は左上が 100・50、大きさ 800×600 の所にある、とする）。頼みの読み方・位置の直し方・断り方・答えの形を見る。
    /// </summary>
    private static void Act(string folder, string work, CaptureWindow target, TimeSpan timeout, Action<string, bool, string> expect)
    {
        string problem;
        ShotResult result = null;
        var save = Path.Combine(work, "out", "act.png");
        File.Delete(Path.Combine(_fake, "acts.log"));
        Paint(800, 600);
        expect("偽の受け口は操作を知っている", MacCapture.CanAct(folder) && MacCapture.CanWatch(folder), null);

        // 許しの知らせ（act.allow）が無ければ、見るだけも断る。知らせ続けている間だけ応える
        MacCapture.DisallowAct(folder);
        Thread.Sleep(600);
        var first = ScreenAct.Parse(Ask("look", 0, 0, "", false), out problem);
        var refusedFirst = !MacCapture.Act(folder, target, first, save, timeout, out result, out problem);
        expect("許しの知らせが無ければ、見るだけも断る", refusedFirst && problem.Contains("許していない") && !File.Exists(save), problem);
        var beating = true;
        long beat = 0;
        long grant = 1;
        string[] titles = null;
        var ranged = true;
        var beater = new Thread(() =>
        {
            while (beating)
            {
                try { MacCapture.AllowAct(folder, target.Id, ++beat, grant, titles, ranged); } catch (IOException) { }
                Thread.Sleep(1000);
            }
        }) { IsBackground = true };
        beater.Start();
        Thread.Sleep(800);

        // 見るだけ: 操作せず、全体
        var look = ScreenAct.Parse(Ask("look", 0, 0, "", false), out problem);
        var ok = look != null && MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        expect("見るだけは全体を置き、何も送らない", ok && result.Kind == ShotResult.Whole && Size(save) == "800x600" && Log().Length == 0, problem);
        expect("見るだけの答えに、大きさと次の付け方がある", ok && look.Answer(result, save).Contains("全体（800×600）") && look.Answer(result, save).Contains("-Width 800 -Height 600") && look.Answer(result, save).Contains(save), ok ? look.Answer(result, save) : null);

        // クリック: 絵の画素を、画面の上の場所に直す
        File.Delete(save);
        var click = ScreenAct.Parse(Ask("click", 800, 600, "100", false, "400", "300", "left", "1", ""), out problem);
        ok = click != null && MacCapture.Act(folder, target, click, save, timeout, out result, out problem);
        expect("クリックは、画面の場所に直して送る", ok && Log().SequenceEqual(new[] { "click 500 350 left 1 0" }), string.Join(" | ", Log()));
        expect("変わらなければ same で、絵を置かない", ok && result.Kind == ShotResult.Same && !File.Exists(save) && click.Answer(result, null).Contains("変わっていない") && click.Answer(result, null).Contains("クリック（左から 400・上から 300）"), ok ? click.Answer(result, null) : problem);

        // 操作のあとで画面が変われば、変わった所だけ
        var changing = new Thread(() =>
        {
            Thread.Sleep(350);
            Paint(800, 600, new[] { 500, 400, 100, 40 });
        });
        var right = ScreenAct.Parse(Ask("click", 800, 600, "1500", false, "0", "599", "right", "1", "cmd+shift"), out problem);
        changing.Start();
        ok = right != null && MacCapture.Act(folder, target, right, save, timeout, out result, out problem);
        changing.Join();
        expect("右クリックと修飾キー", ok && Log().Last().StartsWith("click 100 649 right 1 ") && Log().Last() != "click 100 649 right 1 0", string.Join(" | ", Log()));
        expect("操作のあとに変わった所だけを置く", ok && result.Kind == ShotResult.Part && result.X <= 500 && result.Y <= 400 && Size(save) == result.Width + "x" + result.Height && right.Answer(result, save).Contains("左から " + result.X + "・上から " + result.Y), ok ? Kind(result) : problem);

        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("click", 800, 600, "0", true, "10", "10", "left", "2", ""), out problem), save, timeout, out result, out problem);
        expect("全体と頼めば全体（ダブルクリック）", ok && result.Kind == ShotResult.Whole && Size(save) == "800x600" && Log().Last() == "click 110 60 left 2 0", ok ? Kind(result) : problem);

        // 見たときと大きさが違えば、何も送らない
        var count = Log().Length;
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("click", 640, 480, "0", false, "10", "10", "left", "1", ""), out problem), save, timeout, out result, out problem);
        expect("大きさが違えば断り、何も送らない", !ok && problem.Contains("何も操作していない") && problem.Contains("800×600") && Log().Length == count, problem);

        // ほかの操作
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("drag", 800, 600, "0", false, "0", "0", "799", "599"), out problem), save, timeout, out result, out problem);
        expect("ドラッグ", ok && Log().Last() == "drag 100 50 899 649", string.Join(" | ", Log()));
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("scroll", 800, 600, "0", false, "400", "300", "0", "5"), out problem), save, timeout, out result, out problem);
        expect("スクロール", ok && Log().Last() == "scroll 500 350 0 5", string.Join(" | ", Log()));
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("move", 800, 600, "0", false, "400", "300"), out problem), save, timeout, out result, out problem);
        expect("動かす", ok && Log().Last() == "move 500 350", string.Join(" | ", Log()));
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("type", 0, 0, "0", false, B64("費用は $100\r\n次の行")), out problem), save, timeout, out result, out problem);
        expect("文字（改行は \\n にそろえる）", ok && Log().Last() == "type 費用は $100\\n次の行", string.Join(" | ", Log()));
        // 終わりの改行は Enter にしない（ファイルの終わりの改行で、フォームが送信されないように。見直しの指摘）
        var typed = ScreenAct.Parse(Ask("type", 0, 0, "0", false, B64("山田 太郎\r\n\n")), out problem);
        ok = typed != null && MacCapture.Act(folder, target, typed, save, timeout, out result, out problem);
        expect("打つ文字の終わりの改行は落とす", ok && Log().Last() == "type 山田 太郎", string.Join(" | ", Log()));
        expect("落としたことを答えに書く", ok && typed.Describe.Contains("終わりの改行は打っていない") && !typed.Describe.Contains("Enter として"), ok ? typed.Describe : problem);
        var lines = ScreenAct.Parse(Ask("type", 0, 0, "0", false, B64("1 行目\n2 行目\n3 行目")), out problem);
        expect("間の改行は Enter として押すと答えに書く", lines != null && lines.Describe.Contains("改行 2 個は Enter"), lines != null ? lines.Describe : problem);
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("key", 0, 0, "0", false, "Cmd+A"), out problem), save, timeout, out result, out problem);
        expect("キー", ok && Log().Last().StartsWith("key a ") && Log().Last() != "key a 0", string.Join(" | ", Log()));
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("key", 0, 0, "0", false, "enter"), out problem), save, timeout, out result, out problem);
        expect("修飾キーの無いキー", ok && Log().Last() == "key enter 0", string.Join(" | ", Log()));

        // 受け口が押さないキー
        count = Log().Length;
        foreach (var key in new[] { "cmd+q", "cmd+tab", "cmd+space", "alt+f4", "ctrl+left", "cmd+alt+esc" })
        {
            ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("key", 0, 0, "0", false, key), out problem), save, timeout, out result, out problem);
            expect("押さないキー " + key, !ok && problem.Contains("何も操作していない") && Log().Length == count, problem);
        }
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("key", 0, 0, "0", false, "hyper"), out problem), save, timeout, out result, out problem);
        expect("知らないキーは断る", !ok && problem.Contains("知らないキー") && Log().Length == count, problem);

        // 選んでいない画面は操作しない（題の違う同じアプリの画面を代わりにしない）
        var other = new CaptureWindow { Id = 9, Owner = "Fake", Title = "Other" };
        ok = MacCapture.Act(folder, other, click, save, timeout, out result, out problem);
        expect("許した番号でない画面は操作しない", !ok && problem.Contains("許していない") && Log().Length == count, problem);

        // 押す所の辺りが、最後に見た絵から変わっていたら、押さずに今の全体を返す（読み込みが済んで並びが動いた場面。見直しの指摘）
        Paint(800, 600);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        Paint(800, 600, new[] { 380, 280, 60, 40 });
        File.Delete(save);
        count = Log().Length;
        ok = MacCapture.Act(folder, target, click, save, timeout, out result, out problem);
        expect("押す所が変わっていたら、押さずに全体を返す", ok && result.Stale && result.Kind == ShotResult.Whole && Size(save) == "800x600" && Log().Length == count && click.Answer(result, save).Contains("何も操作していない") && click.Answer(result, save).Contains("位置を決め直して"), ok ? click.Answer(result, save) : problem);
        ok = MacCapture.Act(folder, target, click, save, timeout, out result, out problem);
        expect("返された全体を見たあとは、押せる", ok && !result.Stale && Log().Length == count + 1, ok ? Kind(result) : problem);
        // 離れた所だけが変わっていたら押す。答えには、その変化も入る（Claude はまだ見ていない）
        Paint(800, 600, new[] { 380, 280, 60, 40 }, new[] { 40, 40, 50, 50 });
        var far = ScreenAct.Parse(Ask("click", 800, 600, "100", false, "700", "500", "left", "1", ""), out problem);
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        expect("離れた所の変化では止めず、答えにその変化を入れる", ok && !result.Stale && result.Kind == ShotResult.Part && result.X <= 40 && result.Y <= 40 && Log().Length == count + 2 && far.Answer(result, save).Contains("最後に見た画面から変わった所だけ"), ok ? Kind(result) : problem);
        // 離れた 2 か所が変わっても（時計と回る印など）、押す所の辺りが同じなら押す（2 回目の見直しの指摘: 囲む四角で見ると、どこも押せなくなる）
        Paint(800, 600, new[] { 380, 280, 60, 40 }, new[] { 40, 40, 50, 50 }, new[] { 700, 40, 50, 50 }, new[] { 40, 500, 50, 50 });
        var middle = ScreenAct.Parse(Ask("click", 800, 600, "100", false, "400", "500", "left", "1", ""), out problem);
        ok = MacCapture.Act(folder, target, middle, save, timeout, out result, out problem);
        expect("離れた 2 か所の変化では止めない", ok && !result.Stale && Log().Length == count + 3, ok ? Kind(result) : problem);
        // 離れた所の変化は、囲む大きな四角 1 枚でなく、固まりごとの小さな画像に分けて渡す（利用者の考え: 精度もトークンも、そのほうがよい）
        var second = Path.Combine(Path.GetDirectoryName(save), "act-2.png");
        expect("離れた 2 か所の変化は、2 つに分けて置く", ok && result.Kind == ShotResult.Parts && result.Pieces.Count == 2
            && result.Pieces[0].Image == save && result.Pieces[1].Image == second && Size(save) == result.Pieces[0].Width + "x" + result.Pieces[0].Height && Size(second) == result.Pieces[1].Width + "x" + result.Pieces[1].Height
            && result.Pieces[0].X >= 600 && result.Pieces[0].Y <= 40 && result.Pieces[1].X <= 40 && result.Pieces[1].Y >= 400 && result.Pieces.All(piece => piece.Width < 200 && piece.Height < 200),
            ok ? Kind(result) + " " + string.Join(" | ", result.Pieces.Select(piece => piece.X + "," + piece.Y + " " + piece.Width + "x" + piece.Height)) : problem);
        expect("分けた画像の答えに、それぞれの場所とファイルがある", ok && middle.Answer(result, save).Contains("2 つに分けた画像") && middle.Answer(result, save).Contains(second) && middle.Answer(result, save).Contains("1) 左から " + result.Pieces[0].X) && middle.Answer(result, save).Contains("-Width 800 -Height 600"), ok ? middle.Answer(result, save) : problem);
        // 押す所の小さなボタンだけが変わっていたら、止める
        Paint(800, 600, new[] { 380, 280, 60, 40 }, new[] { 40, 40, 50, 50 }, new[] { 700, 40, 50, 50 }, new[] { 40, 500, 50, 50 }, new[] { 385, 485, 34, 34 });
        ok = MacCapture.Act(folder, target, middle, save, timeout, out result, out problem);
        expect("押す所の小さな変化で止める", ok && result.Stale && Log().Length == count + 3, ok ? Kind(result) : problem);
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        count = Log().Length - 2;
        // 絵を Claude に渡せなかった（Unsee）あとは、見たことにしない
        MacCapture.Unsee(folder, "talk");
        Thread.Sleep(600);
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        expect("絵を渡せなかったあとは、見直すまで位置のある操作を断る", !ok && problem.Contains("-Look") && Log().Length == count + 2, problem);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        // まだ見ていない会話は、キーも頼めない（ほかの会話が範囲を決めたあと、見ていない会話の初めての Enter を、そのまま押さない。見直しの指摘）
        var fresh = Ask("key", 0, 0, "0", false, "tab");
        fresh[2] = "fresh-talk";
        var keysBefore = Log().Length;
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(fresh, out problem), save, timeout, out result, out problem);
        expect("まだ見ていない会話は、キーも頼めない", !ok && problem.Contains("まだ見ていない") && problem.Contains("-Look") && Log().Length == keysBefore, ok ? Kind(result) : problem);
        count = Log().Length - 2;
        // まだ見ていない会話は、位置のある操作を頼めない
        var stranger = Ask("click", 800, 600, "100", false, "700", "500", "left", "1", "");
        stranger[2] = "another-talk";
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(stranger, out problem), save, timeout, out result, out problem);
        expect("まだ見ていない会話の、位置のある操作は断る", !ok && problem.Contains("-Look") && Log().Length == count + 2, problem);

        // 利用者が触っている間は操作しない
        File.WriteAllText(Path.Combine(_fake, "busy"), "");
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        File.Delete(Path.Combine(_fake, "busy"));
        expect("利用者が触っている間は操作しない", !ok && problem.Contains("利用者が今") && problem.Contains("何も操作していない") && Log().Length == count + 2, problem);

        // 文字の中のタブは Tab として
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("type", 0, 0, "0", false, B64("a\tb")), out problem), save, timeout, out result, out problem);
        expect("文字の中のタブ", ok && Log().Last() == "type a\\tb", string.Join(" | ", Log()));
        count = Log().Length;
        foreach (var key in new[] { "cmd+h", "cmd+m", "cmd+`", "f11", "shift+f11", "ctrl+alt+delete", "cmd+shift+q", "CMD+SHIFT+TAB", "ctrl+f2", "ctrl+f3", "cmd+shift+/", "alt+tab", "alt+space", "ctrl+esc", "ctrl+space", "cmd+alt+shift+backspace" })
        {
            ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("key", 0, 0, "0", false, key), out problem), save, timeout, out result, out problem);
            expect("押さないキー " + key, !ok && problem != null && problem.Contains("何も操作していない") && Log().Length == count, problem);
        }
        ok = MacCapture.Act(folder, target, ScreenAct.Parse(Ask("key", 0, 0, "0", false, "cmd+w"), out problem), save, timeout, out result, out problem);
        expect("タブや画面を閉じる cmd+w は押せる（頼まれた操作でありうる）", ok && Log().Length == count + 1, problem);
        count = Log().Length;

        // 利用者が選び直したあと（許しの印が替わった）は、見直すまで操作できない（範囲は、選んだときの場所で決め直してある。前の許しで見た絵の位置で押さない）
        grant = 2;
        Thread.Sleep(1400);
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        expect("選び直したあとの初めの操作は、見るまで断る", !ok && problem.Contains("まだ見ていない") && Log().Length == count, ok ? far.Answer(result, save) : problem);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        expect("選び直したあとの見るだけは、範囲の全体", ok && result.Kind == ShotResult.Whole && Size(save) == "800x600" && look.Answer(result, save).Contains("対象の範囲"), ok ? look.Answer(result, save) : problem);
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        expect("範囲を見たあとは、押せる", ok && Log().Length == count + 1, ok ? Kind(result) : problem);
        // ウィンドウで選んだ許し（対象は、そのウィンドウそのもの）: 同じく、見てから操作する。答えは「対象のウィンドウ」
        ranged = false;
        grant = 3;
        Thread.Sleep(1400);
        count = Log().Length;
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        expect("ウィンドウで選び直したあとも、見るまで断る", !ok && problem.Contains("まだ見ていない") && Log().Length == count, ok ? Kind(result) : problem);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        expect("ウィンドウで選んだときの見るだけ", ok && result.Kind == ShotResult.Whole && Size(save) == "800x600" && look.Answer(result, save, false).Contains("対象のウィンドウ「"), ok ? look.Answer(result, save, false) : problem);
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        expect("ウィンドウで選んだときも、見たあとは押せる", ok && Log().Length == count + 1, ok ? Kind(result) : problem);
        ranged = true;
        grant = 4;
        Thread.Sleep(1400);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        count = Log().Length;
        // Tsuzuri の今出ている窓と同じ題の画面は、受け口も断る
        titles = new[] { "セッション", "SCREEN" };
        Thread.Sleep(1400);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        expect("Tsuzuri の窓と同じ題の画面は、受け口も断る", !ok && problem.Contains("同じ題") && problem.Contains("何も操作していない"), problem);
        titles = null;
        Thread.Sleep(1400);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        expect("題が当たらなくなれば、また見られる", ok, problem);

        // 許しを切ったら、すぐ断る。許した番号が別の画面でも断る
        beating = false;
        beater.Join();
        MacCapture.AllowAct(folder, target.Id + 6, ++beat);
        Thread.Sleep(600);
        ok = MacCapture.Act(folder, target, far, save, timeout, out result, out problem);
        expect("許したのが別の番号の画面なら断る", !ok && problem.Contains("許していない") && Log().Length == count, problem);
        MacCapture.DisallowAct(folder);
        Thread.Sleep(600);
        ok = MacCapture.Act(folder, target, look, save, timeout, out result, out problem);
        expect("許しを切ったあとは、見るだけも断る", !ok && problem.Contains("許していない"), problem);

        // 頼みの読み方（送る前に断るもの）
        Func<string[], string> refused = fields =>
        {
            string why;
            return ScreenAct.Parse(fields, out why) == null ? why : null;
        };
        expect("位置のある操作は、見た絵の大きさが要る", (refused(Ask("click", 0, 0, "", false, "1", "1", "left", "1", "")) ?? "").Contains("-Width"), refused(Ask("click", 0, 0, "", false, "1", "1", "left", "1", "")));
        expect("画面の外の位置は断る", refused(Ask("click", 800, 600, "", false, "800", "1", "left", "1", "")) != null && refused(Ask("click", 800, 600, "", false, "1", "-1", "left", "1", "")) != null && refused(Ask("drag", 800, 600, "", false, "1", "1", "1", "600")) != null, null);
        expect("位置が数でなければ断る", refused(Ask("move", 800, 600, "", false, "a", "1")) != null && refused(Ask("move", 800, 600, "", false)) != null, null);
        expect("知らない修飾キー・回数は断る", refused(Ask("click", 800, 600, "", false, "1", "1", "left", "1", "win")) != null && refused(Ask("click", 800, 600, "", false, "1", "1", "left", "9", "")) != null, null);
        expect("待つ時間の外は断る", refused(Ask("look", 0, 0, "6000", false)) != null && refused(Ask("look", 0, 0, "x", false)) != null && refused(Ask("look", 0, 0, "5000", false)) == null, null);
        expect("量の無いスクロール・多すぎるスクロールは断る", refused(Ask("scroll", 800, 600, "", false, "1", "1", "0", "0")) != null && refused(Ask("scroll", 800, 600, "", false, "1", "1", "0", "51")) != null, null);
        expect("空の文字・長すぎる文字・制御文字は断る", refused(Ask("type", 0, 0, "", false, "")) != null && refused(Ask("type", 0, 0, "", false, B64(new string('x', ScreenAct.MaxText + 1)))) != null && refused(Ask("type", 0, 0, "", false, B64("a\u001bb"))) != null && refused(Ask("type", 0, 0, "", false, "###")) != null, null);
        expect("改行だけの文字は断る（Enter は -Key で）", (refused(Ask("type", 0, 0, "", false, B64("\n"))) ?? "").Contains("-Key enter"), refused(Ask("type", 0, 0, "", false, B64("\n"))));
        expect("改行とタブが多すぎる文字は断る", refused(Ask("type", 0, 0, "", false, B64(string.Join("\n", Enumerable.Repeat("x", ScreenAct.MaxTextKeys + 2))))) != null && refused(Ask("type", 0, 0, "", false, B64(string.Join("\n", Enumerable.Repeat("x", ScreenAct.MaxTextKeys + 1))))) == null, null);
        expect("キーの書き方", refused(Ask("key", 0, 0, "", false, "")) != null && refused(Ask("key", 0, 0, "", false, "cmd+")) != null && refused(Ask("key", 0, 0, "", false, "win+a")) != null && refused(Ask("key", 0, 0, "", false, "a b")) != null, null);
        var nobody = Ask("look", 0, 0, "", false);
        nobody[2] = "";
        expect("会話の印が無い頼みは断る", (refused(nobody) ?? "").Contains("どの会話"), refused(nobody));
        expect("知らない操作は断る", (refused(Ask("smash", 0, 0, "", false)) ?? "").Contains("知らない操作"), null);
        string name, mods;
        expect("キーと修飾キーに分ける", ScreenAct.SplitKey("Shift+Cmd+Tab", out name, out mods) && name == "tab" && mods == "cmd+shift" && ScreenAct.SplitKey("f5", out name, out mods) && name == "f5" && mods == "", name + " / " + mods);

        // 操作させない画面
        Func<string, string, bool> forbidden = (owner, title) => ScreenAct.Forbidden(new CaptureWindow { Id = 1, Owner = owner, Title = title }) != null;
        expect("Tsuzuri 自身の画面は操作させない", forbidden("Tsuzuri", "セッションの切り替え — Tsuzuri") && forbidden("Windows 11", "メモ.md — tsuzuri") && forbidden("TsuzuriCapture", ""), null);
        expect("設定の画面は操作させない", forbidden("システム設定", "プライバシーとセキュリティ") && forbidden("System Settings", "") && forbidden("設定", "ホーム"), null);
        expect("VM の全体・画面共有の画面は操作させない", forbidden("Parallels Desktop", "Windows 11") && forbidden("画面共有", "mac"), null);
        expect("Tsuzuri の今の窓と同じ題の画面は操作させない", ScreenAct.Forbidden(new CaptureWindow { Id = 1, Owner = "App", Title = "メールの設定" }, new[] { "セッション", " メールの設定 " }) != null && ScreenAct.Forbidden(new CaptureWindow { Id = 1, Owner = "App", Title = "" }, new[] { "" }) == null && ScreenAct.Forbidden(new CaptureWindow { Id = 1, Owner = "App", Title = "メールの設定の覚え書き" }, new[] { "メールの設定" }) == null, null);
        expect("ほかの画面は操作させる", !forbidden("Google Chrome", "example.com") && !forbidden("メモ", "設定の覚え書き") && ScreenAct.Forbidden(null) == null, null);

        // 古い受け口（操作を知らない）には頼まない
        var old = Path.Combine(work, "oldbox2");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "alive.txt"), "2026-12-09T00:00:00Z\nv2\n");
        ok = MacCapture.Act(old, target, click, save, timeout, out result, out problem);
        expect("古い受け口には操作を頼まず、入れ直しを伝える", !ok && problem == MacCapture.OldHelperForAct && MacCapture.CanWatch(old) && !Directory.GetFiles(old).Any(file => file.EndsWith(".req")), problem);
        expect("選んでいなければ断る", !MacCapture.Act(folder, null, click, save, timeout, out result, out problem), problem);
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
