using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>每幀都會讀的文字（例如模組列上的提示）：輸入沒變就沿用上次組好的字串。</summary>
/// <remarks>
/// 🔴 <c>key</c> 必須涵蓋組字串時讀到的全部輸入；漏一個＝文字停在舊內容。
/// <c>build</c> 一律寫成 <c>static</c> lambda（捕獲變數的 lambda 每次呼叫都會配置），只讀 <c>key</c>，
/// 或只讀 <c>key</c> 裡已列出的欄位。只在主執行緒使用，不加鎖。
/// </remarks>
internal sealed class TextCache<TKey> where TKey : IEquatable<TKey>
{
    private TKey key = default!;
    private string? text;

    public string Get(TKey key, Func<TKey, string> build)
    {
        if (text == null || !EqualityComparer<TKey>.Default.Equals(this.key, key))
        {
            var built = build(key);
            this.key = key;
            text = built;
        }

        return text;
    }

    public string Get<TState>(TKey key, TState state, Func<TState, string> build)
    {
        if (text == null || !EqualityComparer<TKey>.Default.Equals(this.key, key))
        {
            var built = build(state);
            this.key = key;
            text = built;
        }

        return text;
    }
}
