using System;
using System.IO;
using System.Threading;
using System.Collections.Frozen;
using System.Net.Sockets;

using SunSharpUtils;
using SunSharpUtils.DataStash;
using SunSharpUtils.Ext.Bin;
using SunSharpUtils.UniversalBin;

namespace Tests;

#nullable enable

file enum EClientCommand
{
	Invalid = 0,
	Method1,
	Method2,
	MethodStreamed1Deferred,
	MethodStreamed2Deferred,
	MethodStreamed3Blocking,
	Method3ExpectedException,
}

internal static partial class ExampleRpcApi
{
	public static readonly RpcClientConnector ClientConnector = new("ExampleRpcApi");

	public readonly struct ProcessClientConfig
	{

		public delegate void Method1Handler(int x, CancellationToken cancel_token);
		public required Method1Handler OnMethod1 { get; init; }

		public delegate int Method2Handler(CancellationToken cancel_token);
		public required Method2Handler OnMethod2 { get; init; }

		public delegate RpcEnumerableSource<int> MethodStreamed1DeferredHandler(int input, CancellationToken cancel_token);
		public required MethodStreamed1DeferredHandler OnMethodStreamed1Deferred { get; init; }

		public delegate (int, RpcEnumerableSource<int>) MethodStreamed2DeferredHandler(CancellationToken cancel_token);
		public required MethodStreamed2DeferredHandler OnMethodStreamed2Deferred { get; init; }

		public delegate RpcEnumerableSource<int> MethodStreamed3BlockingHandler(int input, CancellationToken cancel_token);
		public required MethodStreamed3BlockingHandler OnMethodStreamed3Blocking { get; init; }

		public delegate void Method3ExpectedExceptionHandler(CancellationToken cancel_token);
		public required Method3ExpectedExceptionHandler OnMethod3ExpectedException { get; init; }

	}
	public static RpcClientConnector.IClientProcessor CreateClientProcessor(ProcessClientConfig config) => new RpcClientConnector.ClientProcessor<EClientCommand>("ExampleRpcApi", [
		new(EClientCommand.Method1, (connection, cancel_token) =>
		{
			var _x = connection.ReadMessage((br, _) =>
			{
				var _x = br.ReadData<int>();
				return _x;
			});
			connection.ReportErrorsWhile(() =>
			{
				config.OnMethod1.Invoke(_x, cancel_token);
			});
			return false;
		}),
		new(EClientCommand.Method2, (connection, cancel_token) =>
		{
			connection.ReportErrorsWhile(() =>
			{
				var result = config.OnMethod2.Invoke(cancel_token);
				connection.WriteMessage((bw, _) => bw.WriteData(result));
			});
			return false;
		}),
		new(EClientCommand.MethodStreamed1Deferred, (connection, cancel_token) =>
		{
			var _input = connection.ReadMessage((br, _) =>
			{
				var _input = br.ReadData<int>();
				return _input;
			});
			connection.ReportErrorsWhile(() =>
			{
				var enumerable_source = config.OnMethodStreamed1Deferred.Invoke(_input, cancel_token);
				enumerable_source.Subscribe(connection);
				enumerable_source.RunOnClosed(connection.Dispose);
			});
			return true;
		}),
		new(EClientCommand.MethodStreamed2Deferred, (connection, cancel_token) =>
		{
			connection.ReportErrorsWhile(() =>
			{
				var (arg1, enumerable_source) = config.OnMethodStreamed2Deferred.Invoke(cancel_token);
				connection.WriteMessage((bw, _) =>
				{
					bw.WriteData(arg1);
				});
				enumerable_source.Subscribe(connection);
				enumerable_source.RunOnClosed(connection.Dispose);
			});
			return true;
		}),
		new(EClientCommand.MethodStreamed3Blocking, (connection, cancel_token) =>
		{
			var _input = connection.ReadMessage((br, _) =>
			{
				var _input = br.ReadData<int>();
				return _input;
			});
			connection.ReportErrorsWhile(() =>
			{
				var enumerable_source = config.OnMethodStreamed3Blocking.Invoke(_input, cancel_token);
				enumerable_source.Subscribe(connection);
				enumerable_source.RunOnClosed(connection.Dispose);
			});
			return true;
		}),
		new(EClientCommand.Method3ExpectedException, (connection, cancel_token) =>
		{
			connection.ReportErrorsWhile(() =>
			{
				config.OnMethod3ExpectedException.Invoke(cancel_token);
			});
			return false;
		}),
	]);

	public static partial void Method1(int x) => ClientConnector.ConnectBlocking(EClientCommand.Method1, (conn, _) =>
	{
		conn.WriteMessage((bw, _) =>
		{
			bw.WriteData(x);
		});
	}, new() { ActDescription = $"ExampleRpcApi.Method1({x})", IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = default }, new() { TriesLimitKind = ETriesLimitKind.Limited, TriesLimit = 3 });

	public static partial int Method2() => ClientConnector.ConnectBlocking(EClientCommand.Method2, (conn, _) =>
	{
		return conn.ReadMessage((br, _) => br.ReadData<int>());
	}, new() { ActDescription = $"ExampleRpcApi.Method2()", IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = default }, new() { TriesLimitKind = ETriesLimitKind.Limited, TriesLimit = 5 });

	public static partial void MethodStreamed1Deferred(int input, System.Func<SunSharpUtils.DataStash.RpcEnumerable<int>, System.Threading.Tasks.Task> on_connected, System.Threading.CancellationToken read_cancel_token)
	{
		ClientConnector.ConnectDeferred(EClientCommand.MethodStreamed1Deferred, (conn, _) =>
		{
			conn.WriteMessage((bw, _) =>
			{
				bw.WriteData(input);
			});
			var enumerable = new RpcEnumerable<int>(conn, read_cancel_token);
			return () => on_connected.Invoke(enumerable).GetAwaiter().GetResult();
		}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed1Deferred({input})", IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = read_cancel_token }, new() { MinInitialConnectErrorCountBeforeReport = 1 });
	}

	public static partial void MethodStreamed2Deferred(System.Func<int, SunSharpUtils.DataStash.RpcEnumerable<int>, System.Threading.Tasks.Task> on_connected, System.Threading.CancellationToken read_cancel_token)
	{
		ClientConnector.ConnectDeferred(EClientCommand.MethodStreamed2Deferred, (conn, _) =>
		{
			var _arg1 = conn.ReadMessage((br, _) =>
			{
				var _arg1 = br.ReadData<int>();
				return _arg1;
			});
			var enumerable = new RpcEnumerable<int>(conn, read_cancel_token);
			return () => on_connected.Invoke(_arg1, enumerable).GetAwaiter().GetResult();
		}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed2Deferred()", IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = read_cancel_token }, new() { MinInitialConnectErrorCountBeforeReport = 1 });
	}

	public static partial int MethodStreamed3Blocking(int input, System.Func<SunSharpUtils.DataStash.RpcEnumerable<int>, System.Threading.Tasks.Task<int>> on_connected, System.Threading.CancellationToken read_cancel_token)
	{
		return ClientConnector.ConnectBlocking(EClientCommand.MethodStreamed3Blocking, (conn, _) =>
		{
			conn.WriteMessage((bw, _) =>
			{
				bw.WriteData(input);
			});
			var enumerable = new RpcEnumerable<int>(conn, read_cancel_token);
			return on_connected.Invoke(enumerable).GetAwaiter().GetResult();
		}, new() { ActDescription = $"ExampleRpcApi.MethodStreamed3Blocking({input})", IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = read_cancel_token }, new() { TriesLimitKind = ETriesLimitKind.Limited, TriesLimit = 1 });
	}

	public static partial void Method3ExpectedException() => ClientConnector.ConnectBlocking(EClientCommand.Method3ExpectedException, (conn, _) =>
	{
	}, new() { ActDescription = $"ExampleRpcApi.Method3ExpectedException()", IgnoreErrorsWhenServerNotPingable = null, ExtraCancelToken = default }, new() { TriesLimitKind = ETriesLimitKind.BasedOnConnectorInit, TriesLimit = -1 });

}
