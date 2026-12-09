using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;

namespace Tsuzuri.Capture
{
    /// <summary>「画面を渡す」で撮る画面（app.json の captureWindow に覚える）。番号が変わっても、アプリと題で探し直す。</summary>
    [DataContract]
    public sealed class CaptureWindow
    {
        /// <summary>Mac の画面の番号（CGWindowID）。アプリを起動し直すと変わる。</summary>
        [DataMember(Name = "id")]
        public long Id { get; set; }

        /// <summary>アプリの名前（Coherence の Windows の画面は Windows のアプリの名前）。</summary>
        [DataMember(Name = "owner")]
        public string Owner { get; set; }

        /// <summary>画面の題（撮ったとき・選んだときのもの）。</summary>
        [DataMember(Name = "title")]
        public string Title { get; set; }

        /// <summary>画面に出す名前（「アプリ — 題」。題が無ければアプリだけ）。</summary>
        public string Label
        {
            get
            {
                var owner = Owner ?? string.Empty;
                var title = Title ?? string.Empty;
                if (title.Length == 0 || title == owner) return owner;
                return owner + " — " + title;
            }
        }
    }

    /// <summary>
    /// Mac の画面を撮る（2026-12-03。SPEC 19章。利用者の希望: Mac のスクリーンショットを保存して貼るのが毎回面倒）。
    /// Tsuzuri は Parallels の Windows で動くので、Mac に常駐させた受け口（tools/mac-capture）に、共有フォルダのファイルで頼む。
    /// Coherence なら Windows のアプリの画面も Mac の画面として出ているので、Mac と Windows の画面を同じ一覧から選べる。
    /// 頼みと結果の形は tools/mac-capture/TsuzuriCapture.swift の頭を見る。画面にも Windows にも頼らない（tools/capture-check で確かめる）。
    /// </summary>
    public static class MacCapture
    {
        /// <summary>受け口のフォルダの標準（Parallels が Mac のホームを \\Mac\Home で見せるとき）。app.json の captureFolder で替えられる。</summary>
        public const string DefaultFolder = @"\\Mac\Home\Library\Application Support\TsuzuriCapture";

        /// <summary>受け口が動いているとみなす alive.txt の古さ（受け口は 2 秒ごとに書く）。</summary>
        private static readonly TimeSpan AliveLimit = TimeSpan.FromSeconds(15);

        /// <summary>受け口が動いているか。動いていなければ false と、利用者に見せるわけ。</summary>
        public static bool Alive(string folder, out string problem)
        {
            problem = null;
            try
            {
                var alive = Path.Combine(folder, "alive.txt");
                if (!Directory.Exists(folder) || !File.Exists(alive))
                {
                    problem = "Mac の受け口が見つからない（" + folder + "）。Mac で tools/mac-capture/install.sh を一度動かす";
                    return false;
                }
                // 時計が Mac と少しずれていても、書き直されていれば新しい
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(alive);
                if (age.Duration() > AliveLimit)
                {
                    problem = "Mac の受け口が止まっている（最後に動いたのは " + File.GetLastWriteTime(alive).ToString("M/d HH:mm") + "）。Mac にログインしているか、tools/mac-capture/install.sh を動かし直す";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                problem = "Mac の受け口のフォルダを読めない（" + folder + "。" + ex.Message + "）";
                return false;
            }
        }

        /// <summary>撮れる画面の一覧（前にあるものから）。読めなければ null と、わけ。</summary>
        public static List<CaptureWindow> List(string folder, TimeSpan timeout, out string problem)
        {
            if (!Alive(folder, out problem)) return null;
            var token = NewToken();
            string result;
            if (!Ask(folder, token, ".list.req", string.Empty, ".list.txt", timeout, out result, out problem)) return null;
            return ParseList(result);
        }

        /// <summary>
        /// 画面を撮って、saveTo に PNG を置く。撮れたら true と、撮った画面（番号・題は今のもの）。
        /// 撮れなければ false と、利用者に見せるわけ（何も置かない）。
        /// </summary>
        public static bool Shot(string folder, CaptureWindow target, string saveTo, TimeSpan timeout, out CaptureWindow shot, out string problem)
        {
            ShotResult result;
            var ok = Shot(folder, target, saveTo, null, true, timeout, out result, out problem);
            shot = result != null ? result.Window : null;
            return ok;
        }

        /// <summary>
        /// 画面を撮る。key があれば、同じ key で前に撮った絵と比べ、変わった所だけを置く・同じなら何も置かない（result.Kind が part・same。2026-12-09）。
        /// whole なら比べずに全体を置く（次に比べる「前の絵」にはなる）。古い受け口は比べないので、いつも全体。
        /// </summary>
        public static bool Shot(string folder, CaptureWindow target, string saveTo, string key, bool whole, TimeSpan timeout, out ShotResult result, out string problem)
        {
            result = null;
            if (target == null)
            {
                problem = "撮る画面を選んでいない";
                return false;
            }
            if (!Alive(folder, out problem)) return false;
            var token = NewToken();
            var request = target.Id + "\t" + Clean(target.Owner) + "\t" + Clean(target.Title) + (string.IsNullOrEmpty(key) ? string.Empty : "\t" + Clean(key) + (whole ? "\twhole" : string.Empty)) + "\n";
            string answer;
            if (!Ask(folder, token, ".shot.req", request, ".shot.txt", timeout, out answer, out problem)) return false;
            var parsed = ShotResult.Parse(answer, target);
            var image = Path.Combine(folder, token + ".png");
            if (parsed.Kind != ShotResult.Same)
            {
                try
                {
                    var directory = Path.GetDirectoryName(saveTo);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    File.Copy(image, saveTo, true);
                }
                catch (Exception ex)
                {
                    problem = "撮った画像を持ってこられなかった（" + ex.Message + "）";
                    TryDelete(image);
                    if (!string.IsNullOrEmpty(key)) Forget(folder, key, timeout);   // 渡せなかった絵を「前の絵」にしない
                    return false;
                }
            }
            TryDelete(image);
            result = parsed;
            return true;
        }

        /// <summary>key の「前の絵」を捨てさせる（撮ったが付けられなかったとき。次は全体を渡す）。</summary>
        public static void Forget(string folder, string key, TimeSpan timeout)
        {
            string answer, problem;
            Ask(folder, NewToken(), ".forget.req", Clean(key) + "\n", ".forget.txt", timeout, out answer, out problem);
        }

        /// <summary>受け口が、比べる・見張るを知っているか（alive.txt の 2 行目。古い受け口には無い）。</summary>
        public static bool CanWatch(string folder)
        {
            try
            {
                var lines = File.ReadAllText(Path.Combine(folder, "alive.txt"), Encoding.UTF8).Replace("\r\n", "\n").Split('\n');
                return lines.Length > 1 && (lines[1].Trim() == "v2" || lines[1].Trim() == "v3");
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>受け口が、操作（マウス・キーボード）を知っているか（alive.txt の 2 行目が v3）。</summary>
        public static bool CanAct(string folder)
        {
            try
            {
                var lines = File.ReadAllText(Path.Combine(folder, "alive.txt"), Encoding.UTF8).Replace("\r\n", "\n").Split('\n');
                return lines.Length > 1 && lines[1].Trim() == "v3";
            }
            catch (Exception)
            {
                return false;
            }
        }

        public const string OldHelperForAct = "Mac の受け口が古い（画面の操作を知らない）。Mac のターミナルで bash tools/mac-capture/install.sh を動かし直す";

        /// <summary>
        /// 画面を操作させ、そのあとの画面を撮らせる（2026-12-09）。act.IsLook なら、操作せずに今の画面の全体を撮る。
        /// できたら true と、操作の直前と比べた結果（全体・変わった所だけ・同じ）。same でなければ saveTo に絵を置く。
        /// できなければ false と、わけ（受け口が「何も操作していない」かどうかを言う）。
        /// </summary>
        public static bool Act(string folder, CaptureWindow target, ScreenAct act, string saveTo, TimeSpan timeout, out ShotResult result, out string problem)
        {
            result = null;
            if (target == null)
            {
                problem = "操作する画面を選んでいない";
                return false;
            }
            if (!Alive(folder, out problem)) return false;
            if (!CanAct(folder))
            {
                problem = OldHelperForAct;
                return false;
            }
            var token = NewToken();
            var request = target.Id + "\t" + Clean(target.Owner) + "\t" + Clean(target.Title) + "\t" + act.WaitMs + "\t" + act.SeenWidth + "\t" + act.SeenHeight + "\t" + (act.Whole ? "whole" : string.Empty) + "\t" + Clean(act.Owner) + "\n" + act.Line + "\n";
            string answer;
            if (!Ask(folder, token, ".act.req", request, ".act.txt", timeout + TimeSpan.FromMilliseconds(act.WaitMs + act.WorkMs + (act.IsLook ? 0 : 5000)), out answer, out problem))
            {
                // 頼みを取り下げられたか（受け口がまだ読んでいなかった）は分からない。操作したかもしれない、と言う
                if (problem != null && problem.Contains("応えなかった"))
                {
                    problem += "（操作したかどうか分からない。-Look で見直してから続ける）";
                    Unsee(folder, act.Owner);
                }
                return false;
            }
            var parsed = ShotResult.Parse(answer, target);
            var image = Path.Combine(folder, token + ".png");
            if (parsed.Kind != ShotResult.Same)
            {
                try
                {
                    var directory = Path.GetDirectoryName(saveTo);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    File.Copy(image, saveTo, true);
                    // 分けて置かれた切り出し: 1 つ目は <番号>.png、2 つ目からは <番号>.2.png…。持ってくる先は saveTo と、その名前に -2… を付けたもの
                    for (var index = 0; index < parsed.Pieces.Count; index++)
                    {
                        var to = index == 0 ? saveTo : Path.Combine(directory ?? string.Empty, Path.GetFileNameWithoutExtension(saveTo) + "-" + (index + 1) + Path.GetExtension(saveTo));
                        if (index > 0)
                        {
                            var from = Path.Combine(folder, token + "." + (index + 1) + ".png");
                            File.Copy(from, to, true);
                            TryDelete(from);
                        }
                        parsed.Pieces[index].Image = to;
                    }
                }
                catch (Exception ex)
                {
                    problem = (act.IsLook ? "撮った" : "操作はしたが、そのあとの") + "画像を持ってこられなかった（" + ex.Message + "）。-Look で見直してから続ける";
                    TryDelete(image);
                    for (var index = 1; index < parsed.Pieces.Count; index++) TryDelete(Path.Combine(folder, token + "." + (index + 1) + ".png"));
                    Unsee(folder, act.Owner);
                    return false;
                }
            }
            TryDelete(image);
            result = parsed;
            return true;
        }

        /// <summary>
        /// 「操作を許している」と受け口に知らせる（2026-12-09）。許している間、数秒ごとに beat を替えて書き直す。
        /// 受け口は、中身が変わるのを 15 秒より長く見ていなければ操作しない（Tsuzuri が落ちた・止めたあとに、残った頼みを実行しない。時計の違いに頼らない）。
        /// </summary>
        /// grant は、利用者が選ぶたびに替わる印（受け口は、許しごとに、範囲を決め直し、会話に渡した絵を捨てる）。range は、対象が範囲か（false なら、選んだウィンドウそのもの）。ownTitles は、Tsuzuri の今出ている窓の題（受け口は、その題の画面を押さない）。
        public static void AllowAct(string folder, long windowId, long beat, long grant = 0, IEnumerable<string> ownTitles = null, bool range = true)
        {
            var path = Path.Combine(folder, "act.allow");
            var temp = path + ".tmp";
            var text = new StringBuilder();
            text.Append(windowId.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(beat.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(grant.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(range ? "range" : "window").Append('\n');
            foreach (var title in ownTitles ?? new string[0])
            {
                var clean = Clean(title);
                if (clean.Length > 0) text.Append(clean).Append('\n');
            }
            File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        /// <summary>
        /// 操作の答えの絵を Claude に渡せなかった、と受け口に知らせる（答えは待たない）。
        /// 受け口は、その会話に最後に渡した絵を覚えていて、次の答えはそれと比べる。渡せなかった絵を「見た」ことにしない。
        /// </summary>
        public static void Unsee(string folder, string key)
        {
            try
            {
                var path = Path.Combine(folder, NewToken() + ".unsee.req");
                File.WriteAllText(path + ".tmp", Clean(key) + "\n", new UTF8Encoding(false));
                File.Move(path + ".tmp", path);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>操作の許しを切ったと受け口に知らせる（打っている途中の文字も、ここで止まる）。</summary>
        public static void DisallowAct(string folder)
        {
            TryDelete(Path.Combine(folder, "act.allow"));
        }

        public const string OldHelper = "Mac の受け口が古い（画面の見張りを知らない）。Mac のターミナルで bash tools/mac-capture/install.sh を動かし直す";

        /// <summary>
        /// 見張りを始めさせる（2026-12-09）。始まれば true と、見張りの番号（WatchRead・WatchStop に渡す）・撮る画面。
        /// seconds が 0 なら、今の画面を 1 枚撮って済む。
        /// </summary>
        public static bool WatchStart(string folder, CaptureWindow target, int intervalMs, int seconds, int maxFrames, bool small, TimeSpan timeout, out string token, out CaptureWindow shot, out string problem)
        {
            token = null;
            shot = null;
            if (target == null)
            {
                problem = "撮る画面を選んでいない";
                return false;
            }
            if (!Alive(folder, out problem)) return false;
            if (!CanWatch(folder))
            {
                problem = OldHelper;
                return false;
            }
            var asked = NewToken();
            var request = target.Id + "\t" + Clean(target.Owner) + "\t" + Clean(target.Title) + "\t" + intervalMs + "\t" + seconds + "\t" + maxFrames + "\t" + (small ? "1" : "0") + "\n";
            string answer;
            if (!Ask(folder, asked, ".watch.req", request, ".watch.txt", timeout, out answer, out problem))
            {
                // 応えを待ちきれなかっただけで、受け口は頼みを受けて始めているかもしれない。誰も知らない見張りを残さないよう、止めさせる
                WatchStop(folder, asked, TimeSpan.FromSeconds(2));
                return false;
            }
            var list = ParseList(answer);
            shot = list.Count > 0 ? list[0] : target;
            token = asked;
            return true;
        }

        /// <summary>見張りのフォルダ（コマの絵がある）。</summary>
        public static string WatchFolder(string folder, string token)
        {
            return Path.Combine(folder, "watch-" + token);
        }

        /// <summary>見張りの今の様子を読む。まだ読めない・書き換えの最中なら null（次で読む）。</summary>
        public static WatchState WatchRead(string folder, string token)
        {
            try
            {
                var directory = WatchFolder(folder, token);
                var state = Path.Combine(directory, "state.txt");
                var log = Path.Combine(directory, "log.txt");
                if (!File.Exists(state) || !File.Exists(log)) return null;
                return WatchState.Parse(File.ReadAllText(state, Encoding.UTF8), File.ReadAllText(log, Encoding.UTF8));
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>見張りを止める頼みを置くだけ（答えを待たない。終えるとき）。</summary>
        public static void WatchStopNoWait(string folder, string token)
        {
            try
            {
                var path = Path.Combine(folder, NewToken() + ".stop.req");
                File.WriteAllText(path + ".tmp", token + "\n", new UTF8Encoding(false));
                File.Move(path + ".tmp", path);
            }
            catch (Exception)
            {
                // 届かなくても、受け口が頼んだ長さで止める
            }
        }

        /// <summary>見張りを止めさせる。受け口が応えれば true。</summary>
        public static bool WatchStop(string folder, string token, TimeSpan timeout)
        {
            string answer, problem;
            return Ask(folder, NewToken(), ".stop.req", token + "\n", ".stop.txt", timeout, out answer, out problem);
        }

        /// <summary>一覧の行（「番号\tアプリ\t題\t…」）を読む。読めない行は飛ばす。</summary>
        public static List<CaptureWindow> ParseList(string text)
        {
            var list = new List<CaptureWindow>();
            foreach (var line in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                var parts = line.Split('\t');
                long id;
                if (parts.Length < 2 || !long.TryParse(parts[0], out id)) continue;
                list.Add(new CaptureWindow { Id = id, Owner = parts[1].Trim(), Title = parts.Length > 2 ? parts[2].Trim() : string.Empty });
            }
            return list;
        }

        /// <summary>
        /// 頼みを書いて、結果（answer）か、わけ（.error.txt）を待つ。結果のファイルは読んだら消す。
        /// 時間内に来なければ頼みを消して false（受け口が後から結果を書いても、5 分で受け口が消す）。
        /// </summary>
        private static bool Ask(string folder, string token, string requestSuffix, string request, string answerSuffix, TimeSpan timeout, out string answer, out string problem)
        {
            answer = null;
            problem = null;
            var requestPath = Path.Combine(folder, token + requestSuffix);
            var answerPath = Path.Combine(folder, token + answerSuffix);
            var errorPath = Path.Combine(folder, token + ".error.txt");
            try
            {
                // 書きかけを受け口が読まないよう、別の名前で書いてから替える
                var temp = requestPath + ".tmp";
                File.WriteAllText(temp, request, new UTF8Encoding(false));
                File.Move(temp, requestPath);
            }
            catch (Exception ex)
            {
                problem = "Mac の受け口に頼めなかった（" + ex.Message + "）";
                return false;
            }
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                Thread.Sleep(100);
                try
                {
                    if (File.Exists(errorPath))
                    {
                        problem = File.ReadAllText(errorPath, Encoding.UTF8).Trim();
                        TryDelete(errorPath);
                        if (problem.Length == 0) problem = "Mac の受け口が断った（わけは無し）";
                        return false;
                    }
                    if (File.Exists(answerPath))
                    {
                        answer = File.ReadAllText(answerPath, Encoding.UTF8);
                        TryDelete(answerPath);
                        return true;
                    }
                }
                catch (IOException)
                {
                    // 名前を替えている最中など。次で読む
                }
                catch (UnauthorizedAccessException)
                {
                    // 同じ
                }
            }
            TryDelete(requestPath);
            problem = "Mac の受け口が " + (int)timeout.TotalSeconds + " 秒のうちに応えなかった";
            return false;
        }

        private static string NewToken()
        {
            return DateTime.Now.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        private static string Clean(string text)
        {
            return (text ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // 受け口が 5 分で消す
            }
        }

        /// <summary>撮った画像を置く所の古いもの（3 日より前）を消す。</summary>
        public static void Sweep(string captures)
        {
            try
            {
                if (!Directory.Exists(captures)) return;
                var old = DateTime.Now.AddDays(-3);
                foreach (var file in Directory.GetFiles(captures, "screen-*.png").Concat(Directory.GetFiles(captures, "act-*.png")).Where(file => File.GetLastWriteTime(file) < old)) TryDelete(file);
                // 見張りのコマ（watch-日時 のフォルダ）
                foreach (var directory in Directory.GetDirectories(captures, "watch-*").Where(directory => Directory.GetLastWriteTime(directory) < old))
                {
                    try
                    {
                        Directory.Delete(directory, true);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
                // 消せなくても続ける
            }
        }
    }
}
