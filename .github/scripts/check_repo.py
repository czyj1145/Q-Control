"""Check the Git index and the corresponding checkout without network access."""
from pathlib import Path
import re
import subprocess
import sys

root = Path(__file__).resolve().parents[2]
files = set(subprocess.check_output(
    ["git", "ls-files", "-z"], cwd=root
).decode().split("\0")) - {""}
errors = []
private = re.compile(
    r"(^|/)(\.local|\.workbuddy(?:-ai)?|_tmp|buddyToken|bin|obj|dist)/"
    r"|(^|/)(\.env(?:\.local)?|pfx-password\.txt|AGENTS\.override\.md)$"
    r"|\.(pfx|p12|miora|log)$|^ControlCenter/(model\.json$|state/|history/|logs/)",
    re.I,
)
for path in sorted(files):
    if private.search(path):
        errors.append(f"Local file in index: {path}")

version = (root / "ControlCenter/VERSION").read_text(encoding="utf-8-sig").strip()
cn = (root / "README.md").read_text(encoding="utf-8")
if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version) or re.findall(
    r"img\.shields\.io/badge/release-v([\d.]+)-", cn
) != [version]:
    errors.append("README.md release badge must match ControlCenter/VERSION")
for name in sorted(files):
    if not name.endswith(".md") or ("/" in name and not name.startswith("docs/")):
        continue
    body = (root / name).read_text(encoding="utf-8-sig")
    for link in re.findall(r"\]\(([^)\s]+)\)", body):
        path = link.split("#")[0]
        if not path or re.match(r"\w+:", path):
            continue
        target = (root / name).parent.joinpath(path).resolve()
        if not target.is_relative_to(root) or target.relative_to(root).as_posix() not in files:
            errors.append(f"{name}: missing tracked target {link}")
if errors:
    sys.exit("\n".join(errors))
print(f"Repository checks passed for {version}")
