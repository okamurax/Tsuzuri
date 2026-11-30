using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 確かめを、別の窓でなく、この画面の中の帯で尋ねる（2026-11-30。利用者の判断）。
    // 確かめを別の窓（ShowDialog）で出すと、Windows が Tsuzuri の全部の画面を使えなくし、見えなくしてある画面がバラけてちらつき、
    // 前に出る画面が替わってメーラーが閉じたように見えた。帯は下の帯（状態の段）のすぐ上に出し、答えるまで、この画面のほかの所（ツールバー・タブ・
    // 本文・AI の欄・メーラー。ブラウザの部品も）を押せなくし（見た目は変えない。ブラウザの部品だけは窓ごと使えなくする）、帯の外へのキーと Ctrl・Alt のキーを止め、画面を閉じるのも止める。
    // 帯は、上の二段（ツールバーと画面の一覧）に重ねて出す（2026-11-30。利用者の指摘: 下に差し込むと、本文や AI の欄が押し上げられた。
    // 差し込むと本文と AI の欄の高さが変わり、AI の端末は行の数が変わって Claude Code が描き直すので、重ねるほうが崩れにくい）。
    // 上の二段の下には WebView2 が無いので、重ねても隠れない（AI の欄やメールの本文の WebView2 は、WPF の絵より必ず上に出るので、そこに重ねると帯が欠ける）。
    // 文が長くて上の二段に入らないときだけ、今までどおり下の帯（状態の段）のすぐ上に差し込む。
    // 帯にできないとき（まだ出していない・見えなくしてある・閉じている最中・もう帯を出している）は、今までどおり別の窓で尋ねる（Views/DarkUi.cs の Dialog）。
    public partial class MainWindow
    {
        /// <summary>出している確かめの帯（無ければ null）。</summary>
        private UIElement _confirmBar;

        /// <summary>帯を重ねているときの、重ねる層（差し込んだときは null）。</summary>
        private ConfirmLayer _confirmLayer;

        /// <summary>上の二段に重ねて帯を出す層（AdornerLayer に置く。下の部品の並びと大きさは変わらない）。</summary>
        private sealed class ConfirmLayer : Adorner
        {
            private readonly UIElement _bar;
            private readonly double _height;

            public ConfirmLayer(UIElement adorned, UIElement bar, double height) : base(adorned)
            {
                _bar = bar;
                _height = height;
                AddVisualChild(bar);
            }

            protected override int VisualChildrenCount { get { return 1; } }

            protected override Visual GetVisualChild(int index) { return _bar; }

            protected override Size MeasureOverride(Size constraint)
            {
                _bar.Measure(new Size(AdornedElement.RenderSize.Width, _height));
                return AdornedElement.RenderSize;
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                _bar.Arrange(new Rect(0, 0, finalSize.Width, _height));
                return finalSize;
            }
        }

        /// <summary>上に付いている段（ツールバーと画面の一覧）の高さの合計。</summary>
        private static double TopBarsHeight(DockPanel root)
        {
            var height = 0.0;
            for (var i = 0; i < root.Children.Count - 1; i++)
            {
                var child = root.Children[i];
                if (child.Visibility == Visibility.Visible && DockPanel.GetDock(child) == Dock.Top) height += child.RenderSize.Height;
            }
            return height;
        }

        /// <summary>帯を出している間、使えなくしたブラウザの部品（帯を外したら戻す）。</summary>
        private readonly List<UIElement> _confirmDisabled = new List<UIElement>();

        /// <summary>帯を出している間、押せなくした部分（帯を外したら戻す）。</summary>
        private readonly List<UIElement> _confirmUnhit = new List<UIElement>();

        /// <summary>中のブラウザの部品など、別の窓を埋め込んだ部品（HwndHost）を全部。</summary>
        private static List<System.Windows.Interop.HwndHost> HwndHostsIn(DependencyObject root)
        {
            var found = new List<System.Windows.Interop.HwndHost>();
            var stack = new Stack<DependencyObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                var host = node as System.Windows.Interop.HwndHost;
                if (host != null)
                {
                    found.Add(host);
                    continue;
                }
                if (!(node is System.Windows.Media.Visual) && !(node is System.Windows.Media.Media3D.Visual3D)) continue;
                var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
                for (var i = 0; i < count; i++) stack.Push(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
            }
            return found;
        }

        /// <summary>起動のときに一度だけ、共通の確かめ（Dialog）に、この画面の帯を使うように教える。</summary>
        private static void UseInlineConfirm()
        {
            Dialog.InlineHostOf = owner =>
            {
                var window = owner as MainWindow;
                return window != null ? window.ConfirmHost() : null;
            };
        }

        /// <summary>この画面に帯で尋ねられるなら、帯を置く場所。できなければ null（別の窓で尋ねる）。</summary>
        private Dialog.InlineHost ConfirmHost()
        {
            if (!IsLoaded || !IsOnScreen || _closing || _confirmBar != null || Dispatcher.HasShutdownStarted) return null;
            var root = Content as DockPanel;
            if (root == null || root.Children.Count == 0) return null;
            return new Dialog.InlineHost { Show = ShowConfirmBar, Hide = HideConfirmBar };
        }

        private void ShowConfirmBar(UIElement bar)
        {
            var root = (DockPanel)Content;
            // 見た目は変えずに、押せなくする（IsEnabled を切ると、アウトラインなどが使えないときの色に変わった。2026-11-30 の利用者の指摘）。
            // ブラウザの部品（WebView2 などの HwndHost）は別の窓なので、押せなくするだけでは止まらない。それだけは IsEnabled を切る（窓ごと使えなくなる。中の絵は変わらない）
            _confirmDisabled.Clear();
            _confirmUnhit.Clear();
            foreach (UIElement child in root.Children)
            {
                if (!child.IsHitTestVisible) continue;
                child.IsHitTestVisible = false;
                _confirmUnhit.Add(child);
                foreach (var host in HwndHostsIn(child))
                {
                    if (!host.IsEnabled) continue;
                    host.IsEnabled = false;
                    _confirmDisabled.Add(host);
                }
            }
            _confirmBar = bar;
            var top = TopBarsHeight(root);
            var border = bar as Border;
            var layer = AdornerLayer.GetAdornerLayer(root);
            bar.Measure(new Size(root.ActualWidth, double.PositiveInfinity));
            if (layer != null && border != null && top > 0 && bar.DesiredSize.Height <= top)
            {
                // 上の二段に重ねる。縁の色の線は下側に付け、中身は縦の真ん中に置く
                border.BorderThickness = new Thickness(0, 0, 0, 2);
                var inner = border.Child as FrameworkElement;
                if (inner != null) inner.VerticalAlignment = VerticalAlignment.Center;
                _confirmLayer = new ConfirmLayer(root, bar, top);
                layer.Add(_confirmLayer);
            }
            else
            {
                DockPanel.SetDock(bar, Dock.Bottom);
                // 本文（最後の子。残りを埋める）より前に、下に付ける: ステータスバーのすぐ上に出る
                root.Children.Insert(root.Children.Count - 1, bar);
            }
            InputManager.Current.PreProcessInput += ConfirmKeys;
            Closing += RefuseCloseWhileConfirming;
        }

        private void HideConfirmBar()
        {
            InputManager.Current.PreProcessInput -= ConfirmKeys;
            Closing -= RefuseCloseWhileConfirming;
            var root = Content as DockPanel;
            if (_confirmLayer != null)
            {
                var layer = root != null ? AdornerLayer.GetAdornerLayer(root) : null;
                if (layer != null) layer.Remove(_confirmLayer);
                _confirmLayer = null;
            }
            else if (root != null && _confirmBar != null) root.Children.Remove(_confirmBar);
            _confirmBar = null;
            foreach (var child in _confirmDisabled) child.IsEnabled = true;
            _confirmDisabled.Clear();
            foreach (var child in _confirmUnhit) child.IsHitTestVisible = true;
            _confirmUnhit.Clear();
        }

        /// <summary>帯を出している間、この画面へのキーは、帯の中の Ctrl・Alt の付かないものだけを通す（画面全体のキー Ctrl+S・Alt+M などを動かさない）。</summary>
        private void ConfirmKeys(object sender, PreProcessInputEventArgs e)
        {
            if (_confirmBar == null) return;
            var key = e.StagingItem.Input as KeyEventArgs;
            var text = e.StagingItem.Input as TextCompositionEventArgs;   // 字の入力（日本語入力の確定など）はキーと別に届く
            if (key == null && text == null) return;
            var focused = Keyboard.FocusedElement as DependencyObject;
            var target = focused ?? e.StagingItem.Input.OriginalSource as DependencyObject;
            if (target == null) return;
            var owner = target is Window ? (Window)target : Window.GetWindow(target);
            if (!ReferenceEquals(owner, this)) return;   // ほかの窓（設定の窓など）へのキーは止めない
            var inside = focused != null && _confirmBar.IsAncestorOf(focused);
            var modified = key != null && ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0 || key.Key == Key.System);
            if (!inside || modified) e.Cancel();
        }

        private void RefuseCloseWhileConfirming(object sender, System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = true;
            Status("確かめの帯に答えてから閉じてください");
        }
    }
}
