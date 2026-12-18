using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Editing;
using Tsuzuri.Export;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: リンクのクリック・本文へのドロップ・クリップボードからの貼り付け。
    // MainWindow.xaml.cs が大きくなりすぎたので、受け持ちごとにファイルを分けた（2026-10-14。中身は変えていない）。
    public partial class MainWindow
    {
        // ---------------------------------------------------------------
        // リンクのクリック（SPEC 5章）
        // ---------------------------------------------------------------

        /// <summary>
        /// メールを書く画面の本文のリンクを押した（2026-11-29）。エディタの画面に頼らない（2026-12-08 のレビュー。前はエディタの画面に頼んでいて、
        /// URL を開くだけでも、しまったエディタが出てきた。知らせもエディタの下の段に出て、メーラーには出なかった）。
        /// 引用には相手が書いたリンクが入るので、文書より絞る（2026-11-29 のレビュー）:
        /// ・ページ・見出し・文書へは移らない
        /// ・http(s)・mailto は、行き先を見せて確かめてから開く（読む欄の HTML と同じ）
        /// ・手元のファイルは、作業用の添付フォルダの中の画像・図だけ（図は図エディタで描き直す）。外（UNC の //相手のサーバー/… を含む）は、場所を確かめにも行かない
        /// </summary>
        internal static void OnComposeLinkActivated(LinkActivatedEventArgs e)
        {
            var target = e.Target;
            if (MailHost.ComposeBusy)
            {
                MailHost.MailStatus("送っている途中です。終わるまで待ってください");
                return;
            }
            var bare = target.Split('#')[0];
            if (target.StartsWith("#", StringComparison.Ordinal) || IsMarkdown(bare))
            {
                MailHost.MailStatus("メールの本文からは、ページや文書へは移れません");
                return;
            }
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                var answer = Tsuzuri.Views.Dialog.Show(DialogOwnerFor(MailHost.MailWindow), "このリンクを開きますか？\n\n" + target, "メール", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (answer == MessageBoxResult.Yes) Launch(target, MailHost.MailStatus);
                return;
            }
            var inside = MailHost.ComposeOpen ? Tsuzuri.Mail.MailMarkdown.Inside(MailHost.ComposeBodyFolder, target) : null;
            if (inside == null || !e.IsImage)
            {
                MailHost.MailStatus("メールの本文からは、添付フォルダの中の画像・図のほかは開きません: " + target);
                return;
            }
            var local = Path.Combine(MailHost.ComposeBodyFolder, inside.Replace('/', Path.DirectorySeparatorChar));
            if (TryEditDrawing(local)) return;
            Launch(local, MailHost.MailStatus);
        }

        // ---- 開くまでの印（2026-12-17。利用者の希望: リンクを押してから開くまでの間、何か分かるように）
        // リンクを押した・Windows に任せて開いたら、マウスの印を「矢印と輪」にする。Tsuzuri の中で開くもの（文書・PDF・Excel ビューワー）は、開いて画面が落ち着いたら戻す。
        // ほかのアプリで開くもの（Launch）は、起動を頼んだだけで窓が出るまで数秒かかるので、下の行に「開いています…」も出し、そのアプリが前に出る（Tsuzuri が後ろになる）か 8 秒たつまで続ける。

        private static DispatcherTimer _openingTimer;
        private static bool _opening;
        /// <summary>今のリンクで、ほかのアプリに任せたか（任せたら、OnLinkActivated では印を戻さない）。</summary>
        private static bool _openingExternal;

        private static void BeginOpening()
        {
            if (Application.Current == null || !Application.Current.Dispatcher.CheckAccess()) return;
            if (_openingTimer == null)
            {
                _openingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                _openingTimer.Tick += delegate { EndOpening(); };
                Application.Current.Deactivated += delegate { EndOpening(); };
            }
            // 起動の準備の間（MainWindow.Boot.cs）など、ほかの所が印を替えている間は触らない
            if (!_opening && Mouse.OverrideCursor != null) return;
            _opening = true;
            Mouse.OverrideCursor = Cursors.AppStarting;
            _openingTimer.Stop();
            _openingTimer.Start();
        }

        private static void EndOpening()
        {
            if (_openingTimer != null) _openingTimer.Stop();
            if (!_opening) return;
            _opening = false;
            Mouse.OverrideCursor = null;
        }

        private void OnLinkActivated(object sender, LinkActivatedEventArgs e)
        {
            _openingExternal = false;
            BeginOpening();
            try
            {
                OpenLink(sender, e);
            }
            finally
            {
                // Tsuzuri の中で開いた・開かなかった: 画面が落ち着いたら戻す
                if (!_openingExternal) Dispatcher.BeginInvoke(new Action(EndOpening), DispatcherPriority.ApplicationIdle);
            }
        }

        private void OpenLink(object sender, LinkActivatedEventArgs e)
        {
            var view = sender as MarkdownView;
            if (view == null) return;

            var target = e.Target;

            // メールを書く画面の本文は、エディタの画面に頼らない受け手（OnComposeLinkActivated）が受ける
            if (view == MailHost.ComposeEditor)
            {
                OnComposeLinkActivated(e);
                return;
            }

            if (target.StartsWith("#", StringComparison.Ordinal))
            {
                var anchor = target.Substring(1);

                // 同じファイルの中のページ（SPEC 5章）。ファイル操作は一切起きない。
                if (view.Owner != null && view.Owner.Contains(anchor))
                {
                    PushPage(view, view.Owner, anchor);
                    return;
                }

                // ページでなければ、同じページの中の見出しへ飛ぶ（HTML と同じページ内リンク）。
                var line = view.FindHeading(anchor);
                if (line > 0)
                {
                    view.GoToLine(line);
                    return;
                }

                // 同じページに無ければ、同じファイルのほかのページの見出しを探す（2026-11-02。行番号の右クリックでコピーしたリンクは
                // 見出しの名前だけで書くので、ほかのページの見出しを指すことがある）。
                if (view.Owner != null && GoToAnchor(view.Owner, anchor)) return;

                Status("見つかりません: " + target);
                return;
            }

            // 外部の画像（WordPress の記事の画像など）は、ブラウザで開かず、画像をクリップボードに入れる（2026-10-30。SPEC 5.4・20章）。
            // 手元に保存はしない。描画ソフトに貼って直し、コピーしてエディタに貼り直せば、アップロードのときにその画像が上がる。
            if (e.IsImage && (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                              target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                CopyRemoteImage(target);
                return;
            }

            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                Launch(target);
                return;
            }

            string fragment;
            var path = view.ResolvePath(target, out fragment);
            if (path == null)
            {
                Status("リンク先を解決できません: " + target);
                return;
            }

            // 図（同じ名前の .json がある画像）は、図エディタで描き直す（SPEC 8.4.3）。
            if (File.Exists(path) && TryEditDrawing(path)) return;

            var isMarkdown = IsMarkdown(path);

            if (!File.Exists(path))
            {
                if (!isMarkdown)
                {
                    Status("ファイルが見つかりません: " + target);
                    return;
                }

                // リンク切れはソフトで管理しない方針なので、その場で作るかだけ尋ねる。
                var answer = Tsuzuri.Views.Dialog.Show(this,
                    "リンク先のファイルがありません。作成しますか？" + Environment.NewLine + path,
                    "新しいファイル", MessageBoxButton.YesNo, MessageBoxImage.Question);

                if (answer != MessageBoxResult.Yes) return;

                var title = string.IsNullOrEmpty(e.Label)
                    ? Path.GetFileNameWithoutExtension(path)
                    : e.Label;

                if (!TryCreatePage(path, title)) return;
            }

            if (!isMarkdown && !Attachments.IsPlainText(path))   // .txt はこのエディタで開く（2026-11-21）
            {
                // PDF は PDF ビューワーで開く（2026-12-16。開けなければ、いつものアプリに任せる）
                if (PdfHost.IsPdfFile(path) && File.Exists(path) && PdfHost.OpenPdf(path)) return;
                // Excel のファイル（.xlsx・.xlsm・.xls・.csv）は Excel ビューワーで開く（2026-12-16。読むだけ。Excel で開くのは、ビューワーの「Excel で開き直す」）
                if (SheetHost.IsSheetFile(path) && File.Exists(path) && SheetHost.OpenSheetFile(path)) return;
                Launch(path);
                return;
            }

            var anchorOf = fragment.Length > 0 ? fragment : null;   // 名前に「#」のあるファイル（メモ#1.md）を丸ごとの名前で開いたときは、ページの中の場所は無い
            OpenFileThen(path, (window, document) => window.GoToAnchor(document, anchorOf));
        }

        /// <summary>リンク先の # の後ろ（見出しの名前かページの番号）。無ければ null。</summary>
        private static string AnchorOf(string target)
        {
            var hash = target.IndexOf('#');
            if (hash < 0 || hash == target.Length - 1) return null;

            return target.Substring(hash + 1);
        }

        /// <summary>
        /// リンクで別の .md を開く。新しい画面（タブ）で開く（2026-11-02。前はクリックしたページの右隣に積んでいた）。
        /// 別の文書を並べて行き来するため。anchor（見出しの名前・ページの番号）があれば、開いてからそこへ移る。
        /// ・この画面ですでに開いている（同じ文書を指すリンク）なら、この画面の中で移る
        /// ・ほかの画面で開いていれば、その画面を前に出して移る（1つの文書は1つの画面だけ）
        /// </summary>
        private void OpenLinkedFile(string path, string anchor)
        {
            OpenFileThen(path, (window, document) => window.GoToAnchor(document, anchor));
        }

        /// <summary>
        /// 文書を出してから arrive を呼ぶ（OpenLinkedFile などから）。
        /// この画面で開いていればこの画面で、ほかの画面で開いていればその画面を前に出して、どこにも無ければ新しい画面で開く。
        /// arrive には、文書を出した画面と文書を渡す。開けなかったら呼ばない。
        /// </summary>
        private void OpenFileThen(string path, Action<MainWindow, PageDocument> arrive)
        {
            path = ShellActions.CanonicalPath(path);

            var document = FindOpenDocument(path);
            if (document != null)
            {
                arrive(this, document);
                return;
            }

            var holder = WindowHolding(path);
            if (holder != null)
            {
                holder.BringForward(this);
                var held = holder.FindOpenDocument(path);
                if (held != null) arrive(holder, held);
                return;
            }

            if (ShowHolderOf(path)) return;

            // 開くのは、新しい画面の支度（Loaded）が済んでから（「新規作成」と同じ）。開けなければ（フォルダを作るのを断られた等）、空の画面を閉じて戻る。
            var window = new MainWindow(_settings, this, null);
            window.Loaded += delegate
            {
                window.OpenRoot(path);

                var opened = window.FindOpenDocument(path);
                if (opened != null)
                {
                    arrive(window, opened);
                    return;
                }

                window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    window.CloseShowingFirst();
                    if (OpenWindows.Contains(this)) BringForward(null);
                }), DispatcherPriority.Background);
            };
            window.BringForward(this);
        }

        /// <summary>
        /// その文書の、anchor（ページの番号か見出しの名前）の所へ移る。anchor が無ければルートページを出す。見つかれば true。
        /// 見出しは、今出ているその文書のページを先に探し、無ければルートから順に全部のページを探す。ページはルートからのリンクの連鎖どおりに積む（ブックマークと同じ）。
        /// </summary>
        private bool GoToAnchor(PageDocument document, string anchor)
        {
            if (string.IsNullOrEmpty(anchor) || document.Contains(anchor))
            {
                return ShowPage(document, string.IsNullOrEmpty(anchor) ? PageDocument.RootId : anchor) != null;
            }

            var order = new List<string>();
            var shown = Active != null && ReferenceEquals(Active.Owner, document) ? Active.PageId : null;
            if (shown != null) order.Add(shown);
            order.AddRange(document.Pages.Select(page => page.Id).Where(id => !string.Equals(id, shown, StringComparison.Ordinal)));

            foreach (var id in order)
            {
                var heading = MarkdownParser.Headings(document.TextOf(id)).FirstOrDefault(entry => MarkdownView.AnchorMatches(entry.Text, anchor));
                if (heading == null) continue;

                var view = FindView(document, id);
                if (view == null || !_visible.Contains(view)) view = ShowPage(document, id);
                if (view == null) return true;   // 孤立ページ・保存を取りやめた（ShowPage が知らせる）

                var line = heading.Line;
                Dispatcher.BeginInvoke(new Action(delegate { view.GoToLine(line); }), DispatcherPriority.Loaded);
                return true;
            }

            Status("見出しが見つかりません: " + anchor);
            return true;
        }

        // ---------------------------------------------------------------
        // 見出しへのリンクのコピー（SPEC 5.5。2026-11-02）
        //
        // 行番号の右クリックで、その行の見出しへのリンクをクリップボードに入れる。中身は文書のパスと見出しの名前で持ち、
        // 貼るときに、貼る先の文書から見たリンクに組み立てる（同じ文書なら #見出し、ほかの文書なら 相対パス#見出し）。
        // コピーする側は貼る先を知らないので、1つの操作で両方に使えるよう、組み立ては貼るときにする。
        // ほかのアプリに貼ったときは、文字（絶対パスのリンク）が入る。
        // ---------------------------------------------------------------

        private const string HeadingLinkFormat = "Tsuzuri.HeadingLink";

        private void CopyHeadingLink(MarkdownView view, int lineNumber)
        {
            if (string.IsNullOrEmpty(view.FilePath)) return;

            if (WordPressLinkOf(view) != null)
            {
                Status("WordPress の記事へのリンクは作れません（記事は一時ファイルで開いているため）。");
                return;
            }

            // 見出しより前の行は、そのページを指す（ルートページならファイルだけ）。
            var heading = view.HeadingAbove(lineNumber);
            var anchor = heading != null ? HeadingText.Display(heading.Text).Trim()
                : view.PageId != PageDocument.RootId ? view.PageId : string.Empty;
            var label = heading != null ? anchor : view.Title;

            var data = new DataObject();
            data.SetData(HeadingLinkFormat, view.FilePath + "\n" + anchor + "\n" + label);
            data.SetText(LinkText(label, Slashes(view.FilePath) + (anchor.Length > 0 ? "#" + anchor : string.Empty)));

            try
            {
                Clipboard.SetDataObject(data, true);
            }
            catch (Exception ex)
            {
                Status("クリップボードに入れられませんでした: " + ex.Message);
                return;
            }

            Status("リンクをコピーしました: " + label + "（本文に貼ると、そこからのリンクになります）");
        }

        /// <summary>コピーした見出しへのリンクを、貼る先の文書から見たリンクにして入れる。</summary>
        private void PasteHeadingLink(string data, MarkdownView view)
        {
            var parts = data.Split('\n');
            if (parts.Length < 3) return;
            if (!CanInsertInto(view)) return;

            if (WordPressLinkOf(view) != null)
            {
                Status("WordPress の記事には、手元の文書へのリンクは入れられません。");
                return;
            }

            var path = parts[0];
            var anchor = parts[1];
            var label = parts[2];

            string target;
            if (SamePath(view.FilePath, path))
            {
                target = anchor.Length > 0 ? "#" + anchor : Path.GetFileName(path);
            }
            else
            {
                target = ToRelativePath(Path.GetDirectoryName(view.FilePath), path) + (anchor.Length > 0 ? "#" + anchor : string.Empty);
            }

            view.InsertAtCaret(LinkText(label, target));
            Status("リンクを入れました: " + label);
        }

        private static string LinkText(string label, string target)
        {
            return "[" + EscapeLabel(label) + "](" + ToLinkTarget(target) + ")";
        }

        /// <summary>
        /// ランチャー・ファイラーのスクリプト（.bat・.cmd・.ps1）を別の窓で動かす（2026-10-30）。
        /// .bat・.cmd はダブルクリックと同じ（コマンドプロンプトの窓）。.ps1 は Windows に任せるとメモ帳が開くので、PowerShell の窓で動かす。
        /// 実行ポリシーで断られないよう、その実行だけ Bypass にする（利用者が自分で登録して押したものなので）。
        /// 本文のリンクからは使わない（リンクの .ps1 を押しただけで動かさない。リンクは Launch）。
        /// エディタの画面に頼らない（2026-12-08。エディタをしまっていても、ランチャーから動かすのにエディタを出さない）。status は知らせる先。
        /// </summary>
        private static void RunScript(string script, Action<string> status)
        {
            if (!string.Equals(Path.GetExtension(script), ".ps1", StringComparison.OrdinalIgnoreCase))
            {
                Launch(script, status);
                return;
            }

            try
            {
                var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                var start = new ProcessStartInfo(powershell, "-NoLogo -ExecutionPolicy Bypass -File \"" + script + "\"");
                start.UseShellExecute = true;   // 自分の窓を持たせる

                var folder = Path.GetDirectoryName(script);
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) start.WorkingDirectory = folder;

                Process.Start(start);
            }
            catch (Exception ex)
            {
                status("動かせませんでした: " + ex.Message);
            }
        }

        /// <summary>
        /// 外部の画像を取ってきて、クリップボードに入れる（裏のスレッドで取る）。ファイルには保存しない。
        /// "PNG" 形式（透明を保つ。PNG ならそのままのバイト列）と、ふつうの画像の形式の両方で入れる。
        /// このエディタの貼り付け（Ctrl+V）は "PNG" を先に使う。描画ソフト（ペイントなど）はふつうの画像の形式を使う。
        /// </summary>
        private async void CopyRemoteImage(string url)
        {
            Status("画像を取ってきています… " + url);

            byte[] data;
            BitmapSource image;
            try
            {
                data = await System.Threading.Tasks.Task.Run(() =>
                {
                    System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
                    var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                    request.UserAgent = "Tsuzuri";
                    request.Timeout = 30000;
                    request.ReadWriteTimeout = 30000;

                    using (var response = request.GetResponse())
                    using (var stream = response.GetResponseStream())
                    using (var memory = new MemoryStream())
                    {
                        stream.CopyTo(memory);
                        return memory.ToArray();
                    }
                });

                using (var stream = new MemoryStream(data))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames[0];
                    image = ImageOrientation.Apply(frame, ImageOrientation.Read(frame));   // 写真の向きの印を直してから（9章）
                    image.Freeze();
                }
            }
            catch (Exception ex)
            {
                Status("画像を取ってこられませんでした: " + ex.Message);
                return;
            }

            // PNG はそのままのバイト列を使う（向きの印を持たないので直す必要が無く、作り直すと透明や色が変わりかねない）。
            // JPEG などは、向きを直した画像から PNG を作る。
            var isPng = data.Length > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;
            var png = isPng ? data : null;
            if (png == null)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var memory = new MemoryStream())
                {
                    encoder.Save(memory);
                    png = memory.ToArray();
                }
            }

            var dataObject = new DataObject();
            dataObject.SetImage(image);
            dataObject.SetData("PNG", new MemoryStream(png));

            try
            {
                Clipboard.SetDataObject(dataObject, true);
            }
            catch (COMException)
            {
                // ほかのアプリがクリップボードを開いている。少し待ってもう一度だけ。
                try
                {
                    await System.Threading.Tasks.Task.Delay(200);
                    Clipboard.SetDataObject(dataObject, true);
                }
                catch (Exception ex)
                {
                    Status("クリップボードに入れられませんでした: " + ex.Message);
                    return;
                }
            }

            Status("画像をクリップボードに入れました（" + image.PixelWidth + "×" + image.PixelHeight + "）。描画ソフトに貼って直し、ここに貼り直せばアップロードで上がります。");
        }

        private void Launch(string target)
        {
            Launch(target, Status);
        }

        /// <summary>Windows に任せて開く・起動する（エディタの画面に頼らない。status は知らせる先）。</summary>
        internal static void Launch(string target, Action<string> status)
        {
            try
            {
                // 作業フォルダはそのファイルの場所にする。バッチが自分の隣のファイルを相対パスで探せるように。
                var start = new ProcessStartInfo(target);
                start.UseShellExecute = true;

                var folder = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) start.WorkingDirectory = folder;

                Process.Start(start);

                // 頼んだだけで、窓が出るまで間がある。開くまでの印を出す（画面のスレッドから呼ばれたときだけ）
                if (Application.Current != null && Application.Current.Dispatcher.CheckAccess())
                {
                    _openingExternal = true;
                    BeginOpening();
                    string name;
                    try
                    {
                        name = target.IndexOf("://", StringComparison.Ordinal) > 0 || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? target : Path.GetFileName(target.TrimEnd('\\', '/'));
                    }
                    catch (ArgumentException)
                    {
                        name = target;
                    }
                    if (string.IsNullOrEmpty(name)) name = target;
                    status("開いています…: " + (name.Length > 120 ? name.Substring(0, 120) + "…" : name));
                }
            }
            catch (Exception ex)
            {
                EndOpening();
                status("開けませんでした: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------
        // 本文へのドロップ = リンク挿入（SPEC 9章）
        //
        // 落としたファイルは、文書の添付フォルダ（.ファイル名/）に写して取り込み、そこを指すリンクを書く（Localize）。元のファイルは動かさない。
        // .md は文書なので取り込まず、元の場所を指すリンクにする。
        //
        // AvalonEdit も自前でドロップを受け取るため、Preview（親から子へ降りる
        // 経路）で先に捕まえて Handled にする。そうしないとエディタが
        // ファイルのパスをただの文字列として貼り付けてしまう。
        // ---------------------------------------------------------------

        /// <summary>
        /// 入る・動く・落とすの全部を、素の経路と処理済みの経路の両方で受ける。
        /// どれか1つでも届けば動くようにしておく。
        /// </summary>
        private void AddDropHandlers(TextArea area)
        {
            AddDropHandlers(area, () => this);
        }

        /// <summary>
        /// host は、落としたときに頼むエディタの画面（そのときに選ぶ）。メールを書く画面の本文はメーラーのウィンドウにあって、どのエディタの画面のものでもないので、
        /// そのときのエディタの画面（Editor）に頼む（2026-12-08。組み替えの 1b）。
        /// </summary>
        private static void AddDropHandlers(TextArea area, Func<MainWindow> host)
        {
            var over = new DragEventHandler((sender, e) => { var window = host(); if (window != null) window.Editor_DragOver(sender, e); });
            var drop = new DragEventHandler((sender, e) => { var window = host(); if (window != null) window.Editor_Drop(sender, e); });

            area.AddHandler(DragDrop.PreviewDragEnterEvent, over, true);
            area.AddHandler(DragDrop.PreviewDragOverEvent, over, true);
            area.AddHandler(DragDrop.DragEnterEvent, over, true);
            area.AddHandler(DragDrop.DragOverEvent, over, true);

            area.AddHandler(DragDrop.PreviewDropEvent, drop, true);
            area.AddHandler(DragDrop.DropEvent, drop, true);
        }

        /// <summary>
        /// メールを書く画面の本文に、落とす・貼るの受け手を付ける（2026-12-08 のレビュー）。書く画面はメーラーのウィンドウにあって、どのエディタの画面のものでもないので、
        /// エディタの画面に頼らない（前はそのときのエディタの画面に頼んでいて、エディタの画面が無いと黙って効かず、知らせもエディタの下の段に出ていた）。
        /// </summary>
        internal static void AddComposeHandlers(TextArea area)
        {
            var over = new DragEventHandler(Compose_DragOver);
            var drop = new DragEventHandler(Compose_Drop);
            area.AddHandler(DragDrop.PreviewDragEnterEvent, over, true);
            area.AddHandler(DragDrop.PreviewDragOverEvent, over, true);
            area.AddHandler(DragDrop.DragEnterEvent, over, true);
            area.AddHandler(DragDrop.DragOverEvent, over, true);
            area.AddHandler(DragDrop.PreviewDropEvent, drop, true);
            area.AddHandler(DragDrop.DropEvent, drop, true);
            CommandManager.AddPreviewCanExecuteHandler(area, Compose_CanPaste);
            CommandManager.AddPreviewExecutedHandler(area, Compose_Paste);
        }

        private static object _composeHandledDrop;

        private static void Compose_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;   // 文字のドラッグは AvalonEdit に任せる
            e.Handled = true;
            try
            {
                e.Effects = MailHost.ComposeEditor != null && GetDroppedFiles(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
            }
            catch (Exception)
            {
                e.Effects = DragDropEffects.None;
            }
        }

        private static void Compose_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            if (ReferenceEquals(_composeHandledDrop, e.Data)) return;   // 素の経路と処理済みの経路の両方で呼ばれるので、二重に入れない
            _composeHandledDrop = e.Data;
            try
            {
                InsertFiles(GetDroppedFiles(e), MailHost.ComposeEditor, MailHost.MailStatus);
            }
            catch (Exception ex)
            {
                MailHost.MailStatus("ドロップで例外: " + ex.GetType().Name + " — " + ex.Message);
            }
        }

        private static void Compose_CanPaste(object sender, CanExecuteRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Paste) return;
            if (!HasAttachmentOnClipboard()) return;
            e.CanExecute = true;
            e.Handled = true;
        }

        private static void Compose_Paste(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Paste) return;
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    e.Handled = true;
                    InsertFiles(Clipboard.GetFileDropList().Cast<string>().Where(File.Exists).ToArray(), MailHost.ComposeEditor, MailHost.MailStatus);
                    return;
                }
                if (Clipboard.ContainsText()) return;   // 文字もあるなら文字を優先する（文書と同じ）
                var png = ReadClipboardPng();
                if (png == null) return;
                e.Handled = true;
                InsertPastedImage(png, MailHost.ComposeEditor, MailHost.MailStatus);
            }
            catch (Exception ex)
            {
                e.Handled = true;
                MailHost.MailStatus("貼り付けで例外: " + ex.GetType().Name + " — " + ex.Message);
            }
        }

        private MarkdownView OwnerOf(object sender)
        {
            var area = sender as TextArea;
            if (area == null) return null;

            foreach (var view in _stack)
            {
                if (ReferenceEquals(view.TextArea, area)) return view;
            }

            // メールを書く画面の本文（2026-11-29。画像の貼り付け・ファイルの取り込みは文書と同じ）
            var compose = MailHost.ComposeEditor;
            if (compose != null && ReferenceEquals(compose.TextArea, area)) return compose;

            return null;
        }

        private void Editor_DragOver(object sender, DragEventArgs e)
        {
            // 文字のドラッグ（選択範囲を掴んで移動・Ctrl でコピー）は AvalonEdit に任せる。
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            e.Handled = true;

            try
            {
                var view = OwnerOf(sender);
                var paths = GetDroppedFiles(e);
                var ready = view != null && !string.IsNullOrEmpty(view.FilePath) && paths.Length > 0;

                e.Effects = ready ? DragDropEffects.Copy : DragDropEffects.None;
            }
            catch (Exception ex)
            {
                e.Effects = DragDropEffects.None;
                Status("ドラッグ中に例外: " + ex.GetType().Name + " — " + ex.Message);
            }
        }

        private void Editor_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            e.Handled = true;

            // 素の経路と処理済みの経路の両方で呼ばれるので、二重に挿さないようにする。
            if (ReferenceEquals(_handledDrop, e.Data)) return;
            _handledDrop = e.Data;

            try
            {
                InsertFiles(GetDroppedFiles(e), OwnerOf(sender));
            }
            catch (Exception ex)
            {
                Status("ドロップで例外: " + ex.GetType().Name + " — " + ex.Message);
            }
        }

        /// <summary>
        /// 添付フォルダのある文書か（2026-11-08）。Claude が読むファイルのボタンから添付フォルダ無しで開いた文書なら、what（「画像を貼れません」など）を知らせて false。
        /// </summary>
        private static bool HasAttachmentFolder(MarkdownView view, string what, Action<string> status)
        {
            if (view == null || !Attachments.IsBare(view.FilePath)) return true;

            status((Attachments.IsPlainText(view.FilePath) ? "テキストファイル（.txt）" : "添付フォルダを作らずに開いた文書") + "には添付フォルダが無いので、" + what + "。");
            return false;
        }

        private bool CanInsertInto(MarkdownView view)
        {
            return CanInsertInto(view, Status);
        }

        private static bool CanInsertInto(MarkdownView view, Action<string> status)
        {
            if (view != null && view.IsReadOnly)
            {
                status("このページはファイルから消えているため、入れられません。");
                return false;
            }

            if (view != null && !string.IsNullOrEmpty(view.FilePath)) return true;

            status("リンクを入れる本文がありません。先にファイルを開いてください。");
            return false;
        }

        private void InsertFiles(string[] paths, MarkdownView view)
        {
            InsertFiles(paths, view, Status);
        }

        /// <summary>ファイルを取り込んでリンクを入れる（status は知らせる先。メールを書く画面の本文ならメーラーの下の段）。</summary>
        private static void InsertFiles(string[] paths, MarkdownView view, Action<string> status)
        {
            if (paths.Length == 0) return;
            if (!CanInsertInto(view, status)) return;

            var newLine = view.NewLine;
            var text = new StringBuilder();

            // テキストファイル（2026-11-21）は、取り込まずにファイルの場所をそのまま入れる（Markdown のリンクにしない）
            if (view.IsPlain)
            {
                view.InsertAtCaret(string.Join(newLine, paths));
                status(paths.Length == 1 ? "ファイルの場所を入れました。" : paths.Length + " 個のファイルの場所を入れました。");
                return;
            }

            // 1つでも取り込めなければ、何も入れない。元の場所を指すリンクで代えると、文書と添付が離れてしまう。
            try
            {
                for (var i = 0; i < paths.Length; i++)
                {
                    if (i > 0) text.Append(newLine);
                    text.Append(BuildFileLink(view.FilePath, paths[i]));
                }
            }
            catch (Exception ex)
            {
                status("取り込めなかったため、リンクを入れませんでした: " + ex.Message);
                return;
            }

            view.InsertAtCaret(text.ToString());

            status(paths.Length == 1
                ? "リンクを挿入しました: " + paths[0]
                : paths.Length + " 件のリンクを挿入しました。");
        }

        // ---------------------------------------------------------------
        // クリップボードからの貼り付け（SPEC 9章）
        //
        // ファイルと画像はドロップと同じく添付フォルダに取り込んでリンクを入れる。
        // 文字は AvalonEdit の貼り付けにそのまま任せる。
        // ---------------------------------------------------------------

        private void AddPasteHandlers(TextArea area)
        {
            AddPasteHandlers(area, () => this);
        }

        /// <summary>host は、貼り付けるときに頼むエディタの画面（AddDropHandlers と同じ）。</summary>
        private static void AddPasteHandlers(TextArea area, Func<MainWindow> host)
        {
            CommandManager.AddPreviewCanExecuteHandler(area, (sender, e) => { var window = host(); if (window != null) window.Editor_CanPaste(sender, e); });
            CommandManager.AddPreviewExecutedHandler(area, (sender, e) => { var window = host(); if (window != null) window.Editor_Paste(sender, e); });
        }

        /// <summary>
        /// AvalonEdit は文字があるときしか貼り付けを許さない。
        /// 画像だけのクリップボードでは Ctrl+V が素通りするので、ここで許す。
        /// </summary>
        private void Editor_CanPaste(object sender, CanExecuteRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Paste) return;
            if (!HasAttachmentOnClipboard()) return;

            e.CanExecute = true;
            e.Handled = true;
        }

        private void Editor_Paste(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Paste) return;

            try
            {
                // テキストファイル（2026-11-21）は、見出しへのリンクにも画像の取り込みにもしない（文字はそのまま貼る）。ファイルは場所を入れる
                var target = OwnerOf(sender);
                if (target != null && target.IsPlain && !Clipboard.ContainsFileDropList()) return;

                // 行番号の右クリックでコピーした見出しへのリンク（文字も一緒に入っているので、文字より先に見る）。
                if (Clipboard.ContainsData(HeadingLinkFormat))
                {
                    var link = Clipboard.GetData(HeadingLinkFormat) as string;
                    if (link != null)
                    {
                        e.Handled = true;
                        PasteHeadingLink(link, OwnerOf(sender));
                        return;
                    }
                }

                if (Clipboard.ContainsFileDropList())
                {
                    e.Handled = true;

                    var paths = Clipboard.GetFileDropList().Cast<string>().Where(File.Exists).ToArray();
                    InsertFiles(paths, OwnerOf(sender));
                    return;
                }

                // 文字もあるなら文字を優先する。Excel や Word は文字と一緒に
                // 表の絵も載せるので、画像を先に見ると表が画像で貼られてしまう。
                if (Clipboard.ContainsText()) return;

                var png = ReadClipboardPng();
                if (png == null) return;

                e.Handled = true;
                InsertPastedImage(png, OwnerOf(sender));
            }
            catch (Exception ex)
            {
                e.Handled = true;
                Status("貼り付けで例外: " + ex.GetType().Name + " — " + ex.Message);
            }
        }

        /// <summary>取り込んでリンクにすべきものがクリップボードにあるか。</summary>
        private static bool HasAttachmentOnClipboard()
        {
            try
            {
                if (Clipboard.ContainsFileDropList()) return true;
                if (Clipboard.ContainsText()) return false;

                return Clipboard.ContainsData("PNG") || Clipboard.ContainsImage();
            }
            catch (Exception)
            {
                // 他のアプリがクリップボードを握っていると例外になる。
                return false;
            }
        }

        /// <summary>
        /// クリップボードの画像を PNG のバイト列で取り出す。
        ///
        /// "PNG" 形式があればそのまま使う。Bitmap 形式から作り直すと、
        /// 透明部分が黒くつぶれたり全体が透明になったりすることがある。
        /// </summary>
        private static byte[] ReadClipboardPng()
        {
            if (Clipboard.ContainsData("PNG"))
            {
                var stream = Clipboard.GetData("PNG") as MemoryStream;
                if (stream != null) return stream.ToArray();
            }

            if (!Clipboard.ContainsImage()) return null;

            var image = Clipboard.GetImage();
            if (image == null) return null;

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));

            using (var output = new MemoryStream())
            {
                encoder.Save(output);
                return output.ToArray();
            }
        }

        /// <summary>貼り付けた画像を添付フォルダに保存し、カーソル位置にリンクを入れる。</summary>
        private void InsertPastedImage(byte[] png, MarkdownView view)
        {
            InsertPastedImage(png, view, Status);
        }

        private static void InsertPastedImage(byte[] png, MarkdownView view, Action<string> status)
        {
            if (!CanInsertInto(view, status) || !HasAttachmentFolder(view, "画像を貼れません", status)) return;

            string folder, name;

            try
            {
                // フォルダは開いたときに必ずある（SPEC 4章）。ここでは作らない。
                folder = Attachments.FolderOf(view.FilePath);

                name = "貼り付け " + DateTime.Now.ToString("yyyy-MM-dd HHmmss") + ".png";
                if (File.Exists(Path.Combine(folder, name))) name = UniqueName(folder, name);

                // 万一同じ名前が先にできていても上書きしない。一時ファイルから置く（SafeFile）
                var path = Path.Combine(folder, name);
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("添付フォルダがありません: " + folder);
                if (!SafeFile.CreateNew(path, png)) throw new IOException(name + " がもうあります。");   // 上書きしない名前替えで置く（2026-12-08）
            }
            catch (Exception ex)
            {
                status("画像を保存できませんでした: " + ex.Message);
                return;
            }

            var label = Path.GetFileNameWithoutExtension(name);
            view.InsertAtCaret("![" + EscapeLabel(label) + "](" + ToLinkTarget(name) + ")");

            status("画像を取り込みました: " + Path.GetFileName(folder) + "/" + name);
        }

        private static string BuildFileLink(string documentPath, string source)
        {
            var label = Path.GetFileNameWithoutExtension(source);
            var target = Localize(documentPath, source);
            var prefix = IsImage(source) ? "!" : string.Empty;

            return prefix + "[" + EscapeLabel(label) + "](" + ToLinkTarget(target) + ")";
        }

        /// <summary>
        /// 文書の隣の、文書と同じ名前のフォルダに取り込み、そこからの相対パスを返す（SPEC 9章）。
        /// リンクにはフォルダ名を書かない。文書の名前を変えてフォルダも揃えたとき、切れないように。
        ///
        /// 文書と添付が同じ場所にあるので、まとめてどこへ移しても切れない。
        /// 実行ファイルの隣に集めると、文書が外にあるときに長い相対パスになり、
        /// 文書か実行ファイルのどちらかを動かした時点で切れてしまう。
        /// </summary>
        private static string Localize(string documentPath, string source)
        {
            var baseDirectory = Path.GetDirectoryName(documentPath);

            // Markdown は文書なので取り込まない。複製すると本体が二つに分かれる。
            if (IsMarkdown(source)) return ToRelativePath(baseDirectory, source);

            // 添付フォルダ無しで開いた文書（Claude が読むファイルのボタンから。2026-11-08）には取り込めない。InsertFiles が知らせて止める。
            if (Attachments.IsBare(documentPath))
                throw new InvalidOperationException((Attachments.IsPlainText(documentPath) ? "テキストファイル（.txt）" : "添付フォルダを作らずに開いた文書") + "には添付フォルダが無いので、ファイルを取り込めません");

            var folder = Attachments.FolderOf(documentPath);

            // すでに添付フォルダの中のものは取り込み直さない。
            if (IsInside(folder, source)) return ToRelativePath(folder, source);

            // フォルダは開いたときに必ずある（SPEC 4章）。ここでは作らない。取り込めなければ例外（InsertFiles が止める）。
            var name = Path.GetFileName(source);
            var destination = Path.Combine(folder, name);

            // 新しく置くファイルは、置く所で上書きを断る（確かめてから置くまでの間に、同期や AI が同じ名前を作っても消さない。2026-12-09 のレビュー）。
            // 先にできていたら、中身が同じならそれを使い、違えば別名で
            if (!File.Exists(destination) && ImportCopy(source, destination)) return name;
            if (File.Exists(destination) && SameContent(destination, source)) return name;
            for (var tries = 0; tries < 20; tries++)
            {
                name = UniqueName(folder, Path.GetFileName(source));
                if (ImportCopy(source, Path.Combine(folder, name))) return name;
            }
            throw new IOException("添付フォルダに置けませんでした（同じ名前のファイルが次々にできました）: " + Path.GetFileName(source));
        }

        /// <summary>
        /// 添付フォルダに写す（SafeFile。一時ファイルから置く）。File.Copy と同じく、更新時刻は元のものにする（SameContent は大きさと更新時刻で同じものとみなす）。
        /// フォルダは作らない（無ければ投げる）。
        /// </summary>
        /// <summary>新しいファイル destination として写す。もうあれば触れずに false。</summary>
        private static bool ImportCopy(string source, string destination)
        {
            var folder = Path.GetDirectoryName(destination);
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("添付フォルダがありません: " + folder);
            if (!SafeFile.CopyNew(source, destination)) return false;
            SafeFile.Retry(() => File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source)));
            return true;
        }

        /// <summary>
        /// 同じものか。大きさと更新時刻が違えば違うもの。同じなら中身を比べる（2026-11-29 のレビュー。前は大きさと更新時刻だけで決め、
        /// 時刻を残して写した別の中身のファイルを同じとみなし、取り込んだつもりの添付が古い中身を指した）。
        /// </summary>
        private static bool SameContent(string a, string b)
        {
            try
            {
                var left = new FileInfo(a);
                var right = new FileInfo(b);

                if (left.Length != right.Length || left.LastWriteTimeUtc != right.LastWriteTimeUtc) return false;
                using (var first = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var second = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var one = new byte[81920];
                    var two = new byte[81920];
                    while (true)
                    {
                        var n = ReadFull(first, one);
                        var m = ReadFull(second, two);
                        if (n != m) return false;
                        if (n == 0) return true;
                        for (var i = 0; i < n; i++)
                            if (one[i] != two[i]) return false;
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>buffer が埋まるか終わりまで読む（読めた数）。</summary>
        private static int ReadFull(Stream stream, byte[] buffer)
        {
            var total = 0;
            while (total < buffer.Length)
            {
                var n = stream.Read(buffer, total, buffer.Length - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        private static string UniqueName(string folder, string name)
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);

            for (var n = 2; n < 1000; n++)
            {
                var candidate = stem + " (" + n + ")" + extension;
                if (!File.Exists(Path.Combine(folder, candidate))) return candidate;
            }

            return Guid.NewGuid().ToString("N") + extension;
        }

        private static bool IsInside(string folder, string path)
        {
            try
            {
                var full = Path.GetFullPath(folder);
                var separator = Path.DirectorySeparatorChar.ToString();

                if (!full.EndsWith(separator, StringComparison.Ordinal)) full += separator;

                return Path.GetFullPath(path).StartsWith(full, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 同じドライブにあれば相対パス、違えば絶対パスにする。
        /// .NET Framework には Path.GetRelativePath が無いので Uri で求める。
        ///
        /// 区切りは必ず "/" にする。Markdown ではバックスラッシュがエスケープ文字なので、
        /// Windows のパスをそのまま書くと \\Mac\Home のような先頭が1文字に潰れて壊れる。
        /// Windows は "/" 区切りのパスも受け付けるため、これで両立する。
        /// </summary>
        private static string ToRelativePath(string baseDirectory, string target)
        {
            try
            {
                if (!string.Equals(Path.GetPathRoot(baseDirectory), Path.GetPathRoot(target),
                        StringComparison.OrdinalIgnoreCase))
                    return Slashes(target);

                var separator = Path.DirectorySeparatorChar.ToString();
                if (!baseDirectory.EndsWith(separator, StringComparison.Ordinal))
                    baseDirectory += separator;

                var relative = new Uri(baseDirectory).MakeRelativeUri(new Uri(target));

                return Slashes(Uri.UnescapeDataString(relative.ToString()));
            }
            catch (UriFormatException)
            {
                return Slashes(target);
            }
            catch (ArgumentException)
            {
                return Slashes(target);
            }
        }

        private static string Slashes(string path)
        {
            return path.Replace('\\', '/');
        }

        private static bool IsMarkdown(string path)
        {
            var extension = Path.GetExtension(path);

            return string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".markdown", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsImage(string path)
        {
            var extension = Path.GetExtension(path);
            if (string.IsNullOrEmpty(extension)) return false;

            switch (extension.ToLowerInvariant())
            {
                case ".png":
                case ".jpg":
                case ".jpeg":
                case ".gif":
                case ".bmp":
                case ".webp":
                case ".svg":
                    return true;
                default:
                    return false;
            }
        }

        private static string[] GetDroppedFiles(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return new string[0];

            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            return paths == null ? new string[0] : paths.Where(File.Exists).ToArray();
        }
    }
}
