namespace OrchardScreen.Client;

internal static class VideoRefreshRequest
{
    internal static byte[] Build(uint viewerSsrc)
    {
        byte[] fir = [0x80, 192, 0, 1, 0, 0, 0, 0];
        Wire.Put32(fir, 4, viewerSsrc);
        return fir;
    }
}
