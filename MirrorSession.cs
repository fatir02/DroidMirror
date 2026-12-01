using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using PixelFormats = System.Windows.Media.PixelFormats;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace DroidMirror;

public sealed class MirrorSession : IDisposable
{
    private readonly AdbClient _adb;
    private Process? _adbProcess;
    private StreamMediaInput? _input;
    private Media? _media;
    private int? _remoteScreenrecordPid;
    private bool _captureStopped;
    private readonly LibVLC _libVlc;
    private bool _disposed;
    private IntPtr _decoderPixels;
    private readonly object _frameGate = new();
    private byte[]? _latestFrame;
    private byte[]? _displayFrame;
    private bool _paintScheduled;
    private long _lastFrameCopy;

    public MediaPlayer Player { get; }
    public string Serial { get; }
    public int Width { get; }
    public int Height { get; }
    public int VideoWidth { get; }
    public int VideoHeight { get; }
    public event Action<string>? Log;
    public event Action? Ended;

    public MirrorSession(AdbClient adb, string serial, int width, int height)
    {
        _adb = adb;
        Serial = serial;
        Width = width;
        Height = height;
        var wifi = serial.Contains(':') || serial.StartsWith("adb-", StringComparison.OrdinalIgnoreCase);
        var scale = Math.Min(1.0, (wifi ? 800.0 : 1200.0) / Math.Max(width, height));
        VideoWidth = Math.Max(16, (int)(width * scale) / 16 * 16);
        VideoHeight = Math.Max(16, (int)(height * scale) / 16 * 16);
        Core.Initialize();
        _libVlc = new LibVLC("--no-video-title-show", "--quiet", "--drop-late-frames", "--skip-frames");
        Player = new MediaPlayer(_libVlc);
    }

    public void Start()
    {
        var previousPids = ScreenrecordPids();
        var info = _adb.StartInfo("-s", Serial, "exec-out", "screenrecord", "--output-format=h264",
            "--size", $"{VideoWidth}x{VideoHeight}", "--bit-rate", "2M", "--time-limit", "0", "-");
        var process = Process.Start(info) ?? throw new IOException("Android video stream did not start.");
        _adbProcess = process;
        for (var attempt = 0; attempt < 5 && _remoteScreenrecordPid is null; attempt++)
        {
            _remoteScreenrecordPid = ScreenrecordPids().Except(previousPids).FirstOrDefault();
            if (_remoteScreenrecordPid == 0) _remoteScreenrecordPid = null;
            if (_remoteScreenrecordPid is null) Thread.Sleep(100);
        }
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => Ended?.Invoke();
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line) Log?.Invoke(line);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        });
        _input = new StreamMediaInput(process.StandardOutput.BaseStream);
        // screenrecord emits a raw H.264 stream without timestamps. VLC otherwise assumes 25 fps,
        // so a 120 Hz phone accumulates an ever-growing queue of old frames.
        _media = new Media(_libVlc, _input, ":demux=h264", ":h264-fps=120", ":file-caching=0", ":live-caching=0", ":clock-jitter=0", ":clock-synchro=0");
        if (!Player.Play(_media)) throw new IOException("Could not start the video decoder.");
    }

    public WriteableBitmap AttachVideo(Dispatcher dispatcher)
    {
        int stride = VideoWidth * 4;
        int size = stride * VideoHeight;
        var bitmap = new WriteableBitmap(VideoWidth, VideoHeight, 96, 96, PixelFormats.Bgr32, null);
        var rect = new Int32Rect(0, 0, VideoWidth, VideoHeight);
        _decoderPixels = Marshal.AllocHGlobal(size);
        _latestFrame = new byte[size];
        _displayFrame = new byte[size];
        Player.SetVideoFormat("RV32", (uint)VideoWidth, (uint)VideoHeight, (uint)stride);
        Player.SetVideoCallbacks((_, planes) =>
        {
            Marshal.WriteIntPtr(planes, _decoderPixels);
            return IntPtr.Zero;
        }, (_, _, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_lastFrameCopy, now).TotalMilliseconds < 16) return;
            _lastFrameCopy = now;
            lock (_frameGate)
            {
                Marshal.Copy(_decoderPixels, _latestFrame!, 0, size);
                if (_paintScheduled || dispatcher.HasShutdownStarted) return;
                _paintScheduled = true;
            }
            dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                lock (_frameGate)
                {
                    (_latestFrame, _displayFrame) = (_displayFrame, _latestFrame);
                    _paintScheduled = false;
                }
                bitmap.WritePixels(rect, _displayFrame!, stride, 0);
            });
        }, null);
        return bitmap;
    }

    private HashSet<int> ScreenrecordPids()
    {
        try
        {
            var output = _adb.RunAsync(default, "-s", Serial, "shell", "pidof", "screenrecord").GetAwaiter().GetResult();
            return output.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => int.TryParse(value, out var pid) ? pid : 0)
                .Where(pid => pid > 0).ToHashSet();
        }
        catch (IOException) { return []; }
    }

    public void StopCapture()
    {
        if (_captureStopped) return;
        _captureStopped = true;
        if (_adbProcess is { HasExited: false } process)
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(2000); }
            catch (InvalidOperationException) { }
        }
        // StreamMediaInput does not own this pipe. Closing it unblocks LibVLC's
        // synchronous Read callback so MediaPlayer.Stop() can finish.
        try { _adbProcess?.StandardOutput.BaseStream.Dispose(); }
        catch (IOException) { }
        if (_remoteScreenrecordPid is { } pid)
        {
            try { _adb.RunAsync(default, "-s", Serial, "shell", "kill", pid.ToString()).GetAwaiter().GetResult(); }
            catch (IOException) { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopCapture();
        try { Player.Stop(); } catch (ObjectDisposedException) { }
        _media?.Dispose();
        _input?.Dispose();
        Player.Dispose();
        if (_decoderPixels != IntPtr.Zero) Marshal.FreeHGlobal(_decoderPixels);
        _libVlc.Dispose();
        _adbProcess?.Dispose();
    }
}
