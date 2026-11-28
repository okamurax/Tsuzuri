using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Tsuzuri.Mail
{
    /// <summary>手元に覚えている1通（一覧に出す分だけ。本文は別のファイル）。</summary>
    public sealed class MailItem
    {
        public uint Uid { get; set; }
        /// <summary>送った日時（メールの Date。無ければ受け取った日時）。ローカルの時刻の "yyyy-MM-dd HH:mm"。</summary>
        public string Date { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public string Subject { get; set; }
        public bool Seen { get; set; }
        /// <summary>返信済み（\Answered）。</summary>
        public bool Answered { get; set; }
        /// <summary>旗（\Flagged）。</summary>
        public bool Flagged { get; set; }
        /// <summary>添付があるらしい（本文の作りに添付の部品がある）。</summary>
        public bool Attached { get; set; }
        public string MessageId { get; set; }
        public long Size { get; set; }
    }

    /// <summary>1つのフォルダの手元の一覧（index.json）。</summary>
    public sealed class MailFolderIndex
    {
        public uint UidValidity { get; set; }
        /// <summary>新しい順。</summary>
        public List<MailItem> Messages { get; set; }
    }

    /// <summary>
    /// 手元に貯める場所（2026-11-28。SPEC 23章）。AI もそのまま読めるよう、ふつうのファイルで置く:
    /// &lt;store&gt;\&lt;アカウント&gt;\&lt;フォルダ&gt;\index.json（一覧。新しい順）、&lt;uid&gt;.eml（開いたメールの元の形）、&lt;uid&gt;.txt（開いたメールの見出しと本文の文字）。
    /// フォルダの名前は、サーバーのフォルダの名前に使えない字を「_」にし、重ならないよう短い印を足したもの。
    /// サーバーで消えたメールは、一覧とファイルからも消す（サーバーが元。2026-11-28 の最初の版）。
    /// </summary>
    public static class MailStore
    {
        /// <summary>フォルダやファイルの名前に使える形（使えない字は「_」）。</summary>
        public static string SafeName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder();
            foreach (var c in name ?? string.Empty) builder.Append(invalid.Contains(c) || c < ' ' ? '_' : c);
            var text = builder.ToString().Trim().TrimEnd('.');
            return text.Length == 0 ? "_" : text.Length > 60 ? text.Substring(0, 60) : text;
        }

        public static string AccountFolder(string store, MailAccount account)
        {
            return Path.Combine(store, SafeName(account.Name));
        }

        /// <summary>サーバーのフォルダの手元の場所（名前の字を置き換えても重ならないよう、元の名前の印を足す）。</summary>
        public static string FolderPath(string store, MailAccount account, string fullName)
        {
            string mark;
            using (var sha = SHA1.Create())
                mark = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(fullName ?? string.Empty)), 0, 4).Replace("-", string.Empty).ToLowerInvariant();
            return Path.Combine(AccountFolder(store, account), SafeName(fullName) + "-" + mark);
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        /// <summary>手元の一覧（無い・読めなければ空の一覧）。</summary>
        public static MailFolderIndex Load(string folder)
        {
            try
            {
                var path = Path.Combine(folder, "index.json");
                if (File.Exists(path))
                {
                    var index = Serializer().Deserialize<MailFolderIndex>(File.ReadAllText(path, Encoding.UTF8));
                    if (index != null)
                    {
                        if (index.Messages == null) index.Messages = new List<MailItem>();
                        return index;
                    }
                }
            }
            catch (Exception)
            {
                // 壊れていれば読み直す（サーバーが元）
            }
            return new MailFolderIndex { Messages = new List<MailItem>() };
        }

        /// <summary>一覧を書く（一時ファイルに書いてから入れ替える。途中で止まっても前の一覧が残るように）。</summary>
        public static void Save(string folder, MailFolderIndex index)
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "index.json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, Serializer().Serialize(index), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        public static string EmlPath(string folder, uint uid)
        {
            return Path.Combine(folder, uid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".eml");
        }

        public static string TextPath(string folder, uint uid)
        {
            return Path.Combine(folder, uid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        /// <summary>消えたメールの手元のファイルを消す（無ければ何もしない）。</summary>
        public static void DeleteFiles(string folder, uint uid)
        {
            foreach (var path in new[] { EmlPath(folder, uid), TextPath(folder, uid) })
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>フォルダの中のファイルを全部消す（UIDVALIDITY が変わった。番号が別のメールを指すようになったため）。</summary>
        public static void Clear(string folder)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (var path in Directory.GetFiles(folder)) File.Delete(path);
            }
            catch (Exception)
            {
            }
        }
    }
}
