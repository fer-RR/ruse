using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using NAudio.Midi;
using NAudio.Wave;
using Ruse.App.Audio;


namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void RunSettingsSelfTests(SelfTestContext run)
    {
        var appSettings = new AppSettings
        {
            Width = 1280,
            Height = 720,
            Left = 0,
            Top = 0,
            Theme = "light",
            UiScale = 1.25,
            MotionMode = "reduced",
            UseGpu = true,
            IsolateVst3 = false,
            TranslationProvider = "opus",
            ConnectorAnimation = false,
            CanvasShadows = false,
            CableGlow = false,
            MinimizeToTray = true,
            TrayPromptShown = true,
            ShowWelcomeScreen = false,
            MidiEnabled = true,
            MidiInputDevice = "Test MIDI",
            MidiTransportInputDevice = "Test MCU",
            ClipGuard = false,
            LowLatencyWasapi = false,
            RawWasapiOutput = true,
            ExclusiveOutput = true,
            OutputDither = true,
            GraphSampleRate = "96000",
            AudioAutoMode = false,
            DirectMasterOutput = true,
            AudioBlockSizeMs = 7.5,
            OutputBufferMode = "manual",
            OutputBufferManualMs = 15,
            CaptureBufferMode = "manual",
            CaptureBufferMs = 30,
            ExclusiveSafetyMarginMs = 4,
            CrossfadeMs = 8,
            EngineCushionMode = "manual",
            EngineCushionManualMs = 20,
            ElasticRing = true,
            StemModel = "htdemucs_6s",
            StemSampleRate = 44100,
            StemOutputFormat = "flac",
            StemKaraoke = true,
            StemOutputDirectory = @"C:\Temp\Ruse Stems",
        };
        var appSettingsJson = JsonSerializer.Serialize(appSettings);
        var appSettingsBack = JsonSerializer.Deserialize<AppSettings>(appSettingsJson) ?? new AppSettings();
        run.Check("support reports",
            BuildDiagnosticsReport().Contains("Ruse ", StringComparison.Ordinal) &&
            BuildSettingsReport().Contains("\"appVersion\"", StringComparison.Ordinal) &&
            BuildRoutesReport().Contains("Nodes:", StringComparison.Ordinal) &&
            BuildRoutesReport().Contains("Links:", StringComparison.Ordinal));
        run.Check("support privacy redaction",
            !SanitizeSupportText(
                @"C:\Users\alice\secret.wav 192.168.1.5 alice@example.com " +
                "00000000-0000-0000-0000-000000000000")
                .Contains("alice", StringComparison.OrdinalIgnoreCase) &&
            !SanitizeSupportText(@"C:\Users\alice\secret.wav").Contains("secret.wav", StringComparison.OrdinalIgnoreCase) &&
            !SanitizeSupportText("192.168.1.5").Contains("192.168", StringComparison.Ordinal) &&
            !SanitizeLogText("song.wav").Contains("song.wav", StringComparison.OrdinalIgnoreCase) &&
            SanitizeSupportText("Network local LAN IP: 192.168.1.5", "192.168.1.5")
                .Contains("192.168.1.5", StringComparison.Ordinal));
        string networkProbeId = "support-network-probe-" + Guid.NewGuid().ToString("N");
        var networkProbe = new SourceNode("Network link", SourceKind.Network);
        networkProbe.SetNetworkPort(NetworkPcm.DefaultPort);
        _nodes[networkProbeId] = new NodeEntry
        {
            Id = networkProbeId,
            Kind = "network",
            Flavor = "network",
            Title = "Network link",
            Subtitle = "Voice + text",
            Accent = "#4FD1C5",
            Source = networkProbe,
        };
        try
        {
            string networkReport = BuildNetworkReport();
            run.Check("support network LAN IP",
                networkReport.Contains("Local LAN IP:", StringComparison.Ordinal) &&
                networkReport.Contains(NetworkPcm.GetLocalAddress(), StringComparison.Ordinal) &&
                BuildDiagnosticsReport().Contains("Network local LAN IP:", StringComparison.Ordinal));
        }
        finally
        {
            _nodes.Remove(networkProbeId);
            networkProbe.Dispose();
        }

        run.Check("local address selection",
            NetworkPcm.SelectLocalAddress(new[]
            {
                new NetworkPcm.LocalAddressCandidate(
                    "172.22.112.1", "vEthernet (Default Switch)", true, false, true, false),
                new NetworkPcm.LocalAddressCandidate(
                    "192.168.0.153", "Ethernet", false, true, true, true),
            }) == "192.168.0.153" &&
            NetworkPcm.SelectLocalAddress(new[]
            {
                new NetworkPcm.LocalAddressCandidate(
                    "10.0.0.5", "Ethernet", false, false, true, false),
                new NetworkPcm.LocalAddressCandidate(
                    "10.8.0.2", "VPN", true, true, true, true),
            }) == "10.0.0.5" &&
            NetworkPcm.SelectLocalAddress(new[]
            {
                new NetworkPcm.LocalAddressCandidate(
                    "172.22.112.1", "vEthernet", true, false, true, false),
            }) == "172.22.112.1" &&
            NetworkPcm.SelectLocalAddress(Array.Empty<NetworkPcm.LocalAddressCandidate>()) == "127.0.0.1");
    
        string secretId = "support-text-probe-" + Guid.NewGuid().ToString("N");
        const string secretText = "private transcript and note text";
        _nodes[secretId] = new NodeEntry
        {
            Id = secretId,
            Kind = "text",
            Flavor = "note",
            Title = "Text note",
            Subtitle = "Notes and scripts",
            Accent = "#8FB7FF",
            TextContent = secretText,
            TextCommittedContent = secretText,
            TtsText = secretText,
        };
        try
        {
            run.Check("support content exclusion",
                !RedactSensitiveContent("log " + secretText).Contains(secretText, StringComparison.Ordinal));
        }
        finally
        {
            _nodes.Remove(secretId);
        }
    
        string supportTestDir = Path.Combine(Path.GetTempPath(), "ruse-support-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            string? supportBundle = ExportSupportBundle(
                supportTestDir,
                announce: false,
                description: "test description");
            bool supportBundleOk = false;
            if (supportBundle != null)
            {
                using var archive = ZipFile.OpenRead(supportBundle);
                var names = archive.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);
                supportBundleOk = names.Contains("README.txt") &&
                    names.Contains("description.txt") &&
                    names.Contains("diagnostics.txt") &&
                    names.Contains("settings.json") &&
                    names.Contains("devices.txt") &&
                    names.Contains("routes.txt") &&
                    names.Contains("log-tail.txt");
            }
    
            run.Check("support bundle", supportBundleOk);
    
            string minimalDir = supportTestDir + "-minimal";
            string? minimalBundle = ExportSupportBundle(
                minimalDir,
                announce: false,
                includeDiagnostics: false,
                description: "test description");
            bool minimalBundleOk = false;
            if (minimalBundle != null)
            {
                using var archive = ZipFile.OpenRead(minimalBundle);
                var names = archive.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);
                minimalBundleOk = names.Contains("README.txt") &&
                    names.Contains("version.txt") &&
                    names.Contains("description.txt") &&
                    !names.Contains("log-tail.txt") &&
                    !names.Contains("devices.txt") &&
                    !names.Contains("routes.txt");
            }
    
            run.Check("support bundle without diagnostics", minimalBundleOk);
        }
        finally
        {
            try
            {
                Directory.Delete(supportTestDir, recursive: true);
                Directory.Delete(supportTestDir + "-minimal", recursive: true);
            }
            catch
            {
            }
        }
    
        run.Check("settings persistence",
            appSettingsBack.Theme == "light" &&
            Math.Abs(appSettingsBack.UiScale - 1.25) < 0.001 &&
            appSettingsBack.MotionMode == "reduced" &&
            appSettingsBack.UseGpu &&
            !appSettingsBack.IsolateVst3 &&
            appSettingsBack.TranslationProvider == "opus" &&
            !appSettingsBack.ConnectorAnimation &&
            !appSettingsBack.CanvasShadows &&
            !appSettingsBack.CableGlow &&
            appSettingsBack.MinimizeToTray &&
            appSettingsBack.TrayPromptShown &&
            !appSettingsBack.ShowWelcomeScreen &&
            appSettingsBack.MidiEnabled &&
            appSettingsBack.MidiInputDevice == "Test MIDI" &&
            appSettingsBack.MidiTransportInputDevice == "Test MCU" &&
            !appSettingsBack.ClipGuard &&
            !appSettingsBack.LowLatencyWasapi &&
            appSettingsBack.RawWasapiOutput &&
            appSettingsBack.ExclusiveOutput &&
            appSettingsBack.OutputDither &&
            appSettingsBack.GraphSampleRate == "96000" &&
            !appSettingsBack.AudioAutoMode &&
            appSettingsBack.DirectMasterOutput &&
            Math.Abs(appSettingsBack.AudioBlockSizeMs - 7.5) < 0.001 &&
            appSettingsBack.OutputBufferMode == "manual" &&
            appSettingsBack.OutputBufferManualMs == 15 &&
            appSettingsBack.CaptureBufferMode == "manual" &&
            appSettingsBack.CaptureBufferMs == 30 &&
            appSettingsBack.ExclusiveSafetyMarginMs == 4 &&
            appSettingsBack.CrossfadeMs == 8 &&
            appSettingsBack.EngineCushionMode == "manual" &&
            appSettingsBack.EngineCushionManualMs == 20 &&
            appSettingsBack.ElasticRing &&
            appSettingsBack.StemModel == "htdemucs_6s" &&
            appSettingsBack.StemSampleRate == 44100 &&
            appSettingsBack.StemOutputFormat == "flac" &&
            appSettingsBack.StemKaraoke &&
            appSettingsBack.StemOutputDirectory == @"C:\Temp\Ruse Stems");
    
        var settingsDto = new SettingsDto
        {
            Theme = "light",
            UiScale = 1.25,
            MotionMode = "full",
            UseGpu = true,
            IsolateVst3 = false,
            TranslationProvider = "opus",
            ConnectorAnimation = false,
            CanvasShadows = false,
            CableGlow = false,
            MinimizeToTray = true,
            ShowWelcomeScreen = false,
            GpuAvailable = true,
            GpuDeviceName = "Test GPU",
            MidiEnabled = true,
            MidiInputDevice = "Test MIDI",
            MidiTransportInputDevice = "Test MCU",
            ClipGuard = false,
            LowLatencyWasapi = false,
            RawWasapiOutput = true,
            ExclusiveOutput = true,
            OutputDither = true,
            GraphSampleRate = "96000",
            AudioAutoMode = false,
            DirectMasterOutput = true,
            AudioBlockSizeMs = 7.5,
            OutputBufferMode = "manual",
            OutputBufferManualMs = 15,
            CaptureBufferMode = "manual",
            CaptureBufferMs = 30,
            ExclusiveSafetyMarginMs = 4,
            CrossfadeMs = 8,
            EngineCushionMode = "manual",
            EngineCushionManualMs = 20,
            ElasticRing = true,
            StemModel = "htdemucs_6s",
            StemSampleRate = 44100,
            StemOutputFormat = "flac",
            StemKaraoke = true,
            StemOutputDirectory = @"C:\Temp\Ruse Stems",
        };
        var settingsJson = JsonSerializer.Serialize(settingsDto, _json);
        var settingsBack = JsonSerializer.Deserialize<SettingsDto>(settingsJson, _json) ?? new SettingsDto();
        run.Check("settings bridge contract",
            settingsBack.Theme == "light" &&
            Math.Abs(settingsBack.UiScale - 1.25) < 0.001 &&
            settingsBack.MotionMode == "full" &&
            settingsBack.UseGpu &&
            !settingsBack.IsolateVst3 &&
            settingsBack.TranslationProvider == "opus" &&
            !settingsBack.ConnectorAnimation &&
            !settingsBack.CanvasShadows &&
            !settingsBack.CableGlow &&
            settingsBack.MinimizeToTray &&
            !settingsBack.ShowWelcomeScreen &&
            settingsBack.GpuAvailable &&
            settingsBack.GpuDeviceName == "Test GPU" &&
            settingsBack.MidiEnabled &&
            settingsBack.MidiInputDevice == "Test MIDI" &&
            settingsBack.MidiTransportInputDevice == "Test MCU" &&
            !settingsBack.ClipGuard &&
            !settingsBack.LowLatencyWasapi &&
            settingsBack.RawWasapiOutput &&
            settingsBack.ExclusiveOutput &&
            settingsBack.OutputDither &&
            settingsBack.GraphSampleRate == "96000" &&
            !settingsBack.AudioAutoMode &&
            settingsBack.DirectMasterOutput &&
            Math.Abs(settingsBack.AudioBlockSizeMs - 7.5) < 0.001 &&
            settingsBack.OutputBufferMode == "manual" &&
            settingsBack.OutputBufferManualMs == 15 &&
            settingsBack.CaptureBufferMode == "manual" &&
            settingsBack.CaptureBufferMs == 30 &&
            settingsBack.ExclusiveSafetyMarginMs == 4 &&
            settingsBack.CrossfadeMs == 8 &&
            settingsBack.EngineCushionMode == "manual" &&
            settingsBack.EngineCushionManualMs == 20 &&
            settingsBack.ElasticRing &&
            settingsBack.StemModel == "htdemucs_6s" &&
            settingsBack.StemSampleRate == 44100 &&
            settingsBack.StemOutputFormat == "flac" &&
            settingsBack.StemKaraoke &&
            settingsBack.StemOutputDirectory == @"C:\Temp\Ruse Stems");
    
        run.Check("storage folder migration", TestStorageFolderMigration());
    
        run.Check("ui scale clamps",
            Math.Abs(ClampUiScale(5) - 1.5) < 0.001 &&
            Math.Abs(ClampUiScale(0.1) - 0.75) < 0.001 &&
            Math.Abs(ClampUiScale(double.NaN) - 1.0) < 0.001);
    
        if (_webView != null)
        {
            double previousScale = _settings.UiScale;
            _settings.UiScale = 1.25;
            ApplyUiScale();
            double appliedZoom = _webView.ZoomFactor;
            bool applied = Math.Abs(appliedZoom - 1.25) < 0.01;
            _settings.UiScale = 5;
            ApplyUiScale();
            double clampedZoom = _webView.ZoomFactor;
            bool clamped = Math.Abs(clampedZoom - 1.5) < 0.01;
            _settings.UiScale = previousScale;
            ApplyUiScale();
            run.Check("ui scale applies", applied && clamped);
        }
    }
}