package com.viora.nativeplayer.tv;

import android.content.Context;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.function.LongPredicate;

import static com.viora.nativeplayer.tv.OfflineRangeFixture.Result.BODY;
import static com.viora.nativeplayer.tv.OfflineRangeFixture.Result.INTEGRITY;
import static com.viora.nativeplayer.tv.OfflineRangeFixture.Result.PAUSED;
import static com.viora.nativeplayer.tv.OfflineRangeFixture.Result.READY;
import static com.viora.nativeplayer.tv.OfflineRangeFixture.Result.RESPONSE;

/** Fixed clip served on a fresh local port; no user input or provider calls. */
final class OfflineRangeSmoke {
    private static final int CUT = 1024;
    private static final int SIZE = 2507;
    private static final String ETAG = "\"viora-v1\"";
    private static final String RANGE = "bytes 1024-2506/2507";
    private static final LongPredicate NEVER = bytes -> false;
    private static final String MEDIA = "second.captured.mp4";

    private record Reply(String status, String range, String tag, int length, byte[] body) { }

    // Exercise malformed responses on a different identity from the UI transfer.
    static void verifyTransport(Context context, byte[] clip) throws Exception {
        var root = Files.createDirectory(context.getFilesDir().toPath().resolve("viora-download-smoke-" + UUID.randomUUID()));
        try {
            try (var denied = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"))) {
                verifyTransport(context, root, clip, denied.getLocalPort());
                denied.setSoTimeout(50);
                try (var unexpected = denied.accept()) {
                    throw new IllegalStateException("an invalid task contacted the loopback source");
                } catch (java.net.SocketTimeoutException expected) {
                    // Both the rival writer and changed-prefix attempts were rejected locally.
                }
            }
        } finally {
            try (var files = Files.newDirectoryStream(root)) {
                for (var file : files) Files.delete(file);
            }
            Files.delete(root);
        }
    }

    private static void verifyTransport(Context context, Path root, byte[] clip, int deniedPort) throws Exception {
        require(clip.length == SIZE, "fixture clip size changed");
        var prefix = Arrays.copyOf(clip, CUT);
        var suffix = Arrays.copyOfRange(clip, CUT, SIZE);
        var initial = new Reply("200 OK", null, ETAG, SIZE, prefix);
        var valid = new Reply("206 Partial Content", RANGE, ETAG, suffix.length, suffix);
        var part = root.resolve(MEDIA + ".part");
        var finalPath = root.resolve(MEDIA);
        var original = new OfflineRangeFixture(context, root.toFile());
        var rival = new OfflineRangeFixture(context, root.toFile());
        var abandoned = new OfflineRangeFixture.Attempt();
        require(exchange(original, 0, initial, bytes -> {
            require(rival.transfer(deniedPort, NEVER) == OfflineRangeFixture.Result.BUSY, "second writer entered");
            abandoned.cancel();
            return true;
        }, abandoned) == OfflineRangeFixture.Result.CANCELLED, "cancelled writer acknowledged pause");
        require(!Files.exists(part) && !Files.exists(finalPath), "cancelled writer committed files");
        require(exchange(original, 0, initial, bytes -> bytes == CUT) == PAUSED, "initial transfer did not pause at the split");

        // A new reader rehydrates from disk without a server, then waits for explicit resume.
        var reopened = new OfflineRangeFixture(context, root.toFile());
        require(reopened.pausedBytes() == CUT, "paused offset was not recovered after reopen");
        requirePaused(part, finalPath, prefix);

        var receipt = root.resolve(MEDIA + ".checkpoint");
        var saved = Files.readAllBytes(receipt);
        var canonical = new String(saved, StandardCharsets.US_ASCII);
        for (var field : List.of("fixture-server", "fixture-viewer", "second", "captured", ETAG, "1024")) {
            require(canonical.contains("|" + field + "|"), "missing checkpoint field");
            Files.write(receipt, canonical.replace("|" + field + "|", "|foreign|").getBytes(StandardCharsets.US_ASCII));
            refuseReopen(context, root);
            require(reopened.transfer(deniedPort, NEVER) == INTEGRITY, "stale receipt issued a request");
        }
        Files.write(receipt, Arrays.copyOf(saved, saved.length - 1));
        refuseReopen(context, root);
        Files.delete(receipt);
        refuseReopen(context, root);
        Files.write(receipt, saved);
        Files.write(finalPath, clip);
        refuseReopen(context, root);
        require(Arrays.equals(Files.readAllBytes(finalPath), clip), "recovery deleted the completed file");
        Files.delete(finalPath);
        var corrupt = clip.clone();
        corrupt[corrupt.length - 1] ^= 1;
        var badReplies = List.of(
                new Reply("206 Partial Content", "bytes 1023-2506/2507", ETAG, 1484, new byte[0]),
                new Reply("206 Partial Content", RANGE, "\"another\"", suffix.length, new byte[0]),
                new Reply("206 Partial Content", RANGE, ETAG + "\r\nContent-Type: multipart/byteranges; boundary=v", suffix.length, suffix),
                new Reply("416 Range Not Satisfiable", "bytes */2507", ETAG, 0, new byte[0]),
                new Reply("206 Partial Content", RANGE, ETAG, suffix.length, Arrays.copyOf(suffix, 600)),
                new Reply("200 OK", null, ETAG, SIZE, corrupt));
        var expected = List.of(RESPONSE, RESPONSE, RESPONSE, RESPONSE, BODY, INTEGRITY);
        for (int i = 0; i < badReplies.size(); i++) {
            var result = exchange(reopened, CUT, badReplies.get(i), NEVER);
            require(result == expected.get(i), "negative Range case " + i + " returned " + result);
            requirePaused(part, finalPath, prefix);
        }
        var wrongPrefix = prefix.clone();
        wrongPrefix[0] ^= 1;
        Files.write(part, wrongPrefix);
        refuseReopen(context, root);
        require(reopened.transfer(deniedPort, NEVER) == INTEGRITY, "changed prefix started a request");
        Files.write(part, prefix);
        require(exchange(reopened, CUT, valid, bytes -> bytes == 2048) == PAUSED, "206 did not pause again");
        require(reopened.pausedBytes() == 2048 && !Files.exists(finalPath), "206 pause published media");
        var secondReceipt = Files.readAllBytes(receipt);
        Files.write(receipt, saved); // interrupted second pause: new part with the old receipt
        refuseReopen(context, root);
        Files.write(receipt, secondReceipt);
        reopened = new OfflineRangeFixture(context, root.toFile());
        require(reopened.pausedBytes() == 2048, "second pause was not persisted");
        var last = new Reply("206 Partial Content", "bytes 2048-2506/2507", ETAG, SIZE - 2048,
                Arrays.copyOfRange(clip, 2048, SIZE));
        require(exchange(reopened, 2048, last, NEVER) == READY, "valid range did not commit");
        require(!Files.exists(part) && Files.size(finalPath) == SIZE, "valid Range left staging or wrong size");

        var complete = Files.readAllBytes(receipt);
        Files.write(receipt, secondReceipt); // interrupted commit cannot grant playback
        refuseReopen(context, root);
        Files.write(receipt, complete);
        require(new OfflineRangeFixture(context, root.toFile()).getCompleted(), "completion not recovered");

        // A complete 200 in reply to a resume must start at byte zero.
        var restartRoot = Files.createDirectory(context.getFilesDir().toPath().resolve("viora-download-smoke-" + UUID.randomUUID()));
        try {
            var restart = new OfflineRangeFixture(context, restartRoot.toFile());
            require(exchange(restart, 0, initial, bytes -> bytes == CUT) == PAUSED, "restart setup did not pause");
            require(exchange(restart, CUT, new Reply("200 OK", null, ETAG, SIZE, clip), NEVER) == READY,
                    "fresh 200 response was not committed from byte zero");
            require(!Files.exists(restartRoot.resolve(MEDIA + ".part"))
                    && Arrays.equals(Files.readAllBytes(restartRoot.resolve(MEDIA)), Files.readAllBytes(finalPath)),
                    "fresh 200 was appended or left an orphan prefix");
        } finally {
            try (var files = Files.newDirectoryStream(restartRoot)) {
                for (var file : files) Files.delete(file);
            }
            Files.delete(restartRoot);
        }
    }

    private static void refuseReopen(Context context, Path root) {
        try {
            new OfflineRangeFixture(context, root.toFile());
        } catch (IllegalStateException expected) {
            return;
        }
        throw new IllegalStateException("invalid or uncommitted task recovered after restart");
    }

    private static void requirePaused(Path part, Path finalPath, byte[] original) throws Exception {
        require(!Files.exists(finalPath) && Files.size(part) == CUT && Arrays.equals(Files.readAllBytes(part), original),
                "failed transfer changed the saved prefix or published media");
        try (var staging = Files.newDirectoryStream(part.getParent(), "range-*")) {
            require(!staging.iterator().hasNext(), "transfer leaked a staged file");
        }
    }

    private static OfflineRangeFixture.Result exchange(OfflineRangeFixture transfer, int offset,
            Reply reply, LongPredicate pause) throws Exception {
        return exchange(transfer, offset, reply, pause, new OfflineRangeFixture.Attempt());
    }

    private static OfflineRangeFixture.Result exchange(OfflineRangeFixture transfer, int offset,
            Reply reply, LongPredicate pause, OfflineRangeFixture.Attempt attempt) throws Exception {
        try (var server = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"))) {
            server.setSoTimeout(2000);
            var served = new FutureTask<Void>(() -> {
                serve(server, offset, reply, null);
                return null;
            });
            start(served);
            var result = transfer.transfer(server.getLocalPort(), pause, attempt);
            served.get(2, TimeUnit.SECONDS);
            return result;
        }
    }

    /** The socket serves a real 200, stalling after one chunk until the D-pad action. */
    static final class Controls implements AutoCloseable {
        private final ServerSocket server;
        private final FutureTask<Void> served;
        private final CountDownLatch gate = new CountDownLatch(1);

        enum Mode { PAUSE_ONLY, START_AND_RESUME, RESUME_ONLY }

        Controls(byte[] clip, Mode mode) throws Exception {
            server = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"));
            server.setSoTimeout(8000);
            served = new FutureTask<>(() -> {
                if (mode != Mode.RESUME_ONLY) serve(server, 0, new Reply("200 OK", null, ETAG, SIZE, clip), gate);
                if (mode != Mode.PAUSE_ONLY) serve(server, CUT, new Reply("206 Partial Content", RANGE, ETAG, SIZE - CUT,
                        Arrays.copyOfRange(clip, CUT, SIZE)), null);
                return null;
            });
            if (mode != Mode.RESUME_ONLY) start(served);
        }

        void armAfterQuietReopen() throws Exception {
            // Bound already, but nothing should be queued until the user selects Resume.
            server.setSoTimeout(120);
            try (var unexpected = server.accept()) {
                throw new IllegalStateException("reopening a paused download contacted its source");
            } catch (java.net.SocketTimeoutException expected) {
                server.setSoTimeout(8000);
                start(served);
            }
        }

        int port() { return server.getLocalPort(); }
        void release() { gate.countDown(); }
        void verify() throws Exception { served.get(3, TimeUnit.SECONDS); }
        @Override public void close() throws java.io.IOException {
            release();
            server.close();
        }
    }

    private static void start(FutureTask<Void> served) {
        var thread = new Thread(served, "viora-range-loopback");
        thread.setDaemon(true);
        thread.start();
    }

    private static void serve(ServerSocket server, int offset, Reply reply, CountDownLatch gate) throws Exception {
        try (Socket socket = server.accept()) {
            socket.setSoTimeout(1500);
            var input = new BufferedReader(new InputStreamReader(socket.getInputStream(), StandardCharsets.US_ASCII));
            require("GET /viora-download-fixture HTTP/1.1".equals(input.readLine()), "unexpected fixture request");
            var headers = new HashMap<String, String>();
            for (int i = 0; ; i++) {
                String line = input.readLine();
                require(line != null && i < 24, "incomplete fixture request");
                if (line.isEmpty()) break;
                int colon = line.indexOf(':');
                require(colon > 0 && headers.put(line.substring(0, colon).toLowerCase(java.util.Locale.ROOT),
                        line.substring(colon + 1).trim()) == null, "ambiguous fixture request");
            }
            require("identity".equals(headers.get("accept-encoding")) && !headers.containsKey("authorization"),
                    "fixture request did not isolate its representation and identity");
            require(offset > 0
                    ? ("bytes=" + offset + "-").equals(headers.get("range")) && ETAG.equals(headers.get("if-range"))
                    : !headers.containsKey("range") && !headers.containsKey("if-range"),
                    "unexpected Range or If-Range in fixture request");
            var raw = "HTTP/1.1 " + reply.status + "\r\nConnection: close\r\nContent-Length: " + reply.length
                    + "\r\nETag: " + reply.tag + "\r\n"
                    + (reply.range == null ? "" : "Content-Range: " + reply.range + "\r\n") + "\r\n";
            var output = socket.getOutputStream();
            output.write(raw.getBytes(StandardCharsets.US_ASCII));
            if (gate == null) {
                output.write(reply.body);
                output.flush(); // Closing the socket deterministically truncates malformed cases.
            } else {
                output.write(reply.body, 0, CUT);
                output.flush();
                require(gate.await(4, TimeUnit.SECONDS), "D-pad control was not pressed");
                // Release a blocked read only after Pause (or detach). The consumer must
                // not append this suffix to a paused or cancelled prefix.
                try {
                    output.write(reply.body, CUT, SIZE - CUT);
                    output.flush();
                } catch (java.io.IOException closedByClient) {
                    // A paused or detached client may already have closed its socket.
                }
            }
        }
    }

    private static void require(boolean condition, String message) {
        if (!condition) throw new IllegalStateException(message);
    }
}
