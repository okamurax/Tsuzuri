using System;
using System.Collections.Generic;
using System.IO;

namespace Tsuzuri
{
    /// <summary>
    /// ファイラーの 2 つの列の間のコピーと移動（2026-12-16。SPEC 9章）。画面に頼らない（tools/transfer-check.sh で確かめる）。
    ///
    /// 決まり:
    /// ・上書きは決してしない。移し先に同じ名前があれば、番号を付けた名前（「名前 2.txt」）で置く（置く前に、呼ぶ側が利用者に尋ねる）。
    /// ・フォルダを自分自身・自分の中へは移さない・コピーしない（断る）。
    /// ・元と同じフォルダへの移動は、何もしない（黙って飛ばす）。同じフォルダへのコピーは、番号を付けた写しになる。
    /// ・文書に添付フォルダ（.ファイル名）があれば、一緒に運ぶ（companionOf。文書だけ運ぶと、本文の図や添付が切れる）。
    ///   移し先に同じ名前の添付フォルダがあれば、文書ごと番号を付ける（ほかの文書の添付と混ぜない）。
    /// ・失敗しても、元のものは残す（移動で消すのは、全部を写し終えたあと）。
    /// ・別のドライブへのフォルダの移動は、写してから元を消す。消すのは写したものだけ（写している間に元に足されたものは消さず、残っていると知らせる）。
    ///   同じドライブの中の移動ができなかったとき（中のファイルをほかのアプリが開いているなど）は、写す道に落ちずに、できなかったとして元を残す。
    /// </summary>
    public static class FileTransfer
    {
        /// <summary>1 つを運ぶ予定。</summary>
        public sealed class Step
        {
            /// <summary>元の場所。</summary>
            public string From;

            /// <summary>元の名前。</summary>
            public string Name;

            /// <summary>置く場所（同じ名前があったときは、番号を付けた名前）。断る・飛ばすものは null。</summary>
            public string To;

            public bool IsFolder;

            /// <summary>移し先に同じ名前があった（To は番号を付けた名前）。</summary>
            public bool Conflict;

            /// <summary>何もしない（元と同じフォルダへの移動）。</summary>
            public bool Skip;

            /// <summary>断るわけ（運ばない）。無ければ null。</summary>
            public string Refusal;

            /// <summary>一緒に運ぶ添付フォルダ（元と先）。無ければ null。</summary>
            public string CompanionFrom;
            public string CompanionTo;

            /// <summary>運び終えた。</summary>
            public bool Done;

            /// <summary>運べなかったわけ。無ければ null。</summary>
            public string Error;

            /// <summary>運び終えたが、知らせること（移動で、先に全部を写したが、元を消し切れなかった）。無ければ null。</summary>
            public string Warning;
        }

        /// <summary>
        /// 運ぶ予定を作る（ファイルには触らず、あるかどうかを見るだけ）。
        /// </summary>
        /// <param name="sources">運ぶもの（ファイル・フォルダ）。</param>
        /// <param name="destination">移し先のフォルダ。</param>
        /// <param name="move">移動なら true、コピーなら false。</param>
        /// <param name="companionOf">そのパスの文書の添付フォルダのパスを返す（文書でなければ null。あるかどうかはここで見る）。要らなければ null。</param>
        public static List<Step> Plan(IEnumerable<string> sources, string destination, bool move, Func<string, string> companionOf)
        {
            var steps = new List<Step>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // この回で置くことにした名前（添付フォルダも）
            var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in sources) all.Add(Trim(source));

            // 文書とその添付フォルダを両方選んでいたら、添付フォルダは文書に連れて行かせる（別々に名前を決めると、同じ名前があったときに
            // 文書だけ番号が付き、添付が移し先のほかの文書に付く。2026-12-16 のレビュー）
            var carried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (companionOf != null)
            {
                foreach (var source in all)
                {
                    if (!File.Exists(source)) continue;
                    var attached = companionOf(source);
                    if (attached != null && all.Contains(Trim(attached)) && Directory.Exists(attached)) carried.Add(Trim(attached));
                }
            }

            foreach (var source in all)
            {
                if (carried.Contains(source)) continue;

                var step = new Step { From = source, Name = Path.GetFileName(source) };
                steps.Add(step);

                step.IsFolder = Directory.Exists(source);
                if (!step.IsFolder && !File.Exists(source))
                {
                    step.Refusal = "見つかりません";
                    continue;
                }
                if (string.IsNullOrEmpty(step.Name))
                {
                    step.Refusal = "ドライブそのものは運べません";
                    continue;
                }
                if (step.IsFolder && IsSameOrInside(destination, source))
                {
                    step.Refusal = "フォルダを、そのフォルダ自身の中へは" + (move ? "移せません" : "コピーできません");
                    continue;
                }
                if (move && Same(Path.GetDirectoryName(source), destination))
                {
                    step.Skip = true;
                    continue;
                }

                // 添付フォルダ（あれば連れて行く）
                var companion = !step.IsFolder && companionOf != null ? companionOf(source) : null;
                if (companion != null && !Directory.Exists(companion)) companion = null;
                step.CompanionFrom = companion;

                var name = step.Name;
                if (!Free(destination, name, companion != null ? companionOf : null, taken))
                {
                    step.Conflict = true;
                    name = NumberedName(step.Name, step.IsFolder, candidate => Free(destination, candidate, companion != null ? companionOf : null, taken));
                }
                step.To = Path.Combine(destination, name);
                taken.Add(name);
                if (companion != null)
                {
                    step.CompanionTo = companionOf(step.To);
                    taken.Add(Path.GetFileName(step.CompanionTo));
                }
            }

            return steps;
        }

        /// <summary>その名前（と、連れて行く添付フォルダの名前）が移し先で空いているか。</summary>
        private static bool Free(string destination, string name, Func<string, string> companionOf, HashSet<string> taken)
        {
            if (taken.Contains(name)) return false;
            var path = Path.Combine(destination, name);
            if (File.Exists(path) || Directory.Exists(path)) return false;
            if (companionOf == null) return true;

            var companion = companionOf(path);
            if (companion == null) return true;
            return !taken.Contains(Path.GetFileName(companion)) && !File.Exists(companion) && !Directory.Exists(companion);
        }

        /// <summary>
        /// 番号を付けた名前（「写真.jpg」→「写真 2.jpg」「写真 3.jpg」…。拡張子の無いもの・フォルダは「名前 2」）。空いている最初のものを返す。
        /// </summary>
        public static string NumberedName(string name, bool isFolder, Func<string, bool> free)
        {
            // 「.」で始まる名前（.gitignore など）とフォルダは、全体を名前として扱う（拡張子で分けない）
            var extension = isFolder || name.LastIndexOf('.') <= 0 ? string.Empty : Path.GetExtension(name);
            var stem = name.Substring(0, name.Length - extension.Length);
            for (var number = 2; ; number++)
            {
                var candidate = stem + " " + number + extension;
                if (free(candidate)) return candidate;
            }
        }

        /// <summary>
        /// 予定のとおりに運ぶ（裏のスレッドで呼べる）。1 つずつ、できたら Done、できなければ Error を入れる。断る・飛ばすものには触らない。
        /// </summary>
        public static void Run(List<Step> steps, bool move)
        {
            foreach (var step in steps)
            {
                if (step.Refusal != null || step.Skip || step.To == null) continue;
                try
                {
                    step.Warning = Carry(step.From, step.To, step.IsFolder, move);
                }
                catch (Exception ex)
                {
                    step.Error = ex.Message;
                    continue;
                }

                if (step.CompanionFrom != null)
                {
                    try
                    {
                        step.Warning = Carry(step.CompanionFrom, step.CompanionTo, true, move);
                    }
                    catch (Exception ex)
                    {
                        // 添付フォルダを運べなければ、文書も元に戻す（文書と添付を離さない）
                        step.Error = "添付フォルダ（" + Path.GetFileName(step.CompanionFrom) + "）を" + (move ? "移せ" : "コピーでき") + "なかったので、文書も"
                            + (move ? "元に戻しました" : "コピーしませんでした") + ": " + ex.Message;
                        try
                        {
                            if (move) File.Move(step.To, step.From);
                            else File.Delete(step.To);   // いま自分で置いた写し（上書きしていないので、ほかのものは消えない）
                        }
                        catch (Exception back)
                        {
                            step.Error = "添付フォルダ（" + Path.GetFileName(step.CompanionFrom) + "）を" + (move ? "移せ" : "コピーでき") + "ず、文書だけ「"
                                + step.To + "」に" + (move ? "移っています" : "コピーされています") + "（元に戻せませんでした: " + back.Message + "）: " + ex.Message;
                        }
                        continue;
                    }
                }

                step.Done = true;
            }
        }

        /// <summary>試験用: 別のドライブへの移動として扱うか（Mac の試験では、ドライブが 1 つしか無い）。</summary>
        public static Func<string, string, bool> TestOtherDrive;

        /// <summary>試験用: フォルダを写し終えてから、元を消す前に呼ぶ（その間に元へ足されたものを消さないかを見る）。</summary>
        public static Action TestAfterCopy;

        /// <summary>
        /// 1 つを運ぶ。置く場所にもうあれば例外（上書きしない）。運べたが知らせることがあれば、その文を返す（無ければ null）。
        /// </summary>
        private static string Carry(string from, string to, bool isFolder, bool move)
        {
            if (File.Exists(to) || Directory.Exists(to)) throw new IOException("同じ名前のものがもうあります: " + Path.GetFileName(to));

            if (!isFolder)
            {
                if (move) File.Move(from, to);   // 別のドライブへは、写してから元を消す（.NET がそうする）。上書きはしない
                else File.Copy(from, to, false);
                return null;
            }

            if (!move)
            {
                CopyFolder(from, to, null);
                return null;
            }

            // 同じドライブの中は、名前の付け替えで動かす。できなければ（中のファイルをほかのアプリが開いているなど）、できなかったとして元を残す
            // （写す道に落ちると、写したあとで元を消し切れず、元が半分消えた形になる。2026-12-16 のレビュー）
            if (!OtherDrive(from, to))
            {
                Directory.Move(from, to);
                return null;
            }

            // 別のドライブへは Directory.Move で動かせない。写してから、写したものだけを元から消す
            var copied = new List<string>();
            CopyFolder(from, to, copied);
            var hook = TestAfterCopy;
            if (hook != null) hook();
            return RemoveCopied(from, copied)
                ? null
                : "「" + Path.GetFileName(to) + "」は先に全部を写しましたが、元のフォルダを消し切れませんでした（写している間に増えたもの・ほかのアプリが開いているものが、元に残っています）";
        }

        /// <summary>元と先が別のドライブ（別の共有）か。</summary>
        private static bool OtherDrive(string from, string to)
        {
            var test = TestOtherDrive;
            if (test != null) return test(from, to);
            return !string.Equals(Path.GetPathRoot(Path.GetFullPath(from)), Path.GetPathRoot(Path.GetFullPath(to)), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 写したファイルだけを元から消し、空になったフォルダを下から消す（中身ごとは消さない。写していないものが残っていれば、そのフォルダは残る）。
        /// 全部消せたら true。
        /// </summary>
        private static bool RemoveCopied(string from, List<string> copied)
        {
            var clean = true;
            foreach (var file in copied)
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);   // 読み取り専用でも消せるように
                    File.Delete(file);
                }
                catch (Exception)
                {
                    clean = false;
                }
            }
            return RemoveEmpty(from) && clean;
        }

        /// <summary>空のフォルダを下から消す。中身が残っていて消せなければ false。</summary>
        private static bool RemoveEmpty(string folder)
        {
            var clean = true;
            try
            {
                foreach (var inner in Directory.GetDirectories(folder))
                {
                    if (!RemoveEmpty(inner)) clean = false;
                }
                Directory.Delete(folder);   // 空でなければ例外（消さない）
            }
            catch (Exception)
            {
                return false;
            }
            return clean;
        }

        /// <summary>
        /// フォルダを中身ごと写す。途中で失敗したら、写しかけ（いま自分で作ったもの）を消してから例外。copied があれば、写した元のファイルを入れる。
        /// </summary>
        private static void CopyFolder(string from, string to, List<string> copied)
        {
            // 先がもうあれば混ぜない（確かめてから作るまでの間にできたものも、後始末で消さないように、ここでもう一度見る）
            if (Directory.Exists(to) || File.Exists(to)) throw new IOException("同じ名前のものがもうあります: " + Path.GetFileName(to));
            Directory.CreateDirectory(to);
            try
            {
                CopyTree(from, to, copied);
            }
            catch (Exception)
            {
                try
                {
                    if (Directory.Exists(to)) Directory.Delete(to, true);
                }
                catch (Exception)
                {
                    // 消せなければ残る（元はそのまま）
                }
                throw;
            }
        }

        private static void CopyTree(string from, string to, List<string> copied)
        {
            Directory.CreateDirectory(to);
            var info = new DirectoryInfo(from);
            foreach (var file in info.GetFiles())
            {
                file.CopyTo(Path.Combine(to, file.Name), false);
                if (copied != null) copied.Add(file.FullName);
            }
            foreach (var folder in info.GetDirectories()) CopyTree(folder.FullName, Path.Combine(to, folder.Name), copied);
        }

        private static string Trim(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length == 0 || trimmed.EndsWith(":", StringComparison.Ordinal) ? path : trimmed;   // ドライブの根（C:\）・/ はそのまま
        }

        private static bool Same(string a, string b)
        {
            return string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>path が folder そのものか、その中か。</summary>
        private static bool IsSameOrInside(string path, string folder)
        {
            var inner = Trim(path);
            var outer = Trim(folder);
            if (string.Equals(inner, outer, StringComparison.OrdinalIgnoreCase)) return true;
            return inner.StartsWith(outer + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || inner.StartsWith(outer + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }
}
