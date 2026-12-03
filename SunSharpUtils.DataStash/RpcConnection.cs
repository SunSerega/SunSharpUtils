using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using SunSharpUtils.Ext.Bin;
using SunSharpUtils.Ext.Exceptions;

namespace SunSharpUtils.DataStash;

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

/// <summary>
/// </summary>
public sealed class RpcConnection : IDisposable
{
    private readonly CancellationToken cancel_token;
    private readonly Func<Boolean> check_is_connected;
    private readonly Func<TimeSpan> get_read_timeout;
    private readonly Action close;
    private readonly BinaryReader br;
    private readonly BinaryWriter bw;
    private readonly String description;
    private Boolean had_error = false;
    private Boolean is_finished = false;
    /// <summary>
    /// </summary>
    public event Action? OnFinished = null;

    private RpcConnection(Func<Boolean> check_is_connected, Func<TimeSpan> get_read_timeout, Action close, Stream read_stream, Stream write_stream, String conn_description, String act_description, CancellationToken cancel_token)
    {
        this.cancel_token = cancel_token;
        this.check_is_connected = check_is_connected;
        this.get_read_timeout = get_read_timeout;
        this.close = close;
        this.br = new BinaryReader(read_stream);
        this.bw = new BinaryWriter(write_stream);
        this.description = $"{nameof(RpcConnection)}[{conn_description}]({act_description})";
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromSocket(Socket socket, String act_description, CancellationToken cancel_token)
    {
        socket.LingerState = new(true, 10); // Try to send any remaining data for 10 seconds before closing the socket
        var stream = new NetworkStream(socket);
        return new RpcConnection(
            () => socket.Connected, () => TimeSpan.FromMilliseconds(socket.ReceiveTimeout), socket.Close,
            stream, stream, conn_description: $"{socket.LocalEndPoint} => {socket.RemoteEndPoint}", act_description, cancel_token
        );
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromStreams(String conn_description, Action close, Stream read_stream, Stream write_stream, String act_description, CancellationToken cancel_token)
    {
        return new RpcConnection(() => true, () => TimeSpan.FromSeconds(10), close, read_stream, write_stream, conn_description, act_description, cancel_token);
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromStdIo(String act_description, CancellationToken cancel_token)
    {
        var read_stream = Console.OpenStandardInput();
        var write_stream = Console.OpenStandardOutput();
        return FromStreams(conn_description: "This Process STD IO", write_stream.Close, read_stream, write_stream, act_description, cancel_token);
    }

    /// <summary>
    /// </summary>
    public static RpcConnection FromProcess(Process proc, String act_description, CancellationToken cancel_token)
    {
        var read_stream = proc.StandardOutput.BaseStream;
        var write_stream = proc.StandardInput.BaseStream;
        return FromStreams(conn_description: $"Process {proc.Id} STD IO", write_stream.Close, read_stream, write_stream, act_description, cancel_token);
    }

    /// <summary>
    /// </summary>
    public Boolean IsConnected => this.check_is_connected.Invoke();

    /// <summary>
    /// </summary>
    public void ReportError(String error_message) => this.Finish(error_message: error_message);

    /// <summary>
    /// </summary>
    public async Task ReportErrorsWhileAsync(Func<Task> act)
    {
        try
        {
            await act.Invoke();
        }
        catch (Exception ex)
        {
            Err.HandleDuring(() => this.ReportError(error_message: $"{ex}\n--- End of stack trace from remote {this} ---"));
            this.had_error = true;
            throw;
        }
    }

    /// <summary>
    /// </summary>
    public void ReportErrorsWhile(Action act) =>
        this.ReportErrorsWhileAsync(() => { act.Invoke(); return Task.CompletedTask; }).GetAwaiter().GetResult();

    /// <summary>
    /// </summary>
    public void WriteMessage(Action<BinaryWriter, CancellationToken> write_payload) =>
        this.ReportErrorsWhile(() => this.Write(EPacketKind.Message, write_payload));

    /// <summary>
    /// </summary>
    public async Task ReadMessageAsync(Action<BinaryReader, CancellationToken> read_payload, CancellationToken read_cancel_token)
    {
        await this.ReportErrorsWhileAsync(() => this.ReadAsync(on_finish: () => throw new InvalidDataException($"{this}: Finished when expected to read a message"), on_message: read_payload, read_cancel_token));
        this.cancel_token.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// </summary>
    public async Task<T> ReadMessageAsync<T>(Func<BinaryReader, CancellationToken, T> read_payload, CancellationToken read_cancel_token)
    {
        var result = default(ValueTuple<T>?);
        await this.ReportErrorsWhileAsync(() => this.ReadAsync(on_finish: () => throw new InvalidDataException($"{this}: Finished when expected to read a message"), on_message: (br, cancel_token) => result = new(read_payload(br, cancel_token)), read_cancel_token));
        return (result ?? throw null!).Item1;
    }

    /// <summary>
    /// </summary>
    public T ReadMessage<T>(Func<BinaryReader, CancellationToken, T> read_payload) =>
        this.ReadMessageAsync(read_payload, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// </summary>
    public override String ToString() => this.description;

    /// <summary>
    /// </summary>
    public void FinishWithoutError()
    {
        this.Finish(error_message: null);
    }

    /// <summary>
    /// </summary>
    public void Dispose() => Err.HandleDuring(() => this.Finish(error_message: this.cancel_token.IsCancellationRequested ? $"{nameof(RpcConnection)} was canceled" : null));

    private enum EPacketKind : Byte
    {
        Message = 1,
        Finish = 2,
    }

    private void Write(EPacketKind kind, Action<BinaryWriter, CancellationToken> write_payload)
    {
        if (this.had_error)
            throw new InvalidOperationException($"{this} already had an error, cannot write more data");
        var mem = new MemoryStream(2048);
        var bw = new BinaryWriter(mem);
        bw.WriteEnum(kind);
        write_payload(bw, this.cancel_token);
        mem.Position = 0;

        try
        {
            mem.CopyTo(this.bw.BaseStream);
            this.bw.Flush();
        }
        catch
        {
            this.had_error = true;
            throw;
        }
    }

    private async Task ReadAsync(Action on_finish, Action<BinaryReader, CancellationToken> on_message, CancellationToken read_cancel_token)
    {
        try
        {
            var kind_bytes = new Byte[sizeof(EPacketKind)];
            try
            {
                using var linked_cts = CancellationTokenSource.CreateLinkedTokenSource(this.cancel_token, read_cancel_token);
                linked_cts.CancelAfter(this.get_read_timeout.Invoke());
                await this.br.BaseStream.ReadExactlyAsync(new Memory<Byte>(kind_bytes), linked_cts.Token).AsTask().WaitAsync(linked_cts.Token);
            }
            catch (OperationCanceledException) when (!this.cancel_token.IsCancellationRequested && !read_cancel_token.IsCancellationRequested)
            {
                throw new TimeoutException($"{this}: Timed out while waiting for data");
            }
            catch (EndOfStreamException)
            {
                this.cancel_token.ThrowIfCancellationRequested();
                throw new EndOfStreamException($"{this}: Stream ended unexpectedly");
            }
            var kind = (EPacketKind)kind_bytes.Single();
            switch (kind)
            {
                case EPacketKind.Finish:
                    var error_message = this.br.ReadNullableClass(br => br.ReadString());
                    if (error_message is not null)
                    {
                        this.had_error = true;
                        throw new RpcConnectionReturnedErrorException(this, error_message);
                    }
                    on_finish.Invoke();
                    break;
                case EPacketKind.Message:
                    on_message.Invoke(this.br, this.cancel_token);
                    break;
                default:
                    throw new NotImplementedException($"{this}: Unknown packet kind: {kind}");
            }
        }
        catch
        {
            this.had_error = true;
            throw;
        }
    }

    private void Finish(String? error_message)
    {
        try
        {
            if (this.is_finished)
                return;
            this.is_finished = true;
            if (this.OnFinished is { } on_finished)
                Err.HandleDuring(on_finished);
            if (this.had_error)
                return;

            Err.TryCatch(() =>
            {
                this.Write(EPacketKind.Finish, (bw, _) =>
                {
                    bw.WriteNullableClass(error_message, (bw, error_message) => bw.Write(error_message));
                });
            }, out var finish_write_ex);

            if (error_message is null)
            {
                try
                {
                    this.ReadAsync(on_finish: () => { }, on_message: (_, _) => throw new InvalidDataException($"{this}: Expected finish packet, but got message packet"), CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex.IsOnlyNestedOpCanceledExceptions(this.cancel_token))
                {
                    // Don't report this
                }
            }

            // Only executed if the read didn't throw RpcConnectionReturnedErrorException
            if (finish_write_ex is not null)
                ExceptionDispatchInfo.Capture(finish_write_ex).Throw();
        }
        finally
        {
            Err.HandleDuring(this.close);
        }
    }

}
