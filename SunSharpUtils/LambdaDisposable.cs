using System;
using System.Threading.Tasks;

namespace SunSharpUtils;

/// <summary>
/// A simple implementation of IDisposable that runs a specified action when disposed
/// </summary>
/// <param name="act"></param>
/// <param name="prevent_double_call"></param>
public sealed class LambdaDisposable(Action act, Boolean prevent_double_call = false) : IDisposable
{
    private readonly Action act = act;
    private readonly Boolean prevent_double_call = prevent_double_call;
    private Boolean ignore_next_calls = false;

    /// <summary>
    /// </summary>
    public void Dispose()
    {
        if (this.ignore_next_calls)
            return;
        this.act.Invoke();
        this.ignore_next_calls = this.prevent_double_call;
    }

}

/// <summary>
/// A simple implementation of IDisposable that runs a specified action when disposed
/// </summary>
/// <param name="act"></param>
/// <param name="prevent_double_call"></param>
public sealed class LambdaAsyncDisposable(Func<Task> act, Boolean prevent_double_call = false) : IAsyncDisposable
{
    private readonly Func<Task> act = act;
    private readonly Boolean prevent_double_call = prevent_double_call;
    private Boolean ignore_next_calls = false;

    /// <summary>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (this.ignore_next_calls)
            return;
        this.ignore_next_calls = this.prevent_double_call;
        await this.act.Invoke();
    }

}
