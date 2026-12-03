using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OrchardScreen.Windows.Clipboard;

// Power Manager calls this registration directly. HWND_MESSAGE windows do not receive broadcasts.
internal sealed class SuspendNotification : IDisposable
{
    private const uint DeviceNotifyCallback = 2, ApmSuspend = 4;
    private readonly Action suspend;
    private readonly Callback callback;
    private readonly nint registration;

    internal SuspendNotification(Action suspend)
    {
        this.suspend = suspend;
        callback = OnPowerEvent;
        var recipient = new SubscribeParameters { Callback = Marshal.GetFunctionPointerForDelegate(callback) };
        uint error = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, in recipient, out registration);
        if (error != 0) throw new Win32Exception((int)error);
    }

    internal uint OnPowerEvent(nint context, uint type, nint setting)
    {
        if (type == ApmSuspend) suspend();
        return 0;
    }

    public void Dispose()
    {
        uint error = PowerUnregisterSuspendResumeNotification(registration);
        GC.KeepAlive(callback);
        if (error != 0) throw new Win32Exception((int)error);
    }

    private delegate uint Callback(nint context, uint type, nint setting);
    [StructLayout(LayoutKind.Sequential)]
    private struct SubscribeParameters { internal nint Callback, Context; }

    [DllImport("powrprof")] private static extern uint PowerRegisterSuspendResumeNotification(uint flags,
        in SubscribeParameters recipient, out nint registration);
    [DllImport("powrprof")] private static extern uint PowerUnregisterSuspendResumeNotification(nint registration);
}
