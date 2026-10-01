# Playback and FFmpeg

The planner chooses direct playback, video copy with container/audio conversion, or H.264/AAC conversion using live ffprobe metadata. Container and codec names alone do not prove browser decoding support: profile, pixel format, bit depth and HDR transfer characteristics also matter.

## Segment production

`TranscodeSession` builds a VOD time index from source presentation timestamps. A native FFmpeg segment muxer cuts a continuous run at those boundaries. The CSV completion record is checked against the index, and the file must be closed before it is published. Do not restore independent input seeks and AAC encoder launches for every segment: H.264 streamcopy preserves seek preroll while decoded audio discards it, causing video overlap and desynchronization on B-frame sources.

A distant seek starts with an unpublished preroll interval. Native cuts are relative to the actual first reference packet of that run. Nonzero input origins are handled explicitly; the source's format-level duration may include an origin offset and is not blindly used as playback length. Transcoding preserves source frame timestamps and forces keyframes at indexed boundaries rather than converting every file to a fixed frame rate.

The producer suspends its owned child once demand is satisfied, and immediately on pause. Windows uses process suspension; Linux uses SIGSTOP/SIGCONT. A suspended FFmpeg can remain visible in the process list with no increasing CPU time or output files. Leaving the player releases the session, kills the process and removes its directory. Tests exercised Windows; Linux runtime verification remains outstanding.

Completed cache entries are limited to 32 segments / 512 MiB. A completed segment exceeding that byte limit is refused. A watchdog checks unfinished segments every 100 ms and terminates the owned producer if one exceeds 512 MiB. Temporary output is additional storage, and can overshoot this threshold between checks. Input pacing and suspension bound production ahead of demand.

A VOD playlist preserves the continuous source timeline across native segments. Do not declare a discontinuity at every segment: repeated initialization in the browser reproduced short audio gaps even with continuous source packets. The video encoder is fixed after the first segment is published, so later fallback cannot mix codec configurations with already buffered data. Initial fallback remains available. Changing audio creates a fresh client session and invalidates the previous cache.

Seek/cache combinations can still require AAC frame trimming across different encoder runs. Raw packet overlap is not equivalent to silence on the browser timeline; account for SourceBuffer.timestampOffset and measure decoded audio. Do not assert independent segments without proving the required decoding independence. Validate seeking and cache mixing as well as uninterrupted playback.

## Compatibility and HDR

H.264 copy requires an accepted 8-bit 4:2:0 profile. Other video can be converted when the packaged FFmpeg can decode it. PQ/HLG requires explicit tone mapping and Rec709 signaling, including H.264 SPS metadata. Honor known input primaries, matrix and range; use defaults only when metadata is absent. HDR marker tests validate the conversion/signaling contract, not perceptual equivalence to mastered HDR content or Dolby Vision support.

Missing or inconsistent packet timing can prevent an accurate VOD index. Such input is rejected instead of served under invented segment durations. No claim of universal format support is made.

## Regression validation

Run server tests with the tested FFmpeg/ffprobe binaries available in `tools/ffmpeg/<rid>`. Several media tests return early when tools are absent; a green suite without these tools is not playback validation. The committed synthetic B-frame/EAC3 fixture requires no GPU at test runtime. The real-episode regression is additional local evidence and runs only where that media file is available.

Relevant coverage includes adjacent packet PTS/payload uniqueness, actual start/end versus VOD timing, AAC continuity, 29.97/60 fps and VFR frame preservation, nonzero input origin, audio replacement, shared cancellation, concurrent seeks, pause and disposal. Validate the real React/hls.js player through uninterrupted playback, initial resume, paused seek, cache mixing and leaving the player. Verify the local HLS worker is running. FFmpeg exit code 0 alone cannot prove valid segments.

Structured client diagnostics are bounded in memory and sent in small batches to the daily application log. They include nonfatal HLS error details, buffer, dropped frames, fragment load timing and separate audio/video PTS with signed drift. They do not send raw errors, media paths or URLs. Inspect the startup version/build stamp before attributing a report to current code. Zero dropped video frames alone does not prove uninterrupted audio.
