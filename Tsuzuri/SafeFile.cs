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
    ///   ドライブが違えば、同じフォルダの一時ファイル（.~番号.tmp）を使う
    /// - 入れ替え・消す・移すは、同期のアプリが握っていて失敗したら（共有違反・ロック違反だけ）、少し待って何度かやり直す（合わせて 5 秒ほど）。ほかの失敗は待たない
    /// - 入れ替え（File.Replace）が使えない所（\\Mac\ 共有など。SPEC 10章）では、元を「名前.old-番号」へ名前替えしてから一時ファイルを本来の名前にし、元を消す
    ///   （前の PageDocument.ReplaceWith と同じ。2026-11-20）。それもできなければ、元の写しを隣（名前.old-番号）に取ってから上書きのコピーで書き、うまくいけば写しを消す。
    ///   失敗したら、書こうとした中身を一時ファイルに・前の中身を写しに残して、その場所を知らせる（写しを取れなければ上書きしない。2026-12-08）
    /// - 新しく作る（CreateNew）は、上書きしない名前替えで置く（確かめてから置くまでの間に同じ名前のファイルが届いても、それを残す。2026-12-08）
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

        /// <summary>試験用（tools/safe-file）。一時ファイルを書き終えて、置く直前に呼ぶ（その間に同じ名前のファイルが届いた場面を作る）。</summary>
        internal static Action<string> TestBeforePut;

        /// <summary>試験用（tools/safe-file）。置く段（"replace"・"rename"・"copy"）を失敗させるなら true（"copy" は、半分だけ書いてから失敗する）。</summary>
        internal static Func<string, bool> TestFail;

        private static bool Fails(string step)
        {
            var fail = TestFail;
            return fail != null && fail(step);
        }

        /// <summary>
        /// 新しいファイルを作る（2026-12-08 のレビュー）。同じ名前のファイルがもうあれば、それに触れずに false（確かめてから置くまでの間に、同期や AI が同じ名前のファイルを作っても上書きしない）。
        /// 一時ファイルに書き終えてから、上書きしない名前替え（File.Move）で置く。Write は今あるファイルを置き換えるので、新しく作るときには使わない。
        /// </summary>
        public static bool CreateNew(string path, byte[] bytes)
        {
            return CreateNew(path, stream => stream.Write(bytes, 0, bytes.Length));
        }

        /// <summary>CreateNew の、中身を write で書くもの（大きなファイルを写すときに、全部を読み込まない）。</summary>
        public static bool CreateNew(string path, Action<Stream> write)
        {
            path = Path.GetFullPath(path);
            if (File.Exists(path)) return false;
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            var temp = TempPath(path);
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    write(stream);
                    stream.Flush(true);
                }
                var before = TestBeforePut;
                if (before != null) before(path);
                try
                {
                    Retry(() => File.Move(temp, path));   // 行き先があれば投げる（上書きしない）
                    return true;
                }
                catch (IOException) when (File.Exists(path) && File.Exists(temp))
                {
                    return false;   // 先にできていた。その中身を残す
                }
            }
            finally
            {
                TryDelete(temp);
            }
        }

        /// <summary>
        /// write で一時ファイルに書き、終わったら path と入れ替える（write は path を直に開かない）。中身が今のファイルと同じなら入れ替えず false。
        /// 置けなかったときは、一時ファイルを消さずに、その場所を書いた IOException を投げる。
        /// </summary>
        public static bool Write(string path, Action<Stream> write)
        {
            path = Path.GetFullPath(path);
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            var temp = TempPath(path);
            var keep = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    write(stream);
                    stream.Flush(true);
                }
                var before = TestBeforePut;
                if (before != null) before(path);
                if (Same(temp, path)) return false;
                try
                {
                    Put(temp, path);
                }
                catch (Kept)
                {
                    keep = true;
                    throw;
                }
                return true;
            }
            finally
            {
                if (!keep) TryDelete(temp);
            }
        }

        /// <summary>置けなかったので、書こうとした中身を一時ファイルに残した。</summary>
        private sealed class Kept : IOException
        {
            public Kept(string message, Exception inner) : base(message, inner)
            {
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

        /// <summary>一時ファイルを path に置く（入れ替え → 名前替えでの入れ替え → 元の写しを取ってから上書きのコピーの順）。</summary>
        private static void Put(string temp, string path)
        {
            if (!File.Exists(path))
            {
                Retry(() => File.Move(temp, path));
                return;
            }
            try
            {
                if (Fails("replace")) throw new IOException("試験: 入れ替えられない");
                Retry(() => File.Replace(temp, path, null, true));
                return;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PlatformNotSupportedException)
            {
                // 入れ替えに対応していない所（\\Mac\ 共有など）・別のドライブ。名前替えで入れ替える
            }

            var old = path + ".old-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var moved = false;
            try
            {
                if (Fails("rename")) throw new IOException("試験: 名前を替えられない");
                Retry(() => File.Move(path, old));
                moved = true;
                Retry(() => File.Move(temp, path));
                TryDelete(old);   // ここは \\Mac\ 共有のふだんの保存の道。握られていても待たない（待つと保存のたびに画面が止まりうる）
                return;
            }
            catch (Exception)
            {
                // 一時ファイルを本来の名前にできなかった。元を戻してから、上書きのコピーで代える
                if (moved && !File.Exists(path))
                {
                    try
                    {
                        File.Move(old, path);
                        moved = false;
                    }
                    catch (Exception)
                    {
                        // 戻せなくても、下のコピーで本来の名前に書く（元の中身は .old に残る）
                    }
                }
            }

            // 最後の手段: 本来の名前に上書きで書く（名前は替えられないが書ける所。ほかのアプリが握っているときなど）。
            // 上書きは途中で切れる（容量・共有が切れた）と元の中身が半分になるので、先に元の写しを隣に取る（2026-12-08 のレビュー。前は写しを取らずに上書きし、
            // 途中で切れると元の中身を戻せなかった）。写しを取れなければ上書きしない（書こうとした中身は一時ファイルに残す）
            string copied = null;
            if (!(moved && File.Exists(old)) && File.Exists(path))
            {
                copied = old;
                try
                {
                    Retry(() => File.Copy(path, copied, false));
                }
                catch (Exception ex)
                {
                    TryDelete(copied);
                    throw new Kept("保存できませんでした（元の中身の写しを取れないので、上書きしていません。元のファイルはそのままです）。書こうとした中身の全部は " + temp + " に残っています。" + ex.Message, ex);
                }
            }

            try
            {
                if (Fails("copy"))
                {
                    var half = File.ReadAllBytes(temp);
                    File.WriteAllBytes(path, half.Take(half.Length / 2).ToArray());
                    throw new IOException("試験: 写している途中で切れた");
                }
                Retry(() => File.Copy(temp, path, true));
            }
            catch (Exception ex)
            {
                throw new Kept("書き込みの途中で失敗しました。書こうとした中身の全部は " + temp + " に残っています"
                               + (moved || copied != null ? "（前の中身は " + old + "）" : string.Empty) + "。" + ex.Message, ex);   // 共有が切れて今は見えなくても、場所は知らせる
            }
            if (copied != null) DeleteQuietly(copied);
            if (moved) TryDelete(old);   // 自分で退かしたものだけ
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
        /// <summary>from を写して、新しいファイル to を作る（to がもうあれば、それに触れずに false。CreateNew と同じ）。</summary>
        public static bool CopyNew(string from, string to)
        {
            return CreateNew(to, stream =>
            {
                using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    source.CopyTo(stream);
            });
        }

        public static bool Copy(string from, string to)
        {
            return Write(to, stream =>
            {
                using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    source.CopyTo(stream);
            });
        }

        /// <summary>消す（握られていれば待ってやり直す。それでも消せなければ諦める）。元の写し（.old-番号）を、同期のアプリが開いた直後でも残さないように。</summary>
        private static void DeleteQuietly(string path)
        {
            try
            {
                Delete(path);
            }
            catch (Exception)
            {
            }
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

        /// <summary>
        /// 同期のアプリなどが握っていて失敗したら（共有違反 32・ロック違反 33）、少し待って何度かやり直す。ほかの失敗（対応していない・無い・権限）はすぐ投げる
        /// （どの失敗でも待つと、入れ替えに対応していない \\Mac\ 共有で保存のたびに 5 秒待った。2026-11-28 の確かめ）。
        /// </summary>
        public static void Retry(Action action)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (IOException ex) when (Locked(ex) && attempt < Waits.Length)
                {
                    Thread.Sleep(Waits[attempt]);
                }
            }
        }

        private static bool Locked(IOException ex)
        {
            var code = ex.HResult & 0xFFFF;
            return code == 32 || code == 33;
        }
    }
}
