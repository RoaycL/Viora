package com.viora.nativeplayer.tv;

import android.accessibilityservice.AccessibilityServiceInfo;
import android.app.Activity;
import android.app.Instrumentation;
import android.app.UiAutomation;
import android.content.Intent;
import android.content.IntentFilter;
import android.os.SystemClock;
import android.os.ParcelFileDescriptor;
import android.view.KeyEvent;
import android.view.View;
import android.view.accessibility.AccessibilityNodeInfo;
import android.view.accessibility.AccessibilityWindowInfo;
import android.widget.LinearLayout;
import android.widget.TextView;
import java.io.File;
import java.nio.file.Files;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import java.util.function.BooleanSupplier;

/** Mocked system picker only; real native Settings, SAF descriptor, AlertDialog and atomic store. */
final class SeekImportUiSmoke {
    static void run(Instrumentation ins) throws Exception {
        File directory = ins.getTargetContext().getFilesDir();
        File seek = new File(directory, "native_seek_step_v1");
        File subtitles = new File(directory, "native_subtitle_v1");
        File buffer = new File(directory, "native_buffer_mib_v1");
        check(!seek.exists() && !subtitles.exists() && !buffer.exists(),
                "seek import fixture needs an unused synthetic TV app profile");
        var captured = new Intent().setData(SeekPlanTestProvider.DOCUMENT)
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        var filter = new IntentFilter(Intent.ACTION_OPEN_DOCUMENT);
        filter.addDataType("application/json");
        filter.addCategory(Intent.CATEGORY_OPENABLE);
        var monitor = ins.addMonitor(filter, new Instrumentation.ActivityResult(Activity.RESULT_OK, captured), true);

        var automation = ins.getUiAutomation();
        var info = automation.getServiceInfo();
        int oldFlags = info.flags;
        info.flags |= AccessibilityServiceInfo.FLAG_REPORT_VIEW_IDS
                | AccessibilityServiceInfo.FLAG_RETRIEVE_INTERACTIVE_WINDOWS;
        automation.setServiceInfo(info);
        Activity screen = null;
        try {
            fixtureGrant(automation, true);
            var app = ins.getTargetContext();
            screen = ins.startActivitySync(new Intent(app, MainActivity.class)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK));
            final Activity host = screen;
            awaitMain(ins, () -> host.findViewById(R.id.open).hasFocus(), "TV home did not focus open button");
            key(ins, KeyEvent.KEYCODE_DPAD_UP);
            for (int i = 0; i < 5; i++) key(ins, KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitMain(ins, () -> host.<TextView>findViewById(R.id.home_title).getText()
                    .toString().equals(app.getString(R.string.nav_settings)), "D-pad did not enter settings");
            key(ins, KeyEvent.KEYCODE_DPAD_DOWN);
            awaitMain(ins, () -> row(host, R.id.buffer_options) != null && row(host, R.id.buffer_options).getChildAt(1).hasFocus(), "buffer focus");
            key(ins, KeyEvent.KEYCODE_DPAD_DOWN);
            awaitMain(ins, () -> row(host,R.id.subtitle_options).getChildAt(0).hasFocus(), "subtitle focus");
            key(ins, KeyEvent.KEYCODE_DPAD_DOWN);
            awaitMain(ins, () -> row(host,R.id.seek_options).getChildAt(1).hasFocus(), "seek focus");
            key(ins, KeyEvent.KEYCODE_DPAD_DOWN);
            var entry = new AtomicReference<View>();
            awaitMain(ins, () -> {
                var focused = host.getCurrentFocus();
                if (!(focused instanceof TextView button) || !button.getText().toString()
                        .equals(app.getString(R.string.seek_import_open))) return false;
                entry.set(focused);
                return true;
            }, "D-pad did not reach the import action");

            for (int pass = 1; pass <= 2; pass++) {
                key(ins, KeyEvent.KEYCODE_DPAD_CENTER);
                awaitAction(ins, host, monitor, DialogInput.CANCEL, "Cancel was not the modal default on pass " + pass);
                check(!seek.exists(), "preview changed settings before confirmation");
                key(ins, pass == 1 ? KeyEvent.KEYCODE_DPAD_CENTER : KeyEvent.KEYCODE_BACK);
                awaitMain(ins, () -> host.hasWindowFocus() && entry.get().hasFocus()
                                && status(host, R.string.seek_import_cancelled),
                        "cancellation did not restore import action focus");
                check(!seek.exists() && monitor.getHits() == pass, "cancel created a setting or replayed the picker");
            }
            key(ins, KeyEvent.KEYCODE_DPAD_CENTER);
            awaitAction(ins, host, monitor, DialogInput.CANCEL, "confirm path did not default to Cancel");
            key(ins, KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitAction(ins, host, monitor, DialogInput.APPLY, "D-pad did not explicitly select confirmation");
            key(ins, KeyEvent.KEYCODE_DPAD_CENTER);
            awaitMain(ins, () -> host.hasWindowFocus() && entry.get().hasFocus() && status(host, R.string.seek_import_saved)
                    && row(host, R.id.seek_options).getChildAt(2).isSelected(),
                    "confirmed setting did not select the imported chip or return focus");
            check(new String(Files.readAllBytes(seek.toPath()), StandardCharsets.US_ASCII).equals("15\n") && !subtitles.exists() && !buffer.exists()
                    && monitor.getHits() == 3, "import changed something other than seek step");

            key(ins, KeyEvent.KEYCODE_DPAD_UP);
            // Existing navigation remembers actual focus, not just selection.
            awaitMain(ins, () -> host.getCurrentFocus().getParent() == row(host, R.id.seek_options),
                    "D-pad could not leave the import action");
            for (int i = 0; i < 3; i++) key(ins, KeyEvent.KEYCODE_DPAD_LEFT);
            key(ins, KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitMain(ins, () -> row(host, R.id.seek_options).getChildAt(1).hasFocus(), "could not focus old 10 s chip");
            key(ins, KeyEvent.KEYCODE_DPAD_CENTER);
            awaitMain(ins, () -> row(host, R.id.seek_options).getChildAt(1).isSelected(),
                    "old seek chip was skipped because its pre-import state was stale");
            check(new String(Files.readAllBytes(seek.toPath()), StandardCharsets.US_ASCII).equals("10\n"), "manual seek chip did not persist");
        } finally {
            ins.removeMonitor(monitor);
            var closing = screen;
            if (closing != null) ins.runOnMainSync(closing::finish);
            try {
                fixtureGrant(automation, false);
            } finally {
                info.flags = oldFlags;
                automation.setServiceInfo(info);
                if (seek.isFile()) {
                    String value = new String(Files.readAllBytes(seek.toPath()), StandardCharsets.US_ASCII);
                    if (value.equals("15\n") || value.equals("10\n")) Files.delete(seek.toPath());
                }
            }
        }
    }

    private static void fixtureGrant(UiAutomation automation, boolean grant) throws Exception {
        String command = "content call --uri " + SeekPlanTestProvider.DOCUMENT
                + " --method " + (grant ? "grant-fixture" : "revoke-fixture");
        try (var stream = new ParcelFileDescriptor.AutoCloseInputStream(automation.executeShellCommand(command))) {
            String result = new String(stream.readNBytes(2048), StandardCharsets.UTF_8);
            check(result.contains("seek_fixture_permission=true"), "could not scope the synthetic document grant");
        }
    }

    private static void key(Instrumentation ins, int code) { ins.sendKeyDownUpSync(code); }

    private static LinearLayout row(Activity host, int id) { return host.findViewById(id); }

    private static boolean status(Activity host, int message) {
        return host.<TextView>findViewById(R.id.status).getText().toString().equals(host.getString(message));
    }

    private enum DialogInput { NO_APP_WINDOW, NO_DIALOG, NO_INPUT, OTHER, CANCEL, APPLY }

    private static DialogInput dialogInput(Instrumentation ins) {
        var app = ins.getTargetContext();
        String title = app.getString(R.string.seek_import_confirm_title);
        for (var window : ins.getUiAutomation().getWindows()) {
            if (window.getType() != AccessibilityWindowInfo.TYPE_APPLICATION || !window.isFocused()) continue;
            var root = window.getRoot();
            if (root == null || !app.getPackageName().equals(root.getPackageName())) continue;
            boolean dialog = root.findAccessibilityNodeInfosByText(title).stream()
                    .anyMatch(node -> node.isVisibleToUser() && node.getText() != null
                            && title.contentEquals(node.getText()));
            if (!dialog) return DialogInput.NO_DIALOG;
            var input = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT);
            if (input == null || !input.isFocused()) return DialogInput.NO_INPUT;
            if (!input.isEnabled() || !input.isVisibleToUser() || !input.isClickable())
                return DialogInput.OTHER;
            if (button(input, "android:id/button2", app.getString(android.R.string.cancel))) return DialogInput.CANCEL;
            if (button(input, "android:id/button1", app.getString(R.string.seek_import_apply))) return DialogInput.APPLY;
            return DialogInput.OTHER;
        }
        return DialogInput.NO_APP_WINDOW;
    }

    private static boolean button(AccessibilityNodeInfo input, String id, String label) {
        // Input focus, exact label and expected action role; some framework themes omit IDs.
        String actual = input.getViewIdResourceName();
        return (actual == null || id.equals(actual)) && input.getText() != null
                && label.equalsIgnoreCase(input.getText().toString());
    }

    private static void awaitAction(Instrumentation ins, Activity host, Instrumentation.ActivityMonitor monitor,
                                    DialogInput expected, String message) throws Exception {
        var observed = new AtomicReference<DialogInput>();
        try {
            await(() -> {
                observed.set(dialogInput(ins));
                return observed.get() == expected;
            }, message);
        } catch (IllegalStateException failure) {
            var category = new AtomicReference<>("other");
            ins.runOnMainSync(() -> {
                if (status(host, R.string.seek_import_reading)) category.set("reading");
                else if (status(host, R.string.seek_import_invalid)) category.set("invalid");
                else if (status(host, R.string.seek_import_unreadable)) category.set("unreadable");
                else if (status(host, R.string.seek_import_unchanged)) category.set("unchanged");
                else if (status(host, R.string.seek_import_read_timeout)) category.set("timeout");
                else if (status(host, R.string.seek_import_cancelled)) category.set("cancelled");
            });
            throw new IllegalStateException(message + " [input=" + observed.get() + ", settings="
                    + category.get() + ", mocked-picker-hits=" + monitor.getHits() + "]", failure);
        }
    }

    private static void awaitMain(Instrumentation ins, BooleanSupplier state, String message) throws Exception {
        var ready = new AtomicBoolean();
        await(() -> {
            ins.runOnMainSync(() -> ready.set(state.getAsBoolean()));
            return ready.get();
        }, message);
    }

    private static void await(BooleanSupplier state, String message) throws Exception {
        long deadline = SystemClock.elapsedRealtime() + 8_000L;
        do {
            if (state.getAsBoolean()) return;
            SystemClock.sleep(40);
        } while (SystemClock.elapsedRealtime() < deadline);
        throw new IllegalStateException(message);
    }

    private static void check(boolean ok, String message) {
        if (!ok) throw new IllegalStateException(message);
    }
}
