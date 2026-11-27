import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[3]
BASELINE = "13fc53b2dea7b3407587eef9d5a23dce0c79424f"

def run(command, **kwargs):
    return subprocess.run(command, check=True, **kwargs)

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def write_json(path, value):
    path.write_text(json.dumps(value, indent=2), encoding="utf-8")

def dotnetlab(*arguments):
    command = shutil.which("dotnetlab")
    if not command:
        raise SystemExit("DotNetLab CLI must be on PATH.")
    return json.loads(subprocess.check_output([command, *map(str, arguments)], text=True))

def prepare(root, variant, env, integration, simulation_revision=None):
    stage = root / variant
    if stage.exists():
        raise SystemExit(f"Choose a new stage name or scratch directory: {stage}")
    stage.mkdir(parents=True)
    source = stage / "src/Tedd.Voxtree"
    if variant == "baseline":
        data = subprocess.check_output(["git", "-C", str(REPO), "archive", BASELINE,
                                        "src/Tedd.Voxtree", "Directory.Build.targets"])
        with tarfile.open(fileobj=io.BytesIO(data)) as archive:
            archive.extractall(stage, filter="data")
    else:
        shutil.copytree(REPO / "src/Tedd.Voxtree", source,
                        ignore=shutil.ignore_patterns("bin", "obj"))
        shutil.copy2(REPO / "Directory.Build.targets", stage)

    harness = stage / "Harness"
    scaffold = dotnetlab("scaffold", harness, "--scenario", "voxtree")
    fixture = (HERE/"Hotpaths.cs.txt").read_text()
    if integration:
        # Use the identical DotNetLab measurement code with an independent scenario set.
        fixture = (HERE/"Integration.cs.txt").read_text() + fixture[fixture.index("var host=new HarnessHost"):]
        shared = "src/Shared/SimulationWorkload.cs"
        if simulation_revision or variant == "baseline":
            (harness/"SimulationWorkload.cs").write_bytes(subprocess.check_output(
                ["git","-C",str(REPO),"show",(simulation_revision or BASELINE)+":"+shared]))
        else:
            shutil.copyfile(REPO/shared,harness/"SimulationWorkload.cs")
    (harness/"Program.cs").write_text(fixture, encoding="utf-8")
    import xml.etree.ElementTree as ET
    project = Path(scaffold["project_path"])
    xml = ET.parse(project)
    group = ET.SubElement(xml.getroot(), "ItemGroup")
    ET.SubElement(group, "ProjectReference", Include="../src/Tedd.Voxtree/Tedd.Voxtree.csproj")
    reference = ET.SubElement(group, "Reference", Include="Tedd.DotNetLab.Analysis.Statistics")
    lab_bin = Path(xml.find(".//Reference/HintPath").text).parent
    ET.SubElement(reference, "HintPath").text = str(lab_bin / "Tedd.DotNetLab.Analysis.Statistics.dll")
    xml.write(project, encoding="utf-8")
    write_json(stage / "global.json", {"sdk":{"version":"11.0.100","rollForward":"latestFeature"}})
    # A populated cache allows offline restore. An empty cache uses normal NuGet sources.
    package_cache = Path(env.get("NUGET_PACKAGES", Path.home()/".nuget/packages"))
    config = []
    if (package_cache/"tedd.mortonencoding/1.0.1").is_dir() and (package_cache/"system.runtime.compilerservices.unsafe/6.1.2").is_dir():
        import xml.sax.saxutils as escape
        nuget = stage / "NuGet.Config"
        nuget.write_text('<configuration><packageSources><clear/></packageSources><config>'
                         '<add key="globalPackagesFolder" value=' + escape.quoteattr(str(package_cache)) +
                         '/></config></configuration>', encoding="utf-8")
        config = ["--configfile", str(nuget)]
    run(["dotnet","restore",str(project),"-p:NuGetAudit=false","-p:TargetFrameworks=net10.0",
         "--disable-build-servers","--verbosity","quiet",*config], cwd=stage, env=env)
    run(["dotnet","build",str(project),"-c","Release","--no-restore","--disable-build-servers",
         "-m:1","-p:UseSharedCompilation=false","-p:TargetFrameworks=net10.0","-p:WarningLevel=0",
         "-v:quiet"],cwd=stage,env=env)
    output = harness / "bin/Release/net10.0"
    paths = sorted(p for p in source.rglob("*") if p.is_file() and
                   not ({"bin","obj"} & set(p.relative_to(source).parts)))
    manifest = {p.relative_to(source).as_posix():sha(p) for p in paths}
    write_json(stage/"manifest.json",{"variant":variant,"baseline_commit":BASELINE,
               "source_files":manifest,"source_sha256":hashlib.sha256(json.dumps(manifest,sort_keys=True).encode()).hexdigest(),
               "library_sha256":sha(output/"Tedd.Voxtree.dll"),"harness_sha256":sha(output/"ScratchBench.dll"),
               "fixture_sha256":sha(harness/"Program.cs"),
               "simulation_sha256":sha(harness/"SimulationWorkload.cs") if integration else None,
               "dotnetlab_version":dotnetlab("version")["installed_version"]})

def measure(root, variant, label, seed, selection, env):
    session = root/label
    if session.exists():
        raise SystemExit(f"Choose a new measurement label: {session}")
    session.mkdir(parents=True)
    dotnetlab("init", session)
    shutil.copy(root/variant/"manifest.json",session)
    harness = root/variant/"Harness/bin/Release/net10.0/ScratchBench.dll"
    command=["dotnet",str(harness),"--local",str(session),str(seed),*selection]
    with subprocess.Popen(command,stdin=subprocess.PIPE,stdout=subprocess.PIPE,env=env,text=True) as target:
        identity=json.loads(target.stdout.readline())
        write_json(session/"target.json",identity)
        grant=dotnetlab("grant",session,identity["process_id"],"execute_registered_scenario",3600,100)
        target.stdin.write(json.dumps(grant)+"\n")
        target.stdin.flush()
        target.stdin.close()
        for line in target.stdout:
            print(line.rstrip(),flush=True)
        if target.wait():
            raise SystemExit("DotNetLab scenario session failed.")

if __name__ == "__main__":
    parser=argparse.ArgumentParser(description="Build and measure a Voxtree source snapshot with DotNetLab.")
    parser.add_argument("scratch",type=Path)
    sub=parser.add_subparsers(dest="command",required=True)
    prep=sub.add_parser("prepare")
    prep.add_argument("variant", help="'baseline' uses the revision embedded in this driver; other names snapshot the working tree")
    prep.add_argument("--integration",action="store_true",help="Use the simulation and variable-query fixture.")
    prep.add_argument("--simulation-revision",help="Take only the shared simulation source from this Git revision.")
    measurement=sub.add_parser("measure")
    measurement.add_argument("variant")
    measurement.add_argument("label")
    measurement.add_argument("seed",type=int)
    measurement.add_argument("selection",nargs="?",help="Optional comma-separated list of scenario IDs")
    args=parser.parse_args()
    root=args.scratch.resolve()
    root.mkdir(parents=True,exist_ok=True)
    env=os.environ.copy()
    env.update(DOTNET_CLI_HOME=str(root),DOTNET_CLI_TELEMETRY_OPTOUT="1",DOTNET_NOLOGO="1",DOTNET_CLI_USE_MSBUILD_SERVER="0")
    if args.command=="prepare": prepare(root,args.variant,env,args.integration,args.simulation_revision)
    else: measure(root,args.variant,args.label,args.seed,[args.selection] if args.selection else [],env)
