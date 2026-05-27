using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickSheetAiCosts;

/// <summary>
/// QuickSheet extension: AI API cost tracker.
/// Reads API key env vars and queries provider usage/billing endpoints.
///
/// Cell prefixes:
///   ai:                → summary of all configured providers
///   ai: openai         → OpenAI usage (today's tokens + cost)
///   ai: anthropic      → Anthropic usage (today's tokens + cost)
///   ai: models         → pricing table for common models
///   ai: calc 1000 gpt-4o → estimate cost for N tokens on a model
///   ai: budget         → monthly budget tracker (reads AI_BUDGET env var)
///   ai: compare        → cost comparison across providers for same task
///
/// Required env vars (set whichever providers you use):
///   OPENAI_API_KEY     — OpenAI API key (for usage endpoint)
///   ANTHROPIC_API_KEY  — Anthropic API key (for usage endpoint)
///   AI_BUDGET          — Monthly budget in USD (e.g., "50.00")
///   AI_SPEND_LOG       — Path to spend log CSV (auto-created if missing)
/// </summary>
class Program
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    // Known model pricing (per 1M tokens, USD) — updated May 2026
    static readonly Dictionary<string, (double Input, double Output)> ModelPricing = new()
    {
        ["gpt-4o"] = (2.50, 10.00),
        ["gpt-4o-mini"] = (0.15, 0.60),
        ["gpt-4-turbo"] = (10.00, 30.00),
        ["gpt-4"] = (30.00, 60.00),
        ["gpt-3.5-turbo"] = (0.50, 1.50),
        ["o1"] = (15.00, 60.00),
        ["o1-mini"] = (3.00, 12.00),
        ["o3-mini"] = (1.10, 4.40),
        ["claude-sonnet-4"] = (3.00, 15.00),
        ["claude-haiku-3.5"] = (0.80, 4.00),
        ["claude-opus-4"] = (15.00, 75.00),
        ["gemini-2.0-flash"] = (0.10, 0.40),
        ["gemini-1.5-pro"] = (1.25, 5.00),
        ["deepseek-v3"] = (0.27, 1.10),
        ["deepseek-r1"] = (0.55, 2.19),
    };

    static async Task<int> Main(string[] args)
    {
        using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                var request = JsonSerializer.Deserialize<ExtensionRequest>(line);
                if (request == null) continue;

                var cellValue = request.Value?.Trim() ?? "";
                var result = await HandleCommand(cellValue);
                var response = new ExtensionResponse
                {
                    Id = request.Id,
                    Result = result
                };
                Console.WriteLine(JsonSerializer.Serialize(response));
                Console.Out.Flush();
            }
            catch (Exception ex)
            {
                var errorResponse = new ExtensionResponse { Id = "", Result = $"Error: {ex.Message}" };
                Console.WriteLine(JsonSerializer.Serialize(errorResponse));
                Console.Out.Flush();
            }
        }

        return 0;
    }

    static async Task<string> HandleCommand(string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var subcommand = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";

        return subcommand switch
        {
            "" or "summary" => await GetSummary(),
            "openai" => await GetOpenAiUsage(),
            "anthropic" => await GetAnthropicUsage(),
            "models" or "pricing" => GetModelPricing(),
            "calc" or "estimate" => EstimateCost(parts.Skip(1).ToArray()),
            "budget" => GetBudgetStatus(),
            "compare" => CompareProviders(parts.Skip(1).ToArray()),
            "log" => LogSpend(parts.Skip(1).ToArray()),
            "history" => GetSpendHistory(),
            _ => $"Unknown: {subcommand}. Try: ai: | ai: openai | ai: anthropic | ai: models | ai: calc <tokens> <model> | ai: budget | ai: compare | ai: log <amount> <note> | ai: history"
        };
    }

    static async Task<string> GetSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("── AI Cost Tracker ──");

        var hasOpenAi = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENAI_API_KEY"));
        var hasAnthropic = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"));

        if (!hasOpenAi && !hasAnthropic)
        {
            sb.AppendLine("⚠ No API keys configured");
            sb.AppendLine("Set OPENAI_API_KEY and/or ANTHROPIC_API_KEY");
            sb.AppendLine();
            sb.AppendLine("Available without keys:");
            sb.AppendLine("  ai: models   — pricing table");
            sb.AppendLine("  ai: calc     — cost estimator");
            sb.AppendLine("  ai: budget   — budget tracker");
            return sb.ToString().TrimEnd();
        }

        if (hasOpenAi)
        {
            sb.AppendLine("── OpenAI ──");
            sb.AppendLine(await GetOpenAiUsageBrief());
        }

        if (hasAnthropic)
        {
            sb.AppendLine("── Anthropic ──");
            sb.AppendLine(await GetAnthropicUsageBrief());
        }

        // Budget section
        var budget = Environment.GetEnvironmentVariable("AI_BUDGET");
        if (!string.IsNullOrEmpty(budget) && double.TryParse(budget, CultureInfo.InvariantCulture, out var budgetAmt))
        {
            var spent = GetMonthlySpend();
            var pct = budgetAmt > 0 ? spent / budgetAmt * 100 : 0;
            var bar = RenderBar(pct, 20);
            sb.AppendLine();
            sb.AppendLine($"Budget: ${spent:F2} / ${budgetAmt:F2} {bar} {pct:F0}%");
        }

        return sb.ToString().TrimEnd();
    }

    static async Task<string> GetOpenAiUsage()
    {
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrEmpty(apiKey))
            return "⚠ OPENAI_API_KEY not set. Export it to see usage.";

        var sb = new StringBuilder();
        sb.AppendLine("── OpenAI Usage ──");

        try
        {
            // Query organization usage for today
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var url = $"https://api.openai.com/v1/usage?date={today}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Authorization", $"Bearer {apiKey}");

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                if (status == 401) return "⚠ Invalid OPENAI_API_KEY";
                if (status == 429) return "⚠ Rate limited — try again in a moment";
                sb.AppendLine($"API returned {status}. Usage endpoint may require org-level key.");
                sb.AppendLine("Try: ai: calc <tokens> <model> for cost estimates");
                return sb.ToString().TrimEnd();
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            long totalTokens = 0;
            double totalCost = 0;
            var modelBreakdown = new Dictionary<string, (long tokens, double cost)>();

            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in data.EnumerateArray())
                {
                    var model = entry.TryGetProperty("snapshot_id", out var m) ? m.GetString() ?? "unknown" : "unknown";
                    var promptTokens = entry.TryGetProperty("n_context_tokens_total", out var p) ? p.GetInt64() : 0;
                    var completionTokens = entry.TryGetProperty("n_generated_tokens_total", out var c) ? c.GetInt64() : 0;
                    var tokens = promptTokens + completionTokens;

                    var pricing = GetPricingForModel(model);
                    var cost = (promptTokens * pricing.Input + completionTokens * pricing.Output) / 1_000_000.0;

                    totalTokens += tokens;
                    totalCost += cost;

                    var key = NormalizeModelName(model);
                    if (modelBreakdown.ContainsKey(key))
                        modelBreakdown[key] = (modelBreakdown[key].tokens + tokens, modelBreakdown[key].cost + cost);
                    else
                        modelBreakdown[key] = (tokens, cost);
                }
            }

            sb.AppendLine($"Date: {today}");
            sb.AppendLine($"Total: {FormatTokens(totalTokens)} tokens ≈ ${totalCost:F4}");
            sb.AppendLine();

            if (modelBreakdown.Count > 0)
            {
                sb.AppendLine("MODEL | TOKENS | COST");
                sb.AppendLine("──────┼────────┼─────");
                foreach (var (model, (tokens, cost)) in modelBreakdown.OrderByDescending(x => x.Value.cost))
                {
                    sb.AppendLine($"{model,-16} | {FormatTokens(tokens),-10} | ${cost:F4}");
                }
            }
            else
            {
                sb.AppendLine("No usage today.");
            }
        }
        catch (TaskCanceledException)
        {
            sb.AppendLine("⚠ Request timed out");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"⚠ {ex.Message}");
        }

        return sb.ToString().TrimEnd();
    }

    static async Task<string> GetOpenAiUsageBrief()
    {
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrEmpty(apiKey)) return "  Key: not set";

        try
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var url = $"https://api.openai.com/v1/usage?date={today}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Authorization", $"Bearer {apiKey}");
            using var response = await Http.SendAsync(request);

            if (!response.IsSuccessStatusCode)
                return $"  Status: {(int)response.StatusCode} (use org key for usage)";

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            long tokens = 0;
            double cost = 0;
            if (doc.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var e in data.EnumerateArray())
                {
                    var prompt = e.TryGetProperty("n_context_tokens_total", out var p) ? p.GetInt64() : 0;
                    var completion = e.TryGetProperty("n_generated_tokens_total", out var c) ? c.GetInt64() : 0;
                    tokens += prompt + completion;
                    var model = e.TryGetProperty("snapshot_id", out var m) ? m.GetString() ?? "" : "";
                    var pricing = GetPricingForModel(model);
                    cost += (prompt * pricing.Input + completion * pricing.Output) / 1_000_000.0;
                }
            }
            return $"  Today: {FormatTokens(tokens)} tokens ≈ ${cost:F3}";
        }
        catch
        {
            return "  ⚠ Could not fetch usage";
        }
    }

    static async Task<string> GetAnthropicUsage()
    {
        var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (string.IsNullOrEmpty(apiKey))
            return "⚠ ANTHROPIC_API_KEY not set. Export it to see usage.";

        var sb = new StringBuilder();
        sb.AppendLine("── Anthropic Usage ──");

        try
        {
            // Anthropic doesn't have a public usage API yet — check billing page
            // For now, show what we can: key status + spend log
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/messages");
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");

            // We just test that the key is valid (will get 400 for missing body, 401 for bad key)
            using var response = await Http.SendAsync(request);
            var status = (int)response.StatusCode;

            if (status == 401)
            {
                sb.AppendLine("⚠ Invalid API key");
                return sb.ToString().TrimEnd();
            }

            sb.AppendLine("Key: ✓ valid");
            sb.AppendLine();
            sb.AppendLine("Note: Anthropic doesn't expose a usage API.");
            sb.AppendLine("Use 'ai: log <amount> anthropic <note>' to track manually,");
            sb.AppendLine("or check console.anthropic.com for live usage.");
            sb.AppendLine();

            // Show spend from local log
            var logEntries = GetSpendLogEntries("anthropic");
            if (logEntries.Count > 0)
            {
                var monthTotal = logEntries.Where(e => e.Date.Month == DateTime.Now.Month && e.Date.Year == DateTime.Now.Year).Sum(e => e.Amount);
                sb.AppendLine($"Logged this month: ${monthTotal:F2}");
            }
        }
        catch (TaskCanceledException)
        {
            sb.AppendLine("⚠ Request timed out");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"⚠ {ex.Message}");
        }

        return sb.ToString().TrimEnd();
    }

    static async Task<string> GetAnthropicUsageBrief()
    {
        var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (string.IsNullOrEmpty(apiKey)) return "  Key: not set";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/messages");
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");
            using var response = await Http.SendAsync(request);
            var status = (int)response.StatusCode;
            if (status == 401) return "  Key: ✗ invalid";

            var logEntries = GetSpendLogEntries("anthropic");
            var monthTotal = logEntries.Where(e => e.Date.Month == DateTime.Now.Month && e.Date.Year == DateTime.Now.Year).Sum(e => e.Amount);
            return monthTotal > 0 ? $"  Key: ✓  Logged this month: ${monthTotal:F2}" : "  Key: ✓  (use 'ai: log' to track spend)";
        }
        catch
        {
            return "  ⚠ Could not verify key";
        }
    }

    static string GetModelPricing()
    {
        var sb = new StringBuilder();
        sb.AppendLine("── AI Model Pricing (per 1M tokens, USD) ──");
        sb.AppendLine("MODEL            | INPUT   | OUTPUT  | 1K in+out");
        sb.AppendLine("─────────────────┼─────────┼─────────┼──────────");

        foreach (var (model, (input, output)) in ModelPricing.OrderBy(x => x.Value.Input))
        {
            var perK = (input + output) / 1000.0; // cost per 1K tokens (500 in + 500 out)
            sb.AppendLine($"{model,-16} | ${input,-6:F2} | ${output,-6:F2} | ${perK:F4}");
        }

        sb.AppendLine();
        sb.AppendLine("Tip: ai: calc 10000 gpt-4o → estimate for 10K tokens");
        return sb.ToString().TrimEnd();
    }

    static string EstimateCost(string[] args)
    {
        if (args.Length < 1)
            return "Usage: ai: calc <tokens> [model]\nExample: ai: calc 100000 claude-sonnet-4";

        if (!long.TryParse(args[0].Replace(",", "").Replace("k", "000").Replace("K", "000").Replace("M", "000000").Replace("m", "000000"), out var tokens))
            return $"Invalid token count: {args[0]}. Use numbers like 1000, 10k, 1M.";

        var model = args.Length > 1 ? args[1].ToLowerInvariant() : "gpt-4o";

        // Fuzzy match model name
        var matchedModel = ModelPricing.Keys.FirstOrDefault(k => k.Contains(model)) ?? model;

        if (!ModelPricing.TryGetValue(matchedModel, out var pricing))
        {
            var available = string.Join(", ", ModelPricing.Keys.Take(5));
            return $"Unknown model: {model}. Known: {available}...";
        }

        // Assume 50/50 input/output split unless specified
        var inputTokens = tokens / 2;
        var outputTokens = tokens / 2;
        var cost = (inputTokens * pricing.Input + outputTokens * pricing.Output) / 1_000_000.0;

        var sb = new StringBuilder();
        sb.AppendLine($"── Cost Estimate: {matchedModel} ──");
        sb.AppendLine($"Tokens: {FormatTokens(tokens)} (assuming 50/50 in/out)");
        sb.AppendLine($"Input:  {FormatTokens(inputTokens)} × ${pricing.Input}/1M = ${inputTokens * pricing.Input / 1_000_000:F4}");
        sb.AppendLine($"Output: {FormatTokens(outputTokens)} × ${pricing.Output}/1M = ${outputTokens * pricing.Output / 1_000_000:F4}");
        sb.AppendLine($"Total:  ${cost:F4}");
        sb.AppendLine();

        // Context: how many requests at different sizes
        sb.AppendLine("At this rate:");
        sb.AppendLine($"  100 requests/day × 30 days = ${cost * 3000 / tokens:F2}/month");
        sb.AppendLine($"  1000 requests/day × 30 days = ${cost * 30000 / tokens:F2}/month");

        return sb.ToString().TrimEnd();
    }

    static string GetBudgetStatus()
    {
        var budgetStr = Environment.GetEnvironmentVariable("AI_BUDGET");
        if (string.IsNullOrEmpty(budgetStr))
            return "⚠ Set AI_BUDGET env var (e.g., AI_BUDGET=50.00) to track spending against a monthly budget.";

        if (!double.TryParse(budgetStr, CultureInfo.InvariantCulture, out var budget))
            return $"⚠ Invalid AI_BUDGET value: {budgetStr}. Use a number like 50.00.";

        var spent = GetMonthlySpend();
        var remaining = budget - spent;
        var pct = budget > 0 ? spent / budget * 100 : 0;
        var daysLeft = DateTime.DaysInMonth(DateTime.Now.Year, DateTime.Now.Month) - DateTime.Now.Day;
        var dailyBudget = daysLeft > 0 ? remaining / daysLeft : 0;

        var sb = new StringBuilder();
        sb.AppendLine("── Monthly AI Budget ──");
        sb.AppendLine($"Budget:    ${budget:F2}");
        sb.AppendLine($"Spent:     ${spent:F2}");
        sb.AppendLine($"Remaining: ${remaining:F2}");
        sb.AppendLine($"Progress:  {RenderBar(pct, 25)} {pct:F0}%");
        sb.AppendLine();
        sb.AppendLine($"Days left: {daysLeft}");
        sb.AppendLine($"Daily allowance: ${dailyBudget:F2}/day");

        if (pct > 90)
            sb.AppendLine("⚠ WARNING: Over 90% of budget used!");
        else if (pct > 75)
            sb.AppendLine("⚡ Heads up: 75%+ of budget used.");

        return sb.ToString().TrimEnd();
    }

    static string CompareProviders(string[] args)
    {
        var tokens = 100_000L; // default 100K
        if (args.Length > 0 && long.TryParse(args[0].Replace(",", "").Replace("k", "000").Replace("K", "000"), out var t))
            tokens = t;

        var sb = new StringBuilder();
        sb.AppendLine($"── Provider Comparison ({FormatTokens(tokens)} tokens, 50/50 split) ──");
        sb.AppendLine("MODEL            | COST     | $/1K req");
        sb.AppendLine("─────────────────┼──────────┼─────────");

        var inputTokens = tokens / 2;
        var outputTokens = tokens / 2;

        foreach (var (model, (input, output)) in ModelPricing.OrderBy(x =>
            (x.Value.Input * inputTokens + x.Value.Output * outputTokens) / 1_000_000.0))
        {
            var cost = (inputTokens * input + outputTokens * output) / 1_000_000.0;
            var per1K = cost * 1000;
            sb.AppendLine($"{model,-16} | ${cost:F4} | ${per1K:F2}");
        }

        return sb.ToString().TrimEnd();
    }

    static string LogSpend(string[] args)
    {
        if (args.Length < 1)
            return "Usage: ai: log <amount> [provider] [note]\nExample: ai: log 2.50 openai batch-job";

        if (!double.TryParse(args[0], CultureInfo.InvariantCulture, out var amount))
            return $"Invalid amount: {args[0]}. Use a number like 2.50.";

        var provider = args.Length > 1 ? args[1] : "unknown";
        var note = args.Length > 2 ? string.Join(" ", args.Skip(2)) : "";

        var logPath = GetSpendLogPath();
        var entry = $"{DateTime.Now:yyyy-MM-dd HH:mm},{amount:F4},{provider},{note}";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, entry + Environment.NewLine);
            var monthTotal = GetMonthlySpend();
            return $"✓ Logged ${amount:F2} ({provider}). Month total: ${monthTotal:F2}";
        }
        catch (Exception ex)
        {
            return $"⚠ Could not write log: {ex.Message}";
        }
    }

    static string GetSpendHistory()
    {
        var entries = GetSpendLogEntries(null);
        if (entries.Count == 0)
            return "No spend logged yet. Use: ai: log <amount> [provider] [note]";

        var sb = new StringBuilder();
        sb.AppendLine("── Spend History (last 20) ──");
        sb.AppendLine("DATE       | AMOUNT | PROVIDER | NOTE");
        sb.AppendLine("───────────┼────────┼──────────┼─────");

        foreach (var entry in entries.OrderByDescending(e => e.Date).Take(20))
        {
            sb.AppendLine($"{entry.Date:yyyy-MM-dd} | ${entry.Amount:F2} | {entry.Provider,-8} | {entry.Note}");
        }

        var monthTotal = entries.Where(e => e.Date.Month == DateTime.Now.Month && e.Date.Year == DateTime.Now.Year).Sum(e => e.Amount);
        sb.AppendLine($"\nThis month: ${monthTotal:F2}");

        return sb.ToString().TrimEnd();
    }

    // --- Helpers ---

    static (double Input, double Output) GetPricingForModel(string model)
    {
        var normalized = NormalizeModelName(model);
        if (ModelPricing.TryGetValue(normalized, out var p)) return p;

        // Fuzzy match
        var match = ModelPricing.Keys.FirstOrDefault(k => normalized.Contains(k) || k.Contains(normalized));
        return match != null ? ModelPricing[match] : (5.0, 15.0); // default mid-range estimate
    }

    static string NormalizeModelName(string model)
    {
        model = model.ToLowerInvariant();
        // Strip date suffixes like -2024-01-25
        var dashIdx = model.LastIndexOf("-20");
        if (dashIdx > 0 && model.Length > dashIdx + 4)
            model = model[..dashIdx];
        return model;
    }

    static string GetSpendLogPath()
    {
        var custom = Environment.GetEnvironmentVariable("AI_SPEND_LOG");
        if (!string.IsNullOrEmpty(custom)) return custom;

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "QuickSheet", "ai-spend.csv");
    }

    static double GetMonthlySpend()
    {
        return GetSpendLogEntries(null)
            .Where(e => e.Date.Month == DateTime.Now.Month && e.Date.Year == DateTime.Now.Year)
            .Sum(e => e.Amount);
    }

    static List<SpendEntry> GetSpendLogEntries(string? providerFilter)
    {
        var logPath = GetSpendLogPath();
        var entries = new List<SpendEntry>();

        if (!File.Exists(logPath)) return entries;

        try
        {
            foreach (var line in File.ReadAllLines(logPath))
            {
                var parts = line.Split(',', 4);
                if (parts.Length < 3) continue;
                if (!DateTime.TryParse(parts[0].Trim(), out var date)) continue;
                if (!double.TryParse(parts[1].Trim(), CultureInfo.InvariantCulture, out var amount)) continue;
                var provider = parts[2].Trim();
                var note = parts.Length > 3 ? parts[3].Trim() : "";

                if (providerFilter != null && !provider.Equals(providerFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                entries.Add(new SpendEntry { Date = date, Amount = amount, Provider = provider, Note = note });
            }
        }
        catch { }

        return entries;
    }

    static string FormatTokens(long tokens)
    {
        if (tokens >= 1_000_000) return $"{tokens / 1_000_000.0:F1}M";
        if (tokens >= 1_000) return $"{tokens / 1_000.0:F1}K";
        return tokens.ToString();
    }

    static string RenderBar(double percent, int width)
    {
        percent = Math.Clamp(percent, 0, 100);
        var filled = (int)(percent / 100.0 * width);
        return "[" + new string('█', filled) + new string('░', width - filled) + "]";
    }
}

record SpendEntry
{
    public DateTime Date { get; init; }
    public double Amount { get; init; }
    public string Provider { get; init; } = "";
    public string Note { get; init; } = "";
}

// --- JSON models ---

class ExtensionRequest
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("value")] public string? Value { get; set; }
}

class ExtensionResponse
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("result")] public string? Result { get; set; }
}
