#!/usr/bin/env python3
"""
XAML 资源键唯一性检查。

为什么需要这个：
    WPF 的 ResourceDictionary 在同一个字典内不允许重复 x:Key。
    重复时 dotnet build 完全通过（BAML 编译不校验唯一性），
    但运行时 App.InitializeComponent() 加载字典会抛
    ArgumentException: Item has already been added，
    进程在窗口出现之前就死掉 —— 表现为「双击没反应」。

    已经在 v1.2.6 和一次 UI 改版中各栽过一次，所以做成必跑检查。

用法：
    python3 tools/check-xaml-keys.py
    退出码 0 = 通过，1 = 有重复或缺失引用
"""
import glob
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
XAML_GLOB = os.path.join(ROOT, "src", "RemoteDesk.App", "**", "*.xaml")

# 这些字典会被合并到同一个 Application.Resources 里，
# 所以在它们之间也不允许出现同名键（WPF 合并时后者覆盖前者，
# 但 StaticResource 的解析时机在前，会造成「用了旧样式」的诡异现象）
MERGED = {
    "Tokens.xaml", "Light.xaml", "Dark.xaml", "Icons.xaml",
    "Controls.xaml", "Controls.Settings.xaml", "Controls.Workspace.xaml",
}

COMMENT_RE = re.compile(r"<!--.*?-->", re.S)
KEY_RE = re.compile(r'x:Key="([^"]+)"')
RES_RE = re.compile(r"\{(Static|Dynamic)Resource ([^}]+)\}")


def strip_comments(text: str) -> str:
    return COMMENT_RE.sub("", text)


def main() -> int:
    files = sorted(glob.glob(XAML_GLOB, recursive=True))
    if not files:
        print("没有找到 XAML 文件，检查路径")
        return 1

    failed = False
    per_file: dict[str, set[str]] = {}

    # 1) 单文件内重复
    for path in files:
        name = os.path.basename(path)
        keys = KEY_RE.findall(strip_comments(open(path, encoding="utf-8").read()))
        per_file[name] = set(keys)
        seen, dup = set(), []
        for k in keys:
            if k in seen and k not in dup:
                dup.append(k)
            seen.add(k)
        if dup:
            failed = True
            print(f"[重复键] {name}")
            for k in dup:
                print(f"         x:Key=\"{k}\" 出现 {keys.count(k)} 次")

    # 2) 合并字典之间重名（排除 Light/Dark，它们本来就互相替换）
    merged = [n for n in per_file if n in MERGED and n not in ("Light.xaml", "Dark.xaml")]
    for i, a in enumerate(merged):
        for b in merged[i + 1:]:
            both = per_file[a] & per_file[b]
            if both:
                failed = True
                print(f"[跨文件重名] {a} 与 {b}")
                for k in sorted(both):
                    print(f"              x:Key=\"{k}\"")

    # 3) 引用了但不存在的键
    defined = set()
    for keys in per_file.values():
        defined |= keys
    # 主题两套合并计算，避免 Light/Dark 差异被误报
    missing: dict[str, set[str]] = {}
    for path in files:
        txt = strip_comments(open(path, encoding="utf-8").read())
        for _, key in RES_RE.findall(txt):
            key = key.strip()
            if key not in defined:
                missing.setdefault(key, set()).add(os.path.basename(path))
    if missing:
        failed = True
        print("[引用不存在]")
        for k, v in sorted(missing.items()):
            print(f"              {k} <- {', '.join(sorted(v))}")

    if not failed:
        print(f"OK：{len(files)} 个 XAML，资源键唯一，引用完整")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
