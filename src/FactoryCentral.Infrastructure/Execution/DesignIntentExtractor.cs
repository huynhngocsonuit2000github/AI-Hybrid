using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record DesignPaletteTokens(
    string BgCanvas,
    string BgSurface,
    string BgElevated,
    string TextPrimary,
    string TextSecondary,
    string BorderSubtle,
    string AccentPrimary,
    string AccentHover,
    string AccentSoft,
    string Success,
    string Warning,
    string Danger);

public sealed record ExtractedDesignScreen(
    string Id,
    string Label,
    string Path,
    string[] FallbackPaths,
    bool Required,
    bool AuthRequired,
    string Purpose,
    string[] ExpectedControls,
    string[] ExpectedRegions);

public sealed record ExtractedDesignComponent(
    string Name,
    string RegionId,
    string Role,
    string LayoutRule,
    string[] States,
    string[] InteractiveControls,
    string AccessibilityExpectation);

public sealed record ExtractedDesignInteraction(
    string Id,
    string Name,
    string Type,
    string[] TriggerKeywords,
    string ExpectedOutcome);

public sealed record ExtractedDesignIntent(
    string ProjectId,
    string RequirementId,
    int RequirementVersion,
    string PayloadHash,
    bool IsUiProject,
    string UiFrameworkHint,
    string BrandName,
    string Tagline,
    string AppArchetype,
    string LayoutArchitecture,
    string AestheticTone,
    string Density,
    string CornerStyle,
    string FontStack,
    string AuthMode,
    string[] ReferenceInspirations,
    string[] DesignPrinciples,
    string[] ExclusionsAndAntiPatterns,
    string[] SupportedThemes,
    DesignPaletteTokens LightTokens,
    DesignPaletteTokens DarkTokens,
    ExtractedDesignScreen[] Screens,
    ExtractedDesignComponent[] Components,
    ExtractedDesignInteraction[] Interactions,
    string[] AcceptanceChecklist);

/// <summary>
/// Deterministically extracts structured UI/UX design intent, domain identity, tokens,
/// screens, components, and expected interactions from any approved requirement payload
/// without hard-coding project-specific templates.
/// </summary>
public static partial class DesignIntentExtractor
{
    public static ExtractedDesignIntent Extract(
        string projectId,
        string requirementId,
        int requirementVersion,
        string payloadHash,
        string payloadJson,
        IReadOnlyCollection<string>? changedFiles = null,
        string? taskSummary = null,
        string? taskDescription = null)
    {
        var fields = ParseRequirementFields(payloadJson, projectId, taskSummary, taskDescription);
        var fullCorpus = BuildCorpus(fields);
        var isUi = DetectIsUiProject(fields, fullCorpus, changedFiles);
        var frameworkHint = DetectFrameworkHint(fullCorpus, changedFiles);
        var archetype = DetectArchetype(fullCorpus);
        var layoutArchitecture = DetectLayoutArchitecture(fullCorpus, archetype);
        var brandName = DeriveBrandName(fields.ProjectName, fields.Title, projectId);
        var tagline = BuildTagline(fields.Objective, brandName);
        var aestheticTone = DetectAestheticTone(fullCorpus, archetype);
        var density = DetectDensity(fullCorpus, archetype);
        var cornerStyle = DetectCornerStyle(fullCorpus, archetype);
        var fontStack = DetectFontStack(fullCorpus);
        var authMode = DetectAuthMode(fullCorpus);
        var themes = DetectThemes(fullCorpus);
        var (lightTokens, darkTokens) = BuildOriginalPalette(projectId, fullCorpus, archetype);
        var inspirations = ExtractInspirations(fullCorpus);
        var exclusions = BuildExclusions(fields.OutOfScope, authMode);
        var screens = ExtractScreens(fields, fullCorpus, archetype, authMode);
        var components = ExtractComponents(fields, fullCorpus, archetype, layoutArchitecture, screens);
        var interactions = ExtractInteractions(fields, fullCorpus, authMode, themes);
        var checklist = BuildAcceptanceChecklist(fields, screens, components, interactions, themes);

        var intent = new ExtractedDesignIntent(
            ProjectId: projectId,
            RequirementId: requirementId,
            RequirementVersion: requirementVersion,
            PayloadHash: payloadHash,
            IsUiProject: isUi,
            UiFrameworkHint: frameworkHint,
            BrandName: brandName,
            Tagline: tagline,
            AppArchetype: archetype,
            LayoutArchitecture: layoutArchitecture,
            AestheticTone: aestheticTone,
            Density: density,
            CornerStyle: cornerStyle,
            FontStack: fontStack,
            AuthMode: authMode,
            ReferenceInspirations: inspirations,
            DesignPrinciples: BuildDesignPrinciples(archetype, layoutArchitecture, aestheticTone, inspirations),
            ExclusionsAndAntiPatterns: exclusions,
            SupportedThemes: themes,
            LightTokens: lightTokens,
            DarkTokens: darkTokens,
            Screens: screens,
            Components: components,
            Interactions: interactions,
            AcceptanceChecklist: checklist);

        return ApplyExplicitDesignIntentOverrides(intent, fields.ExplicitDesignIntent);
    }

    private sealed record CorpusFields(
        string? ProjectName,
        string Title,
        string Objective,
        string[] Scope,
        string[] OutOfScope,
        string[] FunctionalRequirements,
        string[] TechnicalRequirements,
        string[] ImpactedModules,
        string[] NewModules,
        string[] AcceptanceCriteria,
        string[] TestingRequirements,
        string[] TaskTitles,
        string[] TaskDescriptions,
        JsonElement? ExplicitDesignIntent);

    private static CorpusFields ParseRequirementFields(string payloadJson, string projectId, string? taskSummary, string? taskDescription)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return new CorpusFields(null, taskSummary ?? projectId, taskDescription ?? string.Empty,
                [], [], [], [], [], [], [], [],
                string.IsNullOrWhiteSpace(taskSummary) ? [] : [taskSummary],
                string.IsNullOrWhiteSpace(taskDescription) ? [] : [taskDescription],
                null);
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var r = doc.RootElement;
            string? projectName = r.TryGetProperty("projectName", out var pn) && pn.ValueKind == JsonValueKind.String ? pn.GetString() : null;
            string title = r.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? projectId : (taskSummary ?? projectId);
            string objective = r.TryGetProperty("objective", out var obj) && obj.ValueKind == JsonValueKind.String ? obj.GetString() ?? string.Empty : (taskDescription ?? string.Empty);

            var scope = ReadStrArray(r, "scope");
            var outOfScope = ReadStrArray(r, "outOfScope");
            var func = ReadStrArray(r, "functionalRequirements");
            var tech = ReadStrArray(r, "technicalRequirements");
            var impacted = ReadStrArray(r, "impactedModules");
            var newMods = ReadStrArray(r, "newModules");
            var ac = ReadStrArray(r, "acceptanceCriteria");
            var tests = ReadStrArray(r, "testingRequirements");

            var taskTitles = new List<string>();
            var taskDescs = new List<string>();
            if (!string.IsNullOrWhiteSpace(taskSummary)) taskTitles.Add(taskSummary);
            if (!string.IsNullOrWhiteSpace(taskDescription)) taskDescs.Add(taskDescription);

            if (r.TryGetProperty("tasks", out var tasksEl) && tasksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var task in tasksEl.EnumerateArray())
                {
                    if (task.TryGetProperty("title", out var tt) && tt.ValueKind == JsonValueKind.String)
                        taskTitles.Add(tt.GetString()!);
                    if (task.TryGetProperty("description", out var td) && td.ValueKind == JsonValueKind.String)
                        taskDescs.Add(td.GetString()!);
                    scope = scope.Concat(ReadStrArray(task, "scope")).ToArray();
                    tech = tech.Concat(ReadStrArray(task, "technicalRequirements")).ToArray();
                    ac = ac.Concat(ReadStrArray(task, "acceptanceCriteria")).ToArray();
                }
            }

            JsonElement? explicitDesign = null;
            if (r.TryGetProperty("designIntent", out var di) && di.ValueKind == JsonValueKind.Object)
                explicitDesign = di.Clone();
            else if (r.TryGetProperty("uiDesign", out var uiD) && uiD.ValueKind == JsonValueKind.Object)
                explicitDesign = uiD.Clone();

            return new CorpusFields(
                projectName, title, objective,
                scope.Distinct(StringComparer.Ordinal).ToArray(),
                outOfScope.Distinct(StringComparer.Ordinal).ToArray(),
                func.Distinct(StringComparer.Ordinal).ToArray(),
                tech.Distinct(StringComparer.Ordinal).ToArray(),
                impacted.Distinct(StringComparer.Ordinal).ToArray(),
                newMods.Distinct(StringComparer.Ordinal).ToArray(),
                ac.Distinct(StringComparer.Ordinal).ToArray(),
                tests.Distinct(StringComparer.Ordinal).ToArray(),
                taskTitles.ToArray(),
                taskDescs.ToArray(),
                explicitDesign);
        }
        catch (JsonException)
        {
            return new CorpusFields(null, taskSummary ?? projectId, taskDescription ?? payloadJson,
                [], [], [], [], [], [], [], [], [], [], null);
        }
    }

    private static string[] ReadStrArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        return el.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
            .Select(x => x.GetString()!.Trim())
            .ToArray();
    }

    private static string BuildCorpus(CorpusFields f) => string.Join("\n", new[]
    {
        f.ProjectName ?? "",
        f.Title,
        f.Objective,
        string.Join("\n", f.Scope),
        string.Join("\n", f.FunctionalRequirements),
        string.Join("\n", f.TechnicalRequirements),
        string.Join("\n", f.ImpactedModules),
        string.Join("\n", f.NewModules),
        string.Join("\n", f.AcceptanceCriteria),
        string.Join("\n", f.TaskTitles),
        string.Join("\n", f.TaskDescriptions)
    });

    private static bool DetectIsUiProject(CorpusFields f, string corpus, IReadOnlyCollection<string>? changedFiles)
    {
        if (f.ExplicitDesignIntent.HasValue) return true;
        if (changedFiles is not null && changedFiles.Any(VisualTargetResolver.IsUiChangedFile)) return true;

        var uiModuleTokens = new[] { "web", "ui", "frontend", "client", "spa", "portal", "app", "dashboard", "storefront" };
        if (f.ImpactedModules.Concat(f.NewModules).Any(m =>
                uiModuleTokens.Any(tok => m.Contains(tok, StringComparison.OrdinalIgnoreCase))))
            return true;

        return UiKeywordRegex().IsMatch(corpus);
    }

    private static string DetectFrameworkHint(string corpus, IReadOnlyCollection<string>? changedFiles)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("angular") || (changedFiles?.Any(f => f.EndsWith(".component.ts", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".component.html", StringComparison.OrdinalIgnoreCase)) ?? false))
            return "angular";
        if (lower.Contains("next.js") || lower.Contains("nextjs"))
            return "nextjs";
        if (lower.Contains("react") || (changedFiles?.Any(f => f.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase)) ?? false))
            return "react";
        if (lower.Contains("vue") || (changedFiles?.Any(f => f.EndsWith(".vue", StringComparison.OrdinalIgnoreCase)) ?? false))
            return "vue";
        if (lower.Contains("svelte") || (changedFiles?.Any(f => f.EndsWith(".svelte", StringComparison.OrdinalIgnoreCase)) ?? false))
            return "svelte";
        if (lower.Contains("blazor") || lower.Contains("razor"))
            return "blazor";
        if (lower.Contains("tailwind") || lower.Contains("html") || lower.Contains("spa"))
            return "html";
        return "auto";
    }

    private static string DetectArchetype(string corpus)
    {
        var scores = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["community_stream"] = ScoreKeywords(corpus, "feed", "post", "composer", "comment", "reaction", "like", "friend", "follower", "timeline", "social", "profile", "notification"),
            ["marketplace_commerce"] = ScoreKeywords(corpus, "product", "catalog", "store", "storefront", "cart", "checkout", "order", "price", "merchant", "category", "wishlist", "marketplace", "shop"),
            ["media_streaming"] = ScoreKeywords(corpus, "video", "watch", "player", "channel", "playlist", "stream", "episode", "audio", "podcast", "subscribe", "thumbnail", "playback"),
            ["finance_ledger"] = ScoreKeywords(corpus, "expense", "budget", "transaction", "ledger", "wallet", "income", "spending", "balance", "savings", "invoice", "currency", "receipt"),
            ["productivity_workspace"] = ScoreKeywords(corpus, "task", "todo", "kanban", "board", "checklist", "due date", "priority", "milestone", "workspace", "note", "sprint", "reminder"),
            ["learning_studio"] = ScoreKeywords(corpus, "vocabulary", "flashcard", "quiz", "deck", "lesson", "study", "mastery", "score", "spaced repetition", "exam", "word", "toeic"),
            ["analytics_console"] = ScoreKeywords(corpus, "telemetry", "analytics", "kpi", "pipeline", "audit", "monitoring", "metrics", "logs", "chart", "report", "status")
        };

        var best = scores.OrderByDescending(kv => kv.Value).First();
        return best.Value >= 2 ? best.Key : "web_application";
    }

    private static int ScoreKeywords(string corpus, params string[] terms)
    {
        var lower = corpus.ToLowerInvariant();
        int score = 0;
        foreach (var t in terms)
        {
            if (Regex.IsMatch(lower, $@"\b{Regex.Escape(t)}\b"))
                score++;
        }
        return score;
    }

    private static string DetectLayoutArchitecture(string corpus, string archetype)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("three-column") || lower.Contains("3-column") || lower.Contains("left rail") && lower.Contains("right rail"))
            return "top-header-three-column";
        if (lower.Contains("kanban") || lower.Contains("columns board"))
            return "top-header-board-columns";
        if (lower.Contains("split view") || lower.Contains("split pane") || lower.Contains("master-detail") || lower.Contains("master detail"))
            return "sidebar-split-detail";
        if (lower.Contains("top nav") && !lower.Contains("sidebar"))
            return "top-header-catalog-grid";
        if (lower.Contains("sidebar") || lower.Contains("navigation rail") || lower.Contains("left rail"))
            return "sidebar-workspace";

        return archetype switch
        {
            "community_stream" => "top-header-three-column",
            "marketplace_commerce" => "top-header-catalog-grid",
            "media_streaming" => "top-header-media-split",
            "finance_ledger" => "sidebar-kpi-ledger",
            "productivity_workspace" => "sidebar-workspace",
            "learning_studio" => "top-header-study-studio",
            "analytics_console" => "sidebar-kpi-ledger",
            _ => "sidebar-workspace"
        };
    }

    private static string DeriveBrandName(string? projectName, string title, string projectId)
    {
        if (!string.IsNullOrWhiteSpace(projectName))
            return projectName.Trim();

        if (!string.IsNullOrWhiteSpace(title))
        {
            var cleaned = TitleNoiseRegex().Replace(title, "").Trim();
            if (cleaned.Length >= 3 && cleaned.Length <= 48)
                return cleaned;
        }

        return string.Join(' ', projectId
            .Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    private static string BuildTagline(string objective, string brandName)
    {
        if (!string.IsNullOrWhiteSpace(objective))
        {
            var firstSentence = objective.Split(['.', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (firstSentence.Length is >= 12 and <= 140)
                return firstSentence;
        }
        return $"{brandName} — purposeful, responsive web application.";
    }

    private static string DetectAestheticTone(string corpus, string archetype)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("minimal") || lower.Contains("clean") || lower.Contains("whitespace"))
            return "clean-minimal";
        if (lower.Contains("editorial") || lower.Contains("magazine") || lower.Contains("typography-first"))
            return "editorial";
        if (lower.Contains("vibrant") || lower.Contains("playful") || lower.Contains("energetic"))
            return "vivid-expressive";
        if (lower.Contains("compact") || lower.Contains("dense") || lower.Contains("power user"))
            return "crisp-utility";

        return archetype switch
        {
            "marketplace_commerce" => "vivid-expressive",
            "learning_studio" => "warm-focused",
            "finance_ledger" or "analytics_console" => "crisp-utility",
            _ => "clean-modern"
        };
    }

    private static string DetectDensity(string corpus, string archetype)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("compact") || lower.Contains("dense") || lower.Contains("high-density"))
            return "compact";
        if (lower.Contains("airy") || lower.Contains("spacious") || lower.Contains("generous whitespace"))
            return "spacious";
        return archetype is "analytics_console" or "finance_ledger" ? "balanced-compact" : "comfortable";
    }

    private static string DetectCornerStyle(string corpus, string archetype)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("sharp") || lower.Contains("square") || lower.Contains("brutalist"))
            return "sharp-4px";
        if (lower.Contains("pill"))
            return "pill-16px";
        return archetype is "community_stream" or "learning_studio" ? "rounded-14px" : "rounded-10px";
    }

    private static string DetectFontStack(string corpus)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("plus jakarta sans"))
            return "'Plus Jakarta Sans', 'Inter', system-ui, -apple-system, sans-serif";
        if (lower.Contains("jetbrains mono") && lower.Contains("serif"))
            return "'Newsreader', Georgia, serif";
        if (lower.Contains("roboto"))
            return "'Roboto', 'Inter', system-ui, -apple-system, sans-serif";
        if (lower.Contains("manrope"))
            return "'Manrope', 'Inter', system-ui, sans-serif";
        return "'Inter', 'Plus Jakarta Sans', system-ui, -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif";
    }

    private static string DetectAuthMode(string corpus)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("no login") || lower.Contains("without authentication") ||
            lower.Contains("anonymous") || lower.Contains("guest only"))
            return "none";
        if (Regex.IsMatch(lower, @"\b(login|sign in|signup|register|jwt|oauth|session|auth guard|password)\b"))
            return "session_form";
        return "optional_guest";
    }

    private static string[] DetectThemes(string corpus)
    {
        var lower = corpus.ToLowerInvariant();
        if (lower.Contains("dark only") || lower.Contains("dark-only"))
            return ["dark"];
        if (lower.Contains("light only") || lower.Contains("light-only"))
            return ["light"];
        return ["light", "dark"];
    }

    private static (DesignPaletteTokens Light, DesignPaletteTokens Dark) BuildOriginalPalette(
        string projectId, string corpus, string archetype)
    {
        // Determine base accent hue from explicit color request or deterministic projectId hash
        var lower = corpus.ToLowerInvariant();
        int? explicitHue = null;
        if (lower.Contains("emerald") || lower.Contains("mint")) explicitHue = 158;
        else if (lower.Contains("teal") || lower.Contains("cyan")) explicitHue = 186;
        else if (lower.Contains("amber") || lower.Contains("gold")) explicitHue = 36;
        else if (lower.Contains("coral") || lower.Contains("orange")) explicitHue = 16;
        else if (lower.Contains("rose") || lower.Contains("crimson") || lower.Contains("red")) explicitHue = 348;
        else if (lower.Contains("violet") || lower.Contains("purple") || lower.Contains("indigo")) explicitHue = 252;
        else if (lower.Contains("royal blue") || lower.Contains("azure") || lower.Contains("sky blue")) explicitHue = 214;

        int hue;
        if (explicitHue.HasValue)
        {
            hue = explicitHue.Value;
        }
        else
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{projectId}:{archetype}"));
            // Curated pleasant accessible hues spaced cleanly across the spectrum
            int[] paletteHues = [215, 162, 250, 188, 22, 338, 198, 272];
            hue = paletteHues[hash[0] % paletteHues.Length];
        }

        // Convert HSL -> Hex with guaranteed high-contrast surface pairs
        var accent = HslToHex(hue, 76, 46);
        var accentHover = HslToHex(hue, 80, 38);
        var accentSoft = HslToHex(hue, 85, 94);
        var accentDark = HslToHex(hue, 82, 62);
        var accentDarkHover = HslToHex(hue, 85, 70);
        var accentDarkSoft = HslToHex(hue, 45, 20);

        var light = new DesignPaletteTokens(
            BgCanvas: HslToHex(hue, 18, 97),
            BgSurface: "#ffffff",
            BgElevated: HslToHex(hue, 16, 94),
            TextPrimary: HslToHex(hue, 22, 12),
            TextSecondary: HslToHex(hue, 14, 40),
            BorderSubtle: HslToHex(hue, 16, 86),
            AccentPrimary: accent,
            AccentHover: accentHover,
            AccentSoft: accentSoft,
            Success: "#15803d",
            Warning: "#b45309",
            Danger: "#be123c");

        var dark = new DesignPaletteTokens(
            BgCanvas: HslToHex(hue, 22, 8),
            BgSurface: HslToHex(hue, 20, 12),
            BgElevated: HslToHex(hue, 18, 17),
            TextPrimary: HslToHex(hue, 20, 95),
            TextSecondary: HslToHex(hue, 14, 70),
            BorderSubtle: HslToHex(hue, 16, 24),
            AccentPrimary: accentDark,
            AccentHover: accentDarkHover,
            AccentSoft: accentDarkSoft,
            Success: "#22c55e",
            Warning: "#f59e0b",
            Danger: "#fb7185");

        return (light, dark);
    }

    private static string[] ExtractInspirations(string corpus)
    {
        var list = new List<string>();
        foreach (Match m in InspirationPatternRegex().Matches(corpus))
        {
            var phrase = m.Groups[1].Value.Trim().TrimEnd('.', ',', ';');
            if (phrase.Length is >= 2 and <= 48 && !list.Contains(phrase, StringComparer.OrdinalIgnoreCase))
                list.Add(phrase);
        }
        return list.Take(6).ToArray();
    }

    private static string[] BuildExclusions(string[] outOfScope, string authMode)
    {
        var exclusions = new List<string>(outOfScope);
        exclusions.Add("Never copy trademarked third-party logos, names, or colors when inspired by a reference product; maintain original project identity.");
        exclusions.Add("Never replace domain workflows with generic placeholder KPI cards or hardcoded mock arrays.");
        exclusions.Add("Never leave raw console errors, HTTP 5xx/unexpected 4xx errors, or horizontal overflow across desktop/tablet/mobile.");
        if (authMode == "none")
            exclusions.Add("Do not gate primary routes behind an unrequested mandatory login screen.");
        return exclusions.Distinct(StringComparer.Ordinal).Take(12).ToArray();
    }

    private static ExtractedDesignScreen[] ExtractScreens(CorpusFields f, string corpus, string archetype, string authMode)
    {
        var screens = new List<ExtractedDesignScreen>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddScreen(string id, string label, string path, bool required, bool authReq, string purpose, string[] controls, string[] regions, params string[] fallbacks)
        {
            var cleanId = SlugRegex().Replace(id.ToLowerInvariant(), "-").Trim('-');
            if (string.IsNullOrWhiteSpace(cleanId)) cleanId = "home";
            var normalizedPath = path.StartsWith('/') ? path : "/" + path;
            if (!seenPaths.Add(normalizedPath)) return;

            screens.Add(new ExtractedDesignScreen(
                Id: cleanId,
                Label: label,
                Path: normalizedPath,
                FallbackPaths: fallbacks.Length > 0 ? fallbacks : [normalizedPath],
                Required: required,
                AuthRequired: authReq,
                Purpose: purpose,
                ExpectedControls: controls,
                ExpectedRegions: regions));
        }

        // 1. Extract explicit paths mentioned in requirement (e.g. /feed, /transactions, /cart, /vocab)
        foreach (Match m in ExplicitRouteRegex().Matches(corpus))
        {
            var p = m.Groups[1].Value;
            if (p.StartsWith("/api", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("/assets", StringComparison.OrdinalIgnoreCase) ||
                p.Contains('.'))
                continue;

            var seg = p.Trim('/').Split('/')[0];
            if (string.IsNullOrWhiteSpace(seg)) continue;
            var label = char.ToUpperInvariant(seg[0]) + seg[1..].Replace('-', ' ');
            var isAuth = seg.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                         seg.Contains("register", StringComparison.OrdinalIgnoreCase);
            AddScreen(seg, label, p, required: !isAuth, authReq: authMode == "session_form" && !isAuth,
                purpose: $"User-specified route '{p}' extracted from approved requirements.",
                controls: ["heading", "primary-action", "navigation"],
                regions: ["header", "navigation", "content", "primaryCard"]);
        }

        // 2. Discover semantic screen nouns dynamically from requirement text if < 2 explicit routes were specified
        var lower = corpus.ToLowerInvariant();
        if (screens.Count == 0)
        {
            var primaryName = archetype switch
            {
                "community_stream" => ("feed", "Feed", "/"),
                "marketplace_commerce" => ("catalog", "Catalog", "/"),
                "media_streaming" => ("home", "Browse", "/"),
                "finance_ledger" => ("overview", "Overview", "/"),
                "productivity_workspace" => ("workspace", "Tasks", "/"),
                "learning_studio" => ("study", "Study", "/"),
                "analytics_console" => ("dashboard", "Dashboard", "/"),
                _ => ("home", "Workspace", "/")
            };

            AddScreen(primaryName.Item1, primaryName.Item2, primaryName.Item3,
                required: true,
                authReq: authMode == "session_form",
                purpose: f.Objective.Length > 120 ? f.Objective[..120] : f.Objective,
                controls: InferPrimaryControls(lower),
                regions: ["header", "navigation", "content", "primaryCard"]);
        }

        var secondaryCandidates = new (string KeywordPattern, string Id, string Label, string Path, string Purpose)[]
        {
            (@"\b(transactions?|expense\s+logs?|ledger|entries)\b", "transactions", "Transactions", "/transactions", "Manage and filter itemized entries."),
            (@"\b(budgets?|limits?|category\s+splits?|categories)\b", "budgets", "Budgets", "/budgets", "Track category allocations and limits."),
            (@"\b(cart|basket|checkout)\b", "cart", "Cart", "/cart", "Review selected items and complete checkout."),
            (@"\b(wishlist|saved\s+items|favorites|bookmarks)\b", "saved", "Saved", "/saved", "Access bookmarked or saved items."),
            (@"\b(friends?|connections?|network|contacts?)\b", "connections", "Connections", "/friends", "Browse connections and manage requests."),
            (@"\b(notifications?|alerts?|activity\s+feed)\b", "notifications", "Notifications", "/notifications", "Review recent activity updates."),
            (@"\b(search|explore|discover)\b", "search", "Search", "/search", "Search and filter domain records."),
            (@"\b(quiz|practice|test\s+mode)\b", "quiz", "Practice", "/quiz", "Interactive practice and evaluation view."),
            (@"\b(profile|account|user\s+page)\b", "profile", "Profile", "/profile", "View user profile, timeline, and details."),
            (@"\b(settings?|preferences?|configuration)\b", "settings", "Settings", "/settings", "Manage user and display preferences.")
        };

        foreach (var cand in secondaryCandidates)
        {
            if (screens.Count >= 5) break;
            if (Regex.IsMatch(lower, cand.KeywordPattern))
            {
                AddScreen(cand.Id, cand.Label, cand.Path, required: false, authReq: authMode == "session_form",
                    purpose: cand.Purpose,
                    controls: ["heading", "primary-action"],
                    regions: ["header", "navigation", "content", "primaryCard"],
                    cand.Path, "/");
            }
        }

        // Include auth entry screen only when authentication is explicitly required
        if (authMode == "session_form" && !screens.Any(s => s.Id is "login" or "auth"))
        {
            AddScreen("login", "Sign In", "/login", required: false, authReq: false,
                purpose: "Authenticate or create an account when session auth is required.",
                controls: ["email-or-username", "password", "submit"],
                regions: ["content", "primaryCard"],
                "/login", "/auth", "/register");
        }

        return screens.ToArray();
    }

    private static string[] InferPrimaryControls(string lower)
    {
        var controls = new List<string> { "navigation", "theme-toggle" };
        if (Regex.IsMatch(lower, @"\b(search|find|query)\b")) controls.Add("search-input");
        if (Regex.IsMatch(lower, @"\b(filter|sort|category|tab)\b")) controls.Add("filter-controls");
        if (Regex.IsMatch(lower, @"\b(create|add|new|post|compose|submit)\b")) controls.Add("create-action");
        if (Regex.IsMatch(lower, @"\b(edit|update|delete|remove)\b")) controls.Add("item-actions");
        return controls.ToArray();
    }

    private static ExtractedDesignComponent[] ExtractComponents(
        CorpusFields f,
        string corpus,
        string archetype,
        string layoutArchitecture,
        ExtractedDesignScreen[] screens)
    {
        var lower = corpus.ToLowerInvariant();
        var list = new List<ExtractedDesignComponent>
        {
            new(
                Name: "AppShellHeader",
                RegionId: "header",
                Role: "Sticky top header anchoring brand mark, contextual utility bar, and theme switcher.",
                LayoutRule: "Full-width top sticky bar (height 56px-68px), single row on desktop, compact spacing on mobile with zero horizontal overflow.",
                States: ["default", "scrolled", "mobile-compact"],
                InteractiveControls: ["brand-link", "theme-toggle"],
                AccessibilityExpectation: "Use <header> landmark, clear contrast >= 4.5:1, keyboard-focusable controls >= 40px tap target."),
            new(
                Name: "PrimaryNavigation",
                RegionId: "navigation",
                Role: "Consistent multi-route navigation connecting every core screen in the application.",
                LayoutRule: layoutArchitecture.StartsWith("sidebar", StringComparison.Ordinal)
                    ? "Persistent left sidebar rail on desktop (>=1024px) collapsing cleanly to a top/bottom bar on tablet/mobile."
                    : "Integrated navigation rail/tabs inside header or left rail collapsing gracefully on mobile.",
                States: ["default", "active-route", "mobile-drawer-or-bar"],
                InteractiveControls: screens.Select(s => $"nav-{s.Id}").ToArray(),
                AccessibilityExpectation: "Use <nav aria-label='Primary'>, aria-current='page' on active route, zero wrapped collisions."),
            new(
                Name: "PrimaryWorkspaceSurface",
                RegionId: "content",
                Role: "Main interactive workspace displaying authentic domain data and primary workflow controls.",
                LayoutRule: "Centered or multi-column responsive container with bounded measure, crisp card spacing, and clean visual hierarchy.",
                States: ["populated", "loading", "empty", "error"],
                InteractiveControls: InferPrimaryControls(lower),
                AccessibilityExpectation: "Use <main> landmark, single <h1> hierarchy, explicit error/empty states with recovery action."),
            new(
                Name: "PrimaryDomainCardOrCollection",
                RegionId: "primaryCard",
                Role: "Core repeatable domain item surface (card/row/post/tile/record) matching the project archetype.",
                LayoutRule: "Structured card geometry with elevated surface background, 1px subtle border, clear typography scale, and aligned metadata/actions.",
                States: ["default", "hover", "selected", "empty"],
                InteractiveControls: ["open-detail", "primary-item-action"],
                AccessibilityExpectation: "Use semantic <article>, <table>, or list roles with visible focus indicators and >= 4.5:1 text contrast.")
        };

        if (layoutArchitecture is "top-header-three-column" or "sidebar-split-detail" or "top-header-media-split" or "sidebar-kpi-ledger")
        {
            list.Add(new(
                Name: "ContextualAsideRail",
                RegionId: "asideRail",
                Role: "Contextual companion rail (summary insights, active contacts, queue, or detail inspector) on desktop viewports.",
                LayoutRule: "Secondary right or split column (260px-340px) visible on desktop (>=1024px), gracefully stacked or tucked on tablet/mobile.",
                States: ["desktop-visible", "responsive-stacked"],
                InteractiveControls: ["contextual-quick-action"],
                AccessibilityExpectation: "Use <aside> landmark with meaningful heading; never overlap primary main content."));
        }

        if (Regex.IsMatch(lower, @"\b(create|add|new|compose|post|form|modal)\b"))
        {
            list.Add(new(
                Name: "ActionComposerOrForm",
                RegionId: "actionBar",
                Role: "Inline composer, modal, or form enabling users to create or update primary domain records.",
                LayoutRule: "Prominently positioned above or adjacent to primary collection with labeled fields, inline validation, and clear submit state.",
                States: ["idle", "editing", "submitting", "validation-error"],
                InteractiveControls: ["form-inputs", "submit-button", "reset-or-cancel"],
                AccessibilityExpectation: "Explicit <label> or aria-label on every control, inline error announcement, disabled loading indicator."));
        }

        return list.ToArray();
    }

    private static ExtractedDesignInteraction[] ExtractInteractions(
        CorpusFields f,
        string corpus,
        string authMode,
        string[] themes)
    {
        var lower = corpus.ToLowerInvariant();
        var list = new List<ExtractedDesignInteraction>
        {
            new("int-navigation", "Cross-Screen Navigation", "navigation", ["nav", "tab", "route", "link"],
                "Navigating between visible navigation links updates the active view/route smoothly with zero console or 404/5xx API errors.")
        };

        if (themes.Contains("light") && themes.Contains("dark"))
        {
            list.Add(new("int-theme-toggle", "Light & Dark Theme Switch", "toggle_theme", ["theme", "dark", "light", "mode"],
                "Switching between Light and Dark themes visibly updates background, surface, border, and text color tokens while preserving contrast."));
        }

        if (Regex.IsMatch(lower, @"\b(search|filter|sort|category)\b"))
        {
            list.Add(new("int-search-filter", "Search & Filter Controls", "search_filter", ["search", "filter", "category", "sort"],
                "Entering a search query or toggling a filter updates visible results deterministically without uncaught errors."));
        }

        if (Regex.IsMatch(lower, @"\b(create|add|new|compose|post|todo|expense|task)\b"))
        {
            list.Add(new("int-create-flow", "Primary Create / Submit Flow", "create_item", ["add", "create", "new", "post", "save", "submit"],
                "Creating or submitting a valid domain item updates the rendered state cleanly or surfaces explicit validation/API feedback."));
        }

        if (authMode == "session_form")
        {
            list.Add(new("int-auth-flow", "Authentication & Session State", "auth_session", ["login", "register", "sign in", "sign up"],
                "Registration/Login establishes an authenticated session, unlocks protected routes, and handles 401 session expiry gracefully without broken banners."));
        }

        return list.ToArray();
    }

    private static string[] BuildAcceptanceChecklist(
        CorpusFields f,
        ExtractedDesignScreen[] screens,
        ExtractedDesignComponent[] components,
        ExtractedDesignInteraction[] interactions,
        string[] themes)
    {
        var items = new List<string>();
        foreach (var ac in f.AcceptanceCriteria.Take(10))
            items.Add(ac);

        items.Add($"Render all required screens cleanly: {string.Join(", ", screens.Select(s => $"{s.Label} ({s.Path})"))}");
        items.Add($"Implement cohesive layout & components: {string.Join(", ", components.Select(c => c.Name))}");
        items.Add($"Verify themes ({string.Join(" & ", themes)}) and responsive breakpoints (1440x900 desktop, 768x1024 tablet, 375x812 mobile) with zero horizontal overflow.");
        items.Add($"Exercise real interactions ({string.Join(", ", interactions.Select(i => i.Name))}) with zero console errors and zero API 5xx/unexpected 4xx failures.");
        return items.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string[] BuildDesignPrinciples(
        string archetype,
        string layoutArchitecture,
        string aestheticTone,
        string[] inspirations)
    {
        var list = new List<string>
        {
            $"Architecture: {layoutArchitecture} ({archetype}) rendered with a '{aestheticTone}' visual hierarchy.",
            "Original Identity: Use project-owned naming, custom cohesive palette tokens, clean typography hierarchy, and authentic domain copy.",
            "Complete Fidelity: Implement the entire approved screen flow, component structure, Light/Dark tokens, and responsive behavior—never superficial color-only tweaks."
        };
        if (inspirations.Length > 0)
        {
            list.Add($"Reference Pattern Alignment ({string.Join(", ", inspirations)}): Adopt their structural clarity, density balance, and interaction ergonomics while preserving original branding.");
        }
        return list.ToArray();
    }

    private static ExtractedDesignIntent ApplyExplicitDesignIntentOverrides(
        ExtractedDesignIntent intent,
        JsonElement? explicitJson)
    {
        if (!explicitJson.HasValue || explicitJson.Value.ValueKind != JsonValueKind.Object)
            return intent;

        var di = explicitJson.Value;
        var brand = TryStr(di, "brandName") ?? intent.BrandName;
        var tagline = TryStr(di, "tagline") ?? intent.Tagline;
        var archetype = TryStr(di, "appArchetype") ?? TryStr(di, "archetype") ?? intent.AppArchetype;
        var layout = TryStr(di, "layoutArchitecture") ?? intent.LayoutArchitecture;
        var tone = TryStr(di, "aestheticTone") ?? TryStr(di, "aesthetic") ?? intent.AestheticTone;
        var auth = TryStr(di, "authMode") ?? intent.AuthMode;
        var font = TryStr(di, "fontStack") ?? TryStr(di, "fontFamily") ?? intent.FontStack;

        var inspirations = ReadStrArray(di, "referenceInspirations").Concat(ReadStrArray(di, "referenceApps"))
            .Concat(intent.ReferenceInspirations).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        var exclusions = ReadStrArray(di, "antiPatterns").Concat(intent.ExclusionsAndAntiPatterns)
            .Distinct(StringComparer.Ordinal).Take(12).ToArray();

        return intent with
        {
            BrandName = brand,
            Tagline = tagline,
            AppArchetype = archetype,
            LayoutArchitecture = layout,
            AestheticTone = tone,
            AuthMode = auth,
            FontStack = font,
            ReferenceInspirations = inspirations,
            ExclusionsAndAntiPatterns = exclusions
        };
    }

    private static string? TryStr(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    private static string HslToHex(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 100) / 100.0;
        l = Math.Clamp(l, 0, 100) / 100.0;
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = l - c / 2.0;

        (double r1, double g1, double b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        int r = (int)Math.Round((r1 + m) * 255);
        int g = (int)Math.Round((g1 + m) * 255);
        int b = (int)Math.Round((b1 + m) * 255);
        return $"#{r:x2}{g:x2}{b:x2}";
    }

    [GeneratedRegex(@"\b(ui|ux|web|frontend|screen|page|layout|route|navigation|sidebar|header|footer|button|form|modal|drawer|card|feed|catalog|dashboard|chart|profile|timeline|theme|dark\s*mode|responsive|desktop|mobile|angular|react|vue|tailwind|css|html|component)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UiKeywordRegex();

    [GeneratedRegex(@"(?:^|\b)(?:build|create|implement|redesign|upgrade|modernize|mvp|v\d+)\s*[:-]?\s*", RegexOptions.IgnoreCase)]
    private static partial Regex TitleNoiseRegex();

    [GeneratedRegex(@"(?:like|inspired\s+by|similar\s+to|such\s+as|style\s+of|architecture\s+of)\s+([A-Z][A-Za-z0-9.+-]+(?:\s+[A-Z][A-Za-z0-9.+-]+)?)", RegexOptions.None)]
    private static partial Regex InspirationPatternRegex();

    [GeneratedRegex(@"(?:^|[\s(`""'\[])(/[a-z][a-z0-9_-]{1,32})(?=[\s.,;:)`""'\]?]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitRouteRegex();

    [GeneratedRegex(@"[^a-z0-9-]")]
    private static partial Regex SlugRegex();
}
