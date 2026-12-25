using System.Reflection.Metadata;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    // The default 20 nodes targets short reflection names. Compiler-emitted names include
    // complete declaring-type and element chains. Keep the parser's recursive descent bounded.
    private const int N13MetadataTypeNameNodes = 512;
    private static readonly TypeNameParseOptions N13TypeNameOptions = new() { MaxNodes = N13MetadataTypeNameNodes };

    private static TypeName N13ParseMetadataTypeName(string name) => TypeName.Parse(name, N13TypeNameOptions);

    private static void N13ReadAttribute(CustomAttribute attribute, MetadataReader reader, N13Names names)
    {
        var constructor = new N13Signatures(reader, names).Member(attribute.Constructor, method: true);
        var types = new N13AttributeTypes(names);
        var parameters = constructor.Signature!.Parameters.Values;
        var arguments = constructor.ConstructedType?.Arguments.Values ?? [];
        if (!parameters.Any(ContainsClosedEnum))
        {
            _ = attribute.DecodeValue(types);
            return;
        }

        // DecodeValue supports TypeDef/TypeRef for fixed enum arguments. A nested enum
        // in a closed generic type uses GENERICINST, so read that blob using the decoded CLI signature.
        var value = reader.GetBlobReader(attribute.Value);
        if (value.ReadUInt16() != 1)
            throw new BadImageFormatException("Invalid custom attribute prolog.");
        foreach (N13Type parameter in parameters)
            ReadValue(ref value, parameter);

        int namedCount = value.ReadUInt16();
        for (int index = 0; index < namedCount; index++)
        {
            var kind = (CustomAttributeNamedArgumentKind)value.ReadSerializationTypeCode();
            if (kind is not (CustomAttributeNamedArgumentKind.Field or CustomAttributeNamedArgumentKind.Property))
                throw new BadImageFormatException("Invalid named custom attribute argument.");
            N13Type type = ReadTaggedType(ref value);
            _ = value.ReadSerializedString();
            ReadValue(ref value, type);
        }

        N13Type Resolve(N13Type type) => type.Kind == N13TypeKind.TypeParameter ? arguments[type.Index] : type;

        bool ContainsClosedEnum(N13Type type)
        {
            type = Resolve(type);
            return type.Kind == N13TypeKind.Generic ||
                (type.Kind == N13TypeKind.Vector && Resolve(type.Element!).Kind == N13TypeKind.Generic);
        }

        N13Type ReadTaggedType(ref BlobReader blob, bool arrayElement = false)
        {
            SerializationTypeCode code = blob.ReadSerializationTypeCode();
            return code switch
            {
                SerializationTypeCode.Type => types.GetSystemType(),
                SerializationTypeCode.TaggedObject => types.GetPrimitiveType(PrimitiveTypeCode.Object),
                SerializationTypeCode.Enum => types.GetTypeFromSerializedName(blob.ReadSerializedString() ??
                    throw new BadImageFormatException("Missing custom attribute enum type.")),
                SerializationTypeCode.SZArray when !arrayElement => types.GetSZArrayType(ReadTaggedType(ref blob, arrayElement: true)),
                _ => types.GetPrimitiveType((PrimitiveTypeCode)code),
            };
        }

        void ReadValue(ref BlobReader blob, N13Type type, int depth = 0)
        {
            // Tagged object arrays may themselves contain arrays of boxed values.
            if (depth > N13MetadataTypeNameNodes)
                throw new BadImageFormatException("Custom attribute values are nested too deeply.");

            type = Resolve(type);
            if (type.Primitive == PrimitiveTypeCode.Object)
                type = ReadTaggedType(ref blob);
            if (type.Kind == N13TypeKind.Vector)
            {
                int count = blob.ReadInt32();
                if (count < -1 || count > blob.RemainingBytes)
                    throw new BadImageFormatException("Invalid custom attribute array length.");
                for (int index = 0; index < count; index++)
                    ReadValue(ref blob, type.Element!, depth + 1);
                return;
            }
            if (types.IsSystemType(type))
            {
                types.ObserveSerializedName(blob.ReadSerializedString());
                return;
            }
            if (type.Primitive == PrimitiveTypeCode.String)
            {
                _ = blob.ReadSerializedString();
                return;
            }

            PrimitiveTypeCode code = type.Kind == N13TypeKind.Primitive ? type.Primitive : types.GetUnderlyingEnumType(type);
            int size = code switch
            {
                PrimitiveTypeCode.Boolean or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => 1,
                PrimitiveTypeCode.Char or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => 2,
                PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Single => 4,
                PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.Double => 8,
                _ => throw new BadImageFormatException("Invalid custom attribute argument type."),
            };
            if (size > blob.RemainingBytes)
                throw new BadImageFormatException("Invalid custom attribute argument size.");
            blob.Offset += size;
        }
    }

    private readonly struct N13AttributeTypes(N13Names names) : ICustomAttributeTypeProvider<N13Type>
    {
        public N13Type GetPrimitiveType(PrimitiveTypeCode typeCode) => new(N13TypeKind.Primitive, Primitive: typeCode);
        public N13Type GetSZArrayType(N13Type elementType) => new(N13TypeKind.Vector, Element: elementType);
        public N13Type GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            new(N13TypeKind.Named, Named: names.NamedType(handle), RawTypeKind: rawTypeKind);
        public N13Type GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            new(N13TypeKind.Named, Named: names.NamedType(handle), RawTypeKind: rawTypeKind);
        public N13Type GetSystemType() => new(N13TypeKind.Named, Named: new("", "System.Type"));
        public bool IsSystemType(N13Type type) => type.Named.Name == "System.Type";

        public N13Type GetTypeFromSerializedName(string name)
        {
            if (name is null)
                return GetSystemType();
            TypeName type = N13ParseMetadataTypeName(name);
            Observe(type);
            TypeName definition = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type;
            return new(N13TypeKind.Named, Named: new(definition.AssemblyName?.FullName ??
                type.AssemblyName?.FullName ?? names.AssemblyIdentity, TypeName.Unescape(definition.FullName)));
        }

        public void ObserveSerializedName(string? name)
        {
            if (name is not null)
                Observe(N13ParseMetadataTypeName(name));
        }

        private void Observe(TypeName type)
        {
            Stack<(TypeName Type, string Assembly)> pending = new();
            pending.Push((type, names.AssemblyIdentity));
            while (pending.TryPop(out var next))
            {
                TypeName current = next.Type;
                string assembly = current.AssemblyName?.FullName ?? next.Assembly;
                if (current.IsArray || current.IsPointer || current.IsByRef)
                {
                    pending.Push((current.GetElementType(), assembly));
                    continue;
                }
                if (current.IsConstructedGenericType)
                {
                    pending.Push((current.GetGenericTypeDefinition(), assembly));
                    foreach (TypeName argument in current.GetGenericArguments())
                        pending.Push((argument, names.AssemblyIdentity));
                    continue;
                }
                names.Observe(assembly, TypeName.Unescape(current.FullName));
            }
        }

        // A nested enum has the same storage type in every enclosing generic instantiation.
        // Resolve the definition without running attribute constructors.
        public PrimitiveTypeCode GetUnderlyingEnumType(N13Type type)
        {
            N13NamedType definition = type.Kind == N13TypeKind.Generic ? type.Element!.Named : type.Named;
            if (names.TryGetLocalEnumType(definition, out PrimitiveTypeCode underlying))
                return underlying;
            Type enumType = Type.GetType(definition.Name + ", " + definition.Assembly, throwOnError: true)!;
            return Type.GetTypeCode(Enum.GetUnderlyingType(enumType)) switch
            {
                TypeCode.SByte => PrimitiveTypeCode.SByte,
                TypeCode.Byte => PrimitiveTypeCode.Byte,
                TypeCode.Int16 => PrimitiveTypeCode.Int16,
                TypeCode.UInt16 => PrimitiveTypeCode.UInt16,
                TypeCode.Int32 => PrimitiveTypeCode.Int32,
                TypeCode.UInt32 => PrimitiveTypeCode.UInt32,
                TypeCode.Int64 => PrimitiveTypeCode.Int64,
                TypeCode.UInt64 => PrimitiveTypeCode.UInt64,
                _ => throw new BadImageFormatException("N13: invalid enum underlying type in attribute."),
            };
        }
    }
}
