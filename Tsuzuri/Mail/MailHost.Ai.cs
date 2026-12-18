using System;
using System.Windows;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Tsuzuri.Mail;
using Tsuzuri.Office;

namespace Tsuzuri
{
    // MainWindow の一部: 自前のメーラーを AI に扱わせるつなぎ（2026-11-29。利用者の判断。SPEC 23章）。
    // 今の状態の「Tsuzuri のメーラー」「Tsuzuri のメーラーで選んだメール」「Tsuzuri のメーラーの作業ファイル」の段と、mail.ps1 の頼みに答える所（中身は Mail/MailAi.cs）。
    // 渡すのは、メールの設定で「AI に渡す」にしたアカウントのものだけ。渡さないアカウントは、名前も中身も書かない。
    internal static partial class MailHost
    {
        /// <summary>今の状態に書く、選んだメールの数の上限（超えた分は数だけ）。</summary>
        private const int MailsInContext = 20;

        private static MailAi _mailAi;   // アプリに1つ（2026-12-08。会話の受け持ちがエディタの画面とアプリの本体に分かれたので）

        /// <summary>mail.ps1 の頼みに答える（パイプのスレッドから。画面のスレッドは、書いているメールを読む・直すときだけ使う。設定は頼みのたびに mail.json から読む）。</summary>
        internal static string ServeMail(string request)
        {
            var ai = _mailAi;
            if (ai == null)
            {
                ai = new MailAi(AiFiles.Folder, () =>
                {
                    string store, problem;
                    bool missing;
                    var accounts = MailSettings.Load(out store, out missing, out problem);
                    return new MailAiSetup { Accounts = accounts, Store = store, Password = MailSettings.Password, Problem = problem };
                }, OutlookBridge.IsRunnable, UnpackForMail);
                // 書いているメールを読む・直す（2026-12-03。mail.ps1 -Compose・-ComposeSet。この画面の書く画面だけ）
                // 画面のスレッドを待つのは 20 秒まで（その間に始まらなければ何もしない。台本が「答えが無い」で終わったあとに、遅れて直さないように。2026-12-03 のレビュー）。
                ai.ComposeRead = () =>
                {
                    // 書く画面が無ければ null。時間内に始まらなければ NoAnswer（null と見分けるため、無いときは false を返させる）
                    var result = Application.Current.Dispatcher.Invoke(new Func<object>(() => _compose != null ? (object)_compose.View.Snapshot() : false), TimeSpan.FromSeconds(20));
                    return result == null ? ComposeSnapshot.NoAnswer : result as ComposeSnapshot;
                };
                ai.ComposeApply = edit =>
                {
                    // 直せたら空の字（時間内に始まらなかった null と見分ける）
                    var result = Application.Current.Dispatcher.Invoke(new Func<string>(() => ApplyComposeEdit(edit) ?? string.Empty), TimeSpan.FromSeconds(20)) as string;
                    return result == null ? ComposeApplyTimedOut : result.Length == 0 ? null : result;
                };
                _mailAi = ai;
            }
            return ai.Serve(request);
        }

        /// <summary>直す頼みに、画面のスレッドが時間内に応えなかった（何もしていない）。</summary>
        private const string ComposeApplyTimedOut = "画面が応えなかった（20 秒）";

        /// <summary>AI が書いているメールを直す（画面のスレッドで。直せたら null、直せなければわけ）。本文は1回の書き換えにするので、Ctrl+Z 1回で戻る。</summary>
        private static string ApplyComposeEdit(ComposeEdit edit)
        {
            var session = _compose;
            if (session == null) return "書く画面を閉じていた";
            if (session.View.IsBusy) return "書く画面は送っている（か保存している）途中";
            if (session.View.AccountName != edit.Account) return "差出人のアカウントが替わっていた（もう一度 -Compose で読んでから）";
            if (!string.Equals(session.View.Snapshot().Version, edit.Version, StringComparison.OrdinalIgnoreCase)) return "-Compose で読んだあとに、書く画面の中身が変わっている（もう一度 -Compose で読み直してから）";
            // 図エディタを書く画面の上に重ねている間は、本文を替えない（保存した図のリンクを、カーソルの位置に入れるため。本文を全部替えるとカーソルがずれる。2026-12-03 のレビュー）
            if (DrawingHost.ComposeDrawingOpen && edit.Body != null) return "図エディタで書く画面のメールの本文の図を開いているので、本文は直せない（利用者が図を保存するか閉じてから）";
            session.View.SetFields(edit.To, edit.Cc, edit.Bcc, edit.Subject);
            if (edit.Body != null)
            {
                var document = session.Editor.Document;
                var body = edit.Body.Replace("\r\n", "\n");
                if (document.Text.Contains("\r\n")) body = body.Replace("\n", "\r\n");
                if (document.Text != body) document.Replace(0, document.TextLength, body);
            }
            session.View.Note("AI が" + string.Join("・", edit.Fields()) + "を直しました（送ってはいません。見直してから送ってください。Ctrl+Z で戻せます）");
            return null;
        }

        /// <summary>メールの添付の ZIP を展開して、結果に書く文を返す（Outlook の添付と同じ決まり。ZipUnpacker）。</summary>
        private static string UnpackForMail(string zip, string folder, DateTime deadline)
        {
            var result = ZipUnpacker.Unpack(zip, folder, deadline);
            var output = new StringBuilder();
            if (Directory.Exists(folder)) output.Append("# ZIP を展開した所:\n").Append(folder).Append('\n');
            output.Append("# 展開したファイル（").Append(result.Written.Count).Append(" 個。展開した所からのパス）:\n");
            foreach (var item in result.Written) output.Append(item.Key).Append("（").Append(OutlookBridge.SizeText(item.Value)).Append("）\n");
            if (result.Skipped.Count > 0)
            {
                output.Append("# 展開しなかったもの（").Append(result.Skipped.Count).Append(" 個）:\n");
                foreach (var item in result.Skipped) output.Append(item).Append('\n');
            }
            if (result.Problem != null) output.Append("# ").Append(result.Problem).Append('\n');
            return output.ToString();
        }

        /// <summary>
        /// 今の状態の「Tsuzuri のメーラー」の段（いつも1行）と、AI に渡すアカウントのメールを選んでいれば「Tsuzuri のメーラーで選んだメール」の段。
        /// AI に渡すアカウントは mail.json から読む（Tsuzuri のメーラーを出していなくても書けるように）。
        /// </summary>
        internal static void AppendMailContext(StringBuilder text)
        {
            string store, problem;
            bool missing;
            var accounts = MailSettings.Load(out store, out missing, out problem);
            var allowed = accounts != null ? new HashSet<string>(accounts.Where(account => account.Ai).Select(account => account.Name), StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            if (allowed.Count == 0)
            {
                text.Append("Tsuzuri のメーラー: AI に渡すアカウントは無い（どのアカウントのメールも渡していない。扱うには、利用者が Tsuzuri のメーラーの「設定」でアカウントごとに「AI に渡す」を入れる）");
                if (ComposeOpen) text.Append("。メールを書く画面を出している（書いているメールは読めない・直せない）");
                text.Append('\n');
                return;
            }

            // PST ファイルのアカウント（2026-12-10）は見るだけなので、下書きを頼まれて断られる前に分かるよう、名前に添える
            var pst = new HashSet<string>(accounts.Where(account => account.Ai && account.IsPst).Select(account => account.Name), StringComparer.Ordinal);
            text.Append("Tsuzuri のメーラー: AI に渡すアカウントは ").Append(string.Join("・", allowed.Select(name => "「" + name + "」" + (pst.Contains(name) ? "（PST ファイルを見るだけのアカウント。フォルダの一覧・探す・読む・添付の保存はできるが、下書きは置けない）" : string.Empty)))).Append("。");
            if (ComposeOpen)
            {
                // 書いているメール（2026-12-03）: 差出人が AI に渡すアカウントなら、mail.ps1 で読める・直せる。中身はここに書かない
                // 条件は MailAi.Composing と同じ（差出人と、返信・転送・下書きの元のアカウントの両方が AI に渡すもの）
                var snapshot = _compose.View.Snapshot();
                text.Append(allowed.Contains(snapshot.Account) && (snapshot.Origin == null || allowed.Contains(snapshot.Origin))
                    ? "メールを書く画面を出している（書いているメールの差出人はアカウント「" + snapshot.Account + "」。中身はここには書いていない。-Compose で読み、-ComposeSet で直せる）。"
                    : "メールを書く画面を出している（差出人か、返信・転送・下書きの元のメールが AI に渡さないアカウントのものなので、書いているメールは読めない・直せない）。");
            }
            // 見る画面は2つまで（2026-12-07。書く画面と合わせて2つ）。どれがどのメールかは「開いているウィンドウ」の段
            var larges = SavedMails.Where(saved => saved.Server != null).ToList();
            var copies = SavedMails.Count(saved => saved.Server == null);
            if (larges.Count > 0)
                text.Append("メールを大きく見る画面を").Append(larges.Count > 1 ? "2つ" : string.Empty).Append("出している（")
                    .Append(larges.Count > 1 ? "どれがどのメールか" : "どのメールか").Append("は「開いているウィンドウ」の段")
                    .Append(larges.Any(saved => !MailAccountForAi(saved.Server.Account)) ? "。AI に渡さないアカウントのメールは、どのメールかも渡していない" : string.Empty).Append("）。");
            if (copies > 0)
                text.Append("カレンダーに登録したメールの写しを見る画面を").Append(copies > 1 ? "2つ" : string.Empty).Append("出している（写しのファイルは「開いているウィンドウ」の段）。");
            var mail = Mail;
            if (mail == null)
            {
                text.Append("「メール」の一覧はまだ出していない（開いているフォルダも、選んだメールも無い）\n");
                return;
            }

            string view, openAccount, openFolder;
            List<MailLink.ChosenMail> chosen;
            mail.Chosen(out view, out openAccount, out openFolder, out chosen);
            if (view == "フォルダ")
                text.Append(allowed.Contains(openAccount)
                    ? "「メール」の一覧で開いているのは、アカウント「" + openAccount + "」のフォルダ「" + openFolder + "」"
                    : "「メール」の一覧で開いているのは、AI に渡さないアカウントのフォルダ（名前も中身も渡していない）");
            else if (view == "探した結果") text.Append("「メール」の一覧に出しているのは、利用者が探した結果（フォルダではない）");
            else text.Append("「メール」の一覧では、何も開いていない");

            var passed = chosen.Where(item => allowed.Contains(item.Account)).ToList();
            var hidden = chosen.Count - passed.Count;
            if (passed.Count == 0)
            {
                // AI に渡さないアカウントのメールだけを選んでいるときは、「選んだメール」の段を付けない（渡したメールは無い。数だけをここに書く）
                if (hidden > 0) text.Append("。AI に渡さないアカウントのメールを ").Append(hidden).Append(" 通選んでいる（名前も中身も渡していない。AI に渡すアカウントのメールは選んでいない）");
                text.Append('\n');
                return;
            }
            text.Append('\n');
            text.Append("Tsuzuri のメーラーで選んだメール: ");
            var parts = new List<string>();
            foreach (var item in passed.Take(MailsInContext))
            {
                var entry = item.Item;
                parts.Add("アカウント「" + item.Account + "」・フォルダ「" + item.Folder + "」・ID " + MailAi.IdOf(item.Validity, item.Uid) + "・"
                          + (entry != null
                              ? (entry.Date ?? string.Empty) + "・差出人「" + MailClient.Line(entry.From ?? string.Empty) + "」・件名「" + MailClient.Line(entry.Subject ?? string.Empty) + "」"
                              : "日時・差出人・件名は（一覧に出ていない）"));
            }
            text.Append(string.Join("、", parts));
            if (passed.Count > MailsInContext) text.Append("（ほかに ").Append(passed.Count - MailsInContext).Append(" 通。数だけ）");
            if (hidden > 0) text.Append("。ほかに AI に渡さないアカウントのメールを ").Append(hidden).Append(" 通選んでいる（渡していない）");
            text.Append('\n');
        }

        /// <summary>今の状態の「Tsuzuri のメーラーの作業ファイル」の段（この会話が下書きの中身を書くファイル。mail.ps1 は環境変数 TSUZURI_AI_NAME で同じ名前を選ぶ）。AI に渡すアカウントが無ければ書かない。</summary>
        internal static void AppendMailFiles(StringBuilder text, AiTab tab)
        {
            string store, problem;
            bool missing;
            var accounts = MailSettings.Load(out store, out missing, out problem);
            if (accounts == null || !accounts.Any(account => account.Ai)) return;
            if (tab == null || string.IsNullOrEmpty(tab.Name))
            {
                text.Append("Tsuzuri のメーラーの作業ファイル: どの会話からの頼みか分からなかったので渡せていない（メーラーの下書きを作るのと、書いているメールを直すのはやめ、利用者に伝える。探す・読むのはよい）\n");
                return;
            }
            text.Append("Tsuzuri のメーラーの作業ファイル（この会話専用）: 下書きは「").Append(Path.Combine(AiFiles.Folder, "mail-draft-" + AiFiles.TabSuffix(tab.Name) + ".txt"))
                .Append("」、書いているメールを直すのは「").Append(Path.Combine(AiFiles.Folder, "mail-compose-" + AiFiles.TabSuffix(tab.Name) + ".txt")).Append("」\n");
        }
    }
}
