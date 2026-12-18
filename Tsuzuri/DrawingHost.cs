using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 図エディタ（2026-11-23。SPEC 8.4.3。利用者の考え）。
    //
    // 2026-12-04 から、つまみで出す独立したウィンドウ（Views/AppWindow。アプリに1つ。MainWindow.AppWindows.cs。利用者の判断）。
    // 2026-12-07 から、図をタブでいくつでも開ける（利用者の判断: 図エディタを、文書に図を入れてからでないと使えない道具でなく、それだけで使えるものにする）。
    // ・図を作るのは図エディタから（上のタブの並びの「＋ 新しい図」。図エディタを出したときに図が1つも無ければ、新しい図を1つ開く）。前はツールバーの「図を追加」で作った
    // ・新しい図は、文書に入れるまで Tsuzuri の作業用のフォルダ（%LOCALAPPDATA%\Tsuzuri\drawings\）に置く。「カーソル位置に挿入」で、
    //   最後にカーソルを置いた本文（文書か、メールを書く画面）の添付フォルダに書き、カーソルの位置にリンクを入れて、そのタブを閉じる
    // ・本文の図を押すと、図エディタのタブで開く（もう開いていれば、そのタブに切り替える）
    // ・Claude に話しかけた時点で、開いている図をそれぞれ .json（と .png）に書いてから渡す（FlushDrawingForAi）。Claude はファイルを読んで書き換える
    // ・Claude などがその .json を書き換えたら、図エディタに読み込む（ReloadDrawingIfChanged）。元に戻すの1段になり、Ctrl+Z で戻せる
    // ・保存せずに閉じたら、開く前の .json・.png に戻す（開いたときに中身を取っておく。Claude が書き換えた分も戻す。新しい図なら作業用のフォルダを消す）
    // 前は本体と同じ位置・大きさの別の窓（ShowDialog）→ アウトラインと本文をまとめて覆う部品（DrawingHost。2026-11-23〜12-04）→ 図が1つだけの独立したウィンドウ（〜2026-12-07）。
    internal static partial class DrawingHost
    {
        /// <summary>図エディタで開いている図（タブ1つ）。</summary>
        internal sealed class DrawingSession
        {
            public DrawingEditor.DrawingEditorView View;

            /// <summary>タブに出す名前（文書の図は名前、新しい図は「新しい図 1」など）。</summary>
            public string Name;

            /// <summary>タブの並びの、この図のつまみ。</summary>
            public Border Tab;
            public TextBlock TabText;

            /// <summary>メールを書く画面のメールの本文の図か（本文の図を押して開いた。作業用のフォルダの中。2026-12-04）。</summary>
            public bool ForCompose;

            /// <summary>
            /// 閉じたメールの本文の図を、保存していない手直しごと残したもの（2026-12-15 のレビュー）。メールの中身なので、残した先のフォルダにも AI に渡さない目印を置き、Claude に書き出さない
            /// （前は、ふつうの新しい図として残していて、次に Claude に話しかけたときに .json と .png が書き出された）。利用者が「カーソル位置に挿入」で文書に入れれば、その文書の図になる。
            /// </summary>
            public bool FromMail;

            /// <summary>図を置くフォルダ（文書の添付フォルダ。新しい図なら作業用のフォルダ）と名前（拡張子なし）。</summary>
            public string Folder;
            public string Stem;

            /// <summary>まだ文書に入れていない新しい図（作業用のフォルダにある。「カーソル位置に挿入」で文書に入れる。2026-12-07）。</summary>
            public bool IsNew;

            /// <summary>
            /// 図の付箋として描き始めた新しい図（2026-12-15。セッションの切り替えの「＋ 図」）なら、置く先の付箋のフォルダと、そのターミナルの呼び名。ほかは null。
            /// 「カーソル位置に挿入」の代わりに「保存」を出し、保存でそのフォルダに置く（NotesHost.cs）。
            /// </summary>
            public string NoteFolder;
            public string NoteOwner;

            /// <summary>付箋の列から開いた図（「＋ 図」か、図の付箋のカード）。閉じたら、エディタではなくセッションの切り替えへ戻す。</summary>
            public bool FromNotes;

            /// <summary>「カーソル位置に挿入」で入れた先（閉じたあと、そこへキーを戻す）。</summary>
            public MarkdownView InsertedInto;

            /// <summary>Tsuzuri が尋ねずに閉じた（メールを書く画面を閉じたとき）。閉じたあと、キーをどこへも移さない。</summary>
            public bool Quiet;

            /// <summary>開く前の .json・.png の中身（保存せずに閉じたら戻す）。PngExisted が false なら .png は無かった。</summary>
            public byte[] OriginalJson;
            public byte[] OriginalPng;
            public bool PngExisted;
            public DateTime OriginalStamp;

            /// <summary>最後に自分で書いた・読み込んだときの .json の更新時刻と中身（それと違えば、ほかで書き換わった）。</summary>
            public DateTime KnownStamp;
            public string KnownJson;

            /// <summary>
            /// そのときのファイルの中身のハッシュ（KnownStamp と組。無ければ null）。更新時刻が同じでも中身が違えば、ほかで書き換わったとみなす
            /// （2026-11-29 のレビュー。更新時刻が粗い場所・同じ時刻を付け直す道具では、時刻だけでは書き換えを見落とし、上書きした）。
            /// </summary>
            public string KnownHash;

            /// <summary>
            /// ほかで書き換わったのに図エディタに読み込めなかった .json の更新時刻（無ければ MinValue）。ファイルがこのままの間は、図エディタの図で黙って上書きしない
            /// （AI に渡すための書き出しはしない。保存・保存せずに閉じるときは尋ねる。2026-11-27 のレビュー。前は「読んだ」ことにして、次の書き出しで古い図を書き戻した）。
            /// </summary>
            public DateTime UnreadableStamp = DateTime.MinValue;
            public string UnreadableReason;

            /// <summary>開いてから、AI に渡すために .json を書いた。</summary>
            public bool Wrote;

            /// <summary>今回の頼みの前に、図エディタの今の図をファイルに書けた（書かなくても同じだった）か。今の状態の書き方を変える。</summary>
            public bool FileIsCurrent;

            public string JsonPath
            {
                get { return Path.Combine(Folder, Stem + ".json"); }
            }

            public string PngPath
            {
                get { return Path.Combine(Folder, Stem + ".png"); }
            }
        }

        /// <summary>図エディタで開いている図（タブの並びの順。アプリに1つの図エディタ）。</summary>
        private static readonly List<DrawingSession> _drawings = new List<DrawingSession>();

        /// <summary>図エディタで開いている図（読むだけ。今の状態の段・閉じる前の確かめ・AI に書かせてよいフォルダに使う）。</summary>
        internal static IReadOnlyList<DrawingSession> OpenDrawings
        {
            get { return _drawings; }
        }

        /// <summary>図エディタで見えている図（選んでいるタブ）。図を開いていなければ null。</summary>
        private static DrawingSession _drawing;

        /// <summary>図エディタで見えている図（選んでいるタブ）。図を開いていなければ null。</summary>
        internal static DrawingSession CurrentDrawing
        {
            get { return _drawing; }
        }

        /// <summary>開いている図のどれも、ファイルが今の図と合っているか分からなくなった（Claude が書いたあと、画面のスレッドで確かめられなかったとき）。</summary>
        internal static void MarkDrawingFilesStale()
        {
            foreach (var drawing in _drawings) drawing.FileIsCurrent = false;
        }

        /// <summary>新しい図の番号（「新しい図 1」など。起動している間の通し番号）。</summary>
        private static int _drawingNumber;

        /// <summary>図エディタのウィンドウ（初めて出すときに作る）。</summary>
        private static AppWindow _drawingWindow;

        /// <summary>図エディタのウィンドウ（まだ作っていなければ null）。閉じる前に前へ出す・起動のときの下ごしらえに渡す。</summary>
        internal static AppWindow DrawingWindow
        {
            get { return _drawingWindow; }
        }

        /// <summary>図エディタのウィンドウの下の行に知らせを出す（ウィンドウをまだ作っていなければ何もしない）。</summary>
        internal static void DrawingWindowStatus(string message)
        {
            if (_drawingWindow != null) _drawingWindow.Status(message);
        }

        /// <summary>図エディタのウィンドウの中身（上にタブの並び、その下に見えている図）。</summary>
        private static StackPanel _drawingStrip;
        private static ContentControl _drawingBody;

        /// <summary>
        /// 最後にカーソルを置いた本文が、メールを書く画面の本文か（2026-12-07。「カーソル位置に挿入」の入れ先。false ならエディタの前の画面の文書）。
        /// 書く画面の本文にキーボードが来たら true、エディタの画面を押した・打ったら false。
        /// </summary>
        private static bool _caretInCompose;

        /// <summary>カーソルがメールを書く画面の本文にあるか、を覚える（書く画面を触ったら true、閉じたら false。Mail/MailHost.Compose.cs から）。</summary>
        internal static void SetCaretInCompose(bool inCompose)
        {
            _caretInCompose = inCompose;
        }

        /// <summary>図エディタで、メールを書く画面の本文の図を開いているか（開いている間、Claude に本文を直させない）。</summary>
        internal static bool ComposeDrawingOpen
        {
            get { return _drawings.Any(drawing => drawing.ForCompose); }
        }

        /// <summary>新しい図を置く作業用のフォルダ（文書に入れるまで。AI が読み書きできる）。</summary>
        internal static string DrawingWorkStore
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "drawings"); }
        }

        /// <summary>図エディタの確かめのダイアログの親（図エディタのウィンドウを出していればその前に出す）。</summary>
        internal static Window DrawingDialogOwner
        {
            get { return MainWindow.DialogOwnerFor(_drawingWindow); }
        }

        /// <summary>図エディタのウィンドウを出しているか。</summary>
        internal static bool DrawingShown
        {
            get { return _drawingWindow != null && _drawingWindow.IsShown; }
        }

        /// <summary>図エディタのウィンドウを出して前に出す（図を1つも開いていなければ、新しい図を1つ開く。2026-12-07）。</summary>
        internal static void ShowDrawingWindow()
        {
            EnsureDrawingWindow();
            if (_drawings.Count == 0)
            {
                NewDrawing();
                return;
            }
            AppCore.ShowAppWindow(_drawingWindow, true);
            if (_drawing != null) _drawing.View.FocusCanvas();
        }

        internal static void EnsureDrawingWindow()
        {
            if (_drawingWindow != null) return;

            // 上のタブの並び（図の名前と ×）と、その右の「＋ 新しい図」
            _drawingStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
            var add = new Button
            {
                Content = "＋ 新しい図",
                ToolTip = "新しい図をタブで開く。描いたら「カーソル位置に挿入」で、最後にカーソルを置いた本文に入れる",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 2),
                Style = Application.Current.TryFindResource("ToolButton") as Style,
            };
            add.Click += delegate { NewDrawing(); };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_drawingStrip);
            row.Children.Add(add);
            var scroll = new ScrollViewer
            {
                Content = row,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
            };
            // 右端に「AI に見せる」「停止」（Claude が図エディタのウィンドウを画面で見る許し。DrawingHost.Screen.cs）
            var top = new DockPanel { LastChildFill = true };
            var show = BuildDrawingScreenButtons();
            DockPanel.SetDock(show, Dock.Right);
            top.Children.Add(show);
            top.Children.Add(scroll);
            var bar = new Border
            {
                Child = top,
                Padding = new Thickness(6, 4, 6, 0),
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("FrameBorder"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            DockPanel.SetDock(bar, Dock.Top);
            _drawingBody = new ContentControl { Focusable = false };
            // 見せている間は、図の周りに赤い枠（ブラウザのページの枠と同じ）
            _drawingFrame = new Border { BorderThickness = new Thickness(3), BorderBrush = Brushes.Transparent, Child = _drawingBody };
            var host = new DockPanel { LastChildFill = true };
            host.Children.Add(bar);
            host.Children.Add(_drawingFrame);

            _drawingWindow = AppCore.CreateAppWindow("図エディタ — Tsuzuri", host, "drawing");
            // × は、開いている図をすべて閉じる（変えていればそれぞれ保存するかを尋ねる。どれかで「キャンセル」なら、そこで止めて隠さない）。最後の図を閉じたら EndDrawing が隠す
            _drawingWindow.CanHide = () =>
            {
                CloseAllDrawings();
                return _drawings.Count == 0;
            };
            _drawingWindow.Activated += delegate { ReloadDrawingIfChanged(); };
            WatchDrawingScreen();
            RefreshDrawingScreen();
            // 図エディタの確かめは本体のダイアログで（アプリのどの窓も止める。2026-12-07 の安定性のレビュー）
            DrawingEditor.DrawingEditorView.Asker = (owner, message, caption, buttons, image, otherwise) => Tsuzuri.Views.Dialog.Show(owner, message, caption, buttons, image, otherwise);

            // 前に閉じずに終わった（落ちたなど）新しい図の置き場は、消さずに数と場所を知らせる（2026-12-07 のレビュー。黙って消さない）
            try
            {
                var leftovers = Directory.Exists(DrawingWorkStore) ? Directory.GetDirectories(DrawingWorkStore).Length : 0;
                if (leftovers > 0)
                    _drawingWindow.Status("前に閉じずに終わった新しい図が " + leftovers + " 個、" + DrawingWorkStore + " に残っています（各フォルダの 図.png・図.json。要らなければフォルダごと消してください）");
            }
            catch (Exception)
            {
            }
        }

        /// <summary>開いている図をすべて閉じる（それぞれのタブに切り替えてから「閉じる」と同じ。キャンセルされたらそこで止める）。すべて閉じたら true。</summary>
        internal static bool CloseAllDrawings()
        {
            if (_closingAllDrawings) return false;   // もう尋ねている最中（× の確かめの間に画面の × を押したなど。同じ図を2度尋ねない。2026-12-07 の安定性のレビュー）
            _closingAllDrawings = true;
            try
            {
                foreach (var session in _drawings.ToList())
                {
                    if (!_drawings.Contains(session)) continue;
                    SelectDrawing(session);
                    if (!session.View.TryClose()) return false;
                }
                return _drawings.Count == 0;
            }
            finally
            {
                _closingAllDrawings = false;
            }
        }

        private static bool _closingAllDrawings;

        /// <summary>新しい図をタブで開く（2026-12-07。作業用のフォルダに置き、「カーソル位置に挿入」で文書に入れる）。</summary>
        internal static void NewDrawing()
        {
            NewDrawing(null, null);
        }

        /// <summary>同じ。noteFolder があれば、図の付箋として描き始める（「保存」で、その付箋のフォルダに置く。2026-12-15）。</summary>
        internal static void NewDrawing(string noteFolder, string noteOwner)
        {
            string refusal;
            var view = DrawingEditor.DrawingEditorView.Create(null, out refusal);
            if (view == null) return;   // 白紙の図は断られない

            string folder;
            try
            {
                folder = Path.Combine(DrawingWorkStore, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                var message = "新しい図の作業用のフォルダを作れませんでした: " + ex.Message;
                MainWindow.EditorStatus(message);
                if (_drawingWindow != null) _drawingWindow.Status(message);
                return;
            }

            var session = new DrawingSession { Folder = folder, Stem = "図", IsNew = true, Name = (noteFolder != null ? "新しい図の付箋 " : "新しい図 ") + (++_drawingNumber), KnownStamp = DateTime.MinValue, NoteFolder = noteFolder, NoteOwner = noteOwner, FromNotes = noteFolder != null };
            AddDrawing(session, view);
            view.Unplaced = noteFolder == null;   // 図の付箋は「保存」で置く（本文には入れない）
            _drawingWindow.Status(noteFolder != null
                ? "新しい図の付箋: 描いたら「保存」で、" + noteOwner + " の付箋に置きます"
                : "新しい図: 描いたら「カーソル位置に挿入」で、最後にカーソルを置いた本文（文書か、メールを書く画面）に入れます");
        }

        /// <summary>
        /// 中身のある新しい図をタブで開く（2026-12-16。Excel ビューワーの「図形を図エディタで開く」。json は図の中身）。新しい図と同じく作業用のフォルダに置き、
        /// 「カーソル位置に挿入」で文書に入れる。開けなければ false と、わけ。
        /// </summary>
        internal static bool NewDrawingFrom(string json, string name, out string refusal)
        {
            var view = DrawingEditor.DrawingEditorView.Create(json, out refusal);
            if (view == null) return false;
            string folder;
            try
            {
                folder = Path.Combine(DrawingWorkStore, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                refusal = "新しい図の作業用のフォルダを作れませんでした: " + ex.Message;
                return false;
            }
            var session = new DrawingSession { Folder = folder, Stem = "図", IsNew = true, Name = string.IsNullOrWhiteSpace(name) ? "新しい図 " + (++_drawingNumber) : name, KnownStamp = DateTime.MinValue };
            AddDrawing(session, view);
            view.Unplaced = true;
            _drawingWindow.Status("Excel の図形を写しました: 直したら「カーソル位置に挿入」で、最後にカーソルを置いた本文（文書か、メールを書く画面）に入れます");
            return true;
        }

        /// <summary>図をタブに足して見せる。</summary>
        private static void AddDrawing(DrawingSession session, DrawingEditor.DrawingEditorView view)
        {
            session.View = view;
            // 図を開いた画面が先に閉じても動くよう、そのとき前にある画面で扱う
            view.Saving = result => SaveDrawing(session, result);
            view.Inserting = result => InsertDrawing(session, result);
            view.Finished += delegate { EndDrawing(session); };
            EnsureDrawingWindow();
            _drawings.Add(session);
            MakeDrawingTab(session);
            SelectDrawing(session);
            AppCore.ShowAppWindow(_drawingWindow, true);
            AppCore.PaintTabs();
        }

        /// <summary>タブの並びに、この図のつまみ（名前と ×）を作る。押すとこの図に切り替え、× か真ん中のボタンで閉じる。</summary>
        private static void MakeDrawingTab(DrawingSession session)
        {
            session.TabText = new TextBlock
            {
                Text = session.Name,
                MaxWidth = 240,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 6, 0),
            };
            var close = new TextBlock
            {
                Text = "",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 10,
                Padding = new Thickness(5),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Background = Brushes.Transparent,
                ToolTip = "この図を閉じる（図エディタの「閉じる」と同じ）",
            };
            close.MouseEnter += delegate { close.Background = DarkUi.Res("HoverFill"); };
            close.MouseLeave += delegate { close.Background = Brushes.Transparent; };
            close.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                CloseDrawing(session);
            };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(session.TabText);
            panel.Children.Add(close);
            session.Tab = new Border
            {
                Child = panel,
                Height = 30,
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                Margin = new Thickness(0, 0, 2, 0),
                Cursor = Cursors.Hand,
                ToolTip = session.NoteFolder != null ? "まだ保存していない新しい図の付箋（「保存」で " + session.NoteOwner + " の付箋に置く）" : session.IsNew ? "まだ文書に入れていない新しい図（「カーソル位置に挿入」で文書に入れる）" : session.JsonPath,
            };
            session.Tab.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                SelectDrawing(session);
            };
            session.Tab.MouseDown += (sender, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                CloseDrawing(session);
            };
            session.Tab.MouseEnter += delegate { PaintDrawingTabs(); };
            session.Tab.MouseLeave += delegate { PaintDrawingTabs(); };
            _drawingStrip.Children.Add(session.Tab);
        }

        /// <summary>この図のタブに切り替えてから閉じる（変えていれば保存するかを尋ねる）。</summary>
        private static void CloseDrawing(DrawingSession session)
        {
            if (!_drawings.Contains(session)) return;
            SelectDrawing(session);
            session.View.TryClose();
        }

        /// <summary>この図を見せる（タブを切り替える）。</summary>
        private static void SelectDrawing(DrawingSession session)
        {
            if (!_drawings.Contains(session)) return;
            var changed = _drawing != session;
            _drawing = session;
            if (_drawingBody.Content != session.View) _drawingBody.Content = session.View;
            _drawingWindow.Title = "図エディタ — " + session.Name + " — Tsuzuri";
            PaintDrawingTabs();
            if (changed) session.Tab.BringIntoView();
            // キー入力を図エディタへ移す（組み版のあとで）
            Application.Current.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_drawing == session && _drawingWindow.IsActive) session.View.FocusCanvas();
            }), DispatcherPriority.Loaded);
        }

        /// <summary>タブの色（見えている図は青い地、マウスが載れば地を付ける）。</summary>
        private static void PaintDrawingTabs()
        {
            foreach (var session in _drawings)
            {
                var shown = session == _drawing;
                var hover = session.Tab.IsMouseOver;
                session.Tab.Background = shown ? DarkUi.Res(hover ? "AccentFillHover" : "AccentFill") : hover ? DarkUi.Res("HoverFill") : Brushes.Transparent;
                session.TabText.Foreground = DarkUi.Res(shown ? "AccentText" : hover ? "SidebarTextActive" : "SidebarText");
            }
        }

        /// <summary>
        /// 本文の図を押した: 図エディタのタブで開く（もう開いていれば、そのタブに切り替える）。json は図の中身。
        /// 開けない図（新しい版の図）は知らせて開かない。
        /// </summary>
        internal static void OpenDrawingEditor(string folder, string stem, string json)
        {
            var existing = _drawings.FirstOrDefault(other => !other.IsNew && string.Equals(other.JsonPath, Path.Combine(folder, stem + ".json"), StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                SelectDrawing(existing);
                AppCore.ShowAppWindow(_drawingWindow, true);
                return;
            }

            var forCompose = MailHost.ComposeOpen && (folder ?? string.Empty).StartsWith(MailHost.ComposeRoot, StringComparison.OrdinalIgnoreCase);
            if (forCompose && MailHost.ComposeBusy)
            {
                // 送っている途中に出すと、送り終わって作業用のフォルダを消したあとに、直した図が行き場を失う（2026-11-29 のレビュー）
                const string busy = "メールを送っている途中は、図エディタを出せません。終わるまで待ってください";
                MainWindow.EditorStatus(busy);
                MailHost.MailStatus(busy);   // 押したのはメールを書く画面の本文（2026-12-08 のレビュー。エディタをしまっていると、知らせが見えなかった）
                return;
            }

            var session = new DrawingSession { Folder = folder, Stem = stem, Name = stem, ForCompose = forCompose };

            string refusal;
            var view = DrawingEditor.DrawingEditorView.Create(json, folder, out refusal);
            if (view == null)
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner, refusal, "図エディタ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (view.ImageProblem != null) Application.Current.Dispatcher.BeginInvoke(new Action(delegate { DrawingNotice(stem + ": " + view.ImageProblem); }), DispatcherPriority.ApplicationIdle);   // 開いた知らせのあとに

            // 開く前のファイルを取っておく（保存せずに閉じたら戻す）。読めなければ開かない（戻せなくなるため）
            try
            {
                session.OriginalStamp = MainWindow.LastWriteOf(session.JsonPath);
                session.OriginalJson = File.ReadAllBytes(session.JsonPath);
                session.PngExisted = File.Exists(session.PngPath);
                if (session.PngExisted) session.OriginalPng = File.ReadAllBytes(session.PngPath);
            }
            catch (Exception ex)
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner, "図のファイルを読めませんでした。図は変えていません。" + Environment.NewLine + Environment.NewLine + ex.Message,
                    "図エディタ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            session.KnownStamp = session.OriginalStamp;
            session.KnownJson = json;
            session.KnownHash = HashOf(session.OriginalJson);

            AddDrawing(session, view);
            _drawingWindow.Status("図エディタ: " + stem + "（保存か閉じるで、このタブを閉じます）");
        }

        /// <summary>
        /// 図エディタの「保存」（文書の図）。書けたら true（そのタブを閉じる）。
        /// 書く前に、図のファイルがほかで（AI など）書き換わっていれば、それを図エディタに読み込んで知らせ、保存しない（黙って上書きすると、その書き換えが消える）。
        /// </summary>
        private static bool SaveDrawing(DrawingSession session, DrawingEditor.DrawingResult result)
        {
            if (!_drawings.Contains(session)) return false;
            if (session.IsNew && session.NoteFolder != null) return SaveNoteDrawing(session, result);
            if (session.IsNew) return false;   // 新しい図は「カーソル位置に挿入」で入れる
            if (!ConfirmDrawingFile(session, "保存")) return false;
            // 図の付箋で、そのターミナル（会話）を閉じていたら書かない（付箋のフォルダは会話と一緒に消してある。書くと、誰も見られないフォルダを作り直す。2026-12-15）
            if (DrawingNoteGone(session))
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner,
                    "この図の付箋のターミナル（会話）は、もう閉じられています（付箋は会話と一緒に消えました）。保存していません。" + Environment.NewLine +
                    "図を残すなら、図形を選んでコピーし、「＋ 新しい図」に貼ってから文書に入れてください。",
                    "図エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            if (!MainWindow.WriteDrawing(session.Folder, session.Stem, result, false)) return false;

            RefreshDrawingImages();   // 同じ図を見せているページすべてで、画像を読み直す
            NotesHost.RefreshNotes();           // 図の付箋なら、カードの画像も
            DrawingNotice("図を保存しました: " + session.Stem + ".png");
            return true;
        }

        /// <summary>
        /// 新しい図の付箋の「保存」（2026-12-15）: 図を、描き始めたターミナルの付箋のフォルダに「図 日時.json」「.png」で置く。置けたら true（そのタブを閉じる）。
        /// そのターミナルを閉じていたら（付箋のフォルダは会話と一緒に消える）、置かずに、ふつうの新しい図（「カーソル位置に挿入」で文書に入れる）に替えて知らせる。
        /// </summary>
        private static bool SaveNoteDrawing(DrawingSession session, DrawingEditor.DrawingResult result)
        {
            if (!ConfirmDrawingFile(session, "保存")) return false;
            if (!NotesHost.NotesFolderAlive(session.NoteFolder))
            {
                session.NoteFolder = null;
                session.NoteOwner = null;
                session.View.Unplaced = true;
                session.FromNotes = false;
                session.Tab.ToolTip = "まだ文書に入れていない新しい図（「カーソル位置に挿入」で文書に入れる）";
                session.Name = session.Name.Replace("新しい図の付箋 ", "新しい図 ");
                session.TabText.Text = session.Name;
                if (session == _drawing) _drawingWindow.Title = "図エディタ — " + session.Name + " — Tsuzuri";
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner,
                    "この図の付箋を置くターミナル（会話）は、もう閉じられています。" + Environment.NewLine +
                    "図は開いたままです。文書に入れるなら、入れたい所にカーソルを置いて「カーソル位置に挿入」を押してください。",
                    "図エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            string stem;
            try
            {
                Directory.CreateDirectory(session.NoteFolder);
                stem = "図 " + DateTime.Now.ToString("yyyy-MM-dd HHmmss");
                for (var n = 2; File.Exists(Path.Combine(session.NoteFolder, stem + ".png")) || File.Exists(Path.Combine(session.NoteFolder, stem + ".json")); n++)
                    stem = "図 " + DateTime.Now.ToString("yyyy-MM-dd HHmmss") + " (" + n + ")";
            }
            catch (Exception ex)
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner, "図の付箋を置けません（付箋のフォルダを使えませんでした）。" + Environment.NewLine + ex.Message, "図エディタ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            if (!MainWindow.WriteDrawing(session.NoteFolder, stem, result, true))   // 同じ名前が先にできていても上書きしない
            {
                // .json だけ書けて .png で失敗したなら、その .json は消す（次の保存は別の名前で書くので、残ると画像の無い付箋になる）
                var orphan = Path.Combine(session.NoteFolder, stem + ".json");
                if (!File.Exists(Path.Combine(session.NoteFolder, stem + ".png")) && HashOfFile(orphan) == HashOf(new UTF8Encoding(false).GetBytes(result.Json))) SafeFile.Delete(orphan);
                return false;
            }

            NotesHost.RefreshNotes();
            var message = "図の付箋を置きました（" + session.NoteOwner + "）: " + stem;
            _drawingWindow.Status(message);
            MainWindow.SessionStatus(message);
            return true;
        }

        /// <summary>
        /// 図の付箋を開いているが、そのターミナル（会話）はもう閉じられたか（付箋のフォルダは会話と一緒に消してある）。
        /// そのファイルには書かない（AI に渡すための書き出し・保存せずに閉じたときの書き戻しが、消したフォルダを作り直した。2026-12-15 のレビュー）。
        /// </summary>
        internal static bool DrawingNoteGone(DrawingSession session)
        {
            return !session.IsNew && NoteRules.Inside(NotesHost.NotesRoot, session.JsonPath) && !NotesHost.NotesFolderAlive(session.Folder);
        }

        /// <summary>図エディタで開いているその図（.json）に、付箋から開いた印を付ける（付箋のカードから開いたとき）。開いていなければ何もしない。</summary>
        internal static void MarkDrawingFromNotes(string jsonPath)
        {
            var session = _drawings.FirstOrDefault(other => !other.IsNew && string.Equals(other.JsonPath, jsonPath, StringComparison.OrdinalIgnoreCase));
            if (session != null) session.FromNotes = true;
        }

        /// <summary>その図のファイル（.json）を、図エディタで開いているか（付箋のカードの削除の前に）。</summary>
        internal static bool DrawingIsOpen(string jsonPath)
        {
            return _drawings.Any(session => !session.IsNew && string.Equals(session.JsonPath, jsonPath, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 保存・挿入の前: 図のファイルがほかで書き換わっていれば読み込んで知らせ、false（確かめてからもう一度）。
        /// 読み込めない書き換えのままなら、上書きしてよいか尋ねる。続けてよければ true。
        /// </summary>
        private static bool ConfirmDrawingFile(DrawingSession session, string what)
        {
            if (ReloadDrawingIfChanged(session))
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner,
                    what + "する前に、この図のファイルがほかで（AI など）書き換わっていたので、図エディタに読み込みました。" + Environment.NewLine +
                    "読み込む前の図には Ctrl+Z で戻せます。確かめてから、もう一度" + what + "してください。",
                    "図エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            if (!DrawingFileUnreadable(session)) return true;
            var stamp = session.UnreadableStamp;
            if (Tsuzuri.Views.Dialog.Show(DrawingDialogOwner,
                    "この図のファイルは、ほかで（AI など）書き換わっていて、図エディタに読み込めません（" + session.UnreadableReason + "）。" + Environment.NewLine +
                    "図エディタの図で" + what + "すると、その書き換えは使いません。" + what + "しますか？",
                    "図エディタ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return false;
            // 尋ねている間にまた書き換わっていたら（AI が直したなど）、読み込みからやり直す
            if (MainWindow.LastWriteOf(session.JsonPath) != stamp) return ConfirmDrawingFile(session, what);
            return true;
        }

        /// <summary>
        /// 「カーソル位置に挿入」の入れ先（2026-12-07）: 最後にカーソルを置いたのがメールを書く画面の本文ならそれ、そうでなければ前にあるエディタの画面の文書。
        /// エディタをしまっていれば、しまう前に前に出ていた画面の文書（2026-12-08。利用者の指摘: エディタのつまみから図エディタを出すと、その場所のエディタがしまわれるので、
        /// 前に出ている画面だけを見ていると入れられなかった。入れて最後の図が閉じると、エディタがその場所に戻る）。
        /// </summary>
        internal static MarkdownView DrawingInsertTarget()
        {
            if (_caretInCompose && MailHost.ComposeEditor != null) return MailHost.ComposeEditor;
            var front = MainWindow.Editor();
            return front != null ? front.Active : null;
        }

        /// <summary>
        /// 新しい図の「カーソル位置に挿入」（2026-12-07）。図を入れ先の文書の添付フォルダに書き、カーソルの位置にリンクを入れる。入れられたら true（そのタブを閉じる）。
        /// 入れられなければ知らせて false（図は開いたまま）。
        /// </summary>
        private static bool InsertDrawing(DrawingSession session, DrawingEditor.DrawingResult result)
        {
            if (!_drawings.Contains(session) || !session.IsNew) return false;
            if (!ConfirmDrawingFile(session, "挿入")) return false;

            var target = DrawingInsertTarget();
            string refusal = null;
            if (target == null || string.IsNullOrEmpty(target.FilePath))
                refusal = "図を入れる本文がありません。文書を開いて、入れたい所にカーソルを置いてから、もう一度押してください。";
            else if (target == MailHost.ComposeEditor && MailHost.ComposeBusy)
                refusal = "メールを送っている途中なので、書く画面の本文に図を入れられません。終わるまで待ってください。";
            else if (target.IsReadOnly)
                refusal = "入れる先のページはファイルから消えているため、図を入れられません。";
            else if (Attachments.IsBare(target.FilePath))
                refusal = (Attachments.IsPlainText(target.FilePath) ? "テキストファイル（.txt）" : "添付フォルダを作らずに開いた文書") + "には添付フォルダが無いので、図を入れられません。";
            if (refusal != null)
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner, refusal, "図エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            string folder, stem;
            try
            {
                // フォルダは開いたときに必ずある（SPEC 4章）。名前は画像の貼り付けと同じく日時から
                folder = Attachments.FolderOf(target.FilePath);
                stem = "図 " + DateTime.Now.ToString("yyyy-MM-dd HHmmss");
                for (var n = 2; File.Exists(Path.Combine(folder, stem + ".png")) || File.Exists(Path.Combine(folder, stem + ".json")); n++)
                    stem = "図 " + DateTime.Now.ToString("yyyy-MM-dd HHmmss") + " (" + n + ")";
            }
            catch (Exception ex)
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner, "図を入れられません（添付フォルダを見られませんでした）。" + Environment.NewLine + ex.Message, "図エディタ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            if (!MainWindow.WriteDrawing(folder, stem, result, true))   // 同じ名前が先にできていても上書きしない
            {
                // .json だけ書けて .png で失敗したなら、その .json は消す（次の挿入は別の名前で書くので、残ると行き場の無い図になる）
                var orphan = Path.Combine(folder, stem + ".json");
                if (!File.Exists(Path.Combine(folder, stem + ".png")) && HashOfFile(orphan) == HashOf(new UTF8Encoding(false).GetBytes(result.Json))) SafeFile.Delete(orphan);
                return false;
            }

            target.InsertAtCaret("![" + MainWindow.EscapeLabel(stem) + "](" + MainWindow.ToLinkTarget(stem + ".png") + ")");
            // 隠れているエディタに入れた（InsertAtCaret は本文にキーボードを移す）: ほかの図がまだ開いていて図エディタが残るなら、図エディタを前に出し直す
            // （隠れたエディタがキーボードを受けると、見えているウィンドウへ渡し直す仕組みが、図エディタでないウィンドウを選ぶことがあるため。2026-12-08 のレビュー）
            if (target != MailHost.ComposeEditor && MainWindow.FrontWindow() == null && _drawings.Count > 1)
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate { if (_drawingWindow != null && _drawingWindow.IsShown && _drawings.Count > 0) _drawingWindow.Activate(); }), DispatcherPriority.ApplicationIdle);
            session.InsertedInto = target;
            RefreshDrawingImages();
            var message = "図を入れました（" + (target == MailHost.ComposeEditor ? "メールを書く画面の本文" : Path.GetFileName(target.FilePath)) + "）: " + Path.GetFileName(folder) + "/" + stem + ".png";
            _drawingWindow.Status(message);
            if (target == MailHost.ComposeEditor) MailHost.MailStatus(message);
            else foreach (var window in MainWindow.OpenWindows.Where(window => window.HoldsView(target))) window.Status(message);
            return true;
        }

        /// <summary>図を見せているページすべて（どの画面も・メールを書く画面も）で、画像を読み直す。</summary>
        private static void RefreshDrawingImages()
        {
            foreach (var window in MainWindow.OpenWindows)
                foreach (var view in window.AllViews.ToList()) view.RefreshImages();
            if (MailHost.ComposeEditor != null) MailHost.ComposeEditor.RefreshImages();
        }

        /// <summary>新しい図の作業用のフォルダを消す（消せなくても止めない）。</summary>
        private static void DeleteDrawingWork(string folder)
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>図を閉じた（保存した・入れた・保存せずに閉じた）。保存しなかった文書の図なら、開く前のファイルに戻す。タブを外す。最後の図なら図エディタを隠し、キーを本文へ戻す。</summary>
        private static void EndDrawing(DrawingSession session)
        {
            if (!_drawings.Contains(session)) return;

            if (session.IsNew) DeleteDrawingWork(session.Folder);   // 入れた図は文書の添付フォルダに書いてある。入れなかった図は捨てる
            else if (!session.View.WasSaved && RestoreDrawingFiles(session)) RefreshDrawingImages();
            else if (MailHost.ComposeEditor != null) MailHost.ComposeEditor.RefreshImages();   // メールを書く画面の本文の図も描き直す

            var index = _drawings.IndexOf(session);
            _drawings.Remove(session);
            _drawingStrip.Children.Remove(session.Tab);
            if (_drawing == session)
            {
                _drawing = null;
                _drawingBody.Content = null;
                if (_drawings.Count > 0) SelectDrawing(_drawings[Math.Min(index, _drawings.Count - 1)]);
            }
            AppCore.PaintTabs();
            if (_drawings.Count > 0) return;   // ほかの図がまだ開いている

            _drawingWindow.Title = "図エディタ — Tsuzuri";
            // 最後の図を閉じたら隠す（次につまみで出すと、新しい図を開く）。
            // ウィンドウの × で閉じている最中なら、隠すのは AppWindow に任せる（最後のウィンドウならアプリを終える流れになる）。
            // 自分で隠すときは、ほかに出ているウィンドウが無ければ同じ場所に空のウィンドウを出す（2026-12-08 のレビュー。前は、エディタをしまって図エディタだけを出していると、
            // 最後の図を閉じたとたんに見えるウィンドウが無いまま動き続け、しまったエディタの保存していない文書を失った）。アプリを終えている最中は出さない
            var hiding = !_drawingWindow.IsClosing;
            var place = AppCore.BoundsOf(_drawingWindow);
            var maximized = _drawingWindow.WindowState == WindowState.Maximized;
            if (hiding) _drawingWindow.Hide();
            AppCore.PaintTabs();
            try
            {
                ReturnFromDrawing(session);
            }
            finally
            {
                if (hiding && !MainWindow.ExitingApp) AppCore.KeepSomethingShown(place, maximized);
            }
        }

        /// <summary>最後の図を閉じたあと、図を入れた本文・図を開いた所へ戻す。</summary>
        private static void ReturnFromDrawing(DrawingSession session)
        {
            if (session.Quiet) return;   // メールを書く画面を閉じたついでに閉じた（メーラーの前にエディタを出さない）
            if (session.FromNotes)
            {
                if (MainWindow.ExitingApp) return;   // 終える流れでは出さない
                MainWindow.ShowSessions(true);   // 付箋の列から開いた図は、セッションの切り替えへ戻す（2026-12-15 のレビュー。エディタが前に出ていた）
                return;
            }

            // 図を入れた本文・図を開いた所へ戻す
            var back = session.InsertedInto;
            if (back != null && back == MailHost.ComposeEditor || back == null && MailHost.ComposeEditor != null && MailHost.ComposeOpen && session.ForCompose)
            {
                MailHost.ShowMail(true);   // メールの図なら、書く画面のあるメーラーのウィンドウを前に出す（最後に触ったウィンドウもメーラーになる）
                MailHost.ComposeEditor.TextArea.Focus();
                return;
            }
            var owner = back != null ? MainWindow.OpenWindows.FirstOrDefault(window => window.HoldsView(back)) : null;
            if (owner == null) owner = MainWindow.FrontWindow();
            if (owner == null) return;
            owner.BringEditorForward();
            if (back != null && owner.HoldsView(back)) back.TextArea.Focus();
            else if (owner.Active != null) owner.Active.TextArea.Focus();
        }

        /// <summary>
        /// メールを書く画面を閉じるとき（作業用のフォルダを消すので。2026-12-07）: その本文の図を開いているタブを片付ける。
        /// 変えていなければ尋ねずに閉じる。保存していない手直しがあれば、捨てずに、まだ文書に入れていない新しい図に移す（「カーソル位置に挿入」で入れ直せる。2026-12-07 のレビュー）。
        /// </summary>
        internal static void DropComposeDrawings()
        {
            foreach (var session in _drawings.Where(session => session.ForCompose).ToList())
            {
                string folder = null;
                if (session.View.IsModified)
                {
                    try
                    {
                        folder = Path.Combine(DrawingWorkStore, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                        Directory.CreateDirectory(folder);
                        // メールの中身の図なので、残す先も AI に渡さない場所にする（目印を置けなければ、残さずに閉じる。渡してしまうより、手直しを失うほうへ倒す）
                        SafeFile.WriteAllText(Path.Combine(folder, AiGuard.MarkerName), "Tsuzuri が、閉じたメールの本文の図を残したフォルダ。AI に読ませない。\n", new UTF8Encoding(false));
                        if (!AiGuard.IsGuarded(Path.Combine(folder, "図.json"))) throw new IOException("目印が効いていない");
                    }
                    catch (Exception)
                    {
                        try
                        {
                            if (folder != null && Directory.Exists(folder)) Directory.Delete(folder, true);
                        }
                        catch (Exception)
                        {
                        }
                        folder = null;
                    }
                }
                if (folder == null)
                {
                    session.Quiet = true;
                    session.View.Abandon();
                    if (_drawingWindow != null) _drawingWindow.Status("メールを書く画面を閉じたので、そのメールの本文の図「" + session.Name + "」を閉じました");
                    continue;
                }
                session.Folder = folder;
                session.Stem = "図";
                session.IsNew = true;
                session.ForCompose = false;
                session.FromMail = true;
                session.KnownStamp = DateTime.MinValue;
                session.KnownJson = null;
                session.KnownHash = null;
                session.UnreadableStamp = DateTime.MinValue;
                session.Wrote = false;
                session.Name = session.Name + "（閉じたメールの図）";
                session.TabText.Text = session.Name;
                session.Tab.ToolTip = "メールを書く画面を閉じたときに、保存していない手直しがあった図。まだ文書に入れていない新しい図（「カーソル位置に挿入」で入れる）";
                session.View.Unplaced = true;
                if (session == _drawing) _drawingWindow.Title = "図エディタ — " + session.Name + " — Tsuzuri";
                if (_drawingWindow != null) _drawingWindow.Status("メールを書く画面を閉じました。図「" + session.Name + "」は保存していない手直しがあったので、新しい図として残しました");
            }
        }

        /// <summary>
        /// 保存せずに閉じたとき、開いてから書き換わった .json・.png を開く前に戻す（AI に渡すために書いた分・Claude が書き換えた分）。
        /// 戻したら true。戻せなければ知らせる。（新しい図は作業用のフォルダごと消すので、ここへは来ない）
        /// </summary>
        private static bool RestoreDrawingFiles(DrawingSession session)
        {
            if (DrawingNoteGone(session)) return false;   // 閉じた会話の図の付箋。書き戻さない
            try
            {
                if (!session.Wrote && MainWindow.LastWriteOf(session.JsonPath) == session.OriginalStamp) return false;   // 開いてから誰も書いていない
                if (DrawingFileUnreadable(session)
                    && Tsuzuri.Views.Dialog.Show(DrawingDialogOwner,
                        "この図のファイルは、ほかで（AI など）書き換わっていて、図エディタに読み込めません（" + session.UnreadableReason + "）。" + Environment.NewLine +
                        "保存せずに閉じるので図を開く前に戻しますか？ 戻すと、その書き換えは消えます（「いいえ」なら .json は書き換わったまま残し、画像だけ開く前に戻します）。",
                        "図エディタ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    // 画像は、保存しなかった手直しの図かもしれないので開く前に戻す（本文に捨てた図が出ないように）
                    RestoreDrawingPng(session);
                    DrawingNotice("保存しなかったので画像を開く前に戻しました。図のファイル（.json）は、ほかで書き換わったまま残しました: " + session.Stem);
                    return true;
                }

                MainWindow.WriteDrawingFile(session.JsonPath, session.OriginalJson, false);
                RestoreDrawingPng(session);
                DrawingNotice("保存しなかったので、図を開く前に戻しました（AI が書き換えた分も）: " + session.Stem);
                return true;
            }
            catch (Exception ex)
            {
                Tsuzuri.Views.Dialog.Show(DrawingDialogOwner, "図を開く前の形に戻せませんでした。ファイルは AI に渡した・AI が書き換えたときのままです。" + Environment.NewLine + Environment.NewLine +
                    session.JsonPath + Environment.NewLine + ex.Message, "図エディタ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        /// <summary>
        /// 開いている図のファイルがほかで（AI の会話の Claude など）書き換わっていたら、図エディタに読み込む（元に戻すの1段になる）。どれかを読み込んだら true。
        /// 外で変わった文書を読み直すとき（窓が前に出た・Claude が書いた）に呼ぶ。
        /// </summary>
        internal static bool ReloadDrawingIfChanged()
        {
            var any = false;
            foreach (var session in _drawings.ToList())
                if (ReloadDrawingIfChanged(session)) any = true;
            return any;
        }

        /// <summary>この図のファイルがほかで書き換わっていたら、図エディタに読み込む。読み込んだら true。</summary>
        internal static bool ReloadDrawingIfChanged(DrawingSession session)
        {
            if (!_drawings.Contains(session)) return false;
            if (session.View.IsAsking) return false;   // 保存するかを尋ねている間に読み込むと、利用者が確かめた図と違う図を保存する（ダイアログを閉じると窓が前に出てここへ来る。レビュー）

            var stamp = MainWindow.LastWriteOf(session.JsonPath);
            if (stamp == DateTime.MinValue) return false;   // まだ無い（消えたなら、保存で書き直す）
            if (stamp == session.UnreadableStamp) return false;   // 読めないと分かっている書き換えのまま（知らせ直さない）

            // 更新時刻が同じでも、中身を読んで比べる（図のファイルは小さい。2026-11-29 のレビュー）
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(session.JsonPath);
            }
            catch (Exception)
            {
                return false;   // 書いている最中など。次のきっかけで見る
            }
            var hash = HashOf(bytes);
            if (hash == session.KnownHash)
            {
                session.KnownStamp = stamp;
                return false;
            }
            var json = DecodeUtf8(bytes);

            if (json == session.KnownJson)
            {
                session.KnownStamp = stamp;
                session.KnownHash = hash;
                return false;
            }

            string error;
            if (!session.View.Reload(json, session.Folder, out error))
            {
                // 「読んだ」ことにしない（KnownStamp・KnownJson を変えない）。このままの間は、図エディタの図で上書きしない
                session.UnreadableStamp = stamp;
                session.UnreadableReason = error;
                DrawingNotice("図のファイルがほかで書き換わりましたが、図エディタに読み込めませんでした（図エディタの図はそのまま。ファイルは上書きしません）: " + session.Name + " — " + error);
                return false;
            }
            session.KnownStamp = stamp;
            session.KnownHash = hash;
            session.UnreadableStamp = DateTime.MinValue;

            session.KnownJson = session.View.CurrentJson();   // 図エディタの書き方にそろえる（同じ図を次の頼みで書き直さない。ファイルと比べるのは更新時刻で）
            DrawingNotice("図のファイルがほかで（AI など）書き換わったので、図エディタに読み込みました。Ctrl+Z で読み込む前に戻せます: " + session.Name
                          + (session.View.ImageProblem != null ? "。" + session.View.ImageProblem : string.Empty));
            return true;
        }

        /// <summary>図エディタの知らせ（エディタの画面と、図エディタのウィンドウの下の行に）。</summary>
        private static void DrawingNotice(string message)
        {
            MainWindow.EditorStatus(message);
            if (_drawingWindow != null) _drawingWindow.Status(message);
        }

        /// <summary>図のファイルが、最後に自分で書いた・読み込んだ中身のままか（更新時刻と中身の両方で見る）。</summary>
        private static bool FileIsKnown(DrawingSession session)
        {
            if (session.KnownHash == null || session.KnownStamp == DateTime.MinValue) return false;
            if (MainWindow.LastWriteOf(session.JsonPath) != session.KnownStamp) return false;
            try
            {
                return HashOf(File.ReadAllBytes(session.JsonPath)) == session.KnownHash;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>ファイルの中身のハッシュ（読めなければ null）。</summary>
        private static string HashOfFile(string path)
        {
            try
            {
                return HashOf(File.ReadAllBytes(path));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string HashOf(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(bytes));
        }

        /// <summary>File.ReadAllText(path, UTF8) と同じ読み方（頭の BOM は外す）。</summary>
        private static string DecodeUtf8(byte[] bytes)
        {
            using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true))
                return reader.ReadToEnd();
        }

        /// <summary>画像（.png）を開く前に戻す（無かったなら消す）。</summary>
        private static void RestoreDrawingPng(DrawingSession session)
        {
            if (session.PngExisted)
            {
                MainWindow.WriteDrawingFile(session.PngPath, session.OriginalPng, false);
            }
            else if (File.Exists(session.PngPath))
            {
                SafeFile.Delete(session.PngPath);
            }
        }

        /// <summary>図のファイルが、読み込めなかった書き換えのままか。</summary>
        private static bool DrawingFileUnreadable(DrawingSession session)
        {
            return session.UnreadableStamp != DateTime.MinValue && MainWindow.LastWriteOf(session.JsonPath) == session.UnreadableStamp;
        }

        /// <summary>
        /// Claude に話しかけたとき、開いている図をそれぞれ .json と .png に書く（Claude はファイルを読むので。2026-11-23。2026-12-07 からタブの図すべて）。
        /// 書く前に、ほかでの書き換えがあれば読み込む。見えている図を書けなかったら、AI に伝える断りを返す（書けた・図を開いていなければ null）。
        /// </summary>
        internal static string FlushDrawingForAi()
        {
            string note = null;
            foreach (var session in _drawings.ToList())
            {
                var result = FlushDrawing(session);
                if (session == _drawing) note = result;
            }
            return note;
        }

        /// <summary>1つの図を AI に渡すために書く。書けなかったら断りを返す。</summary>
        private static string FlushDrawing(DrawingSession session)
        {
            session.FileIsCurrent = false;
            if (AiGuard.IsGuarded(session.JsonPath)) return null;   // AI に渡さない場所の図。Claude は読まないので書かない（知らせに場所も載せない）
            if (DrawingNoteGone(session)) return null;   // 閉じた会話の図の付箋。書かない（今の状態には、図エディタの段がそう書く。AppendDrawingFacts）
            ReloadDrawingIfChanged(session);
            if (DrawingFileUnreadable(session))
                return "図のファイルはほかで書き換わっていて、図エディタに読み込めなかった（" + session.UnreadableReason + "）。図エディタに見えている図はファイルと違い、ファイルには書き戻していない（ファイルは書き換わったまま）。図を直す前に利用者に確かめる。";
            var json = session.View.CurrentJson();
            if (json == session.KnownJson && FileIsKnown(session))   // ファイルと同じ
            {
                session.FileIsCurrent = true;
                return null;
            }

            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(json);
                MainWindow.WriteDrawingFile(session.JsonPath, bytes, false);
                session.Wrote = true;
                session.KnownJson = json;
                session.KnownStamp = MainWindow.LastWriteOf(session.JsonPath);
                session.KnownHash = HashOf(bytes);
                session.FileIsCurrent = true;
            }
            catch (Exception ex)
            {
                MainWindow.EditorStatus("図エディタの図を AI に渡すために書けませんでした: " + ex.Message);
                return File.Exists(session.JsonPath)
                    ? "図エディタの今の図をファイルに書けなかった。図のファイルは、図エディタに見えている図より古い。"
                    : "図エディタの今の図をファイルに書けなかった。図のファイルはまだ無い。";
            }

            // 画像も合わせる（本文の図・Claude が画像を見るとき）。作れなくても .json は書けている（Claude が書けば作り直す）
            try
            {
                MainWindow.WriteDrawingFile(session.PngPath, session.View.RenderCurrentPng(), false);
            }
            catch (Exception)
            {
                // 画像は作れなくてもよい
            }
            return null;
        }

        /// <summary>
        /// AI に渡す今の状態の「図エディタ」の段（2026-11-23。2026-12-07 からタブ）。図を開いていなければ何も書かない。
        /// 中身を詳しく書くのは見えている図（選んでいるタブ）。ほかのタブは名前とファイルだけ。AI に渡さない場所の図なら、場所も中身も書かない。
        /// </summary>
        /// <param name="unknownTab">どの会話からの頼みか分からない。</param>
        internal static void AppendDrawingContext(StringBuilder text, bool unknownTab)
        {
            var session = _drawing;
            if (session == null) return;

            text.Append("図エディタ: 開いている（独立したウィンドウ。エディタが見えているかは「開いているウィンドウ」の段。図をタブで ").Append(_drawings.Count).Append(" 個開いていて、見えているのは「")
                .Append(session.Name).Append("」。以下で「図エディタの図」「図のファイル」と言うのは、この見えている図のこと");
            text.Append(session.ForCompose ? "。この図はメールを書く画面のメールの本文の図で、文書の図ではない）" : "）");
            if (unknownTab)
                text.Append("。どの会話からの頼みか分からないので、図の頼みがこの図を指すかを利用者に確かめてから扱う\n");
            else
                text.Append('\n');
            AppendDrawingFacts(text, session);
            var others = _drawings.Where(other => other != session).ToList();
            if (others.Count == 0) return;
            text.Append("  ほかのタブの図（見えていない。利用者が名前などではっきり指したときだけ扱う。直すときは、そのファイルを読んでから書き換える）:\n");
            foreach (var other in others)
            {
                text.Append("  - 「").Append(other.Name).Append("」: ");
                if (DrawingNoteGone(other))
                    text.Append("この図は図の付箋だったが、そのターミナル（会話）が閉じられて、付箋のフォルダごとファイルが消えている（図エディタに見えている図は、どのファイルにも書いていない。利用者が「保存」を押しても保存されない）。場所は渡さない。この図のファイルを作らない・直さない。図を直す頼みなら、扱えないと伝える（残すなら、利用者に図形をコピーして、図エディタの「＋ 新しい図」に貼ってもらう）\n");
                else if (AiGuard.IsGuarded(other.JsonPath))
                    text.Append(other.ForCompose ? "メールを書く画面のメールの本文の図（AI に渡さない場所。場所も中身も渡していない）\n" : other.FromMail ? "利用者が閉じたメールの本文の図（AI に渡さない。場所も中身も渡していない）\n" : "AI に渡さないと決めた場所の図（場所も中身も渡していない）\n");
                else
                    text.Append(other.JsonPath).Append(other.NoteFolder != null ? "（まだ置いていない図の付箋。利用者が「＋ 図」で描き始めた図で、まだ付箋のフォルダに置いていない。文書・メールの図ではない。リンクは書かず、ファイルをほかへ写さない）" : other.IsNew ? "（新しく描いている図で、まだどの文書にも入れていない。リンクは書かず、ファイルをほかへ写さない）" : string.Empty)
                        .Append(other.FileIsCurrent ? string.Empty : "（今回はこのファイルに図エディタの今の図を書けていない。直す前に利用者に確かめる）").Append('\n');
            }
        }

        /// <summary>「カーソル位置に挿入」の入れる先の、AI に渡す言い方。</summary>
        private static string DrawingInsertTargetName()
        {
            var target = DrawingInsertTarget();
            if (target == null || string.IsNullOrEmpty(target.FilePath)) return "なし（エディタの窓が無いか、エディタで文書を開いていない。押すと、入れる本文が無いと知らせる。入れるには、利用者にエディタで文書を開いてもらう）";
            // エディタが隠れている（つまみでほかのアプリを出して見えなくした）ときの但し書き。呼び名は「開いているウィンドウ」の段と同じ「隠れている」（「しまっている」は最小化のこと）
            var hidden = MainWindow.FrontWindow() != null
                ? "前に出ているエディタの画面の本文のカーソル"
                : "エディタは今隠れているが、隠れる前に前に出ていた画面の本文のカーソル。エディタを出さなくても、押せば入る。入れた図が最後に開いている図なら、図エディタが隠れてエディタが出る。ほかの図を開いていれば、エディタは隠れたまま入る";
            if (target == MailHost.ComposeEditor && MailHost.ComposeBusy) return "メールを書く画面の本文（ただし今は送っている途中で、押しても入らない）";
            if (target == MailHost.ComposeEditor) return "メールを書く画面の本文のカーソルの位置";
            if (target.IsReadOnly) return "なし（エディタで見ている文書（「ファイル」の行の文書）のページはファイルから消えていて、押しても入らない）";
            if (Attachments.IsBare(target.FilePath)) return "なし（エディタで見ている文書（「ファイル」の行の文書）は" + (Attachments.IsPlainText(target.FilePath) ? "テキストファイル（.txt）" : "添付フォルダを作らずに開いた文書") + "で添付フォルダが無く、押しても入らない）";
            if (AiGuard.IsGuarded(target.FilePath)) return "エディタで開いている文書（AI に渡さない場所の文書）のカーソルの位置（" + hidden + "）";
            return "エディタの文書「" + target.FilePath + "」のカーソルの位置（" + hidden + "）";
        }

        /// <summary>見えている図のファイル・書けたか・選んでいる図形。</summary>
        private static void AppendDrawingFacts(StringBuilder text, DrawingSession session)
        {
            if (AiGuard.IsGuarded(session.JsonPath))
            {
                if (session.ForCompose || session.FromMail) text.Append("  図エディタの図はメールの本文の図で渡していないので、「選んだところ」「選んだもの」「選んだ図形」「選んだセル」「このセル」「これ」「ここ」がこの図を指すなら、扱えないと伝える\n");
                text.Append(session.ForCompose
                    ? "  図は、メールを書く画面の作業用のフォルダ（AI に渡さない場所）にある。場所も中身も渡していない。尋ねたり探したりしない（図を直す頼みなら、利用者に図エディタで直してもらう）\n"
                    : session.FromMail
                        ? "  図は、利用者が閉じたメールの本文の図（保存していない手直しがあったので、図エディタに残してある。AI に渡さない場所にある）。場所も中身も渡していない。尋ねたり探したりしない（図を直す頼みなら、利用者に図エディタで直してもらう。利用者が「カーソル位置に挿入」で文書に入れたあとは、その文書の図として扱える）\n"
                        : "  図は、利用者が AI に渡さないと決めた場所にある。場所も中身も渡していない。尋ねたり探したりしない\n");
                return;
            }

            // 閉じた会話の図の付箋（2026-12-15 の 2 回目の見直し: 「図のファイル」と「確かめてから直す」を出すと、Claude が消したフォルダに書き直しうる）
            if (DrawingNoteGone(session))
            {
                text.Append("  この図は図の付箋だったが、そのターミナル（会話）が閉じられて、付箋のフォルダごとファイルが消えている（図エディタに見えている図は、どのファイルにも書いていない。利用者が「保存」を押しても保存されない）。場所は渡さない。この図のファイルを作らない・直さない。図を直す頼みなら、扱えないと伝える（残すなら、利用者に図形をコピーして、図エディタの「＋ 新しい図」に貼ってもらう）\n");
                return;
            }

            text.Append("  図のファイル: ").Append(session.JsonPath).Append("（画像は同じ名前の .png。Tsuzuri が作る）\n");
            if (DrawingFileUnreadable(session))
                text.Append("  今回はこのファイルに図エディタの今の図を書けていない（このファイルはほかで書き換わっていて、図エディタに読み込めなかった（").Append(session.UnreadableReason).Append("）ので、書き戻していない）。ファイルのほうが新しく、図エディタに見えている図とは違う。直す前に利用者に確かめる\n");
            else if (session.FileIsCurrent)
                text.Append("  このファイルには、図エディタの今の図（利用者がまだ保存していない手直しも）が書いてある。直すときは、このファイルを読んでから書き換える\n");
            else if (File.Exists(session.JsonPath))
                text.Append("  今回はこのファイルに図エディタの今の図を書けていない。ファイルの図は、図エディタに見えている図より古いかもしれない。直す前に利用者に確かめる\n");
            else
                text.Append("  今回はこのファイルに図エディタの今の図を書けていない（ファイルはまだ無い）。直す前に利用者に確かめる\n");
            if (session.NoteFolder != null)
            {
                text.Append("  これは、まだ置いていない図の付箋（利用者がセッションの切り替えの「＋ 図」で描き始めた図。ファイルは新しい図の置き場にある。AI に渡す場所）。利用者が図エディタの「保存」を押すと、Tsuzuri がターミナル ").Append(session.NoteOwner)
                    .Append(" の付箋のフォルダに「図 日時.json」と .png で写し、このタブを閉じる（文書・メールには入らない。この図には「カーソル位置に挿入」も「入れる先」も無い。保存せずに閉じると捨てるので、閉じるときに保存するか尋ねられる）。リンクは書かず、ファイルをほかへ写さない。文書・メールの本文に入れる図は、この図に描かない\n");
            }
            else if (!session.IsNew && NoteRules.Inside(NotesHost.NotesRoot, session.JsonPath))
            {
                text.Append("  これは図の付箋（付箋のフォルダの図。文書の図ではないので、リンクは書かない。利用者が図エディタで「保存」を押すと、付箋のカードの画像も変わる）。「付箋」の段の「この会話のターミナル … の付箋のフォルダ」の中の図なら、この会話の図の付箋。ほかのフォルダなら（その行が無いときも）、ほかのターミナルの図の付箋で、利用者がこの図を直すようはっきり頼んだときだけ書き換える（Claude Code が尋ねる。利用者の答えを待つ）\n");
            }
            else if (session.IsNew)
            {
                text.Append("  これは新しく描いている図で、まだどの文書にも入れていない（ファイルは新しい図の置き場にある。AI に渡す場所）。利用者が図エディタの「カーソル位置に挿入」を押すと、Tsuzuri が入れる先の添付フォルダに写してリンクを入れるので、リンクは書かず、ファイルをほかへ写さない\n");
                text.Append("  今「カーソル位置に挿入」を押したときの入れる先: ").Append(DrawingInsertTargetName()).Append('\n');
            }

            var ids = session.View.SelectedIds;
            if (ids.Count > 0)
                text.Append("  図エディタで選んでいる図形の id: ").Append(string.Join(", ", ids)).Append('\n');
            else
                text.Append("  図エディタで選んでいる図形: なし\n");

            // 表のセル（2026-12-14）。表（図形の 1 つ）の中のセルを選んでいるときだけ書く。そのとき、上の id はその表 1 つ
            var cells = session.View.SelectedCells;
            if (cells != null && ids.Count == 1)
                text.Append("  図エディタで選んでいる表のセル: ").Append(cells).Append("（上の id の表（type が table の図形）の中のセル。図のファイルの、その図形の \"table\" の \"cells\" の \"cell\" と同じ呼び名。範囲は「左上:右下」で、結合したセル 1 つも範囲で出る。ファイルにはセルを 1 つずつ書く。字も書式も無いセルは \"cells\" に書かれていない（直すときは足す））\n");
        }
    }
}
