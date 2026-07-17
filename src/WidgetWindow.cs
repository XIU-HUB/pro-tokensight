using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace CodexQuotaWidget
{
    internal sealed class WidgetWindow : Window, IDisposable
    {
        private const double ExpandedWidth = 384;
        private const double BaseExpandedHeight = 234;
        private const double EnvironmentPanelHeight = 270;
        private const double CollapsedWidth = 240;
        private const double CollapsedHeight = 89;
        private const double WorkAreaMargin = 8;
        private const int HoverPollMilliseconds = 25;
        private const int TransitionMilliseconds = 160;

        private readonly CodexQuotaProvider _provider;
        private readonly EnvironmentInfoProvider _environmentProvider;
        private readonly WidgetSettings _settings;
        private readonly DispatcherTimer _clockTimer;
        private readonly DispatcherTimer _hoverTimer;
        private readonly QuotaRow _primaryRow;
        private readonly QuotaRow _secondaryRow;
        private readonly TextBlock _planText;
        private readonly TextBlock _compactPlanText;
        private readonly TextBlock _compactSummaryText;
        private readonly TextBlock _statusText;
        private readonly Ellipse _statusDot;
        private readonly Ellipse _compactStatusDot;
        private readonly Border _loadingCard;
        private readonly TextBlock _loadingTitle;
        private readonly TextBlock _loadingDetail;
        private readonly TextBlock _extrasText;
        private readonly TextBlock _environmentRefreshText;
        private readonly TextBlock _environmentChangesText;
        private readonly TextBlock _environmentRepositoryText;
        private readonly TextBlock _environmentBranchText;
        private readonly TextBlock _environmentGitHubText;
        private readonly TextBlock _environmentPlanText;
        private readonly TextBlock _environmentAgentsText;
        private readonly TextBlock _environmentProcessText;
        private readonly TextBlock _environmentSourcesText;
        private readonly Border _pinButton;
        private readonly Border _refreshButton;
        private readonly Border _closeButton;
        private readonly Grid _expandedHeader;
        private readonly Grid _compactHeader;
        private readonly Grid _contentPanel;
        private readonly ScrollViewer _contentScroller;
        private readonly Border _footer;
        private readonly RowDefinition _contentRow;
        private readonly RowDefinition _footerRow;
        private Forms.NotifyIcon _notifyIcon;
        private Forms.ToolStripMenuItem _visibilityMenuItem;
        private Forms.ToolStripMenuItem _topmostMenuItem;
        private Forms.ToolStripMenuItem _startupMenuItem;
        private Drawing.Icon _trayIcon;
        private QuotaSnapshot _snapshot;
        private EnvironmentSnapshot _environmentSnapshot;
        private CodexSessionSnapshot _sessionSnapshot;
        private bool _allowClose;
        private bool _disposed;
        private bool _shownTrayHint;
        private bool _isCollapsed;
        private bool _isAnimating;
        private bool _isDragging;
        private bool _suppressHoverTransitions;
        private bool _lastProviderError;
        private bool _isProviderBusy = true;
        private bool _hasCompactPosition;
        private int _transitionVersion;
        private int _hoverReconcileVersion;
        private double _expandedHeight = BaseExpandedHeight + EnvironmentPanelHeight;
        private double _compactLeft;
        private double _compactTop;

        public WidgetWindow(CodexQuotaProvider provider, WidgetSettings settings)
        {
            _provider = provider;
            _environmentProvider = new EnvironmentInfoProvider();
            _settings = settings;

            Title = "Codex 额度";
            Width = CollapsedWidth;
            Height = CollapsedHeight;
            MinWidth = CollapsedWidth;
            MinHeight = CollapsedHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = settings.AlwaysOnTop;
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;

            if (settings.HasPosition && IsFinite(settings.Left) && IsFinite(settings.Top))
            {
                Left = settings.Left;
                Top = settings.Top;
            }
            else
            {
                Rect workArea = SystemParameters.WorkArea;
                Left = workArea.Right - CollapsedWidth - 18;
                Top = workArea.Bottom - CollapsedHeight - 18;
            }

            Border shell = new Border();
            shell.Background = Palette.Window;
            shell.BorderBrush = Palette.Border;
            shell.BorderThickness = new Thickness(1);
            shell.CornerRadius = new CornerRadius(16);
            shell.Margin = new Thickness(12);
            shell.Cursor = Cursors.SizeAll;
            shell.Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 4,
                Opacity = 0.42
            };
            Content = shell;

            Grid layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(65) });
            _contentRow = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
            _footerRow = new RowDefinition { Height = new GridLength(40) };
            layout.RowDefinitions.Add(_contentRow);
            layout.RowDefinitions.Add(_footerRow);
            shell.Child = layout;

            Grid headerHost = new Grid();
            _expandedHeader = BuildHeader(out _planText, out _pinButton, out _refreshButton, out _closeButton);
            _compactHeader = BuildCompactHeader(out _compactPlanText, out _compactSummaryText, out _compactStatusDot);
            _compactHeader.Visibility = Visibility.Collapsed;
            headerHost.Children.Add(_expandedHeader);
            headerHost.Children.Add(_compactHeader);
            layout.Children.Add(headerHost);

            _contentPanel = new Grid();
            _contentPanel.Margin = new Thickness(16, 7, 16, 6);

            _contentScroller = new ScrollViewer();
            _contentScroller.Content = _contentPanel;
            _contentScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _contentScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            _contentScroller.PanningMode = PanningMode.VerticalOnly;
            _contentScroller.Focusable = false;
            Grid.SetRow(_contentScroller, 1);
            layout.Children.Add(_contentScroller);

            StackPanel quotaStack = new StackPanel();
            _contentPanel.Children.Add(quotaStack);

            _loadingCard = BuildLoadingCard(out _loadingTitle, out _loadingDetail);
            quotaStack.Children.Add(_loadingCard);

            _primaryRow = new QuotaRow();
            quotaStack.Children.Add(_primaryRow.Root);

            _secondaryRow = new QuotaRow();
            quotaStack.Children.Add(_secondaryRow.Root);

            _extrasText = new TextBlock();
            _extrasText.Foreground = Palette.TextMuted;
            _extrasText.FontFamily = new FontFamily("Microsoft YaHei UI");
            _extrasText.FontSize = 11;
            _extrasText.Margin = new Thickness(4, -1, 4, 3);
            _extrasText.TextTrimming = TextTrimming.CharacterEllipsis;
            _extrasText.Visibility = Visibility.Collapsed;
            quotaStack.Children.Add(_extrasText);

            Border environmentCard = BuildEnvironmentCard(
                out _environmentRefreshText,
                out _environmentChangesText,
                out _environmentRepositoryText,
                out _environmentBranchText,
                out _environmentGitHubText,
                out _environmentPlanText,
                out _environmentAgentsText,
                out _environmentProcessText,
                out _environmentSourcesText);
            quotaStack.Children.Add(environmentCard);

            _footer = BuildFooter(out _statusDot, out _statusText);
            Grid.SetRow(_footer, 2);
            layout.Children.Add(_footer);

            _provider.SnapshotReceived += ProviderSnapshotReceived;
            _provider.StatusChanged += ProviderStatusChanged;
            _provider.SessionSnapshotReceived += SessionSnapshotReceived;
            _environmentProvider.SnapshotReceived += EnvironmentSnapshotReceived;

            _clockTimer = new DispatcherTimer(DispatcherPriority.Background);
            _clockTimer.Interval = TimeSpan.FromSeconds(1);
            _clockTimer.Tick += ClockTick;
            _clockTimer.Start();

            _hoverTimer = new DispatcherTimer(DispatcherPriority.Input);
            _hoverTimer.Interval = TimeSpan.FromMilliseconds(HoverPollMilliseconds);
            _hoverTimer.Tick += HoverTimerTick;

            Loaded += WindowLoaded;
            Closing += WindowClosing;
            MouseEnter += WindowMouseEnter;
            MouseLeave += WindowMouseLeave;
            MouseLeftButtonDown += WindowMouseLeftButtonDown;
            SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
            _isCollapsed = true;
            ApplyCollapsedLayout(true);
            CreateTrayIcon();
            UpdateTopmostVisual();
        }

        private Grid BuildHeader(out TextBlock planText, out Border pinButton, out Border refreshButton, out Border closeButton)
        {
            Grid header = new Grid();
            header.Margin = new Thickness(16, 12, 10, 8);
            header.Cursor = Cursors.SizeAll;
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(43) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Border logo = new Border();
            logo.Width = 36;
            logo.Height = 36;
            logo.CornerRadius = new CornerRadius(10);
            logo.VerticalAlignment = VerticalAlignment.Center;
            logo.Background = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#FF66E6C1"),
                (Color)ColorConverter.ConvertFromString("#FF75A8FF"),
                45);
            TextBlock logoText = new TextBlock();
            logoText.Text = "C";
            logoText.FontFamily = new FontFamily("Segoe UI");
            logoText.FontSize = 20;
            logoText.FontWeight = FontWeights.Bold;
            logoText.Foreground = Palette.Brush("#FF0E1722");
            logoText.HorizontalAlignment = HorizontalAlignment.Center;
            logoText.VerticalAlignment = VerticalAlignment.Center;
            logo.Child = logoText;
            header.Children.Add(logo);

            StackPanel titleStack = new StackPanel();
            titleStack.Orientation = Orientation.Horizontal;
            titleStack.VerticalAlignment = VerticalAlignment.Center;
            titleStack.ClipToBounds = true;
            Grid.SetColumn(titleStack, 1);
            header.Children.Add(titleStack);

            TextBlock title = new TextBlock();
            title.Text = "Codex 额度";
            title.Foreground = Palette.Text;
            title.FontFamily = new FontFamily("Microsoft YaHei UI");
            title.FontSize = 15;
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            titleStack.Children.Add(title);

            Border planPill = new Border();
            planPill.Background = Palette.Brush("#1F59E5C1");
            planPill.BorderBrush = Palette.Brush("#4559E5C1");
            planPill.BorderThickness = new Thickness(1);
            planPill.CornerRadius = new CornerRadius(6);
            planPill.Padding = new Thickness(6, 2, 6, 2);
            planPill.Margin = new Thickness(8, 1, 0, 0);
            planPill.VerticalAlignment = VerticalAlignment.Center;
            planPill.MaxWidth = 76;
            titleStack.Children.Add(planPill);

            planText = new TextBlock();
            planText.Text = "CODEX";
            planText.Foreground = Palette.Teal;
            planText.FontFamily = new FontFamily("Segoe UI");
            planText.FontWeight = FontWeights.Bold;
            planText.FontSize = 9;
            planText.VerticalAlignment = VerticalAlignment.Center;
            planText.MaxWidth = 62;
            planText.TextTrimming = TextTrimming.CharacterEllipsis;
            planPill.Child = planText;

            pinButton = CreateIconButton("⌖", "始终置顶", ToggleTopmost);
            pinButton.MouseLeave += delegate { UpdateTopmostVisual(); };
            Grid.SetColumn(pinButton, 2);
            header.Children.Add(pinButton);

            refreshButton = CreateIconButton("↻", "立即刷新", RefreshClicked);
            Grid.SetColumn(refreshButton, 3);
            header.Children.Add(refreshButton);

            closeButton = CreateIconButton("×", "隐藏到托盘", CloseClicked);
            Grid.SetColumn(closeButton, 4);
            header.Children.Add(closeButton);
            return header;
        }

        private static Grid BuildCompactHeader(out TextBlock planText, out TextBlock summaryText, out Ellipse statusDot)
        {
            Grid header = new Grid();
            header.Margin = new Thickness(8, 12, 8, 8);
            header.Cursor = Cursors.SizeAll;
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(43) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

            Border logo = new Border();
            logo.Width = 36;
            logo.Height = 36;
            logo.CornerRadius = new CornerRadius(10);
            logo.VerticalAlignment = VerticalAlignment.Center;
            logo.Background = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#FF66E6C1"),
                (Color)ColorConverter.ConvertFromString("#FF75A8FF"),
                45);

            TextBlock logoText = new TextBlock();
            logoText.Text = "C";
            logoText.FontFamily = new FontFamily("Segoe UI");
            logoText.FontSize = 20;
            logoText.FontWeight = FontWeights.Bold;
            logoText.Foreground = Palette.Brush("#FF0E1722");
            logoText.HorizontalAlignment = HorizontalAlignment.Center;
            logoText.VerticalAlignment = VerticalAlignment.Center;
            logo.Child = logoText;
            header.Children.Add(logo);

            Grid identity = new Grid();
            identity.VerticalAlignment = VerticalAlignment.Center;
            identity.ClipToBounds = true;
            identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(identity, 1);
            header.Children.Add(identity);

            TextBlock title = new TextBlock();
            title.Text = "Codex";
            title.Foreground = Palette.Text;
            title.FontFamily = new FontFamily("Microsoft YaHei UI");
            title.FontSize = 14;
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            identity.Children.Add(title);

            Border planPill = new Border();
            planPill.Background = Palette.Brush("#1F59E5C1");
            planPill.BorderBrush = Palette.Brush("#4559E5C1");
            planPill.BorderThickness = new Thickness(1);
            planPill.CornerRadius = new CornerRadius(6);
            planPill.Padding = new Thickness(5, 2, 5, 2);
            planPill.Margin = new Thickness(6, 1, 0, 0);
            planPill.VerticalAlignment = VerticalAlignment.Center;
            planPill.HorizontalAlignment = HorizontalAlignment.Left;
            planPill.MaxWidth = 54;
            Grid.SetColumn(planPill, 1);
            identity.Children.Add(planPill);

            planText = new TextBlock();
            planText.Text = "CODEX";
            planText.Foreground = Palette.Teal;
            planText.FontFamily = new FontFamily("Segoe UI");
            planText.FontWeight = FontWeights.Bold;
            planText.FontSize = 8;
            planText.MaxWidth = 44;
            planText.TextTrimming = TextTrimming.CharacterEllipsis;
            planText.VerticalAlignment = VerticalAlignment.Center;
            planPill.Child = planText;

            StackPanel summary = new StackPanel();
            summary.Orientation = Orientation.Horizontal;
            summary.VerticalAlignment = VerticalAlignment.Center;
            summary.Margin = new Thickness(4, 0, 0, 0);
            Grid.SetColumn(summary, 2);
            header.Children.Add(summary);

            statusDot = new Ellipse();
            statusDot.Width = 6;
            statusDot.Height = 6;
            statusDot.Fill = Palette.Amber;
            statusDot.Margin = new Thickness(0, 1, 6, 0);
            statusDot.VerticalAlignment = VerticalAlignment.Center;
            summary.Children.Add(statusDot);

            summaryText = new TextBlock();
            summaryText.Text = "同步中";
            summaryText.Foreground = Palette.TextMuted;
            summaryText.FontFamily = new FontFamily("Microsoft YaHei UI");
            summaryText.FontSize = 12;
            summaryText.FontWeight = FontWeights.SemiBold;
            summaryText.MaxWidth = 48;
            summaryText.TextTrimming = TextTrimming.CharacterEllipsis;
            summaryText.VerticalAlignment = VerticalAlignment.Center;
            summary.Children.Add(summaryText);
            return header;
        }

        private static Border BuildLoadingCard(out TextBlock title, out TextBlock detail)
        {
            Border card = new Border();
            card.Background = Palette.Card;
            card.BorderBrush = Palette.BorderSoft;
            card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(11);
            card.Padding = new Thickness(14, 13, 14, 13);
            card.Margin = new Thickness(0, 0, 0, 9);

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            card.Child = grid;

            TextBlock pulse = new TextBlock();
            pulse.Text = "◌";
            pulse.Foreground = Palette.Teal;
            pulse.FontFamily = new FontFamily("Segoe UI Symbol");
            pulse.FontSize = 22;
            pulse.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(pulse);

            StackPanel copy = new StackPanel();
            copy.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(copy, 1);
            grid.Children.Add(copy);

            title = new TextBlock();
            title.Text = "正在连接 Codex";
            title.Foreground = Palette.Text;
            title.FontFamily = new FontFamily("Microsoft YaHei UI");
            title.FontSize = 13;
            title.FontWeight = FontWeights.SemiBold;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            copy.Children.Add(title);

            detail = new TextBlock();
            detail.Text = "读取本机账号额度，不接触登录令牌";
            detail.Foreground = Palette.TextMuted;
            detail.FontFamily = new FontFamily("Microsoft YaHei UI");
            detail.FontSize = 10;
            detail.Margin = new Thickness(0, 4, 0, 0);
            detail.TextTrimming = TextTrimming.CharacterEllipsis;
            copy.Children.Add(detail);
            return card;
        }

        private static Border BuildEnvironmentCard(
            out TextBlock refreshText,
            out TextBlock changesText,
            out TextBlock repositoryText,
            out TextBlock branchText,
            out TextBlock githubText,
            out TextBlock taskText,
            out TextBlock agentsText,
            out TextBlock processText,
            out TextBlock sourcesText)
        {
            Border card = new Border();
            card.Height = EnvironmentPanelHeight - 9;
            card.Background = Palette.Card;
            card.BorderBrush = Palette.BorderSoft;
            card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(11);
            card.Padding = new Thickness(12, 9, 12, 9);
            card.Margin = new Thickness(0, 0, 0, 9);
            card.Cursor = Cursors.SizeAll;

            StackPanel stack = new StackPanel();
            card.Child = stack;

            Grid header = new Grid();
            header.Height = 24;
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stack.Children.Add(header);

            TextBlock title = new TextBlock();
            title.Text = "环境信息";
            title.Foreground = Palette.Text;
            title.FontFamily = new FontFamily("Microsoft YaHei UI");
            title.FontSize = 12;
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(title);

            refreshText = new TextBlock();
            refreshText.Text = "正在读取";
            refreshText.Foreground = Palette.TextFaint;
            refreshText.FontFamily = new FontFamily("Microsoft YaHei UI");
            refreshText.FontSize = 9.5;
            refreshText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(refreshText, 1);
            header.Children.Add(refreshText);

            AddEnvironmentSeparator(stack);
            AddEnvironmentRow(stack, "±", "变更", out changesText);
            AddEnvironmentRow(stack, "▣", "仓库", out repositoryText);
            AddEnvironmentRow(stack, "⑂", "分支", out branchText);
            AddEnvironmentRow(stack, "●", "GitHub", out githubText);
            AddEnvironmentSeparator(stack);
            AddEnvironmentRow(stack, "◇", "最近任务", out taskText);
            AddEnvironmentRow(stack, "◌", "子任务", out agentsText);
            AddEnvironmentRow(stack, "▹", "后台进程", out processText);
            AddEnvironmentRow(stack, "↗", "来源", out sourcesText);
            return card;
        }

        private static void AddEnvironmentSeparator(Panel panel)
        {
            Border separator = new Border();
            separator.Height = 1;
            separator.Background = Palette.BorderSoft;
            separator.Margin = new Thickness(0, 4, 0, 4);
            separator.IsHitTestVisible = false;
            panel.Children.Add(separator);
        }

        private static void AddEnvironmentRow(
            Panel panel,
            string glyph,
            string label,
            out TextBlock valueText)
        {
            Grid row = new Grid();
            row.Height = 24;
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            panel.Children.Add(row);

            TextBlock icon = new TextBlock();
            icon.Text = glyph;
            icon.Foreground = Palette.TextMuted;
            icon.FontFamily = new FontFamily("Segoe UI Symbol");
            icon.FontSize = 13;
            icon.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(icon);

            TextBlock labelText = new TextBlock();
            labelText.Text = label;
            labelText.Foreground = Palette.TextMuted;
            labelText.FontFamily = new FontFamily("Microsoft YaHei UI");
            labelText.FontSize = 10.5;
            labelText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(labelText, 1);
            row.Children.Add(labelText);

            valueText = new TextBlock();
            valueText.Text = "—";
            valueText.Foreground = Palette.Text;
            valueText.FontFamily = new FontFamily("Microsoft YaHei UI");
            valueText.FontSize = 10.5;
            valueText.HorizontalAlignment = HorizontalAlignment.Right;
            valueText.VerticalAlignment = VerticalAlignment.Center;
            valueText.TextAlignment = TextAlignment.Right;
            valueText.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(valueText, 2);
            row.Children.Add(valueText);
        }

        private static Border BuildFooter(out Ellipse statusDot, out TextBlock statusText)
        {
            Border footer = new Border();
            footer.BorderBrush = Palette.BorderSoft;
            footer.BorderThickness = new Thickness(0, 1, 0, 0);
            footer.Padding = new Thickness(18, 0, 16, 0);

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.Child = grid;

            statusDot = new Ellipse();
            statusDot.Width = 7;
            statusDot.Height = 7;
            statusDot.Fill = Palette.Amber;
            statusDot.VerticalAlignment = VerticalAlignment.Center;
            statusDot.HorizontalAlignment = HorizontalAlignment.Left;
            grid.Children.Add(statusDot);

            statusText = new TextBlock();
            statusText.Text = "正在连接…";
            statusText.Foreground = Palette.TextMuted;
            statusText.FontFamily = new FontFamily("Microsoft YaHei UI");
            statusText.FontSize = 10;
            statusText.VerticalAlignment = VerticalAlignment.Center;
            statusText.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(statusText, 1);
            grid.Children.Add(statusText);
            return footer;
        }

        private static Border CreateIconButton(string glyph, string toolTip, MouseButtonEventHandler clickHandler)
        {
            Border button = new Border();
            button.Width = 32;
            button.Height = 32;
            button.Margin = new Thickness(1, 2, 0, 2);
            button.Background = Brushes.Transparent;
            button.CornerRadius = new CornerRadius(8);
            button.Cursor = Cursors.Hand;
            button.ToolTip = toolTip;

            TextBlock text = new TextBlock();
            text.Text = glyph;
            text.Foreground = Palette.TextMuted;
            text.FontFamily = new FontFamily("Segoe UI Symbol");
            text.FontSize = glyph == "×" ? 20 : 17;
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            button.Child = text;

            button.MouseEnter += delegate
            {
                button.Background = Palette.CardHover;
                text.Foreground = Palette.Text;
            };
            button.MouseLeave += delegate
            {
                button.Background = Brushes.Transparent;
                text.Foreground = Palette.TextMuted;
            };
            button.MouseLeftButtonUp += clickHandler;
            button.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs eventArgs)
            {
                eventArgs.Handled = true;
            };
            return button;
        }

        private void WindowLoaded(object sender, RoutedEventArgs eventArgs)
        {
            Width = CollapsedWidth;
            Height = CollapsedHeight;
            _isCollapsed = true;
            ApplySavedPosition();
            SetCollapsedState(!ShouldExpandForCursor(), false, true);
            _provider.Start();
            _environmentProvider.Start();
        }

        private void ApplySavedPosition()
        {
            if (_settings.HasPosition && IsFinite(_settings.Left) && IsFinite(_settings.Top))
            {
                Left = _settings.Left;
                Top = _settings.Top;
            }
            else
            {
                Rect workArea = SystemParameters.WorkArea;
                Left = workArea.Right - CollapsedWidth - 18;
                Top = workArea.Bottom - CollapsedHeight - 18;
            }

            Rect currentWorkArea = GetCurrentWorkArea();
            SetCompactPosition(Left, Top, currentWorkArea);
            Left = _compactLeft;
            Top = _compactTop;
        }

        private void WindowMouseEnter(object sender, MouseEventArgs eventArgs)
        {
            if (!_isDragging && !_suppressHoverTransitions && IsCursorInsideWindow())
            {
                SetCollapsedState(false, true);
            }
        }

        private void WindowMouseLeave(object sender, MouseEventArgs eventArgs)
        {
            if (_disposed || _isDragging || _suppressHoverTransitions || !IsVisible)
            {
                return;
            }

            if (IsCursorInsideWindow())
            {
                return;
            }

            SetCollapsedState(true, true);
        }

        private void WindowMouseLeftButtonDown(object sender, MouseButtonEventArgs eventArgs)
        {
            if (eventArgs.ChangedButton != MouseButton.Left)
            {
                return;
            }

            eventArgs.Handled = true;
            _isDragging = true;
            try
            {
                SetCollapsedState(false, false);
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // DragMove can be interrupted when Windows changes display topology.
            }
            finally
            {
                CaptureCompactPositionAfterDrag();
                SetCollapsedState(false, false, true);
                SavePosition();
                _isDragging = false;
                UpdateHoverTimer();
                if (!IsCursorInsideWindow())
                {
                    SetCollapsedState(true, true);
                }
            }
        }

        private void SetCollapsedState(bool collapsed, bool animate)
        {
            SetCollapsedState(collapsed, animate, !animate && _isAnimating);
        }

        private void SetCollapsedState(bool collapsed, bool animate, bool force)
        {
            if (_disposed)
            {
                return;
            }

            if (!force && _isCollapsed == collapsed && !_isAnimating)
            {
                return;
            }

            bool refreshOnExpand = !collapsed && _isCollapsed;

            double currentWidth = IsFinite(Width) && Width > 0 ? Width : ActualWidth;
            double currentHeight = IsFinite(Height) && Height > 0 ? Height : ActualHeight;
            double currentLeft = IsFinite(Left) ? Left : 0;
            double currentTop = IsFinite(Top) ? Top : 0;
            Rect workArea = GetCurrentWorkArea();
            int transitionVersion = ++_transitionVersion;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            Width = currentWidth;
            Height = currentHeight;
            Left = currentLeft;
            Top = currentTop;
            _isAnimating = false;
            _isCollapsed = collapsed;
            UpdateHoverTimer();

            if (refreshOnExpand)
            {
                RefreshAllData();
            }

            ApplyCollapsedLayout(collapsed);

            if (!_hasCompactPosition)
            {
                SetCompactPosition(currentLeft, currentTop, workArea);
            }

            double targetWidth = collapsed ? CollapsedWidth : GetFittingExpandedWidth(workArea);
            double targetHeight = collapsed ? CollapsedHeight : GetFittingExpandedHeight(workArea);
            double targetLeft = _compactLeft;
            double targetTop = _compactTop;
            ClampPosition(workArea, targetWidth, targetHeight, ref targetLeft, ref targetTop);
            bool positionChanges = Math.Abs(currentLeft - targetLeft) >= 0.5 ||
                                   Math.Abs(currentTop - targetTop) >= 0.5;
            bool shouldAnimate = animate && IsVisible && SystemParameters.ClientAreaAnimation && !positionChanges;
            if (!shouldAnimate ||
                (Math.Abs(currentWidth - targetWidth) < 0.5 &&
                 Math.Abs(currentHeight - targetHeight) < 0.5 &&
                 Math.Abs(currentLeft - targetLeft) < 0.5 &&
                 Math.Abs(currentTop - targetTop) < 0.5))
            {
                ApplyDirectBounds(collapsed, targetLeft, targetTop, targetWidth, targetHeight);
                return;
            }

            CubicEase easing = new CubicEase();
            easing.EasingMode = EasingMode.EaseOut;
            Duration duration = new Duration(TimeSpan.FromMilliseconds(TransitionMilliseconds));
            DoubleAnimation widthAnimation = new DoubleAnimation(currentWidth, targetWidth, duration);
            widthAnimation.EasingFunction = easing;
            widthAnimation.FillBehavior = FillBehavior.Stop;

            DoubleAnimation heightAnimation = new DoubleAnimation(currentHeight, targetHeight, duration);
            heightAnimation.EasingFunction = easing;
            heightAnimation.FillBehavior = FillBehavior.Stop;

            heightAnimation.Completed += delegate
            {
                if (_disposed || transitionVersion != _transitionVersion)
                {
                    return;
                }

                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                Width = targetWidth;
                Height = targetHeight;
                Left = targetLeft;
                Top = targetTop;
                _isAnimating = false;
                ClampToCurrentMonitor();
            };

            _isAnimating = true;
            BeginAnimation(WidthProperty, widthAnimation, HandoffBehavior.SnapshotAndReplace);
            BeginAnimation(HeightProperty, heightAnimation, HandoffBehavior.SnapshotAndReplace);
        }

        private void ApplyDirectBounds(bool collapsed, double targetLeft, double targetTop, double targetWidth, double targetHeight)
        {
            _suppressHoverTransitions = true;
            try
            {
                if (collapsed)
                {
                    Width = targetWidth;
                    Height = targetHeight;
                    Left = targetLeft;
                    Top = targetTop;
                    _compactLeft = targetLeft;
                    _compactTop = targetTop;
                    _hasCompactPosition = true;
                }
                else
                {
                    Left = targetLeft;
                    Top = targetTop;
                    Width = targetWidth;
                    Height = targetHeight;
                }
            }
            finally
            {
                _suppressHoverTransitions = false;
            }

            ScheduleHoverReconciliation();
        }

        private void ScheduleHoverReconciliation()
        {
            int reconcileVersion = ++_hoverReconcileVersion;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
            {
                if (reconcileVersion != _hoverReconcileVersion)
                {
                    return;
                }

                if (_disposed || _isDragging || !IsVisible)
                {
                    return;
                }

                bool cursorInside = IsCursorInsideWindow();
                if (_isCollapsed && cursorInside)
                {
                    SetCollapsedState(false, true);
                }
                else if (!_isCollapsed && !cursorInside)
                {
                    SetCollapsedState(true, true);
                }
            }));
        }

        private void ApplyCollapsedLayout(bool collapsed)
        {
            _compactHeader.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
            _expandedHeader.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            _contentScroller.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            _footer.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            _contentRow.Height = collapsed ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            _footerRow.Height = collapsed ? new GridLength(0) : new GridLength(40);
        }

        private void ToggleTopmost(object sender, MouseButtonEventArgs eventArgs)
        {
            eventArgs.Handled = true;
            Topmost = !Topmost;
            _settings.AlwaysOnTop = Topmost;
            WidgetSettingsStore.Save(_settings);
            UpdateTopmostVisual();
        }

        private void RefreshClicked(object sender, MouseButtonEventArgs eventArgs)
        {
            eventArgs.Handled = true;
            RefreshAllData();
        }

        private void RefreshAllData()
        {
            _provider.ForceRefresh();
            _environmentProvider.ForceRefresh();
        }

        private void CloseClicked(object sender, MouseButtonEventArgs eventArgs)
        {
            eventArgs.Handled = true;
            HideToTray();
        }

        private void ProviderSnapshotReceived(object sender, QuotaSnapshotEventArgs eventArgs)
        {
            if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_disposed)
                {
                    return;
                }

                _snapshot = eventArgs.Snapshot;
                _lastProviderError = false;
                _isProviderBusy = false;
                _loadingCard.Visibility = Visibility.Collapsed;
                _planText.Text = QuotaFormatting.PlanName(_snapshot.PlanType);
                _planText.ToolTip = _planText.Text;
                _compactPlanText.Text = _planText.Text;
                _compactPlanText.ToolTip = _planText.Text;
                _primaryRow.Update(_snapshot.Primary, "主要额度");
                _secondaryRow.Update(_snapshot.Secondary, "补充额度");
                UpdateExtras();
                _statusDot.Fill = Palette.Teal;
                UpdateStatusWithTime("实时同步");
                UpdateCompactSummary();
                UpdateEnvironmentProcessText();
                AdjustHeight();
            }));
        }

        private void ProviderStatusChanged(object sender, ProviderStatusEventArgs eventArgs)
        {
            if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_disposed)
                {
                    return;
                }

                if (eventArgs.IsError)
                {
                    _lastProviderError = true;
                    _isProviderBusy = false;
                }
                else
                {
                    _isProviderBusy = !string.Equals(eventArgs.Message.Trim(), "实时同步", StringComparison.Ordinal);
                }
                if (_snapshot == null)
                {
                    _loadingTitle.Text = eventArgs.IsError ? "暂时无法读取额度" : eventArgs.Message.TrimEnd('…');
                    _loadingDetail.Text = eventArgs.IsError ? "请检查 Codex 登录状态与网络连接" : "通过本机 Codex 安全同步";
                }

                _statusDot.Fill = _lastProviderError ? Palette.Red : ((_snapshot == null || _isProviderBusy) ? Palette.Amber : Palette.Teal);
                UpdateStatusWithTime(eventArgs.Message);
                UpdateCompactSummary();
                UpdateEnvironmentProcessText();
            }));
        }

        private void EnvironmentSnapshotReceived(object sender, EnvironmentSnapshotEventArgs eventArgs)
        {
            if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_disposed)
                {
                    return;
                }

                _environmentSnapshot = eventArgs.Snapshot;
                string changedSuffix = _environmentSnapshot.ChangedFiles == 1 ? "1 个文件" :
                    string.Format(CultureInfo.InvariantCulture, "{0} 个文件", _environmentSnapshot.ChangedFiles);
                _environmentChangesText.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}  +{1} -{2}",
                    changedSuffix,
                    _environmentSnapshot.AddedLines,
                    _environmentSnapshot.DeletedLines);
                _environmentChangesText.Foreground = _environmentSnapshot.DeletedLines > 0
                    ? Palette.Amber
                    : (_environmentSnapshot.AddedLines > 0 ? Palette.Teal : Palette.Text);
                _environmentChangesText.ToolTip = string.Format(
                    CultureInfo.InvariantCulture,
                    "变更文件 {0} 个，其中未跟踪 {1} 个；新增 {2} 行，删除 {3} 行",
                    _environmentSnapshot.ChangedFiles,
                    _environmentSnapshot.UntrackedFiles,
                    _environmentSnapshot.AddedLines,
                    _environmentSnapshot.DeletedLines);

                _environmentRepositoryText.Text = _environmentSnapshot.IsGitRepository
                    ? "本地 · " + (_environmentSnapshot.RepositoryName ?? "仓库")
                    : (_environmentSnapshot.RepositoryName ?? "未检测到仓库");
                _environmentRepositoryText.ToolTip = _environmentSnapshot.RepositoryPath ?? _environmentSnapshot.WorkspacePath;
                _environmentBranchText.Text = string.IsNullOrWhiteSpace(_environmentSnapshot.BranchName)
                    ? "—"
                    : _environmentSnapshot.BranchName;
                _environmentBranchText.ToolTip = _environmentBranchText.Text;

                if (!_environmentSnapshot.GitAvailable)
                {
                    _environmentGitHubText.Text = "Git 不可用";
                    _environmentGitHubText.Foreground = Palette.Red;
                }
                else if (_environmentSnapshot.OriginIsGitHub)
                {
                    _environmentGitHubText.Text = _environmentSnapshot.GhAvailable
                        ? "已连接 · CLI 可用"
                        : "已连接 · CLI 不可用";
                    _environmentGitHubText.Foreground = _environmentSnapshot.GhAvailable ? Palette.Teal : Palette.TextMuted;
                }
                else if (_environmentSnapshot.HasOrigin)
                {
                    _environmentGitHubText.Text = (_environmentSnapshot.OriginHost ?? "远程仓库") +
                        (_environmentSnapshot.GhAvailable ? " · CLI 可用" : string.Empty);
                    _environmentGitHubText.Foreground = Palette.Text;
                }
                else
                {
                    _environmentGitHubText.Text = "未配置 origin";
                    _environmentGitHubText.Foreground = Palette.TextMuted;
                }

                _environmentGitHubText.ToolTip = _environmentSnapshot.HasOrigin
                    ? "仅显示远程主机名，不读取或显示仓库凭据"
                    : "当前仓库没有 origin 远程地址";

                if (_sessionSnapshot == null)
                {
                    _environmentPlanText.Text = "正在关联工作区任务";
                    _environmentAgentsText.Text = "正在统计";
                }

                _environmentSourcesText.Text = _environmentSnapshot.HasOrigin
                    ? "本地 Git · " + (_environmentSnapshot.OriginHost ?? "远程")
                    : "本地 Git";
                _environmentSourcesText.ToolTip = "附件与网页来源仅在 Codex 应用内显示";
                UpdateEnvironmentRefreshAge();
                UpdateEnvironmentProcessText();
                _provider.RefreshSessionInfo(
                    _environmentSnapshot.WorkspacePath,
                    _environmentSnapshot.RepositoryPath);
                AdjustHeight();
            }));
        }

        private void SessionSnapshotReceived(object sender, CodexSessionSnapshotEventArgs eventArgs)
        {
            if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_disposed)
                {
                    return;
                }

                _sessionSnapshot = eventArgs.Snapshot;
                if (!string.IsNullOrWhiteSpace(_sessionSnapshot.ErrorMessage))
                {
                    _environmentPlanText.Text = "请在 Codex 内查看";
                    _environmentPlanText.Foreground = Palette.TextMuted;
                    _environmentPlanText.ToolTip = _sessionSnapshot.ErrorMessage;
                    _environmentAgentsText.Text = "—";
                    _environmentAgentsText.Foreground = Palette.TextMuted;
                }
                else
                {
                    _environmentPlanText.Text = string.IsNullOrWhiteSpace(_sessionSnapshot.TaskTitle)
                        ? "未命名任务"
                        : _sessionSnapshot.TaskTitle;
                    _environmentPlanText.Foreground = Palette.Text;
                    _environmentPlanText.ToolTip = "按当前工作区最近活动推断 · " +
                        FormatThreadStatus(_sessionSnapshot.ThreadStatus);

                    if (!_sessionSnapshot.SubagentCountAvailable)
                    {
                        _environmentAgentsText.Text = "请在 Codex 内查看";
                        _environmentAgentsText.Foreground = Palette.TextMuted;
                        _environmentAgentsText.ToolTip = "当前 Codex 版本未提供兼容的子任务列表";
                    }
                    else
                    {
                        string countPrefix = _sessionSnapshot.SubagentCountIsLowerBound ? "≥" : string.Empty;
                        _environmentAgentsText.Text = countPrefix +
                            _sessionSnapshot.SubagentCount.ToString(CultureInfo.InvariantCulture) + " 个";
                        if (_sessionSnapshot.ActiveSubagentCount > 0)
                        {
                            _environmentAgentsText.Text += " · " +
                                _sessionSnapshot.ActiveSubagentCount.ToString(CultureInfo.InvariantCulture) + " 运行中";
                        }

                        _environmentAgentsText.Foreground = _sessionSnapshot.ActiveSubagentCount > 0
                            ? Palette.Teal
                            : Palette.Text;
                        _environmentAgentsText.ToolTip = "仅统计该任务的直接子任务，不读取子任务消息正文";
                    }

                    string source = FormatThreadSource(_sessionSnapshot.ThreadSource);
                    if (!string.IsNullOrWhiteSpace(source))
                    {
                        string gitSource = _environmentSnapshot != null && _environmentSnapshot.HasOrigin
                            ? (_environmentSnapshot.OriginHost ?? "Git")
                            : "本地 Git";
                        _environmentSourcesText.Text = source + " · " + gitSource;
                    }
                }

                UpdateEnvironmentRefreshAge();
            }));
        }

        private void UpdateEnvironmentProcessText()
        {
            if (_environmentProcessText == null)
            {
                return;
            }

            if (_lastProviderError)
            {
                _environmentProcessText.Text = "app-server 重连中";
                _environmentProcessText.Foreground = Palette.Red;
            }
            else if (_snapshot == null || _isProviderBusy)
            {
                _environmentProcessText.Text = "app-server 同步中";
                _environmentProcessText.Foreground = Palette.Amber;
            }
            else
            {
                _environmentProcessText.Text = "app-server 已连接";
                _environmentProcessText.Foreground = Palette.Teal;
            }

            _environmentProcessText.ToolTip = "仅显示 TokenSight 自己维护的 Codex 后台连接";
        }

        private void UpdateEnvironmentRefreshAge()
        {
            DateTime refreshedAt = DateTime.MinValue;
            bool hasError = false;
            if (_environmentSnapshot != null)
            {
                refreshedAt = _environmentSnapshot.RefreshedAtLocal;
                hasError = !string.IsNullOrWhiteSpace(_environmentSnapshot.ErrorMessage);
            }

            if (_sessionSnapshot != null && _sessionSnapshot.RefreshedAtLocal > refreshedAt)
            {
                refreshedAt = _sessionSnapshot.RefreshedAtLocal;
            }

            if (refreshedAt == DateTime.MinValue)
            {
                _environmentRefreshText.Text = "正在读取";
                return;
            }

            int seconds = Math.Max(0, (int)(DateTime.Now - refreshedAt).TotalSeconds);
            string age = seconds < 5 ? "刚刚" :
                (seconds < 60
                    ? string.Format(CultureInfo.InvariantCulture, "{0} 秒前", seconds)
                    : string.Format(CultureInfo.InvariantCulture, "{0} 分前", Math.Max(1, seconds / 60)));
            _environmentRefreshText.Text = (hasError ? "部分失败 · " : "5 秒刷新 · ") + age;
            _environmentRefreshText.Foreground = hasError ? Palette.Amber : Palette.TextFaint;
            _environmentRefreshText.ToolTip = refreshedAt.ToString("yyyy-MM-dd HH:mm:ss");
        }

        private static string FormatThreadStatus(string status)
        {
            if (string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)) return "运行中";
            if (string.Equals(status, "idle", StringComparison.OrdinalIgnoreCase)) return "空闲";
            if (string.Equals(status, "notLoaded", StringComparison.OrdinalIgnoreCase)) return "已保存";
            if (string.Equals(status, "systemError", StringComparison.OrdinalIgnoreCase)) return "异常";
            return "状态未知";
        }

        private static string FormatThreadSource(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return null;
            if (source.IndexOf("vscode", StringComparison.OrdinalIgnoreCase) >= 0) return "Codex 应用/IDE";
            if (source.IndexOf("appServer", StringComparison.OrdinalIgnoreCase) >= 0) return "Codex app-server";
            if (source.IndexOf("exec", StringComparison.OrdinalIgnoreCase) >= 0) return "Codex exec";
            if (source.IndexOf("cli", StringComparison.OrdinalIgnoreCase) >= 0) return "Codex CLI";
            return "Codex";
        }

        private void ClockTick(object sender, EventArgs eventArgs)
        {
            _primaryRow.UpdateCountdown();
            _secondaryRow.UpdateCountdown();
            UpdateEnvironmentRefreshAge();
        }

        private void HoverTimerTick(object sender, EventArgs eventArgs)
        {
            if (_disposed || !IsVisible || _isCollapsed || _isDragging)
            {
                UpdateHoverTimer();
                return;
            }

            if (!IsCursorInsideWindow())
            {
                SetCollapsedState(true, true);
            }
        }

        private void UpdateHoverTimer()
        {
            bool shouldRun = !_disposed && IsVisible && !_isCollapsed && !_isDragging;
            if (shouldRun)
            {
                if (!_hoverTimer.IsEnabled)
                {
                    _hoverTimer.Start();
                }
            }
            else
            {
                _hoverTimer.Stop();
            }
        }

        private void UpdateExtras()
        {
            if (_snapshot == null)
            {
                _extrasText.Visibility = Visibility.Collapsed;
                return;
            }

            string extras = string.Empty;
            if (_snapshot.UnlimitedCredits)
            {
                extras = "附加额度：不限量";
            }
            else if (_snapshot.HasCredits && !string.IsNullOrWhiteSpace(_snapshot.CreditBalance))
            {
                extras = "附加额度余额：" + _snapshot.CreditBalance;
            }

            if (_snapshot.ResetCredits > 0)
            {
                if (extras.Length > 0)
                {
                    extras += "  ·  ";
                }

                extras += string.Format(CultureInfo.InvariantCulture, "可用重置券：{0}", _snapshot.ResetCredits);
            }

            _extrasText.Text = extras;
            _extrasText.ToolTip = extras.Length > 0 ? extras : null;
            _extrasText.Visibility = extras.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AdjustHeight()
        {
            bool hasSecondary = _snapshot != null && _snapshot.Secondary != null;
            bool hasExtras = _extrasText.Visibility == Visibility.Visible;
            _expandedHeight = BaseExpandedHeight + EnvironmentPanelHeight +
                (hasSecondary ? 87 : 0) + (hasExtras ? 22 : 0);
            if (!_isCollapsed)
            {
                SetCollapsedState(false, _isAnimating, true);
            }

            ClampToCurrentMonitor();
        }

        private void UpdateCompactSummary()
        {
            if (_snapshot == null)
            {
                _compactSummaryText.Text = _lastProviderError ? "读取失败" : "同步中";
                _compactSummaryText.Foreground = _lastProviderError ? Palette.Red : Palette.TextMuted;
                _compactStatusDot.Fill = _lastProviderError ? Palette.Red : Palette.Amber;
                _compactSummaryText.ToolTip = _lastProviderError ? "尚未读取到额度" : "正在读取 Codex 额度";
                _compactStatusDot.ToolTip = _compactSummaryText.ToolTip;
                return;
            }

            RateLimitWindow tightest = _snapshot.Primary;
            string quotaName = "主要额度";
            if (_snapshot.Secondary != null &&
                (tightest == null || _snapshot.Secondary.RemainingPercent < tightest.RemainingPercent))
            {
                tightest = _snapshot.Secondary;
                quotaName = "补充额度";
            }

            if (tightest == null)
            {
                _compactSummaryText.Text = "—";
                _compactSummaryText.Foreground = Palette.TextMuted;
                _compactSummaryText.ToolTip = "暂无额度窗口";
            }
            else
            {
                int remaining = tightest.RemainingPercent;
                _compactSummaryText.Text = string.Format(CultureInfo.InvariantCulture, "{0}%", remaining);
                _compactSummaryText.Foreground = remaining >= 50 ? Palette.Teal : (remaining >= 20 ? Palette.Amber : Palette.Red);
                _compactSummaryText.ToolTip = string.Format(CultureInfo.InvariantCulture, "{0}剩余 {1}%", quotaName, remaining);
            }

            _compactStatusDot.Fill = _lastProviderError ? Palette.Red : (_isProviderBusy ? Palette.Amber : Palette.Teal);
            _compactStatusDot.ToolTip = _lastProviderError
                ? "同步失败，显示上次成功额度"
                : (_isProviderBusy ? "正在刷新，显示上次额度" : "已同步");
        }

        private void UpdateStatusWithTime(string message)
        {
            string clean = string.IsNullOrWhiteSpace(message) ? "等待同步" : message.Trim();
            if (_snapshot != null)
            {
                _statusText.Text = clean + "  ·  " + _snapshot.ReceivedAtLocal.ToString("HH:mm:ss");
            }
            else
            {
                _statusText.Text = clean;
            }
        }

        private void UpdateTopmostVisual()
        {
            if (_topmostMenuItem != null)
            {
                _topmostMenuItem.Checked = Topmost;
            }

            if (_pinButton != null)
            {
                _pinButton.Background = Topmost ? Palette.Brush("#2659E5C1") : Brushes.Transparent;
            }
        }

        private void WindowClosing(object sender, System.ComponentModel.CancelEventArgs eventArgs)
        {
            if (!_allowClose)
            {
                eventArgs.Cancel = true;
                HideToTray();
            }
        }

        public void ShowWidget()
        {
            if (_disposed)
            {
                return;
            }

            WindowState = WindowState.Normal;
            if (!IsVisible)
            {
                SetCollapsedState(!ShouldExpandForCursor(), false);
                Show();
                UpdateHoverTimer();
            }
            else if (IsMouseOver)
            {
                SetCollapsedState(false, false);
            }
            else if (!_isCollapsed)
            {
                SetCollapsedState(true, true);
            }

            Activate();
            if (!Topmost)
            {
                Topmost = true;
                Topmost = false;
            }

            if (_visibilityMenuItem != null)
            {
                _visibilityMenuItem.Text = "隐藏小工具";
            }
        }

        private void HideToTray()
        {
            if (_disposed)
            {
                return;
            }

            SetCollapsedState(true, false);
            SavePosition();
            Hide();
            if (_visibilityMenuItem != null)
            {
                _visibilityMenuItem.Text = "显示小工具";
            }

            if (!_shownTrayHint && _notifyIcon != null)
            {
                _shownTrayHint = true;
                _notifyIcon.BalloonTipTitle = "Codex 额度仍在运行";
                _notifyIcon.BalloonTipText = "双击托盘图标可重新显示。";
                _notifyIcon.ShowBalloonTip(1800);
            }
        }

        private void CreateTrayIcon()
        {
            _trayIcon = CreateIcon();
            _notifyIcon = new Forms.NotifyIcon();
            _notifyIcon.Icon = _trayIcon;
            _notifyIcon.Text = "Codex 额度";
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate { Dispatcher.BeginInvoke(new Action(ShowWidget)); };

            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            menu.ShowImageMargin = false;

            _visibilityMenuItem = new Forms.ToolStripMenuItem("隐藏小工具");
            _visibilityMenuItem.Click += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (IsVisible) HideToTray(); else ShowWidget();
                }));
            };
            menu.Items.Add(_visibilityMenuItem);

            Forms.ToolStripMenuItem refreshItem = new Forms.ToolStripMenuItem("立即刷新");
            refreshItem.Click += delegate { RefreshAllData(); };
            menu.Items.Add(refreshItem);
            menu.Items.Add(new Forms.ToolStripSeparator());

            _topmostMenuItem = new Forms.ToolStripMenuItem("始终置顶");
            _topmostMenuItem.Checked = Topmost;
            _topmostMenuItem.CheckOnClick = true;
            _topmostMenuItem.Click += delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    Topmost = _topmostMenuItem.Checked;
                    _settings.AlwaysOnTop = Topmost;
                    WidgetSettingsStore.Save(_settings);
                    UpdateTopmostVisual();
                }));
            };
            menu.Items.Add(_topmostMenuItem);

            _startupMenuItem = new Forms.ToolStripMenuItem("开机启动");
            _startupMenuItem.Checked = WidgetSettingsStore.IsStartupEnabled();
            _startupMenuItem.CheckOnClick = true;
            _startupMenuItem.Click += delegate
            {
                bool requested = _startupMenuItem.Checked;
                if (!WidgetSettingsStore.SetStartupEnabled(requested))
                {
                    _startupMenuItem.Checked = !requested;
                    _notifyIcon.ShowBalloonTip(1800, "设置失败", "无法修改开机启动设置。", Forms.ToolTipIcon.Warning);
                }
            };
            menu.Items.Add(_startupMenuItem);
            menu.Items.Add(new Forms.ToolStripSeparator());

            Forms.ToolStripMenuItem exitItem = new Forms.ToolStripMenuItem("退出");
            exitItem.Click += delegate { Dispatcher.BeginInvoke(new Action(ExitApplication)); };
            menu.Items.Add(exitItem);

            _notifyIcon.ContextMenuStrip = menu;
        }

        private static Drawing.Icon CreateIcon()
        {
            using (Drawing.Bitmap bitmap = new Drawing.Bitmap(64, 64))
            using (Drawing.Graphics graphics = Drawing.Graphics.FromImage(bitmap))
            using (Drawing.Brush background = new Drawing.Drawing2D.LinearGradientBrush(
                new Drawing.Rectangle(0, 0, 64, 64),
                Drawing.Color.FromArgb(89, 229, 193),
                Drawing.Color.FromArgb(117, 168, 255),
                45f))
            using (Drawing.Brush foreground = new Drawing.SolidBrush(Drawing.Color.FromArgb(15, 23, 34)))
            using (Drawing.Font font = new Drawing.Font("Segoe UI", 34, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel))
            {
                graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                graphics.Clear(Drawing.Color.Transparent);
                graphics.FillEllipse(background, 2, 2, 60, 60);
                Drawing.StringFormat format = new Drawing.StringFormat();
                format.Alignment = Drawing.StringAlignment.Center;
                format.LineAlignment = Drawing.StringAlignment.Center;
                graphics.DrawString("C", font, foreground, new Drawing.RectangleF(1, 0, 62, 61), format);
                format.Dispose();

                IntPtr handle = bitmap.GetHicon();
                try
                {
                    using (Drawing.Icon temporary = Drawing.Icon.FromHandle(handle))
                    {
                        return (Drawing.Icon)temporary.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(handle);
                }
            }
        }

        private void SavePosition()
        {
            if (!_hasCompactPosition && IsFinite(Left) && IsFinite(Top))
            {
                SetCompactPosition(Left, Top, GetCurrentWorkArea());
            }

            if (!_hasCompactPosition || !IsFinite(_compactLeft) || !IsFinite(_compactTop))
            {
                return;
            }

            _settings.HasPosition = true;
            _settings.Left = _compactLeft;
            _settings.Top = _compactTop;
            _settings.AlwaysOnTop = Topmost;
            WidgetSettingsStore.Save(_settings);
        }

        private void CaptureCompactPositionAfterDrag()
        {
            if (!IsFinite(Left) || !IsFinite(Top))
            {
                return;
            }

            Rect workArea = GetCurrentWorkArea();
            double expandedWidth = GetFittingExpandedWidth(workArea);
            double expandedHeight = GetFittingExpandedHeight(workArea);
            double maxExpandedLeft = Math.Max(
                workArea.Left + WorkAreaMargin,
                workArea.Right - expandedWidth - WorkAreaMargin);
            double maxExpandedTop = Math.Max(
                workArea.Top + WorkAreaMargin,
                workArea.Bottom - expandedHeight - WorkAreaMargin);
            bool alignRight = Left >= maxExpandedLeft - 1;
            bool alignBottom = Top >= maxExpandedTop - 1;

            double expandedLeft = Left;
            double expandedTop = Top;
            ClampPosition(workArea, expandedWidth, expandedHeight, ref expandedLeft, ref expandedTop);

            double compactLeft = alignRight
                ? workArea.Right - CollapsedWidth - WorkAreaMargin
                : expandedLeft;
            double compactTop = alignBottom
                ? workArea.Bottom - CollapsedHeight - WorkAreaMargin
                : expandedTop;
            SetCompactPosition(compactLeft, compactTop, workArea);
        }

        private void SetCompactPosition(double left, double top, Rect workArea)
        {
            ClampPosition(workArea, CollapsedWidth, CollapsedHeight, ref left, ref top);
            _compactLeft = left;
            _compactTop = top;
            _hasCompactPosition = true;
        }

        private void ClampToCurrentMonitor()
        {
            Rect workArea = GetCurrentWorkArea();
            double width = _isCollapsed ? CollapsedWidth : GetFittingExpandedWidth(workArea);
            double height = _isCollapsed ? CollapsedHeight : GetFittingExpandedHeight(workArea);
            double left = _isCollapsed && _hasCompactPosition ? _compactLeft : Left;
            double top = _isCollapsed && _hasCompactPosition ? _compactTop : Top;
            ClampPosition(workArea, width, height, ref left, ref top);
            Left = left;
            Top = top;

            if (_isCollapsed)
            {
                SetCompactPosition(left, top, workArea);
            }
        }

        private static void ClampPosition(Rect workArea, double width, double height, ref double left, ref double top)
        {
            double minLeft = workArea.Left + WorkAreaMargin;
            double minTop = workArea.Top + WorkAreaMargin;
            double maxLeft = Math.Max(minLeft, workArea.Right - width - WorkAreaMargin);
            double maxTop = Math.Max(minTop, workArea.Bottom - height - WorkAreaMargin);
            left = Math.Max(minLeft, Math.Min(maxLeft, left));
            top = Math.Max(minTop, Math.Min(maxTop, top));
        }

        private static double GetFittingExpandedWidth(Rect workArea)
        {
            double available = Math.Max(CollapsedWidth, workArea.Width - 16);
            return Math.Min(ExpandedWidth, available);
        }

        private double GetFittingExpandedHeight(Rect workArea)
        {
            double available = Math.Max(CollapsedHeight, workArea.Height - 16);
            return Math.Min(_expandedHeight, available);
        }

        private bool IsCursorInsideWindow()
        {
            NativePoint cursor;
            if (!GetCursorPos(out cursor))
            {
                return IsMouseOver;
            }

            try
            {
                IntPtr window = new WindowInteropHelper(this).Handle;
                NativeRect windowRect;
                if (window == IntPtr.Zero || !GetWindowRect(window, out windowRect))
                {
                    return IsMouseOver;
                }

                return cursor.X >= windowRect.Left && cursor.X < windowRect.Right &&
                       cursor.Y >= windowRect.Top && cursor.Y < windowRect.Bottom;
            }
            catch
            {
                return IsMouseOver;
            }
        }

        private bool ShouldExpandForCursor()
        {
            NativePoint cursor;
            if (!GetCursorPos(out cursor))
            {
                return IsMouseOver;
            }

            try
            {
                IntPtr window = new WindowInteropHelper(this).Handle;
                NativeRect windowRect;
                if (window == IntPtr.Zero || !GetWindowRect(window, out windowRect))
                {
                    return IsMouseOver;
                }

                double scaleX = 1;
                double scaleY = 1;
                PresentationSource source = PresentationSource.FromVisual(this);
                if (source != null && source.CompositionTarget != null)
                {
                    Matrix toDevice = source.CompositionTarget.TransformToDevice;
                    if (toDevice.M11 > 0) scaleX = toDevice.M11;
                    if (toDevice.M22 > 0) scaleY = toDevice.M22;
                }

                double right = windowRect.Left + CollapsedWidth * scaleX;
                double bottom = windowRect.Top + CollapsedHeight * scaleY;
                return cursor.X >= windowRect.Left && cursor.X < right &&
                       cursor.Y >= windowRect.Top && cursor.Y < bottom;
            }
            catch
            {
                return IsMouseOver;
            }
        }

        private Rect GetCurrentWorkArea()
        {
            try
            {
                IntPtr window = new WindowInteropHelper(this).Handle;
                if (window == IntPtr.Zero)
                {
                    return SystemParameters.WorkArea;
                }

                IntPtr monitor = MonitorFromWindow(window, 2);
                MonitorInfo monitorInfo = new MonitorInfo();
                monitorInfo.Size = Marshal.SizeOf(typeof(MonitorInfo));
                NativeRect windowRect;
                if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref monitorInfo) || !GetWindowRect(window, out windowRect))
                {
                    return SystemParameters.WorkArea;
                }

                double scaleX = 1;
                double scaleY = 1;
                PresentationSource source = PresentationSource.FromVisual(this);
                if (source != null && source.CompositionTarget != null)
                {
                    Matrix toDevice = source.CompositionTarget.TransformToDevice;
                    if (toDevice.M11 > 0) scaleX = toDevice.M11;
                    if (toDevice.M22 > 0) scaleY = toDevice.M22;
                }

                double workLeft = Left + (monitorInfo.WorkArea.Left - windowRect.Left) / scaleX;
                double workTop = Top + (monitorInfo.WorkArea.Top - windowRect.Top) / scaleY;
                double workRight = Left + (monitorInfo.WorkArea.Right - windowRect.Left) / scaleX;
                double workBottom = Top + (monitorInfo.WorkArea.Bottom - windowRect.Top) / scaleY;
                return new Rect(workLeft, workTop, Math.Max(1, workRight - workLeft), Math.Max(1, workBottom - workTop));
            }
            catch
            {
                return SystemParameters.WorkArea;
            }
        }

        private void DisplaySettingsChanged(object sender, EventArgs eventArgs)
        {
            if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_disposed)
                {
                    return;
                }

                SetCollapsedState(_isCollapsed, false, true);
                SavePosition();
            }));
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private void ExitApplication()
        {
            if (_disposed)
            {
                return;
            }

            SavePosition();
            _allowClose = true;
            Dispose();
            Close();
            Application.Current.Shutdown();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _transitionVersion++;
            _clockTimer.Stop();
            _hoverTimer.Stop();
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            Loaded -= WindowLoaded;
            Closing -= WindowClosing;
            MouseEnter -= WindowMouseEnter;
            MouseLeave -= WindowMouseLeave;
            MouseLeftButtonDown -= WindowMouseLeftButtonDown;
            SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
            _provider.SnapshotReceived -= ProviderSnapshotReceived;
            _provider.StatusChanged -= ProviderStatusChanged;
            _provider.SessionSnapshotReceived -= SessionSnapshotReceived;
            _environmentProvider.SnapshotReceived -= EnvironmentSnapshotReceived;
            _environmentProvider.Dispose();
            _provider.Dispose();

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                if (_notifyIcon.ContextMenuStrip != null)
                {
                    _notifyIcon.ContextMenuStrip.Dispose();
                }

                _notifyIcon.Dispose();
                _notifyIcon = null;
            }

            if (_trayIcon != null)
            {
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr iconHandle);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect MonitorArea;
            public NativeRect WorkArea;
            public uint Flags;
        }
    }
}
