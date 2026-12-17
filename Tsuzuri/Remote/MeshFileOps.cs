using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// ファイルの口の、端末を変える操作（作る・消す・名前を変える・写す・移す・送って置く）の決まり（2026-12-15 のレビューで MainWindow から分けた。画面に頼らず、試験で偽の端末に動かせる）。
    /// 決まり:
    /// ・端末のエージェントは、これらの頼みに結果を答えない。送ったあとで一覧を読み直し、「ある」「無い」「確かめられない」の 3 つに分けて見る。確かめられなければ、できたと答えない
    ///   （前は、一覧を読めなかったのを「無い」と同じに扱い、置けていない・移っていないのに「できた」と答えた）。
    /// ・端末を変える頼みは、送る直前にも許し（利用者が「停止」を押していない・その端末を外していない）を確かめる
    ///   （前は、つなぐときだけ確かめ、一覧を読んでいる間に止められても消す頼みを送った）。
    /// ・上書きは、前のファイルを別の名前に退かしてから置き、置いたものの中身（SHA-384）を確かめてから、退かしたものを消す。できなければ元の名前に戻し、
    ///   戻せたか分からなければ、退かしたものを残して、その名前を答える（前は、前のファイルを消してから名前を変え、変えられないと両方が消えた）。
    /// </summary>
    public static class MeshFileOps
    {
        public enum Seen
        {
            Present,
            Absent,
            /// <summary>一覧を読めなかった（つながりが切れた・答えが無い・フォルダを読めない）。あるとも無いとも言えない。</summary>
            Unknown,
        }

        /// <summary>その場所にあるかを、3 つに分けて見る。</summary>
        public static Seen Look(MeshTunnel tunnel, string folder, string name, bool windows, CancellationToken cancel, out MeshEntry entry, out string problem)
        {
            entry = MeshFileTunnel.Find(tunnel, folder, name, windows, cancel, out problem);
            if (entry != null) return Seen.Present;
            return problem == null ? Seen.Absent : Seen.Unknown;
        }

        private static Seen Look(MeshTunnel tunnel, string folder, string name, bool windows, CancellationToken cancel)
        {
            MeshEntry entry;
            string problem;
            return Look(tunnel, folder, name, windows, cancel, out entry, out problem);
        }

        private const string Stopped = "一覧を読んでいる間に、利用者が「停止」を押したか、その端末を外したか、頼みをやめたので、送らなかった";

        private const string Unsure = "頼みは送ったが、そうなったかを確かめられなかった";

        private static string Join(string folder, string name, bool windows)
        {
            var separator = windows ? "\\" : "/";
            return folder.EndsWith(separator, StringComparison.Ordinal) ? folder + name : folder + separator + name;
        }

        private static string Tag()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        /// <summary>
        /// 作る（mkdir）・消す（rm）・名前を変える（rename）・写す（copy）・移す（move）。できたら true。result に、答えの文。
        /// stillAllowed は、端末を変える頼みを送る直前に尋ねる（false なら送らない）。
        /// </summary>
        public static bool Quick(MeshTunnel tunnel, bool windows, string action, string path, string folder, string name, string second, bool flag,
                                 Func<bool> stillAllowed, CancellationToken cancel, out string result)
        {
            string problem;
            var shown = "「" + MeshClient.Outside(path) + "」";
            const string outside = "（場所と名前は、端末から届いた外の文）";
            Func<bool> go = () => !cancel.IsCancellationRequested && (stillAllowed == null || stillAllowed());
            MeshEntry before;
            if (Look(tunnel, folder, name, windows, cancel, out before, out problem) == Seen.Unknown)
            {
                result = "フォルダ「" + MeshClient.Outside(folder) + "」を読めなかった: " + problem + "（何もしていない）。";
                return false;
            }
            var reqid = "tsz" + Guid.NewGuid().ToString("N").Substring(0, 8);
            switch (action)
            {
                case "mkdir":
                {
                    if (before != null) { result = shown + "は、もうある（" + (before.Kind == 2 ? "フォルダ" : "ファイル") + "。何もしていない）" + outside + "。"; return before.Kind == 2; }
                    if (!go()) { result = Stopped + "（何もしていない）。"; return false; }
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "mkdir" }, { "reqid", reqid }, { "path", path } });
                    MeshEntry after;
                    var seen = Look(tunnel, folder, name, windows, cancel, out after, out problem);
                    if (seen == Seen.Unknown) { result = "フォルダ" + shown + "を作る" + Unsure + "（" + problem + "）。-Files ls で確かめる。"; return false; }
                    var made = seen == Seen.Present && after.Kind == 2;
                    result = made ? "フォルダ" + shown + "を作った" + outside + "。" : "フォルダ" + shown + "を作れなかった（作ったあとの一覧に無い。書く権限が無い、など）。";
                    return made;
                }
                case "rm":
                {
                    if (before == null) { result = shown + "は無い（何も消していない）" + outside + "。"; return false; }
                    if (!go()) { result = Stopped + "（何も消していない）。"; return false; }
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rm" }, { "reqid", reqid }, { "path", folder }, { "delfiles", new List<object> { before.Name } }, { "rec", flag } });
                    MeshEntry after;
                    var seen = Look(tunnel, folder, name, windows, cancel, out after, out problem);
                    if (seen == Seen.Unknown) { result = shown + "を消す頼みは送ったが、消えたかを確かめられなかった（" + problem + "）。-Files ls で確かめる。"; return false; }
                    result = seen == Seen.Absent ? (before.Kind == 2 ? "フォルダ" : "ファイル") + shown + "を消した" + (before.Kind == 2 && flag ? "（中身ごと）" : string.Empty) + outside + "。ごみ箱には入らない。"
                        : shown + "を消せなかった（まだある。" + (before.Kind == 2 && !flag ? "フォルダに中身がある（中身ごと消すのは -Recurse。頼まれているときだけ）・" : string.Empty) + "消す権限が無い・ほかのプログラムが開いている、など）。";
                    return seen == Seen.Absent;
                }
                case "rename":
                {
                    if (before == null) { result = shown + "は無い（何もしていない）" + outside + "。"; return false; }
                    MeshEntry taken;
                    var target = Look(tunnel, folder, second, windows, cancel, out taken, out problem);
                    if (target == Seen.Unknown) { result = "フォルダ「" + MeshClient.Outside(folder) + "」を読めなかった: " + problem + "（何もしていない）。"; return false; }
                    var sameEntry = taken != null && string.Equals(taken.Name, before.Name, StringComparison.Ordinal);
                    if (taken != null && !sameEntry) { result = "同じフォルダに「" + MeshClient.Outside(second) + "」がもうある（何もしていない）" + outside + "。"; return false; }
                    if (string.Equals(second, before.Name, StringComparison.Ordinal)) { result = shown + "は、もうその名前（何もしていない）。"; return true; }
                    if (!go()) { result = Stopped + "（何もしていない）。"; return false; }
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rename" }, { "reqid", reqid }, { "path", folder }, { "oldname", before.Name }, { "newname", second } });
                    // 新しい名前がそのままの字であり、前の名前がそのままの字では無い（大文字と小文字だけを変えたときも見分ける）
                    MeshEntry renamed, left;
                    var there = Look(tunnel, folder, second, false, cancel, out renamed, out problem);
                    var gone = there == Seen.Unknown ? Seen.Unknown : Look(tunnel, folder, before.Name, false, cancel, out left, out problem);
                    if (there == Seen.Unknown || gone == Seen.Unknown) { result = shown + "の名前を変える" + Unsure + "（" + problem + "）。-Files ls で確かめる。"; return false; }
                    var done = there == Seen.Present && gone == Seen.Absent;
                    result = done ? shown + "の名前を「" + MeshClient.Outside(second) + "」に変えた" + outside + "。" : shown + "の名前を変えられなかった（" + (there == Seen.Absent ? "変えたあとの一覧に無い" : "前の名前のものがまだある") + "。権限が無い・ほかのプログラムが開いている、など）。";
                    return done;
                }
                case "copy":
                case "move":
                {
                    if (before == null) { result = shown + "は無い（何もしていない）" + outside + "。"; return false; }
                    if (before.Kind != 3) { result = shown + "はフォルダ（ファイルの口の copy・move はファイルだけ。フォルダは、コマンド（-Run）で写す・移す。何もしていない）。"; return false; }
                    MeshEntry there;
                    var target = Look(tunnel, second, before.Name, windows, cancel, out there, out problem);
                    if (target == Seen.Unknown) { result = "先のフォルダ「" + MeshClient.Outside(second) + "」を読めなかった: " + problem + "（何もしていない）。"; return false; }
                    if (there != null) { result = "先のフォルダ「" + MeshClient.Outside(second) + "」に、同じ名前のものがもうある（上書きしない。何もしていない）" + outside + "。"; return false; }
                    // 元の中身のハッシュ（先のものと比べる。大きさが同じでも、中身が違えばできたとしない）
                    var sourceHash = MeshFileTunnel.Hash(tunnel, folder, before.Name, cancel, out problem);
                    if (sourceHash == null) { result = shown + "の中身を確かめられなかった: " + problem + "（何もしていない）。"; return false; }
                    if (!go()) { result = Stopped + "（何もしていない）。"; return false; }
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", action }, { "reqid", reqid }, { "scpath", folder }, { "dspath", second }, { "names", new List<object> { before.Name } } });
                    MeshEntry after, left = null;
                    var placed = Look(tunnel, second, before.Name, windows, cancel, out after, out problem);
                    if (placed == Seen.Unknown) { result = shown + "を" + (action == "copy" ? "写す" : "移す") + Unsure + "（" + problem + "）。-Files ls で、元と先のフォルダを確かめる。"; return false; }
                    if (placed == Seen.Absent) { result = shown + "を" + (action == "copy" ? "写せなかった" : "移せなかった") + "（先のフォルダに無い。権限が無い・空きが無い、など）。"; return false; }
                    var targetHash = MeshFileTunnel.Hash(tunnel, second, before.Name, cancel, out problem);
                    if (targetHash == null) { result = shown + "を" + (action == "copy" ? "写す" : "移す") + "頼みは送り、先のフォルダに同じ名前のものはあるが、中身が同じかを確かめられなかった（" + problem + "）。-Files ls で、元と先のフォルダを確かめる。"; return false; }
                    if (targetHash != sourceHash) { result = shown + "を" + (action == "copy" ? "写せなかった" : "移せなかった") + "（先のものの中身が元と違う。" + after.Size + " バイト。元は " + before.Size + " バイト）。"; return false; }
                    if (action == "move")
                    {
                        var source = Look(tunnel, folder, name, windows, cancel, out left, out problem);
                        if (source == Seen.Unknown) { result = shown + "を「" + MeshClient.Outside(second) + "」へ写した所までは確かめたが、元が消えたかを確かめられなかった（" + problem + "）。-Files ls で元のフォルダを確かめる。"; return false; }
                        if (source == Seen.Present) { result = shown + "を移せなかった（先のフォルダには同じ中身のものがあるが、元がまだ残っている。元を消す権限が無い・ほかのプログラムが開いている、など）。"; return false; }
                    }
                    result = shown + "を「" + MeshClient.Outside(second) + "」へ" + (action == "copy" ? "写した" : "移した") + "（" + before.Size + " バイト。中身は元と同じ）" + outside + "。";
                    return true;
                }
                default:
                    result = "知らない操作（何もしていない）。";
                    return false;
            }
        }

        /// <summary>
        /// このパソコンのファイルを、端末の folder の name に置く。置けたら true。result に、答えの文（「。」は付けない）。
        /// 書きかけの名前で送り、中身を確かめ、（上書きなら前のファイルを別の名前に退かして）名前を変え、置いたものの中身を確かめてから、退かしたものを消す。
        /// stillAllowed が false（利用者が「停止」を押した・その端末を外した）になったら、端末を変える新しい頼みは送らない（片付けも送らない）。
        /// ただし、前のファイルを退かしたあとは、置くか元に戻すかまでを続けて行う（前のファイルが元の名前に無いままで終わらないように）。
        /// </summary>
        public static bool Put(MeshTunnel tunnel, bool windows, string local, string folder, string name, bool overwrite,
                               Func<bool> stillAllowed, CancellationToken cancel, Action<long, long> progress, Func<string> whyCancelled, out string result)
        {
            string problem;
            Func<bool> allowed = () => stillAllowed == null || stillAllowed();
            Func<bool> go = () => !cancel.IsCancellationRequested && allowed();
            Func<string> stopped = () => (whyCancelled != null ? whyCancelled() : null) ?? "利用者が「停止」を押したか、その端末を外した";
            // 片付け・元に戻す・確かめは、頼みをやめた（cancel）あとでも行うので、やめる合図につながない
            var none = CancellationToken.None;
            MeshEntry existing;
            if (Look(tunnel, folder, name, windows, cancel, out existing, out problem) == Seen.Unknown)
            {
                result = "端末のフォルダ「" + MeshClient.Outside(folder) + "」を読めなかった: " + problem + "（何も送っていない）";
                return false;
            }
            if (existing != null && existing.Kind != 3)
            {
                result = "端末のその場所は、フォルダ（ファイルの名前まで書く。何も送っていない）";
                return false;
            }
            if (existing != null && !overwrite)
            {
                result = "端末のその場所に、もうファイルがある（" + existing.Size + " バイト。上書きしてよいと頼まれているときだけ -Overwrite を付ける。何も送っていない）";
                return false;
            }
            if (!go())
            {
                result = stopped() + "ので、送らなかった（何も送っていない）";
                return false;
            }
            var tag = Tag();
            var part = name + ".tsuzuri-" + tag + ".part";
            var target = MeshClient.Outside(Join(folder, name, windows));
            long size;
            string localHash;
            using (var stream = File.OpenRead(local))
            {
                size = stream.Length;
                localHash = MeshFileTunnel.Sha384(stream);
            }
            // 書きかけのファイルを消しに行く（許しが切れたあとは送らない）。消えたかを答えの文にする
            Func<string> cleanup = () =>
            {
                if (!allowed()) return "書きかけのファイル「" + MeshClient.Outside(part) + "」が端末に残っているかもしれない（許しが切れたので、消しに行っていない）";
                MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rm" }, { "reqid", "tszc" }, { "path", folder }, { "delfiles", new List<object> { part } }, { "rec", false } });
                var left = Look(tunnel, folder, part, windows, none);
                return left == Seen.Absent ? "書きかけのファイルは残っていない" : "書きかけのファイル「" + MeshClient.Outside(part) + "」が端末に残っているかもしれない（消しに行ったが、" + (left == Seen.Present ? "まだある" : "確かめられなかった") + "）";
            };
            if (!MeshFileTunnel.Upload(tunnel, local, folder, part, cancel, done => { if (progress != null) progress(done, size); }, out problem))
            {
                MeshFileTunnel.CancelUpload(tunnel);
                result = (cancel.IsCancellationRequested ? stopped() + "ので、送るのをやめた" : problem) + "（置いていない" + (existing != null ? "。前のファイルはそのまま" : string.Empty) + "。" + cleanup() + "）";
                return false;
            }
            if (progress != null) progress(size, size);
            var partHash = MeshFileTunnel.Hash(tunnel, folder, part, cancel, out problem);
            if (partHash != localHash)
            {
                result = (cancel.IsCancellationRequested ? stopped() + "ので、やめた" : partHash == null ? "送ったが、端末に届いたものが同じかを確かめられなかった（" + problem + "）" : "端末に届いたものが、送ったファイルと違う") +
                         "（置いていない" + (existing != null ? "。前のファイルはそのまま" : string.Empty) + "。" + cleanup() + "）";
                return false;
            }
            if (!go())
            {
                result = stopped() + "ので、置くのをやめた（置いていない" + (existing != null ? "。前のファイルはそのまま" : string.Empty) + "。" + cleanup() + "）";
                return false;
            }

            // ここから先は、置くか元に戻すかまでを続けて行う
            string backup = null;
            if (existing != null)
            {
                backup = name + ".tsuzuri-" + tag + ".old";
                MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rename" }, { "reqid", "tszb" }, { "path", folder }, { "oldname", existing.Name }, { "newname", backup } });
                var moved = Look(tunnel, folder, backup, windows, none);
                var free = Look(tunnel, folder, name, windows, none);
                if (moved == Seen.Absent && free == Seen.Present)
                {
                    result = "前のファイルを退かせなかった（ほかのプログラムが開いている・権限が無い、など。置いていない。前のファイルはそのまま。" + cleanup() + "）";
                    return false;
                }
                if (moved != Seen.Present || free != Seen.Absent)
                {
                    result = "前のファイルを別の名前に退かす頼みは送ったが、そうなったかを確かめられなかった（置いていない。前のファイルは、元の名前か、「" + MeshClient.Outside(backup) +
                             "」の名前で端末にある。-Files ls でフォルダを確かめ、退かした名前になっていれば、-Files rename で元の名前に戻す。" + cleanup() + "）";
                    return false;
                }
            }
            MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rename" }, { "reqid", "tszn" }, { "path", folder }, { "oldname", part }, { "newname", name } });
            MeshEntry placed;
            var seen = Look(tunnel, folder, name, windows, none, out placed, out problem);
            // 置いたもの（置く所の名前のファイル）の中身を確かめる（書きかけの名前のものを確かめただけでは、置けたことにならない）
            var finalHash = seen == Seen.Present ? MeshFileTunnel.Hash(tunnel, folder, name, none, out problem) : null;
            if (seen == Seen.Present && finalHash == localHash)
            {
                var notes = string.Empty;
                if (Look(tunnel, folder, part, windows, none) != Seen.Absent) notes += "。" + cleanup();
                if (backup != null)
                {
                    var kept = "。前のファイルの写しが「" + MeshClient.Outside(backup) + "」の名前で端末に残っている";
                    if (!allowed()) notes += kept + "（許しが切れたので、消しに行っていない。利用者に伝える）";
                    else
                    {
                        MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rm" }, { "reqid", "tszr" }, { "path", folder }, { "delfiles", new List<object> { backup } }, { "rec", false } });
                        if (Look(tunnel, folder, backup, windows, none) != Seen.Absent) notes += kept + "かもしれない（消しに行ったが、消えたかを確かめられなかった。-Files ls で確かめ、残っていれば -Files rm で消す）";
                    }
                }
                result = "このパソコンの「" + local + "」を、端末の「" + target + "」に置いた（" + size + " バイト。SHA-384 " + localHash + "。置いたものの中身は同じ" +
                         (existing != null ? "。前のファイルは置き換えた" : string.Empty) + notes + "）";
                return true;
            }

            // 置けなかった（か、確かめられなかった）: 前のファイルを元の名前に戻す
            var why = seen == Seen.Unknown ? "置く所の名前に変える頼みは送ったが、置けたかを確かめられなかった（" + problem + "）"
                : seen == Seen.Absent ? "送って中身も確かめたが、置く所の名前に変えられなかった"
                : finalHash == null ? "置く所の名前のファイルの中身を確かめられなかった（" + problem + "）"
                : "置く所の名前のファイルの中身が、送ったファイルと違う（ほかのものが、同じ名前で置いた、など）";
            var restore = string.Empty;
            if (backup != null)
            {
                var keep = "前のファイルは「" + MeshClient.Outside(backup) + "」の名前で端末に残してある（-Files ls でフォルダを確かめ、置く所の名前に何も無ければ、-Files rename で元の名前に戻す）";
                if (seen != Seen.Absent) restore = "。" + keep;
                else
                {
                    MeshFileTunnel.Tell(tunnel, new Dictionary<string, object> { { "action", "rename" }, { "reqid", "tszu" }, { "path", folder }, { "oldname", backup }, { "newname", existing.Name } });
                    MeshEntry back;
                    var returned = Look(tunnel, folder, name, windows, none, out back, out problem);
                    var away = Look(tunnel, folder, backup, windows, none);
                    restore = returned == Seen.Present && away == Seen.Absent && back.Size == existing.Size ? "。前のファイルは元の名前に戻した" : "。前のファイルを元の名前に戻す頼みは送ったが、戻ったかを確かめられなかった。" + keep;
                }
            }
            var partLeft = Look(tunnel, folder, part, windows, none);
            result = why + "（置いていない" + restore + (partLeft == Seen.Absent ? string.Empty : "。" + cleanup()) + "。-Files ls でフォルダを確かめる）";
            return false;
        }
    }
}
