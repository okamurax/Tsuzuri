using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 表エディタのウィンドウ（2026-12-11。SPEC 8.4.2。利用者の考え: 表エディタもつまみにする。そうしないと表を挿入できない）。
    //
    // 図エディタ（DrawingHost.cs）と同じ形: つまみで出す独立したウィンドウ（Views/AppWindow。アプリに1つ。キーは "table"）に、表をタブでいくつでも開く。
    // ・新しい表は、タブの並びの「＋ 新しい表」（つまみで出したときに表を1つも開いていなければ、新しい表を1つ開く）。
    //   「カーソル位置に挿入」で、最後にカーソルを置いた本文（文書か、メールを書く画面。図エディタと同じ入れ先）のカーソルのある段落の下に入れて、そのタブを閉じる
    // ・本文の表を押すと、その表をタブで開く（もう開いていれば、そのタブに切り替える）。「保存」で元の表と置き換えて、そのタブを閉じる
    // ・開いている間も本文を直せる（前はモーダルで、閉じるまでエディタを操作できなかった）。表の頭と終わりに印（TextAnchor）を付けて追い、
    //   書き戻す前に、元の表のまま（開いたときと同じ字）かを確かめる。外の書き換えで読み直して印が消えても、開いたときも今も同じ字の表が文書に1つだけならそこに書き戻す。
    //   表が変わった・消えた・同じ字の表が2つ以上あるなら書き戻さず、編集した表をクリップボードに入れて知らせ、タブは開いたまま
    // ・表の中身は AI に渡さない（今の状態に表エディタの段は無く、最後に触ったウィンドウにも数えない。決まりのファイル rules-screen.md の「画面の作り」のつまみの並びにだけ書く）
    internal static partial class TableHost
    {
        /// <summary>表エディタで開いている表（タブ1つ）。</summary>
        private sealed class TableSession
        {
            public TableEditor.TableEditorView View;

            /// <summary>タブに出す名前（文書の表は「表 — 文書の名前」、新しい表は「新しい表 1」など）。</summary>
            public string Name;

            /// <summary>タブの並びの、この表のつまみ。</summary>
            public Border Tab;
            public TextBlock TabText;

            /// <summary>まだ文書に入れていない新しい表（「カーソル位置に挿入」で入れる）。</summary>
            public bool IsNew;

            /// <summary>文書の表: 開いた本文・そのときの文書・表の始まりの印・開いたときの表の字。</summary>
            public MarkdownView Source;
            public TextDocument Document;
            public TextAnchor Anchor;
            public TextAnchor AnchorEnd;
            public string Original;

            /// <summary>開いたとき、同じ字の表が文書にこの1つだけだったか（印が消えたときに字で探してよいか）。</summary>
            public bool Unique;

            /// <summary>書き戻した・入れた先（閉じたあと、そこへキーを戻す）。</summary>
            public MarkdownView Done;
        }

        /// <summary>表エディタで開いている表（タブの並びの順。アプリに1つの表エディタ）。</summary>
        private static readonly List<TableSession> _tables = new List<TableSession>();

        /// <summary>表エディタで表を開いているか（アプリを閉じる前の確かめに使う）。</summary>
        internal static bool AnyTableOpen
        {
            get { return _tables.Count > 0; }
        }

        /// <summary>表エディタで見えている表（選んでいるタブ）。表を開いていなければ null。</summary>
        private static TableSession _table;

        /// <summary>新しい表の番号（「新しい表 1」など。起動している間の通し番号）。</summary>
        private static int _tableNumber;

        /// <summary>表エディタのウィンドウ（初めて出すときに作る）。</summary>
        private static AppWindow _tableWindow;

        /// <summary>表エディタのウィンドウ（まだ作っていなければ null）。閉じる前に前へ出す・起動のときの下ごしらえに渡す。</summary>
        internal static AppWindow TableWindow
        {
            get { return _tableWindow; }
        }

        /// <summary>表エディタのウィンドウの中身（上にタブの並び、その下に見えている表）。</summary>
        private static StackPanel _tableStrip;
        private static ContentControl _tableBody;

        /// <summary>すべての表を閉じている最中（同じ表を2度尋ねない）。</summary>
        private static bool _closingAllTables;

        /// <summary>表エディタの確かめのダイアログの親（表エディタのウィンドウを出していればその前に出す）。</summary>
        private static Window TableDialogOwner
        {
            get { return MainWindow.DialogOwnerFor(_tableWindow); }
        }

        /// <summary>表エディタのウィンドウを出しているか。</summary>
        internal static bool TableShown
        {
            get { return _tableWindow != null && _tableWindow.IsShown; }
        }

        /// <summary>表エディタのウィンドウを出して前に出す（表を1つも開いていなければ、新しい表を1つ開く）。</summary>
        internal static void ShowTableWindow()
        {
            EnsureTableWindow();
            if (_tables.Count == 0)
            {
                NewTable();
                return;
            }
            AppCore.ShowAppWindow(_tableWindow, true);
            if (_table != null) FocusTable(_table);
        }

        internal static void EnsureTableWindow()
        {
            if (_tableWindow != null) return;

            // 上のタブの並び（表の名前と ×）と、その右の「＋ 新しい表」（図エディタと同じ形）
            _tableStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
            var add = new Button
            {
                Content = "＋ 新しい表",
                ToolTip = "新しい表をタブで開く。打ったら「カーソル位置に挿入」で、最後にカーソルを置いた本文に入れる",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 2),
                Style = Application.Current.TryFindResource("ToolButton") as Style,
            };
            add.Click += delegate { NewTable(); };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_tableStrip);
            row.Children.Add(add);
            var scroll = new ScrollViewer
            {
                Content = row,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
            };
            var bar = new Border
            {
                Child = scroll,
                Padding = new Thickness(6, 4, 6, 0),
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("FrameBorder"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            DockPanel.SetDock(bar, Dock.Top);
            _tableBody = new ContentControl { Focusable = false };
            var host = new DockPanel { LastChildFill = true };
            host.Children.Add(bar);
            host.Children.Add(_tableBody);

            // 最後に触ったウィンドウには数えない（表の中身は AI に渡さないので、AI への「これ」の相手にしない。セッションの切り替え・共通ターミナル・ブラウザと同じ）
            _tableWindow = AppCore.CreateAppWindow("表エディタ — Tsuzuri", host, "table", false);
            // × は、開いている表をすべて閉じる（変えていればそれぞれ尋ねる。どれかで「キャンセル」なら、そこで止めて隠さない）。最後の表を閉じたら EndTable が隠す
            _tableWindow.CanHide = () =>
            {
                CloseAllTables();
                return _tables.Count == 0;
            };
        }

        /// <summary>開いている表をすべて閉じる（それぞれのタブに切り替えてから「閉じる」と同じ。キャンセルされたらそこで止める）。すべて閉じたら true。</summary>
        internal static bool CloseAllTables()
        {
            if (_closingAllTables) return false;
            _closingAllTables = true;
            try
            {
                foreach (var session in _tables.ToList())
                {
                    if (!_tables.Contains(session)) continue;
                    if (!CloseTable(session)) return false;
                }
                return _tables.Count == 0;
            }
            finally
            {
                _closingAllTables = false;
            }
        }

        /// <summary>新しい表をタブで開く（「カーソル位置に挿入」で文書に入れる）。</summary>
        private static void NewTable()
        {
            var session = new TableSession { IsNew = true, Name = "新しい表 " + (++_tableNumber) };
            AddTable(session, new TableEditor.TableEditorView(string.Empty, true));
            _tableWindow.Status("新しい表: 打ったら「カーソル位置に挿入」で、最後にカーソルを置いた本文（文書か、メールを書く画面）のカーソルのある段落の下に入れます。1行目が見出しの行になります");
        }

        /// <summary>
        /// 本文の表を押した（MarkdownView.EditTable から。AppCore.Start がつなぐ）: 表エディタのタブで開く（もう開いていれば、そのタブに切り替える）。
        /// </summary>
        internal static void OpenTableEditor(MarkdownView view, int firstLine, string original, TableModel model)
        {
            // 印が消えていても（外の書き換えで読み直した）、字で探して同じ表なら、そのタブ（2026-12-11 のレビュー。前は同じ表のタブが2つになった）
            var existing = _tables.FirstOrDefault(other => !other.IsNew && other.Source == view
                && view.TableLineOf(other.Document, other.Anchor, other.AnchorEnd, other.Original, other.Unique) == firstLine);
            if (existing != null)
            {
                SelectTable(existing);
                AppCore.ShowAppWindow(_tableWindow, true);
                return;
            }

            var name = view == MailHost.ComposeEditor ? "メールの本文" : string.IsNullOrEmpty(view.FilePath) ? "文書" : Path.GetFileNameWithoutExtension(view.FilePath);
            TextAnchor start, end;
            view.AnchorTable(firstLine, out start, out end);
            var session = new TableSession
            {
                Name = "表 — " + name + " " + firstLine + " 行目",
                Source = view,
                Document = view.Document,
                Anchor = start,
                AnchorEnd = end,
                Original = original,
                Unique = view.CountTables(original) == 1,
            };
            AddTable(session, new TableEditor.TableEditorView(model.ToExchange(), false));
            _tableWindow.Status("表を開きました（" + name + " の " + firstLine + " 行目）。「保存」で本文の表に書き戻します。開いている間に本文のこの表を直すと、書き戻せなくなります");
        }

        /// <summary>表をタブに足して見せる。</summary>
        private static void AddTable(TableSession session, TableEditor.TableEditorView view)
        {
            session.View = view;
            view.Saving = exchange =>
            {
                if (!(session.IsNew ? InsertTable(session, exchange) : SaveTable(session, exchange))) return false;
                EndTable(session);
                return true;
            };
            view.CloseRequested += delegate { CloseTable(session); };
            EnsureTableWindow();
            _tables.Add(session);
            MakeTableTab(session);
            SelectTable(session);
            AppCore.ShowAppWindow(_tableWindow, true);
            AppCore.PaintTabs();
        }

        /// <summary>タブの並びに、この表のつまみ（名前と ×）を作る。押すとこの表に切り替え、× か真ん中のボタンで閉じる。</summary>
        private static void MakeTableTab(TableSession session)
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
                ToolTip = "この表を閉じる（表エディタの「閉じる」と同じ）",
            };
            close.MouseEnter += delegate { close.Background = DarkUi.Res("HoverFill"); };
            close.MouseLeave += delegate { close.Background = Brushes.Transparent; };
            close.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                CloseTable(session);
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
                ToolTip = session.IsNew ? "まだ文書に入れていない新しい表（「カーソル位置に挿入」で文書に入れる）" : session.Source.FilePath,
            };
            session.Tab.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                SelectTable(session);
            };
            session.Tab.MouseDown += (sender, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                CloseTable(session);
            };
            session.Tab.MouseEnter += delegate { PaintTableTabs(); };
            session.Tab.MouseLeave += delegate { PaintTableTabs(); };
            _tableStrip.Children.Add(session.Tab);
        }

        /// <summary>この表を見せる（タブを切り替える）。</summary>
        private static void SelectTable(TableSession session)
        {
            if (!_tables.Contains(session)) return;
            var changed = _table != session;
            _table = session;
            if (_tableBody.Content != session.View) _tableBody.Content = session.View;
            _tableWindow.Title = "表エディタ — " + session.Name + " — Tsuzuri";
            PaintTableTabs();
            if (changed) session.Tab.BringIntoView();
            FocusTable(session);
        }

        /// <summary>キー入力を表のマス目へ移す（組み版のあとで）。</summary>
        private static void FocusTable(TableSession session)
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_table == session && _tableWindow.IsActive) session.View.FocusEditor();
            }), DispatcherPriority.Loaded);
        }

        /// <summary>タブの色（見えている表は青い地、マウスが載れば地を付ける）。</summary>
        private static void PaintTableTabs()
        {
            foreach (var session in _tables)
            {
                var shown = session == _table;
                var hover = session.Tab.IsMouseOver;
                session.Tab.Background = shown ? DarkUi.Res(hover ? "AccentFillHover" : "AccentFill") : hover ? DarkUi.Res("HoverFill") : Brushes.Transparent;
                session.TabText.Foreground = DarkUi.Res(shown ? "AccentText" : hover ? "SidebarTextActive" : "SidebarText");
            }
        }

        /// <summary>
        /// この表のタブに切り替えてから閉じる。変えていれば、文書の表は書き戻すか、新しい表は入れるかを尋ねる（「キャンセル」・書き戻せない・入れられないなら閉じない）。閉じたら true。
        /// </summary>
        private static bool CloseTable(TableSession session)
        {
            if (!_tables.Contains(session)) return true;
            SelectTable(session);
            if (session.IsNew ? !session.View.IsBlank : session.View.IsModified)
            {
                var answer = Tsuzuri.Views.Dialog.Show(TableDialogOwner,
                    session.IsNew
                        ? "「" + session.Name + "」は、まだ文書に入れていません。" + Environment.NewLine + "カーソル位置に挿入しますか？（「いいえ」なら入れずに捨てます）"
                        : "「" + session.Name + "」の変更を、本文の表に書き戻しますか？",
                    "表エディタ", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                if (answer == MessageBoxResult.Cancel) return false;
                if (answer == MessageBoxResult.Yes)
                {
                    var exchange = session.View.Exchange();
                    if (!(session.IsNew ? InsertTable(session, exchange) : SaveTable(session, exchange))) return false;
                }
            }
            EndTable(session);
            return true;
        }

        /// <summary>
        /// 文書の表の「保存」: 本文の表が開いたときのままなら、編集した表と置き換える（1回の書き換え。Ctrl+Z 1回で戻る）。書き戻せたら true。
        /// 本文の画面を閉じた・別のページにした・表を直した・消したなら書き戻さず、編集した表をクリップボードに入れて知らせ、false（タブは開いたまま）。
        /// </summary>
        private static bool SaveTable(TableSession session, string exchange)
        {
            var view = session.Source;
            var model = TableModel.Parse(session.Original.Replace("\r\n", "\n").Split('\n'));
            if (model == null || !model.ReplaceWith(exchange)) return false;
            var markdown = model.Serialize(view.NewLine);

            // 表を開いたページが、しまってあるタブ（同じ文書のタブ。MainWindow.DocTabs.cs）にあれば、そのタブを出してから書き戻す（出すときに、文書の今の中身に合わせる）
            if (view != MailHost.ComposeEditor)
            {
                foreach (var window in MainWindow.OpenWindows)
                {
                    if (window.ShowDocTabHolding(view)) break;
                }
            }
            var alive = view == MailHost.ComposeEditor || MainWindow.OpenWindows.Any(window => window.HoldsView(view));
            if (alive && view == MailHost.ComposeEditor && MailHost.ComposeBusy)
            {
                Tsuzuri.Views.Dialog.Show(TableDialogOwner, "メールを送っている途中なので、書く画面の本文の表に書き戻せません。終わるまで待ってください。", "表エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            // 開いた所の印が消えて、同じ字の表を探して見つけたときは、そこへ書き戻すかを尋ねる（開いた表を消して、別の所に同じ字の表があるだけかもしれない。2026-12-14 のレビュー）
            Func<int, bool> confirm = line => Tsuzuri.Views.Dialog.Show(TableDialogOwner,
                "開いた所の表が見つかりません（消した・動かした、または文書が外で書き換わった）。" + Environment.NewLine +
                "開いたときと同じ字の表が " + line + " 行目に1つあります。この表を、編集した表で置き換えますか？" + Environment.NewLine +
                "（「いいえ」なら書き戻さず、編集した表をクリップボードに入れます）",
                "表エディタ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (alive && view.ReplaceTable(session.Document, session.Anchor, session.AnchorEnd, session.Original, session.Unique, markdown, confirm))
            {
                session.Done = view;
                var message = "表を書き戻しました（" + (view == MailHost.ComposeEditor ? "メールを書く画面の本文" : Path.GetFileName(view.FilePath)) + "）";
                _tableWindow.Status(message);
                if (view == MailHost.ComposeEditor) MailHost.MailStatus(message);
                else foreach (var window in MainWindow.OpenWindows.Where(window => window.HoldsView(view))) window.Status(message);
                return true;
            }

            try { Clipboard.SetText(markdown); } catch (Exception) { }
            Tsuzuri.Views.Dialog.Show(TableDialogOwner,
                (alive ? "表エディタで開いている間に、本文の表が変わった（か消えた。同じ表が2つ以上あって決められないときも）ため、書き戻しませんでした。"
                       : "この表を開いた本文の画面が閉じられたため、書き戻しませんでした。") + Environment.NewLine +
                "編集した表（Markdown の表）はクリップボードに入れたので、貼り付けて使えます。表エディタのタブは開いたままです。",
                "表エディタ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        /// <summary>
        /// 新しい表の「カーソル位置に挿入」: 最後にカーソルを置いた本文（図エディタと同じ入れ先。DrawingInsertTarget）のカーソルのある段落の下に入れる。入れられたら true。
        /// 入れられなければ知らせて false（表は開いたまま）。
        /// </summary>
        private static bool InsertTable(TableSession session, string exchange)
        {
            if (session.View.IsBlank)
            {
                Tsuzuri.Views.Dialog.Show(TableDialogOwner, "表が空です。字を打ってから押してください（1行目が見出しの行になります）。", "表エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            var target = DrawingHost.DrawingInsertTarget();
            string refusal = null;
            if (target == null)
                refusal = "表を入れる本文がありません。文書を開いて、入れたい所にカーソルを置いてから、もう一度押してください。";
            else if (target == MailHost.ComposeEditor && MailHost.ComposeBusy)
                refusal = "メールを送っている途中なので、書く画面の本文に表を入れられません。終わるまで待ってください。";
            var model = TableModel.Parse(new[] { "| |", "| --- |" });
            if (refusal == null && (model == null || !model.ReplaceWith(exchange))) refusal = "表を Markdown の表にできませんでした。";
            if (refusal == null) refusal = target.InsertTableBlock(model.Serialize(target.NewLine));
            if (refusal != null)
            {
                Tsuzuri.Views.Dialog.Show(TableDialogOwner, refusal, "表エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            // 隠れているエディタに入れた（InsertTableBlock は本文にキーボードを移す）: ほかの表がまだ開いていて表エディタが残るなら、表エディタを前に出し直す（図エディタと同じ）
            if (target != MailHost.ComposeEditor && MainWindow.FrontWindow() == null && _tables.Count > 1)
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate { if (_tableWindow != null && _tableWindow.IsShown && _tables.Count > 0) _tableWindow.Activate(); }), DispatcherPriority.ApplicationIdle);
            session.Done = target;
            var message = "表を入れました（" + (target == MailHost.ComposeEditor ? "メールを書く画面の本文" : Path.GetFileName(target.FilePath)) + "）";
            _tableWindow.Status(message);
            if (target == MailHost.ComposeEditor) MailHost.MailStatus(message);
            else foreach (var window in MainWindow.OpenWindows.Where(window => window.HoldsView(target))) window.Status(message);
            return true;
        }

        /// <summary>表を閉じた（書き戻した・入れた・閉じた）。タブを外す。最後の表なら表エディタを隠し、キーを本文へ戻す。</summary>
        private static void EndTable(TableSession session)
        {
            if (!_tables.Contains(session)) return;

            var index = _tables.IndexOf(session);
            _tables.Remove(session);
            _tableStrip.Children.Remove(session.Tab);
            if (_table == session)
            {
                _table = null;
                _tableBody.Content = null;
                if (_tables.Count > 0) SelectTable(_tables[Math.Min(index, _tables.Count - 1)]);
            }
            AppCore.PaintTabs();
            if (_tables.Count > 0) return;   // ほかの表がまだ開いている

            _tableWindow.Title = "表エディタ — Tsuzuri";
            // 最後の表を閉じたら隠す（次につまみで出すと、新しい表を開く）。図エディタと同じく、× で閉じている最中なら隠すのは AppWindow に任せ、
            // 自分で隠すときは、ほかに出ているウィンドウが無ければ同じ場所に空のウィンドウを出す。アプリを終えている最中は出さない
            var hiding = !_tableWindow.IsClosing;
            var place = AppCore.BoundsOf(_tableWindow);
            var maximized = _tableWindow.WindowState == WindowState.Maximized;
            if (hiding) _tableWindow.Hide();
            AppCore.PaintTabs();
            try
            {
                ReturnFromTable(session);
            }
            finally
            {
                if (hiding && !MainWindow.ExitingApp) AppCore.KeepSomethingShown(place, maximized);
            }
        }

        /// <summary>最後の表を閉じたあと、書き戻した・入れた本文（無ければ表を開いた本文）へ戻す。</summary>
        private static void ReturnFromTable(TableSession session)
        {
            if (MainWindow.ExitingApp) return;
            var back = session.Done ?? session.Source;
            if (back != null && back == MailHost.ComposeEditor)
            {
                if (!MailHost.ComposeOpen) return;
                MailHost.ShowMail(true);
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
    }
}
