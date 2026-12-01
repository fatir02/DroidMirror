using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DroidMirror;

public sealed record DeviceInfo(string Serial, string Model, string Transport, string State)
{
    public string Label => Model;
    public string Detail => $"{Serial}  ·  {Transport.ToUpperInvariant()}";
}

public sealed record PhoneNotification(string Key, string Package, string Title, string Text);

public sealed class AdbClient
{
    public string ConfiguredPath { get; set; } = "";

    public string BinaryPath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ConfiguredPath))
            {
                if (File.Exists(ConfiguredPath)) return ConfiguredPath;
                throw new FileNotFoundException($"adb.exe not found at {ConfiguredPath}");
            }
            var candidates = new List<string>
            {
                Path.Combine(AppContext.BaseDirectory, "adb.exe"),
                Path.Combine(AppContext.BaseDirectory, "bin", "adb.exe")
            };
            foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            {
                var root = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrEmpty(root)) candidates.Add(Path.Combine(root, "platform-tools", "adb.exe"));
            }
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe"));
            foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                if (!string.IsNullOrWhiteSpace(entry)) candidates.Add(Path.Combine(entry, "adb.exe"));
            return candidates.FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("adb.exe not found. Set its path in Settings or install Android Platform Tools.");
        }
    }

    public ProcessStartInfo StartInfo(params string[] arguments)
    {
        var info = new ProcessStartInfo(BinaryPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    public async Task<string> RunAsync(CancellationToken cancellationToken = default, params string[] arguments)
    {
        using var process = Process.Start(StartInfo(arguments)) ?? throw new IOException("ADB did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var text = (await stdout).Trim();
        var error = (await stderr).Trim();
        if (process.ExitCode != 0) throw new IOException(string.IsNullOrEmpty(error) ? text : error);
        return text;
    }

    public async Task<List<DeviceInfo>> DevicesAsync(CancellationToken cancellationToken = default)
    {
        var output = await RunAsync(cancellationToken, "devices", "-l");
        return output.Split('\n').Skip(1).Select(line =>
        {
            var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            var model = parts.FirstOrDefault(part => part.StartsWith("model:", StringComparison.Ordinal));
            var serial = parts[0];
            var isWifi = serial.Contains(':') || serial.StartsWith("adb-", StringComparison.OrdinalIgnoreCase);
            return new DeviceInfo(serial, model is null ? serial : model[6..].Replace('_', ' '), isWifi ? "wifi" : "usb", parts[1]);
        }).Where(device => device is not null).Cast<DeviceInfo>().ToList();
    }

    public async Task<(int Width, int Height)> SizeAsync(string serial)
    {
        var text = await RunAsync(default, "-s", serial, "shell", "wm", "size");
        var match = Regex.Matches(text, @"(\d+)x(\d+)").LastOrDefault();
        if (match is null || !match.Success) throw new IOException("Could not read phone screen size.");
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    public async Task<List<PhoneNotification>> NotificationsAsync(string serial, CancellationToken cancellationToken = default)
    {
        // Filter on Android before sending dumpsys over ADB. A full dump can exceed
        // 1 MB and compete with the live video stream on a Wi-Fi connection.
        var output = await RunAsync(cancellationToken, "-s", serial, "shell", "-T",
            "dumpsys notification --noredact | sed -n -e '/^  Notification attention state:/q' -e '/NotificationRecord(/p' -e '/android.title=/p' -e '/android.text=/p'");
        var result = new List<PhoneNotification>();
        PhoneNotification? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("NotificationRecord(", StringComparison.Ordinal))
            {
                if (current is not null && (!string.IsNullOrEmpty(current.Title) || !string.IsNullOrEmpty(current.Text))) result.Add(current);
                var package = Regex.Match(line, @"\bpkg=([^\s]+)").Groups[1].Value;
                var key = Regex.Match(line, @"\bkey=([^\s]+)").Groups[1].Value;
                current = new PhoneNotification(key, package, "", "");
            }
            else if (current is not null)
            {
                if (line.StartsWith("android.title=", StringComparison.Ordinal)) current = current with { Title = ParseValue(line[14..]) };
                if (line.StartsWith("android.text=", StringComparison.Ordinal)) current = current with { Text = ParseValue(line[13..]) };
            }
        }
        if (current is not null && (!string.IsNullOrEmpty(current.Title) || !string.IsNullOrEmpty(current.Text))) result.Add(current);
        return result.Where(item => item.Package.Length > 0 && item.Package != "android").Take(30).ToList();
    }

    private static string ParseValue(string value)
    {
        value = value.Trim();
        if (value == "null") return "";
        var marker = value.IndexOf(" (", StringComparison.Ordinal);
        if (marker <= 0) return value;
        var content = value[(marker + 2)..];
        return content.EndsWith(')') ? content[..^1] : content;
    }

    private static string ValidateEndpoint(string input)
    {
        var parts = input.Trim().Split(':');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !ushort.TryParse(parts[1], out var port) || port == 0)
            throw new ArgumentException("Enter a valid IPv4 address and port, for example 192.168.1.12:5555.");
        return $"{ip}:{port}";
    }

    public Task<string> ConnectAsync(string endpoint) => RunAsync(default, "connect", ValidateEndpoint(endpoint));

    public Task<string> PairAsync(string endpoint, string code)
    {
        if (!Regex.IsMatch(code.Trim(), @"^\d{6,8}$")) throw new ArgumentException("Pairing code must contain 6–8 digits.");
        return RunAsync(default, "pair", ValidateEndpoint(endpoint), code.Trim());
    }

    public async Task<string> UsbToWifiAsync(string serial)
    {
        if (serial.Contains(':')) throw new ArgumentException("Select a USB device.");
        var route = await RunAsync(default, "-s", serial, "shell", "ip", "route");
        var match = Regex.Match(route, @"\bsrc\s+(\d+\.\d+\.\d+\.\d+)");
        if (!match.Success) throw new IOException("Could not determine the phone's Wi-Fi address.");
        await RunAsync(default, "-s", serial, "tcpip", "5555");
        return await ConnectAsync($"{match.Groups[1].Value}:5555");
    }

    public Task TapAsync(string serial, int x, int y) => RunAsync(default, "-s", serial, "shell", "input", "tap", x.ToString(), y.ToString());
    public Task SwipeAsync(string serial, int x1, int y1, int x2, int y2, int duration) => RunAsync(default, "-s", serial, "shell", "input", "swipe", x1.ToString(), y1.ToString(), x2.ToString(), y2.ToString(), Math.Clamp(duration, 80, 2000).ToString());
    public Task KeyAsync(string serial, string key)
    {
        if (!new[] { "KEYCODE_HOME", "KEYCODE_BACK", "KEYCODE_APP_SWITCH", "KEYCODE_POWER", "KEYCODE_COPY", "KEYCODE_PASTE" }.Contains(key)) throw new ArgumentException("Unsupported key.");
        return RunAsync(default, "-s", serial, "shell", "input", "keyevent", key);
    }

    public async Task PushToDownloadsAsync(string serial, string localPath)
    {
        if (!File.Exists(localPath) && !Directory.Exists(localPath)) throw new FileNotFoundException("Dropped file or folder no longer exists.", localPath);
        const string destination = "/sdcard/Download/DroidMirror";
        await RunAsync(default, "-s", serial, "shell", "mkdir", "-p", destination);
        await RunAsync(default, "-s", serial, "push", localPath, destination + "/");
    }
}
