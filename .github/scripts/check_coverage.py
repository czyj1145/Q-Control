"""Check Cobertura coverage produced by `dotnet test --collect:"XPlat Code Coverage"`.

Usage: python .github/scripts/check_coverage.py [results-dir]
Defaults to ControlCenter/TestResults. Fails when line or branch coverage is below
the floor; the current Core baseline is ~90% line / ~82% branch.
"""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

MIN_LINE = 0.85
MIN_BRANCH = 0.75

root = Path(__file__).resolve().parents[2]
results = Path(sys.argv[1]) if len(sys.argv) > 1 else root / "ControlCenter" / "TestResults"
if not results.is_absolute():
    results = root / results

files = sorted(results.rglob("coverage.cobertura.xml"))
if not files:
    sys.exit(f"no coverage.cobertura.xml under {results}")

lines_valid = lines_covered = branches_valid = branches_covered = 0
for f in files:
    r = ET.parse(f).getroot()
    lines_valid += int(r.get("lines-valid", "0"))
    lines_covered += int(r.get("lines-covered", "0"))
    branches_valid += int(r.get("branches-valid", "0"))
    branches_covered += int(r.get("branches-covered", "0"))
    print(f"  {f.relative_to(root) if f.is_relative_to(root) else f}: "
          f"line {float(r.get('line-rate', '0')):.2%}, branch {float(r.get('branch-rate', '0')):.2%}")

line_rate = lines_covered / lines_valid if lines_valid else 0.0
branch_rate = branches_covered / branches_valid if branches_valid else 0.0
print(f"coverage: line {line_rate:.2%} ({lines_covered}/{lines_valid}), "
      f"branch {branch_rate:.2%} ({branches_covered}/{branches_valid})")

if line_rate < MIN_LINE or branch_rate < MIN_BRANCH:
    sys.exit(f"coverage below floor: need line >= {MIN_LINE:.0%}, branch >= {MIN_BRANCH:.0%}")
print(f"coverage gate passed (line >= {MIN_LINE:.0%}, branch >= {MIN_BRANCH:.0%})")
