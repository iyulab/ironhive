# Changelog

All notable changes to IronHive are documented here. Pre-1.0 (0.x): breaking
changes are expected and used freely for structural correctness.

## Unreleased

### Fixed
- The first example of the setup guide and of the agent skill compiles as pasted: it lacked `using IronHive.Abstractions;`, the namespace of every `Add…Providers` method.

### Dependencies
- Re-pinned `Anthropic` 13.21.0 -> 13.25.0, `Google.GenAI` 2.2.0 -> 2.7.0, `ModelContextProtocol` 2.4.1 -> 2.5.0, `Markdig` 1.6.0 -> 1.8.0, `Tomlyn` 2.11.1 -> 2.11.6, `JsonSchema.Net` 9.7.1 -> 9.7.3.

## 0.90.0 — 2026-12-27

### Changed
- **Breaking: a refusal is no longer an empty, successful answer (OpenAI, OpenAI Compatible).** When the model declines, OpenAI sends its words in a `refusal` field instead of the text. That field was
  ignored, so the call returned no content and `MessageDoneReason.EndTurn`. The words now arrive as the reply's text, buffered and streamed, and the call ends with `MessageDoneReason.ContentFilter`,
  as an Anthropic refusal does.
  **Migration**: check `DoneReason` before you use or parse the text; code that treated an empty reply as a refusal should test for `ContentFilter`.
- **Breaking, security: an Anthropic or Gemini config without a key sends no credential.** The vendor SDK filled the empty slot from the machine (`ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, an Anthropic
  profile, `GOOGLE_API_KEY`, `GEMINI_API_KEY`) and sent that key to the configured `BaseUrl`. This covers every client built from `AnthropicConfig` or `GoogleAIConfig`: chat, model listing, embeddings,
  images, audio and video. A client you supply yourself (`HttpClient`, `HttpClientFactory`) sees the placeholder `unresolved` instead of a key.
  **Migration**: if you relied on the environment, read it yourself: `ApiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")`.

- **Breaking: a tool call cut off at the output limit reaches an `IChatClient` caller, marked as cut.** A streamed Anthropic response that stops inside a call sends no end for it, and the call was dropped:
  the turn looked as if the model had called nothing. Buffered, the same call came back with part of its arguments as if they were all. The call now arrives with `FunctionCallContent.Exception` set to a message
  that names the limit. Arguments that are not valid JSON set it too; they used to become a call without arguments.
  **Migration**: check `Exception` before you run a call yourself. `FunctionInvokingChatClient` does not check it and runs the tool, so refuse such calls in its `FunctionInvoker`.

### Added
- **docs/PROVIDERS.md has a table of what differs between providers**: tool-argument streaming, where structured output and stop sequences go, refusals, usage detail, reasoning kept and sent back.
  A test derives it from the generators, so it cannot fall behind the code.

### Fixed
- **Gemini keeps its reasoning across turns that call no tool.** Gemini signs the text of such an answer. The signature was dropped, buffered and streamed, so the next request went without it. It is now
  kept in `TextMessageContent.Signature` and sent back, also through `IChatClient`, where it follows the text as an empty `TextReasoningContent` marked with `ChatClientAdapter.SignatureKey`.
- **A streamed Gemini answer no longer loses a part that is only whitespace.** A line break that arrived as its own part was missing from the text; a buffered answer in several parts lost it too.

## 0.89.1 — 2026-12-24

### Fixed
- **A provider call that connects over IPv4 no longer leaves an unobserved task exception behind.** On a network without an IPv6 route, the attempt to the host's IPv6 address failed seconds after the
  request had succeeded, and `TaskScheduler.UnobservedTaskException` reported it once per connection.

## 0.89.0 — 2026-12-24

### Changed
- **Breaking: `AIToolAdapter` keeps the approval mark of the tool it wraps.** A function marked `ApprovalRequiredAIFunction`, also inside another wrapper, reported `RequiresApproval = false`
  and ran without asking when IronHive runs the tool loop (`IHiveService.Messages`, agents). It now comes back as a pending call, like any other tool that needs approval.
  **Migration**: settle the pending call and call again (docs/TOOLS.md, «승인이 필요한 도구»), or pass `requiresApproval: false` if your own code already asked.

### Added
- **`new AIToolAdapter(tool, requiresApproval)`** states the answer for a tool that carries no mark. Use `true` for the `McpClientTool` of a server you do not control; without it such a tool
  runs without asking.

### Fixed
- **After you refuse a pending tool call, the loop goes on.** A held call given a failed `Output` and left `IsApproved = false` ended every later turn, so a tool the model asked for next never
  ran. The documented snippet now refuses a call this way; it used to leave it without an output, which the model read as an empty result.

## 0.88.0 — 2026-12-23

### Changed
- **Breaking: the Anthropic provider sends every signed thinking block back, in every assistant message and where it was.** It kept only those at the start of the last message, so each
  round of a tool loop took the previous round's thinking out of the history: the prompt cache missed from there on and the model lost that reasoning. Requests of long conversations now
  count more input tokens, mostly read from the cache. **Migration**: none in code; a caller that budgets the context itself counts the thinking of earlier messages.
- **Thinking a model no longer accepts is dropped block by block.** When Claude refuses a block because the system prompt, the tools or an earlier message changed, the provider asks the API
  to drop only such blocks (`block_binding: drop_block`) and keeps the rest; it used to leave out all of it. The warning `thinking_history_dropped` still says so.

- **Breaking: the orchestrators record an agent's duration as `gen_ai.invoke_agent.duration`,** the metric the GenAI conventions define for it, with the agent's name and model and `error.type` on
  failure. It was `gen_ai.client.operation.duration`, which is for model calls, next to a `gen_ai.client.operation.count` and a `success` attribute the conventions do not have.
  `gen_ai.response.finish_reasons` is an array now. **Migration**: point dashboards at the new metric; the number of runs is the histogram's count. `HiveTelemetry.RecordOperationDuration`
  is `RecordAgentDuration`, and the attribute and operation constants nothing emitted are gone.

### Fixed
- **A streamed agent run has a duration.** It was recorded as 0 s, and a stream that failed was not recorded at all; its span now also carries the finish reason and token usage.
- **A conversation begun with another provider goes on with Claude.** Reasoning signed by the other provider is a 400 «Invalid `signature` in `thinking` block» wherever it stands; it is
  now left out, and the model's own thinking is kept.

## 0.87.0 — 2026-12-22

### Added
- **Google Gemini Helium has its own capability row** (`gemini-helium`, `gemini-4-helium`): it takes thinking levels `minimal` to `xhigh`. Before,
  `gemini-4-helium` sent `low` when `minimal` or no thinking was asked for, and under both ids an `XHigh` request left as `high`.

- **`MessageWarning.ThinkingHistoryDropped(model)`** and the code `MessageWarningCodes.ThinkingHistoryDropped` (`"thinking_history_dropped"`): the request was sent without the
  earlier thinking of its tool turn, because the model no longer accepts it (see Fixed).

### Fixed
- **A tool loop on Claude Sonnet 5.6, Opus 5.6 and Fable 5.2 no longer ends with a 400 «The block is bound to a different conversation».** These models refuse a thinking block once the
  system prompt, the tools or an earlier message changed after it - which a loop does by itself: `ToolChoice` required in the first round only failed on every second round, as did a tool
  set that changes between rounds. The Anthropic provider now sends that round again without the refused thinking (also when streaming and when counting tokens), leaves it out of the
  turn's later rounds, and says so with the warning above. Keep the system prompt and the tools unchanged during a loop to keep the thinking.
- **A required tool call together with a thinking effort works on the Claude models with a thinking budget** (`claude-haiku-4-5` and earlier 4.x). They answer 400 «Thinking may not be
  enabled when tool_choice forces tool use»; the requirement now goes out as `auto` with an instruction, as on the models that take no forced call.
- **Claude Sonnet 5.6 and Opus 5.6 no longer answer 400 to a request that asks for no thinking or for a forced tool call.** Sonnet 5.6 took the Sonnet 5 row and
  sent `thinking: disabled`, and both sent `tool_choice: any`, which these models refuse. No thinking is now sent as the lowest effort, and a required tool as
  `auto` with an instruction, as on Opus 5.5.

## 0.86.1 — 2026-12-22

### Dependencies
- **Security: `YamlDotNet` 18.1.1 -> 18.1.2.** A short YAML document could end the process with a stack overflow that no `catch` can stop (GHSA-r5w3-c3gf-w53h).

## 0.86.0 — 2026-12-18

### Changed
- **Breaking by observation: in an orchestration, the next agent reads another agent's output as a user message and answers it; it no longer goes on writing that output.** Sequential, handoff, group chat and graph orchestrators passed the previous answer on as an assistant message, so the model continued it and the new answer was added to the same message: `FinalOutput` held every answer, and an earlier step's `Response.Message` changed after it ran. Now each step keeps its own answer, `FinalOutput` is the last agent's alone, and what is handed over is what the agent said (text, images, audio - not its thinking or tool calls). An agent's own earlier turn in a group chat or handoff stays an assistant message unless it is the last one; the orchestrator's history and checkpoints still hold assistant messages. `AgentStepResult.Input` shows what the agent was sent. Migration: code that read the whole chain from `FinalOutput` reads `Steps` instead.
- **Breaking by observation: an Anthropic request whose response body is cut off is sent again.** The vendor SDK now retries it up to `AnthropicConfig.MaxRetries`, as it does a request that never connected; until now it failed at once. A stream is not sent again. Migration: set `MaxRetries = 0` to keep one attempt.

### Fixed
- **`MessageResponse.Warnings` reaches the caller of an agent, `IMessageService` and an orchestrator.** A setting the model did not take (a sampling value, a reasoning effort, a response format) was announced by the provider and dropped on the way: `MessageService` built its response without the warnings, on both paths. It now carries every distinct warning of all the calls of its tool loop; an orchestrator's step keeps them in both modes, an orchestrator used as an agent returns those of all its steps, and `TruncatingResultDistiller` keeps them (and the suggestions, extra body, log probabilities and items it also dropped).
- **A sequential orchestration with `AccumulateHistory` resumed from a checkpoint with the whole history.** The checkpoint kept only the first input, so after a resume the next agent saw none of the earlier answers.
- **The README's first example compiles as pasted** into a new console project: it names all the namespaces it uses.

### Dependencies
- `Anthropic` 13.15.0 -> 13.21.0, which needs `System.Text.Json` 10.0.16 or later: an application that pins a lower version gets NU1605. Two things the new SDK changes are kept as they were: a stream has no idle limit unless `AnthropicConfig.StreamIdleTimeout` sets one (the SDK would end it after 5 silent minutes), and a stream the connection ends early still surfaces as `HttpIOException` (the SDK wraps it in its own exception).

## 0.85.0 — 2026-12-13

### Changed
- **Breaking by observation: the Chat Completions adapter moves a `reasoning_effort` value refused with a 400 that names nothing, instead of failing the call.** Behind a gateway that does not pass the vendor's message on (`{"message":"The upstream rejected the request (HTTP 400)."}`), a value the model does not take (for example `medium` on a model that takes `low`, `high` and `none`) failed every call. Such a 400 is now answered once per call by moving the value to its neighbour among `low`, `medium` and `high` - nearest first, the lower one on a tie (`minimal` and `medium` go to `low`, `low` and `high` to `medium`, `xhigh` to `high`); it comes after the sampling values are left out and before the response format is. A request for `none` is not moved, and no value is moved to `none`; nor is a value that is no longer the caller's (one learned for the model, or picked from a list the server named). When the moved request is answered and nothing else had to change, the move is remembered for that endpoint, model and value, and the response carries `reasoning_effort_adapted`. A 400 that names something (`reasoning_effort`, a quoted name, a JSON `param`) is not answered this way.
- **Breaking by observation: a Chat Completions request that may not call tools (`ToolChoice.None`) sends the earlier tool calls as a record, and no tool definitions.** The «answer now» round of an agent loop (for example after `ToolResultBudgetMiddleware` withdraws the tools) kept the definitions and the history's tool calls; a local model (Qwen, Gemma on llama-server) could decide to call again, and with `tool_choice:"none"` turning the server's call parser off, its call syntax arrived as text at the end of the answer. Each earlier call and its result now reach the model as `[Result of the tool <name> run with <arguments>]` followed by the result, in the user turn (images carried the same way when `CarryImageToolResultsAsUserMessage` is on); no `tools`, `tool_calls` or `tool` messages are sent. A server that validates the history against the definitions has no tool call left to check. Every other tool choice is unchanged. Migration: none - the request shape of that one round changes, and its prompt-cache prefix with it.
- **Breaking by observation: the Chat Completions adapter leaves out a response format the model refuses, instead of failing the call.** A model that takes no JSON mode (or no JSON schema) failed every call that set `OutputFormat` - also behind a gateway that passes the refusal on as a 400 naming nothing (`{"error":{"message":"The upstream rejected the request (HTTP 400).","param":null}}`). A 400 that refuses `response_format` for the model is now answered by sending the request again without it; a 400 that names nothing is answered first without the sampling values (as in 0.84.1) and then without the format. Once a request without the format is answered, the refusal is remembered for the endpoint, model, reasoning state and kind of format (`json_object`, `json_schema`) - and when the format was the cure, the sampling values are not remembered as refused. A 400 about the format's value (an invalid schema) still surfaces. Migration: a caller that relies on the reply's format reads the new warning and validates the reply itself.
- **Built with the .NET 11 SDK; the packages still target `net10.0`.** The rewrites its analyzers asked for change no behaviour: `JsonElement.Parse` instead of `JsonDocument.Parse(...).RootElement` (the parsed document is no longer left undisposed), and `Count == 0` instead of `!Any()` on collections.

### Added
- **`OpenAICompatibleConfig.StripNullFromSchemaTypeLists` (and `ServerSettings.StripNullFromSchemaTypeLists` on a declaration) sends tool schemas without `"null"` in their type lists.** An optional nullable .NET parameter exports `"type": ["integer", "null"]`; a server whose tool-call parser looks a type up as a single name ends the stream (`unhashable type: 'list'`) when the model fills such a parameter. On, `"null"` is taken out of every type list at every depth (a list left with one type becomes that type); the tool's own schema is unchanged. Off by default. `GpuStackConfig.StripNullFromSchemaTypeLists` is new too and defaults to `true` (what the GPUStack route always did), so a GPUStack version that takes type lists can turn it off.
- **`MessageWarning.ResponseFormatNotApplied(model, format)`** and the code `MessageWarningCodes.ResponseFormatNotApplied` (`"response_format_not_applied"`): the request was sent without the caller's response format because the model does not accept it, so the reply is not held to that format. It is on every call that left the format out.

### Fixed
- **`gpt-6.3-astra` (and `gpt-6.3-astra-healthcare`) get the reasoning efforts they accept.** The capability table had no row for them, so they took the default row and a request with reasoning off sent `none`, which the API answers with a 400 (it accepts `low`, `medium`, `high`, `xhigh` and `max`). `None` and `Minimal` now go out as `low`, as for the other Astra models. Sampling values were already left out for them.

## 0.84.1 — 2026-12-11

### Changed
- **The Chat Completions adapter also answers a 400 that names nothing, when the request carries sampling values.** A server or gateway that does not pass the vendor's message on (for example `{"error":{"message":"The upstream rejected the request (HTTP 400).","param":null}}`, or an empty body) gave the negotiation nothing to read, so a model that refuses `temperature` failed every call that set it. Such a 400 - no quoted name, no sampling parameter named, no `param` in a JSON body - is now answered once per call by sending the request again without all of its `temperature`, `top_p` and `top_k`; only when that request is answered is the refusal remembered for the endpoint, model and reasoning state and reported with the `sampling_parameters_not_applied` warning (naming every value left out). A 400 with another cause surfaces from the second request and teaches nothing. A 400 that names something (`` The model `x` does not exist ``, `'max_tokens' is too large`, `"param": "messages"`) surfaces from the first request as before.

## 0.84.0 — 2026-12-10

### Changed
- **Breaking by observation: the Chat Completions adapter leaves out a sampling parameter the model refuses, instead of failing the call.** A server that answers 400 to `temperature`, `top_p` or `top_k` for a model that runs only at its default sampling (`` `temperature` is deprecated for this model. ``, `Unsupported value: 'temperature' does not support 0 with this model. Only the default (1) is supported.`, `Unsupported parameter: 'top_p' is not supported with this model.`) used to surface a `ProviderHttpException`; the call is now sent again without the named parameter, and once that request is answered the refusal is remembered per endpoint (one generator), model and whether the request reasons (some models refuse the value only while reasoning is on), so later calls of the same kind leave it out from the start. The refusal is read from the error message of a JSON body, not from text the server echoes back. Every response of a call that had a caller-set value left out carries one `sampling_parameters_not_applied` warning naming the parameters (`MessageWarningCodes.SamplingParametersNotApplied`; on a stream, the done frame; on `IChatClient`, `AdditionalProperties["IronHive.Warnings"]`) - a call that set none carries no warning. A model that takes `temperature` or `top_p` but not both (`` `temperature` and `top_p` cannot both be specified for this model. Please use only one. ``) is answered the same way: `temperature` stays, `top_p` is left out and reported, and a later call that sets only `top_p` still carries it. A 400 about the value itself (out of range, malformed), a 400 with no readable body, and a refusal of a parameter the request does not carry surface as before; a stream that has begun is not retried. One call is sent again at most three times across this and the `reasoning_effort` negotiation, each time in a changed shape. Migration: a caller that caught the 400 to retry without the value can drop that retry, and reads `Warnings` to learn that its value was not applied. Applies to `OpenAICompatibleMessageGenerator` (OpenAI-compatible and GPUStack) and `ChatCompletionMessageGenerator`.
- **The Anthropic provider reports the sampling values it leaves out.** It never sent `temperature`, `top_p` or `top_k` (the API version it speaks has no such fields: any model answers 400 `temperature: Extra inputs are not permitted`), and dropped a caller's value without a word; a call that set one now carries a `sampling_parameters_not_applied` warning on its response (on a stream, the done frame). `AnthropicModelCapabilities.SupportsSamplingParameters` (new, default `false`, `false` in every built-in row) lets a consumer row in `AnthropicConfig.ModelCapabilities` send the values to an endpoint that still takes them (a gateway behind `BaseUrl`); the generator then leaves them out of a request that thinks, and sends `temperature` without `top_p` when both are set, each with the warning.
- **Breaking by observation: the OpenAI (Responses) provider leaves `temperature` and `top_p` out for a model that runs only at its default sampling, and reports it.** It used to send them to every model, and a reasoning model answered 400 (`Unsupported value: 'temperature' does not support 0 with this model. Only the default (1) is supported.`, `Unsupported parameter: 'top_p' is not supported with this model.`). `OpenAIModelCapabilities.SupportsSamplingParameters` (new, default `false`) decides: the built-in rows, measured on `/v1/responses`, say `true` for the `gpt-4` family (`gpt-4.1`, `gpt-4o` and their `-mini`) and for `gpt-5.1`, `gpt-5.2` and `gpt-5.4` (with `-mini` / `-nano`), and `false` for gpt-5, the `-pro` models, gpt-5.5, gpt-5.6, gpt-6 and the o-series; a model the table does not know (a later generation, `gpt-3.5`, a gateway's own model name) is `false`. A `true` model takes the values only on a request that does not reason: gpt-5.1 / 5.2 / 5.4 answer 400 once `reasoning.effort` is above `none`, so the values go when the effort put on the wire is `none` or absent and stay out otherwise (the warning then says `while thinking is on`). A call whose value stayed out carries a `sampling_parameters_not_applied` warning on its response (on a stream, the done frame). Migration: a call that failed with HTTP 400 now succeeds with a warning - read `Warnings` (`AdditionalProperties["IronHive.Warnings"]` on `IChatClient`) instead of catching the exception; to send the values to a model the table does not list as accepting them, set the fact in `OpenAIConfig.ModelCapabilities` - a consumer row that does not set it says `false`.
- **The Google AI provider reports the sampling values it leaves out.** A model whose `GoogleAIModelCapabilities.SupportsSamplingParameters` is `false` (Gemini 3.8 Flash, Gemini 4 Hydrogen) was already sent no `temperature`, `topP` or `topK`; a call that set one now carries a `sampling_parameters_not_applied` warning on the response (on a stream, the done frame). What is sent does not change.

### Fixed
- **A fine-tuned OpenAI model is treated as its base model.** `OpenAIModelCapabilities.Resolve` took a fine-tuned id (`ft:gpt-4o-mini-2024-07-18:org::id`) for an unknown model, so it was sent the default generation's `reasoning.effort` (a 400 on a gpt-4 fine-tune) and no sampling values. The id now resolves through its base model, unless a consumer row matches the fine-tuned id itself.

### Added
- **`MessageWarning.SamplingParametersNotApplied(model, parameters, condition)`** and the code `MessageWarningCodes.SamplingParametersNotApplied` (`"sampling_parameters_not_applied"`): a provider left the caller's `temperature`, `top_p` or `top_k` out of the request because the model does not accept it, and the model used its default there. The optional `condition` says when the model accepts the value otherwise (`MessageWarning.WhileThinking`, `MessageWarning.TogetherWithTemperature`).

### Dependencies
- Re-pinned third-party packages: `Microsoft.Extensions.AI.Abstractions` 11.0.0 -> 11.1.0, `Microsoft.Extensions.DependencyInjection` 11.0.0 -> 11.0.1, `Microsoft.Extensions.DependencyInjection.Abstractions` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Resilience` 11.0.0 -> 11.1.0, `ModelContextProtocol` 2.4.0 -> 2.4.1, `YamlDotNet` 18.1.0 -> 18.1.1.

## 0.83.0 — 2026-12-07

### Added
- **A declared provider can take its key from a source asked on every request.** `ProviderClientFactory.Create(declaration, modelId, keySource)` and `CreateGenerator(...)` are for a credential that expires and is refreshed elsewhere. The source is the whole credential decision: no answer fails the creation or the request with an `InvalidOperationException` naming the provider, and nothing is sent - not an earlier key, not an unauthenticated request. A declaration that also sets `ApiKey`, or a key header its wire writes only once (a gateway header on the Anthropic wire, a header other than `x-goog-api-key` on Gemini), is refused. Without a source nothing changes.

### Fixed
- **Breaking by observation: `ApiKeyResolver` on an OpenAI-compatible or GPUStack config reaches the model-listing, embedding, rerank, image and audio clients.** `ToOpenAI()` kept only the resolver's first answer, so everything but chat sent that key for as long as the process lived. The converted config now carries the resolver, and its `ApiKey` is the configured one: a blank answer falls back to it, never to an earlier answer (GPUStack chat did the same with the first answer, and no longer does). (A config that also sets `BaseUrlResolver`: see the next entry.) Migration: read the key from `ApiKeyResolver` rather than from a converted config's `ApiKey`. Code that sets its own `HttpClient` on a converted config that carries a key resolver and no `BaseUrlResolver` is refused for the SDK-based clients, as setting both on `OpenAIConfig` always was. Set `ApiKeyResolver = null` on the converted config to keep a fixed key.
- **Breaking by observation: an OpenAI-compatible or GPUStack provider whose `BaseUrlResolver` moves it to another server sends its model-listing, embedding, rerank, image and audio requests there too, with that server's key.** These clients were built from the address answered at registration and stayed on it, and only chat followed a move. Every request now reads the address and the key as one pair, as chat does. A request already sent keeps its server and key, and a key read for one server is never sent to the other. Migration: none, unless you relied on those clients staying on the first address. A chat stream created before a move and read after it now goes to the new server with its key; the request is sent when the stream is first read. A retry reads the pair again, so it goes wherever the settings point at that moment. With `BaseUrlResolver` set, a request with no key at all is sent without a credential header; before, the SDK sent its placeholder `Bearer no-credential-required`. A converted config of this kind also accepts its own `HttpClient`, because the address and the key are written in the client's request pipeline rather than in a handler.
- **A rotated key no longer rebuilds the Chat Completions client.** `OpenAICompatibleMessageGenerator` built a new HTTP client (and left the old one undisposed) whenever the resolver's answer changed; the client now asks the resolver itself and keeps its connections, and a new client is built only when `BaseUrlResolver` answers a new address.

## 0.82.0 — 2026-12-04

### Changed
- **Breaking by observation: the Chat Completions adapter moves a `reasoning_effort` value the server refuses to the nearest value it lists, instead of throwing.** A server that answers 400 `Unsupported value ... Supported values are: 'low', 'medium', 'high'` (for example a model that takes no `none`) used to surface a `ProviderHttpException` for a call that asked `ReasoningEffort.None`; the call is now sent once more with the listed value nearest to the one asked for (a tie goes to the lower one: `none` -> `low`, an unlisted `xhigh` -> `high`), remembered per endpoint, model and asked value, with one `reasoning_effort_adapted` warning on the call that learned it (on a stream, the done frame). A refusal that lists nothing readable (only quoted words are read), or that lists the value the call already asked for, still surfaces as before, and the field is never dropped for a refused value. Migration: a caller that caught the exception to retry with a lower effort can drop that retry; a caller that wants the error rather than the move asks for a value the server lists.
- **The `reasoning_effort` retry catches only the provider's HTTP failure type.** No behaviour change: other exceptions, a cancellation included, were never retried; the catch now says so in its type.

## 0.81.0 — 2026-12-01

### Added
- **The Chat Completions adapter negotiates `reasoning_effort` against a server's 400, so a caller no longer wraps the client for it.** A server that takes no `reasoning_effort` (`Unsupported parameter`, also when the caller sent `None`) is sent the request once more without it; a reasoning model that refuses a tool-carrying call unless reasoning is off (`function tools with reasoning effort are not supported ... set reasoning effort to none`) is sent that call once more with `reasoning_effort: none` - also when the caller sent no reasoning field. What the server asked for is remembered per endpoint and model, so later calls go out in that shape at once (a call without tools keeps the caller's reasoning), and the response of the call that learned it carries one `reasoning_effort_adapted` warning (`MessageWarningCodes.ReasoningEffortAdapted`; on a stream, the done frame). A refused *value* is not negotiated, a stream that has begun is not retried, and only one more try is made. Applies to `OpenAICompatibleMessageGenerator` (OpenAI-compatible and GPUStack) and `ChatCompletionMessageGenerator`.

### Dependencies
- Re-pinned third-party packages: `Anthropic` 13.11.0 -> 13.15.0, `JsonSchema.Net` 9.7.0 -> 9.7.1, `Microsoft.OpenApi` 3.11.0 -> 3.11.1, `Microsoft.OpenApi.YamlReader` 3.11.0 -> 3.11.1.
- **Breaking: the `Microsoft.Extensions.*` 11 line.** Re-pinned `Microsoft.Extensions.AI.Abstractions` 10.11.0 -> 11.0.0, `Microsoft.Extensions.DependencyInjection` 10.0.14 -> 11.0.0, `Microsoft.Extensions.DependencyInjection.Abstractions` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Resilience` 10.11.0 -> 11.0.0. The packages keep their `net10.0` target; on a .NET 10 runtime an app now loads the 11.0 builds of `System.Text.Json`, `System.Diagnostics.DiagnosticSource` and the other packages these depend on, app-local over the runtime's own. Migration: a consumer that pins any of these at 10.x directly gets NU1605 on restore - move those pins to 11.0.0 in the same change.

## 0.80.0 — 2026-11-26

### Added
- **The OpenAI-wire finders (`OpenAIModelFinder`, `OpenAICompatibleModelFinder`) fill `LanguageModelCard.InputModalities` when a model list states it.** OpenRouter-shaped entries carry `architecture.input_modalities` (read first) or `architecture.modality` (`"text+image->text"` gives `text`, `image`); words are the vendor's, lower-cased (`file`, not `pdf`). A value of another shape, an empty array and non-string elements count as not stated, and a list that states nothing (vLLM, llama.cpp) leaves the field `null`. An entry that states only modalities is now a `LanguageModelCard` instead of a plain `ModelCard`. `GoogleAIModelFinder` still leaves it `null`: Gemini's `models.list` reports no modalities.

### Fixed
- **Breaking: a failed single-model lookup throws instead of answering `null`.** `FindModelAsync` (Anthropic, Google AI, OpenAI and
  OpenAI-compatible finders, and `ModelService.FindModelAsync` over them) and `AnthropicModelFinder.FindCapabilitiesAsync` now return
  `null` only when there is no such model - the server's 404, or, for the OpenAI-compatible finder, a list that does not name the id.
  A refused key, a server error, a rate limit, a timeout or an unreachable server throws what `ListModelsAsync` throws (for an HTTP
  refusal a `ProviderHttpException` with the status), so an expired key no longer reads as a missing model. Migration: a caller that
  relied on `null` for «could not ask» - for example probing a local server that may be off - catches the exception.
- **`AnthropicModelFinder` keeps the model's card and limits when the answer carries only some of `capabilities`.** A gateway or an older upstream that passes on a subset of the object (say `thinking` and `image_input` only) made `FindModelAsync` return `null` and `ListModelsAsync` / `ListCapabilitiesAsync` throw the SDK's `AnthropicInvalidDataException`, losing `max_input_tokens` / `max_tokens` with it. Each member is now read on its own: what the answer reports as supported is listed (`InputModalities` / `Features`), a member it leaves out or gives another shape is «not reported», a `capabilities` value that is not an object leaves both lists `null` — and the card, with its context window and output limit, is returned in every case. `FindCapabilitiesAsync` / `ListCapabilitiesAsync` read the thinking types and the effort levels the same way and keep the built-in row's value for what the answer does not say.

## 0.79.0 — 2026-11-23

### Added
- **`AnthropicModelFinder.FindCapabilitiesAsync(modelId)` / `ListCapabilitiesAsync()` return the wire policy of a Claude model from what the Models API reports for it.** The thinking types (`adaptive`, `enabled`, `disabled`, `between_tools`) and the effort levels the vendor states per model become an `AnthropicModelCapabilities` (thinking style, how «thinking off» is sent, `xhigh` support); a forced `tool_choice` is not in `capabilities`, so it and every answer without `capabilities` keep the built-in row's value. `ListCapabilitiesAsync()` returns a dictionary to assign to `AnthropicConfig.ModelCapabilities`, so a model the built-in table does not know is turned off and effort-capped the way it accepts without copying a row by hand; nothing is automatic - the generator never calls the API.
- **`AnthropicModelFinder` carries the model's `capabilities` onto the card it returns.** `LanguageModelCard.InputModalities` lists `text` plus `image` / `pdf` when the Models API reports `image_input` / `pdf_input` as supported, and `LanguageModelCard.Features` lists `thinking`, `effort`, `structured-output`, `citations`, `batch`, `web-search` and `code-execution` for the capabilities it reports as supported — so a consumer can tell whether a model thinks or takes images without a name table or the model's first answer. Both lists stay `null` when the answer has no `capabilities` (a gateway that echoes only the id and the limits); a model that reports every capability as unsupported gets an empty `Features`. The thinking types and effort levels behind `thinking` / `effort` are not carried yet.

### Changed
- **Breaking by observation: `MessageThinkingEffort.None` on `claude-haiku-5-5` now turns thinking off (`thinking: {type: "disabled"}`).** The model had no capability row, so it fell to the default and kept adaptive thinking on at the lowest effort; the Models API reports `disabled` as supported for it and a live request with it answers 200. A consumer that sent `None` to Haiku 5.5 and read thinking blocks from the answer no longer gets them; set `AnthropicConfig.ModelCapabilities["claude-haiku-5-5"]` to `new() { ThinkingOffStyle = AnthropicThinkingOffStyle.LowEffort }` to keep the old request.
- **Breaking by observation: a tool call whose arguments are not one JSON object no longer ends the turn.** `MessageService` read the arguments before its per-call failure handling, so a model that cut an object off (`{"minRisk": 1`) or sent an array failed the whole turn with `InvalidOperationException` («Error processing tool content for …») on the streamed and the buffered path, and the other calls of that step were lost. The call now gets a failure result («received input that is not a JSON object, so it was not run»), the tool is not run, `OnAfterInvoke` still runs, and the turn continues so the model can send the call again — the same as a missing tool or a timeout. Code that caught that exception to retry the turn no longer sees it; an `OnBeforeInvoke` that pre-checked the arguments can be removed. The Anthropic and Google AI providers replay such a call's arguments as an empty object on the next request (their wire needs an object there; the failure result says what was wrong) — they threw `JsonException` while building that request.
- **`MessageThinkingEffort.XHigh` goes out as `thinkingLevel: xhigh` on Gemini 4 Hydrogen and Neon (it went out as `high`).** The Gemini API accepts `xhigh` on those two models and answers 400 «Thinking level XHIGH is not supported for this model» on Gemini 4 Argon / Carbon and the 3.x Level models (live, 2026-11-20), so a new capability row `GoogleAIModelCapabilities.SupportsXHighThinking` (default `false`, set for `gemini-4-hydrogen` and the new `gemini-4-neon` row) decides; every other model still gets `high` for an XHigh request. A caller that asks for XHigh on Hydrogen or Neon now gets the deeper thinking it asked for (more thinking tokens, longer calls). Needs `Google.GenAI` 2.2.0 (the package's dependency floor moves with the re-pin below).

### Fixed
- **`OpenAICompatibleModelFinder` / `OpenAIModelFinder` read a model list whose entries carry `null` limits.** A list entry with `"context_length": null` (OpenRouter lists its router entries that way) threw `InvalidOperationException` and failed the whole `ListModelsAsync`, so `FindModelAsync` found no model either. A limit or `created` value that is not a whole number (`null`, a string, a fraction, a time out of range) is now skipped like an absent field and the next field name is tried.
- **`config.Headers["User-Agent"] = "..."` in a provider configuration callback no longer throws `NullReferenceException` at the first request.** The header dictionaries of `OpenAIConfig`, `OpenAICompatibleConfig`, `GpuStackConfig`, `AnthropicConfig` (`Headers` and `ExtraHeaders`), `GoogleAIConfig` and `VertexAIConfig` were `null` until assigned, and because the provider is built lazily the callback ran inside a user's first turn, with a stack that named nobody's configuration. They now start as an empty dictionary (names compare case-insensitively); assigning a dictionary of your own still works and nothing is sent when it stays empty. Observable only by code that tested these properties for `null` (they are empty now) or serialized a default config (`{}` instead of `null`). A convention test reads the header slots from the provider assemblies, so a new config type or slot is covered without editing the test.
- **On the Chat Completions wire, neighbouring text-only messages of one role go out as one message (a blank line between).** A turn that failed before any reply leaves the person's message unanswered, so the next request carried `user, user`; a self-hosted server whose chat template checks that roles alternate (Mistral's Ministral 3 template up to 2026-07, small granite / phi templates) refused it while rendering, and every later turn of that conversation failed the same way. A message with a tool call, a tool result or a non-text part is never merged. Request bodies of such histories now have fewer messages; there is no setting.

### Dependencies
- Re-pinned third-party packages: `JsonSchema.Net` 9.6.0 -> 9.7.0.
- Re-pinned third-party packages: `Anthropic` 13.7.0 -> 13.11.0.
- Re-pinned third-party packages: `Google.GenAI` 2.0.0 -> 2.2.0.

## 0.78.0 — 2026-11-19

### Changed
- **Breaking: `AnthropicModelCapabilities.SupportsDisabledThinking` (bool) is replaced by `ThinkingOffStyle` (`AnthropicThinkingOffStyle`: `LowEffort`, `Disabled`, `BetweenTools`).** How Claude turns thinking off differs per model, so a bool could not say it: Sonnet 5 and Opus 4.6-4.8 take `thinking: {type: "disabled"}`, Sonnet 5.5 takes `{type: "between_tools"}`, and Fable, Opus 5 and Opus 5.5 take the lowest effort instead. **Migration**: an override that set `SupportsDisabledThinking = true` becomes `ThinkingOffStyle = AnthropicThinkingOffStyle.Disabled`; `false` is the default (`LowEffort`) and needs no line. An override is matched by longest prefix like the built-in rows, so one keyed `claude-sonnet-5` also covers `claude-sonnet-5-5` and hides its built-in row: give `claude-sonnet-5-5` its own entry (`BetweenTools`) or key the override by the exact id.

### Fixed
- **`MessageThinkingEffort.Minimal` and `None` on the Gemini 4 models (`gemini-4-argon`, `gemini-4-carbon`, `gemini-4-hydrogen`) no longer ask for `thinkingLevel: minimal`, and Hydrogen no longer receives `temperature`, `topP` or `topK`.** The vendor lists `low`, `medium` and `high` for them (`xhigh` too on Hydrogen), says minimal is «Not supported on Gemini 4 models», and that Hydrogen «rejects `minimal` with an error» and wants the sampling parameters removed; the ids had no row and fell to the default, which accepts minimal and forwards sampling values. They now leave as `low`, and Hydrogen drops the sampling values as Gemini 3.8 Flash does (measured: the server accepts and ignores in-range values and answers 400 to an out-of-range one, so dropping them is the vendor's advice rather than a cure for a failure). A `MessageThinkingEffort.XHigh` request still goes out as `high`: Hydrogen accepts `xhigh` (the other Gemini models answer 400), but `Google.GenAI` 2.0.0 has no `ThinkingLevel` value for it. Measured against the API on 2026-11-19: `minimal` is 400 («Thinking level MINIMAL is not supported for this model») on all three, `low` is 200.
- **`MessageThinkingEffort.None` on `gpt-6-astra`, `gpt-6.1-sol`, `gpt-6.2-sol` and `gpt-6.2-astra` no longer asks for `reasoning.effort: none`.** These models take `low` to `max` only (the vendor's GPT-6.2 page: «The API rejects requests that set reasoning effort to `none`»), but the gpt-6 ids had no row and fell to the default, which includes `none`. They now send `low`, the lowest value they accept; `gpt-6-sol`, `gpt-6-luna` and `gpt-6.1-terra` list `none` and are unchanged. Measured against `/v1/responses` on 2026-11-19: `none` is 400 on the four («Supported values are: 'low', 'medium', 'high', 'xhigh', and 'max'») and 200 on the three.
- **A required or named tool choice on Claude Sonnet 5.5, Fable 5.2 or Mythos 5.2 no longer fails with HTTP 400.** These models reject `tool_choice` `any` and `tool` like Fable 5.1 and Opus 5.5 do, but had no row of their own (Sonnet 5.5 matched the Sonnet 5 row, the 5.2 ids matched none), so the request carried the forced value. It now leaves as `auto` plus the explicit tool-call instruction, as for the other models that reject it. Claude Haiku 5.5 accepts a forced choice and is unchanged.
- **`MessageThinkingEffort.None` on `claude-sonnet-5-5` no longer fails every request with HTTP 400.** The model was matched to the Sonnet 5 row and sent `thinking: {type: "disabled"}`, which Sonnet 5.5 refuses; it now has a row of its own and sends `thinking: {type: "between_tools"}` together with the lowest effort (`output_config.effort: low`, as for the other models that cannot switch thinking off; `between_tools` takes up to `high`, answers 400 to `xhigh` / `max`, and takes no display or budget). `between_tools` turns off the thinking before a reply; thinking between tool calls remains. Sonnet 5 keeps `disabled`; a request with a thinking level other than `None` is unchanged. Measured against the API on 2026-11-19: `disabled` 400; `between_tools` alone 200, with `low` / `medium` / `high` 200, with `xhigh` / `max` 400, with `display` or `budget_tokens` 400 («Extra inputs are not permitted»).

## 0.77.0 — 2026-11-16

### Added
- **`ToolNames.ProviderSafe(name)` gives the name a function-calling provider accepts.** A name that already matches `[a-zA-Z0-9_-]{1,64}` is returned unchanged; any other becomes its safe characters plus `_` and ten hex characters of the SHA-256 of the whole name, cut to 64 characters.

### Changed
- **Breaking (observable): `ChatToolMode.None` / `ToolChoice.None` on an OpenAI-compatible endpoint now keeps the tool definitions on a request whose history holds tool calls.** It used to drop `tools` and send only `tool_choice: "none"`, so a server that checks the history against the definitions - an Anthropic-backed gateway refuses assistant tool calls that have none - answered HTTP 400 on the final «answer now» round of an agent loop. That request now carries the tools together with `tool_choice: "none"`, as the other providers do (OpenAI Responses, Anthropic and Google keep the definitions under `None`). A backend that ignores `tool_choice` may now see the tool schema on such a request. A request with no tool call in its history is unchanged (no `tools`, `tool_choice: "none"`): measured on a local llama-server with a Gemma 4 model, declaring the tools on a first turn under `none` could make the model write its tool-call syntax as plain text in the answer, while with a tool result in the history it answered the same either way. The other modes are unchanged.

### Fixed
- **An MCP or OpenAPI tool whose name a provider rejects no longer fails every request that offers it.** `McpTool.UniqueName` and `OpenApiTool.UniqueName` (`mcp_{server}_{tool}`, `openapi_{client}_{operationId}`) pass through `ToolNames.ProviderSafe`, so a tool called `message.send` or an `operationId` such as `GET /pets.v2/{id}`, or a composed name over 64 characters, is offered under a safe name and the model's call by that name reaches the tool (the name is the collection key and the lookup key, so no mapping back is needed). Names that were already accepted keep their `UniqueName`.

### Dependencies
- Re-pinned third-party packages: `Anthropic` 13.6.0 -> 13.7.0, `Tomlyn` 2.11.0 -> 2.11.1.

## 0.76.0 — 2026-11-09

### Added
- **`IronHive.Plugins.OpenAPI` is published again.** Register an OpenAPI (Swagger) description with `OpenApiClientManager` and its operations become tools in the agent's `IToolCollection`,
  with per-scheme credentials (`IOpenApiCredential`). The code is the 0.68.0 code built against the current abstractions, so existing call sites compile unchanged; 0.69.0 to 0.75.0 did not
  publish the package. It depends on `Microsoft.OpenApi` 3.11, `Microsoft.OpenApi.YamlReader` 3.11 and `JsonSchema.Net` 9.5 again (`IronHive.Core` still does not) and, unlike 0.68.0, no longer brings `JsonSchema.Net.Generation` or `Microsoft.Extensions.Http` with it — nothing in the plugin used them. Guide: `docs/PLUGINS.md`.

### Changed
- **The Gemini Developer API provider keeps sending `v1beta` when Google.GenAI 2.0.0 would send `v1`.** `GoogleAIConfig` builds its client with `HttpOptions.ApiVersion = "v1beta"` unless the configuration's own `HttpOptions.ApiVersion` or the vendor's `GOOGLE_GENAI_API_VERSION` environment variable names a version (the variable is left to the SDK; a value written into the options would outrank it). So `gemini-flash-latest`, `gemini-pro-latest` and the other `*-latest` aliases keep working after the vendor upgrade; set `HttpOptions = new HttpOptions { ApiVersion = "v1" }` to move to `v1`. Vertex AI is unaffected (the vendor did not change its default).
- **The public types of `IronHive.Extensions.AI`, `IronHive.Providers.Anthropic`, `IronHive.Providers.OpenAI` and `IronHive.Providers.OpenAI.Compatible` are documented.** The XML documentation file of those packages left 23 to 39 % of their public types without a summary, so an IDE showed nothing for the service-builder extensions, the model finder, the client factory or the Chat Completions payload classes. The members of `OpenAIClientFactory` and `OpenAIModelFinder` (`Create`, both constructors) are documented too, and the summary of `BuildOptions`, which had slipped above an unrelated field, is back on it.

### Fixed
- **`IronHive.Providers.Endpoints` answers more malformed or failing cases in the wire's own error shape.** A `ClientResolver` or `ConfigureChatOptions` hook that throws is a 500
  `server_error` (its message is not echoed unless `ExposeErrorDetails` is set) instead of an unhandled exception reaching the caller; a number the parser cannot read
  (`"n": 2.5`, `"n": 1e30`) is a 400 instead of a 500; and the server's own request-body limit (Kestrel's `MaxRequestBodySize`, or `RequestSizeLimit` on the endpoint) is a 413 in the
  wire's shape like `MaxRequestBodyBytes`; and a streaming request whose chat client throws when `GetStreamingResponseAsync` is called (a guard clause or middleware that rejects the options
  before it returns the enumerable, not an iterator that faults on its first read) is answered like a failure on the first read - a 500 `server_error` in the wire's shape - instead of an
  empty-body 500 with an unhandled-exception log. No request that worked before changes.

### Dependencies
- Re-pinned third-party packages: `Google.GenAI` 1.27.0 -> 2.0.0 (1.28.0, then the 2.0.0 major: the vendor moved the Gemini Developer API default from `v1beta` to `v1`, where the `*-latest` model aliases do not exist; the Gemini provider keeps `v1beta` - see Changed).
- Re-pinned third-party packages: `JsonSchema.Net` 9.5.0 -> 9.6.0.
- Re-pinned third-party packages: `Anthropic` 13.3.0 -> 13.4.0, `ModelContextProtocol` 2.3.0 -> 2.3.1.
- Re-pinned third-party packages: `Anthropic` 13.4.0 -> 13.6.0, `ModelContextProtocol` 2.3.1 -> 2.4.0, `OpenAI` 2.14.0 -> 2.15.0, `Tomlyn` 2.10.1 -> 2.10.2.
- Re-pinned third-party packages: `Tomlyn` 2.10.2 -> 2.11.0.

## 0.75.0 — 2026-10-29

### Added
- **A provider declaration carries the per-server settings a host used to set in code: `ProviderDeclaration.Settings` / `ModelDeclaration.Settings` (`ServerSettings`).** `ConnectTimeout`,
  `Timeout`, `StreamIdleTimeout` (every wire), `MaxRetries` (Responses and Anthropic), `InstructionsPlacement`, `TokenLimitParameter` and `CarryImageToolResultsAsUserMessage` (Chat Completions)
  are applied by `ProviderClientFactory` to the adapter that owns them; a model's value replaces the provider's per property, and `null` keeps the adapter default, so a stored declaration
  without `Settings` behaves as before. A setting the effective wire cannot carry, a non-positive timeout and a negative retry count are an `ArgumentException` naming the provider and the
  setting path. Enums serialise by name and timeouts as `hh:mm:ss`.
- **`IronHive.Providers.Endpoints`: serve an `IChatClient` as the HTTP endpoint a provider-shaped client calls.** The mirror of `IronHive.Providers.Declarations`:
  where that turns a declared endpoint into a client, `app.MapOpenAIChatCompletions("/v1/chat/completions", o => o.ClientResolver = ...)` turns a client into an
  OpenAI Chat Completions endpoint, so a keyless page or an OpenAI-SDK client pointed at the host's own origin is answered by whichever model the host chose. It reads
  text, image and audio parts, tools and tool results, `tool_choice`, `response_format` (`json_object`, `json_schema`) and the sampling parameters, and replies with
  `finish_reason`, tool calls and `usage`; a malformed request is a 400, an unknown model a 404 and a rate-limited upstream a 429, all in the wire's error shape, and an
  unexpected failure does not echo the upstream message unless `ExposeErrorDetails` is set. The endpoint is stateless - the caller's tools reach the client as
  non-invocable declarations and the model's tool calls go back to the caller. The host keeps the mount path, the authentication and origin policy, which client answers
  (`ClientResolver`) and what the caller may ask for (`ConfigureChatOptions`); nothing is mounted by default. The package references no other IronHive assembly.
  Streaming (`stream: true`: server-sent `chat.completion.chunk` events, tool-call deltas, a usage chunk with `stream_options.include_usage`, `[DONE]`) is included; a
  failure before the first event is an ordinary error response and one after it ends the stream with an error event. `app.MapAnthropicMessages("/v1/messages", ...)` serves the
  Anthropic Messages wire the same way: a `system` prompt, text and image blocks, client tools with `tool_use` / `tool_result` (a user turn's results become a tool message, thinking blocks are not
  carried), `tool_choice`, the sampling parameters, and streaming as `message_start` ... `message_stop`; a request without `max_tokens` is a 400 in Anthropic's error shape, and server tools are
  refused. `app.MapGeminiGenerateContent("/v1beta", ...)` serves the Gemini wire (`models/{model}:generateContent` and `:streamGenerateContent`; the model name comes from the route):
  `systemInstruction`, text, inline and file data, function declarations with `functionCall` / `functionResponse` (a result is paired with its call by name when there is no id), `toolConfig`,
  `generationConfig` including `responseMimeType` with a schema, and usage; Gemini's capitalised schema types are lower-cased for the chat client behind it, and built-in tools are refused.
  `app.MapOpenAIResponses("/v1/responses", ...)` serves the stateless subset of the OpenAI Responses wire: the whole conversation arrives as `input` (a string, messages, `function_call` and
  `function_call_output` items), with `instructions`, function tools, `tool_choice`, `text.format` and streaming (`response.created` ... `response.completed`, or `response.incomplete` for a
  length-limited reply); nothing is kept, so `previous_response_id`, `conversation` and `background` are a 400 and built-in tools are refused.

### Fixed
- **`OpenAICompatibleConfig.MaxRetries` documentation no longer promises retries for chat completions.** The value reaches the OpenAI-SDK services (embeddings, images, audio, model listing); this
  adapter's own chat HTTP client sends each request once, whatever the value (observed: `MaxRetries = 1` against a failing server sends one request). Documentation only - no behaviour change.

## 0.74.0 — 2026-10-29

### Fixed
- **Security: a provider built from a `ProviderDeclaration` no longer sends the machine's own credential to the declared address.**
  A declaration with no `ApiKey` (on Anthropic also one that carries its key in a header of its own) left the vendor SDK an empty
  credential slot, and the SDK filled it from the process environment — `ANTHROPIC_API_KEY` / `ANTHROPIC_AUTH_TOKEN`, and
  `GOOGLE_API_KEY` / `GEMINI_API_KEY` on Gemini — so a person's own key for that vendor went, as `Authorization: Bearer` or
  `x-goog-api-key`, to whatever third-party address they had declared. The declaration is now the whole credential decision
  (`ApiKey` null means no credential on the wire). The same holds for an `AnthropicConfig` / `GoogleAIConfig` whose `ApiKeyResolver`
  answers nothing: the SDK no longer searches the environment on its behalf, and the request carries the resolver's key or none.
  **Breaking** for a declaration that relied on the ambient key by leaving `ApiKey` unset: set `ApiKey`. Declarations already
  published as 0.73.0 may have exposed an environment key to their declared address — rotate it if that address is not the vendor's.
  An `AnthropicConfig` / `GoogleAIConfig` with neither a key nor a resolver still reads the environment, as documented.

### Removed
- **`IronHive.Core` no longer depends on `OpenTelemetry.Api`**: its telemetry uses `System.Diagnostics` (`ActivitySource`) only, and nothing in the package referenced OpenTelemetry types. A consumer that took `OpenTelemetry.Api` transitively through `IronHive.Core` must reference it themselves.

## 0.73.0 — 2026-10-28

### Added
- **A provider can be declared as data and turned into a client: `IronHive.Providers.Declarations`.** A `ProviderDeclaration` (`Id`,
  `Wire` - `OpenAIChatCompletions`, `OpenAIResponses`, `Anthropic` or `GoogleAI`, `BaseUrl`, `ApiKey`, `KeyHeader`/`KeyScheme`, `Headers`,
  per-model `Models` overrides of the wire and endpoint) is plain serialisable data a host stores (JSON, YAML, a database row);
  `ProviderClientFactory.Create(declaration, modelId)` returns the `IChatClient` and `CreateGenerator` the `IMessageGenerator`, applying each
  adapter's rules in one place: the base URL is the whole endpoint with its version segment (a trailing slash is ignored), the key goes where the
  declaration puts it (an OpenAI wire in `Authorization` with any scheme or in a header of its own; Anthropic as the vendor SDK's bearer key or in a
  gateway header; Gemini as `x-goog-api-key`, plus a gateway header when declared), and a setting the wire cannot carry (`x-api-key` or a
  non-Bearer `Authorization` on Anthropic, `Authorization` on Gemini) is an `ArgumentException` naming the provider instead of a silent drop.
  A host with an "add an endpoint" screen no longer keeps its own four-way switch over the adapters. The assembly sits above the Providers and
  references no Core.

## 0.72.0 — 2026-10-28

### Added
- **`MessageDoneReason.Paused` and `ContextExceeded`.** A turn the provider stopped before it was finished (Anthropic `pause_turn`) and a generation that ended because the context window was full (`model_context_window_exceeded`) are told apart from a finished turn and from `MaxTokens`. The message loop does not continue a `Paused` turn; it ends with that reason and resuming is the caller's decision. Through the M.E.AI adapter `ContextExceeded` is `ChatFinishReason.Length` and `Paused` is `new ChatFinishReason("pause_turn")`.
- **`MessageResponse.Warnings` (and the streaming done frame) report what the provider could not apply.** Thinking that is asked for but cannot be applied because `MaxTokens` leaves less than the provider's minimum thinking budget is no longer dropped silently: the response carries a `thinking_not_applied` warning (Anthropic, Google AI, OpenAI-compatible). `MaxTokens` is not raised for the caller. Through the adapter: `ChatResponse.AdditionalProperties[ChatClientAdapter.WarningsKey]`.

### Changed
- **Breaking** (observed values): an Anthropic `refusal` now reads `ContentFilter` (was `StopSequence`) and `pause_turn` reads `Paused` (was `EndTurn`); `model_context_window_exceeded` reads `ContextExceeded` (was `null`). A caller that compared `DoneReason` with `StopSequence`/`EndTurn` to detect these must compare with the new values.
- **Breaking** (behaviour): the Google AI provider throws `NotSupportedException` for `AllowParallelToolCalls = false` when tools are sent, instead of ignoring it (Gemini cannot be told to call one tool at a time; Anthropic, OpenAI and OpenAI-compatible honour it). Leave the property unset to accept parallel calls.
- **`InstructionsPlacement` documentation no longer promises that `SystemAppend` keeps the system prompt cached.** On a llama-server
  running a sliding-window-attention model (Gemma 3n/4 E-series) a change early in the prompt re-evaluates all of it (measured on Gemma 4
  E4B: 0 of 601 tokens cached under `SystemAppend`, 56 with `--swa-full`, 579 under `LeadingUserTurn`). Choose `LeadingUserTurn` there.
  No behaviour change.

### Fixed
- **Streamed tool calls on GPUStack no longer fail when the model fills a nullable parameter.** GPUStack's streaming tool-call
  parser ends the stream with `unhashable type: 'list'` when a parameter's schema has a type list (`"type": ["string", "null"]`,
  what a .NET optional nullable parameter exports). The GPUStack route now sends tool schemas with `"null"` taken out of every
  type list, at every depth; the tool's own schema and every other route are unchanged. A filled parameter cannot be sent as
  `null` on that route — leaving it out has the same meaning for an optional parameter. Removed when GPUStack accepts type lists.
- **An `ANTHROPIC_BASE_URL` that exists but is blank no longer breaks every Anthropic call.** The vendor SDK reads that variable itself
  and took a blank value (a CI template, a shell profile) as a base URL, so each request threw `UriFormatException` before it was sent.
  With no `BaseUrl` configured, a blank or unset variable now means the API root; a variable naming a gateway is still read by the SDK.

### Dependencies

- Re-pinned third-party packages: 2 .NET servicing pins (Microsoft.Extensions) 10.0.13 -> 10.0.14 (the 10.0.14 security servicing release); `Markdig` 1.4.2 -> 1.5.0.

## 0.71.0 — 2026-10-24

### Added
- **Per-request instructions can lead the last user turn on Chat Completions routes** — `InstructionsPlacement.LeadingUserTurn`
  puts `MessageGenerationRequest.Instructions` (`ChatOptions.Instructions`) at the head of the request's last user message, a
  blank line before its text, and leaves the system message to the prompt alone. Every chat template accepts it, and the
  prompt, the tool definitions and the earlier turns stay in the server's prefix cache when only the instructions change —
  including on templates that reject or drop a second system message (Gemma 3, the DeepSeek-R1 distills, gpt-oss). The
  conversation is not changed; a request with no user message falls back to appending to the system message.
- **`GpuStackConfig.InstructionsPlacement`** — the GPUStack config carries the placement too (it was missing in 0.70.0, so a
  GPUStack route could not opt in).

### Changed
- **Breaking: `OpenAICompatibleConfig.InstructionsAsSeparateSystemMessage` (bool) is now `InstructionsPlacement`** (enum:
  `SystemAppend` default · `SeparateSystemMessage` · `LeadingUserTurn`). Migration: `InstructionsAsSeparateSystemMessage = true`
  → `InstructionsPlacement = InstructionsPlacement.SeparateSystemMessage`.

### Dependencies
- Anthropic SDK 13.1.0 -> 13.3.0.

## 0.70.0 — 2026-10-24

### Fixed
- **Several System-role messages sent through `AsChatClient()` all reach the system prompt, in order.** Only the last one
  survived: a conversation that carried the prompt plus further system messages (project instructions, a scratchpad, a
  compaction summary) reached the provider without the prompt. They are now joined with a blank line between them.

### Changed
- **Breaking: per-request instructions (`ChatOptions.Instructions`) follow the system prompt and the tools instead of leading
  the request.** They reach the new `MessageGenerationRequest.Instructions` / `MessageRequest.Instructions` instead of being
  joined ahead of `System`, and each provider places them after the stable prefix: Anthropic as a second system block, Gemini
  as a second system part, OpenAI Responses as a developer message opening the input, Chat Completions at the end of the system
  message — or as a second system message with the new `OpenAICompatibleConfig.InstructionsAsSeparateSystemMessage` (for chat
  templates that render tools inside the first system turn). A prefix cache now reuses the prompt (and, where the wire allows,
  the tools) when only the instructions change. Instructions with no system prompt are the prompt, as before. Migration: text
  that must frame the system prompt belongs in the system prompt; a generator or middleware that reads `System` also reads
  `Instructions`.
- **Breaking: Anthropic requests carry the API key as `Authorization: Bearer <key>` instead of `x-api-key`** (Anthropic SDK 13;
  api.anthropic.com accepts both). `ApiKeyResolver` follows. A gateway in front of Anthropic that reads only `x-api-key` has to
  accept the Bearer form. Setting `ApiKey` (or `ApiKeyResolver`) **and** `AuthToken` now fails at construction with an
  `ArgumentException` naming both — the SDK takes one credential. Migration: keep one of them.
- **Breaking: a Gemini stream that carries an error event (`{"error":{"code":503,…}}`) fails with `ProviderHttpException` with
  that status** (`ServiceUnavailable` for an overload) instead of `ProviderResponseException` — Google.GenAI 1.27 raises the event.
  The text already streamed is kept. Migration: code that caught `ProviderResponseException` for this case catches
  `ProviderHttpException` (a transient status is now visible to retry logic).

### Dependencies
- **Anthropic SDK 12.60.0 → 13.1.0** (13.0.0 targets Anthropic API version 2026-10-21). `IronHive.Providers.Anthropic` builds its
  request messages through the 13.x message types; requests and responses are otherwise unchanged. An app that also references the
  Anthropic SDK directly moves to 13.x with this release.
- `Microsoft.Extensions.AI.Abstractions` / `.OpenAI` 10.10.1 -> 10.11.0, `Microsoft.Extensions.Resilience` 10.9.0 -> 10.11.0,
  `ModelContextProtocol` / `.AspNetCore` 2.2.0 -> 2.3.0, `OpenTelemetry.Api` 1.18.0 -> 1.20.1, `Google.GenAI` 1.24.0 -> 1.27.0,
  `Markdig` 1.3.2 -> 1.4.2, `dotenv.net` 4.0.2 -> 4.2.0. Test tooling: xunit.v3 4.0.2, MTP HangDump 2.5.1.

## 0.69.0 — 2026-10-23

### Changed
- **Breaking: content or a message a provider does not accept fails with `NotSupportedException` naming the provider and
  the type** ("OpenAI does not support user message content of type MyContent."), instead of `NotImplementedException`
  with "not supported yet". All four message generators, user and assistant content, unknown message roles, and Google
  AI's unmapped image/audio formats. `MessageContent` is unsealed, so a consumer's own content subtype is the usual cause.
  Migration: code that caught `NotImplementedException` from a generator catches `NotSupportedException`.

### Removed
- **Breaking: `MessageSerializer` (MessagePack helpers) is gone, and IronHive.Core no longer depends on MessagePack.**
  Nothing in the library used it. Migration: reference MessagePack directly.
- **Breaking: the RAG memory pipeline is gone from IronHive.Core and IronHive.Abstractions — `IHiveService.Memory` and
  `CreateMemoryWorkerFrom` no longer exist.** Removed with them: `IMemoryService`, `IMemoryCollection`, `IMemoryWorker`,
  `IMemoryPipeline`, the memory sources and targets (`TextMemorySource`, `FileMemorySource`, `WebMemorySource`,
  `VectorMemoryTarget`), `MemoryContext`, `SearchOptions`/`SearchMode`, `VectorSearchResult` (the collection search result),
  `MemoryWorkerBuilder`/`MemoryPipelineBuilder` and the pipelines (`TextExtractionPipeline`, `TextChunkingPipeline`,
  `DialogueExtractionPipeline`, `CreateVectorsPipeline`, `StoreVectorsPipeline`). IronHive.Core no longer depends on `HtmlAgilityPack`. `IHiveService.Files` stays. Migration: ingest
  and search documents with FluxIndex and FluxFeed.
- **Breaking: the YAML/JSON workflow engine is gone — `WorkflowFactory`, `WorkflowBuilder`, `WorkflowEngine<T>`,
  `WorkflowStepBuilder<T>` and the `IronHive.Abstractions.Workflow` types (`IWorkflow<T>`, `IWorkflowFactory`,
  `IWorkflowStep`, `WorkflowDefinition`, `WorkflowNode`, `WorkflowStepResult`, `WorkflowEventArgs`) no longer exist.**
  Agent YAML (`AgentCard.Workflow`, `CreateAgentFromYaml`) is unaffected. Migration: compose steps with the IronHive
  orchestrators (`SequentialOrchestrator`, `GraphOrchestratorBuilder`, …) or in your own code.
- **Breaking: the document parsers are gone — `services.AddFileParser()`, `IFileParserService`, `IFileParser`, the
  parsers (`PdfParser`, `WordParser`, `ExcelParser`, `PowerPointParser`, `ImageParser`), `FileParserService` and the
  parse results `FileBlock` (`TextBlock`, `ImageBlock`, `BinaryBlock`) no longer exist.** IronHive.Core no longer depends
  on `PdfPig` or `DocumentFormat.OpenXml`. Migration: parse documents with FileFlux.
- **Breaking: the local storages are gone from IronHive.Core — `AddLocalFileStorage`, `AddLocalVectorStorage`,
  `AddLocalQueueStorage`, `LocalFileStorage`, `LocalVectorStorage`/`LocalVectorConfig`, `LocalQueueStorage`/
  `LocalQueueConfig` (with its consumer and message types) and `SqliteVecInstaller` no longer exist.** IronHive.Core no
  longer depends on `Microsoft.Data.Sqlite` or `SQLitePCLRaw.bundle_e_sqlite3`. Migration: for document storage and
  search use FluxIndex (and FluxFeed); see the next entry for the storage packages.
- **Breaking: the storage packages and contracts are gone — `IronHive.Storages.Amazon`, `IronHive.Storages.Azure`,
  `IronHive.Storages.Qdrant` and `IronHive.Storages.RabbitMQ` are no longer published, and `IFileStorage`,
  `IFileStorageService`, `IVectorStorage` (with `VectorRecord`, `ScoredVectorRecord`, `VectorCollectionInfo`,
  `VectorRecordFilter`), `IQueueStorage`/`IQueueConsumer`/`IQueueMessage`, `IHiveServiceBuilder.AddFileStorage`,
  `AddVectorStorage`, `AddQueueStorage` and `IHiveService.Files` no longer exist.** Nothing in the library read a
  registered storage, and the last published versions of the four packages stay on nuget.org (marked deprecated).
  Migration: for documents and vectors use FluxIndex (and FluxFeed); for files, queues or a vector database, call the
  vendor SDK (AWS S3, Azure Storage, Qdrant, RabbitMQ) directly.
- **Breaking: `IronHive.Plugins.OpenAPI` is no longer published** (`OpenApiClientManager`, `OpenApiClient`,
  `OpenApiTool` and the `IOpenApiCredential` types). The last published version stays on nuget.org, marked deprecated.
  Migration: expose a REST API to an agent as an MCP server (`IronHive.Plugins.MCP`) or as `[FunctionTool]` methods.
  IronHive no longer depends on `Microsoft.OpenApi`, `JsonSchema.Net`, the AWS, Azure Storage, Qdrant or RabbitMQ clients.

### Dependencies
- `Anthropic` 12.53.0 -> 12.60.0 (IronHive.Providers.Anthropic).

### Fixed
- **The README no longer describes a name-based registry or claims Foundry Local is Python-only.** The one-line summary
  now names the builder and service surface the package has.

## 0.68.0 — 2026-10-20

### Changed
- **Breaking: the GPUStack provider calls the standard `/v1/` path, not `/v1-openai/`.** GPUStack documents its
  OpenAI-compatible API at `/v1/` and answers the same at both, so a GPUStack server sees no difference — and the same
  `GpuStackConfig` now also reaches an OpenAI-compatible gateway put in front of GPUStack, which knows only `/v1/`. The path
  is a new setting, `GpuStackConfig.Path` (leading and trailing slashes optional). Rerank stays at `/v1/rerank`. Migration:
  a GPUStack 0.x server with nothing at `/v1/` sets `Path = "/v1-openai/"`.

### Removed
- **Breaking: `HiveTelemetry.StartChatActivity`, `StartEmbeddingActivity`, `StartToolActivity` and `RecordTokenUsage` are gone.**
  No IronHive code ever called them, so a collector listening to the `IronHive` source never received a chat, embedding or
  tool span, or a `gen_ai.client.token.usage` point. The `IronHive` source carries what the orchestrators emit — agent and
  workflow spans and the operation duration and count metrics. Migration: for model-call spans add M.E.AI's
  `ChatClientBuilder.UseOpenTelemetry(…)` to the chat pipeline; IronHive.Agent's turn spans are on the `IronHive.Agent` source.

### Dependencies
- .NET runtime packages 10.0.12 -> 10.0.13 (the 10.0 servicing band; `Microsoft.Extensions.*` and their siblings move together).

## 0.67.0 — 2026-10-18

### Added
- **`SuggestionCollector` is public in `IronHive.Abstractions` (`IronHive.Abstractions.Messages`).** The suggestion
  protocol behind `MessageRequest.Suggestions` — `Prompt(system, options)` for the instruction, `Feed(text)` to take
  `<suggestion>` blocks out of answer text (whole or streamed), `Drain()` for the collected `Suggestion`s and the new
  `Flush()` for text held back at the end — so a loop other than `MessageService` (an `IChatClient` agent loop) offers the
  same suggestions without its own copy.

### Fixed
- **With `Suggestions` on, answer text ending in `<` (or in an unfinished `<suggestion` tag, or a block the model never
  closed) is kept.** The parser held such text back waiting for a tag and dropped it when the answer ended; both
  `GenerateMessageAsync` and the streaming call now return it as text.

## 0.66.1 — 2026-10-16

### Security
- **`IronHive.Core` requires `MessagePack` 3.1.12 (was 3.1.8).** MessagePack before 3.1.9 lets nested arrays exceed the
  buffer length limits (moderate, GHSA-qhrr-8q5h-9q3h, published 2026-10-15); a consumer whose build treats warnings as
  errors could not restore 0.66.0 once its audit data saw the advisory. Moving `IronHive.Core` to 0.66.1 moves MessagePack
  with it; no source change.

## 0.66.0 — 2026-10-16

### Added
- **`AsEmbeddingGenerator(modelId, dimensions)` reports the model's vector size.** The new overload (and the
  `EmbeddingGeneratorAdapter` constructor taking `dimensions`) sets `EmbeddingGeneratorMetadata.DefaultModelDimensions`, so
  consumers that size a vector store or check vectors from the metadata (vector indexes, semantic chunkers) need no
  separate dimension setting; every vector the model returns is checked against it and a different size throws. Without
  it the metadata reports no size, as before.

### Documentation
- **The guides' type listings match the types.** `docs/AGENTS.md` listed `MessageDoneReason` members that do not exist
  (`Stop`, `Length`, `Error` — the enum is `EndTurn`, `ToolCall`, `MaxTokens`, `ContentFilter`, `StopSequence`, `Unknown`);
  `docs/STORAGES.md` showed an `IVectorStorage` with other signatures (a collection name passed apart from its info, ids
  instead of a filter, a `VectorSearchResult` return); `docs/WORKFLOW.md` showed the planning interfaces' old shapes. Each
  listing is now checked against the real type in the docs test, so the next drift fails it. `MessageResponse` is shown with
  its settable properties (the guide had `init`), and `TaskPlan.Goal` as `required`.

## 0.65.1 — 2026-10-13

### Fixed
- **A streaming orchestration or message stream stops at the caller's cancellation.**
  `SequentialOrchestrator`/`GraphOrchestrator.ExecuteStreamingAsync` and the parallel message stream read their events
  through a channel, and the channel's reader looks at the token only while it waits. When the producer had run ahead,
  every event it had buffered still came after the caller cancelled, and the cancellation surfaced only after them. Now
  no event follows the cancellation.

### Documentation
- **The GPUStack provider guide's examples compile against the current API.** Message generation uses
  `hive.Messages.GenerateMessageAsync(new MessageRequest { … Messages = [Message.User(…)] })`, embeddings
  `hive.Embeddings.EmbedAsync(…)` and model listing `hive.Models.ListModelsAsync("gpustack")`; the old examples called the
  obsolete `GetMessageGenerator` / `GetEmbeddingGenerator`, a `UserMessage` type and a `GetModelCatalog` that do not exist.
  Every C# block of the README, the guides under `docs/` and the skill references (299 test cases over 23 documents)
  is now compiled by the test suite, each guide as a whole.
- **Storage and memory guides match the API.** The vector storage example uses `VectorRecord.VectorId` / `SourceId` /
  `Vectors` / `Payload` and `CreateCollectionAsync(VectorCollectionInfo { Name, … })` (it showed `Id` / `Vector` /
  `Content` / `Metadata` and a name argument); the `IQueueStorage` listing shows the current members (consumer callback,
  no queue-name argument); a custom memory pipeline is registered inside `CreateMemoryWorkerFrom`.
- **Setup, agent and plugin guides match the API.** `IFileParserService.ParseAsync(fileName, stream)` (the guide had the
  arguments the other way round and read `.Text` from every block — only `TextBlock` has text); an agent from JSON goes
  through `AgentService.CreateAgentFromJson` (there is no `CreateAgentFrom(AgentConfig)`); the `AgentCard` example no
  longer redeclares the library type; OpenAPI credentials are shown as `IOpenApiCredential` values.
- **Tool and workflow guides compile as whole documents.** The workflow guide declares the `MyContext` and `NotifyStep`
  it uses; the tool guides give each tool class its own name, show the supported return types as a compiling class, and
  no longer call helpers they never define (`SearchAsync`, `Evaluate`) or Dapper's `QueryAsync`.
- **Orchestration guides compile.** Speaker selection and termination are shown as `GroupChatOrchestratorBuilder` calls
  and typed `ISpeakerSelector` / `ITerminationCondition` / `IContextScope` values instead of loose expressions; the
  `IAgentOrchestrator` listing and its `AsAgent()` example are separate blocks.
- **Provider, service and storage guides compile.** The skill references' builder fragments start from `builder`; the
  service listings (`IMessageService`, `IEmbeddingService`, `IFileStorageService`, `IMessageMiddleware`) are separate from
  their usage, and the `IEmbeddingService` listing shows `EmbedBatchAsync` returning `EmbeddingResponse` (it showed
  `IEnumerable<EmbeddingResult>`); exception-filter examples sit in a `try`.

## 0.65.0 — 2026-10-13

### Changed
- **Breaking: listing models, generating images or videos, and speech calls fail like a message call.** `ListModelsAsync`
  on the Anthropic, OpenAI, OpenAI-compatible and Gemini model finders, the OpenAI and Gemini image generators, the Gemini
  video generator, and the OpenAI and Gemini audio processors (`GenerateSpeechAsync`, `TranscribeAsync`) now raise the same
  IronHive exceptions as the message generators (for example a `ProviderHttpException` 401 with the
  provider's sentence for an invalid key). Before, they let the SDK's own exception through. `FindModelAsync` still answers
  null for a model it cannot find or a server it cannot ask. Migration: catch `ProviderHttpException` / `HttpRequestException`
  instead of the SDK types around these calls.
- **Breaking: a Gemini error's `ErrorCode` is its machine-readable reason.** When the error carries a `google.rpc.ErrorInfo`
  detail, `ErrorCode` is that detail's `reason` (`API_KEY_INVALID`, `RATE_LIMIT_EXCEEDED`, …); otherwise it is still the
  status (`INVALID_ARGUMENT`, `RESOURCE_EXHAUSTED`). One status covers reasons that need different handling, for example an
  invalid key and a malformed request are both `INVALID_ARGUMENT`. Migration: code that compares a Gemini `ErrorCode` with a
  status string compares with the reason, or checks `StatusCode` for the coarse class.

### Fixed
- **An OpenAI SDK error whose body is not OpenAI's error shape says the body** (a proxy that answers in plain text). Before,
  the message was System.ClientModel's «Service request failed.» followed by a response dump.

## 0.64.0 — 2026-10-12

### Changed
- **Breaking: a provider failure's `Message` is the provider's sentence.** Before, Anthropic's `BillingException`,
  `RateLimitException` and `ContextOverflowException` carried the whole JSON error body as their message. OpenAI's carried the
  SDK's «HTTP 402 (type: code)» headline above the sentence, and Gemini's carried the SDK's «Details: …» lines after it. Now
  each message is `error.message`, the body itself only when it has no message (a gateway answering in plain text).
  Migration: code that parsed the JSON out of `Message` reads `ResponseBody` instead.
- **Breaking: every provider raises `ProviderHttpException` for an HTTP error with no more specific type** (an invalid key, an
  unknown model, a server error). Before, the Anthropic, OpenAI and Gemini providers let their SDK's own exception through.
  The SDK's exception is the `InnerException`, and `StatusCode`, `ErrorCode` and `RetryAfter` are set as on the
  OpenAI-compatible provider. The Gemini retired-key hint is a `ProviderHttpException` too (it was a `HiveException`), so it
  keeps the 401/403. Migration: catch `ProviderHttpException` (or `HttpRequestException`) by `StatusCode` instead of
  `AnthropicApiException` / `ClientResultException` / `Google.GenAI.ClientError`.
- **The OpenAI and Gemini embedding generators map errors the same way** as their message generators. They used to let SDK
  exceptions through.

### Added
- **`HiveException.ResponseBody` and `ProviderHttpException.ResponseBody`**: the provider's error answer as it arrived (the HTTP
  body, or the data of an error event inside a stream), for the fields beyond the sentence, such as a gateway's own.
  Gemini's SDK keeps no body, so it is null there.
- **`OpenAIErrors.TryMapHttp(Exception)`**: the `ProviderHttpException` for any HTTP error from your own OpenAI SDK client,
  with the sentence, code, body and retry hint (`retry-after-ms`, `Retry-After`).

## 0.63.0 — 2026-10-12

### Added
- **The Anthropic provider caches prompts.** Every request now carries a top-level `cache_control` (automatic caching), so the API
  places a breakpoint on the last cacheable block. The next request that repeats the prefix (the next tool round or turn) reads
  it at the cache-read rate. Measured: the second of two requests sharing a ~17k-token prompt read 17,115 cached tokens, where
  before it read 0. `AnthropicConfig.PromptCaching` chooses `FiveMinutes` (the default), `OneHour` or `Off`.
  **Default change**: cache writes cost 1.25× input (5 min) and reads 0.1×. A host whose requests never repeat a prefix within
  the lifetime pays more for input and should set `Off`.
- **The Anthropic provider reports how much of the output was thinking.** `MessageTokenUsage.ReasoningTokens` (and so
  M.E.AI `UsageDetails.ReasoningTokenCount`) now carries `output_tokens_details.thinking_tokens` on the buffered and the
  streamed path. `OutputTokens` already included the thinking, as Anthropic bills it; the new value is the part of it.

### Changed
- **`PlanStep.Index` and `PlanStep.DependsOn` are documented.** `Index` is the step's number, unique within its plan (a
  planner numbers steps by 1-based position), and `DependsOn` lists the `Index` of each step that must succeed first.
- **The nuget.org «Release Notes» of every package link to the GitHub release of its version**, whose notes are this CHANGELOG's section for that version.

## 0.62.0 — 2026-10-11

### Added
- **`ToolOutput.ToText()` turns a tool result into one string.** Text blocks are joined with newlines. Every other block
  becomes `[image content omitted]` (named by its kind), or whatever the optional `describeNonText` delegate returns. It is
  for places that carry text only: a text stream, or a provider whose tool-result wire is a plain string. The OpenAI
  (Responses) and OpenAI-compatible (Chat Completions) generators now use it, and their wire text is unchanged.

### Changed
- **The packages from this repository depend on each other at exactly the same version** (`[x.y.z]`), not a floor.
  A consumer that moves one of them while a family member it depends on resolves at an older version now gets restore warning NU1608 naming
  the pair (an error where warnings are errors) — before, the mixed versions restored silently and could fail at run time.
  A member that reaches you only through another package's floor is not covered: pin every member you load and move them together.

### Fixed
- **A provider's connect timeout ends the connect step even when an attempt is slow to cancel.** The address race
  (`ProviderConnect`) waited for one of its attempts to finish after every address had started; an attempt that observed
  its cancellation late held a refused or unreachable connect past the timeout (seen as 14 s against 2 s on a loaded
  machine). The race now also wakes on the caller's cancellation.

## 0.61.0 — 2026-10-10

### Added
- **A mid-stream provider failure says which HTTP error it is.** `ProviderResponseException.EquivalentStatusCode` is the
  status the vendor documents for the same error outside a stream: Anthropic `overloaded_error` 529, `api_error` 500,
  `invalid_request_error` 400 (every documented type), OpenAI `server_error` 500, and a numeric status an OpenAI-compatible
  server writes in `code`. A caller that classifies HTTP failures by status (retry, fall back, give up) can treat both forms
  of one error alike. Null when no status is documented or the stream ended without an error.

### Changed
- **Breaking: a cancelled OpenAPI tool call throws.** `OpenApiTool.InvokeAsync` tries its servers in turn; a caller that
  cancelled between two of them got `ToolOutput.Failure("Request failed on all servers …")`, which an agent reports to
  the model as a tool failure. It now throws `OperationCanceledException`. Migration: a caller that read the failure
  output to detect cancellation catches the exception instead.

### Fixed
- **A Chat Completions stream that ends with `data: [DONE]` is a finished answer, `finish_reason` or not.** 0.60.0 threw
  `ProviderResponseException` for a stream that sent `[DONE]` but no `finish_reason` (some gateways and test servers omit
  it); now its done reason is `ToolCall` when tool calls arrived, else `EndTurn`. A stream that closes with neither is
  still cut off and throws. Nothing after `[DONE]` is read.
- **A dequeue cancelled while reading a message no longer dead-letters it.** `LocalQueueStorage.DequeueAsync` moved the
  message it had locked to the dead messages when the read was cancelled; it now returns it to the queue and rethrows.

## 0.60.0 — 2026-10-10

### Added
- **Usage reports what the vendors price differently.** `MessageTokenUsage.CacheWriteInputTokens` (input written to the
  prompt cache: Anthropic `cache_creation_input_tokens`, OpenAI `cache_write_tokens`), `CacheWritesByTtl` (Anthropic's
  5-minute / 1-hour split, as `CacheWriteTokens(Ttl, Tokens)`) and `ReasoningTokens` (OpenAI `reasoning_tokens`, Gemini
  `thoughtsTokenCount`), each null when the provider does not report it; `MessageTokenUsage.Add` sums them. The
  M.E.AI adapter fills `UsageDetails.ReasoningTokenCount` and
  `AdditionalCounts[ChatClientAdapter.CacheWriteInputTokenCountKey]`.
- **Model lists carry the limits the server reports.** `OpenAIModelFinder` (pointed at a gateway) and
  `OpenAICompatibleModelFinder` read `context_length`, `context_window`, `max_context_length`, `max_output_tokens`,
  `max_completion_tokens` and OpenRouter's `top_provider` beside vLLM's `max_model_len`; `AnthropicModelFinder` reads
  `max_input_tokens` and `max_tokens`. An entry with a limit is a `LanguageModelCard` (`ContextWindow`,
  `MaxOutputTokens`).
- **Every IronHive provider exception carries the vendor's own error code.** `HiveException.ErrorCode` (so
  `BillingException`, `RateLimitException`, `ContextOverflowException`, `ProviderResponseException`) and
  `ProviderHttpException.ErrorCode` hold the code the provider or a gateway in front of it sent — OpenAI `error.code`
  (else `error.type`), Anthropic `error.type`, Gemini `status` — or null. Two refusals of the same type can need
  different handling: an exhausted balance (`insufficient_quota`) against a spending limit (`billing_hard_limit_reached`,
  or a gateway's per-key budget code).

### Changed
- **Breaking: more refusals are classified.** An HTTP 402 from the Anthropic provider is a `BillingException` whatever
  the body says (a gateway answers in its own shape; before, only `billing_error` was). OpenAI `billing_hard_limit_reached`
  and `billing_not_active` are `BillingException`. On the Gemini provider every 429 is a `RateLimitException` (before,
  only one with `RESOURCE_EXHAUSTED`), and a 429 that says `insufficient_quota` is a `BillingException`. Migration: code
  that caught the SDK exception for these cases catches the IronHive type.
- **Breaking: a stream that fails after it started now throws instead of ending like a completed response.** An error
  the vendor sends inside the stream — OpenAI Responses `error` / `response.failed`, a Chat Completions
  `data: {"error": …}` line, an Anthropic `event: error` such as `overloaded_error` — and a stream that ends without the
  vendor's completion signal (`response.completed`, `finish_reason`, `stop_reason`, Gemini `finishReason`) used to end
  the stream silently (Responses `error`, Chat Completions, Gemini), as an unclassified `InvalidOperationException`
  (Responses `response.failed`) or as the Anthropic SDK's own exception. Each now throws the same exception the
  non-streaming call would: `BillingException`, `RateLimitException` or `ContextOverflowException` (status null), and
  otherwise the new `ProviderResponseException` with the vendor's `ErrorCode`. The text streamed before the failure is
  still delivered. A buffered OpenAI response that comes back failed throws the same type (it was an
  `InvalidOperationException` «OpenAI API Error: …»), and a Gemini response with no candidate and no prompt block throws
  `ProviderResponseException` instead of `InvalidOperationException`. Migration: catch `ProviderResponseException` (or
  `HiveException`) where you consume a response; code that caught `InvalidOperationException` («Streaming error: …»,
  «OpenAI API Error: …») or `HttpRequestException` for GPUStack's `error:` line catches the typed exception instead.
- **Breaking: `StreamingMessageErrorResponse` (`message.error`) is removed.** Only the OpenAI provider produced it, and
  `MessageService` and `ChatClientAdapter` turned it into an exception anyway; every provider now reports a stream
  failure by throwing. Migration: drop the `case StreamingMessageErrorResponse` branch and handle the exception.
- **A Gemini `HttpOptions.BaseUrl` written with a trailing slash works.** `https://gateway.example/` reached
  `https://gateway.example//v1beta`; trailing slashes are now dropped.
- **A Gemini prompt the safety filter blocks is a finished response with `DoneReason = ContentFilter` on both paths.**
  The stream used to end with no reason and the buffered call threw «No candidates in response.».
- **Breaking: a cancelled orchestration throws `OperationCanceledException` instead of returning a failed
  `OrchestrationResult`.** `ParallelOrchestrator`, `GroupChatOrchestrator`, `HandoffOrchestrator` and
  `HubSpokeOrchestrator` turned the caller's cancellation into a failed result carrying the cancellation's message,
  unlike `SequentialOrchestrator` and `GraphOrchestrator`. The orchestrator's own `Timeout` is still a
  failed result. Migration: catch `OperationCanceledException` around `ExecuteAsync` if you relied on the failed result.

## 0.59.1 — 2026-10-09

### Fixed
- **`BillingException.StatusCode` carries the status the provider answered with** (402; 429 for OpenAI
  `insufficient_quota`; 400 for Anthropic's older credit-balance refusal; null for an error line inside a stream).
  0.59.0 turned a 402 from an OpenAI-compatible server — before, a `ProviderHttpException` (an `HttpRequestException`
  with `StatusCode` 402) — into a `BillingException` without a status, so code that read the status off the refusal
  lost it.

## 0.59.0 — 2026-10-09

### Added
- **An account that cannot pay is a `BillingException` on every provider.** HTTP 402 Payment Required (any server or
  gateway), OpenAI `insufficient_quota` and Anthropic `billing_error` / «credit balance is too low» now arrive as
  `IronHive.Abstractions.Exceptions.BillingException`, so an application can tell «top up the account» apart from «wait
  and retry» without parsing messages. `OpenAIErrors.TryMapBilling(ex)` gives the same mapping to a caller with its own
  OpenAI SDK client.

- **Per-call HTTP headers on every provider.** `MessageGenerationRequest.Headers` (and `MessageRequest.Headers`,
  `AgentInvokeOptions.Headers`, `ChatOptions.AdditionalProperties[ChatClientAdapter.RequestHeadersKey]`) sends extra
  headers on that call only — buffered, streaming and token-count calls — on top of the configuration's `Headers`, the
  request value winning for a shared name. For what a gateway reads per call (an attribution tag, a session or trace
  id) when one client serves many callers. A header naming the credential is refused, as in the configuration.
  `ProviderRequestHeaders.ResolveRequest` applies that rule.

### Changed
- **Breaking: OpenAI `insufficient_quota` is no longer a `RateLimitException`.** It arrives as HTTP 429, but waiting does
  not restore an exhausted balance or quota, which is what `RateLimitException` promises; `OpenAIErrors.TryMapRateLimit`
  returns null for it. Migration: code that caught `RateLimitException` to detect an exhausted quota catches
  `BillingException`.
- **Breaking (not noted at release): an HTTP 402 from an OpenAI-compatible server is no longer a `ProviderHttpException`.**
  It is a `BillingException`, which is not an `HttpRequestException`. Migration: code that matched
  `HttpRequestException { StatusCode: 402 }` catches `BillingException` (its `StatusCode` from the next release).

## 0.58.0 — 2026-10-07

### Changed
- **Breaking (telemetry): a failed orchestration step's span carries `error.type` and the Error status, and no longer
  `exception.type`, `exception.message` or `exception.stacktrace` attributes.** This is the shape Microsoft.Extensions.AI
  gives its GenAI spans (`error.type` = the exception's full type name, status description = its message), so one span
  processor rule now covers every layer of a trace. The stack trace added kilobytes to every failed span and the
  message was already the status description. Migration: a query or alert on `exception.type` reads `error.type`.

### Added
- `HiveTelemetry.Attributes.ErrorType` (`error.type`).
- A test over every shipped `[LoggerMessage]` template keeps user, model and tool text out of log messages (none found).

## 0.57.0 — 2026-10-07

### Fixed
- **A thinking request whose `MaxTokens` is smaller than its effort's budget gets an answer.** Reasoning and answer share
  the output cap, and the OpenAI-compatible provider sent the effort's budget unchanged (Medium 1,024 with `MaxTokens`
  256), so the reasoning spent the whole cap and every answer was empty. The budget is now fitted inside `MaxTokens`: a
  quarter of the cap, at least 256 tokens, is left for the answer, and when nothing is left for thinking the request turns
  reasoning off (`enable_thinking` false, budget 0, `reasoning_effort` none) — a short answer instead of none.
- **Gemini 2.5 fits its `thinkingBudget` inside `maxOutputTokens` the same way.** Thoughts count against the cap, so
  Low (4,000) under a 1,000-token cap returned no text. Below 512 (the smallest budget every 2.5 model accepts) thinking
  is turned off where the model allows it, 128 on Pro.

### Changed
- **Anthropic's budget models use the same rule.** The budget was halved only when it reached `max_tokens`, so a cap
  just above it (Low 4,000 · `MaxTokens` 4,100) left 100 tokens to answer in; it now keeps a quarter of the cap (3,075).
  Below the vendor minimum (1,024) thinking stays off, as before.

### Added
- **`ThinkingBudget.FitWithin(budget, maxTokens)`** (`IronHive.Abstractions.Messages`) — the rule every provider applies,
  public so a caller that sets its own budget through `ExtraBody` can fit it the same way.

## 0.56.0 — 2026-10-07

### Added
- **Anthropic streams a tool call's arguments as they are written when asked.** New
  `MessageGenerationRequest.StreamToolArguments` (default `false`); `ChatClientAdapter` sets it when the request carries
  `StreamToolArgumentsKey`. The Anthropic provider then marks every tool sent with `eager_input_streaming`. Before, the
  API buffered and validated each tool input and sent a long argument in one piece at the end of the call, so
  `FunctionCallDeltaContent` arrived all at once. The server no longer validates such input: a call can arrive as invalid
  JSON or cut off at the token limit, and it is parsed and refused as an unparseable call as before. Chat Completions and
  Responses already stream fragments; Google AI sends calls whole.

## 0.55.1 — 2026-10-06

### Fixed
- **A thinking budget now reaches llama.cpp servers (incl. GPUStack).** The OpenAI-compatible provider sends the
  budget it picks for `ThinkingEffort` as `reasoning_budget_tokens` and `thinking_budget_tokens` (llama.cpp) as well as
  `thinking_token_budget` (vLLM). Before, llama.cpp ignored the budget, so a thinking model could spend the whole output
  cap on reasoning and end the turn with no answer. A field the caller sets through `ExtraBody` still replaces the
  library's value for that name.

## 0.55.0 — 2026-10-06

### Added
- **Tool-call arguments can stream while the model writes them.** With
  `ChatOptions.AdditionalProperties[ChatClientAdapter.StreamToolArgumentsKey] = true`, `ChatClientAdapter`'s streaming
  response also yields `FunctionCallDeltaContent` (`CallId`, `Name` on the first piece, `ArgumentsFragment` — the provider's
  raw partial JSON) for Chat Completions, Responses and Anthropic. The complete `FunctionCallContent` follows as before.
  Off by default: generic `IChatClient` middleware does not know the new content type. Fragments that come back in chat
  history are not sent to the provider.

## 0.54.0 — 2026-10-06

### Removed
- **Breaking: public types that nothing used are removed.** No code path in this library constructed, returned or accepted them, and no implementation existed where they were interfaces. Code that never named them is unaffected; code that did can delete the reference - there was no behaviour behind it.
  Removed: `IPromptProvider` and `SystemPromptProvider` (a Scriban template renderer nothing called), which also drops the `Scriban` dependency from `IronHive.Core`; and `DateTimeJsonConverter`.

## 0.53.1 — 2026-10-06

### Fixed
- **Breaking** (released as a patch) — **cancelling a call now cancels it.** 11 method(s) that take a `CancellationToken` caught every exception to
  return a fallback (`null`, an empty result, a failure value) or to log and continue, and treated the caller's own
  cancellation the same way. They now let the caller's `OperationCanceledException` through; other failures behave
  as before. For example, `FindModelAsync` on the OpenAI, Anthropic and Google AI finders returned `null` («no such model») for a lookup the caller cancelled.
  Migration: code that relied on a cancelled call returning `null`, an empty result or a failure value now
  receives `OperationCanceledException` — catch it where a cancellation is expected.

## 0.53.0 — 2026-10-05

### Changed
- **Breaking:** `IMemoryWorker.StartAsync` and `StopAsync` take a `CancellationToken` (optional). A canceled
  `StopAsync` stops waiting for running memory tasks and cancels them, as `force: true` does — the hosted-service
  convention for a stop that runs out of time. Implementations of `IMemoryWorker` add the parameter.
- `LocalQueueStorage.RestoreAsync<T>` takes an optional `CancellationToken`.

## 0.52.0 — 2026-10-05

### Added
- **An HTTP error from the OpenAI-compatible client keeps the server's retry hint.** Every status other than 429 and a
  context-window overflow now throws `ProviderHttpException` (`IronHive.Abstractions.Exceptions`): an
  `HttpRequestException` with the same `StatusCode`, plus `RetryAfter` from `Retry-After` (seconds or an HTTP date) or
  `retry-after-ms`. A 503 from a busy self-hosted server (vLLM, llama-server, a gateway shedding load) was a bare
  `HttpRequestException` and the hint was lost, so a caller could not tell "wait a second" from "go elsewhere".
  Embeddings from the same client throw it too. Code that catches `HttpRequestException` by status is unaffected; a
  test asserting the exact type `HttpRequestException` sees the subclass.

### Changed
- **Breaking:** `FunctionTool`, `FunctionToolFactory`, `FunctionToolAttribute` and `FromServicesAttribute` moved from
  `IronHive.Core` (`IronHive.Core.Tools`) to `IronHive.Abstractions` (`IronHive.Abstractions.Tools`). A package that
  only turns methods into tools no longer needs `IronHive.Core` and the dependencies it brings (OpenXml, PdfPig,
  SQLite, Scriban, …). Migration: `using IronHive.Core.Tools;` → `using IronHive.Abstractions.Tools;` (type names
  unchanged; keep the old using if you also use `ToolCollection`, which stays in Core).

## 0.51.1 — 2026-10-05

### Fixed
- **The GoogleAI «two timeouts set» exception message is plain ASCII** (it carried an em dash). A convention test now
  scans every IronHive assembly's log templates and exception messages for non-ASCII text, replacing two tests that
  looked for Hangul only.

### Dependencies
- Microsoft.Extensions.DependencyInjection(.Abstractions), Microsoft.Extensions.Logging.Abstractions,
  Microsoft.Extensions.Http and Microsoft.Data.Sqlite 10.0.12 servicing (from 10.0.11).

## 0.51.0 — 2026-10-05

### Added
- **`StreamIdleTimeout` on every provider config (`OpenAIConfig`, `OpenAICompatibleConfig`, `GpuStackConfig`,
  `AnthropicConfig`, `GoogleAIConfig`, `VertexAIConfig`): a streamed response that stays silent longer than the budget —
  before its first event, or between two events — ends with `TimeoutException` whose message names the stream idle
  timeout.** A whole-request deadline cannot separate a slow stream from a dead one; the gap between reads can. Default
  is no limit; buffered requests are unaffected. On the Chat Completions path any line, a keep-alive included, counts as
  the stream being alive. The shared implementation is `ProviderStreams` (`IronHive.Abstractions.Http`).
- `Timeout` on `OpenAICompatibleConfig` and `GpuStackConfig`, carried to the client like `ConnectTimeout` — those two
  configs had no request timeout at all.

### Changed
- **`OpenAIConfig.Timeout` left at its default now means no limit on the Responses client too.** The SDK applied its own
  100-second limit to every network operation, each read of a stream included. The Anthropic client likewise no longer
  inherits the SDK's 10-minute default. Both now follow the documented default.
- `OpenAIConfig.Timeout` documents what it does on a streaming call: on the Chat Completions path it bounds the wait for
  the response to start, not the stream.

### Dependencies
- Microsoft.Extensions.AI.Abstractions 10.10.1, Microsoft.Extensions.AI.OpenAI 10.10.1 (from 10.7.0), OpenAI 2.14.0,
  Google.GenAI 1.24.0.

## 0.50.0 — 2026-10-04

### Added
- **`ApiKeyPlacement` on `OpenAIConfig`, `OpenAICompatibleConfig` and `GpuStackConfig`: an OpenAI-wire endpoint behind a
  gateway that wants `Authorization: Basic <key>`, a bare `Authorization: <key>`, or the key in its own header (such as
  `api-key`) is configured through the key slot.** The new `CredentialPlacement` (`IronHive.Abstractions.Http`) names
  the header and the scheme; the default, `CredentialPlacement.Bearer`, is today's `Authorization: Bearer <key>`. Both
  request paths (the vendor SDK, and the package's own Chat Completions/embedding/rerank client) send the configured
  form, a key placed in another header is no longer also sent as a bearer, `ApiKeyResolver` follows the placement, and
  it works with an injected `HttpClient`. `Headers` refuses `Authorization` and the placement's header, as before.

## 0.49.0 — 2026-10-04

### Added
- **`CarryImageToolResultsAsUserMessage` on `OpenAICompatibleConfig` and `GpuStackConfig` (default off): an image a
  tool returns reaches a vision model behind an OpenAI-compatible server.** A Chat Completions `tool` message holds
  text only and those servers refuse an image part there, so the image was replaced by a note. Turned on, the tool
  message keeps its text and names each image, and one `user` message after the round's tool messages carries the
  images as `image_url` parts, each introduced by the tool call that returned it. Off, the wire is unchanged.

### Fixed
- `OpenAICompatibleMessageGenerator` built its inner generator in two places (at construction and when a resolver
  yields a new endpoint or key); they are one now, so a setting cannot be carried by one and lost by the other.

## 0.48.0 — 2026-10-03

### Added
- **`ChatOptions.AllowMultipleToolCalls = false` reaches the provider.** The `IChatClient` bridge dropped it silently,
  so a caller asking for one tool call per turn got the provider's default (parallel calls). It is now carried as
  `MessageGenerationRequest.AllowParallelToolCalls` and sent as `parallel_tool_calls` (OpenAI Responses and
  OpenAI-compatible Chat Completions) or `tool_choice.disable_parallel_tool_use` (Anthropic), only when tools are sent.
  Unset sends nothing, as before. The Gemini API has no such control and ignores it.

### Changed
- **Spans and metrics use the current OpenTelemetry GenAI names.** `HiveTelemetry` tagged the provider as
  `gen_ai.system` (deprecated, replaced by `gen_ai.provider.name`), named tool spans `tool_call` (the convention's
  operation is `execute_tool`), embedding spans `embedding` (`embeddings`) and orchestration spans `orchestration`
  (`invoke_workflow`), and wrote the tool call id as `gen_ai.tool.call_id` (`gen_ai.tool.call.id`). A backend that
  keys on the convention now reads IronHive spans without a mapping. **Breaking** — **Migration:** dashboards or
  queries on the old names switch to the new ones; code that used the constants renames
  `Attributes.GenAiSystem` → `GenAiProviderName`, `Operations.Embedding` → `Embeddings`, `Operations.ToolCall` →
  `ExecuteTool`, `Operations.Orchestration` → `InvokeWorkflow`, and the `system:` argument of `RecordTokenUsage` /
  `RecordOperationDuration` / `StartChatActivity` / `StartEmbeddingActivity` → `providerName:`.

## 0.47.0 — 2026-10-02

### Fixed
- **A turn cut off at the output limit ends the call instead of being sent again.** `MessageService` started another
  turn for every stop reason except end-of-turn and stop sequence. A turn cut off at `MaxTokens` (or stopped for
  `ContentFilter` / `Unknown`) with no tool call to run therefore went round again: a reasoning-only turn re-sent the
  identical request up to `MaxTurns` (50) times and ended with an empty answer, and a turn with partial text replayed
  it — a chat-completion server reads it as a finished answer and starts another, Anthropic continues it as a prefill —
  so one call could produce up to `MaxTurns` times the `MaxTokens` the caller set, or grow until the model's context
  window rejected it. The loop now continues only when a tool call awaits execution, so its result is the new content
  of the next request. The response's `DoneReason` is `MaxTokens`, so a caller sees the truncation; **Migration:** a
  caller that relied on Anthropic continuing a long answer raises `MaxTokens` instead. A truncated turn that still asked for a
  tool runs it and continues, as before.

## 0.46.1 — 2026-10-02

### Fixed
- **`FindModelAsync` finds a model on vLLM and llama.cpp's server.** The OpenAI Compatible and GPUStack finders asked
  for `GET /v1/models/{id}`, a route those servers do not have, so the call returned null on exactly the servers that
  report a context length. It now looks the model up in the list and returns the same card `ListModelsAsync` does
  (with `ContextWindow` when the server reports it). Ids are compared ordinally.
- **A server that is down is reported as refused, not as a timeout, on Windows.** The OpenAI Compatible and GPUStack
  providers' default `ConnectTimeout` was 2 s — exactly how long Windows takes to report a refused connection, so the
  timeout won and every refusal read as "could not be established within the configured ConnectTimeout". The default is
  now 3 s (other providers use 5 s); an unreachable host still fails over within it.

## 0.46.0 — 2026-10-02

### Added
- **An OpenAI-compatible server's context length reaches the model card.** `ListModelsAsync`/`FindModelAsync` of the
  OpenAI Compatible and GPUStack providers return a `LanguageModelCard` with `ContextWindow` set when the server lists
  the context it accepts (vLLM `max_model_len`); other entries stay plain `ModelCard`s. New
  `OpenAICompatibleModelFinder`, registered by `AddOpenAICompatibleProviders` and `AddGpuStackProviders`. llama.cpp's
  `meta.n_ctx_train` is not read — it is the training context, not what the server was started with.
- **`MaxRetries` on the OpenAI, OpenAI-compatible and GPUStack configurations.** The number of times the SDK resends a
  failed request (transport failure, 408, 429, 5xx), with the same meaning `AnthropicConfig.MaxRetries` already had.
  Null keeps the SDK default (3 retries, so up to 4 requests); 0 sends one request — for a connection check that must
  answer promptly, or a caller that retries itself (`RetryMiddleware` would otherwise multiply the SDK's retries). The
  compatible and GPUStack configurations pass it to every configuration they convert to.

### Fixed
- **Packages now carry the license text.** Each `.nupkg` includes `LICENSE` next to the `MIT` expression,
  so an application that ships third-party notices can copy the copyright line from the package.

## 0.45.4 — 2026-10-01

### Dependencies

- `Anthropic` 12.46.0 → 12.53.0.

## 0.45.3 — 2026-09-30

### Changed

- **Documentation comments describe behaviour only.** Comments no longer refer to internal tracking or planning records.

## 0.45.2 — 2026-09-30

### Fixed

- **A tool result reaches the model with its own call when a later turn reuses the tool call id.** Small and local
  models often send the same call id (`c1`) on every turn; the `IChatClient` adapter matched results to calls by id
  alone, so every call of that id carried the last result and the earlier results were silently lost. Each
  `FunctionResultContent` now pairs with the nearest preceding call of its id, and same-id calls within one turn are
  answered in the order they were made. A result with no unanswered preceding call no longer replaces an earlier one.

## 0.45.1 — 2026-09-29

### Fixed

- **The OpenAI-compatible provider reads a `null` token log probability as a zero probability.** JSON has no −∞, and
  llama.cpp server writes a zero-probability `top_logprobs` candidate's log probability as `null`; the response then
  failed to deserialize and the whole completion was lost. A `null` logprob — of an alternative or of the chosen token —
  now reads as `double.NegativeInfinity`, buffered and streamed.

## 0.45.0 — 2026-09-28

### Fixed

- **The OpenAI (Responses) provider honours `StopSequences`.** The Responses API has no `stop` parameter, and the
  provider dropped the stop sequences without a word, so output ran past them. The provider now ends the output at the
  first stop sequence itself: the sequence and everything after it (text and tool calls) are not returned, and
  `DoneReason` is `StopSequence`. A stream holds back the last (longest stop sequence − 1) characters of text until they
  cannot start a match. The server still generates past the stop, so `TokenUsage` can count more output tokens than the
  text returned.
- **The packages carry the README**, so their nuget.org page shows it.

## 0.44.0 — 2026-09-28

### Changed

- **The OpenAI (Responses) provider asks OpenAI not to store requests (`store: false`).** The Responses API stores every
  response and its input by default, readable later through `GET /v1/responses/{id}` and the dashboard logs. IronHive
  keeps the conversation on the client and sends the whole history every turn, so the stored copy served nothing. Every
  request now sends `store: false`. Responses are no longer retrievable from OpenAI after the call.

### Fixed

- **Reasoning carries over between turns on the OpenAI (Responses) provider.** The provider received each reasoning
  item's encrypted content (`ThinkingMessageContent.Signature`) but sent earlier reasoning back as summary text only.
  It now sends the encrypted content back. That is how a reasoning model continues its reasoning across a tool call when
  nothing is stored.

### Removed

- **Breaking: `PreviousId` on `MessageRequest`, `MessageGenerationRequest` and `AgentInvokeOptions`.** No provider ever
  read it. It was carried as far as the request and dropped there, and with requests no longer stored it could not
  work anyway. Delete the assignment; the conversation continues from the messages you send.

## 0.43.1 — 2026-09-28

### Fixed

- **An OpenAI-compatible refusal keeps its HTTP status.** When a server answered a chat completion with a non-2xx status
  and an error shape IronHive does not map (for example `404` for an unknown model), the provider threw an
  `HttpRequestException` whose `StatusCode` was null. It now carries the response's status, so a caller can tell a bad
  key (401), an unknown model (404) and an overloaded server (5xx) apart. The OpenAI and Anthropic providers already
  kept it.
- **A server error is never mapped as a context overflow.** llama.cpp answers a failed context shift with
  `500 "… exceeds the available context size"`. `OpenAIErrors.TryMapContextOverflow` and the OpenAI-compatible provider
  turned that into a `ContextOverflowException`, which a caller treats as final. The server's own fault may clear on
  retry, so a 5xx now stays an ordinary failure (`HttpRequestException` with its status, or the SDK's exception).
- **`ContextOverflowException.RequestTokens` reads OpenAI's Chat Completions sentence** ("… your messages resulted in
  9000 tokens"). Before, only "you requested N tokens" was read, and this shape left the request size null.

## 0.43.0 — 2026-09-28

### Added

- **`OpenAIErrors` (`IronHive.Providers.OpenAI`) maps OpenAI SDK errors to `ContextOverflowException` and
  `RateLimitException` for callers that use their own SDK client.** A host that calls an OpenAI-compatible server
  through the OpenAI SDK directly, or through `Microsoft.Extensions.AI.OpenAI`'s `IChatClient`, can now write
  `catch (Exception ex) when (OpenAIErrors.TryMapContextOverflow(ex) is { } overflow)` instead of matching server
  messages itself. It recognizes llama.cpp `exceed_context_size_error` and OpenAI / vLLM `context_length_exceeded`,
  reads the error body the SDK kept, and finds the SDK exception inside a wrapping exception. `TryMapContextOverflow(string)`
  covers a bare message (a mid-stream `error` event); `TryMapRateLimit(Exception)` maps HTTP 429 with `retry-after`.
  The OpenAI and OpenAI-compatible providers now use this same recognition, so the spellings live in one place.
- **`ContextOverflowException.RequestTokens`: the rejected request's token count, when the provider states it.**
  Filled by the OpenAI-compatible (llama.cpp `n_prompt_tokens` or its message, vLLM "you requested N tokens"),
  OpenAI, Anthropic ("N tokens > M maximum") and Gemini ("input token count (N)") mappings. With `ContextWindow` it
  tells how far over the window a request was.

### Changed

- The OpenAI provider (Responses API path) now also recognizes the llama.cpp overflow spelling, which only the
  OpenAI-compatible provider knew before.

## 0.42.0 — 2026-09-27

### Changed

- **Breaking — the Microsoft.Extensions.AI bridge is its own package, `IronHive.Extensions.AI`, and no longer needs
  `IronHive.Core`.** `ChatClientAdapter`, `EmbeddingGeneratorAdapter`, `AIToolAdapter`, `AsChatClient` and
  `AsEmbeddingGenerator` moved from `IronHive.Core` (namespaces `IronHive.Core.Microsoft` / `IronHive.Core.Extensions`)
  to `IronHive.Extensions.AI` (same namespace). It depends only on `IronHive.Abstractions` and
  `Microsoft.Extensions.AI.Abstractions`, so a host that uses a provider as an `IChatClient` no longer ships Core's
  document, SQLite (native), MessagePack and template stack. `IronHive.Core` no longer references
  `Microsoft.Extensions.AI.Abstractions`.
  Migration: add a reference to `IronHive.Extensions.AI` and replace `using IronHive.Core.Microsoft;` /
  `using IronHive.Core.Extensions;` (for the two `As…` methods) with `using IronHive.Extensions.AI;`.
- The adapter's per-request tool set (`MessageGenerationRequest.Tools`) is now a read-only snapshot in the caller's
  order; before, it was Core's mutable `ToolCollection` in dictionary order. Providers only read it.

### Fixed

- **`IChatClient.GetService<ChatClientMetadata>()` and `IEmbeddingGenerator.GetService<EmbeddingGeneratorMetadata>()`
  return the adapter's provider name and default model.** They returned null — the adapters exposed the values only as a
  `Metadata` property, which is not where Microsoft.Extensions.AI looks (its OpenTelemetry middleware reads them through
  `GetService`), so telemetry over an adapted provider carried neither. `GetService` also returns the adapter itself
  for its own type, and null for any keyed request.

## 0.41.1 — 2026-09-27

### Fixed

- **A request to a local server no longer fails, now and then, with "No connection could be made because the target
  machine actively refused it" while the server is listening.** The providers' default transport races a host's
  addresses. When a connect finished synchronously, which loopback connects sometimes do, the race stopped before
  collecting it. It then reported a connection refusal it had made up itself and disposed the connected socket. This
  happened to about one request in 300 against `127.0.0.1`. When every address fails, the error now reported is the
  real one, not a refusal.

## 0.41.0 — 2026-09-26

### Fixed

- **`http://localhost:…` to a local server that listens on IPv4 only (llama-server, Ollama) connects again with the
  OpenAI-compatible provider on Windows.** `localhost` resolves to `::1` first, and a refused IPv6 connect takes about
  2 s on Windows. The provider's 2 s connect timeout expired before `127.0.0.1` was tried, so every request failed with
  "A connection could not be established within the configured ConnectTimeout". Every provider's own transport (OpenAI,
  OpenAI-compatible, Anthropic, Google AI / Vertex AI) now races the host's addresses (RFC 8305): the next address starts
  250 ms after the previous one. An unreachable host still fails within the connect timeout. An injected `HttpClient`
  is unchanged.

### Added

- `IronHive.Abstractions.Http.ProviderConnect` — `CreateHandler(connectTimeout)` and the racing `ConnectAsync`
  callback, for a consumer that builds its own `SocketsHttpHandler` and wants the same behaviour.

## 0.40.0 — 2026-09-26

### Added

- **An embedding call can carry provider-specific request fields: `EmbeddingRequestOptions.ExtraBody`**, the embedding
  counterpart of `MessageRequest.ExtraBody`. New overloads `IEmbeddingGenerator.EmbedAsync/EmbedBatchAsync(…, options,
  ct)` and the same on `IEmbeddingService`; the existing signatures forward `options: null`, so callers compile
  unchanged. Same merge rule as the message path (objects merge; any other value replaces, including a typed field).
- **`OpenAICompatibleEmbeddingGenerator`** — a raw-HTTP `POST /embeddings` client. `AddOpenAICompatibleProviders` and
  `AddGpuStackProviders` now register it for embeddings instead of the OpenAI-SDK `OpenAIEmbeddingGenerator`, whose
  request model has no slot for server fields. It reports the server's `usage` and `model` like before, and still splits
  large batches by a cl100k token estimate.
- **Breaking** for a custom `IEmbeddingGenerator` / `IEmbeddingService` implementation: implement the two new overloads
  (the old signatures have default bodies that forward to them). The OpenAI and Google AI generators throw
  `NotSupportedException` on a non-empty `ExtraBody` instead of dropping it.

### Fixed

- **Cancelling a message call while a tool runs throws `OperationCanceledException`, not `InvalidOperationException`.**
  `MessageService` wrapped every exception from a tool call — including the caller's own cancellation — in
  `InvalidOperationException("Error processing tool content …")`, while the same cancellation arriving a moment earlier
  (before the tool started) came out bare. One cancellation had two shapes, and a caller catching
  `OperationCanceledException` missed the wrapped one. Tool failures are still wrapped; a tool timeout
  (`ToolOptions.Timeout`) is still fed back to the model as a failure. The streaming path no longer wraps it either.
- **The raw-HTTP OpenAI-compatible clients read `OpenAIConfig.ApiKeyResolver` on every request** (embeddings, Cohere
  rerank, chat), as the OpenAI SDK path does; they sent the static `ApiKey` only, so a resolver on a config handed to
  them directly was ignored. Configs built by `OpenAICompatibleConfig.ToOpenAI()`/GPUStack carry the resolved key, as
  before.

### Changed

- **The docs of `ThinkingEffort` now say what leaving it unset means: send nothing about reasoning, so the provider's
  and model's default applies.** A model that reasons by default (Qwen, DeepSeek and similar served over an
  OpenAI-compatible endpoint) therefore reasons; `MessageThinkingEffort.None` is the explicit off. Every provider
  already behaved this way; the docs on `MessageRequest`, `MessageGenerationRequest`, `AgentInvokeOptions` and
  `MessageThinkingEffort.None` did not say so. No behaviour change.
- **`IronHive.Providers.OpenAI` depends on `Tiktoken.Core` + `Tiktoken.Encodings.cl100k` instead of the `Tiktoken`
  metapackage.** The provider counts embedding tokens with cl100k only; the metapackage also shipped the o200k, p50k and
  r50k encodings (about 8 MB) to every consumer, unused. A consumer that used those encodings through this package's
  dependency must now reference them itself.

## 0.39.0 — 2026-09-26

### Added

- **An embedding call reports the input tokens and the model the provider says it used.**
  `IEmbeddingGenerator.EmbedBatchAsync` and `IEmbeddingService.EmbedBatchAsync` return an `EmbeddingResponse`:
  `Results`, plus `InputTokens` and `Model`, each null when the provider does not report it (never an estimate). OpenAI
  and OpenAI-compatible servers report both; Vertex AI reports a token count per embedding and the Gemini Developer API
  reports neither. The Microsoft.Extensions.AI adapter now fills `GeneratedEmbeddings.Usage` and `Embedding.ModelId`.
  **Breaking**: the return type changed from `IEnumerable<EmbeddingResult>`. Read `.Results` where you read the list,
  and return `new EmbeddingResponse { Results = … }` from an implementation.

### Fixed

- **An injected `OpenAIConfig.HttpClient` is the consumer's again on the OpenAI-compatible Chat Completions and rerank
  clients.** They no longer set `BaseAddress`, `Timeout` or default headers on it, and no longer dispose it. Setting
  them threw on a client that had already sent a request, overwrote the consumer's timeout, and disposing it broke a
  shared `IHttpClientFactory` client. The endpoint and credentials now go on each request, so several clients can
  share one `HttpClient`. `OpenAIConfig.Timeout` is applied per request, owned or injected: it bounds a request until
  the response starts, as before. A rerank timeout now surfaces as `TimeoutException`, like chat.
- **`OpenAICompatibleConfig.ToOpenAI()` and the GPUStack equivalent no longer put an `HttpClient` into the config.**
  They carry `ConnectTimeout`, and the receiving client creates and owns one with it and no client-level timeout,
  which is what theirs did. The client they handed over was never disposed by anyone once an injected client is
  left alone. **Breaking** only for code that read `ToOpenAI().HttpClient`.

## 0.38.0 — 2026-09-25

### Added

- **Provider-specific fields pass through in both directions (`ExtraBody`).** `MessageRequest.ExtraBody`,
  `MessageGenerationRequest.ExtraBody` and `AgentInvokeOptions.ExtraBody` are deep-merged into the request body the
  OpenAI-compatible provider sends (a caller field wins over one this library sets). `MessageResponse.ExtraBody` and the
  streaming done frame carry the top-level response fields no typed member maps — llama.cpp's `timings`, for example.
  The `IChatClient` bridge carries them as `ChatResponse.AdditionalProperties`.
- **Token log probabilities (`LogProbabilities`).** `MessageRequest.LogProbabilities` (also on
  `MessageGenerationRequest` and `AgentInvokeOptions`) asks for each output token's log probability and up to 20 most
  likely alternatives per position (`LogProbabilityOptions.TopAlternatives`). `MessageResponse.LogProbabilities` lists
  them in order; the streaming done frame carries the whole list, and on the OpenAI-compatible provider each text delta
  also carries its tokens. The OpenAI-compatible provider (`logprobs`/`top_logprobs`) and the Google AI provider
  (`responseLogprobs`/`logprobs`, `candidates[].logprobsResult`) fill them; a server that ignores the request answers
  with an empty list, and a Gemini model that has logprobs disabled answers with the API's error.
- The OpenAI, Anthropic and Google AI providers, whose request bodies the official SDKs build, throw
  `NotSupportedException` for a request with `ExtraBody` entries instead of dropping them; the OpenAI (Responses) and
  Anthropic providers do the same for `LogProbabilities`.

## 0.37.0 — 2026-09-24

### Added

- **`MessageTokenUsage.CachedInputTokens`: how much of the input the provider read from its prompt cache.** It is filled
  from OpenAI `input_tokens_details.cached_tokens` (Responses), `prompt_tokens_details.cached_tokens` (Chat Completions
  and compatible servers), Anthropic `cache_read_input_tokens` and Gemini `cachedContentTokenCount`, on the buffered and
  streaming paths alike. It is `null` when the provider does not report it (distinct from 0). The `IChatClient` bridge
  carries it as `UsageDetails.CachedInputTokenCount`.
- `MessageTokenUsage.Add(left, right)`.

### Changed

- **A tool-loop call reports the usage of every turn, not only the last.** `MessageService` overwrote the usage on each
  turn, so a call that ran a tool and answered in a second request reported only the second request's tokens; budgets,
  cost and termination conditions built on it undercounted.
- **Anthropic: `InputTokens` is the whole input.** Anthropic's `input_tokens` excludes prompt-cache reads and writes;
  IronHive now adds them back (the reads are also `CachedInputTokens`), as every other provider already reports it.
  A caller using prompt caching sees a larger `InputTokens` than before.

## 0.36.0 — 2026-09-24

### Added

- **`ApiKeyResolver` on `OpenAIConfig`, `AnthropicConfig` and `GoogleAIConfig`** — the seam `OpenAICompatibleConfig`
  and `GpuStackConfig` already had. It is called on every request and its key goes out in the provider's credential
  header (`Authorization: Bearer …`, `x-api-key`, `x-goog-api-key`), so a key kept in a secret store and rotated or
  revoked there takes effect on the next call without rebuilding the provider. A null or blank answer falls back to
  `ApiKey`. `Validate()` counts a resolver as a credential.
- The resolver cannot be combined with a consumer-supplied `HttpClient` (`HttpClientFactory` for Google): the key is
  written by a handler in the client IronHive builds, so that combination throws `InvalidOperationException` at
  construction instead of silently sending the static key forever.
- `IronHive.Abstractions.Http.ResolvedCredentialHandler` — the `DelegatingHandler` that does it, public for hosts that
  build their own `HttpClient` and want the same behaviour.

## 0.35.0 — 2026-09-24

### Changed

- **A function tool that returns a `string` hands the model that text as-is.** The result used to go through the JSON
  serializer like any object, so the model received it wrapped in quotes with every newline and quote escaped — a CSV
  or a multi-line answer arrived as one escaped JSON literal (`"a,b\n\"x\""`). `Task<string>`, `ValueTask<string>`
  and the `"executed done"` placeholder of a `void`/`Task` tool are covered too. Other return types are serialized as
  before, and `MessageContent` results still pass through untouched. `docs/TOOLS.md` now lists both pass-through paths.

## 0.34.0 — 2026-09-24

### Changed

- **`OpenApiClientManager.AddOrUpdate` is now `AddOrUpdateAsync`, and a client whose tools cannot be listed is not
  registered.** The old method listed the tools in a fire-and-forget continuation that never checked for a failure: a
  failed (or cancelled) listing left the client registered with no tools, and on a replacement it had already removed
  the previous client's tools. Now the tools are listed first; a failure throws to the caller and nothing changes —
  the previous client and its tools stay. On success the old tools are swapped for the new ones in one step and the
  previous client is disposed. **Breaking**: `manager.AddOrUpdate(client)` → `await manager.AddOrUpdateAsync(client)`.
- **Agent config files (`CreateAgentFromYaml` / `CreateAgentFromJson` / `CreateAgentFromToml`) reject keys they do
  not read.** The deserializers dropped unknown keys, so a typo (`maxToken`, `temprature`) produced an agent that ran
  without the setting. The error names the key and lists the allowed ones. **Breaking** for a config file that carries
  a key IronHive never read — delete it.
- **A workflow `Switch` without a default path fails on a key it has no branch for.** The builder always gave the
  condition node an empty default path, so an unmatched key silently skipped the branch and the workflow carried on to
  the next step. It now reports `Failed` (through `Progressed`, like any failed step) with the unmatched key in the
  message, as the engine was written to. Pass `defaultBuildAction` to keep a fallback path.

### Fixed

- **Anthropic: a forced tool choice on Claude Opus 5.5 no longer fails with a 400.** The model had no row in the
  built-in capability table, so it was treated as accepting `tool_choice: any`/`tool`, which it rejects. It now gets
  the same translation as Claude Fable 5.1 (`auto` plus an instruction to call the tool). Note that Opus 5.5's default
  effort is `medium`, one step below Opus 5 — set `ThinkingEffort` explicitly to keep the previous depth.
- `OpenApiClient.Dispose()` releases the `HttpClient` it created (it only suppressed finalization before).
- **An OpenAPI spec with no absolute server URL fails when it is registered**, not on the first tool call. The base URLs
  were resolved lazily, so a spec without `servers` (or with a relative one) registered fine and every call failed; the
  error now names the operation and comes from `AddOrUpdateAsync` / `ListToolsAsync`.
- `RabbitMQConfig.Host`'s documented default now matches the code (`"localhost"`).

### Removed

- **`AgentConfig.Tools` and `AgentConfig.ToolOptions`.** Their docs described a list of tool names for the agent, but
  building an agent from a config threw `NotSupportedException` when either was set: there is no name-to-tool registry
  behind a config. Set `IAgent.Tools` on the constructed agent (e.g. `tools.FilterBy(names)`). In a config file the
  `tools` / `toolOptions` keys now fail at load with the same guidance. **Breaking** for code that assigned them (it
  already failed at build time unless the list was empty).
- **`VertexAIConfig.Validate()`.** Nothing called it, and it answered `false` for a configuration that works: the
  Google GenAI SDK falls back to Application Default Credentials for a null `Credential` and to `GOOGLE_CLOUD_PROJECT` /
  `GOOGLE_CLOUD_LOCATION` for a null `Project` / `Location`. The property docs now say so (they called `Credential`
  required). **Breaking** for code that called it — delete the call.

### Documentation

- The guides in `docs/` used names the library does not have: `TextChunkingOptions` (the options are
  `TextChunkingPipeline.Options`), `AddHub`/`AddSpoke` (`SetHubAgent`/`AddSpokeAgent`), `WithLlmSpeakerSelection`
  (`WithLlmManager`), `GetToolsAsync` (`ListToolsAsync`), a queue `ConsumeAsync` loop (consumers are callback-based:
  `CreateConsumerAsync(onReceived)` + `StartAsync`) and a `WorkflowStepResult` type (steps return `TaskStepResult`;
  branching is a condition step plus `Switch`). Each is corrected, and a test now checks every name a guide uses.
- The guides' samples also had the wrong shapes where the names were right: `new McpClientManager()` (it takes the tool
  collection), `await` on the void `AddOrUpdate`, `.Hits`/`h.Record` on search results (`.Results`/`.Payload`), memory
  worker lambdas ending in `.Build()` (the method builds; none of those samples compiled), `StartAsync(token)`,
  `ToolInput.GetValue<T>`/`ToolOutput.Success(object)`, image/video size types that do not exist, and
  `FunctionToolAttribute.Timeout` documented as 60 (the default is 0, no limit). The agent skill references were
  rewritten against the current API the same way.

## 0.33.1 — 2026-09-23

### Fixed

- **`FunctionToolFactory.CreateFrom(object)` rejects a `Type`.** Passing `obj.GetType()` where the tool instance belongs
  made the factory search `System.Type`'s own methods and return an empty list — the caller's tools silently never
  registered. It now throws `ArgumentException` pointing to `CreateFrom<T>(services)`. Correct calls are unaffected.

## 0.33.0 — 2026-09-20

### Added

- **Streaming orchestrations say when they are waiting for approval.** `OrchestrationEventType.ApprovalRequired` and
  `ApprovalGranted` were declared and never emitted, so an approval UI learned of a gate only when it was denied.
  `SequentialOrchestrator` and `GraphOrchestrator` now emit `ApprovalRequired` (with the agent's name) before they
  await `ApprovalHandler`, and `ApprovalGranted` once it returns true — for agents the handler applies to only. The
  other orchestrators' streams are replays of a finished run, where "waiting" has no meaning, and emit neither.

### Fixed

- **`GraphOrchestrator`'s stream emits `ApprovalDenied` before `Failed`,** as `SequentialOrchestrator`'s always did.
  It went straight to `Failed`, so a consumer could tell a denial from another failure only by the error text.

## 0.32.0 — 2026-09-19

### Fixed

- **Anthropic: a tool round no longer fails on its second call when Claude thought first.** Claude 5 thinks
  adaptively when a request says nothing about thinking, and by default it returns that thinking with empty text and
  only a signature. Streamed through `ChatClientAdapter`, the signature rode on a separate reasoning piece that
  `ToChatResponse` merged away, so the next request replayed `{"thinking":"","signature":""}` and the Messages API
  rejected it (400, `each thinking block must contain thinking`). Only a fallback retry recovered the turn. The
  signature now travels in `TextReasoningContent.ProtectedData`, which `ToChatResponse` keeps. Each signed block stays
  its own block, so a turn with several thinking blocks replays each one with its own signature.
- **Anthropic: an unsigned thinking block is left out of a replayed turn instead of failing the request.** The API only
  accepts a replayed thinking block that carries its signature, and it accepts a turn without the block. A block with no
  signature (reasoning from another provider, or history saved before this release) is now dropped. An empty
  `redacted_thinking` block is dropped too.
- **Redacted thinking (`redacted_thinking`) no longer shows up as reasoning text.** Through the bridge its opaque data
  was emitted as `TextReasoningContent.Text` and replayed as an unsigned thinking block. It is now a
  `TextReasoningContent` with empty text, its data in `ProtectedData`, and
  `AdditionalProperties[ChatClientAdapter.RedactedReasoningKey] = true`. It replays as `redacted_thinking`.

### Changed

- **Breaking: `ChatClientAdapter.SignatureKey` now applies to `FunctionCallContent` only.** Reasoning signatures moved to
  the standard `TextReasoningContent.ProtectedData`. A consumer that read a thinking signature from
  `AdditionalProperties[SignatureKey]` should read `ProtectedData` instead.
- **Breaking: the OpenAI-compatible provider's wire payloads are internal.** `ChatCompletionRequest`,
  `ChatCompletionResponse`, `ChatMessage`, `ChatResponseFormat`, `ChatTool` and the other Chat Completions payload
  types, plus the Cohere rerank payloads, were public. Consumers had no use for them, every wire-shape fix became a
  breaking change, and names like `ChatMessage` and `ChatResponseFormat` were ambiguous next to
  `Microsoft.Extensions.AI` for any code that imports both namespaces. The generators, `OpenAICompatibleConfig`,
  the service types and `TokenLimitParameter` stay public. A convention test keeps the payloads unexported and the
  exported names clear of Microsoft.Extensions.AI's.

## 0.31.0 — 2026-09-19

### Added

- **The Handoff and GroupChat builders can set every common orchestrator option.** They built their options field by
  field and had no way to pass `StopOnAgentFailure`, `AgentMiddlewares`, `ContextScope`, `ResultDistiller` or
  `ResultDistillationOptions`, all of which the orchestrators read. So an orchestrator built this way always stopped on
  the first failure and ran without middleware, context scoping or result distillation. Five setters of the builders'
  own `Set…` form were added: `SetStopOnAgentFailure`, `SetAgentMiddlewares`, `SetContextScope`, `SetResultDistiller`
  and `SetResultDistillationOptions`. A roster test holds both builders to a setter for every common option.

## 0.30.0 — 2026-09-19

### Fixed

- **JSON mode without a schema returns the answer again, instead of `{}`.** Since 0.29.1 the `IChatClient` bridge turned
  `ChatResponseFormat.Json` (no schema) into a property-less `{"type":"object"}` schema. Gemini and Anthropic enforce the
  schema and read that one as "an empty object", so every JSON-mode call on those routes came back as exactly `{}`.
  Schemaless JSON is now its own form, `OutputFormat.Json`, and each provider sends its native JSON mode: Gemini
  `responseMimeType: application/json` with no schema, OpenAI and OpenAI-compatible `json_object`, and Anthropic — which
  has no schemaless JSON mode — a system-prompt instruction to answer with a single JSON object.
- **Anthropic: structured output with a schema no longer fails every request.** The schema was placed where the
  `{"type":"json_schema","schema":{...}}` envelope belongs, so its `"type":"object"` became the format type and the
  Messages API rejected the call (400, `output_config.format.type: Input should be 'json_schema'`). It now sends the
  envelope. Wire-shape tests cover both forms on all four providers.
- **Anthropic: `CountTokensAsync` counts the system prompt the request actually sends.** It counted the caller's raw
  system prompt, so an instruction the translation adds (JSON mode, forced-tool-choice emulation) was missing from the count.
- **A streamed response now reports its token usage through the `IChatClient` bridge.** The provider's final
  stream frame carries the turn's usage, and `ChatClientAdapter` dropped it when turning that frame into a
  `ChatResponseUpdate` — so every streaming consumer (session totals, usage limits, a server's end-of-turn event)
  saw no usage, while the buffered call for the same exchange reported it in full. The frame now carries it as
  `UsageContent`; a test checks the streamed and buffered usage agree.

### Changed

- **Breaking: `OutputFormat.Schema` is nullable.** `null` means schemaless JSON mode (`OutputFormat.Json`). Code that
  reads `Schema` must handle it; code that only builds formats with `OutputFormat.For(...)` is unaffected.
- **Breaking: OpenAI-compatible `ChatResponseFormat` (wire payload) is built with `ChatResponseFormat.JsonObject()` or
  `ChatResponseFormat.ForJsonSchema(...)`.** Its `Type` was a constant `json_schema`; `JsonSchema` is now get-only and
  null for JSON-object mode.

## 0.29.1 — 2026-09-18

### Fixed

- **OpenAI-compatible: a request that says nothing about reasoning no longer tells the server to stop reasoning.**
  `ChatCompletionMessageGenerator` attached the hybrid-reasoning vendor extensions (vLLM's `thinking_token_budget`,
  the `chat_template_kwargs` flags Qwen/DeepSeek/Granite read) to **every** request, spelling an unset
  `ThinkingEffort` as an explicit off — so a model that reasons by default was silenced for every caller who had
  never heard of the setting. The block is now sent only when the caller expressed an intent; `ThinkingEffort.None`
  still turns reasoning off explicitly, which is what that value means. Wire-shape tests now cover the path (it had
  none).
  **Behaviour change** (note added in 0.39.1): on a model that reasons by default, a caller that never set
  `ThinkingEffort` now gets reasoning — measured at roughly 10× the output tokens of a trivial reply on a GPUStack
  endpoint. Set `ThinkingEffort = MessageThinkingEffort.None` to keep the pre-0.29.1 behaviour. This applies to the
  GPUStack route too (`GpuStackConfig.ToOpenAICompatible()`, which replaced `GpuStackMessageGenerator` in 0.23.0).

- **The `IChatClient` bridge dropped `ResponseFormat` and `Instructions`.** Both had a sink waiting under a
  different name (`MessageGenerationRequest.OutputFormat` and `.System`), and the reachability test scanned from
  the sink side — so it could only notice a knob whose sink happened to share its name, and a renamed pair was
  invisible to it. A caller asking for JSON through the standard knob received free text, and options-level
  instructions never became a system prompt. `ChatResponseFormat.Json` now maps to the schema it carries (or to
  the permissive "an object" schema when it names none), `Text` leaves the output unconstrained, and
  `Instructions` becomes the system prompt — joined with a system message in the conversation when both arrive,
  since both are the caller asking for one.

### Changed

- **The bridge's option roster is now counted from the option surface, not the sink.** Every `ChatOptions` knob
  must be either wired or recorded as deliberately not carried, with the reason; a knob in neither turns the
  suite red. This is the check that would have caught `Reasoning` going unmapped, and it is what named the two
  fixes above. `docs/ARCHITECTURE.md` lists what is not carried.

- **GoogleAI: a 401/403 on a key in the retired format points at re-issuing it.** Gemini stopped accepting the
  long-standing key format in September 2026, and such a key now fails as an ordinary authentication error — which
  reads as "wrong key" and sends the caller hunting for a typo in a key that is correct and simply no longer
  accepted. The hint is attached only when the configured key is in that format; with a re-issued key a 401/403
  keeps its own exception unchanged. The generator stores whether the key has that shape, never the key.

## 0.29.0 — 2026-09-17

### Added

- **`MessageThinkingOutput` — whether the reasoning is shown, separate from whether it happens.** `MessageRequest`,
  `MessageGenerationRequest` and `AgentInvokeOptions` gain `ThinkingOutput` (`None` / `Summary` / `Full`; unset keeps
  the provider default), and the `IChatClient` bridge maps `ChatOptions.Reasoning.Output` to it. GoogleAI sets
  `includeThoughts` (also without an effort, for models that think by default); Anthropic adaptive models send
  `thinking.display` (`omitted` / `summarized`); OpenAI Responses requests no summary, `auto`, or `detailed` while
  keeping encrypted reasoning for multi-turn continuity. The agent cache key includes it. Measured live:
  `gemini-2.5-flash` returns an 861-character summary only for `Summary`; `claude-sonnet-5` returns empty thinking
  blocks for `None` and summary text for `Summary`.

### Fixed

- **"No reasoning" never reached the model through `IChatClient`, and GoogleAI treated it as "unset".** Two layers
  dropped the same request. `ChatClientAdapter` did not forward `ChatOptions.Reasoning.Effort` at all (the
  option-reachability teeth only matched same-named knobs, and this pair is renamed); it now maps to
  `MessageThinkingEffort` (`ExtraHigh` → `XHigh`, unset stays unset). And the GoogleAI provider sent no
  `thinkingConfig` for `MessageThinkingEffort.None`, so a model that thinks by default kept thinking, the thought
  tokens were billed against `maxOutputTokens`, and a short answer came back empty (`finishReason: MAX_TOKENS`).
  `None` now turns thinking off: `thinkingBudget: 0` where the model accepts it, otherwise the lowest level it
  takes (`minimal`, or `low`; budget 128 on Gemini 2.5 Pro). The capability policy gains
  `SupportsZeroThinkingBudget` (default `false` — a zero budget is a 400 on models that cannot turn thinking off),
  with built-in rows for Gemini 2.5, 3 Pro, 3.1 Pro and 3.6/3.7/3.8 Flash; Gemini 3 Pro, 3.1 Pro and 3.7 Flash are
  now recorded as rejecting the `minimal` level. Measured against the live API: `gemini-2.5-flash` with
  `maxOutputTokens: 20` answered 3/5 unset and 5/5 with `Effort = None`; `gemini-3.8-flash` 0/5 → 5/5.
- **Anthropic: a thinking request with a small `MaxTokens` failed with 400.** Budget-style models (Claude 4.x)
  require `budget_tokens < max_tokens`, but the effort budget was sent unchanged, so `Low` (4,000) with
  `MaxTokens = 3000` was rejected (`max_tokens must be greater than thinking.budget_tokens`). A budget at or above
  the caller's cap is now halved to leave room for the answer, and thinking is not enabled when half the cap is
  below the vendor minimum of 1,024. Measured on `claude-haiku-4-5`: 400 before, a thinking block and the answer
  after. Also verified live through the `IChatClient` bridge: extended thinking plus a tool round trip (the thinking
  block and its signature replayed on the second call) completes on `claude-haiku-4-5` and `claude-sonnet-5`.
- **Anthropic: adaptive thinking ignored the requested effort, and "no reasoning" left Claude 5 thinking.** The
  adaptive path sent `thinking: {type: "adaptive"}` for every level, so `Minimal` and `XHigh` were the same request;
  the level now travels as `output_config.effort` (`low`/`medium`/`high`/`xhigh`, `high` on the 4.6 generation).
  `MessageThinkingEffort.None` sent nothing, but Claude Sonnet 5, Opus 5 and Fable think when `thinking` is omitted;
  it now sends `thinking: {type: "disabled"}` where accepted (Sonnet 5, Opus 4.6–4.8) and `output_config.effort: low`
  otherwise (Fable rejects `disabled`; Opus 5 is steered to low effort). `AnthropicModelCapabilities` gains
  `SupportsDisabledThinking` (default `false`) and `SupportsXHighEffort` (default `true`). Budget-style models are
  unchanged. Measured live on `claude-sonnet-5`, `claude-opus-5` and `claude-haiku-4-5`: every level accepted.
- **OpenAI (Responses): reasoning effort values the model does not accept failed the call.** The requested level
  was sent as-is, but the accepted set differs by model and anything outside it is a 400: `minimal` is rejected from
  gpt-5.1 on, `xhigh` by gpt-5, gpt-5.1 and the o-series, and gpt-4o/gpt-4.1 take no `reasoning.effort` at all.
  `MessageThinkingEffort.None` also sent nothing, leaving the model's default. The new `OpenAIModelCapabilities`
  (per-model `ReasoningEfforts`, overridable via `OpenAIConfig.ModelCapabilities`) sends the requested value when
  accepted and otherwise the nearest one; `None` sends `none`, or the model's lowest value where it has no `none`.
  The accepted sets are the vendor's own validation messages (2026-09-17).

## 0.28.4 — 2026-09-17

### Fixed

- **GoogleAI: an image or audio tool result sent to a model generation that cannot take one failed the whole
  call.** Gemini 2.5 (and 1.5/2.0) answer `400 Multimodal function responses are not supported for this model`
  when `functionResponse.parts` carries `inlineData`; Gemini 3 accepts it. The per-model capability policy gains
  `SupportsMultimodalFunctionResponse` (false for the pre-3 generations, overridable via
  `GoogleAIConfig.ModelCapabilities`), and on such a model the provider names the omitted block in the text result
  instead of sending a part the vendor rejects — the same convention the Chat Completions path uses.

## 0.28.3 — 2026-09-17

### Fixed

- **`IChatClient` bridge: an assistant thinking block was dropped on replay.** `ChatClientAdapter` now returns a
  provider's thinking block as `TextReasoningContent` (buffered and streamed, the signature riding on
  `AdditionalProperties[ChatClientAdapter.SignatureKey]` — including a signature delivered as a later update) and
  folds the reasoning pieces of a played-back assistant message into one `ThinkingMessageContent` with that
  signature. Anthropic requires the thinking block, signed, ahead of a replayed `tool_use` in the same turn;
  without it, extended thinking combined with tools failed on the second model call over the bridge. The
  `IndexThinking.ThinkingContent` entry on `AdditionalProperties` is unchanged for consumers that read it.

## 0.28.2 — 2026-09-17

### Fixed

- **Anthropic: every tool reached the wire with an empty `input_schema` unless its `ITool.Parameters` was a
  `JsonObject`.** Tools that arrive through the `IChatClient` bridge (`AIFunction`) and MCP tools carry their
  schema as a `JsonElement`, so the Messages API answered `400 tools.N.custom.input_schema.type: Field required`
  for any request with a tool — a consumer with tools could not use Anthropic at all. The provider now normalises
  every parameter shape (`JsonObject`, `JsonElement`, other `JsonNode`, JSON string, POCO) into the schema it
  sends, fills `type: "object"` when absent and sends `{"type":"object","properties":{}}` for a tool without
  parameters. Wire-shape tests pin it for each shape.
- **`IChatClient` bridge: a tool call's provider signature was dropped between the response and the replayed
  history**, so a Gemini 3 turn failed on its second model call with `400 Function call is missing a
  thought_signature`. `ChatClientAdapter` now carries `ToolMessageContent.Signature` on the
  `FunctionCallContent` it produces (`AdditionalProperties[ChatClientAdapter.SignatureKey]`, buffered and
  streaming — including a signature delivered as a later update) and restores it on the `ToolMessageContent` it
  builds from a played-back `FunctionCallContent`. Providers already carried the signature on their own
  message model; only the bridge lost it.

## 0.28.1 — 2026-09-17

### Changed

- Docs: the `Headers` precedence section states the per-provider vendor semantics for a name the SDK also
  sets — OpenAI/Compatible replace the SDK default, Anthropic's SDK adds the extra header beside its own,
  Google follows the vendor `HttpOptions.Headers`. Gateway headers are unaffected. No code change.

## 0.28.0 — 2026-09-16

### Added

- **`Headers` on every provider config** — `OpenAIConfig`, `OpenAICompatibleConfig` (and `GpuStackConfig`),
  `AnthropicConfig`, `GoogleAIConfig` / `VertexAIConfig`: extra request headers sent on every request the
  provider makes, for an endpoint behind a gateway that wants its own subscription key, tenant id or routing
  header. The seams existed before in three shapes (Anthropic's `ExtraHeaders`, Google's vendor
  `HttpOptions.Headers`, a transport client or pipeline policy on OpenAI) with different precedence against
  the credential; this is one slot with one rule, enforced in code by
  `IronHive.Abstractions.Http.ProviderRequestHeaders`: the credential header (`Authorization`,
  `x-api-key`, `x-goog-api-key`) is refused in `Headers` at client construction, naming the credential slot
  it belongs to; the vendor slot and `Headers` are sent as a union and must agree on a shared name; anything
  else is sent as given and wins over an SDK default of the same name. On the OpenAI SDK path the headers
  ride a `BeforeTransport` policy (a policy at `PerCall` loses to the credential policy); on the
  chat-completions and rerank clients they are set per request, never on a consumer-supplied client's
  `DefaultRequestHeaders`. Wire-level facts per provider record what the vendor SDK actually sent.

## 0.27.0 — 2026-09-15

### Fixed

- `ToolResultBudgetMiddleware`: the default `ExhaustedNotice` said "this result was not included", which was
  true only for a result replaced outright and false after a truncated or exactly-fitting result — and since
  0.26.3 the same sentence was appended on those paths too. What happened to a result is now said by the
  result itself: a truncated result keeps its truncation marker, and a result that got nothing carries an
  omission marker with its original length (`[... omitted by the tool result budget (N chars total) ...]`)
  instead of the notice. The notice only says why the tools are gone, so one wording is true on every path,
  and it is anchored on the result that first exhausted the budget rather than moving to a later omitted one
  (earlier prompt bytes stay identical across turns). A custom `ExhaustedNotice` is still the one sent, once
  per call, on all three paths.

### Added

- `AnthropicModelCapabilities` / `GoogleAIModelCapabilities`: a per-model-generation policy inside each
  provider that says what the target model accepts on the wire (forced tool choice, thinking parameter
  shape, minimal thinking level, sampling parameters). The built-in table is matched by exact model id and
  then by longest prefix, and `AnthropicConfig.ModelCapabilities` / `GoogleAIConfig.ModelCapabilities` /
  `VertexAIConfig.ModelCapabilities` let a consumer declare a model the package has not heard of without a
  code change; a consumer entry wins over the built-in table.

### Changed

- Anthropic: on a model that returns 400 for `tool_choice: any` / `tool_choice: tool` (Claude 5.1, per the
  vendor migration guide), `RequiredToolChoice` and `FunctionToolChoice` now leave as `tool_choice: auto`
  with an explicit tool-calling instruction appended to the system prompt, which is the vendor's prescribed
  equivalent. Claude 4.x keeps the forced wire value. The thinking shape (budget vs adaptive) is decided by
  the same policy instead of a separate model list.
- GoogleAI: `MessageThinkingEffort.Minimal` on a model that rejects `thinkingLevel: minimal` (Gemini 3.8
  Flash) leaves as `low`; `temperature` / `topP` / `topK` are not forwarded to a model the vendor says must
  not receive them (Gemini 3.8 Flash). Gemini 2.5 models are now controlled by `thinkingBudget` rather than
  `thinkingLevel` (the level parameter belongs to Gemini 3), and Gemini 2.0 and earlier get no thinking
  parameter. Neither Claude 5.1 nor Gemini 3.8 has been exercised with a live key in this repository; the
  policy follows the vendor documentation, and the request translation is pinned by unit facts.

## 0.26.3 — 2026-09-15

### Fixed

- `ToolResultBudgetMiddleware`: when the budget ran out because a result was truncated, or because a
  result filled it exactly, the next request withdrew the tools (`ToolChoice.None`) without the
  `ExhaustedNotice`. Only a result replaced outright carried it. A model then saw its tools vanish with
  no instruction, and a local chat template could continue its own tool-call pattern as plain text in
  the answer. The notice is now sent exactly once per call whenever tools are withdrawn: as its own text
  part after the result that exhausted the budget, or as the replacement of a result that got nothing.
  It is not charged against the budget, and re-applying the budget on a later turn moves it rather than
  duplicating it.

## 0.26.2 — 2026-09-13

### Fixed

- `McpTool`: a transport or protocol failure during a call — the MCP server process died mid-call, the
  connection was refused or reset, a frame did not parse — escaped `InvokeAsync` as an exception. Since
  0.26.0 an exception that escapes a tool fails the whole message call, so one dead MCP server ended the
  answer instead of being one failed tool result the model could read; `FunctionTool` already converted
  the same class of failure to `ToolOutput.Failure`. `McpTool` now does the same, naming the server and
  the tool, and rethrows only the caller's own cancellation.

## 0.26.1 — 2026-09-12

### Fixed

- `OpenAIMessageGenerator`: a streamed response that ended incomplete (`max_output_tokens`,
  `content_filter`) reported its `ResponseId` as `openai_<id>`, while the buffered call and a
  completed stream reported the raw `<id>`. `MessageService` adds the `<provider>_` prefix itself,
  so the incomplete path alone surfaced as `openai_openai_<id>`.

- `GoogleAIMessageGenerator`: a streamed response that carried a function call and then narrated
  (text after the call) reported `EndTurn`, while the buffered call reported `ToolCall` — the stream
  decided by whichever part arrived last. It now reports `ToolCall` whenever a function call was
  present, as the buffered path always did.
- `GoogleAIMessageGenerator`: while streaming text, the generator appended each new part to the
  `TextMessageContent` it had already yielded in the content-added frame, and then yielded the same
  part as a delta. `MessageService` accumulates deltas onto exactly that content, so the message it
  assembled from a Gemini stream carried every part after the first twice ("Hello worldworld").
  The yielded content is no longer mutated.
- `ChatCompletionMessageGenerator` (and therefore every `OpenAICompatible` provider): the streaming
  done frame carried no `ResponseId`, while the buffered call carried the completion id — so the
  `<provider>_<id>` that `MessageService` reports was empty on the streaming path only. The stream
  now carries the id (and the model) every chunk repeats.
- `GoogleAIMessageGenerator`: a function call the vendor sent without an id got a bare short guid on
  the buffered path and `tool_<short guid>` on the stream. Both paths now mint `tool_<short guid>`,
  so a consumer matching tool results back to calls sees one shape.

### Changed

- `GoogleAIMessageGenerator` now fills `Model` from the vendor's `modelVersion` on both paths.
- `OpenAIMessageGenerator` now fills `Model` and `Timestamp` on every path — the buffered response
  and the completed stream's done frame carried neither, the incomplete stream carried both.
- `AnthropicMessageGenerator` now fills `Model` on both paths (from the response, and from
  `message_start` on the stream); it carried it on neither.
- Provider generators gain equivalence tests that drive the real SDK and the real mapping with
  recorded vendor bodies through an injected `HttpClient` (`StubHttpHandler`), asserting that the
  buffered and streaming halves agree on done reason, usage, id, model, timestamp and content.
  OpenAI Responses first; the other generators follow.

## 0.26.0 — 2026-09-11

### Added

- Every built-in agent middleware now takes part in streaming calls. `TimeoutMiddleware`,
  `RetryMiddleware`, `RateLimitMiddleware`, `CircuitBreakerMiddleware`, `BulkheadMiddleware`,
  `FallbackMiddleware` and `CachingMiddleware` implemented only `IAgentMiddleware`, so
  `InvokeStreamingAsync` and an orchestrator's `ExecuteStreamingAsync` skipped them without a word: a
  timeout, retry or rate limit configured for an agent — or through `MiddlewarePacks` — did nothing
  on a streaming call. They now implement `IStreamingAgentMiddleware` with these semantics:
  - `Timeout` bounds the whole stream, from the first frame to the last, including the time the
    caller spends between frames; it does not measure time-to-first-frame or idle gaps separately.
  - `Retry` and `Fallback` act only on a failure that happens before any frame reached the caller;
    a later failure propagates, since delivered frames cannot be taken back. `ResponseValidator`
    needs a complete response and applies to `InvokeAsync` only.
  - `RateLimit`, `Bulkhead` and `CircuitBreaker` take their slot or check their state before the
    first frame and settle it when the stream ends — completed, failed, or abandoned by the caller.
    A stream the caller stops reading is recorded as neither success nor failure by the breaker.
  - `Caching` stores a stream that was read to a normal end (`EndTurn` / `MaxTokens`) and replays its
    frames to the next streaming call with the same input. Buffered responses and streams are stored
    separately; `CacheCount` and `MaxCacheSize` count both.

  A middleware of your own still needs `IStreamingAgentMiddleware` to run on streaming calls, and
  registering one without it now traces a warning naming the middleware — on an agent, in a
  `CompositeMiddleware` pack, or in `OrchestratorOptions.AgentMiddlewares`. Such a middleware is
  skipped on streaming calls, and the call succeeds, so nothing in the result shows that the
  protection it was configured for was absent.
- `ToolResultBudgetMiddleware` (`IronHive.Core.Services`) bounds the total tool-result text one
  `IMessageService` call sends to the model. A per-result cap (`ToolOptions.OnAfterInvoke` with
  `TextCompactor`) cannot stop results from adding up across rounds, and `OnAfterInvoke` runs in
  parallel, so it cannot keep a running total either. Registered with `AddMessageMiddleware`, the
  middleware shares the budget out in call order before every turn: a result longer than what is left
  is cut to fit, a result with nothing left is replaced by a notice, and from the turn the budget runs
  out the request asks for `ToolChoice.None` so the model answers with what it has. Text is counted;
  other content is sent as is. Applies to buffered and streaming calls.

### Fixed

- A streaming `IMessageService` call no longer swallows a tool that throws. The streaming tool loop
  completed its progress channel without the tools' exception, so the failure went unobserved, the
  tool was left without a result, and the loop carried on; the buffered call fails with the same
  `InvalidOperationException` it always did, and the streaming call now does too.
- The `IChatClient` bridge (`ChatClientAdapter`) no longer flattens every tool result to a string. A
  `FunctionResultContent` whose result is `AIContent` or a list of it now keeps its structure —
  text as text, `image/*` data as an image block — so providers that carry image tool results
  (Anthropic, Google AI) receive the image. A block the bridge cannot carry is named in text instead
  of being dropped. A result that records an exception is now sent as a failed tool output, so the
  providers' error flag is set; the text is the invoker's `Result`. Other values keep their string
  form.
- `BulkheadMiddleware` could corrupt its queue accounting. When the wrapped call itself failed, the
  handler meant for a failure while waiting also ran, and — if another request was queued —
  decremented that request's count and released the queue slot a second time, letting more requests
  queue than `MaxQueueSize` allows.
- `FallbackMiddleware` no longer reports the caller's own cancellation of the fallback call as
  `FallbackFailedException`; the cancellation propagates.

## 0.25.0 — 2026-09-11

### Changed

- Orchestrators no longer turn a cancelled run into a failed agent step. The shared agent-execution
  path caught the `OperationCanceledException` raised when the orchestration's own token was
  cancelled and recorded it as `Agent '<name>' failed: A task was canceled.` — so an orchestration
  timeout was never reported as one, and a caller cancelling a run got a failed result back instead
  of the exception. An orchestration timeout now returns `Orchestration timed out after <n>s` from
  every orchestrator, and cancelling the token you passed throws `OperationCanceledException`.
- `MessageService.GenerateStreamingMessageAsync` now ends the call when a turn fails. A provider error
  frame (`StreamingMessageErrorResponse`) is still yielded, and is then followed by an
  `InvalidOperationException` — the same outcome as `GenerateMessageAsync`, whose generator throws.
  Before, a turn that ended with an error frame had no done reason, which the tool loop read as
  "continue": it sent the same request again, up to `MaxTurns` (50 by default), and then finished
  with a done frame as if the call had completed. A generator stream that ends without a done frame
  now throws for the same reason.

### Fixed

- `MessageService.GenerateMessageAsync` with `Suggestions` now extracts suggestion blocks from each
  turn as it arrives, as the streaming call does. It used to scan the whole message after the tool
  loop, which re-parsed text carried in from an earlier call when resuming — returning that call's
  suggestions again and editing the caller's input message — and sent the next turn of a tool loop
  the unstripped block as history.

- `SequentialOrchestrator` and `GraphOrchestrator` now report the same `OrchestrationResult` from
  `ExecuteStreamingAsync` as from `ExecuteAsync`. The streaming halves rebuilt each step on their
  own and disagreed with the buffered halves in several ways:
  - A step's message was reassembled from text deltas alone, so reasoning and other non-text
    content was dropped from the step, from the final output and from the input passed to the next
    agent. The message the agent puts on its done frame is now used.
  - With `StopOnAgentFailure` (the default), a failed agent ended the stream with `Completed` and a
    successful result whenever an earlier agent had succeeded. It now ends with `Failed`, like the
    buffered call.
  - `ContextScope` and `ResultDistiller` were not applied when streaming.
  - `GraphOrchestrator` stopped in the middle of a topological level on a failure, where the
    buffered call finishes the level first; it also reported an orchestration timeout as an agent
    timeout. Timeout messages now match the buffered call's.

## 0.24.1 — 2026-09-09

### Fixed

- MCP health checks now follow the negotiated protocol revision. The 2026-07-28 revision removed the
  `ping` utility and made `server/discover` mandatory, and the SDK negotiates that revision by
  default, but `McpSession.HealthAsync` still judged liveness by ping — so a server implementing
  exactly the current specification was reported unhealthy and moved to `Errored` by the very call
  that asked whether it was alive. A session negotiated at 2026-07-28 or later is now checked with
  `server/discover`; an initialize-era session keeps ping.

### Added

- `McpSession.NegotiatedProtocolVersion` exposes the revision the SDK agreed on for the session,
  or `null` before connecting.

### Removed

- The `NU5104` suppression in `IronHive.Plugins.MCP`, which predated the MCP SDK's stable release and
  was only hiding future prerelease dependencies.


## 0.24.0 — 2026-09-08

### Added — `GpuStackConfig.ToOpenAICompatible()` is public

0.23.0 removed `GpuStackMessageGenerator` in favour of
`new OpenAICompatibleMessageGenerator(config.ToOpenAICompatible())`, but left the converter
`internal`, so only the registry's `AddGpuStackProviders` could take that path — a consumer that
builds generators directly (a gateway adapter registering GPUStack as a candidate, for example) had
no public way left to construct a GPUStack chat generator and had to re-derive the conversion by
hand. The converter is now public, mirroring the already-public `ToOpenAI()`, and a test pins that it
carries every setting (`/v1-openai/` path, static base URL/API key fallbacks, both resolvers by
reference, `ConnectTimeout`, `TokenLimitParameter`).

## 0.23.0 — 2026-09-08

### Changed — every provider now defaults to a short connect timeout and an unbounded request timeout

`OpenAIConfig.Timeout` (renamed from `TimeOut` — every other provider already spelled it this way),
`AnthropicConfig.Timeout`, `GoogleAIConfig.Timeout`, and `VertexAIConfig.Timeout` are now non-nullable
`TimeSpan`, defaulting to `System.Threading.Timeout.InfiniteTimeSpan` instead of a fixed ceiling (10
minutes) — the same sentinel `HttpClient.Timeout` itself uses for "no timeout", so a request has no
ceiling of its own unless one is set explicitly. This replaces the earlier `TimeSpan?`-with-`null`-means-
infinite design: a nullable field bought nothing here since every consumer only ever needed a single
"unset" state, and non-nullable keeps parity with `ConnectTimeout` and the underlying `HttpClient`/
`SocketsHttpHandler` properties it feeds. Each config gains a `ConnectTimeout` (default 5 seconds;
unchanged at 2 seconds for the LAN-oriented `OpenAICompatibleConfig`/`GpuStackConfig`) that bounds only
TCP connection establishment via `SocketsHttpHandler.ConnectTimeout`, so an unreachable host still fails
fast instead of hanging for the whole request window.

When no `HttpClient`/`HttpClientFactory` is injected, every factory now builds its own default client
carrying `ConnectTimeout` with `HttpClient.Timeout` disabled (`Timeout.InfiniteTimeSpan`) — previously only
`OpenAICompatibleConfig`/`GpuStackConfig` did this; `OpenAIClientFactory`, `AnthropicClientFactory`, and
`GoogleAIClientFactory` fell through to the SDK's own default transport, which for GoogleAI meant silently
inheriting a bare `HttpClient`'s 100-second default once the adapter stopped imposing its own ceiling.
`GoogleAIDefaults` (which existed only to hold that 10-minute fallback) is removed — `GoogleAIConfig`/
`VertexAIConfig` now inline their `ConnectTimeout` default like every other provider config does.

**Behaviour change.** A deployment that relied on the previous fixed default (10 minutes for OpenAI/GoogleAI/
VertexAI, whatever the vendor SDK defaulted to for Anthropic) to bound a stalled request will now wait
indefinitely instead — set the provider's `Timeout` explicitly to restore a ceiling. `OpenAIConfig.TimeOut`
is renamed to `Timeout`, a source-breaking change for any caller that set it by name.

### Added — `IDocumentReranker`/`IRerankService`, `CohereDocumentReranker`

New capability area mirroring `Embeddings`: `IronHive.Abstractions.Reranking.IDocumentReranker`
(provider-level) and `IRerankService` (app-level, exposed as `IHiveService.Rerank` and its
`Rerankers` provider dictionary — not `Generators`, since the provider interface isn't named
`*Generator`), wired through `IHiveServiceBuilder.AddDocumentReranker`.
`CohereDocumentReranker` (`IronHive.Providers.OpenAI.Compatible.Reranking`, payloads in
`CohereRerankPayloads.cs`) talks to a Cohere-shaped `POST /rerank`
(<https://docs.cohere.com/reference/rerank>) — the shape self-hosted servers such as Infinity
(explicitly a "locally deployed Cohere rerank API"), vLLM's `/rerank`/`/v1/rerank`/`/v2/rerank`
(documented Cohere/Jina-compatible), and GPUStack's `/v1/rerank` (Jina-compatible, a superset of
Cohere's shape) implement, named for the wire protocol it actually speaks rather than
`OpenAICompatible*` (reusing an already-resolved `OpenAIConfig` only for connection settings,
matching the naming precedent set by `OpenAICompatible*` itself: named for the shape spoken, not
the package it lives in). Not every self-hosted rerank server follows this shape — HuggingFace's
Text Embeddings Inference (TEI) uses its own distinct request fields (`texts`/`raw_scores`/
`return_text` rather than `documents`/`model`/`top_n`) and is not compatible with this client.
`OpenAICompatibleServiceType` gains a `Rerank` flag (included in `All`) so
`AddOpenAICompatibleProviders` registers it alongside the other services.

`CohereDocumentReranker` takes an already-resolved `OpenAIConfig` (mirroring
`ChatCompletionMessageGenerator`) rather than `OpenAICompatibleConfig` directly, because the rerank
path is not always the chat/embeddings path on the same server: GPUStack serves chat/embeddings/
models at `/v1-openai/` but rerank at `/v1/` (llama-box backend only). `GpuStackServiceType` gains
a matching `Rerank` flag (included in `All`); `GpuStackConfig.ToRerankConfig()` (internal) builds
the `/v1/`-targeting `OpenAIConfig` alongside the existing `ToOpenAI()` for `/v1-openai/`.

### Removed — `GpuStackMessageGenerator` (merged into `OpenAICompatibleMessageGenerator`)

`GpuStackMessageGenerator` and `OpenAICompatibleMessageGenerator` were identical modulo the config
type they held (`GpuStackConfig` vs `OpenAICompatibleConfig`) — same dynamic-resolution wrapper,
same signature-based inner-generator swap, same `TokenLimitParameter` hand-off. That duplication had
already caused a real defect (0.19.0: a `TokenLimitParameter` fix landed on the OpenAICompatible side
and not the GPUStack one, because there was no single place to fix it). `GpuStackConfig` gains
`ToOpenAICompatible()` (internal), converting itself to an `OpenAICompatibleConfig` (`Path` set to
GPUStack's `/v1-openai/`, resolvers/`TokenLimitParameter`/`ConnectTimeout` carried over as-is —
dynamic base-URL/API-key rotation via `BaseUrlResolver`/`ApiKeyResolver` still works after conversion
since the same delegate is reused, not re-wrapped), mirroring the existing `ToOpenAI()`/
`ToRerankConfig()` converters on the same class. `GpuStackMessageGenerator.cs` is deleted;
`AddGpuStackProviders` now registers `new OpenAICompatibleMessageGenerator(config.ToOpenAICompatible())`.
No behavior change for either provider — this is a duplication removal, not a feature change.

### Added — `Images`/`Audio` flags on `OpenAICompatibleServiceType`/`GpuStackServiceType`

`OpenAIImageGenerator` and `OpenAIAudioProcessor` (`IronHive.Providers.OpenAI`) already take a plain
`OpenAIConfig`, same as `OpenAIEmbeddingGenerator`/`OpenAIModelFinder` — nothing OpenAI-specific stops
them from working against any OpenAI-compatible endpoint. `OpenAICompatibleServiceType` and
`GpuStackServiceType` each gain `Images`/`Audio` flags (both included in `All`), and
`AddOpenAICompatibleProviders`/`AddGpuStackProviders` register the two generators via `config.ToOpenAI()`
the same way embeddings and models already were. Support in practice depends on what the target
server/deployed models actually implement (e.g. GPUStack routes image requests to its SGLang backend
and audio to VoxBox) — registering the flag does not itself guarantee the server understands the call.

### Added — `SpeechToTextRequest.Diarized`

`OpenAIAudioProcessor.TranscribeAsync` selected the diarized transcription endpoint by checking whether
`Model` contained the substring `"diarize"` — a request that happened to name a diarization-capable model
without that substring silently got the plain (non-diarized) response shape. `SpeechToTextRequest` now
carries an explicit `Diarized` flag instead (named to match the vendor SDK's own
`AudioTranscriptionFormat.Diarized` and the adjective/state-flag convention used elsewhere in this
codebase, e.g. `Done`, `IsSuccess` — a bare verb read as "record in a diary", not "perform diarization").

`GoogleAIAudioProcessor.TranscribeAsync` previously ignored the request entirely and always forced a
structured JSON response (segments, speakers, timestamps) regardless of whether diarization was wanted,
paying for that constraint on every plain-transcript call. It now branches on `Diarized`: a plain-text
prompt with no response schema when `false`, the existing structured-output request when `true`.

### Changed — `GoogleAIEmbeddingGenerator.EmbedBatchAsync` chunks and parallelizes above 100 inputs

Google AI's `embedContent` accepts at most 100 inputs per call; a batch larger than that previously failed
against the vendor API with no indication of the limit. `EmbedBatchAsync` now splits the input into
chunks of at most 100, issues one request per chunk in parallel, and reassembles the results in original
input order.

### Added — per-tool `JsonSerializerOptions`

`FunctionTool.JsonOptions` (nullable, per-instance) now controls both argument deserialization and
result serialization, falling back to a new `JsonDefaultOptions.FunctionOptions` when unset —
mirroring the existing `Timeout` pattern (global default + per-tool override). `FunctionOptions`
starts from the same settings as the general-purpose `Options`, except `WriteIndented` is off: tool
results are consumed by the model as text, not read by a human, so indentation only costs tokens.
`FunctionToolFactory.DelegateDescriptor` carries `JsonOptions` through the delegate-registration path.

### Fixed — MCP tool content mapped to its CLR type name instead of real content

`McpTool.InvokeAsync` mapped every MCP `ContentBlock` through `ContentBlock.ToString()`, but only
`TextContentBlock` overrides it — image/audio/resource content was serialized as its own CLR type
name. Now maps text/image/audio blocks (and embedded text/blob resources) onto their matching
`MessageContent` types, with an unrecognized-MIME-type or unsupported-block-type text placeholder as
fallback, so `ToolOutput.Content` carries real content instead of garbage.

### Fixed — `OpenApiTool` JSON request body serialized with no `JsonSerializerOptions`

`OpenApiTool`'s JSON request body was serialized with zero `JsonSerializerOptions` (not even the
general-purpose default), so enums went out as raw numbers and property casing/escaping didn't match
what most external APIs expect. Now uses `JsonDefaultOptions.Options`.

### Added — `Generators`/`Finders`/`Processors` on every service, `IReadOnlyDictionary.GetOrFirstValue`

`IHiveService.GetMessageGenerator`/`GetEmbeddingGenerator` (0.22.0) special-cased raw provider access
for two of the six services. `Models`, `Messages`, `Embeddings`, `Images`, `Videos`, `Audio` now all
expose their registered-provider dictionary directly — `IModelService.Finders`, `IAudioService.Processors`,
and `Generators` on the other four — instead of each service growing its own `Get{}` accessor.

`IReadOnlyDictionary<string, TValue>.GetOrFirstValue(key)` (new extension, next to the existing
`IDictionary<string, object?>.TryGetValue<T>` in the same `System.Collections.Generic`-namespaced
`DictionaryExtensions`, so no new `using` is needed) replaces `GeneratorLookup`: pass a key to look it up,
or omit it to auto-select the sole registered entry and throw if none or more than one are registered.
Error messages name the entry by `typeof(TValue).Name` rather than a caller-supplied label. One shared
extension now backs all six services' provider lookup instead of a `Core`-internal helper only
`MessageService` and `HiveService` used.

`IHiveService.GetMessageGenerator`/`GetEmbeddingGenerator` are `[Obsolete]` — still work (they delegate to
`Messages.Generators.GetOrFirstValue`/`Embeddings.Generators.GetOrFirstValue`) but will be removed in a
future release. Use `Messages.Generators`/`Embeddings.Generators` directly instead.

### Fixed — provider network timeouts surfaced as a cancel, not a timeout

An SDK's or `HttpClient`'s own internal timeout cancels the in-flight request through a
`CancellationTokenSource` the caller never sees, which throws a bare `OperationCanceledException` —
indistinguishable in shape from the caller's own token being canceled. `RetryMiddleware`'s
`catch (OperationCanceledException) { throw; }` then silently treated a real timeout the same as a
user cancellation: no retry, and no way for a consumer to tell the two apart.

`AnthropicExceptionMapper`, `OpenAIExceptionMapper`, `GoogleAIExceptionMapper`, and the raw
`ChatCompletionHttpClient` (OpenAI-compatible / self-hosted servers) now check whether the caller's own
`cancellationToken` actually requested the cancellation; when it did not, the exception is rethrown as
`System.TimeoutException` instead, matching the convention `TimeoutMiddleware` already used.

**Behaviour change**: code that caught `OperationCanceledException` to detect a provider-side timeout
will no longer see it there — it now arrives as `TimeoutException`. A caller's own cancellation is
unaffected and still surfaces as `OperationCanceledException`.

### Added — `AudioMessageContent`

`MessageContent` gains an `"audio"` variant — `AudioMessageContent { Format, Base64 }`, shaped like
`ImageMessageContent`, with `AudioFormat` covering `Wav`/`Mp3`/`Flac`/`Aac`/`Ogg`/`Aiff`.

Wired into the two generators whose vendor API actually accepts audio input: GoogleAI (any of the 6
formats, via `Part.InlineData` — the same path images already use) and OpenAI-Compatible Chat
Completions (a new `input_audio` content part, `Wav`/`Mp3` only — the only two formats that API
accepts). Anthropic's Messages API and OpenAI's Responses API have no audio-input content block at
all, so both continue to reject `AudioMessageContent` via their existing "unsupported type" exception.
`ChatClientAdapter` maps Microsoft.Extensions.AI's `audio/*` `DataContent` the same way it already
mapped `image/*`.

### Breaking — `ToolOutput.Result` (string) replaced by `Content` (`MessageContent[]`)

A tool's result could only ever be a single opaque string, even when the underlying call produced
richer content (an image, a mix of text and media). `ToolOutput.Result` is gone; `ToolOutput.Content`
is an `IReadOnlyList<MessageContent>` instead. `Success`/`Failure` keep their `string?` overloads
(wrapping into a single `TextMessageContent`) and gain a `Success(IEnumerable<MessageContent>)`
overload for structured results.

`FunctionTool` now inspects the invoked method's return value: a `MessageContent` or
`IEnumerable<MessageContent>` (covariance covers `List<TextMessageContent>`, `MessageContent[]`, ...)
is carried through as-is; every other return type is still JSON-serialized into a single
`TextMessageContent`, unchanged from before.

All four `IMessageGenerator`s now translate `ToolOutput.Content` into their provider's native
tool-result wire shape where one exists: Anthropic's `tool_result` content blocks (text + image;
anything else degrades to a descriptive text block, since Anthropic has no other block types here)
and Gemini's `functionResponse` (text joined into the structured `Response`, image/audio content
added as `Parts[].InlineData` — genuinely multimodal). OpenAI's Responses API SDK exposes
`function_call_output.output` as a plain string only (confirmed on both 2.12.0 and 2.13.0 — the
only structured, multi-part tool-output item type is `ComputerCallOutputResponseItem`, specific to
the built-in computer-use tool, not general custom function tools), and this project's own
OpenAI-compatible Chat Completions wire DTO does the same for the `tool` role — both flatten
`Content` to text, joining `TextMessageContent`s and replacing anything else with a short
placeholder describing what was omitted.

### Breaking — `MessageToolChoice` renamed to `ToolChoice`, now a class hierarchy with multi-function support

`MessageToolChoice` (a sealed class wrapping a `MessageToolChoiceMode` enum) is now `ToolChoice`, an
abstract base with `AutoToolChoice`/`NoneToolChoice`/`RequiredToolChoice`/`FunctionToolChoice`
subclasses. `MessageGenerationRequest.ToolChoice`'s type follows. `ToolChoice.Function(...)` now takes
`params string[]` — `FunctionToolChoice.Names` can hold more than one name, forcing the model to one
of a named set rather than only ever a single specific function.

`ToolChoice` now reaches the wire on all four generators (previously only
`IronHive.Providers.OpenAI.Compatible` read it at all). Anthropic's `tool_choice`
(`ToolChoiceAuto`/`ToolChoiceNone`/`ToolChoiceAny`/`ToolChoiceTool`), GoogleAI's
`toolConfig.functionCallingConfig` (`AUTO`/`NONE`/`ANY`), and OpenAI's Responses API
`ResponseToolChoice` (`CreateAutoChoice`/`CreateNoneChoice`/`CreateRequiredChoice`) all map cleanly
for `Auto`/`None`/`Required`. A single-name `FunctionToolChoice` maps to Anthropic's `ToolChoiceTool`
and OpenAI's `ResponseToolChoice.CreateFunctionChoice`; OpenAI-Compatible sends
`{"type":"function","function":{"name":...}}` as before. Multi-name `FunctionToolChoice` is where the
wires diverge: GoogleAI's `functionCallingConfig.allowedFunctionNames` natively accepts a set of
names, so no extra work is needed there, but none of Anthropic's, OpenAI's, or OpenAI-Compatible's
`tool_choice` has a "one of these N" value — all three degrade to "require any tool"
(`ToolChoiceAny` / `CreateRequiredChoice()` / `tool_choice:"required"`) combined with the outgoing
tool catalog filtered down to just the named subset, the closest available approximation on those
wires.

(OpenAI's Responses API itself has an exact-match `tool_choice:"allowed_tools"` for this, but the
.NET SDK doesn't model it yet — see the comment in `OpenAIMessageGenerator.BuildOptions`.)

### Fixed — `FunctionTool` defaulted to a hard 60-second timeout on every call

`ToolOptions.Timeout` (the request-level, per-call timeout) already defaulted to unlimited, but
`FunctionTool.Timeout`/`FunctionToolAttribute.Timeout`/`FunctionToolFactory.DelegateDescriptor.Timeout`
independently defaulted to `60` (seconds) — so every `.NET`-method-backed tool silently failed after a
minute regardless of `ToolOptions.Timeout`. All three now default to `0`, meaning unlimited; `0` or
below skips the timeout race entirely. Set `Timeout` explicitly (on the tool, the attribute, or the
delegate descriptor) to restore a bound for a specific tool.

## 0.22.2 — 2026-09-08

### Fixed — `IronHive.Plugins.MCP`

- `McpSession.ConnectAsync`/`ReconnectAsync` no longer send a `ping` right after the
  `initialize` handshake. `McpClient.CreateAsync` already completes the handshake before
  returning, so the extra ping proved nothing about liveness; its only distinct effect was
  that a server which does not implement the `ping` utility moved the session to `Errored`,
  and because `McpClientManager` registers tools only from the `Connected` event, that
  server's entire toolset silently vanished with a state flag as the only signal.
  `HealthAsync` still pings — that is the explicit spec-level liveness check.
- `McpSession.ListToolsAsync` now moves the session to `Errored` (raising the `Errored`
  event) before rethrowing when the server fails `tools/list`. Previously the manager
  swallowed the fault and the session stayed `Connected` with zero tools and no event.

### Behaviour change

A server that rejects `ping` but completes `initialize` now **connects, and its tools are
registered** — previously that session went to `Errored` and the server contributed no tools.
Consumers that relied on the strict handshake check should call `HealthAsync`, which still
pings and still reports a non-compliant server.

## 0.22.1 — 2026-08-28

### Changed — `ModelContextProtocol` dependency

Updated `ModelContextProtocol` to 2.2.0 (previously 1.4.1). No public API changes — this
package's MCP integration is a client only (`McpClient.CreateAsync`/`ListToolsAsync`) with no
client capabilities configured, so it is unaffected by the capabilities the 2.0 protocol
revision deprecated (roots, sampling, logging).

## 0.22.0 — 2026-08-27

### Added — `IHiveService.GetMessageGenerator`/`GetEmbeddingGenerator`

A consumer registering providers through `HiveServiceBuilder` had no way to get back the raw,
provider-bound `IMessageGenerator`/`IEmbeddingGenerator` that `ChatClientAdapter`/
`EmbeddingGeneratorAdapter` (the M.E.AI bridge) require — `IHiveService.Messages`/`.Embeddings`
(`IMessageService`/`IEmbeddingService`) route by provider name per call and never hand out the
underlying instance. The only way to use the M.E.AI bridge was to construct a second, disconnected
provider instance by hand, duplicating whatever configuration the builder already held.

`IHiveService` now exposes:

```csharp
IMessageGenerator GetMessageGenerator(string? provider = null);
IEmbeddingGenerator GetEmbeddingGenerator(string? provider = null);
```

Both auto-select the sole registered provider when `provider` is omitted and exactly one is
registered, and throw `InvalidOperationException` when none or more than one is registered without
disambiguation — the same routing rule `IMessageService`'s internal lookup already used, now shared
via `IronHive.Core.Utilities.GeneratorLookup` so the two call sites cannot drift. An unregistered
`provider` throws `KeyNotFoundException`. `docs/ARCHITECTURE.md` and
`skills/ironhive/references/SERVICES.md`'s M.E.AI examples now use these instead of constructing a
second provider instance.

## 0.21.0 — 2026-08-26

### Added — `ChatOptions.ToolMode` now reaches the wire (`MessageGenerationRequest.ToolChoice`)

`Microsoft.Extensions.AI.ChatOptions.ToolMode` had no effect anywhere in the M.E.AI bridge:
`ChatClientAdapter.ConvertToRequest` never read it, and `MessageGenerationRequest` had no field
to carry it even if it had. A caller setting `ChatToolMode.None` to force a text-only response, or
`RequireAny`/`RequireSpecific` to force a tool call, produced the identical request as one that
left `ToolMode` unset — the model stayed free to decide either way, silently.
`MessageGenerationRequest` now exposes `ToolChoice: MessageToolChoice?` (new type,
`IronHive.Abstractions.Messages`), populated from `ChatOptions.ToolMode` in `ChatClientAdapter`.
`IronHive.Providers.OpenAI.Compatible` translates it into the OpenAI-compatible wire's
`tool_choice` field (`"none"`/`"required"`/`{"type":"function","function":{"name":...}}`); `None`
additionally omits the `tools` array from the request entirely, since some self-hosted backends
only partially honor `tool_choice` as a soft hint and still expose the tool grammar/schema
regardless of the field. Other providers do not yet read `ToolChoice` — unchanged (silently
ignored) behavior for those paths.

## 0.20.0 — 2026-08-24

### Added — `AgentInvokeOptions.Tools` (per-invoke tool override)

`IAgent.Tools` is set once at agent construction and, in consumers that cache/share `IAgent`
instances by name (e.g. Ironbees's `AgentRegistry`), mutating it directly to vary the tool set
per request would race across concurrent invocations of the same agent. `AgentInvokeOptions` now
exposes `Tools: IToolCollection?`, following the same per-request overlay convention as
`MaxTokens`/`Temperature`/etc.: when set, it overrides `IAgent.Tools` for that call only and
leaves the shared agent instance untouched; null keeps the agent's configured tools. `BasicAgent`
honors it in `CreateRequest`.

### Changed — `AIToolAdapter` (`IronHive.Core.Microsoft`) is now public and executes AIFunctions

Previously `internal` and declaration-only (`InvokeAsync` always threw `NotSupportedException`),
documented as existing solely so `ChatClientAdapter` could pass `ChatOptions.Tools` through to
`MessageGenerationRequest.Tools` for M.E.AI's own `FunctionInvokingChatClient` to execute.
Consumers integrating an M.E.AI `AIFunction`-shaped tool source (e.g. an MCP client's
`McpClientTool`) into IronHive's own tool-calling pipeline (`IHiveService.Messages`, or an
`AgentInvokeOptions.Tools` override) had no public path and had to hand-roll an equivalent
adapter. `AIToolAdapter` is now `public`, and `InvokeAsync` executes the wrapped `AIFunction`
(via `AIFunction.InvokeAsync`) when one is present, returning `ToolOutput.Failure` for a
declaration-only `AITool` or a thrown exception rather than leaking either as an unhandled
exception. `Parameters` now also recognizes any `AIFunctionDeclaration`, not just `AIFunction`.

## 0.19.1 — 2026-08-18

### Fixed — `AgentConfig.Tools`/`ToolOptions` were parsed but silently dropped when building an agent

`AgentService.CreateAgentFromConfig` (reached from `CreateAgentFromYaml`/`CreateAgentFromJson`/
`CreateAgentFromToml`/`CreateAgent(Action<AgentConfig>)`) never read `AgentConfig.Tools` or
`AgentConfig.ToolOptions` when constructing the resulting `BasicAgent` — a caller declaring
`tools: [...]` in YAML/JSON/TOML got a successfully-created agent whose `IAgent.Tools` was `null`,
so the declared tool silently never executed. No exception, no log.

`AgentConfigExtensions.Validate()` (already the single validation choke point for all four entry
points) now throws `NotSupportedException` when either field is populated, naming the fields and
pointing at the supported alternative (set `IAgent.Tools` directly on the constructed agent, or use
a framework with its own name-to-tool resolution, e.g. Ironbees's `AgentConfig.Tools` +
`IronhiveOptions.Tools`). `IronHive.Core` has no name-to-`ITool` registry of its own, so resolving
the names instead of rejecting them would require introducing one — out of scope for this fix and
not requested by any current consumer.

## 0.19.0 — 2026-08-11

### Fixed — GPUStack ignored `TokenLimitParameter`, always sending `max_completion_tokens`

`TokenLimitParameter` was added to `OpenAICompatibleConfig` and threaded through
`OpenAICompatibleMessageGenerator` to the inner Chat Completions generator, but `GpuStackConfig` never
gained the matching property and `GpuStackMessageGenerator` constructed its inner generator without
setting it — on both the initial construction and the resolver-driven swap in `GetOrUpdateInner()`. GPUStack
callers were pinned to the default `max_completion_tokens` with no way to switch to `max_tokens` for a
server that predates the rename, silently dropping the parameter server-side.

`GpuStackConfig.TokenLimitParameter` now exists with the same default (`MaxCompletionTokens`, no
regression) and reaches the inner generator at both construction sites, mirroring the sibling class.
`GpuStackMessageGenerator.EffectiveTokenLimitParameter` is added for the same observability reason as
the sibling's.

### Fixed — a keyless OpenAI-compatible provider no longer aborts service registration

`OpenAICompatibleConfig` documents the API key as optional, and the servers the package exists to
support — Ollama, LM Studio, vLLM, llama.cpp server — require no credential by default. Registering
one without a key nevertheless threw `ArgumentException: Value cannot be an empty string (Parameter
'key')` from `System.ClientModel`, because the model finder and the embedding generator are both
constructed eagerly by the registration helpers and reach `OpenAIClientFactory` with an empty key.
The documented registration examples were themselves affected, as was any caller reading a credential
from the environment with an empty-string fallback: the failure happened during `Build()`, before any
request, and named neither the provider nor the field.

An absent key is now carried as a placeholder credential. This is sent rather than dropped — requests
include an `Authorization` header with that value — so a server that rejects an unexpected credential
answers with an error that names it, instead of the previous crash before startup completed. A key
that is present is untouched, and the hand-rolled chat-completions path is unaffected because it never
used this factory.

`OpenAIConfig.Validate()` is unchanged but now documents what it actually answers: whether a
credential is present, not whether the configuration is usable. It is not a registration gate — a
keyless local server and a gateway that supplies the credential upstream are both valid without one.

### Fixed — MCP configuration equality was incomplete in both directions

`McpHttpClientConfig.Equals` omitted `OAuth`, so two configurations differing only in their credentials
compared equal. Both configurations also compared their collections — headers, arguments, environment — with
the default comparer, which is reference equality, so the same settings deserialised twice compared unequal.
The two mistakes point opposite ways and come from the same cause, and `GetHashCode` inherited both.

Equality now compares content: the OAuth redirect URI, client id, secret and scopes participate; headers and
environment compare by key and value; arguments compare in order, because command-line arguments are
position-sensitive. `GetHashCode` uses only the content-stable parts, so it cannot disagree with `Equals`.

Nothing gates on this today — the client manager reconnects unconditionally on update — so no behaviour
changes. An incomplete equality override is a trap for whatever starts to.

### Added — MCP transport mappings are asserted

The stdio transport takes a server name, a command and a working directory as three adjacent strings, so a
swap compiles and launches the wrong process, or the right one from the wrong place. The OAuth options take a
client id and a secret the same way. Both mappings are now built by named internal methods the tests assert,
with the transport construction doing nothing configuration-dependent, and both were verified by injecting
those swaps. The tests also pin that the transport mode is adapter policy rather than a vendor default, and
that absent optional fields stay absent instead of becoming empty collections.

### Changed — exception messages are English

Sixty-six exception messages across six assemblies were Korean. They are operator-facing at runtime and
part of what the packages ship, so a non-Korean-speaking operator could not triage a failure whose message
they could not read — and the reasoning that keeps Korean out of log pipelines applies equally to a message
pasted into an issue or a search: a Latin-boundary tokenizer indexes a Korean phrase as one opaque token,
and `grep` needs UTF-8-aware matching to find it.

Two of them named properties that do not exist. The Azure storage validation reported `ContainerName` and
`ShareName` as required; the property is `StorageName`, and the message now says which of the two roles it
plays. Several others now name the configuration property they are about (`AmazonS3Config.AccessKey`
rather than "an access key is required"), so the message points at the setting to change.

`ExceptionMessageLanguageConventionTests` keeps it that way. `LogLanguageConventionTests` already covers
`[LoggerMessage]` attributes by reflection, but exception messages are literals inside method bodies that
reflection cannot reach, so this reads the sources. Turning it on caught one more that a text search had
missed — a construction split across lines — and injecting Korean back into a message confirms the check
names the file, line and text. XML documentation is deliberately out of scope: it is Korean throughout by
established practice and is read at development time rather than emitted at runtime.

### Added — documentation drift is a test failure

The repository already required a document to be updated in the same commit as the surface it
describes. That rule was held by convention alone and was not kept: a single sweep found twenty-five
documented properties that no longer existed, across five guides, every one where a refactor had passed
through. `DocumentationConventionTests` now enforces it — each `new T { P = … }` in an example, and each
property in a documented type declaration, is resolved against the compiled assemblies by reflection.

Reflection rather than text matching is deliberate: a scratch regex pass over the same documents missed
two real failures on `ApiKeyCredential`, whose only member is a positional record parameter and so never
appears as a `{ get; }` declaration. The check also ignores string literals, which can contain what
looks exactly like an assignment (`"DefaultEndpointsProtocol=https;…"`), and lambda parameters (`ex =>`).

A third test asserts the check has documents and types to inspect at all. Both ways this guard could
fail silently — finding no documents, or resolving no type names — would otherwise read as a pass.

Known limits, deliberately not papered over: an initialiser containing a nested initialiser is skipped
rather than mis-parsed; a `new X { … }` naming a type that does not exist anywhere is skipped, because
that is indistinguishable from a vendor or framework type; and a type name that is ambiguous across
assemblies is skipped rather than checked against the wrong one.

### Documented — the OpenAPI plugin section described a different API

`docs/PLUGINS.md` had `OpenApiClientManager` constructed with no arguments and `AddOrUpdate` taking a
name and an options object carrying a spec URL, base URLs and a single credential. The manager takes an
`IToolCollection` and `AddOrUpdate` takes a constructed `OpenApiClient`; the options carry a *dictionary*
of credentials keyed by the spec's security-scheme name, default headers and a timeout, and nothing
else. Callers parse the specification themselves, and the request base URL comes from the spec's
`servers`.

The credential examples set `HeaderName` and `ApiKey` on `ApiKeyCredential`, which is a positional record
whose only member is `Value`, and named two types that do not exist (`BearerTokenCredential`,
`BasicAuthCredential`) in place of `HttpBearerCredential` and `HttpBasicCredential`. Where a key travels
— header, query, path or cookie — is decided by the specification, not the credential, which the section
now says. The tool-listing example called methods with the wrong names (`GetClient`, `GetToolsAsync`) and
an operation filter that does not exist.

### Documented — the service guide described a provider argument that lives elsewhere

`docs/SERVICES.md` showed `Provider` being set on the image, video and audio request objects. No such
property exists on any of them: the provider is a separate first argument to the service method. The
documented interfaces had the wrong method names too — `GenerateAsync`/`EditAsync`,
`TextToSpeechAsync`/`SpeechToTextAsync` instead of `GenerateImageAsync`/`EditImageAsync`,
`GenerateSpeechAsync`/`TranscribeAsync` — and omitted that parameter, so the signatures and the calls
were consistently wrong together and neither corrected the other.

The response shapes were wrong in the same direction: generated images and videos carry bytes, not a
`Url`, and a video response holds a single `Video` rather than a collection. Speech-to-text takes a
`GeneratedAudio`, not raw bytes with a `Language`, and its response exposes optional per-segment
transcription that was undocumented. The image message content example set `MediaType` and `Data`
where the type has `Format` (an `ImageFormat`) and `Base64`, and the search example repeated the
`TopK`/`Hits`/`Content` mistakes already corrected in the memory guide.

`docs/ORCHESTRATION.md` set `HandoffTarget.Condition`, which does not exist. The field is
`Description`, and it is not merely a label — the orchestrator renders it into the prompt as the basis
on which the model chooses a handoff target, so the guide now says that.

With this, every `new T { … }` example across `docs/` and `README.md` names only properties the types
actually have.

### Documented — storage configuration examples set properties the types do not have

Every registration example in `docs/STORAGES.md` and `docs/SETUP.md` that constructs a storage
configuration named at least one property that does not exist, so none of them compiled as printed:
`AmazonS3Config` takes `AccessKey` and `RegionCode`, not `AccessKeyId` and `Region`; `RabbitMQConfig`
takes `Host`, not `HostName`; `LocalVectorConfig` takes `DatabasePath` and `LocalQueueConfig`
`DirectoryPath`, not `Path`; and the Azure examples set `ContainerName` and `ShareName`, neither of
which exists — the container or share is `AzureStorageConfig.StorageName`.

That last one deserves the note it now carries: the registration call's first argument is also called a
storage name, but it is the logical name of the storage, while `StorageName` on the configuration is the
container or share. Swapping them creates the wrong container rather than failing. The Azure section
also now lists the `AuthType` alternatives, which were undocumented.

The queue example built a `MemoryContext` from the pre-refactor shape (`StorageName`,
`CollectionName`, `FilePath` as flat properties) and now constructs the real `Source`/`Target` pair.

### Documented — the memory-pipeline guide described an API that no longer exists

`docs/MEMORY.md` documented `MemoryContext` with nine flat properties — `SourceId`, `StorageName`,
`CollectionName`, `EmbeddingProvider`, `EmbeddingModel`, `FilePath`, `Text`, `Vectors`, `Metadata` — none
of which the type has. Those settings moved onto `IMemorySource` and `IMemoryTarget` implementations,
and the per-step data onto `Payload`. The custom-pipeline example was worse than incomplete: it declared
`Task<MemoryContext> ExecuteAsync(...)` returning the context, where the interface returns
`TaskStepResult`, and assigned `context.Text`, so the example as written did not compile.

The guide now describes the real shape — `Source`, `Target`, `Payload`, the polymorphic source and
target types, the documented target-narrowing step, and the `Payload` keys the built-in pipelines
exchange (`text`, `chunks`, `vectors`), each read from the pipeline that writes it. The example itself is
now a compiled test, so an interface change breaks the build rather than quietly outdating the prose.

`AnthropicConfig` in `docs/PROVIDERS.md` also misstated `ExtraHeaders` as `Dictionary` rather than
`IDictionary` and omitted `HttpClient`.

### Documented — `BaseUrl` means something different in the two OpenAI configurations

`OpenAIConfig.BaseUrl` is the complete endpoint: it reaches the vendor SDK verbatim and the adapter
adds no version segment, so `https://gateway.example.com` sends requests to `/responses` and `/models`
and every one of them 404s. `OpenAICompatibleConfig.BaseUrl` is the opposite — a server address, with
`Path` (default `/v1`) appended by the adapter. Two properties of the same name in the same provider
family with opposite contracts, and nothing but a 404 to tell them apart.

Neither is changed. A version segment is deliberately not synthesised for the plain configuration
because the rule differs per compatible service — GPUStack serves `/v1-openai` — and appending one
would corrupt paths the sibling configurations already build correctly. What was missing was the
statement of the contract, which is now in the XML documentation, in `docs/PROVIDERS.md`, and pinned at
the wire by `BaseUrlPathContractTests` rather than described only in prose.

The `OpenAIConfig` listing in `docs/PROVIDERS.md` also no longer describes members that do not exist
(`MaxRetries`), misstates the nullability of `BaseUrl`, or omits `Organization` and `Project`.

### Added — the `OpenAIConfig` to client mapping is asserted

`IronHive.Providers.OpenAI` had no test covering how its configuration reaches the vendor client, which
is the same blind spot that let a one-line base-URL misroute survive several releases in the Anthropic
adapter (0.18.0). Every field is now pinned to its own slot — endpoint, organization, project, network
timeout, transport — so a field routed elsewhere fails the build rather than a request.

### Fixed — samples no longer require every credential, and no longer name a private host

The console sample registered all four providers unconditionally with an empty-string fallback, so a
reader holding one API key could not run it: a provider that genuinely requires a credential rejects
an empty one during `Build()`. Providers are now registered only when their key is present. Both
samples also pointed their OpenAI-compatible provider at a private host; they now default to
`http://localhost:8080` and read `LOCAL_BASE_URL` instead.

## 0.18.0 — 2026-08-07

### Added — `GoogleAIConfig.Timeout` and `VertexAIConfig.Timeout`, and an explicit adapter default

Both configurations exposed the request timeout only through the vendor's `HttpOptions`, in
milliseconds, so a caller reading either one reasonably concluded the setting did not exist. They now
carry `TimeSpan? Timeout` alongside it, matching `AnthropicConfig`.

More importantly, the adapter now always supplies a value. Given none, the vendor SDK constructs a
bare `HttpClient` and keeps its 100-second default — which bounds the entire call for a non-streaming
request, and the wait for the first byte of a streaming one. Neither limit is announced anywhere, and
the resulting cancellation names no setting. `GoogleAIDefaults.Timeout` (ten minutes) is applied when
the configuration specifies nothing, so that default is never inherited silently.

Setting both `Timeout` and `HttpOptions.Timeout` throws rather than resolving by precedence. A
configuration that specifies the same thing twice in two units has no obvious winner, and a setting
that loses silently is the defect this change exists to remove. `HttpOptions` remains available for
everything else it carries, and a caller already using it for the timeout alone is unaffected.

**Behaviour change.** A Google AI or Vertex AI caller that configured no timeout previously had 100
seconds and now has ten minutes. Set `Timeout` explicitly to choose otherwise.

`docs/PROVIDERS.md` documents the new property; its Vertex example also had a `ProjectId` field that
does not exist on `VertexAIConfig`, now corrected to `Project`.

## 0.17.1 — 2026-08-07

### Fixed — `AnthropicConfig.BaseUrl` was assigned to the client's API key

`AnthropicClientFactory` wrote `BaseUrl` into `ClientOptions.ApiKey` and never assigned
`ClientOptions.BaseUrl`. Two consequences followed from that single line. A configuration pointing
at a proxy, gateway, or regional endpoint silently reached the vendor's default host, and the call
succeeded there with nothing in the configuration or the response indicating the substitution. And
because the key assignment is last-write-wins only when a key is present, a configuration that
authenticates with a bearer token — or relies on the vendor SDK's environment-variable fallback —
sent the base URL itself as the credential. The resulting authentication failure named neither
`BaseUrl` nor the factory.

**Regression teeth.** `AnthropicClientFactoryTests` asserts the config→client mapping directly
rather than compiling against it: a `BaseUrl`-only configuration must reach `BaseUrl` and must not
land in the credential slot. Nothing previously asserted that mapping, which is why a one-line
misroute survived several releases.

### Fixed — an injected `HttpClient` reintroduced a 100-second ceiling on time-to-first-byte

`OpenAICompatibleConfig.ToOpenAI()` and `GpuStackConfig.ToOpenAI()` construct an `HttpClient` in
order to set a connect timeout, and left `HttpClient.Timeout` at its 100-second default. That
default is applied ahead of the SDK's per-read network budget and wins, so `OpenAIConfig.TimeOut`
appeared to be ignored: a request whose first byte had not arrived within 100 seconds was cancelled
regardless of the configured value. Locally hosted OpenAI-compatible servers routinely exceed that
while loading a model or prefilling a long prompt, and the cancellation names neither the handler
nor the configured timeout. Both factories now disable the client-level timeout, matching what the
SDK's own default transport already does, which leaves `OpenAIConfig.TimeOut` as the single
effective ceiling. The connect timeout is unaffected, so an unreachable host still fails fast.

**Behaviour change, and only this one.** An endpoint that has not returned response headers within
100 seconds is now waited on until `OpenAIConfig.TimeOut` (ten minutes by default) instead of being
cancelled. Behaviour once headers have arrived is unchanged: the client-level timeout never bounded
the response body, which remains governed by the SDK's per-read network budget. Set `TimeOut`
explicitly to restore a shorter bound on time-to-first-byte.

`OpenAIConfig.HttpClient` now documents the same hazard for callers who supply their own instance.

## 0.17.0 — 2026-08-06

### Fixed — the `IChatClient` bridge dropped four of the five sampling parameters

`ChatClientAdapter` now forwards `ChatOptions.Temperature`, `.TopP`, `.TopK` and `.StopSequences`
to `MessageGenerationRequest`, on both the buffered and the streaming path. Previously only
`MaxOutputTokens` was mapped.

**What happened.** 0.15.0 restored the five sampling parameters to the request types and wired
them along the *agent* path (`AgentConfig.Parameters` → `BasicAgent` → providers). The
`Microsoft.Extensions.AI` bridge was not part of that change and kept mapping a single field, so
callers reaching IronHive through `IChatClient` — the standard MEAI entry point — had their
temperature silently ignored and sampled at the provider default. Same symptom as the 0.15.0
regression, one layer up: no error, no warning, only a response that does not honour the request.

**Behaviour change.** A caller that already sets `ChatOptions.Temperature` (or `TopP`/`TopK`/
`StopSequences`) will now see it applied where it was previously discarded. Provider coverage is
unchanged and still deliberately non-uniform — a provider that cannot accept one of these drops it
at its own adapter (Anthropic rejects `temperature`/`top_p`/`top_k` on models after Claude Opus
4.6), which is where that judgment belongs.

**Regression teeth.** Two structural tests replace the single-knob coverage that let this through:
`EveryDeclaredOptionKnob_ReachesItsRequestSink` drives every declared knob→sink pair through the
adapter one at a time, and `NoRequestSink_IsLeftUnmapped` fails when `MessageGenerationRequest`
gains a field `ChatOptions` already carries under the same name. `StopSequences` is copied rather
than aliased, so a caller mutating its own list after the call cannot change the request.

### Fixed — the embedding bridge reported the input count as a token count

`EmbeddingGeneratorAdapter` filled `GeneratedEmbeddings.Usage` with `InputTokenCount` =
`TotalTokenCount` = *the number of input strings*. Embedding two documents reported two tokens.
`EmbeddingResult` carries no usage information, so `Usage` is now left unset: a consumer feeding it
into cost or budget arithmetic is better served by "unknown" than by a confident wrong number.

### Fixed — a partial embedding batch was returned as if it were complete

`EmbeddingGeneratorAdapter` dropped results whose vector was null and returned the survivors.
`GeneratedEmbeddings` is positional — the caller matches `result[i]` to `input[i]` — so losing the
second of three embeddings did not return two of three results, it returned the *third* text's
vector under the second text's index, and every later pair shifted with it. A short list is still a
valid list, so nothing reported the mismatch; the visible outcome was a store quietly populated with
vectors attached to the wrong text.

`GenerateAsync` now throws `InvalidOperationException` when the provider returns a different number
of embeddings than there were inputs, naming both counts. A caller that needs per-input failure
detail should batch at a granularity where a failure is attributable.

### Fixed — `EmbeddingGenerationOptions.Dimensions` was accepted and never checked

A caller could request 512 dimensions, receive the model's native 1536, and be told nothing — after
which the vectors are silently incompatible with a store provisioned for the requested size.

`Dimensions` is documented as honoured *if supported*, so it is deliberately **not** rejected up
front: the request may well be satisfied by how the model or deployment is configured, and refusing
it a priori would break callers whose configuration already matches. Instead the request is now
compared against the vectors actually produced, and a mismatch throws `InvalidOperationException`
naming the requested and the actual size. Leaving `Dimensions` unset accepts the model's native size
exactly as before.

**Behaviour change.** A caller that sets `Dimensions` to a value this provider never honoured now
receives an error where it previously received differently-sized vectors in silence.

Callers reading `Usage` must now handle `null`. The previous value was not a coarse estimate of the
right quantity — it was a different quantity.

## 0.16.0 — 2026-08-06

### Added — the compatible provider chooses its output-length parameter

`OpenAICompatibleConfig.TokenLimitParameter` (and the same property on
`ChatCompletionMessageGenerator`) selects whether the request carries `max_completion_tokens` or
the pre-rename `max_tokens`. Default is `MaxCompletionTokens`, so existing behaviour is unchanged.

A server that predates OpenAI's rename does not reject the newer name — it ignores it. The limit
is therefore dropped in silence and the only symptom is a response longer than asked for. No
single name works everywhere, and the package cannot infer which one an arbitrary endpoint wants,
so this is a setting rather than a guess. `OpenAICompatibleMessageGenerator.EffectiveTokenLimitParameter`
exposes what the generator will actually send.

## 0.15.0 — 2026-07-28

### Fixed — sampling parameters reach the provider again (regression from 0.11.0)

`Temperature`, `TopP`, `TopK` and `StopSequences` are restored to `MessageRequest`,
`MessageGenerationRequest` and `AgentInvokeOptions`, and are wired from `AgentConfig.Parameters`
through `BasicAgent` to the providers.

**What happened.** Commit `1b38998` ("refactor(messages): simplify request parameter model",
2026-06-30) removed the `MessageGenerationParameters` base class and folded **only `MaxTokens`**
onto the request types. The other four were dropped. `AgentParametersConfig` kept exposing all
five and the TOML parser kept reading them, so an agent configured with `temperature = 0.2`
silently sampled at the provider default — a no-op with no error and no warning. Separately,
`IronHive.Flux`'s adapters stopped compiling against the removed properties, which is how the
regression surfaced.

**Provider coverage** — deliberately not uniform:

| Provider | Temperature / TopP | TopK | StopSequences |
|---|---|---|---|
| OpenAI | ✅ | — (not in the Responses API) | — |
| OpenAI.Compatible | ✅ | ✅ (`top_k`, ignored by servers that don't know it) | ✅ (`stop`) |
| GoogleAI | ✅ | ✅ | ✅ |
| Anthropic | **intentionally not forwarded** | **not forwarded** | ✅ |

Anthropic deprecated `temperature`/`top_p`/`top_k`; models released after Claude Opus 4.6 reject
any value with a 400. Forwarding them would convert a silent no-op into a hard request failure,
so they are dropped at the Anthropic adapter with a comment explaining why.

Regression guard: `tests/IronHive.Tests/Agent/SamplingParameterFlowTests.cs`.

## 0.14.0 — 2026-07-22

`MessageRequest` kept growing per-request options (`Suggestions`,
`ThinkingEffort`, `OutputFormat`, …) that agent-abstraction consumers could
never reach — `IAgent.InvokeAsync` had no options parameter, so wrappers like
Ironbees had nothing to pass through. This release opens that channel.

### Added

- **`AgentInvokeOptions`** (`IronHive.Abstractions.Agent`) — per-request
  options for `IAgent.InvokeAsync/InvokeStreamingAsync`: `PreviousId`,
  `ThinkingEffort`, `MaxTokens` (overrides the agent default), `ToolOptions`,
  `OutputFormat`, `Suggestions`, `MaxTurns`, and `Items`. `BasicAgent`
  overlays them on top of its agent-fixed defaults; null fields keep defaults.
- **Field-symmetry regression test** — every writable `MessageRequest`
  property must be classified as agent-fixed (`Provider`/`Model`/`System`/
  `Messages`/`Tools`) or exposed on `AgentInvokeOptions`, so future
  per-request options cannot silently become unreachable again.

### Changed (breaking, 0.x)

- **`IAgent` invoke methods** gain an optional `AgentInvokeOptions?` parameter
  before the cancellation token. Source-compatible for callers using named or
  omitted arguments; implementers must add the parameter. Positional
  `InvokeAsync(msgs, ct)` call sites need `InvokeAsync(msgs, null, ct)`.
- **`IAgentMiddleware`/`IStreamingAgentMiddleware`** receive `options` and a
  two-argument `next(messages, options)` — middleware must forward options.
- **`CachingMiddleware`** includes options in its cache key: identical
  messages with different per-request options no longer share a cache entry.
- **`OrchestratorAgentAdapter`** throws `NotSupportedException` when passed
  non-null options (fail-loud instead of silently ignoring them) — configure
  member agents or orchestrator options instead.

## 0.13.0 — 2026-07-14

`MessageService`'s ad-hoc turn state (four scattered locals threaded through a
do-while loop) became the blocker for giving `IMessageMiddleware` real turn
visibility, so it's now a proper `MessageContext`. Alongside: a naming
collision fix on structured-output config, and rate-limit errors join
context-overflow in the normalized exception taxonomy.

### Added

- **`RateLimitException`** (`IronHive.Abstractions.Exceptions`) — HTTP 429 /
  rate-limit errors from OpenAI, Anthropic, Google AI, and OpenAI-compatible
  backends (vLLM/GPUStack/llama.cpp) now normalize to this type instead of
  leaking as raw provider exceptions, mirroring `ContextOverflowException`'s
  per-provider mapping. Carries an optional `RetryAfter` when the provider
  exposes one (`retry-after` header, Gemini `RetryInfo.retryDelay`).
  `IronHive.Providers.OpenAI.Compatible`'s `ContextOverflowDetector` is
  renamed `ChatCompletionExceptionDetector` and split into a response-driven
  `DetectAsync` and a message-only `Detect`, since rate-limit detection needs
  the HTTP status code, not just the error body.
- **`MessageContext`** (`IronHive.Abstractions.Messages`) — the per-call state
  `MessageService`'s turn loop and `IMessageMiddleware` chain now share:
  `Request`, `MaxTurns`, `CurrentTurn`, `TrackedId`, `TurnReason`,
  `TokenUsage`, `CurrentMessage`, `Elapsed`, and `Items`. Construction and turn
  bookkeeping (`BeginTurn`/turn-state setters) stay internal to `MessageService`
  so middleware can read turn state but can't forge it to bypass loop control.
- **`MessageContextItems`** (`IronHive.Abstractions.Messages`) — a
  `Dictionary<string, object?>`-backed data bag flowing
  `MessageRequest.Items` → `MessageContext.Items` →
  `MessageResponse.Items`/`StreamingMessageDoneResponse.Items`, for middleware
  to pass data across turns or back out to the caller.

### Changed

- **`IMessageMiddleware.GenerateAsync`/`GenerateStreamingAsync` now take
  `MessageContext` instead of `MessageGenerationRequest`.** Existing
  middleware needs no request-shape changes (`context.Request` is the same
  `MessageGenerationRequest` as before) but gains access to turn state
  (`CurrentTurn`, `TokenUsage`, etc.) without a `MessageRequest` reference.
- **`MessageRequest.MaxLoopCount` renamed to `MaxTurns`.**
- **`OutputOptions` renamed to `OutputFormat`**, collapsing its mutually
  exclusive `Type`/`Schema(string)` fields into a single `JsonNode Schema`
  computed once via `For<T>()`/`For(string)`/`For(JsonNode)`/`For(JsonElement)`.
  `OutputOptions` collided in name/meaning with
  `ToolOutput`/`ToolMessageContent.Output` elsewhere in the codebase. This
  removes duplicated Type-vs-Schema branching from all four provider
  generators; Anthropic no longer delegates to the Anthropic SDK's
  reflection-based `StructuredOutput.CreateJsonFormat<T>()` and instead
  applies `AnthropicHelper.ToAnthropicCompatibleSchema`'s compatibility
  transform (`additionalProperties: false`, nullable-union flattening)
  directly to the shared `JsonNode` schema.
- **`MessageResponse.Model`** no longer gets `{provider}/{model}` formatting —
  it's now just `request.Model` as supplied by the caller.
- **Tool execution split** in `MessageService` into `ExecuteToolAsync` (shared
  per-tool logic), `ExecuteToolsAsync` (non-streaming), and
  `ExecuteStreamingToolsAsync` (streaming, progress events) — was one method
  handling both paths.

### Removed

- **`LimitedCounter`** (`IronHive.Core.Utilities`) — unused after the turn
  loop moved to `MessageContext.CurrentTurn`/`MaxTurns`.

## 0.12.0 — 2026-07-13

Follow-up to 0.11.0's `IMessageMiddleware`: a middleware (for example, one that
compacts context) can now signal its own out-of-band events mid-stream, which
`MessageService` couldn't carry. Also dropped an `ITool`
JSON-polymorphism mechanism that turned out to have no actual caller.

### Changed

- **`MessageService.GenerateStreamingMessageAsync` now passes through
  unrecognized `StreamingMessageResponse` types instead of throwing.**
  Previously any `IMessageMiddleware` that yielded a response type outside
  the fixed set (`Begin`/`Error`/`ContentAdded`/`ContentDelta`/
  `ContentUpdated`/`ContentCompleted`/`Done`) crashed the pipeline with
  `InvalidOperationException("Unexpected response type.")`. `StreamingMessageResponse`
  is a plain (non-sealed) `abstract class`, so a middleware can now define
  its own subtype and `yield return` it directly as a real-time signal to
  the caller — e.g. a compaction middleware emitting "compacting
  started"/"compacted" events at the moment they happen, rather than
  smuggling them through an out-of-band callback that the caller has to
  poll for on every subsequent chunk. All previously-known types are
  handled exactly as before; this only changes behavior for types that used
  to throw.

### Removed

- **`PolymorphicJsonConverter<T>`, `JsonPolymorphicNameAttribute`,
  `JsonPolymorphicValueAttribute`** (`IronHive.Abstractions.Json`) — a
  hand-rolled polymorphic-JSON mechanism used only by `ITool` (via
  `FunctionTool`/`McpTool`). No call site anywhere in IronHive or its
  consumers ever actually serializes an `ITool`-typed value through
  `JsonSerializer`; the attributes were a declared-but-unexercised
  contract. `ITool`, `FunctionTool`, `McpTool` no longer carry the
  `[JsonConverter]`/`[JsonPolymorphicName]`/`[JsonPolymorphicValue]`
  attributes.

## 0.11.0 — 2026-07-10

Two threads: a generic interception point for the message-generation loop
(requested to control tool-invoke input/output and wrap generator calls for
retry/compaction/error-handling), and a correctness pass on the 0.9.0
context-overflow exception mapping after verifying each provider's actual
SDK/error shape via reflection instead of assumption.

### Added

- **`IMessageMiddleware`** (`IronHive.Abstractions.Messages`) — a next-chain
  middleware wrapping `MessageService`'s generator calls, both streaming and
  non-streaming (default-interface pass-through, so a middleware can opt into
  just one). Register globally via `HiveServiceBuilder.AddMessageMiddleware()`;
  `MessageService` composes the chain once per call and drives every
  loop iteration through it, so a middleware can inspect/mutate the request
  before each round (e.g. compact history) or wrap `next()` in try/catch for
  retry/error-handling.
- **`ToolOptions.OnBeforeInvoke` / `OnAfterInvoke`** — delegates receiving the
  full `ToolMessageContent` (not just name/output) around each tool
  invocation. `OnBeforeInvoke` can short-circuit the real tool call by
  pre-filling `Output`. Replaces `OutputTransform`.
- **`GoogleAIExceptionMapper`** — Gemini API context-window overflow
  (`ClientError { StatusCode: 400, Status: "INVALID_ARGUMENT" }`, message
  "input token count (X) exceeds the maximum number of tokens allowed (Y)")
  was previously undetected entirely; now maps to `ContextOverflowException`
  like the other three providers.

### Changed

- **Provider exception mappers hardened to real SDK types**, found via
  reflecting the pinned `Anthropic`/`OpenAI`/`Google.GenAI` package
  assemblies rather than assuming `.Message` shape:
  - Anthropic now gates on `AnthropicApiException { ErrorType:
    ErrorType.InvalidRequestError }` (was the base `AnthropicException`
    catch-all) and reads `ResponseBody` instead of `.Message` (which the SDK
    prefixes with `"Status Code: {code}"`).
  - OpenAI detects via `ClientResultException.Message`, which the SDK embeds
    `error.code`/`error.message` into for the Responses API. The Responses
    API's real overflow text carries no token counts, so
    `ContextOverflowException.ContextWindow` is expected to be null there;
    the legacy Chat-Completions-style numeric regex is kept only as a
    best-effort fallback.
- **Renames**, all under `IronHive.Abstractions`/provider assemblies:
  - `ContextWindowExceededException` → `ContextOverflowException`.
  - `ExceptionMappingExtensions` → `ExceptionExtensions`;
    `MapExceptions` → `MapException` (singular — it maps the one exception a
    call threw).
  - Each provider's `ContextWindowErrorMapper` → `{Provider}ExceptionMapper`
    with a single `Map(Exception)` entry point (collapsed the previous
    `Map`/`Detect`/`ExtractErrorCode` split), structured so a matched error
    returns from inside an `if` and the method always falls through to
    `return null` — meant to make adding another error category later just
    another sibling `if` block.
  - `IronHive.Providers.OpenAI.Compatible`'s `ContextOverflowDetector` →
    `ChatCompletionExceptionDetector`, now returns the `HiveException` base
    type (not `ContextOverflowException` specifically) for the same
    future-extensibility reason.
- **`ToolOutputFilter`** moved out of `IronHive.Core.Tools` into
  `IronHive.Core.Utilities.TextCompactor` — it was designed to attach to
  `ToolOptions.OutputTransform` specifically; now that hook is gone, its
  JSON→CSV/whitespace/truncation algorithms are exposed as plain
  `string`-in/`string`-out utility functions decoupled from `ToolOutput`, for
  callers to wire into `OnAfterInvoke` (or anywhere else) themselves.

### Breaking

- **`ContextPolicy` / `IMessageCompactor` / `MessageRequest.ContextPolicy`
  removed** (shipped 0.9.0–0.10.0). The merge that landed 0.10.0 had a
  conflict in `MessageService.cs` that was resolved in favor of
  `IMessageMiddleware`, silently dropping `ContextPolicy`'s actual
  enforcement code — the `Abstractions` types and `MessageRequest` property
  survived the merge unused. Rather than re-wire a parallel hook mechanism,
  proactive budget/compaction is now just another `IMessageMiddleware`:
  inspect `MessageGenerationRequest`/token usage before calling `next()`.
- **`ContextOverflowException.PromptTokens` and `IsPreflightRejection`
  removed.** `PromptTokens` is dropped entirely — `ContextWindow` is the only
  field now (OpenAI's Responses API never reports prompt token counts on
  overflow, so the field was unreliable across providers anyway).
  `IsPreflightRejection` was only ever set by `ContextPolicy`'s preflight
  check, above.
- **`ContextOverflowException.ContextWindow`** is a plain settable property
  (was `init`-only).
- **`ToolOptions.OutputTransform` removed**, replaced by
  `OnBeforeInvoke`/`OnAfterInvoke` above. Callers wiring `ToolOutputFilter`
  should call `TextCompactor.Compact(...)` from within `OnAfterInvoke` instead
  (see `docs/TOOLS.md`).

## 0.10.0 — 2026-07-07

Pipeline-state completion of the 0.9.0 `ContextPolicy` surface (a
persistence-aware `IMessageCompactor` cannot compute its
store-relative summary boundary without knowing which messages the pipeline
added mid-loop, nor merge correctly when compaction fires twice in one request).

### Added

- **`MessageCompactionContext.OriginalMessageCount`** (required) — the number of
  messages present at request start. On the first compaction, everything past
  this index in `Messages` was appended by the tool loop and is not yet in the
  consumer's store.
- **`MessageCompactionContext.PreviousCompactedMessages`** — the message list
  returned by the immediately preceding `CompactAsync` in the same request
  (null on first compaction), so a second compaction can build on the first
  instead of re-summarizing its own output or merging against a stale baseline.
- **Documented pipeline invariant** — the pipeline only appends after the
  baseline list (original or previously compacted messages); it never reorders,
  clones, or mutates existing messages. Both new properties derive their
  boundary semantics from this now-explicit contract. Also documented: the
  compactor may fire multiple times per request (sequentially), so per-request
  state must come from the context, not compactor instance fields.

### Breaking

- Constructing `MessageCompactionContext` now requires `OriginalMessageCount`.
  Only affects code that builds the context manually (e.g. compactor unit
  tests); the pipeline always supplies it. A defaultable property was rejected
  because a silent `0` reproduces the exact wrong-boundary defect class this
  release removes.

## 0.9.0 — 2026-07-05

First slice of the domain exception taxonomy: context-window overflow errors are
now typed instead of leaking as raw provider strings (a 32k local model receiving
a 42k-token request left the caller no way to detect the overflow without string
parsing).

### Added

- **`IronHive.Abstractions.Exceptions`** — new `HiveException` base type and
  `ContextWindowExceededException` (`PromptTokens`, `ContextWindow`,
  `IsPreflightRejection`). Providers normalize their vendor-specific overflow
  errors to this type; consumers can `catch` it and compact/truncate/re-route.
- **Provider mapping** across all three built-in surfaces, non-streaming and
  streaming (including GPUStack mid-stream `error:` lines):
  - `IronHive.Providers.OpenAI.Compatible` — llama.cpp/GPUStack
    `exceed_context_size_error` (with `n_prompt_tokens`/`n_ctx` extraction) and
    vLLM/OpenAI-compatible `context_length_exceeded`.
  - `IronHive.Providers.OpenAI` — SDK `ClientResultException` with
    `context_length_exceeded` / "maximum context length".
  - `IronHive.Providers.Anthropic` — SDK errors with
    "prompt is too long: X tokens > Y maximum".
- **`ExceptionMappingExtensions`** (`IronHive.Abstractions.Extensions`) —
  provider-neutral `Task<T>.MapExceptions(...)` / `IAsyncEnumerable<T>.MapExceptions(...)`
  helpers that providers use to translate SDK exceptions at the call boundary.
- **`MessageRequest.ContextPolicy`** (opt-in) — proactive input-token budget
  enforcement before every provider call, including each tool-loop iteration.
  `MaxInputTokens` is consumer-supplied (model metadata lookup stays an app-layer
  concern, e.g. TokenMeter); estimation uses the provider's `CountTokensAsync`
  first and an opt-in `FallbackEstimator` for providers that don't support
  counting (an active policy with no estimation path is an explicit
  configuration error, never a silent no-op). `OnOverflow`:
  - `Fail` (default) — throws `ContextWindowExceededException`
    (`IsPreflightRejection = true`) before any network call.
  - `Compact` — delegates to a consumer-supplied `IMessageCompactor`
    (summarize/persist strategy is app domain; no default implementation),
    re-checks, and fails if still over budget.
  Message truncation is deliberately not provided: naive oldest-first dropping
  can break tool_use/tool_result pairing invariants and no consumer demands it.

### Breaking

- For the overflow case only, `IronHive.Providers.OpenAI.Compatible` now throws
  `ContextWindowExceededException` where it previously threw
  `HttpRequestException`; other errors are unchanged. Consumers catching
  `HttpRequestException` specifically to detect overflow should catch the new
  type instead.

## 0.8.3 — 2026-07-03

Reverts the 0.8.2 split-surface design in favor of dedicated generators per
package, then moves the Chat Completions generator off the OpenAI SDK onto a
raw HTTP/JSON client so vendor reasoning fields are actually reachable.

### Breaking

- **`OpenAIApiSurface` enum and `OpenAIConfig.Api` removed.** No more surface
  selection: `IronHive.Providers.OpenAI` implements the Responses API only
  (`OpenAIMessageGenerator`); `IronHive.Providers.OpenAI.Compatible`
  (including GPUStack) owns Chat Completions outright via
  `ChatCompletionMessageGenerator`, since each package is now scoped to a
  single wire protocol.
- **`OpenAIResponseMessageGenerator`/`OpenAIChatMessageGenerator` removed.**
  `OpenAIMessageGenerator` is a direct Responses API implementation again
  (not a dispatcher), and the Chat Completions implementation lives at
  `IronHive.Providers.OpenAI.Compatible/ChatCompletion/ChatCompletionMessageGenerator`.

### Changed

- **`ChatCompletionMessageGenerator` moved off the OpenAI SDK onto a raw
  HTTP/JSON client** (`ChatCompletion/ChatCompletionHttpClient.cs`). The
  SDK's typed models have no slot for `reasoning_content` (emitted by
  Ollama/vLLM-style reasoning models) and expose no raw-JSON escape hatch
  during streaming ([openai-dotnet#813](https://github.com/openai/openai-dotnet/issues/813)),
  so those vendor fields were unreachable.
  - **`ExtraBodyJsonConverter`/`ExtraBodyJsonConverterFactory`** deep-merge
    vendor request extensions (`thinking_token_budget`,
    `chat_template_kwargs`) and recover unknown response fields such as
    `reasoning_content`.
  - **`ThinkingEffort`** maps to `reasoning_effort` plus vendor-specific
    overrides for Qwen/DeepSeek/Granite-style hybrid reasoning models.
  - **GPUStack's bare `error: <message>` SSE line** (not an HTTP error) is
    now handled during streaming.
- **`MessageService`** copies `request.Messages` into a new `List<Message>`
  before mutating it in the send/stream loops, instead of mutating the
  caller's list in place.
- Bumped `Anthropic` 12.34.0 → 12.35.1, `OpenAI` 2.11.0 → 2.12.0, `AWSSDK.S3`
  4.0.100 → 4.0.100.2, `Tomlyn` 2.9.0 → 2.10.1.

### Notes

- `README.md`/`docs/PROVIDERS.md` updated: `IronHive.Providers.OpenAI` is
  documented as Responses-API-only; Chat Completions coverage moved to
  `IronHive.Providers.OpenAI.Compatible`.
- ConsoleApp sample updated to exercise the compatible provider alongside
  OpenAI/Anthropic/GoogleAI.

## 0.8.2 — 2026-07-03

Fixes a silent runtime break introduced in 0.7.9 where the entire OpenAI provider
family routed chat through the OpenAI-proprietary **Responses API**
(`POST /v1/responses`), returning `404 Not Found` on every Chat-Completions-only
endpoint (self-hosted / OpenAI-compatible servers). The switch was intended for first-party OpenAI only;
`OpenAICompatible`/GPUStack delegating to the Responses generator was the defect.
Still present in 0.8.0/0.8.1 — the structural refactor in those releases did not
touch the OpenAI provider files.

### Added

- **`OpenAIApiSurface` enum** and **`OpenAIConfig.Api`** selector — choose between
  `ChatCompletions` (`/v1/chat/completions`) and `Responses` (`/v1/responses`).
- **`OpenAIChatMessageGenerator`** — Chat Completions implementation over the
  official OpenAI SDK (`GetChatClient`). Covers text, tools, images, streaming,
  and local token estimation.
- **`OpenAIResponseMessageGenerator`** — the prior Responses implementation,
  extracted from `OpenAIMessageGenerator` (unchanged behavior).

### Changed

- **`OpenAIMessageGenerator` is now a dispatcher** that routes to the surface
  selected by `OpenAIConfig.Api`. Constructors are unchanged, so existing
  registrations keep working: first-party OpenAI defaults to `Responses`.
- **`AddOpenAICompatibleProviders` and the GPUStack provider now default to Chat
  Completions.** Their `ToOpenAI()` sets `Api = ChatCompletions`, so they target
  `/v1/chat/completions` — the surface Ollama, LM Studio, vLLM, llama.cpp server,
  and GPUStack implement. This is the fix for the 404 regression.

### Notes

- The Chat Completions surface has no reasoning-input block: prior assistant
  `thinking` content is not replayed, and `ThinkingEffort` is not mapped there
  (compatible servers generally reject `reasoning_effort`). Use the `Responses`
  surface for reasoning.
- Per-provider API surfaces are documented in `docs/PROVIDERS.md` and `README.md`.

## 0.8.1 — 2026-07-02

Follow-up hardening to the `Files` parsers introduced in 0.8.0.

### Breaking

- **`IFileParser.CanParse` drops the unused `mimeType` parameter** —
  `CanParse(fileName)`. `FileParserService` never passed it.
- **`ExcelParser`/`WordParser`/`PowerPointParser` now throw
  `InvalidOperationException`** on missing required parts (workbook, document
  body, slide list) instead of silently returning an empty block list.
- **Parsers no longer swallow exceptions.** The blanket try/catch around each
  `ParseAsync` is removed; malformed documents now propagate exceptions
  instead of failing silently. Per-image extraction still fails individually.

### Added

- **`WordParser`/`PowerPointParser` extract embedded images** as `ImageBlock`,
  matching `PdfParser`.

## 0.8.0 — 2026-07-01

This release is a sweeping structural refactoring across tools, services, models,
MCP, and files. Almost every public API surface has changed. **Every consumer of
IronHive must update call sites before upgrading.**

### Breaking

#### Tools pipeline

- **`ToolItem` removed.** `MessageRequest.Tools` and `IAgent.Tools` are now
  `IToolCollection?` instead of `IEnumerable<ToolItem>?`. Remove all `ToolItem`
  construction; pass an `IToolCollection` directly.
- **`FromOptionsAttribute` removed.** Parameter binding from an options object is
  no longer supported by `FunctionToolFactory`.
- **`ToolInput.Options` removed.**
- **`IHiveServiceBuilder` registration helpers removed:** `AddTool`,
  `AddWorkflowStep`, `AddToolInitializer`, `AddFunctionTool<T>` (and the MCP /
  OpenAPI builder extensions that relied on them). Use
  `ToolCollectionExtensions.AddFunctionTool<T>` on `IToolCollection` at call site.
- **`ToolInput.Services` removed.** `ToolInput` is now a pure data object.
  `FunctionTool` receives `IServiceProvider` at construction via
  `FunctionToolFactory`.
- **`IToolOutputFilter` interface deleted.** Use `ToolOutputFilter` (the
  standalone utility class) directly, or supply the new
  `ToolOptions.OutputTransform` delegate.
- **`ToolOptions.OutputFilter` renamed to `OutputTransform`** (`Func<string,
  ToolOutput, ToolOutput>?`).
- **`MessageService` constructor simplified** — accepts only generators; holds no
  external dependencies.

#### Service container

- **`IHiveService.Workflows` removed.** `WorkflowFactory` is no longer managed by
  `HiveService`.
- **`HiveServiceBuilder.Build()` no longer creates an internal
  `ServiceCollection`.** `CompositeServiceProvider` is deleted; callers must
  supply `IServiceProvider` explicitly where needed (e.g., `CreateMemoryWorker`).

#### Models

- **`ModelSpec` family renamed to `ModelCard`.**
  `IModelSpec` → `IModelCard`, `ModelSpecList` → `ModelCardList`,
  `ChatModelSpec` → `LanguageModelCard`, `EmbeddingModelSpec` →
  `EmbeddingModelCard`, `GenericModelSpec` → `ModelCard`.
- **Compatibility adapters removed:** `ChatClientAdapter`,
  `EmbeddingGeneratorAdapter`, `AIToolAdapter` and their tests are deleted.
  The `Microsoft/` integration layer is preserved under `IronHive.Core`.
- **`IronHiveTelemetry` renamed to `HiveTelemetry`** (moved to
  `IronHive.Core/Utilities/`).
- **`AssemblyExtensions` and `HttpMessageExtensions` removed.**

#### MCP

- **`McpSseClientConfig` renamed to `McpHttpClientConfig`.** Update all config
  construction and DI registration.

#### Files

- **`IFileDecoder<T>`, `IFileExtractionService<T>`, `IFileMediaTypeDetector`
  removed.** Replace with `IFileParser` / `IFileParserService`.
- **`FileExtractionService` removed.** Use `FileParserService`.
- All `Decoder` and `Detector` implementations under `Files/Decoders/` and
  `Files/Detectors/` are deleted.

#### Resilience / Streaming

- **`Resilience` namespace removed:** `ResilienceOptions`, `ResiliencePipelineFactory`,
  `ResilientMessageGenerator` deleted.
- **`Streaming` namespace removed:** `IStreamState`, `IStreamStateManager`,
  `StreamStateOptions`, `InMemoryStreamStateManager`, `ResumableStreamingGenerator`,
  `StreamState` deleted.
- **`DelegatingMessageGenerator` removed** from `IronHive.Abstractions`.

### Added

- **`ToolCollectionExtensions`** (`IronHive.Core.Extensions`): `AddFunctionTool<T>`,
  `AddFunctionTool(instance)`, `AddFunctionTool(delegate)` — replaces the old
  builder-level helpers; attach tools to an `IToolCollection` at the call site.
- **`FunctionTool` DI injection.** `FunctionToolFactory` now accepts
  `IServiceProvider?` on all `CreateFrom` overloads; the provider is captured by
  the tool instance rather than flowing through `ToolInput`.
- **`IFileParser` / `IFileParserService`** with five built-in parsers:
  `PdfParser`, `WordParser`, `ExcelParser` (new), `PowerPointParser`,
  `ImageParser`. Unsupported files are classified as text or binary via a
  null-byte heuristic.
- **`FileBlock`** (`TextFileBlock`, `ImageFileBlock`, `BinaryFileBlock`) with
  `JsonPolymorphic` / `JsonDerivedType` attributes for serialization.
- **`McpHttpClientConfig`** adds OAuth 2.0 support for MCP HTTP streams.
- **`HiveTelemetry`** replaces the old `IronHiveTelemetry`.

## 0.7.9 — 2026-07-01

This release first publishes a series of message-contract refactorings that had
landed on `main` after 0.7.8 (`f88b366`) but were never version-bumped, so they
were absent from nuget. **It is a breaking release for any consumer of the
message/tool abstractions** (ironhive-agent, iron-prow, ironhive-host,
ironhive-flux, ironbees).

### Breaking

- **Message type hierarchy flattened.** `Roles/AssistantMessage` and
  `Roles/UserMessage` subclasses are removed; their data is folded into
  `Message`. Code that pattern-matches on those subtypes must switch on
  `Message` and its `Role`.
- **Request parameter model simplified.** `MessageGenerationParameters` is
  removed and replaced by focused option records: `OutputOptions`,
  `ToolOptions`, and `SuggestionOptions` on the request.
- **Tool-limit validation removed.** `ToolLimitBehavior`, `ToolLimitValidation`,
  and `ToolLimitValidationExtensions` are deleted.
- **Tool output filter renamed and promoted to Abstractions.**
  `IToolResultFilter` → `IToolOutputFilter` (now in `IronHive.Abstractions.Tools`);
  `ToolResultFilter` → `ToolOutputFilter`; `ToolResultFilterOptions` →
  `ToolOutputFilterOptions`.
- **New interface members.** `CountTokensAsync` is added to `IMessageGenerator`
  and `IMessageService`; custom implementers must implement it.

### Added

- **Suggestion extraction.** `Suggestion`, `SuggestionOptions`, and
  `SuggestionCollector` support extracting follow-up suggestions from a
  generation, opt-in via `SuggestionOptions` on the request.
- **`CountTokensAsync`** across all built-in providers (OpenAI, Anthropic,
  GoogleAI, GPUStack).
- **Generic OpenAI-compatible provider** (`IronHive.Providers.OpenAI.Compatible`):
  `AddOpenAICompatibleProviders(name, config, serviceType)` targets any
  OpenAI-compatible HTTP endpoint (Ollama `:11434`, LM Studio `:1234`,
  vLLM `:8000`, llama.cpp server) by host:port with a shared `/v1` path.
  `OpenAICompatibleConfig` is key-optional (`IsUsable` vs `IsConfigured`) for
  LAN services and idempotently appends the path. GPUStack keeps its dedicated
  provider for its `/v1-openai/` quirk.

### CI

- CI now also triggers on `tests/**` and `.github/workflows/ci.yml` changes, and
  supports `workflow_dispatch`. Previously the `src/**`-only push filter let a
  test-only fix land without re-running CI, producing a stale red badge over a
  green tree.
