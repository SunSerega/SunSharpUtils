using System;
using System.Threading;

namespace SunSharpUtils.Threading;

/// <summary>
/// </summary>
public struct InterlockedBoolean(Boolean value)
{
    private Int32 state = value ? 1 : 0;

    /// <summary>
    /// </summary>
    public Boolean Value
    {
        readonly get => this.state != 0;
        set => Interlocked.Exchange(ref this.state, value ? 1 : 0);
    }

    /// <summary>
    /// </summary>
    public static implicit operator InterlockedBoolean(Boolean value) => new(value);
    /// <summary>
    /// </summary>
    public static implicit operator Boolean(InterlockedBoolean value) => value.Value;

    /// <summary>
    /// </summary>
    public Boolean TrySetTrue() => Interlocked.CompareExchange(ref this.state, 1, 0) == 0;
    /// <summary>
    /// </summary>
    public Boolean TrySetFalse() => Interlocked.CompareExchange(ref this.state, 0, 1) == 1;

    /// <summary>
    /// </summary>
    public override readonly String ToString() => this.Value.ToString();

    /// <summary>
    /// </summary>
    public ref struct Scope(ref InterlockedBoolean source) : IDisposable
    {
        private ref InterlockedBoolean source = ref source;

        /// <summary>
        /// </summary>
        public Boolean IsHeld { get; private set; } = source.TrySetTrue();

        /// <summary>
        /// </summary>
        public void Dispose()
        {
            if (!this.IsHeld)
                return;
            if (!this.source.TrySetFalse())
                throw new InvalidOperationException("InterlockedBoolean was not true when trying to release the scope");
            this.IsHeld = false;
        }
    }


}
