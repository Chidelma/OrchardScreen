namespace OrchardScreen.Client.Tests;

public class DisplayLayoutTests
{
    internal static readonly DisplayLayout LayoutA = new(3840, 2400, 7680, 4800, uint.MaxValue, 5, [
        new(120, new(0, 0, 1920, 1200), new(0, 0, 3840, 2400), 1),
        new(121, new(1920, 1200, 1920, 1200), new(3840, 2400, 3840, 2400), 0),
        new(122, new(1920, 0, 1920, 1200), new(3840, 0, 3840, 2400), 0)
    ]);
    internal static readonly DisplayLayout LayoutB = new(3840, 1800, 7680, 3000, uint.MaxValue, 5, [
        new(130, new(0, 0, 1920, 1200), new(3840, 600, 3840, 2400), 1),
        new(131, new(-1920, -600, 1920, 1200), new(0, 0, 3840, 2400), 0)
    ]);

    [Theory]
    [InlineData(false, 960, 600, 1920, 1200)]
    [InlineData(false, 2880, 600, 5760, 1200)]
    [InlineData(false, 2880, 1800, 5760, 3600)]
    [InlineData(true, -960, 0, 1920, 1200)]
    [InlineData(true, 960, 900, 5760, 2400)]
    [InlineData(true, -1870, -550, 100, 100)]
    public void MeasuredGlobalPointsMapToWire(bool upstream, int x, int y, int wireX, int wireY)
    {
        Assert.Equal((wireX, wireY), (upstream ? LayoutB : LayoutA).GlobalToWire(new(x, y)));
    }

    [Fact]
    public void NearestPointInGapsAndBeyondEdges()
    {
        Assert.Equal(new(1000, 1199), LayoutA.ClampGlobal(new(1000, 1800)));
        Assert.Equal(new(1920, 1800), LayoutA.ClampGlobal(new(1800, 1800)));
        Assert.Equal(new(3839, 2399), LayoutA.ClampGlobal(new(9999, 9999)));
        Assert.Equal(new(-1920, -600), LayoutB.ClampGlobal(new(-9999, -9999)));
        Assert.Equal(new(-0.25, -50), LayoutB.ClampGlobal(new(-0.25, -50)));
    }

    [Fact]
    public void MixedBackingScalesAreAppliedPerDisplayIncludingFractionalPoints()
    {
        var layout = LayoutB with { Displays = [LayoutB.Displays[0],
            LayoutB.Displays[1] with { ScaledBounds = new(-1920, -300, 1920, 1200) }] };
        Assert.Equal((5761, 901), layout.GlobalToWire(new(0.75, 0.75)));
        Assert.Equal((960, 600), layout.GlobalToWire(new(-959.25, 0.75)));
    }

    internal static byte[] Payload(DisplayLayout layout)
    {
        var data = new byte[20 + 56 * layout.Displays.Count];
        Wire.Put16(data, 0, 5);
        Wire.Put16(data, 2, layout.LogicalWidth);
        Wire.Put16(data, 4, layout.LogicalHeight);
        Wire.Put16(data, 6, layout.Width);
        Wire.Put16(data, 8, layout.Height);
        Wire.Put32(data, 10, layout.CurrentDisplay);
        Wire.Put32(data, 14, layout.Flags);
        Wire.Put16(data, 18, layout.Displays.Count);
        void Bounds(int pos, Rectangle bounds)
        {
            Wire.Put16(data, pos, unchecked((ushort)bounds.Y));
            Wire.Put16(data, pos + 2, unchecked((ushort)bounds.X));
            Wire.Put16(data, pos + 4, bounds.Y + bounds.Height);
            Wire.Put16(data, pos + 6, bounds.X + bounds.Width);
        }
        int pos = 20;
        foreach (var display in layout.Displays)
        {
            Wire.Put32(data, pos + 16, display.Id);
            Bounds(pos + 20, display.GlobalBounds);
            Bounds(pos + 28, display.ScaledBounds);
            Wire.Put32(data, pos + 36, display.Flags);
            pos += 56;
        }
        return data;
    }
}
