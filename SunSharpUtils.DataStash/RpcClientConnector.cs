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

using SunSharpUtils.Ext.Bin;
using SunSharpUtils.Ext.Exceptions;
using SunSharpUtils.Ext.Linq;
using SunSharpUtils.Threading;
using SunSharpUtils.WinSvc;

namespace SunSharpUtils.DataStash;

//TODO Extend RPC to also allow nested RPC classes
// - Client passes in delegate, using the instance of nested RPC class, and can use any methods of that class in any order

//TODO Deal with async better
// - Right now the blocking streamed method forces task wait in current thread
// - Actually, any reads of RpcEnumerable will be async, so I might as well force the whole RPC method to be async

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

/// <summary>
/// A factory for connections from client to server
/// </summary>
public sealed class RpcClientConnector(String target_description)
{
    private readonly String target_description = target_description;

    #region Init

    #region Common

    private abstract class IImplementation
    {
        public required Boolean DefaultIgnoreErrorsWhenServerNotPingable { get; init; }
        public required CancellationToken GlobalCancelToken { get; init; }

        public abstract void UseNewConnection(String target_description, String act_description, Action<RpcConnection> use, CancellationToken cancel_token);
        public abstract void SetTriesLimit(out ETriesLimitKind tries_limit_kind, out Int32 tries_limit);
    }

    private IImplementation? implementation = null;
    private IImplementation ImplementationOrThrow => this.implementation ?? throw new InvalidOperationException($"{this} is not initialized");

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
        /// </summary>
        public override String ToString() =>
            $"{this.Host}:{this.Port}";
    }

    private sealed class ImplementationUsingSockets(InitUsingSocketsConfig config) : IImplementation
    {
        private readonly InitUsingSocketsConfig config = config;
        private readonly Lock l_new_socket = new();

        public override void SetTriesLimit(out ETriesLimitKind tries_limit_kind, out Int32 tries_limit)
        {
            tries_limit_kind = ETriesLimitKind.Infinite;
            tries_limit = -1;
        }

        public override void UseNewConnection(String target_description, String act_description, Action<RpcConnection> use, CancellationToken cancel_token)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                // -1 if Timeout.InfiniteTimeSpan
                ReceiveTimeout = (Int32)this.config.ReceiveTimeout.TotalMilliseconds,
                SendTimeout = (Int32)this.config.SendTimeout.TotalMilliseconds,
            };

            lock (this.l_new_socket)
                socket.Connect(this.config.Host, this.config.Port);
            using var connection = RpcConnection.FromSocket(socket, act_description, cancel_token);

            use.Invoke(connection);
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
            DefaultIgnoreErrorsWhenServerNotPingable = true,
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
    }

    private sealed class ImplementationUsingStdIo(InitUsingStdIoConfig config) : IImplementation
    {
        private readonly InitUsingStdIoConfig config = config;

        public override void SetTriesLimit(out ETriesLimitKind tries_limit_kind, out Int32 tries_limit)
        {
            tries_limit_kind = ETriesLimitKind.Limited;
            tries_limit = 1;
        }

        public override void UseNewConnection(String target_description, String act_description, Action<RpcConnection> use, CancellationToken cancel_token)
        {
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
                    Err.Handle($"{target_description}: {e.Data}");
                };
                proc.BeginErrorReadLine();

                using var connection = RpcConnection.FromProcess(proc, act_description, cancel_token);

                use.Invoke(connection);
            }
            else
            {
                RunAsUser.UseCurrentUserTokens(users =>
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
                                Err.Handle($"{target_description}: {line}");
                            }
                            catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(cts.Token))
                            {
                                break;
                            }
                        }
                    }, cancel_token).HandleException();

                    var in_stream = proc.StdIn ?? throw null!;
                    var out_stream = proc.StdOut ?? throw null!;
                    using (var connection = RpcConnection.FromStreams($"RunAsUser Process {proc.NetProcess.Id} STD IO", close: () => { }, out_stream, in_stream, act_description, cancel_token))
                        use.Invoke(connection);

                    err_read_task.GetAwaiter().GetResult();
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
    public Boolean TryConnect(TimeSpan timeout)
    {
        try
        {
            var implementation = this.ImplementationOrThrow;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(implementation.GlobalCancelToken);
            cts.CancelAfter(timeout);
            implementation.UseNewConnection(this.target_description, $"{nameof(TryConnect)} ping", connection =>
            {
                connection.WriteMessage((bw, _) => bw.WriteEnum(EConnectionType.Ping));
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
    public Boolean TryConnect() => this.TryConnect(TimeSpan.FromSeconds(10));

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
        public required CancellationToken ExtraCancelToken { get; init; }
    }
    private interface IConnectionState
    {
        public void InvokeConnectedAct(RpcConnection connection, Action clear_errors, CancellationToken cancel_token);
        public Boolean ShouldFailFast(Exception ex);
        public Boolean ShouldReportImmediately { get; }
        public void OnEnoughErrorsCollected(Int32 try_count, Exception[] unique_errors, Int32 total_error_count, String err_counts_str);
    }
    private void ConnectForInvokeInternal<TCommand, TConnState>(TCommand command, Func<TConnState> new_conn_state, ConnectCommonConfig common_config, Boolean swalow_op_cancel, Int32? max_errors)
        where TCommand : struct, Enum
        where TConnState : IConnectionState
    {
        var implementation = this.ImplementationOrThrow;
        var ignore_errors_when_server_not_pingable = common_config.IgnoreErrorsWhenServerNotPingable ?? implementation.DefaultIgnoreErrorsWhenServerNotPingable;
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
                implementation.UseNewConnection(this.target_description, common_config.ActDescription, connection =>
                {
                    connection.WriteMessage((bw, _) => bw.WriteEnum(EConnectionType.Invoke));
                    connection.WriteMessage((bw, _) => bw.WriteEnum(command));
                    connection.ReportErrorsWhile(() => conn_state.InvokeConnectedAct(connection, errors.Clear, cancel_token));
                }, cancel_token);
                break;
            }
            catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(cancel_token))
            {
                if (swalow_op_cancel)
                    break;
                throw;
            }
            catch (Exception ex)
            {
                if (ignore_errors_when_server_not_pingable && !this.TryConnect())
                {
                    do
                    {
                        cancel_token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
                        cancel_token.ThrowIfCancellationRequested();
                    } while (!this.TryConnect());
                    continue;
                }

                if (conn_state.ShouldFailFast(ex))
                    throw;

                if (conn_state.ShouldReportImmediately)
                {
                    Err.Handle($"{this}: Error executing [{common_config.ActDescription}]\n{ex}");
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

                cancel_token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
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
        public required ETriesLimitKind TriesLimitKind { get; init; }
        /// <summary>
        /// </summary>
        public required Int32 TriesLimit { get; init; }
    }
    private readonly struct BlockingConnectionState : IConnectionState
    {
        public required Action<RpcConnection, CancellationToken> ConnectedAct { get; init; }
        public required Boolean ShouldReportImmediately { get; init; }
        public required Boolean ShouldAlwaysFailFast { get; init; }

        public void InvokeConnectedAct(RpcConnection connection, Action clear_errors, CancellationToken cancel_token) =>
            this.ConnectedAct.Invoke(connection, cancel_token);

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
    public void ConnectBlocking<TCommand>(TCommand command, Action<RpcConnection, CancellationToken> act, ConnectCommonConfig common_config, ConnectBlockingConfig blocking_config)
        where TCommand : struct, Enum
    {
        var tries_limit_kind = blocking_config.TriesLimitKind;
        var tries_limit = blocking_config.TriesLimit;
        if (tries_limit_kind is ETriesLimitKind.BasedOnConnectorInit)
            this.ImplementationOrThrow.SetTriesLimit(out tries_limit_kind, out tries_limit);

        this.ConnectForInvokeInternal(
            command,
            () => new BlockingConnectionState
            {
                ConnectedAct = act,
                ShouldReportImmediately = tries_limit_kind is ETriesLimitKind.Infinite,
                ShouldAlwaysFailFast = tries_limit_kind is ETriesLimitKind.Limited && tries_limit is 1,
            },
            common_config,
            swalow_op_cancel: false,
            max_errors: tries_limit_kind switch
            {
                ETriesLimitKind.Infinite => null,
                ETriesLimitKind.Limited => tries_limit,
                _ => throw new NotImplementedException($"tries_limit_kind={tries_limit_kind}")
            }
        );
    }
    /// <summary>
    /// </summary>
    public TResult ConnectBlocking<TCommand, TResult>(TCommand command, Func<RpcConnection, CancellationToken, TResult> act, ConnectCommonConfig common_config, ConnectBlockingConfig blocking_config)
        where TCommand : struct, Enum
    {
        var result = default(ValueTuple<TResult>?);
        this.ConnectBlocking(command, (conn, token) =>
        {
            result = new(act.Invoke(conn, token));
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
    private struct DeferredConnectionState() : IConnectionState
    {
        public required Func<RpcConnection, CancellationToken, Action> InitAct { get; init; }

        public void InvokeConnectedAct(RpcConnection connection, Action clear_errors, CancellationToken cancel_token)
        {
            var streaming_act = this.InitAct.Invoke(connection, cancel_token);
            this.ShouldReportImmediately = true;
            clear_errors.Invoke();
            streaming_act.Invoke();
        }

        public readonly Boolean ShouldFailFast(Exception ex) => false;

        public required Boolean ShouldReportImmediately { get; set; }

        public readonly void OnEnoughErrorsCollected(Int32 try_count, Exception[] unique_errors, Int32 total_error_count, String err_counts_str) =>
            Err.Handle($"{this}: Failed to init streaming after {try_count} tries with {unique_errors.Length}/{total_error_count} unique errors ([{err_counts_str}] times):\n\n{unique_errors.JoinToString("\n\n")}");

    }
    /// <summary>
    /// </summary>
    public void ConnectDeferred<TCommand>(TCommand command, Func<RpcConnection, CancellationToken, Action> init_act, ConnectCommonConfig common_config, ConnectDeferredConfig deferred_config)
        where TCommand : struct, Enum
    {
        var thr = new Thread(ThreadProc)
        {
            Name = $"{common_config.ActDescription} processing thread",
            IsBackground = false,
        };
        thr.Start();
        void ThreadProc() => Err.HandleDuring(() =>
        {
            this.ConnectForInvokeInternal(
                command,
                () => new DeferredConnectionState
                {
                    InitAct = init_act,
                    ShouldReportImmediately = deferred_config.MinInitialConnectErrorCountBeforeReport is 1,
                },
                common_config,
                swalow_op_cancel: true,
                max_errors: deferred_config.MinInitialConnectErrorCountBeforeReport
            );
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
        /// Routes the client command in socket to different methods based on the read enums
        /// </summary>
        public void ProcessConnectedClient(Socket socket, CancellationToken cancel_token);
        /// <summary>
        /// Routes the client command in Console.In to different methods based on the read enums
        /// </summary>
        public void ProcessStdIoClient(CancellationToken cancel_token);
    }
    /// <summary>
    /// </summary>
    public sealed class ClientProcessor<TCommand>(String rpc_class_name, KeyValuePair<TCommand, Func<RpcConnection, CancellationToken, Boolean>>[] command_handlers) : IClientProcessor
        where TCommand : struct, Enum
    {
        private readonly String act_description = $"{rpc_class_name}.ProcessConnectedClient";
        private readonly FrozenDictionary<TCommand, Func<RpcConnection, CancellationToken, Boolean>> command_handlers_dict = command_handlers.ToFrozenDictionary();

        /// <inheritdoc/>
        public void ProcessConnectedClient(Socket socket, CancellationToken cancel_token) =>
            ConnectServer(RpcConnection.FromSocket(socket, this.act_description, cancel_token), this.command_handlers_dict, cancel_token);

        /// <inheritdoc/>
        public void ProcessStdIoClient(CancellationToken cancel_token) =>
            ConnectServer(RpcConnection.FromStdIo(this.act_description, cancel_token), this.command_handlers_dict, cancel_token);

    }
    private static void ConnectServer<TCommand>(RpcConnection connection, FrozenDictionary<TCommand, Func<RpcConnection, CancellationToken, Boolean>> command_handlers, CancellationToken cancel_token)
        where TCommand : struct, Enum
    {
        var keep_connection_open = false;
        using var connection_disposer = new LambdaDisposable(() =>
        {
            if (keep_connection_open)
                return;
            connection.Dispose();
        });

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel_token);
        connection.OnFinished += () =>
        {
            cts.Cancel();
            cts.Dispose();
        };

        var connection_type = connection.ReadMessage((br, _) => br.ReadEnum<EConnectionType>());
        switch (connection_type)
        {
            case EConnectionType.Ping:
                return;
            case EConnectionType.Invoke:
                break; // Continue to handle_command.Invoke
            default:
                throw new InvalidDataException($"{connection}: Unknown {nameof(EConnectionType)}: {connection_type}");
        }

        var client_cmd = connection.ReadMessage((br, _) => br.ReadEnum<TCommand>());
        if (!command_handlers.TryGetValue(client_cmd, out var command_handler))
            throw new InvalidDataException($"{connection}: Unknown client command: {client_cmd}");

        keep_connection_open = command_handler.Invoke(connection, cancel_token);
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
            OnClient = socket => client_processor.ProcessConnectedClient(socket, svc_stop_token),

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
