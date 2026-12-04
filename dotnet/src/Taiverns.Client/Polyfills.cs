// What netstandard2.0 lacks that the client's code needs, so that one source builds for every target.

#if !NET

namespace System.Runtime.CompilerServices
{
    /// <summary>Lets the compiler emit records and init-only properties.</summary>
    internal static class IsExternalInit;
}

#endif
