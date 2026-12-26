"""Run real Windows and TV progress policies against one offline, ordered event trace."""
import argparse
import itertools
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
TV = HERE.parent / "android-tv/app/src/main/kotlin/com/viora/nativeplayer/tv"
WIN = HERE.parent / "windows"


def trace(tv):
    cases = json.loads((HERE / "playback-contract-v1.json").read_text(encoding="utf-8"))["cases"]
    commands, expected = [], []
    seek = cases["seekAndReport"]
    if not seek["input"] or len(seek["input"]) != len(seek["expected"]):
        raise ValueError("missing or unequal seek vectors")
    for row, result in zip(seek["input"], seek["expected"]):
        duration = row["durationMs"] if row["durationMs"] is not None else -1
        commands.append(f'target {row["baseMs"]} {row["deltaMs"]} {duration}')
        expected.append(f'target {result["positionMs"]}')
    maximum = (1 << 63) - 1
    for start, delta, length, output in [
        (2000, 10000, 12000, 12000), (-1, 10000, -1, 10000),
        (60, 10000, 0, 0), (maximum - 1, 10000, -1, maximum),
    ]:
        commands.append(f"target {start} {delta} {length}")
        expected.append(f"target {output}")

    # Local reopen is different from a server's resumeMs: no account or clocks.
    for saved, length, seekable, output in [
        (-1, 12000, 1, 0), (0, 12000, 1, 0), (4000, 12000, 1, 4000),
        (4000, -1, 1, 4000), (4000, 0, 1, 0), (4000, 12000, 0, 0),
        (11999, 12000, 1, 11999), (12000, 12000, 1, 0), (12001, 12000, 1, 0),
    ]:
        commands.append(f"resume {saved} {length} {seekable}")
        expected.append(f"resume {output}")

    # Replay v1 stop snapshots only. A source switch explicitly closes the previous player.
    sessions = cases["sessionEvents"]
    active = None
    for op, generation, *args in sessions["input"]:
        if op == "open":
            if active is not None:
                commands.append(f"stop {active}")
            active = generation
            args = args[-1:]
        elif op in ("ended", "stop") and active == generation:
            active = None
        commands.append(" ".join(map(str, [op, generation, *args])))
    for generation, _, _, position in sessions["expected"]["stops"]:
        # v1 open 4 ends without any progress: Android omits a redundant 0 -> 0 write.
        if not tv or generation != 4:
            expected.append(f"save {generation} {position}")

    commands += ["open 5 4000", "sample 5 0", "stop 5", "open 6 4000",
                 "playing 6", "sample 6 4500", "stop 6 6000", "stop 6"]
    # No write before playing. TV checkpoints changes; Windows Finish returns one snapshot.
    if tv:
        expected.append("save 6 4500")
    expected.append("save 6 6000")
    commands += ["open 7 4000", "playing 7", "sample 7 7000", "ended 7 12000",
                 "ended 7 12000", "stop 7 12000"]
    # After real progress, EOS must clear on TV, or return the full duration for the UI on Windows.
    expected += ["save 7 7000", "save 7 0"] if tv else ["save 7 12000"]

    # Retire A, start B, then fully permute late callbacks captured by A's listeners.
    late = ("playing", "sample", "seek", "ended", "stop")
    for i, order in enumerate(itertools.permutations(late)):
        a, b = 100 + 2*i, 101 + 2*i
        commands += [f"open {a} 0", f"playing {a}", f"sample {a} 4000", f"stop {a}",
                     f"open {b} 0", f"playing {b}", f"sample {b} 6000"]
        for op in order:
            commands.append(f"{op} {a}" + ("" if op == "playing" else " 11000"))
        commands += [f"sample {b} 0", f"stop {b}"]
        expected += [f"save {a} 4000", f"save {b} 6000"]
    return "\n".join(commands) + "\n", expected


def compile_windows(tmp):
    for source in (WIN / "PlaybackProgress.cs", WIN / "SeekPosition.cs", HERE / "ReplayProgress.cs"):
        shutil.copy(source, tmp)
    (tmp / "Replay.csproj").write_text("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
    </PropertyGroup></Project>""", encoding="utf-8")
    (tmp / "NuGet.Config").write_text(
        "<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8")
    subprocess.run(["dotnet", "build", "--configfile", "NuGet.Config", "-p:UseSharedCompilation=false",
                    "--verbosity", "quiet"], cwd=tmp, check=True, timeout=120)
    return ["dotnet", str(tmp / "bin/Debug/net10.0/Replay.dll")]


def compile_tv(tmp, gradle_home):
    # The Gradle 9.3.1 distribution already contains a Kotlin compiler and stdlib.
    if not gradle_home:
        raise SystemExit("TV replay requires GRADLE_HOME or --gradle-home pointing to Gradle 9.3.1.")
    lib = Path(gradle_home).resolve() / "lib"
    stdlib = lib / "kotlin-stdlib-2.2.21.jar"
    if not stdlib.is_file():
        raise SystemExit("Missing Gradle 9.3.1 bundled Kotlin stdlib: " + str(stdlib))
    output = tmp / "replay.jar"
    subprocess.run(["java", "-cp", str(lib / "*"), "org.jetbrains.kotlin.cli.jvm.K2JVMCompiler",
                    "-no-reflect", "-no-stdlib", "-classpath", str(stdlib), "-d", str(output),
                    str(TV / "PlaybackRules.kt"), str(TV / "ResumeRules.kt"), str(HERE / "ReplayProgress.kt")],
                   cwd=tmp, check=True, timeout=120)
    return ["java", "-cp", os.pathsep.join(map(str, (output, stdlib))),
            "com.viora.nativeplayer.tv.ReplayProgressKt"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--platform", choices=["both", "windows", "tv"], default="both")
    parser.add_argument("--gradle-home", default=os.environ.get("GRADLE_HOME"))
    args = parser.parse_args()
    for platform in ("windows", "tv") if args.platform == "both" else (args.platform,):
        tv = platform == "tv"
        inputs, expected = trace(tv)
        with tempfile.TemporaryDirectory() as folder:
            tmp = Path(folder)
            exe = compile_tv(tmp, args.gradle_home) if tv else compile_windows(tmp)
            result = subprocess.run(exe, input=inputs, cwd=tmp, text=True, stdout=subprocess.PIPE,
                                    check=True, timeout=30)
        for n, (got, want) in enumerate(itertools.zip_longest(result.stdout.splitlines(), expected), 1):
            if got != want:
                raise SystemExit(f"{platform}: output #{n}: got {got!r}, expected {want!r}")
        print(f"{platform}: {len(expected)} policy outputs matched, 120 delayed callback orders; no UI/decoder.")


if __name__ == "__main__":
    main()
