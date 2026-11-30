using SkiaSharp;

namespace MiniOcr.Services;

/// <summary>
/// PDF or raster bytes for <c>POST /ocr</c> and <c>POST /ocr/upload</c>.
/// An image is one page. PDF limits stay 300 MB; a raster file is capped at 50 MB
/// and the decoded bitmap at 8192 px on a side and 40 million pixels (the local engine cap).
/// </summary>
public static class OcrInput
{
    public const int ImageMaxBytes = 50 * 1024 * 1024;
    public const int MaxEdge = 8192;
    public const long MaxPixels = 40_000_000;

    public readonly record struct Loaded(bool IsImage, byte[] Bytes);

    public static bool DefinitelyPdfUrl(string url) =>
        ExtensionIs(url, ".pdf");

    public static bool DefinitelyImageUrl(string url) =>
        ExtensionIs(url, ".png") ||
        ExtensionIs(url, ".jpg") ||
        ExtensionIs(url, ".jpeg") ||
        ExtensionIs(url, ".webp") ||
        ExtensionIs(url, ".bmp") ||
        ExtensionIs(url, ".tif") ||
        ExtensionIs(url, ".tiff");

    public static bool IsPdfMedia(string? mediaType) =>
        string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase);

    public static bool IsImageMedia(string? mediaType)
    {
        if (string.IsNullOrEmpty(mediaType))
            return false;
        return mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/jpg", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/webp", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/bmp", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/x-ms-bmp", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/x-bmp", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/tiff", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("image/tif", StringComparison.OrdinalIgnoreCase);
    }

    public static bool LooksLikeImage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return true;
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return true;
        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return true;
        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            return true;
        if (bytes.Length >= 4 &&
            ((bytes[0] == (byte)'I' && bytes[1] == (byte)'I' && bytes[2] == 0x2A && bytes[3] == 0x00) ||
             (bytes[0] == (byte)'M' && bytes[1] == (byte)'M' && bytes[2] == 0x00 && bytes[3] == 0x2A)))
            return true;
        return false;
    }

    public static Loaded ReadPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path is empty.", nameof(path));

        string full = Path.GetFullPath(path);
        string openPath = LocalPdfFile.ToExtendedPath(full, OperatingSystem.IsWindows());
        if (!File.Exists(openPath))
            throw new FileNotFoundException("File not found: " + full, full);

        using FileStream stream = new(
            openPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 1,
            FileOptions.SequentialScan);
        long length = stream.Length;
        if (length <= 0)
            throw new InvalidOperationException("File is empty: " + full);
        if (length > int.MaxValue)
            throw new InvalidOperationException("File is too large: " + full);

        Span<byte> head = stackalloc byte[16];
        int got = stream.Read(head);
        bool pdf = LocalPdfFile.LooksLikePdf(head[..got]);
        bool image = LooksLikeImage(head[..got]);
        if (!pdf && !image)
            throw new InvalidOperationException(
                "File is not a PDF or a supported image (png, jpeg, webp, bmp, tiff): " + full);

        int max = pdf ? LocalPdfFile.MaxBytes : ImageMaxBytes;
        if (length > max)
            throw new InvalidOperationException(LimitMessage(pdf, length));

        byte[] bytes = new byte[(int)length];
        head[..got].CopyTo(bytes);
        int read = got;
        while (read < bytes.Length)
        {
            int n = stream.Read(bytes, read, bytes.Length - read);
            if (n <= 0)
                break;
            read += n;
        }

        if (read != bytes.Length)
            throw new IOException($"Read short: {read} of {bytes.Length} bytes from {full}");
        return new Loaded(image && !pdf, bytes);
    }

    public static async Task<Loaded> ReadUploadAsync(Stream stream, long declaredLength, CancellationToken ct)
    {
        byte[] head = new byte[16];
        int got = 0;
        while (got < head.Length)
        {
            int n = await stream.ReadAsync(head.AsMemory(got, head.Length - got), ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            got += n;
        }

        if (got <= 0)
            throw new InvalidOperationException("Upload is empty.");

        bool pdf = LocalPdfFile.LooksLikePdf(head.AsSpan(0, got));
        bool image = LooksLikeImage(head.AsSpan(0, got));
        if (!pdf && !image)
            throw new InvalidOperationException(
                "Upload is not a PDF (missing %PDF header) or a supported image (png, jpeg, webp, bmp, tiff).");

        int max = pdf ? LocalPdfFile.MaxBytes : ImageMaxBytes;
        if (declaredLength > max)
            throw new InvalidOperationException(LimitMessage(pdf, declaredLength));

        using MemoryStream mem = new();
        mem.Write(head, 0, got);
        byte[] chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
                if (n <= 0)
                    break;
                if (mem.Length + n > max)
                    throw new InvalidOperationException(LimitMessage(pdf, mem.Length + n));
                mem.Write(chunk, 0, n);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
        }

        return new Loaded(image && !pdf, mem.ToArray());
    }

    /// <summary>
    /// Decodes png, jpeg, webp, bmp, or the first TIFF frame.
    /// Gray8 stays Gray8. Other images are BGRA, alpha flattened onto white.
    /// EXIF orientation is applied, so <see cref="SKBitmap.Width"/> matches the pixels that will be OCR'd.
    /// <paramref name="dpi"/> is not used: an image is not rescaled.
    /// </summary>
    public static SKBitmap Decode(byte[] bytes)
    {
        if (bytes.Length > ImageMaxBytes)
            throw new InvalidOperationException(LimitMessage(pdf: false, bytes.Length));

        using SKData data = SKData.CreateCopy(bytes);
        using SKCodec codec = SKCodec.Create(data)
            ?? throw new InvalidOperationException(
                "Could not decode image. Supported: png, jpeg, webp, bmp, tiff.");

        SKEncodedOrigin origin = codec.EncodedOrigin;
        SKColorType preferred = codec.Info.ColorType == SKColorType.Gray8
            ? SKColorType.Gray8
            : SKColorType.Bgra8888;
        SKBitmap? bitmap = TryDecode(codec, preferred);
        if (bitmap is null && preferred != SKColorType.Bgra8888)
            bitmap = TryDecode(codec, SKColorType.Bgra8888);
        if (bitmap is null)
            throw new InvalidOperationException(
                "Could not decode image. Supported: png, jpeg, webp, bmp, tiff.");

        try
        {
            bitmap = Orient(bitmap, origin);
            bitmap = Flatten(bitmap);
            if (bitmap.Width <= 0 || bitmap.Height <= 0)
                throw new InvalidOperationException("Decoded image has no pixels.");
            if (bitmap.Width > MaxEdge || bitmap.Height > MaxEdge ||
                (long)bitmap.Width * bitmap.Height > MaxPixels)
            {
                throw new InvalidOperationException(
                    $"Decoded image is {bitmap.Width}x{bitmap.Height}; max edge is {MaxEdge} and max pixels are {MaxPixels}.");
            }

            SKBitmap kept = bitmap;
            bitmap = null;
            return kept;
        }
        finally
        {
            bitmap?.Dispose();
        }
    }

    public static string LimitMessage(bool pdf, long length) =>
        pdf
            ? $"PDF is {length} bytes; max supported is {LocalPdfFile.MaxBytes}."
            : $"Image is {length} bytes; max supported is {ImageMaxBytes}.";

    public static bool IsImageDownloadMode(string? mode) =>
        mode is "local-image" or "upload-image" or "http-image";

    private static bool ExtensionIs(string url, string extension)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return false;
        return uri.AbsolutePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    private static SKBitmap? TryDecode(SKCodec codec, SKColorType color)
    {
        SKAlphaType alpha = color == SKColorType.Gray8 ? SKAlphaType.Opaque : SKAlphaType.Premul;
        SKImageInfo info = new(codec.Info.Width, codec.Info.Height, color, alpha);
        if (info.Width <= 0 || info.Height <= 0)
            return null;
        SKBitmap bitmap = new(info);
        SKCodecResult result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is SKCodecResult.Success or SKCodecResult.IncompleteInput)
            return bitmap;
        bitmap.Dispose();
        return null;
    }

    /// <summary>EXIF orientation. <see cref="SKEncodedOrigin.TopLeft"/> returns the same instance.</summary>
    public static SKBitmap Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
            return bitmap;

        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int width = swap ? bitmap.Height : bitmap.Width;
        int height = swap ? bitmap.Width : bitmap.Height;
        SKAlphaType alpha = bitmap.AlphaType == SKAlphaType.Unknown ? SKAlphaType.Premul : bitmap.AlphaType;
        SKBitmap dest = new(width, height, bitmap.ColorType, alpha);
        using (SKCanvas canvas = new(dest))
        {
            if (bitmap.ColorType == SKColorType.Gray8)
                canvas.Clear(SKColors.White);
            else
                canvas.Clear(SKColors.Transparent);
            ApplyOrigin(canvas, origin, bitmap.Width, bitmap.Height);
            canvas.DrawBitmap(bitmap, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        }

        bitmap.Dispose();
        return dest;
    }

    private static void ApplyOrigin(SKCanvas canvas, SKEncodedOrigin origin, int oldW, int oldH)
    {
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(oldW, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(oldW, oldH);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, oldH);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                // Transpose: (x, y) -> (y, x). RightTop, then a horizontal flip of the result.
                canvas.Translate(oldH, 0);
                canvas.Scale(-1, 1);
                canvas.Translate(oldH, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(oldH, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                // (x, y) -> (h - 1 - y, w - 1 - x). RightTop, then a vertical flip of the result.
                canvas.Translate(0, oldW);
                canvas.Scale(1, -1);
                canvas.Translate(oldH, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, oldW);
                canvas.RotateDegrees(270);
                break;
            default:
                break;
        }
    }

    private static SKBitmap Flatten(SKBitmap bitmap)
    {
        if (bitmap.ColorType == SKColorType.Gray8 || bitmap.AlphaType == SKAlphaType.Opaque)
            return bitmap;

        SKBitmap dest = new(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (SKCanvas canvas = new(dest))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        }

        bitmap.Dispose();
        return dest;
    }
}
