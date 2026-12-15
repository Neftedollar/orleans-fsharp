"""Check complete output lines in order, allowing intervening Orleans log messages."""


def check_lines(output: str, expected_lines) -> None:
    lines = iter(output.splitlines())
    for expected in expected_lines:
        if expected not in lines:
            raise ValueError(f"missing or out-of-order transcript line: {expected!r}")
