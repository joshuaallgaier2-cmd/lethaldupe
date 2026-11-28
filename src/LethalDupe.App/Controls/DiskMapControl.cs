using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using LethalDupe.Core;

namespace LethalDupe.Controls;

public sealed class DiskSlice
{
    public required string Label { get; init; }
    public required string Detail { get; init; }
    public required ulong Offset { get; init; }
    public required ulong Length { get; init; }
    public ulong? Used { get; init; }
    public required int ColorIndex { get; init; }
}

public class DiskMapControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<DiskSlice>?> SlicesProperty =
        AvaloniaProperty.Register<DiskMapControl, IReadOnlyList<DiskSlice>?>(nameof(Slices));

    public static readonly StyledProperty<ulong> DiskSizeProperty =
        AvaloniaProperty.Register<DiskMapControl, ulong>(nameof(DiskSize));

    private readonly List<(Rect Bounds, string Tip)> _hits = [];

    static DiskMapControl()
    {
        AffectsRender<DiskMapControl>(SlicesProperty, DiskSizeProperty);
    }

    public IReadOnlyList<DiskSlice>? Slices
    {
        get => GetValue(SlicesProperty);
        set => SetValue(SlicesProperty, value);
    }

    public ulong DiskSize
    {
        get => GetValue(DiskSizeProperty);
        set => SetValue(DiskSizeProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeVariantChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeVariantChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e) => InvalidateVisual();

    private IBrush ResourceBrush(string key, Color fallback)
        => this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : new SolidColorBrush(fallback);
    public override void Render(DrawingContext context)
    {
        _hits.Clear();
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 1 || height <= 1)
            return;

        var track = new Rect(0, 0, width, height);
        context.DrawRectangle(ResourceBrush("LdSurface2Brush", Color.Parse("#EEEDE9")), null, new RoundedRect(track, 8));
        var slices = Slices;
        var diskSize = DiskSize;
        if (slices == null || slices.Count == 0 || diskSize == 0)
            return;

        var ordered = slices.OrderBy(slice => slice.Offset).ToList();
        var pieces = new List<(DiskSlice? Slice, ulong Length)>();
        ulong cursor = 0;
        foreach (var slice in ordered)
        {
            if (slice.Offset > cursor)
                pieces.Add((null, slice.Offset - cursor));
            pieces.Add((slice, slice.Length));
            cursor = Math.Max(cursor, slice.Offset + slice.Length);
        }

        if (cursor < diskSize)
            pieces.Add((null, diskSize - cursor));

        var weights = pieces.Select(piece => (double)piece.Length).ToList();
        var widths = BarLayout.Widths(weights, Math.Max(0, width - 8), 6);
        var x = 4d;
        var innerHeight = Math.Max(4, height - 8);
        for (var i = 0; i < pieces.Count && i < widths.Length; i++)
        {
            var rect = new Rect(x, 4, Math.Max(0, widths[i] - 2), innerHeight);
            if (pieces[i].Slice is { } slice)
            {
                var color = Palette[slice.ColorIndex % Palette.Length];
                context.DrawRectangle(new SolidColorBrush(color), null, new RoundedRect(rect, 5));
                if (slice.Used is > 0 && slice.Length > 0)
                {
                    var fraction = Math.Clamp((double)slice.Used.Value / slice.Length, 0, 1);
                    var usedRect = new Rect(rect.X, rect.Y, Math.Max(2, rect.Width * fraction), rect.Height);
                    context.DrawRectangle(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), null, new RoundedRect(usedRect, 5));
                }

                if (rect.Width > 56)
                {
                    var text = new FormattedText(slice.Label, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 12, Brushes.White);
                    context.DrawText(text, new Point(rect.X + 8, rect.Y + Math.Max(0, (rect.Height - text.Height) / 2)));
                }

                _hits.Add((rect, slice.Detail));
            }

            x += widths[i];
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        var hit = _hits.LastOrDefault(item => item.Bounds.Contains(point));
        ToolTip.SetTip(this, hit.Tip);
    }

    private static readonly Color[] Palette =
    [
        Color.Parse("#3B5BDB"),
        Color.Parse("#2F9E44"),
        Color.Parse("#E67700"),
        Color.Parse("#748FFC"),
        Color.Parse("#1098AD"),
        Color.Parse("#7048E8"),
        Color.Parse("#2B44B8"),
        Color.Parse("#D6336C"),
    ];
}
