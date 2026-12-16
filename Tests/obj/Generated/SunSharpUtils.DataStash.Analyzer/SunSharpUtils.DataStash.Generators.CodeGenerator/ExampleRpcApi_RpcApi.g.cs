using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

using SunSharpUtils;
using SunSharpUtils.UniversalBin;
using SunSharpUtils.DataStash;

#nullable enable

namespace Tests;

file enum EClientCommand
{
	Invalid = 0,
	Method1,
	Method2,
	Method3ExpectedException,
	MethodNested1,
	MethodNested2,
	MethodStreamed1Deferred,
	MethodStreamed2Deferred,
	MethodStreamed3Blocking,
	MethodStreamed4Reverse,
	MethodStreamed5BiDir,
}

partial class ExampleRpcApi : IRpcInstantiableContainer // For RPC
{
	public RpcClientConnector ClientConnector { get; } = new("ExampleRpcApi");

	public readonly struct ProcessClientConfig
	{

		public delegate Task Method1Handler(int x, IRpcConnectionInfo connection_info);
		public required Method1Handler OnMethod1 { get; init; }

		public delegate Task<int> Method2Handler(IRpcConnectionInfo connection_info);
		public required Method2Handler OnMethod2 { get; init; }

		public delegate Task<int> Method3ExpectedExceptionHandler(IRpcConnectionInfo connection_info);
		public required Method3ExpectedExceptionHandler OnMethod3ExpectedException { get; init; }

		public readonly struct MethodNested1_ServerResponse
		{
			public required Tests.ExampleRpcApi.NestedCont1.ProcessClientConfig NestedConfig { get; init; }
		}
		public delegate Task<MethodNested1_ServerResponse> MethodNested1Handler(IRpcConnectionInfo connection_info);
		public required MethodNested1Handler OnMethodNested1 { get; init; }

		public readonly struct MethodNested2_ServerResponse
		{
			public required Tests.ExampleRpcApi.NestedCont2.ProcessClientConfig NestedConfig { get; init; }
		}
		public delegate Task<MethodNested2_ServerResponse> MethodNested2Handler(IRpcConnectionInfo connection_info);
		public required MethodNested2Handler OnMethodNested2 { get; init; }

		public readonly struct MethodStreamed1Deferred_ServerResponse
		{
			public required RpcStreamedBinding.SplitChannels.PersistentSource<int> PersistentSource { get; init; }
		}
		public delegate Task<MethodStreamed1Deferred_ServerResponse> MethodStreamed1DeferredHandler(int input, IRpcConnectionInfo connection_info);
		public required MethodStreamed1DeferredHandler OnMethodStreamed1Deferred { get; init; }

		public readonly struct MethodStreamed2Deferred_ServerResponse
		{
			public required int InitialAnswer { get; init; }
			public required RpcStreamedBinding.SplitChannels.PersistentSource<int> PersistentSource { get; init; }
		}
		public delegate Task<MethodStreamed2Deferred_ServerResponse> MethodStreamed2DeferredHandler(IRpcConnectionInfo connection_info);
		public required MethodStreamed2DeferredHandler OnMethodStreamed2Deferred { get; init; }

		public readonly struct MethodStreamed3Blocking_ServerResponse
		{
			public required RpcStreamedBinding.SplitChannels.PersistentSource<int> PersistentSource { get; init; }
		}
		public delegate Task<MethodStreamed3Blocking_ServerResponse> MethodStreamed3BlockingHandler(int input, IRpcConnectionInfo connection_info);
		public required MethodStreamed3BlockingHandler OnMethodStreamed3Blocking { get; init; }

		public readonly struct MethodStreamed4Reverse_ServerResponse
		{
			public required int InitialAnswer { get; init; }
			public readonly struct ChannelsWrapper
			{
				public required RpcStreamedBinding.SplitChannels.ChannelRead<int> Read { get; init; }
			}
			public required Func<ChannelsWrapper, Task> ChannelsHandler { get; init; }
		}
		public delegate Task<MethodStreamed4Reverse_ServerResponse> MethodStreamed4ReverseHandler(int input, IRpcConnectionInfo connection_info);
		public required MethodStreamed4ReverseHandler OnMethodStreamed4Reverse { get; init; }

		public readonly struct MethodStreamed5BiDir_ServerResponse
		{
			public required int InitialAnswer { get; init; }
			public required RpcStreamedBinding.SplitChannels.PersistentSource<int> PersistentSource { get; init; }
			public readonly struct ChannelsWrapper
			{
				public required RpcStreamedBinding.SplitChannels.ChannelRead<int> Read { get; init; }
			}
			public required Func<ChannelsWrapper, Task> ChannelsHandler { get; init; }
		}
		public delegate Task<MethodStreamed5BiDir_ServerResponse> MethodStreamed5BiDirHandler(int input, IRpcConnectionInfo connection_info);
		public required MethodStreamed5BiDirHandler OnMethodStreamed5BiDir { get; init; }

	}
	public static RpcClientConnector.IClientProcessor CreateClientProcessor(ProcessClientConfig config) => new RpcClientConnector.ClientProcessor<EClientCommand>("ExampleRpcApi", [
		new(EClientCommand.Method1, async connection =>
		{
			var _x = await connection.ReadMessage((br, _) =>
			{
				var _x = br.ReadData<int>();
				return _x;
			});
			await config.OnMethod1.Invoke(_x, connection);
		}),
		new(EClientCommand.Method2, async connection =>
		{
			var result = await config.OnMethod2.Invoke(connection);
			await connection.WriteMessage((bw, _) => bw.WriteData(result));
		}),
		new(EClientCommand.Method3ExpectedException, async connection =>
		{
			var result = await config.OnMethod3ExpectedException.Invoke(connection);
			await connection.WriteMessage((bw, _) => bw.WriteData(result));
		}),
		new(EClientCommand.MethodNested1, async connection =>
		{
			await using var nested_connection = connection.BeingNested($"MethodNested1=>Tests.ExampleRpcApi.NestedCont1", can_read: true, can_write: true, connection.OuterCancelToken);
			var server_response = await config.OnMethodNested1.Invoke(nested_connection);
			var nested_client_processor = Tests.ExampleRpcApi.NestedCont1.CreateClientProcessor(server_response.NestedConfig);
			var server = new RpcStreamedBinding.Nested.Server(nested_connection, nested_client_processor);
			await server.RunClientProcessingLoop();
		}),
		new(EClientCommand.MethodNested2, async connection =>
		{
			await using var nested_connection = connection.BeingNested($"MethodNested2=>Tests.ExampleRpcApi.NestedCont2", can_read: true, can_write: true, connection.OuterCancelToken);
			var server_response = await config.OnMethodNested2.Invoke(nested_connection);
			var nested_client_processor = Tests.ExampleRpcApi.NestedCont2.CreateClientProcessor(server_response.NestedConfig);
			var server = new RpcStreamedBinding.Nested.Server(nested_connection, nested_client_processor);
			await server.RunClientProcessingLoop();
		}),
		new(EClientCommand.MethodStreamed1Deferred, async connection =>
		{
			var _input = await connection.ReadMessage((br, _) =>
			{
				var _input = br.ReadData<int>();
				return _input;
			});
			var server_response = await config.OnMethodStreamed1Deferred.Invoke(_input, connection);
			await using var connection_write = connection.BeingNested($"write channel", can_read: false, can_write: true, connection.OuterCancelToken);
			var subscriber = await server_response.PersistentSource.Subscribe(connection_write);
			await subscriber.PromiseToClose.WaitAsync(connection.FinishToken);
		}),
		new(EClientCommand.MethodStreamed2Deferred, async connection =>
		{
			var server_response = await config.OnMethodStreamed2Deferred.Invoke(connection);
			await connection.WriteMessage((bw, _) => bw.WriteData(server_response.InitialAnswer));
			await using var connection_write = connection.BeingNested($"write channel", can_read: false, can_write: true, connection.OuterCancelToken);
			var subscriber = await server_response.PersistentSource.Subscribe(connection_write);
			await subscriber.PromiseToClose.WaitAsync(connection.FinishToken);
		}),
		new(EClientCommand.MethodStreamed3Blocking, async connection =>
		{
			var _input = await connection.ReadMessage((br, _) =>
			{
				var _input = br.ReadData<int>();
				return _input;
			});
			var server_response = await config.OnMethodStreamed3Blocking.Invoke(_input, connection);
			await using var connection_write = connection.BeingNested($"write channel", can_read: false, can_write: true, connection.OuterCancelToken);
			var subscriber = await server_response.PersistentSource.Subscribe(connection_write);
			await subscriber.PromiseToClose.WaitAsync(connection.FinishToken);
		}),
		new(EClientCommand.MethodStreamed4Reverse, async connection =>
		{
			var _input = await connection.ReadMessage((br, _) =>
			{
				var _input = br.ReadData<int>();
				return _input;
			});
			var server_response = await config.OnMethodStreamed4Reverse.Invoke(_input, connection);
			await connection.WriteMessage((bw, _) => bw.WriteData(server_response.InitialAnswer));
			await using var connection_read = connection.BeingNested($"read channel", can_read: true, can_write: false, connection.OuterCancelToken);
			var channels_wrapper = new ProcessClientConfig.MethodStreamed4Reverse_ServerResponse.ChannelsWrapper
			{
				Read = new RpcStreamedBinding.SplitChannels.ChannelRead<int>(connection_read, initial_items: []),
			};
			await server_response.ChannelsHandler.Invoke(channels_wrapper);
		}),
		new(EClientCommand.MethodStreamed5BiDir, async connection =>
		{
			var _input = await connection.ReadMessage((br, _) =>
			{
				var _input = br.ReadData<int>();
				return _input;
			});
			var server_response = await config.OnMethodStreamed5BiDir.Invoke(_input, connection);
			await connection.WriteMessage((bw, _) => bw.WriteData(server_response.InitialAnswer));
			await using var connection_write = connection.BeingNested($"write channel", can_read: false, can_write: true, connection.OuterCancelToken);
			await using var connection_read = connection.BeingNested($"read channel", can_read: true, can_write: false, connection.OuterCancelToken);
			var subscriber = await server_response.PersistentSource.Subscribe(connection_write);
			var channels_wrapper = new ProcessClientConfig.MethodStreamed5BiDir_ServerResponse.ChannelsWrapper
			{
				Read = new RpcStreamedBinding.SplitChannels.ChannelRead<int>(connection_read, initial_items: []),
			};
			await server_response.ChannelsHandler.Invoke(channels_wrapper);
			await subscriber.PromiseToClose.WaitAsync(connection.FinishToken);
		}),
	]);

	public async Task Method1(int x, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.Method1, async (connection) =>
	{
		await connection.WriteMessage((bw, _) =>
		{
			bw.WriteData(x);
		});
	}, new() { ActDescription = $"ExampleRpcApi.Method1({x})", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 3 });
	public async Task<int> Method2(CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.Method2, async (connection) =>
	{
		var server_result = await connection.ReadMessage((br, _) => br.ReadData<int>());
		return server_result;
	}, new() { ActDescription = $"ExampleRpcApi.Method2()", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 5 });
	public async Task<int> Method3ExpectedException(CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.Method3ExpectedException, async (connection) =>
	{
		var server_result = await connection.ReadMessage((br, _) => br.ReadData<int>());
		return server_result;
	}, new() { ActDescription = $"ExampleRpcApi.Method3ExpectedException()", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.BasedOnConnectorInit, TriesLimit = -1 });
	public async Task MethodNested1(Func<RpcStreamedBinding.Nested.Client<Tests.ExampleRpcApi.NestedCont1>, Task> on_connected, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.MethodNested1, async (connection) =>
	{
		await using var nested_connection = connection.BeingNested($"MethodNested1=>Tests.ExampleRpcApi.NestedCont1", can_read: true, can_write: true, connection.OuterCancelToken);
		var client = new RpcStreamedBinding.Nested.Client<Tests.ExampleRpcApi.NestedCont1>(nested_connection);
		await on_connected.Invoke(client);
		await client.WriteStop();
	}, new() { ActDescription = $"ExampleRpcApi.MethodNested1()", StartPingLoop = true, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 1 });
	public async Task MethodNested2(Func<RpcStreamedBinding.Nested.Client<Tests.ExampleRpcApi.NestedCont2>, Task> on_connected, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.MethodNested2, async (connection) =>
	{
		await using var nested_connection = connection.BeingNested($"MethodNested2=>Tests.ExampleRpcApi.NestedCont2", can_read: true, can_write: true, connection.OuterCancelToken);
		var client = new RpcStreamedBinding.Nested.Client<Tests.ExampleRpcApi.NestedCont2>(nested_connection);
		await on_connected.Invoke(client);
		await client.WriteStop();
	}, new() { ActDescription = $"ExampleRpcApi.MethodNested2()", StartPingLoop = true, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 1 });
	public void MethodStreamed1Deferred(int input, Func<RpcStreamedBinding.SplitChannels.ChannelRead<int>, Task> on_connected, CancellationToken client_cancel_token) => this.ClientConnector.ConnectDeferred(EClientCommand.MethodStreamed1Deferred, async (connection, mark_init_done) =>
	{
		await connection.WriteMessage((bw, _) =>
		{
			bw.WriteData(input);
		});
		await using var connection_read = connection.BeingNested($"read channel", can_read: true, can_write: false, connection.OuterCancelToken);
		var read_initial_items = await RpcStreamedBinding.SplitChannels.ChannelInitialItems.Receive<int>(connection_read);
		var channel_read = new RpcStreamedBinding.SplitChannels.ChannelRead<int>(connection_read, read_initial_items);
		mark_init_done.Invoke();
		await on_connected.Invoke(channel_read);
	}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed1Deferred({input})", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { MinInitialConnectErrorCountBeforeReport = 3 });
	public void MethodStreamed2Deferred(Func<int, RpcStreamedBinding.SplitChannels.ChannelRead<int>, Task> on_connected, CancellationToken client_cancel_token) => this.ClientConnector.ConnectDeferred(EClientCommand.MethodStreamed2Deferred, async (connection, mark_init_done) =>
	{
		var server_result = await connection.ReadMessage((br, _) => br.ReadData<int>());
		await using var connection_read = connection.BeingNested($"read channel", can_read: true, can_write: false, connection.OuterCancelToken);
		var read_initial_items = await RpcStreamedBinding.SplitChannels.ChannelInitialItems.Receive<int>(connection_read);
		var channel_read = new RpcStreamedBinding.SplitChannels.ChannelRead<int>(connection_read, read_initial_items);
		mark_init_done.Invoke();
		await on_connected.Invoke(server_result, channel_read);
	}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed2Deferred()", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { MinInitialConnectErrorCountBeforeReport = 5 });
	public async Task<int> MethodStreamed3Blocking(int input, Func<RpcStreamedBinding.SplitChannels.ChannelRead<int>, Task<int>> on_connected, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.MethodStreamed3Blocking, async (connection) =>
	{
		await connection.WriteMessage((bw, _) =>
		{
			bw.WriteData(input);
		});
		await using var connection_read = connection.BeingNested($"read channel", can_read: true, can_write: false, connection.OuterCancelToken);
		var read_initial_items = await RpcStreamedBinding.SplitChannels.ChannelInitialItems.Receive<int>(connection_read);
		var channel_read = new RpcStreamedBinding.SplitChannels.ChannelRead<int>(connection_read, read_initial_items);
		var client_result = await on_connected.Invoke(channel_read);
		return client_result;
	}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed3Blocking({input})", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 1 });
	public async Task MethodStreamed4Reverse(int input, Func<int, RpcStreamedBinding.SplitChannels.ChannelWrite<int>, Task> on_connected, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.MethodStreamed4Reverse, async (connection) =>
	{
		await connection.WriteMessage((bw, _) =>
		{
			bw.WriteData(input);
		});
		var server_result = await connection.ReadMessage((br, _) => br.ReadData<int>());
		await using var connection_write = connection.BeingNested($"write channel", can_read: false, can_write: true, connection.OuterCancelToken);
		var channel_write = new RpcStreamedBinding.SplitChannels.ChannelWrite<int>(connection_write);
		await on_connected.Invoke(server_result, channel_write);
		await channel_write.SendStop();
	}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed4Reverse({input})", StartPingLoop = true, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 1 });
	public async Task<int> MethodStreamed5BiDir(int input, Func<int, RpcStreamedBinding.SplitChannels.ChannelRead<int>, RpcStreamedBinding.SplitChannels.ChannelWrite<int>, Task<int>> on_connected, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.MethodStreamed5BiDir, async (connection) =>
	{
		await connection.WriteMessage((bw, _) =>
		{
			bw.WriteData(input);
		});
		var server_result = await connection.ReadMessage((br, _) => br.ReadData<int>());
		await using var connection_write = connection.BeingNested($"write channel", can_read: false, can_write: true, connection.OuterCancelToken);
		await using var connection_read = connection.BeingNested($"read channel", can_read: true, can_write: false, connection.OuterCancelToken);
		var read_initial_items = await RpcStreamedBinding.SplitChannels.ChannelInitialItems.Receive<int>(connection_read);
		var channel_read = new RpcStreamedBinding.SplitChannels.ChannelRead<int>(connection_read, read_initial_items);
		var channel_write = new RpcStreamedBinding.SplitChannels.ChannelWrite<int>(connection_write);
		var client_result = await on_connected.Invoke(server_result, channel_read, channel_write);
		await channel_write.SendStop();
		return client_result;
	}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed5BiDir({input})", StartPingLoop = true, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 1 });
}
