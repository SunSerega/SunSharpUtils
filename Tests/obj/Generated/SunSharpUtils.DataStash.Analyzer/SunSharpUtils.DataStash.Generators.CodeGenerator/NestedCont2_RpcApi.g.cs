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
	Nest,
}

partial class ExampleRpcApi // For nested NestedCont2
{

	partial class NestedCont2 : IRpcInstantiableContainer // For RPC
	{
		public RpcClientConnector ClientConnector { get; } = new("NestedCont2");

		public readonly struct ProcessClientConfig
		{

			public readonly struct Nest_ServerResponse
			{
				public required Tests.ExampleRpcApi.NestedCont1.ProcessClientConfig NestedConfig { get; init; }
			}
			public delegate Task<Nest_ServerResponse> NestHandler(IRpcConnectionInfo connection_info);
			public required NestHandler OnNest { get; init; }

		}
		public static RpcClientConnector.IClientProcessor CreateClientProcessor(ProcessClientConfig config) => new RpcClientConnector.ClientProcessor<EClientCommand>("NestedCont2", [
			new(EClientCommand.Nest, async connection =>
			{
				await using var nested_connection = connection.BeingNested($"Nest=>Tests.ExampleRpcApi.NestedCont1", can_read: true, can_write: true, connection.OuterCancelToken);
				var server_response = await config.OnNest.Invoke(nested_connection);
				var nested_client_processor = Tests.ExampleRpcApi.NestedCont1.CreateClientProcessor(server_response.NestedConfig);
				var server = new RpcStreamedBinding.Nested.Server(nested_connection, nested_client_processor);
				await server.RunClientProcessingLoop();
			}),
		]);

		public async Task Nest(Func<RpcStreamedBinding.Nested.Client<Tests.ExampleRpcApi.NestedCont1>, Task> on_connected, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.Nest, async (connection) =>
		{
			await using var nested_connection = connection.BeingNested($"Nest=>Tests.ExampleRpcApi.NestedCont1", can_read: true, can_write: true, connection.OuterCancelToken);
			var client = new RpcStreamedBinding.Nested.Client<Tests.ExampleRpcApi.NestedCont1>(nested_connection);
			await on_connected.Invoke(client);
			await client.WriteStop();
		}, new() { ActDescription = $"NestedCont2.Nest()", StartPingLoop = true, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.Limited, TriesLimit = 1 });
	}

}
