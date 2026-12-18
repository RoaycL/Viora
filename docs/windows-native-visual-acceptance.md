# Windows visual parity acceptance: Flutter v0.17.8 → WinUI

This is a **test-only** procedure, not a replacement UI or an installer. Do not mark a release ready from a single successful app launch, color probe, static screenshot or screenshot similarity percentage.

## Reference and currently available evidence

* Shipped baseline: [v0.17.8 at bff4dbf](https://github.com/RoaycL/Viora/tree/bff4dbf6e10d79bee4f220e919477af76dce3feb). `docs/screenshots/{home_rows,detail,player_none,player_sources}.jpg` illustrate composition, not goldens: their account, media, window state and sampled frame are not the synthetic fixture used by native checks. Never copy these images into product UI.
* [Flutter Windows reference run](https://github.com/RoaycL/Viora/actions/runs/50219944471) artifact `17193560015`: **one empty Home, 1020×716**. No populated Home, detail or player pair.
* Early native `17215043905`: `populated-home-first`, `populated-home-focused`, `detail-first`, `detail-scrolled` were **1004×651**. [Full-shell run](https://github.com/RoaycL/Viora/actions/runs/50290121210): detail artifact `17223679300`, Home `17223142487`, player `17223476878`; useful for interaction evidence, not a matched two-size comparison with Flutter. The earlier native player visual was 1020×693. [Hosted artwork proof](https://github.com/RoaycL/Viora/actions/runs/50331988738/job/155261772641) has real pixels from a synthetic selection, not a whole-app page comparison.
* Reuse the stable visual branch's `scripts/native/CaptureWindowsStableHome.ps1` and `WindowsReleaseDesktop.OwnedClientCaptureBounds` for owner/PID, visibility, pre/post-capture rect and no-blank checks. That script **maximizes** and reads the resulting desktop-dependent size. It must not silently resize/clip to manufacture a passing capture.

## Capture contract (on an isolated hosted Windows desktop)

1. Build the baseline from the exact tag and the named native SHA. Use the same installed font versions, zh-CN, 96 DPI, 100% text scaling, theme, Windows build and graphics backend; record their identities in the run. New empty profile for each run. No real servers, credentials, TV, user desktop, third-party image services, or visible personal applications.
2. Supply a process-local synthetic catalog/owned media and a **single frozen scenario** to both builds: eight identifiable cards including duplicate titles, deterministic colored artwork, identical metadata, explicit absent-poster case, available local movie and deterministic two-color test video. If a baseline fixture adapter is needed, isolate it to a test launcher; do not change page, typography, size, animation or layout code. Hash the real fixture bytes and scenario once. Freeze the clock/position on both sides for capture, or report those deltas for review (no whole-screen masking).
3. The following sizes mean the **client rectangle**, including the app-drawn caption if present, not outer window bounds. Restore (unmaximize) the owned HWND; set outer bounds accounting for DPI and nonclient chrome until `GetClientRect` equals 1600×900 or 960×540. Require a desktop large enough to show the entire client. Property checks: exact target, same effective DPI for both processes, foreground PID, no other window intersecting capture region, idle rendered layout and stable owned bounds before and after copying. If a runner only exposes 1024×768, the 1600 test is **blocked**, not a smaller screenshot upscaled. Never capture a user's desktop. Freeze or park pointer in the same safe position except the explicit hover test.
4. Capture the states below via actual dispatch on the active HWND, not by directly selecting models or drawing a mock. Wait for observed selected item, focus, decoded artwork/first frame, stable layout and animation settlement for each. Save PNGs at their native sizes.

| Filename stem | Matched state and additional interaction assertions |
|---|---|
| home-first | Normal entry with populated synthetic library; first hero, first portrait row and existing nav; no development-only mount. Verify absent data shows fallback, not invented content. |
| home-eighth | Move seven times with Right. Wait for focus/hero to settle; record focused ID, row offset and settled title/wallpaper. Press Enter only after capture. |
| detail-top | Same exact eighth item. Check hero bounds, artwork crop, title/metadata, primary/secondary action positions, below-fold heading, top spacing. |
| detail-scroll | Scroll same calibrated distance in client DIPs on both; ensure scroll shade changes and content moves, rail/overlay not displaced. Esc returns to original focused ID and row offset within the same document position. |
| player-controls | Start owned media in a player window, fixed video timestamp/volume/rate, controls visible and seekable. Check left-close/title, whole top-right sequence incl. clock, timecode/seek, lower controls. |
| player-panel | Open the same named panel (e.g. rate, same selected value); check gradient, panel anchor, options, current/focused states and dismissal. A different system flyout is a mismatch, not a substitute capture. |
| player-hidden | Same media/time, no chrome/pointer/tooltip, same frame colors. Repeat with fullscreen then Esc: video stays open and returns to original viewport. |

Require additional input-only logs for hover exit recovery, keyboard versus mouse, fullscreen, and Back restoring focus after detail. Only validated local synthetic data is eligible; no visual evidence of real server readiness is implied.

## Inspect the complete pairs

Save each build's files under `<capture-root>/{1600x900,960x540}/<stem>.png`. Place `capture.json` alongside the two size directories with real values: `commit` (full SHA), `dpi:96`, `locale:"zh-CN"`, `text_scale_percent:100`, `client_only:true`, `fixture_sha256`, `scenario_sha256`. Verify both hashes from the captured job inputs, not copied labels; the checker cannot attest to how a screenshot was generated.

On an analysis machine with Pillow installed (no dependency is added to the app):

```sh
python scripts/native/compare_windows_parity.py stable-frames native-frames FULL_NATIVE_SHA --diff-dir new-diff-dir
```

Exit 2: incomplete/incomparable evidence. Exit 1: actual pixel differences; open the matching original frames and 4× amplified difference map. Exit 0: all 14 pairs pixel-identical **only for this scenario**. No scaling, hiding controls, clock masks or relaxed pass threshold. The fraction over 16/channel and worst 4×3 cell localize differences; they cannot declare equivalence across font rasterizers. For each difference classify layout/crop, absent/extra control, focus/interaction, data/frame mismatch, typography, or reviewed rasterization. Require explicit sign-off on unexplained pixels and on interaction evidence. Whole-screen averages hide missing small controls.

## Concrete work blockers visible in source

* Top-right playback row in `lib/features/player/player_osd.dart:161–217` includes danmaku and desktop PiP before fullscreen/audio/subtitle/more/clock. The native `PlayerWindow.xaml` defines an open-file action with state-specific visibility and no danmaku/PiP in this row; record actual playing-state visibility, not just XAML declarations. The Flutter gradient's third stop moves from .62 to .4 while a panel is open, versus the static .62 `ChromeShade` in WinUI XAML. The provider/episode-specific bottom source/episode controls, buffered segments/trickplay and panel layout must be verified separately; simple native timeline input does not establish these visual matches.
* Native `LegacyDetailSurface` supplies a layout wrapper, not the title/actions/below-fold content; callers inject all three. Test actual reachable item-detail routing, not just the wrapper's margins. Likewise a Debug harness can mount populated Home while ordinary Home still opens Welcome; both a test-specific mount and an ordinary-start smoke must be labeled honestly.
* Never equate a Windows hosted HWND with a user's Windows device or a reviewed portable package. Keep Flutter fallback until this evidence and the other migration gates exist.
