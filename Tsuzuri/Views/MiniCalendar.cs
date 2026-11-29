using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 日を1つ選ぶ小さなカレンダー（2026-11-29。メーラーの「カレンダーに登録」。利用者の指摘で、WPF の標準の Calendar（白い地・毎月1日にキーボードの選び先の青い囲い）から、
    /// 本体のカレンダーと同じ色の自前のものにした）。上に ◀ 年月 ▶、曜日の段（日曜は赤・土曜は青）、6 週分の日。今日は青い枠、ほかの月の日は薄く、載せると地が付く。押した日で Chosen。
    /// </summary>
    public sealed class MiniCalendar : Border
    {
        private static readonly Brush SundayText = Freeze(Color.FromRgb(0xE0, 0x7A, 0x7A));
        private static readonly Brush SaturdayText = Freeze(Color.FromRgb(0x72, 0xA4, 0xE0));
        private static readonly CultureInfo Japanese = CultureInfo.GetCultureInfo("ja-JP");

        private readonly TextBlock _title = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        private readonly UniformGrid _days = new UniformGrid { Columns = 7, Rows = 6 };
        private DateTime _month;

        /// <summary>日を押した。</summary>
        public event Action<DateTime> Chosen;

        public MiniCalendar()
        {
            _month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            _title.Foreground = DarkUi.Res("TextPrimary");

            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var previous = Arrow("", "前の月", -1);
            var next = Arrow("", "次の月", 1);
            DockPanel.SetDock(previous, Dock.Left);
            DockPanel.SetDock(next, Dock.Right);
            head.Children.Add(previous);
            head.Children.Add(next);
            head.Children.Add(_title);

            var week = new UniformGrid { Columns = 7, Margin = new Thickness(0, 0, 0, 2) };
            var names = new[] { "日", "月", "火", "水", "木", "金", "土" };
            for (var i = 0; i < 7; i++)
                week.Children.Add(new TextBlock
                {
                    Text = names[i],
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = i == 0 ? SundayText : i == 6 ? SaturdayText : DarkUi.Res("TextMuted"),
                });

            var panel = new StackPanel { Width = 7 * 30 };
            panel.Children.Add(head);
            panel.Children.Add(week);
            panel.Children.Add(_days);
            Child = panel;
            Fill();
        }

        private Border Arrow(string glyph, string tip, int step)
        {
            var text = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11, Foreground = DarkUi.Res("TextMuted"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var arrow = new Border { Width = 26, Height = 24, CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip, Child = text };
            arrow.MouseEnter += delegate { arrow.Background = DarkUi.Res("HoverFill"); };
            arrow.MouseLeave += delegate { arrow.Background = Brushes.Transparent; };
            arrow.MouseLeftButtonUp += (sender, e) =>
            {
                e.Handled = true;
                _month = _month.AddMonths(step);
                Fill();
            };
            return arrow;
        }

        private void Fill()
        {
            _title.Text = _month.ToString("yyyy年M月", Japanese);
            _days.Children.Clear();
            var first = _month.AddDays(-(int)_month.DayOfWeek);
            for (var i = 0; i < 42; i++)
            {
                var date = first.AddDays(i);
                var inMonth = date.Month == _month.Month;
                var today = date == DateTime.Today;
                var column = i % 7;
                var text = new TextBlock
                {
                    Text = date.Day.ToString(CultureInfo.InvariantCulture),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = column == 0 ? SundayText : column == 6 ? SaturdayText : DarkUi.Res("TextPrimary"),
                    Opacity = inMonth ? 1 : 0.4,
                    FontWeight = today ? FontWeights.SemiBold : FontWeights.Normal,
                };
                var cell = new Border
                {
                    Height = 26,
                    Margin = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Background = Brushes.Transparent,
                    BorderBrush = today ? DarkUi.Res("AccentBrush") : Brushes.Transparent,
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = date.ToString("yyyy/M/d (ddd)", Japanese) + (today ? "（今日）" : string.Empty),
                    Child = text,
                };
                var chosen = date;
                cell.MouseEnter += delegate { cell.Background = DarkUi.Res("HoverFill"); };
                cell.MouseLeave += delegate { cell.Background = Brushes.Transparent; };
                cell.MouseLeftButtonUp += (sender, e) =>
                {
                    e.Handled = true;
                    var handler = Chosen;
                    if (handler != null) handler(chosen);
                };
                _days.Children.Add(cell);
            }
        }

        private static Brush Freeze(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
