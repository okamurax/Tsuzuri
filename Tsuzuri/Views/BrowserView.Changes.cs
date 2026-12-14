using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using Tsuzuri.Web;

namespace Tsuzuri.Views
{
    // BrowserView の一部: ページの変化を Tsuzuri で解析する道具（2026-12-12。利用者の考え: AI が自分の決めた時点で、ページの木を取っておかせる（スナップ）・
    // 決めた間隔で Tsuzuri に取り続けさせる（記録）。AI が次に動いたときに、その間の変化を Tsuzuri がまとめたもの（Web/PageTree.cs）を受け取る。
    // HTML をプロンプトで解析するのを禁じないが、解析そのものを道具にして確かにする）。
    // ・木は、ページの中の Tsuzuri だけの世界（CDP の Page.createIsolatedWorld）で取る。ページの JavaScript からは見えず、書き換えられない。
    //   部品ごとに通し番号を付けて覚えるので、2 つの時点の同じ部品を番号で合わせられる。世界はページ（文書）ごとで、移る・読み込み直すと作り直す（印が替わる）。
    // ・その世界で MutationObserver を置き、時点と時点の間に出て消えた部品（「保存しました」の知らせなど）も拾う。
    // ・入力欄の値は、パスワード・カードの番号などと見える欄は伏せ、字と属性は通信の記録と同じ伏せ方（MaskText）を通す。
    // ・どれも「AI に任せる」の間だけ。任せるのをやめる・任せ直すと、記録を止めてスナップも捨てる。
    public sealed partial class BrowserView
    {
        private sealed class PageRecord
        {
            public int Number;
            /// <summary>始めた会話（止めるのは、始めた会話だけ）。</summary>
            public string Owner;
            public Tab Tab;
            public string Selector;
            public int Every;
            public int Duration;
            public DateTime Planned;
            public DateTime Until;
            /// <summary>取る区切りの数（Duration / Every の切り捨て）。この数を取ったら終える。</summary>
            public int Count;
            public DispatcherTimer Timer;
            public PageSnapshot First;
            public PageSnapshot Last;
            public PageTimeline Timeline = new PageTimeline();
            public double Seq = -1;
            public bool Ended;
            public string EndReason;
            public bool Busy;
            public DateTime Next;
        }

        private sealed class World
        {
            public string Loader;
            public int Context;
        }

        private sealed class Taken
        {
            public PageSnapshot Snapshot;
            public List<string> Transient = new List<string>();
            public double Seq;
        }

        private readonly List<PageSnapshot> _snaps = new List<PageSnapshot>();
        private readonly List<PageRecord> _records = new List<PageRecord>();
        private readonly Dictionary<int, World> _worlds = new Dictionary<int, World>();
        /// <summary>タブごとの、作っている途中の世界（記録と -Snap が同時に作って、印が 2 つにならないように）。</summary>
        private readonly Dictionary<int, Task<int>> _worldMaking = new Dictionary<int, Task<int>>();
        /// <summary>スナップを取った会話（スナップの番号 → 会話）。</summary>
        private readonly Dictionary<int, string> _snapOwners = new Dictionary<int, string>();
        private int _snapNext = 1, _recordNext = 1;
        /// <summary>任せ直した回数（任せ直す前に始めた取り込みの結果を、あとから入れない）。</summary>
        private int _changesEpoch;

        private const int SnapNodes = 15000, SnapKeep = 10, RecordsRunning = 3, RecordsKept = 10, DiffLines = 60, AnswerMax = 20000;
        private const int EveryMin = 10, EveryMax = 3600, DurationMax = 3600, AfterMax = 3600;

        /// <summary>スナップと記録を全部捨てる（任せるのをやめた・任せ直した）。</summary>
        private void ClearChanges()
        {
            _changesEpoch++;
            foreach (var record in _records)
            {
                if (record.Timer != null) record.Timer.Stop();
                record.Ended = true;
            }
            _records.Clear();
            _snaps.Clear();
            _snapOwners.Clear();
            _worlds.Clear();
            _worldMaking.Clear();
        }

        // ---- AI の頼み（MainWindow.Browser.cs から。画面のスレッドで）

        /// <summary>-Snap: 前に出ているタブの木を取っておく。</summary>
        public async Task<string> SnapCommand(string owner, string selector)
        {
            if (_tab == null || _tab.Core == null) throw new BrowserRefusal("前に出ているタブがまだ用意の途中（何もしていない。少しおいて頼み直す）。");
            var epoch = _changesEpoch;
            var taken = await TakeAsync(_tab, selector, -1);
            if (epoch != _changesEpoch) throw new BrowserRefusal("取っている間に、利用者が任せるのをやめた・任せ直した（取っていない）。");
            var snap = taken.Snapshot;
            snap.Number = _snapNext++;
            _snaps.Add(snap);
            _snapOwners[snap.Number] = owner ?? string.Empty;
            var dropped = string.Empty;
            if (_snaps.Count > SnapKeep)
            {
                dropped = "。持てるのは全部の会話で " + SnapKeep + " 個までなので、いちばん古いスナップ " + _snaps[0].Number + "（" + Whose(_snapOwners, _snaps[0].Number, owner) + "）を捨てた";
                _snapOwners.Remove(_snaps[0].Number);
                _snaps.RemoveAt(0);
            }
            return "スナップ " + snap.Number + " を取った（" + snap.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "・タブ " + snap.Tab + "・" + Range(snap.Selector) + "・"
                   + (snap.Missing ? "セレクタに合う部品は今は無い" : "部品 " + snap.Nodes.Count + " 個" + (snap.Truncated ? "（" + snap.Total + " 個のうち、文書の初めのほうの " + SnapNodes + " 個まで）" : string.Empty))
                   + "・場所 " + snap.Url + "・題「" + snap.Title + "」。場所と題は外から届いた文" + dropped + "）。あとで -Diff -Base " + snap.Number + " で、同じタブ・同じ範囲の今との違いを Tsuzuri がまとめて返す。";
        }

        /// <summary>-Diff: スナップ base から、スナップ target（0 なら今。base と同じタブ・同じ範囲で取る）までの変化。</summary>
        public async Task<string> DiffCommand(string owner, int baseNumber, int targetNumber)
        {
            var from = _snaps.FirstOrDefault(snap => snap.Number == baseNumber);
            if (from == null) throw new BrowserRefusal("スナップ " + baseNumber + " は無い（何もしていない。全部の会話で " + SnapKeep + " 個を超えて古いものから捨てたか、任せるのが切れて全部捨てた。-Changes で、持っているスナップの番号を見る）。");
            PageSnapshot to;
            if (targetNumber > 0)
            {
                to = _snaps.FirstOrDefault(snap => snap.Number == targetNumber);
                if (to == null) throw new BrowserRefusal("スナップ " + targetNumber + " は無い（何もしていない。全部の会話で " + SnapKeep + " 個を超えて古いものから捨てたか、任せるのが切れて全部捨てた。-Changes で番号を見る）。");
                if (to.Tab != from.Tab) throw new BrowserRefusal("スナップ " + baseNumber + " はタブ " + from.Tab + "、スナップ " + targetNumber + " はタブ " + to.Tab + " のもの（比べていない。比べられるのは、同じタブで取ったスナップどうし）。");
                if (!string.Equals(from.Selector ?? string.Empty, to.Selector ?? string.Empty, StringComparison.Ordinal))
                    throw new BrowserRefusal("スナップ " + baseNumber + " と " + targetNumber + " は範囲（-Selector）が違う（比べていない。比べられるのは、同じ範囲で取ったスナップどうし）。");
            }
            else
            {
                var tab = _tabs.FirstOrDefault(each => each.Id == from.Tab);
                if (tab == null || tab.Closed) throw new BrowserRefusal("スナップ " + baseNumber + " のタブ " + from.Tab + " は閉じた（今とは比べられない。ほかのスナップどうしなら -Target で比べられる）。");
                var epoch = _changesEpoch;
                to = (await TakeAsync(tab, from.Selector, -1)).Snapshot;
                if (epoch != _changesEpoch) throw new BrowserRefusal("取っている間に、利用者が任せるのをやめた・任せ直した（比べていない）。");
            }
            var change = PageDiff.Compare(from, to);
            var lines = PageDiff.Lines(change, DiffLines);
            var text = new StringBuilder();
            text.Append("スナップ ").Append(from.Number).Append("（").Append(from.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("）から ")
                .Append(targetNumber > 0 ? "スナップ " + to.Number : "今").Append("（").Append(to.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("）までの変化（タブ ")
                .Append(from.Tab).Append("・").Append(Range(from.Selector)).Append("。").Append(Notes).Append("）:\n");
            if (lines.Count == 0) text.Append("変化なし\n");
            foreach (var line in lines) text.Append(line).Append('\n');
            var net = NetSummary(from.Tab, from.Time, to.Time);
            if (net != null) text.Append("その間の通信: ").Append(net).Append('\n');
            return text.ToString();
        }

        /// <summary>-Record: 決めた間隔で木を取り続け、区切りごとの変化を覚える。</summary>
        public async Task<string> RecordCommand(string owner, string selector, int every, int duration, int after)
        {
            if (_tab == null || _tab.Core == null) throw new BrowserRefusal("前に出ているタブがまだ用意の途中（何もしていない。少しおいて頼み直す）。");
            if (every < EveryMin || every > EveryMax) throw new BrowserRefusal("-Every は " + EveryMin + "〜" + EveryMax + " 秒（何もしていない）。");
            if (duration < every || duration > DurationMax) throw new BrowserRefusal("-Duration は -Every 以上、" + DurationMax + " 秒（60 分）まで（何もしていない）。");
            if (after < 0 || after > AfterMax) throw new BrowserRefusal("-After は 0〜" + AfterMax + " 秒（何もしていない）。");
            var running = _records.Count(each => !each.Ended);
            if (running >= RecordsRunning) throw new BrowserRefusal("同時に動かせる変化の記録は、全部の会話で " + RecordsRunning + " つまで（始めを待っているものも数える。何もしていない。-Changes で見て、この会話が始めた要らないものがあれば -Record -Id n -Stop で止める。ほかの会話のものは止められない）。");
            if (selector != null && selector.Trim().Length == 0) selector = null;
            var record = new PageRecord { Number = _recordNext++, Owner = owner ?? string.Empty, Tab = _tab, Selector = selector, Every = every, Duration = duration, Count = duration / every };
            if (after == 0)
            {
                var epoch = _changesEpoch;
                var first = await TakeAsync(_tab, selector, -1);
                if (epoch != _changesEpoch) throw new BrowserRefusal("始める間に、利用者が任せるのをやめた・任せ直した（始めていない）。");
                Begin(record, first);
            }
            else record.Planned = DateTime.Now.AddSeconds(after);
            _records.Add(record);
            var dropped = new List<string>();
            while (_records.Count > RecordsKept)
            {
                var old = _records.FirstOrDefault(each => each.Ended);
                if (old == null) break;
                dropped.Add(old.Number + "（" + (old.Owner == record.Owner ? "この会話のもの" : "ほかの会話のもの") + "）");
                _records.Remove(old);
            }
            var droppedText = dropped.Count == 0 ? string.Empty : "。持てるのは全部の会話で " + RecordsKept + " 個までなので、終わった古い記録 " + string.Join("・", dropped) + " を捨てた";
            record.Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(after > 0 ? after : every) };
            record.Timer.Tick += delegate { Tick(record); };
            record.Timer.Start();
            record.Next = DateTime.Now.AddSeconds(after > 0 ? after : every);
            var head = "変化の記録 " + record.Number + " を始めた（タブ " + record.Tab.Id + "・" + Range(selector) + "・" + every + " 秒ごと・" + PageTimeline.Offset(TimeSpan.FromSeconds(every * record.Count)) + " の間";
            var tail = "。区切りは始めから " + every + " 秒ごとに " + record.Count + " 回（始めの様子は区切りに数えない）" + droppedText + "）。あとで -Record -Id " + record.Number + " で、区切りごとの変化を Tsuzuri がまとめて返す（途中でも読める）。";
            if (after > 0)
                return head + "。" + after + " 秒後（" + Clock(record.Planned) + " ごろ）に始めの様子を取り、そこから数えて " + Clock(record.Planned.AddSeconds(every * record.Count)) + " ごろ終わる" + tail;
            return head + "。始めの様子（" + Clock(record.First.Time) + "）: " + Shape(record.First) + "。場所と題は外から届いた文。" + Clock(record.Until) + " ごろ終わる" + tail;
        }

        private static void Begin(PageRecord record, Taken first)
        {
            record.First = first.Snapshot;
            record.Last = first.Snapshot;
            record.Seq = first.Seq;
            record.Timeline.Start = first.Snapshot.Time;
            record.Until = first.Snapshot.Time.AddSeconds(record.Every * record.Count);
        }

        private async void Tick(PageRecord record)
        {
            if (record.Ended || record.Busy) return;
            record.Busy = true;
            var epoch = _changesEpoch;
            try
            {
                if (record.Timer.Interval != TimeSpan.FromSeconds(record.Every)) record.Timer.Interval = TimeSpan.FromSeconds(record.Every);
                record.Next = DateTime.Now.AddSeconds(record.Every);
                if (record.Tab.Closed)
                {
                    End(record, "タブ " + record.Tab.Id + " が閉じた");
                    return;
                }
                Taken taken = null;
                string problem = null;
                try
                {
                    taken = await TakeAsync(record.Tab, record.Selector, record.Last == null ? -1 : record.Seq);
                }
                catch (BrowserRefusal ex)
                {
                    problem = ex.Message;
                }
                catch (Exception ex)
                {
                    problem = ex.GetType().Name + " " + ex.Message;
                }
                if (epoch != _changesEpoch || record.Ended) return;
                if (record.Last == null)
                {
                    // 遅らせて始めた記録の、始めの様子
                    if (taken == null)
                    {
                        End(record, "始めの様子を取れなかった（" + problem + "）");
                        return;
                    }
                    Begin(record, taken);
                    return;
                }
                if (taken == null) record.Timeline.Buckets.Add(new PageBucket { Time = DateTime.Now, Problem = problem });
                else
                {
                    var change = PageDiff.Compare(record.Last, taken.Snapshot);
                    change.Transient.AddRange(taken.Transient);
                    record.Timeline.Buckets.Add(new PageBucket { Time = taken.Snapshot.Time, Change = change, Net = NetSummary(record.Tab.Id, record.Last.Time, taken.Snapshot.Time) });
                    record.Last = taken.Snapshot;
                    record.Seq = taken.Seq;
                }
                if (record.Timeline.Buckets.Count >= record.Count) End(record, "決めた " + record.Count + " 区切りを取った");
            }
            finally
            {
                record.Busy = false;
            }
        }

        private static void End(PageRecord record, string reason)
        {
            record.Ended = true;
            record.EndReason = reason;
            if (record.Timer != null) record.Timer.Stop();
        }

        /// <summary>-Record -Id n [-From k]: 記録の時間の流れ。</summary>
        public string RecordRead(string owner, int number, int from)
        {
            var record = _records.FirstOrDefault(each => each.Number == number);
            if (record == null) throw new BrowserRefusal("変化の記録 " + number + " は無い（何もしていない。全部の会話で " + RecordsKept + " 個を超えて終わった古いものから捨てたか、任せるのが切れて全部捨てた。-Changes で番号を見る）。");
            var text = new StringBuilder();
            text.Append("変化の記録 ").Append(record.Number).Append("（").Append(record.Owner == (owner ?? string.Empty) ? "この会話が始めたもの" : "ほかの会話が始めたもの").Append("・タブ ").Append(record.Tab.Id).Append("・").Append(Range(record.Selector)).Append("・").Append(record.Every).Append(" 秒ごと・")
                .Append(PageTimeline.Offset(TimeSpan.FromSeconds(record.Every * record.Count))).Append(" の間）: ").Append(State(record)).Append('\n');
            if (record.First == null)
            {
                text.Append("まだ始めの様子を取っていない（").Append(record.Planned.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append(" ごろに取る）\n");
                return text.ToString();
            }
            text.Append("始め（").Append(record.First.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("）: ").Append(Shape(record.First))
                .Append("。行の時刻は始めからの分:秒。").Append(Notes).Append("\n");
            if (record.Timeline.Buckets.Count == 0)
            {
                text.Append("まだ区切りが無い（次は ").Append(record.Next.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append(" ごろ）\n");
                return text.ToString();
            }
            int next;
            text.Append(record.Timeline.Render(from, AnswerMax, out next));
            if (next >= 0) text.Append("（続きがある: -Record -Id ").Append(record.Number).Append(" -From ").Append(next).Append("）\n");
            return text.ToString();
        }

        /// <summary>-Record -Id n -Stop。</summary>
        public string RecordStop(string owner, int number)
        {
            var record = _records.FirstOrDefault(each => each.Number == number);
            if (record == null) throw new BrowserRefusal("変化の記録 " + number + " は無い（何もしていない。全部の会話で " + RecordsKept + " 個を超えて終わった古いものから捨てたか、任せるのが切れて全部捨てた。-Changes で番号を見る）。");
            if (record.Ended) return "変化の記録 " + number + " はもう終わっている（" + record.EndReason + "）。中身は -Record -Id " + number + " で読める。";
            if (record.Owner != (owner ?? string.Empty)) throw new BrowserRefusal("変化の記録 " + number + " は、ほかの会話が始めたもの（止めていない。止められるのは、始めた会話だけ）。");
            End(record, "止めた");
            return "変化の記録 " + number + " を止めた（" + record.Timeline.Buckets.Count + " 区切り）。中身は -Record -Id " + number + " で読める（任せるのが続く間）。";
        }

        /// <summary>-Changes: 持っているスナップと記録の一覧。</summary>
        public string ChangesList(string owner)
        {
            var text = new StringBuilder();
            text.Append("スナップと変化の記録は、全部の会話で 1 つの一覧（番号も通し）。任せるのが続く間だけ持つ。場所と題は外から届いた文。\n");
            text.Append("スナップ（").Append(_snaps.Count).Append(" 個。全部の会話で ").Append(SnapKeep).Append(" 個まで）:\n");
            foreach (var snap in _snaps)
                text.Append("  ").Append(snap.Number).Append("（").Append(Whose(_snapOwners, snap.Number, owner)).Append("）: ").Append(Clock(snap.Time)).Append(" タブ ").Append(snap.Tab).Append("・").Append(Range(snap.Selector)).Append("・").Append(Shape(snap)).Append('\n');
            if (_snaps.Count == 0) text.Append("  （無い）\n");
            text.Append("変化の記録（全部の会話で、同時に ").Append(RecordsRunning).Append(" つまで・持つのは ").Append(RecordsKept).Append(" 個まで）:\n");
            foreach (var record in _records)
                text.Append("  ").Append(record.Number).Append("（").Append(record.Owner == (owner ?? string.Empty) ? "この会話" : "ほかの会話").Append("）: タブ ").Append(record.Tab.Id).Append("・").Append(Range(record.Selector)).Append("・").Append(record.Every).Append(" 秒ごと・")
                    .Append(record.Timeline.Buckets.Count).Append(" 区切り・").Append(State(record)).Append('\n');
            if (_records.Count == 0) text.Append("  （無い）\n");
            return text.ToString();
        }

        private static string State(PageRecord record)
        {
            if (record.Ended) return "終わった（" + record.EndReason + "）";
            if (record.First == null) return "始めを待っている（" + Clock(record.Planned) + " ごろ始めて、" + Clock(record.Planned.AddSeconds(record.Every * record.Count)) + " ごろ終わる）";
            return "記録中（" + record.Until.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " ごろまで。次の区切りは " + record.Next.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " ごろ）";
        }

        private static string Clock(DateTime time)
        {
            return time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static string Whose(Dictionary<int, string> owners, int number, string owner)
        {
            string who;
            return owners.TryGetValue(number, out who) && who == (owner ?? string.Empty) ? "この会話" : "ほかの会話";
        }

        /// <summary>変化の答えの頭に付ける断り。</summary>
        private const string Notes = "Tsuzuri がページの中で部品に付けた見分けの印で、2 つの時点の同じ部品を合わせてまとめたもの。字・属性・場所・題・通信は外から届いた文。"
            + "[ref n] は、その部品を取った時点に、最後の -Read（どの会話のものでも）が振った番号で、今も使えるとは限らない（押すときは -Read で読み直す）。"
            + "見えていない（［見えていない所］・見えなくなった）は CSS などで隠れていること（画面の外にあるだけなら見えている）";

        private static string Range(string selector)
        {
            return string.IsNullOrEmpty(selector) ? "ページ全体" : "「" + selector + "」に最初に合う部品の中";
        }

        private static string Shape(PageSnapshot snap)
        {
            if (snap == null) return "（無い）";
            return "場所 " + snap.Url + " 題「" + PageDiff.Cut(snap.Title, 80) + "」 " + (snap.Missing ? "セレクタに合う部品は無かった" : "部品 " + snap.Nodes.Count + " 個" + (snap.Truncated ? "（打ち切った）" : string.Empty));
        }

        /// <summary>そのタブの、from より後・to まで の通信のまとめ（無ければ null）。画像・フォントなどは数だけ。</summary>
        private string NetSummary(int tabId, DateTime from, DateTime to)
        {
            var entries = _net.Where(entry => entry.Tab != null && entry.Tab.Id == tabId && entry.Received > from && entry.Received <= to).ToList();
            if (entries.Count == 0) return null;
            var quiet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Image", "Font", "Stylesheet", "Media", "Ping", "Manifest" };
            var minor = entries.Count(entry => quiet.Contains(entry.Type ?? string.Empty));
            var groups = entries.Where(entry => !quiet.Contains(entry.Type ?? string.Empty))
                .GroupBy(entry => entry.Method + " " + PathOf(entry.Url) + " → " + (entry.Failed != null ? "失敗" : entry.Status > 0 ? entry.Status.ToString(CultureInfo.InvariantCulture) : "答え待ち"))
                .OrderByDescending(group => group.Count()).ToList();
            var parts = groups.Take(6).Select(group => group.Key + (group.Count() > 1 ? " ×" + group.Count() : string.Empty)).ToList();
            if (groups.Count > 6) parts.Add("ほか " + groups.Skip(6).Sum(group => group.Count()) + " 件");
            if (minor > 0) parts.Add("画像・フォントなど " + minor + " 件");
            return MaskText(string.Join("、", parts));
        }

        private static string PathOf(string url)
        {
            Uri parsed;
            if (!Uri.TryCreate(url ?? string.Empty, UriKind.Absolute, out parsed)) return PageDiff.Cut(url, 80);
            return PageDiff.Cut(parsed.Host + parsed.AbsolutePath, 80);
        }

        // ---- 木を取る

        /// <summary>タブの木を取る。since は、出て消えた部品をどの番号より後から受け取るか（-1 なら受け取らず、今の番号だけ）。</summary>
        private async Task<Taken> TakeAsync(Tab tab, string selector, double since)
        {
            if (tab.Closed || tab.Core == null) throw new BrowserRefusal("タブ " + tab.Id + " が閉じた・用意の途中（取っていない）。");
            var script = TreeScript.Replace("%SEL%", new JavaScriptSerializer().Serialize(selector ?? string.Empty))
                .Replace("%LIMIT%", SnapNodes.ToString(CultureInfo.InvariantCulture)).Replace("%SINCE%", since.ToString(CultureInfo.InvariantCulture));
            Dictionary<string, object> value = null;
            for (var attempt = 0; attempt < 2 && value == null; attempt++)
            {
                var context = await WorldOf(tab);
                if (context == 0) continue;
                var json = new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "expression", script }, { "contextId", context }, { "returnByValue", true } });
                string answer;
                try
                {
                    answer = await tab.Core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", json);
                }
                catch (Exception)
                {
                    // 世界が無くなっていた（ページが移った）。覚えている世界を捨てて、作り直してもう一度
                    // （答えたのに台本が失敗しただけなら、作り直さない。印が替わって「読み込み直された」と見えるので）
                    World known;
                    if (_worlds.TryGetValue(tab.Id, out known) && known.Context == context) _worlds.Remove(tab.Id);
                    continue;
                }
                var parsed = await Task.Run(() => ParseEvent(answer));
                if (parsed == null || parsed.ContainsKey("exceptionDetails")) continue;
                var result = parsed.ContainsKey("result") ? parsed["result"] as Dictionary<string, object> : null;
                value = result != null && result.ContainsKey("value") ? result["value"] as Dictionary<string, object> : null;
            }
            if (value == null) throw new BrowserRefusal("ページの木を取れなかった（読み込みの途中などで、ページが答えなかった。少しおいて頼み直す）。");
            if (Str(value, "problem").Length > 0) throw new BrowserRefusal(Str(value, "problem"));
            var serial = ReadSerial.ToString(CultureInfo.InvariantCulture) + "-";
            return await Task.Run(() => Build(value, tab.Id, selector, serial));
        }

        private static Taken Build(Dictionary<string, object> value, int tabId, string selector, string serial)
        {
            var snap = new PageSnapshot
            {
                Time = DateTime.Now,
                Tab = tabId,
                Token = Str(value, "token"),
                Url = MaskText(Str(value, "url")),
                Title = Str(value, "title"),
                Selector = string.IsNullOrEmpty(selector) ? null : selector,
                Missing = value.ContainsKey("missing") && Equals(value["missing"], true),
                Truncated = value.ContainsKey("cut") && Equals(value["cut"], true),
                Total = (int)Dbl(value, "total"),
            };
            var nodes = value.ContainsKey("nodes") ? value["nodes"] as IList : null;
            if (nodes != null)
            {
                foreach (var item in nodes)
                {
                    var row = item as IList;
                    if (row == null || row.Count < 7) continue;
                    var node = new PageNode
                    {
                        Id = Convert.ToInt32(row[0], CultureInfo.InvariantCulture),
                        Parent = Convert.ToInt32(row[1], CultureInfo.InvariantCulture),
                        Tag = Convert.ToString(row[2], CultureInfo.InvariantCulture),
                        Text = MaskText(Convert.ToString(row[3], CultureInfo.InvariantCulture)),
                        Visible = Convert.ToInt32(row[5], CultureInfo.InvariantCulture) != 0,
                    };
                    var attrs = row[4] as Dictionary<string, object>;
                    if (attrs != null)
                        foreach (var pair in attrs) node.Attrs[pair.Key] = MaskText(Convert.ToString(pair.Value, CultureInfo.InvariantCulture));
                    var mark = Convert.ToString(row[6], CultureInfo.InvariantCulture);
                    if (!string.IsNullOrEmpty(mark) && mark.StartsWith(serial, StringComparison.Ordinal)) node.Ref = mark.Substring(serial.Length);
                    snap.Nodes.Add(node);
                }
            }
            var taken = new Taken { Snapshot = snap, Seq = Dbl(value, "seq") };
            var flashes = value.ContainsKey("flash") ? value["flash"] as IList : null;
            if (flashes != null)
                foreach (var flash in flashes) taken.Transient.Add(MaskText(Convert.ToString(flash, CultureInfo.InvariantCulture)));
            return taken;
        }

        /// <summary>そのタブの今の文書に、Tsuzuri だけの世界を用意して、その番号を返す（覚えていない・文書が替わっていれば作る）。</summary>
        private async Task<int> WorldOf(Tab tab)
        {
            // 同じタブで作っている途中なら、それを待ってから（記録と -Snap が同時に文書の替わり目に来て、世界と印を 2 つ作らない）
            Task<int> making;
            while (_worldMaking.TryGetValue(tab.Id, out making) && !making.IsCompleted)   // 済んだものは待たない（済んだ Task の await はその場で続くので、消されるのを待つと回り続ける）
            {
                await making;   // 待った間に作られたものを使う
            }
            var task = MakeWorld(tab);
            _worldMaking[tab.Id] = task;
            try
            {
                return await task;
            }
            finally
            {
                if (_worldMaking.TryGetValue(tab.Id, out making) && making == task) _worldMaking.Remove(tab.Id);
            }
        }

        private async Task<int> MakeWorld(Tab tab)
        {
            var tree = await DevCall(tab, "Page.getFrameTree", "{}");
            var frameTree = tree != null && tree.ContainsKey("frameTree") ? tree["frameTree"] as Dictionary<string, object> : null;
            var frame = frameTree != null && frameTree.ContainsKey("frame") ? frameTree["frame"] as Dictionary<string, object> : null;
            if (frame == null) return 0;
            var loader = Str(frame, "loaderId");
            World world;
            if (_worlds.TryGetValue(tab.Id, out world) && world.Loader == loader) return world.Context;
            var made = await DevCall(tab, "Page.createIsolatedWorld", new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "frameId", Str(frame, "id") }, { "worldName", "tsuzuri-changes" } }));
            var context = made != null ? (int)Dbl(made, "executionContextId") : 0;
            if (context == 0) return 0;
            _worlds[tab.Id] = new World { Loader = loader, Context = context };
            return context;
        }

        // Tsuzuri だけの世界で動かす。globalThis はこの世界だけのもので、ページの JavaScript からは見えない。
        // 部品の番号は WeakMap で覚え（ページの DOM には何も書かない）、出て消えた部品は MutationObserver で拾う
        private const string TreeScript = @"(() => {
  const S = globalThis.__tsuzuriTree || (globalThis.__tsuzuriTree = { ids: new WeakMap(), next: 1, token: Math.random().toString(36).slice(2) + Date.now().toString(36), born: new WeakMap(), flash: [], seq: 0 });
  if (!S.mo && typeof MutationObserver !== 'undefined') {
    S.mo = new MutationObserver(list => {
      for (const m of list) {
        for (const n of m.addedNodes) if (n.nodeType === 1 && !S.born.has(n)) S.born.set(n, ++S.seq);
        for (const n of m.removedNodes) {
          // 出た時点（born）を覚える。取り込みごとに、前に取った時点より後に出て、次に取るまでに消えたものだけを「出てすぐ消えた」とする（ほかの取り込みが間に取っていても）
          // 知らせは動いたあとに届くので、まだ文書の中にあれば、動かしただけ（取り除かれていない）
          if (n.nodeType !== 1 || !S.born.has(n) || n.isConnected) continue;
          const t = (n.textContent || '').replace(/\s+/g, ' ').trim();
          if (!t) continue;
          S.flash.push({ seq: ++S.seq, born: S.born.get(n), at: m.target, text: n.tagName.toLowerCase() + ' 「' + (t.length > 80 ? t.slice(0, 80) + '…' : t) + '」' });
          if (S.flash.length > 200) S.flash.shift();
        }
      }
    });
    S.mo.observe(document, { childList: true, subtree: true });
  }
  const sel = %SEL%, limit = %LIMIT%, since = %SINCE%;
  let root = document.body || document.documentElement;
  if (sel) {
    try { root = document.querySelector(sel); } catch (e) { return { problem: 'その選び方（CSS のセレクタ）を読めない（何もしていない）: ' + e.message }; }
  }
  const head = { token: S.token, url: location.href, title: document.title, seq: S.seq };
  const flash = [];
  if (since >= 0) {
    const seen = new Map();
    for (const f of S.flash) {
      if (f.seq <= since || f.born <= since) continue;
      if (root && !(f.at && f.at.isConnected && (root === f.at || root.contains(f.at)))) continue;
      seen.set(f.text, (seen.get(f.text) || 0) + 1);
    }
    for (const [t, c] of seen) { if (flash.length >= 30) break; flash.push(c > 1 ? t + ' ×' + c : t); }
  }
  head.flash = flash;
  if (!root) { head.missing = true; head.nodes = []; head.total = 0; return head; }
  const keep = ['id','class','role','aria-label','aria-expanded','aria-selected','aria-checked','aria-pressed','aria-hidden','aria-disabled','aria-current','aria-busy','disabled','checked','selected','open','hidden','href','src','title','alt','placeholder','name','type'];
  const cut = (t, n) => t.length > n ? t.slice(0, n) + '…' : t;
  const secret = el => el.type === 'password' || /cc-|one-time-code|password/i.test(el.autocomplete || '') || /pass|card|cvv|cvc|otp|pin|secret|token/i.test((el.name || '') + ' ' + (el.id || ''));
  const visible = el => { try { return el.checkVisibility ? el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) : el.getClientRects().length > 0; } catch (e) { return true; } };
  const idOf = n => { let v = S.ids.get(n); if (!v) { v = S.next++; S.ids.set(n, v); } return v; };
  const nodes = []; let total = 0, cutOff = false;
  const walk = (el, parent) => {
    total++;
    if (nodes.length >= limit) { cutOff = true; return; }
    const id = idOf(el);
    const a = {};
    for (const k of keep) { const v = el.getAttribute(k); if (v !== null) a[k] = cut(v, 200); }
    if (a['class']) a['class'] = a['class'].trim().split(/\s+/).slice(0, 3).join(' ');
    const tag = el.tagName;
    if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
      a.value = secret(el) ? '（伏せた）' : cut(String(el.value || ''), 200);
      if (el.type === 'checkbox' || el.type === 'radio') { if (el.checked) a.checked = ''; else delete a.checked; }
      if (el.disabled) a.disabled = ''; else delete a.disabled;
    }
    if (tag === 'OPTION') { if (el.selected) a.selected = ''; else delete a.selected; }
    if (tag === 'DETAILS' || tag === 'DIALOG') { if (el.open) a.open = ''; else delete a.open; }
    let own = '';
    if (tag !== 'INPUT' && tag !== 'TEXTAREA') for (const n of el.childNodes) if (n.nodeType === 3) own += ' ' + n.textContent;
    own = own.replace(/\s+/g, ' ').trim();
    nodes.push([id, parent, tag.toLowerCase(), cut(own, 200), a, visible(el) ? 1 : 0, el.getAttribute('data-tsuzuri-ref') || '']);
    if (tag === 'svg' || tag === 'SVG') return;
    for (const k of el.children) if (!/^(SCRIPT|STYLE|NOSCRIPT|TEMPLATE|LINK|META)$/.test(k.tagName)) walk(k, id);
    if (el.shadowRoot) for (const k of el.shadowRoot.children) walk(k, id);
  };
  walk(root, 0);
  head.nodes = nodes; head.total = total; head.cut = cutOff;
  return head;
})()";
    }
}
