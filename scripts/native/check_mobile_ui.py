"""Exercise the phone UI on the disposable Google APIs upgrade emulator."""
import re
import subprocess
import time
from pathlib import Path
from xml.etree import ElementTree

APP = "com.viora.viora"


def shell(*args):
    return subprocess.check_output(["adb", "shell", *args], timeout=30, text=True)


def find(label, *, click=False, rotation=None):
    print(f"Checking {label!r} (rotation={rotation}, tap={click})", flush=True)
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        time.sleep(0.7)
        path = "/data/local/tmp/viora-mobile-ui.xml"
        shell("rm", "-f", path)
        shell("uiautomator", "dump", path)
        result = shell("cat", path, "2>/dev/null", "||", "true")
        if "</hierarchy>" not in result:
            continue
        tree = ElementTree.fromstring(result)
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
        find("暂无下载。在影片详情页选择版本后即可下载。")
        capture("downloads")
        find("设置", click=True)
        find("界面模式")
        capture("settings")
        find("资源库", click=True)
        find("CI")  # The synthetic server imported from the previous application.
        capture("library")
        find("添加服务器", click=True)
        find("服务器类型")
        capture("form")
        find("android.widget.EditText", click=True)
        shell("input", "text", "VioraRotation")
        find("VioraRotation")
        shell("wm", "user-rotation", "lock", "1")
        find("VioraRotation", rotation=1)
        capture("form-landscape")
        print("Native mobile UI passed: home, downloads, settings, imported server, touch input and rotation.")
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
