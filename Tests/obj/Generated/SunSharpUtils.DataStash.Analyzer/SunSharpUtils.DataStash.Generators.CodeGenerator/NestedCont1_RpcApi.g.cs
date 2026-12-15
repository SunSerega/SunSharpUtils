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
	Set,
	Get,
}

partial class ExampleRpcApi // For nested NestedCont1
{

	partial class NestedCont1 : IRpcInstantiableContainer // For RPC
	{
		public RpcClientConnector ClientConnector { get; } = new("NestedCont1");

		public readonly struct ProcessClientConfig
		{

			public delegate Task SetHandler(int x, IRpcConnectionInfo connection_info);
			public required SetHandler OnSet { get; init; }

			public delegate Task<int> GetHandler(IRpcConnectionInfo connection_info);
			public required GetHandler OnGet { get; init; }

		}
		public static RpcClientConnector.IClientProcessor CreateClientProcessor(ProcessClientConfig config) => new RpcClientConnector.ClientProcessor<EClientCommand>("NestedCont1", [
			new(EClientCommand.Set, async connection =>
			{
				var _x = await connection.ReadMessage((br, _) =>
				{
					var _x = br.ReadData<int>();
					return _x;
				});
				await config.OnSet.Invoke(_x, connection);
			}),
			new(EClientCommand.Get, async connection =>
			{
				var result = await config.OnGet.Invoke(connection);
				await connection.WriteMessage((bw, _) => bw.WriteData(result));
			}),
		]);

		public async Task Set(int x, CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.Set, async (connection) =>
		{
			await connection.WriteMessage((bw, _) =>
			{
				bw.WriteData(x);
			});
		}, new() { ActDescription = $"NestedCont1.Set({x})", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.BasedOnConnectorInit, TriesLimit = -1 });
		public async Task<int> Get(CancellationToken client_cancel_token) => await this.ClientConnector.ConnectBlocking(EClientCommand.Get, async (connection) =>
		{
			var server_result = await connection.ReadMessage((br, _) => br.ReadData<int>());
			return server_result;
		}, new() { ActDescription = $"NestedCont1.Get()", StartPingLoop = false, IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = client_cancel_token }, new() { TriesLimitKind = ERpcTriesLimitKind.BasedOnConnectorInit, TriesLimit = -1 });
	}

}
