using System.Runtime.InteropServices;
using MiniOcr;
using Sdcb.SimdPaddleOCR;
using PDFtoImage.Parallel;
using MiniOcr.Models;
using MiniOcr.Services;

// PDFtoImage.Parallel re-launches this executable as a render worker and sets
// PDFTOIMAGE_PARALLEL_WORKER_PIPE. Native AOT enters that path from a module
// initializer (CoreCLR from a startup hook) and exits before Main. If the
// bootstrap was trimmed away, the variable is still set here — refuse to start
// the web host or load OCR models in the child.
if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PDFTOIMAGE_PARALLEL_WORKER_PIPE")))
{
    Console.Error.WriteLine(
        "PDFtoImage.Parallel worker bootstrap did not run; refusing to start the MiniOcr host.");
    Environment.Exit(1);
}

if (OcrCli.IsHelp(args))
{
    OcrCli.PrintHelp();
    return;
}

// One-shot OCR and --compare must not build the web host, bind a port, or start
// cluster / Nacos / challenge services. --urls keeps the server path below.
if (OcrCompareRunner.IsRequested(args) || OcrCli.IsOneShot(args))
{
    using ILoggerFactory toolLogs = LoggerFactory.Create(logging =>
    {
        logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        logging.SetMinimumLevel(LogLevel.Information);
    });
    ILogger toolLogger = toolLogs.CreateLogger("MiniOcr.Startup");
    AppConfigStore.LoadResult toolConfig = AppConfigStore.LoadOrCreate(toolLogger);
    Environment.ExitCode = OcrCompareRunner.IsRequested(args)
        ? await OcrCompareRunner.RunAsync(args, toolConfig.Config, toolLogs)
        : await OcrCli.RunAsync(args, toolConfig.Config, toolLogs);
    return;
}

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
// CreateSlimBuilder ships without the template's appsettings.json, so every
// cluster HTTP call is Information: hosting "Request starting/finished" plus
// "Executing endpoint" on the coordinator, and four HttpClient lines per call
// on the worker. Idle dispatch polls (4 Hz) drown OCR progress. Match the
// ASP.NET template for Microsoft.AspNetCore, and keep HttpClient at Warning,
// unless Logging:LogLevel already sets that category.
QuietFrameworkRequestLogs(builder, "Microsoft.AspNetCore", LogLevel.Warning);
QuietFrameworkRequestLogs(builder, "System.Net.Http.HttpClient", LogLevel.Warning);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 300L * 1024 * 1024;
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 300L * 1024 * 1024;
    options.ValueLengthLimit = 32 * 1024;
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Relaxed);
});

builder.Services.AddHttpClient<ParallelPdfDownloader>(client =>
{
    client.Timeout = TimeSpan.FromMinutes(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MiniOcr/1.0 (+https://github.com/huiyuanai709/miniocr)");
    client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
});

builder.Services.AddHttpClient(ChallengeJobService.CallbackHttpClientName, client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MiniOcr/1.0 (+challenge-callback)");
});

using ILoggerFactory bootstrapLogs = LoggerFactory.Create(logging =>
{
    logging.AddConsole();
    logging.SetMinimumLevel(LogLevel.Information);
});
ILogger bootstrapLogger = bootstrapLogs.CreateLogger("MiniOcr.Startup");

AppConfigStore.LoadResult configLoad = AppConfigStore.LoadOrCreate(bootstrapLogger);
AppConfigFile appConfig = configLoad.Config;
string configPath = configLoad.ConfigPath;
bool configFileExisted = configLoad.ConfigFileExisted;
LlmRuntimeConfig llmConfig = AppConfigStore.ResolveLlm(appConfig);
OcrRuntimeConfig runtimeConfig = OcrRuntimeConfig.FromAppConfig(appConfig);
ClusterRuntimeConfig clusterConfig = ClusterRuntimeConfig.Resolve(appConfig);
ChallengeRuntimeConfig challengeConfig = ChallengeRuntimeConfig.Resolve(appConfig);

string traceDirectory = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? Directory.GetCurrentDirectory();
OcrTraceLog ocrTrace = OcrTraceLog.Create(bootstrapLogger, directory: traceDirectory);
builder.Services.AddSingleton(ocrTrace);
builder.Services.AddHostedService(sp => sp.GetRequiredService<OcrTraceLog>());

// ocr.mode=llm needs a usable LLM; otherwise fall back to local with a clear warning.
if (runtimeConfig.IsLlmMode && !llmConfig.IsUsable)
{
    bootstrapLogger.LogWarning(
        "ocr.mode=llm but LLM is not usable (need llm.enabled + apiKey/apiKeys + baseUrl + model); falling back to local Paddle OCR");
    runtimeConfig = runtimeConfig.WithMode("local");
}

WeChatOcrEngine? wechatEngine = null;
string wechatStatus = "off";
if (runtimeConfig.IsWeChatMode)
{
    WeChatOcrLocation location = WeChatOcrLocator.Locate(
        WeChatLocateInput.FromConfig(runtimeConfig),
        FileSystemWeChatProbe.Instance);
    Console.WriteLine(location.Report);
    WeChatStartupDecision decision = WeChatStartup.Decide(
        WeChatStartup.IsWindowsX64(),
        location,
        runtimeConfig.WeChatFallbackToLocal);
    if (!decision.Ready)
    {
        string banner = decision.Message +
            (decision.FailProcess
                ? "\nRefusing to start. Set ocr.wechatFallbackToLocal=true or MINIOCR_WECHAT_FALLBACK=1 to use local Paddle instead."
                : "\nFalling back to local Paddle OCR.");
        Console.Error.WriteLine(banner);
        bootstrapLogger.LogWarning("{Message}", banner);
        if (decision.FailProcess)
        {
            Environment.ExitCode = 1;
            return;
        }

        wechatStatus = "fallback: " + FirstLine(decision.Message);
        runtimeConfig = runtimeConfig.WithMode("local");
    }
    else
    {
        try
        {
            wechatEngine = await WeChatOcrEngine.ConnectAsync(
                location,
                runtimeConfig,
                bootstrapLogs.CreateLogger<WeChatOcrEngine>(),
                CancellationToken.None);
            wechatStatus = "ready";
        }
        catch (Exception ex)
        {
            string banner =
                "ocr.mode=wechat failed to connect: " + ex.Message +
                (runtimeConfig.WeChatFallbackToLocal
                    ? "\nFalling back to local Paddle OCR."
                    : "\nRefusing to start. Set ocr.wechatFallbackToLocal=true or MINIOCR_WECHAT_FALLBACK=1 to use local Paddle instead.");
            Console.Error.WriteLine(banner);
            bootstrapLogger.LogWarning(ex, "WeChat OCR connect failed");
            if (!runtimeConfig.WeChatFallbackToLocal)
            {
                Environment.ExitCode = 1;
                return;
            }

            wechatStatus = "fallback: " + FirstLine(ex.Message);
            runtimeConfig = runtimeConfig.WithMode("local");
        }
    }
}

ParallelPdfProcessor? parallelRenderer = null;
if (runtimeConfig.IsParallelRender)
{
    (runtimeConfig, parallelRenderer) = await PdfParallelStartup.ProbeAsync(runtimeConfig, bootstrapLogger);
}

string apiKeyStatus = llmConfig.ApiKeyCount == 0 ? "(empty)" : "(set)";
bool llmOcrMode = runtimeConfig.IsLlmMode;

Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
Console.WriteLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
Console.WriteLine(
    $"Config: path={configPath} existed={configFileExisted} source={configLoad.PathSource}");
Console.WriteLine(
    $"CPU auto-scale: ProcessorCount={runtimeConfig.ProcessorCount}, autoScaleFromCpu={runtimeConfig.AutoScaleFromCpu}");
Console.WriteLine(
    $"OCR mode={runtimeConfig.Mode}, knobs: engines={runtimeConfig.EngineCount}, dpi={runtimeConfig.DefaultDpi}, " +
    $"backend={runtimeConfig.Backend}, lineWorkers={runtimeConfig.LineWorkerCount}, detThreads={runtimeConfig.DetIntraOpThreads}, " +
    $"recIntraOpThreads={runtimeConfig.RecIntraOpThreads}, recBatch={runtimeConfig.RecBatchLines}, " +
    $"useCls={runtimeConfig.UseDirectionClassification}, antiAlias={runtimeConfig.AntiAliasing}, " +
    $"detLimitSide={runtimeConfig.DetLimitSideLength}, rasterWorkers={runtimeConfig.RasterWorkerCount}, " +
    $"renderMode={runtimeConfig.RenderMode}, renderProcesses={runtimeConfig.RenderProcessCount}, " +
    $"textLayer={runtimeConfig.TextLayer}, " +
    $"wechatInstances={runtimeConfig.WeChatInstances}, wechatStatus={wechatStatus}");
Console.WriteLine(
    $"LLM: enabled={llmConfig.Enabled}, usable={llmConfig.IsUsable}, " +
    $"model={llmConfig.Model}, baseUrl={llmConfig.BaseUrl}, " +
    $"maxConcurrency={llmConfig.MaxConcurrency}, maxConcurrencyPerKey={llmConfig.MaxConcurrencyPerKey}, apiKeyCount={llmConfig.ApiKeyCount}, pagesPerRequest={llmConfig.PagesPerRequest}, " +
    $"nerMaxAttempts={llmConfig.NerMaxAttempts}, " +
    $"maxCharsPerRequest={llmConfig.MaxCharsPerRequest}, " +
    $"ocrConcurrency={llmConfig.OcrConcurrency}, ocrJpegQuality={llmConfig.OcrJpegQuality}, " +
    $"thinking={llmConfig.Thinking}, fallbackToHeuristics={llmConfig.FallbackToHeuristics}, apiKey={apiKeyStatus}");

OcrEngine? engine = null;
if (llmOcrMode)
{
    Console.WriteLine($"Skipping {ClusterRuntimeConfig.LocalModelName} / PaddleOcrAll — ocr.mode=llm (vision OCR).");
}
else if (runtimeConfig.IsWeChatMode)
{
    Console.WriteLine(
        $"Skipping {ClusterRuntimeConfig.LocalModelName} / PaddleOcrAll — ocr.mode=wechat ({wechatEngine?.KindName}, instances={wechatEngine?.InstanceCount ?? 0}).");
}
else
{
    Console.WriteLine($"Loading {ClusterRuntimeConfig.LocalModelName} OCR models...");
    engine = await OcrEngine.CreateAsync(
        bootstrapLogs.CreateLogger<OcrEngine>(),
        runtimeConfig);
    if (engine.EngineCount != runtimeConfig.EngineCount)
        runtimeConfig = runtimeConfig.With(engineCount: engine.EngineCount);
    Console.WriteLine($"OCR backend requested={runtimeConfig.Backend} effective={engine.EffectiveBackend}");
    if (engine.EffectiveBackend == "metal" && !string.IsNullOrEmpty(engine.GpuDeviceName))
    {
        Console.WriteLine(
            $"Metal device: {engine.GpuDeviceName} recommendedWorkingSetMB={engine.GpuMemoryBytes / (1024 * 1024)} bufferCapMB={engine.GpuBufferCapBytes / (1024 * 1024)} engines={engine.EngineCount}");
    }
    else if (!string.IsNullOrEmpty(engine.VulkanDeviceName))
    {
        Console.WriteLine(
            $"Vulkan device: {engine.VulkanDeviceName} deviceLocalMB={engine.VulkanDeviceLocalBytes / (1024 * 1024)} bufferCapMB={engine.VulkanBufferCapBytes / (1024 * 1024)} engines={engine.EngineCount} fence={OcrVulkan.FenceWait} initMs={OcrVulkan.InitMs:F0}");
        if (!string.IsNullOrEmpty(OcrVulkan.PipelineCachePath))
        {
            long cacheBytes = 0;
            try
            {
                if (File.Exists(OcrVulkan.PipelineCachePath))
                    cacheBytes = new FileInfo(OcrVulkan.PipelineCachePath).Length;
            }
            catch (IOException) { }
            Console.WriteLine(
                $"Vulkan pipeline cache: {OcrVulkan.PipelineCachePath} restored={OcrVulkan.PipelineCacheRestored} bytes={cacheBytes}");
        }
    }
}

builder.Services.AddSingleton(runtimeConfig);
builder.Services.AddSingleton(llmConfig);
builder.Services.AddSingleton(challengeConfig);
if (challengeConfig.Enabled)
{
    Console.WriteLine(
        $"Local PDF dir: {challengeConfig.ResourceDir} (read-only; fileId f1 opens f1.pdf, url optional)");
}
else
{
    Console.WriteLine("Local PDF dir: unset (POST /ocr uses url, path, or upload)");
}
if (engine is not null)
    builder.Services.AddSingleton(engine);
if (wechatEngine is not null)
    builder.Services.AddSingleton(wechatEngine);

LlmKeyPool llmKeys = LlmKeyPool.FromConfig(llmConfig);
builder.Services.AddSingleton(llmKeys);

builder.Services.AddHttpClient(nameof(LlmEntityExtractor), (sp, client) =>
{
    LlmRuntimeConfig cfg = sp.GetRequiredService<LlmRuntimeConfig>();
    client.Timeout = TimeSpan.FromSeconds(cfg.TimeoutSeconds);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MiniOcr/1.0 (+LLM-NER)");
});
builder.Services.AddSingleton<LlmEntityExtractor>(sp =>
{
    IHttpClientFactory factory = sp.GetRequiredService<IHttpClientFactory>();
    HttpClient http = factory.CreateClient(nameof(LlmEntityExtractor));
    return new LlmEntityExtractor(
        http,
        sp.GetRequiredService<LlmRuntimeConfig>(),
        sp.GetRequiredService<ILogger<LlmEntityExtractor>>(),
        sp.GetRequiredService<LlmKeyPool>());
});

builder.Services.AddHttpClient(nameof(LlmVisionOcr), (sp, client) =>
{
    LlmRuntimeConfig cfg = sp.GetRequiredService<LlmRuntimeConfig>();
    client.Timeout = TimeSpan.FromSeconds(cfg.TimeoutSeconds);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MiniOcr/1.0 (+LLM-vision-OCR)");
});
builder.Services.AddSingleton<LlmVisionOcr>(sp =>
{
    IHttpClientFactory factory = sp.GetRequiredService<IHttpClientFactory>();
    HttpClient http = factory.CreateClient(nameof(LlmVisionOcr));
    return new LlmVisionOcr(
        http,
        sp.GetRequiredService<LlmRuntimeConfig>(),
        sp.GetRequiredService<ILogger<LlmVisionOcr>>(),
        sp.GetRequiredService<LlmKeyPool>());
});

if (clusterConfig.Enabled)
{
    int localSlots = runtimeConfig.IsWeChatMode
        ? Math.Max(1, wechatEngine?.InstanceCount ?? runtimeConfig.WeChatInstances)
        : (engine?.EngineCount ?? runtimeConfig.EngineCount);
    int clusterCapacity = clusterConfig.EffectiveCapacity(
        localSlots,
        llmConfig.OcrConcurrency,
        runtimeConfig.IsLlmMode);
    string clusterModel = runtimeConfig.IsLlmMode
        ? llmConfig.Model
        : runtimeConfig.IsWeChatMode
            ? "wechat-" + (wechatEngine?.KindName ?? "plugin")
            : ClusterRuntimeConfig.LocalModelName;
    var clusterSelf = new ClusterSelf
    {
        NodeId = clusterConfig.NodeId,
        Role = clusterConfig.Role,
        Capacity = clusterCapacity,
        EngineCount = engine?.EngineCount ?? (runtimeConfig.IsWeChatMode ? localSlots : 0),
        OcrMode = runtimeConfig.Mode,
        Model = clusterModel,
        Dpi = runtimeConfig.DefaultDpi,
        AdvertiseUrl = clusterConfig.AdvertiseUrl,
        LlmConfigured = llmConfig.IsUsable,
        NerConcurrency = llmConfig.IsUsable && clusterConfig.DistributedNer
            ? llmConfig.MaxConcurrency
            : 0,
    };
    builder.Services.AddSingleton(clusterConfig);
    builder.Services.AddSingleton(clusterSelf);
    builder.Services.AddSingleton(sp =>
    {
        var registry = new ClusterNodeRegistry(
            clusterSelf,
            Math.Max(3_000, clusterConfig.HealthIntervalMs * 3));
        if (clusterConfig.IsCoordinator)
        {
            foreach (ClusterWorkerEndpoint worker in clusterConfig.Workers)
                registry.SeedWorker(worker.Url, worker.Capacity);
        }

        return registry;
    });
    builder.Services.AddHttpClient(ClusterCoordinator.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromMinutes(10);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MiniOcr/1.0 (+cluster)");
    });
    builder.Services.AddSingleton<ClusterCoordinator>();
    Console.WriteLine(
        $"Cluster: enabled role={clusterConfig.Role} nodeId={clusterConfig.NodeId} " +
        $"capacity={clusterCapacity} model={clusterModel} dpi={runtimeConfig.DefaultDpi} " +
        $"workers={clusterConfig.Workers.Count} advertise={clusterConfig.AdvertiseUrl} " +
        $"coordinator={clusterConfig.CoordinatorUrl} verboseDispatch={(clusterConfig.VerboseDispatch ? "on" : "off")} " +
        $"distributedNer={(clusterConfig.DistributedNer ? "on" : "off")} token=(set)");

    // Nacos service discovery: register this node and pull worker list from Nacos.
    if (clusterConfig.UseNacos && clusterConfig.Nacos is not null)
    {
        builder.Services.AddHttpClient<NacosClient>("MiniOcr.Nacos", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MiniOcr/1.0 (+nacos)");
        });
        builder.Services.AddSingleton(sp =>
        {
            IHttpClientFactory factory = sp.GetRequiredService<IHttpClientFactory>();
            HttpClient http = factory.CreateClient("MiniOcr.Nacos");
            return new NacosClient(http, clusterConfig.Nacos, sp.GetRequiredService<ILogger<NacosClient>>());
        });
        Console.WriteLine(
            $"Nacos: enabled server={clusterConfig.Nacos.ServerAddr} service={clusterConfig.Nacos.ServiceName} " +
            $"group={clusterConfig.Nacos.GroupName} cluster={clusterConfig.Nacos.ClusterName} " +
            $"namespace={clusterConfig.Nacos.Namespace} auth={(clusterConfig.Nacos.HasAuth() ? "on" : "off")}");
    }
}
else
{
    Console.WriteLine(clusterConfig.DisabledReason is { Length: > 0 }
        ? "Cluster: off (" + clusterConfig.DisabledReason + ")"
        : "Cluster: off");
}

builder.Services.AddSingleton<PdfOcrPipeline>(sp =>
{
    OcrRuntimeConfig cfg = sp.GetRequiredService<OcrRuntimeConfig>();
    return new PdfOcrPipeline(
        cfg,
        sp.GetRequiredService<ILogger<PdfOcrPipeline>>(),
        engine: sp.GetService<OcrEngine>(),
        llm: sp.GetService<LlmEntityExtractor>(),
        vision: sp.GetService<LlmVisionOcr>(),
        wechat: sp.GetService<WeChatOcrEngine>(),
        cluster: sp.GetService<ClusterCoordinator>(),
        parallelRenderer: parallelRenderer);
});
if (clusterConfig.Enabled)
{
    builder.Services.AddSingleton<ClusterWorkerHost>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ClusterCoordinator>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ClusterWorkerHost>());
    if (clusterConfig.UseNacos)
    {
        builder.Services.AddSingleton<NacosHostedService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<NacosHostedService>());
    }
}

builder.Services.AddSingleton(sp => new ChallengeJobService(
    sp.GetRequiredService<ParallelPdfDownloader>(),
    sp.GetRequiredService<PdfOcrPipeline>(),
    sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<ILogger<ChallengeJobService>>(),
    sp.GetService<ClusterCoordinator>(),
    sp.GetRequiredService<OcrTraceLog>(),
    sp.GetRequiredService<ChallengeRuntimeConfig>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChallengeJobService>());

WebApplication app = builder.Build();
if (clusterConfig.Enabled)
    ClusterEndpoints.Map(app);
ILogger logger = app.Logger;

IHostApplicationLifetime lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() =>
{
    PdfOcrPipeline? pipeline = app.Services.GetService<PdfOcrPipeline>();
    if (pipeline is not null)
        pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
    if (engine is not null)
        engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
    if (wechatEngine is not null)
        wechatEngine.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

app.MapGet("/health", (IServiceProvider sp) =>
{
    OcrEngine? ocr = sp.GetService<OcrEngine>();
    LlmRuntimeConfig llm = sp.GetRequiredService<LlmRuntimeConfig>();
    OcrRuntimeConfig cfg = sp.GetRequiredService<OcrRuntimeConfig>();
    return Results.Json(
        new HealthResponse
        {
            Status = "ok",
            ModelsLoaded = ocr?.IsLoaded ?? false,
            Runtime = RuntimeInformation.FrameworkDescription,
            ProcessorCount = cfg.ProcessorCount,
            EngineCount = ocr?.EngineCount ?? wechatEngine?.InstanceCount ?? 0,
            LineWorkerCount = ocr?.LineWorkerCount ?? 0,
            DetIntraOpThreads = ocr?.DetIntraOpThreads ?? 0,
            DefaultDpi = cfg.DefaultDpi,
            UseDirectionClassification = cfg.UseDirectionClassification,
            AntiAliasing = cfg.AntiAliasing,
            RasterWorkerCount = cfg.RasterWorkerCount,
            RenderMode = cfg.RenderMode,
            RenderProcessCount = cfg.RenderProcessCount,
            TextLayer = cfg.TextLayer,
            RecBatchLines = cfg.RecBatchLines,
            OcrBackend = ocr?.EffectiveBackend ?? cfg.Backend,
            RecIntraOpThreads = cfg.RecIntraOpThreads,
            VulkanDevice = ocr?.VulkanDeviceName ?? "",
            VulkanDeviceLocalBytes = ocr?.VulkanDeviceLocalBytes ?? 0,
            GpuDevice = ocr?.GpuDeviceName ?? "",
            GpuMemoryBytes = ocr?.GpuMemoryBytes ?? 0,
            DetLimitSideLength = cfg.DetLimitSideLength,
            AutoScaleFromCpu = cfg.AutoScaleFromCpu,
            ConfigPath = configPath,
            ConfigFileExisted = configFileExisted,
            ConfigPathSource = configLoad.PathSource,
            OcrMode = cfg.Mode,
            OcrModel = cfg.IsLlmMode || cfg.IsWeChatMode ? "" : ClusterRuntimeConfig.LocalModelName,
            WeChatKind = wechatEngine?.KindName ?? "",
            WeChatPluginPath = wechatEngine?.PluginPath ?? "",
            WeChatDir = wechatEngine?.WeChatDir ?? "",
            WeChatInstances = wechatEngine?.InstanceCount ?? 0,
            WeChatStatus = wechatStatus,
            LlmOcrConcurrency = llm.OcrConcurrency,
            LlmEnabled = llm.Enabled,
            LlmUsable = llm.IsUsable,
            LlmModel = llm.Model,
            LlmBaseUrl = llm.BaseUrl,
            LlmFallbackToHeuristics = llm.FallbackToHeuristics,
            LlmApiKey = apiKeyStatus,
            Cluster = BuildClusterHealth(sp),
        },
        AppJsonContext.Relaxed.HealthResponse);
});

async Task<IResult> HandleChallengeAsync(
    HttpRequest httpRequest,
    ChallengeJobService jobs,
    ChallengeRuntimeConfig challenge,
    CancellationToken ct)
{
    ChallengeRequest? body;
    try
    {
        body = await httpRequest.ReadFromJsonAsync(AppJsonContext.Relaxed.ChallengeRequest, ct)
            .ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Challenge JSON parse failed");
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = InvalidJsonMessage(ex) },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    if (body is null)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = "Empty body." },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    if (string.IsNullOrWhiteSpace(body.Key) ||
        string.IsNullOrWhiteSpace(body.CallbackUrl) ||
        body.Files is null ||
        body.Files.Count == 0)
    {
        return Results.Json(
            new ChallengeAckResponse
            {
                Ok = false,
                Error = ChallengeResourceFiles.RequiredFieldsError(challenge.Enabled),
            },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    if (!Uri.TryCreate(body.CallbackUrl, UriKind.Absolute, out Uri? cb) ||
        (cb.Scheme != Uri.UriSchemeHttp && cb.Scheme != Uri.UriSchemeHttps))
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = "callbackUrl must be absolute http(s)." },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    string traceEntry = httpRequest.Path.StartsWithSegments("/challenge") ? "challenge" : "root";
    string requestId = OcrTraceLog.NewRequestId();
    string? resourceDir = challenge.Enabled ? challenge.ResourceDir : null;
    List<ChallengeFileRef> files = [];
    foreach (ChallengeFileRef f in body.Files)
    {
        if (!ChallengeResourceFiles.TryAcceptFile(resourceDir, f, out ChallengeFileRef accepted))
            continue;
        files.Add(accepted);
        if (accepted.Url is not null)
            ocrTrace.Url(traceEntry, requestId, accepted.Url, accepted.FileId, body.TeamId);
    }

    if (files.Count == 0)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ChallengeResourceFiles.MissingFilesError(challenge.Enabled) },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    PdfPageSpec? challengePages;
    try
    {
        challengePages = PdfPageSpec.Combine(body.Pages, QueryPages(httpRequest));
    }
    catch (ArgumentException ex)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    ChallengeJob job = new()
    {
        TeamId = body.TeamId,
        Key = body.Key.Trim(),
        CallbackUrl = body.CallbackUrl.Trim(),
        Files = files,
        RequestId = requestId,
        TraceEntry = traceEntry,
        Pages = challengePages,
    };

    // Non-blocking enqueue when possible; if queue full, brief wait then still ack
    // (platform requires fast 200 — do not run OCR on this thread).
    if (!jobs.TryEnqueue(job))
    {
        using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waitCts.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await jobs.EnqueueAsync(job, waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning(
                "Challenge queue full; rejecting teamId={TeamId}, keyPresent=true, files={Count}",
                job.TeamId,
                job.Files.Count);
            return Results.Json(
                new ChallengeAckResponse { Ok = false, Error = "Server busy; retry shortly." },
                AppJsonContext.Relaxed.ChallengeAckResponse,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    logger.LogInformation(
        "Challenge accepted: teamId={TeamId}, keyPresent=true, files={Count}, queuedApprox={Queued}",
        job.TeamId,
        job.Files.Count,
        jobs.QueuedApprox);

    return Results.Json(
        new ChallengeAckResponse { Ok = true },
        AppJsonContext.Relaxed.ChallengeAckResponse);
}

// Optional batch callback. Same handler as POST / so a base URL works.
app.MapPost("/challenge", HandleChallengeAsync);
// Also accept POST / so serviceUrl can be the bare base URL.
app.MapPost("/", HandleChallengeAsync);

app.MapPost("/ocr", async Task<IResult> (
    HttpRequest httpRequest,
    ParallelPdfDownloader downloader,
    PdfOcrPipeline pipeline,
    OcrRuntimeConfig config,
    ChallengeRuntimeConfig challenge,
    IServiceProvider services,
    CancellationToken ct) =>
{
    // Sync debug OCR: competition-compatible request/response shapes (same builders as callback).
    OcrDebugRequest? body;
    try
    {
        body = await httpRequest.ReadFromJsonAsync(AppJsonContext.Relaxed.OcrDebugRequest, ct)
            .ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Debug /ocr JSON parse failed");
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = InvalidJsonMessage(ex) },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    if (body is null)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = "Empty body." },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    PdfPageSpec? pageSpec;
    try
    {
        pageSpec = PdfPageSpec.Combine(body.Pages, QueryPages(httpRequest));
    }
    catch (ArgumentException ex)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    string requestId = OcrTraceLog.NewRequestId();
    string? resourceDir = challenge.Enabled ? challenge.ResourceDir : null;
    List<ChallengeFileRef> files = [];
    if (body.Files is { Count: > 0 })
    {
        foreach (ChallengeFileRef f in body.Files)
        {
            if (!ChallengeResourceFiles.TryAcceptFile(resourceDir, f, out ChallengeFileRef accepted))
                continue;
            files.Add(accepted);
            if (accepted.Url is not null)
                ocrTrace.Url("ocr", requestId, accepted.Url, accepted.FileId, body.TeamId);
        }
    }
    else if (!string.IsNullOrWhiteSpace(body.Url))
    {
        // Legacy { "url", "dpi" } → files:[{fileId:"f1",url}]
        if (!Uri.TryCreate(body.Url, UriKind.Absolute, out Uri? fu) ||
            (fu.Scheme != Uri.UriSchemeHttp && fu.Scheme != Uri.UriSchemeHttps))
        {
            return Results.Json(
                new ChallengeAckResponse { Ok = false, Error = "url must be absolute http(s)." },
                AppJsonContext.Relaxed.ChallengeAckResponse,
                statusCode: StatusCodes.Status400BadRequest);
        }

        files.Add(new ChallengeFileRef { FileId = "f1", Url = body.Url.Trim() });
        ocrTrace.Url("ocr", requestId, body.Url, "f1", body.TeamId);
    }

    int? dpi = body.Dpi;
    if (dpi is null &&
        httpRequest.Query.TryGetValue("dpi", out var dpiQuery) &&
        int.TryParse(dpiQuery.FirstOrDefault(), out int dpiFromQuery))
    {
        dpi = dpiFromQuery;
    }

    dpi ??= config.DefaultDpi;
    OcrPresentation presentation;
    try
    {
        presentation = OcrPresentation.Read(httpRequest, body, form: null);
    }
    catch (ArgumentException ex)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    OcrCallOptions? call = presentation.ToCall();

    if (files.Count == 0 && !string.IsNullOrWhiteSpace(body.Path))
    {
        try
        {
            OcrInput.Loaded loaded = OcrInput.ReadPath(body.Path);
            string downloadMode = loaded.IsImage ? "local-image" : "local-file";
            using IDisposable? traceScope = ocrTrace.Enabled
                ? OcrTraceLog.BeginScope(requestId, "ocr", "f1", body.TeamId)
                : null;
            OcrResponse ocr = loaded.IsImage
                ? await pipeline.ProcessImageAsync(loaded.Bytes, downloadMs: 0, downloadMode, ct, pageSpec, call)
                    .ConfigureAwait(false)
                : await RunLocalPdfAsync(loaded.Bytes).ConfigureAwait(false);

            if (ocrTrace.Enabled)
            {
                ocrTrace.Text(
                    "ocr", requestId, "f1", url: null, ocr.PageCount, OcrTracePages.Copy(ocr.Pages),
                    body.TeamId, downloadMode, path: body.Path,
                    requestedPages: ocr.RequestedPages, processedPages: ocr.ProcessedPages,
                    documentPages: ocr.DocumentPages, bytesFetched: ocr.BytesFetched,
                    rangeReads: ocr.RangeReads);
            }

            return FinishDebug(body.TeamId, body.Key, "f1", ocr, presentation, config.Mode, call);

            async Task<OcrResponse> RunLocalPdfAsync(byte[] pdf)
            {
                using RentedBuffer buffer = LocalPdfFile.RentCopy(pdf);
                return await pipeline
                    .ProcessAsync(buffer, downloadMs: 0, downloadMode: "local-file", ct, dpi, pages: pageSpec, call: call)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidOperationException)
        {
            return Results.Json(
                new ChallengeAckResponse { Ok = false, Error = ex.Message },
                AppJsonContext.Relaxed.ChallengeAckResponse,
                statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Debug /ocr local path failed");
            return Results.Json(
                new ChallengeAckResponse { Ok = false, Error = "OCR failed: " + ex.Message },
                AppJsonContext.Relaxed.ChallengeAckResponse,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    if (files.Count == 0)
    {
        return Results.Json(
            new ChallengeAckResponse
            {
                Ok = false,
                Error = challenge.Enabled
                    ? "Required: files[{fileId}] (url optional when the challenge resource directory is set), " +
                      "legacy { url, dpi? }, or { path } (local PDF or image, non-ASCII paths ok). " +
                      "Optional: teamId, key, callbackUrl (ignored for sync), pages (1-10, 5-12, or 1,3,5-8; ?pages= does the same). " +
                      "Add ?verbose=1 for page text and ms/page. " +
                      "Images (png, jpeg, webp, bmp, tiff) use the same path, url, or upload fields. " +
                      "?bbox=1 adds line boxes; ?overlay=1 returns a PNG; ?view=1 returns an HTML comparison."
                    : "Required: files[{fileId,url}] (competition shape), legacy { url, dpi? }, " +
                      "or { path } (local PDF or image, non-ASCII paths ok). " +
                      "Optional: teamId, key, callbackUrl (ignored for sync), pages (1-10, 5-12, or 1,3,5-8; ?pages= does the same). " +
                      "Add ?verbose=1 for page text and ms/page. " +
                      "Images (png, jpeg, webp, bmp, tiff, 50 MB) are one page. " +
                      "?bbox=1 adds line boxes; ?overlay=1 returns a PNG; ?view=1 returns an HTML comparison.",
            },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    ChallengeFileResult[] results = new ChallengeFileResult[files.Count];
    for (int i = 0; i < files.Count; i++)
        results[i] = new ChallengeFileResult { FileId = files[i].FileId ?? "", Pages = [] };
    OcrResponse? single = null;
    Exception? pipelineError = null;
    try
    {
        if (files.Count > 1 && presentation.WantsGeometry)
            throw new InvalidOperationException("bbox, overlay, and view accept one file.");

        foreach (ChallengeFileRef file in files)
        {
            if (file.Url is not null && OcrInput.DefinitelyImageUrl(file.Url) && files.Count > 1)
                throw new InvalidOperationException("Image input accepts one file per request.");
        }

        OcrResponse? imageOcr = await TrySingleImageAsync().ConfigureAwait(false);
        if (imageOcr is not null)
            single = imageOcr;
        else
        await SequentialPdfOverlap.RunAsync(
            files.Count,
            StartDebugFileAsync,
            continueAfterFailure: false,
            ct).ConfigureAwait(false);
        if (pipelineError is not null)
            throw pipelineError;
    }
    catch (ArgumentException ex)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }
    catch (HttpRequestException ex)
    {
        logger.LogWarning(ex, "Debug /ocr download failed");
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = "Failed to download the file: " + ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }
    catch (FileNotFoundException ex)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Debug /ocr pipeline failed");
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = "OCR failed: " + ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status500InternalServerError);
    }

    if (files.Count == 1 && single is not null &&
        (presentation.Verbose || presentation.WantsGeometry || OcrInput.IsImageDownloadMode(single.DownloadMode)))
    {
        return FinishDebug(body.TeamId, body.Key, files[0].FileId ?? "f1", single, presentation, config.Mode, call);
    }

    ChallengeCallbackBody callbackShaped = new()
    {
        TeamId = body.TeamId,
        Key = string.IsNullOrWhiteSpace(body.Key) ? "debug" : body.Key.Trim(),
        Result = [.. results],
    };

    async Task<OcrResponse?> TrySingleImageAsync()
    {
        if (files.Count != 1)
            return null;
        ChallengeFileRef file = files[0];
        ChallengeResourceFiles.SourceDecision decision =
            ChallengeResourceFiles.Decide(resourceDir, file.FileId, file.Url);
        if (decision.Kind != ChallengeResourceFiles.SourceKind.Remote || string.IsNullOrWhiteSpace(decision.Url))
            return null;
        if (OcrInput.DefinitelyPdfUrl(decision.Url))
            return null;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        byte[]? image = await ImageDownload.TryAsync(downloader.Http, logger, decision.Url, ct).ConfigureAwait(false);
        sw.Stop();
        if (image is null)
            return null;

        string fileId = file.FileId ?? "f1";
        using IDisposable? traceScope = ocrTrace.Enabled
            ? OcrTraceLog.BeginScope(requestId, "ocr", fileId, body.TeamId)
            : null;
        OcrResponse ocr = await pipeline
            .ProcessImageAsync(image, sw.Elapsed.TotalMilliseconds, "http-image", ct, pageSpec, call)
            .ConfigureAwait(false);
        if (ocrTrace.Enabled)
        {
            ocrTrace.Text(
                "ocr", requestId, fileId, decision.Url, ocr.PageCount, OcrTracePages.Copy(ocr.Pages),
                body.TeamId, "http-image",
                requestedPages: ocr.RequestedPages, processedPages: ocr.ProcessedPages,
                documentPages: ocr.DocumentPages, bytesFetched: ocr.BytesFetched,
                rangeReads: ocr.RangeReads);
        }

        return ocr;
    }

    async Task<SequentialPdfOverlap.Started?> StartDebugFileAsync(int index, CancellationToken token)
    {
        ChallengeFileRef file = files[index];
        string fileId = file.FileId ?? "f1";
        ChallengeResourceFiles.SourceDecision decision =
            ChallengeResourceFiles.Decide(resourceDir, file.FileId, file.Url);
        if (decision.Kind == ChallengeResourceFiles.SourceKind.Missing)
        {
            logger.LogWarning(
                "Debug /ocr file has no PDF: fileId={FileId}, path={Path}, downloadMode={Mode}",
                fileId,
                decision.LocalPath,
                challenge.Enabled ? ChallengeResourceFiles.DownloadMode : "url");
            results[index] = new ChallengeFileResult { FileId = fileId, Pages = [] };
            return null;
        }

        RentedBuffer? buffer = null;
        PdfRemoteDocument? remote = null;
        string downloadMode;
        double downloadMs;
        string? sourceUrl;
        if (decision.Kind == ChallengeResourceFiles.SourceKind.Local)
        {
            logger.LogInformation(
                "Debug /ocr local resource: fileId={FileId}, path={Path}, downloadMode={Mode}",
                fileId,
                decision.LocalPath,
                ChallengeResourceFiles.DownloadMode);
            ChallengeResourceFiles.LocalRead local = ChallengeResourceFiles.ReadLocal(decision.LocalPath!);
            buffer = local.Buffer;
            downloadMode = local.Mode;
            downloadMs = local.ElapsedMs;
            sourceUrl = decision.LocalPath;
        }
        else
        {
            string url = decision.Url!;
            if (decision.LocalPath is not null)
            {
                logger.LogInformation(
                    "Debug /ocr file not in resource dir, downloading: fileId={FileId}, path={Path}, downloadMode=url-fallback",
                    fileId,
                    decision.LocalPath);
            }

            ClusterCoordinator? cluster = services.GetService<ClusterCoordinator>();
            cluster?.BeginSourcePrefetch(url);
            bool partialOk = cluster?.ShouldDistribute() != true;
            PdfRemoteDocument acquired = await downloader.AcquireAsync(url, partialOk, token).ConfigureAwait(false);
            downloadMode = acquired.Mode;
            downloadMs = acquired.ElapsedMs;
            sourceUrl = url;
            if (acquired.IsPartial)
            {
                remote = acquired;
            }
            else
            {
                buffer = acquired.DetachBuffer();
                await acquired.DisposeAsync().ConfigureAwait(false);
            }
        }

        IDisposable? traceScope = ocrTrace.Enabled
            ? OcrTraceLog.BeginScope(requestId, "ocr", fileId, body.TeamId)
            : null;
        PdfOcrRun run;
        try
        {
            run = remote is not null
                ? pipeline.Start(remote, token, dpi, sourceUrl, pageSpec, call)
                : pipeline.Start(buffer!, downloadMs, downloadMode, token, dpi, sourceUrl, pageSpec, call);
        }
        catch
        {
            traceScope?.Dispose();
            remote?.Dispose();
            buffer?.Dispose();
            throw;
        }

        return new SequentialPdfOverlap.Started(
            run.OcrCompleted,
            FinishDebugFileAsync(index, fileId, decision, buffer, remote, downloadMode, traceScope, run),
            run.ReleaseNext);
    }

    async Task FinishDebugFileAsync(
        int index,
        string fileId,
        ChallengeResourceFiles.SourceDecision decision,
        RentedBuffer? buffer,
        PdfRemoteDocument? remote,
        string downloadMode,
        IDisposable? traceScope,
        PdfOcrRun run)
    {
        try
        {
            OcrResponse ocr = await run.Response.ConfigureAwait(false);
            if (ocrTrace.Enabled)
            {
                ocrTrace.Text(
                    "ocr", requestId, fileId, decision.Url, ocr.PageCount, OcrTracePages.Copy(ocr.Pages),
                    body.TeamId, downloadMode, path: decision.LocalPath,
                    requestedPages: ocr.RequestedPages, processedPages: ocr.ProcessedPages,
                    documentPages: ocr.DocumentPages, bytesFetched: ocr.BytesFetched,
                    rangeReads: ocr.RangeReads);
            }

            if (files.Count == 1)
                single = ocr;
            ChallengeFileResult mapped = ChallengeResultMapper.BuildFileResult(fileId, ocr);
            results[index] = mapped;
            logger.LogInformation(
                "Debug /ocr file done: fileId={FileId}, path={Path}, pages={Pages}, downloadMode={Mode}",
                fileId,
                decision.LocalPath,
                mapped.Pages.Count,
                downloadMode);
        }
        catch (Exception ex)
        {
            // One writer after OCR has already moved on, so keep the first failure.
            pipelineError ??= ex;
        }
        finally
        {
            traceScope?.Dispose();
            buffer?.Dispose();
            remote?.Dispose();
        }
    }
    return Results.Json(callbackShaped, AppJsonContext.Relaxed.ChallengeCallbackBody);
});

app.MapPost("/ocr/upload", async Task<IResult> (
    HttpRequest httpRequest,
    PdfOcrPipeline pipeline,
    OcrRuntimeConfig config,
    CancellationToken ct) =>
{
    if (!httpRequest.HasFormContentType)
    {
        return Results.Json(
            new ChallengeAckResponse
            {
                Ok = false,
                Error = "POST /ocr/upload expects multipart/form-data with a file field, or a path field.",
            },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    IFormCollection form;
    try
    {
        form = await httpRequest.ReadFormAsync(ct).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Debug /ocr/upload form parse failed");
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = "Invalid multipart body: " + ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    int? dpi = null;
    if (form.TryGetValue("dpi", out Microsoft.Extensions.Primitives.StringValues dpiForm) &&
        int.TryParse(dpiForm.FirstOrDefault(), out int dpiFromForm))
    {
        dpi = dpiFromForm;
    }

    if (dpi is null &&
        httpRequest.Query.TryGetValue("dpi", out Microsoft.Extensions.Primitives.StringValues dpiQuery) &&
        int.TryParse(dpiQuery.FirstOrDefault(), out int dpiFromQuery))
    {
        dpi = dpiFromQuery;
    }

    dpi ??= config.DefaultDpi;
    string? formPages = form.TryGetValue("pages", out Microsoft.Extensions.Primitives.StringValues pagesForm)
        ? pagesForm.FirstOrDefault() ?? ""
        : null;
    PdfPageSpec? pageSpec;
    OcrPresentation presentation;
    try
    {
        pageSpec = PdfPageSpec.Combine(formPages, QueryPages(httpRequest));
        presentation = OcrPresentation.Read(httpRequest, body: null, form);
    }
    catch (ArgumentException ex)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }

    OcrCallOptions? call = presentation.ToCall();
    string requestId = OcrTraceLog.NewRequestId();
    string? uploadName = null;
    string? uploadPath = null;

    try
    {
        OcrInput.Loaded loaded;
        if (form.Files.Count > 0)
        {
            IFormFile file = form.Files[0];
            if (file.Length > LocalPdfFile.MaxBytes)
            {
                return Results.Json(
                    new ChallengeAckResponse { Ok = false, Error = "Upload exceeds 300 MB." },
                    AppJsonContext.Relaxed.ChallengeAckResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            await using Stream upload = file.OpenReadStream();
            loaded = await OcrInput.ReadUploadAsync(upload, file.Length, ct).ConfigureAwait(false);
            uploadName = file.FileName;
            logger.LogInformation(
                "OCR upload: fileName={Name} bytes={Bytes} image={Image}",
                file.FileName,
                loaded.Bytes.Length,
                loaded.IsImage);
        }
        else if (form.TryGetValue("path", out Microsoft.Extensions.Primitives.StringValues pathVal) &&
                 !string.IsNullOrWhiteSpace(pathVal.FirstOrDefault()))
        {
            uploadPath = pathVal.ToString();
            loaded = OcrInput.ReadPath(uploadPath);
        }
        else
        {
            return Results.Json(
                new ChallengeAckResponse { Ok = false, Error = "Provide a file field or a path field (PDF or png, jpeg, webp, bmp, tiff)." },
                AppJsonContext.Relaxed.ChallengeAckResponse,
                statusCode: StatusCodes.Status400BadRequest);
        }

        string fileId = "f1";
        if (form.TryGetValue("fileId", out Microsoft.Extensions.Primitives.StringValues idVal) &&
            !string.IsNullOrWhiteSpace(idVal.FirstOrDefault()))
        {
            fileId = idVal.ToString();
        }

        string downloadMode = loaded.IsImage ? "upload-image" : "upload";
        using IDisposable? traceScope = ocrTrace.Enabled
            ? OcrTraceLog.BeginScope(requestId, "ocr-upload", fileId)
            : null;
        OcrResponse ocr = loaded.IsImage
            ? await pipeline.ProcessImageAsync(loaded.Bytes, downloadMs: 0, downloadMode, ct, pageSpec, call)
                .ConfigureAwait(false)
            : await RunUploadPdfAsync(loaded.Bytes).ConfigureAwait(false);

        if (ocrTrace.Enabled)
        {
            ocrTrace.Text(
                "ocr-upload", requestId, fileId, url: null, ocr.PageCount, OcrTracePages.Copy(ocr.Pages),
                downloadMode: downloadMode, path: uploadPath, fileName: uploadName,
                requestedPages: ocr.RequestedPages, processedPages: ocr.ProcessedPages,
                documentPages: ocr.DocumentPages, bytesFetched: ocr.BytesFetched,
                rangeReads: ocr.RangeReads);
        }

        return FinishDebug(teamId: 0, key: "debug", fileId, ocr, presentation, config.Mode, call);

        async Task<OcrResponse> RunUploadPdfAsync(byte[] pdf)
        {
            using RentedBuffer buffer = LocalPdfFile.RentCopy(pdf);
            return await pipeline
                .ProcessAsync(buffer, downloadMs: 0, downloadMode: "upload", ct, dpi, pages: pageSpec, call: call)
                .ConfigureAwait(false);
        }
    }
    catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidOperationException)
    {
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status400BadRequest);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Debug /ocr/upload failed");
        return Results.Json(
            new ChallengeAckResponse { Ok = false, Error = "OCR failed: " + ex.Message },
            AppJsonContext.Relaxed.ChallengeAckResponse,
            statusCode: StatusCodes.Status500InternalServerError);
    }
});

app.MapGet("/", () => Results.Text(
    "MiniOcr local OCR API  (ChineseV6Tiny)\n" +
    "POST /ocr        sync OCR. {\"url\":\"https://.../file.pdf\"} or {\"path\":\"C:\\\\...\\\\file.pdf\"} / ?dpi=96\n" +
    "                 A png, jpeg, webp, bmp, or tiff (50 MB, max edge 8192, 40e6 pixels) is one page (page 1).\n" +
    "                 dpi does not rescale an image; the response dpi is 0 and width/height are the decoded pixels.\n" +
    "                 The first TIFF frame is used. Alpha is flattened onto white. EXIF orientation is applied.\n" +
    "  pages          optional 1-based inclusive range. Omit it to OCR the whole PDF.\n" +
    "                 \"pages\":\"1-10\" (first 10), \"5-12\", \"1,3,5-8\", or \"pages\":[5,6,7,12]\n" +
    "                 Same value as ?pages= when the JSON field is omitted. Body wins when both are set.\n" +
    "                 One range applies to every file in the request. Page numbers in the result stay the PDF's.\n" +
    "                 Empty, non-numeric, inverted (12-5), or a page below 1 is HTTP 400.\n" +
    "                 If the PDF is shorter, pages past the end are dropped (1-10 on a 7-page PDF is 1-7, pagesClamped=true).\n" +
    "                 A range that starts after the last page is HTTP 400.\n" +
    "                 HTTP URLs use the Range session when this node is not distributing the job: only those pages are\n" +
    "                 rendered, and bytes are fetched on demand (http-range). Fallbacks stay http-full-fallback,\n" +
    "                 http-range-full, and http-range-single-fallback. A distributed job still downloads the whole PDF,\n" +
    "                 then every node (including parallel render workers) OCRs only the requested pages.\n" +
    "  ?verbose=1 (or ?text=1) also returns page text, timings, requestedPages, processedPages, documentPages,\n" +
    "                 source (download mode), bytesFetched, and rangeReads for a Range session.\n" +
    "                 PDF verbose still lists only pages that have contest rules. An image verbose lists that one page.\n" +
    "  ?bbox=1        local Paddle only. Same debug JSON, every pipeline page, plus lines[{text, box, score}].\n" +
    "                 box is four points {x,y} in raster pixels of that page (detector quad order).\n" +
    "                 score is RecognitionScore (softmax). No threshold is applied.\n" +
    "                 Text-layer pages keep source=textLayer and omit lines. wechat and llm return HTTP 400.\n" +
    "                 JSON bbox/overlay/view true (or 1). Form bbox=1 overlay=1 view=1. Query wins as an opt-in.\n" +
    "  ?overlay=1     image/png of one page with line boxes and a line index. overlayPage selects it (default: first).\n" +
    "  ?view=1        text/html comparison: the page image, SVG boxes in the same pixels, text beside it.\n" +
    "                 Hover or click a line to highlight its box. At most 12 pages; pass pages= to narrow.\n" +
    "                 view wins over overlay. Cluster jobs stay text-only; these flags run on this process.\n" +
    "POST /ocr/upload multipart file field, or form field path= (local PDF or image, Unicode paths ok). Optional form/query pages=\n" +
    "GET  /health\n" +
    "POST /challenge  optional batch callback (also POST /)\n" +
    "  {\"teamId\":123,\"key\":\"...\",\"callbackUrl\":\"https://...\",\"files\":[{\"fileId\":\"f1\",\"url\":\"https://...pdf\"}],\"pages\":\"1-10\"}\n" +
    "  pages is optional and uses the same 1-based syntax as POST /ocr (or ?pages=). Omit it for the whole PDF.\n" +
    "  With MINIOCR_CHALLENGE_RESOURCE_DIR set, url may be omitted: fileId f1 reads {dir}/f1.pdf (read-only).\n" +
    "  → HTTP 200 {\"ok\":true} immediately; results POSTed async to callbackUrl\n" +
    "CLI  MiniOcr <file-or-url> [--pages 1-10|5-12|1,3,5-8] [--dpi N] [--bbox] [--overlay] [--view]\n" +
    "                 [--overlay-page N] [--out file]\n" +
    "     One shot. No port. PDF or png/jpeg/webp/bmp/tiff, local path or http(s) URL.\n" +
    "     Stdout is page-text JSON. --bbox adds lines. --overlay writes a PNG. --view writes HTML.\n" +
    "     Logs go to stderr. --help lists this and --compare. --urls still starts the server.\n" +
    "     MiniOcr --compare <pdf> [--pages N] [--dpi N]   wechat vs local, first N pages only → wechat-vs-local.txt\n" +
    "     --compare --pages N is the first N pages, not the 1-10 range above.\n" +
    $"Config: path={configPath} existed={configFileExisted} source={configLoad.PathSource} " +
    $"ocr.mode={runtimeConfig.Mode} model={(runtimeConfig.IsLlmMode || runtimeConfig.IsWeChatMode ? "" : ClusterRuntimeConfig.LocalModelName)} wechat={wechatStatus} llm.usable={llmConfig.IsUsable} apiKey={apiKeyStatus}\n" +
    "Env CONFIG: MINIOCR_CONFIG_PATH\n" +
    "Env local PDF dir (optional): MINIOCR_CHALLENGE_RESOURCE_DIR (empty = require fileId+url; set = read-only {dir}/{fileId}.pdf)\n" +
    "Env OCR: MINIOCR_OCR_MODE MINIOCR_OCR_BACKEND MINIOCR_OCR_VULKAN_DEVICE MINIOCR_ENGINES MINIOCR_DPI MINIOCR_LINE_WORKERS MINIOCR_DET_THREADS MINIOCR_REC_INTRA_OP_THREADS MINIOCR_USE_CLS MINIOCR_RASTER_WORKERS MINIOCR_RENDER_MODE MINIOCR_RENDER_PROCESSES\n" +
    "Env WECHAT: MINIOCR_WECHAT_OCR_PATH MINIOCR_WECHAT_DIR MINIOCR_WECHAT_INSTANCES MINIOCR_WECHAT_FALLBACK\n" +
    "Env LLM: MINIOCR_LLM_API_KEY MINIOCR_LLM_API_KEYS MINIOCR_LLM_BASE_URL MINIOCR_LLM_MODEL MINIOCR_LLM_MAX_CONCURRENCY MINIOCR_LLM_MAX_CONCURRENCY_PER_KEY MINIOCR_LLM_PAGES_PER_REQUEST MINIOCR_LLM_NER_MAX_ATTEMPTS MINIOCR_LLM_OCR_CONCURRENCY MINIOCR_LLM_THINKING\n" +
    "Env cluster: MINIOCR_CLUSTER_ENABLED MINIOCR_CLUSTER_ROLE MINIOCR_CLUSTER_TOKEN MINIOCR_CLUSTER_NODE_ID MINIOCR_CLUSTER_ADVERTISE_URL MINIOCR_CLUSTER_COORDINATOR_URL MINIOCR_CLUSTER_WORKERS MINIOCR_CLUSTER_CAPACITY MINIOCR_CLUSTER_VERBOSE_DISPATCH MINIOCR_CLUSTER_DISTRIBUTED_NER\n" +
    $"OCR trace: {(ocrTrace.Enabled ? "on" : "off")} path={ocrTrace.Path} maxCharsPerPage={ocrTrace.MaxCharsPerPage} queue={ocrTrace.QueueCapacity}\n" +
    "  MINIOCR_OCR_TRACE=0 turns it off (default on). MINIOCR_OCR_TRACE_PATH sets the JSONL file. MINIOCR_OCR_TRACE_MAX_CHARS caps each page (0 keeps page metadata and omits the text). File URLs and OCR text are queued; a full queue drops events and does not fail or block OCR.\n" +
    "  Each claim, heartbeat, batch completion, and empty poll is Debug unless MINIOCR_CLUSTER_VERBOSE_DISPATCH=1 (or cluster.verboseDispatch). Progress summaries stay Information. Logging__LogLevel__MiniOcr.Services.ClusterCoordinator=Debug (and ClusterWorkerHost) shows the same detail. Per-request framework logs default to Warning; raise Logging__LogLevel__Microsoft.AspNetCore and Logging__LogLevel__System.Net.Http.HttpClient to see them.\n",
    "text/plain; charset=utf-8"));

string urls = string.Join(", ", app.Urls.DefaultIfEmpty("(default http://localhost:5000)"));
logger.LogInformation(
    "OCR trace {State}: path={Path}, maxCharsPerPage={MaxChars}, queue={Queue}",
    ocrTrace.Enabled ? "on" : "off",
    ocrTrace.Path,
    ocrTrace.MaxCharsPerPage,
    ocrTrace.QueueCapacity);
logger.LogInformation(
    "MiniOcr ready — mode={Mode}, ProcessorCount={Cores}, engines={Engines}, lineWorkers={LineWorkers}, det={Det}, raster={Raster}, dpi={Dpi}, useCls={UseCls}, llmUsable={Llm}, ocrConcurrency={OcrConc}, listening={Urls}",
    runtimeConfig.Mode,
    runtimeConfig.ProcessorCount,
    engine?.EngineCount ?? 0,
    engine?.LineWorkerCount ?? 0,
    engine?.DetIntraOpThreads ?? 0,
    runtimeConfig.RasterWorkerCount,
    runtimeConfig.DefaultDpi,
    runtimeConfig.UseDirectionClassification,
    llmConfig.IsUsable,
    llmConfig.OcrConcurrency,
    urls);

static void QuietFrameworkRequestLogs(WebApplicationBuilder webBuilder, string category, LogLevel level)
{
    string? configured = webBuilder.Configuration["Logging:LogLevel:" + category];
    if (!string.IsNullOrWhiteSpace(configured))
        return;
    webBuilder.Logging.AddFilter(category, level);
}

static string FirstLine(string message)
{
    int cut = message.IndexOfAny(['\r', '\n']);
    string line = cut < 0 ? message : message[..cut];
    return line.Length <= 240 ? line : line[..240];
}

static string? QueryPages(HttpRequest request)
{
    if (!request.Query.TryGetValue("pages", out Microsoft.Extensions.Primitives.StringValues value))
        return null;
    return value.FirstOrDefault() ?? "";
}

static string InvalidJsonMessage(Exception ex)
{
    for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
    {
        if (cur.Message.StartsWith("pages", StringComparison.Ordinal))
            return cur.Message;
    }

    return "Invalid JSON body.";
}

static IResult FinishDebug(
    int teamId,
    string? key,
    string fileId,
    OcrResponse ocr,
    OcrPresentation presentation,
    string mode,
    OcrCallOptions? call)
{
    if (presentation.View)
    {
        if (call is null || call.Rasters.Count == 0)
        {
            return Results.Json(
                new ChallengeAckResponse { Ok = false, Error = "No page image is available for view." },
                AppJsonContext.Relaxed.ChallengeAckResponse,
                statusCode: StatusCodes.Status400BadRequest);
        }

        string html = OcrCompareView.Html(call.Rasters);
        return Results.Text(html, "text/html; charset=utf-8");
    }

    if (presentation.Overlay)
    {
        if (call is null || call.Rasters.Count == 0)
        {
            return Results.Json(
                new ChallengeAckResponse { Ok = false, Error = "No page image is available for overlay." },
                AppJsonContext.Relaxed.ChallengeAckResponse,
                statusCode: StatusCodes.Status400BadRequest);
        }

        OcrRasterPage page = OcrCompareView.SelectOverlay(call.Rasters, presentation.OverlayPage);
        byte[] png = OcrOverlayImage.Draw(page);
        return Results.Bytes(png, "image/png");
    }

    if (presentation.Bbox || presentation.Verbose)
    {
        return Results.Json(
            OcrTextDebug.From(
                ocr,
                mode,
                includeLines: presentation.Bbox,
                includeAllPages: OcrInput.IsImageDownloadMode(ocr.DownloadMode)),
            AppJsonContext.Relaxed.OcrTextDebugResponse);
    }

    ChallengeCallbackBody callbackShaped = new()
    {
        TeamId = teamId,
        Key = string.IsNullOrWhiteSpace(key) ? "debug" : key.Trim(),
        Result = [ChallengeResultMapper.BuildFileResult(fileId, ocr)],
    };
    return Results.Json(callbackShaped, AppJsonContext.Relaxed.ChallengeCallbackBody);
}

ClusterHealthInfo? BuildClusterHealth(IServiceProvider sp)
{
    ClusterRuntimeConfig? cfg = sp.GetService<ClusterRuntimeConfig>();
    if (cfg is not { Enabled: true })
        return null;
    if (cfg.IsCoordinator && sp.GetService<ClusterCoordinator>() is { } coordinator)
        return coordinator.BuildHealth();
    if (sp.GetService<ClusterWorkerHost>() is { } worker)
        return worker.BuildHealth();
    return null;
}

await app.RunAsync();
