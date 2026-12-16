using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace SunSharpUtils;

/// <summary>
/// Allows collecting items for dispose
/// <para/>
/// Can clear this if all the disposables are ready to be forwarded to expanded scope
/// <para/>
/// Can set a custom <see cref="Err.InitedHandler"/>
/// </summary>
public sealed class DisposeList : IDisposable
{
    private readonly List<IDisposable> disposables = [];

    /// <summary>
    /// Will be used for errors during dispose of each item
    /// </summary>
    public Err.InitedHandler ErrHandler { get; init; } = Err.DefaultHandlerOrThrow;

    /// <summary>
    /// </summary>
    public T Add<T>(T disposable) where T : IDisposable
    {
        this.disposables.Add(disposable);
        return disposable;
    }

    /// <summary>
    /// </summary>
    public void Clear() =>
        this.disposables.Clear();

    /// <summary>
    /// </summary>
    public void Dispose()
    {
        for (var i = this.disposables.Count - 1; i >= 0; i--)
        {
            var disposable = this.disposables[i];
            this.ErrHandler.HandleDuring(disposable.Dispose);
        }
        this.Clear();
    }

}

/// <summary>
/// Allows collecting items for async dispose
/// <para/>
/// Can clear this if all the disposables are ready to be forwarded to expanded scope
/// <para/>
/// Can set a custom <see cref="Err.InitedHandler"/>
/// </summary>
public sealed class AsyncDisposeList : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> disposables = [];

    /// <summary>
    /// Will be used for errors during dispose of each item
    /// </summary>
    public Err.InitedHandler ErrHandler { get; init; } = Err.DefaultHandlerOrThrow;

    /// <summary>
    /// </summary>
    public T Add<T>(T disposable) where T : IAsyncDisposable
    {
        this.disposables.Add(disposable);
        return disposable;
    }

    /// <summary>
    /// </summary>
    public T AddSync<T>(T disposable) where T : IDisposable
    {
        this.disposables.Add(new LambdaAsyncDisposable(async () => disposable.Dispose()));
        return disposable;
    }

    /// <summary>
    /// </summary>
    public void Clear() =>
        this.disposables.Clear();

    /// <summary>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        for (var i = this.disposables.Count - 1; i >= 0; i--)
        {
            var disposable = this.disposables[i];
            await this.ErrHandler.HandleDuringAsync(async () => await disposable.DisposeAsync());
        }
        this.Clear();
    }

}
