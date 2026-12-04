// What netstandard2.0 lacks that the client's code needs, so that one source builds for every target.

#if !NET

namespace System.Runtime.CompilerServices
{
    /// <summary>Lets the compiler emit records and init-only properties.</summary>
    internal static class IsExternalInit;
}

#endif

#if !NET
namespace Taiverns.Client
{
    /// <summary>Lets <c>foreach (var (key, value) in dictionary)</c> compile on .NET Standard 2.0.</summary>
    internal static class KeyValuePairs
    {
        public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
        {
            key = pair.Key;
            value = pair.Value;
        }
    }
}
#endif
