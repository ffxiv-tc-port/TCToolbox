using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using TCToolbox.Core;
using TCToolbox.Modules;

namespace TCToolbox.Windows;

/// <summary>「深層迷宮：手動高度偏移」的操作視窗。關閉＝停止（由模組每幀看 <c>IsOpen</c> 判斷）。</summary>
public sealed class DeepDungeonHeightOffsetWindow : Window
{
    private const float Width = 300f;
    private const float MaxHeight = 360f;

    private readonly DeepDungeonHeightOffset module;

    public DeepDungeonHeightOffsetWindow(DeepDungeonHeightOffset module)
        : base("手動高度偏移###TCToolboxDeepDungeonHeightOffset",
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse)
    {
        this.module = module;
        RespectCloseHotkey = false; // 關閉＝停止，按 ESC 關別的視窗時不能順手停掉。
    }

    public override void PreDraw()
    {
        // 寬度固定、高度隨內容：不能拉大。
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = UiScale.MinWindowSize(Width, 0f).MinimumSize,
            MaximumSize = UiScale.MinWindowSize(Width, MaxHeight).MinimumSize,
        };
        base.PreDraw();
    }

    public override void Draw() => module.DrawPanel();
}
