using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.Deployment;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed record DeploymentEvidence(string Check, bool Passed, string Detail);

public sealed partial class DeploymentVerifier(IConfiguration configuration, HttpMessageHandler? publicTransport = null) : IDisposable
{
    private readonly HttpClient _local = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(12) };
    private readonly HttpClient _public = new(publicTransport ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectCallback = ConnectPublicAsync
    }) { Timeout = TimeSpan.FromSeconds(12) };

    public async Task<List<DeploymentEvidence>> VerifyAsync(DeploymentConfiguration target, string appUrl, string sha, CancellationToken ct)
    {
        var pages = target.Mode == DeploymentModes.Pages;
        var app = new Uri(appUrl, UriKind.Absolute);
        DeploymentPolicy.Require(app.Scheme == (pages ? "https" : "http") && app.UserInfo.Length == 0 &&
            (!pages || (app.IsDefaultPort && app.HostNameType == UriHostNameType.Dns)), "The deployment URL is outside the permitted verification target.");
        if (!pages)
        {
            var probeHost = configuration["Factory:Deployments:LocalProbeHost"] ??
                (Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true" ? "host.docker.internal" : "127.0.0.1");
            app = new UriBuilder(app) { Host = probeHost }.Uri;
        }
        var client = pages ? _public : _local;
        List<DeploymentEvidence> result = [];
        var (ok, body) = await ProbeAsync(client, app, ct);
        result.Add(new("Application endpoint", ok, ok ? "HTTP success with a response body." : "The application did not return a successful response with content."));
        if (pages)
        {
            var marker = await ProbeAsync(client, new Uri(app, "factory-deployment-sha.txt"), ct);
            var matches = marker.Ok && marker.Body.Trim() == sha;
            result.Add(new("Deployed commit", matches, matches ? sha : "The published commit marker does not match."));
            var assets = HtmlAsset().Matches(body).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
                .Where(s => !s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                .Select(s => Uri.TryCreate(app, s, out var uri) ? uri : null)
                .OfType<Uri>().Where(uri => uri.Scheme == "https" && uri.Host == app.Host && uri.Port == app.Port)
                .Distinct().Take(20);
            foreach (var asset in assets)
            {
                var response = await ProbeAsync(client, asset, ct);
                var valid = response.Ok && !response.Body.TrimStart().StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) &&
                    !response.Body.TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase);
                result.Add(new("Static asset", valid, asset.AbsolutePath));
            }
        }
        var probes = System.Text.Json.JsonSerializer.Deserialize<DeploymentProbe[]>(target.ProbesJson, DeploymentPolicy.Json) ?? [];
        foreach (var probe in probes)
        {
            var relative = probe.Path.TrimStart('/');
            var smoke = new Uri(app, relative);
            var observed = await ProbeAsync(client, smoke, ct);
            var passed = observed.Ok && (probe.ExpectedContent is null || observed.Body.Contains(probe.ExpectedContent, StringComparison.Ordinal));
            result.Add(new("Smoke test", passed, probe.Path));
        }
        return result;
    }

    private static async Task<(bool Ok, string Body)> ProbeAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (!response.IsSuccessStatusCode)
                return (false, "");
            await using var stream = await response.Content.ReadAsStreamAsync(bounded.Token);
            using var reader = new StreamReader(stream);
            var buffer = new char[262144];
            var chars = await reader.ReadBlockAsync(buffer.AsMemory(), bounded.Token);
            return (chars > 0, new string(buffer, 0, chars));
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (false, "");
        }
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        foreach (var address in addresses.Where(IsPublicAddress))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("The Pages host did not resolve to a public address.");
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Length == 16)
            return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] is 0x01 or 0x02);
        return b[0] is not (0 or 10 or 127 or >= 224) && !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
            !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
            !(b[0] == 192 && b[1] is 0 or 168) && !(b[0] == 198 && b[1] is 18 or 19);
    }

    [GeneratedRegex("""<(?:script\b[^>]*?\bsrc|link\b[^>]*?\bhref|img\b[^>]*?\bsrc)\s*=\s*["']([^"']+)["']""",
        RegexOptions.IgnoreCase, 250)]
    private static partial Regex HtmlAsset();

    public void Dispose()
    {
        _local.Dispose();
        _public.Dispose();
    }
}
