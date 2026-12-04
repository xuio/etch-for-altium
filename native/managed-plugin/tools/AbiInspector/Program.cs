using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: AbiInspector <output.json> <assembly> [assembly ...]");
    return 2;
}

var filterPattern = Environment.GetEnvironmentVariable("ETCH_ABI_FILTER") ??
    "PluginFactory|ServerModule|ServerProcess|IClient$|IProcessLauncher|CommandLauncher|ExternalForm|DevGuide|Example";
var interesting = new Regex(
    filterPattern,
    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
var methodFilterPattern = Environment.GetEnvironmentVariable("ETCH_ABI_METHOD_FILTER");
var methodFilter = string.IsNullOrWhiteSpace(methodFilterPattern) ? null : new Regex(
    methodFilterPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
var reports = new List<object>();

foreach (var path in args.Skip(1))
{
    var includeAllTypes = Path.GetFileName(path).Contains("DevGuide", StringComparison.OrdinalIgnoreCase);
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    if (!pe.HasMetadata)
        throw new InvalidDataException($"PE image has no CLR metadata: {path}");

    var reader = pe.GetMetadataReader();
    var typeReferences = reader.TypeReferences.Select(handle => reader.GetTypeReference(handle))
        .Select(value => new
        {
            full_name = FormatReference(reader, value),
            resolution_scope = FormatResolutionScope(reader, value.ResolutionScope)
        })
        .Where(value => interesting.IsMatch(value.full_name))
        .OrderBy(value => value.full_name, StringComparer.Ordinal)
        .ToArray();
    var types = new List<object>();
    foreach (var handle in reader.TypeDefinitions)
    {
        var type = reader.GetTypeDefinition(handle);
        var ns = reader.GetString(type.Namespace);
        var name = reader.GetString(type.Name);
        var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        if (!includeAllTypes && !interesting.IsMatch(fullName) && methodFilter is null)
            continue;

        var methods = new List<object>();
        foreach (var methodHandle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            var decoded = method.DecodeSignature(new TypeNameProvider(reader), genericContext: null);
            var parameterNames = method.GetParameters().Select(parameterHandle => reader.GetParameter(parameterHandle))
                .Where(parameter => parameter.SequenceNumber > 0).OrderBy(parameter => parameter.SequenceNumber)
                .Select(parameter => reader.GetString(parameter.Name)).ToArray();
            methods.Add(new
            {
                name = reader.GetString(method.Name),
                attributes = method.Attributes.ToString(),
                custom_attributes = method.GetCustomAttributes().Select(handle => ReadCustomAttribute(reader, handle)).ToArray(),
                relative_virtual_address = method.RelativeVirtualAddress,
                il_hex = method.RelativeVirtualAddress == 0 ? null :
                    Convert.ToHexString(pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes() ?? []).ToLowerInvariant(),
                signature_hex = Convert.ToHexString(reader.GetBlobBytes(method.Signature)).ToLowerInvariant(),
                return_type = decoded.ReturnType,
                parameters = decoded.ParameterTypes.Select((parameter, index) => new
                {
                    name = index < parameterNames.Length ? parameterNames[index] : $"arg{index}",
                    type = parameter
                }).ToArray()
            });
        }
        if (!includeAllTypes && !interesting.IsMatch(fullName) && methodFilter is not null &&
            !methods.Any(value => methodFilter.IsMatch((string)value.GetType().GetProperty("name")!.GetValue(value)!))) // etch-self-reflection
            continue;
        var properties = type.GetProperties().Select(propertyHandle =>
        {
            var property = reader.GetPropertyDefinition(propertyHandle);
            return new { name = reader.GetString(property.Name), attributes = property.Attributes.ToString() };
        }).ToList();
        var events = type.GetEvents().Select(eventHandle =>
        {
            var eventDefinition = reader.GetEventDefinition(eventHandle);
            return new { name = reader.GetString(eventDefinition.Name), attributes = eventDefinition.Attributes.ToString() };
        }).ToList();
        var fields = type.GetFields().Select(fieldHandle =>
        {
            var field = reader.GetFieldDefinition(fieldHandle);
            var constantHandle = field.GetDefaultValue();
            return new
            {
                name = reader.GetString(field.Name),
                attributes = field.Attributes.ToString(),
                constant = constantHandle.IsNil ? null : ReadConstant(reader, constantHandle)
            };
        }).ToList();
        types.Add(new
        {
            full_name = fullName,
            attributes = type.Attributes.ToString(),
            custom_attributes = type.GetCustomAttributes().Select(handle => ReadCustomAttribute(reader, handle)).ToArray(),
            base_type = FormatEntity(reader, type.BaseType),
            interfaces = type.GetInterfaceImplementations().Select(interfaceHandle =>
                FormatEntity(reader, reader.GetInterfaceImplementation(interfaceHandle).Interface)).ToArray(),
            methods,
            properties,
            events,
            fields
        });
    }

    stream.Position = 0;
    var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    reports.Add(new
    {
        path,
        sha256 = hash,
        machine = pe.PEHeaders.CoffHeader.Machine.ToString(),
        cor_flags = pe.PEHeaders.CorHeader?.Flags.ToString(),
        metadata_version = reader.MetadataVersion,
        assembly = reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : null,
        assembly_version = reader.IsAssembly ? reader.GetAssemblyDefinition().Version.ToString() : null,
        interesting_type_references = typeReferences,
        interesting_types = types
    });
}

static object? ReadConstant(MetadataReader reader, ConstantHandle handle)
{
    var constant = reader.GetConstant(handle);
    var value = reader.GetBlobReader(constant.Value);
    return constant.TypeCode switch
    {
        ConstantTypeCode.Boolean => value.ReadBoolean(),
        ConstantTypeCode.Char => (char)value.ReadUInt16(),
        ConstantTypeCode.SByte => value.ReadSByte(),
        ConstantTypeCode.Byte => value.ReadByte(),
        ConstantTypeCode.Int16 => value.ReadInt16(),
        ConstantTypeCode.UInt16 => value.ReadUInt16(),
        ConstantTypeCode.Int32 => value.ReadInt32(),
        ConstantTypeCode.UInt32 => value.ReadUInt32(),
        ConstantTypeCode.Int64 => value.ReadInt64(),
        ConstantTypeCode.UInt64 => value.ReadUInt64(),
        ConstantTypeCode.Single => value.ReadSingle(),
        ConstantTypeCode.Double => value.ReadDouble(),
        ConstantTypeCode.String => value.ReadUTF16(value.Length),
        ConstantTypeCode.NullReference => null,
        _ => Convert.ToHexString(value.ReadBytes(value.Length)).ToLowerInvariant()
    };
}

var result = new
{
    schema = "org.etch.altium-managed-plugin-abi",
    version = "1.2.0",
    inspected_utc = DateTimeOffset.UtcNow,
    assemblies = reports
};
var options = new JsonSerializerOptions { WriteIndented = true };
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
File.WriteAllText(args[0], JsonSerializer.Serialize(result, options));
Console.WriteLine(JsonSerializer.Serialize(result, options));
return 0;

static string? FormatEntity(MetadataReader reader, EntityHandle handle)
{
    if (handle.IsNil)
        return null;
    return handle.Kind switch
    {
        HandleKind.TypeDefinition => FormatDefinition(reader, reader.GetTypeDefinition((TypeDefinitionHandle)handle)),
        HandleKind.TypeReference => FormatReference(reader, reader.GetTypeReference((TypeReferenceHandle)handle)),
        _ => handle.Kind.ToString()
    };
}

static string FormatDefinition(MetadataReader reader, TypeDefinition type)
{
    var ns = reader.GetString(type.Namespace);
    var name = reader.GetString(type.Name);
    return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
}

static string FormatReference(MetadataReader reader, TypeReference type)
{
    var ns = reader.GetString(type.Namespace);
    var name = reader.GetString(type.Name);
    return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
}

static string FormatResolutionScope(MetadataReader reader, EntityHandle handle)
{
    if (handle.IsNil) return "nil";
    return handle.Kind switch
    {
        HandleKind.AssemblyReference => reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)handle).Name),
        HandleKind.ModuleReference => reader.GetString(reader.GetModuleReference((ModuleReferenceHandle)handle).Name),
        HandleKind.TypeReference => FormatReference(reader, reader.GetTypeReference((TypeReferenceHandle)handle)),
        HandleKind.ModuleDefinition => "module",
        _ => handle.Kind.ToString()
    };
}

static object ReadCustomAttribute(MetadataReader reader, CustomAttributeHandle handle)
{
    var attribute = reader.GetCustomAttribute(handle);
    string? type = null;
    if (attribute.Constructor.Kind == HandleKind.MemberReference)
    {
        var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        type = FormatEntity(reader, constructor.Parent);
    }
    int? fixedInt32 = null;
    if (type is "System.Runtime.InteropServices.DispIdAttribute" or "System.Runtime.InteropServices.InterfaceTypeAttribute")
    {
        var value = reader.GetBlobReader(attribute.Value);
        if (value.RemainingBytes >= 6 && value.ReadUInt16() == 1)
            fixedInt32 = value.ReadInt32();
    }
    string? fixedString = null;
    if (type == "System.Runtime.InteropServices.GuidAttribute")
    {
        var value = reader.GetBlobReader(attribute.Value);
        if (value.RemainingBytes >= 2 && value.ReadUInt16() == 1)
            fixedString = value.ReadSerializedString();
    }
    return new
    {
        type,
        value_hex = Convert.ToHexString(reader.GetBlobBytes(attribute.Value)).ToLowerInvariant(),
        fixed_int32 = fixedInt32,
        fixed_string = fixedString
    };
}

sealed class TypeNameProvider(MetadataReader reader) : ISignatureTypeProvider<string, object?>
{
    public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', Math.Max(0, shape.Rank - 1))}]";
    public string GetByReferenceType(string elementType) => $"ref {elementType}";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
    public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(",", typeArguments)}>";
    public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
    public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
    public string GetModifiedType(string modifierType, string unmodifiedType, bool isRequired) => unmodifiedType;
    public string GetPinnedType(string elementType) => elementType;
    public string GetPointerType(string elementType) => $"{elementType}*";
    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
    public string GetSZArrayType(string elementType) => $"{elementType}[]";
    public string GetTypeFromDefinition(MetadataReader _, TypeDefinitionHandle handle, byte rawTypeKind) => Format(reader, reader.GetTypeDefinition(handle));
    public string GetTypeFromReference(MetadataReader _, TypeReferenceHandle handle, byte rawTypeKind) => Format(reader, reader.GetTypeReference(handle));
    public string GetTypeFromSpecification(MetadataReader _, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    private static string Format(MetadataReader metadata, TypeDefinition type) { var ns=metadata.GetString(type.Namespace);var name=metadata.GetString(type.Name);return string.IsNullOrEmpty(ns)?name:$"{ns}.{name}"; }
    private static string Format(MetadataReader metadata, TypeReference type) { var ns=metadata.GetString(type.Namespace);var name=metadata.GetString(type.Name);return string.IsNullOrEmpty(ns)?name:$"{ns}.{name}"; }
}
