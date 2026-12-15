using System.Numerics;
using Dalamud.Bindings.ImGui;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>地圖旁：「寶物地圖小幫手」（XivTreasureParty，<c>/pth</c>）。</summary>
/// <remarks>
/// Mappy 接管地圖時把原生 AreaMap 的根節點移到畫面外、視窗仍算開著；那時改貼在 Mappy 的地圖視窗旁。
/// Mappy 視窗是同一個 ImGui context 裡的視窗，用 ID（<c>###MappyMapWindow</c>）查；查不到或上一幀沒畫就不畫。
/// 只讀它的位置與大小，同一幀用完即丟。
/// </remarks>
public sealed partial class NativeShortcutDock
{
    private static readonly string[] TreasureVerbs = ["/pth"];

    private const string MappyWindowId = "###MappyMapWindow";

    private enum MapAnchorKind
    {
        Unknown = 0,
        Native = 1,
        Mappy = 2,
        None = 3,
    }

    /// <summary>上一次用哪個錨點（只在變化時寫一行診斷）。</summary>
    private MapAnchorKind mapAnchorKind;

    private void DrawTreasureButtons() =>
        CommandButton(DockWindow.AreaMap, "寶物地圖小幫手", "/pth", TreasureVerbs, "開啟／關閉 XIV 寶物地圖工具小幫手（XivTreasureParty）。");

    /// <summary>原生地圖在畫面內就用它；在畫面外（Mappy 接管）就改用 Mappy 視窗。</summary>
    private bool ResolveMapAnchor(bool nativeOnScreen, ref Vector2 pos, ref Vector2 size)
    {
        if (nativeOnScreen)
        {
            NoteMapAnchor(MapAnchorKind.Native);
            return true;
        }

        var mappy = ImGuiP.FindWindowByName(MappyWindowId);
        if (mappy.IsNull || !mappy.WasActive || mappy.Hidden)
        {
            NoteMapAnchor(MapAnchorKind.None);
            return false;
        }

        pos = mappy.Pos;
        size = mappy.Size;
        var onScreen = NativeShortcutRules.IsOnScreen(pos, size, ImGui.GetIO().DisplaySize);
        NoteMapAnchor(onScreen ? MapAnchorKind.Mappy : MapAnchorKind.None);
        return onScreen;
    }

    private void NoteMapAnchor(MapAnchorKind kind)
    {
        if (kind == mapAnchorKind) return;
        mapAnchorKind = kind;

        // 要使用者回報的診斷：「地圖旁的快捷列為什麼不見了」只能從這一行回推。
        Svc.Log.Information(kind switch
        {
            MapAnchorKind.Native => $"[{InternalName}] 地圖快捷列貼在原生地圖旁",
            MapAnchorKind.Mappy => $"[{InternalName}] 原生地圖在畫面外（Mappy 接管），地圖快捷列改貼在 Mappy 視窗旁",
            _ => $"[{InternalName}] 原生地圖在畫面外，也找不到正在顯示的 Mappy 視窗（{MappyWindowId}），地圖快捷列不畫",
        });
    }
}
