using System.Text;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace StarCitizen.Crewmate.Telemetry;

/// <summary>
/// Reads the protobuf file descriptors that the game executable embeds for its telemetry
/// service. Reading them from the installed build keeps field names and numbers in step
/// with every patch.
/// </summary>
public static class SchemaExtractor
{
    /// <summary>Path prefix shared by the telemetry .proto files.</summary>
    public const string DefaultPrefix = "sc/game/telemetry/";

    /// <summary>
    /// Returns every descriptor whose file name starts with <paramref name="namePrefix"/>,
    /// plus the descriptors those files import when the image contains them.
    /// </summary>
    public static IReadOnlyList<FileDescriptorProto> Extract(byte[] image, string namePrefix = DefaultPrefix)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentException.ThrowIfNullOrEmpty(namePrefix);

        var found = new Dictionary<string, FileDescriptorProto>(StringComparer.Ordinal);
        var searched = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        pending.Enqueue(namePrefix);

        while (pending.TryDequeue(out var needle))
        {
            if (!searched.Add(needle))
            {
                continue;
            }

            foreach (var file in Scan(image, needle))
            {
                if (!found.TryAdd(file.Name, file))
                {
                    continue;
                }

                foreach (var dependency in file.Dependency)
                {
                    if (!found.ContainsKey(dependency))
                    {
                        pending.Enqueue(dependency);
                    }
                }
            }
        }

        return [.. found.Values.OrderBy(file => file.Name, StringComparer.Ordinal)];
    }

    private static List<FileDescriptorProto> Scan(byte[] image, string needle)
    {
        var results = new List<FileDescriptorProto>();
        var needleBytes = Encoding.ASCII.GetBytes(needle);
        var offset = 0;

        while (offset < image.Length)
        {
            var hit = image.AsSpan(offset).IndexOf(needleBytes);
            if (hit < 0)
            {
                break;
            }

            var nameStart = offset + hit;
            offset = nameStart + 1;

            if (TryParseAt(image, nameStart, needleBytes.Length, out var file))
            {
                results.Add(file);
            }
        }

        return results;
    }

    /// <summary>
    /// A serialized FileDescriptorProto starts with field 1 (the file name): tag 0x0A, a
    /// one-byte length, then the name. The blob has no length prefix of its own, so the end
    /// is found by walking top-level fields until one falls outside the message definition.
    /// </summary>
    private static bool TryParseAt(byte[] image, int nameStart, int minNameLength, out FileDescriptorProto file)
    {
        file = null!;
        if (nameStart < 2 || image[nameStart - 2] != 0x0A)
        {
            return false;
        }

        int nameLength = image[nameStart - 1];
        if (nameLength < minNameLength || nameLength > 127 || nameStart + nameLength > image.Length)
        {
            return false;
        }

        var nameBytes = image.AsSpan(nameStart, nameLength);
        foreach (var b in nameBytes)
        {
            if (b is < 0x20 or > 0x7E)
            {
                return false;
            }
        }

        var name = Encoding.ASCII.GetString(nameBytes);
        if (!name.EndsWith(".proto", StringComparison.Ordinal))
        {
            return false;
        }

        var start = nameStart - 2;
        var fieldEnds = new List<int>();
        var position = start;
        var seenName = false;

        while (position < image.Length)
        {
            var cursor = position;
            if (!TryReadVarint(image, ref cursor, out var tag) || tag > uint.MaxValue)
            {
                break;
            }

            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (!IsFileDescriptorField(fieldNumber, wireType))
            {
                break;
            }

            if (fieldNumber == 1)
            {
                if (seenName)
                {
                    break;
                }

                seenName = true;
            }

            if (!TryReadVarint(image, ref cursor, out var value))
            {
                break;
            }

            if (wireType == 2)
            {
                if (value > (ulong)(image.Length - cursor))
                {
                    break;
                }

                cursor += (int)value;
            }

            position = cursor;
            fieldEnds.Add(position);
        }

        // Bytes after the blob can happen to look like one more field, so try the longest
        // candidate first and fall back to shorter ones until the parser accepts it.
        for (var i = fieldEnds.Count - 1; i >= 1; i--)
        {
            try
            {
                var candidate = FileDescriptorProto.Parser.ParseFrom(image, start, fieldEnds[i] - start);
                if (candidate.Name == name)
                {
                    file = candidate;
                    return true;
                }
            }
            catch (InvalidProtocolBufferException)
            {
            }
        }

        return false;
    }

    private static bool IsFileDescriptorField(int fieldNumber, int wireType) => fieldNumber switch
    {
        >= 1 and <= 9 => wireType == 2,
        10 or 11 => wireType is 0 or 2,
        12 or 15 => wireType == 2,
        14 => wireType == 0,
        _ => false,
    };

    private static bool TryReadVarint(byte[] data, ref int position, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && position < data.Length; shift += 7)
        {
            var b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        return false;
    }
}
