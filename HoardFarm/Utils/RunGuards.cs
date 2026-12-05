namespace HoardFarm.Utils;

// 純判斷：不碰遊戲狀態，呼叫端把值讀好傳進來（離線探針直接編入本檔與 DataIDs.cs）。
// 時間一律是 Environment.TickCount64 的毫秒；-1＝「還沒開始計時」，先判再減。
public static class RunGuards
{
    /// <summary>人在天之御柱、但不是本插件支援的第 1～30 層（第 31 層以後的地區）。</summary>
    public static bool IsUnsupportedHoHTerritory(uint territory)
        => DataIDs.HoHAllTerritories.Contains(territory)
           && territory is not (DataIDs.HoHMapId1 or DataIDs.HoHMapId11 or DataIDs.HoHMapId21);

    /// <summary>
    /// 「跑完再停」（時間／趟數／寶藏數上限、或使用者要求）只在一趟裡面才需要等；
    /// 不在天之御柱、也不在進場途中＝沒有一趟要跑完，直接停。
    /// </summary>
    public static bool ShouldStopOutsideRun(bool finishRequested, bool inHoHDuty, bool enteringOrLoading)
        => finishRequested && !inHoHDuty && !enteringOrLoading;
}

/// <summary>
/// 進場前「前往九星／進場」每排一輪記一次；離九星比之前最近時再近 MinApproach 米就算有進展、重新計數。
/// 換地區由呼叫端 Reset（換區本身就是進展）。只在框架執行緒用。
/// </summary>
public sealed class ProgressWatch
{
    public const int MaxRoundsWithoutProgress = 6;
    public const float MinApproach = 5f;

    private float best = float.MaxValue;
    public int RoundsWithoutProgress { get; private set; }

    public void Reset()
    {
        best = float.MaxValue;
        RoundsWithoutProgress = 0;
    }

    /// <param name="distanceToKyusei">看不到九星時給 null。</param>
    /// <returns>true＝已連續超過 MaxRoundsWithoutProgress 輪沒有進展。</returns>
    public bool Round(float? distanceToKyusei)
    {
        if (distanceToKyusei is { } d && d <= best - MinApproach)
        {
            best = d;
            RoundsWithoutProgress = 0;
            return false;
        }

        RoundsWithoutProgress++;
        return RoundsWithoutProgress > MaxRoundsWithoutProgress;
    }
}
