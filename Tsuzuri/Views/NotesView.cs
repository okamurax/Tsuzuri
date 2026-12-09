using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 共通ノートのウィンドウの中身（2026-12-09。つまみで出すアプリ）。メモ 1 件（ファイル 1 つ）がカード 1 枚で、新しい順に左上から並ぶ。
    /// ここは一覧だけ。カードを押すと、そのメモをエディタで開く（書く・直すのはエディタ）。上の欄に題を打って Enter で、新しいメモを作って開く。
    /// カードにマウスを載せると × が出て、押すとごみ箱へ送る。中身は SharedNotes（MainWindow.Notes.cs がつなぐ）。
    /// </summary>
    public sealed class NotesView : DockPanel
    {
        private readonly NoteWall _wall = new NoteWall();
        private readonly TextBlock _empty;
        private readonly TextBox _title;

        /// <summary>上の欄で新しいメモを作る（題）。作れたら true（欄を空にする）。</summary>
        public Func<string, bool> NewNote;

        /// <summary>カードを押した（そのメモの場所）。</summary>
        public Action<string> Open;

        /// <summary>カードの × を押した（そのメモの場所）。</summary>
        public Action<string> Remove;

        /// <summary>「フォルダを開く」を押した。</summary>
        public Action OpenFolder;

        public NotesView()
        {
            Background = DarkUi.Res("PageBackground");
            LastChildFill = true;

            // 上の段: 新しいメモの題の欄と「フォルダを開く」
            _title = new TextBox
            {
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextPrimary"),
                CaretBrush = DarkUi.Res("TextPrimary"),
                FontSize = 13,
                Padding = new Thickness(0),
                MaxLength = SharedNotes.MaxTitle,
            };
            var hint = new TextBlock { Text = "新しいメモの題を入力して Enter…", FontSize = 13, Foreground = DarkUi.Res("TextMuted"), IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0) };
            var titleGrid = new Grid();
            titleGrid.Children.Add(hint);
            titleGrid.Children.Add(_title);
            var titleFrame = new Border
            {
                Child = titleGrid,
                Width = 420,
                CornerRadius = new CornerRadius(8),
                Background = DarkUi.Res("ChromeBackground"),
                BorderBrush = DarkUi.Res("InputBorder"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 8, 12, 8),
                Cursor = Cursors.IBeam,
                ToolTip = "題を打って Enter を押すと、新しいメモ（ファイル）を作ってエディタで開く",
            };
            titleFrame.MouseLeftButtonDown += (sender, e) =>
            {
                Keyboard.Focus(_title);
                e.Handled = true;
            };
            _title.TextChanged += delegate { hint.Visibility = _title.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; };
            _title.IsKeyboardFocusWithinChanged += delegate { titleFrame.BorderBrush = DarkUi.Res(_title.IsKeyboardFocusWithin ? "AccentBrush" : "InputBorder"); };
            _title.KeyDown += (sender, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    _title.Clear();
                    return;
                }
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                var title = SharedNotes.CleanTitle(_title.Text);
                if (title.Length == 0) return;
                var make = NewNote;
                if (make != null && make(title)) _title.Clear();
            };
            var folder = new Button { Content = "フォルダを開く", FontSize = 12, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(10, 0, 0, 0), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = "共通ノートのメモ（.md のファイル）を置いているフォルダを、エクスプローラで開く" };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) folder.Style = style;
            folder.Click += delegate
            {
                var open = OpenFolder;
                if (open != null) open();
            };
            var top = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 16, 16, 10) };
            top.Children.Add(titleFrame);
            top.Children.Add(folder);
            SetDock(top, Dock.Top);
            Children.Add(top);

            _empty = new TextBlock
            {
                Text = "メモはまだありません。上の欄に題を打って Enter を押すか、AI の会話で「共通ノートに書いておいて」と頼みます。",
                FontSize = 13, Foreground = DarkUi.Res("TextMuted"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(16, 12, 16, 0),
            };
            SetDock(_empty, Dock.Top);
            Children.Add(_empty);

            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Margin = new Thickness(16, 4, 6, 8) };
            _wall.Margin = new Thickness(0, 0, 10, 8);
            _wall.HorizontalAlignment = HorizontalAlignment.Center;
            scroll.Content = _wall;
            Children.Add(scroll);
        }

        /// <summary>カードを、渡したメモ（新しい順）に合わせて作り直す。</summary>
        public void SetNotes(IList<SharedNote> notes)
        {
            _wall.Children.Clear();
            foreach (var note in notes) _wall.Children.Add(MakeCard(note));
            _empty.Visibility = notes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private UIElement MakeCard(SharedNote note)
        {
            var title = new TextBlock
            {
                Text = note.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("TextPrimary"),
                TextWrapping = TextWrapping.Wrap, MaxHeight = 54, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 20, 0),
            };
            var close = new TextBlock
            {
                Text = "×", FontSize = 14, Width = 18, TextAlignment = TextAlignment.Center, Foreground = DarkUi.Res("TextMuted"), Background = Brushes.Transparent,
                Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0,
                ToolTip = "このメモを消す（ごみ箱へ送る）",
            };
            var head = new Grid();
            head.Children.Add(title);
            head.Children.Add(close);
            var body = new StackPanel();
            body.Children.Add(head);
            if (note.Snippet.Length > 0)
            {
                body.Children.Add(new TextBlock
                {
                    Text = note.Snippet, FontSize = 12, Foreground = DarkUi.Res("TextPrimary"), Opacity = 0.82,
                    TextWrapping = TextWrapping.Wrap, MaxHeight = 150, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 0),
                });
            }
            body.Children.Add(new TextBlock
            {
                Text = note.Created.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), FontSize = 11, Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(0, 8, 0, 0),
            });
            var frame = new Border
            {
                Child = body,
                CornerRadius = new CornerRadius(8),
                Background = DarkUi.Res("ChromeBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 8, 10),
                Cursor = Cursors.Hand,
                ToolTip = note.Name + "\n押すと、エディタで開く",
            };
            frame.MouseEnter += delegate
            {
                frame.BorderBrush = DarkUi.Res("ThumbFillHover");
                frame.Background = DarkUi.Res("HoverFill");
                close.Opacity = 1;
            };
            frame.MouseLeave += delegate
            {
                frame.BorderBrush = DarkUi.Res("BorderBrushSoft");
                frame.Background = DarkUi.Res("ChromeBackground");
                close.Opacity = 0;
            };
            close.MouseEnter += delegate { close.Foreground = DarkUi.Res("TextPrimary"); };
            close.MouseLeave += delegate { close.Foreground = DarkUi.Res("TextMuted"); };
            // 押したのと同じ所で離したときだけ動かす（題の欄で字を選んでいて、カードや × の上で離しただけでは、開かない・消さない。
            // 押している間に一覧が作り直されたら、カードごと替わるので何も起きない）
            var pressedClose = false;
            var pressedCard = false;
            close.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                pressedClose = true;
            };
            close.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;
                if (!pressedClose) return;
                pressedClose = false;
                var remove = Remove;
                if (remove != null) remove(note.Path);
            };
            frame.MouseLeftButtonDown += (sender, e) =>
            {
                if (e.Handled) return;
                pressedCard = true;
            };
            frame.MouseLeftButtonUp += (sender, e) =>
            {
                if (e.Handled) return;
                e.Handled = true;
                if (!pressedCard) return;
                pressedCard = false;
                var open = Open;
                if (open != null) open(note.Path);
            };
            frame.MouseLeave += delegate
            {
                pressedCard = false;
                pressedClose = false;
            };
            return frame;
        }

        /// <summary>
        /// カードを並べる板。決まった幅の列を、幅に入るだけ作り、カードを並びの順に左の列から 1 枚ずつ配る（端の列の次は左の列へ戻る）。
        /// 列の中は上に詰める（高さの違うカードが並んでも、すき間を空けない）。読む順は、左上から右へ、端まで行ったら次の段の左から。
        /// </summary>
        private sealed class NoteWall : Panel
        {
            private const double CardWidth = 260;
            private const double Gap = 12;

            private static int Columns(double width, int count)
            {
                if (double.IsInfinity(width) || double.IsNaN(width)) return Math.Max(1, count);
                return Math.Max(1, (int)Math.Floor((width + Gap) / (CardWidth + Gap)));
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                var children = InternalChildren.Cast<UIElement>().ToList();
                var columns = Columns(availableSize.Width, children.Count);
                var heights = new double[columns];
                for (var index = 0; index < children.Count; index++)
                {
                    children[index].Measure(new Size(CardWidth, double.PositiveInfinity));
                    heights[index % columns] += children[index].DesiredSize.Height + Gap;
                }
                var used = Math.Min(columns, Math.Max(1, children.Count));
                return new Size(used * CardWidth + (used - 1) * Gap, Math.Max(0, heights.Max() - Gap));
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                var children = InternalChildren.Cast<UIElement>().ToList();
                var columns = Columns(finalSize.Width, children.Count);
                var heights = new double[columns];
                for (var index = 0; index < children.Count; index++)
                {
                    var child = children[index];
                    var column = index % columns;
                    child.Arrange(new Rect(column * (CardWidth + Gap), heights[column], CardWidth, child.DesiredSize.Height));
                    heights[column] += child.DesiredSize.Height + Gap;
                }
                return finalSize;
            }
        }
    }
}
