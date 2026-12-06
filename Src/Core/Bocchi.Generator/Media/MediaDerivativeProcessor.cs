using System.Buffers.Binary;
using System.Security.Cryptography;

using Bocchi.Generator.ContentGraph;
using Bocchi.Generator.Utilities;
using Bocchi.Workspace;

using SkiaSharp;

namespace Bocchi.Generator.Media;

/// <summary>为可解码的本地静态图像准备版本化的 WebP 派生缓存。</summary>
public sealed class MediaDerivativeProcessor
{
    private const int WebpQuality = 82;
    private static readonly SKSamplingOptions ResizeSampling = new(SKCubicResampler.Mitchell);
    private readonly MediaDerivativeCache _cache;

    /// <summary>创建以 DataRoot 缓存为唯一写入目标的图像处理器。</summary>
    public MediaDerivativeProcessor(BocchiDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _cache = new MediaDerivativeCache(layout);
    }

    /// <summary>复用或生成派生图。无法解码时记录警告并保留原路径。</summary>
    public async Task<MediaAsset> ProcessAsync(
        MediaAsset asset,
        Action<string> logWarning,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(logWarning);
        cancellationToken.ThrowIfCancellationRequested();

        SKEncodedImageFormat? expectedFormat = Path.GetExtension(asset.SourceAbsolutePath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg,
            ".png" => SKEncodedImageFormat.Png,
            ".webp" => SKEncodedImageFormat.Webp,
            _ => null,
        };
        if (expectedFormat is not { } sourceFormat)
        {
            return asset;
        }

        try
        {
            var cached = await _cache.TryReadAsync(asset, sourceFormat, cancellationToken).ConfigureAwait(false);
            return cached ?? await GenerateAsync(asset, sourceFormat, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            logWarning($"无法为媒体 '{asset.SiteRelativePath}' 生成派生图，保留原文件（{ex.Message}）。");
            return asset;
        }
    }

    private async Task<MediaAsset> GenerateAsync(
        MediaAsset asset, SKEncodedImageFormat sourceFormat, CancellationToken cancellationToken)
    {
        await using var source = File.OpenRead(asset.SourceAbsolutePath);
        var hash = await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false);
        if (Sha256Hex.ToLowerHex(hash) != asset.Sha256)
        {
            throw new IOException("原图已在构建期间发生变化");
        }

        source.Position = 0;
        var animatedPng = sourceFormat == SKEncodedImageFormat.Png && HasPngAnimation(source);
        source.Position = 0;
        using var codec = SKCodec.Create(source, out var creationResult);
        if (codec is null || creationResult != SKCodecResult.Success)
        {
            throw new InvalidDataException($"无法识别图像，SkiaSharp 返回 {creationResult}");
        }

        if (codec.EncodedFormat != sourceFormat)
        {
            throw new InvalidDataException($"实际图像格式 {codec.EncodedFormat} 与扩展名不符");
        }

        var origin = codec.EncodedOrigin;
        var animated = codec.FrameCount > 1 || animatedPng;
        var sourceInfo = codec.Info;
        using var colorSpace = SKColorSpace.CreateSrgb();
        var alpha = sourceInfo.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
        var info = new SKImageInfo(sourceInfo.Width, sourceInfo.Height, SKColorType.Rgba8888, alpha, colorSpace);
        using var decoded = AllocateBitmap(info);
        var decodeResult = codec.GetPixels(info, decoded.GetPixels(), decoded.RowBytes, SKCodecOptions.Default);
        if (decodeResult != SKCodecResult.Success)
        {
            throw new InvalidDataException($"图像解码未完成，SkiaSharp 返回 {decodeResult}");
        }
        cancellationToken.ThrowIfCancellationRequested();

        var swapsAxes = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var width = swapsAxes ? info.Height : info.Width;
        var height = swapsAxes ? info.Width : info.Height;
        var sizes = MediaDerivativeCache.PlanVariants(width, height, sourceFormat, animated);
        if (sizes.Count == 0)
        {
            return await _cache.PublishAsync(asset, sourceFormat, animated, width, height, [], cancellationToken)
                .ConfigureAwait(false);
        }

        decoded.SetImmutable();
        using var oriented = origin == SKEncodedOrigin.TopLeft ? null : Orient(decoded, origin, width, height);
        var normalized = oriented ?? decoded;
        var variants = new List<MediaCacheVariant>(sizes.Count);
        foreach (var size in sizes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var resized = size.Width == width ? null : normalized.Resize(new SKSizeI(size.Width, size.Height), ResizeSampling)
                ?? throw new InvalidDataException("无法缩放图像");
            var bitmap = resized ?? normalized;
            bitmap.SetImmutable();

            // 只从归一化后的像素编码，不传递原图的 EXIF、GPS 或 XMP。
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image?.Encode(SKEncodedImageFormat.Webp, WebpQuality);
            if (encoded is null || encoded.Size == 0)
            {
                throw new InvalidDataException("WebP 编码失败");
            }

            var variantHash = Sha256Hex.ToLowerHex(SHA256.HashData(encoded.AsSpan()));
            var variant = new MediaCacheVariant(size.Width, size.Height, variantHash, encoded.Size);
            await _cache.PublishVariantAsync(asset, variant, encoded, cancellationToken).ConfigureAwait(false);
            variants.Add(variant);
        }

        return await _cache.PublishAsync(asset, sourceFormat, animated, width, height, variants, cancellationToken)
            .ConfigureAwait(false);
    }

    private static SKBitmap AllocateBitmap(SKImageInfo info)
    {
        var bitmap = new SKBitmap();
        if (bitmap.TryAllocPixels(info) && bitmap.GetPixels() != IntPtr.Zero)
        {
            return bitmap;
        }

        bitmap.Dispose();
        throw new InvalidDataException("无法分配图像像素");
    }

    private static bool HasPngAnimation(FileStream source)
    {
        // Skia 的 PNG 解码器可能只报告首帧；APNG 的 acTL 必须在首个 IDAT 之前。
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        Span<byte> header = stackalloc byte[8];
        if (source.Length < header.Length)
        {
            return false;
        }

        source.ReadExactly(header);
        if (!header.SequenceEqual(signature))
        {
            return false;
        }

        while (source.Length - source.Position >= 12)
        {
            source.ReadExactly(header);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = header[4..];
            if (source.Length - source.Position < length + 4L || type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
            {
                return false;
            }

            if (length == 8 && type.SequenceEqual("acTL"u8))
            {
                source.ReadExactly(header);
                return BinaryPrimitives.ReadUInt32BigEndian(header) > 1;
            }

            source.Seek(length + 4L, SeekOrigin.Current);
        }

        return false;
    }

    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin, int width, int height)
    {
        var w = source.Width;
        var h = source.Height;
        // 矩阵将源图的像素边界映射到输出。旋转或翻转后平移回左上角。
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        var destination = AllocateBitmap(source.Info.WithSize(width, height));
        try
        {
            using var image = SKImage.FromBitmap(source);
            using (var canvas = new SKCanvas(destination))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.SetMatrix(matrix);
                canvas.DrawImage(image, 0, 0);
            }

            destination.SetImmutable();
            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }
}
