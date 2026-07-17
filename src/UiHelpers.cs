using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexQuotaWidget
{
    internal static class Palette
    {
        public static readonly Brush Window = Brush("#F0121723");
        public static readonly Brush Card = Brush("#FF171E2C");
        public static readonly Brush CardHover = Brush("#FF1D2636");
        public static readonly Brush Border = Brush("#FF2B3547");
        public static readonly Brush BorderSoft = Brush("#FF242D3D");
        public static readonly Brush Track = Brush("#FF283244");
        public static readonly Brush Text = Brush("#FFF4F7FB");
        public static readonly Brush TextMuted = Brush("#FF8E9AAE");
        public static readonly Brush TextFaint = Brush("#FF68758A");
        public static readonly Brush Teal = Brush("#FF59E5C1");
        public static readonly Brush Amber = Brush("#FFF4C76C");
        public static readonly Brush Red = Brush("#FFFF7185");

        public static Brush Brush(string hex)
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
    }

    internal static class QuotaFormatting
    {
        public static string WindowName(RateLimitWindow window, string fallback)
        {
            if (window == null || !window.WindowDurationMinutes.HasValue)
            {
                return fallback;
            }

            long minutes = window.WindowDurationMinutes.Value;
            if (minutes == 60)
            {
                return "每小时额度";
            }

            if (minutes < 1440 && minutes % 60 == 0)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0} 小时额度", minutes / 60);
            }

            if (minutes == 1440)
            {
                return "每日额度";
            }

            if (minutes == 10080)
            {
                return "每周额度";
            }

            if (minutes > 1440 && minutes % 1440 == 0)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0} 天额度", minutes / 1440);
            }

            return fallback;
        }

        public static string Countdown(DateTime? resetTime)
        {
            if (!resetTime.HasValue)
            {
                return "重置时间待同步";
            }

            TimeSpan remaining = resetTime.Value - DateTime.Now;
            if (remaining.TotalSeconds <= 0)
            {
                return "即将重置";
            }

            if (remaining.TotalDays >= 1)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0} 天 {1} 小时后重置", (int)remaining.TotalDays, remaining.Hours);
            }

            if (remaining.TotalHours >= 1)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0} 小时 {1} 分后重置", (int)remaining.TotalHours, remaining.Minutes);
            }

            if (remaining.TotalMinutes >= 1)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0} 分 {1} 秒后重置", remaining.Minutes, remaining.Seconds);
            }

            return string.Format(CultureInfo.InvariantCulture, "{0} 秒后重置", Math.Max(1, remaining.Seconds));
        }

        public static string PlanName(string planType)
        {
            if (string.IsNullOrWhiteSpace(planType))
            {
                return "CODEX";
            }

            switch (planType.Trim().ToLowerInvariant())
            {
                case "plus": return "PLUS";
                case "pro": return "PRO";
                case "prolite": return "PRO LITE";
                case "team": return "TEAM";
                case "business": return "BUSINESS";
                case "enterprise": return "ENTERPRISE";
                case "edu": return "EDU";
                case "free": return "FREE";
                case "go": return "GO";
                default: return planType.Replace('_', ' ').ToUpperInvariant();
            }
        }
    }

    internal sealed class QuotaRow
    {
        private readonly TextBlock _name;
        private readonly TextBlock _remaining;
        private readonly TextBlock _reset;
        private readonly Border _track;
        private readonly Border _fill;
        private RateLimitWindow _window;

        public QuotaRow()
        {
            Root = new Border();
            Root.Background = Palette.Card;
            Root.BorderBrush = Palette.BorderSoft;
            Root.BorderThickness = new Thickness(1);
            Root.CornerRadius = new CornerRadius(11);
            Root.Padding = new Thickness(13, 11, 13, 10);
            Root.Margin = new Thickness(0, 0, 0, 9);

            StackPanel stack = new StackPanel();
            Root.Child = stack;

            Grid header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stack.Children.Add(header);

            _name = new TextBlock();
            _name.Foreground = Palette.Text;
            _name.FontFamily = new FontFamily("Microsoft YaHei UI");
            _name.FontSize = 13;
            _name.FontWeight = FontWeights.SemiBold;
            _name.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(_name);

            _remaining = new TextBlock();
            _remaining.Foreground = Palette.Teal;
            _remaining.FontFamily = new FontFamily("Segoe UI");
            _remaining.FontSize = 14;
            _remaining.FontWeight = FontWeights.Bold;
            _remaining.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_remaining, 1);
            header.Children.Add(_remaining);

            _track = new Border();
            _track.Height = 7;
            _track.Margin = new Thickness(0, 10, 0, 7);
            _track.Background = Palette.Track;
            _track.CornerRadius = new CornerRadius(4);
            _track.ClipToBounds = true;
            _track.HorizontalAlignment = HorizontalAlignment.Stretch;
            stack.Children.Add(_track);

            Grid progressLayer = new Grid();
            _track.Child = progressLayer;

            _fill = new Border();
            _fill.Background = Palette.Teal;
            _fill.CornerRadius = new CornerRadius(4);
            _fill.HorizontalAlignment = HorizontalAlignment.Left;
            progressLayer.Children.Add(_fill);

            _reset = new TextBlock();
            _reset.Foreground = Palette.TextMuted;
            _reset.FontFamily = new FontFamily("Microsoft YaHei UI");
            _reset.FontSize = 11;
            stack.Children.Add(_reset);

            _track.SizeChanged += delegate { UpdateProgressWidth(); };
            Root.Visibility = Visibility.Collapsed;
        }

        public Border Root { get; private set; }

        public void Update(RateLimitWindow window, string fallbackName)
        {
            _window = window;
            if (window == null)
            {
                Root.Visibility = Visibility.Collapsed;
                return;
            }

            Root.Visibility = Visibility.Visible;
            _name.Text = QuotaFormatting.WindowName(window, fallbackName);
            _remaining.Text = string.Format(CultureInfo.InvariantCulture, "{0}%", window.RemainingPercent);
            Brush color = window.RemainingPercent >= 50 ? Palette.Teal : (window.RemainingPercent >= 20 ? Palette.Amber : Palette.Red);
            _remaining.Foreground = color;
            _fill.Background = color;
            Root.ToolTip = string.Format(CultureInfo.InvariantCulture, "已使用 {0}%", window.UsedPercent);
            UpdateCountdown();
            UpdateProgressWidth();
        }

        public void UpdateCountdown()
        {
            if (_window == null)
            {
                return;
            }

            DateTime? reset = _window.ResetTimeLocal;
            _reset.Text = QuotaFormatting.Countdown(reset);
            _reset.ToolTip = reset.HasValue ? "重置时间：" + reset.Value.ToString("yyyy-MM-dd HH:mm:ss") : null;
        }

        private void UpdateProgressWidth()
        {
            if (_window == null)
            {
                _fill.Width = 0;
                return;
            }

            double available = _track.ActualWidth;
            if (double.IsNaN(available) || available <= 0)
            {
                return;
            }

            double width = available * _window.RemainingPercent / 100.0;
            _fill.Width = _window.RemainingPercent > 0 ? Math.Max(3, width) : 0;
        }
    }
}
