using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Forwarder;

namespace EssentialCSharp.Web.AppHost.Tests.Journeys;

/// <summary>
/// Stands in for the Azure Container Apps ingress in front of the production image: terminates TLS with a
/// throwaway certificate and forwards over plain HTTP to the container's port 8080, keeping the original
/// Host header and adding X-Forwarded-For and X-Forwarded-Proto, as the Container Apps ingress does.
/// Without it, the non-Development app redirects every plain-HTTP request to HTTPS.
/// </summary>
public sealed class FakeContainerAppsIngress : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpMessageInvoker _invoker;
    private Uri? _destination;

    private FakeContainerAppsIngress(WebApplication app, HttpMessageInvoker invoker, X509Certificate2 certificate)
    {
        _app = app;
        _invoker = invoker;
        Certificate = certificate;
    }

    /// <summary>The public HTTPS address readers and tests use, like the deployed site's URL.</summary>
    public Uri Url => new(_app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single() + "/");

    public X509Certificate2 Certificate { get; }

    /// <summary>Sets the container's plain-HTTP address once the AppHost has started it.</summary>
    public void RouteTo(Uri containerEndpoint) => _destination = containerEndpoint;

    public static async Task<FakeContainerAppsIngress> StartAsync()
    {
        X509Certificate2 certificate = CreateCertificate();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        builder.Services.AddHttpForwarder();

        WebApplication app = builder.Build();
        var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        });
        var ingress = new FakeContainerAppsIngress(app, invoker, certificate);
        app.Map("/{**path}", ingress.ForwardAsync);
        await app.StartAsync();
        return ingress;
    }

    /// <summary>An HTTP client for the public address that trusts only this ingress's certificate.</summary>
    public HttpClient CreateHttpClient(bool allowAutoRedirect = false)
    {
        string thumbprint = Certificate.Thumbprint;
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                string.Equals(certificate?.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase),
        };
        var client = new HttpClient(handler, disposeHandler: true) { BaseAddress = Url };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("EssentialCSharp-ProductionImageTests", "1.0"));
        return client;
    }

    private async Task ForwardAsync(HttpContext context, IHttpForwarder forwarder)
    {
        Uri destination = _destination
            ?? throw new InvalidOperationException($"{nameof(FakeContainerAppsIngress)} received a request before {nameof(RouteTo)} was called.");
        ForwarderError error = await forwarder.SendAsync(
            context, destination.GetLeftPart(UriPartial.Authority), _invoker, ForwarderRequestConfig.Empty, ContainerAppsTransformer.Instance);
        if (error != ForwarderError.None && !context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Round-trip through PKCS#12: Windows TLS can't use the ephemeral key CreateSelfSigned returns.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), password: null);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _invoker.Dispose();
        Certificate.Dispose();
    }

    private sealed class ContainerAppsTransformer : HttpTransformer
    {
        public static readonly ContainerAppsTransformer Instance = new();

        public override async ValueTask TransformRequestAsync(
            HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);
            proxyRequest.Headers.Host = httpContext.Request.Host.Value;
            proxyRequest.Headers.Remove("X-Forwarded-For");
            proxyRequest.Headers.Remove("X-Forwarded-Proto");
            proxyRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", httpContext.Connection.RemoteIpAddress?.ToString());
            proxyRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        }
    }
}
