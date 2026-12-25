using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    private readonly record struct N13NamedType(string Assembly, string Name);

    private enum N13TypeKind
    {
        Primitive, Named, Generic, TypeParameter, MethodParameter, Vector, Array, ByRef, Pointer, Pinned,
        RequiredModifier, OptionalModifier, FunctionPointer,
    }

    // ImmutableArray's own equality compares backing storage. Signatures compare elements in metadata order.
    private readonly struct N13Sequence<T>(ImmutableArray<T> values) : IEquatable<N13Sequence<T>>
    {
        public ImmutableArray<T> Values => values.IsDefault ? [] : values;

        public bool Equals(N13Sequence<T> other) => Values.SequenceEqual(other.Values);
        public override bool Equals(object? obj) => obj is N13Sequence<T> other && Equals(other);

        public override int GetHashCode()
        {
            HashCode hash = new();
            foreach (T value in Values)
                hash.Add(value);
            return hash.ToHashCode();
        }
    }

    private sealed record N13Type(
        N13TypeKind Kind,
        PrimitiveTypeCode Primitive = default,
        N13NamedType Named = default,
        byte RawTypeKind = 0,
        int Index = 0,
        N13Type? Element = null,
        N13Sequence<N13Type> Arguments = default,
        N13Sequence<int> Sizes = default,
        N13Sequence<int> LowerBounds = default,
        N13MethodSignature? Function = null)
    {
        public override string ToString() => Display(qualifyAssembly: false);

        public string Display(bool qualifyAssembly) => Kind switch
        {
            N13TypeKind.Primitive => Primitive.ToString(),
            N13TypeKind.Named when qualifyAssembly => $"[{new AssemblyName(Named.Assembly).Name}]{Named.Name}",
            N13TypeKind.Named => Named.Name.Contains('.', StringComparison.Ordinal) ? Named.Name : "global::" + Named.Name,
            N13TypeKind.Generic => $"{Element!.Display(qualifyAssembly)}<{string.Join(',', Arguments.Values.Select(type => type.Display(qualifyAssembly)))}>",
            N13TypeKind.TypeParameter => FormattableString.Invariant($"!{Index}"),
            N13TypeKind.MethodParameter => FormattableString.Invariant($"!!{Index}"),
            N13TypeKind.Vector => Element!.Display(qualifyAssembly) + "[]",
            N13TypeKind.Array => Element!.Display(qualifyAssembly) + "[" + new string(',', Index - 1) + "*]",
            N13TypeKind.ByRef => Element!.Display(qualifyAssembly) + "&",
            N13TypeKind.Pointer => Element!.Display(qualifyAssembly) + "*",
            N13TypeKind.Pinned => Element!.Display(qualifyAssembly) + " pinned",
            N13TypeKind.RequiredModifier => $"{Element!.Display(qualifyAssembly)} modreq({Arguments.Values[0].Display(qualifyAssembly)})",
            N13TypeKind.OptionalModifier => $"{Element!.Display(qualifyAssembly)} modopt({Arguments.Values[0].Display(qualifyAssembly)})",
            N13TypeKind.FunctionPointer => Function!.Display("fnptr[" + Function.Header.CallingConvention + "]", qualifyAssembly),
            _ => throw new InvalidOperationException(),
        };

        public object[] Evidence()
        {
            string kind = Kind.ToString();
            return Kind switch
            {
                N13TypeKind.Primitive => [kind, Primitive.ToString()],
                N13TypeKind.Named => [kind, Named.Assembly, Named.Name, RawTypeKind],
                N13TypeKind.TypeParameter or N13TypeKind.MethodParameter => [kind, Index],
                N13TypeKind.FunctionPointer => [kind, Function!.Evidence()],
                N13TypeKind.Array => [kind, Element!.Evidence(), Index, Sizes.Values, LowerBounds.Values],
                N13TypeKind.Generic or N13TypeKind.RequiredModifier or N13TypeKind.OptionalModifier =>
                    [kind, Element!.Evidence(), Arguments.Values.Select(argument => argument.Evidence())],
                _ => [kind, Element!.Evidence()],
            };
        }
    }

    private sealed record N13MethodSignature(
        SignatureHeader Header,
        int GenericArity,
        int RequiredParameters,
        N13Type ReturnType,
        N13Sequence<N13Type> Parameters,
        N13Sequence<ParameterAttributes> ByRefModes = default)
    {
        public N13MethodSignature(MethodSignature<N13Type> signature, N13Sequence<ParameterAttributes> byRefModes = default)
            : this(signature.Header, signature.GenericParameterCount, signature.RequiredParameterCount,
                   signature.ReturnType, new(signature.ParameterTypes), byRefModes)
        {
        }

        public string Display(string name, bool qualifyAssembly = false)
        {
            string arity = GenericArity == 0 ? "" : FormattableString.Invariant($"``{GenericArity}");
            return $"{name}{arity}({string.Join(',', Parameters.Values.Select((type, index) => DisplayParameter(type, index, qualifyAssembly)))}) -> {ReturnType.Display(qualifyAssembly)}";
        }

        public object Evidence() => new
        {
            Header = Header.RawValue,
            GenericArity,
            RequiredParameters,
            ReturnType = ReturnType.Evidence(),
            Parameters = Parameters.Values.Select(parameter => parameter.Evidence()),
            ByRefModes = ByRefModes.Values,
        };

        private string DisplayParameter(N13Type type, int index, bool qualifyAssembly)
        {
            if (ByRefModes.Values.IsEmpty || !N13IsByRef(type))
                return type.Display(qualifyAssembly);

            string mode = ByRefModes.Values[index] switch
            {
                ParameterAttributes.In => "in ",
                ParameterAttributes.Out => "out ",
                _ => "ref ",
            };
            return mode + type.Display(qualifyAssembly);
        }
    }

    private readonly record struct N13MemberIdentity(N13NamedType Type, string Name, N13MethodSignature? Signature = null, N13Type? ConstructedType = null, N13Type? ValueType = null)
    {
        public string DisplayName => Signature?.Display(Name) ?? Name;
        public override string ToString() => $"{ConstructedType?.ToString() ?? Type.Name}::{DisplayName}";

        public string QualifiedDisplay()
        {
            string owner = ConstructedType?.Display(qualifyAssembly: true) ?? $"[{new AssemblyName(Type.Assembly).Name}]{Type.Name}";
            return Name.Length == 0 ? owner : $"{owner}::{Signature?.Display(Name, qualifyAssembly: true) ?? Name}";
        }

        public object Evidence() => new
        {
            Type.Assembly,
            Type = Type.Name,
            Name,
            Signature = Signature?.Evidence(),
            ConstructedType = ConstructedType?.Evidence(),
            ValueType = ValueType?.Evidence(),
        };
    }

    private readonly record struct N13Identity(N13MemberIdentity Owner, N13MemberIdentity Target);

    private static bool N13IsByRef(N13Type type) => type.Kind switch
    {
        N13TypeKind.ByRef => true,
        N13TypeKind.RequiredModifier or N13TypeKind.OptionalModifier => N13IsByRef(type.Element!),
        _ => false,
    };

    private sealed class N13Signatures(MetadataReader reader, N13Names names) : ISignatureTypeProvider<N13Type, object?>
    {
        public N13MemberIdentity Member(EntityHandle token, bool method)
        {
            var (parent, name) = N13Member(reader, token);
            N13MethodSignature? signature = !method ? null : token.Kind == HandleKind.MethodDefinition
                ? DefinitionSignature(reader.GetMethodDefinition((MethodDefinitionHandle)token))
                : new(reader.GetMemberReference((MemberReferenceHandle)token).DecodeMethodSignature(this, null));
            N13Type? constructed = parent.Kind == HandleKind.TypeSpecification
                ? GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)parent, 0) : null;
            N13NamedType declaringType = constructed is null ? names.NamedType(parent) : constructed.Element?.Named ?? constructed.Named;
            return new(declaringType, reader.GetString(name), signature, constructed);
        }

        public N13MemberIdentity Declaration(EntityHandle handle, TypeDefinitionHandle declaringType)
        {
            N13NamedType owner = names.NamedType(declaringType);
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                    return Member(handle, method: true);
                case HandleKind.FieldDefinition:
                    FieldDefinition field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                    return new(owner, reader.GetString(field.Name), ValueType: field.DecodeSignature(this, null));
                case HandleKind.PropertyDefinition:
                    PropertyDefinition property = reader.GetPropertyDefinition((PropertyDefinitionHandle)handle);
                    return new(owner, reader.GetString(property.Name), new(property.DecodeSignature(this, null)));
                case HandleKind.EventDefinition:
                    EventDefinition eventDefinition = reader.GetEventDefinition((EventDefinitionHandle)handle);
                    N13Type type = eventDefinition.Type.Kind == HandleKind.TypeSpecification
                        ? GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)eventDefinition.Type, 0)
                        : new(N13TypeKind.Named, Named: names.NamedType(eventDefinition.Type));
                    return new(owner, reader.GetString(eventDefinition.Name), ValueType: type);
                default:
                    return new(owner, "");
            }
        }

        private N13MethodSignature DefinitionSignature(MethodDefinition method)
        {
            var signature = method.DecodeSignature(this, null);
            if (!signature.ParameterTypes.Any(N13IsByRef))
                return new(signature);

            var modes = new ParameterAttributes[signature.ParameterTypes.Length];
            foreach (ParameterHandle handle in method.GetParameters())
            {
                Parameter parameter = reader.GetParameter(handle);
                int index = parameter.SequenceNumber - 1;
                if (index >= 0 && N13IsByRef(signature.ParameterTypes[index]))
                    modes[index] = parameter.Attributes & (ParameterAttributes.In | ParameterAttributes.Out);
            }
            return new(signature, new([.. modes]));
        }

        public N13Type GetTypeFromDefinition(MetadataReader _, TypeDefinitionHandle handle, byte rawTypeKind) =>
            new(N13TypeKind.Named, Named: names.NamedType(handle), RawTypeKind: rawTypeKind);
        public N13Type GetTypeFromReference(MetadataReader _, TypeReferenceHandle handle, byte rawTypeKind) =>
            new(N13TypeKind.Named, Named: names.NamedType(handle), RawTypeKind: rawTypeKind);
        public N13Type GetTypeFromSpecification(MetadataReader _, object? context, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        public N13Type GetPrimitiveType(PrimitiveTypeCode typeCode) => new(N13TypeKind.Primitive, Primitive: typeCode);
        public N13Type GetSZArrayType(N13Type elementType) => new(N13TypeKind.Vector, Element: elementType);
        public N13Type GetArrayType(N13Type elementType, ArrayShape shape) =>
            new(N13TypeKind.Array, Index: shape.Rank, Element: elementType, Sizes: new(shape.Sizes), LowerBounds: new(shape.LowerBounds));
        public N13Type GetByReferenceType(N13Type elementType) => new(N13TypeKind.ByRef, Element: elementType);
        public N13Type GetPointerType(N13Type elementType) => new(N13TypeKind.Pointer, Element: elementType);
        public N13Type GetPinnedType(N13Type elementType) => new(N13TypeKind.Pinned, Element: elementType);
        public N13Type GetModifiedType(N13Type modifier, N13Type unmodifiedType, bool isRequired) =>
            new(isRequired ? N13TypeKind.RequiredModifier : N13TypeKind.OptionalModifier, Element: unmodifiedType, Arguments: new([modifier]));
        public N13Type GetGenericInstantiation(N13Type genericType, ImmutableArray<N13Type> arguments) =>
            new(N13TypeKind.Generic, Element: genericType, Arguments: new(arguments));
        public N13Type GetGenericMethodParameter(object? context, int index) => new(N13TypeKind.MethodParameter, Index: index);
        public N13Type GetGenericTypeParameter(object? context, int index) => new(N13TypeKind.TypeParameter, Index: index);
        public N13Type GetFunctionPointerType(MethodSignature<N13Type> signature) => new(N13TypeKind.FunctionPointer, Function: new(signature));
    }
}
