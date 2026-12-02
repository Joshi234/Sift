using Avalonia.Controls;
using Avalonia.Threading;

namespace Sift.App.Services;

public sealed class AvaloniaScheduler : IUiScheduler
{
    public void Post(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Background);

    public void PostDelayed(Action action, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
        else DispatcherTimer.RunOnce(action, delay, DispatcherPriority.Background);
    }
}

public sealed class AvaloniaClipboard : IClipboardService
{
    private readonly TopLevel _top;
    public AvaloniaClipboard(TopLevel top) => _top = top;

    public async Task SetTextAsync(string text)
    {
        if (_top.Clipboard is { } cb) await cb.SetTextAsync(text);
    }
}
