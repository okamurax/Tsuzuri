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
        /// <summary>CC（2026-12-01 から。宛先の候補に使う。それより前に読んだメールには無い）。</summary>
        public string Cc { get; set; }
        public string Subject { get; set; }
        public bool Seen { get; set; }
        /// <summary>返信済み（\Answered）。</summary>
        public bool Answered { get; set; }
        /// <summary>旗（\Flagged）。</summary>
        public bool Flagged { get; set; }
        /// <summary>添付があるらしい（本文の作りに添付の部品がある）。</summary>
        public bool Attached { get; set; }

        /// <summary>
        /// この UID が属するフォルダの UIDVALIDITY（一覧に出すときに付ける。index.json には書かない）。操作のときはこの値をサーバーと比べ、違えば何もしない
        /// （出したあとに番号が振り直されて、同じ UID が別のメールを指していても、それを消さないように。2026-11-28 のレビュー）。
        /// </summary>
        [ScriptIgnore]
        public uint UidValidity { get; set; }
        public string MessageId { get; set; }
        public long Size { get; set; }

        /// <summary>
        /// 本文の頭（2026-11-30 は下書きの段だけで読み、件名の無い下書きを見分けた）。2026-12-04 から一覧の件名の後ろにも出し、index.json にも書く（一度読んだら次からはサーバーに聞かない）。
        /// まだ読んでいなければ null、本文が無ければ空の文字。
        /// </summary>
        public string Preview { get; set; }
    }

    /// <summary>1つのフォルダの手元の一覧（index.json）。</summary>
    public sealed class MailFolderIndex
    {
        /// <summary>この一覧の UID が属する UIDVALIDITY（サーバーで番号が振り直されたら変わる。操作のときに比べ、違えば何もしない）。</summary>
        public uint UidValidity { get; set; }

        /// <summary>新しい順。</summary>
        public List<MailItem> Messages { get; set; }

        /// <summary>
        /// PST の一覧を、検索の写しができる前に作った（差出人は名前だけで、宛先・CC・Message-ID が無い）。写しができたら、次に読み直すときに写しから作り直す
        /// （PST から全部の項目を読むと、数万通のフォルダで一覧がいつまでも出なかった。2026-12-14）。IMAP の一覧ではいつも false。
        /// </summary>
        public bool Light { get; set; }
    }

    /// <summary>
    /// 手元に貯める場所（2026-11-28。SPEC 23章）。AI もそのまま読めるよう、ふつうのファイルで置く:
    /// &lt;store&gt;\&lt;アカウント&gt;\&lt;フォルダ&gt;\index.json（一覧。新しい順）、&lt;uid&gt;.eml（開いたメールの元の形）、&lt;uid&gt;.txt（開いたメールの見出しと本文の文字）。
    /// フォルダの名前は、サーバーのフォルダの名前に使えない字を「_」にし、重ならないよう短い印を足したもの。
    /// サーバーで消えたメールは、一覧とファイルからも消す（サーバーが元。2026-11-28 の最初の版）。
    /// </summary>
    public static class MailStore
    {
        /// <summary>
        /// フォルダやファイルの名前に使える形（使えない字は「_」。60 字まで）。長ければ拡張子を残して前を切り、終わりの「.」と空白は除く
        /// （Windows は終わりの「.」・空白を落とすので、「a….exe.」が「a….exe」として書かれ、拡張子の判定をすり抜けた。2026-11-28 のレビュー）。
        /// </summary>
        public static string SafeName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder();
            foreach (var c in name ?? string.Empty) builder.Append(invalid.Contains(c) || c < ' ' ? '_' : c);
            var text = builder.ToString().Trim().TrimEnd('.', ' ');
            if (text.Length > 60)
            {
                var extension = Path.GetExtension(text);
                if (extension.Length > 12) extension = string.Empty;
                text = text.Substring(0, 60 - extension.Length).TrimEnd('.', ' ') + extension;
            }
            text = text.TrimEnd('.', ' ');
            return text.Length == 0 ? "_" : text;
        }

        /// <summary>文字の短い印（SHA-1 の頭 8 桁）。</summary>
        public static string Mark(string text)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty)), 0, 4).Replace("-", string.Empty).ToLowerInvariant();
        }

        /// <summary>アカウントを見分ける名前（名前に、名前・つなぐ先・ユーザーの印を足す。名前の字を置き換えて同じ形になっても、パスワードと手元を取り違えないように）。</summary>
        public static string AccountKey(MailAccount account)
        {
            // PST は場所も混ぜる（同じ名前のまま別のファイルに替えたら、前のファイルの手元を使わない。IMAP の印は前のまま）
            return SafeName(account.Name) + "-" + Mark(account.Name + "\n" + account.Host + "\n" + account.User + (account.IsPst ? "\n" + account.Pst : string.Empty));
        }

        public static string AccountFolder(string store, MailAccount account)
        {
            return Path.Combine(store, AccountKey(account));
        }

        /// <summary>サーバーのフォルダの手元の場所（名前の字を置き換えても重ならないよう、元の名前の印を足す）。</summary>
        public static string FolderPath(string store, MailAccount account, string fullName)
        {
            return Path.Combine(AccountFolder(store, account), SafeName(fullName) + "-" + Mark(fullName));
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        /// <summary>一覧の読み書きを1つずつにする（裏の合わせと操作のあとの書き直しが重なって、入れ替えが失敗しないように）。</summary>
        private static readonly object Lock = new object();

        /// <summary>一覧を読んで直して書く（1つずつ）。</summary>
        public static void Change(string folder, Action<MailFolderIndex> change)
        {
            lock (Lock)
            {
                if (!Directory.Exists(folder)) return;
                var index = Load(folder);
                change(index);
                Save(folder, index);
            }
        }

        /// <summary>手元の一覧（無ければ空。中身が壊れていれば空。読めなければ IOException）。</summary>
        public static MailFolderIndex Load(string folder)
        {
            lock (Lock) return LoadCore(folder);
        }

        /// <summary>
        /// 手元の一覧を読む。無ければ空。中身が壊れていれば空（サーバーから読み直す）。読めない（ほかが握っている・ディスクの失敗）ときは IOException を投げる
        /// （空として扱うと、合わせるときに手元の写しを全部消し、直したあとの書き戻しで一覧を空にしてしまうため。2026-11-28 のレビュー）。
        /// </summary>
        private static MailFolderIndex LoadCore(string folder)
        {
            var path = Path.Combine(folder, "index.json");
            if (!File.Exists(path)) return Empty();
            string text = null;
            SafeFile.Retry(() => text = File.ReadAllText(path, Encoding.UTF8));
            try
            {
                var index = Serializer().Deserialize<MailFolderIndex>(text);
                if (index == null) return Empty();
                if (index.Messages == null) index.Messages = new List<MailItem>();
                // 同じ UID が2行あれば初めの1行だけ（前の版が、頼んでいないメールの知らせまで足して重ねたことがある。重なると合わせが止まった。2026-11-28 のレビュー）
                index.Messages = index.Messages.Where(item => item != null).GroupBy(item => item.Uid).Select(group => group.First()).ToList();
                foreach (var item in index.Messages) item.UidValidity = index.UidValidity;
                return index;
            }
            catch (Exception)
            {
                return Empty();   // 中身が壊れている。サーバーから読み直す
            }
        }

        private static MailFolderIndex Empty()
        {
            return new MailFolderIndex { Messages = new List<MailItem>() };
        }

        /// <summary>一覧を書く（一時ファイルに書いてから入れ替える。途中で止まっても前の一覧が残るように）。</summary>
        public static void Save(string folder, MailFolderIndex index)
        {
            lock (Lock)
            {
                Directory.CreateDirectory(folder);
                SafeFile.WriteAllText(Path.Combine(folder, "index.json"), Serializer().Serialize(index), new UTF8Encoding(false));
            }
        }

        /// <summary>
        /// 本文の写しの置き場所（UIDVALIDITY ごとの下のフォルダ v&lt;番号&gt;。番号が振り直されたあとに古い写しが消し損ねて残っても、新しい番号のメールの本文として使わないように。
        /// 2026-11-28 のレビュー。前はフォルダの直下に置き、消し損ねると別のメールの本文が出た）。
        /// </summary>
        public static string CacheFolder(string folder, uint validity)
        {
            return Path.Combine(folder, "v" + validity.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        public static string EmlPath(string folder, uint validity, uint uid)
        {
            return Path.Combine(CacheFolder(folder, validity), uid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".eml");
        }

        public static string TextPath(string folder, uint validity, uint uid)
        {
            return Path.Combine(CacheFolder(folder, validity), uid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        /// <summary>消えたメールの手元の写しを消す（その UIDVALIDITY の分。無ければ何もしない）。</summary>
        public static void DeleteFiles(string folder, uint validity, uint uid)
        {
            foreach (var path in new[] { EmlPath(folder, validity, uid), TextPath(folder, validity, uid) })
            {
                try
                {
                    SafeFile.Delete(path);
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
                // 一覧と、前の番号の本文の写し（v<番号>）を消す。消し損ねても、写しは番号ごとに分けてあるので取り違えない。
                // 「開く」で開いた添付（attachments）は、開いた先で直したかもしれないので残す
                foreach (var path in Directory.GetFiles(folder)) SafeFile.Delete(path);
                foreach (var cache in Directory.GetDirectories(folder, "v*"))
                {
                    try
                    {
                        Directory.Delete(cache, true);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
