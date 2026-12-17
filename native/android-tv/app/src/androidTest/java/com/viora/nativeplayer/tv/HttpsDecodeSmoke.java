package com.viora.nativeplayer.tv;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.Intent;
import android.graphics.Bitmap;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.view.PixelCopy;
import android.view.SurfaceView;

import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.DataSourceException;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.ui.PlayerView;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.net.Proxy;
import java.net.URL;
import java.security.KeyStore;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;

import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManagerFactory;

/** Device-side smoke against the caller's local, synthetic TLS host only. */
@androidx.annotation.OptIn(markerClass = UnstableApi.class)
final class HttpsDecodeSmoke {
    private static final long VERIFIED_TOTAL = 847_766L;
    private static final long SEEK_MS = 6_500L;
    private static final long SEEK_BYTE_FLOOR = 650_000L;

    private record Span(long epoch, long first, long last) {
        boolean overlaps(Span other) {
            return first <= other.last && last >= other.first;
        }
    }

    private static final class Evidence implements FixtureMediaSource.Observer {
        private final List<Span> preDispatch = new ArrayList<>();
        private final Map<Long, Long> newOpens = new HashMap<>();
        private final List<Span> newDispatch = new ArrayList<>();
        private boolean armed;
        private boolean initial;
        private boolean distant;

        @Override public synchronized void opened(long epoch, long position) {
            if (armed) newOpens.put(epoch, position);
        }

        @Override public synchronized void dispatch(long epoch, long first, long last) {
            var span = new Span(epoch, first, last);
            if (!armed) preDispatch.add(span);
            else if (newOpens.getOrDefault(epoch, -1L) >= SEEK_BYTE_FLOOR) newDispatch.add(span);
        }

        @Override public synchronized void delivered(long epoch, long first, long last) {
            var span = new Span(epoch, first, last);
            if (!armed && first == 0L) initial = true;
            if (armed && first >= SEEK_BYTE_FLOOR && newDispatch.contains(span)
                    && preDispatch.stream().noneMatch(span::overlaps)) distant = true;
        }

        synchronized void arm() {
            check(initial && preDispatch.stream().noneMatch(span -> span.last >= SEEK_BYTE_FLOOR),
                    "initial preload reached the distant seek interval");
            armed = true;
        }

        synchronized boolean distant() { return distant; }
    }

    record FixtureHost(int port, X509Certificate anchor) {}

    static FixtureHost fixtureHost(String portArg, String certArg) throws Exception {
        check(portArg != null && portArg.matches("[0-9]{1,5}") && certArg != null
                && certArg.length() <= 4_096 && certArg.matches("[A-Za-z0-9+/=]+"), "invalid HTTPS fixture arguments");
        int port = Integer.parseInt(portArg);
        check(port >= 1 && port <= 65_535, "invalid HTTPS fixture port");
        byte[] der = Base64.decode(certArg, Base64.NO_WRAP);
        var anchor = (X509Certificate) CertificateFactory.getInstance("X.509")
                .generateCertificate(new ByteArrayInputStream(der));
        check(Arrays.equals(der, anchor.getEncoded()), "expected exactly one public fixture certificate");

        return new FixtureHost(port, anchor);
    }

    static void run(Instrumentation ins, String portArg, String certArg, boolean verified) throws Exception {
        var host = fixtureHost(portArg, certArg);
        int port = host.port();
        var anchor = host.anchor();
        String origin = "https://127.0.0.1:" + port;
        var provider = new HttpsProvider("fixture-tv-decoder", 7_000L, new HttpsProvider.Loopback(port, anchor, verified));
        try {
            var discovery = provider.discover(origin + "/fixture", 1);
            var account = provider.login(discovery, "fixture-user-tv", "fixture-password-tv".toCharArray());
            var receipt = provider.playbackInfo(account, "film-tv", "clip-tv");
            // Capture before an observer, DataSource or Media3 player exists.
            // No discovery/probe byte can count as decoded or seek evidence.
            if (verified) provider.captureFixtureRepresentation(receipt);
            long expectedTotal = verified ? VERIFIED_TOTAL : FixtureMediaRange.TOTAL;
            check(provider.fixtureMediaLength(receipt) == expectedTotal, "wrong synthetic representation size");
            var trace = new Evidence();
            try (var source = new FixtureMediaSource(provider, receipt, trace)) {
                assertInertAndEof(source, expectedTotal);
                play(ins, source, trace, origin, anchor);
            }
        } finally {
            provider.close();
        }
    }

    private static void assertInertAndEof(FixtureMediaSource factory, long total) throws IOException {
        var source = factory.createDataSource();
        try {
            try {
                source.open(new DataSpec(Uri.parse("https://outside.invalid/not-the-fixture")));
                throw new IllegalStateException("the custom source accepted an arbitrary URL");
            } catch (IOException rejected) {
                check(source.getUri() == null, "invalid request left a media source open");
            }
            long count = source.open(new DataSpec.Builder().setUri(FixtureMediaSource.URI)
                    .setPosition(total).build());
            var one = new byte[1];
            check(count == 0L && source.read(one, 0, 0) == 0 &&
                    source.read(one, 0, 1) == C.RESULT_END_OF_INPUT, "wrong synthetic DataSource EOF");
            source.close();
            long icy = source.open(new DataSpec.Builder().setUri(FixtureMediaSource.URI)
                    .setPosition(total).setFlags(6)
                    .setHttpRequestHeaders(Map.of("Icy-MetaData", "1")).build());
            check(icy == 0L && source.read(one, 0, 1) == C.RESULT_END_OF_INPUT,
                    "inert source rejected the exact pinned extractor hint");
            source.close();
            for (var bad : List.of(Map.of("Icy-MetaData", "0"),
                    Map.of("Icy-MetaData", "1", "If-Range", FixtureMediaRange.ETAG),
                    Map.of("Authorization", "not-forwarded"))) {
                try {
                    source.open(new DataSpec.Builder().setUri(FixtureMediaSource.URI)
                            .setPosition(total).setHttpRequestHeaders(bad).build());
                    throw new IllegalStateException("unapproved DataSpec headers were accepted");
                } catch (IOException expected) {
                    check(source.getUri() == null, "unapproved DataSpec headers left a source open");
                } finally {
                    source.close();
                }
            }
            long bound = source.open(new DataSpec.Builder().setUri(FixtureMediaSource.URI)
                    .setPosition(total).setLength(17).build());
            check(bound == 17 && source.read(one, 0, 1) == C.RESULT_END_OF_INPUT,
                    "bounded DataSource open didn't report request length and EOF");
            source.close();
            try {
                source.open(new DataSpec.Builder().setUri(FixtureMediaSource.URI)
                        .setPosition(total + 1).build());
                throw new IllegalStateException("DataSource admitted a position past EOF");
            } catch (IOException expected) {
                check(DataSourceException.isCausedByPositionOutOfRange(expected), "wrong DataSource position error");
            }
        } finally {
            source.close();
        }
    }

    private static void play(Instrumentation ins, FixtureMediaSource source, Evidence trace,
                             String origin, X509Certificate anchor) throws Exception {
        var app = ins.getTargetContext();
        // The real shell keeps updating its home layout while resumed.
        var request = new Intent(app, HttpsDecodeFixtureActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        Activity activity = ins.startActivitySync(request);
        var player = new AtomicReference<ExoPlayer>();
        var video = new AtomicReference<PlayerView>();
        var seeks = new AtomicInteger();
        var firstFrameOrError = new CountDownLatch(1);
        var firstFrame = new AtomicBoolean();
        var playbackError = new AtomicReference<String>();
        var postSeekPts = new AtomicLong(-1);
        var seeking = new AtomicBoolean();
        var framesAtSeek = new AtomicInteger();
        try {
            ins.runOnMainSync(() -> {
                // This layout/player is installed only inside instrumentation;
                // neither an Intent argument nor an app screen can activate it.
                activity.setContentView(R.layout.playback);
                var view = (PlayerView) activity.findViewById(R.id.video);
                video.set(view);
                var load = new DefaultLoadControl.Builder()
                        .setBufferDurationsMs(250, 750, 100, 100)
                        .setTargetBufferBytes(128 * 1024)
                        .setPrioritizeTimeOverSizeThresholds(false)
                        .setBackBuffer(0, false)
                        .build();
                ExoPlayer exo = new ExoPlayer.Builder(activity).setLoadControl(load).build();
                player.set(exo);
                view.setUseController(false);
                view.setPlayer(exo);
                exo.addListener(new Player.Listener() {
                    @Override public void onRenderedFirstFrame() {
                        firstFrame.set(true);
                        firstFrameOrError.countDown();
                    }
                    @Override public void onPlayerError(PlaybackException failure) {
                        playbackError.compareAndSet(null, sanitizedFailure(failure));
                        firstFrameOrError.countDown();
                    }
                    @Override public void onPositionDiscontinuity(Player.PositionInfo from, Player.PositionInfo to, int reason) {
                        if (reason == Player.DISCONTINUITY_REASON_SEEK && seeking.get() &&
                                from.positionMs < 1_000 && Math.abs(to.positionMs - SEEK_MS) <= 50) seeks.incrementAndGet();
                    }
                });
                exo.setVideoFrameMetadataListener((pts, release, format, extra) -> {
                    if (seeking.get() && pts >= (SEEK_MS - 100L) * 1_000L) postSeekPts.set(pts);
                });
                exo.setMediaSource(source.mediaSource());
                exo.setPlayWhenReady(false);
                exo.prepare();
            });
            boolean firstEvent = firstFrameOrError.await(20, TimeUnit.SECONDS);
            check(playbackError.get() == null, "HTTPS Media3 failed before first frame: " + playbackError.get());
            check(firstEvent && firstFrame.get(), "HTTPS Media3 did not render its first frame");
            verifyPixels(ins, video.get());
            ins.runOnMainSync(() -> {
                ExoPlayer exo = player.get();
                check(exo.getPlayerError() == null && exo.getCurrentPosition() < 1_000 &&
                        exo.getDuration() > SEEK_MS && exo.isCurrentMediaItemSeekable(), "expected seekable synthetic MP4");
                var counters = exo.getVideoDecoderCounters();
                check(counters != null, "missing first-frame decoder counters");
                counters.ensureUpdated();
                framesAtSeek.set(counters.renderedOutputBufferCount);
            });

            markSeek(origin, anchor);
            ins.runOnMainSync(() -> {
                trace.arm();
                seeking.set(true);
                player.get().seekTo(SEEK_MS);
                player.get().play();
            });

            AtomicBoolean advanced = new AtomicBoolean();
            long deadline = SystemClock.elapsedRealtime() + 15_000;
            do {
                ins.runOnMainSync(() -> {
                    ExoPlayer exo = player.get();
                    check(playbackError.get() == null, "HTTPS Media3 failed after seek: " + playbackError.get());
                    var counters = exo.getVideoDecoderCounters();
                    if (counters != null) counters.ensureUpdated();
                    advanced.set(seeks.get() == 1 && postSeekPts.get() >= (SEEK_MS - 100L) * 1_000L &&
                            exo.getCurrentPosition() >= SEEK_MS - 50L && counters != null &&
                            counters.renderedOutputBufferCount > framesAtSeek.get() && trace.distant());
                    if (advanced.get()) exo.pause();
                });
                if (advanced.get()) break;
                SystemClock.sleep(40L);
            } while (SystemClock.elapsedRealtime() < deadline);
            check(advanced.get(), "missing seek discontinuity, fresh distant authenticated bytes or post-seek decoded frame");
            verifyPixels(ins, video.get());
        } finally {
            source.close();
            ins.runOnMainSync(() -> {
                if (video.get() != null) video.get().setPlayer(null);
                if (player.get() != null) player.get().release();
                activity.finish();
            });
        }
    }

    private static String sanitizedFailure(PlaybackException failure) {
        // Neither provider text nor arbitrary exception messages are emitted.
        var cause = failure.getCause();
        if (cause != null && "Synthetic media extractor headers rejected".equals(cause.getMessage()))
            return failure.getErrorCodeName() + "/fixture_extractor_headers";
        if (cause != null && "Synthetic media open rejected".equals(cause.getMessage()))
            return failure.getErrorCodeName() + "/fixture_open";
        return failure.getErrorCodeName() + (cause == null ? "" : "/" + cause.getClass().getSimpleName());
    }

    static void verifyPixels(Instrumentation ins, PlayerView video) throws Exception {
        long deadline = SystemClock.elapsedRealtime() + 5_000L;
        do {
            var image = Bitmap.createBitmap(64, 36, Bitmap.Config.ARGB_8888);
            var finished = new CountDownLatch(1);
            var code = new AtomicInteger(PixelCopy.ERROR_UNKNOWN);
            ins.runOnMainSync(() -> {
                if (video.getVideoSurfaceView() instanceof SurfaceView surface
                        && surface.getHolder().getSurface().isValid()) {
                    PixelCopy.request(surface, image, result -> {
                        code.set(result);
                        finished.countDown();
                    }, new Handler(Looper.getMainLooper()));
                } else finished.countDown();
            });
            check(finished.await(2, TimeUnit.SECONDS), "synthetic frame copy stalled");
            try {
                if (code.get() == PixelCopy.SUCCESS && coloredPixels(image) >= 30) return;
            } finally {
                image.recycle();
            }
            SystemClock.sleep(40L);
        } while (SystemClock.elapsedRealtime() < deadline);
        throw new IllegalStateException("synthetic decoded surface was blank");
    }

    private static int coloredPixels(Bitmap image) {
        int count = 0;
        for (int y = 4; y < 32; y++) for (int x = 4; x < 60; x++) {
            int pixel = image.getPixel(x, y);
            int red = (pixel >> 16) & 255, green = (pixel >> 8) & 255, blue = pixel & 255;
            if (Math.max(red, Math.max(green, blue)) - Math.min(red, Math.min(green, blue)) > 30) count++;
        }
        return count;
    }

    /** Separate no-credential marker used only by the host test's evidence ledger. */
    private static void markSeek(String origin, X509Certificate anchor) throws Exception {
        KeyStore keys = KeyStore.getInstance(KeyStore.getDefaultType());
        keys.load(null);
        keys.setCertificateEntry("fixture", anchor);
        var trust = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
        trust.init(keys);
        var tls = SSLContext.getInstance("TLS");
        tls.init(null, trust.getTrustManagers(), null);
        var call = (HttpsURLConnection) new URL(origin + "/fixture/test/seek").openConnection(Proxy.NO_PROXY);
        try {
            call.setSSLSocketFactory(tls.getSocketFactory()); // platform hostname verification stays enabled
            call.setInstanceFollowRedirects(false);
            call.setConnectTimeout(3_000);
            call.setReadTimeout(3_000);
            call.setRequestMethod("POST");
            call.setDoOutput(true);
            call.setFixedLengthStreamingMode(0);
            call.setRequestProperty("Connection", "close");
            call.getOutputStream().close();
            check(call.getResponseCode() == 204, "synthetic host refused seek evidence marker");
        } finally {
            call.disconnect();
        }
    }

    private static void check(boolean accepted, String message) {
        if (!accepted) throw new IllegalStateException(message);
    }
}
