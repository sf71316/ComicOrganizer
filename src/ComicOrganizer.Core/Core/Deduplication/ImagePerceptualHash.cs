using System.Numerics;
using SkiaSharp;

namespace ComicOrganizer.App.Core;

/// <summary>
/// 輕量級 64-bit 差異感知雜湊（dHash）：
/// 將圖片縮放為 9×8 灰階圖並逐列比較相鄰水平亮度，免 AI 模型即可快速找出不同解析度、壓縮率或微小嵌字差異之同封面作品。
/// </summary>
public static class ImagePerceptualHash
{
    /// <summary>從圖片位元組串流計算 64-bit dHash；失敗或圖片過小回傳 <c>null</c>。</summary>
    public static ulong? ComputeDHash(Stream imageStream)
    {
        if (imageStream == null)
        {
            return null;
        }

        try
        {
            using var bitmap = SKBitmap.Decode(imageStream);
            if (bitmap == null || bitmap.Width < 4 || bitmap.Height < 4)
            {
                return null;
            }

            return ComputeDHash(bitmap);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>從已解碼 <see cref="SKBitmap"/> 計算 64-bit dHash。</summary>
    public static ulong? ComputeDHash(SKBitmap source)
    {
        if (source == null || source.Width < 4 || source.Height < 4)
        {
            return null;
        }

        var targetInfo = new SKImageInfo(9, 8, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var resized = new SKBitmap(targetInfo);
        if (!source.ScalePixels(resized, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)))
        {
            return null;
        }

        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                double left = ComputeLuma(resized.GetPixel(x, y));
                double right = ComputeLuma(resized.GetPixel(x + 1, y));
                if (left > right)
                {
                    hash |= 1UL << bit;
                }

                bit++;
            }
        }

        return hash;
    }

    /// <summary>判斷雜湊是否具有足夠視覺資訊量（排除全黑／全白／純色空白圖避免誤聚）。</summary>
    public static bool HasSufficientEntropy(ulong hash)
    {
        if (hash == 0UL || hash == ulong.MaxValue)
        {
            return false;
        }

        int ones = BitOperations.PopCount(hash);
        return ones >= 6 && ones <= 58;
    }

    /// <summary>計算兩個 64-bit dHash 的漢明距離（0 = 完全一致，64 = 完全相反）。</summary>
    public static int HammingDistance(ulong a, ulong b)
        => BitOperations.PopCount(a ^ b);

    /// <summary>將漢明距離轉換為 0..100 相似度分數。</summary>
    public static double SimilarityPercent(ulong a, ulong b)
        => Math.Round((64 - HammingDistance(a, b)) * 100.0 / 64.0, 1);

    private static double ComputeLuma(SKColor c)
        => 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;
}
