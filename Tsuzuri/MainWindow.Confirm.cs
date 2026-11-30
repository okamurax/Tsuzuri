using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 確かめを、別の窓でなく、この画面の中の帯で尋ねる（2026-11-30。利用者の判断）。
    // 確かめを別の窓（ShowDialog）で出すと、Windows が Tsuzuri の全部の画面を使えなくし、見えなくしてある画面がバラけてちらつき、
    // 前に出る画面が替わってメーラーが閉じたように見えた。帯は下の帯（状態の段）のすぐ上に出し、答えるまで、この画面のほかの所（ツールバー・タブ・
    // 本文・AI の欄・メーラー。ブラウザの部品も）を使えなくし、帯の外へのキーと Ctrl・Alt のキーを止め、画面を閉じるのも止める。
    // 帯にできないとき（まだ出していない・見えなくしてある・閉じている最中・もう帯を出している）は、今までどおり別の窓で尋ねる（Views/DarkUi.cs の Dialog）。
    public partial class MainWindow
    {
        /// <summary>出している確かめの帯（無ければ null）。</summary>
        private UIElement _confirmBar;

        /// <summary>帯を出している間、使えなくした部分（帯を外したら戻す）。</summary>
        private readonly List<UIElement> _confirmDisabled = new List<UIElement>();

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
            _confirmDisabled.Clear();
            foreach (UIElement child in root.Children)
            {
                if (!child.IsEnabled) continue;
                child.IsEnabled = false;   // ブラウザの部品（HwndHost）も、窓ごと使えなくなる
                _confirmDisabled.Add(child);
            }
            DockPanel.SetDock(bar, Dock.Bottom);
            // 本文（最後の子。残りを埋める）より前に、下に付ける: ステータスバーのすぐ上に出る
            root.Children.Insert(root.Children.Count - 1, bar);
            _confirmBar = bar;
            InputManager.Current.PreProcessInput += ConfirmKeys;
            Closing += RefuseCloseWhileConfirming;
        }

        private void HideConfirmBar()
        {
            InputManager.Current.PreProcessInput -= ConfirmKeys;
            Closing -= RefuseCloseWhileConfirming;
            var root = Content as DockPanel;
            if (root != null && _confirmBar != null) root.Children.Remove(_confirmBar);
            _confirmBar = null;
            foreach (var child in _confirmDisabled) child.IsEnabled = true;
            _confirmDisabled.Clear();
        }

        /// <summary>帯を出している間、この画面へのキーは、帯の中の Ctrl・Alt の付かないものだけを通す（画面全体のキー Ctrl+S・Alt+M などを動かさない）。</summary>
        private void ConfirmKeys(object sender, PreProcessInputEventArgs e)
        {
            if (_confirmBar == null) return;
            var key = e.StagingItem.Input as KeyEventArgs;
            if (key == null) return;
            var focused = Keyboard.FocusedElement as DependencyObject;
            var target = focused ?? key.OriginalSource as DependencyObject;
            if (target == null) return;
            var owner = target is Window ? (Window)target : Window.GetWindow(target);
            if (!ReferenceEquals(owner, this)) return;   // ほかの窓（設定の窓など）へのキーは止めない
            var inside = focused != null && _confirmBar.IsAncestorOf(focused);
            var modified = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0 || key.Key == Key.System;
            if (!inside || modified) e.Cancel();
        }

        private void RefuseCloseWhileConfirming(object sender, System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = true;
            Status("確かめの帯に答えてから閉じてください");
        }
    }
}
