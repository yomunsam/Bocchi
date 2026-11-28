using System.Text.Json;

using Bocchi.Generator.ContentGraph;
using Bocchi.Generator.Pipeline;
using Bocchi.Generator.ThemeInputs;
using Bocchi.Workspace.Scanning;

using Microsoft.Extensions.DependencyInjection;

namespace Bocchi.Generator.Tests;

/// <summary>验证分类稳定标识和旧名称的解析顺序及主题输入。</summary>
public sealed class CategoryContractTests
{
    [Theory]
    [InlineData("essays")]
    [InlineData("ESSAYS")]
    [InlineData("生活随笔")]
    public async Task PostCategory_PrefersAllSlugsOverNamesAndSurvivesRename(string category)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var fixture = new TestWorkspaceFixture();
        var postFile = Path.Combine(fixture.Layout.Workspace.PostsDirectory, "2025", "hello", "index.md");
        var post = await File.ReadAllTextAsync(postFile, cancellationToken);
        await File.WriteAllTextAsync(postFile, post.Replace("tags: [a, b]", $"category: {category}", StringComparison.Ordinal), cancellationToken);
        var scan = await fixture.Services.GetRequiredService<ContentScanner>().ScanAsync(cancellationToken);
        var graph = fixture.Services.GetRequiredService<ContentGraphBuilder>().Build(scan, new ContentGraphOptions
        {
            FriendsDirectoryAbsolute = fixture.Layout.Workspace.FriendsDirectory,
            PostCategories =
            [
                new BuildCategoryNode { Id = "other", Name = "Essays", Slug = "other" },
                new BuildCategoryNode
                {
                    Id = "essays",
                    Name = "生活随笔",
                    Slug = "essays",
                    LocalizedNames = new Dictionary<string, string> { ["en-US"] = "Essays" },
                },
            ],
        });

        graph.Posts.Should().ContainSingle().Which.CategorySlug.Should().Be("essays");
        graph.PostCategories.Select(node => (node.Slug, node.Count)).Should().Equal(("other", 0), ("essays", 1));
        graph.PostCategories.Single(node => node.Slug == "essays").LocalizedNames!["en-US"].Should().Be("Essays");

        var writer = fixture.Services.GetRequiredService<ThemeInputWriter>();
        var (_, bytes) = writer.Build(graph, "bocchi-mono", BuildMode.FullBuild, "test", false, null)
            .Single(output => output.Artifact.Path == "/post-categories.json");
        using var envelope = JsonDocument.Parse(bytes);
        var exported = envelope.RootElement.GetProperty("data").EnumerateArray()
            .Single(node => node.GetProperty("slug").GetString() == "essays");
        exported.GetProperty("localizedNames").GetProperty("en-US").GetString().Should().Be("Essays");
    }
}
