using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DrawingEditor
{
    /// <summary>
    /// 図エディタの画面（SPEC 8.4.3）。一番上の段に 保存・終了 と道具（選ぶ・直線・四角・丸・文字・寸法）と削除、
    /// 真ん中に描く面（DrawingCanvas）、右に選んだ図形の寸法の欄（mm）とボード（書き出す範囲）の大きさの欄。見た目は表エディタ・本体と同じ紺。
    ///
    /// 本体の画面の中に重ねて出す部品（2026-11-23。前は本体と同じ位置・大きさの別の窓で、閉じるまで本体を触れなかった）。
    /// 本体のアウトラインと本文を覆い、右の AI の欄は見えたまま使える。保存は本体に頼み（Saving）、書けたら閉じる（Finished）。
    /// 開いている間に図のファイルがほかで（AI の欄の Claude など）書き換わったら、本体が Reload で読み込ませる（元に戻すの1段になる）。
    /// </summary>
    public sealed class DrawingEditorView : UserControl
    {
        private static readonly Brush Chrome = Make(0x19, 0x23, 0x39);
        private static readonly Brush Sidebar = Make(0x16, 0x1E, 0x32);
        private static readonly Brush Page = Make(0x10, 0x18, 0x27);
        private static readonly Brush Text = Make(0xDD, 0xDF, 0xE4);
        private static readonly Brush Muted = Make(0x93, 0x97, 0x9F);
        private static readonly Brush HeaderText = Make(0xB3, 0xB6, 0xBC);
        private static readonly Brush InputBorder = Make(0x3A, 0x42, 0x55);
        private static readonly Brush Active = Make(0x2C, 0x34, 0x46);
        private static readonly Brush Divider = Make(0x31, 0x38, 0x4A);

        private readonly DrawingCanvas _canvas;
        private readonly Dictionary<Tool, Button> _tools = new Dictionary<Tool, Button>();
        private Button _delete;
        private readonly TextBlock _boardLabel = new TextBlock();
        private readonly TextBlock _boardNote = new TextBlock();
        private TextBox _boardWidth;
        private TextBox _boardHeight;
        private readonly TextBlock _panelTitle = new TextBlock();
        private readonly StackPanel _fields = new StackPanel();
        private readonly Dictionary<string, TextBox> _fieldBoxes = new Dictionary<string, TextBox>();

        // 数値の欄ごとの「打った値を入れる」処理（2026-10-27）。保存・閉じる前に、打ちかけの値を入れるため（CommitFields）。
        private readonly Dictionary<TextBox, Action> _commits = new Dictionary<TextBox, Action>();

        // 塗りの色見本（四角・丸を選んでいるときだけ出す）。枠の色で今の色を示す。
        private readonly List<KeyValuePair<string, Border>> _swatches = new List<KeyValuePair<string, Border>>();

        // 実線・点線と矢印の選ぶボタン（2026-11-07）。押した見た目を、選んでいる図形に合わせて付け直す処理。
        private readonly List<Action> _choiceUpdates = new List<Action>();

        private readonly string _opened;
        private bool _finished;

        /// <summary>
        /// 保存するとき（「保存」・Ctrl+S・閉じるときに「はい」）。本体が図を書き、書けたら true（図エディタを閉じる）。
        /// 書けなければ false（本体が知らせる。図エディタは開いたままで、描いた図をなくさない）。
        /// </summary>
        public Func<DrawingResult, bool> Saving;

        /// <summary>閉じた（保存した・保存せずに閉じた）。本体はこのあと図エディタを外す。保存したかは WasSaved。</summary>
        public event EventHandler Finished;

        /// <summary>
        /// 「カーソル位置に挿入」（2026-12-07。新しい図だけ）。本体が図を文書の添付フォルダに書き、カーソルの位置にリンクを入れられたら true（この図を閉じる）。
        /// 入れられなければ false（本体が知らせる。図は開いたまま）。
        /// </summary>
        public Func<DrawingResult, bool> Inserting;

        private Button _save;
        private Button _insert;
        private bool _unplaced;

        /// <summary>
        /// まだ文書に入れていない新しい図か（2026-12-07。利用者の判断: 図は図エディタで作り、「カーソル位置に挿入」で文書に入れる）。
        /// true なら「保存」の代わりに「カーソル位置に挿入」を出し、閉じるときは「捨てるか」を尋ねる。
        /// </summary>
        public bool Unplaced
        {
            get { return _unplaced; }
            set
            {
                _unplaced = value;
                _save.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
                _insert.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>保存して閉じたか。</summary>
        public bool WasSaved { get; private set; }

        /// <summary>
        /// 図エディタを作る。新しい版の図エディタで描いた図（版が新しい・この版の知らない図形がある）は開かず、null を返して refusal にわけを書く（2026-10-27）。
        /// この版で保存すると、知らない図形がファイルから消えてしまうため。
        /// </summary>
        /// <param name="json">描き直す図（.json の中身）。新しく描くなら null。</param>
        public static DrawingEditorView Create(string json, out string refusal)
        {
            return Create(json, null, out refusal);
        }

        /// <param name="folder">図のファイル（.json）のあるフォルダ（file だけの画像の相対パスの元。2026-12-13）。</param>
        public static DrawingEditorView Create(string json, string folder, out string refusal)
        {
            var file = (json == null ? null : DrawingFile.Read(json)) ?? new DrawingFile();
            refusal = Refusal(file);
            if (refusal != null) return null;
            var warning = ImageWarning(file, folder);
            return new DrawingEditorView(file) { ImageProblem = warning };
        }

        /// <summary>
        /// file だけの画像（AI が書いた画像の場所）を読んで入れる。読めない画像があれば、そのわけ（開く・読み込むのは止めない。その画像は枠だけで描かれ、
        /// 保存しても file のまま残るので、ファイルを戻せば次に開いたときに入る。2026-12-13 のレビュー: 前は開かず、利用者が直す手が無かった）。
        /// </summary>
        private static string ImageWarning(DrawingFile file, string folder)
        {
            var problems = file.HasPendingImages ? file.EmbedImages(folder) : new System.Collections.Generic.List<string>();
            var notes = new System.Collections.Generic.List<string>();
            if (problems.Count > 0)
                notes.Add("図の中の画像を読めませんでした（枠だけで出しています。画像のファイルを戻すか、.json の file を直すと、次に開いたときに入ります）: " + string.Join(" / ", problems));
            var broken = file.BrokenImages();
            if (broken.Count > 0) notes.Add("中身の読めない画像があります（枠だけで出しています）: " + string.Join(" / ", broken));
            if (file.ImagesDropped > 0) notes.Add("中身も file も無い画像の図形 " + file.ImagesDropped + " 個は、入れていません");
            if (file.TableProblems.Count > 0) notes.Add("表のセルの一部を読めませんでした（読めた分だけ出しています）: " + string.Join(" / ", file.TableProblems));
            return notes.Count == 0 ? null : string.Join("。", notes);
        }

        /// <summary>開いた・読み込んだときに、読めなかった画像のわけ（無ければ null）。本体が知らせに出す。</summary>
        public string ImageProblem { get; private set; }

        /// <summary>この版で開けない図なら、そのわけ。開けるなら null。</summary>
        private static string Refusal(DrawingFile file)
        {
            if (file.Version <= DrawingFile.SupportedVersion && file.Dropped == 0) return null;
            return "この図は、新しい版の図エディタで描かれています"
                + (file.Dropped > 0 ? "（この版では描けない図形が " + file.Dropped + " 個あります）" : string.Empty) + "。"
                + Environment.NewLine + "この版で保存すると図の一部が消えてしまうため、開きません。新しい版のエディタで開いてください。"
                + Environment.NewLine + "図のファイルは変えていません。";
        }

        private DrawingEditorView(DrawingFile file)
        {
            Focusable = false;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Background = Chrome;
            Foreground = Text;
            FontFamily = new FontFamily("Yu Gothic UI");
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            _canvas = new DrawingCanvas(file.Shapes, file.Board, file.Unit);
            _canvas.ToolChanged += delegate { UpdateTools(); };
            _canvas.CellsChanged += delegate { UpdateFields(); };
            _canvas.BoardChanged += delegate { UpdateBoard(); };
            _canvas.SelectionChanged += delegate
            {
                BuildFields();
                _delete.IsEnabled = _canvas.HasSelection;
            };
            _canvas.ShapesChanged += delegate { UpdateFields(); };

            var dock = new DockPanel();
            dock.LastChildFill = true;
            dock.Children.Add(CreateToolbar());
            dock.Children.Add(CreatePanel());
            dock.Children.Add(_canvas);
            Content = dock;

            _opened = Serialize();

            PreviewKeyDown += OnPreviewKeyDown;
            var loaded = false;
            Loaded += delegate
            {
                // 画面のタブを切り替えて戻ったときにも来る。合わせ直すのは初めの1回だけ（拡大・選んだ図形をそのままにする）
                if (loaded) return;
                loaded = true;
                _canvas.FitToContent();
                _delete.IsEnabled = _canvas.HasSelection;
                UpdateTools();
                UpdateBoard();
                BuildFields();
                _canvas.Focus();
            };
        }

        // =====================================================================
        // 本体から使うもの（2026-11-23）
        // =====================================================================

        /// <summary>描く面へキーを移す（本体が図エディタを出したとき・前に戻したとき）。</summary>
        public void FocusCanvas()
        {
            _canvas.Focus();
        }

        /// <summary>開いたときから変えたか（打ちかけの欄の値・文字も入れてから比べる）。</summary>
        public bool IsModified
        {
            get
            {
                CommitFields();
                _canvas.CommitText();
                return Serialize() != _opened;
            }
        }

        /// <summary>今の図の .json の中身（打ちかけの欄の値・文字も入れてから）。AI に渡す前に、本体がファイルに書くため。</summary>
        public string CurrentJson()
        {
            CommitFields();
            _canvas.CommitText();
            return Serialize();
        }

        /// <summary>今の図の画像。作れなければ（大きすぎる等）投げる。</summary>
        public byte[] RenderCurrentPng()
        {
            return Renderer.RenderPng(new List<Shape>(_canvas.Shapes), _canvas.Board, _canvas.Unit, VisualTreeHelper.GetDpi(this).DpiScaleX);
        }

        /// <summary>選んでいる表のセルの範囲（"B2" か "B2:D4"。2026-12-14）。表のセルを選んでいなければ null。表は SelectedIds の 1 つ。</summary>
        public string SelectedCells
        {
            get { return _canvas.CellSelectionName; }
        }

        /// <summary>選んでいる図形の id（並びの順）。</summary>
        public IList<string> SelectedIds
        {
            get { return _canvas.SelectedShapes.Select(shape => shape.Id).Where(id => !string.IsNullOrEmpty(id)).ToList(); }
        }

        /// <summary>図形の数。</summary>
        public int ShapeCount
        {
            get { return _canvas.Shapes.Count; }
        }

        /// <summary>
        /// ほかで（AI など）書き換わった図を読み込む。元に戻すの1段になる（Ctrl+Z で読み込む前の図に戻る）。
        /// 読めない・この版で開けない図なら false にして error にわけを書き、今の図はそのまま。
        /// </summary>
        public bool Reload(string json, out string error)
        {
            return Reload(json, null, out error);
        }

        /// <param name="folder">図のファイル（.json）のあるフォルダ（file だけの画像の相対パスの元。2026-12-13）。</param>
        public bool Reload(string json, string folder, out string error)
        {
            var file = DrawingFile.Read(json);
            if (file == null)
            {
                error = "図エディタの図として読めません";
                return false;
            }
            error = Refusal(file);
            if (error != null) return false;
            ImageProblem = ImageWarning(file, folder);

            CommitFields();
            _canvas.CommitText();
            _canvas.ReplaceAll(file.Shapes, file.Board, file.Unit);
            UpdateBoard();
            BuildFields();
            _delete.IsEnabled = _canvas.HasSelection;
            return true;
        }

        /// <summary>
        /// 閉じる（「閉じる」のボタンと同じ。本体の画面を閉じるときにも呼ぶ）。変えていれば保存するかを尋ねる。
        /// 閉じたら true（Finished が来る）。「キャンセル」・保存できなかったときは false で、開いたまま。
        /// </summary>
        public bool TryClose()
        {
            if (_finished) return true;

            CommitFields();   // 右の欄に打ちかけの値も、変えたものに数える（2026-10-27）
            _canvas.CommitText();
            if (Serialize() == _opened)   // 何も変えていない
            {
                Finish(false);
                return true;
            }

            if (_unplaced)   // まだ文書に入れていない新しい図（保存する先が無いので、捨てるかだけを尋ねる。2026-12-07）
            {
                if (Ask("この図は、まだ文書に入れていません。捨てて閉じますか？" + Environment.NewLine + "（文書に入れるには「カーソル位置に挿入」）",
                        MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                    return _finished;
                if (_finished) return true;   // 尋ねている間に本体が閉じた（Abandon）
                Finish(false);
                return true;
            }

            var answer = Ask("変更を保存しますか？", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (_finished) return true;   // 尋ねている間に本体が閉じた（メールを書く画面を閉じたなど。2026-12-07 の安定性のレビュー）
            if (answer == MessageBoxResult.Cancel) return false;
            if (answer == MessageBoxResult.No)
            {
                Finish(false);
                return true;
            }

            return SaveAndFinish();
        }

        /// <summary>尋ねずに閉じる（保存しない。本体が、図の置き場を片付けるときに使う。2026-12-07）。</summary>
        public void Abandon()
        {
            if (!_finished) Finish(false);
        }

        private void Finish(bool saved)
        {
            _finished = true;
            WasSaved = saved;
            var handler = Finished;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>
        /// 尋ねるダイアログ（本体が入れる。2026-12-07 の安定性のレビュー）。本体のダイアログは ShowDialog で、アプリのどの窓も止める
        /// （MessageBox は親の窓しか止めず、尋ねている間にほかの窓から図を閉じる・メールを閉じるなどができ、閉じかけの窓を閉じ直して落ちた）。無ければ MessageBox。
        /// </summary>
        public static Func<Window, string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult, MessageBoxResult> Asker;

        /// <summary>尋ねている最中か（本体は、その間に図を読み込み直さない）。</summary>
        public bool IsAsking { get; private set; }

        private MessageBoxResult Ask(string message, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult otherwise)
        {
            var owner = Window.GetWindow(this);
            IsAsking = true;
            try
            {
                if (Asker != null) return Asker(owner, message, "図エディタ", buttons, image, otherwise);
                return owner != null
                    ? MessageBox.Show(owner, message, "図エディタ", buttons, image, otherwise)
                    : MessageBox.Show(message, "図エディタ", buttons, image, otherwise);
            }
            finally
            {
                IsAsking = false;
            }
        }

        private string Serialize()
        {
            return new DrawingFile { Shapes = new List<Shape>(_canvas.Shapes), Board = _canvas.Board, Unit = _canvas.Unit }.Write();
        }

        // =====================================================================
        // 一番上の段
        // =====================================================================

        private UIElement CreateToolbar()
        {
            var row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.Margin = new Thickness(8, 0, 8, 0);
            row.VerticalAlignment = VerticalAlignment.Center;

            // Alt の字は付けない（2026-11-23。本体の画面の中に出すので、本体の「保存(_S)」「終了(_X)」とぶつかる）
            _save = CreateButton("保存 (Ctrl+S)", "Ctrl+S。図を保存して閉じる（本文の図も描き直す）");
            _save.Click += delegate { Save(); };
            row.Children.Add(_save);

            // 新しい図だけ（2026-12-07）: 文書の添付フォルダに書き、最後にカーソルを置いた本文の位置にリンクを入れて、この図を閉じる
            _insert = CreateButton("カーソル位置に挿入", "最後にカーソルを置いた本文（文書か、メールを書く画面）のカーソルの位置に、この図を入れる。図はその文書の添付フォルダに置き、この図は閉じる");
            _insert.Click += delegate { Insert(); };
            _insert.Visibility = Visibility.Collapsed;
            row.Children.Add(_insert);

            var close = CreateButton("閉じる", "この図を閉じる。変えていれば、保存するかを聞く（保存しなければ、AI が書き換えた分も開く前の図に戻す。新しい図なら、捨てるかを聞く）");
            close.Click += delegate { TryClose(); };
            row.Children.Add(close);

            row.Children.Add(Gap());

            // 道具は1文字のキーでも選べる（2026-10-18）。描いても道具はそのまま。Esc か V で「選ぶ」に戻る。
            AddTool(row, Tool.Select, "選ぶ (V)", "V か Esc。図形を選ぶ・動かす・大きさを変える");
            AddTool(row, Tool.Line, "直線 (L)", "L。押して始点、押して終点（ドラッグでも）。いつも 22.5° ごと、Shift で自由な角度");
            AddTool(row, Tool.Rect, "四角 (R)", "R。押して角、押して反対の角（ドラッグでも）。Shift で正方形");
            AddTool(row, Tool.Ellipse, "丸 (C)", "C。押して角、押して反対の角（ドラッグでも）。Shift で正円");
            AddTool(row, Tool.Text, "文字 (T)", "T。押した所に置いて打つ。Esc か Ctrl+Enter で決める。ダブルクリックで打ち直す");
            AddTool(row, Tool.Dimension, "寸法 (D)", "D。測る2点を押す（ドラッグでも）。図形の端・中点・交点に吸い付く。Shift で水平・垂直");

            // 表を置く（2026-12-14）。押すと、面の真ん中に 3 列 × 3 行の表が入り、左上のセルを選んだ状態になる。
            var table = CreateButton("表", "表を置く（3 列 × 3 行）。表は、ドラッグで動かし、押すとセルを選ぶ（そのまま打つと字が入る。F2 かダブルクリックで打ち直す。Tab で右へ、Enter で下へ）。\n"
                + "行・列は、表の右と下の「+」で足す（最後のセルで Tab を押しても行が足される）。途中に足す・消すのは、右の欄で。\n"
                + "列の幅・行の高さは、セルを選んでいる間に、表の中の境をドラッグ。塗り・文字の色・罫線・結合は、セルを選んで右の欄で。Esc でセルの選択をやめる");
            table.Click += delegate
            {
                _canvas.InsertTable();
                _canvas.Focus();
            };
            row.Children.Add(table);

            row.Children.Add(Gap());

            // 選んでいる図形を消す（Delete キーと同じ。2026-10-18）。何も選んでいなければ押せない。
            _delete = CreateButton("削除 (Del)", "Delete。選んでいる図形を消す。表のセルを選んでいれば、その字を消す（Ctrl+Z で戻せる）");
            _delete.Click += delegate
            {
                _canvas.DeleteSelected();
                _canvas.Focus();
            };
            row.Children.Add(_delete);

            // 右端はボードの大きさ（拡大の率は出さない。2026-10-18）。大きさは右の欄で変える。
            _boardLabel.Foreground = Muted;
            _boardLabel.FontSize = 12;
            _boardLabel.VerticalAlignment = VerticalAlignment.Center;
            _boardLabel.Margin = new Thickness(0, 0, 14, 0);
            _boardLabel.ToolTip = "ボード（書き出す範囲）の大きさ。右の欄で変える。\nホイールで拡大・縮小、真ん中のボタンのドラッグで動かす（Shift+ホイールで左右、Ctrl+ホイールで上下）";
            DockPanel.SetDock(_boardLabel, Dock.Right);

            var inner = new DockPanel();
            inner.LastChildFill = true;
            inner.Children.Add(_boardLabel);
            inner.Children.Add(row);

            var bar = new Border();
            bar.Height = 40;
            bar.Background = Chrome;
            bar.Child = inner;
            DockPanel.SetDock(bar, Dock.Top);
            return bar;
        }

        private void AddTool(Panel row, Tool tool, string text, string tip)
        {
            var button = CreateButton(text, tip);
            button.Click += delegate
            {
                _canvas.CurrentTool = tool;
                _canvas.Focus();
            };
            _tools[tool] = button;
            row.Children.Add(button);
        }

        /// <summary>今の道具のボタンを、押した見た目（少し明るい地）にする。</summary>
        private void UpdateTools()
        {
            foreach (var pair in _tools) pair.Value.Background = pair.Key == _canvas.CurrentTool ? Active : Brushes.Transparent;
        }

        /// <summary>ボードの大きさの表示と欄を合わせる。</summary>
        private void UpdateBoard()
        {
            var board = _canvas.Board;
            _boardLabel.Text = "ボード " + Format(board.Width) + " × " + Format(board.Height) + " mm";

            if (_boardWidth != null && !_boardWidth.IsKeyboardFocusWithin) ShowValue(_boardWidth, board.Width);
            if (_boardHeight != null && !_boardHeight.IsKeyboardFocusWithin) ShowValue(_boardHeight, board.Height);

            // 本文・Word に入れるときの倍率（ボードの幅 ÷ 160）。
            var ratio = board.Width / Geometry.OutputWidth;
            _boardNote.Text = "本文・Word には幅 " + Format(Geometry.OutputWidth) + "mm で入る（"
                + (Math.Abs(ratio - 1) < 1e-9 ? "そのままの大きさ" : ratio > 1 ? "1/" + Format(ratio) + " に縮める" : Format(1 / ratio) + " 倍に広げる")
                + "）。文字・線の大きさは、ボードを変えても変わらない（何も描いていない間は、ボードに合わせて変わる）";
        }

        private static UIElement Gap()
        {
            var gap = new Border();
            gap.Width = 1;
            gap.Height = 16;
            gap.Margin = new Thickness(8, 0, 10, 0);
            gap.Background = Divider;
            gap.VerticalAlignment = VerticalAlignment.Center;
            return gap;
        }

        private static Button CreateButton(string text, string tip)
        {
            var button = new Button();
            button.Content = text;
            button.ToolTip = tip;
            button.FontSize = 13;
            button.Focusable = false;   // キーはいつも描く面で受ける

            // 本体と同じプロセスで開くので、本体のボタンの形（App.xaml の ToolButton）をそのまま使う。
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) button.Style = style;
            else button.Foreground = Text;

            return button;
        }

        // =====================================================================
        // 右の欄（選んだ図形の寸法）
        // =====================================================================

        private UIElement CreatePanel()
        {
            _panelTitle.FontSize = 12;
            _panelTitle.FontWeight = FontWeights.SemiBold;
            _panelTitle.Foreground = HeaderText;
            _panelTitle.TextWrapping = TextWrapping.Wrap;
            _panelTitle.Margin = new Thickness(0, 0, 0, 12);

            var note = new TextBlock();
            note.Text = "寸法は mm。打って Enter で入る";
            note.FontSize = 11;
            note.Foreground = Muted;
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 14, 0, 0);

            // ボード（書き出す範囲）の大きさ。いつも出しておく。
            var boardTitle = new TextBlock();
            boardTitle.Text = "ボード（書き出す範囲）";
            boardTitle.FontSize = 12;
            boardTitle.FontWeight = FontWeights.SemiBold;
            boardTitle.Foreground = HeaderText;
            boardTitle.Margin = new Thickness(0, 0, 0, 12);

            _boardWidth = CreateNumberBox(() => _canvas.Board.Width, value => _canvas.SetBoardSize(value, _canvas.Board.Height));
            _boardHeight = CreateNumberBox(() => _canvas.Board.Height, value => _canvas.SetBoardSize(_canvas.Board.Width, value));

            _boardNote.FontSize = 11;
            _boardNote.Foreground = Muted;
            _boardNote.TextWrapping = TextWrapping.Wrap;
            _boardNote.Margin = new Thickness(0, 4, 0, 0);

            var boardSection = new StackPanel();
            boardSection.Children.Add(boardTitle);
            boardSection.Children.Add(FieldRow("幅", _boardWidth));
            boardSection.Children.Add(FieldRow("高さ", _boardHeight));
            boardSection.Children.Add(_boardNote);

            var line = new Border();
            line.Height = 1;
            line.Background = Divider;
            line.Margin = new Thickness(0, 16, 0, 16);

            var stack = new StackPanel();
            stack.Children.Add(_panelTitle);
            stack.Children.Add(_fields);
            stack.Children.Add(note);
            stack.Children.Add(line);
            stack.Children.Add(boardSection);

            var panel = new Border();
            panel.Width = 218;
            panel.Background = Sidebar;
            panel.BorderBrush = Divider;
            panel.BorderThickness = new Thickness(1, 0, 0, 0);
            panel.Padding = new Thickness(16, 16, 8, 16);
            var scroll = new ScrollViewer();   // 表のセルの欄は長いので、低い窓では送れるように（2026-12-14）
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Focusable = false;
            stack.Margin = new Thickness(0, 0, 8, 0);
            scroll.Content = stack;
            panel.Child = scroll;
            DockPanel.SetDock(panel, Dock.Right);
            return panel;
        }

        /// <summary>選んだ図形が変わったら、欄を作り直す。</summary>
        private void BuildFields()
        {
            _panelTitle.Text = _canvas.SelectionTitle;

            // 前の欄は捨てる。外したあとに届く LostKeyboardFocus で、前の図形向けに打った値を、新しく選んだ図形に入れないよう、打った字を「出していた字」にしておく。
            foreach (var old in _fieldBoxes.Values)
            {
                old.Tag = old.Text;
                _commits.Remove(old);
            }

            _fields.Children.Clear();
            _fieldBoxes.Clear();

            foreach (var field in _canvas.Fields())
            {
                var key = field.Key;
                var box = CreateNumberBox(() => FieldValue(key), value => Apply(key, value));
                ShowValue(box, field.Value);
                _fieldBoxes[key] = box;
                _fields.Children.Add(FieldRow(field.Label, box));
            }

            _swatches.Clear();
            _choiceUpdates.Clear();
            if (_canvas.CanDash)
            {
                _fields.Children.Add(ChoiceRow("線", new[]
                {
                    new KeyValuePair<string, bool>("実線", false),
                    new KeyValuePair<string, bool>("点線", true),
                }, dash => _canvas.SelectionDash == dash, dash => _canvas.SetDash(dash)));
            }
            if (_canvas.CanArrow)
            {
                // 0 なし・1 終点・2 始点・3 両方（DrawingCanvas.SelectionArrow）。
                _fields.Children.Add(ChoiceRow("矢印", new[]
                {
                    new KeyValuePair<string, int>("なし", 0),
                    new KeyValuePair<string, int>("終点", 1),
                    new KeyValuePair<string, int>("始点", 2),
                    new KeyValuePair<string, int>("両方", 3),
                }, arrow => _canvas.SelectionArrow == arrow, arrow => _canvas.SetArrow(arrow)));
            }
            if (_canvas.CanFill) _fields.Children.Add(FillRow());
            if (_canvas.HasCellSelection) BuildCellRows();
            else if (_canvas.HasTableSelection) _fields.Children.Add(TableHint());
            UpdateSwatches();
        }

        /// <summary>表を選んでいて、セルは選んでいないときの案内。</summary>
        private UIElement TableHint()
        {
            var hint = new TextBlock();
            hint.Text = "表を押すと、セルを選べます（そのまま打つと字が入り、ここで塗り・文字の色・罫線を変えられます）。行・列は、表の右と下の「+」で足せます";
            hint.FontSize = 12;
            hint.Foreground = Muted;
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 4, 0, 8);
            return hint;
        }

        // 罫線のボタンで引く線の太さ（細い・太い。ボタンを押すまでの選び）。
        private double _borderWidth = CellTable.ThinLine;

        /// <summary>表のセルを選んでいるときの欄（2026-12-14）: 塗り・字の色・そろえ方・太字・折り返し・罫線・結合・行と列。</summary>
        private void BuildCellRows()
        {
            _fields.Children.Add(SwatchRow("塗り", Fills.CellChoices, "なし", () => _canvas.CellFill, fill => _canvas.SetCellFill(fill)));
            _fields.Children.Add(SwatchRow("文字の色", Fills.TextChoices, null, () => _canvas.CellColor, color => _canvas.SetCellColor(color)));
            _fields.Children.Add(ChoiceRow("横", new[]
            {
                new KeyValuePair<string, string>("左", "left"),
                new KeyValuePair<string, string>("中央", "center"),
                new KeyValuePair<string, string>("右", "right"),
            }, align => _canvas.CellAlign == align, align => _canvas.SetCellAlign(align)));
            _fields.Children.Add(ChoiceRow("縦", new[]
            {
                new KeyValuePair<string, string>("上", "top"),
                new KeyValuePair<string, string>("中央", "middle"),
                new KeyValuePair<string, string>("下", "bottom"),
            }, align => _canvas.CellVAlign == align, align => _canvas.SetCellVAlign(align)));
            _fields.Children.Add(ChoiceRow("太字", new[]
            {
                new KeyValuePair<string, bool>("標準", false),
                new KeyValuePair<string, bool>("太字", true),
            }, bold => _canvas.CellBold == bold, bold => _canvas.SetCellBold(bold)));
            _fields.Children.Add(ChoiceRow("折り返し", new[]
            {
                new KeyValuePair<string, bool>("しない", false),
                new KeyValuePair<string, bool>("する", true),
            }, wrap => _canvas.CellWrap == wrap, wrap => _canvas.SetCellWrap(wrap)));

            _fields.Children.Add(ChoiceRow("線の太さ", new[]
            {
                new KeyValuePair<string, double>("細い", CellTable.ThinLine),
                new KeyValuePair<string, double>("太い", CellTable.ThickLine),
            }, width => _borderWidth == width, width => _borderWidth = width));
            _fields.Children.Add(ChoiceRow("罫線", new[]
            {
                new KeyValuePair<string, BorderKind>("格子", BorderKind.All),
                new KeyValuePair<string, BorderKind>("外枠", BorderKind.Outer),
                new KeyValuePair<string, BorderKind>("上", BorderKind.Top),
                new KeyValuePair<string, BorderKind>("下", BorderKind.Bottom),
                new KeyValuePair<string, BorderKind>("左", BorderKind.Left),
                new KeyValuePair<string, BorderKind>("右", BorderKind.Right),
                new KeyValuePair<string, BorderKind>("消す", BorderKind.None),
            }, kind => false, kind => _canvas.SetCellBorders(kind, _borderWidth)));

            _fields.Children.Add(ChoiceRow("結合", new[]
            {
                new KeyValuePair<string, bool>("結合", true),
                new KeyValuePair<string, bool>("解除", false),
            }, merge => merge && _canvas.CellsMerged, merge =>
            {
                if (merge) _canvas.MergeCells();
                else _canvas.UnmergeCells();
            }));
            // 1 つだけ変えてしまった幅・高さを、そろった形に戻す（2026-12-14。利用者の希望）。範囲を選んでいればその列・行を、1 つだけなら表のすべてを等分する
            _fields.Children.Add(ChoiceRow("そろえる", new[]
            {
                new KeyValuePair<string, bool>("列の幅", false),
                new KeyValuePair<string, bool>("行の高さ", true),
            }, rows => false, rows => _canvas.EvenCellLines(rows)));

            // 行・列を足す・消す: 0 手前（上・左）に足す、1 後ろ（下・右）に足す、2 消す。選んでいる行・列の数だけ足す・消す
            _fields.Children.Add(ChoiceRow("行", new[]
            {
                new KeyValuePair<string, int>("上に", 0),
                new KeyValuePair<string, int>("下に", 1),
                new KeyValuePair<string, int>("削除", 2),
            }, what => false, what => _canvas.ChangeCellLines(true, what != 2, what == 1)));
            _fields.Children.Add(ChoiceRow("列", new[]
            {
                new KeyValuePair<string, int>("左に", 0),
                new KeyValuePair<string, int>("右に", 1),
                new KeyValuePair<string, int>("削除", 2),
            }, what => false, what => _canvas.ChangeCellLines(false, what != 2, what == 1)));
        }

        /// <summary>
        /// 色見本から 1 つ選ぶ段（表のセルの塗り・字の色）。今の色の見本だけ枠を明るくする（そろっていなければ、どれも明るくしない）。
        /// none は、色が null の見本の呼び名（「なし」なら斜めの線を描く。null なら、その色の名前のまま）。
        /// </summary>
        private UIElement SwatchRow(string name, KeyValuePair<string, string>[] choices, string none, Func<string> current, Action<string> pick)
        {
            var label = new TextBlock();
            label.Text = name;
            label.FontSize = 12;
            label.Foreground = Muted;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Width = 72;
            DockPanel.SetDock(label, Dock.Left);

            var swatches = new WrapPanel();
            foreach (var choice in choices)
            {
                var color = choice.Value;

                var swatch = new Border();
                swatch.Width = 18;
                swatch.Height = 18;
                swatch.Margin = new Thickness(0, 0, 4, 4);
                swatch.BorderThickness = new Thickness(2);
                swatch.CornerRadius = new CornerRadius(2);
                swatch.Background = Fills.BrushOf(color) ?? (none != null ? Page : Brushes.Black);
                swatch.ToolTip = choice.Key;
                swatch.Cursor = Cursors.Hand;
                if (color == null && none != null)
                    swatch.Child = new System.Windows.Shapes.Line { X1 = 0, Y1 = 14, X2 = 14, Y2 = 0, Stroke = Muted, StrokeThickness = 1 };

                swatch.MouseLeftButtonUp += delegate
                {
                    pick(color);
                    UpdateSwatches();
                    _canvas.Focus();
                };

                _choiceUpdates.Add(() =>
                {
                    var now = current();
                    var on = now != string.Empty && string.Equals(color, now, StringComparison.OrdinalIgnoreCase);
                    swatch.BorderBrush = on ? Text : InputBorder;
                });
                swatches.Children.Add(swatch);
            }

            var row = new DockPanel();
            row.Margin = new Thickness(0, 0, 0, 8);
            row.Children.Add(label);
            row.Children.Add(swatches);
            return row;
        }


        /// <summary>
        /// 文字のボタンから1つ選ぶ段（実線・点線、矢印。2026-11-07）。今の値のボタンは枠を明るくする（塗りの色見本と同じ）。
        /// 選んでいる図形で値がそろっていなければ、どれも明るくしない。
        /// </summary>
        private UIElement ChoiceRow<T>(string name, KeyValuePair<string, T>[] choices, Func<T, bool> isCurrent, Action<T> pick)
        {
            var label = new TextBlock();
            label.Text = name;
            label.FontSize = 12;
            label.Foreground = Muted;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Width = 72;
            DockPanel.SetDock(label, Dock.Left);

            var buttons = new WrapPanel();
            foreach (var choice in choices)
            {
                var value = choice.Value;

                var text = new TextBlock();
                text.Text = choice.Key;
                text.FontSize = 11;
                text.Foreground = Text;
                text.HorizontalAlignment = HorizontalAlignment.Center;
                text.VerticalAlignment = VerticalAlignment.Center;

                var button = new Border();
                button.MinWidth = 26;
                button.Height = 20;
                button.Padding = new Thickness(4, 0, 4, 0);
                button.Margin = new Thickness(0, 0, 4, 4);
                button.BorderThickness = new Thickness(1);
                button.CornerRadius = new CornerRadius(2);
                button.Background = Page;
                button.Cursor = Cursors.Hand;
                button.Child = text;

                button.MouseLeftButtonUp += delegate
                {
                    pick(value);
                    UpdateSwatches();
                    _canvas.Focus();
                };

                _choiceUpdates.Add(() =>
                {
                    var on = isCurrent(value);
                    button.BorderBrush = on ? Text : InputBorder;
                    button.Background = on ? Active : Page;
                });
                buttons.Children.Add(button);
            }

            var row = new DockPanel();
            row.Margin = new Thickness(0, 0, 0, 8);
            row.Children.Add(label);
            row.Children.Add(buttons);
            return row;
        }

        /// <summary>
        /// 塗りの段（2026-10-20）。色見本を押すと、選んでいる四角・丸をその色で塗り、文字の背景をその色にする（2026-11-07）。
        /// 左端の「なし」は塗らない（文字は透明）。選んでいるのが文字だけなら、名前を「背景」にする。
        /// </summary>
        private UIElement FillRow()
        {
            var label = new TextBlock();
            label.Text = _canvas.FillIsBackground ? "背景" : "塗り";
            label.FontSize = 12;
            label.Foreground = Muted;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Width = 72;
            DockPanel.SetDock(label, Dock.Left);

            var swatches = new WrapPanel();
            foreach (var choice in Fills.Choices)
            {
                var fill = choice.Value;

                var swatch = new Border();
                swatch.Width = 18;
                swatch.Height = 18;
                swatch.Margin = new Thickness(0, 0, 4, 4);
                swatch.BorderThickness = new Thickness(2);
                swatch.CornerRadius = new CornerRadius(2);
                swatch.Background = Fills.BrushOf(fill) ?? Page;
                swatch.ToolTip = fill == null && _canvas.FillIsBackground ? "なし（透明）" : choice.Key;
                swatch.Cursor = Cursors.Hand;

                // 「なし」は暗い地に斜めの線。
                if (fill == null)
                {
                    var slash = new System.Windows.Shapes.Line { X1 = 0, Y1 = 14, X2 = 14, Y2 = 0, Stroke = Muted, StrokeThickness = 1 };
                    swatch.Child = slash;
                }

                swatch.MouseLeftButtonUp += delegate
                {
                    _canvas.SetFill(fill);
                    UpdateSwatches();
                    _canvas.Focus();
                };

                _swatches.Add(new KeyValuePair<string, Border>(fill, swatch));
                swatches.Children.Add(swatch);
            }

            var row = new DockPanel();
            row.Margin = new Thickness(0, 0, 0, 8);
            row.Children.Add(label);
            row.Children.Add(swatches);
            return row;
        }

        /// <summary>今の塗りの色見本だけ、枠を明るくする。色がそろっていなければどれも明るくしない。</summary>
        private void UpdateSwatches()
        {
            foreach (var update in _choiceUpdates) update();
            if (_swatches.Count == 0) return;

            var current = _canvas.SelectionFill;
            foreach (var pair in _swatches)
            {
                var on = current != string.Empty && string.Equals(pair.Key, current, StringComparison.OrdinalIgnoreCase);
                pair.Value.BorderBrush = on ? Text : InputBorder;
            }
        }

        /// <summary>
        /// 数値の欄。打って Enter（か欄の外を押す）で apply に渡す。Esc で戻す。読めない値は戻す。current は今の値（無ければ null）。
        /// 欄に出した字は Tag に覚えておき、字を変えていなければ何もしない（2026-10-27）。
        /// 前は押して離れるだけでも、丸めて出した値（小数2桁）を入れ直していた（元に戻すの履歴が増え、変えた扱いになり、つないだ線の端も外れた）。
        /// Esc は、字を今の値に戻してから描く面へ移る（2026-10-27。前は移るときの LostKeyboardFocus で、打った値が入ってしまった）。
        /// </summary>
        private TextBox CreateNumberBox(Func<double?> current, Action<double> apply)
        {
            var box = new TextBox();
            box.FontSize = 13;
            box.Background = Page;
            box.Foreground = Text;
            box.CaretBrush = Text;
            box.BorderBrush = InputBorder;
            box.Padding = new Thickness(4, 2, 4, 2);
            box.HorizontalContentAlignment = HorizontalAlignment.Right;

            Action revert = delegate
            {
                var value = current();
                if (value.HasValue) ShowValue(box, value.Value);
            };

            Action commit = delegate
            {
                double value;
                if (box.Text != box.Tag as string && TryParse(box.Text, out value)) apply(value);
                revert();   // 入れた値（丸めた・限りに収めた値）を出す。読めなかった・限りを超えたなら元の値に戻る
                UpdateFields();
                UpdateBoard();
            };
            _commits[box] = commit;

            box.KeyDown += (sender, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    commit();
                    box.SelectAll();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    revert();
                    _canvas.Focus();
                    e.Handled = true;
                }
            };
            box.LostKeyboardFocus += delegate { commit(); };
            box.GotKeyboardFocus += delegate { box.SelectAll(); };
            return box;
        }

        /// <summary>欄に値を出し、出した字を覚えておく（字を変えたかを見分けるため。2026-10-27）。</summary>
        private static void ShowValue(TextBox box, double value)
        {
            var text = Format(value);
            box.Text = text;
            box.Tag = text;
        }

        /// <summary>選んでいる図形の、その欄の今の値。欄が無くなっていれば null。</summary>
        private double? FieldValue(string key)
        {
            foreach (var field in _canvas.Fields())
            {
                if (field.Key == key) return field.Value;
            }

            return null;
        }

        /// <summary>
        /// 打ちかけの欄の値を入れる（2026-10-27）。保存・終了の前に呼ぶ。
        /// ボタンはキーを取らない（Focusable = false）ので、Enter を押さずに保存・終了・Ctrl+S すると、欄の外へ移らず、打った値が入らなかった。
        /// 字を変えていない欄は何もしない。
        /// </summary>
        private void CommitFields()
        {
            foreach (var commit in new List<Action>(_commits.Values)) commit();
        }

        private static UIElement FieldRow(string text, TextBox box)
        {
            var label = new TextBlock();
            label.Text = text;
            label.FontSize = 12;
            label.Foreground = Muted;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Width = 72;
            DockPanel.SetDock(label, Dock.Left);

            var row = new DockPanel();
            row.Margin = new Thickness(0, 0, 0, 8);
            row.Children.Add(label);
            row.Children.Add(box);
            return row;
        }

        /// <summary>図形が動いたら、欄の値を合わせる（打っている欄はそのまま）。</summary>
        private void UpdateFields()
        {
            _panelTitle.Text = _canvas.SelectionTitle;

            foreach (var field in _canvas.Fields())
            {
                TextBox box;
                if (!_fieldBoxes.TryGetValue(field.Key, out box) || box.IsKeyboardFocusWithin) continue;
                ShowValue(box, field.Value);
            }

            UpdateSwatches();
        }

        private void Apply(string key, double value)
        {
            // 表のセルの欄は、選んでいる範囲のどれかが違えば入れる（欄に出ているのは先頭の列・行の値。変わらなければ描く面が履歴を増やさない）
            if (key == "cw" || key == "rh" || key == "csize")
            {
                _canvas.SetField(key, value);
                return;
            }

            // 変わっていなければ入れない（元に戻すの履歴を増やさない）。
            foreach (var field in _canvas.Fields())
            {
                if (field.Key == key && Math.Abs(field.Value - value) < 1e-9) return;
            }

            _canvas.SetField(key, value);
        }

        /// <summary>
        /// 欄の字を数にする。数でない値（NaN・∞。日本語の設定の double.TryParse は "NaN"・"∞" も読んでしまう）と、
        /// 大きすぎる値（Geometry.MaxFieldValue を超える）は読めない扱い（2026-10-27。前はボードが NaN になり、方眼を描く所で固まった）。
        /// </summary>
        private static bool TryParse(string text, out double value)
        {
            text = (text ?? string.Empty).Trim().Replace("mm", string.Empty).Replace("°", string.Empty).Replace("pt", string.Empty);
            var parsed = double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            return parsed && Geometry.IsFinite(value) && Math.Abs(value) <= Geometry.MaxFieldValue;
        }

        private static string Format(double value)
        {
            var text = Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
            return text == "-0" ? "0" : text;
        }

        // =====================================================================
        // 保存・閉じる
        // =====================================================================

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                Save();
                e.Handled = true;
            }
        }

        private void Save()
        {
            CommitFields();   // 右の欄に打ちかけの値も入れてから（2026-10-27）
            _canvas.CommitText();
            if (_unplaced)   // 新しい図には保存する先がまだ無い（Ctrl+S。2026-12-07）
            {
                Ask("新しい図は、「カーソル位置に挿入」で文書に入れると保存します。", MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK);
                return;
            }
            SaveAndFinish();
        }

        /// <summary>「カーソル位置に挿入」（新しい図。2026-12-07）。本体が文書に入れられたら閉じる。</summary>
        private void Insert()
        {
            if (_finished || !_unplaced) return;
            CommitFields();
            _canvas.CommitText();
            var result = MakeResult();
            if (result == null) return;
            if (Inserting == null || !Inserting(result)) return;   // 入れられなかった。開いたまま
            Finish(true);
        }

        /// <summary>保存するもの（JSON と画像）を作り、本体に書いてもらう。書けたら閉じて true。</summary>
        private bool SaveAndFinish()
        {
            var result = MakeResult();
            if (result == null) return false;
            if (Saving != null && !Saving(result)) return false;   // 書けなかった・書く前にほかでの書き換えを読み込んだ。開いたまま
            Finish(true);
            return true;
        }

        /// <summary>
        /// 保存するもの（JSON と画像）を作る。図形が無ければ知らせて作らない。
        /// 作れなければ（画像が大きすぎる・メモリが足りない等）知らせて null。エディタは開いたままにして、描いた図をなくさない（2026-10-27）。
        /// </summary>
        private DrawingResult MakeResult()
        {
            if (_canvas.Shapes.Count == 0)
            {
                Ask("図形がありません。何か描いてから保存してください。", MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK);
                return null;
            }

            var shapes = new List<Shape>(_canvas.Shapes);
            try
            {
                return new DrawingResult
                {
                    Json = new DrawingFile { Shapes = shapes, Board = _canvas.Board, Unit = _canvas.Unit }.Write(),
                    Png = Renderer.RenderPng(shapes, _canvas.Board, _canvas.Unit, VisualTreeHelper.GetDpi(this).DpiScaleX),
                };
            }
            catch (Exception ex)
            {
                Ask("図の画像を作れませんでした。保存していません（図はそのまま残っています）。" + Environment.NewLine
                    + "ボードを小さくするか、大きな画像を減らしてから、もう一度保存してください。" + Environment.NewLine + Environment.NewLine + ex.Message,
                    MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK);
                return null;
            }
        }

        private static Brush Make(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
