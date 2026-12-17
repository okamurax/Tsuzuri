using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Tsuzuri
{
    /// <summary>
    /// ターミナルごとの付箋（2026-12-12。MainWindow.Notes.cs）の、画面と Windows に頼らない決まり。tools/note-check で確かめる。
    /// ・置き場所: exe の隣の notes\&lt;印&gt;\ の .md（印はターミナルごとに 1 つ。app.json の sessionTabs に覚える）。図の付箋は、同じ所の .json（図エディタの図）と同じ名前の .png
    /// ・Claude が尋ねずに書いてよいのは、自分のターミナルのフォルダの直下の .md と .json だけ（CanWrite。フックで permissionDecision allow を返す。.png は Tsuzuri が作るので通さない）
    /// パスは文字のまま比べる（Path.GetFullPath に頼らない。Mac の試験でも Windows の形を確かめられるように）。分けられない形は書かせない側（尋ねる）に倒す。
    /// </summary>
    /// <summary>付箋の種類（名前で見分ける。今の状態の一覧に出し、Claude が直してよいかを分ける）。</summary>
    public enum NoteKind
    {
        /// <summary>ふつうの付箋。</summary>
        Note,
        /// <summary>Claude が自分で書く要約（ターミナルに 1 つ。決まった名前 ClaudeSummaryName）。</summary>
        ClaudeSummary,
        /// <summary>「復元してスレッド作成」で前の会話から写した要約（「要約 引き継ぎ …」。直さない）。</summary>
        Handoff,
        /// <summary>「要約保存」で Tsuzuri が作った要約（ほかの「要約…」。直さない）。</summary>
        Saved,
        /// <summary>図の付箋（図エディタの図の .json。同じ名前の .png が見るための画像。2026-12-15）。押すと図エディタで開く。</summary>
        Drawing,
    }

    public static class NoteRules
    {
        /// <summary>カードの題の前の、要約の印（ファイル名の頭）。</summary>
        public const string SummaryPrefix = "要約";

        /// <summary>Claude が自分で書く要約のファイルの名前（ターミナルに 1 つ。書き直すときも同じ名前）。</summary>
        public const string ClaudeSummaryName = SummaryPrefix + " Claude.md";

        /// <summary>引き継ぎの写しの名前の頭（「要約 引き継ぎ 日時 題.md」）。</summary>
        public const string HandoffPrefix = SummaryPrefix + " 引き継ぎ";

        /// <summary>カードに出す本文の行の数。</summary>
        public const int PreviewLines = 4;

        private static readonly Regex KeyForm = new Regex("^[0-9a-f]{12}$", RegexOptions.CultureInvariant);
        private static readonly Regex Separator = new Regex(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> Reserved = new HashSet<string>(
            new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }
                .Concat(Enumerable.Range(1, 9).Select(n => "COM" + n))
                .Concat(Enumerable.Range(1, 9).Select(n => "LPT" + n)),
            StringComparer.OrdinalIgnoreCase);

        /// <summary>新しいターミナルの印（16 進 12 字）。</summary>
        public static string NewKey()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        /// <summary>印の形か（覚えていたものを信じる前に。フォルダの名前になるので、ほかの形は使わない）。</summary>
        public static bool IsKey(string key)
        {
            return key != null && KeyForm.IsMatch(key);
        }

        /// <summary>
        /// Claude の Write・Edit を尋ねずに通してよいか: path が folder の直下の .md か .json（図の付箋）で、題の名前の決まりも満たす。
        /// 相対・「..」「.」・空の区切り・ADS（:）・ワイルドカード・予約の名前・終わりの点と空白・隠しファイル（.で始まる）は通さない（尋ねる）。
        /// </summary>
        public static bool CanWrite(string folder, string path)
        {
            List<string> folderParts, pathParts;
            if (!Split(folder, out folderParts) || !Split(path, out pathParts)) return false;
            if (pathParts.Count != folderParts.Count + 1) return false;
            for (var i = 0; i < folderParts.Count; i++)
                if (!string.Equals(folderParts[i], pathParts[i], StringComparison.OrdinalIgnoreCase)) return false;
            var name = pathParts[pathParts.Count - 1];
            return IsNoteName(name) || IsDrawingName(name);
        }

        /// <summary>path が root の中か（下のフォルダも。右の列を並べ直すきっかけに使う）。</summary>
        public static bool Inside(string root, string path)
        {
            List<string> rootParts, pathParts;
            if (!Split(root, out rootParts) || !Split(path, out pathParts)) return false;
            if (pathParts.Count <= rootParts.Count) return false;
            for (var i = 0; i < rootParts.Count; i++)
                if (!string.Equals(rootParts[i], pathParts[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>付箋のファイルの名前として使えるか（.md で、題が 1〜120 字。ほかの決まりは CanWrite と同じ）。</summary>
        public static bool IsNoteName(string name)
        {
            return GoodName(name, ".md");
        }

        /// <summary>図の付箋のファイルの名前として使えるか（.json で、題が 1〜120 字。ほかの決まりは付箋と同じ）。図かどうかは中身で決まる（ここでは見ない）。</summary>
        public static bool IsDrawingName(string name)
        {
            return GoodName(name, ".json");
        }

        private static bool GoodName(string name, string extension)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 120 + extension.Length + 1 || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;
            if (name.StartsWith(".", StringComparison.Ordinal) || !GoodSegment(name)) return false;
            var stem = name.Substring(0, name.Length - extension.Length);
            if (stem.Length == 0 || stem.EndsWith(".", StringComparison.Ordinal) || stem.EndsWith(" ", StringComparison.Ordinal)) return false;
            var head = stem.Split('.')[0].TrimEnd(' ');
            return !Reserved.Contains(head);
        }

        /// <summary>要約のファイルか（Claude の要約・引き継ぎの要約・要約保存の要約の形の名前）。「復元してスレッド作成」のボタンを付ける。</summary>
        public static bool IsSummary(string name)
        {
            var kind = KindOf(name);
            return kind == NoteKind.ClaudeSummary || kind == NoteKind.Handoff || kind == NoteKind.Saved;
        }

        /// <summary>要約保存と引き継ぎの写しの名前の形（「要約 日時」「要約 引き継ぎ 日時」。日時は Tsuzuri が付ける yyyy-MM-dd HHmm）。</summary>
        private static readonly Regex SavedForm = new Regex("^" + SummaryPrefix + @" [0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{4}( |\.|$)", RegexOptions.CultureInvariant);
        private static readonly Regex HandoffForm = new Regex("^" + SummaryPrefix + @" 引き継ぎ [0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{4}( |\.|$)", RegexOptions.CultureInvariant);

        /// <summary>
        /// 付箋の種類（名前だけで決める）。Claude の要約は決まった名前（大文字小文字は問わない）、要約保存と引き継ぎは Tsuzuri が付ける日時の形。
        /// ほかの「要約」で始まる名前は付箋（3 回目の見直し: ページの要約などを Claude が「要約 …」と名付けると、要約保存の要約になって直せなかった）。
        /// </summary>
        public static NoteKind KindOf(string name)
        {
            if (name != null && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return NoteKind.Drawing;   // 「要約 ….json」も図（要約は .md だけ）
            if (name == null || !name.StartsWith(SummaryPrefix, StringComparison.Ordinal)) return NoteKind.Note;
            if (string.Equals(name, ClaudeSummaryName, StringComparison.OrdinalIgnoreCase)) return NoteKind.ClaudeSummary;
            if (HandoffForm.IsMatch(name)) return NoteKind.Handoff;
            if (SavedForm.IsMatch(name)) return NoteKind.Saved;
            return NoteKind.Note;
        }

        /// <summary>
        /// カードに出す題と初めの数行。題は初めの「# 」の行（無ければファイルの名前）。
        /// 行は空の行・表の区切りの行・コードの囲みの行を飛ばし、見出しの # は外し、1 行 80 字まで。
        /// </summary>
        public static void ReadCard(string text, string fileName, out string title, out List<string> preview)
        {
            title = null;
            preview = new List<string>();
            var lines = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (title == null && line.StartsWith("# ", StringComparison.Ordinal))
                {
                    title = Clean(line.Substring(2));
                    continue;
                }
                if (preview.Count >= PreviewLines) continue;
                if (Separator.IsMatch(line) || line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal)) continue;
                if (line.StartsWith("#", StringComparison.Ordinal)) line = line.TrimStart('#').Trim();
                line = Clean(line);
                if (line.Length == 0) continue;
                preview.Add(line.Length > 80 ? line.Substring(0, 80) + "…" : line);
                if (title != null && preview.Count >= PreviewLines) break;
            }
            if (string.IsNullOrEmpty(title))
            {
                var name = fileName ?? string.Empty;
                title = name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 3) : name;
            }
        }

        /// <summary>
        /// 要約のカードの題から、元の会話の題を取り出す（「要約 — #1  題」「要約 — #1 題」「#1  題」→「題」。#番号だけ・空なら null）。
        /// 「復元してスレッド作成」で作る会話の題（「題（続き）」）に使う。空白の数に頼らない（カードの題は空白を詰めてある）。
        /// 題の無い要約はファイルの名前が題になるので、「引き継ぎ」「Claude」・日時・終わりの「 (2)」も外す。終わりの「（続き）」は外す（復元を重ねても重ねない）。
        /// </summary>
        public static string SummaryTopic(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            var topic = Regex.Replace(title.Trim(), "^" + SummaryPrefix + @"\s*[—\-–:：]?\s*", string.Empty);
            topic = Regex.Replace(topic, @"^(引き継ぎ|Claude)(\s+|$)", string.Empty, RegexOptions.IgnoreCase);
            topic = Regex.Replace(topic, @"^[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{4}(\s+|$)", string.Empty);
            topic = Regex.Replace(topic, @"^#[0-9]+(\s+|$)", string.Empty).Trim();
            topic = Regex.Replace(topic, @"(\s*\([0-9]+\))$", string.Empty).Trim();
            topic = Regex.Replace(topic, @"(\s*（続き）)+$", string.Empty).Trim();
            return topic.Length == 0 || topic.StartsWith("#", StringComparison.Ordinal) ? null : topic;
        }

        /// <summary>今の状態に出す 1 行の文字（改行・制御の文字を空白に、長ければ切る）。</summary>
        public static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var chars = text.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
            var line = Regex.Replace(new string(chars), " {2,}", " ").Trim();
            return line.Length > 120 ? line.Substring(0, 120) + "…" : line;
        }

        /// <summary>
        /// 絶対のパスを区切りで分ける（/ も \ も区切り）。「C:」か「\\server\share」で始まるものだけ。
        /// 頭は「C:」か「\\server\share」の 1 つにまとめる。空の区切り・「.」「..」・使えない字のある区切りがあれば false。
        /// </summary>
        private static bool Split(string path, out List<string> parts)
        {
            parts = null;
            if (string.IsNullOrEmpty(path)) return false;
            var text = path.Replace('/', '\\');
            if (text.EndsWith("\\", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 1);
            string head;
            string rest;
            if (text.StartsWith("\\\\", StringComparison.Ordinal))
            {
                var pieces = text.Substring(2).Split('\\');
                if (pieces.Length < 2 || pieces[0].Length == 0 || pieces[1].Length == 0) return false;
                if (pieces[0] == "?" || pieces[0] == ".") return false;   // \\?\ と \\.\ の形は扱わない
                if (!GoodSegment(pieces[0]) || !GoodSegment(pieces[1])) return false;
                head = "\\\\" + pieces[0] + "\\" + pieces[1];
                rest = string.Join("\\", pieces.Skip(2).ToArray());
            }
            else if (text.Length >= 2 && char.IsLetter(text[0]) && text[0] < 0x80 && text[1] == ':')
            {
                if (text.Length > 2 && text[2] != '\\') return false;   // 「C:a」はドライブの今のフォルダからの相対
                head = text.Substring(0, 2);
                rest = text.Length > 3 ? text.Substring(3) : string.Empty;
            }
            else
            {
                return false;
            }
            parts = new List<string> { head };
            if (rest.Length == 0) return true;
            foreach (var segment in rest.Split('\\'))
            {
                if (!GoodSegment(segment)) return false;
                parts.Add(segment);
            }
            return true;
        }

        private static bool GoodSegment(string segment)
        {
            if (segment.Length == 0 || segment == "." || segment == "..") return false;
            if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal)) return false;   // Windows は終わりの点と空白を落とす
            foreach (var c in segment)
                if (c < 0x20 || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || c == '\\' || c == '/') return false;
            return true;
        }
    }
}
