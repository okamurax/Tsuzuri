using System;
using System.Collections.Generic;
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
                    problem = "Mac の受け口が見つからない（" + folder + "）。Mac で tools/mac-capture/install.sh を一度動かす（README の「画面を渡す」）";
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
            shot = null;
            if (target == null)
            {
                problem = "撮る画面を選んでいない";
                return false;
            }
            if (!Alive(folder, out problem)) return false;
            var token = NewToken();
            var request = target.Id + "\t" + Clean(target.Owner) + "\t" + Clean(target.Title) + "\n";
            string result;
            if (!Ask(folder, token, ".shot.req", request, ".shot.txt", timeout, out result, out problem)) return false;
            var image = Path.Combine(folder, token + ".png");
            try
            {
                var directory = Path.GetDirectoryName(saveTo);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.Copy(image, saveTo, true);
            }
            catch (Exception ex)
            {
                problem = "撮った画像を持ってこられなかった（" + ex.Message + "）";
                return false;
            }
            finally
            {
                TryDelete(image);
            }
            var list = ParseList(result);
            shot = list.Count > 0 ? list[0] : target;
            return true;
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
                foreach (var file in Directory.GetFiles(captures, "screen-*.png").Where(file => File.GetLastWriteTime(file) < old)) TryDelete(file);
            }
            catch (Exception)
            {
                // 消せなくても続ける
            }
        }
    }
}
