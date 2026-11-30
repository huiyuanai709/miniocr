using System.Globalization;
using System.Text;
using System.Text.Json;
using MiniOcr.Models;

namespace MiniOcr.Services;

/// <summary>
/// One-shot OCR. Does not build the web host, bind a port, or start cluster / Nacos.
/// </summary>
internal static class OcrCli
{
    public static bool IsHelp(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg is "--help" or "-h" or "-?" or "/?")
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when the process should OCR a file and exit.
    /// <c>--urls</c> stays on the server path. <c>--compare</c> stays on the benchmark.
    /// </summary>
    public static bool IsOneShot(string[] args)
    {
        if (OcrCompareRunner.IsRequested(args) || HasOption(args, "--urls"))
            return false;

        bool end = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!end && arg == "--")
            {
                end = true;
                continue;
            }

            if (!end && arg.StartsWith('-'))
            {
                if (IsCliOption(arg))
                    return true;
                if (ConsumesNext(arg))
                    i++;
                continue;
            }

            if (arg.Length > 0)
                return true;
        }

        return false;
    }

    public static void PrintHelp()
    {
        Console.Out.WriteLine(
            """
            MiniOcr one-shot OCR (no HTTP server)

              MiniOcr <file-or-url> [--pages 1-10|5-12|1,3,5-8] [--dpi N]
                      [--bbox] [--overlay] [--view] [--overlay-page N] [--out file]
              MiniOcr --path <file> | --url <http(s)-url>   (same flags)
              MiniOcr --help

            Input is a local PDF or image (png, jpeg, webp, bmp, tiff) or an http(s) URL.
            An image is one page. PDF limit 300 MB. Image limit 50 MB, 8192 px, 40 million pixels.
            Unicode paths work on Windows and Linux.

            --pages   same syntax as POST /ocr (1-based, inclusive). Omit for the whole file.
            --dpi     PDF raster DPI (36-300). Images are not rescaled.
            Default stdout is JSON with each page's text (no line boxes).
            --bbox    same JSON plus lines[{text, box, score}]. Local Paddle only.
            --overlay write a PNG of one page with line boxes. --overlay-page selects it
                      (default: first page actually processed). --out sets the file;
                      omitted writes the PNG to stdout.
            --view    write the static HTML comparison. Wins over --overlay.
                      At most 12 pages; narrow with --pages.
            --out     write JSON, PNG, or HTML to this path instead of stdout.

            Logs and errors go to stderr. Stdout stays pipeable.
            Text-layer PDF pages keep source=textLayer and omit lines.
            MINIOCR_OCR_TEXT_LAYER=off forces OCR boxes on those pages.
            wechat and llm reject --bbox, --overlay, --view, and image input.
            This command does not join the cluster.

            Server (unchanged):
              MiniOcr --urls http://0.0.0.0:5080

            WeChat vs local benchmark (first N pages, not the range syntax):
              MiniOcr --compare <pdf> [--pages N] [--dpi N] [--out file.txt]
            """);
    }

    public static async Task<int> RunAsync(string[] args, AppConfigFile appConfig, ILoggerFactory logs)
    {
        Parsed parsed;
        try
        {
            parsed = Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("Run MiniOcr --help for usage.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(parsed.Input))
        {
            Console.Error.WriteLine("Missing file or URL.");
            Console.Error.WriteLine("Run MiniOcr --help for usage.");
            return 2;
        }

        ILogger logger = logs.CreateLogger("MiniOcr.Cli");
        OcrRuntimeConfig config = OcrRuntimeConfig.FromAppConfig(appConfig).WithRenderMode("inprocess");
        LlmRuntimeConfig llmConfig = AppConfigStore.ResolveLlm(appConfig);
        bool geometry = parsed.Bbox || parsed.Overlay || parsed.View;
        OcrPresentation presentation = new(false, parsed.Bbox, parsed.Overlay, parsed.View, parsed.OverlayPage);

        OcrEngine? engine = null;
        WeChatOcrEngine? wechat = null;
        LlmVisionOcr? vision = null;
        using HttpClient http = NewHttp();
        PdfOcrPipeline? pipeline = null;
        try
        {
            OcrRuntimeConfig? resolved = await ResolveModeAsync(config, llmConfig, geometry, logger, logs, http, wechatSlot: e => wechat = e, visionSlot: v => vision = v)
                .ConfigureAwait(false);
            if (resolved is null)
                return 1;
            config = resolved;

            if (geometry && (config.IsLlmMode || config.IsWeChatMode))
            {
                Console.Error.WriteLine(OcrPresentation.LocalOnlyMessage(config.Mode));
                return 1;
            }

            if (!config.IsLlmMode && !config.IsWeChatMode)
            {
                logger.LogInformation("Loading {Model} OCR models...", ClusterRuntimeConfig.LocalModelName);
                engine = await OcrEngine.CreateAsync(logs.CreateLogger<OcrEngine>(), config).ConfigureAwait(false);
                if (engine.EngineCount != config.EngineCount)
                    config = config.With(engineCount: engine.EngineCount);
                logger.LogInformation(
                    "OCR backend requested={Requested} effective={Effective}",
                    config.Backend,
                    engine.EffectiveBackend);
            }

            pipeline = new PdfOcrPipeline(
                config,
                logs.CreateLogger<PdfOcrPipeline>(),
                engine: engine,
                llm: null,
                vision: vision,
                wechat: wechat,
                cluster: null,
                parallelRenderer: null);

            using CancellationTokenSource cts = new(TimeSpan.FromMinutes(30));
            OcrCallOptions? call = presentation.ToCall();
            OcrResponse ocr = await RecognizeAsync(parsed, pipeline, http, logs, config, call, cts.Token)
                .ConfigureAwait(false);
            await WriteAsync(ocr, presentation, config.Mode, call, parsed.OutPath).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidOperationException or HttpRequestException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "CLI OCR failed");
            Console.Error.WriteLine("OCR failed: " + ex.Message);
            return 1;
        }
        finally
        {
            if (pipeline is not null)
                await pipeline.DisposeAsync().ConfigureAwait(false);
            if (engine is not null)
                await engine.DisposeAsync().ConfigureAwait(false);
            if (wechat is not null)
                await wechat.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<OcrResponse> RecognizeAsync(
        Parsed parsed,
        PdfOcrPipeline pipeline,
        HttpClient http,
        ILoggerFactory logs,
        OcrRuntimeConfig config,
        OcrCallOptions? call,
        CancellationToken ct)
    {
        PdfPageSpec? pages = parsed.Pages;
        int? dpi = parsed.Dpi;
        string input = parsed.Input ?? throw new ArgumentException("Missing file or URL.");
        ILogger logger = logs.CreateLogger("MiniOcr.Cli");
        if (IsHttp(input))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            byte[]? image = await ImageDownload.TryAsync(http, logger, input, ct).ConfigureAwait(false);
            sw.Stop();
            if (image is not null)
            {
                if (config.IsLlmMode || config.IsWeChatMode)
                    throw new InvalidOperationException(OcrPresentation.ImageLocalOnlyMessage(config.Mode));
                return await pipeline.ProcessImageAsync(
                    image, sw.Elapsed.TotalMilliseconds, "http-image", ct, pages, call).ConfigureAwait(false);
            }

            ParallelPdfDownloader downloader = new(http, logs.CreateLogger<ParallelPdfDownloader>());
            PdfRemoteDocument remote = await downloader.AcquireAsync(input, partialOk: true, ct).ConfigureAwait(false);
            try
            {
                if (remote.IsPartial)
                {
                    PdfOcrRun run = pipeline.Start(remote, ct, dpi, input, pages, call);
                    return await run.Response.ConfigureAwait(false);
                }

                using RentedBuffer buffer = remote.DetachBuffer();
                return await pipeline.ProcessAsync(
                    buffer, remote.ElapsedMs, remote.Mode, ct, dpi, input, pages, call).ConfigureAwait(false);
            }
            finally
            {
                await remote.DisposeAsync().ConfigureAwait(false);
            }
        }

        OcrInput.Loaded loaded = OcrInput.ReadPath(input);
        if (loaded.IsImage)
        {
            if (config.IsLlmMode || config.IsWeChatMode)
                throw new InvalidOperationException(OcrPresentation.ImageLocalOnlyMessage(config.Mode));
            return await pipeline.ProcessImageAsync(loaded.Bytes, 0, "local-image", ct, pages, call)
                .ConfigureAwait(false);
        }

        using RentedBuffer pdf = LocalPdfFile.RentCopy(loaded.Bytes);
        return await pipeline.ProcessAsync(pdf, 0, "local-file", ct, dpi, pages: pages, call: call)
            .ConfigureAwait(false);
    }

    private static async Task WriteAsync(
        OcrResponse ocr,
        OcrPresentation presentation,
        string mode,
        OcrCallOptions? call,
        string? outPath)
    {
        if (presentation.View)
        {
            if (call is null || call.Rasters.Count == 0)
                throw new InvalidOperationException("No page image is available for view.");
            string html = OcrCompareView.Html(call.Rasters);
            await WriteTextAsync(html, outPath, "HTML").ConfigureAwait(false);
            return;
        }

        if (presentation.Overlay)
        {
            if (call is null || call.Rasters.Count == 0)
                throw new InvalidOperationException("No page image is available for overlay.");
            OcrRasterPage page = OcrCompareView.SelectOverlay(call.Rasters, presentation.OverlayPage);
            byte[] png = OcrOverlayImage.Draw(page);
            await WriteBytesAsync(png, outPath, "PNG").ConfigureAwait(false);
            return;
        }

        OcrTextDebugResponse json = OcrTextDebug.From(
            ocr,
            mode,
            includeLines: presentation.Bbox,
            includeAllPages: true);
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(json, AppJsonContext.Relaxed.OcrTextDebugResponse);
        if (outPath is null)
        {
            Console.Out.Write(Encoding.UTF8.GetString(utf8));
            Console.Out.Write('\n');
            return;
        }

        await File.WriteAllBytesAsync(outPath, utf8).ConfigureAwait(false);
        Console.Error.WriteLine("Wrote JSON " + outPath);
    }

    private static async Task WriteTextAsync(string text, string? outPath, string kind)
    {
        if (outPath is null)
        {
            Console.Out.Write(text);
            if (!text.EndsWith('\n'))
                Console.Out.Write('\n');
            return;
        }

        await File.WriteAllTextAsync(outPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            .ConfigureAwait(false);
        Console.Error.WriteLine("Wrote " + kind + " " + outPath);
    }

    private static async Task WriteBytesAsync(byte[] bytes, string? outPath, string kind)
    {
        if (outPath is null)
        {
            using Stream stdout = Console.OpenStandardOutput();
            await stdout.WriteAsync(bytes).ConfigureAwait(false);
            return;
        }

        await File.WriteAllBytesAsync(outPath, bytes).ConfigureAwait(false);
        Console.Error.WriteLine("Wrote " + kind + " " + outPath);
    }

    /// <summary>
    /// Same mode fallback as the server. Returns null when the process should exit.
    /// Cluster is never started.
    /// </summary>
    private static async Task<OcrRuntimeConfig?> ResolveModeAsync(
        OcrRuntimeConfig config,
        LlmRuntimeConfig llmConfig,
        bool geometry,
        ILogger logger,
        ILoggerFactory logs,
        HttpClient http,
        Action<WeChatOcrEngine> wechatSlot,
        Action<LlmVisionOcr> visionSlot)
    {
        logger.LogInformation("One-shot OCR. Cluster distribution is not used.");
        if (config.IsLlmMode && !llmConfig.IsUsable)
        {
            logger.LogWarning(
                "ocr.mode=llm but LLM is not usable (need llm.enabled + apiKey/apiKeys + baseUrl + model); falling back to local Paddle OCR");
            config = config.WithMode("local");
        }

        if (config.IsWeChatMode)
        {
            WeChatOcrLocation location = WeChatOcrLocator.Locate(
                WeChatLocateInput.FromConfig(config),
                FileSystemWeChatProbe.Instance);
            logger.LogInformation("{Report}", location.Report);
            WeChatStartupDecision decision = WeChatStartup.Decide(
                WeChatStartup.IsWindowsX64(),
                location,
                config.WeChatFallbackToLocal);
            if (!decision.Ready)
            {
                string banner = decision.Message +
                    (decision.FailProcess
                        ? "\nRefusing to start. Set ocr.wechatFallbackToLocal=true or MINIOCR_WECHAT_FALLBACK=1 to use local Paddle instead."
                        : "\nFalling back to local Paddle OCR.");
                Console.Error.WriteLine(banner);
                if (decision.FailProcess)
                    return null;
                config = config.WithMode("local");
            }
            else
            {
                try
                {
                    WeChatOcrEngine engine = await WeChatOcrEngine.ConnectAsync(
                        location, config, logs.CreateLogger<WeChatOcrEngine>(), CancellationToken.None)
                        .ConfigureAwait(false);
                    wechatSlot(engine);
                }
                catch (Exception ex)
                {
                    string banner =
                        "ocr.mode=wechat failed to connect: " + ex.Message +
                        (config.WeChatFallbackToLocal
                            ? "\nFalling back to local Paddle OCR."
                            : "\nRefusing to start. Set ocr.wechatFallbackToLocal=true or MINIOCR_WECHAT_FALLBACK=1 to use local Paddle instead.");
                    Console.Error.WriteLine(banner);
                    if (!config.WeChatFallbackToLocal)
                        return null;
                    config = config.WithMode("local");
                }
            }
        }

        if (config.IsLlmMode)
        {
            if (geometry)
            {
                Console.Error.WriteLine(OcrPresentation.LocalOnlyMessage(config.Mode));
                return null;
            }

            http.Timeout = TimeSpan.FromSeconds(llmConfig.TimeoutSeconds);
            visionSlot(new LlmVisionOcr(http, llmConfig, logs.CreateLogger<LlmVisionOcr>()));
            logger.LogInformation("ocr.mode=llm. Vision OCR, no local Paddle model.");
        }

        return config;
    }

    private static HttpClient NewHttp()
    {
        HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MiniOcr/1.0 (+https://github.com/huiyuanai709/miniocr)");
        http.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        return http;
    }

    private static bool IsHttp(string input) =>
        input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        input.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static Parsed Parse(string[] args)
    {
        Parsed parsed = new();
        bool end = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!end && arg == "--")
            {
                end = true;
                continue;
            }

            if (!end && arg.StartsWith('-'))
            {
                string name = arg;
                string? inline = null;
                int eq = arg.IndexOf('=');
                if (eq > 0)
                {
                    name = arg[..eq];
                    inline = arg[(eq + 1)..];
                }

                switch (name)
                {
                    case "--pages":
                        parsed.Pages = PdfPageSpec.Parse(Value(args, ref i, inline, "--pages"));
                        break;
                    case "--dpi":
                        if (!int.TryParse(Value(args, ref i, inline, "--dpi"), NumberStyles.None, CultureInfo.InvariantCulture, out int dpi))
                            throw new ArgumentException("--dpi must be an integer.");
                        parsed.Dpi = dpi;
                        break;
                    case "--bbox":
                        parsed.Bbox = inline is null || OcrFlagJsonConverter.IsTruthy(inline);
                        break;
                    case "--overlay":
                        parsed.Overlay = inline is null || OcrFlagJsonConverter.IsTruthy(inline);
                        break;
                    case "--view":
                        parsed.View = inline is null || OcrFlagJsonConverter.IsTruthy(inline);
                        break;
                    case "--overlay-page":
                        if (!int.TryParse(Value(args, ref i, inline, "--overlay-page"), NumberStyles.None, CultureInfo.InvariantCulture, out int page) || page < 1)
                            throw new ArgumentException("--overlay-page starts at 1.");
                        parsed.OverlayPage = page;
                        break;
                    case "--out":
                        parsed.OutPath = Value(args, ref i, inline, "--out");
                        break;
                    case "--path":
                        parsed.Input = AssignInput(parsed.Input, Value(args, ref i, inline, "--path"));
                        break;
                    case "--url":
                        parsed.Input = AssignInput(parsed.Input, Value(args, ref i, inline, "--url"));
                        break;
                    default:
                        throw new ArgumentException("Unknown option " + name + ".");
                }

                continue;
            }

            parsed.Input = AssignInput(parsed.Input, arg);
        }

        return parsed;
    }

    private static string AssignInput(string? current, string value)
    {
        if (!string.IsNullOrWhiteSpace(current))
            throw new ArgumentException("One file or URL per command.");
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("File or URL is empty.");
        return value;
    }

    private static string Value(string[] args, ref int i, string? inline, string name)
    {
        if (inline is not null)
            return inline;
        if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
            throw new ArgumentException(name + " needs a value.");
        return args[++i];
    }

    private static bool HasOption(string[] args, string name)
    {
        foreach (string arg in args)
        {
            if (arg.Equals(name, StringComparison.Ordinal) ||
                arg.StartsWith(name + "=", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool IsCliOption(string arg)
    {
        string name = arg;
        int eq = arg.IndexOf('=');
        if (eq > 0)
            name = arg[..eq];
        return name is "--pages" or "--dpi" or "--bbox" or "--overlay" or "--view"
            or "--overlay-page" or "--out" or "--path" or "--url";
    }

    /// <summary>Unknown flags may take a following value (<c>--environment Production</c>).</summary>
    private static bool ConsumesNext(string arg)
    {
        if (arg.Contains('='))
            return false;
        return arg is not "--bbox" and not "--overlay" and not "--view"
            and not "--help" and not "-h" and not "-?" and not "/?";
    }

    private sealed class Parsed
    {
        public string? Input { get; set; }
        public PdfPageSpec? Pages { get; set; }
        public int? Dpi { get; set; }
        public bool Bbox { get; set; }
        public bool Overlay { get; set; }
        public bool View { get; set; }
        public int? OverlayPage { get; set; }
        public string? OutPath { get; set; }
    }
}
