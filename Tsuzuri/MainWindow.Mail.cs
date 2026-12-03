using System;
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
    public partial class MainWindow
    {
        /// <summary>今の状態に書く、選んだメールの数の上限（超えた分は数だけ）。</summary>
        private const int MailsInContext = 20;

        private MailAi _mailAi;

        /// <summary>mail.ps1 の頼みに答える（パイプのスレッドから。画面のスレッドは使わない。設定は頼みのたびに mail.json から読む）。</summary>
        private string ServeMail(string request)
        {
            var ai = _mailAi;
            if (ai == null)
            {
                ai = new MailAi(AiFolder, () =>
                {
                    string store, problem;
                    bool missing;
                    var accounts = MailSettings.Load(out store, out missing, out problem);
                    return new MailAiSetup { Accounts = accounts, Store = store, Password = MailSettings.Password, Problem = problem };
                }, OutlookBridge.IsRunnable, UnpackForMail);
                _mailAi = ai;
            }
            return ai.Serve(request);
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
        private void AppendMailContext(StringBuilder text)
        {
            string store, problem;
            bool missing;
            var accounts = MailSettings.Load(out store, out missing, out problem);
            var allowed = accounts != null ? new HashSet<string>(accounts.Where(account => account.Ai).Select(account => account.Name), StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            if (allowed.Count == 0)
            {
                text.Append("Tsuzuri のメーラー: AI に渡すアカウントは無い（どのアカウントのメールも渡していない。扱うには、利用者が Tsuzuri のメーラーの「設定」でアカウントごとに「AI に渡す」を入れる）\n");
                return;
            }

            text.Append("Tsuzuri のメーラー: AI に渡すアカウントは ").Append(string.Join("・", allowed.Select(name => "「" + name + "」"))).Append("。");
            if (ComposeOpen) text.Append("メールを書く画面を出している（メールの宛先・件名・メールの本文は AI に渡していない）。");
            if (_savedMail != null && _savedMail.Server != null)
                text.Append(MailAccountForAi(_savedMail.Server.Account)
                    ? "メールを大きく見る画面を出している（どのメールかは「見えているもの」の段）。"
                    : "メールを大きく見る画面を出している（AI に渡さないアカウントのメール。どのメールかも渡していない）。");
            else if (SavedMailOpen) text.Append("カレンダーに登録したメールの写しを見る画面を出している（写しのファイルは「見えているもの」の段）。");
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
        private void AppendMailFiles(StringBuilder text, AiTab tab)
        {
            string store, problem;
            bool missing;
            var accounts = MailSettings.Load(out store, out missing, out problem);
            if (accounts == null || !accounts.Any(account => account.Ai)) return;
            if (tab == null || string.IsNullOrEmpty(tab.Name))
            {
                text.Append("Tsuzuri のメーラーの作業ファイル: どの会話からの頼みか分からなかったので渡せていない（メーラーの下書きを作るのはやめ、利用者に伝える。探す・読むのはよい）\n");
                return;
            }
            text.Append("Tsuzuri のメーラーの作業ファイル（この会話専用）: 下書きは「").Append(Path.Combine(AiFolder, "mail-draft-" + AiExcelFileSuffix(tab.Name) + ".txt")).Append("」\n");
        }
    }
}
