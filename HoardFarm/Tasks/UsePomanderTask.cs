using System;
using ECommons.Automation;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HoardFarm.Model;
using HoardFarm.Tasks.Base;

namespace HoardFarm.Tasks;

/// <param name="onFired">真的送出時呼叫一次（沒有這個魔陶器而略過時不呼叫）。</param>
public class UsePomanderTask(Pomander pomander, bool wait = true, Action? onFired = null) : BaseTask
{
    public override unsafe bool? Run()
    {
        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonStatus", out var addon) && IsAddonReady(addon))
        {
            if (CanUsePomander(pomander))
            {
                // 動畫鎖中遊戲會拒絕使用、不出任何訊息；等鎖解除再送。
                var am = ActionManager.Instance();
                if (am != null && am->AnimationLock > 0) return false;
                Callback.Fire(addon, true, 11, (int)pomander);
                onFired?.Invoke();
                if(wait)
                    EnqueueWaitImmediate(2000);
            }
            return true;
        }

        if (EzThrottler.Throttle("OpenDeepDungeonStatus", 2000)) {
            AgentDeepDungeonStatus.Instance()->AgentInterface.Show();
        }

        return false;
    }
}
