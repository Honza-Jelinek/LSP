using LSP.Server.Api;

namespace LSP.Server.Tests;

public sealed class PlaybackDiagnosticsTests
{
    private static PlaybackDiagnosticEvent ValidEvent => new(1500, "hls-error", 120, 5,
        "bufferStalledError", 2, 19, 45, false);

    [Fact]
    public void Accepts_bounded_structured_playback_trace()
    {
        Assert.True(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent])));
        Assert.True(PlaybackDiagnosticsEndpoints.IsValid(new([])));
    }

    [Fact]
    public void Rejects_oversized_or_missing_batch()
    {
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new(null)));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new(
            Enumerable.Repeat(ValidEvent, PlaybackDiagnosticsEndpoints.MaxEvents + 1).ToArray())));
    }

    [Theory]
    [InlineData("C:\\Users\\honzi\\movie.mkv")]
    [InlineData("https://host/video?token=secret")]
    [InlineData("error\nforged log line")]
    [InlineData("")]
    public void Rejects_raw_messages_paths_and_urls(string details)
    {
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { Details = details }])));
    }

    [Fact]
    public void Rejects_invalid_timing_and_counters()
    {
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { Position = double.NaN }])));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { BufferAhead = double.PositiveInfinity }])));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { LoadMs = -1 }])));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { DroppedFrames = -1 }])));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { Event = new string('x', 81) }])));
    }

    [Fact]
    public void Preserves_signed_audio_timing_and_distinguishes_tracks()
    {
        Assert.True(PlaybackDiagnosticsEndpoints.IsValid(new([
            ValidEvent with { Track = "audio", Start = -0.021, End = 5, Drift = -0.064 },
            ValidEvent with { Track = "video", Start = 0, End = 5, Drift = 0 }
        ])));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { Track = "file:///secret" }])));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { Start = double.NaN }])));
        Assert.False(PlaybackDiagnosticsEndpoints.IsValid(new([ValidEvent with { Drift = double.NegativeInfinity }])));
    }
}
