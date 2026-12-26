using System.Windows.Threading;
using Screen.Core;

namespace Screen.App;

/// <summary>
/// Render a snapshot on an STA without sharing any live WPF controls with the worker.
/// No dispatcher thread is kept alive between captures.
/// </summary>
internal static class WpfImageWorker
{
    internal static Task<PixelBuffer> RenderAsync(Func<PixelBuffer> render, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return Task.FromCanceled<PixelBuffer>(token);
        }
        var result = new TaskCompletionSource<PixelBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                PixelBuffer image;
                try
                {
                    image = render();
                }
                finally
                {
                    // A shutdown error must fault this operation rather than
                    // escaping the thread's exception handler and ending the app.
                    Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
                }
                token.ThrowIfCancellationRequested();
                result.TrySetResult(image);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                result.TrySetCanceled(token);
            }
            catch (Exception exception)
            {
                result.TrySetException(exception);
            }
        })
        {
            Name = "Flick image rendering",
            IsBackground = true
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return result.Task;
    }
}
