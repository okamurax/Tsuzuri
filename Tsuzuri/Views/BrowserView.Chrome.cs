using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Tsuzuri.Views
{
    // BrowserView の一部: 見た目を Chrome に寄せるための部品（2026-12-09。利用者の希望: 色味は今のままで、デザインは Chrome に寄せる。フォルダのアイコンなど）。
    // 丸いボタン（戻る・進む・読み込み直す・☆・右上のアイコンのボタン）、お気に入りのフォルダを開いたときの Chrome の形のメニュー、お気に入りの丸みのあるボタン、Chrome の形のフォルダのアイコン。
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

        private static Style _menuStyle, _menuItemStyle, _separatorStyle;

        /// <summary>
        /// Chrome のお気に入りのフォルダを開いたときの形のメニュー（2026-12-12。利用者の希望: フォルダの開閉のデザインを Chrome に寄せる）。
        /// 角の丸い暗い板に影、項目はアイコン 16 点と字 13 点で、上に乗ると薄く明るい。名前の無い項目はアイコンだけ（Chrome と同じ）。
        /// 中のフォルダ（サブメニュー）も同じ形（Resources の既定のスタイルが、開いた先の項目にも効く）。色は今のまま（ダウンロードの一覧と同じ地と縁）。
        /// </summary>
        private static ContextMenu ChromeMenu()
        {
            if (_menuStyle == null)
            {
                const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
                _menuStyle = (Style)XamlReader.Parse(
                    "<Style " + ns + " TargetType='ContextMenu'>" +
                    "<Setter Property='OverridesDefaultStyle' Value='True'/>" +
                    "<Setter Property='HasDropShadow' Value='False'/>" +
                    "<Setter Property='Foreground' Value='{DynamicResource TextPrimary}'/>" +
                    "<Setter Property='FontSize' Value='13'/>" +
                    "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ContextMenu'>" +
                    MenuPanel() +
                    "</ControlTemplate></Setter.Value></Setter></Style>");
                _menuItemStyle = (Style)XamlReader.Parse(
                    "<Style " + ns + " TargetType='MenuItem'>" +
                    "<Setter Property='OverridesDefaultStyle' Value='True'/>" +
                    "<Setter Property='Foreground' Value='{DynamicResource TextPrimary}'/>" +
                    "<Setter Property='FocusVisualStyle' Value='{x:Null}'/>" +
                    "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='MenuItem'>" +
                    "<Border x:Name='Bd' Background='Transparent' Padding='12,0,14,0' MinHeight='32' SnapsToDevicePixels='True'>" +
                    "<Grid>" +
                    "<Grid.ColumnDefinitions><ColumnDefinition Width='Auto'/><ColumnDefinition Width='*'/><ColumnDefinition Width='Auto'/><ColumnDefinition Width='Auto'/></Grid.ColumnDefinitions>" +
                    "<ContentPresenter x:Name='Icon' ContentSource='Icon' Width='16' Height='16' Margin='0,0,12,0' VerticalAlignment='Center'/>" +
                    "<ContentPresenter x:Name='Head' Grid.Column='1' ContentSource='Header' RecognizesAccessKey='False' MaxWidth='320' VerticalAlignment='Center'>" +
                    "<ContentPresenter.Resources><Style TargetType='TextBlock'><Setter Property='TextTrimming' Value='CharacterEllipsis'/></Style></ContentPresenter.Resources></ContentPresenter>" +
                    "<TextBlock Grid.Column='2' Text='{TemplateBinding InputGestureText}' Margin='24,0,0,0' VerticalAlignment='Center' Foreground='{DynamicResource TextMuted}'/>" +
                    "<Path x:Name='Arrow' Grid.Column='3' Data='M0,0 L4,4 L0,8' Stroke='{DynamicResource TextMuted}' StrokeThickness='1.3' Margin='14,0,0,0' VerticalAlignment='Center' Visibility='Collapsed'/>" +
                    "<Popup x:Name='PART_Popup' PlacementTarget='{Binding ElementName=Bd}' Placement='Right' HorizontalOffset='2' VerticalOffset='-7' AllowsTransparency='True' Focusable='False' PopupAnimation='None' " +
                    "IsOpen='{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}'>" +
                    MenuPanel() +
                    "</Popup>" +
                    "</Grid></Border>" +
                    "<ControlTemplate.Triggers>" +
                    "<Trigger Property='Icon' Value='{x:Null}'><Setter TargetName='Icon' Property='Visibility' Value='Hidden'/></Trigger>" +
                    "<Trigger Property='Header' Value=''><Setter TargetName='Icon' Property='Margin' Value='0'/><Setter TargetName='Head' Property='Visibility' Value='Collapsed'/></Trigger>" +
                    "<Trigger Property='Role' Value='SubmenuHeader'><Setter TargetName='Arrow' Property='Visibility' Value='Visible'/></Trigger>" +
                    "<Trigger Property='IsHighlighted' Value='True'><Setter TargetName='Bd' Property='Background' Value='#22FFFFFF'/></Trigger>" +
                    "<Trigger Property='IsSubmenuOpen' Value='True'><Setter TargetName='Bd' Property='Background' Value='#22FFFFFF'/></Trigger>" +
                    "<Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger>" +
                    "</ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>");
                _separatorStyle = (Style)XamlReader.Parse(
                    "<Style " + ns + " TargetType='Separator'>" +
                    "<Setter Property='OverridesDefaultStyle' Value='True'/>" +
                    "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Separator'>" +
                    "<Border Height='1' Margin='0,6' Background='{DynamicResource BorderBrushSoft}' SnapsToDevicePixels='True'/>" +
                    "</ControlTemplate></Setter.Value></Setter></Style>");
            }
            var menu = new ContextMenu { Style = _menuStyle };
            menu.Resources.Add(typeof(MenuItem), _menuItemStyle);
            menu.Resources.Add(MenuItem.SeparatorStyleKey, _separatorStyle);
            return menu;
        }

        /// <summary>メニューの板（角の丸い地・縁・影。影の分だけ右下を空ける）。メニューと、中のフォルダの開いた先で共通。</summary>
        private static string MenuPanel()
        {
            return "<Border Background='{DynamicResource SidebarBackground}' BorderBrush='{DynamicResource BorderBrushSoft}' BorderThickness='1' CornerRadius='8' Padding='0,6' Margin='0,0,10,10' SnapsToDevicePixels='True'>" +
                   "<Border.Effect><DropShadowEffect BlurRadius='12' ShadowDepth='3' Opacity='0.45' Color='Black'/></Border.Effect>" +
                   "<ScrollViewer Focusable='False' VerticalScrollBarVisibility='Auto' HorizontalScrollBarVisibility='Disabled' MaxHeight='640'>" +
                   "<ItemsPresenter KeyboardNavigation.DirectionalNavigation='Cycle'/></ScrollViewer></Border>";
        }

        /// <summary>お気に入りのフォルダの印（Chrome の形の、線だけのフォルダ。16 点）。</summary>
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
                             GlyphLock = "", GlyphInfo = "", GlyphSearch = "", GlyphStar = "", GlyphStarFilled = "", GlyphAdd = "\uE710", GlyphDelete = "\uE74D",
                             GlyphNewFolder = "\uE8F4", GlyphChevronDown = "\uE70D", GlyphChevronRight = "\uE76C";
    }
}
