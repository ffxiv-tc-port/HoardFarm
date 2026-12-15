using System;
using System.Linq;
using System.Numerics;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using HoardFarm.IPC;
using HoardFarm.Tasks.Base;

namespace HoardFarm.Tasks;

// territory 有值時，人不在那一區就直接略過（座標只在那一區有意義；例如傳送沒成功時不要在別區亂走）。
public class PathfindTask(Vector3 targetPosition, bool sprint = false, float toleranceDistance = 3f, uint? territory = null)
    : BaseTask
{
    // 比照 InteractObjectTask：走不到的目標算完路、停在半路後，不要每幀重送尋路。
    private const long ResendMs = 2000;
    private long lastRequestAt = -1;

    public override unsafe bool? Run()
    {
        if (territory.HasValue && Player.Territory != territory.Value)
            return true;

        if (targetPosition.Distance(Player.Position) <= toleranceDistance)
        {
            NavmeshIPC.PathStop();
            return true;
        }
        
        if (sprint && Player.Status.All(e => e.StatusId != 50) && SprintCD == 0 
                   && ActionManager.Instance()->GetActionStatus(ActionType.GeneralAction, 4) == 0)
        {
            if (EzThrottler.Throttle("Sprint"))
            {
                ActionManager.Instance()->UseAction(ActionType.GeneralAction, 4);
            }
        }
        
        if (NavmeshIPC.PathfindInProgress() || NavmeshIPC.PathIsRunning() || IsMoving()) return false;

        var now = Environment.TickCount64;
        if (lastRequestAt >= 0 && now - lastRequestAt < ResendMs) return false;
        lastRequestAt = now;
        NavmeshIPC.PathfindAndMoveTo(targetPosition, false);
        NavmeshIPC.EnsureAlignCamera();
        
        return false;
    }
}
