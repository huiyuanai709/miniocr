using System.Globalization;
using System.Net;
using System.Text;
using MiniOcr.Models;
using PDFtoImage;
using Sdcb.SimdPaddleOCR;
using SkiaSharp;

namespace MiniOcr.Services;

/// <summary>How one <c>/ocr</c> response should be shaped. Default is the competition callback.</summary>
internal readonly record struct OcrPresentation(bool Verbose, bool Bbox, bool Overlay, bool View, int? OverlayPage)
{
    public bool WantsGeometry => Bbox || Overlay || View;

    public OcrCallOptions? ToCall()
    {
        if (!WantsGeometry)
            return null;
        return new OcrCallOptions
        {
            CaptureLines = true,
            CaptureRaster = Overlay || View,
            RasterPage = View ? null : OverlayPage,
            FirstPageOnly = Overlay && !View && OverlayPage is null,
        };
    }

    public static OcrPresentation Read(HttpRequest request, OcrDebugRequest? body, IFormCollection? form)
    {
        bool bbox = Flag(request, "bbox", body?.Bbox, FormValue(form, "bbox"));
        bool overlay = Flag(request, "overlay", body?.Overlay, FormValue(form, "overlay"));
        bool view = Flag(request, "view", body?.View, FormValue(form, "view"));
        int? overlayPage = ReadOverlayPage(request, body?.OverlayPage, FormValue(form, "overlayPage"));
        return new OcrPresentation(WantsVerbose(request), bbox, overlay, view, overlayPage);
    }

    public static string LocalOnlyMessage(string mode) =>
        "bbox, overlay, and view require ocr.mode=local. wechat and llm do not return Paddle line boxes. " +
        "This process is ocr.mode=" + mode + ".";

    public static string ImageLocalOnlyMessage(string mode) =>
        "Image input uses the local Paddle engine. This process is ocr.mode=" + mode + ".";

    private static bool WantsVerbose(HttpRequest request) =>
        request.Query.ContainsKey("verbose") || request.Query.ContainsKey("text");

    private static bool Flag(HttpRequest request, string name, bool? body, string? form)
    {
        if (body == true)
            return true;
        if (form is not null && OcrFlagJsonConverter.IsTruthy(form))
            return true;
        if (!request.Query.TryGetValue(name, out Microsoft.Extensions.Primitives.StringValues value))
            return false;
        return OcrFlagJsonConverter.IsTruthy(value.FirstOrDefault());
    }

    private static string? FormValue(IFormCollection? form, string name)
    {
        if (form is null || !form.TryGetValue(name, out Microsoft.Extensions.Primitives.StringValues value))
            return null;
        return value.FirstOrDefault();
    }

    private static int? ReadOverlayPage(HttpRequest request, int? body, string? form)
    {
        if (body is int fromBody)
            return CheckPage(fromBody);
        if (!string.IsNullOrWhiteSpace(form))
            return ParsePage(form);
        if (!request.Query.TryGetValue("overlayPage", out Microsoft.Extensions.Primitives.StringValues query))
            return null;
        string? raw = query.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("overlayPage must be a 1-based page number.");
        return ParsePage(raw);
    }

    private static int ParsePage(string raw)
    {
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int page))
            throw new ArgumentException("overlayPage must be a 1-based page number.");
        return CheckPage(page);
    }

    private static int CheckPage(int page)
    {
        if (page < 1)
            throw new ArgumentException("overlayPage starts at 1.");
        return page;
    }
}

/// <summary>Per-request capture of line quads and, for overlay or view, the page PNG that was OCR'd.</summary>
internal sealed class OcrCallOptions
{
    public const int MaxViewPages = 12;

    public bool CaptureLines { get; init; }
    public bool CaptureRaster { get; init; }
    public int? RasterPage { get; set; }
    public bool FirstPageOnly { get; init; }
    private readonly object _gate = new();
    private readonly List<OcrRasterPage> _rasters = [];

    public IReadOnlyList<OcrRasterPage> Rasters
    {
        get
        {
            lock (_gate)
                return _rasters.ToArray();
        }
    }

    public void AddRaster(OcrRasterPage page)
    {
        lock (_gate)
        {
            for (int i = 0; i < _rasters.Count; i++)
            {
                if (_rasters[i].Page == page.Page)
                    return;
            }

            _rasters.Add(page);
        }
    }

    public bool HasRaster(int page)
    {
        lock (_gate)
        {
            foreach (OcrRasterPage raster in _rasters)
            {
                if (raster.Page == page)
                    return true;
            }
        }

        return false;
    }
}

internal sealed class OcrRasterPage
{
    public int Page { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Png { get; init; } = [];
    public string Text { get; init; } = "";
    public string Source { get; init; } = "ocr";
    public List<OcrLine>? Lines { get; init; }
}

internal readonly record struct LocalOcrText(string Text, List<OcrLine> Lines);

internal static class OcrLines
{
    public static LocalOcrText From(PaddleOcrResult result)
    {
        PaddleOcrLine[] source = result.Lines ?? [];
        List<OcrLine> lines = new(source.Length);
        foreach (PaddleOcrLine line in source)
        {
            PaddleOcrDetectionBox box = line.Box;
            lines.Add(new OcrLine
            {
                Text = (line.Text ?? "").Replace("\r", ""),
                Score = line.RecognitionScore,
                Box =
                [
                    new OcrPoint { X = box.X1, Y = box.Y1 },
                    new OcrPoint { X = box.X2, Y = box.Y2 },
                    new OcrPoint { X = box.X3, Y = box.Y3 },
                    new OcrPoint { X = box.X4, Y = box.Y4 },
                ],
            });
        }

        string joined = string.Join("\n", lines.ConvertAll(line => line.Text));
        return new LocalOcrText(joined.Trim(), lines);
    }

    /// <summary>Same page text the local engine returned before bbox existed.</summary>
    public static string PageText(PaddleOcrResult result) =>
        (result.Text ?? "").Replace("\r", "").Trim();
}

internal static class OcrRaster
{
    public static OcrRasterPage FromPage(
        PageImage image,
        int page,
        string text,
        List<OcrLine>? lines,
        string source)
    {
        using SKBitmap bitmap = Copy(image);
        return new OcrRasterPage
        {
            Page = page,
            Width = bitmap.Width,
            Height = bitmap.Height,
            Png = EncodePng(bitmap),
            Text = text,
            Source = source,
            Lines = lines,
        };
    }

    public static OcrRasterPage FromBitmap(
        SKBitmap bitmap,
        int page,
        string text,
        List<OcrLine>? lines,
        string source)
    {
        return new OcrRasterPage
        {
            Page = page,
            Width = bitmap.Width,
            Height = bitmap.Height,
            Png = EncodePng(bitmap),
            Text = text,
            Source = source,
            Lines = lines,
        };
    }

    public static byte[] EncodePng(SKBitmap bitmap)
    {
        using SKData? data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        if (data is null)
            throw new InvalidOperationException("Failed to encode a page PNG.");
        return data.ToArray();
    }

    public static SKBitmap Copy(PageImage image)
    {
        if (image.Pixels is { } pixels)
            return CopyPixels(pixels);
        SKBitmap src = image.RequireBitmap();
        return src.Copy() ?? throw new InvalidOperationException("Failed to copy the page bitmap.");
    }

    private static SKBitmap CopyPixels(PdfPixels pixels)
    {
        SKImageInfo info = new(pixels.Width, pixels.Height, pixels.ColorType, pixels.AlphaType);
        SKBitmap bitmap = new(info);
        IntPtr ptr = bitmap.GetPixels();
        if (ptr == IntPtr.Zero)
        {
            bitmap.Dispose();
            throw new InvalidOperationException("Page bitmap has no pixels.");
        }

        int srcStride = pixels.RowBytes;
        int dstStride = bitmap.RowBytes;
        int widthBytes = Math.Min(srcStride, dstStride);
        ReadOnlySpan<byte> src = pixels.Pixels.Span;
        unsafe
        {
            byte* dst = (byte*)ptr;
            for (int y = 0; y < bitmap.Height; y++)
                src.Slice(y * srcStride, widthBytes).CopyTo(new Span<byte>(dst + (y * dstStride), widthBytes));
        }

        return bitmap;
    }
}

internal static class OcrOverlayImage
{
    public static readonly SKColor Stroke = new(255, 0, 180);

    public static byte[] Draw(OcrRasterPage page) => Draw(page.Png, page.Lines);

    public static byte[] Draw(byte[] sourcePng, IReadOnlyList<OcrLine>? lines)
    {
        using SKBitmap source = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidOperationException("Failed to decode the page image for overlay.");
        using SKBitmap painted = Draw(source, lines);
        return OcrRaster.EncodePng(painted);
    }

    public static SKBitmap Draw(SKBitmap source, IReadOnlyList<OcrLine>? lines)
    {
        SKBitmap dest = new(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using SKCanvas canvas = new(dest);
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        if (lines is null || lines.Count == 0)
            return dest;

        using SKPaint stroke = new()
        {
            Style = SKPaintStyle.Stroke,
            Color = Stroke,
            StrokeWidth = 3,
            IsAntialias = false,
            StrokeJoin = SKStrokeJoin.Miter,
        };
        using SKPaint labelPaint = new() { Color = Stroke, IsAntialias = false };
        using SKFont font = new(SKTypeface.CreateDefault(), 16);
        for (int i = 0; i < lines.Count; i++)
        {
            if (!TryQuad(lines[i], out SKPoint p0, out SKPoint p1, out SKPoint p2, out SKPoint p3))
                continue;
            using SKPathBuilder builder = new();
            builder.MoveTo(p0);
            builder.LineTo(p1);
            builder.LineTo(p2);
            builder.LineTo(p3);
            builder.Close();
            using SKPath path = builder.Detach();
            canvas.DrawPath(path, stroke);
            float labelX = Math.Clamp(p0.X, 0, Math.Max(0, dest.Width - 8));
            float labelY = Math.Clamp(p0.Y - 4, 14, Math.Max(14, dest.Height - 1));
            canvas.DrawText((i + 1).ToString(CultureInfo.InvariantCulture), labelX, labelY, SKTextAlign.Left, font, labelPaint);
        }

        return dest;
    }

    public static bool TryQuad(OcrLine line, out SKPoint p0, out SKPoint p1, out SKPoint p2, out SKPoint p3)
    {
        p0 = p1 = p2 = p3 = default;
        if (line.Box is not { Length: 4 })
            return false;
        if (!Finite(line.Box[0]) || !Finite(line.Box[1]) || !Finite(line.Box[2]) || !Finite(line.Box[3]))
            return false;
        p0 = new SKPoint(line.Box[0].X, line.Box[0].Y);
        p1 = new SKPoint(line.Box[1].X, line.Box[1].Y);
        p2 = new SKPoint(line.Box[2].X, line.Box[2].Y);
        p3 = new SKPoint(line.Box[3].X, line.Box[3].Y);
        return true;
    }

    private static bool Finite(OcrPoint point) =>
        float.IsFinite(point.X) && float.IsFinite(point.Y);
}

/// <summary>One static HTML page: the source image, SVG quads in the same pixel space, and the line text.</summary>
internal static class OcrCompareView
{
    public static string Html(IReadOnlyList<OcrRasterPage> pages)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("No page image is available for view.");

        OcrRasterPage[] ordered = pages.OrderBy(page => page.Page).ToArray();
        StringBuilder html = new(ordered.Sum(page => page.Png.Length) + 4096);
        html.Append("""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>图片到 OCR 对照</title>
            <style>
            body { margin: 16px; font: 15px/1.45 sans-serif; color: #1c1c1c; background: #f6f6f4; }
            h1 { font-size: 20px; margin: 0 0 8px; }
            .note { color: #555; margin: 0 0 16px; }
            section.page { display: flex; gap: 16px; align-items: flex-start; margin: 0 0 28px; flex-wrap: wrap; }
            .stage { position: relative; display: inline-block; max-width: 100%; background: #fff; }
            .stage img { display: block; max-width: 100%; height: auto; }
            .stage svg { position: absolute; left: 0; top: 0; width: 100%; height: 100%; }
            polygon { fill: rgba(18, 100, 214, 0.16); stroke: #1264d6; stroke-width: 2; vector-effect: non-scaling-stroke; cursor: pointer; }
            polygon.on, li.on { outline: none; }
            polygon.on { fill: rgba(255, 0, 180, 0.35); stroke: #ff00b4; }
            ol { list-style: none; padding: 0; margin: 0; max-width: 420px; background: #fff; }
            li { padding: 6px 8px; cursor: pointer; border-bottom: 1px solid #eee; }
            li.on { background: #ffe6f6; }
            .score { color: #666; font-size: 12px; margin-left: 8px; }
            </style>
            </head>
            <body>
            <h1>图片到 OCR 对照</h1>
            <p class="note">Boxes use the same raster pixel coordinates as the image. Hover or click a line to highlight its box.</p>
            """);

        foreach (OcrRasterPage page in ordered)
            AppendPage(html, page);

        html.Append("""
            <script>
            (function () {
              document.querySelectorAll('section.page').forEach(function (page) {
                var items = page.querySelectorAll('[data-i]');
                function mark(id) {
                  items.forEach(function (el) {
                    el.classList.toggle('on', el.getAttribute('data-i') === id);
                  });
                }
                items.forEach(function (el) {
                  el.addEventListener('mouseenter', function () { mark(el.getAttribute('data-i')); });
                  el.addEventListener('click', function () { mark(el.getAttribute('data-i')); });
                });
              });
            })();
            </script>
            </body>
            </html>
            """);
        return html.ToString();
    }

    public static OcrRasterPage SelectOverlay(IReadOnlyList<OcrRasterPage> pages, int? overlayPage)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("No page image is available for overlay.");
        if (overlayPage is int wanted)
        {
            foreach (OcrRasterPage page in pages)
            {
                if (page.Page == wanted)
                    return page;
            }

            throw new InvalidOperationException($"overlayPage {wanted} was not rendered.");
        }

        OcrRasterPage best = pages[0];
        foreach (OcrRasterPage page in pages)
        {
            if (page.Page < best.Page)
                best = page;
        }

        return best;
    }

    private static void AppendPage(StringBuilder html, OcrRasterPage page)
    {
        html.Append("<section class=\"page\">");
        html.Append("<div>");
        html.Append("<p class=\"note\">page ");
        html.Append(page.Page.ToString(CultureInfo.InvariantCulture));
        html.Append(" · ");
        html.Append(page.Width.ToString(CultureInfo.InvariantCulture));
        html.Append('×');
        html.Append(page.Height.ToString(CultureInfo.InvariantCulture));
        html.Append(" · ");
        html.Append(WebUtility.HtmlEncode(page.Source));
        html.Append("</p><div class=\"stage\">");
        html.Append("<img width=\"");
        html.Append(page.Width.ToString(CultureInfo.InvariantCulture));
        html.Append("\" height=\"");
        html.Append(page.Height.ToString(CultureInfo.InvariantCulture));
        html.Append("\" alt=\"page ");
        html.Append(page.Page.ToString(CultureInfo.InvariantCulture));
        html.Append("\" src=\"data:image/png;base64,");
        html.Append(Convert.ToBase64String(page.Png));
        html.Append("\">");
        html.Append("<svg viewBox=\"0 0 ");
        html.Append(page.Width.ToString(CultureInfo.InvariantCulture));
        html.Append(' ');
        html.Append(page.Height.ToString(CultureInfo.InvariantCulture));
        html.Append("\" preserveAspectRatio=\"none\">");
        IReadOnlyList<OcrLine> lines = page.Lines ?? [];
        for (int i = 0; i < lines.Count; i++)
        {
            if (!OcrOverlayImage.TryQuad(lines[i], out SKPoint p0, out SKPoint p1, out SKPoint p2, out SKPoint p3))
                continue;
            html.Append("<polygon data-i=\"");
            html.Append(i.ToString(CultureInfo.InvariantCulture));
            html.Append("\" points=\"");
            AppendPoint(html, p0);
            html.Append(' ');
            AppendPoint(html, p1);
            html.Append(' ');
            AppendPoint(html, p2);
            html.Append(' ');
            AppendPoint(html, p3);
            html.Append("\"></polygon>");
        }

        html.Append("</svg></div></div><div>");
        if (string.Equals(page.Source, PdfTextLayer.SourceTextLayer, StringComparison.Ordinal))
        {
            html.Append("<p class=\"note\">source: textLayer. This page used the PDF text layer, so there are no OCR line boxes.</p>");
        }

        html.Append("<ol>");
        for (int i = 0; i < lines.Count; i++)
        {
            html.Append("<li data-i=\"");
            html.Append(i.ToString(CultureInfo.InvariantCulture));
            html.Append("\">");
            html.Append(WebUtility.HtmlEncode(lines[i].Text));
            html.Append("<span class=\"score\">");
            html.Append(lines[i].Score.ToString("0.000", CultureInfo.InvariantCulture));
            html.Append("</span></li>");
        }

        if (lines.Count == 0 && !string.Equals(page.Source, PdfTextLayer.SourceTextLayer, StringComparison.Ordinal))
            html.Append("<li>").Append(WebUtility.HtmlEncode(page.Text)).Append("</li>");
        html.Append("</ol></div></section>");
    }

    private static void AppendPoint(StringBuilder html, SKPoint point)
    {
        html.Append(point.X.ToString("0.###", CultureInfo.InvariantCulture));
        html.Append(',');
        html.Append(point.Y.ToString("0.###", CultureInfo.InvariantCulture));
    }
}
