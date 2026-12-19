using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record GeneratedDesignBundle(
    ApprovedDesignArtifact Entity,
    string SpecJson,
    string ReferenceHtml,
    string PromptGuidance);

/// <summary>
/// Generates a project-specific canonical DesignSpecJson and interactive standalone
/// reference HTML prototype from ExtractedDesignIntent, and binds them immutably
/// to (RequirementId, RequirementVersion, PayloadHash).
/// </summary>
public static class DesignReferenceGenerator
{
    public static GeneratedDesignBundle Generate(ExtractedDesignIntent intent, string? knowledgeCommit = null)
    {
        var specObj = BuildSpecObject(intent);
        var specJson = JsonSerializer.Serialize(specObj, new JsonSerializerOptions(FactoryJson.Options) { WriteIndented = true });
        var referenceHtml = BuildReferenceHtml(intent);
        var specSha = ComputeSha256Hex(specJson);
        var refSha = ComputeSha256Hex(referenceHtml);
        var guidance = BuildPromptGuidance(intent, specSha, refSha);
        var shortHash = intent.PayloadHash.Length >= 8 ? intent.PayloadHash[..8] : intent.PayloadHash;

        var entity = new ApprovedDesignArtifact
        {
            Id = $"DES-{intent.RequirementId}-v{intent.RequirementVersion}-{shortHash}",
            RequirementId = intent.RequirementId,
            RequirementVersion = intent.RequirementVersion,
            PayloadHash = intent.PayloadHash,
            ProjectId = intent.ProjectId,
            TargetId = $"{intent.ProjectId}-v{intent.RequirementVersion}",
            ArtifactSource = DesignArtifactSources.GeneratedFromIntent,
            IsUiProject = intent.IsUiProject,
            UiFrameworkHint = intent.UiFrameworkHint,
            AppArchetype = intent.AppArchetype,
            BrandName = intent.BrandName,
            DesignIntentJson = JsonSerializer.Serialize(intent, FactoryJson.Options),
            DesignSpecJson = specJson,
            DesignSpecSha256 = specSha,
            ReferenceHtml = referenceHtml,
            ReferenceHtmlSha256 = refSha,
            ComponentSpecsJson = JsonSerializer.Serialize(intent.Components, FactoryJson.Options),
            AcceptanceCriteriaJson = JsonSerializer.Serialize(intent.AcceptanceChecklist, FactoryJson.Options),
            RoutesJson = JsonSerializer.Serialize(intent.Screens, FactoryJson.Options),
            PromptGuidance = guidance,
            KnowledgeCommit = knowledgeCommit ?? string.Empty,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
        };

        return new GeneratedDesignBundle(entity, specJson, referenceHtml, guidance);
    }

    private static object BuildSpecObject(ExtractedDesignIntent intent)
    {
        var regionList = BuildSpecRegions(intent);
        var viewports = new[]
        {
            new { name = "desktop", width = 1440, height = 900, required = true },
            new { name = "tablet", width = 768, height = 1024, required = true },
            new { name = "mobile", width = 375, height = 812, required = true }
        };

        var screens = intent.Screens.Select(s => new
        {
            id = s.Id,
            label = s.Label,
            path = s.Path,
            fallbackPaths = s.FallbackPaths,
            required = s.Required,
            authRequired = s.AuthRequired,
            purpose = s.Purpose,
            expectedControls = s.ExpectedControls,
            expectedRegions = s.ExpectedRegions,
            checks = new[]
            {
                "no_console_errors",
                "no_api_5xx_errors",
                "no_horizontal_overflow",
                "non_blank_rendered_dom",
                "theme_tokens_applied",
                "region_hierarchy"
            }
        }).ToArray();

        return new
        {
            schemaVersion = "1.0",
            targetId = $"{intent.ProjectId}-v{intent.RequirementVersion}",
            projectId = intent.ProjectId,
            requirementId = intent.RequirementId,
            requirementVersion = intent.RequirementVersion,
            payloadHash = intent.PayloadHash,
            brandName = intent.BrandName,
            tagline = intent.Tagline,
            appArchetype = intent.AppArchetype,
            layoutArchitecture = intent.LayoutArchitecture,
            uiFrameworkHint = intent.UiFrameworkHint,
            tolerancePx = 8,
            auth = new
            {
                mode = intent.AuthMode,
                registerEndpoints = new[] { "/api/auth/register", "/api/v1/auth/register", "/api/users/register" },
                loginEndpoints = new[] { "/api/auth/login", "/api/v1/auth/login", "/api/users/login" },
                loginRouteHints = new[] { "/login", "/signin", "/auth" }
            },
            themes = intent.SupportedThemes,
            viewports,
            designSystem = new
            {
                aestheticTone = intent.AestheticTone,
                density = intent.Density,
                cornerStyle = intent.CornerStyle,
                fontStack = intent.FontStack,
                light = intent.LightTokens,
                dark = intent.DarkTokens
            },
            regions = regionList,
            screens,
            componentSpecs = intent.Components,
            interactions = intent.Interactions,
            exclusions = intent.ExclusionsAndAntiPatterns,
            acceptanceCriteria = intent.AcceptanceChecklist,
            checks = new[]
            {
                "no_console_errors",
                "no_api_5xx_errors",
                "no_unexpected_4xx",
                "no_horizontal_overflow",
                "theme_tokens_applied",
                "responsive_breakpoints",
                "region_hierarchy",
                "typography_readability",
                "interactive_controls_reachable",
                "zero_broken_images",
                "component_presence",
                "reference_geometry_alignment"
            }
        };
    }

    private static object[] BuildSpecRegions(ExtractedDesignIntent intent)
    {
        var regions = new List<object>
        {
            new
            {
                id = "header",
                role = "banner",
                selectors = new[] { "[data-design-region='header']", "header", "[role='banner']", ".app-header", ".top-bar", "mat-toolbar" },
                required = true,
                maxHeightRatio = 0.20
            },
            new
            {
                id = "navigation",
                role = "navigation",
                selectors = new[] { "[data-design-region='navigation']", "nav", "[role='navigation']", ".sidebar", ".nav-rail", ".tabs" },
                required = true,
                maxHeightRatio = 1.0
            },
            new
            {
                id = "content",
                role = "main",
                selectors = new[] { "[data-design-region='content']", "main", "[role='main']", ".main-content", ".workspace", "router-outlet + *" },
                required = true,
                minWidthRatio = 0.35
            },
            new
            {
                id = "primaryCard",
                role = "region",
                selectors = new[] { "[data-design-region='primaryCard']", "main article", "main section", "main table", "main .card", "main [class*='card']", "main form" },
                required = true,
                minWidthRatio = 0.25
            }
        };

        if (intent.Components.Any(c => c.RegionId == "asideRail"))
        {
            regions.Add(new
            {
                id = "asideRail",
                role = "complementary",
                selectors = new[] { "[data-design-region='asideRail']", "aside", "[role='complementary']", ".right-rail", ".detail-panel" },
                required = false,
                minViewportWidth = 1024
            });
        }

        if (intent.Components.Any(c => c.RegionId == "actionBar"))
        {
            regions.Add(new
            {
                id = "actionBar",
                role = "form",
                selectors = new[] { "[data-design-region='actionBar']", "main form", ".composer", ".toolbar", ".filter-bar" },
                required = false
            });
        }

        return regions.ToArray();
    }

    public static string BuildPromptGuidance(ExtractedDesignIntent intent, string specSha, string refSha)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"APPROVED PROJECT DESIGN CONTRACT ({intent.BrandName} | project={intent.ProjectId} | req={intent.RequirementId} v{intent.RequirementVersion})");
        sb.AppendLine($"- Immutable Design IDs: payloadHash={intent.PayloadHash}, specSha256={specSha[..Math.Min(12, specSha.Length)]}, referenceSha256={refSha[..Math.Min(12, refSha.Length)]}");
        sb.AppendLine($"- Archetype & Layout: {intent.AppArchetype} using '{intent.LayoutArchitecture}' ({intent.AestheticTone}, density={intent.Density}, corners={intent.CornerStyle}, framework={intent.UiFrameworkHint}).");
        if (intent.ReferenceInspirations.Length > 0)
            sb.AppendLine($"- Structural Reference Patterns: {string.Join(", ", intent.ReferenceInspirations)} (adopt ergonomics/structure while preserving original '{intent.BrandName}' identity).");
        sb.AppendLine($"- Required Themes & Auth Mode: themes=[{string.Join(", ", intent.SupportedThemes)}], authMode={intent.AuthMode}");
        sb.AppendLine($"- Light Palette Tokens: canvas={intent.LightTokens.BgCanvas}, surface={intent.LightTokens.BgSurface}, text={intent.LightTokens.TextPrimary}, accent={intent.LightTokens.AccentPrimary}, border={intent.LightTokens.BorderSubtle}");
        sb.AppendLine($"- Dark Palette Tokens: canvas={intent.DarkTokens.BgCanvas}, surface={intent.DarkTokens.BgSurface}, text={intent.DarkTokens.TextPrimary}, accent={intent.DarkTokens.AccentPrimary}, border={intent.DarkTokens.BorderSubtle}");
        sb.AppendLine("- Required Screens & Routes:");
        foreach (var s in intent.Screens)
            sb.AppendLine($"  * {s.Label} ({s.Path}) [req={s.Required}, auth={s.AuthRequired}]: {s.Purpose} | controls=[{string.Join(", ", s.ExpectedControls)}]");
        sb.AppendLine("- Component Specifications:");
        foreach (var c in intent.Components)
            sb.AppendLine($"  * {c.Name} [region={c.RegionId}]: {c.Role} ({c.LayoutRule})");
        sb.AppendLine("- Mandatory Interactive Workflows:");
        foreach (var i in intent.Interactions)
            sb.AppendLine($"  * {i.Name} ({i.Type}): {i.ExpectedOutcome}");
        sb.AppendLine("- Strict Exclusions:");
        foreach (var ex in intent.ExclusionsAndAntiPatterns.Take(6))
            sb.AppendLine($"  * {ex}");
        sb.AppendLine("IMPLEMENTATION RULE: Implement the COMPLETE approved layout, theme tokens, routes, components, and real interactive flows. Superficial color/CSS tweaks or generic placeholder cards will be rejected by Visual QA.");
        return sb.ToString();
    }

    public static string BuildReferenceHtml(ExtractedDesignIntent intent)
    {
        var brand = WebUtility.HtmlEncode(intent.BrandName);
        var tagline = WebUtility.HtmlEncode(intent.Tagline);
        var radius = intent.CornerStyle switch
        {
            "sharp-4px" => "4px",
            "pill-16px" => "16px",
            "rounded-14px" => "14px",
            _ => "10px"
        };
        var isSidebarLayout = intent.LayoutArchitecture.StartsWith("sidebar", StringComparison.Ordinal);
        var hasAside = intent.Components.Any(c => c.RegionId == "asideRail");
        var screensJson = JsonSerializer.Serialize(intent.Screens.Select(s => new
        {
            s.Id,
            s.Label,
            s.Path,
            s.Purpose,
            s.ExpectedControls
        }), FactoryJson.Options);
        var componentsJson = JsonSerializer.Serialize(intent.Components.Select(c => new
        {
            c.Name,
            c.RegionId,
            c.Role,
            c.States
        }), FactoryJson.Options);

        var navLinksHtml = string.Join("\n", intent.Screens.Select((s, idx) =>
            $"          <button type=\"button\" class=\"nav-item{(idx == 0 ? " is-active" : "")}\" data-view=\"{WebUtility.HtmlEncode(s.Id)}\">{WebUtility.HtmlEncode(s.Label)}</button>"));

        var gridColsDesktop = isSidebarLayout
            ? (hasAside ? "232px minmax(0, 1fr) 300px" : "232px minmax(0, 1fr)")
            : (intent.LayoutArchitecture == "top-header-three-column" ? "240px minmax(0, 680px) 280px"
            : (hasAside ? "minmax(0, 1fr) 320px" : "1fr"));

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\" data-theme=\"light\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine($"  <title>{brand} — Approved Design Reference</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    :root, [data-theme='light'] {");
        sb.AppendLine($"      --bg-canvas: {intent.LightTokens.BgCanvas};");
        sb.AppendLine($"      --bg-surface: {intent.LightTokens.BgSurface};");
        sb.AppendLine($"      --bg-elevated: {intent.LightTokens.BgElevated};");
        sb.AppendLine($"      --text-primary: {intent.LightTokens.TextPrimary};");
        sb.AppendLine($"      --text-secondary: {intent.LightTokens.TextSecondary};");
        sb.AppendLine($"      --border-subtle: {intent.LightTokens.BorderSubtle};");
        sb.AppendLine($"      --accent: {intent.LightTokens.AccentPrimary};");
        sb.AppendLine($"      --accent-hover: {intent.LightTokens.AccentHover};");
        sb.AppendLine($"      --accent-soft: {intent.LightTokens.AccentSoft};");
        sb.AppendLine($"      --success: {intent.LightTokens.Success};");
        sb.AppendLine($"      --warning: {intent.LightTokens.Warning};");
        sb.AppendLine($"      --danger: {intent.LightTokens.Danger};");
        sb.AppendLine($"      --radius: {radius};");
        sb.AppendLine($"      --font-sans: {intent.FontStack};");
        sb.AppendLine("    }");
        sb.AppendLine("    html.dark, [data-theme='dark'] {");
        sb.AppendLine($"      --bg-canvas: {intent.DarkTokens.BgCanvas};");
        sb.AppendLine($"      --bg-surface: {intent.DarkTokens.BgSurface};");
        sb.AppendLine($"      --bg-elevated: {intent.DarkTokens.BgElevated};");
        sb.AppendLine($"      --text-primary: {intent.DarkTokens.TextPrimary};");
        sb.AppendLine($"      --text-secondary: {intent.DarkTokens.TextSecondary};");
        sb.AppendLine($"      --border-subtle: {intent.DarkTokens.BorderSubtle};");
        sb.AppendLine($"      --accent: {intent.DarkTokens.AccentPrimary};");
        sb.AppendLine($"      --accent-hover: {intent.DarkTokens.AccentHover};");
        sb.AppendLine($"      --accent-soft: {intent.DarkTokens.AccentSoft};");
        sb.AppendLine($"      --success: {intent.DarkTokens.Success};");
        sb.AppendLine($"      --warning: {intent.DarkTokens.Warning};");
        sb.AppendLine($"      --danger: {intent.DarkTokens.Danger};");
        sb.AppendLine("    }");
        sb.AppendLine("    * { box-sizing: border-box; }");
        sb.AppendLine("    body { margin: 0; font-family: var(--font-sans); background: var(--bg-canvas); color: var(--text-primary); line-height: 1.5; }");
        sb.AppendLine("    .ref-header { position: sticky; top: 0; z-index: 20; height: 60px; display: flex; align-items: center; justify-content: space-between; gap: 16px; padding: 0 20px; background: var(--bg-surface); border-bottom: 1px solid var(--border-subtle); }");
        sb.AppendLine("    .brand { display: flex; align-items: center; gap: 10px; font-weight: 700; font-size: 16px; letter-spacing: -0.01em; min-width: 0; }");
        sb.AppendLine("    .brand-mark { width: 32px; height: 32px; border-radius: calc(var(--radius) * 0.8); background: var(--accent); color: #fff; display: grid; place-items: center; font-weight: 800; flex-shrink: 0; }");
        sb.AppendLine("    .header-actions { display: flex; align-items: center; gap: 10px; }");
        sb.AppendLine("    .btn { border: 1px solid var(--border-subtle); background: var(--bg-elevated); color: var(--text-primary); border-radius: var(--radius); padding: 7px 12px; font-size: 13px; font-weight: 600; cursor: pointer; min-height: 36px; }");
        sb.AppendLine("    .btn-primary { background: var(--accent); border-color: var(--accent); color: #fff; }");
        sb.AppendLine("    .btn-primary:hover { background: var(--accent-hover); }");
        sb.AppendLine($"    .shell {{ max-width: 1380px; margin: 0 auto; padding: 20px; display: grid; grid-template-columns: {gridColsDesktop}; gap: 20px; align-items: start; }}");
        sb.AppendLine("    .nav-panel { background: var(--bg-surface); border: 1px solid var(--border-subtle); border-radius: var(--radius); padding: 12px; display: flex; flex-direction: column; gap: 6px; }");
        sb.AppendLine("    .nav-item { text-align: left; border: 0; background: transparent; color: var(--text-secondary); padding: 10px 12px; border-radius: calc(var(--radius) * 0.75); font-size: 14px; font-weight: 600; cursor: pointer; }");
        sb.AppendLine("    .nav-item.is-active { background: var(--accent-soft); color: var(--accent); }");
        sb.AppendLine("    .main-col { display: flex; flex-direction: column; gap: 16px; min-width: 0; }");
        sb.AppendLine("    .card { background: var(--bg-surface); border: 1px solid var(--border-subtle); border-radius: var(--radius); padding: 18px; }");
        sb.AppendLine("    .action-bar { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; justify-content: space-between; }");
        sb.AppendLine("    .search-input { flex: 1; min-width: 180px; padding: 9px 12px; border-radius: calc(var(--radius) * 0.75); border: 1px solid var(--border-subtle); background: var(--bg-elevated); color: var(--text-primary); font-size: 14px; }");
        sb.AppendLine("    .items-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 14px; }");
        sb.AppendLine("    .pill { display: inline-flex; align-items: center; padding: 3px 9px; border-radius: 999px; font-size: 11px; font-weight: 600; background: var(--accent-soft); color: var(--accent); }");
        sb.AppendLine("    .muted { color: var(--text-secondary); font-size: 13px; }");
        sb.AppendLine("    .aside-rail { background: var(--bg-surface); border: 1px solid var(--border-subtle); border-radius: var(--radius); padding: 16px; display: flex; flex-direction: column; gap: 12px; }");
        sb.AppendLine("    @media (max-width: 1023px) { .shell { grid-template-columns: 1fr; padding: 14px; } .nav-panel { flex-direction: row; flex-wrap: wrap; overflow-x: auto; } }");
        sb.AppendLine("    @media (max-width: 600px) { .ref-header { padding: 0 12px; } .shell { padding: 10px; gap: 12px; } .card { padding: 14px; } }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <header class=\"ref-header\" data-design-region=\"header\" role=\"banner\">");
        sb.AppendLine("    <div class=\"brand\">");
        sb.AppendLine($"      <div class=\"brand-mark\">{WebUtility.HtmlEncode(brand.Length > 0 ? brand[..1].ToUpperInvariant() : "A")}</div>");
        sb.AppendLine($"      <div><div>{brand}</div><div class=\"muted\" style=\"font-size:11px;font-weight:500\">{WebUtility.HtmlEncode(intent.AppArchetype)}</div></div>");
        sb.AppendLine("    </div>");
        sb.AppendLine("    <div class=\"header-actions\">");
        sb.AppendLine("      <button type=\"button\" class=\"btn\" id=\"theme-toggle\" aria-label=\"Toggle color theme\">Switch Theme</button>");
        sb.AppendLine("      <button type=\"button\" class=\"btn btn-primary\" id=\"primary-cta\">New Entry</button>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </header>");
        sb.AppendLine("  <div class=\"shell\">");
        sb.AppendLine("    <nav class=\"nav-panel\" data-design-region=\"navigation\" aria-label=\"Primary\">");
        sb.AppendLine(navLinksHtml);
        sb.AppendLine("    </nav>");
        sb.AppendLine("    <main class=\"main-col\" data-design-region=\"content\" role=\"main\">");
        sb.AppendLine("      <section class=\"card action-bar\" data-design-region=\"actionBar\">");
        sb.AppendLine("        <input id=\"ref-search\" class=\"search-input\" type=\"search\" placeholder=\"Search or filter workspace records...\" aria-label=\"Search records\" />");
        sb.AppendLine("        <span class=\"pill\" id=\"active-route-pill\">/</span>");
        sb.AppendLine("      </section>");
        sb.AppendLine("      <section class=\"card\" data-design-region=\"primaryCard\">");
        sb.AppendLine($"        <h1 id=\"view-title\" style=\"margin:0 0 6px 0;font-size:20px\">{brand}</h1>");
        sb.AppendLine($"        <p id=\"view-purpose\" class=\"muted\" style=\"margin:0 0 14px 0\">{tagline}</p>");
        sb.AppendLine("        <div id=\"components-grid\" class=\"items-grid\"></div>");
        sb.AppendLine("      </section>");
        sb.AppendLine("    </main>");
        if (hasAside)
        {
            sb.AppendLine("    <aside class=\"aside-rail\" data-design-region=\"asideRail\" role=\"complementary\">");
            sb.AppendLine("      <div style=\"font-weight:700;font-size:14px\">Context &amp; Activity</div>");
            sb.AppendLine($"      <div class=\"muted\">Layout: {WebUtility.HtmlEncode(intent.LayoutArchitecture)}</div>");
            sb.AppendLine($"      <div class=\"muted\">Auth Mode: {WebUtility.HtmlEncode(intent.AuthMode)}</div>");
            sb.AppendLine("      <div id=\"checklist-preview\" class=\"muted\" style=\"font-size:12px\"></div>");
            sb.AppendLine("    </aside>");
        }
        sb.AppendLine("  </div>");
        sb.AppendLine("  <script>");
        sb.AppendLine($"    const SCREENS = {screensJson};");
        sb.AppendLine($"    const COMPONENTS = {componentsJson};");
        sb.AppendLine("    const params = new URLSearchParams(location.search);");
        sb.AppendLine("    function setTheme(theme) {");
        sb.AppendLine("      const next = theme === 'dark' ? 'dark' : 'light';");
        sb.AppendLine("      document.documentElement.setAttribute('data-theme', next);");
        sb.AppendLine("      document.documentElement.classList.toggle('dark', next === 'dark');");
        sb.AppendLine("    }");
        sb.AppendLine("    function renderView(viewId) {");
        sb.AppendLine("      const scr = SCREENS.find(s => s.id === viewId) || SCREENS[0];");
        sb.AppendLine("      document.querySelectorAll('.nav-item').forEach(b => b.classList.toggle('is-active', b.dataset.view === scr.id));");
        sb.AppendLine("      document.getElementById('view-title').textContent = scr.label;");
        sb.AppendLine("      document.getElementById('view-purpose').textContent = scr.purpose;");
        sb.AppendLine("      document.getElementById('active-route-pill').textContent = scr.path;");
        sb.AppendLine("    }");
        sb.AppendLine("    const grid = document.getElementById('components-grid');");
        sb.AppendLine("    COMPONENTS.forEach(c => {");
        sb.AppendLine("      const card = document.createElement('article');");
        sb.AppendLine("      card.style.cssText = 'padding:12px;border:1px solid var(--border-subtle);border-radius:var(--radius);background:var(--bg-elevated)';");
        sb.AppendLine("      card.innerHTML = `<div style=\"font-weight:700;font-size:13px\">${c.name}</div><div class=\"muted\" style=\"font-size:12px;margin:4px 0\">${c.role}</div><span class=\"pill\">${c.regionId}</span>`;");
        sb.AppendLine("      grid.appendChild(card);");
        sb.AppendLine("    });");
        sb.AppendLine("    setTheme(params.get('theme') || 'light');");
        sb.AppendLine("    renderView(params.get('view') || (SCREENS[0] && SCREENS[0].id));");
        sb.AppendLine("    document.querySelectorAll('.nav-item').forEach(b => b.addEventListener('click', () => renderView(b.dataset.view)));");
        sb.AppendLine("    document.getElementById('theme-toggle').addEventListener('click', () => {");
        sb.AppendLine("      const cur = document.documentElement.getAttribute('data-theme');");
        sb.AppendLine("      setTheme(cur === 'dark' ? 'light' : 'dark');");
        sb.AppendLine("    });");
        sb.AppendLine("  </script>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static string ComputeSha256Hex(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content ?? string.Empty)));
}
