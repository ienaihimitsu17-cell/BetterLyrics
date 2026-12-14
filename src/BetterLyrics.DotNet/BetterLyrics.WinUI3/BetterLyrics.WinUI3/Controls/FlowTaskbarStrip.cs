using BetterLyrics.WinUI3.Controls.Flow;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using System;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Controls;

/// <summary>
/// Taskbar lyrics of the approved mockup (상세 2 · 작업표시줄 가사, 모드 B): a soft pill with the cover and
/// the karaoke line, and the playing time at the right end. The taskbar itself shows through.
/// </summary>
public sealed partial class FlowTaskbarStrip : Grid
{
    private readonly FlowState _state = FlowState.Instance;
    private readonly Run _sung = new() { Foreground = B(W) };
    private readonly Run _rest = new() { Foreground = B(0x66FFFFFFu) };
    private readonly TextBlock _time;
    private readonly Grid _cover;
    private bool _attached;

    public FlowTaskbarStrip()
    {
        Padding = new Thickness(14, 0, 14, 0);
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _cover = Cover(null, 30, 6, 0, _state.Art);
        var line = new TextBlock
        {
            FontSize = 13,
            FontFamily = Font(700),
            FontWeight = Weight(700),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        line.Inlines.Add(_sung);
        line.Inlines.Add(_rest);
        var pill = new Border
        {
            Padding = new Thickness(4, 4, 12, 4),
            CornerRadius = new CornerRadius(6),
            Background = B(0x0FFFFFFFu),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = Row(10, _cover, line),
        };
        Children.Add(pill);

        _time = new TextBlock
        {
            FontSize = 11,
            FontFamily = new FontFamily("Consolas"),
            Foreground = B(0x99FFFFFFu),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        SetColumn(_time, 1);
        Children.Add(_time);

        Loaded += (_, _) =>
        {
            if (_attached) return;
            _attached = true;
            _state.Attach();
            _state.Changed += OnChanged;
            CompositionTarget.Rendering += OnFrame;
            OnChanged(null, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            if (!_attached) return;
            _attached = false;
            _state.Detach();
            _state.Changed -= OnChanged;
            CompositionTarget.Rendering -= OnFrame;
        };
    }

    private void OnChanged(object? sender, EventArgs e) => SetCover(_cover, _state.Art, 6);

    private void OnFrame(object? sender, object e)
    {
        var position = _state.Position;
        var (sung, rest) = FlowLyrics.Parts(_state.Lines, position * 1000);
        if (sung.Length == 0 && rest.Length == 0) rest = _state.Title;
        if (_sung.Text != sung) _sung.Text = sung;
        if (_rest.Text != rest) _rest.Text = rest;
        var t = TimeSpan.FromSeconds(Math.Max(0, position));
        var clock = $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";
        if (_time.Text != clock) _time.Text = clock;
    }
}
