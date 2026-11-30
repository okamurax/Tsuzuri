using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MailKit;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// IMAP のやり取りの記録（2026-11-30。利用者のサーバーで、ごみ箱へ移したメールが知らせもなく元のフォルダに戻って見え、推し量っては直せなかったので、サーバーに何を頼み、どう答えたかを残す）。
    /// 置き場所は手元の写し（MailStore）と同じフォルダの imap-log.txt（1 MB を超えたら imap-log.old.txt に回す）。
    /// ログインの命令（AUTHENTICATE・LOGIN とその続き）は書かない（パスワードを残さない）。サーバーの答えは1回分を 400 字までに切る（本文を丸ごと残さない）。
    /// </summary>
    public sealed class MailLog : IProtocolLogger
    {
        /// <summary>書き先（null なら書かない）。MailLink が設定を読んだときに入れる。</summary>
        public static string File;

        private const long Limit = 1024 * 1024;
        private const int ServerCut = 400;
        private static readonly object Lock = new object();
        private static readonly Regex Login = new Regex(@"^\S+ (AUTHENTICATE|LOGIN)\b", RegexOptions.IgnoreCase);
        private static readonly Regex Done = new Regex(@"(^|\n)[A-Za-z0-9]+ (OK|NO|BAD)\b");

        /// <summary>ログインの命令を出してから、サーバーが答えを終えるまで（その間のこちらの行は、パスワードの続きなので書かない）。</summary>
        private bool _hiding;

        public IAuthenticationSecretDetector AuthenticationSecretDetector { get; set; }

        public void LogConnect(Uri uri)
        {
            Write("--- " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " つなぐ " + (uri != null ? uri.Host + ":" + uri.Port : string.Empty));
        }

        public void LogClient(byte[] buffer, int offset, int count)
        {
            var text = Encoding.UTF8.GetString(buffer, offset, count).TrimEnd('\r', '\n');
            if (Login.IsMatch(text))
            {
                _hiding = true;
                var space = text.IndexOf(' ');
                Write("C: " + text.Substring(0, space) + " （ログインの命令。記録しない）");
                return;
            }
            if (_hiding)
            {
                Write("C: （ログインの続き。記録しない）");
                return;
            }
            Write("C: " + text);
        }

        public void LogServer(byte[] buffer, int offset, int count)
        {
            var text = Encoding.UTF8.GetString(buffer, offset, count).TrimEnd('\r', '\n');
            if (_hiding && Done.IsMatch(text)) _hiding = false;
            Write("S: " + (text.Length > ServerCut ? text.Substring(0, ServerCut) + " …（" + text.Length + " 字のうち " + ServerCut + " 字まで）" : text));
        }

        private static void Write(string line)
        {
            var path = File;
            if (string.IsNullOrEmpty(path)) return;
            lock (Lock)
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > Limit)
                    {
                        var old = Path.Combine(info.DirectoryName ?? string.Empty, Path.GetFileNameWithoutExtension(path) + ".old" + Path.GetExtension(path));
                        if (System.IO.File.Exists(old)) System.IO.File.Delete(old);
                        System.IO.File.Move(path, old);
                    }
                    System.IO.File.AppendAllText(path, line + "\n", new UTF8Encoding(false));
                }
                catch (Exception)
                {
                    // 記録できなくても、メールの操作は止めない
                }
            }
        }

        public void Dispose()
        {
        }
    }
}
