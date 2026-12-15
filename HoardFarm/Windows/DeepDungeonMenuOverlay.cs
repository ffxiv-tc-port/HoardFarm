using System.Numerics;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Bindings.ImGui;
using HoardFarm.Data;

namespace HoardFarm.Windows;

public class DeepDungeonMenuOverlay : Window
{
    public DeepDungeonMenuOverlay() : base("DeepDungeonMenuOverlay",
                                           ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize, true)
    {
        RespectCloseHotkey = false;
        IsOpen = true;
    }
    
    // 每幀都會進來：便宜的條件先判，掃物件表找九星放最後（只在兩扇視窗之一開著時才掃）。
    public override unsafe bool DrawConditions()
    {
        if (!Config.ShowOverlay || !InRubySea) return false;

        AtkUnitBase* anchor = null;
        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonMenu", out var menu) && IsAddonReady(menu))
            anchor = menu;
        else if (TryGetAddonByName<AtkUnitBase>("DeepDungeonSaveData", out var save) && IsAddonReady(save))
            anchor = save;
        if (anchor == null || !KyuseiInteractable()) return false;

        var width = anchor->GetRootNode()->Width * anchor->GetRootNode()->GetScaleX();
        Position = new Vector2(anchor->X + width - Px(125), anchor->Y - Px(40));
        return true;
    }
    
    // 浮鈕的位移跟著按鈕字級縮放（出廠字級 16 為準）。
    private static float Px(float x) => x * ImGui.GetFontSize() / 16f;

    public override void Draw()
    {
        if (ImGui.Button(Strings.DeepDungeonMenuOverlay_OpenHoardfarm))
        {
            P.ShowMainWindow();
        }
    }
}
