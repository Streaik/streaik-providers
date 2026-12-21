using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SciSpaceProvider
{
    internal const string ArtifactTool = "scispace_artifact";

    private static async IAsyncEnumerable<ResponseStreamPart> CompleteAsync(AgentResponses wire, HttpClient client, string key,
        JsonElement run, string? requestId, string[] pendingCleanup, [EnumeratorCancellation] CancellationToken ct)
    {
        run = Safe(run, key);
        var output = Property(run, "output");
        var status = String(run, "status");
        var reason = String(run, "stop_reason");
        var runId = String(run, "id");
        var artifactRun = Identifier(runId) ? runId : Guid.NewGuid().ToString("N");
        var text = String(output, "text") ?? "";
        var citations = Array(Property(output, "citations")).Select(citation => Citation(citation, text)).ToArray();
        if (text.Length != 0 || citations.Length != 0)
            foreach (var part in wire.Text(text, citations)) yield return part;

        var remaining = AttachmentLimit;
        List<object> warnings = [];
        if (pendingCleanup.Length != 0) warnings.Add(new { code = "attachment_cleanup_unconfirmed", file_ids = pendingCleanup });
        foreach (var artifact in Array(Property(output, "artifacts")))
        {
            var id = String(artifact, "id");
            if (!FileId(id) || String(artifact, "scope_id") != String(run, "task_id"))
            {
                warnings.Add(new { code = "invalid_artifact", file_id = id });
                continue;
            }
            var name = String(artifact, "name") ?? id!;
            // SciSpace can reuse a file ID when the next run rewrites the same path.
            var uri = $"scispace:artifact/{artifactRun}/{id}";
            var details = new { uri, filename = name, artifact };
            object? resource = null;
            if (remaining > 0 && !(Number(artifact, "size_bytes") > remaining))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    using var request = Request(HttpMethod.Get, $"{Files}/{id}/content", key, "application/octet-stream");
                    using var response = await NativeHttp.SendAsync(client, request, deadline.Token);
                    if (response.Content.Headers.ContentLength > remaining) throw new IOException("SciSpace artifact exceeds inline limits.");
                    var version = String(artifact, "version");
                    if (version is not null && response.Headers.ETag is { } tag && tag.Tag != $"\"{version}\"")
                        throw new IOException("SciSpace artifact changed after the run completed.");
                    await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
                    var blob = await BoundedBase64Async(body, remaining, deadline.Token);
                    if (!System.Buffers.Text.Base64.IsValid(blob, out var length) || Number(artifact, "size_bytes") is long size && size != length)
                        throw new IOException("SciSpace did not return the complete artifact.");
                    remaining -= length;
                    var mime = response.Content.Headers.ContentType?.MediaType ?? String(artifact, "mime_type") ?? "application/octet-stream";
                    resource = new { type = "resource", resource = new { uri, name, mimeType = mime, blob } };
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or ProviderRequestException or OperationCanceledException) { }
            }
            if (resource is null) warnings.Add(new { code = "artifact_download_unavailable", file_id = id });
            var result = Element(new { content = resource is null ? System.Array.Empty<object>() : new[] { resource }, structuredContent = details });
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"scispace-artifact-{artifactRun}-{wire.NextIndex}", ArtifactTool, result,
                new { file_id = id }))) yield return part;
        }

        var nativeUsage = Property(run, "usage");
        var usage = nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
        var metadata = new { task_id = String(run, "task_id"), run_id = runId, status, stop_reason = reason,
            request_id = requestId is null ? null : Redact(requestId, key), run, warnings };
        var resultStatus = status is "completed" or "failed" ? status : "incomplete";
        var terminal = wire.Result(resultStatus, metadata, usage);
        if (String(nativeUsage, "unit") is (null or "USD") && ReportedProviderCost.Amount(Property(nativeUsage, "cost")) is { } cost)
            (terminal.Metadata ??= [])["gateway"] = ReportedProviderCost.Gateway(default, cost);
        if (resultStatus == "failed")
        {
            var error = Property(run, "error");
            terminal.Error = new() { Code = String(error, "code") ?? "scispace_run_failed", Message = String(error, "message") ?? "The SciSpace run failed." };
            yield return wire.Failed(terminal);
        }
        else if (resultStatus == "incomplete")
        {
            terminal.IncompleteDetails = Element(new { reason = reason switch { "content_blocked" => "content_filter", "output_limit" => "max_output_tokens", _ => reason } });
            yield return wire.Incomplete(terminal);
        }
        else yield return wire.Finished(terminal);
    }

    private static object Citation(JsonElement raw, string text)
    {
        var kind = String(raw, "type");
        var label = String(raw, "label");
        var title = String(raw, "title") ?? String(raw, "path") ?? label ?? "SciSpace source";
        var url = kind == "paper" && String(raw, "doi") is { Length: > 0 } doi
            ? "https://doi.org/" + string.Join('/', doi.Split('/').Select(Uri.EscapeDataString)) : String(raw, "url");
        var offset = string.IsNullOrEmpty(label) ? -1 : text.IndexOf(label, StringComparison.Ordinal);
        var index = offset < 0 ? 0 : offset;
        if (Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme is "https" or "http" && link.UserInfo.Length == 0)
            return new { type = "url_citation", url, title, start_index = index, end_index = offset < 0 ? text.Length : offset + label!.Length, raw };
        return new { type = "file_citation", file_id = String(raw, "file_id") ?? String(raw, "paper_id"), filename = title, index, raw };
    }
}
