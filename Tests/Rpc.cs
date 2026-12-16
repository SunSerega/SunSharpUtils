using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using SunSharpUtils;
using SunSharpUtils.DataStash;
using SunSharpUtils.DataStash.Exceptions;

namespace Tests;

//TODO Refactor these tests to cover all new possibilities
// - Maybe after I decided what to do with Blocking/Deferred split

//TODO Test client/server stopping withing reading all the items from the channel

//TODO Tests with PersistentSource don't need to wait 100ms
// - They can start putting items in when client-side receives initial server answer

//TODO Test client interrupting the connection using the cancel token
// - In all sorts of different connection states
// - Model runner spams errors currently

[TestClass]
public class Rpc
{

    [TestMethod]
    public async Task Test_Method1()
    {
        var received_method = false;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                await api.Method1(123, cancel_token);
            },
            OnMethod1 = async (x, _) =>
            {
                Assert.AreEqual(123, x);
                received_method = true;
            },
        });
        Assert.IsTrue(received_method, "OnMethod did not fire");
    }

    [TestMethod]
    public async Task Test_Method2()
    {
        var received_method = false;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                var result = await api.Method2(cancel_token);
                Assert.AreEqual(456, result);
            },
            OnMethod2 = async (_) =>
            {
                received_method = true;
                return 456;
            },
        });
        Assert.IsTrue(received_method, "OnMethod did not fire");
    }

    [TestMethod]
    public async Task Test_Method3ExpectedException()
    {
        var received_method = false;
        var received_exception = false;

        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                var ex = await AssertThrowsExceptionAsync<RpcConnectionReturnedErrorException>(async () =>
                {
                    await api.Method3ExpectedException(cancel_token);
                });
                Assert.IsTrue(ex.Message.Contains(nameof(ExampleRpcApi.ExpectedException)), $"Error message does not contain '{nameof(ExampleRpcApi.ExpectedException)}': {ex.Message}");
                received_exception = true;
            },
            OnMethod3ExpectedException = async (_) =>
            {
                received_method = true;
                throw new ExampleRpcApi.ExpectedException();
            },
            ExpectedServerExceptionType = typeof(ExampleRpcApi.ExpectedException),
        });

        Assert.IsTrue(received_method, "OnMethod did not fire");
        Assert.IsTrue(received_exception, "Exception has not been caught");
    }

    [TestMethod]
    public async Task Test_MethodNested1()
    {
        var received_method = false;
        var received_nested_get = false;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                var received_client = false;
                await api.MethodNested1(async client =>
                {
                    received_client = true;
                    await client.RpcInstance.Set(123, client_cancel_token: default);
                    var result = await client.RpcInstance.Get(client_cancel_token: default);
                    Assert.AreEqual(123, result);
                }, cancel_token);
                Assert.IsTrue(received_client);
            },
            OnMethodNested1 = async _ =>
            {
                received_method = true;
                var current_value = default(Int32?);
                return new()
                {
                    NestedConfig = new()
                    {
                        OnSet = async (x, _) => current_value = x,
                        OnGet = async _ =>
                        {
                            received_nested_get = true;
                            return current_value ?? throw new InvalidOperationException("Value not set yet");
                        },
                    },
                };
            },
        });
        Assert.IsTrue(received_method, "Outer OnMethod did not fire");
        Assert.IsTrue(received_nested_get, "Nested OnMethod did not fire");
    }

    [TestMethod]
    public async Task Test_MethodNested2()
    {
        var received_lvl0_method = false;
        var received_lvl1_methods = 0;
        var received_lvl2_gets = 0;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                await api.MethodNested2(async client =>
                {

                    await CallLvl2Once(123);
                    await CallLvl2Once(456);

                    async Task CallLvl2Once(Int32 v)
                    {
                        var received_client = false;
                        await client.RpcInstance.Nest(async client =>
                        {
                            received_client = true;
                            await client.RpcInstance.Set(v, client_cancel_token: default);
                            var result = await client.RpcInstance.Get(client_cancel_token: default);
                            Assert.AreEqual(v, result);
                        }, client_cancel_token: default);
                        Assert.IsTrue(received_client);
                    }

                }, cancel_token);
            },
            OnMethodNested2 = async _ =>
            {
                received_lvl0_method = true;
                return new()
                {
                    NestedConfig = new()
                    {
                        OnNest = async _ =>
                        {
                            var lvl1_i = received_lvl1_methods += 1;
                            var current_value = default(Int32?);
                            return new()
                            {
                                NestedConfig = new()
                                {
                                    OnSet = async (x, _) => current_value = x,
                                    OnGet = async _ =>
                                    {
                                        Assert.AreEqual(received_lvl2_gets+1, lvl1_i, "Lvl2 OnGet called out of order");
                                        received_lvl2_gets += 1;
                                        return current_value ?? throw new InvalidOperationException("Value not set yet");
                                    },
                                },
                            };
                        },
                    },
                };
            },
        });
        Assert.IsTrue(received_lvl0_method, "Lvl0 OnMethod did not fire");
        Assert.AreEqual(2, received_lvl1_methods, "Unexpected number of Lvl1 OnNest received");
        Assert.AreEqual(2, received_lvl2_gets, "Unexpected number of Lvl2 OnGet received");
    }

    [TestMethod]
    public async Task Test_MethodStreamed1Deferred()
    {
        var received_method = false;
        var len_existing = 10;
        var len = len_existing + 124;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                var received_items = new List<Int32>();
                var tcs = new TaskCompletionSource();
                api.MethodStreamed1Deferred(len, async read_channel =>
                {
                    try
                    {
                        await foreach (var item in read_channel.ReadItemsAsync())
                            received_items.Add(item);
                        tcs.SetResult();
                    }
                    catch (Exception ex)
                    {
                        tcs.SetException(ex);
                        throw;
                    }
                }, cancel_token);
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel_token);
                Assert.IsTrue(received_items.SequenceEqual(Enumerable.Range(0, len)), "Received sequence does not match expected");
            },
            OnMethodStreamed1Deferred = async (input, connection_info) =>
            {
                Assert.AreEqual(len, input);
                var source = new RpcStreamedBinding.SplitChannels.PersistentSource<Int32>(f => f.CreatePermaHolder(), ping_stop_token: default);
                var i = 0;
                for (; i < len_existing; i++)
                    await source.Push(i);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    for (; i < len; i++)
                        await source.Push(i);
                    await source.Close(ex: null, cancel_token: default);
                });
                received_method = true;
                return new()
                {
                    PersistentSource = source,
                };
            },
        });
        Assert.IsTrue(received_method, "OnMethod did not fire");
    }

    [TestMethod]
    public async Task Test_MethodStreamed2Deferred()
    {
        var received_method = false;
        var len_existing = 10;
        var len = len_existing + 124;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                var received_x = -1;
                var received_items = new List<Int32>();
                var tcs = new TaskCompletionSource();
                api.MethodStreamed2Deferred(async (x, read_channel) =>
                {
                    try
                    {
                        received_x = x;
                        await foreach (var item in read_channel.ReadItemsAsync())
                            received_items.Add(item);
                        tcs.SetResult();
                    }
                    catch (Exception ex)
                    {
                        tcs.SetException(ex);
                        throw;
                    }
                }, cancel_token);
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel_token);
                Assert.AreEqual(len, received_x);
                Assert.IsTrue(received_items.SequenceEqual(Enumerable.Range(0, len)), "Received sequence does not match expected");
            },
            OnMethodStreamed2Deferred = async (connection_info) =>
            {
                var source = new RpcStreamedBinding.SplitChannels.PersistentSource<Int32>(f => f.CreatePermaHolder(), ping_stop_token: default);
                var i = 0;
                for (; i < len_existing; i++)
                    await source.Push(i);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    for (; i < len; i++)
                        await source.Push(i);
                    await source.Close(ex: null, cancel_token: default);
                });
                received_method = true;
                return new()
                {
                    InitialAnswer = len,
                    PersistentSource = source,
                };
            },
        });
        Assert.IsTrue(received_method, "OnMethod did not fire");
    }

    [TestMethod]
    public async Task Test_MethodStreamed3Blocking()
    {
        var received_method = false;
        var len_existing = 10;
        var len = len_existing + 124;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                var received = new List<Int32>();
                var result = await api.MethodStreamed3Blocking(len, async read_channel =>
                {
                    await foreach (var item in read_channel.ReadItemsAsync())
                        received.Add(item);
                    return 789;
                }, cancel_token);
                Assert.AreEqual(789, result);
                Assert.IsTrue(received.SequenceEqual(Enumerable.Range(0, len)), "Received sequence does not match expected");
            },
            OnMethodStreamed3Blocking = async (input, connection_info) =>
            {
                Assert.AreEqual(len, input);
                var source = new RpcStreamedBinding.SplitChannels.PersistentSource<Int32>(f => f.CreatePermaHolder(), ping_stop_token: default);
                var i = 0;
                for (; i < len_existing; i++)
                    await source.Push(i);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    for (; i < len; i++)
                        await source.Push(i);
                    await source.Close(ex: null, cancel_token: default);
                });
                received_method = true;
                return new()
                {
                    PersistentSource = source,
                };
            },
        });
        Assert.IsTrue(received_method, "OnMethod did not fire");
    }

    [TestMethod]
    public async Task Test_MethodStreamed4Reverse()
    {
        var received_method = false;
        var received_client_item = false;
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                await api.MethodStreamed4Reverse(123, async (input, write_channel) =>
                {
                    await write_channel.SendPing();
                    Assert.AreEqual(123, input);
                    await write_channel.Send(456);
                }, cancel_token);
            },
            OnMethodStreamed4Reverse = async (x, _) =>
            {
                received_method = true;
                return new()
                {
                    InitialAnswer = x,
                    ChannelsHandler = async channels =>
                    {
                        await foreach (var item in channels.Read.ReadItemsAsync())
                        {
                            Assert.IsFalse(received_client_item);
                            received_client_item = true;
                            Assert.AreEqual(456, item);
                        }
                    },
                };
            },
        });
        Assert.IsTrue(received_method, "OnMethod did not fire");
        Assert.IsTrue(received_client_item, "Client item did not arrive server-side");
    }

    [TestMethod]
    public async Task Test_MethodStreamed5BiDir()
    {
        var received_method = false;
        var len_existing = 10;
        var len = len_existing + 124;
        var server_received_items = new List<Int32>();
        await RunOneTest(new()
        {
            Send = async (api, cancel_token) =>
            {
                var client_received_items = new List<Int32>();
                var result = await api.MethodStreamed5BiDir(len, async (input, read_channel, write_channel) =>
                {
                    await write_channel.SendPing();
                    Assert.AreEqual(123, input);
                    await foreach (var item in read_channel.ReadItemsAsync())
                    {
                        client_received_items.Add(item);
                        await write_channel.Send(item);
                    }
                    return 789;
                }, cancel_token);
                Assert.AreEqual(789, result);
                Assert.IsTrue(client_received_items.SequenceEqual(Enumerable.Range(0, len)), "Client received sequence does not match expected");
            },
            OnMethodStreamed5BiDir = async (input, connection_info) =>
            {
                received_method = true;
                Assert.AreEqual(len, input);
                var source = new RpcStreamedBinding.SplitChannels.PersistentSource<Int32>(f => f.CreatePermaHolder(), ping_stop_token: default);
                var i = 0;
                for (; i < len_existing; i++)
                    await source.Push(i);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    for (; i < len; i++)
                        await source.Push(i);
                    await source.Close(ex: null, cancel_token: default);
                });
                received_method = true;
                return new()
                {
                    InitialAnswer = 123,
                    PersistentSource = source,
                    ChannelsHandler = async channels =>
                    {
                        await foreach (var item in channels.Read.ReadItemsAsync())
                            server_received_items.Add(item);
                    },
                };
            },
        });
        Assert.IsTrue(received_method, "OnMethod did not fire");
        Assert.IsTrue(server_received_items.SequenceEqual(Enumerable.Range(0, len)), "Server received sequence does not match expected");
    }

    private static Int32 last_tried_port = 60000;
    private static async Task RunOneTest(RunOneTestConfig config)
    {
        var test_run_finished = false;
        using var test_run_finisher = new LambdaDisposable(() => test_run_finished = true);

        var errors = new ConcurrentBag<Exception>();
        var err_handler = new Err.InitedHandler(ex =>
        {
            Console.Error.WriteLine(ex);
            if (!test_run_finished)
                errors.Add(ex);
        });

        var timeout = TimeSpan.FromMinutes(1);
        using var global_cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));

        var port = Interlocked.Decrement(ref last_tried_port);
        using var listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
        while (true)
        {
            if (port < 50000)
                throw new InvalidOperationException($"Could not find a free port to listen on");
            if (Err.TryCatch(() => listener.Bind(new IPEndPoint(IPAddress.Loopback, port)), out _))
                break;
            port = Interlocked.Decrement(ref last_tried_port);
        }

        var api = new ExampleRpcApi();
        api.ClientConnector.InitUsingSockets(new()
        {
            Host = "localhost",
            Port = port,

            SendTimeout = timeout,
            ReceiveTimeout = timeout,
            CanRetry = false,
            DefaultIgnoreErrorsWhenServerNotPingable = false,
            ErrHandler = err_handler,
        }, global_cts.Token);

        listener.Listen(backlog: 1);
        var send_task = Task.Run(async () =>
        {
            await config.Send.Invoke(api, global_cts.Token);
        });

        var client_processor = ExampleRpcApi.CreateClientProcessor(new()
        {
            OnMethod1 = config.OnMethod1,
            OnMethod2 = config.OnMethod2,
            OnMethod3ExpectedException = config.OnMethod3ExpectedException,
            OnMethodNested1 = config.OnMethodNested1,
            OnMethodNested2 = config.OnMethodNested2,
            OnMethodStreamed1Deferred = config.OnMethodStreamed1Deferred,
            OnMethodStreamed2Deferred = config.OnMethodStreamed2Deferred,
            OnMethodStreamed3Blocking = config.OnMethodStreamed3Blocking,
            OnMethodStreamed4Reverse = config.OnMethodStreamed4Reverse,
            OnMethodStreamed5BiDir = config.OnMethodStreamed5BiDir,
        });

        using var client_socket = listener.Accept();
        listener.Dispose();
        client_socket.ReceiveTimeout = (Int32)timeout.TotalMilliseconds;
        client_socket.SendTimeout = (Int32)timeout.TotalMilliseconds;

        var receive_task = Task.Run(async () => await AssertThrowsExceptionAsync(async () =>
        {
            await client_processor.ProcessSocketClient(client_socket, global_cts.Token, err_handler);
        }, config.ExpectedServerExceptionType));

        await Task.WhenAll(send_task, receive_task);
        if (!errors.IsEmpty)
            throw new AggregateException($"Found {errors.Count} errors during testing", errors);
    }

    private readonly struct RunOneTestConfig()
    {
        public required Func<ExampleRpcApi, CancellationToken, Task> Send { get; init; }
        public Type? ExpectedServerExceptionType { get; init; }

        public ExampleRpcApi.ProcessClientConfig.Method1Handler OnMethod1 { get; init; } = (_, _) =>
            throw new InvalidOperationException("Method1 should not be called here");
        public ExampleRpcApi.ProcessClientConfig.Method2Handler OnMethod2 { get; init; } = (_) =>
            throw new InvalidOperationException("Method2 should not be called here");
        public ExampleRpcApi.ProcessClientConfig.Method3ExpectedExceptionHandler OnMethod3ExpectedException { get; init; } = (_) =>
            throw new InvalidOperationException("Method3ExpectedException should not be called here");
        public ExampleRpcApi.ProcessClientConfig.MethodNested1Handler OnMethodNested1 { get; init; } = (_) =>
            throw new InvalidOperationException("MethodNested1 should not be called here");
        public ExampleRpcApi.ProcessClientConfig.MethodNested2Handler OnMethodNested2 { get; init; } = (_) =>
            throw new InvalidOperationException("MethodNested2 should not be called here");
        public ExampleRpcApi.ProcessClientConfig.MethodStreamed1DeferredHandler OnMethodStreamed1Deferred { get; init; } = (_, _) =>
            throw new InvalidOperationException("MethodStreamed1Deferred should not be called here");
        public ExampleRpcApi.ProcessClientConfig.MethodStreamed2DeferredHandler OnMethodStreamed2Deferred { get; init; } = (_) =>
            throw new InvalidOperationException("MethodStreamed2Deferred should not be called here");
        public ExampleRpcApi.ProcessClientConfig.MethodStreamed3BlockingHandler OnMethodStreamed3Blocking { get; init; } = (_, _) =>
            throw new InvalidOperationException("MethodStreamed3Blocking should not be called here");
        public ExampleRpcApi.ProcessClientConfig.MethodStreamed4ReverseHandler OnMethodStreamed4Reverse { get; init; } = (_, _) =>
            throw new InvalidOperationException("MethodStreamed4Reverse should not be called here");
        public ExampleRpcApi.ProcessClientConfig.MethodStreamed5BiDirHandler OnMethodStreamed5BiDir { get; init; } = (_, _) =>
            throw new InvalidOperationException("MethodStreamed5BiDir should not be called here");
    }

    private static async Task<T> AssertThrowsExceptionAsync<T>(Func<Task> act) where T : Exception =>
        (T?)await AssertThrowsExceptionAsync(act, typeof(T)) ?? throw null!;
    private static async Task<Exception?> AssertThrowsExceptionAsync(Func<Task> act, Type? expected_ex_type)
    {
        try
        {
            await act();
        }
        catch (Exception ex) when (ex.GetType() == expected_ex_type)
        {
            return ex;
        }
        if (expected_ex_type is null)
            return null;
        throw new InvalidOperationException($"Was expecting to throw {expected_ex_type}");
    }

}

internal sealed partial class ExampleRpcApi
{

    [RpcApi]
    private interface I
    {

        [RpcMethodBlocking(TriesLimit = 3)]
        public void Method1(Int32 x);

        [RpcMethodBlocking(TriesLimit = 5)]
        public Int32 Method2();

        public Int32 Method3ExpectedException();

        [RpcMethodBlocking(TriesLimit = 1)]
        [RpcMethodNested(Container = typeof(NestedCont1))]
        public void MethodNested1();

        [RpcMethodBlocking(TriesLimit = 1)]
        [RpcMethodNested(Container = typeof(NestedCont2))]
        public void MethodNested2();

        [RpcMethodDeferred(MinInitialConnectErrorCountBeforeReport = 3)]
        [RpcMethodSplitChannels(TypeStC = typeof(Int32), UsePersistentSourceStC = true)]
        public void MethodStreamed1Deferred(Int32 input);

        [RpcMethodDeferred(MinInitialConnectErrorCountBeforeReport = 5)]
        [RpcMethodSplitChannels(TypeStC = typeof(Int32), UsePersistentSourceStC = true)]
        public Int32 MethodStreamed2Deferred();

        [RpcMethodBlocking(TriesLimit = 1, StreamingReturnType = typeof(Int32))]
        [RpcMethodSplitChannels(TypeStC = typeof(Int32), UsePersistentSourceStC = true)]
        public void MethodStreamed3Blocking(Int32 input);

        [RpcMethodBlocking(TriesLimit = 1)]
        [RpcMethodSplitChannels(TypeCtS = typeof(Int32))]
        public Int32 MethodStreamed4Reverse(Int32 input);

        [RpcMethodBlocking(TriesLimit = 1, StreamingReturnType = typeof(Int32))]
        [RpcMethodSplitChannels(TypeStC = typeof(Int32), UsePersistentSourceStC = true, TypeCtS = typeof(Int32))]
        public Int32 MethodStreamed5BiDir(Int32 input);

    }

    public sealed class ExpectedException : Exception;

    public sealed partial class NestedCont1
    {

        [RpcApi]
        private interface I
        {
            public void Set(Int32 x);
            public Int32 Get();
        }

    }

    public sealed partial class NestedCont2
    {

        [RpcApi]
        private interface I
        {
            [RpcMethodBlocking(TriesLimit = 1)]
            [RpcMethodNested(Container = typeof(NestedCont1))]
            public void Nest();
        }

    }

}
