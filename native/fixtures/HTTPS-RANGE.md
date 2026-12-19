# HTTPS Range transport fixture
`https-range-sample.mp4.gz.b64` is test-only, synthetic media: an 8-second 640×360@12 H.264/yuv420p clip with mono AAC. The uncompressed MP4 is 847742 bytes, SHA-256 `89b0337447d4cc322e6bc0debf18370a2856cbaa79fddab2ae4415c8b6dcb005`. Test code bounds decompression, verifies exact bytes, and never includes this file in platform app packages. Its length exceeds the older 256 KiB full-response fixture limit. Authenticated Range tests use a fixture-only strong ETag and compare selected bytes against the pinned sample; they do not test either native decoder or a production service.

The sample was made offline with FFmpeg: a 0.25-second `testsrc2` pattern (640×360 at 12 Hz, libx264 Baseline, CRF 29, all-intra, single thread), looped for 8 seconds without re-encoding, with 440 Hz mono AAC and MP4 faststart, then gzip and Base64. No source footage or real server data. The checked-in bytes are pinned; different encoder versions need not reproduce the digest.

## Windows FrameProbe seek witness

Only the headless `--https-range-decoder` step uses the sibling `https-decoder-seek-sample.mp4.gz.b64`. The 847,742-byte sample is smaller than a single admitted WinRT exact read and may be entirely prefetched before a seek, so it remains transport-only here. The seek fixture is a 96-second 640×360@12 all-intra H.264 Constrained Baseline MP4, first 48 seconds blue and later red, with silent mono AAC and front-loaded `moov`. Uncompressed size: 48,045,781 bytes; SHA-256: `29912a4b615d20329ab31158daafe0c106a24e964842ef86e133de74d7ea009b`. Its 4 Mb/s CBR filler keeps native read-ahead for a few seconds far away from the 72-second seek; the filler compresses well in Git.

Reproduction (different encoders may yield different bytes and packet offsets):

```sh
ffmpeg -f lavfi -i 'color=c=blue:s=640x360:r=12:d=48' \
  -f lavfi -i 'color=c=red:s=640x360:r=12:d=48' -f lavfi -i 'anullsrc=r=48000:cl=mono' \
  -filter_complex '[0:v][1:v]concat=n=2:v=1:a=0[v]' -map '[v]' -map 2:a -t 96 \
  -c:v libx264 -profile:v baseline -pix_fmt yuv420p -threads:v 1 -g 1 \
  -b:v 4M -minrate 4M -maxrate 4M -bufsize 1M -x264-params 'nal-hrd=cbr:force-cfr=1' \
  -c:a aac -b:a 32k -movflags +faststart seek.mp4
ffprobe -v error -select_streams v:0 -show_entries packet=pts_time,pos,size,flags -of csv=p=0 seek.mp4
gzip -cn -9 seek.mp4 | base64 -w 76 > https-decoder-seek-sample.mp4.gz.b64
```

The packet witness array in `HttpsDecoderProbe.cs` contains the complete video packets whose presentation timestamps are within 72 s ±250 ms (71.75 through 72.25 s, at about 36 MB). The probe needs a blue D3D11 frame, an actual MediaPlayer seek in that interval, a red frame, and all bytes of at least one mapped video packet verified over authenticated TLS after arming. A pre-arm range (including its possible exact-read tail) disqualifies any touching packet. It is not success if only cached, in-flight pre-arm, partial, or unassociated bytes appear. No retry or fallback if evidence is missing. This verifies a synthetic native decoder and transport, not physical display/audio, live media servers, or production packaging.
