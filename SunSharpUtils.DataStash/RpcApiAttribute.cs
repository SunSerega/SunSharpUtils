using System;
using System.Diagnostics.CodeAnalysis;

namespace SunSharpUtils.DataStash;

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

/// <summary>
/// Marks an interface as a fake template for RPC API
/// <para/>
/// The type containing this interface will become RPC container
/// <para/>
/// This interface must be called "I" and be set to private
/// <para/>
/// RPC container type can be static or non-static, but must always be partial
/// </summary>
[AttributeUsage(AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
public class RpcApiAttribute : Attribute;

/// <summary>
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcMethodAttribute : Attribute
{
    /// <summary>
    /// Ignored errors will not count towards the <see cref="RpcMethodBlockingAttribute.TriesLimit"/> or <see cref="RpcMethodDeferredAttribute.MinInitialConnectErrorCountBeforeReport"/>
    /// <para/>
    /// Default: based on the <see cref="RpcClientConnector"/> init (sockets: true, std-io: false)
    /// </summary>
    public Boolean IgnoreErrorsWhenServerNotPingable { get; init; }
}

/// <summary>
/// Methods with this attribute will block until the server has finished sending all the data
/// <para/>
/// Assumed for methods that do not use <see cref="RpcStreamedBinding"/>, if <see cref="RpcMethodDeferredAttribute"/> is not present
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcMethodBlockingAttribute : Attribute
{
    /// <summary>
    /// Default:
    /// - If <see cref="TriesLimit"/> is set: <see cref="ERpcTriesLimitKind.Limited"/>
    /// - Otherwise: <see cref="ERpcTriesLimitKind.BasedOnConnectorInit"/>
    /// </summary>
    public ERpcTriesLimitKind TriesLimitKind { get; init; }
    /// <summary>
    /// If set, <see cref="TriesLimitKind"/> is <see cref="ERpcTriesLimitKind.Limited"/>
    /// <para/>
    /// Can only be set to a positive value
    /// </summary>
    public Int32 TriesLimit { get; init; }
    /// <summary>
    /// The type of the final result the client's callback will return, containing processed data from the server
    /// <para/>
    /// Only valid in combination with either:<br/>
    /// - <see cref="RpcMethodNestedAttribute"/><br/>
    /// - <see cref="RpcMethodSplitChannelsAttribute"/> with <see cref="RpcMethodSplitChannelsAttribute.TypeStC"/> set
    /// </summary>
    [DisallowNull]
    public Type? StreamingReturnType { get; init; }
}

/// <summary>
/// Methods with this attribute will start a new thread for comms and return immediately
/// <para/>
/// Only valid for methods with either <see cref="RpcMethodNestedAttribute"/> or <see cref="RpcMethodSplitChannelsAttribute"/>
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcMethodDeferredAttribute : Attribute
{
    /// <summary>
    /// Must be >=1
    /// <para/>
    /// If 1, the errors will be reported immediately
    /// <para/>
    /// The errors during streaming (after the initial connection) will be reported regardless
    /// <para/>
    /// Retries will continue regardless, until the cancel token throws
    /// </summary>
    public required Int32 MinInitialConnectErrorCountBeforeReport { get; init; }
}

/// <summary>
/// Marks RPC method to keep the socket open and let client make arbitrary calls to a nested RPC container
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcMethodNestedAttribute : Attribute
{
    /// <summary>
    /// Type of nested RPC container type
    /// </summary>
    public required Type Container { get; init; }
    /// <summary>
    /// Allow server-side to define an act that should execute after client is done sending nested RPC calls
    /// </summary>
    public Boolean ServerPostLoopAct { get; init; }
    /// <summary>
    /// Allow server-side to define an act that will run when closing the connection, regardless of errors
    /// </summary>
    public Boolean ServerCleanupAct { get; init; }
}

/// <summary>
/// Marks RPC method to keep the socket open and split read/write channels, allowing continuous comms for arbitrarily long time
/// <para/>
/// At least <see cref="TypeStC"/> or <see cref="TypeCtS"/> must be set
/// <para/>
/// If, for any of the 2 channels, UsePersistentSource is not set - <see cref="RpcStreamedBinding.SplitChannels.ChannelWrite{T}.SendPing()"/> needs to be called manually during long waits
/// <br/>
/// Otherwise, the persistent source has its own ping config, shared between all clients subscribed to it
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcMethodSplitChannelsAttribute : Attribute
{
    /// <summary>
    /// Type of item the server will send to the client
    /// </summary>
    [DisallowNull]
    public Type? TypeStC { get; init; }
    /// <summary>
    /// If the to true, the server-created items will be provided as a persistent source object, rather than individually
    /// </summary>
    public Boolean UsePersistentSourceStC { get; init; }
    /// <summary>
    /// Type of item the client will send to the server
    /// </summary>
    [DisallowNull]
    public Type? TypeCtS { get; init; }
    /// <summary>
    /// If the to true, the client-created items will be provided as a persistent source object, rather than individually
    /// </summary>
    public Boolean UsePersistentSourceCtS { get; init; }
}
