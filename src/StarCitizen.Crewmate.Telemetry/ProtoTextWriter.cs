using System.Text;
using Google.Protobuf.Reflection;
using FieldType = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Type;
using Label = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Label;

namespace StarCitizen.Crewmate.Telemetry;

/// <summary>
/// Renders a file descriptor as .proto source so a schema can be read and compared between
/// game builds.
/// </summary>
public static class ProtoTextWriter
{
    public static string Write(FileDescriptorProto file)
    {
        var text = new StringBuilder();
        var syntax = string.IsNullOrEmpty(file.Syntax) ? "proto2" : file.Syntax;
        text.AppendLine($"// {file.Name}, reconstructed from the descriptor embedded in the game executable.");
        text.AppendLine($"syntax = \"{syntax}\";");
        text.AppendLine();

        if (!string.IsNullOrEmpty(file.Package))
        {
            text.AppendLine($"package {file.Package};");
            text.AppendLine();
        }

        foreach (var dependency in file.Dependency)
        {
            text.AppendLine($"import \"{dependency}\";");
        }

        if (file.Dependency.Count > 0)
        {
            text.AppendLine();
        }

        foreach (var enumType in file.EnumType)
        {
            WriteEnum(text, enumType, 0);
            text.AppendLine();
        }

        foreach (var message in file.MessageType)
        {
            WriteMessage(text, message, file, 0);
            text.AppendLine();
        }

        foreach (var service in file.Service)
        {
            text.AppendLine($"service {service.Name} {{");
            foreach (var method in service.Method)
            {
                var input = (method.ClientStreaming ? "stream " : "") + TypeName(method.InputType, file);
                var output = (method.ServerStreaming ? "stream " : "") + TypeName(method.OutputType, file);
                text.AppendLine($"  rpc {method.Name}({input}) returns ({output});");
            }

            text.AppendLine("}");
            text.AppendLine();
        }

        return text.ToString().TrimEnd() + Environment.NewLine;
    }

    private static void WriteEnum(StringBuilder text, EnumDescriptorProto enumType, int depth)
    {
        var indent = new string(' ', depth * 2);
        text.AppendLine($"{indent}enum {enumType.Name} {{");
        foreach (var value in enumType.Value)
        {
            text.AppendLine($"{indent}  {value.Name} = {value.Number};");
        }

        text.AppendLine($"{indent}}}");
    }

    private static void WriteMessage(StringBuilder text, DescriptorProto message, FileDescriptorProto file, int depth)
    {
        var indent = new string(' ', depth * 2);
        text.AppendLine($"{indent}message {message.Name} {{");

        if (message.ReservedRange.Count > 0)
        {
            var ranges = message.ReservedRange.Select(range =>
                range.End - range.Start == 1 ? $"{range.Start}" : $"{range.Start} to {range.End - 1}");
            text.AppendLine($"{indent}  reserved {string.Join(", ", ranges)};");
        }

        if (message.ReservedName.Count > 0)
        {
            text.AppendLine($"{indent}  reserved {string.Join(", ", message.ReservedName.Select(name => $"\"{name}\""))};");
        }

        foreach (var enumType in message.EnumType)
        {
            WriteEnum(text, enumType, depth + 1);
        }

        var mapEntries = message.NestedType
            .Where(nested => nested.Options?.MapEntry == true)
            .ToDictionary(nested => nested.Name);

        foreach (var nested in message.NestedType)
        {
            if (!mapEntries.ContainsKey(nested.Name))
            {
                WriteMessage(text, nested, file, depth + 1);
            }
        }

        // A proto3 "optional" field is stored as a one-field oneof; only the others are real.
        var realOneofs = message.Field
            .Where(field => field.HasOneofIndex && !field.Proto3Optional)
            .Select(field => field.OneofIndex)
            .ToHashSet();
        var writtenOneofs = new HashSet<int>();

        foreach (var field in message.Field)
        {
            if (field.HasOneofIndex && realOneofs.Contains(field.OneofIndex))
            {
                if (!writtenOneofs.Add(field.OneofIndex))
                {
                    continue;
                }

                text.AppendLine($"{indent}  oneof {message.OneofDecl[field.OneofIndex].Name} {{");
                foreach (var member in message.Field.Where(f => f.HasOneofIndex && f.OneofIndex == field.OneofIndex))
                {
                    text.AppendLine($"{indent}    {TypeOf(member, file)} {member.Name} = {member.Number};");
                }

                text.AppendLine($"{indent}  }}");
                continue;
            }

            text.AppendLine($"{indent}  {FieldLine(field, file, mapEntries)}");
        }

        text.AppendLine($"{indent}}}");
    }

    private static string FieldLine(
        FieldDescriptorProto field,
        FileDescriptorProto file,
        Dictionary<string, DescriptorProto> mapEntries)
    {
        if (field.Label == Label.Repeated
            && field.Type == FieldType.Message
            && mapEntries.TryGetValue(field.TypeName[(field.TypeName.LastIndexOf('.') + 1)..], out var entry)
            && entry.Field.Count == 2)
        {
            var key = TypeOf(entry.Field.First(f => f.Number == 1), file);
            var value = TypeOf(entry.Field.First(f => f.Number == 2), file);
            return $"map<{key}, {value}> {field.Name} = {field.Number};";
        }

        var isProto3 = file.Syntax == "proto3";
        var label = field.Label switch
        {
            Label.Repeated => "repeated ",
            Label.Required => "required ",
            _ when field.Proto3Optional || !isProto3 => "optional ",
            _ => "",
        };

        return $"{label}{TypeOf(field, file)} {field.Name} = {field.Number};";
    }

    private static string TypeOf(FieldDescriptorProto field, FileDescriptorProto file) => field.Type switch
    {
        FieldType.Message or FieldType.Enum or FieldType.Group => TypeName(field.TypeName, file),
        _ => field.Type.ToString().ToLowerInvariant(),
    };

    private static string TypeName(string fullName, FileDescriptorProto file)
    {
        var name = fullName.TrimStart('.');
        var package = file.Package + ".";
        return package.Length > 1 && name.StartsWith(package, StringComparison.Ordinal) ? name[package.Length..] : name;
    }
}
