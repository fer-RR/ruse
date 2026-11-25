using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Ruse.App;

/// <summary>
/// Keeps one isolated TTS host alive so the model is loaded once and reused.
/// Requests are serialized through a gate; the host streams OK/DONE/ERROR lines.
/// </summary>
internal static class TtsHostSession
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly StringBuilder Stderr = new();
    private static Process? _process;
    private static StreamWriter? _stdin;
    private static StreamReader? _stdout;

    public static async Task<int> SendAsync(
        TtsRequest request,
        Action<int, string>? onProduced,
        CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool broken = false;
        try
        {
            var process = EnsureStarted();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                string line = JsonSerializer.Serialize(request, JsonOptions);
                await _stdin!.WriteAsync((line + "\n").AsMemory(), timeout.Token).ConfigureAwait(false);
                await _stdin.FlushAsync(timeout.Token).ConfigureAwait(false);

                int produced = 0;
                while (true)
                {
                    string? response = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    if (response == null)
                    {
                        broken = true;
                        throw new IOException("The text-to-speech host stopped unexpectedly. " + StderrTail());
                    }

                    if (response.StartsWith("OK ", StringComparison.Ordinal))
                    {
                        if (int.TryParse(response.AsSpan(3), out int index) &&
                            index >= produced &&
                            index < request.OutputPaths.Count &&
                            File.Exists(request.OutputPaths[index]))
                        {
                            produced = index + 1;
                            onProduced?.Invoke(index, request.OutputPaths[index]);
                        }

                        continue;
                    }

                    if (string.Equals(response, "DONE", StringComparison.Ordinal))
                    {
                        return produced;
                    }

                    if (response.StartsWith("ERROR ", StringComparison.Ordinal))
                    {
                        throw new TtsHostResponseException(response[6..].Trim());
                    }

                    broken = true;
                    throw new IOException("The text-to-speech host returned an invalid response.");
                }
            }
            catch (TtsHostResponseException)
            {
                throw;
            }
            catch
            {
                broken = true;
                throw;
            }
        }
        finally
        {
            if (broken)
            {
                StopProcess();
            }

            Gate.Release();
        }
    }

    public static async Task ResetAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            StopProcess();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static Process EnsureStarted()
    {
        if (_process is { HasExited: false } && _stdin != null && _stdout != null)
        {
            return _process;
        }

        StopProcess();
        string host = Path.Combine(AppContext.BaseDirectory, "tts-host", "Ruse.TtsHost.exe");
        if (!File.Exists(host))
        {
            host = Path.Combine(AppContext.BaseDirectory, "Ruse.TtsHost.exe");
        }

        if (!File.Exists(host))
        {
            throw new FileNotFoundException("The text-to-speech host is missing from this build.", host);
        }

        var info = new ProcessStartInfo
        {
            FileName = host,
            Arguments = "--serve",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(host)!,
        };

        var process = new Process { StartInfo = info };
        process.ErrorDataReceived += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(args.Data))
            {
                return;
            }

            lock (Stderr)
            {
                if (Stderr.Length > 8192)
                {
                    Stderr.Remove(0, Stderr.Length - 4096);
                }

                Stderr.AppendLine(args.Data);
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("The text-to-speech host did not start.");
        }

        process.BeginErrorReadLine();
        _process = process;
        _stdin = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false))
        {
            AutoFlush = false,
        };
        _stdout = process.StandardOutput;
        Stderr.Clear();
        return process;
    }

    private static void StopProcess()
    {
        try
        {
            _process?.StandardInput.Close();
        }
        catch
        {
        }

        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            _process.Dispose();
        }

        try
        {
            _stdin?.Dispose();
        }
        catch
        {
        }

        try
        {
            _stdout?.Dispose();
        }
        catch
        {
        }

        _process = null;
        _stdin = null;
        _stdout = null;
    }

    private static string StderrTail()
    {
        lock (Stderr)
        {
            string text = Stderr.ToString().Trim();
            return text.Length == 0 ? "" : text;
        }
    }
}

internal sealed class TtsHostResponseException(string message) : Exception(message);
