// 部分移植自 DeepDungeonHelper（GPL-3.0）的 YAxisPacketAdjustment.cs，2027-01-01 修改；來源與授權見 THIRD-PARTY-NOTICES.md。
using System;
using System.Collections.Generic;
using System.Numerics;

namespace TCToolbox.Core;

/// <summary>位置更新封包的高度調整。純邏輯（不碰遊戲、不碰 Dalamud），離線探針可直接編譯本檔。</summary>
/// <remarks>本檔的方法會在 detour 裡呼叫：不配置記憶體、不擲例外。</remarks>
internal static unsafe class PositionPacketAdjust
{
    public const float MaxOffset = 15f;
    public const float MinEffective = 0.05f;

    /// <summary>封包裡的座標離本地玩家超過這個距離（米）＝認錯封包或位移不對，不改。</summary>
    public const float PlausibleDistance = 10f;

    // 含 0x20 位元組的封包標頭。
    private const int FieldPositionOffset = 40;
    private const int InstancePositionOffset = 44;
    private const int InstanceSecondPositionOffset = 56;

    /// <summary>設定值轉實際偏移：NaN／無限大或小於 <see cref="MinEffective"/> 回 0，其餘夾在 ±<see cref="MaxOffset"/>。</summary>
    public static float EffectiveOffset(float configured) =>
        float.IsFinite(configured) && MathF.Abs(configured) >= MinEffective
            ? Math.Clamp(configured, -MaxOffset, MaxOffset)
            : 0f;

    /// <summary>改寫封包裡的高度；座標不合理就原封不動回 <see langword="false"/>。</summary>
    /// <param name="packet">封包開頭；呼叫端已確認封包編號是位置更新。</param>
    /// <param name="instance">副本用的那一種（有兩組座標）。</param>
    public static bool TryAdjust(byte* packet, bool instance, float offset, Vector3 playerPosition)
    {
        if (packet == null) return false;
        var delta = EffectiveOffset(offset);
        if (delta == 0f) return false;

        var position = (Vector3*)(packet + (instance ? InstancePositionOffset : FieldPositionOffset));
        if (!IsPlausible(*position, playerPosition)) return false;

        var second = instance ? (Vector3*)(packet + InstanceSecondPositionOffset) : null;
        var adjustSecond = second != null && IsPlausible(*second, playerPosition);

        position->Y += delta;
        if (adjustSecond) second->Y = position->Y;
        return true;
    }

    /// <summary>所有命中讀到的封包編號必須是同一個合法值才採用；沒有或有歧義回 0。</summary>
    public static ushort SingleOpcode(IEnumerable<int> candidates)
    {
        var found = 0;
        foreach (var value in candidates)
        {
            if (value is <= 0 or > ushort.MaxValue) continue;
            if (found != 0 && found != value) return 0;
            found = value;
        }

        return (ushort)found;
    }

    private static bool IsPlausible(Vector3 position, Vector3 playerPosition) =>
        float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z) &&
        Vector3.DistanceSquared(position, playerPosition) <= PlausibleDistance * PlausibleDistance;
}
