using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace StarCitizen.Crewmate.Telemetry;

/// <summary>
/// The telemetry service's message, enum and service definitions, indexed by full name.
/// </summary>
public sealed class TelemetrySchema
{
    private readonly Dictionary<string, DescriptorProto> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EnumDescriptorProto> _enums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServiceDescriptorProto> _services = new(StringComparer.Ordinal);

    public TelemetrySchema(IEnumerable<FileDescriptorProto> files)
    {
        Files = [.. files];
        foreach (var file in Files)
        {
            var scope = file.Package;
            foreach (var message in file.MessageType)
            {
                IndexMessage(scope, message);
            }

            foreach (var enumType in file.EnumType)
            {
                _enums[Qualify(scope, enumType.Name)] = enumType;
            }

            foreach (var service in file.Service)
            {
                _services[Qualify(scope, service.Name)] = service;
            }
        }
    }

    public IReadOnlyList<FileDescriptorProto> Files { get; }

    public IReadOnlyCollection<string> MessageNames => _messages.Keys;

    public IReadOnlyCollection<string> EnumNames => _enums.Keys;

    public IReadOnlyDictionary<string, ServiceDescriptorProto> Services => _services;

    /// <summary>Reads the schema from a game executable such as <c>Bin64\StarCitizen.exe</c>.</summary>
    public static TelemetrySchema FromExecutable(string executablePath, string namePrefix = SchemaExtractor.DefaultPrefix)
    {
        var files = SchemaExtractor.Extract(File.ReadAllBytes(executablePath), namePrefix);
        if (files.Count == 0)
        {
            throw new InvalidDataException(
                $"'{executablePath}' contains no protobuf descriptors named '{namePrefix}*.proto'.");
        }

        return new TelemetrySchema(files);
    }

    /// <summary>Loads a schema saved with <see cref="ToDescriptorSet"/>.</summary>
    public static TelemetrySchema FromDescriptorSet(byte[] descriptorSet) =>
        new(FileDescriptorSet.Parser.ParseFrom(descriptorSet).File);

    /// <summary>Serializes the schema as a protobuf <c>FileDescriptorSet</c>.</summary>
    public byte[] ToDescriptorSet()
    {
        var set = new FileDescriptorSet();
        set.File.AddRange(Files);
        return set.ToByteArray();
    }

    public DescriptorProto? FindMessage(string fullName) =>
        _messages.GetValueOrDefault(fullName.TrimStart('.'));

    public EnumDescriptorProto? FindEnum(string fullName) =>
        _enums.GetValueOrDefault(fullName.TrimStart('.'));

    /// <summary>Finds a service by full name or by its unqualified name.</summary>
    public (string FullName, ServiceDescriptorProto Service)? FindService(string name)
    {
        if (_services.TryGetValue(name, out var exact))
        {
            return (name, exact);
        }

        foreach (var (fullName, service) in _services)
        {
            if (service.Name == name)
            {
                return (fullName, service);
            }
        }

        return null;
    }

    private void IndexMessage(string scope, DescriptorProto message)
    {
        var fullName = Qualify(scope, message.Name);
        _messages[fullName] = message;
        foreach (var nested in message.NestedType)
        {
            IndexMessage(fullName, nested);
        }

        foreach (var enumType in message.EnumType)
        {
            _enums[Qualify(fullName, enumType.Name)] = enumType;
        }
    }

    private static string Qualify(string scope, string name) =>
        string.IsNullOrEmpty(scope) ? name : $"{scope}.{name}";
}
