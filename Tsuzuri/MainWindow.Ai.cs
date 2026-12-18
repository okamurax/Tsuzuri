using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: AI（Claude Code）と並べて使う（SPEC 19章。2026-10-24）。
    //
    // 会話はセッションの切り替えのウィンドウの左の列のカードに並ぶ（2026-12-08 の組み替えの 3 から。前はエディタの本文の右の AI の欄。2026-12-14 までは 3D のカードを回していた）。
    // 会話の中は端末（Views/TerminalView。WebView2 の中の xterm.js と ConPTY）で、Claude Code の画面がそのまま動く。
    // 見張り続けることはせず、次のきっかけだけで動く。
    // ・話しかけたとき: Claude Code のフックが名前付きパイプで頼んでくる。保存して今の状態を書き出し、フックがそれを Claude に渡す
    // ・Claude がファイルを書き換えた直後: フックがパイプで知らせてくる。外で変わった文書を読み直す
    // ・エディタに戻ったとき（ほかのアプリから）: 念のため、外で変わった文書を読み直す（AI 以外の書き換えも拾う）
    // 保存と状態の書き出しは、話しかけたときに頼まれてやる（前に出ているエディタの文書。MainWindow.Editor()）。
    public partial class MainWindow
    {
        /// <summary>
        /// AI の会話1つ（2026-10-26。2026-12-08 の組み替えの 3 から、セッションの切り替えのウィンドウのカードだけ。前はエディタの AI の欄のタブでもあった）。
        /// 会話ごとに別の PowerShell（と Claude Code）が動く。出していない会話も動き続ける。今の状態を渡す仕組み（フック・パイプ）は、どの会話の claude にも同じに効く。
        /// 受け持ちはアプリの本体（AppAi）。作業フォルダは決まった1か所（AppSessionFolder）。
        /// </summary>
        private sealed class AiTab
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

            /// <summary>この会話の受け持ち（アプリの本体の AppAi。2026-12-08）。</summary>
            public AiHost Host;
        }

        /// <summary>アプリの本体の会話の受け持ち（セッションの切り替えの会話。アプリに1つ。初めて使うときに作る）。</summary>
        private static AiHost _appAi;

        private static AiHost AppAi
        {
            get { return _appAi ?? (_appAi = new AiHost(Process.GetCurrentProcess().Id + "-app")); }
        }

        /// <summary>アプリの中の全部の会話（セッションの切り替えの会話）。</summary>
        private static IEnumerable<AiTab> AllAiTabs
        {
            get
            {
                return _appAi != null ? (IEnumerable<AiTab>)_appAi.Tabs : new AiTab[0];
            }
        }

        /// <summary>
        /// Claude Code に最初に渡す指示。ファイルの形式は Claude には分からないので、ここで教える。
        /// </summary>
        private static readonly string AiInstructions =
AiInstructionText.Load("instructions.md");

        /// <summary>
        /// 決まりのファイル（2026-12-07。利用者の判断: 指示が長いので、アプリごとの決まりは別のファイルにして、要るときだけ Claude に読ませる）。
        /// 名前（AiFiles.Folder に書くファイル名）と中身。中身の {…} は AiInstructions と同じに埋める。基本の指示の「決まりのファイル」に並べる。
        /// </summary>
        private static readonly KeyValuePair<string, string>[] AiRules =
        {
            new KeyValuePair<string, string>("rules-document.md", AiInstructionText.Load("rules-document.md")),
            new KeyValuePair<string, string>("rules-screen.md", AiInstructionText.Load("rules-screen.md")),
            new KeyValuePair<string, string>("rules-folders.md", AiInstructionText.Load("rules-folders.md")),
            new KeyValuePair<string, string>("rules-notes.md", AiInstructionText.Load("rules-notes.md")),
            new KeyValuePair<string, string>("rules-figure.md", AiInstructionText.Load("rules-figure.md")),
            new KeyValuePair<string, string>("rules-mail.md", AiInstructionText.Load("rules-mail.head.md") + AiInstructionText.Load("rules-mail.screen.md") + Tsuzuri.Mail.MailInstructions.Text),
            new KeyValuePair<string, string>("rules-outlook.md", AiInstructionText.Load("rules-outlook.head.md") + Tsuzuri.Office.OutlookInstructions.ForTsuzuri()),
            new KeyValuePair<string, string>("rules-excel.md", AiInstructionText.Load("rules-excel.head.md") + Tsuzuri.Office.ExcelInstructions.ForTsuzuri()),
            new KeyValuePair<string, string>("rules-calendar.md", AiInstructionText.Load("rules-calendar.md")),
            new KeyValuePair<string, string>("rules-drawing.md", AiInstructionText.Load("rules-drawing.md")),
            new KeyValuePair<string, string>("rules-terminal.md", AiInstructionText.Load("rules-terminal.md")),
            new KeyValuePair<string, string>("rules-watch.md", AiInstructionText.Load("rules-watch.md")),
            new KeyValuePair<string, string>("rules-browser.md", AiInstructionText.Load("rules-browser.md")),
            new KeyValuePair<string, string>("rules-mesh.md", AiInstructionText.Load("rules-mesh.md")),
            new KeyValuePair<string, string>("rules-net.md", AiInstructionText.Load("rules-net.md")),
            new KeyValuePair<string, string>("rules-mattermost.md", AiInstructionText.Load("rules-mattermost.md")),
            new KeyValuePair<string, string>("rules-pdf.md", AiInstructionText.Load("rules-pdf.md")),
            new KeyValuePair<string, string>("rules-ssh.md", AiInstructionText.Load("rules-ssh.md")),
        };


        /// <summary>図の書き方（2026-11-01。SPEC 19章）。exe の隣に置き、図を頼まれたときだけ Claude に読ませる（毎回は渡さない）。</summary>
        private static readonly string AiDrawingFormat = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ai", "drawing-format.md");

        /// <summary>AI の会話から SSH でつなぐときの鍵・設定を置くフォルダ（2026-11-04。SPEC 19章）。exe の隣の ssh。</summary>
        private static readonly string AiSshFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ssh");

        /// <summary>
        /// ssh フォルダを写す先（2026-11-04）。exe が Mac の共有フォルダ（\\Mac\...）にあると、そこのファイルには Windows の権限を付けられず
        /// （icacls は成功と言うが「All users have full control」のまま）、Windows の ssh が鍵を使ってくれない。
        /// 会話を始めるたびにここへ写し、フォルダとファイルを本人だけが触れる権限にする。known_hosts はここで育てる（元から写さない・消さない）。
        /// </summary>
        private static readonly string AiSshLocal = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "ssh");

        /// <summary>Windows の ssh（Git の ssh は .cmd の askpass を動かせず、鍵の権限の見方も違うので、こちらを使わせる）。</summary>
        private static readonly string AiSshExe = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");

        /// <summary>
        /// パスワードでつなぐ接続先のとき、ssh にパスワードを返す askpass（2026-11-04。SPEC 19章）。
        /// Claude のコマンドは画面で答えられないので、ssh が代わりにこれを動かす。中身は隣の ssh-askpass.ps1 で、
        /// 環境変数 TSUZURI_SSH_HOST の名称の行を config.txt（写した先）から探し、その passwd を返す（2026-11-08。前は Claude が
        /// パスワードの値を環境変数 TSUZURI_SSH_PASS に入れて渡していたので、値がコマンドとして欄の画面と会話の記録に残った）。
        /// </summary>
        private const string AiSshAskpass =
            "@powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"%~dp0ssh-askpass.ps1\"\r\n";

        /// <summary>exe の隣の Ai から AI のフォルダへ写す台本（2026-11-08。SPEC 19章）。askpass と、ネットワーク機器への入り方（ssh-session.ps1）。</summary>
        private static readonly string[] AiScripts = { "ssh-askpass.ps1", "ssh-session.ps1", "terminal.ps1", "watch.ps1", "browser.ps1", "mesh.ps1", "net.ps1", "excel.ps1", "outlook.ps1", "mail.ps1", "mattermost.ps1", "pdf.ps1" };

        // ランチャー・ファイラーのスクリプト（.bat・.cmd・.ps1）をこの欄のタブで動かすのは、やめた（2026-10-30。2026-10-27 に入れたが、
        // 使ってみてほぼ意味がなかった）。前のとおり別の窓で動かす（MainWindow.Links.cs の Launch）。

        /// <summary>
        /// セッションの切り替えのウィンドウの会話を足す（2026-12-07。2026-12-08 からアプリの本体の受け持ちで、どのエディタの画面にも属さない）。
        /// 端末はセッションの切り替えのウィンドウに置く。作業フォルダは決まった1か所（AppSessionFolder）。戻す会話は、記録のあるフォルダで（作業フォルダを決めた前の会話も続きから開けるように）。
        /// </summary>
        private static AiTab AddSwitcherTab(string start, AiTabState restore)
        {
            var usable = restore != null && !string.IsNullOrEmpty(restore.Folder) && Directory.Exists(restore.Folder) && !AiGuard.IsGuarded(restore.Folder);
            var tab = NewAiTab(AppAi, start, restore, () => usable ? restore.Folder : AppSessionFolder());
            if (restore != null) tab.LaunchFolder = usable ? restore.Folder : AppSessionFolder();   // 今の状態の「作業フォルダ」は、実際に起動したフォルダ（覚えている Folder は消さない。共有がまだつながっていないだけのこともある）
            AppAi.Tabs.Add(tab);
            EnsureSessions().Adopt(tab.Id, tab.View);
            PaintTabCounts();   // つまみの会話の数
            return tab;
        }

        /// <summary>会話を1つ作る（端末と、起動するコマンド。どこに置くかは呼ぶ側）。"" なら新しい会話、restore があればその続き。</summary>
        private static AiTab NewAiTab(AiHost host, string start, AiTabState restore, Func<string> folder)
        {
            var tab = new AiTab { Host = host };
            var first = true;
            var mapped = restore == null || string.IsNullOrEmpty(restore.Session) || restore.Drive;

            if (restore != null)
            {
                tab.SessionId = restore.Session;
                tab.Drive = restore.Drive;
                tab.Folder = restore.Folder;
                tab.Project = string.IsNullOrWhiteSpace(restore.Project) ? null : restore.Project;
                tab.Topic = string.IsNullOrWhiteSpace(restore.Topic) ? null : restore.Topic;
                if (NoteRules.IsKey(restore.Notes)) tab.Notes = restore.Notes;   // 前の起動の付箋のフォルダ（形の違うものは使わず、新しい印のまま）
                var name = AiTabName(restore.Name);
                if (!AiTabNameUsed(name)) tab.Name = name;
                // 番号は Guid の形のものだけ（AppSettings）。会話の無いもの（付箋だけを残したターミナル）は新しい会話で始める
                start = string.IsNullOrEmpty(restore.Session) ? (start ?? string.Empty) : "--resume " + restore.Session;
            }
            if (tab.Name == null) tab.Name = NewAiTabName();

            tab.View = new TerminalView(
                () =>
                {
                    var command = host.CommandLine(first ? start : null, tab.Id, tab.Name);
                    first = false;
                    return command;
                },
                // ネットワークのパス（\\server\share\…）なら、共有の根をドライブに割り当てて、そのドライブのパスで起動する（2026-12-15。NetDrive）。
                // 端末を起動し直すたびに呼ばれるので、外れていれば割り当て直す。
                // 割り当てるのは、新しい会話と、前にドライブで起動した会話だけ（claude の会話は起動したフォルダのパスごとに残るので、
                // ネットワークのパスのまま起動した前からの会話をドライブで起動すると、続きを開けない）
                () =>
                {
                    var plain = folder();
                    if (!mapped) return plain;
                    var drive = NetDrive.Open(tab.Id, plain);
                    tab.DriveNow = !string.Equals(drive, plain, StringComparison.Ordinal);
                    return drive;
                });
            tab.View.ShiftEnterNewline = true;   // Shift+Enter は改行、Enter で送信（2026-12-08。利用者の希望）
            tab.View.Visibility = Visibility.Collapsed;
            return tab;
        }

        /// <summary>アイコンのフォント（ファイラー・検索欄の ↑↓ と同じ）。</summary>
        private static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        /// <summary>アプリの中の会話で、その名前を使っているか。</summary>
        private static bool AiTabNameUsed(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            return AllAiTabs.Any(tab => tab.Name == name);
        }

        /// <summary>覚えていた会話の名前を今の形にする（前の「1」は「#1」に）。</summary>
        private static string AiTabName(string name)
        {
            return name != null && !name.StartsWith("#", StringComparison.Ordinal) ? "#" + name : name;
        }

        /// <summary>新しいタブの名前。使っていないいちばん小さい番号（#1・#2…）。閉じたタブの番号は、次のタブが使う。</summary>
        private static string NewAiTabName()
        {
            var number = 1;
            while (AiTabNameUsed("#" + number.ToString(CultureInfo.InvariantCulture))) number++;
            return "#" + number.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 会話を閉じる（セッションの切り替えの「この会話を閉じる」）。中のプログラムを終わらせ、WebView2 も片付ける
        /// （2026-10-27。前は終わらせるだけで、WebView2 が残っていた）。受け持ちの一覧から外して覚え直す（自分で閉じた会話は、次の起動で戻さない）。
        /// </summary>
        private static void DisposeAiTab(AiTab tab)
        {
            var host = tab.Host;
            ComAccess.ForgetCom(TalkOf(tab));   // その会話の許し（COM のオン・MeshCentral の端末）は、会話と一緒に消す（2026-12-15。会話ごと）
            MeshHost.ForgetMesh(TalkOf(tab));
            Tsuzuri.Chat.MattermostTool.Forget(tab.Id);   // この会話が置いた・この会話に知らせた Mattermost の下書きの覚えも
            WatchHost.ForgetScreen(TalkOf(tab));   // 「ウィンドウを選ぶ」の画面の許しも（ブラウザ・図エディタのボタンの許しは会話のものではないので残る）
            if (_sessions != null) _sessions.Remove(tab.View);   // 先にセッションの切り替えのウィンドウから外す
            tab.View.Dispose();
            NetDrive.Close(tab.Id);   // この会話のために割り当てたドライブを、ほかの会話が使っていなければ外す（端末を閉じたあとで。2026-12-15）
            host.Tabs.Remove(tab);
            PaintTabCounts();
            try
            {
                var tabContext = host.TabContextPath(tab);
                if (tabContext != null) File.Delete(tabContext);
                var mcp = host.McpConfigPath(tab.Id);
                if (mcp != null) File.Delete(mcp);
            }
            catch (Exception)
            {
            }
            host.Store();
        }

        /// <summary>
        /// claude がその会話を残しているか（%USERPROFILE%\.claude\projects\フォルダの名前\番号.jsonl があるか）。
        /// claude は最初に話しかけるまで会話を書かない。調べられなければ true（今までどおり開き直してみる）。
        /// 会話のファイルは projects の一段下（フォルダの名前の中）にしか置かれないので、一段目のフォルダだけを見る（2026-11-30。前は下の全部の階層を探していて、
        /// 会話が増えるほど（サブエージェントの記録なども下にある）、画面を初めて見せたときの戻しが遅くなった）。
        /// </summary>
        private static bool ClaudeConversationExists(string session)
        {
            try
            {
                var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
                if (string.IsNullOrEmpty(home))
                    home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

                var projects = Path.Combine(home, "projects");
                if (!Directory.Exists(projects)) return true;

                var name = session + ".jsonl";
                if (File.Exists(Path.Combine(projects, name))) return true;
                return Directory.EnumerateDirectories(projects).Any(folder => File.Exists(Path.Combine(folder, name)));
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>指示の文の {…} を、この PC の場所で埋める（基本の指示と決まりのファイルで同じ）。</summary>
        private static string FillAiInstructions(string text, string askpass)
        {
            var filled = text
                    .Replace("{drawing-format}", AiDrawingFormat)
                    .Replace("{ssh-dir}", AiSshLocal)
                    .Replace("{ssh-source}", AiSshFolder)
                    .Replace("{ssh-exe}", AiSshExe)
                    .Replace("{ssh-askpass}", askpass)
                    .Replace("{ssh-session}", Path.Combine(AiFiles.Folder, "ssh-session.ps1"))
                    .Replace("{terminal}", Path.Combine(AiFiles.Folder, "terminal.ps1"))
                    .Replace("{watch}", Path.Combine(AiFiles.Folder, "watch.ps1"))
                    .Replace("{browser}", Path.Combine(AiFiles.Folder, "browser.ps1"))
                    .Replace("{mesh}", Path.Combine(AiFiles.Folder, "mesh.ps1"))
                    .Replace("{net}", Path.Combine(AiFiles.Folder, "net.ps1"))
                    .Replace("{mesh-folder}", Path.Combine(AiFiles.Folder, "mesh"))
                    .Replace("{browser-max}", BrowserHost.BrowserReadMax.ToString(CultureInfo.InvariantCulture))
                    .Replace("{browser-keys}", Views.BrowserView.KeyNames)
                    .Replace("{excel}", Path.Combine(AiFiles.Folder, "excel.ps1"))
                    .Replace("{outlook}", Path.Combine(AiFiles.Folder, "outlook.ps1"))
                    .Replace("{mail}", Path.Combine(AiFiles.Folder, "mail.ps1"))
                    .Replace("{mattermost}", Path.Combine(AiFiles.Folder, "mattermost.ps1"))
                    .Replace("{pdf}", Path.Combine(AiFiles.Folder, "pdf.ps1"))
                    .Replace("{mattermost-draft}", Path.Combine(AiFiles.Folder, "mattermost-draft-"))
                    .Replace("{mattermost-max}", Tsuzuri.Chat.MattermostTool.MaxSincePosts.ToString(CultureInfo.InvariantCulture))
                    .Replace("{schedule-file}", ScheduleFilePath);
            foreach (var rule in AiRules) filled = filled.Replace("{" + rule.Key.Substring(0, rule.Key.Length - 3) + "}", Path.Combine(AiFiles.Folder, rule.Key));
            return filled;
        }

        /// <summary>
        /// 入れた場所（%USERPROFILE%\.local\bin）か、PATH の通った場所の claude.exe。無ければ null。
        /// （2026-11-06。前は使っていない Views/ChatView にあった。ChatView ごと消してここへ移した）
        /// </summary>
        private static string FindClaude()
        {
            var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
            if (File.Exists(local)) return local;

            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var folder in path.Split(';'))
            {
                try
                {
                    var candidate = Path.Combine(folder.Trim().Trim('"'), "claude.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception)
                {
                    // PATH に変な項目があっても飛ばす。
                }
            }

            return null;
        }

        /// <summary>古い結果のファイルの片付けを、1時間に1回まで回す（起動して初めの会話のときだけだと、何日も開いたままでたまるため。2026-11-26 のレビュー）。</summary>
        private static void MaybeDeleteStaleAiFiles()
        {
            lock (StaleFilesLock)
            {
                if ((DateTime.UtcNow - _staleFilesCleanedAt).TotalHours < 1) return;
                _staleFilesCleanedAt = DateTime.UtcNow;
            }
            DeleteStaleAiFiles();
        }

        private static readonly object StaleFilesLock = new object();
        private static DateTime _staleFilesCleanedAt = DateTime.MinValue;

        /// <summary>
        /// 前に落ちたエディタ（閉じる処理を通らなかったもの）が残した settings-番号.json・context-番号.md を消す（2026-10-27）。
        /// 番号のプロセスがもう動いていないか、別のプログラムに番号が使い回されていれば消す。同じ名前のプロセスが動いていれば念のため残す
        /// （アプリは1つしか動かない（App）ので、ふつうは落ちたエディタの残りだけ）。できる範囲で。
        /// </summary>
        private static void DeleteStaleAiFiles()
        {
            try
            {
                Tsuzuri.Office.OutlookLink.DeleteOld(AiFiles.Folder);   // Outlook の結果と、消せずに残った下書きの作業ファイル（2026-11-26）
                Tsuzuri.Mail.MailAi.DeleteOld(AiFiles.Folder);   // 自前のメーラーの結果・保存した添付・消せずに残った下書きの作業ファイル（2026-11-29）
                MeshHost.DeleteOldMeshFiles();   // MeshCentral のコマンドのファイルと出力（2026-12-10）
                var self = Process.GetCurrentProcess();

                // 頼みごとの名前で書いた Excel の結果・台本は、半日より古いものを消す（どの起動のものかは名前から分からないので、古さで見る。2026-11-25）
                foreach (var pattern in new[] { "excel-read-*.tsv", "excel-overview-*.txt", "excel-overview-*.png", "excel-script-*.ps1", "excel-write-*.tsv",
                                                "excel-write.tsv", "excel-script.ps1",   // この行の 2 つは、会話ごとの名前にする前の名前（2026-11-25 まで）
                                                "pdf-text-*.txt", "pdf-page-*.png", "pdf-cut-*.png", "pdf-cut-*.txt" })   // PDF ビューワーの道具が書いたもの・利用者が囲んだ範囲（2026-12-16）
                {
                    foreach (var old in Directory.GetFiles(AiFiles.Folder, pattern))
                    {
                        try
                        {
                            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > TimeSpan.FromHours(12)) File.Delete(old);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }

                foreach (var pattern in new[] { "settings-*.json", "context-*.md", "terminal-*.txt", "sheets-*.txt", "mcp-*.json" })
                {
                    foreach (var path in Directory.GetFiles(AiFiles.Folder, pattern))
                    {
                        // 名前は settings-プロセスの番号-画面の番号（2026-10-31。前は画面の番号が無かった）。プロセスの番号で見る。
                        var name = Path.GetFileNameWithoutExtension(path);
                        var number = name.Substring(name.IndexOf('-') + 1);
                        if (number.IndexOf('-') >= 0) number = number.Substring(0, number.IndexOf('-'));
                        int id;
                        if (!int.TryParse(number, out id) || id == self.Id) continue;
                        if (IsEditorRunning(id, self.ProcessName)) continue;

                        try
                        {
                            File.Delete(path);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 片付けられなくても claude の起動は止めない。
            }
        }

        /// <summary>その番号でこのエディタ（同じ名前のプロセス）が動いているか。番号が別のプログラムに使い回されていれば false。</summary>
        private static bool IsEditorRunning(int id, string name)
        {
            try
            {
                using (var process = Process.GetProcessById(id))
                {
                    return string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                return false;   // 動いていない
            }
        }

        /// <summary>PowerShell の文字列（'...'）にする。中の ' は2つ重ねる。</summary>
        private static string Quote(string text)
        {
            // PowerShell は ‘ ’ ‚ ‛ も ' と同じ区切りに読むので、これらも重ねる（題などが入ると、そこで文字列が切れていた。2026-12-09 のレビュー）
            var quoted = text;
            foreach (var mark in new[] { "'", "\u2018", "\u2019", "\u201A", "\u201B" }) quoted = quoted.Replace(mark, mark + mark);
            return "'" + quoted + "'";
        }

        /// <summary>
        /// Claude Code のフック。どれも PowerShell で動かす（フックは Git Bash で動くこともあるので、
        /// 引用符や $ を含まない -EncodedCommand にして、どちらのシェルでも同じに通るようにする）。
        /// どれも、このエディタのパイプにつないで1行送る。
        /// ・書き換えたあと（PostToolUse）: 「changed→書いたファイル→フォルダ」（タブ区切り）。エディタが Claude の書いた図の画像を作り（RenderAiDrawings）、
        ///   外で変わった文書を読み直す。答えは「ok」か、その呼び出しで書いた図を作れなかった知らせ
        /// ・会話が始まった・終わったとき（SessionStart・SessionEnd）: SessionHook
        /// ・話しかけたとき（UserPromptSubmit）: 「prompt」。エディタが保存して今の状態を書き出し、「ok」を返す。
        ///   そのあとで今の状態のファイルを出力する。出力は Claude への文脈になる。
        ///   つながらなくても、その会話の状態のファイルが残っていれば前に書いた状態を断りを付けて出す。無ければ渡せないことだけを伝える（AiNoStateNote。アプリを終えるとファイルは消える（AiHost.Stop）ので、そのときもこの文になる）
        /// </summary>
        private static string AiSettings(string contextPath, string pipeName, string http)
        {
            var connect =
                "$c=New-Object System.IO.Pipes.NamedPipeClientStream('.','" + pipeName + "',[System.IO.Pipes.PipeDirection]::InOut);";

            // つなぐのを待つのは5秒（2026-10-27。前は1秒で、ほかのタブの頼みに応えている間の「changed」が落ちることがあった）。
            // エディタはつながりごとに次の口を開き直すので、普通はすぐつながる。エディタが閉じると中の claude も終わる（ジョブ）ので、
            // パイプが無くて5秒待つことはまず無い。
            // エディタは、Claude が書いた図の .png を作ってから答える（2026-11-01）。作れなかった図があれば、その知らせを
            // 標準エラーに出して 2 で終わる（Claude Code は、それをツールの結果のあとに Claude に見せる。Claude が .json を直せるように）。
            // 書いたファイル（tool_input.file_path）も送る（2026-11-02）。知らせるのは、その呼び出しで書いた図のことだけにするため
            // （前は開いている文書の図を全部見て、作れなかった図をどの会話にでも知らせていた）。中身は標準入力に来るので、全部読んでから送る。
            var notify =
                "$p='';$d='';try{$s=New-Object System.IO.MemoryStream;[Console]::OpenStandardInput().CopyTo($s);" +
                "$j=[System.Text.Encoding]::UTF8.GetString($s.ToArray())|ConvertFrom-Json;" +
                "if($j.tool_input.file_path){$p=[string]$j.tool_input.file_path};if($j.cwd){$d=[string]$j.cwd}}catch{};" +
                connect +
                "try{$c.Connect(5000);$w=New-Object System.IO.StreamWriter($c);$w.WriteLine('changed'+[char]9+$p+[char]9+$d);$w.Flush();" +
                "$r=New-Object System.IO.StreamReader($c,[System.Text.Encoding]::UTF8);$m=$r.ReadLine()}catch{};$c.Dispose();" +
                "if($m -and $m -ne 'ok'){[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;[Console]::Error.Write($m);exit 2}";

            // 読み書きの前（PreToolUse。2026-11-09）。AI に渡さない場所（AiGuard）を断る。「guard→ツール→フォルダ→項目の名前→値…」を Base64 にしてタブ区切りで送る。
            // 答えが「ok」でなければ、それを理由として標準エラーに出して 2 で終わる（Claude Code はツールを動かさず、理由を Claude に見せる）。
            // エディタにつながらなければ止めない（エディタを閉じると中の claude も終わる）。
            // 送るのは場所の入りうる項目（AiGuard.TextKeys）だけ（2026-11-15。前は Write の中身まで全部 Base64 にして送っていた）。待つのは 10 秒まで（越えたら Claude Code が通す）。
            var guard =
                "$q='';try{$s=New-Object System.IO.MemoryStream;[Console]::OpenStandardInput().CopyTo($s);" +
                "$j=[System.Text.Encoding]::UTF8.GetString($s.ToArray())|ConvertFrom-Json;" +
                "$e={param($t)[Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$t))};" +
                "$q='guard'+[char]9+(&$e $j.tool_name)+[char]9+(&$e $j.cwd);" +
                "$k=@(" + string.Join(",", AiGuard.TextKeys.Select(key => "'" + key + "'").ToArray()) + ");" +
                "if($j.tool_input){foreach($i in $j.tool_input.PSObject.Properties){if($k -contains $i.Name){$q+=[char]9+(&$e $i.Name)+[char]9+(&$e $i.Value)}}}}catch{};" +
                "if(-not $q){exit 0};" +
                connect +
                "try{$c.Connect(5000);$w=New-Object System.IO.StreamWriter($c);$w.WriteLine($q);$w.Flush();" +
                "$r=New-Object System.IO.StreamReader($c,[System.Text.Encoding]::UTF8);$m=$r.ReadLine()}catch{};$c.Dispose();" +
                "if($m -and $m -ne 'ok'){[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;[Console]::Error.Write($m);exit 2}";

            // 状態のファイルはタブごとにも書く（2026-11-22。「context-画面-タブ.md」。固定したカーソル・フォルダはタブごとに違うので、
            // 画面に1つのファイルだけだと、ほかのタブが同時に話しかけたときに、そのタブの状態を読んでしまう）。タブの分が無ければ画面の分を読む
            // どのファイルを読むかは、エディタが答えたあとで決める（タブの最初の頼みでは、答えるまでタブの分がまだ無い）。
            // エディタが「ok」（今回の状態を書けた）と答えなければ、その会話の前の状態に断り（AiStaleNote）を付けて出す
            // その会話の分が無ければ（「ok」でも）、画面の分（どの会話の頼みでも書くので、ほかの会話のものかもしれない）は渡さず、渡せないことだけを伝える（AiNoStateNote。2026-12-15 のレビュー）
            var pick = "$f=" + Quote(contextPath) + ";$own=$false;if($env:MDEDITOR_AI_TAB){$g=" + Quote(contextPath.Substring(0, contextPath.Length - 3) + "-")
                       + "+[string]$env:MDEDITOR_AI_TAB+'.md';if(Test-Path -LiteralPath $g){$f=$g;$own=$true}};";
            var context = "$m='';" + connect +
                "try{$c.Connect(5000);$w=New-Object System.IO.StreamWriter($c);$w.WriteLine('prompt'+[char]9+[string]$env:MDEDITOR_AI_TAB);$w.Flush();" +
                "$r=New-Object System.IO.StreamReader($c);$m=$r.ReadLine()}catch{};$c.Dispose();" +
                "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;" + pick +
                "if(-not $own){[Console]::Out.Write(" + Quote(AiNoStateNote) + ")}" +
                "elseif(Test-Path -LiteralPath $f){if($m -ne 'ok'){[Console]::Out.Write(" + Quote(AiStaleNote) + ")};[Console]::Out.Write([System.IO.File]::ReadAllText($f))}";

            // HTTP の口を開けていれば（2026-11-15。MainWindow.AiHttp.cs）、ツールのたび・話しかけるたびのフックは HTTP で受ける。
            // PowerShell の起動（1 回 0.3〜1 秒）が無くなる。開けなければ今までどおり PowerShell。会話の始まり・終わりは HTTP にしない（始まりは HTTP を使えない。どちらも1回だけ）。
            var pre = http != null
                ? "{\"type\":\"http\",\"url\":\"" + http + "pre\",\"timeout\":10}"
                : "{\"type\":\"command\",\"timeout\":10,\"command\":\"" + PowerShell(guard) + "\"}";
            var post = http != null
                ? "{\"type\":\"http\",\"url\":\"" + http + "post\",\"timeout\":30}"
                : "{\"type\":\"command\",\"command\":\"" + PowerShell(notify) + "\"}";
            var prompt = http != null
                ? "{\"type\":\"http\",\"url\":\"" + http + "prompt\",\"timeout\":300}"
                : "{\"type\":\"command\",\"timeout\":300,\"command\":\"" + PowerShell(context) + "\"}";

            // 許可待ちの知らせ（Notification の permission_prompt。2026-12-15）。HTTP の口があるときだけ受ける（無ければ知らせない。カードの「許可待ち」の字は今までどおり出る）
            var notice = http != null
                ? "\"Notification\":[{\"matcher\":\"permission_prompt\",\"hooks\":[{\"type\":\"http\",\"url\":\"" + http + "notice\",\"timeout\":5}]}],"
                : string.Empty;

            // 決まりのファイル・作業ファイルを置く AiFiles.Folder を、会話を始めたフォルダの外でも許可を求めずに読めるようにする（2026-12-07。決まりのファイルを読むたびに尋ねられ、断られると読まずに進むため）
            // 画面を見る台本（watch.ps1）は、許可を求めずに動かせるようにする（2026-12-10。利用者の判断: ウィンドウを選んで（ブラウザは任せて）いれば、Claude が見るのに都度の許可は要らない。
            // 見るだけで、撮るかどうかは Tsuzuri と Mac の受け口が許しで決める。撮った絵は AiFiles.Folder の下なので、読むのも尋ねない）。指示に書いた呼び方そのものの頭で許す
            // MCP の道具（TsuzuriMcp。2026-12-10 の試し）は、画面を見る道具と、ブラウザのページを変えない道具（読むだけのものと、ページの変化を取って解析する道具。2026-12-12）と、MeshCentral の道具（mesh.ps1 と同じく許しで決まる）だけを尋ねない（McpAllowed）。
            // 台本の browser.ps1 も、ページの変化の道具（-Snap・-Diff・-Record・-Changes で始まる呼び方）だけは尋ねない（利用者の考え: AI が自由に始め・止め・読む。ページは変えない）
            // ブラウザの押す・打つ・移るなどは、browser.ps1 のときと同じく Claude Code が尋ねる
            // MeshCentral の台本（mesh.ps1。2026-12-10）も、尋ねずに動かせるようにする（利用者の判断: 許している間は確かめずに。動かせるのは、利用者が「端末を選ぶ」で選んだ端末だけで、Tsuzuri が許しで決める）
            var watchRule = "Bash(powershell -NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(AiFiles.Folder, "watch.ps1") + "\":*)";
            var meshRule = "Bash(powershell -NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(AiFiles.Folder, "mesh.ps1") + "\":*)";
            // 通信の解析の台本（net.ps1。2026-12-12）も尋ねない（利用者の考え: AI が自由に使う。パケットの中身は見ず、洗い出しはプライベートアドレスの /22 までに Tsuzuri が限る）
            var netRule = "Bash(powershell -NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(AiFiles.Folder, "net.ps1") + "\":*)";
            var changeRules = new[] { "-Snap", "-Diff", "-Record", "-Changes" }.Select(mode => "Bash(powershell -NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(AiFiles.Folder, "browser.ps1") + "\" " + mode + ":*)");
            // ターミナルごとの付箋のフォルダ（exe の隣の notes。2026-12-12）も、ほかのターミナルの付箋を尋ねずに読めるように足す（書くのは自分のターミナルの分だけを、PreToolUse のフックで許す）
            try
            {
                Directory.CreateDirectory(NotesRoot);
            }
            catch (Exception)
            {
            }
            var directories = string.Join(",", new[] { AiFiles.Folder, NotesRoot }.Select(folder => "\"" + folder.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""));
            return "{\"permissions\":{\"additionalDirectories\":[" + directories + "]," +
                   "\"allow\":[" + string.Join(",", new[] { watchRule, meshRule, netRule }.Concat(changeRules).Select(rule => "\"" + rule.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"")) + "," + string.Join(",", McpAllowed.Select(tool => "\"mcp__tsuzuri__" + tool + "\"")) + "]}," +
                   "\"hooks\":{" +
                   "\"PreToolUse\":[{\"matcher\":\"Read|Edit|Write|MultiEdit|NotebookEdit|Grep|Glob|Bash|PowerShell\",\"hooks\":[" + pre + "]}]," +
                   "\"PostToolUse\":[{\"matcher\":\"Edit|Write|MultiEdit|NotebookEdit|Bash|PowerShell\",\"hooks\":[" + post + "]}]," +
                   "\"UserPromptSubmit\":[{\"hooks\":[" + prompt + "]}]," +
                   notice +
                   "\"SessionStart\":[{\"hooks\":[{\"type\":\"command\",\"command\":\"" + PowerShell(SessionHook(connect, "session")) + "\"}]}]," +
                   "\"SessionEnd\":[{\"hooks\":[{\"type\":\"command\",\"command\":\"" + PowerShell(SessionHook(connect, "ended")) + "\"}]}]" +
                   "}}";
        }

        /// <summary>
        /// 会話が始まった・終わったときのフック（2026-10-27）。次の起動で会話のタブを戻すため、
        /// 「session（ended）→タブの番号→会話の番号→フォルダ」をタブ区切りの1行で送る。
        /// 中身（JSON）は標準入力に来る。フォルダの名前に日本語があっても化けないよう、バイトのまま UTF-8 で読む。
        /// タブの番号（MDEDITOR_AI_TAB）が無ければ（欄の外で起動した claude）、何も送らない。
        /// </summary>
        private static string SessionHook(string connect, string kind)
        {
            return "$t=$env:MDEDITOR_AI_TAB;if($t){try{" +
                   "$m=New-Object System.IO.MemoryStream;[Console]::OpenStandardInput().CopyTo($m);" +
                   "$j=[System.Text.Encoding]::UTF8.GetString($m.ToArray())|ConvertFrom-Json;" +
                   connect +
                   "$c.Connect(5000);$w=New-Object System.IO.StreamWriter($c);" +
                   "$w.WriteLine('" + kind + "'+[char]9+$t+[char]9+$j.session_id+[char]9+$j.cwd);$w.Flush();$c.Dispose()}catch{}}";
        }

        private static string PowerShell(string script)
        {
            return "powershell -NoProfile -NonInteractive -EncodedCommand " +
                   Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }

        /// <summary>
        /// exe の隣の ssh フォルダを AiSshLocal へ写し、本人だけが触れる権限にする（2026-11-04。SPEC 19章）。
        /// 元で消したファイルは写した先からも消す（known_hosts は除く）。失敗しても claude の起動は止めない。
        /// </summary>
        private static void CopySshFolder(Action<string> status)
        {
            try
            {
                if (!Directory.Exists(AiSshFolder)) return;

                Directory.CreateDirectory(AiSshLocal);
                var folderSecurity = new DirectorySecurity();
                folderSecurity.SetAccessRuleProtection(true, false);
                folderSecurity.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(AiSshLocal, folderSecurity);

                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var source in Directory.GetFiles(AiSshFolder))
                {
                    var name = Path.GetFileName(source);
                    if (string.Equals(name, "known_hosts", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(name, "Thumbs.db", StringComparison.OrdinalIgnoreCase) || name.StartsWith("._", StringComparison.Ordinal)) continue;

                    names.Add(name);
                    var target = Path.Combine(AiSshLocal, name);
                    var bytes = File.ReadAllBytes(source);
                    // config.txt は UTF-8 にして写す（2026-11-21）。メモ帳などで Shift_JIS（ANSI）で保存されていると、askpass・台本・Claude が
                    // UTF-8 として読み、日本語の名称が一致しなかった
                    if (string.Equals(name, "config.txt", StringComparison.OrdinalIgnoreCase)) bytes = ToUtf8(bytes);
                    File.WriteAllBytes(target, bytes);

                    var fileSecurity = new FileSecurity();
                    fileSecurity.SetAccessRuleProtection(true, false);
                    fileSecurity.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
                    File.SetAccessControl(target, fileSecurity);
                }

                foreach (var target in Directory.GetFiles(AiSshLocal))
                {
                    var name = Path.GetFileName(target);
                    if (string.Equals(name, "known_hosts", StringComparison.OrdinalIgnoreCase) || names.Contains(name)) continue;
                    File.Delete(target);
                }
            }
            catch (Exception ex)
            {
                status("SSH の鍵を写せませんでした: " + ex.Message);
            }
        }

        /// <summary>UTF-8 として読めればそのまま（BOM も残す）。読めなければ ANSI（日本語の Windows なら Shift_JIS）として読み、BOM 無しの UTF-8 にする。</summary>
        private static byte[] ToUtf8(byte[] bytes)
        {
            try
            {
                new UTF8Encoding(false, true).GetString(bytes);
                return bytes;
            }
            catch (DecoderFallbackException)
            {
                return new UTF8Encoding(false).GetBytes(Encoding.Default.GetString(bytes));
            }
        }

        /// <summary>許可を尋ねずに使わせる MCP の道具（TsuzuriMcp の McpServer.BrowserReadTools と合わせる）。</summary>
        private static readonly string[] McpAllowed =
        {
            "watch_shot", "watch_start", "watch_status", "watch_frame", "watch_stop",
            "browser_read", "browser_tabs", "browser_net", "browser_net_request", "browser_console", "browser_dom", "browser_html",
            "browser_snap", "browser_diff", "browser_record", "browser_record_read", "browser_record_stop", "browser_changes",
            "mesh_run", "mesh_status", "mesh_cancel", "mesh_screenshot", "mesh_download", "mesh_upload", "mesh_lan",
            "mesh_term_open", "mesh_term_send", "mesh_term_read", "mesh_term_close", "mesh_files", "mesh_input", "mesh_power", "mesh_info",
            "net_lan", "net_listen", "net_terminal", "net_browser", "net_who", "net_read", "net_stop", "net_list",
        };

        /// <summary>
        /// 全部の画面・全部のエディタで共有するファイル（instructions.md・ssh-askpass.cmd）を書く。中身が同じなら書かない。書くときは一時ファイルから置き換える
        /// （2026-11-02。前は起動のたびに書き直し、ほかのタブの claude が起動する瞬間と重なると、空や途中の指示を読むおそれがあった）。
        /// </summary>
        private static void WriteIfChanged(string path, string text)
        {
            try
            {
                if (File.Exists(path) && File.ReadAllText(path, Encoding.UTF8) == text) return;
            }
            catch (Exception)
            {
                // 読めなければ書く
            }

            try
            {
                SafeFile.WriteAllText(path, text);
            }
            catch (Exception)
            {
                // ほかのエディタが同時に書いた（中身は同じ）。あればそれを使う
                if (!File.Exists(path)) throw;
            }
        }

        /// <summary>フックが送った、書いたファイルのフルパス。無い・読めなければ null。</summary>
        private static string WrittenPath(string path, string folder)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            try
            {
                return Path.GetFullPath(string.IsNullOrWhiteSpace(folder) ? path : Path.Combine(folder, path));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private const string DrawingMarker = "markdown-editor-drawing";

        /// <summary>
        /// Claude が書いた .json が、図のつもりのものか。"kind" の印があれば図。印を書き忘れていても、名前か中身で見分けるが、
        /// それは開いている文書の添付フォルダか、図エディタの新しい図の置き場の中のファイルだけ（2026-12-08 のレビュー。前は、プロジェクトフォルダのソースの JSON でも
        /// "shapes" を含むだけで図と見なし、「図を作れなかった。.json を直して」と Claude に返していた）。
        /// </summary>
        private static bool LooksLikeDrawing(string path, string json, List<MarkdownView> views)
        {
            if (json.IndexOf(DrawingMarker, StringComparison.Ordinal) >= 0) return true;
            if (!Path.GetFileName(path).StartsWith("図 ", StringComparison.Ordinal) && json.IndexOf("\"shapes\"", StringComparison.Ordinal) < 0) return false;

            string folder;
            try
            {
                folder = Path.GetDirectoryName(Path.GetFullPath(path));
            }
            catch (Exception)
            {
                return false;
            }
            if (string.IsNullOrEmpty(folder)) return false;
            if (folder.StartsWith(DrawingWorkStore.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            // 付箋のフォルダ（図の付箋。2026-12-15 のレビュー: 印の無い図を書くと、画像もカードも知らせも出なかった）
            if (NoteRules.Inside(NotesRoot, path)) return true;
            return views.Select(view => view.FilePath).Where(file => !string.IsNullOrEmpty(file)).Select(Attachments.FolderOf)
                        .Any(attachments => attachments != null && string.Equals(attachments.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// どれかのウィンドウが尋ねている最中か（エディタの画面のダイアログ・確かめの帯、アプリのウィンドウ・空のウィンドウを止めているダイアログ）。
        /// その間は、話しかけられても保存・読み直しをしない（2026-12-08 のレビュー。前はエディタの画面しか見ず、エディタが無いと図エディタ・メーラーの確かめの最中でも進めた）。
        /// </summary>
        private static bool AnyWindowAsking()
        {
            if (OpenWindows.Any(window => window.IsShowingDialog())) return true;
            foreach (var window in AppCore.AppWindows.Values)
            {
                if (window == null || window.IsClosed || !window.IsShown) continue;
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (handle != IntPtr.Zero && !IsWindowEnabled(handle)) return true;
            }
            var frame = AppCore.FirstShownFrame();
            if (frame == null) return false;
            var frameHandle = new System.Windows.Interop.WindowInteropHelper(frame).Handle;
            return frameHandle != IntPtr.Zero && !IsWindowEnabled(frameHandle);
        }

        /// <summary>この画面で開いている文書の添付フォルダの図（.json）のうち、同じ名前の .png が無いか、.json より古いもの。</summary>
        private static List<string> DrawingsToRender(List<MarkdownView> views)
        {
            var found = new List<string>();
            var folders = views.Select(view => view.FilePath).Where(path => !string.IsNullOrEmpty(path))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(Attachments.FolderOf)
                .Where(folder => folder != null && Directory.Exists(folder)).ToList();

            foreach (var folder in folders)
            {
                try
                {
                    foreach (var jsonPath in Directory.GetFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
                    {
                        var pngPath = Path.ChangeExtension(jsonPath, ".png");
                        if (!File.Exists(pngPath) || File.GetLastWriteTimeUtc(pngPath) < File.GetLastWriteTimeUtc(jsonPath)) found.Add(jsonPath);
                    }
                }
                catch (Exception)
                {
                    // 見られないフォルダは飛ばす
                }
            }

            return found;
        }

        /// <summary>図を1つ描いて .png を書く。書けたら null、だめなら「名前: わけ」。図の誤りか、書けなかったのかを分けて言う。</summary>
        /// <param name="broken">図そのものの誤りで描けなかったか（書けなかっただけなら false）。</param>
        private static string RenderAiDrawing(string jsonPath, string json, double dpiScale, out bool broken)
        {
            var pngPath = Path.ChangeExtension(jsonPath, ".png");

            string error;
            var png = DrawingEditor.DrawingEditorHost.RenderPng(json, Path.GetDirectoryName(jsonPath), dpiScale, out error);
            broken = png == null;
            if (png == null) return Path.GetFileName(jsonPath) + ": " + error + " .json を直して書き直してください。";

            try
            {
                WriteDrawingFile(pngPath, png, false);
                return null;
            }
            catch (Exception ex)
            {
                return Path.GetFileName(pngPath) + " を書けませんでした（図の誤りではない。.json は直さなくてよい）: " + ex.Message;
            }
        }

        /// <summary>
        /// パイプに入れるのは、このエディタを動かしている利用者だけ（2026-10-27）。ネットワーク越しのつなぎは断る。
        /// 前は既定の権限で、ほかの利用者やネットワーク越しからも「prompt」を送って保存させることができた。
        /// </summary>
        private static PipeSecurity AiPipeSecurity()
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            return security;
        }

        /// <summary>
        /// ダイアログを出している最中か。このアプリのダイアログはどれもこの窓が親なので、出ている間は Windows がこの窓を操作できなくする。それで見分ける。
        /// 画面の中の確かめの帯（MainWindow.Confirm.cs）は窓を止めないので、帯も見る（2026-12-08 のレビュー。AI の会話が別のウィンドウになり、
        /// 帯に答える前に話しかけられるようになった。前は帯の最中に保存・読み直しが走り、「保存しない」つもりの編集が先に保存された）。
        /// </summary>
        private bool IsShowingDialog()
        {
            if (_confirmBar != null) return true;
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            return handle != IntPtr.Zero && !IsWindowEnabled(handle);
        }

        /// <summary>
        /// Claude に話しかけられたとき、未保存の編集があれば保存する（尋ねない。2026-10-25）。Claude が読むのはディスクの内容なので、
        /// 今の画面に揃えてから渡す。保存できないとき（外で書き換わっていた・書けない）は尋ねず、知らせるだけにして未保存のまま渡す（SaveDocument。2026-12-08 から）。
        /// 自動保存はやめたが、Claude に話しかけるのは「今の内容を見て」という意思表示なので、保存してよいとした。
        /// </summary>
        private void SaveForAi()
        {
            if (!_stack.Any(view => view.IsDirty)) return;
            _savingForAi = true;
            try
            {
                SaveAll();
            }
            finally
            {
                _savingForAi = false;
            }
        }

        /// <summary>AI に話しかけられて保存している最中（閉じていないコードブロックで保存を断っても、尋ねる画面を出さない。2026-11-22）。</summary>
        private bool _savingForAi;

        /// <summary>
        /// エディタが今回の状態を書けず、前に書いた状態を渡すときに頭に付ける断り（2026-11-22。HTTP とパイプのフックで同じ文）。
        /// 渡すのはその会話の分だけ（2026-12-15 から。前は画面に1つの分も渡していて、ほかの会話のものでありえた）。前の時点のものなので信じさせない。指示にもこの文の扱いを書いている。
        /// </summary>
        private const string AiStaleNote =
            "（前に書いた状態を渡す: エディタが今回の状態を書けなかったので、この会話の前の頼みのときに書いたものを渡す。今は変わっているかもしれない。"
            + "中の「開いているウィンドウ」「作業フォルダ」「プロジェクトフォルダ」「ファイル」「見ているページ」「カーソル」「まず読む範囲」「選んでいる文字」「開いているページの並び」「ほかに開いている文書」「カレンダー」「図エディタ」「PDF」「COM（Excel・Outlook）」「Excel」「Excel の作業ファイル」「Outlook」「Outlook の作業ファイル」「Tsuzuri のメーラー」「Tsuzuri のメーラーで選んだメール」「Tsuzuri のメーラーの作業ファイル」「共通ターミナル」の段をはじめ、中のどの段も今のものとして信じず、読む・書く前に利用者に確かめる）\n";

        /// <summary>
        /// 今回の状態を書けず、この会話のために前に書いたものも無いときに、状態の代わりに渡す文（2026-12-15。別のスレッドのレビュー: 前は画面に1つの状態のファイルを渡していて、
        /// ほかの会話の作業フォルダ・プロジェクトフォルダ・文書が渡りえた。断りを付けても中身は AI に渡る）。HTTP とパイプのフックで同じ文。指示にもこの文の扱いを書いている。
        /// </summary>
        private const string AiNoStateNote =
            "（今の状態を渡せない: Tsuzuri が今回の状態を書けず、この会話の前の頼みのときに書いたものも渡せない。開いているウィンドウ・作業フォルダ・プロジェクトフォルダ・文書・選んでいるものは、どれも分からない。"
            + "ファイルを書き換える前、Tsuzuri のもの（文書・メール・予定・図など）を読む・書く前、プロジェクトフォルダを使う前に、利用者に確かめる。もう一度話しかければ渡ることが多い）\n";

        /// <summary>
        /// Claude Code が自分で読むファイルのうち、利用者が見て直すもの（2026-11-08）。CLAUDE.md は無くても、MEMORY.md はあるときだけ。
        /// ・全体の CLAUDE.md（%USERPROFILE%\.claude。CLAUDE_CONFIG_DIR があればそこ）
        /// ・会話を始めたフォルダ（分からなければ開いている文書のフォルダ）の CLAUDE.md
        /// ・そのフォルダの自動の記憶（projects\フォルダの名前\memory\MEMORY.md。名前はフォルダの場所の英数字以外を - にしたもの）
        /// 上のフォルダの CLAUDE.md・rules・settings・取り込み（@）なども読まれるが、使っていないので出さない（全部出すとボタンが多すぎた）。
        /// </summary>
        private static List<AiFile> ClaudeCodeFiles(string folder)
        {
            var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrEmpty(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

            // CLAUDE.md は無くても出す（押すと空のファイルを作って開く）。手で書き足す場所なので、無いと書く所が分からない（2026-11-08）。
            var files = new List<AiFile> { new AiFile { Label = "CLAUDE.md（全体）", Path = Path.Combine(home, "CLAUDE.md"), Creatable = true } };

            if (!string.IsNullOrEmpty(folder))
            {
                files.Add(new AiFile { Label = "CLAUDE.md（" + Path.GetFileName(folder.TrimEnd('\\')) + "）", Path = Path.Combine(folder, "CLAUDE.md"), Creatable = true });
                files.Add(new AiFile { Label = "MEMORY.md", Path = Path.Combine(home, "projects", Regex.Replace(folder, "[^A-Za-z0-9]", "-"), "memory", "MEMORY.md") });
            }

            foreach (var file in files)
            {
                try
                {
                    file.Exists = File.Exists(file.Path);
                }
                catch (Exception)
                {
                    // 読めない場所（\\Mac\ が切れたなど）。無いものとする
                }
            }

            return files.Where(file => file.Exists || file.Creatable).ToList();
        }

        /// <summary>セッションの切り替えの下の段の「ファイル ▾」に出す、Claude が読むファイル1つ（2026-11-08）。</summary>
        private sealed class AiFile
        {
            public string Label;
            public string Path;
            public bool Exists;

            /// <summary>無くても出し、押すと空のファイルを作って開く（CLAUDE.md）。</summary>
            public bool Creatable;
        }

        /// <summary>メニューに、見出しとファイルの項目を足す（セッションの切り替えの「ファイル ▾」）。ファイルが1つも無ければ何も足さない。</summary>
        private static void AddAiFileItems(ContextMenu menu, string title, List<AiFile> files)
        {
            if (files.Count == 0) return;
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(Views.FilerView.MenuTitle(title));
            foreach (var file in files)
            {
                var path = file.Path;
                var missing = !file.Exists;
                var item = new MenuItem
                {
                    Header = missing ? file.Label + "（無し）" : file.Label,
                    ToolTip = path + (missing ? "（まだ無い。押すと空のファイルを作って開く）"
                        : IsMarkdown(path) ? "（Tsuzuri で開く。添付フォルダは作らない）" : "（メモ帳で開く）"),
                };
                if (missing) item.Foreground = (Brush)Application.Current.FindResource("TextMuted");
                item.Click += delegate
                {
                    if (missing && !CreateEmptyFile(path)) return;
                    OpenAiFile(path);
                };
                menu.Items.Add(item);
            }
        }

        /// <summary>
        /// Claude が読むファイルを開く（2026-11-08）。.md は Tsuzuri で、添付フォルダを作らずに開く（Attachments.MarkBare）。
        /// .json などはメモ帳で開く。すでに添付フォルダのある文書は、ふつうに開く。
        /// </summary>
        private static void OpenAiFile(string path)
        {
            if (!IsMarkdown(path))
            {
                OpenInNotepad(path);
                return;
            }

            if (!Directory.Exists(Attachments.FolderOf(path))) Attachments.MarkBare(path);
            // エディタで開く（しまっていれば出す・画面が無ければ作る。2026-12-08。組み替えの 1d）
            WithEditor(editor => editor.OpenFileThen(path, (window, document) =>
            {
                window.GoToAnchor(document, null);
                window.BringEditorForward();
            }), _sessionsWindow);   // エディタが隠れていれば、セッションの切り替えのウィンドウの場所に出す（別のウィンドウを増やさない。2026-12-08。利用者の判断）
        }

        /// <summary>空のファイルを作る（無い CLAUDE.md を押したとき）。作れなければ知らせて false。</summary>
        private static bool CreateEmptyFile(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                SafeFile.CreateNew(path, new byte[0]);   // あれば触れない（確かめてから置くまでの間にできたものも上書きしない。2026-12-09 のレビュー）
                return true;
            }
            catch (Exception ex)
            {
                EditorStatus("作れませんでした: " + path + "（" + ex.Message + "）");
                return false;
            }
        }

        private static void OpenInNotepad(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo("notepad.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                EditorStatus("開けませんでした: " + ex.Message);
            }
        }

        /// <summary>
        /// 話しかけるたびに Claude に渡す今の状態（2026-11-22 に組み直した。2026-12-08 の組み替えの 3 で、AI の会話をセッションの切り替えのウィンドウに一本化し、1つにまとめた）。
        /// ・話題の文書は、前に出ているエディタの画面（隠れていても）で見ている文書。「ファイル」「見ているページ」「カーソル」「まず読む範囲」の呼び名で書く（指示はこの呼び名で決まりを書いている）。
        ///   会話ごとのカーソルの固定はやめた（利用者の判断）
        /// ・話題の文書の種類・添付フォルダ・変更の履歴の git・図の念押しは、話題の文書について書く
        /// </summary>
        /// <param name="tab">話しかけてきた会話。分からなければ null（作業フォルダ・プロジェクトフォルダは書かない）。</param>
        private static string BuildAiContext(string note, AiTab tab)
        {
            var text = new StringBuilder();
            text.Append("[Tsuzuri の今の状態 ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("]\n");
            if (!string.IsNullOrEmpty(note)) text.Append(note).Append('\n');

            AppendScreenContext(text, tab);   // 利用者に今何が見えているか（2026-11-27。見えているかの話はこの段だけに書く）
            if (tab == null)
                text.Append("（どの会話からの頼みか分からなかったので、この会話の作業フォルダとプロジェクトフォルダは渡せていない。前の頼みでプロジェクトフォルダがあったなら、それが今も続いているかは分からない。読む・書く前に利用者に確かめる）\n");
            else if (AiGuard.IsGuarded(AppSessionWorkFolder(tab)))
                text.Append("作業フォルダ（この会話の claude を起動したフォルダ）: AI に渡さない場所（この会話の claude はそこで起動しているが、中を読まない・書かない・そこでコマンドを動かさない。場所を口にしない）\n");
            else
                text.Append("作業フォルダ（この会話の claude を起動したフォルダ）: ").Append(NetDrive.ToDriveFor(tab.Id, AppSessionWorkFolder(tab)))
                    .Append(string.Equals(AppSessionWorkFolder(tab), AppSessionFolder(), StringComparison.OrdinalIgnoreCase) ? "（どの文書の場所でもない）\n"
                        : !string.IsNullOrEmpty(tab.Project) && string.Equals(AppSessionWorkFolder(tab).TrimEnd('\\'), tab.Project.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? "（プロジェクトフォルダ。利用者が選び、そこで起動した）\n"
                        : "（前に作ったときのフォルダで続きから起動した）\n");
            AppendAiDrive(text, tab);
            AppendAiProject(text, tab);   // この会話のプロジェクトフォルダ（MainWindow.AiProject.cs）

            var editor = Editor();   // 前に出ているエディタの画面（隠れていれば前の画面。無ければ null）
            var view = editor != null ? editor.Active : null;
            var hasView = view != null && view.Owner != null;
            var viewGuarded = hasView && AiGuard.IsGuarded(view.FilePath);

            PageDocument subject = null;   // 話題の文書（図の念押し・未保存の断りに使う）
            if (editor == null)
            {
                text.Append("エディタの窓が無いので、ファイルは開いていない。\n");
            }
            else if (!hasView)
            {
                text.Append("ファイルは開いていない。\n");
            }
            else if (viewGuarded)
            {
                // AI に渡さない場所の文書（2026-11-09。AiGuard）。場所・ページ・カーソルの行・選んだ文字を書かない。頼みそのものは送るので、ほかの話はできる
                text.Append("見ている文書は、利用者が AI に渡さないと決めた場所（目印 ").Append(AiGuard.MarkerName)
                    .Append(" のあるフォルダの中）にある。場所も中身も渡していない。尋ねたり探したりしない。\n");
            }
            else
            {
                subject = view.Owner;
                AppendDocumentFacts(text, subject);
                int first, last;
                bool toEnd;
                var ranged = subject.LineRangeOf(view.PageId, out first, out last, out toEnd);
                var line = view.TextArea.Caret.Line;
                AppendPageAndCursor(text, ranged, first, last, toEnd, PageLabel(view), line,
                    ": " + view.Document.GetText(view.Document.GetLineByNumber(line)));

                // 選んでいる文字はいつも渡す（何を指すかは指示の表が最後に触ったウィンドウで決める）
                var selected = view.SimpleSelectedText;
                if (!string.IsNullOrEmpty(selected.Trim()))
                    text.Append("選んでいる文字:\n").Append(AiText.Fenced(selected.Replace("\r\n", "\n")));
            }

            if (hasView)
            {
                // AI に渡さない文書のページは題を伏せる（2026-11-15。右に開いていると、その題が渡っていた）
                text.Append("開いているページの並び（左から）: ")
                    .Append(string.Join(" > ", editor._stack.Select(page => AiGuard.IsGuarded(page.FilePath) ? "（AI に渡さない文書）" : PageLabel(page)).ToArray())).Append('\n');
            }

            // 全部の画面の、エディタで保存していない文書（同じ文書を2つの画面で開いていても1行に）
            var unsaved = new StringBuilder();
            foreach (var window in OpenWindows) window.AppendUnsaved(unsaved, subject);
            foreach (var line in unsaved.ToString().Split('\n').Where(line => line.Length > 0).Distinct()) text.Append(line).Append('\n');
            if (editor != null) editor.AppendOtherDocuments(text, hasView && !viewGuarded ? view.Owner : null);
            AppendCalendarContext(text);  // カレンダーを開いていれば、出している週・選んでいる日（2026-11-21）
            AppendDrawingContext(text, tab == null);   // 図エディタを出していれば、図のファイル・選んでいる図形（2026-11-23。MainWindow.Drawing.cs）
            PdfHost.AppendPdfContext(text);   // PDF ビューワーで開いている PDF（見えているタブのファイル・ページ・選んでいる文字・囲んだ範囲。2026-12-16。PdfHost.cs）
            ComAccess.AppendComContext(text, AppAi.Key, TalkOf(tab));   // COM（Excel・Outlook）のオン・オフと、オンなら開いているブック・Outlook・作業ファイル（2026-12-10。Office/ComAccess.cs）
            AppendMailContext(text);   // 自前のメーラーの AI に渡すアカウント・開いているフォルダ・選んだメール（2026-11-29。MainWindow.Mail.cs）
            AppendMailFiles(text, tab);   // この会話のメーラーの下書きの作業ファイル
            AppendSessionShellsContext(text);   // 共通ターミナル（つまみの「共通ターミナル」のウィンドウに並ぶもの。MainWindow.SessionShells.cs）
            WatchHost.AppendScreenGrantContext(text, tab != null ? tab.Id : null);   // 画面を見る（利用者が許している間だけ。Capture/WatchHost.Grant.cs）
            BrowserHost.AppendBrowserContext(text);   // つまみのブラウザ（出しているときだけ。任せていなければ場所も題も書かない。Web/BrowserHost.cs）
            MeshHost.AppendMeshContext(text, tab != null ? tab.Id : null);   // MeshCentral の端末（利用者が許している間だけ。Remote/MeshHost.cs）
            AppendNotesContext(text, tab);   // 付箋と要約（この会話のターミナルの付箋のフォルダと一覧・ほかのターミナルの付箋。MainWindow.Notes.cs）

            // 図の頼みは、最初の指示に書くだけでは罫線で描かれた（2026-11-01）。話しかけるたびに1行だけ念を押す（書き方そのものは渡さない）。
            // 形は決め打ちせず、指定が無ければ利用者に尋ねさせる（2026-11-01）。話題の文書で決める（2026-11-22）
            // 図エディタで図を開いていても、最後に触ったのがほかのウィンドウなら、どちらの図か分からなければ尋ねる（2026-12-04 のレビュー。図エディタは本文を覆わなくなった）
            if (_drawing != null && tab != null && LastTouchedLabel() != "図エディタ")
                text.Append(_drawing.ForCompose
                    ? "図エディタで見えている図は、メールを書く画面のメールの本文の図（AI からは書き換えられない。最後に触ったウィンドウは図エディタではない）。\n"
                    : "図エディタで図を開いている（最後に触ったウィンドウは図エディタではない）。断りの無い図の頼みが、図エディタの図のことか話題の文書の図のことか分からなければ尋ねる。\n");
            if (_drawing != null && tab != null && LastTouchedLabel() == "図エディタ" && !AiGuard.IsGuarded(_drawing.JsonPath) && !DrawingNoteGone(_drawing))
            {
                // 最後に触ったのが図エディタなら、図の頼みは図エディタの図に描かせる（2026-11-23。形を尋ねさせない）。
                // どの会話か分からないときは、ふだんの念押しのまま
                text.Append("断りの無い図を描く・足す・直す頼みは、形を尋ねずに、上の「図エディタ」の段の「図のファイル」の .json を書き換える（新しい .json は作らない。書き方は ")
                    .Append(AiDrawingFormat).Append("。形（罫線・Mermaid）や、ほかの文書・ほかの図をはっきり指していれば、それに従う。「図エディタで描いて」が形の指定か開いている図のことか分からなければ（特に「新しい図を描いて」のように新しく作る頼みなら）尋ねる。タブの名前（「新しい図 1」など）を指しているとはっきりしていれば、そのタブの図）");
                text.Append(_drawing.FileIsCurrent ? "。\n" : "。ただし段に「今の図を書けていない」とあるので、直す前に利用者に確かめる。\n");
            }
            else if (subject != null)
            {
                // メールを書く画面を出している間（2026-11-29）は、メールの図のつもりの頼みが下の文書に描かれないよう、先に念を押す
                if (ComposeOpen)
                    text.Append("メールを書く画面を出している。図の頼みがメールの図のつもりか、話題の文書の図のつもりか分からなければ尋ねる")
                        .Append(_drawing != null && _drawing.ForCompose
                            ? "（図エディタで見えている図はメールの本文に入れた図で、AI に渡さない場所にあるので書き換えられない。直すのは利用者が図エディタで。新しく描くなら、「図エディタ」の段で見えている図が「新しく描いている図」ならそれに描き、そうでなければ利用者に書く画面の「図を足す」で新しい図を開いてもらう）。\n"
                            : "（メールの本文に入れた図は、書く画面の作業用のフォルダ（AI に渡さない場所）にあるので、AI からは直せない。新しく描くなら、「図エディタ」の段で見えている図が「新しく描いている図」ならそれに描き、そうでなければ利用者に書く画面の「図を足す」で新しい図を開いてもらう）。\n");
                if (subject.IsPlain)
                    text.Append("話題の文書はテキストファイルなので、話題の文書に書く図は、頼まれても罫線で書く（話題の文書では図エディタ・Mermaid は使えない。形を言って頼まれても罫線にし、そのことを伝える。罫線の図をコードブロック ``` で囲まない。この行は話題の文書に書く図だけの決まりで、ほかのファイルを場所で指して頼まれた図は、決まりのファイル「図を描く」のとおりにする）。\n");
                else if (Attachments.IsBare(subject.FilePath))
                    text.Append("新しく図を頼まれて形の指定が無ければ、描く前に、罫線・Mermaid のどちらで描くかを尋ねる（話題の文書に図エディタの図は置けない。この行は話題の文書に書く図だけの決まりで、ほかのファイルを場所で指して頼まれた図は、決まりのファイル「図を描く」のとおりにする）。\n");
                else
                    text.Append("新しく図を頼まれて形の指定が無ければ、描く前に、図エディタ・罫線・Mermaid のどれで描くかを尋ねる（図エディタに決まったら、描く前に ")
                        .Append(AiDrawingFormat).Append(" を読む。図は話題の文書の添付フォルダに置く）。\n");
            }

            text.Append(AiRulesReminder);
            return text.ToString();
        }

        /// <summary>セッションの切り替えの下の段に出す、渡した状態の一言（話題の文書・ページ・カーソルの行。無ければその旨）。</summary>
        private static string ContextSummaryPart()
        {
            var editor = Editor();
            var view = editor != null ? editor.Active : null;
            if (view == null || view.Owner == null) return "ファイルを開いていません";
            if (AiGuard.IsGuarded(view.FilePath)) return "AI に渡さない文書（" + AiGuard.MarkerName + " のあるフォルダ）";
            var selected = !string.IsNullOrEmpty(view.SimpleSelectedText.Trim());
            return Path.GetFileName(view.FilePath) + " › " + PageLabel(view) + "  " + view.TextArea.Caret.Line + " 行目" + (selected ? "（選択あり）" : string.Empty);
        }

        /// <summary>今の状態の終わりの念押し（決まりのファイルを読ませる。2026-12-07）。</summary>
        private const string AiRulesReminder = "（エディタの文書（「ファイル」「ほかに開いている文書」の行の文書）・Tsuzuri のメーラー・Outlook・Excel・カレンダー・図エディタ・PDF・共通ターミナル・画面を見る・ブラウザ・付箋の段のものを扱う前と、それらや SSH・Mattermost・通信の解析・MeshCentral・新しい図・Tsuzuri の画面やウィンドウの話を頼まれたとき、「これ」「ここ」など何を指すかを言わない頼みを今の状態で解くときは、この会話でまだ読んでいなければ、基本の指示の「決まりのファイル」に並べたそのファイルを読む。開発の頼みなど、今の状態のものを使わない頼みなら、読まなくてよい（「これ」「ここ」など何を指すかを言わない頼みは、開発の話の続きでも、基本の指示の「決まりのファイル」の「画面の作りと呼び名」のただし書きのとおり。「最後に触ったウィンドウ:」の行の終わりが「触っていない」でなければ読む）。画面を見るの段は「画面の見張り（録画）」の決まりのファイル）\n";

        /// <summary>
        /// 割り当てたドライブで起動した会話に、そのドライブが何かを伝える行（2026-12-15。NetDrive）。作業フォルダ・プロジェクトフォルダの行はドライブのパスで書くが、
        /// ほかの行（ファイル・ほかに開いている文書など）はネットワークのパスのままなので、同じ場所だと分かるように書く（書き換える前の確かめで、字が違うだけで別の場所と見ないように）。
        /// 作業フォルダが AI に渡さない場所のときは書かない（共有の名前から場所を推し量れる）。
        /// </summary>
        private static void AppendAiDrive(StringBuilder text, AiTab tab)
        {
            NetDriveMap drive;
            if (tab == null || !NetDrive.MapFor(tab.Id, out drive)) return;
            if (AiGuard.IsGuarded(AppSessionWorkFolder(tab))) return;
            text.Append("ドライブ ").Append(drive.Letter).Append(":（この会話の claude を起動したドライブ）: ネットワークの共有 ").Append(drive.Root).Append(" を割り当てたもの。")
                .Append(drive.Letter).Append(@":\… と ").Append(drive.Root).Append(@"\… は同じ場所（").Append(drive.Letter).Append(@":\a\b は ").Append(drive.Root).Append(@"\a\b）。")
                .Append("今の状態のほかの行（「ファイル」「ほかに開いている文書」など）は ").Append(drive.Root).Append(@"\… の形で書いてあるので、ファイルを書き換える前の確かめなど、場所を照らし合わせるときは、字の形が違っても同じファイルとして扱う。")
                .Append("コマンドとファイルのパスは ").Append(drive.Letter).Append(": の形で書く。この割り当てを外さない・割り当て直さない（net use・subst など）。\n");
        }

        /// <summary>その会話を起動したフォルダ（覚えていればそれ、無ければ AppSessionFolder）。</summary>
        private static string AppSessionWorkFolder(AiTab tab)
        {
            if (tab != null && !string.IsNullOrEmpty(tab.LaunchFolder)) return tab.LaunchFolder;
            return tab != null && !string.IsNullOrEmpty(tab.Folder) ? tab.Folder : AppSessionFolder();
        }

        /// <summary>セッションの切り替えの会話の作業フォルダ（%LOCALAPPDATA%\Tsuzuri\ai-app。無ければ作る。作れなければ利用者のフォルダ）。</summary>
        private static string AppSessionFolder()
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "ai-app");
            try
            {
                Directory.CreateDirectory(folder);
                return folder;
            }
            catch (Exception)
            {
                return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
        }

        /// <summary>話題の文書の「ファイル」「種類」か「添付フォルダ」「変更の履歴の git」の行。</summary>
        private static void AppendDocumentFacts(StringBuilder text, PageDocument document)
        {
            text.Append("ファイル: ").Append(document.FilePath).Append('\n');
            if (document.IsPlain)
                text.Append("種類: テキストファイル（Markdown ではない。エディタは飾らずにそのまま出す。文字コード ").Append(document.EncodingName)
                    .Append("。読み書きはこの文字コードのまま。見出し・リンク・図などの Markdown の書き方や、ページの印を足さない）\n");
            else if (Attachments.IsBare(document.FilePath))
                text.Append("添付フォルダ: なし（添付フォルダを作らずに開いた文書（セッションの切り替えのウィンドウの「ファイル ▾」の一覧などから）。画像・図エディタの図は置けない。フォルダを作らない）\n");
            else
                text.Append("添付フォルダ（画像・図を置く）: ").Append(Attachments.FolderOf(document.FilePath)).Append('\n');

            // ファイル名を付けない（2026-11-03）。この記録に入っているのはこの文書の .md だけなので、付けなくても同じものが出る。
            // 付けると、名前を変える前の記録が出ない。--follow を付けても、大文字小文字だけの変更（TODO.md → todo.md）は Windows の git が辿れなかった。
            var history = DocumentHistory.GitDirOf(document.FilePath);
            if (Directory.Exists(history))
                text.Append("変更の履歴の git: ").Append(history).Append('\n');
        }

        /// <summary>
        /// 話題の「見ているページ」「カーソル」「まず読む範囲」の行。
        /// ページの範囲は終わりまで書く（2026-11-01。「このページに書いて」で、ファイルの末尾（最後のページ）に足さないように）。
        /// </summary>
        /// <param name="cursorTail">カーソルの行のあとに続ける文字（「: 行の文字」か、見つからなかった断り）。</param>
        private static void AppendPageAndCursor(StringBuilder text, bool ranged, int first, int last, bool toEnd, string pageLabel, int line, string cursorTail)
        {
            text.Append("見ているページ: ").Append(pageLabel);
            if (ranged)
            {
                text.Append("（中身はファイルの ").Append(first).Append("〜").Append(last).Append(" 行目");
                text.Append(toEnd ? "。ファイルの末尾まで" : "。" + (last + 1) + " 行目からは別のページ").Append('）');
            }
            text.Append('\n');

            text.Append("カーソル: ページの ").Append(line).Append(" 行目");
            if (ranged) text.Append("（ファイルの ").Append(first - 1 + line).Append(" 行目）");
            text.Append(cursorTail).Append('\n');
            if (!ranged)
                text.Append("（このページの範囲をファイルの行で数えられなかった。行番号はページの中のもの。範囲は `<!--page: ID-->` の行を Grep で探して決める）\n");

            // まず読む範囲（2026-11-13）。何も言わないと Claude は先頭から 2000 行読むことがあり、数万行の文書では会話がすぐ埋まる。
            // カーソルの前後をページの範囲の中で渡す。ページが短ければページ全体。絶対ではなく、足りなければ広げさせる。
            if (!ranged || first <= 0) return;
            var at = first - 1 + line;
            int from = first, to = last;
            if (last - first + 1 > ReadAroundLines * 2)
            {
                from = Math.Max(first, at - ReadAroundLines);
                to = Math.Min(last, at + ReadAroundLines);
            }
            text.Append("まず読む範囲: ファイルの ").Append(from).Append("〜").Append(to).Append(" 行目（Read の offset ").Append(from)
                .Append("・limit ").Append(to - from + 1).Append("）。先頭から読まない。足りなければ広げる\n");
        }

        /// <summary>メーラー（「メール」の一覧）が見えているか（ウィンドウを出していても、メールを書く画面・写しを見る画面・大きく見る画面を2つ並べていれば見えていない）。</summary>
        private static bool MailVisible
        {
            get { return MailOpen && _mailPanes.Count < 2; }
        }

        /// <summary>最後に触ったウィンドウの、AI に渡す呼び名（指示の表の行の名前とそろえる）。出していないウィンドウなら、エディタ。</summary>
        private static string LastTouchedLabel()
        {
            switch (AppCore.LastTouchedApp)
            {
                case "mail": return MailOpen ? "Tsuzuri のメーラー" : "エディタ";
                case "calendar": return CalendarOnTop ? "カレンダー" : "エディタ";
                case "launcher": return LauncherShown ? "ランチャー" : "エディタ";
                case "drawing": return DrawingShown ? "図エディタ" : "エディタ";
                case "pdf": return PdfHost.PdfShown ? "PDF ビューワー" : "エディタ";
                default: return "エディタ";
            }
        }

        /// <summary>
        /// 今の状態の「開いているウィンドウ」の段（2026-12-04。利用者の判断: つまみで出すものは、押すと最初から独立したウィンドウで開き、エディタの画面とは結びつけず、
        /// 開いているアプリの情報として渡す。カレンダーとメーラーを開いたまま、両方をまたいだ頼みもできるように）。前は「見えているもの」の段（本文の場所に見えている1つ）。
        /// エディタ（出しているか・しまっているか・窓が無いか。2026-12-08）と、つまみで出すウィンドウそれぞれを出しているか・その中で何が見えているか、最後に触ったウィンドウ（「これ」などを解く表の行）を書く。
        /// どのウィンドウもアプリに1つなので、どの画面・どの会話にも同じに書く。
        /// </summary>
        /// <param name="tab">話しかけてきた会話（前の頼みのあとでウィンドウを触ったかを書く）。分からなければ null。</param>
        private static void AppendScreenContext(StringBuilder text, AiTab tab)
        {
            text.Append("開いているウィンドウ: エディタ（" + EditorShownLabel()
                + (OpenWindows.Count == 0 ? "。エディタの文書は渡していない" : "。エディタの文書の情報は、前に出ているエディタの画面（隠れていれば前の画面）のものをいつも渡す。何を指すかは下の「最後に触ったウィンドウ」で決める")
                + "）。つまみで出す独立したウィンドウ（出していても、しまっている（最小化）こともある）:\n");

            // Tsuzuri のメーラー
            text.Append("- Tsuzuri のメーラー: ");
            if (!MailOpen) text.Append("出していない（「メール」の一覧は見えていない）");
            else if (_mailPanes.Count == 0) text.Append("出している（「メール」の一覧が見えている。ウィンドウの中で最後に触ったのは「メール」の一覧）");
            else
            {
                // 2026-12-07 から、書く画面・見る画面は左右に2つまで並ぶ（1つ目は右半分で、左半分は一覧のまま。2つ目は左半分で、一覧は隠れる）
                text.Append("出している。ウィンドウの右半分に").Append(MailPaneFacts(_mailPanes[0])).Append("を出し、左半分")
                    .Append(_mailPanes.Count > 1 ? "に" + MailPaneFacts(_mailPanes[1]) + "を出している（「メール」の一覧は見えていない）" : "は「メール」の一覧が見えている");
                var touched = _mailPanes.Contains(_mailTouched) ? _mailTouched : null;
                text.Append("。ウィンドウの中で最後に触ったのは")
                    .Append(touched == null ? "「メール」の一覧" : (touched == _mailPanes[0] ? "右半分の" : "左半分の") + MailPaneName(touched));
            }
            text.Append("\n");

            // カレンダー
            text.Append("- カレンダー: ").Append(CalendarOnTop ? "出している（中身は「カレンダー」の段）" : "出していない").Append("\n");

            // 図エディタ
            text.Append("- 図エディタ: ").Append(!DrawingShown ? "出していない" : _drawing != null ? "出している（図をタブで " + _drawings.Count + " 個開いている。中身は「図エディタ」の段）" : "出している（図は開いていない）").Append("\n");

            // PDF ビューワー（2026-12-16。PdfHost.cs）
            PdfHost.AppendPdfWindowLine(text);

            // ランチャー
            AppendAiAppWindows(text);

            text.Append("「メール」の一覧で選んだもの（Tsuzuri のメーラー）は、AI に渡すアカウントのものだけ下の「Tsuzuri のメーラー」「Tsuzuri のメーラーで選んだメール」の段に、ウィンドウを出していなくても選んだまま書く。\n");
            text.Append("最後に触ったウィンドウ: ").Append(LastTouchedLabel())
                .Append("（利用者がこの会話で話しかける前に、最後に前に出した・押した・打ったウィンドウ。何を指すかを言わない呼び名は、決まりのファイル「画面の作りと呼び名」の表のこの行で解く。開発の話の続きで、直前のコードなどを指すと一つに決まるときは、基本の指示の「決まりのファイル」の「画面の作りと呼び名」に書いたとおり")
                .Append("）。").Append(TouchedSincePrompt(tab)).Append("\n");
        }

        /// <summary>
        /// この会話の前の頼みのあとで、利用者が Tsuzuri のウィンドウ（最後に触ったウィンドウに数えるもの）を触ったか（2026-12-15。別のスレッドのレビュー）。
        /// 開発の話の続きの「これ直して」が、直前のコードのことか画面で選んだもののことかを、Claude がこの行で決める（前は「選んでいる文字」の行の有無だけで決め、
        /// 図やカレンダーに切り替えて選んだものを見落とし、前から選んだままの文字では尋ねていた）。言い方は指示・決まりのファイル（rules-screen.md）が引く「触った」「触っていない」「分からない」。
        /// </summary>
        private static string TouchedSincePrompt(AiTab tab)
        {
            // 値（「触った」「触っていない」「分からない」）は、ほかの字と紛れないよう「:」のあとに置く（2026-12-15 の見直し）
            const string head = "この会話の前の頼みのあとで、利用者が Tsuzuri のウィンドウ（エディタ・Tsuzuri のメーラー・カレンダー・ランチャー・図エディタ・PDF ビューワー）を押した・そこで打ったか: ";
            if (tab == null) return head + "分からない（どの会話からの頼みか分からなかった）";
            if (tab.PromptedAt == DateTime.MinValue) return head + "分からない（Tsuzuri がこの会話の頼みを受けるのは、会話を出してから初めて）";
            return head + (AppCore.LastTouchedAt > tab.PromptedAt ? "触った" : "触っていない");
        }

        /// <summary>セッションの切り替えの会話の「開いているウィンドウ」の段の、エディタの様子（2026-12-08。組み替えの 1d。エディタもしまえる・閉じられる）。</summary>
        private static string EditorShownLabel()
        {
            if (FrontWindow() != null) return "出している（しまっている（最小化）こともある）";
            if (OpenWindows.Count > 0) return "隠れている（文書は開いたまま。つまみで出せる）";
            return "窓が無い（つまみで出すと、前回のファイルで開く）";
        }

        /// <summary>メーラーのウィンドウの中の書く画面・見る画面の呼び名（指示の表の行の名前とそろえる）。</summary>
        private static string MailPaneName(object pane)
        {
            if (pane is ComposeSession) return "メールを書く画面";
            return ((SavedMailSession)pane).Server != null ? "メールを大きく見る画面" : "メールの写しを見る画面";
        }

        /// <summary>「開いているウィンドウ」の段の、書く画面・見る画面1つの中身（呼び名と、どのメールか）。</summary>
        private static string MailPaneFacts(object pane)
        {
            if (pane is ComposeSession)
                return "メールを書く画面（書いているメールの宛先・件名・本文はここには書いていない。読めるか・直せるかは「Tsuzuri のメーラー」の段）";
            var saved = (SavedMailSession)pane;
            var large = saved.Server;
            if (large != null)
                return "メールを大きく見る画面（利用者が一覧でメールをダブルクリックして出した、サーバーのメール。見えているのはそのメールの件名・差出人・宛先・メールの本文。"
                       + (MailAccountForAi(large.Account)
                           ? "そのメールは、アカウント「" + large.Account + "」・フォルダ「" + large.Folder + "」・ID " + Tsuzuri.Mail.MailAi.IdOf(large.Validity, large.Uid) + "。アカウント・フォルダ・ID のほか（差出人・宛先・件名・メールの本文）は AI に渡していない。中身が要れば、このアカウント・フォルダ・ID で読む）"
                           : "AI に渡さないアカウントのメールなので、どのメールかも中身も渡していない）");
            var savedPath = saved.View.FilePath;
            return "メールの写しを見る画面（カレンダーに登録したメールの、登録したときの写し。サーバーのメールではない。見えているのは写しのメールの件名・差出人・宛先・メールの本文。"
                   + (AiGuard.IsGuarded(savedPath) ? "写しのファイルは AI に渡さない場所にあるので、場所も中身も渡していない）"
                       : !MailAccountForAi(saved.Account) ? "写しは AI に渡さないアカウントのメール（か、どのアカウントのメールか分からない）なので、場所も中身も渡していない）"
                       : ScheduleMailText(savedPath) == null ? "写しを文字にできなかったので、場所も中身も渡していない）"
                       : "写しのファイル: " + ScheduleMailText(savedPath) + "）");
        }

        /// <summary>「開いているウィンドウ」の段のランチャーの行。出していればファイラーで見ているフォルダ（AI に渡さない場所なら場所は書かない）。</summary>
        private static void AppendAiAppWindows(StringBuilder text)
        {
            text.Append("- ランチャー: ");
            if (!LauncherShown)
            {
                text.Append("出していない（ファイラーで見ているフォルダは無い）\n");
                return;
            }
            // ファイラーは左右 2 つの列（2026-12-16）。「ファイラーのフォルダ」は最後に触った列のもの。もう片方の列のフォルダも同じ行に書く
            var folder = _filer != null ? _filer.Folder : null;
            var other = _filer == null ? null : _filer == _filerLeft ? _filerRight : _filerLeft;
            var otherFolder = other != null ? other.Folder : null;
            var side = _filer == _filerRight ? "右の列" : "左の列";
            var otherSide = _filer == _filerRight ? "左の列" : "右の列";
            text.Append("出している（ランチャーとファイラー。ファイラーは左右 2 つの列。ランチャーのマス・ファイラーで選んでいるものは渡していない）。");
            if (string.IsNullOrEmpty(folder)) text.Append("ファイラーで見ているフォルダは分からない");
            else if (AiGuard.IsGuarded(folder)) text.Append("ファイラーで見ているフォルダ（利用者が最後に触った").Append(side).Append("）は AI に渡さない場所なので、場所は渡していない（推し量ったり探したりしない）");
            else text.Append("ファイラーで見ているフォルダ（ファイラーのフォルダ。利用者が最後に触った").Append(side).Append("のもの。プロジェクトフォルダではない）: ").Append(folder);
            text.Append("。もう片方の列（").Append(otherSide).Append("）で見ているフォルダ");
            if (string.IsNullOrEmpty(otherFolder)) text.Append("は分からない\n");
            else if (AiGuard.IsGuarded(otherFolder)) text.Append("は AI に渡さない場所なので、場所は渡していない（推し量ったり探したりしない）\n");
            else if (string.Equals(otherFolder, folder, StringComparison.OrdinalIgnoreCase)) text.Append("も同じ\n");
            else text.Append("（プロジェクトフォルダではない）: ").Append(otherFolder).Append("\n");
        }

        /// <summary>
        /// 保存できていない編集がある文書の断り（2026-11-22。前は「この文書は書き換えず」とだけ書き、どの文書かが分からなかった）。
        /// この画面の文書と話題の文書のうち、未保存のものを名前で書く。閉じていないコードブロックで保存できないなら、その理由も書く。
        /// ほかの画面の文書は「ほかに開いている文書」の行に書く（AppendOtherDocuments）。
        /// </summary>
        private void AppendUnsaved(StringBuilder text, PageDocument subject)
        {
            var documents = _stack.Select(view => view.Owner).Where(owner => owner != null).Distinct().ToList();
            if (subject != null && !documents.Contains(subject)) documents.Add(subject);

            foreach (var document in documents)
            {
                if (AiGuard.IsGuarded(document.FilePath)) continue;
                if (!document.IsDirty)
                {
                    // 外で書き換わったのに読み直せていない（2026-11-22。閉じていないコードブロックのあとにページの印を書かれた等）。行番号は古い
                    var stale = StaleReason(document);
                    if (stale != null && subject != null && !ReferenceEquals(document, subject) && SamePath(document.FilePath, subject.FilePath))
                    {
                        // 話題の文書と同じファイルを、ほかのエディタの画面が別に開いていて、そちらが古い
                        text.Append("ほかのエディタの画面に開いているこの文書の中身は、ファイルが外で書き換わる前のまま: ").Append(document.FilePath)
                            .Append("（その画面の中身の行番号は書き換わる前のもの。今の状態の「見ているページ」「カーソル」「まず読む範囲」は、前に出ているエディタの画面のもの）\n");
                    }
                    else if (stale != null)
                        text.Append("ファイルが外で書き換わったのに、エディタの中身は書き換わる前のままの文書: ").Append(document.FilePath)
                            .Append("（今の状態に書いたこの文書のページの範囲・行番号は、書き換わる前のもの。`<!--page: ID-->` の行を Grep で探して範囲を決め直す。読み直していないわけ: ")
                            .Append(stale).Append("）\n");
                    continue;
                }

                string unclosed = null;
                try
                {
                    unclosed = document.UnclosedFence();
                }
                catch (Exception)
                {
                }

                text.Append("エディタに保存できていない編集がある文書: ").Append(document.FilePath).Append("（この文書は書き換えない。");
                if (unclosed != null)
                    text.Append("この文書には閉じていないコードブロックがあるため、エディタが保存を断っている。利用者がそのコードブロックを閉じるまで保存できないので、「保存して」とは頼まず、閉じるよう伝える。エディタの知らせ: ")
                        .Append("「").Append(unclosed.TrimEnd('。')).Append("」。");
                else
                    text.Append("先にエディタで保存してもらうよう利用者に頼む。");
                text.Append("ファイルの中身はエディタの画面より古く、今の状態に書いたこの文書の行番号もファイルと合わない）\n");
            }
        }

        /// <summary>未保存の編集は無いのに、ファイルが外で書き換わっていて、読み直すと失敗するなら、そのわけ。読み直せる・変わっていないなら null。</summary>
        private static string StaleReason(PageDocument document)
        {
            try
            {
                if (!document.IsChangedOnDisk || !File.Exists(document.FilePath)) return null;
                PageDocument.Load(document.FilePath);
                return "まだ読み直していない（ダイアログを出していたなど。落ち着いたら読み直す）";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>
        /// 見ている文書のほかに開いている文書を、今の状態に足す（2026-11-13）。この画面で右に開いた別の文書・ほかの画面の文書。
        /// 「A の文書について」と話しても通じるように。場所と、その画面で見ているページ、保存できていない編集があるかを書く。
        /// AI に渡さない場所（AiGuard）の文書は書かない（あることも書かない）。
        /// </summary>
        /// <param name="current">見ている文書。無ければ null。</param>
        private void AppendOtherDocuments(StringBuilder text, PageDocument current)
        {
            var lines = new List<string>();
            var listed = new List<string>();
            if (current != null && !string.IsNullOrEmpty(current.FilePath)) listed.Add(current.FilePath);

            Func<string, bool> fresh = path =>
            {
                if (string.IsNullOrEmpty(path) || AiGuard.IsGuarded(path)) return false;
                if (listed.Any(seen => SamePath(seen, path))) return false;
                listed.Add(path);
                return true;
            };

            for (var i = 0; i < OpenWindows.Count; i++)
            {
                var window = OpenWindows[i];
                // タブの名前は一番左の文書の題。それが AI に渡さない文書なら出さない（2026-11-15）
                var where = ReferenceEquals(window, this) ? "話題の文書のある画面"
                    : window._stack.Count > 0 && AiGuard.IsGuarded(window._stack[0].FilePath) ? "画面 " + (i + 1)
                    : "画面 " + (i + 1) + "（タブ「" + window.WindowLabel(false) + "」）";
                var shown = window.Active;
                foreach (var group in window._stack.Where(view => view.Owner != null).GroupBy(view => view.Owner))
                {
                    var first = group.First();
                    if (!fresh(first.FilePath)) continue;

                    var line = new StringBuilder("- ").Append(where).Append(": ");
                    var link = window.WordPressLinkOf(first);
                    line.Append(link != null ? "WordPress の記事「" + first.Title + "」の一時ファイル " : string.Empty).Append(first.FilePath);
                    if (shown != null && ReferenceEquals(shown.Owner, group.Key))
                        line.Append("（その画面で見ているページ: ").Append(PageLabel(shown)).Append("）");
                    if (group.Any(view => view.IsDirty))
                        line.Append("（エディタに保存できていない編集がある。書き換えない）");
                    lines.Add(line.ToString());
                }
            }

            if (lines.Count == 0) return;
            text.Append("ほかに開いている文書（利用者が名前やタブの名前で指したら、これのこと。中身はファイルを読む）:\n");
            foreach (var line in lines) text.Append(line).Append('\n');
        }

        /// <summary>今の状態の「まず読む範囲」で、カーソルの前後に何行ずつ取るか。ページがこの2倍より短ければページ全体。</summary>
        private const int ReadAroundLines = 100;

        private static string PageLabel(MarkdownView view)
        {
            var name = string.IsNullOrEmpty(view.PageId) ? "ルート" : view.PageId;
            return name + "「" + view.Title + "」" + (view.IsReadOnly ? "（ファイルから消えたページ）" : string.Empty);
        }

        private System.Windows.Threading.DispatcherTimer _reloadLater;

        /// <summary>書かれたばかりの文書が落ち着くころに、もう一度 ReloadChangedDocuments を呼ぶ（続けて頼まれたら、いちばん後の時刻に1回）。</summary>
        private void ReloadChangedDocumentsLater(TimeSpan wait)
        {
            if (_reloadLater == null)
            {
                _reloadLater = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher);
                _reloadLater.Tick += delegate
                {
                    _reloadLater.Stop();
                    if (OpenWindows.Contains(this)) ReloadChangedDocuments();   // 閉じた画面では何もしない
                };
            }
            _reloadLater.Stop();
            _reloadLater.Interval = wait + TimeSpan.FromMilliseconds(50);
            _reloadLater.Start();
        }

        /// <summary>
        /// 外で書き換わった文書を読み直す。フックの知らせと、エディタに戻ったとき（Activated）。
        /// 未保存の編集がある文書は読み直さない（読み直すとその編集が消える）。そのときは、保存の確かめ（外部変更で止まる）に任せて知らせる。
        /// 読み直して無くなったページを開いていれば、そのページから右を閉じる。
        /// </summary>
        /// <param name="wait">書かれたばかりの文書も、落ち着くのをここで待って読み直す（AI に渡す直前。渡す行番号を今の中身に合わせるため。画面は 1 秒ほど止まる）。</param>
        private void ReloadChangedDocuments(bool wait = false)
        {
            // ダイアログを出している間は読み直さない（2026-10-24）。ダイアログの最中にも知らせ（フック・Activated）は届くが、
            // そこで画面の並びや中身を変えると、ダイアログを出した操作が古い前提のまま進む
            // （開く位置がずれる・確認した一覧と違うページを消す等）。このアプリのダイアログはどれもこの窓が親なので、
            // 出ている間は Windows がこの窓を操作できなくする。それで見分ける。閉じてこの窓に戻ったとき（Activated）に読み直す。
            if (IsShowingDialog()) return;

            if (_calendar != null) _calendar.ReloadIfChanged();   // Claude が予定を書き換えたら出し直す（2026-11-21）
            if (LauncherShown) ReloadFilersIfChanged();   // ランチャーのウィンドウのファイラーの一覧も、フォルダの中身が変わっていれば読み直す（2026-11-24）
            if (ComAccess.ComOn) ExcelHost.RefreshExcelListSoon();   // 開いているブックの一覧も（2026-11-24。COM がオンのときだけ。Office/ExcelHost.cs）。続けて来る分は 1.5 秒まとめる（2026-11-26 のレビュー）
            foreach (var view in _stack) view.RecheckImages();      // 画像は、ここでだけ確かめ直す（スクロールでは確かめない。2026-11-23）
            ReloadDrawingIfChanged();   // 図エディタで開いている図を Claude などが書き換えたら、図エディタに読み込む（2026-11-23）

            var documents = _stack.Select(view => view.Owner).Where(owner => owner != null).Distinct().ToList();
            var reloaded = new List<PageDocument>();

            foreach (var document in documents)
            {
                bool changed;
                try
                {
                    changed = document.IsChangedOnDisk && File.Exists(document.FilePath);
                }
                catch (Exception)
                {
                    continue;   // 共有が一瞬見えない等。次のきっかけで確かめ直す
                }

                if (!changed) continue;

                if (document.IsDirty)
                {
                    Status("外で書き換えられましたが、未保存の編集があるため読み直していません: " + Path.GetFileName(document.FilePath));
                    continue;
                }

                // 書かれたばかりなら、落ち着くのをここで待たず（待つ間、画面が止まる）、落ち着くころにもう一度確かめる（2026-12-08 のレビュー。
                // 前は Reload の中で 1 秒ほど待ち、AI が文書を書くたびに入力と描画が止まった）。そのときに未保存の編集・ダイアログがあれば、上の決まりで読み直さない
                // AI に渡す直前（wait）は後回しにしない（2026-12-08 のレビュー。後回しにすると、古い行番号のまま渡る）
                var settling = wait ? TimeSpan.Zero : document.SettlingFor();
                if (settling > TimeSpan.Zero)
                {
                    ReloadChangedDocumentsLater(settling);
                    continue;
                }

                try
                {
                    document.Reload();
                    reloaded.Add(document);
                }
                catch (Exception ex)
                {
                    // 書いている途中を読んだ等。今の中身のまま、次のきっかけで読み直す。
                    Status("外での書き換えを読み直せませんでした: " + ex.Message);
                }
            }

            if (reloaded.Count == 0) return;

            // 無くなったページから右は閉じる。ルートはいつもあるので、先頭は残る。
            // 右には別のファイルのページもありうる。閉じるとそのファイルの未保存の編集が消えるので、そこにしか無い文書に
            // 未保存の編集があれば閉じない（KeepClosingDocuments。保存はしない）。2026-10-24 に、保存せずに閉じて別のファイルの編集が黙って消えたため。
            // 前は閉じる前に保存していたが、2026-10-25 に自動保存をやめた。
            var lost = _stack.FindIndex(view => reloaded.Contains(view.Owner) && !view.Owner.Contains(view.PageId));
            if (lost > 0 && KeepClosingDocuments(lost))
            {
                while (_stack.Count > lost) _stack.RemoveAt(_stack.Count - 1);
                if (!_stack.Contains(_focused)) _focused = _stack[_stack.Count - 1];
            }
            else
            {
                lost = -1;   // 閉じない。無くなったページは、打てば行き先の無いページの扱いになる（別名で書き出す）
            }

            // 出していないタブのページも入れ直す（同じ文書のタブ。中身が同じでも、元に戻すの履歴は捨てる決まり。ReloadFromOwner）
            foreach (var view in AllViews.ToList())
            {
                if (reloaded.Contains(view.Owner)) view.ReloadFromOwner();
            }

            if (lost > 0) RebuildStack(false);

            // 見出しの構成が同じなら、アウトラインの木は作り直さず行番号だけ合わせる（打ったときと同じ。2026-11-11）。
            // 前は読み直すたびに作り直していて、2万行・見出し千あまりの文書を Claude が書き換えるたびに、木を丸ごと作り直していた
            // （隠れた画面で起きると、次に前に出したときに配置と描画をまとめて払い、1 秒ほど止まって GC が 50 回走った）。
            RefreshOutline();
            UpdateChrome();

            Status("外での書き換えを読み直しました: " + string.Join("、", reloaded.Select(d => Path.GetFileName(d.FilePath)).ToArray()));
        }

        /// <summary>
        /// スタックの from から右を閉じてよいか。そこにしか無い文書に未保存の編集があれば閉じない（false）。
        /// 外からの知らせで動くので、尋ねもせず、勝手に保存もしない（2026-10-25。自動保存をやめた）。
        /// 閉じなかった無くなったページは、打てば行き先の無いページの扱いになる（別名で書き出す）。
        /// </summary>
        private bool KeepClosingDocuments(int from)
        {
            var staying = _stack.Take(from).Select(view => view.Owner).ToList();
            var unsaved = _stack.Skip(from).Select(view => view.Owner)
                .FirstOrDefault(owner => owner != null && owner.IsDirty && !staying.Contains(owner));
            if (unsaved == null) return true;

            Status("無くなったページを閉じると、保存していない「" + Path.GetFileName(unsaved.FilePath) + "」の編集も閉じるので、閉じずに残しました。");
            return false;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr window);
    }
}
