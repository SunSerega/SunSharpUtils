using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace SunSharpUtils.Threading;

/// <summary>
/// Extensions for Lock class
/// </summary>
public static class LockExt
{

    #region Lock

    /// <summary>
    /// Enters a lock and returns a nullable scope object
    /// </summary>
    /// <param name="l"></param>
    /// <returns></returns>
    [return: NotNull]
    public static LockScope? EnterNScope(this Lock l)
    {
        l.Enter();
        return new(l);
    }

    /// <summary>
    /// Tries to lock
    /// - If locked, returns a nullable scope object
    /// - Otherwise, returns null, meaning already locked by another thread
    /// </summary>
    /// <param name="l"></param>
    /// <returns></returns>
    public static LockScope? TryEnterNScope(this Lock l)
    {
        if (!l.TryEnter())
            return null;
        return new(l);
    }

    /// <summary>
    /// IDisposable struct, which holds a lock on an object
    /// </summary>
    /// <param name="l"></param>
    public struct LockScope(Lock l) : IDisposable
    {
        private Lock? l = l;

        /// <summary>
        /// Exits the lock
        /// </summary>
        public void Dispose()
        {
            this.l?.Exit();
            this.l = null;
        }

    }

    #endregion

    #region SemaphoreSlim

    /// <summary>
    /// Waits and locks the semaphore
    /// <para/>
    /// Returns an IDisposable that will release the semaphore
    /// </summary>
    public static async Task<SemaphoreSlimScope> EnterScope(this SemaphoreSlim semaphore, CancellationToken cancel_token)
    {
        await semaphore.WaitAsync(cancel_token);
        return new SemaphoreSlimScope(semaphore);
    }

    /// <summary>
    /// Tries to lock the semaphore immediately, without waiting
    /// <para/>
    /// Returns an IDisposable that will release the semaphore, or null if the semaphore could not be entered
    /// </summary>
    public static async Task<SemaphoreSlimScope?> TryEnterScope(this SemaphoreSlim semaphore)
    {
        if (!await semaphore.WaitAsync(0))
            return null;
        return new SemaphoreSlimScope(semaphore);
    }

    /// <summary>
    /// </summary>
    public sealed class SemaphoreSlimScope(SemaphoreSlim semaphore) : IDisposable
    {
        private readonly SemaphoreSlim semaphore = semaphore;
        private Boolean disposed = false;
        /// <summary>
        /// </summary>
        public void Dispose()
        {
            if (this.disposed)
                return;
            this.semaphore.Release();
            this.disposed = true;
        }
    }

    #endregion

}