using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MimeKit;
using MimeKit.Utils;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// Markdown で書いたメールの本文を、送る形（HTML と文字の両方）にする（2026-11-29。SPEC 23章。利用者の判断）。
    /// 書く画面の本文は、手元の作業用の .md（と添付フォルダ）を文書と同じエディタで書く。送るときにここで HTML にする。
    /// ・行の終わりは、そのまま改行にする（メールでは段落の中の改行も見た目どおりに出したいので）
    /// ・Markdown の中の HTML のタグは、字のまま出す（書いた覚えのないタグや台本を送らないように）
    /// ・画像は、書く画面の添付フォルダの中のファイルだけをメールの中に埋め込む（cid:）。外のファイルは送らず、字にする（AI などが書いたリンクで、手元の別のファイルを黙って送らないように）
    /// ・画像でないファイルへのリンク（添付フォルダの中）は、添付にして、本文ではファイルの名前の字にする
    /// ・http(s) の画像はそのまま（受け手のメーラーが読みに行くかを決める）
    /// ・\ は字のまま（\\server のパスが \server にならないように。Markdown の \ の逃がしは使わない。2026-12-10）
    /// 文字の部分は、Markdown の元の字そのまま。
    /// 下書きに保存して開き直すときのため、埋め込んだ画像・添付にしたファイルには、添付フォルダの中の名前を見出し（X-Tsuzuri-File）に書く（Restore で戻す）。
    /// </summary>
    public static class MailMarkdown
    {
        /// <summary>添付フォルダの中の名前を書く見出し（下書きを開き直すときに、そのファイルを添付フォルダへ戻す）。</summary>
        public const string FileHeader = "X-Tsuzuri-File";

        /// <summary>Tsuzuri の書く画面で書いたメールの印（文字の部分が Markdown の元の字）。</summary>
        public const string MarkdownHeader = "X-Tsuzuri-Markdown";

        private static readonly MarkdownPipeline Pipeline = BuildPipeline();

        private static MarkdownPipeline BuildPipeline()
        {
            var builder = new MarkdownPipelineBuilder()
                .UsePipeTables()
                .UseTaskLists()
                .UseAutoLinks()
                .UseEmphasisExtras()
                .UseFootnotes()   // 本文のエディタと同じ記法（無いと脚注の説明が HTML から消えた。2026-11-29 の別のスレッドのレビュー）
                .UseSoftlineBreakAsHardlineBreak()
                .DisableHtml();
            // \ は字のまま送る（2026-12-10。利用者の指摘: \\server のようなパスを書くと、\\ が \ 1 つになった）。
            // メールでは、Markdown の \ の逃がし（\* で * を字にするなど）より、書いたとおりに出るほうが大事
            builder.InlineParsers.TryRemove<Markdig.Parsers.Inlines.EscapeInlineParser>();
            return builder.Build();
        }

        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };

        /// <summary>メールに入れる手元のファイル（埋め込む画像か、添付）。</summary>
        public sealed class Part
        {
            /// <summary>添付フォルダの中の名前（「/」区切り）。</summary>
            public string Name;
            public byte[] Bytes;
            /// <summary>本文に埋め込む画像なら true（cid）。false なら添付。</summary>
            public bool Inline;
            public string ContentId;
        }

        public sealed class Result
        {
            public string Html;
            public string Text;
            public List<Part> Parts = new List<Part>();
            /// <summary>送らなかったリンク（添付フォルダの外・見つからない）。知らせに使う。</summary>
            public List<string> Skipped = new List<string>();
        }

        /// <summary>
        /// Markdown を送る形にする。folder は書く画面の添付フォルダ（リンクはそこからの相対で書かれている）。
        /// ファイルはここで1回だけ読む（読んだ中身をそのまま送る）。読めないファイルは例外。
        /// forDraft なら（下書きに保存するとき）、埋め込む図の .png と同じ名前の .json（図エディタの元データ）も添付に入れる（開き直しても描き直せるように。送るときは入れない。2026-11-29 のレビュー）。
        /// </summary>
        public static Result Render(string markdown, string folder, bool forDraft = false)
        {
            markdown = (markdown ?? string.Empty).Replace("\r\n", "\n");
            var result = new Result { Text = markdown.Replace("\n", "\r\n") };
            var document = Markdig.Markdown.Parse(markdown, Pipeline);
            var byName = new Dictionary<string, Part>(StringComparer.OrdinalIgnoreCase);

            foreach (var link in document.Descendants<LinkInline>().ToList())
            {
                var url = link.Url ?? string.Empty;
                if (url.Length == 0 || IsRemote(url) || url.StartsWith("#", StringComparison.Ordinal)) continue;
                var label = LabelOf(link);
                var name = Inside(folder, url);
                if (name == null)
                {
                    result.Skipped.Add(url);
                    Replace(link, link.IsImage ? "[画像: " + (label.Length > 0 ? label : url) + "]" : (label.Length > 0 ? label : url));
                    continue;
                }
                var image = link.IsImage && ImageExtensions.Contains(Path.GetExtension(name));
                Part part;
                if (!byName.TryGetValue(name, out part))
                {
                    part = new Part { Name = name, Bytes = Read(Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar))), Inline = image };
                    if (image) part.ContentId = MimeUtils.GenerateMessageId();
                    byName[name] = part;
                    result.Parts.Add(part);
                }
                else if (image && !part.Inline)
                {
                    // 同じファイルを、先に添付のリンク・後で画像として書いた: 埋め込みにする（添付は1つでよい）
                    part.Inline = true;
                    part.ContentId = MimeUtils.GenerateMessageId();
                }
                if (image) link.Url = "cid:" + part.ContentId;
                else Replace(link, (label.Length > 0 ? label : Path.GetFileName(name)) + "（添付: " + Path.GetFileName(name) + "）");
            }
            if (forDraft)
            {
                foreach (var image in result.Parts.Where(part => part.Inline && part.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    var json = image.Name.Substring(0, image.Name.Length - 4) + ".json";
                    var full = Path.Combine(folder, json.Replace('/', Path.DirectorySeparatorChar));
                    if (byName.ContainsKey(json) || !File.Exists(full)) continue;
                    var part = new Part { Name = json, Bytes = Read(full), Inline = false };
                    byName[json] = part;
                    result.Parts.Add(part);
                }
            }
            using (var writer = new StringWriter())
            {
                var renderer = new HtmlRenderer(writer);
                Pipeline.Setup(renderer);
                renderer.Render(document);
                writer.Flush();
                result.Html = Wrap(writer.ToString());
            }
            return result;
        }

        /// <summary>送る形を BodyBuilder に入れる（文字・HTML・埋め込みの画像・添付）。</summary>
        public static void Fill(BodyBuilder builder, Result result)
        {
            builder.TextBody = result.Text;
            builder.HtmlBody = result.Html;
            foreach (var part in result.Parts)
            {
                var fileName = Path.GetFileName(part.Name);
                var entity = part.Inline ? builder.LinkedResources.Add(fileName, part.Bytes) : builder.Attachments.Add(fileName, part.Bytes);
                if (part.Inline) entity.ContentId = part.ContentId;
                entity.Headers.Add(FileHeader, part.Name);
            }
        }

        /// <summary>Tsuzuri の書く画面で書いたメールか（文字の部分を Markdown として開き直せる）。</summary>
        public static bool IsOurs(MimeMessage message)
        {
            return message != null && message.Headers.Contains(MarkdownHeader);
        }

        /// <summary>
        /// 下書きを書く画面で開き直すとき、Markdown の元の字と、添付フォルダの中にあったファイル（X-Tsuzuri-File の付いた部品）を戻す。
        /// ファイルは folder に書き、戻したもの（名前）を返す。名前が添付フォルダの外を指していれば戻さない。
        /// 戻すのは、本文の Markdown から参照されている名前（と、参照されている .png の図の .json）だけ（下書きのフォルダに細工した部品を置かれても、
        /// 本文に無いファイル（a.exe など）を手元に書かないように。2026-11-29 のレビュー）。
        /// </summary>
        public static List<MimeEntity> Restore(MimeMessage message, string folder, out string markdown)
        {
            markdown = message.TextBody ?? string.Empty;
            markdown = markdown.Replace("\r\n", "\n");
            var restored = new List<MimeEntity>();
            var referenced = Referenced(markdown, folder);
            foreach (var part in message.BodyParts.OfType<MimePart>())
            {
                var name = part.Headers[FileHeader];
                if (string.IsNullOrEmpty(name) || part.Content == null) continue;
                var inside = InsideName(folder, name);   // まだ無いファイルを書くので、あるかは見ない。名前はリンクの綴りではないので、「#」「%」もそのまま名前の字（2026-12-15 のレビュー）
                if (inside == null || !referenced.Contains(inside)) continue;
                var path = Path.Combine(folder, inside.Replace('/', Path.DirectorySeparatorChar));
                var directory = Path.GetDirectoryName(path);
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                SafeFile.Write(path, stream => part.Content.DecodeTo(stream));
                restored.Add(part);
            }
            return restored;
        }

        /// <summary>本文から参照されている、添付フォルダの中の名前（ファイルがまだ無くてもよい）と、参照されている .png の図の .json。</summary>
        public static HashSet<string> Referenced(string markdown, string folder)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var document = Markdig.Markdown.Parse((markdown ?? string.Empty).Replace("\r\n", "\n"), Pipeline);
            foreach (var link in document.Descendants<LinkInline>())
            {
                var url = link.Url ?? string.Empty;
                if (url.Length == 0 || IsRemote(url) || url.StartsWith("#", StringComparison.Ordinal)) continue;
                foreach (var name in InsideAll(folder, url))
                {
                    names.Add(name);
                    if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) names.Add(name.Substring(0, name.Length - 4) + ".json");
                }
            }
            return names;
        }

        private static readonly System.Text.RegularExpressions.Regex PageMarker = new System.Text.RegularExpressions.Regex(@"(?m)^( {0,3})<!--page:");

        /// <summary>
        /// 書く画面の本文の行頭の「&lt;!--page: …--&gt;」を「&lt;!-- page: …--&gt;」にする（書く画面は文書の読み込みを使うので、その行でページに分けられ、後ろが本文から落ちた。
        /// 2026-11-29 の別のスレッドのレビュー）。HTML のタグは字のまま出すので、見た目は空白が1つ増えるだけ。
        /// </summary>
        public static string EscapePageMarkers(string markdown)
        {
            return PageMarker.Replace(markdown ?? string.Empty, "$1<!-- page:");
        }

        private static bool IsRemote(string url)
        {
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("cid:", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// リンク先の読み方の候補（試す順）。書いたままの綴り → %XX を解いたもの → 「#」から後ろ（ページの中の場所）を除いた綴り → それを解いたもの。
        /// Tsuzuri はファイルの名前をそのままリンクに書くので、書いたままの名前のファイルを先に探す（2026-12-15 のレビュー。前は「#」から後ろを先に切り、%XX を先に解いていて、
        /// 「quote.pdf#2.pdf」へのリンクで「quote.pdf」が、「quote%201.pdf」へのリンクで「quote 1.pdf」が添付された）。
        /// </summary>
        public static List<string> Candidates(string url)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(url)) return list;
            Action<string> add = text =>
            {
                if (text.Length == 0) return;
                if (!list.Contains(text)) list.Add(text);
                try
                {
                    var decoded = Uri.UnescapeDataString(text);
                    if (decoded.Length > 0 && !list.Contains(decoded)) list.Add(decoded);
                }
                catch (Exception)
                {
                }
            };
            add(url);
            var anchor = url.IndexOf('#');
            if (anchor >= 0) add(url.Substring(0, anchor));
            return list;
        }

        /// <summary>
        /// リンク先が添付フォルダの中のファイルなら、その中の名前（「/」区切り）。外・見つからない（mustExist のとき）・読めない形なら null。
        /// 候補（<see cref="Candidates"/>）を順に探し、初めに当てはまったもの。
        /// </summary>
        public static string Inside(string folder, string url, bool mustExist = true)
        {
            return InsideAll(folder, url, mustExist).FirstOrDefault();
        }

        /// <summary>リンク先の候補のうち、添付フォルダの中を指すものすべて（下書きから戻すファイルを、本文が指しているかを見るとき。どの読み方で指していてもよい）。</summary>
        public static List<string> InsideAll(string folder, string url, bool mustExist = false)
        {
            var found = new List<string>();
            foreach (var candidate in Candidates(url))
            {
                var name = InsideName(folder, candidate, mustExist);
                if (name != null && !found.Contains(name)) found.Add(name);
            }
            return found;
        }

        /// <summary>名前（リンクの綴りではなく、ファイルの名前そのもの。「#」「%」も名前の字）が添付フォルダの中を指すなら、その中の名前（「/」区切り）。外・読めない形なら null。</summary>
        public static string InsideName(string folder, string name, bool mustExist = false)
        {
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(name)) return null;
            try
            {
                var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (Path.IsPathRooted(name) || name.IndexOf(':') >= 0) return null;
                var full = Path.GetFullPath(Path.Combine(root, name));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length == root.Length || (mustExist && !File.Exists(full))) return null;
                return full.Substring(root.Length).Replace(Path.DirectorySeparatorChar, '/');
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[] Read(string path)
        {
            byte[] bytes = null;
            SafeFile.Retry(() =>
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    bytes = memory.ToArray();
                }
            });
            return bytes;
        }

        private static string LabelOf(LinkInline link)
        {
            var text = string.Concat(link.Descendants<LiteralInline>().Select(literal => literal.Content.ToString()));
            return text.Trim();
        }

        /// <summary>リンクを字に置き換える。</summary>
        private static void Replace(LinkInline link, string text)
        {
            link.ReplaceBy(new LiteralInline(text), false);   // リンクの中の字（画像の説明・リンクの字）は写さない（写すと、置き換えた字の後ろに二重に出た）
        }

        /// <summary>メールの HTML の外枠（読みやすい既定の見た目。受け手のメーラーで消えても読めるよう、飾りは控えめに）。</summary>
        private static string Wrap(string body)
        {
            // 書いた本文の見た目は、本文の枠（tsuzuri-body）の中だけに効かせる（2026-12-01。返信・転送で元のメールの HTML をそのまま下に付けるので、
            // 表の罫線・引用の線などが元のメールの表（並べるための表が多い）にまで付かないように。MailQuote）
            return "<!DOCTYPE html>\r\n<html><head><meta charset=\"utf-8\"><style>\r\n"
                   + ".tsuzuri-body{font-family:'Segoe UI','Yu Gothic UI','Meiryo',sans-serif;font-size:14px;line-height:1.6;color:#222;}\r\n"
                   + ".tsuzuri-body blockquote{margin:0 0 0 4px;padding:0 0 0 12px;border-left:3px solid #ccc;color:#555;}\r\n"
                   + ".tsuzuri-body pre{background:#f4f4f4;padding:8px 10px;border-radius:4px;overflow:auto;}\r\n"
                   + ".tsuzuri-body code{font-family:Consolas,'Courier New',monospace;font-size:13px;}\r\n"
                   + ".tsuzuri-body table{border-collapse:collapse;}.tsuzuri-body th,.tsuzuri-body td{border:1px solid #ccc;padding:4px 8px;}.tsuzuri-body th{background:#f4f4f4;}\r\n"
                   + ".tsuzuri-body img{max-width:100%;}\r\n"
                   + "</style></head><body>\r\n<div class=\"tsuzuri-body\">\r\n" + body + "</div>\r\n</body></html>\r\n";
        }
    }
}
