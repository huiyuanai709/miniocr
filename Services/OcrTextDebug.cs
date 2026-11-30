using MiniOcr.Models;

namespace MiniOcr.Services;

public static class OcrTextDebug
{
    /// <param name="includeLines">Copy <see cref="OcrPageResult.Lines"/> and list every pipeline page, not only pages with contest rules.</param>
    /// <param name="includeAllPages">List every pipeline page even without lines. Used for image <c>verbose=1</c>.</param>
    public static OcrTextDebugResponse From(OcrResponse ocr, string mode, bool includeLines = false, bool includeAllPages = false)
    {
        double msPerPage = ocr.PageCount > 0 ? ocr.Timings.OcrMs / ocr.PageCount : 0;
        ChallengeFileResult protocol = ChallengeResultMapper.BuildFileResult("", ocr);
        List<OcrTextDebugPage> pages = includeLines || includeAllPages
            ? AllPages(ocr, protocol, includeLines)
            : RuledPages(ocr, protocol);

        return new OcrTextDebugResponse
        {
            Ok = ocr.Ok,
            Mode = mode,
            Source = ocr.DownloadMode,
            Dpi = ocr.Dpi,
            PageCount = ocr.PageCount,
            DocumentPages = ocr.DocumentPages,
            RequestedPages = ocr.RequestedPages,
            ProcessedPages = ocr.ProcessedPages,
            PagesClamped = ocr.PagesClamped,
            BytesFetched = ocr.BytesFetched,
            RangeReads = ocr.RangeReads,
            MsPerPage = Math.Round(msPerPage, 1),
            Timings = ocr.Timings,
            TextLayerMode = string.IsNullOrEmpty(ocr.TextLayerMode) ? "auto" : ocr.TextLayerMode,
            TextLayerPages = ocr.TextLayerPageCount,
            OcrPages = ocr.OcrPageCount,
            Pages = pages,
        };
    }

    private static List<OcrTextDebugPage> RuledPages(OcrResponse ocr, ChallengeFileResult protocol)
    {
        // Same pages as POST /ocr and the challenge callback: a page is kept only
        // when BuildFileResult leaves it with at least one rule item.
        var pages = new List<OcrTextDebugPage>(protocol.Pages.Count);
        foreach (ChallengePageResult hit in protocol.Pages)
        {
            if (hit.RuleList.Count == 0)
                continue;
            OcrPageResult? src = Find(ocr, hit.Page);
            pages.Add(new OcrTextDebugPage
            {
                Page = hit.Page,
                Width = src?.Width ?? 0,
                Height = src?.Height ?? 0,
                RasterizeMs = src?.RasterizeMs ?? 0,
                OcrMs = src?.OcrMs ?? 0,
                Text = src?.Text ?? "",
                Source = src is null || string.IsNullOrEmpty(src.Source) ? "ocr" : src.Source,
                RuleList = hit.RuleList,
            });
        }

        return pages;
    }

    private static List<OcrTextDebugPage> AllPages(OcrResponse ocr, ChallengeFileResult protocol, bool includeLines)
    {
        Dictionary<int, List<ChallengeRule>> rules = [];
        foreach (ChallengePageResult hit in protocol.Pages)
        {
            if (hit.RuleList.Count > 0)
                rules[hit.Page] = hit.RuleList;
        }

        var pages = new List<OcrTextDebugPage>(ocr.Pages.Count);
        foreach (OcrPageResult src in ocr.Pages)
        {
            // Literal matches PdfTextLayer.SourceTextLayer. This file is also compiled
            // into EntitySmoke, which does not reference PdfTextLayer.
            bool textLayer = string.Equals(src.Source, "textLayer", StringComparison.Ordinal);
            pages.Add(new OcrTextDebugPage
            {
                Page = src.Page,
                Width = src.Width,
                Height = src.Height,
                RasterizeMs = src.RasterizeMs,
                OcrMs = src.OcrMs,
                Text = src.Text ?? "",
                Source = string.IsNullOrEmpty(src.Source) ? "ocr" : src.Source,
                Lines = includeLines && !textLayer ? src.Lines ?? [] : null,
                RuleList = rules.TryGetValue(src.Page, out List<ChallengeRule>? list) ? list : null,
            });
        }

        return pages;
    }

    private static OcrPageResult? Find(OcrResponse ocr, int page)
    {
        foreach (OcrPageResult candidate in ocr.Pages)
        {
            if (candidate.Page == page)
                return candidate;
        }

        return null;
    }
}
