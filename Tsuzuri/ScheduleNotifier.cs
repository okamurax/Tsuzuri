using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Threading;
using Tsuzuri.Markdown;
using Forms = System.Windows.Forms;

namespace Tsuzuri
{
    /// <summary>
    /// カレンダーの予定の通知を Windows の通知で出す（2026-11-22。SPEC 22章「通知の時刻」。Google へ送る前に、想定の時刻に鳴るかを手元で確かめるため）。
    /// アプリに1つ。カレンダーを開いていなくても、Tsuzuri が動いている間は保存先を時々読み、時刻になった回を出す。
    /// ・出すのは、前に見た時刻より後で今までの回（ScheduleRepeat.Alarms）。起動より前・Tsuzuri を閉じていた間の分は出さない
    /// ・スリープなどで間が空いたら、その間の分をまとめて出す（遅れたことを添える）
    /// ・通知は、まず Mac の受け口に渡す（MacNotice。2026-12-15）。渡せなかったときだけ、通知領域のアイコン（NotifyIcon）の吹き出しで出す。Windows 10・11 では通知（トースト）になり、通知センターにも残る。
    ///   アイコンは Tsuzuri が動いている間ずっと置く（消すと、通知センターに残った通知も消えるため）
    /// ・吹き出しを押すと、Tsuzuri を前に出してカレンダーを開く。Mac に渡した通知も、Mac で押すと同じ画面を開く（2026-12-17。受け口が /events で知らせる。MacNoticeEvents）
    /// </summary>
    internal static class ScheduleNotifier
    {
        /// <summary>保存先を見る間隔。</summary>
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

        /// <summary>これより遅れて出す通知には、遅れたことを添える。</summary>
        private static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(2);

        private static DispatcherTimer _timer;
        private static Forms.NotifyIcon _icon;
        private static MacNoticeEvents _events;
        private static Func<string> _path;
        private static Action _opened;

        /// <summary>最後に出した吹き出しを押したとき（予定の通知なら null で、_opened。新しいメールの通知なら、メーラーを出す。2026-12-05）。</summary>
        private static Action _clicked;

        /// <summary>ここまでの通知は出した（または出さないと決めた）。</summary>
        private static DateTime _checkedUntil;

        private static string _readPath;
        private static DateTime _readTime;
        private static long _readLength = -1;
        private static List<ScheduleItem> _items = new List<ScheduleItem>();

        /// <summary>始める。path は保存先（呼ぶたびに今の設定から作る）、opened は通知を押したとき（Tsuzuri を前に出してカレンダーを開く）。</summary>
        public static void Start(Func<string> path, Action opened)
        {
            if (_timer != null) return;
            _path = path;
            _opened = opened;
            _checkedUntil = DateTime.Now;

            try
            {
                _icon = new Forms.NotifyIcon
                {
                    Icon = AppIcon(),
                    Text = "Tsuzuri（カレンダーの通知）",
                    Visible = true,
                };
                _icon.BalloonTipClicked += delegate { Open(); };
                _icon.DoubleClick += delegate { Open(); };
            }
            catch (Exception)
            {
                // 通知領域が使えない（エクスプローラーが落ちているなど）。吹き出しは出せないが、Mac の受け口には渡せるので続ける
                _icon = null;
            }

            // Mac で通知を押したら、その通知の画面を開く（受け口から裏のスレッドで届く。画面のスレッドに移す）
            var dispatcher = Dispatcher.CurrentDispatcher;
            _events = new MacNoticeEvents(MacNotice.DefaultFolder, id => dispatcher.BeginInvoke(new Action(delegate
            {
                var clicked = MacNotice.Clicked(id);
                if (clicked == null) return;
                try
                {
                    clicked();
                }
                catch (Exception)
                {
                }
            })));
            _events.Start();

            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Interval };
            _timer.Tick += delegate { Check(); };
            _timer.Start();
        }

        /// <summary>終わる（アプリを閉じるとき）。アイコンを片付けないと、通知領域に抜け殻が残る。</summary>
        public static void Stop()
        {
            if (_timer != null) _timer.Stop();
            _timer = null;
            if (_events != null) _events.Stop();
            _events = null;
            if (_icon != null)
            {
                _icon.Visible = false;
                _icon.Dispose();
            }
            _icon = null;
        }

        private static System.Drawing.Icon AppIcon()
        {
            try
            {
                var exe = Assembly.GetEntryAssembly()?.Location;
                if (!string.IsNullOrEmpty(exe))
                {
                    var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                    if (icon != null) return icon;
                }
            }
            catch (Exception)
            {
            }
            return System.Drawing.SystemIcons.Information;
        }

        private static void Open()
        {
            try
            {
                var clicked = _clicked ?? _opened;
                if (clicked != null) clicked();
            }
            catch (Exception)
            {
            }
        }

        private static void Check()
        {
            var now = DateTime.Now;
            if (now < _checkedUntil)
            {
                // 時計が戻った（手で直した・時刻の同期）。戻った先から数え直すと同じ通知を2度出すので、出さずに今から数える
                _checkedUntil = now;
                return;
            }

            if (!Read()) return;   // 読めなければ、次に読めたときにその間の分を出す
            var alarms = ScheduleRepeat.Alarms(_items, _checkedUntil, now);
            _checkedUntil = now;
            if (alarms.Count == 0) return;
            Show(alarms, now);
        }

        /// <summary>保存先を読む（変わっていなければ前のまま）。読めなければ false。無ければ予定は無し。</summary>
        private static bool Read()
        {
            string path;
            try
            {
                path = _path != null ? _path() : null;
            }
            catch (Exception)
            {
                return false;
            }
            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    _items = new List<ScheduleItem>();
                    _readPath = path;
                    _readLength = -1;
                    return true;
                }
                if (path == _readPath && info.LastWriteTimeUtc == _readTime && info.Length == _readLength) return true;

                string text;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    text = reader.ReadToEnd();
                _items = ScheduleFile.Parse(text);
                _readPath = path;
                _readTime = info.LastWriteTimeUtc;
                _readLength = info.Length;
                return true;
            }
            catch (Exception)
            {
                // 書き換えの途中・共有フォルダが一時的に見えないなど。次の間隔でまた読む
                return false;
            }
        }

        /// <summary>
        /// 予定のほかの通知（新しいメール。2026-12-05。Mattermost の新着）。kind は Mac の受け口に渡す種類（mail・mattermost）。
        /// Mac に渡せなかったときは、同じ通知領域のアイコンの吹き出しで出す（アイコンを2つ置かないように）。clicked は吹き出しを押したとき。
        /// 吹き出しは続けて出すと前のが消えるので、呼ぶ側でまとめてから呼ぶ。
        /// </summary>
        public static void Notify(string kind, string title, string text, Action clicked)
        {
            Post(kind, title, text, clicked);
        }

        /// <summary>
        /// 通知を出す（2026-12-15）。まず Mac の受け口に渡す（MacNotice。利用者のタスクバーに出て、音が鳴る）。
        /// 渡せなかったときだけ、Windows の吹き出しで出す（受け口を入れていない・Mac の側が止まっている・VM を起動した直後。通知が黙って消えないように）。
        /// 渡すのは裏のスレッド（共有フォルダとつなぐのを待つので）。吹き出しは画面のスレッドに戻って出す。
        /// </summary>
        private static void Post(string kind, string title, string text, Action clicked)
        {
            // 吹き出しの題は 63 文字・本文は 255 文字まで（それより長いと出ない）。Mac に渡す分も同じ長さにそろえる
            title = Clip(title ?? string.Empty, 60);
            text = Clip(text ?? string.Empty, 250);
            // 画面のスレッド（ほかのスレッドから呼ばれても、吹き出しは画面のスレッドで出す）
            var dispatcher = System.Windows.Application.Current != null ? System.Windows.Application.Current.Dispatcher : Dispatcher.CurrentDispatcher;
            MacNotice.Post(MacNotice.DefaultFolder, kind, title, text, clicked ?? _opened, delegate
            {
                dispatcher.BeginInvoke(new Action(delegate { Balloon(title, text, clicked); }));
            });
        }

        /// <summary>Windows の吹き出しで出す。clicked は押したとき（null なら、カレンダーを開く）。</summary>
        private static void Balloon(string title, string text, Action clicked)
        {
            if (_icon == null) return;
            try
            {
                _clicked = clicked;
                _icon.ShowBalloonTip(10000, title, text, Forms.ToolTipIcon.None);
            }
            catch (Exception)
            {
            }
        }

        private static void Show(List<ScheduleAlarm> alarms, DateTime now)
        {
            var first = alarms[0];
            string title;
            var text = new StringBuilder();
            if (alarms.Count == 1)
            {
                title = Name(first.Occurrence.Item);
                text.Append(When(first.At, now));
                if (first.Occurrence.Days > 1)
                    text.Append("（").Append(first.Occurrence.Start.ToString("M/d")).Append("〜").Append(first.Occurrence.End.ToString("M/d")).Append("）");
                if (now - first.At > LateAfter) text.Append("\n").Append(Late(first.At, now));
            }
            else
            {
                // 間が空いて何件も溜まったとき・同じ時刻に何件もあるとき。吹き出しは1つにまとめる（続けて出すと前のが消える）
                title = "予定の通知 " + alarms.Count + " 件";
                foreach (var alarm in alarms.Take(5))
                    text.Append(When(alarm.At, now)).Append("  ").Append(Name(alarm.Occurrence.Item)).Append("\n");
                if (alarms.Count > 5) text.Append("ほか ").Append(alarms.Count - 5).Append(" 件\n");
                if (now - first.At > LateAfter) text.Append("（スリープなどで遅れて出しています）");
            }

            Post("schedule", title, text.ToString().TrimEnd('\n'), null);
        }

        private static string Name(ScheduleItem item)
        {
            return string.IsNullOrWhiteSpace(item.Title) ? "（名前のない予定）" : item.Title;
        }

        private static string When(DateTime at, DateTime now)
        {
            return (at.Date == now.Date ? "" : at.ToString("M/d") + " ") + ScheduleFile.NotifyText(at.TimeOfDay);
        }

        private static string Late(DateTime at, DateTime now)
        {
            var minutes = (int)(now - at).TotalMinutes;
            return "（" + (minutes < 60 ? minutes + " 分" : (minutes / 60) + " 時間") + "遅れて出しています。スリープなどのため）";
        }

        private static string Clip(string text, int max)
        {
            if (text.Length <= max) return text;
            var keep = max - 1;
            if (char.IsHighSurrogate(text[keep - 1])) keep--;   // 絵文字などの 2 つ組の途中で切らない（片方だけ残ると、Mac の受け口が JSON を読めない）
            return text.Substring(0, keep) + "…";
        }
    }
}
