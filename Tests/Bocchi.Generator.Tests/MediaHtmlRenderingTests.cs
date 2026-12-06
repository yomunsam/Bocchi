using System.Text.Json;
using Bocchi.Generator.Pipeline;
using Bocchi.Generator.Sinks;
using Bocchi.Generator.State;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Bocchi.Generator.Tests;

/// <summary>真实构建保护作者的 picture、显式图片属性和正文中的类 HTML 文本。</summary>
public sealed class MediaHtmlRenderingTests
{
    [Fact]
    public async Task FullBuild_EnhancesOnlyRegisteredImageTagsAndPreservesAuthoredPictures()
    {
        using var fixture = new TestWorkspaceFixture();
        var token = TestContext.Current.CancellationToken;
        var dir = Path.Combine(fixture.Layout.Workspace.PostsDirectory, "2025", "hello");
        using (var bitmap = new SKBitmap(600, 400))
        {
            bitmap.Erase(SKColors.Coral);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85);
            using var output = File.Create(Path.Combine(dir, "assets/c.jpg"));
            encoded.SaveTo(output);
        }
        const string url = "/media/posts/2025/hello/c.jpg";
        await File.AppendAllTextAsync(Path.Combine(dir, "index.md"), $$"""

            <picture><source srcset="https://example.com/a.webp 1x"><IMG SRC='{{url}}?v=2' WIDTH='300' loading="eager" decoding=sync alt="2 > 1"></picture>

            <img data-src="{{url}}" src="//external.example/a.jpg">

            <!-- <img src="{{url}}"> -->
            <textarea><img src="{{url}}"></textarea>
            """, token);
        var pipeline = fixture.Services.GetRequiredService<GeneratorPipeline>();
        var result = await pipeline.RunAsync(new BuildOptions { Mode = BuildMode.FullBuild },
            new FileSystemBuildSink(fixture.Layout), null, "test", token);
        result.Status.Should().Be(BuildStatus.Succeeded);
        var json = await File.ReadAllTextAsync(Path.Combine(fixture.Layout.ThemeInputDirectory, "posts.json"), token);
        using var posts = JsonDocument.Parse(json);
        var html = posts.RootElement.GetProperty("data")[0].GetProperty("html").GetString()!;
        html.Should().Contain("""<picture><source type="image/webp" srcset="/media/_derived/""")
            .And.Contain("""480w, /media/_derived/""").And.Contain("600w\" sizes=\"(max-width: 760px) 100vw, 720px\"");
        html.Should().Contain("width=\"600\" height=\"400\" loading=\"lazy\" decoding=\"async\"");
        html.Should().Contain($"""<picture><source srcset="https://example.com/a.webp 1x"><IMG SRC='{url}?v=2' WIDTH='300' loading="eager" decoding=sync alt="2 > 1" height="400"></picture>""");
        html.Should().Contain($"""<img data-src="{url}" src="//external.example/a.jpg">""")
            .And.Contain($"""<!-- <img src="{url}"> -->""")
            .And.Contain($"""<textarea><img src="{url}"></textarea>""");
    }
}
