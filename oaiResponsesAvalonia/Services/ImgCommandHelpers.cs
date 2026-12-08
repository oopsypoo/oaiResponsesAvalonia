using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace oaiResponsesAvalonia.Services;

/// <summary>Parsed command line of an img write command (mkdir, cp, mv, resize, rotate, convert, filter).</summary>
internal sealed class ImgCommandArguments
{
    public List<string> Positionals { get; } = [];
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);

    public string? Value(string name) => Values.TryGetValue(name, out string? value) ? value : null;
    public bool Has(string name) => Flags.Contains(name);

    /// <param name="valueOptions">Maps every accepted spelling (for example "-s", "--size") to its canonical name.</param>
    /// <param name="flagOptions">Same mapping for options without a value.</param>
    public static ImgCommandArguments Parse(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> valueOptions, IReadOnlyDictionary<string, string> flagOptions)
    {
        var result = new ImgCommandArguments();
        for (int index = 0; index < args.Count; index++)
        {
            string argument = args[index];
            if (argument.Length < 2 || argument[0] != '-')
            {
                result.Positionals.Add(argument);
                continue;
            }

            string name = argument;
            string? inlineValue = null;
            int equals = argument.StartsWith("--", StringComparison.Ordinal) ? argument.IndexOf('=') : -1;
            if (equals > 0)
            {
                name = argument[..equals];
                inlineValue = argument[(equals + 1)..];
            }

            if (flagOptions.TryGetValue(name, out string? flag) && inlineValue is null)
            {
                result.Flags.Add(flag);
            }
            else if (valueOptions.TryGetValue(name, out string? canonical))
            {
                string value = inlineValue ?? (index + 1 < args.Count ? args[++index] : throw new InvalidOperationException($"{name} requires a value."));
                if (!result.Values.TryAdd(canonical, value))
                    throw new InvalidOperationException($"{name} was given more than once.");
            }
            else
            {
                throw new InvalidOperationException($"unknown option: {argument}");
            }
        }
        return result;
    }
}

internal sealed record ImgResizeSpec(int? Width, int? Height, double? Percent);

internal static class ImgCommandHelpers
{
    public const int MaximumBatchFiles = 200;
    public const int MaximumDimension = 16384;
    public static readonly string[] FilterNames = ["grayscale", "sepia", "invert", "blur", "sharpen", "brightness", "contrast", "red", "green", "blue", "mixer"];

    private static readonly Regex SingleSide = new(@"^([WwHh])=(\d+)$", RegexOptions.Compiled);
    private static readonly Regex Both = new(@"^(\d+)[xX](\d+)$", RegexOptions.Compiled);
    private static readonly Regex PercentSpec = new(@"^(\d+(?:\.\d+)?)%$", RegexOptions.Compiled);

    private static readonly Regex PreviewReference = new(@"^@(?:(\d+)(?:-(\d+))?|all)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsPreviewReference(string token) => PreviewReference.IsMatch(token);

    public static float[] ParseChannelMatrix(string text)
    {
        string[] parts = text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
        var values = new float[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out values[i]) || !(Math.Abs(values[i]) <= 10f))
                throw new InvalidOperationException($"invalid matrix value '{parts[i]}'; use numbers between -10 and 10.");
        }
        return values.Length == 9 ? values : throw new InvalidOperationException($"the matrix needs exactly 9 values (R'=a,b,c G'=d,e,f B'=g,h,i); got {values.Length}.");
    }

    // Maps @N, @N-M or @all onto zero-based positions in the preview panel list.
    public static int[] ParsePreviewReference(string token, int count)
    {
        Match match = PreviewReference.Match(token);
        if (!match.Success)
            throw new InvalidOperationException($"not a preview reference: {token}");
        if (count == 0)
            throw new InvalidOperationException("the preview panel has no images.");

        if (!match.Groups[1].Success)
            return Enumerable.Range(0, count).ToArray();

        int first = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        int last = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : first;
        if (first < 1 || last < first || last > count)
            throw new InvalidOperationException($"{token} is out of range; the preview panel has {count} image(s) (@1..@{count}).");
        return Enumerable.Range(first - 1, last - first + 1).ToArray();
    }

    public static ImgResizeSpec ParseResizeSpec(string spec, bool exact)
    {
        Match side = SingleSide.Match(spec);
        if (side.Success)
        {
            if (exact)
                throw new InvalidOperationException("--exact needs both sizes, for example -s 512x384.");
            int value = ParseDimension(side.Groups[2].Value);
            return char.ToUpperInvariant(side.Groups[1].Value[0]) == 'W' ? new ImgResizeSpec(value, null, null) : new ImgResizeSpec(null, value, null);
        }

        Match both = Both.Match(spec);
        if (both.Success)
        {
            if (!exact)
                throw new InvalidOperationException("WxH changes the aspect ratio; add --exact, or use -s W=<pixels> / -s H=<pixels> to keep it.");
            return new ImgResizeSpec(ParseDimension(both.Groups[1].Value), ParseDimension(both.Groups[2].Value), null);
        }

        Match percent = PercentSpec.Match(spec);
        if (percent.Success)
        {
            if (exact)
                throw new InvalidOperationException("--exact cannot be combined with a percentage.");
            double value = double.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture);
            if (value <= 0 || value > 1000)
                throw new InvalidOperationException("percentage must be greater than 0 and at most 1000.");
            return new ImgResizeSpec(null, null, value);
        }

        throw new InvalidOperationException("size must be W=<pixels>, H=<pixels>, <percent>% or (with --exact) <width>x<height>.");
    }

    private static int ParseDimension(string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < 1 || value > MaximumDimension)
            throw new InvalidOperationException($"sizes must be between 1 and {MaximumDimension} pixels.");
        return value;
    }

    public static int ScaleDimension(int original, double percent)
    {
        double scaled = Math.Round(original * percent / 100.0);
        if (scaled < 1 || scaled > MaximumDimension)
            throw new InvalidOperationException($"the resulting size must be between 1 and {MaximumDimension} pixels.");
        return (int)scaled;
    }

    /// <summary>Right angles map to lossless rotations; any other angle grows the canvas.</summary>
    public static (int? RightAngle, double? FreeAngle) NormalizeAngle(double angle)
    {
        if (!double.IsFinite(angle))
            throw new InvalidOperationException("angle must be a finite number of degrees.");
        double normalized = ((angle % 360) + 360) % 360;
        if (normalized == 0)
            return (0, null);
        if (normalized is 90 or 180 or 270)
            return ((int)normalized, null);
        return (null, normalized);
    }

    public static IReadOnlyList<int> ParseIcoSizes(string text)
    {
        var sizes = new List<int>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size is < 1 or > 256)
                throw new InvalidOperationException("ICO sizes must be whole numbers from 1 to 256, for example -s 256,128,64.");
            if (!sizes.Contains(size))
                sizes.Add(size);
        }
        if (sizes.Count == 0)
            throw new InvalidOperationException("provide at least one ICO size, for example -s 256,128,64.");
        return sizes;
    }

    public static Rgba32 ParseColor(string text)
    {
        if (!Color.TryParse(text.Trim(), out Color color))
            throw new InvalidOperationException($"unknown colour '{text}'. Use a name such as white or a hex value such as #ffffff.");
        return color.ToPixel<Rgba32>();
    }

    public static int ParseQuality(string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int quality) || quality is < 1 or > 100)
            throw new InvalidOperationException("quality must be a whole number from 1 to 100.");
        return quality;
    }

    /// <summary>Accepts "png", ".png", "jpg", "jpeg", "webp", "bmp" and "ico"; returns the extension with a leading dot.</summary>
    public static string? TryGetFormatExtension(string text)
    {
        return text.TrimStart('.').ToLowerInvariant() switch
        {
            "png" => ".png",
            "jpg" or "jpeg" => ".jpg",
            "webp" => ".webp",
            "bmp" => ".bmp",
            "ico" => ".ico",
            _ => null
        };
    }

    public static string NormalizeExtension(string extension) =>
        extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : extension.ToLowerInvariant();

    public static bool HasInvalidNameCharacters(string name) =>
        name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\');

    /// <summary>Returns stem.ext, or stem_2.ext, stem_3.ext ... for the first name that is free in the directory.</summary>
    public static string GetAutoNumberedPath(string directory, string stem, string extension)
    {
        string candidate = Path.Combine(directory, stem + extension);
        for (int suffix = 2; PathExists(candidate); suffix++)
            candidate = Path.Combine(directory, $"{stem}_{suffix}{extension}");
        return candidate;
    }

    /// <summary>Next free number for "body_NN" names so a later batch continues after earlier ones.</summary>
    public static int GetNextBodyIndex(string directory, string body)
    {
        if (!Directory.Exists(directory))
            return 1;

        var pattern = new Regex("^" + Regex.Escape(body) + @"_(\d+)(?:_\d+)?\.[^.]+$", RegexOptions.IgnoreCase);
        int highest = 0;
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            Match match = pattern.Match(Path.GetFileName(file));
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                highest = Math.Max(highest, index);
        }
        return highest + 1;
    }

    public static string FormatBodyStem(string body, int index, int totalCount)
    {
        int width = Math.Max(2, totalCount.ToString(CultureInfo.InvariantCulture).Length);
        return $"{body}_{index.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')}";
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    public const int MaximumAnimationCanvas = 8192;
    public const int MaximumAnimationFrames = 300;

    /// <summary>
    /// Joins the tokens of a --frames value that the tokenizer split on spaces, e.g. "--frames [a.png, 10, 10], [b.png]"
    /// becomes "--frames=[a.png, 10, 10], [b.png]". The value ends when every bracket is closed and no further frame follows.
    /// </summary>
    public static List<string> JoinFramesArgument(IReadOnlyList<string> args)
    {
        var result = new List<string>(args.Count);
        for (int index = 0; index < args.Count; index++)
        {
            string argument = args[index];
            bool separate = argument == "--frames";
            if (!separate && !argument.StartsWith("--frames=", StringComparison.Ordinal))
            {
                result.Add(argument);
                continue;
            }

            var value = new System.Text.StringBuilder(separate ? string.Empty : argument["--frames=".Length..]);
            if (separate)
            {
                if (index + 1 >= args.Count)
                    throw new InvalidOperationException("--frames requires a value.");
                value.Append(args[++index]);
            }

            while (index + 1 < args.Count)
            {
                string text = value.ToString();
                int depth = text.Count(c => c is '[' or '{') - text.Count(c => c is ']' or '}');
                string next = args[index + 1];
                bool continues = depth > 0 || text.TrimEnd().EndsWith(',') || next.StartsWith('[') || next.StartsWith(',') || next.StartsWith('}');
                if (!continues)
                    break;
                value.Append(' ').Append(args[++index]);
            }

            result.Add("--frames=" + value);
        }
        return result;
    }

    /// <summary>Parses "[img, w, h, x, y, D, B, R], [img2, ...]" (outer braces optional). Trailing and empty fields use defaults.</summary>
    public static IReadOnlyList<ImgAnimationFrameSpec> ParseAnimationFrames(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
            trimmed = trimmed[1..^1].Trim();

        var frames = new List<ImgAnimationFrameSpec>();
        int position = 0;
        while (position < trimmed.Length)
        {
            char current = trimmed[position];
            if (char.IsWhiteSpace(current) || current == ',')
            {
                position++;
                continue;
            }
            if (current != '[')
                throw new InvalidOperationException($"--frames: expected '[' to start frame {frames.Count + 1} but found '{current}'. Format: [image, w, h, x, y, duration, blend, dispose], ...");

            int end = trimmed.IndexOf(']', position);
            if (end < 0)
                throw new InvalidOperationException($"--frames: frame {frames.Count + 1} is missing its closing ']'.");
            frames.Add(ParseAnimationFrame(trimmed[(position + 1)..end], frames.Count + 1));
            position = end + 1;
            if (frames.Count > MaximumAnimationFrames)
                throw new InvalidOperationException($"--frames: an animation can have at most {MaximumAnimationFrames} frames.");
        }

        if (frames.Count < 2)
            throw new InvalidOperationException("--frames: an animation needs at least 2 frames (use plain convert for a single image).");
        return frames;
    }

    private static ImgAnimationFrameSpec ParseAnimationFrame(string body, int number)
    {
        string[] fields = body.Split(',', StringSplitOptions.TrimEntries);
        if (fields.Length > 8)
            throw new InvalidOperationException($"--frames: frame {number} has {fields.Length} fields; the maximum is 8 (image, w, h, x, y, duration, blend, dispose).");
        if (fields[0].Length == 0)
            throw new InvalidOperationException($"--frames: frame {number} needs an image name.");

        string Field(int index) => index < fields.Length ? fields[index] : string.Empty;
        int? width = ParseFrameNumber(Field(1), 1, MaximumAnimationCanvas, "width", number);
        int? height = ParseFrameNumber(Field(2), 1, MaximumAnimationCanvas, "height", number);
        int? x = ParseFrameNumber(Field(3), 0, MaximumAnimationCanvas, "x offset", number);
        int? y = ParseFrameNumber(Field(4), 0, MaximumAnimationCanvas, "y offset", number);
        int? duration = ParseFrameNumber(Field(5), 1, 60000, "duration", number);
        if (width.HasValue != height.HasValue)
            throw new InvalidOperationException($"--frames: frame {number} must give both width and height, or neither (neither fits the image to the canvas and centres it).");
        if (width is null && (x.HasValue || y.HasValue))
            throw new InvalidOperationException($"--frames: frame {number} has an offset but no width/height; give the size too.");

        return new ImgAnimationFrameSpec(fields[0].Trim('"', '\''), width, height, x ?? 0, y ?? 0, duration,
            ParseFrameBoolean(Field(6), "blend", number), ParseFrameBoolean(Field(7), "dispose", number));
    }

    private static int? ParseFrameNumber(string text, int minimum, int maximum, string name, int number)
    {
        if (text.Length == 0)
            return null;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < minimum || value > maximum)
            throw new InvalidOperationException($"--frames: frame {number} {name} must be a whole number from {minimum} to {maximum}.");
        return value;
    }

    private static bool? ParseFrameBoolean(string text, string name, int number) => text.ToLowerInvariant() switch
    {
        "" => null,
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw new InvalidOperationException($"--frames: frame {number} {name} must be 0/1 or true/false.")
    };

    public static (int Width, int Height) ParseCanvasSize(string text)
    {
        Match match = Both.Match(text.Trim());
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int width) || width is < 1 or > MaximumAnimationCanvas ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int height) || height is < 1 or > MaximumAnimationCanvas)
            throw new InvalidOperationException($"--canvas must be <width>x<height> with each side from 1 to {MaximumAnimationCanvas}, for example 480x480.");
        return (width, height);
    }

    /// <summary>"forever", "true" or 0 loop endlessly; "false" plays through once; a number from 1 to 10000 repeats that many times.</summary>
    public static (bool Forever, int Count) ParseLoop(string text)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "forever" or "true" or "0":
                return (true, 1);
            case "false":
                return (false, 1);
        }
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count is < 1 or > 10000)
            throw new InvalidOperationException("--loop must be forever, true, false, or a repeat count from 1 to 10000.");
        return (false, count);
    }

    public static int ParseBoundedInteger(string text, int minimum, int maximum, string name)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < minimum || value > maximum)
            throw new InvalidOperationException($"{name} must be a whole number from {minimum} to {maximum}.");
        return value;
    }
}

internal sealed record ImgAnimationFrameSpec(
    string Image, int? Width, int? Height, int XOffset, int YOffset, int? DurationMilliseconds, bool? AlphaBlend, bool? DisposeAfterFrame);
