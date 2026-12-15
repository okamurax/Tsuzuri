using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Chat
{
    /// <summary>新しい自分宛ての投稿の知らせ 1 つ（Windows の通知に出す）。題と文は、外から届いた字（利用者に見せるだけ。AI には渡さない）。</summary>
    public sealed class MattermostNotice
    {
        public string Title = string.Empty;
        public string Text = string.Empty;

        /// <summary>その投稿の ID（通知を押したときに開く。分からなければ null）。</summary>
        public string PostId;
    }

    /// <summary>1 回の問い合わせの答え。</summary>
    public sealed class MattermostUnread
    {
        /// <summary>自分宛て（メンションとダイレクトメッセージ）の未読の数。</summary>
        public int Mentions;

        /// <summary>自分宛てでない未読があるか（ミュートしたチャンネルは数えない）。</summary>
        public bool Unread;

        /// <summary>前の問い合わせから増えた分の知らせ（初めの問い合わせでは空）。</summary>
        public readonly List<MattermostNotice> Notices = new List<MattermostNotice>();
    }

    /// <summary>
    /// Mattermost の未読の見回り（2026-12-14。利用者の判断: WebSocket は切れたまま戻らないことがあるので、決まった間隔の問い合わせにする）。
    /// 問い合わせのたびに、自分の入っているチャンネルと、チャンネルごとの自分の読みかけ（channel_members）を引き、自分宛ての数・未読の有無を数える。
    /// 前の問い合わせより自分宛ての数が増えたチャンネルは、新しい投稿を引いて知らせを作る。読むだけ（GET と、名前の引き当ての POST /users/ids）。
    /// 毎回が独立した問い合わせなので、1 回失敗しても次の回で追いつく（増えた分は、前に成功した回との差で見る）。画面に頼らない（tools/mattermost-check で動かす）。
    /// 返信をまとめる表示（Collapsed Reply Threads）の利用者は、チャンネルの数を親の投稿だけで数え、スレッドの未読をチームごとの合計から足す（Mattermost の画面と同じ分け方）。
    /// </summary>
    public sealed class MattermostWatch
    {
        /// <summary>返信をまとめる表示かどうかと、チームの一覧を取り直す間隔（問い合わせの回数）。</summary>
        public const int RefreshEvery = 20;

        /// <summary>通知に出す本文の長さ。</summary>
        public const int NoticeChars = 120;

        private string _me;
        private bool _threads;
        private List<string> _teams = new List<string>();
        private int _polls;
        private bool _baseline;
        private readonly Dictionary<string, int> _mentions = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _seen = new Dictionary<string, double>(StringComparer.Ordinal);
        private int _threadMentions;

        /// <summary>1 回問い合わせる（裏のスレッドで呼ぶ。つながらなければ例外。そのときは覚えを変えない）。</summary>
        public MattermostUnread Poll(MattermostClient client)
        {
            if (_me == null) _me = MattermostText.Text(client.Me(), "id");
            if (_polls % RefreshEvery == 0)
            {
                _threads = ThreadsCollapsed(client);
                _teams = client.Teams().Select(team => MattermostText.Text(team, "id")).Where(MattermostText.IsId).Distinct().ToList();
            }
            _polls++;

            var channels = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            foreach (var channel in client.Channels()) channels[MattermostText.Text(channel, "id")] = channel;
            var members = client.Members();

            var result = new MattermostUnread();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var member in members)
            {
                Dictionary<string, object> channel;
                var id = MattermostText.Text(member, "channel_id");
                if (!channels.TryGetValue(id, out channel)) continue;   // 消したチャンネルなど
                var mentions = (int)Math.Max(0, Math.Min(100000, MattermostText.Number(member, _threads ? "mention_count_root" : "mention_count")));
                counts[id] = mentions;
                result.Mentions += mentions;
                var unread = MattermostText.Number(channel, _threads ? "total_msg_count_root" : "total_msg_count") - MattermostText.Number(member, _threads ? "msg_count_root" : "msg_count");
                if (unread > 0 && !Muted(member)) result.Unread = true;
            }

            var threadMentions = 0;
            if (_threads)
            {
                foreach (var team in _teams)
                {
                    var totals = client.ThreadTotals(team);
                    threadMentions += (int)Math.Max(0, Math.Min(100000, MattermostText.Number(totals, "total_unread_mentions")));
                    if (MattermostText.Number(totals, "total_unread_threads") > 0) result.Unread = true;
                }
                result.Mentions += threadMentions;
            }

            // 増えた分の知らせ（初めの回は、今あるものを覚えるだけ）
            if (_baseline)
            {
                foreach (var pair in counts)
                {
                    int before;
                    _mentions.TryGetValue(pair.Key, out before);
                    if (pair.Value <= before) continue;
                    result.Notices.Add(NoticeFor(client, channels[pair.Key], pair.Value - before));
                }
                if (threadMentions > _threadMentions)
                    result.Notices.Add(new MattermostNotice { Title = "Mattermost（スレッド）", Text = "スレッドに、自分宛ての新しい返信があります" });
            }

            // ここまで来たら（全部の問い合わせが済んだら）覚えを替える
            _mentions.Clear();
            foreach (var pair in counts) _mentions[pair.Key] = pair.Value;
            foreach (var pair in channels)
            {
                var last = MattermostText.Number(pair.Value, "last_post_at");
                double seen;
                if (!_seen.TryGetValue(pair.Key, out seen) || last > seen) _seen[pair.Key] = last;
            }
            _threadMentions = threadMentions;
            _baseline = true;
            return result;
        }

        /// <summary>チャンネルをミュートしているか（notify_props の mark_unread が mention）。</summary>
        private static bool Muted(Dictionary<string, object> member)
        {
            var props = member.ContainsKey("notify_props") ? member["notify_props"] as Dictionary<string, object> : null;
            return props != null && MattermostText.Text(props, "mark_unread") == "mention";
        }

        /// <summary>
        /// 返信をまとめる表示（Collapsed Reply Threads）か。サーバーの設定 CollapsedThreads が disabled なら切、always_on なら入、
        /// それ以外は利用者の設定（display_settings の collapsed_reply_threads が on か off）、利用者が決めていなければサーバーの初めの値（default_on なら入）。
        /// </summary>
        private static bool ThreadsCollapsed(MattermostClient client)
        {
            var server = MattermostText.Text(client.ClientConfig(), "CollapsedThreads");
            if (server == "always_on") return true;
            if (server != "default_on" && server != "default_off") return false;   // disabled・古い版（項目が無い）
            var mine = client.Preference("display_settings", "collapsed_reply_threads");
            if (mine == "on") return true;
            if (mine == "off") return false;
            return server == "default_on";
        }

        /// <summary>自分宛ての数が増えたチャンネルの知らせ。新しい投稿を引けなければ、チャンネルの名前だけで知らせる。</summary>
        private MattermostNotice NoticeFor(MattermostClient client, Dictionary<string, object> channel, int added)
        {
            var id = MattermostText.Text(channel, "id");
            var type = MattermostText.Text(channel, "type");
            var title = MattermostText.Text(channel, "display_name");
            var notice = new MattermostNotice { Title = title, Text = "自分宛ての新しい投稿があります" };
            try
            {
                double seen;
                _seen.TryGetValue(id, out seen);
                var page = client.Posts(id, null, 20);
                var posts = page.ContainsKey("posts") ? page["posts"] as Dictionary<string, object> : null;
                var order = page.ContainsKey("order") ? page["order"] as List<object> : null;
                var fresh = new List<Dictionary<string, object>>();
                if (posts != null && order != null)
                {
                    foreach (var key in order.OfType<string>())
                    {
                        var post = posts.ContainsKey(key) ? posts[key] as Dictionary<string, object> : null;
                        if (post == null) continue;
                        if (MattermostText.Number(post, "create_at") <= seen && seen > 0) continue;
                        if (MattermostText.Number(post, "delete_at") > 0 || MattermostText.Text(post, "user_id") == _me) continue;
                        if (MattermostText.Text(post, "type").StartsWith("system_", StringComparison.Ordinal)) continue;
                        if (_threads && MattermostText.Text(post, "root_id").Length > 0) continue;   // 返信は、スレッドの側で数える
                        fresh.Add(post);
                    }
                }
                if (seen <= 0 && fresh.Count > added) fresh = fresh.Take(added).ToList();   // 初めて見るチャンネルは、増えた数だけ（新しい順）
                var partner = type == "D" ? MattermostText.DirectPartner(MattermostText.Text(channel, "name"), _me) : null;
                var ids = fresh.Select(post => MattermostText.Text(post, "user_id")).ToList();
                if (partner != null) ids.Add(partner);
                var people = client.People(ids);
                Dictionary<string, object> person;
                if (partner != null) notice.Title = people.TryGetValue(partner, out person) ? PersonLabel(person) : "ダイレクトメッセージ";
                if (fresh.Count > 0)
                {
                    var newest = fresh[0];
                    var from = people.TryGetValue(MattermostText.Text(newest, "user_id"), out person) ? PersonLabel(person) : string.Empty;
                    var message = OneLine(MattermostText.Text(newest, "message"));
                    if (message.Length == 0) message = "（本文の無い投稿）";
                    notice.Text = (type == "D" || from.Length == 0 ? string.Empty : from + ": ") + message + (fresh.Count > 1 ? "（ほか " + (fresh.Count - 1) + " 件）" : string.Empty);
                    notice.PostId = MattermostText.Text(newest, "id");
                    if (!MattermostText.IsId(notice.PostId)) notice.PostId = null;
                }
            }
            catch (MattermostRefusal)
            {
                // 数は増えている。中身を引けなくても、知らせは出す
            }
            if (notice.Title.Length == 0) notice.Title = "Mattermost";
            return notice;
        }

        /// <summary>通知に出す人の名前（ニックネームか氏名。無ければ @名前）。</summary>
        private static string PersonLabel(Dictionary<string, object> person)
        {
            var name = OneLine(MattermostText.PersonName(person));
            return name.Length > 0 ? name : "@" + MattermostText.Text(person, "username");
        }

        /// <summary>1 行にして、長ければ切る。</summary>
        public static string OneLine(string text)
        {
            var line = string.Join(" ", (text ?? string.Empty).Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(part => part.Trim()).Where(part => part.Length > 0));
            return line.Length > NoticeChars ? line.Substring(0, NoticeChars) + "…" : line;
        }

        /// <summary>いくつかの知らせを、通知 1 つにまとめる（吹き出しは続けて出すと前のが消える）。1 つならそのまま。無ければ null。</summary>
        public static MattermostNotice Merge(List<MattermostNotice> notices)
        {
            if (notices == null || notices.Count == 0) return null;
            if (notices.Count == 1) return notices[0];
            return new MattermostNotice
            {
                Title = "Mattermost: " + notices.Count + " か所に自分宛ての新着",
                Text = string.Join("\n", notices.Take(4).Select(notice => notice.Title + " — " + notice.Text)) + (notices.Count > 4 ? "\nほか " + (notices.Count - 4) + " か所" : string.Empty),
                PostId = null,
            };
        }
    }
}
