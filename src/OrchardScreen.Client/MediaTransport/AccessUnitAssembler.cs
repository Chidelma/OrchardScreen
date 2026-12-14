namespace OrchardScreen.Client;

/// <summary>One strip picture in Annex B format. Strip zero is the SSRC of the first IRAP.
/// ArrivedTimestamp is the Stopwatch timestamp of the packet that closed this picture.</summary>
public sealed record VideoAccessUnit(int Strip, uint RtpTimestamp, ushort Don, bool Irap, long ArrivedTimestamp, byte[] Data)
{
    public int Generation { get; init; }
    public (int Width, int Height)? CanvasSize { get; init; }
}

/// <summary>Collects a picture's NAL units after DON ordering, including any leading parameter sets.</summary>
internal sealed class AccessUnitAssembler
{
    internal uint? BaseSsrc { get; private set; }
    private ushort don;
    private bool irap;
    private readonly List<byte[]> units = [];
    private readonly byte[]?[] parameterSets = new byte[3][];
    private int inlineSets;
    private int length;
    private long lastArrival;
    internal long Incomplete { get; private set; }

    internal void RememberParameterSet(NalUnit unit)
    {
        // A single-unit picture can pass its array to a decoder outside the protocol library.
        if (unit.Type is >= 32 and <= 34) parameterSets[unit.Type - 32] = (byte[])unit.AnnexB.Clone();
    }

    internal VideoAccessUnit? Add(NalUnit unit) => Add(unit, 0, false);

    internal VideoAccessUnit? Add(NalUnit unit, int generation, bool restarting, (int Width, int Height)? canvasSize = null)
    {
        if (units.Count > 0 && unit.Don != don)
        {
            Incomplete++;
            Clear();
        }
        don = unit.Don;
        if (unit.Irap)
        {
            BaseSsrc ??= unit.Ssrc;
            irap = true;
        }
        units.Add(unit.AnnexB);
        if (unit.Type is >= 32 and <= 34) inlineSets |= 1 << (unit.Type - 32);
        lastArrival = Math.Max(lastArrival, unit.ArrivedTimestamp);
        length = checked(length + unit.AnnexB.Length);
        if (!unit.Last) return null;

        VideoAccessUnit? picture = null;
        uint? strip = unchecked(unit.Ssrc - BaseSsrc);
        if (strip is < 16)
        {
            // A refresh IDR can omit the parameter sets sent at the beginning of this session.
            bool prepend = restarting && irap && inlineSets != 7 && parameterSets.All(p => p is not null);
            byte[] data = units.Count == 1 && !prepend ? unit.AnnexB : JoinUnits(prepend);
            picture = new((int)strip.Value, unit.Timestamp, don, irap, lastArrival, data) { Generation = generation, CanvasSize = canvasSize };
        }
        else Incomplete++;
        Clear();
        return picture;
    }

    private byte[] JoinUnits(bool prepend)
    {
        int prefix = prepend ? parameterSets.Sum(p => p!.Length) : 0;
        var data = new byte[checked(prefix + length)];
        int offset = 0;
        void Append(byte[] nal)
        {
            nal.CopyTo(data, offset);
            offset += nal.Length;
        }
        if (prepend) foreach (var nal in parameterSets) Append(nal!);
        foreach (var nal in units) Append(nal);
        return data;
    }

    internal bool HasParameterSets => parameterSets.All(p => p is not null);

    internal void StartStream(uint? baseSsrc)
    {
        Clear();
        BaseSsrc = baseSsrc;
        Array.Clear(parameterSets);
    }

    internal void Clear()
    {
        units.Clear();
        length = 0;
        inlineSets = 0;
        lastArrival = 0;
        irap = false;
    }
}
