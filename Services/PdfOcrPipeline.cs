using System.Diagnostics;
using System.Threading.Channels;
using MiniOcr.Models;
using PDFtoImage;
using PDFtoImage.Parallel;
using Sdcb.SimdPaddleOCR;
using SkiaSharp;

namespace MiniOcr.Services;

/// <summary>
/// One PDF. <see cref="ReleaseNext"/> finishes when the next file may take a free GPU
/// (cluster: the claim queue is empty and a slot is spare; otherwise when OCR finishes).
/// <see cref="OcrCompleted"/> finishes when GPU OCR for this file is done.
/// <see cref="Response"/> still waits for NER.
/// </summary>
public readonly record struct PdfOcrRun(Task OcrCompleted, Task<OcrResponse> Response, Task ReleaseNext);

public sealed class PdfOcrPipeline : IAsyncDisposable
{
    private readonly OcrEngine? _engine;
    private readonly WeChatOcrEngine? _wechat;
    private readonly ILogger<PdfOcrPipeline> _logger;
    private readonly LlmEntityExtractor? _llm;
    private readonly LlmVisionOcr? _vision;
    private readonly OcrRuntimeConfig _config;
    private readonly ClusterCoordinator? _cluster;
    private readonly int _pageWindow;
    private readonly int _defaultDpi;
    private readonly int _rasterWorkers;
    private readonly object _parallelGate = new();
    private readonly SemaphoreSlim _mapGate = new(1, 1);
    private readonly List<MappedPdf> _mapped = [];
    private ParallelPdfProcessor? _parallel;
    private int _parallelDisposed;
    private int _firstParallelLease;

    public PdfOcrPipeline(
        OcrRuntimeConfig config,
        ILogger<PdfOcrPipeline> logger,
        OcrEngine? engine = null,
        LlmEntityExtractor? llm = null,
        LlmVisionOcr? vision = null,
        WeChatOcrEngine? wechat = null,
        ClusterCoordinator? cluster = null,
        ParallelPdfProcessor? parallelRenderer = null)
    {
        _config = config;
        _logger = logger;
        _engine = engine;
        _wechat = wechat;
        _llm = llm;
        _vision = vision;
        _cluster = cluster;
        _defaultDpi = config.DefaultDpi;
        _rasterWorkers = config.RasterWorkerCount;
        if (config.IsParallelRender)
            _parallel = parallelRenderer;

        if (config.IsLlmMode)
        {
            if (vision is null || !vision.IsUsable)
                throw new InvalidOperationException(
                    "ocr.mode=llm requires a usable LLM (enabled + apiKey or apiKeys + baseUrl + model).");
            _pageWindow = Math.Max(4, Math.Min(vision.OcrConcurrency, 64));
        }
        else if (config.IsWeChatMode)
        {
            if (wechat is null || !wechat.IsReady)
                throw new InvalidOperationException("ocr.mode=wechat requires a connected WeChat OCR engine.");
            _pageWindow = Math.Max(4, wechat.InstanceCount * 2);
        }
        else
        {
            if (engine is null)
                throw new InvalidOperationException("ocr.mode=local requires OcrEngine.");
            _pageWindow = Math.Max(4, engine.EngineCount * 2);
        }

        SweepExpiredRenderTemps();
    }

    /// <summary>
    /// Local parallel OCR reads Gray8 from the worker pool. Vision, WeChat, and the
    /// in-process fallback still receive bitmaps.
    /// </summary>
    private bool UseNativeGrayPixels =>
        _engine is not null && _config.IsParallelRender && !_config.IsLlmMode && !_config.IsWeChatMode;

    internal Task<OcrResponse> ProcessAsync(
        RentedBuffer pdf,
        double downloadMs,
        string downloadMode,
        CancellationToken ct,
        int? dpiOverride = null,
        string? sourceUrl = null,
        PdfPageSpec? pages = null,
        OcrCallOptions? call = null)
    {
        Stopwatch totalSw = Stopwatch.StartNew();
        byte[] array = pdf.DangerousGetArray();
        int length = pdf.Length;
        return ProcessCoreAsync(array, length, downloadMs, downloadMode, totalSw, dpiOverride, sourceUrl, pages, ct, onOcrReady: null, onGpuReady: null, call: call);
    }

    /// <summary>
    /// One raster file (png, jpeg, webp, bmp, or the first TIFF frame). Page number is 1.
    /// The image is not rescaled; <c>dpi</c> in the response is 0 and width/height are the
    /// decoded pixels, after EXIF orientation and flattening alpha onto white.
    /// </summary>
    internal async Task<OcrResponse> ProcessImageAsync(
        byte[] encoded,
        double downloadMs,
        string downloadMode,
        CancellationToken ct,
        PdfPageSpec? pages = null,
        OcrCallOptions? call = null)
    {
        if (_config.IsLlmMode || _config.IsWeChatMode)
            throw new InvalidOperationException(OcrPresentation.ImageLocalOnlyMessage(_config.Mode));
        if (_engine is null)
            throw new InvalidOperationException("Image OCR requires the local Paddle engine.");

        PdfPageWindow? window = null;
        if (pages is not null)
        {
            try
            {
                window = pages.Resolve(1);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException(
                    ex.Message.Replace("this PDF", "this image", StringComparison.Ordinal),
                    ex);
            }
        }

        if (call is { CaptureRaster: true })
        {
            if (call.RasterPage is int overlayPage && overlayPage != 1)
                throw new InvalidOperationException($"overlayPage {overlayPage} is outside this image (1 page).");
            if (call.FirstPageOnly)
                call.RasterPage = 1;
        }

        Stopwatch totalSw = Stopwatch.StartNew();
        Stopwatch decodeSw = Stopwatch.StartNew();
        SKBitmap bitmap = OcrInput.Decode(encoded);
        decodeSw.Stop();
        using PageImage image = PageImage.FromBitmap(bitmap);
        s_gpuJob.Value = new GpuJob();
        try
        {
            string text;
            List<OcrLine>? lines = null;
            Stopwatch ocrSw = Stopwatch.StartNew();
            if (call is { CaptureLines: true })
            {
                LocalOcrText hit = await RecognizeLocalDetailedAsync(image, ct).ConfigureAwait(false);
                text = hit.Text;
                lines = hit.Lines;
            }
            else
            {
                text = await RecognizeLocalAsync(image, ct).ConfigureAwait(false);
                text = text.Replace("\r", "").Trim();
            }

            ocrSw.Stop();
            double decodeMs = decodeSw.Elapsed.TotalMilliseconds;
            OcrPageResult page = new()
            {
                Page = 1,
                Width = bitmap.Width,
                Height = bitmap.Height,
                Text = text,
                Source = PdfTextLayer.SourceOcr,
                RasterizeMs = Math.Round(decodeMs, 1),
                OcrMs = Math.Round(ocrSw.Elapsed.TotalMilliseconds, 1),
                Lines = lines,
            };
            if (call is { CaptureRaster: true })
            {
                call.AddRaster(OcrRaster.FromBitmap(bitmap, 1, text, lines, PdfTextLayer.SourceOcr));
            }

            using CancellationTokenSource llmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            LlmEntityExtractor.LlmExtractionSession? ner = _llm is { IsUsable: true }
                ? _llm.Begin(1, llmCts.Token)
                : null;
            ner?.Add(page);
            OcrPageResult[] holder = [page];
            (LlmExtractionResult nerResult, NerStages nerStages) = await ExtractEntitiesAsync(holder, ner).ConfigureAwait(false);
            OcrEntities entities = AttachModelPages(holder, nerResult);
            totalSw.Stop();
            OcrResponse response = new()
            {
                Ok = true,
                PageCount = 1,
                PdfBytes = 0,
                DownloadMode = downloadMode,
                Dpi = 0,
                Timings = MakeTimings(downloadMs, decodeMs, ocrSw.Elapsed.TotalMilliseconds, totalSw.Elapsed.TotalMilliseconds, 0, nerStages),
                Pages = [page],
                Entities = entities,
                TextLayerMode = "off",
                TextLayerPageCount = 0,
                OcrPageCount = 1,
            };
            ApplyPageWindow(response, window, remote: null, pdfByteCount: encoded.Length);
            LogTextHash(holder);
            LogOcrStages(response.Timings);
            _logger.LogInformation(
                "Image OCR done: {W}x{H} chars={Chars} lines={Lines} ocrMs={Ms:F1} mode={Mode}",
                bitmap.Width,
                bitmap.Height,
                text.Length,
                lines?.Count ?? 0,
                ocrSw.Elapsed.TotalMilliseconds,
                downloadMode);
            return response;
        }
        finally
        {
            s_gpuJob.Value = null;
        }
    }

    /// <summary>
    /// Same pipeline as <see cref="ProcessAsync"/>, but <see cref="PdfOcrRun.OcrCompleted"/>
    /// completes when this PDF's OCR finishes. NER keeps running until
    /// <see cref="PdfOcrRun.Response"/>. The caller must keep <paramref name="pdf"/> alive
    /// until <see cref="PdfOcrRun.Response"/> completes.
    /// </summary>
    internal PdfOcrRun Start(
        RentedBuffer pdf,
        double downloadMs,
        string downloadMode,
        CancellationToken ct,
        int? dpiOverride = null,
        string? sourceUrl = null,
        PdfPageSpec? pages = null,
        OcrCallOptions? call = null)
    {
        TaskCompletionSource ocrGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource nextGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Stopwatch totalSw = Stopwatch.StartNew();
        byte[] array = pdf.DangerousGetArray();
        int length = pdf.Length;
        return new PdfOcrRun(ocrGate.Task, Run(), nextGate.Task);

        void ReleaseNext(string reason)
        {
            if (!nextGate.TrySetResult())
                return;
            _logger.LogInformation("Next PDF may start ({Reason})", reason);
        }

        async Task<OcrResponse> Run()
        {
            try
            {
                return await ProcessCoreAsync(
                    array, length, downloadMs, downloadMode, totalSw, dpiOverride, sourceUrl, pages, ct,
                    () =>
                    {
                        ocrGate.TrySetResult();
                        ReleaseNext("ocr-complete");
                    },
                    () => ReleaseNext("gpu-room"),
                    call: call).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ocrGate.TrySetException(ex);
                nextGate.TrySetException(ex);
                throw;
            }
            finally
            {
                // Paths with no separate NER stage (vision) signal here, after OCR.
                // An earlier signal makes this a no-op.
                ocrGate.TrySetResult();
                nextGate.TrySetResult();
            }
        }
    }

    private async Task<OcrResponse> ProcessCoreAsync(
        byte[] pdfBytes,
        int pdfByteCount,
        double downloadMs,
        string downloadMode,
        Stopwatch totalSw,
        int? dpiOverride,
        string? sourceUrl,
        PdfPageSpec? pages,
        CancellationToken ct,
        Action? onOcrReady,
        Action? onGpuReady,
        PdfRemoteDocument? remote = null,
        OcrCallOptions? call = null)
    {
        try
        {
        if (remote is { IsPartial: true } && _cluster?.ShouldDistribute() == true)
        {
            throw new InvalidOperationException(
                "Cluster distribution needs the full PDF downloaded; an HTTP Range session cannot be shared as bytes.");
        }

        int pageCount;
        if (remote?.Session is { } opened)
            pageCount = opened.PageCount;
        else
        {
            using MemoryStream countStream = new(pdfBytes, index: 0, count: pdfByteCount, writable: false, publiclyVisible: true);
            pageCount = Conversion.GetPageCount(countStream, leaveOpen: false);
        }

        if (pageCount <= 0)
            throw new InvalidOperationException("PDF has no pages.");
        if (pageCount > 2000)
            throw new InvalidOperationException($"PDF has {pageCount} pages; max supported is 2000.");

        int dpi = Math.Clamp(dpiOverride ?? _defaultDpi, 36, 300);
        PdfPageWindow? window = null;
        int[]? selected = null;
        if (pages is not null)
        {
            PdfPageWindow resolved = pages.Resolve(pageCount);
            window = resolved;
            // A request that still names every page keeps the existing full-document loops.
            if (resolved.ZeroBased.Length != pageCount)
                selected = resolved.ZeroBased;
            _logger.LogInformation(
                "OCR page range: requested={Requested} processed={Processed} documentPages={Document} clamped={Clamped}",
                resolved.Requested,
                resolved.Processed,
                pageCount,
                resolved.Clamped);
        }

        bool geometry = call is { CaptureLines: true };
        if (geometry)
        {
            if (_config.IsLlmMode || _config.IsWeChatMode)
                throw new InvalidOperationException(OcrPresentation.LocalOnlyMessage(_config.Mode));
            PrepareRasterCapture(call!, pageCount, selected, window);
            if (_cluster?.ShouldDistribute() == true)
            {
                _logger.LogInformation(
                    "bbox/overlay/view stays on this process; cluster distribution remains text-only.");
            }
        }

        // No cluster config (or no remote nodes) keeps the single-node path below unchanged.
        // Geometry stays local: cluster workers still return text only.
        if (_cluster?.ShouldDistribute() == true && !geometry)
        {
            _logger.LogInformation(
                "OCR pipeline (cluster): {Pages} pages, {Bytes} bytes PDF, dpi={Dpi}, mode={Mode}",
                pageCount, pdfByteCount, dpi, _config.Mode);
            return await ProcessDistributedAsync(
                pdfBytes, pdfByteCount, pageCount, dpi, downloadMs, downloadMode, sourceUrl, totalSw, ct, onOcrReady, onGpuReady, selected, window)
                .ConfigureAwait(false);
        }

        if (_config.IsLlmMode)
        {
            _logger.LogInformation(
                "OCR pipeline (llm vision): {Pages} pages, {Bytes} bytes PDF, dpi={Dpi}, ocrConcurrency={Conc}, rasterWorkers={Raster}",
                pageCount, pdfByteCount, dpi, _vision!.OcrConcurrency, _rasterWorkers);
            return await ProcessWithVisionAsync(
                pdfBytes, pdfByteCount, pageCount, dpi, downloadMs, downloadMode, totalSw, ct, remote, selected, window)
                .ConfigureAwait(false);
        }

        if (_config.IsWeChatMode)
        {
            _logger.LogInformation(
                "OCR pipeline (wechat {Kind}): {Pages} pages, {Bytes} bytes PDF, dpi={Dpi}, instances={Instances}, rasterWorkers={Raster}",
                _wechat!.KindName, pageCount, pdfByteCount, dpi, _wechat.InstanceCount, _rasterWorkers);
            return await ProcessWithTextEngineAsync(
                pdfBytes, pdfByteCount, pageCount, dpi, downloadMs, downloadMode, totalSw, ct,
                modeLabel: "wechat",
                workers: _wechat.InstanceCount,
                recognize: (image, token) => _wechat.RecognizeBitmapAsync(image.RequireBitmap(), token),
                onOcrReady: onOcrReady,
                remote: remote,
                selected: selected,
                window: window)
                .ConfigureAwait(false);
        }

        _logger.LogInformation(
            "OCR pipeline (local): {Pages} pages, {Bytes} bytes PDF, dpi={Dpi}, engines={Engines}, rasterWorkers={Raster}",
            pageCount, pdfByteCount, dpi, _engine!.EngineCount, _rasterWorkers);

        return await ProcessWithTextEngineAsync(
            pdfBytes, pdfByteCount, pageCount, dpi, downloadMs, downloadMode, totalSw, ct,
            modeLabel: "local",
            workers: _engine.EngineCount,
            recognize: RecognizeLocalAsync,
            onOcrReady: onOcrReady,
            remote: remote,
            selected: selected,
            window: window,
            call: call)
            .ConfigureAwait(false);
        }
        finally
        {
            if (remote is not null)
            {
                _logger.LogInformation(
                    "HTTP range PDF host={Host} mode={Mode} contentLength={Length} bytesFetched={Fetched} reads={Reads}",
                    remote.FinalUri.Host,
                    remote.Mode,
                    remote.Length,
                    remote.BytesFetched,
                    remote.RangeFetchCount);
            }
            else
            {
                await ReleaseMappedPdfAsync(pdfBytes).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Same as <see cref="Start(RentedBuffer, double, string, CancellationToken, int?, string?, PdfPageSpec?)"/>
    /// for a URL opened with <see cref="ParallelPdfDownloader.AcquireAsync"/>.
    /// A partial Range session renders through that <see cref="PDFtoImage.PdfSession"/>
    /// (only the pages that need OCR, and only the caller's page range when one was set).
    /// A full-download buffer uses the existing pipeline, including parallel workers.
    /// The caller keeps <paramref name="remote"/> alive until <see cref="PdfOcrRun.Response"/> completes.
    /// </summary>
    internal PdfOcrRun Start(
        PdfRemoteDocument remote,
        CancellationToken ct,
        int? dpiOverride = null,
        string? sourceUrl = null,
        PdfPageSpec? pages = null,
        OcrCallOptions? call = null)
    {
        if (!remote.IsPartial || remote.Session is null)
        {
            throw new InvalidOperationException(
                "Start(PdfRemoteDocument) is the HTTP Range session path. A full download uses Start(RentedBuffer).");
        }

        TaskCompletionSource ocrGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource nextGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Stopwatch totalSw = Stopwatch.StartNew();
        int length = remote.Length > int.MaxValue ? int.MaxValue : (int)remote.Length;
        return new PdfOcrRun(ocrGate.Task, Run(), nextGate.Task);

        void ReleaseNext(string reason)
        {
            if (!nextGate.TrySetResult())
                return;
            _logger.LogInformation("Next PDF may start ({Reason})", reason);
        }

        async Task<OcrResponse> Run()
        {
            try
            {
                return await ProcessCoreAsync(
                    Array.Empty<byte>(), length, remote.ElapsedMs, remote.Mode, totalSw, dpiOverride, sourceUrl, pages, ct,
                    () =>
                    {
                        ocrGate.TrySetResult();
                        ReleaseNext("ocr-complete");
                    },
                    () => ReleaseNext("gpu-room"),
                    remote,
                    call).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ocrGate.TrySetException(ex);
                nextGate.TrySetException(ex);
                throw;
            }
            finally
            {
                ocrGate.TrySetResult();
                nextGate.TrySetResult();
            }
        }
    }

    private async Task<OcrResponse> ProcessWithVisionAsync(
        byte[] pdfBytes,
        int pdfByteCount,
        int pageCount,
        int dpi,
        double downloadMs,
        string downloadMode,
        Stopwatch totalSw,
        CancellationToken ct,
        PdfRemoteDocument? remote,
        int[]? selected,
        PdfPageWindow? window)
    {
        RenderOptions renderOptions = CreateRenderOptions(dpi);
        int concurrency = _vision!.OcrConcurrency;
        int jpegQuality = _vision.OcrJpegQuality;

        // Overlap raster→encode→vision (same idea as local Channel pipeline).
        // Do NOT wait for all pages before first RecognizePageAsync.
        Channel<(int Index, PageImage Image, double RasterMs)> rasterized =
            Channel.CreateBounded<(int, PageImage, double)>(new BoundedChannelOptions(_pageWindow)
            {
                SingleWriter = false,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        // Bounded JPEG queue: ~2× vision concurrency (or pageWindow), never hold all page JPEGs.
        int jpegCapacity = Math.Min(
            Math.Max(1, pageCount),
            Math.Max(2, Math.Max(_pageWindow, concurrency * 2)));
        Channel<PageJpeg> jpegs = Channel.CreateBounded<PageJpeg>(new BoundedChannelOptions(jpegCapacity)
        {
            SingleWriter = false,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        OcrPageResult[] pages = new OcrPageResult[pageCount];
        double rasterTotal = 0;
        double ocrTotal = 0;
        object timingLock = new();
        int firstJpegFlag = 0;
        int firstVisionFlag = 0;

        // Wall clock from download handoff → first JPEG / first vision (overlap proof).
        Stopwatch sinceDownload = Stopwatch.StartNew();
        _logger.LogInformation(
            "Vision pipeline: download done (mode={Mode}, downloadMs={DownloadMs:F1}); " +
            "starting overlapped raster+encode→vision; pages={Pages}, dpi={Dpi}, " +
            "jpegQuality={JpegQ}, rasterWorkers={Raster}, ocrConcurrency={Conc}, " +
            "jpegQueueCapacity={JpegCap}",
            downloadMode,
            downloadMs,
            pageCount,
            dpi,
            jpegQuality,
            _rasterWorkers,
            concurrency,
            jpegCapacity);

        TextLayerPlan visionPlan = remote?.Session is { } remoteSession
            ? PlanTextLayer(remoteSession, pageCount, selected)
            : PlanTextLayer(pdfBytes, pdfByteCount, pageCount, selected);
        PlacePrepared(pages, visionPlan, ner: null);
        Task producer = ProduceIndicesAsync(
            pdfBytes, pdfByteCount, visionPlan.OcrIndices, renderOptions, rasterized.Writer, ct, remote: remote);

        async Task EncodeConsumerAsync()
        {
            await foreach (var (index, bitmap, rasterMs) in rasterized.Reader.ReadAllAsync(ct)
                               .ConfigureAwait(false))
            {
                using (bitmap)
                {
                    int width = bitmap.Width;
                    int height = bitmap.Height;
                    byte[] jpeg = LlmVisionOcr.EncodeJpeg(bitmap.RequireBitmap(), jpegQuality);
                    PageJpeg item = new(index, width, height, jpeg, rasterMs);
                    lock (timingLock)
                        rasterTotal += rasterMs;

                    if (Interlocked.CompareExchange(ref firstJpegFlag, 1, 0) == 0)
                    {
                        _logger.LogInformation(
                            "Vision pipeline: first page JPEG ready (page={Page}, {W}x{H}, jpegBytes={Bytes}) " +
                            "at t+{Elapsed:F0}ms after download handoff",
                            index + 1,
                            width,
                            height,
                            jpeg.Length,
                            sinceDownload.Elapsed.TotalMilliseconds);
                    }

                    await jpegs.Writer.WriteAsync(item, ct).ConfigureAwait(false);
                }
            }
        }

        async Task VisionConsumerAsync()
        {
            await foreach (PageJpeg img in jpegs.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (img.Jpeg is null)
                    continue;

                if (Interlocked.CompareExchange(ref firstVisionFlag, 1, 0) == 0)
                {
                    _logger.LogInformation(
                        "Vision pipeline: first vision request (page={Page}) " +
                        "at t+{Elapsed:F0}ms after download handoff (overlap vs waiting for all pages)",
                        img.Index + 1,
                        sinceDownload.Elapsed.TotalMilliseconds);
                }

                OcrPageResult page = await _vision
                    .RecognizePageAsync(img.Index + 1, img.Width, img.Height, img.Jpeg, img.RasterMs, ct)
                    .ConfigureAwait(false);
                pages[img.Index] = page;
                lock (timingLock)
                    ocrTotal += page.OcrMs;
            }
        }

        // Encode is CPU; scale with raster workers (vision is IO so CPU free for PDFium+JPEG).
        int encodeWorkers = InProcessRasterWorkers(_rasterWorkers, pageCount);
        Task[] encoders = Enumerable.Range(0, encodeWorkers)
            .Select(_ => EncodeConsumerAsync())
            .ToArray();

        int visionWorkers = Math.Clamp(concurrency, 1, Math.Max(1, pageCount));
        Task[] visionTasks = Enumerable.Range(0, visionWorkers)
            .Select(_ => VisionConsumerAsync())
            .ToArray();

        try
        {
            await producer.ConfigureAwait(false);
            await Task.WhenAll(encoders).ConfigureAwait(false);
        }
        finally
        {
            jpegs.Writer.TryComplete();
        }

        await Task.WhenAll(visionTasks).ConfigureAwait(false);

        for (int i = 0; i < pageCount; i++)
        {
            if (selected is not null && Array.BinarySearch(selected, i) < 0)
                continue;
            if (pages[i] is null)
                throw new InvalidOperationException($"Missing vision OCR result for page index {i}.");
        }

        // Entities derived from vision ruleList (for any consumer of OcrResponse.Entities).
        OcrEntities entities = EntitiesFromVisionPages(pages);
        List<OcrPageResult> visible = VisiblePages(pages);

        totalSw.Stop();

        _logger.LogInformation(
            "Vision pipeline done: firstJpegLogged={FirstJpeg}, firstVisionLogged={FirstVision}, " +
            "totalMs={Total:F1}",
            firstJpegFlag == 1,
            firstVisionFlag == 1,
            totalSw.Elapsed.TotalMilliseconds);

        LogTextHash(pages, selected);
        OcrResponse response = new()
        {
            Ok = true,
            PageCount = pageCount,
            PdfBytes = pdfByteCount,
            DownloadMode = downloadMode,
            Dpi = dpi,
            Timings = MakeTimings(
                downloadMs,
                rasterTotal,
                ocrTotal,
                totalSw.Elapsed.TotalMilliseconds,
                visionPlan.AnalyzeMs,
                default),
            Pages = visible,
            Entities = entities,
        };
        StampSources(response, pages);
        ApplyPageWindow(response, window, remote, pdfByteCount);
        LogOcrStages(response.Timings);
        return response;
    }

    private async Task<string> RecognizeLocalAsync(PageImage image, CancellationToken ct)
    {
        PaddleOcrResult result = await RunLocalResultAsync(image, ct).ConfigureAwait(false);
        return OcrLines.PageText(result);
    }

    private async Task<LocalOcrText> RecognizeLocalDetailedAsync(PageImage image, CancellationToken ct)
    {
        PaddleOcrResult result = await RunLocalResultAsync(image, ct).ConfigureAwait(false);
        return OcrLines.From(result);
    }

    private async Task<PaddleOcrResult> RunLocalResultAsync(PageImage image, CancellationToken ct)
    {
        if (image.Pixels is { } pixels)
        {
            ImagePixelFormat format = pixels.ColorType == SKColorType.Gray8
                ? ImagePixelFormat.Gray8
                : ImagePixelFormat.Bgra32;
            int width = pixels.Width;
            int height = pixels.Height;
            int stride = pixels.RowBytes;
            ReadOnlyMemory<byte> memory = pixels.Pixels;
            return await _engine!.UseAsync(
                ocr => TrackGpu(ocr, () => ocr.Run(memory.Span, width, height, stride, format)),
                ct).ConfigureAwait(false);
        }

        SKBitmap bitmap = image.RequireBitmap();
        if (bitmap.ColorType == SKColorType.Gray8)
            return await RunBitmapResultAsync(bitmap, ImagePixelFormat.Gray8, ct).ConfigureAwait(false);

        EnsureBgra8888(bitmap, out SKBitmap working, out bool ownedWorking);
        try
        {
            return await RunBitmapResultAsync(working, ImagePixelFormat.Bgra32, ct).ConfigureAwait(false);
        }
        finally
        {
            if (ownedWorking)
                working.Dispose();
        }
    }

    private async Task<PaddleOcrResult> RunBitmapResultAsync(SKBitmap bitmap, ImagePixelFormat format, CancellationToken ct)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        int stride = bitmap.RowBytes;
        IntPtr pixels = bitmap.GetPixels();
        int byteCount = stride * height;
        return await _engine!.UseAsync(ocr =>
        {
            unsafe
            {
                ReadOnlySpan<byte> span = new((void*)pixels, byteCount);
                using OcrVulkan.GpuCallScope scope = OcrVulkan.GpuCallScope.Begin();
                PaddleOcrResult value = ocr.Run(span, width, height, stride, format);
                s_gpuJob.Value?.Add(scope);
                return value;
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<OcrResponse> ProcessWithTextEngineAsync(
        byte[] pdfBytes,
        int pdfByteCount,
        int pageCount,
        int dpi,
        double downloadMs,
        string downloadMode,
        Stopwatch totalSw,
        CancellationToken ct,
        string modeLabel,
        int workers,
        Func<PageImage, CancellationToken, Task<string>> recognize,
        Action? onOcrReady,
        PdfRemoteDocument? remote,
        int[]? selected,
        PdfPageWindow? window,
        OcrCallOptions? call = null)
    {
        s_gpuJob.Value = new GpuJob();
        try
        {
        RenderOptions renderOptions = CreateRenderOptions(dpi);

        OcrPageResult[] pages = new OcrPageResult[pageCount];

        Channel<(int Index, PageImage Image, double RasterMs)> rasterized =
            Channel.CreateBounded<(int, PageImage, double)>(new BoundedChannelOptions(_pageWindow)
            {
                SingleWriter = false,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        double rasterTotal = 0;
        double ocrTotal = 0;
        object timingLock = new();

        using CancellationTokenSource llmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        LlmEntityExtractor.LlmExtractionSession? ner = _llm is { IsUsable: true }
            ? _llm.Begin(pageCount, llmCts.Token)
            : null;
        if (ner is not null && selected is not null)
            SeedSkippedPages(ner, pageCount, selected);

        TextLayerPlan plan = remote?.Session is { } remoteSession
            ? PlanTextLayer(remoteSession, pageCount, selected)
            : PlanTextLayer(pdfBytes, pdfByteCount, pageCount, selected);
        PlacePrepared(pages, plan, ner);
        Task producer = ProduceIndicesAsync(
            pdfBytes, pdfByteCount, plan.OcrIndices, renderOptions, rasterized.Writer, ct, remote: remote);

        async Task ConsumerAsync()
        {
            await foreach (var (index, bitmap, rasterMs) in rasterized.Reader.ReadAllAsync(ct)
                               .ConfigureAwait(false))
            {
                using (bitmap)
                {
                    Stopwatch ocrSw = Stopwatch.StartNew();
                    int width = bitmap.Width;
                    int height = bitmap.Height;
                    string pageText;
                    List<OcrLine>? lines = null;
                    if (call is { CaptureLines: true } && string.Equals(modeLabel, "local", StringComparison.Ordinal))
                    {
                        LocalOcrText hit = await RecognizeLocalDetailedAsync(bitmap, ct).ConfigureAwait(false);
                        pageText = hit.Text;
                        lines = hit.Lines;
                    }
                    else
                    {
                        pageText = await recognize(bitmap, ct).ConfigureAwait(false);
                        pageText = pageText.Replace("\r", "").Trim();
                    }

                    ocrSw.Stop();
                    if (call is { CaptureRaster: true } &&
                        (call.RasterPage is null || call.RasterPage == index + 1))
                    {
                        call.AddRaster(OcrRaster.FromPage(
                            bitmap, index + 1, pageText, lines, PdfTextLayer.SourceOcr));
                    }

                    pages[index] = new OcrPageResult
                    {
                        Page = index + 1,
                        Width = width,
                        Height = height,
                        Text = pageText,
                        Source = PdfTextLayer.SourceOcr,
                        RasterizeMs = Math.Round(rasterMs, 1),
                        OcrMs = Math.Round(ocrSw.Elapsed.TotalMilliseconds, 1),
                        Lines = lines,
                    };

                    lock (timingLock)
                    {
                        rasterTotal += rasterMs;
                        ocrTotal += ocrSw.Elapsed.TotalMilliseconds;
                    }

                    if (string.Equals(modeLabel, "wechat", StringComparison.Ordinal))
                    {
                        _logger.LogInformation(
                            "WeChat OCR page {Page}/{Total} ocrMs={Ms:F1} chars={Chars}",
                            index + 1,
                            pageCount,
                            ocrSw.Elapsed.TotalMilliseconds,
                            pageText.Length);
                    }

                    // Queue a 10-page NER group as soon as those pages exist,
                    // while later pages are still in OCR.
                    ner?.Add(pages[index]);
                }
            }
        }

        Task[] consumers = Enumerable.Range(0, Math.Max(1, workers))
            .Select(_ => ConsumerAsync())
            .ToArray();

        Exception? failure = null;
        try
        {
            await producer.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
            llmCts.Cancel();
        }

        try
        {
            await Task.WhenAll(consumers).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
            llmCts.Cancel();
        }

        if (failure is not null)
        {
            if (ner is not null)
                await ner.AbandonAsync().ConfigureAwait(false);
            throw failure;
        }

        for (int i = 0; i < pageCount; i++)
        {
            if (selected is not null && Array.BinarySearch(selected, i) < 0)
                continue;
            if (pages[i] is null)
            {
                llmCts.Cancel();
                if (ner is not null)
                    await ner.AbandonAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Missing OCR result for page {i + 1}.");
            }
        }

        if (onOcrReady is not null)
        {
            _logger.LogInformation(
                "OCR complete; NER continues without blocking the next PDF pages={Pages} mode={Mode}",
                pageCount,
                modeLabel);
            onOcrReady();
        }

        (LlmExtractionResult nerResult, NerStages nerStages) = await ExtractEntitiesAsync(pages, ner).ConfigureAwait(false);
        OcrEntities entities = AttachModelPages(pages, nerResult);
        List<OcrPageResult> visible = VisiblePages(pages);

        totalSw.Stop();
        LogTextHash(pages, selected);

        if (string.Equals(modeLabel, "wechat", StringComparison.Ordinal))
        {
            int loggedPages = selected?.Length ?? pageCount;
            double msPerPage = loggedPages > 0 ? ocrTotal / loggedPages : 0;
            string preview = "";
            foreach (OcrPageResult page in pages)
            {
                if (!string.IsNullOrWhiteSpace(page.Text))
                {
                    preview = page.Text.Length <= 120 ? page.Text : page.Text[..120];
                    preview = preview.Replace('\n', ' ');
                    break;
                }
            }

            _logger.LogInformation(
                "WeChat OCR done: kind={Kind} instances={Instances} pages={Pages} ocrMs={Ocr:F1} ms/page={Avg:F1} preview={Preview}",
                _wechat!.KindName,
                _wechat.InstanceCount,
                pageCount,
                ocrTotal,
                msPerPage,
                preview);
        }

        if (call is { CaptureRaster: true })
        {
            await CaptureTextLayerRastersAsync(
                pdfBytes, pdfByteCount, remote, renderOptions, pages, selected, call, ct).ConfigureAwait(false);
        }

        OcrResponse response = new()
        {
            Ok = true,
            PageCount = pageCount,
            PdfBytes = pdfByteCount,
            DownloadMode = downloadMode,
            Dpi = dpi,
            Timings = MakeTimings(
                downloadMs,
                rasterTotal,
                ocrTotal,
                totalSw.Elapsed.TotalMilliseconds,
                plan.AnalyzeMs,
                nerStages),
            Pages = visible,
            Entities = entities,
        };
        StampSources(response, pages);
        ApplyPageWindow(response, window, remote, pdfByteCount);
        LogOcrStages(response.Timings);
        return response;
        }
        finally
        {
            s_gpuJob.Value = null;
        }
    }

    /// <summary>
    /// Coordinator path. Remote nodes pull the PDF and page batches; this process is the
    /// local node. When <c>cluster.distributedNer</c> is on, each LLM-capable node extracts
    /// names for NER groups it claims. Otherwise NER still sees pages through
    /// <see cref="LlmEntityExtractor.LlmExtractionSession.Add"/> as soon as each page is committed.
    /// </summary>
    private async Task<OcrResponse> ProcessDistributedAsync(
        byte[] pdfBytes,
        int pdfByteCount,
        int pageCount,
        int dpi,
        double downloadMs,
        string downloadMode,
        string? sourceUrl,
        Stopwatch totalSw,
        CancellationToken ct,
        Action? onOcrReady,
        Action? onGpuReady,
        int[]? selected,
        PdfPageWindow? window)
    {
        bool vision = _config.IsLlmMode;
        bool distributeNer = !vision && _cluster!.DistributedNer;
        using CancellationTokenSource llmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        LlmEntityExtractor.LlmExtractionSession? ner = !vision && !distributeNer && _llm is { IsUsable: true }
            ? _llm.Begin(pageCount, llmCts.Token)
            : null;
        if (ner is not null && selected is not null)
            SeedSkippedPages(ner, pageCount, selected);

        OcrPageResult[] pages = new OcrPageResult[pageCount];
        double rasterTotal = 0;
        double ocrTotal = 0;
        object timingLock = new();

        void Accept(OcrPageResult page)
        {
            if (!vision)
                page.RuleList = null;
            int index = page.Page - 1;
            if ((uint)index >= (uint)pageCount)
                return;
            pages[index] = page;
            lock (timingLock)
            {
                rasterTotal += page.RasterizeMs;
                ocrTotal += page.OcrMs;
            }

            if (!vision)
                ner?.Add(page);
        }

        string jobId;
        OcrEntities? distributedEntities = null;
        double clusterOcrDoneMs = 0;
        double clusterNerDoneMs = 0;
        int clusterNerGroups = 0;
        // Classification streams beside notify so workers can download while pages are sorted.
        // Text layer off keeps the old path: every page is queued before the first claim.
        double analyzeMs = 0;
        Func<ClusterJob, CancellationToken, Task>? classify = _config.TextLayerEnabled
            ? async (job, token) =>
            {
                analyzeMs = await StreamTextLayer(pdfBytes, pdfByteCount, pageCount, job, token, selected)
                    .ConfigureAwait(false);
            }
            : null;

        try
        {
            ClusterCoordinator.ClusterRunResult outcome = await _cluster!.RunJobAsync(
                pdfBytes,
                pdfByteCount,
                pageCount,
                dpi,
                sourceUrl,
                async (oneBased, batchId, job, token) =>
                {
                    int[] zeroBased = new int[oneBased.Length];
                    for (int i = 0; i < oneBased.Length; i++)
                        zeroBased[i] = oneBased[i] - 1;
                    await RecognizeIndicesAsync(
                        pdfBytes,
                        pdfByteCount,
                        zeroBased,
                        dpi,
                        page => job.TryAccept(batchId, page),
                        token,
                        string.IsNullOrEmpty(job.SharedPath) ? null : job.SharedPath).ConfigureAwait(false);
                },
                Accept,
                distributeNer,
                textLayerPages: null,
                ct: ct,
                alongside: classify,
                recognizeFeed: (pages, job, token) => RecognizeFeedAsync(
                    pdfBytes,
                    pdfByteCount,
                    pages,
                    dpi,
                    (page, batchId, _) =>
                    {
                        job.TryAccept(batchId, page);
                        return ValueTask.CompletedTask;
                    },
                    token,
                    string.IsNullOrEmpty(job.SharedPath) ? null : job.SharedPath),
                onOcrReady: onOcrReady,
                onGpuReady: onGpuReady,
                limitToZeroBased: selected,
                requestedPages: window?.Requested,
                processedPages: window?.Processed).ConfigureAwait(false);
            jobId = outcome.JobId;
            distributedEntities = outcome.UsedDistributedNer ? outcome.Entities ?? new OcrEntities() : null;
            clusterOcrDoneMs = outcome.OcrDoneMs;
            clusterNerDoneMs = outcome.NerDoneMs;
            clusterNerGroups = outcome.NerGroups;
        }
        catch (Exception)
        {
            llmCts.Cancel();
            if (ner is not null)
                await ner.AbandonAsync().ConfigureAwait(false);
            throw;
        }

        for (int i = 0; i < pageCount; i++)
        {
            if (selected is not null && Array.BinarySearch(selected, i) < 0)
                continue;
            if (pages[i] is null)
            {
                llmCts.Cancel();
                if (ner is not null)
                    await ner.AbandonAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Missing OCR result for page {i + 1}.");
            }
        }

        string hash = LogTextHash(pages, selected);
        _cluster.PublishLastJobHash(jobId, hash);
        NerStages nerStages = default;
        OcrEntities entities;
        if (vision)
            entities = EntitiesFromVisionPages(pages);
        else if (distributedEntities is not null)
        {
            entities = distributedEntities;
            double tail = Math.Max(0, clusterNerDoneMs - clusterOcrDoneMs);
            nerStages = new NerStages(tail, 0, clusterNerGroups, 0);
        }
        else
        {
            (LlmExtractionResult nerResult, NerStages distributedStages) = await ExtractEntitiesAsync(pages, ner).ConfigureAwait(false);
            nerStages = distributedStages;
            entities = AttachModelPages(pages, nerResult);
        }

        List<OcrPageResult> visible = VisiblePages(pages);
        totalSw.Stop();

        OcrResponse response = new()
        {
            Ok = true,
            PageCount = pageCount,
            PdfBytes = pdfByteCount,
            DownloadMode = downloadMode,
            Dpi = dpi,
            Timings = MakeTimings(
                downloadMs,
                rasterTotal,
                ocrTotal,
                totalSw.Elapsed.TotalMilliseconds,
                analyzeMs,
                nerStages),
            Pages = visible,
            Entities = entities,
        };
        StampSources(response, pages);
        ApplyPageWindow(response, window, remote: null, pdfByteCount);
        LogOcrStages(response.Timings);
        return response;
    }

    /// <summary>
    /// Raster + OCR a specific set of 0-based page indices. Used by cluster workers and
    /// by the coordinator's local share. Does not run NER and does not distribute further.
    /// </summary>
    public async Task RecognizeIndicesAsync(
        byte[] pdfBytes,
        int pdfLength,
        IReadOnlyList<int> pageIndices,
        int dpi,
        Action<OcrPageResult> onPage,
        CancellationToken ct,
        string? sharedPdfPath = null,
        PdfRemoteDocument? remote = null)
    {
        if (pageIndices.Count == 0)
            return;
        dpi = Math.Clamp(dpi, 36, 300);
        if (_config.IsLlmMode)
        {
            await RecognizeIndicesVisionAsync(pdfBytes, pdfLength, pageIndices, dpi, onPage, ct, remote)
                .ConfigureAwait(false);
            return;
        }

        int workers;
        Func<PageImage, CancellationToken, Task<string>> recognize;
        if (_config.IsWeChatMode)
        {
            if (_wechat is null || !_wechat.IsReady)
                throw new InvalidOperationException("ocr.mode=wechat requires a connected WeChat OCR engine.");
            workers = Math.Max(1, _wechat.InstanceCount);
            recognize = (image, token) => _wechat.RecognizeBitmapAsync(image.RequireBitmap(), token);
        }
        else
        {
            if (_engine is null)
                throw new InvalidOperationException("ocr.mode=local requires OcrEngine.");
            workers = Math.Max(1, _engine.EngineCount);
            recognize = RecognizeLocalAsync;
        }

        RenderOptions renderOptions = CreateRenderOptions(dpi);
        int[] indices = pageIndices as int[] ?? pageIndices.ToArray();
        Channel<(int Index, PageImage Image, double RasterMs)> rasterized =
            Channel.CreateBounded<(int, PageImage, double)>(new BoundedChannelOptions(Math.Max(4, workers * 2))
            {
                SingleWriter = false,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        Task producer = ProduceIndicesAsync(
            pdfBytes, pdfLength, indices, renderOptions, rasterized.Writer, ct, sharedPdfPath, remote);

        async Task ConsumerAsync()
        {
            await foreach (var (index, bitmap, rasterMs) in rasterized.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                using (bitmap)
                {
                    Stopwatch ocrSw = Stopwatch.StartNew();
                    int width = bitmap.Width;
                    int height = bitmap.Height;
                    string pageText = await recognize(bitmap, ct).ConfigureAwait(false);
                    ocrSw.Stop();
                    pageText = pageText.Replace("\r", "").Trim();
                    onPage(new OcrPageResult
                    {
                        Page = index + 1,
                        Width = width,
                        Height = height,
                        Text = pageText,
                        Source = PdfTextLayer.SourceOcr,
                        RasterizeMs = Math.Round(rasterMs, 1),
                        OcrMs = Math.Round(ocrSw.Elapsed.TotalMilliseconds, 1),
                    });
                }
            }
        }

        int consumers = Math.Clamp(Math.Min(workers, Math.Max(1, indices.Length)), 1, workers);
        Task[] tasks = new Task[consumers];
        for (int i = 0; i < consumers; i++)
            tasks[i] = ConsumerAsync();

        Exception? failure = null;
        try
        {
            await producer.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        if (failure is not null)
            throw failure;
    }

    /// <summary>
    /// Raster and OCR pages as they are claimed. <paramref name="pages"/> yields
    /// 1-based page numbers. The reader stays open across claims so the next batch
    /// renders while engines are still on the previous one. One render at a time.
    /// </summary>
    public async Task RecognizeFeedAsync(
        byte[] pdfBytes,
        int pdfLength,
        ChannelReader<(string BatchId, int Page)> pages,
        int dpi,
        Func<OcrPageResult, string, CancellationToken, ValueTask> onPage,
        CancellationToken ct,
        string? sharedPdfPath = null,
        PdfRemoteDocument? remote = null)
    {
        dpi = Math.Clamp(dpi, 36, 300);
        if (_config.IsLlmMode)
        {
            await RecognizeFeedVisionAsync(pdfBytes, pdfLength, pages, dpi, onPage, ct, remote).ConfigureAwait(false);
            return;
        }

        int workers;
        Func<PageImage, CancellationToken, Task<string>> recognize;
        if (_config.IsWeChatMode)
        {
            if (_wechat is null || !_wechat.IsReady)
                throw new InvalidOperationException("ocr.mode=wechat requires a connected WeChat OCR engine.");
            workers = Math.Max(1, _wechat.InstanceCount);
            recognize = (image, token) => _wechat.RecognizeBitmapAsync(image.RequireBitmap(), token);
        }
        else
        {
            if (_engine is null)
                throw new InvalidOperationException("ocr.mode=local requires OcrEngine.");
            workers = Math.Max(1, _engine.EngineCount);
            recognize = RecognizeLocalAsync;
        }

        RenderOptions renderOptions = CreateRenderOptions(dpi);
        Channel<(int Index, string BatchId, PageImage Image, double RasterMs)> rasterized =
            Channel.CreateBounded<(int, string, PageImage, double)>(new BoundedChannelOptions(Math.Max(4, workers * 2))
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        Task producer = ProduceFeedAsync(
            pdfBytes, pdfLength, pages, renderOptions, rasterized.Writer, ct, sharedPdfPath, remote);

        async Task ConsumerAsync()
        {
            await foreach (var (index, batchId, bitmap, rasterMs) in rasterized.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                using (bitmap)
                {
                    try
                    {
                        Stopwatch ocrSw = Stopwatch.StartNew();
                        int width = bitmap.Width;
                        int height = bitmap.Height;
                        string pageText = await recognize(bitmap, ct).ConfigureAwait(false);
                        ocrSw.Stop();
                        pageText = pageText.Replace("\r", "").Trim();
                        await onPage(
                            new OcrPageResult
                            {
                                Page = index + 1,
                                Width = width,
                                Height = height,
                                Text = pageText,
                                Source = PdfTextLayer.SourceOcr,
                                RasterizeMs = Math.Round(rasterMs, 1),
                                OcrMs = Math.Round(ocrSw.Elapsed.TotalMilliseconds, 1),
                            },
                            batchId,
                            ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "OCR feed failed on page {Page} batch {Batch}", index + 1, batchId);
                    }
                }
            }
        }

        Task[] tasks = new Task[workers];
        for (int i = 0; i < workers; i++)
            tasks[i] = ConsumerAsync();

        Exception? failure = null;
        try
        {
            await producer.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        if (failure is not null)
            throw failure;
    }

    private async Task ProduceFeedAsync(
        byte[] pdfBytes,
        int pdfLength,
        ChannelReader<(string BatchId, int Page)> pages,
        RenderOptions renderOptions,
        ChannelWriter<(int Index, string BatchId, PageImage Image, double RasterMs)> writer,
        CancellationToken ct,
        string? sharedPdfPath = null,
        PdfRemoteDocument? remote = null)
    {
        try
        {
            var batchOf = new Dictionary<int, string>();
            List<int> indices = new(8);
            await foreach (var (batchId, page) in pages.ReadAllAsync(ct).ConfigureAwait(false))
            {
                indices.Clear();
                batchOf.Clear();
                void Take(string id, int oneBased)
                {
                    int index = oneBased - 1;
                    if (index < 0 || batchOf.ContainsKey(index))
                        return;
                    batchOf[index] = id;
                    indices.Add(index);
                }

                Take(batchId, page);
                while (indices.Count < 8 && pages.TryRead(out var more))
                    Take(more.BatchId, more.Page);
                if (indices.Count == 0)
                    continue;

                Channel<(int, PageImage, double)> chunk =
                    Channel.CreateBounded<(int, PageImage, double)>(new BoundedChannelOptions(Math.Max(4, indices.Count))
                    {
                        SingleWriter = false,
                        SingleReader = true,
                        FullMode = BoundedChannelFullMode.Wait,
                    });
                int[] batchPages = indices.ToArray();
                Task rendering = remote is not null
                    ? RenderRemotePagesAsync(
                        remote, batchPages, renderOptions, chunk.Writer, ct, completeWriter: true)
                    : DispatchRenderAsync(
                        pdfBytes, pdfLength, batchPages, renderOptions, chunk.Writer, ct,
                        completeWriter: true, sharedPdfPath: sharedPdfPath);
                await foreach (var (index, bitmap, rasterMs) in chunk.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    string id = batchOf.TryGetValue(index, out string? found) ? found : "";
                    try
                    {
                        await writer.WriteAsync((index, id, bitmap, rasterMs), ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        bitmap.Dispose();
                        throw;
                    }
                }

                await rendering.ConfigureAwait(false);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task RecognizeFeedVisionAsync(
        byte[] pdfBytes,
        int pdfLength,
        ChannelReader<(string BatchId, int Page)> pages,
        int dpi,
        Func<OcrPageResult, string, CancellationToken, ValueTask> onPage,
        CancellationToken ct,
        PdfRemoteDocument? remote = null)
    {
        List<(string BatchId, int Index)> chunk = new(8);
        await foreach (var (batchId, page) in pages.ReadAllAsync(ct).ConfigureAwait(false))
        {
            chunk.Clear();
            void Take(string id, int oneBased)
            {
                int index = oneBased - 1;
                if (index < 0)
                    return;
                chunk.Add((id, index));
            }

            Take(batchId, page);
            while (chunk.Count < 8 && pages.TryRead(out var more))
                Take(more.BatchId, more.Page);
            if (chunk.Count == 0)
                continue;

            var batchOf = new Dictionary<int, string>(chunk.Count);
            int[] indices = new int[chunk.Count];
            for (int i = 0; i < chunk.Count; i++)
            {
                indices[i] = chunk[i].Index;
                batchOf[chunk[i].Index] = chunk[i].BatchId;
            }

            await RecognizeIndicesVisionAsync(
                pdfBytes,
                pdfLength,
                indices,
                dpi,
                page =>
                {
                    string id = batchOf.TryGetValue(page.Page - 1, out string? found) ? found : "";
                    onPage(page, id, ct).AsTask().GetAwaiter().GetResult();
                },
                ct,
                remote).ConfigureAwait(false);
        }
    }

    private async Task RecognizeIndicesVisionAsync(
        byte[] pdfBytes,
        int pdfLength,
        IReadOnlyList<int> pageIndices,
        int dpi,
        Action<OcrPageResult> onPage,
        CancellationToken ct,
        PdfRemoteDocument? remote = null)
    {
        if (_vision is null || !_vision.IsUsable)
            throw new InvalidOperationException("ocr.mode=llm requires a usable LLM.");

        RenderOptions renderOptions = CreateRenderOptions(dpi);
        int[] indices = pageIndices as int[] ?? pageIndices.ToArray();
        int jpegQuality = _vision.OcrJpegQuality;
        Channel<(int Index, PageImage Image, double RasterMs)> rasterized =
            Channel.CreateBounded<(int, PageImage, double)>(new BoundedChannelOptions(Math.Max(4, _pageWindow))
            {
                SingleWriter = false,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        Task producer = ProduceIndicesAsync(
            pdfBytes, pdfLength, indices, renderOptions, rasterized.Writer, ct, remote: remote);
        int concurrency = Math.Clamp(Math.Min(_vision.OcrConcurrency, Math.Max(1, indices.Length)), 1, 64);

        async Task ConsumerAsync()
        {
            await foreach (var (index, bitmap, rasterMs) in rasterized.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                using (bitmap)
                {
                    byte[] jpeg = LlmVisionOcr.EncodeJpeg(bitmap.RequireBitmap(), jpegQuality);
                    OcrPageResult page = await _vision
                        .RecognizePageAsync(index + 1, bitmap.Width, bitmap.Height, jpeg, rasterMs, ct)
                        .ConfigureAwait(false);
                    onPage(page);
                }
            }
        }

        Task[] tasks = new Task[concurrency];
        for (int i = 0; i < concurrency; i++)
            tasks[i] = ConsumerAsync();
        Exception? failure = null;
        try
        {
            await producer.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        if (failure is not null)
            throw failure;
    }

    private Task ProduceIndicesAsync(
        byte[] pdfBytes,
        int pdfLength,
        int[] pageIndices,
        RenderOptions renderOptions,
        ChannelWriter<(int, PageImage, double)> writer,
        CancellationToken ct,
        string? sharedPdfPath = null,
        PdfRemoteDocument? remote = null) =>
        remote is not null
            ? RenderRemotePagesAsync(remote, pageIndices, renderOptions, writer, ct, completeWriter: true)
            : DispatchRenderAsync(pdfBytes, pdfLength, pageIndices, renderOptions, writer, ct, sharedPdfPath: sharedPdfPath);

    private string LogTextHash(OcrPageResult?[] pages, int[]? selected = null)
    {
        if (selected is not null)
        {
            OcrPageResult?[] compact = new OcrPageResult?[selected.Length];
            for (int i = 0; i < selected.Length; i++)
                compact[i] = pages[selected[i]];
            pages = compact;
        }

        string hash = OcrTextHash.Compute(pages);
        int nonempty = 0;
        foreach (OcrPageResult? page in pages)
        {
            if (page is not null && ChallengeResultMapper.IncludeInOutput(page))
                nonempty++;
        }

        int textLayer = 0;
        int ocrPages = 0;
        foreach (OcrPageResult? page in pages)
        {
            if (page is null)
                continue;
            if (string.Equals(page.Source, PdfTextLayer.SourceTextLayer, StringComparison.Ordinal))
                textLayer++;
            else
                ocrPages++;
        }

        _logger.LogInformation(
            "OCR_TEXT_SHA256={Hash} pages={Pages} nonempty={NonEmpty} textLayer={TextLayer} ocr={Ocr}",
            hash,
            pages.Length,
            nonempty,
            textLayer,
            ocrPages);
        Console.Out.Flush();
        return hash;
    }

    private static List<OcrPageResult> VisiblePages(OcrPageResult[] pages)
    {
        List<OcrPageResult> visible = new(pages.Length);
        foreach (OcrPageResult page in pages)
        {
            if (page is not null && ChallengeResultMapper.IncludeInOutput(page))
                visible.Add(page);
        }

        return visible;
    }

    private RenderOptions CreateRenderOptions(int dpi) =>
        PdfParallelOptions.CreateRenderOptions(dpi, _config);

    private static OcrTimings MakeTimings(
        double downloadMs,
        double rasterMs,
        double ocrMs,
        double totalMs,
        double analyzeMs,
        NerStages ner) =>
        new()
        {
            DownloadMs = Math.Round(downloadMs, 1),
            RasterizeMs = Math.Round(rasterMs, 1),
            OcrMs = Math.Round(ocrMs, 1),
            TotalMs = Math.Round(totalMs, 1),
            AnalyzeMs = Math.Round(analyzeMs, 1),
            NerMs = Math.Round(ner.WallMs, 1),
            NerRequestMs = Math.Round(ner.RequestMs, 1),
            NerGroups = ner.Groups,
            NerPeak = ner.Peak,
        };

    private void LogOcrStages(OcrTimings timings)
    {
        GpuJob? job = s_gpuJob.Value;
        if (job is not null)
        {
            timings.GpuSubmitMs = Math.Round(GpuJob.Ms(job.Submit), 1);
            timings.GpuWaitMs = Math.Round(GpuJob.Ms(job.Wait), 1);
            timings.CpuPreMs = Math.Round(GpuJob.Ms(job.Pre), 1);
            timings.CpuPostMs = Math.Round(GpuJob.Ms(job.Post), 1);
            timings.GpuPages = Volatile.Read(ref job.GpuPages);
            timings.FallbackPages = Volatile.Read(ref job.FallbackPages);
        }
        timings.DeviceLost = OcrVulkan.DeviceLostCount;
        OcrVulkan.GpuTimingSnapshot snap = OcrVulkan.ReadTimings();
        timings.GpuDevice = !string.IsNullOrEmpty(snap.DeviceName)
            ? snap.DeviceName
            : _engine?.GpuDeviceName ?? "";
        timings.InitMs = Math.Round(snap.InitMs, 1);
        timings.Fence = string.IsNullOrEmpty(snap.FenceWait) ? "none" : snap.FenceWait;
        StageLog.OcrStages(
            _logger,
            timings.DownloadMs,
            timings.RasterizeMs,
            timings.OcrMs,
            timings.AnalyzeMs,
            timings.NerMs,
            timings.NerRequestMs,
            timings.NerGroups,
            timings.NerPeak,
            timings.TotalMs,
            timings.GpuSubmitMs,
            timings.GpuWaitMs,
            timings.CpuPreMs,
            timings.CpuPostMs,
            timings.GpuPages,
            timings.FallbackPages,
            timings.DeviceLost,
            timings.GpuDevice,
            timings.InitMs,
            timings.Fence);
    }

    private static PaddleOcrResult TrackGpu(PaddleOcrAll ocr, Func<PaddleOcrResult> run)
    {
        using OcrVulkan.GpuCallScope scope = OcrVulkan.GpuCallScope.Begin();
        PaddleOcrResult result = run();
        s_gpuJob.Value?.Add(scope);
        _ = ocr;
        return result;
    }

    private sealed class GpuJob
    {
        public int GpuPages;
        public int FallbackPages;
        public long Submit;
        public long Wait;
        public long Pre;
        public long Post;

        public void Add(OcrVulkan.GpuCallScope scope)
        {
            if (scope.UsedFallback)
                Interlocked.Increment(ref FallbackPages);
            else if (scope.UsedGpu)
                Interlocked.Increment(ref GpuPages);
            Interlocked.Add(ref Submit, scope.SubmitTicks);
            Interlocked.Add(ref Wait, scope.WaitTicks);
            Interlocked.Add(ref Pre, scope.PreTicks);
            Interlocked.Add(ref Post, scope.PostTicks);
        }

        public static double Ms(long ticks) =>
            ticks <= 0 ? 0 : ticks * 1000.0 / Stopwatch.Frequency;
    }

    private static readonly AsyncLocal<GpuJob?> s_gpuJob = new();

    private static OcrEntities EntitiesFromVisionPages(OcrPageResult[] pages)
    {
        EntityAccumulator acc = new();
        foreach (OcrPageResult? page in pages)
        {
            if (page is null || page.RuleList is null)
                continue;
            foreach (ChallengeRule rule in page.RuleList)
            {
                string code = (rule.RuleCode ?? "").Trim().ToUpperInvariant();
                foreach (ChallengeRuleItem item in rule.RuleItemList)
                {
                    if (code == "B04" && !string.IsNullOrWhiteSpace(item.PersonName))
                    {
                        int n = Math.Max(1, item.Count);
                        for (int i = 0; i < n; i++)
                            acc.AddPerson(item.PersonName.Trim(), page.Page);
                    }
                    else if (code == "B06" && !string.IsNullOrWhiteSpace(item.CompanyName))
                    {
                        int n = Math.Max(1, item.Count);
                        for (int i = 0; i < n; i++)
                            acc.AddCompany(item.CompanyName.Trim(), page.Page);
                    }
                }
            }
        }

        return EntityExtractor.ToEntities(acc);
    }

    private async Task<(LlmExtractionResult Result, NerStages Ner)> ExtractEntitiesAsync(
        OcrPageResult[] pages,
        LlmEntityExtractor.LlmExtractionSession? ner)
    {
        // Heuristics only when LLM was never attempted (disabled / no key).
        // After an LLM NER attempt, never fall back — log and return empty.
        bool fallbackWhenNoLlm = _llm?.Config.FallbackToHeuristics ?? false;

        if (ner is not null)
        {
            try
            {
                LlmExtractionResult llm = await ner.CompleteAsync().ConfigureAwait(false);
                _logger.LogInformation(
                    "LLM NER done: pages={Pages}, companies={Companies}, persons={Persons}",
                    llm.Pages.Count,
                    llm.Entities.Companies.Count,
                    llm.Entities.Persons.Count);
                return (llm, ner.Stages);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "LLM NER failed; returning empty entities (no heuristic fallback after LLM)");
                return (new LlmExtractionResult(), ner.Stages);
            }
        }

        if (fallbackWhenNoLlm)
        {
            List<string> texts = pages.Select(p => p?.Text ?? "").ToList();
            return (new LlmExtractionResult { Entities = EntityExtractor.ExtractFromPages(texts) }, default);
        }

        _logger.LogInformation(
            "LLM NER unused/unconfigured and fallbackToHeuristics=false — empty entities");
        return (new LlmExtractionResult(), default);
    }

    /// <summary>
    /// Direction A: when the model returned per-page rules, put them on the pages
    /// so the contest mapping passes them through (model count, locally rebuilt
    /// <c>originText</c> when the model omitted it), and derive <see cref="OcrEntities"/>
    /// from those rules. Otherwise keep the flat name-list path (deterministic counting).
    /// </summary>
    private static OcrEntities AttachModelPages(OcrPageResult[] pages, LlmExtractionResult result)
    {
        if (result.Pages.Count == 0)
            return result.Entities;

        Dictionary<int, ChallengePageResult> byPage = [];
        foreach (ChallengePageResult page in result.Pages)
            byPage[page.Page] = page;

        foreach (OcrPageResult page in pages)
        {
            if (page is null || !byPage.TryGetValue(page.Page, out ChallengePageResult? model) || model.RuleList is null)
                continue;
            page.RuleList = model.RuleList;
        }

        return EntitiesFromVisionPages(pages);
    }

    private sealed class TextLayerPlan
    {
        public OcrPageResult?[] Prepared { get; init; } = [];
        public int[] OcrIndices { get; init; } = [];
        public double AnalyzeMs { get; init; }
    }

    /// <summary>
    /// Read every page's text layer once. Usable pages become OCR results immediately;
    /// the rest are the only indices sent to the raster pipeline.
    /// </summary>
    private TextLayerPlan PlanTextLayer(byte[] pdfBytes, int pdfLength, int pageCount, int[]? selected)
    {
        if (!_config.TextLayerEnabled || pageCount <= 0)
            return PlanTextLayerDisabled(pageCount, selected);

        using MemoryStream stream = new(pdfBytes, 0, pdfLength, writable: false, publiclyVisible: true);
        using PdfSession session = PdfSession.Open(stream, leaveOpen: true);
        return PlanTextLayer(session, pageCount, selected);
    }

    private TextLayerPlan PlanTextLayer(PdfSession session, int pageCount, int[]? selected)
    {
        if (!_config.TextLayerEnabled || pageCount <= 0)
            return PlanTextLayerDisabled(pageCount, selected);

        PdfTextLayer.Thresholds thresholds = new(
            _config.TextLayerMinChars,
            _config.TextLayerMaxUnknownRatio,
            _config.TextLayerImageCoverage,
            _config.TextLayerImageMinChars);
        OcrPageResult?[] prepared = new OcrPageResult?[pageCount];
        List<int> ocr = new(pageCount);
        Stopwatch sw = Stopwatch.StartNew();
        int[] every = new int[pageCount];
        for (int i = 0; i < every.Length; i++)
            every[i] = i;
        try
        {
            int limit = Math.Min(pageCount, session.PageCount);
            for (int i = 0; i < limit; i++)
            {
                if (selected is not null && Array.BinarySearch(selected, i) < 0)
                    continue;
                PdfPageAnalysis analysis;
                try
                {
                    analysis = session.AnalyzePage(i);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Text layer analysis failed for page {Page}; it will be OCR'd", i + 1);
                    ocr.Add(i);
                    continue;
                }

                PdfTextLayer.Decision decision = PdfTextLayer.Classify(_config.TextLayer, analysis, thresholds);
                if (!decision.Use)
                {
                    _logger.LogDebug(
                        "Text layer page {Page}/{Total} source=ocr reason={Reason} chars={Chars} unknown={Unknown} coverage={Coverage:F3}",
                        i + 1,
                        pageCount,
                        decision.Reason,
                        analysis.Text.CharacterCount,
                        analysis.Text.UnknownCharacterCount,
                        analysis.Content.ImageAreaCoverage);
                    ocr.Add(i);
                    continue;
                }

                string text = PdfTextLayer.Normalize(analysis.Text.Text);
                prepared[i] = new OcrPageResult
                {
                    Page = i + 1,
                    Text = text,
                    Source = PdfTextLayer.SourceTextLayer,
                };
                _logger.LogInformation(
                    "Text layer page {Page}/{Total} source=textLayer reason={Reason} chars={Chars} unknown={Unknown} textObjects={Objects} invisible={Invisible} coverage={Coverage:F3}",
                    i + 1,
                    pageCount,
                    decision.Reason,
                    PdfTextLayer.CountNonWhitespace(text),
                    analysis.Text.UnknownCharacterCount,
                    analysis.Content.TextObjectCount,
                    analysis.Content.TextObjectsAreInvisible,
                    analysis.Content.ImageAreaCoverage);
            }

            for (int i = limit; i < pageCount; i++)
            {
                if (selected is not null && Array.BinarySearch(selected, i) < 0)
                    continue;
                ocr.Add(i);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Text layer analysis failed; rendering every page");
            return new TextLayerPlan
            {
                Prepared = new OcrPageResult?[pageCount],
                OcrIndices = selected ?? every,
                AnalyzeMs = sw.Elapsed.TotalMilliseconds,
            };
        }

        sw.Stop();
        int textCount = 0;
        foreach (OcrPageResult? page in prepared)
        {
            if (page is not null)
                textCount++;
        }

        _logger.LogInformation(
            "Text layer summary: mode={Mode} textLayer={TextLayer} ocr={Ocr} analyzeMs={Analyze:F1}",
            _config.TextLayer,
            textCount,
            ocr.Count,
            sw.Elapsed.TotalMilliseconds);
        return new TextLayerPlan
        {
            Prepared = prepared,
            OcrIndices = ocr.ToArray(),
            AnalyzeMs = sw.Elapsed.TotalMilliseconds,
        };
    }

    private static TextLayerPlan PlanTextLayerDisabled(int pageCount, int[]? selected)
    {
        int[] every = new int[Math.Max(0, pageCount)];
        for (int i = 0; i < every.Length; i++)
            every[i] = i;
        return new TextLayerPlan { Prepared = new OcrPageResult?[pageCount], OcrIndices = selected ?? every };
    }

    /// <summary>
    /// Classify pages on a side thread and publish each decision as it is known.
    /// A text-layer page is completed once; anything else is admitted for OCR.
    /// On failure or cancel, whatever is still invisible is admitted so the job cannot stall.
    /// </summary>
    private Task<double> StreamTextLayer(
        byte[] pdfBytes,
        int pdfLength,
        int pageCount,
        ClusterJob job,
        CancellationToken ct,
        int[]? selected)
    {
        int next = 0;
        int textCount = 0;
        int ocrCount = 0;
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            PdfTextLayer.Thresholds thresholds = new(
                _config.TextLayerMinChars,
                _config.TextLayerMaxUnknownRatio,
                _config.TextLayerImageCoverage,
                _config.TextLayerImageMinChars);
            using MemoryStream stream = new(pdfBytes, 0, pdfLength, writable: false, publiclyVisible: true);
            using PdfSession session = PdfSession.Open(stream, leaveOpen: true);
            int limit = Math.Min(pageCount, session.PageCount);
            for (; next < limit; next++)
            {
                if (selected is not null && Array.BinarySearch(selected, next) < 0)
                    continue;
                ct.ThrowIfCancellationRequested();
                PdfPageAnalysis analysis;
                try
                {
                    analysis = session.AnalyzePage(next);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Text layer analysis failed for page {Page}; it will be OCR'd", next + 1);
                    if (job.Scheduler.AdmitPage(next))
                        ocrCount++;
                    continue;
                }

                PdfTextLayer.Decision decision = PdfTextLayer.Classify(_config.TextLayer, analysis, thresholds);
                if (!decision.Use)
                {
                    _logger.LogDebug(
                        "Text layer page {Page}/{Total} source=ocr reason={Reason} chars={Chars} unknown={Unknown} coverage={Coverage:F3}",
                        next + 1,
                        pageCount,
                        decision.Reason,
                        analysis.Text.CharacterCount,
                        analysis.Text.UnknownCharacterCount,
                        analysis.Content.ImageAreaCoverage);
                    if (job.Scheduler.AdmitPage(next))
                        ocrCount++;
                    continue;
                }

                string text = PdfTextLayer.Normalize(analysis.Text.Text);
                if (!job.Scheduler.CompleteWithoutOcr(next))
                {
                    if (job.Scheduler.AdmitPage(next))
                        ocrCount++;
                    continue;
                }

                textCount++;
                job.AcceptPrepared(new OcrPageResult
                {
                    Page = next + 1,
                    Text = text,
                    Source = PdfTextLayer.SourceTextLayer,
                });
                _logger.LogInformation(
                    "Text layer page {Page}/{Total} source=textLayer reason={Reason} chars={Chars} unknown={Unknown} textObjects={Objects} invisible={Invisible} coverage={Coverage:F3}",
                    next + 1,
                    pageCount,
                    decision.Reason,
                    PdfTextLayer.CountNonWhitespace(text),
                    analysis.Text.UnknownCharacterCount,
                    analysis.Content.TextObjectCount,
                    analysis.Content.TextObjectsAreInvisible,
                    analysis.Content.ImageAreaCoverage);
            }

            for (; next < pageCount; next++)
            {
                if (selected is not null && Array.BinarySearch(selected, next) < 0)
                    continue;
                if (job.Scheduler.AdmitPage(next))
                    ocrCount++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Text layer analysis failed; remaining pages will be OCR'd");
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Text layer analysis cancelled; remaining pages will be OCR'd");
        }
        finally
        {
            for (int i = next; i < pageCount; i++)
            {
                if (selected is not null && Array.BinarySearch(selected, i) < 0)
                    continue;
                if (job.Scheduler.AdmitPage(i))
                    ocrCount++;
            }

            job.Scheduler.SealAdmission();
            sw.Stop();
            _logger.LogInformation(
                "Text layer summary: mode={Mode} textLayer={TextLayer} ocr={Ocr} analyzeMs={Analyze:F1}",
                _config.TextLayer,
                textCount,
                ocrCount,
                sw.Elapsed.TotalMilliseconds);
        }

        return Task.FromResult(sw.Elapsed.TotalMilliseconds);
    }

    private static void PrepareRasterCapture(
        OcrCallOptions call,
        int pageCount,
        int[]? selected,
        PdfPageWindow? window)
    {
        int rasterCount = selected?.Length ?? pageCount;
        if (call.RasterPage is int overlayPage)
        {
            if (overlayPage < 1 || overlayPage > pageCount)
                throw new InvalidOperationException($"overlayPage {overlayPage} is outside this PDF (1-{pageCount}).");
            if (selected is not null && Array.BinarySearch(selected, overlayPage - 1) < 0)
            {
                throw new InvalidOperationException(
                    $"overlayPage {overlayPage} is outside the requested pages ({window?.Processed}).");
            }
        }
        else if (call.FirstPageOnly)
        {
            int first = selected is { Length: > 0 } ? selected[0] : 0;
            call.RasterPage = first + 1;
        }
        else if (call.CaptureRaster && rasterCount > OcrCallOptions.MaxViewPages)
        {
            throw new InvalidOperationException(
                $"view embeds at most {OcrCallOptions.MaxViewPages} pages; pass pages= to narrow the request.");
        }
    }

    /// <summary>
    /// Text-layer pages were not rasterized for OCR. Overlay and view still need that
    /// page image, with no line boxes.
    /// </summary>
    private async Task CaptureTextLayerRastersAsync(
        byte[] pdfBytes,
        int pdfLength,
        PdfRemoteDocument? remote,
        RenderOptions renderOptions,
        OcrPageResult?[] pages,
        int[]? selected,
        OcrCallOptions call,
        CancellationToken ct)
    {
        List<int> missing = [];
        for (int i = 0; i < pages.Length; i++)
        {
            if (selected is not null && Array.BinarySearch(selected, i) < 0)
                continue;
            if (pages[i] is not { } page)
                continue;
            if (!string.Equals(page.Source, PdfTextLayer.SourceTextLayer, StringComparison.Ordinal))
                continue;
            int pageNo = i + 1;
            if (call.RasterPage is not null && call.RasterPage != pageNo)
                continue;
            if (call.HasRaster(pageNo))
                continue;
            missing.Add(i);
        }

        if (missing.Count == 0)
            return;

        if (remote?.Session is { } session)
        {
            await remote.RenderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using IEnumerator<SKBitmap> enumerator = session.RenderPages(missing, renderOptions).GetEnumerator();
                TakeRasters(enumerator, missing, pages, call);
            }
            finally
            {
                remote.RenderGate.Release();
            }

            return;
        }

        if (pdfLength <= 0)
            return;

        using MemoryStream stream = new(pdfBytes, 0, pdfLength, writable: false, publiclyVisible: true);
        using IEnumerator<SKBitmap> images =
            Conversion.ToImages(stream, missing, leaveOpen: true, options: renderOptions).GetEnumerator();
        TakeRasters(images, missing, pages, call);
    }

    private static void TakeRasters(
        IEnumerator<SKBitmap> images,
        List<int> zeroBased,
        OcrPageResult?[] pages,
        OcrCallOptions call)
    {
        for (int i = 0; i < zeroBased.Count; i++)
        {
            if (!images.MoveNext())
                throw new InvalidOperationException("PDF render did not yield a text-layer page image.");
            using SKBitmap bitmap = images.Current;
            int index = zeroBased[i];
            OcrPageResult? page = pages[index];
            call.AddRaster(OcrRaster.FromBitmap(
                bitmap,
                index + 1,
                page?.Text ?? "",
                lines: null,
                PdfTextLayer.SourceTextLayer));
        }
    }

    private static void PlacePrepared(
        OcrPageResult[] pages,
        TextLayerPlan plan,
        LlmEntityExtractor.LlmExtractionSession? ner)
    {
        int n = Math.Min(pages.Length, plan.Prepared.Length);
        for (int i = 0; i < n; i++)
        {
            if (plan.Prepared[i] is not { } page)
                continue;
            pages[i] = page;
            ner?.Add(page);
        }
    }

    /// <summary>
    /// Pages outside the request are blank to the ordered NER buffer so a later
    /// page can form a group without waiting for a page this job will not OCR.
    /// </summary>
    private static void SeedSkippedPages(
        LlmEntityExtractor.LlmExtractionSession ner,
        int pageCount,
        int[] selected)
    {
        for (int i = 0; i < pageCount; i++)
        {
            if (Array.BinarySearch(selected, i) < 0)
                ner.Add(new OcrPageResult { Page = i + 1, Text = "" });
        }
    }

    private static void ApplyPageWindow(
        OcrResponse response,
        PdfPageWindow? window,
        PdfRemoteDocument? remote,
        int pdfByteCount)
    {
        if (window is PdfPageWindow range)
        {
            response.DocumentPages = range.DocumentPages;
            response.RequestedPages = range.Requested;
            response.ProcessedPages = range.Processed;
            response.PageCount = range.ZeroBased.Length;
            if (range.Clamped)
                response.PagesClamped = true;
        }

        if (remote is not null)
        {
            response.BytesFetched = remote.BytesFetched;
            response.RangeReads = remote.RangeFetchCount;
        }
        else
        {
            response.BytesFetched = pdfByteCount;
        }
    }

    private void StampSources(OcrResponse response, OcrPageResult?[] pages)
    {
        int text = 0;
        int ocr = 0;
        foreach (OcrPageResult? page in pages)
        {
            if (page is null)
                continue;
            if (string.Equals(page.Source, PdfTextLayer.SourceTextLayer, StringComparison.Ordinal))
                text++;
            else
                ocr++;
        }

        response.TextLayerMode = _config.TextLayer;
        response.TextLayerPageCount = text;
        response.OcrPageCount = ocr;
    }

    /// <summary>
    /// In-process raster or JPEG-encode threads. The upper bound is the page count.
    /// </summary>
    private static int InProcessRasterWorkers(int requested, int pageCount) =>
        Math.Clamp(requested, 1, Math.Max(1, pageCount));

    private Task ProduceParallelAsync(
        byte[] pdfBytes,
        int pdfLength,
        int pageCount,
        RenderOptions renderOptions,
        ChannelWriter<(int, PageImage, double)> writer,
        CancellationToken ct)
    {
        int[] pageIndices = new int[pageCount];
        for (int i = 0; i < pageCount; i++)
            pageIndices[i] = i;
        return DispatchRenderAsync(pdfBytes, pdfLength, pageIndices, renderOptions, writer, ct);
    }

    /// <summary>
    /// In-process PDFium calls share one global lock, so extra threads do not
    /// rasterize in parallel. <c>ocr.renderMode=parallel</c> renders in the
    /// process-lifetime worker pool. Each job writes one temp PDF per node and
    /// every page lease of that file reuses it (<see cref="PdfParallelOptions"/>).
    /// A worker crash drops the pool and finishes the unwritten pages in-process.
    /// Cancellation does not fall back.
    /// </summary>
    private async Task DispatchRenderAsync(
        byte[] pdfBytes,
        int pdfLength,
        int[] pageIndices,
        RenderOptions renderOptions,
        ChannelWriter<(int, PageImage, double)> writer,
        CancellationToken ct,
        bool completeWriter = true,
        string? sharedPdfPath = null)
    {
        Stopwatch wall = Stopwatch.StartNew();
        string mode = _config.IsParallelRender ? "parallel" : "inprocess";
        int workers = _config.IsParallelRender
            ? _config.RenderProcessCount
            : InProcessRasterWorkers(_rasterWorkers, pageIndices.Length);
        HashSet<int> written = new();
        try
        {
            if (_config.IsParallelRender && pageIndices.Length > 0)
            {
                try
                {
                    await ProduceWithParallelAsync(
                        pdfBytes, pdfLength, pageIndices, renderOptions, writer, written, ct, sharedPdfPath)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "Parallel PDF render failed after {Written} pages; falling back to in-process for the rest",
                        written.Count);
                    AbandonParallel();
                    mode = "parallel-fallback-inprocess";
                    int[] remaining = RemainingIndices(pageIndices, written);
                    workers = InProcessRasterWorkers(_rasterWorkers, remaining.Length);
                    if (remaining.Length > 0)
                    {
                        byte[] fallback = BytesForInProcess(pdfBytes, pdfLength, sharedPdfPath);
                        await ProduceInProcessAsync(
                            fallback, pdfLength, remaining, renderOptions, writer, ct)
                            .ConfigureAwait(false);
                    }
                }
            }
            else
            {
                byte[] fallback = BytesForInProcess(pdfBytes, pdfLength, sharedPdfPath);
                await ProduceInProcessAsync(
                    fallback, pdfLength, pageIndices, renderOptions, writer, ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            wall.Stop();
            _logger.LogInformation(
                "Raster produce mode={Mode} workers={Workers} pages={Pages} wallMs={WallMs:F1}",
                mode,
                workers,
                pageIndices.Length,
                wall.Elapsed.TotalMilliseconds);
            if (completeWriter)
                writer.TryComplete();
        }
    }

    private async Task ProduceWithParallelAsync(
        byte[] pdfBytes,
        int pdfLength,
        int[] pageIndices,
        RenderOptions renderOptions,
        ChannelWriter<(int, PageImage, double)> writer,
        HashSet<int> written,
        CancellationToken ct,
        string? sharedPdfPath = null)
    {
        // One temp file per PDF per process. The same ParallelPdfProcessor reopens that
        // path for every batch (ReuseFileStream) and keeps the parsed document
        // (RetainDocuments). leaveOpen keeps our handle. Job end calls
        // ReleaseRetainedFileAsync before deleting the file. Do not construct a new processor here.
        MappedPdf mapped = string.IsNullOrEmpty(sharedPdfPath)
            ? await RetainMappedAsync(pdfBytes, pdfLength, ct).ConfigureAwait(false)
            : await RetainSharedAsync(sharedPdfPath, pdfBytes, pdfLength, ct).ConfigureAwait(false);
        // Once per process. Later batches only read the flag; the stamp is taken only when Debug is on.
        bool timeFirstLease = false;
        long firstLease = 0;
        if (Volatile.Read(ref _firstParallelLease) == 0
            && Interlocked.CompareExchange(ref _firstParallelLease, 1, 0) == 0
            && _logger.IsEnabled(LogLevel.Debug))
        {
            timeFirstLease = true;
            firstLease = StageClock.Stamp();
        }
        try
        {
            FileStream stream = mapped.Stream
                ?? throw new InvalidOperationException("Mapped PDF was closed before render.");
            ParallelPdfProcessor processor = GetOrCreateParallel();
            Stopwatch sw = Stopwatch.StartNew();
            int idx = 0;

            async Task PublishAsync(PageImage image)
            {
                sw.Stop();
                if (idx >= pageIndices.Length)
                {
                    image.Dispose();
                    throw new InvalidOperationException(
                        $"PDFtoImage.Parallel yielded more than {pageIndices.Length} pages.");
                }

                int pageIndex = pageIndices[idx++];
                try
                {
                    image.Dpi = renderOptions.Dpi;
                    await writer.WriteAsync((pageIndex, image, sw.Elapsed.TotalMilliseconds), ct)
                        .ConfigureAwait(false);
                    written.Add(pageIndex);
                }
                catch
                {
                    image.Dispose();
                    throw;
                }

                sw.Restart();
            }

            if (UseNativeGrayPixels)
            {
                // Packed Gray8 has no Range overload. A contiguous span still renders only those pages.
                IEnumerable<int> selection = PdfPageSpan.TryContiguous(pageIndices, out int grayFirst, out int graySpan)
                    ? Enumerable.Range(grayFirst, graySpan)
                    : pageIndices;
                await foreach (PdfPixels pixels in processor.ToImagesPixelsAsync(
                    stream, selection, leaveOpen: true, options: renderOptions, cancellationToken: ct)
                    .ConfigureAwait(false))
                {
                    await PublishAsync(PageImage.FromPixels(pixels)).ConfigureAwait(false);
                }
            }
            else if (PdfPageSpan.TryContiguous(pageIndices, out int firstPage, out int pageSpan))
            {
                await foreach (SKBitmap bitmap in processor.ToImagesAsync(
                    stream,
                    pages: firstPage..(firstPage + pageSpan),
                    leaveOpen: true,
                    options: renderOptions,
                    cancellationToken: ct).ConfigureAwait(false))
                {
                    await PublishAsync(PageImage.FromBitmap(bitmap)).ConfigureAwait(false);
                }
            }
            else
            {
                await foreach (SKBitmap bitmap in processor.ToImagesAsync(
                    stream, pageIndices, leaveOpen: true, options: renderOptions, cancellationToken: ct)
                    .ConfigureAwait(false))
                {
                    await PublishAsync(PageImage.FromBitmap(bitmap)).ConfigureAwait(false);
                }
            }

            if (idx != pageIndices.Length)
            {
                throw new InvalidOperationException(
                    $"PDFtoImage.Parallel yielded {idx} pages, expected {pageIndices.Length}.");
            }
        }
        finally
        {
            if (timeFirstLease)
                StageLog.RenderFirstLease(_logger, Math.Round(StageClock.MsSince(firstLease), 1));
            await EndMappedUseAsync(mapped).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Renders an HTTP Range session. PDFium on one <see cref="PdfSession"/> is not re-entrant,
    /// so pages are produced one at a time and only the requested indices are rendered.
    /// </summary>
    private async Task RenderRemotePagesAsync(
        PdfRemoteDocument remote,
        int[] pageIndices,
        RenderOptions renderOptions,
        ChannelWriter<(int, PageImage, double)> writer,
        CancellationToken ct,
        bool completeWriter)
    {
        try
        {
            if (pageIndices.Length == 0)
                return;
            PdfSession session = remote.Session
                ?? throw new InvalidOperationException("HTTP Range PDF has no open session.");

            bool pixels = _engine is not null && !_config.IsLlmMode && !_config.IsWeChatMode;
            await remote.RenderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (pixels)
                {
                    foreach (int page in pageIndices)
                    {
                        ct.ThrowIfCancellationRequested();
                        Stopwatch sw = Stopwatch.StartNew();
                        PdfPixels rendered = session.RenderPixels(page, renderOptions);
                        sw.Stop();
                        PageImage image = PageImage.FromPixels(rendered);
                        image.Dpi = renderOptions.Dpi;
                        try
                        {
                            await writer.WriteAsync((page, image, sw.Elapsed.TotalMilliseconds), ct)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            image.Dispose();
                            throw;
                        }
                    }
                }
                else
                {
                    // RenderPages(Range) ignores RenderOptions. Keep dpi/grayscale via the options overload.
                    // Contiguous spans still render only that span (Enumerable.Range), not the other pages.
                    IEnumerable<int> selection = PdfPageSpan.TryContiguous(pageIndices, out int first, out int span)
                        ? Enumerable.Range(first, span)
                        : pageIndices;
                    using IEnumerator<SKBitmap> enumerator =
                        session.RenderPages(selection, renderOptions).GetEnumerator();
                    int idx = 0;
                    while (idx < pageIndices.Length)
                    {
                        ct.ThrowIfCancellationRequested();
                        Stopwatch sw = Stopwatch.StartNew();
                        if (!enumerator.MoveNext())
                        {
                            throw new InvalidOperationException(
                                $"PDFtoImage yielded {idx} pages, expected {pageIndices.Length}.");
                        }

                        SKBitmap bitmap = enumerator.Current;
                        sw.Stop();
                        int page = pageIndices[idx++];
                        PageImage image = PageImage.FromBitmap(bitmap);
                        try
                        {
                            image.Dpi = renderOptions.Dpi;
                            await writer.WriteAsync((page, image, sw.Elapsed.TotalMilliseconds), ct)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            image.Dispose();
                            while (enumerator.MoveNext())
                                enumerator.Current.Dispose();
                            throw;
                        }
                    }
                }
            }
            finally
            {
                remote.RenderGate.Release();
            }
        }
        finally
        {
            if (completeWriter)
                writer.TryComplete();
        }
    }

    private async Task ProduceInProcessAsync(
        byte[] pdfBytes,
        int pdfLength,
        int[] pageIndices,
        RenderOptions renderOptions,
        ChannelWriter<(int, PageImage, double)> writer,
        CancellationToken ct)
    {
        if (pageIndices.Length == 0)
            return;

        int workers = InProcessRasterWorkers(_rasterWorkers, pageIndices.Length);
        int chunk = (pageIndices.Length + workers - 1) / workers;
        Task[] tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(async () =>
            {
                int start = workerId * chunk;
                if (start >= pageIndices.Length)
                    return;
                int take = Math.Min(chunk, pageIndices.Length - start);
                int[] mine = new int[take];
                Array.Copy(pageIndices, start, mine, 0, take);

                using MemoryStream local = new(
                    pdfBytes, index: 0, count: pdfLength, writable: false, publiclyVisible: true);
                if (PdfPageSpan.TryContiguous(mine, out int first, out int span))
                {
                    using IEnumerator<SKBitmap> enumerator = Conversion.ToImages(
                        local,
                        pages: first..(first + span),
                        leaveOpen: true,
                        options: renderOptions).GetEnumerator();
                    await PublishAsync(enumerator, mine).ConfigureAwait(false);
                }
                else
                {
                    using PdfSession session = PdfSession.Open(local, leaveOpen: true);
                    using IEnumerator<SKBitmap> enumerator =
                        session.RenderPages(mine, renderOptions).GetEnumerator();
                    await PublishAsync(enumerator, mine).ConfigureAwait(false);
                }

                async Task PublishAsync(IEnumerator<SKBitmap> enumerator, int[] pages)
                {
                    int idx = 0;
                    while (idx < pages.Length)
                    {
                        ct.ThrowIfCancellationRequested();
                        Stopwatch sw = Stopwatch.StartNew();
                        if (!enumerator.MoveNext())
                        {
                            throw new InvalidOperationException(
                                $"PDFtoImage yielded {idx} pages, expected {pages.Length}.");
                        }

                        SKBitmap bitmap = enumerator.Current;
                        sw.Stop();
                        int pageIndex = pages[idx++];
                        PageImage image = PageImage.FromBitmap(bitmap);
                        try
                        {
                            image.Dpi = renderOptions.Dpi;
                            await writer.WriteAsync((pageIndex, image, sw.Elapsed.TotalMilliseconds), ct)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            image.Dispose();
                            while (enumerator.MoveNext())
                                enumerator.Current.Dispose();
                            throw;
                        }
                    }
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private ParallelPdfProcessor GetOrCreateParallel()
    {
        lock (_parallelGate)
        {
            ObjectDisposedException.ThrowIf(_parallelDisposed != 0, this);
            return _parallel ??= new ParallelPdfProcessor(
                PdfParallelOptions.CreateProcessor(_config.RenderProcessCount));
        }
    }

    private void AbandonParallel()
    {
        ParallelPdfProcessor? processor;
        lock (_parallelGate)
        {
            processor = _parallel;
            _parallel = null;
        }

        if (processor is null)
            return;
        try
        {
            processor.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Disposing failed parallel PDF renderer");
        }
    }

    /// <summary>
    /// Drop the temp PDF kept for <paramref name="pdf"/>. Called when the job or worker
    /// session that owns this buffer is finished. In-flight batches keep the file until
    /// they return it. Workers close the retained document before the file is deleted.
    /// </summary>
    public async ValueTask ReleaseMappedPdfAsync(byte[] pdf)
    {
        List<MappedPdf> closing = [];
        await _mapGate.WaitAsync().ConfigureAwait(false);
        try
        {
            for (int i = _mapped.Count - 1; i >= 0; i--)
            {
                MappedPdf mapped = _mapped[i];
                if (!ReferenceEquals(mapped.Bytes, pdf))
                    continue;
                mapped.ReleaseRequested = true;
                if (mapped.Uses == 0)
                {
                    _mapped.RemoveAt(i);
                    closing.Add(mapped);
                }
            }
        }
        finally
        {
            _mapGate.Release();
        }

        foreach (MappedPdf mapped in closing)
            await FinishMappedAsync(mapped).ConfigureAwait(false);
    }

    private async Task<MappedPdf> RetainMappedAsync(byte[] pdfBytes, int pdfLength, CancellationToken ct)
    {
        await _mapGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < _mapped.Count; i++)
            {
                MappedPdf existing = _mapped[i];
                if (!ReferenceEquals(existing.Bytes, pdfBytes) || existing.Length != pdfLength || existing.Stream is null)
                    continue;
                existing.Uses++;
                _logger.LogDebug(
                    "Parallel render reusing mapped PDF bytes={Bytes} uses={Uses}",
                    pdfLength,
                    existing.Uses);
                return existing;
            }

            string path = Path.Combine(Path.GetTempPath(), "miniocr-render-" + Guid.NewGuid().ToString("N") + ".pdf");
            FileStream? stream = null;
            try
            {
                await WritePdfTempAsync(path, pdfBytes, pdfLength, ct).ConfigureAwait(false);
                // Share.Read|Delete: the processor reopens by path, and we can unlink at job end.
                // Not DeleteOnClose: a later batch must still see the file.
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            }
            catch
            {
                if (stream is not null)
                {
                    try
                    {
                        stream.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Failed to close partial mapped PDF {Path}", path);
                    }
                }

                DeleteTempOrRetry(path);
                throw;
            }

            var created = new MappedPdf
            {
                Bytes = pdfBytes,
                Length = pdfLength,
                Path = path,
                Stream = stream,
                Uses = 1,
            };
            _mapped.Add(created);
            _logger.LogInformation("Parallel render mapped PDF once bytes={Bytes}", pdfLength);
            return created;
        }
        finally
        {
            _mapGate.Release();
        }
    }

    private async Task EndMappedUseAsync(MappedPdf mapped)
    {
        MappedPdf? closing = null;
        await _mapGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (mapped.Uses > 0)
                mapped.Uses--;
            if (mapped.Uses == 0 && mapped.ReleaseRequested && _mapped.Remove(mapped))
                closing = mapped;
        }
        finally
        {
            _mapGate.Release();
        }

        if (closing is not null)
            await FinishMappedAsync(closing).ConfigureAwait(false);
    }

    private async Task FinishMappedAsync(MappedPdf mapped)
    {
        FileStream? stream = mapped.Stream;
        string path = mapped.Path;
        mapped.Stream = null;
        mapped.Bytes = [];
        await ReleaseWorkersAsync(path).ConfigureAwait(false);
        if (stream is not null)
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Failed to close mapped PDF {Path}: {Reason}", path, ex.Message);
            }
        }

        if (mapped.DeleteOnRelease)
            DeleteTempOrRetry(path);
        else
            _logger.LogDebug("Left shared PDF for job-end delete {Path}", path);
    }

    private async Task ReleaseWorkersAsync(string path)
    {
        ParallelPdfProcessor? processor;
        lock (_parallelGate)
            processor = _parallel;
        if (processor is null)
            return;

        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
            await processor.ReleaseRetainedFileAsync(path, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Render workers did not confirm close of {Path}: {Reason}", path, ex.Message);
        }
    }

    private async Task ReleaseAllMappedAsync()
    {
        List<MappedPdf> closing = [];
        await _mapGate.WaitAsync().ConfigureAwait(false);
        try
        {
            closing.AddRange(_mapped);
            _mapped.Clear();
        }
        finally
        {
            _mapGate.Release();
        }

        foreach (MappedPdf mapped in closing)
        {
            mapped.ReleaseRequested = true;
            mapped.Uses = 0;
            await FinishMappedAsync(mapped).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _parallelDisposed, 1) != 0)
            return;

        await ReleaseAllMappedAsync().ConfigureAwait(false);

        ParallelPdfProcessor? processor;
        lock (_parallelGate)
        {
            processor = _parallel;
            _parallel = null;
        }

        if (processor is null)
            return;
        try
        {
            await processor.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose parallel PDF renderer");
        }
    }

    private static int[] RemainingIndices(int[] pageIndices, HashSet<int> written)
    {
        if (written.Count == 0)
            return pageIndices;
        int[] remaining = new int[pageIndices.Length - written.Count];
        int n = 0;
        foreach (int index in pageIndices)
        {
            if (!written.Contains(index))
                remaining[n++] = index;
        }

        if (n == remaining.Length)
            return remaining;
        return remaining[..n];
    }

    private static async Task WritePdfTempAsync(string path, byte[] pdfBytes, int pdfLength, CancellationToken ct)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 1024 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        await using FileStream output = new(path, options);
        await output.WriteAsync(pdfBytes.AsMemory(0, pdfLength), ct).ConfigureAwait(false);
    }

    private void DeleteTempOrRetry(string path)
    {
        if (TryDeleteTemp(path, out string? reason))
            return;

        _logger.LogDebug("Temporary PDF still in use {Path}: {Reason}", path, reason);
        _ = Task.Run(async () =>
        {
            int[] delaysMs = [200, 500, 1000, 2000, 5000, 10000];
            foreach (int delay in delaysMs)
            {
                await Task.Delay(delay).ConfigureAwait(false);
                if (TryDeleteTemp(path, out string? retryReason))
                    return;
                _logger.LogDebug("Temporary PDF delete retry failed {Path}: {Reason}", path, retryReason);
            }

            _logger.LogWarning("Failed to delete temporary PDF {Path}", path);
        });
    }

    private static bool TryDeleteTemp(string path, out string? reason)
    {
        try
        {
            File.Delete(path);
            reason = null;
            return true;
        }
        catch (FileNotFoundException)
        {
            reason = null;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            reason = null;
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    private void SweepExpiredRenderTemps()
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (string path in Directory.EnumerateFiles(Path.GetTempPath(), "miniocr-render-*.pdf"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) > cutoff)
                        continue;
                    if (TryDeleteTemp(path, out string? reason))
                        continue;
                    _logger.LogDebug("Expired temporary PDF remains {Path}: {Reason}", path, reason);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("Expired temporary PDF remains {Path}: {Reason}", path, ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not scan expired temporary PDFs: {Reason}", ex.Message);
        }
    }

    private static void EnsureBgra8888(SKBitmap source, out SKBitmap working, out bool owned)
    {
        if (source.ColorType == SKColorType.Bgra8888)
        {
            working = source;
            owned = false;
            return;
        }

        working = source.Copy(SKColorType.Bgra8888)
            ?? throw new InvalidOperationException("Failed to convert SKBitmap to BGRA8888.");
        owned = true;
    }

    private readonly record struct PageJpeg(int Index, int Width, int Height, byte[]? Jpeg, double RasterMs);

    /// <summary>
    /// One temp PDF shared by every parallel-render batch of the same buffer.
    /// Keyed by array reference because rented buffers return to the pool after the job.
    /// </summary>
    private sealed class MappedPdf
    {
        public byte[] Bytes = [];
        public int Length;
        public string Path = "";
        public FileStream? Stream;
        public int Uses;
        public bool ReleaseRequested;
        /// <summary>False for a shared-directory PDF. The coordinator deletes that file when the job ends.</summary>
        public bool DeleteOnRelease = true;
    }

    private static byte[] BytesForInProcess(byte[] pdfBytes, int pdfLength, string? sharedPdfPath)
    {
        if (pdfLength > 0 && pdfBytes.Length >= pdfLength)
            return pdfBytes;
        if (!string.IsNullOrEmpty(sharedPdfPath))
            return File.ReadAllBytes(sharedPdfPath);
        return pdfBytes;
    }

    /// <summary>
    /// Open a PDF that already lives in the shared directory. Does not copy it and does not delete it.
    /// </summary>
    private async Task<MappedPdf> RetainSharedAsync(string path, byte[] pdfBytes, int pdfLength, CancellationToken ct)
    {
        string full = Path.GetFullPath(path);
        await _mapGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < _mapped.Count; i++)
            {
                MappedPdf existing = _mapped[i];
                if (!string.Equals(existing.Path, full, StringComparison.Ordinal) || existing.Stream is null)
                    continue;
                existing.Uses++;
                _logger.LogDebug("Parallel render reusing shared PDF {Path} uses={Uses}", full, existing.Uses);
                return existing;
            }

            var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var created = new MappedPdf
            {
                Bytes = pdfBytes,
                Length = pdfLength,
                Path = full,
                Stream = stream,
                Uses = 1,
                DeleteOnRelease = false,
            };
            _mapped.Add(created);
            _logger.LogInformation("Parallel render opened shared PDF {Path} bytes={Bytes}", full, pdfLength);
            return created;
        }
        finally
        {
            _mapGate.Release();
        }
    }

    /// <summary>Close retained renderers for a shared PDF without deleting the file.</summary>
    public async ValueTask ReleaseSharedPdfAsync(string path)
    {
        string full = Path.GetFullPath(path);
        List<MappedPdf> closing = [];
        await _mapGate.WaitAsync().ConfigureAwait(false);
        try
        {
            for (int i = _mapped.Count - 1; i >= 0; i--)
            {
                MappedPdf mapped = _mapped[i];
                if (!string.Equals(mapped.Path, full, StringComparison.Ordinal))
                    continue;
                mapped.ReleaseRequested = true;
                if (mapped.Uses == 0)
                {
                    _mapped.RemoveAt(i);
                    closing.Add(mapped);
                }
            }
        }
        finally
        {
            _mapGate.Release();
        }

        foreach (MappedPdf mapped in closing)
            await FinishMappedAsync(mapped).ConfigureAwait(false);
    }
}
