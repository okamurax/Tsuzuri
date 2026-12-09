using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Tsuzuri.Views
{
    // BrowserView の一部: 見た目を Chrome に寄せるための部品（2026-12-09。利用者の希望: 色味は今のままで、デザインは Chrome に寄せる。フォルダのアイコンなど）。
    // 丸いボタン（戻る・進む・読み込み直す・☆・⋮）、お気に入りの丸みのあるボタン、Chrome の形のフォルダのアイコン。
    public sealed partial class BrowserView
    {
        private static Style _roundStyle;

        /// <summary>Chrome のツールバーのボタン（地は無く、上に乗ると薄く明るい丸、押すともう少し明るい。使えないときは薄く）。</summary>
        private static Style RoundStyle
        {
            get
            {
                if (_roundStyle != null) return _roundStyle;
                const string xaml =
                    "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
                    "<Setter Property='Background' Value='Transparent'/>" +
                    "<Setter Property='BorderThickness' Value='0'/>" +
                    "<Setter Property='Focusable' Value='False'/>" +
                    "<Setter Property='Cursor' Value='Hand'/>" +
                    "<Setter Property='Template'><Setter.Value>" +
                    "<ControlTemplate TargetType='Button'>" +
                    "<Border x:Name='b' Background='{TemplateBinding Background}' CornerRadius='14' Padding='{TemplateBinding Padding}' SnapsToDevicePixels='True'>" +
                    "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
                    "<ControlTemplate.Triggers>" +
                    "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#22FFFFFF'/></Trigger>" +
                    "<Trigger Property='IsPressed' Value='True'><Setter TargetName='b' Property='Background' Value='#38FFFFFF'/></Trigger>" +
                    "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='b' Property='Opacity' Value='0.38'/></Trigger>" +
                    "</ControlTemplate.Triggers></ControlTemplate>" +
                    "</Setter.Value></Setter></Style>";
                _roundStyle = (Style)XamlReader.Parse(xaml);
                return _roundStyle;
            }
        }

        /// <summary>アイコンだけの丸いボタン（Segoe MDL2 Assets の字）。</summary>
        private static Button IconButton(string glyph, string tip, double size = 14)
        {
            return new Button
            {
                Style = RoundStyle,
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                Margin = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = tip,
                Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = size, Foreground = DarkUi.Res("TextPrimary"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
        }

        private static void SetGlyph(Button button, string glyph, Brush color = null)
        {
            var text = button.Content as TextBlock;
            if (text == null) return;
            text.Text = glyph;
            text.Foreground = color ?? DarkUi.Res("TextPrimary");
        }

        /// <summary>Chrome のお気に入りバーのフォルダ（線だけのフォルダ。16 点）。</summary>
        private static FrameworkElement FolderIcon()
        {
            return new Path
            {
                Data = Geometry.Parse("M2.5,4.5 A1.5,1.5 0 0 1 4,3 L6.4,3 L8,4.6 L12,4.6 A1.5,1.5 0 0 1 13.5,6.1 L13.5,11.5 A1.5,1.5 0 0 1 12,13 L4,13 A1.5,1.5 0 0 1 2.5,11.5 Z"),
                Stroke = DarkUi.Res("TextMuted"),
                StrokeThickness = 1.3,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 16,
                Height = 16,
                Stretch = Stretch.None,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
            };
        }

        // Segoe MDL2 Assets の字
        private const string GlyphBack = "", GlyphForward = "", GlyphReload = "", GlyphCancel = "",
                             GlyphLock = "", GlyphInfo = "", GlyphSearch = "", GlyphStar = "", GlyphStarFilled = "", GlyphMore = "";
    }
}
