#!/usr/bin/env python3

import argparse
import sys
from pathlib import Path

from doc_transcript import check_lines


EXPECTED_LINES = (
    "--- Functional Counter Grain Demo ---",
    "After increment: 1",
    "After increment: 2",
    "Current value: 2",
    "After decrement: 1",
    "Sample complete. Shutting down...",
)


def check_transcript(output: str) -> None:
    check_lines(output, EXPECTED_LINES)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("log", type=Path)
    args = parser.parse_args()

    try:
        check_transcript(args.log.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        print(f"Template smoke check failed: {error}", file=sys.stderr)
        return 1

    print("Template smoke transcript verified.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
