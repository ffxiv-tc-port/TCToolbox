using Dalamud.Bindings.ImGui;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>「幻卡回收清單」已併進 Saucy；這裡只留一頁說明，不掃描背包也不送出任何東西。</summary>
/// <remarks>InternalName 與模組編號保留，不給別的模組重用。</remarks>
public sealed class TriadCardRecycle : TcModule
{
    private const string WhereInSaucy = "輸入 /saucy 開啟 Saucy，選左邊的「快速賣重複卡」並勾選「啟用」。";

    public override string InternalName => "TriadCardRecycle";

    public override string DisplayName => "幻卡回收清單（已移到 Saucy）";

    public override string Description => "這個功能已經併進 Saucy 的「快速賣重複卡」，在這裡開或關都不會有任何作用。" + WhereInSaucy;

    public override ModuleCategory Category => ModuleCategory.Inventory;

    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    public override ModuleNotice? RowNotice => new ModuleNotice(ModuleNoticeLevel.Unknown, "已移到 Saucy", WhereInSaucy);

    protected override void OnEnable()
    {
    }

    protected override void OnDisable()
    {
    }

    public override void DrawConfig()
    {
        ImGui.TextWrapped("這個功能已移到 Saucy。" + WhereInSaucy);
        ImGui.TextWrapped("那裡會列出背包和陸行鳥鞍囊裡多出來的幻卡、標出牌組用到的卡。" +
                          "想保留按一下送出一張的按鈕，再勾選『顯示「送出」按鈕』；回收確認框一樣由你自己按。");
    }
}
