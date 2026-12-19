using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static FactoryCentral.Infrastructure.Deployment.DeploymentPolicy;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed record ManagedCompose(JsonObject Model, string Service, int ContainerPort, string[] RequiredServices,
    string[] HealthServices, Dictionary<string, string> Interpolation, Dictionary<string, string>? OptionalDefaults = null);

public static partial class ComposeDeploymentPolicy
{
    public static string InfrastructureFingerprint(string source)
    {
        var compose = Map(ParseCompose(source), "Compose");
        var services = Map(compose["services"], "services");
        return JsonSerializer.Serialize(new
        {
            volumes = compose["volumes"],
            services = services.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e =>
            {
                var service = Map(e.Value, "service");
                var image = TextOrNull(service["image"]);
                return new { service = e.Key, ports = service["ports"], mounts = service["volumes"],
                    databaseImage = image is not null && IsDatabaseImage(image) ? image : null, environment = service["environment"] };
            })
        }, Json);
    }

    public static ManagedCompose Prepare(string source, Func<string, string?> readFile, string project, string sha, int hostPort)
    {
        var root = Map(ParseCompose(source), "Compose");
        Keys(root, "name version services volumes networks");
        var services = Map(root["services"], "services");
        Require(services.Count is > 0 and <= 12, "Compose requires between one and twelve services.");
        var volumes = root["volumes"] is { } v ? Map(v, "volumes") : new JsonObject();
        foreach (var (name, value) in volumes.ToArray())
        {
            Require(Name().IsMatch(name) && (value is JsonObject { Count: 0 } || TextOrNull(value) == ""),
                "Volumes must be project-managed named volumes with no custom options.");
            if (value is JsonValue)
                volumes[name] = new JsonObject();
        }
        if (root["networks"] is { } n)
        {
            var networks = Map(n, "networks");
            Require(networks.Count == 0 || (networks.Count == 1 && networks.ContainsKey("default") &&
                (networks["default"] is JsonObject { Count: 0 } || TextOrNull(networks["default"]) == "")),
                "Compose services must use the isolated default network.");
        }
        root.Remove("networks");
        root.Remove("name");
        root.Remove("version");
        string? exposed = null;
        var servicePort = 0;
        Dictionary<string, string> variables = [];
        Dictionary<string, string> optionalDefaults = [];
        HashSet<string> healthServices = new(StringComparer.Ordinal);
        foreach (var (name, value) in services)
        {
            Require(ServiceName().IsMatch(name), "A Compose service has an invalid name.");
            var service = Map(value, "service");
            Keys(service, "image build command entrypoint environment depends_on ports expose volumes healthcheck restart user working_dir read_only init stop_grace_period");
            Require(service["build"] is not null || service["image"] is not null, $"Service '{name}' requires an image or build.");
            if (service["build"] is { } build)
            {
                var options = build as JsonObject ?? new JsonObject { ["context"] = Text(build) };
                Keys(options, "context dockerfile target");
                var context = TextOrNull(options["context"]) ?? ".";
                var dockerfile = TextOrNull(options["dockerfile"]) ?? "Dockerfile";
                Require(SafePath(context, dot: true) && SafePath(dockerfile), "Docker build paths must stay in the checkout.");
                var path = context == "." ? dockerfile : $"{context}/{dockerfile}";
                ValidateDockerfile(readFile(path) ?? throw new InvalidOperationException($"Missing Dockerfile '{path}'."));
                Require(options["target"] is null || Name().IsMatch(Text(options["target"])), "Invalid Docker build target.");
                options["context"] = context;
                options["dockerfile"] = dockerfile;
                if (build is not JsonObject)
                    service["build"] = options;
                service["image"] = $"factory-deployment/{project}-{name}:{sha}";
            }
            else
            {
                var image = Text(service["image"]);
                Require(ImageName().IsMatch(image) && !image.StartsWith("factory-deployment/", StringComparison.OrdinalIgnoreCase),
                    "Service image references must have an explicit tag or digest.");
            }
            if (service["ports"] is { } p)
            {
                var bindings = Array(p, "ports");
                Require(bindings.Count == 1, "Each published application service must specify exactly one port.");
                foreach (var port in bindings)
                {
                    Require(exposed is null, "Only one entry service can publish a port. Use internal networking for other services.");
                    if (port is JsonObject binding)
                    {
                        Keys(binding, "target published host_ip protocol");
                        Require(TextOrNull(binding["protocol"]) is null or "tcp", "The published application endpoint must use TCP.");
                        servicePort = Port(Text(binding["target"]));
                    }
                    else
                    {
                        var parts = Text(port).Split(':');
                        Require(parts.Length <= 3, "Invalid Compose port mapping.");
                        servicePort = Port(parts[^1].Replace("/tcp", "", StringComparison.Ordinal));
                    }
                    exposed = name;
                }
                var allowed = new JsonObject { ["target"] = servicePort, ["host_ip"] = "127.0.0.1", ["protocol"] = "tcp" };
                if (hostPort != 0)
                    allowed["published"] = hostPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
                service["ports"] = new JsonArray(allowed);
            }
            if (service["environment"] is { } env)
                service["environment"] = Environment(env, variables, optionalDefaults);
            if (service["volumes"] is { } mounts)
                service["volumes"] = ValidateMounts(Array(mounts, "volumes"), volumes);
            if (service["depends_on"] is JsonObject depends)
            {
                foreach (var (dependency, settings) in depends)
                {
                    Require(services.ContainsKey(dependency), "An unknown dependency was specified.");
                    var options = Map(settings, "dependency");
                    Keys(options, "condition");
                    Require(Text(options["condition"]) is "service_started" or "service_healthy", "Unsupported service dependency condition.");
                }
            }
            if (service["depends_on"] is JsonArray dependencies)
                Require(dependencies.All(d => services.ContainsKey(Text(d))), "An unknown dependency was specified.");
            if (service["healthcheck"] is { } health)
            {
                var options = Map(health, "healthcheck");
                Keys(options, "test interval timeout retries start_period start_interval");
                Require(options["test"] is JsonArray test && test.Count >= 2 && Text(test[0]) is "CMD" or "CMD-SHELL",
                    "Health checks must contain a CMD or CMD-SHELL test.");
                if (options["retries"] is { } retries)
                    options["retries"] = Port(Text(retries));
                healthServices.Add(name);
            }
            if (service["build"] is null && IsDatabaseImage(Text(service["image"])))
                Require(healthServices.Contains(name), $"Database service '{name}' requires a connectivity health check.");
            foreach (var field in new[] { "read_only", "init" })
                if (service[field] is { } flag)
                {
                    Require(bool.TryParse(Text(flag), out var enabled), $"'{field}' must be a boolean.");
                    service[field] = enabled;
                }
            foreach (var (field, fieldValue) in service.Where(p => p.Key != "environment"))
                ValidateLiteralTree(fieldValue, field);
            service["restart"] = "unless-stopped";
            service["security_opt"] = new JsonArray(JsonValue.Create("no-new-privileges:true"));
            service["pids_limit"] = 512;
            service["mem_limit"] = "2g";
            service["cpus"] = 2;
        }
        Require(exposed is not null && servicePort > 0, "An HTTP entry service with a published port is required.");
        return new(root, exposed!, servicePort, [.. services.Select(s => s.Key)], [.. healthServices], variables, optionalDefaults);
    }

    private static JsonObject Environment(JsonNode value, Dictionary<string, string> variables, Dictionary<string, string> optionalDefaults)
    {
        var env = value as JsonObject ?? new JsonObject();
        if (value is JsonArray items)
            foreach (var item in items)
            {
                var parts = Text(item).Split('=', 2);
                Require(parts.Length == 2 && !env.ContainsKey(parts[0]), "Environment entries must use explicit values or references.");
                env.Add(parts[0], parts[1]);
            }
        Require(value is JsonObject or JsonArray, "Invalid service environment.");
        var result = new JsonObject();
        foreach (var (key, item) in env)
        {
            Require(ComposeEnvKey().IsMatch(key), $"The service environment contains an invalid key '{key}'.");
            var literal = Text(item);
            var reference = EnvReference().Match(literal);
            if (reference.Success)
            {
                var name = reference.Groups[1].Value;
                var op = reference.Groups[2].Value;
                var fallback = reference.Groups[3].Value;
                var alias = "FCDEPLOY_VALUE_" + variables.Count;
                variables[alias] = name;
                if (op == "-")
                {
                    Require(!SecretKey().IsMatch(key) && !SecretKey().IsMatch(name) &&
                        !fallback.Contains('$') && FactoryCentral.Infrastructure.Security.SecretRedactor.Redact(fallback) == fallback,
                        $"Secret environment variable '{key}' cannot use an inline default value.");
                    optionalDefaults[alias] = fallback;
                    result[key] = "$" + "{" + alias + "}";
                }
                else
                {
                    result[key] = "$" + "{" + alias + ":?Configure deployment variable " + name + "}";
                }
            }
            else
            {
                Require(!literal.Contains('$') && !SecretKey().IsMatch(key) &&
                    FactoryCentral.Infrastructure.Security.SecretRedactor.Redact(literal) == literal,
                    $"Environment variable '{key}' must use a configured reference for secrets or interpolated values.");
                result[key] = literal;
            }
        }
        return result;
    }

    private static JsonArray ValidateMounts(JsonArray mounts, JsonObject volumes)
    {
        var result = new JsonArray();
        foreach (var item in mounts)
        {
            string source, destination;
            var readOnly = false;
            if (item is JsonObject mount)
            {
                Keys(mount, "type source target read_only");
                Require(Text(mount["type"]) == "volume", "Only project-owned named volumes are permitted.");
                source = Text(mount["source"]);
                destination = Text(mount["target"]);
                if (mount["read_only"] is { } ro)
                    Require(bool.TryParse(Text(ro), out readOnly), "Invalid read_only value.");
            }
            else
            {
                var parts = Text(item).Split(':');
                Require(parts.Length is 2 or 3 && (parts.Length == 2 || parts[2] is "ro" or "rw"),
                    "Only project-owned named volumes are permitted.");
                source = parts[0];
                destination = parts[1];
                readOnly = parts.Length == 3 && parts[2] == "ro";
            }
            Require(volumes.ContainsKey(source) && destination.StartsWith('/') && SafePath(destination[1..]) &&
                !Regex.IsMatch(destination, @"^/(?:proc|sys|dev|run|var/run)(?:/|$)"), "Only isolated persistent data mounts are permitted.");
            result.Add(new JsonObject { ["type"] = "volume", ["source"] = source, ["target"] = destination, ["read_only"] = readOnly });
        }
        return result;
    }

    private static void ValidateLiteralTree(JsonNode? node, string field)
    {
        switch (node)
        {
            case JsonObject map:
                foreach (var (key, value) in map)
                {
                    Require(Name().IsMatch(key), $"Invalid key in Compose {field}.");
                    ValidateLiteralTree(value, field);
                }
                break;
            case JsonArray sequence:
                foreach (var value in sequence)
                    ValidateLiteralTree(value, field);
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                Require(!text.Replace("$$", "", StringComparison.Ordinal).Contains('$'), $"Unexpected interpolation in Compose {field}.");
                break;
        }
    }

    private static bool IsDatabaseImage(string image) =>
        Regex.IsMatch(image, @"(?:^|/)(?:postgres|mysql|mariadb|redis|mssql/server)(?:[:@])", RegexOptions.IgnoreCase);

    private static void Keys(JsonObject value, string allowed)
    {
        var keys = allowed.Split(' ');
        foreach (var (name, _) in value)
            Require(keys.Contains(name, StringComparer.Ordinal), $"Compose '{name}' is outside the managed deployment policy.");
    }

    private static JsonObject Map(JsonNode? value, string name) => value as JsonObject ?? throw new InvalidOperationException($"Compose '{name}' must be a mapping.");
    private static JsonArray Array(JsonNode? value, string name) => value as JsonArray ?? throw new InvalidOperationException($"Compose '{name}' must be a list.");
    private static string? TextOrNull(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static string Text(JsonNode? value) => TextOrNull(value) ?? throw new InvalidOperationException("Expected a scalar Compose value.");
    private static int Port(string value) => int.TryParse(value, out var port) && port is >= 1 and <= 65535 ? port :
        throw new InvalidOperationException("Invalid Compose port or retry count.");

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,45}$")]
    private static partial Regex ServiceName();
    [GeneratedRegex(@"^[a-zA-Z0-9._/-]+(?::[a-zA-Z0-9._-]+)?/[a-zA-Z0-9._/-]+(?::[a-zA-Z0-9._-]+|@sha256:[a-f0-9]{64})$|^[a-z0-9][a-z0-9._-]*(?::[a-zA-Z0-9._-]+|@sha256:[a-f0-9]{64})$")]
    private static partial Regex ImageName();
    [GeneratedRegex(@"^\$\{([A-Za-z_][A-Za-z0-9_]*)(?::(-|\?)([^}\r\n]*))?\}$")]
    private static partial Regex EnvReference();
    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_-]{0,150}$")]
    private static partial Regex ComposeEnvKey();
}
