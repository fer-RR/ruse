using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void SetVst3Editor(string id, bool open)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault() is not { } vst)
        {
            return;
        }

        try
        {
            if (open)
            {
                if (!vst.OpenEditor(entry.Title))
                {
                    SetStatus("This VST3 has no editor window.", isError: true);
                }
                else
                {
                    string pluginName = vst.PluginName;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(150).ConfigureAwait(false);
                        try
                        {
                            _ = _window.Dispatcher.BeginInvoke(
                                DispatcherPriority.ApplicationIdle,
                                new Action(() =>
                                {
                                    if (!_disposed && vst.IsEditorOpen)
                                    {
                                        VstEditorWindowActivator.Activate(pluginName);
                                    }
                                }));
                        }
                        catch
                        {
                        }
                    });
                }
            }
            else
            {
                vst.CloseEditor();
            }
        }
        catch (Exception ex)
        {
            ShowError("Could not open the VST3 editor: " + ex.Message, ex);
        }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async Task RunVst3PresetActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ShowError("VST3 preset action failed: " + ex.Message, ex);
        }
    }

    private async Task SaveVst3PresetAsync(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault() is not { } vst ||
            !vst.IsReady)
        {
            return;
        }

        string safeName = new string(
            (string.IsNullOrWhiteSpace(vst.PluginName) ? "vst3-preset" : vst.PluginName)
                .Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)
                .ToArray()).Trim();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save VST3 preset",
            Filter = "Ruse VST3 preset (*.rusevstpreset)|*.rusevstpreset|JSON (*.json)|*.json|All files (*.*)|*.*",
            FileName = (string.IsNullOrWhiteSpace(safeName) ? "vst3-preset" : safeName) + ".rusevstpreset",
            DefaultExt = "rusevstpreset",
            AddExtension = true,
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        string? state = await Task.Run(vst.CaptureStateBase64);
        if (string.IsNullOrWhiteSpace(state))
        {
            SetStatus("Could not capture the VST3 preset state.", isError: true);
            return;
        }

        var preset = new Vst3PresetFile
        {
            PluginName = vst.PluginName,
            Identifier = vst.Identifier,
            State = state,
        };
        string json = JsonSerializer.Serialize(preset, new JsonSerializerOptions { WriteIndented = true });
        (bool saved, string error) = await Task.Run(() =>
        {
            bool ok = AtomicFile.TryWriteAllText(dialog.FileName, json, out string writeError);
            return (ok, writeError);
        });
        if (!saved)
        {
            SetStatus("Could not save the VST3 preset: " + error, isError: true);
            return;
        }

        SetStatus($"VST3 preset saved: {Path.GetFileName(dialog.FileName)}");
    }

    private async Task LoadVst3PresetAsync(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault() is not { } vst ||
            !vst.IsReady)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load VST3 preset",
            Filter = "Ruse VST3 preset (*.rusevstpreset)|*.rusevstpreset|JSON (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        Vst3PresetFile? preset;
        try
        {
            preset = await Task.Run(() =>
                JsonSerializer.Deserialize<Vst3PresetFile>(File.ReadAllText(dialog.FileName)));
        }
        catch (Exception ex)
        {
            ShowError("Could not read the VST3 preset: " + ex.Message, ex);
            return;
        }

        if (preset == null || string.IsNullOrWhiteSpace(preset.State))
        {
            SetStatus("That file does not contain a VST3 preset.", isError: true);
            return;
        }

        if (!string.Equals(preset.Identifier, vst.Identifier, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("That preset belongs to a different VST3 plugin.", isError: true);
            return;
        }

        bool applied = await Task.Run(() => vst.ApplyStateBase64(preset.State));
        if (!applied)
        {
            SetStatus("The VST3 plugin did not accept the preset state.", isError: true);
            return;
        }

        SetStatus($"VST3 preset loaded: {Path.GetFileName(dialog.FileName)}");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private sealed class Vst3PresetFile
    {
        public int Version { get; set; } = 1;
        public string PluginName { get; set; } = "";
        public string Identifier { get; set; } = "";
        public string State { get; set; } = "";
    }

    private NodeEntry AddVst3Plugin(string identifier, double x, double y)
    {
        var descriptor = FindVst3Descriptor(identifier);
        var catalogItem = _catalog.Vst3Plugins.FirstOrDefault(item =>
            string.Equals(item.Id, identifier, StringComparison.OrdinalIgnoreCase));
        bool instrument = descriptor?.IsInstrument == true || catalogItem?.IsVst3Instrument == true;
        string name = string.IsNullOrWhiteSpace(descriptor?.Name) ? "VST3 plugin" : descriptor!.Name;
        var processor = Vst3ProcessorFactory.Create(
            identifier,
            start: false,
            allowInstrument: true);
        var modifier = new ModifierNode(name);
        modifier.Add(processor);
        var entry = RegisterModifier(
            modifier,
            x,
            y,
            flavor: "vst3",
            subtitle: instrument ? "VST3 instrument" : "VST3 effect");
        entry.Title = name;
        entry.Vst3MidiEnabled = instrument;
        SetStatus($"Added VST3 {(instrument ? "instrument" : "effect")}: {name}.");
        return entry;
    }

    private void OnVst3Changed(string id)
    {
        if (_disposed || !_nodes.TryGetValue(id, out var entry) || entry.Modifier == null)
        {
            return;
        }

        var vst = entry.Modifier.Processors.OfType<IVst3Processor>().FirstOrDefault();
        if (vst == null)
        {
            return;
        }

        if (entry.Title == "VST3 plugin" && !string.IsNullOrWhiteSpace(vst.PluginName))
        {
            entry.Title = vst.PluginName;
        }

        if (entry.Flavor == "vst3")
        {
            string kind = vst.IsInstrument ? "VST3 instrument" : "VST3 effect";
            entry.Subtitle = string.IsNullOrWhiteSpace(vst.Vendor)
                ? kind
                : $"{vst.Vendor} · {kind}";
        }

        if (vst.IsReady && vst.IsInstrument)
        {
            MarkVst3Instrument(vst.Identifier);
            if (!entry.Vst3MidiConfigured && !entry.Vst3MidiEnabled)
            {
                entry.Vst3MidiEnabled = true;
                RefreshVst3MidiTargets();
            }
        }

        if (!string.IsNullOrWhiteSpace(vst.Error))
        {
            SetStatus($"{entry.Title}: {vst.Error}", isError: true);
        }

        // The plugin may have loaded after the chain was built; its latency is
        // only known now. Polling fires while it loads, so rebuild only when the
        // reported latency actually changes instead of on every status tick.
        int latency = vst.LatencySamples;
        bool latencyChanged = latency != entry.Vst3Latency;
        entry.Vst3Latency = latency;
        entry.Vst3Ready = vst.IsReady;
        if (latencyChanged)
        {
            foreach (var output in _graph.Outputs)
            {
                _graph.RebuildRouteProcessors(output);
            }
        }

        PublishGraph();
        PublishTelemetry(force: true);
    }
}
