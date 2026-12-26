package com.viora.nativeplayer.tv;

import android.accessibilityservice.AccessibilityServiceInfo;
import android.app.Activity;
import android.app.Instrumentation;
import android.content.Intent;
import android.content.IntentFilter;
import android.graphics.Rect;
import android.net.Uri;
import android.os.SystemClock;
import android.view.KeyEvent;
import android.view.View;
import android.view.WindowInsets;
import android.view.accessibility.AccessibilityNodeInfo;
import android.view.accessibility.AccessibilityWindowInfo;
import android.view.inspector.WindowInspector;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.io.File;
import java.nio.file.Files;
import java.util.Arrays;
import java.util.Comparator;
import java.util.List;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import java.util.function.BooleanSupplier;

/** Real D-pad, editor, dialogs and draft store; only the unrelated local document picker is mocked. */
final class ProviderDraftUiSmoke {
    private static final String TWIN = "FixtureDraftTwin";
    private static final String RENAMED = "FixtureDraftRenamed";
    private static final int UP = KeyEvent.KEYCODE_DPAD_UP;
    private static final int DOWN = KeyEvent.KEYCODE_DPAD_DOWN;
    private static final int OK = KeyEvent.KEYCODE_DPAD_CENTER;

    private final Instrumentation ins;

    private ProviderDraftUiSmoke(Instrumentation ins) {
        this.ins = ins;
    }

    static void run(Instrumentation ins) throws Exception {
        new ProviderDraftUiSmoke(ins).verify();
    }

    private void verify() throws Exception {
        var app = ins.getTargetContext();
        var profile = app.getFilesDir();
        var file = new File(profile, "native_provider_drafts_v1");
        check(!file.exists(), "provider draft UI needs an unused synthetic app profile");
        var reader = new ProviderDraftStore(profile, RustCore.INSTANCE::providerDraft, (a, b) -> {
            throw new AssertionError("instrumentation does not write drafts");
        });
        RustCore.INSTANCE.checkAbi();

        var automation = ins.getUiAutomation();
        var info = automation.getServiceInfo();
        int originalFlags = info.flags;
        info.flags |= AccessibilityServiceInfo.FLAG_REPORT_VIEW_IDS
                | AccessibilityServiceInfo.FLAG_RETRIEVE_INTERACTIVE_WINDOWS;
        automation.setServiceInfo(info);
        Activity host = null;
        try {
            host = ins.startActivitySync(new Intent(app, MainActivity.class)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK));
            final var activity = host;
            awaitFocus(activity, R.id.open);
            key(UP);
            key(KeyEvent.KEYCODE_DPAD_RIGHT);
            awaitMain(() -> activity.<TextView>findViewById(R.id.home_title).getText()
                    .toString().equals(app.getString(R.string.nav_library)), "did not navigate to Library");
            key(DOWN);
            awaitFocus(activity, R.id.local_library_add);

            // Prime one pre-existing local Library row without real media, a provider or permission.
            var filter = new IntentFilter(Intent.ACTION_OPEN_DOCUMENT);
            filter.addDataType("video/*");
            filter.addCategory(Intent.CATEGORY_OPENABLE);
            var fakeDocument = new Intent().setData(Uri.parse("content://viora-missing-test-provider/document/draft-smoke"));
            var picker = ins.addMonitor(filter, new Instrumentation.ActivityResult(Activity.RESULT_OK, fakeDocument), true);
            try {
                key(OK);
                awaitMain(() -> library(activity).getChildCount() == 3, "synthetic local row was not added");
                check(picker.getHits() == 1, "mocked local picker was not called once");
            } finally {
                ins.removeMonitor(picker);
            }
            var local = new AtomicReference<View[]>();
            ins.runOnMainSync(() -> local.set(new View[] { library(activity).getChildAt(0),
                    library(activity).getChildAt(1), library(activity).getChildAt(2) }));
            String twin = app.getString(R.string.provider_draft_row, "Emby", TWIN);
            String renamed = app.getString(R.string.provider_draft_row, "Emby", RENAMED);
            check(twin.endsWith("未连接") && renamed.endsWith("未连接"), "draft status is not explicitly disconnected");
            String add = app.getString(R.string.provider_draft_add);
            String title = app.getString(R.string.provider_drafts_title);
            String removeTitle = app.getString(R.string.provider_draft_remove_title);
            String remove = app.getString(R.string.provider_draft_remove);
            String rename = app.getString(R.string.provider_draft_rename);
            String earlier = app.getString(R.string.provider_draft_move_earlier);
            String later = app.getString(R.string.provider_draft_move_later);
            String cancel = app.getString(android.R.string.cancel);

            key(DOWN);
            awaitFocus(activity, R.id.local_library_sample);
            key(DOWN);
            awaitMain(local.get()[2]::hasFocus, "could not focus pre-existing video row");
            key(DOWN);
            awaitFocus(activity, R.id.provider_drafts_entry);
            key(OK);
            await(() -> shown(title) && selected(add, 0), "empty draft list did not select add");
            create(TWIN);
            await(() -> shown(title) && count(twin) == 1 && selected(twin, 0), "first created draft not focused");
            var one = drafts(reader);
            check(one.size() == 1 && one.get(0).getLabel().equals(TWIN), "first draft did not persist");
            var firstKey = one.get(0).getKey();

            key(UP);
            await(() -> selected(add, 0), "could not focus add again");
            create(TWIN);
            await(() -> shown(title) && count(twin) == 2 && selected(twin, 1),
                    "identically displayed second draft not focused");
            var both = drafts(reader);
            check(both.size() == 2 && both.stream().allMatch(row ->
                    row.getProvider() == DraftProvider.EMBY && row.getLabel().equals(TWIN))
                    && both.get(0).getKey().equals(firstKey), "duplicate display names were not independent");
            var secondKey = both.get(1).getKey();
            check(!firstKey.equals(secondKey), "identical names share identity");
            byte[] beforeCancel = draftBytes(file);
            var beforeMoveCancel = reader.read();

            key(OK);
            await(() -> shown(earlier) && !shown(later), "last draft offered an out-of-bounds move");
            selectTop(rename);
            key(DOWN);
            await(() -> selected(earlier, 0), "earlier move was not reachable by native D-pad");
            key(KeyEvent.KEYCODE_BACK);
            await(() -> shown(title) && selected(twin, 1), "move cancellation did not restore the original row");
            check(Arrays.equals(beforeCancel, draftBytes(file))
                    && beforeMoveCancel.equals(reader.read()) && drafts(reader).equals(both),
                    "canceling the move menu replaced the draft revision or bytes");

            key(OK);
            selectTop(rename);
            key(DOWN);
            await(() -> selected(earlier, 0), "earlier move lost focus");
            key(OK);
            await(() -> shown(title) && selected(twin, 0), "earlier move did not refocus the moved UUID");
            check(drafts(reader).equals(List.of(both.get(1), both.get(0))), "earlier move swapped the wrong UUIDs");

            key(KeyEvent.KEYCODE_BACK);
            awaitFocus(activity, R.id.provider_drafts_entry);
            key(OK);
            await(() -> shown(title) && selected(add, 0) && count(twin) == 2, "reopen lost reordered drafts");
            key(DOWN);
            await(() -> selected(twin, 0), "could not focus the first reordered draft");
            check(drafts(reader).equals(List.of(both.get(1), both.get(0))), "reopen discarded the persisted order");
            key(OK);
            await(() -> shown(later) && !shown(earlier), "first draft offered an out-of-bounds move");
            selectTop(rename);
            key(DOWN);
            await(() -> selected(later, 0), "later move was not reachable by native D-pad");
            key(OK);
            await(() -> shown(title) && selected(twin, 1), "later move did not refocus the moved UUID");
            check(drafts(reader).equals(both), "later move swapped the wrong UUIDs");

            key(OK); // Second identical row, never decided by title or a store lookup.
            await(() -> shown(rename) && shown(remove), "second draft actions did not open");
            selectTop(rename);
            key(DOWN);
            await(() -> selected(earlier, 0), "could not navigate past the earlier action");
            key(DOWN);
            await(() -> selected(remove, 0), "delete action not focusable");
            key(OK);
            await(() -> dialogButton(removeTitle, "button2", cancel), "delete dialog did not focus Cancel by default");
            key(OK);
            await(() -> shown(title) && count(twin) == 2 && selected(twin, 1),
                    "Cancel did not restore the second identical row");
            check(Arrays.equals(beforeCancel, draftBytes(file))
                    && drafts(reader).equals(both), "cancel modified the draft file");

            key(OK);
            selectTop(rename);
            key(OK);
            edit(TWIN, RENAMED);
            await(() -> shown(title) && count(twin) == 1 && selected(renamed, 0),
                    "rename did not leave the unselected twin alone");
            var updated = drafts(reader);
            check(updated.size() == 2 && updated.get(0).equals(both.get(0))
                    && updated.get(1).getKey().equals(secondKey)
                    && updated.get(1).getLabel().equals(RENAMED), "rename targeted the wrong UUID");

            key(KeyEvent.KEYCODE_BACK);
            awaitFocus(activity, R.id.provider_drafts_entry);
            key(OK);
            await(() -> shown(title) && count(renamed) == 1 && count(twin) == 1 && selected(add, 0),
                    "reopen did not show the durable disconnected rows");
            key(DOWN);
            await(() -> selected(twin, 0), "first UUID lost its row after reopen");
            key(DOWN);
            await(() -> selected(renamed, 0), "renamed UUID not selected by D-pad");
            key(OK);
            selectTop(rename);
            key(OK);
            edit(RENAMED, TWIN);
            await(() -> shown(title) && count(twin) == 2 && selected(twin, 1),
                    "recreating duplicate labels lost exact row focus");
            check(drafts(reader).equals(both), "recreating duplicate labels changed identity");
            key(OK);
            selectTop(rename);
            key(DOWN);
            await(() -> selected(earlier, 0), "could not navigate past the earlier action");
            key(DOWN);
            await(() -> selected(remove, 0), "could not focus delete for second duplicate");
            key(OK);
            await(() -> dialogButton(removeTitle, "button2", cancel), "confirmation did not default to Cancel");
            key(KeyEvent.KEYCODE_DPAD_RIGHT);
            await(() -> dialogButton(removeTitle, "button1", remove), "did not explicitly focus destructive action");
            key(OK);
            await(() -> shown(title) && count(renamed) == 0 && selected(twin, 0),
                    "confirmed delete did not preserve and focus the remaining twin");
            check(drafts(reader).equals(List.of(both.get(0))), "delete targeted the wrong UUID");
            key(KeyEvent.KEYCODE_BACK);
            awaitFocus(activity, R.id.provider_drafts_entry);
            awaitMain(() -> library(activity).getChildCount() == 3
                    && library(activity).getChildAt(0) == local.get()[0]
                    && library(activity).getChildAt(1) == local.get()[1]
                    && library(activity).getChildAt(2) == local.get()[2],
                    "draft management replaced or removed a local video row");
            key(UP);
            awaitMain(local.get()[2]::hasFocus, "Back restored entry but broke local-row focus");
        } finally {
            var closing = host;
            if (closing != null) ins.runOnMainSync(closing::finish);
            info.flags = originalFlags;
            automation.setServiceInfo(info);
            // Leave test output only in the synthetic app profile; hosted harness disposes of it.
        }
    }

    private void create(String name) throws Exception {
        key(OK);
        await(() -> shown(ins.getTargetContext().getString(R.string.provider_draft_choose_type)),
                "provider chooser did not open");
        selectTop("Emby");
        key(OK);
        edit("", name);
    }

    private void edit(String old, String name) throws Exception {
        var store = new File(ins.getTargetContext().getFilesDir(), "native_provider_drafts_v1");
        byte[] saved = store.exists() ? draftBytes(store) : null;
        await(() -> editable(old), "provider label editor did not receive input focus");
        if (!old.isEmpty()) {
            key(KeyEvent.KEYCODE_MOVE_END);
            for (int i = 0; i < old.length(); ++i) key(KeyEvent.KEYCODE_DEL);
            try {
                await(() -> editable(""), "old synthetic label was not cleared");
            } catch (IllegalStateException failure) {
                if (!"old synthetic label was not cleared".equals(failure.getMessage())) throw failure;
                // Sample only after the unchanged five-second gate. A later AX snapshot is not the deadline.
                String trial = TWIN.equals(old) && RENAMED.equals(name) ? "1" :
                        RENAMED.equals(old) && TWIN.equals(name) ? "2" : "unknown";
                String state;
                try { state = clearFailureState(store,saved); } catch (RuntimeException ignored) { state = "unavailable"; }
                throw new IllegalStateException(failure.getMessage() + " [rename=" + trial
                        + ", expectedLength=" + old.length() + ", postFailure="
                        + state + "]", failure);
            }
        }
        ins.sendStringSync(name);
        await(() -> editable(name), "synthetic keyboard input did not reach the editor");
        // An on-screen keyboard owns its own remote arrows. Hardware text entry may
        // leave it open; use the normal TV Back action only when it is actually visible.
        EditText field = findTypedEditor(name);
        boolean keyboardWasVisible = imeVisible();
        if (keyboardWasVisible) key(KeyEvent.KEYCODE_BACK);
        // Accessibility can still report the editor as focused during the IME handoff.
        // Wait for the same native dialog window and label to own input before one DOWN.
        await(() -> ownsEditorInput(field, name),
                "native draft editor did not regain keyboard input after the IME");
        var app = ins.getTargetContext();
        String title = app.getString(R.string.provider_draft_editor_title, "Emby");
        String save = app.getString(R.string.provider_draft_save);
        String cancel = app.getString(android.R.string.cancel);
        var before = editorInputState(field);
        var unhandled = new AtomicReference<>("none");
        View.OnUnhandledKeyEventListener observation = (view, event) -> {
            if (event.getKeyCode() == DOWN) {
                unhandled.set("action=" + event.getAction() + ",canceled=" + event.isCanceled());
            }
            return false;
        };
        View decor = field.getRootView();
        ins.runOnMainSync(() -> decor.addOnUnhandledKeyEventListener(observation));
        try {
            key(DOWN);
            await(() -> dialogButton(title, "button2", cancel), "could not leave label editor by D-pad");
        } catch (IllegalStateException failure) {
            throw new IllegalStateException(failure.getMessage() + " [keyboardBefore=" + keyboardWasVisible
                    + ", keyboardNow=" + imeVisible() + ", nativeBefore=" + before + ", nativeAfter="
                    + editorInputState(field) + ", unhandledDownKey=" + unhandled.get() + "]", failure);
        } finally {
            ins.runOnMainSync(() -> decor.removeOnUnhandledKeyEventListener(observation));
        }
        assertEditorNotSaved(store, saved);
        key(KeyEvent.KEYCODE_DPAD_RIGHT);
        await(() -> dialogButton(title, "button1", save), "could not explicitly focus Save");
        assertEditorNotSaved(store, saved);
        key(OK);
    }

    // All sampling is post-timeout, bounded in the caller even if an accessibility IPC stalls.
    private String clearFailureState(File store, byte[] saved) {
        long deadline = SystemClock.elapsedRealtime() + 750;
        var facts = new java.util.concurrent.atomic.AtomicReferenceArray<String>(
                new String[]{"unavailable","unavailable","unavailable","unavailable"});
        var sampled = new java.util.concurrent.CountDownLatch(1);
        var job = new java.util.concurrent.FutureTask<Void>(() -> {
            try {
                String save = ins.getTargetContext().getString(R.string.provider_draft_save);
                new android.os.Handler(android.os.Looper.getMainLooper()).post(() -> {
                    try {
                        var fields = new java.util.ArrayList<EditText>();
                        int dialogs = 0;
                        for (var decor : WindowInspector.getGlobalWindowViews()) {
                            var button = decor.findViewById(android.R.id.button1);
                            var form = decor.findViewById(android.R.id.custom);
                            if (button instanceof TextView positive && positive.isShown()
                                    && save.contentEquals(positive.getText()) && form != null) {
                                dialogs++; collectVisibleEditors(form, fields);
                            }
                        }
                        if (dialogs != 1 || fields.size() != 1) {
                            facts.set(0,"matchingDialogs=" + dialogs + ",fields=" + fields.size()); return;
                        }
                        var e = fields.get(0);
                        var i = e.getRootWindowInsets();
                        facts.set(0,"len=" + e.length() + ",sel=" + e.getSelectionStart() + ":" + e.getSelectionEnd()
                                + ",attached=" + e.isAttachedToWindow() + ",windowFocus=" + e.hasWindowFocus()
                                + ",fieldFocus=" + (e.hasFocus() && e.getRootView().findFocus() == e)
                                + ",imeInsets=" + (i == null ? "unknown" : i.isVisible(WindowInsets.Type.ime())));
                    } catch (RuntimeException ignored) { } finally { sampled.countDown(); }
                });
            } catch (RuntimeException ignored) { sampled.countDown(); }
            try { facts.set(3,Boolean.toString(saved == null ? !store.exists()
                    : store.isFile() && Arrays.equals(saved,draftBytes(store)))); } catch (Exception ignored) { }
            if (SystemClock.elapsedRealtime() < deadline) try {
                var top = root();
                var e = top == null ? null : top.findFocus(AccessibilityNodeInfo.FOCUS_INPUT);
                int n = e == null || e.getText() == null ? -1 : e.getText().length();
                boolean hint = e != null && e.isShowingHintText();
                facts.set(1,"root=" + (top != null) + ",input=" + (e != null) + ",editable=" + (e != null && e.isEditable())
                        + ",hint=" + hint + ",len=" + n + ",emptyNow=" + (e != null && e.isEditable() && (hint || n <= 0)));
            } catch (RuntimeException ignored) { }
            if (SystemClock.elapsedRealtime() < deadline) try {
                boolean listed = false, focused = false;
                for (var w : ins.getUiAutomation().getWindows()) if (w.getType() == AccessibilityWindowInfo.TYPE_INPUT_METHOD) {
                    listed = true; focused |= w.isFocused();
                }
                facts.set(2,"listed=" + listed + ",focused=" + focused);
            } catch (RuntimeException ignored) { }
            sampled.await(Math.max(0,deadline-SystemClock.elapsedRealtime()),java.util.concurrent.TimeUnit.MILLISECONDS);
            return null;
        });
        var worker = new Thread(job,"draft-clear-failure-observer");
        worker.setDaemon(true);
        try {
            worker.start();
            job.get(Math.max(0,deadline-SystemClock.elapsedRealtime()),java.util.concurrent.TimeUnit.MILLISECONDS);
        } catch (InterruptedException interrupted) { Thread.currentThread().interrupt(); }
        catch (java.util.concurrent.ExecutionException | java.util.concurrent.TimeoutException ignored) { }
        finally { job.cancel(true); }
        return "nativeModal{" + facts.get(0) + "},topAppAx{" + facts.get(1)
                + "},imeWindow{" + facts.get(2) + "},storeUnchanged=" + facts.get(3);
    }

    private static void collectVisibleEditors(View v, List<EditText> out) {
        if (!v.isShown()) return;
        if (v instanceof EditText field) out.add(field);
        else if (v instanceof android.view.ViewGroup group)
            for (int i=0; i<group.getChildCount(); i++) collectVisibleEditors(group.getChildAt(i),out);
    }

    private static void assertEditorNotSaved(File store, byte[] before) throws Exception {
        check(before == null ? !store.exists() : store.isFile() && Arrays.equals(before, draftBytes(store)),
                "draft editor navigation wrote data before explicit Save");
    }

    private void selectTop(String label) throws Exception {
        for (int i = 0; i < 5 && !selected(label, 0); ++i) {
            key(UP);
            ins.waitForIdleSync();
        }
        await(() -> selected(label, 0), "expected dialog list row did not receive D-pad selection");
    }

    private AccessibilityNodeInfo root() {
        // The keyboard window must not stand in for the actual provider dialog.
        return ins.getUiAutomation().getWindows().stream()
                .filter(window -> window.getType() == AccessibilityWindowInfo.TYPE_APPLICATION)
                .sorted(Comparator.comparingInt(AccessibilityWindowInfo::getLayer).reversed())
                .map(AccessibilityWindowInfo::getRoot).filter(node -> node != null && node.getPackageName() != null
                        && ins.getTargetContext().getPackageName().contentEquals(node.getPackageName()))
                .findFirst().orElse(null);
    }

    private List<AccessibilityNodeInfo> exact(String label) {
        var root = root();
        return root == null ? List.of() : root.findAccessibilityNodeInfosByText(label).stream()
                .filter(node -> node.isVisibleToUser() && node.getText() != null
                        && label.contentEquals(node.getText())).toList();
    }

    private boolean shown(String label) { return count(label) > 0; }
    private int count(String label) { return exact(label).size(); }

    private boolean selected(String label, int duplicatePosition) {
        var ordered = exact(label).stream().sorted(Comparator.comparingInt(node -> {
            var bounds = new Rect();
            node.getBoundsInScreen(bounds);
            return bounds.top;
        })).toList();
        if (ordered.size() <= duplicatePosition) return false;
        var row = ordered.get(duplicatePosition);
        return row.isFocused() || row.isSelected();
    }

    private EditText findTypedEditor(String typed) throws Exception {
        var result = new AtomicReference<EditText>();
        awaitMain(() -> {
            for (var decor : WindowInspector.getGlobalWindowViews()) {
                if (decor.findFocus() instanceof EditText field && field.isShown()
                        && field.hasFocus() && typed.contentEquals(field.getText())) {
                    result.set(field);
                    return true;
                }
            }
            return false;
        }, "no native draft editor owns the typed label");
        return result.get();
    }

    private boolean ownsEditorInput(EditText field, String typed) {
        if (imeVisible()) return false;
        var ready = new AtomicBoolean();
        ins.runOnMainSync(() -> {
            var decor = field.getRootView();
            var insets = decor.getRootWindowInsets();
            ready.set(field.isAttachedToWindow() && field.isShown() && field.hasWindowFocus()
                    && field.hasFocus() && decor.findFocus() == field
                    && insets != null && !insets.isVisible(WindowInsets.Type.ime())
                    && typed.contentEquals(field.getText()));
        });
        return ready.get();
    }

    private String editorInputState(EditText field) {
        var result = new AtomicReference<String>();
        ins.runOnMainSync(() -> {
            var decor = field.getRootView();
            var insets = decor.getRootWindowInsets();
            result.set("attached=" + field.isAttachedToWindow() + ",window=" + field.hasWindowFocus()
                    + ",editorFocus=" + (decor.findFocus() == field) + ",touch=" + field.isInTouchMode()
                    + ",ime=" + (insets == null ? "unknown" : insets.isVisible(WindowInsets.Type.ime())));
        });
        return result.get();
    }

    private boolean imeVisible() {
        var visible = new AtomicBoolean();
        ins.runOnMainSync(() -> {
            for (var decor : WindowInspector.getGlobalWindowViews()) {
                if (!(decor.findFocus() instanceof EditText)) continue;
                var insets = decor.getRootWindowInsets();
                if (insets != null && insets.isVisible(WindowInsets.Type.ime())) {
                    visible.set(true);
                    return;
                }
            }
        });
        // Some TV IMEs are reported as a separate window without resizing the dialog.
        return visible.get() || ins.getUiAutomation().getWindows().stream()
                .anyMatch(window -> window.getType() == AccessibilityWindowInfo.TYPE_INPUT_METHOD);
    }

    private boolean dialogButton(String title, String id, String label) {
        var app = ins.getTargetContext();
        for (var window : ins.getUiAutomation().getWindows()) {
            if (window.getType() != AccessibilityWindowInfo.TYPE_APPLICATION || !window.isFocused()) continue;
            var modal = window.getRoot();
            if (modal == null || !app.getPackageName().equals(modal.getPackageName())) continue;
            boolean correctDialog = modal.findAccessibilityNodeInfosByText(title).stream()
                    .anyMatch(node -> node.isVisibleToUser() && node.getText() != null
                            && title.contentEquals(node.getText()));
            if (!correctDialog) return false;
            var input = modal.findFocus(AccessibilityNodeInfo.FOCUS_INPUT);
            return input != null && input.isFocused() && input.isEnabled() && input.isVisibleToUser()
                    && input.isClickable() && input.getText() != null
                    && label.equalsIgnoreCase(input.getText().toString())
                    && (input.getViewIdResourceName() == null || ("android:id/" + id).equals(input.getViewIdResourceName()));
        }
        return false;
    }

    private boolean editable(String text) {
        var root = root();
        if (root == null) return false;
        var input = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT);
        return input != null && input.isEditable() && (text.isEmpty() ? input.isShowingHintText()
                || input.getText() == null || input.getText().length() == 0 : input.getText() != null && text.contentEquals(input.getText()));
    }

    private void key(int value) { ins.sendKeyDownUpSync(value); }

    private void awaitFocus(Activity host, int id) throws Exception {
        awaitMain(() -> host.getCurrentFocus() == host.<View>findViewById(id)
                && host.getCurrentFocus() != null && host.hasWindowFocus(), "Library focus did not reach id " + id);
    }

    private void awaitMain(BooleanSupplier predicate, String message) throws Exception {
        var met = new AtomicBoolean();
        await(() -> {
            ins.runOnMainSync(() -> met.set(predicate.getAsBoolean()));
            return met.get();
        }, message);
    }

    private static void await(BooleanSupplier predicate, String message) throws Exception {
        long end = SystemClock.elapsedRealtime() + 5_000;
        do {
            if (predicate.getAsBoolean()) return;
            SystemClock.sleep(40);
        } while (SystemClock.elapsedRealtime() < end);
        throw new IllegalStateException(message);
    }

    private static LinearLayout library(Activity host) {
        return host.findViewById(R.id.local_library_items);
    }

    private static byte[] draftBytes(File file) throws Exception {
        try (var in = Files.newInputStream(file.toPath())) {
            var data = in.readNBytes(513);
            check(data.length > 0 && data.length <= 512, "unexpected synthetic draft file size");
            return data;
        }
    }

    private static List<ProviderDraft> drafts(ProviderDraftStore reader) {
        if (!(reader.read() instanceof ProviderDraftStore.Read.Snapshot snapshot) || !snapshot.getPresent()) {
            throw new IllegalStateException("synthetic draft store did not materialize");
        }
        return snapshot.getRows();
    }

    private static void check(boolean ok, String message) {
        if (!ok) throw new IllegalStateException(message);
    }
}
