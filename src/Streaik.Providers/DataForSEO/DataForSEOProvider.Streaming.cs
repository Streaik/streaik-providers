using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class DataForSEOProvider
{
    private static ResponseResult MapResponse(string endpoint, string model, JsonElement body, JsonElement task, JsonElement result, JsonElement items)
    {
        var id = String(task, "id") ?? $"dataforseo_{Guid.NewGuid():N}";
        var output = new List<object>();
        foreach (var item in Array(items))
        {
            var sections = Array(Property(item, "sections")).Where(s => String(s, "text") is not null).ToArray();
            if (sections.Length == 0) continue;
            var itemId = $"{id}_{output.Count}";
            switch (String(item, "type"))
            {
                case "message":
                    output.Add(new ResponseInputMessage { Id = itemId, Role = ResponseRole.Assistant, Status = "completed",
                        Content = new ResponseMessageContent(sections.Select(section => (ResponseContentPart)new OutputTextPart(String(section, "text")!)
                        { Annotations = Citations(section) }).ToList()) });
                    break;
                case "reasoning":
                    output.Add(new ResponseReasoningItem { Id = itemId, Status = "completed",
                        Summary = sections.Select(s => new ResponseReasoningSummaryTextPart { Text = String(s, "text")! }).ToList() });
                    break;
            }
        }
        var input = Int(result, "input_tokens");
        var completion = Int(result, "output_tokens");
        var reasoning = Int(result, "reasoning_tokens");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var actualModel = String(result, "model_name") ?? model;
        return new ResponseResult { Id = id, Model = $"{endpoint}/{actualModel}", Status = "completed", CreatedAt = now, CompletedAt = now, Output = output,
            Usage = input is null && completion is null && reasoning is null ? null : new ResponseUsage { InputTokens = input, OutputTokens = completion,
                TotalTokens = input + completion, OutputTokensDetails = reasoning is null ? null : new() { ReasoningTokens = reasoning } },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
                { [Id] = new { endpoint, raw = body } }, Json) } };
    }

    private static object[] Citations(JsonElement section)
        => Array(Property(section, "annotations")).Select(a => (Url: String(a, "url"), Title: String(a, "title"),
            Start: Int(a, "start_index"), End: Int(a, "end_index")))
            .Where(a => !string.IsNullOrWhiteSpace(a.Url) && a.Start >= 0 && a.End >= a.Start)
            .Select(a => (object)new { type = "url_citation", url = a.Url, title = a.Title ?? a.Url, start_index = a.Start, end_index = a.End }).ToArray();

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // The live endpoint returns a single JSON result; emit the existing Responses events from that result.
        var result = await CreateResponseAsync(request, headers, ct);
        var seq = 0;
        yield return new ResponseCreated { SequenceNumber = seq++, Response = new ResponseResult
            { Id = result.Id, Model = result.Model, CreatedAt = result.CreatedAt, Status = "in_progress" } };
        var outputIndex = 0;
        foreach (var item in result.Output)
        {
            ct.ThrowIfCancellationRequested();
            if (item is ResponseInputMessage { Id: { } id } message)
            {
                yield return new ResponseOutputItemAdded { SequenceNumber = seq++, OutputIndex = outputIndex,
                    Item = new() { Id = id, Role = "assistant", Type = "message", Status = "in_progress" } };
                var index = 0;
                foreach (var text in (message.Content.Parts ?? []).OfType<OutputTextPart>())
                {
                    yield return new ResponseContentPartAdded { SequenceNumber = seq++, OutputIndex = outputIndex, ItemId = id, ContentIndex = index,
                        Part = StreamPart(new OutputTextPart("")) };
                    yield return new ResponseOutputTextDelta { SequenceNumber = seq++, Outputindex = outputIndex, ItemId = id, ContentIndex = index, Delta = text.Text };
                    for (var i = 0; i < text.Annotations.Length; i++)
                        yield return new ResponseOutputTextAnnotationAdded { SequenceNumber = seq++, OutputIndex = outputIndex, ItemId = id,
                            ContentIndex = index, AnnotationIndex = i, Annotation = JsonSerializer.SerializeToElement(text.Annotations[i], Json)
                                .Deserialize<ResponseStreamAnnotation>(ResponseJson.Default)! };
                    yield return new ResponseOutputTextDone { SequenceNumber = seq++, Outputindex = outputIndex, ItemId = id, ContentIndex = index, Text = text.Text };
                    yield return new ResponseContentPartDone { SequenceNumber = seq++, OutputIndex = outputIndex, ItemId = id, ContentIndex = index++, Part = StreamPart(text) };
                }
            }
            else if (item is ResponseReasoningItem { Id: { } thoughtId } thought)
            {
                yield return new ResponseOutputItemAdded { SequenceNumber = seq++, OutputIndex = outputIndex,
                    Item = new() { Id = thoughtId, Type = "reasoning", Status = "in_progress" } };
                for (var i = 0; i < thought.Summary.Count; i++)
                {
                    var part = thought.Summary[i];
                    yield return new ResponseReasoningSummaryTextDelta { SequenceNumber = seq++, OutputIndex = outputIndex, ItemId = thoughtId, SummaryIndex = i, Delta = part.Text };
                    yield return new ResponseReasoningSummaryTextDone { SequenceNumber = seq++, OutputIndex = outputIndex, ItemId = thoughtId, SummaryIndex = i, Text = part.Text };
                }
            }
            yield return new ResponseOutputItemDone { SequenceNumber = seq++, OutputIndex = outputIndex++,
                Item = JsonSerializer.SerializeToElement(item, ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)! };
        }
        yield return new ResponseCompleted { SequenceNumber = seq, Response = result };
    }

    private static ResponseStreamContentPart StreamPart(OutputTextPart text)
        => JsonSerializer.SerializeToElement(text, ResponseJson.Default).Deserialize<ResponseStreamContentPart>(ResponseJson.Default)!;
}
