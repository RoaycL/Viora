"""One checkout supplies the version, build number and channel for both native packages."""
import argparse
import re
import subprocess
from pathlib import Path


def parse_version(full):
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+\+[1-9][0-9]*", full):
        raise ValueError("VERSION must be MAJOR.MINOR.PATCH+BUILD")
    version, build = full.split("+")
    if any(int(part) > 65534 for part in [*version.split("."), build]):
        raise ValueError("VERSION components must fit the Windows file version (0–65534)")
    return version, build


def release_version(root):
    version, build = parse_version((root / "VERSION").read_text(encoding="utf-8").strip())
    channel = (root / "release-channel").read_text(encoding="utf-8").strip()
    beta = channel != "stable"
    if beta and not re.fullmatch(r"beta[1-9][0-9]*", channel):
        raise ValueError("release-channel must be stable or betaN")
    display = version + ("-" + channel if beta else "")
    return dict(version=version, build=build, display=display, beta=str(beta).lower(),
                tag=("beta-v" if beta else "v") + display)


def already_published(root, release, tags):
    version = release["version"]
    if {release["tag"], f"v{version}", f"beta-v{version}"}.intersection(tags):
        return True

    # Beta and stable share one installed Android app. Both have to advance versionCode.
    def git(*args):
        try:
            return subprocess.check_output(["git", *args], cwd=root, text=True, stderr=subprocess.PIPE).strip()
        except subprocess.CalledProcessError as exc:
            raise ValueError(f"Cannot verify release history. Fetch all tags. {exc.stderr.strip()}") from exc

    for tag in tags:
        if not re.fullmatch(r"(beta-)?v[0-9]+\.[0-9]+\.[0-9]+(-beta[0-9]+)?", tag):
            continue
        ref = f"refs/tags/{tag}"
        if not git("ls-tree", "--name-only", ref, "--", "VERSION"):
            continue  # Pre-native releases used a different versionCode range.
        _, previous = parse_version(git("show", f"{ref}:VERSION"))
        if int(release["build"]) <= int(previous):
            raise ValueError(f"VERSION build {release['build']} must exceed {previous} from {tag}")
    return False


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--published-tags", type=Path, help="One published tag per line, full checkout required")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[2]
    release = release_version(root)
    if args.published_tags:
        tags = args.published_tags.read_text(encoding="utf-8").splitlines()
        release["exists"] = str(already_published(root, release, tags)).lower()
    for name, value in release.items():
        print(f"{name}={value}")
