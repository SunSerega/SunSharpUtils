namespace SunSharpUtils.DataStash;

/// <summary>
/// </summary>
public enum ETriesLimitKind
{
    /// <summary>
    /// Sockets: Infinite
    /// <para/>
    /// STD IO: Limited (1)
    /// <para/>
    /// <see cref="RpcApiBlockingAttribute.TriesLimit"/> should not be set
    /// </summary>
    BasedOnConnectorInit,
    /// <summary>
    /// Not limited
    /// <para/>
    /// <see cref="RpcApiBlockingAttribute.TriesLimit"/> should not be set
    /// </summary>
    Infinite,
    /// <summary>
    /// Limited to <see cref="RpcApiBlockingAttribute.TriesLimit"/> tries
    /// <para/>
    /// <see cref="RpcApiBlockingAttribute.TriesLimit"/> should be set to a positive value
    /// </summary>
    Limited,
}