using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Tsuzuri
{
    /// <summary>
    /// ファイルの書き込みを、Dropbox などの同期の中でも競合しにくくする（2026-11-28。利用者の判断。Tsuzuri・AiLink の本体と文書は Dropbox の中にあり、書くたびに同期が走る）。
    /// 使う場所は1台だけで、手元がいつも最新（サーバー側から変わることはまずない）。それでも、同期のアプリがファイルを読んでいる・握っている間に書くと、
    /// 書けない・中途半端に読まれる・「競合したコピー」が作られることがある。そこで書くときは、いつもここを通す:
    /// - 中身が同じなら書かない（触らなければ同期も走らない）
    /// - 一時ファイルは同期の外（%LOCALAPPDATA%\Tsuzuri\write-temp）に書き、書き終えてから入れ替える（同じドライブなら File.Replace。一時ファイルを同期させず、半分だけ書いたファイルも読ませない）。
    ///   ドライブが違えば、同じフォルダの隠しファイルの一時ファイルを使う
    /// - 入れ替え・消す・移すは、同期のアプリが握っていて失敗したら、少し待って何度かやり直す（合わせて 5 秒ほど）
    /// - 入れ替えができなければ、上書きのコピーで書く（消してから作り直すことはしない。同期から見て別のファイルにならないように）
    /// </summary>
    public static class SafeFile
    {
        /// <summary>やり直すときの待ち（ミリ秒）。合わせて 5 秒ほど。</summary>
        private static readonly int[] Waits = { 50, 100, 200, 300, 500, 750, 1000, 1000, 1000 };

        private static string TempFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "write-temp"); }
        }

        /// <summary>文字を書く（encoding の BOM の有無もそのまま）。中身が同じで書かなかったら false。</summary>
        public static bool WriteAllText(string path, string text, Encoding encoding)
        {
            var preamble = encoding.GetPreamble();
            var body = encoding.GetBytes(text ?? string.Empty);
            var bytes = new byte[preamble.Length + body.Length];
            Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
            Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
            return WriteAllBytes(path, bytes);
        }

        /// <summary>UTF-8（BOM なし）で文字を書く。</summary>
        public static bool WriteAllText(string path, string text)
        {
            return WriteAllText(path, text, new UTF8Encoding(false));
        }

        /// <summary>行を書く（File.WriteAllLines と同じく、どの行の後ろにも改行）。</summary>
        public static bool WriteAllLines(string path, IEnumerable<string> lines, Encoding encoding)
        {
            var builder = new StringBuilder();
            foreach (var line in lines) builder.Append(line).Append(Environment.NewLine);
            return WriteAllText(path, builder.ToString(), encoding);
        }

        public static bool WriteAllLines(string path, IEnumerable<string> lines)
        {
            return WriteAllLines(path, lines, new UTF8Encoding(false));
        }

        /// <summary>バイト列を書く。中身が同じで書かなかったら false。</summary>
        public static bool WriteAllBytes(string path, byte[] bytes)
        {
            return Write(path, stream => stream.Write(bytes, 0, bytes.Length));
        }

        /// <summary>
        /// write で一時ファイルに書き、終わったら path と入れ替える（write は path を直に開かない）。中身が今のファイルと同じなら入れ替えず false。
        /// </summary>
        public static bool Write(string path, Action<Stream> write)
        {
            path = Path.GetFullPath(path);
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            var temp = TempPath(path);
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    write(stream);
                if (Same(temp, path)) return false;
                Put(temp, path);
                return true;
            }
            finally
            {
                TryDelete(temp);
            }
        }

        /// <summary>一時ファイルの場所（同じドライブなら同期の外。違えば同じフォルダの隠しファイル）。</summary>
        private static string TempPath(string path)
        {
            var name = Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var outside = TempFolder;
                if (string.Equals(Path.GetPathRoot(outside), Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(outside);
                    return Path.Combine(outside, name);
                }
            }
            catch (Exception)
            {
                // 同期の外に作れなければ、同じフォルダに
            }
            return Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, ".~" + name);
        }

        /// <summary>二つのファイルの中身が同じか（path が無ければ false）。</summary>
        private static bool Same(string temp, string path)
        {
            try
            {
                var target = new FileInfo(path);
                if (!target.Exists || target.Length != new FileInfo(temp).Length) return false;
                byte[] current = null;
                Retry(() => current = File.ReadAllBytes(path));
                var written = File.ReadAllBytes(temp);
                return current != null && current.SequenceEqual(written);
            }
            catch (Exception)
            {
                return false;   // 比べられなければ書く
            }
        }

        /// <summary>一時ファイルを path に置く（入れ替え。できなければ上書きのコピー）。</summary>
        private static void Put(string temp, string path)
        {
            if (!File.Exists(path))
            {
                Retry(() => File.Move(temp, path));
                return;
            }
            try
            {
                Retry(() => File.Replace(temp, path, null, true));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // 入れ替えられない（別のドライブ・読み取り専用・握られたまま など）。上書きのコピーで書く（消して作り直すことはしない）
                Retry(() => File.Copy(temp, path, true));
            }
        }

        /// <summary>消す（無ければ何もしない。握られていれば待ってやり直す）。</summary>
        public static void Delete(string path)
        {
            if (!File.Exists(path)) return;
            Retry(() =>
            {
                if (File.Exists(path)) File.Delete(path);
            });
        }

        /// <summary>移す（握られていれば待ってやり直す）。</summary>
        public static void Move(string from, string to)
        {
            Retry(() => File.Move(from, to));
        }

        /// <summary>写す（上書き。中身が同じなら写さない）。</summary>
        public static bool Copy(string from, string to)
        {
            return Write(to, stream =>
            {
                using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    source.CopyTo(stream);
            });
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>同期のアプリなどが握っていて失敗したら（共有違反・アクセス拒否）、少し待って何度かやり直す。最後の失敗はそのまま投げる。</summary>
        public static void Retry(Action action)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && !(ex is FileNotFoundException) && !(ex is DirectoryNotFoundException) && attempt < Waits.Length)
                {
                    Thread.Sleep(Waits[attempt]);
                }
            }
        }
    }
}
