package com.viora.nativeplayer.tv;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.Intent;
import android.os.SystemClock;
import android.view.KeyEvent;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;

import androidx.media3.common.C;
import androidx.media3.common.Player;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.ui.PlayerView;

import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import java.util.function.BooleanSupplier;

/** Tests the real Debug catalog and normal PlaybackActivity, with a fixture-only token. */
@androidx.annotation.OptIn(markerClass = UnstableApi.class)
final class HttpsCatalogSmoke {
    static void run(Instrumentation ins, String port, String cert, boolean verified) throws Exception {
        run(ins, port, cert, verified, null);
    }

    static void runCaption(Instrumentation ins, String port, String cert, boolean valid) throws Exception {
        run(ins, port, cert, true, valid);
    }

    private static void run(Instrumentation ins, String port, String cert, boolean verified,
                            Boolean validCaption) throws Exception {
        var host = HttpsDecodeSmoke.fixtureHost(port, cert);
        String action = validCaption == null
                ? FixtureCatalogActivity.prepareFixtureLaunch(host.port(), host.anchor(), verified)
                : FixtureCatalogActivity.prepareFixtureCaptionLaunch(host.port(), host.anchor());
        Activity shelf = ins.startActivitySync(new Intent(ins.getTargetContext(), FixtureCatalogActivity.class)
                .setAction(action).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK));
        var playback = new AtomicReference<Activity>();
        var row = new AtomicReference<Object>();
        var monitor = ins.addMonitor(PlaybackActivity.class.getName(), null, false);
        try {
            await(ins, () -> focusedSlot(shelf, 0, 1) && text(shelf.getCurrentFocus()).equals("测试电影"),
                    "catalog view did not gain D-pad focus");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            await(ins, () -> {
                if (!focusedSlot(shelf, 0, 3)) return false;
                var list = list(shelf);
                return text(list.getChildAt(0)).equals("夜航") && text(list.getChildAt(2)).equals("夜航")
                        && list.getChildAt(0).getTag() != list.getChildAt(2).getTag();
            }, "expected both complete catalog pages with distinct same-title handles");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            await(ins, () -> focusedSlot(shelf, 1, 3), "D-pad did not reach second item");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            await(ins, () -> {
                if (!focusedSlot(shelf, 2, 3)) return false;
                row.set(shelf.getCurrentFocus().getTag());
                return row.get() instanceof HttpsProvider.Item;
            }, "D-pad did not reach the exact third item");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            await(ins, () -> focusedSlot(shelf, 0, 2) && text(shelf.getCurrentFocus()).equals("备用"),
                    "expected visible explicit version choice before any playback");
            check(monitor.getHits() == 0, "catalog automatically opened a version");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            await(ins, () -> focusedSlot(shelf, 1, 2) && text(shelf.getCurrentFocus()).equals("标准"),
                    "could not focus the selected fixture version");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            if (validCaption != null) {
                await(ins, () -> focusedSlot(shelf, 0, 2) && text(shelf.getCurrentFocus()).equals("不加载外挂字幕"),
                        "caption choice did not default to no external subtitle");
                check(monitor.getHits() == 0, "subtitle choice auto-opened the player");
                ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
                await(ins, () -> focusedSlot(shelf, 1, 2) && text(shelf.getCurrentFocus()).equals("加载试验外挂字幕"),
                        "could not select the exact scoped catalog caption");
                ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            }
            Activity watching = ins.waitForMonitorWithTimeout(monitor, 12_000L);
            check(watching instanceof PlaybackActivity, "did not launch the ordinary native player");
            playback.set(watching);
            check(watching.getIntent().getData() == null &&
                    (watching.getIntent().getExtras() == null || watching.getIntent().getExtras().isEmpty()) &&
                    watching.getIntent().getAction().matches("com\\.viora\\.fixture\\.play\\.[0-9a-f-]{36}"),
                    "player received something other than the one-time private action");
            var view = (PlayerView) watching.findViewById(R.id.video);
            await(ins, () -> {
                var player = view.getPlayer();
                var media = player == null ? null : player.getCurrentMediaItem();
                return player != null && player.getPlayerError() == null &&
                        (player.getPlaybackState() == Player.STATE_READY || player.getPlaybackState() == Player.STATE_ENDED)
                        && media != null && media.localConfiguration != null
                        && FixtureMediaSource.URI.equals(media.localConfiguration.uri)
                        && player.getCurrentPosition() > 0L;
            }, "catalog player did not advance on the exact inert fixture source");
            if (validCaption != null) await(ins, () -> captionState(watching, view, validCaption),
                    validCaption ? "verified catalog VTT did not render its exact live cue" :
                            "invalid catalog VTT attached or prevented ordinary MP4 playback");
            HttpsDecodeSmoke.verifyPixels(ins, view);

            // Keep the normal player Back policy: first dismiss its OSD, then exit.
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_BACK);
            SystemClock.sleep(500L);
            var needSecond = new AtomicBoolean();
            ins.runOnMainSync(() -> needSecond.set(!watching.isFinishing() && !shelf.hasWindowFocus()));
            if (needSecond.get()) ins.sendKeyDownUpSync(KeyEvent.KEYCODE_BACK);
            await(ins, () -> shelf.hasWindowFocus() && focusedSlot(shelf, 2, 3) &&
                            shelf.getCurrentFocus().getTag() == row.get(),
                    "Back did not restore the exact same-title catalog item");
        } finally {
            ins.removeMonitor(monitor);
            ins.runOnMainSync(() -> {
                Activity watching = playback.get();
                if (watching != null && !watching.isFinishing()) watching.finish();
                if (!shelf.isFinishing()) shelf.finish();
            });
        }
    }

    private static boolean captionState(Activity watching, PlayerView view, boolean valid) {
        var player = view.getPlayer();
        if (player == null || player.getPlayerError() != null || !player.isPlaying() ||
                !watching.hasWindowFocus() || player.getCurrentPosition() <= 10 || player.getCurrentPosition() >= 7_000) return false;
        var item = player.getCurrentMediaItem();
        if (item == null || item.localConfiguration == null || !FixtureMediaSource.URI.equals(item.localConfiguration.uri)) return false;
        var configs = item.localConfiguration.subtitleConfigurations;
        if (!valid) return configs.isEmpty() && !player.getCurrentTracks().containsType(C.TRACK_TYPE_TEXT)
                && player.getCurrentCues().cues.isEmpty();
        if (configs.size() != 1 || !"fixture-catalog-en".equals(configs.get(0).id)) return false;
        int selected = 0;
        for (var group : player.getCurrentTracks().getGroups()) {
            if (group.getType() != C.TRACK_TYPE_TEXT) continue;
            for (int i = 0; i < group.length; i++) if (group.isTrackSelected(i)) {
                if (!"1:fixture-catalog-en".equals(group.getTrackFormat(i).id)) return false;
                selected++;
            }
        }
        return selected == 1 && player.getCurrentCues().cues.stream().anyMatch(
                cue -> cue.text != null && "TV provider caption".contentEquals(cue.text));
    }

    static LinearLayout list(Activity shelf) {
        return shelf.findViewById(R.id.local_library_items);
    }

    static boolean focusedSlot(Activity shelf, int index, int count) {
        var rows = list(shelf);
        return rows != null && rows.getChildCount() == count && shelf.getCurrentFocus() == rows.getChildAt(index);
    }

    static String text(View view) {
        return view instanceof Button button ? button.getText().toString() : "";
    }

    static void await(Instrumentation instrumentation, BooleanSupplier condition, String failure) {
        var ready = new AtomicBoolean();
        long limit = SystemClock.elapsedRealtime() + 15_000L;
        do {
            instrumentation.runOnMainSync(() -> ready.set(condition.getAsBoolean()));
            if (ready.get()) return;
            SystemClock.sleep(35L);
        } while (SystemClock.elapsedRealtime() < limit);
        throw new IllegalStateException(failure);
    }

    static void check(boolean valid, String message) {
        if (!valid) throw new IllegalStateException(message);
    }
}
