using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using ECommons.DalamudServices;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using HoardFarm.Data;
using HoardFarm.IPC;
using HoardFarm.Model;
using HoardFarm.Tasks;
using HoardFarm.Tasks.TaskGroups;
using HoardFarm.Utils;
using Lumina.Excel.Sheets;

namespace HoardFarm.Service;

public class HoardFarmService : IDisposable
{
    private readonly string hoardFoundMessage;
    private readonly string noHoardMessage;
    private readonly Dictionary<uint, MapObject> objectPositions = new();
    private readonly string senseHoardMessage;
    private readonly List<uint> visitedObjectIds = [];
    public bool FinishRun;
    // 使用者下的「這一趟跑完再停」；進場的 Reset 不清它，只在開始／停止時清。
    private bool stopAfterRunRequested;
    private bool hoardAvailable;

    private bool hoardFound;
    // volatile：IsRunning 會從 IPC（任何執行緒）讀；寫入仍只在 framework 執行緒。
    private volatile bool hoardModeActive;
    public string HoardModeError = "";

    public string HoardModeStatus = "";
    private Vector3 hoardPosition = Vector3.Zero;
    // 只由遊戲的兩則訊息（有／沒有寶藏）設成 true；送出不算答案。
    private bool intuitionUsed;
    private int intuitionSends;
    private long intuitionFiredAt = -1;
    // 這一層的趟數已算過；和 leaveDecided 分開，取消退出後再退時不重算。
    private bool runCounted;
    // 已排的退出是「感知寶藏沒回應」排的、還在退出前等待中：晚到的「有寶藏」可以取消它。
    private bool leaveCancellable;
    // 每層只決定一次「找到寶藏後用魔石還是隱形」；魔石確認用掉後這一層移動時不再補隱形。
    private bool hoardCoverChosen;
    private bool magiciteCoverUsed;
    private DateTime magiciteTaskUntil = DateTime.MinValue;
    // 已排了退出（含退出前的固定等待）；之後到換層為止，戰鬥中不再自動用魔石。
    private bool leaveDecided;
    private DateTime lastTick = DateTime.Now;
    private bool movingToHoard;

    private volatile bool running;
    // 按開始時人已經在天之御柱裡＝那一趟是使用者自己進的；離開天之御柱之前，出錯也不替他放棄任務。
    private bool startedInUserRun;
    // 進場前的重試輪數；換區（含進出天之御柱）與開始時歸零。
    private readonly ProgressWatch progress = new();
    private const long NavmeshGoneStopMs = 10_000;
    private long navmeshGoneSince = -1;
    private const long StatusWindowWaitMs = 10_000;
    private long statusWindowWaitSince = -1;
    private DateTime runStarted;
    private bool safetyUsed;
    private bool searchMode;
    public int SessionFoundHoards;
    public int SessionRuns;
    public int SessionTime;

    // 每種寶藏訊息×頻道值只記一次 log；只在框架執行緒用。
    private static readonly HashSet<string> LoggedChatTypes = [];

    // 由 IPC（任何執行緒）寫入、framework 執行緒在下一幀取走；null＝沒有待處理的外部停止。
    private string? pendingExternalStop;

    public HoardFarmService()
    {
        hoardFoundMessage = LogMessageText(HoardFoundLogMessageId);
        senseHoardMessage = LogMessageText(SenseHoardLogMessageId);
        noHoardMessage = LogMessageText(NoHoardLogMessageId);

        ClientState.TerritoryChanged += OnMapChange;
        ClientState.Logout += OnLogout;

        Framework.Update += OnTick;
    }

    // 列不存在時回空字串；空字串永遠不會被當成命中（見 OnChatMessage）。
    private static string LogMessageText(uint rowId)
    {
        var row = DataManager.GetExcelSheet<LogMessage>().GetRowOrDefault(rowId);
        return row == null ? "" : NormalizeGameText(row.Value.Text.ToDalamudString().GetText());
    }

    public bool HoardMode
    {
        get => hoardModeActive;
        set
        {
            // 設成原本的值不重來：重複開始會把聊天處理器掛兩次，停止時只拆得掉一個。
            if (value == hoardModeActive) return;
            hoardModeActive = value;
            if (hoardModeActive)
                EnableFarm();
            else
                DisableFarm();
        }
    }

    /// <summary>
    /// 自動流程是否在跑（按開始後到停止／跑完為止，含進出天之御柱之間的空檔）。
    /// 任何執行緒都可以讀：只讀兩個 volatile 欄位，不碰任務佇列與遊戲物件。
    /// </summary>
    public bool IsRunning => hoardModeActive || running;

    public void Dispose()
    {
        if (hoardModeActive || running)
            StopAll(Strings.HoardFarm_StopReason_Unload);

        ClientState.TerritoryChanged -= OnMapChange;
        ClientState.Logout -= OnLogout;
        Framework.Update -= OnTick;
    }

    /// <summary>任何執行緒都可以呼叫；在 framework 執行緒上當場停，否則排到下一幀。</summary>
    public void RequestStopAll(string? source)
    {
        var label = string.IsNullOrWhiteSpace(source) ? "?" : source.Trim();
        if (Framework.IsInFrameworkUpdateThread)
        {
            StopAll(label);
            return;
        }

        Interlocked.Exchange(ref pendingExternalStop, label);
    }

    /// <summary>立刻停下所有動作（不等這一趟跑完）。只在 framework 執行緒呼叫。</summary>
    public void StopAll(string reason)
    {
        var wasRunning = hoardModeActive || running;
        if (wasRunning)
        {
            hoardModeActive = false;
            DisableFarm();
            HoardModeStatus = string.Format(Strings.HoardFarm_Status_Stopped, reason);
        }
        else if (TaskManager.IsBusy)
        {
            // 沒在跑時佇列應該是空的；急停寧可多清一次，但不重設狀態、不存檔、不改狀態列。
            TaskManager.Abort();
        }

        PluginLog.Information($"[HoardFarm] 全部停止（{reason}）：{(wasRunning ? "原本在跑，已中止任務佇列與導航" : "原本就沒在跑")}");
    }

    private void DisableFarm()
    {
        var wasRunning = running;
        running = false;
        stopAfterRunRequested = false;
        TaskManager.Abort();
        HoardModeStatus = "";
        ChatGui.ChatMessage -= OnChatMessage;
        Reset();
        SaveStatsIfChanged();

        // 沒在跑時不碰 vnavmesh：那時的導航是別的插件或使用者自己的。
        if (wasRunning)
            NavmeshIPC.StopOwn();

        // 停止、急停、跑完、卸載都經過這裡；沒切過就不碰。
        NavmeshIPC.RestoreAlignCamera();

        EnableIfNeeded();
    }

    private void OnLogout(int type, int code)
    {
        if (hoardModeActive || running)
            StopAll(Strings.HoardFarm_StopReason_Logout);
    }

    private void EnableFarm()
    {
        Reset();
        stopAfterRunRequested = false;
        SessionTime = 0;
        SessionRuns = 0;
        SessionFoundHoards = 0;
        startedInUserRun = InHoHDuty;
        progress.Reset();
        navmeshGoneSince = -1;
        running = true;
        HoardModeStatus = Strings.HoardFarm_Status_Running;
        HoardModeError = "";
        ChatGui.ChatMessage += OnChatMessage;
        NoticeIfBossModAiOn();
    }

    // 簽章逐字對應 BossmodReborn 的 BossMod.AI.IsEnabled() -> bool。
    private ICallGateSubscriber<bool>? bmrAiIsEnabled;

    // 只在開始時提示一次；刻意不替使用者關 BMR 的 AI（要不要關由使用者決定）。
    private void NoticeIfBossModAiOn()
    {
        bool aiOn;
        try
        {
            bmrAiIsEnabled ??= PluginInterface.GetIpcSubscriber<bool>("BossMod.AI.IsEnabled");
            aiOn = bmrAiIsEnabled.InvokeFunc();
        }
        catch (IpcNotReadyError)
        {
            PluginLog.Information("[HoardFarm] 開始時沒檢查 BMR 的 AI：BossModReborn 沒載入（BossMod.AI.IsEnabled 未就緒）");
            return;
        }
        catch (Exception ex)
        {
            PluginLog.Information($"[HoardFarm] 開始時沒檢查 BMR 的 AI：問 BossMod.AI.IsEnabled 失敗（{ex.GetType().Name}：{ex.Message}）");
            return;
        }

        if (!aiOn) return;
        PluginLog.Information("[HoardFarm] 開始時 BMR 的 AI 開著，已在聊天欄提示可能搶移動");
        ChatGui.Print($"[HoardFarm] {Strings.HoardFarm_BossModAiOnNotice}");
    }

    /// <summary>這一趟跑完（回到紅玉海）再停；沒在跑時不做事。只在 framework 執行緒呼叫。</summary>
    public void RequestFinishRun()
    {
        if (hoardModeActive) stopAfterRunRequested = true;
    }

    // 累計統計只在真的變了才存：Dalamud 存設定是主執行緒同步落盤。
    private bool statsDirty;

    private void SaveStatsIfChanged()
    {
        if (!statsDirty) return;
        statsDirty = false;
        Config.Save();
    }

    private void Reset()
    {
        intuitionUsed = false;
        intuitionSends = 0;
        intuitionFiredAt = -1;
        statusWindowWaitSince = -1;
        runCounted = false;
        leaveCancellable = false;
        hoardCoverChosen = false;
        magiciteCoverUsed = false;
        magiciteTaskUntil = DateTime.MinValue;
        leaveDecided = false;
        hoardFound = false;
        hoardPosition = Vector3.Zero;
        movingToHoard = false;
        hoardAvailable = false;
        searchMode = false;
        visitedObjectIds.Clear();
        FinishRun = false;
        safetyUsed = false;
        objectPositions.Clear();
        runStarted = DateTime.Now;
    }

    private bool SearchLogic()
    {
        HoardModeStatus = Strings.HoardFarm_Status_Searching;

        if (!TaskManager.IsBusy)
        {
            if (!objectPositions.Where(e => !visitedObjectIds.Contains(e.Value.ObjectId))
                                .Where(e => ChestIDs.Contains(e.Value.DataId))
                                .OrderBy(e => e.Value.Position.Distance(Player.Position))
                                .Select(e => e.Value)
                                .TryGetFirst(out var next))
            {
                if (!objectPositions.Where(e => !visitedObjectIds.Contains(e.Value.ObjectId))
                                    .OrderBy(e => e.Value.Position.Distance(Player.Position))
                                    .Select(e => e.Value)
                                    .TryGetFirst(out next))
                {
                    // We should never reach here normally .. but "never" is still a chance > 0% ;)
                    LeaveDuty(Strings.HoardFarm_Status_Unreachable);
                    return true;
                }
            }

            visitedObjectIds.Add(next!.ObjectId);
            Enqueue(new PathfindTask(next.Position, true), 60 * 1000,
                    string.Format(Strings.HoardFarm_Status_SearchingObject, next.ObjectId));
        }

        FindHoardPosition();
        if (hoardPosition != Vector3.Zero)
        {
            NavmeshIPC.PathStop();
            TaskManager.Abort();
            return true;
        }

        return false;
    }

    private void OnTick(IFramework framework)
    {
        var external = Interlocked.Exchange(ref pendingExternalStop, null);
        if (external != null)
            StopAll(external);

        if (!running || DateTime.Now - lastTick < TimeSpan.FromSeconds(1))
            return;

        lastTick = DateTime.Now;

        // 第 31 層以後的地區沒有任何分支接手；不看佇列忙不忙，進場那一串還在等也要停。
        if (RunGuards.IsUnsupportedHoHTerritory(Player.Territory))
        {
            StopOnUnsupportedFloor();
            return;
        }

        SessionTime++;
        Config.OverallTime++;
        statsDirty = true;

        // 卸載期間下面的安全檢查都不跑；重載只要幾秒，真的不見了才停。
        var now = Environment.TickCount64;
        if (PluginInstalled(NavmeshIPC.Name))
            navmeshGoneSince = -1;
        else if (navmeshGoneSince < 0)
            navmeshGoneSince = now;
        else if (RunGuards.ElapsedAtLeast(navmeshGoneSince, now, NavmeshGoneStopMs))
        {
            StopOnNavmeshGone();
            return;
        }

        if (!NavmeshIPC.NavIsReady())
        {
            HoardModeStatus = Strings.HoardFarm_Status_WaitingNavmesh;
            return;
        }

        // 這份位置表只給天之御柱裡的搜尋模式用；紅玉海久等時不累積。
        if (InHoH)
            UpdateObjectPositions();
        SafetyChecks();

        // searchMode 只在進天之御柱時重置；逾時或死亡退出後回到紅玉海時它還是 true。
        if (searchMode && InHoH && hoardPosition == Vector3.Zero)
        {
            if (!SearchLogic())
                return;
        }

        if (!TaskManager.IsBusy && hoardModeActive)
        {
            if (CheckDone() && !FinishRun)
            {
                FinishRun = true;
                return;
            }

            if (Player.Territory == HoHMapId1)
            {
                Error(Strings.HoardFarm_Status_Error_Unprepared);
                return;
            }

            if (RunGuards.ShouldStopOutsideRun(FinishRun || stopAfterRunRequested, InHoHDuty, EnteringOrLoading()))
            {
                PluginLog.Information($"[HoardFarm] 已達停止條件、人不在天之御柱也不在進場途中（地區 {Player.Territory}），直接停，不必走回九星旁");
                HoardMode = false;
                HoardModeStatus = Strings.HoardFarm_Status_Finished;
                return;
            }

            // 人在紅玉海但離九星太遠時也要走過去，否則沒有任何分支會接手。
            if (!InHoH && NotBusy() && !KyuseiInteractable())
            {
                if (StopIfNoProgress(Strings.HoardFarm_Status_MoveToHoH)) return;
                HoardModeStatus = Strings.HoardFarm_Status_MoveToHoH;
                Enqueue(new MoveToHoHTask());
                EnqueueWait(1000);
            }

            if (InRubySea && NotBusy() && KyuseiInteractable())
            {
                if (FinishRun || stopAfterRunRequested)
                {
                    HoardMode = false;
                    HoardModeStatus = Strings.HoardFarm_Status_Finished;
                    return;
                }

                if (CheckRetainersReturned())
                {
                    StopForRetainers();
                    return;
                }

                // 已經在任務搜尋器排別的任務時不進場，等它排完或取消。
                if (Svc.Condition[ConditionFlag.InDutyQueue])
                {
                    HoardModeStatus = Strings.HoardFarm_Status_InDutyQueue;
                    return;
                }

                if (StopIfNoProgress(Strings.HoardFarm_Status_EnteringHoH)) return;
                HoardModeStatus = Strings.HoardFarm_Status_EnteringHoH;
                Enqueue(new EnterHeavenOnHigh());
            }

            if (InHoH && NotBusy())
            {
                if (!intuitionUsed)
                {
                    if (intuitionSends == 0)
                    {
                        // 魔陶器有沒有是讀狀態視窗判斷的：視窗沒就緒時先叫出來等，不要誤報「準備不足」。
                        if (!WaitForStatusWindow()) return;
                        if (!CheckMinimalSetup())
                        {
                            Error(
                                Strings.HoardFarm_Status_Error_MinimalSetup);
                            return;
                        }
                    }

                    StepIntuition();
                }
                else
                {
                    if (hoardAvailable)
                    {
                        FindHoardPosition();

                        if (hoardPosition != Vector3.Zero)
                        {
                            if (!movingToHoard)
                            {
                                // if (!Concealment)
                                // {
                                //     Enqueue(new UsePomanderTask(Pomander.Concealment, false), "Use Concealment");
                                // }
                                // 魔石失敗時不必另外排隱形：移動中的 SafetyChecks 會照舊補。
                                if (TryStartHoardMagicite(false))
                                    return;
                                Enqueue(new PathfindTask(hoardPosition, true, 1.5f), 60 * 1000, "Move to Hoard");
                                movingToHoard = true;
                                HoardModeStatus = Strings.HoardFarm_Status_MoveToHoard;
                            }
                        }
                        else
                        {
                            if (Config.HoardFarmMode == Configuration.HoardFarmModeSafety)
                            {
                                LeaveDuty(Strings.HoardFarm_Status_Leaving, Config.LeaveDelayAfterIntuition, "安全模式：看不到寶藏位置、不搜尋");
                                return;
                            }

                            if (!hoardFound)
                            {
                                if (!TryStartHoardMagicite(true))
                                    Enqueue(new UsePomanderTask(Pomander.Concealment), "Use Concealment");
                                searchMode = true;
                                return;
                            }
                        }

                        if (hoardFound)
                        {
                            LeaveDuty(Strings.HoardFarm_Status_Leaving, Config.LeaveDelayAfterHoard, "挖到寶藏");
                        }
                    }
                    else
                        LeaveDuty(Strings.HoardFarm_Status_Leaving, Config.LeaveDelayAfterIntuition, "這一層沒有寶藏");
                }
            }
        }
    }

    // 送出感知寶藏後只等遊戲的訊息；沒來就隔一段時間重送，用盡才當逾時退出（晚到的「有寶藏」仍可取消）。
    private void StepIntuition()
    {
        var sinceFired = intuitionFiredAt < 0 ? -1 : Environment.TickCount64 - intuitionFiredAt;
        switch (RunGuards.NextIntuitionStep(intuitionSends, sinceFired, CanUsePomander(Pomander.Intuition)))
        {
            case RunGuards.IntuitionStep.Send:
                if (intuitionSends > 0)
                    PluginLog.Information($"[HoardFarm] 感知寶藏送出後 {(sinceFired < 0 ? "?" : (sinceFired / 1000.0).ToString("0.0"))} 秒沒收到遊戲回應，重送（第 {intuitionSends + 1}/{RunGuards.IntuitionMaxSends} 次）");
                intuitionSends++;
                var floorRun = runStarted;
                Enqueue(new UsePomanderTask(Pomander.Intuition, onFired: () =>
                {
                    if (runStarted == floorRun) intuitionFiredAt = Environment.TickCount64;
                }), "Use Intuition");
                break;
            case RunGuards.IntuitionStep.GiveUp:
                if (!leaveDecided)
                    PluginLog.Information($"[HoardFarm] 感知寶藏排了 {intuitionSends} 次都沒收到遊戲回應（有／沒有寶藏的訊息都沒來），當作逾時退出這一層");
                LeaveDuty(Strings.HoardFarm_Status_IntuitionNoAnswer, Config.LeaveDelayAfterIntuition, "感知寶藏沒有回應", true);
                break;
        }
    }

    /// <summary>回 true＝狀態視窗已就緒；false＝還在等（已叫出），或等太久已走 Error。</summary>
    private bool WaitForStatusWindow()
    {
        if (StatusWindowReady())
        {
            statusWindowWaitSince = -1;
            return true;
        }

        var now = Environment.TickCount64;
        if (statusWindowWaitSince < 0)
        {
            statusWindowWaitSince = now;
            PluginLog.Information("[HoardFarm] 深層迷宮狀態視窗沒開或還沒就緒，先叫出來再檢查魔陶器");
        }
        else if (RunGuards.ElapsedAtLeast(statusWindowWaitSince, now, StatusWindowWaitMs))
        {
            PluginLog.Information($"[HoardFarm] 叫出深層迷宮狀態視窗後等了 {StatusWindowWaitMs / 1000} 秒仍沒就緒，無法判斷魔陶器");
            Error(string.Format(Strings.HoardFarm_Status_Error_StatusWindow, StatusWindowWaitMs / 1000));
            return false;
        }

        if (EzThrottler.Throttle("OpenDeepDungeonStatus", 2000))
            ShowStatusWindow();
        HoardModeStatus = Strings.HoardFarm_Status_WaitingStatusWindow;
        return false;
    }

    /// <summary>這一層已送過感知寶藏（不論遊戲有沒有回答）；逾時、倒地、補隱形這些安全檢查從這時起生效。</summary>
    private bool IntuitionAttempted => intuitionUsed || intuitionSends > 0;

    private void SafetyChecks()
    {
        if (InHoH && IntuitionAttempted)
        {
            // 退出那一串還在佇列裡就不再中止重排；跑完仍在層內（退出被擋）時才再送一次。
            if (DateTime.Now.Subtract(runStarted).TotalSeconds > 130 && !Svc.Condition[ConditionFlag.InCombat]
                && !(leaveDecided && TaskManager.IsBusy))
            {
                TaskManager.Abort();
                NavmeshIPC.PathStop();
                LeaveDuty(Strings.HoardFarm_Status_Timeout);
                return;
            }

            if (IsMoving())
            {
                if (!Concealment)
                {
                    // 魔石掩護過的這一層不補隱形；咒印解除仍只在「沒有隱形魔陶器」時才用。
                    if (CanUsePomander(Pomander.Concealment))
                    {
                        if (!magiciteCoverUsed && EzThrottler.Check("Concealment"))
                        {
                            EzThrottler.Throttle("Concealment", 2000);
                            new UsePomanderTask(Pomander.Concealment, false).Run();
                            return; // start next iteration
                        }
                    }
                    else if (CanUsePomander(Pomander.Safety) && !safetyUsed && EzThrottler.Check("Concealment"))
                    {
                        if (EzThrottler.Check("Safety"))
                        {
                            EzThrottler.Throttle("Safety", 2000);
                            new UsePomanderTask(Pomander.Safety, false).Run();
                            safetyUsed = true;
                            return; // start next iteration
                        }
                    }
                }
            }

            if (Svc.Condition[ConditionFlag.InCombat])
            {
                if (DateTime.Now >= magiciteTaskUntil && CanUseMagicite() && EzThrottler.Check("Magicite"))
                {
                    EzThrottler.Throttle("Magicite", 6000);
                    if (leaveDecided)
                        PluginLog.Information("[HoardFarm] 已決定退出，戰鬥中不自動用魔石");
                    else
                        new UseMagiciteTask().Run();
                }
            }

            // 同逾時分支：倒地期間每秒都會走到這裡，佇列裡已有退出就不再疊一組。
            if (Svc.Condition[ConditionFlag.Unconscious] && !(leaveDecided && TaskManager.IsBusy))
                LeaveDuty(Strings.HoardFarm_Status_PlayerDied);
        }
    }

    /// <summary>
    /// 找到寶藏後、要用隱形之前呼叫；每層只決定一次。回 true＝已排魔石任務，這一幀不要再排別的。
    /// concealmentOnFail＝魔石沒用出去時由任務自己補排隱形（搜尋模式用；直接走向寶藏時交給 SafetyChecks）。
    /// </summary>
    private unsafe bool TryStartHoardMagicite(bool concealmentOnFail)
    {
        if (hoardCoverChosen) return false;
        hoardCoverChosen = true;

        var dd = UseHoardMagiciteTask.DeepDungeon();
        var blocked = UseHoardMagiciteTask.BlockReason(dd);
        if (blocked != null)
        {
            PluginLog.Information($"[HoardFarm] 找到寶藏，不用魔石（{blocked}），用隱形");
            return false;
        }

        var slot = MagicitePicker.PickSlot(dd->Magicite)!.Value;
        PluginLog.Information(
            $"[HoardFarm] 找到寶藏，先用魔石「{UseHoardMagiciteTask.MagiciteName(dd->Magicite[slot])}」而不用隱形（三格＝[{dd->Magicite[0]}, {dd->Magicite[1]}, {dd->Magicite[2]}]）");
        HoardModeStatus = Strings.HoardFarm_Status_UsingMagicite;
        magiciteTaskUntil = DateTime.Now.AddSeconds(45);
        var floorRun = runStarted;
        Enqueue(new UseHoardMagiciteTask(used =>
        {
            if (runStarted != floorRun) return;
            magiciteCoverUsed = used;
            magiciteTaskUntil = DateTime.MinValue;
        }, concealmentOnFail), 45 * 1000, "Use Magicite");
        return true;
    }

    private void UpdateObjectPositions()
    {
        foreach (var gameObject in ObjectTable)
        {
            var id = gameObject.EntityId;
            if (!objectPositions.ContainsKey(id))
                objectPositions[id] = new MapObject(id, gameObject.BaseId, gameObject.Position);
        }
    }

    private bool CheckRetainersReturned()
    {
        return Config.DoRetainers
               && RetainerApi.Ready
               && RetainerService.CheckRetainersDone(Config.RetainerMode == Configuration.RetainerModeAllDone)
               && RetainerScv.CanRunRetainer();
    }

    // 停在紅玉海、還沒進場的那一刻；走一般停止流程，之後要使用者自己再按開始。
    // 刻意不替使用者開 AutoRetainer、不寫它的設定、不前往傳喚鈴：那是事件驅動的接手鏈（市場自動化紅線灰區）。
    private void StopForRetainers()
    {
        PluginLog.Information($"[HoardFarm] 僱員已回來（{(Config.RetainerMode == Configuration.RetainerModeAllDone ? "全部" : "任一")}），停在紅玉海並提示使用者");
        HoardMode = false;
        HoardModeStatus = Strings.HoardFarm_Status_RetainersReturned;
        ChatGui.Print($"[HoardFarm] {Strings.HoardFarm_RetainersReturnedNotice}");
    }

    private bool CheckMinimalSetup()
    {
        if (!CanUsePomander(Pomander.Intuition)) return false;
        if (CanUsePomander(Pomander.Concealment)) return true;

        return CanUsePomander(Pomander.Safety) && CanUseMagicite();
    }

    /// <param name="delaySeconds">退出前固定等待秒數，0＝立刻。等待是佇列裡的一個任務，停止／急停的 Abort 會連它一起清掉。</param>
    /// <param name="why">只用於等待那一行 log。</param>
    /// <param name="cancellableByLateHoard">等待期間收到「這一層似乎有寶藏」就取消這次退出；等待 0 秒時沒有可取消的空檔。</param>
    private void LeaveDuty(string message, int delaySeconds = 0, string? why = null, bool cancellableByLateHoard = false)
    {
        HoardModeStatus = message;
        if (!InHoHDuty) return;
        // 趟數只在這一層第一次決定退出時算；退出被擋（例如戰鬥中）而重送、或取消後再退時不再加。
        if (!runCounted)
        {
            SessionRuns++;
            Config.OverallRuns++;
            statsDirty = true;
            runCounted = true;
        }

        leaveDecided = true;

        delaySeconds = Math.Clamp(delaySeconds, 0, Configuration.LeaveDelayMax);
        leaveCancellable = cancellableByLateHoard && delaySeconds > 0;
        if (delaySeconds > 0)
        {
            PluginLog.Information($"[HoardFarm] {why ?? message}：退出前固定等 {delaySeconds} 秒");
            var until = DateTime.Now.AddSeconds(delaySeconds);
            Enqueue(() =>
            {
                var left = until - DateTime.Now;
                if (left <= TimeSpan.Zero)
                {
                    leaveCancellable = false;
                    return true;
                }
                HoardModeStatus = string.Format(Strings.HoardFarm_Status_LeavingIn, message, (int)Math.Ceiling(left.TotalSeconds));
                return false;
            }, (delaySeconds + 10) * 1000, "Wait before leaving");
        }

        Enqueue(new LeaveDutyTask());
    }

    private void Error(string message)
    {
        HoardModeStatus = Strings.HoardFarm_Status_Error;
        HoardModeError = message;
        if (startedInUserRun)
        {
            StopInUserRun(message);
            return;
        }

        FinishRun = true;
        leaveDecided = true;
        runCounted = true;
        Enqueue(new LeaveDutyTask());
    }

    private static bool EnteringOrLoading()
        => Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]
           || Svc.Condition[ConditionFlag.WaitingForDuty] || Svc.Condition[ConditionFlag.BoundByDuty];

    /// <summary>每排一輪「前往九星／進場」前呼叫；連續太多輪沒換區、沒進場、也沒更接近九星就停下並說明。回 true＝已停。</summary>
    private bool StopIfNoProgress(string step)
    {
        if (!progress.Round(KyuseiDistance())) return false;

        var rounds = progress.RoundsWithoutProgress;
        var notice = string.Format(Strings.HoardFarm_NoProgressNotice, rounds, step);
        PluginLog.Information($"[HoardFarm] 連續 {rounds} 輪「{step}」沒有進展（地區 {Player.Territory}，離九星 {KyuseiDistance()?.ToString("0.0") ?? "?"} 米），停止");
        StopAll(Strings.HoardFarm_StopReason_NoProgress);
        HoardModeError = notice;
        ChatGui.Print($"[HoardFarm] {notice}");
        return true;
    }

    private void StopOnNavmeshGone()
    {
        var seconds = NavmeshGoneStopMs / 1000;
        PluginLog.Information($"[HoardFarm] vnavmesh 已卸載超過 {seconds} 秒，停止（地區 {Player.Territory}，沒有退出任務）");
        StopAll(Strings.HoardFarm_StopReason_NavmeshGone);
        ChatGui.Print($"[HoardFarm] {string.Format(Strings.HoardFarm_NavmeshGoneNotice, seconds)}");
    }

    // 只停下並說明，不退出任務、不移動：要不要退出由使用者自己決定。
    private void StopOnUnsupportedFloor()
    {
        var territory = Player.Territory;
        var message = string.Format(Strings.HoardFarm_Status_Error_UnsupportedFloor, territory);
        StopAll(Strings.HoardFarm_StopReason_UnsupportedFloor);
        HoardModeStatus = Strings.HoardFarm_Status_Error;
        HoardModeError = message;
        PluginLog.Information($"[HoardFarm] 人在不支援的天之御柱地區 {territory}（第 31 層以後），已停止、沒有退出任務");
        ChatGui.Print($"[HoardFarm] {message.ReplaceLineEndings(" ")}");
    }

    /// <summary>選存檔前的檢查沒過：不送存檔格、不關存檔視窗、不移動，只停下並說明。只在 framework 執行緒呼叫。</summary>
    public void StopOnSaveCheck(string message)
    {
        var full = message + "\n" + Strings.HoardFarm_SaveCheck_Stopped;
        StopAll(Strings.HoardFarm_StopReason_SaveCheck);
        HoardModeStatus = Strings.HoardFarm_Status_Error;
        HoardModeError = full;
        PluginLog.Information($"[HoardFarm] 選存檔前的檢查沒過，已停止、沒有選存檔：{message.ReplaceLineEndings(" ")}");
        ChatGui.Print($"[HoardFarm] {full.ReplaceLineEndings(" ")}");
    }

    // 只停下並說明，不放棄任務：要不要退出由使用者自己決定。
    private void StopInUserRun(string message)
    {
        HoardModeError = message + "\n" + Strings.HoardFarm_Status_Error_NotLeaving;
        PluginLog.Information($"[HoardFarm] 按開始時人已在天之御柱（地區 {Player.Territory}），無法執行，停止且不退出這一趟：{message.ReplaceLineEndings(" ")}");
        // 先清 running：這一趟裡插件還沒送過導航，停止時不要取消使用者自己的 vnavmesh 路徑。
        running = false;
        HoardMode = false;
        HoardModeStatus = Strings.HoardFarm_Status_Error;
        ChatGui.Print($"[HoardFarm] {Strings.MainWindow_UnableToRun}{message.ReplaceLineEndings(" ")} {Strings.HoardFarm_Status_Error_NotLeaving}");
    }

    private void FindHoardPosition()
    {
        if (hoardPosition == Vector3.Zero &&
            ObjectTable.TryGetFirst(gameObject => gameObject.BaseId == AccursedHoardId, out var hoard))
            hoardPosition = hoard.Position;
    }

    private bool CheckDone()
    {
        switch (Config.StopAfterMode)
        {
            case Configuration.StopAfterRuns when SessionRuns >= Config.StopAfter:
            case Configuration.StopAfterHoards when SessionFoundHoards >= Config.StopAfter:
            case Configuration.StopAfterMinutes when SessionTime >= Config.StopAfter * 60:
                return true;
            default:
                return false;
        }
    }

    private void OnMapChange(ushort territoryType)
    {
        if (territoryType is not (HoHMapId1 or HoHMapId11 or HoHMapId21))
            startedInUserRun = false;
        progress.Reset();

        // 沒在跑時（使用者自己打天之御柱）不重設、不存檔、不改狀態列。
        if (running && territoryType is HoHMapId11 or HoHMapId21)
        {
            Reset();
            SaveStatsIfChanged();
            HoardModeStatus = Strings.HoardFarm_Status_Waiting;
        }
    }

    private void OnChatMessage(
        XivChatType type, int timestamp, ref SeString sender, ref SeString message, ref bool isHandled)
    {
        // 沒在跑時一律不理：這裡會中止任務佇列並排「退出任務」，停止後殘留的處理器會把使用者自己的那一趟退掉。
        if (!running) return;
        var text = NormalizeGameText(message.TextValue);
        if (text.Length == 0) return;
        if (!senseHoardMessage.Equals(text) && !noHoardMessage.Equals(text) && !hoardFoundMessage.Equals(text)) return;

        // 只排除玩家發話的頻道，不寫系統頻道白名單：寶藏訊息實際的頻道值還沒在台服量過，白名單寫錯＝永遠收不到。
        var raw = (int)type;
        if (RunGuards.IsPlayerChatChannel(raw))
        {
            if (LoggedChatTypes.Add($"player:{raw}"))
                PluginLog.Information($"[HoardFarm] 玩家頻道（{raw}）出現和寶藏訊息相同的文字，已忽略");
            return;
        }

        if (LoggedChatTypes.Add($"{raw}:{text}"))
            PluginLog.Information($"[HoardFarm] 寶藏訊息的頻道值 {raw}（0x{raw:X}）：「{text}」");

        if (senseHoardMessage.Equals(text))
        {
            intuitionUsed = true;
            hoardAvailable = true;
            HoardModeStatus = Strings.HoardFarm_Status_HoardFound;
            if (leaveCancellable)
            {
                leaveCancellable = false;
                leaveDecided = false;
                TaskManager.Abort();
                PluginLog.Information("[HoardFarm] 退出前才收到「這一層似乎有寶藏」，取消已排的退出，照常找寶藏");
            }
        }

        if (noHoardMessage.Equals(text))
        {
            intuitionUsed = true;
            hoardAvailable = false;
            TaskManager.Abort();
            LeaveDuty(Strings.HoardFarm_Status_NoHoard, Config.LeaveDelayAfterIntuition, "這一層沒有寶藏");
        }

        if (hoardFoundMessage.Equals(text))
        {
            hoardFound = true;
            SessionFoundHoards++;
            Config.OverallFoundHoards++;
            statsDirty = true;
            Achievements.Progress++;
            TaskManager.Abort();
            LeaveDuty(Strings.HoardFarm_Status_Done, Config.LeaveDelayAfterHoard, "挖到寶藏");
        }
    }

    private record MapObject(uint ObjectId, uint DataId, Vector3 Position);
}
