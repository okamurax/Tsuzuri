using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Tsuzuri.Markdown;

namespace Tsuzuri.Views
{
    // CalendarView の一部: 保存先の読み書き・見張り（外で書き換わったら出し直す）・AI に渡す今の状態（2026-11-21 に CalendarView.cs から分けた）。
    public sealed partial class CalendarView
    {
        // ---------------------------------------------------------------
        // 読み書き
        // ---------------------------------------------------------------

        /// <summary>
        /// 保存先の中身を読む。無ければ空。読めなければ（ほかのソフトが書いている最中など）false。
        /// 読めないときに空として扱うと、次に直したときに空のまま保存して、予定が全部消える（2026-11-21 のレビューで見つけた）。
        /// </summary>
        private bool TryRead(out string text)
        {
            try
            {
                if (!File.Exists(_path) && !string.IsNullOrEmpty(_loadedText))
                {
                    // 一度予定を読んだファイルが見えない: 共有の切断・同期や保存の名前替えの最中のことがある。予定ゼロとして読むと、
                    // 次に直したときに空の一覧で上書きして、予定が全部消える（2026-12-09 のレビュー）。見えるまで直させない
                    text = null;
                    _status("予定の保存先が見つかりません（少しして読み直します。それまで予定は直せません）: " + _path);
                    return false;
                }
                text = File.Exists(_path) ? File.ReadAllText(_path, Encoding.UTF8) : string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                text = null;
                _status("予定を読めませんでした（少しして読み直します。それまで予定は直せません）: " + ex.Message);
                return false;
            }
        }

        /// <summary>初めに読む。読めなければ空のまま出し、直せないようにする（見張りが読めるまで読み直す）。</summary>
        private void Load()
        {
            string text;
            _loadedStamp = Stamp();
            if (!TryRead(out text)) return;
            _book.Replace(text);
            _loadedText = text;
        }

        private DateTime Stamp()
        {
            try
            {
                return File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
            }
            catch (Exception)
            {
                return DateTime.MinValue;
            }
        }

        /// <summary>
        /// 直す前に呼ぶ。外（Claude・ほかの画面のカレンダー）で書き換わっていたら読み直す（変わったかは中身で決める。更新日時は秒単位の場所もあり、
        /// 同じ秒の書き換えを見落として上書きしたため）。読めなければ false（直さない）。
        /// 読み直したあとは、直す相手を Current で探し直す（前は読み直したら操作ごとやめていて、打った名前や落とした見出しが消えた）。
        /// </summary>
        private bool Sync()
        {
            string text;
            if (!TryRead(out text)) return false;
            var stamp = Stamp();
            if (text != _loadedText && !ReloadFrom(text)) return false;   // 保存できなかった分を残せず、読み直さなかった（直さない）
            _loadedStamp = stamp;
            return true;
        }

        /// <summary>直す相手が外で変わった・消えたので、やめたことを知らせる。</summary>
        private void Gone()
        {
            _status("その予定は外で変わったか消えていたので、やめました（読み直した予定で、もう一度してください）");
            Rebuild();
        }

        /// <summary>打っている・欄で直している・つかんでいる最中か（この間は読み直さない・組み直さない）。</summary>
        private bool Busy
        {
            get { return _editorOpen || _newBox != null || _dragItem != null || _selectingDays || _sizingRow != null; }
        }

        /// <summary>前の保存が失敗して、直した分がまだファイルに書けていない（閉じる前に CommitEdit がもう一度保存する）。</summary>
        private bool _saveFailed;

        /// <summary>保存する。保存できなければ false（知らせる）。</summary>
        private bool Save()
        {
            if (_loadedText == null)
            {
                _status("予定を読めていないので、保存しません");   // 読めないまま書くと、読めなかった予定が消える
                return false;
            }
            try
            {
                var text = _book.Serialize();
                SafeFile.WriteAllText(_path, text, new UTF8Encoding(false));   // 一時ファイルから置き換える（フォルダが無ければ作る）
                _loadedText = text;
                _loadedStamp = Stamp();
                _saveFailed = false;
                return true;
            }
            catch (Exception ex)
            {
                _status("予定を保存できませんでした（直した分はカレンダーに残っています。閉じずにもう一度試してください）: " + ex.Message);
                _saveFailed = true;
                return false;
            }
        }

        /// <summary>
        /// 前の保存が失敗したままの分を、閉じる前にもう一度保存する（CommitEdit から）。保存できたら true。
        /// 失敗のあとに予定のファイルが外（AI など）で書き換わっていたら、手元の古い一覧で上書きしない（2026-12-08 のレビュー。前は確かめずに書き戻し、外で足した予定が消えた）。
        /// そのときは、保存できていなかった分を手元の別のファイルに残して読み直し（ReloadFrom）、場所を知らせて false（その知らせを見せるため、今回は閉じない。次は閉じられる）。
        /// </summary>
        private bool SaveAgain()
        {
            // ファイルが見えない（消えた・共有が切れた）ときは、読み直さずに保存を試す（空として読み直すと、手元の予定が空になる。書ければ手元の予定で作り直す）
            bool exists;
            try
            {
                exists = File.Exists(_path);
            }
            catch (Exception)
            {
                exists = false;
            }
            string text = null;
            if (!exists || (TryReadQuietly(out text) && text == _loadedText))
            {
                if (Save()) return true;
                CommitNote = "予定を保存できていません（直した分はカレンダーに残っています）。保存できるようになってから閉じてください";
                return false;
            }
            if (text == null)
            {
                CommitNote = "予定のファイルを読めないので、保存できていない分を保存し直せません。少ししてからもう一度閉じてください";
                return false;
            }
            var kept = KeepUnsaved();
            if (kept == null)
            {
                CommitNote = "予定のファイルが外で書き換わっていて、保存できていない分を別の場所にも残せません。このまま閉じると、その分は消えます（もう一度閉じると閉じます）";
                if (!_warnedLosing)
                {
                    _warnedLosing = true;
                    return false;
                }
                // 一度知らせた。閉じられないままにしない（外の書き換えを上書きはしない）
                _warnedLosing = false;
                _saveFailed = false;
                ReloadFrom(text);
                return true;
            }
            _saveFailed = false;   // 残したので、ReloadFrom にもう一度残させない
            ReloadFrom(text);
            CommitNote = "予定のファイルが外で書き換わっていたので、上書きせずに読み直しました。保存できていなかった分は、ここに残しました: " + kept;
            return false;
        }

        /// <summary>CommitEdit が false を返したわけ（欄の直す所ではなく、保存し直せなかったとき）。呼んだ側が、決まった知らせの代わりに出す。無ければ null。</summary>
        public string CommitNote { get; private set; }

        /// <summary>外で書き換わり、保存できていない分を残せもしないことを、一度知らせた（次に閉じるときは、その分を諦めて閉じる。閉じられないままにしない）。</summary>
        private bool _warnedLosing;

        private bool TryReadQuietly(out string text)
        {
            try
            {
                text = File.ReadAllText(_path, Encoding.UTF8);
                return true;
            }
            catch (Exception)
            {
                text = null;
                return false;
            }
        }

        /// <summary>
        /// 保存できなかった今の予定を、同期の外（%LOCALAPPDATA%\Tsuzuri\calendar-unsaved）に書く。書いた場所を返す（書けなければ null）。
        /// 予定のファイルの場所には書かない（そこへの保存が失敗しているため）。
        /// </summary>
        private string KeepUnsaved()
        {
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "calendar-unsaved");
                var path = Path.Combine(folder, Path.GetFileNameWithoutExtension(_path) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + Path.GetExtension(_path));   // 同じ秒にほかの画面も残すことがあるので、重ならない印を足す
                SafeFile.WriteAllText(path, _book.Serialize(), new UTF8Encoding(false));
                return path;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---------------------------------------------------------------
        // 見張る（外で書き換わったら、すぐ出し直す。2026-11-21）
        // ---------------------------------------------------------------

        private void StartWatching()
        {
            _pollTimer.Start();
            if (_watcher != null) return;
            try
            {
                var folder = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
                var watcher = new FileSystemWatcher(folder, Path.GetFileName(_path))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                };
                FileSystemEventHandler changed = (sender, e) => Poke();
                watcher.Changed += changed;
                watcher.Created += changed;
                watcher.Deleted += changed;
                watcher.Renamed += (sender, e) => Poke();
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
            }
            catch (Exception)
            {
                // 見張れない場所（共有フォルダなど）は、2秒ごとに更新日時を見るだけにする
            }
        }

        private void StopWatching()
        {
            _pollTimer.Stop();
            _reloadTimer.Stop();
            _noticeTimer.Stop();
            if (_watcher == null) return;
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }

        /// <summary>見張りの知らせ（見張りのスレッドから）。画面のスレッドで、少し待ってから読む。</summary>
        private void Poke()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                _reloadTimer.Stop();
                _reloadTimer.Start();
            }));
        }

        /// <summary>外で書き換わって読み直したとき。増えた・変わった予定を光らせ、上の段に何件変わったかを出す。</summary>
        private void MarkChanges(List<ScheduleItem> before)
        {
            int removed;
            var added = _book.AddedSince(before, out removed);
            var changed = Math.Min(added.Count, removed);   // 変わった予定は「消えて増えた」に見える。少ない方を「変わった」と数える

            _flash = new HashSet<ScheduleItem>(added);
            _flashStart = DateTime.UtcNow;
            if (added.Count == 0 && removed == 0) return;

            var parts = new List<string>();
            if (added.Count - changed > 0) parts.Add("増えた " + (added.Count - changed));
            if (changed > 0) parts.Add("変わった " + changed);
            if (removed - changed > 0) parts.Add("消えた " + (removed - changed));
            var message = "外で変わりました: " + string.Join("・", parts);

            // 見えていない週で変わった予定があれば、押すとそこへ
            DateTime first, last;
            VisibleRange(out first, out last);
            // 繰り返しの予定は、見えている週に回が無ければ、次の回（無ければ1回目）
            DateTime? outside = null;
            foreach (var item in added)
            {
                if (ScheduleRepeat.Occurrences(item, first, last).Count > 0) continue;
                var next = ScheduleRepeat.Occurrences(item, last.AddDays(1), last.AddDays(800)).Select(occ => (DateTime?)occ.Start).Min() ?? item.Start;
                if (!outside.HasValue || next < outside.Value) outside = next;
            }
            _noticeDate = outside;
            if (outside.HasValue) message += "（" + outside.Value.ToString("M/d", CultureInfo.InvariantCulture) + " へ ›）";

            _notice.Content = message;
            _notice.IsHitTestVisible = outside.HasValue;
            _notice.Visibility = Visibility.Visible;
            _noticeTimer.Stop();
            _noticeTimer.Start();
        }

        // ---------------------------------------------------------------
        // AI に渡す今の状態（2026-11-21。MainWindow.Ai の AiContext）
        // ---------------------------------------------------------------

        /// <summary>予定の保存先。</summary>
        public string FilePath
        {
            get { return _path; }
        }

        /// <summary>選んでいる日の初め（選んでいなければ null）。</summary>
        public DateTime? SelectedFrom
        {
            get { return _dayAnchor.HasValue && _dayEnd.HasValue ? (_dayAnchor.Value < _dayEnd.Value ? _dayAnchor : _dayEnd) : null; }
        }

        /// <summary>選んでいる日の終わり（その日を含む。選んでいなければ null）。</summary>
        public DateTime? SelectedTo
        {
            get { return _dayAnchor.HasValue && _dayEnd.HasValue ? (_dayAnchor.Value < _dayEnd.Value ? _dayEnd : _dayAnchor) : null; }
        }

        /// <summary>選んでいる予定の写し（選んでいなければ null）。</summary>
        public ScheduleItem SelectedItem
        {
            get { return _selected != null ? _selected.Clone() : null; }
        }

        /// <summary>選んでいる回の始まり・終わりの日（繰り返しの予定なら、その回。動かした回は動かした先）。選んでいなければ null。</summary>
        public Tuple<DateTime, DateTime> SelectedDates
        {
            get
            {
                if (_selected == null) return null;
                if (!_selected.IsRepeat || !_selectedOriginal.HasValue) return Tuple.Create(_selected.Start, _selected.End);
                DateTime start;
                if (!_selected.Moves.TryGetValue(_selectedOriginal.Value, out start)) start = _selectedOriginal.Value;
                return Tuple.Create(start, start.AddDays((_selected.End - _selected.Start).TotalDays));
            }
        }

        /// <summary>見えている日の範囲（いちばん上に見えている週の日曜から、いちばん下に見えている週の土曜まで）。並ぶ前は今週。</summary>
        public void VisibleRange(out DateTime first, out DateTime last)
        {
            first = WeekStart(DateTime.Today);
            last = first.AddDays(6);
            var top = 0.0;
            var found = false;
            foreach (var pair in _rows)
            {
                var height = pair.Value.ActualHeight;
                var bottom = top + height;
                if (height > 0 && bottom > _scroll.VerticalOffset + 1 && top < _scroll.VerticalOffset + _scroll.ViewportHeight - 1)
                {
                    if (!found) first = pair.Key;
                    found = true;
                    last = pair.Key.AddDays(6);
                }
                top = bottom;
            }
        }

        /// <summary>
        /// 保存先が外（Claude など）で書き換わっていたら読み直して出し直す。打ちかけ・欄で直している最中・帯をつかんでいる最中は読み直さない
        /// （そのときは、次に直すときに Sync が読み直す）。
        /// </summary>
        /// <returns>読み直した・読み直す要が無かったら true。打っている最中などで待つなら false（見張りが少し後にまた呼ぶ）。</returns>
        public bool ReloadIfChanged()
        {
            // 更新時刻が同じでも中身を読んで比べる（2026-11-29 のレビュー。更新時刻が秒単位の場所では、同じ秒の書き換えを出さなかった）。
            // 呼ばれるのは、見張りの知らせ・2 秒ごとの見回りで時刻が変わったとき・Claude が書いたあと・窓に戻ったときだけ（予定のファイルは小さい）
            if (Busy) return false;

            string text;
            if (!TryRead(out text)) return false;   // 書いている最中など。少しして読み直す
            var stamp = Stamp();
            if (text != _loadedText && !ReloadFrom(text)) return false;   // 保存できなかった分を残せなかった。少ししてまた試す
            _loadedStamp = stamp;
            return true;
        }

        /// <summary>
        /// 外で書き換わった中身で出し直す。選んでいた予定は、同じ形の予定があれば選んだままにし、増えた・変わった予定を光らせる。
        /// 保存できなかった分があり、それを別のファイルに残せなければ、読み直さずに false（直した分を捨てない。見張りがまた試す）。
        /// </summary>
        private bool ReloadFrom(string text)
        {
            var before = _book.Items;
            var firstRead = _loadedText == null;
            var selectedKey = _selected != null ? ScheduleBook.KeyOf(_selected) : null;
            if (_saveFailed)
            {
                // 保存できていなかった分は、捨てずに手元の別のファイルに残す（2026-11-29 のレビュー。前は知らせるだけで、外の書き換えに置き換わり、戻せなかった）
                var kept = KeepUnsaved();
                if (kept == null)
                {
                    // 残せなければ読み直さない（2026-11-29 の2回目のレビュー。前は残せなくても置き換え、直した分が消えた）
                    _status("予定のファイルが外で書き換わりましたが、保存できていない分を残せないので、まだ読み直していません（少ししてまた試します）");
                    return false;
                }
                _status("予定のファイルが外で書き換わったので読み直しました。保存できていなかった分は、ここに残しました: " + kept);
            }
            _saveFailed = false;
            _book.Replace(text);   // 戻す記録は捨てる（外の書き換えを戻してしまわないため）
            _loadedText = text;
            _selected = _book.Find(null, selectedKey);
            if (!firstRead) MarkChanges(before);
            Rebuild();
            return true;
        }
    }
}
