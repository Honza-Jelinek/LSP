using LSP.Server.Media;

namespace LSP.Server.Tests;

public sealed class PlaybackCapabilitiesTests
{
    private static MediaProbe H264(string profile = "High", string pixelFormat = "yuv420p", int? depth = 8) =>
        new("mov,mp4", "h264", "aac", 10, 1920, 1080, [], [])
        { VideoProfile = profile, PixelFormat = pixelFormat, VideoBitDepth = depth };

    [Fact]
    public void Probe_reads_video_capabilities_and_hdr_metadata()
    {
        var probe = FfprobeService.ParseProbeJson("""
            {"streams":[{"codec_type":"video","codec_name":"h264","profile":"High 10",
            "pix_fmt":"yuv420p10le","bits_per_raw_sample":"10","color_transfer":"smpte2084",
            "color_primaries":"bt2020","color_space":"bt2020nc","color_range":"pc","width":1920,"height":1080}]}
            """);
        Assert.Equal("High 10", probe.VideoProfile);
        Assert.Equal("yuv420p10le", probe.PixelFormat);
        Assert.Equal(10, probe.VideoBitDepth);
        Assert.Equal("smpte2084", probe.ColorTransfer);
        Assert.Equal("bt2020", probe.ColorPrimaries);
        Assert.Equal("bt2020nc", probe.ColorSpace);
        Assert.Equal("pc", probe.ColorRange);
        Assert.True(probe.IsHdr);
    }

    [Theory]
    [InlineData("Baseline")]
    [InlineData("Constrained Baseline")]
    [InlineData("Main")]
    [InlineData("High")]
    public void Supported_h264_is_direct_or_remuxed(string profile)
    {
        Assert.Equal(PlaybackMode.Direct, StreamingPlanner.Plan(".mp4", H264(profile)).Mode);
        var remux = StreamingPlanner.Plan(".mkv", H264(profile));
        Assert.Equal(PlaybackMode.Hls, remux.Mode);
        Assert.True(remux.CopyVideo);
    }

    [Theory]
    [InlineData("High 10", "yuv420p10le", 10)]
    [InlineData("High 4:2:2", "yuv422p", 8)]
    [InlineData("High 4:4:4 Predictive", "yuv444p", 8)]
    [InlineData("High", "yuv420p", 10)]
    public void Unsupported_h264_cannot_be_copied(string profile, string format, int depth)
    {
        var plan = StreamingPlanner.Plan(".mp4", H264(profile, format, depth));
        Assert.True(plan.NeedsVideoTranscode);
        Assert.True(plan.CopyAudio);
    }

    [Fact]
    public void Missing_metadata_is_conservative_but_live_probe_restores_copy()
    {
        var legacy = new MediaProbe("mp4", "h264", "aac", 10, 1920, 1080, [], []);
        Assert.True(StreamingPlanner.Plan(".mp4", legacy).NeedsVideoTranscode);
        var live = FfprobeService.ParseProbeJson("""
            {"streams":[{"codec_type":"video","codec_name":"h264","profile":"High","pix_fmt":"yuv420p"},
            {"codec_type":"audio","codec_name":"aac"}]}
            """);
        Assert.Equal(8, live.VideoBitDepth);
        Assert.Equal(PlaybackMode.Direct, StreamingPlanner.Plan(".mp4", live).Mode);
    }

    [Theory]
    [InlineData("smpte2084", "bt2020")]
    [InlineData("arib-std-b67", null)]
    public void Hdr_requires_explicit_color_conversion(string? transfer, string? primaries)
    {
        var probe = H264() with { ColorTransfer = transfer, ColorPrimaries = primaries };
        var plan = StreamingPlanner.Plan(".mp4", probe);
        Assert.True(plan.NeedsVideoTranscode);
        Assert.True(plan.RequiresToneMapping);
    }

    [Fact]
    public void Selected_audio_changes_plan_without_losing_video_metadata()
    {
        var selected = H264() with { AudioCodec = "dts" };
        var plan = StreamingPlanner.Plan(".mp4", selected);
        Assert.True(plan.CopyVideo);
        Assert.True(plan.NeedsAudioTranscode);
        Assert.Equal("High", selected.VideoProfile);
    }

    [Fact]
    public void Wide_gamut_primaries_alone_do_not_identify_hdr()
    {
        Assert.False((H264() with { ColorPrimaries = "bt2020", ColorTransfer = "bt709" }).IsHdr);
    }

    [Fact]
    public void Mp4_with_webm_codecs_is_transcoded_for_hls()
    {
        var probe = H264() with { VideoCodec = "vp9", VideoProfile = "Profile 0", AudioCodec = "opus" };
        Assert.Equal(PlaybackMode.Direct, StreamingPlanner.Plan(".webm", probe).Mode);
        var mp4 = StreamingPlanner.Plan(".mp4", probe);
        Assert.True(mp4.NeedsVideoTranscode);
        Assert.True(mp4.NeedsAudioTranscode);
    }
}
