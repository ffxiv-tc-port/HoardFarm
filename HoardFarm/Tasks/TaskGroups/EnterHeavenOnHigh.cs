using System;
using System.Collections;
using Dalamud.Game.ClientState.Conditions;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HoardFarm.Data;
using HoardFarm.Tasks.Base;
using HoardFarm.Utils;

#pragma warning disable CS8974 // Converting method group to non-delegate type

namespace HoardFarm.Tasks.TaskGroups;

public class EnterHeavenOnHigh : IBaseTaskGroup
{
    // 「進入任務」確認框只在本組選完存檔後這段時間內按；別的排隊跳出來的同一種框一律不碰。
    private const long ConfirmWindowMs = 30_000;
    private long saveSelectedAt = -1;
    // 存檔格只送給這一輪自己按「進入」叫出的存檔視窗：重置／轉換存檔模式的同一扇視窗會多讀一格參數。
    private bool enterPressed;
    private bool closeLogged;
    // 存檔視窗的值還沒填好時最多等這麼久，之後當成讀不到而停下；-1＝還沒開始等。
    private const long SaveCheckGraceMs = 3_000;
    private long saveCheckSince = -1;
    private readonly InteractObjectTask interactKyusei = new(KyuseiDataId);

    public unsafe ArrayList GetTaskList()
    {
        var result = new ArrayList();
        TryGetAddonByName<AtkUnitBase>("DeepDungeonSaveData", out var save);

        result.Add(WaitForYesAlreadyDisabledTask);
        if (save != null)
            result.Add(CloseForeignSave);
        result.Add(InteractUnlessMenuOpen);
        result.Add(EnterDuty);
        result.Add(SelectSave);
        // 沒選存檔就不會有團滅確認框，不必等滿時限。
        result.Add(new SelectYesnoTask(ConfirmPartyKoMessageId, () => saveSelectedAt < 0 || KoPromptPassed()));
        result.Add(ConfirmDuty);
        result.Add(WaitTillDutyReady);
        return result;
    }
    
    // 關掉之後，選單要嘛回到上一層、要嘛整段對話結束；兩者之一成立才往下走。
    private unsafe bool? CloseForeignSave()
    {
        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonSaveData", out var save))
        {
            if (IsAddonReady(save) && EzThrottler.Throttle("HoardFarm.CloseForeignSave", 1000))
            {
                if (!closeLogged)
                    PluginLog.Information("[HoardFarm] 存檔視窗不是這一輪按「進入」叫出的，先關掉重來");
                closeLogged = true;
                save->Close(true);
            }

            return false;
        }

        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonMenu", out var menu)) return IsAddonReady(menu);
        return !Svc.Condition[ConditionFlag.OccupiedInQuestEvent];
    }

    private unsafe bool? InteractUnlessMenuOpen()
        => TryGetAddonByName<AtkUnitBase>("DeepDungeonMenu", out _) || interactKyusei.Run() == true;

    private unsafe bool? EnterDuty()
    {
        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonMenu", out var menu) && IsAddonReady(menu))
        {
            Callback.Fire(menu, true, 0);
            enterPressed = true;
            return true;
        }

        return false;
    }
    
    private unsafe bool? SelectSave()
    {
        if (!enterPressed)
        {
            PluginLog.Information("[HoardFarm] 這一輪沒按到「進入」，不對存檔視窗送存檔格");
            return true;
        }

        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonSaveData", out var menu) && IsAddonReady(menu))
        {
            var slot = Config.HoardModeSave;
            var snap = SaveSlotReader.Snapshot(menu);
            var check = SaveSlotCheck.Decide(snap, slot, SaveSlotReader.TitleExpected, SaveSlotReader.FloorSuffix);
            var now = Environment.TickCount64;
            if (check.Kind == SaveCheckKind.NotReady)
            {
                if (saveCheckSince < 0)
                    saveCheckSince = now;
                if (!RunGuards.ElapsedAtLeast(saveCheckSince, now, SaveCheckGraceMs))
                    return false;
                check = check with { Kind = SaveCheckKind.Unreadable };
            }

            PluginLog.Information($"[HoardFarm] 存檔視窗讀值：{SaveSlotCheck.DiagLine(snap, slot, check)}");
            if (check.Kind != SaveCheckKind.Pass)
            {
                HoardService.StopOnSaveCheck(SaveCheckMessage(check, slot));
                return true;
            }

            Callback.Fire(menu, true, slot);
            saveSelectedAt = now;
            return true;
        }

        return false;
    }

    private static string SaveCheckMessage(SaveCheck check, int slot)
    {
        var n = slot + 1;
        return check.Kind switch
        {
            SaveCheckKind.EmptySave => string.Format(Strings.HoardFarm_SaveCheck_Empty, n),
            SaveCheckKind.UnsupportedFloor => string.Format(Strings.HoardFarm_SaveCheck_Floor, n, check.Floor),
            SaveCheckKind.Blocked => string.Format(Strings.HoardFarm_SaveCheck_Blocked, n, check.Status),
            SaveCheckKind.LayoutMismatch => string.Format(Strings.HoardFarm_SaveCheck_Layout, n, check.Detail),
            _ => string.Format(Strings.HoardFarm_SaveCheck_Unreadable, n, check.Detail),
        };
    }

    private unsafe bool? ConfirmDuty()
    {
        if (saveSelectedAt < 0 || Environment.TickCount64 - saveSelectedAt > ConfirmWindowMs)
            return true;

        if (FlowGates.DutyConfirmPassed(Svc.Condition[ConditionFlag.WaitingForDuty], LoadingScreen(), Svc.Condition[ConditionFlag.BoundByDuty]))
            return true;

        if (TryGetAddonByName<AtkUnitBase>("ContentsFinderConfirm", out var menu) && IsAddonReady(menu))
        {
            Callback.Fire(menu, true, 8);
            return true;
        }

        return false;
    }
    
    private static bool KoPromptPassed()
        => FlowGates.PartyKoPromptPassed(Svc.Condition[ConditionFlag.InDutyQueue], Svc.Condition[ConditionFlag.WaitingForDuty],
                                         LoadingScreen(), Svc.Condition[ConditionFlag.BoundByDuty]);

    private static bool LoadingScreen()
        => Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];

    private static bool? WaitTillDutyReady()
    {
        if (InHoH && Player.Interactable && NotBusy())
        {
            EnqueueWaitImmediate(1000);
            return true;
        }

        return false;
    }

}
