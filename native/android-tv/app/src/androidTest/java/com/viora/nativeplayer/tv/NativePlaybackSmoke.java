package com.viora.nativeplayer.tv;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.Intent;
import android.content.IntentFilter;
import android.graphics.Bitmap;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.KeyEvent;
import android.widget.TextView;
import android.view.PixelCopy;
import android.view.SurfaceView;

import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.ui.PlayerView;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.Proxy;
import java.net.URL;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;
import java.util.List;
import java.util.UUID;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;

/** Isolated emulator test; no account data or framebuffer images leave the process. */
@androidx.annotation.OptIn(markerClass = androidx.media3.common.util.UnstableApi.class)
public final class NativePlaybackSmoke extends Instrumentation {
    private String handoffPort;
    private String subtitlePhase;
    private String subtitleShortcutPhase;
    private String subtitleExtractorPhase;
    private String subtitleDurationComparePhase;
    private String audioPhase;
    private String searchPhase;
    private String seekImportUiPhase;
    private String providerDraftUiPhase;
    private String readOnlyLibraryUiPhase;
    private String httpsPhase;
    private String httpsCatalogPhase;
    private String httpsResumePhase;
    private String verifiedLease;
    private String httpsPort;
    private String httpsCert;
    private String downloadPhase;
    private String downloadId;
    private final AtomicReference<Runnable> beforePlaybackCreate = new AtomicReference<>();

    @Override public void callActivityOnCreate(Activity activity, Bundle state) {
        if (activity instanceof PlaybackActivity) {
            var change = beforePlaybackCreate.getAndSet(null);
            if (change != null) change.run();
        }
        super.callActivityOnCreate(activity, state);
    }

    @Override public void onCreate(Bundle arguments) {
        super.onCreate(arguments);
        if (arguments != null && arguments.containsKey("readOnlyLibraryUiPhase")) {
            readOnlyLibraryUiPhase = arguments.getString("readOnlyLibraryUiPhase", "");
        }
        if (arguments != null && arguments.containsKey("providerDraftUiPhase")) {
            providerDraftUiPhase = arguments.getString("providerDraftUiPhase", "");
        }
        if (arguments != null && arguments.containsKey("seekImportUiPhase")) {
            seekImportUiPhase = arguments.getString("seekImportUiPhase", "");
        }
        if (arguments != null && arguments.containsKey("handoffPort")) {
            handoffPort = arguments.getString("handoffPort", "");
        }
        if (arguments != null && arguments.containsKey("searchPhase")) {
            searchPhase = arguments.getString("searchPhase", "");
        }
        if (arguments != null && arguments.containsKey("audioPhase")) {
            audioPhase = arguments.getString("audioPhase", "");
        }
        if (arguments != null && arguments.containsKey("subtitleDurationComparePhase")) {
            subtitleDurationComparePhase = arguments.getString("subtitleDurationComparePhase", "");
        }
        if (arguments != null && arguments.containsKey("subtitleExtractorPhase")) {
            subtitleExtractorPhase = arguments.getString("subtitleExtractorPhase", "");
        }
        if (arguments != null && arguments.containsKey("subtitleShortcutPhase")) {
            subtitleShortcutPhase = arguments.getString("subtitleShortcutPhase", "");
        }
        if (arguments != null && arguments.containsKey("subtitlePhase")) {
            subtitlePhase = arguments.getString("subtitlePhase", "");
        }
        if (arguments != null && arguments.containsKey("downloadPhase")) {
            downloadPhase = arguments.getString("downloadPhase", "");
            downloadId = arguments.getString("downloadId");
        }
        if (arguments != null && (arguments.containsKey("httpsDecodePhase") || arguments.containsKey("httpsCatalogPhase") ||
                arguments.containsKey("vioraHttpsPort") || arguments.containsKey("vioraHttpsCert") ||
                arguments.containsKey("vioraVerifiedLease") || arguments.containsKey("httpsResumePhase"))) {
            httpsPhase = arguments.getString("httpsDecodePhase", "");
            httpsCatalogPhase = arguments.getString("httpsCatalogPhase", "");
            httpsResumePhase = arguments.getString("httpsResumePhase", "");
            verifiedLease = arguments.getString("vioraVerifiedLease", "");
            httpsPort = arguments.getString("vioraHttpsPort", "");
            httpsCert = arguments.getString("vioraHttpsCert", "");
        }
        start();
    }

    private String phase = "library navigation and playback settings";

    @Override public void onStart() {
        var result = new Bundle();
        try {
            if (subtitleDurationComparePhase != null) {
                phase = "real keys on two eager Media3 subtitle duration arms";
                require("verify".equals(subtitleDurationComparePhase) && subtitleExtractorPhase == null &&
                        subtitleShortcutPhase == null && readOnlyLibraryUiPhase == null && providerDraftUiPhase == null &&
                        seekImportUiPhase == null && httpsPort == null && handoffPort == null &&
                        searchPhase == null && audioPhase == null && subtitlePhase == null &&
                        downloadPhase == null, "expected an isolated subtitle playback comparator");
                try (var encoded = getContext().getAssets().open("audio-switch.mp4.b64")) {
                    var observation = SubtitlePlaybackDurationSmoke.run(this, AudioSwitchSmoke.decode(encoded.readAllBytes()));
                    result.putString("viora_subtitle_duration_frozen", observation.getFrozen());
                    result.putString("viora_subtitle_duration_frozen_detail", observation.getFrozenDetail());
                    result.putString("viora_subtitle_duration_forwarded_detail", observation.getForwardedDetail());
                }
                result.putString("viora_subtitle_duration_compare", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (subtitleExtractorPhase != null) {
                phase = "Media3 independent WebVTT extractor duration control";
                require("verify".equals(subtitleExtractorPhase) && subtitleShortcutPhase == null &&
                        readOnlyLibraryUiPhase == null && providerDraftUiPhase == null &&
                        seekImportUiPhase == null && httpsPort == null && handoffPort == null &&
                        searchPhase == null && audioPhase == null && subtitlePhase == null &&
                        downloadPhase == null, "expected an isolated subtitle extractor probe");
                SubtitleExtractorControl.run(this);
                result.putString("viora_subtitle_extractor_control", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (subtitleShortcutPhase != null) {
                phase = "Media3 keyboard C and actual subtitle cues";
                require("verify".equals(subtitleShortcutPhase) && readOnlyLibraryUiPhase == null &&
                        providerDraftUiPhase == null && seekImportUiPhase == null && httpsPort == null &&
                        handoffPort == null && searchPhase == null && audioPhase == null &&
                        subtitlePhase == null && downloadPhase == null, "expected an isolated subtitle shortcut probe");
                try (var encoded = getContext().getAssets().open("audio-switch.mp4.b64")) {
                    SubtitleShortcutSmoke.run(this, AudioSwitchSmoke.decode(encoded.readAllBytes()));
                }
                result.putString("viora_subtitle_shortcut", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (readOnlyLibraryUiPhase != null) {
                phase = "read-only Library first page via D-pad and typed in-process fixture";
                require("verify".equals(readOnlyLibraryUiPhase) && providerDraftUiPhase == null &&
                        seekImportUiPhase == null && httpsPort == null && handoffPort == null &&
                        searchPhase == null && audioPhase == null && subtitlePhase == null && downloadPhase == null,
                        "expected an isolated read-only Library UI probe");
                ReadOnlyLibraryUiSmoke.run(this);
                result.putString("viora_readonly_library_ui", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (providerDraftUiPhase != null) {
                phase = "Library provider drafts via D-pad and real framework dialogs";
                require("verify".equals(providerDraftUiPhase) && httpsPort == null && handoffPort == null &&
                        searchPhase == null && audioPhase == null && subtitlePhase == null &&
                        downloadPhase == null && seekImportUiPhase == null, "expected an isolated provider draft UI probe");
                ProviderDraftUiSmoke.run(this);
                result.putString("viora_provider_draft_ui", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (seekImportUiPhase != null) {
                phase = "seek import via mocked local document chooser";
                require("verify".equals(seekImportUiPhase) && httpsPort == null && handoffPort == null &&
                        searchPhase == null && audioPhase == null && subtitlePhase == null && downloadPhase == null,
                        "expected an isolated seek import UI probe");
                SeekImportUiSmoke.run(this);
                result.putString("viora_seek_import_ui", "passed");
                result.putString("viora_seek_import_picker", "mocked");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (httpsPort != null) {
                boolean decoder = "verify".equals(httpsPhase) && httpsCatalogPhase.isEmpty();
                boolean catalog = "verify".equals(httpsCatalogPhase) && httpsPhase.isEmpty();
                boolean verified = "1".equals(verifiedLease);
                boolean resume = verified && httpsPhase.isEmpty() && httpsCatalogPhase.isEmpty()
                        && HttpsResumeSmoke.accepts(httpsResumePhase);
                require((verified || verifiedLease.isEmpty()) &&
                        (resume || ((decoder || catalog) && httpsResumePhase.isEmpty())) &&
                        searchPhase == null && audioPhase == null &&
                        subtitlePhase == null && downloadPhase == null && handoffPort == null,
                        "expected an isolated HTTPS probe");
                if (resume) {
                    phase = "synthetic HTTPS explicit start or validated resume";
                    var outcome = HttpsResumeSmoke.run(this, httpsPort, httpsCert, httpsResumePhase);
                    result.putString("viora_https_resume", httpsResumePhase);
                    result.putString("viora_https_resume_outcome", outcome);
                    result.putString("viora_https_resume_focus", "passed");
                    finish(Activity.RESULT_OK, result);
                    return;
                }
                if (catalog) {
                    phase = "synthetic HTTPS catalog, explicit version and Back focus";
                    HttpsCatalogSmoke.run(this, httpsPort, httpsCert, verified);
                    result.putString("viora_https_catalog_playback", "passed");
                    result.putString("viora_https_catalog_focus", "passed");
                } else {
                    phase = "synthetic HTTPS decoder and seek";
                    HttpsDecodeSmoke.run(this, httpsPort, httpsCert, verified);
                    result.putString("viora_https_decode", "passed");
                    result.putString("viora_https_seek", "passed");
                }
                if (verified) result.putString("viora_https_verified_lease", catalog ? "catalog" : "decoder");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (searchPhase != null) {
                phase = "loaded catalog search";
                require("verify".equals(searchPhase) && audioPhase == null && subtitlePhase == null &&
                        downloadPhase == null && handoffPort == null, "expected an isolated search probe");
                verifyCatalogSearch();
                result.putString("viora_catalog_search", "passed");
                result.putString("viora_search_playback", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (audioPhase != null) {
                phase = "Media3 audio selection";
                require("verify".equals(audioPhase) && subtitlePhase == null &&
                        downloadPhase == null && handoffPort == null, "expected an isolated audio probe");
                verifyAudioSwitch();
                result.putString("viora_audio_switch", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (subtitlePhase != null) {
                phase = "default subtitle settings";
                require("verify".equals(subtitlePhase) && downloadPhase == null && handoffPort == null,
                        "expected an isolated default subtitle probe");
                verifyDefaultSubtitles();
                result.putString("viora_default_subtitle", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (downloadPhase != null) {
                phase = "Downloads: process restart " + downloadPhase;
                verifyDownloadRestart(result);
                result.putString("viora_download_pid", Integer.toString(android.os.Process.myPid()));
                finish(Activity.RESULT_OK, result);
                return;
            }
            if (handoffPort != null) {
                phase = "shared provider handoff";
                verifyHandoff(handoffPort);
                result.putString("viora_handoff_tv", "passed");
                finish(Activity.RESULT_OK, result);
                return;
            }
            verifyShell();
            phase = "asynchronous catalog preview";
            verifySnapshotLibraryUi();
            verifyOfflineDownloadsUi();
            result.putString("stream", "\nViora: TV navigation, buffer and seek settings, catalog safety, network catalog rejected a failed second page and recovered on reopen, network catalog rendered from two pages, native fixture login and movie view binding verified, catalog-issued identity drove playback and stop, and Media3 nonblank frame verified. D-pad movie selection and return focus verified. Catalog playback window fetched and applied the 250 ms fixture resume with a fresh same-account ticket. Another account read zero and mismatched ticket was refused. Separate Media3 provider resume settled at 250 ms. Zero, missing, wrong-item and out-of-clip progress did not seek. App exit reported the actual player position; the App negotiated a new fixture playback session on reopen, resumed at the saved position and refused the old stream. Synthetic stop endpoint accepted one matching report and isolated account readback. Lost stop acknowledgment reconciled by readback without replay. Distinct nonzero account bookmarks survived ticket switching. Unknown provider progress allowed playback but preserved the previous bookmark; an explicit zero allowed stop reporting. D-pad reached catalog row 21 without refetch and Back restored library focus. Numpad 5 sought to 50% without starting playback. Media Stop discarded a pending seek and preserved the actual position. Continue Watching read the saved 125 ms without per-item requests and rejected incomplete or foreign feeds.\n"
                    + "History D-pad resumed at 175 ms, saved 125 ms and restored row focus.\n"
                    + "History: Resume first, Recently Played deduped, partial failure preserved, no extra playback requests.\n"
                    + "Favorites: complete pages grouped in order, failed and foreign pages rejected, D-pad browsing read-only.\n"
                    + "Downloads: exact local media source and nonblank Media3 frame, replacement and malformed metadata refused, D-pad focus restored.\n");
            result.putString("viora_range_transfer", "passed");
            result.putString("viora_download_controls", "passed");
            result.putString("viora_native_smoke", "passed");
            finish(Activity.RESULT_OK, result);
        } catch (Exception | LinkageError failure) {
            android.util.Log.e("VioraTvSmoke", "Test failed: " + phase, failure);
            result.putString("stream", "\nViora native smoke failed (" + phase + "): " + failure.getMessage() + "\n");
            result.putString(handoffPort == null ? "viora_native_smoke" : "viora_handoff_tv", "failed");
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    // Separate transport probe: the host keeps one in-memory fixture alive across both clients.
    private static void verifyHandoff(String value) {
        require(value.matches("[1-9][0-9]{3,4}"), "expected a decimal handoff port");
        int port = Integer.parseInt(value);
        require(port >= 1024 && port <= 65535, "handoff port out of range");
        RustCore.INSTANCE.checkAbi();
        var viewer = new PreviewIdentity("fixture-user-id", "fixture-tv-token");
        var movie = new PreviewSelection("a", port, "second", viewer).resolve();
        require(movie != null, "TV could not resolve the shared movie version");
        require(movie.readResumeTicks() == 2_500_000L, "TV did not read the Windows bookmark");
        require(movie.reportStopped(175) == PreviewMovie.StopResult.ACKNOWLEDGED,
                "host did not acknowledge the TV rewind");
        require(movie.readResumeTicks() == 1_750_000L, "TV rewind was not persisted");

        var mismatch = new PreviewIdentity("fixture-other-id", viewer.getTicket());
        var source = new EmbySourceDecoder.Source("second", "visit-tv", null);
        require(new PreviewMovie("a", port, source, mismatch).readResumeTicks() == -1L,
                "TV ticket returned a bookmark for the wrong account");
    }

    // Instrumentation.sendKeyDownUpSync creates independent events whose
    // default down times are filled in separately by sendKeySync.
    private void sendBackPress() {
        long down = SystemClock.uptimeMillis();
        sendKeySync(new KeyEvent(down, down, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_BACK, 0));
        sendKeySync(new KeyEvent(down, SystemClock.uptimeMillis(), KeyEvent.ACTION_UP, KeyEvent.KEYCODE_BACK, 0));
    }

    private void verifySnapshotLibraryUi() throws Exception {
        var root = new java.io.File(getTargetContext().getFilesDir(), MainActivityKt.PREVIEW_CATALOG_DIRECTORY);
        require(root.mkdir(), "preview test needs a clean isolated directory");
        Activity activity = null;
        try {
            var rows = java.util.List.of(new CatalogRefresh.Row("movie", "Fixture Movie", "Movie"),
                    new CatalogRefresh.Row("sample-two", "Fixture Series", "Series"));
            new CatalogSnapshotStore(root).write(new CatalogRefresh.Result.Published(
                    MainActivityKt.PREVIEW_CATALOG_SCOPE, rows));
            var intent = new Intent(getTargetContext(), MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                    .putExtra(MainActivityKt.PREVIEW_CATALOG_EXTRA, true);
            activity = startActivitySync(intent);
            awaitShell(activity, R.string.title, R.id.open);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitTab(activity, R.string.title, R.string.nav_home);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitTab(activity, R.string.nav_library);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, R.id.local_library_add);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, R.id.local_library_sample);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, R.id.preview_catalog_card);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitShell(activity, R.string.preview_catalog_card, R.id.preview_catalog_first);
            var owner = activity;
            var visible = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> {
                var row = (TextView) owner.findViewById(R.id.preview_catalog_first);
                visible.set(row != null && row.isShown() && row.getText().toString().equals("Fixture Movie"));
            });
            require(visible.get(), "saved provider row did not become visible");
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            runOnMainSync(() -> visible.set(((TextView) owner.findViewById(R.id.status)).getText().toString()
                    .contentEquals(owner.getText(R.string.preview_catalog_unavailable))));
            require(visible.get(), "offline snapshot acquired playback authority");
            awaitShell(activity, R.string.preview_catalog_card, R.id.preview_catalog_first);
            sendBackPress();
            awaitShell(activity, R.string.nav_library, R.id.preview_catalog_card);

            // Move away during the same UI turn that starts the read. The completion cannot have run yet.
            runOnMainSync(() -> {
                var tabs = (android.widget.LinearLayout) owner.findViewById(R.id.home_tabs);
                owner.findViewById(R.id.preview_catalog_card).performClick();
                tabs.getChildAt(1).requestFocus();
            });
            awaitView(activity, R.id.preview_catalog_first);
            awaitTab(activity, R.string.preview_catalog_card, R.string.nav_library);
            sendBackPress();
            awaitTab(activity, R.string.nav_library);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, R.id.preview_catalog_card);

            // Cancel while the result is still queued, then reopen to verify the replacement read.
            runOnMainSync(() -> {
                owner.findViewById(R.id.preview_catalog_card).performClick();
                long at = SystemClock.uptimeMillis();
                owner.dispatchKeyEvent(new KeyEvent(at, at, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_BACK, 0));
                owner.dispatchKeyEvent(new KeyEvent(at, at, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_BACK, 0));
            });
            awaitShell(activity, R.string.nav_library, R.id.preview_catalog_card);
            byte[] clip = loadClip();
            try (var fixture = new LoopbackClip(clip)) {
                runOnMainSync(() -> ((MainActivity) owner).bindPreviewLibrary(new PreviewLibrary(fixture.server.getLocalPort())));
                phase = "native network catalog failed second page";
                fixture.failPreviewSecondPage = true;
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                var rejected = new java.util.concurrent.atomic.AtomicBoolean();
                long failureDeadline = SystemClock.uptimeMillis() + 5_000;
                do {
                    runOnMainSync(() -> {
                        var status = (TextView) owner.findViewById(R.id.status);
                        var close = owner.findViewById(R.id.preview_catalog_close);
                        rejected.set(status.getText().toString().contentEquals(
                                owner.getText(R.string.preview_catalog_unreadable))
                                && close != null && close.isFocused()
                                && ((android.view.ViewGroup) close.getParent()).getChildCount() == 1
                                && owner.findViewById(R.id.preview_catalog_first) == null);
                    });
                    if (rejected.get()) break;
                    SystemClock.sleep(40);
                } while (SystemClock.uptimeMillis() < failureDeadline);
                require(rejected.get() && fixture.auth.logins.get() == 1 && fixture.auth.views.get() == 1
                                && fixture.previewPages.get() == 2,
                        "failed second page published rows or hid the failure; pages=" + fixture.previewPages.get());
                sendBackPress();
                awaitShell(activity, R.string.nav_library, R.id.preview_catalog_card);
                var saved = new CatalogSnapshotStore(root).read(MainActivityKt.PREVIEW_CATALOG_SCOPE);
                require(saved instanceof CatalogSnapshotStore.Read.Ready ready && ready.getRows().equals(rows),
                        "failed network catalog changed the saved snapshot");
                fixture.failPreviewSecondPage = false;
                phase = "native network catalog load after failure";
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                awaitNetworkMovies((MainActivity) owner);
                require(fixture.auth.logins.get() == 2 && fixture.auth.views.get() == 2 && fixture.previewPages.get() == 4,
                        "failed and successful catalog attempts did not each request two pages");
                phase = "provider fixture and playback frame";
                runSmoke((MainActivity) owner, clip, fixture);
            }
            verifyResumeFeed(clip);
            verifyPlayedFeed(clip);
            verifyCatalogLoginFailures(clip);
            phase = "catalog exit after playback";
            sendBackPress();
            awaitShell(activity, R.string.nav_library, R.id.preview_catalog_card);
            runOnMainSync(() -> ((MainActivity) owner).bindPreviewLibrary(null));
            verifyPagedPreview((MainActivity) owner, clip);
            verifyHistory((MainActivity) owner, clip);
            verifyFavoriteFeed(clip);
            verifyFavorites((MainActivity) owner, clip);
        } finally {
            if (activity != null) runOnMainSync(activity::finish);
            var files = root.listFiles();
            if (files != null) for (var file : files) {
                if (file.isFile()) java.nio.file.Files.deleteIfExists(file.toPath());
            }
            java.nio.file.Files.deleteIfExists(root.toPath());
        }
    }

    private void verifyPagedPreview(MainActivity owner, byte[] clip) throws Exception {
        phase = "D-pad paging across the first 20 movies";
        try (var fixture = new LoopbackClip(clip)) {
            fixture.largePreview = true;
            runOnMainSync(() -> owner.bindPreviewLibrary(new PreviewLibrary(fixture.server.getLocalPort())));
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            checkPreviewWindow(owner, 1, 20);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            checkPreviewWindow(owner, 21, 21);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            checkPreviewWindow(owner, 21, 21);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            waitForIdleSync();
            var unavailable = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> unavailable.set(((TextView) owner.findViewById(R.id.status))
                    .getText().toString().contentEquals(owner.getText(R.string.preview_catalog_unavailable))));
            require(unavailable.get(), "movie 21 inherited the first movie's playback binding");
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_LEFT);
            checkPreviewWindow(owner, 1, 20);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            checkPreviewWindow(owner, 21, 21);
            sendBackPress();
            awaitShell(owner, R.string.nav_library, R.id.preview_catalog_card);
            require(fixture.auth.logins.get() == 1 && fixture.auth.views.get() == 1 && fixture.auth.itemAttempts.get() == 2,
                    "D-pad paging refetched the catalog");
        } finally {
            runOnMainSync(() -> owner.bindPreviewLibrary(null));
        }
    }

    private void verifyCatalogSearch() throws Exception {
        var intent = new Intent(getTargetContext(), MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                .putExtra(MainActivityKt.PREVIEW_CATALOG_EXTRA, true);
        var owner = (MainActivity) startActivitySync(intent);
        try (var fixture = new LoopbackClip(loadClip())) {
            fixture.largePreview = true;
            var library = new PreviewLibrary(fixture.server.getLocalPort());
            runOnMainSync(() -> owner.bindPreviewLibrary(library));
            awaitShell(owner, R.string.title, R.id.open);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitTab(owner, R.string.nav_library);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_library, R.id.local_library_add);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_library, R.id.preview_catalog_card);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            checkPreviewWindow(owner, 1, 20); // Never display the second window before searching it.
            phase = "only fresh gamepad Y opens search, without network";
            runOnMainSync(() -> {
                long now = SystemClock.uptimeMillis();
                int y = KeyEvent.KEYCODE_BUTTON_Y;
                owner.dispatchKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_UP, y, 0));
                owner.dispatchKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, y, 1));
            });
            checkPreviewWindow(owner, 1, 20);
            sendGamepadSearchKey();
            awaitShell(owner, R.string.nav_search, R.id.search_query);
            assertSearchTraffic(fixture, 1);
            sendBackPress();
            awaitTab(owner, R.string.nav_search);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_search, R.id.search_query);
            phase = "the focused editor leaves virtual gamepad Y to Android's Back fallback";
            setQuery(owner, "ＭＯＶＩＥ　２１", false);
            awaitSearch(owner, R.string.search_prompt, 0);
            var editor = new AtomicReference<TextView>();
            runOnMainSync(() -> editor.set((TextView) owner.getCurrentFocus()));
            // Android 36's Virtual.kcm (the injected device ID below) maps unhandled
            // BUTTON_Y to Back. If the shortcut consumes this press, Back cannot run.
            sendGamepadSearchKey();
            awaitTab(owner, R.string.nav_search);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_search, R.id.search_query);
            runOnMainSync(() -> require(editor.get() == owner.getCurrentFocus() &&
                    "ＭＯＶＩＥ　２１".contentEquals(editor.get().getText()),
                    "virtual gamepad Back replaced the editor or changed its query"));
            assertSearchTraffic(fixture, 1);

            phase = "explicit TV search reaches page two without another login";
            // The normal editor checks start with a known caret after leaving and reentering it.
            setQuery(owner, "ＭＯＶＩＥ　２１", false);
            awaitSearch(owner, R.string.search_prompt, 0);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_LEFT);
            var caret = new AtomicInteger(-1);
            runOnMainSync(() -> caret.set(((android.widget.EditText) owner.findViewById(R.id.search_query))
                    .getSelectionStart()));
            require(caret.get() == 7, "editor lost the left arrow");
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_search, R.id.search_submit);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitSearch(owner, R.string.search_count, 1);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_search, R.id.search_first);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitShell(owner, R.string.nav_search, R.id.search_first);
            var focused = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> focused.set(owner.getCurrentFocus() instanceof TextView title &&
                    title.isShown() && "Movie 21".contentEquals(title.getText()) && !title.isClickable()));
            require(focused.get(), "expected a focused read-only Movie 21 from the unrendered window");
            sendBackPress();
            awaitTab(owner, R.string.nav_search);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_search, R.id.search_query);
            setQuery(owner, "Movie 22", true);
            awaitSearch(owner, R.string.search_no_matches, 0);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitShell(owner, R.string.nav_search, R.id.search_clear);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitShell(owner, R.string.nav_search, R.id.search_query);
            awaitSearch(owner, R.string.search_prompt, 0);
            setQuery(owner, "　 ", true);
            awaitSearch(owner, R.string.search_prompt, 0);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitShell(owner, R.string.nav_search, R.id.search_query);
            setQuery(owner, "Movie 1", true);
            awaitSearch(owner, R.string.search_count, 11);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_search, R.id.search_first);
            // Focus, Enter, stray UP or long-held OK must not refresh the binding.
            awaitSearch(owner, R.string.search_play, 11);
            sendKeyDownUpSync(KeyEvent.KEYCODE_ENTER);
            runOnMainSync(() -> {
                long now = SystemClock.uptimeMillis();
                int ok = KeyEvent.KEYCODE_DPAD_CENTER;
                owner.dispatchKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_UP, ok, 0));
                owner.dispatchKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, ok, 0));
                owner.dispatchKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, ok, 1));
                owner.dispatchKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_UP, ok, 0));
            });
            awaitShell(owner, R.string.nav_search, R.id.search_first);
            assertSearchTraffic(fixture, 1);

            phase = "search rebind clears titles, query and focused results immediately";
            var cleared = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> {
                owner.bindPreviewLibrary(new PreviewLibrary(fixture.server.getLocalPort()));
                var field = (TextView) owner.findViewById(R.id.search_query);
                cleared.set(field != null && field.length() == 0 && owner.findViewById(R.id.search_first) == null);
            });
            require(cleared.get(), "new binding retained old data");
            awaitTab(owner, R.string.nav_search);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            setQuery(owner, "Movie 21", true);
            awaitSearch(owner, R.string.search_missing, 0);

            phase = "a failed page cannot keep or partially replace the loaded search scope";
            reloadFromSearch(owner);
            checkPreviewWindow(owner, 1, 20);
            sendBackPress();
            awaitShell(owner, R.string.nav_library, R.id.preview_catalog_card);
            fixture.failPreviewSecondPage = true;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_close);
            awaitSearch(owner, R.string.preview_catalog_unreadable, 0);
            openSearchFromPreview(owner);
            setQuery(owner, "Movie 1", true);
            awaitSearch(owner, R.string.search_missing, 0);
            assertSearchTraffic(fixture, 3);
            verifySearchPlayback(owner, fixture);
        } finally {
            runOnMainSync(owner::finish);
        }
    }

    private void reloadFromSearch(MainActivity owner) throws Exception {
        sendBackPress();
        awaitTab(owner, R.string.nav_search);
        // Skip unrelated Favorites/History hover logins so exact HTTP counts are deterministic.
        runOnMainSync(() -> ((android.view.ViewGroup) owner.findViewById(R.id.home_tabs))
                .getChildAt(1).requestFocus());
        awaitTab(owner, R.string.nav_library);
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
        awaitShell(owner, R.string.nav_library, R.id.preview_catalog_card);
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
    }

    private void verifySearchPlayback(MainActivity owner, LoopbackClip fixture) throws Exception {
        phase = "focused Movie, series, and query submit are all traffic-free";
        fixture.failPreviewSecondPage = false;
        fixture.largePreview = false;
        reloadFromSearch(owner);
        awaitNetworkMovies(owner);
        openSearchFromPreview(owner);
        setQuery(owner, "Fixture", true);
        awaitSearch(owner, R.string.search_count, 2);
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
        awaitShell(owner, R.string.nav_search, R.id.search_first);
        awaitSearch(owner, R.string.search_play, 2);
        var movie = new AtomicReference<TextView>();
        var seriesId = new AtomicInteger();
        runOnMainSync(() -> {
            var row = (TextView) owner.getCurrentFocus();
            if ("Fixture Live Movie".contentEquals(row.getText()) &&
                    owner.findViewById(row.getNextFocusDownId()) instanceof TextView series &&
                    "Fixture Series".contentEquals(series.getText())) {
                movie.set(row);
                seriesId.set(series.getId());
            }
        });
        require(movie.get() != null, "wrong search result identity or order");
        var monitor = addMonitor(PlaybackActivity.class.getName(), null, false);
        try {
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_search, seriesId.get());
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitShell(owner, R.string.nav_search, seriesId.get());
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitShell(owner, R.string.nav_search, R.id.search_first);
            assertSearchTraffic(fixture, 4);

            phase = "search lost focus during revalidation; repeated OK cannot queue another play";
            fixture.holdSearchPage = true;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            require(fixture.pageWaiting.await(3, TimeUnit.SECONDS), "OK never revalidated the last page");
            // Run the duplicate key pair and both focus transitions in one UI turn.
            runOnMainSync(() -> {
                owner.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_DPAD_CENTER));
                owner.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_DPAD_CENTER));
                owner.findViewById(seriesId.get()).requestFocus();
                movie.get().requestFocus();
            });
            fixture.auth.mode = CatalogLogin.Mode.FOREIGN_USER;
            fixture.pageRelease.countDown();

            phase = "foreign account and same ID with changed title fail before PlaybackInfo";
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitSearch(owner, R.string.preview_catalog_unavailable, 2);
            require(fixture.auth.logins.get() == 6 && fixture.totalRequests.get() == 21,
                    "stale selection, double activation or foreign account reached an unexpected route");
            fixture.auth.mode = CatalogLogin.Mode.OK;
            fixture.largePreview = true;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitSearch(owner, R.string.search_play, 2);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitSearch(owner, R.string.preview_catalog_unavailable, 2);
            require(monitor.getHits() == 0 && fixture.totalRequests.get() == 25,
                    "changed title negotiated a source or launched a player");

            phase = "D-pad search plays only the authorized sample/version and renders a nonblank frame";
            fixture.largePreview = false;
            fixture.release();
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            var player = waitForMonitorWithTimeout(monitor, 5000);
            require(player != null && monitor.getHits() == 1, "expected exactly one search player");
            waitForIdleSync();
            var expected = Uri.parse(fixture.base() + "/stream.mp4?MediaSourceId=second&PlaySessionId=visit");
            verifyDecodedFrame(player, expected);
            require(fixture.auth.logins.get() == 8 && fixture.auth.views.get() == 7 &&
                    fixture.previewPages.get() == 14 && fixture.requests.get() > 0 &&
                    player.getIntent().getLongExtra(MainActivityKt.PREVIEW_RESUME_TICKS, -1) == 2_500_000L,
                    "search play did not use a fresh complete catalog and same-account progress");
            phase = "Back restores the original search query and Movie row after one accepted stop";
            prepareExitAt125Ms(player, (PlayerView) player.findViewById(R.id.video), fixture);
            sendBackPress();
            awaitShell(owner, R.string.nav_search, R.id.search_first);
            awaitStopReport(fixture);
            var restored = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> restored.set(owner.getCurrentFocus() == movie.get() &&
                    "Fixture".contentEquals(((TextView) owner.findViewById(R.id.search_query)).getText()) &&
                    "Fixture Live Movie".contentEquals(movie.get().getText())));
            require(restored.get() && fixture.viewerTicks.get() == 1_250_000L &&
                    fixture.auth.logins.get() == 8, "stop, search focus or binding changed on return");
        } finally {
            fixture.pageRelease.countDown();
            fixture.release();
            removeMonitor(monitor);
        }
    }

    private void sendGamepadSearchKey() {
        long down = SystemClock.uptimeMillis();
        for (int action : new int[]{KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP}) {
            sendKeySync(new KeyEvent(down, SystemClock.uptimeMillis(), action, KeyEvent.KEYCODE_BUTTON_Y,
                    0, 0, android.view.KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_GAMEPAD));
        }
    }

    private void openSearchFromPreview(MainActivity owner) throws Exception {
        sendBackPress();
        awaitShell(owner, R.string.nav_library, R.id.preview_catalog_card);
        sendBackPress();
        awaitTab(owner, R.string.nav_library);
        runOnMainSync(() -> ((android.view.ViewGroup) owner.findViewById(R.id.home_right))
                .getChildAt(1).requestFocus());
        awaitTab(owner, R.string.nav_library, R.string.nav_search);
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
        awaitShell(owner, R.string.nav_search, R.id.search_query);
    }

    private void setQuery(MainActivity owner, String query, boolean ime) throws Exception {
        awaitShell(owner, R.string.nav_search, R.id.search_query);
        runOnMainSync(() -> {
            var field = (android.widget.EditText) owner.findViewById(R.id.search_query);
            field.setText(query);
            field.setSelection(query.length());
            if (ime) field.onEditorAction(android.view.inputmethod.EditorInfo.IME_ACTION_SEARCH);
        });
        if (ime) awaitShell(owner, R.string.nav_search, R.id.search_submit);
    }

    private void awaitSearch(MainActivity owner, int message, int count) {
        var ready = new java.util.concurrent.atomic.AtomicBoolean();
        var expected = owner.getString(message, count);
        long end = SystemClock.uptimeMillis() + 4000;
        do {
            runOnMainSync(() -> {
                var status = (TextView) owner.findViewById(R.id.status);
                var rows = (android.view.ViewGroup) owner.findViewById(R.id.search_results);
                ready.set(expected.contentEquals(status.getText()) &&
                        (rows == null ? message == R.string.preview_catalog_unreadable : rows.getChildCount() == count));
            });
            if (ready.get()) return;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < end);
        throw new IllegalStateException("expected search status=" + expected + ", rows=" + count);
    }

    private static void assertSearchTraffic(LoopbackClip fixture, int loads) {
        require(fixture.auth.logins.get() == loads && fixture.auth.views.get() == loads &&
                fixture.auth.itemAttempts.get() == 2 * loads && fixture.previewPages.get() == 2 * loads &&
                fixture.totalRequests.get() == 4 * loads, "search caused HTTP requests outside explicit library loads");
    }

    private void verifyPlayedFeed(byte[] clip) throws Exception {
        phase = "one History login, two independent bounded feeds";
        try (var fixture = new LoopbackClip(clip)) {
            var library = new PreviewLibrary(fixture.server.getLocalPort());
            fixture.feedMode = LoopbackClip.FeedMode.FAILED;
            fixture.playedBody = LoopbackClip.PLAYED_SAMPLE;
            var history = library.fetchHistory();
            require(history != null && history.getResume() == null && history.getPlayed().size() == 2
                            && history.getPlayed().get(0).getId().equals("movie")
                            && history.getPlayed().get(1).getId().equals("latest"),
                    "a failed resume read hid played rows, or the wrong copies survived");
            fixture.feedMode = LoopbackClip.FeedMode.OK;
            fixture.playedBody = LoopbackClip.playedPage(60);
            history = library.fetchHistory();
            require(history != null && history.getPlayed().size() == 60 && history.getResume() != null,
                    "60 played rows should be a valid first page");
            String empty = LoopbackClip.EMPTY_PLAYED;
            String padded = empty + " ".repeat(256 * 1024 - empty.length());
            fixture.playedBody = padded;
            history = library.fetchHistory();
            require(history != null && history.getPlayed().isEmpty(), "exact byte limit rejected");
            for (String invalid : new String[] {
                    padded + " ", LoopbackClip.playedPage(61), empty.replace(":0", ":1"),
                    LoopbackClip.PLAYED_SAMPLE.replace("\"Played\":true", "\"Played\":false"),
                    LoopbackClip.PLAYED_SAMPLE.replace("\"Played\":true", "\"Other\":true"),
                    LoopbackClip.PLAYED_SAMPLE.replace("\"older\"", "\"latest\"") }) {
                fixture.playedBody = invalid;
                history = library.fetchHistory();
                require(history != null && history.getPlayed() == null && history.getResume() != null,
                        "invalid played page published or discarded the valid resume section");
            }
            fixture.playedBody = LoopbackClip.PLAYED_SAMPLE.replace("\"Played\":true",
                    "\"UserId\":\"guest\",\"Played\":true");
            require(library.fetchHistory() == null, "wrong played owner retained a live History session");
            require(fixture.auth.logins.get() == fixture.feedReads.get()
                            && fixture.feedReads.get() == fixture.playedReads.get()
                            && fixture.nonFeedRequests.get() == 0,
                    "History fetched more than one login and two bounded windows per refresh");
        }
    }

    private void verifyFavoriteFeed(byte[] clip) throws Exception {
        phase = "complete favorites use one login, not per-item playback";
        try (var fixture = new LoopbackClip(clip)) {
            var library = new PreviewLibrary(fixture.server.getLocalPort());
            var rows = library.fetchFavorites(() -> false).getRows();
            require(rows != null && rows.size() == 2 && rows.get(0).getId().equals("film")
                            && rows.get(1).getId().equals("show") && fixture.auth.logins.get() == 1
                            && fixture.favoriteReads.get() == 2, "wrong favorite grouping or page count");
            for (String invalid : new String[] {
                    null, LoopbackClip.FAVORITE_PAGE_TWO.replace("\"StartIndex\":2", "\"StartIndex\":1"),
                    LoopbackClip.FAVORITE_PAGE_TWO.replace("\"TotalRecordCount\":4", "\"TotalRecordCount\":5"),
                    LoopbackClip.FAVORITE_PAGE_TWO.replace("\"copy\"", "\"film\""),
                    LoopbackClip.FAVORITE_PAGE_TWO.replace("\"IsFavorite\":true", "\"IsFavorite\":false"),
                    LoopbackClip.FAVORITE_PAGE_TWO.replace("\"IsFavorite\":true", "\"Played\":true"),
                    LoopbackClip.FAVORITE_PAGE_TWO.replace("\"IsFavorite\":true", "\"IsFavorite\":\"true\""),
                    LoopbackClip.FAVORITE_PAGE_TWO.replace("\"Movie\"", "\"Episode\""),
                    "{\"TotalRecordCount\":4,\"Items\":[]}"}) {
                fixture.favoriteNext = invalid;
                var rejected = library.fetchFavorites(() -> false);
                require(rejected != null && rejected.getRows() == null, "incomplete favorites published as valid");
            }
            fixture.favoriteNext = LoopbackClip.FAVORITE_PAGE_TWO.replace("\"IsFavorite\":true",
                    "\"UserId\":\"guest\",\"IsFavorite\":true");
            require(library.fetchFavorites(() -> false) == null, "foreign favorite retained the old binding");
            fixture.favoriteFirst = LoopbackClip.playedPage(101).replace("\"Played\"", "\"IsFavorite\"");
            require(library.fetchFavorites(() -> false).getRows() == null, "101 raw items bypassed page limits");
            fixture.favoriteFirst = LoopbackClip.EMPTY_PLAYED;
            require(library.fetchFavorites(() -> false).getRows().isEmpty(), "verified empty ignored");
            int reads = fixture.favoriteReads.get();
            fixture.auth.mode = CatalogLogin.Mode.FOREIGN_USER;
            require(library.fetchFavorites(() -> false) == null && fixture.favoriteReads.get() == reads
                            && fixture.nonFeedRequests.get() == 0 && fixture.feedReads.get() == 0
                            && fixture.playedReads.get() == 0,
                    "favorites accepted foreign login or fetched unrelated endpoints");
        }
    }

    private void verifyFavorites(MainActivity owner, byte[] clip) throws Exception {
        phase = "favorites failure, empty and recovery";
        try (var fixture = new LoopbackClip(clip)) {
            // verifyHistory finished on the History tab with the binding removed.
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_LEFT);
            awaitTab(owner, R.string.nav_favorites);
            fixture.favoriteNext = null;
            runOnMainSync(() -> owner.bindPreviewLibrary(new PreviewLibrary(fixture.server.getLocalPort())));
            awaitFavorites(owner, R.string.favorites_failed, 0, -1);
            awaitTab(owner, R.string.nav_favorites);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_favorites, R.id.favorites_refresh);
            fixture.favoriteFirst = LoopbackClip.EMPTY_PLAYED;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitFavorites(owner, R.string.favorites_empty, 0, -1);
            fixture.favoriteFirst = LoopbackClip.FAVORITE_PAGE_ONE;
            fixture.favoriteNext = LoopbackClip.FAVORITE_PAGE_TWO;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitFavorites(owner, R.string.favorites_count, 2, 0);
            phase = "favorites D-pad focus and no mutation";
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitFavorites(owner, R.string.favorites_count, 2, 1);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            sendBackPress();
            awaitTab(owner, R.string.nav_favorites);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitFavorites(owner, R.string.favorites_count, 2, 1);
            require(fixture.auth.logins.get() == 3 && fixture.favoriteReads.get() == 5
                            && fixture.nonFeedRequests.get() == 0 && fixture.stopRequests.get() == 0,
                    "browsing favorites caused a network request");
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitShell(owner, R.string.nav_favorites, R.id.favorites_refresh);
            fixture.favoriteNext = null;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitFavorites(owner, R.string.favorites_stale, 2, -1);
            awaitShell(owner, R.string.nav_favorites, R.id.favorites_refresh);
            fixture.auth.mode = CatalogLogin.Mode.FOREIGN_USER;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitFavorites(owner, R.string.favorites_failed, 0, -1);
            phase = "late favorite response cannot populate a detached shelf";
            fixture.auth.mode = CatalogLogin.Mode.OK;
            fixture.favoriteNext = LoopbackClip.FAVORITE_PAGE_TWO;
            fixture.holdFavorite = true;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            require(fixture.favoriteStarted.await(4, TimeUnit.SECONDS), "refresh did not start");
            runOnMainSync(() -> owner.bindPreviewLibrary(null));
            fixture.favoriteContinue.countDown();
            awaitTab(owner, R.string.nav_favorites);
            awaitFavorites(owner, R.string.native_unavailable, 0, -1);
        }
    }

    private static final String CLIP_HASH =
            "16b7614123344644d1f37a71d4b3f3333ae9d950d508c99599e6459ecfaabf54";

    private static OfflineDownloads.Record offlineRow(String item, String account, String title, boolean done,
            long received, Long total, String hash) {
        return new OfflineDownloads.Record(new OfflineDownloads.Key("fixture-server", account, item, "captured"),
                title, done, received, total, hash);
    }

    private void verifyOfflineDownloadsUi() throws Exception {
        // No catalog-debug flag, URI, token or account is supplied to the launcher.
        var intent = new Intent(getTargetContext(), MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        var owner = (MainActivity) startActivitySync(intent);
        try {
            awaitShell(owner, R.string.title, R.id.open);
            verifyOfflineDownloads(owner, loadClip());
        } finally {
            runOnMainSync(owner::finish);
        }
    }

    private void verifyOfflineDownloads(MainActivity owner, byte[] clip) throws Exception {
        phase = "offline Downloads: reject invalid records and verify actual local files";
        // Each run owns exactly one private, exclusively created root.
        var root = Files.createDirectory(getTargetContext().getFilesDir().toPath()
                .resolve("viora-download-smoke-" + UUID.randomUUID()));
        var observer = addMonitor(PlaybackActivity.class.getName(), null, false);
        Instrumentation.ActivityMonitor denied = null;
        Activity playback = null;
        try {
            var first = root.resolve("first.captured.mp4");
            var second = root.resolve("second.captured.mp4");
            var corrupt = clip.clone();
            corrupt[corrupt.length - 1] ^= 1;
            phase = "Downloads: bounded Range transfer and staged commit";
            RustCore.INSTANCE.checkAbi();
            OfflineRangeSmoke.verifyTransport(getTargetContext(), clip);
            phase = "offline Downloads: reject invalid records and verify actual local files";
            for (String item : List.of("first", "bad-length", "unknown", "queued", "foreign", "duplicate", "coexisting")) {
                Files.write(root.resolve(item + ".captured.mp4"), clip, StandardOpenOption.CREATE_NEW);
            }
            Files.write(root.resolve("wrong-hash.captured.mp4"), corrupt, StandardOpenOption.CREATE_NEW);
            Files.write(root.resolve("uncommitted.captured.mp4.part"), clip, StandardOpenOption.CREATE_NEW);
            Files.write(root.resolve("coexisting.captured.mp4.part"), clip, StandardOpenOption.CREATE_NEW);
            Files.createSymbolicLink(root.resolve("link.captured.mp4"), first.getFileName());
            long size = clip.length;
            String account = "fixture-viewer";
            var duplicate = offlineRow("duplicate", account, "Duplicated fixture", true, size, size, CLIP_HASH);
            var rows = List.of(
                    offlineRow("first", account, "First completed fixture", true, size, size, CLIP_HASH),
                    offlineRow("missing", account, "Missing final", true, size, size, CLIP_HASH),
                    offlineRow("bad-length", account, "Inconsistent byte count", true, size - 1, size, CLIP_HASH),
                    offlineRow("unknown", account, "Unknown total", true, size, null, CLIP_HASH),
                    offlineRow("queued", account, "Not done", false, size, size, CLIP_HASH),
                    offlineRow("foreign", "another-account", "Wrong account", true, size, size, CLIP_HASH),
                    offlineRow("wrong-hash", account, "Changed same-size file", true, size, size, CLIP_HASH),
                    offlineRow("../first", account, "Traversal", true, size, size, CLIP_HASH),
                    offlineRow("uncommitted", account, "Only part exists", true, size, size, CLIP_HASH),
                    offlineRow("coexisting", account, "Part coexists with final", true, size, size, CLIP_HASH),
                    offlineRow("link", account, "Symbolic link", true, size, size, CLIP_HASH),
                    duplicate, duplicate);
            navigateToDownloads(owner);
            var buttonIds = new int[2];
            var part = root.resolve("second.captured.mp4.part");
            var startTitles = List.of("First completed fixture", "Start download");
            var activeTitles = List.of("First completed fixture", "Pause download");
            var pausedTitles = List.of("First completed fixture", "Resume download");
            var saved = owner.getString(R.string.offline_task_paused, 1024L);
            var progress = owner.getString(R.string.offline_task_progress, 1024L);
            phase = "Downloads: wrong account and detached writer must not publish";
            try (var stale = new OfflineRangeSmoke.Controls(clip, OfflineRangeSmoke.Controls.Mode.PAUSE_ONLY)) {
                runOnMainSync(() -> {
                    try {
                        owner.offlineDownloads().bind(root.toFile(), "fixture-server", "other-account", rows, stale.port());
                        throw new IllegalStateException("foreign account bound a task");
                    } catch (IllegalArgumentException expected) {
                        // No connection or file is acquired for an untrusted scope.
                    }
                    owner.offlineDownloads().bind(root.toFile(), "fixture-server", account, rows, stale.port());
                });
                awaitDownloadRows(owner, R.string.offline_task_waiting, startTitles, buttonIds);
                focusDownloadTask(owner, buttonIds);
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                awaitDownloadRows(owner, progress, activeTitles, null);
                runOnMainSync(() -> owner.offlineDownloads().unbind());
                stale.release();
                stale.verify();
                awaitTab(owner, R.string.nav_downloads);
            }

            phase = "Downloads: D-pad start and explicit durable pause";
            try (var source = new OfflineRangeSmoke.Controls(clip, OfflineRangeSmoke.Controls.Mode.START_AND_RESUME)) {
                runOnMainSync(() -> owner.offlineDownloads().bind(root.toFile(), "fixture-server", account, rows, source.port()));
                // This worker is serialized behind the cancelled one; no late write can appear.
                awaitDownloadRows(owner, R.string.offline_task_waiting, startTitles, buttonIds);
                require(!Files.exists(part) && !Files.exists(second), "abandoned transfer published data");
                focusDownloadTask(owner, buttonIds);
                pauseDownload(owner, source, root, clip, buttonIds[1], activeTitles, pausedTitles);

                phase = "Downloads: reopen paused and explicitly resume to a verified playable row";
                sendBackPress();
                awaitTab(owner, R.string.nav_downloads);
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_LEFT);
                awaitTab(owner, R.string.nav_history);
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
                awaitTab(owner, R.string.nav_downloads);
                awaitDownloadRows(owner, saved, pausedTitles, buttonIds);
                focusDownloadTask(owner, buttonIds);
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                awaitDownloadRows(owner, R.string.offline_download_partial,
                        List.of("First completed fixture", "Second completed fixture"), null);
                awaitShell(owner, R.string.nav_downloads, buttonIds[1]);
                source.verify();
                require(!Files.exists(part) && java.util.Arrays.equals(Files.readAllBytes(second), clip),
                        "D-pad resume failed to commit exact media");
            }
            require(observer.getHits() == 0, "controls opened playback without explicit user selection");

            phase = "offline Downloads: source stays immutable across the launch";
            var removed = new java.util.concurrent.atomic.AtomicBoolean();
            var deletionFinished = new CountDownLatch(1);
            var mutation = new AtomicReference<IOException>();
            beforePlaybackCreate.set(() -> {
                try {
                    // The UI has admitted the clip, but the player hasn't been created yet.
                    removed.set(Files.deleteIfExists(second));
                } catch (IOException e) {
                    mutation.set(e);
                } finally {
                    deletionFinished.countDown();
                }
            });
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            playback = waitForMonitorWithTimeout(observer, 5_000);
            require(playback != null && deletionFinished.await(2, TimeUnit.SECONDS)
                    && removed.get() && mutation.get() == null, "fixture was not removed before player creation");
            require(playback.getIntent().getExtras() == null, "offline launch carries extras");
            verifyDownloadPlayback(owner, playback, second, buttonIds[1]);

            phase = "offline Downloads: a stale or replaced file never launches";
            denied = addMonitor(PlaybackActivity.class.getName(), null, true);
            sendBackPress();
            awaitTab(owner, R.string.nav_downloads);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_downloads, buttonIds[1]);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitDownloadRows(owner, R.string.offline_download_changed, List.of("First completed fixture"), null);
            awaitTab(owner, R.string.nav_downloads);
            Files.write(first, corrupt, StandardOpenOption.WRITE, StandardOpenOption.TRUNCATE_EXISTING);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_downloads, buttonIds[0]);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitDownloadRows(owner, R.string.offline_download_changed, List.of(), null);
            require(denied.getHits() == 0, "missing or replaced download launched another player");
            awaitTab(owner, R.string.nav_downloads);
            sendBackPress();
            awaitShell(owner, R.string.title, R.id.open);
        } finally {
            beforePlaybackCreate.set(null);
            if (playback != null) runOnMainSync(playback::finish);
            removeMonitor(observer);
            if (denied != null) removeMonitor(denied);
            runOnMainSync(() -> owner.offlineDownloads().unbind());
            try (var files = Files.newDirectoryStream(root)) {
                for (Path path : files) Files.deleteIfExists(path);
            }
            Files.deleteIfExists(root);
        }
    }

    private void verifyDownloadPlayback(MainActivity owner, Activity playback, Path media, int taskId) throws Exception {
        verifyDecodedFrame(playback, Uri.fromFile(media.toFile()));
        var video = (PlayerView) playback.findViewById(R.id.video);
        // First Back closes player controls; second must return to exactly the selected row.
        awaitPlaybackControls(playback, video, true);
        sendBackPress();
        awaitPlaybackControls(playback, video, false);
        sendBackPress();
        awaitShell(owner, R.string.nav_downloads, taskId);
    }

    private void navigateToDownloads(MainActivity owner) throws Exception {
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
        awaitTab(owner, R.string.title, R.string.nav_home);
        for (int tab : new int[] { R.string.nav_library, R.string.nav_favorites,
                R.string.nav_history, R.string.nav_downloads }) {
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitTab(owner, tab);
        }
    }

    private void pauseDownload(MainActivity owner, OfflineRangeSmoke.Controls source, Path root, byte[] clip,
            int taskId, List<String> activeTitles, List<String> pausedTitles) throws Exception {
        var saved = owner.getString(R.string.offline_task_paused, 1024L);
        var progress = owner.getString(R.string.offline_task_progress, 1024L);
        var second = root.resolve("second.captured.mp4");
        var part = root.resolve("second.captured.mp4.part");
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
        awaitDownloadRows(owner, progress, activeTitles, null);
        require(!Files.exists(part) && !Files.exists(second), "active transfer was advertised as complete");
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
        // Wait for the UI to process the key before releasing the blocked response.
        var acknowledged = new java.util.concurrent.atomic.AtomicBoolean();
        runOnMainSync(() -> {
            var status = ((TextView) owner.findViewById(R.id.status)).getText().toString();
            acknowledged.set(status.equals(owner.getString(R.string.offline_task_pausing)) || status.equals(saved));
        });
        require(acknowledged.get(), "D-pad pause was not accepted by the task");
        source.release();
        awaitDownloadRows(owner, saved, pausedTitles, null);
        awaitShell(owner, R.string.nav_downloads, taskId);
        require(!Files.exists(second) && java.util.Arrays.equals(Files.readAllBytes(part),
                java.util.Arrays.copyOf(clip, 1024)), "D-pad pause lost its checkpoint");
    }

    // Two short, isolated instrumentation runs with a force-stop in between.
    // The only handoff is the opaque test directory ID, not the checkpoint or port.
    private void verifyDownloadRestart(Bundle result) throws Exception {
        boolean pausing = "pause".equals(downloadPhase);
        require(handoffPort == null && (pausing ? downloadId == null : "resume".equals(downloadPhase)
                && downloadId != null && UUID.fromString(downloadId).toString().equals(downloadId)),
                "expected a pause or resume with its private fixture ID");
        var id = pausing ? UUID.randomUUID().toString() : downloadId;
        var root = getTargetContext().getFilesDir().toPath().resolve("viora-download-smoke-" + id);
        if (pausing) Files.createDirectory(root);
        var clip = loadClip();
        RustCore.INSTANCE.checkAbi();
        var owner = (MainActivity) startActivitySync(
                new Intent(getTargetContext(), MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK));
        try {
            awaitShell(owner, R.string.title, R.id.open);
            navigateToDownloads(owner);
            var ids = new int[1];
            var mode = pausing ? OfflineRangeSmoke.Controls.Mode.PAUSE_ONLY : OfflineRangeSmoke.Controls.Mode.RESUME_ONLY;
            try (var source = new OfflineRangeSmoke.Controls(clip, mode)) {
                runOnMainSync(() -> owner.offlineDownloads().bind(
                        root.toFile(), "fixture-server", "fixture-viewer", List.of(), source.port()));
                var paused = List.of("Resume download");
                if (pausing) {
                    awaitDownloadRows(owner, R.string.offline_task_waiting, List.of("Start download"), ids);
                    focusDownloadTask(owner, ids);
                    pauseDownload(owner, source, root, clip, ids[0], List.of("Pause download"), paused);
                    source.verify();
                    result.putString("viora_download_id", id);
                    result.putString("viora_download_pause", "passed");
                    return;
                }
                awaitDownloadRows(owner, owner.getString(R.string.offline_task_paused, 1024L), paused, ids);
                focusDownloadTask(owner, ids);
                source.armAfterQuietReopen();
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                awaitDownloadRows(owner, R.string.offline_download_ready, List.of("Second completed fixture"), null);
                awaitShell(owner, R.string.nav_downloads, ids[0]);
                source.verify();
            }
            // A second binding must recover completed media without any network binding.
            runOnMainSync(() -> owner.offlineDownloads().bind(root.toFile(), "fixture-server", "fixture-viewer", List.of()));
            awaitDownloadRows(owner, R.string.offline_download_ready, List.of("Second completed fixture"), ids);
            var media = root.resolve("second.captured.mp4");
            require(!Files.exists(root.resolve("second.captured.mp4.part"))
                    && java.util.Arrays.equals(clip, Files.readAllBytes(media)), "wrong restored media");
            phase = "Downloads: restarted transfer plays offline and restores D-pad focus";
            var observer = addMonitor(PlaybackActivity.class.getName(), null, false);
            Activity playback = null;
            try {
                focusDownloadTask(owner, ids);
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                playback = waitForMonitorWithTimeout(observer, 5_000);
                require(playback != null, "restarted download did not open the offline player");
                verifyDownloadPlayback(owner, playback, media, ids[0]);
            } finally {
                if (playback != null) runOnMainSync(playback::finish);
                removeMonitor(observer);
            }
            Files.delete(media);
            Files.delete(root.resolve("second.captured.mp4.checkpoint"));
            Files.delete(root);
            result.putString("viora_download_restart", "passed");
        } finally {
            runOnMainSync(() -> {
                owner.offlineDownloads().unbind();
                owner.finish();
            });
        }
    }

    private void focusDownloadTask(MainActivity owner, int[] ids) throws Exception {
        for (int id : ids) {
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_downloads, id);
        }
    }

    private void awaitDownloadRows(MainActivity owner, int message, List<String> titles, int[] ids) {
        awaitDownloadRows(owner, owner.getString(message), titles, ids);
    }

    private void awaitDownloadRows(MainActivity owner, String message, List<String> titles, int[] ids) {
        var ready = new java.util.concurrent.atomic.AtomicBoolean();
        long deadline = SystemClock.uptimeMillis() + 4_000;
        do {
            runOnMainSync(() -> {
                var status = (TextView) owner.findViewById(R.id.status);
                var list = (android.widget.LinearLayout) owner.findViewById(R.id.offline_download_list);
                if (list == null || !list.isShown() || list.getChildCount() != titles.size() ||
                        !message.contentEquals(status.getText())) return;
                for (int i = 0; i < titles.size(); i++) {
                    if (!(list.getChildAt(i) instanceof android.widget.Button row)
                            || !titles.get(i).contentEquals(row.getText())) return;
                    if (ids != null) ids[i] = row.getId();
                }
                ready.set(true);
            });
            if (ready.get()) return;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("Downloads did not show " + titles + " with " + message);
    }

    private void verifyDecodedFrame(Activity player, Uri expected) throws Exception {
        var video = (PlayerView) player.findViewById(R.id.video);
        var bitmap = Bitmap.createBitmap(64, 36, Bitmap.Config.ARGB_8888);
        try {
            var exact = new java.util.concurrent.atomic.AtomicBoolean();
            var decoded = new java.util.concurrent.atomic.AtomicBoolean();
            var code = new AtomicInteger(PixelCopy.ERROR_UNKNOWN);
            long deadline = SystemClock.uptimeMillis() + 5_000;
            do {
                var copy = new CountDownLatch(1);
                runOnMainSync(() -> {
                    var media = video.getPlayer();
                    var item = media == null ? null : media.getCurrentMediaItem();
                    exact.set(item != null && item.localConfiguration != null
                            && expected.equals(item.localConfiguration.uri));
                    decoded.set(media != null && media.getPlayerError() == null
                            && media.getPlaybackState() == Player.STATE_ENDED);
                    if (exact.get() && decoded.get() && video.getVideoSurfaceView() instanceof SurfaceView surface
                            && surface.getHolder().getSurface().isValid()) {
                        PixelCopy.request(surface, bitmap, result -> {
                            code.set(result);
                            copy.countDown();
                        }, new Handler(Looper.getMainLooper()));
                    } else {
                        copy.countDown();
                    }
                });
                require(copy.await(2, TimeUnit.SECONDS), "PixelCopy stalled");
                if (code.get() == PixelCopy.SUCCESS && coloredPixels(bitmap) >= 30) return;
                SystemClock.sleep(40);
            } while (SystemClock.uptimeMillis() < deadline);
            throw new IllegalStateException("no nonblank Media3 frame; exact URI=" + exact.get()
                    + ", decoded=" + decoded.get() + ", copy=" + code.get());
        } finally {
            bitmap.recycle();
        }
    }

    private static int coloredPixels(Bitmap bitmap) {
        int colored = 0;
        for (int y = 4; y < 32; y++) {
            for (int x = 4; x < 60; x++) {
                int pixel = bitmap.getPixel(x, y);
                int red = (pixel >>> 16) & 255, green = (pixel >>> 8) & 255, blue = pixel & 255;
                if (Math.max(red, Math.max(green, blue)) - Math.min(red, Math.min(green, blue)) > 30) colored++;
            }
        }
        return colored;
    }

    private void awaitFavorites(MainActivity owner, int message, int count, int index) {
        var ready = new java.util.concurrent.atomic.AtomicBoolean();
        long deadline = SystemClock.uptimeMillis() + 5_000;
        do {
            runOnMainSync(() -> {
                var status = (TextView) owner.findViewById(R.id.status);
                var grid = (android.widget.GridView) owner.findViewById(R.id.favorites_grid);
                if (!owner.getString(message, count).contentEquals(status.getText())) return;
                if (message == R.string.native_unavailable) {
                    ready.set(grid == null && owner.findViewById(R.id.favorites_refresh) == null);
                    return;
                }
                if (grid == null || grid.getCount() != count) return;
                if (count > 0 && (!grid.isShown() || grid.getChildCount() < 2
                        || !"film".equals(grid.getChildAt(0).getTag()) || !"show".equals(grid.getChildAt(1).getTag()))) return;
                ready.set(index < 0 || (grid.isFocused() && grid.getSelectedItemPosition() == index));
            });
            if (ready.get()) return;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("expected Favorites state=" + owner.getString(message, count) + ", index=" + index);
    }

    private void verifyHistory(MainActivity owner, byte[] clip) throws Exception {
        phase = "History failed, empty and successful refresh";
        try (var fixture = new LoopbackClip(clip)) {
            fixture.feedMode = LoopbackClip.FeedMode.FAILED;
            fixture.playedBody = null;
            // Do not let the intermediate Favorites tab consume a History fixture login.
            sendBackPress();
            awaitTab(owner, R.string.nav_library);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitTab(owner, R.string.nav_history);
            runOnMainSync(() -> owner.bindPreviewLibrary(new PreviewLibrary(fixture.server.getLocalPort())));
            awaitHistory(owner, R.string.history_failed, 0);
            awaitTab(owner, R.string.nav_history);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_history, R.id.history_refresh);
            fixture.feedMode = LoopbackClip.FeedMode.EMPTY;
            fixture.playedBody = LoopbackClip.EMPTY_PLAYED;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitHistory(owner, R.string.history_empty, 0);
            awaitShell(owner, R.string.nav_history, R.id.history_refresh);
            fixture.feedMode = LoopbackClip.FeedMode.OK;
            fixture.playedBody = LoopbackClip.PLAYED_SAMPLE;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitHistory(owner, R.string.history_count, 50);
            awaitShell(owner, R.string.nav_history, R.id.history_first);
            require(fixture.feedReads.get() == 3 && fixture.playedReads.get() == 3 && fixture.auth.logins.get() == 3 &&
                    fixture.nonFeedRequests.get() == 0, "History negotiated playback before selection");

            phase = "Recently Played is read-only and remains visible on transient failure";
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_history, R.id.history_played_first);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitShell(owner, R.string.nav_history, R.id.history_played_first);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitShell(owner, R.string.nav_history, R.id.history_first);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitShell(owner, R.string.nav_history, R.id.history_refresh);
            fixture.playedBody = null;
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitHistory(owner, R.string.history_played_failed, 50);
            awaitShell(owner, R.string.nav_history, R.id.history_first);
            require(fixture.auth.logins.get() == 4 && fixture.feedReads.get() == 4
                            && fixture.playedReads.get() == 4 && fixture.nonFeedRequests.get() == 0,
                    "played selection created a playback or a partial failure retried automatically");
            fixture.playedBody = LoopbackClip.PLAYED_SAMPLE;

            phase = "History movie selection uses newer progress, not the feed position";
            fixture.viewerTicks.set(1_750_000L);
            var monitor = addMonitor(PlaybackActivity.class.getName(), null, false);
            try {
                sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                var activity = waitForMonitorWithTimeout(monitor, 5000);
                require(activity != null && monitor.getHits() == 1, "History did not launch exactly one player");
                waitForIdleSync();
                var video = (PlayerView) activity.findViewById(R.id.video);
                awaitPreviewSeek(video, fixture, 175L);
                phase = "History Stop precedes refresh and restores focus";
                prepareExitAt125Ms(activity, video, fixture);
                sendBackPress();
                awaitStopReport(fixture);
                awaitHistory(owner, R.string.history_count, 25);
                awaitShell(owner, R.string.nav_history, R.id.history_first);
                require(fixture.viewerTicks.get() == 1_250_000L && fixture.feedReads.get() == 5
                                && fixture.playedReads.get() == 5 && fixture.auth.logins.get() == 5 && fixture.stopRequests.get() == 1,
                        "History did not refresh exactly once after the committed stop");
            } finally {
                fixture.release();
                removeMonitor(monitor);
            }
            sendBackPress();
            awaitTab(owner, R.string.nav_history);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.nav_history, R.id.history_first);
            runOnMainSync(() -> owner.bindPreviewLibrary(null));
            awaitTab(owner, R.string.nav_history);
            awaitHistory(owner, R.string.native_unavailable, 0);
        }
    }

    private void awaitHistory(MainActivity owner, int message, int percent) {
        var ready = new java.util.concurrent.atomic.AtomicBoolean();
        long deadline = SystemClock.uptimeMillis() + 5_000;
        do {
            runOnMainSync(() -> {
                var status = (TextView) owner.findViewById(R.id.status);
                var first = (TextView) owner.findViewById(R.id.history_first);
                var panel = (android.view.ViewGroup) owner.findViewById(R.id.preview_catalog_items);
                var played = (TextView) owner.findViewById(R.id.history_played_first);
                ready.set(owner.getString(message, 1, 2).contentEquals(status.getText()) &&
                        (percent == 0 ? first == null && played == null :
                                first != null && first.isShown() && panel.getChildCount() == 4
                                && panel.getChildAt(1) == first && panel.getChildAt(2) == played && played != null
                                && !played.isClickable() && played.isFocusable()
                                && owner.getString(R.string.history_played, "Fixture Live Movie").contentEquals(played.getText())
                                && owner.getString(R.string.history_played, "Last Episode")
                                        .contentEquals(((TextView) panel.getChildAt(3)).getText())
                                && owner.getString(R.string.history_position, "Fixture Live Movie", percent)
                                        .contentEquals(first.getText())));
            });
            if (ready.get()) return;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("expected History status=" + owner.getString(message, 1, 2) + ", progress=" + percent);
    }

    private void checkPreviewWindow(MainActivity owner, int first, int last) throws Exception {
        awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_first);
        var matches = new java.util.concurrent.atomic.AtomicBoolean();
        runOnMainSync(() -> {
            var panel = (android.view.ViewGroup) owner.findViewById(R.id.preview_catalog_items);
            if (panel.getChildCount() != 1 + (last - first + 1) || !panel.getChildAt(1).isFocused()) return;
            for (int i = first; i <= last; i++) {
                var row = (TextView) panel.getChildAt(i - first + 1);
                if (!("Movie " + i).contentEquals(row.getText())) return;
            }
            matches.set(((TextView) owner.findViewById(R.id.status)).getText().toString()
                    .equals(owner.getString(R.string.preview_catalog_window, first, last, 21)));
        });
        require(matches.get(), "wrong catalog window or focus: " + first + ".." + last);
    }

    private static void requireResumeRow(LoopbackClip fixture, long positionMs) {
        int logins = fixture.auth.logins.get();
        int reads = fixture.feedReads.get();
        int other = fixture.nonFeedRequests.get();
        var feed = new PreviewLibrary(fixture.server.getLocalPort()).fetchHistory().getResume();
        require(feed != null && feed.getRows().size() == 1, "missing resume movie or leaked finished/start rows");
        var row = feed.getRows().get(0);
        require(row.getItem().equals(new CatalogRefresh.Row("movie", "Fixture Live Movie", "Movie"))
                        && row.getPositionMs() == positionMs && row.getDurationMs() == 500L
                        && feed.getChoice() != null && feed.getChoice().matches(row.getItem()),
                "Continue Watching misidentified the movie or its bookmark");
        require(fixture.auth.logins.get() == logins + 1 && fixture.feedReads.get() == reads + 1
                        && fixture.nonFeedRequests.get() == other,
                "Continue Watching must use one fresh login and one GET without per-item requests");
    }

    private void verifyResumeFeed(byte[] clip) throws Exception {
        phase = "Continue Watching read isolation and incomplete feeds";
        try (var fixture = new LoopbackClip(clip)) {
            var library = new PreviewLibrary(fixture.server.getLocalPort());
            requireResumeRow(fixture, 250L);
            fixture.feedMode = LoopbackClip.FeedMode.EMPTY;
            var empty = library.fetchHistory().getResume();
            require(empty != null && empty.getRows().isEmpty() && empty.getChoice() == null,
                    "empty resume feed was not authoritative");
            for (var mode : LoopbackClip.FeedMode.values()) {
                if (mode == LoopbackClip.FeedMode.OK || mode == LoopbackClip.FeedMode.EMPTY) continue;
                fixture.feedMode = mode;
                int reads = fixture.feedReads.get();
                var rejected = library.fetchHistory();
                require((rejected == null || rejected.getResume() == null) && fixture.feedReads.get() == reads + 1,
                        "published an invalid or partial resume feed: " + mode);
            }
            fixture.feedMode = LoopbackClip.FeedMode.OK;
            fixture.auth.mode = CatalogLogin.Mode.FOREIGN_USER;
            int reads = fixture.feedReads.get();
            require(library.fetchHistory() == null && fixture.feedReads.get() == reads
                            && fixture.nonFeedRequests.get() == 0 && fixture.auth.views.get() == 0,
                    "foreign login read a bookmark or resume list triggered follow-up requests");
            fixture.auth.mode = CatalogLogin.Mode.OK;
            requireResumeRow(fixture, 250L);
        }
    }

    private void verifyCatalogLoginFailures(byte[] clip) throws Exception {
        phase = "fixture identity, library isolation and empty views";
        try (var fixture = new LoopbackClip(clip)) {
            var library = new PreviewLibrary(fixture.server.getLocalPort());
            var auth = fixture.auth;
            for (var mode : new CatalogLogin.Mode[] { CatalogLogin.Mode.DENIED, CatalogLogin.Mode.FOREIGN_USER,
                    CatalogLogin.Mode.DUPLICATE_TOKEN, CatalogLogin.Mode.INVALID_VIEW, CatalogLogin.Mode.AMBIGUOUS }) {
                auth.mode = mode;
                int before = auth.views.get();
                int expectedViews = mode == CatalogLogin.Mode.INVALID_VIEW || mode == CatalogLogin.Mode.AMBIGUOUS ? 1 : 0;
                var result = library.fetch();
                require(result.getSnapshot() instanceof CatalogSnapshotStore.Read.Unreadable && result.getChoice() == null
                                && auth.views.get() == before + expectedViews && auth.itemAttempts.get() == 0,
                        "bad login or view did not stop at the correct boundary: " + mode);
            }
            auth.mode = CatalogLogin.Mode.EMPTY;
            var result = library.fetch();
            require(result.getSnapshot() instanceof CatalogSnapshotStore.Read.Ready empty && empty.getRows().isEmpty()
                            && result.getChoice() == null
                            && auth.logins.get() == 6 && auth.views.get() == 3 && auth.itemAttempts.get() == 0,
                    "valid empty views treated as a failure or fetched a fallback catalog");
        }
    }

    private void verifyAudioSwitch() throws Exception {
        var media = Files.createTempFile(getTargetContext().getFilesDir().toPath(), "viora-audio-", ".mp4");
        try {
            try (var encoded = getContext().getAssets().open("audio-switch.mp4.b64")) {
                Files.write(media, AudioSwitchSmoke.decode(encoded.readAllBytes()));
            }
            for (boolean first : new boolean[]{true, false}) {
                phase = first ? "Media3 keyboard A and D-pad audio selection" : "Media3 fresh audio selection";
                var playback = startActivitySync(new Intent(getTargetContext(), PlaybackActivity.class)
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                        .putExtra(MainActivityKt.VIDEO_URI, Uri.fromFile(media.toFile()).toString())
                        .putExtra(MainActivityKt.PREVIEW_RESUME_TICKS, 0L));
                try {
                    var view = (PlayerView) playback.findViewById(R.id.video);
                    awaitPlaybackControls(playback, view, true, Player.STATE_READY);
                    var audio = new AudioSwitchSmoke(this, playback, view);
                    audio.verify(first);
                    sendBackPress();
                    awaitPlaybackControls(playback, view, false, Player.STATE_READY);
                    sendBackPress();
                    audio.awaitExit(playback);
                } finally {
                    runOnMainSync(() -> { if (!playback.isFinishing()) playback.finish(); });
                }
            }
        } finally {
            Files.deleteIfExists(media);
        }
    }

    private void verifyDefaultSubtitles() throws Exception {
        RustCore.INSTANCE.checkAbi();
        SubtitleSmoke.verifyPolicy();
        var directory = getTargetContext().getFilesDir();
        var setting = directory.toPath().resolve("native_subtitle_v1");
        require(Files.notExists(setting), "refusing to replace a pre-existing subtitle preference");
        var root = Files.createTempDirectory(directory.toPath(), "viora-subtitle-");
        try {
            var media = Files.write(root.resolve("clip.mp4"), loadClip());
            var captions = SubtitleSmoke.writeCaptions(root);
            int previous = 0;
            for (int choice : new int[]{2, 4}) {
                phase = "default subtitle Settings choice=" + choice;
                var shell = startActivitySync(new Intent(getTargetContext(), MainActivity.class)
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK));
                try {
                    awaitShell(shell, R.string.title, R.id.open);
                    sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
                    for (int i = 0; i < 5; i++) sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
                    awaitTab(shell, R.string.nav_settings);
                    var buffer = PlaybackSetting.BUFFER_MIB;
                    int bufferIndex = buffer.getOptions().indexOf(buffer.read(directory).getValue());
                    awaitSetting(shell, R.id.buffer_options, bufferIndex, false);
                    sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
                    awaitSetting(shell, R.id.buffer_options, bufferIndex, true);
                    sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
                    awaitSetting(shell, R.id.subtitle_options, previous, true);
                    for (int i = previous; i < choice; i++) sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
                    sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
                    sendBackPress();
                    awaitTab(shell, R.string.nav_settings);
                    awaitSetting(shell, R.id.subtitle_options, choice, false);
                    sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
                    awaitSetting(shell, R.id.subtitle_options, choice, true);
                    require(PlaybackSetting.SUBTITLE.read(directory).getValue() == choice,
                            "saved preference did not match selected chip");
                    previous = choice;
                } finally {
                    runOnMainSync(shell::finish);
                }
                phase = "Media3 subtitle cue and manual override choice=" + choice;
                var playback = startActivitySync(new Intent(getTargetContext(), PlaybackActivity.class)
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                        .putExtra(MainActivityKt.VIDEO_URI, Uri.fromFile(media.toFile()).toString())
                        .putExtra(MainActivityKt.PREVIEW_RESUME_TICKS, 0L));
                try {
                    var view = (PlayerView) playback.findViewById(R.id.video);
                    awaitPlaybackControls(playback, view, true);
                    new SubtitleSmoke(this, view).verify(captions, choice == 4);
                } finally {
                    runOnMainSync(playback::finish);
                }
            }
        } finally {
            Files.deleteIfExists(setting);
            try (var files = Files.newDirectoryStream(root)) {
                for (Path file : files) Files.deleteIfExists(file);
            }
            Files.deleteIfExists(root);
        }
    }

    private void verifyShell() throws Exception {
        var intent = new Intent(getTargetContext(), MainActivity.class);
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        var activity = startActivitySync(intent);
        try {
            awaitShell(activity, R.string.title, R.id.open);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitTab(activity, R.string.title, R.string.nav_home);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitTab(activity, R.string.nav_library);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, R.id.local_library_add);
            verifyLibraryPickerFocus(activity);
            awaitShell(activity, R.string.nav_library, R.id.local_library_sample);
            verifyLibraryLaunch();
            sendBackPress();
            awaitTab(activity, R.string.nav_library);
            sendBackPress();
            awaitShell(activity, R.string.title, R.id.open);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            for (int i = 0; i < 5; i++) sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitShell(activity, R.string.nav_settings, 0);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitSetting(activity, R.id.buffer_options, 1, true);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            sendBackPress();
            awaitSetting(activity, R.id.buffer_options, 2, false);
            awaitTab(activity, R.string.nav_settings);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitSetting(activity, R.id.buffer_options, 2, true);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitSetting(activity, R.id.subtitle_options, 0, true);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitSetting(activity, R.id.seek_options, 1, true);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            awaitSetting(activity, R.id.seek_options, 2, true);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitSetting(activity, R.id.subtitle_options, 0, true);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitSetting(activity, R.id.buffer_options, 2, true);
            var directory = getTargetContext().getFilesDir();
            require(PlaybackSetting.SEEK_SECONDS.read(directory).getValue() == 15,
                    "native seek preference did not persist");
            require(PlaybackSetting.BUFFER_MIB.read(directory).getValue() == 512,
                    "native buffer preference did not persist");
        } finally {
            runOnMainSync(activity::finish);
        }
    }

    private void awaitSetting(Activity activity, int rowId, int option, boolean expectFocus) {
        var found = new java.util.concurrent.atomic.AtomicBoolean();
        long end = SystemClock.uptimeMillis() + 4_000;
        while (SystemClock.uptimeMillis() < end) {
            runOnMainSync(() -> {
                var row = (android.widget.LinearLayout) activity.findViewById(rowId);
                if (row == null) return;
                var chip = row.getChildAt(option);
                found.set(chip != null && chip.isShown() && chip.isSelected() && chip.hasFocus() == expectFocus);
            });
            if (found.get()) return;
            SystemClock.sleep(40);
        }
        throw new IllegalStateException("TV playback setting selection/focus mismatch: " + rowId + "/" + option);
    }

    private void verifyLibraryPickerFocus(Activity activity) throws Exception {
        var syntheticDocument = new Intent().setData(Uri.parse("content://viora-missing-test-provider/document/sample"));
        var filter = new IntentFilter(Intent.ACTION_OPEN_DOCUMENT);
        filter.addDataType("video/*");
        filter.addCategory(Intent.CATEGORY_OPENABLE);
        var monitor = addMonitor(filter, new ActivityResult(Activity.RESULT_OK, syntheticDocument), true);
        try {
            runOnMainSync(() -> {
                activity.findViewById(R.id.local_library_add).performClick();
                activity.findViewById(R.id.local_library_sample).requestFocus();
            });
            long end = SystemClock.uptimeMillis() + 4000;
            var picked = new AtomicInteger();
            while (SystemClock.uptimeMillis() < end) {
                runOnMainSync(() -> {
                    var rows = (android.widget.LinearLayout) activity.findViewById(R.id.local_library_items);
                    if (rows.getChildCount() == 3) picked.set(rows.getChildAt(2).getId());
                });
                if (picked.get() != 0) break;
                SystemClock.sleep(40);
            }
            require(picked.get() != 0, "synthetic picker result did not append a library row");
            require(monitor.getHits() == 1, "picker fixture did not intercept exactly one request");
            awaitShell(activity, R.string.nav_library, R.id.local_library_sample);

            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, picked.get());
            sendBackPress();
            awaitTab(activity, R.string.nav_library);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitTab(activity, R.string.nav_favorites);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_LEFT);
            awaitTab(activity, R.string.nav_library);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(activity, R.string.nav_library, picked.get());

            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
        } finally {
            removeMonitor(monitor);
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

    private void awaitView(Activity activity, int viewId) {
        long end = SystemClock.uptimeMillis() + 4000;
        var found = new java.util.concurrent.atomic.AtomicBoolean();
        while (SystemClock.uptimeMillis() < end) {
            runOnMainSync(() -> {
                var view = activity.findViewById(viewId);
                found.set(view != null && view.isShown());
            });
            if (found.get()) return;
            SystemClock.sleep(40);
        }
        throw new IllegalStateException("TV view never appeared: " + viewId);
    }

    private void awaitTab(Activity activity, int labelId) throws Exception {
        awaitTab(activity, labelId, labelId);
    }

    private void awaitTab(Activity activity, int titleId, int labelId) throws Exception {
        awaitFocus(activity, titleId, 0, labelId);
    }

    private void awaitShell(Activity activity, int titleId, int focusId) throws Exception {
        awaitFocus(activity, titleId, focusId, 0);
    }

    private void awaitFocus(Activity activity, int titleId, int focusId, int labelId) {
        long end = SystemClock.uptimeMillis() + 4000;
        var focusResult = new AtomicReference<String>();
        while (SystemClock.uptimeMillis() < end) {
            var ok = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> {
                var title = (TextView) activity.findViewById(R.id.home_title);
                var focus = activity.getCurrentFocus();
                var tabMatches = labelId == 0 || (focus instanceof android.widget.Button tab
                        && tab.getParent() == activity.findViewById(
                                labelId == R.string.nav_search ? R.id.home_right : R.id.home_tabs)
                        && tab.getText().toString().contentEquals(activity.getText(labelId)));
                boolean windowFocused = activity.hasWindowFocus();
                focusResult.set("title=" + (title == null ? "missing" : title.getText()) +
                        ", focus=" + (focus instanceof TextView text ? text.getText() : "(no caption)") +
                        ", id=" + (focus == null ? -1 : focus.getId()) + ", windowFocused=" + windowFocused);
                ok.set(windowFocused && title != null &&
                        title.getText().toString().contentEquals(activity.getText(titleId)) &&
                        focus != null && (focusId == 0 || focus.getId() == focusId) && tabMatches);
            });
            if (ok.get()) return;
            SystemClock.sleep(40);
        }
        throw new IllegalStateException("TV expected title=" + activity.getText(titleId) + ", id=" + focusId +
                ", tab=" + (labelId == 0 ? "(any)" : activity.getText(labelId)) + "; found " + focusResult.get());
    }

    private Activity playFromCatalog(MainActivity owner) throws Exception {
        var seriesId = new AtomicInteger(android.view.View.NO_ID);
        runOnMainSync(() -> {
            var first = owner.findViewById(R.id.preview_catalog_first);
            if (first != null && owner.findViewById(first.getNextFocusDownId()) instanceof TextView series
                    && "Fixture Series".contentEquals(series.getText())) {
                seriesId.set(series.getId());
            }
        });
        require(seriesId.get() != android.view.View.NO_ID, "movie did not link to the saved series row");
        var monitor = addMonitor(PlaybackActivity.class.getName(), null, false);
        try {
            phase = "non-playable catalog row";
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
            awaitShell(owner, R.string.preview_catalog_card, seriesId.get());
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            waitForIdleSync();
            var rejected = new java.util.concurrent.atomic.AtomicBoolean();
            runOnMainSync(() -> rejected.set(((TextView) owner.findViewById(R.id.status))
                    .getText().toString().contentEquals(owner.getText(R.string.preview_catalog_unavailable))));
            require(monitor.getHits() == 0 && rejected.get(), "series did not report unavailable or launched player");
            awaitShell(owner, R.string.preview_catalog_card, seriesId.get());

            phase = "D-pad catalog movie selection";
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_UP);
            awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_first);
            sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
            var player = waitForMonitorWithTimeout(monitor, 5000);
            require(player != null && monitor.getHits() == 1, "movie did not launch exactly one player");
            waitForIdleSync();
            return player;
        } finally {
            removeMonitor(monitor);
        }
    }

    private byte[] loadClip() throws Exception {
        try (var input = getContext().getAssets().open("loopback.mp4")) {
            return input.readAllBytes();
        }
    }

    private void runSmoke(MainActivity owner, byte[] clip, LoopbackClip fixture) throws Exception {
        RustCore.INSTANCE.checkAbi();
        EmbySourceDecoder.Source selected;
        try (var isolated = new LoopbackClip(clip)) {
            verifyCatalog(isolated.base());
            selected = resolveFixture(isolated.base());
            require(selected.getVersion().equals("second") && "visit".equals(selected.getSession()),
                    "Rust did not select the requested provider version");
            int port = isolated.server.getLocalPort();
            require(new PreviewMovie("movie", port, selected, PreviewViewer.REOPENED).readResumeTicks() == 2_500_000L,
                    "fresh synthetic ticket for the same account lost its resume point");
            require(new PreviewMovie("movie", port, selected, PreviewViewer.OTHER).readResumeTicks() == 0L,
                    "other synthetic account did not read its own zero progress");
            require(new PreviewMovie("movie", port, selected, PreviewViewer.MISMATCHED).readResumeTicks() == -1L,
                    "foreign ticket was accepted for the other account");
        }
        requirePlaybackInfoRefused(fixture.base(), "fixture-only", "viewer");
        var activity = playFromCatalog(owner);
        try {
            phase = "provider playback frame";
            String expected = fixture.base() + "/stream.mp4?MediaSourceId=" + selected.getVersion()
                    + "&PlaySessionId=" + selected.getSession();
            require(expected.equals(activity.getIntent().getStringExtra(MainActivityKt.VIDEO_URI)),
                    "catalog launch used a different version or session");
            var view = (PlayerView) activity.findViewById(R.id.video);
            // Settings load is ordered behind writes; the fixture remains blocked until we attach.
            var initialized = new java.util.concurrent.atomic.AtomicBoolean();
            long end = SystemClock.uptimeMillis() + 4_000;
            while (SystemClock.uptimeMillis() < end) {
                runOnMainSync(() -> initialized.set(view.getPlayer() != null));
                if (initialized.get()) break;
                SystemClock.sleep(40);
            }
            var gotFrame = new CountDownLatch(1);
            var soughtInApp = new CountDownLatch(1);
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
                    @Override public void onPositionDiscontinuity(Player.PositionInfo oldPosition,
                            Player.PositionInfo newPosition, int reason) {
                        if (reason == Player.DISCONTINUITY_REASON_SEEK && oldPosition.positionMs == 0
                                && newPosition.positionMs == 250) soughtInApp.countDown();
                    }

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
            require(soughtInApp.await(5, TimeUnit.SECONDS), "catalog Activity did not seek from 0 to 250ms");
            // Do not count a blank/black video surface as a rendered picture.
            require(coloredPixels(bitmap) >= 30, "rendered frame was blank or grayscale");
            bitmap.recycle();

            phase = "return from playback to selected movie";
            prepareExitAt125Ms(activity, view, fixture);
            sendBackPress();
            awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_first);
            awaitStopReport(fixture);
            require(fixture.viewerTicks.get() == 1_250_000L,
                    "catalog-issued identity did not store the Activity exit position");
        } finally {
            runOnMainSync(() -> {
                if (!activity.isFinishing() && !activity.isDestroyed()) activity.finish();
            });
        }
        try (var independent = new LoopbackClip(clip)) {
            independent.release();
            phase = "provider resume on a fresh Media3 player";
            verifyProviderResume(independent, independent.base() + "/stream.mp4?MediaSourceId=second&PlaySessionId=visit");
            phase = "synthetic stop endpoint and account-scoped readback";
            verifyStopFixture(independent, selected);
        }
        phase = "Continue Watching after the catalog stop";
        requireResumeRow(fixture, 125L);
        phase = "reopen the selected movie after the saved stop";
        verifyCatalogReopensAtSavedPosition(owner, fixture);
        requireStaleFixtureStreamRejected(fixture.base());
        phase = "lost stop acknowledgment readback";
        try (var lostAck = new LoopbackClip(clip)) {
            lostAck.dropStopAck = true;
            // A constant zero for every other account would conceal a missing bookmark.
            lostAck.guestTicks = 3_750_000L;
            int port = lostAck.server.getLocalPort();
            var guest = new PreviewMovie("movie", port, selected, PreviewViewer.OTHER);
            require(guest.readResumeTicks() == 3_750_000L, "guest lost its own saved bookmark");
            var viewer = new PreviewMovie("movie", port, selected);
            require(viewer.reportStopped(175) == PreviewMovie.StopResult.POSITION_OBSERVED,
                    "client did not observe persisted progress after the lost acknowledgment");
            require(lostAck.stopAccepted.get() && lostAck.stopRequests.get() == 1,
                    "lost acknowledgment did not produce precisely one committed stop");
            require(guest.readResumeTicks() == 3_750_000L, "ambiguous stop changed another account");
            require(new PreviewMovie("movie", port, selected, PreviewViewer.MISMATCHED).readResumeTicks() == -1L,
                    "mismatched ticket reused a previous bookmark");
            require(new PreviewMovie("movie", port, selected, PreviewViewer.REOPENED).readResumeTicks() == 1_750_000L,
                    "new viewer ticket did not recover the committed position after switching accounts");
        }
        verifyUnavailableResumeDoesNotOverwrite(owner, clip);
    }

    // Seek to a stable positive position, then return focus to the picture.
    private void prepareExitAt125Ms(Activity activity, PlayerView view, LoopbackClip fixture)
            throws Exception {
        awaitPlaybackControls(activity, view, true);
        sendBackPress();
        awaitPlaybackControls(activity, view, false);
        runOnMainSync(() -> {
            var player = view.getPlayer();
            player.pause();
            player.seekTo(125);
        });
        awaitPausedPosition(view, 125);
        // Media3 opens its controls on a paused seek. Close the controls without closing the player.
        awaitPlaybackControls(activity, view, true, Player.STATE_READY);
        sendBackPress();
        awaitPlaybackControls(activity, view, false, Player.STATE_READY);
        require(fixture.stopRequests.get() == 0, "hiding controls unexpectedly reported a stop");
    }

    private void awaitPausedPosition(PlayerView view, long expectedMs) {
        var settled = new java.util.concurrent.atomic.AtomicBoolean();
        long positionDeadline = SystemClock.uptimeMillis() + 4_000;
        do {
            runOnMainSync(() -> {
                var player = view.getPlayer();
                settled.set(player.getPlaybackState() == Player.STATE_READY && !player.getPlayWhenReady()
                        && player.getCurrentPosition() == expectedMs);
            });
            if (settled.get()) break;
            SystemClock.sleep(30);
        } while (SystemClock.uptimeMillis() < positionDeadline);
        require(settled.get(), "paused seek did not settle at " + expectedMs + " ms");
    }

    private void awaitStopReport(LoopbackClip fixture) {
        long deadline = SystemClock.uptimeMillis() + 4_000;
        while (!fixture.stopAccepted.get() && SystemClock.uptimeMillis() < deadline) SystemClock.sleep(30);
        require(fixture.stopAccepted.get() && fixture.stopRequests.get() == 1,
                "fixture did not accept exactly one Activity stop report; attempts=" + fixture.stopRequests.get());
    }

    private void verifyUnavailableResumeDoesNotOverwrite(MainActivity owner, byte[] clip) throws Exception {
        phase = "unavailable progress allows playback but never writes a stop";
        awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_first);
        try (var fixture = new LoopbackClip(clip)) {
            reopenNetworkCatalog(owner, fixture);
            require(fixture.viewerTicks.get() == 2_500_000L, "expected a preexisting 250ms bookmark");
            fixture.failResumeRead = true;
            playAndCloseAt125WithResume(owner, fixture, -1L);
            require(fixture.failedResumeReads.get() == 1, "launch did not consume one failed progress read");
            waitForIdleSync();
            require(!fixture.stopAttempted.await(2, TimeUnit.SECONDS),
                    "player tried to replace an unreadable bookmark with a smaller position");
            fixture.failResumeRead = false;
            require(fixture.viewerTicks.get() == 2_500_000L && fixture.stopRequests.get() == 0,
                    "prior bookmark changed after read failure");

            phase = "explicit zero allows saving at actual player exit";
            fixture.viewerTicks.set(0L);
            fixture.holdMedia();
            playAndCloseAt125WithResume(owner, fixture, 0L);
            awaitStopReport(fixture);
            require(fixture.viewerTicks.get() == 1_250_000L, "explicit zero did not allow a new bookmark");
        }
    }

    private void playAndCloseAt125WithResume(MainActivity owner, LoopbackClip fixture, long expectedTicks)
            throws Exception {
        int streamRequests = fixture.requests.get();
        var activity = playFromCatalog(owner);
        try {
            require(activity.getIntent().getLongExtra(MainActivityKt.PREVIEW_RESUME_TICKS, Long.MIN_VALUE) == expectedTicks,
                    "expected resume result did not reach the debug player");
            fixture.release();
            phase = "Media Stop with pending seek, resumeTicks=" + expectedTicks;
            PlayerView video = activity.findViewById(R.id.video);
            prepareExitAt125Ms(activity, video, fixture);
            // One UI turn puts Stop inside the 800 ms seek debounce, not after the actual seek.
            var failure = new AtomicReference<RuntimeException>();
            runOnMainSync(() -> {
                try {
                    verifyPendingSeekStop(activity, video);
                } catch (RuntimeException e) {
                    failure.set(e); // Surface the exact failed step on the instrumentation thread.
                }
            });
            if (failure.get() != null) throw failure.get();
            awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_first);
            require(fixture.requests.get() > streamRequests, "player never read the fixture media");
        } finally {
            fixture.release();
            runOnMainSync(() -> {
                if (!activity.isFinishing() && !activity.isDestroyed()) activity.finish();
            });
        }
    }

    private static void verifyPendingSeekStop(Activity activity, PlayerView video) {
        var player = video.getPlayer();
        var preview = activity.findViewById(R.id.seek_preview);
        int focusPolicy = video.getDescendantFocusability();
        require(video.isFocused(), "picture did not have focus before digit 5");
        require(player != null && player.getPlaybackState() == Player.STATE_READY, "player not ready for digit 5");
        require(!player.getPlayWhenReady() && player.getCurrentPosition() == 125, "not paused at 125 ms before digit 5");
        require(player.isCurrentMediaItemSeekable(), "digit 5 needs a seekable movie");
        require(player.getDuration() > 0 && player.getDuration() / 2 != 125, "halfway target must differ from 125 ms");
        require(!preview.isShown(), "stale preview before digit 5");

        long t = SystemClock.uptimeMillis();
        require(activity.dispatchKeyEvent(new KeyEvent(t, t, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_5, 0)),
                "digit 5 DOWN was not consumed");
        require(preview.isShown(), "digit 5 DOWN did not open the seek preview");
        require(video.getDescendantFocusability() == focusPolicy, "seek preview changed control focus policy");
        require(video.getFocusedChild() == null, "Media3 kept a focused child after opening the seek preview");
        require(video.isFocused(), "Media3 controls took picture focus when the seek preview opened");
        require(activity.dispatchKeyEvent(new KeyEvent(t, t, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_5, 0)),
                "digit 5 UP was not consumed");
        require(preview.isShown(), "digit 5 UP dismissed the seek preview");
        require(player.getCurrentPosition() == 125, "digit 5 committed the preview before the debounce");

        int stop = KeyEvent.KEYCODE_MEDIA_STOP;
        require(activity.dispatchKeyEvent(new KeyEvent(t, t, KeyEvent.ACTION_DOWN, stop, 1)),
                "repeated Stop DOWN was not consumed");
        require(!activity.isFinishing(), "repeated Stop DOWN closed playback");
        require(preview.isShown(), "repeated Stop DOWN discarded the preview");
        require(activity.dispatchKeyEvent(new KeyEvent(t, t, KeyEvent.ACTION_UP, stop, 0)),
                "held Stop UP was not consumed");
        require(!activity.isFinishing(), "held Stop UP closed playback");
        require(preview.isShown(), "held Stop UP discarded the preview");
        require(player.getCurrentPosition() == 125, "held Stop committed a pending seek");

        long fresh = SystemClock.uptimeMillis();
        require(activity.dispatchKeyEvent(new KeyEvent(fresh, fresh, KeyEvent.ACTION_DOWN, stop, 0)),
                "fresh Stop DOWN was not consumed");
        require(activity.isFinishing(), "fresh Stop DOWN did not close playback");
        require(!preview.isShown(), "fresh Stop DOWN did not discard the preview");
        require(activity.dispatchKeyEvent(new KeyEvent(fresh, fresh, KeyEvent.ACTION_UP, stop, 0)),
                "fresh Stop UP was not consumed");
        require(player.getCurrentPosition() == 125, "fresh Stop saved the preview instead of the actual position");
    }

    private void reopenNetworkCatalog(MainActivity owner, LoopbackClip fixture) throws Exception {
        awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_first);
        sendBackPress();
        awaitShell(owner, R.string.nav_library, R.id.preview_catalog_card);
        runOnMainSync(() -> owner.bindPreviewLibrary(new PreviewLibrary(fixture.server.getLocalPort())));
        sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);
        awaitNetworkMovies(owner);
    }

    private void awaitNetworkMovies(MainActivity owner) throws Exception {
        var visible = new java.util.concurrent.atomic.AtomicBoolean();
        var onClose = new java.util.concurrent.atomic.AtomicBoolean();
        var status = new AtomicReference<String>();
        long deadline = SystemClock.uptimeMillis() + 5_000;
        do {
            runOnMainSync(() -> {
                var row = (TextView) owner.findViewById(R.id.preview_catalog_first);
                visible.set(row != null && row.isShown() && "Fixture Live Movie".contentEquals(row.getText())
                        && row.getParent() instanceof android.view.ViewGroup list && list.getChildCount() == 4
                        && list.getChildAt(3) instanceof TextView last && "Other".contentEquals(last.getText()));
                var focused = owner.getCurrentFocus();
                onClose.set(focused != null && focused.getId() == R.id.preview_catalog_close);
                status.set(((TextView) owner.findViewById(R.id.status)).getText().toString());
            });
            if (visible.get()) break;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        require(visible.get(), "network catalog was not rendered; status=" + status.get());
        if (onClose.get()) sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_DOWN);
        awaitShell(owner, R.string.preview_catalog_card, R.id.preview_catalog_first);
    }

    private static void requirePlaybackInfoRefused(String base, String token, String account) throws Exception {
        var link = (HttpURLConnection) new URL(base + "/Items/movie/PlaybackInfo?UserId=" + account)
                .openConnection(Proxy.NO_PROXY);
        link.setInstanceFollowRedirects(false);
        link.setConnectTimeout(2_000);
        link.setReadTimeout(2_000);
        link.setRequestMethod("POST");
        link.setRequestProperty("X-Emby-Token", token);
        try {
            require(link.getResponseCode() == 401, "PlaybackInfo accepted a static, expired or wrong-account ticket");
        } finally {
            link.disconnect();
        }
    }

    private static void requireStaleFixtureStreamRejected(String base) throws Exception {
        var link = (HttpURLConnection) new URL(base + "/stream.mp4?MediaSourceId=second&PlaySessionId=visit")
                .openConnection(Proxy.NO_PROXY);
        link.setInstanceFollowRedirects(false);
        link.setConnectTimeout(2_000);
        link.setReadTimeout(2_000);
        try {
            require(link.getResponseCode() == 410, "old fixture playback session still served media");
        } finally {
            link.disconnect();
        }
    }

    private void awaitPreviewSeek(PlayerView view, LoopbackClip fixture, long expectedMs) throws Exception {
        var installed = new java.util.concurrent.atomic.AtomicBoolean();
        var resumed = new CountDownLatch(1);
        long deadline = SystemClock.uptimeMillis() + 4_000;
        do {
            runOnMainSync(() -> {
                var player = view.getPlayer();
                if (player == null || installed.getAndSet(true)) return;
                player.addListener(new Player.Listener() {
                    @Override public void onPositionDiscontinuity(Player.PositionInfo oldPosition,
                            Player.PositionInfo newPosition, int reason) {
                        if (reason == Player.DISCONTINUITY_REASON_SEEK &&
                                oldPosition.positionMs == 0 && newPosition.positionMs == expectedMs) resumed.countDown();
                    }
                });
            });
            if (installed.get()) break;
            SystemClock.sleep(30);
        } while (SystemClock.uptimeMillis() < deadline);
        require(installed.get(), "reopened player did not mount its Media3 view");
        fixture.release();
        require(resumed.await(10, TimeUnit.SECONDS),
                "player did not seek to the expected bookmark: " + expectedMs + " ms");
    }

    private void verifyCatalogReopensAtSavedPosition(MainActivity owner, LoopbackClip fixture) throws Exception {
        int oldLoginCount = fixture.auth.logins.get();
        reopenNetworkCatalog(owner, fixture);
        require(fixture.auth.logins.get() == oldLoginCount + 1, "did not obtain a new catalog ticket");
        requirePlaybackInfoRefused(fixture.base(), "issued-" + oldLoginCount, "viewer");
        requirePlaybackInfoRefused(fixture.base(), "issued-" + (oldLoginCount + 1), "guest");
        fixture.holdMedia();
        var activity = playFromCatalog(owner);
        try {
            require((fixture.base() + "/stream.mp4?MediaSourceId=second&PlaySessionId=visit-next")
                            .equals(activity.getIntent().getStringExtra(MainActivityKt.VIDEO_URI)),
                    "App did not negotiate the fresh playback session for the exact version");
            var view = (PlayerView) activity.findViewById(R.id.video);
            awaitPreviewSeek(view, fixture, 125L);
            phase = "TV numpad percentage seek";
            awaitPlaybackControls(activity, view, true);
            runOnMainSync(() -> view.getPlayer().pause());
            sendBackPress();
            awaitPlaybackControls(activity, view, false);
            var half = new java.util.concurrent.atomic.AtomicLong();
            runOnMainSync(() -> {
                half.set(view.getPlayer().getDuration() / 2);
                long down = SystemClock.uptimeMillis();
                activity.dispatchKeyEvent(new KeyEvent(down, down, KeyEvent.ACTION_DOWN,
                        KeyEvent.KEYCODE_NUMPAD_5, 0, KeyEvent.META_NUM_LOCK_ON));
                activity.dispatchKeyEvent(new KeyEvent(down, down, KeyEvent.ACTION_UP,
                        KeyEvent.KEYCODE_NUMPAD_5, 0, KeyEvent.META_NUM_LOCK_ON));
            });
            require(half.get() > 0, "test movie duration unavailable");
            awaitPausedPosition(view, half.get());
            require(fixture.stopRequests.get() == 1, "reopening or seeking sent an extra stop report");
        } finally {
            fixture.release();
            runOnMainSync(() -> {
                if (!activity.isFinishing() && !activity.isDestroyed()) activity.finish();
            });
        }
    }

    // Exercise the synthetic server before wiring Activity lifecycle to POST.
    private void verifyStopFixture(LoopbackClip fixture, EmbySourceDecoder.Source source) throws Exception {
        int port = fixture.server.getLocalPort();
        var viewer = new PreviewMovie("movie", port, source, PreviewViewer.REOPENED);
        var guest = new PreviewMovie("movie", port, source, PreviewViewer.OTHER);
        require(viewer.readResumeTicks() == 2_500_000L, "unexpected fixture start position");
        require(postFixtureStop(fixture.base(), "fixture-guest", "visit") == 401,
                "guest ticket posted progress for the viewer");
        require(postFixtureStop(fixture.base(), "fixture-only", "foreign") == 409,
                "mismatched play session posted progress");
        require(viewer.readResumeTicks() == 2_500_000L, "rejected stops changed progress");
        require(postFixtureStop(fixture.base(), "fixture-only", "visit") == 204,
                "matching stop was rejected");
        require(postFixtureStop(fixture.base(), "fixture-only", "visit") == 409,
                "duplicate stop was accepted");
        require(viewer.readResumeTicks() == 1_250_000L && guest.readResumeTicks() == 0L,
                "stop readback lost progress or changed the other account");
    }

    private static int postFixtureStop(String base, String ticket, String session) throws Exception {
        var connection = (HttpURLConnection) new URL(base + "/Sessions/Playing/Stopped")
                .openConnection(Proxy.NO_PROXY);
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(2_000);
        connection.setReadTimeout(2_000);
        connection.setRequestMethod("POST");
        connection.setRequestProperty("X-Emby-Token", ticket);
        connection.setRequestProperty("Content-Type", "application/json");
        byte[] body = ("{\"ItemId\":\"movie\",\"MediaSourceId\":\"second\",\"PlaySessionId\":\"" + session
                + "\",\"PositionTicks\":1250000}").getBytes(StandardCharsets.UTF_8);
        connection.setDoOutput(true);
        connection.setFixedLengthStreamingMode(body.length);
        try {
            try (var output = connection.getOutputStream()) { output.write(body); }
            return connection.getResponseCode();
        } finally {
            connection.disconnect();
        }
    }

    // Runs after the UI player has returned focus; this separate player never
    // requests window focus or alters the D-pad/pixel-copy test.
    private void verifyProviderResume(LoopbackClip fixture, String url) throws Exception {
        long ticks = readFixtureProgress(fixture.base(), "");
        long zero = readFixtureProgress(fixture.base(), "?case=zero");
        long missing = readFixtureProgress(fixture.base(), "?case=missing");
        long wrong = readFixtureProgress(fixture.base(), "?case=wrong-item");
        long outOfClip = readFixtureProgress(fixture.base(), "?case=out-of-clip");
        require(zero == 0 && missing == -1 && wrong == -1 && outOfClip == 600_000_000L,
                "TV fixture confused explicit zero, invalid metadata or out-of-clip ticks");
        require(ticks == 2_500_000L, "fixture resume readback did not contain 250 ms");
        var opened = new CountDownLatch(1);
        var jumped = new CountDownLatch(1);
        var failure = new AtomicReference<String>();
        var seekEvents = new AtomicInteger();
        var playerRef = new AtomicReference<androidx.media3.exoplayer.ExoPlayer>();
        try {
            runOnMainSync(() -> {
                var player = new androidx.media3.exoplayer.ExoPlayer.Builder(getTargetContext()).build();
                playerRef.set(player);
                player.addListener(new Player.Listener() {
                    @Override public void onPlaybackStateChanged(int state) {
                        if (state == Player.STATE_READY) opened.countDown();
                    }

                    @Override public void onPositionDiscontinuity(Player.PositionInfo oldPosition,
                            Player.PositionInfo newPosition, int reason) {
                        if (reason != Player.DISCONTINUITY_REASON_SEEK) return;
                        seekEvents.incrementAndGet();
                        if (oldPosition.positionMs == 0 && newPosition.positionMs == 250) {
                            jumped.countDown();
                        } else {
                            failure.set("unexpected seek " + oldPosition.positionMs + " -> " + newPosition.positionMs);
                            jumped.countDown();
                        }
                    }

                    @Override public void onPlayerError(PlaybackException error) {
                        failure.set(error.getErrorCodeName());
                        opened.countDown();
                        jumped.countDown();
                    }
                });
                player.setPlayWhenReady(false);
                player.setMediaItem(androidx.media3.common.MediaItem.fromUri(url));
                player.prepare();
            });
            require(opened.await(12, TimeUnit.SECONDS), "Media3 resume fixture did not become ready");
            require(failure.get() == null, "Media3 resume open: " + failure.get());
            runOnMainSync(() -> {
                var player = playerRef.get();
                if (applyProviderResume(player, zero) != 0 || applyProviderResume(player, missing) != -1 ||
                        applyProviderResume(player, wrong) != -1 || applyProviderResume(player, outOfClip) != -1 ||
                        player.getCurrentPosition() != 0 || seekEvents.get() != 0 || failure.get() != null) {
                    failure.set("zero or invalid fixture progress caused a seek");
                    jumped.countDown();
                    return;
                }
                long decision = applyProviderResume(player, ticks);
                if (decision != 250) {
                    failure.set("expected a fresh seekable timeline and Rust resume at 250 ms");
                    jumped.countDown();
                    return;
                }
            });
            require(jumped.await(5, TimeUnit.SECONDS), "Media3 did not report the resume seek");
            long deadline = SystemClock.uptimeMillis() + 5000;
            var settled = new java.util.concurrent.atomic.AtomicBoolean();
            do {
                runOnMainSync(() -> {
                    var player = playerRef.get();
                    settled.set(player.getPlaybackState() == Player.STATE_READY && !player.getPlayWhenReady()
                            && player.getCurrentPosition() == 250 && player.getBufferedPosition() > 250);
                });
                if (settled.get() || failure.get() != null) break;
                SystemClock.sleep(25);
            } while (SystemClock.uptimeMillis() < deadline);
            require(failure.get() == null && settled.get() && seekEvents.get() == 1,
                    "Media3 did not settle at buffered 250 ms with exactly one seek: " + failure.get());
        } finally {
            runOnMainSync(() -> {
                var player = playerRef.getAndSet(null);
                if (player != null) player.release();
            });
        }
    }

    private static long applyProviderResume(Player player, long ticks) {
        long decision = RustCore.INSTANCE.providerResumeMs(ticks, player.getDuration(),
                player.isCurrentMediaItemSeekable());
        if (decision > 0) player.seekTo(decision);
        return decision;
    }

    private static long readFixtureProgress(String base, String fixtureCase) throws Exception {
        var connection = (HttpURLConnection) new URL(base + "/Users/viewer/Items/movie" + fixtureCase)
                .openConnection(Proxy.NO_PROXY);
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(3000);
        connection.setReadTimeout(3000);
        connection.setRequestProperty("X-Emby-Token", "fixture-only");
        try {
            require(connection.getResponseCode() == 200, "fixture progress HTTP failed");
            try (var input = connection.getInputStream()) {
                byte[] body = input.readNBytes(1025);
                require(body.length <= 1024, "fixture progress over bound");
                var row = new org.json.JSONObject(new String(body, StandardCharsets.UTF_8));
                if (!"movie".equals(row.opt("Id"))) return -1;
                var data = row.optJSONObject("UserData");
                Object value = data == null ? null : data.opt("PlaybackPositionTicks");
                return value instanceof Integer || value instanceof Long ? ((Number) value).longValue() : -1;
            }
        } finally {
            connection.disconnect();
        }
    }

    private void awaitPlaybackControls(Activity activity, PlayerView video, boolean visible) {
        awaitPlaybackControls(activity, video, visible, Player.STATE_ENDED);
    }

    private void awaitPlaybackControls(Activity activity, PlayerView video, boolean visible, int expectedState) {
        long deadline = SystemClock.uptimeMillis() + 4000;
        var mismatch = new AtomicReference<String>();
        do {
            runOnMainSync(() -> {
                var player = video.getPlayer();
                var controls = video.findViewById(androidx.media3.ui.R.id.exo_controller);
                int state = player == null ? -1 : player.getPlaybackState();
                boolean focused = activity.hasWindowFocus();
                boolean shown = controls != null && controls.isShown();
                boolean ready = visible ? shown && video.isControllerFullyVisible()
                        : controls != null && !shown && video.isFocused();
                if (focused && video.hasFocus() && video.isShown() && !activity.isFinishing() &&
                        state == expectedState && ready) {
                    mismatch.set(null);
                } else {
                    mismatch.set("state=" + state + ", windowFocused=" + focused +
                            ", controlsShown=" + shown + ", playerHasFocus=" + video.hasFocus() +
                            ", videoFocused=" + video.isFocused());
                }
            });
            if (mismatch.get() == null) return;
            SystemClock.sleep(40);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new IllegalStateException("TV expected focused player state=" + expectedState + " with controlsVisible=" +
                visible + "; found " + mismatch.get());
    }

    private static void verifyCatalog(String base) throws Exception {
        var shelf = new CatalogRefresh();
        var first = shelf.start("isolated-catalog");
        var step = shelf.accept(first, readPage(base, "valid", first.getOffset()));
        require(step instanceof CatalogRefresh.Result.More, "TV catalog prematurely published first page");
        var more = ((CatalogRefresh.Result.More) step).getRequest();
        require(more.getOffset() == 2, "TV cursor ignored the short page");
        require(shelf.accept(more, readPage(base, "valid", more.getOffset()))
                instanceof CatalogRefresh.Result.Published, "complete HTTP catalog not published");
        var settled = shelf.getSnapshot();
        require(settled.size() == 3 && settled.get(1).getType().equals("Series") &&
                settled.get(2).getId().equals("c"), "wrong TV catalog rows/order");
        String[] bad = {"duplicate", "missing", "fractional", "trailing", "auth", "slow"};
        int[] errors = {-9, -9, -9, -9, -5, -2};
        for (int i = 0; i < bad.length; i++) {
            first = shelf.start("isolated-catalog");
            step = shelf.accept(first, readPage(base, "valid", first.getOffset()));
            require(step instanceof CatalogRefresh.Result.More, "could not stage known prefix");
            more = ((CatalogRefresh.Result.More) step).getRequest();
            var failed = shelf.accept(more, readPage(base, bad[i], more.getOffset()));
            require(failed instanceof CatalogRefresh.Result.Rejected rejected && rejected.getCode() == errors[i],
                    "TV catalog failed to reject " + bad[i]);
            require(shelf.getSnapshot() == settled, "failed HTTP refresh changed old snapshot");
        }
    }

    private static CatalogRefresh.Page readPage(String base, String scenario, int offset) throws Exception {
        var link = (HttpURLConnection) new URL(base + "/Users/viewer/Items?ParentId=" + scenario
                + "&StartIndex=" + offset + "&Limit=100&EnableTotalRecordCount=true").openConnection(Proxy.NO_PROXY);
        link.setInstanceFollowRedirects(false);
        link.setConnectTimeout(3000);
        link.setReadTimeout(scenario.equals("slow") ? 250 : 3000);
        link.setRequestProperty("X-Emby-Token", "fixture-only");
        try {
            int status = link.getResponseCode();
            if (status != 200) return EmbyCatalogDecoder.INSTANCE.decode(status, null);
            try (var input = link.getInputStream()) {
                // Read one past the limit so a truncated valid prefix cannot be mistaken for the body.
                int max = 256 * 1024;
                byte[] bytes = input.readNBytes(max + 1);
                return EmbyCatalogDecoder.INSTANCE.decode(status, bytes.length > max ? null :
                        StandardCharsets.UTF_8.newDecoder().decode(java.nio.ByteBuffer.wrap(bytes)).toString());
            }
        } catch (SocketTimeoutException failure) {
            return EmbyCatalogDecoder.INSTANCE.decode(-1, null);
        } catch (java.nio.charset.CharacterCodingException failure) {
            return EmbyCatalogDecoder.INSTANCE.decode(200, null);
        } catch (IOException failure) {
            return EmbyCatalogDecoder.INSTANCE.decode(-3, null);
        } finally {
            link.disconnect();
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

    /** Issues a distinct ticket and library on each login so stale or fixed bindings cannot pass. */
    private static final class CatalogLogin {
        enum Mode { OK, DENIED, FOREIGN_USER, DUPLICATE_TOKEN, INVALID_VIEW, AMBIGUOUS, EMPTY }
        volatile Mode mode = Mode.OK;
        final AtomicInteger logins = new AtomicInteger();
        final AtomicInteger views = new AtomicInteger();
        final AtomicInteger itemAttempts = new AtomicInteger();
        private String ticket;
        private String account;
        private String library;

        boolean serve(String request, String identity, String token, int length, BufferedReader input, OutputStream out)
                throws Exception {
            boolean login = request.startsWith("POST /Users/AuthenticateByName HTTP/");
            if (request.startsWith("GET /Users/viewer/Items?")) itemAttempts.incrementAndGet();
            if (!login && !request.startsWith("GET /Users/viewer/Views HTTP/")) return false;
            boolean identified = identity != null && identity.startsWith("MediaBrowser ") && !identity.contains("Token=");
            if (login) logins.incrementAndGet(); else views.incrementAndGet();
            String response;
            if (login) {
                ticket = null;
                account = null;
                library = null;
                String expected = "{\"Username\":\"fixture-user\",\"Pw\":\"fixture-password\"}";
                if (!identified || token != null || length != expected.length()
                        || !matchesBody(input, expected) || mode == Mode.DENIED) {
                    LoopbackClip.headers(out, "401 Unauthorized", 0, "", "application/json");
                    return true;
                }
                ticket = "issued-" + logins.get();
                account = mode == Mode.FOREIGN_USER ? "guest" : "viewer";
                String duplicate = mode == Mode.DUPLICATE_TOKEN ? "\"AccessToken\":\"old\"," : "";
                response = "{" + duplicate + "\"AccessToken\":\"" + ticket + "\",\"User\":{\"Id\":\"" + account + "\"}}";
            } else {
                if (!identified || !acceptsTicket(token)) {
                    LoopbackClip.headers(out, "401 Unauthorized", 0, "", "application/json");
                    return true;
                }
                library = "preview" + (views.get() % 2 == 0 ? "beta" : "alpha");
                String first = mode == Mode.AMBIGUOUS ? "movies" : "music";
                String id = mode == Mode.INVALID_VIEW ? "bad&view" : library;
                response = mode == Mode.EMPTY ? "{\"TotalRecordCount\":0,\"Items\":[]}" :
                        "{\"TotalRecordCount\":2,\"Items\":[{\"Id\":\"other\",\"CollectionType\":\"" + first + "\"},"
                                + "{\"Id\":\"" + id + "\",\"CollectionType\":\"movies\"}]}";
            }
            byte[] body = response.getBytes(StandardCharsets.UTF_8);
            LoopbackClip.headers(out, "200 OK", body.length, "", "application/json");
            out.write(body);
            out.flush();
            return true;
        }

        private static boolean matchesBody(BufferedReader input, String expected) throws IOException {
            // Fixed ASCII payload with Content-Length, not a line-delimited HTTP body.
            for (int i = 0; i < expected.length(); i++) if (input.read() != expected.charAt(i)) return false;
            return true;
        }

        boolean accepts(String token, String parent) {
            return acceptsTicket(token) && parent.equals(library);
        }

        boolean acceptsTicket(String token) {
            return "viewer".equals(account) && ticket != null && ticket.equals(token);
        }
    }

    private static final class LoopbackClip implements AutoCloseable {
        private final ServerSocket server;
        private final byte[] clip;
        private volatile CountDownLatch listenerReady = new CountDownLatch(1);
        private final Thread worker;
        final AtomicInteger requests = new AtomicInteger();
        final AtomicInteger stopRequests = new AtomicInteger();
        final CountDownLatch stopAttempted = new CountDownLatch(1);
        enum FeedMode {
            OK, EMPTY, FAILED, MISSING_ITEMS, MISSING_TOTAL, INCOMPLETE, DUPLICATE, MISSING_TICKS,
            WRONG_TYPE, END, FOREIGN_USER
        }
        volatile FeedMode feedMode = FeedMode.OK;
        final AtomicInteger feedReads = new AtomicInteger();
        final AtomicInteger nonFeedRequests = new AtomicInteger();
        final AtomicInteger failedResumeReads = new AtomicInteger();
        volatile boolean failResumeRead;
        final CatalogLogin auth = new CatalogLogin();
        final AtomicInteger totalRequests = new AtomicInteger();
        final AtomicInteger previewPages = new AtomicInteger();
        volatile boolean failPreviewSecondPage;
        volatile boolean largePreview;
        volatile boolean holdSearchPage;
        final CountDownLatch pageWaiting = new CountDownLatch(1);
        final CountDownLatch pageRelease = new CountDownLatch(1);
        volatile boolean dropStopAck;
        volatile long guestTicks;
        private final java.util.concurrent.atomic.AtomicBoolean stopAccepted = new java.util.concurrent.atomic.AtomicBoolean();
        private final java.util.concurrent.atomic.AtomicLong viewerTicks =
                new java.util.concurrent.atomic.AtomicLong(2_500_000L);

        LoopbackClip(byte[] clip) throws Exception {
            this.clip = clip;
            server = new ServerSocket(0, 4, InetAddress.getByName("127.0.0.1"));
            worker = new Thread(this::accept, "viora-test-loopback");
            worker.setDaemon(true);
            worker.start();
        }

        String base() { return "http://127.0.0.1:" + server.getLocalPort(); }
        void release() { listenerReady.countDown(); }
        void holdMedia() { listenerReady = new CountDownLatch(1); }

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

        // Keep the HTTP split at 2 + 19, independent of the 20 + 1 displayed rows.
        private static String largePreviewPage(boolean first) {
            var items = new java.util.StringJoiner(",", "{\"TotalRecordCount\":21,\"Items\":[", "]}");
            for (int i = first ? 1 : 3; i <= (first ? 2 : 21); i++) {
                String id = i == 1 ? "movie" : "movie-" + i;
                items.add("{\"Id\":\"" + id + "\",\"Type\":\"Movie\",\"Name\":\"Movie " + i + "\"}");
            }
            return items.toString();
        }

        final AtomicInteger playedReads = new AtomicInteger();
        static final String EMPTY_PLAYED = "{\"TotalRecordCount\":0,\"Items\":[]}";
        // The first movie also appears in Resume. Keep both sections independent.
        static final String PLAYED_SAMPLE = """
                {"TotalRecordCount":4,"Items":[
                  {"Id":"movie","Type":"Movie","Name":"Fixture Live Movie","ProviderIds":{"Tmdb":"6"},
                    "UserData":{"Played":true,"PlaybackPositionTicks":0}},
                  {"Id":"latest","Type":"Episode","Name":"Last Episode","SeriesName":"Show",
                    "UserData":{"Played":true}},
                  {"Id":"older","Type":"Episode","Name":"Old Episode","SeriesName":"Show",
                    "UserData":{"Played":true}},
                  {"Id":"copy","Type":"Movie","Name":"Other Movie Version","ProviderIds":{"tmdb":"6"},
                    "UserData":{"Played":true}}]}
                """;
        volatile String playedBody = EMPTY_PLAYED;

        private static String playedPage(int count) {
            var rows = new java.util.StringJoiner(",", "{\"TotalRecordCount\":" + count + ",\"Items\":[", "]}");
            for (int i = 0; i < count; i++) {
                rows.add("{\"Id\":\"film-" + i + "\",\"Type\":\"Movie\",\"Name\":\"Remake\","
                        + "\"ProductionYear\":" + (1920 + i) + ",\"UserData\":{\"Played\":true}}");
            }
            return rows.toString();
        }

        final AtomicInteger favoriteReads = new AtomicInteger();
        static final String FAVORITE_PAGE_ONE = """
                {"TotalRecordCount":4,"StartIndex":0,"Items":[
                  {"Id":"film","Type":"Movie","Name":"Film","ProviderIds":{"Tmdb":"6"},
                    "ProductionYear":2024,"UserData":{"IsFavorite":true}},
                  {"Id":"show","Type":"Series","Name":"Show","ProviderIds":{"Tmdb":"6"},
                    "UserData":{"IsFavorite":true}}]}
                """;
        static final String FAVORITE_PAGE_TWO = """
                {"TotalRecordCount":4,"StartIndex":2,"Items":[
                  {"Id":"copy","Type":"Movie","Name":"Other Version","ProviderIds":{"Tmdb":"6"},
                    "UserData":{"IsFavorite":true}},
                  {"Id":"dub","Type":"Movie","Name":"Ｆｉｌｍ！","ProductionYear":2025,
                    "UserData":{"IsFavorite":true}}]}
                """;
        volatile String favoriteFirst = FAVORITE_PAGE_ONE;
        volatile String favoriteNext = FAVORITE_PAGE_TWO;
        volatile boolean holdFavorite;
        final CountDownLatch favoriteStarted = new CountDownLatch(1);
        final CountDownLatch favoriteContinue = new CountDownLatch(1);

        private void serveFavorite(String token, OutputStream out, boolean first) throws Exception {
            favoriteReads.incrementAndGet();
            if (holdFavorite && first) {
                favoriteStarted.countDown();
                favoriteContinue.await(2, TimeUnit.SECONDS);
            }
            serveList(token, out, first ? favoriteFirst : favoriteNext);
        }

        private void servePlayed(String token, OutputStream out) throws Exception {
            playedReads.incrementAndGet();
            serveList(token, out, playedBody);
        }

        private void serveList(String token, OutputStream out, String content) throws Exception {
            if (!auth.acceptsTicket(token)) {
                headers(out, "401 Unauthorized", 0, "", "application/json");
            } else if (content == null) {
                headers(out, "503 Service Unavailable", 0, "", "application/json");
            } else {
                byte[] body = content.getBytes(StandardCharsets.UTF_8);
                headers(out, "200 OK", body.length, "", "application/json");
                out.write(body);
                out.flush();
            }
        }

        private void serveResumeFeed(String token, OutputStream out) throws Exception {
            feedReads.incrementAndGet();
            if (!auth.acceptsTicket(token)) {
                headers(out, "401 Unauthorized", 0, "", "application/json");
                return;
            }
            String movie = "{\"Id\":\"movie\",\"Type\":\"Movie\",\"Name\":\"Fixture Live Movie\","
                    + "\"RunTimeTicks\":5000000,\"UserData\":{\"Played\":false,\"PlaybackPositionTicks\":"
                    + viewerTicks.get() + "}}";
            String start = "{\"Id\":\"start\",\"Type\":\"Episode\",\"Name\":\"New\","
                    + "\"RunTimeTicks\":5000000,\"UserData\":{\"Played\":false,\"PlaybackPositionTicks\":0}}";
            if (feedMode == FeedMode.FAILED) {
                headers(out, "503 Service Unavailable", 0, "", "application/json");
                return;
            }
            String content = switch (feedMode) {
                case OK -> "{\"TotalRecordCount\":3,\"Items\":[" + movie + "," + start + ","
                        + movie.replace("\"movie\"", "\"finished\"").replace("false", "true") + "]}";
                case EMPTY -> "{\"TotalRecordCount\":0,\"Items\":[]}";
                case MISSING_TOTAL -> "{\"Items\":[]}";
                case MISSING_ITEMS -> "{\"TotalRecordCount\":0}";
                case INCOMPLETE -> "{\"TotalRecordCount\":1,\"Items\":[]}";
                case DUPLICATE -> "{\"TotalRecordCount\":2,\"Items\":[" + movie + "," + movie + "]}";
                case FOREIGN_USER -> "{\"TotalRecordCount\":1,\"Items\":["
                        + movie.replace("\"Played\":", "\"UserId\":\"guest\",\"Played\":") + "]}";
                case MISSING_TICKS, WRONG_TYPE, END -> {
                    String bad = switch (feedMode) {
                        case MISSING_TICKS -> start.replace("PlaybackPositionTicks", "Missing");
                        case WRONG_TYPE -> start.replace(":0}", ":\"0\"}");
                        default -> start.replace(":0}", ":5000000}");
                    };
                    yield "{\"TotalRecordCount\":2,\"Items\":[" + movie + "," + bad + "]}";
                }
                case FAILED -> throw new IllegalStateException();
            };
            byte[] body = content.getBytes(StandardCharsets.UTF_8);
            headers(out, "200 OK", body.length, "", "application/json");
            out.write(body);
            out.flush();
        }

        private void serve(Socket socket) throws Exception {
            var buffered = new BufferedReader(new InputStreamReader(socket.getInputStream(), StandardCharsets.US_ASCII));
            String request = buffered.readLine();
            if (request == null) return;
            totalRequests.incrementAndGet();
            boolean standaloneInfo = request.startsWith("POST /Items/movie/PlaybackInfo HTTP/");
            boolean previewInfo = request.startsWith("POST /Items/movie/PlaybackInfo?");
            boolean viewerInfo = request.startsWith("POST /Items/movie/PlaybackInfo?UserId=viewer HTTP/");
            boolean oldVideo = request.startsWith("GET /stream.mp4?MediaSourceId=second&PlaySessionId=visit HTTP/");
            boolean nextVideo = request.startsWith("GET /stream.mp4?MediaSourceId=second&PlaySessionId=visit-next HTTP/");
            String range = null;
            int bodyLength = -1;
            String identity = null;
            String token = null;
            boolean authenticated = false;
            boolean reopened = false;
            boolean guest = false;
            for (String header; (header = buffered.readLine()) != null && !header.isEmpty();) {
                if (header.toLowerCase(Locale.ROOT).startsWith("range:")) range = header.substring(6).trim();
                if (header.regionMatches(true, 0, "Content-Length:", 0, 15))
                    bodyLength = Integer.parseInt(header.substring(15).trim());
                if (header.regionMatches(true, 0, "X-Emby-Authorization:", 0, 21)) identity = header.substring(21).trim();
                if (header.regionMatches(true, 0, "X-Emby-Token:", 0, 13)) token = header.substring(13).trim();
                if (header.equalsIgnoreCase("X-Emby-Token: fixture-only")) authenticated = true;
                if (header.equalsIgnoreCase("X-Emby-Token: fixture-viewer-reopened")) reopened = true;
                if (header.equalsIgnoreCase("X-Emby-Token: fixture-guest")) guest = true;
            }
            var out = socket.getOutputStream();
            if (request.startsWith("GET /Users/viewer/Items/Resume?Limit=20&MediaTypes=Video"
                    + "&Fields=UserData,UserDataPlayCount,UserDataLastPlayedDate HTTP/")) {
                serveResumeFeed(token, out);
                return;
            }
            if (request.startsWith("GET /Users/viewer/Items?Recursive=true&IncludeItemTypes=Movie,Episode"
                    + "&Filters=IsPlayed&StartIndex=0&Limit=60&SortBy=DatePlayed&SortOrder=Descending"
                    + "&Fields=UserData,ProviderIds,ProductionYear,SeriesName,SeriesId HTTP/")) {
                servePlayed(token, out);
                return;
            }
            if (request.startsWith("GET /Users/viewer/Items?Recursive=true&IncludeItemTypes=Movie,Series"
                    + "&Filters=IsFavorite&StartIndex=")) {
                for (int offset : new int[] {0, 2}) {
                    if (request.contains("&StartIndex=" + offset + "&Limit=100&SortBy=SortName&SortOrder=Ascending"
                            + "&Fields=UserData,ProviderIds,ProductionYear HTTP/")) {
                        serveFavorite(token, out, offset == 0);
                        return;
                    }
                }
            }
            if (!request.startsWith("POST /Users/AuthenticateByName HTTP/")) nonFeedRequests.incrementAndGet();
            if (auth.serve(request, identity, token, bodyLength, buffered, out)) return;
            var catalog = java.util.regex.Pattern.compile(
                    "GET /Users/viewer/Items\\?ParentId=([a-z]+)&StartIndex=([02])&Limit=100&EnableTotalRecordCount=true HTTP/1\\.[01]")
                    .matcher(request);
            if (catalog.matches()) {
                String scenario = catalog.group(1);
                boolean preview = scenario.startsWith("preview");
                if (preview ? !auth.accepts(token, scenario) : auth.logins.get() != 0 || !authenticated || scenario.equals("auth")) {
                    headers(out, "401 Unauthorized", 0, "", "application/json");
                    return;
                }
                String content;
                if (preview) {
                    previewPages.incrementAndGet();
                    if (failPreviewSecondPage && catalog.group(2).equals("2")) {
                        headers(out, "503 Service Unavailable", 0, "", "application/json");
                        return;
                    }
                    boolean first = catalog.group(2).equals("0");
                    if (holdSearchPage && !first) {
                        holdSearchPage = false;
                        pageWaiting.countDown();
                        if (!pageRelease.await(2, TimeUnit.SECONDS)) return;
                    }
                    if (largePreview) content = largePreviewPage(first);
                    else content = first
                            ? "{\"TotalRecordCount\":3,\"Items\":[{\"Id\":\"movie\",\"Name\":\"Fixture Live Movie\",\"Type\":\"Movie\"},"
                                + "{\"Id\":\"sample-two\",\"Name\":\"Fixture Series\",\"Type\":\"Series\"}]}"
                            : "{\"TotalRecordCount\":3,\"Items\":[{\"Id\":\"other\",\"Name\":\"Other\",\"Type\":\"Movie\"}]}";
                } else if (catalog.group(2).equals("0")) {
                    content = """
                            {"TotalRecordCount":3,"Items":[{"Id":"a","Name":"One","Type":"Movie"},{"Id":"b","Name":"Two","Type":"Series"}]}
                            """;
                } else {
                    String last = """
                            {"TotalRecordCount":3,"Items":[{"Id":"c","Name":"Three","Type":"Movie"}]}
                            """;
                    content = switch (scenario) {
                        case "duplicate" -> last.replace("\"c\"", "\"a\"");
                        case "missing" -> "{\"Items\":[]}";
                        case "fractional" -> last.replace(":3,", ":3.5,");
                        case "trailing" -> last + "{}";
                        default -> last;
                    };
                }
                if (scenario.equals("slow")) Thread.sleep(550);
                byte[] page = content.getBytes(StandardCharsets.UTF_8);
                headers(out, "200 OK", page.length, "", "application/json");
                out.write(page);
                out.flush();
                return;
            }
            // Once login is attempted, the app path must use its current issued ticket.
            // Static tickets are only available on separate, never-logged-in fixtures.
            boolean networkCatalog = auth.logins.get() != 0;
            boolean viewerAuthorized = networkCatalog ? auth.acceptsTicket(token) : (authenticated ^ reopened) && !guest;
            if (request.startsWith("POST /Sessions/Playing/Stopped HTTP/")) {
                stopRequests.incrementAndGet();
                stopAttempted.countDown();
                String status;
                if (!viewerAuthorized) {
                    status = "401 Unauthorized";
                } else if (bodyLength <= 0 || bodyLength > 512) {
                    status = "400 Bad Request";
                } else {
                    char[] payload = new char[bodyLength]; // This fixture only accepts fixed ASCII JSON.
                    int count = 0;
                    while (count < payload.length) {
                        int read = buffered.read(payload, count, payload.length - count);
                        if (read < 0) break;
                        count += read;
                    }
                    var row = new org.json.JSONObject(new String(payload, 0, count));
                    Object value = row.opt("PositionTicks");
                    long ticks = value instanceof Integer || value instanceof Long ? ((Number) value).longValue() : -1L;
                    boolean valid = count == bodyLength && row.length() == 4 && "movie".equals(row.opt("ItemId"))
                            && "second".equals(row.opt("MediaSourceId")) && "visit".equals(row.opt("PlaySessionId"))
                            && ticks > 0L && ticks <= 5_000_000L;
                    if (valid && !stopAccepted.get()) {
                        viewerTicks.set(ticks);
                        stopAccepted.set(true);
                        if (dropStopAck) return; // Commit happened; close socket without sending headers.
                        status = "204 No Content";
                    } else {
                        status = "409 Conflict";
                    }
                }
                headers(out, status, 0, "", "application/json");
                return;
            }
            if (request.startsWith("GET /Users/guest/Items/movie HTTP/")) {
                if (networkCatalog || !guest || authenticated || reopened) {
                    headers(out, "401 Unauthorized", 0, "", "application/json");
                    return;
                }
                byte[] body = ("{\"Id\":\"movie\",\"UserData\":{\"PlaybackPositionTicks\":" + guestTicks + "}}")
                        .getBytes(StandardCharsets.UTF_8);
                headers(out, "200 OK", body.length, "", "application/json");
                out.write(body);
                out.flush();
                return;
            }
            if (request.startsWith("GET /Users/viewer/Items/movie HTTP/") ||
                    request.startsWith("GET /Users/viewer/Items/movie?case=")) {
                if (!viewerAuthorized) {
                    headers(out, "401 Unauthorized", 0, "", "application/json");
                    return;
                }
                String route = request.split(" ", 3)[1];
                if (failResumeRead && route.equals("/Users/viewer/Items/movie")) {
                    failedResumeReads.incrementAndGet();
                    headers(out, "503 Service Unavailable", 0, "", "application/json");
                    return;
                }
                String progress = switch (route) {
                    case "/Users/viewer/Items/movie?case=zero" -> """
                            {"Id":"movie","UserData":{"PlaybackPositionTicks":0}}
                            """;
                    case "/Users/viewer/Items/movie?case=missing" -> """
                            {"Id":"movie","UserData":{}}
                            """;
                    case "/Users/viewer/Items/movie?case=wrong-item" -> """
                            {"Id":"different","UserData":{"PlaybackPositionTicks":2500000}}
                            """;
                    case "/Users/viewer/Items/movie?case=out-of-clip" -> """
                            {"Id":"movie","UserData":{"PlaybackPositionTicks":600000000}}
                            """;
                    case "/Users/viewer/Items/movie" ->
                            "{\"Id\":\"movie\",\"UserData\":{\"PlaybackPositionTicks\":" + viewerTicks.get() + "}}";
                    default -> null;
                };
                if (progress == null) {
                    headers(out, "404 Not Found", 0, "", "application/json");
                    return;
                }
                byte[] body = progress.getBytes(StandardCharsets.UTF_8);
                headers(out, "200 OK", body.length, "", "application/json");
                out.write(body);
                out.flush();
                return;
            }
            if (standaloneInfo || previewInfo) {
                if (!viewerAuthorized || !(networkCatalog ? viewerInfo : standaloneInfo)) {
                    headers(out, "401 Unauthorized", 0, "", "application/json");
                    return;
                }
                String session = stopAccepted.get() ? "visit-next" : "visit";
                byte[] body = ("{\"MediaSources\":[{\"Id\":\"first\"},{\"Id\":\"second\",\"RunTimeTicks\":5000000}],"
                        + "\"PlaySessionId\":\"" + session + "\"}").getBytes(StandardCharsets.UTF_8);
                headers(out, "200 OK", body.length, "", "application/json");
                out.write(body);
                out.flush();
                return;
            }
            if (!oldVideo && !nextVideo) {
                headers(out, "404 Not Found", 0, "", "text/plain");
                return;
            }
            if (nextVideo != stopAccepted.get()) {
                headers(out, "410 Gone", 0, "", "text/plain");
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
