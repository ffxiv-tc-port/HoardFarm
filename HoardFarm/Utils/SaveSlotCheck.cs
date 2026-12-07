using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace HoardFarm.Utils;

// 純判斷：不碰遊戲狀態，SaveSlotReader 把存檔視窗的 AtkValues 讀成受管理的值傳進來（離線探針直接編入本檔）。
// 排法對應台服 7.30 的 DeepDungeonSaveData（73 格、區塊起點 12＋30×存檔序號）；改版日以 ddsave_layout_check.py 重驗。
// 任何一項對不上都拒絕（不選存檔），寧可停下也不拿不確定的存檔去刷。

/// <summary>一格 AtkValue 讀成的受管理值。<see cref="Type"/>＝原始型別碼；字串讀不到（指標範圍不對、太長）時 <see cref="Text"/> 為 null。</summary>
public readonly record struct SaveValue(int Type, long Number, string? Text);

/// <summary>同一幀讀好的存檔視窗內容；<see cref="Cells"/> 只含 <see cref="SaveSlotCheck.ReadIndices"/> 列出的格。</summary>
public sealed record SaveSlotSnapshot(int Count, IReadOnlyDictionary<int, SaveValue> Cells);

public enum SaveCheckKind
{
    Pass,
    NotReady,
    LayoutMismatch,
    EmptySave,
    Blocked,
    UnsupportedFloor,
    Unreadable,
}

/// <summary><see cref="Detail"/> 是技術性說明（不含角色名），給聊天欄括號內與 log 用。</summary>
public readonly record struct SaveCheck(SaveCheckKind Kind, int? Floor, long Status, string Detail);

public static class SaveSlotCheck
{
    public const int ValueCount = 73;
    public const int TitleIndex = 10;
    public const int DeepDungeonIdIndex = 11;
    public const int BlockBase = 12;
    public const int BlockStride = 30;
    public const int SlotCount = 2;
    public const int OffType = 0;
    public const int OffLabel = 1;
    public const int OffStatus = 2;
    public const int OffFloor = 3;
    public const int OffLevel = 5;
    public const int OffJobIcon = 6;
    public const int OffKo = 9;
    public const int HeavenOnHighId = 2;
    public const uint EnterTitleAddonRow = 10463;
    public const uint FloorTextAddonRow = 10405;
    public const int JobIconBase = 62100;
    public const int MaxStringBytes = 256;

    public const int TypeUndefined = 0;
    public const int TypeInt = 0x3;
    public const int TypeUInt = 0x5;
    public const int TypeString = 0x8;
    public const int TypeManagedString = 0x28;

    public static bool IsStringType(int type) => type is TypeString or TypeManagedString;

    public static bool IsFarmableFloor(int floor) => floor is 11 or 21;

    public static int BlockStart(int slot) => BlockBase + BlockStride * slot;

    // 只列這些格：B+7、B+8 與 B+10 起的隊員列可能含角色名，刻意不讀不記。
    private static readonly int[] BlockOffsets = [OffType, OffLabel, OffStatus, OffFloor, OffLevel, OffJobIcon, OffKo];

    public static IEnumerable<int> ReadIndices()
    {
        yield return TitleIndex;
        yield return DeepDungeonIdIndex;
        for (var s = 0; s < SlotCount; s++)
            foreach (var off in BlockOffsets)
                yield return BlockStart(s) + off;
    }

    /// <summary>空白（含換行與全形空白）不算；其餘逐字比。</summary>
    public static string Normalize(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>文字裡剛好一段 ASCII 數字（1～3 位）時回該數字，否則 null。</summary>
    public static int? ParseSingleNumber(string? text)
    {
        if (text == null) return null;
        var runs = DigitRuns(Normalize(text));
        return runs.Count == 1 && runs[0].Length <= 3 ? int.Parse(runs[0].Digits) : null;
    }

    /// <summary>層數文字：去空白後剛好一段 1～3 位數字、緊接在結尾 <paramref name="suffix"/> 之前；否則 null。</summary>
    public static int? ParseFloorText(string? text, string? suffix)
    {
        if (text == null || string.IsNullOrEmpty(suffix)) return null;
        var t = Normalize(text);
        var sfx = Normalize(suffix);
        if (sfx.Length == 0 || !t.EndsWith(sfx, System.StringComparison.Ordinal)) return null;
        var runs = DigitRuns(t);
        if (runs.Count != 1 || runs[0].Length > 3) return null;
        return runs[0].End == t.Length - sfx.Length ? int.Parse(runs[0].Digits) : null;
    }

    private static List<(string Digits, int Length, int End)> DigitRuns(string t)
    {
        var runs = new List<(string, int, int)>();
        var i = 0;
        while (i < t.Length)
        {
            if (t[i] is < '0' or > '9') { i++; continue; }
            var start = i;
            while (i < t.Length && t[i] is >= '0' and <= '9') i++;
            runs.Add((t[start..i], i - start, i));
        }
        return runs;
    }

    /// <param name="titleExpected">Addon 表「請選擇要讀取的存檔。」那列（已 Normalize）；空字串＝表讀不到，一律拒絕。</param>
    /// <param name="floorSuffix">Addon 表層數那列最後一段純文字（台服＝「層」）。</param>
    public static SaveCheck Decide(SaveSlotSnapshot? snap, int slot, string titleExpected, string floorSuffix)
    {
        if (slot is < 0 or >= SlotCount) return Reject(SaveCheckKind.LayoutMismatch, $"slot={slot}");
        if (snap == null || snap.Count == 0) return Reject(SaveCheckKind.NotReady, "values=0");
        if (snap.Count != ValueCount) return Reject(SaveCheckKind.LayoutMismatch, $"values={snap.Count}, expected {ValueCount}");

        var b = BlockStart(slot);
        // 開窗時先建空格再整批填值；必要格還是 Undefined＝還沒填好，交給呼叫端寬限。
        foreach (var idx in new[] { TitleIndex, DeepDungeonIdIndex, b + OffType, b + OffLabel, b + OffStatus, b + OffFloor })
            if (!snap.Cells.TryGetValue(idx, out var v) || v.Type == TypeUndefined)
                return Reject(SaveCheckKind.NotReady, $"[{idx}] undefined");

        var title = snap.Cells[TitleIndex];
        if (!IsStringType(title.Type)) return Reject(SaveCheckKind.LayoutMismatch, $"[{TitleIndex}] type {title.Type}");
        if (title.Text == null) return Reject(SaveCheckKind.Unreadable, $"[{TitleIndex}] text unreadable");
        if (titleExpected.Length == 0 || Normalize(title.Text) != titleExpected)
            return Reject(SaveCheckKind.LayoutMismatch, $"[{TitleIndex}] \"{title.Text}\" is not the load-save title");

        var dd = snap.Cells[DeepDungeonIdIndex];
        if (dd.Type != TypeUInt || dd.Number != HeavenOnHighId)
            return Reject(SaveCheckKind.LayoutMismatch, $"[{DeepDungeonIdIndex}] type {dd.Type} value {dd.Number}, expected UInt {HeavenOnHighId}");

        var label = snap.Cells[b + OffLabel];
        if (!IsStringType(label.Type)) return Reject(SaveCheckKind.LayoutMismatch, $"[B+1] type {label.Type}");
        if (label.Text == null) return Reject(SaveCheckKind.Unreadable, "[B+1] text unreadable");
        if (ParseSingleNumber(label.Text) != slot + 1)
            return Reject(SaveCheckKind.LayoutMismatch, $"[B+1] \"{label.Text}\" is not save {slot + 1}");

        var kind = snap.Cells[b + OffType];
        if (kind.Type != TypeInt) return Reject(SaveCheckKind.LayoutMismatch, $"[B] type {kind.Type}");
        if (kind.Number == 0) return Reject(SaveCheckKind.EmptySave, "[B]=0");
        if (kind.Number is not (1 or 2)) return Reject(SaveCheckKind.LayoutMismatch, $"[B]={kind.Number}");

        var status = snap.Cells[b + OffStatus];
        if (status.Type != TypeUInt) return Reject(SaveCheckKind.LayoutMismatch, $"[B+2] type {status.Type}");
        if (status.Number != 0) return new SaveCheck(SaveCheckKind.Blocked, null, status.Number, $"[B+2]={status.Number}");

        var floorCell = snap.Cells[b + OffFloor];
        if (!IsStringType(floorCell.Type)) return Reject(SaveCheckKind.LayoutMismatch, $"[B+3] type {floorCell.Type}");
        if (floorCell.Text == null) return Reject(SaveCheckKind.Unreadable, "[B+3] text unreadable");
        if (ParseFloorText(floorCell.Text, floorSuffix) is not { } floor)
            return Reject(SaveCheckKind.Unreadable, $"[B+3] \"{floorCell.Text}\"");

        // 存檔只停在每 10 層的起點；不是 10N+1 表示語意和預期不同。
        if ((floor - 1) % 10 != 0 || floor < 1)
            return new SaveCheck(SaveCheckKind.Unreadable, floor, 0, $"[B+3] floor {floor} is not 10N+1");
        return IsFarmableFloor(floor)
            ? new SaveCheck(SaveCheckKind.Pass, floor, 0, "")
            : new SaveCheck(SaveCheckKind.UnsupportedFloor, floor, 0, $"floor {floor}");
    }

    private static SaveCheck Reject(SaveCheckKind kind, string detail) => new(kind, null, 0, detail);

    /// <summary>診斷行本體（不含前綴）：只含 <see cref="ReadIndices"/> 的格。</summary>
    public static string DiagLine(SaveSlotSnapshot? snap, int slot, SaveCheck result)
    {
        var sb = new StringBuilder();
        sb.Append($"格數 {snap?.Count.ToString() ?? "?"}，選第 {slot + 1} 格；");
        if (snap != null)
        {
            foreach (var idx in ReadIndices())
            {
                if (!snap.Cells.TryGetValue(idx, out var v)) continue;
                sb.Append($"[{idx}]={v.Type}:");
                sb.Append(IsStringType(v.Type) ? (v.Text == null ? "<unreadable>" : $"\"{v.Text}\"") : v.Number.ToString());
                if (idx >= BlockBase && (idx - BlockBase) % BlockStride == OffJobIcon && v.Type == TypeInt && v.Number >= JobIconBase)
                    sb.Append($"(job {v.Number - JobIconBase})");
                sb.Append(' ');
            }
        }

        sb.Append($"→ {result.Kind}");
        if (result.Floor is { } f) sb.Append($" floor={f}");
        if (result.Detail.Length > 0) sb.Append($"（{result.Detail}）");
        return sb.ToString();
    }
}
