using System.Xml;
using oaiResponsesAvalonia.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace ImageInspector.Tests;

public sealed class SvgWebpAnimationTests
{
    [Fact]
    public void Create_RendersInMemoryFramesAndProducesLoopingWebpWithForeshortening()
    {
        string root = Path.Combine(Path.GetTempPath(), "ImageInspector.SvgWebpTests", Guid.NewGuid().ToString("N"));
        var service = new ImageLibraryService(Path.Combine(root, "application"), Path.Combine(root, "user"));
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 64\"><rect x=\"16\" y=\"8\" width=\"32\" height=\"48\" fill=\"#5b37c8\"/></svg>";

        try
        {
            byte[] webp = SvgWebpAnimationService.Create(
                svg, width: 64, height: 64, frameCount: 8, durationMilliseconds: 90,
                minimumWidthScale: 0.05, loopForever: true, loopCount: 1,
                method: 0, quality: 100, service);

            using Image<Rgba32> decoded = Image.Load<Rgba32>(webp);
            Assert.Equal(8, decoded.Frames.Count);
            Assert.Equal(64, decoded.Width);
            Assert.Equal(64, decoded.Height);
            Assert.Equal((ushort)0, decoded.Metadata.GetWebpMetadata().RepeatCount);
            Assert.Equal((uint)90, decoded.Frames[0].Metadata.GetWebpMetadata().FrameDelay);

            int wideFramePixels = CountOpaquePixelsOnCenterRow(decoded, frameIndex: 0);
            int edgeOnFramePixels = CountOpaquePixelsOnCenterRow(decoded, frameIndex: 2);
            int oppositeWideFramePixels = CountOpaquePixelsOnCenterRow(decoded, frameIndex: 4);
            Assert.True(wideFramePixels > edgeOnFramePixels, $"Expected the edge-on SVG frame to be narrower ({wideFramePixels} vs {edgeOnFramePixels}).");
            Assert.Equal(wideFramePixels, oppositeWideFramePixels);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Create_RejectsDocumentsWithDoctype()
    {
        string root = Path.Combine(Path.GetTempPath(), "ImageInspector.SvgWebpTests", Guid.NewGuid().ToString("N"));
        var service = new ImageLibraryService(Path.Combine(root, "application"), Path.Combine(root, "user"));
        const string svg = "<!DOCTYPE svg [<!ENTITY x SYSTEM \"file:///not-read\">]><svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><text>&x;</text></svg>";

        Assert.Throws<XmlException>(() => SvgWebpAnimationService.Create(
            svg, 32, 32, 2, 100, 0.05, true, 1, 0, 100, service));
    }

    private static int CountOpaquePixelsOnCenterRow(Image<Rgba32> image, int frameIndex)
    {
        int count = 0;
        image.Frames[frameIndex].ProcessPixelRows(accessor =>
        {
            Span<Rgba32> row = accessor.GetRowSpan(image.Height / 2);
            for (int x = 0; x < row.Length; x++)
            {
                if (row[x].A > 0)
                    count++;
            }
        });
        return count;
    }
}
