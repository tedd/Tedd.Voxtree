import argparse
import csv
import json
import statistics
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent

def write_table(name, rows):
    with (HERE/name).open("w",newline="",encoding="utf-8") as output:
        writer=csv.DictWriter(output,fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)

def summarize(root, pairs, prefix):
    sessions = [name for pair in pairs for name in pair]
    data = {}
    session_rows = []
    with zipfile.ZipFile(HERE/(prefix+"samples.zip"),"w",zipfile.ZIP_DEFLATED,compresslevel=9) as archive:
        for name in sessions:
            folder = root / name
            data[name] = {}
            for path in sorted(folder.glob("*.json")):
                if path.name in {"manifest.json","target.json"}:
                    archive.write(path,f"{name}/{path.name}")
                    continue
                record=json.loads(path.read_text())
                if "summary" not in record or "session" not in record:
                    continue
                if not record["session"]["correct"] or not record["session"]["quiescent"]:
                    raise ValueError(f"Invalid measurement {path}")
                archive.write(path,f"{name}/{path.name}")
                actual = [r["measurement"] for r in record["session"]["iterations"] if r["phase"] == "actual"]
                cycles = [int(m["telemetry"]["thread_cpu_cycles"])/int(m["completed_operations"])
                          for m in actual if m.get("telemetry",{}).get("thread_cpu_cycles") is not None]
                record["summary"]["median_thread_cycles"] = statistics.median(cycles) if len(cycles) == len(actual) else None
                data[name][path.stem]=record["summary"]
                summary=record["summary"]
                session_rows.append(dict(session=name,scenario=path.stem,
                    batches=summary["samples"],operations_per_batch=record["session"]["operations_per_iteration"],
                    median_ns=round(summary["median_nanoseconds"],4),
                    mean_ns=round(summary["mean_nanoseconds"],4),
                    median_thread_cycles=summary["median_thread_cycles"],
                    thread_bytes_op=summary["thread_allocated_bytes_per_operation"],
                    quality=summary["quality"],warnings=",".join(summary["warnings"])))
    rows=[]
    for scenario in sorted(data[sessions[0]]):
        a=[data[left][scenario] for left,_ in pairs]
        b=[data[right][scenario] for _,right in pairs]
        med=lambda items,key:statistics.median(x[key] for x in items)
        ratios=[left["median_nanoseconds"]/right["median_nanoseconds"] for left,right in zip(a,b)]
        cycles = [left["median_thread_cycles"]/right["median_thread_cycles"] for left,right in zip(a,b)
                  if left["median_thread_cycles"] and right["median_thread_cycles"]]
        rows.append(dict(scenario=scenario,baseline_ns=round(med(a,"median_nanoseconds"),4),
            candidate_ns=round(med(b,"median_nanoseconds"),4),speedup=round(statistics.median(ratios),4),
            min_pair_speedup=round(min(ratios),4),max_pair_speedup=round(max(ratios),4),
            paired_thread_cycles_speedup=round(statistics.median(cycles),4) if len(cycles)==len(pairs) else None,
            baseline_thread_bytes=med(a,"thread_allocated_bytes_per_operation"),
            candidate_thread_bytes=med(b,"thread_allocated_bytes_per_operation"),
            baseline_flagged=sum(bool(x["warnings"]) for x in a),
            candidate_flagged=sum(bool(x["warnings"]) for x in b)))
    write_table(prefix+"measurements.csv",rows)
    write_table(prefix+"sessions.csv",session_rows)

if __name__=="__main__":
    parser=argparse.ArgumentParser(description="Summarize matched fresh-process DotNetLab results.")
    parser.add_argument("scratch",type=Path)
    parser.add_argument("pairs",nargs="+",help="One baseline,candidate pair per argument, e.g. A1,B1")
    parser.add_argument("--prefix",default="",help="Optional filename prefix for separate studies")
    args=parser.parse_args()
    summarize(args.scratch,[pair.split(",") for pair in args.pairs],args.prefix)
