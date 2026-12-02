namespace ComicOrganizer.App.Core;

/// <summary>
/// 雙頁模式下的單組顯示範圍（可能為單獨顯示的封面／橫向跨頁寬圖／末頁，或左右併排的兩頁）。
/// </summary>
public readonly record struct DualPageSpread(int FirstPage, int? SecondPage)
{
    public bool IsSingle => !SecondPage.HasValue;

    public int LastPage => SecondPage ?? FirstPage;

    public bool Contains(int pageIndex)
        => pageIndex == FirstPage || (SecondPage.HasValue && SecondPage.Value == pageIndex);
}

/// <summary>
/// 雙頁模式分頁與對齊引擎（純邏輯，不依賴 UI）：
/// 1. 支援「封面獨立顯示（<c>coverStandalone = true</c>）」：第 1 頁單獨置中，後續從第 2、3 頁開始併排。
/// 2. 支援「橫向跨頁寬圖自動單獨全寬顯示」：單張寬高比達到門檻（預設 <c>&gt;= 1.2</c>）時獨占整頁，
///    若前一張直式頁尚未湊對則先單獨顯示，寬圖之後自動重新兩兩對齊。
/// </summary>
public static class DualPageSpreadPlanner
{
    /// <summary>判定單張圖片為橫向跨頁寬圖的預設寬高比門檻。</summary>
    public const double DefaultWideAspectRatio = 1.2;

    /// <summary>判斷指定像素尺寸是否屬於橫向跨頁寬圖。</summary>
    public static bool IsWidePage(int width, int height, double threshold = DefaultWideAspectRatio)
    {
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        return (double)width / height >= threshold;
    }

    /// <summary>
    /// 依據總頁數、是否封面獨立顯示與已知寬圖查詢函式，建立完整的雙頁分組清單。
    /// </summary>
    public static IReadOnlyList<DualPageSpread> BuildSpreads(
        int pageCount,
        bool coverStandalone,
        Func<int, bool>? isWidePage = null)
    {
        if (pageCount <= 0)
        {
            return Array.Empty<DualPageSpread>();
        }

        var spreads = new List<DualPageSpread>((pageCount + 1) / 2 + 1);
        int index = 0;

        while (index < pageCount)
        {
            // 規則 1：封面獨立顯示（僅套用於第 1 頁 index == 0）
            if (index == 0 && coverStandalone)
            {
                spreads.Add(new DualPageSpread(0, null));
                index++;
                continue;
            }

            // 規則 2：目前這頁本身為橫向跨頁寬圖 → 單獨全寬顯示
            if (isWidePage != null && isWidePage(index))
            {
                spreads.Add(new DualPageSpread(index, null));
                index++;
                continue;
            }

            // 規則 3：已經是最後一頁，或下一頁是橫向跨頁寬圖 → 本頁先單獨顯示，避免把寬圖擠進半邊
            int nextIndex = index + 1;
            if (nextIndex >= pageCount || (isWidePage != null && isWidePage(nextIndex)))
            {
                spreads.Add(new DualPageSpread(index, null));
                index++;
                continue;
            }

            // 一般情況：兩張直式頁併排顯示
            spreads.Add(new DualPageSpread(index, nextIndex));
            index += 2;
        }

        return spreads;
    }

    /// <summary>取得包含指定頁碼的雙頁分組；頁碼超出範圍時自動夾緊至有效區間。</summary>
    public static DualPageSpread GetSpreadForPage(
        int pageCount,
        int pageIndex,
        bool coverStandalone,
        Func<int, bool>? isWidePage = null)
    {
        if (pageCount <= 0)
        {
            return new DualPageSpread(0, null);
        }

        int clamped = Math.Clamp(pageIndex, 0, pageCount - 1);
        var spreads = BuildSpreads(pageCount, coverStandalone, isWidePage);
        int spreadIdx = FindSpreadIndex(spreads, clamped);
        return spreads[spreadIdx];
    }

    /// <summary>
    /// 計算下一組雙頁的起始頁碼；若目前已位於最後一組則回傳 <c>null</c>。
    /// </summary>
    public static int? GetNextSpreadStartPage(
        int pageCount,
        int currentPageIndex,
        bool coverStandalone,
        Func<int, bool>? isWidePage = null)
    {
        if (pageCount <= 0)
        {
            return null;
        }

        int clamped = Math.Clamp(currentPageIndex, 0, pageCount - 1);
        var spreads = BuildSpreads(pageCount, coverStandalone, isWidePage);
        int spreadIdx = FindSpreadIndex(spreads, clamped);
        if (spreadIdx + 1 >= spreads.Count)
        {
            return null;
        }

        return spreads[spreadIdx + 1].FirstPage;
    }

    /// <summary>
    /// 計算上一組雙頁的起始頁碼；若目前已位於第一組則回傳 <c>null</c>。
    /// </summary>
    public static int? GetPrevSpreadStartPage(
        int pageCount,
        int currentPageIndex,
        bool coverStandalone,
        Func<int, bool>? isWidePage = null)
    {
        if (pageCount <= 0)
        {
            return null;
        }

        int clamped = Math.Clamp(currentPageIndex, 0, pageCount - 1);
        var spreads = BuildSpreads(pageCount, coverStandalone, isWidePage);
        int spreadIdx = FindSpreadIndex(spreads, clamped);
        if (spreadIdx <= 0)
        {
            return null;
        }

        return spreads[spreadIdx - 1].FirstPage;
    }

    private static int FindSpreadIndex(IReadOnlyList<DualPageSpread> spreads, int pageIndex)
    {
        for (int i = 0; i < spreads.Count; i++)
        {
            if (spreads[i].Contains(pageIndex))
            {
                return i;
            }
        }

        return spreads.Count - 1;
    }
}
