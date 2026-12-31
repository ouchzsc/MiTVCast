# MiTVCast 远程桌面

Mac 端使用 Moonlight 客户端核心。Windows 安装器附带独立的 Sunshine MSI，桌面共享仅在本机同意后设置。没有向局域网投屏协议添加桌面授权、命令执行或安装服务的指令。

MiTVCast 1.8.2 的 Mac 客户端与 Moonlight 核心库静态链接。此版本的 Mac 客户端组合程序按 [GNU GPL 第 3 版](COPYING) 分发，不提供担保。此说明仅涉及该组合程序。独立分发的工具、Windows 组件和电视端保持各自的许可条件。

## 组件和来源

| 组件 | 版本及源代码 | 许可证 |
| --- | --- | --- |
| Moonlight Common C | [44e770af](https://github.com/moonlight-stream/moonlight-common-c/tree/44e770af3c04c440bca21856785bde3e936bf163) | GPL-3.0 |
| ENet | [dc2b340a](https://github.com/cgutman/enet/tree/dc2b340ad5014bdda041b331a118410569475e04) | MIT |
| NanoRS | [5c1685d9](https://github.com/sleepybishop/nanors/tree/5c1685d972b1b8c9d1d11891d13b446b38d37415) | MIT |
| OpenSSL | [3.6.5](https://github.com/openssl/openssl/releases/tag/openssl-3.6.5) | Apache-2.0 |
| curl | [8.24.0](https://curl.se/download/curl-8.24.0.tar.xz) | curl |
| Opus | [1.6.1](https://downloads.xiph.org/releases/opus/opus-1.6.1.tar.gz) | 见上游 COPYING |
| Sunshine | [v2026.914.233613](https://github.com/SunshineStream/Sunshine/tree/v2026.914.233613) | GPL-3.0 |

[Mac 构建脚本](../scripts/build-desktop.sh)下载并核对依赖。完整版 Mac 应用将许可证合并到 `Contents/Resources/FFmpeg-license.txt`，以兼容 1.8.1 更新器的固定文件清单。无 FFmpeg 的本机构建使用 `Desktop-licenses.txt`。[Windows 构建脚本](../scripts/build-windows.ps1)通过 `-WithAudio` 下载并校验官方 MSI。

[v1.8.2 源码](https://github.com/ouchzsc/MiTVCast/tree/v1.8.2)包含客户端、Windows 主程序、原生桥接、构建和安装脚本。发布页附有桌面依赖源代码。构建使用 [imageio-ffmpeg 0.6.0](https://github.com/imageio/imageio-ffmpeg/tree/v0.6.0) 中的独立 FFmpeg 7.1 工具，参见 [FFmpeg 7.1 源码](https://ffmpeg.org/releases/ffmpeg-7.1.tar.xz)。
