using Spectre.Console;
using Spectre.Console.Rendering;

internal sealed class TerminalLine(IRenderable content) : Renderable
{
    protected override Measurement Measure(RenderOptions options, int maxWidth) =>
        content.Measure(options, maxWidth);

    protected override IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
    {
        var remaining = Math.Max(1, maxWidth - 1);
        yield return Segment.Empty;

        // A paragraph can wrap between styled segments even with Overflow.Crop.
        foreach (var segment in content.Render(options, int.MaxValue))
        {
            if (segment.IsLineBreak || remaining == 0)
                yield break;

            var cells = segment.CellCount();
            if (cells > remaining)
            {
                if (Segment.Truncate(segment, remaining) is { } cropped)
                    yield return cropped;
                yield break;
            }

            yield return segment;
            remaining -= cells;
        }
    }
}
