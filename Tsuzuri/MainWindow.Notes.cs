using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 共通ノート（2026-12-09。利用者の考え: AI に「書いておいて」と頼むとき、ファイルを指定せず・元のファイルを壊す心配なく書かせたい。
    // 1 つの大きなファイルに複数の AI が書くとぶつかるので、メモ 1 件 = ファイル 1 つに分ける。その前の「付箋」（文字だけのカード。2026-12-08〜09）はやめた）。
    // 中身は SharedNotes（画面に頼らない）、一覧のウィンドウは Views/NotesView（つまみの「共通ノート」）、Claude は note.ps1 → パイプ（note-…）で頼む。
    // メモはふつうの Tsuzuri の文書（.md）で、書く・直すのはエディタ。ここは、足す・並べる・開く・消すだけ。
    public partial class MainWindow
    {
        /// <summary>共通ノートのウィンドウ（アプリに1つ。つまみで出す）と、その中身。</summary>
        private static AppWindow _notesWindow;
        private static NotesView _notesView;

        /// <summary>フォルダの見張り（外で足された・消えた・書き換わったら、一覧を読み直す）と、読み直しを少し置くタイマー。</summary>
        private static FileSystemWatcher _notesWatcher;
        private static DispatcherTimer _notesRefresh;

        /// <summary>共通ノートのフォルダ。app.json の notesFolder（%USERPROFILE% などの環境変数を使える）。空なら app.json の隣の notes。</summary>
        internal static string NotesFolder
        {
            get
            {
                var path = AppCore.Settings.NotesFolder;
                var beside = Path.GetDirectoryName(AppSettings.StorePath) ?? ".";
                if (string.IsNullOrWhiteSpace(path)) return Path.Combine(beside, "notes");
                // 相対の場所は、app.json の場所から（Tsuzuri の作業フォルダや、Claude の作業フォルダからにしない）
                try
                {
                    return Path.GetFullPath(Path.Combine(beside, Environment.ExpandEnvironmentVariables(path.Trim())));
                }
                catch (Exception)
                {
                    return Path.Combine(beside, "notes");
                }
            }
        }

        private static bool NotesShown
        {
            get { return _notesWindow != null && _notesWindow.IsShown && _notesWindow.WindowState != WindowState.Minimized; }
        }

        private static void ShowNotes(bool activate)
        {
            if (_notesWindow == null)
            {
                _notesView = new NotesView();
                // 最後に触ったものには数えない（AI に頼む相手を決める材料ではない。メモの一覧は、今の状態の「共通ノート」の段でいつも渡している）
                _notesWindow = AppCore.CreateAppWindow("共通ノート — Tsuzuri", _notesView, "notes", false);
                HookNotes(_notesView);
                _notesWindow.Activated += delegate { RefreshNotes(); };
                _notesWindow.ShownChanged += delegate { if (_notesWindow.IsShown) RefreshNotes(); };
            }
            AppCore.ShowAppWindow(_notesWindow, activate);
            WatchNotesFolder();
            RefreshNotes();
        }

        private static void NotesStatus(string message)
        {
            if (_notesWindow != null && _notesWindow.IsShown) _notesWindow.Status(message);
            else EditorStatus(message);
        }

        /// <summary>読み直しの通し番号（遅れて届いた古い読みで、新しい一覧を戻さない）。</summary>
        private static int _notesRead;

        /// <summary>
        /// 一覧を読み直す（ウィンドウを作ってあるときだけ。画面のスレッドで呼ぶ）。ファイルを読むのは裏のスレッド
        /// （メモが多い・フォルダが共有の上にあるときに、ウィンドウを前に出すたびに画面を止めない）。
        /// </summary>
        private static void RefreshNotes()
        {
            if (_notesView == null) return;
            WatchNotesFolder();
            var folder = NotesFolder;
            var turn = ++_notesRead;
            System.Threading.Tasks.Task.Run(() =>
            {
                List<SharedNote> notes = null;
                string problem = null;
                try
                {
                    notes = SharedNotes.List(folder);
                }
                catch (Exception ex)
                {
                    problem = ex.Message;
                }
                AppDispatcher.BeginInvoke(new Action(delegate
                {
                    if (turn != _notesRead || _notesView == null) return;
                    if (notes != null) _notesView.SetNotes(notes);
                    else NotesStatus("共通ノートのフォルダを読めませんでした: " + problem);
                }), DispatcherPriority.Background);
            });
        }

        /// <summary>少し置いてから一覧を読み直す（どのスレッドからでも。続けて届く知らせをまとめる）。</summary>
        private static void RefreshNotesSoon()
        {
            AppDispatcher.BeginInvoke(new Action(delegate
            {
                if (_notesView == null) return;
                if (_notesRefresh == null)
                {
                    _notesRefresh = new DispatcherTimer(DispatcherPriority.Background, AppDispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
                    _notesRefresh.Tick += delegate
                    {
                        _notesRefresh.Stop();
                        if (_notesWindow != null && _notesWindow.IsShown) RefreshNotes();
                    };
                }
                _notesRefresh.Stop();
                _notesRefresh.Start();
            }), DispatcherPriority.Background);
        }

        /// <summary>フォルダを見張る（フォルダがまだ無ければ見張らない。足したとき・ウィンドウを出したときに、もう一度試す）。</summary>
        private static void WatchNotesFolder()
        {
            if (_notesWatcher != null || _notesView == null) return;
            try
            {
                var folder = NotesFolder;
                if (!Directory.Exists(folder)) return;
                var watcher = new FileSystemWatcher(folder, "*.md") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
                watcher.Created += delegate { RefreshNotesSoon(); };
                watcher.Deleted += delegate { RefreshNotesSoon(); };
                watcher.Renamed += delegate { RefreshNotesSoon(); };
                watcher.Changed += delegate { RefreshNotesSoon(); };
                // 見張りが止まった（フォルダが消えた・共有が切れた）: 捨てて、次に読み直すときに張り直す
                watcher.Error += delegate
                {
                    AppDispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!ReferenceEquals(_notesWatcher, watcher)) return;
                        _notesWatcher = null;
                        try
                        {
                            watcher.Dispose();
                        }
                        catch (Exception)
                        {
                        }
                    }), DispatcherPriority.Background);
                };
                watcher.EnableRaisingEvents = true;
                _notesWatcher = watcher;
            }
            catch (Exception)
            {
                // 見張れない場所でも、ウィンドウを前に出したときには読み直す
            }
        }

        /// <summary>共通ノートのウィンドウの中身をつなぐ（ウィンドウを作ったとき）。</summary>
        private static void HookNotes(NotesView view)
        {
            view.NewNote = title =>
            {
                SharedNote note;
                try
                {
                    note = SharedNotes.Add(NotesFolder, title, string.Empty, DateTime.Now);
                }
                catch (Exception ex)
                {
                    NotesStatus("メモを作れませんでした: " + ex.Message);
                    return false;
                }
                WatchNotesFolder();
                RefreshNotes();
                WithEditor(front => front.OpenFromLauncher(note.Path), _notesWindow);
                return true;
            };
            view.Open = path =>
            {
                if (!File.Exists(path))
                {
                    NotesStatus("そのメモは、もうありません: " + Path.GetFileName(path));
                    RefreshNotes();
                    return;
                }
                WithEditor(front => front.OpenFromLauncher(path), _notesWindow);
            };
            view.Remove = path =>
            {
                var name = Path.GetFileName(path);
                var permanent = FilerView.IsNetworkPath(path);
                if (permanent)
                {
                    // ごみ箱に入らない場所: 完全に消えるので、確かめる
                    var answer = Dialog.Show(_notesWindow, "「" + name + "」を削除しますか？" + Environment.NewLine + Environment.NewLine + "ネットワーク上の場所のため、ごみ箱に入らず完全に消えます。元に戻せません。",
                        "削除", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes) return;
                }
                var problem = RemoveNote(path, true);
                NotesStatus(problem ?? (permanent ? "メモを削除しました: " : "メモをごみ箱へ送りました: ") + name);
                RefreshNotes();
            };
            view.OpenFolder = () =>
            {
                try
                {
                    var folder = NotesFolder;
                    Directory.CreateDirectory(folder);
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    NotesStatus("フォルダを開けませんでした: " + ex.Message);
                }
            };
        }

        /// <summary>
        /// メモ（と、その添付のフォルダ .ファイル名/）を消す（画面のスレッドで）。ごみ箱へ送る。エディタ・図エディタで開いているものは消さない。
        /// できれば null、できなければわけ。forUser なら利用者に見せる文（下の行の知らせ）、そうでなければ Claude への答え
        /// （何も消していないのか・メモだけ消えたのかを、文で言う）。
        /// </summary>
        private static string RemoveNote(string path, bool forUser)
        {
            var recycle = Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
            var ui = Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs;
            try
            {
                if (!File.Exists(path)) return forUser ? "そのメモは、もうありません。" : "そのメモは、もう無い。何も消していない。";
                if (IsInUse(path))
                    return forUser ? "エディタで開いているため、削除できません。閉じてからにしてください。"
                        : "そのメモはエディタで開いているので、消せない（利用者に、エディタでそのメモを閉じてもらってから）。何も消していない。";
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, ui, recycle);
            }
            catch (OperationCanceledException)
            {
                return forUser ? "削除をやめました。" : "消すのをやめた。何も消していない。";
            }
            catch (Exception ex)
            {
                return forUser ? "削除できませんでした: " + ex.Message : "消せなかった（" + ex.Message + "）。何も消していない。";
            }
            // メモは消えた。添付のフォルダが残ったら、そう言う（「何も消していない」とは言わない）
            var attached = Attachments.FolderOf(path);
            try
            {
                if (attached != null && Directory.Exists(attached)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(attached, ui, recycle);
                return null;
            }
            catch (Exception ex)
            {
                return forUser ? "メモは削除しましたが、添付のフォルダ（" + Path.GetFileName(attached) + "）は削除できませんでした: " + ex.Message
                    : "メモ「" + Path.GetFileName(path) + "」は消したが、その添付のフォルダ（" + Path.GetFileName(attached) + "）は消せずに残った（" + ex.Message + "）。";
            }
        }

        /// <summary>
        /// Claude の頼み（note.ps1。パイプのスレッドから）。頼みの形は SharedNotes.Serve。返すのは1行で、「ok→答えの Base64」か「error→わけの Base64」。
        /// 足す・一覧はファイルの読み書きだけなので、画面のスレッドを待たない。消すときだけ、開いているかを画面のスレッドで見る。
        /// </summary>
        private static string ServeNote(string request)
        {
            var folder = NotesFolder;
            var answer = SharedNotes.Serve(request.Split('\t'), folder, DateTime.Now, path =>
            {
                // ごみ箱に入らない場所のメモは、Claude からは消さない（戻せないため。利用者がウィンドウの × で消す）
                if (FilerView.IsNetworkPath(path)) return "共通ノートのフォルダがネットワーク上の場所で、消すとごみ箱に入らず戻せないので、Claude からは消せない（利用者に、共通ノートのウィンドウでそのカードの × を押してもらう）。何も消していない。";
                var problem = "画面が応えなかった。消せたかどうか分からないので、-List で確かめる。";
                var gaveUp = new[] { false };
                try
                {
                    AppDispatcher.Invoke(new Action(delegate
                    {
                        if (gaveUp[0]) return;
                        problem = RemoveNote(path, false);
                    }), TimeSpan.FromSeconds(10));
                }
                catch (Exception)
                {
                }
                gaveUp[0] = true;
                return problem;
            });
            if (answer.Key)
            {
                AppDispatcher.BeginInvoke(new Action(WatchNotesFolder), DispatcherPriority.Background);
                RefreshNotesSoon();
            }
            return (answer.Key ? "ok" : "error") + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(answer.Value ?? string.Empty));
        }

        /// <summary>今の状態に足す、共通ノートの段。1 件も無ければ何も足さない。</summary>
        private static void AppendNotesContext(StringBuilder text)
        {
            SharedNotes.AppendContext(text, NotesFolder);
        }
    }
}
