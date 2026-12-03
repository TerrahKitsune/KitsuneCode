# Session export format

`kc export <session-id> [--out file.json]` (and `/export` in the full-screen view) writes one session as JSON.
The format is KitsuneCode's own, provider-neutral, and shaped like opencode's export: messages, each with `info`
and typed `parts`. `formatVersion` changes whenever a field changes meaning or goes away. It never contains secrets:
provider settings are not exported, and agent configs hold secret references at most.

Times are UTC ISO 8601 with milliseconds. Fields whose value is unknown are `null`.

```jsonc
{
  "formatVersion": 1,
  "session": {
    "id": "ses_…",
    "folder": "C:\\work\\project",          // the session's working folder
    "title": "first line of the first prompt",
    "createdAt": "…", "startedAt": "…",      // startedAt: the first message
    "endedAt": "…",                          // the last message's completion
    "lastAgent": "build", "lastModel": "local"
  },
  "agents": {                                // every agent configuration the session used, by snapshot hash
    "3f2a…": { "name": "build", "config": { /* the agent file as used, with systemPrompt resolved */ } }
  },
  "messages": [
    {
      "info": {
        "id": "…", "seq": 1,
        "role": "user | assistant",
        "agent": "3f2a…", "agentName": "build",          // the snapshot in effect
        "model": { "name": "local", "provider": "llama", "id": "local" },
        "createdAt": "…", "completedAt": "…",
        "state": "complete | incomplete | interrupted | streaming",
        "synthetic": false,                               // written by KitsuneCode, e.g. a Stop hook's continue
        "subagentId": null,                               // set on a sub-agent run's messages (see subagentMessages)
        "finish": "stop | tool_calls | length",           // assistant messages; null while one is still streaming
        "error": null,                                    // why a reply is incomplete or interrupted
        "usage": {                                        // the model call that produced this message
          "prompt": 0, "cached": 0, "output": 0, "reasoning": null, "cacheWrite": null,
          "finish": "stop", "durationMs": 0, "timeToFirstTokenMs": 0,
          "timings": { /* llama.cpp's timings object, when present */ }
        }
      },
      "parts": [
        { "type": "text", "text": "…" },
        { "type": "reasoning", "text": "…", "signature": null, "redacted": null },
        { "type": "tool", "callId": "…", "tool": "read", "input": { }, "rawInput": null, "output": "…",
          "status": "ok | error | denied | running", "startedAt": "…", "durationMs": 12,   // running: it never finished (the session ended mid-call)
          "hookChanged": false, "truncated": false, "pruned": false, "fullOutputPath": null,   // pruned: an old database's output replaced by a stub
          "images": [ { "path": "…\images\<callId>-1.png", "mimeType": "image/png", "width": 240, "height": 160, "bytes": 4120 } ] },
        { "type": "image", "path": "…\images\<name>.png", "mimeType": "image/png", "width": 240, "height": 160, "bytes": 4120 },   // an image the user attached
        { "type": "compaction", "trigger": "auto | manual | overflow", "summary": "…", "keepFromSeq": 7, "promptSeq": null }
      ]
    }
  ],
  "subagentMessages": [ /* messages of the session's sub-agent runs, in time order, the same shape as "messages" */ ],
  "auxiliaryCalls": [                        // model calls that belong to no message: the title call, a summary request that failed
    { "purpose": "title | compaction", "model": "llama/local", "provider": "llama", "prompt": 0, "cached": 0, "output": 0,
      "reasoning": null, "finish": "stop", "durationMs": 0, "createdAt": "…" }
  ]
}
```

- Every model call is one assistant message with its `usage`; a retry after a dropped stream leaves the partial
  reply as its own `incomplete` message.
- A compaction is a synthetic assistant message holding a `compaction` part (and the summary call's reasoning and
  usage, whose purpose is `compaction`). From then on the model saw the system prompt, the summary and the messages from
  `keepFromSeq` on, and, when `promptSeq` is set, the prompt of the turn that was running, which is kept whole.
  Nothing before it is removed from the export.
- Tool calls keep their place even after an agent switch to an agent without that tool. Reasoning is stored for
  every model; which of it was sent back depends on the model's `preserveReasoning` and is not repeated here.
- `messages` is the session's own conversation. The `subagent` tool's runs are in `subagentMessages`, each message marked
  with `info.subagentId`: the tool call's id (`callId` of the `subagent` call in `messages`), plus `#<task number>` when the
  call ran several tasks. Their usage rows have purpose `subagent`. `kc read --subagents` has the same field, as `subagentId` on its events (absent
  without `--subagents`).
