using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace Tsuzuri
{
    // MainWindow の一部: 付箋（2026-12-08。利用者の希望: セッションの切り替えのウィンドウの右、共通ターミナルと同じ場所に、カードの形のメモを置く。
    // 利用者と AI が一緒に使う。「付箋に書いておいて」と言うと一番下に入る。文字だけ。並び替えられる）。
    // 中身は StickyNotes（画面に頼らない）、画面は Views/SessionSwitcherView の右の列の上、Claude は sticky.ps1 → パイプ（sticky-…）で頼む。
    // 保存先は app.json の隣の sticky-notes.json（変わるたびに少し置いて書く。終えるときにも書く）。
    public partial class MainWindow
    {
        /// <summary>付箋（アプリに1つ）。初めて使うときに読む。</summary>
        private static StickyNotes _stickies;

        private static DispatcherTimer _stickySave;
        private static bool _stickyDirty;

        /// <summary>続けて保存に失敗した回数（やり直しの間を伸ばす）と、終えるときに別の場所へ書き出した中身。</summary>
        private static int _stickyFailures;
        private static string _stickyDumped;

        /// <summary>読めなかったファイルがある（上書きしない。利用者が直すまで、付箋は保存しない）。</summary>
        private static bool _stickyBroken;

        /// <summary>セッションの切り替えのウィンドウを作ったときに、下の行に出す知らせ（読めなかった・壊れていた）。</summary>
        private static string _stickyNotice;

        private const string BrokenStickyNotice = "付箋のファイル（sticky-notes.json）を読めなかったので、付箋は使えません（足しても保存されません。ファイルを使っているアプリを閉じるか、ファイルを直して、Tsuzuri を起動し直してください）";

        private static string StickyPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sticky-notes.json"); }
        }

        /// <summary>付箋を読む（初めてのときだけファイルから。画面のスレッドで）。</summary>
        private static StickyNotes Stickies()
        {
            if (_stickies != null) return _stickies;
            var notes = new StickyNotes();
            string json = null;
            try
            {
                // 同期のアプリなどが握っていることがあるので、少し置いて何度か読む
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(StickyPath)) json = File.ReadAllText(StickyPath, Encoding.UTF8);
                        break;
                    }
                    catch (IOException)
                    {
                        if (attempt >= 5) throw;
                        System.Threading.Thread.Sleep(80);
                    }
                }
            }
            catch (Exception ex)
            {
                // 読めないファイルを、空の付箋で上書きしない（中身を失わせない）。この起動の間は、付箋を変えさせない
                _stickyBroken = true;
                NoteUi("付箋のファイルを読めませんでした（上書きしません）: " + ex.GetType().Name + " " + ex.Message);
            }
            if (json != null)
            {
                try
                {
                    notes.Load(json);
                }
                catch (Exception ex)
                {
                    // 形が壊れている: 元を別名で残してから、空で始める（残せなければ、上書きしない）
                    notes = new StickyNotes();
                    var kept = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sticky-notes.broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
                    try
                    {
                        File.Copy(StickyPath, kept, false);
                        _stickyDirty = true;   // 元は残せたので、空を1度書く（次の起動でまた同じ写しを作らない）
                        _stickyNotice = "付箋のファイルの形が壊れていたので、元を " + Path.GetFileName(kept) + " に残して、空で始めました";
                    }
                    catch (Exception)
                    {
                        _stickyBroken = true;
                    }
                    NoteUi("付箋のファイルの形が違います: " + ex.GetType().Name + " " + ex.Message);
                }
            }
            if (_stickyBroken) _stickyNotice = BrokenStickyNotice;
            notes.Changed += source =>
            {
                _stickyDirty = true;
                if (_stickySave == null)
                {
                    _stickySave = new DispatcherTimer(DispatcherPriority.Background, AppDispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
                    _stickySave.Tick += delegate { SaveStickies(); };
                }
                _stickySave.Stop();
                _stickySave.Interval = TimeSpan.FromMilliseconds(600);
                _stickySave.Start();
                // 画面のカードを合わせる（画面で打った分は、画面がもう持っている）
                if (_sessions != null && !ReferenceEquals(source, _sessions)) _sessions.SetStickies(StickyPairs());
            };
            _stickies = notes;
            if (_stickyDirty) SaveStickies();
            return notes;
        }

        private static List<KeyValuePair<int, string>> StickyPairs()
        {
            return Stickies().Items.Select(note => new KeyValuePair<int, string>(note.Id, note.Text)).ToList();
        }

        /// <summary>変わっていれば、今すぐファイルに書く（少し置いたとき・終えるとき）。</summary>
        /// <param name="ending">アプリを終えるとき（書けなければ、別の場所に書き出す）。</param>
        internal static void SaveStickies(bool ending = false)
        {
            if (_stickySave != null) _stickySave.Stop();
            if (!_stickyDirty || _stickies == null) return;
            if (_stickyBroken)
            {
                if (_sessionsWindow != null && !ending) _sessionsWindow.Status(BrokenStickyNotice);
                return;
            }
            var json = _stickies.Serialize();
            if (ending && json == _stickyDumped) return;   // 終えるときに何度か呼ばれる。もう別の場所に書き出した中身なら、くり返さない
            try
            {
                SafeFile.WriteAllText(StickyPath, json);   // false は「同じ中身なので書かなかった」。失敗は例外
                _stickyDirty = false;
                _stickyFailures = 0;
            }
            catch (Exception ex)
            {
                if (ending)
                {
                    _stickyDumped = json;
                    // 終えるとき: もう知らせる先もやり直す間も無いので、手元の別の場所に書き出す（次の起動では読まない。利用者が見つけて戻す）
                    try
                    {
                        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri");
                        Directory.CreateDirectory(folder);
                        File.WriteAllText(Path.Combine(folder, "sticky-notes.unsaved-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json"), json, new UTF8Encoding(false));
                        NoteUi("付箋を保存できなかったので、%LOCALAPPDATA%\\Tsuzuri に書き出しました: " + ex.Message);
                    }
                    catch (Exception)
                    {
                    }
                    return;
                }
                // 少し置いてやり直す（次に変えるまで待たない）。握られたままのときに画面を止め続けないよう、間を伸ばして 3 回まで。あとは、次に変えたとき・終えるときに書く
                _stickyFailures++;
                var again = _stickyFailures <= 3 && _stickySave != null;
                if (_sessionsWindow != null) _sessionsWindow.Status("付箋を保存できませんでした（" + (again ? "少し置いて、もう一度書きます" : "次に付箋を変えたとき・終えるときに、もう一度書きます") + "）: " + ex.Message);
                if (again)
                {
                    _stickySave.Interval = TimeSpan.FromSeconds(_stickyFailures == 1 ? 5 : _stickyFailures == 2 ? 30 : 60);
                    _stickySave.Start();
                }
            }
        }

        /// <summary>セッションの切り替えの画面と付箋をつなぐ（画面を作ったとき）。</summary>
        private static void HookStickies(Views.SessionSwitcherView view)
        {
            var notes = Stickies();
            view.NewSticky = () =>
            {
                if (_stickyBroken)
                {
                    if (_sessionsWindow != null) _sessionsWindow.Status(BrokenStickyNotice);
                    return;
                }
                var note = notes.Add(string.Empty, null);   // 画面にも足させる（source を画面にしない）
                view.FocusSticky(note.Id);
            };
            view.StickyEdited = (id, text) => notes.SetText(id, text, view);
            view.StickyRemoved = id => notes.Remove(id, null);
            view.StickyMoved = (id, index) => notes.Move(id, index, null);
            view.SetStickies(StickyPairs());
            if (_stickyNotice != null)
            {
                var notice = _stickyNotice;
                _stickyNotice = null;
                AppDispatcher.BeginInvoke(new Action(delegate { if (_sessionsWindow != null) _sessionsWindow.Status(notice); }), DispatcherPriority.ApplicationIdle);
            }
        }

        /// <summary>
        /// Claude の頼み（sticky.ps1。パイプのスレッドから）。頼みの形は StickyNotes.Serve。返すのは1行で、「ok→答えの Base64」か「error→わけの Base64」（答えが複数行のことがあるため）。
        /// 足したときは、セッションの切り替えのウィンドウを作っていなくても中身には入る（出したときに並ぶ）。
        /// </summary>
        private static string ServeSticky(string request)
        {
            var answer = new KeyValuePair<bool, string>(false, "画面が応えなかった。足せた・変えられたかどうか分からないので、-List で確かめてから頼み直す。");
            var gaveUp = new[] { false };   // 待つのを諦めたあとで、遅れて変えない（共通ターミナルの受け口と同じ）
            try
            {
                AppDispatcher.Invoke(new Action(delegate
                {
                    if (gaveUp[0]) return;
                    var notes = Stickies();
                    if (_stickyBroken) answer = new KeyValuePair<bool, string>(false, "付箋のファイルを読めなかったので、今は付箋を使えない（足す・変えることも、読むこともできない）。利用者に、Tsuzuri を起動し直すよう伝える。");
                    else answer = notes.Serve(request.Split('\t'), null);
                }), TimeSpan.FromSeconds(10));
            }
            catch (Exception)
            {
            }
            gaveUp[0] = true;
            return (answer.Key ? "ok" : "error") + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(answer.Value ?? string.Empty));
        }

        /// <summary>今の状態に足す、付箋の段（画面のスレッドで）。1枚も無ければ何も足さない。</summary>
        private static void AppendStickyContext(StringBuilder text)
        {
            var notes = Stickies();
            if (_stickyBroken) return;
            notes.AppendContext(text);
        }
    }
}
