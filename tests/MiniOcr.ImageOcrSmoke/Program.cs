using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MiniOcr;
using MiniOcr.Models;
using MiniOcr.Services;
using Sdcb.SimdPaddleOCR;
using SkiaSharp;

int failed = 0;

void AssertTrue(bool cond, string msg)
{
    if (cond)
    {
        Console.WriteLine("  PASS  " + msg);
        return;
    }

    Console.WriteLine("  FAIL  " + msg);
    failed++;
}

string RepoRoot()
{
    DirectoryInfo? dir = new(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "MiniOcr.csproj")))
            return dir.FullName;
        dir = dir.Parent;
    }

    throw new InvalidOperationException("MiniOcr.csproj not found from " + AppContext.BaseDirectory);
}

Console.WriteLine("=== image magic and limits ===");
AssertTrue(OcrInput.LooksLikeImage([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), "png magic");
AssertTrue(OcrInput.LooksLikeImage([0xFF, 0xD8, 0xFF, 0xE0]), "jpeg magic");
AssertTrue(OcrInput.LooksLikeImage("RIFF"u8.ToArray().Concat("xxxx"u8.ToArray()).Concat("WEBP"u8.ToArray()).ToArray()), "webp magic");
AssertTrue(OcrInput.LooksLikeImage("BM"u8.ToArray()), "bmp magic");
AssertTrue(OcrInput.LooksLikeImage([0x49, 0x49, 0x2A, 0x00]), "tiff little-endian magic");
AssertTrue(OcrInput.LooksLikeImage([0x4D, 0x4D, 0x00, 0x2A]), "tiff big-endian magic");
AssertTrue(!OcrInput.LooksLikeImage("%PDF-"u8.ToArray()), "pdf is not an image");
AssertTrue(OcrInput.DefinitelyPdfUrl("https://example.test/a/file.PDF?x=1"), "pdf url extension");
AssertTrue(OcrInput.DefinitelyImageUrl("https://example.test/a/page.jpeg"), "jpeg url extension");
AssertTrue(!OcrInput.DefinitelyImageUrl("https://example.test/download"), "extensionless url is not forced to image");

Console.WriteLine("=== EXIF orientation ===");
AssertOrient(SKEncodedOrigin.TopRight, (x, y, w, h) => (w - 1 - x, y));
AssertOrient(SKEncodedOrigin.BottomRight, (x, y, w, h) => (w - 1 - x, h - 1 - y));
AssertOrient(SKEncodedOrigin.BottomLeft, (x, y, w, h) => (x, h - 1 - y));
AssertOrient(SKEncodedOrigin.RightTop, (x, y, w, h) => (h - 1 - y, x));
AssertOrient(SKEncodedOrigin.LeftBottom, (x, y, w, h) => (y, w - 1 - x));
AssertOrient(SKEncodedOrigin.LeftTop, (x, y, w, h) => (y, x));
AssertOrient(SKEncodedOrigin.RightBottom, (x, y, w, h) => (h - 1 - y, w - 1 - x));

Console.WriteLine("=== line text matches the historical page text ===");
PaddleOcrResult synthetic = new()
{
    Lines =
    [
        Line("1234", 0.91f, 4, 8, 40, 9, 39, 30, 3, 29),
        Line(" HELLO\r", 0.5f, 4, 40, 80, 41, 79, 70, 3, 69),
    ],
    DetectedCount = 2,
    DetectorResizedWidth = 32,
    DetectorResizedHeight = 16,
};
LocalOcrText hit = OcrLines.From(synthetic);
AssertTrue(hit.Text == OcrLines.PageText(synthetic), "bbox page text matches the pre-bbox join");
AssertTrue(string.Join("\n", hit.Lines.Select(line => line.Text)).Trim() == hit.Text, "joined line text matches page text");
AssertTrue(hit.Lines[0].Box.Length == 4 && hit.Lines[0].Box[0].X == 4 && hit.Lines[0].Box[3].Y == 29, "box keeps detector quad order");
AssertTrue(Math.Abs(hit.Lines[0].Score - 0.91f) < 0.0001f, "score is RecognitionScore");

Console.WriteLine("=== verbose JSON stays without lines; bbox keeps text-layer unlabeled ===");
OcrResponse shaped = new()
{
    Ok = true,
    PageCount = 2,
    DownloadMode = "local-file",
    Dpi = 96,
    TextLayerMode = "auto",
    Pages =
    [
        new OcrPageResult { Page = 1, Text = "digital page", Source = "textLayer", Width = 0, Height = 0 },
        new OcrPageResult
        {
            Page = 2,
            Text = "1234",
            Source = "ocr",
            Width = 100,
            Height = 40,
            Lines = hit.Lines,
        },
    ],
};
string ruledJson = JsonSerializer.Serialize(OcrTextDebug.From(shaped, "local"), JsonOpts());
AssertTrue(!ruledJson.Contains("\"lines\"", StringComparison.Ordinal), "verbose without bbox has no lines");
OcrTextDebugResponse withLines = OcrTextDebug.From(shaped, "local", includeLines: true);
AssertTrue(withLines.Pages.Count == 2, "bbox lists every pipeline page");
AssertTrue(withLines.Pages[0].Source == "textLayer" && withLines.Pages[0].Lines is null, "text-layer page omits lines");
AssertTrue(withLines.Pages[1].Lines is { Count: 2 }, "ocr page keeps lines");
string bboxJson = JsonSerializer.Serialize(withLines, AppJsonContext.Relaxed.OcrTextDebugResponse);
AssertTrue(bboxJson.Contains("\"source\":\"textLayer\"", StringComparison.Ordinal), "text-layer source is kept");
AssertTrue(!bboxJson.Contains("\"page\":1,\"width\":0,\"height\":0,\"rasterizeMs\":0,\"ocrMs\":0,\"text\":\"digital page\",\"source\":\"textLayer\",\"lines\"", StringComparison.Ordinal),
    "serialized text-layer page has no lines property");
ChallengeCallbackBody plain = new()
{
    TeamId = 0,
    Key = "debug",
    Result = [ChallengeResultMapper.BuildFileResult("f1", shaped)],
};
string plainJson = JsonSerializer.Serialize(plain, AppJsonContext.Relaxed.ChallengeCallbackBody);
AssertTrue(plainJson.Contains("\"result\"", StringComparison.Ordinal) && !plainJson.Contains("\"lines\"", StringComparison.Ordinal),
    "default callback JSON has no lines");

Console.WriteLine("=== overlay stroke sits on the quad ===");
using (SKBitmap white = new(80, 40, SKColorType.Bgra8888, SKAlphaType.Opaque))
{
    using SKCanvas canvas = new(white);
    canvas.Clear(SKColors.White);
    byte[] png = OcrOverlayImage.Draw(OcrRaster.EncodePng(white), hit.Lines.Take(1).ToList());
    using SKBitmap painted = SKBitmap.Decode(png) ?? throw new InvalidOperationException("overlay png did not decode");
    AssertTrue(painted.Width == 80 && painted.Height == 40, "overlay png keeps the source size");
    AssertTrue(EdgeHasStroke(painted, hit.Lines[0]), "overlay draws the quad stroke");
}

if (failed != 0)
{
    Console.WriteLine(failed + " failure(s) before the server.");
    return 1;
}

string repo = RepoRoot();
string temp = Directory.CreateTempSubdirectory("miniocr-image-smoke").FullName;
int port = FreePort();
int imagePort = FreePort();
string pngPath = Path.Combine(temp, "digits.png");
string jpegPath = Path.Combine(temp, "digits.jpg");
byte[] pngBytes;
byte[] jpegBytes;
using (SKBitmap art = DrawLabel("1234"))
{
    pngBytes = OcrRaster.EncodePng(art);
    using SKData? jpeg = art.Encode(SKEncodedImageFormat.Jpeg, 95)
        ?? throw new InvalidOperationException("jpeg encode failed");
    jpegBytes = jpeg.ToArray();
    File.WriteAllBytes(pngPath, pngBytes);
    File.WriteAllBytes(jpegPath, jpegBytes);
    int ink = 0;
    for (int y = 0; y < art.Height; y += 2)
    {
        for (int x = 0; x < art.Width; x += 2)
        {
            if (art.GetPixel(x, y).Red < 200)
                ink++;
        }
    }

    AssertTrue(ink > 100, "label image has ink (" + ink + ")");
    using SKBitmap decoded = OcrInput.Decode(pngBytes);
    AssertTrue(decoded.Width == art.Width && decoded.Height == art.Height, "png round-trip size");
    using SKBitmap decodedJpeg = OcrInput.Decode(jpegBytes);
    AssertTrue(decodedJpeg.Width == art.Width && decodedJpeg.Height == art.Height, "jpeg round-trip size");
    TryExtraFormats(art);
}

Console.WriteLine("=== CLI one-shot ===");
string project = Path.Combine(repo, "MiniOcr.csproj");
string sample = Path.Combine(repo, "samples", "sample-multipage.pdf");
CliResult help = await RunCli(project, temp, ["--help"], 30).ConfigureAwait(false);
AssertTrue(help.ExitCode == 0, "help exits 0 (" + help.ExitCode + ")");
AssertTrue(help.Stdout.Contains("MiniOcr <file-or-url>", StringComparison.Ordinal), "help lists the one-shot command");
AssertTrue(help.Stdout.Contains("--compare", StringComparison.Ordinal), "help lists --compare");
AssertTrue(help.Stdout.Contains("--urls", StringComparison.Ordinal), "help lists the server");
AssertTrue(!help.Stdout.Contains("Now listening", StringComparison.Ordinal) &&
           !help.Stderr.Contains("Now listening", StringComparison.Ordinal), "help does not bind a port");
AssertTrue(!help.Stderr.Contains("Loading", StringComparison.Ordinal), "help does not load models");

CliResult pdfCli = await RunCli(project, temp, [sample, "--pages", "1-1", "--dpi", "72"]).ConfigureAwait(false);
AssertTrue(pdfCli.ExitCode == 0, "pdf cli exit " + pdfCli.ExitCode + " " + Tail(pdfCli.Stderr));
using (JsonDocument pdfDoc = JsonDocument.Parse(pdfCli.Stdout))
{
    JsonElement pdfPages = pdfDoc.RootElement.GetProperty("pages");
    AssertTrue(pdfPages.GetArrayLength() == 1, "cli --pages 1-1 returns one page");
    AssertTrue((pdfPages[0].GetProperty("text").GetString() ?? "").Length > 0, "cli pdf json has page text");
    AssertTrue(pdfPages[0].GetProperty("page").GetInt32() == 1, "cli page number stays 1");
    AssertTrue(!HasName(pdfDoc.RootElement, "lines"), "cli pdf json has no lines");
}
AssertTrue(pdfCli.Stderr.Contains("ChineseV6Tiny", StringComparison.Ordinal), "model log is on stderr");
AssertTrue(!pdfCli.Stdout.Contains("Loading", StringComparison.Ordinal), "stdout json has no load log");

CliResult page2 = await RunCli(project, temp, [sample, "--pages", "2", "--dpi", "72"]).ConfigureAwait(false);
AssertTrue(page2.ExitCode == 0, "cli --pages 2 exit " + page2.ExitCode + " " + Tail(page2.Stderr));
using (JsonDocument page2Doc = JsonDocument.Parse(page2.Stdout))
{
    JsonElement only = page2Doc.RootElement.GetProperty("pages")[0];
    AssertTrue(only.GetProperty("page").GetInt32() == 2, "cli --pages 2 keeps PDF page 2");
    AssertTrue(page2Doc.RootElement.GetProperty("pages").GetArrayLength() == 1, "cli --pages 2 is one page");
}

CliResult boxedCli = await RunCli(project, temp, [pngPath, "--bbox"]).ConfigureAwait(false);
AssertTrue(boxedCli.ExitCode == 0, "cli bbox exit " + boxedCli.ExitCode + " " + Tail(boxedCli.Stderr));
int cliWidth = 0;
int cliHeight = 0;
using (JsonDocument boxedDoc = JsonDocument.Parse(boxedCli.Stdout))
{
    JsonElement cliPage = boxedDoc.RootElement.GetProperty("pages")[0];
    cliWidth = cliPage.GetProperty("width").GetInt32();
    cliHeight = cliPage.GetProperty("height").GetInt32();
    string cliText = cliPage.GetProperty("text").GetString() ?? "";
    AssertTrue(cliText.Length > 0, "cli image text (" + cliText + ")");
    JsonElement cliLines = cliPage.GetProperty("lines");
    string cliJoined = string.Join("\n", cliLines.EnumerateArray().Select(line => line.GetProperty("text").GetString()));
    AssertTrue(cliJoined.Trim() == cliText, "cli joined line text matches page text");
    foreach (JsonElement line in cliLines.EnumerateArray())
    {
        foreach (JsonElement point in line.GetProperty("box").EnumerateArray())
        {
            double x = point.GetProperty("x").GetDouble();
            double y = point.GetProperty("y").GetDouble();
            AssertTrue(x >= -2 && y >= -2 && x <= cliWidth + 2 && y <= cliHeight + 2, "cli box point lies in the image");
        }
    }
}

string overlayOut = Path.Combine(temp, "cli-overlay.png");
CliResult overlayCli = await RunCli(project, temp, [pngPath, "--overlay", "--out", overlayOut]).ConfigureAwait(false);
AssertTrue(overlayCli.ExitCode == 0, "cli overlay exit " + overlayCli.ExitCode + " " + Tail(overlayCli.Stderr));
AssertTrue(File.Exists(overlayOut), "cli overlay wrote a png");
using (SKBitmap overlayPng = SKBitmap.Decode(overlayOut) ?? throw new InvalidOperationException("cli overlay is not a png"))
    AssertTrue(overlayPng.Width == cliWidth && overlayPng.Height == cliHeight, "cli overlay matches the image size");

string viewOut = Path.Combine(temp, "cli-view.html");
CliResult viewCli = await RunCli(project, temp, [pngPath, "--view", "--out", viewOut]).ConfigureAwait(false);
AssertTrue(viewCli.ExitCode == 0, "cli view exit " + viewCli.ExitCode + " " + Tail(viewCli.Stderr));
string viewHtml = File.ReadAllText(viewOut);
AssertTrue(viewHtml.Contains("data:image/png;base64,", StringComparison.Ordinal), "cli view embeds the image");
AssertTrue(viewHtml.Contains("<polygon", StringComparison.Ordinal), "cli view draws boxes");
AssertTrue(viewHtml.Contains("mouseenter", StringComparison.Ordinal), "cli view highlights on hover");

if (failed != 0)
{
    Console.WriteLine(failed + " failure(s) before the server.");
    return 1;
}

using var imageHost = Serve(imagePort, pngBytes);
using Process server = StartServer(repo, temp, port);
using HttpClient http = new() { Timeout = TimeSpan.FromMinutes(3) };
string baseUrl = "http://127.0.0.1:" + port;
try
{
    await WaitReady(http, baseUrl, server).ConfigureAwait(false);

    Console.WriteLine("=== server --urls still listens ===");
    Console.WriteLine("=== HTTP image text, bbox, overlay, view ===");
    using JsonDocument verbose = await PostJson(http, baseUrl + "/ocr?verbose=1", new OcrDebugRequest { Path = pngPath }).ConfigureAwait(false);
    string verboseText = PageText(verbose);
    AssertTrue(verboseText.Length > 0, "png verbose returns text (" + verboseText + ")");
    AssertTrue(!HasName(verbose.RootElement, "lines"), "png verbose has no lines");
    AssertTrue(verbose.RootElement.GetProperty("source").GetString() == "local-image", "png source is local-image");
    AssertTrue(verbose.RootElement.GetProperty("dpi").GetInt32() == 0, "image dpi is 0");

    using JsonDocument boxed = await PostJson(http, baseUrl + "/ocr?bbox=1", new OcrDebugRequest { Path = pngPath }).ConfigureAwait(false);
    JsonElement page = boxed.RootElement.GetProperty("pages")[0];
    int width = page.GetProperty("width").GetInt32();
    int height = page.GetProperty("height").GetInt32();
    string text = page.GetProperty("text").GetString() ?? "";
    AssertTrue(width > 0 && height > 0, "bbox page has width and height");
    AssertTrue(text.Length > 0, "bbox page text is non-empty (" + text + ")");
    JsonElement lines = page.GetProperty("lines");
    AssertTrue(lines.GetArrayLength() > 0, "bbox returns lines");
    string joined = string.Join("\n", lines.EnumerateArray().Select(line => line.GetProperty("text").GetString()));
    AssertTrue(joined.Trim() == text, "joined line text matches page text");
    foreach (JsonElement line in lines.EnumerateArray())
    {
        JsonElement box = line.GetProperty("box");
        AssertTrue(box.GetArrayLength() == 4, "line box has 4 points");
        AssertTrue(line.TryGetProperty("score", out JsonElement score) && score.GetDouble() is >= 0 and <= 1.01, "score is a probability");
        foreach (JsonElement point in box.EnumerateArray())
        {
            double x = point.GetProperty("x").GetDouble();
            double y = point.GetProperty("y").GetDouble();
            AssertTrue(x >= -2 && y >= -2 && x <= width + 2 && y <= height + 2, "box point lies in the image");
        }
    }

    using var upload = new MultipartFormDataContent();
    ByteArrayContent file = new(jpegBytes);
    file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
    upload.Add(file, "file", "digits.jpg");
    using HttpResponseMessage uploaded = await http.PostAsync(baseUrl + "/ocr/upload?verbose=1", upload).ConfigureAwait(false);
    string uploadedBody = await uploaded.Content.ReadAsStringAsync().ConfigureAwait(false);
    AssertTrue(uploaded.IsSuccessStatusCode, "jpeg upload status " + (int)uploaded.StatusCode + " " + uploadedBody);
    using JsonDocument jpegDoc = JsonDocument.Parse(uploadedBody);
    AssertTrue((jpegDoc.RootElement.GetProperty("pages")[0].GetProperty("text").GetString() ?? "").Length > 0, "jpeg upload returns text");
    AssertTrue(jpegDoc.RootElement.GetProperty("source").GetString() == "upload-image", "jpeg source is upload-image");

    using JsonDocument fromUrl = await PostJson(
        http,
        baseUrl + "/ocr?verbose=1",
        new OcrDebugRequest { Url = "http://127.0.0.1:" + imagePort + "/digits.png" }).ConfigureAwait(false);
    AssertTrue((PageText(fromUrl)).Length > 0, "url png returns text");
    AssertTrue(fromUrl.RootElement.GetProperty("source").GetString() == "http-image", "url source is http-image");

    using HttpResponseMessage overlay = await http.PostAsync(
        baseUrl + "/ocr?overlay=1",
        JsonContent(new OcrDebugRequest { Path = pngPath })).ConfigureAwait(false);
    byte[] overlayBytes = await overlay.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    AssertTrue(overlay.IsSuccessStatusCode && overlay.Content.Headers.ContentType?.MediaType == "image/png",
        "overlay status " + (int)overlay.StatusCode);
    using SKBitmap overlayBitmap = SKBitmap.Decode(overlayBytes) ?? throw new InvalidOperationException("overlay response is not a png");
    AssertTrue(overlayBitmap.Width == width && overlayBitmap.Height == height, "overlay png matches the OCR width and height");
    AssertTrue(HasStroke(overlayBitmap), "overlay png contains the drawn stroke");

    using HttpResponseMessage view = await http.PostAsync(
        baseUrl + "/ocr?view=1",
        JsonContent(new OcrDebugRequest { Path = pngPath })).ConfigureAwait(false);
    string html = await view.Content.ReadAsStringAsync().ConfigureAwait(false);
    AssertTrue(view.IsSuccessStatusCode && view.Content.Headers.ContentType?.MediaType == "text/html", "view is html");
    AssertTrue(html.Contains("data:image/png;base64,", StringComparison.Ordinal), "view embeds the page image");
    AssertTrue(html.Contains("<polygon", StringComparison.Ordinal), "view draws line boxes");
    AssertTrue(html.Contains("mouseenter", StringComparison.Ordinal), "view highlights a line on hover");
    AssertTrue(html.Contains(WebUtility.HtmlEncode(text), StringComparison.Ordinal) || html.Contains(text, StringComparison.Ordinal),
        "view shows the OCR text");
    AssertTrue(html.Contains("viewBox=\"0 0 " + width + " " + height + "\"", StringComparison.Ordinal),
        "view svg uses the image pixel space");

    Console.WriteLine("=== PDF without bbox keeps the callback shape ===");
    using JsonDocument pdf = await PostJson(http, baseUrl + "/ocr", new OcrDebugRequest { Path = sample, Dpi = 72 }).ConfigureAwait(false);
    AssertTrue(pdf.RootElement.TryGetProperty("result", out _), "pdf response has result");
    AssertTrue(pdf.RootElement.TryGetProperty("teamId", out _) && pdf.RootElement.TryGetProperty("key", out _), "pdf response has teamId and key");
    AssertTrue(!HasName(pdf.RootElement, "lines") && !HasName(pdf.RootElement, "box"), "pdf without bbox has no lines or box");

    using JsonDocument pdfBox = await PostJson(http, baseUrl + "/ocr?bbox=1&pages=1", new OcrDebugRequest { Path = sample, Dpi = 72 }).ConfigureAwait(false);
    if (pdfBox.RootElement.TryGetProperty("pages", out JsonElement pdfPages) && pdfPages.GetArrayLength() > 0)
    {
        JsonElement first = pdfPages[0];
        string source = first.GetProperty("source").GetString() ?? "";
        if (source == "textLayer")
            AssertTrue(!first.TryGetProperty("lines", out _), "text-layer pdf page omits lines");
        else
            AssertTrue(first.TryGetProperty("lines", out _), "ocr pdf page includes lines when bbox is set");
    }
    else
    {
        AssertTrue(false, "pdf bbox response has no pages: " + pdfBox.RootElement);
    }
}
finally
{
    try
    {
        if (!server.HasExited)
            server.Kill(entireProcessTree: true);
    }
    catch (Exception ex)
    {
        Console.WriteLine("server stop: " + ex.Message);
    }
}

Console.WriteLine(failed == 0 ? "ALL PASS" : failed + " FAILURE(S)");
return failed == 0 ? 0 : 1;

void AssertOrient(SKEncodedOrigin origin, Func<int, int, int, int, (int X, int Y)> map)
{
    using SKBitmap source = new(3, 2, SKColorType.Bgra8888, SKAlphaType.Opaque);
    source.SetPixel(0, 0, SKColors.Red);
    source.SetPixel(2, 1, SKColors.Blue);
    using SKBitmap oriented = OcrInput.Orient(source.Copy() ?? throw new InvalidOperationException("copy failed"), origin);
    (int rx, int ry) = map(0, 0, 3, 2);
    (int bx, int by) = map(2, 1, 3, 2);
    SKColor red = oriented.GetPixel(rx, ry);
    SKColor blue = oriented.GetPixel(bx, by);
    AssertTrue(red.Red > 200 && red.Green < 40 && red.Blue < 40, origin + " moves the red corner");
    AssertTrue(blue.Blue > 200 && blue.Red < 40, origin + " moves the blue corner");
}

static PaddleOcrLine Line(string text, float score, float x1, float y1, float x2, float y2, float x3, float y3, float x4, float y4) =>
    new()
    {
        Text = text,
        RecognitionScore = score,
        ClassificationScore = 0,
        ClassificationLabel = 0,
        AppliedRotationDegrees = 0,
        EmittedCount = (uint)text.Length,
        Box = new PaddleOcrDetectionBox(x1, y1, x2, y2, x3, y3, x4, y4, 0.2f),
    };

static SKBitmap DrawLabel(string text)
{
    // PDFtoImage's Skia has no fontconfig manager: FromFamilyName returns a
    // zero-glyph face, so load a font file. Ubuntu CI ships DejaVu Sans.
    using SKTypeface face = LoadFace();
    SKBitmap bitmap = new(960, 280, SKColorType.Bgra8888, SKAlphaType.Opaque);
    using SKCanvas canvas = new(bitmap);
    canvas.Clear(SKColors.White);
    using SKFont font = new(face, 140);
    using SKPaint paint = new() { Color = SKColors.Black, IsAntialias = true };
    canvas.DrawText(text, 64, 190, SKTextAlign.Left, font, paint);
    return bitmap;
}

static SKTypeface LoadFace()
{
    string[] paths =
    [
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
        "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
        "/usr/share/fonts/TTF/DejaVuSans.ttf",
    ];
    foreach (string path in paths)
    {
        if (!File.Exists(path))
            continue;
        SKTypeface? face = SKTypeface.FromFile(path);
        if (face is { GlyphCount: > 0 })
            return face;
        face?.Dispose();
    }

    foreach (string family in new[] { "DejaVu Sans", "Liberation Sans", "Noto Sans" })
    {
        SKTypeface? face = SKTypeface.FromFamilyName(family);
        if (face is { GlyphCount: > 0 })
            return face;
        face?.Dispose();
    }

    throw new InvalidOperationException("No font with glyphs was found for the image smoke.");
}

void TryExtraFormats(SKBitmap art)
{
    try
    {
        using SKData? webp = art.Encode(SKEncodedImageFormat.Webp, 90);
        if (webp is not null)
        {
            using SKBitmap decoded = OcrInput.Decode(webp.ToArray());
            AssertTrue(decoded.Width == art.Width && decoded.Height == art.Height, "webp decodes");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine("  SKIP  webp encode (" + ex.Message + ")");
    }

    try
    {
        using SKData? bmp = art.Encode(SKEncodedImageFormat.Bmp, 100);
        if (bmp is not null)
        {
            using SKBitmap decoded = OcrInput.Decode(bmp.ToArray());
            AssertTrue(decoded.Width == art.Width && decoded.Height == art.Height, "bmp decodes");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine("  SKIP  bmp encode (" + ex.Message + ")");
    }
}

static bool EdgeHasStroke(SKBitmap bitmap, OcrLine line)
{
    if (!OcrOverlayImage.TryQuad(line, out SKPoint a, out SKPoint b, out _, out _))
        return false;
    for (int i = 0; i <= 20; i++)
    {
        float t = i / 20f;
        int x = (int)Math.Round(a.X + (b.X - a.X) * t);
        int y = (int)Math.Round(a.Y + (b.Y - a.Y) * t);
        if (NearStroke(bitmap, x, y))
            return true;
    }

    return false;
}

static bool HasStroke(SKBitmap bitmap)
{
    int stepX = Math.Max(1, bitmap.Width / 80);
    int stepY = Math.Max(1, bitmap.Height / 40);
    for (int y = 0; y < bitmap.Height; y += stepY)
    {
        for (int x = 0; x < bitmap.Width; x += stepX)
        {
            if (IsStroke(bitmap.GetPixel(x, y)))
                return true;
        }
    }

    return false;
}

static bool NearStroke(SKBitmap bitmap, int x, int y)
{
    for (int dy = -2; dy <= 2; dy++)
    {
        for (int dx = -2; dx <= 2; dx++)
        {
            int px = x + dx;
            int py = y + dy;
            if ((uint)px >= (uint)bitmap.Width || (uint)py >= (uint)bitmap.Height)
                continue;
            if (IsStroke(bitmap.GetPixel(px, py)))
                return true;
        }
    }

    return false;
}

static bool IsStroke(SKColor color) => color.Red > 220 && color.Blue > 140 && color.Green < 80;

static JsonSerializerOptions JsonOpts() => new()
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
};

static bool HasName(JsonElement element, string name)
{
    if (element.ValueKind == JsonValueKind.Object)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (property.NameEquals(name) || HasName(property.Value, name))
                return true;
        }
    }
    else if (element.ValueKind == JsonValueKind.Array)
    {
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (HasName(item, name))
                return true;
        }
    }

    return false;
}

static string PageText(JsonDocument doc)
{
    if (!doc.RootElement.TryGetProperty("pages", out JsonElement pages) || pages.GetArrayLength() == 0)
        return "";
    return pages[0].GetProperty("text").GetString() ?? "";
}

static int FreePort()
{
    System.Net.Sockets.TcpListener listener = new(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static async Task<CliResult> RunCli(string project, string temp, IReadOnlyList<string> args, int timeoutSeconds = 180)
{
    ProcessStartInfo info = new()
    {
        FileName = "dotnet",
        WorkingDirectory = temp,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    info.ArgumentList.Add("run");
    info.ArgumentList.Add("-c");
    info.ArgumentList.Add("Release");
    info.ArgumentList.Add("--no-build");
    info.ArgumentList.Add("--project");
    info.ArgumentList.Add(project);
    info.ArgumentList.Add("--");
    foreach (string arg in args)
        info.ArgumentList.Add(arg);
    info.Environment["MINIOCR_CONFIG_PATH"] = Path.Combine(temp, "cli-config.json");
    info.Environment["MINIOCR_OCR_TRACE"] = "0";
    info.Environment["MINIOCR_ENGINES"] = "1";
    info.Environment["MINIOCR_RENDER_MODE"] = "inprocess";
    info.Environment["MINIOCR_OCR_BACKEND"] = "cpu";
    info.Environment["DOTNET_NOLOGO"] = "1";
    using Process process = new() { StartInfo = info };
    process.Start();
    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
    using CancellationTokenSource cts = new(TimeSpan.FromSeconds(timeoutSeconds));
    try
    {
        await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("cli stop: " + ex.Message);
        }

        return new CliResult(-1, "", "timeout");
    }

    return new CliResult(process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
}

static string Tail(string text)
{
    if (text.Length <= 400)
        return text.Replace('\n', ' ');
    return text[^400..].Replace('\n', ' ');
}

static Process StartServer(string repo, string temp, int port)
{
    ProcessStartInfo info = new()
    {
        FileName = "dotnet",
        Arguments = "run -c Release --no-build --project \"" + Path.Combine(repo, "MiniOcr.csproj") + "\" -- --urls http://127.0.0.1:" + port,
        WorkingDirectory = temp,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    info.Environment["MINIOCR_CONFIG_PATH"] = Path.Combine(temp, "config.json");
    info.Environment["MINIOCR_OCR_TRACE"] = "0";
    info.Environment["MINIOCR_ENGINES"] = "1";
    info.Environment["MINIOCR_RENDER_MODE"] = "inprocess";
    info.Environment["MINIOCR_OCR_BACKEND"] = "cpu";
    info.Environment["DOTNET_NOLOGO"] = "1";
    Process process = new() { StartInfo = info };
    process.OutputDataReceived += (_, e) =>
    {
        if (e.Data is not null)
            Console.WriteLine("[server] " + e.Data);
    };
    process.ErrorDataReceived += (_, e) =>
    {
        if (e.Data is not null)
            Console.Error.WriteLine("[server] " + e.Data);
    };
    process.Start();
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    return process;
}

static async Task WaitReady(HttpClient http, string baseUrl, Process server)
{
    using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
    while (!cts.IsCancellationRequested)
    {
        if (server.HasExited)
            throw new InvalidOperationException("MiniOcr exited before /health (" + server.ExitCode + ").");
        try
        {
            using HttpResponseMessage health = await http.GetAsync(baseUrl + "/health", cts.Token).ConfigureAwait(false);
            if (health.IsSuccessStatusCode)
                return;
        }
        catch (HttpRequestException)
        {
        }

        await Task.Delay(500, cts.Token).ConfigureAwait(false);
    }

    throw new TimeoutException("MiniOcr did not become ready.");
}

static async Task<JsonDocument> PostJson(HttpClient http, string url, OcrDebugRequest body)
{
    using HttpResponseMessage response = await http.PostAsync(url, JsonContent(body)).ConfigureAwait(false);
    string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    if (!response.IsSuccessStatusCode)
        throw new InvalidOperationException((int)response.StatusCode + " " + url + " " + text);
    return JsonDocument.Parse(text);
}

static StringContent JsonContent(OcrDebugRequest body)
{
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, AppJsonContext.Relaxed.OcrDebugRequest);
    return new StringContent(Encoding.UTF8.GetString(json), Encoding.UTF8, "application/json");
}

static HttpListener Serve(int port, byte[] png)
{
    HttpListener listener = new();
    listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
    listener.Start();
    _ = Task.Run(async () =>
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            ctx.Response.ContentType = "image/png";
            ctx.Response.ContentLength64 = png.Length;
            await ctx.Response.OutputStream.WriteAsync(png).ConfigureAwait(false);
            ctx.Response.Close();
        }
    });
    return listener;
}

readonly record struct CliResult(int ExitCode, string Stdout, string Stderr);
