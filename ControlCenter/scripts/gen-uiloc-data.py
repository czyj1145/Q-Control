#!/usr/bin/env python3
"""从 Core/Localization/en.json 生成 Shared/UiLocData.gz（引导器与安装器共用的本地化数据）。

只收 QControl.Boot / QControl.Setup（含 csproj 链接进来的 src/Shared 源文件）里实际出现的文案
（UiLoc.T 的字符串/内插字面量、UiLoc.TKey 稳定键、XAML 的 {loc:T ...}）：这两个 exe 用不到
主程序的其余界面文案，全量装进来会让它们各多几百 KB。
数据以 UTF-8 压缩存放，运行时由 UiLoc.cs 从程序集资源 QControl.Shared.UiLocData.gz 读取。

用法（在仓库任意目录）：
    python ControlCenter/scripts/gen-uiloc-data.py [en.json 路径]
改了 Boot / Setup 的界面文案或 en.json 的 strings / keys 后重跑本脚本，并提交生成的文件。
"""

import gzip
import html
import json
import os
import re
import struct
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # ControlCenter/
SRC = os.path.join(ROOT, "src")
EN = os.path.join(SRC, "QControl.Core", "Localization", "en.json")
DST = os.path.join(SRC, "Shared", "UiLocData.gz")
PROJECTS = ("QControl.Boot", "QControl.Setup")

MAGIC = b"QLOC"
VERSION = 1
_ESCAPES = {"n": "\n", "r": "\r", "t": "\t", '"': '"', "\\": "\\", "0": "\0", "a": "\a", "b": "\b", "f": "\f", "v": "\v"}


def read_cs_string(src, i, inner=None):
    """从 src[i] 读一个 C# 字面量（普通 / 逐字 / 内插），返回 (内容, 结束位置)；不是字面量返回 None。
    内插表达式按出现顺序替换成 {0}、{1}…（与 en.json 模板的占位符一致）；表达式里的字符串字面量
    另收进 inner —— UiLoc 翻译模板时也会翻译捕获到的中文参数（如条件表达式里的 "是" / "否"）。"""
    dollar = verbatim = False
    while i < len(src) and src[i] in "$@":
        if src[i] == "$":
            dollar = True
        else:
            verbatim = True
        i += 1
    if i >= len(src) or src[i] != '"':
        return None
    if src.startswith('"""', i):
        raise ValueError("C# 原始字符串字面量尚未支持，请扩展 gen-uiloc-data.py")
    i += 1
    out = []
    args = 0
    while i < len(src):
        c = src[i]
        if dollar and c == "{":
            if i + 1 < len(src) and src[i + 1] == "{":
                out.append("{")
                i += 2
                continue
            depth, j = 1, i + 1
            while j < len(src) and depth:
                cj = src[j]
                if cj == '"':
                    nested = read_cs_string(src, j)
                    if nested:
                        if inner is not None:
                            inner.append(nested[0])
                        j = nested[1]
                        continue
                if cj == "'":
                    j += 2
                    while j < len(src) and src[j] != "'":
                        j += 2 if src[j] == "\\" else 1
                    j += 1
                    continue
                depth += 1 if cj == "{" else -1 if cj == "}" else 0
                j += 1
            out.append("{%d}" % args)
            args += 1
            i = j
            continue
        if dollar and c == "}" and i + 1 < len(src) and src[i + 1] == "}":
            out.append("}")
            i += 2
            continue
        if c == '"':
            if verbatim and i + 1 < len(src) and src[i + 1] == '"':
                out.append('"')
                i += 2
                continue
            return "".join(out), i + 1
        if c == "\\" and not verbatim:
            nxt = src[i + 1] if i + 1 < len(src) else ""
            if nxt in _ESCAPES:
                out.append(_ESCAPES[nxt])
                i += 2
                continue
            if nxt == "u":
                out.append(chr(int(src[i + 2:i + 6], 16)))
                i += 6
                continue
        out.append(c)
        i += 1
    return None


def template_regex(tpl):
    """与 UiLoc.BuildTemplateRegex 相同的模板匹配规则。"""
    out = ["^"]
    i = 0
    while i < len(tpl):
        if tpl[i] == "{":
            j = tpl.find("}", i + 1)
            if j > i + 1 and tpl[i + 1:j].isdigit():
                out.append("(.+?)")
                i = j + 1
                continue
        out.append(re.escape(tpl[i]))
        i += 1
    out.append("$")
    return re.compile("".join(out), re.DOTALL)


def linked_shared_sources():
    """从两个 csproj 的 <Compile Include="..\\Shared\\*.cs"> 里解析实际编译进来的共享源文件。"""
    links = set()
    for project in PROJECTS:
        csproj = os.path.join(SRC, project, project + ".csproj")
        src = open(csproj, encoding="utf-8-sig").read()
        for m in re.finditer(r'Include="[^"]*\\Shared\\([^"]+\.cs)"', src):
            links.add(m.group(1))
    return sorted(os.path.join(SRC, "Shared", rel) for rel in links)


def collect_used():
    """扫描 Boot / Setup（含链接进来的 Shared 源文件），返回 (候选文案, 用到的稳定键, UiLoc.T 非字面量调用数)。"""
    texts, keys, non_literal = set(), set(), 0
    sources = []
    for project in PROJECTS:
        for root, _, files in os.walk(os.path.join(SRC, project)):
            if any(part in ("bin", "obj", "_tmp") for part in root.split(os.sep)):
                continue
            for name in files:
                sources.append(os.path.join(root, name))
    sources += linked_shared_sources()
    for path in sources:
        name = os.path.basename(path)
        if name.endswith(".cs"):
            src = open(path, encoding="utf-8-sig").read()
            for m in re.finditer(r"UiLoc\.T\(\s*", src):
                inner = []
                got = read_cs_string(src, m.end(), inner)
                if got is None:
                    non_literal += 1
                else:
                    texts.add(got[0])
                    texts.update(inner)
            for m in re.finditer(r'UiLoc\.TKey\(\s*"([^"]+)"', src):
                keys.add(m.group(1))
        elif name.endswith(".xaml"):
            src = open(path, encoding="utf-8-sig").read()
            for m in re.finditer(r"\{loc:T(?:\s+([^}]*))?\}", src):
                value = (m.group(1) or "").strip()
                if not value:
                    continue
                if re.fullmatch(r"X\d+", value):
                    keys.add(value)
                else:
                    texts.add(html.unescape(value))
    return texts, keys, non_literal


def main():
    with open(sys.argv[1] if len(sys.argv) > 1 else EN, encoding="utf-8") as f:
        en = json.load(f)
    strings, keys = en["strings"], en["keys"]

    candidates, used_keys, non_literal = collect_used()
    rules = sorted(
        ((template_regex(k), k) for k in strings if re.search(r"\{\d+\}", k)),
        key=lambda item: -len(item[1]),
    )

    selected = set()
    untranslated = []
    for text in candidates:
        if text in strings:
            selected.add(text)
            continue
        hit = next((k for rx, k in rules if rx.match(text)), None)
        if hit:
            selected.add(hit)
        else:
            untranslated.append(text)
    selected_keys = {k for k in used_keys if k in keys}

    parts = []
    for zh, en_text in strings.items():
        if zh in selected:
            parts += [zh, en_text]
    for key, (zh, en_text) in keys.items():
        if key in selected_keys:
            parts += [key, zh, en_text]

    assert all("\0" not in part for part in parts), "strings must not contain NUL"

    header = MAGIC + bytes([VERSION]) + struct.pack("<ii", len(selected), len(selected_keys))
    blob = header + "\0".join(parts).encode("utf-8")
    # mtime=0：同样的输入每次生成字节一致，避免无意义的二进制差异
    data = gzip.compress(blob, 9, mtime=0)
    with open(DST, "wb") as f:
        f.write(data)

    print("pairs %d/%d, keys %d/%d, gz %d" % (len(selected), len(strings), len(selected_keys), len(keys), len(data)))
    if used_keys - selected_keys:
        print("en.json keys 缺少：" + ", ".join(sorted(used_keys - selected_keys)))
    if untranslated:
        print("无英文翻译的文案 %d 条（英文界面按原文显示）" % len(untranslated))
    if non_literal:
        print("UiLoc.T 非字面量调用 %d 处（需确认其参数已由其他词条覆盖）" % non_literal)


if __name__ == "__main__":
    main()
