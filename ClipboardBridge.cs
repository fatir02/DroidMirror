using System.Diagnostics;
using System.IO;
using System.Text;

namespace DroidMirror;

/// <summary>Text clipboard channel to the small Android shell bridge bundled with DroidMirror.</summary>
public sealed class ClipboardBridge : IDisposable
{
    private const string RemotePath = "/data/local/tmp/droidmirror-bridge.dex";
    private readonly Process _process;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    private ClipboardBridge(Process process) => _process = process;

    public static async Task<ClipboardBridge> StartAsync(AdbClient adb, string serial)
    {
        var localPath = Path.Combine(AppContext.BaseDirectory, "android-bridge.dex");
        if (!File.Exists(localPath)) throw new FileNotFoundException("Android clipboard bridge is missing.", localPath);
        await adb.RunAsync(default, "-s", serial, "push", localPath, RemotePath);
        var info = adb.StartInfo("-s", serial, "shell", "-T", $"CLASSPATH={RemotePath} app_process /system/bin AndroidBridge");
        info.RedirectStandardInput = true;
        var process = Process.Start(info) ?? throw new IOException("Could not start Android clipboard bridge.");
        try
        {
            _ = process.StandardError.ReadToEndAsync();
            var ready = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (ready != "READY") throw new IOException("Android clipboard bridge did not start.");
            return new ClipboardBridge(process);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    private async Task<string> RequestAsync(string command)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed || _process.HasExited) throw new IOException("Android clipboard bridge disconnected.");
            await _writeGate.WaitAsync();
            try { await _process.StandardInput.WriteLineAsync(command); }
            finally { _writeGate.Release(); }
            var response = await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return response ?? throw new IOException("Android clipboard bridge disconnected.");
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> GetTextAsync()
    {
        var response = await RequestAsync("GET");
        if (response == "NONE") return null;
        if (!response.StartsWith("CLIP ", StringComparison.Ordinal)) throw new IOException("Android clipboard could not be read.");
        return Encoding.UTF8.GetString(Convert.FromBase64String(response[5..]));
    }

    public async Task SetTextAsync(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > 1_000_000) throw new ArgumentException("Clipboard text is too large to sync.");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        if (await RequestAsync("SET " + encoded) != "OK") throw new IOException("Android clipboard could not be updated.");
    }

    public async Task TouchAsync(string action, int x, int y)
    {
        if (action is not ("DOWN" or "MOVE" or "UP")) throw new ArgumentException("Invalid touch action.");
        // Touches are ordered by the input pipe. Waiting for an ADB round trip on
        // every move makes dragging lag badly on Wi-Fi, so this command has no reply.
        await _writeGate.WaitAsync();
        try
        {
            if (_disposed || _process.HasExited) throw new IOException("Android touch bridge disconnected.");
            await _process.StandardInput.WriteLineAsync($"TOUCH {action} {x} {y}");
        }
        finally { _writeGate.Release(); }
    }

    public async Task KeyAsync(string key)
    {
        var code = key switch
        {
            "KEYCODE_HOME" => 3,
            "KEYCODE_BACK" => 4,
            "KEYCODE_APP_SWITCH" => 187,
            "KEYCODE_POWER" => 26,
            "KEYCODE_COPY" => 278,
            "KEYCODE_PASTE" => 279,
            _ => throw new ArgumentException("Unsupported key.")
        };
        if (await RequestAsync($"KEY {code}") != "OK") throw new IOException("Android key injection was rejected.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        _process.Dispose();
    }
}
