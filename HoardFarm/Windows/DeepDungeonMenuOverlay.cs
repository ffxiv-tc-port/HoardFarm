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
    
    public override unsafe bool DrawConditions()
    {
        if (!InRubySea || !KyuseiInteractable() || !Config.ShowOverlay) return false;
        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonMenu", out var menu) && IsAddonReady(menu))
        {
            var width = menu->GetRootNode()->Width * menu->GetRootNode()->GetScaleX();
            Position = new Vector2(menu->X + width - Px(125), menu->Y - Px(40));
            return true;
        }
        
        if (TryGetAddonByName<AtkUnitBase>("DeepDungeonSaveData", out var save) && IsAddonReady(save))
        {
            var width = save->GetRootNode()->Width * save->GetRootNode()->GetScaleX();
            Position = new Vector2(save->X + width - Px(125), save->Y - Px(40));
            return true;
        }
        return false;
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
