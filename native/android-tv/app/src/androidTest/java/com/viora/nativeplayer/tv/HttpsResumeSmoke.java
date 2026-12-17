package com.viora.nativeplayer.tv;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.Intent;
import android.view.KeyEvent;
import android.view.View;
import android.widget.TextView;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.ui.PlayerView;
import java.util.concurrent.atomic.AtomicReference;

import static com.viora.nativeplayer.tv.HttpsCatalogSmoke.await;
import static com.viora.nativeplayer.tv.HttpsCatalogSmoke.check;
import static com.viora.nativeplayer.tv.HttpsCatalogSmoke.focusedSlot;
import static com.viora.nativeplayer.tv.HttpsCatalogSmoke.list;
import static com.viora.nativeplayer.tv.HttpsCatalogSmoke.text;

/** Explicit D-pad actions only; proof is separate from the fixture's playback policy. */
@androidx.annotation.OptIn(markerClass = UnstableApi.class)
final class HttpsResumeSmoke {
    static boolean accepts(String phase) {
        return switch (phase) {
            case "continue", "from-start", "zero", "unknown", "outside", "unauthorized" -> true;
            default -> false;
        };
    }

    static String run(Instrumentation ins, String port, String cert, String phase) throws Exception {
        var host = HttpsDecodeSmoke.fixtureHost(port, cert);
        String action = FixtureCatalogActivity.prepareFixtureResumeLaunch(host.port(), host.anchor());
        var shelf = ins.startActivitySync(new Intent(ins.getTargetContext(), FixtureCatalogActivity.class)
                .setAction(action).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK));
        var playback = new AtomicReference<FixtureResumeActivity>();
        var row = new AtomicReference<Object>();
        var monitor = ins.addMonitor(FixtureResumeActivity.class.getName(), null, false);
        var normal = ins.addMonitor(PlaybackActivity.class.getName(), null, false);
        try {
            await(ins, () -> focusedSlot(shelf, 0, 1), "no focus in fixture resume views");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            await(ins, () -> focusedSlot(shelf, 0, 3) &&
                    text(list(shelf).getChildAt(0)).equals("夜航") &&
                    text(list(shelf).getChildAt(2)).equals("夜航") &&
                    list(shelf).getChildAt(0).getTag() != list(shelf).getChildAt(2).getTag(),
                    "catalog did not present both distinct same-title items");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            await(ins, () -> focusedSlot(shelf, 1, 3), "D-pad missed intermediate item");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            await(ins, () -> {
                if (!focusedSlot(shelf, 2, 3)) return false;
                row.set(shelf.getCurrentFocus().getTag());
                return row.get() instanceof HttpsProvider.Item;
            }, "D-pad missed exact resume item");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            await(ins, () -> focusedSlot(shelf, 0, 2) && text(shelf.getCurrentFocus()).equals("备用"),
                    "version selection not explicit");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            await(ins, () -> focusedSlot(shelf, 1, 2) && text(shelf.getCurrentFocus()).equals("标准"),
                    "D-pad missed matching timeline version");
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            await(ins, () -> focusedSlot(shelf, 0, 2) && text(shelf.getCurrentFocus()).equals("继续观看")
                            && text(list(shelf).getChildAt(1)).equals("从头播放"),
                    "the two start actions must be visible before dispatch");
            check(monitor.getHits() == 0 && normal.getHits() == 0, "fixture auto-launched playback");
            boolean head = phase.equals("from-start");
            if (head) {
                ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
                await(ins, () -> focusedSlot(shelf, 1, 2), "D-pad missed explicit play-from-start");
            }
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);

            String refusal = switch (phase) {
                case "zero" -> "已在开头，未开始播放";
                case "unknown" -> "没有续播记录，未开始播放";
                case "unauthorized" -> "验证已失效，未开始播放";
                default -> null;
            };
            if (refusal != null) {
                await(ins, () -> focusedSlot(shelf, 2, 3) && shelf.getCurrentFocus().getTag() == row.get() &&
                        shelf.findViewById(R.id.status) instanceof TextView message &&
                        refusal.contentEquals(message.getText()), "refused resume opened or lost the exact item");
                check(monitor.getHits() == 0 && normal.getHits() == 0, "refusal launched playback");
                return switch (phase) {
                    case "zero" -> "explicit-zero";
                    case "unknown" -> "no-progress";
                    default -> "auth-rejected";
                };
            }

            Activity launched = ins.waitForMonitorWithTimeout(monitor, 12_000L);
            check(launched instanceof FixtureResumeActivity && normal.getHits() == 0,
                    "no isolated fixture resume player");
            var watching = (FixtureResumeActivity) launched;
            playback.set(watching);
            check(watching.getIntent().getData() == null &&
                    (watching.getIntent().getExtras() == null || watching.getIntent().getExtras().isEmpty()) &&
                    watching.getIntent().getAction().matches("com\\.viora\\.fixture\\.resume\\.[0-9a-f-]{36}"),
                    "fixture player received more than the private action");
            var video = watching.<PlayerView>findViewById(R.id.video);
            boolean outside = phase.equals("outside");
            if (outside) {
                await(ins, () -> watching.getFailureLabel().equals("out-of-bounds") &&
                                watching.getSeekCalls() == 0 && watching.getStartedFromMs() < 0 &&
                                watching.getFrameUs() < 0 && video.getPlayer() == null &&
                                video.getVisibility() != View.VISIBLE && !watching.getFrameExposed(),
                        "out-of-bounds resume sought, played, or exposed a pre-roll image");
            } else {
                long target = head ? 0L : 6_500L;
                try {
                    await(ins, () -> {
                        check(watching.getFailureLabel().isEmpty(), "fixture resume player: " + watching.getFailureLabel());
                        if (!(video.getPlayer() instanceof ExoPlayer player) || video.getVisibility() != View.VISIBLE)
                            return false;
                        var media = player.getCurrentMediaItem();
                        var frames = player.getVideoDecoderCounters();
                        if (frames != null) frames.ensureUpdated();
                        boolean landed = head ? watching.getLandedMs() == -1 && watching.getSeekRangeOffset() == -1
                                : Math.abs(watching.getLandedMs() - target) <= 50L && watching.getSeekRangeOffset() >= 650_000L;
                        boolean started = head ? watching.getStartedFromMs() == 0L
                                : Math.abs(watching.getStartedFromMs() - target) <= 50L;
                        boolean proof = landed && started && watching.getFrameExposed() &&
                                watching.getSeekCalls() == (head ? 0 : 1) &&
                                player.getCurrentPosition() >= Math.max(0L, target - 50L) &&
                                watching.getFrameUs() >= Math.max(0L, target - 100L) * 1_000L &&
                                frames != null && frames.renderedOutputBufferCount > 0 &&
                                media != null && media.localConfiguration != null &&
                                FixtureMediaSource.URI.equals(media.localConfiguration.uri);
                        if (proof) player.pause(); // keep the same post-action frame for PixelCopy
                        return proof;
                    }, "no same-receipt Media3 seek/head and decoded frame evidence");
                } catch (IllegalStateException failure) {
                    var state = new AtomicReference<String>();
                    ins.runOnMainSync(() -> state.set(watching.smokeState()));
                    throw new IllegalStateException(failure.getMessage() + " (" + state.get() + ")", failure);
                }
                HttpsDecodeSmoke.verifyPixels(ins, video);
            }
            ins.sendKeyDownUpSync(KeyEvent.KEYCODE_BACK);
            await(ins, () -> shelf.hasWindowFocus() && focusedSlot(shelf, 2, 3) &&
                            shelf.getCurrentFocus().getTag() == row.get(),
                    "Back did not restore the exact original catalog row");
            return outside ? "out-of-bounds" : head ? "head-rendered" : "seek-rendered";
        } finally {
            ins.removeMonitor(normal);
            ins.removeMonitor(monitor);
            ins.runOnMainSync(() -> {
                var watching = playback.get();
                if (watching != null && !watching.isFinishing()) watching.finish();
                if (!shelf.isFinishing()) shelf.finish();
            });
        }
    }
}
