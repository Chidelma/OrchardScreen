using Avalonia.Threading;

namespace OrchardScreen.Linux.Clipboard;

/// <summary>Runs clipboard work on the UI thread, which owns Avalonia's clipboard.</summary>
internal interface IUiThread
{
    bool IsCurrent { get; }
    Task<T> Run<T>(Func<Task<T>> work);
}

internal sealed class AvaloniaUiThread : IUiThread
{
    public static readonly AvaloniaUiThread Instance = new();
    public bool IsCurrent => Dispatcher.UIThread.CheckAccess();
    public Task<T> Run<T>(Func<Task<T>> work) => Dispatcher.UIThread.InvokeAsync(work);
}
