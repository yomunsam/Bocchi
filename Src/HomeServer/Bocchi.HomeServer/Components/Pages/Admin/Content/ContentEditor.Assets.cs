using Microsoft.AspNetCore.Components.Forms;
using Bocchi.ContentModel;
using Bocchi.HomeServer.Components.Ui;
using Bocchi.HomeServer.Services;

namespace Bocchi.HomeServer.Components.Pages.Admin.Content;

/// <summary>ContentEditor 的内容资产上传与编辑器预览 URL 处理。</summary>
public partial class ContentEditor
{
    private IReadOnlyList<ContentAssetView> _coverImages = [];

    private async Task LoadCoverImagesAsync()
    {
        if (!IsPostFile && !IsWorkFile)
        {
            _coverImages = [];
            return;
        }

        var assets = _draftSession is not null
            ? await ContentAssets.ListDraftAssetsAsync(_draftSession.DraftId, _draftSession.Yaml, _draftSession.Markdown)
            : await ContentAssets.ListContentAssetsAsync(CurrentContentRelativePath(), _file!.Yaml, _file.Markdown);
        _coverImages = assets.Where(asset => asset.Category == ContentAssetCategory.Image).ToArray();
    }

    private async Task UploadCoverAsync(InputFileChangeEventArgs args)
    {
        try
        {
            var file = args.File;
            if (System.IO.Path.GetExtension(file.Name).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif"))
            {
                _saveMessage = Text("contentEditor.asset.imageOnly");
                return;
            }
            await using var stream = file.OpenReadStream(10 * 1024 * 1024);
            var uploaded = _draftSession is not null
                ? await ContentAssets.UploadDraftAssetAsync(_draftSession.DraftId, stream, file.Name, file.ContentType)
                : await ContentAssets.UploadContentAssetAsync(CurrentContentRelativePath(), stream, file.Name, file.ContentType);
            _coverPath = uploaded.RelativePath;
            await LoadCoverImagesAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _saveMessage = Text("contentEditor.asset.uploadFailed");
        }
    }

    /// <summary>处理 Markdown editor 图片上传：写入当前内容组 assets/，并返回要插入的图片 Markdown。</summary>
    private async Task<MarkdownEditorAssetUploadResult> UploadImageAssetAsync(MarkdownEditorImageUploadRequest request)
    {
        if (!HasEditorDocument || !request.Content.CanRead || CurrentKind() is not (ContentKind.Post or ContentKind.Page or ContentKind.Work))
        {
            return MarkdownEditorAssetUploadResult.Failure(Text("contentEditor.asset.uploadUnavailable"));
        }

        if (!LooksLikeImageUpload(request))
        {
            return MarkdownEditorAssetUploadResult.Failure(Text("contentEditor.asset.imageOnly"));
        }

        try
        {
            var fileName = ResolveImageUploadFileName(request);
            var uploaded = IsUnsavedDraft && _draftSession is not null
                ? await ContentAssets.UploadDraftAssetAsync(
                    _draftSession.DraftId,
                    request.Content,
                    fileName,
                    request.ContentType)
                : await ContentAssets.UploadContentAssetAsync(
                    CurrentContentRelativePath(),
                    request.Content,
                    fileName,
                    request.ContentType);
            return MarkdownEditorAssetUploadResult.Success($"![{uploaded.FileName}]({uploaded.RelativePath})");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return MarkdownEditorAssetUploadResult.Failure(Text("contentEditor.asset.uploadFailed"));
        }
    }

    /// <summary>重写编辑器内预览 HTML 的本地 assets 链接，让未发布内容和 draft 图片也能立即显示。</summary>
    private string RewriteEditorAssetReferences(string html)
    {
        if (string.IsNullOrWhiteSpace(html) || !HasEditorDocument)
        {
            return html;
        }

        if (IsUnsavedDraft && _draftSession is not null)
        {
            return ContentEditorAssetPreviewRewriter.RewriteForDraft(html, _draftSession.DraftId);
        }

        var contentPath = CurrentContentRelativePathOrNull();
        return string.IsNullOrWhiteSpace(contentPath)
            ? html
            : ContentEditorAssetPreviewRewriter.RewriteForContent(html, contentPath);
    }

    private string CurrentContentRelativePath()
        => CurrentContentRelativePathOrNull() ?? throw new InvalidOperationException("当前内容尚未落盘，不能写入 workspace assets。");

    private string? CurrentContentRelativePathOrNull()
        => _file?.RelativePath ?? Path;

    private static bool LooksLikeImageUpload(MarkdownEditorImageUploadRequest request)
    {
        if (request.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
        {
            return true;
        }

        var extension = System.IO.Path.GetExtension(request.FileName ?? string.Empty).ToLowerInvariant();
        return extension is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif" or ".svg";
    }

    private static string ResolveImageUploadFileName(MarkdownEditorImageUploadRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.FileName) &&
            !string.IsNullOrWhiteSpace(System.IO.Path.GetExtension(request.FileName)))
        {
            return request.FileName.Trim();
        }

        var extension = request.ContentType?.ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/avif" => ".avif",
            "image/svg+xml" => ".svg",
            _ => ".png",
        };
        return "uploaded-image" + extension;
    }

}
