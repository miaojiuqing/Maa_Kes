from pathlib import Path

import shutil
import sys

try:
    import jsonc
except ModuleNotFoundError as e:
    raise ImportError(
        "Missing dependency 'json-with-comments' (imported as 'jsonc').\n"
        f"Install it with:\n  {sys.executable} -m pip install json-with-comments\n"
        "Or add it to your project's requirements."
    ) from e

from configure import configure_ocr_model

working_dir = Path(__file__).parent.parent.resolve()
install_path = working_dir / Path("install")
version = len(sys.argv) > 1 and sys.argv[1] or "v0.0.1"

# the first parameter is self name
if sys.argv.__len__() < 4:
    print("Usage: python install.py <version> <os> <arch>")
    print("Example: python install.py v1.0.0 win x86_64")
    sys.exit(1)

os_name = sys.argv[2]
arch = sys.argv[3]


def get_dotnet_platform_tag():
    """自动检测当前平台并返回对应的dotnet平台标签"""
    if os_name == "win" and arch == "x86_64":
        platform_tag = "win-x64"
    elif os_name == "win" and arch == "aarch64":
        platform_tag = "win-arm64"
    elif os_name == "macos" and arch == "x86_64":
        platform_tag = "osx-x64"
    elif os_name == "macos" and arch == "aarch64":
        platform_tag = "osx-arm64"
    elif os_name == "linux" and arch == "x86_64":
        platform_tag = "linux-x64"
    elif os_name == "linux" and arch == "aarch64":
        platform_tag = "linux-arm64"
    else:
        print("Unsupported OS or architecture.")
        print("available parameters:")
        print("version: e.g., v1.0.0")
        print("os: [win, macos, linux, android]")
        print("arch: [aarch64, x86_64]")
        sys.exit(1)

    return platform_tag


def install_deps():
    if not (working_dir / "deps" / "bin").exists():
        print('Please download the MaaFramework to "deps" first.')
        print('请先下载 MaaFramework 到 "deps"。')
        sys.exit(1)

    if os_name == "android":
        shutil.copytree(
            working_dir / "deps" / "bin",
            install_path,
            dirs_exist_ok=True,
        )
        shutil.copytree(
            working_dir / "deps" / "share" / "MaaAgentBinary",
            install_path / "MaaAgentBinary",
            dirs_exist_ok=True,
        )
    else:
        shutil.copytree(
            working_dir / "deps" / "bin",
            install_path / "runtimes" / get_dotnet_platform_tag() / "native",
            ignore=shutil.ignore_patterns(
                "*MaaDbgControlUnit*",
                "*MaaThriftControlUnit*",
                "*MaaRpc*",
                "*MaaHttp*",
                "plugins",
                "*.node",
                "*MaaPiCli*",
            ),
            dirs_exist_ok=True,
        )
        shutil.copytree(
            working_dir / "deps" / "share" / "MaaAgentBinary",
            install_path / "libs" / "MaaAgentBinary",
            dirs_exist_ok=True,
        )
        shutil.copytree(
            working_dir / "deps" / "bin" / "plugins",
            install_path / "plugins" / get_dotnet_platform_tag(),
            dirs_exist_ok=True,
        )


def install_resource():

    configure_ocr_model()

    shutil.copytree(
        working_dir / "assets" / "resource",
        install_path / "resource",
        dirs_exist_ok=True,
    )
    shutil.copytree(
        working_dir / "assets" / "resource_TC",
        install_path / "resource_TC",
        dirs_exist_ok=True,
    )
    shutil.copy2(
        working_dir / "assets" / "interface.json",
        install_path,
    )

    # 新增：复制 tasks 文件夹
    shutil.copytree(
        working_dir / "assets" / "tasks",
        install_path / "tasks",
        dirs_exist_ok=True,
    )

    with open(install_path / "interface.json", "r", encoding="utf-8") as f:
        interface = jsonc.load(f)

    interface["version"] = version

    with open(install_path / "interface.json", "w", encoding="utf-8") as f:
        jsonc.dump(interface, f, ensure_ascii=False, indent=4)


def install_launcher():
    # PC 启动器（pretask）只随 Windows 包发布。
    # MFAAvalonia 按 ResourceBase（<安装根>/resource/base）解析 pretask.exec 的相对路径；
    # AUTO-MAS 导入 MFW 托管时按 interface.json 所在目录（<安装根>）校验声明的路径。
    # 两处各放一份同一份构建产物（跳过调试符号），两种启动方式都能找到。
    if os_name != "win":
        return
    launcher_src = working_dir / "launcher-build"
    if not launcher_src.exists():
        print("Please build the PC launcher to 'launcher-build' first.")
        print('请先构建 PC 启动器到 "launcher-build"。')
        sys.exit(1)
    for target in (
        install_path / "resource" / "base" / "launcher",
        install_path / "launcher",
    ):
        shutil.copytree(
            launcher_src,
            target,
            dirs_exist_ok=True,
            ignore=shutil.ignore_patterns("*.pdb"),
        )


def install_chores():
    shutil.copy2(
        working_dir / "README.md",
        install_path,
    )
    shutil.copy2(
        working_dir / "LICENSE",
        install_path,
    )


def install_agent():
    shutil.copytree(
        working_dir / "agent",
        install_path / "agent",
        dirs_exist_ok=True,
    )


if __name__ == "__main__":
    install_deps()
    install_resource()
    install_chores()
    install_agent()
    install_launcher()

    # 在当前构建平台上生成 resource.hash（跨平台字节/换行差异会导致结果不一致）。
    # hash 是 interface.json 的可选字段，不是打包的必需品：算不出来（例如容器里没有 maa
    # 或它的 native 依赖）就警告跳过，不该让整个打包失败。
    # Windows CI 默认控制台常为 cp1252，必须先把 stdout 切成 UTF-8，否则下面任何一行中文
    # 都会抛 UnicodeEncodeError，把"优雅降级"变成崩溃 —— 所以 reconfigure 在任何 print 之前。
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    try:
        sys.path.insert(0, str(Path(__file__).resolve().parent / "ci"))
        from gen_resource_hash import apply_resource_hashes

        comment = apply_resource_hashes(install_path / "interface.json", root=install_path)
    except Exception as error:
        print(f"⚠️ 跳过 resource.hash 生成（{type(error).__name__}: {error}）；本产物不带 hash 校验")
    else:
        print(comment)

    print(f"Install to {install_path} successfully.")
