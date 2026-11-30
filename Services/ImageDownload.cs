using System.Buffers;

namespace MiniOcr.Services;

/// <summary>
/// HTTP GET for a raster image. Lives outside <see cref="ParallelPdfDownloader"/> so the
/// PDF range benches can compile that type without the image decoder.
/// </summary>
internal static class ImageDownload
{
    /// <summary>
    /// Downloads a raster image, capped at <see cref="OcrInput.ImageMaxBytes"/>.
    /// Returns null when the body is a PDF so the caller can use the PDF downloader.
    /// A URL whose path ends in an image extension must be an image.
    /// </summary>
    public static async Task<byte[]?> TryAsync(HttpClient http, ILogger logger, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("url must be an absolute http(s) URL.");
        }

        bool extensionImage = OcrInput.DefinitelyImageUrl(url);
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        using HttpResponseMessage response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        string? media = response.Content.Headers.ContentType?.MediaType;
        if (!extensionImage && OcrInput.IsPdfMedia(media))
            return null;

        long? declared = response.Content.Headers.ContentLength;
        if (declared is > OcrInput.ImageMaxBytes && (extensionImage || OcrInput.IsImageMedia(media)))
            throw new InvalidOperationException(OcrInput.LimitMessage(pdf: false, declared.Value));

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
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
            throw new InvalidOperationException("Downloaded file is empty.");

        ReadOnlySpan<byte> prefix = head.AsSpan(0, got);
        if (!extensionImage && LocalPdfFile.LooksLikePdf(prefix))
            return null;
        if (!OcrInput.LooksLikeImage(prefix))
        {
            throw new InvalidOperationException(
                extensionImage || OcrInput.IsImageMedia(media)
                    ? "URL is not a supported image (png, jpeg, webp, bmp, tiff)."
                    : "URL is not a PDF or a supported image (png, jpeg, webp, bmp, tiff).");
        }

        using MemoryStream mem = new();
        mem.Write(head, 0, got);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
                if (n <= 0)
                    break;
                if (mem.Length + n > OcrInput.ImageMaxBytes)
                    throw new InvalidOperationException(OcrInput.LimitMessage(pdf: false, mem.Length + n));
                mem.Write(chunk, 0, n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        logger.LogInformation(
            "Image download host={Host} bytes={Bytes} type={Type}",
            uri.Host,
            mem.Length,
            media ?? "");
        return mem.ToArray();
    }
}
