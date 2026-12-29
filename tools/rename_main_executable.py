"""把 Windows 发布包里的 MFAAvalonia 主程序改名为 Maa_Kes.exe。

MFAAvalonia.exe 只是 .NET apphost，真正的程序集仍是 MFAAvalonia.dll（以及
MFAAvalonia.deps.json / MFAAvalonia.runtimeconfig.json）；改 exe 文件名不需要改这些文件，
apphost 会按固定的程序集名加载它们。

MFAAvalonia 的上游更新逻辑也支持自定义 exe 名：VersionChecker 会按 assembly 名 / --identify
查找改名后的主程序，MFAUpdater 的 HandleAppRename 会按新旧文件名重命名并重启。

只在 Windows 发布包（matrix.os == win）里调用；Linux / macOS 主程序不改名。
"""

from __future__ import annotations

import sys
from pathlib import Path

# GitHub Actions 的 Windows runner 上 sys.stdout 默认编码是 cp1252，打印中文会抛
# UnicodeEncodeError 让整个 CI 步骤失败，这里强制用 UTF-8 输出。
for _stream in (sys.stdout, sys.stderr):
    if hasattr(_stream, "reconfigure"):
        _stream.reconfigure(encoding="utf-8", errors="replace")

WORKING_DIR = Path(__file__).resolve().parent.parent
INSTALL_PATH = WORKING_DIR / "install"

OLD_NAME = "MFAAvalonia.exe"
NEW_NAME = "Maa_Kes.exe"


def rename_main_executable(install_path: Path) -> tuple[str, str]:
    """把 install/MFAAvalonia.exe 改名为 install/Maa_Kes.exe，返回 (旧名, 新名)。"""
    old_path = install_path / OLD_NAME
    new_path = install_path / NEW_NAME

    if not old_path.exists():
        if new_path.exists():
            print(f"[info] 主程序已是 {NEW_NAME}，无需改名")
            return OLD_NAME, NEW_NAME
        raise SystemExit(f"[ERROR] 未找到 {old_path}，无法改名（打包流程是否变了？）")

    if new_path.exists():
        raise SystemExit(f"[ERROR] {old_path.name} 与 {new_path.name} 同时存在，请先清理 install/")

    old_path.rename(new_path)
    print(f"[info] 主程序已重命名: {OLD_NAME} -> {NEW_NAME}")
    return OLD_NAME, NEW_NAME


def main() -> int:
    if not INSTALL_PATH.is_dir():
        raise SystemExit(f"[ERROR] 未找到安装目录 {INSTALL_PATH}")
    rename_main_executable(INSTALL_PATH)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
