# MiTVCast

把电脑上的本地视频投到同一局域网的小米电视。支持 Windows 10 / 11 x64 和 macOS 14 及以上。电视可以使用 MiTVCast 接收端（Android 6.0 及以上），也可以使用自带的 DLNA。

## Windows

解压 `dist\MiTVCast-win-x64.zip` 后双击 `MiTVCast.exe`。在构建电脑上也可以直接打开 `dist\MiTVCast-win-x64\MiTVCast.exe`。保留同目录下的配置文件和 `ffmpeg.exe`。运行需要 .NET Framework 4.8 或更高版本，无需安装开发用的 SDK。

1. 让电视和电脑连接同一个受信任的局域网，在电视上打开 MiTVCast 或开启 DLNA。右侧优先选用「MiTVCast 电视端」，其次是「小米原生 DLNA」。可按 Ctrl+R 重新搜索，或点「＋」输入接收端显示的 IPv4 地址和可选端口。
2. 拖入本地视频，或按 Ctrl+O 选片。完整包内的 `sample.mp4` 是 5 秒 H.264 静音测试片。仅选片不会切换电视上的节目。
3. 确认电视可用后点「开始投屏」或按回车。若 Windows 防火墙提示，请仅在受信任的专用网络上允许 MiTVCast 接收入站连接。
4. 按空格暂停或继续，拖动进度条跳转，点「停止投屏」结束。投屏期间保持程序运行。音频兼容模式的跳转会重新开流。

如果想直接用遥控器选片，电视上需要打开 MiTVCast TV 1.1 或更高版本。点击 Windows 窗口顶部的「共享目录」，选择文件夹并确认。详见[在电视上浏览电脑的视频目录](#在电视上浏览电脑的视频目录)。

### 从源码构建 Windows 版

在 Windows 安装 .NET SDK 6.0 或更高版本，在项目根目录打开 PowerShell。首次构建可能需要通过 NuGet 还原 .NET Framework 4.8 引用程序集。Windows 代码在 `Windows/`，使用 C# 和 WPF。

```powershell
# 完整便携包，含预览、音频兼容、静音样片
.\scripts\build-windows.ps1 -WithAudio

# 在本机验证窗口、WebSocket、目录共享、DLNA、文件传输与实时转码
.\scripts\build-windows.ps1 -WithAudio -Test

# 额外搜索局域网设备并查询状态，不发送播放命令
.\scripts\build-windows.ps1 -WithAudio -Discover

# 仅原片直传，输出 dist\MiTVCast-win-x64-direct.zip
.\scripts\build-windows.ps1
```

`-WithAudio` 从 PyPI 下载 imageio-ffmpeg 0.6.0 的 Windows x64 包，核对 SHA-256 后提取 FFmpeg 7.1，并将许可说明放在程序旁边。缓存位于 `.build/windows-tools`。Windows 版选片时使用 FFmpeg 读取轨道信息、时长和预览图，电视请求兼容模式的视频时才开始实时转换。未包含 FFmpeg 的版本仍可直传，时长和进度取决于电视回报。Windows 构建未做代码签名。

## macOS

从 GitHub 克隆后，在项目根目录运行 `scripts/build.sh --with-audio` 生成带实时音频兼容功能的 `dist/MiTVCast.app`。应用使用 SwiftUI 编写，构建需要 Swift 6 工具链和 macOS SDK，详见[macOS 开发](#macos-开发)。

### 使用

1. 打开 `dist/MiTVCast.app`，保持电视开机，确保 Mac 和电视在同一局域网。首次启动如有提示，允许本地网络访问。
2. 在电视上打开 MiTVCast，看到「等待投屏」后，确认 Mac 右侧选中了这台电视和「MiTVCast 电视端」。没有安装接收端时，可以选择「小米原生 DLNA」。
3. 拖入一个视频，或按 ⌘O 选片。应用显示文件名和大小，能在 Mac 上解析的视频还会显示缩略图和时长。
4. 点「开始投屏」或按回车。投屏期间保持 Mac 联网、应用运行。用空格暂停或继续，拖动进度条跳转，点「停止投屏」结束。接收服务需要支持相应控制操作。

只选择文件不会发起投屏。应用不会自动播放下一个视频。如需 5 秒静音样片，运行 `scripts/swift.sh scripts/Sample.swift` 即可生成，脚本会输出样片的完整路径。

## 电视接收端

在电视上安装 `dist/MiTVCast-TV.apk` 并打开 MiTVCast。安装后可以关闭电视的 ADB 调试。日常投屏无需 ADB、账号或配对。自动搜索不到时，在电脑上点「附近的电视」旁的「＋」，输入电视等待界面显示的 IPv4 地址或包含端口的接收地址。

遥控器确认键可暂停和继续，原片支持定位时可用左右键快退或快进 10 秒。按返回键结束播放，在等待投屏界面按返回键退出接收。实时音频兼容模式请在电脑上拖动进度。

接收端只在电视上显示时接受控制。家庭网络中同一私有 IPv4 子网的设备都能发送播放指令或替换当前视频，请只在可信网络中打开。应用只控制 MiTVCast 内的播放器，不能操作系统或其他应用。

## 在电视上浏览电脑的视频目录

使用 Windows 或 macOS 版 1.3 和电视端 1.1 或更高版本。首次打开电视端后，在电脑端右侧选中对应电视，点窗口顶部的「共享目录」，选择一个文件夹并确认「共享此目录」。电视会自动进入列表。电脑保持唤醒且 MiTVCast 运行时，之后打开电视端会自动恢复列表。电脑端重启应用后也会记住目录和这台电视。

- 遥控器上下键选中项目，左右键翻页，确认键进入子目录或播放，菜单键刷新列表。也可将焦点移到右上角的「刷新目录」。
- 播完或按返回键时回到选中的视频。目录内按返回键回到上级。根目录按返回键回到等待投屏界面，按确认键再次打开列表。
- 电脑端点击顶部的文件夹名即可查看连接状态、更换目录或停止共享。停止共享会忘记该设置并结束从该目录发起的播放。普通单文件投屏仍可独立使用。

默认不共享目录。启用后，电脑只把选定目录内的子目录名、视频文件名、大小和临时编号按页发给选定的电视，不传绝对路径。隐藏项、快捷方式、符号链接和空文件会跳过。选片后才传输视频，沿用音频兼容设置。电视重装或清除数据后设备标识会变化，需重新选择目录。设备标识用于避免 IP 变化导致误连，局域网协议仍免配对、未加密。

Windows 只支持共享本地目录，会跳过目录联接、重解析点和离线文件。首次连接成功后才把目录、接收地址和设备标识保存在 `%LOCALAPPDATA%\MiTVCast\share.json`。关闭程序会断开连接并保留设置，点「停止共享」会清除设置。恢复时若目录已被替换，或接收端标识与记录不一致，程序不会发送目录内容。

## 声音断续时

在右侧打开「音频兼容」再开始投屏。应用读取 MP4、MOV、M4V 的轨道信息。对于 H.264 或 HEVC 视频，识别出第一条音轨为 AC-3 或 E-AC-3 时，会在转换工具可用的情况下默认打开这个选项。可以随时在投屏前关闭，恢复原片直传。

兼容模式在电视请求视频时才启动实时转码。它复制压缩视频，将第一条音轨实时转为 48 kHz 的 AAC-LC 双声道，封装成 MPEG-TS，开头最多预读约 12 秒，之后按播放速率读取。数据通过管道传输，不会在磁盘上生成整部影片的副本。停止投屏会关闭连接并终止转换。此模式不保留额外音轨或独立字幕，画面内嵌的字幕不受影响。

部分电视对实时流不回报有效进度，窗口会显示「约」和按播放时间估算的进度。在电脑上拖动进度会从目标时间附近的关键帧重新开流。若电视不支持 MPEG-TS 实时流，请关闭兼容模式或更换接收服务。

## 播放与排查

- **未发现设备**　按 Ctrl+R（Windows）或 ⌘R（Mac）重新搜索。检查电视的 DLNA 开关、Mac「系统设置 → 隐私与安全性 → 本地网络」权限，以及路由器是否开启了访客隔离或客户端隔离。VPN 也可能阻止组播。
- **能找到电视但视频没有开始**　检查系统防火墙是否允许 MiTVCast 在受信任的局域网接收入站连接。也可更换接收服务并试播样片。
- **部分视频没有画面或声音**　原片直传时，MP4、MOV、MKV 等容器中的编码、字幕和音轨支持取决于电视。建议先试 H.264 视频与 AAC 音频的 MP4。电脑无法生成缩略图时，电视仍可能正常播放。
- **关闭应用**　退出会中断后续文件读取。若还要立即停止电视端已缓存的内容，请先点「停止投屏」。

## 数据流

电脑用 mDNS / DNS-SD 发现 `_mitvcast._tcp` 服务，通过 WebSocket（默认端口 18765，路径 `/player`）收发播放指令和进度。电视端使用 Kotlin 和 Media3 ExoPlayer，仅加载来自指令发送方的本地视频地址，禁用 HTTP 重定向。DLNA 使用 SSDP 搜索 UPnP MediaRenderer，再从设备描述获取 AVTransport 服务。

电脑按 IP 合并同一台电视的服务。未投屏时优先使用 MiTVCast 电视端，其次是小米原生 DLNA。手动选择过接收服务后，刷新会保留该选择。若目标电视离线，应用不会自动改投另一台。

开始播放时，电脑只在对应网卡上开启临时 HTTP 端口。应用为所选文件生成随机路径，只响应所选电视 IP 对该路径的 GET 和 HEAD 请求。原片直传支持 Range 分段读取。电视会收到片名和本地播放地址，文件不会上传云端。两种投屏方式的控制和视频传输均为明文。停止播放会关闭临时 HTTP 服务，已开启的目录共享通过独立连接继续运行。

## macOS 开发

原片直传只需要系统框架。脚本优先使用独立 Command Line Tools，也可以显式设置 `DEVELOPER_DIR`。带 `--with-audio` 的本地构建使用 Python 3 和 pip 将 imageio-ffmpeg 0.6.0 安装在项目的 `.build/audio-tools` 下，随应用打包独立的 FFmpeg 可执行文件。直接运行 `scripts/build.sh` 可省去下载，应用会尝试使用 Homebrew 路径中的 FFmpeg 7 或更高版本。第三方工具及其许可信息保存在构建产物中，不提交到 Git。

```sh
# 本地构建、生成图标并进行临时签名
scripts/build.sh --with-audio
open dist/MiTVCast.app

# 自动测试仅使用离线数据和本机回环地址，指定工具路径以运行实时转码测试
export MITVCAST_FFMPEG="$PWD/dist/MiTVCast.app/Contents/Helpers/ffmpeg"
scripts/swift.sh test

# 只搜索局域网 DLNA 设备
scripts/check-tv.sh
```

## 构建和安装电视端

准备完整 JDK 17 或 21、Android SDK Platform 36 和 Build-Tools 35.0.0。在 Windows 上运行以下命令生成本地调试签名的 `dist\MiTVCast-TV.apk` 并校验签名。可选参数 `-Lint` 同时执行 Android Lint。脚本会查找 `JAVA_HOME` 和 `ANDROID_HOME`，也可用 `-JavaHome` 和 `-AndroidHome` 指定路径。

```powershell
.\scripts\build-tv.ps1
```

macOS 上可运行下方第一条命令构建。安装时可用 U 盘，或安装 Android SDK Platform-Tools 并在电视允许网络调试后使用 ADB。将示例地址替换为电视的 ADB 调试地址，首次连接时在电视上确认授权。

```sh
scripts/build-tv.sh
TV=192.168.1.100:5555
adb connect "$TV"
adb -s "$TV" install -r dist/MiTVCast-TV.apk
adb -s "$TV" shell am start -n local.mitvcast.tv/.MainActivity
adb disconnect "$TV"
```

可用 Android Studio 打开 `tv/`，或运行 `scripts/build-tv.sh :app:lintDebug` 检查电视端。更新安装需使用同一签名密钥。

## macOS DLNA 诊断

以下操作会在指定小米电视上实际播放 5 秒样片，并可能打断原有节目。将示例 IP 替换为搜索到的电视地址。此诊断命令仅匹配小米 hyperDLNA 服务。

```sh
scripts/swift.sh scripts/Sample.swift
scripts/check-tv.sh --play-sample 192.168.1.100
```

`Sources/CastCore` 实现设备发现、服务选择、播放状态、SOAP 控制和 HTTP 文件传输。`Sources/MiTVCast` 包含桌面窗口、文件预览与会话控制。当前构建为本机开发签名，未做分发公证。
