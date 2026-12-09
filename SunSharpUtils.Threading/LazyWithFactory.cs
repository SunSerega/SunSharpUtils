using System;
using System.Threading;

namespace SunSharpUtils.Threading;

/// <summary>
/// </summary>
public sealed class LazyWithFactory<T>
{
    private readonly Lock l = new();
    private ValueTuple<T>? cache = null;

    /// <summary>
    /// </summary>
    public T GetOrCreate(Func<T> factory)
    {
        if (this.cache is { Item1: var result1 })
            return result1;
        using var lock_scope = this.l.EnterScope();
        if (this.cache is { Item1: var result2 })
            return result2;

        var result = factory();
        this.cache = new(result);
        return result;
    }

}
