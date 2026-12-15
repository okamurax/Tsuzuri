using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TsuzuriMcp;

namespace Tsuzuri.Chat
{
    /// <summary>Mattermost のつなぐ先（場所・Claude に渡すか）と、個人アクセストークン。</summary>
    public sealed class MattermostAccount
    {
        /// <summary>サーバーの場所（https://chat.example.com。終わりの / は付けない）。</summary>
        public string Url = string.Empty;

        /// <summary>個人アクセストークン（Mattermost の「プロフィール › セキュリティ」で作る）。mattermost.json には書かない。</summary>
        public string Token = string.Empty;

        /// <summary>Claude に読ませる・下書きを置かせる（利用者が設定で入れたときだけ）。</summary>
        public bool Ai;

        /// <summary>画面を読み込むたびに、右の「保存済みのメッセージ」を開く（Mattermost は開いていたことを覚えないので。2026-12-14。利用者の希望）。</summary>
        public bool OpenSaved;
    }

    /// <summary>
    /// Mattermost のつなぐ先（2026-12-14。SPEC 24章）。exe の隣の mattermost.json に、場所と「Claude に渡す」を書く。
    /// 個人アクセストークンは mattermost.json には書かず、exe の隣の mattermost-token.dat に Windows の DPAPI で暗号にして置く（この Windows の利用者だけが読める。MeshSettings と同じ）。
    /// どちらもリポジトリに入れない（.gitignore）。
    /// </summary>
    public static class MattermostSettings
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Tsuzuri.Mattermost.Token");

        public static string StorePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mattermost.json"); }
        }

        private static string TokenPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mattermost-token.dat"); }
        }

        /// <summary>設定を読む（無ければ空の場所。トークンが読めなければ空）。mattermost.json が読めなければ null（problem にわけ）。</summary>
        public static MattermostAccount Load(out string problem)
        {
            problem = null;
            var account = new MattermostAccount();
            try
            {
                if (File.Exists(StorePath))
                {
                    var root = Json.Parse(File.ReadAllText(StorePath, Encoding.UTF8)) as Dictionary<string, object>;
                    if (root == null)
                    {
                        problem = "mattermost.json の形が違います";
                        return null;
                    }
                    object value;
                    account.Url = CleanUrl(root.TryGetValue("url", out value) ? value as string : null);
                    account.Ai = root.TryGetValue("ai", out value) && value is bool && (bool)value;
                    account.OpenSaved = root.TryGetValue("openSaved", out value) && value is bool && (bool)value;
                }
            }
            catch (Exception ex)
            {
                problem = "mattermost.json を読めません（" + ex.Message + "）";
                return null;
            }
            account.Token = Token() ?? string.Empty;
            return account;
        }

        /// <summary>場所の前後の空白と、終わりの / を除く。</summary>
        public static string CleanUrl(string url)
        {
            return MattermostText.CleanUrl(url);
        }

        /// <summary>場所が http(s) の場所か（ほかの形ではつながない）。</summary>
        public static bool IsUsableUrl(string url)
        {
            return MattermostText.IsUsableUrl(url);
        }

        /// <summary>場所と「Claude に渡す」を書く（token が null なら、覚えているトークンはそのまま。空なら消す）。</summary>
        public static void Save(MattermostAccount account, string token)
        {
            var text = "{\r\n  \"url\": " + Json.Write(CleanUrl(account.Url)) +
                       ",\r\n  \"ai\": " + (account.Ai ? "true" : "false") +
                       ",\r\n  \"openSaved\": " + (account.OpenSaved ? "true" : "false") + "\r\n}\r\n";
            SafeFile.WriteAllText(StorePath, text, new UTF8Encoding(false));
            if (token == null) return;
            if (token.Length == 0)
            {
                if (File.Exists(TokenPath)) File.Delete(TokenPath);
            }
            else
            {
                SafeFile.WriteAllBytes(TokenPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
            }
            account.Token = token;
        }

        private static string Token()
        {
            try
            {
                if (!File.Exists(TokenPath)) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenPath), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception)
            {
                return null;   // ほかの Windows の利用者が書いたものなど。入れ直してもらう
            }
        }
    }
}
