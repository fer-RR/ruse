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
    /// <summary>Bridge/undo/chain checks for --web-test; no audio hardware.</summary>
    internal string RunParitySelfTest()
    {
        var run = new SelfTestContext();
        var (tone, tapBytes) = RunCoreSelfTests(run);
        RunSettingsSelfTests(run);
        RunGraphRateSelfTests(run);
        RunMidiSelfTests(run);
        RunEngineSelfTests(run, tone, tapBytes);
        RunTimelineSelfTests(run);
        RunAppSelfTests(run);
        RunStemSelfTests(run);
        RunStemGraphSelfTests(run);
        ClearGraph();
        ClearHistory();
        return $"web parity: {string.Join(", ", run.Checks)} -> {(run.Pass ? "PASS" : "FAIL")}";
    }

    private static bool TestStorageFolderMigration()
    {
        string? previousOverride = AppSettings.OverrideDirectory;
        string root = Path.Combine(Path.GetTempPath(), "ruse-storage-test-" + Guid.NewGuid().ToString("N"));
        string target = Path.Combine(Path.GetTempPath(), "ruse-storage-target-" + Guid.NewGuid().ToString("N"));
        string targetConflict = Path.Combine(Path.GetTempPath(), "ruse-storage-conflict-" + Guid.NewGuid().ToString("N"));
        string targetPartial = Path.Combine(Path.GetTempPath(), "ruse-storage-partial-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "settings.json"), "test");
            AppSettings.OverrideDirectory = root;

            StorageFolderChangeResult copied = StorageFolderService.Change(
                StorageFolderService.Data, target, copyExisting: true);
            string pointerPath = AppSettings.StorageLocationsPath;
            if (!copied.Ok ||
                !File.Exists(Path.Combine(target, "settings.json")) ||
                !File.Exists(pointerPath))
            {
                return false;
            }

            string pointerBefore = File.ReadAllText(pointerPath);
            Directory.CreateDirectory(targetConflict);
            File.WriteAllText(Path.Combine(targetConflict, "settings.json"), "old");
            StorageFolderChangeResult conflict = StorageFolderService.Change(
                StorageFolderService.Data, targetConflict, copyExisting: true);
            string pointerAfter = File.ReadAllText(pointerPath);
            if (conflict.Ok ||
                conflict.Conflicts != 1 ||
                !string.Equals(pointerBefore, pointerAfter, StringComparison.Ordinal))
            {
                return false;
            }

            File.WriteAllText(Path.Combine(root, "a.txt"), "a");
            File.WriteAllText(Path.Combine(root, "b.txt"), "b");
            using (new FileStream(Path.Combine(root, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                StorageFolderChangeResult partial = StorageFolderService.Change(
                    StorageFolderService.Data, targetPartial, copyExisting: true);
                if (partial.Ok ||
                    partial.Failed == 0 ||
                    Directory.EnumerateFiles(targetPartial, "*", SearchOption.AllDirectories).Any())
                {
                    return false;
                }
            }

            return !StorageFolderService.Change(
                StorageFolderService.Data, AppContext.BaseDirectory, copyExisting: false).Ok;
        }
        catch
        {
            return false;
        }
        finally
        {
            AppSettings.OverrideDirectory = previousOverride;
            try
            {
                Directory.Delete(root, recursive: true);
                Directory.Delete(target, recursive: true);
                Directory.Delete(targetConflict, recursive: true);
                Directory.Delete(targetPartial, recursive: true);
            }
            catch
            {
            }
        }
    }

    private void SaveChainFromTest(ChainSaveDto chain)
    {
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(chain, _json);
        SaveChain(new BridgeMessage { Type = "chain-save", Payload = payload });
    }

    private sealed class CountingSharedProcessor : IAudioProcessor, ISharedProcessor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public string TypeId => "test-shared";
        public string DisplayName => "Test shared";

        public void Process(Span<float> samples, int frames) =>
            Interlocked.Increment(ref _calls);

        public void Reset()
        {
        }
    }
}