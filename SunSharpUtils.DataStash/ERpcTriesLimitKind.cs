namespace SunSharpUtils.DataStash;

/// <summary>
/// </summary>
public enum ERpcTriesLimitKind
{
    /// <summary>
    /// Sockets: Infinite
    /// <para/>
    /// STD IO: Limited (1)
    /// <para/>
    /// <see cref="RpcMethodBlockingAttribute.TriesLimit"/> should not be set
    /// </summary>
    BasedOnConnectorInit,
    /// <summary>
    /// Not limited
    /// <para/>
    /// <see cref="RpcMethodBlockingAttribute.TriesLimit"/> should not be set
    /// </summary>
    Infinite,
    /// <summary>
    /// Limited to <see cref="RpcMethodBlockingAttribute.TriesLimit"/> tries
    /// <para/>
    /// <see cref="RpcMethodBlockingAttribute.TriesLimit"/> should be set to a positive value
    /// </summary>
    Limited,
}