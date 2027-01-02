#!/usr/bin/env python3
"""Build and sign a Windows full release on the publishing Mac. No upload."""
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parent.parent
DIST = ROOT / "dist"
# Only these unmodified files are reused, never application code or configuration.
TOOLS = {
    "ffmpeg.exe": "2ce797a0f88d7f067180338fb227f7b1928ea727bd9a4d7a1d022f7c52af71a3",
    "FFmpeg-license.txt": "faa9736860caad7b7ee0edd94f04db88c3d0f030b2aaad706d528fb3da5a3d41",
    "imageio-ffmpeg-LICENSE.txt": "eca73421d0c905a92e952a553d4d58919c5a507c2c2c76e3c0cf9ba408c299e4",
    "sample.mp4": "f66cd4ae376583690e8124154a8ffdf5e09422e7f7f1ce2d0faa5cd1ece4399f"
}


def dependencies():
    for candidate in sorted(DIST.glob("MiTVCast-Windows-*-FFmpeg.zip"), reverse=True):
        try:
            with zipfile.ZipFile(candidate) as archive:
                if any(archive.getinfo(name).file_size > 192 * 1024 * 1024 for name in TOOLS):
                    continue
                files = {name: archive.read(name) for name in TOOLS}
                if all(hashlib.sha256(files[name]).hexdigest() == sha for name, sha in TOOLS.items()):
                    return files
        except (KeyError, OSError, zipfile.BadZipFile):
            continue
    raise SystemExit("请在 dist 放入含原版 FFmpeg、许可文件和测试片的 MiTVCast-Windows-1.9.0-FFmpeg.zip。")


def version(project):
    return ET.parse(ROOT / "Windows" / project / (project + ".csproj")).findtext("PropertyGroup/Version")


def build(project, *args):
    target = ROOT / "Windows" / project
    options = ["--no-restore"] if (target / "obj/project.assets.json").exists() else []
    subprocess.run(["dotnet", "build", str(target), *options, "-t:Rebuild", "-c", "Release",
                    "-p:EnableWindowsTargeting=true", "-p:UseSharedCompilation=false",
                    "-p:DebugType=None", "-p:DebugSymbols=false", f"-p:PathMap={ROOT}=/src",
                    "-p:IncludeSourceRevisionInInformationalVersion=false", *args], check=True,
                   env={**os.environ, "DOTNET_PROCESSOR_COUNT": "2", "DOTNET_ReadyToRun": "0"})


def package(work):
    number = version("MiTVCast")
    if not number or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", number) or number != version("MiTVCast.Setup"):
        raise SystemExit("请先统一应用和安装程序的三段版本号。")
    files = dependencies()
    build("MiTVCast.Tests")
    app = ROOT / "Windows/MiTVCast/bin/Release/net48"
    for name in ("MiTVCast.exe", "MiTVCast.exe.config"):
        files[name] = (app / name).read_bytes()
    if (number + ".0").encode("utf-16le") not in files["MiTVCast.exe"] or bytes(ROOT) in files["MiTVCast.exe"]:
        raise SystemExit("Windows 程序版本或本地路径检查失败。")
    files["README.txt"] = (f"""MiTVCast {number} Windows x64 完整版
需要 Windows 10 或 11、.NET Framework 4.8。程序未做 Authenticode 签名。
使用 MiTVCast-Setup-{number}.exe 安装到当前用户目录。便携使用时请完整解压，再打开 MiTVCast.exe。
在首页点「本机」打开本机片库，点封面默认在「这台电脑」播放。要投到电视，请在片库切换播放位置。
可导入本地 M3U 片单，原文件更新后请重新导入。手动刷新可在后台检测并隐藏失效条目，点击「查看已隐藏」可重新查看。
「电视直播」和「在线影视」与设备并列，可添加自己有权观看的 M3U 订阅、直链或 TVBox Type 1 纯数据接口，在本机播放。
在「电视直播」查看 CCTV 频道和 NBA 央视转播，已有订阅时点「CCTV · NBA」。点频道在默认浏览器打开央视网。预告只供参考，实际播出以央视网为准。
请使用可信的 HTTPS 地址。安装包不附带订阅，应用不运行第三方插件或脚本。
在线直播和点播跟随所选视频轨道的分辨率和帧时间，支持可变帧率。多码率 HLS 播放第一条视频轨道，画质可能低于最高档。
片库优先打开电脑共享目录，其次是电视共享目录。点「选择本机文件夹」可临时选片，只在本次运行中有效，共享设置保持不变。
点片库的「…」打开「本机片库与设置」，可更换文件夹、回到电脑共享目录或打开「本机设置」。
播放器优先选择简体中文内嵌文字字幕。点底栏「字幕 开」或「字幕 关」切换显示。ASS 按纯文字显示。
投到 MiTVCast TV 1.15 或更高版本时，按遥控器下键打开字幕菜单，上下选择，左右翻页，按确认键切换或关闭字幕。音频兼容模式最多发送一条文字字幕。
电视端升级到 1.16 后，音频兼容模式也能用遥控器左右键跳转 10 秒，长按可加速，按菜单键从头播放。
仅在可信家庭网络使用。默认允许同网电脑控制播放、访问你已向电脑共享的视频和请求更新 MiTVCast。点首页右上角齿轮，可在「本机设置」中关闭「局域网互联」。
桌面共享需要在 Windows 授权专用网络。授权后同网访客也能查看主屏幕和操作键鼠。
在共享提示条点击「立即断开」结束本次连接。在「本机设置 → 桌面授权」可撤销网络授权。
Mac 版可从设备详情的「更多操作」选择「局域网传包」发送由发布密钥签名的更高版本 ZIP。投屏和桌面共享时不能更新。
随附 Windows 版 FFmpeg 7.1 来自 imageio-ffmpeg 0.6.0，许可信息见同目录下的两个许可文件。
详细使用说明见 https://github.com/ouchzsc/MiTVCast
""").replace("\n", "\r\n").encode("utf-8-sig")
    archive = work / f"MiTVCast-Windows-{number}-FFmpeg.zip"
    with zipfile.ZipFile(archive, "x", compression=zipfile.ZIP_DEFLATED) as output:
        for name, data in files.items():
            output.writestr(name, data)
    with zipfile.ZipFile(archive) as packed:
        if packed.testzip() or set(packed.namelist()) != set(files):
            raise SystemExit("Windows ZIP 校验失败。")
    build("MiTVCast.Setup", "-p:PackageZip=" + str(archive))
    setup = work / f"MiTVCast-Setup-{number}.exe"
    shutil.copyfile(ROOT / "Windows/MiTVCast.Setup/bin/Release/net48/MiTVCast.Setup.exe", setup)
    if archive.read_bytes() not in setup.read_bytes():
        raise SystemExit("安装程序没有嵌入本次构建的 ZIP。")
    subprocess.run([str(ROOT / "scripts/swift.sh"), "scripts/SignWindows.swift", str(archive)], check=True)
    for path in (setup, archive, archive.with_suffix(".zip.sig")):
        target = DIST / path.name
        path.replace(target)
        print(hashlib.sha256(target.read_bytes()).hexdigest(), target)


if __name__ == "__main__":
    DIST.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=DIST) as folder:
        package(Path(folder))
