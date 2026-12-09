using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ApkViewer
{
    internal sealed class AndroidTools
    {
        public readonly string Adb;
        public readonly string Aapt;
        public readonly string Java;
        public readonly string SignerJar;
        private readonly string analyzerJar;

        public AndroidTools()
        {
            var local = AppDomain.CurrentDomain.BaseDirectory;
            var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Select(s => s.Trim().Trim('"')).Where(s => Path.IsPathRooted(s)).ToArray();
            var roots = new List<string>();
            roots.AddRange(new[] { Environment.GetEnvironmentVariable("ANDROID_HOME"),
                Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Android\Sdk") });
            foreach (string dir in path.Where(d => File.Exists(Path.Combine(d, "adb.exe"))))
            {
                var parent = Directory.GetParent(dir);
                if (parent != null) roots.Add(parent.FullName);
            }
            roots = roots.Where(s => !String.IsNullOrWhiteSpace(s) && Directory.Exists(s)).Distinct().ToList();
            var build = new List<string> { local };
            foreach (string root in roots)
            {
                string dir = Path.Combine(root, "build-tools");
                if (!Directory.Exists(dir)) continue;
                build.AddRange(Directory.GetDirectories(dir).OrderByDescending(d => BuildVersion(d))
                    .ThenBy(d => Path.GetFileName(d).Contains("-")));
            }
            build.AddRange(path);
            Aapt = Find(build, "aapt2.exe") ?? Find(build, "aapt.exe");
            SignerJar = Find(build, @"lib\apksigner.jar") ?? Find(build, "apksigner.jar");
            Adb = Find(new[] { local }.Concat(path).Concat(roots.Select(r => Path.Combine(r, "platform-tools"))), "adb.exe");
            var javaDirs = new List<string>();
            string javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
            if (!String.IsNullOrWhiteSpace(javaHome)) javaDirs.Add(Path.Combine(javaHome, "bin"));
            javaDirs.AddRange(path);
            javaDirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Android\Android Studio\jbr\bin"));
            Java = Find(javaDirs, "java.exe");
            var commandTools = new List<string>();
            foreach (string root in roots)
            {
                string dir = Path.Combine(root, "cmdline-tools");
                if (!Directory.Exists(dir)) continue;
                commandTools.Add(Path.Combine(dir, "latest"));
                commandTools.AddRange(Directory.GetDirectories(dir).OrderByDescending(BuildVersion));
            }
            commandTools.AddRange(path.Where(d => File.Exists(Path.Combine(d, "apkanalyzer.bat")))
                .Select(d => Path.GetFullPath(Path.Combine(d, ".."))));
            analyzerJar = Find(commandTools, @"lib\apkanalyzer-classpath.jar");
        }

        public Task<string> ReadManifest(string apk, CancellationToken token)
        {
            return ReadXml(apk, "AndroidManifest.xml", token);
        }

        public async Task<string> ReadXml(string apk, string entry, CancellationToken token)
        {
            if (analyzerJar == null)
                throw new FileNotFoundException("未找到 apkanalyzer。请在 Android SDK Manager 中安装 Android SDK Command-line Tools，并检查 ANDROID_HOME 或 PATH。");
            if (Java == null)
                throw new FileNotFoundException("读取 APK 内的 XML 需要 Java。请检查 JAVA_HOME 或 PATH。");
            string toolsDir = Directory.GetParent(Path.GetDirectoryName(analyzerJar)).FullName;
            var args = new[] { "-Dfile.encoding=UTF-8", "-Dstdout.encoding=UTF-8", "-Dstderr.encoding=UTF-8",
                "-Dcom.android.sdklib.toolsdir=" + toolsDir, "-classpath", analyzerJar, "com.android.tools.apk.analyzer.ApkAnalyzerCli" };
            var command = entry == "AndroidManifest.xml" ? new[] { "manifest", "print", apk }
                : new[] { "resources", "xml", "--file", entry, apk };
            var result = await Command.Run(Java, args.Concat(command).ToArray(), token);
            if (result.Code != 0 || String.IsNullOrWhiteSpace(result.Output))
                throw new InvalidDataException("无法读取 APK 中的 " + entry + "。\n" + result.Detail);
            return result.Output;
        }

        private static Version BuildVersion(string dir)
        {
            Version v;
            return Version.TryParse(Path.GetFileName(dir).Split('-')[0], out v) ? v : new Version(0, 0);
        }

        private static string Find(IEnumerable<string> dirs, string name)
        {
            return dirs.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
        }
    }

    internal sealed class CommandResult
    {
        public int Code;
        public string Output;
        public string Error;
        public string Detail { get { return (Output + "\n" + Error).Trim(); } }
    }

    internal static class Command
    {
        // Windows argv quoting. The process is started directly, without a command shell.
        public static string Quote(string value)
        {
            if (value.Length > 0 && !value.Any(c => Char.IsWhiteSpace(c) || c == '"')) return value;
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2 + 1);
                else result.Append('\\', slashes);
                slashes = 0;
                result.Append(c);
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        public static Task<CommandResult> Run(string exe, string[] args, CancellationToken token,
            Action<string> onLine = null, Action<string> consumeOutput = null)
        {
            return Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var info = new ProcessStartInfo(exe, String.Join(" ", args.Select(Quote))) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                using (var p = new Process { StartInfo = info })
                {
                    var stdout = new StringBuilder();
                    var stderr = new StringBuilder();
                    p.OutputDataReceived += (s, e) => {
                        if (consumeOutput == null) Append(stdout, e.Data, onLine);
                        else if (e.Data != null) consumeOutput(e.Data);
                    };
                    p.ErrorDataReceived += (s, e) => Append(stderr, e.Data, onLine);
                    p.Start();
                    using (token.Register(() => {
                        try { if (!p.HasExited) p.Kill(); }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    }))
                    {
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        p.WaitForExit();
                        token.ThrowIfCancellationRequested();
                        return new CommandResult { Code = p.ExitCode, Output = stdout.ToString(), Error = stderr.ToString() };
                    }
                }
            }, token);
        }

        private static void Append(StringBuilder buffer, string line, Action<string> onLine)
        {
            if (line == null) return;
            buffer.AppendLine(line);
            if (onLine != null && line.Length > 0) onLine(line);
        }
    }

    internal sealed class PackageInfo
    {
        public string Name, Package, VersionName, VersionCode, MinSdk, TargetSdk;

        public static PackageInfo Read(string text)
        {
            var package = Regex.Match(text, @"(?m)^package:[^\r\n]*").Value;
            var labels = Regex.Matches(text, @"(?m)^application-label(?:-([^:]+))?:'([^\r\n]*)'\r?$")
                .Cast<Match>().ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.OrdinalIgnoreCase);
            var name = new[] {"zh-CN", "zh-Hans-CN", "zh-Hans", "zh", "", "en"}.SelectMany(k => labels[k])
                .Concat(labels.SelectMany(g => g)).FirstOrDefault(v => !String.IsNullOrWhiteSpace(v));
            var result = new PackageInfo { Name = name, Package = Attr(package, "name"),
                VersionName = Attr(package, "versionName"), VersionCode = Attr(package, "versionCode"),
                MinSdk = Regex.Match(text, @"(?m)^(?:minSdkVersion|sdkVersion):'([^']*)'").Groups[1].Value,
                TargetSdk = Regex.Match(text, @"(?m)^targetSdkVersion:'([^']*)'").Groups[1].Value };
            if (String.IsNullOrEmpty(result.Package)) throw new InvalidDataException("未能读取 APK 包名。");
            if (String.IsNullOrEmpty(result.Name)) result.Name = result.Package;
            string major = Attr(package, "versionCodeMajor");
            uint low, high;
            if (UInt32.TryParse(result.VersionCode, out low) && UInt32.TryParse(major, out high))
                result.VersionCode = (((ulong)high << 32) | low).ToString();
            return result;
        }

        private static string Attr(string line, string key)
        {
            return Regex.Match(line, @"\s" + key + @"='(.*?)'(?=\s+\w+='|\s*$)").Groups[1].Value;
        }
    }

    internal sealed class Signature
    {
        public string Schemes, Subject, Fingerprint;
        public static Signature Read(string text)
        {
            var schemes = Regex.Matches(text, @"(?m)^Verified using (v[\d.]+) scheme[^\r\n]*: true\r?$")
                .Cast<Match>().Select(m => m.Groups[1].Value);
            // apksigner versions label signers differently. A source stamp has its own unrelated certificate.
            var certs = Regex.Matches(text, @"(?im)^(?!Source Stamp)([^\r\n:]*Signer[^\r\n:]*): certificate (DN|SHA-256 digest): (.+?)\r?$").Cast<Match>().ToList();
            Func<string, string> values = kind => String.Join("\n", certs
                .Where(m => String.Equals(m.Groups[2].Value, kind, StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Groups[3].Value).Distinct());
            return new Signature { Schemes = String.Join(" / ", schemes), Subject = values("DN"), Fingerprint = values("SHA-256 digest") };
        }
    }

    internal sealed class Device : INotifyPropertyChanged
    {
        public string Serial, State, Model;
        private string apiLevel = "读取中";
        public event PropertyChangedEventHandler PropertyChanged;
        public bool Ready { get { return State == "device"; } }
        public string DisplayName
        {
            get
            {
                if (!Ready)
                {
                    string status = State == "unauthorized" ? "请在手机上允许 USB 调试" : State == "offline" ? "离线" : State;
                    return Serial + "  ·  " + status;
                }
                string model = String.IsNullOrEmpty(Model) ? "" : Model.Replace('_', ' ') + "  ·  ";
                return model + "API " + apiLevel + "  ·  " + Serial;
            }
        }
        public override string ToString() { return DisplayName; }

        public async Task ReadApiLevel(string adb, CancellationToken token)
        {
            string value = "未知";
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var result = await Command.Run(adb, new[] { "-s", Serial, "shell", "getprop", "ro.build.version.sdk" }, timeout.Token);
                    int level;
                    if (result.Code == 0 && Int32.TryParse(result.Output.Trim(), out level) && level > 0)
                        value = level.ToString();
                }
                catch (OperationCanceledException) { if (token.IsCancellationRequested) return; }
                catch (Win32Exception) { } // ADB may have disappeared since enumeration.
            }
            apiLevel = value;
            var changed = PropertyChanged;
            if (changed != null) changed(this, new PropertyChangedEventArgs("DisplayName"));
        }

        public static List<Device> Read(string text)
        {
            return Regex.Matches(text, @"(?m)^(\S+)[ \t]+(device|offline|unauthorized|recovery|sideload|bootloader|authorizing|connecting|rescue|host)(?=[\s]|$)([^\r\n]*)")
                .Cast<Match>().Select(m => new Device { Serial = m.Groups[1].Value, State = m.Groups[2].Value,
                Model = Regex.Match(m.Groups[3].Value, @"\bmodel:(\S+)").Groups[1].Value }).ToList();
        }
    }
}
