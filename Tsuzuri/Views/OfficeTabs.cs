using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Tsuzuri.Views
{
    /// <summary>
    /// Excel の一覧と Outlook の一覧を、タブで切り替えて出す（2026-11-26。利用者の判断。Tsuzuri と AiLink で同じファイルを使う。AiLink はリンクしてコンパイルする）。
    /// 上の段の左に「Excel」「Outlook」のタブ、右に今出している一覧のボタン（Excel は「更新」、Outlook は「最新にする」）。それぞれの一覧の見出しの段は外して、ここに置く（DetachHead）。
    /// 選んでいるシート・フォルダは、出していないほうも覚えたまま（タブは見た目を切り替えるだけ）。初めは Excel。
    /// </summary>
    public sealed class OfficeTabs : DockPanel
    {
        private readonly UIElement[] _views;
        private readonly FrameworkElement[] _refresh;
        private readonly TextBlock[] _tabs;
        private int _current = -1;

        /// <summary>タブを切り替えた（0 = Excel、1 = Outlook、2 = メール）。</summary>
        public event Action<int> Switched;

        /// <summary>
        /// extra を渡せば、Outlook の隣に3つめのタブを足す（Tsuzuri の自前のメーラーの「メール」。2026-11-28。SPEC 23章。AiLink には無いので、型はここでは決めない）。
        /// extraHead はタブの段の右に置くボタンの並び。
        /// </summary>
        public OfficeTabs(ExcelListView excel, OutlookListView outlook, string extraLabel = null, UIElement extra = null, FrameworkElement extraHead = null)
        {
            var more = extra != null && extraHead != null;
            _views = more ? new UIElement[] { excel, outlook, extra } : new UIElement[] { excel, outlook };
            _refresh = more ? new FrameworkElement[] { excel.DetachHead(), outlook.DetachHead(), extraHead } : new FrameworkElement[] { excel.DetachHead(), outlook.DetachHead() };
            _tabs = more ? new[] { Tab("Excel", 0), Tab("Outlook", 1), Tab(extraLabel ?? "?", 2) } : new[] { Tab("Excel", 0), Tab("Outlook", 1) };

            // 下の線と合わせて 32（左のアウトライン・右の AI の欄・カレンダーの上の段とそろえる。2026-12-03 の利用者の指摘。前は 30 で、線と合わせて 31 だった）
            var strip = new DockPanel { Margin = new Thickness(6, 0, 6, 0), Height = 31 };
            foreach (var button in _refresh)
            {
                DockPanel.SetDock(button, Dock.Right);
                strip.Children.Add(button);
            }
            var tabs = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var tab in _tabs) tabs.Children.Add((Border)tab.Parent);
            strip.Children.Add(tabs);
            var line = new Border { Child = strip, BorderBrush = Brush("BorderBrushSoft"), BorderThickness = new Thickness(0, 0, 0, 1) };
            DockPanel.SetDock(line, Dock.Top);
            Children.Add(line);

            var body = new Grid();
            foreach (var view in _views) body.Children.Add(view);
            Children.Add(body);

            Select(0);
        }

        /// <summary>今出しているタブ（0 = Excel、1 = Outlook、2 = メール）。</summary>
        public int Current
        {
            get { return _current; }
        }

        public void Select(int index)
        {
            if (index == _current) return;
            _current = index;
            for (var i = 0; i < _views.Length; i++)
            {
                var shown = i == index;
                _views[i].Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
                _refresh[i].Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
                _tabs[i].Foreground = shown ? Brush("TextPrimary") : Brush("TextMuted");
                _tabs[i].FontWeight = shown ? FontWeights.SemiBold : FontWeights.Normal;
                _tabs[i].TextDecorations = null;
                ((Border)_tabs[i].Parent).BorderBrush = shown ? Brush("AccentBrush") : Brushes.Transparent;
            }
            var switched = Switched;
            if (switched != null) switched(index);
        }

        private TextBlock Tab(string label, int index)
        {
            var text = new TextBlock
            {
                Text = label,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var border = new Border
            {
                Child = text,
                Padding = new Thickness(8, 0, 8, 0),
                BorderThickness = new Thickness(0, 0, 0, 2),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = label + " の一覧を出す（選んでいるものは、出していないほうも覚えたまま）",
            };
            border.MouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                Select(index);
            };
            return text;
        }

        private static Brush Brush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Gray;
        }
    }
}
