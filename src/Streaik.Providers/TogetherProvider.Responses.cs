namespace Streaik.Providers;

internal sealed partial class TogetherProvider
{
    private readonly BearerTextEndpoints responses = new(clients, credentials, Id);
}
