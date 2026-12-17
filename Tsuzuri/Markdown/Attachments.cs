using System;
using System.IO;

namespace Tsuzuri.Markdown
{
    /// <summary>
    /// 添付の置き場所とリンク先の解決（SPEC 9章）。
    ///
    /// 添付は文書の隣の、文書のファイル名（拡張子も）に「.」を付けたフォルダに置く（提案書.md なら .提案書.md/。2026-10-12。拡張子を含めたのは 2026-11-08）。
    /// 「.」で始めて、文書の並びに添付のフォルダが混ざらないようにする（Mac の Finder では隠れる）。
    /// 本文のリンクにはフォルダ名を書かず ![図](図.png) とだけ書き、ここで添付フォルダから探す。
    /// ファイラーで文書の名前を変えると、添付フォルダの名前も一緒に変わる（2026-11-03。前は利用者が手で揃えていた）。リンクは書き換えなくても切れない。
    /// 「.」の無い古い名前のフォルダは探さない。古い文書は、利用者がフォルダの名前を手で「.」付きに変える。
    /// </summary>
    public static class Attachments
    {
        /// <summary>文書の添付フォルダ。文書が保存されていなければ null。</summary>
        public static string FolderOf(string documentPath)
        {
            if (string.IsNullOrEmpty(documentPath)) return null;

            // 拡張子まで含めたファイル名に「.」を付ける（2026-11-08。前は拡張子を外していた）。
            // 拡張子を外すと、git.md → .git・CLAUDE.md → .claude のように、ほかのソフトのフォルダとぶつかり（ぶつかる名前の一覧で -files を付けて避けていた）、
            // notes.md と notes.markdown が同じフォルダになった。拡張子が付いていれば、どれもぶつからない。
            return Path.Combine(Path.GetDirectoryName(documentPath), "." + Path.GetFileName(documentPath));
        }

        // ---------------------------------------------------------------
        // 添付フォルダ無しで開いた文書（2026-11-08。SPEC 19章）
        //
        // セッションの切り替えの下の段のボタン（CLAUDE.md・MEMORY.md・指示など、Claude が読むファイル）から開いた文書は、添付フォルダを作らない。
        // .claude の中やリポジトリに .名前 のフォルダを増やさないため。この文書では、状態（state.json）を書かず、変更の記録（git）も残さず、
        // 添付を使うこと（画像の貼り付け・ファイルの取り込み・図の追加・未参照の添付）は断る。覚えるのはアプリを閉じるまで。
        // ---------------------------------------------------------------

        private static readonly System.Collections.Generic.HashSet<string> BareDocuments =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>この文書を、添付フォルダ無しで開くものにする（すでに添付フォルダがあれば、ふつうに開く）。</summary>
        public static void MarkBare(string documentPath)
        {
            var key = KeyOf(documentPath);
            if (key == null) return;
            lock (BareDocuments) BareDocuments.Add(key);
        }

        /// <summary>
        /// テキストファイル（.txt。2026-11-21）か。Markdown としては扱わず、添付フォルダも持たない（IsBare）。
        /// 状態（state.json）・変更の記録・添付は使わない。中身の形が決まっていることが多いので、何も足さない。
        /// </summary>
        public static bool IsPlainText(string documentPath)
        {
            return PageDocument.IsPlainText(documentPath);
        }

        /// <summary>添付フォルダ無しで開いた文書か。テキストファイル（.txt）もいつも添付フォルダ無し。</summary>
        public static bool IsBare(string documentPath)
        {
            if (IsPlainText(documentPath)) return true;
            var key = KeyOf(documentPath);
            if (key == null) return false;
            lock (BareDocuments) return BareDocuments.Contains(key);
        }

        private static string KeyOf(string documentPath)
        {
            if (string.IsNullOrEmpty(documentPath)) return null;
            try
            {
                return Path.GetFullPath(documentPath);
            }
            catch (Exception)
            {
                return documentPath;
            }
        }

        /// <summary>
        /// リンク先の相対パスを、まず添付フォルダから、無ければ文書のある場所から解決する。
        /// どちらにも無ければ文書のある場所からのパスを返す。パスとして読めなければ null。
        /// </summary>
        public static string Combine(string documentPath, string target)
        {
            return CombineCore(documentPath, target);
        }

        /// <summary>
        /// リンク先のファイルの場所（2026-12-15 のレビュー。本文のエディタ・docx の書き出し・WordPress に送る画像で、同じ 1 つの探し方にする。前はそれぞれが「# から後ろを先に切る・%XX を先に解く」で、
        /// 「shot.png#2.png」へのリンクで「shot.png」を、「quote%201.pdf」へのリンクで「quote 1.pdf」を指した）。
        /// 探す順: 書いたままの綴り → その %XX を解いたもの → 「#」から後ろ（ページの中の場所）を除いた綴り → それを解いたもの。Tsuzuri はファイルの名前をそのままリンクに書くので、書いたままの名前のファイルを先に探す
        /// （メールの本文の MailMarkdown.Candidates と同じ順）。初めに見つかったファイル。
        /// どれも無ければ、「#」から後ろを除いて %XX を解いた場所（mustExist なら null）。「#」から後ろをページの中の場所として使ったときだけ、それを fragment に返す。
        /// </summary>
        public static string ResolveLink(string documentPath, string target, out string fragment, bool mustExist = false)
        {
            fragment = string.Empty;
            if (string.IsNullOrEmpty(documentPath) || string.IsNullOrEmpty(target)) return null;

            var hash = target.IndexOf('#');
            if (hash > 0)
            {
                foreach (var spelling in Spellings(target))
                {
                    var whole = CombineCore(documentPath, spelling);
                    if (whole != null && File.Exists(whole)) return whole;
                }
            }

            var cleaned = hash >= 0 ? target.Substring(0, hash) : target;
            if (cleaned.Length == 0) return null;
            if (hash >= 0) fragment = target.Substring(hash + 1);

            string last = null;
            foreach (var spelling in Spellings(cleaned))
            {
                var path = CombineCore(documentPath, spelling);
                if (path == null) continue;
                if (File.Exists(path)) return path;
                last = path;   // 無いときは、%XX を解いた場所（前と同じ）
            }
            return mustExist ? null : last;
        }

        /// <summary>書いたままの綴りと、%XX を解いた綴り（同じなら 1 つ）。</summary>
        private static System.Collections.Generic.List<string> Spellings(string text)
        {
            var list = new System.Collections.Generic.List<string> { text };
            try
            {
                var decoded = Uri.UnescapeDataString(text);
                if (decoded.Length > 0 && decoded != text) list.Add(decoded);
            }
            catch (Exception)
            {
            }
            return list;
        }

        private static string CombineCore(string documentPath, string target)
        {
            try
            {
                if (Path.IsPathRooted(target)) return Path.GetFullPath(target);

                var attached = Path.GetFullPath(Path.Combine(FolderOf(documentPath), target));
                if (File.Exists(attached)) return attached;

                var baseDir = Path.GetDirectoryName(documentPath);
                return Path.GetFullPath(Path.Combine(baseDir, target));
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (NotSupportedException)
            {
                return null;
            }
            catch (PathTooLongException)
            {
                return null;
            }
        }
    
        // =====================================================================
        // 本文から参照されていない添付（2026-10-18）
        //
        // 添付フォルダのファイルのうち、文書のどのページ（サブページも）のリンクからも指されていないもの。
        // ツールバーの「未参照の添付」で一覧にする（孤立ページと同じ考え）。リンクを消したあとの残りを見つけるため。
        // =====================================================================

        /// <summary>添付フォルダにあっても、一覧に出さないファイル（アプリや OS が置くもの）。</summary>
        private static readonly System.Collections.Generic.HashSet<string> Housekeeping =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "state.json", "Thumbs.db", "desktop.ini", ".DS_Store",
            };

        /// <summary>
        /// 添付フォルダの中（下のフォルダも）で、文書のどのページからも参照されていないファイル（フルパス、名前の順）。
        /// 文書は開いているもの（保存前の編集も含む）を見る。ほかの .md からの参照は見ない。
        /// 図（同じ名前の .png と .json）は、.png が参照されていれば .json も参照されているとみなす。
        /// </summary>
        public static System.Collections.Generic.List<string> FindUnreferenced(PageDocument document)
        {
            var result = new System.Collections.Generic.List<string>();
            var folder = FolderOf(document.FilePath);
            if (folder == null || !Directory.Exists(folder)) return result;

            var referenced = ReferencedFiles(document);
            var texts = RawTexts(document);

            // 変更の履歴（git の中身）は添付ではない。数えると「未参照の添付」として消す候補に並んでしまう（2026-10-25）。
            var history = DocumentHistory.GitDirOf(document.FilePath) + Path.DirectorySeparatorChar;

            // 添付フォルダの図のファイル（.json）の中身（要るときに 1 度だけ読む）
            var drawingTexts = new Lazy<System.Collections.Generic.List<string>>(() => DrawingTexts(folder));

            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (file.StartsWith(history, StringComparison.OrdinalIgnoreCase)) continue;

                var name = Path.GetFileName(file);
                if (Housekeeping.Contains(name) || name.StartsWith("~$", StringComparison.Ordinal)) continue;   // ~$ は Office が開いている間に置く物

                var full = Normalize(file);
                if (referenced.Contains(full)) continue;

                var drawing = string.Equals(Path.GetExtension(full), ".json", StringComparison.OrdinalIgnoreCase);
                if (drawing && referenced.Contains(Path.ChangeExtension(full, ".png"))) continue;

                // 安全のための網（2026-10-27）。リンクとして読めなくても、ファイルの名前が本文のどこかに書いてあれば候補にしない。
                // 消す（\\Mac\ では完全に消える）より、残すほうへ倒す。
                if (NameAppears(texts, name)) continue;
                if (drawing && NameAppears(texts, Path.ChangeExtension(name, ".png"))) continue;

                // 図のファイルの "file"（AI が図に貼った画像の場所。2026-12-13）に名前が書いてある画像も、候補にしない（図を開き直すときに読む）
                if (!drawing && NameAppears(drawingTexts.Value, name)) continue;

                result.Add(file);
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        /// <summary>
        /// 文書のすべてのページのリンク（[名](先)・![名](先)・[名]: 先）が指すファイル（フルパス）。
        /// 解析は Markdig に任せる（コードの中のリンクの形は数えない）。リンク先は本文と同じ探し方（添付フォルダから、無ければ文書の場所から）で、
        /// %XX を戻したものと、そのままの綴りの両方を数える。
        /// HTML の書き方（&lt;img src="写真.png" width="400"&gt;・&lt;a href&gt;・&lt;video src&gt;・srcset など）の参照も数える（2026-10-27。
        /// 前は数えず、HTML で大きさを指定した画像が「未参照」として消す候補に並んだ）。
        /// </summary>
        private static System.Collections.Generic.HashSet<string> ReferencedFiles(PageDocument document)
        {
            var found = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var page in document.Pages)
            {
                Markdig.Syntax.MarkdownDocument parsed;
                try
                {
                    parsed = Markdig.Markdown.Parse(page.Text ?? string.Empty, MarkdownParser.Pipeline);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var link in Markdig.Syntax.MarkdownObjectExtensions.Descendants<Markdig.Syntax.Inlines.LinkInline>(parsed))
                    AddTarget(found, document.FilePath, link.Url);

                foreach (var definition in Markdig.Syntax.MarkdownObjectExtensions.Descendants<Markdig.Syntax.LinkReferenceDefinition>(parsed))
                    AddTarget(found, document.FilePath, definition.Url);

                foreach (var html in Markdig.Syntax.MarkdownObjectExtensions.Descendants<Markdig.Syntax.Inlines.HtmlInline>(parsed))
                    AddHtmlTargets(found, document.FilePath, html.Tag);

                foreach (var block in Markdig.Syntax.MarkdownObjectExtensions.Descendants<Markdig.Syntax.HtmlBlock>(parsed))
                    AddHtmlTargets(found, document.FilePath, block.Lines.ToSlice().ToString());
            }

            return found;
        }

        /// <summary>HTML の属性のうち、ファイルを指すもの（src・href・srcset・poster・data）。値は "…"・'…'・囲まないものを受ける。</summary>
        private static readonly System.Text.RegularExpressions.Regex HtmlAttribute = new System.Text.RegularExpressions.Regex(
            @"(src|href|srcset|poster|data)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+))",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static void AddHtmlTargets(System.Collections.Generic.HashSet<string> found, string documentPath, string html)
        {
            if (string.IsNullOrEmpty(html)) return;

            foreach (System.Text.RegularExpressions.Match match in HtmlAttribute.Matches(html))
            {
                var value = match.Groups[2].Success ? match.Groups[2].Value
                    : match.Groups[3].Success ? match.Groups[3].Value
                    : match.Groups[4].Value;

                value = System.Net.WebUtility.HtmlDecode(value ?? string.Empty).Trim();
                if (value.Length == 0) continue;

                if (!string.Equals(match.Groups[1].Value, "srcset", StringComparison.OrdinalIgnoreCase))
                {
                    AddTarget(found, documentPath, value);
                    continue;
                }

                // srcset は「先 幅」をカンマで並べたもの（写真.png 1x, 写真@2x.png 2x）。それぞれの先を数える。
                foreach (var candidate in value.Split(','))
                {
                    var parts = candidate.Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0) AddTarget(found, documentPath, parts[0]);
                }
            }
        }

        /// <summary>
        /// 安全のための網で使う、全部のページの本文（2026-10-27）。そのままのもの、%XX を戻したもの、&amp;amp; などを戻したもの。
        /// 濁点の表し方の違い（Mac の分解した形）を見逃さないよう、合成した形にそろえる。
        /// </summary>
        private static System.Collections.Generic.List<string> RawTexts(PageDocument document)
        {
            var builder = new System.Text.StringBuilder();
            foreach (var page in document.Pages) builder.Append(page.Text ?? string.Empty).Append('\n');

            // 保存していない編集があるときは、ファイルに保存してある本文も見る（2026-12-15 のレビュー。リンクを消して保存せずに「未参照の添付」で消し、文書を保存せずに閉じると、
            // 保存してある本文のリンクの先が無くなった）。名前が保存してある本文のどこかに書いてあれば、候補にしない
            builder.Append(SavedText(document));

            var raw = builder.ToString();
            var texts = new System.Collections.Generic.List<string> { raw };

            try
            {
                texts.Add(Uri.UnescapeDataString(raw));
            }
            catch (Exception)
            {
            }

            try
            {
                texts.Add(System.Net.WebUtility.HtmlDecode(raw));
            }
            catch (Exception)
            {
            }

            for (var i = 0; i < texts.Count; i++)
            {
                try
                {
                    texts[i] = texts[i].Normalize(System.Text.NormalizationForm.FormC);
                }
                catch (ArgumentException)
                {
                    // 正規化できない文字（壊れたサロゲート等）を含むときは、そのままで比べる。
                }
            }

            return texts;
        }

        /// <summary>図のファイルの "file" の欄（AI が図に貼った画像の場所）。</summary>
        private static readonly System.Text.RegularExpressions.Regex DrawingFileField =
            new System.Text.RegularExpressions.Regex(@"""file""\s*:\s*""((?:[^""\\]|\\.)*)""", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>保存していない編集があるときの、ファイルに保存してある本文（読めなければ例外: 確かめられないまま消す候補を出さない）。編集が無ければ空。</summary>
        private static string SavedText(PageDocument document)
        {
            if (!document.IsDirty || string.IsNullOrEmpty(document.FilePath) || !File.Exists(document.FilePath)) return string.Empty;
            var bytes = File.ReadAllBytes(document.FilePath);
            return new System.Text.UTF8Encoding(false).GetString(bytes);
        }

        /// <summary>
        /// 添付フォルダの図のファイル（.json。図エディタの図の印があるもの）の "file" の欄の値（JSON の書き方を戻したもの）。読めないもの・大きすぎるものは飛ばす。
        /// 中身を入れた画像は file を消すので、残っているのは、まだ入れていない（図エディタで開いていない）画像の場所だけ。
        /// </summary>
        private static System.Collections.Generic.List<string> DrawingTexts(string folder)
        {
            var texts = new System.Collections.Generic.List<string>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (new FileInfo(file).Length > 64L * 1024 * 1024) continue;
                        var text = File.ReadAllText(file, System.Text.Encoding.UTF8);
                        if (text.IndexOf("markdown-editor-drawing", StringComparison.Ordinal) < 0) continue;
                        foreach (System.Text.RegularExpressions.Match match in DrawingFileField.Matches(text))
                        {
                            var value = match.Groups[1].Value;
                            try
                            {
                                value = System.Text.RegularExpressions.Regex.Unescape(value);   // \\・\/・\uXXXX を戻す
                            }
                            catch (ArgumentException)
                            {
                            }
                            // 濁点を別の字で持つ形（Mac の分解した形）も、本文と同じく合成した形にそろえる（NameAppears は名前を合成した形にして比べる。
                            // 前はそろえず、図の画像が「未参照の添付」に並んだ。2026-12-14 のレビュー）
                            try
                            {
                                value = value.Normalize(System.Text.NormalizationForm.FormC);
                            }
                            catch (ArgumentException)
                            {
                            }
                            texts.Add(value);
                        }
                    }
                    catch (Exception)
                    {
                        // 読めない図は飛ばす
                    }
                }
            }
            catch (Exception)
            {
            }
            return texts;
        }

        /// <summary>ファイルの名前が、本文のどこかに書いてあるか（そのまま・%XX にしたもの。大文字小文字は区別しない）。</summary>

        private static bool NameAppears(System.Collections.Generic.List<string> texts, string name)
        {
            if (string.IsNullOrEmpty(name)) return false;

            var names = new System.Collections.Generic.List<string>();
            try
            {
                names.Add(name.Normalize(System.Text.NormalizationForm.FormC));
            }
            catch (ArgumentException)
            {
                names.Add(name);
            }

            try
            {
                names.Add(Uri.EscapeDataString(names[0]));
                names.Add(names[0].Replace(" ", "%20"));
            }
            catch (Exception)
            {
            }

            foreach (var text in texts)
            {
                foreach (var candidate in names)
                {
                    if (text.IndexOf(candidate, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }

            return false;
        }

        private static void AddTarget(System.Collections.Generic.HashSet<string> found, string documentPath, string url)
        {
            if (string.IsNullOrEmpty(url) || url.StartsWith("#", StringComparison.Ordinal) || url.IndexOf("://", StringComparison.Ordinal) >= 0) return;

            // ページ内の位置（#…）は除く。
            var hash = url.IndexOf('#');
            var target = hash >= 0 ? url.Substring(0, hash) : url;
            if (target.Length == 0) return;

            string decoded = null;
            try
            {
                decoded = Uri.UnescapeDataString(target);
            }
            catch (Exception)
            {
            }

            // 名前に「#」のあるファイル（report#1.pdf）へのリンクは、# から後ろを切らない綴りでも数える（2026-12-15 のレビュー。数えないと、参照しているのに「未参照」で消す候補に並ぶ）
            string wholeDecoded = null;
            if (hash >= 0)
            {
                try
                {
                    wholeDecoded = Uri.UnescapeDataString(url);
                }
                catch (Exception)
                {
                }
            }

            foreach (var candidate in new[] { decoded, target, hash >= 0 ? url : null, wholeDecoded })
            {
                if (string.IsNullOrEmpty(candidate)) continue;

                var path = Combine(documentPath, candidate);
                if (path != null) found.Add(Normalize(path));
            }
        }

        private static string Normalize(string path)
        {
            try
            {
                return Path.GetFullPath(path).Replace('/', '\\');
            }
            catch (Exception)
            {
                return path;
            }
        }
}
}
