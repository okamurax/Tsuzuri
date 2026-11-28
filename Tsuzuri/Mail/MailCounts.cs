using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// フォルダの未読の数を、どちらが新しいかで決める（2026-11-29。何度ものレビューで、足し引きでは読み直しと既読にする処理の前後次第で減りすぎたり減らなかったりした）。
    /// 数は、サーバーで数えた順番（MailFolderInfo.Observed。MailClient.Observe）が大きいほうを使う。画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// </summary>
    public static class MailCounts
    {
        /// <summary>
        /// 読み直した一覧（fresh）に、前の一覧（older）の数のうち、より新しく数えたもの（メールを開いて既読にした直後に数えた数など）を引き継ぐ。
        /// </summary>
        public static void Merge(IEnumerable<MailFolderInfo> older, IEnumerable<MailFolderInfo> fresh)
        {
            if (older == null || fresh == null) return;
            var before = older.GroupBy(folder => folder.FullName).ToDictionary(group => group.Key ?? string.Empty, group => group.First());
            foreach (var folder in fresh)
            {
                MailFolderInfo old;
                if (!before.TryGetValue(folder.FullName ?? string.Empty, out old) || old.Observed <= folder.Observed) continue;
                folder.Unread = old.Unread;
                folder.Observed = old.Observed;
            }
        }

        /// <summary>サーバーで数えた未読の数（unread、数えた順番 observed）を、今の数より新しければ使う。使ったら true。</summary>
        public static bool Apply(MailFolderInfo folder, int unread, long observed)
        {
            if (folder == null || unread < 0 || observed <= folder.Observed) return false;
            folder.Unread = unread;
            folder.Observed = observed;
            return true;
        }
    }
}
