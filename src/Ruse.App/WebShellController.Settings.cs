using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void ApplySettings(SettingsDto settings)
    {
        string oldModel = _settings.TranscriberModel;
        string oldResolvedModel = TranscriptionModels.Resolve(oldModel);
        string oldTranslatorModel = _settings.TranslatorModel;
        string oldTranslatorTarget = _settings.TranslatorTarget;
        string oldTranslationProvider = _settings.TranslationProvider;
        string oldTtsModel = _settings.TtsModel;
        string oldStemModel = _settings.StemModel;
        bool oldStemKaraoke = _settings.StemKaraoke;
        _settings.AutoLoadSession = settings.AutoLoadSession;
        _settings.FollowPlayingApps = settings.FollowPlayingApps;
        _settings.RestoreAppRoutes = settings.RestoreAppRoutes;
        _settings.TimelineBounceOutputId = settings.TimelineBounceOutputId ?? "";
        _settings.TimelineBounceTailSeconds = Math.Clamp(settings.TimelineBounceTailSeconds, 0, 30);
        _settings.FollowOutputId = settings.FollowOutputId ?? "";
        _settings.UiLanguage = settings.UiLanguage is "pt-BR" or "es" or "fr" or "de" or "it" or "ja" or "ko" or "zh-CN"
            ? settings.UiLanguage
            : "en";
        _settings.Theme = settings.Theme switch
        {
            "ocean" => "blueprint",
            "ember" => "studio74",
            "midnightstudy" or "midnight" or "deepdive" or "glass" => "dark",
            "light" or "blueprint" or "studio74" or "vesper" => settings.Theme,
            "receiver" => "dark",
            _ => "dark",
        };
        _settings.UiScale = ClampUiScale(settings.UiScale);
        string motionMode = (settings.MotionMode ?? "system").ToLowerInvariant();
        _settings.MotionMode = motionMode is "reduced" or "full" ? motionMode : "system";
        ApplyWindowTheme();
        ApplyUiScale();
        _settings.StartRoutingOnLaunch = settings.StartRoutingOnLaunch;
        _settings.FileAutoplay = settings.FileAutoplay;
        _graph.FileAutoplay = _settings.FileAutoplay;
        _settings.HighlightMutedNodes = settings.HighlightMutedNodes;
        _settings.SignalGlow = settings.SignalGlow;
        _settings.SnapToGrid = settings.SnapToGrid;
        _settings.HighlightCableOnHover = settings.HighlightCableOnHover;
        _settings.CableAnimation = settings.CableAnimation;
        _settings.CablePhysics = settings.CablePhysics;
        _settings.CanvasShadows = settings.CanvasShadows;
        _settings.CableGlow = settings.CableGlow;
        _settings.ConnectorAnimation = settings.ConnectorAnimation;
        _settings.MinimapMode = Math.Clamp(settings.MinimapMode, 0, 2);
        _settings.ShowWelcomeScreen = settings.ShowWelcomeScreen;
        bool trayChanged = _settings.MinimizeToTray != settings.MinimizeToTray ||
            _settings.StartMinimized != settings.StartMinimized ||
            _settings.MinimizeToTrayOnMinimize != settings.MinimizeToTrayOnMinimize;
        _settings.MinimizeToTray = settings.MinimizeToTray;
        _settings.StartMinimized = settings.StartMinimized;
        _settings.MinimizeToTrayOnMinimize = settings.MinimizeToTrayOnMinimize;
        if (trayChanged)
        {
            _settings.TrayPromptShown = true;
        }

        _settings.ShowDiagnostics = settings.ShowDiagnostics;
        bool controlApiChanged =
            _settings.ControlApiEnabled != settings.ControlApiEnabled ||
            _settings.ControlApiPort != Math.Clamp(settings.ControlApiPort, 0, 65535);
        _settings.ControlApiEnabled = settings.ControlApiEnabled;
        _settings.ControlApiPort = Math.Clamp(settings.ControlApiPort, 0, 65535);
        bool updateSettingsChanged =
            _settings.UpdateAutoCheck != settings.UpdateAutoCheck ||
            _settings.UpdateCheckIntervalDays != settings.UpdateCheckIntervalDays;
        _settings.UpdateAutoCheck = settings.UpdateAutoCheck;
        _settings.UpdateCheckIntervalDays = settings.UpdateCheckIntervalDays is 1 or 7 or 30
            ? settings.UpdateCheckIntervalDays
            : 1;
        bool audioEngineChanged =
            _settings.AudioAutoMode != settings.AudioAutoMode ||
            _settings.LowLatencyMode != settings.LowLatencyMode ||
            _settings.DirectMasterOutput != settings.DirectMasterOutput ||
            Math.Abs(_settings.AudioBlockSizeMs - settings.AudioBlockSizeMs) > 0.001 ||
            !string.Equals(_settings.OutputBufferMode, settings.OutputBufferMode, StringComparison.OrdinalIgnoreCase) ||
            _settings.OutputBufferManualMs != settings.OutputBufferManualMs ||
            !string.Equals(_settings.CaptureBufferMode, settings.CaptureBufferMode, StringComparison.OrdinalIgnoreCase) ||
            _settings.CaptureBufferMs != settings.CaptureBufferMs ||
            _settings.ExclusiveSafetyMarginMs != settings.ExclusiveSafetyMarginMs ||
            _settings.CrossfadeMs != settings.CrossfadeMs ||
            !string.Equals(_settings.EngineCushionMode, settings.EngineCushionMode, StringComparison.OrdinalIgnoreCase) ||
            _settings.EngineCushionManualMs != settings.EngineCushionManualMs ||
            _settings.ElasticRing != settings.ElasticRing;
        _settings.AudioAutoMode = settings.AudioAutoMode;
        _settings.LowLatencyMode = settings.LowLatencyMode;
        _settings.DirectMasterOutput = settings.DirectMasterOutput;
        _settings.AudioBlockSizeMs = Math.Clamp(settings.AudioBlockSizeMs, 2.5, 10.0);
        _settings.OutputBufferMode = settings.OutputBufferMode ?? "balanced";
        _settings.OutputBufferManualMs = Math.Clamp(settings.OutputBufferManualMs, 2, 40);
        _settings.CaptureBufferMode = string.Equals(
            settings.CaptureBufferMode, "manual", StringComparison.OrdinalIgnoreCase)
            ? "manual" : "auto";
        _settings.CaptureBufferMs = Math.Clamp(settings.CaptureBufferMs, 5, 60);
        _settings.ExclusiveSafetyMarginMs = Math.Clamp(settings.ExclusiveSafetyMarginMs, 0, 10);
        _settings.CrossfadeMs = Math.Clamp(settings.CrossfadeMs, 2, 20);
        string graphSampleRate = settings.GraphSampleRate is "44100" or "48000" or "96000"
            ? settings.GraphSampleRate
            : "auto";
        bool graphRateChanged = !string.Equals(
            _settings.GraphSampleRate, graphSampleRate, StringComparison.Ordinal);
        _settings.GraphSampleRate = graphSampleRate;
        _settings.EngineCushionMode = settings.EngineCushionMode ?? "auto";
        _settings.EngineCushionManualMs = Math.Clamp(settings.EngineCushionManualMs, 2, 50);
        _settings.ElasticRing = settings.ElasticRing;
        _settings.ClipGuard = settings.ClipGuard;
        OutputNode.ClipGuardEnabled = _settings.ClipGuard;
        _settings.LowLatencyWasapi = settings.LowLatencyWasapi;
        OutputNode.LowLatencyWasapi = _settings.LowLatencyWasapi;
        _settings.RawWasapiOutput = settings.RawWasapiOutput;
        OutputNode.RawMode = _settings.RawWasapiOutput;
        _settings.ExclusiveOutput = settings.ExclusiveOutput;
        OutputNode.ExclusiveMode = _settings.ExclusiveOutput;
        _settings.OutputDither = settings.OutputDither;
        OutputNode.DitherEnabled = _settings.OutputDither;
        bool nativePreferenceChanged = _settings.PreferNativePassthrough != settings.PreferNativePassthrough;
        _settings.PreferNativePassthrough = settings.PreferNativePassthrough;
        if (nativePreferenceChanged)
        {
            ApplyNativePassthroughPreference();
        }
        bool gpuChanged = _settings.UseGpu != settings.UseGpu;
        _settings.UseGpu = settings.UseGpu;
        ModelRuntime.UseGpu = _settings.UseGpu;
        _settings.IsolateVst3 = settings.IsolateVst3;
        Vst3ProcessorFactory.UseIsolation = _settings.IsolateVst3;
        bool midiEnabledChanged = _settings.MidiEnabled != settings.MidiEnabled;
        bool midiChanged =
            midiEnabledChanged ||
            !string.Equals(
                _settings.MidiInputDevice,
                settings.MidiInputDevice ?? "",
                StringComparison.OrdinalIgnoreCase);
        bool midiTransportChanged =
            midiChanged ||
            !string.Equals(
                _settings.MidiTransportInputDevice,
                settings.MidiTransportInputDevice ?? "",
                StringComparison.OrdinalIgnoreCase);
        bool midiOutputChanged =
            midiEnabledChanged ||
            !string.Equals(
                _settings.MidiOutputDevice,
                settings.MidiOutputDevice ?? "",
                StringComparison.OrdinalIgnoreCase);
        _settings.MidiEnabled = settings.MidiEnabled;
        _settings.MidiInputDevice = settings.MidiInputDevice ?? "";
        _settings.MidiTransportInputDevice = settings.MidiTransportInputDevice ?? "";
        _settings.MidiOutputDevice = settings.MidiOutputDevice ?? "";
        if (gpuChanged)
        {
            ModelRuntime.ClearGpuFallback();
        }
        _settings.TranscriberModel = TranscriptionModels.Find(settings.TranscriberModel)?.Id ?? TranscriptionModels.DefaultId;
        _settings.TranslatorModel = TranslationModels.Find(settings.TranslatorModel)?.Id ?? TranslationModels.DefaultId;
        _settings.TranslatorTarget = TranslationLanguages.Normalize(settings.TranslatorTarget);
        _settings.TranslationGlossary = settings.TranslationGlossary ?? "";
        _settings.TranslationMemoryEnabled = settings.TranslationMemoryEnabled;
        TranslationSettings.Update(_settings.TranslationGlossary, _settings.TranslationMemoryEnabled);
        _settings.TranslationProvider = string.Equals(settings.TranslationProvider, "opus", StringComparison.OrdinalIgnoreCase)
            ? "opus" : "qwen";
        _settings.TtsModel = TtsModels.Find(settings.TtsModel)?.Id ?? TtsModels.DefaultId;
        _settings.TtsSpeed = Math.Clamp(settings.TtsSpeed <= 0 ? 1f : settings.TtsSpeed, 0.5f, 2f);
        _settings.StemModel = StemSeparationService.FindModel(settings.StemModel).Id;
        _settings.StemSampleRate = StemSeparationService.NormalizeSampleRate(settings.StemSampleRate);
        _settings.StemOutputFormat = StemSeparationService.FormatId(
            StemSeparationService.ParseFormat(settings.StemOutputFormat));
        _settings.StemKaraoke = settings.StemKaraoke;
        _settings.StemOutputDirectory = NormalizeStemOutputDirectory(settings.StemOutputDirectory);
        _settings.StreamingAsrEnabled = settings.StreamingAsrEnabled;
        StreamingAsrOptions.Enabled = _settings.StreamingAsrEnabled;
        _settings.SpeechLatencyMode = string.Equals(settings.SpeechLatencyMode, "dubbing", StringComparison.OrdinalIgnoreCase)
            ? "dubbing" : "balanced";
        SpeechLatencySettings.Dubbing = _settings.SpeechLatencyMode == "dubbing";
        StartupRegistration.SetEnabled(settings.StartWithWindows);
        _settings.Save();
        if (graphRateChanged)
        {
            SetStatus("Applying graph sample rate...");
            _window.Dispatcher.BeginInvoke(
                new Action(() => _ = ReloadGraphForSampleRateAsync()));
        }
        ConfigureAudioEngine();
        if (midiChanged)
        {
            _ = ConfigureMidiAsync();
        }
        if (midiTransportChanged)
        {
            _ = ConfigureMidiTransportAsync();
        }
        if (midiOutputChanged)
        {
            _ = ConfigureMidiOutputAsync();
        }

        // App-follow should notice a newly playing app as it starts, not up to
        // four seconds later when the first sound is already gone.
        _appsIdleScans = 0;
        _appsTimer.Interval = TimeSpan.FromMilliseconds(_settings.FollowPlayingApps ? 750 : 4000);
        if (_settings.FollowPlayingApps)
        {
            RefreshApps();
        }

        if (gpuChanged)
        {
            if (_settings.UseGpu)
            {
                _ = Task.Run(ModelRuntime.ConfigureNativeLibraries);
            }

            SpeechModelCache.DropAll();
            TranslationModelCache.DropAll();
            TranslationModelProbe.Clear();
            RestartSpeechSessions();
        }

        string newModel = TranscriptionModels.Resolve(_settings.TranscriberModel);
        if (!string.Equals(oldResolvedModel, newModel, StringComparison.OrdinalIgnoreCase))
        {
            // A node that was following the previous default should follow the
            // new default too. Compare against the resolved model, not the raw
            // setting, so a node that fell back to another installed model is
            // not left behind when the user picks a new default.
            foreach (var entry in _nodes.Values.Where(entry =>
                         (entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true ||
                          entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true) &&
                         (string.IsNullOrEmpty(entry.TranscriberModel) ||
                          string.Equals(entry.TranscriberModel, oldResolvedModel, StringComparison.OrdinalIgnoreCase))))
            {
                ApplyTranscriberModel(entry, newModel);
            }
        }

        string newTranslatorModel = TranslationModels.Resolve(_settings.TranslatorModel);
        string newTranslatorTarget = TranslationLanguages.Normalize(_settings.TranslatorTarget);
        bool providerChanged = !string.Equals(
            oldTranslationProvider, _settings.TranslationProvider, StringComparison.OrdinalIgnoreCase);
        foreach (var entry in _nodes.Values.Where(entry =>
                     entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true))
        {
            bool modelChanged = !string.Equals(entry.TranslatorModel, newTranslatorModel, StringComparison.OrdinalIgnoreCase) &&
                                (string.IsNullOrEmpty(entry.TranslatorModel) ||
                                 string.Equals(entry.TranslatorModel, oldTranslatorModel, StringComparison.OrdinalIgnoreCase));
            bool targetChanged = !string.Equals(entry.TranslatorTarget, newTranslatorTarget, StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(entry.TranslatorTarget, oldTranslatorTarget, StringComparison.OrdinalIgnoreCase);
            if (modelChanged || targetChanged || providerChanged)
            {
                ApplyTranslatorSettings(entry,
                    modelChanged ? newTranslatorModel : entry.TranslatorModel,
                    targetChanged ? newTranslatorTarget : entry.TranslatorTarget);
            }
        }

        string newTtsModel = TtsModels.Find(_settings.TtsModel)?.Id ?? TtsModels.DefaultId;
        if (!string.Equals(oldTtsModel, newTtsModel, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var entry in _nodes.Values.Where(entry => entry.Source?.Kind == SourceKind.Tts &&
                         (string.IsNullOrEmpty(entry.TtsModel) || string.Equals(entry.TtsModel, oldTtsModel, StringComparison.OrdinalIgnoreCase))))
            {
                entry.TtsModel = newTtsModel;
            }
        }

        if (trayChanged)
        {
            _window.SyncTrayIcon();
        }

        bool graphSettingsChanged =
            !string.Equals(oldResolvedModel, newModel, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldTranslatorModel, newTranslatorModel, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldTranslatorTarget, newTranslatorTarget, StringComparison.OrdinalIgnoreCase) ||
            providerChanged ||
            !string.Equals(oldTtsModel, newTtsModel, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldStemModel, _settings.StemModel, StringComparison.OrdinalIgnoreCase) ||
            oldStemKaraoke != _settings.StemKaraoke;

        PublishSettings();
        if (graphSettingsChanged)
        {
            PublishGraph();
        }
        if (controlApiChanged)
        {
            _ = RestartControlServerAsync();
        }

        if (updateSettingsChanged)
        {
            _ = _updates.MaybeAutoCheckAsync();
        }

        if (audioEngineChanged && _running)
        {
            StopRouting();
            StartRouting();
        }
        else
        {
            SetStatus("Settings saved.");
        }
    }

}
