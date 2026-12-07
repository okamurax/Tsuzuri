using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.TextFormatting;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using Tsuzuri.Markdown;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 生ソースで見せている行（キーボードで触っている行・左の隙間を押した行・選択のかかった行）以外で、Markdown の記号を画面から消す（SPEC 8章）。
    /// あわせて、見出しの深さに応じて行頭を字下げして見せる（SPEC 8.4）。
    ///
    /// 消すのもずらすのも描画層だけで、文書そのものには一切触れない。
    /// ここがどう間違ってもファイルの中身は壊れない。
    ///
    /// 字下げを別の生成器にしない理由: AvalonEdit は文字数0の要素を作ったあと、
    /// 同じ位置から始まる要素を探さない。字下げを先に置くと、行頭の ## や - を
    /// 消す要素が作られなくなる。そこで、行頭の記号と字下げを1つの要素にまとめる。
    /// </summary>
    public sealed class MarkerHideGenerator : VisualLineElementGenerator
    {
        private readonly MarkdownView _owner;

        /// <summary>この行の字下げをもう作ったか（同じ行で2度作らないための保険。AvalonEdit は文字数0の要素のあと、次の位置から尋ねる）。</summary>
        private bool _indentDone;

        public MarkerHideGenerator(MarkdownView owner)
        {
            _owner = owner;
        }

        public override void StartGeneration(ITextRunConstructionContext context)
        {
            base.StartGeneration(context);
            _indentDone = false;
        }

        /// <summary>見出しの深さぶんの字下げの幅。</summary>
        private double IndentOf(DocumentLine line)
        {
            var info = _owner.GetLineInfo(line.LineNumber);
            return info == null || info.Depth <= 0 ? 0.0 : info.Depth * Theme.IndentStep;
        }

        /// <summary>
        /// この行から始まる表を、表の部品にして描くか（SPEC 8章）。表の1行目で、カーソルが表の外にあるときだけ。
        /// 描くなら、表の最後の行を返す。
        /// </summary>
        private bool RendersTable(DocumentLine line, out int last)
        {
            int first;
            last = -1;

            if (!_owner.TryGetTableRange(line.LineNumber, out first, out last)) return false;

            // 描く前に2行目以降を畳んである表だけ（MarkdownView.UpdateTableFolds）。畳んでいない行を飛ばすと AvalonEdit が止める。
            return first == line.LineNumber && _owner.IsTableFolded(first, last);
        }

        public override int GetFirstInterestedOffset(int startOffset)
        {
            var line = CurrentContext.VisualLine.FirstDocumentLine;

            // 表は、字下げより先に、行頭で表の範囲をまとめて受け持つ。
            int tableLast;
            if (!_indentDone && startOffset <= line.Offset && RendersTable(line, out tableLast)) return line.Offset;

            if (!_indentDone && startOffset <= line.Offset && NeedsIndent(line)) return line.Offset;

            var ranges = _owner.GetHiddenRanges(line.LineNumber);

            if (ranges != null)
            {
                for (var i = 0; i < ranges.Count; i++)
                {
                    if (!Fits(ranges[i], line.Length)) continue;

                    var offset = line.Offset + ranges[i].Start + Skip(ranges[i], line);
                    if (offset >= startOffset) return offset;
                }
            }

            // 画像は行末に置く。消す範囲は行末より手前から始まるので、ぶつからない。
            if (line.EndOffset >= startOffset && _owner.GetLineImages(line.LineNumber) != null)
                return line.EndOffset;

            return -1;
        }

        public override VisualLineElement ConstructElement(int offset)
        {
            var line = CurrentContext.VisualLine.FirstDocumentLine;

            int tableLast;
            if (!_indentDone && offset == line.Offset && RendersTable(line, out tableLast))
            {
                var table = CreateTable(line, tableLast);
                if (table != null)
                {
                    _indentDone = true;
                    return table;
                }
            }

            if (!_indentDone && offset == line.Offset && NeedsIndent(line))
            {
                _indentDone = true;
                return CreateIndent(line, IndentOf(line));
            }

            if (offset == line.EndOffset)
            {
                var images = _owner.GetLineImages(line.LineNumber);
                return images != null ? CreateImages(images) : null;
            }

            var ranges = _owner.GetHiddenRanges(line.LineNumber);
            if (ranges == null) return null;

            for (var i = 0; i < ranges.Count; i++)
            {
                var skip = Skip(ranges[i], line);
                if (line.Offset + ranges[i].Start + skip != offset) continue;

                var range = ranges[i];
                if (!Fits(range, line.Length)) return null;

                // 画像の題は、薄い字で描く。
                if (range.Caption && range.Replacement.Length > 0) return new CaptionElement(range.Replacement, range.Length - skip);

                // 置き換える文字があるものは描く（- を • にするなど）。
                return range.Replacement.Length > 0
                    ? (VisualLineElement)new FormattedTextElement(range.Replacement, range.Length)
                    : new HiddenElement(range.Length);
            }

            return null;
        }

        /// <summary>
        /// 行の画像を、リンクの下に縦に並べる。文書上は長さゼロで、本文には触れない。
        ///
        /// 大きさは画素数を画面の拡大率で割ったもの。スクリーンショットが撮ったときと
        /// 同じ大きさに見える。本文の幅を超えるものだけ縦横比を保って縮め、広げはしない。
        ///
        /// 枠は本文の幅いっぱいに取る。そうするとリンクの横には収まらず、
        /// 折り返しで必ず次の段に送られる。
        ///
        /// 画像は文字のベースラインに乗るので、そのままだと下に文字の下がりぶんの
        /// 隙間が残る。ベースラインを下がりぶん上げて、段の下端まで画像を届かせる。
        /// </summary>
        private VisualLineElement CreateImages(IList<LineImage> images)
        {
            var textView = CurrentContext.TextView;
            var dpi = VisualTreeHelper.GetDpi(textView);

            // 幅ちょうどにすると折り返しの計算で行末からはみ出すことがあるので、少し残す。
            // 画像の段も字下げの位置から始まるので、その分も引く。
            // 箇条書きなら印（•）のぶんも引く（2026-11-02。画像の段は印の後ろから始まる）。
            var room = StableWidth(textView) - 8 - LeadWidth(CurrentContext.VisualLine.FirstDocumentLine);

            var panel = new StackPanel();
            panel.Orientation = Orientation.Vertical;

            var widest = 0.0;
            var total = 0.0;
            foreach (var entry in images)
            {
                var bitmap = entry.Image;
                var width = bitmap.PixelWidth / dpi.DpiScaleX;
                var height = bitmap.PixelHeight / dpi.DpiScaleY;

                if (room > 0 && width > room)
                {
                    height = height * room / width;
                    width = room;
                }

                var image = new Image();
                image.Source = bitmap;
                image.Stretch = Stretch.Fill;
                image.Width = Math.Max(1, width);
                image.Height = Math.Max(1, height);
                image.HorizontalAlignment = HorizontalAlignment.Left;
                image.Margin = new Thickness(0, 4, 0, 0);
                image.Tag = entry.Link;               // クリックでリンク先を開くため
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

                panel.Children.Add(image);
                widest = Math.Max(widest, width);
                total += image.Height + image.Margin.Top;
            }

            panel.Width = room > 0 ? room : widest;

            var properties = CurrentContext.GlobalTextRunProperties;
            var family = properties.Typeface.FontFamily;
            var descent = (family.LineSpacing - family.Baseline) * properties.FontRenderingEmSize;
            TextBlock.SetBaselineOffset(panel, Math.Max(0, total - descent));

            return new ImageElement(panel);
        }

        /// <summary>
        /// 表の行（first から last まで）を、1つの表の部品にする。文書上は表の行の範囲をまるごと受け持つ。
        /// 字下げは部品の左の余白で付ける。読めなければ null（生のまま見せる）。
        /// </summary>
        private VisualLineElement CreateTable(DocumentLine first, int lastNumber)
        {
            var document = CurrentContext.Document;
            var last = document.GetLineByNumber(lastNumber);
            var length = last.EndOffset - first.Offset;
            var source = document.GetText(first.Offset, length);

            var indent = IndentOf(first);
            var room = StableWidth(CurrentContext.TextView) - 8 - indent;
            var firstNumber = first.LineNumber;

            // 同じ表（元の文字・行・使える幅・字下げ）を前に組んでいれば、その部品を使い回す（2026-11-23）。
            // 前は表が画面に入るたびに、セルごとの部品を作って測り直していて、表のある文書でスクロールが突っかかった。
            // AvalonEdit は、同じ部品を別の行で使い回すのを受け付ける（TextView.AddInlineObject が、前の行から外して付け替える）。
            // ほかの所に付いている部品（ありえないが念のため）は使わず組み直す。
            var key = firstNumber + "|" + Math.Round(room) + "|" + indent + "|" + source;
            FrameworkElement table;
            var parent = CachedTable(key, out table);
            if (table == null || (parent != null && !ReferenceEquals(parent, CurrentContext.TextView)) || LogicalTreeHelper.GetParent(table) != null)
            {
                table = TableElement.Build(source, room, row => _owner.EditTable(firstNumber));
                if (table == null) return null;
                table.Margin = new Thickness(indent, table.Margin.Top, 0, table.Margin.Bottom);
                if (_tables.Count >= TablesLimit) _tables.Clear();
                _tables[key] = table;
            }
            return TableElement.CreateElement(table, length, CurrentContext);
        }

        private DependencyObject CachedTable(string key, out FrameworkElement table)
        {
            return _tables.TryGetValue(key, out table) ? VisualTreeHelper.GetParent(table) : null;
        }

        /// <summary>組んだ表の部品（CreateTable）。打つたびに元の文字が変わるので、溜まりすぎたら捨てる。</summary>
        private readonly Dictionary<string, FrameworkElement> _tables = new Dictionary<string, FrameworkElement>();

        private const int TablesLimit = 64;

        /// <summary>
        /// 行頭の字下げ。行頭に消す記号（## や -）があれば、それも同じ要素で受け持つ。
        /// </summary>
        private VisualLineElement CreateIndent(DocumentLine line, double indent)
        {
            var ranges = _owner.GetHiddenRanges(line.LineNumber);

            if (ranges != null)
            {
                foreach (var range in ranges)
                {
                    if (range.Start != 0 || !Fits(range, line.Length)) continue;

                    // 画像の題は字下げに含めず、題の要素で描く（2026-11-02）。字下げの要素は空白として扱われるので、
                    // 題まで含めると、題の後で折り返す画像の段が字下げの位置に揃わず、左端から出ていた。
                    // 字下げは題の1文字目（! の文字）だけを受け持ち、残りを題の要素にする（Skip）。
                    // 字下げを長さ0にすると、AvalonEdit は同じ位置を生成器に尋ね直さず、題が描かれない。
                    if (range.Caption) return new IndentElement(indent, Skip(range, line), null);

                    var text = range.Replacement.Length > 0 ? range.Replacement : null;
                    return new IndentElement(indent, range.Length, text);
                }
            }

            return new IndentElement(indent, 0, null);
        }

        /// <summary>
        /// 行頭に字下げの要素を置くか。見出しの深さの字下げがあるか、行頭の記号を置き換える文字（箇条書きの •）があるとき（2026-11-02）。
        /// 見出しより前の箇条書きにも置く。字下げの要素は空白として扱われるので、折り返した2段目（画像の段も）が印の後ろに揃う。
        /// </summary>
        private bool NeedsIndent(DocumentLine line)
        {
            return IndentOf(line) > 0 || LeadingMarker(line) != null;
        }

        /// <summary>行頭の、置き換える文字のある記号（箇条書きの - を • にするなど）。無ければ null。</summary>
        private HiddenRange LeadingMarker(DocumentLine line)
        {
            var ranges = _owner.GetHiddenRanges(line.LineNumber);
            if (ranges == null) return null;

            foreach (var range in ranges)
            {
                if (range.Start == 0 && !range.Caption && range.Replacement.Length > 0 && Fits(range, line.Length)) return range;
            }

            return null;
        }

        /// <summary>
        /// 画像・表を合わせる本文の幅（2026-12-07。利用者の指摘: 画像が膨らんだり縮んだりを繰り返した。perf.log では1打ごとに行の組み立てが数百回）。
        /// 縦のスクロールバーは要るときだけ出るので、本文の幅（TextView の幅）に合わせると、画像を広げる → 高くなってスクロールバーが出る →
        /// 本文が狭まって画像を縮める → 低くなってスクロールバーが消える、を繰り返すことがあった。スクロールバーが出ていなくても、出たときの幅に合わせる。
        /// 組み版の途中では ScrollViewer がスクロールバーを出す・消すを試しながら測るので、そのときの表示の有無（ComputedVerticalScrollBarVisibility）ではなく、
        /// 前の組み版で確定した幅どうし（TextView の幅と、スクロールバーの実際の幅。隠れていれば 0）から求める（レビュー）。
        /// </summary>
        internal static double StableWidth(TextView textView)
        {
            var width = textView.ActualWidth;
            DependencyObject node = textView;
            while (node != null && !(node is ScrollViewer)) node = VisualTreeHelper.GetParent(node);
            var scroll = node as ScrollViewer;
            if (scroll == null || scroll.VerticalScrollBarVisibility != ScrollBarVisibility.Auto) return width;
            var bar = scroll.Template != null ? scroll.Template.FindName("PART_VerticalScrollBar", scroll) as System.Windows.Controls.Primitives.ScrollBar : null;
            if (bar == null) return width - SystemParameters.VerticalScrollBarWidth;
            var barWidth = !double.IsNaN(bar.Width) && bar.Width > 0 ? bar.Width : SystemParameters.VerticalScrollBarWidth;
            return width + bar.ActualWidth - barWidth;   // 出ていた（ActualWidth = 幅）ならそのまま、隠れていた（0）なら幅のぶん引く
        }

        /// <summary>行頭の字下げの要素の幅（見出しの深さの字下げと、箇条書きの印）。</summary>
        private double LeadWidth(DocumentLine line)
        {
            var width = IndentOf(line);
            var marker = LeadingMarker(line);
            if (marker == null) return width;

            var properties = CurrentContext.GlobalTextRunProperties;
            var text = new FormattedText(marker.Replacement, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, properties.Typeface,
                properties.FontRenderingEmSize, properties.ForegroundBrush, VisualTreeHelper.GetDpi(CurrentContext.TextView).PixelsPerDip);
            return width + text.WidthIncludingTrailingWhitespace;
        }

        /// <summary>
        /// 範囲の頭のうち、字下げの要素が受け持つ文字数（2026-11-02）。字下げした行の行頭にある画像の題だけ 1、ほかは 0。
        /// </summary>
        private int Skip(HiddenRange range, DocumentLine line)
        {
            return range.Caption && range.Start == 0 && range.Length > 1 && IndentOf(line) > 0 ? 1 : 0;
        }

        /// <summary>
        /// 行の中に収まっているか。行区切りを飲み込む要素を作ると
        /// AvalonEdit が例外を投げてアプリごと落ちるため、必ず確かめる。
        /// </summary>
        private static bool Fits(HiddenRange range, int lineLength)
        {
            return range.Start >= 0
                && range.Length > 0
                && range.Start + range.Length <= lineLength;
        }

        /// <summary>
        /// 画像の枠。文書上の長さはゼロ。
        ///
        /// カーソルの止まる位置を持たせない。持たせると、同じ文書位置に
        /// 「画像の前」と「画像の後」の2か所ができ、→ キーが空振りする。
        /// </summary>
        private sealed class ImageElement : InlineObjectElement
        {
            public ImageElement(UIElement element) : base(0, element)
            {
            }

            public override int GetNextCaretPosition(int visualColumn, LogicalDirection direction, CaretPositioningMode mode)
            {
                return -1;
            }
        }

        /// <summary>
        /// 付いている飾り（下線・取り消し線）を入れておく、AvalonEdit の中の欄。
        /// SetTextDecorations は今の飾りに足すだけで外せない（すでに下線があると null を渡して落ちた。2026-11-03）ので、ここを直接空にする。
        /// </summary>
        private static readonly FieldInfo DecorationsField =
            typeof(VisualLineElementTextRunProperties).GetField("textDecorations", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>飾り（下線・取り消し線）を外す。AvalonEdit が変わって欄が無ければ、飾りが残るだけ（落ちはしない）。</summary>
        private static void ClearDecorations(VisualLineElementTextRunProperties properties)
        {
            if (properties.TextDecorations == null || properties.TextDecorations.Count == 0) return;
            if (DecorationsField != null) DecorationsField.SetValue(properties, null);
        }

        /// <summary>
        /// 行頭の字下げ。見出しの深さぶんの幅を空け、行頭の記号を置き換える文字
        /// （- を • にするなど）があれば、その後ろに描く。
        /// </summary>
        private sealed class IndentElement : VisualLineElement
        {
            private readonly double _indent;
            private readonly string _text;

            public IndentElement(double indent, int documentLength, string text) : base(1, documentLength)
            {
                _indent = indent;
                _text = text;
            }

            public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
            {
                // 字下げは消した記号（![ や [ など）も受け持つので、色付けの処理がリンクの下線を付けてくることがある。
                // そのまま渡すと字下げの幅いっぱいに下線が引かれる（2026-11-03）ので、外したものを渡す。
                var properties = TextRunProperties;
                if (properties.TextDecorations != null && properties.TextDecorations.Count > 0)
                {
                    properties = properties.Clone();
                    ClearDecorations(properties);
                }

                return new IndentRun(_indent, _text, properties, context.TextView);
            }

            /// <summary>
            /// 空白として扱わせる。折り返した2行目以降が1行目と同じ位置から始まる
            /// （InheritWordWrapIndentation は行頭の空白の幅に揃える）。
            /// </summary>
            public override bool IsWhitespace(int visualColumn)
            {
                return true;
            }

            /// <summary>
            /// 文字数0の字下げにはカーソルを止めない。止めると同じ文書位置に
            /// 「字下げの前」と「後」の2か所ができ、→ キーが空振りする。
            /// </summary>
            public override int GetNextCaretPosition(int visualColumn, LogicalDirection direction, CaretPositioningMode mode)
            {
                return DocumentLength == 0 ? -1 : base.GetNextCaretPosition(visualColumn, direction, mode);
            }
        }

        /// <summary>字下げの描画。幅を空け、置き換える文字があればその後ろに描く。</summary>
        private sealed class IndentRun : TextEmbeddedObject
        {
            private readonly double _indent;
            private readonly TextRunProperties _properties;

            /// <summary>描く文字。無ければ null。</summary>
            private readonly FormattedText _text;

            /// <summary>行の高さとベースラインを決めるための物差し。</summary>
            private readonly FormattedText _measure;

            public IndentRun(double indent, string text, TextRunProperties properties, TextView view)
            {
                _indent = indent;
                _properties = properties;

                var pixelsPerDip = VisualTreeHelper.GetDpi(view).PixelsPerDip;

                _text = string.IsNullOrEmpty(text) ? null : Format(text, properties, pixelsPerDip);
                _measure = _text ?? Format(" ", properties, pixelsPerDip);
            }

            private static FormattedText Format(string text, TextRunProperties properties, double pixelsPerDip)
            {
                return new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    properties.Typeface, properties.FontRenderingEmSize, properties.ForegroundBrush, pixelsPerDip);
            }

            private double Width
            {
                get { return _indent + (_text == null ? 0.0 : _text.WidthIncludingTrailingWhitespace); }
            }

            // 字下げと、その後ろの本文の間では折り返さない。
            public override LineBreakCondition BreakBefore
            {
                get { return LineBreakCondition.BreakRestrained; }
            }

            public override LineBreakCondition BreakAfter
            {
                get { return LineBreakCondition.BreakRestrained; }
            }

            public override bool HasFixedSize
            {
                get { return true; }
            }

            public override CharacterBufferReference CharacterBufferReference
            {
                get { return new CharacterBufferReference(); }
            }

            public override int Length
            {
                get { return 1; }
            }

            public override TextRunProperties Properties
            {
                get { return _properties; }
            }

            public override TextEmbeddedObjectMetrics Format(double remainingParagraphWidth)
            {
                return new TextEmbeddedObjectMetrics(Width, _measure.Height, _measure.Baseline);
            }

            public override Rect ComputeBoundingBox(bool rightToLeft, bool sideways)
            {
                return new Rect(0, 0, Width, _measure.Height);
            }

            /// <summary>origin はベースラインの位置で渡される。</summary>
            public override void Draw(DrawingContext drawingContext, Point origin, bool rightToLeft, bool sideways)
            {
                if (_text == null) return;

                drawingContext.DrawText(_text, new Point(origin.X + _indent, origin.Y - _text.Baseline));
            }
        }

        /// <summary>
        /// 画像の題（2026-10-27）。リンクの文字列の代わりに名前を描く。本文と同じ大きさ（クリックして生の文字が出ても段の高さが変わらない）で、
        /// 色は薄く、下線は付けない（押せるリンクには見せない）。色付けの処理がリンクの色を付けていても、描くときに上書きする。
        /// </summary>
        private sealed class CaptionElement : FormattedTextElement
        {
            public CaptionElement(string text, int documentLength) : base(text, documentLength)
            {
            }

            public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
            {
                TextRunProperties.SetForegroundBrush(Theme.ImageCaption);
                ClearDecorations(TextRunProperties);
                return base.CreateTextRun(startVisualColumn, context);
            }
        }

        /// <summary>
        /// 文書上は documentLength 文字ぶん場所を取るが、何も描かない要素。
        ///
        /// AvalonEdit の要素は表示幅を完全にゼロにできない（最低1カラム）ので、
        /// WPF の TextHidden を使って、1カラムぶんを「描かない run」で埋める。
        /// </summary>
        private sealed class HiddenElement : VisualLineElement
        {
            public HiddenElement(int documentLength) : base(1, documentLength)
            {
            }

            public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
            {
                return new TextHidden(1);
            }
        }
    }
}
