package com.viora.nativeplayer.tv;

import android.app.Activity;
import android.app.Instrumentation;
import android.os.SystemClock;
import android.view.KeyEvent;
import android.view.ViewGroup;
import android.view.inspector.WindowInspector;
import android.widget.TextView;

import androidx.media3.common.C;
import androidx.media3.common.Player;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.ui.DefaultTrackNameProvider;
import androidx.media3.ui.PlayerView;
import androidx.media3.ui.R;

import java.security.MessageDigest;
import java.util.Base64;
import java.util.List;
import java.util.concurrent.Callable;
import java.util.concurrent.FutureTask;

/** Disposable TV emulator only. Observe Media3 selection and decoder output, not audible sound. */
@androidx.annotation.OptIn(markerClass = androidx.media3.common.util.UnstableApi.class)
final class AudioSwitchSmoke {
    private final Instrumentation runner;
    private final PlayerView video;
    private boolean sought;
    private String alternate;
    private String details;

    AudioSwitchSmoke(Instrumentation runner, PlayerView video) {
        this.runner = runner;
        this.video = video;
    }

    static byte[] decode(byte[] encoded) throws Exception {
        byte[] clip = Base64.getMimeDecoder().decode(encoded);
        var digest = new java.math.BigInteger(1, MessageDigest.getInstance("SHA-256").digest(clip));
        if (clip.length != 54_477 ||
                !digest.toString(16).equals("93ff293a2eaf059a96b4a1a8b620440165ba764ef898469360244476e5186a42")) {
            throw new IllegalStateException("Unexpected two-track fixture");
        }
        return clip;
    }

    void verify(boolean switchTrack) throws Exception {
        runner.runOnMainSync(() -> {
            // Do not let slow emulator input turn this into an end-of-clip test.
            video.getPlayer().setRepeatMode(Player.REPEAT_MODE_ONE);
            video.getPlayer().addListener(new Player.Listener() {
                @Override public void onPositionDiscontinuity(Player.PositionInfo oldPosition,
                        Player.PositionInfo newPosition, int reason) {
                    if (reason == Player.DISCONTINUITY_REASON_SEEK) sought = true;
                }
            });
        });
        awaitAudio("en", false);
        if (!switchTrack) return;

        // Enter the controls from the picture. Neither force focus nor call performClick.
        for (int i = 0; i < 4 && !ui(this::onGear); i++) press(KeyEvent.KEYCODE_DPAD_DOWN);
        if (!ui(this::onGear)) throw new IllegalStateException("D-pad did not reach Media3 Settings");
        press(KeyEvent.KEYCODE_DPAD_CENTER);
        choose(R.id.exo_main_text, video.getResources().getString(R.string.exo_track_selection_title_audio));
        choose(R.id.exo_text, alternate);
        awaitAudio("ja", true);
    }

    private boolean onGear() {
        var gear = video.findViewById(R.id.exo_settings);
        return gear != null && gear.isShown() && gear.isFocused();
    }

    private void press(int key) {
        runner.sendKeyDownUpSync(key);
        runner.waitForIdleSync();
    }

    // Media3 uses a focusable PopupWindow, not a child of the Activity's decor view.
    // Inspect only our process's focused menu. Follow labels rather than English or row numbers.
    private Integer direction(int labelId, String label) {
        for (var root : WindowInspector.getGlobalWindowViews()) {
            if (!root.hasWindowFocus()) continue;
            ViewGroup list = root.findViewById(R.id.exo_settings_listview);
            if (list == null || !list.isShown()) continue;
            int target = -1;
            int focus = -1;
            for (int i = 0; i < list.getChildCount(); i++) {
                var row = list.getChildAt(i);
                TextView text = row.findViewById(labelId);
                if (text != null && text.isShown() && label.contentEquals(text.getText())) target = i;
                if (row.hasFocus()) focus = i;
            }
            if (target >= 0) return Integer.compare(target, focus);
        }
        return null;
    }

    private void choose(int labelId, String label) throws Exception {
        long deadline = SystemClock.uptimeMillis() + 3_000;
        int moves = 0;
        do {
            Integer direction = ui(() -> direction(labelId, label));
            if (direction != null) {
                if (direction == 0) {
                    press(KeyEvent.KEYCODE_DPAD_CENTER);
                    return;
                }
                if (++moves > 4) break;
                press(direction < 0 ? KeyEvent.KEYCODE_DPAD_UP : KeyEvent.KEYCODE_DPAD_DOWN);
            }
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("Media3 menu did not focus " + label + "; moves=" + moves);
    }

    private static String language(String code) {
        if ("eng".equals(code)) return "en";
        if ("jpn".equals(code)) return "ja";
        return code;
    }

    private int output(String expected, boolean manual) {
        var player = (ExoPlayer) video.getPlayer();
        if (player == null || player.getPlayerError() != null || sought) {
            throw new IllegalStateException("Audio navigation lost playback or sought; seek=" + sought);
        }
        var overrides = player.getTrackSelectionParameters().overrides;
        boolean overridden = overrides.values().stream().anyMatch(o -> o.getType() == C.TRACK_TYPE_AUDIO);
        int supported = 0;
        int selected = 0;
        String active = null;
        boolean exactOverride = false;
        for (var group : player.getCurrentTracks().getGroups()) {
            if (group.getType() != C.TRACK_TYPE_AUDIO) continue;
            for (int i = 0; i < group.length; i++) {
                if (!group.isTrackSupported(i)) continue;
                supported++;
                var format = group.getTrackFormat(i);
                if ("ja".equals(language(format.language)) && alternate == null) {
                    alternate = new DefaultTrackNameProvider(video.getResources()).getTrackName(format);
                }
                if (!group.isTrackSelected(i)) continue;
                selected++;
                active = language(format.language);
                var override = overrides.get(group.getMediaTrackGroup());
                exactOverride = override != null && override.trackIndices.equals(List.of(i));
            }
        }
        var input = player.getAudioFormat();
        var counters = player.getAudioDecoderCounters();
        if (counters != null) counters.ensureUpdated();
        String decoder = input == null ? null : language(input.language);
        int rendered = counters == null ? -1 : counters.renderedOutputBufferCount;
        details = "supported=" + supported + " selected=" + selected + "/" + active +
                " override=" + overridden + " decoder=" + decoder + " rendered=" + rendered +
                " playing=" + player.isPlaying() + " windowFocus=" + video.hasWindowFocus();
        return supported == 2 && alternate != null && selected == 1 && expected.equals(active) &&
                overridden == manual && exactOverride == manual && expected.equals(decoder) &&
                video.hasWindowFocus() && video.isControllerFullyVisible() && player.isPlaying()
                ? rendered : -1;
    }

    private void awaitAudio(String language, boolean manual) throws Exception {
        long deadline = SystemClock.uptimeMillis() + 5_000;
        int previous = -1;
        do {
            int rendered = ui(() -> output(language, manual));
            if (previous >= 0 && rendered > previous) return;
            previous = rendered;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("Expected new decoder output in " + language + "; " + details);
    }

    void awaitExit(Activity activity) throws Exception {
        long deadline = SystemClock.uptimeMillis() + 4_000;
        do {
            if (ui(activity::isDestroyed)) return;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("Second Back did not close the audio playback activity");
    }

    private <T> T ui(Callable<T> read) throws Exception {
        var task = new FutureTask<>(read);
        runner.runOnMainSync(task);
        return task.get();
    }
}
