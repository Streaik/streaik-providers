## Architectural principles

- Prefer native provider contracts, capabilities and endpoints wherever possible.
- Clients should deliver native provider configurations. Providers should support raw passthrough wherever possible.
- Support stateless interaction with agentic platforms through synthetic tool calls, session references and provider metadata wherever necessary.
- Default to inline media output (Base64 where applicable), downloading provider-hosted output URLs when necessary, unless explicitly requested otherwise by the client and within the applicable protocol contracts.
- No need to support legacy or deprecated models. Remove them from model listing if necessary.
- Use the ai_input_required synthetic provider-executed tool call with MCP elicitation format only when the native agentic API explicitly requires structured user input to continue. Never synthesize input requirements within the gateway.