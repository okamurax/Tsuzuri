using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    // 本文の場所を覆って出す（MailComposeHost。2026-12-03 からアウトラインは覆わない。前は図エディタと同じくアウトラインも覆っていた）。右の AI の欄は見えたまま使える。
    // 本文は文書と同じエディタ（MarkdownView）で書く。そのために、書くたびに手元に作業用のフォルダを作り、その中の mail.md と添付フォルダ（.mail.md）を開く:
    //   %LOCALAPPDATA%\Tsuzuri\mail-compose\<日時>-<印>\mail.md
    // 画像の貼り付け・ファイルの取り込み・図（ツールバーの「図を追加」・下の帯の「図を足す」）は、文書と同じくその添付フォルダに置く。送るときに MailMarkdown が HTML にして埋め込む。
    // 送れた・下書きに保存できた・捨てると決めたら、作業用のフォルダを消す。Ctrl+S・落ちるとき・ログオフのときは、本文を mail.md、宛先・件名を headers.txt に書く（SaveComposeWork）。
    // 残ったフォルダは、次に書く画面を出したときに数を知らせる。作業用のフォルダ全体（mail-compose）には AI に読ませない目印（AiGuard）を置く。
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
                Status((_savedMail.Server != null ? "メールを大きく見ている間" : "カレンダーに登録したメールの写しを見ている間") + "は出せません。「閉じる」で閉じてから出してください");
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
            if (_drawing != null)
            {
                // 図エディタの上にメーラーを重ねているときに、キーボードを下の図エディタへ移さない（DrawingBusy はそうする。2026-11-29 のレビュー）
                var notice = "図エディタで「" + _drawing.Stem + "」を開いています。図を保存するか終了してから、メールを書いてください";
                Status(notice);
                if (Mail != null && MailVisible) Mail.View.Notice(notice);
                return null;
            }
            if (_savedMail != null) EndSavedMail(_savedMail, false);   // 写しを見る画面と同じ場所に出すので、先に閉じる
            if (_calendar != null && !CloseCalendar()) return null;
            CloseLauncher();
            HideComExplorer();

            var root = Path.Combine(ComposeStore, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string path, folder;
            var leftovers = 0;
            try
            {
                // 作業用のフォルダは AI に読ませない（AiGuard の目印。書いている本文・引用・図の元データを、図のファイルの場所からたどって読めないように。2026-11-29 のレビュー）
                Directory.CreateDirectory(ComposeStore);
                var marker = Path.Combine(ComposeStore, AiGuard.MarkerName);
                if (!File.Exists(marker)) SafeFile.WriteAllText(marker, "Tsuzuri のメールを書く画面の作業用のフォルダ。AI に読ませない。\n", new UTF8Encoding(false));
                // 残っている作業用のフォルダ（ほかの画面で書いている分は除く）のうち、書きかけを残したもの（headers.txt がある。Ctrl+S・落ちるとき・ログオフのときに書く）だけを数えて知らせ、
                // 中身の無いもの（閉じたときに消せなかった・書きかけを残す前に止まった）は黙って消す（2026-11-30。利用者の判断。前は全部を数えて知らせていた）
                foreach (var dir in Directory.GetDirectories(ComposeStore).Where(dir => !OpenWindows.Any(window => window._compose != null && SamePath(window._compose.Root, dir))))
                {
                    if (File.Exists(Path.Combine(dir, "headers.txt"))) leftovers++;
                    else DeleteComposeFolder(dir);
                }
                path = Path.Combine(root, "mail.md");
                folder = Attachments.FolderOf(path);
                Directory.CreateDirectory(folder);
                var body = draft.Body ?? string.Empty;
                // Tsuzuri の書く画面で書いた下書きなら、埋め込んだ画像・本文から添付にしたファイルを添付フォルダへ戻す（本文のリンクがそのまま効く）
                if (draft.Ours != null)
                {
                    string ignored;
                    MailMarkdown.Restore(draft.Ours, folder, out ignored);   // 戻すのは本文（Body）から参照されている名前だけ（Restore の中で決める。下書きの編集なら Body は元の字そのもの）
                }
                body = MailMarkdown.EscapePageMarkers(body);   // ページの区切りの形の行で、後ろが本文から落ちないように
                SafeFile.WriteAllText(path, body.Replace("\r\n", "\n"), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Status("メールを書く画面を出せませんでした（作業用のフォルダを作れない）: " + ex.Message);
                DeleteComposeFolder(root);   // 途中まで戻した下書きの画像などを残さない（2026-11-29 のレビュー）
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
            // 画像は作業用の添付フォルダの中のものだけ読む（返信・転送の引用に相手が書いた「//相手のサーバー/…」の画像を、開いただけで読みに行き、
            // Windows の資格情報を渡さないように。2026-11-29 のレビュー）
            editor.ImageRoot = folder;

            // 画面に出すのはエディタ自身ではなく、検索欄などと一緒に入った枠（Frame）。エディタはもう枠の中にあるので、そのまま入れると「既に別の要素の子」で落ちた（2026-11-29）
            var view = new MailComposeView(accounts, draft, editor.Frame, () => editor.Text, locked => editor.IsReadOnly = locked, folder);
            var session = new ComposeSession { View = view, Editor = editor, Root = root };
            view.DrawingRequested += delegate { InsertDrawingInto(editor); };
            LoadAddressSuggestions(view, accounts);
            view.Closed += delegate { EndCompose(session); };
            _compose = session;
            view.IsOpen = true;
            HideMailUnderOverlay(true);
            MailComposeHost.Child = view;
            MailComposeHost.Visibility = Visibility.Visible;
            PaintSideTabs();
            Status("メールを書く画面（右の AI の欄はそのまま使えます。送るか「閉じる」で戻ります）");
            if (leftovers > 0)
                view.Note("前に閉じずに終わった書きかけが " + leftovers + " 件、" + ComposeStore + " に残っています（各フォルダの mail.md と headers.txt。要らなければフォルダごと消してください）");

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

        /// <summary>
        /// 宛先の候補を裏で作り、書く画面に渡す（2026-12-01。Mail/MailAddresses.cs。手元の一覧を全部読むので、画面を止めないように）。
        /// 作れなければ候補を出さないだけ（宛先は手で打てる）。
        /// </summary>
        private void LoadAddressSuggestions(MailComposeView view, List<MailAccount> accounts)
        {
            var list = accounts.ToList();
            System.Threading.Tasks.Task.Run(() =>
            {
                MailAddresses book = null;
                try
                {
                    string store, problem;
                    bool missing;
                    MailSettings.Load(out store, out missing, out problem);
                    book = MailAddresses.Build(store, list);
                }
                catch (Exception)
                {
                }
                if (book == null) return;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (view.IsOpen) view.Addresses = book;
                }));
            });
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

        /// <summary>
        /// 書いている中身（宛先・件名と本文）を作業用のフォルダに書く（Ctrl+S・落ちるとき・ログオフのとき。2026-11-29 のレビュー。前は初めの本文しか書かず、落ちると打った分が消えた）。
        /// 書けなくても止めない。書けたら true。
        /// </summary>
        private bool SaveComposeWork()
        {
            var session = _compose;
            if (session == null) return false;
            try
            {
                var view = session.View;
                SafeFile.WriteAllText(Path.Combine(session.Root, "mail.md"), view.Body.Replace("\r\n", "\n"), new UTF8Encoding(false));
                SafeFile.WriteAllText(Path.Combine(session.Root, "headers.txt"),
                    "差出人のアカウント: " + view.AccountName + "\n宛先: " + view.To + "\nCC: " + view.Cc + "\nBCC: " + view.Bcc + "\n件名: " + view.Subject + "\n", new UTF8Encoding(false));
                return true;
            }
            catch (Exception)
            {
                return false;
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
