# ApkViewer

在 Windows 上双击 APK，即可在小窗口里查看应用信息和签名证书，也可以通过 ADB 将它安装到指定的手机或模拟器。[查看各版本的改动并下载 ApkViewer.exe](release/README.md)。

![ApkViewer 1.0.1 显示微信 APK 的版本和签名证书，右侧安装日志显示安装成功](docs/images/apkviewer-1.0.1.png)

## 打开并查看 APK

首次使用时，右键任意 APK，选择「打开方式」→「选择其他应用」，浏览并选中 `ApkViewer.exe`，再选择「始终」。以后双击 APK 就会打开查看器。也可以直接运行程序，点击「打开 APK…」或将文件拖入窗口。

- **应用信息**包括应用名、包名、版本名（`versionName`）、版本号（`versionCode`），以及最低和目标 Android API 级别。
- 应用名左侧显示 APK 声明的图标，支持位图、常见矢量图标，以及由前景和背景合成的自适应图标。缺少图标或无法解码时显示陶土色 Android 机器人。
- 点击左侧签名证书下方的 **查看完整 Manifest** 可打开 APK 中打包的 `AndroidManifest.xml`。窗口支持滚动浏览，按 Ctrl+A、Ctrl+C 可以复制全部 XML。
- **签名证书**显示校验结果、签名方案（如 v2、v3）、证书持有者和 SHA-256 指纹。点击「详情」可查看 `apksigner` 的完整输出，包括其他签名者、SHA-1 指纹或校验失败的原因。

## 安装到设备

1. 在手机上开启 USB 调试，连接电脑并允许调试。已通过无线 ADB 连接的设备和正在运行的模拟器也可以使用。
2. 点击「刷新」。在线设备会显示型号、设备自身的 Android API 级别和序列号。只有一台在线设备时会自动选中，有多台时可在「目标设备」中选择。API 读取失败会显示「API 未知」，仍可选择设备安装。
3. 按需勾选「覆盖安装并允许降级（-r -d）」，然后点击「安装到设备」。

| 复选框 | 实际执行的命令 |
| --- | --- |
| 未勾选（默认） | `adb -s <设备序列号> install "<APK 路径>"` |
| 已勾选 | `adb -s <设备序列号> install -r -d "<APK 路径>"` |

`-r` 请求覆盖安装并保留原有数据，`-d` 请求允许降低版本号。Android 会限制降级，普通发布版应用通常无法直接降级。查看器每次安装一个 APK，拆分包的单个片段可能因缺少其他片段而安装失败。

安装过程中，窗口会显示执行的命令并持续追加 ADB 输出。结束后会显示「安装成功」或「安装失败」，可以直接从日志中复制错误信息。

## 技术栈与运行环境

桌面程序使用 **C#、WPF 和 .NET Framework 4.8**，运行于 Windows 10 或 11。XAML 定义窗口布局，C# 负责文件打开、设备选择和安装交互。程序在后台调用本机的 Android 官方工具，并读取它们的输出。

| 功能 | 使用的工具 |
| --- | --- |
| 读取应用名、包名和版本 | Android SDK Build-Tools 中的 `aapt2.exe`（也支持 `aapt.exe`），执行 `dump badging` |
| 显示应用图标 | 从 APK 读取图标资源。XML 图标使用 AAPT2 和 apkanalyzer 解析。在 64 位 Windows 上，程序自带的 [dwebp 1.6.0](https://developers.google.com/speed/webp/download) 可解码系统图像组件无法读取的 WebP（[许可证](third_party/libwebp/COPYING)、[专利声明](third_party/libwebp/PATENTS)）。 |
| 查看完整 Manifest | Java 运行 Android SDK Command-line Tools 中的 `apkanalyzer manifest print` |
| 校验签名并读取证书 | Java 运行 Build-Tools 中的 `lib\apksigner.jar`，执行 `verify --verbose --print-certs` |
| 查看设备和安装 APK | Android SDK Platform-Tools 中的 `adb.exe`，执行 `devices -l`、按序列号查询 `shell getprop ro.build.version.sdk` 和 `install` |

程序启动时会查找工具。可将 `ANDROID_HOME` 指向 SDK 根目录，将 `JAVA_HOME` 指向与 Build-Tools 兼容的 Java 安装目录。程序也识别 `ANDROID_SDK_ROOT`、`%LOCALAPPDATA%\Android\Sdk`、程序目录或 `PATH` 中的 Android 工具，以及 `PATH` 中的 Java 或 Android Studio 自带的 `jbr`。修改环境变量后，重新打开查看器即可。

## 源码分布

| 文件 | 主要职责 |
| --- | --- |
| [MainWindow.xaml](MainWindow.xaml) | 窗口布局和样式，包含应用信息、签名证书、设备选择、安装按钮和日志区。 |
| [Program.cs](Program.cs) | 程序入口和窗口交互。`LoadApk()` 打开文件并发起信息读取和签名校验，`RefreshDevices()` 刷新设备，`Install()` 根据复选框组装参数并更新日志和结果。 |
| [AndroidTools.cs](AndroidTools.cs) | `AndroidTools` 查找本机工具，`Command` 启动进程并读取输出，`PackageInfo`、`Signature` 和 `Device` 分别解析应用信息、证书和设备列表。 |
| [ApkIcon.cs](ApkIcon.cs) | 解析图标引用，选择 APK 内的资源，解码位图并绘制矢量及自适应图标。 |
| [build.ps1](build.ps1) | PowerShell 构建脚本，调用系统自带的 .NET Framework C# 编译器生成 EXE。 |
| [ApkViewer.ico](ApkViewer.ico)、[app.manifest](app.manifest) | 程序图标和 Windows 应用清单。 |

## 从源码构建

在项目根目录运行以下命令。

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

默认产物为 `release/<版本号>/ApkViewer.exe`。窗口布局、图标和应用清单嵌入 EXE，运行时使用本机的 Android 工具和 Java。

发布新版时，在 [app.manifest](app.manifest) 中更新 `assemblyIdentity` 的四段版本号，然后运行构建脚本。例如，`1.2.3.0` 会生成 `release/1.2.3/ApkViewer.exe`。Windows 文件属性中的文件版本为 `1.2.3.0`，产品版本为 `1.2.3`。当第四段大于零时，产品版本和目录名也保留第四段。

在[版本更新记录](release/README.md)顶部添加同一版本的改动和下载链接，将更新记录、新版本目录和对应源码一并提交到 Git。

Android 机器人图标改编自 Google 创作并分享的作品，依照 [Creative Commons 署名 3.0 许可协议](https://creativecommons.org/licenses/by/3.0/) 使用。

