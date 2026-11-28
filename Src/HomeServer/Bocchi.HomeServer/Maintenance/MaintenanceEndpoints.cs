using Bocchi.HomeServer.Security;
using Bocchi.Workspace;

namespace Bocchi.HomeServer.Maintenance;

/// <summary>后台管理员备份与 Workspace 下载端点。</summary>
public static class MaintenanceEndpoints
{
    /// <summary>注册具有管理员权限与同源保护的下载操作。</summary>
    public static IEndpointRouteBuilder MapBocchiMaintenanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var maintenance = endpoints.MapGroup("/Admin/Maintenance").RequireAuthorization("Admin");
        maintenance.MapPost("/Backup", (HttpContext context, BocchiDataLayout layout, TimeProvider time) =>
            CreateDownload(context, layout, time, workspaceOnly: false));
        maintenance.MapPost("/ExportWorkspace", (HttpContext context, BocchiDataLayout layout, TimeProvider time) =>
            CreateDownload(context, layout, time, workspaceOnly: true));
        return endpoints;
    }

    private static IResult CreateDownload(HttpContext context, BocchiDataLayout layout, TimeProvider time, bool workspaceOnly)
    {
        if (AccountEndpoints.IsCrossSiteFormPost(context))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var service = new DataBackupService(layout, time);
        var filename = $"bocchi-{(workspaceOnly ? "workspace" : "backup")}-{service.Stamp()}.zip";
        var temporary = Directory.CreateTempSubdirectory("bocchi-maintenance-");
        var path = Path.Combine(temporary.FullName, filename);
        try
        {
            if (workspaceOnly)
            {
                service.CreateWorkspaceExport(path);
            }
            else
            {
                service.CreateBackup(path);
            }
        }
        catch
        {
            temporary.Delete(recursive: true);
            throw;
        }

        // 物理文件响应负责传输；等响应结束再清理私有临时目录。
        context.Response.OnCompleted(() =>
        {
            temporary.Delete(recursive: true);
            return Task.CompletedTask;
        });
        context.Response.Headers.CacheControl = "no-store";
        return Results.File(path, "application/zip", fileDownloadName: filename);
    }
}
