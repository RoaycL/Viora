package com.viora.nativeplayer.tv;

import android.app.Activity;
import android.app.Instrumentation;
import android.os.Handler;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.ViewGroup;
import android.view.inspector.WindowInspector;
import android.widget.TextView;

import androidx.media3.common.C;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.Player;
import androidx.media3.common.TrackGroup;
import androidx.media3.common.TrackSelectionOverride;
import androidx.media3.common.TrackSelectionParameters;
import androidx.media3.common.Tracks;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.ui.DefaultTrackNameProvider;
import androidx.media3.ui.PlayerView;
import androidx.media3.ui.R;

import java.security.MessageDigest;
import java.util.Base64;
import java.util.List;
import java.util.concurrent.Callable;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicReference;

/** Disposable TV emulator only. Observe Media3 selection and decoder output, not audible sound. */
@androidx.annotation.OptIn(markerClass = androidx.media3.common.util.UnstableApi.class)
final class AudioSwitchSmoke {
    private final Instrumentation runner;
    private final Activity owner;
    private final PlayerView video;
    private boolean sought;
    private int internalPositionChanges;
    private long lastInternalPositionDeltaMs;
    private String alternate;
    private String details;

    AudioSwitchSmoke(Instrumentation runner, Activity owner, PlayerView video) {
        this.runner = runner;
        this.owner = owner;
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

    void verify(boolean switchTrack, StringBuilder boundaryTrace) throws Exception {
        runner.runOnMainSync(() -> {
            // Do not let slow emulator input turn this into an end-of-clip test.
            video.getPlayer().setRepeatMode(Player.REPEAT_MODE_ONE);
            video.getPlayer().addListener(new Player.Listener() {
                @Override public void onPositionDiscontinuity(Player.PositionInfo oldPosition,
                        Player.PositionInfo newPosition, int reason) {
                    if (reason == Player.DISCONTINUITY_REASON_SEEK) sought = true;
                    if (reason == Player.DISCONTINUITY_REASON_INTERNAL) {
                        internalPositionChanges = Math.min(99, internalPositionChanges + 1);
                        lastInternalPositionDeltaMs = boundedDrift(newPosition.positionMs - oldPosition.positionMs);
                    }
                }
            });
        });
        awaitAudio("en", false);
        if (!switchTrack) return;
        verifyShortcutTrackPolicy();
        verifyKeyboardShortcut(boundaryTrace);

        // Enter the controls from the picture. Neither force focus nor call performClick.
        for (int i = 0; i < 4 && !ui(this::onGear); i++) press(KeyEvent.KEYCODE_DPAD_DOWN);
        if (!ui(this::onGear)) throw new IllegalStateException("D-pad did not reach Media3 Settings");
        var beforeControls = ui(() -> video.getPlayer().getTrackSelectionParameters());
        pressKeyboardA();
        if (!ui(this::onGear) || !ui(() -> beforeControls.equals(video.getPlayer().getTrackSelectionParameters()))) {
            throw new IllegalStateException("A stole the focused Media3 control");
        }
        press(KeyEvent.KEYCODE_DPAD_CENTER);
        pressKeyboardA();
        if (!ui(() -> beforeControls.equals(video.getPlayer().getTrackSelectionParameters()))) {
            throw new IllegalStateException("A stole the Media3 settings popup");
        }
        choose(R.id.exo_main_text, video.getResources().getString(R.string.exo_track_selection_title_audio));
        choose(R.id.exo_text, alternate);
        awaitAudio("ja", true);
    }

    private static void verifyShortcutTrackPolicy() {
        var a = new Format.Builder().setId("a").setSampleMimeType(MimeTypes.AUDIO_AAC).build();
        var b = a.buildUpon().setId("unsupported").build();
        var c = a.buildUpon().setId("c").build();
        var mediaGroup = new TrackGroup("synthetic-audio", a, b, c);
        var group = new Tracks.Group(mediaGroup, false,
                new int[]{C.FORMAT_HANDLED, C.FORMAT_UNSUPPORTED_SUBTYPE, C.FORMAT_HANDLED},
                new boolean[]{true, false, false});
        var tracks = new Tracks(List.of(group));
        var defaults = TrackSelectionParameters.DEFAULT;
        var next = AudioTrackShortcutKt.nextAudioTrackOverride(tracks, a, defaults);
        if (next == null || next.mediaTrackGroup != mediaGroup || !next.trackIndices.equals(List.of(2))) {
            throw new IllegalStateException("Unsupported audio was not skipped");
        }
        var one = new Tracks.Group(mediaGroup, false,
                new int[]{C.FORMAT_HANDLED, C.FORMAT_UNSUPPORTED_SUBTYPE, C.FORMAT_UNSUPPORTED_SUBTYPE},
                new boolean[]{true, false, false});
        if (AudioTrackShortcutKt.nextAudioTrackOverride(new Tracks(List.of(one)), a, defaults) != null) {
            throw new IllegalStateException("A replaced the default when there was no alternative track");
        }
        var exact = defaults.buildUpon().setOverrideForType(new TrackSelectionOverride(mediaGroup, 2)).build();
        var afterPending = AudioTrackShortcutKt.nextAudioTrackOverride(tracks, a, exact);
        if (afterPending == null || !afterPending.trackIndices.equals(List.of(0))) {
            throw new IllegalStateException("A ignored the exact pending audio choice while the renderer was stale");
        }
        var stale = new TrackGroup("different-audio-group", a, b, c);
        for (var ignored : List.of(
                exact.buildUpon().setTrackTypeDisabled(C.TRACK_TYPE_AUDIO, true).build(),
                defaults.buildUpon().setOverrideForType(new TrackSelectionOverride(stale, 2)).build(),
                defaults.buildUpon().setOverrideForType(new TrackSelectionOverride(mediaGroup, 1)).build(),
                defaults.buildUpon().setOverrideForType(new TrackSelectionOverride(mediaGroup, List.of(0, 2))).build())) {
            var effective = AudioTrackShortcutKt.nextAudioTrackOverride(tracks, a, ignored);
            if (effective == null || !effective.trackIndices.equals(List.of(2))) {
                throw new IllegalStateException("Invalid or disabled audio override displaced the effective track");
            }
        }
    }

    private void verifyKeyboardShortcut(StringBuilder boundaryTrace) throws Exception {
        var player = (ExoPlayer) ui(video::getPlayer);
        long deadline = SystemClock.uptimeMillis() + 4_000;
        while (ui(player::getCurrentPosition) < 250 && SystemClock.uptimeMillis() < deadline) {
            SystemClock.sleep(30);
        }
        runner.runOnMainSync(player::pause);
        final long pausedAt;
        if (boundaryTrace == null) {
            pausedAt = ui(player::getCurrentPosition);
        } else {
            var pauseAcknowledged = new CountDownLatch(1);
            long immediatePause = ui(() -> {
                // Sample in the original next UI turn, before posting our bookkeeping fence.
                long immediate = player.getCurrentPosition();
                boundaryTrace.append("pauseRequestedMs=").append(boundedFixturePosition(immediate));
                postPlaybackBoundary(player, pauseAcknowledged);
                return immediate;
            });
            awaitPlaybackBoundary(pauseAcknowledged, "pause");
            pausedAt = ui(() -> {
                long position = player.getCurrentPosition();
                boundaryTrace.append("; pauseAckMs=").append(boundedFixturePosition(position))
                        .append(" pauseAckDeltaMs=").append(boundedDrift(position - immediatePause));
                captureBoundary(boundaryTrace, "pauseAck", player, position);
                return position;
            });
        }
        if (pausedAt < 250 || !ui(video::isFocused) || !ui(owner::hasWindowFocus)) {
            throw new IllegalStateException("A test needs the focused TV picture at a nonzero paused position");
        }
        var before = ui(player::getTrackSelectionParameters);
        runner.runOnMainSync(() -> {
            long down = SystemClock.uptimeMillis();
            // Exact app dispatch, independent of any emulator policy for synthetic modified chords.
            owner.dispatchKeyEvent(keyA(down, KeyEvent.ACTION_UP, 0, 0, 0));
            owner.dispatchKeyEvent(keyA(down, KeyEvent.ACTION_DOWN, 1, 0, 0));
            owner.dispatchKeyEvent(keyA(down, KeyEvent.ACTION_DOWN, 0, KeyEvent.META_CTRL_ON, 0));
            owner.dispatchKeyEvent(keyA(down, KeyEvent.ACTION_DOWN, 0, KeyEvent.META_SHIFT_ON, 0));
            owner.dispatchKeyEvent(keyA(down, KeyEvent.ACTION_DOWN, 0, 0, KeyEvent.FLAG_CANCELED));
            owner.dispatchKeyEvent(keyA(down, KeyEvent.ACTION_DOWN, 0, 0, KeyEvent.FLAG_SOFT_KEYBOARD));
            owner.dispatchKeyEvent(keyA(down, KeyEvent.ACTION_DOWN, 0, 0, KeyEvent.FLAG_FALLBACK));
            owner.dispatchKeyEvent(new KeyEvent(down, SystemClock.uptimeMillis(), KeyEvent.ACTION_DOWN,
                    KeyEvent.KEYCODE_A, 0, 0, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0,
                    InputDevice.SOURCE_GAMEPAD));
        });
        if (!ui(() -> before.equals(player.getTrackSelectionParameters()))) {
            throw new IllegalStateException("A repeat, release, modifier, fallback or non-keyboard input changed audio");
        }
        var beforeA = new AtomicReference<>("unavailable");
        var pairProcessed = boundaryTrace == null ? null : new CountDownLatch(1);
        if (!ui(() -> {
            // Two separate presses, no player callback or main-loop turn between them.
            long first = SystemClock.uptimeMillis() - 1;
            boolean acceptedFirst = owner.dispatchKeyEvent(keyA(first, KeyEvent.ACTION_DOWN, 0, 0, 0));
            owner.dispatchKeyEvent(keyA(first, KeyEvent.ACTION_UP, 0, 0, 0));
            boolean firstJapanese = "ja".equals(requestedAudio(player));
            long second = SystemClock.uptimeMillis();
            boolean acceptedSecond = owner.dispatchKeyEvent(keyA(second, KeyEvent.ACTION_DOWN, 0, 0, 0));
            owner.dispatchKeyEvent(keyA(second, KeyEvent.ACTION_UP, 0, 0, 0));
            boolean accepted = acceptedFirst && acceptedSecond && firstJapanese && "en".equals(requestedAudio(player)) &&
                    pausedPicture(player, pausedAt);
            if (accepted) beforeA.set(describeAudio(player, pausedAt));
            if (pairProcessed != null) {
                boundaryTrace.append("; pairKeys=").append(acceptedFirst).append('/').append(acceptedSecond)
                        .append(" firstJa=").append(firstJapanese);
                captureBoundary(boundaryTrace, "pairImmediate", player, pausedAt);
                if (accepted) postPlaybackBoundary(player, pairProcessed);
            }
            return accepted;
        })) throw new IllegalStateException("Two fresh A presses did not cycle en to ja to en in one UI turn");
        if (pairProcessed != null) {
            awaitPlaybackBoundary(pairProcessed, "pair");
            if (!ui(() -> {
                captureBoundary(boundaryTrace, "pairProcessed", player, pausedAt);
                return pausedPicture(player, pausedAt) && "en".equals(requestedAudio(player));
            })) throw new IllegalStateException("Processed A pair changed the settled paused picture or lost English");
        }
        pressKeyboardA();
        var injectedProcessed = boundaryTrace == null ? null : new CountDownLatch(1);
        String failed = ui(() -> {
            String reason = injectedAProblem(player, pausedAt);
            if (injectedProcessed != null) {
                captureBoundary(boundaryTrace, "injectedImmediate", player, pausedAt);
                postPlaybackBoundary(player, injectedProcessed);
            }
            return reason == null ? null : "After injected A: " + reason +
                    "; before=" + beforeA.get() + "; after=" + describeAudio(player, pausedAt);
        });
        String processedFailure = null;
        if (injectedProcessed != null) {
            awaitPlaybackBoundary(injectedProcessed, "injected A");
            processedFailure = ui(() -> {
                captureBoundary(boundaryTrace, "injectedProcessed", player, pausedAt);
                return injectedAProblem(player, pausedAt);
            });
        }
        if (failed != null) throw new IllegalStateException(failed);
        if (processedFailure != null) throw new IllegalStateException("Processed injected A: " + processedFailure);
        runner.runOnMainSync(player::play);
        awaitAudio("ja", true, false);
        pressKeyboardA();
        awaitAudio("en", true, false);
        if (!ui(video::isFocused)) throw new IllegalStateException("A moved focus off the picture");
    }

    // The no-op runs after commands already posted to Media3's playback looper. Its
    // prior UI acknowledgements are posted before the next UI sample. This is a queue
    // boundary, not a claim that a renderer has finished all asynchronous work.
    private static void postPlaybackBoundary(ExoPlayer player, CountDownLatch completed) {
        var looper = player.getPlaybackLooper();
        if (looper == android.os.Looper.myLooper() || !new Handler(looper).post(completed::countDown)) {
            throw new IllegalStateException("Media3 playback boundary could not be posted");
        }
    }

    private static void awaitPlaybackBoundary(CountDownLatch completed, String phase) throws InterruptedException {
        if (!completed.await(1, TimeUnit.SECONDS)) {
            throw new IllegalStateException("Media3 playback boundary timed out: " + phase);
        }
    }

    private void captureBoundary(StringBuilder trace, String name, ExoPlayer player, long pausedAt) {
        String state = describeAudio(player, pausedAt);
        trace.append("; ").append(name).append('[').append(state).append(']');
        if ("unavailable".equals(state)) throw new IllegalStateException("Unobserved Media3 state: " + name);
    }

    private static long boundedFixturePosition(long position) {
        return Math.max(-1, Math.min(10_001, position));
    }

    // The original pausedPicture predicate and expected Japanese selection, in the same order.
    private String injectedAProblem(ExoPlayer player, long pausedAt) {
        if (sought) return "seek";
        if (player.getPlayWhenReady()) return "play-when-ready";
        if (player.isPlaying()) return "playing";
        if (Math.abs(player.getCurrentPosition() - pausedAt) > 50) return "position";
        if (!video.isFocused()) return "picture-focus";
        if (!"ja".equals(requestedAudio(player))) return "selection";
        return null;
    }

    /** Observations only: these fields cannot prevent dispatch or change the assertion outcome. */
    private String describeAudio(ExoPlayer player, long pausedAt) {
        try {
            String requested = requestedAudio(player);
            var format = player.getAudioFormat();
            String active = format == null ? null : language(format.language);
            long driftMs = boundedDrift(player.getCurrentPosition() - pausedAt);
            return "requested=" + ownedAudioLabel(requested) + " active=" + ownedAudioLabel(active) +
                    " driftMs=" + driftMs + " internalPositionChanges=" + internalPositionChanges +
                    " lastInternalDeltaMs=" + lastInternalPositionDeltaMs +
                    " state=" + Math.max(0, Math.min(4, player.getPlaybackState())) +
                    " playWhenReady=" + player.getPlayWhenReady() + " playing=" + player.isPlaying() +
                    " seek=" + sought + " picture=" + video.isFocused() + " window=" + owner.hasWindowFocus() +
                    " samePlayer=" + (video.getPlayer() == player) +
                    " getTracks=" + player.isCommandAvailable(Player.COMMAND_GET_TRACKS) +
                    " setTracks=" + player.isCommandAvailable(Player.COMMAND_SET_TRACK_SELECTION_PARAMETERS);
        } catch (RuntimeException unavailable) {
            return "unavailable";
        }
    }

    private static long boundedDrift(long deltaMs) {
        return Math.max(-10_001, Math.min(10_001, deltaMs));
    }

    private static String ownedAudioLabel(String code) {
        if (code == null) return "none";
        return "en".equals(code) || "ja".equals(code) ? code : "other";
    }

    private boolean pausedPicture(ExoPlayer player, long pausedAt) {
        return !sought && !player.getPlayWhenReady() && !player.isPlaying() &&
                Math.abs(player.getCurrentPosition() - pausedAt) <= 50 && video.isFocused();
    }

    private static String requestedAudio(ExoPlayer player) {
        for (var override : player.getTrackSelectionParameters().overrides.values()) {
            if (override.getType() == C.TRACK_TYPE_AUDIO && override.trackIndices.size() == 1) {
                return language(override.mediaTrackGroup.getFormat(override.trackIndices.get(0)).language);
            }
        }
        return null;
    }

    private KeyEvent keyA(long down, int action, int repeat, int modifiers, int flags) {
        return new KeyEvent(down, SystemClock.uptimeMillis(), action, KeyEvent.KEYCODE_A, repeat, modifiers,
                KeyCharacterMap.VIRTUAL_KEYBOARD, 0, flags, InputDevice.SOURCE_KEYBOARD);
    }

    private void pressKeyboardA() {
        long down = SystemClock.uptimeMillis();
        runner.sendKeySync(keyA(down, KeyEvent.ACTION_DOWN, 0, 0, 0));
        runner.sendKeySync(keyA(down, KeyEvent.ACTION_UP, 0, 0, 0));
        runner.waitForIdleSync();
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

    private int output(String expected, boolean manual, boolean controls) {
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
                video.hasWindowFocus() && (!controls || video.isControllerFullyVisible()) && player.isPlaying()
                ? rendered : -1;
    }

    private void awaitAudio(String language, boolean manual) throws Exception {
        awaitAudio(language, manual, true);
    }

    private void awaitAudio(String language, boolean manual, boolean controls) throws Exception {
        long deadline = SystemClock.uptimeMillis() + 5_000;
        int previous = -1;
        do {
            int rendered = ui(() -> output(language, manual, controls));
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
