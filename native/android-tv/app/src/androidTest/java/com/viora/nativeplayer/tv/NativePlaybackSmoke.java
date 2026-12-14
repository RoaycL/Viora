package com.viora.nativeplayer.tv;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.Intent;
import android.graphics.Bitmap;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.KeyEvent;
import android.widget.TextView;
import android.view.PixelCopy;
import android.view.SurfaceView;

import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.ui.PlayerView;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.Proxy;
import java.net.URL;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;

/** Isolated emulator test; no account data or framebuffer images leave the process. */
@androidx.annotation.OptIn(markerClass = androidx.media3.common.util.UnstableApi.class)
public final class NativePlaybackSmoke extends Instrumentation {
    @Override public void onCreate(Bundle arguments) {
        super.onCreate(arguments);
        start();
    }

    @Override public void onStart() {
        var result = new Bundle();
        try {
            verifyShell();
            runSmoke();
            result.putString("stream", "\nViora: TV navigation, seek setting and Media3 nonblank frame verified.\n");
            result.putString("viora_native_smoke", "passed");
            finish(Activity.RESULT_OK, result);
        } catch (Exception failure) {
            result.putString("stream", "\nViora first-frame smoke failed: " + failure.getMessage() + "\n");
            result.putString("viora_native_smoke", "failed");
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private void verifyShell() throws Exception {
        var intent = new Intent(getTargetContext(), MainActivity.class);
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        var activity = startActivitySync(intent);
        try {
            awaitShell(activity, R.string.title, R.id.open);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitShell(activity, R.string.nav_library, 0);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, R.id.local_library_add);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, R.id.local_library_sample);
            verifyLibraryLaunch();
            sendKeyDownUpSync(KeyEvent.KEYCODE_BACK);
            awaitShell(activity, R.string.title, 0);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.title, R.id.open);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            for (int i = 0; i < 5; i++) sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitShell(activity, R.string.nav_settings, 0);
            var pressed = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> {
                var pane = activity.findViewById(R.id.home_settings);
                if (pane instanceof android.widget.LinearLayout column &&
                        column.getChildAt(1) instanceof android.widget.LinearLayout row &&
                        row.getChildAt(2) instanceof android.widget.Button fifteen) {
                    pressed.set(fifteen.performClick());
                }
            });
            require(pressed.get(), "native seek setting could not be selected");
            long deadline = SystemClock.uptimeMillis() + 4000;
            var saved = new java.io.File(getTargetContext().getFilesDir(), "native_seek_step_v1");
            while (!saved.isFile() && SystemClock.uptimeMillis() < deadline) SystemClock.sleep(40);
            require(saved.isFile(), "native seek setting was not saved");
            try (var input = new java.io.FileInputStream(saved)) {
                require(new String(input.readNBytes(4), StandardCharsets.US_ASCII).trim().equals("15"),
                        "native seek preference did not persist");
            }
        } finally {
            runOnMainSync(activity::finish);
        }
    }

    private void verifyLibraryLaunch() throws Exception {
        var directory = getTargetContext().getExternalFilesDir(android.os.Environment.DIRECTORY_MOVIES);
        require(directory != null, "emulator sample directory unavailable");
        var sample = new java.io.File(directory, "sample.mp4");
        byte[] fixture;
        try (var input = getContext().getAssets().open("loopback.mp4")) {
            fixture = input.readAllBytes();
        }
        // Exclusive creation: the test may never overwrite a pre-existing video.
        java.nio.file.Files.write(sample.toPath(), fixture, java.nio.file.StandardOpenOption.CREATE_NEW,
                java.nio.file.StandardOpenOption.WRITE);
        var monitor = addMonitor(PlaybackActivity.class.getName(), null, true);
        try {
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            waitForIdleSync();
            require(monitor.getHits() == 1, "TV local library did not launch the native player");
        } finally {
            removeMonitor(monitor);
            java.nio.file.Files.deleteIfExists(sample.toPath());
        }
    }

    private void awaitShell(Activity activity, int titleId, int focusId) throws Exception {
        long end = SystemClock.uptimeMillis() + 4000;
        while (SystemClock.uptimeMillis() < end) {
            var ok = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> {
                var title = (TextView) activity.findViewById(R.id.home_title);
                var focus = activity.getCurrentFocus();
                ok.set(title != null && title.getText().toString().contentEquals(activity.getText(titleId))
                        && focus != null && (focusId == 0 || focus.getId() == focusId));
            });
            if (ok.get()) return;
            SystemClock.sleep(40);
        }
        throw new IllegalStateException("TV shell title/focus did not settle: " + activity.getText(titleId));
    }

    private void runSmoke() throws Exception {
        byte[] clip;
        try (var input = getContext().getAssets().open("loopback.mp4")) {
            clip = input.readAllBytes();
        }
        try (var fixture = new LoopbackClip(clip)) {
            RustCore.INSTANCE.checkAbi();
            var selected = resolveFixture(fixture.base());
            require(selected.getVersion().equals("second") && "visit".equals(selected.getSession()),
                    "Rust did not select the requested provider version");
            var intent = new Intent(getTargetContext(), PlaybackActivity.class);
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            intent.putExtra("com.viora.nativeplayer.tv.VIDEO_URI",
                    fixture.base() + "/stream.mp4?MediaSourceId=" + selected.getVersion()
                            + "&PlaySessionId=" + selected.getSession());
            var activity = startActivitySync(intent);
            try {
                var view = (PlayerView) activity.findViewById(R.id.video);
                var gotFrame = new CountDownLatch(1);
                var copyDone = new CountDownLatch(1);
                var outcome = new AtomicReference<String>();
                var copyResult = new AtomicInteger(PixelCopy.ERROR_UNKNOWN);
                var bitmap = Bitmap.createBitmap(64, 36, Bitmap.Config.ARGB_8888);
                runOnMainSync(() -> {
                    var player = view.getPlayer();
                    if (player == null || !(view.getVideoSurfaceView() instanceof SurfaceView surface)) {
                        outcome.set("player or SurfaceView did not initialize");
                        gotFrame.countDown();
                        return;
                    }
                    player.addListener(new Player.Listener() {
                        @Override public void onRenderedFirstFrame() {
                            if (gotFrame.getCount() == 0) return;
                            gotFrame.countDown();
                            PixelCopy.request(surface, bitmap, code -> {
                                copyResult.set(code);
                                copyDone.countDown();
                            }, new Handler(Looper.getMainLooper()));
                        }

                        @Override public void onPlayerError(PlaybackException error) {
                            outcome.compareAndSet(null, error.getErrorCodeName());
                            gotFrame.countDown();
                            copyDone.countDown();
                        }
                    });
                });
                // Do not let the HTTP server respond before the listener is subscribed.
                fixture.release();
                require(gotFrame.await(20, TimeUnit.SECONDS), "no first rendered frame");
                require(outcome.get() == null, "player: " + outcome.get());
                require(copyDone.await(5, TimeUnit.SECONDS), "no SurfaceView copy");
                require(copyResult.get() == PixelCopy.SUCCESS, "PixelCopy result " + copyResult.get());
                require(fixture.requests.get() > 0, "fixture stream was not requested");
                // Do not count a blank/black video surface as a rendered picture.
                int colored = 0;
                for (int y = 4; y < 32; y++) {
                    for (int x = 4; x < 60; x++) {
                        int p = bitmap.getPixel(x, y);
                        int red = (p >>> 16) & 255, green = (p >>> 8) & 255, blue = p & 255;
                        if (Math.max(red, Math.max(green, blue)) - Math.min(red, Math.min(green, blue)) > 30)
                            colored++;
                    }
                }
                require(colored >= 30, "rendered frame was blank or grayscale");
                bitmap.recycle();
            } finally {
                runOnMainSync(activity::finish);
            }
        }
    }

    private static EmbySourceDecoder.Source resolveFixture(String base) throws Exception {
        var link = (HttpURLConnection) new URL(base + "/Items/movie/PlaybackInfo").openConnection(Proxy.NO_PROXY);
        link.setInstanceFollowRedirects(false);
        link.setConnectTimeout(3000);
        link.setReadTimeout(3000);
        link.setRequestMethod("POST");
        link.setRequestProperty("X-Emby-Token", "fixture-only");
        try {
            int status = link.getResponseCode();
            if (status != 200) return EmbySourceDecoder.INSTANCE.decode(status, null, "second");
            try (var input = link.getInputStream()) {
                byte[] body = input.readNBytes(64 * 1024 + 1);
                require(body.length <= 64 * 1024, "provider fixture response over bound");
                return EmbySourceDecoder.INSTANCE.decode(status, new String(body, StandardCharsets.UTF_8), "second");
            }
        } finally {
            link.disconnect();
        }
    }

    private static void require(boolean success, String reason) {
        if (!success) throw new IllegalStateException(reason);
    }

    private static final class LoopbackClip implements AutoCloseable {
        private final ServerSocket server;
        private final byte[] clip;
        private final CountDownLatch listenerReady = new CountDownLatch(1);
        private final Thread worker;
        final AtomicInteger requests = new AtomicInteger();

        LoopbackClip(byte[] clip) throws Exception {
            this.clip = clip;
            server = new ServerSocket(0, 4, InetAddress.getByName("127.0.0.1"));
            worker = new Thread(this::accept, "viora-test-loopback");
            worker.setDaemon(true);
            worker.start();
        }

        String base() { return "http://127.0.0.1:" + server.getLocalPort(); }
        void release() { listenerReady.countDown(); }

        private void accept() {
            while (!server.isClosed()) {
                try (Socket socket = server.accept()) {
                    socket.setSoTimeout(5000);
                    serve(socket);
                } catch (Exception failure) {
                    if (server.isClosed()) return;
                }
            }
        }

        private void serve(Socket socket) throws Exception {
            var buffered = new BufferedReader(new InputStreamReader(socket.getInputStream(), StandardCharsets.US_ASCII));
            String request = buffered.readLine();
            if (request == null) return;
            boolean info = request.startsWith("POST /Items/movie/PlaybackInfo HTTP/");
            boolean video = request.startsWith("GET /stream.mp4?MediaSourceId=second&PlaySessionId=visit HTTP/");
            String range = null;
            boolean authenticated = false;
            for (String header; (header = buffered.readLine()) != null && !header.isEmpty();) {
                if (header.toLowerCase(Locale.ROOT).startsWith("range:")) range = header.substring(6).trim();
                if (header.equalsIgnoreCase("X-Emby-Token: fixture-only")) authenticated = true;
            }
            var out = socket.getOutputStream();
            if (info) {
                if (!authenticated) {
                    headers(out, "401 Unauthorized", 0, "", "application/json");
                    return;
                }
                byte[] body = "{\"MediaSources\":[{\"Id\":\"first\"},{\"Id\":\"second\",\"RunTimeTicks\":5000000}],\"PlaySessionId\":\"visit\"}"
                        .getBytes(StandardCharsets.UTF_8);
                headers(out, "200 OK", body.length, "", "application/json");
                out.write(body);
                out.flush();
                return;
            }
            if (!video) {
                headers(out, "404 Not Found", 0, "", "text/plain");
                return;
            }
            if (!listenerReady.await(10, TimeUnit.SECONDS)) return;
            int start = 0, end = clip.length - 1;
            if (range != null) {
                var match = java.util.regex.Pattern.compile("bytes=([0-9]+)-([0-9]*)").matcher(range);
                if (!match.matches()) {
                    headers(out, "416 Range Not Satisfiable", 0, "Content-Range: bytes */" + clip.length + "\r\n");
                    return;
                }
                start = Integer.parseInt(match.group(1));
                if (!match.group(2).isEmpty()) end = Math.min(end, Integer.parseInt(match.group(2)));
                if (start >= clip.length || end < start) {
                    headers(out, "416 Range Not Satisfiable", 0, "Content-Range: bytes */" + clip.length + "\r\n");
                    return;
                }
            }
            int count = end - start + 1;
            headers(out, range == null ? "200 OK" : "206 Partial Content", count,
                    range == null ? "" : "Content-Range: bytes " + start + "-" + end + "/" + clip.length + "\r\n");
            requests.incrementAndGet();
            out.write(clip, start, count);
            out.flush();
        }

        private static void headers(OutputStream out, String status, int length, String extra) throws Exception {
            headers(out, status, length, extra, "video/mp4");
        }

        private static void headers(OutputStream out, String status, int length, String extra, String contentType) throws Exception {
            out.write(("HTTP/1.1 " + status + "\r\nContent-Type: " + contentType + "\r\nContent-Length: " + length +
                    "\r\nAccept-Ranges: bytes\r\nConnection: close\r\n" + extra + "\r\n")
                    .getBytes(StandardCharsets.US_ASCII));
        }

        @Override public void close() throws Exception {
            release();
            server.close();
            worker.join(6000);
        }
    }
}
