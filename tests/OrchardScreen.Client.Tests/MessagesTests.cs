using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class MessagesTests
{
    [Fact]
    public void PublicKeyRequestIncludesSelectorAndEmptyEnvelopeInOneWrite()
    {
        Assert.Equal("210000000A01005253413100000000", Convert.ToHexString(Type33.SelectAndRequestKey()));
    }

    [Fact]
    public void StartupMessagesMatchWireExamples()
    {
        Assert.Equal("524642203030332E3838390A", Convert.ToHexString(Messages.Banner));
        Assert.Equal("C1", Convert.ToHexString(Messages.ClientInit));
        Assert.Equal("120000010001000100000001", Convert.ToHexString(Messages.Encryption1));
        Assert.Equal("1200000200010000", Convert.ToHexString(Messages.Encryption2));
        Assert.Equal("09000001FFFFFFFF0000000007800438", Convert.ToHexString(Messages.AutoUpdate(1920, 1080)));
        Assert.Equal("03000000000007800438", Convert.ToHexString(Messages.FrameRequest(1920, 1080)));
    }

    [Theory]
    // macOS: a binary block (the non-zero bytes vary) ending in NULs, then the UTF-8 name.
    [InlineData("0000000000529A8B7C2F6D00000000000000000000", "shenxianovoのMac mini")]
    [InlineData("", "Mac mini")]
    public void DesktopNameIsTheTextAfterTheLastNul(string prefix, string name)
    {
        byte[] field = [.. Convert.FromHexString(prefix), .. System.Text.Encoding.UTF8.GetBytes(name)];
        Assert.Equal(name, Messages.DesktopName(field));
    }

    [Fact]
    public void FiveModeDescriptorUsesDescriptorRelativeOffsets()
    {
        var modes = new Messages.Mode[] { new(3840,2160,1920,1080), new(1920,1080,1920,1080),
            new(1600,900,1600,900), new(1280,720,1280,720), new(1024,768,1024,768) };
        var b = Messages.DisplayConfiguration(modes);
        Assert.Equal(308, b.Length);
        Assert.Equal(304, Wire.U16(b, 2));
        Assert.Equal(296, Wire.U16(b, 12));
        Assert.Equal(5, Wire.U16(b, 12 + 0x9a));
        Assert.Equal(0u, Wire.U32(b, 12 + 0x7a));
        Assert.Equal(0u, Wire.U32(b, 12 + 0x96));
        Assert.Equal("00000F00000008700000078000000438404E00000000000000000000",
            Convert.ToHexString(b.AsSpan(12 + 0x9c, 28)));
    }

    [Fact]
    public void DynamicRetinaDescriptorSelectsItsSingleModeWithinTheBackingBounds()
    {
        var message = Messages.DynamicDisplayConfiguration(new(3144, 1792, 1572, 896));
        Assert.Equal(196, message.Length);
        Assert.Equal(message.Length - 4, Wire.U16(message, 2));
        var descriptor = message.AsSpan(12);
        Assert.Equal(1u, Wire.U32(descriptor, 0x7a));
        Assert.Equal(4u, Wire.U32(descriptor, 0x7e));
        Assert.Equal(3840u, Wire.U32(descriptor, 0x8a));
        Assert.Equal(2160u, Wire.U32(descriptor, 0x8e));
        Assert.Equal(0, Wire.U16(descriptor, 0x92));
        Assert.Equal(0, Wire.U16(descriptor, 0x94));
        Assert.Equal(0u, Wire.U32(descriptor, 0x96));
        Assert.Equal(1, Wire.U16(descriptor, 0x9a));
        Assert.Equal("00000C48000007000000062400000380", Convert.ToHexString(descriptor.Slice(0x9c, 16)));
    }
}
