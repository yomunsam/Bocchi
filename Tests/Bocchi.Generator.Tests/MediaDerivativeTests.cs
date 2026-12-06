using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Bocchi.Generator.ContentGraph;
using Bocchi.Generator.Media;
using Bocchi.Generator.Pipeline;
using Bocchi.Generator.Sinks;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Bocchi.Generator.Tests;

/// <summary>从真实像素开始验证派生缓存、主题输入、最终 HTML 和订阅输出。</summary>
public sealed class MediaDerivativeTests
{
    // 不对称四色象限让镜像与旋转在宽高相同时仍可区分。
    private static readonly SKColor[] Corners = [SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.Yellow];

    [Theory]
    [InlineData(1, "ABCD")]
    [InlineData(2, "BADC")]
    [InlineData(3, "DCBA")]
    [InlineData(4, "CDAB")]
    [InlineData(5, "ACBD")]
    [InlineData(6, "CADB")]
    [InlineData(7, "DBCA")]
    [InlineData(8, "BDAC")]
    public async Task Orientation_NormalizesDimensionsAndCornerPixels(int orientation, string cornerOrder)
    {
        using var fixture = new TestWorkspaceFixture();
        var jpeg = CreateImage(800, 600, SKEncodedImageFormat.Jpeg);
        // APP1/Exif，带一个小端 TIFF IFD 项（0x0112 = Orientation）。
        byte[] exif = [0xff, 0xe1, 0, 34, 69, 120, 105, 102, 0, 0, 73, 73, 42, 0, 8, 0, 0, 0,
            1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0];
        var asset = MakeAsset(fixture, "portrait.jpg", [.. jpeg.AsSpan(0, 2), .. exif, .. jpeg.AsSpan(2)]);
        using var source = SKCodec.Create(asset.SourceAbsolutePath);
        ((int)source.EncodedOrigin).Should().Be(orientation);
        var warnings = new List<string>();
        var output = await Process(fixture, asset, warnings);
        warnings.Should().BeEmpty();
        var (width, height) = orientation > 4 ? (600, 800) : (800, 600);
        output.Width.Should().Be(width);
        output.Height.Should().Be(height);
        var fullSize = output.Variants.Single(v => v.Width == width);
        var path = Path.Combine(fixture.Layout.DerivativesDirectory, asset.Sha256, Path.GetFileName(fullSize.Path));
        VerifyWebp(path, width, height);
        using var bitmap = SKBitmap.Decode(path);
        var positions = new[] { (1, 1), (3, 1), (1, 3), (3, 3) };
        for (var i = 0; i < positions.Length; i++)
        {
            var actual = bitmap.GetPixel(positions[i].Item1 * width / 4, positions[i].Item2 * height / 4);
            var expected = Corners[cornerOrder[i] - 'A'];
            Math.Abs(actual.Red - expected.Red).Should().BeLessThan(16);
            Math.Abs(actual.Green - expected.Green).Should().BeLessThan(16);
            Math.Abs(actual.Blue - expected.Blue).Should().BeLessThan(16);
        }
    }

    [Fact]
    public async Task Webp_SkipsFullSizeAndPreservesAnimatedFrames()
    {
        using var fixture = new TestWorkspaceFixture();
        var warnings = new List<string>();
        var single = MakeAsset(fixture, "static.webp", CreateImage(640, 320, SKEncodedImageFormat.Webp));
        var result = await Process(fixture, single, warnings);
        result.Variants.Select(v => v.Width).Should().Equal(480);
        var small = MakeAsset(fixture, "small.webp", CreateImage(320, 160, SKEncodedImageFormat.Webp));
        var smallResult = await Process(fixture, small, warnings);
        smallResult.Width.Should().Be(320);
        smallResult.Variants.Should().BeEmpty();

        var animation = MakeAsset(fixture, "motion.webp", CreateAnimatedWebp());
        using var codec = SKCodec.Create(animation.SourceAbsolutePath);
        codec.FrameCount.Should().Be(2);
        var animated = await Process(fixture, animation, warnings);
        animated.Width.Should().Be(640);
        animated.Height.Should().Be(320);
        animated.Variants.Should().BeEmpty();
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task AnimatedPng_PreservesBothFramesWithoutEncodingAStill()
    {
        using var fixture = new TestWorkspaceFixture();
        // 标准 APNG：32×16 红、蓝两帧，各 100 ms。首帧用 IDAT，下一帧用 fdAT。
        var bytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAACAAAAAQCAIAAAD4YuoOAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAAgAAAAEAAAAAAAAAAAAAEACgAAVoCCOwAAAB5JREFUeJxj+M/AQFNEW9NHLRi1YNSCUQtGLaASAgBOxP4QuCjQrwAAABpmY1RMAAAAAQAAACAAAAAQAAAAAAAAAAAAAQAKAADN82jvAAAAIGZkQVQAAAACeJxjYGD4T2M0asGoBaMWjFowasEQsAAAUoj+EGpFijoAAAAASUVORK5CYII=");
        var asset = MakeAsset(fixture, "animated.png", bytes);
        var warnings = new List<string>();
        var result = await Process(fixture, asset, warnings);
        result.Width.Should().Be(32);
        result.Height.Should().Be(16);
        result.Variants.Should().BeEmpty();
        File.ReadAllBytes(result.SourceAbsolutePath).Should().Equal(bytes);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task ColdCache_SameHashAcrossConcurrentRequestsPublishesCompleteFiles()
    {
        using var fixture = new TestWorkspaceFixture();
        var bytes = CreateImage(1024, 512, SKEncodedImageFormat.Png);
        var assets = Enumerable.Range(0, 6).Select(i => MakeAsset(fixture, $"copy-{i}.png", bytes)).ToArray();
        var cache = Path.Combine(fixture.Layout.DerivativesDirectory, assets[0].Sha256);
        Directory.Exists(cache).Should().BeFalse();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = assets.Select(async asset =>
        {
            await start.Task;
            var warnings = new List<string>();
            var result = await Process(fixture, asset, warnings);
            warnings.Should().BeEmpty();
            return result;
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(requests);
        foreach (var result in results)
        {
            result.Variants.Select(v => v.Width).Should().Equal(480, 960, 1024);
            foreach (var variant in result.Variants)
            {
                var path = Path.Combine(cache, Path.GetFileName(variant.Path));
                Hash(File.ReadAllBytes(path)).Should().Be(variant.Sha256);
                VerifyWebp(path, variant.Width, variant.Width / 2);
            }
        }
        Directory.GetFiles(cache).Select(Path.GetFileName).Should()
            .BeEquivalentTo("meta.json", "w480.webp", "w960.webp", "w1024.webp");
        using var meta = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(cache, "meta.json")));
        meta.RootElement.GetProperty("variants").GetArrayLength().Should().Be(3);
    }

    [Fact]
    public async Task Cache_SameLengthWrongBytesAreRegenerated()
    {
        using var fixture = new TestWorkspaceFixture();
        var asset = MakeAsset(fixture, "damaged-cache.jpg", CreateImage(600, 400, SKEncodedImageFormat.Jpeg));
        var warnings = new List<string>();
        var first = await Process(fixture, asset, warnings);
        var variant = first.Variants.Single(v => v.Width == 480);
        var path = Path.Combine(fixture.Layout.DerivativesDirectory, asset.Sha256, Path.GetFileName(variant.Path));
        var original = File.ReadAllBytes(path);
        var damaged = (byte[])original.Clone();
        damaged[damaged.Length / 2] ^= 0xff;
        File.WriteAllBytes(path, damaged);

        var next = await Process(fixture, asset, warnings);
        next.Variants.Single(v => v.Width == 480).Sha256.Should().Be(Hash(original));
        File.ReadAllBytes(path).Should().Equal(original);
        VerifyWebp(path, 480, 320);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task DecodeFailure_WarnsEvenWhenCodecCanReadTheHeader()
    {
        using var fixture = new TestWorkspaceFixture();
        var png = CreateImage(800, 600, SKEncodedImageFormat.Png);
        var dataOffset = png.AsSpan().IndexOf("IDAT"u8) + 4;
        var asset = MakeAsset(fixture, "truncated.png", png[..(dataOffset + 20)]);
        using var header = SKCodec.Create(asset.SourceAbsolutePath);
        header.Should().NotBeNull();
        header.Info.Width.Should().Be(800);
        var warnings = new List<string>();
        var result = await Process(fixture, asset, warnings);
        result.Width.Should().BeNull();
        result.Height.Should().BeNull();
        result.Variants.Should().BeEmpty();
        warnings.Should().Contain(message => message.Contains("truncated.png", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Build_PublishesResponsiveMediaAndReusesOnlyIntactCache()
    {
        using var fixture = new TestWorkspaceFixture();
        var workspace = fixture.Layout.Workspace;
        var post = Path.Combine(workspace.PostsDirectory, "2025", "hello");
        var work = Path.Combine(workspace.WorksDirectory, "2025", "studio");
        var jpeg = CreateImage(600, 400, SKEncodedImageFormat.Jpeg);
        var png = CreateImage(2000, 1000, SKEncodedImageFormat.Png);
        File.WriteAllBytes(Path.Combine(post, "assets", "c.jpg"), jpeg);
        File.WriteAllText(Path.Combine(post, "index.md"), """
            ---
            title: Hello
            status: Published
            publishedAt: 2025-03-14T08:00:00Z
            cover: assets/c.jpg
            ---
            ![JPEG](assets/c.jpg)
            ![Broken](assets/broken.jpg)
            ![Vector](assets/vector.svg)
            ![GIF](assets/pixel.gif)
            ![Animated](assets/animated.webp)
            """);
        var fallback = new Dictionary<string, byte[]>
        {
            ["broken.jpg"] = [0xff, 0xd8, 0xff, 0, 7],
            ["vector.svg"] = "<svg xmlns='http://www.w3.org/2000/svg' width='1' height='1'/>"u8.ToArray(),
            ["pixel.gif"] = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="),
            ["animated.webp"] = CreateAnimatedWebp(),
        };
        foreach (var (name, bytes) in fallback) File.WriteAllBytes(Path.Combine(post, "assets", name), bytes);
        Directory.CreateDirectory(Path.Combine(work, "assets"));
        File.WriteAllBytes(Path.Combine(work, "assets", "hero.png"), png);
        File.WriteAllText(Path.Combine(work, "index.md"),
            "---\ntitle: Studio\nstatus: Published\ncover: assets/hero.png\n---\n![Studio](assets/hero.png)\n");
        var friendsAssets = Directory.CreateDirectory(Path.Combine(workspace.FriendsDirectory, "assets"));
        File.WriteAllBytes(Path.Combine(friendsAssets.FullName, "face.jpg"), jpeg);
        File.WriteAllText(workspace.FriendsFile, """
            friends:
              - name: Pixel friend
                url: https://friend.example/
                avatar: assets/face.jpg
            """);
        File.WriteAllText(workspace.SiteSettingsFile, """
            title: Camera
            defaultTitle: Camera
            language: zh-CN
            timeZone: UTC
            baseUrl: https://camera.example/sub/
            defaultThemeId: bocchi-mono
            enableRss: true
            """);
        var before = SnapshotWorkspace(workspace.Root);
        var build = await Build(fixture);
        build.Logs.Should().Contain(log => log.Level == BuildLogLevel.Warning && log.Message.Contains("broken.jpg", StringComparison.Ordinal));

        VerifyMedia(fixture, "posts.json", jpeg, 600, 400, [480, 600]);
        VerifyMedia(fixture, "works.json", png, 2000, 1000, [480, 960, 1600, 2000]);
        var output = fixture.Layout.PublicOutputDirectory;
        foreach (var (name, bytes) in fallback)
        {
            var original = Path.Combine(output, "media", "posts", "2025", "hello", name);
            File.ReadAllBytes(original).Should().Equal(bytes);
            Directory.Exists(Path.Combine(output, "media", "_derived", Hash(bytes)[..16])).Should().BeFalse();
        }
        using var posts = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Layout.ThemeInputDirectory, "posts.json")));
        var references = posts.RootElement.GetProperty("data")[0].GetProperty("media").EnumerateArray()
            .ToDictionary(m => Path.GetFileName(m.GetProperty("path").GetString()!), StringComparer.Ordinal);
        references["animated.webp"].GetProperty("width").GetInt32().Should().Be(640);
        references["animated.webp"].GetProperty("height").GetInt32().Should().Be(320);
        foreach (var name in fallback.Keys)
        {
            var reference = references[name];
            if (name != "animated.webp")
                reference.TryGetProperty("width", out _).Should().BeFalse();
            reference.TryGetProperty("variants", out _).Should().BeFalse();
        }

        var article = File.ReadAllText(Path.Combine(output, "posts", "2025", "hello", "index.html"));
        VerifyPicture(article, "c.jpg", 600, 400, Hash(jpeg));
        foreach (var name in fallback.Keys) article.Should().Contain($"media/posts/2025/hello/{name}");
        VerifyPicture(File.ReadAllText(Path.Combine(output, "works", "index.html")), "hero.png", 2000, 1000, Hash(png));
        VerifyPicture(File.ReadAllText(Path.Combine(output, "friends", "index.html")), "face.jpg", 600, 400, Hash(jpeg));

        XNamespace atom = "http://www.w3.org/2005/Atom";
        var feed = XDocument.Load(Path.Combine(output, "feed.xml"));
        var body = feed.Descendants(atom + "entry").Single(x => (string?)x.Element(atom + "title") == "Hello").Element(atom + "content")!.Value;
        var feedPicture = VerifyPicture(body, "c.jpg", 600, 400, Hash(jpeg));
        foreach (Match img in Regex.Matches(body, @"<img\b[^>]*\bsrc=""([^""]+)"""))
            img.Groups[1].Value.Should().StartWith("https://camera.example/sub/media/");
        var candidates = Attr(feedPicture, "srcset").Split(',', StringSplitOptions.TrimEntries);
        candidates.Should().HaveCount(2);
        foreach (var candidate in candidates)
            candidate.Should().StartWith($"https://camera.example/sub/media/_derived/{Hash(jpeg)[..16]}/");

        var directory = Path.Combine(fixture.Layout.DerivativesDirectory, Hash(jpeg));
        var sentinel = new DateTime(2002, 2, 2, 2, 2, 2, DateTimeKind.Utc);
        foreach (var file in Directory.GetFiles(directory)) File.SetLastWriteTimeUtc(file, sentinel);
        await Build(fixture);
        Directory.GetFiles(directory).Should().OnlyContain(file => File.GetLastWriteTimeUtc(file) == sentinel);
        var empty = Path.Combine(directory, "w480.webp");
        File.WriteAllBytes(empty, []);
        await Build(fixture);
        VerifyWebp(empty, 480, 320);
        SnapshotWorkspace(workspace.Root).Should().Equal(before);
    }

    private static string[] SnapshotWorkspace(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => $"{Path.GetRelativePath(root, path)} {Hash(File.ReadAllBytes(path))}").ToArray();

    private static async Task<BuildResult> Build(TestWorkspaceFixture fixture)
    {
        var result = await fixture.Services.GetRequiredService<GeneratorPipeline>().RunAsync(
            new BuildOptions { DisableUpToDateShortCircuit = true }, new FileSystemBuildSink(fixture.Layout),
            "bocchi-mono", "0.0.0-test", TestContext.Current.CancellationToken);
        result.Status.Should().Be(BuildStatus.Succeeded, "{0}", string.Join('\n', result.Logs.Select(log => log.Message)));
        return result;
    }

    private static void VerifyMedia(TestWorkspaceFixture fixture, string file, byte[] original, int width, int height, int[] widths)
    {
        var sha = Hash(original);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Layout.ThemeInputDirectory, file)));
        var item = doc.RootElement.GetProperty("data")[0];
        var cover = item.GetProperty("cover");
        var media = item.GetProperty("media").EnumerateArray().Single(m => m.GetProperty("path").GetString() == cover.GetProperty("path").GetString());
        foreach (var reference in new[] { cover, media })
        {
            reference.GetProperty("width").GetInt32().Should().Be(width);
            reference.GetProperty("height").GetInt32().Should().Be(height);
            var variants = reference.GetProperty("variants").EnumerateArray().ToArray();
            variants.Select(v => v.GetProperty("width").GetInt32()).Should().Equal(widths);
            foreach (var variant in variants)
            {
                var w = variant.GetProperty("width").GetInt32();
                var h = variant.GetProperty("height").GetInt32();
                h.Should().Be(w * height / width);
                variant.GetProperty("format").GetString().Should().Be("webp");
                variant.GetProperty("path").GetString().Should().Be($"/media/_derived/{sha[..16]}/w{w}.webp");
            }
        }
        var cacheDir = Path.Combine(fixture.Layout.DerivativesDirectory, sha);
        var publicDir = Path.Combine(fixture.Layout.PublicOutputDirectory, "media", "_derived", sha[..16]);
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(cacheDir, "meta.json")));
        meta.RootElement.GetProperty("pipelineVersion").GetString().Should().NotBeNullOrWhiteSpace();
        meta.RootElement.GetProperty("originalWidth").GetInt32().Should().Be(width);
        meta.RootElement.GetProperty("originalHeight").GetInt32().Should().Be(height);
        var names = widths.Select(w => $"w{w}.webp").ToArray();
        Directory.GetFiles(publicDir).Select(Path.GetFileName).Should().BeEquivalentTo(names);
        Directory.GetFiles(cacheDir).Select(Path.GetFileName).Should().BeEquivalentTo(names.Append("meta.json"));
        foreach (var w in widths)
        {
            var cache = Path.Combine(cacheDir, $"w{w}.webp");
            VerifyWebp(cache, w, w * height / width);
            File.ReadAllBytes(Path.Combine(publicDir, $"w{w}.webp")).Should().Equal(File.ReadAllBytes(cache));
        }
    }

    private static string VerifyPicture(string html, string originalName, int width, int height, string sha)
    {
        var picture = Regex.Matches(html, @"<picture\b[^>]*>.*?</picture>", RegexOptions.Singleline)
            .Select(m => m.Value).First(p => p.Contains(originalName, StringComparison.Ordinal));
        var img = Regex.Match(picture, @"<img\b[^>]*>").Value;
        Attr(img, "width").Should().Be(width.ToString(CultureInfo.InvariantCulture));
        Attr(img, "height").Should().Be(height.ToString(CultureInfo.InvariantCulture));
        Attr(picture, "type").Should().Be("image/webp");
        Attr(picture, "srcset").Should().Contain($"media/_derived/{sha[..16]}/w480.webp 480w");
        return picture;
    }

    private static string Attr(string tag, string name) => Regex.Match(tag, $@"\b{name}=""([^""]+)""").Groups[1].Value;

    private static void VerifyWebp(string file, int width, int height)
    {
        using var codec = SKCodec.Create(file);
        codec.EncodedFormat.Should().Be(SKEncodedImageFormat.Webp);
        codec.EncodedOrigin.Should().Be(SKEncodedOrigin.TopLeft);
        (codec.Info.Width, codec.Info.Height).Should().Be((width, height));
        File.ReadAllBytes(file).AsSpan().IndexOf("EXIF"u8).Should().Be(-1);
    }

    private static MediaAsset MakeAsset(TestWorkspaceFixture fixture, string name, byte[] bytes)
    {
        var path = Path.Combine(fixture.Root, name);
        File.WriteAllBytes(path, bytes);
        return new MediaAsset { SourceAbsolutePath = path, SiteRelativePath = "/media/" + name, Sha256 = Hash(bytes),
            ContentType = name.EndsWith(".jpg", StringComparison.Ordinal) ? "image/jpeg" : "image/" + Path.GetExtension(name)[1..], SizeBytes = bytes.Length };
    }

    private static Task<MediaAsset> Process(TestWorkspaceFixture fixture, MediaAsset asset, List<string> warnings)
        => fixture.Services.GetRequiredService<MediaDerivativeProcessor>().ProcessAsync(asset, warnings.Add, TestContext.Current.CancellationToken);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] CreateImage(int width, int height, SKEncodedImageFormat format, int colorOffset = 0)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        for (var i = 0; i < Corners.Length; i++)
        {
            paint.Color = Corners[(i + colorOffset) % Corners.Length];
            canvas.DrawRect(i % 2 * width / 2, i / 2 * height / 2, width / 2, height / 2, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 95);
        return data.ToArray();
    }

    /// <summary>用两张真实编码的 WebP 生成 RIFF 动画；ANMF 封装原始 VP8 帧块。</summary>
    private static byte[] CreateAnimatedWebp()
    {
        const int width = 640, height = 320;
        using var body = new MemoryStream();
        body.Write("WEBP"u8);
        byte[] header = new byte[10];
        header[0] = 2; // VP8X 的动画标志。
        Set24(header, 4, width - 1);
        Set24(header, 7, height - 1);
        WriteChunk(body, "VP8X", header);
        WriteChunk(body, "ANIM", new byte[6]);
        for (var i = 0; i < 2; i++)
        {
            var webp = CreateImage(width, height, SKEncodedImageFormat.Webp, i);
            var frame = new byte[16];
            Set24(frame, 6, width - 1);
            Set24(frame, 9, height - 1);
            Set24(frame, 12, 100);
            // 跳过 RIFF/WEBP 容器头；两个输入均为不透明图像。
            WriteChunk(body, "ANMF", [.. frame, .. webp.AsSpan(12)]);
        }
        using var riff = new MemoryStream();
        WriteChunk(riff, "RIFF", body.ToArray());
        return riff.ToArray();
    }

    private static void Set24(byte[] bytes, int index, int value)
    {
        bytes[index] = (byte)value;
        bytes[index + 1] = (byte)(value >> 8);
        bytes[index + 2] = (byte)(value >> 16);
    }

    private static void WriteChunk(Stream stream, string name, byte[] contents)
    {
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes(name));
        writer.Write(contents.Length);
        writer.Write(contents);
        if ((contents.Length & 1) != 0) writer.Write((byte)0);
    }
}
