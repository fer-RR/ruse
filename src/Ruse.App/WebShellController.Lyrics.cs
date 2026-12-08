using System.IO;
using Microsoft.Win32;
using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private async void FindLyrics(string id, bool refresh)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            Post("lyrics-result", new LyricsState
            {
                NodeId = id,
                Status = "error",
                Error = "Load a file before looking up lyrics.",
            });
            return;
        }

        string path = source.FilePath;
        double duration = source.FileDurationSeconds;
        Post("lyrics-result", new LyricsState
        {
            NodeId = id,
            Status = "loading",
            Title = Path.GetFileNameWithoutExtension(path),
        });

        try
        {
            LyricsState state = await Task.Run(
                () => LyricsService.FindAsync(id, path, duration, refresh, CancellationToken.None))
                .ConfigureAwait(true);
            if (!_disposed && _nodes.ContainsKey(id))
            {
                Post("lyrics-result", state);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                Post("lyrics-result", new LyricsState
                {
                    NodeId = id,
                    Status = "error",
                    Error = ex.Message,
                });
            }
        }
    }

    private void SetLyricsOffset(string id, int offsetMs)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return;
        }

        LyricsState? state = LyricsService.SetOffset(id, source.FilePath, offsetMs);
        if (state != null && !_disposed)
        {
            Post("lyrics-result", state);
        }
    }

    private void ImportLyrics(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Import lyrics",
            Filter = "LRC lyrics (*.lrc)|*.lrc|Text files (*.txt)|*.txt|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        try
        {
            LyricsState state = LyricsService.Import(
                id, source.FilePath, source.FileDurationSeconds, dialog.FileName);
            if (!_disposed)
            {
                Post("lyrics-result", state);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                Post("lyrics-result", new LyricsState
                {
                    NodeId = id,
                    Status = "error",
                    Error = ex.Message,
                });
            }
        }
    }

    private void ClearLyrics(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return;
        }

        LyricsService.Clear(source.FilePath);
        if (!_disposed)
        {
            Post("lyrics-result", new LyricsState { NodeId = id, Status = "cleared" });
        }
    }
}
