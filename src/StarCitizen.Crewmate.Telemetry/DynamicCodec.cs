using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using FieldType = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Type;
using Label = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Label;

namespace StarCitizen.Crewmate.Telemetry;

/// <summary>
/// Converts protobuf wire bytes to JSON and back using a <see cref="TelemetrySchema"/>
/// loaded at run time. JSON keys are the proto field names and enum values are their names.
/// </summary>
public sealed class DynamicCodec(TelemetrySchema schema)
{
    /// <summary>JSON key that lists field numbers present on the wire but absent from the schema.</summary>
    public const string UnknownFieldsKey = "_unknown";

    private const int MaxDepth = 64;

    private readonly Dictionary<DescriptorProto, Dictionary<int, FieldDescriptorProto>> _fieldsByNumber = [];

    public JsonObject Decode(string messageName, byte[] data)
    {
        var message = schema.FindMessage(messageName)
            ?? throw new ArgumentException($"The schema has no message '{messageName}'.", nameof(messageName));
        return DecodeMessage(message, new CodedInputStream(data), 0);
    }

    /// <summary>
    /// Encodes scalar fields by name. Values convert with <see cref="Convert"/>, and an enum
    /// takes its numeric value.
    /// </summary>
    public byte[] Encode(string messageName, IEnumerable<KeyValuePair<string, object>> values)
    {
        var message = schema.FindMessage(messageName)
            ?? throw new ArgumentException($"The schema has no message '{messageName}'.", nameof(messageName));

        using var buffer = new MemoryStream();
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            foreach (var (name, value) in values)
            {
                var field = message.Field.FirstOrDefault(f => f.Name == name)
                    ?? throw new ArgumentException($"Message '{messageName}' has no field '{name}'.", nameof(values));
                WriteScalar(output, field, value);
            }
        }

        return buffer.ToArray();
    }

    private JsonObject DecodeMessage(DescriptorProto message, CodedInputStream input, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException("Message nesting exceeds the supported depth.");
        }

        var result = new JsonObject();
        var fields = FieldsOf(message);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var number = WireFormat.GetTagFieldNumber(tag);
            var wireType = WireFormat.GetTagWireType(tag);

            if (!fields.TryGetValue(number, out var field))
            {
                NoteUnknown(result, number);
                input.SkipLastField();
                continue;
            }

            var isPacked = field.Label == Label.Repeated
                && wireType == WireFormat.WireType.LengthDelimited
                && IsPackable(field.Type);

            if (!isPacked && wireType != WireTypeOf(field.Type))
            {
                NoteUnknown(result, number);
                input.SkipLastField();
                continue;
            }

            if (field.Label != Label.Repeated)
            {
                result[field.Name] = ReadValue(field, input, depth);
                continue;
            }

            if (result[field.Name] is not JsonArray array)
            {
                array = [];
                result[field.Name] = array;
            }

            if (isPacked)
            {
                var packed = new CodedInputStream(input.ReadBytes().ToByteArray());
                while (!packed.IsAtEnd)
                {
                    array.Add(ReadValue(field, packed, depth));
                }
            }
            else
            {
                array.Add(ReadValue(field, input, depth));
            }
        }

        return result;
    }

    private JsonNode? ReadValue(FieldDescriptorProto field, CodedInputStream input, int depth) => field.Type switch
    {
        FieldType.Double => Number(input.ReadDouble()),
        FieldType.Float => Number(input.ReadFloat()),
        FieldType.Int64 => JsonValue.Create(input.ReadInt64()),
        FieldType.Uint64 => JsonValue.Create(input.ReadUInt64()),
        FieldType.Int32 => JsonValue.Create(input.ReadInt32()),
        FieldType.Fixed64 => JsonValue.Create(input.ReadFixed64()),
        FieldType.Fixed32 => JsonValue.Create(input.ReadFixed32()),
        FieldType.Bool => JsonValue.Create(input.ReadBool()),
        FieldType.String => JsonValue.Create(input.ReadString()),
        FieldType.Bytes => JsonValue.Create(input.ReadBytes().ToBase64()),
        FieldType.Uint32 => JsonValue.Create(input.ReadUInt32()),
        FieldType.Sfixed32 => JsonValue.Create(input.ReadSFixed32()),
        FieldType.Sfixed64 => JsonValue.Create(input.ReadSFixed64()),
        FieldType.Sint32 => JsonValue.Create(input.ReadSInt32()),
        FieldType.Sint64 => JsonValue.Create(input.ReadSInt64()),
        FieldType.Enum => EnumValue(field.TypeName, input.ReadEnum()),
        FieldType.Message => ReadNested(field, input, depth),
        _ => throw new InvalidDataException($"Field '{field.Name}' has unsupported type {field.Type}."),
    };

    private JsonNode ReadNested(FieldDescriptorProto field, CodedInputStream input, int depth)
    {
        var bytes = input.ReadBytes().ToByteArray();
        var nested = schema.FindMessage(field.TypeName)
            ?? throw new InvalidDataException($"The schema has no message '{field.TypeName}'.");
        return DecodeMessage(nested, new CodedInputStream(bytes), depth + 1);
    }

    private JsonNode EnumValue(string enumName, int number)
    {
        var name = schema.FindEnum(enumName)?.Value.FirstOrDefault(v => v.Number == number)?.Name;
        return name is null ? JsonValue.Create(number) : JsonValue.Create(name);
    }

    // JSON has no NaN or infinity, so those values are written as strings.
    private static JsonNode Number(double value) =>
        double.IsFinite(value) ? JsonValue.Create(value) : JsonValue.Create(value.ToString());

    private static JsonNode Number(float value) =>
        float.IsFinite(value) ? JsonValue.Create(value) : JsonValue.Create(value.ToString());

    private static void NoteUnknown(JsonObject result, int number)
    {
        if (result[UnknownFieldsKey] is not JsonArray unknown)
        {
            unknown = [];
            result[UnknownFieldsKey] = unknown;
        }

        if (!unknown.Any(node => node!.GetValue<int>() == number))
        {
            unknown.Add(number);
        }
    }

    private Dictionary<int, FieldDescriptorProto> FieldsOf(DescriptorProto message)
    {
        if (!_fieldsByNumber.TryGetValue(message, out var fields))
        {
            fields = message.Field.ToDictionary(field => field.Number);
            _fieldsByNumber[message] = fields;
        }

        return fields;
    }

    private static bool IsPackable(FieldType type) =>
        type is not (FieldType.String or FieldType.Bytes or FieldType.Message or FieldType.Group);

    private static WireFormat.WireType WireTypeOf(FieldType type) => type switch
    {
        FieldType.Double or FieldType.Fixed64 or FieldType.Sfixed64 => WireFormat.WireType.Fixed64,
        FieldType.Float or FieldType.Fixed32 or FieldType.Sfixed32 => WireFormat.WireType.Fixed32,
        FieldType.String or FieldType.Bytes or FieldType.Message => WireFormat.WireType.LengthDelimited,
        FieldType.Group => WireFormat.WireType.StartGroup,
        _ => WireFormat.WireType.Varint,
    };

    private static void WriteScalar(CodedOutputStream output, FieldDescriptorProto field, object value)
    {
        output.WriteTag(field.Number, WireTypeOf(field.Type));
        switch (field.Type)
        {
            case FieldType.String: output.WriteString(Convert.ToString(value) ?? string.Empty); break;
            case FieldType.Bool: output.WriteBool(Convert.ToBoolean(value)); break;
            case FieldType.Int32: output.WriteInt32(Convert.ToInt32(value)); break;
            case FieldType.Int64: output.WriteInt64(Convert.ToInt64(value)); break;
            case FieldType.Uint32: output.WriteUInt32(Convert.ToUInt32(value)); break;
            case FieldType.Uint64: output.WriteUInt64(Convert.ToUInt64(value)); break;
            case FieldType.Float: output.WriteFloat(Convert.ToSingle(value)); break;
            case FieldType.Double: output.WriteDouble(Convert.ToDouble(value)); break;
            case FieldType.Enum: output.WriteEnum(Convert.ToInt32(value)); break;
            default:
                throw new NotSupportedException($"Field '{field.Name}' has type {field.Type}, which Encode does not write.");
        }
    }
}
