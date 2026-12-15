# Providers and models

A provider is one file in `providers\`. The file's name is the provider's name, and a model's name is always
`provider/key`, for example `hosted/fast`. Two providers may use the same key.

You can manage providers in the window with `/providers` (add, remove, import from an opencode config, enable and
disable models), or write the files yourself. `kc providers` lists what is configured, and
`kc models enable|disable <provider/key>` turns a model on or off.

## The connection

| Key | Meaning |
|---|---|
| `type` | `openai`, `anthropic`, `single` or `deepseek` |
| `baseUrl` | The address of the API, starting with `http://` or `https://` |
| `apiKey` | A [secret reference](configuration.md#secrets) |
| `cacheLifetime` | `anthropic` only: `5m` (the default) or `1h` |

### `openai`

Any endpoint that speaks the OpenAI chat format. `baseUrl` is required and is used as written, so include `/v1`
when the API has it.

```json providers/hosted.json
{
  "connection": {
    "type": "openai",
    "baseUrl": "https://api.example.com/v1",
    "apiKey": "{file:%USERPROFILE%/.config/kitsunecode/providers/hosted.key}"
  },
  "models": {
    "fast": {
      "id": "example-fast-1",
      "contextWindow": 200000,
      "maxOutputTokens": 32000,
      "vision": true,
      "reasoningLevels": ["low", "medium", "high"],
      "reasoningEffort": "medium"
    },
    "old": { "id": "example-old-1", "disabled": true }
  }
}
```

### `anthropic`

An endpoint that speaks the Anthropic messages format. Without `baseUrl` it is `https://api.anthropic.com/v1`. An
address that is only a host gets `/v1` added; one with a path of its own is used as written.

```json providers/claude.json
{
  "connection": {
    "type": "anthropic",
    "apiKey": "{env:ANTHROPIC_API_KEY}",
    "cacheLifetime": "1h"
  },
  "models": {
    "opus": {
      "id": "claude-opus-5-5",
      "contextWindow": 200000,
      "maxOutputTokens": 32000,
      "reasoningLevels": ["low", "medium", "high", "xhigh", "max"],
      "reasoningEffort": "high"
    }
  }
}
```

`kc` marks the tools, the system prompt and the latest message for the prompt cache on every request.
`cacheLifetime: "1h"` keeps the cache for an hour, not five minutes: writing to it costs 2 times the input price
where the default costs 1.25, and it survives a pause of up to an hour. Set it only for an endpoint known to accept
it. The status bar shows the share of the last request that came from the cache.

Anthropic ties a model's thinking to the tools and conversation it was made in. When an MCP server's tools change
during a turn, a model with named `reasoningLevels` carries on without its thinking from before the change, rather
than the request being refused. An endpoint of your own in front of Anthropic must pass on the
`thinking-binding-controls-2026-08-01` beta header for this.

### `single`

One server that serves one model, such as a llama.cpp server. The file has no `models`: `kc` asks the server what
it has loaded.

```json providers/local.json
{
  "connection": {
    "type": "single",
    "baseUrl": "http://127.0.0.1:8080/v1",
    "apiKey": "{env:LOCAL_API_KEY}"
  }
}
```

- The model's name is `local/<loaded model>`, taken from the first model the server lists. While the server does
  not answer it is `local/(offline)`, shown in red, and a turn fails before anything is sent.
- Any `local/<anything>` name stands for the loaded model, so a name saved before you swapped models keeps working.
- The context window, vision and reasoning levels come from the server (llama.cpp's `/props`). Nothing about the
  model is written to the file.
- `kc` asks again at the start of every turn. After a swap it says so, and warns when the conversation is larger
  than the new context window or holds images the new model does not take.

A server that serves several models (llama.cpp in router mode) is an `openai` provider with a `models` table.

### `deepseek`

DeepSeek's API. The address is fixed, so the file has only the key and the models; a `baseUrl` is an error.

```json providers/deepseek.json
{
  "connection": {
    "type": "deepseek",
    "apiKey": "{env:DEEPSEEK_API_KEY}"
  },
  "models": {
    "flash": { "id": "deepseek-flash", "contextWindow": 1048576, "maxOutputTokens": 393216 }
  }
}
```

While a `deepseek` model is in use, the status bar shows the account's balance, in red when the balance is too low
for calls. `kc providers` shows it too.

## Models

Each entry under `models` is one model. The key is the short name you choose; only `id` is required.

| Key | Default | Meaning |
|---|---|---|
| `id` | Required | The model id sent to the API |
| `name` | | The model's own name, told to the model in its system prompt |
| `contextWindow` | Asked or unknown | Tokens of context. Without it `kc` asks a llama.cpp server, and otherwise treats it as unknown |
| `maxOutputTokens` | `32768` | The output limit sent with each request |
| `vision` | Detected | Whether the model takes images. Without it: a llama.cpp server says, Anthropic models do, others do not |
| `reasoningLevels` | | The reasoning levels the model allows, lowest first. A list of names, or for older Anthropic models an object of level to thinking budget, such as `{ "low": 2048, "high": 16000 }` |
| `reasoningEffort` | | The default level. It must be one of `reasoningLevels` |
| `preserveReasoning` | `currentTurn` | Which earlier reasoning is sent back: `none`, `currentTurn` or `all`. Ignored for `anthropic` |
| `thinkTags` | `false` | Treat `<think>…</think>` in the answer as reasoning |
| `compactAt` | From `config.json` | This model's own compaction threshold |
| `disabled` | `false` | Keep the entry but leave the model out of every list |

When you add a model through `/providers`, `kc` fills in what the provider's model list reports and asks only for
the rest.

A model that is missing or disabled falls back to the default model, with a notice, wherever it is named: an
agent's `model`, `--model`, a resumed session. The default model itself must be available.
