namespace Bocchi.Generator.ContentGraph;

/// <summary>
/// 站点视角的媒体资源条目。
/// </summary>
/// <remarks>
/// 一个媒体资源由"绝对源路径"唯一标识；不同 Owner 引用同一个文件时只产生一份 <see cref="MediaAsset"/>。
/// 站点路径方案参见 <c>Docs/Milestones/M3/M3.md §3.4</c>。
/// </remarks>
public sealed record MediaAsset
{
    /// <summary>源媒体文件的绝对路径（在本机文件系统中）。</summary>
    public required string SourceAbsolutePath { get; init; }

    /// <summary>站点根相对路径（以 <c>/</c> 开头、<c>/</c> 归一化），例如 <c>/media/posts/2026/hello/cover.jpg</c>。</summary>
    public required string SiteRelativePath { get; init; }

    /// <summary>SHA-256 内容指纹（小写十六进制）。</summary>
    public required string Sha256 { get; init; }

    /// <summary>MIME 类型，未知时回退到 <c>application/octet-stream</c>。</summary>
    public required string ContentType { get; init; }

    /// <summary>文件字节大小。</summary>
    public required long SizeBytes { get; init; }

    /// <summary>原图按 EXIF 方向归一化后的宽度，单位为像素。</summary>
    public int? Width { get; init; }

    /// <summary>原图按 EXIF 方向归一化后的高度，单位为像素。</summary>
    public int? Height { get; init; }

    /// <summary>已生成的响应式变体，按宽度升序排列。</summary>
    public IReadOnlyList<MediaVariant> Variants { get; init; } = [];

    /// <summary>按引用路径查找资产，重复路径与输出端一样采用最后一项。</summary>
    internal static Dictionary<string, MediaAsset> IndexBySitePath(IReadOnlyList<MediaAsset> assets)
    {
        var index = new Dictionary<string, MediaAsset>(assets.Count, StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            index[asset.SiteRelativePath] = asset;
        }

        return index;
    }
}

/// <summary>可发布的响应式媒体变体。</summary>
public sealed record MediaVariant
{
    /// <summary>站点根相对的输出路径。</summary>
    public required string Path { get; init; }

    /// <summary>派生缓存中的绝对路径，仅供生成器读取文件。</summary>
    internal string CacheAbsolutePath { get; init; } = string.Empty;

    /// <summary>媒体格式标识，如 <c>webp</c>。</summary>
    public required string Format { get; init; }

    /// <summary>变体宽度，单位为像素。</summary>
    public required int Width { get; init; }

    /// <summary>变体高度，单位为像素。</summary>
    public required int Height { get; init; }

    /// <summary>变体内容的 SHA-256 指纹。</summary>
    public required string Sha256 { get; init; }

    /// <summary>文件字节大小。</summary>
    public required long SizeBytes { get; init; }

    /// <summary>输出 MIME 类型。</summary>
    public required string ContentType { get; init; }
}
