using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Memory;
using Dalamud.Utility;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace HoardFarm.Utils;

// 契約：只在框架執行緒、DeepDungeonSaveData 就緒的那一幀呼叫 Snapshot；回傳值只含受管理的 string／long，
// 不保存任何 AtkUnitBase*／AtkValue*／byte*。判斷全在 SaveSlotCheck（純函式）。
public static unsafe class SaveSlotReader
{
    private const ulong MinUserPtr = 0x10000;
    private const ulong MaxUserPtr = 0x00007FFFFFFFFFFF;

    private static string? titleExpected;
    private static string? floorSuffix;

    public static SaveSlotSnapshot? Snapshot(AtkUnitBase* addon)
    {
        if (addon == null || addon->AtkValues == null) return null;
        int count = addon->AtkValuesCount;
        var cells = new Dictionary<int, SaveValue>();
        foreach (var idx in SaveSlotCheck.ReadIndices())
        {
            if (idx >= count) continue;
            // 先抄整格（16 bytes）再判型別：判斷與解參考用的是同一份值。
            var v = addon->AtkValues[idx];
            var type = (int)v.Type;
            if (SaveSlotCheck.IsStringType(type))
                cells[idx] = new SaveValue(type, 0, ReadBounded((ulong)v.String.Value));
            else
                cells[idx] = new SaveValue(type, type == SaveSlotCheck.TypeUInt ? v.UInt : v.Int, null);
        }

        return new SaveSlotSnapshot(count, cells);
    }

    // 指標不在使用者位址範圍、或 256 bytes 內沒有結尾 NUL：不讀、回 null（呼叫端拒絕）。
    private static string? ReadBounded(ulong p)
    {
        if (p < MinUserPtr || p > MaxUserPtr) return null;
        var span = MemoryHelper.CastNullTerminated<byte>((nint)p, SaveSlotCheck.MaxStringBytes + 1);
        if (span.Length > SaveSlotCheck.MaxStringBytes) return null;
        try
        {
            return SeString.Parse(span.ToArray()).TextValue;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string TitleExpected => titleExpected ??= LoadTitle();
    public static string FloorSuffix => floorSuffix ??= LoadFloorSuffix();

    private static string LoadTitle()
    {
        var row = Svc.Data.GetExcelSheet<Addon>().GetRowOrDefault(SaveSlotCheck.EnterTitleAddonRow);
        return row == null ? "" : SaveSlotCheck.Normalize(row.Value.Text.ToDalamudString().TextValue);
    }

    // 層數格式「<if(...)>地下</if><num(...)>層」：取最後一段純文字當結尾，不寫死「層」。
    private static string LoadFloorSuffix()
    {
        var row = Svc.Data.GetExcelSheet<Addon>().GetRowOrDefault(SaveSlotCheck.FloorTextAddonRow);
        if (row == null) return "";
        var last = "";
        foreach (var p in row.Value.Text)
            if (p.Type == ReadOnlySePayloadType.Text)
                last = Encoding.UTF8.GetString(p.Body.Span);
        return SaveSlotCheck.Normalize(last);
    }
}
