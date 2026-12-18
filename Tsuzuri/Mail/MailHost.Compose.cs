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
    // 2026-12-04 から、メーラーのウィンドウ（独立したウィンドウ）の中に出す（2026-12-07 から、見る画面と左右に並べる。Mail/MailHost.cs の AddMailPane）。エディタの窓はそのまま使える。
    // 本文は文書と同じエディタ（MarkdownView）で書く。そのために、書くたびに手元に作業用のフォルダを作り、その中の mail.md と添付フォルダ（.mail.md）を開く:
    //   %LOCALAPPDATA%\Tsuzuri\mail-compose\<日時>-<印>\mail.md
    // 画像の貼り付け・ファイルの取り込み・図（下の帯の「図を足す」で図エディタに新しい図を開き、「カーソル位置に挿入」で入れる）は、文書と同じくその添付フォルダに置く。送るときに MailMarkdown が HTML にして埋め込む。
    // 送れた・下書きに保存できた・捨てると決めたら、作業用のフォルダを消す。Ctrl+S・落ちるとき・ログオフのときは、本文を mail.md、宛先・件名を headers.txt に書く（SaveComposeWork）。
    // 残ったフォルダは、次に書く画面を出したときに数を知らせる。作業用のフォルダ全体（mail-compose）には AI に読ませない目印（AiGuard）を置く。
    // ・同時に書けるのはアプリに1通（2026-12-04 から。前は画面ごとに1通）。図エディタで図を開いていても開ける（2026-12-07 から。前は開かなかった）
    // ・書く画面から出した図エディタは、図エディタのウィンドウで開く
    internal static partial class MailHost
    {
        internal sealed class ComposeSession
        {
            public MailComposeView View;
            public MarkdownView Editor;
            /// <summary>作業用のフォルダ（mail.md と添付フォルダの入れ物。閉じたら消す）。</summary>
            public string Root;
        }

        private static ComposeSession _compose;   // アプリに1つ（2026-12-04）

        /// <summary>メールを書く画面が、送っている途中か（出していなければ false）。</summary>
        internal static bool ComposeBusy
        {
            get { return _compose != null && _compose.View.IsBusy; }
        }

        /// <summary>メールを書く画面の作業フォルダ（本文の図・表・添付を置く所の根）。出していなければ null。</summary>
        internal static string ComposeRoot
        {
            get { return _compose != null ? _compose.Root : null; }
        }

        /// <summary>メールを書く画面の本文のフォルダ（本文の中のリンクの基準）。出していなければ null。</summary>
        internal static string ComposeBodyFolder
        {
            get { return _compose != null ? _compose.View.BodyFolder : null; }
        }

        /// <summary>メールを書く画面を出しているか。</summary>
        internal static bool ComposeOpen
        {
            get { return _compose != null; }
        }

        /// <summary>書く画面の本文のエディタ（出していなければ null）。</summary>
        internal static MarkdownView ComposeEditor
        {
            get { return _compose != null ? _compose.Editor : null; }
        }

        /// <summary>作業用のフォルダを置く所。</summary>
        private static string ComposeStore
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "mail-compose"); }
        }

        /// <summary>書く画面を出す（MailLink.ComposeHost）。出せなければ知らせて null。</summary>
        private static MailComposeView ShowCompose(List<MailAccount> accounts, MailDraft draft)
        {
            ShowMail(true);   // 書く画面はメーラーのウィンドウの中に出す
            if (_compose != null)
            {
                MailStatus("書きかけのメールがあります。送るか「閉じる」で閉じてから、新しく書いてください");
                _compose.View.Note("書きかけのメールがあります。送るか「閉じる」で閉じてから、新しく書いてください");
                return null;
            }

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
                foreach (var dir in Directory.GetDirectories(ComposeStore).Where(dir => !(_compose != null && MainWindow.SamePath(_compose.Root, dir))))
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
                MailStatus("メールを書く画面を出せませんでした（作業用のフォルダを作れない）: " + ex.Message);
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
                MailStatus("メールを書く画面を出せませんでした: " + ex.Message);
                DeleteComposeFolder(root);
                return null;
            }

            // 本文のエディタ（文書と同じもの。ドロップ・貼り付け・リンクを押したとき（図は図エディタで描き直す）も文書と同じ）
            var editor = new MarkdownView();
            editor.AllowDrop = true;
            editor.TextArea.AllowDrop = true;
            // 落とす・貼る・リンクを押したときは、エディタの画面に頼らない受け手で（書く画面はメーラーのウィンドウにあり、どのエディタの画面のものでもない。
            // 2026-12-08 のレビュー。エディタの画面が無くても効き、知らせはメーラーの下の段に出る）
            MainWindow.AddComposeHandlers(editor.TextArea);
            editor.LinkActivated += (sender, e) => MainWindow.OnComposeLinkActivated(e);
            editor.SetLinkTextOnly(AppCore.Settings.ImageLinkTextOnly);
            editor.SetResultAreaHeight(AppCore.Settings.SearchResultHeight);
            editor.StatusRequested += (sender, message) => MailStatus(message);
            editor.Bind(document, PageDocument.RootId);
            editor.HideChrome();   // 検索欄・パンくずは要らない（文書ではない）
            // 画像は作業用の添付フォルダの中のものだけ読む（返信・転送の引用に相手が書いた「//相手のサーバー/…」の画像を、開いただけで読みに行き、
            // Windows の資格情報を渡さないように。2026-11-29 のレビュー）
            editor.ImageRoot = folder;

            // 画面に出すのはエディタ自身ではなく、検索欄などと一緒に入った枠（Frame）。エディタはもう枠の中にあるので、そのまま入れると「既に別の要素の子」で落ちた（2026-11-29）
            var view = new MailComposeView(accounts, draft, editor.Frame, () => editor.Text, locked => editor.IsReadOnly = locked, folder);
            var session = new ComposeSession { View = view, Editor = editor, Root = root };
            // 「図を足す」: 図エディタに新しい図を開く。描いたら図エディタの「カーソル位置に挿入」で、この本文のカーソルの位置に入れる（2026-12-07）
            view.DrawingRequested += delegate
            {
                DrawingHost.SetCaretInCompose(true);
                DrawingHost.NewDrawing();
            };
            view.ProofRequested += delegate { ProofCompose(session); };
            // 「カーソル位置に挿入」の入れ先: 利用者が書く画面の本文を押した・そこで打ったとき（メーラーのウィンドウを前に出しただけでキーボードが戻るのは数えない。レビュー）
            editor.TextArea.PreviewMouseDown += delegate { DrawingHost.SetCaretInCompose(true); };
            editor.TextArea.PreviewKeyDown += delegate { DrawingHost.SetCaretInCompose(true); };
            LoadAddressSuggestions(view, accounts);
            view.Closed += delegate { EndCompose(session); };
            _compose = session;
            view.IsOpen = true;
            AddMailPane(session);
            MailStatus("メールを書く画面（送るか「閉じる」で閉じます）");
            if (leftovers > 0)
                view.Note("前に閉じずに終わった書きかけが " + leftovers + " 件、" + ComposeStore + " に残っています（各フォルダの mail.md と headers.txt。要らなければフォルダごと消してください）");

            // キー入力を書く画面へ移す（組み版のあとで）
            Application.Current.Dispatcher.BeginInvoke(new Action(delegate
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
        /// 「誤字を見る」（2026-12-17。利用者の希望: よく頼むのに、そのたびに AI ターミナルを出して頼むのが手間。答えは AI ターミナルに出す）。
        /// 新しい会話を作り、最初の頼みとして「書いているメールの誤字・脱字を確かめて」を渡して、セッションの切り替えのウィンドウに出す。
        /// メールの中身はここでは渡さない（Claude が mail.ps1 -Compose で読む。読めるかの決まりは、いつもと同じ MailAi.Composing）。
        /// 読めない差出人のときは、会話を作らずにわけを出す（作ってから Claude に断らせない）。
        /// </summary>
        private static void ProofCompose(ComposeSession session)
        {
            if (_compose != session) return;
            var view = session.View;
            if (view.Subject.Length == 0 && string.IsNullOrWhiteSpace(view.Body))
            {
                view.Note("件名も本文もまだ書いていません");
                return;
            }
            string store, problem;
            bool missing;
            var accounts = MailSettings.Load(out store, out missing, out problem);
            var allowed = accounts != null ? new HashSet<string>(accounts.Where(account => account.Ai).Select(account => account.Name), StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            var snapshot = view.Snapshot();
            if (!allowed.Contains(snapshot.Account) || (snapshot.Origin != null && !allowed.Contains(snapshot.Origin)))
            {
                view.Note("差出人か、返信・転送・下書きの元のメールが「AI に渡す」のアカウントのものではないので、Claude に渡しません（メーラーの「設定」でアカウントごとに変えられます）");
                return;
            }
            if (MainWindow.FindClaude() == null)
            {
                view.Note("claude（Claude Code）が見つからないので、確かめを頼めません");
                return;
            }

            const string prompt = "Tsuzuri のメーラーのメールを書く画面で、いま書いているメールの件名と本文を読み、誤字・脱字・変換の間違い・同じ語の重なり・助詞の明らかな間違い・同じ名前や語の表記の食い違い（宛名と本文で名前の字が違うなど）を確かめてほしい。" +
                                  "見つけた所を、元の字・直した字・わけの一覧で答える（無ければ、無かったと答える）。言い回しや敬語の好みは、明らかにおかしい所だけを一覧のあとに分けて挙げる。" +
                                  "このメールはまだ直さない（直すのは、私がこのあとで頼んでから）。";
            var tab = MainWindow.AddSwitcherTab(MainWindow.Quote(prompt), null);
            tab.Topic = "メールの誤字の確かめ";
            tab.TopicRequested = true;
            MainWindow.AppAi.Store();
            MainWindow.ShowSessions(true);
            MainWindow.OpenSessionCard(tab.Id);
            view.Note("新しい会話 " + tab.Name + " で、誤字の確かめを頼みました（答えは AI ターミナルに出ます）");
        }

        /// <summary>
        /// 宛先の候補を裏で作り、書く画面に渡す（2026-12-01。Mail/MailAddresses.cs。手元の一覧を全部読むので、画面を止めないように）。
        /// 作れなければ候補を出さないだけ（宛先は手で打てる）。
        /// </summary>
        private static void LoadAddressSuggestions(MailComposeView view, List<MailAccount> accounts)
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
                    book = MailAddresses.Build(store, list, MailSettings.LoadAddressBook());   // アドレス帳の人を先に（2026-12-10）
                }
                catch (Exception)
                {
                }
                if (book == null) return;
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (view.IsOpen) view.Addresses = book;
                }));
            });
        }

        /// <summary>書く画面が閉じた（送れた・保存できた・捨てると決めた）。画面から外し、作業用のフォルダを消す。</summary>
        private static void EndCompose(ComposeSession session)
        {
            if (session != _compose) return;
            session.View.IsOpen = false;
            _compose = null;
            DrawingHost.SetCaretInCompose(false);
            RemoveMailPane(session);
            DrawingHost.DropComposeDrawings();   // このメールの本文の図を開いていれば閉じる（作業用のフォルダを消すので。2026-12-07）
            DeleteComposeFolder(session.Root);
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
        internal static bool SaveComposeWork()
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
        internal static bool CloseComposeForClosing()
        {
            if (_compose == null) return true;
            return _compose.View.RequestClose();
        }
    }
}
