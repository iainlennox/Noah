using System.Diagnostics;
using System.Text.Json;
using Noah.Core.Context;
using Noah.Core.Di;
using Noah.Core.Guards;
using Noah.Core.Hooks;
using Noah.Core.Sessions;
using Noah.Core.Tools;
using Noah.Core.UI;
using Noah.Sdk.Agent;
using Noah.Sdk.Hooks;
using Noah.Sdk.LLM;
using Noah.Sdk.Models;
using Noah.Sdk.Session;
using Noah.Sdk.Tools;
using Noah.Sdk.UI;

namespace Noah.Core.Engine;

/// <summary>
/// The agent loop: context engineering, streaming LLM calls, tool execution
/// pipeline, lifecycle hooks and session-tree persistence. Sat on top of by the
/// four interface modes (TUI / JSON / RPC / SDK).
/// </summary>
public sealed class Agent : IAgent, IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly List<Action<AgentEvent>> _observers = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _sessionId = Guid.NewGuid().ToString("N");
    private readonly string _workingDirectory;
    private CancellationTokenSource? _activeCts;
    private LlmProviderOptions _requestOptions;
    private readonly ModelCatalog? _catalog;
    private string? _activeProfile;
    private bool _disposed;
    private bool _shutdownDispatched;
    private bool _sessionStarted;
    private string? _guardAbort;
    // The shortened history the model last worked from, and the turn it belongs to.
    private (Guid Node, IReadOnlyList<ChatMessage> History)? _condensed;

    public Container Services { get; }
    public ILLMClient Llm { get; private set; }
    public LlmProviderOptions Options => _requestOptions;
    public ToolRegistry Tools { get; }
    public HookCollection Hooks { get; }
    public SessionTree Tree { get; }
    public ContextEngine Context { get; }
    public SkillRegistry Skills { get; }
    public GuardRail Guards { get; }
    public string WorkingDirectory => _workingDirectory;

    public string Model => _requestOptions.Model;

    /// <summary>The named profile currently active, or null when running the default model.</summary>
    public string? ActiveProfile => _activeProfile;

    /// <summary>Configured model profiles, marked with the active one. Empty when none are configured.</summary>
    public IReadOnlyList<ModelProfileInfo> ModelProfiles
    {
        get
        {
            if (_catalog is null) return Array.Empty<ModelProfileInfo>();
            return _catalog.Names
                .Select(name => new ModelProfileInfo(
                    name,
                    _catalog.Options(name)?.Model ?? string.Empty,
                    string.Equals(name, _activeProfile, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
    }

    /// <summary>The profile <c>consult_model</c> would use by default, or null when none is available.</summary>
    public string? ConsultModel => _catalog?.ResolveConsult(null, _activeProfile);

    /// <summary>Named <c>consult_model</c> system prompts; extensions may register domain roles.</summary>
    public ConsultRoleRegistry ConsultRoles { get; }

    /// <summary>
    /// When false, tool schemas are withheld from the model (advice-only mode) —
    /// the model cannot emit tool calls at all.
    /// </summary>
    public bool ExposeTools { get; set; } = true;

    /// <summary>Maximum model/tool round-trips allowed in one user turn.</summary>
    public int MaxIterations { get; set; } = 80;

    /// <summary>Waits before repeating a request that failed for a passing reason; empty turns retries off.</summary>
    public IReadOnlyList<TimeSpan> TransientRetryDelays { get; set; } = TransientRetry.DefaultDelays;

    /// <summary>Where an unreadable session file was kept when this session started, or null.</summary>
    public string? DamagedSessionPath { get; init; }

    public string SessionId => _sessionId;

    public bool IsBusy => _activeCts is not null;

    /// <summary>
    /// Provider-reported usage for the most recent model response, updated on
    /// every iteration of the agent loop. Null until the first response arrives.
    /// </summary>
    public TokenUsage? LastUsage { get; private set; }

    /// <summary>Context currently occupied, or null before the first request.</summary>
    public ContextUsage? ContextUsage { get; private set; }

    /// <summary>
    /// Diagnostic mode: raw provider SSE lines are surfaced as
    /// <see cref="AgentEventKind.ProviderChunk"/> events and each finished turn
    /// emits a <see cref="AgentEventKind.TurnStats"/> event with the provider's
    /// finish_reason and token counts. Off by default.
    /// </summary>
    public bool DebugStreaming { get; set; }

    /// <summary>
    /// When enabled, the turn is aborted if the same substantial text block is
    /// generated <see cref="RepetitionGuardRepeats"/>+1 times consecutively,
    /// so a model stuck in a loop cannot burn thousands of tokens.
    /// </summary>
    public bool RepetitionGuardEnabled { get; set; } = true;

    public int RepetitionGuardRepeats { get; set; } = 5;

    public IReadOnlyList<ToolSchema> AgentTools => Tools.Schemas;
    IReadOnlyList<ToolSchema> IAgent.Tools => Tools.Schemas;

    public Agent(Container services, string workingDirectory, LlmProviderOptions? options = null)
    {
        Services = services;
        _workingDirectory = workingDirectory;
        Llm = services.Get<ILLMClient>();
        _requestOptions = options ?? services.Get<LlmProviderOptions>();
        _catalog = services.GetService(typeof(ModelCatalog)) as ModelCatalog;
        Tools = services.Get<ToolRegistry>();
        Hooks = services.Get<HookCollection>();
        Tree = services.Get<SessionTree>();
        Context = services.Get<ContextEngine>();
        Skills = services.Get<SkillRegistry>();
        Context.SystemOverride = _requestOptions.SystemPrompt;
        Context.WorkingDirectory = _workingDirectory;
        Context.SetModelLimit(_requestOptions.ContextLimit);

        Tools.Register(new SkillLoadTool(Skills));
        Tools.Register(new NowTool());

        // Named consult roles are always available so extensions can contribute
        // domain framings; the tools themselves need configured profiles.
        ConsultRoles = new ConsultRoleRegistry();
        Services.RegisterInstance(ConsultRoles);
        if (_catalog is { } catalog && catalog.Names.Count > 0)
        {
            Tools.Register(new ConsultModelTool(
                _catalog,
                () => _activeProfile,
                ConsultRoles,
                () => Llm,
                () => _requestOptions));
            Tools.Register(new SwitchModelTool(_catalog, SetModel));
        }

        Guards = new GuardRail(workingDirectory);
        Hooks.OnToolCall((args, ct) => Guards.EvaluateAsync(args, ct));
        Tools.Register(new GuardBlockedTool());
    }

    /// <summary>
    /// Switches the active model. A name matching a configured profile swaps the
    /// whole provider client and options; any other value is treated as a model
    /// id on the current provider.
    /// </summary>
    public void SetModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return;
        lock (_sync)
        {
            if (_catalog?.Options(model) is { } profile)
            {
                _activeProfile = model;
                _requestOptions = profile;
                Llm = _catalog.Client(model)!;
                Context.SetModelLimit(profile.ContextLimit);
                return;
            }

            _activeProfile = null;
            _requestOptions = _requestOptions with { Model = model };
            Context.SetModelLimit(_requestOptions.ContextLimit);
            if (_catalog is not null) Llm = _catalog.CreateClient(_requestOptions);
        }
    }

    public void SetMaxTokens(int maxTokens)
    {
        if (maxTokens < 1) throw new ArgumentOutOfRangeException(nameof(maxTokens));
        lock (_sync)
        {
            _requestOptions = _requestOptions with { MaxTokens = maxTokens };
        }
    }

    public IDisposable Subscribe(Action<AgentEvent> observer)
    {
        lock (_sync) _observers.Add(observer);
        return new Subscription(() =>
        {
            lock (_sync) _observers.Remove(observer);
        });
    }

    private void Raise(AgentEvent e)
    {
        Action<AgentEvent>[] snapshot;
        lock (_sync) snapshot = _observers.ToArray();
        foreach (var observer in snapshot)
        {
            try { observer(e); }
            catch { /* observers must not break the loop */ }
        }
    }

    public Guid Branch(Guid nodeId, string? branchLabel = null) => Tree.Branch(nodeId, branchLabel);

    public void CancelCurrent()
    {
        lock (_sync) _activeCts?.Cancel();
    }

    /// <summary>
    /// Ends the current runtime session, clears its conversation tree, and starts
    /// a fresh session without rebuilding the host or registered extensions.
    /// </summary>
    public async Task<string> StartNewSessionAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await DispatchSessionShutdownAsync().ConfigureAwait(false);
            Tree.Reset();
            _condensed = null;
            LastUsage = null;
            ContextUsage = null;
            _guardAbort = null;
            _sessionId = Guid.NewGuid().ToString("N");
            await DispatchSessionStartAsync().ConfigureAwait(false);
            return _sessionId;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentResponse> SendAsync(string userMessage, CancellationToken ct = default)
        => await SendAsync(new[] { ChatMessage.User(userMessage) }, ct).ConfigureAwait(false);

    public async Task<AgentResponse> SendAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_sync) _activeCts = cts;
        _guardAbort = null;

        try
        {
            var promptText = messages.FirstOrDefault(m => m.Role == MessageRole.User)?.Content ?? messages.Count.ToString();
            Raise(new AgentEvent(AgentEventKind.InitialPrompt, Text: promptText));

            // The tree keeps the whole conversation. Going back to it would have the model
            // condense the same messages again at the start of every turn.
            var isCondensed = _condensed is { } kept && kept.Node == Tree.CurrentId;
            var history = new List<ChatMessage>(isCondensed ? _condensed!.Value.History : Tree.Linearize());
            history.AddRange(messages);
            var turn = new List<ChatMessage>(messages);

            // Finished steps go into the tree at once, so that an error, a cancellation or
            // a closed window loses at most the step in progress.
            Guid? turnNode = null;
            var saved = 0;
            void SaveProgress()
            {
                if (turnNode is { } node) Tree.ExtendTurn(node, turn.Skip(saved));
                else turnNode = Tree.AppendTurn(turn);
                saved = turn.Count;
                _condensed = isCondensed ? (turnNode.Value, history.ToArray()) : null;
            }

            ChatMessage? final = null;
            var emptyPostToolRetries = 0;
            var guardRepetition = RepetitionGuardEnabled ? new RepetitionGuard(RepetitionGuardRepeats) : null;
            for (var iteration = 1; iteration <= MaxIterations; iteration++)
            {
                cts.Token.ThrowIfCancellationRequested();

                var toolSchemas = ExposeTools ? Tools.Schemas : Array.Empty<ToolSchema>();
                var compactionStarted = Stopwatch.GetTimestamp();
                var compacted = await Context
                    .TryCompactAsync(history, toolSchemas, _requestOptions.MaxTokens, cts.Token)
                    .ConfigureAwait(false);
                if (compacted is not null)
                {
                    history = new List<ChatMessage>(compacted);
                    isCondensed = true;
                    var took = Stopwatch.GetElapsedTime(compactionStarted).TotalSeconds;
                    Raise(new AgentEvent(AgentEventKind.Compaction, Text:
                        $"Context compacted to {compacted.Count} messages{(took >= 1 ? $" in {took:0} seconds" : "")}."));
                }

                var prepared = await Context.PrepareAsync(history, cts.Token).ConfigureAwait(false);
                var request = new ChatRequest(
                    new List<ChatMessage>(prepared),
                    toolSchemas,
                    _requestOptions,
                    DebugStreaming
                        ? line => Raise(new AgentEvent(AgentEventKind.ProviderChunk, Text: line))
                        : null);
                ContextUsage = new ContextUsage(Context.EstimateRequestTokens(request.Messages, toolSchemas), Estimated: true);
                Raise(new AgentEvent(AgentEventKind.ModelRequest, Text: _requestOptions.Model));

                void OnDelta(AssistantDelta delta)
                {
                    if (!string.IsNullOrEmpty(delta.ReasoningDelta))
                        Raise(new AgentEvent(AgentEventKind.ModelReasoning, Text: delta.ReasoningDelta));

                    if (delta.ToolCallDelta is not null)
                        Raise(new AgentEvent(
                            AgentEventKind.ToolCallDelta,
                            ToolCallDelta: delta.ToolCallDelta));

                    if (string.IsNullOrEmpty(delta.ContentDelta)) return;
                    Raise(new AgentEvent(AgentEventKind.ModelDelta, Text: delta.ContentDelta));
                    if (guardRepetition is null) return;

                    var block = guardRepetition.Check(delta.ContentDelta);
                    if (block is null || _guardAbort is not null) return;
                    _guardAbort =
                        $"Stopped repetitive generation: the text block '{Short(block, 60)}' was produced " +
                        $"{RepetitionGuardRepeats + 1}+ times in a row.";
                    Raise(new AgentEvent(AgentEventKind.Error, Text: _guardAbort));
                    cts.Cancel();
                }

                CompletionAttempt completion;
                try
                {
                    completion = await CompleteWithAutoOutputRetryAsync(request, OnDelta, cts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_guardAbort is not null)
                {
                    throw new OperationCanceledException(_guardAbort);
                }
                var response = completion.Response;

                // The provider may have returned before the cancellation marker
                // unwound; fail the turn regardless when a repetition was flagged.
                if (_guardAbort is not null)
                    throw new OperationCanceledException(_guardAbort);

                if (response.InputTokens is { } inputTokens)
                {
                    Context.ObserveUsage(request.Messages, toolSchemas, inputTokens);
                    // Some providers leave cached tokens out of the input count.
                    var cached = response.CachedTokens ?? 0;
                    var prompt = inputTokens < cached ? (long)inputTokens + cached : inputTokens;
                    ContextUsage = new ContextUsage(prompt + (response.OutputTokens ?? 0), Estimated: false);
                }
                if (response.InputTokens is not null || response.OutputTokens is not null || response.CachedTokens is not null)
                    LastUsage = new TokenUsage(
                        response.InputTokens ?? 0,
                        response.OutputTokens ?? 0,
                        response.CachedTokens ?? 0);

                if (DebugStreaming && (response.FinishReason is not null || response.OutputTokens is not null))
                {
                    Raise(new AgentEvent(AgentEventKind.TurnStats,
                        Text: $"model={_requestOptions.Model} finish={response.FinishReason} " +
                              $"in_tokens={response.InputTokens} out_tokens={response.OutputTokens}",
                        Message: response));
                }

                // Tool names must satisfy provider schemas even when the model
                // mints them empty or with dots (OpenAI/Anthropic require
                // [a-zA-Z0-9_-]); sanitize before they enter history.
                response = SanitizeToolNames(response);

                // Some OpenAI-compatible providers occasionally return an empty
                // finish=stop immediately after receiving valid tool results.
                // Give the model one explicit, bounded chance to continue rather
                // than treating that provider hiccup as the final answer.
                if (string.IsNullOrEmpty(response.Content)
                    && response.ToolCalls is not { Count: > 0 }
                    && !IsTruncated(response.FinishReason)
                    && history.LastOrDefault()?.Role == MessageRole.Tool
                    && emptyPostToolRetries++ == 0)
                {
                    var continuation = new ChatMessage(
                        MessageRole.User,
                        "Continue from the tool results. Complete the current workflow step; do not repeat searches that already returned no useful evidence.",
                        Synthetic: true);
                    history.Add(continuation);
                    turn.Add(continuation);
                    Raise(new AgentEvent(
                        AgentEventKind.TurnStats,
                        Text: "Provider returned an empty stop after tool results; retrying once with a synthetic continuation."));
                    continue;
                }

                // A reasoning-capable model can still exhaust the bounded retry
                // policy before emitting text or a tool call. Keep that terminal
                // condition explicit instead of ending the turn silently.
                if (string.IsNullOrEmpty(response.Content) && response.ToolCalls is not { Count: > 0 })
                {
                    response = response with
                    {
                        Content = IsTruncated(response.FinishReason)
                            ? $"Model stopped at the {completion.MaxTokens}-token output limit before producing a reply " +
                              $"after {completion.Attempts} attempt(s). Increase maxAutoOutputTokens, maxOutputRetries, " +
                              "or shorten the request, then try again."
                            : "The model returned an empty response.",
                    };
                }

                history.Add(response);
                turn.Add(response);

                if (!string.IsNullOrEmpty(response.Content))
                    Raise(new AgentEvent(AgentEventKind.ModelMessage, Text: response.Content, Message: response));

                if (response.ToolCalls is not { Count: > 0 })
                {
                    final = response;
                    break;
                }

                string? finalReply = null;
                foreach (var call in response.ToolCalls)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    Raise(new AgentEvent(AgentEventKind.ToolCall, ToolCall: call));

                    // tool_call lifecycle hook (inspect / intercept before execution).
                    var hookArgs = await Hooks.DispatchToolCallAsync(
                        new ToolCallArgs(call.Name, call.Arguments, Services), cts.Token).ConfigureAwait(false);

                    ToolResult result;
                    if (!Tools.TryGet(hookArgs.ToolName, out var tool))
                    {
                        var nameForMessage = string.IsNullOrWhiteSpace(hookArgs.ToolName) ? "<empty>" : hookArgs.ToolName;
                        var candidates = string.Join(", ", Tools.Schemas.Select(schema => schema.Name));
                        result = ToolResult.Fail(
                            $"Tool '{nameForMessage}' is not registered. Registered tools: {candidates}. " +
                            $"Call one of exactly those names; if your calls keep failing, stop calling tools and answer directly.");
                    }
                    else if (DescribeUnusableArguments(tool, hookArgs.Arguments, response, call, completion.MaxTokens) is { } problem)
                    {
                        result = ToolResult.Fail(problem);
                    }
                    else
                    {
                        try
                        {
                            var toolContext = new ToolContext
                            {
                                Services = Services,
                                UserInterface = Services.Get<IUserInterface>(),
                                WorkingDirectory = _workingDirectory,
                            };
                            result = await tool.ExecuteAsync(toolContext, hookArgs.Arguments, cts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            result = ToolResult.Fail(ex.Message);
                        }
                    }

                    finalReply = result.FinalReply ?? finalReply;

                    // tool_result lifecycle hook (augment before delivering to model).
                    var resultArgs = new ToolResultArgs(hookArgs.ToolName, result.ToText(), result.IsError);
                    resultArgs = await Hooks.DispatchToolResultAsync(resultArgs, cts.Token).ConfigureAwait(false);

                    // The model gets a version that fits; the event keeps the full text.
                    var toolMessage = ChatMessage.Tool(
                        Context.FitToolResult(resultArgs.ResultText), call.Id, hookArgs.ToolName);
                    history.Add(toolMessage);
                    turn.Add(toolMessage);
                    Raise(new AgentEvent(AgentEventKind.ToolResult,
                        ToolResult: new ToolResultInfo(hookArgs.ToolName, resultArgs.ResultText, resultArgs.IsError, call.Id)));
                }
                if (finalReply is not null)
                {
                    final = ChatMessage.Assistant(finalReply);
                    history.Add(final);
                    turn.Add(final);
                    Raise(new AgentEvent(AgentEventKind.ModelMessage, Text: finalReply, Message: final));
                    break;
                }
                SaveProgress();
            }

            if (final is null)
            {
                final = ChatMessage.Assistant(
                    $"Stopped after {MaxIterations} model/tool iterations. " +
                    "Send \"continue\" to resume, or increase maxIterations for longer autonomous turns.");
                history.Add(final);
                turn.Add(final);
                Raise(new AgentEvent(AgentEventKind.ModelMessage, Text: final.Content, Message: final));
            }

            SaveProgress();

            return new AgentResponse(final.Content ?? "", history.Count, true);
        }
        catch (OperationCanceledException) when (_guardAbort is not null)
        {
            var message = _guardAbort;
            _guardAbort = null;
            Raise(new AgentEvent(AgentEventKind.Error, Text: message));
            return new AgentResponse("", 0, false, message);
        }
        catch (OperationCanceledException)
        {
            Raise(new AgentEvent(AgentEventKind.Error, Text: "Run cancelled."));
            return new AgentResponse("", 0, false, "Cancelled by user.");
        }
        catch (Exception ex)
        {
            Raise(new AgentEvent(AgentEventKind.Error, Text: ex.Message));
            return new AgentResponse("", 0, false, ex.Message);
        }
        finally
        {
            lock (_sync) _activeCts = null;
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_shutdownDispatched)
        {
            _shutdownDispatched = true;
            await DispatchSessionShutdownAsync().ConfigureAwait(false);
        }
        _gate.Dispose();
        Services.Dispose();
    }

    private async Task DispatchSessionStartAsync()
    {
        var args = await Hooks.DispatchSessionStartAsync(new SessionStartArgs(_sessionId, _workingDirectory), CancellationToken.None)
            .ConfigureAwait(false);
        Raise(new AgentEvent(AgentEventKind.SessionStart, Text: _sessionId));
    }

    private async Task<CompletionAttempt> CompleteWithAutoOutputRetryAsync(
        ChatRequest request,
        Action<AssistantDelta> onDelta,
        CancellationToken ct)
    {
        var options = request.Options;
        var ceiling = Math.Max(options.MaxTokens, options.MaxAutoOutputTokens);
        var retries = Math.Max(0, options.MaxOutputRetries);
        ChatMessage? lastTruncated = null;
        var lastTruncatedMaxTokens = options.MaxTokens;

        for (var attempt = 0; ; attempt++)
        {
            var attemptedRequest = request with { Options = options };
            ChatMessage response;
            try
            {
                response = await TransientRetry.RunAsync(
                    () => CompleteTimedAsync(attemptedRequest, onDelta, ct),
                    TransientRetryDelays,
                    (problem, delay) => Raise(new AgentEvent(
                        AgentEventKind.TurnStats,
                        Text: $"The model request failed: {problem.TrimEnd().TrimEnd('.')}. Trying again in {delay.TotalSeconds:0} seconds.")),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (lastTruncated is not null && ex is not OperationCanceledException)
            {
                Raise(new AgentEvent(
                    AgentEventKind.TurnStats,
                    Text: $"Automatic output-limit retry at {options.MaxTokens} tokens failed: {ex.Message}"));
                return new CompletionAttempt(lastTruncated, lastTruncatedMaxTokens, attempt + 1);
            }

            if (!ShouldRetryEmptyTruncation(response) || attempt >= retries)
                return new CompletionAttempt(response, options.MaxTokens, attempt + 1);

            var nextMaxTokens = (int)Math.Min((long)options.MaxTokens * 2, ceiling);
            if (nextMaxTokens <= options.MaxTokens)
                return new CompletionAttempt(response, options.MaxTokens, attempt + 1);

            lastTruncated = response;
            lastTruncatedMaxTokens = options.MaxTokens;
            Raise(new AgentEvent(
                AgentEventKind.TurnStats,
                Text: $"Model exhausted the {options.MaxTokens}-token output allowance before replying; " +
                      $"retrying at {nextMaxTokens} tokens."));
            options = options with { MaxTokens = nextMaxTokens };
        }
    }

    /// <summary>Notes how long the model took to read the request and to write its answer.</summary>
    private async Task<ChatMessage> CompleteTimedAsync(
        ChatRequest request, Action<AssistantDelta> onDelta, CancellationToken ct)
    {
        var sent = Stopwatch.GetTimestamp();
        long? first = null;
        var response = await Llm.CompleteAsync(request, delta =>
        {
            first ??= Stopwatch.GetTimestamp();
            onDelta(delta);
        }, ct).ConfigureAwait(false);
        return first is not { } started ? response : response with
        {
            ReadMs = (int)Stopwatch.GetElapsedTime(sent, started).TotalMilliseconds,
            WriteMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
        };
    }

    private static bool ShouldRetryEmptyTruncation(ChatMessage response)
        => IsTruncated(response.FinishReason)
           && string.IsNullOrEmpty(response.Content)
           && response.ToolCalls is not { Count: > 0 };

    private static bool IsTruncated(string? finishReason)
        => finishReason is "length" or "max_tokens";

    /// <summary>
    /// Explains a call whose arguments never arrived whole. Providers pass text that is
    /// not valid JSON on as a single "raw" property; the tool itself would only report
    /// a missing argument, which tells the model nothing about the cause.
    /// </summary>
    private static string? DescribeUnusableArguments(
        ITool tool, JsonElement arguments, ChatMessage response, ToolCallInfo call, int maxTokens)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return null;
        var properties = arguments.EnumerateObject().Take(2).ToArray();
        var isRaw = properties is [{ Name: "raw", Value.ValueKind: JsonValueKind.String }]
            && !(tool.Schema.Parameters is { } schema
                && schema.RootElement.TryGetProperty("properties", out var declared)
                && declared.ValueKind == JsonValueKind.Object
                && declared.TryGetProperty("raw", out _));
        // Only the last call of a reply can be cut off, possibly before its first argument.
        var isCutOff = IsTruncated(response.FinishReason)
            && ReferenceEquals(call, response.ToolCalls![^1])
            && (isRaw || properties.Length == 0);
        if (isCutOff)
            return $"This call was cut off at the {maxTokens}-token limit for one reply, so it was not run. " +
                "Send less in one call. For a long file, write the first part with fs_write, then add the rest " +
                "in further calls with fs_edit.";
        return isRaw ? "The arguments were not valid JSON, so the call was not run. Send the call again with valid JSON." : null;
    }

    private sealed record CompletionAttempt(ChatMessage Response, int MaxTokens, int Attempts);

    private static ChatMessage SanitizeToolNames(ChatMessage response)
    {
        if (response.Role != MessageRole.Assistant || response.ToolCalls is null || response.ToolCalls.Count == 0)
            return response;

        var sanitized = response.ToolCalls
            .Select(t => NormalizeToolName(t.Name) == t.Name ? t : t with { Name = NormalizeToolName(t.Name) })
            .ToList();
        return sanitized.SequenceEqual(response.ToolCalls) ? response : response with { ToolCalls = sanitized };
    }

    private static string NormalizeToolName(string name)
    {
        var candidate = name.Trim();
        if (candidate.Length == 0) return "_invalid_tool_call";
        var sb = new System.Text.StringBuilder(candidate.Length);
        foreach (var ch in candidate)
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        return sb.ToString();
    }

    private static string Short(string value, int maxLength = 60)
        => value.Length <= maxLength ? value : value[..maxLength] + "\u2026";

    /// <summary>Fires the session_start hooks. Called once by the builder.</summary>
    public void StartSession()
    {
        if (_sessionStarted) return;
        _sessionStarted = true;
        try
        {
            DispatchSessionStartAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // session start hooks must not prevent startup
        }
    }

    private async Task DispatchSessionShutdownAsync()
    {
        try
        {
            var args = await Hooks.DispatchSessionShutdownAsync(new SessionShutdownArgs(_sessionId), CancellationToken.None)
                .ConfigureAwait(false);
            Raise(new AgentEvent(AgentEventKind.SessionShutdown, Text: _sessionId));
        }
        catch
        {
            // shutdown hooks must not prevent teardown
        }
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private readonly Action _unsubscribe = unsubscribe;
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _unsubscribe();
        }
    }
}
