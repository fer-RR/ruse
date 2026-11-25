namespace Ruse.App;

internal sealed partial class WebShellController
{
    private long _lastDeepFilterNetPublish;

    private async void DownloadDeepFilterNetModel()
    {
        if (_deepFilterNetDownloadCancel != null)
        {
            SetStatus("DeepFilterNet is already downloading.", isError: true);
            return;
        }

        var cancel = new CancellationTokenSource();
        _deepFilterNetDownloadCancel = cancel;
        var progress = new Progress<TtsModelProgress>(PublishDeepFilterNetProgress);
        try
        {
            await DeepFilterNetModel.DownloadAsync(progress, cancel.Token);
            SetStatus("DeepFilterNet model installed.");
            RefreshEffectsAndChains();
            PublishGraph();
        }
        catch (OperationCanceledException)
        {
            SetStatus("DeepFilterNet download cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus("DeepFilterNet download failed: " + ex.Message, isError: true);
        }
        finally
        {
            _deepFilterNetDownloadCancel = null;
            cancel.Dispose();
            PublishSettings();
        }
    }

    private void PublishDeepFilterNetProgress(TtsModelProgress progress)
    {
        _deepFilterNetDownload = progress;
        long now = Environment.TickCount64;
        bool terminal = progress.Phase is "done" or "error" or "cancelled";
        if (!terminal && now - _lastDeepFilterNetPublish < 100)
        {
            return;
        }

        _lastDeepFilterNetPublish = now;
        PublishSettings();
    }

    private async void DeleteDeepFilterNetModel()
    {
        try
        {
            _deepFilterNetDownloadCancel?.Cancel();
            _deepFilterNetDownload = null;
            await DeepFilterNetModel.DeleteAsync().ConfigureAwait(true);
            RefreshEffectsAndChains();
            PublishGraph();
            PublishSettings();
            SetStatus("DeepFilterNet model deleted.");
        }
        catch (Exception ex)
        {
            SetStatus("Could not delete the DeepFilterNet model. Restart Ruse and try again: " + ex.Message, isError: true);
        }
    }
}
