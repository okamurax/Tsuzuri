namespace Tsuzuri.Mail
{
    /// <summary>
    /// メールのアカウント1つ（mail.json の1件。SPEC 23章）。読み書きは MailSettings。画面にも Windows にも頼らない
    /// （試験の tools/mail-check がそのまま使えるように、MailSettings から分けた。2026-11-29）。
    /// </summary>
    public sealed class MailAccount
    {
        /// <summary>画面に出す名前（ほかのアカウントと重ならないこと。手元の保存先のフォルダの名前にも使う）。</summary>
        public string Name;
        public string Host;
        public int Port;
        /// <summary>"ssl"（初めから暗号。993）・"starttls"（つないでから暗号。143）・"auto"。</summary>
        public string Security;
        public string User;

        /// <summary>
        /// フォルダの根（2026-11-28。利用者の指摘）。サーバーによっては、フォルダが全部「INBOX.送信済み」のように受信トレイの下にある。
        /// "INBOX" などを書くと、その下のフォルダを一番上の段に並べる（受信トレイそのものも出す）。空なら名前空間のとおり。
        /// </summary>
        public string Root;

        /// <summary>特別なフォルダの名前（FullName。空なら、サーバーの印（SPECIAL-USE）か、よくある名前から探す）。</summary>
        public string Sent;
        public string Drafts;
        public string Trash;
        public string Junk;

        /// <summary>送るときの SMTP（空ならつなぐ先と同じ。ポートは ssl なら 465、starttls なら 587）。ユーザーとパスワードは受け取りと同じ。</summary>
        public string SmtpHost;
        public int SmtpPort;
        public string SmtpSecurity;

        /// <summary>送るときの名前（差出人に出す。空ならアドレスだけ）と、差出人のアドレス（空なら user）。</summary>
        public string DisplayName;
        public string Address;

        /// <summary>書くときに本文の下に付ける署名（空なら付けない。改行は \n）。</summary>
        public string Signature;

        /// <summary>送ったメールを、サーバーの送信済みに入れるか（Gmail などサーバーが自分で入れるなら false）。</summary>
        public bool SaveSent = true;

        /// <summary>
        /// AI（Claude）に渡すアカウントか（2026-11-29。利用者の判断。既定は渡さない）。渡すアカウントだけ、選んだメールを今の状態に書き、
        /// AI の台本（mail.ps1）で探す・読む・添付を保存する・下書きに保存するのを許す。渡さないアカウントは、選んでいても名前も中身も渡さない。
        /// </summary>
        public bool Ai;

        /// <summary>
        /// PST ファイル（Outlook のデータファイル）の場所（2026-12-10）。書いてあれば、サーバーにはつながず、この PST を見るだけのアカウント（PstMail）。
        /// つなぐ先・ユーザー・送りの項目は使わない。
        /// </summary>
        public string Pst;

        public bool IsPst
        {
            get { return !string.IsNullOrEmpty(Pst); }
        }
    }
}
