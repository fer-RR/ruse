using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Ruse.App.Audio;
using Whisper.net;

namespace Ruse.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    static App() => LocalizationResolver.Install();

    /// <summary>True when launched with --demo; the Web UI builds a sample graph.</summary>
    public static bool DemoMode { get; private set; }

    /// <summary>True when launched with --live-demo; builds a graph carrying
    /// real audio instead of restoring the saved session.</summary>
    public static bool LiveDemoMode { get; private set; }

    /// <summary>True when launched with --control-test; uses a temp profile.</summary>
    public static bool ControlTestMode { get; private set; }

    /// <summary>The process whose audio --live-demo captures.</summary>
    public static uint LiveDemoProcessId { get; private set; }

    private const string InstanceMutexName = "Ruse.App.SingleInstance";
    private const string ActivateEventName = "Ruse.App.SingleInstance.Activate";

    private static readonly HashSet<string> HeadlessModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "--model-probe", "--translation-probe", "--translation-text-test",
        "--opus-download-test", "--opus-test", "--control-test", "--keep-control-test",
        "--make-song", "--chain-test", "--low-latency-test", "--converter-test",
        "--modifier-test", "--preset-test", "--filter-test", "--transparency-test",
        "--effects-test", "--dsp-test", "--tts-batch-test", "--tts-test",
        "--ring-test", "--clip-guard-test", "--sidechain-test", "--align-test",
        "--route-test", "--device-test", "--monitor-test", "--graph-test",
        "--fanout-test", "--sessions", "--delay-test", "--latency-test",
        "--record-test", "--web-test", "--chat-test", "--selftest", "--bench",
        "--asio-test",
        "--vst3-bench-test", "--vst3-hosting-test", "--vst3-editor-test", "--vst3-isolated-test",
        "--vst3-route-test", "--vst3-scan-test", "--vst3-test", "--vst3-instrument-test",
        "--vst3-offline-test",
        "--transcription-test", "--translation-e2e-test", "--cable-test",
        "--capture-match", "--output-match", "--render-match",
    };

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;

    private bool TryClaimInstance()
    {
        _instanceMutex = new Mutex(true, InstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var activate = EventWaitHandle.OpenExisting(ActivateEventName);
                activate.Set();
            }
            catch
            {
                // The first instance may still be starting up.
            }

            _instanceMutex.Dispose();
            _instanceMutex = null;
            return false;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (MainWindow is WebMainWindow window)
                {
                    window.RestoreFromTray();
                }
            })),
            null,
            Timeout.Infinite,
            false);
        return true;
    }

    private void OnDispatcherUnhandledException(
        object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Ruse.App.Diagnostics.AppLog.Error("Unhandled exception on the UI thread.", e.Exception);
        e.Handled = true;

        // Do not leave a half-broken UI running. Headless test modes have no
        // window, so they exit without trying to show a message box.
        if (MainWindow is { IsVisible: true })
        {
            try
            {
                MessageBox.Show(
                    "Ruse hit an unexpected UI error and needs to close. " +
                    "Details were written to the log.",
                    "Ruse",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
            }
        }

        Shutdown(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateRegistration?.Unregister(null);
        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_instanceMutex != null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
            }

            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        base.OnExit(e);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        int hostIndex = Array.FindIndex(e.Args, a => a.Equals("--vst3-host", StringComparison.OrdinalIgnoreCase));
        if (hostIndex >= 0 && hostIndex + 3 < e.Args.Length)
        {
            string state = hostIndex + 4 < e.Args.Length ? e.Args[hostIndex + 4] : "";
            string handshake = hostIndex + 5 < e.Args.Length ? e.Args[hostIndex + 5] : "";
            bool allowInstrument = hostIndex + 6 < e.Args.Length && e.Args[hostIndex + 6] == "1";
            int sampleRate = hostIndex + 7 < e.Args.Length &&
                             int.TryParse(e.Args[hostIndex + 7], out int parsedRate)
                ? parsedRate
                : 48000;
            Ruse.App.Audio.AudioEngineConfig.SetSampleRate(sampleRate);
            Ruse.App.Diagnostics.AppLog.Initialize();
            Vst3HostRunner.Run(
                e.Args[hostIndex + 1],
                e.Args[hostIndex + 2],
                e.Args[hostIndex + 3],
                string.IsNullOrEmpty(state) ? null : state,
                handshake,
                allowInstrument);
            Shutdown();
            return;
        }

        int applyUpdateIndex = Array.FindIndex(
            e.Args, value => value.Equals("--apply-update", StringComparison.OrdinalIgnoreCase));
        if (applyUpdateIndex >= 0)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int updateExitCode = UpdateApplier.Run(e.Args);
            Shutdown(updateExitCode);
            return;
        }

        // Headless probes/tests may run alongside the app. Every interactive
        // launch, including --gpu/demo/live-demo and unknown flags, must claim
        // the single-instance slot so two instances cannot share settings,
        // sessions and devices.
        bool headless = e.Args.Any(HeadlessModes.Contains);
        if (!headless && !TryClaimInstance())
        {
            Shutdown();
            return;
        }

        if (!headless)
        {
            TempStorage.CleanupStale();
        }

        if (e.Args.Contains("--gpu", StringComparer.OrdinalIgnoreCase))
        {
            ModelRuntime.UseGpu = true;
            ModelRuntime.ConfigureNativeLibraries();
        }

        int probeIndex = Array.FindIndex(e.Args, a => a.Equals("--model-probe", StringComparison.OrdinalIgnoreCase));
        if (probeIndex >= 0 && probeIndex + 2 < e.Args.Length)
        {
            RunModelProbe(e.Args[probeIndex + 1], e.Args[probeIndex + 2]);
            return;
        }

        int translationProbeIndex = Array.FindIndex(e.Args, a => a.Equals("--translation-probe", StringComparison.OrdinalIgnoreCase));
        if (translationProbeIndex >= 0 && translationProbeIndex + 2 < e.Args.Length)
        {
            TranslationModelProbe.Run(e.Args[translationProbeIndex + 1], e.Args[translationProbeIndex + 2]);
            return;
        }

        int translationTextIndex = Array.FindIndex(e.Args, a => a.Equals("--translation-text-test", StringComparison.OrdinalIgnoreCase));
        if (translationTextIndex >= 0 && translationTextIndex + 4 < e.Args.Length)
        {
            try
            {
                string translated = TranslationModelProbe.TranslateText(
                    e.Args[translationTextIndex + 1],
                    e.Args[translationTextIndex + 2],
                    e.Args[translationTextIndex + 3]);
                File.WriteAllText(e.Args[translationTextIndex + 4], translated);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[translationTextIndex + 4], "ERROR " + ex);
                Environment.Exit(3);
            }
        }

        int opusDownloadIndex = Array.FindIndex(e.Args, a => a.Equals("--opus-download-test", StringComparison.OrdinalIgnoreCase));
        if (opusDownloadIndex >= 0 && opusDownloadIndex + 2 < e.Args.Length)
        {
            try
            {
                Task.Run(() => OpusTranslationModels.DownloadAsync(
                    e.Args[opusDownloadIndex + 1], null, CancellationToken.None))
                    .GetAwaiter().GetResult();
                File.WriteAllText(e.Args[opusDownloadIndex + 2], "OK");
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[opusDownloadIndex + 2], "ERROR " + ex);
                Environment.Exit(3);
            }
        }

        int opusTestIndex = Array.FindIndex(e.Args, a => a.Equals("--opus-test", StringComparison.OrdinalIgnoreCase));
        if (opusTestIndex >= 0 && opusTestIndex + 4 < e.Args.Length)
        {
            try
            {
                string translated = new OpusMtEngine().Translate(
                    e.Args[opusTestIndex + 3],
                    e.Args[opusTestIndex + 1],
                    e.Args[opusTestIndex + 2],
                    CancellationToken.None);
                File.WriteAllText(e.Args[opusTestIndex + 4], translated);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[opusTestIndex + 4], "ERROR " + ex);
                Environment.Exit(3);
            }
        }

        Ruse.App.Diagnostics.AppLog.Initialize();

        int translationE2EIndex = Array.FindIndex(e.Args, a => a.Equals("--translation-e2e-test", StringComparison.OrdinalIgnoreCase));
        if (translationE2EIndex >= 0 && translationE2EIndex + 5 < e.Args.Length)
        {
            try
            {
                string line = TranslationPipelineTest.Run(
                    e.Args[translationE2EIndex + 1],
                    e.Args[translationE2EIndex + 2],
                    e.Args[translationE2EIndex + 3],
                    e.Args[translationE2EIndex + 4],
                    180,
                    e.Args.Contains("--opus", StringComparer.OrdinalIgnoreCase) ? "opus" : "qwen");
                File.WriteAllText(e.Args[translationE2EIndex + 5], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[translationE2EIndex + 5], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int transcriptionTestIndex = Array.FindIndex(e.Args, a => a.Equals("--transcription-test", StringComparison.OrdinalIgnoreCase));
        if (transcriptionTestIndex >= 0 && transcriptionTestIndex + 3 < e.Args.Length)
        {
            try
            {
                string line = TranscriptionPipelineTest.Run(
                    e.Args[transcriptionTestIndex + 1],
                    e.Args[transcriptionTestIndex + 2]);
                File.WriteAllText(e.Args[transcriptionTestIndex + 3], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[transcriptionTestIndex + 3], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int ttsTestIndex = Array.FindIndex(e.Args, a => a.Equals("--tts-test", StringComparison.OrdinalIgnoreCase));
        if (ttsTestIndex >= 0 && ttsTestIndex + 3 < e.Args.Length &&
            TtsModels.Find(e.Args[ttsTestIndex + 1])?.Family is "kokoro-sharp" or "piper")
        {
            try
            {
                string line = TtsPipelineTest.RunAsync(
                    e.Args[ttsTestIndex + 1],
                    e.Args[ttsTestIndex + 2],
                    e.Args[ttsTestIndex + 3]).GetAwaiter().GetResult();
                File.WriteAllText(e.Args[ttsTestIndex + 3] + ".txt", line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[ttsTestIndex + 3] + ".txt", "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int ttsBatchIndex = Array.FindIndex(e.Args, a => a.Equals("--tts-batch-test", StringComparison.OrdinalIgnoreCase));
        if (ttsBatchIndex >= 0 && ttsBatchIndex + 3 < e.Args.Length)
        {
            try
            {
                string line = TtsPipelineTest.RunBatchAsync(
                    e.Args[ttsBatchIndex + 1],
                    e.Args[ttsBatchIndex + 2]).GetAwaiter().GetResult();
                File.WriteAllText(e.Args[ttsBatchIndex + 3], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[ttsBatchIndex + 3], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3TestIndex = Array.FindIndex(e.Args, a => a.Equals("--vst3-test", StringComparison.OrdinalIgnoreCase));
        if (vst3TestIndex >= 0 && vst3TestIndex + 2 < e.Args.Length)
        {
            try
            {
                string line = Vst3SelfTest.RunPlugin(e.Args[vst3TestIndex + 1]);
                File.WriteAllText(e.Args[vst3TestIndex + 2], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3TestIndex + 2], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3InstrumentIndex = Array.FindIndex(
            e.Args, a => a.Equals("--vst3-instrument-test", StringComparison.OrdinalIgnoreCase));
        if (vst3InstrumentIndex >= 0 && vst3InstrumentIndex + 3 < e.Args.Length)
        {
            try
            {
                string line = Vst3SelfTest.RunInstrument(
                    e.Args[vst3InstrumentIndex + 1],
                    e.Args[vst3InstrumentIndex + 2]);
                File.WriteAllText(e.Args[vst3InstrumentIndex + 3], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3InstrumentIndex + 3], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3OfflineIndex = Array.FindIndex(
            e.Args, a => a.Equals("--vst3-offline-test", StringComparison.OrdinalIgnoreCase));
        if (vst3OfflineIndex >= 0 && vst3OfflineIndex + 3 < e.Args.Length)
        {
            try
            {
                string line = Vst3SelfTest.RunOfflineInstrument(
                    e.Args[vst3OfflineIndex + 1],
                    e.Args[vst3OfflineIndex + 2]);
                File.WriteAllText(e.Args[vst3OfflineIndex + 3], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3OfflineIndex + 3], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3IsolatedIndex = Array.FindIndex(e.Args, a => a.Equals("--vst3-isolated-test", StringComparison.OrdinalIgnoreCase));
        if (vst3IsolatedIndex >= 0 && vst3IsolatedIndex + 2 < e.Args.Length)
        {
            try
            {
                string line = Vst3SelfTest.RunIsolated(e.Args[vst3IsolatedIndex + 1]);
                File.WriteAllText(e.Args[vst3IsolatedIndex + 2], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3IsolatedIndex + 2], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3BenchIndex = Array.FindIndex(e.Args, a => a.Equals("--vst3-bench-test", StringComparison.OrdinalIgnoreCase));
        if (vst3BenchIndex >= 0 && vst3BenchIndex + 2 < e.Args.Length)
        {
            try
            {
                double handoffMs = GetDoubleArg(
                    e.Args, "--handoff-ms", IsolatedVst3Processor.DefaultHandoffTargetMs);
                if (e.Args.Any(arg => arg.Equals("--handoff-ms", StringComparison.OrdinalIgnoreCase)))
                {
                    IsolatedVst3Processor.HandoffTargetMs = handoffMs;
                }

                string line = Vst3SelfTest.Benchmark(
                    e.Args[vst3BenchIndex + 1],
                    GetIntArg(e.Args, "--blocks", 2000),
                    GetIntArg(e.Args, "--warmup", 200),
                    timeoutSeconds: 60,
                    frames: GetIntArg(e.Args, "--block-frames", 240));
                File.WriteAllText(e.Args[vst3BenchIndex + 2], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3BenchIndex + 2], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3HostingIndex = Array.FindIndex(e.Args, a => a.Equals("--vst3-hosting-test", StringComparison.OrdinalIgnoreCase));
        if (vst3HostingIndex >= 0 && vst3HostingIndex + 2 < e.Args.Length)
        {
            try
            {
                string line = Vst3SelfTest.BenchmarkHosting(
                    e.Args[vst3HostingIndex + 1],
                    GetIntArg(e.Args, "--instances", 4));
                File.WriteAllText(e.Args[vst3HostingIndex + 2], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3HostingIndex + 2], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int cableTestIndex = Array.FindIndex(e.Args, a => a.Equals("--cable-test", StringComparison.OrdinalIgnoreCase));
        if (cableTestIndex >= 0 && cableTestIndex + 3 < e.Args.Length)
        {
            try
            {
                string line = CableSelfTest.Run(
                    e.Args[cableTestIndex + 1],
                    e.Args[cableTestIndex + 2],
                    GetDoubleArg(e.Args, "--seconds", 8),
                    GetStringArg(e.Args, "--render-match", "CABLE Input"),
                    GetStringArg(e.Args, "--capture-match", "CABLE Output"));
                File.WriteAllText(e.Args[cableTestIndex + 3], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[cableTestIndex + 3], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3RouteIndex = Array.FindIndex(e.Args, a => a.Equals("--vst3-route-test", StringComparison.OrdinalIgnoreCase));
        if (vst3RouteIndex >= 0 && vst3RouteIndex + 2 < e.Args.Length)
        {
            try
            {
                string line = Vst3SelfTest.RunRoute(e.Args[vst3RouteIndex + 1]);
                File.WriteAllText(e.Args[vst3RouteIndex + 2], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3RouteIndex + 2], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int vst3EditorIndex = Array.FindIndex(e.Args, a => a.Equals("--vst3-editor-test", StringComparison.OrdinalIgnoreCase));
        if (vst3EditorIndex >= 0 && vst3EditorIndex + 2 < e.Args.Length)
        {
            try
            {
                string line = Vst3SelfTest.RunEditor(e.Args[vst3EditorIndex + 1]);
                File.WriteAllText(e.Args[vst3EditorIndex + 2], line);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[vst3EditorIndex + 2], "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        if (e.Args.Contains("--vst3-scan-test", StringComparer.OrdinalIgnoreCase))
        {
            string output = Path.Combine(AppContext.BaseDirectory, "vst3-scan-test.txt");
            try
            {
                var found = Task.Run(() => OwnVST3Host.PluginScanner.ScanAsync(
                    OwnVST3Host.PluginFormat.Vst3,
                    OwnVST3Host.ScanMode.Fast)).GetAwaiter().GetResult();
                File.WriteAllLines(output, found.Select(plugin =>
                    $"{plugin.Name} | {plugin.Vendor} | instrument={plugin.IsInstrument} | {plugin.Identifier}"));
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(output, "FAILED: " + ex);
                Environment.Exit(3);
            }
        }

        int controlTestIndex = Array.FindIndex(e.Args, a => a.Equals("--control-test", StringComparison.OrdinalIgnoreCase));
        if (controlTestIndex >= 0)
        {
            string controlTestDir = Path.Combine(Path.GetTempPath(), "Ruse-control-test");
            try
            {
                if (Directory.Exists(controlTestDir) &&
                    !e.Args.Contains("--keep-control-test", StringComparer.OrdinalIgnoreCase))
                {
                    Directory.Delete(controlTestDir, recursive: true);
                }
            }
            catch
            {
            }

            ControlTestMode = true;
            AppSettings.OverrideDirectory = controlTestDir;
            Directory.CreateDirectory(controlTestDir);
            File.WriteAllText(Path.Combine(controlTestDir, "settings.json"),
                "{\"MinimizeToTray\":false,\"TrayPromptShown\":true,\"ShowWelcomeScreen\":false," +
                "\"AutoLoadSession\":false,\"StartRoutingOnLaunch\":false," +
                "\"ControlApiEnabled\":true,\"ControlApiPort\":47100}");
        }

        if (e.Args.Contains("--make-song", StringComparer.OrdinalIgnoreCase))
        {
            string output = GetStringArg(e.Args, "--song-out",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Ruse Song"));
            string songLine;
            try
            {
                var song = SongBuilder.Create(output);
                songLine = $"Ruse song: {song.Summary} | {song.AudioPath} | {song.PresetPath}";
            }
            catch (Exception ex)
            {
                songLine = "Ruse song FAILED: " + ex;
            }

            WriteResult("make-song.txt", songLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--demo", StringComparer.OrdinalIgnoreCase))
        {
            DemoMode = true;
        }

        if (e.Args.Contains("--chain-test", StringComparer.OrdinalIgnoreCase))
        {
            string chainLine;
            try
            {
                var chain = LatencySelfTest.TestChainProcessor();
                var chainBreak = LatencySelfTest.TestChainBreak();
                chainLine = $"Ruse chain test: {chain} | break {chainBreak.Summary}";
            }
            catch (Exception ex)
            {
                chainLine = $"Ruse chain test FAILED: {ex}";
            }

            WriteResult("chain-test.txt", chainLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
        {
            RunSelfTest(e.Args);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--low-latency-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestLowLatencyProfile();
            WriteResult("low-latency-test.txt", $"Ruse low-latency test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--bench", StringComparer.OrdinalIgnoreCase))
        {
            RunBench(e.Args);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--converter-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestConverter();
            WriteResult("converter-test.txt", $"Ruse converter test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--modifier-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestModifier();
            WriteResult("modifier-test.txt", $"Ruse modifier test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--preset-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestPresetRoundTrip();
            WriteResult("preset-test.txt", $"Ruse preset test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--filter-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestFilters();
            WriteResult("filter-test.txt", $"Ruse filter test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--transparency-test", StringComparer.OrdinalIgnoreCase))
        {
            string outputDirectory = GetStringArg(e.Args, "--transparency-test", "");
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                outputDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Ruse-transparency");
            }

            var result = TransparencySelfTest.Run(outputDirectory);
            WriteResult("transparency-test.txt",
                $"Ruse transparency test: {result.Summary}{Environment.NewLine}" +
                $"{result.Report}{Environment.NewLine}" +
                $"report: {outputDirectory}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--effects-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestEffects();
            WriteResult("effects-test.txt", $"Ruse effects test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--dsp-test", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var r = DspSelfTest.Run();
                WriteResult("dsp-test.txt", $"Ruse DSP test: {r.Summary}");
            }
            catch (Exception ex)
            {
                WriteResult("dsp-test.txt", $"Ruse DSP test FAILED: {ex.Message}");
            }

            Shutdown();
            return;
        }

        if (e.Args.Contains("--tts-test", StringComparer.OrdinalIgnoreCase))
        {
            string model = GetStringArg(e.Args, "--tts-test", TtsModels.DefaultId);
            string output = GetStringArg(e.Args, "--tts-output", System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ruse-tts-test.wav"));
            try
            {
                string generated = TtsSynthesis.SynthesizeAsync(model, "Ruse text to speech test.", 1f, 0, "en", CancellationToken.None).GetAwaiter().GetResult();
                File.Copy(generated, output, overwrite: true);
                WriteResult("tts-test.txt", $"Ruse TTS test: PASS ({new FileInfo(output).Length} bytes, model {model})");
            }
            catch (Exception ex)
            {
                WriteResult("tts-test.txt", $"Ruse TTS test: FAIL ({ex.Message})");
            }
            Shutdown();
            return;
        }
        if (e.Args.Contains("--ring-test", StringComparer.OrdinalIgnoreCase))
        {
            WriteResult("ring-test.txt", "Ruse ring test: " + LatencySelfTest.TestRingBuffer());
            Shutdown();
            return;
        }

        if (e.Args.Contains("--clip-guard-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestClipGuard();
            WriteResult("clip-guard-test.txt", $"Ruse clip guard test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--sidechain-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestSidechain();
            WriteResult("sidechain-test.txt", $"Ruse sidechain test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--align-test", StringComparer.OrdinalIgnoreCase))
        {
            var r = LatencySelfTest.TestLatencyAlignment();
            WriteResult("align-test.txt", $"Ruse alignment test: {r.Summary}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--route-test", StringComparer.OrdinalIgnoreCase))
        {
            uint pid = (uint)GetIntArg(e.Args, "--pid", 0);
            double seconds = GetDoubleArg(e.Args, "--seconds", 3.0);
            string routeLine;
            try
            {
                var r = LatencySelfTest.TestLiveRoute(pid, seconds);
                routeLine = $"Ruse route test: {r.Summary}";
            }
            catch (Exception ex)
            {
                routeLine = $"Ruse route test FAILED: {ex}";
            }

            WriteResult("route-test.txt", routeLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--device-test", StringComparer.OrdinalIgnoreCase))
        {
            uint pid = (uint)GetIntArg(e.Args, "--pid", 0);
            double seconds = GetDoubleArg(e.Args, "--seconds", 3.0);
            string deviceLine;
            try
            {
                var r = LatencySelfTest.TestDeviceRoute(pid, seconds);
                deviceLine = $"Ruse device test: {r.Summary}";
            }
            catch (Exception ex)
            {
                deviceLine = $"Ruse device test FAILED: {ex}";
            }

            WriteResult("device-test.txt", deviceLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--asio-test", StringComparer.OrdinalIgnoreCase))
        {
            string asioLine;
            try
            {
                asioLine = "Ruse ASIO test: " + AsioSelfTest.Run(
                    GetDoubleArg(e.Args, "--seconds", 2.0));
            }
            catch (Exception ex)
            {
                asioLine = "Ruse ASIO test FAILED: " + ex;
            }

            WriteResult("asio-test.txt", asioLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--monitor-test", StringComparer.OrdinalIgnoreCase))
        {
            uint pid = (uint)GetIntArg(e.Args, "--pid", 0);
            double seconds = GetDoubleArg(e.Args, "--seconds", 30.0);
            string outputMatch = GetStringArg(e.Args, "--output-match", "");
            double blockMs = GetDoubleArg(e.Args, "--block-ms", 0);
            if (blockMs > 0)
            {
                int blockFrames = AudioEngineConfig.FramesForMs(blockMs);
                double cushionMs = GetDoubleArg(e.Args, "--engine-cushion-ms", blockMs * 2);
                AudioEngineConfig.Configure(
                    blockFrames,
                    Math.Max(blockFrames, AudioEngineConfig.CushionFramesForMs(cushionMs)),
                    2,
                    0);
            }

            string monitorLine;
            try
            {
                var r = LatencySelfTest.TestLiveMonitor(pid, seconds, outputMatch);
                monitorLine = $"Ruse monitor test: {r.Summary}";
            }
            catch (Exception ex)
            {
                monitorLine = $"Ruse monitor test FAILED: {ex}";
            }

            WriteResult("monitor-test.txt", monitorLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--graph-test", StringComparer.OrdinalIgnoreCase))
        {
            uint pid = (uint)GetIntArg(e.Args, "--pid", 0);
            double seconds = GetDoubleArg(e.Args, "--seconds", 3.0);
            string graphLine;
            try
            {
                var r = LatencySelfTest.TestGraphRoute(pid, seconds);
                graphLine = $"Ruse graph test: {r.Summary}";
            }
            catch (Exception ex)
            {
                graphLine = $"Ruse graph test FAILED: {ex}";
            }

            WriteResult("graph-test.txt", graphLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--fanout-test", StringComparer.OrdinalIgnoreCase))
        {
            string fanLine;
            try
            {
                fanLine = $"Ruse fan-out test: {LatencySelfTest.TestFanOut()}";
            }
            catch (Exception ex)
            {
                fanLine = $"Ruse fan-out test FAILED: {ex}";
            }

            WriteResult("fanout-test.txt", fanLine);
            Shutdown();
            return;
        }


        if (e.Args.Contains("--sessions", StringComparer.OrdinalIgnoreCase))
        {
            string sessionLine;
            try
            {
                var sessions = Audio.AudioSessionEnumerator.GetRenderSessions();
                sessionLine = "Ruse sessions: " + string.Join(" | ", sessions.Select(s =>
                    $"{s.Label} pid={s.ProcessId}"));
            }
            catch (Exception ex)
            {
                sessionLine = $"Ruse sessions FAILED: {ex}";
            }

            WriteResult("sessions.txt", sessionLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--delay-test", StringComparer.OrdinalIgnoreCase))
        {
            uint delayPid = (uint)GetIntArg(e.Args, "--pid", 0);
            double delaySeconds = GetDoubleArg(e.Args, "--seconds", 6.0);
            string delayLine;
            try
            {
                delayLine = $"Ruse delay test: {LatencySelfTest.TestEndToEndDelay(delayPid, delaySeconds)}";
            }
            catch (Exception ex)
            {
                delayLine = $"Ruse delay test FAILED: {ex}";
            }

            WriteResult("delay-test.txt", delayLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--latency-test", StringComparer.OrdinalIgnoreCase))
        {
            uint latPid = (uint)GetIntArg(e.Args, "--pid", 0);
            double latSeconds = GetDoubleArg(e.Args, "--seconds", 6.0);
            string latLine;
            try
            {
                latLine = $"Ruse latency test: {LatencySelfTest.TestLatencyProfile(latPid, latSeconds)}";
            }
            catch (Exception ex)
            {
                latLine = $"Ruse latency test FAILED: {ex}";
            }

            WriteResult("latency-test.txt", latLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--record-test", StringComparer.OrdinalIgnoreCase))
        {
            string recordLine;
            try
            {
                recordLine = $"Ruse recorder test: {LatencySelfTest.TestFileRecorder()}";
            }
            catch (Exception ex)
            {
                recordLine = $"Ruse recorder test FAILED: {ex}";
            }

            WriteResult("record-test.txt", recordLine);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--live-demo", StringComparer.OrdinalIgnoreCase))
        {
            // Carries real audio so the UI (meters) can be checked against a
            // genuine signal. The window stays open.
            uint livePid = (uint)GetIntArg(e.Args, "--pid", 0);
            LiveDemoMode = true;
            LiveDemoProcessId = livePid;
            base.OnStartup(e);
            var webWindow = new WebMainWindow();
            MainWindow = webWindow;
            webWindow.Show();
            return;
        }

        if (e.Args.Contains("--chat-test", StringComparer.OrdinalIgnoreCase))
        {
            string result;
            try
            {
                result = ChatSelfTest.Run();
            }
            catch (Exception ex)
            {
                result = "FAILED: " + ex;
            }

            WriteResult("chat-test.txt", $"Ruse chat test: {result}");
            Shutdown();
            return;
        }

        if (e.Args.Contains("--web-test", StringComparer.OrdinalIgnoreCase))
        {
            string testDirectory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "Ruse-webtest");
            try
            {
                if (System.IO.Directory.Exists(testDirectory))
                {
                    System.IO.Directory.Delete(testDirectory, recursive: true);
                }
            }
            catch
            {
            }

            AppSettings.OverrideDirectory = testDirectory;
            string result;
            try
            {
                var window = new WebMainWindow();
                result = window.RunParitySelfTest();
                window.Close();
            }
            catch (Exception ex)
            {
                result = "FAILED: " + ex;
            }

            WriteResult("web-test.txt", $"Ruse web test: {result}");
            Shutdown();
            return;
        }

        base.OnStartup(e);
        var mainWindow = new WebMainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    /// <summary>
    /// Loads a model in a disposable child process and writes the outcome to
    /// <paramref name="resultPath"/>. A native Whisper crash kills this
    /// process, not the app that is checking the model.
    /// </summary>
    private static void RunModelProbe(string modelPath, string resultPath)
    {
        try
        {
            using var factory = WhisperFactory.FromPath(modelPath);
            using var processor = factory.CreateBuilder().WithLanguage("en").Build();
            processor.Process(new float[16000]);
            long peak = System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64;
            File.WriteAllText(resultPath, $"OK {peak / (1024 * 1024)}");
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            try
            {
                File.WriteAllText(resultPath, $"ERROR {ex.GetType().Name}: {ex.Message}");
            }
            catch
            {
            }

            Environment.Exit(3);
        }
    }

    private static void RunSelfTest(string[] args)
    {
        int iterations = 200;
        int argIndex = Array.FindIndex(args, a => a.Equals("--iterations", StringComparison.OrdinalIgnoreCase));
        if (argIndex >= 0 && argIndex + 1 < args.Length && int.TryParse(args[argIndex + 1], out int parsed))
        {
            iterations = Math.Max(10, parsed);
        }

        string line;
        try
        {
            var result = LatencySelfTest.Run(iterations);
            line = $"Ruse latency self-test: {result.Summary}";
        }
        catch (Exception ex)
        {
            line = $"Ruse latency self-test FAILED: {ex}";
        }

        WriteResult("latency-selftest.txt", line);
    }

    private static void RunBench(string[] args)
    {
        int sources = GetIntArg(args, "--sources", 8);
        int outputs = GetIntArg(args, "--outputs", 4);
        double seconds = GetDoubleArg(args, "--seconds", 3.0);

        string line;
        try
        {
            var r = args.Contains("--graph", StringComparer.OrdinalIgnoreCase)
                ? LatencySelfTest.BenchmarkGraph(sources, outputs, seconds)
                : LatencySelfTest.Benchmark(sources, outputs, seconds);
            double perSecond = r.FramesMixed / r.Seconds;
            double coresUsed = r.CpuMs / (r.Seconds * 1000.0);
            double allocPerSec = r.AllocBytes / r.Seconds / 1024.0;
            line = $"Ruse bench: {r.Sources} src -> {r.Outputs} out, {r.Seconds:0}s | " +
                   $"{perSecond:0} frames/s mixed | CPU {r.CpuMs:0} ms " +
                   $"({coresUsed:0.00} cores) | GC alloc {allocPerSec:0.0} KiB/s.";
        }
        catch (Exception ex)
        {
            line = $"Ruse bench FAILED: {ex}";
        }

        WriteResult("bench-result.txt", line);
    }

    private static int GetIntArg(string[] args, string name, int fallback)
    {
        int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int v) ? v : fallback;
    }

    private static double GetDoubleArg(string[] args, string name, double fallback)
    {
        int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length &&
               double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out double v)
            ? v
            : fallback;
    }

    private static string GetStringArg(string[] args, string name, string fallback)
    {
        int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1])
            ? args[i + 1]
            : fallback;
    }

    private static void WriteResult(string fileName, string line)
    {
        try
        {
            File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, fileName), line);
        }
        catch
        {
        }
    }
}

