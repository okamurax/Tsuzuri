using System;
using System.IO;
using System.Text;
using System.Windows;
using Tsuzuri.Markdown;

namespace Tsuzuri
{
    // MainWindow の一部: AI の会話ごとの「プロジェクトフォルダ」（2026-11-22。SPEC 19章。利用者の考え）。
    //
    // この会話で扱うプロジェクトのフォルダ（2026-11-24 に「フォルダ」から改名。開いている文書のフォルダ・会話を始めたフォルダと取り違えないため）。開いている文書とは別の所でソフトを作るときに入れる。
    // 入れるのは、セッションの切り替えのウィンドウの、その会話の端末の下の段（MainWindow.SessionBar.cs）か、ランチャーのファイラーの「このフォルダをプロジェクトフォルダにする」。会話ごとに持ち、次の起動でも戻す（AiTabState）。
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

        /// <summary>落としたものがフォルダ1つなら、そのパス。ほかは null。</summary>
        private static string DroppedFolder(IDataObject data)
        {
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return null;
            var paths = data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length != 1) return null;
            return DirectoryExists(paths[0]) ? paths[0] : null;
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
            text.Append("プロジェクトフォルダ（利用者がこの会話のために指定した）: ").Append(tab.Project);
            if (!DirectoryExists(tab.Project)) text.Append("（今は見つからない）");
            text.Append("。文書のフォルダ（下の「ファイル」の行の文書があるフォルダ。あれば）・作業フォルダとは別。ソースを読む・書く・コマンドを動かすのは、断りが無ければこのフォルダで。")
                .Append("話題の文書（メモ・手順など）を読み書きするのは、今までどおり「ファイル」の行の文書。\n");
        }
    }
}
