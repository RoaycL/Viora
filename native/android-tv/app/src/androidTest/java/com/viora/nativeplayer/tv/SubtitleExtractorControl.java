package com.viora.nativeplayer.tv;

import android.app.Instrumentation;
import androidx.annotation.Nullable;
import androidx.media3.common.C;
import androidx.media3.common.DataReader;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.util.ParsableByteArray;
import androidx.media3.extractor.DefaultExtractorInput;
import androidx.media3.extractor.Extractor;
import androidx.media3.extractor.ExtractorOutput;
import androidx.media3.extractor.PositionHolder;
import androidx.media3.extractor.SeekMap;
import androidx.media3.extractor.TrackOutput;
import androidx.media3.extractor.text.CueDecoder;
import androidx.media3.extractor.text.SubtitleExtractor;
import androidx.media3.extractor.text.webvtt.WebvttParser;
import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.nio.file.Files;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;

/** Standalone extractor control, not a player, rendering or keyboard C result. */
@androidx.annotation.OptIn(markerClass = androidx.media3.common.util.UnstableApi.class)
final class SubtitleExtractorControl {
    private static final long CUE_END_US = 9_000_000L;
    private static final byte[] FIXTURE_SHA = new byte[] {
        (byte) 0xe2, 0x79, (byte) 0xa3, 0x6d, (byte) 0xc4, 0x35, 0x22, (byte) 0x8a,
        0x35, (byte) 0xab, 0x1b, (byte) 0xb9, (byte) 0xd7, 0x5f, 0x58, 0x1c,
        (byte) 0xae, (byte) 0xa1, 0x09, (byte) 0x88, (byte) 0xa9, 0x25, (byte) 0xe9, (byte) 0xd5,
        (byte) 0xb2, 0x3c, 0x37, (byte) 0xd8, (byte) 0xa9, 0x68, 0x6a, 0x0e
    };

    static void run(Instrumentation runner) throws Exception {
        var dir = Files.createTempDirectory(runner.getTargetContext().getFilesDir().toPath(), "viora-extractor-control-");
        try {
            var english = SubtitleSmoke.writeCaptions(dir, "00:00:09.000").get(0);
            var fixture = dir.resolve("en.vtt");
            check(Files.size(fixture) == 45, "unexpected synthetic fixture size");
            var bytes = Files.readAllBytes(fixture);
            check(MessageDigest.isEqual(MessageDigest.getInstance("SHA-256").digest(bytes), FIXTURE_SHA),
                    "synthetic subtitle fixture changed");
            var raw = new Format.Builder().setSampleMimeType(MimeTypes.TEXT_VTT).setId(english.id)
                    .setLanguage(english.language).setSelectionFlags(english.selectionFlags).build();
            verify(bytes, null);
            verify(bytes, raw);
        } finally {
            Files.deleteIfExists(dir.resolve("en.vtt"));
            Files.deleteIfExists(dir.resolve("zh-Hans.vtt"));
            Files.deleteIfExists(dir.resolve("zh-Hant.vtt"));
            Files.deleteIfExists(dir);
        }
    }

    private static void verify(byte[] bytes, @Nullable Format raw) throws IOException {
        var source = new ByteArrayInputStream(bytes);
        var input = new DefaultExtractorInput(source::read, 0, bytes.length);
        var extractor = new SubtitleExtractor(new WebvttParser(), raw);
        var output = new Capture();
        try {
            extractor.init(output);
            if (raw == null) {
                check(output.maps.isEmpty() && output.format == null && output.endTracks == 0,
                        "null-format arm unexpectedly provided extractor initialization metadata");
            } else {
                check(output.maps.equals(List.of(C.TIME_UNSET)) && output.endTracks == 1 &&
                                output.format != null && raw.id.equals(output.format.id) &&
                                MimeTypes.APPLICATION_MEDIA3_CUES.equals(output.format.sampleMimeType) &&
                                MimeTypes.TEXT_VTT.equals(output.format.codecs),
                        "raw-format arm did not initialize a seekable unknown-duration cue track");
            }
            int result = Extractor.RESULT_CONTINUE;
            var position = new PositionHolder();
            for (int n = 0; n < 8 && result == Extractor.RESULT_CONTINUE; n++) {
                result = extractor.read(input, position);
            }
            check(result == Extractor.RESULT_END_OF_INPUT && input.getPosition() == bytes.length &&
                            output.tracks == 1 && output.sampleCount == 1 &&
                            output.durationSignals.equals(List.of(CUE_END_US)),
                    "extractor did not emit the exact single cue and duration signal in both arms");
            check(output.maps.equals(raw == null ? List.of() : List.of(C.TIME_UNSET, CUE_END_US)),
                    "real seek-map duration update did not differ between null and raw format arms");
        } finally {
            extractor.release();
        }
    }

    private static final class Capture implements ExtractorOutput, TrackOutput {
        final List<Long> maps = new ArrayList<>();
        final List<Long> durationSignals = new ArrayList<>();
        Format format;
        byte[] sample;
        int tracks;
        int endTracks;
        int sampleCount;

        @Override public TrackOutput track(int id, int type) {
            check(++tracks == 1 && id == SubtitleExtractor.TRACK_ID && type == C.TRACK_TYPE_TEXT,
                    "unexpected synthetic extractor track");
            return this;
        }
        @Override public void endTracks() { ++endTracks; }
        @Override public void seekMap(SeekMap map) {
            check(maps.size() < 2 && map.isSeekable(), "unexpected synthetic seek map");
            maps.add(map.getDurationUs()); // snapshot: IndexSeekMap is mutated in place
        }
        @Override public void format(Format format) {
            check(this.format == null, "unexpected second synthetic format");
            this.format = format;
        }
        @Override public void durationUs(long us) {
            check(durationSignals.isEmpty(), "unexpected duplicate synthetic duration signal");
            durationSignals.add(us);
        }
        @Override public int sampleData(DataReader reader, int length, boolean allowEnd, int part) {
            throw new IllegalStateException("unexpected reader path for the fixed subtitle sample");
        }
        @Override public void sampleData(ParsableByteArray data, int length, int part) {
            check(sample == null && length > 0 && length <= 4096 && part == SAMPLE_DATA_PART_MAIN,
                    "unexpected synthetic sample data");
            sample = new byte[length];
            data.readBytes(sample, 0, length);
        }
        @Override public void sampleMetadata(long timeUs, int flags, int size, int offset, @Nullable CryptoData crypto) {
            check(++sampleCount == 1 && timeUs == 0 && sample != null && size == sample.length &&
                            offset == 0 && crypto == null && flags == C.BUFFER_FLAG_KEY_FRAME,
                    "unexpected synthetic sample metadata");
            var decoded = new CueDecoder().decode(timeUs, sample, 0, sample.length);
            check(decoded.startTimeUs == 0 && decoded.endTimeUs == CUE_END_US && decoded.cues.size() == 1 &&
                            decoded.cues.get(0).text != null && "TV-en".contentEquals(decoded.cues.get(0).text),
                    "Media3 did not decode the expected synthetic timed cue");
        }
    }

    private static void check(boolean ok, String message) {
        if (!ok) throw new IllegalStateException(message);
    }
}
