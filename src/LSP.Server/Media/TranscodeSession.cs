using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace LSP.Server.Media;

/// <summary>Demand-controlled continuous native segmentation, with bounded cache and a suspended encoder between requests.</summary>
public sealed class TranscodeSession : IDisposable
{
    public const double SegmentSeconds = 4;
    private const int MaxCachedSegments = 32;
    private const long MaxCachedBytes = 512L * 1024 * 1024;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public int MediaFileId { get; }
    public double TotalDuration { get; private set; }
    public string WorkingDirectory { get; }
    public int TotalSegments => Math.Max(1, (_boundaries?.Length ?? (int)Math.Ceiling(TotalDuration / SegmentSeconds) + 1) - 1);
    public DateTimeOffset LastAccess { get; private set; } = DateTimeOffset.UtcNow;

    private readonly string _sourcePath;
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    private readonly string _preferredEncoder;
    private readonly PlaybackPlan _plan;
    private readonly MediaProbe? _probe;
    private readonly ILogger _log;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _encoderGate = new(1, 1);
    private readonly Dictionary<int, PendingWork> _pending = new();
    private readonly Dictionary<int, DateTimeOffset> _cached = new();
    private CancellationTokenSource _generationCancellation = new();
    private Process? _activeProcess;
    private Task? _runTask;
    private CancellationTokenSource? _runCancellation;
    private int _runNext = -1;
    private int _runEpoch;
    private int _demand = -1;
    private bool _suspended;
    private Task<double[]>? _boundaryTask;
    private double[]? _boundaries;
    private double _sourceFirstKeyframe;
    private double _transcodeFirstPts;
    private double _videoEnd;
    private int _audioOrdinal;
    private int _generation;
    private bool _disposed;
    private bool _paused;
    private TaskCompletionSource _resumeSignal = CompletedSignal();
    private string? _selectedEncoder;

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }

    private sealed class PendingWork(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task<string?> Task { get; set; } = null!;
        public int Waiters { get; set; }
    }

    public TranscodeSession(int mediaFileId, string sourcePath, PlaybackPlan plan, double totalDuration,
        string workingDirectory, string ffmpegPath, string videoEncoder, ILogger log,
        MediaProbe? probe = null, string? ffprobePath = null)
    {
        MediaFileId = mediaFileId;
        _sourcePath = sourcePath;
        _plan = plan;
        TotalDuration = totalDuration;
        WorkingDirectory = workingDirectory;
        _ffmpegPath = ffmpegPath;
        _ffprobePath = ffprobePath ?? Path.Combine(Path.GetDirectoryName(ffmpegPath) ?? "", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        _preferredEncoder = videoEncoder;
        _log = log;
        _probe = probe;
        Directory.CreateDirectory(workingDirectory);
    }

    public void Touch() => LastAccess = DateTimeOffset.UtcNow;

    public void PauseEncoding(bool paused)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (paused && !_paused)
                _resumeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            else if (!paused && _paused)
                _resumeSignal.TrySetResult();
            _paused = paused;
            SetSuspended(paused || _demand < _runNext);
            Touch();
        }
    }

    public void SetAudio(int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        lock (_sync)
        {
            if (_disposed) return;
            if (_probe is not null && ordinal >= _probe.AudioTracks.Count && ordinal != 0)
                throw new ArgumentOutOfRangeException(nameof(ordinal));
            Touch();
            if (ordinal == _audioOrdinal) return;
            _audioOrdinal = ordinal;
            InvalidateGeneration(clearCache: true);
        }
    }

    public Task<string> GetPlaylistAsync(CancellationToken ct = default)
    {
        Task<double[]> task;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Touch();
            task = _boundaryTask ??= LoadBoundariesAsync(_generationCancellation.Token);
        }
        return MakePlaylistAsync(task, ct);
    }

    private async Task<string> MakePlaylistAsync(Task<double[]> task, CancellationToken ct)
    {
        var boundaries = await task.WaitAsync(ct);
        var target = Math.Max(1, (int)Math.Ceiling(boundaries.Zip(boundaries.Skip(1), (a, b) => b - a).Max()));
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        sb.Append("#EXT-X-TARGETDURATION:").Append(target).Append('\n');
        sb.Append("#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n");
        for (var i = 0; i < boundaries.Length - 1; i++)
        {
            sb.Append("#EXTINF:").Append((boundaries[i + 1] - boundaries[i]).ToString("F6", Culture))
                .Append(",\nseg").Append(i.ToString("D5", Culture)).Append(".ts\n");
        }
        return sb.Append("#EXT-X-ENDLIST\n").ToString();
    }

    public async Task<string?> GetSegmentAsync(int index, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task? resume;
            lock (_sync)
            {
                if (_disposed) return null;
                if (_cached.ContainsKey(index) && File.Exists(SegPath(index))) { Touch(); return SegPath(index); }
                resume = _paused ? _resumeSignal.Task : null;
            }
            if (resume is null) break;
            await resume.WaitAsync(ct);
        }
        var boundaries = await GetBoundariesAsync(ct);
        if (index < 0 || index >= boundaries.Length - 1) return null;
        PendingWork work;
        while (true)
        {
            Task? waitForResume = null;
            lock (_sync)
            {
                if (_disposed) return null;
                Touch();
                var path = SegPath(index);
                if (_cached.ContainsKey(index) && File.Exists(path))
                {
                    _cached[index] = DateTimeOffset.UtcNow;
                    return path;
                }
                if (_paused)
                    waitForResume = _resumeSignal.Task;
                else
                {
                    if (!_pending.TryGetValue(index, out work!))
                    {
                        var generation = _generation;
                        work = new PendingWork(CancellationTokenSource.CreateLinkedTokenSource(_generationCancellation.Token));
                        _pending[index] = work;
                        // Publish before execution so synchronous completion cannot remove an unstored item.
                        work.Task = Task.Run(() => ProduceAsync(index, boundaries[index], boundaries[index + 1],
                            generation, work, work.Cancellation.Token));
                    }
                    work.Waiters++;
                    break;
                }
            }
            await waitForResume!.WaitAsync(ct);
        }
        try { return await work.Task.WaitAsync(ct); }
        finally
        {
            lock (_sync)
            {
                work.Waiters--;
                if (work.Waiters == 0 && !work.Task.IsCompleted)
                {
                    if (_pending.TryGetValue(index, out var current) && ReferenceEquals(current, work))
                        _pending.Remove(index);
                    try { work.Cancellation.Cancel(); }
                    catch (ObjectDisposedException) { /* work finished concurrently */ }
                }
            }
        }
    }

    private async Task<double[]> GetBoundariesAsync(CancellationToken ct)
    {
        Task<double[]> task;
        lock (_sync)
        {
            if (_disposed) return [];
            task = _boundaryTask ??= LoadBoundariesAsync(_generationCancellation.Token);
        }
        return await task.WaitAsync(ct);
    }

    private async Task<double[]> LoadBoundariesAsync(CancellationToken token)
    {
        double[] result;
        if (_plan.CopyVideo)
        {
            var keyframes = await ReadKeyframesAsync(token);
            if (keyframes.Count == 0)
                throw new InvalidOperationException("H.264 stream has no accessible keyframe index; refusing an inaccurate HLS playlist.");
            var first = keyframes[0];
            _sourceFirstKeyframe = first;
            TotalDuration = _videoEnd - first;
            var points = new List<double> { 0 };
            foreach (var pts in keyframes.Skip(1))
            {
                var at = pts - first;
                if (at >= points[^1] + SegmentSeconds && at < TotalDuration - 0.05)
                    points.Add(at);
            }
            points.Add(TotalDuration);
            result = points.ToArray();
        }
        else
        {
            // Force cuts on actual presentation timestamps, including VFR and fractional frame rates.
            // Scanning packets indexes the source without decoding or encoding the full movie.
            var frames = await ReadKeyframesAsync(token, keysOnly: false);
            if (frames.Count == 0) throw new InvalidOperationException("Video has no presentation timestamp index");
            _transcodeFirstPts = frames[0];
            TotalDuration = _videoEnd - frames[0];
            var points = new List<double> { 0 };
            var target = SegmentSeconds;
            foreach (var rawPts in frames)
            {
                var pts = rawPts - _transcodeFirstPts;
                if (pts + 0.000001 < target || pts >= TotalDuration - 0.05) continue;
                points.Add(pts);
                target += SegmentSeconds;
            }
            points.Add(TotalDuration);
            result = points.ToArray();
        }
        lock (_sync) { if (!_disposed) _boundaries = result; }
        return result;
    }

    private async Task<List<double>> ReadKeyframesAsync(CancellationToken ct, bool keysOnly = true)
    {
        var psi = new ProcessStartInfo(_ffprobePath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-show_packets",
                     "-show_entries", "packet=pts_time,duration_time,flags", "-of", "csv=p=0", _sourcePath })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffprobe could not start");
        using var registration = ct.Register(() => Kill(process));
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var keyframes = new List<double>();
        while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            var fields = line.Split(',', 3);
            if (fields.Length >= 3 &&
                double.TryParse(fields[0], NumberStyles.Float, Culture, out var pts) && double.IsFinite(pts))
            {
                if (double.TryParse(fields[1], NumberStyles.Float, Culture, out var duration) && duration > 0)
                    _videoEnd = Math.Max(_videoEnd, pts + duration);
                if (!keysOnly || fields[2].Contains('K')) keyframes.Add(pts);
            }
        }
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("ffprobe keyframe scan failed: " + await stderr);
        if (_videoEnd <= 0) throw new InvalidOperationException("Video packets lack durations; refusing an inaccurate VOD index");
        keyframes.Sort();
        return keyframes.Distinct().ToList();
    }

    private async Task<string?> ProduceAsync(int index, double start, double end, int generation,
        PendingWork work, CancellationToken token)
    {
        int epoch;
        try
        {
            await _encoderGate.WaitAsync(token);
            try
            {
                lock (_sync)
                {
                    if (_disposed || generation != _generation) return null;
                    if (_runTask is null || _runTask.IsCompleted || index < _runNext || index > _runNext + 2)
                    {
                        StopRun();
                        _runNext = index;
                        _demand = index;
                        _runCancellation = CancellationTokenSource.CreateLinkedTokenSource(_generationCancellation.Token);
                        var first = _runNext;
                        var cancellation = _runCancellation.Token;
                        _runTask = Task.Run(() => GuardedRunSegmentsAsync(first, generation, cancellation));
                    }
                    else _demand = Math.Max(_demand, index);
                    SetSuspended(_paused);
                    epoch = _runEpoch;
                }
            }
            finally { _encoderGate.Release(); }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (_disposed || generation != _generation || epoch != _runEpoch) return null;
                    if (_cached.ContainsKey(index)) return SegPath(index);
                    if (_runTask is { IsCompleted: true }) return null;
                }
                await Task.Delay(10, token);
            }
        }
        catch (OperationCanceledException) { return null; }
        finally
        {
            lock (_sync)
            {
                if (_pending.TryGetValue(index, out var current) && ReferenceEquals(current, work))
                    _pending.Remove(index);
                _demand = _pending.Where(p => p.Value.Waiters > 0).Select(p => p.Key).DefaultIfEmpty(-1).Max();
                SetSuspended(_paused || _runNext > _demand);
            }
            work.Cancellation.Dispose();
        }
    }

    private async Task GuardedRunSegmentsAsync(int first, int generation, CancellationToken token)
    {
        try { await RunSegmentsAsync(first, generation, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _log.LogError(ex, "FFmpeg media {Id} failed producing segment {Segment}", MediaFileId, first); }
    }

    private async Task RunSegmentsAsync(int first, int generation, CancellationToken token)
    {
        foreach (var profile in _plan.CopyVideo ? new[] { "copy" } : EncoderProfiles())
        {
            try
            {
                var runId = Guid.NewGuid().ToString("N");
                var output = Path.Combine(WorkingDirectory, $"g{generation}-{runId}-%05d.tmp.ts");
                var psi = new ProcessStartInfo(_ffmpegPath)
                {
                    RedirectStandardError = true, RedirectStandardOutput = true,
                    UseShellExecute = false, CreateNoWindow = true
                };
                _log.LogInformation("FFmpeg media {Id} starting encoder {Encoder}, audio {Audio}, requested segment {First}, generation {Generation}", MediaFileId, profile, _audioOrdinal, first, generation);
                var origin = _plan.CopyVideo ? await ReadSeekOriginAsync(first, token) : _boundaries![Math.Max(0, first - 1)];
                foreach (var arg in BuildArgs(first, output, profile, origin)) psi.ArgumentList.Add(arg);
                token.ThrowIfCancellationRequested();
                using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg could not start");
                lock (_sync)
                {
                    if (token.IsCancellationRequested || _disposed) { Kill(process); return; }
                    _activeProcess = process;
                    _suspended = false;
                    SetSuspended(_paused || _demand < first);
                }
                using var registration = token.Register(() => Kill(process));
                var stderr = ReadStderrTailAsync(process.StandardError);
                using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                var monitor = MonitorOutputSizeAsync(process, $"g{generation}-{runId}-*.tmp.ts", monitorCancellation.Token);
                var published = false;
                try
                {
                    while (await process.StandardOutput.ReadLineAsync(token) is { } line)
                    {
                        var fields = line.Split(',');
                        if (fields.Length < 3) continue;
                        var temp = Path.Combine(WorkingDirectory, fields[0].Trim('"'));
                        _log.LogDebug("FFmpeg media {Id} completed native segment {Csv}", MediaFileId, line);
                        var name = Path.GetFileName(temp);
                        var number = name.Split('-').Last().Split('.')[0];
                        if (!int.TryParse(number, out var index)) continue;
                        if (index >= first && index < _boundaries!.Length - 1)
                        {
                            var expectedStart = _boundaries[index] + (_plan.CopyVideo ? _sourceFirstKeyframe : 0);
                            var expectedEnd = _boundaries[index + 1] + (_plan.CopyVideo ? _sourceFirstKeyframe : 0);
                            if (!double.TryParse(fields[1], NumberStyles.Float, Culture, out var actualStart) ||
                                !double.TryParse(fields[2], NumberStyles.Float, Culture, out var actualEnd) ||
                                (index != 0 && Math.Abs(actualStart - expectedStart) > 0.1) ||
                                Math.Abs(actualEnd - expectedEnd) > 0.1)
                                throw new InvalidOperationException($"Native segment {index} does not match the VOD index: {line}; expected {expectedStart:F6}-{expectedEnd:F6}");
                        }
                        // FFmpeg writes the CSV before closing its segment file. On Windows, wait for
                        // exclusive access before publishing; otherwise File.Move can race the muxer.
                        while (File.Exists(temp))
                        {
                            token.ThrowIfCancellationRequested();
                            try { using var closed = File.Open(temp, FileMode.Open, FileAccess.Read, FileShare.None); break; }
                            catch (IOException) { await Task.Delay(5, token); }
                        }
                        lock (_sync)
                        {
                            if (_disposed || generation != _generation || token.IsCancellationRequested) return;
                            _runNext = Math.Max(first, index + 1);
                            if (index >= first && File.Exists(temp))
                            {
                                if (new FileInfo(temp).Length > MaxCachedBytes)
                                    throw new InvalidOperationException("Native segment exceeds the session cache byte limit");
                                File.Move(temp, SegPath(index), true);
                                _cached[index] = DateTimeOffset.UtcNow;
                                _selectedEncoder = profile;
                                TrimCache(index);
                                published = true;
                            }
                            else TryDelete(temp);
                            SetSuspended(_paused || _runNext > _demand);
                        }
                    }
                    await process.WaitForExitAsync(token);
                    var error = await stderr;
                    if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(error))
                        _log.LogWarning("FFmpeg media {Id} encoder {Encoder} exit {ExitCode}: {Error}",
                            MediaFileId, profile, process.ExitCode, error.Length > 4000 ? error[^4000..] : error);
                    if (process.ExitCode == 0 || published) return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                finally
                {
                    monitorCancellation.Cancel();
                    Kill(process);
                    try { await monitor; }
                    finally
                    {
                        // Cleanup must run even if the watchdog itself fails.
                        lock (_sync)
                        {
                            if (ReferenceEquals(_activeProcess, process)) { _activeProcess = null; _suspended = false; }
                        }
                        if (Directory.Exists(WorkingDirectory))
                            foreach (var file in Directory.EnumerateFiles(WorkingDirectory, $"g{generation}-{runId}-*.tmp.ts")) TryDelete(file);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogError(ex, "FFmpeg media {Id} requested segment {Segment}, encoder {Encoder} failed",
                    MediaFileId, first, profile);
                return;
            }
        }
    }

    private async Task MonitorOutputSizeAsync(Process process, string pattern, CancellationToken token)
    {
        try
        {
            while (!process.HasExited)
            {
                await Task.Delay(100, token);
                foreach (var path in Directory.EnumerateFiles(WorkingDirectory, pattern))
                {
                    long length;
                    try { length = new FileInfo(path).Length; }
                    catch (FileNotFoundException) { continue; } // CSV publisher moved the closed file.
                    catch (DirectoryNotFoundException) when (token.IsCancellationRequested || !Directory.Exists(WorkingDirectory)) { return; }
                    if (length <= MaxCachedBytes) continue;
                    _log.LogError("FFmpeg media {Id} exceeded the {Limit} byte limit for an incomplete segment", MediaFileId, MaxCachedBytes);
                    Kill(process);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested || !Directory.Exists(WorkingDirectory)) { }
    }

    private static async Task<string> ReadStderrTailAsync(StreamReader reader)
    {
        var tail = new StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            tail.Append(buffer, 0, count);
            if (tail.Length > 4000) tail.Remove(0, tail.Length - 4000);
        }
        return tail.ToString();
    }

    // Suspend only this session's child. No encoder or file output continues while paused.
    private void SetSuspended(bool suspend)
    {
        var process = _activeProcess;
        if (process is null || _suspended == suspend) return;
        try
        {
            if (process.HasExited) return;
            if (OperatingSystem.IsWindows())
            {
                var status = suspend ? NtSuspendProcess(process.Handle) : NtResumeProcess(process.Handle);
                if (status != 0) throw new InvalidOperationException($"Cannot control FFmpeg process: NTSTATUS {status:X}");
            }
            else if (OperatingSystem.IsLinux())
            {
                if (SendSignal(process.Id, suspend ? 19 : 18) != 0)
                    throw new InvalidOperationException("Cannot control FFmpeg process");
            }
            else throw new PlatformNotSupportedException("Bounded segment encoding requires process suspension");
            _suspended = suspend;
        }
        catch (InvalidOperationException) when (process.HasExited) { }
    }

    [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")] private static extern int NtResumeProcess(IntPtr process);
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)] private static extern int SendSignal(int pid, int signal);

    private void StopRun()
    {
        _runEpoch++;
        _runCancellation?.Cancel();
        Kill(_activeProcess);
        _activeProcess = null;
        _suspended = false;
        _runCancellation?.Dispose();
        _runCancellation = null;
    }

    private async Task<double> ReadSeekOriginAsync(int first, CancellationToken token)
    {
        var seek = Math.Max(0, _boundaries![Math.Max(0, first - 1)] + _sourceFirstKeyframe - 2);
        var psi = new ProcessStartInfo(_ffprobePath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-read_intervals", $"{seek.ToString("F6", Culture)}%+#1",
                     "-select_streams", "v:0", "-show_packets", "-show_entries", "packet=pts_time", "-of", "csv=p=0", _sourcePath })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        using var registration = token.Register(() => Kill(process));
        var output = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var line = (await output).Split('\n')[0].Split(',')[0];
        if (process.ExitCode != 0 || !double.TryParse(line, NumberStyles.Float, Culture, out var pts))
            throw new InvalidOperationException("Unable to determine native segment origin: " + await stderr);
        return pts;
    }

    private string[] EncoderProfiles()
    {
        // Hardware must be explicitly requested. Fallback is allowed only before any segment
        // has been published; later runs must preserve the cached stream's SPS/PPS configuration.
        if (_selectedEncoder is { } selected)
            return [selected];
        return _preferredEncoder switch
        {
            "h264_mf" => ["h264_mf", "libopenh264"],
            "h264_nvenc" or "h264_amf" or "h264_qsv" => [_preferredEncoder, "libopenh264"],
            "libopenh264" => ["libopenh264"],
            _ => [_preferredEncoder, "libopenh264"]
        };
    }

    private string BuildToneMappingFilter()
    {
        // Never reinterpret explicit color metadata as limited-range BT.2020 YUV.
        static string? Known(string? value) => string.IsNullOrWhiteSpace(value) || value == "unknown" ? null : value.ToLowerInvariant();
        var transfer = Known(_probe?.ColorTransfer) switch
        {
            "smpte2084" => "smpte2084", "arib-std-b67" => "arib-std-b67",
            var value => throw new NotSupportedException($"HDR transfer '{value}' is unsupported")
        };
        var primaries = Known(_probe?.ColorPrimaries) switch
        {
            null => "bt2020",
            "bt2020" or "bt709" or "smpte432" or "smpte431" or "smpte170m" or "smpte240m" or "bt470bg" or "bt470m" => Known(_probe?.ColorPrimaries)!,
            var value => throw new NotSupportedException($"HDR primaries '{value}' are unsupported")
        };
        var format = _probe?.PixelFormat?.ToLowerInvariant() ?? "";
        var rgb = format.StartsWith("gbr") || format.StartsWith("rgb") || format.StartsWith("bgr") || format.StartsWith("rgba") || format.StartsWith("bgra");
        var matrix = Known(_probe?.ColorSpace) switch
        {
            null => rgb ? "gbr" : "bt2020nc",
            "gbr" or "rgb" => "gbr",
            "bt2020nc" or "bt2020c" or "bt709" or "smpte170m" or "smpte240m" or "bt470bg" or "fcc" => Known(_probe?.ColorSpace)!,
            var value => throw new NotSupportedException($"HDR matrix '{value}' is unsupported")
        };
        if (rgb && matrix != "gbr") throw new NotSupportedException("RGB HDR pixels contradict the declared YUV matrix");
        var range = Known(_probe?.ColorRange) switch
        {
            null => rgb || format.StartsWith("yuvj") ? "full" : "limited",
            "tv" or "mpeg" or "limited" => "limited",
            "pc" or "jpeg" or "full" => "full",
            var value => throw new NotSupportedException($"HDR range '{value}' is unsupported")
        };
        if (rgb && range != "full") throw new NotSupportedException("Limited-range RGB HDR input is unsupported");
        return $"zscale=tin={transfer}:pin={primaries}:min={matrix}:rin={range}:t=linear:p={primaries}:m=gbr:r=full:npl=100," +
            "format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p";
    }

    private IEnumerable<string> BuildArgs(int first, string output, string encoder, double origin)
    {
        yield return "-hide_banner"; yield return "-loglevel"; yield return "warning";
        var timelineStart = _boundaries![Math.Max(0, first - 1)];
        var start = timelineStart + (_plan.CopyVideo ? _sourceFirstKeyframe : _transcodeFirstPts);
        yield return "-seek_timestamp"; yield return "1";
        yield return "-ss"; yield return Math.Max(0, start - 2).ToString("R", Culture);
        yield return "-readrate"; yield return "8";
        yield return "-i"; yield return _sourcePath;
        // Transcode seeks discard decoded preroll; streamcopy keeps a native unpublished prelude.
        // Native cuts below are relative to the first reference packet, while output retains the VOD timeline.
        if (!_plan.CopyVideo) { yield return "-ss"; yield return start.ToString("R", Culture); }
        yield return "-map"; yield return "0:v:0";
        if (_probe?.AudioTracks.Count is not 0)
        {
            yield return "-map"; yield return _probe is null ? $"0:a:{_audioOrdinal}?" : $"0:a:{_audioOrdinal}";
            var selectedAudio = _probe?.AudioTracks.ElementAtOrDefault(_audioOrdinal);
            var copyAudio = _plan.CopyAudio && (selectedAudio is null || selectedAudio.Codec is "aac" or "mp3");
            yield return "-c:a"; yield return copyAudio ? "copy" : "aac";
            if (!copyAudio) { yield return "-b:a"; yield return "256k"; yield return "-ac"; yield return "2"; }
        }
        else yield return "-an";
        yield return "-c:v"; yield return encoder;
        if (encoder != "copy")
        {
            var pixels = (_probe?.Width ?? 1920L) * (_probe?.Height ?? 1080L);
            var bitrate = pixels >= 3840L * 2160 ? "40M" : pixels >= 1920L * 1080 ? "20M" : "10M";
            yield return "-b:v"; yield return bitrate;
            yield return "-pix_fmt"; yield return "yuv420p";
            yield return "-fps_mode"; yield return "passthrough";
            yield return "-enc_time_base"; yield return "demux";
            if (_plan.RequiresToneMapping)
            {
                yield return "-vf";
                yield return BuildToneMappingFilter();
                yield return "-color_primaries"; yield return "bt709";
                yield return "-color_trc"; yield return "bt709";
                yield return "-colorspace"; yield return "bt709";
                yield return "-bsf:v"; yield return "h264_metadata=colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1:video_full_range_flag=0";
            }
            if (encoder == "h264_mf")
            {
                yield return "-hw_encoding"; yield return "true";
                yield return "-rate_control"; yield return "quality";
                yield return "-quality"; yield return "85";
            }
            else if (encoder == "libopenh264")
            {
                yield return "-rc_mode"; yield return "quality";
                yield return "-profile:v"; yield return "high";
            }
            yield return "-force_key_frames"; yield return string.Join(",", new[] { "0" }.Concat(_boundaries!.Skip(Math.Max(1, first)).SkipLast(1).Select(t => (t - timelineStart).ToString("F6", Culture))));
        }
        yield return "-copyts";
        yield return "-avoid_negative_ts"; yield return "disabled";
        yield return "-f"; yield return "segment";
        yield return "-segment_format"; yield return "mpegts";
        yield return "-segment_format_options"; yield return "mpegts_copyts=1";
        var cuts = _boundaries!.Skip(Math.Max(1, first)).SkipLast(1).Select(t => (t + (_plan.CopyVideo ? _sourceFirstKeyframe : 0) - origin).ToString("F6", Culture)).ToArray();
        if (cuts.Length > 0) { yield return "-segment_times"; yield return string.Join(",", cuts); }
        else { yield return "-segment_time"; yield return "864000"; }
        if (!_plan.CopyVideo) { yield return "-output_ts_offset"; yield return timelineStart.ToString("R", Culture); }
        yield return "-segment_time_delta"; yield return "0.001";
        yield return "-segment_start_number"; yield return Math.Max(0, first - 1).ToString(Culture);
        yield return "-segment_list"; yield return "pipe:1";
        yield return "-segment_list_type"; yield return "csv";
        yield return "-flush_packets"; yield return "1";
        yield return "-y"; yield return output;
    }

    private void TrimCache(int current)
    {
        long bytes = 0;
        foreach (var index in _cached.Keys.ToList())
        {
            var file = SegPath(index);
            if (!File.Exists(file)) _cached.Remove(index);
            else bytes += new FileInfo(file).Length;
        }
        foreach (var index in _cached.OrderBy(p => p.Value).Select(p => p.Key).ToList())
        {
            if (_cached.Count <= MaxCachedSegments && bytes <= MaxCachedBytes) break;
            if (index == current) continue;
            var file = SegPath(index);
            if (File.Exists(file)) { bytes -= new FileInfo(file).Length; TryDelete(file); }
            _cached.Remove(index);
        }
    }

    private void InvalidateGeneration(bool clearCache)
    {
        _generation++;
        _generationCancellation.Cancel();
        StopRun();
        _generationCancellation.Dispose();
        _generationCancellation = new CancellationTokenSource();
        _pending.Clear();
        if (_boundaryTask is { IsCompletedSuccessfully: false }) _boundaryTask = null;
        if (clearCache)
        {
            _cached.Clear();
            foreach (var file in Directory.EnumerateFiles(WorkingDirectory)) TryDelete(file);
        }
        else
        {
            foreach (var file in Directory.EnumerateFiles(WorkingDirectory, "g*.tmp.ts")) TryDelete(file);
        }
    }

    private string SegPath(int index) => Path.Combine(WorkingDirectory, $"seg{index:D5}.ts");
    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private static void Kill(Process? process)
    {
        if (process is null) return;
        try
        {
            // An owned Windows child can already report an exit code while a suspended
            // final teardown thread still holds its inherited working directory. Resume
            // before consulting HasExited, including cancellation and producer-finally paths.
            if (OperatingSystem.IsWindows())
            {
                try { NtResumeProcess(process.Handle); }
                catch (InvalidOperationException) { /* Handle is already closed. */ }
                catch (System.ComponentModel.Win32Exception) { /* Child is already unavailable. */ }
            }
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        Task[] pending;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _resumeSignal.TrySetResult();
            pending = _pending.Values.Select(p => (Task)p.Task).Concat(_runTask is null ? [] : new[] { _runTask }).ToArray();
            InvalidateGeneration(clearCache: true);
        }
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { }
        try { Directory.Delete(WorkingDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}


