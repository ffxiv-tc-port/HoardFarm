﻿using Dalamud.Plugin.Ipc;
using ECommons;
using HoardFarm.Data;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace HoardFarm.IPC;

[SuppressMessage("ReSharper", "InconsistentNaming")]
public static class NavmeshIPC
{
    internal static readonly string Name = "vnavmesh";
    private static ICallGateSubscriber<bool>? _navIsReady;
    private static ICallGateSubscriber<object>? _navPathfindCancelAll;

    private static ICallGateSubscriber<object>? _pathStop;
    private static ICallGateSubscriber<bool>? _pathIsRunning;
    private static ICallGateSubscriber<bool>? _pathGetAlignCamera;
    private static ICallGateSubscriber<bool, object>? _pathSetAlignCamera;

    private static ICallGateSubscriber<Vector3, bool, bool>? _pathfindAndMoveTo;
    private static ICallGateSubscriber<bool>? _pathfindInProgress;

    // 帶擁有者的端點（vnavmesh 新版才有）：停止時只停自己送出的導航，不碰別的插件或使用者的。
    private static ICallGateSubscriber<Vector3, bool, string, bool>? _pathfindAndMoveToOwned;
    private static ICallGateSubscriber<string, bool>? _stopIfOwner;
    private static bool ownedFallbackNoticed;

    // 只建訂閱端、不需要 vnavmesh 已載入；呼叫時才由 Execute 判斷它在不在。
    internal static void Init()
    {
        try
        {
            _navIsReady = PluginInterface.GetIpcSubscriber<bool>($"{Name}.Nav.IsReady");
            _navPathfindCancelAll = PluginInterface.GetIpcSubscriber<object>($"{Name}.Nav.PathfindCancelAll");

            _pathStop = PluginInterface.GetIpcSubscriber<object>($"{Name}.Path.Stop");
            _pathIsRunning = PluginInterface.GetIpcSubscriber<bool>($"{Name}.Path.IsRunning");
            _pathGetAlignCamera = PluginInterface.GetIpcSubscriber<bool>($"{Name}.Path.GetAlignCamera");
            _pathSetAlignCamera = PluginInterface.GetIpcSubscriber<bool, object>($"{Name}.Path.SetAlignCamera");

            _pathfindAndMoveTo = PluginInterface.GetIpcSubscriber<Vector3, bool, bool>($"{Name}.SimpleMove.PathfindAndMoveTo");
            _pathfindInProgress = PluginInterface.GetIpcSubscriber<bool>($"{Name}.SimpleMove.PathfindInProgress");

            _pathfindAndMoveToOwned = PluginInterface.GetIpcSubscriber<Vector3, bool, string, bool>($"{Name}.SimpleMove.PathfindAndMoveToOwned");
            _stopIfOwner = PluginInterface.GetIpcSubscriber<string, bool>($"{Name}.Path.StopIfOwner");
        }
        catch (Exception ex) { ex.Log(); }
    }

    internal static T? Execute<T>(Func<T> func)
    {
        if (PluginInstalled(Name))
        {
            try
            {
                if (func != null)
                    return func();
            }
            catch (Exception ex) { ex.Log(); }
        }

        return default;
    }

    internal static void Execute(Action action)
    {
        if (PluginInstalled(Name))
        {
            try
            {
                action?.Invoke();
            }
            catch (Exception ex) { ex.Log(); }
        }
    }

    internal static void Execute<T>(Action<T> action, T param)
    {
        if (PluginInstalled(Name))
        {
            try
            {
                action?.Invoke(param);
            }
            catch (Exception ex) { ex.Log(); }
        }
    }

    internal static bool NavIsReady() => Execute(() => _navIsReady!.InvokeFunc());
    internal static void PathfindCancelAll() => Execute(_navPathfindCancelAll!.InvokeAction);

    internal static void PathStop() => Execute(_pathStop!.InvokeAction);
    internal static bool PathIsRunning() => Execute(() => _pathIsRunning!.InvokeFunc());
    internal static bool PathGetAlignCamera() => Execute(() => _pathGetAlignCamera!.InvokeFunc());
    internal static void PathSetAlignCamera(bool value) => Execute(_pathSetAlignCamera!.InvokeAction, value);
    // 只記「關→開是我們切的」；還原時已被別人關掉就不動。只在框架執行緒呼叫。
    private static bool alignCameraEnabledByUs;

    internal static void EnsureAlignCamera()
    {
        if (!PluginInstalled(Name) || PathGetAlignCamera()) return;
        PathSetAlignCamera(true);
        if (!alignCameraEnabledByUs)
            PluginLog.Information("[HoardFarm] vnavmesh 對齊鏡頭原本是關的，自動流程期間打開，停止時關回去");
        alignCameraEnabledByUs = true;
    }

    internal static void RestoreAlignCamera()
    {
        if (!alignCameraEnabledByUs) return;
        alignCameraEnabledByUs = false;
        if (!PluginInstalled(Name) || !PathGetAlignCamera()) return;
        PathSetAlignCamera(false);
        PluginLog.Information("[HoardFarm] 已把 vnavmesh 對齊鏡頭關回開始前的狀態");
    }

    private static string Owner => PluginInterface.InternalName;

    // 兩支都在才用帶擁有者的版本：只有一支時送出與停止會對不上擁有者。
    private static bool OwnedAvailable() => Execute(() => _pathfindAndMoveToOwned!.HasFunction && _stopIfOwner!.HasFunction);

    internal static void PathfindAndMoveTo(Vector3 pos, bool fly)
    {
        if (OwnedAvailable())
            Execute(() => _pathfindAndMoveToOwned!.InvokeFunc(pos, fly, Owner));
        else
            Execute(() => _pathfindAndMoveTo!.InvokeFunc(pos, fly));
    }

    /// <summary>流程停止時呼叫：只停自己送出的導航；vnavmesh 沒有帶擁有者的端點時退回全停（含別人的），並在聊天欄提示一次。</summary>
    internal static void StopOwn()
    {
        if (!PluginInstalled(Name)) return;
        if (OwnedAvailable())
        {
            Execute(() => _stopIfOwner!.InvokeFunc(Owner));
            return;
        }

        if (!ownedFallbackNoticed)
        {
            ownedFallbackNoticed = true;
            PluginLog.Information("[HoardFarm] vnavmesh 沒有帶擁有者的導航端點（舊版），停止時改用全部停止");
            ChatGui.Print($"[HoardFarm] {Strings.HoardFarm_NavmeshOwnedFallbackNotice}");
        }

        PathfindCancelAll();
        PathStop();
    }
    internal static bool PathfindInProgress() => Execute(() => _pathfindInProgress!.InvokeFunc());
}
