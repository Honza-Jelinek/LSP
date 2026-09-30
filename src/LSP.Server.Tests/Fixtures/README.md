# Continuous HLS regression fixture

`h264-bframes-eac3.mkv` is a 25-second synthetic 160x90 test pattern at 24000/1001 fps, H.264 with two B-frames and a 143-frame GOP, and a 48 kHz EAC3 sine wave. There is no third-party media in this fixture. Runtime tests only decode/remux this committed file; they do not require NVENC.

Generation command (NVENC was used once on the developer machine):

```text
ffmpeg -f lavfi -i testsrc2=size=160x90:rate=24000/1001:duration=25 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=25 -c:v h264_nvenc -bf 2 -g 143 -b:v 180k -c:a eac3 -b:a 96k h264-bframes-eac3.mkv
```

The regression checks a first request that seeks to segment 2, adjacent video packet PTS and SHA-256 uniqueness, AAC packet continuity, pause with unchanged file sizes, cached reads during pause, and backward seek. Separate tests cover two audio tracks, nonzero source PTS, concurrent distant seeks, fractional/CFR/VFR transcode frame preservation, and synthetic PQ/HLG filter markers. HDR markers exercise the conversion contract and Rec709 SPS signaling; they are not mastered HDR material or a perceptual quality reference.

The optional real-episode regression runs only when the developer's episode path is available; the committed synthetic regression covers CI.
