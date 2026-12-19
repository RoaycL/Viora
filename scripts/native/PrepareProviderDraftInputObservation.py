"""One owned Android-TV provider editor observation, using the original probe and boot."""
import os
from pathlib import Path

if (os.environ.get("GITHUB_ACTIONS"), os.environ.get("RUNNER_ENVIRONMENT"),
    os.environ.get("RUNNER_OS"), os.environ.get("GITHUB_REPOSITORY"), os.environ.get("GITHUB_REF")) != (
    "true", "github-hosted", "Linux", "RoaycL/Viora", "refs/heads/native/review-android-provider-draft-input-observation"
):
    raise SystemExit("Only the dedicated hosted synthetic Android TV job may use this observer.")

observer = Path("native/android-tv/app/src/androidTest/java/com/viora/nativeplayer/tv/ProviderDraftUiSmoke.java")
source = observer.read_text(encoding="utf-8")
old = "            key(KeyEvent.KEYCODE_MOVE_END);\n            for (int i = 0; i < old.length(); ++i) key(KeyEvent.KEYCODE_DEL);\n            await(() -> editable(\"\"), \"old synthetic label was not cleared\");"
new = "            var watchedField = new AtomicReference<EditText>();\n            traceRenameInput(\"before-clear\", old, name, watchedField);\n            try {\n                key(KeyEvent.KEYCODE_MOVE_END);\n                for (int i = 0; i < old.length(); ++i) key(KeyEvent.KEYCODE_DEL);\n                await(() -> editable(\"\"), \"old synthetic label was not cleared\");\n            } finally {\n                traceRenameInput(\"after-original-await\", old, name, watchedField);\n            }"
anchor = "    private static void assertEditorNotSaved(File store, byte[] before) throws Exception {"
helper = "    // Hosted instrumentation only. Never repair input, set text/focus, or change the assertion.\n    private void traceRenameInput(String phase, String old, String next, AtomicReference<EditText> watched) {\n        try {\n            var nativeState = new AtomicReference<>(\"unavailable\");\n            ins.runOnMainSync(() -> {\n                if (watched.get() == null && phase.equals(\"before-clear\")) {\n                    EditText exactField = null;\n                    for (var decor : WindowInspector.getGlobalWindowViews()) {\n                        if (decor.findFocus() instanceof EditText field && field.isShown() && field.hasFocus()\n                                && old.contentEquals(field.getText())) {\n                            if (exactField != null) { nativeState.set(\"ambiguous\"); return; }\n                            exactField = field;\n                        }\n                    }\n                    watched.set(exactField);\n                }\n                var field = watched.get();\n                if (field == null) return;\n                var decor = field.getRootView();\n                var insets = decor.getRootWindowInsets();\n                nativeState.set(\"text=\" + draftTextState(field.getText(), old, next)\n                        + \",cursor=\" + field.getSelectionStart() + \":\" + field.getSelectionEnd()\n                        + \",attached=\" + field.isAttachedToWindow() + \",shown=\" + field.isShown()\n                        + \",editorFocus=\" + (decor.findFocus() == field) + \",windowFocus=\" + field.hasWindowFocus()\n                        + \",touch=\" + field.isInTouchMode()\n                        + \",imeInsets=\" + (insets == null ? \"unknown\" : insets.isVisible(WindowInsets.Type.ime())));\n            });\n            var appWindow = root();\n            var node = appWindow == null ? null : appWindow.findFocus(AccessibilityNodeInfo.FOCUS_INPUT);\n            String accessibility = node == null ? \"no-input-focus\"\n                    : \"editable=\" + node.isEditable() + \",focused=\" + node.isFocused()\n                      + \",hint=\" + node.isShowingHintText()\n                      + \",text=\" + draftTextState(node.getText(), old, next);\n            var windows = ins.getUiAutomation().getWindows();\n            boolean imeWindow = windows.stream().anyMatch(w -> w.getType() == AccessibilityWindowInfo.TYPE_INPUT_METHOD);\n            boolean imeFocused = windows.stream().anyMatch(w ->\n                    w.getType() == AccessibilityWindowInfo.TYPE_INPUT_METHOD && w.isFocused());\n            android.util.Log.i(\"VioraDraftProbe\", \"rename=\" + (old.equals(TWIN) ? \"forward\" : \"reverse\")\n                    + \" stage=\" + phase + \" native=\" + nativeState.get() + \" a11y=\" + accessibility\n                    + \" imeWindow=\" + imeWindow + \" imeFocused=\" + imeFocused);\n        } catch (RuntimeException observationFailure) {\n            android.util.Log.w(\"VioraDraftProbe\", \"input observation unavailable: \"\n                    + observationFailure.getClass().getSimpleName());\n        }\n    }\n\n    private static String draftTextState(CharSequence text, String old, String next) {\n        if (text == null) return \"null\";\n        if (text.length() == 0) return \"empty\";\n        if (old.contentEquals(text)) return \"old/\" + text.length();\n        if (next.contentEquals(text)) return \"next/\" + text.length();\n        return \"other/\" + text.length();\n    }\n\n"
if source.count(old) != 1 or source.count(anchor) != 1:
    raise SystemExit("Original rename sequence changed.")
observer.write_text(source.replace(old, new).replace(anchor, helper + anchor), encoding="utf-8")

script = Path("scripts/native/run-tv-frame-ci.sh").read_text(encoding="utf-8")
first = 'out="$RUNNER_TEMP/viora-instrumentation-$variant.txt"'
begin = "verify_provider_draft_ui() {"
end = "draft_rc=0"
if any(script.count(token) != 1 for token in (first, begin, end)):
    raise SystemExit("Existing emulator boot/draft phase moved.")
boot = script.split(first, 1)[0]
draft = script[script.index(begin):script.index(end)]
target = Path(os.environ["RUNNER_TEMP"]) / "viora-observe-draft-input.sh"
with target.open("x", encoding="utf-8") as w:
    w.write(boot + draft + """\nresult=0
verify_provider_draft_ui || result=$?
adb_tv 8 logcat -d -s 'VioraDraftProbe:I' '*:S' || true
exit "$result"
""")
