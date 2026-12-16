using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace TCToolbox.Core;

/// <summary>問遊戲自己：這個戰鬥 NPC 是不是敵人（<c>ActionManager.ClassifyTarget</c>）。</summary>
/// <remarks>
/// <c>StatusFlags.Hostile</c> 不代表陣營：單人任務戰裡並肩作戰的友方 NPC 整場都亮著這個旗標。
/// 每次都是一次遊戲函式呼叫：先過完便宜的條件（種類、距離、存活、可選取）再問。PvP 敵我不走這裡。
/// </remarks>
internal static unsafe class GameEnemyCheck
{
    /// <summary>這個遊戲版本解得到判斷函式嗎；解不到時要怎麼退由呼叫端決定。</summary>
    internal static bool Available => ActionManager.MemberFunctionPointers.ClassifyTarget != null;

    /// <summary>遊戲把它當敵人；函式解不到＝false。<paramref name="npc"/> 必須是同一幀剛從物件表拿到的。</summary>
    internal static bool IsEnemy(IBattleNpc npc) =>
        Available &&
        ActionManager.ClassifyTarget((CSCharacter*)npc.Address) == ActionManager.TargetCategory.Enemy;

    /// <summary>同 <see cref="IsEnemy"/> 但交出遊戲給的類別，給診斷用；函式解不到＝false。</summary>
    internal static bool TryClassify(IBattleNpc npc, out ActionManager.TargetCategory category)
    {
        category = default;
        if (!Available) return false;
        category = ActionManager.ClassifyTarget((CSCharacter*)npc.Address);
        return true;
    }
}
