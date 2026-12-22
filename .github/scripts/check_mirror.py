"""Compare a public GitHub release with the Gitee mirror. Never execute assets."""
import hashlib
import re
import subprocess
import sys
from urllib.request import urlopen


def commit(repo, tag):
    ref = "refs/tags/" + tag
    lines = subprocess.check_output(
        ["git", "ls-remote", "--exit-code", repo + ".git", ref, ref + "^{}"],
        text=True, timeout=45,
    )
    refs = dict(line.split()[::-1] for line in lines.splitlines())
    return refs.get(ref + "^{}", refs[ref])


def verify(base, version):
    with urlopen(base + "SHA256.txt", timeout=40) as response:
        manifest = response.read(65537)
    if len(manifest) > 65536:
        raise ValueError("Checksum manifest exceeds 64 KiB")
    hashes = {}
    for line in manifest.decode("utf-8-sig").splitlines():
        if not line.strip():
            continue
        match = re.fullmatch(r"([a-fA-F0-9]{64})\s+\*?(.+)", line.strip())
        if not match or match[2] in hashes:
            raise ValueError("Invalid or duplicate checksum entry")
        hashes[match[2]] = match[1].lower()
    for suffix in ("setup-win-x64.exe", "portable-win-x64.zip"):
        name = f"QControl-{version}-{suffix}"
        if name not in hashes:
            raise ValueError(f"Missing checksum for {name}")
        digest = hashlib.sha256()
        with urlopen(base + name, timeout=60) as response:
            while chunk := response.read(1024 * 1024):
                digest.update(chunk)
        if digest.hexdigest() != hashes[name]:
            raise ValueError(f"Checksum mismatch: {base}{name}")
    return hashes


def main(tag):
    if not re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", tag):
        sys.exit("Expected a release tag like v0.3.6")
    github = "https://github.com/czyj1145/Q-Control"
    gitee = "https://gitee.com/czyj1145/Q-Control"
    if commit(github, tag) != commit(gitee, tag):
        sys.exit("Different commits for " + tag)
    path = f"/releases/download/{tag}/"
    if verify(github + path, tag[1:]) != verify(gitee + path, tag[1:]):
        sys.exit("Release checksums differ")
    print(f"{tag}: matching commits, checksums and binaries")


if __name__ == "__main__":
    main(sys.argv[1])
