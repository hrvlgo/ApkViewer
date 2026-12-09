using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace ApkViewer
{
    // A fresh reader belongs to one APK. Drawings cross to the UI thread only after being frozen.
    internal sealed class ApkIcon
    {
        private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";
        private static readonly Rect Canvas = new Rect(0, 0, 108, 108);
        private readonly string apk;
        private readonly AndroidTools tools;
        private readonly ZipArchive archive;
        private readonly CancellationToken token;
        private readonly Dictionary<string, List<string>> resources = new Dictionary<string, List<string>>();
        private bool indexed;

        private ApkIcon(string apk, AndroidTools tools, ZipArchive archive, CancellationToken token)
        {
            this.apk = apk; this.tools = tools; this.archive = archive; this.token = token;
        }

        public static Task<ImageSource> Load(string apk, string badging, AndroidTools tools, CancellationToken token)
        {
            return Task.Run(async () => {
                try
                {
                    using (var archive = ZipFile.OpenRead(apk))
                    {
                        var reader = new ApkIcon(apk, tools, archive, token);
                        return await reader.Read(badging);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return null; } // Optional artwork must not invalidate the package information.
            }, token);
        }

        private async Task<ImageSource> Read(string badging)
        {
            var candidates = Regex.Matches(badging, @"(?m)^application-icon-(\d+):'([^\r\n]+)'\r?$")
                .Cast<Match>().OrderByDescending(m => Int32.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
                .Select(m => m.Groups[2].Value)
                .Concat(Regex.Matches(badging, @"(?m)^application:.*? icon='([^'\r\n]+)'").Cast<Match>().Select(m => m.Groups[1].Value))
                .Distinct().ToArray();
            var seen = new HashSet<string>();
            foreach (string file in candidates)
            {
                var image = await TryFile(file, seen);
                if (image != null) return image;
            }

            // Badging may list only the adaptive XML for every density. Try the same
            // resource's packaged alternatives, including legacy bitmaps, before giving up.
            if (candidates.Length > 0)
            {
                await IndexResources();
                var variants = resources.Values.FirstOrDefault(values => candidates.Any(values.Contains));
                if (variants != null)
                    foreach (string file in variants.Where(v => !v.StartsWith("@") && !v.StartsWith("#")))
                    {
                        var image = await TryFile(file, seen);
                        if (image != null) return image;
                    }
            }
            var manifest = XElement.Parse(await tools.ReadManifest(apk, token));
            var app = manifest.Element("application");
            if (app == null) return null;
            foreach (string key in new[] { "icon", "roundIcon" })
            {
                var reference = (string)app.Attribute(Android + key);
                if (reference == null) continue;
                await IndexResources();
                foreach (string file in Resolve(reference, 0))
                {
                    var image = await TryFile(file, seen);
                    if (image != null) return image;
                }
            }
            return null;
        }

        private async Task<ImageSource> TryFile(string path, HashSet<string> seen)
        {
            if (!seen.Add(path)) return null;
            try { return await ReadValue(path, 0); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; } // Another density or the round icon may still be readable.
        }

        private async Task IndexResources()
        {
            if (indexed) return;
            indexed = true;
            List<string> values = null;
            // Keep only drawable, mipmap and color values, never the full dump of a large APK.
            var header = new Regex(@"^    resource (0x[0-9a-fA-F]+) (?:[\w.]+:)?((?:drawable|mipmap|color)/\S+)");
            var entry = new Regex(@"^      \(([^)]*)\) (?:\(file\) (.+?)(?: type=\S+)?|([@#]\S+))\s*$");
            await Command.Run(tools.Aapt, new[] { "dump", "resources", apk }, token, consumeOutput: line => {
                if (line.StartsWith("    resource ", StringComparison.Ordinal))
                {
                    var match = header.Match(line);
                    values = null;
                    if (!match.Success) return;
                    values = new List<string>();
                    resources[match.Groups[1].Value] = resources[match.Groups[2].Value] = values;
                }
                else if (values != null)
                {
                    var match = entry.Match(line);
                    if (!match.Success) return;
                    string value = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
                    if (match.Groups[1].Value.Length == 0 || match.Groups[1].Value.StartsWith("anydpi")) values.Insert(0, value);
                    else values.Add(value);
                }
            });
        }

        private IEnumerable<string> Resolve(string value, int depth)
        {
            if (depth > 20 || String.IsNullOrEmpty(value)) yield break;
            if (!value.StartsWith("@")) { yield return value; yield break; }
            string key = value.StartsWith("@ref/") ? value.Substring(5) : value.Substring(1);
            List<string> values;
            if (resources.TryGetValue(key, out values))
                foreach (string candidate in values)
                    foreach (string resolved in Resolve(candidate, depth + 1)) yield return resolved;
        }

        private async Task<ImageSource> ReadValue(string value, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 20) throw new InvalidDataException("图标资源循环引用。");
            if (value.StartsWith("#"))
                return Draw(Canvas, dc => dc.DrawRectangle(ColorBrush(value), null, Canvas));
            if (value.StartsWith("@"))
            {
                foreach (string candidate in Resolve(value, 0))
                {
                    try { return await ReadValue(candidate, depth + 1); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { }
                }
                throw new InvalidDataException("无法解析图标引用。");
            }
            var entry = archive.GetEntry(value);
            if (entry == null) throw new FileNotFoundException("找不到图标资源。", value);
            using (var source = entry.Open())
            using (var data = new MemoryStream())
            {
                if (entry.Length > 32 * 1024 * 1024) throw new InvalidDataException("图标资源过大。");
                source.CopyTo(data);
                data.Position = 0;
                var bytes = data.GetBuffer();
                if (data.Length >= 4 && bytes[0] == 3 && bytes[1] == 0 && bytes[2] == 8 && bytes[3] == 0)
                {
                    await IndexResources();
                    var xml = XElement.Parse(await tools.ReadXml(apk, value, token));
                    return await Drawable(xml, depth + 1);
                }
                bool webp = data.Length >= 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF"
                    && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP";
                try { return DecodeBitmap(data); }
                catch (Exception) { if (!webp) throw; }
                return await DecodeWebP(data);
            }
        }

        private static BitmapImage DecodeBitmap(Stream source)
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 192;
            bitmap.StreamSource = source;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }

        private async Task<ImageSource> DecodeWebP(MemoryStream data)
        {
            token.ThrowIfCancellationRequested();
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ApkViewer-" + Guid.NewGuid().ToString("N"))).FullName;
            string decoder = Path.Combine(dir, "dwebp.exe"), input = Path.Combine(dir, "icon.webp"), output = Path.Combine(dir, "icon.png");
            try
            {
                using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("dwebp.exe"))
                using (var target = File.Create(decoder)) source.CopyTo(target);
                using (var image = File.Create(input)) data.WriteTo(image);
                var result = await Command.Run(decoder, new[] { "-quiet", "-resize", "192", "0", input, "-o", output }, token);
                if (result.Code != 0) throw new InvalidDataException(result.Detail);
                using (var png = File.OpenRead(output)) return DecodeBitmap(png);
            }
            finally
            {
                File.Delete(input); File.Delete(output); File.Delete(decoder); Directory.Delete(dir);
            }
        }

        private async Task<ImageSource> Drawable(XElement xml, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 20) throw new InvalidDataException("图标层级过深。");
            switch (xml.Name.LocalName)
            {
                case "adaptive-icon":
                    var background = await Layer(xml.Element("background"), depth);
                    var foreground = await Layer(xml.Element("foreground"), depth);
                    // Android shows the center 72 dp of the 108 dp artwork inside the launcher's mask.
                    var visible = new Rect(18, 18, 72, 72);
                    return Draw(visible, dc => {
                        dc.PushClip(new RectangleGeometry(visible, 16, 16));
                        dc.DrawImage(background, Canvas);
                        dc.DrawImage(foreground, Canvas);
                        dc.Pop();
                    });
                case "vector":
                    var viewport = new Rect(0, 0, Number(xml, "viewportWidth", 0), Number(xml, "viewportHeight", 0));
                    return Draw(viewport, dc => {
                        dc.PushOpacity(Number(xml, "alpha", 1));
                        DrawPaths(dc, xml);
                        dc.Pop();
                    });
                case "bitmap": return await ReadValue((string)xml.Attribute(Android + "src") ?? "", depth + 1);
                case "inset":
                    var child = await Layer(xml, depth);
                    double left = Inset(xml, "insetLeft"), top = Inset(xml, "insetTop");
                    var insetBounds = new Rect(left, top, Canvas.Width - left - Inset(xml, "insetRight"),
                        Canvas.Height - top - Inset(xml, "insetBottom"));
                    return Draw(Canvas, dc => dc.DrawImage(child, insetBounds));
                case "color": return await ReadValue(xml.Value.Trim(), depth + 1);
                case "shape":
                    var solid = xml.Element("solid");
                    if (solid != null && !xml.Elements().Any(e => e != solid))
                        return await ReadValue((string)solid.Attribute(Android + "color") ?? "", depth + 1);
                    break;
            }
            throw new NotSupportedException("不支持的图标资源：" + xml.Name.LocalName);
        }

        private Task<ImageSource> Layer(XElement layer, int depth)
        {
            if (layer == null) throw new InvalidDataException("自适应图标缺少图层。");
            string value = (string)layer.Attribute(Android + "drawable");
            return value != null ? ReadValue(value, depth + 1) : Drawable(layer.Elements().First(), depth + 1);
        }

        private static double Inset(XElement xml, string side)
        {
            string value = (string)xml.Attribute(Android + side) ?? (string)xml.Attribute(Android + "inset") ?? "0";
            if (value.EndsWith("%")) return Double.Parse(value.TrimEnd('%'), CultureInfo.InvariantCulture) * Canvas.Width / 100;
            return Double.Parse(Regex.Replace(value, @"(?:dip|dp|px)$", ""), CultureInfo.InvariantCulture);
        }

        private static DrawingImage Draw(Rect bounds, Action<DrawingContext> paint)
        {
            var group = new DrawingGroup();
            using (var dc = group.Open())
            {
                dc.PushClip(new RectangleGeometry(bounds));
                dc.DrawRectangle(Brushes.Transparent, null, bounds);
                paint(dc);
                dc.Pop();
            }
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        private static double Number(XElement xml, string name, double fallback)
        {
            string value = (string)xml.Attribute(Android + name);
            return value == null ? fallback : Double.Parse(value, CultureInfo.InvariantCulture);
        }

        private SolidColorBrush ColorBrush(string value)
        {
            if (value == null) return null;
            string color = Resolve(value, 0).FirstOrDefault(v => v.StartsWith("#"));
            if (color == null) throw new NotSupportedException("无法解析图标颜色。");
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        }

        private void DrawPaths(DrawingContext dc, XElement parent)
        {
            int clips = 0;
            foreach (var node in parent.Elements())
            {
                token.ThrowIfCancellationRequested();
                if (node.Name.LocalName == "group")
                {
                    double x = Number(node, "pivotX", 0), y = Number(node, "pivotY", 0);
                    var matrix = Matrix.Identity;
                    matrix.Translate(-x, -y);
                    matrix.Scale(Number(node, "scaleX", 1), Number(node, "scaleY", 1));
                    matrix.Rotate(Number(node, "rotation", 0));
                    matrix.Translate(x + Number(node, "translateX", 0), y + Number(node, "translateY", 0));
                    dc.PushTransform(new MatrixTransform(matrix));
                    DrawPaths(dc, node);
                    dc.Pop();
                    continue;
                }
                var data = (string)node.Attribute(Android + "pathData");
                if (data == null || node.HasElements) throw new NotSupportedException("不支持的矢量图层。");
                string rule = (string)node.Attribute(Android + "fillType");
                var geometry = Geometry.Parse((rule == "evenOdd" || rule == "1" ? "F0 " : "F1 ") + data);
                if (node.Name.LocalName == "clip-path") { dc.PushClip(geometry); clips++; continue; }
                var fill = ColorBrush((string)node.Attribute(Android + "fillColor"));
                if (fill != null) fill.Opacity = Number(node, "fillAlpha", 1);
                var stroke = ColorBrush((string)node.Attribute(Android + "strokeColor"));
                Pen pen = null;
                if (stroke != null)
                {
                    stroke.Opacity = Number(node, "strokeAlpha", 1);
                    pen = new Pen(stroke, Number(node, "strokeWidth", 0));
                    string cap = (string)node.Attribute(Android + "strokeLineCap");
                    pen.StartLineCap = pen.EndLineCap = cap == "round" || cap == "1" ? PenLineCap.Round :
                        cap == "square" || cap == "2" ? PenLineCap.Square : PenLineCap.Flat;
                    string join = (string)node.Attribute(Android + "strokeLineJoin");
                    pen.LineJoin = join == "round" || join == "1" ? PenLineJoin.Round :
                        join == "bevel" || join == "2" ? PenLineJoin.Bevel : PenLineJoin.Miter;
                }
                dc.DrawGeometry(fill, pen, geometry);
            }
            while (clips-- > 0) dc.Pop();
        }
    }
}
