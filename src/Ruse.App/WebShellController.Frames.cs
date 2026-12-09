using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private readonly List<FrameDto> _frames = new();

    private void SetFrames(FramesPayload? payload)
    {
        _frames.Clear();
        foreach (var frame in payload?.Frames ?? new List<FrameDto>())
        {
            if (string.IsNullOrWhiteSpace(frame.Id))
            {
                continue;
            }

            _frames.Add(new FrameDto
            {
                Id = frame.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(frame.Name) ? "Group" : frame.Name.Trim(),
                X = frame.X,
                Y = frame.Y,
                Width = Math.Clamp(frame.Width, 60, 20000),
                Height = Math.Clamp(frame.Height, 40, 20000),
            });
        }
    }

    private void SaveFrameTemplate(FrameRefPayload? request)
    {
        var frame = _frames.FirstOrDefault(item => item.Id == request?.Id);
        if (frame == null)
        {
            SetStatus("Select a group before saving a template.");
            return;
        }

        var included = new HashSet<string>(_nodes.Values
            .Where(entry => IsInsideFrame(entry, frame))
            .Select(entry => entry.Id));

        if (included.Count == 0)
        {
            SetStatus("The group is empty; add nodes before saving a template.");
            return;
        }

        var content = BuildPreset(included, -frame.X, -frame.Y);
        content.Name = frame.Name;
        content.Frames.Clear();
        FrameTemplateLibrary.Store(new FrameTemplate
        {
            Name = frame.Name,
            Width = frame.Width,
            Height = frame.Height,
            Content = content,
        });

        _catalog.FrameTemplates = BuildFrameTemplateCatalog();
        Post("catalog", _catalog);
        SetStatus($"Saved template '{frame.Name}' ({included.Count} nodes).");
    }

    /// <summary>
    /// True when the node's center is inside the frame. The web UI uses the
    /// same rule to decide whether a frame gets transport buttons.
    /// </summary>
    private static bool IsInsideFrame(NodeEntry entry, FrameDto frame)
    {
        double width = entry.Width ?? 204;
        double height = entry.Height ?? 120;
        double centerX = entry.X + width / 2;
        double centerY = entry.Y + height / 2;
        return centerX >= frame.X && centerX <= frame.X + frame.Width &&
               centerY >= frame.Y && centerY <= frame.Y + frame.Height;
    }

    /// <summary>
    /// Starts or stops every file player whose center is inside the frame.
    /// Starting routing from a frame only starts that frame's files, so the
    /// button does not leak into other groups.
    /// </summary>
    private async void SetFrameFilePlayers(string frameId, bool playing)
    {
        try
        {
            var frame = _frames.FirstOrDefault(item => item.Id == frameId);
            if (frame == null)
            {
                return;
            }

            var ids = _nodes.Values
                .Where(entry => entry.Source is { Kind: SourceKind.File, HasFile: true } &&
                                IsInsideFrame(entry, frame))
                .Select(entry => entry.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0)
            {
                SetStatus("This group has no file players with a file.");
                return;
            }

            if (!playing)
            {
                if (_routingStartTask is { IsCompleted: false } startingBeforeStop)
                {
                    await startingBeforeStop.ConfigureAwait(true);
                }
                if (_disposed)
                {
                    return;
                }

                StopFrameFilePlayers(ids);
                return;
            }

            if (_routingStopTask is { IsCompleted: false } stopping)
            {
                await stopping.ConfigureAwait(true);
            }
            if (_disposed)
            {
                return;
            }
            if (_routingStartTask is { IsCompleted: false } starting)
            {
                await starting.ConfigureAwait(true);
            }
            if (_disposed)
            {
                return;
            }

            if (!_graph.AutoRun)
            {
                StartRouting(ids);
                if (_routingStartTask is { } startTask)
                {
                    await startTask.ConfigureAwait(true);
                }
                return;
            }

            StartFrameFilePlayers(ids);
        }
        catch (Exception ex)
        {
            ShowError("Could not play the file players in this group: " + ex.Message, ex);
        }
    }

    private void StartFrameFilePlayers(IReadOnlySet<string> ids)
    {
        var players = _nodes.Values
            .Where(entry => ids.Contains(entry.Id) &&
                            entry.Source is { Kind: SourceKind.File, HasFile: true } source)
            .Select(entry => entry.Source!)
            .ToList();
        if (players.Count == 0)
        {
            return;
        }

        long fileStart = _graph.NextFileStartTimestamp();
        int started = 0;
        foreach (var source in players)
        {
            if (source.FilePaused)
            {
                source.ResumeFile();
                started++;
            }
            else if (!source.IsRunning)
            {
                source.StartAt(fileStart);
                started++;
            }
        }

        PublishGraph();
        PublishTelemetry(force: true);
        SetStatus(started > 0
            ? $"{started} file player(s) in this group: playing."
            : "The file players in this group are already playing.");
    }

    private void StopFrameFilePlayers(IReadOnlySet<string> ids)
    {
        int stopped = 0;
        foreach (var entry in _nodes.Values)
        {
            if (!ids.Contains(entry.Id) || entry.Source is not { Kind: SourceKind.File } source)
            {
                continue;
            }

            try
            {
                source.Stop();
                stopped++;
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Could not stop '{entry.Title}': {ex.Message}");
            }
        }

        PublishGraph();
        PublishTelemetry(force: true);
        SetStatus($"{stopped} file player(s) in this group: stopped.");
    }

    private void InsertFrameTemplate(TemplateInsertPayload? request)
    {
        var template = FrameTemplateLibrary.Find(request?.Id);
        if (template == null)
        {
            SetStatus("That frame template no longer exists.");
            return;
        }

        double x = request?.X ?? 80;
        double y = request?.Y ?? 80;
        _frames.Add(new FrameDto
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = template.Name,
            X = x,
            Y = y,
            Width = Math.Clamp(template.Width, 120, 20000),
            Height = Math.Clamp(template.Height, 80, 20000),
        });

        ApplyPreset(template.Content, autoRun: false, insert: true, offsetX: x, offsetY: y,
            trustRecorderPaths: true);
        if (_running)
        {
            StartRouting();
        }
        else
        {
            PublishGraph();
        }

        SetStatus($"Inserted template '{template.Name}'.");
    }

    private void DeleteFrameTemplate(string name)
    {
        var template = FrameTemplateLibrary.Find(name);
        if (template == null)
        {
            return;
        }

        FrameTemplateLibrary.Remove(template);
        _catalog.FrameTemplates = BuildFrameTemplateCatalog();
        Post("catalog", _catalog);
        SetStatus($"Removed the template '{template.Name}'.");
    }

    private static List<CatalogItemDto> BuildFrameTemplateCatalog() =>
        FrameTemplateLibrary.Templates
            .Select(template => new CatalogItemDto
            {
                Id = template.Name,
                Kind = "template",
                Name = template.Name,
                Subtitle = $"{template.NodeCount} nodes",
                Details = "Frame template",
            })
            .ToList();
}
