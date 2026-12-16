using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

using SunSharpUtils.DataStash.Exceptions;
using SunSharpUtils.Ext.Bin;
using SunSharpUtils.Ext.Exceptions;
using SunSharpUtils.Ext.Linq;
using SunSharpUtils.Threading;
using SunSharpUtils.WinSvc;

namespace SunSharpUtils.DataStash;

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

//TODO Rename to RpcConnector, because both client and server and handled here
// - Also fix regions

/// <summary>
/// A factory for connections from client to server
/// </summary>
public sealed class RpcClientConnector(String target_description)
{
    private readonly String target_description = target_description;

    #region Init

    #region Common

    private abstract class Implementation
    {
        public required Err.InitedHandler ErrHandler { get; init; }
        public required Boolean DefaultIgnoreErrorsWhenServerNotPingable { get; init; }
        public required CancellationToken GlobalCancelToken { get; init; }

        public abstract TimeSpan PingLoopDelay { get; }
        public abstract Boolean CanRetry { get; }
        public abstract Task UseNewConnection(String target_description, String act_description, Func<RpcConnection.Usage, Task> use, CancellationToken cancel_token);
        public abstract void SetTriesLimit(out ERpcTriesLimitKind tries_limit_kind, out Int32 tries_limit);
    }

    private Implementation? implementation = null;
    private Implementation ImplementationOrThrow => this.implementation ?? throw new InvalidOperationException($"{this} is not initialized");

    #endregion

    #region Nested

    private sealed class ImplementationNested(RpcConnection.Usage parent_connection) : Implementation
    {
        private readonly RpcConnection.Usage parent_connection = parent_connection;
        private InterlockedBoolean is_being_used = false;

        public override TimeSpan PingLoopDelay => Timeout.InfiniteTimeSpan;

        public override Boolean CanRetry => false;

        public override void SetTriesLimit(out ERpcTriesLimitKind tries_limit_kind, out Int32 tries_limit) =>
            throw new InvalidOperationException();

        public override async Task UseNewConnection(String target_description, String act_description, Func<RpcConnection.Usage, Task> use, CancellationToken cancel_token)
        {
            if (!this.is_being_used.TrySetTrue())
                throw new InvalidOperationException($"{this.parent_connection} => {act_description}: Another nested call is ongoing, concurrent nested calls would mangle the socket");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.parent_connection.OuterCancelToken, cancel_token);

            await using var new_connection = this.parent_connection.BeingNested(act_description, can_read: true, can_write: true, cts.Token);

            await new_connection.WriteMessage((bw, _) => bw.WriteEnum(RpcStreamedBinding.Nested.ENextCallStatus.Calling));
            await use.Invoke(new_connection);

            // Only reset on success, because otherwise the connection is in an unknown state and should not be reused
            if (!this.is_being_used.TrySetFalse())
                throw new InvalidOperationException($"{new_connection}: {nameof(this.is_being_used)} was not set");
        }

    }

    /// <summary>
    /// Initializes temporary connector under another <see cref="RpcConnection"/>
    /// </summary>
    public void InitNested(RpcConnection.Usage parent_connection)
    {
        if (this.implementation is not null)
            throw new InvalidOperationException($"{this} is already initialized");
        this.implementation = new ImplementationNested(parent_connection)
        {
            ErrHandler = parent_connection.ErrHandler,
            DefaultIgnoreErrorsWhenServerNotPingable = false,
            GlobalCancelToken = parent_connection.OuterCancelToken,
        };
    }

    #endregion

    #region Socket

    /// <summary>
    /// </summary>
    public readonly struct InitUsingSocketsConfig()
    {
        /// <summary>
        /// </summary>
        public required String Host { get; init; }
        /// <summary>
        /// </summary>
        public required Int32 Port { get; init; }

        /// <summary>
        /// Default: 1 minute
        /// </summary>
        public TimeSpan ReceiveTimeout { get; init; } = TimeSpan.FromMinutes(1);
        /// <summary>
        /// Default: 1 second
        /// </summary>
        public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(1);
        /// <summary>
        /// Default: 1 second
        /// <para/>
        /// Ping loop will only start for streamed methods that need it
        /// <para/>
        /// Note: This is client config, but it should be lower than the server's receive timeout
        /// </summary>
        public TimeSpan PingLoopDelay { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// </summary>
        public Boolean CanRetry { get; init; } = true;
        /// <summary>
        /// </summary>
        public Boolean DefaultIgnoreErrorsWhenServerNotPingable { get; init; } = true;
        /// <summary>
        /// </summary>
        public Err.InitedHandler? ErrHandler { get; init; } = null;

        /// <summary>
        /// </summary>
        public override String ToString() =>
            $"{this.Host}:{this.Port}";
    }

    private sealed class ImplementationUsingSockets(InitUsingSocketsConfig config) : Implementation
    {
        private readonly InitUsingSocketsConfig config = config;
        private readonly Lock l_new_socket = new();

        public override TimeSpan PingLoopDelay => this.config.PingLoopDelay;

        public override Boolean CanRetry => this.config.CanRetry;

        public override void SetTriesLimit(out ERpcTriesLimitKind tries_limit_kind, out Int32 tries_limit)
        {
            tries_limit_kind = ERpcTriesLimitKind.Infinite;
            tries_limit = -1;
        }

        public override async Task UseNewConnection(String target_description, String act_description, Func<RpcConnection.Usage, Task> use, CancellationToken cancel_token)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                // -1 if Timeout.InfiniteTimeSpan
                ReceiveTimeout = (Int32)this.config.ReceiveTimeout.TotalMilliseconds,
                SendTimeout = (Int32)this.config.SendTimeout.TotalMilliseconds,
            };

            lock (this.l_new_socket)
                socket.Connect(this.config.Host, this.config.Port);
            await using var connection = RpcConnection.FromSocket(socket, act_description, this.ErrHandler, cancel_token);

            await using var connection_usage = connection.BeginUsage();

            await use.Invoke(connection_usage);
        }

        public override String ToString() => this.config.ToString();
    }

    /// <summary>
    /// Initializes the connector to connect to a server through a TCP socket
    /// </summary>
    public void InitUsingSockets(InitUsingSocketsConfig config, CancellationToken global_cancel_token)
    {
        if (this.implementation is not null)
            throw new InvalidOperationException($"{this} is already initialized");
        this.implementation = new ImplementationUsingSockets(config)
        {
            ErrHandler = config.ErrHandler ?? Err.DefaultHandlerOrThrow,
            DefaultIgnoreErrorsWhenServerNotPingable = config.DefaultIgnoreErrorsWhenServerNotPingable,
            GlobalCancelToken = global_cancel_token,
        };
    }

    #endregion

    #region STD IO

    /// <summary>
    /// </summary>
    public readonly struct InitUsingStdIoConfig()
    {
        /// <summary>
        /// </summary>
        public required Boolean RunAsUser { get; init; }
        /// <summary>
        /// </summary>
        public required String ExeToRun { get; init; }
        /// <summary>
        /// </summary>
        public String? Args { get; init; }
        /// <summary>
        /// </summary>
        public required String WorkingDir { get; init; }
        /// <summary>
        /// </summary>
        public Err.InitedHandler? ErrHandler { get; init; } = null;
    }

    private sealed class ImplementationUsingStdIo(InitUsingStdIoConfig config) : Implementation
    {
        private readonly InitUsingStdIoConfig config = config;

        public override TimeSpan PingLoopDelay => Timeout.InfiniteTimeSpan;

        public override Boolean CanRetry => true;

        public override void SetTriesLimit(out ERpcTriesLimitKind tries_limit_kind, out Int32 tries_limit)
        {
            tries_limit_kind = ERpcTriesLimitKind.Limited;
            tries_limit = 1;
        }

        public override async Task UseNewConnection(String target_description, String act_description, Func<RpcConnection.Usage, Task> use, CancellationToken cancel_token)
        {
            //TODO Try unify the 2 branches at least a bit
            if (!this.config.RunAsUser || !WindowsIdentity.GetCurrent().IsSystem)
            {
                var start_info = new ProcessStartInfo(this.config.ExeToRun, this.config.Args ?? String.Empty)
                {
                    WorkingDirectory = this.config.WorkingDir,

                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };

                using var proc = new Process()
                {
                    StartInfo = start_info,
                };
                proc.Start();

                proc.ErrorDataReceived += (o, e) =>
                {
                    if (e.Data is null)
                        return;
                    this.ErrHandler.Handle($"{target_description}: {e.Data}");
                };
                proc.BeginErrorReadLine();

                await using var connection = RpcConnection.FromProcess(proc, act_description, this.ErrHandler, cancel_token);

                await using var connection_usage = connection.BeginUsage();

                await use.Invoke(connection_usage);
            }
            else
            {
                await RunAsUser.UseCurrentUserTokens(async users =>
                {
                    if (users.Length != 1)
                        throw new InvalidOperationException($"Expected exactly one active user, but found {users.Length}");
                    using var proc = RunAsUser.StartProcess(users.Single(), new()
                    {
                        ExeFullFilePath = this.config.ExeToRun,
                        Arguments = this.config.Args,
                        WorkingDir = this.config.WorkingDir,

                        ShowWindow = false,
                        RedirectStdIn = true,
                        RedirectStdOut = true,
                        RedirectStdErr = true,
                    });

                    //proc.NetProcess.Exited += (o, e) =>
                    //{
                    //    Err.Handle($"RunAsUser Process {proc.NetProcess.Id} exited");
                    //};

                    var err_read_task = Task.Run(async () =>
                    {
                        var err_stream = proc.StdErr ?? throw null!;
                        var sr = new StreamReader(err_stream, leaveOpen: true);
                        while (true)
                        {
                            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel_token);
                            //cts.CancelAfter(TimeSpan.FromMinutes(1));
                            try
                            {
                                var line = await sr.ReadLineAsync(cts.Token);
                                if (line is null)
                                    break;
                                this.ErrHandler.Handle($"{target_description}: {line}");
                            }
                            catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(cts.Token))
                            {
                                break;
                            }
                        }
                    }, cancel_token).HandleException();

                    var in_stream = proc.StdIn ?? throw null!;
                    var out_stream = proc.StdOut ?? throw null!;
                    await using (var connection = RpcConnection.FromStreams($"RunAsUser Process {proc.NetProcess.Id} STD IO", out_stream, in_stream, act_description, this.ErrHandler, cancel_token))
                    {
                        await using var connection_usage = connection.BeginUsage();
                        await use.Invoke(connection_usage);
                    }

                    await err_read_task;
                });

            }

        }

        public override String ToString() => "STD IO";
    }

    /// <summary>
    /// Initializes the connector to launch a new process and connect to it through its STD IO streams
    /// </summary>
    public void InitUsingStdIo(InitUsingStdIoConfig config, CancellationToken global_cancel_token)
    {
        if (this.implementation is not null)
            throw new InvalidOperationException($"{this} is already initialized");
        this.implementation = new ImplementationUsingStdIo(config)
        {
            ErrHandler = config.ErrHandler ?? Err.DefaultHandlerOrThrow,
            DefaultIgnoreErrorsWhenServerNotPingable = false,
            GlobalCancelToken = global_cancel_token,
        };
    }

    #endregion

    #endregion

    #region Client-side

    #region Ping

    /// <summary>
    /// </summary>
    public async Task<Boolean> TryConnect(TimeSpan timeout)
    {
        try
        {
            var implementation = this.ImplementationOrThrow;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(implementation.GlobalCancelToken);
            cts.CancelAfter(timeout);
            await implementation.UseNewConnection(this.target_description, $"{nameof(TryConnect)} ping", async connection =>
            {
                await connection.WriteMessage((bw, _) => bw.WriteEnum(EConnectionType.Ping));
            }, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }
    /// <summary>
    /// Default timeout: 10 seconds
    /// </summary>
    public async Task<Boolean> TryConnect() => await this.TryConnect(TimeSpan.FromSeconds(10));

    #endregion

    #region Invoke

    #region Common

    /// <summary>
    /// </summary>
    public readonly struct ConnectCommonConfig()
    {
        /// <summary>
        /// </summary>
        public required String ActDescription { get; init; }
        /// <summary>
        /// </summary>
        public required Boolean? IgnoreErrorsWhenServerNotPingable { get; init; }
        /// <summary>
        /// </summary>
        public required Boolean StartPingLoop { get; init; }
        /// <summary>
        /// </summary>
        public required CancellationToken ExtraCancelToken { get; init; }
    }
    private interface IConnectionState
    {
        public Task InvokeConnectedAct(RpcConnection.Usage connection, Action clear_errors);
        public Boolean ShouldFailFast(Exception ex);
        public Boolean ShouldReportImmediately { get; }
        public void OnEnoughErrorsCollected(Int32 try_count, Exception[] unique_errors, Int32 total_error_count, String err_counts_str);
    }
    private async Task ConnectInternal<TCommand, TConnState>(TCommand command, Func<TConnState> new_conn_state, ConnectCommonConfig common_config, Boolean swalow_op_cancel, Int32? max_errors)
        where TCommand : struct, Enum
        where TConnState : IConnectionState
    {
        var implementation = this.ImplementationOrThrow;

        var ignore_errors_when_server_not_pingable = common_config.IgnoreErrorsWhenServerNotPingable ?? implementation.DefaultIgnoreErrorsWhenServerNotPingable;
        var ping_loop_delay = common_config.StartPingLoop ? implementation.PingLoopDelay : Timeout.InfiniteTimeSpan;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(implementation.GlobalCancelToken, common_config.ExtraCancelToken);
        var cancel_token = cts.Token;

        var try_i = 0;
        var errors = new List<Exception>();
        while (true)
        {
            try_i += 1;
            var conn_state = new_conn_state.Invoke();
            try
            {
                cancel_token.ThrowIfCancellationRequested();
                await implementation.UseNewConnection(this.target_description, common_config.ActDescription, async connection =>
                {
                    try
                    {
                        if (ping_loop_delay != Timeout.InfiniteTimeSpan)
                            connection.StartPingLoopIfRoot(ping_loop_delay);
                        await connection.WriteMessage((bw, _) => bw.WriteEnum(EConnectionType.Invoke));
                        await connection.WriteMessage((bw, _) => bw.WriteEnum(command));
                        await connection.ReportErrorsWhile(async () =>
                        {
                            await conn_state.InvokeConnectedAct(connection, errors.Clear);
                        });
                        await connection.FinishWithoutErrorIfRoot();
                    }
                    catch (RpcConnectionPrematureFinishException)
                    {
                        // Try to override the exception with the remote error message, if any
                        await connection.FinishWithoutErrorIfRoot();
                        throw;
                    }
                }, cancel_token);
                break;
            }
            catch (RpcConnectionPrematureFinishException)
            {
                // If server returns an error in the middle of the connection, RpcConnectionReturnedErrorException is thrown replacing this exception
                // So if we are here, it means server just cut the connection without listening the rest of the client messages (e.g. the rest of CtS channel)
                throw;
            }
            catch (RpcConnectionReturnedErrorException)
            {
                throw;
            }
            catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(cancel_token))
            {
                if (swalow_op_cancel)
                    break;
                throw;
            }
            catch (Exception ex)
            {
                if (ignore_errors_when_server_not_pingable && !await this.TryConnect())
                {
                    do
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), cancel_token);
                        cancel_token.ThrowIfCancellationRequested();
                    } while (!await this.TryConnect());
                    continue;
                }

                if (conn_state.ShouldFailFast(ex))
                    throw;

                if (conn_state.ShouldReportImmediately)
                {
                    implementation.ErrHandler.Handle($"{this}: Error executing [{common_config.ActDescription}]\n{ex}");
                    if (errors.Count != 0)
                        throw new InvalidOperationException($"{this}: {nameof(errors)} should be empty when {nameof(conn_state.ShouldReportImmediately)} is true");
                }
                else
                {
                    if (max_errors is null)
                        throw new InvalidOperationException($"{this}: {nameof(max_errors)} must be set when {nameof(conn_state.ShouldReportImmediately)} is false");
                    errors.Add(ex);
                    if (errors.Count >= max_errors)
                    {
                        var error_lookup = errors.ToLookup(ex => ex.ToString());
                        var counts_str = error_lookup.Select(g => g.Count()).JoinToString(',');
                        var unique_errors = error_lookup.Select(g => g.First()).ToArray();
                        conn_state.OnEnoughErrorsCollected(try_i, unique_errors, errors.Count, counts_str);
                        errors.Clear();
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancel_token);
            }
        }
    }

    #endregion

    #region Blocking

    /// <summary>
    /// </summary>
    public readonly struct ConnectBlockingConfig()
    {
        /// <summary>
        /// </summary>
        public required ERpcTriesLimitKind TriesLimitKind { get; init; }
        /// <summary>
        /// </summary>
        public required Int32 TriesLimit { get; init; }
    }

    private readonly struct BlockingConnectionState : IConnectionState
    {
        public required Func<RpcConnection.Usage, Task> ConnectedAct { get; init; }
        public required Boolean ShouldReportImmediately { get; init; }
        public required Boolean ShouldAlwaysFailFast { get; init; }

        public async Task InvokeConnectedAct(RpcConnection.Usage connection, Action clear_errors) =>
            await this.ConnectedAct.Invoke(connection);

        public Boolean ShouldFailFast(Exception ex)
        {
            if (this.ShouldAlwaysFailFast)
                return true;
            if (ex is IRpcConnectionNonRetryableException)
                return true;
            return false;
        }

        public void OnEnoughErrorsCollected(Int32 try_count, Exception[] unique_errors, Int32 total_error_count, String err_counts_str) =>
            throw new AggregateException($"{this}: Failed to connect after {try_count} tries with {unique_errors.Length}/{total_error_count} unique errors ([{err_counts_str}] times)", unique_errors);

    }

    /// <summary>
    /// </summary>
    public async Task ConnectBlocking<TCommand>(TCommand command, Func<RpcConnection.Usage, Task> act, ConnectCommonConfig common_config, ConnectBlockingConfig blocking_config)
        where TCommand : struct, Enum
    {
        var implementation = this.ImplementationOrThrow;

        var tries_limit_kind = blocking_config.TriesLimitKind;
        var tries_limit = blocking_config.TriesLimit;
        if (!implementation.CanRetry)
        {
            tries_limit_kind = ERpcTriesLimitKind.Limited;
            tries_limit = 1;
        }
        else if (tries_limit_kind is ERpcTriesLimitKind.BasedOnConnectorInit)
            implementation.SetTriesLimit(out tries_limit_kind, out tries_limit);

        await this.ConnectInternal(
            command,
            () => new BlockingConnectionState
            {
                ConnectedAct = act,
                ShouldReportImmediately = tries_limit_kind is ERpcTriesLimitKind.Infinite,
                ShouldAlwaysFailFast = tries_limit_kind is ERpcTriesLimitKind.Limited && tries_limit is 1,
            },
            common_config,
            swalow_op_cancel: false,
            max_errors: tries_limit_kind switch
            {
                ERpcTriesLimitKind.Infinite => null,
                ERpcTriesLimitKind.Limited => tries_limit,
                _ => throw new NotImplementedException($"tries_limit_kind={tries_limit_kind}")
            }
        );
    }

    /// <summary>
    /// </summary>
    public async Task<TResult> ConnectBlocking<TCommand, TResult>(TCommand command, Func<RpcConnection.Usage, Task<TResult>> act, ConnectCommonConfig common_config, ConnectBlockingConfig blocking_config)
        where TCommand : struct, Enum
    {
        var result = default(ValueTuple<TResult>?);
        await this.ConnectBlocking(command, async conn =>
        {
            result = new(await act.Invoke(conn));
        }, common_config, blocking_config);
        return (result ?? throw null!).Item1;
    }

    #endregion

    #region Deferred

    /// <summary>
    /// </summary>
    public readonly struct ConnectDeferredConfig()
    {
        /// <summary>
        /// </summary>
        public required Int32 MinInitialConnectErrorCountBeforeReport { get; init; }
    }

    internal sealed class DeferredConnectionState() : IConnectionState
    {
        public required Err.InitedHandler ErrHandler { get; init; }
        public required Func<RpcConnection.Usage, Action, Task> Act { get; init; }

        public async Task InvokeConnectedAct(RpcConnection.Usage connection, Action clear_errors)
        {
            await this.Act.Invoke(connection, () =>
            {
                this.ShouldReportImmediately = true;
                clear_errors.Invoke();
            });
        }

        public Boolean ShouldFailFast(Exception ex) => false;

        public required Boolean ShouldReportImmediately { get; set; }

        public void OnEnoughErrorsCollected(Int32 try_count, Exception[] unique_errors, Int32 total_error_count, String err_counts_str) =>
            this.ErrHandler.Handle($"{this}: Failed to init streaming after {try_count} tries with {unique_errors.Length}/{total_error_count} unique errors ([{err_counts_str}] times):\n\n{unique_errors.JoinToString("\n\n")}");

    }

    /// <summary>
    /// </summary>
    public void ConnectDeferred<TCommand>(TCommand command, Func<RpcConnection.Usage, Action, Task> act, ConnectCommonConfig common_config, ConnectDeferredConfig deferred_config)
        where TCommand : struct, Enum
    {
        var implementation = this.ImplementationOrThrow;
        var err_handler = implementation.ErrHandler;

        var thr = new Thread(ThreadProc)
        {
            Name = $"{common_config.ActDescription} processing thread",
            IsBackground = false,
        };
        thr.Start();

        void ThreadProc() => err_handler.HandleDuring(() =>
        {
            this.ConnectInternal(
                command,
                () => new DeferredConnectionState
                {
                    ErrHandler = err_handler,
                    Act = act,
                    ShouldReportImmediately = deferred_config.MinInitialConnectErrorCountBeforeReport is 1,
                },
                common_config,
                swalow_op_cancel: true,
                max_errors: deferred_config.MinInitialConnectErrorCountBeforeReport
            ).GetAwaiter().GetResult();
        });
    }

    #endregion

    #endregion

    #endregion

    #region Server-side

    /// <summary>
    /// </summary>
    public interface IClientProcessor
    {
        /// <summary>
        /// Routes client commands received over pre-created connection to different methods based on the read enums
        /// </summary>
        public Task ProcessNestedClient(RpcConnection.Usage parent_connection);
        /// <summary>
        /// Routes the client command in TCP socket to different methods based on the read enums
        /// </summary>
        public Task ProcessSocketClient(Socket socket, CancellationToken cancel_token, Err.InitedHandler? err_handler = null);
        /// <summary>
        /// Routes the client command in Console.In/Out to different methods based on the read enums
        /// </summary>
        public Task ProcessStdIoClient(CancellationToken cancel_token);
    }
    /// <summary>
    /// </summary>
    public sealed class ClientProcessor<TCommand>(String rpc_class_name, KeyValuePair<TCommand, Func<RpcConnection.Usage, Task>>[] command_handlers) : IClientProcessor
        where TCommand : struct, Enum
    {
        private readonly String act_description = $"{rpc_class_name} client processing";
        private readonly FrozenDictionary<TCommand, Func<RpcConnection.Usage, Task>> command_handlers_dict = command_handlers.ToFrozenDictionary();

        /// <inheritdoc/>
        public async Task ProcessNestedClient(RpcConnection.Usage parent_connection)
        {
            await using var connection = parent_connection.BeingNested("nested call", can_read: true, can_write: true, parent_connection.OuterCancelToken);
            await this.ConnectServer(connection);
        }

        /// <inheritdoc/>
        public async Task ProcessSocketClient(Socket socket, CancellationToken cancel_token, Err.InitedHandler? err_handler)
        {
            await using var connection_core = RpcConnection.FromSocket(socket, this.act_description, err_handler, cancel_token);
            await this.ConnectServer(connection_core);
        }

        /// <inheritdoc/>
        public async Task ProcessStdIoClient(CancellationToken cancel_token)
        {
            await using var connection_core = RpcConnection.FromStdIo(this.act_description, err_handler: null, cancel_token);
            await this.ConnectServer(connection_core);
        }

        private async Task ConnectServer(RpcConnection connection_core)
        {
            await using var connection = connection_core.BeginUsage();
            await this.ConnectServer(connection);
        }

        private async Task ConnectServer(RpcConnection.Usage connection)
        {
            try
            {
                var connection_type = await connection.ReadMessage((br, _) => br.ReadEnum<EConnectionType>());
                switch (connection_type)
                {
                    case EConnectionType.Ping:
                        return;
                    case EConnectionType.Invoke:
                        break; // Continue to handle_command.Invoke
                    default:
                        throw new InvalidDataException($"{connection}: Unknown {nameof(EConnectionType)}: {connection_type}");
                }

                var client_cmd = await connection.ReadMessage((br, _) => br.ReadEnum<TCommand>());
                if (!this.command_handlers_dict.TryGetValue(client_cmd, out var command_handler))
                    throw new InvalidDataException($"{connection}: Unknown client command: {client_cmd}");

                await connection.ReportErrorsWhile(async () =>
                {
                    await command_handler.Invoke(connection);
                });

                await connection.FinishWithoutErrorIfRoot();
            }
            catch (RpcConnectionPrematureFinishException)
            {
                // Try to override the exception with the remote error message, if any
                await connection.FinishWithoutErrorIfRoot();
                throw;
            }
        }

    }

    //TODO This has no buisness being in a common lib, that is also used by the client apps
    // - But that is mainly a problem of RPC being part of DataStash lib
    // - When it is separate, I can move this to WinSvcCommon
    /// <summary>
    /// </summary>
    public readonly struct RpcListenerConfig()
    {
        /// <summary>
        /// </summary>
        public required Int32 Port { get; init; }
        /// <summary>
        /// </summary>
        public required IClientProcessor ClientProcessor { get; init; }
        /// <summary>
        /// </summary>
        public required CancellationToken SvcStopToken { get; init; }

        /// <summary>
        /// Default: 1 minute
        /// </summary>
        public TimeSpan ReceiveTimeout { get; init; } = TimeSpan.FromMinutes(1);
        /// <summary>
        /// Default: 1 second
        /// </summary>
        public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(1);
    }
    /// <summary>
    /// Calls <see cref="WinSvcCommon.StartSocketListener"/> with client handler implemented through given <see cref="IClientProcessor"/>
    /// </summary>
    /// <param name="config"></param>
    public static void StartRpcListener(RpcListenerConfig config)
    {
        var client_processor = config.ClientProcessor;
        var svc_stop_token = config.SvcStopToken;

        WinSvcCommon.StartSocketListener(new()
        {
            Port = config.Port,
            OnClient = async socket => await client_processor.ProcessSocketClient(socket, svc_stop_token),

            ReceiveTimeout = config.ReceiveTimeout,
            SendTimeout = config.SendTimeout,
        });
    }

    #endregion

    /// <summary>
    /// </summary>
    public override String ToString() =>
        $"RpcClientConnector[{this.target_description}]({this.implementation?.ToString() ?? "not initialized"})";

    private enum EConnectionType : SByte
    {
        Ping = -1,
        Invoke = -2,
    }

}
