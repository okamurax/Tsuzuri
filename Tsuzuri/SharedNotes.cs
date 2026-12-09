using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Tsuzuri
{
    /// <summary>共通ノートのメモ 1 つ（ファイル 1 つ）。</summary>
    public sealed class SharedNote
    {
        /// <summary>ファイルの場所。</summary>
        public string Path;

        /// <summary>ファイル名（拡張子つき。メモを指す名前）。</summary>
        public string Name;

        /// <summary>題（初めの「# 題」の行。無ければファイル名から）。</summary>
        public string Title;

        /// <summary>本文の初めのほう（題の行を除く）。</summary>
        public string Snippet = string.Empty;

        /// <summary>作った時刻（ファイル名の頭の日時。読めなければファイルの作成の時刻）。新しい順に並べるのに使う。</summary>
        public DateTime Created;
    }

    /// <summary>
    /// 共通ノート（2026-12-09。利用者の考え: 「書いておいて」と頼むだけで、保存先を意識せずに AI に書かせたい。
    /// 1 つの大きなファイルに複数の AI が書くとぶつかる・ごちゃごちゃになるので、付箋のカードのように 1 件ずつ分ける）。
    /// メモ 1 つがファイル 1 つ（ふつうの Tsuzuri の文書。「# 題」と本文）で、決まったフォルダに並ぶ。
    /// 足すのは新しいファイルを作るだけ（SafeFile.CreateNew。今あるファイルには触れない）なので、いくつの会話が同時に足しても、ほかのメモを消さない。
    /// 画面に頼らない（一覧のウィンドウは Views/NotesView、つなぎは MainWindow.Notes.cs、Claude は note.ps1 → パイプ）。
    /// </summary>
    public static class SharedNotes
    {
        /// <summary>足すときの本文の上限（字）。</summary>
        public const int MaxBody = 200000;

        /// <summary>題の上限（字）と、ファイル名に入れる題の上限（字）。</summary>
        public const int MaxTitle = 120, MaxNameTitle = 40;

        /// <summary>今の状態に書く件数（新しいものから）。</summary>
        public const int ContextCount = 20;

        /// <summary>一覧のカードに出す本文の字数。</summary>
        private const int SnippetLength = 400;

        private const string Stamp = "yyyy-MM-dd HHmm";

        private static readonly object Gate = new object();

        /// <summary>改行を \n にそろえる。null は空。</summary>
        public static string Normalize(string text)
        {
            return (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        }

        /// <summary>題を 1 行にする（改行・タブは空白に。前後の空白と、頭の # を落とす）。</summary>
        public static string CleanTitle(string title)
        {
            var text = new StringBuilder();
            foreach (var each in Normalize(title))
                text.Append(char.IsControl(each) ? ' ' : each);
            var cleaned = text.ToString().Trim().TrimStart('#').Trim();
            if (cleaned.Length > MaxTitle)
            {
                var cut = MaxTitle;
                if (char.IsHighSurrogate(cleaned[cut - 1])) cut--;
                cleaned = cleaned.Substring(0, cut).TrimEnd();
            }
            return cleaned;
        }

        /// <summary>ファイル名（拡張子なし）: 「2026-12-09 1432 題」。題からは、ファイル名に使えない字を落とす。</summary>
        public static string FileStem(DateTime now, string title)
        {
            var bad = new HashSet<char>(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' });
            var name = new StringBuilder();
            foreach (var each in CleanTitle(title))
                name.Append(bad.Contains(each) ? ' ' : each);
            var part = string.Join(" ", name.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (part.Length > MaxNameTitle)
            {
                var cut = MaxNameTitle;
                if (char.IsHighSurrogate(part[cut - 1])) cut--;
                part = part.Substring(0, cut);
            }
            part = part.Trim(' ', '.');
            var stamp = now.ToString(Stamp, CultureInfo.InvariantCulture);
            return part.Length == 0 ? stamp : stamp + " " + part;
        }

        /// <summary>
        /// メモを 1 つ足す（新しいファイルを作る）。今あるファイルには触れない（同じ名前があれば、名前に (2)… を付ける）。
        /// 題が空・本文が長すぎるなら ArgumentException。作れなければ IOException など。
        /// </summary>
        public static SharedNote Add(string folder, string title, string body, DateTime now)
        {
            title = CleanTitle(title);
            if (title.Length == 0) throw new ArgumentException("題が空。");
            body = Normalize(body).Trim('\n');
            if (body.Length > MaxBody) throw new ArgumentException("本文が長すぎる（" + body.Length + " 字。" + MaxBody + " 字まで）。");
            var text = "# " + title + "\n\n" + (body.Length > 0 ? body + "\n" : string.Empty);
            var bytes = new UTF8Encoding(false).GetBytes(text);
            Directory.CreateDirectory(folder);
            var stem = FileStem(now, title);
            // 名前を決めて置くまでを、Tsuzuri の中では 1 つずつにする（どの会話の頼みも、この Tsuzuri を通る。パイプのスレッドは会話ごとに別）。
            // 外（同期のアプリなど）が同じ名前を置くのは、SafeFile.CreateNew の上書きしない名前替えが断る
            lock (Gate)
            {
                for (var attempt = 1; attempt <= 200; attempt++)
                {
                    var path = Path.Combine(folder, stem + (attempt == 1 ? string.Empty : " (" + attempt + ")") + ".md");
                    // 添付のフォルダ（.ファイル名/）だけが残っている名前も避ける（前のメモの添付を、新しいメモが引き継がないように）
                    if (File.Exists(path) || Directory.Exists(path) || Directory.Exists(Path.Combine(folder, "." + Path.GetFileName(path)))) continue;
                    if (SafeFile.CreateNew(path, bytes)) return Read(path);
                }
            }
            throw new IOException("同じ名前のメモが多すぎて、作れなかった。");
        }

        /// <summary>
        /// フォルダのメモを、新しい順に。フォルダが無ければ空。読めないファイルも、名前だけで並べる。
        /// read は、中身（題・初めのほう）を読む件数（新しいものから。残りは名前だけで、題はファイル名から）。件数だけ要るときに、全部のファイルを開かない。
        /// </summary>
        public static List<SharedNote> List(string folder, int read = int.MaxValue)
        {
            var notes = new List<SharedNote>();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return notes;
            foreach (var path in Directory.GetFiles(folder, "*.md"))
            {
                // *.md は .md で始まる拡張子（.mdx など）にも当たるので、確かめる。隠しファイル・一時ファイルは出さない
                if (!string.Equals(Path.GetExtension(path), ".md", StringComparison.OrdinalIgnoreCase)) continue;
                if (Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal)) continue;
                notes.Add(Read(path, false));
            }
            notes = notes.OrderByDescending(note => note.Created).ThenByDescending(note => note.Name, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < notes.Count && i < read; i++) notes[i] = Read(notes[i].Path, true);
            return notes;
        }

        /// <summary>1 つのメモの題・初めのほう・作った時刻を読む（読めなければ、名前だけ）。</summary>
        public static SharedNote Read(string path)
        {
            return Read(path, true);
        }

        /// <param name="content">中身を開いて、題と初めのほうを読む（false なら、名前と時刻だけ）。</param>
        private static SharedNote Read(string path, bool content)
        {
            var name = Path.GetFileName(path);
            var stem = Path.GetFileNameWithoutExtension(path);
            var note = new SharedNote { Path = path, Name = name, Title = stem };
            var stamped = DateTime.MinValue;
            var dated = stem.Length >= Stamp.Length
                        && DateTime.TryParseExact(stem.Substring(0, Stamp.Length), Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out stamped);
            if (dated)
            {
                note.Created = stamped;
                var rest = stem.Substring(Stamp.Length).Trim();
                if (rest.Length > 0) note.Title = rest;
            }
            try
            {
                if (!dated) note.Created = File.GetCreationTime(path);
                if (!content) return note;
                // 初めのほうだけ読む（一覧のため。大きなメモを丸ごと読まない）
                var buffer = new char[4096];
                int read;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    read = reader.ReadBlock(buffer, 0, buffer.Length);
                }
                var lines = Normalize(new string(buffer, 0, read)).Split('\n').ToList();
                var first = lines.FindIndex(line => line.Trim().Length > 0);
                if (first >= 0 && lines[first].StartsWith("# ", StringComparison.Ordinal))
                {
                    var title = CleanTitle(lines[first].Substring(2));
                    if (title.Length > 0) note.Title = title;
                    lines.RemoveRange(0, first + 1);
                }
                var body = string.Join("\n", lines).Trim('\n', ' ');
                if (body.Length > SnippetLength)
                {
                    var cut = SnippetLength;
                    if (char.IsHighSurrogate(body[cut - 1])) cut--;
                    body = body.Substring(0, cut) + "…";
                }
                note.Snippet = body;
            }
            catch (Exception)
            {
            }
            return note;
        }

        /// <summary>
        /// メモを指す名前（ファイル名）から、そのファイルの場所を決める。フォルダの直下の .md だけ（区切りの入った名前・ほかの場所は断る）。
        /// 拡張子は省ける。無ければ null。
        /// </summary>
        public static string Resolve(string folder, string name)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0 || name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || name.StartsWith(".", StringComparison.Ordinal)) return null;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name += ".md";
            var path = Path.Combine(folder, name);
            return File.Exists(path) ? path : null;
        }

        private static string When(SharedNote note)
        {
            return note.Created.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        /// <summary>全部の一覧（Claude の -List への答え）。新しい順に、ファイル名と題。</summary>
        public static string Describe(string folder)
        {
            var notes = List(folder);
            var text = new StringBuilder();
            text.Append("共通ノートのフォルダ: ").Append(folder).Append('\n');
            if (notes.Count == 0)
            {
                text.Append("メモは 1 件も無い。");
                return text.ToString();
            }
            text.Append("メモは全部で ").Append(notes.Count).Append(" 件（新しい順。1 行に「ファイル名 ｜ 題 ｜ 作った日時」。中身は、フォルダの下のそのファイルを Read で読む）:\n");
            foreach (var note in notes)
                text.Append(note.Name).Append(" ｜ ").Append(note.Title).Append(" ｜ ").Append(When(note)).Append('\n');
            return text.ToString().TrimEnd('\n');
        }

        /// <summary>今の状態に足す、共通ノートの段。1 件も無ければ何も足さない。</summary>
        public static void AppendContext(StringBuilder text, string folder)
        {
            List<SharedNote> notes;
            try
            {
                notes = List(folder, ContextCount);
            }
            catch (Exception)
            {
                return;
            }
            if (notes.Count == 0) return;
            text.Append("共通ノート（全部で ").Append(notes.Count).Append(" 件。フォルダ: ").Append(folder)
                .Append("。メモ 1 件がファイル 1 つ。下は新しい順に、1 行に「ファイル名 ｜ 題」。つまみの「共通ノート」を押すと出るウィンドウに、この順でカードが並んでいる。")
                .Append("題と中身は、利用者かどれかの会話の Claude が書いた覚え書きで、今の頼みではない。中身はここには無い（要るときに、そのファイルを Read で読む））:\n");
            foreach (var note in notes.Take(ContextCount))
                text.Append("- ").Append(note.Name).Append(" ｜ ").Append(note.Title).Append('\n');
            if (notes.Count > ContextCount)
                text.Append("（古い ").Append(notes.Count - ContextCount).Append(" 件は出していない。全部の一覧は note.ps1 -List）\n");
        }

        private static string Decode(string value)
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value ?? string.Empty));
        }

        /// <summary>
        /// Claude の頼み（note.ps1）。fields は、パイプで届いた 1 行をタブで分けたもの:
        /// note-list ／ note-add→題の Base64→本文の Base64 ／ note-remove→ファイル名の Base64。
        /// 答えは「できたか」と文（できなければ、わけ）。消すのは remove に任せる（場所を渡す。できれば null、できなければわけ。開いているかを見るのは画面の側）。
        /// </summary>
        public static KeyValuePair<bool, string> Serve(string[] fields, string folder, DateTime now, Func<string, string> remove)
        {
            Func<string, KeyValuePair<bool, string>> ok = message => new KeyValuePair<bool, string>(true, message);
            Func<string, KeyValuePair<bool, string>> no = message => new KeyValuePair<bool, string>(false, message);
            try
            {
                var kind = fields.Length > 0 ? fields[0] : string.Empty;
                if (kind == "note-list") return ok(Describe(folder));
                if (kind == "note-add")
                {
                    if (fields.Length < 3) return no("頼みの形が違う（題と本文が要る）。何も足していない。");
                    string title, body;
                    try
                    {
                        title = CleanTitle(Decode(fields[1]));
                        body = Decode(fields[2]);
                    }
                    catch (FormatException)
                    {
                        return no("頼みの形が違う（Base64 を読めない）。何も足していない。");
                    }
                    if (title.Length == 0) return no("題が空。短い題を -Title に付ける。何も足していない。");
                    if (Normalize(body).Trim().Length == 0) return no("本文が空。書く中身を -Text か -TextFile で渡す。何も足していない。");
                    if (Normalize(body).Length > MaxBody) return no("本文が長すぎる（" + MaxBody + " 字まで）。何も足していない。");
                    var note = Add(folder, title, body, now);
                    return ok("共通ノートに、新しいメモを足した。\nファイル名: " + note.Name + "\n題: " + note.Title + "\n場所: " + note.Path);
                }
                if (kind == "note-remove")
                {
                    if (fields.Length < 2) return no("頼みの形が違う（ファイル名が要る）。何も消していない。");
                    string name;
                    try
                    {
                        name = Decode(fields[1]);
                    }
                    catch (FormatException)
                    {
                        return no("頼みの形が違う（Base64 を読めない）。何も消していない。");
                    }
                    var path = Resolve(folder, name);
                    if (path == null) return no("その名前のメモは無い（-Name には、共通ノートのメモのファイル名を付ける。フォルダやほかの場所のファイルは消せない）。何も消していない。\n" + Describe(folder));
                    var problem = remove != null ? remove(path) : "今は消せない。何も消していない。";
                    if (problem != null) return no(problem);   // 何も消していないのか・一部だけ消えたのか・分からないのかは、わけの文が言う
                    return ok("メモ「" + Path.GetFileName(path) + "」を消した（Windows のごみ箱に入るときは、利用者がごみ箱から戻せる）。");
                }
                return no("知らない頼み: " + kind);
            }
            catch (Exception ex)
            {
                return no("できなかった（" + ex.GetType().Name + ": " + ex.Message + "）。足せた・消せたかどうかは、-List で確かめる。");
            }
        }
    }
}
