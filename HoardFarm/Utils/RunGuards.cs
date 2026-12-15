using System.Collections.Generic;
using System.Linq;

namespace HoardFarm.Utils;

// 純判斷：不碰遊戲狀態，呼叫端把值讀好傳進來（離線探針直接編入本檔與 DataIDs.cs）。
// 時間一律是 Environment.TickCount64 的毫秒；-1＝「還沒開始計時」，先判再減。
public static class RunGuards
{
    /// <summary>人在天之御柱、但不是本插件支援的第 1～30 層（第 31 層以後的地區）。</summary>
    public static bool IsUnsupportedHoHTerritory(uint territory)
        => DataIDs.HoHAllTerritories.Contains(territory)
           && territory is not (DataIDs.HoHMapId1 or DataIDs.HoHMapId11 or DataIDs.HoHMapId21);

    public static bool ElapsedAtLeast(long sinceMs, long nowMs, long limitMs)
        => sinceMs >= 0 && nowMs - sinceMs >= limitMs;

    /// <summary>
    /// 「跑完再停」（時間／趟數／寶藏數上限、或使用者要求）只在一趟裡面才需要等；
    /// 不在天之御柱、也不在進場途中＝沒有一趟要跑完，直接停。
    /// </summary>
    public static bool ShouldStopOutsideRun(bool finishRequested, bool inHoHDuty, bool enteringOrLoading)
        => finishRequested && !inHoHDuty && !enteringOrLoading;

    // ── 感知寶藏：只有遊戲的兩則訊息算答案 ──
    public const int IntuitionMaxSends = 3;
    public const long IntuitionResendAfterMs = 5000;

    public enum IntuitionStep { Wait, Send, GiveUp }

    /// <param name="sends">已排出的次數（含排了但沒真的送出去的）。</param>
    /// <param name="msSinceFired">上一次真的送出後過了多久；從沒送出＝-1。</param>
    /// <param name="canSend">身上還有感知寶藏、狀態視窗可用。</param>
    public static IntuitionStep NextIntuitionStep(int sends, long msSinceFired, bool canSend)
    {
        if (msSinceFired >= 0 && msSinceFired < IntuitionResendAfterMs) return IntuitionStep.Wait;
        return sends < IntuitionMaxSends && canSend ? IntuitionStep.Send : IntuitionStep.GiveUp;
    }

    /// <summary>只算有派探險的僱員；一位都沒派＝沒有人「回來」。結束時間過了 10 秒才算回來（與先前相同）。</summary>
    public static bool RetainersDone(IEnumerable<(bool HasVenture, long EndsAt)> retainers, bool all, long serverNow)
    {
        var sent = retainers.Where(r => r.HasVenture).ToList();
        if (sent.Count == 0) return false;
        return all ? sent.All(r => r.EndsAt + 10 <= serverNow) : sent.Any(r => r.EndsAt + 10 <= serverNow);
    }

    /// <summary>玩家發話的頻道（說話、喊話、小隊、悄悄話、公會、通訊貝、跨服通訊貝、情感動作等）。只看低 7 位元：高位是發話者與對象的關係。</summary>
    public static bool IsPlayerChatChannel(int rawType)
        => (rawType & 0x7F) is (>= 10 and <= 24) or 27 or 28 or 29 or 30 or 32 or 36 or 37 or (>= 101 and <= 107);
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
