using System;

using System.Threading.Tasks;

namespace SunSharpUtils.Threading;

/// <summary>
/// Extension methods for error handling in threaded context
/// </summary>
public static class ErrExt
{

    /// <summary>
    /// Makes sure task does not return an exception, instead passes it to <see cref="Err.Handle(Exception)"/>
    /// </summary>
    /// <param name="t"></param>
    public static async Task HandleException(this Task t)
    {
        try
        {
            await t;
        }
        catch (Exception ex)
        {
            Err.Handle(ex);
        }
    }

}
