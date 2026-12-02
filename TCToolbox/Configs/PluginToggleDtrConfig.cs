namespace TCToolbox;

/// <summary>資訊列：釣魚／自動採集開關。各項預設開：開了模組就是要這兩個開關。</summary>
public sealed class PluginToggleDtrConfig
{
    /// <summary>AutoHook 開關。</summary>
    public bool AutoHook = true;

    /// <summary>GatherBuddy Reborn 自動採集開關。</summary>
    public bool GatherBuddy = true;
}
