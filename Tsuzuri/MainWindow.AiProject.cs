using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Tsuzuri.Views;
using Tsuzuri.Markdown;

namespace Tsuzuri
{
    // MainWindow の一部: AI の会話ごとの「プロジェクトフォルダ」（2026-11-22。SPEC 19章。利用者の考え）。
    //
    // この会話で扱うプロジェクトのフォルダ（2026-11-24 に「フォルダ」から改名。開いている文書のフォルダ・会話を始めたフォルダと取り違えないため）。開いている文書とは別の所でソフトを作るときに入れる。
    // 入れるのは、セッションの切り替えのウィンドウの、その会話の端末の下の段の「フォルダを選ぶ」（MainWindow.SessionBar.cs）。ランチャーのファイラーの「このフォルダをプロジェクトフォルダにする」は 2026-12-16 にやめた。会話ごとに持ち、次の起動でも戻す（AiTabState）。
    // 2026-12-10 から、入れると、その会話を閉じて、そのフォルダで Claude Code の新しい会話を起動し直す（RestartInProject。前は打つ欄で、今の状態に書くだけだった）。
    // 話しかけるたびに今の状態に1行で書く（入っていなくても「指定なし」と毎回。1行だけなので軽く、会話が長くなって前の話を縮めても忘れない）。
    // 前は AI の欄の下端にあり、同じ所に会話ごとの「カーソルの固定」もあった（2026-12-08 の組み替えの 3 で AI の欄ごとやめた。固定もやめた。利用者の判断）。
    public partial class MainWindow
    {
        private static bool DirectoryExists(string path)
        {
            try
            {
                return Directory.Exists(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 会話を閉じて、プロジェクトフォルダで新しい会話を起動し直す（2026-12-10。利用者の判断: 打つ欄をやめ、フォルダを選ぶと、そのフォルダで Claude Code を起動し直す。
        /// プロジェクトの CLAUDE.md・.claude の設定が読まれ、Claude が尋ねずに触れる範囲がそのフォルダになる）。folder が null なら、指定をやめて決まったフォルダ（AppSessionFolder）で起動し直す。
        /// 起動する前に尋ねる（利用者の指示）。今の会話の続きには戻らない（claude の会話はフォルダごとに残るので、別のフォルダからは続きを開けない）。名前（#1…）は引き継ぐ。
        /// </summary>
        private static async void RestartInProject(AiTab tab, string folder, Window owner, Action<string> status)
        {
            if (tab == null || tab.Closing || FindAiTab(tab.Id) != tab) return;
            if (folder != null)
            {
                folder = folder.TrimEnd('\\');
                if (folder.EndsWith(":")) folder += "\\";
                if (!DirectoryExists(folder))
                {
                    status("フォルダが見つかりません: " + folder);
                    return;
                }
                if (AiGuard.IsGuarded(folder))
                {
                    status("AI に渡さない場所なので、プロジェクトフォルダにできません");
                    return;
                }
            }
            var target = folder ?? AppSessionFolder();
            tab.Closing = true;
            try
            {
                string[] lines = null;
                if (tab.View != null && tab.View.IsRunning)
                {
                    try
                    {
                        var task = ReadSessionScreen(tab.Id, 14);
                        if (await Task.WhenAny(task, Task.Delay(1500)) == task) lines = task.Result;
                    }
                    catch (Exception)
                    {
                    }
                }
                var state = SessionSwitcherView.StateOf(lines);
                var busy = state == "考え中" || state == "許可待ち" ? "会話 " + tab.Name + " は作業中です（" + state + "）。起動し直すと止まります。" + Environment.NewLine : string.Empty;
                var message = busy + "会話 " + tab.Name + " を閉じて、" + (folder != null ? "「" + folder + "」" : "Tsuzuri の決まったフォルダ（プロジェクトフォルダの指定なし）") + "で新しい会話を起動し直します。" + Environment.NewLine
                              + "今の会話の続きには戻れません（引き継ぎが要れば、先に「要約保存」で要約を残してください）。" + Environment.NewLine
                              + (folder != null ? "そのフォルダの CLAUDE.md・.claude の設定も読まれ、Claude が尋ねずに触れるのはそのフォルダの中になります。" + Environment.NewLine : string.Empty)
                              + "起動し直しますか？";
                var answer = Tsuzuri.Views.Dialog.Show(owner, message, "プロジェクトフォルダで起動し直す", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                if (answer != MessageBoxResult.OK) return;
                if (FindAiTab(tab.Id) != tab) return;   // 尋ねている間に閉じた・終えた

                var host = AppAi;   // 受け持ちはアプリに 1 つ
                var at = host.Tabs.IndexOf(tab);
                var name = tab.Name;
                DisposeAiTab(tab);
                var fresh = NewAiTab(host, string.Empty, null, () => target);
                fresh.Name = name;
                fresh.Notes = tab.Notes;   // 同じターミナルの起動し直しなので、付箋はそのまま（2026-12-12）
                // 新しい会話なので、前の会話の Claude の要約は引き継ぎの要約に名前を替える（2026-12-12 の他スレッドのレビュー: 新しい会話が前の要約を書き換えうる）。
                // 付箋だけで戻したターミナルと同じ扱い（替えられなければ、今の状態を書くたびにやり直す）
                string stamp = null;
                fresh.NotesCarried = NotesHost.NotesFolderHasAny(fresh.Notes);   // 付箋が無ければ、今の状態に何も足さない
                fresh.NotesCarriedWhy = "利用者がプロジェクトフォルダで起動し直したので";
                fresh.NotesCarriedRetired = NotesHost.RetireClaudeSummary(fresh.Notes, ref stamp);
                fresh.NotesCarriedStamp = stamp;
                fresh.Project = folder;
                fresh.Folder = folder;
                fresh.LaunchFolder = target;   // 今の状態の「作業フォルダ」の行に、起動したフォルダを出す（claude の知らせが来る前から）
                host.Tabs.Insert(Math.Max(0, Math.Min(at, host.Tabs.Count)), fresh);
                PaintTabCounts();
                host.Store();
                var sessions = EnsureSessions();
                sessions.Adopt(fresh.Id, fresh.View);
                sessions.OpenSession(fresh.Id);
                status("会話 " + name + " を" + (folder != null ? "「" + folder + "」" : "決まったフォルダ") + "で起動し直しました");
            }
            finally
            {
                tab.Closing = false;
            }
        }

        /// <summary>この会話のプロジェクトフォルダの行（入っていなくても毎回）。会話が分からなければ書かない。</summary>
        private static void AppendAiProject(StringBuilder text, AiTab tab)
        {
            if (tab == null) return;
            if (string.IsNullOrEmpty(tab.Project))
            {
                // 無いときも書く（2026-11-22。消したあと、前のフォルダで作業を続けないように）
                text.Append("プロジェクトフォルダ: 指定なし（前の頼みで指定があっても、今は外されている）。\n");
                return;
            }

            if (AiGuard.IsGuarded(tab.Project))
            {
                text.Append("プロジェクトフォルダ: 利用者が指定したが、AI に渡さない場所なので伝えない。その場所を推し量ったり探したりしない。")
                    .Append("「このフォルダ」「プロジェクト」を頼まれたら、尋ねず、渡されていないので扱えないと利用者に伝える。\n");
                return;
            }
            // 割り当てたドライブで起動した会話には、ドライブのパスで書く（2026-12-15。その会話の Claude Code が知っているのはドライブのパス。作業フォルダの行と同じ字にそろえる。
            // ドライブが何かは、作業フォルダの次の「ドライブ」の行に書く。MainWindow.Ai.cs の AppendAiDrive）
            text.Append("プロジェクトフォルダ（利用者がこの会話のために指定した）: ").Append(NetDrive.ToDriveFor(tab.Id, tab.Project));
            if (!DirectoryExists(tab.Project)) text.Append("（今は見つからない）");

            text.Append("。文書のフォルダ（下の「ファイル」の行の文書があるフォルダ。あれば）とは別。ソースを読む・書く・コマンドを動かすのは、断りが無ければこのフォルダで。")
                .Append("話題の文書（メモ・手順など）を読み書きするのは、今までどおり「ファイル」の行の文書。\n");
        }
    }
}
