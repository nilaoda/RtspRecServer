using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using RtspRecServer.Server.Logging;
using RtspRecServer.Server.Recording;
using RtspRecServer.Server.Services;
using RtspRecServer.Server.Services.Epg;
using RtspRecServer.Server.Services.Mcp;
using RtspRecServer.Shared;
using Serilog;
using Serilog.Events;

// 配置Serilog日志：日志内容时间使用配置的业务时区。
var bootConfig = LoadAppConfig();
var businessTimeZone = ConfigurationService.ResolveTimeZone(bootConfig.TimeZone);
var logsPath = Path.Combine(AppContext.BaseDirectory, "logs");
Directory.CreateDirectory(logsPath);
const string logOutputTemplate = "{LocalTimestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}";

var loggerConfiguration = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Enrich.With(new BusinessTimeZoneEnricher(businessTimeZone))
    .WriteTo.Console(outputTemplate: logOutputTemplate)
    .WriteTo.File(
        path: Path.Combine(logsPath, "log-.txt"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        outputTemplate: logOutputTemplate);
if (Environment.GetEnvironmentVariable("RTSPREC_HLS_PSI_DEBUG") == "1")
{
    loggerConfiguration.MinimumLevel.Override(HlsRecordingService.PsiLogSource, LogEventLevel.Debug);
}
Log.Logger = loggerConfiguration.CreateLogger();

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

try
{
    Log.Information("应用程序启动中...");
    
    var startupOptions = StartupOptions.Parse(args);
    var builder = WebApplication.CreateBuilder(startupOptions.RemainingArgs);
    var serverUrls = ApplyServerUrls(builder, bootConfig, startupOptions);

    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, RtspJsonContext.Default);
        options.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    });

    builder.Services.Configure<HostOptions>(options =>
    {
        // 为录制会话排空写入缓冲并保存终态留出时间。
        options.ShutdownTimeout = TimeSpan.FromSeconds(10);
    });

    // 默认压缩文本资源；不压缩 application/octet-stream（录像下载/播放）以免破坏 Range 语义
    builder.Services.AddResponseCompression();

    builder.Services.AddSingleton<ConfigurationService>();
    builder.Services.AddSingleton<RecordingTaskStore>();
    builder.Services.AddSingleton<RtspRecordingService>();
    builder.Services.AddSingleton<HlsRecordingService>();
    builder.Services.AddSingleton<HttpLiveRecordingService>();
    builder.Services.AddSingleton<UdpLiveRecordingService>();
    builder.Services.AddSingleton<SharedLiveRecordingService>();
    builder.Services.AddSingleton<IRecordingService, RecordingServiceRouter>();
    builder.Services.AddSingleton<WebSocketConnectionManager>();
    builder.Services.AddSingleton<IRecordingNotifier, WebSocketRecordingNotifier>();
    builder.Services.AddSingleton<RecordingManager>();
    builder.Services.AddSingleton<TaskErrorLogService>();
    builder.Services.AddSingleton<ChannelProbeService>();
    builder.Services.AddSingleton<ChannelRecordingSimulation>();
    builder.Services.AddSingleton<MulticastScanService>();
    builder.Services.AddSingleton<ChannelPlaybackService>();
    builder.Services.AddSingleton<ChannelManagementService>();
    builder.Services.AddSingleton<RecordingTimerStore>();
    builder.Services.AddSingleton<RecordingTimerService>();
    builder.Services.AddSingleton<AutoRecRuleStore>();
    builder.Services.AddSingleton<AutoRecService>();
    builder.Services.AddSingleton<UpdateCheckState>();
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton<McpTokenService>();
    builder.Services.AddMcpServer()
        .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
        .WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => async (context, cancellationToken) =>
            {
                var result = await next(context, cancellationToken);
                if (McpRequestAuth.GetScope(context.Services) == McpTokenScope.Read && result.Tools is { Count: > 0 })
                {
                    result.Tools = result.Tools.Where(tool => !McpToolCatalog.IsControl(tool.Name)).ToList();
                }
                return result;
            });
            filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                var scope = McpRequestAuth.GetScope(context.Services);
                var toolName = context.Params?.Name ?? string.Empty;
                if (scope == McpTokenScope.Read && McpToolCatalog.IsControl(toolName))
                {
                    return new CallToolResult
                    {
                        IsError = true,
                        Content =
                        [
                            new TextContentBlock
                            {
                                Text = "当前 MCP 令牌为只读权限，无法调用写操作工具；请在设置页签发控制令牌。"
                            }
                        ]
                    };
                }

                var startedAt = Stopwatch.StartNew();
                try
                {
                    var result = await next(context, cancellationToken);
                    Log.Information("MCP 工具调用: {Tool} scope={Scope} error={IsError} elapsedMs={ElapsedMs}",
                        toolName, McpTokenService.ScopeName(scope), result.IsError == true, startedAt.ElapsedMilliseconds);
                    return result;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "MCP 工具调用失败: {Tool} scope={Scope} elapsedMs={ElapsedMs}",
                        toolName, McpTokenService.ScopeName(scope), startedAt.ElapsedMilliseconds);
                    throw;
                }
            });
        })
        .WithTools<McpSystemTools>()
        .WithTools<McpConfigTools>()
        .WithTools<McpChannelTools>()
        .WithTools<McpTaskTools>()
        .WithTools<McpRecordingTools>()
        .WithTools<McpEpgTools>()
        .WithTools<McpAutomationTools>();
    builder.Services.AddHostedService<RecordingBackgroundService>();
    builder.Services.AddHostedService<UpdateCheckService>();

    // 添加EPG服务
    builder.Services.AddEpgServices(builder.Configuration);
    
    builder.Host.UseSerilog();

    Log.Information("正在构建应用程序...");
    var app = builder.Build();
    Log.Information("应用程序构建完成");
  
    Log.Information("配置中间件...");
    app.UseResponseCompression();
    app.UseWebSockets();

    var configService = app.Services.GetRequiredService<ConfigurationService>();
    var multicastScanService = app.Services.GetRequiredService<MulticastScanService>();
    var playbackLinks = new PlaybackLinks(
        configService,
        app.Services.GetRequiredService<RecordingTaskStore>(),
        multicastScanService);
    var mcpTokenService = app.Services.GetRequiredService<McpTokenService>();
    var channelManagement = app.Services.GetRequiredService<ChannelManagementService>();
    var channelOperations = channelManagement.SyncRoot;

    app.Use(async (context, next) =>
    {
        var config = configService.GetAppConfig();
        if (context.Request.Path.StartsWithSegments("/mcp"))
        {
            if (!config.UseAuth)
            {
                McpRequestAuth.Set(context, McpTokenScope.Control);
                await next();
                return;
            }

            var bearerHeader = context.Request.Headers.Authorization.ToString();
            if (bearerHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
                mcpTokenService.TryValidate(bearerHeader["Bearer ".Length..].Trim(), out var identity))
            {
                McpRequestAuth.Set(context, identity.Scope);
                await next();
                return;
            }

            // /mcp 不接受 Basic 认证，避免把网页管理密码复制进 MCP 客户端配置。
            context.Response.Headers.WWWAuthenticate = "Bearer";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!config.UseAuth || playbackLinks.IsAuthorized(context, config))
        {
            await next();
            return;
        }

        var authHeader = context.Request.Headers.Authorization.ToString();
        if (!authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.WWWAuthenticate = "Basic";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var encoded = authHeader["Basic ".Length..].Trim();
        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch
        {
            context.Response.Headers.WWWAuthenticate = "Basic";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var parts = decoded.Split(':', 2);
        if (parts.Length != 2 || parts[0] != config.Username || parts[1] != config.Password)
        {
            context.Response.Headers.WWWAuthenticate = "Basic";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // 签发播放链接只使用本次 Basic 认证通过的配置。
        context.Features.Set(config);
        await next();
    });

    Log.Information("配置静态文件...");
    var embeddedProvider = new EmbeddedFileProvider(typeof(Program).Assembly, "Server.wwwroot");
    app.Environment.WebRootFileProvider = embeddedProvider;
    var staticFileOptions = new StaticFileOptions
    {
        FileProvider = embeddedProvider,
        // 带内容 hash 的 /assets/* 可长缓存；入口文件（index.html、sw.js 等）必须每次协商，
        // 否则发版后浏览器会沿用旧页面去引用已被替换的资源。
        OnPrepareResponse = ctx =>
        {
            var headers = ctx.Context.Response.Headers;
            // HTTPS 可能由反向代理终止。页面和解码 Worker 都需要隔离策略才能使用共享内存。
            if (ctx.File.Name == "index.html" || ctx.Context.Request.Path.StartsWithSegments("/decoder-wasm"))
            {
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                headers["Cross-Origin-Embedder-Policy"] = "credentialless";
            }
            headers.CacheControl = ctx.Context.Request.Path.StartsWithSegments("/assets")
                ? "public, max-age=31536000, immutable"
                : "no-cache";
        }
    };
    app.UseDefaultFiles(new DefaultFilesOptions
    {
        FileProvider = embeddedProvider
    });
    app.UseStaticFiles(staticFileOptions);

    Log.Information("映射端点...");
    app.Map("/ws", async context =>
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var manager = context.RequestServices.GetRequiredService<WebSocketConnectionManager>();
        await manager.HandleConnectionAsync(socket, context.RequestAborted);
    });

    app.MapGet("/api/config", (ConfigurationService service) =>
    {
        return Results.Ok(service.GetAppConfigView());
    });

    app.MapPut("/api/config", (ConfigurationService service, AppConfigUpdateRequest request) =>
    {
        try
        {
            service.UpdateAppConfig(request);
            return Results.Ok(service.GetAppConfigView());
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/mcp/token", (McpTokenService service, McpTokenRequest request) =>
    {
        try
        {
            return Results.Ok(service.Issue(request));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/mcp/token/reset", (ConfigurationService service) =>
    {
        try
        {
            if (!service.GetAppConfig().UseAuth)
            {
                return Results.BadRequest(ApiResponse.Create("请先启用访问认证并保存设置"));
            }
            service.RotateMcpSigningKey();
            return Results.Ok(ApiResponse.Create("MCP 密钥已重置，已签发的令牌全部失效"));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapGet("/api/task-errors", (TaskErrorLogService service) =>
    {
        return Results.Ok(service.GetSnapshot());
    });

    app.MapDelete("/api/task-errors", (TaskErrorLogService service) =>
    {
        service.Clear();
        return Results.Ok(ApiResponse.Create("已清空任务错误日志"));
    });

    // 频道写入和诊断状态变更必须一起完成，避免失效操作取消新地址启动的任务。
    app.MapGet("/api/channels", (ConfigurationService service) =>
    {
        return Results.Ok(service.GetChannels());
    });

    app.MapPost("/api/channels", (ChannelManagementService channels, ChannelConfig channel) =>
    {
        return Results.Ok(channels.Add(channel));
    });

    app.MapPost("/api/channels/import", (ChannelManagementService channels, ChannelImportRequest request) =>
    {
        try
        {
            var result = channels.Import(request.Channels);
            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapGet("/api/channels/probes", (ChannelProbeService service) =>
    {
        lock (channelOperations)
        {
            return Results.Ok(service.GetResults().ToList());
        }
    });

    app.MapGet("/api/channels/profiles", (ChannelProbeService service) =>
    {
        return Results.Ok(service.GetProfiles().ToList());
    });

    app.MapPost("/api/channels/probe", async (
        ChannelProbeService service,
        ChannelProbeRequest request,
        CancellationToken cancellationToken) =>
    {
        Task<IReadOnlyList<ChannelProbeResult>>? scan;
        lock (channelOperations)
        {
            scan = service.TryStartScan(request.ChannelIds, request.Concurrency, request.Retries, cancellationToken);
        }

        return scan is null
            ? Results.Conflict(ApiResponse.Create("已有频道检测正在进行"))
            : Results.Ok((await scan).ToList());
    });

    app.MapGet("/api/channels/diagnostics", (
        string? probeRevision,
        ChannelProbeService probeService,
        ChannelRecordingSimulation simulation,
        HttpContext context) =>
    {
        lock (channelOperations)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(probeService.GetSnapshot(probeRevision) with { Simulations = simulation.GetUpdates() });
        }
    });

    app.MapPost("/api/channels/scan", (
        ChannelProbeService service,
        ChannelProbeRequest request,
        IHostApplicationLifetime lifetime) =>
    {
        lock (channelOperations)
        {
            return service.TryStartScan(request.ChannelIds, request.Concurrency, request.Retries, lifetime.ApplicationStopping) is not null
                ? Results.Accepted()
                : Results.Conflict(ApiResponse.Create("已有频道检测正在进行"));
        }
    });

    app.MapDelete("/api/channels/scan/{id:guid}", (ChannelProbeService service, Guid id) =>
        service.StopScan(id)
            ? Results.Accepted()
            : Results.NotFound(ApiResponse.Create("该频道检测已结束")));

    app.MapPost("/api/channels/{id:int}/simulate-recording", (
        ChannelRecordingSimulation simulation, int id, int durationSeconds) =>
    {
        lock (channelOperations)
        {
            return simulation.Start(id, durationSeconds);
        }
    });

    app.MapDelete("/api/channels/{id:int}/simulate-recording/{runId:guid}", (
        ChannelRecordingSimulation simulation, int id, Guid runId) =>
        simulation.Stop(id, runId)
            ? Results.Accepted()
            : Results.NotFound(ApiResponse.Create("该模拟录制已结束")));

    app.MapPost("/api/playback-links", (List<string> paths, HttpContext context) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var authenticated = context.Features.Get<AppConfig>();
            return Results.Ok(authenticated is null ? paths : playbackLinks.Sign(paths, authenticated));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapMethods("/api/channels/{id:int}/play.ts", ["GET", "HEAD"], (ChannelPlaybackService playback, int id, HttpContext context) =>
    {
        lock (channelOperations)
        {
            return playback.Subscribe(id, HttpMethods.IsHead(context.Request.Method));
        }
    }).WithMetadata(playbackLinks);

    app.MapGet("/api/multicast-scan/interfaces", (MulticastScanService scan) => Results.Ok(scan.GetInterfaces()));

    app.MapGet("/api/multicast-scan/status", (MulticastScanService scan, HttpContext context) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(scan.GetSnapshot());
    });

    app.MapPost("/api/multicast-scan/start", (MulticastScanService scan, MulticastScanRequest request) =>
    {
        try
        {
            return Results.Ok(scan.Start(request));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/multicast-scan/stop", (MulticastScanService scan) =>
    {
        if (!scan.Stop())
        {
            return Results.Conflict(ApiResponse.Create("当前没有正在进行的组播扫描"));
        }

        return Results.Ok(scan.GetSnapshot());
    });

    app.MapMethods("/api/multicast-scan/{scanId:guid}/results/{resultId}/play.ts", ["GET", "HEAD"], (
        MulticastScanService scan,
        ChannelPlaybackService playback,
        Guid scanId,
        string resultId,
        HttpContext context) =>
    {
        var result = scan.FindResult(scanId, resultId);
        if (result is null)
        {
            return Results.NotFound(ApiResponse.Create("扫描结果不存在或已过期"));
        }

        lock (channelOperations)
        {
            return playback.SubscribePreview(
                $"scan:{scanId:N}:{result.Id}",
                result.ServiceName ?? $"{result.GroupAddress}:{result.Port}",
                result.Url,
                HttpMethods.IsHead(context.Request.Method));
        }
    }).WithMetadata(playbackLinks);

    app.MapPut("/api/channels/{id:int}", (
        ChannelManagementService channels,
        int id,
        ChannelConfig channel) =>
    {
        var updated = channels.Update(id, channel);
        return updated is null
            ? Results.NotFound(ApiResponse.Create("频道不存在"))
            : Results.Ok(updated);
    });

    app.MapDelete("/api/channels/{id:int}", (ChannelManagementService channels, int id) =>
    {
        return channels.Delete(id)
            ? Results.Ok(ApiResponse.Create("频道已删除"))
            : Results.NotFound(ApiResponse.Create("频道不存在"));
    });

    app.MapPost("/api/channels/bulk-delete", (
        ChannelManagementService channels,
        ChannelBulkRequest request) =>
    {
        return Results.Ok(channels.DeleteMany(request.ChannelIds));
    });

    app.MapPost("/api/channels/bulk-edit", (
        ChannelManagementService channels,
        ChannelBulkEditRequest request) =>
    {
        try
        {
            return Results.Ok(channels.BulkEdit(request.Channels));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapGet("/api/tasks", (RecordingManager manager) =>
    {
        var tasks = manager.GetAllTasks().Select(ToDto).ToList();
        return Results.Ok(tasks);
    });

    app.MapGet("/api/tasks/active", (RecordingManager manager) => Results.Ok(manager.GetActiveTasks()));

    app.MapGet("/api/tasks/failure-summary", (RecordingManager manager) => Results.Ok(manager.GetFailureSummary(DateTimeOffset.UtcNow)));

    app.MapGet("/api/tasks/history", (RecordingManager manager, int? page, int? pageSize, string? q,
        string? status, string? source, string? from, string? until, bool? finishedOnly) =>
    {
        if (pageSize <= 0)
        {
            return Results.BadRequest(ApiResponse.Create("pageSize 必须为正整数"));
        }
        if (status is not (null or "Completed" or "Failed" or "Stopped"))
        {
            return Results.BadRequest(ApiResponse.Create("无效的历史任务状态"));
        }
        if (source is not (null or "manual" or "timer" or "auto"))
        {
            return Results.BadRequest(ApiResponse.Create("无效的任务来源"));
        }
        if (!TryParseHistoryTime(from, out var start) || !TryParseHistoryTime(until, out var end) || start >= end)
        {
            return Results.BadRequest(ApiResponse.Create("时间范围无效，请使用带时区的 ISO 8601 时间，且 from 必须早于 until"));
        }

        return Results.Ok(manager.GetTaskHistory(page ?? 1, pageSize ?? 20, q,
            status is null ? null : Enum.Parse<RecordingStatus>(status), source, start, end, finishedOnly ?? false));
    });

    app.MapGet("/api/tasks/{id:long}", (RecordingManager manager, long id) =>
    {
        var task = manager.GetTask(id);
        return task is null ? Results.NotFound(ApiResponse.Create("任务不存在")) : Results.Ok(ToDto(task));
    });

    app.MapGet("/api/tasks/source-bitrates", (RecordingManager manager, ChannelProbeService probes) =>
        Results.Ok(manager.GetSourceBitrates(probes)));

    app.MapGet("/api/tasks/runtime", (RecordingManager manager, SharedLiveRecordingService sources) =>
        Results.Ok(manager.GetTaskRuntime(DateTimeOffset.UtcNow) with
        {
            SharedTaskCounts = sources.GetSharedTaskCounts()
        }));

    app.MapPost("/api/tasks/conflicts/preview", (RecordingManager manager, RecordingConflictPreviewRequest request) =>
    {
        try
        {
            return Results.Ok(manager.PreviewConflicts(request, DateTimeOffset.UtcNow));
        }
        catch (RecordingTaskStateConflictException ex)
        {
            return Results.Conflict(ApiResponse.Create(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (ArgumentOutOfRangeException)
        {
            return Results.BadRequest(ApiResponse.Create("预览时间超出有效范围"));
        }
    });

    app.MapPost("/api/tasks", async (RecordingManager manager, RecordingTaskCreateRequest request, CancellationToken cancellationToken) =>
    {
        try
        {
            var task = await manager.CreateTaskAsync(request, cancellationToken);
            return Results.Ok(ToDto(task));
        }
        catch (RecordingTaskStateConflictException ex)
        {
            return Results.Conflict(ApiResponse.Create(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapPost("/api/tasks/bulk-create", async (
        RecordingManager manager, RecordingTaskCreateRequest[] drafts, CancellationToken cancellationToken) =>
    {
        try
        {
            return Results.Ok(await manager.CreateTasksAsync(drafts, cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/tasks/{id:long}/retry", async (RecordingManager manager, long id, CancellationToken cancellationToken) =>
    {
        try
        {
            var retry = await manager.RetryTaskAsync(id, cancellationToken);
            return retry is null ? Results.NotFound(ApiResponse.Create("任务不存在")) : Results.Ok(ToDto(retry));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/tasks/{id:long}/cancel-retry", async (RecordingManager manager, long id) =>
    {
        try
        {
            var cancelled = await manager.CancelAutoRetryAsync(id);
            return cancelled is null ? Results.NotFound(ApiResponse.Create("任务不存在")) : Results.Ok(ToDto(cancelled));
        }
        catch (RecordingTaskStateConflictException ex)
        {
            return Results.Conflict(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/tasks/{id:long}/skip-once", async (RecordingManager manager, long id, CancellationToken cancellationToken) =>
    {
        try
        {
            var skipped = await manager.SkipTimerTaskAsync(id, cancellationToken);
            return skipped is null ? Results.NotFound(ApiResponse.Create("任务不存在")) : Results.Ok(ToDto(skipped));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/tasks/{id:long}/stop", async (RecordingManager manager, long id, CancellationToken cancellationToken) =>
    {
        var task = manager.GetTask(id);
        if (task is null)
        {
            return Results.NotFound(ApiResponse.Create("任务不存在"));
        }
        var stopped = await manager.StopTaskAsync(id, cancellationToken);
        return stopped ? Results.Ok(ApiResponse.Create("停止请求已发送")) : Results.BadRequest(ApiResponse.Create("任务未在录制中"));
    });

    app.MapPost("/api/tasks/bulk-stop", async (
        RecordingManager manager,
        RecordingTaskBulkRequest request,
        CancellationToken cancellationToken) =>
    {
        var result = await manager.StopTasksAsync(request.TaskIds, cancellationToken);
        return Results.Ok(result);
    });

    app.MapPost("/api/tasks/bulk-extend", async (
        RecordingManager manager, RecordingTaskBulkExtendRequest request, CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await manager.ExtendLiveTasksAsync(request.TaskIds ?? [], request.Minutes, cancellationToken);
            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/tasks/bulk-end-time", async (
        RecordingManager manager, RecordingTaskBulkEndTimeRequest request, CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await manager.UpdateTasksEndTimeAsync(request.TaskIds ?? [], request.EndTime, cancellationToken);
            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
    });

    app.MapPost("/api/tasks/bulk-delete", (
        RecordingManager manager,
        AutoRecService autoRecService,
        RecordingTaskBulkRequest request) =>
    {
        var tasks = request.TaskIds
            .Select(id => manager.GetTask(id))
            .Where(task => task is not null)
            .Cast<RecordingTask>()
            .ToArray();
        var result = manager.DeleteTasks(request.TaskIds);
        var succeeded = result.SucceededIds.ToHashSet();
        foreach (var task in tasks.Where(task => succeeded.Contains(task.Id)))
        {
            autoRecService.SuppressTask(task);
        }
        return Results.Ok(result);
    });

    app.MapPut("/api/tasks/{id:long}/end-time", async (RecordingManager manager, long id, RecordingTaskEndTimeUpdateRequest request, CancellationToken cancellationToken) =>
    {
        try
        {
            var task = await manager.UpdateTaskEndTimeAsync(id, request.EndTime, cancellationToken, request.PendingOnly,
                request.ExpectedStartTime, request.ExpectedEndTime);
            return task is null ? Results.NotFound(ApiResponse.Create("任务不存在")) : Results.Ok(ToDto(task));
        }
        catch (RecordingTaskStateConflictException ex)
        {
            return Results.Conflict(ApiResponse.Create(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapPut("/api/tasks/{id:long}/time", async (RecordingManager manager, long id, RecordingTaskTimeUpdateRequest request, CancellationToken cancellationToken) =>
    {
        try
        {
            var task = await manager.UpdateTaskTimeAsync(id, request, cancellationToken);
            return task is null ? Results.NotFound(ApiResponse.Create("任务不存在")) : Results.Ok(ToDto(task));
        }
        catch (RecordingTaskStateConflictException ex)
        {
            return Results.Conflict(ApiResponse.Create(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapPost("/api/tasks/{id:long}/auto-rec/follow", async (RecordingManager manager, long id, CancellationToken cancellationToken) =>
    {
        var task = await manager.ClearAutoRecOverrideAsync(id, cancellationToken);
        return task is null
            ? Results.BadRequest(ApiResponse.Create("任务不存在或不是等待中的自动录制任务"))
            : Results.Ok(ToDto(task));
    });

    app.MapDelete("/api/tasks/{id:long}", (RecordingManager manager, AutoRecService autoRecService, long id) =>
    {
        var task = manager.GetTask(id);
        if (task is null)
        {
            return Results.NotFound(ApiResponse.Create("任务不存在"));
        }
        if (manager.IsActive(id))
        {
            return Results.BadRequest(ApiResponse.Create("任务正在录制，无法删除"));
        }
        if (manager.DeleteTask(id))
        {
            autoRecService.SuppressTask(task);
            return Results.Ok(ApiResponse.Create("任务已删除"));
        }
        return Results.BadRequest(ApiResponse.Create("删除失败"));
    });

    // ---- 定时录制规则 ----

    app.MapGet("/api/timers", (RecordingTimerService service) => Results.Ok(service.GetAll()));

    app.MapPost("/api/timers", (RecordingTimerService service, TimerUpsertRequest request) =>
    {
        try
        {
            return Results.Ok(service.Create(request));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapPut("/api/timers/{id:long}", (RecordingTimerService service, long id, TimerUpsertRequest request) =>
    {
        try
        {
            var timer = service.Update(id, request);
            return timer is null ? Results.NotFound(ApiResponse.Create("定时规则不存在")) : Results.Ok(timer);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapDelete("/api/timers/{id:long}", (RecordingTimerService service, long id) =>
    {
        return service.Delete(id)
            ? Results.Ok(ApiResponse.Create("定时规则已删除"))
            : Results.NotFound(ApiResponse.Create("定时规则不存在"));
    });

    // ---- EPG 自动录制规则 ----

    app.MapGet("/api/autorec", (AutoRecService service) => Results.Ok(service.GetAll()));

    app.MapPost("/api/autorec", (AutoRecService service, AutoRecRuleUpsertRequest request) =>
    {
        try
        {
            return Results.Ok(service.Create(request));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapPut("/api/autorec/{id:long}", (AutoRecService service, long id, AutoRecRuleUpsertRequest request) =>
    {
        try
        {
            var rule = service.Update(id, request);
            return rule is null ? Results.NotFound(ApiResponse.Create("自动录制规则不存在")) : Results.Ok(rule);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(ApiResponse.Create(ex.Message));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message);
        }
    });

    app.MapDelete("/api/autorec/{id:long}", (AutoRecService service, long id) =>
    {
        return service.Delete(id)
            ? Results.Ok(ApiResponse.Create("自动录制规则已删除"))
            : Results.NotFound(ApiResponse.Create("自动录制规则不存在"));
    });

    app.MapPost("/api/autorec/sync", async (AutoRecService service, CancellationToken cancellationToken) =>
    {
        await service.ScanAndSyncAsync(DateTimeOffset.UtcNow, cancellationToken);
        return Results.Ok(ApiResponse.Create("自动录制已同步"));
    });

    app.MapGet("/api/tasks/{id:long}/download", (RecordingManager manager, long id) =>
    {
        var task = manager.GetTask(id);
        if (task?.FilePath is null || !File.Exists(task.FilePath))
        {
            return Results.NotFound(ApiResponse.Create("录制文件不存在"));
        }

        var fileName = Path.GetFileName(task.FilePath);
        return Results.File(task.FilePath, "application/octet-stream", fileName, enableRangeProcessing: true);
    });

    app.MapGet("/api/tasks/{id:long}/download/{fileName}", (RecordingManager manager, long id, string fileName) =>
    {
        var task = manager.GetTask(id);
        if (task?.FilePath is null || !File.Exists(task.FilePath))
        {
            return Results.NotFound(ApiResponse.Create("录制文件不存在"));
        }

        var actualFileName = Path.GetFileName(task.FilePath);
        return Results.File(task.FilePath, "application/octet-stream", actualFileName, enableRangeProcessing: true);
    });

    app.MapMethods("/api/tasks/{id:long}/play/{fileName}", ["GET", "HEAD"], (RecordingManager manager, long id, string fileName) =>
    {
        var task = manager.GetTask(id);
        if (task?.FilePath is null || !File.Exists(task.FilePath))
        {
            return Results.NotFound(ApiResponse.Create("录制文件不存在"));
        }

        return Results.File(task.FilePath, GetPlaybackContentType(task.FilePath), enableRangeProcessing: true);
    }).WithMetadata(playbackLinks);

    app.MapGet("/api/tasks/{id:long}/mediainfo", async (RecordingManager manager, long id) =>
    {
        var task = manager.GetTask(id);
        if (task?.FilePath is null || !File.Exists(task.FilePath))
        {
            return Results.NotFound(ApiResponse.Create("录制文件不存在"));
        }

        var info = await GetMediaInfoAsync(task.FilePath);
        return Results.Ok(new MediaInfoResponse { Content = info });
    });

    app.MapGet("/api/tasks/{id:long}/log", async (RecordingManager manager, long id) =>
    {
        var task = manager.GetTask(id);
        if (task?.FilePath is null)
        {
            return Results.NotFound(ApiResponse.Create("任务没有录制文件"));
        }

        var logPath = Path.ChangeExtension(task.FilePath, ".log");
        if (!File.Exists(logPath))
        {
            return Results.NotFound(ApiResponse.Create("录制日志不存在"));
        }

        return Results.Ok(await ReadLogFileAsync(logPath));
    });

    app.MapGet("/api/logs", () =>
    {
        if (!Directory.Exists(logsPath))
        {
            return Results.Ok(new List<LogFileInfo>());
        }

        var files = Directory.EnumerateFiles(logsPath, "log-*.txt", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .Select(info => new LogFileInfo
            {
                FileName = info.Name,
                FileSizeBytes = info.Length,
                ModifiedAt = new DateTimeOffset(info.LastWriteTimeUtc)
            })
            .ToList();

        return Results.Ok(files);
    });

    app.MapGet("/api/logs/{fileName}", async (string fileName) =>
    {
        if (!TryGetLogPath(logsPath, fileName, out var logPath))
        {
            return Results.NotFound(ApiResponse.Create("日志文件不存在"));
        }

        return Results.Ok(await ReadLogFileAsync(logPath));
    });

    app.MapGet("/api/logs/{fileName}/download", (string fileName) =>
    {
        if (!TryGetLogPath(logsPath, fileName, out var logPath))
        {
            return Results.NotFound(ApiResponse.Create("日志文件不存在"));
        }

        return Results.File(logPath, "text/plain; charset=utf-8", fileName);
    });

    app.MapGet("/api/system/status", (ConfigurationService configurationService, UpdateCheckState updateCheckState) =>
    {
        var config = configurationService.GetAppConfig();
        var disk = RecordingDiskStatus.Read(config.RecordPath);
        var update = updateCheckState.Snapshot();
        var status = new SystemStatus
        {
            Version = AppVersion.Current,
            LatestVersion = update.LatestVersion,
            UpdateAvailable = update.UpdateAvailable,
            CurrentUser = Environment.UserName,
            SystemTime = DateTimeOffset.UtcNow,
            Disk = disk
        };
        return Results.Ok(status);
    });

    app.MapGet("/api/recordings", (ConfigurationService configurationService, RecordingManager manager) =>
    {
        var config = configurationService.GetAppConfig();
        var recordPath = ResolveRecordPath(config.RecordPath);
        if (!Directory.Exists(recordPath))
        {
            return Results.Ok(new List<RecordingFileInfo>());
        }

        var activePaths = manager.GetActiveOutputPaths();
        var tasksByPath = manager.GetRecordingTasksByPath();
        var files = new DirectoryInfo(recordPath).EnumerateFiles()
            .Where(info => string.Equals(info.Extension, ".ts", StringComparison.OrdinalIgnoreCase))
            .Where(info => info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && !activePaths.Contains(info.FullName))
            .Select(info => RecordingManager.GetRecordingFileInfo(info,
                tasksByPath.GetValueOrDefault(RecordingManager.RecordingPathKey(info.FullName))))
            .OrderByDescending(f => f.RecordedAt)
            .ToList();

        return Results.Ok(files);
    });

    app.MapPost("/api/recordings/protection", (
        ConfigurationService configurationService,
        RecordingManager manager,
        RecordingFileProtectionRequest request) =>
    {
        var recordPath = ResolveRecordPath(configurationService.GetAppConfig().RecordPath);
        var error = manager.SetRecordingProtection(recordPath, request.FileName, request.IsProtected);
        return error is null ? Results.NoContent() : Results.BadRequest(ApiResponse.Create(error));
    });

    app.MapPost("/api/recordings/bulk-delete", (
        ConfigurationService configurationService,
        RecordingManager manager,
        RecordingFileDeleteRequest request,
        HttpContext context) =>
    {
        var config = configurationService.GetAppConfig();
        var recordPath = ResolveRecordPath(config.RecordPath);
        var clientIp = context.Connection.RemoteIpAddress?.ToString();
        var result = manager.DeleteRecordingFiles(recordPath, request.FileNames, clientIp);
        return Results.Ok(result);
    });

    app.MapGet("/api/recordings/duration/{fileName}", (ConfigurationService configurationService, string fileName) =>
    {
        var config = configurationService.GetAppConfig();
        var recordPath = ResolveRecordPath(config.RecordPath);
        var resolve = RecordingFileResolver.Resolve(recordPath, fileName, out var fullPath);
        return resolve switch
        {
            RecordingFileResolveResult.Ok => Results.Ok(new RecordingDurationInfo
            {
                DurationSeconds = RecordingPcrDurationProbe.TryEstimateDurationSeconds(fullPath)
            }),
            RecordingFileResolveResult.NotFound => Results.NotFound(ApiResponse.Create("录制文件不存在")),
            _ => Results.BadRequest(ApiResponse.Create("非法路径"))
        };
    });

    app.MapMethods("/api/recordings/play/{fileName}", ["GET", "HEAD"], (ConfigurationService configurationService, string fileName) =>
    {
        var config = configurationService.GetAppConfig();
        var recordPath = ResolveRecordPath(config.RecordPath);
        var resolve = RecordingFileResolver.Resolve(recordPath, fileName, out var fullPath);
        return resolve switch
        {
            RecordingFileResolveResult.Ok => Results.File(fullPath, GetPlaybackContentType(fullPath), enableRangeProcessing: true),
            RecordingFileResolveResult.NotFound => Results.NotFound(ApiResponse.Create("录制文件不存在")),
            _ => Results.BadRequest(ApiResponse.Create("非法路径"))
        };
    }).WithMetadata(playbackLinks);

    app.MapGet("/api/recordings/mediainfo", async (ConfigurationService configurationService, string filePath) =>
    {
        var config = configurationService.GetAppConfig();
        var recordPath = ResolveRecordPath(config.RecordPath);
        if (!IsPathUnderRoot(recordPath, filePath))
        {
            return Results.BadRequest(ApiResponse.Create("非法路径"));
        }

        if (!File.Exists(filePath))
        {
            return Results.NotFound(ApiResponse.Create("录制文件不存在"));
        }

        var info = await GetMediaInfoAsync(filePath);
        return Results.Ok(new MediaInfoResponse { Content = info });
    });

    Log.Information("映射EPG端点...");
    // 映射EPG API端点
    app.MapEpgEndpoints();
    Log.Information("EPG端点映射完成");

    Log.Information("映射MCP端点...");
    app.MapMcp("/mcp");
    Log.Information("MCP端点映射完成");

    Log.Information("注册生命周期回调...");
    app.Lifetime.ApplicationStopping.Register(() =>
    {
        Log.Information("正在停止所有录制会话...");
        var manager = app.Services.GetRequiredService<RecordingManager>();
        // 立即停止收流，RecordingBackgroundService.StopAsync 会等待同一批会话收尾。
        _ = manager.ShutdownAsync();
    });
    Log.Information("生命周期回调注册完成");

    Log.Information("完成配置，准备启动...");
    app.MapFallbackToFile("index.html", staticFileOptions);
    Log.Information("Fallback路由配置完成");

    Log.Information("监听地址: {Urls}", string.Join(", ", serverUrls));
    Log.Information("正在启动 Web 主机...");
    app.Run();

}
catch (Exception ex)
{
    Log.Fatal(ex, "应用程序启动失败");
    throw;
}
finally
{
    Log.Information("应用程序关闭中...");
    Log.CloseAndFlush();
}

static RecordingTaskDto ToDto(RecordingTask task) => RecordingManager.ToDto(task);

static bool TryParseHistoryTime(string? value, out DateTimeOffset? time)
{
    time = null;
    if (value is null)
    {
        return true;
    }

    if (!DateTimeOffset.TryParseExact(value,
        [
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
            "yyyy-MM-dd'T'HH:mm'Z'", "yyyy-MM-dd'T'HH:mmzzz"
        ],
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
    {
        return false;
    }
    time = parsed;
    return true;
}

static Task<string> GetMediaInfoAsync(string filePath) => MediaInfoReader.ReadAsync(filePath);

static bool TryGetLogPath(string rootPath, string fileName, out string logPath)
{
    logPath = string.Empty;
    if (string.IsNullOrWhiteSpace(fileName) ||
        !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
        !fileName.StartsWith("log-", StringComparison.OrdinalIgnoreCase) ||
        !fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    var candidate = Path.Combine(rootPath, fileName);
    if (!File.Exists(candidate))
    {
        return false;
    }

    logPath = candidate;
    return true;
}

static async Task<LogFileContent> ReadLogFileAsync(string path, int maxBytes = 256 * 1024)
{
    var info = new FileInfo(path);
    await using var stream = new FileStream(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan);
    var length = stream.Length;
    var readLength = (int)Math.Min(length, maxBytes);
    var buffer = new byte[readLength];
    if (readLength > 0)
    {
        stream.Seek(length - readLength, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(buffer);
    }

    var content = Encoding.UTF8.GetString(buffer);
    var truncated = length > readLength;
    if (truncated)
    {
        content = $"（仅显示最后 {Math.Max(1, readLength / 1024)} KB）\n{content}";
    }

    return new LogFileContent
    {
        FileName = info.Name,
        Content = content,
        Truncated = truncated,
        ModifiedAt = new DateTimeOffset(info.LastWriteTimeUtc)
    };
}

static string ResolveRecordPath(string recordPath) => RecordingDiskStatus.ResolveRecordPath(recordPath);

static bool IsPathUnderRoot(string rootPath, string targetPath)
    => RecordingFileResolver.IsPathUnderRoot(rootPath, targetPath);

static string GetPlaybackContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
{
    ".ts" => "video/mp2t",
    ".mp4" => "video/mp4",
    ".mkv" => "video/x-matroska",
    ".m4v" => "video/mp4",
    _ => "application/octet-stream"
};

static AppConfig LoadAppConfig()
{
    try
    {
        var basePath = AppContext.BaseDirectory;
        var configPath = Path.Combine(basePath, "recsettings.json");
        if (!File.Exists(configPath))
        {
            return new AppConfig();
        }

        var json = File.ReadAllText(configPath);
        return JsonSerializer.Deserialize(json, RtspJsonContext.Default.AppConfig) ?? new AppConfig();
    }
    catch
    {
        return new AppConfig();
    }
}

static string[] ApplyServerUrls(WebApplicationBuilder builder, AppConfig config, StartupOptions startupOptions)
{
    var port = config.Port <= 0 ? 8080 : config.Port;
    var hosts = config.Host is { Length: > 0 } ? config.Host : ["0.0.0.0"];
    var httpsConfig = config.Https ?? new HttpsConfig();
    var httpsEnabled = startupOptions.HttpsEnabled ?? httpsConfig.Enabled;
    var httpsPort = startupOptions.HttpsPort ?? (httpsConfig.Port <= 0 ? 8443 : httpsConfig.Port);
    var plan = httpsEnabled
        ? ListenAddressResolver.Resolve(port, hosts, httpsPort)
        : ListenAddressResolver.Resolve(port, hosts);
    if (httpsEnabled)
    {
        var certificate = HttpsCertificateService.EnsureCertificate(AppContext.BaseDirectory, hosts);
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate.Certificate));
        var certificateDirectory = Path.GetDirectoryName(certificate.CertificatePath);
        if (!string.IsNullOrEmpty(certificateDirectory) &&
            !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(certificateDirectory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            Log.Warning("程序目录不可写，HTTPS 证书已改存到: {Directory}", certificateDirectory);
        }
        Log.Information("HTTPS 已启用，证书: {CertificatePath}（{State}），公钥证书: {PublicCertificatePath}，SHA-256: {Fingerprint}",
            certificate.CertificatePath, certificate.Generated ? "新生成" : "已加载",
            certificate.PublicCertificatePath, certificate.Fingerprint);
        Log.Information("自签证书首次访问会提示不受信任，请在浏览器手动继续访问或信任公钥证书。");
    }
    foreach (var hint in plan.Hints)
    {
        Log.Information("监听地址: {Hint}", hint);
    }

    builder.WebHost.UseUrls(plan.Urls);
    return plan.Urls;
}