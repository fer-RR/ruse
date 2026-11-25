using System.IO;

namespace Ruse.App.Audio;

/// <summary>Known locations for the optional DeepFilterNet runtime and model.</summary>
public static class DeepFilterNetPaths
{
    public const string ModelFileName = "DeepFilterNet3_onnx.tar.gz";
    public const string LibraryFileName = "deepfilter.dll";

    public static string Root =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ruse",
            "models",
            "effects",
            "deepfilternet");

    public static string LibraryPath => Path.Combine(Root, LibraryFileName);
    public static string ModelPath => Path.Combine(Root, ModelFileName);

    public static bool IsInstalled =>
        File.Exists(LibraryPath) && File.Exists(ModelPath) &&
        new FileInfo(LibraryPath).Length > 0 && new FileInfo(ModelPath).Length > 0;
}
