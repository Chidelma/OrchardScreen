using System.Diagnostics;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Input;

namespace OrchardScreen.Viewer.Diagnostics;

internal readonly record struct BatchTiming(long Enqueued, long PixelArrival);

// A scroll event carries its gesture through the FIFO, even if a later gesture has already started.
internal sealed class WheelGesture(bool touchpad, long first)
{
    public readonly bool Touchpad = touchpad;
    public readonly long First = first;
    public long Last = first;
    public bool Sent;
}

internal sealed class PerfCounters
{
    private readonly Lock gate = new();
    private PerfInterval interval = new();
    private readonly Queue<long> characterKeys = new();
    private readonly WheelGesture?[] gestures = new WheelGesture?[2];
    private int pending;
    private long pendingBytes;

    public void Update(UpdateStats u)
    {
        lock (gate)
        {
            interval.Updates++;
            if (u.Pixels + u.Copied > 0) interval.Painted++;
            interval.Bytes += u.Bytes;
            interval.Pixels += u.Pixels;
            interval.Copied += u.Copied;
            interval.Latency.Add(u.Latency.TotalMilliseconds);
            interval.Busy.Add(u.Busy.TotalMilliseconds);
            interval.Decode.Add(u.Decode.TotalMilliseconds);
            interval.Deliver.Add(u.Deliver.TotalMilliseconds);
        }
    }

    public void Pending(int count, long bytes)
    {
        lock (gate)
        {
            (pending, pendingBytes) = (count, bytes);
            interval.PendingMax = Math.Max(count, interval.PendingMax);
            interval.PendingBytesMax = Math.Max(bytes, interval.PendingBytesMax);
        }
    }

    public void Uploaded(long bytes)
    {
        lock (gate) interval.UploadBytes += bytes;
    }

    public void Ready(long waitTicks)
    {
        lock (gate) interval.Ready.Add(Stopwatch.GetElapsedTime(0, waitTicks).TotalMilliseconds);
    }

    public void Presented(List<BatchTiming> batches, long start, long end)
    {
        lock (gate)
        {
            interval.Batches.Add(batches.Count);
            interval.Present.Add(Ms(start, end));
            long latestArrival = 0;
            foreach (var batch in batches)
            {
                interval.QueueDelay.Add(Ms(batch.Enqueued, start));
                latestArrival = Math.Max(latestArrival, batch.PixelArrival);
            }
            while (characterKeys.TryPeek(out long key) && key < latestArrival)
            {
                characterKeys.Dequeue();
                interval.Echo.Add(Ms(key, start));
            }
        }
    }

    public WheelGesture Wheel(bool touchpad, bool horizontal, int delta, long now)
    {
        lock (gate)
        {
            int device = touchpad ? 1 : 0;
            var wheel = interval.Wheels[device];
            wheel.Events++;
            wheel.Delta += delta;
            if (horizontal)
            {
                wheel.HorizontalEvents++;
                wheel.HorizontalDelta += delta;
            }
            var gesture = gestures[device];
            if (gesture is null || now - gesture.Last > Stopwatch.Frequency / 5)
                gestures[device] = gesture = new(touchpad, now);
            gesture.Last = now;
            return gesture;
        }
    }

    public void Written(InputMessage message, long? timestamp = null)
    {
        lock (gate)
        {
            // Observe completion in the same critical section as echo matching.
            long now = timestamp ?? Stopwatch.GetTimestamp();
            interval.Send.Add(Ms(message.Enqueued, now));
            if (message.Kind == InputKind.Move) interval.Moves++;
            if (message.Kind == InputKind.Key && message.Down && IsCharacter(message.Symbol))
                characterKeys.Enqueue(now);
            if (message.Gesture is { } gesture)
            {
                var wheel = interval.Wheels[gesture.Touchpad ? 1 : 0];
                wheel.WrittenEvents++;
                if (!gesture.Sent) wheel.FirstStep.Add(Ms(gesture.First, now));
                gesture.Sent = true;
            }
        }
    }

    // Printable Latin-1, Unicode and the printable numeric keypad keysyms emitted by PhysicalKeys.
    private static bool IsCharacter(uint symbol) => symbol is >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff
        or >= 0x01000100 and <= 0x0110ffff or >= 0xffaa and <= 0xffb9;

    private static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;

    public PerfInterval Take()
    {
        lock (gate)
        {
            var previous = interval;
            interval = new() { PendingMax = pending, PendingBytesMax = pendingBytes };
            return previous;
        }
    }
}
