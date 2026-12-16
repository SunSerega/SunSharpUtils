using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using SunSharpUtils.DataStash.Exceptions;
using SunSharpUtils.Ext.Bin;
using SunSharpUtils.Ext.Exceptions;
using SunSharpUtils.Threading;

namespace SunSharpUtils.DataStash;

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

//TODO Since I made arbitrary stream-based RpcConnection close those streams on Finish - I need to make sure StdIO case doesn't fail because of double-close

//TODO Blocking vs Deferred doesn't make much sense anymore
// - Blocking is async, so it doesn't have to be awaited
// - Deferred could be waited on, if only it actually returned its internal thread as task
//TODO One difference is error handling
// - Deferred is supposed to be better for streaming with inf retry, but it's not quite right either
// - When I hibernate, sometimes connection fails while streaming, but then TryConnect works immediately, so this fail gets reported

//TODO VRCT needs a mechanism to require a magic number from client on connect, to guard against crawlers (and collect info on them)
// - I think I'd want a generic system and a dedicated svc for collection bogus requests
// - And eventually trying to counter-crawl them
// --- By giving out fake answers
// --- By running own probes (but only from VPSs, not from my home IP)

//TODO Instead of flushing immediately, I can use DelayedUpdater
// - Allow manual immediate flush, for code-gen to use after sending all input parameters for a call

//TODO Maybe rename:
// - RpcConnection => RpcConnection.Core
// - RpcConnection.Usage => RpcConnection

//TODO In some cases, like Core=>ModelRunner connection or Core=>HistoryKeeper for one thread - it is better to use nested connections, so 1 socket can get reused
// - But then I need to handle reconnects of the socket gracefully
// - I can definitely make that part of code-gen, but first prob build it manually in a few places, so I can think about what I'd need from this system

//TOOD Can I make typed exceptions part of the protocol?
// - Model runner sometimes needs to exit with proper type of error and typed data
// --- For now it sends this error as just another type of gen update
// --- But if it exits without throwing, it receives the error it gave the client right back, as a huge irrelevant stack trace
// - Adding this complication to Finish ACK packet could create a lot of new edge cases
// - Maybe another packet type of interrupting streaming with an error / final return value?

/// <summary>
/// </summary>
public interface IRpcConnectionInfo
{
    /// <summary>
    /// </summary>
    public Err.InitedHandler ErrHandler { get; }
    /// <summary>
    /// List of objects that should be disposed when this sub-connection goes out of scope
    /// </summary>
    public AsyncDisposeList DisposeList { get; }
    /// <summary>
    /// Passed to the constructor of the RpcConnection
    /// </summary>
    public CancellationToken OuterCancelToken { get; }
    /// <summary>
    /// Canceled if either <see cref="OuterCancelToken"/> is canceled or the connection is finished (normally or with an error)
    /// </summary>
    public CancellationToken FinishToken { get; }
}

/// <summary>
/// </summary>
public sealed class RpcConnection : IAsyncDisposable
{
    private readonly Implementation implementation;
    private readonly String description;
    private readonly Err.InitedHandler err_handler;
    private readonly CancellationToken outer_cancel_token;
    private readonly CancellationTokenSource cts_finish;

    // Runtime temporary state
    private Byte[]? unprocessed_read_packet = null;
    private Task? ping_loop_task = null;

    // State flags
    private Boolean read_unrecoverable = false;
    private Boolean write_unrecoverable = false;
    private InterlockedBoolean is_finished = false;

    // Concurency guards
    private readonly SemaphoreSlim l_read = new(1, 1);
    private readonly SemaphoreSlim l_write = new(1, 1);

    #region Public interface

    #region Constructors

    private RpcConnection(Implementation implementation, String description, Err.InitedHandler? err_handler, CancellationToken cancel_token)
    {
        this.implementation = implementation;
        this.description = description;
        this.err_handler = err_handler ?? Err.DefaultHandlerOrThrow;
        this.outer_cancel_token = cancel_token;
        this.cts_finish = CancellationTokenSource.CreateLinkedTokenSource(cancel_token);
        this.FinishToken = this.cts_finish.Token;
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromSocket(Socket socket, String act_description, Err.InitedHandler? err_handler, CancellationToken cancel_token)
    {
        socket.LingerState = new(true, seconds: 10); // Try to send any remaining data for 10 seconds before closing the socket
        var implementation = new ImplementationWithSocket(socket);
        return new RpcConnection(implementation, description: $"{nameof(RpcConnection)}[{socket.LocalEndPoint} => {socket.RemoteEndPoint}]({act_description})", err_handler, cancel_token);
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromStreams(String conn_description, Stream read_stream, Stream write_stream, String act_description, Err.InitedHandler? err_handler, CancellationToken cancel_token)
    {
        var implementation = new ImplementationWithStreams(read_stream, write_stream);
        return new RpcConnection(implementation, description: $"{nameof(RpcConnection)}[{conn_description}]({act_description})", err_handler, cancel_token);
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromStdIo(String act_description, Err.InitedHandler? err_handler, CancellationToken cancel_token)
    {
        var read_stream = Console.OpenStandardInput();
        var write_stream = Console.OpenStandardOutput();
        return FromStreams(conn_description: "This Process STD IO", read_stream, write_stream, act_description, err_handler, cancel_token);
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromProcess(Process proc, String act_description, Err.InitedHandler? err_handler, CancellationToken cancel_token)
    {
        var read_stream = proc.StandardOutput.BaseStream;
        var write_stream = proc.StandardInput.BaseStream;
        return FromStreams(conn_description: $"Process {proc.Id} STD IO", read_stream, write_stream, act_description, err_handler, cancel_token);
    }

    #endregion

    #region Properties

    /// <inheritdoc/>
    public Err.InitedHandler ErrHandler => this.err_handler;

    /// <inheritdoc/>
    public CancellationToken OuterCancelToken => this.outer_cancel_token;

    /// <inheritdoc/>
    public CancellationToken FinishToken { get; }

    #endregion

    #region Usage

    /// <summary>
    /// </summary>
    public Usage BeginUsage() => new(parent: null, this, act_description: "Root", can_read: true, can_write: true, this.OuterCancelToken, this.FinishToken);

    /// <summary>
    /// </summary>
    public sealed class Usage : IAsyncDisposable, IRpcConnectionInfo
    {
        private readonly Usage? parent;
        private readonly RpcConnection connection;
        private readonly String act_description;
        private readonly Boolean original_can_read;
        private readonly Boolean original_can_write;
        private Boolean can_read;
        private Boolean can_write;
        private readonly CancellationToken outer_cancel_token;
        private readonly CancellationTokenSource cts_finish;
        private InterlockedBoolean is_disposed = false;

        internal Usage(Usage? parent, RpcConnection connection, String act_description, Boolean can_read, Boolean can_write, CancellationToken outer_cancel_token, CancellationToken finish_token)
        {
            this.parent = parent;
            this.connection = connection;
            this.act_description = act_description;
            this.original_can_read = can_read;
            this.original_can_write = can_write;
            this.can_read = can_read;
            this.can_write = can_write;
            this.outer_cancel_token = outer_cancel_token;
            this.cts_finish = CancellationTokenSource.CreateLinkedTokenSource(finish_token);
            this.FinishToken = this.cts_finish.Token;
            this.DisposeList = new()
            {
                ErrHandler = connection.ErrHandler
            };
        }

        /// <inheritdoc/>
        public Err.InitedHandler ErrHandler => this.connection.ErrHandler;
        /// <inheritdoc/>
        public AsyncDisposeList DisposeList { get; }
        /// <inheritdoc/>
        public CancellationToken OuterCancelToken => this.outer_cancel_token;
        /// <inheritdoc/>
        public CancellationToken FinishToken { get; }

        /// <summary>
        /// </summary>
        public Usage BeingNested(String nested_act_description, Boolean can_read, Boolean can_write, CancellationToken outer_cancel_token)
        {
            if (this.is_disposed)
                throw new InvalidOperationException($"{this} is already disposed");
            if (can_read && !this.can_read)
                throw new InvalidOperationException($"{this}: Cannot create child usage with read permission");
            if (can_write && !this.can_write)
                throw new InvalidOperationException($"{this}: Cannot create child usage with write permission");
            if (can_read)
                this.can_read = false;
            if (can_write)
                this.can_write = false;
            return new(parent: this, connection: this.connection, act_description: nested_act_description, can_read, can_write, outer_cancel_token, this.FinishToken);
        }

        /// <summary>
        /// </summary>
        public async Task WriteMessage(Action<BinaryWriter, IRpcConnectionInfo> write_payload)
        {
            if (this.is_disposed)
                throw new InvalidOperationException($"{this} is already disposed");
            if (!this.can_write)
                throw new InvalidOperationException($"{this} does not have write permission");
            await this.connection.WriteMessage(bw => write_payload.Invoke(bw, this));
        }

        /// <summary>
        /// </summary>
        public async Task<T> ReadMessage<T>(Func<BinaryReader, IRpcConnectionInfo, T> read_payload)
        {
            if (this.is_disposed)
                throw new InvalidOperationException($"{this} is already disposed");
            if (!this.can_read)
                throw new InvalidOperationException($"{this} does not have read permission");
            return await this.connection.ReadMessage(br => read_payload.Invoke(br, this));
        }

        /// <summary>
        /// </summary>
        public async Task PingOnce()
        {
            if (this.is_disposed)
                throw new InvalidOperationException($"{this} is already disposed");
            if (!this.can_write)
                throw new InvalidOperationException($"{this} does not have write permission");
            await this.connection.PingOnce();
        }

        /// <summary>
        /// </summary>
        public void StartPingLoopIfRoot(TimeSpan delay)
        {
            if (this.is_disposed)
                throw new InvalidOperationException($"{this} is already disposed");
            if (this.parent is not null)
                return;
            this.connection.StartPingLoop(delay);
        }

        /// <summary>
        /// </summary>
        public async Task ReportErrorsWhile(Func<Task> act) =>
            await this.connection.ReportErrorsWhile(act);

        /// <summary>
        /// </summary>
        public async Task<T> ReportErrorsWhile<T>(Func<Task<T>> act) =>
            await this.connection.ReportErrorsWhile(act);

        /// <summary>
        /// </summary>
        public async Task ReportError(String error_message) =>
            await this.connection.ReportError(error_message);

        /// <summary>
        /// </summary>
        public async Task FinishWithoutErrorIfRoot()
        {
            if (this.is_disposed)
                throw new InvalidOperationException($"{this} is already disposed");
            if (this.parent is not null)
                return;
            await this.connection.FinishWithoutError();
        }

        /// <summary>
        /// </summary>
        public async Task DisposeConnectionIfRoot()
        {
            if (this.parent is not null)
                return;
            await this.connection.DisposeAsync();
        }

        /// <summary>
        /// </summary>
        public override String ToString()
        {
            var prev = this.parent is { } parent ? parent.ToString() : this.connection.ToString();
            return $"{prev}+Usage[read={this.original_can_read}/{this.can_read}, write={this.original_can_write}/{this.can_write}]({this.act_description})";
        }

        /// <summary>
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await this.DisposeList.DisposeAsync();
            if (!this.is_disposed.TrySetTrue())
                return;
            if (this.can_read != this.original_can_read)
                this.connection.ErrHandler.Handle($"{this}: Read permission was not returned after nested usage");
            if (this.can_write != this.original_can_write)
                this.connection.ErrHandler.Handle($"{this}: WritePacket permission was not returned after nested usage");
            if (this.parent is { } parent)
            {
                if (this.can_read)
                    parent.can_read = true;
                if (this.can_write)
                    parent.can_write = true;
            }
            this.cts_finish.Cancel();
            this.cts_finish.Dispose();
        }

    }

    #endregion

    #region ReportError

    private async Task ReportErrorsWhile(Func<Task> act)
    {
        try
        {
            await act.Invoke();
        }
        catch (Exception ex)
        {
            await this.ReportExceptionSafe(ex, when_doing: nameof(ReportErrorsWhile));
            throw;
        }
    }

    private async Task<T> ReportErrorsWhile<T>(Func<Task<T>> act)
    {
        try
        {
            return await act.Invoke();
        }
        catch (Exception ex)
        {
            await this.ReportExceptionSafe(ex, when_doing: nameof(ReportErrorsWhile));
            throw;
        }
    }

    private async Task ReportExceptionSafe(Exception ex, String when_doing)
    {
        if (ex is RpcConnectionPrematureFinishException)
            return;
        await this.err_handler.HandleDuringAsync(async () =>
        {
            try
            {
                await this.ReportError($"{this}: Error during {when_doing}: {ex}");
            }
            catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(this.OuterCancelToken))
            {
                // Ignore
            }
        });
    }

    private async Task ReportError(String error_message) =>
        await this.Finish(local_error_message: $"{error_message}\n--- End of error from remote {this} ---");

    #endregion

    #region Messages

    private async Task WriteMessage(Action<BinaryWriter> write_payload) =>
        await this.ReportErrorsWhile(async () => await this.WritePacket(EPacketKind.Message, write_payload, this.FinishToken));

    private async Task<T> ReadMessage<T>(Func<BinaryReader, T> read_payload)
    {
        return await this.ReportErrorsWhile(async () => await this.ReadPacket(EPacketKind.Message, read_payload, this.FinishToken));
    }

    private void StartPingLoop(TimeSpan delay)
    {
        if (delay == Timeout.InfiniteTimeSpan)
            throw new InvalidOperationException($"{this}: Cannot start ping loop with infinite delay");
        var t = Task.Run(async () =>
        {
            try
            {
                while (!this.is_finished)
                {
                    await Task.Delay(delay, this.FinishToken);
                    await this.PingOnce()
                        .WaitAsync(this.FinishToken); // Ping can fail, calling .Finish, which waits for ping loop to finish
                }
            }
            catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(this.FinishToken))
            {
                // Don't report
            }
            catch (Exception ex)
            {
                this.err_handler.Handle(ex);
            }
        });
        if (Interlocked.Exchange(ref this.ping_loop_task, t) is not null)
            throw new InvalidOperationException($"{this}: Ping loop started multiple times");
    }

    private async Task PingOnce() =>
        await this.ReportErrorsWhile(async () => await this.WritePacket(EPacketKind.Ping, bw => { }, this.FinishToken));

    /// <summary>
    /// </summary>
    public async Task FinishWithoutError()
    {
        await this.Finish(local_error_message: null);
    }

    #endregion

    #region Misc

    /// <summary>
    /// </summary>
    public override String ToString() => this.description;

    /// <summary>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!this.is_finished)
        {
            //this.err_handler.Handle($"Dispose without prior FinishWithoutError:\n{Environment.StackTrace}");
            await this.err_handler.HandleDuringAsync(this.FinishWithoutError);
        }
        this.cts_finish.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// </summary>
    ~RpcConnection()
    {
        if (!this.is_finished)
            this.err_handler.Handle($"{this} was not finished before being finalized");
    }

    #endregion

    #endregion

    #region Implementation

    private abstract class Implementation
    {
        public abstract Stream ReadStream { get; }
        public abstract Stream WriteStream { get; }
        public abstract TimeSpan ReadTimeout { get; }
        public abstract void CloseWrite();
        public abstract void CloseBoth();
    }

    private sealed class ImplementationWithSocket(Socket socket) : Implementation
    {
        private readonly Socket socket = socket;
        private readonly NetworkStream stream = new(socket);

        public override Stream ReadStream => this.stream;
        public override Stream WriteStream => this.stream;
        public override TimeSpan ReadTimeout => TimeSpan.FromMilliseconds(this.socket.ReceiveTimeout);
        public override void CloseWrite() => this.socket.Shutdown(SocketShutdown.Send);
        public override void CloseBoth() => this.socket.Close();
    }

    private sealed class ImplementationWithStreams(Stream read_stream, Stream write_stream) : Implementation
    {
        private readonly Stream read_stream = read_stream;
        private readonly Stream write_stream = write_stream;

        public override Stream ReadStream => this.read_stream;
        public override Stream WriteStream => this.write_stream;
        public override TimeSpan ReadTimeout => TimeSpan.FromSeconds(10);
        public override void CloseWrite()
        {
            this.write_stream.Close();
        }
        public override void CloseBoth()
        {
            this.ReadStream.Close();
            this.WriteStream.Close();
        }
    }

    private enum EPacketKind : Byte
    {
        Invalid = 0,
        Message,
        Finish,
        Ping,
    }

    private async Task WritePacket(EPacketKind kind, Action<BinaryWriter> write_payload, CancellationToken cancel_token)
    {
        cancel_token.ThrowIfCancellationRequested();

        if (this.write_unrecoverable)
            throw new InvalidOperationException($"{this} already had an unrecoverable write error, cannot write more data");
        var payload_stream = new MemoryStream(2048)
        {
            Position = sizeof(Int64),
        };
        var bw = new BinaryWriter(payload_stream);
        bw.WriteEnum(kind);
        write_payload.Invoke(bw);
        payload_stream.Position = 0;
        bw.Write(payload_stream.Length);
        payload_stream.Position = 0;

        using var lock_scope = await this.l_write.EnterScope(cancel_token);
        cancel_token.ThrowIfCancellationRequested();

        var raw_stream = this.implementation.WriteStream;
        try
        {
            await payload_stream.CopyToAsync(raw_stream, cancel_token);
            await raw_stream.FlushAsync(cancel_token);
        }
        catch //(Exception ex)
        {
            this.write_unrecoverable = true;
            // We are already in this.ReportErrorsWhile, reporting ex right now could cause deadlock due to this.l_write
            throw;
        }
    }

    private async Task<Byte[]> ReceiveNewPacket(CancellationToken cancel_token)
    {
        cancel_token.ThrowIfCancellationRequested();

        if (this.read_unrecoverable)
            throw new InvalidOperationException($"{this}: Cannot read packet, previous read was unrecoverable");

        async Task FillUpMemory(Memory<Byte> mem)
        {
            var left_to_read = mem;
            var raw_stream = this.implementation.ReadStream;
            try
            {
                while (left_to_read.Length != 0)
                {
                    using var linked_cts = CancellationTokenSource.CreateLinkedTokenSource(cancel_token);
                    linked_cts.CancelAfter(this.implementation.ReadTimeout);
                    var bytes_read = await raw_stream.ReadAsync(left_to_read, linked_cts.Token).AsTask().WaitAsync(linked_cts.Token);
                    if (bytes_read == 0)
                        throw new EndOfStreamException($"{this}: Unexpected end of stream while reading {mem.Length} bytes");
                    left_to_read = left_to_read[bytes_read..];
                }
            }
            catch (OperationCanceledException) when (!this.OuterCancelToken.IsCancellationRequested && !cancel_token.IsCancellationRequested)
            {
                throw new TimeoutException($"{this}: Timed out while waiting for data");
            }
        }

        try
        {
            var message_size_bytes = new Byte[sizeof(Int64)];
            await FillUpMemory(new Memory<Byte>(message_size_bytes));
            var message_size = BitConverter.ToInt64(message_size_bytes);
            message_size -= message_size_bytes.Length;

            var payload = new Byte[message_size];
            await FillUpMemory(new Memory<Byte>(payload));

            return payload;
        }
        catch //(Exception ex)
        {
            this.read_unrecoverable = true;
            // We are already in this.ReportErrorsWhile, reporting ex right now could cause deadlock due to this.l_read
            throw;
        }
    }

    private async Task<T> ReadPacket<T>(EPacketKind target_kind, Func<BinaryReader, T> read_payload, CancellationToken cancel_token)
    {
        //Debug.WriteLine($"{this}: Reading {target_kind} packet\n{Environment.StackTrace}");

        using var lock_scope = this.l_read.TryEnterScope()
            ?? throw new InvalidOperationException($"{this}: Concurrent reads are not allowed. This is a race condition");
        cancel_token.ThrowIfCancellationRequested();

        while (true)
        {
            var payload = this.unprocessed_read_packet ??= await this.ReceiveNewPacket(cancel_token);

            var payload_stream = new MemoryStream(payload);
            var br = new BinaryReader(payload_stream);
            var kind = br.ReadEnum<EPacketKind>();

            if (kind is not EPacketKind.Ping)
            {
                if (kind == target_kind)
                {
                    var result = read_payload.Invoke(br);
                    this.unprocessed_read_packet = null;
                    if (payload_stream.Position != payload_stream.Length)
                        this.err_handler.Handle($"{this}: Only {payload_stream.Position}/{payload_stream.Length} bytes were read from {kind} packet");
                    return result;
                }

                switch (target_kind)
                {
                    case EPacketKind.Message:
                        if (kind is not EPacketKind.Finish)
                            throw new NotImplementedException($"{this}: Unexpected packet kind {kind} while expecting {target_kind}");
                        // The finish will use this.unprocessed_read_packet to get the remote error message
                        throw new RpcConnectionPrematureFinishException();
                    case EPacketKind.Finish:
                        if (kind is not EPacketKind.Message)
                            throw new NotImplementedException($"{this}: Unexpected packet kind {kind} while expecting {target_kind}");
                        this.err_handler.Handle($"{this}: Found extra message packet, ignoring");
                        break;
                    default:
                        throw new InvalidOperationException($"{this}: Unexpected target_kind {target_kind}");
                }
            }

            this.unprocessed_read_packet = null;
        }
    }

    private async Task Finish(String? local_error_message)
    {
        //Debug.WriteLine($"{this}: Finishing; LocalError={local_error_message is not null}\n{Environment.StackTrace}");
        if (!this.is_finished.TrySetTrue())
        {
            if (!this.OuterCancelToken.IsCancellationRequested)
            {
                if (local_error_message is not null)
                    this.err_handler.Handle($"{this} was already finished and so couldn't report error: {local_error_message}");
            }
            return;
        }

        this.err_handler.HandleDuring(this.cts_finish.Cancel);

        try
        {
            using (await this.l_read.EnterScope(this.OuterCancelToken))
            {
                // Immediately dispose
            }
            // Both read and write for messages check for FinishToken after aquiring the lock, so they cannot mangle the socket

            if (this.ping_loop_task is { } ping_loop_task)
                await ping_loop_task;

            if (local_error_message is null && this.OuterCancelToken.IsCancellationRequested)
                local_error_message = $"{nameof(RpcConnection)} was canceled";

            var finish_errors = new List<Exception>();
            if (!this.write_unrecoverable)
            {
                try
                {
                    await this.WritePacket(EPacketKind.Finish, bw =>
                    {
                        bw.WriteNullable(local_error_message, (bw, error_message) => bw.Write(error_message));
                    }, this.OuterCancelToken);
                }
                catch (Exception ex)
                {
                    finish_errors.Add(ex);
                }
            }
            //Debug.WriteLine($"{this}: Closing write stream\n{Environment.StackTrace}");
            this.implementation.CloseWrite();

            if (!this.read_unrecoverable)
            {
                try
                {
                    var remote_error_message = await this.ReadPacket(EPacketKind.Finish, br => br.ReadNullableClass(br => br.ReadString()), this.OuterCancelToken);

                    if (local_error_message is null && remote_error_message is not null)
                        throw new RpcConnectionReturnedErrorException(this, remote_error_message);
                }
                catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(this.OuterCancelToken))
                {
                    // Don't report this
                }
                catch (Exception ex)
                {
                    finish_errors.Add(ex);
                }
            }

            try
            {
                var extra_byte = new Memory<Byte>(new Byte[1]);
                try
                {
                    while (true)
                    {
                        using var linked_cts = CancellationTokenSource.CreateLinkedTokenSource(this.OuterCancelToken);
                        linked_cts.CancelAfter(this.implementation.ReadTimeout);
                        var read_result = await this.implementation.ReadStream.ReadAsync(extra_byte, linked_cts.Token);
                        if (read_result == 0)
                            break;
                        if (this.read_unrecoverable)
                            continue;
                        var b = extra_byte.Span[0];
                        this.err_handler.Handle($"{this} received extra unexpected byte: 0x{b:X2} / {b} / {System.Text.Encoding.UTF8.GetString([b])}");
                    }
                }
                catch (OperationCanceledException) when (!this.OuterCancelToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"{this}: Timed out while waiting for extra data");
                }
            }
            catch (Exception ex)
            {
                finish_errors.Add(ex);
            }

            if (finish_errors.Count == 0)
                return;
            if (finish_errors.OfType<RpcConnectionReturnedErrorException>().SingleOrDefault() is { } rpc_ex)
                throw rpc_ex;
            else if (finish_errors.Count == 1)
                ExceptionDispatchInfo.Capture(finish_errors.Single()).Throw();
            else
                throw new AggregateException($"Caught {finish_errors.Count} errors while finishing {this}", finish_errors);
        }
        finally
        {
            this.err_handler.HandleDuring(this.implementation.CloseBoth);
        }
    }

    #endregion

}
