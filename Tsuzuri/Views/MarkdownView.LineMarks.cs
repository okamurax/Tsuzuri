using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Tsuzuri.Markdown;

namespace Tsuzuri.Views
{
    // MarkdownView の一部: 行の印（2026-12-09。利用者の希望: エディタの行にブックマークのようなもの。行番号の左を押すと印が付き、
    // 検索の欄を 3 つに分けた右端に、印を付けた行を並べる）。見出しのブックマーク（行番号の右ボタンのダブルクリック。見出しの名前で覚える）とは別。
    // ・付け外し: 行番号の左の細い欄を押す。上に乗ると、その行に薄い印が出る
    // ・一覧: 検索の欄の右の 3 分の 1。行の順に、行番号とその行の文字。押すとその行へ。行に乗ると × が出て外せる
    // ・書き換えには追いかける（行の頭に錨を置く。行の頭で Enter を押しても、印は元の文字の行に付いたまま）。行ごと消すと、印も消える
    // ・ファイルごとに state.json の lineMarks に、ページ・行番号・その行の文字で覚える。開くときは、覚えた行の文字が同じならその行、
    //   違えば同じ文字の行のうち一番近いもの、無ければ覚えた行番号（ほかで書き換えられても、印を黙って捨てない）
    public partial class MarkdownView
    {
        /// <summary>このファイルの行の印（state.json の lineMarks。全部のページの分）。ファイルが無い（状態を持たない）ときは null。</summary>
        public Func<List<LineMark>> LineMarksSource;

        /// <summary>行の印を付け外しした（受け手が state.json に書く）。</summary>
        public event EventHandler LineMarksEdited;

        private readonly List<TextAnchor> _marked = new List<TextAnchor>();
        private StackPanel _lineMarkList;
        private LineMarkMargin _lineMarkMargin;
        private bool _markedLoaded;
        private readonly DispatcherTimer _lineMarkDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };

        /// <summary>行番号の左に印の欄を置く（SetUpLeftMargins のあと）。</summary>
        private void SetUpLineMarks()
        {
            _lineMarkMargin = new LineMarkMargin(this);
            var index = 0;
            for (var i = 0; i < TextArea.LeftMargins.Count; i++)
            {
                if (TextArea.LeftMargins[i] is LineNumberMargin)
                {
                    index = i;
                    break;
                }
            }
            TextArea.LeftMargins.Insert(index, _lineMarkMargin);

            _lineMarkDelay.Tick += delegate
            {
                _lineMarkDelay.Stop();
                RebuildLineMarks();
            };
            TextChanged += delegate
            {
                if (_marked.Count == 0) return;
                _lineMarkDelay.Stop();
                _lineMarkDelay.Start();
            };
        }

        /// <summary>検索の欄の右の 3 分の 1（行の印の一覧）。</summary>
        private UIElement CreateLineMarkColumn()
        {
            _lineMarkList = new StackPanel();
            var scroll = new ScrollViewer();
            scroll.Content = _lineMarkList;
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            return scroll;
        }

        /// <summary>覚えていた印を、このページの行に付け直す（画面に出たとき 1 度だけ）。</summary>
        private void LoadLineMarks()
        {
            if (_markedLoaded) return;
            _markedLoaded = true;
            var list = LineMarksSource == null ? null : LineMarksSource();
            if (list != null)
            {
                var page = PageId ?? string.Empty;
                foreach (var saved in list.Where(mark => mark != null && (mark.Page ?? string.Empty) == page))
                {
                    var line = FindMarkedLine(saved);
                    if (line > 0 && !IsLineMarked(line)) AddLineMark(line);
                }
            }
            RebuildLineMarks();
        }

        /// <summary>
        /// 覚えている印（state.json の手元の一覧）から、このページの印を付け直す（2026-12-17）。しまっていたタブを出すときに、
        /// ほかのタブのページが覚えた今の印に合わせる（自分の古い印を残さない）。まだ 1 度も読み込んでいなければ、出たときに読むので何もしない。
        /// </summary>
        public void ReloadLineMarks()
        {
            if (!_markedLoaded) return;
            _marked.Clear();
            _markedLoaded = false;
            LoadLineMarks();
        }

        /// <summary>中身を入れ替える前に、今の印を控える（行番号とその行の文字。まだ読み込んでいなければ null）。</summary>
        private List<LineMark> SaveLineMarksForReload()
        {
            if (!_markedLoaded) return null;
            var page = PageId ?? string.Empty;
            return MarkedLines().Select(line => new LineMark { Page = page, Line = line, Text = LineText(line) }).ToList();
        }

        /// <summary>
        /// 中身を入れ替えたあと、控えた印を付け直す（開くときと同じ探し方: 同じ文字の行のうち一番近いもの、無ければ同じ行番号）。
        /// 行が動いていれば state.json にも書く（受け手が書く）。
        /// </summary>
        private void RestoreLineMarksAfterReload(List<LineMark> saved)
        {
            if (saved == null) return;
            _marked.Clear();
            foreach (var mark in saved)
            {
                var line = FindMarkedLine(mark);
                if (line > 0 && !IsLineMarked(line)) AddLineMark(line);
            }
            LineMarksChanged();
        }

        private int FindMarkedLine(LineMark saved)
        {
            var count = Document.LineCount;
            if (count == 0) return 0;
            var text = saved.Text ?? string.Empty;
            if (saved.Line >= 1 && saved.Line <= count && LineText(saved.Line) == text) return saved.Line;
            var best = 0;
            if (text.Trim().Length > 0)
            {
                for (var number = 1; number <= count; number++)
                {
                    if (LineText(number) != text) continue;
                    if (best == 0 || Math.Abs(number - saved.Line) < Math.Abs(best - saved.Line)) best = number;
                }
            }
            if (best > 0) return best;
            return Math.Max(1, Math.Min(count, saved.Line));
        }

        private string LineText(int number)
        {
            var line = Document.GetLineByNumber(number);
            return Document.GetText(line.Offset, line.Length);
        }

        private void AddLineMark(int number)
        {
            var anchor = Document.CreateAnchor(Document.GetLineByNumber(number).Offset);
            anchor.MovementType = AnchorMovementType.AfterInsertion;   // 行の頭に字や改行を足しても、元の文字の行に付いたまま
            anchor.SurviveDeletion = false;
            _marked.Add(anchor);
        }

        /// <summary>今の印の行番号（消えたもの・同じ行に重なったものは除いて、上から）。</summary>
        private List<int> MarkedLines()
        {
            _marked.RemoveAll(anchor => anchor.IsDeleted);
            return _marked.Select(anchor => anchor.Line).Distinct().OrderBy(line => line).ToList();
        }

        internal bool IsLineMarked(int number)
        {
            return _marked.Any(anchor => !anchor.IsDeleted && anchor.Line == number);
        }

        /// <summary>その行の印を付け外しする（行番号の左の欄を押した）。</summary>
        internal void ToggleLineMark(int number)
        {
            if (number < 1 || number > Document.LineCount) return;
            if (LineMarksSource == null || LineMarksSource() == null)
            {
                var status = StatusRequested;
                if (status != null) status(this, "保存したファイルでだけ、行に印を付けられます");
                return;
            }
            if (IsLineMarked(number)) _marked.RemoveAll(anchor => anchor.IsDeleted || anchor.Line == number);
            else AddLineMark(number);
            LineMarksChanged();
        }

        private void LineMarksChanged()
        {
            RebuildLineMarks();
            if (StoreLineMarks())
            {
                var edited = LineMarksEdited;
                if (edited != null) edited(this, EventArgs.Empty);
            }
        }

        /// <summary>このページの印を、state.json の一覧（手元のもの）に書き写す。変わったら true（書くのは受け手）。</summary>
        public bool StoreLineMarks()
        {
            if (IsMirror) return false;   // 出していないタブの写しの印は覚えない（覚えるのは、出しているタブのページの分。写しの古い印で上書きしない）
            if (!_markedLoaded) return false;   // まだ読み込んでいない（読む前の空の印で、覚えていたものを消さない）
            var list = LineMarksSource == null ? null : LineMarksSource();
            if (list == null) return false;
            var page = PageId ?? string.Empty;
            var mine = MarkedLines().Select(line => new LineMark { Page = page, Line = line, Text = LineText(line) }).ToList();
            var before = list.Where(mark => mark != null && (mark.Page ?? string.Empty) == page).ToList();
            if (before.Count == mine.Count && before.Zip(mine, (a, b) => a.Line == b.Line && a.Text == b.Text).All(same => same)) return false;
            list.RemoveAll(mark => mark == null || (mark.Page ?? string.Empty) == page);
            list.AddRange(mine);
            return true;
        }

        /// <summary>一覧を並べ直し、欄の印を描き直す。</summary>
        private void RebuildLineMarks()
        {
            if (_lineMarkMargin != null) _lineMarkMargin.InvalidateVisual();
            if (_lineMarkList == null) return;
            _lineMarkList.Children.Clear();
            var lines = MarkedLines();
            if (lines.Count == 0)
            {
                _lineMarkList.Children.Add(CreateHint(LineMarksSource == null || LineMarksSource() == null
                    ? "ファイルを保存すると、行に印を付けられる"
                    : "行番号の左を押すと、その行に印が付く（もう一度押すと外れる）"));
                return;
            }
            foreach (var line in lines) _lineMarkList.Children.Add(CreateLineMarkRow(line));
        }

        private Border CreateLineMarkRow(int number)
        {
            var label = new TextBlock();
            label.Text = number.ToString();
            label.Foreground = Theme.LineNumber;
            label.FontSize = 12;
            label.Width = 40;
            label.TextAlignment = TextAlignment.Right;
            label.Margin = new Thickness(0, 0, 10, 0);
            label.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(label, Dock.Left);

            var content = LineText(number).Trim();
            var text = new TextBlock();
            text.Text = content.Length > 0 ? content : "（空の行）";
            text.Foreground = content.Length > 0 ? Theme.Text : Theme.Muted;
            text.FontSize = 13;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.VerticalAlignment = VerticalAlignment.Center;

            var remove = CreateStepButton("", "この行の印を外す");
            remove.Margin = new Thickness(4, 0, 0, 0);
            remove.Height = 20;
            remove.Visibility = Visibility.Hidden;
            remove.Click += delegate
            {
                _marked.RemoveAll(anchor => anchor.IsDeleted || anchor.Line == number);
                LineMarksChanged();
            };
            DockPanel.SetDock(remove, Dock.Right);

            var row = new DockPanel();
            row.Children.Add(label);
            row.Children.Add(remove);
            row.Children.Add(text);

            var frame = new Border();
            frame.Padding = new Thickness(0, 1, 6, 1);
            frame.Background = Brushes.Transparent;
            frame.Cursor = Cursors.Hand;
            frame.Child = row;
            frame.ToolTip = content;
            frame.MouseEnter += delegate
            {
                remove.Visibility = Visibility.Visible;
                frame.Background = ResourceBrush("HoverFill");
            };
            frame.MouseLeave += delegate
            {
                remove.Visibility = Visibility.Hidden;
                frame.Background = Brushes.Transparent;
            };
            frame.MouseLeftButtonUp += (sender, e) =>
            {
                if (remove.IsMouseOver) return;
                GoToLine(number);
            };
            return frame;
        }

        /// <summary>押した所が印の欄なら、その行の印を付け外しして true（OnRevealMouseDown から。行番号の欄の動きより先に見る）。</summary>
        private bool HandleLineMarkClick(MouseButtonEventArgs e)
        {
            if (_lineMarkMargin == null || !_lineMarkMargin.IsVisible) return false;
            var point = e.GetPosition(_lineMarkMargin);
            if (point.X < 0 || point.X >= _lineMarkMargin.ActualWidth || point.Y < 0 || point.Y >= _lineMarkMargin.ActualHeight) return false;
            e.Handled = true;
            var line = _lineMarkMargin.LineAt(point.Y);
            if (line > 0) ToggleLineMark(line);
            return true;
        }

        /// <summary>行番号の左の、印の欄（幅 16）。印は Chrome のブックマークのような、下が切れ込んだ帯。</summary>
        private sealed class LineMarkMargin : AbstractMargin
        {
            private readonly MarkdownView _owner;
            private int _hover;
            private static readonly Brush MarkBrush = Freeze(Color.FromRgb(0x5D, 0x89, 0xEA));
            private static readonly Brush HoverBrush = Freeze(Color.FromArgb(0x70, 0x5D, 0x89, 0xEA));

            public LineMarkMargin(MarkdownView owner)
            {
                _owner = owner;
                Cursor = Cursors.Hand;
                ToolTip = "押すと、この行に印を付ける・外す（印を付けた行は、検索の欄の右に並ぶ）";
                ToolTipService.SetInitialShowDelay(this, 1200);
            }

            private static Brush Freeze(Color color)
            {
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                return new Size(16, 0);
            }

            protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
            {
                if (oldTextView != null)
                {
                    oldTextView.VisualLinesChanged -= Redraw;
                    oldTextView.ScrollOffsetChanged -= Redraw;
                }
                base.OnTextViewChanged(oldTextView, newTextView);
                if (newTextView != null)
                {
                    newTextView.VisualLinesChanged += Redraw;
                    newTextView.ScrollOffsetChanged += Redraw;
                }
                InvalidateVisual();
            }

            private void Redraw(object sender, EventArgs e)
            {
                InvalidateVisual();
            }

            /// <summary>欄の上の高さ y の行番号（無ければ 0）。</summary>
            public int LineAt(double y)
            {
                var view = TextView;
                if (view == null || !view.VisualLinesValid) return 0;
                var line = view.GetVisualLineFromVisualTop(y + view.VerticalOffset);
                return line != null ? line.FirstDocumentLine.LineNumber : 0;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                var line = LineAt(e.GetPosition(this).Y);
                if (line == _hover) return;
                _hover = line;
                InvalidateVisual();
            }

            protected override void OnMouseLeave(MouseEventArgs e)
            {
                base.OnMouseLeave(e);
                _hover = 0;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext drawingContext)
            {
                drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));   // 何も無い所も押せるように
                var view = TextView;
                if (view == null || !view.VisualLinesValid) return;
                foreach (var visual in view.VisualLines)
                {
                    var number = visual.FirstDocumentLine.LineNumber;
                    var marked = _owner.IsLineMarked(number);
                    if (!marked && number != _hover) continue;
                    var first = visual.TextLines.Count > 0 ? visual.TextLines[0].Height : visual.Height;
                    var top = visual.VisualTop - view.VerticalOffset + Math.Max(0, (first - 12) / 2);
                    var geometry = new StreamGeometry();
                    using (var context = geometry.Open())
                    {
                        // 幅 8・高さ 12 の帯で、下の真ん中が 3 だけ切れ込む
                        var left = 4.0;
                        context.BeginFigure(new Point(left, top), true, true);
                        context.LineTo(new Point(left + 8, top), true, false);
                        context.LineTo(new Point(left + 8, top + 12), true, false);
                        context.LineTo(new Point(left + 4, top + 9), true, false);
                        context.LineTo(new Point(left, top + 12), true, false);
                    }
                    geometry.Freeze();
                    drawingContext.DrawGeometry(marked ? MarkBrush : HoverBrush, null, geometry);
                }
            }
        }
    }
}
