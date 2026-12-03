using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace EliteSIP.App.Theme;

/// <summary>
/// Шкала уровня из 24 сегментов — перевод <c>Theme/LevelMeter</c>: зелёный до
/// 75 %, жёлтый до 92 %, красный выше, пик держится полсекунды, уровень — по
/// корню, как слышит ухо. Числа те же, что у Windows и macOS.
/// </summary>
public sealed class LevelMeter : Control
{
    public static readonly StyledProperty<double> LevelProperty =
        AvaloniaProperty.Register<LevelMeter, double>(nameof(Level));

    public static readonly StyledProperty<IBrush?> ActiveBrushProperty = AvaloniaProperty.Register<LevelMeter,IBrush?>(nameof(ActiveBrush));
    public static readonly StyledProperty<IBrush?> TrackBrushProperty = AvaloniaProperty.Register<LevelMeter,IBrush?>(nameof(TrackBrush));
    public IBrush? ActiveBrush { get=>GetValue(ActiveBrushProperty);set=>SetValue(ActiveBrushProperty,value); }
    public IBrush? TrackBrush { get=>GetValue(TrackBrushProperty);set=>SetValue(TrackBrushProperty,value); }

    private const int Segments = 24;
    private const double GreenUntil = 0.75;
    private const double YellowUntil = 0.92;
    private const double Gap = 2;
    private static readonly TimeSpan PeakHold = TimeSpan.FromMilliseconds(500);

    private static readonly IBrush Green = new ImmutableSolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59));
    private static readonly IBrush Yellow = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xCC, 0x00));
    private static readonly IBrush Red = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));

    private double _shown;
    private double _peak;
    private DateTime _peakAt;

    static LevelMeter()
    {
        AffectsRender<LevelMeter>(LevelProperty,ActiveBrushProperty,TrackBrushProperty);
    }

    public LevelMeter()
    {
        Height = 10;
    }

    public double Level
    {
        get => GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property != LevelProperty)
        {
            return;
        }

        _shown = Math.Sqrt(Math.Clamp(change.GetNewValue<double>(), 0, 1));
        if (_shown == 0) { _peak = 0; return; }
        var now = DateTime.UtcNow;
        if (_shown >= _peak || now - _peakAt > PeakHold)
        {
            _peak = _shown;
            _peakAt = now;
        }
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var unlit = TrackBrush ?? (this.TryFindResource("SeparatorBrush", ActualThemeVariant, out var found) && found is IBrush brush
            ? brush
            : Brushes.LightGray);

        var segments = Math.Clamp((int)(width / (2 * Gap)), 1, Segments);
        var segment = (width - (Gap * (segments - 1))) / segments;
        var lit = (int)Math.Round(_shown * segments);
        var peak = Math.Clamp((int)Math.Ceiling(_peak * segments) - 1, -1, segments - 1);

        for (var index = 0; index < segments; index++)
        {
            var position = (index + 1) / (double)segments;
            var color = position <= GreenUntil ? Green : position <= YellowUntil ? Yellow : Red;
            var on = index < lit || (index == peak && _peak > 0.02);
            context.DrawRectangle(on ? ActiveBrush ?? color : unlit, null, new RoundedRect(new Rect(index * (segment + Gap), 0, segment, height), 1.5));
        }
    }
}
