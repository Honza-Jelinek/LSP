using System.Diagnostics;
using System.Globalization;
using LSP.Server.Media;
using Microsoft.Extensions.Logging.Abstractions;

namespace LSP.Server.Tests;

[Collection("Encoder working-directory lifecycle")]
public sealed class TranscodeSessionTests
{
    private static readonly string? ToolDirectory = FindTools();

    [Fact]
    public async Task Copy_video_uses_true_keyframe_intervals_and_preserves_frames()
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "input.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=320x180:rate=24:duration=13", "-f", "lavfi", "-i",
                "sine=frequency=440:sample_rate=48000:duration=13", "-c:v", "libopenh264",
                "-b:v", "2M", "-g", "300", "-force_key_frames", "0,1.3,5.2,9.7",
                "-c:a", "aac", "-b:a", "128k", "-y", input);
            var probe = await Probe(input);
            using var session = new TranscodeSession(1, input,
                new PlaybackPlan(PlaybackMode.Hls, true, true), 13,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "h264_mf", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var playlist = await session.GetPlaylistAsync();
            Assert.Contains("#EXTINF:5.208000", playlist);
            Assert.Contains("#EXTINF:4.500000", playlist);
            Assert.Equal(3, session.TotalSegments);
            var sourceHashes = await FrameHashes(input);
            // Request out of order, including a gap between cached intervals.
            var files = new string?[session.TotalSegments];
            foreach (var i in new[] { 2, 0, 1 })
            {
                files[i] = await session.GetSegmentAsync(i);
                Assert.NotNull(files[i]);
            }
            var segmentHashes = new List<string>();
            foreach (var file in files) segmentHashes.AddRange(await FrameHashes(file!));
            Assert.Equal(sourceHashes, segmentHashes);
            await AssertContinuousAudio(files!);
            Assert.NotNull(await session.GetSegmentAsync(2));
            Assert.NotNull(await session.GetSegmentAsync(0));
            Assert.Null(await session.GetSegmentAsync(3));
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Silent_video_and_software_fallback_produce_segments_on_demand()
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "silent.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=320x180:rate=24:duration=5", "-c:v", "mpeg4", "-q:v", "5", "-an", "-y", input);
            var probe = await Probe(input);
            Assert.Empty(probe.AudioTracks);
            using var session = new TranscodeSession(2, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false), 5,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "unavailable_encoder", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var playlist = await session.GetPlaylistAsync();
            Assert.Contains("#EXTINF:4.000000", playlist);
            Assert.Contains("#EXTINF:0.999000", playlist);
            session.PauseEncoding(true);
            Assert.Empty(Directory.EnumerateFiles(session.WorkingDirectory));
            var held = session.GetSegmentAsync(1);
            await Task.Delay(50);
            Assert.False(held.IsCompleted);
            session.PauseEncoding(false);
            var file = await held;
            Assert.NotNull(file);
            Assert.True(new FileInfo(file).Length > 0);
            Assert.Single(Directory.EnumerateFiles(session.WorkingDirectory, "seg*.ts"));
            Assert.DoesNotContain("audio", await RunCapture("ffprobe", "-v", "error", "-show_entries",
                "stream=codec_type", "-of", "default=nw=1", file));
            session.Dispose();
            session.Dispose();
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Short_silent_eof_dispose_releases_the_inherited_working_directory()
    {
        if (!OperatingSystem.IsWindows() || ToolDirectory is null) return;
        var originalDirectory = Environment.CurrentDirectory;
        var root = NewDir();
        try
        {
            var input = Path.Combine(root, "short-silent.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=160x90:rate=24:duration=0.5", "-c:v", "mpeg4", "-q:v", "5", "-an", "-y", input);
            var probe = await Probe(input);
            // Exercise the final CSV/EOF edge repeatedly. The encoder inherits this directory;
            // deleting it tests real kernel resource release, including an exit-code-0 teardown.
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var inherited = Path.Combine(root, "child-cwd-" + attempt);
                Directory.CreateDirectory(inherited);
                Environment.CurrentDirectory = inherited;
                try
                {
                    using var session = new TranscodeSession(89, input,
                        new PlaybackPlan(PlaybackMode.Hls, false, false), probe.DurationSeconds!.Value,
                        Path.Combine(inherited, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                        probe, Tool("ffprobe"));
                    var file = await session.GetSegmentAsync(0);
                    Assert.NotNull(file);
                    Assert.NotEmpty(await PacketTimes(file!, "v:0"));
                    session.PauseEncoding(true);
                    session.Dispose();
                    Assert.False(Directory.Exists(session.WorkingDirectory));
                }
                finally { Environment.CurrentDirectory = originalDirectory; }
                Directory.Delete(inherited, recursive: true);
                Assert.False(Directory.Exists(inherited));
            }
        }
        finally { Environment.CurrentDirectory = originalDirectory; TryDelete(root); }
    }

    [Theory]
    [InlineData(1920, 1080, 1.0)]
    [InlineData(3840, 2160, 0.5)]
    public async Task Media_foundation_hardware_profile_has_a_working_software_fallback(int width, int height, double duration)
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "motion.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                $"testsrc2=size={width}x{height}:rate=24:duration={duration.ToString(CultureInfo.InvariantCulture)}",
                "-c:v", "mpeg4", "-q:v", "3", "-an", "-y", input);
            var probe = await Probe(input);
            using var session = new TranscodeSession(3, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false), duration,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "h264_mf", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var file = await session.GetSegmentAsync(0);
            Assert.NotNull(file);
            var result = await Probe(file);
            Assert.Equal("h264", result.VideoCodec);
            Assert.Empty(result.AudioTracks);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Dispose_waits_for_active_encoder_and_cancels_pending_segment()
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "long-motion.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=3840x2160:rate=24:duration=4", "-c:v", "mpeg4", "-q:v", "5", "-an", "-y", input);
            var session = new TranscodeSession(4, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false), 4,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                await Probe(input), Tool("ffprobe"));
            var pending = session.GetSegmentAsync(0);
            var field = typeof(TranscodeSession).GetField("_activeProcess",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Process? active = null;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && active is null)
            {
                active = (Process?)field.GetValue(session);
                if (active is null) await Task.Delay(5);
            }
            Assert.NotNull(active);
            var pid = active.Id;
            session.Dispose();
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
            Assert.Null(await pending);
            Assert.False(Directory.Exists(session.WorkingDirectory));
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Canceling_one_of_two_waiters_keeps_shared_segment_generation()
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "shared.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=1920x1080:rate=24:duration=4", "-c:v", "mpeg4", "-q:v", "5", "-an", "-y", input);
            using var session = new TranscodeSession(5, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false), 4,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                await Probe(input), Tool("ffprobe"));
            using var canceled = new CancellationTokenSource();
            var first = session.GetSegmentAsync(0, canceled.Token);
            var second = session.GetSegmentAsync(0);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            var file = await second;
            Assert.NotNull(file);
            Assert.True(new FileInfo(file).Length > 0);
            Assert.Single(Directory.EnumerateFiles(session.WorkingDirectory, "seg*.ts"));
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Dispose_releases_segment_request_waiting_for_resume()
    {
        var dir = NewDir();
        try
        {
            var session = new TranscodeSession(7, "unused.mkv",
                new PlaybackPlan(PlaybackMode.Hls, false, false), 4,
                Path.Combine(dir, "segments"), "unused-ffmpeg", "libopenh264", NullLogger.Instance);
            session.PauseEncoding(true);
            var held = session.GetSegmentAsync(0);
            Assert.False(held.IsCompleted);
            session.Dispose();
            Assert.Null(await held);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Transcoded_video_and_audio_have_continuous_timestamps_across_segments()
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "source.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=320x180:rate=24:duration=8", "-f", "lavfi", "-i",
                "sine=frequency=440:sample_rate=48000:duration=8", "-c:v", "mpeg4", "-q:v", "4",
                "-c:a", "aac", "-b:a", "128k", "-y", input);
            using var session = new TranscodeSession(6, input,
                new PlaybackPlan(PlaybackMode.Hls, false, true), 8,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                await Probe(input), Tool("ffprobe"));
            var files = new[] { await session.GetSegmentAsync(0), await session.GetSegmentAsync(1) };
            Assert.All(files, file => Assert.NotNull(file));
            await AssertContinuousAudio(files!);
            var video0 = await PacketTimes(files[0]!, "v:0");
            var video1 = await PacketTimes(files[1]!, "v:0");
            Assert.InRange(video1[0] - video0[^1], 0, 0.1);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Bframes_with_eac3_have_unique_video_packets_and_continuous_aac_after_seek()
    {
        if (ToolDirectory is null) return;
        var input = Path.Combine(AppContext.BaseDirectory, "Fixtures", "h264-bframes-eac3.mkv");
        var dir = NewDir();
        try
        {
            var probe = await Probe(input);
            using var session = new TranscodeSession(81, input,
                new PlaybackPlan(PlaybackMode.Hls, true, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var playlist = await session.GetPlaylistAsync();
            Assert.DoesNotContain("#EXT-X-DISCONTINUITY", playlist);
            Assert.DoesNotContain("#EXT-X-INDEPENDENT-SEGMENTS", playlist);
            // First request seeks: the unpublished native prelude must absorb demuxer preroll.
            var files = new[] { await session.GetSegmentAsync(2), await session.GetSegmentAsync(3) };
            Assert.All(files, file => Assert.NotNull(file));
            var first = await PacketTimes(files[0]!, "v:0");
            var second = await PacketTimes(files[1]!, "v:0");
            Assert.Empty(first.Intersect(second));
            Assert.Empty((await PacketHashes(files[0]!, "v:0")).Intersect(await PacketHashes(files[1]!, "v:0")));
            var boundaries = playlist.Split('\n').Where(l => l.StartsWith("#EXTINF:"))
                .Select(l => double.Parse(l[8..].TrimEnd(','), CultureInfo.InvariantCulture)).ToArray();
            Assert.InRange(first[0] - boundaries.Take(2).Sum(), -0.01, 0.1);
            await AssertContinuousAudio(files);
            session.PauseEncoding(true);
            var before = Directory.EnumerateFiles(session.WorkingDirectory).ToDictionary(f => f, f => new FileInfo(f).Length);
            await Task.Delay(200);
            Assert.All(before, f => Assert.Equal(f.Value, new FileInfo(f.Key).Length));
            Assert.Equal(files[0], await session.GetSegmentAsync(2));
            session.PauseEncoding(false);
            Assert.NotNull(await session.GetSegmentAsync(0));
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Restarted_encoder_and_cached_segments_keep_one_audio_timeline()
    {
        if (ToolDirectory is null) return;
        var input = Path.Combine(AppContext.BaseDirectory, "Fixtures", "h264-bframes-eac3.mkv");
        var dir = NewDir();
        try
        {
            var probe = await Probe(input);
            using var session = new TranscodeSession(90, input,
                new PlaybackPlan(PlaybackMode.Hls, true, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var playlist = await session.GetPlaylistAsync();
            Assert.DoesNotContain("#EXT-X-DISCONTINUITY", playlist);
            var snapshots = new Dictionary<int, string>();
            // Retain immutable copies: generation from another position must not hide a seam
            // by overwriting an earlier cache file before the packet-level comparison.
            foreach (var index in new[] { 2, 3, 0, 1, 4 })
            {
                var file = await session.GetSegmentAsync(index);
                Assert.NotNull(file);
                var snapshot = Path.Combine(dir, $"snapshot-{index}.ts");
                File.Copy(file!, snapshot);
                snapshots[index] = snapshot;
            }
            Assert.Equal(playlist, await session.GetPlaylistAsync());
            var previousEnd = (double?)null;
            foreach (var file in snapshots.OrderBy(p => p.Key).Select(p => p.Value))
            {
                var times = await PacketTimes(file, "a:0");
                Assert.NotEmpty(times);
                if (previousEnd is { } end)
                {
                    // This fixture has two video B-frames at 24000/1001 fps. A restart can
                    // change AAC packet assignment around the muxer's video reorder boundary.
                    // Bound raw overlap rather than claiming bit-exact audio across restarts;
                    // browser PCM checks establish how hls.js handles the cached seam.
                    var overlapBound = 2.0 * 1001 / 24000 + 1024.0 / 48000;
                    Assert.InRange(times[0] - end, -overlapBound, 1024.0 / 48000 + 0.0001);
                }
                previousEnd = times[^1] + 1024.0 / 48000;
            }
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Fallback_before_publication_preserves_video_config_across_restarts()
    {
        if (ToolDirectory is null) return;
        var input = Path.Combine(AppContext.BaseDirectory, "Fixtures", "h264-bframes-eac3.mkv");
        var dir = NewDir();
        try
        {
            var probe = await Probe(input);
            using var session = new TranscodeSession(91, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "unavailable_encoder", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var initial = await session.GetSegmentAsync(0);
            Assert.NotNull(initial);
            var config = await RunCapture("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_streams",
                "-show_data_hash", "sha256", "-show_entries", "stream=codec_name,profile,width,height,pix_fmt,extradata_hash",
                "-of", "json", initial!);
            var restarted = await session.GetSegmentAsync(4);
            Assert.NotNull(restarted);
            var restartedConfig = await RunCapture("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_streams",
                "-show_data_hash", "sha256", "-show_entries", "stream=codec_name,profile,width,height,pix_fmt,extradata_hash",
                "-of", "json", restarted!);
            Assert.Equal(config, restartedConfig);
            Assert.DoesNotContain("#EXT-X-DISCONTINUITY", await session.GetPlaylistAsync());
        }
        finally { TryDelete(dir); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(19)]
    [InlineData(100)]
    public async Task Real_bframe_eac3_episode_first_request_has_no_preroll_overlap(int index)
    {
        if (ToolDirectory is null) return;
        const string input = "E:/_Filmy/Mr.Robot/Season 3/Mr_ Robot_S03E08_eps3_7_dont-delete-me_ko.mkv";
        if (!File.Exists(input)) return;
        var dir = NewDir();
        try
        {
            var probe = await Probe(input);
            using var session = new TranscodeSession(82, input,
                new PlaybackPlan(PlaybackMode.Hls, true, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                probe, Tool("ffprobe"));
            session.SetAudio(1);
            var playlist = await session.GetPlaylistAsync();
            var files = new[] { await session.GetSegmentAsync(index), await session.GetSegmentAsync(index + 1) };
            Assert.All(files, file => Assert.NotNull(file));
            var first = await PacketTimes(files[0]!, "v:0");
            var second = await PacketTimes(files[1]!, "v:0");
            Assert.Empty(first.Intersect(second));
            Assert.Empty((await PacketHashes(files[0]!, "v:0")).Intersect(await PacketHashes(files[1]!, "v:0")));
            var boundaries = playlist.Split('\n').Where(l => l.StartsWith("#EXTINF:"))
                .Select(l => double.Parse(l[8..].TrimEnd(','), CultureInfo.InvariantCulture)).ToArray();
            Assert.InRange(first[0] - boundaries.Take(index).Sum(), -0.001, 0.001);
            Assert.InRange(first.Max() - boundaries.Take(index + 1).Sum(), -0.1, 0.001);
            Assert.InRange((await PacketTimes(files[0]!, "a:0"))[0] - first[0], -0.1, 0.1);
            await AssertContinuousAudio(files);
        }
        finally { TryDelete(dir); }
    }

    [Theory]
    [InlineData("30000/1001", false)]
    [InlineData("60", false)]
    [InlineData("60", true)]
    public async Task Transcode_preserves_source_frames_and_native_boundaries(string rate, bool variable)
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "motion.mkv");
            var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                $"testsrc2=size=160x90:rate={rate}:duration=9" };
            if (variable) arguments.AddRange(["-vf", "select='if(lt(t,5),not(mod(n,2)),not(mod(n,3)))'"]);
            arguments.AddRange(["-fps_mode", "passthrough", "-c:v", "ffv1", "-an", "-y", input]);
            await Run("ffmpeg", arguments.ToArray());
            var probe = await Probe(input);
            using var session = new TranscodeSession(83, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var durations = (await session.GetPlaylistAsync()).Split('\n').Where(l => l.StartsWith("#EXTINF:"))
                .Select(l => double.Parse(l[8..].TrimEnd(','), CultureInfo.InvariantCulture)).ToArray();
            var count = 0;
            var offset = 0.0;
            for (var index = 0; index < session.TotalSegments; index++)
            {
                var file = await session.GetSegmentAsync(index);
                Assert.NotNull(file);
                var times = await PacketTimes(file!, "v:0");
                Assert.InRange(times[0] - offset, -0.001, 0.001);
                count += (await FrameHashes(file!)).Count;
                offset += durations[index];
            }
            Assert.Equal((await FrameHashes(input)).Count, count);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Concurrent_distant_seeks_finish_without_leaving_a_stranded_request()
    {
        if (ToolDirectory is null) return;
        var input = Path.Combine(AppContext.BaseDirectory, "Fixtures", "h264-bframes-eac3.mkv");
        var dir = NewDir();
        try
        {
            var probe = await Probe(input);
            using var session = new TranscodeSession(84, input,
                new PlaybackPlan(PlaybackMode.Hls, true, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                probe, Tool("ffprobe"));
            await session.GetPlaylistAsync();
            var left = session.GetSegmentAsync(0);
            var right = session.GetSegmentAsync(4);
            await Task.WhenAll(left, right).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await left is not null || await right is not null);
            Assert.NotNull(await session.GetSegmentAsync(0));
        }
        finally { TryDelete(dir); }
    }

    [Theory]
    [InlineData("smpte2084", "bt2020", null, null, "yuv420p10le")]
    [InlineData("arib-std-b67", "bt2020", null, null, "yuv420p10le")]
    [InlineData("smpte2084", "smpte432", "bt2020nc", "pc", "yuv420p10le")]
    [InlineData("arib-std-b67", "smpte432", null, null, "gbrp10le")]
    public async Task Synthetic_hdr_markers_tone_map_to_tagged_rec709(string transfer, string primaries,
        string? matrix, string? range, string pixelFormat)
    {
        if (ToolDirectory is null) return;
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "marker.mkv");
            // A synthetic 10-bit marker tests the filter contract; it is not a mastered HDR movie.
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=160x90:rate=24:duration=1", "-vf", range == "pc" ? "scale=in_range=tv:out_range=pc" : "null", "-pix_fmt", pixelFormat, "-c:v", "ffv1",
                "-color_primaries", primaries, "-color_trc", transfer, "-colorspace", matrix ?? "bt2020nc", "-color_range", range ?? "tv", "-an", "-y", input);
            var probe = (await Probe(input)) with { ColorTransfer = transfer, ColorPrimaries = primaries, ColorSpace = matrix, ColorRange = range };
            Assert.True(probe.IsHdr);
            using var session = new TranscodeSession(85, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false) { RequiresToneMapping = true },
                probe.DurationSeconds!.Value, Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264",
                NullLogger.Instance, probe, Tool("ffprobe"));
            var file = await session.GetSegmentAsync(0);
            Assert.NotNull(file);
            var output = await Probe(file!);
            Assert.Equal("bt709", output.ColorPrimaries);
            Assert.Equal("bt709", output.ColorTransfer);
            Assert.Equal("yuv420p", output.PixelFormat);
            Assert.False(output.IsHdr);
            Assert.Equal(24, (await FrameHashes(file!)).Count);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Copy_seek_with_nonzero_source_pts_matches_native_segment_start()
    {
        if (ToolDirectory is null) return;
        var original = Path.Combine(AppContext.BaseDirectory, "Fixtures", "h264-bframes-eac3.mkv");
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "shifted.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-itsoffset", "7", "-i", original,
                "-map", "0", "-c", "copy", "-copyts", "-avoid_negative_ts", "disabled", "-y", input);
            var probe = await Probe(input);
            using var session = new TranscodeSession(86, input,
                new PlaybackPlan(PlaybackMode.Hls, true, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                probe, Tool("ffprobe"));
            var durations = (await session.GetPlaylistAsync()).Split('\n').Where(l => l.StartsWith("#EXTINF:"))
                .Select(l => double.Parse(l[8..].TrimEnd(','), CultureInfo.InvariantCulture)).ToArray();
            Assert.InRange(durations.Sum(), 25, 25.1);
            var first = await session.GetSegmentAsync(2);
            Assert.NotNull(first);
            Assert.InRange((await PacketTimes(first!, "v:0"))[0] - durations.Take(2).Sum() - 7, -0.001, 0.001);
            Assert.NotNull(await session.GetSegmentAsync(session.TotalSegments - 1));
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task Changing_audio_invalidates_cache_and_preserves_video_timeline()
    {
        if (ToolDirectory is null) return;
        var original = Path.Combine(AppContext.BaseDirectory, "Fixtures", "h264-bframes-eac3.mkv");
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, "two-audio.mkv");
            await Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-i", original, "-f", "lavfi", "-i",
                "sine=frequency=880:sample_rate=48000:duration=25", "-map", "0:v", "-map", "0:a", "-map", "1:a",
                "-c:v", "copy", "-c:a", "eac3", "-b:a", "96k", "-shortest", "-y", input);
            var probe = await Probe(input);
            Assert.Equal(2, probe.AudioTracks.Count);
            using var session = new TranscodeSession(87, input,
                new PlaybackPlan(PlaybackMode.Hls, true, false), probe.DurationSeconds!.Value,
                Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264", NullLogger.Instance,
                probe, Tool("ffprobe"));
            await session.GetPlaylistAsync();
            var file = await session.GetSegmentAsync(2);
            Assert.NotNull(file);
            var before = await PacketTimes(file!, "v:0");
            var audioBefore = await PacketHashes(file!, "a:0");
            session.SetAudio(1);
            Assert.Empty(Directory.EnumerateFiles(session.WorkingDirectory, "seg*.ts"));
            file = await session.GetSegmentAsync(2);
            Assert.NotNull(file);
            Assert.Equal(before, await PacketTimes(file!, "v:0"));
            Assert.NotEqual(audioBefore, await PacketHashes(file!, "a:0"));
        }
        finally { TryDelete(dir); }
    }

    private static async Task<List<string>> PacketHashes(string path, string stream)
    {
        var output = await RunCapture("ffprobe", "-v", "error", "-select_streams", stream,
            "-show_packets", "-show_data_hash", "sha256", "-show_entries", "packet=pts_time,data_hash", "-of", "json", path);
        using var json = System.Text.Json.JsonDocument.Parse(output);
        return json.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => p.GetProperty("pts_time").GetString() + ":" + p.GetProperty("data_hash").GetString()).ToList();
    }

    [Fact]
    public async Task Unsupported_explicit_hdr_metadata_fails_with_encoder_and_media_diagnostics()
    {
        if (ToolDirectory is null) return;
        var input = Path.Combine(AppContext.BaseDirectory, "Fixtures", "h264-bframes-eac3.mkv");
        var dir = NewDir();
        try
        {
            var probe = (await Probe(input)) with
            {
                ColorTransfer = "smpte2084", ColorPrimaries = "smpte432", ColorSpace = "unsupported-matrix"
            };
            var logger = new RecordingLogger();
            using var session = new TranscodeSession(88, input,
                new PlaybackPlan(PlaybackMode.Hls, false, false) { RequiresToneMapping = true },
                probe.DurationSeconds!.Value, Path.Combine(dir, "segments"), Tool("ffmpeg"), "libopenh264",
                logger, probe, Tool("ffprobe"));
            Assert.Null(await session.GetSegmentAsync(0));
            Assert.Contains(logger.Errors, line => line.Contains("media 88") && line.Contains("segment 0") &&
                line.Contains("libopenh264") && line.Contains("unsupported-matrix"));
        }
        finally { TryDelete(dir); }
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (level >= Microsoft.Extensions.Logging.LogLevel.Warning)
                Errors.Add(formatter(state, exception) + " " + exception?.Message);
        }
    }

    private static async Task<MediaProbe> Probe(string path)
    {
        var json = await RunCapture("ffprobe", "-v", "quiet", "-print_format", "json",
            "-show_format", "-show_streams", path);
        return FfprobeService.ParseProbeJson(json);
    }

    private static async Task<List<string>> FrameHashes(string path)
    {
        var output = await RunCapture("ffmpeg", "-hide_banner", "-loglevel", "error", "-i", path,
            "-map", "0:v:0", "-f", "framemd5", "-");
        return output.Split('\n').Where(line => !line.StartsWith('#') && line.Contains(','))
            .Select(line => line.Split(',')[^1].Trim()).ToList();
    }

    private static async Task AssertContinuousAudio(string?[] files)
    {
        double? previousEnd = null;
        foreach (var file in files)
        {
            var times = await PacketTimes(file!, "a:0");
            Assert.NotEmpty(times);
            if (previousEnd is { } end) Assert.InRange(times[0] - end, -0.002, 0.002);
            previousEnd = times[^1] + 1024.0 / 48000;
        }
    }

    private static async Task<List<double>> PacketTimes(string path, string stream)
    {
        var output = await RunCapture("ffprobe", "-v", "error", "-select_streams", stream,
            "-show_packets", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path);
        return output.Split('\n').Select(line => line.Split(',')[0].Trim())
            .Where(line => double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            .Select(line => double.Parse(line, CultureInfo.InvariantCulture)).ToList();
    }

    private static string NewDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "lsp-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
    private static void TryDelete(string path) { try { Directory.Delete(path, true); } catch (IOException) { } }
    private static string Tool(string name) => Path.Combine(ToolDirectory!, OperatingSystem.IsWindows() ? name + ".exe" : name);
    private static Task Run(string name, params string[] args) => RunCapture(name, args);
    private static async Task<string> RunCapture(string name, params string[] args)
    {
        var psi = new ProcessStartInfo(Tool(name)) { RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
        return await stdout;
    }
    private static string? FindTools()
    {
        var rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tools", "ffmpeg", rid);
            if (File.Exists(Path.Combine(path, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))) return path;
        }
        return null;
    }
}



// Environment.CurrentDirectory is process-wide, so the EOF resource test must not
// overlap other test collections while its FFmpeg children inherit a temporary cwd.
[CollectionDefinition("Encoder working-directory lifecycle", DisableParallelization = true)]
public sealed class EncoderWorkingDirectoryLifecycleCollection { }

