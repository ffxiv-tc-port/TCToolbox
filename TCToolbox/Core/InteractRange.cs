using System;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace TCToolbox.Core;

/// <summary>「站得夠近能互動了嗎」一律問遊戲自己的 <c>EventFramework.CheckInteractRange</c>（含高低差），不自己算距離。</summary>
/// <remarks>🔴 契約：只在框架執行緒、拿當幀從物件表取到的 <see cref="IGameObject"/> 呼叫；不保存位址。</remarks>
internal static unsafe class InteractRange
{
    /// <returns>遊戲的答案；<see langword="null"/>＝問不到（函式沒解析到，或單例還沒建立）。</returns>
    public static bool? IsWithin(IGameObject player, IGameObject target)
    {
        if (EventFramework.MemberFunctionPointers.CheckInteractRange is null) return null;

        try
        {
            var framework = EventFramework.Instance();
            if (framework == null) return null;

            return framework->CheckInteractRange((GameObject*)player.Address, (GameObject*)target.Address, 1, false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
