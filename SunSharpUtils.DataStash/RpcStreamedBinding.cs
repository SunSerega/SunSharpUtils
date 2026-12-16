using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using SunSharpUtils.Ext.Bin;
using SunSharpUtils.Ext.Exceptions;
using SunSharpUtils.Threading;
using SunSharpUtils.UniversalBin;

namespace SunSharpUtils.DataStash;

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

/// <summary>
/// Container class for different types of bindings that can be applied to existing connection, to prolong it beyond one-off call
/// </summary>
public static class RpcStreamedBinding
{

    /// <summary>
    /// Binding that allows calling arbitrary methods of another (non-static) RPC class
    /// </summary>
    public static class Nested
    {

        #region Client

        /// <summary>
        /// </summary>
        public sealed class Client<TContainer>
            where TContainer : IRpcInstantiableContainer, new()
        {
            private readonly RpcConnection.Usage connection;

            /// <summary>
            /// </summary>
            public Client(RpcConnection.Usage connection)
            {
                this.connection = connection;
                this.RpcInstance = new();
                this.RpcInstance.ClientConnector.InitNested(connection);
            }

            /// <summary>
            /// </summary>
            public TContainer RpcInstance { get; }

            /// <summary>
            /// </summary>
            public IRpcConnectionInfo ConnectionInfo => this.connection;

            /// <summary>
            /// Internal
            /// </summary>
            public Task WriteStop() => this.connection.WriteMessage((bw, _) => bw.WriteEnum(ENextCallStatus.Stopped));

        }

        /// <summary>
        /// </summary>
        public sealed class Server(RpcConnection.Usage connection, RpcClientConnector.IClientProcessor client_processor)
        {
            private readonly RpcConnection.Usage connection = connection;
            private readonly RpcClientConnector.IClientProcessor client_processor = client_processor;

            /// <summary>
            /// </summary>
            public async Task RunClientProcessingLoop()
            {
                while (true)
                {
                    var next_call_status = await this.connection.ReadMessage((br, _) => br.ReadEnum<ENextCallStatus>());
                    switch (next_call_status)
                    {
                        case ENextCallStatus.Calling:
                            break;
                        case ENextCallStatus.Stopped:
                            return;
                        default:
                            throw new InvalidDataException($"Unexpected {nameof(ENextCallStatus)} value: {next_call_status}");
                    }

                    await this.client_processor.ProcessNestedClient(parent_connection: this.connection);
                }
            }

        }

        #endregion

        #region Internal

        internal enum ENextCallStatus : Byte
        {
            Invalid = 0,
            Calling,
            Stopped,
        }

        #endregion

    }

    /// <summary>
    /// Binding that allows 1 or 2 concurent channels (1 for read, 1 for write)
    /// </summary>
    public static class SplitChannels
    {

        #region Channels

        /// <summary>
        /// Provides initial items for channels.
        /// </summary>
        public static class ChannelInitialItems
        {

            /// <summary>
            /// Internal. Invoked on subscribing to <see cref="PersistentSource{T}"/>
            /// </summary>
            public static async Task Send<T>(RpcConnection.Usage connection, ICollection<T> existing_items)
                where T : notnull
            {
                var cancel_token = connection.FinishToken;
                await connection.WriteMessage((bw, connection) =>
                {
                    bw.Write(existing_items.Count);
                    foreach (var item in existing_items)
                    {
                        cancel_token.ThrowIfCancellationRequested();
                        bw.WriteData(item);
                    }
                });
            }

            /// <summary>
            /// Internal. Invoked before creating a channel, if the other side uses <see cref="PersistentSource{T}"/>
            /// </summary>
            public static async Task<Queue<T>> Receive<T>(RpcConnection.Usage connection)
                where T : notnull
            {
                return await connection.ReadMessage((br, _) =>
                {
                    var count = br.ReadInt32();
                    var result = new Queue<T>(count);
                    for (var i = 0; i < count; i++)
                        result.Enqueue(br.ReadData<T>());
                    return result;
                });
            }

        }

        /// <summary>
        /// </summary>
        public interface IChannelRead<T>
            where T : notnull
        {
            /// <summary>
            /// Count of items left to read from the initial list (sent by server on connect)
            /// </summary>
            public abstract Int32 InitialValuesLeft { get; }
            /// <summary>
            /// </summary>
            public abstract IAsyncEnumerable<T> ReadItemsAsync(Boolean only_initial = false);
        }

        /// <summary>
        /// </summary>
        public struct ChannelRead<T>(RpcConnection.Usage connection, Queue<T> initial_items) : IChannelRead<T>, IRpcConnectionInfo
            where T : notnull
        {
            private readonly RpcConnection.Usage connection = connection;
            private readonly Queue<T> initial_items_left = initial_items;
            private Boolean is_stopped = false;

            /// <inheritdoc cref="IRpcConnectionInfo.ErrHandler"/>
            public readonly Err.InitedHandler ErrHandler => this.connection.ErrHandler;
            /// <inheritdoc cref="IRpcConnectionInfo.DisposeList"/>
            public readonly AsyncDisposeList DisposeList => this.connection.DisposeList;
            /// <inheritdoc cref="IRpcConnectionInfo.ErrHandler"/>
            public readonly CancellationToken OuterCancelToken => this.connection.OuterCancelToken;
            /// <inheritdoc cref="IRpcConnectionInfo.ErrHandler"/>
            public readonly CancellationToken FinishToken => this.connection.FinishToken;

            /// <inheritdoc/>
            public readonly Int32 InitialValuesLeft => this.initial_items_left.Count;

            /// <inheritdoc/>
            public async IAsyncEnumerable<T> ReadItemsAsync(Boolean only_initial = false)
            {

                while (this.initial_items_left.TryDequeue(out var existing_value))
                    yield return existing_value;

                if (only_initial)
                    yield break;

                var mem = new Memory<Byte>(new Byte[1]);
                while (!this.is_stopped)
                {
                    var next_or_null = await this.connection.ReadMessage<ValueTuple<T>?>((br, _) =>
                    {
                        var next_status = br.ReadEnum<ENextItemStatus>();
                        switch (next_status)
                        {
                            case ENextItemStatus.Stopped:
                                return null;
                            case ENextItemStatus.Sending:
                                var item = br.ReadData<T>();
                                return new(item);
                            default:
                                throw new InvalidDataException($"Unexpected {nameof(ENextItemStatus)} value: {next_status}");
                        }
                    });
                    if (next_or_null is null)
                    {
                        this.is_stopped = true;
                        yield break;
                    }
                    yield return next_or_null.Value.Item1;
                }

            }

        }

        /// <summary>
        /// </summary>
        public readonly struct ChannelReadDummy<T>(T[] items) : IChannelRead<T>
            where T : notnull
        {
            private readonly Queue<T> items_left = new(items);

            /// <summary>
            /// </summary>
            public ChannelReadDummy() : this([]) { }

            /// <inheritdoc/>
            public readonly Int32 InitialValuesLeft => this.items_left.Count;

            /// <inheritdoc/>
            public async IAsyncEnumerable<T> ReadItemsAsync(Boolean only_existing = false)
            {
                while (this.items_left.TryDequeue(out var item))
                    yield return item;
            }

        }

        /// <summary>
        /// </summary>
        public readonly struct ChannelWrite<T>(RpcConnection.Usage connection) : IRpcConnectionInfo
            where T : notnull
        {
            private readonly RpcConnection.Usage connection = connection;

            /// <inheritdoc cref="IRpcConnectionInfo.ErrHandler"/>
            public Err.InitedHandler ErrHandler => this.connection.ErrHandler;
            /// <inheritdoc cref="IRpcConnectionInfo.DisposeList"/>
            public readonly AsyncDisposeList DisposeList => this.connection.DisposeList;
            /// <inheritdoc cref="IRpcConnectionInfo.ErrHandler"/>
            public CancellationToken OuterCancelToken => this.connection.OuterCancelToken;
            /// <inheritdoc cref="IRpcConnectionInfo.ErrHandler"/>
            public CancellationToken FinishToken => this.connection.FinishToken;

            /// <summary>
            /// </summary>
            public async Task SendPing()
            {
                await this.connection.PingOnce();
            }

            /// <inheritdoc/>
            public async Task Send(T item)
            {
                await this.connection.WriteMessage((bw, _) =>
                {
                    bw.WriteEnum(ENextItemStatus.Sending);
                    bw.WriteData(item);
                });
            }

            /// <summary>
            /// Internal. Marks the end of the channel
            /// </summary>
            public async Task SendStop()
            {
                await this.connection.WriteMessage((bw, _) =>
                {
                    bw.WriteEnum(ENextItemStatus.Stopped);
                });
            }

            /// <summary>
            /// </summary>
            public override String ToString() => this.connection.ToString();

            internal async Task ReportError(String error_message) => await this.connection.ReportError(error_message);

        }

        #endregion

        #region PersistentSource

        /// <summary>
        /// Consumable by RPC methods with <see cref="RpcMethodSplitChannelsAttribute"/>
        /// <para/>
        /// Represents a reusable source of items that multiple connections can subscribe to in parallel
        /// <para/>
        /// Can be kept open forever or closed to mark an end of sequence
        /// <para/>
        /// Sends initial list of items on subscribe, can configure what items are sent
        /// </summary>
        /// <typeparam name="T"></typeparam>
        public sealed class PersistentSource<T>
            where T : notnull
        {
            private readonly SemaphoreSlim l_state = new(1, 1);
            private readonly HashSet<Subscriber> subscribers = [];
            private readonly IInitialListManager init_list_mngr;
            private Boolean is_closed = false;
            private Exception? error = null; // Only valid when is_closed

            /// <summary>
            /// </summary>
            /// <param name="make_init_list_mngr"></param>
            /// <param name="ping_stop_token"></param>
            /// <param name="ping_config">Default every 1 second if null. Can be set to Timeout.InfiniteTimeSpan to disable pinging</param>
            public PersistentSource(Func<InitialListManagerFactory, IInitialListManager> make_init_list_mngr, CancellationToken ping_stop_token, PingConfig? ping_config = null)
            {
                this.init_list_mngr = make_init_list_mngr.Invoke(new());
                ping_config ??= new()
                {
                    Interval = TimeSpan.FromSeconds(1),
                };
                if (ping_config is { Interval: var ping_interval } && ping_interval != Timeout.InfiniteTimeSpan)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            while (true)
                            {
                                if (ping_stop_token.IsCancellationRequested)
                                    break;
                                if (this.is_closed)
                                    break;
                                await Task.Delay(ping_interval, ping_stop_token);
                                using var lock_scope = await this.l_state.EnterScope(ping_stop_token);
                                await this.ForEachSubscriber(async subscriber => await subscriber.SendPing());
                            }
                        }
                        catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(ping_stop_token))
                        {
                            // Ignore
                        }
                        catch (Exception ex)
                        {
                            await Err.HandleDuringAsync(async () => await this.Close(ex, ping_stop_token));
                            Err.Handle(ex);
                            //WinSvcCommon.HandleCriticalError(ex, when_doing: $"pinging {nameof(PersistentSource<>)}<{typeof(T)}>");
                        }
                    });
                }
            }

            /// <summary>
            /// </summary>
            public readonly struct PingConfig
            {
                /// <summary>
                /// </summary>
                public required TimeSpan Interval { get; init; }
            }

            /// <summary>
            /// </summary>
            public async Task CheckDisconnected()
            {
                await this.ForEachSubscriber(async _ => { });
            }

            /// <summary>
            /// Adds an item and notifies all subscribers
            /// </summary>
            /// <param name="item"></param>
            public async Task Push(T item)
            {
                using var lock_scope = await this.l_state.EnterScope(cancel_token: default);
                if (this.is_closed)
                    throw new InvalidOperationException($"{this} is already closed");
                this.init_list_mngr.OnPushed(item);
                await this.ForEachSubscriber(async subscriber => await subscriber.Send(item));
            }

            /// <summary>
            /// Closes the source and notifies all subscribers
            /// </summary>
            public async Task Close(Exception? ex, CancellationToken cancel_token)
            {
                using var lock_scope = await this.l_state.EnterScope(cancel_token);
                if (this.is_closed)
                    throw new InvalidOperationException($"{this} is already closed");
                this.error = ex;
                this.is_closed = true;
                await this.ForEachSubscriber(async subscriber => await subscriber.Close(ex));
            }
            /// <summary>
            /// </summary>
            public Boolean IsClosed => this.is_closed;

            internal async Task ForEachSubscriber(Func<Subscriber, Task> act)
            {
                var subs_to_remove = new List<Subscriber>(this.subscribers.Count);
                async Task<Boolean> RunOnSub(Subscriber subscriber)
                {
                    if (subscriber.IsFinished)
                        return true;
                    try
                    {
                        await act.Invoke(subscriber);
                        return false;
                    }
                    catch (Exception ex)
                    {
                        if (subscriber.IsFinished)
                            return true;

                        var err_handler = subscriber.ErrHandler;
                        err_handler.Handle(ex);
                        await err_handler.HandleDuringAsync(async () => await subscriber.Close(ex));

                        return true;
                    }
                }

                foreach (var subscriber in this.subscribers.ToArray())
                {
                    if (await RunOnSub(subscriber))
                    {
                        subscriber.Dispose();
                        subs_to_remove.Add(subscriber);
                    }
                }
                this.subscribers.ExceptWith(subs_to_remove);
            }

            /// <summary>
            /// </summary>
            public async Task<Subscriber> Subscribe(RpcConnection.Usage connection)
            {
                var subscriber = new Subscriber(connection);

                await connection.ReportErrorsWhile(async () =>
                {
                    using var lock_scope = await this.l_state.EnterScope(connection.FinishToken);

                    await ChannelInitialItems.Send(connection, this.init_list_mngr.GetClientInitialItems());

                    if (this.is_closed)
                        await subscriber.Close(this.error);
                    else
                        this.subscribers.Add(subscriber);

                });

                return subscriber;
            }

            private static String ServerSourceClassName { get; } = $"{nameof(RpcStreamedBinding)}.{nameof(SplitChannels)}.{nameof(PersistentSource<>)}<{typeof(T).Name}>";
            /// <summary>
            /// </summary>
            public override String ToString() => ServerSourceClassName;

            /// <summary>
            /// </summary>
            public sealed class Subscriber : IDisposable
            {
                private readonly ChannelWrite<T> write_channel;
                private readonly TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

                internal Subscriber(RpcConnection.Usage connection)
                {
                    this.write_channel = new(connection);
                }

                internal Err.InitedHandler ErrHandler => this.write_channel.ErrHandler;

                internal Boolean IsFinished => this.write_channel.FinishToken.IsCancellationRequested;

                internal async Task SendPing() => await this.write_channel.SendPing();

                internal async Task Send(T item) => await this.write_channel.Send(item);

                internal async Task Close(Exception? ex)
                {
                    if (ex is { })
                    {
                        this.tcs.TrySetException(ex);
                        return;
                    }
                    await this.write_channel.SendStop();
                    this.tcs.TrySetResult();
                }

                /// <summary>
                /// Returns a task that completes when the <see cref="PersistentSource{T}"/> is closed
                /// </summary>
                public Task PromiseToClose => this.tcs.Task;

                /// <summary>
                /// </summary>
                public void Dispose()
                {
                    this.tcs.TrySetCanceled();
                }

                /// <summary>
                /// </summary>
                public override String ToString() =>
                    $"{ServerSourceClassName}.{nameof(Subscriber)} => {this.write_channel}";

            }

            /// <summary>
            /// Manages what items are sent to each client on connect
            /// </summary>
            public interface IInitialListManager
            {
                /// <summary>
                /// </summary>
                public void OnPushed(T item);
                /// <summary>
                /// </summary>
                public ICollection<T> GetClientInitialItems();
            }

            /// <summary>
            /// </summary>
            public readonly struct InitialListManagerFactory
            {
                /// <summary>
                /// Creates manager that stores all pushed items forever, and sends complete history to each new client
                /// </summary>
                public IInitialListManager CreatePermaHolder() => new InitialListPermaHolder();
                /// <summary>
                /// Creates manager that doesn't store any pushed items and generates the initial list from scratch for each new client
                /// </summary>
                /// <param name="act"></param>
                /// <returns></returns>
                public IInitialListManager CreateRegenerator(Func<ICollection<T>> act) => new InitialListRegenerator() { RegenerateInitialList = act };
            }

            private sealed class InitialListPermaHolder : IInitialListManager
            {
                private readonly List<T> items = [];
                public void OnPushed(T item) => this.items.Add(item);
                public ICollection<T> GetClientInitialItems() => this.items.ToArray();
            }

            private sealed class InitialListRegenerator : IInitialListManager
            {
                public required Func<ICollection<T>> RegenerateInitialList { get; init; }
                public void OnPushed(T item) { }
                public ICollection<T> GetClientInitialItems() => this.RegenerateInitialList.Invoke();
            }

        }

        #endregion

        #region Internal

        internal enum ENextItemStatus : Byte
        {
            Invalid = 0,
            Sending,
            Stopped,
        }

        #endregion

    }

}
