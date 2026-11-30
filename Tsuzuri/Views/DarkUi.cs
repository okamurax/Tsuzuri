using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 別の窓（設定・尋ねる窓・知らせ。書く画面は 2026-11-29 から本体の画面の中）を、本体と同じ紺の見た目にする（2026-11-28。利用者の指摘。VS Code・Mattermost に寄せる。前は Windows の標準の白い部品のままで浮いていた）。
    /// Prepare で、窓の地・字の色・ダークのタイトルバーと、中の入力欄・ボタン・チェック・一覧の見た目（その窓の中だけに効く）を付ける。
    /// 色は App.xaml の配色（SPEC 16章）を使う。
    /// </summary>
    public static class DarkUi
    {
        public static Brush Res(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Gray;
        }

        /// <summary>入力欄の地（窓の地より一段暗い）。</summary>
        private static readonly Brush InputFill = Freeze(Color.FromRgb(0x10, 0x18, 0x27));

        private static Brush Freeze(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        /// <summary>窓を紺の見た目にする（地・字・タイトルバー・中の部品）。</summary>
        public static void Prepare(Window window)
        {
            window.Background = Res("ChromeBackground");
            window.Foreground = Res("TextPrimary");
            window.FontSize = 13;
            // 本体と同じ字（英数字は同梱の Open Sans、日本語は Yu Gothic UI。MainWindow.xaml と同じ指定。SPEC 16章）
            if (Application.Current != null && Application.Current.MainWindow != null) window.FontFamily = Application.Current.MainWindow.FontFamily;
            window.UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
            window.Resources.MergedDictionaries.Add(Styles());
            window.SourceInitialized += delegate { DarkTitleBar(window); };
        }

        /// <summary>
        /// 本体の画面の中に置く部品（メールを書く画面の見出しの欄など。2026-11-29）に、別の窓と同じ入力欄・コンボボックスの見た目を付ける（その部品の中だけに効く）。
        /// 本体の画面には型ごとの既定の見た目が無く、付けないと Windows の標準の白い部品・黒い字になった。
        /// </summary>
        public static void Apply(FrameworkElement element)
        {
            element.Resources.MergedDictionaries.Add(Styles());
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        /// <summary>タイトルバーをダークに（本体の MainWindow.UseDarkTitleBar と同じ。効かない Windows では明るいままになるだけ）。</summary>
        public static void DarkTitleBar(Window target)
        {
            try
            {
                var window = new WindowInteropHelper(target).Handle;
                if (window == IntPtr.Zero) return;
                var on = 1;
                if (DwmSetWindowAttribute(window, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(window, 19, ref on, sizeof(int));
                var caption = 0x00392319;   // #192339（0x00BBGGRR）
                DwmSetWindowAttribute(window, 35, ref caption, sizeof(int));
                var captionText = 0x00E4DFDD;
                DwmSetWindowAttribute(window, 36, ref captionText, sizeof(int));
            }
            catch (Exception)
            {
            }
        }

        private static ResourceDictionary _styles;

        /// <summary>窓の中の部品の見た目（型ごとの既定の見た目として、その窓の中だけに効く）。</summary>
        private static ResourceDictionary Styles()
        {
            if (_styles != null) return _styles;
            var styles = new ResourceDictionary();
            styles[typeof(TextBox)] = InputStyle(typeof(TextBox));
            styles[typeof(PasswordBox)] = InputStyle(typeof(PasswordBox));
            styles[typeof(Button)] = ButtonStyle();
            styles[typeof(CheckBox)] = CheckStyle();
            styles[typeof(ListBox)] = ListStyle();
            styles[typeof(ListBoxItem)] = ListItemStyle();
            var combo = Application.Current != null ? Application.Current.TryFindResource("DarkComboBox") as Style : null;
            if (combo != null) styles[typeof(ComboBox)] = combo;
            var item = Application.Current != null ? Application.Current.TryFindResource("DarkComboBoxItem") as Style : null;
            if (item != null) styles[typeof(ComboBoxItem)] = item;
            _styles = styles;
            return styles;
        }

        /// <summary>入力欄: 暗い地・細い枠・角丸 4。フォーカスで枠を青に。</summary>
        private static Style InputStyle(Type type)
        {
            var style = new Style(type);
            style.Setters.Add(new Setter(Control.ForegroundProperty, Res("TextPrimary")));
            style.Setters.Add(new Setter(Control.BackgroundProperty, InputFill));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Res("InputBorder")));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6, 5, 6, 5)));
            style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            if (type == typeof(TextBox))
            {
                style.Setters.Add(new Setter(TextBoxBase.CaretBrushProperty, Res("TextPrimary")));
                style.Setters.Add(new Setter(TextBoxBase.SelectionBrushProperty, Res("AccentBrush")));
            }
            else
            {
                style.Setters.Add(new Setter(PasswordBox.CaretBrushProperty, Res("TextPrimary")));
                style.Setters.Add(new Setter(PasswordBox.SelectionBrushProperty, Res("AccentBrush")));
            }
            var border = new FrameworkElementFactory(typeof(Border), "Frame");
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
            host.SetBinding(FrameworkElement.MarginProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            host.SetValue(ScrollViewer.FocusableProperty, false);
            border.AppendChild(host);
            var template = new ControlTemplate(type) { VisualTree = border };
            var focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, Res("AccentBrush"), "Frame"));
            template.Triggers.Add(focus);
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
            template.Triggers.Add(disabled);
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        /// <summary>ボタン: 角丸 4 の平たいボタン。既定のボタン（IsDefault）は青みの地に青い字（App.xaml の AccentButton と同じ色）。</summary>
        private static Style ButtonStyle()
        {
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Res("TextPrimary")));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Res("HoverFill")));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Res("InputBorder")));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14, 5, 14, 5)));
            style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 76.0));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            var border = new FrameworkElementFactory(typeof(Border), "Chrome");
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            content.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
            border.AppendChild(content);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var primary = new Trigger { Property = Button.IsDefaultProperty, Value = true };
            primary.Setters.Add(new Setter(Control.BackgroundProperty, Res("AccentBrush")));
            primary.Setters.Add(new Setter(Control.BorderBrushProperty, Res("AccentBrush")));
            primary.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
            primary.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
            template.Triggers.Add(primary);
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.88));
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, Res("AccentBrush"), "Chrome"));
            template.Triggers.Add(hover);
            var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.75));
            template.Triggers.Add(pressed);
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.4));
            template.Triggers.Add(disabled);
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        /// <summary>チェック: 角丸の四角に、入っていれば青の地と白いチェック。</summary>
        private static Style CheckStyle()
        {
            var style = new Style(typeof(CheckBox));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Res("TextPrimary")));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            var panel = new FrameworkElementFactory(typeof(StackPanel));
            panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            panel.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
            var box = new FrameworkElementFactory(typeof(Border), "Box");
            box.SetValue(FrameworkElement.WidthProperty, 16.0);
            box.SetValue(FrameworkElement.HeightProperty, 16.0);
            box.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            box.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            box.SetValue(Border.BorderBrushProperty, Res("InputBorder"));
            box.SetValue(Border.BackgroundProperty, InputFill);
            box.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            var mark = new FrameworkElementFactory(typeof(Path), "Mark");
            mark.SetValue(Path.DataProperty, Geometry.Parse("M 3,8 L 6.5,11.5 L 13,4.5"));
            mark.SetValue(Shape.StrokeProperty, Brushes.White);
            mark.SetValue(Shape.StrokeThicknessProperty, 1.8);
            mark.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            box.AppendChild(mark);
            panel.AppendChild(box);
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            panel.AppendChild(content);
            var template = new ControlTemplate(typeof(CheckBox)) { VisualTree = panel };
            var on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            on.Setters.Add(new Setter(Border.BackgroundProperty, Res("AccentBrush"), "Box"));
            on.Setters.Add(new Setter(Border.BorderBrushProperty, Res("AccentBrush"), "Box"));
            on.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Mark"));
            template.Triggers.Add(on);
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, Res("AccentBrush"), "Box"));
            template.Triggers.Add(hover);
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        /// <summary>一覧: 地なし・細い枠。</summary>
        private static Style ListStyle()
        {
            var style = new Style(typeof(ListBox));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Res("SidebarBackground")));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Res("SidebarText")));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Res("FrameBorder")));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
            style.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
            return style;
        }

        /// <summary>一覧の行: 角丸の行。載せると薄く、選ぶと濃く塗り、字を白く。</summary>
        private static Style ListItemStyle()
        {
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Res("SidebarText")));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 6, 10, 6)));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
            var border = new FrameworkElementFactory(typeof(Border), "Row");
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Res("HoverFill"), "Row"));
            template.Triggers.Add(hover);
            var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Border.BackgroundProperty, Res("SelectionFill"), "Row"));
            selected.Setters.Add(new Setter(Control.ForegroundProperty, Res("SidebarTextActive")));
            template.Triggers.Add(selected);
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        /// <summary>区分の見出し（小さめの太字。設定の窓の「受け取り」など）。</summary>
        public static TextBlock Header(string text)
        {
            return new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Res("SidebarHeaderText"), Margin = new Thickness(0, 14, 0, 6) };
        }

        /// <summary>添え書き（項目の下の小さい灰色の字）。</summary>
        public static TextBlock Note(string text)
        {
            return new TextBlock { Text = text, FontSize = 12, Foreground = Res("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
        }
    }

    /// <summary>
    /// 知らせ・確かめの窓（MessageBox の代わり。2026-11-28。利用者の指摘。標準の MessageBox は白く、本体の見た目と合わなかった）。
    /// 使い方は MessageBox.Show と同じ（文・題・ボタン・アイコン・既定の答え）。ボタンの字は「OK」「キャンセル」「はい」「いいえ」。Esc は「キャンセル」（無ければ「いいえ」、それも無ければ「OK」）。
    /// </summary>
    public static class Dialog
    {
        public static MessageBoxResult Show(string text)
        {
            return Show(null, text, "Tsuzuri", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
        }

        public static MessageBoxResult Show(string text, string caption)
        {
            return Show(null, text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
        }

        public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons)
        {
            return Show(null, text, caption, buttons, MessageBoxImage.None, MessageBoxResult.None);
        }

        public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons, MessageBoxImage image)
        {
            return Show(null, text, caption, buttons, image, MessageBoxResult.None);
        }

        public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            return Show(null, text, caption, buttons, image, defaultResult);
        }

        public static MessageBoxResult Show(Window owner, string text)
        {
            return Show(owner, text, "Tsuzuri", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
        }

        public static MessageBoxResult Show(Window owner, string text, string caption)
        {
            return Show(owner, text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
        }

        public static MessageBoxResult Show(Window owner, string text, string caption, MessageBoxButton buttons)
        {
            return Show(owner, text, caption, buttons, MessageBoxImage.None, MessageBoxResult.None);
        }

        public static MessageBoxResult Show(Window owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image)
        {
            return Show(owner, text, caption, buttons, image, MessageBoxResult.None);
        }

        /// <summary>
        /// 窓の中に確かめの帯を出せる画面か（2026-11-30。利用者の判断）。持ち主の窓を渡すと、出せるなら帯を置く場所（InlineHost）を、出せなければ null を返す。
        /// 確かめを別の窓で出すと、Windows が Tsuzuri の全部の画面を使えなくし、見えなくしてある画面がバラけて、前に出る画面が替わることがあった。
        /// 同じ窓の中に出せば、別の窓を作らない。MainWindow が起動のときに入れる。
        /// </summary>
        public static Func<Window, InlineHost> InlineHostOf;

        /// <summary>窓の中の確かめの帯を置く場所。Show で帯を出し（答えるまで、窓のほかの所は使えなくする）、Hide で外す。</summary>
        public sealed class InlineHost
        {
            public Action<UIElement> Show;
            public Action Hide;
        }

        public static MessageBoxResult Show(Window owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            var result = buttons == MessageBoxButton.OK ? MessageBoxResult.OK : buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel;
            if (owner == null && Application.Current != null)
            {
                foreach (Window open in Application.Current.Windows)
                    if (open.IsActive) owner = open;
                if (owner == null) owner = Application.Current.MainWindow;
            }

            var kinds = buttons == MessageBoxButton.OK ? new[] { MessageBoxResult.OK }
                      : buttons == MessageBoxButton.OKCancel ? new[] { MessageBoxResult.OK, MessageBoxResult.Cancel }
                      : buttons == MessageBoxButton.YesNo ? new[] { MessageBoxResult.Yes, MessageBoxResult.No }
                      : new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel };
            var preferred = Array.IndexOf(kinds, defaultResult) >= 0 ? defaultResult : kinds[0];
            var escape = Array.IndexOf(kinds, MessageBoxResult.Cancel) >= 0 ? MessageBoxResult.Cancel : Array.IndexOf(kinds, MessageBoxResult.No) >= 0 ? MessageBoxResult.No : MessageBoxResult.OK;

            // 窓の中に出せるなら、帯にする（別の窓を作らない）
            var host = owner != null && InlineHostOf != null ? InlineHostOf(owner) : null;
            if (host != null) return ShowInline(host, text, caption, image, kinds, preferred, escape, result);

            var window = new Window
            {
                Title = string.IsNullOrEmpty(caption) ? "Tsuzuri" : caption,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                MinWidth = 360,
            };
            DarkUi.Prepare(window);
            if (owner != null && owner != window && owner.IsVisible) window.Owner = owner;
            else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var body = Body(text, image, 480);
            body.Margin = new Thickness(22, 20, 22, 18);

            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button focus = null;
            foreach (var kind in kinds)
            {
                var answer = kind;
                var button = new Button { Content = Label(kind), Margin = new Thickness(8, 0, 0, 0), IsDefault = kind == preferred };
                button.Click += delegate
                {
                    result = answer;
                    window.Close();
                };
                if (kind == preferred) focus = button;
                row.Children.Add(button);
            }
            var foot = new Border
            {
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = DarkUi.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 12, 16, 12),
                Child = row,
            };
            var root = new DockPanel();
            DockPanel.SetDock(foot, Dock.Bottom);
            root.Children.Add(foot);
            root.Children.Add(body);
            window.Content = root;
            window.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                result = escape;
                window.Close();
            };
            window.Loaded += delegate { if (focus != null) focus.Focus(); };
            window.ShowDialog();
            return result;
        }

        /// <summary>知らせの印と文（選んでコピーできる）。</summary>
        private static DockPanel Body(string text, MessageBoxImage image, double maxWidth)
        {
            var body = new DockPanel();
            var glyph = Glyph(image);
            if (glyph != null)
            {
                var icon = new TextBlock
                {
                    Text = glyph.Item1,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 22,
                    Foreground = glyph.Item2,
                    Margin = new Thickness(0, 0, 16, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                };
                DockPanel.SetDock(icon, Dock.Left);
                body.Children.Add(icon);
            }
            var box = new TextBox
            {
                Text = text ?? string.Empty,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = DarkUi.Res("TextPrimary"),
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Style = PlainText(),
            };
            if (maxWidth > 0) box.MaxWidth = maxWidth;
            body.Children.Add(box);
            return body;
        }

        /// <summary>
        /// 窓の中の帯で尋ねる（2026-11-30。利用者の判断）。左に印と文、右にボタン。答えるまでここで待つ（ShowDialog と同じく、その間も画面は動く）。
        /// Esc は取り消し（キャンセル・いいえ）、Enter はキーボードのあるボタン（初めは既定のボタン）、Tab・←→でボタンを移る。
        /// </summary>
        private static MessageBoxResult ShowInline(InlineHost host, string text, string caption, MessageBoxImage image, MessageBoxResult[] kinds, MessageBoxResult preferred, MessageBoxResult escape, MessageBoxResult result)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var answered = false;
            Action<MessageBoxResult> answer = kind =>
            {
                if (answered) return;
                answered = true;
                result = kind;
                frame.Continue = false;
            };

            // 文とボタンをひとまとまりにして、帯の真ん中に寄せる（ボタンを押しやすい所に。2026-11-30 の利用者の指摘。前はボタンが右端だった）
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 0, 0) };
            Button focus = null;
            foreach (var kind in kinds)
            {
                var chosen = kind;
                // 既定のボタン（青い地）は、別の窓と同じく IsDefault で見分ける（暗い見た目は帯ごとに当てる。下の DarkUi.Apply）
                var button = new Button { Content = Label(kind), Margin = new Thickness(8, 0, 0, 0), MinWidth = 96, IsDefault = kind == preferred };
                button.Click += delegate { answer(chosen); };
                if (kind == preferred) focus = button;
                row.Children.Add(button);
            }
            var body = Body((string.IsNullOrEmpty(caption) || caption == "Tsuzuri" ? string.Empty : "【" + caption + "】") + (text ?? string.Empty), image, 720);
            var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            line.Children.Add(body);
            line.Children.Add(row);
            var glyph = Glyph(image);
            var bar = new Border
            {
                Background = DarkUi.Res("SidebarBackground"),
                BorderBrush = glyph != null ? glyph.Item2 : DarkUi.Res("AccentBrush"),
                BorderThickness = new Thickness(0, 2, 0, 0),
                Padding = new Thickness(18, 12, 18, 12),
                Child = new ScrollViewer { Content = line, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false },
                Focusable = false,
            };
            // ボタン・字の見た目を、別の窓と同じ暗いものにする（本体の窓には当たっていないので、帯の中だけに当てる。2026-11-30 の利用者の指摘。前は標準の白いボタンだった）
            DarkUi.Apply(bar);
            bar.SetValue(TextElement.FontSizeProperty, 13.0);
            KeyboardNavigation.SetTabNavigation(bar, KeyboardNavigationMode.Cycle);
            KeyboardNavigation.SetDirectionalNavigation(bar, KeyboardNavigationMode.Cycle);
            bar.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    answer(escape);
                }
                else if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    var on = Keyboard.FocusedElement as Button;
                    if (on != null && row.Children.Contains(on)) on.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    else answer(preferred);
                }
            };

            var before = Keyboard.FocusedElement;
            host.Show(bar);
            try
            {
                bar.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!answered && focus != null) focus.Focus();
                }), System.Windows.Threading.DispatcherPriority.Loaded);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
            finally
            {
                host.Hide();
            }
            // キーボードを、尋ねる前の所へ戻す（まだあって使えるなら）
            var back = before as UIElement;
            if (back != null && back.IsVisible && back.IsEnabled) back.Focus();
            return result;
        }

        private static Style _plain;

        /// <summary>知らせの文（選んでコピーできる、枠も地も無い TextBox）。窓の入力欄の見た目を当てないための空の見た目。</summary>
        private static Style PlainText()
        {
            if (_plain != null) return _plain;
            var style = new Style(typeof(TextBox));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.ForegroundProperty, DarkUi.Res("TextPrimary")));
            style.Setters.Add(new Setter(TextBoxBase.SelectionBrushProperty, DarkUi.Res("AccentBrush")));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            _plain = style;
            return style;
        }

        private static string Label(MessageBoxResult kind)
        {
            switch (kind)
            {
                case MessageBoxResult.Yes: return "はい";
                case MessageBoxResult.No: return "いいえ";
                case MessageBoxResult.Cancel: return "キャンセル";
                default: return "OK";
            }
        }

        private static Tuple<string, Brush> Glyph(MessageBoxImage image)
        {
            switch (image)
            {
                case MessageBoxImage.Warning: return Tuple.Create("", (Brush)new SolidColorBrush(Color.FromRgb(0xE8, 0xB3, 0x4A)));
                case MessageBoxImage.Error: return Tuple.Create("", (Brush)new SolidColorBrush(Color.FromRgb(0xE5, 0x6B, 0x6B)));
                case MessageBoxImage.Question: return Tuple.Create("", DarkUi.Res("AccentText"));
                case MessageBoxImage.Information: return Tuple.Create("", DarkUi.Res("AccentText"));
                default: return null;
            }
        }
    }
}
