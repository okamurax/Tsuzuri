using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// 自前のメーラーの設定（2026-11-28。利用者の判断。SPEC 23章）。exe の隣の mail.json に、つなぐ先（IMAP のサーバー・ポート・暗号・ユーザー）を書く。
    /// パスワードは mail.json には書かず、初めてつなぐときに尋ねて、exe の隣の mail-password-*.dat に Windows の DPAPI で暗号にして置く（この Windows の利用者だけが読める）。
    /// mail.json・mail-password-*.dat はリポジトリに入れない（.gitignore）。
    /// </summary>
    public static class MailSettings
    {
        public static string StorePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mail.json"); }
        }

        /// <summary>
        /// mail.json を読む。無ければ null（problem に「無い」）。読めない・使えるアカウントが無ければ null（problem にわけ）。
        /// store は手元に貯める場所（書いていなければ %LOCALAPPDATA%\Tsuzuri\mail）。
        /// </summary>
        public static List<MailAccount> Load(out string store, out bool missing, out string problem)
        {
            store = DefaultStore;
            missing = false;
            problem = null;
            if (!File.Exists(StorePath))
            {
                missing = true;
                problem = "メールの設定（mail.json）がありません";
                return null;
            }
            try
            {
                var root = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(StorePath, Encoding.UTF8)) as Dictionary<string, object>;
                if (root == null)
                {
                    problem = "mail.json の形が違います";
                    return null;
                }
                object value;
                if (root.TryGetValue("store", out value) && value is string && ((string)value).Trim().Length > 0)
                    store = Environment.ExpandEnvironmentVariables(((string)value).Trim());
                var list = new List<MailAccount>();
                if (root.TryGetValue("accounts", out value) && value is object[])
                {
                    foreach (var item in (object[])value)
                    {
                        var entry = item as Dictionary<string, object>;
                        if (entry == null) continue;
                        var account = new MailAccount
                        {
                            Name = Text(entry, "name"),
                            Host = Text(entry, "host"),
                            Port = Number(entry, "port"),
                            Security = Text(entry, "security").ToLowerInvariant(),
                            User = Text(entry, "user"),
                        };
                        if (account.Name.Length == 0) account.Name = account.User;
                        object ai;
                        account.Ai = entry.TryGetValue("ai", out ai) && ai is bool && (bool)ai;
                        // PST ファイルを見るだけのアカウント（2026-12-10）: つなぐ先・ユーザー・送りの項目は使わない
                        account.Pst = Text(entry, "pst");
                        if (account.IsPst)
                        {
                            account.Pst = Environment.ExpandEnvironmentVariables(account.Pst);
                            if (account.Name.Length == 0) account.Name = Path.GetFileNameWithoutExtension(account.Pst);
                            account.Host = string.Empty;
                            account.User = string.Empty;
                            account.SaveSent = false;
                            if (account.Name.Length == 0 || list.Any(other => string.Equals(other.Name, account.Name, StringComparison.OrdinalIgnoreCase))) continue;
                            list.Add(account);
                            continue;
                        }
                        account.Root = Text(entry, "root").TrimEnd('/', '.', '\\');
                        account.Sent = Text(entry, "sent");
                        account.Drafts = Text(entry, "drafts");
                        account.Trash = Text(entry, "trash");
                        account.Junk = Text(entry, "junk");
                        account.SmtpHost = Text(entry, "smtpHost");
                        account.SmtpPort = Number(entry, "smtpPort");
                        account.SmtpSecurity = Text(entry, "smtpSecurity").ToLowerInvariant();
                        account.DisplayName = Text(entry, "displayName");
                        account.Address = Text(entry, "address");
                        account.Signature = Text(entry, "signature");
                        object saveSent;
                        if (entry.TryGetValue("saveSent", out saveSent) && saveSent is bool) account.SaveSent = (bool)saveSent;
                        if (account.SmtpHost.Length == 0) account.SmtpHost = account.Host;
                        if (account.SmtpSecurity != "ssl" && account.SmtpSecurity != "starttls") account.SmtpSecurity = account.SmtpPort == 587 || account.SmtpPort == 25 ? "starttls" : "ssl";
                        if (account.SmtpPort <= 0) account.SmtpPort = account.SmtpSecurity == "starttls" ? 587 : 465;
                        if (account.Address.Length == 0) account.Address = account.User;
                        // ひな形のまま（example.com・xxxx）や、つなぐ先・ユーザーの無いものは使わない
                        if (account.Host.Length == 0 || account.User.Length == 0 || account.Host.Contains("example.com") || account.User.Contains("example.com")) continue;
                        if (account.Security != "ssl" && account.Security != "starttls") account.Security = "auto";
                        if (account.Port <= 0) account.Port = account.Security == "starttls" ? 143 : 993;
                        if (list.Any(other => string.Equals(other.Name, account.Name, StringComparison.OrdinalIgnoreCase))) continue;   // 名前が重なるものは前のだけ
                        list.Add(account);
                    }
                }
                if (list.Count == 0)
                {
                    problem = "mail.json に使えるアカウントがありません（ひな形のまま等）";
                    return null;
                }
                return list;
            }
            catch (Exception ex)
            {
                problem = "mail.json を読めません（" + ex.Message + "）";
                return null;
            }
        }

        /// <summary>設定の画面で並べる項目（mail.json のキーの順）。</summary>
        public static readonly string[] Keys =
        {
            "name", "pst", "host", "port", "security", "user", "root",
            "smtpHost", "smtpPort", "smtpSecurity", "displayName", "address", "signature", "saveSent", "ai",
            "drafts", "sent", "trash", "junk",
        };

        /// <summary>
        /// 設定の画面のために、mail.json を書いたままの形で読む（空の項目は空のまま。既定の値で埋めない）。無ければ空の一覧。読めなければ null（problem にわけ）。
        /// </summary>
        public static List<Dictionary<string, object>> LoadRaw(out string store, out string problem)
        {
            store = string.Empty;
            problem = null;
            var list = new List<Dictionary<string, object>>();
            if (!File.Exists(StorePath)) return list;
            try
            {
                var root = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(StorePath, Encoding.UTF8)) as Dictionary<string, object>;
                if (root == null) return list;
                object value;
                if (root.TryGetValue("store", out value) && value != null) store = Convert.ToString(value);
                if (root.TryGetValue("accounts", out value) && value is object[])
                    foreach (var item in (object[])value)
                        if (item is Dictionary<string, object>) list.Add((Dictionary<string, object>)item);
                return list;
            }
            catch (Exception ex)
            {
                problem = "mail.json を読めません（" + ex.Message + "）";
                return null;
            }
        }

        /// <summary>設定の画面から mail.json を書く（人も読めるよう、アカウントごとに1つずつ改行して並べる。空の項目は書かない）。</summary>
        public static void SaveRaw(string store, List<Dictionary<string, object>> accounts)
        {
            var serializer = new JavaScriptSerializer();
            var text = new StringBuilder();
            text.Append("{\r\n  \"store\": ").Append(serializer.Serialize(store ?? string.Empty)).Append(",\r\n  \"accounts\": [\r\n");
            for (var i = 0; i < accounts.Count; i++)
            {
                var pairs = new List<string>();
                foreach (var key in Keys.Concat(accounts[i].Keys.Where(key => !Keys.Contains(key))))
                {
                    object value;
                    if (!accounts[i].TryGetValue(key, out value) || value == null) continue;
                    if (value is string && ((string)value).Length == 0) continue;
                    pairs.Add(serializer.Serialize(key) + ": " + serializer.Serialize(value));
                }
                text.Append("    { ").Append(string.Join(", ", pairs)).Append(" }").Append(i < accounts.Count - 1 ? "," : string.Empty).Append("\r\n");
            }
            text.Append("  ]\r\n}\r\n");
            SafeFile.WriteAllText(StorePath, text.ToString(), new UTF8Encoding(false));
        }

        /// <summary>
        /// アドレス帳（2026-12-10。exe の隣の mail-addresses.txt。1 行 1 人で名前とアドレス。MailAddresses.ParseBook）。
        /// 人の名前とアドレスなのでリポジトリに入れない（.gitignore）。
        /// </summary>
        public static string AddressBookPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mail-addresses.txt"); }
        }

        /// <summary>アドレス帳の字（無ければ空。読めなければ null）。</summary>
        public static string LoadAddressBook()
        {
            try
            {
                return File.Exists(AddressBookPath) ? MailAddresses.DecodeBook(File.ReadAllBytes(AddressBookPath)) : string.Empty;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static void SaveAddressBook(string text)
        {
            SafeFile.WriteAllText(AddressBookPath, text ?? string.Empty, new UTF8Encoding(false));
        }

        public static string DefaultStore
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "mail"); }
        }

        // ---------------------------------------------------------------
        // パスワード（DPAPI で暗号にして exe の隣に置く）
        // ---------------------------------------------------------------

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Tsuzuri.Mail.Password");

        private static string PasswordPath(MailAccount account)
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mail-password-" + MailStore.AccountKey(account) + ".dat");
        }

        /// <summary>覚えているパスワード（無い・読めなければ null）。</summary>
        public static string Password(MailAccount account)
        {
            if (account.IsPst) return string.Empty;   // PST はパスワードを使わない（尋ねない）
            try
            {
                var path = PasswordPath(account);
                if (!File.Exists(path)) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception)
            {
                return null;   // ほかの Windows の利用者が書いたものなど。尋ね直す
            }
        }

        public static void SavePassword(MailAccount account, string password)
        {
            SafeFile.WriteAllBytes(PasswordPath(account), ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser));
        }

        /// <summary>覚えているパスワードを消す（つなげなかったとき。次に尋ね直す）。</summary>
        public static void ForgetPassword(MailAccount account)
        {
            try
            {
                SafeFile.Delete(PasswordPath(account));
            }
            catch (Exception)
            {
            }
        }

        private static string Text(Dictionary<string, object> entry, string key)
        {
            object value;
            return entry.TryGetValue(key, out value) && value != null ? Convert.ToString(value).Trim() : string.Empty;
        }

        private static int Number(Dictionary<string, object> entry, string key)
        {
            object value;
            if (!entry.TryGetValue(key, out value) || value == null) return 0;
            int number;
            return int.TryParse(Convert.ToString(value), out number) ? number : 0;
        }
    }
}
