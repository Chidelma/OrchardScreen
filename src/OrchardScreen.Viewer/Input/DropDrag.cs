using System.Security.Cryptography;
using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Input;

// Owned by the UI thread. InputSender is the sole consumer of the transition sequence.
internal sealed class DropDrag
{
    private readonly Func<bool> supported;
    private readonly InputQueue input;
    private readonly Action<uint, IReadOnlyList<UploadSource>> register;
    private UploadSource[] sources = [];
    private uint nextId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    private uint active;
    private int lastX, lastY;
    private PresentationRegion lastRegion;
    private bool detached;

    public DropDrag(RfbSession session, InputQueue input, FileTransfers transfers)
        : this(() => session.CanReceiveFiles, input, transfers.Register) { }

    internal DropDrag(Func<bool> supported, InputQueue input, Action<uint, IReadOnlyList<UploadSource>> register)
    {
        this.supported = supported;
        this.input = input;
        this.register = register;
    }

    /// <summary>Entered with files the Mac can receive; the drag hasn't been dropped or left.</summary>
    public bool Accepting => sources.Length != 0;

    public bool Enter(IReadOnlyList<string> paths)
    {
        Leave();
        if (detached || !supported()) return false;
        try { sources = UploadSources.Select(paths); }
        catch (Exception e) when (UploadSources.IsSourceError(e)) { return false; }
        return sources.Length != 0;
    }

    public void Over(bool inside, int x, int y, PresentationRegion region = default)
    {
        if (!inside || sources.Length == 0) return;
        bool first = active == 0;
        if (first)
        {
            if (++nextId == 0) nextId = 1;
            active = nextId;
            input.Add(InputMessage.DragMove(x, y, PointerButtons.None, preservePosition: true) with { Region = region });
            input.Add(InputMessage.DragEnter(active, sources.Select(s => s.Item).ToArray()) with { Region = region });
        }
        lastX = x;
        lastY = y;
        lastRegion = region;
        input.Add(InputMessage.DragMove(x, y, PointerButtons.Left, preservePosition: first) with { Region = region });
    }

    public void Drop(bool inside, int x, int y, PresentationRegion region = default)
    {
        if (!inside) { Leave(); return; }
        if (sources.Length == 0) return;
        if (active == 0) Over(true, x, y, region);
        // Register before the consumer can send the release and receive a fast FileRequest.
        register(active, sources);
        input.Add(InputMessage.DragMove(x, y, PointerButtons.None, preservePosition: true) with { Region = region });
        active = 0;
        sources = [];
    }

    public void Leave()
    {
        if (active != 0)
        {
            input.Add(InputMessage.DragCancel(active));
            input.Add(InputMessage.DragMove(lastX, lastY, PointerButtons.None, preservePosition: true) with { Region = lastRegion });
        }
        active = 0;
        sources = [];
    }

    public void Detach()
    {
        detached = true;
        Leave();
    }
}
