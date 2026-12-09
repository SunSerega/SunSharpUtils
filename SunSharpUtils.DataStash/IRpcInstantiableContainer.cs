namespace SunSharpUtils.DataStash;

//TODO Maybe change the namespace using compiler directives?
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable CS0436 // Type conflicts with imported type
#pragma warning restore IDE0079 // Remove unnecessary suppression

/// <summary>
/// Automatically implemented by all non-static classes that contain RPC methods
/// </summary>
public interface IRpcInstantiableContainer
{
    /// <summary>
    /// </summary>
    public abstract RpcClientConnector ClientConnector { get; }
}
