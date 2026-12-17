using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Tsuzuri.Markdown;

namespace Tsuzuri.Views
{
    public sealed class LinkActivatedEventArgs : EventArgs
    {
        public readonly string Label;
        public readonly string Target;
        public readonly bool IsImage;

        public LinkActivatedEventArgs(LinkSpan link)
        {
            Label = link.Label;
            Target = link.Target;
            IsImage = link.IsImage;
        }
    }

    /// <summary>画面から消す行内の範囲。Replacement が空でなければ、その文字に置き換える。</summary>
    public sealed class HiddenRange
    {
        public readonly int Start;
        public readonly int Length;
        public readonly string Replacement;

        /// <summary>
        /// 画像の題（2026-10-27）。Replacement を、本文と同じ大きさの薄い字で描く（MarkerHideGenerator）。
        /// 画像を出している行で、リンクの文字列の代わりに名前を出す。
        /// </summary>
        public readonly bool Caption;

        public HiddenRange(int start, int length, string replacement, bool caption = false)
        {
            Start = start;
            Length = length;
            Replacement = replacement;
            Caption = caption;
        }
    }

    /// <summary>行の下に出す画像と、それを指すリンク。</summary>
    public sealed class LineImage
    {
        public readonly LinkSpan Link;
        public readonly BitmapSource Image;

        public LineImage(LinkSpan link, BitmapSource image)
        {
            Link = link;
            Image = image;
        }
    }

    public sealed class OutlineSnapshot
    {
        public readonly List<OutlineHeading> Entries;

        /// <summary>キャレットがいる見出しの Entries 内での位置。無ければ -1。</summary>
        public readonly int CurrentIndex;

        public OutlineSnapshot(List<OutlineHeading> entries, int currentIndex)
        {
            Entries = entries;
            CurrentIndex = currentIndex;
        }
    }

    /// <summary>
    /// Markdown の編集面（SPEC 8章）。
    ///
    /// 文書は AvalonEdit がプレーンテキストとして持ち、装飾は MarkdownColorizer が
    /// 表示のときだけ載せる。文書モデルを二重に持たないので、描画がどう間違っても
    /// ファイルの内容は壊れない。RichTextBox / FlowDocument を使わない理由がこれ。
    /// </summary>
    public partial class MarkdownView : TextEditor
    {
        private DocumentModel _model;
        private bool _modelValid;
        private PageDocument _owner;
        private string _pageId = PageDocument.RootId;

        private List<OutlineHeading> _outline;

        // 生のソースを見せている行。無ければ -1。
        private int _liveLine = -1;

        // キーボードで触っている間は、生のソースを見せる行がキャレットについて回る。
        // マウスでクリックしただけでは記号を出さない（左の隙間をクリックしたときだけ出す）。
        private bool _followCaret;
        private int _hiddenLine = -1;
        private int _imageLine = -1;
        private List<LineImage> _lineImages;
        private List<HiddenRange> _hiddenRanges;
        private readonly Border _frame;
        /// <summary>エディタの上の検索欄・検索結果の欄・パンくず（HideChrome で外す）と、それを入れた枠の中の並び。</summary>
        private readonly UIElement[] _chrome;
        private readonly DockPanel _body;

        // 読み込んだ画像。描き直しのたびにファイルを読まないよう、更新時刻と組で覚える。
        private readonly Dictionary<string, CachedImage> _images =
            new Dictionary<string, CachedImage>(StringComparer.OrdinalIgnoreCase);

        // 文書の場所とリンク先（本文に書いた文字）ごとの、ファイルを確かめた結果（2026-11-03）。
        // スクロールで画像の行が画面に入るたびに、ファイルがあるか・更新時刻を確かめていた。\\Mac\ の上では1回ごとに時間がかかり、スクロールがカクついた。
        // 2026-11-23 から、確かめるのは初めて出すときだけ（前は 5 秒たつと、画面に入るたびに確かめ直していた。利用者の考え）。
        // 確かめ直すのは、窓が前に出たとき・Claude が書き換えたあと（RecheckImages。裏のスレッドで確かめ、変わった物があれば描き直す）と、
        // 図エディタ・AI の図で描き直したとき（RefreshImages）。
        private readonly Dictionary<string, CheckedImage> _imageChecks =
            new Dictionary<string, CheckedImage>(StringComparer.Ordinal);

        /// <summary>
        /// 画像を本文に出すときの、横の画素数の上限。これより大きい画像は縮めて覚える（2026-11-03）。
        /// 写真をそのままの大きさで覚えると、描くたびに高画質で縮め直すので重く、スクロールがカクついた。
        /// 本文の幅（拡大率 2 の画面でも 1200 前後）より大きければ、どのみち縮めて出すので、見た目は変わらない。
        /// </summary>
        private const int MaxImagePixelWidth = 2400;

        private readonly TextBox _searchBox;
        private readonly TextBlock _searchCount;
        private readonly DispatcherTimer _searchDelay = new DispatcherTimer();

        // 検索結果の一覧（SPEC 12章）。当たった行だけを並べる。
        private readonly Border _resultArea;
        private readonly StackPanel _resultList;
        private readonly TextBox _replaceBox;
        private string _lastReplaceKey;
        /// <summary>
        /// 置き換えてから本文が変わっていない（OnDocumentChanged で下ろす）。前は AvalonEdit の版（Document.Version）を覚えていたが、
        /// 版はそのあとの変更を全部つないで持つので、次に置き換えるまで、ほかのページの中身や打った文字がメモリに残り続けた（レビューの指摘）。
        /// </summary>
        private bool _replaceJustDone;
        private readonly Button _searchClear;
        private readonly Button _favoriteButton;
        private readonly StackPanel _favoriteList;

        // パンくず（2026-11-04。SPEC 12章の下）。本文の上に、カーソルのある見出しの道筋を出す。
        private readonly StackPanel _breadcrumb = new StackPanel();
        private readonly DispatcherTimer _breadcrumbDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private string _breadcrumbKey;
        private Border _selectedResult;

        // 当たりの位置。移動ボタンで飛ぶために、行ではなく文書内の位置で持つ。
        private readonly List<int> _matchOffsets = new List<int>();
        private readonly List<int> _matchLengths = new List<int>();

        /// <summary>同じファイルのほかのページの当たり（2026-11-24。SPEC 12章）。一覧に出すだけで、↑↓・置換・本文の地色には使わない。</summary>
        private readonly List<OtherPageHits> _otherHits = new List<OtherPageHits>();

        /// <summary>ほかのページの照合の覚え（ページ → 照合した中身と検索語と結果）。中身も検索語も同じなら照合し直さない（このページで打つたびに全ページを探し直さないように）。</summary>
        private readonly Dictionary<string, OtherPageCache> _otherCache = new Dictionary<string, OtherPageCache>(StringComparer.Ordinal);

        /// <summary>一覧を作った検索語（ほかのページの行を押したとき、開いた先へ渡す。押す前に打ち換えていても、一覧と同じ語を渡す）。</summary>
        private string _appliedPattern = string.Empty;

        private Regex _search;

        private int _savedCaret = -1;
        private double _savedScroll;

        public event EventHandler<LinkActivatedEventArgs> LinkActivated;

        /// <summary>
        /// 打った内容の行き先が無い（このページがファイルから消えていた）。ここで読み取り専用になる。
        /// 受け手は画面の内容を別名で残し、知らせる。黙って捨てると、打った分が消える。
        /// </summary>
        public event EventHandler PageLost;

        /// <summary>
        /// 出していないタブの写しのページか（2026-12-17。同じ文書のタブ。MainWindow.DocTabs.cs）。同じページを、出しているタブのページが別に持つので、
        /// こちらは読み取り専用で、打った中身を文書へ渡さない（IsReadOnly の間は OnTextChanged が文書に書かない）。中身は、出すたびに文書から入れ直す（ReloadFromOwner）。
        /// </summary>
        public bool IsMirror { get; private set; }

        /// <summary>ページがファイルから消えて読み取り専用になっているか（出していないタブの写しの読み取り専用とは別）。</summary>
        public bool IsLost
        {
            get { return IsReadOnly && !IsMirror; }
        }

        /// <summary>
        /// 写しのページにする（タブをしまう）・編集できるページに戻す（タブを出す）。写しにする前に、打った中身を文書へ渡しておく（文書がこのページから取り出す形のまま、読み取り専用にしない）。
        /// 戻すときは、文書の今の中身を入れ直してから打てるようにする（ページがファイルから消えていれば、読み取り専用のまま）。
        /// </summary>
        public void SetMirror(bool mirror)
        {
            if (IsMirror == mirror) return;
            if (mirror)
            {
                FlushPending();
                IsMirror = true;
                IsReadOnly = true;
                return;
            }
            if (_owner == null || !_owner.Contains(_pageId))
            {
                IsMirror = false;
                return;
            }
            // 入れ直すのは、まだ写しの間に（入れ直しは自分の古い行の印を付け直して覚えようとする。写しなら覚えないので、ほかのタブが覚えた今の印を古い印で上書きしない。2026-12-17 のレビュー）
            if (_owner.TextOf(_pageId) != Text) ReloadFromOwner();
            IsMirror = false;
            IsReadOnly = false;
            ReloadLineMarks();   // 行の印は、しまっている間にほかのタブのページが覚えたものに合わせる
        }

        /// <summary>
        /// 検索欄の「画像」「リンク」を押した。画像の行の見せ方を切り替える（SPEC 9章）。
        /// アプリ全体で1つの状態なので、受け手が全部のページに配り、覚える。
        /// </summary>
        public event EventHandler ImageDisplayToggleRequested;

        /// <summary>
        /// 行番号の右クリックの「リンクをコピー」を押した（2026-11-02。SPEC 5.5）。値は押した行の行番号。
        /// 受け手がその行の見出し（無ければページ）へのリンクをクリップボードに入れる。
        /// </summary>
        public event EventHandler<int> LinkCopyRequested;

        /// <summary>
        /// 行番号を右ボタンでダブルクリックした（2026-11-03。SPEC 7章）。値は押した行の行番号。
        /// 受け手がその行の見出し（本文の行なら、その行が属する見出し）のブックマークを付け外しする。
        /// </summary>
        public event EventHandler<int> BookmarkToggleRequested;

        /// <summary>
        /// 検索語のお気に入り（2026-11-04。SPEC 12章）。ファイルごとの一覧を MainWindow が渡す（state.json の分）。
        /// ファイルが無い（状態を持たない）ときは null を返し、お気に入りは使えない。変えたら SearchFavoritesEdited で知らせ、受け手が書く。
        /// </summary>
        public Func<List<string>> SearchFavoritesSource;

        public event EventHandler SearchFavoritesEdited;

        // 画像の行を、リンクの文字だけで見せるか（2026-10-15）。false なら画像だけ（リンクの文字列は隠す）。
        private bool _linkTextOnly;
        private readonly Button _imageDisplayButton;


        /// <summary>
        /// 上端の段の右端に置く切り替えのボタン（「画像」）の幅。
        /// </summary>
        public const double SwitchButtonWidth = 72;

        /// <summary>上端の段の切り替えのボタン。</summary>
        public static Button CreateSwitchButton(string text, string tip)
        {
            var button = new Button();
            button.Content = text;
            button.ToolTip = tip;
            button.FontSize = 12;
            button.Width = SwitchButtonWidth;
            button.Height = 26;
            button.Padding = new Thickness(0);
            button.VerticalAlignment = VerticalAlignment.Center;

            var style = Application.Current != null ? Application.Current.Resources["ToolButton"] as Style : null;
            if (style != null) button.Style = style;

            return button;
        }

        /// <summary>切り替えのボタンの脇の、縦の区切り線。</summary>
        public static Border CreateSwitchGap(Thickness margin)
        {
            var gap = new Border();
            gap.Width = 1;
            gap.Height = 16;
            gap.VerticalAlignment = VerticalAlignment.Center;
            gap.Margin = margin;
            gap.Background = Theme.Divider;
            return gap;
        }

        public MarkdownView()
        {
            WordWrap = true;
            ShowLineNumbers = true;
            LineNumbersForeground = Theme.LineNumber;
            SetUpLeftMargins();
            SetUpLineMarks();   // 行番号の左の、行の印の欄（MarkdownView.LineMarks.cs）

            // 選択とカーソルも暗い背景に合わせる。既定のままだと眩しい。
            TextArea.SelectionBrush = Theme.Selection;
            TextArea.SelectionBorder = null;
            TextArea.SelectionForeground = null;
            TextArea.Caret.CaretBrush = Theme.Text;
            BorderThickness = new Thickness(0);
            Background = Theme.Background;
            Foreground = Theme.Text;
            FontFamily = Theme.BodyFont;
            FontSize = Theme.BodySize;
            // 行番号の桁ぶん本文が右にずれるので、左の余白は詰めておく。
            Padding = new Thickness(16, 30, 40, 32);

            // 本文は Ideal で描く。ウィンドウ全体は Display（小さな UI 文字が
            // にじまない）だが、見出しのように大きさの違う字が混ざる本文では
            // Display が字形と字間を崩すため、ここだけ切り替える。
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

            Options.EnableHyperlinks = false;        // Ctrl+クリックを要求する標準のリンクは使わない
            Options.EnableEmailHyperlinks = false;
            Options.AllowScrollBelowDocument = true;
            Options.CutCopyWholeLine = false;
            Options.ConvertTabsToSpaces = false;

            // 折り返した2行目以降を、1行目の字下げ（見出しの深さ）に揃える（SPEC 8.4）。
            Options.InheritWordWrapIndentation = true;

            // 記号を消すのは装飾より前。消えた範囲に色を塗っても意味がないため。
            TextArea.TextView.ElementGenerators.Add(new MarkerHideGenerator(this));

            // 見出しの深さを示す縦線。字下げの中に描く。
            TextArea.TextView.BackgroundRenderers.Add(new IndentGuideRenderer(this));

            // 画像は本文の幅に合わせて縮める。幅は組み版のあとで確定するので、
            // 変わったら組み直す。
            // スクロールバーが出た・消えただけなら、画像・表の幅（MarkerHideGenerator.StableWidth）は変わらないので組み直さない（2026-12-07 の安定性のレビュー）
            var laidWidth = double.NaN;
            TextArea.TextView.SizeChanged += (sender, e) =>
            {
                if (!e.WidthChanged) return;
                var stable = MarkerHideGenerator.StableWidth(TextArea.TextView);
                if (!double.IsNaN(laidWidth) && Math.Abs(stable - laidWidth) < 0.5) return;
                laidWidth = stable;
                TextArea.TextView.Redraw(DispatcherPriority.Normal);
            };

            TextArea.TextView.BackgroundRenderers.Add(new RuleRenderer(this));
            TextArea.TextView.BackgroundRenderers.Add(new HeadingRuleRenderer(this));   // 見出し1・2の下の線（2026-11-03）
            TextArea.TextView.BackgroundRenderers.Add(new CodeBlockRenderer(this));   // コードブロックの地（2026-10-29）
            TextArea.TextView.LineTransformers.Add(new MarkdownColorizer(this));
            TextArea.TextView.LineTransformers.Add(new SearchColorizer(this));   // 後から上に塗る

            // コードブロックの「コピー」ボタン（2026-10-29）。文字とカーソルより上の層に重ねる。
            TextArea.TextView.InsertLayer(new CodeCopyLayer(this, TextArea.TextView), KnownLayer.Caret, LayerInsertionPosition.Above);

            // --- 検索欄（SPEC 12章）。ヘッダの下に常設する ---
            _searchBox = new TextBox();
            _searchBox.BorderThickness = new Thickness(0);
            _searchBox.Background = Brushes.Transparent;
            _searchBox.Foreground = Theme.Text;
            _searchBox.CaretBrush = Theme.Text;
            _searchBox.SelectionBrush = Theme.Selection;
            _searchBox.FontSize = 13;
            _searchBox.Padding = new Thickness(0);
            _searchBox.VerticalContentAlignment = VerticalAlignment.Center;
            _searchBox.ToolTip = "正規表現で検索（大文字小文字は区別しない）";
            _searchBox.TextChanged += OnSearchTextChanged;
            _searchBox.PreviewKeyDown += OnSearchKeyDown;

            _searchCount = new TextBlock();
            _searchCount.FontSize = 12;
            _searchCount.Foreground = Theme.Muted;
            _searchCount.VerticalAlignment = VerticalAlignment.Center;
            _searchCount.Margin = new Thickness(8, 0, 6, 0);

            var searchLabel = new TextBlock();
            searchLabel.Text = "検索";
            searchLabel.FontSize = 12;
            searchLabel.Foreground = Theme.Muted;
            searchLabel.VerticalAlignment = VerticalAlignment.Center;
            searchLabel.Margin = new Thickness(4, 0, 10, 0);
            DockPanel.SetDock(searchLabel, Dock.Left);

            // 矢印は Windows のアイコン用フォント（上 E74A／下 E74B）。文字の ↑ ↓ は小さく描くと潰れて見えた（2026-10-16）。
            var previous = CreateStepButton("\uE74A", "前の該当箇所へ");
            previous.Click += delegate { MoveToMatch(-1, false); };

            var next = CreateStepButton("\uE74B", "次の該当箇所へ");
            next.Click += delegate { MoveToMatch(1, false); };

            // DockPanel は先に足したものが右端に付く。並びは 件数 ↑ ↓ にしたい。
            DockPanel.SetDock(next, Dock.Right);
            DockPanel.SetDock(previous, Dock.Right);
            DockPanel.SetDock(_searchCount, Dock.Right);

            // 検索語を消す × と、お気に入りに足す・外す ☆（2026-11-04）。検索欄のすぐ右に 検索欄 × ☆ 件数 ↑ ↓ と並べる。
            // × は検索語があるときだけ見せる（場所は空けておき、出し入れで検索欄の幅が変わらないようにする）。
            _searchClear = CreateStepButton("\uE711", "検索語を消す");
            _searchClear.Visibility = Visibility.Hidden;
            _searchClear.Click += delegate
            {
                _searchBox.Clear();
                _searchBox.Focus();
            };
            DockPanel.SetDock(_searchClear, Dock.Right);

            _favoriteButton = CreateStepButton("\uE734", "この検索語をお気に入りに足す");
            _favoriteButton.Click += delegate
            {
                var list = Favorites;
                var text = _searchBox.Text;
                if (list != null && text.Length > 0)
                {
                    if (!list.Remove(text)) list.Add(text);
                    FavoritesEdited();
                }
                _searchBox.Focus();
            };
            DockPanel.SetDock(_favoriteButton, Dock.Right);

            // 「ランチャー」「AI」はウィンドウ全体の機能なので、ツールバーの右端に移した（2026-10-31）。この段には、このページに効くものだけを置く。

            var imageGap = CreateSwitchGap(new Thickness(8, 0, 8, 0));
            DockPanel.SetDock(imageGap, Dock.Right);

            // 画像の行の見せ方の切り替え。段の右端に置く（SPEC 9章）。押すと、もう一方に替わる。
            _imageDisplayButton = CreateSwitchButton("画像", null);
            _imageDisplayButton.Click += delegate
            {
                var handler = ImageDisplayToggleRequested;
                if (handler != null) handler(this, EventArgs.Empty);
            };
            DockPanel.SetDock(_imageDisplayButton, Dock.Right);
            UpdateImageDisplayButton();

            // 段の左端は検索。前（2026-10-16〜11-22）は左端にページのタイトルを出していたが、画面のタブ・左の縦帯・本文の1行目と重なるのでやめた。

            var searchRow = new DockPanel();
            searchRow.Margin = new Thickness(8, 0, 8, 0);
            searchRow.Children.Add(_imageDisplayButton);   // DockPanel は先に足したものが右端に付く
            searchRow.Children.Add(imageGap);
            searchRow.Children.Add(searchLabel);
            searchRow.Children.Add(next);
            searchRow.Children.Add(previous);
            searchRow.Children.Add(_searchCount);
            searchRow.Children.Add(_favoriteButton);
            searchRow.Children.Add(_searchClear);
            searchRow.Children.Add(_searchBox);

            var searchArea = new Border();
            searchArea.Height = 32;
            searchArea.Background = Theme.Background;
            searchArea.BorderBrush = Theme.Divider;
            searchArea.BorderThickness = new Thickness(0, 0, 0, 1);
            searchArea.Child = searchRow;
            DockPanel.SetDock(searchArea, Dock.Top);

            // 検索結果の一覧とお気に入り（2026-11-04。前は当たりがあるときだけ一覧を 220px まで広げていた）。
            // 検索欄の下にいつも同じ高さで出し、左右半分に分ける。左は当たった行の一覧、右は検索語のお気に入り。
            // 本文の行は隠さない（SPEC 12章「本文は絞り込まない」）。
            _resultList = new StackPanel();

            var resultScroll = new ScrollViewer();
            resultScroll.Content = _resultList;
            resultScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            resultScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;

            // 一覧の一番下に置換の欄（2026-11-22。SPEC 12章）。入れた文字で当たりを全部置き換える。Enter でも置き換える。
            _replaceBox = new TextBox();
            _replaceBox.BorderThickness = new Thickness(0);
            _replaceBox.Background = Brushes.Transparent;
            _replaceBox.Foreground = Theme.Text;
            _replaceBox.CaretBrush = Theme.Text;
            _replaceBox.VerticalContentAlignment = VerticalAlignment.Center;
            _replaceBox.ToolTip = "当たりを全部この文字に置き換える（正規表現の括弧の中は $1・$2、当たり全体は $0、$ そのものは $$）";
            _replaceBox.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                if (e.IsRepeat) return;   // 押したままの Enter で何度も置き換えない
                ReplaceAll();
            };

            var replaceLabel = new TextBlock();
            replaceLabel.Text = "置換";
            replaceLabel.FontSize = 12;
            replaceLabel.Foreground = Theme.Muted;
            replaceLabel.VerticalAlignment = VerticalAlignment.Center;
            replaceLabel.Margin = new Thickness(12, 0, 10, 0);
            DockPanel.SetDock(replaceLabel, Dock.Left);

            var replaceButton = CreateSwitchButton("置換", "当たりを全部置き換える（Ctrl+Z の1回で戻る）");
            replaceButton.Margin = new Thickness(6, 0, 6, 0);
            replaceButton.Click += delegate { ReplaceAll(); };
            DockPanel.SetDock(replaceButton, Dock.Right);

            var replaceRow = new DockPanel();
            replaceRow.Height = ReplaceRowHeight;
            replaceRow.Children.Add(replaceLabel);
            replaceRow.Children.Add(replaceButton);
            replaceRow.Children.Add(_replaceBox);

            var replaceArea = new Border();
            replaceArea.BorderBrush = Theme.Divider;
            replaceArea.BorderThickness = new Thickness(0, 1, 0, 0);
            replaceArea.Child = replaceRow;
            DockPanel.SetDock(replaceArea, Dock.Bottom);

            var resultColumn = new DockPanel();
            resultColumn.Children.Add(replaceArea);
            resultColumn.Children.Add(resultScroll);

            _favoriteList = new StackPanel();

            var favoriteScroll = new ScrollViewer();
            favoriteScroll.Content = _favoriteList;
            favoriteScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            favoriteScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;

            // 3 つに分ける（2026-12-09。利用者の希望）: 左は当たった行の一覧、真ん中は検索語のお気に入り、右は行の印（MarkdownView.LineMarks.cs）
            var halves = new Grid();
            halves.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            halves.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            halves.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            halves.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            halves.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var halvesLine = new Border();
            halvesLine.Width = 1;
            halvesLine.Background = Theme.Divider;
            Grid.SetColumn(halvesLine, 1);
            Grid.SetColumn(favoriteScroll, 2);
            var marksLine = new Border();
            marksLine.Width = 1;
            marksLine.Background = Theme.Divider;
            Grid.SetColumn(marksLine, 3);
            var marksColumn = CreateLineMarkColumn();
            Grid.SetColumn(marksColumn, 4);

            halves.Children.Add(resultColumn);
            halves.Children.Add(halvesLine);
            halves.Children.Add(favoriteScroll);
            halves.Children.Add(marksLine);
            halves.Children.Add(marksColumn);

            _resultArea = new Border();
            _resultArea.Height = DefaultResultAreaHeight;
            _resultArea.Background = Theme.Background;
            _resultArea.Padding = new Thickness(0, 3, 0, 3);
            _resultArea.Child = halves;

            // 欄の下端（本文との境界）をつかんで上下に動かせる（2026-11-17。SPEC 12章）。高さは全部のページで共有し、app.json に覚える。
            // ダブルクリックで標準の高さ（132）に戻す。
            // 境界はアウトラインと本文の間の仕切りと同じ見た目（2026-11-20。前は 1px の線だけで細かった）: 4px の窓の地の色の帯に、真ん中に 1px の線。
            // つかむところはその帯と、その上の欄の 2px。
            _resultLine = new System.Windows.Shapes.Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Center, Fill = Theme.Divider, SnapsToDevicePixels = true };
            var resultGap = new Border
            {
                Height = ResultGapHeight,
                Background = (Application.Current != null ? Application.Current.TryFindResource("ChromeBackground") as Brush : null) ?? Theme.Divider,
                Child = _resultLine,
            };
            var resultGrip = CreateResultGrip();
            var resultWrap = new Grid();
            resultWrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            resultWrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            resultWrap.Children.Add(_resultArea);
            Grid.SetRow(resultGap, 1);
            resultWrap.Children.Add(resultGap);
            Grid.SetRowSpan(resultGrip, 2);
            resultWrap.Children.Add(resultGrip);
            DockPanel.SetDock(resultWrap, Dock.Top);

            // お気に入りはファイルごと。画面に出るたびに、そのファイルの分で並べ直す。
            _resultArea.Loaded += delegate
            {
                RebuildFavorites();
                LoadLineMarks();   // 行の印も、画面に出たときに覚えていたものを付け直す（1 度だけ）
            };
            RebuildResults();   // 検索語が無いときの案内を出しておく

            _searchDelay.Interval = TimeSpan.FromMilliseconds(150);
            _searchDelay.Tick += delegate
            {
                _searchDelay.Stop();
                ApplySearch();
            };

            // パンくず。カーソルが動く・本文が変わるたびに、少し待ってから出し直す。
            _breadcrumb.Orientation = Orientation.Horizontal;
            _breadcrumb.VerticalAlignment = VerticalAlignment.Center;

            var breadcrumbArea = new Border();
            breadcrumbArea.Height = 24;
            breadcrumbArea.Background = Theme.Background;
            breadcrumbArea.Padding = new Thickness(14, 0, 8, 0);
            breadcrumbArea.ClipToBounds = true;
            breadcrumbArea.Child = _breadcrumb;
            DockPanel.SetDock(breadcrumbArea, Dock.Top);

            _breadcrumbDelay.Tick += delegate
            {
                _breadcrumbDelay.Stop();
                UpdateBreadcrumb();
            };
            EventHandler breadcrumbLater = delegate
            {
                _breadcrumbDelay.Stop();
                _breadcrumbDelay.Start();
            };
            TextArea.Caret.PositionChanged += breadcrumbLater;
            TextChanged += breadcrumbLater;
            breadcrumbArea.IsVisibleChanged += delegate { if (breadcrumbArea.IsVisible) UpdateBreadcrumb(); };

            var body = new DockPanel();
            body.LastChildFill = true;
            body.Children.Add(searchArea);
            body.Children.Add(resultWrap);
            body.Children.Add(breadcrumbArea);
            body.Children.Add(this);
            _chrome = new UIElement[] { searchArea, resultWrap, breadcrumbArea };
            _body = body;

            // エディタ自身ではなくこの枠を画面に出し入れするので、
            // エディタの親は変わらない。検索欄も枠の中にあるので、
            // 画面を組み直しても入力内容が消えない。
            _frame = new Border();
            _frame.Child = body;

            Document.Changed += OnDocumentChanged;   // 打った場所を覚える（打った段落だけを解析し直すため。2026-11-04）
            TextChanged += OnTextChanged;

            // 打ってから画面に出るまでの時間を測る（2026-11-04。app.json の perfLog が true のときだけ）。
            if (PerfLog.Enabled)
            {
                TextArea.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((sender, e) =>
                {
                    if (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Enter) PerfLog.Input("[確定のEnter]", Document.LineCount);
                }), true);
                TextArea.AddHandler(UIElement.PreviewTextInputEvent, new TextCompositionEventHandler((sender, e) => PerfLog.Input(e.Text, Document.LineCount)), true);
                TextArea.TextView.VisualLinesChanged += delegate { PerfLog.Mark("行の組み立て"); };
            }

            // リンクは自前で判定する。座標からオフセットを求めて範囲に当てる。
            PreviewMouseLeftButtonDown += OnRevealMouseDown;           // リンクの判定より先に走らせる
            PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            PreviewMouseLeftButtonDown += OnParagraphDoubleClick;
            PreviewMouseRightButtonDown += OnGutterRightButtonDown;
            PreviewMouseRightButtonUp += OnGutterRightButtonUp;
            TextArea.TextView.PreviewMouseMove += OnTextViewMouseMove;
            TextArea.Caret.PositionChanged += OnCaretMoved;
            TextArea.Caret.PositionChanged += KeepCaretOutOfIndent;   // OnCaretMoved のあとに走らせる
            TextArea.PreviewKeyDown += OnIndentKeyDown;
            TextArea.SelectionChanged += OnSelectionChanged;

            TextArea.PreviewKeyDown += OnRevealKeyDown;
            TextArea.PreviewKeyDown += OnSiblingHeadingKeyDown;   // OnRevealKeyDown のあと（Enter で記号を出す処理を先に通す）
            TextArea.TextEntering += delegate { FollowCaret(); };
        }

        /// <summary>
        /// 左側の並びを整える。[行番号][余白][本文]。
        /// 見出しの深さは本文の字下げと、その中の縦線で見せる（SPEC 8.4）。
        /// AvalonEdit は既定で行番号のすぐ右に点線の区切りを置くが、
        /// 余白だけで十分に分かれるので外す。
        /// </summary>
        private void SetUpLeftMargins()
        {
            for (var i = TextArea.LeftMargins.Count - 1; i >= 0; i--)
            {
                var margin = TextArea.LeftMargins[i];

                if (margin is LineNumberMargin)
                {
                    ((FrameworkElement)margin).Margin = new Thickness(0, 0, 14, 0);
                    continue;
                }

                if (margin is System.Windows.Shapes.Line)
                    TextArea.LeftMargins.RemoveAt(i);
            }
        }

        // =====================================================================
        // 読み書き
        // =====================================================================

        /// <summary>画面に出し入れするのはこの枠。左端が未保存の印になる。</summary>
        /// <summary>検索欄・検索結果の欄・パンくずを外す（メールを書く画面の本文。2026-11-29。利用者の指摘。文書ではないので要らない）。</summary>
        public void HideChrome()
        {
            foreach (var part in _chrome) _body.Children.Remove(part);
        }

        public Border Frame
        {
            get { return _frame; }
        }

        /// <summary>このページが属するファイル。</summary>
        public PageDocument Owner
        {
            get { return _owner; }
        }

        /// <summary>ファイルの中でのページの識別子。空ならルート。</summary>
        public string PageId
        {
            get { return _pageId; }
        }

        public string FilePath
        {
            get { return _owner == null ? null : _owner.FilePath; }
        }

        /// <summary>
        /// 未保存の編集があるか。保存はファイル単位なので、判断も文書が持つ。
        /// </summary>
        public bool IsDirty
        {
            get { return _owner != null && _owner.IsDirty; }
        }

        /// <summary>
        /// テキストファイル（.txt）を出しているか（2026-11-21）。Markdown として飾らず、打った文字のまま出す（解析を MarkdownParser.ParsePlain にする）。
        /// </summary>
        public bool IsPlain
        {
            get { return _owner != null && _owner.IsPlain; }
        }

        /// <summary>
        /// 本文の1行目（空行を除く）の文字。見出し・リストなら記号を除いた文字。本文が空ならファイル名（SPEC 6章）。
        /// 前は本文の中で最初の見出しだったが、アウトラインの ▲▼ で見出しを回すたびにタイトルが変わって不便なので、
        /// 1行目にした（2026-11-07）。1行目を見出しでない題の行にしておけば、見出しを回してもタイトルは変わらない
        /// （回すのは見出しの塊だけで、最初の見出しより前の文章は動かさないため）。
        /// </summary>
        public string Title
        {
            get
            {
                // テキストファイルはいつもファイル名（拡張子込み。2026-11-21）。形の決まったファイルが多く、題の行を足せないため
                if (IsPlain && FilePath != null) return Path.GetFileName(FilePath);

                foreach (var info in Model.Lines)
                {
                    var text = HeadingText.Display(info.Content.Trim());
                    if (text.Length > 0) return text;
                }

                if (_pageId == PageDocument.RootId && FilePath != null)
                    return Path.GetFileNameWithoutExtension(FilePath);

                return "無題";
            }
        }

        /// <summary>文書の改行。差し込む文字列を作るときに合わせる。</summary>
        public string NewLine
        {
            get
            {
                foreach (var line in Document.Lines)
                {
                    if (line.DelimiterLength == 2) return "\r\n";
                    if (line.DelimiterLength == 1) return "\n";
                }

                return "\n";
            }
        }

        /// <summary>文書の中の1ページを表示する。</summary>
        public void Bind(PageDocument owner, string pageId)
        {
            FlushPending();

            _owner = owner;
            _pageId = pageId ?? PageDocument.RootId;

            IsReadOnly = IsMirror;   // 出していないタブの写しは、いつも読み取り専用
            _lineMarks = null;   // 別のページなので、前の行の目印とは比べない（全部を描き直す）
            _loading = true;
            try
            {
                Text = owner.TextOf(_pageId) ?? string.Empty;
            }
            finally
            {
                _loading = false;
            }

            CaretOffset = 0;
            ScrollToHome();

            // キャレットは1行目にあるが、その行を生ソースにはしない。
            // 1行目がリンクだと、クリックしてもページが開くだけでキャレットを
            // 動かせず、記号の出たままの行から抜けられなくなる。
            _followCaret = false;
            _liveLine = -1;
            _hiddenLine = -1;

            RebuildFavorites();   // お気に入りはファイルごと（2026-11-04）
        }

        /// <summary>検索欄の文字。画面の状態として覚え、戻す（2026-10-25）。</summary>
        public string SearchText
        {
            get { return _searchBox.Text; }
            set { _searchBox.Text = value ?? string.Empty; }
        }

        /// <summary>
        /// カーソルの行と桁（1 始まり）、縦のスクロールの位置を戻す（2026-10-25。画面の状態を戻すとき）。
        /// 行や桁が今の本文に無ければ、収まるところまで寄せる。並べ終わってから呼ぶ（先だとスクロールが効かない）。
        /// </summary>
        public void RestorePosition(int line, int column, double scroll)
        {
            if (Document.LineCount == 0) return;

            var target = Document.GetLineByNumber(Math.Max(1, Math.Min(line, Document.LineCount)));
            CaretOffset = target.Offset + Math.Max(0, Math.Min(column - 1, target.Length));
            ScrollToVerticalOffset(Math.Max(0, scroll));
        }

        /// <summary>
        /// 文書を読み直したあと、このページの中身を入れ直す（2026-10-24）。カーソルの行とスクロールの位置は残す。
        /// 元に戻すの履歴は捨てる（Text を入れると消える）。前の中身の位置やページを指していて、戻すと本文が壊れるため。
        /// 中身が変わっていなくても、元に戻すの履歴は捨てる（2026-10-24）。履歴にはページを消す・戻す操作（ExternalChange）が
        /// 読み直す前のページを抱えたまま残っていて、戻すと、読み直したファイルの同じ番号の別のページとぶつかって中身が失われうる。
        /// </summary>
        public void ReloadFromOwner()
        {
            if (_owner == null) return;

            var text = _owner.TextOf(_pageId);

            // ページが無くなっていれば中身は入れ替えない（打てば行き先の無いページの扱いになる）。履歴だけ捨てる。
            if (text == null || text == Text)
            {
                Document.UndoStack.ClearAll();
                return;
            }

            var line = TextArea.Caret.Line;
            var scroll = VerticalOffset;
            // 行の印は中身を入れ替えると錨ごと消えるので、控えておいて付け直す（2026-12-10 のレビュー: AI などが書き換えたファイルを読み直すと、印が消え、state.json からも消えた）
            var marks = SaveLineMarksForReload();

            _lineMarks = null;
            FlushPending();
            _loading = true;
            try
            {
                Text = text;
            }
            finally
            {
                _loading = false;
            }

            RestoreLineMarksAfterReload(marks);
            CaretOffset = Document.GetLineByNumber(Math.Min(line, Document.LineCount)).Offset;
            ScrollToVerticalOffset(scroll);
        }

        /// <summary>
        /// 解析結果。本文が変わるまで使い回す。
        /// 記法の解釈は Markdig に任せ、ここは行ごとに並べ替えた結果を持つだけ。
        /// </summary>
        private DocumentModel Model
        {
            get
            {
                if (_modelValid && _model != null) return _model;

                var parseStarted = PerfLog.Start();
                var document = Document;
                var texts = new List<string>(document.LineCount);
                var offsets = new List<int>(document.LineCount);

                foreach (var line in document.Lines)
                {
                    texts.Add(document.GetText(line.Offset, line.Length));
                    offsets.Add(line.Offset);
                }

                _model = IsPlain ? MarkdownParser.ParsePlain(texts) : MarkdownParser.Parse(document.Text, texts, offsets);
                _modelValid = true;
                _outline = null;
                PerfLog.Mark("全体の解析", PerfLog.Since(parseStarted));

                return _model;
            }
        }

        /// <summary>今の解析結果（変わったかを見分けるため。CodeCopyLayer）。</summary>
        internal DocumentModel CurrentModel
        {
            get { return Model; }
        }

        /// <summary>行番号は 1 始まり。</summary>
        public LineInfo GetLineInfo(int lineNumber)
        {
            return Model.LineAt(lineNumber);
        }

        /// <summary>その行の装飾範囲とリンク。</summary>
        public InlineScan GetInline(int lineNumber)
        {
            return Model.InlineAt(lineNumber);
        }

        /// <summary>Bind・ReloadFromOwner でページの中身を入れている最中。</summary>
        private bool _loading;

        /// <summary>中身をまだこの画面から取り出していないページ（PageDocument.MarkEdited）。無ければ null。</summary>
        private PageRegion _pendingPage;

        /// <summary>打ったことを文書に知らせる。中身は、読むときにこの画面の文書から取り出させる。ページが無ければ false。</summary>
        private bool MarkEdited()
        {
            var document = Document;
            var dispatcher = Dispatcher;

            // 前に渡したページが、もう文書のこのページでなければ（文書を読み直した等）、先に取り出させて手放す。
            if (_pendingPage != null && !ReferenceEquals(_pendingPage, _owner.PageOf(_pageId))) FlushPending();

            // ほかのスレッドから読まれたら、画面のスレッドで取り出す（AvalonEdit の文書は画面のスレッドでしか読めない）。
            var page = _owner.MarkEdited(_pageId, () => dispatcher.CheckAccess() ? document.Text : dispatcher.Invoke(() => document.Text));
            if (page == null) return false;

            _pendingPage = page;
            return true;
        }

        /// <summary>
        /// この画面の文書に別の中身を入れる前に、前のページの中身を取り出させる（2026-11-04）。
        /// 取り出さずに入れ替えると、前のページを読んだときに新しい中身が返ってしまう。ページが文書から外れていても（消した・読み直した）取り出す。
        /// </summary>
        private void FlushPending()
        {
            var page = _pendingPage;
            _pendingPage = null;
            if (page != null) page.Flush();
        }

        private void OnTextChanged(object sender, EventArgs e)
        {
            var started = PerfLog.Start();
            try
            {
                OnTextChangedCore();
            }
            finally
            {
                PerfLog.Mark("書き換えの後始末", PerfLog.Since(started));
            }
        }

        private void OnTextChangedCore()
        {
            // 保存はファイル単位なので、打つたびに文書へ書き戻しておく。
            // こうしておけば、このページを閉じたあとでも編集が残る。
            // 文書にこのページがもう無ければ、打った内容はどこにも保存されない。
            // 黙って受け付け続けると消えるので、それ以上打てないようにする。
            // 文書全体の文字列は、ここでは作らない（2026-11-04）。日本語の確定は1文字ずつの書き換えとして届き、そのたびに全体を文字列にすると、
            // 大きな文書ほど確定が遅れていた。中身は、保存などで読むときに、この画面の文書から取り出す。
            // ページを入れたとき（Bind・ReloadFromOwner）は、文書の中身と同じなので、今までどおり渡す（同じなら変更扱いにしない）。
            // 同じ文字での置き換えだけなら、前の SetText と同じく変更扱いにしない（2026-11-04 のレビュー）。
            var altered = _editAltered;
            _editAltered = false;

            if (_owner != null && !IsReadOnly && !(_loading ? _owner.SetText(_pageId, Text) : (!altered || MarkEdited())))
            {
                IsReadOnly = true;

                var lost = PageLost;
                if (lost != null) lost(this, EventArgs.Empty);
            }

            // 打った段落だけを解析し直せれば、文書全体は解析し直さない（2026-11-04）。
            int patchedFrom, patchedTo;
            bool depthsChanged, linesShifted;
            var patchStarted = PerfLog.Start();
            var patched = TryPatchModel(out patchedFrom, out patchedTo, out depthsChanged, out linesShifted);
            PerfLog.Mark(patched ? "近道" : "全体へ", PerfLog.Since(patchStarted));
            _editCount = 0;
            _editSpansLines = false;
            _editTooLarge = false;

            if (!patched) _modelValid = false;
            _outline = null;
            _hiddenLine = -1;
            _imageLine = -1;

            // 本文が変われば当たりの位置も変わる。数え直しは打ち終わってからでよいが、
            // 古い位置を残しておくと ↑↓ が別の場所を選んでしまい、
            // 利用者が当たりだと思って打ち替えて本文を壊す。先に捨てる。
            if (_search != null)
            {
                _matchOffsets.Clear();
                _matchLengths.Clear();
                _searchCount.Text = "…";

                _searchDelay.Stop();
                _searchDelay.Start();
            }

            if (patched)
            {
                // 行の種類は変わっていないので、表が増えたり減ったりはしない。表の中を打ったときだけ、読めるかが変わりうるので畳み直す。
                // 行が増えた・減ったときは、後ろの表の行番号がずれるので、表があれば畳み直す（2026-11-04）。
                var redrawAll = (RangeHasTable(patchedFrom, patchedTo) || (linesShifted && _tableFolds.Count > 0)) && UpdateTableFolds();

                // 見出しの記号を付け外ししたときは、後ろの行の段差（字下げ）も変わるので、全部の行の目印を比べて描き直す。
                if (depthsChanged) RedrawChangedLines(redrawAll);
                else RedrawPatchedLines(patchedFrom, patchedTo, redrawAll);
                return;
            }

            // 表の畳み方も、描き直す前に揃え直す（表が増えた・減った・行が変わった）。
            var foldsChanged = UpdateTableFolds();

            // 打った行のほかに、見た目が変わった行だけを描き直す（2026-10-18。前は打つたびに表示中の全行を描き直していた）。
            // コードフェンスの開閉のように後ろの行の意味がまとめて変わるときは、その行がみな変わったと分かるので、それも描き直される。
            RedrawChangedLines(foldsChanged);
        }

        // =====================================================================
        // 打った段落だけを解析し直す（2026-11-04）
        //
        // 前は1文字打つたびに文書全体を Markdig で解析し直していた。2万行で 40ms（Mac）、Windows の仮想マシンではその数倍かかり、
        // 日本語の変換を確定してから画面に出るまでに目に見える遅れがあった。
        // 1行の中だけを書き換えたときは、その行を含む「空行で区切られたかたまり」だけを解析し直し、結果を差し替える。
        // 差し替えてよいのは、かたまりの行の種類（見出し・箇条書き・表…）とレベルが前と全部同じときだけ。
        // 種類が変わる（# を打って見出しにした、``` を打った等）と、後ろの行の意味まで変わりうるので、今までどおり全体を解析し直す。
        // 空行をまたいで効く書き方（リンクや脚注の定義・閉じていないコードフェンス）がある文書では使わない（DocumentModel.Fragile）。
        // 空行をまたいで続く HTML のかたまり（<script>・<!-- --> など）は、文書全体では止めず、その近くの行だけで使わない（TouchesHtml。
        // 前は HTML のかたまりが1つでもあると文書全体で使わなかった）。
        // =====================================================================

        /// <summary>前の TextChanged から後の、文書の書き換えの数。</summary>
        private int _editCount;

        /// <summary>最後の書き換えの場所（文書の位置）。</summary>
        private int _editOffset;

        /// <summary>書き換えが行をまたいだ（改行を足した・消した）か。</summary>
        private bool _editSpansLines;

        /// <summary>前の TextChanged から後に、中身の変わる書き換えがあったか（同じ文字での置き換えだけなら false）。</summary>
        private bool _editAltered;

        /// <summary>書き換えが大きかったか（全体を解析し直す）。</summary>
        private bool _editTooLarge;

        /// <summary>最後の書き換えで消した文字と足した文字（小さな書き換えのときだけ。書き換える前の行を組み立てるため）。</summary>
        private string _editRemoved = string.Empty;
        private string _editInserted = string.Empty;

        /// <summary>解析し直すかたまりの行数の上限。これより長いかたまり（空行の無い長い表など）は全体を解析し直す。</summary>
        private const int PatchLineLimit = 400;

        private void OnDocumentChanged(object sender, DocumentChangeEventArgs e)
        {
            _replaceJustDone = false;   // 置換のあとに本文が変わった（ページを入れ替えた・打った・元に戻した）。同じ置換をまた許す
            // 何も変えない書き換え（改行のあとの字下げを、空のまま置き直す等）は数えない。
            if (e.RemovalLength == 0 && e.InsertionLength == 0) return;

            // 同じ文字で置き換えただけ（表の編集を変えずに閉じた・同じレベルの見出しにした等）か。全部そうなら、変更扱いにしない。
            if (e.RemovalLength != e.InsertionLength || e.RemovedText.Text != e.InsertedText.Text) _editAltered = true;

            _editCount++;
            _editOffset = e.Offset;

            if (e.RemovalLength > 1000 || e.InsertionLength > 1000)
            {
                _editTooLarge = true;
                return;
            }

            _editRemoved = e.RemovedText.Text;
            _editInserted = e.InsertedText.Text;
            if (_editRemoved.IndexOfAny(LineBreaks) >= 0 || _editInserted.IndexOfAny(LineBreaks) >= 0) _editSpansLines = true;
        }

        private static readonly char[] LineBreaks = { '\r', '\n' };

        /// <summary>
        /// 打った行を含むかたまりだけを解析し直して、今の解析結果に差し替える。できたら true と、差し替えた行（1 始まり）。
        /// できなければ何も変えずに false（全体を解析し直す）。
        /// </summary>
        private bool TryPatchModel(out int from, out int to, out bool depthsChanged, out bool linesShifted)
        {
            from = to = -1;
            depthsChanged = false;
            linesShifted = false;
            if (IsPlain) return false;   // テキストファイルは Markdown として解析し直さない（全体の ParsePlain は軽い）

            if (_editCount != 1 || _editTooLarge) return false;
            if (!_modelValid || _model == null || _model.Fragile) return false;

            if (_editSpansLines)
            {
                if (!TryPatchLines(out from, out to)) return false;

                depthsChanged = true;
                linesShifted = true;
                return true;
            }

            var document = Document;
            var count = document.LineCount;
            if (_model.Lines.Length != count) return false;

            var edited = document.GetLineByOffset(Math.Min(_editOffset, document.TextLength));
            var line = edited.LineNumber;

            // 空行（空白とタブだけ）だった行に打った・空行にした行は、前後のかたまりがつながる・分かれる。
            // そのときは、つながった全体を取り出し、下で「形が変わった」として扱う（本文と # の見出しだけのときだけ差し替える。2026-11-04）。
            // 全角の空白（U+3000）だけの行は Markdown では空行ではない。空行に全角の空白を打っても、前後の段落がつながる。
            var editedText = document.GetText(edited.Offset, edited.Length);
            var editedBefore = TextBeforeEdit(editedText, _editOffset - edited.Offset);
            var blankChanged = IsBlank(editedText) != IsBlank(editedBefore) || IsBlank(editedText);

            from = line;
            while (from > 1 && !IsBlankText(document, from - 1))
            {
                from--;
                if (line - from > PatchLineLimit) return false;
            }

            to = line;
            while (to < count && !IsBlankText(document, to + 1))
            {
                to++;
                if (to - line > PatchLineLimit) return false;
            }

            var texts = BlockTexts(from, to);

            // かたまりの始まり（取り出した1行目と、空行のすぐ後ろの行）が字下げで始まるなら、前のリストの項目の続きかもしれない。
            // 項目の中での解釈は、取り出すと変わるので使わない（2026-11-04 のレビュー）。書き換える前の行も見る（字下げを消してリストの外に出した、空行を消した、など）。
            for (var number = from; number <= to; number++)
            {
                var now = texts[number - from];
                var before = number == line ? editedBefore : now;
                var startsNow = number == from || IsBlank(texts[number - 1 - from]);
                var startsBefore = number == from || IsBlank(number - 1 == line ? editedBefore : texts[number - 1 - from]);

                if ((startsNow && StartsIndented(now)) || (startsBefore && StartsIndented(before))) return false;
            }

            // かたまりの外の空行の向こうがコードなら使わない。字下げのコードは、後ろの空行を、さらにその後ろに何が来るかでコードに含めたり含めなかったりする。
            // かたまりを書き換えると、外の空行の種類が変わることがある（2026-11-04。確かめの途中で見つかった）。
            if (TouchesCode(from - 1, -1) || TouchesCode(to + 1, 1)) return false;

            // 空行をまたいで続く HTML のかたまり（<script>・<!-- --> など）に触れるなら使わない（2026-11-04）。
            if (_model.TouchesHtml(from - 1, to + 1)) return false;

            // かたまりの1行目がリストの印・HTML で始まるなら使わない。読み方が上のかたまり（空行の向こう）で変わるのに、取り出すと上が無くなる（2026-11-04）。
            if (MayNotInterrupt(texts[0]) || (line == from && MayNotInterrupt(editedBefore))) return false;

            // 空行に打った・行を空にしたときは、上で続いていたリストの項目が、ここで閉じる・閉じなくなる。
            // すると空行の向こうの字下げした行（項目の続き）の意味が変わるので、下の最初の行が字下げで始まるなら使わない（2026-11-04。確かめの途中で見つかった）。
            if (blankChanged && StartsIndented(FirstTextBelow(to))) return false;

            var patch = ParseBlock(from, to, texts);
            if (patch == null) return false;

            var shapeChanged = blankChanged;
            for (var i = 0; i < patch.Lines.Length; i++)
            {
                var before = _model.Lines[from - 1 + i];
                var after = patch.Lines[i];

                if (before.Kind != after.Kind || before.Level != after.Level || before.ContinuesHeading != after.ContinuesHeading) shapeChanged = true;
            }

            // 打った行の行頭（字下げ・- や 1. の印・その後の空白）が変わったときも、形が変わったとみなす。リストの印の幅（1. と 10.）や字下げが変わると、
            // 空行の向こうの行（項目の続き・字下げしたコード）の解釈まで変わり、取り出した段落を比べても分からない（2026-11-04 のレビュー）。
            if (!string.Equals(_model.Lines[line - 1].Marker, patch.Lines[line - from].Marker, StringComparison.Ordinal)) shapeChanged = true;

            // 形が変わっても、かたまりが前も後も本文と見出し（# の見出し）だけなら差し替える（見出しの記号の付け外し。2026-11-04）。
            // 本文と # の見出しは、空行の向こうへ続くもの（リストの項目・引用・フェンス）を持たないので、変わるのは後ろの行の段差だけ。段差は決め直す。
            if (shapeChanged && !(OnlyTextAndHeadings(_model.Lines, from - 1, patch.Lines.Length) && OnlyTextAndHeadings(patch.Lines, 0, patch.Lines.Length)))
                return false;

            if (shapeChanged && MayNotInterrupt(FirstTextBelow(to))) return false;

            for (var i = 0; i < patch.Lines.Length; i++)
            {
                // 段差は前の見出しで決まる。かたまりの外の見出しは変わっていないので、前の値を引き継ぐ。
                patch.Lines[i].Depth = _model.Lines[from - 1 + i].Depth;
                _model.Lines[from - 1 + i] = patch.Lines[i];
                _model.Inlines[from - 1 + i] = patch.Inlines[i];
            }

            if (shapeChanged)
            {
                _model.RecomputeDepths();
                depthsChanged = true;
            }

            return true;
        }

        /// <summary>
        /// 改行を足した・消した（行の数が変わりうる）書き換えのとき、前後のかたまりだけを解析し直して、新しい解析結果を組み立てる（2026-11-04）。
        /// 改行をよく入れる書き方だと、Enter のたびに文書全体を解析し直していて、大きな文書で遅れていたため。
        /// 差し替えるのは、書き換えた行を含む「空行で区切られたかたまり」が、前も後も本文と # の見出しだけのときだけ（リストの中などは全体を解析し直す）。
        /// かたまりより前の行はそのまま、後ろの行は行の数の差だけずらして使い回す。段差は決め直す。できたら true と、差し替えた行（新しい行番号）。
        /// </summary>
        private bool TryPatchLines(out int from, out int to)
        {
            from = to = -1;

            var document = Document;
            var old = _model.Lines;
            var count = document.LineCount;
            var delta = count - old.Length;
            var end = _editOffset + _editInserted.Length;
            if (_editOffset < 0 || end > document.TextLength) return false;

            var first = document.GetLineByOffset(_editOffset).LineNumber;
            var last = document.GetLineByOffset(end).LineNumber;

            from = first;
            while (from > 1 && !IsBlankText(document, from - 1))
            {
                from--;
                if (first - from > PatchLineLimit) return false;
            }

            to = last;
            while (to < count && !IsBlankText(document, to + 1))
            {
                to++;
                if (to - last > PatchLineLimit) return false;
            }

            // 前の解析結果での、かたまりの最後の行。
            var oldTo = to - delta;
            if (oldTo < from || oldTo > old.Length || oldTo - from > 2 * PatchLineLimit + 1000) return false;

            // 前の行と今の行の対応が合っているかを確かめる。かたまりの今の文字から書き換えを戻すと、前の解析結果のかたまりの文字と同じになるはず。
            // 合わなければ（改行の \r と \n が書き換えの境目でくっついた等）全体を解析し直す。
            var start = document.GetLineByNumber(from).Offset;
            var stop = document.GetLineByNumber(to).EndOffset;
            if (_editOffset < start || end > stop) return false;

            var restored = document.GetText(start, _editOffset - start) + _editRemoved + document.GetText(end, stop - end);
            var oldText = new StringBuilder();
            for (var number = from; number <= oldTo; number++)
            {
                if (number > from) oldText.Append('\n');
                oldText.Append(old[number - 1].Source);
            }

            if (!string.Equals(UnifyLineBreaks(restored), oldText.ToString(), StringComparison.Ordinal)) return false;

            // かたまりのすぐ外の行（空行）も、前と同じか。
            if (from > 1 && !string.Equals(document.GetText(document.GetLineByNumber(from - 1)), old[from - 2].Source, StringComparison.Ordinal)) return false;
            if (to < count && !string.Equals(document.GetText(document.GetLineByNumber(to + 1)), old[oldTo].Source, StringComparison.Ordinal)) return false;

            var texts = BlockTexts(from, to);

            // かたまりの始まり（1行目と、空行のすぐ後ろの行）が字下げで始まるなら、前のリストの項目の続きかもしれないので使わない。今の行も前の行も見る。
            for (var i = 0; i < texts.Count; i++)
            {
                if ((i == 0 || IsBlank(texts[i - 1])) && StartsIndented(texts[i])) return false;
            }

            for (var number = from; number <= oldTo; number++)
            {
                if ((number == from || IsBlank(old[number - 2].Source)) && StartsIndented(old[number - 1].Source)) return false;
            }

            // 1行の中の書き換えで空行が変わったときと同じ確かめ（字下げのコードが外の空行を含むか・下で続くリストの項目が閉じるか）。
            if (TouchesCode(from - 1, -1) || TouchesCode(oldTo + 1, 1)) return false;
            if (StartsIndented(FirstTextBelow(oldTo))) return false;
            if (_model.TouchesHtml(from - 1, oldTo + 1)) return false;
            if (MayNotInterrupt(texts[0]) || MayNotInterrupt(old[from - 1].Source)) return false;

            var patch = ParseBlock(from, to, texts);
            if (patch == null) return false;

            if (!OnlyTextAndHeadings(old, from - 1, oldTo - from + 1) || !OnlyTextAndHeadings(patch.Lines, 0, patch.Lines.Length)) return false;
            if (MayNotInterrupt(FirstTextBelow(oldTo))) return false;

            var lines = new LineInfo[count];
            var inlines = new InlineScan[count];

            Array.Copy(old, 0, lines, 0, from - 1);
            Array.Copy(_model.Inlines, 0, inlines, 0, from - 1);
            Array.Copy(patch.Lines, 0, lines, from - 1, patch.Lines.Length);
            Array.Copy(patch.Inlines, 0, inlines, from - 1, patch.Inlines.Length);
            Array.Copy(old, oldTo, lines, to, old.Length - oldTo);
            Array.Copy(_model.Inlines, oldTo, inlines, to, old.Length - oldTo);

            var model = new DocumentModel(lines, inlines, 0);
            model.RecomputeDepths();

            // かたまりより後ろの HTML の行は、行の数の差だけずらす（かたまりに触れるものは無いことを上で確かめた）。
            foreach (var range in _model.HtmlRanges)
            {
                model.HtmlRanges.Add(range.Key + 1 > oldTo
                    ? new KeyValuePair<int, int>(range.Key + delta, range.Value + delta)
                    : range);
            }

            _model = model;

            return true;
        }

        /// <summary>from から to の行の文字。</summary>
        private List<string> BlockTexts(int from, int to)
        {
            var document = Document;
            var texts = new List<string>(to - from + 1);

            for (var number = from; number <= to; number++)
            {
                var current = document.GetLineByNumber(number);
                texts.Add(document.GetText(current.Offset, current.Length));
            }

            return texts;
        }

        /// <summary>
        /// かたまり（from から to の行。文字は texts）を取り出して解析する。かたまりの行だけの解析結果を返す。使えなければ null。
        /// かたまりのすぐ外の空行も付けて解析する。Markdig は、段落が文書の終わりで切れるか空行で切れるかで、リンクの定義の読み方が変わる
        /// （「[a]: /x 節」は、後ろに空行があると定義として読まれる。2026-11-04。確かめの途中で見つかった）。
        /// </summary>
        private DocumentModel ParseBlock(int from, int to, List<string> texts)
        {
            var document = Document;
            var lead = from > 1 ? 1 : 0;
            var trail = to < document.LineCount ? 1 : 0;

            var all = new List<string>(texts.Count + 2);
            if (lead > 0) all.Add(document.GetText(document.GetLineByNumber(from - 1)));
            all.AddRange(texts);
            if (trail > 0) all.Add(document.GetText(document.GetLineByNumber(to + 1)));

            var offsets = new List<int>(all.Count);
            var text = new StringBuilder();
            for (var i = 0; i < all.Count; i++)
            {
                offsets.Add(text.Length);
                text.Append(all[i]);
                if (i < all.Count - 1) text.Append('\n');
            }

            var parsed = MarkdownParser.Parse(text.ToString(), all, offsets);
            if (parsed.Fragile || parsed.HtmlRanges.Count > 0 || parsed.Lines.Length != all.Count) return null;

            var lines = new LineInfo[texts.Count];
            var inlines = new InlineScan[texts.Count];
            Array.Copy(parsed.Lines, lead, lines, 0, texts.Count);
            Array.Copy(parsed.Inlines, lead, inlines, 0, texts.Count);
            return new DocumentModel(lines, inlines, 0);
        }

        /// <summary>\r\n と \r を \n にそろえる（前の解析結果の行は、改行を含まずに並んでいるので、\n でつないで比べる）。</summary>
        private static string UnifyLineBreaks(string text)
        {
            return text.IndexOf('\r') < 0 ? text : text.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        /// <summary>
        /// start から count 行が、本文（全角空白だけの行を含む）と1行の # の見出しだけか。
        /// 下線式の見出し（=== / ---）は下の行で前の段落を見出しに変えるので含めない。
        /// </summary>
        private static bool OnlyTextAndHeadings(LineInfo[] lines, int start, int count)
        {
            for (var i = start; i < start + count; i++)
            {
                var kind = lines[i].Kind;
                if (kind == LineKind.Heading && !lines[i].ContinuesHeading && AtxHeading.IsMatch(lines[i].Source)) continue;
                if (kind == LineKind.Paragraph || kind == LineKind.Blank) continue;
                return false;
            }

            return true;
        }

        /// <summary>
        /// 前のかたまりが段落かどうかで読み方の変わる行か（リストの印・HTML で始まる行）。Markdig は、空の項目（「- 」だけ）や HTML の一部が段落の後ろに来られないという決まりを、
        /// 間に空行があっても当てる。かたまりの行の種類が変わる（見出し ⇔ 本文）と、空行の向こうのその行の読み方まで変わる（2026-11-04。確かめの途中で見つかった）。
        /// </summary>
        private static bool MayNotInterrupt(string text)
        {
            return InterruptSensitive.IsMatch(text);
        }

        private static readonly Regex InterruptSensitive = new Regex(@"^ {0,3}(?:[-+*]|[0-9]{1,9}[.)])(?:[ \t]|$)|^ {0,3}<", RegexOptions.Compiled);

        /// <summary># の見出しの行（行頭の空白は 3 つまで）。</summary>
        private static readonly Regex AtxHeading = new Regex(@"^ {0,3}#{1,6}(?:[ \t]|$)", RegexOptions.Compiled);

        /// <summary>
        /// Markdown の空行か（空白とタブだけの行）。全角の空白（U+3000）だけの行は空行ではなく段落の続きなので、区切りにしない（2026-11-04 のレビュー）。
        /// </summary>
        private static bool IsBlankText(TextDocument document, int lineNumber)
        {
            var line = document.GetLineByNumber(lineNumber);
            return IsBlank(document.GetText(line.Offset, line.Length));
        }

        /// <summary>start の行から step の向きに空行をたどり、空行がコードの一部か、その先の行がコード・フェンスなら true。</summary>
        private bool TouchesCode(int start, int step)
        {
            for (var number = start; number >= 1 && number <= _model.Lines.Length; number += step)
            {
                var kind = _model.Lines[number - 1].Kind;
                if (kind == LineKind.Code || kind == LineKind.Fence) return true;
                if (!IsBlank(_model.Lines[number - 1].Source)) return false;
            }

            return false;
        }

        /// <summary>その行より下で、空行でない最初の行の文字。無ければ空。</summary>
        private string FirstTextBelow(int lineNumber)
        {
            for (var number = lineNumber + 1; number <= _model.Lines.Length; number++)
            {
                var source = _model.Lines[number - 1].Source;
                if (!IsBlank(source)) return source;
            }

            return string.Empty;
        }

        private static bool IsBlank(string text)
        {
            foreach (var c in text)
            {
                if (c != ' ' && c != '\t') return false;
            }

            return true;
        }

        private static bool StartsIndented(string text)
        {
            return text.Length > 0 && (text[0] == ' ' || text[0] == '\t');
        }

        /// <summary>書き換える前の行。今の行の column から、足した文字を消した文字に戻す。</summary>
        private string TextBeforeEdit(string current, int column)
        {
            if (column < 0 || column + _editInserted.Length > current.Length) return " ";   // 組み立てられなければ、字下げありとして扱う（使わない側）
            return current.Substring(0, column) + _editRemoved + current.Substring(column + _editInserted.Length);
        }

        private bool RangeHasTable(int from, int to)
        {
            for (var line = from; line <= to; line++)
            {
                if (_model.Lines[line - 1].Kind == LineKind.Table) return true;
            }

            return false;
        }

        /// <summary>差し替えた行のうち、見た目が変わった行だけを描き直す（RedrawChangedLines の、差し替えた行だけを見る版）。</summary>
        private void RedrawPatchedLines(int from, int to, bool redrawAll)
        {
            if (redrawAll || _lineMarks == null || _lineMarks.Length != _model.Lines.Length)
            {
                RedrawChangedLines(redrawAll);
                return;
            }

            var first = -1;
            var last = -1;

            for (var line = from; line <= to; line++)
            {
                var mark = LineMark(_model.Lines[line - 1], _model.Inlines[line - 1]);
                if (mark == _lineMarks[line - 1]) continue;

                _lineMarks[line - 1] = mark;
                if (first < 0) first = line;
                last = line;
            }

            if (first > 0) RedrawLines(first, last);
        }

        // =====================================================================
        // 描き直す行を絞る（2026-10-18）
        //
        // 行ごとに「見た目を決めるもの」（種類・深さ・記号・装飾の範囲・リンク・行の文字）から目印の数を作って覚えておき、
        // 本文が変わったら作り直して比べる。違う行だけを描き直す。行が増えた・減ったときは、前後の同じ並びを除いた間だけ。
        // 違う行が多いとき・表の畳み方が変わったときは、前と同じく全部を描き直す。
        // =====================================================================

        private int[] _lineMarks;

        /// <summary>まとめて全部を描き直す境目。これより多くの行が変わったら、1行ずつ頼まずに全部を描き直す。</summary>
        private const int RedrawAllThreshold = 200;

        private void RedrawChangedLines(bool redrawAll)
        {
            var model = Model;
            var marks = new int[model.Lines.Length];
            for (var i = 0; i < marks.Length; i++) marks[i] = LineMark(model.Lines[i], model.Inlines[i]);

            var previous = _lineMarks;
            _lineMarks = marks;

            if (redrawAll || previous == null)
            {
                TextArea.TextView.Redraw();
                return;
            }

            // 前後の同じ並びを除く。行を足した・消したときも、その後ろの行はずれて比べられる。
            var head = 0;
            while (head < marks.Length && head < previous.Length && marks[head] == previous[head]) head++;

            var tail = 0;
            while (tail < marks.Length - head && tail < previous.Length - head
                   && marks[marks.Length - 1 - tail] == previous[previous.Length - 1 - tail]) tail++;

            var from = head + 1;                    // 1 始まりの行番号
            var to = marks.Length - tail;
            if (to < from) return;                  // 見た目の変わった行は無い（打った行は AvalonEdit が描き直す）

            if (to - from + 1 > RedrawAllThreshold)
            {
                TextArea.TextView.Redraw();
                return;
            }

            RedrawLines(from, to);
        }

        /// <summary>行の見た目を決めるものから作る目印の数。同じなら描き直さなくてよい。</summary>
        private static int LineMark(LineInfo info, InlineScan scan)
        {
            unchecked
            {
                var mark = (int)info.Kind;
                mark = mark * 31 + info.Level;
                mark = mark * 31 + info.Depth;
                mark = mark * 31 + (info.IsChecked ? 1 : 0);
                mark = mark * 31 + (info.ContinuesHeading ? 1 : 0);
                mark = mark * 31 + info.Marker.Length;
                mark = mark * 31 + info.Source.GetHashCode();

                if (scan != null)
                {
                    foreach (var span in scan.Spans)
                    {
                        mark = mark * 31 + span.Start;
                        mark = mark * 31 + span.Length;
                        mark = mark * 31 + (int)span.Kind;
                    }

                    foreach (var link in scan.Links)
                    {
                        mark = mark * 31 + link.Start;
                        mark = mark * 31 + link.Length;
                        mark = mark * 31 + (link.IsImage ? 1 : 0);
                        mark = mark * 31 + (link.Target ?? string.Empty).GetHashCode();
                    }
                }

                return mark;
            }
        }

        /// <summary>from 行から to 行まで（1 始まり）を描き直す。見えていない行は、見えるときに作られるので手間はかからない。</summary>
        private void RedrawLines(int from, int to)
        {
            if (Document == null) return;

            from = Math.Max(1, from);
            to = Math.Min(Document.LineCount, to);
            if (to < from) return;

            var start = Document.GetLineByNumber(from);
            var end = Document.GetLineByNumber(to);
            TextArea.TextView.Redraw(start.Offset, end.EndOffset - start.Offset, DispatcherPriority.Normal);
        }

        // =====================================================================
        // 記号を消す（SPEC 8章）
        // =====================================================================

        /// <summary>
        /// 生のソースを見せる行を決める（SPEC 8.1）。
        ///
        /// クリックしただけでは記号を出さない。ちょっと触っただけで行の見た目が
        /// 変わると煩わしいため。出すのは次のときだけ。
        /// - 行の左の隙間（行番号の右から本文の書き出しまで）をクリックした
        /// - キーボードで動かすか、文字を打った（以後はキャレットの行について回る）
        /// 消えた記号の前後はキャレットの位置を見分けられないので、打つときは必ず出す。
        /// </summary>
        private void OnCaretMoved(object sender, EventArgs e)
        {
            var line = TextArea.Caret.Line;

            if (_followCaret) SetLiveLine(line);
            else if (line != _liveLine) SetLiveLine(-1);

            // 表に入った・表から出たら、表を生の Markdown と表の部品とで描き替える（SPEC 8章）。
            int first, last;
            var table = TryGetTableRange(line, out first, out last) ? first : -1;
            if (table != _rawTable)
            {
                _rawTable = table;
                ScheduleTableRefresh();
            }
        }

        // 表の畳み直しを後に回しているか。
        private bool _tableRefreshPending;

        /// <summary>
        /// 表の畳み直しと描き直しを、今の処理が終わってから1回だけ行う。
        /// カーソル・選択の知らせは、AvalonEdit が画面の行を組み立てている最中にも出る。その場で畳み直すと、組み立てている行を壊して落ちる。
        /// 文書が変わったときは組み立ての最中ではないので、その場で畳み直す（OnTextChanged）。
        /// </summary>
        private void ScheduleTableRefresh()
        {
            if (_tableRefreshPending) return;
            _tableRefreshPending = true;

            Dispatcher.BeginInvoke(new Action(delegate
            {
                _tableRefreshPending = false;

                // 畳み方が変わったとき（表に入った・出た、選択が表にかかった・外れた）だけ描き直す（2026-10-18）。
                // 前はクリックで選択が変わるたびに、表が無くても全行を描き直していた。
                if (UpdateTableFolds()) TextArea.TextView.Redraw();
            }), DispatcherPriority.Normal);
        }

        // =====================================================================
        // 表（SPEC 8章。2026-10-16）
        //
        // カーソルが表の外にあるときは、表の行をまとめて罫線付きの表として描く（TableElement）。
        // 表の中に入ったら、表全体を生の Markdown に戻す。
        // =====================================================================

        // 生の Markdown で見せている表の1行目（カーソルのある表）。無ければ -1。
        private int _rawTable = -1;

        /// <summary>表として描くために畳んでいる表（2行目から最後の行まで）。</summary>
        private sealed class TableFold
        {
            public int First;
            public int Last;
            public CollapsedLineSection Section;
        }

        private readonly List<TableFold> _tableFolds = new List<TableFold>();

        /// <summary>
        /// 表として描く表の、2行目から最後の行までを畳む（描く前に。描く最中に行を飛ばすと AvalonEdit が止める）。
        /// 生で見せる表（カーソルが中にある・選択がかかっている）と、読めない表は畳まない。
        /// 文書が変わったとき・カーソルが表に出入りしたとき・選択が変わったときに呼ぶ。
        /// </summary>
        /// <returns>畳み方が変わったか（変わったら、描き直しが要る）。</returns>
        private bool UpdateTableFolds()
        {
            // 畳むべき表（1行目と最後の行）。
            var wanted = new List<KeyValuePair<int, int>>();

            if (Document != null)
            {
                var count = Document.LineCount;
                for (var line = 1; line <= count; line++)
                {
                    int first, last;
                    if (!TryGetTableRange(line, out first, out last)) continue;

                    line = last;   // 次はこの表の後ろから
                    if (last <= first || IsTableRaw(first, last)) continue;

                    var start = Document.GetLineByNumber(first);
                    var end = Document.GetLineByNumber(last);
                    if (!TableElement.CanBuild(Document.GetText(start.Offset, end.EndOffset - start.Offset))) continue;

                    wanted.Add(new KeyValuePair<int, int>(first, last));
                }
            }

            // 今の畳み方のうち、そのままでよいものは残す（2026-10-18）。前は打つたびに全部を開いて畳み直していて、
            // そのたびに AvalonEdit が行の高さを測り直していた。行が増減してずれた畳みは、今の行番号で比べる。
            var changed = false;
            var kept = new List<TableFold>();

            foreach (var fold in _tableFolds)
            {
                var section = fold.Section;
                var index = -1;

                if (section.IsCollapsed && section.Start != null && section.End != null
                    && !section.Start.IsDeleted && !section.End.IsDeleted)
                {
                    var first = section.Start.LineNumber - 1;
                    var last = section.End.LineNumber;
                    index = wanted.FindIndex(range => range.Key == first && range.Value == last);
                }

                if (index < 0)
                {
                    section.Uncollapse();
                    changed = true;
                    continue;
                }

                fold.First = wanted[index].Key;
                fold.Last = wanted[index].Value;
                kept.Add(fold);
                wanted.RemoveAt(index);
            }

            foreach (var range in wanted)
            {
                var start = Document.GetLineByNumber(range.Key);
                var end = Document.GetLineByNumber(range.Value);

                kept.Add(new TableFold
                {
                    First = range.Key,
                    Last = range.Value,
                    Section = TextArea.TextView.CollapseLines(start.NextLine, end),
                });
                changed = true;
            }

            _tableFolds.Clear();
            _tableFolds.AddRange(kept);
            return changed;
        }

        /// <summary>その表を畳んで、表として描いているか（MarkerHideGenerator が使う）。</summary>
        public bool IsTableFolded(int first, int last)
        {
            return _tableFolds.Exists(fold => fold.First == first && fold.Last == last);
        }

        /// <summary>その行を含む表の、最初と最後の行。表の行でなければ false。</summary>
        public bool TryGetTableRange(int lineNumber, out int first, out int last)
        {
            first = last = -1;
            if (lineNumber < 1 || lineNumber > Document.LineCount) return false;

            var info = GetLineInfo(lineNumber);
            if (info == null || info.Kind != LineKind.Table) return false;

            first = lineNumber;
            while (first > 1)
            {
                var above = GetLineInfo(first - 1);
                if (above == null || above.Kind != LineKind.Table) break;
                first--;
            }

            last = lineNumber;
            while (last < Document.LineCount)
            {
                var below = GetLineInfo(last + 1);
                if (below == null || below.Kind != LineKind.Table) break;
                last++;
            }

            return true;
        }

        /// <summary>その表を生の Markdown で見せるか。カーソルが表の中にあるか、選択が表にかかっているとき。</summary>
        public bool IsTableRaw(int first, int last)
        {
            var caret = TextArea.Caret.Line;
            if (caret >= first && caret <= last) return true;

            for (var line = first; line <= last; line++)
            {
                if (IsLive(line)) return true;
            }

            return false;
        }

        // =====================================================================
        // 表エディタで編集する（SPEC 8.4.2。2026-10-16）
        //
        // 表を押すと、表エディタ（TableEditor。自前の WPF の表）で開く。表は文字列で受け渡す（TableModel.ToExchange）。
        // 「保存」で、戻ってきた中身を Markdown の表にして、元の表と置き換える（1回の書き換え。Ctrl+Z 1回で戻る）。
        // 生の Markdown のまま直すときは、表の行の行番号を押す（OnRevealMouseDown）。
        // 2026-12-11 から、表エディタはつまみで出すウィンドウ（MainWindow.Table.cs）で、表をタブで開く（利用者の考え: 表エディタもつまみにする。
        // そうしないと表を挿入できない）。前はエディタの上に開くモーダルのウィンドウで、閉じるまでエディタを操作できなかった。
        // 開いている間も本文を直せるので、表の始まりに印（TextAnchor）を付けて追い、書き戻す前に元の表のままかを確かめる（ReplaceTable）。
        // =====================================================================

        /// <summary>表を押した: 表エディタで開く（MainWindow.OpenTableEditor。AppCore.Start がつなぐ）。引数はこの本文・表の最初の行・表の字・読んだ表。</summary>
        public static Action<MarkdownView, int, string, TableModel> TableEditing;

        /// <summary>表エディタを開く。その行から始まる表を読めなければ何もしない。</summary>
        public void EditTable(int firstLine)
        {
            int first, last;
            if (!TryGetTableRange(firstLine, out first, out last) || first != firstLine) return;

            var start = Document.GetLineByNumber(first);
            var end = Document.GetLineByNumber(last);
            var original = Document.GetText(start.Offset, end.EndOffset - start.Offset);
            var window = Window.GetWindow(this);

            if (TableModel.InContainer(Document.GetText(start)))
            {
                Tsuzuri.Views.Dialog.Show(window, "リストや引用の中の表は、表エディタでは開けません（書き戻すとリストや引用から外れるため）。" + Environment.NewLine +
                    "行番号を押して、生の Markdown で直してください。", "表エディタ", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var model = TableModel.Parse(original.Replace("\r\n", "\n").Split('\n'));
            if (model == null) return;

            // 見出し行より多いセルがある行は、表エディタに渡すとはみ出した分が消える。開く前に知らせて選ばせる（2026-10-27）。
            if (model.ExtraCellRows > 0)
            {
                var answer = Tsuzuri.Views.Dialog.Show(window,
                    "この表には、見出し行より多いセルがある行が " + model.ExtraCellRows + " 行あります（はみ出したセルは表として表示されていません）。" + Environment.NewLine +
                    "表エディタで開いて保存すると、はみ出したセルは消えます。" + Environment.NewLine + Environment.NewLine +
                    "残したいときは「いいえ」を押し、行番号を押して生の Markdown で見出し行に列を足してください。" + Environment.NewLine + Environment.NewLine +
                    "このまま表エディタで開きますか？",
                    "表エディタ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;
            }

            var editing = TableEditing;
            if (editing != null) editing(this, first, original, model);
        }

        /// <summary>
        /// 表の最初の行の頭と、最後の行の終わりに、本文を直しても付いて動く印を付ける（表エディタのタブが持つ）。
        /// 終わりの印は、頭の印だけでは、表の頭から次の表の頭の手前までを消したときに、頭の印が次の表に載ってしまうため（2026-12-11 のレビュー）。
        /// </summary>
        public void AnchorTable(int firstLine, out TextAnchor start, out TextAnchor end)
        {
            int first, last;
            if (!TryGetTableRange(firstLine, out first, out last)) last = firstLine;
            start = Document.CreateAnchor(Document.GetLineByNumber(firstLine).Offset);
            start.MovementType = AnchorMovementType.AfterInsertion;   // 表の頭で改行して上に行を足しても、表に付いていく
            end = Document.CreateAnchor(Document.GetLineByNumber(last).EndOffset);
            end.MovementType = AnchorMovementType.BeforeInsertion;   // 表の終わりで改行して下に行を足しても、表に付いていく
        }

        /// <summary>
        /// 表エディタで開いた表（original）の今の最初の行（印の所、印が消えていれば、開いたときも今も同じ字の表が文書に1つだけならそこ）。
        /// 見つからなければ -1。
        /// </summary>
        public int TableLineOf(TextDocument document, TextAnchor start, TextAnchor end, string original, bool unique)
        {
            int first, last;
            bool searched;
            return TableRangeAt(document, start, end, original, unique, out first, out last, out searched) ? first : -1;
        }

        /// <summary>
        /// 表エディタの「保存」: 開いたときのままの表（original。TableRangeAt で探す）を、markdown と置き換える（1回の書き換え）。
        /// 別のページを見せている・表が消えた・変わった・印が消えて同じ字の表が2つ以上あって決められないなら、置き換えずに false（呼ぶ側が知らせる）。
        /// 印が消えて、同じ字の表を探して見つけたとき（開いた表を消して、ほかに同じ字の表を作った・貼ったときもここに来る）は、confirm（その表の最初の行）が true を返したときだけ置き換える
        /// （2026-12-14 のレビュー。前は尋ねずに、見つけた別の表へ書き戻して「書き戻しました」と言った）。
        /// </summary>
        public bool ReplaceTable(TextDocument document, TextAnchor start, TextAnchor end, string original, bool unique, string markdown, Func<int, bool> confirm)
        {
            int first, last;
            bool searched;
            if (IsReadOnly || !TableRangeAt(document, start, end, original, unique, out first, out last, out searched)) return false;
            if (searched && (confirm == null || !confirm(first))) return false;
            // 尋ねている間に文書が変わっていれば、もう一度確かめる
            if (searched && (!TableRangeAt(document, start, end, original, unique, out first, out last, out searched))) return false;
            var top = Document.GetLineByNumber(first);
            var bottom = Document.GetLineByNumber(last);
            Document.Replace(top.Offset, bottom.EndOffset - top.Offset, markdown);
            return true;
        }

        /// <summary>
        /// 表エディタで開いた表の今の行。頭と終わりの印がどちらも残っていて、頭の印の所から開いたときの字（original）の表が始まり、終わりの印がその表の終わりにあればそこ。
        /// 頭の印の所から別の字の表が始まっている・終わりの印が合わなければ、その表が変わったので false（ほかを探さない）。
        /// 印が消えた・頭の印の行に表が無い（外で書き換わって読み直すと、文書を丸ごと入れ替えるので印が消える。Claude が表と関係ない所を直したときも）ときだけ、
        /// 開いたときに同じ字の表が文書に1つだけだった（unique）なら、今も original と同じ字の表がちょうど1つあればそこ（2026-12-11 のレビュー。
        /// 前は関係ない所の書き換えでも書き戻せなくなった。同じ字の表が2つあると、開いた方が変わったときに、もう片方へ黙って書き戻すので、開いたときに数える）。
        /// </summary>
        private bool TableRangeAt(TextDocument document, TextAnchor start, TextAnchor end, string original, bool unique, out int first, out int last, out bool searched)
        {
            first = last = -1;
            searched = false;
            if (document == null || !ReferenceEquals(Document, document) || string.IsNullOrEmpty(original)) return false;
            if (start != null && end != null && !start.IsDeleted && !end.IsDeleted && TryGetTableRange(start.Line, out first, out last) && first == start.Line)
            {
                // 印の所の表が変わっていれば、ほかを探さない
                if (TableText(first, last) == original && end.Offset == Document.GetLineByNumber(last).EndOffset) return true;
                first = last = -1;
                return false;
            }
            first = last = -1;
            if (!unique) return false;

            int foundFirst, foundLast;
            if (CountTables(original, out foundFirst, out foundLast) != 1) return false;
            first = foundFirst;
            last = foundLast;
            searched = true;   // 印の所ではなく、探して見つけた（開いた表とは限らない）
            return true;
        }

        /// <summary>文書の中で original と同じ字の表の数（最後に見つけたものの行も返す）。表エディタで開くときに数える。</summary>
        public int CountTables(string original)
        {
            int first, last;
            return CountTables(original, out first, out last);
        }

        private int CountTables(string original, out int first, out int last)
        {
            first = last = -1;
            var found = 0;
            for (var line = 1; line <= Document.LineCount; line++)
            {
                int from, to;
                if (!TryGetTableRange(line, out from, out to)) continue;
                if (TableText(from, to) == original)
                {
                    found++;
                    first = from;
                    last = to;
                }
                line = to;
            }
            return found;
        }

        private string TableText(int first, int last)
        {
            var start = Document.GetLineByNumber(first);
            var end = Document.GetLineByNumber(last);
            return Document.GetText(start.Offset, end.EndOffset - start.Offset);
        }

        /// <summary>
        /// 表エディタの新しい表の「カーソル位置に挿入」（2026-12-11）。表は段落の中には入れられないので、カーソルのある段落（空の行までの続いた行。
        /// リスト・引用・下線式の見出しも）の下に、前後を空の行で区切って入れる。カーソルの行が空なら、その行に。カーソルが表の中なら、その表の下に。
        /// 入れたら null、入れられなければわけを返す。
        /// </summary>
        public string InsertTableBlock(string markdown)
        {
            if (IsReadOnly) return "入れる先のページはファイルから消えているため、表を入れられません。";

            var offset = CaretOffset;
            if (offset < 0 || offset > Document.TextLength) offset = Document.TextLength;
            var number = Document.GetLineByOffset(offset).LineNumber;
            var info = GetLineInfo(number);
            if (info != null && (info.Kind == LineKind.Code || info.Kind == LineKind.Fence))
                return "カーソルがコードブロックの中（か区切りの行）にあるので、表を入れられません。コードブロックの外にカーソルを置いてから、もう一度押してください。";
            int first, last;
            Func<int, bool> filled = n => n >= 1 && n <= Document.LineCount && Document.GetText(Document.GetLineByNumber(n)).Trim().Length > 0;
            if (TryGetTableRange(number, out first, out last)) number = last;
            else if (filled(number))
            {
                // 段落の途中で割らないよう、続いている行の終わりまで進む（見出し・表・コードブロックの手前で止まる）
                while (filled(number + 1))
                {
                    var next = GetLineInfo(number + 1);
                    if (next == null || !(next.Kind == LineKind.Paragraph || next.Kind == LineKind.Bullet || next.Kind == LineKind.Ordered
                        || next.Kind == LineKind.Task || next.Kind == LineKind.Quote || next.Kind == LineKind.Setext)) break;
                    number++;
                }
            }

            var line = Document.GetLineByNumber(number);
            var newLine = NewLine;
            int at, length;
            string before;
            if (filled(number))
            {
                at = line.EndOffset;
                length = 0;
                before = newLine + newLine;
            }
            else
            {
                at = line.Offset;
                length = line.Length;
                before = filled(number - 1) ? newLine : string.Empty;
            }
            var after = filled(number + 1) ? newLine : string.Empty;

            TextArea.ClearSelection();
            Document.Replace(at, length, before + markdown + after);
            CaretOffset = at + before.Length + markdown.Length;
            Focus();
            return null;
        }

        /// <summary>押した所が表の部品の上か。本文側のマウスの処理（リンクを開く・段落を選ぶ・記号を出す）を、表の上では動かさない。</summary>
        private static bool IsInTable(object source)
        {
            for (var node = source as DependencyObject; node != null;
                 node = node is Visual || node is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            {
                var element = node as FrameworkElement;
                if (element != null && Equals(element.Tag, TableElement.FrameTag)) return true;
            }

            return false;
        }

        private void SetLiveLine(int lineNumber)
        {
            if (lineNumber == _liveLine) return;

            var previous = _liveLine;
            _liveLine = lineNumber;
            _hiddenLine = -1;

            RedrawLine(previous);
            RedrawLine(lineNumber);

            // 表の行に入った・出たら、表の畳み方も見直す（畳み方が変わったときは全部を描き直す）。
            int first, last;
            if (TryGetTableRange(previous, out first, out last) || TryGetTableRange(lineNumber, out first, out last))
                ScheduleTableRefresh();
        }

        /// <summary>
        /// 記号を隠している行で Enter を押したとき、見えている文字と隠れている記号の間で改行しないよう、カーソルを寄せる（2026-11-02）。
        /// ・カーソルより後ろが隠れた記号だけ（見出しの閉じの `#`、行末のリンクの `](…)` など）なら行末へ。見た目どおり、行の後ろに新しい行ができる
        /// ・カーソルより前が隠れた記号だけ（見出しの `## `、行頭のリンクの `[` など）なら行頭へ。見た目どおり、行の前に空の行ができる
        /// 前は記号の手前で切れ、`## [予定` と `](#p3)` に分かれるなど、見出しやリンクが壊れていた。
        /// 置き換えて見せている記号（箇条書きの •、画像の題）は見えている文字なので、寄せる対象にしない。選択があるとき・記号を出している行では何もしない。
        /// Backspace・Delete でも寄せる（2026-11-06）。見た目どおり、行頭の Backspace は前の行と、行末の Delete は次の行とつながる
        /// （前は `## ` の空白や行末のリンクの `)` が消えて、見出しやリンクが壊れた）。
        /// ただし Backspace は行頭へだけ、Delete は行末へだけ寄せる（逆へ寄せると、見えている端の文字の代わりに隠れた記号を消してしまう）。
        /// </summary>
        private void StepOverHiddenEdge(bool toStart, bool toEnd)
        {
            if (!TextArea.Selection.IsEmpty) return;

            var number = TextArea.Caret.Line;
            var ranges = GetHiddenRanges(number);   // 記号を出している行は null
            if (ranges == null || ranges.Count == 0) return;

            var line = Document.GetLineByNumber(number);
            var column = CaretOffset - line.Offset;

            Func<int, bool> hidden = index => ranges.Any(range =>
                string.IsNullOrEmpty(range.Replacement) && index >= range.Start && index < range.Start + range.Length);

            if (toEnd && column < line.Length && Enumerable.Range(column, line.Length - column).All(hidden))
            {
                CaretOffset = line.EndOffset;
                return;
            }

            if (toStart && column > 0 && Enumerable.Range(0, column).All(hidden))
            {
                _allowBeforeIndent = true;   // 行頭に置いたカーソルを、字下げの後ろへ戻させない
                CaretOffset = line.Offset;
            }
        }

        /// <summary>キーボードで触り始めた。キャレットの行を生ソースにし、以後ついて回る。</summary>
        private void FollowCaret()
        {
            _followCaret = true;
            SetLiveLine(TextArea.Caret.Line);
        }

        /// <summary>
        /// 動かすキーと書き換えるキーだけを拾う。Ctrl+S などで記号が出ないように。
        /// 普通の文字は TextEntering で拾う。
        /// </summary>
        private void OnRevealKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Left:
                case Key.Right:
                case Key.Up:
                case Key.Down:
                case Key.Home:
                case Key.End:
                case Key.PageUp:
                case Key.PageDown:
                    FollowCaret();
                    return;

                case Key.Enter:
                    // 記号を出す前に、隠れた記号の手前・後ろで改行しないようにカーソルを寄せる（記号を出すと隠れていたかが分からなくなる）。
                    // 寄せるのは Enter・Backspace・Delete だけ（2026-11-06。← → などの移動では寄せない）。
                    if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) StepOverHiddenEdge(true, true);
                    FollowCaret();
                    return;

                case Key.Back:
                    // 前が隠れた記号だけ（見出しの `## ` など）なら行頭へ寄せてから消す。見た目どおり前の行とつながる（2026-11-06）。
                    if (Keyboard.Modifiers == ModifierKeys.None) StepOverHiddenEdge(true, false);
                    FollowCaret();
                    return;

                case Key.Delete:
                    // 後ろが隠れた記号だけ（見出しの閉じの `#`、行末のリンクの `](…)` など）なら行末へ寄せてから消す。見た目どおり次の行とつながる。
                    if (Keyboard.Modifiers == ModifierKeys.None) StepOverHiddenEdge(false, true);
                    FollowCaret();
                    return;

                case Key.Tab:
                case Key.ImeProcessed:      // 日本語入力の変換中
                    FollowCaret();
                    return;

                case Key.V:
                case Key.X:
                case Key.Z:
                case Key.Y:
                    if (Keyboard.Modifiers == ModifierKeys.Control) FollowCaret();
                    return;
            }
        }

        /// <summary>
        /// クリックでは記号を出さない。ただし左の隙間なら、その行を生ソースにする。
        /// 生ソースにした行の本文をクリックしても、その行は生ソースのまま（続けて直せるように）。
        /// </summary>
        private void OnRevealMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (IsInTable(e.OriginalSource)) return;   // 表の上は表の部品が受け持つ（押すと表エディタを開く。SPEC 8.4.2）
            if (HandleLineMarkClick(e)) return;        // 行番号の左の、行の印の欄

            _followCaret = false;

            var view = TextArea.TextView;
            var point = e.GetPosition(view);
            var gapLine = GapLineAt(point);

            // 本文を押したら、行番号の欄の続けて押した回数は数え直す。
            if (gapLine < 0 || point.X >= 0) _gutterClickCount = 0;

            if (gapLine < 0)
            {
                // 本文のクリック。キャレットが別の行へ移れば OnCaretMoved が記号を消す。
                return;
            }

            SetLiveLine(gapLine);

            if (point.X >= 0) return;

            // 本文より左（行番号とその右の余白）は、キャレットをその行の頭に置くだけ。
            // 続けて押した回数で変える（2026-10-27。2026-12-04 に2回までにした。利用者の判断）: 1回は行頭、2回は記号を除いた部分を選ぶ（SelectLineContent）。
            // 3回目からは何もしない（前は3回で行末、4回で記号も含めた行全体。行全体は右クリックで選ぶ）。
            // 行番号の上で AvalonEdit が行を選ぶのは止める。選ぶと記号を出す行が
            // 選択の範囲に広がり、どの行を出したいのかが分からなくなる。
            e.Handled = true;

            var line = Document.GetLineByNumber(gapLine);
            var clicks = CountGutterClicks(gapLine, e.Timestamp);
            if (clicks >= 3)
            {
                TextArea.Focus();   // 2回目の選び方のまま
                return;
            }
            TextArea.ClearSelection();
            if (clicks == 2)
            {
                SelectLineContent(line);
            }
            else
            {
                CaretOffset = line.Offset;
            }
            TextArea.Focus();
        }

        /// <summary>
        /// 行番号（とその右の余白）の右クリックで、その行の見出しへのリンクをコピーする（2026-11-02。SPEC 5.5。2026-11-03 にメニューをやめ、すぐコピーする）。
        /// あわせて、その行の文字を隠れた記号も含めて全部選ぶ（2026-12-04）。
        /// 右ボタンのダブルクリックなら、さらにその行の見出しのブックマークを付け外しする（2026-11-03。SPEC 7章）。1回目のクリックでコピーは済んでいる。
        /// 押したときに止めておく（AvalonEdit にキャレットを動かさせない）。離したときにも止める（AvalonEdit の右クリックのメニューを出させない）。
        /// </summary>
        private void OnGutterRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var point = e.GetPosition(TextArea.TextView);
            if (point.X >= 0) return;

            var lineNumber = GapLineAt(point);
            if (lineNumber < 1) return;

            e.Handled = true;

            if (e.ClickCount < 2)
            {
                // その行の文字を、隠れた記号（リンクの行き先・見出しの ## など）も含めて全部選ぶ（改行は含めない。2026-12-04。利用者の希望。前は左クリック4回）
                _gutterClickCount = 0;
                var line = Document.GetLineByNumber(lineNumber);
                SetLiveLine(lineNumber);
                TextArea.Selection = Selection.Create(TextArea, line.Offset, line.EndOffset);
                CaretOffset = line.EndOffset;
                TextArea.Focus();

                var copy = LinkCopyRequested;
                if (copy != null) copy(this, lineNumber);
                return;
            }

            var toggle = BookmarkToggleRequested;
            if (toggle != null) toggle(this, lineNumber);
        }

        private void OnGutterRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var point = e.GetPosition(TextArea.TextView);
            if (point.X >= 0) return;
            if (GapLineAt(point) < 1) return;

            e.Handled = true;
        }

        /// <summary>その行が属する見出し（その行か、それより上で一番近い見出し）。見出しより前の行なら null。</summary>
        public OutlineHeading HeadingAbove(int lineNumber)
        {
            OutlineHeading found = null;

            foreach (var heading in GetOutline().Entries)
            {
                if (heading.Line > lineNumber) break;
                found = heading;
            }

            return found;
        }

        /// <summary>行番号の欄で続けて押したとみなす間隔（ミリ秒）。Windows のダブルクリックの間隔（初めは 500）より長め。</summary>
        private const int GutterClickInterval = 800;

        private int _gutterClickLine;
        private int _gutterClickTime;
        private int _gutterClickCount;

        /// <summary>
        /// 行番号の欄で続けて押した回数（2026-10-27）。e.ClickCount は使わない。
        /// Windows の数え方は前のクリックから 0.5 秒以内・ほぼ同じ位置でないと数えないので、4回まで届きにくかった（2026-12-04 からは2回まで）。
        /// ここでは前のクリックから GutterClickInterval 以内に同じ行を押せば続きとみなす（マウスが少しずれても同じ行なら数える）。
        /// </summary>
        private int CountGutterClicks(int lineNumber, int timestamp)
        {
            var continued = _gutterClickCount > 0 && lineNumber == _gutterClickLine
                && unchecked(timestamp - _gutterClickTime) <= GutterClickInterval;

            _gutterClickCount = continued ? _gutterClickCount + 1 : 1;
            _gutterClickLine = lineNumber;
            _gutterClickTime = timestamp;
            return _gutterClickCount;
        }

        /// <summary>見出しの行頭の印（## ）。</summary>
        private static readonly Regex HeadingOpener = new Regex(@"^ {0,3}#{1,6}(?:[ \t]+|$)", RegexOptions.Compiled);

        /// <summary>見出しの行末の閉じの印（ ##）。</summary>
        private static readonly Regex HeadingCloser = new Regex(@"[ \t]+#+[ \t]*$", RegexOptions.Compiled);

        /// <summary>リンク・画像1つだけ。名前の部分を取る。</summary>
        private static readonly Regex WholeLink = new Regex(@"^[ \t]*!?\[([^\]]+)\]\([^)]*\)[ \t]*$", RegexOptions.Compiled);

        /// <summary>
        /// 行番号のダブルクリックで、その行を選ぶ（2026-10-25）。キャレットは選んだ範囲の後ろに置く。
        /// ・見出しの行は、行頭の ## と行末の閉じの # を除いた見出しの文字だけ
        /// ・行がリンク（画像）1つだけなら、その名前の部分だけ（[カーテン](#p3) の「カーテン」。見出し・箇条書きの印の後ろでも）
        /// ・それ以外は行全体（改行は含めない）
        /// </summary>
        private void SelectLineContent(DocumentLine line)
        {
            var text = Document.GetText(line.Offset, line.Length);
            var info = GetLineInfo(line.LineNumber);

            var start = 0;
            var end = text.Length;

            var heading = info.Kind == LineKind.Heading && !info.ContinuesHeading;
            var opener = heading ? HeadingOpener.Match(text) : Match.Empty;
            var marker = opener.Success ? opener.Length
                       : !heading && !string.IsNullOrEmpty(info.Marker) && text.StartsWith(info.Marker, StringComparison.Ordinal) ? info.Marker.Length
                       : 0;

            var contentEnd = text.Length;
            if (heading)
            {
                var closer = HeadingCloser.Match(text, marker);
                if (closer.Success) contentEnd = closer.Index;
            }
            while (contentEnd > marker && char.IsWhiteSpace(text[contentEnd - 1])) contentEnd--;

            var link = WholeLink.Match(text.Substring(marker, contentEnd - marker));
            if (link.Success)
            {
                start = marker + link.Groups[1].Index;
                end = start + link.Groups[1].Length;
            }
            else if (heading && contentEnd > marker)
            {
                start = marker;
                end = contentEnd;
            }

            TextArea.Selection = Selection.Create(TextArea, line.Offset + start, line.Offset + end);
            CaretOffset = line.Offset + end;
        }

        /// <summary>
        /// その座標が行の左の隙間（本文の書き出しより左）なら、その行番号。違えば -1。
        /// 座標は TextView 基準。行番号や余白の上は X が負になる。
        /// </summary>
        private int GapLineAt(Point point)
        {
            var view = TextArea.TextView;
            if (point.Y < 0 || point.Y > view.ActualHeight) return -1;

            view.EnsureVisualLines();
            var visualLine = view.GetVisualLineFromVisualTop(point.Y + view.VerticalOffset);
            if (visualLine == null) return -1;

            if (point.X >= 0)
            {
                // 字下げ（見出しの深さぶんの幅や、行頭の空白）の後ろが本文の書き出し。
                var column = 0;
                foreach (var element in visualLine.Elements)
                {
                    var end = element.VisualColumn + element.VisualLength;
                    while (column < end && element.IsWhitespace(column)) column++;
                    if (column < end) break;
                }

                var textStart = visualLine.GetVisualPosition(column, VisualYPosition.LineTop).X - view.HorizontalOffset;
                if (point.X >= textStart) return -1;
            }

            return visualLine.FirstDocumentLine.LineNumber;
        }

        // 選択がかかっていて、生ソースで見せている行の範囲（1 始まり）。無ければ -1。
        private int _selectionFrom = -1;
        private int _selectionTo = -1;

        /// <summary>
        /// 選択が変わると、生ソースを見せる行の範囲も変わる。範囲に入った行・外れた行だけを描き直す（2026-10-18。前は全行を描き直していた）。
        /// </summary>
        private void OnSelectionChanged(object sender, EventArgs e)
        {
            _hiddenLine = -1;

            int from = -1, to = -1;
            var selection = TextArea.Selection;
            if (selection != null && !selection.IsEmpty && selection.Length > 0)
            {
                from = Math.Min(selection.StartPosition.Line, selection.EndPosition.Line);
                to = Math.Max(selection.StartPosition.Line, selection.EndPosition.Line);
            }

            if (from != _selectionFrom || to != _selectionTo)
            {
                if (from < 0 || _selectionFrom < 0)
                {
                    RedrawLines(_selectionFrom, _selectionTo);
                    RedrawLines(from, to);
                }
                else
                {
                    // 両端の動いた分。間の行は、選択の中のままなので変わらない。
                    RedrawLines(Math.Min(from, _selectionFrom), Math.Max(from, _selectionFrom));
                    RedrawLines(Math.Min(to, _selectionTo), Math.Max(to, _selectionTo));
                }

                _selectionFrom = from;
                _selectionTo = to;
            }

            ScheduleTableRefresh();   // 選択が表にかかったら、その表は生で見せる（畳み方が変わったときだけ描き直す）
        }

        private void RedrawLine(int lineNumber)
        {
            if (lineNumber < 1 || lineNumber > Document.LineCount) return;

            TextArea.TextView.Redraw(Document.GetLineByNumber(lineNumber), DispatcherPriority.Normal);
        }

        /// <summary>
        /// その行で画面から消す範囲。生ソースで見せている行（_liveLine）と、選択がかかっている行は消さない（IsLive）。
        /// クリックしただけのカーソルの行は、生ソースにしていなければ消す。
        /// 消すものが無ければ null。
        ///
        /// 生成器が1行につき何度も呼ぶので、直前の1行ぶんだけ覚えておく。
        /// </summary>
        public IList<HiddenRange> GetHiddenRanges(int lineNumber)
        {
            // 消した記号は幅がゼロなので、選択の端がそれを含むかどうかを
            // 画面で見分けられない。選択が触れている行は生のソースを見せる。
            if (IsLive(lineNumber)) return null;

            if (_hiddenLine == lineNumber) return _hiddenRanges;

            _hiddenLine = lineNumber;
            _hiddenRanges = BuildHiddenRanges(lineNumber);

            return _hiddenRanges;
        }

        private bool IsLive(int lineNumber)
        {
            if (lineNumber == _liveLine) return true;

            // 長さ0の選択は選択とみなさない。AvalonEdit は表示上の列が違うだけで
            // （消えた記号や字下げの前後）、文字を1つも含まない「空でない」選択を作ることがある。
            var selection = TextArea.Selection;
            if (selection == null || selection.IsEmpty || selection.Length == 0) return false;

            var from = selection.StartPosition.Line;
            var to = selection.EndPosition.Line;
            if (from > to) { var swap = from; from = to; to = swap; }

            return lineNumber >= from && lineNumber <= to;
        }

        private List<HiddenRange> BuildHiddenRanges(int lineNumber)
        {
            var info = GetLineInfo(lineNumber);
            if (info == null) return null;

            if (lineNumber < 1 || lineNumber > Document.LineCount) return null;
            var lineLength = Document.GetLineByNumber(lineNumber).Length;

            switch (info.Kind)
            {
                case LineKind.Blank:
                case LineKind.Code:
                case LineKind.Fence:
                case LineKind.Table:
                case LineKind.Setext:
                    return null;          // 中身をそのまま見せる行

                case LineKind.Rule:
                    // 線は RuleRenderer が描くので、記号そのものは丸ごと消す。
                    if (lineLength == 0) return null;

                    var rule = new List<HiddenRange>(1);
                    rule.Add(new HiddenRange(0, lineLength, string.Empty));
                    return rule;
            }

            var ranges = new List<HiddenRange>();

            // 行頭の記号。リストは記号を落とす代わりに印を描く。
            if (info.Marker.Length > 0)
            {
                switch (info.Kind)
                {
                    case LineKind.Bullet:
                        ranges.Add(new HiddenRange(0, info.Marker.Length, Indent(info.Level) + "• "));
                        break;

                    case LineKind.Task:
                        ranges.Add(new HiddenRange(0, info.Marker.Length,
                            Indent(info.Level) + (info.IsChecked ? "☑ " : "☐ ")));
                        break;

                    case LineKind.Ordered:
                        break;            // 番号は中身なので残す

                    default:
                        ranges.Add(new HiddenRange(0, info.Marker.Length, string.Empty));
                        break;
                }
            }

            // インラインの記号と、リンクの遷移先。
            var scan = GetInline(lineNumber);
            if (scan == null) return ranges.Count > 0 ? ranges : null;

            foreach (var span in scan.Spans)
            {
                if (span.Kind != SpanKind.Marker && span.Kind != SpanKind.LinkDest) continue;
                ranges.Add(new HiddenRange(span.Start, span.Length, string.Empty));
            }

            // 画像だけを見せるときは、画像を出しているリンクの文字列の代わりに、名前を薄い字で出す（画像の題。SPEC 9章）。
            // 2026-10-27 まではリンクの文字列を丸ごと隠していた。そうすると画像が行の1段目になり、行番号が画像の下端に付き、
            // クリックしてリンクの文字列が出ると、その段が増えて行番号も画像も動いた。題の段をいつも置けば、クリックしても動かない。
            // 読めずに画像を出していないリンクは隠さない（何も見えなくなるため）。
            var images = GetLineImages(lineNumber);
            if (images != null)
            {
                foreach (var image in images)
                    ranges.Add(new HiddenRange(image.Link.Start, image.Link.Length, ImageCaption(image.Link), true));
            }

            if (ranges.Count == 0) return null;

            // 生成器は「重なりが無く、昇順で、行の中に収まっている」ことを前提にする。
            // 解析側にどんな計算ミスがあっても、ここではみ出す範囲を捨てておけば
            // 表示が崩れるだけで済み、例外にも本文の消失にもならない。
            // 始まりが同じなら長いほうを先に置く（リンクの文字列を丸ごと隠すとき、その中の記号より先に）。
            ranges.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));

            var ordered = new List<HiddenRange>(ranges.Count);
            var reach = 0;

            foreach (var range in ranges)
            {
                if (range.Start < reach) continue;
                if (range.Start < 0 || range.Start >= lineLength) continue;

                var length = Math.Min(range.Length, lineLength - range.Start);
                if (length <= 0) continue;

                ordered.Add(length == range.Length
                    ? range
                    : new HiddenRange(range.Start, length, range.Replacement, range.Caption));

                reach = range.Start + length;
            }

            return ordered.Count > 0 ? ordered : null;
        }

        /// <summary>画像の題。リンクの名前（![名前](…)）、無ければ画像のファイル名。</summary>
        private static string ImageCaption(LinkSpan link)
        {
            if (!string.IsNullOrWhiteSpace(link.Label)) return link.Label.Trim();

            var target = Uri.UnescapeDataString(link.Target ?? string.Empty);
            var name = target.Replace('/', '\\');
            var slash = name.LastIndexOf('\\');
            name = slash >= 0 ? name.Substring(slash + 1) : name;
            return name.Length > 0 ? name : "画像";
        }

        private static string Indent(int level)
        {
            return level > 0 ? new string(' ', level * 2) : string.Empty;
        }

        // =====================================================================
        // 画像のインライン表示（SPEC 9章）
        // =====================================================================

        /// <summary>
        /// その行の画像リンクが指す画像。無ければ null。
        ///
        /// リンクの行は記号を消す・消さないを切り替えるが、画像はカーソルの位置に
        /// かかわらず常に出す。切り替えると、カーソルが通るたびに画像が出たり
        /// 消えたりして行の高さが変わり、画面がちらつく。
        ///
        /// 生成器が1行につき何度も呼ぶので、直前の1行ぶんだけ覚えておく。
        /// </summary>
        public IList<LineImage> GetLineImages(int lineNumber)
        {
            if (_imageLine == lineNumber) return _lineImages;

            _imageLine = lineNumber;
            _lineImages = BuildLineImages(lineNumber);

            return _lineImages;
        }

        private List<LineImage> BuildLineImages(int lineNumber)
        {
            if (_linkTextOnly) return null;   // リンクの文字だけを見せる（SPEC 9章）

            var info = GetLineInfo(lineNumber);
            if (info == null || info.Kind == LineKind.Code || info.Kind == LineKind.Fence) return null;

            var scan = GetInline(lineNumber);
            if (scan == null) return null;

            List<LineImage> images = null;
            foreach (var link in scan.Links)
            {
                if (!link.IsImage) continue;

                // 読めなければリンクだけ見せれば足りる。
                var image = LoadImage(link.Target);
                if (image == null) continue;

                if (images == null) images = new List<LineImage>();
                images.Add(new LineImage(link, image));
            }

            return images;
        }

        /// <summary>画像を読み直して描き直す（図エディタで図を描き直したあと。SPEC 8.4.3）。読んだ画像は更新時刻で見分けるので、変わった物だけ読み直す。</summary>
        public void RefreshImages()
        {
            _imageChecks.Clear();
            _imageLine = -1;
            _hiddenLine = -1;
            TextArea.TextView.Redraw();
        }

        /// <summary>
        /// 画像の行の見せ方。true ならリンクの文字だけ、false なら画像だけ（リンクの文字列は隠す）。
        /// どちらでも、生ソースで見せている行ではリンクの文字列を出す。
        /// </summary>
        public void SetLinkTextOnly(bool linkTextOnly)
        {
            if (_linkTextOnly == linkTextOnly) return;

            _linkTextOnly = linkTextOnly;
            _hiddenLine = -1;
            _imageLine = -1;
            UpdateImageDisplayButton();
            TextArea.TextView.Redraw();
        }

        private void UpdateImageDisplayButton()
        {
            _imageDisplayButton.Content = _linkTextOnly ? "リンク" : "画像";
            _imageDisplayButton.ToolTip = _linkTextOnly
                ? "画像の行を、リンクの文字だけで見せている。押すと画像だけにする"
                : "画像の行を、画像だけで見せている（カーソルのある行はリンクの文字も出す）。押すとリンクの文字だけにする";
        }

        private sealed class CachedImage
        {
            public DateTime Stamp;
            public BitmapSource Image;
            /// <summary>最後に使った順の番号（多すぎたら、古いものから捨てる）。</summary>
            public long Used;
        }

        /// <summary>覚えておく画像の数の上限（2026-11-29 のレビュー。前は本文から外した画像もページを閉じるまで持ち続けた）。</summary>
        private const int MaxCachedImages = 64;
        private long _imageUse;

        private sealed class CheckedImage
        {
            public BitmapSource Image;

            /// <summary>確かめたファイル（場所が決まらなければ null）と、その更新時刻（無い・読めなければ MinValue）。RecheckImages で比べる。</summary>
            public string Path;
            public DateTime Stamp;
        }

        /// <summary>
        /// リンク先の画像を読む。無い・読めない・対応していない形式なら null。
        ///
        /// OnLoad で読み切ってから Freeze するので、ファイルを掴んだままにしない。
        /// 掴んでいると、画像を編集ソフトで上書きしたり消したりできなくなる。
        /// </summary>
        /// <summary>
        /// 画像を読んでよいフォルダ（null ならどこでも。2026-11-29。メールを書く画面の本文は作業用の添付フォルダだけ。
        /// 返信の引用に相手が書いた「//相手のサーバー/…」の画像を読みに行くと、開いただけで Windows の資格情報が相手に渡るため）。
        /// </summary>
        public string ImageRoot;

        private BitmapSource LoadImage(string target)
        {
            if (string.IsNullOrEmpty(target)) return null;
            if (target.IndexOf("://", StringComparison.Ordinal) >= 0) return null;   // 外部の画像は取りに行かない
            if (ImageRoot != null && Tsuzuri.Mail.MailMarkdown.Inside(ImageRoot, target) == null) return null;   // 外は場所を確かめにも行かない

            CheckedImage check;
            var key = FilePath + "\n" + target;
            if (_imageChecks.TryGetValue(key, out check)) return check.Image;

            string path;
            DateTime stamp;
            var image = ReadImage(target, out path, out stamp);
            _imageChecks[key] = new CheckedImage { Image = image, Path = path, Stamp = stamp };
            return image;
        }

        /// <summary>ファイルの更新時刻。無い・読めなければ MinValue。</summary>
        private static DateTime StampOf(string path)
        {
            try
            {
                return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            }
            catch (Exception)
            {
                return DateTime.MinValue;
            }
        }

        /// <summary>
        /// 確かめた画像のファイルが、確かめたときから変わっていないかを裏のスレッドで見て、変わった物があれば確かめ直して描き直す（2026-11-23）。
        /// 窓が前に出たとき・Claude が書き換えたあと（MainWindow.ReloadChangedDocuments）に呼ぶ。画面のスレッドではファイルに触らない。
        /// </summary>
        public void RecheckImages()
        {
            var checks = _imageChecks.Where(pair => pair.Value.Path != null).ToList();
            if (checks.Count == 0) return;

            System.Threading.Tasks.Task.Run(() => checks.Where(pair => StampOf(pair.Value.Path) != pair.Value.Stamp).ToList()).ContinueWith(done =>
            {
                if (done.Status != System.Threading.Tasks.TaskStatus.RanToCompletion || done.Result.Count == 0) return;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    var changed = false;
                    foreach (var pair in done.Result)
                    {
                        CheckedImage now;
                        if (!_imageChecks.TryGetValue(pair.Key, out now) || !ReferenceEquals(now, pair.Value)) continue;   // 待つ間に確かめ直した
                        _imageChecks.Remove(pair.Key);
                        changed = true;
                    }
                    if (!changed) return;
                    _imageLine = -1;
                    _hiddenLine = -1;
                    TextArea.TextView.Redraw();
                }));
            });
        }

        private BitmapSource ReadImage(string target, out string path, out DateTime stamp)
        {
            stamp = DateTime.MinValue;
            if (ImageRoot != null)
            {
                // メールを書く画面: 送るとき（MailMarkdown.Render）と同じ探し方で、添付フォルダの中のファイルだけを読む（見える画像と送る画像を同じにする。外の場所は確かめにも行かない。2026-12-15 のレビュー）
                var inside = Tsuzuri.Mail.MailMarkdown.Inside(ImageRoot, target);
                path = inside == null ? null : Path.Combine(ImageRoot, inside.Replace('/', Path.DirectorySeparatorChar));
            }
            else path = ResolvePath(target);
            if (path == null) return null;
            stamp = StampOf(path);
            if (stamp == DateTime.MinValue)
            {
                _images.Remove(path);   // 消えた画像は覚えておかない（2026-11-29 のレビュー。前はページを開いている間、消えた画像も持ち続けた）
                return null;
            }
            if (string.Equals(Path.GetExtension(path), ".svg", StringComparison.OrdinalIgnoreCase)) return null;

            CachedImage cached;
            if (_images.TryGetValue(path, out cached) && cached.Stamp == stamp)
            {
                cached.Used = ++_imageUse;
                return cached.Image;
            }

            BitmapSource image = null;
            try
            {
                // 写真の向きの印（EXIF）に従って向きを直す（2026-10-18。前は印を見ず、スマホの写真などが回って見えた）。
                using (var stream = File.OpenRead(path))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count > 0)
                    {
                        var frame = decoder.Frames[0];
                        var orientation = ImageOrientation.Read(frame);
                        frame.Freeze();
                        image = Shrink(ImageOrientation.Apply(frame, orientation));
                    }
                }
            }
            catch (Exception)
            {
                // 壊れた画像や未対応の形式。リンクとして見せれば足りる。
            }

            // 読めなかったことも覚えておく。描き直しのたびに読み直すと重い。
            _images[path] = new CachedImage { Stamp = stamp, Image = image, Used = ++_imageUse };
            if (_images.Count > MaxCachedImages)
            {
                // 長く使っていないものから捨てる（また要れば読み直す）
                foreach (var key in _images.OrderBy(pair => pair.Value.Used).Take(_images.Count - MaxCachedImages).Select(pair => pair.Key).ToList())
                {
                    _images.Remove(key);
                    // 確かめた結果も同じ画像を持っているので、一緒に捨てる（2026-11-29 の3回目のレビュー。前は確かめた結果が持ち続け、上限が効かなかった）。また描くときに読み直す
                    foreach (var check in _imageChecks.Where(pair => pair.Value.Image != null && string.Equals(pair.Value.Path, key, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key).ToList())
                        _imageChecks.Remove(check);
                }
            }
            return image;
        }

        /// <summary>横が MaxImagePixelWidth を超える画像を、縦横比を保って縮める。縮めた画素は一度だけ作って覚える（CachedBitmap）。</summary>
        private static BitmapSource Shrink(BitmapSource image)
        {
            if (image == null || image.PixelWidth <= MaxImagePixelWidth) return image;

            var scale = (double)MaxImagePixelWidth / image.PixelWidth;
            var scaled = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            var cached = new CachedBitmap(scaled, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            cached.Freeze();
            return cached;
        }

        // =====================================================================
        // リンク先の解決（SPEC 5章）
        // =====================================================================

        /// <summary>リンク先をこのファイルからの相対パスとして解決する。解決できなければ null。探し方は Attachments.ResolveLink（docx の書き出し・WordPress と同じ）。</summary>
        public string ResolvePath(string target)
        {
            string fragment;
            return ResolvePath(target, out fragment);
        }

        /// <param name="fragment">「#」から後ろを、ページの中の場所（見出し・ページ）として使ったときの、その字（名前に「#」のあるファイルを丸ごとの名前で見つけたときは空）。</param>
        public string ResolvePath(string target, out string fragment)
        {
            fragment = string.Empty;
            if (string.IsNullOrEmpty(FilePath)) return null;
            return Attachments.ResolveLink(FilePath, target, out fragment);
        }

        // =====================================================================
        // 検索（SPEC 12章）
        // =====================================================================

        public Regex SearchRegex
        {
            get { return _search; }
        }

        /// <summary>検索欄の右に置く、小さな移動ボタン。</summary>
        private static Button CreateStepButton(string glyph, string hint)
        {
            var button = new Button();
            button.Content = glyph;
            button.ToolTip = hint;
            button.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");   // ファイラーのアイコンと同じ
            button.FontSize = 11;
            button.Padding = new Thickness(7, 0, 7, 0);
            button.Margin = new Thickness(1, 3, 1, 3);
            button.MinWidth = 22;

            var style = Application.Current != null
                ? Application.Current.Resources["ToolButton"] as Style
                : null;

            if (style != null) button.Style = style;

            return button;
        }

        /// <summary>
        /// 検索欄での Enter は次の当たりへ、Shift+Enter は前の当たりへ。
        /// 入力欄そのものの振る舞いなので、アプリ全体のショートカットとは別（SPEC 11章）。
        /// 続けて押せるよう、飛んだあともカーソルは検索欄に残す。
        /// </summary>
        private void OnSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;

            e.Handled = true;

            MoveToMatch(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1, true);
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            _searchClear.Visibility = _searchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Hidden;
            UpdateFavoriteButton();
            HighlightFavorite();

            _searchDelay.Stop();
            _searchDelay.Start();
        }

        private void ApplySearch()
        {
            var pattern = _searchBox.Text;

            if (string.IsNullOrEmpty(pattern))
            {
                _search = null;
                _searchBox.Foreground = Theme.Text;
            }
            else
            {
                try
                {
                    // 時間制限が無いと (a+)+b のような入力で画面が固まって戻らない。
                    _search = new Regex(pattern, RegexOptions.IgnoreCase,
                        TimeSpan.FromMilliseconds(100));
                    _searchBox.Foreground = Theme.Text;
                }
                catch (ArgumentException)
                {
                    // 打ちかけの正規表現。文字色で示すだけで当たりは出さない。
                    _search = null;
                    _searchBox.Foreground = Theme.InvalidInput;
                }
            }

            try
            {
                RecomputeMatches();
            }
            catch (RegexMatchTimeoutException)
            {
                // 破滅的なバックトラックを起こす式。当たりを出さずに打ち直してもらう。
                _matchOffsets.Clear();
                _matchLengths.Clear();
                _otherHits.Clear();
                _search = null;
                _searchBox.Foreground = Theme.InvalidInput;
            }

            // ほかのページは別に探す。時間切れになっても、このページの当たりは残し、ほかのページを出さないだけにする
            _appliedPattern = pattern ?? string.Empty;
            RecomputeOtherPages();

            _searchCount.Text = _search == null
                ? string.Empty
                : (_matchOffsets.Count == 0 ? "なし" : _matchOffsets.Count + " 件") + OtherCountText();

            RebuildResults();
            TextArea.TextView.Redraw();
        }

        // ---------------------------------------------------------------
        // 検索結果の一覧
        //
        // 打つたびに（150ms でまとめて）当たった行だけを並べ直す。クリックでその行の
        // 最初の当たりを選んで飛ぶ。一覧は検索欄が空になるまで出したままにするので、
        // 次々にクリックして見て回れる。
        // ---------------------------------------------------------------

        /// <summary>並べる行の上限。これを超えたら残りの行数だけ出す。</summary>
        private const int MaxResultRows = 300;

        /// <summary>検索欄の下の、一覧とお気に入りの欄の標準の高さ（2026-11-04。いつも出す）。2026-11-17 から下端をドラッグで変えられ、ダブルクリックでこの高さに戻る。</summary>
        public const double DefaultResultAreaHeight = 132;

        /// <summary>一覧の下の置換の段の高さ。</summary>
        private const double ReplaceRowHeight = 30;

        /// <summary>一覧とお気に入りの欄の、いちばん低い高さ（置換の段と、一覧が 1 行と少し見える）。</summary>
        public const double MinResultAreaHeight = 40 + ReplaceRowHeight;

        /// <summary>ドラッグで広げても本文に残す高さ。</summary>
        private const double MinBodyHeight = 80;

        /// <summary>一覧とお気に入りの欄の下端を動かし終えた・ダブルクリックで戻した。引数は新しい高さ。ほかのページにも配り、覚えるのは MainWindow。</summary>
        public event EventHandler<double> ResultAreaResized;

        /// <summary>下端（ステータスバー）に出してほしい知らせ（2026-11-22。置換の件数など）。</summary>
        public event EventHandler<string> StatusRequested;

        private double _gripStartHeight;

        /// <summary>一覧とお気に入りの欄と本文の間の帯の高さ（仕切りの幅と同じ）。</summary>
        private const double ResultGapHeight = 4;

        /// <summary>その帯の真ん中の線。つかめるところに来たら色を変える。</summary>
        private System.Windows.Shapes.Rectangle _resultLine;

        /// <summary>一覧とお気に入りの欄の高さを変える（低すぎる値は直す。画面に出ていれば、本文に高さを残す）。</summary>
        public void SetResultAreaHeight(double height)
        {
            if (double.IsNaN(height) || double.IsInfinity(height)) height = DefaultResultAreaHeight;

            // 画面に出ているときだけ上を抑える（出ていないページは大きさが 0 なので、覚えた値をそのまま使う）
            var frameHeight = _frame != null ? _frame.ActualHeight : 0;
            if (frameHeight > 0)
            {
                // 検索欄（32）・境界の帯・パンくず（24）・本文の残りを引いたもの
                var max = frameHeight - 32 - ResultGapHeight - 24 - MinBodyHeight;
                if (height > max) height = max;
            }
            if (height < MinResultAreaHeight) height = MinResultAreaHeight;

            height = Math.Round(height);
            if (_resultArea.Height != height) _resultArea.Height = height;
        }

        private System.Windows.Controls.Primitives.Thumb CreateResultGrip()
        {
            var factory = new FrameworkElementFactory(typeof(Border));
            factory.SetValue(Border.BackgroundProperty, Brushes.Transparent);

            var grip = new System.Windows.Controls.Primitives.Thumb();
            grip.Template = new ControlTemplate(typeof(System.Windows.Controls.Primitives.Thumb)) { VisualTree = factory };
            grip.Height = ResultGapHeight + 2;
            grip.VerticalAlignment = VerticalAlignment.Bottom;
            grip.Cursor = Cursors.SizeNS;
            grip.Focusable = false;
            grip.ToolTip = "ドラッグで高さを変える（ダブルクリックで標準の高さ）";

            // つかめるところに来たら、線をほかの仕切りと同じにする（色を変え、2px に）
            var accent = Application.Current != null ? Application.Current.TryFindResource("AccentBrush") as Brush : null;
            Action hot = () => { _resultLine.Fill = accent ?? Theme.Link; _resultLine.Height = 2; };
            Action cold = () => { _resultLine.Fill = Theme.Divider; _resultLine.Height = 1; };
            grip.MouseEnter += delegate { hot(); };
            grip.MouseLeave += delegate { if (!grip.IsDragging) cold(); };

            grip.DragStarted += delegate { _gripStartHeight = _resultArea.Height; };
            grip.DragDelta += (sender, e) => SetResultAreaHeight(_resultArea.Height + e.VerticalChange);
            grip.DragCompleted += delegate
            {
                if (!grip.IsMouseOver) cold();
                if (_resultArea.Height == _gripStartHeight) return;   // 押しただけ（ダブルクリックの1回目も）
                var handler = ResultAreaResized;
                if (handler != null) handler(this, _resultArea.Height);
            };

            grip.PreviewMouseLeftButtonDown += (sender, e) =>
            {
                if (e.ClickCount != 2) return;
                e.Handled = true;
                SetResultAreaHeight(DefaultResultAreaHeight);
                var handler = ResultAreaResized;
                if (handler != null) handler(this, _resultArea.Height);
            };
            return grip;
        }

        private void RebuildResults()
        {
            _resultList.Children.Clear();
            _selectedResult = null;

            if (_search == null || (_matchOffsets.Count == 0 && _otherHits.Count == 0))
            {
                _resultList.Children.Add(CreateHint(_searchBox.Text.Length == 0
                    ? "検索語を入れると、当たった行をここに出す（同じファイルのほかのページの当たりも、下に続けて出す）"
                    : _search == null ? "正規表現として読めない" : "当たりなし"));
                return;
            }

            var shown = 0;
            var total = 0;
            var i = 0;

            if (_matchOffsets.Count == 0) _resultList.Children.Add(CreateHint("このページは当たりなし"));

            // 当たりは文書の順に並んでいるので、同じ行のものをまとめて1行にする。
            while (i < _matchOffsets.Count)
            {
                var line = Document.GetLineByOffset(_matchOffsets[i]);
                var first = i;

                while (i < _matchOffsets.Count && _matchOffsets[i] <= line.EndOffset) i++;

                total++;
                if (shown >= MaxResultRows) continue;

                _resultList.Children.Add(CreateResultRow(line, first, i));
                shown++;
            }

            // 同じファイルのほかのページ（ファイルの中の順）。ページごとに題の段を置き、続けて当たった行
            foreach (var page in _otherHits)
            {
                total += page.Lines.Count;
                if (shown >= MaxResultRows) continue;

                _resultList.Children.Add(CreateOtherPageHeader(page));
                foreach (var hit in page.Lines)
                {
                    if (shown >= MaxResultRows) break;
                    var target = hit;
                    _resultList.Children.Add(CreateResultRowCore(hit.LineNumber, hit.Source, hit.Columns, hit.Lengths,
                        row => OpenOtherResult(row, page.PageId, target.LineNumber)));
                    shown++;
                }
            }

            if (total > shown)
            {
                var more = new TextBlock();
                more.Text = "ほか " + (total - shown) + " 行。検索語を足して絞り込んでください。";
                more.Foreground = Theme.Muted;
                more.FontSize = 12;
                more.Margin = new Thickness(14, 2, 8, 2);
                _resultList.Children.Add(more);
            }

        }

        private static TextBlock CreateHint(string text)
        {
            var hint = new TextBlock();
            hint.Text = text;
            hint.Foreground = Theme.MarkerFaint;
            hint.FontSize = 12;
            hint.Margin = new Thickness(14, 2, 8, 2);
            hint.TextWrapping = TextWrapping.Wrap;
            return hint;
        }

        // --- パンくず（2026-11-04） -----------------------------------

        /// <summary>
        /// カーソルのある見出しと、その親の見出しを「1章 › 1.2 › 手順」と並べる。押すとその見出しへ移る。
        /// 見出しより前にいるときは何も出さない（段の高さは残し、本文が上下しないようにする）。
        /// </summary>
        private void UpdateBreadcrumb()
        {
            if (!_breadcrumb.IsVisible) return;

            var snapshot = GetOutline();
            var chain = new List<OutlineHeading>();
            var level = int.MaxValue;
            for (var i = snapshot.CurrentIndex; i >= 0; i--)
            {
                var entry = snapshot.Entries[i];
                if (entry.Level >= level) continue;
                chain.Insert(0, entry);
                level = entry.Level;
                if (level <= 1) break;
            }

            var key = string.Join("\n", chain.Select(entry => entry.Line + ":" + entry.Text));
            if (key == _breadcrumbKey) return;
            _breadcrumbKey = key;

            _breadcrumb.Children.Clear();
            for (var i = 0; i < chain.Count; i++)
            {
                if (i > 0)
                {
                    var separator = new TextBlock();
                    separator.Text = "›";
                    separator.FontSize = 12;
                    separator.Foreground = Theme.MarkerFaint;
                    separator.Margin = new Thickness(6, 0, 6, 0);
                    separator.VerticalAlignment = VerticalAlignment.Center;
                    _breadcrumb.Children.Add(separator);
                }

                _breadcrumb.Children.Add(CreateBreadcrumbItem(chain[i], i == chain.Count - 1));
            }
        }

        private TextBlock CreateBreadcrumbItem(OutlineHeading entry, bool last)
        {
            var normal = last ? Theme.Text : Theme.Muted;

            var item = new TextBlock();
            item.Text = entry.Text.Length > 0 ? HeadingText.Display(entry.Text) : "(無題の見出し)";
            item.FontSize = 12;
            item.Foreground = normal;
            item.MaxWidth = 260;
            item.TextTrimming = TextTrimming.CharacterEllipsis;
            item.VerticalAlignment = VerticalAlignment.Center;
            item.Cursor = Cursors.Hand;
            item.ToolTip = item.Text;

            item.MouseEnter += delegate
            {
                item.Foreground = Theme.Heading;
                item.TextDecorations = TextDecorations.Underline;
            };
            item.MouseLeave += delegate
            {
                item.Foreground = normal;
                item.TextDecorations = null;
            };

            var text = entry.Text;
            var hint = entry.Line;
            item.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;

                // 出したあとに上の行が増減していても、押した時点の見出しから同じ名前で一番近いものへ移る。
                var entries = GetOutline().Entries;
                OutlineHeading target = null;
                foreach (var candidate in entries)
                {
                    if (candidate.Text != text) continue;
                    if (target == null || Math.Abs(candidate.Line - hint) < Math.Abs(target.Line - hint)) target = candidate;
                }

                if (target != null) GoToLine(target.Line);
                Focus();
            };

            return item;
        }

        // --- お気に入り（2026-11-04） ---------------------------------

        /// <summary>このファイルのお気に入り。ファイルが無ければ null。</summary>
        private List<string> Favorites
        {
            get { return SearchFavoritesSource == null ? null : SearchFavoritesSource(); }
        }

        /// <summary>同じファイルのほかのページでお気に入りが変わったとき（MainWindow から）。</summary>
        public void RefreshSearchFavorites()
        {
            RebuildFavorites();
        }

        private void FavoritesEdited()
        {
            var handler = SearchFavoritesEdited;
            if (handler != null) handler(this, EventArgs.Empty);
            RebuildFavorites();
        }

        /// <summary>お気に入りの欄を並べ直す。押すとその検索語で探す。行にマウスを載せると × が出て、外せる。</summary>
        private void RebuildFavorites()
        {
            _favoriteList.Children.Clear();
            UpdateFavoriteButton();

            var list = Favorites;
            if (list == null || list.Count == 0)
            {
                _favoriteList.Children.Add(CreateHint(list == null
                    ? "ファイルを保存すると、検索語をお気に入りに足せる"
                    : "検索欄の ☆ で、このファイルの検索語をお気に入りに足せる"));
                return;
            }

            foreach (var item in list.ToList()) _favoriteList.Children.Add(CreateFavoriteRow(item));
            HighlightFavorite();
        }

        private Border CreateFavoriteRow(string pattern)
        {
            var text = new TextBlock();
            text.Text = pattern;
            text.Foreground = Theme.Text;
            text.FontSize = 13;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.VerticalAlignment = VerticalAlignment.Center;

            var remove = CreateStepButton("\uE711", "お気に入りから外す");
            remove.Margin = new Thickness(4, 0, 0, 0);
            remove.Height = 20;
            remove.Visibility = Visibility.Hidden;
            remove.Click += delegate
            {
                var list = Favorites;
                if (list != null && list.Remove(pattern)) FavoritesEdited();
            };
            DockPanel.SetDock(remove, Dock.Right);

            var content = new DockPanel();
            content.Children.Add(remove);
            content.Children.Add(text);

            var row = new Border();
            row.Padding = new Thickness(12, 1, 6, 1);
            row.Background = Brushes.Transparent;
            row.Cursor = Cursors.Hand;
            row.Child = content;
            row.Tag = pattern;
            row.ToolTip = pattern;

            row.MouseEnter += delegate
            {
                remove.Visibility = Visibility.Visible;
                if (_searchBox.Text != pattern) row.Background = ResourceBrush("HoverFill");
            };

            row.MouseLeave += delegate
            {
                remove.Visibility = Visibility.Hidden;
                if (_searchBox.Text != pattern) row.Background = Brushes.Transparent;
            };

            row.MouseLeftButtonUp += delegate
            {
                _searchBox.Text = pattern;
                _searchBox.CaretIndex = pattern.Length;
                _searchBox.Focus();
            };

            return row;
        }

        /// <summary>今の検索語と同じお気に入りに印を付ける。</summary>
        private void HighlightFavorite()
        {
            foreach (var child in _favoriteList.Children)
            {
                var row = child as Border;
                if (row == null || !(row.Tag is string)) continue;
                row.Background = (string)row.Tag == _searchBox.Text ? ResourceBrush("SelectionFill") : Brushes.Transparent;
            }
        }

        /// <summary>☆ を、今の検索語がお気に入りにあれば塗りつぶし（押すと外す）、無ければ枠だけ（押すと足す）にする。</summary>
        private void UpdateFavoriteButton()
        {
            var text = _searchBox.Text;
            var list = Favorites;
            var saved = text.Length > 0 && list != null && list.Contains(text);
            _favoriteButton.Content = saved ? "\uE735" : "\uE734";
            _favoriteButton.ToolTip = saved ? "この検索語をお気に入りから外す" : "この検索語をお気に入りに足す";
            _favoriteButton.IsEnabled = text.Length > 0 && list != null;
        }

        /// <summary>
        /// 一覧の1行。[行番号] [行の文字（当たりに地色）]。
        /// 先頭の空白は詰め、当たりが右に遠い長い行は手前を … で省く。
        /// </summary>
        private Border CreateResultRow(DocumentLine line, int from, int to)
        {
            var columns = new List<int>();
            var lengths = new List<int>();
            for (var k = from; k < to; k++)
            {
                columns.Add(_matchOffsets[k] - line.Offset);
                lengths.Add(_matchLengths[k]);
            }
            return CreateResultRowCore(line.LineNumber, Document.GetText(line.Offset, line.Length), columns, lengths, row => OpenResult(row, from));
        }

        /// <summary>一覧の1行。行番号と、当たりに地色を敷いたその行の文字。押すと open（このページの行も、ほかのページの行も同じ形）。</summary>
        private Border CreateResultRowCore(int lineNumber, string source, IList<int> columns, IList<int> lengths, Action<Border> open)
        {
            var lead = 0;
            while (lead < source.Length && char.IsWhiteSpace(source[lead])) lead++;

            var firstColumn = columns[0];
            var start = firstColumn - lead > 30 ? firstColumn - 20 : lead;

            var text = new TextBlock();
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.VerticalAlignment = VerticalAlignment.Center;

            if (start > lead)
            {
                var ellipsis = new System.Windows.Documents.Run("…");
                ellipsis.Foreground = Theme.Muted;
                text.Inlines.Add(ellipsis);
            }

            var position = start;

            for (var k = 0; k < columns.Count; k++)
            {
                var column = columns[k];
                var length = Math.Min(lengths[k], source.Length - column);
                if (column < position || length <= 0) continue;

                if (column > position)
                    text.Inlines.Add(new System.Windows.Documents.Run(source.Substring(position, column - position)));

                var hit = new System.Windows.Documents.Run(source.Substring(column, length));
                hit.Background = Theme.SearchHit;
                text.Inlines.Add(hit);

                position = column + length;
            }

            if (position < source.Length)
                text.Inlines.Add(new System.Windows.Documents.Run(source.Substring(position)));

            var number = new TextBlock();
            number.Text = lineNumber.ToString();
            number.Foreground = Theme.LineNumber;
            number.FontSize = 12;
            number.Width = 34;
            number.TextAlignment = TextAlignment.Right;
            number.Margin = new Thickness(0, 0, 10, 0);
            number.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(number, Dock.Left);

            var content = new DockPanel();
            content.Children.Add(number);
            content.Children.Add(text);

            var row = new Border();
            row.Padding = new Thickness(6, 2, 8, 2);
            row.Background = Brushes.Transparent;
            row.Cursor = Cursors.Hand;
            row.Child = content;

            row.MouseEnter += delegate
            {
                if (row != _selectedResult) row.Background = ResourceBrush("HoverFill");
            };

            row.MouseLeave += delegate
            {
                if (row != _selectedResult) row.Background = Brushes.Transparent;
            };

            row.MouseLeftButtonUp += delegate { open(row); };

            return row;
        }

        // ---------------------------------------------------------------
        // 同じファイルのほかのページの当たり（2026-11-24。SPEC 12章「ほかのページ」）
        //
        // 一覧に出すだけ。↑↓・置換・本文の地色は今までどおりこのページだけ（置換をほかのページへ広げると、Ctrl+Z がページごとなので戻せなくなるため。利用者の判断）。
        // 押すと OtherPageResultRequested で知らせ、受け手（MainWindow）がそのページをルートからのリンクの連鎖どおりに開いて、その行へ移る。
        // ---------------------------------------------------------------

        private sealed class OtherPageHits
        {
            public string PageId;
            public string Title;
            public readonly List<OtherPageLine> Lines = new List<OtherPageLine>();
        }

        private sealed class OtherPageLine
        {
            public int LineNumber;   // そのページの中の行番号（1 から）
            public string Source;
            public readonly List<int> Columns = new List<int>();
            public readonly List<int> Lengths = new List<int>();
        }

        /// <summary>ほかのページの当たりを押した。受け手がそのページを開き、Line の行の当たりへ移る（ShowSearchHitOnLine）。</summary>
        public sealed class OtherPageResult : EventArgs
        {
            public string PageId;
            public int Line;
            public string Pattern;
        }

        public event EventHandler<OtherPageResult> OtherPageResultRequested;

        private sealed class OtherPageCache
        {
            public string Text;
            public string Pattern;
            public OtherPageHits Hits;   // 当たりが無ければ null
        }

        /// <summary>
        /// 同じファイルのほかのページを、このページと同じ照合（行ごと・大文字小文字を区別しない・空の当たりは数えない）で探す。読み取り専用・消えたページでは探さない。
        /// 中身と検索語が前と同じページは、前の結果を使う。時間切れ（1回 100ms）になったら、ほかのページは出さない（このページの当たりはそのまま）。
        /// </summary>
        private void RecomputeOtherPages()
        {
            _otherHits.Clear();
            if (_search == null || _owner == null || IsLost || !_owner.Contains(_pageId))
            {
                _otherCache.Clear();
                return;
            }

            var pattern = _search.ToString();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var page in _owner.Pages)
                {
                    if (string.Equals(page.Id, _pageId, StringComparison.Ordinal)) continue;
                    seen.Add(page.Id);

                    var text = page.Text ?? string.Empty;
                    OtherPageCache cached;
                    if (!_otherCache.TryGetValue(page.Id, out cached) || !ReferenceEquals(cached.Text, text) && cached.Text != text || cached.Pattern != pattern)
                    {
                        cached = new OtherPageCache { Text = text, Pattern = pattern, Hits = MatchOtherPage(page.Id, text) };
                        _otherCache[page.Id] = cached;
                    }
                    if (cached.Hits != null) _otherHits.Add(cached.Hits);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                _otherHits.Clear();
                _otherCache.Clear();
                return;
            }

            foreach (var gone in _otherCache.Keys.Where(id => !seen.Contains(id)).ToList()) _otherCache.Remove(gone);
        }

        private OtherPageHits MatchOtherPage(string pageId, string text)
        {
            var lines = text.Split('\n');
            OtherPageHits hits = null;
            for (var i = 0; i < lines.Length; i++)
            {
                var source = lines[i].TrimEnd('\r');
                OtherPageLine hit = null;
                foreach (Match match in _search.Matches(source))
                {
                    if (match.Length == 0) continue;
                    if (hit == null) hit = new OtherPageLine { LineNumber = i + 1, Source = source };
                    hit.Columns.Add(match.Index);
                    hit.Lengths.Add(match.Length);
                }
                if (hit == null) continue;
                if (hits == null) hits = new OtherPageHits { PageId = pageId, Title = OtherPageTitle(pageId, lines) };
                hits.Lines.Add(hit);
            }
            return hits;
        }

        /// <summary>ページの題（Title に近い形: 文字のある最初の行。見出しの # は外す）。</summary>
        private string OtherPageTitle(string pageId, string[] lines)
        {
            foreach (var line in lines)
            {
                var text = HeadingText.Display(line.Trim().TrimStart('#').Trim());
                if (text.Length > 0) return text;
            }
            if (pageId == PageDocument.RootId && FilePath != null) return Path.GetFileNameWithoutExtension(FilePath);
            return "無題";
        }

        private string OtherCountText()
        {
            var count = _otherHits.Sum(page => page.Lines.Sum(line => line.Columns.Count));
            return count == 0 ? string.Empty : "（ほかのページ " + count + " 件）";
        }

        private UIElement CreateOtherPageHeader(OtherPageHits page)
        {
            var title = new TextBlock();
            title.Text = (page.PageId == PageDocument.RootId ? "ルートのページ" : "ページ") + "「" + page.Title + "」";
            title.Foreground = Theme.Muted;
            title.FontSize = 12;
            title.FontWeight = FontWeights.SemiBold;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.Margin = new Thickness(14, 6, 8, 2);
            title.ToolTip = "同じファイルのほかのページ。押した行のページを開いて移る（置換はこのページだけ）";
            return title;
        }

        private void OpenOtherResult(Border row, string pageId, int line)
        {
            if (_selectedResult != null) _selectedResult.Background = Brushes.Transparent;
            _selectedResult = row;
            row.Background = ResourceBrush("SelectionFill");

            var handler = OtherPageResultRequested;
            if (handler != null) handler(this, new OtherPageResult { PageId = pageId, Line = line, Pattern = _appliedPattern });
        }

        /// <summary>
        /// ほかのページの一覧から移ってきた: その行の最初の当たりを選ぶ（検索欄は受け手が先に合わせる）。
        /// 一覧を作ったあとで書き換わり、行が無い・当たらないときは、行があればその行の頭へ、無ければ何もしない。
        /// </summary>
        public void ShowSearchHitOnLine(int lineNumber, string pattern)
        {
            if (lineNumber < 1 || lineNumber > Document.LineCount) return;

            var line = Document.GetLineByNumber(lineNumber);
            var source = Document.GetText(line.Offset, line.Length);
            try
            {
                var regex = new Regex(pattern ?? string.Empty, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                foreach (Match match in regex.Matches(source))
                {
                    if (match.Length == 0) continue;
                    Select(line.Offset + match.Index, match.Length);
                    ScrollTo(lineNumber, 0);
                    Focus();
                    return;
                }
            }
            catch (ArgumentException) { }
            catch (RegexMatchTimeoutException) { }

            GoToLine(lineNumber);
        }

        /// <summary>
        /// その行の最初の当たりを選んで飛ぶ。フォーカスは本文へ渡すので、そのまま書き直せる。
        /// 一覧は出したまま、選んだ行に印を付ける。
        /// </summary>
        private void OpenResult(Border row, int index)
        {
            // 本文を書き換えると当たりは捨てて数え直す。古い一覧から飛ばない。
            if (index >= _matchOffsets.Count)
            {
                ApplySearch();
                return;
            }

            var offset = _matchOffsets[index];
            var length = _matchLengths[index];

            if (offset + length > Document.TextLength)
            {
                ApplySearch();
                return;
            }

            if (_selectedResult != null) _selectedResult.Background = Brushes.Transparent;
            _selectedResult = row;
            row.Background = ResourceBrush("SelectionFill");

            Select(offset, length);
            ScrollTo(Document.GetLineByOffset(offset).LineNumber, 0);
            Focus();

            _searchCount.Text = (index + 1) + " / " + _matchOffsets.Count;
        }

        private static Brush ResourceBrush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Transparent;
        }

        /// <summary>
        /// 検索の当たりを全部、置換の欄の文字に置き換える（2026-11-22。SPEC 12章）。照合は検索と同じ（行ごと・大文字小文字を区別しない・空の当たりは数えない）。
        /// 置き換えの中身は SearchReplace（画面に依らない。tools/replace-fuzz で確かめる）。変わる所の最初から最後までを1度の Replace で入れ替えるので、
        /// 元に戻すは1回で全部戻る（部分解析にも1つの変更として渡る）。
        /// 置き換えたら本文にフォーカスを移す（Ctrl+Z がそのまま本文の元に戻すになる。置換の欄に残すと、欄の文字の元に戻すになっていた）。
        /// 同じ検索語・置き換える文字で、本文がそのあと変わっていなければ、もう1度は置き換えない（PC→PC端末 を2度押して PC端末端末 にしない）。
        /// </summary>
        private void ReplaceAll()
        {
            if (IsReadOnly) return;
            _searchDelay.Stop();
            ApplySearch();   // 打ったばかりの検索語にも合わせる

            var key = _searchBox.Text + "\0" + _replaceBox.Text;
            if (key == _lastReplaceKey && _replaceJustDone)
            {
                Focus();   // 欄に残すと、Ctrl+Z が欄の文字の元に戻すになる
                Status("置換: この置換はもう済んでいます（もう1度置き換えるなら、本文を直すか Ctrl+Z で戻してから）");
                return;
            }
            if (_search == null || _matchOffsets.Count == 0)
            {
                Status(_search == null ? "置換: 検索語が無いか、正規表現として読めません" : "置換: 当たりがありません");
                return;
            }

            var replacement = _replaceBox.Text;
            var refused = SearchReplace.Refuse(replacement);
            if (refused != null)
            {
                Status("置換: " + refused);
                return;
            }

            SearchReplace.Plan plan;
            try
            {
                plan = SearchReplace.Make(Document.Text, _search, replacement);
            }
            catch (RegexMatchTimeoutException)
            {
                Status("置換: 正規表現の照合に時間がかかりすぎるので、やめました");
                return;
            }
            catch (ArgumentException ex)
            {
                Status("置換: 置き換える文字を読めません（" + ex.Message + "）");
                return;
            }

            if (!plan.Changes)
            {
                Status("置換: " + plan.Count + " 件当たりましたが、置き換えても同じ文字です");
                return;
            }

            // 置き換える前に確かめる（2026-11-22。利用者）。一覧は 300 行までで長い行は切れ、リンク先など見えにくい所も置き換わり、
            // ページを移ると Ctrl+Z で戻せなくなるので、件数と行数、はじめの何行かの前と後を見せる。既定は「いいえ」。
            if (!ConfirmReplace(plan, replacement))
            {
                Status("置換: やめました");
                _replaceBox.Focus();
                return;
            }

            var caretLine = TextArea.Caret.Line;
            var caretColumn = TextArea.Caret.Column;
            TextArea.ClearSelection();
            Document.Replace(plan.Offset, plan.Length, plan.Text);

            // カーソルは同じ行・桁へ（置き換えた範囲の中にあると、範囲の端へ飛ばされるため）。改行は変わらないので行の数は同じ。
            // 絵文字（サロゲートの対）の真ん中に来たら、1つ前へ（そこで打つと字が割れる）。
            var back = Document.GetLineByNumber(Math.Min(caretLine, Document.LineCount));
            var caret = back.Offset + Math.Max(0, Math.Min(caretColumn - 1, back.Length));
            if (caret > back.Offset && caret < Document.TextLength && char.IsLowSurrogate(Document.GetCharAt(caret))
                && char.IsHighSurrogate(Document.GetCharAt(caret - 1))) caret--;
            CaretOffset = caret;

            _lastReplaceKey = key;
            _replaceJustDone = true;   // Replace の中の OnDocumentChanged で下りたあとに立てる
            Status("置換: " + plan.Count + " 件を置き換えました（Ctrl+Z で戻せます）");
            Focus();
        }

        /// <summary>置換の確かめの問い。「はい」なら true。</summary>
        private bool ConfirmReplace(SearchReplace.Plan plan, string replacement)
        {
            var text = new StringBuilder();
            text.Append("このページの ").Append(plan.Count).Append(" 件（").Append(plan.Lines).Append(" 行）を置き換えます。").AppendLine();
            text.Append("検索: ").Append(Clip(_searchBox.Text, 60)).AppendLine();
            text.Append("置換: ").Append(replacement.Length == 0 ? "（空。当たりを消す）" : Clip(replacement, 60)).AppendLine();
            text.AppendLine();
            foreach (var sample in plan.Samples)
            {
                text.Append(sample.Line).Append(" 行目").AppendLine();
                text.Append("  前: ").Append(Clip(sample.Before.Trim(), 70)).AppendLine();
                text.Append("  後: ").Append(Clip(sample.After.Trim(), 70)).AppendLine();
            }
            if (plan.Lines > plan.Samples.Count) text.Append("ほか ").Append(plan.Lines - plan.Samples.Count).Append(" 行").AppendLine();
            text.AppendLine();
            text.Append("リンクの URL・ID の中の当たりも置き換わります。");
            if (_otherHits.Count > 0) text.Append("一覧に出ている、ほかのページの当たりは置き換えません。");
            text.Append("ほかのページへ移ると、Ctrl+Z では戻せなくなります。").AppendLine();
            text.Append("置き換えますか？");

            var answer = Tsuzuri.Views.Dialog.Show(Window.GetWindow(this), text.ToString(), "置換",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            return answer == MessageBoxResult.Yes;
        }

        private static string Clip(string text, int max)
        {
            if (text.Length <= max) return text;
            var cut = max;
            if (char.IsHighSurrogate(text[cut - 1])) cut--;   // 絵文字を割らない
            return text.Substring(0, cut) + "…";
        }

        private void Status(string message)
        {
            var handler = StatusRequested;
            if (handler != null) handler(this, message);
        }

        /// <summary>
        /// 照合は文書全体に対して行う。件数を出すにも移動するにも全体が要るため。
        ///
        /// ただし Markdown の解析のために全行のテキストをすでに保持しているので、
        /// それを舐めるだけで済み、新たな文字列の確保は起きない。
        /// 行ごとの照合なので、行をまたぐ正規表現は当たらない。
        /// </summary>
        private void RecomputeMatches()
        {
            _matchOffsets.Clear();
            _matchLengths.Clear();

            if (_search == null) return;

            var lines = Model.Lines;

            for (var i = 0; i < lines.Length; i++)
            {
                var matches = _search.Matches(lines[i].Source);
                if (matches.Count == 0) continue;

                var lineOffset = Document.GetLineByNumber(i + 1).Offset;

                foreach (Match match in matches)
                {
                    if (match.Length == 0) continue;   // a* のような空一致は拾わない

                    _matchOffsets.Add(lineOffset + match.Index);
                    _matchLengths.Add(match.Length);
                }
            }
        }

        /// <summary>
        /// 前後の当たりへ飛ぶ。端まで行ったら反対側へ回り込む。
        /// keepSearchFocus が真なら、検索欄にカーソルを残して続けて押せるようにする。
        /// </summary>
        private void MoveToMatch(int direction, bool keepSearchFocus)
        {
            // 数え直しが追いついていなければ、待たずにここで済ませる。
            if (_search != null && _matchOffsets.Count == 0)
            {
                _searchDelay.Stop();
                ApplySearch();
            }

            if (_matchOffsets.Count == 0)
            {
                GiveFocus(keepSearchFocus);
                return;
            }

            var target = -1;

            if (direction > 0)
            {
                var from = CaretOffset;

                for (var i = 0; i < _matchOffsets.Count; i++)
                {
                    if (_matchOffsets[i] <= from) continue;
                    target = i;
                    break;
                }

                if (target < 0) target = 0;
            }
            else
            {
                // 今いる当たりの先頭より前を探す。そうしないと同じ場所に留まる。
                var from = SelectionLength > 0 ? SelectionStart : CaretOffset;

                for (var i = _matchOffsets.Count - 1; i >= 0; i--)
                {
                    if (_matchOffsets[i] >= from) continue;
                    target = i;
                    break;
                }

                if (target < 0) target = _matchOffsets.Count - 1;
            }

            var offset = _matchOffsets[target];
            var length = _matchLengths[target];

            // 数え直しが追いついていない可能性があるので、文書と突き合わせてから飛ぶ。
            if (offset < 0 || offset + length > Document.TextLength)
            {
                ApplySearch();
                return;
            }

            Select(offset, length);
            ScrollTo(Document.GetLineByOffset(offset).LineNumber, 0);

            GiveFocus(keepSearchFocus);

            _searchCount.Text = (target + 1) + " / " + _matchOffsets.Count;
        }

        /// <summary>検索欄にキーボードを移す（Ctrl+F。2026-11-10）。前の検索語は全部選んでおき、打てばそのまま置き換わる。</summary>
        public void FocusSearchBox()
        {
            _searchBox.Focus();
            _searchBox.SelectAll();
        }

        private void GiveFocus(bool toSearchBox)
        {
            if (toSearchBox) _searchBox.Focus();
            else Focus();
        }

        // =====================================================================
        // アウトライン（SPEC 7章）
        // =====================================================================

        /// <summary>
        /// 見出しの一覧は本文が変わるまで使い回す。
        /// キャレットが動くたびに全行を走査しないための切り分け。
        /// </summary>
        private List<OutlineHeading> EnsureOutline()
        {
            var model = Model;
            if (_outline != null) return _outline;

            _outline = model.Headings();
            return _outline;
        }

        public OutlineSnapshot GetOutline()
        {
            var entries = EnsureOutline();
            var caretLine = TextArea.Caret.Line;

            // 見出しは行番号の昇順に並んでいるので、直近の見出しは二分探索で足りる。
            var current = -1;
            var low = 0;
            var high = entries.Count - 1;

            while (low <= high)
            {
                var middle = (low + high) / 2;

                if (entries[middle].Line <= caretLine)
                {
                    current = middle;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return new OutlineSnapshot(entries, current);
        }

        // =====================================================================
        // スタックの出し入れ（SPEC 6章）
        //
        // ページはパネルから外されると表示位置を失うため、外す直前に覚えて
        // 戻ってきたら復元する。サブページから戻ったとき、飛んだ場所に戻すため。
        // =====================================================================

        public void CaptureViewState()
        {
            _savedCaret = CaretOffset;
            _savedScroll = VerticalOffset;
        }

        public void RestoreViewState()
        {
            if (_savedCaret < 0) return;

            var caret = _savedCaret;
            var scroll = _savedScroll;

            // レイアウトが終わってからでないとスクロール位置が効かない。
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (caret <= Document.TextLength) CaretOffset = caret;
                ScrollToVerticalOffset(scroll);
            }), DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 同じページの中の見出しを指す anchor を探す。見つかればその行番号、無ければ -1。
        /// HTML のページ内リンクと同じで、飛ぶだけ。ページは増えない。
        /// </summary>
        public int FindHeading(string anchor)
        {
            if (string.IsNullOrEmpty(anchor)) return -1;

            var wanted = NormalizeAnchor(anchor);
            if (wanted.Length == 0) return -1;

            foreach (var heading in GetOutline().Entries)
            {
                if (NormalizeAnchor(HeadingText.Display(heading.Text)) == wanted) return heading.Line;
            }

            return -1;
        }

        /// <summary>
        /// 見出しの文字列が anchor に当たるか（FindHeading と同じ突き合わせ）。ほかのページ・ほかの文書の見出しを探すときに使う。
        /// 見出しがリンク（`## [予定](#p3)`）なら、見えている名前（予定）で比べる（2026-11-02。リンクのコピーは見えている名前で書くため）。
        /// </summary>
        public static bool AnchorMatches(string headingText, string anchor)
        {
            if (string.IsNullOrEmpty(anchor) || string.IsNullOrEmpty(headingText)) return false;

            var wanted = NormalizeAnchor(anchor);
            return wanted.Length > 0 && NormalizeAnchor(HeadingText.Display(headingText)) == wanted;
        }

        /// <summary>
        /// 見出しの文字列と anchor を突き合わせるための正規化。
        /// `## My Section` を `#my-section` で引けるようにしつつ、
        /// 日本語の見出しはそのまま名前で引けるようにする。
        /// </summary>
        private static string NormalizeAnchor(string text)
        {
            return text.Trim().Replace(' ', '-').Replace('\t', '-').ToLowerInvariant();
        }

        /// <summary>
        /// その行へカーソルを置いて見えるところまでスクロールする。フォーカスは渡さない（開いた直後の行を生ソースにしないため）。
        /// 行が無ければ何もしない（先頭のまま）。ファイルを開き直して前の位置に戻すときに使う（SPEC 4章）。
        /// </summary>
        public void ShowLine(int lineNumber)
        {
            if (lineNumber < 1 || lineNumber > Document.LineCount) return;

            CaretOffset = Document.GetLineByNumber(lineNumber).Offset;
            ScrollToLine(lineNumber);
        }

        public void GoToLine(int lineNumber)
        {
            if (lineNumber < 1 || lineNumber > Document.LineCount) return;

            var line = Document.GetLineByNumber(lineNumber);
            CaretOffset = line.Offset;
            ScrollToLine(lineNumber);
            Focus();
        }

        // =====================================================================
        // リンクのクリック（SPEC 5章）
        // =====================================================================

        private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 単クリックで修飾キー無しのときだけ開く。
            // 無条件に奪うと、ダブルクリックの単語選択も Shift+クリックの選択伸ばしも
            // できなくなり、リンクを含む文字列を編集できなくなる。
            if (e.ClickCount != 1) return;
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (IsInTable(e.OriginalSource)) return;   // 表の中のリンクは開かない。押すと表エディタを開く（表の部品が受け持つ）

            // 画像はリンクと同じく開く。カーソルのある行でも、画像は編集する文字ではない。
            var link = ImageLinkOf(e.OriginalSource) ?? HitTestLink(e.GetPosition(this));
            if (link == null) return;

            e.Handled = true;

            var point = e.GetPosition(this);

            // 戻ってきたときにこのリンクの位置にいられるよう、カーソルを置いておく。
            var position = GetPositionFromPoint(point);
            if (position != null)
            {
                var line = Document.GetLineByNumber(position.Value.Line);
                CaretOffset = line.Offset + link.Start;
            }

            var handler = LinkActivated;
            if (handler != null) handler(this, new LinkActivatedEventArgs(link));
        }

        /// <summary>
        /// ダブルクリックは単語ではなく段落を選ぶ。段落は空行（空白だけの行も含む）で挟まれた範囲。
        /// AvalonEdit の単語選択は記号で切れるので、日本語の文では半端な所で止まる。
        /// 空行の上でダブルクリックしたときは既定の動きに任せる。
        /// </summary>
        private void OnParagraphDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount != 2) return;
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (ImageLinkOf(e.OriginalSource) != null) return;
            if (IsInTable(e.OriginalSource)) return;

            var position = GetPositionFromPoint(e.GetPosition(this));
            if (position == null) return;

            var line = Document.GetLineByNumber(position.Value.Line);
            if (IsBlankLine(line)) return;

            var first = line;
            while (first.PreviousLine != null && !IsBlankLine(first.PreviousLine)) first = first.PreviousLine;

            var last = line;
            while (last.NextLine != null && !IsBlankLine(last.NextLine)) last = last.NextLine;

            e.Handled = true;
            Select(first.Offset, last.EndOffset - first.Offset);
            TextArea.Focus();
        }

        private bool IsBlankLine(DocumentLine line)
        {
            return Document.GetText(line.Offset, line.Length).Trim().Length == 0;
        }

        private void OnTextViewMouseMove(object sender, MouseEventArgs e)
        {
            var point = e.GetPosition(this);
            var over = ImageLinkOf(e.OriginalSource) != null || HitTestLink(point) != null;

            if (over) TextArea.TextView.Cursor = Cursors.Hand;
            else if (e.LeftButton == MouseButtonState.Released && IsOverSelection(point)) TextArea.TextView.Cursor = Cursors.SizeAll;
            else TextArea.TextView.Cursor = null;
        }

        /// <summary>
        /// その座標が選択範囲の文字の上か。掴んでドラッグすれば動かせる場所を、カーソルで見せる。
        /// 行末より右の空白は文字の上ではない（そこから押すと選択し直しになる）。
        /// </summary>
        private bool IsOverSelection(Point point)
        {
            var selection = TextArea.Selection;
            if (selection == null || selection.IsEmpty) return false;

            var textView = TextArea.TextView;
            var local = TranslatePoint(point, textView);
            if (local.X < 0 || local.Y < 0) return false;

            var visualY = local.Y + textView.VerticalOffset;
            var visualLine = textView.GetVisualLineFromVisualTop(visualY);
            if (visualLine == null) return false;

            var textLine = visualLine.GetTextLineByVisualYPosition(visualY);
            if (textLine == null) return false;
            if (local.X + textView.HorizontalOffset > textLine.WidthIncludingTrailingWhitespace) return false;

            var position = GetPositionFromPoint(point);
            if (position == null) return false;

            var offset = Document.GetOffset(position.Value.Location);
            foreach (var segment in selection.Segments)
            {
                if (offset >= segment.StartOffset && offset < segment.EndOffset) return true;
            }

            return false;
        }

        /// <summary>行の下に出した画像の上なら、その画像を指すリンク。</summary>
        private static LinkSpan ImageLinkOf(object source)
        {
            var element = source as FrameworkElement;
            return element == null ? null : element.Tag as LinkSpan;
        }

        /// <summary>
        /// その座標にリンクがあるか。無ければ null。
        ///
        /// 座標から文字位置を求める処理は、行末より右をクリックすると
        /// 一番近い文字に吸い付く。そのままだと行末がリンクの行で、
        /// 右の空白をクリックしただけで飛んでしまうので、
        /// 先に「本当に文字の上か」を座標で確かめる。
        /// </summary>
        private LinkSpan HitTestLink(Point point)
        {
            var textView = TextArea.TextView;
            if (textView == null) return null;

            var local = TranslatePoint(point, textView);

            // 行番号欄や左余白の上では何もしない。
            if (local.X < 0 || local.Y < 0) return null;

            var visualY = local.Y + textView.VerticalOffset;
            var visualX = local.X + textView.HorizontalOffset;

            var visualLine = textView.GetVisualLineFromVisualTop(visualY);
            if (visualLine == null) return null;

            var textLine = visualLine.GetTextLineByVisualYPosition(visualY);
            if (textLine == null) return null;

            // 行末より右の空白は、文字の上ではない。
            if (visualX > textLine.WidthIncludingTrailingWhitespace) return null;

            var lineNumber = visualLine.FirstDocumentLine.LineNumber;

            // 生ソースを見せている行は編集中。リンクではなくテキストとして扱う。
            if (IsLive(lineNumber)) return null;

            var info = GetLineInfo(lineNumber);
            if (info == null || info.Kind == LineKind.Code) return null;

            var scan = GetInline(lineNumber);
            if (scan == null) return null;

            var position = GetPositionFromPoint(point);
            if (position == null) return null;

            var line = Document.GetLineByNumber(lineNumber);
            var column = Document.GetOffset(position.Value.Location) - line.Offset;

            foreach (var link in scan.Links)
            {
                if (column >= link.Start && column < link.Start + link.Length) return link;
            }

            return null;
        }

        // =====================================================================
        // 差し込み
        // =====================================================================

        /// <summary>
        /// カーソル位置にテキストを差し込む（SPEC 9章）。
        /// ドロップでもここに入れる。落とした座標ではなく、あらかじめ置いた
        /// カーソルの位置に入るほうが狙いを定めやすいため。
        /// </summary>
        public void InsertAtCaret(string text)
        {
            if (IsReadOnly) return;   // 行き先の無いページには書かない

            // 選択を残したまま挿すと、次の1打鍵で選択ごと挿した分まで消える。
            TextArea.ClearSelection();

            var offset = CaretOffset;
            if (offset < 0 || offset > Document.TextLength) offset = Document.TextLength;

            Document.Insert(offset, text);
            CaretOffset = offset + text.Length;
            Focus();
        }

        /// <summary>サブページへのリンクを差し込む（SPEC 5章）。</summary>
        public void InsertPageLink(string label, string target)
        {
            var inserted = "[" + label + "](" + target + ")";

            // 矩形選択では SelectionStart / SelectionLength が「選択の外接範囲」になり、
            // 選んでいない列や行まで含んだ1本の連続範囲を返す。
            // それを置換すると、選択していない本文が消える。置換は単純な選択のときだけ。
            if (!IsSimpleSelection())
            {
                InsertAtCaret(inserted);
                return;
            }

            var start = SelectionStart;

            Document.Replace(start, SelectionLength, inserted);
            TextArea.ClearSelection();

            CaretOffset = start + inserted.Length;
            Focus();
        }

        /// <summary>ひと続きの範囲を選んでいるか。矩形選択や複数範囲なら false。</summary>
        private bool IsSimpleSelection()
        {
            var selection = TextArea.Selection;
            if (selection == null || selection.IsEmpty) return false;
            if (selection is RectangleSelection) return false;

            var count = 0;
            foreach (var segment in selection.Segments)
            {
                count++;
                if (count > 1) return false;
            }

            return count == 1;
        }

        /// <summary>選択範囲を置き換える。矩形選択などのときは何もしない。</summary>
        public void ReplaceSelectionWith(string text)
        {
            if (IsReadOnly || !IsSimpleSelection()) return;

            var start = SelectionStart;

            Document.Replace(start, SelectionLength, text);
            TextArea.ClearSelection();

            CaretOffset = start + text.Length;
            Focus();
        }

        /// <summary>
        /// 文書の一部を置き換える。切り出したページを本文に戻すときに使う。
        /// also は置き換えと同じ1回の操作として元に戻す・やり直す、文書の外の変更（ページの削除など）。
        /// 分けておくと、元に戻したときにリンクだけが戻り、指す先のページが無くなる。
        /// 置き換えられなければ false で、also も実行しない。
        /// </summary>
        public bool ReplaceRange(int offset, int length, string text, Action also, Action undoAlso)
        {
            // 行き先の無いページには書かない（Document への直接の書き込みは IsReadOnly では止まらない）。
            if (IsReadOnly) return false;
            if (offset < 0 || length < 0 || offset + length > Document.TextLength) return false;

            Document.UndoStack.StartUndoGroup();
            try
            {
                Document.Replace(offset, length, text);

                if (also != null)
                {
                    also();
                    Document.UndoStack.Push(new ExternalChange(undoAlso, also));
                }
            }
            finally
            {
                Document.UndoStack.EndUndoGroup();
            }

            TextArea.ClearSelection();

            CaretOffset = offset + text.Length;
            Focus();
            return true;
        }

        /// <summary>元に戻す履歴に載せる、文書の外の変更。</summary>
        private sealed class ExternalChange : IUndoableOperation
        {
            private readonly Action _undo;
            private readonly Action _redo;

            public ExternalChange(Action undo, Action redo)
            {
                _undo = undo;
                _redo = redo;
            }

            public void Undo()
            {
                if (_undo != null) _undo();
            }

            public void Redo()
            {
                if (_redo != null) _redo();
            }
        }

        /// <summary>選択している文字列。矩形選択などのときは空を返す。</summary>
        public string SimpleSelectedText
        {
            get { return IsSimpleSelection() ? SelectedText : string.Empty; }
        }

        // =====================================================================
        // 字下げの中にカーソルを置かない（SPEC 8.4）
        //
        // 字下げは文書上0文字なので、行頭の文書位置は「字下げの前（行の一番左）」と
        // 「後」の2か所に描ける。AvalonEdit は行の一番左を必ず止まれる位置として扱うため、
        // Backspace・Home・字下げの上のクリックで、カーソルが一番左へ行ってしまう。
        // 文書上は同じ位置なので打てば正しい位置に入るが、見た目がずれるので後ろへ戻す。
        // =====================================================================

        /// <summary>次のカーソル移動だけは、字下げの前に置いたままにする（← で前の行へ移るため）。</summary>
        private bool _allowBeforeIndent;

        /// <summary>この行の行頭に、文字数0の字下げがあるか（行頭の記号を消していない行）。</summary>
        private bool HasBareIndent(int lineNumber)
        {
            var info = GetLineInfo(lineNumber);
            if (info == null || info.Depth <= 0) return false;

            var ranges = GetHiddenRanges(lineNumber);
            if (ranges != null)
            {
                foreach (var range in ranges)
                {
                    if (range.Start == 0) return false;   // 記号と字下げが1つの要素になっている
                }
            }

            return true;
        }

        /// <summary>カーソルを戻している最中。戻したことでもう一度呼ばれても、何もしない。</summary>
        private bool _fixingCaret;

        private void KeepCaretOutOfIndent(object sender, EventArgs e)
        {
            if (_fixingCaret) return;

            if (_allowBeforeIndent)
            {
                _allowBeforeIndent = false;
                return;
            }

            var caret = TextArea.Caret;
            if (caret.Column != 1 || caret.VisualColumn != 0) return;
            if (!HasBareIndent(caret.Line)) return;

            // 字下げの後ろが、カーソルの止まれる位置であることを確かめる。行頭が結合文字
            // （後から付ける濁点など）だと止まれず、AvalonEdit が一番左へ押し戻す。
            // そこへまた戻すと押し合いが終わらず、捕まえられない形で落ちる。
            var visualLine = TextArea.TextView.GetVisualLine(caret.Line);
            if (visualLine == null) return;

            var stop = visualLine.GetNextCaretPosition(0, System.Windows.Documents.LogicalDirection.Forward,
                CaretPositioningMode.Normal, false);
            if (stop != 1) return;

            _fixingCaret = true;
            try
            {
                // 表示上の列 1 = 字下げの後ろ。文書上の位置は変わらない。
                caret.Position = new TextViewPosition(caret.Line, 1, 1);
            }
            finally
            {
                _fixingCaret = false;
            }
        }

        /// <summary>
        /// 行頭（字下げの後ろ）で ← を押したら前の行の末尾へ、Backspace なら前の行とつなげる。
        /// 字下げの後ろからだと、AvalonEdit はまず同じ位置の一番左へ動かす（Backspace は
        /// そこまでの0文字を消す）だけなので、それを上の処理が戻すと何も起きなくなる。
        /// 先に一番左へ置いてから、キーを通す。Shift+← の選択も同じ経路で前の行へ伸びる。
        /// </summary>
        private void OnIndentKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Left && e.Key != Key.Back) return;

            // 選択があれば Backspace は選択を消すだけなので、手を出さない。
            if (e.Key == Key.Back && !TextArea.Selection.IsEmpty) return;

            // 1行目では前の行が無く ← は何もしないので、一番左に置いたままになってしまう。
            var caret = TextArea.Caret;
            if (caret.Line <= 1 || caret.Column != 1 || caret.VisualColumn == 0) return;
            if (!HasBareIndent(caret.Line)) return;

            _allowBeforeIndent = true;
            caret.Position = new TextViewPosition(caret.Line, 1, 0);
        }

        /// <summary>行頭の印（見出し・引用・箇条書き・番号・チェックボックス）。見出しに変えるときに外す。</summary>
        private static readonly Regex LineOpener = new Regex(
            @"^[ \t]*(?:>[ \t]*)*(?:#{1,6}(?:[ \t]+|$)|(?:[-*+]|\d+[.)])[ \t]+(?:\[[ xX]\][ \t]+)?)?", RegexOptions.Compiled);

        /// <summary>
        /// Ctrl+Enter で、今の行を上の節と同じレベルの見出しにする（2026-10-25）。Ctrl+Shift+Enter なら1段下のレベル（最大 6）。
        /// 同じレベルの見出しを続けて書くことが多く、毎回 ## を打つ手間を省くため。
        /// レベルは、今の行より上で一番近い見出しと同じ（無ければ 1）。今の行は見出しに変えるので数えない。
        /// ・空の行なら、その行を「## 」にしてキャレットを後ろに置く
        /// ・文字のある行なら、行頭の印（見出しの #・箇条書き・引用）を「## 」に付け替える。リンクの行もそのまま見出しになる
        ///   （[カーテン](#p3) → ## [カーテン](#p3)）。キャレットは行末に置く
        /// 元に戻すは1回。コードの中・表の行・区切り線・下線式の見出しの行では何もしない。
        /// </summary>
        private void OnSiblingHeadingKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || IsReadOnly || IsPlain) return;   // テキストファイルに見出しは無い

            var deeper = Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift);
            if (!deeper && Keyboard.Modifiers != ModifierKeys.Control) return;

            var number = TextArea.Caret.Line;
            var current = GetLineInfo(number);
            var kind = current.Kind;
            if (kind == LineKind.Code || kind == LineKind.Fence || kind == LineKind.Table) return;

            e.Handled = true;

            var line = Document.GetLineByNumber(number);
            var text = Document.GetText(line);

            // 下線式の見出し（=== / --- の上の行）は # を付けると下線が残って形が崩れるので、変えない。
            if (kind == LineKind.Setext || kind == LineKind.Rule || current.ContinuesHeading
                || (kind == LineKind.Heading && !HeadingOpener.IsMatch(text))) return;

            var level = 1;
            for (var n = number - 1; n >= 1; n--)
            {
                var info = GetLineInfo(n);
                if (info.Kind != LineKind.Heading || info.ContinuesHeading) continue;

                level = Math.Max(1, Math.Min(6, info.Level));
                if (deeper) level = Math.Min(6, level + 1);
                break;
            }

            var marker = new string('#', level) + " ";

            TextArea.ClearSelection();

            var opener = LineOpener.Match(text).Length;
            if (text.Substring(opener).Trim().Length == 0)
            {
                Document.Replace(line.Offset, line.Length, marker);
                CaretOffset = line.Offset + marker.Length;
            }
            else
            {
                Document.Replace(line.Offset, opener, marker);
                CaretOffset = Document.GetLineByNumber(number).EndOffset;
            }

            FollowCaret();
        }
    }
}
