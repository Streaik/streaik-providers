## Architectural principles

- Prefer native provider contracts, capabilities and endpoints wherever possible.
- Clients should deliver native provider configurations. Providers should support raw passthrough wherever possible.
- Support stateless interaction with agentic platforms through synthetic tool calls, session references and provider metadata wherever necessary.
- Default to inline media output (Base64 where applicable), downloading provider-hosted output URLs when necessary, unless explicitly requested otherwise by the client and within the applicable protocol contracts.
- No need to support legacy or deprecated models. Remove them from model listing if necessary.
- Use the ai_input_required synthetic provider-executed tool call with MCP elicitation format only when the native agentic API explicitly requires structured user input to continue. Never synthesize input requirements within the gateway.
- Never implicitly add, enable, modify or remove client-configured tools, capabilities or execution modes. Perform necessary provider-specific request normalization internally. Reuse existing synthetic provider-executed tool calls and provider metadata for returning state, references and operation results required for stateless continuation. Never introduce alternative transport or replay mechanisms without explicit approval.
- Do not update the readme except for the provider support matrix.
- Public model tags are limited to `realtime`, `agent`, `voice`, `video`, `steering`, and informational `translate`; list each supported model type as a separate entry under the same ID, and let the gateway or provider reject unsupported uploads, streaming, or tools instead of gating them on tags.