# Continuous HLS regression fixture

`h264-bframes-eac3.mkv` is a 25-second synthetic 160x90 test pattern at 24000/1001 fps, H.264 with two B-frames and a 143-frame GOP, and a 48 kHz EAC3 sine wave. There is no third-party media in this fixture. Runtime tests only decode/remux this committed file; they do not require NVENC.

Generation command (NVENC was used once on the developer machine):

```text
ffmpeg -f lavfi -i testsrc2=size=160x90:rate=24000/1001:duration=25 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=25 -c:v h264_nvenc -bf 2 -g 143 -b:v 180k -c:a eac3 -b:a 96k h264-bframes-eac3.mkv
```

The regression checks a first request that seeks to segment 2, adjacent video packet PTS and SHA-256 uniqueness, AAC packet continuity, pause with unchanged file sizes, cached reads during pause, and backward seek. Separate tests cover two audio tracks, nonzero source PTS, concurrent distant seeks, fractional/CFR/VFR transcode frame preservation, and synthetic PQ/HLG filter markers. HDR markers exercise the conversion contract and Rec709 SPS signaling; they are not mastered HDR material or a perceptual quality reference.

The optional real-episode regression runs only when the developer's episode path is available; the committed synthetic regression covers CI.

Supported scope and limits: source video packets must expose finite PTS and positive durations; otherwise indexing fails explicitly instead of creating guessed EXTINF entries. HDR conversion uses supported explicit primaries/matrix/range and rejects unsupported declarations. Missing PQ/HLG YUV metadata defaults to BT.2020 non-constant luminance and limited range; RGB formats default to RGB/full range. PQ/HLG synthetic tests include P3, full-range YUV, and RGB markers, but do not validate arbitrary mastered HDR footage. Published cache and individual segments are capped at 512 MiB; a 100 ms watchdog also stops a child writing an oversized incomplete native segment, so transient overshoot may include output written within that sampling interval. Linux process suspension is implemented with SIGSTOP/SIGCONT but was not exercised on this Windows development host.
