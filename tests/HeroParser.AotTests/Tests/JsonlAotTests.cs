using HeroParser.AotTests.Models;
using HeroParser.JsonLines.Writing;

namespace HeroParser.AotTests.Tests;

/// <summary>
/// AOT compatibility tests for JSONL read/write. Uses a generated <c>JsonSerializerContext</c>
/// to prove the typed paths are trim/AOT-safe.
/// </summary>
public static class JsonlAotTests
{
    public static void Run(TestRunner runner)
    {
        runner.PrintSection("JSONL Tests");

        runner.Run("JSONL: Typed read with JsonTypeInfo", TypedRead);
        runner.Run("JSONL: Typed write with JsonTypeInfo", TypedWrite);
        runner.Run("JSONL: Nested round-trip", NestedRoundTrip);
    }

    private static void TypedRead()
    {
        string jsonl = "{\"Name\":\"Alice\",\"Age\":30}\n{\"Name\":\"Bob\",\"Age\":25}\n";
        var people = Jsonl.DeserializeRecords(jsonl, JsonlAotContext.Default.JsonlPerson).ToList();

        if (people.Count != 2)
            throw new Exception($"Expected 2, got {people.Count}");
        if (people[0].Name != "Alice" || people[1].Age != 25)
            throw new Exception("Decoded values mismatch");
    }

    private static void TypedWrite()
    {
        JsonlPerson[] records = [new() { Name = "Charlie", Age = 35 }];
        string jsonl = Jsonl.WriteToText(records, JsonlAotContext.Default.JsonlPerson);

        if (!jsonl.Contains("Charlie") || !jsonl.Contains("35"))
            throw new Exception($"Output missing fields: {jsonl}");
    }

    private static void NestedRoundTrip()
    {
        JsonlChatExample[] examples =
        [
            new()
            {
                Messages =
                [
                    new() { Role = "user", Content = "hi" },
                    new() { Role = "assistant", Content = "hello" }
                ]
            }
        ];

        string jsonl = Jsonl.WriteToText(examples, JsonlAotContext.Default.JsonlChatExample);
        var roundtrip = Jsonl.DeserializeRecords(jsonl, JsonlAotContext.Default.JsonlChatExample).ToList();

        if (roundtrip.Count != 1) throw new Exception($"Expected 1, got {roundtrip.Count}");
        if (roundtrip[0].Messages.Count != 2) throw new Exception("Lost messages");
        if (roundtrip[0].Messages[0].Content != "hi") throw new Exception("Content mismatch");
        // Force a use of JsonlWriterBuilder<T> / JsonlAotWriterBuilder<T> / JsonlAotRecordReaderBuilder<T> AOT paths
        var directRead = Jsonl.Read(JsonlAotContext.Default.JsonlPerson)
            .WithMaxRows(10)
            .FromText("{\"Name\":\"Direct\",\"Age\":40}");
        var directList = directRead.ToList();
        if (directList.Count != 1 || directList[0].Name != "Direct")
            throw new Exception("Jsonl.Read(typeInfo) fluent chain failed");

        string fluentWrite = Jsonl.Write(JsonlAotContext.Default.JsonlPerson)
            .WithFinalNewline()
            .ToText([new() { Name = "Fluent", Age = 41 }]);
        if (!fluentWrite.Contains("Fluent") || !fluentWrite.EndsWith('\n'))
            throw new Exception("Jsonl.Write(typeInfo) fluent chain failed");

        string chainedWrite = Jsonl.Write<JsonlPerson>()
            .WithFinalNewline()
            .WithTypeInfo(JsonlAotContext.Default.JsonlPerson)
            .ToText([new() { Name = "Chained", Age = 42 }]);
        if (!chainedWrite.Contains("Chained"))
            throw new Exception("Jsonl.Write<T>().WithTypeInfo(...) fluent chain failed");

        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes("{\"Name\":\"Streamed\",\"Age\":43}\n");
        using var readStream = new MemoryStream(utf8, writable: false);
        var streamAsync = Jsonl.Read<JsonlPerson>()
            .WithMaxRows(10)
            .WithTypeInfo(JsonlAotContext.Default.JsonlPerson)
            .FromStreamAsync(readStream);
        int asyncCount = 0;
        var enumerator = streamAsync.GetAsyncEnumerator();
        try
        {
            while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                asyncCount++;
            }
        }
        finally
        {
            enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (asyncCount != 1)
            throw new Exception($"Expected 1 async record, got {asyncCount}");

        using var writeStream = new MemoryStream();
        Jsonl.Write<JsonlPerson>()
            .WithFinalNewline()
            .WithTypeInfo(JsonlAotContext.Default.JsonlPerson)
            .ToStreamAsync(writeStream, [new() { Name = "AsyncWritten", Age = 44 }], leaveOpen: true)
            .AsTask()
            .GetAwaiter()
            .GetResult();
        if (!System.Text.Encoding.UTF8.GetString(writeStream.ToArray()).Contains("AsyncWritten"))
            throw new Exception("Jsonl.Write<T>().WithTypeInfo(...).ToStreamAsync failed");
    }
}
