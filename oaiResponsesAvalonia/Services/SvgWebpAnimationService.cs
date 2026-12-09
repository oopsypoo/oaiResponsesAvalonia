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

    public static byte[] RenderStaticPng(string svgMarkup, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(svgMarkup) || svgMarkup.Length > MaximumSvgCharacters)
            throw new ArgumentException($"SVG markup must contain 1 to {MaximumSvgCharacters:N0} characters.", nameof(svgMarkup));
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 50_000_000)
            throw new ArgumentOutOfRangeException(nameof(width), "The output dimensions are invalid or exceed the 50-million pixel limit.");

        ValidateSvgDocument(svgMarkup);
        svgMarkup = RasterizeEmbeddedSvgImages(svgMarkup, 0);
        using var svg = new SKSvg();
        using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(svgMarkup), writable: false);
        svg.Load(svgStream);
        SKPicture picture = svg.Picture ?? throw new InvalidDataException("The SVG renderer did not produce a drawing.");
        SKRect sourceBounds = picture.CullRect;
        if (sourceBounds.Width <= 0 || sourceBounds.Height <= 0)
            throw new InvalidDataException("The SVG has no drawable area.");

        double fitScale = Math.Min(width / (double)sourceBounds.Width, height / (double)sourceBounds.Height);
        return RenderPng(picture, sourceBounds, width, height, fitScale, 1d);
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
        ImageLibraryService imageLibrary)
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

        ValidateSvgDocument(svgMarkup);
        svgMarkup = RasterizeEmbeddedSvgImages(svgMarkup, 0);

        using var svg = new SKSvg();
        using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(svgMarkup), writable: false);
        svg.Load(svgStream);
        SKPicture picture = svg.Picture ?? throw new InvalidDataException("The SVG renderer did not produce a drawing.");
        SKRect sourceBounds = picture.CullRect;
        if (sourceBounds.Width <= 0 || sourceBounds.Height <= 0)
            throw new InvalidDataException("The SVG has no drawable area.");

        double fitScale = Math.Min(width / (double)sourceBounds.Width, height / (double)sourceBounds.Height);
        var frames = new List<WebpAnimationFrameInput>(frameCount);
        for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
        {
            double angle = 2d * Math.PI * frameIndex / frameCount;
            double widthScale = minimumWidthScale + (1d - minimumWidthScale) * Math.Abs(Math.Cos(angle));
            frames.Add(new WebpAnimationFrameInput(
                SourcePath: null,
                ImageBytes: RenderPng(picture, sourceBounds, width, height, fitScale, widthScale),
                DurationMilliseconds: durationMilliseconds));
        }

        return imageLibrary.CreateWebpAnimationFromFrames(
            frames, width, height, loopForever, loopCount, method, quality, durationMilliseconds);
    }

    private const int MaximumEmbeddedSvgDepth = 4;
    private const int MaximumEmbeddedSvgImages = 32;
    private const int MaximumEmbeddedRasterDimension = 1024;

    private static string RasterizeEmbeddedSvgImages(string markup, int depth)
    {
        int totalImages = 0;
        return RasterizeEmbeddedSvgImages(markup, depth, ref totalImages);
    }

    private static string RasterizeEmbeddedSvgImages(string markup, int depth, ref int totalImages)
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
                string normalizedEmbeddedSvg = RasterizeEmbeddedSvgImages(embeddedSvg, depth + 1, ref totalImages);
                byte[] png = RenderEmbeddedSvgPng(normalizedEmbeddedSvg);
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
}
