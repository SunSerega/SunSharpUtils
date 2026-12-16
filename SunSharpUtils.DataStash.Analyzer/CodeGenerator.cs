using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using SunSharpUtils.DataStash.Analyzer;
using SunSharpUtils.Ext.Linq;
using SunSharpUtils.UniversalBin;

//TODO Handle nullables in RPC
// - WriteData/ReadData cannot easily support nullables
// - But I can always use Ext.Bin for them
//TODO What about channel items?
// - I could add wraps for nullable struct and nullable class...
//TODO Don't forget StreamingReturnType
// - It doesn't even have to be serialized
// - Actually, instead of forcing this type at Contract lib lvl, I can just generate the client method as generic
// - Then this attrib arg would only need to be a Boolean
//TODO If I don't support this explicitly, I should at least add proper errors

//TODO Split the RPC out to a separate library?
// - 2 libs cause 1 for attribute, 1 for analyzer
// - Need another common lib for gen utils (SymbolExt)
// --- Or it could be in just common ext lib, check size increase

//TODO Maybe add statistics to RPC?
// - A method to start a new thread, collecting calls and their durations
// - Might as well build ProcessSocketClient into that, because I'm only ever using it from WinSvcCommon.StartSocketListener anyway
// - Or maybe better add this to WinSvcCommon?

namespace SunSharpUtils.DataStash.Generators;

[Generator]
[SuppressMessage("MicrosoftCodeAnalysisCorrectness", "RS1041:Compiler extensions should be implemented in assemblies targeting netstandard2.0", Justification = "I can ensure it only runs on .Net10")]
internal class CodeGenerator : IIncrementalGenerator
{

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {

        context.RegisterPostInitializationOutput(context =>
        {
            const String to_copy_res_prefix = "SunSharpUtils.DataStash.ToCopy.";
            foreach (var resource_name in typeof(CodeGenerator).Assembly.GetManifestResourceNames())
            {
                if (!resource_name.StartsWith(to_copy_res_prefix))
                    continue;
                var file_name = resource_name[to_copy_res_prefix.Length..];
                if (Path.GetExtension(file_name) != ".cs")
                    throw new InvalidOperationException($"Expected only .cs files but found: {file_name}");
                file_name = Path.ChangeExtension(file_name, ".g.cs");
                var stream = typeof(CodeGenerator).Assembly.GetManifestResourceStream(resource_name)
                    ?? throw new InvalidOperationException($"Resource reported but cannot be read: {resource_name}");
                var reader = new StreamReader(stream);
                var resource_content = reader.ReadToEnd();
                context.AddSource(file_name, SourceText.From(resource_content, GenConstants.Encoding));
            }
        });

        #region Rpc

        var rpc_api_interfaces = context.SyntaxProvider.ForAttributeWithMetadataName(
            typeof(RpcApiAttribute).FullName ?? throw null!,
            (node, _) => true,
            (context, _) => (symbol: (INamedTypeSymbol)context.TargetSymbol, auto_gen_attrib: context.Attributes.Single(a => a.AttributeClass!.Name == nameof(RpcApiAttribute)))
        ).Collect();
        context.RegisterSourceOutput(rpc_api_interfaces.Combine(context.CompilationProvider), (context, t) =>
        {
            try
            {
                var (rpc_api_interfaces, compilation) = t;

                var all_curr_gen_rpc_container_types = rpc_api_interfaces.Select(t => t.symbol.ContainingType).Where(t => t is not null).ToHashSet(SymbolEqualityComparer.Default);
                var rpc_instantiable_container_intr = compilation.GetTypeByMetadataName(typeof(IRpcInstantiableContainer).FullName ?? throw null!) ?? throw null!;

                foreach (var (rpc_api_interface, auto_gen_attrib) in rpc_api_interfaces)
                {

                    #region Basic validation

                    if (rpc_api_interface.TypeKind is not TypeKind.Interface)
                    {
                        rpc_api_interface.Report(context, new()
                        {
                            Id = "RPC",
                            Title = "Invalid RPC API interface",
                            Message = $"Type '{rpc_api_interface.ToDisplayString()}' is marked with [{nameof(RpcApiAttribute)}] but is not an interface",
                        });
                        //continue;
                    }
                    if (rpc_api_interface.DeclaredAccessibility is not Accessibility.Private)
                    {
                        rpc_api_interface.Report(context, new()
                        {
                            Id = "RPC",
                            Title = "Invalid RPC API interface",
                            Message = $"Interface '{rpc_api_interface.ToDisplayString()}' is marked with [{nameof(RpcApiAttribute)}] but is not private",
                        });
                        //continue;
                    }
                    if (rpc_api_interface.Name != "I")
                    {
                        rpc_api_interface.Report(context, new()
                        {
                            Id = "RPC",
                            Title = "Invalid RPC API interface",
                            Message = $"Interface '{rpc_api_interface.ToDisplayString()}' is marked with [{nameof(RpcApiAttribute)}] but is not named 'I'",
                        });
                        continue;
                    }
                    if (rpc_api_interface.ContainingType is not INamedTypeSymbol rpc_container_type)
                    {
                        rpc_api_interface.Report(context, new()
                        {
                            Id = "RPC",
                            Title = "Invalid RPC API interface",
                            Message = $"Interface '{rpc_api_interface.ToDisplayString()}' is marked with [{nameof(RpcApiAttribute)}] but is not nested into what should become the RPC container type",
                        });
                        continue;
                    }
                    if (!rpc_container_type.ValidateAsPartialClass(context, "RPC"))
                        continue;

                    #endregion

                    #region Contructing gen data

                    var namespace_name = rpc_container_type.ContainingNamespace.IsGlobalNamespace ? null : rpc_container_type.ContainingNamespace.ToDisplayString();

                    var methods = new List<RpcApi.Method>();
                    foreach (var method_symbol in rpc_api_interface.GetMembers().OfType<IMethodSymbol>())
                    {
                        if (TryProcessMethod(context, out var method))
                            methods.Add(method);

                        Boolean TryProcessMethod(SourceProductionContext context, [MaybeNullWhen(false)] out RpcApi.Method result)
                        {
                            result = null;

                            #region Get attribs

                            var method_attrib = method_symbol.GetAttributes().SingleOrDefault(a => a.AttributeClass?.Name == nameof(RpcMethodAttribute));

                            var blocking_attrib = method_symbol.GetAttributes().SingleOrDefault(a => a.AttributeClass?.Name == nameof(RpcMethodBlockingAttribute));
                            var deferred_attrib = method_symbol.GetAttributes().SingleOrDefault(a => a.AttributeClass?.Name == nameof(RpcMethodDeferredAttribute));
                            if (blocking_attrib is not null && deferred_attrib is not null)
                            {
                                method_symbol.Report(context, new()
                                {
                                    Id = "RPC",
                                    Title = "Invalid RPC method",
                                    Message = $"RPC method '{method_symbol.Name}' has both {nameof(RpcMethodBlockingAttribute)} and {nameof(RpcMethodDeferredAttribute)} attributes, only one is allowed",
                                });
                                return false;
                            }

                            var nested_attrib = method_symbol.GetAttributes().SingleOrDefault(a => a.AttributeClass?.Name == nameof(RpcMethodNestedAttribute));
                            var split_channels_attrib = method_symbol.GetAttributes().SingleOrDefault(a => a.AttributeClass?.Name == nameof(RpcMethodSplitChannelsAttribute));
                            if (nested_attrib is not null && split_channels_attrib is not null)
                            {
                                method_symbol.Report(context, new()
                                {
                                    Id = "RPC",
                                    Title = "Invalid RPC method",
                                    Message = $"RPC method '{method_symbol.Name}' has both {nameof(RpcMethodNestedAttribute)} and {nameof(RpcMethodSplitChannelsAttribute)} attributes, only one is allowed",
                                });
                                return false;
                            }

                            #endregion

                            #region Get attrib args

                            var method_ignore_errors_when_server_not_pingable = default(Boolean?);
                            method_attrib?.UseAttribArgs(args =>
                            {
                                if (args.TryGetValue(nameof(RpcMethodAttribute.IgnoreErrorsWhenServerNotPingable), out var ignore_errors_when_server_not_pingable_const))
                                    method_ignore_errors_when_server_not_pingable = (Boolean)ignore_errors_when_server_not_pingable_const.Value!;
                            });

                            var blocking_tries_limit_kind = default(ERpcTriesLimitKind?);
                            var blocking_tries_limit = default(Int32?);
                            var blocking_streaming_return_type = default(INamedTypeSymbol?);
                            blocking_attrib?.UseAttribArgs(args =>
                            {
                                if (args.TryGetValue(nameof(RpcMethodBlockingAttribute.TriesLimitKind), out var tries_limit_kind_const))
                                    blocking_tries_limit_kind = (ERpcTriesLimitKind)tries_limit_kind_const.Value!;
                                if (args.TryGetValue(nameof(RpcMethodBlockingAttribute.TriesLimit), out var tries_limit_const))
                                {
                                    blocking_tries_limit = (Int32)tries_limit_const.Value!;
                                    if (blocking_tries_limit < 1)
                                    {
                                        method_symbol.Report(context, new()
                                        {
                                            Id = "RPC",
                                            Title = $"Invalid {nameof(RpcMethodBlockingAttribute.TriesLimit)} for RPC method",
                                            Message = $"RPC method '{method_symbol.Name}' has invalid {nameof(RpcMethodBlockingAttribute.TriesLimit)} value '{blocking_tries_limit}', must be null or >= 1",
                                        });
                                        blocking_tries_limit = null;
                                    }
                                }
                                if (args.TryGetValue(nameof(RpcMethodBlockingAttribute.StreamingReturnType), out var streaming_return_type_const))
                                    blocking_streaming_return_type = (INamedTypeSymbol?)streaming_return_type_const.Value ?? throw null!;
                            });

                            var deferred_min_initial_connect_error_count_before_report = 1;
                            deferred_attrib?.UseAttribArgs(args =>
                            {
                                deferred_min_initial_connect_error_count_before_report = (Int32)args[nameof(RpcMethodDeferredAttribute.MinInitialConnectErrorCountBeforeReport)].Value!;
                                if (deferred_min_initial_connect_error_count_before_report < 1)
                                {
                                    method_symbol.Report(context, new()
                                    {
                                        Id = "RPC",
                                        Title = $"Invalid {nameof(RpcMethodDeferredAttribute.MinInitialConnectErrorCountBeforeReport)} for RPC method",
                                        Message = $"RPC method '{method_symbol.Name}' has invalid {nameof(RpcMethodDeferredAttribute.MinInitialConnectErrorCountBeforeReport)} value '{deferred_min_initial_connect_error_count_before_report}', must be >= 1",
                                    });
                                    deferred_min_initial_connect_error_count_before_report = 1;
                                }
                            });

                            var nested_container_type = default(INamedTypeSymbol?);
                            var nested_server_post_loop_act = false;
                            nested_attrib?.UseAttribArgs(args =>
                            {
                                nested_container_type = (INamedTypeSymbol?)args[nameof(RpcMethodNestedAttribute.Container)].Value ?? throw null!;
                                if (args.TryGetValue(nameof(RpcMethodNestedAttribute.ServerPostLoopAct), out var server_post_loop_act_const))
                                    nested_server_post_loop_act = (Boolean)server_post_loop_act_const.Value!;
                            });

                            var split_channels_type_stc = default(INamedTypeSymbol?);
                            var split_channels_persistent_source_stc = false;
                            var split_channels_type_cts = default(INamedTypeSymbol?);
                            var split_channels_persistent_source_cts = false;
                            split_channels_attrib?.UseAttribArgs(args =>
                            {
                                if (args.TryGetValue(nameof(RpcMethodSplitChannelsAttribute.TypeStC), out var type_stc_const))
                                    split_channels_type_stc = (INamedTypeSymbol?)type_stc_const.Value ?? throw null!;
                                if (args.TryGetValue(nameof(RpcMethodSplitChannelsAttribute.UsePersistentSourceStC), out var use_persistent_source_stc_const))
                                    split_channels_persistent_source_stc = (Boolean)use_persistent_source_stc_const.Value!;
                                if (args.TryGetValue(nameof(RpcMethodSplitChannelsAttribute.TypeCtS), out var type_cts_const))
                                    split_channels_type_cts = (INamedTypeSymbol?)type_cts_const.Value ?? throw null!;
                                if (args.TryGetValue(nameof(RpcMethodSplitChannelsAttribute.UsePersistentSourceCtS), out var use_persistent_source_cts_const))
                                    split_channels_persistent_source_cts = (Boolean)use_persistent_source_cts_const.Value!;
                            });

                            #endregion

                            #region Validate attrib args

                            if (deferred_attrib is null)
                            {
                                blocking_tries_limit_kind ??= blocking_tries_limit is null ? ERpcTriesLimitKind.BasedOnConnectorInit : ERpcTriesLimitKind.Limited;
                                if (blocking_tries_limit_kind is ERpcTriesLimitKind.Limited)
                                {
                                    if (blocking_tries_limit is null)
                                    {
                                        method_symbol.Report(context, new()
                                        {
                                            Id = "RPC",
                                            Title = $"Invalid {nameof(RpcMethodBlockingAttribute.TriesLimit)} for RPC method",
                                            Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodBlockingAttribute.TriesLimitKind)} set to {blocking_tries_limit_kind} but {nameof(RpcMethodBlockingAttribute.TriesLimit)} is not set, must be a positive value",
                                        });
                                        blocking_tries_limit = 1;
                                    }
                                }
                                else
                                {
                                    if (blocking_tries_limit is not null)
                                    {
                                        method_symbol.Report(context, new()
                                        {
                                            Id = "RPC",
                                            Title = $"Invalid {nameof(RpcMethodBlockingAttribute.TriesLimit)} for RPC method",
                                            Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodBlockingAttribute.TriesLimitKind)} set to {blocking_tries_limit_kind} but {nameof(RpcMethodBlockingAttribute.TriesLimit)} is set to {blocking_tries_limit}, must not be set",
                                        });
                                    }
                                    blocking_tries_limit = -1;
                                }
                            }

                            Boolean is_deferred;
                            String connect_extra_args_ctor;
                            if (deferred_attrib is not null)
                            {
                                is_deferred = true;
                                connect_extra_args_ctor = $"new() {{ MinInitialConnectErrorCountBeforeReport = {deferred_min_initial_connect_error_count_before_report} }}";
                            }
                            else
                            {
                                is_deferred = false;
                                connect_extra_args_ctor = $"new() {{ TriesLimitKind = {nameof(ERpcTriesLimitKind)}.{blocking_tries_limit_kind}, TriesLimit = {blocking_tries_limit} }}";
                            }

                            var is_streaming = nested_attrib is not null || split_channels_attrib is not null;
                            if (is_streaming && blocking_attrib is null && deferred_attrib is null)
                            {
                                method_symbol.Report(context, new()
                                {
                                    Id = "RPC",
                                    Title = "Invalid RPC method",
                                    Message = $"RPC method '{method_symbol.Name}' is streamed, but does not have either {nameof(RpcMethodBlockingAttribute)} or {nameof(RpcMethodDeferredAttribute)} attribute",
                                });
                                return false;
                            }

                            if (blocking_streaming_return_type is not null)
                            {
                                if (!is_streaming)
                                {
                                    method_symbol.Report(context, new()
                                    {
                                        Id = "RPC",
                                        Title = $"Unexpected {nameof(RpcMethodBlockingAttribute.StreamingReturnType)} for RPC method",
                                        Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodBlockingAttribute.StreamingReturnType)} set to {blocking_streaming_return_type.ToDisplayString()}, but this method is not streaming",
                                    });
                                    return false;
                                }
                                if (split_channels_attrib is not null && split_channels_type_stc is null)
                                {
                                    method_symbol.Report(context, new()
                                    {
                                        Id = "RPC",
                                        Title = $"Unexpected {nameof(RpcMethodBlockingAttribute.StreamingReturnType)} for RPC method",
                                        Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodBlockingAttribute.StreamingReturnType)} set to {blocking_streaming_return_type.ToDisplayString()}, but this method is streaming with split channels and does not have {nameof(RpcMethodSplitChannelsAttribute.TypeStC)} set",
                                    });
                                }
                            }

                            if (!is_streaming && deferred_attrib is not null)
                            {
                                method_symbol.Report(context, new()
                                {
                                    Id = "RPC",
                                    Title = $"Unexpected {nameof(RpcMethodDeferredAttribute)} for RPC method",
                                    Message = $"One-off RPC method '{method_symbol.Name}' cannot have {nameof(RpcMethodDeferredAttribute)} attribute",
                                });
                                return false;
                            }

                            if (nested_container_type is not null)
                            {
                                var is_curr_gen_contianer = all_curr_gen_rpc_container_types.Contains(nested_container_type);
                                var is_prev_gen_container = rpc_container_type.Interfaces.Contains(rpc_instantiable_container_intr, SymbolEqualityComparer.Default);
                                if (!is_curr_gen_contianer && !is_prev_gen_container)
                                {
                                    method_symbol.Report(context, new()
                                    {
                                        Id = "RPC",
                                        Title = $"Invalid {nameof(RpcMethodNestedAttribute)} for RPC method",
                                        Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodNestedAttribute)} attribute but the nested container type '{nested_container_type.ToDisplayString()}' is not a valid RPC container type",
                                    });
                                    return false;
                                }
                            }

                            if (split_channels_attrib is not null)
                            {
                                if (split_channels_type_stc is null && split_channels_type_cts is null)
                                {
                                    method_symbol.Report(context, new()
                                    {
                                        Id = "RPC",
                                        Title = $"Invalid {nameof(RpcMethodSplitChannelsAttribute)} for RPC method",
                                        Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodSplitChannelsAttribute)} attribute but neither {nameof(RpcMethodSplitChannelsAttribute.TypeStC)} nor {nameof(RpcMethodSplitChannelsAttribute.TypeCtS)} is set, at least one must be set",
                                    });
                                    return false;
                                }
                                if (split_channels_persistent_source_stc && split_channels_type_stc is null)
                                {
                                    method_symbol.Report(context, new()
                                    {
                                        Id = "RPC",
                                        Title = $"Invalid {nameof(RpcMethodSplitChannelsAttribute)} for RPC method",
                                        Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodSplitChannelsAttribute.UsePersistentSourceStC)} set to true but {nameof(RpcMethodSplitChannelsAttribute.TypeStC)} is not set, must be set",
                                    });
                                    return false;
                                }
                                if (split_channels_persistent_source_cts && split_channels_type_cts is null)
                                {
                                    method_symbol.Report(context, new()
                                    {
                                        Id = "RPC",
                                        Title = $"Invalid {nameof(RpcMethodSplitChannelsAttribute)} for RPC method",
                                        Message = $"RPC method '{method_symbol.Name}' has {nameof(RpcMethodSplitChannelsAttribute.UsePersistentSourceCtS)} set to true but {nameof(RpcMethodSplitChannelsAttribute.TypeCtS)} is not set, must be set",
                                    });
                                    return false;
                                }
                            }

                            #endregion

                            #region Get method args and ret

                            var client_args = method_symbol.Parameters.ToArray(p => new RpcApi.NameAndType() { Name = p.Name, Type = p.Type.ToDisplayString() });

                            var ret_type_name = method_symbol.ReturnsVoid ? null : method_symbol.ReturnType.ToDisplayString();

                            #endregion

                            #region Longevity

                            RpcApi.MethodLongevity longevity;
                            if (!is_streaming)
                            {
                                longevity = new RpcApi.MethodLongevityOneOff();
                            }
                            else
                            {
                                RpcApi.StreamedProtocol protocol;
                                if (nested_attrib is not null)
                                {
                                    protocol = new RpcApi.StreamedProtocolNested()
                                    {
                                        SubContainerTypeName = nested_container_type!.ToDisplayString(),
                                        ServerPostLoopAct = nested_server_post_loop_act,
                                    };
                                }
                                else if (split_channels_attrib is not null)
                                {
                                    protocol = new RpcApi.StreamedProtocolSplitChannels()
                                    {
                                        StC_ItemTypeName = split_channels_type_stc?.ToDisplayString(),
                                        StC_PersistentSource = split_channels_persistent_source_stc,
                                        CtS_ItemTypeName = split_channels_type_cts?.ToDisplayString(),
                                        CtS_PersistentSource = split_channels_persistent_source_cts,
                                    };
                                }
                                else
                                    throw new NotImplementedException($"protocol is neither nested nor split channels");

                                longevity = new RpcApi.MethodLongevityStreamed()
                                {
                                    IsDeferred = is_deferred,
                                    ClientReturnType = blocking_streaming_return_type?.ToDisplayString(),
                                    Protocol = protocol,
                                };
                            }

                            #endregion

                            result = new RpcApi.Method()
                            {
                                Name = method_symbol.Name,
                                Accessibility = method_symbol.DeclaredAccessibility.ConvertToGenStr(),
                                IgnoreErrorsWhenServerNotPingable = method_ignore_errors_when_server_not_pingable,
                                ConnectExtraArgsCtor = connect_extra_args_ctor,
                                ClientArgs = client_args,
                                ServerReturnType = ret_type_name,
                                Longevity = longevity,
                            };
                            return true;

                        }
                    }

                    var is_static = rpc_container_type.IsStatic;
                    var static_str = is_static ? "static " : "";
                    var this_str = is_static ? "" : "this.";

                    #endregion

                    var source_code = CodeSourceGenerator.Gen(gen =>
                    {
                        gen += $"using System;";
                        gen += $"using System.IO;";
                        gen += $"using System.Threading;";
                        gen += $"using System.Threading.Tasks;";
                        gen += $"using System.Collections.Generic;";
                        gen += $"";
                        gen += $"using SunSharpUtils;";
                        gen += $"using SunSharpUtils.UniversalBin;";
                        gen += $"using SunSharpUtils.DataStash;";
                        gen += $"";

                        gen += $"#nullable enable";
                        gen += $"";

                        if (namespace_name is { })
                        {
                            gen += $"namespace {namespace_name};";
                            gen += $"";
                        }

                        gen += "file enum EClientCommand";
                        gen.AddBlock(gen =>
                        {
                            gen += "Invalid = 0,";
                            foreach (var method in methods)
                                gen += $"{method.Name},";
                        });
                        gen += $"";

                        static void DeclareInContainingType(CodeSourceGenerator gen, INamedTypeSymbol inner_type, Action<CodeSourceGenerator> declare)
                        {
                            if (inner_type.ContainingType is not { } containing_type)
                            {
                                declare.Invoke(gen);
                                return;
                            }

                            DeclareInContainingType(gen, containing_type, gen =>
                            {
                                gen += $"partial class {containing_type.Name} // For nested {inner_type.Name}";
                                gen.AddBlock(gen =>
                                {
                                    gen += "";
                                    declare.Invoke(gen);
                                    gen += "";
                                });
                            });

                        }

                        DeclareInContainingType(gen, rpc_container_type, gen =>
                        {
                            gen.AddLine(gen =>
                            {
                                gen *= "partial class ";
                                gen *= rpc_container_type.Name;
                                if (!rpc_container_type.IsStatic)
                                    gen *= " : IRpcInstantiableContainer";
                                gen *= " // For RPC";
                            });
                            gen.AddBlock(gen =>
                            {
                                gen += $"public {static_str}{nameof(RpcClientConnector)} ClientConnector {{ get; }} = new(\"{rpc_container_type.Name}\");";
                                gen += $"";

                                #region Server-side

                                gen += $"public readonly struct ProcessClientConfig";
                                gen.AddBlock(gen =>
                                {
                                    foreach (var method in methods)
                                    {
                                        gen += $"";

                                        #region Handler delegate def

                                        #region Gather ret types

                                        String? server_result_type_name;
                                        switch (method.Longevity)
                                        {
                                            case RpcApi.MethodLongevityOneOff:
                                                server_result_type_name = method.ServerReturnType;
                                                break;
                                            case RpcApi.MethodLongevityStreamed longevity_streamed:
                                            {
                                                server_result_type_name = $"{method.Name}_ServerResponse";
                                                gen += $"public readonly struct {server_result_type_name}";
                                                gen.AddBlock(gen =>
                                                {
                                                    if (method.ServerReturnType is not null)
                                                        gen += $"public required {method.ServerReturnType} InitialAnswer {{ get; init; }}";
                                                    switch (longevity_streamed.Protocol)
                                                    {
                                                        case RpcApi.StreamedProtocolNested protocol_nested:
                                                        {
                                                            gen += $"public required {protocol_nested.SubContainerTypeName}.ProcessClientConfig NestedConfig {{ get; init; }}";
                                                            if (protocol_nested.ServerPostLoopAct)
                                                                gen += $"public required Func<{nameof(IRpcConnectionInfo)}, Task> PostLoopAct {{ get; init; }}";
                                                            break;
                                                        }
                                                        case RpcApi.StreamedProtocolSplitChannels protocol_split_channels:
                                                        {
                                                            var ret_values_config = protocol_split_channels.ServerActRetValues;
                                                            if (ret_values_config.PersistentSource)
                                                                gen += $"public required RpcStreamedBinding.SplitChannels.PersistentSource<{protocol_split_channels.StC_ItemTypeName ?? throw null!}> PersistentSource {{ get; init; }}";
                                                            if (ret_values_config.HandlerAct)
                                                            {
                                                                gen += $"public readonly struct ChannelsWrapper";
                                                                gen.AddBlock(gen =>
                                                                {
                                                                    if (ret_values_config.HandlerActForStC)
                                                                        gen += $"public required RpcStreamedBinding.SplitChannels.ChannelWrite<{protocol_split_channels.StC_ItemTypeName ?? throw null!}> Write {{ get; init; }}";
                                                                    if (ret_values_config.HandlerActForCtS)
                                                                        gen += $"public required RpcStreamedBinding.SplitChannels.ChannelRead<{protocol_split_channels.CtS_ItemTypeName ?? throw null!}> Read {{ get; init; }}";
                                                                });
                                                                gen += $"public required Func<ChannelsWrapper, Task> ChannelsHandler {{ get; init; }}";
                                                            }
                                                            break;
                                                        }
                                                        default:
                                                            throw new NotImplementedException($"Unexpected protocol type: {longevity_streamed.Protocol.GetType()}");
                                                    }
                                                });
                                                break;
                                            }
                                            default:
                                                throw new NotImplementedException($"Unexpected method type: {method.GetType()}");
                                        }

                                        #endregion

                                        #region Gen

                                        gen.AddLine(gen =>
                                        {
                                            gen *= "public delegate Task";
                                            if (server_result_type_name is not null)
                                            {
                                                gen *= "<";
                                                gen *= server_result_type_name;
                                                gen *= ">";
                                            }
                                            gen *= " ";
                                            gen *= method.Name;
                                            gen *= "Handler(";
                                            var all_handler_args = method.ClientArgs
                                                .Append(new() { Name = "connection_info", Type = nameof(IRpcConnectionInfo) });
                                            gen.AddSeq(all_handler_args, (gen, arg) =>
                                            {
                                                gen *= arg.Type;
                                                gen *= " ";
                                                gen *= arg.Name;
                                            }, ", ");
                                            gen *= ");";
                                        });

                                        #endregion

                                        #endregion

                                        gen += $"public required {method.Name}Handler On{method.Name} {{ get; init; }}";
                                    }
                                    gen += $"";
                                });
                                gen.AddLine(gen =>
                                {
                                    gen *= "public static RpcClientConnector.IClientProcessor CreateClientProcessor(ProcessClientConfig config) => new RpcClientConnector.ClientProcessor<EClientCommand>(\"";
                                    gen *= rpc_container_type.Name;
                                    gen *= "\", [";
                                });
                                gen.AddBlock(gen =>
                                {
                                    foreach (var method in methods)
                                    {
                                        gen += $"new(EClientCommand.{method.Name}, async connection =>";
                                        gen.AddBlock(gen =>
                                        {

                                            #region ClientArgs

                                            if (method.ClientArgs.Length != 0)
                                            {
                                                gen.AddLine(gen =>
                                                {
                                                    gen *= "var ";
                                                    gen.AddSeqWithBrackets(method.ClientArgs, (gen, arg) =>
                                                    {
                                                        gen *= "_";
                                                        gen *= arg.Name;
                                                    }, ", ", "(", ")");
                                                    gen *= " = await connection.ReadMessage((br, _) =>";
                                                });
                                                gen.AddBlock(gen =>
                                                {
                                                    foreach (var arg in method.ClientArgs)
                                                        gen += $"var _{arg.Name} = br.ReadData<{arg.Type}>();";
                                                    gen.AddLine(gen =>
                                                    {
                                                        gen *= "return ";
                                                        gen.AddSeqWithBrackets(method.ClientArgs, (gen, arg) =>
                                                        {
                                                            gen *= "_";
                                                            gen *= arg.Name;
                                                        }, ", ", "(", ")");
                                                        gen *= ";";
                                                    });
                                                }, "{", "});");
                                            }

                                            #endregion

                                            String? handler_result_name;
                                            String? server_result_str;
                                            String connection_var_name;
                                            switch (method.Longevity)
                                            {
                                                case RpcApi.MethodLongevityOneOff:
                                                    handler_result_name = method.ServerReturnType is not null ? "result" : null;
                                                    server_result_str = handler_result_name;
                                                    connection_var_name = "connection";
                                                    break;
                                                case RpcApi.MethodLongevityStreamed longevity_streamed:
                                                {
                                                    handler_result_name = "server_response";
                                                    server_result_str = method.ServerReturnType is not null ? "server_response.InitialAnswer" : null;
                                                    switch (longevity_streamed.Protocol)
                                                    {
                                                        case RpcApi.StreamedProtocolNested protocol_nested:
                                                            connection_var_name = "nested_connection";
                                                            gen += $"await using var {connection_var_name} = connection.BeingNested($\"{method.Name}=>{protocol_nested.SubContainerTypeName}\", can_read: true, can_write: true, connection.OuterCancelToken);";
                                                            break;
                                                        case RpcApi.StreamedProtocolSplitChannels protocol_split_channels:
                                                            connection_var_name = "connection";
                                                            break;
                                                        default:
                                                            throw new NotImplementedException($"Unexpected protocol type: {longevity_streamed.Protocol.GetType()}");
                                                    }
                                                    break;
                                                }
                                                default:
                                                    throw new NotImplementedException($"Unexpected method type: {method.Longevity.GetType()}");
                                            }

                                            gen.AddLine(gen =>
                                            {
                                                if (handler_result_name is not null)
                                                {
                                                    gen *= "var ";
                                                    gen *= handler_result_name;
                                                    gen *= " = ";
                                                }
                                                gen *= "await config.On";
                                                gen *= method.Name;
                                                gen *= ".Invoke(";
                                                foreach (var arg in method.ClientArgs)
                                                {
                                                    gen *= "_";
                                                    gen *= arg.Name;
                                                    gen *= ", ";
                                                }
                                                gen *= connection_var_name;
                                                gen *= ");";
                                            });

                                            if (method.ServerReturnType is not null)
                                                gen += $"await connection.WriteMessage((bw, _) => bw.WriteData({server_result_str}));";

                                            switch (method.Longevity)
                                            {
                                                case RpcApi.MethodLongevityOneOff:
                                                    break;
                                                case RpcApi.MethodLongevityStreamed longevity_streamed:
                                                {
                                                    switch (longevity_streamed.Protocol)
                                                    {
                                                        case RpcApi.StreamedProtocolNested protocol_nested:
                                                        {
                                                            gen += $"var nested_client_processor = {protocol_nested.SubContainerTypeName}.CreateClientProcessor({handler_result_name}.NestedConfig);";
                                                            gen += $"var server = new RpcStreamedBinding.Nested.Server(nested_connection, nested_client_processor);";
                                                            gen += $"await server.RunClientProcessingLoop();";
                                                            if (protocol_nested.ServerPostLoopAct)
                                                                gen += $"await {handler_result_name}.PostLoopAct(nested_connection);";
                                                            break;
                                                        }
                                                        case RpcApi.StreamedProtocolSplitChannels protocol_split_channels:
                                                        {
                                                            var ret_values_config = protocol_split_channels.ServerActRetValues;
                                                            if (protocol_split_channels.StC_ItemTypeName is not null)
                                                                gen += $"await using var connection_write = connection.BeingNested($\"write channel\", can_read: false, can_write: true, connection.OuterCancelToken);";
                                                            if (protocol_split_channels.CtS_ItemTypeName is not null)
                                                                gen += $"await using var connection_read = connection.BeingNested($\"read channel\", can_read: true, can_write: false, connection.OuterCancelToken);";
                                                            if (ret_values_config.PersistentSource)
                                                                gen += $"var subscriber = await {handler_result_name}.PersistentSource.Subscribe(connection_write);";
                                                            if (ret_values_config.HandlerAct)
                                                            {
                                                                var read_initial_items_str = "read_initial_items";
                                                                if (ret_values_config.HandlerActForCtS)
                                                                {
                                                                    if (protocol_split_channels.CtS_PersistentSource)
                                                                        gen += $"var read_initial_items = await RpcStreamedBinding.SplitChannels.ChannelInitialItems.Receive<{protocol_split_channels.CtS_ItemTypeName}>(connection_read);";
                                                                    else
                                                                        read_initial_items_str = "initial_items: []";
                                                                }
                                                                gen += $"var channels_wrapper = new ProcessClientConfig.{method.Name}_ServerResponse.ChannelsWrapper";
                                                                gen.AddBlock(gen =>
                                                                {
                                                                    if (ret_values_config.HandlerActForStC)
                                                                        gen += $"Write = new RpcStreamedBinding.SplitChannels.ChannelWrite<{protocol_split_channels.StC_ItemTypeName}>(connection_write),";
                                                                    if (ret_values_config.HandlerActForCtS)
                                                                        gen += $"Read = new RpcStreamedBinding.SplitChannels.ChannelRead<{protocol_split_channels.CtS_ItemTypeName}>(connection_read, {read_initial_items_str}),";
                                                                }, "{", "};");
                                                                gen += $"await {handler_result_name}.ChannelsHandler.Invoke(channels_wrapper);";
                                                                if (ret_values_config.HandlerActForStC)
                                                                    gen += $"await channels_wrapper.Write.SendStop();";
                                                            }
                                                            if (ret_values_config.PersistentSource)
                                                                gen += $"await subscriber.PromiseToClose.WaitAsync(connection.FinishToken);";
                                                            break;
                                                        }
                                                        default:
                                                            throw new NotImplementedException($"Unexpected protocol type: {longevity_streamed.Protocol.GetType()}");
                                                    }
                                                    break;
                                                }
                                                default:
                                                    throw new NotImplementedException($"Unexpected method type: {method.Longevity.GetType()}");
                                            }

                                        }, "{", "}),");
                                    }
                                }, null, "]);");
                                gen += $"";

                                #endregion

                                #region Client-side

                                foreach (var method in methods)
                                {
                                    String? final_ret_type_name;
                                    String? persistant_source_item_type_name;
                                    Boolean need_handler_act;
                                    Boolean is_deferred;
                                    Boolean start_ping_loop;
                                    switch (method.Longevity)
                                    {
                                        case RpcApi.MethodLongevityOneOff longevity_one_off:
                                        {
                                            final_ret_type_name = method.ServerReturnType;
                                            persistant_source_item_type_name = null;
                                            need_handler_act = false;
                                            is_deferred = false;
                                            start_ping_loop = false;
                                            break;
                                        }
                                        case RpcApi.MethodLongevityStreamed longevity_streamed:
                                        {
                                            is_deferred = longevity_streamed.IsDeferred;
                                            switch (longevity_streamed.Protocol)
                                            {
                                                case RpcApi.StreamedProtocolNested protocol_nested:
                                                    final_ret_type_name = longevity_streamed.ClientReturnType;
                                                    persistant_source_item_type_name = null;
                                                    need_handler_act = true;
                                                    start_ping_loop = true;
                                                    break;
                                                case RpcApi.StreamedProtocolSplitChannels protocol_split_channels:
                                                    var call_input_values_config = protocol_split_channels.ClientCallInputValues;
                                                    if (call_input_values_config.PersistentSource)
                                                        persistant_source_item_type_name = protocol_split_channels.CtS_ItemTypeName ?? throw null!;
                                                    else
                                                        persistant_source_item_type_name = null;
                                                    need_handler_act = call_input_values_config.HandlerAct;
                                                    final_ret_type_name = need_handler_act ? longevity_streamed.ClientReturnType : method.ServerReturnType;
                                                    start_ping_loop = protocol_split_channels.CtS_ItemTypeName is not null;
                                                    if (!need_handler_act && longevity_streamed.ClientReturnType is not null)
                                                        throw new InvalidOperationException($"Unexpected state for method {rpc_container_type.ToDisplayString()}.{method.Name}: need_handler_act is false but ClientReturnType is set");
                                                    break;
                                                default:
                                                    throw new NotImplementedException($"Unexpected protocol type: {longevity_streamed.Protocol.GetType()}");
                                            }
                                            break;
                                        }
                                        default:
                                            throw new NotImplementedException($"Unexpected method type: {method.Longevity.GetType()}");
                                    }

                                    gen.AddLine(gen =>
                                    {
                                        gen *= method.Accessibility;
                                        gen *= " ";
                                        gen *= static_str;
                                        if (is_deferred)
                                        {
                                            gen *= "void";
                                        }
                                        else
                                        {
                                            gen *= "async Task";
                                            if (final_ret_type_name is not null)
                                            {
                                                gen *= "<";
                                                gen *= final_ret_type_name;
                                                gen *= ">";
                                            }
                                        }
                                        gen *= " ";
                                        gen *= method.Name;
                                        gen *= "(";
                                        foreach (var arg in method.ClientArgs)
                                        {
                                            gen *= arg.Type;
                                            gen *= " ";
                                            gen *= arg.Name;
                                            gen *= ", ";
                                        }

                                        if (persistant_source_item_type_name is not null)
                                        {
                                            gen *= "RpcStreamedBinding.SplitChannels.PersistentSource<";
                                            gen *= persistant_source_item_type_name;
                                            gen *= "> persistent_source, ";
                                        }

                                        if (need_handler_act)
                                        {
                                            switch (method.Longevity)
                                            {
                                                case RpcApi.MethodLongevityStreamed longevity_streamed:
                                                {
                                                    gen *= "Func<";
                                                    if (method.ServerReturnType is not null)
                                                    {
                                                        gen *= method.ServerReturnType;
                                                        gen *= ", ";
                                                    }

                                                    switch (longevity_streamed.Protocol)
                                                    {
                                                        case RpcApi.StreamedProtocolNested protocol_nested:
                                                            gen *= "RpcStreamedBinding.Nested.Client<";
                                                            gen *= protocol_nested.SubContainerTypeName;
                                                            gen *= ">, ";
                                                            break;
                                                        case RpcApi.StreamedProtocolSplitChannels protocol_split_channels:
                                                            var call_input_values_config = protocol_split_channels.ClientCallInputValues;
                                                            if (call_input_values_config.HandlerActForStC)
                                                            {
                                                                gen *= "RpcStreamedBinding.SplitChannels.ChannelRead<";
                                                                gen *= protocol_split_channels.StC_ItemTypeName ?? throw null!;
                                                                gen *= ">, ";
                                                            }
                                                            if (call_input_values_config.HandlerActForCtS)
                                                            {
                                                                gen *= "RpcStreamedBinding.SplitChannels.ChannelWrite<";
                                                                gen *= protocol_split_channels.CtS_ItemTypeName ?? throw null!;
                                                                gen *= ">, ";
                                                            }
                                                            break;
                                                        default:
                                                            throw new NotImplementedException($"Unexpected protocol type: {longevity_streamed.Protocol.GetType()}");
                                                    }

                                                    gen *= "Task";
                                                    if (longevity_streamed.ClientReturnType is not null)
                                                    {
                                                        gen *= "<";
                                                        gen *= longevity_streamed.ClientReturnType;
                                                        gen *= ">";
                                                    }
                                                    gen *= "> on_connected, ";
                                                    break;
                                                }
                                                default:
                                                    throw new NotImplementedException($"Unexpected method type: {method.Longevity.GetType()}");
                                            }
                                        }

                                        gen *= "CancellationToken client_cancel_token) => ";
                                        if (!is_deferred)
                                            gen *= "await ";
                                        gen *= this_str;
                                        gen *= "ClientConnector.Connect";
                                        gen *= is_deferred ? "Deferred" : "Blocking";
                                        gen *= "(EClientCommand.";
                                        gen *= method.Name;
                                        gen *= ", async (connection";
                                        if (is_deferred)
                                            gen *= ", mark_init_done";
                                        gen *= ") =>";
                                    });
                                    var close_brace_str = CodeLineGenerator.Gen(gen =>
                                    {
                                        gen *= "}, new() { ActDescription = $\"";
                                        gen *= rpc_container_type.Name;
                                        gen *= ".";
                                        gen *= method.Name;
                                        gen *= "(";
                                        gen.AddSeq(method.ClientArgs, (gen, param) =>
                                        {
                                            gen *= "{";
                                            gen *= param.Name;
                                            gen *= "}";
                                        }, ", ");
                                        gen *= ")\", StartPingLoop = ";
                                        gen *= start_ping_loop.ToString().ToLower();
                                        gen *= ", IgnoreErrorsWhenServerNotPingable = ";
                                        gen *= method.IgnoreErrorsWhenServerNotPingable?.ToString().ToLower() ?? "null";
                                        gen *= ", ExtraCancelToken = client_cancel_token }, ";
                                        gen *= method.ConnectExtraArgsCtor;
                                        gen *= ");";
                                    });
                                    gen.AddBlock(gen =>
                                    {
                                        if (method.ClientArgs.Length != 0)
                                        {
                                            gen += $"await connection.WriteMessage((bw, _) =>";
                                            gen.AddBlock(gen =>
                                            {
                                                foreach (var arg in method.ClientArgs)
                                                    gen += $"bw.WriteData({arg.Name});";
                                            }, "{", "});");
                                        }

                                        if (method.ServerReturnType is not null)
                                            gen += $"var server_result = await connection.ReadMessage((br, _) => br.ReadData<{method.ServerReturnType}>());";

                                        switch (method.Longevity)
                                        {
                                            case RpcApi.MethodLongevityOneOff:
                                            {
                                                if (method.ServerReturnType is not null)
                                                    gen += $"return server_result;";
                                                break;
                                            }
                                            case RpcApi.MethodLongevityStreamed longevity_streamed:
                                            {
                                                switch (longevity_streamed.Protocol)
                                                {
                                                    case RpcApi.StreamedProtocolNested protocol_nested:
                                                    {
                                                        gen += $"await using var nested_connection = connection.BeingNested($\"{method.Name}=>{protocol_nested.SubContainerTypeName}\", can_read: true, can_write: true, connection.OuterCancelToken);";
                                                        gen += $"var client = new RpcStreamedBinding.Nested.Client<{protocol_nested.SubContainerTypeName}>(nested_connection);";
                                                        if (is_deferred)
                                                            gen += $"mark_init_done.Invoke();";
                                                        gen.AddLine(gen =>
                                                        {
                                                            if (longevity_streamed.ClientReturnType is not null)
                                                                gen *= "var client_result = ";
                                                            gen *= "await on_connected.Invoke(";
                                                            if (method.ServerReturnType is not null)
                                                            {
                                                                gen *= "server_result, ";
                                                            }
                                                            gen *= "client);";
                                                        });
                                                        gen += $"await client.WriteStop();";
                                                        break;
                                                    }
                                                    case RpcApi.StreamedProtocolSplitChannels protocol_split_channels:
                                                    {
                                                        var call_values_config = protocol_split_channels.ClientCallInputValues;
                                                        if (protocol_split_channels.CtS_ItemTypeName is not null)
                                                            gen += $"await using var connection_write = connection.BeingNested($\"write channel\", can_read: false, can_write: true, connection.OuterCancelToken);";
                                                        if (protocol_split_channels.StC_ItemTypeName is not null)
                                                            gen += $"await using var connection_read = connection.BeingNested($\"read channel\", can_read: true, can_write: false, connection.OuterCancelToken);";
                                                        if (call_values_config.PersistentSource)
                                                            gen += $"var subscriber = await persistent_source.Subscribe(connection_write);";
                                                        var on_connect_vars = new List<String>(3);
                                                        if (method.ServerReturnType is not null)
                                                            on_connect_vars.Add("server_result");
                                                        if (call_values_config.HandlerActForStC)
                                                        {
                                                            var read_initial_items_str = "read_initial_items";
                                                            if (protocol_split_channels.StC_PersistentSource)
                                                                gen += $"var read_initial_items = await RpcStreamedBinding.SplitChannels.ChannelInitialItems.Receive<{protocol_split_channels.StC_ItemTypeName}>(connection_read);";
                                                            else
                                                                read_initial_items_str = "initial_items: []";
                                                            gen += $"var channel_read = new RpcStreamedBinding.SplitChannels.ChannelRead<{protocol_split_channels.StC_ItemTypeName}>(connection_read, {read_initial_items_str});";
                                                            on_connect_vars.Add("channel_read");
                                                        }
                                                        if (call_values_config.HandlerActForCtS)
                                                        {
                                                            gen += $"var channel_write = new RpcStreamedBinding.SplitChannels.ChannelWrite<{protocol_split_channels.CtS_ItemTypeName}>(connection_write);";
                                                            on_connect_vars.Add("channel_write");
                                                        }
                                                        if (is_deferred)
                                                            gen += $"mark_init_done.Invoke();";
                                                        if (call_values_config.HandlerAct)
                                                        {
                                                            gen.AddLine(gen =>
                                                            {
                                                                if (longevity_streamed.ClientReturnType is not null)
                                                                    gen *= "var client_result = ";
                                                                gen *= "await on_connected.Invoke(";
                                                                gen.AddSeq(on_connect_vars, (gen, v) => gen*=v, ", ");
                                                                gen *= ");";
                                                            });
                                                        }
                                                        if (call_values_config.PersistentSource)
                                                            gen += $"await subscriber.PromiseToClose.WaitAsync(connection.FinishToken);";
                                                        if (call_values_config.HandlerActForCtS)
                                                            gen += $"await channel_write.SendStop();";
                                                        break;
                                                    }
                                                    default:
                                                        throw new NotImplementedException($"Unexpected protocol type: {longevity_streamed.Protocol.GetType()}");
                                                }
                                                if (longevity_streamed.ClientReturnType is not null)
                                                    gen += $"return client_result;";
                                                if (!need_handler_act && method.ServerReturnType is not null)
                                                    gen += $"return server_result;";
                                                break;
                                            }
                                            default:
                                                throw new NotImplementedException($"Unexpected method type: {method.Longevity.GetType()}");
                                        }
                                    }, "{", close_brace_str);
                                }

                                #endregion

                            });
                        });

                    });

                    context.AddSource($"{rpc_container_type.Name}_{nameof(RpcApi)}.g.cs", SourceText.From(source_code, GenConstants.Encoding));
                }
            }
            catch (Exception ex)
            {
                throw new Exception(ex.ToString().Replace("\r\n", " ").Replace("\n", " "));
            }
        });

        #endregion

        #region DataStash

        var data_stash_types = context.SyntaxProvider.ForAttributeWithMetadataName(
            typeof(AutoDataStashAttribute).FullName ?? throw null!,
            (node, _) => true,
            (context, _) => (type: (INamedTypeSymbol)context.TargetSymbol, auto_gen_attrib: context.Attributes.Single(a => a.AttributeClass!.Name == nameof(AutoDataStashAttribute)))
        );
        context.RegisterSourceOutput(data_stash_types, (context, gen_item) =>
        {
            try
            {
                var (data_stash_type, auto_gen_attrib) = gen_item;
                if (data_stash_type.BaseType is not { } data_stash_base_type || data_stash_base_type.Name != nameof(DataStash<,>) || data_stash_base_type.TypeArguments.Length != 2)
                {
                    data_stash_type.Report(context, new()
                    {
                        Id = "DataStash",
                        Title = "Invalid base type for DataStash",
                        Message = $"DataStash type '{data_stash_type.Name}' needs to inherit from DataStash<,>",
                    });
                    return;
                }
                if (!data_stash_type.ValidateAsPartialClass(context, "DataStash"))
                    return;
                if (data_stash_type.ContainingType is not null)
                {
                    data_stash_type.Report(context, new()
                    {
                        Id = "DataStash",
                        Title = "Unsupported type declaration for data stash",
                        Message = $"DataStash type '{data_stash_type.Name}' isn't expected to be nested",
                    });
                    return;
                }

                var namespace_name = data_stash_type.ContainingNamespace.IsGlobalNamespace ? null : data_stash_type.ContainingNamespace.ToDisplayString();
                var typed_content_type = data_stash_base_type.TypeArguments.Skip(1).Single();
                if (!SymbolEqualityComparer.Default.Equals(typed_content_type.ContainingType, data_stash_type))
                {
                    typed_content_type.Report(context, new()
                    {
                        Id = "DataStash",
                        Title = "Invalid declaration of DataStash typed content type",
                        Message = $"DataStash content type '{typed_content_type.ToDisplayString()}' should be declared nested in its DataStash type '{data_stash_type.ToDisplayString()}'",
                    });
                    return;
                }

                var file_blocks = new Dictionary<String, DataStash.BlockInfo>();
                var closable_typed_models = new Dictionary<String, (INamedTypeSymbol key_type, INamedTypeSymbol model_type)>();
                var typed_content_current_version = default(Int32?);
                var typed_content_old_versions = new Dictionary<Int32, (INamedTypeSymbol model_type, Int32 model_version)[]>();
                var defined_upgrade_paths = new List<(INamedTypeSymbol model_type, INamedTypeSymbol old_file_data_type, INamedTypeSymbol old_parent_model_type)>();
                {
                    var core_implemented = false;
                    foreach (var impl_type in typed_content_type.Interfaces)
                    {
                        Boolean ValidateArgCount(Int32 expected_count)
                        {
                            if (impl_type.TypeArguments.Length == expected_count)
                                return true;

                            typed_content_type.Report(context, new()
                            {
                                Id = "DataStash",
                                Title = "Unexpected number of type arguments for interface",
                                Message = $"Typed content type '{typed_content_type.Name}' implements interface '{impl_type.Name}' with unexpected number of type arguments ({impl_type.TypeArguments.Length} instead of {expected_count})",
                            });
                            return false;
                        }

                        switch (impl_type.Name)
                        {
                            case nameof(DataStash<,>.ITypedContent<,>):
                                if (core_implemented)
                                {
                                    typed_content_type.Report(context, new()
                                    {
                                        Id = "DataStash",
                                        Title = "Multiple core interface implementations for typed content",
                                        Message = $"Typed content type '{typed_content_type.Name}' implements core interface '{impl_type.Name}' multiple times",
                                    });
                                }
                                if (!ValidateArgCount(2))
                                    return;
                                core_implemented = true;
                                break;
                            case nameof(DataStash<,>.ITypedContentWithRootBlock<,,>):
                            {
                                if (!ValidateArgCount(3))
                                    continue;
                                var network_data_type = (INamedTypeSymbol)impl_type.TypeArguments[0];
                                var file_data_type = (INamedTypeSymbol)impl_type.TypeArguments[1];
                                var model_type = (INamedTypeSymbol)impl_type.TypeArguments[2];
                                file_blocks.Add(model_type.Name, new(context, network_data_type, file_data_type, model_type, parent_model_type: null));
                                break;
                            }
                            case nameof(DataStash<,>.ITypedContentWithChildBlock<,,,>):
                            {
                                if (!ValidateArgCount(4))
                                    continue;
                                var network_data_type = (INamedTypeSymbol)impl_type.TypeArguments[0];
                                var file_data_type = (INamedTypeSymbol)impl_type.TypeArguments[1];
                                var parent_model_type = (INamedTypeSymbol)impl_type.TypeArguments[2];
                                var model_type = (INamedTypeSymbol)impl_type.TypeArguments[3];
                                file_blocks.Add(model_type.Name, new(context, network_data_type, file_data_type, model_type, parent_model_type));
                                break;
                            }
                            case nameof(DataStash<,>.ITypedContentWithCloseableBlock<,>):
                            {
                                if (!ValidateArgCount(2))
                                    continue;
                                var key_type = (INamedTypeSymbol)impl_type.TypeArguments[0];
                                var model_type = (INamedTypeSymbol)impl_type.TypeArguments[1];
                                closable_typed_models.Add(model_type.Name, (key_type, model_type));
                                break;
                            }
                            case nameof(DataStash<,>.ITypedContentWithBlockUpgradePath<,,>):
                            {
                                if (!ValidateArgCount(3))
                                    continue;
                                var model_type = (INamedTypeSymbol)impl_type.TypeArguments[0];
                                var old_file_data_type = (INamedTypeSymbol)impl_type.TypeArguments[1];
                                var old_parent_model_type = (INamedTypeSymbol)impl_type.TypeArguments[2];
                                defined_upgrade_paths.Add((model_type, old_file_data_type, old_parent_model_type));
                                break;
                            }
                            default:
                                typed_content_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Unexpected interface implemented by typed content",
                                    Message = $"Typed content type '{typed_content_type.Name}' implements unexpected interface '{impl_type.Name}'",
                                    Severity = DiagnosticSeverity.Warning,
                                });
                                break;
                        }

                    }
                }
                foreach (var attrib in typed_content_type.GetAttributes())
                {
                    var args = attrib.NamedArguments.ToDictionary(kv => kv.Key, kv => kv.Value);
                    switch (attrib.AttributeClass!.Name)
                    {
                        case nameof(DataStash<,>.TypedContentAttribute):
                        {
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedContentAttribute.Version), out var current_version_const))
                            {
                                data_stash_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing Version argument on [TypedContent] attribute",
                                    Message = $"Typed content type '{typed_content_type.Name}' has a [TypedContent] attribute without a Version argument",
                                });
                                continue;
                            }
                            typed_content_current_version = (Int32)current_version_const.Value!;
                            break;
                        }
                        case nameof(DataStash<,>.TypedContentOldVersionAttribute):
                        {
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedContentOldVersionAttribute.Version), out var old_version_const))
                            {
                                data_stash_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing Version argument on [TypedContentOldVersion] attribute",
                                    Message = $"Typed content type '{typed_content_type.Name}' has a [TypedContentOldVersion] attribute without a Version argument",
                                });
                                continue;
                            }
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedContentOldVersionAttribute.ExpectedModelTypes), out var expected_model_types_const))
                            {
                                data_stash_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing ExpectedModelTypes argument on [TypedContentOldVersion] attribute",
                                    Message = $"Typed content type '{typed_content_type.Name}' has a [TypedContentOldVersion] attribute without an ExpectedModelTypes argument",
                                });
                                continue;
                            }
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedContentOldVersionAttribute.ExpectedModelVersions), out var expected_model_versions_const))
                            {
                                data_stash_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing ExpectedModelVersions argument on [TypedContentOldVersion] attribute",
                                    Message = $"Typed content type '{typed_content_type.Name}' has a [TypedContentOldVersion] attribute without an ExpectedModelVersions argument",
                                });
                                continue;
                            }
                            var old_version = (Int32)old_version_const.Value!;
                            var expected_model_types = expected_model_types_const.Values.ToArray(c => (INamedTypeSymbol?)c.Value ?? throw null!);
                            var expected_model_versions = expected_model_versions_const.Values.ToArray(c => (Int32)c.Value!);
                            if (expected_model_types.Length != expected_model_versions.Length)
                            {
                                data_stash_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Mismatched ExpectedModelTypes and ExpectedModelVersions lengths on [TypedContentOldVersion] attribute",
                                    Message = $"Typed content type '{typed_content_type.Name}' has a [TypedContentOldVersion] attribute with mismatched lengths for ExpectedModelTypes ({expected_model_types.Length}) and ExpectedModelVersions ({expected_model_versions.Length})",
                                });
                                continue;
                            }
                            typed_content_old_versions.Add(old_version, expected_model_types.Zip(expected_model_versions, (model_type, model_version) => (model_type, model_version)).ToArray());
                            break;
                        }
                    }
                }
                if (typed_content_current_version is null)
                {
                    data_stash_type.Report(context, new()
                    {
                        Id = "DataStash",
                        Title = "Missing [TypedContent] attribute on typed content type",
                        Message = $"Typed content type '{typed_content_type.ToDisplayString()}' should have a [TypedContent] attribute with a current version number",
                    });
                    return;
                }
                foreach (var block_info in file_blocks.Values)
                {
                    if (!block_info.ModelType.ValidateAsPartialClass(context, "DataStash"))
                        return;
                    if (!SymbolEqualityComparer.Default.Equals(block_info.ModelType.ContainingType, typed_content_type))
                    {
                        block_info.ModelType.Report(context, new()
                        {
                            Id = "DataStash",
                            Title = "Invalid declaration of DataStash typed content type",
                            Message = $"DataStash content model type '{block_info.ModelType.ToDisplayString()}' should be declared nested in its DataStash typed content type '{typed_content_type.ToDisplayString()}'",
                        });
                        return;
                    }
                    if (!block_info.FileDataType.GetAttributes().Any(attrib => attrib.AttributeClass?.Name == nameof(VersionedDataAttribute)))
                    {
                        block_info.FileDataType.Report(context, new()
                        {
                            Id = "DataStash",
                            Title = "Missing [VersionedData] attribute on file data type",
                            Message = $"File data type '{block_info.FileDataType.ToDisplayString()}' should have a [VersionedData] attribute",
                            Severity = DiagnosticSeverity.Warning,
                        });
                    }
                    foreach (var old_version in block_info.OldVersions.Keys)
                    {
                        if (typed_content_old_versions.Values.Any(a => a.Any(v => SymbolEqualityComparer.Default.Equals(v.model_type, block_info.ModelType) && v.model_version == old_version)))
                            continue;
                        block_info.ModelType.Report(context, new()
                        {
                            Id = "DataStash",
                            Title = "Unused old model version",
                            Message = $"Model type '{block_info.ModelType.ToDisplayString()}' has an old version {old_version} that is not referenced in any [TypedContentOldVersion] attribute on the typed content type '{typed_content_type.ToDisplayString()}'",
                            Severity = DiagnosticSeverity.Warning,
                        });
                    }
                    var upgrade_paths = defined_upgrade_paths.Where(p => SymbolEqualityComparer.Default.Equals(p.model_type, block_info.ModelType)).ToList();
                    var upgradable_file_data_type_names = upgrade_paths.Select(p => p.old_file_data_type.Name).ToHashSet();
                    var defined_file_data_type_names = block_info.OldVersions.Values.Select(v => v.OldFileDataType.Name).ToHashSet();
                    foreach (var file_data_type_name in upgradable_file_data_type_names)
                    {
                        if (defined_file_data_type_names.Contains(file_data_type_name))
                            continue;
                        block_info.ModelType.Report(context, new()
                        {
                            Id = "DataStash",
                            Title = "Upgrade path defined for non-existent old version",
                            Message = $"Model type '{block_info.ModelType.ToDisplayString()}' has an upgrade path defined for old file data type '{file_data_type_name}', but no [TypedModelOldVersion] attribute exists for that file data type in the typed content type '{typed_content_type.ToDisplayString()}'",
                            Severity = DiagnosticSeverity.Warning,
                        });
                    }
                    foreach (var file_data_type_name in defined_file_data_type_names)
                    {
                        if (upgradable_file_data_type_names.Contains(file_data_type_name))
                            continue;
                        block_info.ModelType.Report(context, new()
                        {
                            Id = "DataStash",
                            Title = "Old version defined without upgrade path",
                            Message = $"Model type '{block_info.ModelType.ToDisplayString()}' has an old version defined for file data type '{file_data_type_name}', but no upgrade path is defined for that file data type in the typed content type '{typed_content_type.ToDisplayString()}'",
                        });
                    }
                    //TODO Also ensure parent model types are equal between upgrade path and old version definition?
                }
                var all_parent_model_names = file_blocks.Values
                    .Select(b => b.ParentModelType)
                    .OfType<INamedTypeSymbol>()
                    .Select(t => t.Name)
                    .ToHashSet();

                var source_code = CodeSourceGenerator.Gen(gen =>
                {
                    gen += $"using System;";
                    gen += $"using System.IO;";
                    gen += $"using System.Linq;";
                    gen += $"using System.Threading;";
                    gen += $"using System.Threading.Tasks;";
                    gen += $"using System.Collections.Generic;";
                    gen += $"using System.Diagnostics.CodeAnalysis;";
                    gen += $"";
                    gen += $"using SunSharpUtils;";
                    gen += $"using SunSharpUtils.Ext.Bin;";
                    gen += $"using SunSharpUtils.Ext.Linq;";
                    gen += $"";

                    if (namespace_name is { })
                    {
                        gen += $"namespace {namespace_name};";
                        gen += $"";
                    }

                    gen += $"#nullable enable";
                    gen += $"";

                    #region EBlockKind

                    void GenBlockKindEnum(String suffix, IEnumerable<INamedTypeSymbol> model_types)
                    {
                        gen += $"file enum EBlockKind{suffix} : Byte";
                        gen.AddBlock(gen =>
                        {
                            gen += $"Invalid = 0,";
                            foreach (var model_type in model_types)
                                gen += $"{model_type.Name},";
                        });
                        gen += $"";
                    }

                    GenBlockKindEnum(suffix: "", file_blocks.Values.Select(b => b.ModelType));

                    foreach (var kv in typed_content_old_versions)
                    {
                        var old_version = kv.Key;
                        var models = kv.Value;
                        GenBlockKindEnum(suffix: $"_v{old_version}", models.Select(b => b.model_type));
                    }

                    #endregion

                    gen += $"{data_stash_type.DeclaredAccessibility.ConvertToGenStr()} partial class {data_stash_type.Name}";
                    gen.AddBlock(gen =>
                    {
                        gen += $"";

                        gen += $"protected override Int32 CurrentTypedContentVersion => {typed_content_current_version.Value};";
                        gen += $"protected override Int32 PreVersioningTypedContentVersion => {typed_content_old_versions.Keys.DefaultIfEmpty(typed_content_current_version.Value).Min()};";
                        gen += $"";

                        #region Network methods

                        foreach (var block_info in file_blocks.Values)
                        {
                            var network_data_type = block_info.NetworkDataType;
                            var model_type = block_info.ModelType;
                            var parent_model_type = block_info.ParentModelType;

                            gen += $"public {model_type.ToDisplayString()} Add{model_type.Name}({network_data_type.ToDisplayString()} network_data)";
                            gen.AddBlock(gen =>
                            {
                                if (parent_model_type is not null)
                                {
                                    var parent_can_be_null = parent_model_type.NullableAnnotation.HasFlag(NullableAnnotation.Annotated);
                                    gen += $"var parent = this.PendingCollectOne<{parent_model_type.ToDisplayString()}>($\"Looking for parent from network data {{network_data}}\", (content, [MaybeNullWhen(false)] out result) => content.TryGetParent(network_data, out result){(parent_can_be_null ? ", on_not_found: () => null" : null)});";
                                    if (parent_can_be_null)
                                    {
                                        gen += $"if (parent is {{ }})";
                                        gen.AddBlock(gen =>
                                        {
                                            gen += $"var location = parent.CommonInfo.Location;";
                                            GenInvokeAddNewBlock(gen, has_parent: true, can_have_parent: true);
                                        });
                                        gen += $"else";
                                        gen.AddBlock(gen =>
                                        {
                                            gen += $"return this.UseNewWriteLocation(location =>";
                                            gen.AddBlock(gen => GenInvokeAddNewBlock(gen, has_parent: false, can_have_parent: true), "{", "});");
                                        });
                                    }
                                    else
                                    {
                                        gen += $"var location = parent.CommonInfo.Location;";
                                        GenInvokeAddNewBlock(gen, has_parent: true, can_have_parent: true);
                                    }
                                }
                                else
                                {
                                    gen += $"return this.UseNewWriteLocation(location =>";
                                    gen.AddBlock(gen => GenInvokeAddNewBlock(gen, has_parent: false, can_have_parent: false), "{", "});");
                                }

                                void GenInvokeAddNewBlock(CodeSourceGenerator gen, Boolean has_parent, Boolean can_have_parent)
                                {
                                    gen += $"return location.AddNewBlock(";
                                    gen.AddTab(gen =>
                                    {
                                        var hold_open = closable_typed_models.ContainsKey(model_type.Name);
                                        gen.AddLine(gen =>
                                        {
                                            gen *= "hold_open: ";
                                            gen *= hold_open.ToString().ToLower();
                                            gen *= ", EBlockKind.";
                                            gen *= model_type.Name;
                                            gen *= ", add_parent_ref: ";
                                            gen *= has_parent.ToString().ToLower();
                                            gen *= ", ";
                                            gen *= typed_content_type.Name;
                                            gen *= ".ParseNetworkPacket(this, network_data),";
                                        });
                                        gen.AddLine(gen =>
                                        {
                                            gen *= "(content, common_info, file_data) => content.ReadBlock(common_info, ";
                                            if (can_have_parent)
                                            {
                                                gen *= "parent";
                                                if (!has_parent)
                                                    gen *= ": null";
                                                gen *= ", ";
                                            }
                                            gen *= "file_data, is_new: true)";
                                        });
                                    });
                                    gen += $");";
                                }
                            });
                            gen += $"";
                        }

                        foreach (var (key_type, model_type) in closable_typed_models.Values)
                        {
                            gen += $"public async Task Close{model_type.Name}({key_type.ToDisplayString()} key, CancellationToken cancel_token)";
                            gen.AddBlock(gen =>
                            {
                                gen += $"var model = this.PendingCollectOne<{model_type.ToDisplayString()}>($\"Searching model {model_type.Name}[{{key}}] for closing\", (content, [MaybeNullWhen(false)] out result) => content.TryGetModelByKey(key, out result));";
                                gen += $"if (!model.IsOpen)";
                                gen.AddBlock(gen =>
                                {
                                    gen += $"Prompt.Notify($\"{{this}}: Model {{model}} is already closed\");";
                                    gen += $"return;";
                                });
                                gen += $"model.CommonInfo.Location.CloseBlock();";
                                gen += $"model.IsOpen = false;";
                                gen += $"await model.CloseContents(cancel_token);";
                            });
                            gen += $"";
                        }

                        foreach (var (key_type, model_type) in closable_typed_models.Values)
                        {
                            gen += $"public {key_type.ToDisplayString()}[] SyncAllOpen{model_type.Name}({key_type.ToDisplayString()}[] producer_side_keys)";
                            gen.AddBlock(gen =>
                            {
                                gen.AddLine(gen =>
                                {
                                    gen *= "var locally_open = this.PendingCollectAndOrganize<";
                                    gen *= key_type.ToDisplayString();
                                    gen *= ", ";
                                    gen *= model_type.ToDisplayString();
                                    gen *= ">((content, [MaybeNullWhen(false)] out result) => content.CollectAllOpenModels(out result), ";
                                    gen *= typed_content_type.ToDisplayString();
                                    gen *= ".GetModelKey);";
                                });
                                gen += $"";
                                gen += $"// Don't force close recently created models";
                                gen += $"var max_force_close_record_time = DateTime.UtcNow.AddMinutes(-10);";
                                gen += $"foreach (var key in locally_open.Keys.Except(producer_side_keys).ToArray())";
                                gen.AddBlock(gen =>
                                {
                                    gen += $"var (file_id, model) = locally_open[key];";
                                    gen += $"if (model.CommonInfo.RecordTimeUtc > max_force_close_record_time)";
                                    gen.AddTab(gen =>
                                    {
                                        gen += $"continue;";
                                    });
                                    gen += $"// Doesn't matter if the model could not be closed, this method is only eventually consistent";
                                    gen += $"file_id.TryUsePendingContent(this, content =>";
                                    gen.AddBlock(gen =>
                                    {
                                        gen += $"if (content.TryGetModelByKey(key, out {model_type.ToDisplayString()}? model) && model.IsOpen)";
                                        gen.AddBlock(gen =>
                                        {
                                            gen += $"model.CommonInfo.Location.CloseBlock();";
                                            gen += $"model.IsOpen = false;";
                                            gen += $"Prompt.Notify($\"{{this}}: Force closed {{model}}, because producer does not recognize it\");";
                                        });
                                    }, "{", "});");
                                    gen += $"locally_open.Remove(key);";
                                });
                                gen += $"";
                                gen += $"return locally_open.Keys.ToArray();";
                            });
                            gen += $"";
                        }

                        #endregion

                        #region TypedContent

                        gen += $"public sealed partial class {typed_content_type.Name}";
                        gen.AddBlock(gen =>
                        {
                            gen += $"";

                            gen += $"public void ApplyBlock(VersionInfo version, CommonTypedModelInfo common_info, ApplyBlockContext apply_block_context, ReadContext read_context, List<ITypedCloseableModel>? closable_models)";
                            gen.AddBlock(gen =>
                            {
                                gen += $"switch (version.TypedContentVersion)";
                                gen.AddBlock(gen =>
                                {
                                    void GenVersionHandling(
                                        Int32 version, String block_kind_enum_name,
                                        IEnumerable<(Boolean need_upgrade, INamedTypeSymbol model_type, INamedTypeSymbol file_data_type, INamedTypeSymbol? parent_model_type)> model_list)
                                    {
                                        gen += $"case {version}:";
                                        gen.AddBlock(gen =>
                                        {
                                            gen += $"var command = read_context.ReadCommand<{block_kind_enum_name}>();";
                                            gen += $"switch (command)";
                                            gen.AddBlock(gen =>
                                            {
                                                foreach (var (need_upgrade, model_type, file_data_type, parent_model_type) in model_list)
                                                {
                                                    gen += $"case {block_kind_enum_name}.{model_type.Name}:";
                                                    gen.AddBlock(gen =>
                                                    {
                                                        if (parent_model_type is not null)
                                                        {
                                                            gen += $"var parent_location = read_context.ReadParentLocation();";
                                                            gen += $"if (!this.TryGetModelByLocation(parent_location, out {parent_model_type.Name}? parent))";
                                                            gen.AddTab(gen =>
                                                            {
                                                                gen += $"throw new InvalidOperationException($\"{{read_context.Description}}: Parent {parent_model_type.Name} not found at {{parent_location}} when reading child {model_type.Name} at {{common_info.Location}}\");";
                                                            });
                                                        }
                                                        gen += $"var file_data = read_context.ReadFileData<{file_data_type.ToDisplayString()}>();";
                                                        gen.AddLine(gen =>
                                                        {
                                                            if (closable_typed_models.ContainsKey(model_type.Name))
                                                                gen *= "var model = ";
                                                            gen *= "this.ReadBlock";
                                                            if (need_upgrade)
                                                                gen *= "OldVersion";
                                                            gen *= "(";
                                                            if (need_upgrade)
                                                                gen *= "apply_block_context, ";
                                                            gen *= "common_info, ";
                                                            if (parent_model_type is not null)
                                                                gen *= "parent, ";
                                                            gen *= "file_data";
                                                            if (!need_upgrade)
                                                                gen *= ", is_new: false";
                                                            gen *= ");";
                                                        });
                                                        if (closable_typed_models.ContainsKey(model_type.Name))
                                                            gen += $"closable_models?.Add(model);";
                                                        gen += $"break;";
                                                    });
                                                }
                                                gen += $"default:";
                                                gen.AddTab(gen =>
                                                {
                                                    gen += $"throw new InvalidDataException($\"{{read_context.Description}}: Invalid block kind for content version {version}: {{command}}\");";
                                                });
                                            });
                                            gen += $"break;";
                                        });
                                    }

                                    GenVersionHandling(typed_content_current_version.Value, "EBlockKind", file_blocks.Values.Select(b => (false, b.ModelType, b.FileDataType, b.ParentModelType)));

                                    foreach (var kv in typed_content_old_versions.OrderByDescending(kv => kv.Key))
                                    {
                                        var old_content_version = kv.Key;
                                        var old_model_list = kv.Value;
                                        var need_upgrade = old_model_list.ToDictionary(t => t.model_type.Name, t => t.model_version != file_blocks[t.model_type.Name].ModelVersion);

                                        GenVersionHandling(old_content_version, $"EBlockKind_v{old_content_version}", old_model_list.Select(t =>
                                        {
                                            var (model_type, model_version) = t;
                                            var block_info = file_blocks[model_type.Name];
                                            var need_upgrade = model_version != block_info.ModelVersion;
                                            var file_data_type = need_upgrade ? block_info.OldVersions[model_version].OldFileDataType : block_info.FileDataType;
                                            var parent_model_type = need_upgrade ? block_info.OldVersions[model_version].OldParentModelType : block_info.ParentModelType;
                                            return (need_upgrade, model_type, file_data_type, parent_model_type);
                                        }));
                                    }

                                    gen += $"default:";
                                    gen.AddTab(gen =>
                                    {
                                        gen += $"throw new InvalidDataException($\"{{read_context.Description}}: Invalid content version: {{version.TypedContentVersion}}\");";
                                    });
                                });

                            });
                            gen += $"";

                            gen += $"public void CloseModel(BlockLocation location)";
                            gen.AddBlock(gen =>
                            {
                                foreach (var model_name in closable_typed_models.Keys)
                                {
                                    gen += $"if (this.TryGetModelByLocation(location, out {model_name}? model_{model_name}))";
                                    gen.AddBlock(gen =>
                                    {
                                        gen += $"model_{model_name}.IsOpen = false;";
                                        gen += $"return;";
                                    });
                                }
                                gen += $"throw new InvalidOperationException($\"No closable model found at {{location}}\");";
                            });
                            gen += $"";

                            gen += $"public void LogSealHeldByBlocks(String file_group_description, BlockLocation[] block_locations)";
                            gen.AddBlock(gen =>
                            {
                                gen += $"var old_model_list = block_locations.ToArray(GetModelByLocation);";
                                gen += $"Prompt.Notify($\"{{old_model_list.Length}} old_model_list are preventing sealing of {{file_group_description}}: {{old_model_list.JoinToString(\"; \")}}\");";
                                gen += $"";
                                gen += $"Object GetModelByLocation(BlockLocation location)";
                                gen.AddBlock(gen =>
                                {
                                    foreach (var model_name in closable_typed_models.Keys)
                                    {
                                        gen += $"if (this.TryGetModelByLocation(location, out {model_name}? model_{model_name}))";
                                        gen.AddTab(gen =>
                                        {
                                            gen += $"return model_{model_name};";
                                        });
                                    }
                                    gen += $"throw new InvalidOperationException($\"No closable model found at {{location}}\");";
                                });
                            });
                            gen += $"";

                            gen += $"public void Resave(ResaveContext context) => this.Resave(new TypedResaveContext(context, DateTime.MinValue));";
                            gen += $"";

                            foreach (var block_info in file_blocks.Values)
                            {
                                var model_type = block_info.ModelType;
                                var parent_model_type = block_info.ParentModelType;

                                gen.AddLine(gen =>
                                {
                                    gen *= "public sealed partial ";
                                    if (model_type.IsRecord)
                                        gen *= "record ";
                                    gen *= "class ";
                                    gen *= model_type.Name;
                                });
                                gen.AddBlock(gen =>
                                {
                                    gen += $"public required CommonTypedModelInfo CommonInfo {{ get; init; }}";
                                    if (parent_model_type is not null)
                                        gen += $"public required {parent_model_type.ToDisplayString()} Parent {{ get; init; }}";
                                    if (closable_typed_models.ContainsKey(model_type.Name))
                                        gen += $"public Boolean IsOpen {{ get; set; }} = true;";
                                });
                                gen += $"";
                            }

                        });
                        gen += $"";

                        #endregion

                        #region ResaveContext

                        String ResaveContextClassName(String? container_model_name)
                        {
                            var res = "TypedResaveContext";
                            if (container_model_name is not null)
                                res += $"_{container_model_name}";
                            return res;
                        }

                        foreach (var container_model_name in all_parent_model_names.Prepend(null))
                        {
                            gen += $"public sealed class {ResaveContextClassName(container_model_name)}(ResaveContext context, DateTime last_record_time_utc)";
                            gen.AddBlock(gen =>
                            {
                                gen += $"private readonly ResaveContext context = context;";
                                gen += $"public DateTime last_record_time_utc = last_record_time_utc;";
                                gen += $"";

                                foreach (var block_info in file_blocks.Values)
                                {
                                    var model_type = block_info.ModelType;
                                    var parent_model_type = block_info.ParentModelType;

                                    Boolean ShouldGenerate()
                                    {
                                        if (parent_model_type?.Name == container_model_name)
                                            return true;
                                        if (container_model_name is null && parent_model_type!.NullableAnnotation.HasFlag(NullableAnnotation.Annotated))
                                            return true;
                                        return false;
                                    }
                                    if (!ShouldGenerate())
                                        continue;

                                    gen.AddLine(gen =>
                                    {
                                        gen *= "public void AddBlock(";
                                        gen *= model_type.ToDisplayString();
                                        gen *= " model";
                                        if (all_parent_model_names.Contains(model_type.Name))
                                        {
                                            gen *= ", Action<";
                                            gen *= ResaveContextClassName(model_type.Name);
                                            gen *= "> resave_children";
                                        }
                                        gen *= ")";
                                    });
                                    gen.AddBlock(gen =>
                                    {
                                        gen += $"if (model.CommonInfo.RecordTimeUtc < this.last_record_time_utc)";
                                        gen.AddTab(gen =>
                                        {
                                            gen += $"throw new InvalidOperationException($\"{data_stash_type.Name}.{ResaveContextClassName(container_model_name)}: Cannot write {model_type.Name} block with record time {{model.CommonInfo.RecordTimeUtc}} before last written record time {{this.last_record_time_utc}}\");";
                                        });
                                        gen += $"this.last_record_time_utc = model.CommonInfo.RecordTimeUtc;";
                                        gen.AddLine(gen =>
                                        {
                                            gen *= "this.context.WriteBlock(model.CommonInfo, EBlockKind.";
                                            gen *= model_type.Name;
                                            gen *= ", ";
                                            if (parent_model_type is { })
                                                gen *= "model.Parent?.CommonInfo.Location, ";
                                            else
                                                gen *= "parent_location: null, ";
                                            gen *= "model.ConvertToFileData());";
                                        });
                                        if (all_parent_model_names.Contains(model_type.Name))
                                            gen += $"resave_children.Invoke(new {ResaveContextClassName(model_type.Name)}(this.context, this.last_record_time_utc));";
                                    });
                                    gen += $"";

                                }

                            });
                            gen += $"";
                        }

                        #endregion

                    });

                });
                context.AddSource($"{data_stash_type.Name}.g.cs", SourceText.From(source_code, GenConstants.Encoding));
            }
            catch (Exception ex)
            {
                throw new Exception(ex.ToString().Replace("\r\n", " ").Replace("\n", " "));
            }
        });

        #endregion

    }

    private static class RpcApi
    {

        public readonly struct NameAndType
        {
            public required String Name { get; init; }
            public required String Type { get; init; }
        }

        public sealed class Method
        {
            public required String Name { get; init; }
            public required String Accessibility { get; init; }
            public required Boolean? IgnoreErrorsWhenServerNotPingable { get; init; }
            public required String ConnectExtraArgsCtor { get; init; }
            public required NameAndType[] ClientArgs { get; init; }
            public required String? ServerReturnType { get; init; }
            public required MethodLongevity Longevity { get; init; }
        }

        public abstract class MethodLongevity;

        public sealed class MethodLongevityOneOff : MethodLongevity;

        public sealed class MethodLongevityStreamed : MethodLongevity
        {
            public required Boolean IsDeferred { get; init; }
            public required String? ClientReturnType { get; init; }
            public required StreamedProtocol Protocol { get; init; }
        }

        public abstract class StreamedProtocol;

        public sealed class StreamedProtocolNested : StreamedProtocol
        {
            public required String SubContainerTypeName { get; init; }
            public Boolean ServerPostLoopAct { get; init; }
        }

        public sealed class StreamedProtocolSplitChannels : StreamedProtocol
        {
            public required String? StC_ItemTypeName { get; init; }
            public required Boolean StC_PersistentSource { get; init; }
            public required String? CtS_ItemTypeName { get; init; }
            public required Boolean CtS_PersistentSource { get; init; }

            public ServerActRetValuesConfig ServerActRetValues => new()
            {
                PersistentSource = this.StC_PersistentSource,
                HandlerActForStC = this.StC_ItemTypeName is not null && !this.StC_PersistentSource,
                HandlerActForCtS = this.CtS_ItemTypeName is not null,
            };

            public ClientCallInputValuesConfig ClientCallInputValues => new()
            {
                PersistentSource = this.CtS_PersistentSource,
                HandlerActForStC = this.StC_ItemTypeName is not null,
                HandlerActForCtS = this.CtS_ItemTypeName is not null && !this.CtS_PersistentSource,
            };

            public readonly struct ServerActRetValuesConfig
            {
                public required Boolean PersistentSource { get; init; }
                public required Boolean HandlerActForStC { get; init; }
                public required Boolean HandlerActForCtS { get; init; }
                public Boolean HandlerAct => this.HandlerActForStC || this.HandlerActForCtS;
            }

            public readonly struct ClientCallInputValuesConfig
            {
                public required Boolean PersistentSource { get; init; }
                public required Boolean HandlerActForStC { get; init; }
                public required Boolean HandlerActForCtS { get; init; }
                public Boolean HandlerAct => this.HandlerActForStC || this.HandlerActForCtS;
            }

        }

    }

    private static class DataStash
    {

        public readonly struct BlockInfo
        {
            public INamedTypeSymbol NetworkDataType { get; }
            public INamedTypeSymbol FileDataType { get; }
            public INamedTypeSymbol ModelType { get; }
            public INamedTypeSymbol? ParentModelType { get; }
            public Int32 ModelVersion { get; }
            public Dictionary<Int32, ModelOldVersionInfo> OldVersions { get; }

            public BlockInfo(SourceProductionContext context, INamedTypeSymbol network_data_type, INamedTypeSymbol file_data_type, INamedTypeSymbol model_type, INamedTypeSymbol? parent_model_type)
            {
                this.NetworkDataType = network_data_type;
                this.FileDataType = file_data_type;
                this.ModelType = model_type;
                this.ParentModelType = parent_model_type;

                var model_version = default(Int32?);
                var old_versions = new Dictionary<Int32, ModelOldVersionInfo>();
                var seen_file_data_types = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default)
                {
                    file_data_type
                };
                foreach (var attrib in model_type.GetAttributes())
                {
                    var args = attrib.NamedArguments.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                    switch (attrib.AttributeClass!.Name)
                    {
                        case nameof(DataStash<,>.TypedModelAttribute):
                        {
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedModelAttribute.Version), out var model_version_const))
                            {
                                model_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing ModelVersion argument in [TypedModel] attribute",
                                    Message = $"Model type '{model_type}' has a [TypedModel] attribute without a ModelVersion argument",
                                });
                                continue;
                            }
                            model_version = (Int32)model_version_const.Value!;
                            break;
                        }
                        case nameof(DataStash<,>.TypedModelOldVersionAttribute):
                        {
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedModelOldVersionAttribute.Version), out var old_version_const))
                            {
                                model_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing Version argument in [TypedModelOldVersion] attribute",
                                    Message = $"Model type '{model_type.ToDisplayString()}' has a [TypedModelOldVersion] attribute without a Version argument",
                                });
                                continue;
                            }
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedModelOldVersionAttribute.OldFileDataType), out var old_file_data_type_const))
                            {
                                model_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing OldFileDataType argument in [TypedModelOldVersion] attribute",
                                    Message = $"Model type '{model_type.ToDisplayString()}' has a [TypedModelOldVersion] attribute without an OldFileDataType argument",
                                });
                                continue;
                            }
                            if (!args.TryGetValue(nameof(DataStash<,>.TypedModelOldVersionAttribute.OldParentModel), out var old_parent_model_type_const))
                            {
                                model_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Missing OldParentModelType argument in [TypedModelOldVersion] attribute",
                                    Message = $"Model type '{model_type.ToDisplayString()}' has a [TypedModelOldVersion] attribute without an OldParentModelType argument",
                                });
                                continue;
                            }
                            var old_version = (Int32)old_version_const.Value!;
                            var old_file_data_type = (INamedTypeSymbol?)old_file_data_type_const.Value ?? throw new InvalidOperationException("OldFileDataType is null");
                            var old_parent_model_type = (INamedTypeSymbol?)old_parent_model_type_const.Value ?? throw new InvalidOperationException("OldParentModelType is null");
                            if (!seen_file_data_types.Add(old_file_data_type))
                            {
                                model_type.Report(context, new()
                                {
                                    Id = "DataStash",
                                    Title = "Duplicate OldFileDataType in [TypedModelOldVersion] attributes",
                                    Message = $"Model type '{model_type.ToDisplayString()}' has [TypedModelOldVersion] attributes with non-unique OldFileDataType '{old_file_data_type.ToDisplayString()}'",
                                    Severity = DiagnosticSeverity.Warning
                                });
                            }
                            old_versions.Add(old_version, new()
                            {
                                Version = old_version,
                                OldFileDataType = old_file_data_type,
                                OldParentModelType = old_parent_model_type,
                            });
                            break;
                        }
                    }
                }

                if (model_version is null)
                {
                    model_version = 1;
                    model_type.Report(context, new()
                    {
                        Id = "DataStash",
                        Title = "Missing [ModelVersion] attribute on model type",
                        Message = $"Model type '{model_type.ToDisplayString()}' should have a [ModelVersion] attribute, defaulting to version 1",
                        Severity = DiagnosticSeverity.Warning,
                    });
                }
                this.ModelVersion = model_version.Value;
                this.OldVersions = old_versions;
            }

        }

        public readonly struct ModelOldVersionInfo
        {
            public required Int32 Version { get; init; }
            public required INamedTypeSymbol OldFileDataType { get; init; }
            public required INamedTypeSymbol OldParentModelType { get; init; }
        }

    }

}

file static class SymbolExt
{

    public static void UseAttribArgs(this AttributeData attrib, Action<Dictionary<String, TypedConstant>> use)
    {
        var args = attrib.NamedArguments.ToDictionary(kv => kv.Key, kv => kv.Value);
        use.Invoke(args);
    }

    public static String ConvertToGenStr(this Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => "public",
        Accessibility.Internal => "internal",
        Accessibility.Private => "private",
        _ => throw new NotImplementedException($"Unexpected accessibility: {accessibility}")
    };

    public static Boolean ValidateAsPartialClass(this INamedTypeSymbol symbol, SourceProductionContext context, String err_id)
    {
        var is_valid = true;
        foreach (var syntax in symbol.DeclaringSyntaxReferences.Select(r => (TypeDeclarationSyntax)r.GetSyntax()))
        {
            var is_class = syntax is ClassDeclarationSyntax || syntax is RecordDeclarationSyntax rec && rec.ClassOrStructKeyword.IsKind(SyntaxKind.ClassKeyword);
            if (!is_class)
            {
                syntax.Report(context, new()
                {
                    Id = err_id,
                    Title = "Type must be a class",
                    Message = $"Type '{symbol.Name}' needs to be a class",
                });
                is_valid = false;
                continue;
            }
            if (!syntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                syntax.Report(context, new()
                {
                    Id = err_id,
                    Title = "Class must be partial",
                    Message = $"Class '{symbol.Name}' must be partial",
                });
                is_valid = false;
                continue;
            }
        }
        return is_valid;
    }

    public readonly struct ReportConfig()
    {
        public required String Id { get; init; }
        public required String Title { get; init; }
        public required FormattableString Message { get; init; }
        public DiagnosticSeverity Severity { get; init; } = DiagnosticSeverity.Error;
    }

    public static void Report(this SyntaxNode syntax, SourceProductionContext context, ReportConfig config)
    {
        context.ReportDiagnostic(Diagnostic.Create(new DiagnosticDescriptor(
            config.Id,
            config.Title,
            config.Message.Format,
            category: "CodeGenerator",
            config.Severity,
            isEnabledByDefault: true
        ), syntax.GetLocation(), config.Message.GetArguments()));
    }

    public static void Report(this ISymbol symbol, SourceProductionContext context, ReportConfig config)
    {
        foreach (var syntax_ref in symbol.DeclaringSyntaxReferences)
        {
            var syntax = syntax_ref.GetSyntax();
            syntax.Report(context, config);
        }
    }

}
