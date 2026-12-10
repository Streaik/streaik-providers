# Browser Use Cloud V4

Register with `AddBrowserUse()`. Use `browseruse/agent` for the project's default model, or a qualified V4 model ID such as `browseruse/bu-4.0`. The named API client authenticates to Browser Use with `X-Browser-Use-API-Key` from Streaik's credential resolver. With gateway header auth, supply the key as `X-BrowserUse-Key`. With configured credentials, set `Providers:BrowserUse:ApiKey` via the host's secret configuration rather than checking it into settings.

## Native options

For Vercel Chat use `providerMetadata.browseruse`. For Responses, Messages, and Chat Completions, send `providerOptions.browseruse`, a `browseruse` object, `providerMetadata.browseruse`, or native extension properties. JSON values and field names inside the options are preserved, including explicit nulls, unknown fields, and empty objects; the [V4 API](https://docs.browser-use.com/cloud/api-v4/runs/create-run.md) validates them. For example:

```json
{
  "model": "browseruse/bu-4.0",
  "input": "Summarize the public report",
  "providerOptions": {
    "browseruse": {
      "modelParams": {},
      "browserSettings": { "record": false },
      "maxCostUsd": "0.30",
      "outputSchema": {
        "type": "object",
        "properties": { "summary": { "type": "string" } },
        "required": ["summary"]
      }
    }
  }
}
```

The routed model and latest user turn determine the native `model` and `task`. Streaik does not forward credential headers from the options, accepts `sessionId` only from a verified session receipt, and merges upload IDs when staging inline files. Browser Use executes its own tools; client tool definitions and OpenAI `previous_response_id` are not supported. Use per-user Browser Use credentials or appropriately scoped upstream keys when exposing raw native resource options (for example, workspace and browser profile IDs) to untrusted callers. The gateway does not reimplement Browser Use's resource permissions.

## Session replay

For continuation, use `AddStreaikReferences()` in the gateway and keep the complete `browseruse_session` provider-executed tool result in the client transcript. Send it back along with the new user turn. In Responses this is a completed `mcp_call`; in Vercel Chat it is an assistant dynamic tool result with `providerExecuted: true`. Messages uses `mcp_tool_use` and `mcp_tool_result`. Chat Completions exposes text and metadata but not a hosted session tool result; use one of the other protocols for replay.

The receipt is tied to the caller and provider key, and any gateway instance with the same data-protection application name and key ring can validate it. It is not a gateway-stored session: only Browser Use retains the conversation and workspace. A follow-up creates a new run for the verified session without resending old turns. Browsers remain open for Browser Use's `keepAlive` window (default 120 seconds, billed by Browser Use); the session can continue later even if the browser has stopped. Streaik does not provision standalone CDP browsers. When waiting is interrupted after the run starts, Streaik attempts to cancel that run.

## Files and usage

- Inline base64 attachments from the latest user turn are staged via workspace uploads. The storage PUT uses a separate client without Browser Use credentials. You can also supply established `attachedFileIds` in native options. Streaik does not fetch remote input URLs.
- Generated workspace files and browser downloads modified during the run appear in provider metadata and as existing file parts in Vercel Chat. Browser IDs come from [documented run events](https://docs.browser-use.com/cloud/agent/observability.md), not agent session IDs. Images, including screenshots saved by the agent as files, use the same path. The adapter does not take screenshots itself. Files may be absent when scopes or retention settings prevent artifact listing.
- Artifact URLs are upstream presigned links, not permanent gateway URLs: workspace URLs expire after 60 seconds and browser download URLs after 15 minutes. Download the files promptly.
- Usage and cost come from the terminal run summary. Reported cost is for the run's model and search charges, not the session's cumulative browser and proxy charges. Native result metadata is returned after filtering credentials and sensitive control values.
