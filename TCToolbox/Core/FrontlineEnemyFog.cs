using System;
using System.Numerics;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純受管理、不依賴 Dalamud：鳥瞰圖「敵人密度霧」的敵人判定、格點密度、平滑核、濃度與混色；離線探針直接連結本檔。
// - 格點蓋住重算當下的可視正方形（世界米），各隊密度分開存在頂點上；畫的時候每格四角各自取色、由繪圖內插，邊緣才不會是硬方塊。
// - 只在玩家快照更新時重算（Begin→Add→Finish），繪製只讀 ColorAt／VertexWorld，零配置。

/// <summary>
/// 敵人密度霧：每個敵人在附近頂點上加一個高斯核。透明度只看該點的敵人總密度（單調遞增、有上限、0 個敵人＝完全沒有霧）；
/// 顏色是各隊密度加權平均的陣營色（一隊獨占＝該隊色，交戰處混色），一次畫完，不逐隊疊層。
/// </summary>
public sealed class FrontlineEnemyFog
{
    /// <summary>每邊格數；頂點數＝格數＋1。</summary>
    public const int Cells = 48;

    public const int Vertices = Cells + 1;

    /// <summary>高斯核的標準差（米）；超過 3 倍不計。</summary>
    public const float SigmaMeters = 24f;

    /// <summary>霧最濃時的透明度：霧畫在玩家點與目標底下，壓在 0.5 以下點才看得清楚。</summary>
    public const float MaxAlpha = 0.5f;

    /// <summary>密度到透明度的軟度：密度＝這個值時到上限的 63%（約 5 個敵人擠在一起）。</summary>
    public const float Softness = 5f;

    /// <summary>淡到看不出來的尾巴直接當 0，少畫幾格。</summary>
    public const float MinAlpha = 0.02f;

    /// <summary>密度通道：0..2＝黑渦團／雙蛇黨／不滅隊，3＝判不出隊伍、靠呼叫端的敵對判定算進來的。</summary>
    public const int Channels = 4;

    public const int UnknownChannel = 3;

    private const int VertexCount = Vertices * Vertices;

    private readonly float[] density = new float[Channels * VertexCount];
    private readonly float[] alpha = new float[VertexCount];
    private readonly uint[] colors = new uint[VertexCount];
    private readonly int[] counts = new int[Channels];

    /// <summary>重算當下可視正方形的中心（世界 X／Z）。</summary>
    public Vector2 Center { get; private set; }

    /// <summary>重算當下可視正方形的邊長（米）。</summary>
    public float Extent { get; private set; }

    /// <summary>算進霧裡的敵人數。</summary>
    public int EnemyCount { get; private set; }

    /// <summary>至少有一個頂點有霧。</summary>
    public bool Any { get; private set; }

    /// <summary>
    /// 敵人＝隊伍判得出來而且不是我方（回傳該隊 0..2）；自己或對方的隊伍判不出來時改看呼叫端給的敵對判定 hostile（敵對＝<see cref="UnknownChannel"/>）。
    /// </summary>
    /// <returns>-1＝不算敵人。</returns>
    public static int EnemyChannel(byte battalion, bool hostile, int? battalionBase, int selfTeam)
    {
        var team = FrontlineTeamRules.TeamOf(battalion, battalionBase);
        if (team < 0 || selfTeam is < 0 or > 2)
            return hostile ? UnknownChannel : -1;
        return team != selfTeam ? team : -1;
    }

    /// <summary>各通道密度加權平均的顏色；全 0＝黑（這時透明度也是 0）。</summary>
    public static Vector3 Mix(ReadOnlySpan<float> densities, ReadOnlySpan<Vector3> palette)
    {
        var total = 0f;
        var sum = Vector3.Zero;
        for (var c = 0; c < densities.Length && c < palette.Length; c++)
        {
            if (!(densities[c] > 0f))
                continue;
            total += densities[c];
            sum += palette[c] * densities[c];
        }

        return total > 0f ? sum / total : Vector3.Zero;
    }

    /// <summary>密度→透明度：0 以下＝0，之後單調遞增、不超過 <see cref="MaxAlpha"/>。</summary>
    public static float AlphaOf(float d)
    {
        if (!(d > 0f))
            return 0f;
        var a = MaxAlpha * (1f - MathF.Exp(-d / Softness));
        return a < MinAlpha ? 0f : a;
    }

    /// <summary>ImGui 的顏色排列（ABGR）。</summary>
    public static uint Pack(Vector3 rgb, float a)
    {
        static uint B(float v) => (uint)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);
        return (B(a) << 24) | (B(rgb.Z) << 16) | (B(rgb.Y) << 8) | B(rgb.X);
    }

    public void Clear()
    {
        Array.Clear(density);
        Array.Clear(alpha);
        Array.Clear(colors);
        Array.Clear(counts);
        EnemyCount = 0;
        Any = false;
    }

    public void Begin(Vector2 center, float extent)
    {
        Clear();
        Center = center;
        Extent = extent > 1f && float.IsFinite(extent) ? extent : 1f;
    }

    /// <param name="channel">0..<see cref="Channels"/>-1；其他值不算。</param>
    public void Add(Vector2 world, int channel)
    {
        if (channel is < 0 or >= Channels || !float.IsFinite(world.X) || !float.IsFinite(world.Y))
            return;
        EnemyCount++;
        counts[channel]++;
        var plane = channel * VertexCount;
        var h = Extent / Cells;
        var corner = Center - new Vector2(Extent * 0.5f);
        var reach = 3f * SigmaMeters;
        var x0 = Math.Max(0, (int)MathF.Floor((world.X - reach - corner.X) / h));
        var x1 = Math.Min(Cells, (int)MathF.Ceiling((world.X + reach - corner.X) / h));
        var y0 = Math.Max(0, (int)MathF.Floor((world.Y - reach - corner.Y) / h));
        var y1 = Math.Min(Cells, (int)MathF.Ceiling((world.Y + reach - corner.Y) / h));
        var inv = 1f / (2f * SigmaMeters * SigmaMeters);
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var d2 = Vector2.DistanceSquared(corner + new Vector2(x * h, y * h), world);
                if (d2 <= reach * reach)
                    density[plane + (y * Vertices) + x] += MathF.Exp(-d2 * inv);
            }
        }
    }

    /// <param name="palette">各通道的顏色，至少 <see cref="Channels"/> 個。</param>
    public void Finish(ReadOnlySpan<Vector3> palette)
    {
        if (palette.Length < Channels)
            throw new ArgumentException($"palette 至少要 {Channels} 個顏色", nameof(palette));
        Span<float> d = stackalloc float[Channels];
        var any = false;
        for (var i = 0; i < VertexCount; i++)
        {
            var total = 0f;
            for (var c = 0; c < Channels; c++)
            {
                d[c] = density[(c * VertexCount) + i];
                total += d[c];
            }

            var a = AlphaOf(total);
            alpha[i] = a;
            colors[i] = a > 0f ? Pack(Mix(d, palette), a) : 0u;
            any |= a > 0f;
        }

        Any = any;
    }

    /// <summary>某一隊（通道）算進霧裡的人數。</summary>
    public int CountOf(int channel) => channel is >= 0 and < Channels ? counts[channel] : 0;

    /// <param name="x">0..<see cref="Cells"/>，往東。</param>
    /// <param name="y">0..<see cref="Cells"/>，往南（世界 Z 增加）。</param>
    public float AlphaAt(int x, int y) => alpha[(y * Vertices) + x];

    /// <summary>該頂點的顏色（ImGui ABGR，已含透明度）；0＝沒有霧。</summary>
    public uint ColorAt(int x, int y) => colors[(y * Vertices) + x];

    public float DensityAt(int channel, int x, int y) => density[(channel * VertexCount) + (y * Vertices) + x];

    public Vector2 VertexWorld(int x, int y) =>
        Center - new Vector2(Extent * 0.5f) + (new Vector2(x, y) * (Extent / Cells));
}
