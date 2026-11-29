namespace RfbDesk.Protocol;

/// <summary>One strip picture in Annex B format. Strip zero is the SSRC of the first IRAP.
/// ArrivedTimestamp is the Stopwatch timestamp of the packet that closed this picture.</summary>
public sealed record VideoAccessUnit(int Strip, uint RtpTimestamp, ushort Don, bool Irap, long ArrivedTimestamp, byte[] Data);

/// <summary>Collects a picture's NAL units after DON ordering, including any leading parameter sets.</summary>
internal sealed class AccessUnitAssembler
{
    private uint? baseSsrc;
    private ushort don;
    private bool irap;
    private readonly List<byte[]> units = [];
    private int length;
    internal long Incomplete { get; private set; }

    internal VideoAccessUnit? Add(NalUnit unit)
    {
        if (units.Count > 0 && unit.Don != don)
        {
            Incomplete++;
            Clear();
        }
        don = unit.Don;
        if (unit.Irap)
        {
            baseSsrc ??= unit.Ssrc;
            irap = true;
        }
        units.Add(unit.Data);
        length = checked(length + 4 + unit.Data.Length);
        if (!unit.Last) return null;

        VideoAccessUnit? picture = null;
        uint? strip = unchecked(unit.Ssrc - baseSsrc);
        if (strip is < 16)
        {
            var data = new byte[length];
            int offset = 0;
            foreach (var nal in units)
            {
                data[offset + 3] = 1;
                nal.CopyTo(data, offset + 4);
                offset += 4 + nal.Length;
            }
            picture = new((int)strip.Value, unit.Timestamp, don, irap, unit.ArrivedTimestamp, data);
        }
        else Incomplete++;
        Clear();
        return picture;
    }

    private void Clear()
    {
        units.Clear();
        length = 0;
        irap = false;
    }
}
