"""Require actual replay cases, not just a successful ABI probe or partial discovery."""

from collections import Counter
from pathlib import Path
import sys
import xml.etree.ElementTree as ET


# Test discovery and the VSTest filter can both silently lose cases. Keep the required
# scenarios independent of discovery; new tests may run in addition to these.
REQUIRED = {
    "Batch Earliest preserves retained batch item order and native token boundaries",
    "Batch explicit Latest overrides provider Earliest and excludes retained A B before C",
    "Checkpoint overrides explicit Earliest and provider Earliest with native inclusive boundary",
    "Earliest on empty target ignores another streams retained data and receives first future target",
    "Explicit Earliest replays retained A B then C on default Latest provider",
    "Explicit Latest overrides provider Earliest and excludes retained A B before C",
    "Filtered Earliest combines retained replay with native server filter",
    "Omitted options inherit provider Earliest instead of silently becoming Latest",
    "Plain TaskSeq options replay retained A B C and dispose the real subscription",
    "Required runtime invariant checks native position ABI independently of FSharp bridge",
    "Token TaskSeq explicit Earliest without checkpoint replays retained A B C with native tokens and disposal",
    "Token TaskSeq options checkpoint wins over Earliest with native boundary and disposal",
}


def check(root: ET.Element) -> None:
    results = root.findall("./{*}Results/{*}UnitTestResult")
    counters = root.find(".//{*}Counters")
    if counters is None or any(int(counters.get(key, "-1")) != len(results) for key in ("total", "passed")):
        raise SystemExit("Replay test counters must match the number of passing results")
    counts = Counter(result.attrib["testName"].rsplit(".", 1)[-1] for result in results)
    missing = sorted(name for name in REQUIRED if counts[name] != 1)
    failed = [r.attrib["testName"] for r in results if r.get("outcome") != "Passed"]
    if missing or failed:
        raise SystemExit(f"Replay tests missing or duplicated: {missing}; not passed: {failed}")


if __name__ == "__main__":
    reports = list(Path(sys.argv[1]).glob("*.trx"))
    if len(reports) != 1:
        raise SystemExit(f"Expected one test report, got {reports}")
    check(ET.parse(reports[0]).getroot())
    print(f"Verified all {len(REQUIRED)} required stream start scenarios.")
