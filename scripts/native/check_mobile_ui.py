"""Exercise the phone UI on the disposable upgrade emulator."""
import re
import subprocess
import sys
import time
from pathlib import Path
from xml.etree import ElementTree

APP = "com.viora.viora"


def shell(*args):
    return subprocess.check_output(["adb", "shell", *args], timeout=30, text=True)


def system_ui_wait(tree):
    # The AOSP runner can show a system ANR over the already loaded home page.
    # Never acknowledge a dialog for Viora or click a bare "Wait" button.
    system = [n for n in tree.iter("node") if n.get("package") in ("android", "com.android.systemui")]
    labels = {n.get("text", "").replace("’", "'").strip() for n in system}
    owner = {"Quickstep isn't responding": "com.android.launcher3",
             "System UI isn't responding": "com.android.systemui"}
    dialogs = labels.intersection(owner)
    if len(dialogs) != 1:
        return None
    focus = re.search(r"mCurrentFocus=.*Application Not Responding: ([^}\s]+)", shell("dumpsys", "window"))
    if not focus or focus[1] != owner[dialogs.pop()]:
        return None
    return next((n for n in system if n.get("resource-id") == "android:id/aerr_wait"
                 and n.get("text") == "Wait" and n.get("enabled") == "true"), None)


def find(label, *, click=False, rotation=None):
    print(f"Checking {label!r} (rotation={rotation}, tap={click})", flush=True)
    deadline = time.monotonic() + 40
    # Quickstep can report a second ANR after the first rotation. Allow one
    # verified system wait per lookup, without renewing the deadline.
    waited = False
    while time.monotonic() < deadline:
        time.sleep(0.7)
        path = "/data/local/tmp/viora-mobile-ui.xml"
        shell("rm", "-f", path)
        shell("uiautomator", "dump", path)
        result = shell("cat", path, "2>/dev/null", "||", "true")
        if "</hierarchy>" not in result:
            continue
        tree = ElementTree.fromstring(result)
        if not waited and (wait := system_ui_wait(tree)) is not None:
            waited = True
            print(f"Emulator system dialog before {label!r}. Waiting once.", flush=True)
            capture(f"system-ui-wait-{tree.get('rotation', 'unknown')}")
            x1, y1, x2, y2 = map(int, re.findall(r"\d+", wait.get("bounds")))
            if x2 <= x1 or y2 <= y1:
                raise SystemExit("Invalid system wait button bounds.")
            shell("input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))
            continue
        if rotation is not None and tree.get("rotation") != str(rotation):
            continue
        for node in tree.iter("node"):
            if node.get("package") != APP:
                continue
            if label not in (node.get("text"), node.get("content-desc"), node.get("class")):
                continue
            x1, y1, x2, y2 = map(int, re.findall(r"\d+", node.get("bounds")))
            if x2 <= x1 or y2 <= y1:
                continue
            if click:
                shell("input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))
            return tree
    raise SystemExit(f"Mobile UI did not show {label!r} in rotation {rotation}.")


def capture(name):
    path = Path("mobile-shots", name + ".png")
    path.parent.mkdir(exist_ok=True)
    path.write_bytes(subprocess.check_output(["adb", "exec-out", "screencap", "-p"], timeout=20))


def main():
    if shell("getprop", "ro.kernel.qemu").strip() != "1":
        raise SystemExit("This check requires a disposable Android emulator.")
    try:
        shell("wm", "user-rotation", "lock", "0")
        home = find("我的", rotation=0)
        controls = {n.get("content-desc"): int(re.findall(r"\d+", n.get("bounds"))[0]) for n in home.iter("node")
                    if n.get("package") == APP and n.get("content-desc") in ("我的", "搜索")}
        if len(controls) != 2 or controls["我的"] >= controls["搜索"]:
            raise SystemExit(f"Expected the profile at the left of the home toolbar, got {controls}")
        capture("home")
        # The live catalogue may be disabled. When populated, its main action
        # must stay on screen without scrolling, even on the shortest display.
        if any(n.get("package") == APP and n.get("text") == "查看详情" for n in home.iter("node")):
            shell("wm", "user-rotation", "lock", "1")
            find("查看详情", rotation=1)
            capture("home-landscape")
            find("查看详情", click=True, rotation=1)
            find("返回", rotation=1)
            capture("detail-landscape")
            shell("wm", "user-rotation", "lock", "0")
            find("返回", rotation=0)
            capture("detail")
            find("返回", click=True, rotation=0)
        find("我的", click=True)
        find("收藏")
        capture("profile")
        find("下载", click=True)
        find("下载限速")
        find("播放时暂停下载")
        find("CI Offline" if "--migrated" in sys.argv else "暂无下载。在影片详情页选择版本后即可下载。")
        capture("downloads")
        find("返回", click=True)
        find("收藏")
        find("观看记录", click=True)
        history = find("刷新")
        if any(n.get("package") == APP and n.get("content-desc") == "返回" for n in history.iter("node")):
            raise SystemExit("Profile history must select the main History tab, not push a child page.")
        find("设置", click=True)
        find("界面模式")
        capture("settings")
        find("android.widget.EditText", click=True)
        shell("input", "text", "WeBdAv")
        results = find("同步配置")
        if any(n.get("text") == "播放" for n in results.iter("node")):
            raise SystemExit("Settings search left unrelated actions visible.")
        capture("settings-search")
        find("同步配置", click=True)
        find("连接设置")
        shell("wm", "user-rotation", "lock", "1")
        find("返回", click=True, rotation=1)
        find("WeBdAv", rotation=1)
        shell("wm", "user-rotation", "lock", "0")
        find("WeBdAv", rotation=0)
        find("资源库", click=True)
        find("CI")  # The synthetic server imported from the previous application.
        capture("library")
        find("添加服务器", click=True)
        find("服务器类型")
        capture("form")
        form = find("android.widget.EditText", click=True)
        address = next(n for n in form.iter("node") if n.get("package") == APP and n.get("class") == "android.widget.EditText")
        if "192.168.1.10:" not in (address.get("hint") or address.get("text") or ""):
            raise SystemExit("The first editable field should prompt for the server address.")
        shell("input", "text", "VioraRotation")
        find("VioraRotation")
        shell("wm", "user-rotation", "lock", "1")
        find("VioraRotation", rotation=1)
        capture("form-landscape")
        print("Native mobile UI passed: home, downloads, settings search and return, imported server, touch input and rotation.")
    except (Exception, SystemExit):
        try:
            capture("failure")
            print(shell("dumpsys", "window", "|", "grep", "-E", "'mCurrentFocus|mFocusedApp'", "||", "true"), flush=True)
        except (subprocess.SubprocessError, OSError) as exc:
            print(f"Mobile failure diagnostics unavailable: {exc}", flush=True)
        raise
    finally:
        # Keep the first failure visible when the emulator disconnects.
        try:
            subprocess.run(
                ["adb", "shell", "rm -f /data/local/tmp/viora-mobile-ui.xml && wm user-rotation free"],
                timeout=5, check=True,
            )
        except (subprocess.SubprocessError, OSError) as exc:
            print(f"Mobile emulator cleanup failed: {exc}", flush=True)


if __name__ == "__main__":
    main()
