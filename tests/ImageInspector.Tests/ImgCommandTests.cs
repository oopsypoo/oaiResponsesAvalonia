using System.Reflection;
using oaiResponsesAvalonia.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace ImageInspector.Tests;

public sealed class ImgCommandHelpersTests
{
    [Theory]
    [InlineData("W=512", false, 512, null, null)]
    [InlineData("h=300", false, null, 300, null)]
    [InlineData("800x600", true, 800, 600, null)]
    [InlineData("50%", false, null, null, 50.0)]
    public void ParseResizeSpec_AcceptsDocumentedForms(string spec, bool exact, int? width, int? height, double? percent)
    {
        ImgResizeSpec result = ImgCommandHelpers.ParseResizeSpec(spec, exact);
        Assert.Equal(width, result.Width);
        Assert.Equal(height, result.Height);
        Assert.Equal(percent, result.Percent);
    }

    [Theory]
    [InlineData("800x600", false)]
    [InlineData("W=512", true)]
    [InlineData("0x10", true)]
    [InlineData("abc", false)]
    public void ParseResizeSpec_RejectsAspectRatioChangesWithoutExact(string spec, bool exact) =>
        Assert.Throws<InvalidOperationException>(() => ImgCommandHelpers.ParseResizeSpec(spec, exact));

    [Theory]
    [InlineData(90, 90, null)]
    [InlineData(-90, 270, null)]
    [InlineData(450, 90, null)]
    [InlineData(360, 0, null)]
    public void NormalizeAngle_MapsRightAnglesToLosslessRotation(double angle, int expected, double? free)
    {
        (int? right, double? freeAngle) = ImgCommandHelpers.NormalizeAngle(angle);
        Assert.Equal(expected, right);
        Assert.Equal(free, freeAngle);
    }

    [Fact]
    public void NormalizeAngle_KeepsArbitraryAnglesPositive()
    {
        (int? right, double? freeAngle) = ImgCommandHelpers.NormalizeAngle(-37.5);
        Assert.Null(right);
        Assert.Equal(322.5, freeAngle);
    }

    [Fact]
    public void ParseIcoSizes_DeduplicatesAndRejectsOversizedFrames()
    {
        Assert.Equal([256, 128, 64], ImgCommandHelpers.ParseIcoSizes("256, 128,64,128"));
        Assert.Throws<InvalidOperationException>(() => ImgCommandHelpers.ParseIcoSizes("512"));
    }

    [Fact]
    public void BodyNaming_ContinuesAfterExistingNumbers()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "holiday_01.png"), "x");
            File.WriteAllText(Path.Combine(directory, "holiday_07.jpg"), "x");
            Assert.Equal(8, ImgCommandHelpers.GetNextBodyIndex(directory, "holiday"));
            Assert.Equal("holiday_08", ImgCommandHelpers.FormatBodyStem("holiday", 8, 9));
            Assert.Equal(Path.Combine(directory, "holiday_01_2.png"), ImgCommandHelpers.GetAutoNumberedPath(directory, "holiday_01", ".png"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class ImgConsoleWriteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly string _appImages;
    private readonly string _userImages;
    private readonly AppConsoleService _console = new();

    public ImgConsoleWriteTests()
    {
        _appImages = Path.Combine(_root, "app");
        _userImages = Path.Combine(_root, "user");
        var library = new ImageLibraryService(_appImages, _userImages);
        SetField("_imageLibrary", library);
        SetField("_applicationImagesRoot", library.GetRoot(ImageBrowserLocation.ApplicationImages));
        SetField("_userImagesRoot", library.GetRoot(ImageBrowserLocation.UserImages));
        typeof(AppConsoleService).GetProperty(nameof(AppConsoleService.ActiveContext))!.SetValue(_console, ConsoleContext.Images);

        using var image = new Image<Rgba32>(100, 40, new Rgba32(200, 30, 30, 255));
        image.SaveAsPng(Path.Combine(_appImages, "pic.png"));
        image.SaveAsPng(Path.Combine(_appImages, "pic2.png"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void SetField(string name, object value) =>
        typeof(AppConsoleService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_console, value);

    private string Run(string command)
    {
        AppConsoleResult result = _console.Execute(command);
        Assert.NotEqual("error", result.Kind);
        return result.Output;
    }

    private string RunError(string command)
    {
        AppConsoleResult result = _console.Execute(command);
        Assert.Equal("error", result.Kind);
        return result.Output;
    }

    [Fact]
    public void SvgWebpCommand_RendersInlineMarkupAndWritesOnlyTheWebpOutput()
    {
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 32 32\"><circle cx=\"16\" cy=\"16\" r=\"10\" fill=\"#5b37c8\"/></svg>";
        AppConsoleResult result = _console.Execute($"svgwebp --svg '{svg}' --frames 8 --canvas 64x64 --duration 90 -o inline-ring.webp --method 0");

        Assert.NotEqual("error", result.Kind);
        Assert.Contains("Rendered 8 SVG frames at 64x64", result.Output);
        string outputPath = Path.Combine(_userImages, "inline-ring.webp");
        Assert.True(File.Exists(outputPath));
        using Image<Rgba32> decoded = Image.Load<Rgba32>(outputPath);
        Assert.Equal(8, decoded.Frames.Count);
        Assert.Equal(64, decoded.Width);
        Assert.Equal(64, decoded.Height);
    }

    [Fact]
    public void SvgPngCommand_RendersStaticSvgWithTransparencyAndWritesOnlyPngOutput()
    {
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 32 32\"><circle cx=\"16\" cy=\"16\" r=\"10\" fill=\"#5b37c8\"/></svg>";
        AppConsoleResult result = _console.Execute($"svgpng --svg '{svg}' -o inline-ring.png");

        Assert.NotEqual("error", result.Kind);
        Assert.Contains("Rendered static SVG at 256x256 with transparency", result.Output);
        Assert.Contains("SVG diagnostics:", result.Output);
        string diagnosticPath = result.Output.Split("SVG diagnostics:", StringSplitOptions.None)[^1].Trim();
        Assert.True(File.Exists(Path.Combine(diagnosticPath, "diagnostics.txt")));
        Assert.True(File.Exists(Path.Combine(diagnosticPath, "original.svg")));
        Assert.True(File.Exists(Path.Combine(diagnosticPath, "main-skia-input.svg")));
        Assert.True(File.Exists(Path.Combine(diagnosticPath, "rendered.png")));
        string outputPath = Path.Combine(_userImages, "inline-ring.png");
        Assert.True(File.Exists(outputPath));
        Assert.Single(Directory.GetFiles(_userImages));
        using Image<Rgba32> decoded = Image.Load<Rgba32>(outputPath);
        Assert.Equal(256, decoded.Width);
        Assert.Equal(256, decoded.Height);
        Assert.Equal((byte)0, decoded[0, 0].A);
        Assert.True(decoded[128, 128].A > 0);
    }

    [Fact]
    public void SvgPngCommand_RawSvgTailPreservesBothQuoteStyles()
    {
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 32 32\"><rect x='4' y='4' width='24' height='24' fill=\"#ff0000\"/></svg>";
        AppConsoleResult result = _console.Execute($"svgpng -o raw-quotes.png --svg-raw {svg}");

        Assert.NotEqual("error", result.Kind);
        using Image<Rgba32> decoded = Image.Load<Rgba32>(Path.Combine(_userImages, "raw-quotes.png"));
        Assert.Equal(256, decoded.Width);
        Assert.True(decoded[128, 128].R > 200);
        string diagnosticPath = result.Output.Split("SVG diagnostics:", StringSplitOptions.None)[^1].Trim();
        Assert.Equal(svg, File.ReadAllText(Path.Combine(diagnosticPath, "original.svg")));
    }

    [Fact]
    public void SvgPngCommand_RasterizesPercentEncodedEmbeddedSvgImage()
    {
        const string embedded = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 20 20\"><rect width=\"20\" height=\"20\" fill=\"#ff0000\"/></svg>";
        string dataUri = "data:image/svg+xml," + Uri.EscapeDataString(embedded);
        string svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 32 32\"><image x=\"4\" y=\"4\" width=\"24\" height=\"24\" href=\"{dataUri}\"/></svg>";

        AppConsoleResult result = _console.Execute($"svgpng --svg '{svg}' -o embedded-svg.png");

        Assert.NotEqual("error", result.Kind);
        using Image<Rgba32> decoded = Image.Load<Rgba32>(Path.Combine(_userImages, "embedded-svg.png"));
        Assert.Equal(256, decoded.Width);
        Assert.True(decoded[128, 128].R > 200);
        Assert.Equal((byte)0, decoded[0, 0].A);
    }

    [Fact]
    public void PreviewReferences_ResolveFromPanelWithoutChoosingARoot()
    {
        _console.PreviewImageProvider = () => [Path.Combine(_appImages, "pic.png"), Path.Combine(_appImages, "pic2.png")];

        Assert.Contains("@2  pic2.png  (Application Images)", Run("ls @"));
        Run("resize @2 -s W=50");
        Assert.True(File.Exists(Path.Combine(_userImages, "pic2_resized.png")));

        Run("cp @1 @2 -d from-panel");
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_userImages, "from-panel")).Length);

        Run("cd images");
        Run("cp @all -b shot");
        Assert.True(File.Exists(Path.Combine(_userImages, "shot_02.png")));

        Assert.Contains("out of range", RunError("info @3"));
    }

    [Fact]
    public void PreviewReferences_WorkFromTheImgRootAndTheOtherRoot()
    {
        _console.PreviewImageProvider = () => [Path.Combine(_appImages, "pic.png")];

        Assert.Contains("Rendering 1", Run("preview @1"));
        Assert.Contains("Dimensions: 100", Run("info @1"));
        Run("cd user");
        Assert.Contains("Rendering 1", Run("preview @1"));
    }

    [Fact]
    public void PreviewReferences_RmRefusesReferences()
    {
        File.Copy(Path.Combine(_appImages, "pic.png"), Path.Combine(_userImages, "mine.png"));
        _console.PreviewImageProvider = () => [Path.Combine(_appImages, "pic.png"), Path.Combine(_userImages, "mine.png")];

        Assert.Contains("does not accept @", RunError("rm @1"));
        Assert.Contains("does not accept @", RunError("rm @2"));
        Assert.True(File.Exists(Path.Combine(_userImages, "mine.png")));
        Assert.True(File.Exists(Path.Combine(_appImages, "pic.png")));
    }

    [Fact]
    public void PreviewReferences_RejectImagesOutsideTheImageFolders()
    {
        string outside = Path.Combine(_root, "elsewhere.png");
        File.Copy(Path.Combine(_appImages, "pic.png"), outside);
        _console.PreviewImageProvider = () => [outside];

        Assert.Contains("outside the image folders", RunError("cp @1"));
    }

    [Fact]
    public void Resize_WritesToUserImagesKeepsAspectAndAutoNumbers()
    {
        Run("cd images");
        Run("resize pic.png -s W=50");
        Run("resize pic.png -s W=50");

        using Image first = Image.Load(Path.Combine(_userImages, "pic_resized.png"));
        Assert.Equal((50, 20), (first.Width, first.Height));
        Assert.True(File.Exists(Path.Combine(_userImages, "pic_resized_2.png")));
        Assert.Equal(2, Directory.GetFiles(_appImages).Length);
        Assert.Contains("WxH", RunError("resize pic.png -s 10x10"));
    }

    [Fact]
    public void Rotate_AnyAngleEnlargesCanvas()
    {
        Run("cd images");
        Run("rotate pic.png -a 45 -o turned");

        using Image rotated = Image.Load(Path.Combine(_userImages, "turned.png"));
        Assert.True(rotated.Height > 80);
    }

    [Fact]
    public void Rotate_CanvasKeepPreservesOriginalSize()
    {
        Run("cd images");
        Run("rotate pic.png -a 45 --canvas keep -o kept");
        using Image kept = Image.Load(Path.Combine(_userImages, "kept.png"));
        Assert.Equal((100, 40), (kept.Width, kept.Height));
        Assert.Contains("--canvas", RunError("rotate pic.png -a 45 --canvas bogus"));
    }

    [Fact]
    public void Convert_ToIcoWritesOneFramePerSize()
    {
        Run("cd images");
        Run("convert pic.png ico -s 32,16 -d icons");

        using Image icon = Image.Load(Path.Combine(_userImages, "icons", "pic.ico"));
        Assert.Equal(2, icon.Frames.Count);
        Assert.Contains("only valid", RunError("convert pic.png png -s 32"));
    }

    [Fact]
    public void Convert_FramesBuildsOneAnimatedWebpWithPerFrameSettings()
    {
        Run("cd images");
        Run("convert -t webp --frames \"[pic.png, 40, 20, 10, 5, 250, 1, 0], [pic2.png]\" --canvas 80x40 --loop 3 --duration 70 -o anim");

        string path = Path.Combine(_userImages, "anim.webp");
        using Image<Rgba32> decoded = Image.Load<Rgba32>(path);
        Assert.Equal((80, 40), (decoded.Width, decoded.Height));
        Assert.Equal(2, decoded.Frames.Count);
        Assert.Equal((ushort)3, decoded.Metadata.GetWebpMetadata().RepeatCount);
        var first = decoded.Frames[0].Metadata.GetWebpMetadata();
        var second = decoded.Frames[1].Metadata.GetWebpMetadata();
        Assert.Equal((uint)250, first.FrameDelay);
        Assert.Equal(SixLabors.ImageSharp.Formats.FrameBlendMode.Over, first.BlendMode);
        Assert.Equal(SixLabors.ImageSharp.Formats.FrameDisposalMode.DoNotDispose, first.DisposalMode);
        Assert.Equal((uint)70, second.FrameDelay);
        Assert.Equal(SixLabors.ImageSharp.Formats.FrameDisposalMode.RestoreToBackground, second.DisposalMode);
    }

    [Fact]
    public void Convert_FramesAcceptsUnquotedListAndDefaultsToForeverLoop()
    {
        Run("cd images");
        Run("convert -t webp --frames {[pic.png], [pic2.png, 50, 20]} -o loose");

        using Image<Rgba32> decoded = Image.Load<Rgba32>(Path.Combine(_userImages, "loose.webp"));
        Assert.Equal(2, decoded.Frames.Count);
        Assert.Equal((ushort)0, decoded.Metadata.GetWebpMetadata().RepeatCount);
        Assert.Equal((480, 192), (decoded.Width, decoded.Height));
    }

    [Theory]
    [InlineData("convert -t png --frames \"[pic.png],[pic2.png]\"", "only valid when converting to webp")]
    [InlineData("convert pic.png -t webp --frames \"[pic.png],[pic2.png]\"", "lists its own images")]
    [InlineData("convert -t webp --frames \"[pic.png]\"", "at least 2 frames")]
    [InlineData("convert -t webp --frames \"[pic.png,10],[pic2.png]\"", "both width and height")]
    [InlineData("convert -t webp --frames \"[pic.png,,,5,5],[pic2.png]\"", "offset but no width")]
    [InlineData("convert -t webp --frames \"[pic.png,50,20,40,0],[pic2.png]\" --canvas 80x40", "does not fit")]
    [InlineData("convert -t webp --frames \"[*.png],[pic2.png]\"", "name exactly one image")]
    [InlineData("convert -t webp --frames \"[pic.png],[pic2.png]\" --loop x", "--loop must be")]
    [InlineData("convert pic.png webp --canvas 80x40", "only valid together with --frames")]
    public void Convert_FramesRejectsInvalidInput(string command, string expected)
    {
        Run("cd images");
        Assert.Contains(expected, RunError(command));
    }

    [Fact]
    public void Batch_BodyNamesNumberAndContinue()
    {
        Run("cd images");
        string output = Run("filter grayscale *.png -b holiday");
        Assert.Contains("done: 2 ok, 0 failed", output);
        Run("filter sepia pic.png pic2.png -b holiday");

        foreach (string name in new[] { "holiday_01.png", "holiday_02.png", "holiday_03.png", "holiday_04.png" })
            Assert.True(File.Exists(Path.Combine(_userImages, name)), name);
        Assert.Contains("-o names a single file", RunError("filter invert *.png -o x"));
    }

    [Fact]
    public void Mkdir_CpMv_StayInsideUserImages()
    {
        Run("mkdir -p a/b");
        Assert.True(Directory.Exists(Path.Combine(_userImages, "a", "b")));
        Assert.Contains("outside", RunError("mkdir ../escape"));

        Run("cd images");
        Run("cp pic.png a/");
        Assert.True(File.Exists(Path.Combine(_userImages, "a", "pic.png")));
        Assert.Contains("Application Images", RunError("mv pic.png a"));

        Run("cd /");
        Run("cd user");
        Run("mv a/pic.png renamed");
        Assert.True(File.Exists(Path.Combine(_userImages, "renamed.png")));
        Assert.False(File.Exists(Path.Combine(_userImages, "a", "pic.png")));
        Assert.Contains("outside", RunError("cp renamed.png -d ../out"));
    }

    [Fact]
    public void Completion_OffersWriteCommandsFlagsAndPaths()
    {
        Run("cd images");
        Run("mkdir sub");
        Run("cd /");
        Run("cd user");
        Assert.Contains("resize", _console.GetPathCompletions("res").Candidates);
        Assert.Contains("--exact", _console.GetPathCompletions("resize pic.png --e").Candidates);
        Assert.Contains("sepia", _console.GetPathCompletions("filter se").Candidates);
        Assert.Equal(["sub/"], _console.GetPathCompletions("cp pic.png -d s").Candidates);
        Run("cd /");
        Run("cd images");
        Assert.Contains("pic2.png", _console.GetPathCompletions("convert pic2").Candidates);
    }

    [Fact]
    public void Filter_InUserSubfolderWritesIntoThatFolder()
    {
        Run("cd images");
        Run("mkdir sub");
        Run("cp pic.png sub/");
        Run("cd /");
        Run("cd user");
        Run("cd sub");
        Run("filter grayscale pic.png -b gray");
        Assert.True(File.Exists(Path.Combine(_userImages, "sub", "gray.png")));
        Assert.False(File.Exists(Path.Combine(_userImages, "gray.png")));
    }

    [Fact]
    public void Rm_DeletesFilesAndFoldersOnlyInsideUserImages()
    {
        Run("cd images");
        Run("mkdir -p a/b");
        Run("cp pic.png a/b/");
        Run("cd /");
        Run("cd user");
        Assert.Contains("is a folder", RunError("rm a"));
        Run("cd /");
        Run("cd user");
        Run("rm a/b/pic.png");
        Assert.False(File.Exists(Path.Combine(_userImages, "a", "b", "pic.png")));
        Run("rm -r a");
        Assert.False(Directory.Exists(Path.Combine(_userImages, "a")));
        Assert.Contains("cannot", RunError("rm -r /"));
        Assert.Contains("cannot", RunError("rm -r ."));
        Run("cd /");
        Run("cd images");
        Assert.Contains("Application Images", RunError("rm pic.png"));
        Assert.True(File.Exists(Path.Combine(_appImages, "pic.png")));
    }

    [Fact]
    public void ExplicitOutputThatExistsIsRefusedWithoutForce()
    {
        Run("cd images");
        Run("filter invert pic.png -o same");
        Assert.Contains("already exists", RunError("filter invert pic.png -o same"));
        Run("filter invert pic.png -o same --force");
    }
}
