using System;
using System.Windows;
using System.Windows.Controls;

namespace Tsuzuri.Views
{
    /// <summary>
    /// ビューワーのウィンドウ（PDF・Excel）の、タブの並びの右に置く部品（2026-12-18。前は PdfHost.PdfButton を Excel ビューワーも使っていた）。
    /// </summary>
    internal static class ViewerControls
    {
        /// <summary>タブの並びの右のボタン（図エディタ・表エディタと同じ形）。</summary>
        public static Button ToolButton(string text, string tip, Action click)
        {
            var button = new Button
            {
                Content = text,
                ToolTip = tip,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 2),
                Focusable = false,
                Style = Application.Current.TryFindResource("ToolButton") as Style,
            };
            button.Click += delegate { click(); };
            return button;
        }
    }
}
