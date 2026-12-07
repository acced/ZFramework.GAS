"""Compare the same Release task benchmark with a git revision, without checking out files."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from xml.etree import ElementTree as ET
from zipfile import ZipFile


def run(*args, **kwargs):
    subprocess.run(args, check=True, **kwargs)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", default="596d653")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    tags = root.parent / "ZFramework.GameplayTags/GameplayTags.Runtime.csproj"
    if not tags.is_file():
        parser.error(f"Missing sibling dependency: {tags}")
    with tempfile.TemporaryDirectory(prefix="gas-tasks-") as tmp:
        work = Path(tmp)
        baseline = work / "base"
        archive = work / "base.zip"
        run("git", "archive", "--format=zip", "-o", str(archive), args.base, "--", "Runtime",
            "ZFramework.GAS.Core.csproj", cwd=root)
        with ZipFile(archive) as z:
            z.extractall(baseline)
        core = baseline / "ZFramework.GAS.Core.csproj"
        project = ET.parse(core)
        project.find(".//ProjectReference").set("Include", str(tags))
        project.write(core, encoding="utf-8")
        for label, lib in (("base", core), ("working", root / core.name)):
            runner = work / ("bench-" + label)
            runner.mkdir()
            shutil.copyfile(root / "Tests~/Core/TaskHostBenchmark.cs", runner / "TaskHostBenchmark.cs")
            (runner / "Program.cs").write_text("TaskHostBenchmark.Run();\n", encoding="utf-8")
            exe = ET.fromstring('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
                                '<TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup/></Project>')
            ET.SubElement(exe.find("ItemGroup"), "ProjectReference", Include=str(lib))
            csproj = runner / "Bench.csproj"
            ET.ElementTree(exe).write(csproj, encoding="utf-8")
            run("dotnet", "build", str(csproj), "-c", "Release", "--disable-build-servers", "-v:q")
            print(f"=== {label}: {args.base if label == 'base' else root} ===", flush=True)
            run("dotnet", str(runner / "bin/Release/net8.0/Bench.dll"),
                env={**os.environ, "DOTNET_TieredCompilation": "0"})


if __name__ == "__main__":
    main()
