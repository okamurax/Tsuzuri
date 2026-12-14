using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// 一覧でメールを1回押した・↑↓で動いたときに、大きく見る画面で出すか（2026-12-14。利用者の希望: 受信トレイなどでは1回押してプレビューする）。
    /// 画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// </summary>
    public static class MailPreview
    {
        /// <summary>↑↓で動いたときに、出すまで待つ時間（ミリ秒）。押し続けて通り過ぎるメールまで読んで既読にしないように。</summary>
        public const int KeyDelay = 300;

        /// <summary>
        /// 出すなら true。Ctrl・Shift で選んだ（選びを足す・範囲）・サーバーの下書き（ダブルクリックで書く画面に開くもの。PST の下書きは直せないので出す）・
        /// メールを書く画面を出している（出すと書く画面が左へ動き、一覧が隠れる）・番号の分からないメールは、選ぶだけにする。
        /// </summary>
        public static bool Should(bool withModifier, bool serverDraft, bool composing, uint validity)
        {
            return !withModifier && !serverDraft && !composing && validity != 0;
        }

        /// <summary>
        /// 出そうとしているメール（key）を、今も出してよいか。選んでいるのがそのメールだけで、メールを書いていなければ true。
        /// 読み始める前（↑↓で待ったあと）と、読み終えたときの両方で見る（2026-12-14 のレビュー。前は読み始める前だけ見ていたので、
        /// 読んでいる間に Ctrl・Shift で選び直した・ほかのメールを押したあとに、古いメールの本文が出て、一覧の選びと食い違った）。
        /// </summary>
        public static bool StillShown(IEnumerable<string> selected, string key, bool composing)
        {
            var keys = selected as ICollection<string> ?? selected.ToList();
            return !composing && keys.Count == 1 && keys.Contains(key);
        }
    }
}
