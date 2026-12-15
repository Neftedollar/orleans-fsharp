#!/usr/bin/env python3
"""Compile the documented walkthroughs against the freshly packed NuGet candidate."""

import argparse
import os
import re
import subprocess
import tempfile
from pathlib import Path

from doc_transcript import check_lines

ROOT = Path(__file__).resolve().parents[1]
DOCS = ROOT / "docs"
INTRO = DOCS / "getting-started.md"
HOMEPAGE = ROOT / "website/src/content/docs/index.mdx"


def blocks(path, heading=None, language="fsharp"):
    """Extract every fence in a section, including its subheadings."""
    text = path.read_text(encoding="utf-8")
    if heading:
        _, found, text = text.partition("\n" + heading + "\n")
        if not found:
            raise ValueError(f"{path}: missing heading {heading}")
        depth = len(heading.split()[0])
        text = re.split(rf"^#{{1,{depth}}} ", text, maxsplit=1, flags=re.M)[0]
    samples = re.findall(rf"^```{language}\n(.*?)^```$", text, re.M | re.S)
    if not samples or any(not code.strip() for code in samples):
        raise ValueError(f"{path} {heading or ''}: missing {language} example")
    return samples


def examples():
    guides = DOCS / "functional-grains"
    reference = DOCS / "functional-grains.md"
    room, catalog = blocks(guides / "contracts.md")
    if [room] != blocks(reference, "## Overview"):
        raise ValueError("Chat Room in Contracts and Keys differs from the reference")
    yield "Room", room  # declares its own namespace
    yield "Catalog", catalog
    yield "QuickStart", "\n".join(blocks(ROOT / "README.md", "## Quick start"))
    yield "Homepage", "\n".join(blocks(HOMEPAGE, "## Before & After"))
    yield "Faq", "\n".join(blocks(DOCS / "faq.md"))
    yield "Client", "\n".join(blocks(DOCS / "client-configuration.md", "## Complete Example"))
    yield "Testing", "\n".join(blocks(DOCS / "testing.md", "## Testing a Functional Grain"))
    yield "Queries", "\n".join(blocks(reference, "### Reply-only handlers: `handleQuery`"))
    yield "BankAccount", "\n".join(blocks(DOCS / "event-sourcing.md", "## Overview"))
    yield "Checkpoints", "\n".join(blocks(DOCS / "streaming.md", "## Rewinding / Resuming"))
    counter, = blocks(DOCS / "functional-runtime.md")
    yield "Counter", counter
    for guide in ("state-and-lifecycle", "delivery-and-streaming", "placement-and-transactions"):
        yield guide.split("-")[0].title(), counter + "\n" + "\n".join(blocks(guides / (guide + ".md")))


def check_template(template, published):
    # CI instantiates the same template under the name TemplateSmoke. Validate
    # the user's path against that tree; never execute arbitrary Markdown as shell.
    if not template.is_file():
        raise ValueError(f"Missing generated solution: {template}")
    for path in (INTRO, ROOT / "README.md", HOMEPAGE):
        commands, = [block.splitlines() for block in blocks(path, language="bash")
                     if "dotnet new orleans-fsharp" in block]
        name, = [line.removeprefix("dotnet new orleans-fsharp -n ") for line in commands
                 if line.startswith("dotnet new orleans-fsharp -n ")]
        steps = [f"dotnet new install Orleans.FSharp.Templates@{published}",
                 f"dotnet new orleans-fsharp -n {name}", f"cd {name}",
                 f"dotnet run --project src/{name}.Silo"]
        if [line for line in commands if line not in ("dotnet build", "dotnet test")] != steps:
            raise ValueError(f"{path}: expected these steps in order: {steps}")
    silo = template.stem + ".Silo"
    if not (template.parent / "src" / silo / (silo + ".fsproj")).is_file():
        raise ValueError(f"{template}: no generated project at src/{silo}")


def project(folder, name, sources, version, orleans, testing=False):
    items = []
    for filename, source in sources:
        (folder / filename).write_text(source, encoding="utf-8")
        items.append(f'    <Compile Include="{filename}" />')
    for package in ("Orleans.FSharp", "Orleans.FSharp.Runtime"):
        items.append(f'    <PackageReference Include="{package}" Version="[{version}]" />')
    items.append(f'    <PackageReference Include="Microsoft.Orleans.Server" Version="[{orleans}]" />')
    if testing:
        items.append(f'    <PackageReference Include="Microsoft.Orleans.TestingHost" Version="[{orleans}]" />')
        items.append('    <PackageReference Include="xunit" Version="2.9.3" />')
    xml = f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <OutputType>{'Library' if testing else 'Exe'}</OutputType>
  </PropertyGroup>
  <ItemGroup>
{chr(10).join(items)}
  </ItemGroup>
</Project>
"""
    (folder / (name + ".fsproj")).write_text(xml, encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--packages", type=Path, required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--template", type=Path, required=True, help="Generated .sln")
    args = parser.parse_args()
    setup, = [s for s in blocks(INTRO, language="bash") if "dotnet new console" in s]
    # Guides name the public release; PR builds substitute the exact local CI version.
    published, = re.findall(r"^dotnet add package Orleans\.FSharp --version (\d+\.\d+\.\d+)$", setup, re.M)
    orleans, = re.findall(r"^dotnet add package Microsoft\.Orleans\.Server --version (\d+\.\d+\.\d+)$", setup, re.M)
    expected_setup = [
        "dotnet new console -lang F# -o CounterFromScratch",
        "cd CounterFromScratch",
        f"dotnet add package Orleans.FSharp --version {published}",
        f"dotnet add package Orleans.FSharp.Runtime --version {published}",
        f"dotnet add package Microsoft.Orleans.Server --version {orleans}",
    ]
    if setup.splitlines() != expected_setup:
        raise ValueError(f"{INTRO}: expected these setup steps: {expected_setup}")
    check_template(args.template.resolve(), published)
    for package in ("Orleans.FSharp", "Orleans.FSharp.Runtime"):
        if not (args.packages / f"{package}.{args.version}.nupkg").is_file():
            raise ValueError(f"Missing {package} {args.version} in {args.packages}")
    program, = blocks(INTRO)
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        scratch, guides = root / "Scratch", root / "Guides"
        scratch.mkdir()
        guides.mkdir()
        project(scratch, "Scratch", [("Program.fs", program)], args.version, orleans)
        sources = [(name + ".fs", code if name == "Room" else f"module {name}\n\n{code}")
                   for name, code in examples()]
        project(guides, "Guides", sources, args.version, orleans, testing=True)
        env = dict(os.environ, NUGET_PACKAGES=str(root / "packages"))
        for folder in (scratch, guides):
            subprocess.run(["dotnet", "restore", "--source", str(args.packages.resolve()),
                            "--source", "https://api.nuget.org/v3/index.json"], cwd=folder, env=env, check=True)
            subprocess.run(["dotnet", "build", "--no-restore", "-c", "Release"], cwd=folder, env=env, check=True)
        output = subprocess.check_output(["dotnet", "run", "--no-build", "-c", "Release"],
                                         cwd=scratch, env=env, stdin=subprocess.DEVNULL, text=True, timeout=90)
        _, expected = blocks(INTRO, language="text")
        check_lines(output, expected.splitlines())
        print(f"Checked the template paths, Counter output and {len(sources)} Markdown samples.")


if __name__ == "__main__":
    main()
