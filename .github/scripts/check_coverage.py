"""Check Cobertura coverage produced by `dotnet test --collect:"XPlat Code Coverage"`.

Usage:
  python .github/scripts/check_coverage.py [results-dir] [options]

Options:
  --package NAME       只统计该程序集（Cobertura package 名，如 QControl）；可重复
  --exclude-generated  排除源生成器产物（obj/ 下的 *.g.cs）
  --min-line FLOAT     行覆盖率下限（默认 0.85）
  --min-branch FLOAT   分支覆盖率下限（默认 0.75）
  --label TEXT         输出里的标题（默认 coverage）

默认（不带 --package / --exclude-generated）统计结果目录下所有文件的总覆盖率，
门禁为 Core 基线：行 >= 85%、分支 >= 75%。

给了 --package 或 --exclude-generated 时按 package / class / line 逐条汇总 ——
package 节点自带的 line-rate 含源生成器产物，没法单独剔除。
"""
from pathlib import Path
import argparse
import re
import sys
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[2]
parser = argparse.ArgumentParser(description="检查 Cobertura 覆盖率是否达到下限")
parser.add_argument("results", nargs="?", default=None)
parser.add_argument("--package", action="append", default=[],
                    help="只统计指定程序集（Cobertura package 名）；可重复")
parser.add_argument("--exclude-generated", action="store_true",
                    help="排除源生成器产物（obj/ 下 *.g.cs）")
parser.add_argument("--min-line", type=float, default=0.85)
parser.add_argument("--min-branch", type=float, default=0.75)
parser.add_argument("--label", default="coverage")
args = parser.parse_args()

results = Path(args.results) if args.results else root / "ControlCenter" / "TestResults"
if not results.is_absolute():
    results = root / results

files = sorted(results.rglob("coverage.cobertura.xml"))
if not files:
    sys.exit(f"no coverage.cobertura.xml under {results}")

generated = re.compile(r"(^|[\\/])obj[\\/]|\.g\.cs$")
conditions = re.compile(r"\((\d+)\s*/\s*(\d+)\)")


def is_generated(filename: str) -> bool:
    return bool(generated.search(filename or ""))


lines_valid = lines_covered = branches_valid = branches_covered = 0

if not args.package and not args.exclude_generated:
    # 默认路径：沿用根节点汇总，数值与旧脚本一致。
    for f in files:
        r = ET.parse(f).getroot()
        lines_valid += int(r.get("lines-valid", "0"))
        lines_covered += int(r.get("lines-covered", "0"))
        branches_valid += int(r.get("branches-valid", "0"))
        branches_covered += int(r.get("branches-covered", "0"))
        print(f"  {f.relative_to(root) if f.is_relative_to(root) else f}: "
              f"line {float(r.get('line-rate', '0')):.2%}, branch {float(r.get('branch-rate', '0')):.2%}")
else:
    for f in files:
        r = ET.parse(f).getroot()
        for pkg in r.iter("package"):
            if args.package and pkg.get("name") not in args.package:
                continue
            for cls in pkg.iter("class"):
                filename = cls.get("filename") or ""
                if args.exclude_generated and is_generated(filename):
                    continue
                for line in cls.iter("line"):
                    lines_valid += 1
                    if int(line.get("hits", "0")) > 0:
                        lines_covered += 1
                    m = conditions.search(line.get("condition-coverage", "") or "")
                    if m:
                        branches_covered += int(m.group(1))
                        branches_valid += int(m.group(2))

line_rate = lines_covered / lines_valid if lines_valid else 0.0
branch_rate = branches_covered / branches_valid if branches_valid else 0.0
print(f"{args.label}: line {line_rate:.2%} ({lines_covered}/{lines_valid}), "
      f"branch {branch_rate:.2%} ({branches_covered}/{branches_valid})")

if not lines_valid:
    sys.exit(f"{args.label}: no matching lines in {results}")

below_line = line_rate < args.min_line
below_branch = args.min_branch > 0 and branch_rate < args.min_branch
if below_line or below_branch:
    sys.exit(f"{args.label} coverage below floor: need line >= {args.min_line:.2%}, "
             f"branch >= {args.min_branch:.2%}")
print(f"{args.label} coverage gate passed (line >= {args.min_line:.2%}, branch >= {args.min_branch:.2%})")
