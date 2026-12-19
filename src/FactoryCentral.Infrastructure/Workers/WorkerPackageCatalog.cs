using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace FactoryCentral.Infrastructure.Workers;

public sealed record WorkerPackageDefinition(
    string Id,
    string Name,
    string Category,
    string Description,
    string[] DependsOn,
    string DockerfileSnippet
);

public static class WorkerPackageCatalog
{
    public static readonly IReadOnlyList<WorkerPackageDefinition> All = new List<WorkerPackageDefinition>
    {
        new(
            Id: "agy",
            Name: "Antigravity CLI (agy)",
            Category: "AI CLI",
            Description: "Google Antigravity CLI installed at /usr/local/bin/agy.",
            DependsOn: Array.Empty<string>(),
            DockerfileSnippet:
                "RUN curl -fsSL https://antigravity.google/cli/install.sh | bash && " +
                "AGY_BIN=\"$(command -v agy || find /root /usr/local /home -name agy -type f 2>/dev/null | head -n 1)\" && " +
                "test -n \"$AGY_BIN\" && cp \"$AGY_BIN\" /usr/local/bin/agy && chmod 755 /usr/local/bin/agy && agy --version"
        ),
        new(
            Id: "codex",
            Name: "OpenAI Codex CLI (codex)",
            Category: "AI CLI",
            Description: "OpenAI Codex coding CLI installed globally via npm (includes Node.js).",
            DependsOn: new[] { "nodejs" },
            DockerfileSnippet:
                "RUN npm install -g @openai/codex && codex --version"
        ),
        new(
            Id: "git",
            Name: "Git & CLI Utils",
            Category: "Tools",
            Description: "git, unzip, jq, nano, and ca-certificates.",
            DependsOn: Array.Empty<string>(),
            DockerfileSnippet:
                "RUN apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=20 -o Acquire::https::Timeout=20 update && " +
                "apt-get install -y --no-install-recommends git unzip jq nano && " +
                "rm -rf /var/lib/apt/lists/* && git --version && jq --version"
        ),
        new(
            Id: "nodejs",
            Name: "Node.js 22 LTS & npm",
            Category: "Runtime",
            Description: "Node.js 22.x LTS runtime, npm, and npx.",
            DependsOn: Array.Empty<string>(),
            DockerfileSnippet:
                "RUN apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=20 -o Acquire::https::Timeout=20 update && " +
                "apt-get install -y --no-install-recommends ca-certificates curl gnupg && " +
                "curl -fsSL https://deb.nodesource.com/setup_22.x | bash - && " +
                "apt-get install -y --no-install-recommends nodejs && " +
                "rm -rf /var/lib/apt/lists/* && node --version && npm --version"
        ),
        new(
            Id: "dotnet",
            Name: ".NET 10 SDK",
            Category: "Runtime",
            Description: "Full .NET 10 SDK for dotnet build, test, and publish.",
            DependsOn: Array.Empty<string>(),
            DockerfileSnippet:
                "RUN curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh && " +
                "bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /usr/share/dotnet && " +
                "bash /tmp/dotnet-install.sh --channel 8.0 --runtime aspnetcore --install-dir /usr/share/dotnet && " +
                "rm -f /tmp/dotnet-install.sh && dotnet --list-sdks && dotnet --list-runtimes"
        ),
        new(
            Id: "python",
            Name: "Python 3 & pip",
            Category: "Runtime",
            Description: "Python 3, pip3, and python3-venv.",
            DependsOn: Array.Empty<string>(),
            DockerfileSnippet:
                "RUN apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=20 -o Acquire::https::Timeout=20 update && " +
                "apt-get install -y --no-install-recommends python3 python3-pip python3-venv && " +
                "rm -rf /var/lib/apt/lists/* && python3 --version"
        ),
        new(
            Id: "openssh",
            Name: "OpenSSH Server & Client",
            Category: "Connectivity",
            Description: "Non-root OpenSSH daemon (sshd) and SFTP subsystem for key-only Runner access.",
            DependsOn: Array.Empty<string>(),
            DockerfileSnippet:
                "RUN if ! command -v sshd >/dev/null 2>&1; then " +
                "apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=20 -o Acquire::https::Timeout=20 update && " +
                "apt-get install -y --no-install-recommends openssh-server openssh-client && " +
                "rm -rf /var/lib/apt/lists/* && mkdir -p /run/sshd; fi && sshd -V 2>&1 || true"
        ),
        new(
            Id: "chromium",
            Name: "Chromium Headless Browser",
            Category: "Verification",
            Description: "Headless Chromium shared libraries and browser runtime for Angular Karma / Playwright frontend tests.",
            DependsOn: Array.Empty<string>(),
            DockerfileSnippet:
                "RUN apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=20 -o Acquire::https::Timeout=20 update && " +
                "DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends " +
                "libnss3 libnspr4 libatk1.0-0 libatk-bridge2.0-0 libdrm2 libdbus-1-3 libxcb1 libxkbcommon0 " +
                "libx11-6 libxcomposite1 libxdamage1 libxext6 libxfixes3 libxrandr2 libgbm1 libpango-1.0-0 libcairo2 libatspi2.0-0 && " +
                "(DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends libglib2.0-0t64 libcups2t64 libasound2t64 || " +
                "DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends libglib2.0-0 libcups2 libasound2) && " +
                "rm -rf /var/lib/apt/lists/*"
        )
    };

    private static readonly Dictionary<string, WorkerPackageDefinition> ById =
        All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Validates package IDs, resolves dependencies, and returns a canonical sorted unique list.
    /// </summary>
    public static IReadOnlyList<string> NormalizeAndResolve(IEnumerable<string>? requested)
    {
        if (requested == null)
        {
            return Array.Empty<string>();
        }

        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (var raw in requested)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var id = raw.Trim().ToLowerInvariant();
            if (!ById.ContainsKey(id))
            {
                var allowed = string.Join(", ", All.Select(p => p.Id));
                throw new ArgumentException($"Unknown worker package '{raw}'. Supported packages: {allowed}.");
            }
            if (resolved.Add(id))
            {
                queue.Enqueue(id);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var def = ById[current];
            foreach (var dep in def.DependsOn)
            {
                if (resolved.Add(dep))
                {
                    queue.Enqueue(dep);
                }
            }
        }

        return resolved.OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    public static string ComputeImageTag(string baseImage, IReadOnlyList<string> normalizedPackages)
    {
        if (normalizedPackages.Count == 0)
        {
            return baseImage;
        }

        var suffix = string.Join("-", normalizedPackages);
        return $"{baseImage}-{suffix}";
    }

    public static IReadOnlyList<string> ParseInstalledPackages(string? configuredImage, string baseImage)
    {
        if (string.IsNullOrWhiteSpace(configuredImage) ||
            string.Equals(configuredImage, baseImage, StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<string>();
        }

        var prefix = $"{baseImage}-";
        if (!configuredImage.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<string>();
        }

        var suffix = configuredImage[prefix.Length..];
        var parts = suffix.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var valid = parts.Where(p => ById.ContainsKey(p)).Distinct(StringComparer.OrdinalIgnoreCase);
        return valid.OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Generates a deterministic Dockerfile layering each requested package on top of baseImage.
    /// Dependency order is preserved so dependent packages (e.g. codex after nodejs) always build cleanly.
    /// </summary>
    public static string GenerateDockerfile(string baseImage, IReadOnlyList<string> normalizedPackages)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"FROM {baseImage}");
        sb.AppendLine("USER root");
        sb.AppendLine("ENV DEBIAN_FRONTEND=noninteractive");
        sb.AppendLine("RUN printf 'Acquire::ForceIPv4 \"true\";\\nAcquire::Retries \"2\";\\nAcquire::http::Timeout \"20\";\\nAcquire::https::Timeout \"20\";\\n' > /etc/apt/apt.conf.d/99awm-net && " +
                      "if [ -f /etc/apt/sources.list.d/ubuntu.sources ]; then sed -i 's|http://archive.ubuntu.com/ubuntu|https://mirror.bizflycloud.vn/ubuntu|g; s|http://security.ubuntu.com/ubuntu|https://mirror.bizflycloud.vn/ubuntu|g' /etc/apt/sources.list.d/ubuntu.sources; fi");

        // Order layers so dependencies come before dependents, while keeping deterministic ordering
        var ordered = OrderByDependencies(normalizedPackages);
        foreach (var id in ordered)
        {
            var def = ById[id];
            sb.AppendLine($"# Package: {def.Name}");
            sb.AppendLine(def.DockerfileSnippet);
        }

        sb.AppendLine("ENV PATH=\"/usr/local/bin:/home/worker/.local/bin:${PATH}\"");
        return sb.ToString();
    }

    private static List<string> OrderByDependencies(IReadOnlyList<string> packages)
    {
        var result = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string id)
        {
            if (!visited.Add(id)) return;
            var def = ById[id];
            foreach (var dep in def.DependsOn.OrderBy(d => d, StringComparer.Ordinal))
            {
                if (packages.Contains(dep, StringComparer.OrdinalIgnoreCase))
                {
                    Visit(dep);
                }
            }
            result.Add(def.Id);
        }

        foreach (var id in packages.OrderBy(p => p, StringComparer.Ordinal))
        {
            Visit(id);
        }

        return result;
    }
}
