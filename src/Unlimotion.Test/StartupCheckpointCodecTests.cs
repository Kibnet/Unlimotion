using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Unlimotion.Domain;
using Unlimotion.Storage.Checkpoints;
using Unlimotion.TaskTree;

namespace Unlimotion.Test;

public sealed class StartupCheckpointCodecTests
{
    [Test]
    [Arguments("integer")]
    [Arguments("unsigned")]
    [Arguments("double")]
    [Arguments("single")]
    [Arguments("decimal")]
    [Arguments("bigint")]
    [Arguments("bytes")]
    [Arguments("uri")]
    [Arguments("guid")]
    [Arguments("timespan")]
    [Arguments("date-utc")]
    [Arguments("date-local")]
    [Arguments("date-unspecified")]
    [Arguments("offset")]
    [Arguments("undefined")]
    [Arguments("raw")]
    public async Task TaggedValue_PreservesExactClrKindBitsAndPublicDateSemantics(string kind)
    {
        JToken token = kind switch
        {
            "integer" => new JValue(long.MinValue),
            "unsigned" => new JValue(ulong.MaxValue),
            "double" => new JValue(BitConverter.Int64BitsToDouble(long.MinValue)),
            "single" => new JValue((object)BitConverter.Int32BitsToSingle(int.MinValue)),
            "decimal" => new JValue(new decimal(120, 0, 0, false, 2)),
            "bigint" => new JValue(BigInteger.Pow(10, 90)),
            "bytes" => new JValue(new byte[] { 1, 2, 3 }),
            "uri" => new JValue(new Uri("relative%20path?q=1", UriKind.Relative)),
            "guid" => new JValue(Guid.Parse("f4d1f1d0-78d0-4dca-8eee-c7db787b0b55")),
            "timespan" => new JValue(TimeSpan.FromTicks(123456789)),
            "date-utc" => new JValue(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234567)),
            "date-local" => new JValue(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Local).AddTicks(1234567)),
            "date-unspecified" => new JValue(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Unspecified).AddTicks(1234567)),
            "offset" => new JValue(new DateTimeOffset(2020, 2, 3, 4, 5, 6, TimeSpan.FromHours(5.5)).AddTicks(1234567)),
            "undefined" => JValue.CreateUndefined(),
            "raw" => new JRaw("{\"raw\":1}"),
            _ => throw new ArgumentException(kind)
        };
        var models = Models(token);
        var decoded = CacheCodec.Decode(CacheCodec.Encode(models));
        await Assert.That(CheckpointModel.Fingerprint(decoded)).IsEqualTo(CheckpointModel.Fingerprint(models));
        await Assert.That(CheckpointModel.SameDates(CheckpointModel.LocalDates(models), CheckpointModel.LocalDates(decoded))).IsTrue();
    }

    [Test]
    public async Task FreshDecode_OwnsByteArraysAndNestedContainers_AndNormalizesOnlyCloneLists()
    {
        var models = Models(new JArray(new JValue(new byte[] { 7, 8 }), new JObject { ["child"] = "original" }));
        models[0].ContainsTasks = null!;
        models[0].Repeater = new RepeaterPattern { Pattern = null! };
        models[0].CompletionCriteria = [new() { Id = "criterion", ExtensionData = new Dictionary<string, JToken> { ["x"] = new JArray(1) } }];
        var decoded = CacheCodec.Decode(CacheCodec.Encode(models));
        var graph = CheckpointOwnedGraph.BuildOwnedGraph(decoded, new Dictionary<string, string> { ["task"] = "task.json" });
        await Assert.That(CheckpointModel.Fingerprint(graph.Tasks.ToArray()))
            .IsEqualTo(CheckpointModel.Fingerprint(models.Select(TaskItemSnapshot.Clone).ToArray()));
        var nested = (JArray)decoded[0].ExtensionData!["__TypedExtensions"];
        ((byte[])((JValue)nested[0]).Value!)[0] = 99;
        ((JObject)nested[1])["child"] = "changed";
        await Assert.That(((byte[])((JValue)((JArray)models[0].ExtensionData!["__TypedExtensions"])[0]).Value!)[0]).IsEqualTo((byte)7);
        await Assert.That(((JArray)models[0].ExtensionData!["__TypedExtensions"])[1]["child"]!.Value<string>()).IsEqualTo("original");
        await Assert.That(decoded[0].ContainsTasks).IsEmpty();
        await Assert.That(decoded[0].Repeater!.Pattern).IsNull();
    }

    [Test]
    [Arguments("null")]
    [Arguments("[] []")]
    [Arguments("[/*comment*/]")]
    [Arguments("[{\"Id\":\"one\",\"Id\":\"two\"}]")]
    [Arguments("[{\"unexpected\":1}]")]
    [Arguments("[{}] trailing")]
    public async Task StrictDecoder_RejectsUnsupportedShape(string json) =>
        await Assert.That(() => CacheCodec.Decode(Encoding.UTF8.GetBytes(json))).Throws<CodecRejected>();

    [Test]
    public async Task Container_RejectsHugeSparseFileBeforeReadingPayload()
    {
        using var f = new FileTaskStorageCheckpointTests.Fixture();
        var path = Path.Combine(f.Tasks, "huge.cache");
        using (var stream = File.Create(path)) stream.SetLength(36L * 1024 * 1024 + 1);
        await Assert.That(() => CheckpointContainer.Read(path)).Throws<CodecRejected>();
    }

    [Test]
    public async Task OwningGraph_RejectsSharedMutableInput()
    {
        var models = Models(new JArray(1));
        models[0].ParentTasks = models[0].ContainsTasks;
        await Assert.That(() => CheckpointOwnedGraph.BuildOwnedGraph(models, new Dictionary<string, string> { ["task"] = "task" }))
            .Throws<CodecRejected>();
    }

    private static TaskItem[] Models(JToken token) => [new TaskItem
    {
        Id = "task", CreatedDateTime = new DateTimeOffset(2020, 2, 3, 4, 5, 6, TimeSpan.FromHours(3)).AddTicks(1234567),
        ExtensionData = new Dictionary<string, JToken> { ["__TypedExtensions"] = token, ["null-token"] = null! }
    }];
}
