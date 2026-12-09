# ApkViewer 版本更新记录

## 1.0.0

首个随源码一起分发的 Windows 版本，适用于 Windows 10 或 11，需要 .NET Framework 4.8。[下载 ApkViewer 1.0.0](1.0.0/ApkViewer.exe?raw=1)

- 打开或拖入 APK，可查看应用图标、包名、版本名、版本号及最低和目标 Android API 级别。
- 可查看完整的 AndroidManifest.xml，校验签名，并查看签名方案、证书持有者及 SHA-256 指纹。
- 可选择已连接的手机或模拟器，通过 ADB 安装 APK，并在窗口中查看安装日志。
- EXE 内嵌 libwebp 1.6.0 的解码器，可在 64 位 Windows 上读取 WebP 应用图标。
- 构建脚本将版本号写入 EXE 的文件属性，并将产物保存到对应的版本目录。
