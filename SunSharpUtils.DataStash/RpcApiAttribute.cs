using System;

namespace SunSharpUtils.DataStash;

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

/// <summary>
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcApiAttribute : Attribute
{
    /// <summary>
    /// Ignored errors will not count towards the <see cref="RpcApiBlockingAttribute.TriesLimit"/> or <see cref="RpcApiDeferredAttribute.MinInitialConnectErrorCountBeforeReport"/>
    /// <para/>
    /// Default: based on the <see cref="RpcClientConnector"/> init (sockets: true, std-io: false)
    /// </summary>
    public Boolean IgnoreErrorsWhenServerNotPingable { get; init; }
}

/// <summary>
/// Methods with this attribute will block until the server has finished sending all the data
/// <para/>
/// Assumed for methods that do not use <see cref="RpcEnumerable{T}"/>
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcApiBlockingAttribute : Attribute
{
    /// <summary>
    /// Default:
    /// - If <see cref="TriesLimit"/> is set: <see cref="ETriesLimitKind.Limited"/>
    /// - Otherwise: <see cref="ETriesLimitKind.BasedOnConnectorInit"/>
    /// </summary>
    public ETriesLimitKind TriesLimitKind { get; init; }
    /// <summary>
    /// If set, <see cref="TriesLimitKind"/> is <see cref="ETriesLimitKind.Limited"/>
    /// <para/>
    /// Can only be set to a positive value
    /// </summary>
    public Int32 TriesLimit { get; init; }
}

/// <summary>
/// Methods with this attribute will start a new thread for comms and return immediately
/// <para/>
/// Not valid for:<br/>
/// - Methods with non-void return type<br/>
/// - Methods that do not use <see cref="RpcEnumerable{T}"/>
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class RpcApiDeferredAttribute : Attribute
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
