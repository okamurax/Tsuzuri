using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Chat
{
    /// <summary>Mattermost の道具が断るとき（わけは Claude に返す文）。</summary>
    public sealed class MattermostRefusal : Exception
    {
        /// <summary>サーバーが断ったときの HTTP の番号（サーバーの答えでなければ 0）。</summary>
        public readonly int Status;

        public MattermostRefusal(string message, int status = 0) : base(message)
        {
            Status = status;
        }
    }

    /// <summary>
    /// Mattermost の道具の、通信に頼らない決まり（2026-12-14）。相手の呼び名を解く・DM のチャンネルの名前・投稿を Claude に返す文にする・下書きの文を確かめる。
    /// 試験は tools/mattermost-check（偽の Mattermost で MattermostClient と一緒に動かす）。
    /// </summary>
    public static class MattermostText
    {
        /// <summary>1 回に読む投稿の数（既定と上限。Mattermost の API の 1 ページの上限は 200）。</summary>
        public const int DefaultCount = 60;
        public const int MaxCount = 200;

        /// <summary>1 つの投稿の本文を Claude に返す長さ（字）。越えた分は切り、切ったと書く。</summary>
        public const int MaxPostChars = 4000;

        /// <summary>下書きの長さの上限（字。Mattermost の投稿の上限は 16383 字）。</summary>
        public const int MaxDraftChars = 16000;

        /// <summary>場所の前後の空白と、終わりの / を除く。</summary>
        public static string CleanUrl(string url)
        {
            return (url ?? string.Empty).Trim().TrimEnd('/');
        }

        /// <summary>場所が http(s) の場所か（ほかの形ではつながない）。</summary>
        public static bool IsUsableUrl(string url)
        {
            Uri parsed;
            return Uri.TryCreate(url, UriKind.Absolute, out parsed) && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp) && parsed.Host.Length > 0;
        }

        /// <summary>投稿・チャンネル・利用者の ID の形（英小文字と数字の 26 字）。</summary>
        public static bool IsId(string text)
        {
            if (text == null || text.Length != 26) return false;
            foreach (var c in text)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return false;
            return true;
        }

        /// <summary>利用者の名前の頭の @ と前後の空白を除く。</summary>
        public static string CleanUser(string name)
        {
            return (name ?? string.Empty).Trim().TrimStart('@').Trim();
        }

        /// <summary>利用者の名前・チーム・チャンネルの名前（URL に出るほう）に使える字だけか（API の場所に入れてよいか）。</summary>
        public static bool IsName(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 64) return false;
            var solid = false;   // 「.」「..」のような、点だけの名前は場所の一部として畳まれるので通さない
            foreach (var c in text)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_')) return false;
                if (c != '.') solid = true;
            }
            return solid;
        }

        /// <summary>2 人の DM のチャンネルの名前（2 人の ID を小さい順に「__」でつないだもの。Mattermost の決まり）。</summary>
        public static string DirectName(string a, string b)
        {
            return string.CompareOrdinal(a, b) <= 0 ? a + "__" + b : b + "__" + a;
        }

        /// <summary>DM のチャンネルの名前から、相手の ID（自分だけの DM なら自分）。DM の名前でなければ null。</summary>
        public static string DirectPartner(string channelName, string me)
        {
            if (channelName == null) return null;
            var at = channelName.IndexOf("__", StringComparison.Ordinal);
            if (at <= 0) return null;
            var first = channelName.Substring(0, at);
            var second = channelName.Substring(at + 2);
            if (!IsId(first) || !IsId(second)) return null;
            if (first == me) return second;
            if (second == me) return first;
            return null;
        }

        /// <summary>「チーム/チャンネル」か「チャンネル」を分ける（team は無ければ null）。読めなければ断る。</summary>
        public static void SplitChannel(string spec, out string team, out string channel)
        {
            var text = (spec ?? string.Empty).Trim().Trim('/');
            var parts = text.Split('/');
            team = null;
            channel = null;
            if (parts.Length == 1) channel = parts[0].Trim();
            else if (parts.Length == 2)
            {
                team = parts[0].Trim();
                channel = parts[1].Trim();
            }
            if (string.IsNullOrEmpty(channel) || (team != null && team.Length == 0) || parts.Length > 2)
                throw new MattermostRefusal("チャンネルの書き方が読めない（何もしていない）。-Channel は「チームの名前/チャンネルの名前」（-Channels の一覧の「呼び名」の列のとおり）で指す。");
        }

        /// <summary>日付（yyyy-MM-dd。この PC の時刻で、その日の 0 時）を、Mattermost の時刻（1970 年からのミリ秒）にする。読めなければ断る。</summary>
        public static long SinceMillis(string date)
        {
            DateTime day;
            if (!DateTime.TryParseExact((date ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out day))
                throw new MattermostRefusal("-Since の日付が読めない（何もしていない）。2026-12-01 の形で書く。");
            return (long)(day.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        /// <summary>Mattermost の時刻（ミリ秒）を、この PC の時刻の「2026-12-14 09:30」にする。</summary>
        /// <summary>
        /// Mattermost の画面の題から、自分宛ての数（メンションとダイレクトメッセージ）を読む（2026-12-14。つまみの数）。
        /// Mattermost の Web 版は、題の頭に「(3) 」の形で付ける（unreads_status_handler.tsx の updateTitle）。無ければ 0。
        /// </summary>
        public static int TitleMentions(string title)
        {
            if (string.IsNullOrEmpty(title) || title[0] != '(') return 0;
            var end = title.IndexOf(") ", StringComparison.Ordinal);
            if (end < 2 || end > 7) return 0;
            var count = 0;
            for (var i = 1; i < end; i++)
            {
                if (title[i] < '0' || title[i] > '9') return 0;
                count = count * 10 + (title[i] - '0');
            }
            return count;
        }

        /// <summary>題に、未読の印（「* 」。数の後ろか、題の頭）があるか。今の Chrome 系では Mattermost は題に付けず、アイコンを替えるだけなので、画面の左の列も見る（MattermostView）。</summary>
        public static bool TitleUnread(string title)
        {
            if (string.IsNullOrEmpty(title)) return false;
            var from = 0;
            if (TitleMentions(title) > 0) from = title.IndexOf(") ", StringComparison.Ordinal) + 2;
            return string.CompareOrdinal(title, from, "* ", 0, 2) == 0;
        }

        /// <summary>つまみの右上に出す字: 自分宛てがあればその数（100 以上は「99+」）、無くて未読だけなら点、どちらも無ければ null（出さない）。</summary>
        public static string BadgeLabel(int mentions, bool unread)
        {
            if (mentions > 99) return "99+";
            if (mentions > 0) return mentions.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return unread ? "\u25CF" : null;
        }

        public static string Time(double millis)
        {
            if (double.IsNaN(millis) || millis <= 0 || millis > 4e12) return "（時刻なし）";
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(millis).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        public static string Text(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value as string ?? string.Empty : string.Empty;
        }

        public static double Number(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) && value is double ? (double)value : 0;
        }

        /// <summary>利用者の、画面に出る名前（ニックネーム、無ければ「姓 名」。どちらも無ければ空）。改行は空白にする。</summary>
        public static string PersonName(Dictionary<string, object> user)
        {
            var name = Text(user, "nickname").Trim();
            if (name.Length == 0) name = (Text(user, "last_name").Trim() + " " + Text(user, "first_name").Trim()).Trim();
            if (name.Length > 60) name = name.Substring(0, 60);
            return name.Replace("\r", " ").Replace("\n", " ");
        }

        /// <summary>チャンネルの種類の呼び名。</summary>
        public static string KindName(string type)
        {
            switch (type)
            {
                case "O": return "公開";
                case "P": return "非公開";
                case "D": return "DM";
                case "G": return "グループ DM";
                default: return "ほか";
            }
        }

        /// <summary>
        /// 投稿の並び（API の答えの order と posts）を、古い順の文にする。names は利用者の ID → 名前。
        /// 消された投稿は出さない。本文は外から届いた文なので、1 行ごとに頭に「| 」を付けて、道具の文と取り違えないようにする。
        /// </summary>
        /// <param name="oldest">出した中で一番古い投稿の ID（続きを読むときの -Before。1 つも無ければ null）。</param>
        public static string FormatPosts(List<object> order, Dictionary<string, object> posts, Func<string, string> names, out int shown, out string oldest)
        {
            shown = 0;
            oldest = null;
            var text = new StringBuilder();
            var list = new List<Dictionary<string, object>>();
            if (order != null && posts != null)
            {
                foreach (var id in order)
                {
                    object value;
                    var key = id as string;
                    if (key == null || !posts.TryGetValue(key, out value)) continue;
                    var post = value as Dictionary<string, object>;
                    if (post == null || Number(post, "delete_at") > 0) continue;
                    list.Add(post);
                }
            }
            // 古い順（同じ時刻なら、答えの並びの逆 = 古いほうが先）
            list.Reverse();
            list = list.OrderBy(post => Number(post, "create_at")).ToList();
            foreach (var post in list)
            {
                var id = Text(post, "id");
                if (oldest == null) oldest = id;
                shown++;
                var type = Text(post, "type");
                var root = Text(post, "root_id");
                text.Append('[').Append(Time(Number(post, "create_at"))).Append("] @").Append(names(Text(post, "user_id")));
                if (type.StartsWith("system_", StringComparison.Ordinal)) text.Append("（システムの知らせ）");
                text.Append("  id ").Append(id);
                if (root.Length > 0) text.Append("  （スレッドの返信。親 ").Append(root).Append('）');
                if (Number(post, "edit_at") > 0) text.Append("  （編集済み）");
                object files;
                var fileList = post.TryGetValue("file_ids", out files) ? files as List<object> : null;
                if (fileList != null && fileList.Count > 0) text.Append("  （添付 ").Append(fileList.Count).Append(" 件。中身は読めない）");
                text.Append('\n');
                var message = Text(post, "message");
                if (message.Trim().Length == 0)
                {
                    text.Append("（本文なし。添付や、ほかのアプリからの知らせだけの投稿）\n");
                    continue;
                }
                var cut = message.Length > MaxPostChars;
                if (cut) message = message.Substring(0, MaxPostChars);
                foreach (var line in message.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) text.Append("| ").Append(line).Append('\n');
                if (cut) text.Append("（長いので ").Append(MaxPostChars).Append(" 字で切った）\n");
            }
            return text.ToString();
        }

        /// <summary>下書きの文を確かめる（空・長すぎは断る）。改行は \n にそろえる。</summary>
        public static string CleanDraft(string text)
        {
            var draft = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            if (draft.Length > 0 && draft[0] == '﻿') draft = draft.Substring(1);
            if (draft.Trim().Length == 0) throw new MattermostRefusal("下書きの文が空（何もしていない）。下書きのファイルに文を書いてから頼み直す。");
            if (draft.Length > MaxDraftChars) throw new MattermostRefusal("下書きの文が長すぎる（" + draft.Length + " 字。" + MaxDraftChars + " 字まで。何もしていない）。短くするか、分ける。");
            return draft;
        }
    }
}
