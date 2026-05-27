# quicksheet-ai-costs

**QuickSheet extension** — Track AI API costs on your desktop wallpaper. Monitor token usage, estimate costs, and stay within budget across OpenAI, Anthropic, Google, and DeepSeek.

> Part of the [QuickSheet](https://github.com/cemheren/QuickSheet) ecosystem — a zero-dependency .NET spreadsheet that runs as your desktop wallpaper.

## Why?

AI API costs creep up fast. This extension puts live cost tracking where you'll always see it — right on your desktop. Know instantly if you're burning through your budget.

## Features

| Command | What it does |
|---------|-------------|
| `ai:` | Summary — all providers at a glance |
| `ai: openai` | Today's OpenAI token usage + cost breakdown by model |
| `ai: anthropic` | Anthropic key status + logged spend |
| `ai: models` | Pricing table for 15 popular models (GPT-4o, Claude, Gemini, DeepSeek) |
| `ai: calc 100k gpt-4o` | Estimate cost for N tokens on any model |
| `ai: budget` | Monthly budget tracker with progress bar + daily allowance |
| `ai: compare` | Side-by-side cost comparison across all providers |
| `ai: log 2.50 openai batch` | Log a spend entry (for manual tracking) |
| `ai: history` | View last 20 logged entries + month total |

## Install

```bash
ext: github:cemheren/quicksheet-ai-costs
```

Or clone and build manually:

```bash
git clone https://github.com/cemheren/quicksheet-ai-costs.git
cd quicksheet-ai-costs
dotnet build
```

## Configuration

Set environment variables for the providers you use:

```bash
# Required for live usage data
export OPENAI_API_KEY="sk-..."
export ANTHROPIC_API_KEY="sk-ant-..."

# Optional
export AI_BUDGET="50.00"          # Monthly budget in USD
export AI_SPEND_LOG="~/ai-spend.csv"  # Custom log path
```

## Example cells

```
┌──────────────────────────────────────────────────────────────┐
│ ai:              │ ai: budget       │ ai: calc 1M claude-sonnet-4 │
│ ai: openai       │ ai: models       │ ai: compare 50k        │
│ ai: history      │ ai: log 5 openai │                         │
└──────────────────────────────────────────────────────────────┘
```

## Model pricing (built-in, May 2026)

| Model | Input/1M | Output/1M |
|-------|----------|-----------|
| deepseek-v3 | $0.27 | $1.10 |
| gemini-2.0-flash | $0.10 | $0.40 |
| gpt-4o-mini | $0.15 | $0.60 |
| gpt-4o | $2.50 | $10.00 |
| claude-sonnet-4 | $3.00 | $15.00 |
| claude-opus-4 | $15.00 | $75.00 |
| o1 | $15.00 | $60.00 |

## How it works

- **OpenAI**: Calls the `/v1/usage` endpoint (requires org-level API key)
- **Anthropic**: Validates key; spend tracking via local CSV log (no public usage API yet)
- **Budget**: Reads `AI_BUDGET` env var, sums entries from `AI_SPEND_LOG` for the current month
- **Pricing**: Built-in table updated periodically; cost estimates use 50/50 input/output split by default

## Requirements

- .NET 9.0 SDK
- Zero NuGet dependencies
- Works on Linux and Windows

## License

MIT
