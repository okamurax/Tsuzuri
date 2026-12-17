using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace TableEditor
{
    /// <summary>
    /// 表エディタの中身（SPEC 8.4.2）。一番上の段に「保存」（新しい表は「カーソル位置に挿入」）・「寄せ」・「閉じる」、その下にマス目（TableGrid）。
    ///
    /// 2026-12-11 から、本体のつまみで出す表エディタのウィンドウ（本体の MainWindow.Table.cs）に、表ごとのタブで並べる中身（利用者の考え: 表エディタもつまみにする。
    /// そうしないと表を挿入できない）。前は本体の上に開くモーダルのウィンドウ（TableEditorWindow・TableEditorHost.Edit）で、新しい表を作る入口が無かった。
    /// 書き戻す・入れる・閉じるかを尋ねるのは本体（Saving・CloseRequested）。ここは表を編集して、受け渡しの形にするだけ。
    ///
    /// 受け渡しは文字列。1行目が列の寄せ、2行目からが表の行（1行目が見出し行）で、セルはタブ区切り。
    ///   #align	N	C	R      ← N: 指定なし、L: 左、C: 中央、R: 右
    ///   名前	担当	金額
    /// </summary>
    public sealed class TableEditorView : DockPanel
    {
        private readonly TableGrid _grid;

        // 開いたとき（と、最後に書き戻したとき）の中身。変えているかを比べる。
        private string _baseline;

        /// <summary>
        /// 「保存」（新しい表は「カーソル位置に挿入」）・Ctrl+S。打ちかけの字も確定した受け渡しの形を渡す。本体が書き戻せた・入れられたら true を返す（本体がタブを閉じる）。
        /// </summary>
        public Func<string, bool> Saving;

        /// <summary>「閉じる」を押した（変えていれば尋ねるのは本体）。</summary>
        public event Action CloseRequested;

        /// <summary>新しい表（まだ文書に入れていない）か。一番上の段のボタンが「カーソル位置に挿入」になる。</summary>
        public bool IsNew { get; private set; }

        /// <param name="exchange">受け渡しの形の表。新しい表は空の文字列。</param>
        /// <param name="isNew">新しい表（「保存」の代わりに「カーソル位置に挿入」を出す）。</param>
        public TableEditorView(string exchange, bool isNew)
        {
            IsNew = isNew;
            LastChildFill = true;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Background = Palette.Chrome;
            TextElement.SetForeground(this, Palette.Text);
            TextElement.SetFontFamily(this, Palette.Font);
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            _grid = new TableGrid(TableData.Parse(exchange));
            Children.Add(CreateToolbar());
            Children.Add(_grid);
            _baseline = _grid.ToExchange();

            PreviewKeyDown += OnPreviewKeyDown;
        }

        /// <summary>打ちかけの字もセルに確定した、今の表（受け渡しの形）。</summary>
        public string Exchange()
        {
            _grid.CommitEdit();
            return _grid.ToExchange();
        }

        /// <summary>開いたとき（最後に書き戻したとき）から変えているか（打ちかけの字も確定して比べる）。</summary>
        public bool IsModified
        {
            get { return Exchange() != _baseline; }
        }

        /// <summary>どのセルにも字が無いか（新しい表を入れるとき・捨てるときに見る）。</summary>
        public bool IsBlank
        {
            get
            {
                var first = true;
                foreach (var line in Exchange().Replace("\r\n", "\n").Split('\n'))
                {
                    var head = first;
                    first = false;
                    if (head && (line == "#align" || line.StartsWith("#align\t", StringComparison.Ordinal))) continue;   // そろえ方の行は 1 行目だけ（「#align」で始まるセルは字）
                    if (line.Replace("\t", string.Empty).Trim().Length > 0) return false;
                }
                return true;
            }
        }

        /// <summary>キー入力をマス目の字の欄へ。</summary>
        public void FocusEditor()
        {
            _grid.FocusEditor();
        }

        /// <summary>
        /// 一番上の段。本体のツールバーと同じ紺の地（高さ 40px）に、本体と同じ形のボタン（App.xaml の ToolButton）。
        /// 並びは 保存（新しい表は カーソル位置に挿入）・寄せ・閉じる。寄せは押すと選ぶメニューが出る（2026-10-18。右クリックのメニューをやめ、寄せだけここに置いた）。
        /// Alt の字は付けない（本体のウィンドウのほかのボタンとぶつからないように。図エディタと同じ。キーは Ctrl+S だけ）。
        /// </summary>
        private UIElement CreateToolbar()
        {
            var save = IsNew
                ? CreateButton("カーソル位置に挿入", "Ctrl+S。この表を、最後にカーソルを置いた本文（文書か、メールを書く画面）のカーソルのある段落の下に入れて、このタブを閉じる")
                : CreateButton("保存", "Ctrl+S。表を元の Markdown の表に書き戻して、このタブを閉じる");
            save.Click += delegate { Save(); };

            var align = CreateButton("寄せ", "選んでいる列の寄せを変える（Markdown の表の寄せは列ごと）");
            align.Click += delegate { ShowAlignMenu(align); };

            var close = CreateButton("閉じる", "この表を閉じる。変えていれば、書き戻すか（新しい表なら入れるか）を尋ねる");
            close.Click += delegate
            {
                var handler = CloseRequested;
                if (handler != null) handler();
            };

            var row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.Margin = new Thickness(8, 0, 8, 0);
            row.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(save);
            row.Children.Add(align);
            row.Children.Add(close);

            var bar = new Border();
            bar.Height = 40;
            bar.Background = Palette.Chrome;
            bar.Child = row;
            SetDock(bar, Dock.Top);
            return bar;
        }

        /// <summary>
        /// 寄せを選ぶ小さな画面を、ボタンの下に出す（2026-10-18）。見た目は本体のエクスポートの画面と同じ
        /// （サイドバーの地に角丸の枠と影、見出しは小さめの太字）。選んだ寄せは、選んでいる列すべてにすぐ入る。
        /// 今の寄せに ✓ を付ける（選んでいる列で違えば、どれにも付けない）。↑↓ で選び、Enter で決める、Esc でやめる。
        /// </summary>
        private void ShowAlignMenu(Button button)
        {
            var current = _grid.CurrentAlign();
            var choices = new[] { 'N', 'L', 'C', 'R' };
            var names = new[] { "指定なし", "左寄せ", "中央寄せ", "右寄せ" };

            var popup = new Popup();
            var rows = new List<Border>();
            var highlighted = Math.Max(0, Array.IndexOf(choices, current));

            Action<int> highlight = index =>
            {
                highlighted = index;
                for (var i = 0; i < rows.Count; i++) rows[i].Background = i == index ? Palette.Hover : Brushes.Transparent;
            };

            Action<int> choose = index =>
            {
                popup.IsOpen = false;
                _grid.SetAlign(choices[index]);
            };

            var list = new StackPanel();

            var title = new TextBlock();
            title.Text = "列の寄せ";
            title.FontSize = 12;
            title.FontWeight = FontWeights.SemiBold;
            title.Foreground = Palette.SidebarHeaderText;
            title.Margin = new Thickness(0, 0, 0, 8);
            list.Children.Add(title);

            for (var i = 0; i < choices.Length; i++)
            {
                var index = i;

                var mark = new TextBlock();
                mark.Text = choices[i] == current ? "✓" : string.Empty;
                mark.Width = 20;
                mark.Foreground = Palette.Text;

                var name = new TextBlock();
                name.Text = names[i];
                name.Foreground = Palette.Text;

                var content = new StackPanel();
                content.Orientation = Orientation.Horizontal;
                content.Children.Add(mark);
                content.Children.Add(name);

                var row = new Border();
                row.Child = content;
                row.Padding = new Thickness(8, 5, 16, 5);
                row.CornerRadius = new CornerRadius(4);
                row.Background = Brushes.Transparent;   // 地が無いと、字の無い所が押せない
                row.Cursor = Cursors.Hand;
                row.MouseEnter += delegate { highlight(index); };
                row.MouseLeftButtonUp += delegate { choose(index); };
                rows.Add(row);
                list.Children.Add(row);
            }

            var frame = new Border();
            frame.Background = Palette.Sidebar;
            frame.BorderBrush = Palette.FrameBorder;
            frame.BorderThickness = new Thickness(1);
            frame.CornerRadius = new CornerRadius(8);
            frame.Padding = new Thickness(10, 12, 10, 10);
            frame.Margin = new Thickness(10, 4, 10, 14);   // 影の分の空き
            frame.MinWidth = 150;
            frame.Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 3,
                Direction = 270,
                Opacity = 0.45,
            };
            frame.Child = list;
            frame.Focusable = true;
            frame.FocusVisualStyle = null;

            // ポップアップは別の窓なので、ウィンドウの字の設定を引き継がない。揃えておく。
            TextElement.SetFontFamily(frame, Palette.Font);
            TextElement.SetFontSize(frame, 13);
            TextOptions.SetTextFormattingMode(frame, TextFormattingMode.Display);

            frame.PreviewKeyDown += (sender, e) =>
            {
                switch (e.Key)
                {
                    case Key.Up: highlight((highlighted + rows.Count - 1) % rows.Count); break;
                    case Key.Down: highlight((highlighted + 1) % rows.Count); break;
                    case Key.Enter: choose(highlighted); break;
                    case Key.Escape: popup.IsOpen = false; break;
                    default: return;
                }

                e.Handled = true;
            };

            popup.PlacementTarget = button;
            popup.Placement = PlacementMode.Bottom;
            popup.HorizontalOffset = -10;   // 影の分の空きを差し引いて、枠の左端をボタンの左端に揃える
            popup.AllowsTransparency = true;
            popup.StaysOpen = false;
            popup.Child = frame;
            popup.Opened += delegate
            {
                highlight(highlighted);
                frame.Focus();
            };
            popup.Closed += delegate { _grid.FocusEditor(); };
            popup.IsOpen = true;
        }

        private static Button CreateButton(string text, string tip)
        {
            var button = new Button();
            button.Content = text;
            button.ToolTip = tip;
            button.FontSize = 13;
            button.Focusable = false;   // フォーカスはいつもマス目の字の欄に置く

            // 本体と同じプロセスで開くので、本体のボタンの形（App.xaml）をそのまま使う。
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) button.Style = style;
            else button.Foreground = Palette.Text;

            return button;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                Save();
                e.Handled = true;
            }
        }

        /// <summary>「保存」・「カーソル位置に挿入」。本体が書き戻せたら、それを開いたときの中身にする（タブを閉じずに残すときのため）。</summary>
        public void Save()
        {
            var exchange = Exchange();
            var saving = Saving;
            if (saving != null && saving(exchange)) _baseline = exchange;
        }
    }
}
