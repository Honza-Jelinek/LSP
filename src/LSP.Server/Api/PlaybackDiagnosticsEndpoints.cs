using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LSP.Server.Api;

public sealed record PlaybackDiagnosticEvent(double AtMs, string Event, double Position, double BufferAhead,
    string? Details = null, int? DroppedFrames = null, int? Fragment = null, double? LoadMs = null,
    bool? Fatal = null, string? Track = null, double? Start = null, double? End = null, double? Drift = null);

public sealed record PlaybackDiagnosticBatch(IReadOnlyList<PlaybackDiagnosticEvent>? Events);

/// <summary>Small structured playback traces; never accepts file paths, URLs or raw error messages.</summary>
public static class PlaybackDiagnosticsEndpoints
{
    public const int MaxEvents = 30;

    public static void MapPlaybackDiagnosticsEndpoints(this WebApplication app)
    {
        app.MapPost("/api/stream/{id:int}/diagnostics", (int id, Guid? session,
            PlaybackDiagnosticBatch batch, ILoggerFactory logs) =>
        {
            if (id <= 0 || !IsValid(batch)) return Results.BadRequest();
            if (batch.Events!.Count > 0)
                logs.CreateLogger("LSP.Playback").LogInformation(
                    "Playback media {Id} session {Session}: {Events}", id, session,
                    JsonSerializer.Serialize(batch.Events));
            return Results.NoContent();
        });
    }

    public static bool IsValid(PlaybackDiagnosticBatch batch) => batch.Events is { Count: <= MaxEvents } events
        && events.All(e => e is not null && IsToken(e.Event) && (e.Details is null || IsToken(e.Details))
            && IsFiniteNonnegative(e.AtMs) && IsFiniteNonnegative(e.Position) && IsFiniteNonnegative(e.BufferAhead)
            && (e.LoadMs is null || IsFiniteNonnegative(e.LoadMs.Value))
            && (e.DroppedFrames is null or >= 0) && (e.Fragment is null or >= 0)
            && e.Track is null or "audio" or "video"
            && (e.Start is null || double.IsFinite(e.Start.Value))
            && (e.End is null || double.IsFinite(e.End.Value))
            && (e.Drift is null || double.IsFinite(e.Drift.Value)));

    private static bool IsFiniteNonnegative(double number) => double.IsFinite(number) && number >= 0;
    private static bool IsToken(string? token) => token is { Length: > 0 and <= 80 }
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');
}
