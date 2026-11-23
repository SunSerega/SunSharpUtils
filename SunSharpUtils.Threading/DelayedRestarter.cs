using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using SunSharpUtils.Ext.Linq;

namespace SunSharpUtils.Threading;

/// <summary>
/// This class is used to restart updates to multiple targets on a delay
/// <para/>
/// Works similarly to Timer, but doesn't hold reference to any target,
/// and uses common thread for all targets
/// </summary>
public sealed class DelayedRestarter<TKey>
    where TKey : notnull
{
    private static String ClassName => $"{nameof(DelayedRestarter<>)}<{typeof(TKey)}>";

    private sealed class KeyHolder(TKey key)
    {
        public TKey Key => key;
    }
    private sealed class KeyData(TKey key, TimeSpan restart_delay)
    {
        public TKey Key { get; } = key;

        public TimeSpan RestartDelay { get; set; } = restart_delay;
        public DateTime? LastStart { get; set; } = null;

        public DateTime? NextStart => this.LastStart + this.RestartDelay;
        public TimeSpan RemainingWait => this.NextStart - DateTime.Now ?? TimeSpan.Zero;

    }

    private readonly ManualResetEventSlim ev = new(false);
    private readonly Lock l_restartables = new();
    private readonly List<KeyData> restartables = [];

    /// <summary>
    /// </summary>
    public String DebugString => this.restartables.Select(data => $"{data.Key}: {data.RemainingWait}").JoinToString(" | ");

    /// <summary>
    /// How many restarts can be stacked in wait before on_fall_behind is called and the excess updates are discarded
    /// </summary>
    public static Int32 FallBehindMeasure { get; set; } = 3;

    private static ThreadStart MakeThreadStart(
        Boolean is_background,
        Action<TKey> update,
        Action<TKey> on_fall_behind,
        ManualResetEventSlim ev,
        Lock l_restartables,
        List<KeyData> restartables
    ) => () =>
    {
        while (true)
            try
            {
                using var lock_scope = l_restartables.EnterScope();

                if (restartables.Count == 0)
                {
                    lock_scope.Dispose();
                    ev.Wait();
                    ev.Reset();
                    continue;
                }

                var data = restartables.MinBy(data => data.NextStart ?? DateTime.MinValue);
                if (data is null)
                    continue;

                {
                    var wait = data.RemainingWait;
                    if (wait > TimeSpan.Zero)
                    {
                        lock_scope.Dispose();
                        var was_set = ev.Wait(wait);
                        ev.Reset();
                        if (was_set)
                            continue;
                    }
                }
                lock_scope.Dispose();

                data.LastStart += data.RestartDelay;
                data.LastStart ??= DateTime.Now;
                var min_last_start = DateTime.Now - data.RestartDelay*FallBehindMeasure;
                if (data.LastStart < min_last_start)
                {
                    on_fall_behind.Invoke(data.Key);
                    data.LastStart = min_last_start;
                }

                using var thread_is_background_resetter = ThreadingCommon.TempSetIsBackground(is_background);
                update(data.Key);
            }
            catch when (Common.IsShuttingDown)
            {
                break;
            }
            catch (Exception e)
            {
                Err.Handle(e);
            }
    };
    /// <summary>
    /// </summary>
    public readonly struct Config
    {
        /// <summary>
        /// An action to run when delay expires
        /// </summary>
        public required Action<TKey> Update { get; init; }
        /// <summary>
        /// An action to run when <see cref="FallBehindMeasure"/> restarts for the key get stacked in wait
        /// </summary>
        public required Action<TKey> OnFallBehind { get; init; }
        /// <summary>
        /// Used for thread name
        /// </summary>
        public required String Description { get; init; }
        /// <summary>
        /// If false, the app can't be shut down in the middle of executing update
        /// </summary>
        public required Boolean IsBackground { get; init; }
    }
    /// <summary>
    /// </summary>
    public DelayedRestarter(Config config)
    {
        var thr = new Thread(MakeThreadStart(config.IsBackground, config.Update, config.OnFallBehind, this.ev, this.l_restartables, this.restartables))
        {
            IsBackground = true,
            Name = $"{ClassName}: {config.Description}",
        };
        thr.SetApartmentState(ApartmentState.STA);
        thr.Start();
    }

    private Int32? FindInd(TKey key)
    {
        for (var i = 0; i < this.restartables.Count; i++)
            if (this.restartables[i].Key.Equals(key))
                return i;
        return null;
    }

    /// <summary>
    /// </summary>
    public void Add(TKey key, TimeSpan restart_delay)
    {
        using var lock_scope = this.l_restartables.EnterScope();
        if (this.FindInd(key) is not null)
            throw new InvalidOperationException($"Key {key} has already been added");
        this.restartables.Add(new(key, restart_delay));
        this.ev.Set();
    }

    /// <summary>
    /// </summary>
    public void Update(TKey key, TimeSpan restart_delay)
    {
        using var lock_scope = this.l_restartables.EnterScope();
        var ind = this.FindInd(key) ?? throw new InvalidOperationException($"Key {key} not found");
        this.restartables[ind].RestartDelay = restart_delay;
        this.ev.Set();
    }

    /// <summary>
    /// </summary>
    public void Remove(TKey key)
    {
        using var lock_scope = this.l_restartables.EnterScope();
        var ind = this.FindInd(key) ?? throw new InvalidOperationException($"Key {key} not found");
        this.restartables.RemoveAt(ind);
        this.ev.Set();
    }

    /// <summary>
    /// </summary>
    ~DelayedRestarter() => Err.Handle($"{ClassName} is not supposed to ever go out of scope");

}
