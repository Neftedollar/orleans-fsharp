#!/usr/bin/env python3

import importlib.util
import tempfile
import unittest
from pathlib import Path

from doc_transcript import check_lines


CHECKER_PATH = Path(__file__).with_name("check-template-smoke.py")
SPEC = importlib.util.spec_from_file_location("check_template_smoke", CHECKER_PATH)
assert SPEC is not None and SPEC.loader is not None
CHECKER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(CHECKER)

STAGING_PATH = Path(__file__).with_name("stage-release-template.py")
STAGING_SPEC = importlib.util.spec_from_file_location("stage_release_template", STAGING_PATH)
assert STAGING_SPEC is not None and STAGING_SPEC.loader is not None
STAGING = importlib.util.module_from_spec(STAGING_SPEC)
STAGING_SPEC.loader.exec_module(STAGING)

EXPECTED_LINES = (
    "--- Functional Counter Grain Demo ---",
    "After increment: 1",
    "After increment: 2",
    "Current value: 2",
    "After decrement: 1",
    "Sample complete. Shutting down...",
)


class TemplateSmokeTranscriptTests(unittest.TestCase):
    def test_counter_output_allows_logs_but_not_partial_matches(self) -> None:
        expected = ["Count after increment = 1", "Current count = 1"]
        output = "\nOrleans host log\n".join(expected)
        check_lines(output, expected)
        with self.assertRaises(ValueError):
            check_lines(output + "0", expected)

    def test_getting_started_shows_the_checked_transcript(self) -> None:
        guide = Path(__file__).resolve().parents[1] / "docs/getting-started.md"
        self.assertIn("```text\n" + "\n".join(CHECKER.EXPECTED_LINES) + "\n```",
                      guide.read_text(encoding="utf-8"))

    def test_accepts_expected_lines_with_interspersed_logs(self) -> None:
        output = "\n".join(
            line
            for expected in EXPECTED_LINES
            for line in ("unrelated runtime log", expected)
        )

        CHECKER.check_transcript(output)

    def test_rejects_missing_line(self) -> None:
        output = "\n".join(
            line
            for line in EXPECTED_LINES
            if line != "Current value: 2"
        )

        with self.assertRaises(ValueError):
            CHECKER.check_transcript(output)

    def test_rejects_wrong_line(self) -> None:
        output = "\n".join(EXPECTED_LINES).replace(
            "After decrement: 1", "After decrement: 2"
        )

        with self.assertRaises(ValueError):
            CHECKER.check_transcript(output)

    def test_rejects_out_of_order_lines(self) -> None:
        lines = list(EXPECTED_LINES)
        lines[1], lines[2] = lines[2], lines[1]

        with self.assertRaises(ValueError):
            CHECKER.check_transcript("\n".join(lines))


class ReleaseTemplateStagingTests(unittest.TestCase):
    def test_pins_nested_version_after_preserved_comment(self) -> None:
        source_xml = """<Project><ItemGroup>
          <PackageReference Include="Orleans.FSharp">
            <!-- Keep the range in source, pin it in staged output. -->
            <Version>5.*</Version>
          </PackageReference>
        </ItemGroup></Project>"""
        with tempfile.TemporaryDirectory() as tmp:
            source = Path(tmp) / "source"
            source.mkdir()
            (source / "Sample.fsproj").write_text(source_xml, encoding="utf-8")
            staged = Path(tmp) / "staged"

            STAGING.stage(source, staged, "5.1.0-ci.1")

            result = (staged / "Sample.fsproj").read_text(encoding="utf-8")
            self.assertIn("<!-- Keep the range in source, pin it in staged output. -->", result)
            self.assertIn("<Version>[5.1.0-ci.1]</Version>", result)
            self.assertEqual((source / "Sample.fsproj").read_text(encoding="utf-8"), source_xml)


if __name__ == "__main__":
    unittest.main()
