# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

"""Verify and summarize Measure-RepositoryFeatures.ps1 runs, using only the standard library."""
import argparse
import csv
import json
import math
import statistics
from collections import defaultdict
from pathlib import Path


def check(condition, message):
    if not condition:
        raise ValueError(message)


def features(selected, *, file=False, tcp=False, requested=False):
    options = {"StorageEvents", "Notifications", "Watchers", "Maintenance", "Metrics", "Traces", "Encryption"}
    if not requested:
        if not file:
            options.remove("Watchers")
        if file or tcp:
            options.remove("Maintenance")
        if tcp:
            options.remove("StorageEvents")
    if selected == "all":
        return options
    if selected == "none":
        return set()
    return {name.title().replace("-", "") for name in selected.split(",")}


def enabled(profile):
    return {k for k, v in profile.items() if v}


def verify_telemetry(flags, telemetry):
    if not flags.intersection({"Metrics", "Traces"}):
        check(telemetry is None, "Unexpected telemetry")
        return
    check(telemetry and telemetry["DroppedRecords"] == telemetry["ExportFailures"] == 0, "Incomplete telemetry")
    check((telemetry["Traces"] > 0) == ("Traces" in flags), "Trace count")
    check((telemetry["Operations"] > 0) == ("Metrics" in flags), "Metric count")


def verify_observer(config, selected, file, num, changes, group, read_only):
    opts = features(selected, file=file)
    check(enabled(config["Effective"]) == opts, "Wrong local features")
    if not opts:
        return
    check(config["WatcherErrors"] == 0, "Watcher error")
    verify_telemetry(opts, config["Telemetry"])
    expected = config["ExpectedEvents"]
    counts = {name: event["Count"] for name, event in expected.items()}
    # In the mixed and File series the probe ID is among the even number of mutated keys.
    created, changed, deleted = (num + 3 * group, 0, 0) if group else (num + 1, changes + 1, changes + 1)
    if read_only:
        changed, deleted = 0, 1
    check(counts == dict(Created=created, Changed=changed, Deleted=deleted), "Incorrect expected events")
    if "Notifications" in opts:
        check(config["RepositoryEvents"] == expected, "Missing or altered notification")
    else:
        check(all(e["Count"] == 0 for e in config["RepositoryEvents"].values()), "Unexpected notification")
    for kind, count in [("Stored", created + changed), ("Added", created), ("Deleted", deleted)]:
        actual = config["StorageEvents"][kind]
        desired = count if "StorageEvents" in opts else 0
        check(actual == desired or (desired and "Watchers" in opts and actual > desired), f"{kind} events")


def verify_report(case, report, plan):
    flags, series = case["Features"], case["Series"]
    options = case["Arguments"]
    def number(name):
        return int(next(v.split("=")[1] for v in options if v.startswith("--" + name + "=")))
    check(report["Passed"] and not report.get("Failures"), "Runner failed")
    check(report["Records"] == number("records"), "Record count")
    n = report["Records"]
    check("--features=" + flags in options and "--records=" + str(n) in options, "Plan arguments")
    check(bool(series.startswith("tcp-")) == ("--typed-tcp-comparison" in options), "Comparison type")
    if series.startswith("tcp-"):
        opts = features(flags, tcp=True)
        check(enabled(report["Effective"]) == opts, "Wrong TCP features")
        check(report["Serializer"] == ("Protobuf" if series == "tcp-pb" else "MessagePack"), "Wrong serializer")
        check(report["Iterations"] == number("iterations"), "TCP iterations")
        auth = [arg.split("=", 1)[1].lower() for arg in options if arg.startswith("--auth=")]
        scope = case["Indexes"]
        operations = {"query-exact", "query-range", "unchanged-delta", "save-existing", "one-key-delta"}
        if "Authentication" not in report:
            # Older plans always used subject-isolated JWT and did not label the login.
            check(not auth and scope == "subject" and report["OtherSubjectRecords"] == 0, "Legacy subject check")
            if any(m["Operation"] == "get-by-storage-key" for m in report["Metrics"]):
                operations.update({"get-by-storage-key", "fresh-storage-key", "fresh-record-id"})
        else:
            profile = report["Authentication"]
            check((auth or ["password"]) == [profile] and profile in {"password", "jwt"}, "TCP login mismatch")
            check(scope == report["DataPolicy"] == ("shared" if profile == "password" else "subject"), "TCP data scope")
            check(all(m["Cache"] == scope.title() for m in report["Metrics"]), "TCP metric scope")
            operations.add("get-by-storage-key")
            if profile == "password":
                check(report["OtherSubjectRecords"] is None and report["InitialPasswordRequests"] > 0
                      and report["PasswordRequestsDuringWarmIdReads"] == 0, "TCP connection login")
                operations.add("get-by-record-id")
            else:
                check(report["OtherSubjectRecords"] == 0 and report["TotalPasswordRequests"] == 0, "TCP subject isolation")
                operations.update({"fresh-storage-key", "fresh-record-id"})
        if "--server-search" in options:
            check(report["ServerSearch"] and report["HostIndexesCreated"] > 0, "TCP server index")
            operations.update({"query-prefix", "query-suffix", "query-contains"})
        verify_telemetry(opts, report["Telemetry"])
        check(report["RegistrationHints"] == int("Notifications" in opts), "Registration hint")
        check((report["ChangeHints"] > 0) == ("Notifications" in opts), "Change hint")
        check({m["Operation"] for m in report["Metrics"]} == operations, "Missing or unexpected TCP measurements")
        return {}
    check("--indexes=" + case["Indexes"] in options and "--label=" + case["Id"] in options, "Plan profile")
    check(report["Label"] == case["Id"] and report["IndexMode"] == case["Indexes"], "Profile mismatch")
    check(report["Assemblies"]["StorageBenchmarks.Transactions"] == plan["HarnessSHA256"], "Harness changed")
    for assembly, digest in plan.get("EngineSHA256", {}).items():
        if assembly in report["Assemblies"]:
            check(report["Assemblies"][assembly] == digest, f"Changed {assembly}")
    check(report["Reverse"] == ("--reverse" in options), "Engine order mismatch")
    check(report["CacheModes"] == ["MetadataOnly"] and report["KeyPrefixes"] == 8, "Cache/key profile mismatch")
    check(report["MaterializationContract"] == "GateRecord/FNV1a32-v2/all-six-fields", "Materialization changed")
    check(enabled(report["RequestedFeatures"]) == features(flags, requested=True), "Wrong requested features")
    file = series == "file"
    read_only = series == "range"
    check(report["QueriesOnly"] == read_only, "Query mode")
    group = 0 if series in ("mixed", "file", "range") else report["InsertBatch"]
    check(report["InsertOnly"] == bool(group), "Unexpected insert workload")
    if group:
        check(group == (1 if "--insert-only" in options else number("insert-batch")), "Batch size mismatch")
    else:
        check(report["SeedBatch"] == number("seed-batch") and report["Iterations"] == number("iterations")
              and (read_only or report["MutationLimit"] == number("mutation-limit")), "Mixed workload mismatch")
        if read_only:
            check(report["QueryKinds"] == ["Range"], "Incorrect query diagnostic")
    if not file:
        barrier = "ExplicitFlush" if series.startswith("flush") else "WriteThrough"
        check(report["SegmentDurability"] == report["AtlasDurability"] == barrier, "Durability changed")
    sql = "--include-sqlserver" in options
    check((report["SqlServerVersion"] is not None) == sql, "SQL Server selection")
    if sql:
        check(report["SqlServerDelayedDurability"] == "DISABLED", "SQL Server delayed durability")
    check(report["SqlBulkCopy"] == ("--sql-bulk-copy" in options), "Bulk adapter selection")
    providers = ["InterfaceDB"] if file else ["InterfaceDB SegmentCore", "InterfaceDB Atlas"]
    expected = {p + fmt for p in providers for fmt in ("", " Protobuf")}
    configs = report["InterfaceDbConfigurations"]
    check({c["Engine"] for c in configs} == expected and len(configs) == len(expected), "Provider list")
    for config in configs:
        verify_observer(config, flags, file, n, report["MutationLimit"], group, read_only)
    if "--only-interfacedb" not in options:
        suffix = " (no secondary indexes)" if case["Indexes"] == "primary" else ""
        expected.update({"SQLite Microsoft.Data.Sqlite" + suffix, "SQLite Dapper" + suffix})
    if sql and group <= 256:
        expected.add("SQL Server")
    if "--include-sqlserver-dapper" in options:
        expected.add("SQL Server Dapper")
    if report["SqlBulkCopy"]:
        expected.add("SQL Server SqlBulkCopy")
    check({m["Engine"] for m in report["Metrics"]} == expected, "Incomplete comparison")
    for key in ("IndexChecks", "Storage"):
        check(len(report[key]) == len(expected) and {e["EngineName"] for e in report[key]} == expected, key)
    check(all(i["SecondaryIndexes"] == (case["Indexes"] == "standard") for i in report["IndexChecks"]), "Indexes")
    remaining = n if read_only else n + 3 * group if group else n - report["MutationLimit"]
    check(all(i["RemainingRecords"] == remaining for i in report["Storage"]), "Surviving rows")
    windows = {(w["Engine"], w["Operation"]): w for w in report["WriteWindows"]}
    check(len(windows) == len(report["WriteWindows"]) == len(expected) * (1 if group or read_only else 3), "Write windows")
    check(len(report["Metrics"]) == len(expected) * (2 if group else 4 if read_only else 12 if file else 14), "Measurement count")
    return windows


def parse(root, plan, case):
    report = json.loads((root / "data" / (case["Id"] + ".json")).read_text(encoding="utf-8"))
    windows = verify_report(case, report, plan)
    seen = set()
    rows = []
    for m in report["Metrics"]:
        k = (m["Engine"], m["Operation"])
        check(k not in seen, "Duplicate operation")
        seen.add(k)
        check(m["Records"] == report["Records"], "Fixture size")
        values = sorted(m["SamplesMs"])
        count = len(values)
        check(count and values[0] >= 0 and math.isfinite(values[-1]), "Invalid samples")
        n = report["Records"]
        op = m["Operation"]
        if case["Series"].startswith("tcp-"):
            expected_count = report["Iterations"]
        elif op.startswith(("seed-", "batch-")) or op == "single-insert":
            expected_count = n // m["ResultCount"]
        elif op in ("delete-by-id", "update-indexed-fields"):
            expected_count = report["MutationLimit"]
        else:
            expected_count = {"initialize-empty": 1, "provider-specific-startup": 1,
                              "snapshot-verify-all": 10, "read-known-key": 1000,
                              "exists-known-key": 2000}.get(op, report["Iterations"])
        check(count == expected_count, f"Sample count for {op}")
        if op == "query-range":
            check(m["ResultCount"] == (n // 63) * 6 + max(n % 63 - 57, 0), "Wrong range cardinality")
        p50, p95 = values[(count - 1) // 2], values[math.ceil(.95 * count) - 1]
        check((p50, p95) == (m["P50Ms"], m["P95Ms"]), "Incorrect percentile")
        check(math.isclose(statistics.mean(values), m["MeanMs"], abs_tol=1e-9), "Incorrect mean")
        r = {key: case[key] for key in ("Series", "Features", "Indexes", "Round")}
        r.update(Engine=m["Engine"].removesuffix(" (no secondary indexes)"), Cache=m["Cache"],
                 Records=m["Records"], Operation=m["Operation"], ResultCount=m["ResultCount"],
                 Samples=count, P50Ms=p50, P95Ms=p95, MeanMs=m["MeanMs"], AllocatedBytes=m["AllocatedBytesPerOperation"],
                 Rows=None, WriterMs=None, DeliveryMs=None, WriterRowsPerSec=None, ThroughDeliveryRowsPerSec=None)
        if k in windows:
            w = windows.pop(k)
            ms, end = w["WriterMs"], w["ThroughSubscriberDeliveryMs"]
            check(ms > 0 and ms + count * .00011 >= sum(values), "Inconsistent write window")
            check(w["Rows"] == m["ResultCount"] * count, "Incorrect throughput denominator")
            subscriber = "Notifications" in features(case["Features"]) and k[0].startswith("InterfaceDB")
            check((end is not None) == subscriber and (end is None or end >= ms), "Invalid delivery time")
            r.update(Rows=w["Rows"], WriterMs=ms, DeliveryMs=end, WriterRowsPerSec=1000 * w["Rows"] / ms,
                     ThroughDeliveryRowsPerSec=1000 * w["Rows"] / end if end else None)
        rows.append(r)
    check(not windows, "Unmatched write windows")
    return report, rows


def summarize(root):
    plan = json.loads((root / "plan.json").read_text(encoding="utf-8"))
    ids = [case["Id"] for case in plan["Cases"]]
    paths = {f.stem for f in (root / "data").glob("*.json")}
    check(plan.get("EngineSHA256") and plan["HarnessSHA256"], "Missing engine or harness fingerprints")
    check(ids and len(ids) == len(set(ids)) and set(ids) == paths, "Missing, extra or repeated trial")
    groups, shapes, all_rows = defaultdict(list), {}, []
    rounds = {case["Round"] for case in plan["Cases"]}
    fingerprints, runtimes = set(), set()
    for case in plan["Cases"]:
        try:
            report, rows = parse(root, plan, case)
        except Exception as exc:
            raise ValueError(f"{case['Id']}: {exc}") from exc
        rt = report["ManagedRuntime"]
        runtimes.add((rt["Framework"], rt["ProcessorCount"], rt["IsServerGC"], rt["RequestedHeapCountHex"]))
        if "Assemblies" in report:
            fingerprints.add(tuple(sorted(report["Assemblies"].items())))
        for row in rows:
            shape = case["Series"], row["Records"], row["Operation"]
            measurements = row["Samples"], row["ResultCount"]
            check(shapes.setdefault(shape, measurements) == measurements, f"Workload mismatch {shape}")
            key = tuple(row[k] for k in ("Series", "Features", "Indexes", "Engine", "Operation"))
            groups[key].append(row)
            all_rows.append(row)
    check(len(fingerprints) <= 1 and len(runtimes) == 1, "Runtime or dependency changed")
    medians = []
    for key in sorted(groups):
        rows = groups[key]
        check(len(rows) == len(rounds) and {r["Round"] for r in rows} == rounds, f"Unpaired case {key}")
        fixed = ("Series", "Features", "Indexes", "Engine", "Cache", "Records", "Operation", "ResultCount", "Samples", "Rows")
        result = {k: rows[0][k] for k in fixed}
        result["Repeats"] = len(rows)
        for k in ("P50Ms", "P95Ms", "MeanMs", "AllocatedBytes", "WriterMs", "DeliveryMs", "WriterRowsPerSec", "ThroughDeliveryRowsPerSec"):
            values = [r[k] for r in rows if r[k] is not None]
            result[k] = statistics.median(values) if values else None
            if k in ("P50Ms", "WriterRowsPerSec", "ThroughDeliveryRowsPerSec"):
                result["Min" + k] = min(values) if values else None
                result["Max" + k] = max(values) if values else None
        medians.append(result)
    return all_rows, medians


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="Folder with plan.json and data/*.json")
    root = parser.parse_args().directory
    trials, medians = summarize(root)
    for name, rows in [("trials", trials), ("medians", medians)]:
        with (root / f"{name}.csv").open("w", encoding="utf-8", newline="") as stream:
            writer = csv.DictWriter(stream, fieldnames=list(rows[0]), lineterminator="\n")
            writer.writeheader()
            writer.writerows(rows)
    print(f"Verified {len(trials)} measurements with {sum(t['Samples'] for t in trials):,} samples and {len(medians)} comparisons.")
