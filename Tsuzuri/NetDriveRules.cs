using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Tsuzuri
{
    /// <summary>Tsuzuri が使っているドライブの割り当て（X: → \\server\share）。</summary>
    internal struct NetDriveMap
    {
        public char Letter;
        /// <summary>割り当て先（\\server\share。終わりに \ は付かない）。</summary>
        public string Root;

        public NetDriveMap(char letter, string root)
        {
            Letter = char.ToUpperInvariant(letter);
            Root = root;
        }
    }

    /// <summary>覚え書きの 1 行（どの文字をどこに割り当てたか）。</summary>
    internal sealed class NetDriveRecord
    {
        public char Letter;
        public string Root;
        /// <summary>いつも 0（前は、割り当てた Tsuzuri のプロセスの番号を入れていた。今は、割り当て中のものはプロセスごとの覚え書きに書く。FormatOwned）。</summary>
        public int Owner;
    }

    /// <summary>
    /// プロジェクトフォルダがネットワークのパス（\\server\share\…）のときのドライブの割り当ての、文字だけで決まる決まり（2026-12-15。利用者の希望。割り当てるのは NetDrive.cs）。
    /// 画面と Windows に頼らないので、tools/net-drive-check で確かめる。
    /// ・割り当てるのは共有の根（\\server\share）。その下のパスは X:\… と行き来できる
    /// ・\\?\・\\.\ で始まるもの（デバイスの名前）は扱わない
    /// ・行き来で字を落とさない・ほかの共有のパスを取り違えない（\\server\share と \\server\share2 は別）
    /// </summary>
    internal static class NetDriveRules
    {
        /// <summary>
        /// ネットワークのパスを、共有の根（\\server\share）と、その下（先頭の \ なし。根そのものなら空）に分ける。ネットワークのパスでなければ false。
        /// 区切りは \ と / のどちらでも読む（根は \ にそろえる。下は元の字のまま）。
        /// </summary>
        public static bool Split(string path, out string root, out string rest)
        {
            root = null;
            rest = null;
            if (string.IsNullOrEmpty(path) || path.Length < 5) return false;
            if (!IsSlash(path[0]) || !IsSlash(path[1])) return false;
            // \\?\C:\…・\\.\pipe\… はデバイスの名前で、共有ではない
            if (path[2] == '?' || path[2] == '.') return false;
            var serverEnd = NextSlash(path, 2);
            if (serverEnd <= 2 || serverEnd + 1 >= path.Length) return false;
            var shareEnd = NextSlash(path, serverEnd + 1);
            if (shareEnd < 0) shareEnd = path.Length;
            if (shareEnd == serverEnd + 1) return false;   // \\server\\…
            var server = path.Substring(2, serverEnd - 2);
            var share = path.Substring(serverEnd + 1, shareEnd - serverEnd - 1);
            if (server.Trim().Length == 0 || share.Trim().Length == 0) return false;
            root = @"\\" + server + @"\" + share;
            rest = shareEnd < path.Length ? path.Substring(shareEnd + 1) : string.Empty;
            return true;
        }

        /// <summary>
        /// 打った字が、サーバーだけ（\\server・\\192.168.0.10・//server・終わりに \ が付いたもの・裸の IPv4 のアドレス）か（2026-12-16。ファイラーのアドレスの欄で、
        /// 共有の名前まで打たなくても、そのサーバーの共有を並べるため）。共有の名前まであるもの・ドライブのパス・デバイスの名前（\\?\・\\.\）は false。
        /// </summary>
        public static bool ServerOnly(string typed, out string server)
        {
            server = null;
            if (string.IsNullOrEmpty(typed)) return false;
            var text = typed.Trim();
            if (text.Length >= 3 && IsSlash(text[0]) && IsSlash(text[1]))
            {
                if (text[2] == '?' || text[2] == '.') return false;
                var end = NextSlash(text, 2);
                var name = end < 0 ? text.Substring(2) : text.Substring(2, end - 2);
                // サーバーの名前のあとは、区切りだけ（何か続けば、共有の名前まである）
                if (end >= 0)
                    for (var i = end; i < text.Length; i++)
                        if (!IsSlash(text[i])) return false;
                if (!IsServerName(name)) return false;
                server = name;
                return true;
            }
            if (IsIpv4(text))
            {
                server = text;
                return true;
            }
            return false;
        }

        private static bool IsServerName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 255) return false;
            foreach (var c in name)
                if (c <= ' ' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || c == '\\' || c == '/') return false;
            return true;
        }

        private static bool IsIpv4(string text)
        {
            var parts = text.Split('.');
            if (parts.Length != 4) return false;
            foreach (var part in parts)
            {
                if (part.Length == 0 || part.Length > 3) return false;
                var value = 0;
                foreach (var c in part)
                {
                    if (c < '0' || c > '9') return false;
                    value = value * 10 + (c - '0');
                }
                if (value > 255) return false;
            }
            return true;
        }

        /// <summary>
        /// ネットワークのパスを、割り当てたドライブのパスにする（\\server\share\a\b → X:\a\b）。当てはまる割り当てが無ければ、元のまま。
        /// </summary>
        public static string ToDrive(string path, IEnumerable<NetDriveMap> maps)
        {
            string root, rest;
            if (maps == null || !Split(path, out root, out rest)) return path;
            foreach (var map in maps)
                if (string.Equals(map.Root, root, StringComparison.OrdinalIgnoreCase))
                    return map.Letter + @":\" + rest;
            return path;
        }

        /// <summary>
        /// 割り当てたドライブのパスを、ネットワークのパスに戻す（X:\a\b・X:/a/b・X: → \\server\share\a\b）。当てはまる割り当てが無ければ、元のまま。
        /// X:a（そのドライブの今のフォルダからの相対）は、どこを指すか文字だけでは決まらないので、戻さない。
        /// </summary>
        public static string ToUnc(string path, IEnumerable<NetDriveMap> maps)
        {
            if (maps == null || string.IsNullOrEmpty(path) || path.Length < 2 || path[1] != ':') return path;
            if (path.Length > 2 && !IsSlash(path[2])) return path;
            var letter = char.ToUpperInvariant(path[0]);
            foreach (var map in maps)
            {
                if (map.Letter != letter) continue;
                var rest = path.Length > 3 ? path.Substring(3) : string.Empty;
                return rest.Length > 0 ? map.Root + @"\" + rest : map.Root;
            }
            return path;
        }

        /// <summary>
        /// 文（コマンドなど）の中の、割り当てたドライブで始まるパスを、ネットワークのパスに書き換えた文（AI に渡さない場所の確かめで、ドライブの呼び名でも見つけるため）。
        /// 書き換える所が無ければ、元の文そのもの（同じ参照）。X: の前が名前の字（英数字・_）なら、ほかの語の途中なので替えない。Git Bash の /x/… も替える。
        /// X:名前（そのドライブの今のフォルダからの相対）は、cwd がそのドライブの上ならそのフォルダの下として、そうでなければ共有の根の下として書き換える
        /// （どこを指すか文字だけでは決まらないので、確かめる側に倒して、見つけられる形にする）。
        /// </summary>
        public static string ToUncText(string text, IEnumerable<NetDriveMap> maps, string cwd = null)
        {
            if (string.IsNullOrEmpty(text) || maps == null) return text;
            var result = text;
            foreach (var map in maps)
            {
                var lower = char.ToLowerInvariant(map.Letter);
                var upper = map.Letter;
                var root = map.Root;
                var here = root;
                if (!string.IsNullOrEmpty(cwd) && cwd.Length >= 2 && cwd[1] == ':' && char.ToUpperInvariant(cwd[0]) == upper && (cwd.Length == 2 || IsSlash(cwd[2])))
                    here = ToUnc(cwd, new[] { map }).TrimEnd('\\', '/');
                // X:名前（相対）。先に替える（下の X:\ の形とは重ならない）
                result = Regex.Replace(result, @"(?<![A-Za-z0-9_])[" + lower + upper + @"]:(?=[^\\/\s""';|&<>)])", (here + @"\").Replace("$", "$$"));
                // X:\ ・X:/ ・X:（語の終わり）
                result = Regex.Replace(result, @"(?<![A-Za-z0-9_])[" + lower + upper + @"]:(?=[\\/]|$|[\s""';|&<>)])", root.Replace("$", "$$"));
                // Git Bash・MSYS の /x/…（前が空白・引用符・= などのときだけ。URL の途中の /x/ を替えない）
                result = Regex.Replace(result, @"(?<=^|[\s""'=(,;|&<>])/[" + lower + upper + @"](?=/|$|[\s""';|&<>)])", root.Replace("$", "$$"));
            }
            return result == text ? text : result;
        }

        /// <summary>
        /// 割り当てる文字を選ぶ。前に同じ所に使った文字（remembered）が空いていれば、それ（Claude Code の会話は起動したフォルダのパスごとに残るので、文字が変わると続きを開けない）。
        /// 無ければ Z から D へ下りて、空いているもの。used は今ふさがっている文字。ほかの所のために覚えている文字は、できれば避ける。空きが無ければ '\0'。
        /// </summary>
        public static char Pick(string root, ICollection<char> used, IEnumerable<NetDriveRecord> records)
        {
            var known = (records ?? Enumerable.Empty<NetDriveRecord>()).ToList();
            var same = known.FirstOrDefault(record => string.Equals(record.Root, root, StringComparison.OrdinalIgnoreCase));
            if (same != null && IsLetter(same.Letter) && !Used(used, same.Letter)) return char.ToUpperInvariant(same.Letter);
            var others = new HashSet<char>(known.Where(record => !string.Equals(record.Root, root, StringComparison.OrdinalIgnoreCase)).Select(record => char.ToUpperInvariant(record.Letter)));
            // まず、ほかの所のために覚えている文字を避けて探す。無ければ、それも使う
            for (var pass = 0; pass < 2; pass++)
                for (var letter = 'Z'; letter >= 'D'; letter--)
                    if (!Used(used, letter) && (pass == 1 || !others.Contains(letter))) return letter;
            return '\0';
        }

        /// <summary>覚え書きを読む（1 行に「文字 TAB 割り当て先 TAB 持ち主のプロセスの番号」。形の違う行は捨てる）。</summary>
        public static List<NetDriveRecord> ParseRecords(string text)
        {
            var records = new List<NetDriveRecord>();
            foreach (var line in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                var parts = line.Split('\t');
                string root, rest;
                int owner;
                if (parts.Length != 3 || parts[0].Length != 1 || !IsLetter(parts[0][0])) continue;
                if (!Split(parts[1], out root, out rest) || rest.Length != 0 || root != parts[1]) continue;
                if (!int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out owner)) continue;
                var letter = char.ToUpperInvariant(parts[0][0]);
                if (records.Any(record => record.Letter == letter)) continue;   // 同じ文字が 2 度（壊れた覚え書き）。先の行だけ
                records.Add(new NetDriveRecord { Letter = letter, Root = root, Owner = owner });
            }
            return records;
        }

        /// <summary>
        /// この Tsuzuri が割り当てたものの覚え書き（プロセスごとのファイル）。1 行目は「logon TAB サインインの印」、あとは「文字 TAB 割り当て先」。
        /// サインインし直すと一時の割り当ては消えるので、印の違う覚え書きの文字は、もう Tsuzuri の割り当てではない（利用者が同じ文字を割り当て直したものを外さない）。
        /// </summary>
        public static string FormatOwned(string logon, IEnumerable<NetDriveMap> maps)
        {
            var text = new StringBuilder();
            text.Append("logon\t").Append((logon ?? string.Empty).Replace("\t", " ").Replace("\n", " ").Replace("\r", " ")).Append('\n');
            foreach (var map in maps) text.Append(char.ToUpperInvariant(map.Letter)).Append('\t').Append(map.Root).Append('\n');
            return text.ToString();
        }

        /// <summary>FormatOwned の逆。1 行目が無い・形が違えば false（何も信じない）。形の違う行・同じ文字の 2 度目は捨てる。</summary>
        public static bool ParseOwned(string text, out string logon, out List<NetDriveMap> maps)
        {
            logon = null;
            maps = new List<NetDriveMap>();
            var lines = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
            var head = lines[0].Split('\t');
            if (head.Length != 2 || head[0] != "logon") return false;
            logon = head[1];
            foreach (var line in lines.Skip(1))
            {
                var parts = line.Split('\t');
                string root, rest;
                if (parts.Length != 2 || parts[0].Length != 1 || !IsLetter(parts[0][0])) continue;
                if (!Split(parts[1], out root, out rest) || rest.Length != 0 || root != parts[1]) continue;
                var letter = char.ToUpperInvariant(parts[0][0]);
                if (maps.Any(map => map.Letter == letter)) continue;
                maps.Add(new NetDriveMap(letter, root));
            }
            return true;
        }

        public static string FormatRecords(IEnumerable<NetDriveRecord> records)
        {
            var text = new StringBuilder();
            foreach (var record in records)
                text.Append(char.ToUpperInvariant(record.Letter)).Append('\t').Append(record.Root).Append('\t')
                    .Append(record.Owner.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            return text.ToString();
        }

        private static bool Used(ICollection<char> used, char letter)
        {
            return used != null && (used.Contains(char.ToUpperInvariant(letter)) || used.Contains(char.ToLowerInvariant(letter)));
        }

        private static bool IsLetter(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        }

        private static bool IsSlash(char c)
        {
            return c == '\\' || c == '/';
        }

        private static int NextSlash(string path, int from)
        {
            for (var index = from; index < path.Length; index++)
                if (IsSlash(path[index])) return index;
            return -1;
        }
    }
}
