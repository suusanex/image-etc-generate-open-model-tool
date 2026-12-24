using Microsoft.UI.Reactor;
using Microsoft.UI.Windowing;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.Graphics.Imaging;

sealed class GenerationNotifications(string root)
{
    const string Tag = "generation";
    AppNotificationManager? manager;
    string? thumbnail;
    bool closed;

    static bool IsAnyAppWindowActive()
    {
        var windows = ReactorApp.Windows;
        if (windows.Count > 0)
            return windows.Any(w => w.IsActive);
        return ReactorApp.PrimaryWindow?.IsActive ?? false;
    }

    public async Task ResetAsync(bool enabled)
    {
        var window = ReactorApp.PrimaryWindow;
        if (window is null || closed) return;
        bool first = manager is null;
        if (manager is null)
        {
            if (!enabled) return;
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            var candidate = AppNotificationManager.Default;
            void Activate(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
            {
                dispatcher.TryEnqueue(() =>
                {
                    if (closed) return;
                    if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                        presenter.Restore();
                    window.Activate();
                });
            }
            candidate.NotificationInvoked += Activate;
            try { candidate.Register(); }
            catch { candidate.NotificationInvoked -= Activate; throw; }
            manager = candidate;
            window.Closed += (_, _) =>
            {
                closed = true;
                candidate.NotificationInvoked -= Activate;
                try { _ = candidate.RemoveByTagAsync(Tag); candidate.Unregister(); }
                catch (Exception) { } // 終了時は通知基盤が停止済みの場合がある。
                DeleteThumbnail();
            };
        }
        DeleteThumbnail();
        if (!first) await manager.RemoveByTagAsync(Tag);
    }

    void DeleteThumbnail()
    {
        if (thumbnail is null) return;
        try { File.Delete(thumbnail); thumbnail = null; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    async Task<Uri> MakePreviewAsync(byte[] png)
    {
        using var input = new MemoryStream(png).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        double scale = Math.Min(1, 480d / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform
            {
                ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale))
            }, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        if (closed) throw new OperationCanceledException();
        var path = Path.Combine(root, $"notification-{Guid.NewGuid():N}.png");
        thumbnail = path;
        using var reader = output.GetInputStreamAt(0).AsStreamForRead();
        using var file = File.Create(path);
        await reader.CopyToAsync(file);
        return new Uri(path);
    }

    public async Task<string> ShowRunResultAsync(bool enabled, bool includePreview, bool cancelled,
        bool succeeded, string? latestPngPath, string detail)
    {
        var window = ReactorApp.PrimaryWindow;
        if (closed || window is null ||
            !GenerationFeedback.ShouldNotify(enabled, IsAnyAppWindowActive(), cancelled)) return "";
        if (manager is null)
        {
            await ResetAsync(true);
            if (manager is null) return "";
        }
        var builder = new AppNotificationBuilder()
            .AddText(succeeded ? "Image generation completed" : "Image generation failed")
            .AddText(detail);
        string warning = "";
        if (succeeded && includePreview && !string.IsNullOrEmpty(latestPngPath) && File.Exists(latestPngPath))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(latestPngPath);
                builder.SetInlineImage(await MakePreviewAsync(bytes));
            }
            catch (Exception) { DeleteThumbnail(); warning = "Notification preview unavailable."; }
        }
        if (closed || IsAnyAppWindowActive()) { DeleteThumbnail(); return ""; }
        var notification = builder.BuildNotification();
        notification.Tag = Tag;
        manager.Show(notification);
        return warning;
    }

    public async Task<string> ShowAsync(bool enabled, bool includePreview, bool cancelled, byte[]? png, string detail)
    {
        var window = ReactorApp.PrimaryWindow;
        if (closed || window is null ||
            !GenerationFeedback.ShouldNotify(enabled, IsAnyAppWindowActive(), cancelled)) return "";
        if (manager is null)
        {
            await ResetAsync(true);
            if (manager is null) return "";
        }
        var builder = new AppNotificationBuilder()
            .AddText(png is null ? "Image generation failed" : "Image generation completed")
            .AddText(detail);
        string warning = "";
        if (png is not null && includePreview)
        {
            try { builder.SetInlineImage(await MakePreviewAsync(png)); }
            catch (Exception) { DeleteThumbnail(); warning = "Notification preview unavailable."; }
        }
        if (closed || IsAnyAppWindowActive()) { DeleteThumbnail(); return ""; }
        var notification = builder.BuildNotification();
        notification.Tag = Tag;
        manager.Show(notification);
        return warning;
    }
}
