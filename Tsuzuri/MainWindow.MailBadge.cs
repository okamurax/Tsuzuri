using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Tsuzuri.Mail;

namespace Tsuzuri
{
    // MainWindow の一部: 本文の左下のつまみ「メール」の右上に、受信トレイの未読の数を出す（2026-12-01。利用者の希望: iPhone のバッジのように）。
    // 数は全部のアカウントの受信トレイの合計で、全部の画面で同じ（Mail/MailBadge.cs）。0 なら出さない。100 以上は「99+」。
    // メーラーを出したことのある画面があれば、そのメーラーが 5 分ごとの読み直しと既読にしたときに数を知らせる。
    // どの画面もメーラーを出していなければ、起動して少しあとと 5 分ごとに、裏で受信トレイの数だけを数える（パスワードは尋ねない。覚えていないアカウントは数えない）。
    // 同じ見回りで、新しく届いたメールを Windows の通知で知らせる（2026-12-05。利用者の希望。メーラーを出していても見回る。Mail/MailArrivals.cs）。
    public partial class MainWindow
    {
        /// <summary>裏の見回り（アプリで1つ）。</summary>
        private static DispatcherTimer _badgeTimer;

        /// <summary>裏の見回りが数えている最中か。</summary>
        private static bool _badgeBusy;

        /// <summary>ログインではねられたアカウントの名前 → そのときのパスワード（パスワードを入れ直すまで数えない。何度も失敗して締め出されないように）。</summary>
        private static readonly Dictionary<string, string> BadgeAuthFailed = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>起動のとき（画面ごと）: つまみのバッジを数の変化に合わせて出し直すようにし、裏の見回りを始める（アプリで一度だけ）。</summary>
        private void HookMailBadge()
        {
            Action paint = PaintMailBadge;
            MailBadge.Shared.Changed += paint;
            Closed += delegate { MailBadge.Shared.Changed -= paint; };
            PaintMailBadge();
            if (_badgeTimer != null) return;
            // 起動の邪魔をしないよう、初めは少し待ってから。あとは 5 分ごと（メーラーの読み直しと同じ）
            _badgeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(20) };
            _badgeTimer.Tick += delegate
            {
                _badgeTimer.Interval = TimeSpan.FromMinutes(5);
                CountInboxes();
            };
            _badgeTimer.Start();
        }

        private void PaintMailBadge()
        {
            var total = MailBadge.Shared.Total;
            var label = MailBadge.Label(total);
            MailTabBadge.Visibility = label != null ? Visibility.Visible : Visibility.Collapsed;
            MailTabBadgeText.Text = label ?? string.Empty;
            PaintSideTabs();   // つまみの説明にも数を出す
        }

        /// <summary>つまみの説明に足す、未読の数（無ければ空）。</summary>
        private static string MailBadgeTip()
        {
            var total = MailBadge.Shared.Total;
            return total > 0 ? "。受信トレイの未読 " + total + " 通（全部のアカウントの合計）" : string.Empty;
        }

        /// <summary>
        /// 裏の見回り: 全部のアカウントの受信トレイの未読の数を数え（STATUS を1つずつ。画面を止めないよう裏で）、新しく届いたメールを通知で知らせる（2026-12-05）。
        /// 数をバッジに使うのは、どの画面もメーラーを出していないときだけ（出していれば、そのメーラーが読み直して数を知らせる）。
        /// </summary>
        private static void CountInboxes()
        {
            if (_badgeBusy) return;
            var dispatcher = _badgeTimer.Dispatcher;
            _badgeBusy = true;
            var failed = new Dictionary<string, string>(BadgeAuthFailed, StringComparer.Ordinal);
            Task.Run(() =>
            {
                List<MailAccount> accounts = null;
                var counts = new List<Tuple<string, int, long>>();
                var arrived = new List<MailArrival>();
                var refused = new Dictionary<string, string>(StringComparer.Ordinal);
                try
                {
                    string store, problem;
                    bool missing;
                    accounts = MailSettings.Load(out store, out missing, out problem);
                    foreach (var account in accounts ?? new List<MailAccount>())
                    {
                        var password = MailSettings.Password(account);
                        string before;
                        if (password == null || (failed.TryGetValue(account.Name, out before) && before == password)) continue;
                        bool authFailed;
                        string why;
                        var name = account.Name;
                        var check = MailClient.InboxCheck(account, password, validity => MailArrivals.Shared.Since(name, validity), out authFailed, out why);
                        if (authFailed) refused[account.Name] = password;
                        else if (check != null && check.Unread >= 0)
                        {
                            counts.Add(Tuple.Create(account.Name, check.Unread, check.Observed));
                            arrived.AddRange(MailArrivals.Shared.Accept(account.Name, check));
                        }
                    }
                }
                catch (Exception)
                {
                    // 数えられなければ、次の回に
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    _badgeBusy = false;
                    foreach (var pair in refused) BadgeAuthFailed[pair.Key] = pair.Value;
                    if (accounts != null) MailArrivals.Shared.Retain(accounts.Select(account => account.Name));
                    NotifyArrivals(arrived, accounts != null && accounts.Count > 1);
                    if (MailBadge.Shared.HasReporters) return;   // 数えている間にメーラーを出した（そちらの数を使う）
                    if (accounts == null) return;   // mail.json が無い・読めない（一時のこともあるので、数は消さない。メーラーを出せばそちらで決まる）
                    MailBadge.Shared.Retain(accounts.Select(account => account.Name));
                    foreach (var count in counts) MailBadge.Shared.Apply(count.Item1, count.Item2, count.Item3);
                }));
            });
        }

        /// <summary>
        /// 新しく届いたメールを Windows の通知で知らせる（2026-12-05）。メーラーのウィンドウが前に出ていて触っている最中なら知らせない（見えているので）。
        /// 押すと、メーラーのウィンドウを出す。
        /// </summary>
        private static void NotifyArrivals(List<MailArrival> arrived, bool manyAccounts)
        {
            if (arrived.Count == 0) return;
            if (_mailWindow != null && _mailWindow.IsVisible && _mailWindow.IsActive && _mailWindow.WindowState != WindowState.Minimized) return;
            var text = MailArrivals.Text(arrived, manyAccounts);
            if (text == null) return;
            ScheduleNotifier.Notify(text.Item1, text.Item2, ShowMailFromNotice);
        }

        /// <summary>新しいメールの通知を押した: メーラーのウィンドウを出して読み直す。</summary>
        internal static void ShowMailFromNotice()
        {
            var window = FrontWindow();
            if (window == null) return;
            var first = Mail == null || !_mailRefreshed;   // 初めて出すなら、出したときに読む（2度読まない）
            window.ShowMail(true);
            if (!first && Mail != null) Mail.Refresh(true);
        }
    }
}
