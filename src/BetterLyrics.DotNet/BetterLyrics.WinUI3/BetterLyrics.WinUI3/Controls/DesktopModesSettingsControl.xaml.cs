using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;

namespace BetterLyrics.WinUI3.Controls;

/// <summary>Settings page for desktop modes: rename, see contents, apply, save current layout, clear.</summary>
public sealed partial class DesktopModesSettingsControl : UserControl
{
    private readonly IDesktopModeService _desktopModeService = Ioc.Default.GetRequiredService<IDesktopModeService>();
    private readonly ISettingsService _settingsService = Ioc.Default.GetRequiredService<ISettingsService>();
    private bool _loadingToggle;

    public DesktopModesSettingsControl()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _desktopModeService.StateChanged += DesktopModeService_StateChanged;
            _loadingToggle = true;
            AutoLaunchPearToggle.IsOn = _settingsService.AppSettings.AutoLaunchPear;
            _loadingToggle = false;
            Rebuild();
        };
        Unloaded += (_, _) => _desktopModeService.StateChanged -= DesktopModeService_StateChanged;
    }

    private void AutoLaunchPearToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingToggle) return;
        _settingsService.AppSettings.AutoLaunchPear = AutoLaunchPearToggle.IsOn;
        if (AutoLaunchPearToggle.IsOn)
            PearLauncher.EnsureRunning(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    private void ShowPearButton_Click(object sender, RoutedEventArgs e) =>
        PearLauncher.Show(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    private void DesktopModeService_StateChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(Rebuild);

    private static T? Resource<T>(string key) where T : class =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as T : null;

    private void Rebuild()
    {
        ModesPanel.Children.Clear();
        var activeId = _desktopModeService.ActiveMode?.Id;
        foreach (var mode in _desktopModeService.Modes)
            ModesPanel.Children.Add(BuildCard(mode, mode.Id == activeId));
    }

    private UIElement BuildCard(DesktopMode mode, bool isActive)
    {
        var isHide = DesktopModeService.IsHideMode(mode);
        var windowNames = _desktopModeService.GetWindowNames(mode.Code);

        var title = new TextBlock
        {
            Text = $"{mode.Code}   {mode.Name}" + (isActive ? "   · 사용 중" : string.Empty),
            FontWeight = FontWeights.SemiBold,
            FontSize = 16,
        };

        var description = new TextBlock
        {
            Text = isHide
                ? "가사 창을 모두 닫아요. 화면 공유할 때 쓰세요."
                : windowNames.Count == 0
                    ? "기본 배치 — 적용하면 이 모드의 기본 창이 열려요. 바꾼 뒤 '지금 배치로 저장'하면 내 배치가 돼요."
                    : $"창 {windowNames.Count}개: {string.Join(", ", windowNames)}",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Resource<Brush>("TextFillColorSecondaryBrush"),
        };

        var nameBox = new TextBox { Header = "이름", Text = mode.Name, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        var code = mode.Code;
        nameBox.LostFocus += (_, _) => _desktopModeService.RenameMode(code, nameBox.Text);

        var left = new StackPanel { Spacing = 6 };
        left.Children.Add(title);
        left.Children.Add(description);
        left.Children.Add(nameBox);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        var apply = new Button { Content = "적용" };
        if (!isActive && Resource<Style>("AccentButtonStyle") is { } accent) apply.Style = accent;
        apply.Click += (_, _) => _desktopModeService.ApplyMode(code);
        buttons.Children.Add(apply);

        if (!isHide)
        {
            var save = new Button { Content = "지금 배치로 저장" };
            save.Click += (_, _) => _desktopModeService.SaveOpenWindowsAsMode(code);
            buttons.Children.Add(save);

            var clear = new Button { Content = "비우기", IsEnabled = windowNames.Count > 0 };
            clear.Click += (_, _) => _desktopModeService.ClearMode(code);
            buttons.Children.Add(clear);

            var reset = new Button { Content = "기본 배치로" };
            ToolTipService.SetToolTip(reset, "저장한 창을 버리고 목업의 기본 배치를 바로 적용해요");
            reset.Click += (_, _) => _desktopModeService.ResetModeToDefault(code);
            buttons.Children.Add(reset);
        }

        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);

        return new Border
        {
            Child = grid,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = Resource<Brush>("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = isActive ? Resource<Brush>("AccentFillColorDefaultBrush") : Resource<Brush>("CardStrokeColorDefaultBrush"),
        };
    }
}
