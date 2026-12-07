"""Run the execution suites and/or benchmark in a fresh disposable Unity project."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--unity", type=Path, required=True, help="Unity 6000.3 editor executable")
    p.add_argument("--base", help="Use a git revision for package sources and existing tests")
    p.add_argument("--only", choices=["all", "edit", "play", "bench"], default="all")
    p.add_argument("--manifest", type=Path, help="Optional Unity manifest with local package-cache overrides")
    args = p.parse_args()
    root = Path(__file__).resolve().parents[1]
    out = root / ".build~"
    out.mkdir(exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="gas-unity-", dir=out))
    project = work / "UnityProject"
    package = root
    if args.base:
        archive = work / "source.zip"
        subprocess.run(["git", "archive", "--format=zip", "-o", archive, args.base], cwd=root, check=True)
        package = work / "base"
        with ZipFile(archive) as z:
            z.extractall(package)
    manifest = json.loads(args.manifest.read_text(encoding="utf-8-sig")) if args.manifest else {
        "dependencies": {"com.unity.test-framework": "1.6.0", "com.unity.ugui": "2.0.0",
                         "com.unity.modules.imageconversion": "1.0.0", "com.unity.modules.physics2d": "1.0.0"}}
    deps = manifest["dependencies"]
    deps["com.acced.zframework.gas"] = "file:" + package.as_posix()
    deps["com.acced.zframework.gameplaytags"] = "file:" + (root.parent / "ZFramework.GameplayTags").as_posix()
    (project / "Packages").mkdir(parents=True)
    (project / "Packages/manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    settings = project / "ProjectSettings"
    settings.mkdir()
    (settings / "ProjectVersion.txt").write_text("m_EditorVersion: 6000.3.14f1\n", encoding="utf-8")
    for suite in ("Editor", "Editor.Base", "PlayMode"):
        shutil.copytree(package / "Tests~" / suite, project / "Assets" / suite)
    # The throughput harness only uses the previous public API. Include the existing weapon audit in both runs.
    for name in ("ExecutionBenchmarks.cs", "WeaponMechanismAuditTests.cs"):
        src = root / "Tests~/Editor" / name
        if src.exists():
            shutil.copyfile(src, project / "Assets/Editor" / name)
    print(f"Unity project and evidence: {work}", flush=True)
    common = [str(args.unity), "-batchmode", "-projectPath", str(project)]
    failed = False
    for mode, platform in (("edit", "EditMode"), ("play", "PlayMode"), ("bench", None)):
        if args.only not in ("all", mode):
            continue
        log, xml = work / (mode + ".log"), work / (mode + ".xml")
        flags = ["-runTests", "-testPlatform", platform, "-testResults", str(xml)] if platform else [
            "-executeMethod", "ZFramework.GAS.Editor.Tests.ExecutionBenchmarks.Run", "-quit"]
        result = subprocess.run(common + flags + ["-logFile", str(log)])
        failed |= result.returncode != 0
        if platform and xml.is_file():
            summary = ET.parse(xml).getroot()
            print(platform, {k: summary.get(k) for k in ("total", "passed", "failed", "skipped")}, flush=True)
            failed |= summary.get("result") != "Passed" or int(summary.get("total", 0)) == 0
            for case in summary.findall(".//test-case[@result='Failed']"):
                print("FAIL", case.get("fullname"))
        elif platform:
            print("Missing result:", xml)
            failed = True
        elif log.is_file():
            rows = [line for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if line.startswith("GAS-BENCH")]
            print("\n".join(rows))
            failed |= len(rows) != 8
        else:
            failed = True
    return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())
