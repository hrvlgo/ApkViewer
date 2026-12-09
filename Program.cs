using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

[assembly: AssemblyTitle("ApkViewer")]
[assembly: AssemblyProduct("ApkViewer")]
[assembly: AssemblyDescription("查看 Android 安装包信息并通过 ADB 安装")]

namespace ApkViewer
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                var app = new Application();
                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream("MainWindow.xaml"))
                {
                    var window = (Window)XamlReader.Load(stream);
                    using (var icon = assembly.GetManifestResourceStream("ApkViewer.ico"))
                    {
                        var decoder = new IconBitmapDecoder(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                        window.Icon = decoder.Frames.OrderByDescending(frame => frame.PixelWidth).First();
                    }
                    new Viewer(window, args.Length == 0 ? null : args[0]);
                    app.Run(window);
                }
            }
            catch (Exception e) { MessageBox.Show(e.GetBaseException().Message, "ApkViewer", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }

    internal sealed class Viewer
    {
        private readonly Window window;
        private readonly AndroidTools tools = new AndroidTools();
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private CancellationTokenSource fileRead;
        private readonly Button open, install, refresh, details, manifest;
        private readonly TextBox package, version, sdk, subject, fingerprint, log;
        private readonly TextBlock title, fileName, signatureState, installState, devicesHint;
        private readonly ComboBox devices;
        private readonly CheckBox flags;
        private readonly ProgressBar progress;
        private readonly Image appIcon;
        private readonly Border iconPlaceholder;
        private string apk, signatureDetail;
        private bool installing, refreshing, readable;
        private string deviceHint = "";
        private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(75, 101, 52));
        private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(159, 53, 37));
        private static readonly Brush Grey = new SolidColorBrush(Color.FromRgb(112, 102, 92));

        public Viewer(Window view, string initialPath)
        {
            window = view;
            appIcon = Get<Image>("AppIcon"); iconPlaceholder = Get<Border>("IconPlaceholder");
            open = Get<Button>("OpenButton"); install = Get<Button>("InstallButton");
            refresh = Get<Button>("RefreshButton"); details = Get<Button>("DetailsButton");
            manifest = Get<Button>("ManifestButton");
            package = Get<TextBox>("PackageValue"); version = Get<TextBox>("VersionValue"); sdk = Get<TextBox>("SdkValue");
            subject = Get<TextBox>("SubjectValue"); fingerprint = Get<TextBox>("HashValue"); log = Get<TextBox>("Log");
            title = Get<TextBlock>("AppName"); fileName = Get<TextBlock>("FileName"); signatureState = Get<TextBlock>("SignatureState");
            installState = Get<TextBlock>("InstallState"); devicesHint = Get<TextBlock>("DevicesHint");
            devices = Get<ComboBox>("Devices"); flags = Get<CheckBox>("InstallFlags"); progress = Get<ProgressBar>("Progress");
            window.Height = Math.Min(window.Height, SystemParameters.WorkArea.Height - 16);
            window.Width = Math.Min(window.Width, SystemParameters.WorkArea.Width - 16);
            window.SizeChanged += (s, e) => {
                if (e.WidthChanged) ArrangePanes(e.NewSize.Width);
            };
            window.Loaded += async (s, e) => {
                Task discovery = RefreshDevices();
                if (!String.IsNullOrWhiteSpace(initialPath)) await LoadApk(initialPath);
                await discovery;
            };
            open.Click += async (s, e) => {
                var dialog = new OpenFileDialog { Filter = "Android 安装包 (*.apk)|*.apk", CheckFileExists = true };
                if (dialog.ShowDialog(window) == true) await LoadApk(dialog.FileName);
            };
            refresh.Click += async (s, e) => await RefreshDevices();
            install.Click += async (s, e) => await Install();
            details.Click += (s, e) => ShowDocument("签名校验详情", token => Task.FromResult(signatureDetail), TextWrapping.Wrap);
            manifest.Click += (s, e) => {
                string path = apk;
                ShowDocument("AndroidManifest.xml · " + Path.GetFileName(path), token => tools.ReadManifest(path, token), TextWrapping.NoWrap);
            };
            devices.SelectionChanged += (s, e) => UpdateActions();
            window.PreviewDragOver += (s, e) => {
                e.Effects = !installing && DroppedApk(e) != null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
            };
            window.PreviewDrop += async (s, e) => {
                e.Handled = true; string path = DroppedApk(e); if (!installing && path != null) await LoadApk(path);
            };
            window.Closing += Closing;
            window.Closed += (s, e) => lifetime.Cancel();
            Status("待安装", Grey);
        }

        private T Get<T>(string name) where T : class { return (T)window.FindName(name); }
        private void ArrangePanes(double width)
        {
            bool narrow = width < 720;
            var layout = Get<Grid>("Layout");
            var installPane = Get<Border>("InstallPane");
            int span = narrow ? 2 : 1;
            Grid.SetColumnSpan(Get<Grid>("InfoPane"), span);
            Grid.SetColumnSpan(installPane, span);
            Grid.SetColumn(installPane, narrow ? 0 : 1);
            Grid.SetRow(installPane, narrow ? 1 : 0);
            var fill = new GridLength(1, GridUnitType.Star);
            layout.RowDefinitions[0].Height = narrow ? GridLength.Auto : fill;
            layout.RowDefinitions[1].Height = narrow ? fill : GridLength.Auto;
            layout.MinHeight = narrow ? 885 : 460;
            installPane.BorderThickness = narrow ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        }

        private static string Value(string text) { return String.IsNullOrWhiteSpace(text) ? "未声明" : text; }
        private static string DroppedApk(DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            return files != null && files.Length == 1 && String.Equals(Path.GetExtension(files[0]), ".apk", StringComparison.OrdinalIgnoreCase)
                ? files[0] : null;
        }

        private void Closing(object sender, CancelEventArgs e)
        {
            if (installing && MessageBox.Show(window, "安装还在进行。现在关闭会中断 ADB 连接，设备上的安装结果可能无法确认。仍要关闭吗？",
                "正在安装", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                e.Cancel = true;
        }

        private async Task LoadApk(string path)
        {
            if (fileRead != null) fileRead.Cancel();
            var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            fileRead = read;
            var token = read.Token;
            apk = null; readable = false; signatureDetail = null; details.IsEnabled = manifest.IsEnabled = false;
            appIcon.Source = null; appIcon.Visibility = Visibility.Collapsed; iconPlaceholder.Visibility = Visibility.Visible;
            package.Text = version.Text = sdk.Text = subject.Text = fingerprint.Text = "—";
            subject.ToolTip = fingerprint.ToolTip = null;
            title.Text = "正在读取…"; title.ToolTip = null;
            fileName.Text = path; fileName.ToolTip = path;
            signatureState.Text = ""; log.Clear(); Status("待安装", Grey); UpdateActions();
            try
            {
                path = Path.GetFullPath(path);
                if (!String.Equals(Path.GetExtension(path), ".apk", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请选择扩展名为 .apk 的文件。");
                var file = new FileInfo(path);
                if (!file.Exists) throw new FileNotFoundException("找不到 APK 文件。", path);
                apk = path;
                manifest.IsEnabled = true;
                var size = file.Length < 1048576 ? (file.Length / 1024.0).ToString("0.#") + " KB"
                    : (file.Length / 1048576.0).ToString("0.#") + " MB";
                fileName.Text = file.Name + "  ·  " + size; fileName.ToolTip = path;
                window.Title = "ApkViewer · " + file.Name;
                await Task.WhenAll(ReadInfo(path, token), Verify(path, token));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) { title.Text = "无法打开 APK"; AddLog(ex.Message); }
            }
            finally
            {
                if (fileRead == read) fileRead = null;
                read.Dispose();
            }
        }

        private async Task ReadInfo(string path, CancellationToken token)
        {
            try
            {
                if (tools.Aapt == null)
                {
                    readable = true; // ADB installation does not depend on Build Tools.
                    throw new FileNotFoundException("未找到 aapt2。请安装 Android SDK Build-Tools，并配置 ANDROID_HOME。");
                }
                var result = await Command.Run(tools.Aapt, new[] { "dump", "badging", path }, token);
                token.ThrowIfCancellationRequested();
                if (result.Code != 0) throw new InvalidDataException("读取 APK 失败。\n" + result.Detail);
                var info = PackageInfo.Read(result.Output);
                title.Text = info.Name; title.ToolTip = info.Name; package.Text = info.Package;
                version.Text = Value(info.VersionName) + "  (versionCode " + Value(info.VersionCode) + ")";
                sdk.Text = "最低 API " + Value(info.MinSdk) + "   /   目标 API " + Value(info.TargetSdk);
                readable = true;
                UpdateActions();
                var image = await ApkIcon.Load(path, result.Output, tools, token);
                if (image != null && !token.IsCancellationRequested)
                {
                    appIcon.Source = image;
                    appIcon.Visibility = Visibility.Visible;
                    iconPlaceholder.Visibility = Visibility.Collapsed;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { if (!token.IsCancellationRequested) { title.Text = "无法读取应用信息"; AddLog(ex.Message); } }
            if (!token.IsCancellationRequested) UpdateActions();
        }

        private async Task Verify(string path, CancellationToken token)
        {
            signatureState.Text = "校验中…"; signatureState.Foreground = Grey;
            try
            {
                if (tools.SignerJar == null || tools.Java == null)
                    throw new FileNotFoundException("需要 Android SDK Build-Tools 中的 apksigner.jar 和 Java。请检查 ANDROID_HOME、JAVA_HOME 或 PATH。");
                var result = await Command.Run(tools.Java, new[] { "-Dfile.encoding=UTF-8", "-Dstdout.encoding=UTF-8", "-Dstderr.encoding=UTF-8",
                    "-jar", tools.SignerJar, "verify", "--verbose", "--print-certs", path }, token);
                token.ThrowIfCancellationRequested();
                signatureDetail = result.Detail;
                if (result.Code != 0)
                {
                    signatureState.Text = "校验失败 · 查看详情"; signatureState.Foreground = Red;
                }
                else
                {
                    var cert = Signature.Read(result.Output);
                    signatureState.Text = "✓ 已验证 · " + cert.Schemes; signatureState.Foreground = Green;
                    subject.ToolTip = cert.Subject;
                    string[] subjects = cert.Subject.Split('\n');
                    subject.Text = Value(subjects[0]) + (subjects.Length > 1 ? "  …" : "");
                    fingerprint.Text = String.IsNullOrWhiteSpace(cert.Fingerprint) ? "见详情" : cert.Fingerprint.Split('\n')[0];
                    fingerprint.ToolTip = cert.Fingerprint;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                signatureState.Text = "无法校验 · 查看详情"; signatureState.Foreground = Red; signatureDetail = ex.Message;
            }
            details.IsEnabled = true;
        }

        private void ShowDocument(string caption, Func<CancellationToken, Task<string>> load, TextWrapping wrap)
        {
            var box = new TextBox { Text = "正在读取…", IsReadOnly = true, AcceptsReturn = true, TextWrapping = wrap,
                Margin = new Thickness(12), Padding = new Thickness(10), FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                FontSize = 14, Foreground = window.Foreground, BorderBrush = (Brush)window.FindResource("Rule"),
                HorizontalScrollBarVisibility = wrap == TextWrapping.NoWrap ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            System.Windows.Automation.AutomationProperties.SetName(box, caption);
            var dialog = new Window { Owner = window, Title = caption, Background = window.Background, Content = box,
                Width = Math.Min(820, SystemParameters.WorkArea.Width), Height = Math.Min(560, SystemParameters.WorkArea.Height),
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            using (var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                var token = read.Token;
                dialog.Loaded += async (s, e) => {
                    try
                    {
                        string text = await load(token);
                        if (!token.IsCancellationRequested) box.Text = text;
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { if (!token.IsCancellationRequested) box.Text = ex.Message; }
                };
                dialog.Closed += (s, e) => read.Cancel();
                dialog.ShowDialog();
            }
        }

        private async Task RefreshDevices()
        {
            if (installing || refreshing) return;
            var previous = devices.SelectedItem as Device;
            var online = new List<Device>();
            refreshing = true; deviceHint = "正在查找设备…"; devices.ItemsSource = null; UpdateActions();
            try
            {
                if (tools.Adb == null) throw new FileNotFoundException("未找到 adb.exe。请安装 Android SDK Platform-Tools，并配置 PATH 或 ANDROID_HOME。");
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    var result = await Command.Run(tools.Adb, new[] {"devices", "-l"}, timeout.Token);
                    if (result.Code != 0) throw new IOException(result.Detail);
                    var list = Device.Read(result.Output);
                    deviceHint = list.Count == 0 ? "未发现设备，请连接后刷新" : "请选择目标设备";
                    devices.ItemsSource = list;
                    var chosen = previous == null ? null : list.FirstOrDefault(d => d.Serial == previous.Serial);
                    online = list.Where(d => d.Ready).ToList();
                    if (chosen == null && online.Count == 1) chosen = online[0];
                    if (chosen == null && list.Count == 1) chosen = list[0];
                    devices.SelectedItem = chosen;
                }
            }
            catch (OperationCanceledException) { deviceHint = "查找超时，请刷新重试"; }
            catch (Exception ex) { deviceHint = tools.Adb == null ? "未找到 ADB" : "读取设备失败"; AddLog(ex.Message); }
            finally { refreshing = false; UpdateActions(); }
            await Task.WhenAll(online.Select(d => d.ReadApiLevel(tools.Adb, lifetime.Token)));
        }

        private void UpdateActions()
        {
            var device = devices.SelectedItem as Device;
            open.IsEnabled = !installing; flags.IsEnabled = !installing;
            devices.IsEnabled = !installing && !refreshing && devices.Items.Count > 0;
            refresh.IsEnabled = !installing && !refreshing;
            devicesHint.Text = deviceHint; devicesHint.Visibility = device == null ? Visibility.Visible : Visibility.Collapsed;
            install.IsEnabled = !installing && !refreshing && readable && apk != null && device != null && device.Ready;
        }

        private async Task Install()
        {
            var device = devices.SelectedItem as Device;
            if (!install.IsEnabled || device == null) return;
            installing = true; UpdateActions(); Status("正在安装…", Green);
            progress.Visibility = Visibility.Visible; progress.IsIndeterminate = true; log.Clear();
            var args = new List<string> { "-s", device.Serial, "install" };
            if (flags.IsChecked == true) args.AddRange(new[] { "-r", "-d" });
            args.Add(apk);
            AddLog("adb " + String.Join(" ", args.Select(Command.Quote)));
            try
            {
                var result = await Command.Run(tools.Adb, args.ToArray(), lifetime.Token, line =>
                {
                    if (!window.Dispatcher.HasShutdownStarted)
                        window.Dispatcher.BeginInvoke(new Action(() => AddLog(line)));
                });
                // Some older adb versions print Failure while exiting with code zero.
                bool success = result.Code == 0 && Regex.IsMatch(result.Detail, @"(?m)^\s*Success\s*$")
                    && !Regex.IsMatch(result.Detail, @"(?im)^\s*(Failure|adb:\s*(failed|error))\b");
                string message = success ? "安装成功" : "安装失败";
                Status(message, success ? Green : Red);
                AddLog(message + (result.Code == 0 ? "。" : "（ADB 退出码 " + result.Code + "）。"));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Status("安装失败", Red); AddLog(ex.Message); }
            finally
            {
                installing = false; progress.IsIndeterminate = false; progress.Visibility = Visibility.Hidden; UpdateActions();
            }
        }

        private void Status(string value, Brush color) { installState.Text = value; installState.Foreground = color; }
        private void AddLog(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return;
            log.AppendText((log.Text.Length == 0 ? "" : Environment.NewLine) + value.TrimEnd());
            log.ScrollToEnd();
        }
    }
}
