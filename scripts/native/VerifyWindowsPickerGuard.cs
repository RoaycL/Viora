#:include WindowsReleaseDesktop.cs
#:property PublishAot=false

using System.Security.Cryptography;

const uint Child = 0x40000000;
Check(Allows(), "valid exact legacy Edit");
Check(!Allows(scoped:false), "unowned or non-foreground modal");
Check(!Allows(capped:true), "incomplete child enumeration");
Check(!Allows(outer:0), "missing ComboBoxEx");
Check(!Allows(combo:2), "ambiguous ComboBox");
Check(!Allows(edits:2), "ambiguous Edit");
Check(!Allows(chain:false), "sibling or unrelated Edit");
Check(!Allows(thread:false), "cross-thread Edit");
Check(!Allows(focus:false), "edit lost exact focus");
Check(!Allows(enabled:false), "hidden or disabled editor");
Check(!Allows(style:0), "top-level editor");
Check(!Allows(style:Child | 0x800), "readonly editor");
Check(!Allows(style:Child | 0x20), "password editor");
Check(!Allows(style:Child | 0x4), "multiline editor");

Check(WindowsReleaseDesktop.PickerScratchLeaf("viora-release-ui-0123456789abcdef0123456789abcdef"), "assigned scratch leaf");
Check(!WindowsReleaseDesktop.PickerScratchLeaf("viora-release-ui-0123456789abcdef0123456789abcdef\\child"), "nested scratch");
Check(!WindowsReleaseDesktop.PickerScratchLeaf("viora-release-ui-00000000000000000000000000000000"), "empty nonce");
Check(!WindowsReleaseDesktop.PickerScratchLeaf("../viora-release-ui-0123456789abcdef0123456789abcdef"), "path vs leaf");

byte[] plan = """{"dryRun":true,"windows":{"seek-step-v1":15,"subtitle-v1":2},"android-tv":{"native_seek_step_v1":15,"native_subtitle_v1":2,"native_buffer_mib_v1":256},"skipped":{"otherConfigFields":0,"otherPlaybackFields":0}}"""u8.ToArray();
const string planLeaf = "Synthetic seek step 15.json";
string digest = Convert.ToHexString(SHA256.HashData(plan));
Check(WindowsReleaseDesktop.KnownPickerFixture(planLeaf, plan.Length, digest), "fixed seek fixture");
Check(!WindowsReleaseDesktop.KnownPickerFixture("anything.json", plan.Length, digest), "different filename");
Check(!WindowsReleaseDesktop.KnownPickerFixture(planLeaf, plan.Length + 1, digest), "wrong length");
plan[^1] = (byte)' ';
Check(!WindowsReleaseDesktop.KnownPickerFixture(planLeaf, plan.Length, Convert.ToHexString(SHA256.HashData(plan))), "modified bytes");
Console.WriteLine("viora_winui_owned_picker_guard=passed");

static bool Allows(bool scoped = true, bool capped = false, int outer = 1, int combo = 1, int edits = 1,
    bool chain = true, bool thread = true, bool focus = true, bool enabled = true, uint style = 0x40000000) =>
    WindowsReleaseDesktop.AllowsLegacyNameEdit(scoped, capped, outer, combo, edits, chain, thread, focus, enabled, style);

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
