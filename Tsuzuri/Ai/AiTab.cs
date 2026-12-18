using System;
using Tsuzuri.Views;

namespace Tsuzuri
{
    /// <summary>
    /// AI の会話1つ（2026-10-26。2026-12-08 の組み替えの 3 から、セッションの切り替えのウィンドウのカードだけ。前はエディタの AI の欄のタブでもあった）。
    /// 会話ごとに別の PowerShell（と Claude Code）が動く。出していない会話も動き続ける。今の状態を渡す仕組み（フック・パイプ）は、どの会話の claude にも同じに効く。
    /// 受け持ちはアプリの本体（MainWindow.AppAi。アプリに 1 つ）。2026-12-18 に MainWindow の中の型から出した（MainWindow の外に切り出した機能からも使えるように）。作業フォルダは決まった1か所（AppSessionFolder）。
    /// </summary>
    internal sealed class AiTab
    {
        public TerminalView View;

        /// <summary>最後に渡した状態の一言（セッションの切り替えの会話の下の段に出す。2026-12-07）。</summary>
        public string Summary;

        /// <summary>この会話の前の頼みを受けた時刻（UTC。今の状態の「最後に触ったウィンドウ」の行に、そのあとで触ったかを書く。まだ無ければ MinValue。2026-12-15）。</summary>
        public DateTime PromptedAt = DateTime.MinValue;

        /// <summary>タブを見分ける番号。中の PowerShell に環境変数で渡し、claude のフックがどのタブの会話かを知らせてくる（2026-10-27）。</summary>
        public readonly string Id = Guid.NewGuid().ToString("N");

        /// <summary>中で動いている claude の会話の番号と、そのフォルダ。claude を起動していなければ null（次の起動で戻さない）。</summary>
        public string SessionId;
        public string Folder;

        /// <summary>この起動で実際に claude を起動したフォルダ（今の状態の「作業フォルダ」に書く。覚えている Folder が使えず、決まったフォルダで起動したときに違う）。分からなければ null。</summary>
        public string LaunchFolder;

        /// <summary>中で動いている claude の会話（SessionId）は、フォルダの共有を割り当てたドライブで起動した（2026-12-15。NetDrive。次の起動でも同じにする）。</summary>
        public bool Drive;

        /// <summary>今の端末は、割り当てたドライブで起動した（起動するたびに決まる。会話が始まったら Drive に写す）。</summary>
        public bool DriveNow;

        /// <summary>
        /// claude のセッションの名前（#1・#2…。2026-11-01）。claude --name で付け、カードの見出しに出す。
        /// ほかの会話に「#2 にこの会話の要約を渡して」のように頼むときの宛先になる（Claude Code のセッション間のメッセージ）。
        /// # を付けるのは、話の中の数（「2 つ」「2 章」）と取り違えないため。
        /// アプリの中で重ねない。
        /// </summary>
        public string Name;

        /// <summary>この会話のプロジェクトフォルダ（2026-11-22。MainWindow.AiProject.cs）。無ければ null。</summary>
        public string Project;

        /// <summary>この会話の題（カードの見出しに「#1  題」と出す。2026-11-22。MainWindow.AiTopic.cs）。無ければ null。</summary>
        public string Topic;

        /// <summary>このターミナルの付箋のフォルダの印（exe の隣の notes\印。2026-12-12。MainWindow.Notes.cs）。#1 の名前は使い直されるので、名前とは別に持つ。</summary>
        public string Notes = NoteRules.NewKey();

        /// <summary>Claude の要約を書いた・直したときの会話の記録の大きさと、そのときの会話（今の状態の「直してから増えた」。この起動の中だけ）。</summary>
        public long SummaryMark;
        public string SummaryMarkSession;

        /// <summary>利用者がカードで Claude の要約を消した（この起動の中だけ。今の状態に「頼まれずに作り直さない」と出す）。</summary>
        public string ClaudeSummaryRemoved;   // 消したときの会話の番号（/clear のあとの新しい会話は縛らない）

        /// <summary>前の会話を戻せず、付箋だけで新しい会話として戻したターミナル（この起動の中だけ。今の状態に出す）と、前の Claude の要約の名前を替えられたか。</summary>
        public bool NotesCarried;
        public string NotesCarriedWhy;   // 新しい会話で始めたわけ（今の状態の文。「前の会話を戻せなかった…」「プロジェクトフォルダで起動し直した」）
        public bool NotesCarriedRetired;
        public string NotesCarriedStamp;   // 名前を替えられなかった前の要約の大きさと時刻（やり直しで同じときだけ替える）

        /// <summary>題を作るのを頼んだ（この起動の中で、作るのは1回だけ）。</summary>
        public bool TopicRequested;

        /// <summary>「この会話を閉じる」で、閉じてよいか確かめている最中（もう一度押しても重ねない）。</summary>
        public bool Closing;
    }
}
