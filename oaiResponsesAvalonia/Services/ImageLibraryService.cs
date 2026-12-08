using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Icon;
using SixLabors.ImageSharp.Formats.Ico;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SharpImage = SixLabors.ImageSharp.Image;

namespace oaiResponsesAvalonia.Services;

public enum ImageBrowserLocation
{
    ApplicationImages,
    UserImages
}

public sealed record ImageAssetEntry(string FullPath, string Name, bool IsDirectory, string Details);

public sealed record ImageAssetPreview(byte[] PngBytes, int Width, int Height, string Format, int FrameCount, bool HasTransparency)
{
    public IReadOnlyList<ImageAssetPreviewFrame> AnimationFrames { get; init; } = Array.Empty<ImageAssetPreviewFrame>();
}

public sealed record ImageAssetPreviewFrame(byte[] PngBytes, int DurationMilliseconds);

public sealed record WebpAnimationEditFrame(
    byte[] PngBytes, int DurationMilliseconds, bool AlphaBlend = false, bool DisposeAfterFrame = true);

public sealed record WebpAnimationEditDocument(
    int Width,
    int Height,
    ushort RepeatCount,
    IReadOnlyList<WebpAnimationEditFrame> Frames);

public sealed record WebpAnimationFrameInput(
    string? SourcePath,
    byte[]? ImageBytes,
    int? DurationMilliseconds,
    int? Width = null,
    int? Height = null,
    int XOffset = 0,
    int YOffset = 0,
    bool AlphaBlend = false,
    bool DisposeAfterFrame = true);

// Matrix is row-major 3x3 (used by the "mixer" filter): output R, G, B each as a weighted sum of input R, G, B.
public sealed record ImageFilterStep(string Filter, float? Amount = null, float[]? Matrix = null);

public sealed record ImageProcessingOptions(
    int? CropX = null,
    int? CropY = null,
    int? CropWidth = null,
    int? CropHeight = null,
    int? ResizeWidth = null,
    int? ResizeHeight = null,
    bool KeepAspectRatio = true,
    int RotationDegrees = 0,
    string Filter = "None",
    double? FreeRotationDegrees = null,
    float? FilterAmount = null,
    bool KeepCanvasSize = false,
    IReadOnlyList<ImageFilterStep>? FilterSteps = null,
    float[]? FilterMatrix = null);

/// <summary>
/// Shared image operations for the gallery/editor and the planned img terminal context.
/// All browse and write operations are constrained to the configured application/user image roots.
/// </summary>
public sealed class ImageLibraryService
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".webp", ".jpg", ".jpeg", ".bmp", ".ico"
    };

    private string _applicationImagesRoot = string.Empty;
    private string _userImagesRoot = string.Empty;

    public ImageLibraryService(string applicationImagesRoot, string userImagesRoot) => SetRoots(applicationImagesRoot, userImagesRoot);

    public void SetRoots(string applicationImagesRoot, string userImagesRoot)
    {
        _applicationImagesRoot = Path.GetFullPath(applicationImagesRoot);
        _userImagesRoot = Path.GetFullPath(userImagesRoot);
        Directory.CreateDirectory(_applicationImagesRoot);
        Directory.CreateDirectory(_userImagesRoot);
    }

    public string GetRoot(ImageBrowserLocation location) => location == ImageBrowserLocation.ApplicationImages
        ? _applicationImagesRoot
        : _userImagesRoot;

    public IReadOnlyList<ImageAssetEntry> ListEntries(ImageBrowserLocation location, string directory)
    {
        string root = GetRoot(location);
        string current = RequireDirectoryWithinRoot(root, directory);
        var result = new List<ImageAssetEntry>();

        foreach (string childDirectory in Directory.EnumerateDirectories(current)
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            if (IsReparsePoint(childDirectory))
                continue;

            result.Add(new ImageAssetEntry(childDirectory, Path.GetFileName(childDirectory), true, "Folder"));
        }

        foreach (string file in Directory.EnumerateFiles(current)
                     .Where(path => SupportedExtensions.Contains(Path.GetExtension(path)))
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            if (IsReparsePoint(file))
                continue;

            try
            {
                var info = SharpImage.Identify(file);
                string format = info.Metadata.DecodedImageFormat?.Name ?? Path.GetExtension(file).TrimStart('.').ToUpperInvariant();
                result.Add(new ImageAssetEntry(file, Path.GetFileName(file), false,
                    $"{info.Width} × {info.Height} · {format}"));
            }
            catch (Exception ex) when (ex is InvalidImageContentException or IOException or UnauthorizedAccessException)
            {
                result.Add(new ImageAssetEntry(file, Path.GetFileName(file), false, "Could not read image metadata"));
            }
        }

        return result;
    }

    public byte[] CreateThumbnail(string imagePath, int maxSize = 88)
    {
        ValidateManagedImagePath(imagePath);
        var size = new Size(maxSize, maxSize);
        using Image<Rgba32> image = SharpImage.Load<Rgba32>(new DecoderOptions { MaxFrames = 1, TargetSize = size }, imagePath);
        image.Mutate(context => context.AutoOrient().Resize(new ResizeOptions
        {
            Size = size,
            Mode = ResizeMode.Max
        }));
        using var output = new MemoryStream();
        image.SaveAsPng(output, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed });
        return output.ToArray();
    }

    public ImageAssetPreview CreatePreview(string imagePath, int maxSize = 1200)
    {
        ValidateManagedImagePath(imagePath);
        var imageInfo = SharpImage.Identify(imagePath);
        int frameCount = imageInfo.FrameCount;
        bool isAnimatedWebp = string.Equals(Path.GetExtension(imagePath), ".webp", StringComparison.OrdinalIgnoreCase) && frameCount > 1;
        using Image<Rgba32> image = SharpImage.Load<Rgba32>(new DecoderOptions { MaxFrames = isAnimatedWebp ? checked((uint)frameCount) : 1u }, imagePath);
        string format = image.Metadata.DecodedImageFormat?.Name ?? Path.GetExtension(imagePath).TrimStart('.').ToUpperInvariant();
        image.Mutate(context => context.AutoOrient());
        int width = image.Width;
        int height = image.Height;
        bool hasTransparency = ContainsTransparency(image);
        byte[] firstFrame = CreatePngPreview(image, 0, maxSize);
        var preview = new ImageAssetPreview(firstFrame, width, height, format, frameCount, hasTransparency);
        if (!isAnimatedWebp)
            return preview;

        var frames = new List<ImageAssetPreviewFrame>(image.Frames.Count);
        for (int frameIndex = 0; frameIndex < image.Frames.Count; frameIndex++)
        {
            uint frameDelay = image.Frames[frameIndex].Metadata.GetWebpMetadata().FrameDelay;
            int duration = (int)Math.Min(frameDelay, 10000u);
            frames.Add(new ImageAssetPreviewFrame(CreatePngPreview(image, frameIndex, maxSize), duration));
        }

        return preview with { AnimationFrames = frames };
    }

    private static byte[] CreatePngPreview(Image<Rgba32> source, int frameIndex, int maxSize)
    {
        using Image<Rgba32> frame = source.Clone();
        for (int i = frame.Frames.Count - 1; i >= 0; i--)
        {
            if (i != frameIndex)
                frame.Frames.RemoveFrame(i);
        }

        frame.Mutate(context => context.Resize(new ResizeOptions
        {
            Size = new Size(maxSize, maxSize),
            Mode = ResizeMode.Max
        }));
        using var output = new MemoryStream();
        frame.SaveAsPng(output);
        return output.ToArray();
    }

    internal Image<Rgba32> LoadInspectorImage(string imagePath)
    {
        ValidateManagedImagePath(imagePath);
        Image<Rgba32> image = SharpImage.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, imagePath);
        try
        {
            image.Mutate(context => context.AutoOrient());
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public byte[] CreateProcessedPreview(string imagePath, ImageProcessingOptions options)
    {
        using Image<Rgba32> image = LoadProcessed(imagePath, options);
        image.Mutate(context => context.Resize(new ResizeOptions
        {
            Size = new Size(1200, 1200),
            Mode = ResizeMode.Max
        }));
        using var output = new MemoryStream();
        image.SaveAsPng(output);
        return output.ToArray();
    }

    public bool PreviewContainsTransparency(byte[] pngBytes)
    {
        using Image<Rgba32> image = SharpImage.Load<Rgba32>(pngBytes);
        return ContainsTransparency(image);
    }

    public byte[] ConvertToBytes(string imagePath, ImageProcessingOptions options, string extension,     bool keepTransparency, IReadOnlyList<int>? icoSizes = null, int quality = 90, Rgba32? background = null)
    {
        using Image<Rgba32> image = LoadProcessed(imagePath, options);
            if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) || !keepTransparency)
                FlattenTransparency(image, background ?? new Rgba32(255, 255, 255, 255));

        using var output = new MemoryStream();
        switch (extension.ToLowerInvariant())
        {
            case ".png": image.SaveAsPng(output); break;
            case ".webp": image.Save(output, new WebpEncoder { Quality = quality }); break;
            case ".jpg":
            case ".jpeg": image.Save(output, new JpegEncoder { Quality = quality }); break;
            case ".bmp":
                if (keepTransparency)
                    image.Save(output, new BmpEncoder { BitsPerPixel = BmpBitsPerPixel.Bit32, SupportTransparency = true });
                else
                    image.SaveAsBmp(output);
                break;
            case ".ico": SaveMultiSizeIco(image, icoSizes is { Count: > 0 } ? icoSizes : [256, 128, 64, 48, 32, 16], output); break;
            default: throw new NotSupportedException($"The output format '{extension}' is not supported.");
        }
        return output.ToArray();
    }

    public byte[] CreateExternalThumbnail(string imagePath, int maxSize = 88)
    {
        var size = new Size(maxSize, maxSize);
        using Image<Rgba32> image = SharpImage.Load<Rgba32>(new DecoderOptions { MaxFrames = 1, TargetSize = size }, imagePath);
        image.Mutate(context => context.AutoOrient().Resize(new ResizeOptions { Size = size, Mode = ResizeMode.Max }));
        using var output = new MemoryStream();
        image.SaveAsPng(output, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed });
        return output.ToArray();
    }

    public byte[] CreateWebpAnimationBytes(
        IReadOnlyList<string> sourcePaths, int width, int height, bool loopForever,
        int loopCount, int method, int quality, int frameDurationMilliseconds)
    {
        var frames = sourcePaths
            .Select(path => new WebpAnimationFrameInput(path, null, null))
            .ToArray();
        return CreateWebpAnimationFromFrames(frames, width, height, loopForever, loopCount,
            method, quality, frameDurationMilliseconds);
    }

    public byte[] CreateWebpAnimationFromFrames(
        IReadOnlyList<WebpAnimationFrameInput> sourceFrames, int width, int height, bool loopForever,
        int loopCount, int method, int quality, int defaultFrameDurationMilliseconds)
    {
        if (sourceFrames.Count < 2 || sourceFrames.Count > 300)
            throw new ArgumentException("Choose between 2 and 300 images for an animation.", nameof(sourceFrames));
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height * sourceFrames.Count > 50_000_000)
            throw new ArgumentOutOfRangeException(nameof(width), "The output dimensions are invalid or the animation would exceed the 50-million total frame-pixel processing limit.");
        if (!loopForever && loopCount is < 1 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(loopCount), "Finite loop count must be between 1 and 10,000 repeats.");
        if (method is < 0 or > 6)
            throw new ArgumentOutOfRangeException(nameof(method), "WebP encoding method must be between 0 and 6.");
        if (quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(quality), "WebP quality must be between 1 and 100.");
        if (defaultFrameDurationMilliseconds is < 1 or > 60000)
            throw new ArgumentOutOfRangeException(nameof(defaultFrameDurationMilliseconds), "Frame duration must be between 1 and 60,000 milliseconds.");

        using Image<Rgba32> animation = CreateAnimationCanvas(sourceFrames[0], width, height);
        for (int i = 1; i < sourceFrames.Count; i++)
        {
            using Image<Rgba32> frame = CreateAnimationCanvas(sourceFrames[i], width, height);
            animation.Frames.AddFrame(frame.Frames.RootFrame);
        }

        var animationMetadata = animation.Metadata.GetWebpMetadata();
        animationMetadata.RepeatCount = loopForever ? (ushort)0 : (ushort)loopCount;
        animationMetadata.BackgroundColor = SixLabors.ImageSharp.Color.Transparent;
        for (int i = 0; i < animation.Frames.Count; i++)
        {
            var input = sourceFrames[i];
            int duration = input.DurationMilliseconds ?? defaultFrameDurationMilliseconds;
            if (duration is < 1 or > 60000)
                throw new ArgumentOutOfRangeException(nameof(sourceFrames), "Each frame duration must be between 1 and 60,000 milliseconds.");
            var frameMetadata = animation.Frames[i].Metadata.GetWebpMetadata();
            frameMetadata.FrameDelay = (uint)duration;
            frameMetadata.DisposalMode = input.DisposeAfterFrame
                ? FrameDisposalMode.RestoreToBackground
                : FrameDisposalMode.DoNotDispose;
            frameMetadata.BlendMode = input.AlphaBlend ? FrameBlendMode.Over : FrameBlendMode.Source;
        }

        using var output = new MemoryStream();
        animation.Save(output, new WebpEncoder { Quality = quality, Method = (WebpEncodingMethod)method });
        return output.ToArray();
    }

    public WebpAnimationEditDocument ReadWebpAnimationForEditing(string imagePath)
    {
        ValidateManagedImagePath(imagePath);
        if (!string.Equals(Path.GetExtension(imagePath), ".webp", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Only animated WebP files can be opened with Edit Frames.");

        var info = SharpImage.Identify(imagePath) ?? throw new InvalidDataException("WebP image metadata could not be read.");
        if (info.FrameCount < 2 || info.FrameCount > 300)
            throw new InvalidDataException("Edit Frames supports animated WebP files with 2 to 300 frames.");
        if ((long)info.Width * info.Height * info.FrameCount > 50_000_000)
            throw new InvalidDataException("This animation exceeds the 50-million frame-pixel editing limit.");

        using Image<Rgba32> image = SharpImage.Load<Rgba32>(
            new DecoderOptions { MaxFrames = checked((uint)info.FrameCount) }, imagePath);
        var frames = new List<WebpAnimationEditFrame>(image.Frames.Count);
        for (int i = 0; i < image.Frames.Count; i++)
        {
            var metadata = image.Frames[i].Metadata.GetWebpMetadata();
            int duration = (int)Math.Clamp(metadata.FrameDelay, 1u, 60000u);
            frames.Add(new WebpAnimationEditFrame(
                EncodeSingleFramePng(image, i), duration,
                metadata.BlendMode == FrameBlendMode.Over,
                metadata.DisposalMode != FrameDisposalMode.DoNotDispose));
        }

        return new WebpAnimationEditDocument(
            image.Width, image.Height, image.Metadata.GetWebpMetadata().RepeatCount, frames);
    }

    public ImageAssetPreview CreateWebpAnimationPreview(byte[] webpBytes, int maxSize = 1200)
    {
        int frameCount = SharpImage.Identify(webpBytes).FrameCount;
        using Image<Rgba32> image = SharpImage.Load<Rgba32>(
            new DecoderOptions { MaxFrames = checked((uint)frameCount) }, webpBytes);
        var frames = new List<ImageAssetPreviewFrame>(image.Frames.Count);
        for (int i = 0; i < image.Frames.Count; i++)
        {
            int duration = (int)Math.Min(image.Frames[i].Metadata.GetWebpMetadata().FrameDelay, 60000u);
            frames.Add(new ImageAssetPreviewFrame(CreatePngPreview(image, i, maxSize), duration));
        }
        return new ImageAssetPreview(frames[0].PngBytes, image.Width, image.Height, "WEBP", frameCount,
            ContainsTransparency(image)) { AnimationFrames = frames };
    }

    private static byte[] EncodeSingleFramePng(Image<Rgba32> source, int frameIndex)
    {
        using Image<Rgba32> frame = source.Frames.CloneFrame(frameIndex);
        using var output = new MemoryStream();
        frame.SaveAsPng(output);
        return output.ToArray();
    }

    private static Image<Rgba32> CreateAnimationCanvas(WebpAnimationFrameInput input, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(input.SourcePath) == (input.ImageBytes is null))
            throw new ArgumentException("Each animation frame must contain either a source path or encoded image bytes.", nameof(input));

        using Image<Rgba32> source = input.ImageBytes is not null
            ? SharpImage.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, input.ImageBytes)
            : SharpImage.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, input.SourcePath!);
        source.Mutate(context => context.AutoOrient());

        int frameWidth = input.Width ?? source.Width;
        int frameHeight = input.Height ?? source.Height;
        if (input.Width is null || input.Height is null)
        {
            double scale = Math.Min((double)width / source.Width, (double)height / source.Height);
            frameWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
            frameHeight = Math.Max(1, (int)Math.Round(source.Height * scale));
        }
        int xOffset = input.Width is null ? (width - frameWidth) / 2 : input.XOffset;
        int yOffset = input.Height is null ? (height - frameHeight) / 2 : input.YOffset;
        if (frameWidth < 1 || frameHeight < 1 || frameWidth > width || frameHeight > height ||
            xOffset < 0 || yOffset < 0 || xOffset + frameWidth > width || yOffset + frameHeight > height)
            throw new ArgumentOutOfRangeException(nameof(input), "Frame size and offsets must fit inside the animation canvas.");

        source.Mutate(context => context.Resize(frameWidth, frameHeight));
        var canvas = new Image<Rgba32>(width, height, new Rgba32(0, 0, 0, 0));
        canvas.Mutate(context => context.DrawImage(source, new Point(xOffset, yOffset), 1f));
        return canvas;
    }

    public byte[] CreateWebpAnimationFramePreview(
        WebpAnimationFrameInput input, int canvasWidth, int canvasHeight)
    {
        using Image<Rgba32> canvas = CreateAnimationCanvas(input, canvasWidth, canvasHeight);
        using var output = new MemoryStream();
        canvas.SaveAsPng(output);
        return output.ToArray();
    }

    public string SaveToUserImages(string targetDirectory, string fileName, byte[] bytes)
    {
        string directory = RequireDirectoryWithinRoot(_userImagesRoot, targetDirectory);
        Directory.CreateDirectory(directory);
        string safeName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..")
            throw new ArgumentException("Enter a valid output filename.", nameof(fileName));

        string extension = Path.GetExtension(safeName);
        if (!SupportedExtensions.Contains(extension))
            throw new NotSupportedException("Only PNG, WebP, JPEG, BMP, and ICO output is supported.");

        string destination = GetUniquePath(directory, safeName);
        File.WriteAllBytes(destination, bytes);
        return destination;
    }

    public string ImportToUserImages(string sourcePath, string targetDirectory)
    {
        string extension = Path.GetExtension(sourcePath);
        if (!SupportedExtensions.Contains(extension))
            throw new NotSupportedException("Import supports PNG, WebP, JPEG, BMP, and ICO files only.");

        string directory = RequireDirectoryWithinRoot(_userImagesRoot, targetDirectory);
        Directory.CreateDirectory(directory);
        string destination = GetUniquePath(directory, Path.GetFileName(sourcePath));
        File.Copy(sourcePath, destination);
        return destination;
    }

    public string CreateUserFolder(string parentDirectory, string folderName)
    {
        string parent = RequireDirectoryWithinRoot(_userImagesRoot, parentDirectory);
        string name = folderName.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("Enter a valid folder name.", nameof(folderName));

        string created = Path.GetFullPath(Path.Combine(parent, name));
        EnsureWithinRoot(_userImagesRoot, created);
        Directory.CreateDirectory(created);
        return created;
    }

    public void DeleteUserFile(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        EnsureStrictlyWithinRoot(_userImagesRoot, fullPath);
        EnsureNoReparsePointsBetween(_userImagesRoot, fullPath);
        if (Directory.Exists(fullPath) || !File.Exists(fullPath))
            throw new FileNotFoundException("The selected user image was not found.", fullPath);
        if (!SupportedExtensions.Contains(Path.GetExtension(fullPath)))
            throw new NotSupportedException("Only supported image files can be deleted from the gallery.");

        File.Delete(fullPath);
    }

    public void DeleteUserFolder(string directoryPath)
    {
        string fullPath = Path.GetFullPath(directoryPath);
        EnsureStrictlyWithinRoot(_userImagesRoot, fullPath);
        EnsureNoReparsePointsBetween(_userImagesRoot, fullPath);
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException($"Folder not found: {fullPath}");

        EnsureTreeContainsNoReparsePoints(fullPath);
        Directory.Delete(fullPath, recursive: true);
    }

    public string CreateUserDirectory(string path, bool createParents)
    {
        string fullPath = Path.GetFullPath(path);
        EnsureWithinRoot(_userImagesRoot, fullPath);
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
            throw new IOException("a file or folder with that name already exists.");

        string ancestor = Path.GetDirectoryName(fullPath) ?? _userImagesRoot;
        while (!Directory.Exists(ancestor))
        {
            if (!createParents)
                throw new DirectoryNotFoundException("the parent folder does not exist (use -p to create parent folders).");
            ancestor = Path.GetDirectoryName(ancestor) ?? _userImagesRoot;
            EnsureWithinRoot(_userImagesRoot, ancestor);
        }

        EnsureNoReparsePointsBetween(_userImagesRoot, ancestor);
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    public string WriteUserFile(string destination, byte[] bytes, bool overwrite)
    {
        string fullPath = PrepareUserDestination(destination, overwrite);
        using var stream = new FileStream(fullPath, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        return fullPath;
    }

    public string CopyToUserImages(string source, string destination, bool overwrite)
    {
        ValidateManagedImagePath(source);
        string fullPath = PrepareUserDestination(destination, overwrite);
        if (string.Equals(Path.GetFullPath(source), fullPath, PathComparison))
            throw new IOException("the source and destination are the same file.");
        File.Copy(source, fullPath, overwrite);
        return fullPath;
    }

    public string MoveUserFile(string source, string destination, bool overwrite)
    {
        ValidateManagedImagePath(source);
        string fullSource = Path.GetFullPath(source);
        EnsureStrictlyWithinRoot(_userImagesRoot, fullSource);
        EnsureNoReparsePointsBetween(_userImagesRoot, fullSource);
        string fullPath = PrepareUserDestination(destination, overwrite);
        if (string.Equals(fullSource, fullPath, PathComparison))
            throw new IOException("the source and destination are the same file.");
        File.Move(fullSource, fullPath, overwrite);
        return fullPath;
    }

    private string PrepareUserDestination(string destination, bool overwrite)
    {
        string fullPath = Path.GetFullPath(destination);
        EnsureWithinRoot(_userImagesRoot, fullPath);
        if (string.Equals(fullPath, _userImagesRoot, PathComparison))
            throw new UnauthorizedAccessException("The User Images root is not a file.");
        if (!SupportedExtensions.Contains(Path.GetExtension(fullPath)))
            throw new NotSupportedException("Only PNG, WebP, JPEG, BMP, and ICO files are supported.");

        string parent = RequireDirectoryWithinRoot(_userImagesRoot, Path.GetDirectoryName(fullPath) ?? _userImagesRoot);
        EnsureNoReparsePointsBetween(_userImagesRoot, parent);
        if (Directory.Exists(fullPath))
            throw new IOException("a folder with that name already exists.");
        if (File.Exists(fullPath))
        {
            if (!overwrite)
                throw new IOException("the file already exists.");
            if (IsReparsePoint(fullPath))
                throw new UnauthorizedAccessException("Linked files cannot be overwritten.");
        }
        return fullPath;
    }

    public string GetSafeCurrentDirectory(ImageBrowserLocation location, string directory) =>
        RequireDirectoryWithinRoot(GetRoot(location), directory);

    // The save dialog uses the same full-resolution processing path for pixel inspection.
    internal Image<Rgba32> LoadProcessed(string imagePath, ImageProcessingOptions options)
    {
        ValidateManagedImagePath(imagePath);
        Image<Rgba32> image = SharpImage.Load<Rgba32>(imagePath);
        try
        {
            image.Mutate(context => context.AutoOrient());
            bool hasCrop = options.CropX.HasValue || options.CropY.HasValue || options.CropWidth.HasValue || options.CropHeight.HasValue;
            if (hasCrop)
            {
                if (options.CropX is not int x || options.CropY is not int y || options.CropWidth is not int width || options.CropHeight is not int height ||
                    x < 0 || y < 0 || width < 1 || height < 1 || x + width > image.Width || y + height > image.Height)
                    throw new ArgumentException($"Crop rectangle must fit inside the image ({image.Width} × {image.Height}). Enter X, Y, width, and height.");
                image.Mutate(context => context.Crop(new Rectangle(x, y, width, height)));
            }

            if (options.ResizeWidth.HasValue || options.ResizeHeight.HasValue)
            {
                int? width = options.ResizeWidth;
                int? height = options.ResizeHeight;
                if (!options.KeepAspectRatio && (!width.HasValue || !height.HasValue))
                    throw new ArgumentException("Enter both resize dimensions when Keep aspect ratio is turned off.");
                if (options.KeepAspectRatio && width.HasValue && height.HasValue)
                    image.Mutate(context => context.Resize(new ResizeOptions { Size = new Size(width.Value, height.Value), Mode = ResizeMode.Max }));
                else
                    image.Mutate(context => context.Resize(width ?? 0, height ?? 0));
            }

            switch (options.RotationDegrees)
            {
                case 90: image.Mutate(context => context.Rotate(RotateMode.Rotate90)); break;
                case 180: image.Mutate(context => context.Rotate(RotateMode.Rotate180)); break;
                case 270: image.Mutate(context => context.Rotate(RotateMode.Rotate270)); break;
                case 0: break;
                default: throw new ArgumentOutOfRangeException(nameof(options), "Rotation must be 0, 90, 180, or 270 degrees.");
            }

            if (options.FreeRotationDegrees is double freeAngle)
            {
                int keepWidth = image.Width, keepHeight = image.Height;
                image.Mutate(context => context.Rotate((float)freeAngle));
                if (options.KeepCanvasSize && (image.Width != keepWidth || image.Height != keepHeight))
                {
                    image.Mutate(context => context.Resize(new ResizeOptions
                    {
                        Size = new Size(keepWidth, keepHeight),
                        Mode = ResizeMode.BoxPad,
                        Position = AnchorPositionMode.Center,
                        PadColor = Color.Transparent
                    }));
                }
            }

            ApplyFilter(image, options.Filter, options.FilterAmount, options.FilterMatrix);
            if (options.FilterSteps is not null)
            {
                foreach (ImageFilterStep step in options.FilterSteps)
                    ApplyFilter(image, step.Filter, step.Amount, step.Matrix);
            }
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static void ApplyFilter(Image<Rgba32> image, string filter, float? amount, float[]? matrix = null)
    {
        if (string.Equals(filter, "None", StringComparison.OrdinalIgnoreCase))
            return;

        switch (filter.ToLowerInvariant())
        {
            case "blur": image.Mutate(context => context.GaussianBlur(amount ?? 3f)); return;
            case "sharpen": image.Mutate(context => context.GaussianSharpen(amount ?? 3f)); return;
            case "brightness": image.Mutate(context => context.Brightness(amount ?? 1.2f)); return;
            case "contrast": image.Mutate(context => context.Contrast(amount ?? 1.2f)); return;
            case "mixer":
                ApplyChannelMixer(image, matrix ?? throw new ArgumentException("The mixer filter needs a 3x3 matrix."));
                return;
            case "red" or "green" or "blue":
                ApplyChannelGain(image, filter.ToLowerInvariant(), amount ?? 1f);
                return;
        }

        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                Span<Rgba32> row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    Rgba32 pixel = row[x];
                    float r = pixel.R, g = pixel.G, b = pixel.B;
                    switch (filter.ToLowerInvariant())
                    {
                        case "grayscale":
                            byte gray = (byte)Math.Clamp((int)Math.Round(0.299f * r + 0.587f * g + 0.114f * b), 0, 255);
                            row[x] = new Rgba32(gray, gray, gray, pixel.A);
                            break;
                        case "sepia":
                            row[x] = new Rgba32(
                                ClampByte(0.393f * r + 0.769f * g + 0.189f * b),
                                ClampByte(0.349f * r + 0.686f * g + 0.168f * b),
                                ClampByte(0.272f * r + 0.534f * g + 0.131f * b), pixel.A);
                            break;
                        case "invert":
                            row[x] = new Rgba32((byte)(255 - pixel.R), (byte)(255 - pixel.G), (byte)(255 - pixel.B), pixel.A);
                            break;
                        default: throw new ArgumentException($"The filter '{filter}' is not supported.");
                    }
                }
            }
        });
    }

    private static void ApplyChannelMixer(Image<Rgba32> image, float[] m)
    {
        if (m.Length != 9)
            throw new ArgumentException("The channel mixer matrix must have 9 values.");

        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                Span<Rgba32> row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    Rgba32 p = row[x];
                    row[x] = new Rgba32(
                        ClampByte(m[0] * p.R + m[1] * p.G + m[2] * p.B),
                        ClampByte(m[3] * p.R + m[4] * p.G + m[5] * p.B),
                        ClampByte(m[6] * p.R + m[7] * p.G + m[8] * p.B), p.A);
                }
            }
        });
    }

    private static void ApplyChannelGain(Image<Rgba32> image, string channel, float gain)
    {
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                Span<Rgba32> row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    Rgba32 pixel = row[x];
                    switch (channel)
                    {
                        case "red": pixel.R = ClampByte(pixel.R * gain); break;
                        case "green": pixel.G = ClampByte(pixel.G * gain); break;
                        default: pixel.B = ClampByte(pixel.B * gain); break;
                    }
                    row[x] = pixel;
                }
            }
        });
    }

    private static byte ClampByte(float value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);

    private static bool ContainsTransparency(Image<Rgba32> image)
    {
        bool found = false;
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height && !found; y++)
            {
                foreach (Rgba32 pixel in accessor.GetRowSpan(y))
                {
                    if (pixel.A < 255)
                    {
                        found = true;
                        break;
                    }
                }
            }
        });
        return found;
    }

    private static void FlattenTransparency(Image<Rgba32> image, Rgba32 background)
    {
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                Span<Rgba32> row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    Rgba32 pixel = row[x];
                    if (pixel.A == 255)
                        continue;
                    int alpha = pixel.A;
                    row[x] = new Rgba32(
                        (byte)((pixel.R * alpha + background.R * (255 - alpha) + 127) / 255),
                        (byte)((pixel.G * alpha + background.G * (255 - alpha) + 127) / 255),
                        (byte)((pixel.B * alpha + background.B * (255 - alpha) + 127) / 255), 255);
                }
            }
        });
    }

    private static void SaveMultiSizeIco(Image<Rgba32> source, IReadOnlyList<int> sizes, Stream destination)
    {
        if (sizes.Any(size => size is < 1 or > 256))
            throw new ArgumentException("ICO sizes must be between 1 and 256 pixels.", nameof(sizes));

        int canvasSize = sizes.Max();
        using Image<Rgba32> icon = new(canvasSize, canvasSize);
        for (int index = 0; index < sizes.Count; index++)
        {
            int size = sizes[index];
            using Image<Rgba32> artwork = source.Clone(context => context.Resize(new ResizeOptions
            {
                Size = new Size(size, size),
                Mode = ResizeMode.Max
            }));
            using Image<Rgba32> square = new(size, size);
            using Image<Rgba32> frameCanvas = new(canvasSize, canvasSize);
            int offsetX = (size - artwork.Width) / 2;
            int offsetY = (size - artwork.Height) / 2;
            artwork.ProcessPixelRows(square, (artworkRows, squareRows) =>
            {
                for (int row = 0; row < artwork.Height; row++)
                    artworkRows.GetRowSpan(row).CopyTo(squareRows.GetRowSpan(row + offsetY).Slice(offsetX, artwork.Width));
            });
            square.ProcessPixelRows(frameCanvas, (squareRows, frameRows) =>
            {
                for (int row = 0; row < size; row++)
                    squareRows.GetRowSpan(row).CopyTo(frameRows.GetRowSpan(row).Slice(0, size));
            });
            if (index == 0)
            {
                frameCanvas.ProcessPixelRows(icon, (sourceRows, iconRows) =>
                {
                    for (int row = 0; row < canvasSize; row++)
                        sourceRows.GetRowSpan(row).CopyTo(iconRows.GetRowSpan(row));
                });
            }
            else
                icon.Frames.AddFrame(frameCanvas.Frames.RootFrame);

            var metadata = icon.Frames[index].Metadata.GetIcoMetadata();
            metadata.Compression = IconFrameCompression.Png;
            byte encodedSize = size == 256 ? (byte)0 : checked((byte)size);
            metadata.EncodingWidth = encodedSize;
            metadata.EncodingHeight = encodedSize;
        }
        icon.SaveAsIco(destination);
    }

    private void ValidateManagedImagePath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        bool managed = IsWithinRoot(_applicationImagesRoot, fullPath) || IsWithinRoot(_userImagesRoot, fullPath);
        if (!managed)
            throw new UnauthorizedAccessException("Image access is restricted to the configured application and user image folders.");
        if (!File.Exists(fullPath) || IsReparsePoint(fullPath))
            throw new FileNotFoundException("The selected image is missing or is a linked file.", fullPath);
        if (!SupportedExtensions.Contains(Path.GetExtension(fullPath)))
            throw new NotSupportedException("Only PNG, WebP, JPEG, BMP, and ICO images are supported.");
    }

    private static string RequireDirectoryWithinRoot(string root, string directory)
    {
        string fullRoot = Path.GetFullPath(root);
        string fullDirectory = Path.GetFullPath(directory);
        EnsureWithinRoot(fullRoot, fullDirectory);
        if (!Directory.Exists(fullDirectory))
            throw new DirectoryNotFoundException($"Folder not found: {fullDirectory}");
        if (!string.Equals(fullRoot, fullDirectory, PathComparison) && IsReparsePoint(fullDirectory))
            throw new UnauthorizedAccessException("Linked folders are not browsable from the image gallery.");
        return fullDirectory;
    }

    private static void EnsureStrictlyWithinRoot(string root, string path)
    {
        EnsureWithinRoot(root, path);
        if (string.Equals(Path.GetFullPath(root), Path.GetFullPath(path), PathComparison))
            throw new UnauthorizedAccessException("The User Images root cannot be deleted.");
    }

    private static void EnsureNoReparsePointsBetween(string root, string path)
    {
        string fullRoot = Path.GetFullPath(root);
        string current = Path.GetFullPath(path);
        EnsureWithinRoot(fullRoot, current);
        if (IsReparsePoint(fullRoot))
            throw new UnauthorizedAccessException("Linked folders cannot be deleted from the gallery.");

        while (!string.Equals(current, fullRoot, PathComparison))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if (IsReparsePoint(current))
                    throw new UnauthorizedAccessException("Linked files and folders cannot be deleted from the gallery.");
            }

            string? parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, PathComparison))
                break;
            current = parent;
        }
    }

    private static void EnsureTreeContainsNoReparsePoints(string directory)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (IsReparsePoint(entry))
                throw new UnauthorizedAccessException("Folders containing linked files or folders cannot be deleted.");
            if (Directory.Exists(entry))
                EnsureTreeContainsNoReparsePoints(entry);
        }
    }

    private static void EnsureWithinRoot(string root, string path)
    {
        if (!IsWithinRoot(root, path))
            throw new UnauthorizedAccessException("Image operations cannot leave the selected image folder.");
    }

    private static bool IsWithinRoot(string root, string path)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string normalizedPath = Path.GetFullPath(path);
        if (string.Equals(normalizedRoot, normalizedPath, PathComparison))
            return true;
        string prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, PathComparison) ||
               (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar && normalizedPath.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, PathComparison));
    }

    private static string GetUniquePath(string directory, string fileName)
    {
        string candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
            return candidate;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        for (int suffix = 2; ; suffix++)
        {
            candidate = Path.Combine(directory, $"{stem} ({suffix}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}
