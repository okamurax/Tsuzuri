using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Tsuzuri.Mail;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: メールを書く画面（2026-11-29。SPEC 23章。利用者の判断。前は別の窓）。
    // 図エディタと同じく、アウトラインと本文をまとめて覆って出す（MailComposeHost）。右の AI の欄は見えたまま使える。
    // 本文は文書と同じエディタ（MarkdownView）で書く。そのために、書くたびに手元に作業用のフォルダを作り、その中の mail.md と添付フォルダ（.mail.md）を開く:
    //   %LOCALAPPDATA%\Tsuzuri\mail-compose\<日時>-<印>\mail.md
    // 画像の貼り付け・ファイルの取り込み・図（ツールバーの「図を追加」・下の帯の「図を足す」）は、文書と同じくその添付フォルダに置く。送るときに MailMarkdown が HTML にして埋め込む。
    // 送れた・下書きに保存できた・捨てると決めたら、作業用のフォルダを消す（落ちたときは残る。中の mail.md に書いた本文がある）。
    // ・同時に書けるのは画面ごとに1通。図エディタを出している間は開かない（どちらも覆うのでかぶる）
    // ・出している間、カレンダー・ランチャー・COM のエクスプローラは出さない（閉じてから出す）。メーラーは下に隠れたまま残し、閉じると戻る
    // ・書く画面から図エディタを出したときは、図エディタを書く画面の上に重ねる
    public partial class MainWindow
    {
        private sealed class ComposeSession
        {
            public MailComposeView View;
            public MarkdownView Editor;
            /// <summary>作業用のフォルダ（mail.md と添付フォルダの入れ物。閉じたら消す）。</summary>
            public string Root;
        }

        private ComposeSession _compose;

        /// <summary>メールを書く画面を出しているか。</summary>
        private bool ComposeOpen
        {
            get { return _compose != null; }
        }

        /// <summary>書く画面の本文のエディタ（出していなければ null）。</summary>
        private MarkdownView ComposeEditor
        {
            get { return _compose != null ? _compose.Editor : null; }
        }

        /// <summary>作業用のフォルダを置く所。</summary>
        private static string ComposeStore
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "mail-compose"); }
        }

        /// <summary>書く画面を出している間、カレンダー・ランチャー・COM のエクスプローラ・メーラーを出さない（下に隠れて見えなくなるため）。出さないなら知らせて true。</summary>
        private bool ComposeBlocks()
        {
            if (_compose != null)
            {
                Status("メールを書いている間は出せません。送るか「閉じる」で書く画面を閉じてから出してください");
                return true;
            }
            if (_savedMail != null)
            {
                Status("カレンダーに登録したメールの写しを見ている間は出せません。「閉じる」で閉じてから出してください");
                return true;
            }
            return false;
        }

        /// <summary>書く画面を出す（MailLink.ComposeHost）。出せなければ知らせて null。</summary>
        private MailComposeView ShowCompose(List<MailAccount> accounts, MailDraft draft)
        {
            if (_compose != null)
            {
                Status("書きかけのメールがあります。送るか「閉じる」で閉じてから、新しく書いてください");
                _compose.View.Note("書きかけのメールがあります。送るか「閉じる」で閉じてから、新しく書いてください");
                return null;
            }
            if (DrawingBusy()) return null;
            if (_savedMail != null) EndSavedMail(_savedMail, false);   // 写しを見る画面と同じ場所に出すので、先に閉じる
            if (_calendar != null && !CloseCalendar()) return null;
            CloseLauncher();
            HideComExplorer();

            string root, path, folder;
            try
            {
                root = Path.Combine(ComposeStore, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                path = Path.Combine(root, "mail.md");
                folder = Attachments.FolderOf(path);
                Directory.CreateDirectory(folder);
                var body = draft.Body ?? string.Empty;
                // Tsuzuri の書く画面で書いた下書きなら、埋め込んだ画像・本文から添付にしたファイルを添付フォルダへ戻す（本文のリンクがそのまま効く）
                if (draft.Ours != null)
                {
                    string markdown;
                    MailMarkdown.Restore(draft.Ours, folder, out markdown);
                    body = markdown;
                }
                SafeFile.WriteAllText(path, body.Replace("\r\n", "\n"), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Status("メールを書く画面を出せませんでした（作業用のフォルダを作れない）: " + ex.Message);
                return null;
            }

            PageDocument document;
            try
            {
                document = PageDocument.Load(path);
            }
            catch (Exception ex)
            {
                Status("メールを書く画面を出せませんでした: " + ex.Message);
                DeleteComposeFolder(root);
                return null;
            }

            // 本文のエディタ（文書と同じもの。ドロップ・貼り付け・リンクを押したとき（図は図エディタで描き直す）も文書と同じ）
            var editor = new MarkdownView();
            editor.AllowDrop = true;
            editor.TextArea.AllowDrop = true;
            AddDropHandlers(editor.TextArea);
            AddPasteHandlers(editor.TextArea);
            editor.LinkActivated += OnLinkActivated;
            editor.SetLinkTextOnly(_settings.ImageLinkTextOnly);
            editor.SetResultAreaHeight(_settings.SearchResultHeight);
            editor.StatusRequested += (sender, message) => Status(message);
            editor.Bind(document, PageDocument.RootId);
            editor.HideChrome();   // 検索欄・パンくずは要らない（文書ではない）

            // 画面に出すのはエディタ自身ではなく、検索欄などと一緒に入った枠（Frame）。エディタはもう枠の中にあるので、そのまま入れると「既に別の要素の子」で落ちた（2026-11-29）
            var view = new MailComposeView(accounts, draft, editor.Frame, () => editor.Text, locked => editor.IsReadOnly = locked, folder);
            var session = new ComposeSession { View = view, Editor = editor, Root = root };
            view.DrawingRequested += delegate { InsertDrawingInto(editor); };
            view.Closed += delegate { EndCompose(session); };
            _compose = session;
            view.IsOpen = true;
            HideMailUnderOverlay(true);
            MailComposeHost.Child = view;
            MailComposeHost.Visibility = Visibility.Visible;
            PaintSideTabs();
            Status("メールを書く画面（右の AI の欄はそのまま使えます。送るか「閉じる」で戻ります）");

            // 覆われた本文に打ち込まないよう、キー入力を書く画面へ移す（組み版のあとで）
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_compose != session) return;
                if (view.WantsToField) view.FocusTo();
                else
                {
                    editor.CaretOffset = 0;
                    editor.TextArea.Focus();
                }
            }), DispatcherPriority.Loaded);
            return view;
        }

        /// <summary>書く画面が閉じた（送れた・保存できた・捨てると決めた）。画面から外し、作業用のフォルダを消す。</summary>
        private void EndCompose(ComposeSession session)
        {
            if (session != _compose) return;
            session.View.IsOpen = false;
            var hadFocus = MailComposeHost.IsKeyboardFocusWithin;
            _compose = null;
            MailComposeHost.Child = null;
            MailComposeHost.Visibility = Visibility.Collapsed;
            HideMailUnderOverlay(false);
            PaintSideTabs();
            DeleteComposeFolder(session.Root);
            if (!hadFocus) return;
            if (MailOpen) Keyboard.Focus(MailHost);
            else if (Active != null) Active.TextArea.Focus();
        }

        /// <summary>
        /// 書く画面・写しを見る画面の下に隠れたメーラーの中身を隠す・戻す（2026-11-29）。読む欄の HTML（WebView2）は別の窓なので、
        /// 隠さないと上に重ねた画面を突き抜けて見える。メーラーを出しているか（MailOpen）は変えない（閉じると戻る）。
        /// </summary>
        private void HideMailUnderOverlay(bool hide)
        {
            if (Mail != null) Mail.View.Visibility = hide ? Visibility.Hidden : Visibility.Visible;
        }

        /// <summary>作業用のフォルダを消す（消せなくても止めない。次に消せるとは限らないが、中は書きかけの写しだけ）。</summary>
        private static void DeleteComposeFolder(string root)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>画面を閉じる前に、書く画面も閉じる（書いた中身があれば捨てるか尋ねる）。閉じられなければ false。</summary>
        private bool CloseComposeForClosing()
        {
            if (_compose == null) return true;
            return _compose.View.RequestClose();
        }
    }
}
