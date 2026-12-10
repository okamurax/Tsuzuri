using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TsuzuriMcp;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// MeshCentral のつなぐ先（2026-12-10。SPEC 19章「MeshCentral の端末」）。exe の隣の mesh.json に、場所・ユーザー・信頼すると決めた証明書の指紋を書く。
    /// パスワードは mesh.json には書かず、exe の隣の mesh-password.dat に Windows の DPAPI で暗号にして置く（この Windows の利用者だけが読める）。
    /// どちらもリポジトリに入れない（.gitignore）。
    /// </summary>
    public static class MeshSettings
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Tsuzuri.Mesh.Password");

        public static string StorePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mesh.json"); }
        }

        private static string PasswordPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mesh-password.dat"); }
        }

        /// <summary>設定を読む（無ければ空の場所・ユーザー。パスワードが読めなければ空）。mesh.json が読めなければ null（problem にわけ）。</summary>
        public static MeshAccount Load(out string problem)
        {
            problem = null;
            var account = new MeshAccount();
            try
            {
                if (File.Exists(StorePath))
                {
                    var root = Json.Parse(File.ReadAllText(StorePath, Encoding.UTF8)) as Dictionary<string, object>;
                    if (root == null)
                    {
                        problem = "mesh.json の形が違います";
                        return null;
                    }
                    account.Url = Text(root, "url");
                    account.User = Text(root, "user");
                    account.Pin = Text(root, "pin");
                }
            }
            catch (Exception ex)
            {
                problem = "mesh.json を読めません（" + ex.Message + "）";
                return null;
            }
            account.Password = Password() ?? string.Empty;
            return account;
        }

        private static string Text(Dictionary<string, object> map, string key)
        {
            object value;
            return map.TryGetValue(key, out value) && value is string ? ((string)value).Trim() : string.Empty;
        }

        /// <summary>場所・ユーザー・指紋を書く（password が null なら、覚えているパスワードはそのまま）。</summary>
        public static void Save(MeshAccount account, string password)
        {
            var text = "{\r\n  \"url\": " + Json.Write(account.Url ?? string.Empty) +
                       ",\r\n  \"user\": " + Json.Write(account.User ?? string.Empty) +
                       ",\r\n  \"pin\": " + Json.Write(account.Pin ?? string.Empty) + "\r\n}\r\n";
            SafeFile.WriteAllText(StorePath, text, new UTF8Encoding(false));
            if (password != null)
            {
                SafeFile.WriteAllBytes(PasswordPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser));
                account.Password = password;
            }
        }

        private static string Password()
        {
            try
            {
                if (!File.Exists(PasswordPath)) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(PasswordPath), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception)
            {
                return null;   // ほかの Windows の利用者が書いたものなど。入れ直してもらう
            }
        }
    }
}
