package com.viora.nativeplayer.tv;

import android.app.Instrumentation;
import android.net.Uri;
import android.os.SystemClock;
import androidx.media3.common.C;
import androidx.media3.common.MediaItem;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.Player;
import androidx.media3.common.TrackSelectionOverride;
import androidx.media3.common.text.CueGroup;
import androidx.media3.ui.PlayerView;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.atomic.AtomicReference;

/** Real local WebVTT cues on the activity's player; not an assertion about painted pixels. */
@androidx.annotation.OptIn(markerClass = androidx.media3.common.util.UnstableApi.class)
final class SubtitleSmoke {
    private final Instrumentation runner;
    private final PlayerView view;
    private final AtomicReference<String> cue = new AtomicReference<>("");

    SubtitleSmoke(Instrumentation runner, PlayerView view) {
        this.runner = runner;
        this.view = view;
    }

    static void verifyPolicy() {
        var rows = SubtitlePreferenceKt.subtitlePacket(List.of(
                new SubtitleRow("chi", "简体", true), new SubtitleRow("zh", "简体", false),
                new SubtitleRow("eng", "中英双语", false), new SubtitleRow("en", "English", false)));
        var core = RustCore.INSTANCE;
        if (core.pickSubtitle(0, rows) != 0 || core.pickSubtitle(1, rows) != 3 ||
                core.pickSubtitle(2, rows) != 0 || core.pickSubtitle(3, rows) != 5 ||
                core.pickSubtitle(4, rows) != 1 || core.pickSubtitle(1, new byte[]{1, 0}) != -1) {
            throw new IllegalStateException("Subtitle JNI ranking, no-match or invalid-input policy changed");
        }
    }

    static List<MediaItem.SubtitleConfiguration> writeCaptions(Path directory) throws Exception {
        return writeCaptions(directory, "00:00:00.480");
    }

    static List<MediaItem.SubtitleConfiguration> writeCaptions(Path directory, String end) throws Exception {
        var tracks = new ArrayList<MediaItem.SubtitleConfiguration>();
        for (String language : List.of("en", "zh-Hans", "zh-Hant")) {
            Path path = directory.resolve(language + ".vtt");
            String data = "WEBVTT\n\n00:00:00.000 --> " + end + "\nTV-" + language + "\n\n";
            Files.write(path, data.getBytes(StandardCharsets.UTF_8));
            tracks.add(new MediaItem.SubtitleConfiguration.Builder(Uri.fromFile(path.toFile()))
                    .setMimeType(MimeTypes.TEXT_VTT).setLanguage(language).setLabel(language)
                    .setId("fixture-" + language)
                    .setSelectionFlags(language.equals("en") ? C.SELECTION_FLAG_DEFAULT : 0).build());
        }
        return tracks;
    }

    void verify(List<MediaItem.SubtitleConfiguration> captions, boolean off) {
        // Start from the actual local video with no text tracks, then announce sidecars
        // for that same video. A premature one-shot choice would leave English selected.
        runner.runOnMainSync(() -> {
            var player = view.getPlayer();
            player.addListener(new Player.Listener() {
                @Override public void onCues(CueGroup group) {
                    for (var entry : group.cues) {
                        if (entry.text != null) cue.set(entry.text.toString());
                    }
                }
            });
            var item = player.getCurrentMediaItem().buildUpon().setSubtitleConfigurations(captions).build();
            player.setMediaItem(item);
            player.setRepeatMode(Player.REPEAT_MODE_ONE);
            player.prepare();
            player.play();
        });
        awaitSelection(off ? null : "zh-Hant");

        // Match Media3's controller operation. Track changes from a manual selection
        // must not reapply the saved preference, even when it was Off.
        cue.set("");
        runner.runOnMainSync(() -> {
            var player = view.getPlayer();
            for (var group : player.getCurrentTracks().getGroups()) {
                if (group.getType() != C.TRACK_TYPE_TEXT) continue;
                for (int i = 0; i < group.length; i++) {
                    if (!"en".equals(group.getTrackFormat(i).language)) continue;
                    player.setTrackSelectionParameters(player.getTrackSelectionParameters().buildUpon()
                            .setOverrideForType(new TrackSelectionOverride(group.getMediaTrackGroup(), i))
                            .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, false).build());
                    player.seekTo(0);
                    return;
                }
            }
        });
        awaitSelection("en");
    }

    private void awaitSelection(String expected) {
        var mismatch = new AtomicReference<String>();
        long deadline = SystemClock.uptimeMillis() + 5_000;
        do {
            runner.runOnMainSync(() -> {
                Player player = view.getPlayer();
                if (player == null || player.getPlayerError() != null) {
                    mismatch.set("player unavailable or failed");
                    return;
                }
                int count = 0;
                var selected = new ArrayList<String>();
                for (var group : player.getCurrentTracks().getGroups()) {
                    if (group.getType() != C.TRACK_TYPE_TEXT) continue;
                    for (int i = 0; i < group.length; i++) {
                        if (group.isTrackSupported(i)) count++;
                        if (group.isTrackSelected(i)) selected.add(group.getTrackFormat(i).language);
                    }
                }
                boolean disabled = player.getTrackSelectionParameters().disabledTrackTypes.contains(C.TRACK_TYPE_TEXT);
                boolean matches = expected == null
                        ? disabled && selected.isEmpty() && player.getCurrentCues().cues.isEmpty()
                        : !disabled && selected.size() == 1 && expected.equalsIgnoreCase(selected.get(0))
                                && ("TV-" + expected).equals(cue.get());
                mismatch.set(count == 3 && matches && player.isPlaying() && player.getCurrentPosition() >= 75
                        ? null : "supported=" + count + " selected=" + selected + " off=" + disabled + " cue=" + cue.get());
            });
            if (mismatch.get() == null) return;
            SystemClock.sleep(30);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("Expected subtitle " + expected + "; " + mismatch.get());
    }
}
