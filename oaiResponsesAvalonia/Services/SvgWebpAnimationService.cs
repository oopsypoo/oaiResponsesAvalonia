using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using SkiaSharp;
using Svg.Skia;

namespace oaiResponsesAvalonia.Services;

/// <summary>
/// Renders a static SVG to in-memory PNG frame bytes, then delegates animated WebP encoding to ImageSharp.
/// </summary>
internal static class SvgWebpAnimationService
{
    private const int MaximumSvgCharacters = 2_000_000;

    public static byte[] RenderStaticPng(string svgMarkup, int width, int height) =>
        RenderStaticPng(svgMarkup, width, height, out _);

    public static byte[] RenderStaticPng(string svgMarkup, int width, int height, out string diagnosticPath)
    {
        using var diagnostics = new SvgRenderDiagnosticSession("svgpng", svgMarkup);
        diagnosticPath = diagnostics.DirectoryPath;
        try
        {
            if (string.IsNullOrWhiteSpace(svgMarkup) || svgMarkup.Length > MaximumSvgCharacters)
                throw new ArgumentException($"SVG markup must contain 1 to {MaximumSvgCharacters:N0} characters.", nameof(svgMarkup));
            if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 50_000_000)
                throw new ArgumentOutOfRangeException(nameof(width), "The output dimensions are invalid or exceed the 50-million pixel limit.");

            diagnostics.WriteLine($"Requested output: {width}x{height}; transparency enabled.");
            ValidateSvgDocument(svgMarkup);
            svgMarkup = RasterizeEmbeddedSvgImages(svgMarkup, 0, diagnostics);
            diagnostics.WriteMarkup("main-skia-input.svg", svgMarkup);
            using var svg = new SKSvg();
            using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(svgMarkup), writable: false);
            svg.Load(svgStream);
            SKPicture picture = svg.Picture ?? throw new InvalidDataException("The SVG renderer did not produce a drawing.");
            SKRect sourceBounds = picture.CullRect;
            diagnostics.WriteLine($"Main SVG loaded. CullRect: {sourceBounds}; picture size: {svg.Picture?.CullRect.Width}x{svg.Picture?.CullRect.Height}.");
            if (sourceBounds.Width <= 0 || sourceBounds.Height <= 0)
                throw new InvalidDataException("The SVG has no drawable area.");

            double fitScale = Math.Min(width / (double)sourceBounds.Width, height / (double)sourceBounds.Height);
            byte[] png = RenderPng(picture, sourceBounds, width, height, fitScale, 1d);
            diagnostics.WriteOutputPng("rendered.png", png);
            diagnostics.MarkSuccess("Static SVG render completed.");
            return png;
        }
        catch (Exception exception)
        {
            diagnostics.MarkFailure(exception);
            exception.Data["SvgDiagnosticPath"] = diagnostics.DirectoryPath;
            throw;
        }
    }

    public static byte[] Create(
        string svgMarkup,
        int width,
        int height,
        int frameCount,
        int durationMilliseconds,
        double minimumWidthScale,
        bool loopForever,
        int loopCount,
        int method,
        int quality,
        ImageLibraryService imageLibrary) =>
        Create(svgMarkup, width, height, frameCount, durationMilliseconds, minimumWidthScale, loopForever,
            loopCount, method, quality, imageLibrary, out _);

    public static byte[] Create(
        string svgMarkup,
        int width,
        int height,
        int frameCount,
        int durationMilliseconds,
        double minimumWidthScale,
        bool loopForever,
        int loopCount,
        int method,
        int quality,
        ImageLibraryService imageLibrary,
        out string diagnosticPath)
    {
        using var diagnostics = new SvgRenderDiagnosticSession("svgwebp", svgMarkup);
        diagnosticPath = diagnostics.DirectoryPath;
        try
        {
            ArgumentNullException.ThrowIfNull(imageLibrary);
            if (string.IsNullOrWhiteSpace(svgMarkup) || svgMarkup.Length > MaximumSvgCharacters)
                throw new ArgumentException($"SVG markup must contain 1 to {MaximumSvgCharacters:N0} characters.", nameof(svgMarkup));
            if (frameCount is < 2 or > 300)
                throw new ArgumentOutOfRangeException(nameof(frameCount), "Frame count must be between 2 and 300.");
            if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height * frameCount > 50_000_000)
                throw new ArgumentOutOfRangeException(nameof(width), "The output dimensions are invalid or the animation exceeds the 50-million frame-pixel limit.");
            if (minimumWidthScale is < 0.01 or > 1 || double.IsNaN(minimumWidthScale))
                throw new ArgumentOutOfRangeException(nameof(minimumWidthScale), "Minimum width scale must be between 0.01 and 1.");
            if (durationMilliseconds is < 1 or > 60000)
                throw new ArgumentOutOfRangeException(nameof(durationMilliseconds), "Frame duration must be between 1 and 60,000 milliseconds.");

            diagnostics.WriteLine($"Requested animation: {width}x{height}, {frameCount} frames, {durationMilliseconds} ms/frame.");
            ValidateSvgDocument(svgMarkup);
            svgMarkup = RasterizeEmbeddedSvgImages(svgMarkup, 0, diagnostics);
            diagnostics.WriteMarkup("main-skia-input.svg", svgMarkup);

            using var svg = new SKSvg();
            using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(svgMarkup), writable: false);
            svg.Load(svgStream);
            SKPicture picture = svg.Picture ?? throw new InvalidDataException("The SVG renderer did not produce a drawing.");
            SKRect sourceBounds = picture.CullRect;
            diagnostics.WriteLine($"Main SVG loaded. CullRect: {sourceBounds}.");
            if (sourceBounds.Width <= 0 || sourceBounds.Height <= 0)
                throw new InvalidDataException("The SVG has no drawable area.");

            double fitScale = Math.Min(width / (double)sourceBounds.Width, height / (double)sourceBounds.Height);
            var frames = new List<WebpAnimationFrameInput>(frameCount);
            for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
            {
                double angle = 2d * Math.PI * frameIndex / frameCount;
                double widthScale = minimumWidthScale + (1d - minimumWidthScale) * Math.Abs(Math.Cos(angle));
                byte[] framePng = RenderPng(picture, sourceBounds, width, height, fitScale, widthScale);
                if (frameIndex == 0)
                    diagnostics.WriteOutputPng("frame-000.png", framePng);
                frames.Add(new WebpAnimationFrameInput(SourcePath: null, ImageBytes: framePng, DurationMilliseconds: durationMilliseconds));
            }

            byte[] webp = imageLibrary.CreateWebpAnimationFromFrames(
                frames, width, height, loopForever, loopCount, method, quality, durationMilliseconds);
            diagnostics.MarkSuccess("SVG animation frames rendered and encoded as WebP.");
            return webp;
        }
        catch (Exception exception)
        {
            diagnostics.MarkFailure(exception);
            exception.Data["SvgDiagnosticPath"] = diagnostics.DirectoryPath;
            throw;
        }
    }

    private const int MaximumEmbeddedSvgDepth = 4;
    private const int MaximumEmbeddedSvgImages = 32;
    private const int MaximumEmbeddedRasterDimension = 1024;

    private static string RasterizeEmbeddedSvgImages(string markup, int depth, SvgRenderDiagnosticSession diagnostics)
    {
        int totalImages = 0;
        return RasterizeEmbeddedSvgImages(markup, depth, ref totalImages, diagnostics);
    }

    private static string RasterizeEmbeddedSvgImages(string markup, int depth, ref int totalImages, SvgRenderDiagnosticSession diagnostics)
    {
        if (depth > MaximumEmbeddedSvgDepth)
            throw new InvalidDataException($"Embedded SVG images may be nested no more than {MaximumEmbeddedSvgDepth} levels.");

        XDocument document = LoadSvgXml(markup);
        XElement root = document.Root ?? throw new InvalidDataException("The SVG document has no root element.");
        foreach (XElement image in root.DescendantsAndSelf().Where(element => element.Name.LocalName == "image"))
        {
            foreach (XAttribute href in image.Attributes().Where(attribute =>
                         attribute.Name.LocalName == "href" &&
                         (attribute.Name.NamespaceName.Length == 0 || attribute.Name.NamespaceName == "http://www.w3.org/1999/xlink")))
            {
                if (!TryDecodeSvgDataUri(href.Value, out string embeddedSvg))
                    continue;
                if (++totalImages > MaximumEmbeddedSvgImages)
                    throw new InvalidDataException($"An SVG may contain no more than {MaximumEmbeddedSvgImages} embedded SVG images.");

                ValidateSvgDocument(embeddedSvg);
                string normalizedEmbeddedSvg = RasterizeEmbeddedSvgImages(embeddedSvg, depth + 1, ref totalImages, diagnostics);
                diagnostics.WriteLine($"Rasterizing embedded SVG image #{totalImages} (nesting depth {depth + 1}).");
                diagnostics.WriteMarkup($"embedded-{totalImages:000}.svg", normalizedEmbeddedSvg);
                byte[] png = RenderEmbeddedSvgPng(normalizedEmbeddedSvg);
                diagnostics.WriteOutputPng($"embedded-{totalImages:000}.png", png);
                href.Value = "data:image/png;base64," + Convert.ToBase64String(png);
            }
        }

        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static bool TryDecodeSvgDataUri(string uri, out string svgMarkup)
    {
        svgMarkup = string.Empty;
        if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        int comma = uri.IndexOf(',');
        if (comma < 0)
            return false;

        string metadata = uri[5..comma];
        string mediaType = metadata.Split(';', 2)[0];
        if (!mediaType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase))
            return false;

        string payload = uri[(comma + 1)..];
        byte[] bytes;
        try
        {
            bytes = metadata.Split(';').Skip(1).Any(part => part.Equals("base64", StringComparison.OrdinalIgnoreCase))
                ? Convert.FromBase64String(payload)
                : new UTF8Encoding(false, true).GetBytes(Uri.UnescapeDataString(payload));
            if (bytes.Length is 0 or > MaximumSvgCharacters)
                throw new InvalidDataException($"An embedded SVG must contain 1 to {MaximumSvgCharacters:N0} bytes.");
            svgMarkup = new UTF8Encoding(false, true).GetString(bytes);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or UriFormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("An embedded image has an invalid SVG data URI.", exception);
        }
    }

    private static byte[] RenderEmbeddedSvgPng(string markup)
    {
        XDocument document = LoadSvgXml(markup);
        XElement root = document.Root ?? throw new InvalidDataException("The embedded SVG document has no root element.");
        (double x, double y, double viewWidth, double viewHeight) = GetSvgViewBox(root);
        int width = Math.Max(1, (int)Math.Round(MaximumEmbeddedRasterDimension * viewWidth / Math.Max(viewWidth, viewHeight)));
        int height = Math.Max(1, (int)Math.Round(MaximumEmbeddedRasterDimension * viewHeight / Math.Max(viewWidth, viewHeight)));

        using var svg = new SKSvg();
        using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(markup), writable: false);
        svg.Load(svgStream);
        SKPicture picture = svg.Picture ?? throw new InvalidDataException("The embedded SVG renderer did not produce a drawing.");

        var imageInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKSurface surface = SKSurface.Create(imageInfo)
            ?? throw new InvalidOperationException("Could not create an in-memory surface for an embedded SVG image.");
        float scale = (float)Math.Min(width / viewWidth, height / viewHeight);
        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Translate((width - (float)viewWidth * scale) / 2f, (height - (float)viewHeight * scale) / 2f);
        canvas.Scale(scale);
        canvas.Translate((float)-x, (float)-y);
        canvas.DrawPicture(picture);
        canvas.Restore();
        canvas.Flush();

        using SKImage image = surface.Snapshot();
        using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Skia could not encode an embedded SVG image as PNG.");
        return encoded.ToArray();
    }

    private static (double X, double Y, double Width, double Height) GetSvgViewBox(XElement root)
    {
        string? viewBox = root.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "viewBox")?.Value;
        if (!string.IsNullOrWhiteSpace(viewBox))
        {
            string[] values = viewBox.Split(new[] { ' ', '\t', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (values.Length == 4 &&
                double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                double.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
                double.TryParse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double width) &&
                double.TryParse(values[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double height) &&
                width > 0 && height > 0 && double.IsFinite(x) && double.IsFinite(y) &&
                double.IsFinite(width) && double.IsFinite(height))
                return (x, y, width, height);
        }

        double fallbackWidth = ParseSvgLength(root.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "width")?.Value, 300);
        double fallbackHeight = ParseSvgLength(root.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "height")?.Value, 150);
        return (0, 0, fallbackWidth, fallbackHeight);
    }

    private static double ParseSvgLength(string? value, double fallback)
    {
        if (value is null)
            return fallback;
        string numeric = new string(value.Trim().TakeWhile(character => char.IsDigit(character) || character is '.' or '+' or '-').ToArray());
        return double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
               parsed > 0 && double.IsFinite(parsed) ? parsed : fallback;
    }

    private static XDocument LoadSvgXml(string markup)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumSvgCharacters
        };
        using var text = new StringReader(markup);
        using XmlReader reader = XmlReader.Create(text, settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static byte[] RenderPng(SKPicture picture, SKRect sourceBounds, int width, int height, double fitScale, double widthScale)
    {
        var imageInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKSurface surface = SKSurface.Create(imageInfo)
            ?? throw new InvalidOperationException("Could not create an in-memory Skia render surface.");

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Translate(width / 2f, height / 2f);
        canvas.Scale((float)(fitScale * widthScale), (float)fitScale);
        canvas.Translate(-sourceBounds.MidX, -sourceBounds.MidY);
        canvas.DrawPicture(picture);
        canvas.Restore();
        canvas.Flush();

        using SKImage image = surface.Snapshot();
        using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Skia could not encode an animation frame as PNG.");
        return encoded.ToArray();
    }

    private static void ValidateSvgDocument(string markup)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumSvgCharacters
        };
        using var text = new StringReader(markup);
        using XmlReader reader = XmlReader.Create(text, settings);
        reader.MoveToContent();
        if (reader.LocalName != "svg" || reader.NamespaceURI != "http://www.w3.org/2000/svg")
            throw new InvalidDataException("The input must be an SVG document with an SVG root element.");
    }

    private sealed class SvgRenderDiagnosticSession : IDisposable
    {
        private readonly string _manifestPath;
        public string DirectoryPath { get; }

        public SvgRenderDiagnosticSession(string operation, string? sourceMarkup)
        {
            string diagnosticsRoot = Path.Combine(AppPaths.DataDirectory, "svg-diagnostics");
            Directory.CreateDirectory(diagnosticsRoot);
            DirectoryPath = Path.Combine(diagnosticsRoot,
                $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(DirectoryPath);
            _manifestPath = Path.Combine(DirectoryPath, "diagnostics.txt");
            WriteLine($"Operation: {operation}");
            WriteLine($"Started UTC: {DateTime.UtcNow:O}");
            WriteLine($"Application data directory: {AppPaths.DataDirectory}");
            if (sourceMarkup is not null)
            {
                WriteLine($"Original SVG character count: {sourceMarkup.Length}");
                if (sourceMarkup.Length <= MaximumSvgCharacters)
                    WriteMarkup("original.svg", sourceMarkup);
                else
                    WriteLine("Original SVG omitted: input exceeds configured size limit.");
            }
        }

        public void WriteLine(string line) => File.AppendAllText(_manifestPath, line + Environment.NewLine, Encoding.UTF8);

        public void WriteMarkup(string fileName, string markup)
        {
            string safeName = Path.GetFileName(fileName);
            string path = Path.Combine(DirectoryPath, safeName);
            File.WriteAllText(path, markup, new UTF8Encoding(false));
            WriteLine($"Captured renderer input: {safeName} ({markup.Length} characters)");
            WriteFeatureInventory(safeName, markup);
        }

        public void WriteOutputPng(string fileName, byte[] pngBytes)
        {
            string safeName = Path.GetFileName(fileName);
            File.WriteAllBytes(Path.Combine(DirectoryPath, safeName), pngBytes);
            WriteLine($"Captured rendered PNG: {safeName} ({pngBytes.Length} bytes)");
        }

        public void MarkSuccess(string message)
        {
            WriteLine($"Status: SUCCESS - {message}");
            WriteLine($"Completed UTC: {DateTime.UtcNow:O}");
        }

        public void MarkFailure(Exception exception)
        {
            WriteLine($"Status: FAILURE - {exception.GetType().FullName}: {exception.Message}");
            WriteLine(exception.ToString());
            WriteLine($"Failed UTC: {DateTime.UtcNow:O}");
        }

        private void WriteFeatureInventory(string fileName, string markup)
        {
            try
            {
                XDocument document = LoadSvgXml(markup);
                string elements = string.Join(", ", document.Descendants()
                    .GroupBy(element => element.Name.LocalName, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .Select(group => $"{group.Key} x{group.Count()}"));
                WriteLine($"Element inventory ({fileName}): {elements}");
                string filterPrimitives = string.Join(", ", document.Descendants()
                    .Where(element => element.Name.LocalName.StartsWith("fe", StringComparison.OrdinalIgnoreCase))
                    .Select(element => element.Name.LocalName)
                    .Distinct(StringComparer.Ordinal));
                if (filterPrimitives.Length > 0)
                    WriteLine($"Filter primitives ({fileName}): {filterPrimitives}");
                foreach (XElement image in document.Descendants().Where(element => element.Name.LocalName == "image"))
                {
                    string? href = image.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "href")?.Value;
                    string kind = href is null ? "missing href" :
                        href.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase) ? "embedded SVG data URI" :
                        href.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? "embedded raster data URI" :
                        Uri.TryCreate(href, UriKind.Absolute, out _) ? "absolute URI" : "relative/local reference";
                    WriteLine($"Image reference ({fileName}): {kind}");
                }
            }
            catch (Exception exception)
            {
                WriteLine($"Could not inventory SVG features in {fileName}: {exception.Message}");
            }
        }

        public void Dispose() { }
    }
}
