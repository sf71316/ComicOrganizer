using System.Diagnostics;
using System.Numerics.Tensors;
using SkiaSharp;

namespace ComicOrganizer.VisualSearch;

public sealed record VisualSearchHit(
    float Similarity,
    VisualVectorMeta Meta);

public sealed record VisualStyleSearchHit(
    float Similarity,
    VisualStyleVectorMeta Meta,
    VisualStyleVariant MatchedVariant);

public sealed record VisualSearchReport(
    List<VisualSearchHit> Hits,
    double PreprocessMs,
    double EmbedMs,
    double VectorSearchMs,
    double DbLookupMs,
    double RerankMs,
    bool RerankTriggered)
{
    public double TotalMs => PreprocessMs + EmbedMs + VectorSearchMs + DbLookupMs + RerankMs;
}

public sealed record VisualUnifiedSearchReport(
    VisualSearchReport PanelReport,
    List<VisualStyleSearchHit> StyleHits,
    double StyleEmbedMs,
    double StyleSearchMs,
    bool StyleSearchExecuted)
{
    public double TotalMs => PanelReport.TotalMs + StyleEmbedMs + StyleSearchMs;
}

/// <summary>
/// 純 CPU + MMap 視覺查詢引擎（0 VRAM、低記憶體佔用），支援自動去黑/白邊、低信心 Multi-Crop 精排與 Kaloscope 3.0 人物畫風一次雙查。
/// </summary>
public sealed class VisualSearchEngine : IDisposable
{
    private readonly IVisualEmbedder _cpuEmbedder;
    private readonly ShardedVectorStore _mmapStore;
    private readonly IVisualEmbedder? _styleCpuEmbedder;
    private readonly ShardedVectorStore? _styleMmapStore;
    private readonly VisualIndexDatabase _db;

    public VisualSearchEngine(VisualSearchPaths paths)
        : this(
            paths,
            CreateDefaultCpuEmbedder(paths.EmbedModelPath),
            CreateOptionalStyleCpuEmbedder(paths))
    {
    }

    private static SscdFeatureEmbedder CreateDefaultCpuEmbedder(string embedModelPath)
    {
        VisualNativeLoader.EnsureLoaded();
        return new SscdFeatureEmbedder(embedModelPath, useDirectMl: false);
    }

    private static KaloscopeStyleEmbedder? CreateOptionalStyleCpuEmbedder(VisualSearchPaths paths)
    {
        if (!paths.IsStyleModelReady() || !paths.HasAnyStyleShard())
        {
            return null;
        }
        VisualNativeLoader.EnsureLoaded();
        return new KaloscopeStyleEmbedder(paths.StyleModelPath, useDirectMl: false);
    }

    /// <summary>
    /// 供單元測試注入 Mock Embedder 的建構子。
    /// </summary>
    public VisualSearchEngine(
        VisualSearchPaths paths,
        IVisualEmbedder cpuEmbedder,
        IVisualEmbedder? styleCpuEmbedder = null)
    {
        if (!File.Exists(paths.DatabasePath))
            throw new FileNotFoundException("尚未建立視覺搜尋索引資料庫。", paths.DatabasePath);

        VisualNativeLoader.EnsureLoaded();
        _cpuEmbedder = cpuEmbedder;
        _mmapStore = new ShardedVectorStore(paths, cpuEmbedder.Dimensions, readOnlyMmap: true);
        _styleCpuEmbedder = styleCpuEmbedder;
        _styleMmapStore = styleCpuEmbedder != null && paths.HasAnyStyleShard()
            ? new ShardedVectorStore(paths, styleCpuEmbedder.Dimensions, readOnlyMmap: true, shardPrefix: "style")
            : null;
        _db = new VisualIndexDatabase(paths.DatabasePath, readOnly: true);
    }

    public bool IsStyleSearchAvailable => _styleCpuEmbedder != null && _styleMmapStore != null && _styleMmapStore.HasAnyVectors;

    public VisualSearchReport SearchImage(
        SKBitmap queryBitmap,
        int topK = 10,
        bool trimBorders = true,
        bool enableMultiCropRerank = true,
        float rerankThreshold = 0.72f)
    {
        using var processed = trimBorders ? TrimSolidBorders(queryBitmap) : queryBitmap.Copy();
        using var processedImg = SKImage.FromBitmap(processed);
        return SearchPanelsCore(processedImg, topK, enableMultiCropRerank, rerankThreshold, borderTrimMs: 0);
    }

    /// <summary>
    /// 一次搜尋：共用去邊後的查詢圖片，連續完成「原頁分鏡（SSCD）」與「相似人物畫風（Kaloscope 3.0）」雙路比對（0 VRAM）。
    /// </summary>
    public VisualUnifiedSearchReport SearchUnified(
        SKBitmap queryBitmap,
        int panelTopK = 12,
        int styleTopK = 40,
        bool trimBorders = true,
        bool enableMultiCropRerank = true,
        float rerankThreshold = 0.72f,
        bool includeStyleSearch = true)
    {
        var swTrim = Stopwatch.StartNew();
        using var processed = trimBorders ? TrimSolidBorders(queryBitmap) : queryBitmap.Copy();
        using var processedImg = SKImage.FromBitmap(processed);
        swTrim.Stop();

        var panelReport = SearchPanelsCore(
            processedImg,
            panelTopK,
            enableMultiCropRerank,
            rerankThreshold,
            borderTrimMs: swTrim.Elapsed.TotalMilliseconds);

        if (!includeStyleSearch || !IsStyleSearchAvailable)
        {
            return new VisualUnifiedSearchReport(panelReport, [], 0, 0, StyleSearchExecuted: false);
        }

        var (styleHits, styleEmbedMs, styleSearchMs) = SearchStyleCore(processed, processedImg, styleTopK);
        return new VisualUnifiedSearchReport(panelReport, styleHits, styleEmbedMs, styleSearchMs, StyleSearchExecuted: true);
    }

    private VisualSearchReport SearchPanelsCore(
        SKImage processedImg,
        int topK,
        bool enableMultiCropRerank,
        float rerankThreshold,
        double borderTrimMs)
    {
        var swPre = Stopwatch.StartNew();
        var chw = VisualImagePreprocess.CreateCropNormalizedChw(
            processedImg,
            new SKRect(0, 0, processedImg.Width, processedImg.Height),
            _cpuEmbedder.InputSize);
        swPre.Stop();

        var swEmb = Stopwatch.StartNew();
        var queryVec = _cpuEmbedder.EmbedPreprocessedBatch([chw])[0];
        swEmb.Stop();

        var swVec = Stopwatch.StartNew();
        int candidateLimit = enableMultiCropRerank ? Math.Max(topK, 10) : topK;
        int fetchK = Math.Max(candidateLimit * 5, 32);
        var rawHits = _mmapStore.SearchAllShards(queryVec, fetchK);
        swVec.Stop();

        var swDb = Stopwatch.StartNew();
        var metaMap = _db.GetVectorsByIds(rawHits.Select(h => (long)h.VecId));

        var candidates = new List<VisualSearchHit>(candidateLimit);
        var seenPages = new HashSet<(long MangaId, int PageNo)>();
        foreach (var (vecId, dist) in rawHits)
        {
            if (candidates.Count >= candidateLimit) break;
            if (!metaMap.TryGetValue((long)vecId, out var meta) || meta.IsDeleted) continue;
            if (!seenPages.Add((meta.MangaId, meta.PageNo))) continue;

            candidates.Add(new VisualSearchHit(1f - dist, meta));
        }
        swDb.Stop();

        double rerankMs = 0;
        bool rerankTriggered = false;
        if (enableMultiCropRerank && candidates.Count > 1 && candidates[0].Similarity < rerankThreshold)
        {
            rerankTriggered = true;
            var swRr = Stopwatch.StartNew();
            candidates = RerankWithMultiCrop(queryVec, candidates);
            swRr.Stop();
            rerankMs = swRr.Elapsed.TotalMilliseconds;
        }

        return new VisualSearchReport(
            candidates.Take(topK).ToList(),
            borderTrimMs + swPre.Elapsed.TotalMilliseconds,
            swEmb.Elapsed.TotalMilliseconds,
            swVec.Elapsed.TotalMilliseconds,
            swDb.Elapsed.TotalMilliseconds,
            rerankMs,
            rerankTriggered);
    }

    private (List<VisualStyleSearchHit> Hits, double EmbedMs, double SearchMs) SearchStyleCore(
        SKBitmap processedBmp,
        SKImage processedImg,
        int styleTopK)
    {
        if (_styleCpuEmbedder == null || _styleMmapStore == null)
        {
            return ([], 0, 0);
        }

        var swEmb = Stopwatch.StartNew();
        bool isGray = VisualImagePreprocess.IsGrayscaleBitmap(processedBmp);
        var chws = new List<float[]>(isGray ? 1 : 2)
        {
            VisualImagePreprocess.CreateStyleCenterCropNormalizedChw(processedImg, null, _styleCpuEmbedder.InputSize, toGrayscale: isGray),
        };
        if (!isGray)
        {
            chws.Add(VisualImagePreprocess.CreateStyleCenterCropNormalizedChw(processedImg, null, _styleCpuEmbedder.InputSize, toGrayscale: true));
        }

        var queryVecs = _styleCpuEmbedder.EmbedPreprocessedBatch(chws);
        swEmb.Stop();

        var swSearch = Stopwatch.StartNew();
        int fetchK = Math.Max(styleTopK * 4, 80);
        var combinedRaw = new List<(ulong VecId, float Distance)>();
        foreach (var qv in queryVecs)
        {
            combinedRaw.AddRange(_styleMmapStore.SearchAllShards(qv, fetchK));
        }

        var metaMap = _db.GetStyleVectorsByIds(combinedRaw.Select(h => (long)h.VecId));
        var bestByManga = new Dictionary<long, VisualStyleSearchHit>();
        foreach (var (vecId, dist) in combinedRaw)
        {
            if (!metaMap.TryGetValue((long)vecId, out var meta) || meta.IsDeleted) continue;

            float sim = 1f - dist;
            if (!bestByManga.TryGetValue(meta.MangaId, out var existing) || sim > existing.Similarity)
            {
                bestByManga[meta.MangaId] = new VisualStyleSearchHit(sim, meta, meta.Variant);
            }
        }

        var hits = bestByManga.Values
            .OrderByDescending(h => h.Similarity)
            .Take(styleTopK)
            .ToList();
        swSearch.Stop();

        return (hits, swEmb.Elapsed.TotalMilliseconds, swSearch.Elapsed.TotalMilliseconds);
    }

    private List<VisualSearchHit> RerankWithMultiCrop(float[] queryVec, List<VisualSearchHit> candidates)
    {
        var rescored = new List<VisualSearchHit>(candidates.Count);
        foreach (var cand in candidates)
        {
            float bestSim = cand.Similarity;
            using var pageImg = VisualComicReader.LoadSinglePageImage(cand.Meta.MangaPath, cand.Meta.EntryName);
            if (pageImg != null)
            {
                float bx = cand.Meta.IsFullPage ? 0f : cand.Meta.X;
                float by = cand.Meta.IsFullPage ? 0f : cand.Meta.Y;
                float bw = cand.Meta.IsFullPage ? 1f : cand.Meta.W;
                float bh = cand.Meta.IsFullPage ? 1f : cand.Meta.H;

                float px = bx * pageImg.Width;
                float py = by * pageImg.Height;
                float pw = bw * pageImg.Width;
                float ph = bh * pageImg.Height;

                SKRect[] subRects =
                [
                    new(px, py, px + pw * 0.60f, py + ph * 0.60f),
                    new(px + pw * 0.40f, py, px + pw, py + ph * 0.60f),
                    new(px, py + ph * 0.40f, px + pw * 0.60f, py + ph),
                    new(px + pw * 0.40f, py + ph * 0.40f, px + pw, py + ph),
                    new(px + pw * 0.20f, py + ph * 0.20f, px + pw * 0.80f, py + ph * 0.80f),
                ];

                var chwList = new List<float[]>(subRects.Length);
                foreach (var r in subRects)
                {
                    if (r.Width >= 24 && r.Height >= 24)
                    {
                        chwList.Add(VisualImagePreprocess.CreateCropNormalizedChw(pageImg, r, _cpuEmbedder.InputSize));
                    }
                }
                if (chwList.Count > 0)
                {
                    var vecs = _cpuEmbedder.EmbedPreprocessedBatch(chwList);
                    foreach (var v in vecs)
                    {
                        float s = TensorPrimitives.CosineSimilarity(queryVec, v);
                        if (s > bestSim) bestSim = s;
                    }
                }
            }
            rescored.Add(cand with { Similarity = bestSim });
        }
        return rescored.OrderByDescending(h => h.Similarity).ToList();
    }

    /// <summary>
    /// 產生命中原頁的縮圖 JPEG（若是分鏡命中則疊加醒目高亮框）。
    /// </summary>
    public static byte[]? RenderHitPreviewJpeg(VisualVectorMeta meta, int maxWidth = 360)
    {
        using var pageImg = VisualComicReader.LoadSinglePageImage(meta.MangaPath, meta.EntryName);
        if (pageImg == null) return null;

        float scale = Math.Min(1f, (float)maxWidth / pageImg.Width);
        int w = Math.Max(1, (int)Math.Round(pageImg.Width * scale));
        int h = Math.Max(1, (int)Math.Round(pageImg.Height * scale));

        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.DrawImage(pageImg, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            if (!meta.IsFullPage)
            {
                var box = new SKRect(meta.X * w, meta.Y * h, (meta.X + meta.W) * w, (meta.Y + meta.H) * h);
                using var fill = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(34, 197, 94, 48) };
                using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, Color = new SKColor(34, 197, 94, 240), StrokeWidth = 3 };
                canvas.DrawRect(box, fill);
                canvas.DrawRect(box, stroke);
            }
        }

        using var outImg = SKImage.FromBitmap(bmp);
        using var encoded = outImg.Encode(SKEncodedImageFormat.Jpeg, 85);
        return encoded.ToArray();
    }

    /// <summary>
    /// 產生作品代表封面（第 1 頁）縮圖 JPEG，供人物畫風命中卡顯示。
    /// </summary>
    public static byte[]? RenderCoverPreviewJpeg(string mangaPath, int maxWidth = 340)
    {
        var item = VisualComicReader.TryCreateItem(mangaPath);
        if (item == null) return null;

        var first = VisualComicReader.StreamSampleRawPages(0, item, maxSamples: 1).FirstOrDefault();
        if (first == null) return null;

        using var bmp = SKBitmap.Decode(first.Bytes);
        if (bmp == null) return null;

        float scale = Math.Min(1f, (float)maxWidth / bmp.Width);
        int w = Math.Max(1, (int)Math.Round(bmp.Width * scale));
        int h = Math.Max(1, (int)Math.Round(bmp.Height * scale));

        using var resized = bmp.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        if (resized == null) return null;

        using var outImg = SKImage.FromBitmap(resized);
        using var encoded = outImg.Encode(SKEncodedImageFormat.Jpeg, 85);
        return encoded.ToArray();
    }

    /// <summary>
    /// 自動偵測並裁切截圖四周純黑／純白留白邊框。
    /// </summary>
    public static SKBitmap TrimSolidBorders(SKBitmap src)
    {
        int w = src.Width;
        int h = src.Height;
        if (w < 40 || h < 40) return src.Copy();

        var pixels = src.Pixels;
        bool IsUniformBorderRow(int y)
        {
            int bw = 0, samples = 0;
            int step = Math.Max(1, w / 64);
            for (int x = 0; x < w; x += step)
            {
                var c = pixels[y * w + x];
                if ((c.Red < 18 && c.Green < 18 && c.Blue < 18) || (c.Red > 240 && c.Green > 240 && c.Blue > 240))
                    bw++;
                samples++;
            }
            return samples > 0 && (double)bw / samples >= 0.98;
        }

        bool IsUniformBorderCol(int x, int top, int bottom)
        {
            int bw = 0, samples = 0;
            int step = Math.Max(1, (bottom - top + 1) / 64);
            for (int y = top; y <= bottom; y += step)
            {
                var c = pixels[y * w + x];
                if ((c.Red < 18 && c.Green < 18 && c.Blue < 18) || (c.Red > 240 && c.Green > 240 && c.Blue > 240))
                    bw++;
                samples++;
            }
            return samples > 0 && (double)bw / samples >= 0.98;
        }

        int top = 0, bottom = h - 1, left = 0, right = w - 1;
        while (top < bottom - 32 && IsUniformBorderRow(top)) top++;
        while (bottom > top + 32 && IsUniformBorderRow(bottom)) bottom--;
        while (left < right - 32 && IsUniformBorderCol(left, top, bottom)) left++;
        while (right > left + 32 && IsUniformBorderCol(right, top, bottom)) right--;

        int cw = right - left + 1;
        int ch = bottom - top + 1;
        if ((cw >= w * 0.98 && ch >= h * 0.98) || cw < 32 || ch < 32)
            return src.Copy();

        var dst = new SKBitmap(cw, ch, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(dst);
        using var img = SKImage.FromBitmap(src);
        canvas.DrawImage(img, new SKRect(left, top, left + cw, top + ch), new SKRect(0, 0, cw, ch), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        return dst;
    }

    public void Dispose()
    {
        _cpuEmbedder.Dispose();
        _mmapStore.Dispose();
        _styleCpuEmbedder?.Dispose();
        _styleMmapStore?.Dispose();
        _db.Dispose();
    }
}
