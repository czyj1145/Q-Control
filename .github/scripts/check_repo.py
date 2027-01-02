"""Check the Git index and the corresponding checkout without network access."""
from pathlib import Path
import json
from urllib.parse import unquote, urlsplit
import unicodedata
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

def headings(body):
    """Collect GitHub-style ATX heading IDs used by the project docs."""
    ids = set()
    for title in re.findall(r"^#{1,6}[ \t]+(.+)$", body, re.M):
        slug = "".join(
            c for c in title.strip().lower()
            if c in " _-" or unicodedata.category(c)[0] in "LMN"
        ).replace(" ", "-")
        candidate = slug
        i = 0
        while candidate in ids:
            i += 1
            candidate = f"{slug}-{i}"
        ids.add(candidate)
    return ids


# Exclude fenced examples; only check inline local links and images.
docs = {
    name: re.sub(r"^ *```.*?^ *```[ \t]*$", "", (root / name).read_text(
        encoding="utf-8-sig"
    ), flags=re.M | re.S)
    for name in sorted(files) if name.endswith(".md")
}
anchors = {name: headings(body) for name, body in docs.items()}
directories = {d.as_posix() for name in files for d in Path(name).parents}
for name, body in docs.items():
    for link in re.findall(r"\]\(([^)\s]+)\)", body):
        url = urlsplit(link)
        if url.scheme or url.netloc:
            continue
        base = root if url.path.startswith("/") else (root / name).parent
        path = unquote(url.path).lstrip("/")
        target = (base / path).resolve() if url.path else root / name
        if not target.is_relative_to(root):
            errors.append(f"{name}: link outside repository: {link}")
            continue
        key = target.relative_to(root).as_posix()
        if key not in files and key not in directories:
            errors.append(f"{name}: missing tracked target {link}")
        elif url.fragment and key in anchors and unquote(url.fragment) not in anchors[key]:
            errors.append(f"{name}: missing heading {link}")
# Localization dictionary: valid JSON, expected sections, and no duplicate keys
# inside a section (System.Text.Json silently keeps the last duplicate).
def _no_duplicates(pairs):
    seen = {}
    for key, value in pairs:
        if key in seen:
            raise ValueError(f"duplicate key {key!r}")
        seen[key] = value
    return seen

loc_path = root / "ControlCenter/src/QControl.Core/Localization/en.json"
try:
    loc = json.loads(loc_path.read_text(encoding="utf-8-sig"), object_pairs_hook=_no_duplicates)
except (OSError, ValueError) as exc:
    errors.append(f"Localization en.json invalid: {exc}")
else:
    if not isinstance(loc, dict):
        errors.append("Localization en.json must be a JSON object")
    else:
        for section, kind in (("strings", str), ("phrases", str), ("keys", list)):
            table = loc.get(section)
            if not isinstance(table, dict):
                errors.append(f"Localization en.json missing object section: {section}")
                continue
            for key, value in table.items():
                if not isinstance(value, kind):
                    errors.append(f"Localization en.json {section}[{key!r}] has wrong type")
                elif kind is list and (len(value) != 2 or not all(isinstance(x, str) for x in value)):
                    errors.append(f"Localization en.json keys[{key!r}] must be [zh, en]")

# Sources of generated compressed bundles (ccdata.br / en.json.br) must stay LF in
# the checkout: .gitattributes normalizes tracked blobs to LF, while Windows editors
# may write CRLF to disk. A CRLF source would make the bundle differ between local
# tests and CI even though `git diff` looks empty.
bundle_sources = (
    "ControlCenter/devices/",
    "ControlCenter/src/QControl.Core/Data/",
    "ControlCenter/src/QControl.Core/Localization/en.json",
)
for name in sorted(files):
    if not any(name.startswith(prefix) for prefix in bundle_sources):
        continue
    if not name.endswith(".json"):
        continue
    path = root / name
    if path.is_file() and b"\r\n" in path.read_bytes():
        errors.append(f"{name}: CRLF in embedded-data source, normalize to LF")

# Workflow actions must be pinned to a full commit SHA (supply-chain hygiene).
for name in sorted(files):
    if not (name.startswith(".github/workflows/") and name.endswith((".yml", ".yaml"))):
        continue
    body = (root / name).read_text(encoding="utf-8-sig")
    for action in re.findall(r"^\s*-?\s*uses:\s*([^\s#]+)", body, re.M):
        if action.startswith("./"):
            continue
        if not re.search(r"@[0-9a-f]{40}$", action):
            errors.append(f"{name}: action not pinned to full SHA: {action}")

if errors:
    sys.exit("\n".join(errors))
print(f"Repository checks passed for {version}")
