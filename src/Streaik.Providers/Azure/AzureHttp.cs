namespace Streaik.Providers.Azure;

internal static class AzureHttp
{
    internal static ProviderRequestException Rejected(string operation, HttpResponseMessage response)
        => new($"Azure {operation} failed.", (int)response.StatusCode switch
        {
            400 => 400, 413 => 413, 415 => 415, 422 => 422, 429 => 429, _ => 502
        });

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, string message, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        while (await stream.ReadAsync(chunk, ct) is > 0 and var read)
        {
            if (buffer.Length + read > limit) throw new ProviderRequestException(message, 413);
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
