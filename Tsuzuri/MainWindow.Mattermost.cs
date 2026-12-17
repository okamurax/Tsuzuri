using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using Tsuzuri.Chat;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: つまみの「Mattermost」（2026-12-14。SPEC 24章。利用者の考え: 画面は Mattermost の Web 版をそのまま使い、Claude は裏で API を呼ぶ）。
    // 画面は Views/MattermostView（設定の場所の Web 版。WebView2）。Claude はこの画面を読まない・操作しない。
    // Claude の道具は mattermost.ps1 → パイプ（mattermost→…）→ Chat/MattermostClient.cs（個人アクセストークンで REST API を呼ぶ）: チャンネルと DM を読む・返信の下書きを置く。
    // 投稿する・消す・直す呼び出しは作っていない（送るのは利用者）。利用者が設定で「Claude に読ませる・下書きを置かせる」を入れていなければ断る。
    // 画面を出していなくても道具は動く（API を呼ぶだけ）。設定は頼みのたびに mattermost.json から読む。
    public partial class MainWindow
    {
        private static AppWindow _mattermostWindow;
        private static MattermostView _mattermostView;

        private static bool MattermostShown
        {
            get { return _mattermostWindow != null && _mattermostWindow.IsShown && _mattermostWindow.WindowState != WindowState.Minimized; }
        }

        private static void ShowMattermost(bool activate)
        {
            EnsureMattermost();
            AppCore.ShowAppWindow(_mattermostWindow, activate);
        }

        /// <summary>場所（サーバー）を設定してあるか（起動のときに、見えないまま画面を用意しておくかを決める。未読の数をつまみに出すため）。</summary>
        private static bool MattermostConfigured()
        {
            try
            {
                string problem;
                var account = MattermostSettings.Load(out problem);
                return account != null && MattermostSettings.IsUsableUrl(account.Url);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Mattermost のウィンドウを作る（出さない）。</summary>
        private static void EnsureMattermost()
        {
            if (_mattermostWindow == null)
            {
                _mattermostView = new MattermostView
                {
                    // 新しい窓で開くリンクは、つまみのブラウザで開く
                    OpenLink = url =>
                    {
                        ShowBrowser(true);
                        if (_browserView != null) _browserView.OpenInNewTab(url);
                    },
                    Test = TestMattermost,
                };
                // 最後に触ったものには数えない（AI に頼む相手を決める材料ではない）
                _mattermostWindow = AppCore.CreateAppWindow("Mattermost — Tsuzuri", _mattermostView, "mattermost", false);
                _mattermostView.IsShown = () => _mattermostWindow != null && _mattermostWindow.IsShown;
                _mattermostWindow.ShownChanged += delegate { if (_mattermostWindow.IsShown) _mattermostView.WindowShown(); };   // 見えないまま読み込んだ分の「保存済みのメッセージ」を、出したときに開く
                _mattermostView.Notice += text => { if (_mattermostWindow != null && _mattermostWindow.IsShown) _mattermostWindow.Status(text); };
                _mattermostView.UnreadChanged += delegate { PaintMattermostBadge(); };   // つまみの右上の数・点（見回りが動いていない間だけ、画面から読んだものを出す）
            }
        }

        // ---- 未読の見回り（2026-12-14。利用者の判断: 通知を画面や WebSocket に頼らず、30 秒おきの問い合わせで取る。Chat/MattermostWatch.cs）
        // 場所と個人アクセストークンがあれば動く（「Claude に読ませる」とは別。読むのは数と、通知に出す投稿の頭だけで、Claude には渡さない）。
        // つまみの数・点はこの見回りから出し、自分宛ての数が増えたら Windows の通知を出す。続けて 3 回つながらなければ、つまみに「!」を出す。
        // トークンが無ければ見回らず、つまみの数は Mattermost の画面の題から読んだものを出す（通知は出ない）。

        private static readonly TimeSpan MattermostWatchInterval = TimeSpan.FromSeconds(30);
        private const int MattermostWatchFailures = 3;
        private static System.Windows.Threading.DispatcherTimer _mattermostTimer;
        private static bool _mattermostBusy;
        private static MattermostWatch _mattermostWatch;
        private static string _mattermostWatched;      // 見回っている相手（場所とトークン。替わったら数え直す）
        private static string _mattermostLabel;        // 見回りから出すつまみの字
        private static int _mattermostFailed;
        private static string _mattermostProblem;

        /// <summary>起動のとき: 見回りを始める（アプリで一度だけ）。</summary>
        private static void StartMattermostWatch()
        {
            if (_mattermostTimer != null) return;
            // 起動の邪魔をしないよう、初めは少し待ってから
            _mattermostTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, AppDispatcher) { Interval = TimeSpan.FromSeconds(15) };
            _mattermostTimer.Tick += delegate
            {
                _mattermostTimer.Interval = MattermostWatchInterval;
                WatchMattermost();
            };
            _mattermostTimer.Start();
        }

        /// <summary>つまみの字を出し直す（見回りが動いていればその数、動いていなければ画面から読んだ数）。</summary>
        private static void PaintMattermostBadge()
        {
            if (_mattermostWatch != null) AppCore.SetChatBadge(_mattermostFailed >= MattermostWatchFailures ? "!" : _mattermostLabel, _mattermostFailed >= MattermostWatchFailures ? _mattermostProblem : null);
            else AppCore.SetChatBadge(_mattermostView != null ? _mattermostView.UnreadLabel : null, null);
        }

        private static void WatchMattermost()
        {
            if (_mattermostBusy || ExitingApp) return;
            MattermostAccount account = null;
            try
            {
                string problem;
                account = MattermostSettings.Load(out problem);
            }
            catch (Exception)
            {
            }
            if (account == null || !MattermostSettings.IsUsableUrl(account.Url) || account.Token.Length == 0)
            {
                if (_mattermostWatch != null)
                {
                    _mattermostWatch = null;
                    _mattermostWatched = null;
                    PaintMattermostBadge();
                }
                return;
            }
            var key = account.Url + "\n" + account.Token;
            if (_mattermostWatch == null || _mattermostWatched != key)
            {
                _mattermostWatch = new MattermostWatch();   // 相手が替わった。数え直す（初めの回は知らせない）
                _mattermostWatched = key;
                _mattermostLabel = null;
                _mattermostFailed = 0;
            }
            var watch = _mattermostWatch;
            var client = new MattermostClient(account.Url, account.Token);
            _mattermostBusy = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                MattermostUnread unread = null;
                string failure = null;
                try
                {
                    unread = watch.Poll(client);
                }
                catch (MattermostRefusal ex)
                {
                    failure = ex.Message;
                }
                catch (Exception ex)
                {
                    failure = ex.GetType().Name + " " + ex.Message;
                }
                AppDispatcher.BeginInvoke(new Action(delegate
                {
                    _mattermostBusy = false;
                    if (!ReferenceEquals(watch, _mattermostWatch)) return;   // 問い合わせの間に設定が替わった
                    if (unread == null)
                    {
                        _mattermostFailed++;
                        _mattermostProblem = failure;
                    }
                    else
                    {
                        _mattermostFailed = 0;
                        _mattermostProblem = null;
                        _mattermostLabel = MattermostText.BadgeLabel(unread.Mentions, unread.Unread);
                        NotifyMattermost(MattermostWatch.Merge(unread.Notices), account.Url);
                    }
                    PaintMattermostBadge();
                }));
            });
        }

        /// <summary>自分宛ての新着を Windows の通知で知らせる。Mattermost のウィンドウが前に出ていて触っている最中なら知らせない（見えているので。メーラーと同じ）。押すと、Mattermost を出して、その投稿を開く。</summary>
        private static void NotifyMattermost(MattermostNotice notice, string url)
        {
            if (notice == null) return;
            if (_mattermostWindow != null && _mattermostWindow.IsShown && _mattermostWindow.IsActive && _mattermostWindow.WindowState != WindowState.Minimized) return;
            var post = notice.PostId;
            ScheduleNotifier.Notify("mattermost", notice.Title, notice.Text, delegate
            {
                ShowMattermost(true);
                if (post != null && _mattermostView != null) _mattermostView.OpenPost(url, post);
            });
        }

        /// <summary>設定の欄の「つながるか試す」（裏のスレッドで）。</summary>
        private static string TestMattermost(string url, string token)
        {
            try
            {
                var me = new MattermostClient(url, token).Me();
                return "つながりました（@" + MattermostText.Text(me, "username") + " として）";
            }
            catch (MattermostRefusal ex)
            {
                return "つながりませんでした: " + ex.Message;
            }
            catch (Exception ex)
            {
                return "つながりませんでした（" + ex.GetType().Name + " " + ex.Message + "）";
            }
        }

        private const string MattermostNotAllowed = "Mattermost は、今、利用者が Claude に渡していない（何もしていない）。利用者に、つまみの「Mattermost」の「設定…」で、場所と個人アクセストークンを入れ、「Claude に読ませる・下書きを置かせる」を入れてもらってから、頼み直す（入れるのは利用者。こちらからはできない）。";

        /// <summary>
        /// mattermost.ps1 の頼み（パイプのスレッドで。画面のスレッドは使わない）。形は mattermost→種類→会話の番号→引数（「名前=値」の行を Base64）。答えは「ok・error」と Base64 で包んだ文。
        /// </summary>
        private static string ServeMattermost(string request)
        {
            var fields = request.Split('\t');
            Func<int, string> field = index => fields.Length > index ? fields[index] : string.Empty;
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                foreach (var line in Encoding.UTF8.GetString(Convert.FromBase64String(field(3))).Split('\n'))
                {
                    var at = line.IndexOf('=');
                    if (at > 0) args[line.Substring(0, at)] = line.Substring(at + 1).Trim('\r');
                }
            }
            catch (FormatException)
            {
                return WatchAnswer("error", "頼みを読めなかった（何もしていない）。");
            }
            var draft = field(1) == "draft";
            try
            {
                string problem;
                var account = MattermostSettings.Load(out problem);
                if (account == null) return WatchAnswer("error", "Mattermost の設定を読めなかった（" + problem + "。何もしていない）。利用者に、つまみの「Mattermost」の「設定…」で保存し直してもらう。");
                if (!account.Ai || !MattermostText.IsUsableUrl(account.Url) || account.Token.Length == 0) return WatchAnswer("error", MattermostNotAllowed);

                // 下書きの文は、AI の置き場所の「mattermost-draft-<名前>.txt」からだけ読む（名前は英数字と - _。ほかのファイルを指せないように）
                if (draft)
                {
                    string name;
                    args.TryGetValue("name", out name);
                    if (!IsDraftName(name)) return WatchAnswer("error", "-Name は英数字と - _ だけ（40 字まで。何もしていない）。下書きの文を " + Path.Combine(AiFiles.Folder, "mattermost-draft-<名前>.txt") + " に書き、その <名前> を -Name に書く。");
                    args["file"] = Path.Combine(AiFiles.Folder, "mattermost-draft-" + name + ".txt");
                    // 置けずに残った下書きのファイルは、3 日で消す（置けたものは、そのとき消している）
                    try
                    {
                        foreach (var old in Directory.GetFiles(AiFiles.Folder, "mattermost-draft-*.txt"))
                            if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-3)) File.Delete(old);
                    }
                    catch (Exception)
                    {
                    }
                }
                var client = new MattermostClient(account.Url, account.Token);
                return WatchAnswer("ok", MattermostTool.Handle(client, field(1), args, Path.Combine(AiFiles.Folder, "mattermost"), field(2), AiFiles.Folder));
            }
            catch (MattermostRefusal ex)
            {
                return WatchAnswer("error", ex.Message);
            }
            catch (Exception ex)
            {
                return WatchAnswer("error", "Mattermost の頼みを扱えなかった（" + ex.GetType().Name + " " + ex.Message + "。" + (draft ? "下書きを置けたかは分からない。利用者に、Mattermost の「下書き」で確かめてもらう" : "何も変えていない") + "）。");
            }
        }

        private static bool IsDraftName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 40) return false;
            foreach (var c in name)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')) return false;
            return true;
        }
    }
}
