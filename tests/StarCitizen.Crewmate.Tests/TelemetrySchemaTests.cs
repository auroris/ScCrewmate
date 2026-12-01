using Google.Protobuf;
using Google.Protobuf.Reflection;
using StarCitizen.Crewmate.Telemetry;
using FieldType = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Type;
using Label = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Label;

namespace StarCitizen.Crewmate.Tests;

public class TelemetrySchemaTests
{
    private const string Package = "sc.game.telemetry.v1";

    private static FieldDescriptorProto Field(string name, int number, FieldType type, string? typeName = null, Label label = Label.Optional)
    {
        var field = new FieldDescriptorProto { Name = name, Number = number, Type = type, Label = label };
        if (typeName is not null)
        {
            field.TypeName = $".{Package}.{typeName}";
        }

        return field;
    }

    private static FileDescriptorProto TypesFile() => new()
    {
        Name = "sc/game/telemetry/v1/types.proto",
        Package = Package,
        Syntax = "proto3",
        EnumType =
        {
            new EnumDescriptorProto
            {
                Name = "CrewRole",
                Value =
                {
                    new EnumValueDescriptorProto { Name = "CREW_ROLE_UNSPECIFIED", Number = 0 },
                    new EnumValueDescriptorProto { Name = "CREW_ROLE_GUNNER", Number = 2 },
                },
            },
        },
        MessageType =
        {
            new DescriptorProto
            {
                Name = "ActorState",
                Field =
                {
                    Field("crew_role", 2, FieldType.Enum, "CrewRole"),
                    Field("seat_name", 3, FieldType.String),
                },
            },
        },
    };

    private static FileDescriptorProto ApiFile() => new()
    {
        Name = "sc/game/telemetry/v1/api.proto",
        Package = Package,
        Syntax = "proto3",
        Dependency = { "sc/game/telemetry/v1/types.proto" },
        MessageType =
        {
            new DescriptorProto { Name = "StreamRequest" },
            new DescriptorProto
            {
                Name = "StreamResponse",
                Field =
                {
                    Field("actor", 6, FieldType.Message, "ActorState"),
                    Field("shield_faces", 7, FieldType.Float, label: Label.Repeated),
                    Field("balance", 8, FieldType.Int64),
                },
                ReservedRange = { new DescriptorProto.Types.ReservedRange { Start = 1, End = 3 } },
            },
        },
        Service =
        {
            new ServiceDescriptorProto
            {
                Name = "GameTelemetryService",
                Method =
                {
                    new MethodDescriptorProto
                    {
                        Name = "TelemetryStream",
                        InputType = $".{Package}.StreamRequest",
                        OutputType = $".{Package}.StreamResponse",
                        ServerStreaming = true,
                    },
                },
            },
        },
    };

    /// <summary>Lays descriptors out as a native binary does: surrounded by unrelated bytes.</summary>
    private static byte[] FakeImage(params FileDescriptorProto[] files)
    {
        var random = new Random(1234);
        using var image = new MemoryStream();
        foreach (var file in files)
        {
            var noise = new byte[4096];
            random.NextBytes(noise);
            image.Write(noise);
            image.Write(file.ToByteArray());
            image.WriteByte(0);
        }

        image.Write("a stray sc/game/telemetry/ string that is not a descriptor"u8);
        return image.ToArray();
    }

    [Fact]
    public void ExtractFindsDescriptorsEmbeddedInABinary()
    {
        var files = SchemaExtractor.Extract(FakeImage(ApiFile(), TypesFile()));

        Assert.Equal(["sc/game/telemetry/v1/api.proto", "sc/game/telemetry/v1/types.proto"], files.Select(f => f.Name));
        Assert.Equal(ApiFile(), files[0]);
        Assert.Equal(TypesFile(), files[1]);
    }

    [Fact]
    public void SchemaIndexesMessagesEnumsAndServices()
    {
        var schema = new TelemetrySchema([ApiFile(), TypesFile()]);

        Assert.NotNull(schema.FindMessage($".{Package}.ActorState"));
        Assert.NotNull(schema.FindEnum($"{Package}.CrewRole"));
        Assert.Equal($"{Package}.GameTelemetryService", schema.FindService("GameTelemetryService")?.FullName);

        var reloaded = TelemetrySchema.FromDescriptorSet(schema.ToDescriptorSet());
        Assert.Equal(schema.Files, reloaded.Files);
    }

    [Fact]
    public void DecodeNamesFieldsAndEnumValues()
    {
        var codec = new DynamicCodec(new TelemetrySchema([ApiFile(), TypesFile()]));

        using var actor = new MemoryStream();
        using (var output = new CodedOutputStream(actor, leaveOpen: true))
        {
            output.WriteTag(2, WireFormat.WireType.Varint);
            output.WriteEnum(2);
            output.WriteTag(3, WireFormat.WireType.LengthDelimited);
            output.WriteString("turret_top");
        }

        using var frame = new MemoryStream();
        using (var output = new CodedOutputStream(frame, leaveOpen: true))
        {
            output.WriteTag(6, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(actor.ToArray()));
            output.WriteTag(7, WireFormat.WireType.LengthDelimited);
            output.WriteLength(8);
            output.WriteFloat(0.5f);
            output.WriteFloat(1f);
            output.WriteTag(8, WireFormat.WireType.Varint);
            output.WriteInt64(125_000);
            output.WriteTag(99, WireFormat.WireType.Varint);
            output.WriteInt32(1);
        }

        var json = codec.Decode($"{Package}.StreamResponse", frame.ToArray());

        Assert.Equal(
            """{"actor":{"crew_role":"CREW_ROLE_GUNNER","seat_name":"turret_top"},"shield_faces":[0.5,1],"balance":125000,"_unknown":[99]}""",
            json.ToJsonString());
    }

    [Fact]
    public void EncodeWritesScalarFieldsByName()
    {
        var codec = new DynamicCodec(new TelemetrySchema([ApiFile(), TypesFile()]));

        var bytes = codec.Encode($"{Package}.ActorState", new Dictionary<string, object>
        {
            ["seat_name"] = "pilot_seat",
            ["crew_role"] = 2,
        });

        Assert.Equal(
            """{"seat_name":"pilot_seat","crew_role":"CREW_ROLE_GUNNER"}""",
            codec.Decode($"{Package}.ActorState", bytes).ToJsonString());
    }

    [Fact]
    public void ProtoTextShowsFieldsReservedNumbersAndStreaming()
    {
        var text = ProtoTextWriter.Write(ApiFile());

        Assert.Contains("syntax = \"proto3\";", text);
        Assert.Contains("import \"sc/game/telemetry/v1/types.proto\";", text);
        Assert.Contains("  reserved 1 to 2;", text);
        Assert.Contains("  ActorState actor = 6;", text);
        Assert.Contains("  repeated float shield_faces = 7;", text);
        Assert.Contains("  rpc TelemetryStream(StreamRequest) returns (stream StreamResponse);", text);
    }
}
