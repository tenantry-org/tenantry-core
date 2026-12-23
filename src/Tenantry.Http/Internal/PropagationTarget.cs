using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tenantry.Http.Internal;

/// <summary>
/// The service one client's requests carry the tenant to: the origin of the address given to <c>UseTenantry</c>, or else
/// of the base address the client's configuration gives it, which may differ between tenants or change while the
/// application runs.
/// </summary>
internal sealed class PropagationTarget(Uri address, HttpClientFactoryOptions? configuration = null)
{
    /// <summary>
    /// The target of the client <paramref name="name"/>: <paramref name="serviceAddress"/>, or else its configuration
    /// (<c>AddHttpClient(c =&gt; …)</c>, <c>ConfigureHttpClient</c>) applied to an HttpClient that never sends, to read
    /// the base address it sets.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is neither.</exception>
    public static PropagationTarget Of(string name, HttpClientFactoryOptions options, Uri? serviceAddress)
    {
        if (serviceAddress is not null)
            return new PropagationTarget(serviceAddress);

        // Without an address, the header would go to any host a request names.
        return BaseAddress(options) is { IsAbsoluteUri: true } address
            ? new PropagationTarget(address, options)
            : throw new InvalidOperationException(
                $"The HTTP client '{name}' calls UseTenantry(), but its registration sets no absolute BaseAddress, so " +
                "Tenantry cannot tell which service may receive the tenant. Set BaseAddress where the client is " +
                "registered (AddHttpClient(c => c.BaseAddress = …)), or pass the service's address to " +
                "UseTenantry(address), as for a gRPC client or a typed client that sets BaseAddress in its constructor.");
    }

    /// <summary>Whether the configuration of the client <paramref name="name"/> runs outside any request.</summary>
    public static bool CanReadAddress(IServiceProvider provider, string name)
    {
        try
        {
            BaseAddress(provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name));
            return true;
        }
#pragma warning disable CA1031 // The application's own configuration can throw anything
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    // A client's handler, and this with it, is created once and serves the requests of many tenants. So before a request
    // goes without the header, the base address is read again as it is now, for the tenant that is current now.
    public bool Allows(Uri? requestUri) =>
        requestUri is { IsAbsoluteUri: true } &&
        (Matches(requestUri, address) ||
         (configuration is not null && BaseAddress(configuration) is { IsAbsoluteUri: true } now && Matches(requestUri, now)));

    // An address a gRPC resolver reads (dns:///billing, static:///billing) never matches a request, which goes to an
    // address it resolves to. A gRPC channel sends to nothing else, so every request of the client is for the service.
    private static bool Matches(Uri requestUri, Uri service) =>
        !service.Scheme.Contains("http", StringComparison.OrdinalIgnoreCase) ||
        Uri.Compare(requestUri, service, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static Uri? BaseAddress(HttpClientFactoryOptions options)
    {
        using HttpClient probe = new(new NeverSends());

        foreach (var action in options.HttpClientActions)
            action(probe);

        return probe.BaseAddress;
    }

    private sealed class NeverSends : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The probe that reads a client's base address sends nothing.");
    }
}
