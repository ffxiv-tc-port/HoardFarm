namespace HoardFarm.Utils;

// 純判斷：不碰遊戲狀態，呼叫端把值讀好傳進來（離線探針直接編入本檔與 DataIDs.cs）。
// 時間一律是 Environment.TickCount64 的毫秒；-1＝「還沒開始計時」，先判再減。
public static class RunGuards
{
    /// <summary>人在天之御柱、但不是本插件支援的第 1～30 層（第 31 層以後的地區）。</summary>
    public static bool IsUnsupportedHoHTerritory(uint territory)
        => DataIDs.HoHAllTerritories.Contains(territory)
           && territory is not (DataIDs.HoHMapId1 or DataIDs.HoHMapId11 or DataIDs.HoHMapId21);
}
