using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    private const string N13Library = "Lv6.Remark";
    private const string N13Views = "Lv6.Remark.Presentation.Views.";
    private const string N13Controls = "Lv6.Remark.Presentation.Controls.";
    private const string N13ViewModels = "Lv6.Remark.Presentation.ViewModels.";
    private const string N13Services = "Lv6.Remark.Presentation.Services.";
    private const string N13Window = N13Views + "BrowserWindow";
    private const string N13Session = N13Services + "ImageSessionService";
    private const string N13SessionInterface = N13Services + "IImageSessionService";
    private const string N13Avalonia = "Avalonia.Controls";
    private const string N13ItemsControl = "Avalonia.Controls.ItemsControl";
    private const string N13Setter = N13ItemsControl + "::set_ItemsSource(System.Collections.IEnumerable) -> Void";
    private const string N13ItemsProperty = N13ItemsControl + "::ItemsSourceProperty";
    private const string N13Selection = N13Session + "::get_Selection() -> " + N13Services + "BrowserSelection";
    private const string N13Refresh = "RefreshFolderAsync(String," + N13Services + "BrowserSortOrder,System.Threading.CancellationToken) -> System.Threading.Tasks.Task";

    private readonly record struct N13Diagnostic(string Type, string Member, string Target)
    {
        public override string ToString() => $"{Type}::{Member} | {Target}";
    }

    private readonly record struct N13DependencyKey(EntityHandle Member, string Type);
    private sealed record N13Hit(string Assembly, N13Diagnostic Diagnostic, string Location,
        N13Identity Identity, N13DependencyKey? Dependency = null);

    private static Dictionary<N13Identity, int> N13Whitelist(N13Names names)
    {
        var stringType = new N13Type(N13TypeKind.Primitive, Primitive: PrimitiveTypeCode.String);
        var voidType = new N13Type(N13TypeKind.Primitive, Primitive: PrimitiveTypeCode.Void);
        var int32 = new N13Type(N13TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32);
        var int64 = new N13Type(N13TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int64);
        var boolean = new N13Type(N13TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean);
        string runtimeAssembly = names.ReferencedAssembly("System.Runtime");
        var task = Runtime("System.Threading.Tasks.Task");
        var token = Runtime("System.Threading.CancellationToken", SignatureTypeKind.ValueType);
        var order = Local(N13Services + "BrowserSortOrder");
        var selection = Local(N13Services + "BrowserSelection");
        var refresh = Session("RefreshFolderAsync", task, stringType, order, token);
        var refreshCore = Session("RefreshFolderCoreAsync",
            Generic(Runtime("System.Threading.Tasks.Task`1"), Local(N13Services + "FolderRefreshOutcome", SignatureTypeKind.ValueType)),
            stringType, order, token, int64);
        var readCore = Method(N13Views + "BrowserFolderCoordinator", "ReadFolderCoreAsync",
            Generic(Runtime("System.Threading.Tasks.Task`1"), boolean), true,
            stringType, Local(N13Views + "FolderReadKind", SignatureTypeKind.ValueType), token);
        var clear = Session("ClearFolder", boolean);
        var select = Session("SelectInBrowser", voidType, stringType);
        var readSelection = Session("get_Selection", selection);
        var writeSelection = Session("set_Selection", voidType, selection);
        var items = new N13NamedType(names.ReferencedAssembly(N13Avalonia), N13ItemsControl);
        var setter = new N13MemberIdentity(items, "set_ItemsSource",
            Signature(voidType, true, [Runtime("System.Collections.IEnumerable")]));
        const string batchDialog = N13Views + "BatchConversionDialog";
        Dictionary<N13Identity, int> expected = new()
        {
            [new(Window("SetListingRows", voidType, new N13Type(N13TypeKind.Vector, Element: Local(N13ViewModels + "BrowserRow"))), setter)] = 1,
            [new(Method(batchDialog, ".ctor", voidType, true, Local(N13Services + "BatchConversionService"),
                Local(N13Services + "BatchConversionSettings"), int32, Generic(Runtime("System.Func`1"), stringType),
                Local(N13Views + "IBatchConversionDialogs"), token, Generic(Runtime("System.Collections.Generic.IReadOnlyList`1"), stringType)), setter)] = 1,
            [new(Method(batchDialog, "ApplyUnsuccessfulFilter", voidType, true), setter)] = 1,
            [new(Method(batchDialog, "Combo", Named(names.ReferencedAssembly(N13Avalonia), "Avalonia.Controls.ComboBox"), false,
                new N13Type(N13TypeKind.Vector, Element: stringType), int32, stringType), setter)] = 1,
            [new(Method(N13Views + "ExportTargetDialog", ".ctor", voidType, true, stringType), setter)] = 1,
            [new(Method(N13Controls + "DirectoryTree", ".ctor", voidType, true), setter)] = 1,

            [new(Session("RefreshFolderAsync", task, stringType, token), refresh)] = 1,
            [new(refresh, refreshCore)] = 1,
            [new(readCore, refreshCore)] = 1,
            [new(readCore, clear)] = 1,

            [new(refreshCore, readSelection)] = 1,
            [new(refreshCore, writeSelection)] = 1,
            [new(clear, readSelection)] = 1,
            [new(clear, writeSelection)] = 1,
            [new(select, readSelection)] = 2,
            [new(select, writeSelection)] = 1,

            [new(Window("ProjectListing", voidType), readSelection)] = 2,
            [new(Window("get_SelectedPath", stringType), readSelection)] = 1,
            [new(Window("SelectFollowingDeleted", voidType, stringType, int32, stringType), readSelection)] = 1,
            [new(Window("SchedulePostTransferSelection", voidType, stringType), readSelection)] = 1,
            [new(Window("SelectTransferredIfUnchanged", voidType, int64, selection, stringType), readSelection)] = 1,
        };
        // Avalonia emits the System.ComponentModel facade reference for this parameter.
        var services = Named(names.ReferencedAssembly("System.ComponentModel"), "System.IServiceProvider");
        foreach (string type in N13XamlBindingTypes)
            expected.Add(new(Method(type, "!XamlIlPopulate", voidType, false, services, Local(type)),
                new(items, "ItemsSourceProperty")), 2);
        return expected;

        static N13Type Named(string assembly, string name, SignatureTypeKind kind = SignatureTypeKind.Class) =>
            new(N13TypeKind.Named, Named: new(assembly, name), RawTypeKind: (byte)kind);
        N13Type Local(string name, SignatureTypeKind kind = SignatureTypeKind.Class) => Named(names.AssemblyIdentity, name, kind);
        N13Type Runtime(string name, SignatureTypeKind kind = SignatureTypeKind.Class) =>
            Named(runtimeAssembly, name, kind);
        static N13Type Generic(N13Type type, params N13Type[] arguments) => new(N13TypeKind.Generic, Element: type, Arguments: new([.. arguments]));
        static N13MethodSignature Signature(N13Type returns, bool instance, N13Type[] parameters) =>
            new(new SignatureHeader(SignatureKind.Method, SignatureCallingConvention.Default,
                instance ? SignatureAttributes.Instance : SignatureAttributes.None), 0, parameters.Length, returns, new([.. parameters]));
        N13MemberIdentity Method(string type, string name, N13Type returns, bool instance, params N13Type[] parameters) =>
            new(new(names.AssemblyIdentity, type), name, Signature(returns, instance, parameters));
        N13MemberIdentity Window(string name, N13Type returns, params N13Type[] parameters) => Method(N13Window, name, returns, true, parameters);
        N13MemberIdentity Session(string name, N13Type returns, params N13Type[] parameters) => Method(N13Session, name, returns, true, parameters);
    }

    // Avalonia 为这些既有绑定生成填充方法。只登记属性字段读取，setter 额度仍为零。
    private static readonly string[] N13XamlBindingTypes =
    [
        N13Controls + "AnnotationToolbar",
        N13Controls + "ArrowStylePickerDropdown",
        N13Controls + "BorderStylePickerDropdown",
        N13Controls + "CornerRadiusPickerDropdown",
        N13Controls + "FontFamilyPickerDropdown",
        N13Controls + "StepTypePickerDropdown",
        N13Controls + "WidthPickerDropdown",
        N13Controls + "ZoomPickerDropdown",
    ];

    private static void AssertN13ProductionAssemblies()
    {
        string[] assemblies = [typeof(BrowserWindow).Assembly.Location, typeof(Lv6.Remark.App.App).Assembly.Location];
        var stopwatch = Stopwatch.StartNew();
        var allHits = ScanN13Assembly(assemblies[0], out var expected).Concat(ScanN13Assembly(assemblies[1])).ToArray();
        Assert.Equal(29, expected.Count);
        Assert.All(expected.Keys, key => Assert.True(IsN13NamedMember(key.Owner.Type.Name, key.Owner.Name), key.ToString()));
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"N13 IL scan: {assemblies.Length} assemblies, {allHits.Length} hits, {stopwatch.Elapsed.TotalMilliseconds:F1} ms."));

        var violations = new List<string>();
        foreach (var group in allHits.GroupBy(hit => (hit.Assembly, hit.Identity, hit.Dependency)))
        {
            int count = group.Count();
            int allowed = expected.Remove(group.Key.Identity, out int value) ? value : 0;
            if (count != allowed)
                violations.Add(FormatN13Violation(group.Key.Assembly, group.First().Diagnostic, group.Key.Identity, count, allowed,
                    group.Select(hit => hit.Location).ToArray()));
        }

        violations.AddRange(expected.Select(entry => FormatN13Violation(N13Library,
            new(entry.Key.Owner.Type.Name, entry.Key.Owner.DisplayName, entry.Key.Target.ToString()), entry.Key, 0, entry.Value, [])));
        Assert.True(violations.Count == 0, "N13 IL 守卫违规：\n" + string.Join('\n', violations.Order(StringComparer.Ordinal)));

        // 构造契约独立于禁止引用的 IL 检查。
        var ctor = Assert.Single(typeof(BrowserViewModel).GetConstructors(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        Assert.Equal([typeof(Func<string, Task>), typeof(Action<string>)], ctor.GetParameters().Select(p => p.ParameterType));
    }

    private static readonly JsonSerializerOptions N13EvidenceJson = new() { MaxDepth = N13MetadataTypeNameNodes * 3 };

    private static string FormatN13Violation(string assembly, N13Diagnostic display, N13Identity key, int actual, int expected, string[] locations)
    {
        TestContext.Current.TestOutputHelper?.WriteLine("N13 key v1 | " + JsonSerializer.Serialize(new
        {
            Owner = key.Owner.Evidence(),
            Target = key.Target.Evidence(),
            Actual = actual,
            Expected = expected,
            Locations = locations,
        }, N13EvidenceJson));
        string site = locations.Length == 0 ? "missing" : string.Join(", ", locations);
        string summary = FormattableString.Invariant($"N13 | {assembly} | {display} | actual={actual}, expected={expected} | {site}");
        return $"{summary}\n    {key.Owner.QualifiedDisplay()} → {key.Target.QualifiedDisplay()}";
    }

    private static List<N13Hit> ScanN13Assembly(string path) => ScanN13Assembly(path, out _);

    private static List<N13Hit> ScanN13Assembly(string path, out Dictionary<N13Identity, int> whitelist)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        MetadataReader reader = pe.GetMetadataReader();
        string assembly = reader.GetString(reader.GetAssemblyDefinition().Name);
        N13Names names = new(reader);
        N13Signatures signatures = new(reader, names);
        whitelist = assembly == N13Library ? N13Whitelist(names) : [];
        var writePoints = whitelist.Keys.Where(key => key.Target.Type.Name == N13ItemsControl && key.Target.Name == "set_ItemsSource")
            .Select(key => key.Owner).ToHashSet();
        var stateMachines = N13StateMachines(reader, names);
        List<N13Hit> hits = [];

        HashSet<string> sessionTypes = new(StringComparer.Ordinal);
        foreach (TypeDefinitionHandle typeHandle in reader.TypeDefinitions)
        {
            TypeDefinition type = reader.GetTypeDefinition(typeHandle);
            string typeName = names.TypeName(typeHandle);
            bool browser = assembly == N13Library &&
                (typeName == N13Window || typeName.StartsWith(N13Window + "+<", StringComparison.Ordinal));
            bool viewModel = assembly == N13Library &&
                (N13TypeOrNested(typeName, N13ViewModels + "BrowserViewModel") ||
                 N13TypeOrNested(typeName, N13ViewModels + "PublishedListing"));
            N13Names dependencies = viewModel ? new(reader, (assemblyName, name) =>
            {
                if (name is (N13Session or N13SessionInterface or N13Services + "FolderListing" or
                    N13Services + "FolderSnapshot" or N13Services + "BrowserSelection") && assemblyName == names.AssemblyIdentity)
                    sessionTypes.Add(name);
            }) : names;

            if (viewModel)
                N13ScanType(typeHandle, type, typeName, reader, dependencies, AddDependencies);

            foreach (MethodDefinitionHandle methodHandle in type.GetMethods())
            {
                MethodDefinition method = reader.GetMethodDefinition(methodHandle);
                string name = reader.GetString(method.Name);
                bool mapped = stateMachines.TryGetValue(typeHandle, out var kickoff) && name == "MoveNext";
                MethodDefinition owner = mapped ? reader.GetMethodDefinition(kickoff) : method;
                string ownerType = mapped ? names.TypeName(owner.GetDeclaringType()) : typeName;
                N13MemberIdentity? ownerMember = null;
                MethodDefinitionHandle ownerHandle = mapped ? kickoff : methodHandle;

                if (viewModel)
                {
                    N13ScanConstraints(method.GetGenericParameters(), reader, dependencies);
                    string declaration = N13MethodName(reader, dependencies, method);
                    AddDependencies(methodHandle, declaration, "signature");
                    N13ScanAttributes(method.GetCustomAttributes(), reader, dependencies);
                    foreach (ParameterHandle parameter in method.GetParameters())
                        N13ScanAttributes(reader.GetParameter(parameter).GetCustomAttributes(), reader, dependencies);
                    AddDependencies(methodHandle, declaration, "attribute");
                }

                if (method.RelativeVirtualAddress == 0)
                    continue;
                MethodBodyBlock body = pe.GetMethodBody(method.RelativeVirtualAddress);
                if (viewModel)
                {
                    if (!body.LocalSignature.IsNil)
                        _ = reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(dependencies, null);
                    foreach (ExceptionRegion region in body.ExceptionRegions)
                        if (region.Kind == ExceptionRegionKind.Catch)
                            _ = dependencies.TypeName(region.CatchType);
                    AddDependencies(methodHandle, N13MethodName(reader, names, method), "locals");
                }

                var instructions = new N13Instructions(body.GetILReader());
                while (instructions.MoveNext())
                {
                    EntityHandle token = instructions.Token;
                    if (token.IsNil)
                        continue;
                    if (viewModel)
                    {
                        N13DecodeReference(reader, dependencies, token);
                        if (sessionTypes.Count != 0)
                            AddMemberDependencies(ownerHandle, (ownerMember ??= signatures.Member(ownerHandle, method: true)).DisplayName,
                                instructions.Location, ownerType);
                    }

                    EntityHandle target = N13UnwrapMethod(reader, token);
                    (EntityHandle parent, StringHandle targetNameHandle) = N13Member(reader, target);
                    if (targetNameHandle.IsNil)
                        continue;
                    string targetName = reader.GetString(targetNameHandle);
                    if (targetName is not ("set_ItemsSource" or "get_ItemsSource" or "ItemsSourceProperty" or "ThumbnailRows" or
                        "get_ThumbnailRows" or "set_ThumbnailRows" or "RefreshFolderAsync" or "RefreshFolderCoreAsync" or "ClearFolder" or
                        "get_Selection" or "set_Selection" or "get_SelectedPath" or "set_SelectedPath"))
                        continue;

                    string declaringType = names.TypeName(parent);
                    bool restrictedMethod = (declaringType, targetName) switch
                    {
                        (N13ItemsControl, "set_ItemsSource") => names.IsInAssembly(parent, N13Avalonia),
                        (N13Session or N13SessionInterface, "RefreshFolderAsync" or "RefreshFolderCoreAsync" or "ClearFolder" or "get_Selection" or "set_Selection")
                            => names.IsInAssembly(parent, N13Library),
                        _ => false,
                    };
                    string? symbol = restrictedMethod ? null : (declaringType, targetName) switch
                    {
                        (N13ItemsControl, "ItemsSourceProperty") when names.IsInAssembly(parent, N13Avalonia) => N13ItemsProperty,
                        (N13ItemsControl, "get_ItemsSource") when assembly == N13Library && names.IsInAssembly(parent, N13Avalonia) &&
                            writePoints.Contains(ownerMember ??= signatures.Member(ownerHandle, method: true)) => N13ItemsControl + "::get_ItemsSource",
                        (N13Window, "ThumbnailRows" or "get_ThumbnailRows" or "set_ThumbnailRows") when !browser && names.IsInAssembly(parent, N13Library) =>
                            N13Window + "::" + targetName,
                        (N13Window, "get_SelectedPath" or "set_SelectedPath") when names.IsInAssembly(parent, N13Library) =>
                            N13Window + "::" + targetName,
                        (_, "get_Selection" or "set_Selection") when viewModel => declaringType + "::" + targetName,
                        _ => null,
                    };
                    if (restrictedMethod || symbol is not null)
                    {
                        N13MemberIdentity ownerIdentity = ownerMember ??= signatures.Member(ownerHandle, method: true);
                        bool isMethod = target.Kind == HandleKind.MethodDefinition ||
                            (target.Kind == HandleKind.MemberReference && reader.GetMemberReference((MemberReferenceHandle)target).GetKind() == MemberReferenceKind.Method);
                        N13MemberIdentity targetIdentity = signatures.Member(target, isMethod);
                        hits.Add(new(assembly, new(ownerType, ownerIdentity.DisplayName, symbol ?? targetIdentity.ToString()),
                            instructions.Location, new(ownerIdentity, targetIdentity)));
                    }
                }
            }

            void AddDependencies(EntityHandle handle, string member, string location) => AddMemberDependencies(handle, member, location, typeName);

            void AddMemberDependencies(EntityHandle handle, string member, string location, string ownerType)
            {
                if (sessionTypes.Count == 0)
                    return;

                N13MemberIdentity owner = signatures.Declaration(handle, typeHandle);
                foreach (string dependency in sessionTypes)
                {
                    N13MemberIdentity target = new(new(names.AssemblyIdentity, dependency), "");
                    hits.Add(new(assembly, new(ownerType, member, dependency), location, new(owner, target), new(handle, dependency)));
                }
                sessionTypes.Clear();
            }
        }

        return hits;
    }

    private static bool N13TypeOrNested(string name, string root) =>
        name == root || (name.Length > root.Length && name[root.Length] == '+' && name.StartsWith(root, StringComparison.Ordinal));

    private static bool IsN13NamedMember(string type, string member) =>
        !type.Contains("+<", StringComparison.Ordinal) && !member.StartsWith('<');

    private static Dictionary<TypeDefinitionHandle, MethodDefinitionHandle> N13StateMachines(MetadataReader reader, N13Names names)
    {
        var result = new Dictionary<TypeDefinitionHandle, MethodDefinitionHandle>();
        var definitions = reader.TypeDefinitions.ToDictionary(handle => names.TypeName(handle));
        foreach (CustomAttributeHandle handle in reader.CustomAttributes)
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            if (attribute.Parent.Kind != HandleKind.MethodDefinition)
                continue;
            var (type, _) = N13Member(reader, attribute.Constructor);
            if (names.TypeName(type) is not ("System.Runtime.CompilerServices.AsyncStateMachineAttribute" or
                "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or
                "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute") || !names.IsInAssembly(type, "System.Runtime"))
                continue;

            var kickoff = (MethodDefinitionHandle)attribute.Parent;
            MethodDefinition method = reader.GetMethodDefinition(kickoff);
            string methodName = reader.GetString(method.Name);
            TypeDefinitionHandle declaringType = method.GetDeclaringType();
            if (!IsN13NamedMember(names.TypeName(declaringType), methodName))
                continue;

            TypeName stateMachine;
            try
            {
                var blob = reader.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1 || blob.ReadSerializedString() is not { } serializedType)
                    throw new BadImageFormatException("N13: invalid state machine attribute.");

                stateMachine = N13ParseMetadataTypeName(serializedType);
            }
            catch (Exception error) when (error is BadImageFormatException or InvalidOperationException or ArgumentException or
                TypeLoadException or FileNotFoundException or FileLoadException)
            {
                throw new BadImageFormatException(FormattableString.Invariant(
                    $"N13: cannot decode state machine attribute on {names.TypeName(declaringType)}.{methodName} (token 0x{MetadataTokens.GetToken(handle):X8}) in {names.AssemblyIdentity}."), error);
            }

            if (stateMachine.IsConstructedGenericType)
                stateMachine = stateMachine.GetGenericTypeDefinition();

            // Serialized type names escape characters such as the brackets in an explicit IFoo<T[]> implementation.
            if ((stateMachine.AssemblyName is not null && stateMachine.AssemblyName.FullName != names.AssemblyIdentity) ||
                !definitions.TryGetValue(TypeName.Unescape(stateMachine.FullName), out TypeDefinitionHandle definition))
                continue;

            // C# replaces dots in explicit interface member names with hyphens in the generated type name.
            string prefix = "<" + methodName.Replace('.', '-') + ">d__";
            TypeDefinition generated = reader.GetTypeDefinition(definition);
            if (generated.GetDeclaringType() == declaringType && reader.GetString(generated.Name).StartsWith(prefix, StringComparison.Ordinal))
                result.Add(definition, kickoff);
        }
        return result;
    }

    private static void N13ScanType(TypeDefinitionHandle typeHandle, TypeDefinition type, string name,
        MetadataReader reader, N13Names dependencies, Action<EntityHandle, string, string> addDependencies)
    {
        if (!type.BaseType.IsNil)
            _ = dependencies.TypeName(type.BaseType);
        foreach (InterfaceImplementationHandle handle in type.GetInterfaceImplementations())
            _ = dependencies.TypeName(reader.GetInterfaceImplementation(handle).Interface);
        N13ScanConstraints(type.GetGenericParameters(), reader, dependencies);
        addDependencies(typeHandle, name, "type");
        N13ScanAttributes(type.GetCustomAttributes(), reader, dependencies);
        foreach (InterfaceImplementationHandle handle in type.GetInterfaceImplementations())
            N13ScanAttributes(reader.GetInterfaceImplementation(handle).GetCustomAttributes(), reader, dependencies);
        addDependencies(typeHandle, name, "attribute");

        foreach (FieldDefinitionHandle handle in type.GetFields())
        {
            FieldDefinition field = reader.GetFieldDefinition(handle);
            _ = field.DecodeSignature(dependencies, null);
            addDependencies(handle, reader.GetString(field.Name), "field");
            N13ScanAttributes(field.GetCustomAttributes(), reader, dependencies);
            addDependencies(handle, reader.GetString(field.Name), "attribute");
        }
        foreach (PropertyDefinitionHandle handle in type.GetProperties())
        {
            PropertyDefinition property = reader.GetPropertyDefinition(handle);
            _ = property.DecodeSignature(dependencies, null);
            addDependencies(handle, reader.GetString(property.Name), "property");
            N13ScanAttributes(property.GetCustomAttributes(), reader, dependencies);
            addDependencies(handle, reader.GetString(property.Name), "attribute");
        }
        foreach (EventDefinitionHandle handle in type.GetEvents())
        {
            EventDefinition eventDefinition = reader.GetEventDefinition(handle);
            _ = dependencies.TypeName(eventDefinition.Type);
            addDependencies(handle, reader.GetString(eventDefinition.Name), "event");
            N13ScanAttributes(eventDefinition.GetCustomAttributes(), reader, dependencies);
            addDependencies(handle, reader.GetString(eventDefinition.Name), "attribute");
        }
    }

    private static void N13ScanConstraints(GenericParameterHandleCollection parameters, MetadataReader reader, N13Names names)
    {
        foreach (GenericParameterHandle handle in parameters)
        {
            GenericParameter parameter = reader.GetGenericParameter(handle);
            N13ScanAttributes(parameter.GetCustomAttributes(), reader, names);
            foreach (GenericParameterConstraintHandle constraintHandle in parameter.GetConstraints())
            {
                GenericParameterConstraint constraint = reader.GetGenericParameterConstraint(constraintHandle);
                _ = names.TypeName(constraint.Type);
                N13ScanAttributes(constraint.GetCustomAttributes(), reader, names);
            }
        }
    }

    private static void N13ScanAttributes(CustomAttributeHandleCollection attributes, MetadataReader reader, N13Names names)
    {
        foreach (CustomAttributeHandle handle in attributes)
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            try
            {
                N13ReadAttribute(attribute, reader, names);
            }
            catch (Exception error) when (error is BadImageFormatException or InvalidOperationException or ArgumentException or
                TypeLoadException or FileNotFoundException or FileLoadException)
            {
                var (declaringType, _) = N13Member(reader, attribute.Constructor);
                throw new BadImageFormatException(FormattableString.Invariant(
                    $"N13: cannot decode attribute {names.TypeName(declaringType)} (token 0x{MetadataTokens.GetToken(handle):X8}) in {names.AssemblyIdentity}."), error);
            }
        }
    }

    private static EntityHandle N13UnwrapMethod(MetadataReader reader, EntityHandle token) =>
        token.Kind == HandleKind.MethodSpecification ? reader.GetMethodSpecification((MethodSpecificationHandle)token).Method : token;

    private static (EntityHandle Type, StringHandle Name) N13Member(MetadataReader reader, EntityHandle token)
    {
        switch (token.Kind)
        {
            case HandleKind.MethodDefinition:
                var method = reader.GetMethodDefinition((MethodDefinitionHandle)token);
                return (method.GetDeclaringType(), method.Name);
            case HandleKind.FieldDefinition:
                var field = reader.GetFieldDefinition((FieldDefinitionHandle)token);
                return (field.GetDeclaringType(), field.Name);
            case HandleKind.MemberReference:
                var reference = reader.GetMemberReference((MemberReferenceHandle)token);
                return (reference.Parent, reference.Name);
            default:
                return default;
        }
    }

    private static string N13MethodName(MetadataReader reader, N13Names names, MethodDefinition method)
    {
        var signature = method.DecodeSignature(names, null);
        string[]? parameters = null;
        foreach (ParameterHandle handle in method.GetParameters())
        {
            Parameter parameter = reader.GetParameter(handle);
            int index = parameter.SequenceNumber - 1;
            if (index < 0 || !signature.ParameterTypes[index].Contains('&', StringComparison.Ordinal))
                continue;
            parameters ??= signature.ParameterTypes.ToArray();
            string modifier = (parameter.Attributes & (ParameterAttributes.In | ParameterAttributes.Out)) switch
            {
                ParameterAttributes.In => "in ",
                ParameterAttributes.Out => "out ",
                _ => "ref ",
            };
            parameters[index] = modifier + parameters[index];
        }

        return N13Signature(reader.GetString(method.Name), signature, parameters);
    }

    private static string N13Signature(string name, MethodSignature<string> signature, string[]? parameters = null)
    {
        string arity = signature.GenericParameterCount == 0 ? "" : FormattableString.Invariant($"``{signature.GenericParameterCount}");
        return $"{name}{arity}({string.Join(',', parameters ?? (IEnumerable<string>)signature.ParameterTypes)}) -> {signature.ReturnType}";
    }

    private static void N13DecodeReference(MetadataReader reader, N13Names names, EntityHandle token)
    {
        switch (token.Kind)
        {
            case HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification:
                _ = names.TypeName(token);
                break;
            case HandleKind.MemberReference:
                MemberReference reference = reader.GetMemberReference((MemberReferenceHandle)token);
                _ = names.TypeName(reference.Parent);
                if (reference.GetKind() == MemberReferenceKind.Method)
                    _ = reference.DecodeMethodSignature(names, null);
                else
                    _ = reference.DecodeFieldSignature(names, null);
                break;
            case HandleKind.MethodDefinition:
                MethodDefinition method = reader.GetMethodDefinition((MethodDefinitionHandle)token);
                _ = names.TypeName(method.GetDeclaringType());
                _ = method.DecodeSignature(names, null);
                break;
            case HandleKind.FieldDefinition:
                FieldDefinition field = reader.GetFieldDefinition((FieldDefinitionHandle)token);
                _ = names.TypeName(field.GetDeclaringType());
                _ = field.DecodeSignature(names, null);
                break;
            case HandleKind.MethodSpecification:
                MethodSpecification instance = reader.GetMethodSpecification((MethodSpecificationHandle)token);
                _ = instance.DecodeSignature(names, null);
                N13DecodeReference(reader, names, instance.Method);
                break;
            case HandleKind.StandaloneSignature:
                _ = reader.GetStandaloneSignature((StandaloneSignatureHandle)token).DecodeMethodSignature(names, null);
                break;
        }
    }

    private sealed class N13Names(MetadataReader reader, Action<string, string>? observe = null) : ISignatureTypeProvider<string, object?>
    {
        private readonly Dictionary<EntityHandle, string> _typeNames = [];
        private readonly Dictionary<AssemblyReferenceHandle, string> _assemblyIdentities = [];

        public string TypeName(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.TypeSpecification)
                return GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle);
            if (!_typeNames.TryGetValue(handle, out string? result))
            {
                result = handle.Kind switch
                {
                    HandleKind.TypeDefinition => DefinitionName(reader.GetTypeDefinition((TypeDefinitionHandle)handle)),
                    HandleKind.TypeReference => ReferenceName(reader.GetTypeReference((TypeReferenceHandle)handle)),
                    _ => "",
                };
                _typeNames.Add(handle, result);
            }
            if (observe is not null)
                Observe(TypeAssembly(handle), result);
            return result;
        }

        public string AssemblyIdentity { get; } = reader.GetAssemblyDefinition().GetAssemblyName().FullName;

        public string ReferencedAssembly(string assembly) => ReferenceIdentity(reader.AssemblyReferences.Single(handle =>
            reader.StringComparer.Equals(reader.GetAssemblyReference(handle).Name, assembly)));

        private string ReferenceIdentity(AssemblyReferenceHandle handle)
        {
            if (!_assemblyIdentities.TryGetValue(handle, out string? identity))
            {
                identity = reader.GetAssemblyReference(handle).GetAssemblyName().FullName;
                _assemblyIdentities.Add(handle, identity);
            }
            return identity;
        }

        public void Observe(string assembly, string name) => observe?.Invoke(assembly, name);

        public N13NamedType NamedType(EntityHandle handle) => new(TypeAssembly(handle), TypeName(handle));

        public bool TryGetLocalEnumType(N13NamedType type, out PrimitiveTypeCode underlying)
        {
            underlying = default;
            if (type.Assembly != AssemblyIdentity)
                return false;

            N13Names lookup = new(reader);
            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                if (lookup.TypeName(handle) != type.Name)
                    continue;
                TypeDefinition definition = reader.GetTypeDefinition(handle);
                if (lookup.TypeName(definition.BaseType) != "System.Enum")
                    break;

                foreach (FieldDefinitionHandle fieldHandle in definition.GetFields())
                {
                    FieldDefinition field = reader.GetFieldDefinition(fieldHandle);
                    if (!reader.StringComparer.Equals(field.Name, "value__"))
                        continue;
                    var signature = field.DecodeSignature(new N13Signatures(reader, lookup), null);
                    if (signature.Kind == N13TypeKind.Primitive && signature.Primitive is
                        PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or
                        PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64)
                    {
                        underlying = signature.Primitive;
                        return true;
                    }
                }
                throw new BadImageFormatException("Invalid custom attribute enum definition.");
            }
            return false;
        }

        private string TypeAssembly(EntityHandle handle)
        {
            while (handle.Kind == HandleKind.TypeReference)
                handle = reader.GetTypeReference((TypeReferenceHandle)handle).ResolutionScope;

            return handle.Kind == HandleKind.AssemblyReference
                ? ReferenceIdentity((AssemblyReferenceHandle)handle)
                : AssemblyIdentity;
        }

        public bool IsInAssembly(EntityHandle type, string assembly)
        {
            while (type.Kind == HandleKind.TypeReference)
                type = reader.GetTypeReference((TypeReferenceHandle)type).ResolutionScope;

            return type.Kind switch
            {
                HandleKind.TypeDefinition or HandleKind.ModuleDefinition => reader.StringComparer.Equals(reader.GetAssemblyDefinition().Name, assembly),
                HandleKind.AssemblyReference => reader.StringComparer.Equals(reader.GetAssemblyReference((AssemblyReferenceHandle)type).Name, assembly),
                _ => false,
            };
        }

        private string DefinitionName(TypeDefinition type) => type.IsNested
            ? TypeName(type.GetDeclaringType()) + "+" + reader.GetString(type.Name)
            : Qualify(type.Namespace, type.Name);

        private string ReferenceName(TypeReference type) => type.ResolutionScope.Kind == HandleKind.TypeReference
            ? TypeName(type.ResolutionScope) + "+" + reader.GetString(type.Name)
            : Qualify(type.Namespace, type.Name);

        private string Qualify(StringHandle ns, StringHandle name) =>
            ns.IsNil ? reader.GetString(name) : reader.GetString(ns) + "." + reader.GetString(name);

        public string GetTypeFromDefinition(MetadataReader _, TypeDefinitionHandle handle, byte rawTypeKind) => TypeName(handle);
        public string GetTypeFromReference(MetadataReader _, TypeReferenceHandle handle, byte rawTypeKind) => TypeName(handle);
        public string GetTypeFromSpecification(MetadataReader _, object? context, TypeSpecificationHandle handle, byte rawTypeKind = 0) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', shape.Rank - 1) + "*]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType + " pinned";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> arguments) =>
            genericType + "<" + string.Join(',', arguments) + ">";
        public string GetGenericMethodParameter(object? context, int index) => FormattableString.Invariant($"!!{index}");
        public string GetGenericTypeParameter(object? context, int index) => FormattableString.Invariant($"!{index}");
        public string GetFunctionPointerType(MethodSignature<string> signature) => N13Signature("fnptr", signature);
    }

    private struct N13Instructions(BlobReader bytes)
    {
        private static readonly OpCode[] Single = new OpCode[256];
        private static readonly OpCode[] Double = new OpCode[256];
        private BlobReader _bytes = bytes;
        private int _offset;
        private OpCode _code;

        static N13Instructions()
        {
            foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.GetValue(null) is not OpCode code)
                    continue;
                ushort value = unchecked((ushort)code.Value);
                (value < 256 ? Single : Double)[value & 255] = code;
            }
        }

        public EntityHandle Token { get; private set; }
        public readonly string Location => FormattableString.Invariant($"IL_{_offset:X4}:{_code.Name}");

        public bool MoveNext()
        {
            Token = default;
            if (_bytes.RemainingBytes == 0)
                return false;

            _offset = _bytes.Offset;
            byte first = _bytes.ReadByte();
            _code = first == 0xFE ? Double[_bytes.ReadByte()] : Single[first];
            if (_code.Size == 0)
                throw new BadImageFormatException("N13: invalid opcode at " + Location);

            switch (_code.OperandType)
            {
                case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineSig:
                    Token = MetadataTokens.EntityHandle(_bytes.ReadInt32());
                    break;
                case OperandType.InlineSwitch:
                    int count = _bytes.ReadInt32();
                    if (count < 0 || count > _bytes.RemainingBytes / 4)
                        throw new BadImageFormatException("N13: invalid switch at " + Location);
                    _bytes.Offset += count * 4;
                    break;
                default:
                    _bytes.Offset += _code.OperandType switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineBrTarget or OperandType.InlineI or OperandType.InlineString or OperandType.ShortInlineR => 4,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        _ => throw new BadImageFormatException("N13: unsupported operand at " + Location),
                    };
                    break;
            }
            return true;
        }
    }
}
