using System.Collections.Generic;

namespace Tsuzuri.Mail
{
    /// <summary>フォルダの列に出す 1 行（MailFolderTree.Rows が作る）。</summary>
    public sealed class MailFolderTreeRow
    {
        public MailFolderInfo Folder;
        /// <summary>中にフォルダがある（行の左に開く・閉じるの印を出す）。</summary>
        public bool HasChildren;
        /// <summary>開いている（中のフォルダを出している）。</summary>
        public bool Open;
    }

    /// <summary>
    /// 自前のメーラーのフォルダの列を、Outlook のように開く・閉じるができる木にする（2026-12-10。利用者の希望: PST を開いたらフォルダが全部並び、多すぎた）。
    /// フォルダの並びは木の順（親のすぐ下に子。MailClient・PstMail が Depth を付けて並べる）なので、親子は並びと Depth から決める。
    /// 開いているかは、利用者が開いた（open）・閉じた（closed）フォルダを覚えておき、どちらでもなければ、中に役のあるフォルダ
    /// （Gmail の [Gmail] の中の送信済み・下書きなど）があるものだけを開く（役のフォルダが隠れないように）。キーは Key（アカウントとフォルダ）。
    /// アカウント（一番上の段）ごとも畳める（2026-12-12。利用者の希望: PST や IMAP を足していくと、全部広がっていると邪魔）。初めは広げてあり、
    /// 畳んだアカウントは closed に AccountKey で覚える（名前の空のフォルダは無いので、フォルダのキーと重ならない）。
    /// </summary>
    public static class MailFolderTree
    {
        public static string Key(string account, string fullName)
        {
            return account + "\u0001" + fullName;
        }

        /// <summary>アカウントそのもの（一番上の段）を畳んだかを覚えるキー。</summary>
        public static string AccountKey(string account)
        {
            return Key(account, string.Empty);
        }

        /// <summary>アカウントを広げているか（畳んでいなければ広げている）。</summary>
        public static bool AccountOpen(string account, ICollection<string> closed)
        {
            return closed == null || !closed.Contains(AccountKey(account));
        }

        /// <summary>アカウントを畳む・広げる。中のフォルダの開き方は変えない（広げると畳む前のまま）。</summary>
        public static void ToggleAccount(string account, ICollection<string> open, ICollection<string> closed)
        {
            var key = AccountKey(account);
            open.Remove(key);
            if (!closed.Remove(key)) closed.Add(key);
        }

        /// <summary>出す行（畳んだアカウントは何も出さない。閉じたフォルダの中は出さない）。</summary>
        public static List<MailFolderTreeRow> Rows(string account, IList<MailFolderInfo> folders, ICollection<string> open, ICollection<string> closed)
        {
            var rows = new List<MailFolderTreeRow>();
            if (!AccountOpen(account, closed)) return rows;
            var hiddenBelow = int.MaxValue;   // 閉じたフォルダの深さ。これより深いものは、その中なので出さない
            for (var i = 0; i < folders.Count; i++)
            {
                var folder = folders[i];
                if (folder.Depth > hiddenBelow) continue;
                hiddenBelow = int.MaxValue;
                var hasChildren = i + 1 < folders.Count && folders[i + 1].Depth > folder.Depth;
                var isOpen = hasChildren && IsOpen(account, folders, i, open, closed);
                rows.Add(new MailFolderTreeRow { Folder = folder, HasChildren = hasChildren, Open = isOpen });
                if (hasChildren && !isOpen) hiddenBelow = folder.Depth;
            }
            return rows;
        }

        private static bool IsOpen(string account, IList<MailFolderInfo> folders, int index, ICollection<string> open, ICollection<string> closed)
        {
            var key = Key(account, folders[index].FullName);
            if (closed != null && closed.Contains(key)) return false;
            if (open != null && open.Contains(key)) return true;
            for (var j = index + 1; j < folders.Count && folders[j].Depth > folders[index].Depth; j++)
                if (folders[j].Role != null) return true;
            return false;
        }

        /// <summary>開く・閉じるを切り替える（押したフォルダの、今の開き方の逆を覚える）。</summary>
        public static void Toggle(string account, IList<MailFolderInfo> folders, string fullName, ICollection<string> open, ICollection<string> closed)
        {
            var index = IndexOf(folders, fullName);
            if (index < 0) return;
            var key = Key(account, fullName);
            if (IsOpen(account, folders, index, open, closed))
            {
                open.Remove(key);
                closed.Add(key);
            }
            else
            {
                closed.Remove(key);
                open.Add(key);
            }
        }

        /// <summary>fullName のフォルダが見えるように、アカウントを広げ、上のフォルダを全部開く（選んだフォルダ・AI が開いたフォルダ）。開き方を変えたら true。</summary>
        public static bool Reveal(string account, IList<MailFolderInfo> folders, string fullName, ICollection<string> open, ICollection<string> closed)
        {
            var index = IndexOf(folders, fullName);
            if (index < 0) return false;
            var changed = closed.Remove(AccountKey(account));
            var depth = folders[index].Depth;
            for (var i = index - 1; i >= 0 && depth > 0; i--)
            {
                if (folders[i].Depth >= depth) continue;
                depth = folders[i].Depth;
                if (IsOpen(account, folders, i, open, closed)) continue;
                var key = Key(account, folders[i].FullName);
                closed.Remove(key);
                open.Add(key);
                changed = true;
            }
            return changed;
        }

        private static int IndexOf(IList<MailFolderInfo> folders, string fullName)
        {
            for (var i = 0; i < folders.Count; i++)
                if (folders[i].FullName == fullName) return i;
            return -1;
        }
    }
}
