using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TsuzuriMcp;

namespace Tsuzuri
{
    /// <summary>
    /// 「題を付け直す」（2026-12-14。利用者の希望: 最初の頼みから付けた題が、会話が進むと全然関係なくなる）で Haiku に渡す、会話の抜き書きを作る。
    /// Claude Code の会話の記録（.jsonl。1 行が 1 つの記録）から、利用者が話しかけた文と AI の答えの文だけを取り出し、最初の頼みと最近のやり取りを渡す。
    /// 記録は数百 MB になることがあるので（道具の答えや送った頼みの写しが入る）、頭と終わりだけを読む。画面と Windows に頼らない（tools/note-check で確かめる）。
    /// </summary>
    public static class AiTopicText
    {
        /// <summary>最初の頼みを探す、記録の頭の大きさ。</summary>
        public const int HeadBytes = 2 * 1024 * 1024;

        /// <summary>最近のやり取りを読む、記録の終わりの大きさ。</summary>
        public const int TailBytes = 8 * 1024 * 1024;

        /// <summary>抜き書きの最近のやり取りの文字数の目安（越えたら古い方を落とす）。</summary>
        public const int RecentChars = 6000;

        /// <summary>1 つの発言から使う文字数（利用者・AI）。</summary>
        private const int UserChars = 500;
        private const int AssistantChars = 300;

        /// <summary>会話の記録のファイルから抜き書きを作る。読めない・話しかけた文が無ければ null。</summary>
        public static string ExcerptFromFile(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var length = stream.Length;
                    if (length <= HeadBytes + TailBytes) return Excerpt(null, Lines(Read(stream, 0, (int)length), false));
                    var head = Lines(Read(stream, 0, HeadBytes), true);
                    var tail = Lines(Read(stream, length - TailBytes, TailBytes), true, true);
                    return Excerpt(head, tail);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[] Read(Stream stream, long at, int count)
        {
            var buffer = new byte[count];
            stream.Seek(at, SeekOrigin.Begin);
            var done = 0;
            while (done < count)
            {
                var got = stream.Read(buffer, done, count - done);
                if (got <= 0) break;
                done += got;
            }
            if (done < count) Array.Resize(ref buffer, done);
            return buffer;
        }

        /// <summary>バイトを行に分ける。cutEnd なら終わりの切れた行を、cutStart なら頭の切れた行を捨てる（途中から読んだ所は JSON として読めない）。</summary>
        public static List<string> Lines(byte[] bytes, bool cutEnd, bool cutStart = false)
        {
            var text = new UTF8Encoding(false).GetString(bytes);
            var lines = text.Split('\n').ToList();
            if (cutStart && lines.Count > 0) lines.RemoveAt(0);
            if (cutEnd && lines.Count > 0 && !text.EndsWith("\n", StringComparison.Ordinal)) lines.RemoveAt(lines.Count - 1);
            return lines;
        }

        /// <summary>1 つの発言（利用者か AI か・文）。</summary>
        public sealed class Turn
        {
            public bool User;
            public string Text;
        }

        /// <summary>記録の行から、利用者が話しかけた文と AI の答えの文を並びのまま取り出す（道具の呼び出しと答え・考え・コマンド・差し込まれた文は除く）。</summary>
        public static List<Turn> Turns(IEnumerable<string> lines)
        {
            var turns = new List<Turn>();
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                // 読む前に種類で絞る（記録の大半は道具の答えや送った頼みの写しで、全部を読むと遅い）
                if (line.Length == 0 || !(Has(line, "user") || Has(line, "assistant"))) continue;
                Dictionary<string, object> record;
                try
                {
                    record = Json.Parse(line) as Dictionary<string, object>;
                }
                catch (Exception)
                {
                    continue;
                }
                if (record == null) continue;
                var type = Get(record, "type") as string;
                if (type != "user" && type != "assistant") continue;
                if (True(record, "isMeta") || True(record, "isSidechain") || True(record, "isCompactSummary") || True(record, "isVisibleInTranscriptOnly")) continue;
                var message = Get(record, "message") as Dictionary<string, object>;
                if (message == null) continue;
                var content = Get(message, "content");
                var parts = new List<string>();
                var text = content as string;
                if (text != null) parts.Add(text);
                var blocks = content as List<object>;
                if (blocks != null)
                {
                    foreach (var item in blocks)
                    {
                        var block = item as Dictionary<string, object>;
                        if (block != null && Get(block, "type") as string == "text")
                        {
                            var part = Get(block, "text") as string;
                            if (part != null) parts.Add(part);
                        }
                    }
                }
                var joined = Clean(string.Join("\n", parts), type == "user");
                if (joined.Length > 0) turns.Add(new Turn { User = type == "user", Text = joined });
            }
            return turns;
        }

        /// <summary>
        /// 発言の文を整える（差し込まれた &lt;system-reminder&gt; などを除き、空白を詰める）。
        /// 利用者の発言のうち、スラッシュコマンド（&lt;command-name&gt; など）・その出力・中断の印は、話しかけた文ではないので空にする。
        /// </summary>
        public static string Clean(string text, bool user)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            text = Regex.Replace(text, @"<system-reminder>.*?</system-reminder>", " ", RegexOptions.Singleline);
            var trimmed = text.Trim();
            if (user && (trimmed.StartsWith("<command-", StringComparison.Ordinal) || trimmed.StartsWith("<local-command-", StringComparison.Ordinal) ||
                         trimmed.StartsWith("[Request interrupted", StringComparison.Ordinal) || trimmed.StartsWith("Caveat:", StringComparison.Ordinal)))
                return string.Empty;
            var chars = trimmed.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
            return Regex.Replace(new string(chars), @"\s{2,}", " ").Trim();
        }

        /// <summary>
        /// 抜き書きを作る。head は記録の頭の行（最初の頼みを探す。null なら tail と同じ所から）、tail は最近のやり取りを探す行。
        /// 最近の発言を新しい方から RecentChars まで取り、最初の頼みがそこに入っていなければ頭に足す。話しかけた文が 1 つも無ければ null。
        /// </summary>
        public static string Excerpt(IEnumerable<string> head, IEnumerable<string> tail)
        {
            var recent = Turns(tail);
            var first = (head != null ? Turns(head) : recent).FirstOrDefault(turn => turn.User);
            if (first == null && !recent.Any(turn => turn.User)) return null;
            var picked = new List<Turn>();
            var total = 0;
            for (var i = recent.Count - 1; i >= 0 && total < RecentChars; i--)
            {
                picked.Insert(0, recent[i]);
                total += Cut(recent[i]).Length;
            }
            var text = new StringBuilder();
            text.Append("<conversation>\n");
            // 頭を別に読んだときは、頭と終わりは重ならない（ファイルが HeadBytes + TailBytes より大きいときだけ分けて読む）
            var firstIncluded = head == null && picked.Any(turn => ReferenceEquals(turn, first));
            if (first != null && !firstIncluded)
            {
                text.Append("[利用者・最初の頼み] ").Append(Escape(Cut(first))).Append('\n');
                text.Append("（中略）\n");
            }
            foreach (var turn in picked) text.Append(turn.User ? "[利用者] " : "[AI] ").Append(Escape(Cut(turn))).Append('\n');
            text.Append("</conversation>");
            return text.ToString();
        }

        private static string Cut(Turn turn)
        {
            var max = turn.User ? UserChars : AssistantChars;
            return turn.Text.Length > max ? turn.Text.Substring(0, max) + "…" : turn.Text;
        }

        private static string Escape(string text)
        {
            // 囲みの印に見えるもの（大文字小文字・空白・属性の違いも）は崩す（2026-12-14 のレビュー）
            return Regex.Replace(text, @"<\s*/?\s*conversation\b[^>]*>", match => "＜" + match.Value.Substring(1), RegexOptions.IgnoreCase);
        }

        /// <summary>行に "type":"種類" があるか（空白の有る無しどちらも）。</summary>
        private static bool Has(string line, string type)
        {
            return line.IndexOf("\"type\":\"" + type + "\"", StringComparison.Ordinal) >= 0 || line.IndexOf("\"type\": \"" + type + "\"", StringComparison.Ordinal) >= 0;
        }

        private static object Get(Dictionary<string, object> map, string key)
        {
            object value;
            return map.TryGetValue(key, out value) ? value : null;
        }

        private static bool True(Dictionary<string, object> map, string key)
        {
            return Get(map, key) is bool && (bool)Get(map, key);
        }

        /// <summary>
        /// 答えから題を取り出す（最初の空でない行。前後の引用符・記号・句点と「題:」を外す。括弧は、題の全体を囲んでいるときだけ外す）。
        /// 題にしては長すぎる答え（頼みへの返事を返したなど）は捨てる。
        /// </summary>
        public static string Answer(string answer, int maxLength)
        {
            var line = (answer ?? string.Empty).Replace("\r", "").Split('\n').Select(part => part.Trim()).FirstOrDefault(part => part.Length > 0);
            if (line == null) return null;
            line = TrimTopicMarks(line);
            foreach (var head in new[] { "題:", "題：", "タイトル:", "タイトル：" })
            {
                if (line.StartsWith(head, StringComparison.Ordinal)) line = TrimTopicMarks(line.Substring(head.Length));
            }
            if (line.Length == 0 || line.Length > maxLength) return null;
            return line;
        }

        /// <summary>
        /// 題の前後の飾りを外す。引用符・記号・句点・空白は前後から外し、括弧（「」『』（）()【】“”）は前後の対で全体を囲んでいるときだけ外す
        /// （前は括弧も前後から外していたので、長い題の「…（要約保存・ボタン）」の終わりの括弧だけが消えた。2026-12-14）。
        /// </summary>
        private static string TrimTopicMarks(string line)
        {
            var marks = new[] { '"', '\'', '`', '*', '#', '。', ' ', '　' };
            var pairs = new[] { "「」", "『』", "（）", "()", "【】", "“”" };
            while (true)
            {
                var before = line;
                line = line.Trim(marks);
                foreach (var pair in pairs)
                {
                    if (line.Length >= 2 && line[0] == pair[0] && line[line.Length - 1] == pair[1] && line.IndexOf(pair[1]) == line.Length - 1)
                        line = line.Substring(1, line.Length - 2);
                }
                if (line == before) return line;
            }
        }
    }
}
