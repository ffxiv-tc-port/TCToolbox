using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;

namespace TCToolbox.Core;

/// <summary>「按住修飾鍵＋右鍵／點擊」類模組共用的修飾鍵判斷與設定下拉選單。鍵碼存的是 <see cref="VirtualKey"/> 數值，0＝停用。</summary>
internal static class ModifierKeyPicker
{
    private static readonly VirtualKey[] ModifierGroups = [VirtualKey.SHIFT, VirtualKey.CONTROL, VirtualKey.MENU];

    /// <summary>Shift／Ctrl／Alt（含左右鍵）歸到通用鍵碼；其他鍵回 0。</summary>
    private static int ModifierGroup(int vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => 0x10,
        0x11 or 0xA2 or 0xA3 => 0x11,
        0x12 or 0xA4 or 0xA5 => 0x12,
        _ => 0,
    };

    /// <summary>Shift／Ctrl／Alt 中，<paramref name="ownKeyCode"/> 那一組以外的有沒有按著。</summary>
    public static bool OtherModifierHeld(int ownKeyCode)
    {
        var own = ModifierGroup(ownKeyCode);
        foreach (var group in ModifierGroups)
        {
            if ((int)group != own && Svc.Keys[group]) return true;
        }

        return false;
    }

    /// <summary>畫鍵碼下拉選單；選了某一項就寫回 <paramref name="keyCode"/> 並回 <see langword="true"/>（呼叫端負責存檔）。寬度由呼叫端先設。</summary>
    /// <param name="keys">可選的鍵與顯示名；鍵碼不在清單裡時顯示第一項。</param>
    public static bool DrawCombo(string label, (int Code, string Label)[] keys, ref int keyCode)
    {
        var currentIndex = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            if (keys[i].Code == keyCode) currentIndex = i;
        }

        var picked = false;
        if (ImGui.BeginCombo(label, keys[currentIndex].Label))
        {
            for (var i = 0; i < keys.Length; i++)
            {
                if (!ImGui.Selectable(keys[i].Label, i == currentIndex)) continue;
                keyCode = keys[i].Code;
                picked = true;
            }

            ImGui.EndCombo();
        }

        return picked;
    }
}
