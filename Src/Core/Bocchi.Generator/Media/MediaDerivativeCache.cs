using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

using Bocchi.Generator.ContentGraph;
using Bocchi.Generator.Utilities;
using Bocchi.Workspace;

using SkiaSharp;

namespace Bocchi.Generator.Media;

/// <summary>按源文件 SHA-256 保存派生图，最后以原子替换发布元数据。</summary>
internal sealed class MediaDerivativeCache(BocchiDataLayout layout)
{
    /// <summary>改变编码参数或档位时，同步使派生缓存和构建指纹失效。</summary>
    internal const string PipelineVersion = "v2";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly int[] TargetWidths = [480, 960, 1600];
    private const int WebpMaxDimension = 16383;

    private string DirectoryFor(MediaAsset asset) => Path.Combine(layout.DerivativesDirectory, asset.Sha256);

    internal async Task<MediaAsset?> TryReadAsync(
        MediaAsset asset, SKEncodedImageFormat sourceFormat, CancellationToken cancellationToken)
    {
        var directory = DirectoryFor(asset);
        var metadataPath = Path.Combine(directory, "meta.json");
        if (!File.Exists(metadataPath))
        {
            return null;
        }

        try
        {
            await using var stream = OpenCacheFile(metadataPath);
            var metadata = await JsonSerializer.DeserializeAsync<MediaCacheMetadata>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            if (metadata?.PipelineVersion != PipelineVersion || metadata.SourceSha256 != asset.Sha256
                || metadata.SourceFormat != sourceFormat.ToString() || metadata.OriginalWidth <= 0 || metadata.OriginalHeight <= 0
                || metadata.Variants is null)
            {
                return null;
            }

            var sizes = PlanVariants(metadata.OriginalWidth, metadata.OriginalHeight, sourceFormat, metadata.IsAnimated);
            if (metadata.Variants.Count != sizes.Count)
            {
                return null;
            }

            for (var i = 0; i < sizes.Count; i++)
            {
                var variant = metadata.Variants[i];
                var (width, height) = sizes[i];
                if (variant is null || variant.Width != width || variant.Height != height || variant.SizeBytes <= 0
                    || variant.Sha256 is not { Length: 64 } || !variant.Sha256.All(Uri.IsHexDigit))
                {
                    return null;
                }

                if (!await MatchesVariantAsync(Path.Combine(directory, FileName(width)), variant, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }
            }

            return AttachMetadata(asset, metadata.OriginalWidth, metadata.OriginalHeight, metadata.Variants);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 旧版本、并发失效或截断的缓存都可从原图重建。
            return null;
        }
    }

    internal async Task PublishVariantAsync(
        MediaAsset asset, MediaCacheVariant variant, SKData encoded, CancellationToken cancellationToken)
    {
        var path = Path.Combine(DirectoryFor(asset), FileName(variant.Width));
        try
        {
            await WriteAtomicallyAsync(path, (stream, _) =>
            {
                encoded.SaveTo(stream);
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Windows 可能禁止替换正在由 Sink 读取的路径。并发写入结果逐字节匹配时可以复用。
            if (!await MatchesVariantAsync(path, variant, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }
    }

    internal async Task<MediaAsset> PublishAsync(
        MediaAsset asset,
        SKEncodedImageFormat sourceFormat,
        bool animated,
        int width,
        int height,
        IReadOnlyList<MediaCacheVariant> variants,
        CancellationToken cancellationToken)
    {
        var metadata = new MediaCacheMetadata(PipelineVersion, asset.Sha256, sourceFormat.ToString(), animated, width, height, variants);
        var path = Path.Combine(DirectoryFor(asset), "meta.json");
        await WriteAtomicallyAsync(path, (stream, ct) => JsonSerializer.SerializeAsync(stream, metadata, JsonOptions, ct), cancellationToken)
            .ConfigureAwait(false);
        return AttachMetadata(asset, width, height, variants);
    }

    private static string FileName(int width)
        => string.Create(CultureInfo.InvariantCulture, $"w{width}.webp");

    /// <summary>缓存校验和编码共用同一份尺寸计划，避免接受缺档或放大的旧清单。</summary>
    internal static List<(int Width, int Height)> PlanVariants(
        int originalWidth, int originalHeight, SKEncodedImageFormat sourceFormat, bool animated)
    {
        var sizes = new List<(int, int)>();
        if (animated)
        {
            return sizes;
        }

        foreach (var width in TargetWidths)
        {
            if (width >= originalWidth)
            {
                break;
            }

            var height = (int)Math.Max(1, ((long)originalHeight * width + originalWidth / 2) / originalWidth);
            if (height <= WebpMaxDimension)
            {
                sizes.Add((width, height));
            }
        }

        if (sourceFormat != SKEncodedImageFormat.Webp && originalWidth <= WebpMaxDimension && originalHeight <= WebpMaxDimension)
        {
            sizes.Add((originalWidth, originalHeight));
        }

        return sizes;
    }

    private static FileStream OpenCacheFile(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<bool> MatchesVariantAsync(string path, MediaCacheVariant variant, CancellationToken cancellationToken)
    {
        try
        {
            await using var file = OpenCacheFile(path);
            return file.Length == variant.SizeBytes
                && Sha256Hex.ToLowerHex(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false)) == variant.Sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task WriteAtomicallyAsync(
        string path,
        Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await write(stream, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 清理失败不应掩盖编码错误或取消。
            }
        }
    }

    private MediaAsset AttachMetadata(MediaAsset asset, int width, int height, IReadOnlyList<MediaCacheVariant> variants)
        => asset with
        {
            Width = width,
            Height = height,
            Variants = variants.Select(variant => new MediaVariant
            {
                Path = $"/media/_derived/{asset.Sha256[..16]}/{FileName(variant.Width)}",
                CacheAbsolutePath = Path.Combine(DirectoryFor(asset), FileName(variant.Width)),
                Format = "webp",
                Width = variant.Width,
                Height = variant.Height,
                Sha256 = variant.Sha256,
                SizeBytes = variant.SizeBytes,
                ContentType = "image/webp",
            }).ToArray(),
        };

    /// <summary>磁盘缓存清单，仅存放可重建的派生文件信息。</summary>
    private sealed record MediaCacheMetadata(
        string PipelineVersion,
        string SourceSha256,
        string SourceFormat,
        [property: JsonRequired] bool IsAnimated,
        int OriginalWidth,
        int OriginalHeight,
        IReadOnlyList<MediaCacheVariant> Variants);
}

/// <summary>清单中一个变体的尺寸及完整性信息，文件名由宽度推导。</summary>
internal sealed record MediaCacheVariant(int Width, int Height, string Sha256, long SizeBytes);
